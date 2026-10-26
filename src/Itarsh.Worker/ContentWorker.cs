using Itarsh.Core.Content;
using Itarsh.Core.Search;
using Itarsh.Infrastructure.Content;
using Itarsh.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Itarsh.Worker;

public sealed record ContentWorkerOptions
{
    public int MaxConcurrency { get; init; } = 1;
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(400);
    public ContentLimits Limits { get; init; } = new();
}

/// <summary>
/// Worker hospedado en el proceso de Desktop. La fuente de verdad es la cola
/// persistente; este objeto sólo coordina el procesamiento en segundo plano.
/// </summary>
public sealed class ContentWorker : IContentIndexStatus, IAsyncDisposable
{
    private readonly IContentQueueStore _queue;
    private readonly IContentExtractor _extractor;
    private readonly ContentWorkerOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private Task[] _workers = Array.Empty<Task>();
    private volatile bool _paused;
    private bool _started;
    private int _active;
    private DateTime _lastCheckpoint = DateTime.UtcNow;
    private string? _lastError;

    public ContentWorker(
        IContentQueueStore queue,
        IContentExtractor extractor,
        ContentWorkerOptions options)
    {
        _queue = queue;
        _extractor = extractor;
        _options = options;
    }

    public bool IsPaused => _paused;

    public bool IsRunning => _started && !_lifetime.IsCancellationRequested;

    public int ActiveJobs => Volatile.Read(ref _active);

    public event EventHandler? StatusChanged;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        await _queue.ResetProcessingAsync(cancellationToken).ConfigureAwait(false);
        await _queue.BackfillAsync(cancellationToken).ConfigureAwait(false);

        _workers = Enumerable
            .Range(0, Math.Max(1, _options.MaxConcurrency))
            .Select(_ => Task.Run(() => LoopAsync(_lifetime.Token)))
            .ToArray();
    }

    public void Pause() => _paused = true;

    public void Resume() => _paused = false;

    public async Task BackfillAsync(CancellationToken cancellationToken = default)
    {
        await _queue.BackfillAsync(cancellationToken).ConfigureAwait(false);
        RaiseStatusChanged();
    }

    public async Task<ContentIndexStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = await _queue.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        return status with { Error = _lastError };
    }

    public async ValueTask DisposeAsync()
    {
        if (!_started)
        {
            _lifetime.Dispose();
            return;
        }

        _started = false;
        _lifetime.Cancel();

        try
        {
            await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException
            or TimeoutException
            or SqliteException
            or IOException)
        {
        }

        await _queue.ReleaseProcessingAsync(CancellationToken.None).ConfigureAwait(false);
        await _queue.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_paused)
            {
                await DelayAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            ContentQueueJob? job;

            try
            {
                job = await _queue.ClaimNextAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _lastError = $"No se pudo consultar la cola: {exception.Message}";
                RaiseStatusChanged();
                await DelayAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (job is null)
            {
                _lastError = null;
                await DelayAsync(cancellationToken).ConfigureAwait(false);
                await CheckpointIfDueAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            _lastError = null;
            Interlocked.Increment(ref _active);

            try
            {
                await ProcessAsync(job, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await _queue.ReleaseAsync(
                    job,
                    "Procesamiento interrumpido.",
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                await _queue.DeferAsync(
                    job,
                    exception.Message,
                    retry: true,
                    _options.MaxAttempts,
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _active);
                RaiseStatusChanged();
            }
        }
    }

    private async Task ProcessAsync(ContentQueueJob job, CancellationToken cancellationToken)
    {
        if (!IsUnchanged(job))
        {
            await _queue.DeferAsync(
                job,
                "El archivo cambió o no está disponible desde el escaneo; requiere un nuevo escaneo.",
                retry: false,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        ContentExtractionResult result;

        try
        {
            result = await Task.Run(
                () => _extractor.Extract(job.FullPath, _options.Limits, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _queue.ReleaseAsync(
                job,
                "Procesamiento interrumpido.",
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await _queue.DeferAsync(
                job,
                exception.Message,
                retry: true,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (Exception exception)
        {
            await _queue.DeferAsync(
                job,
                exception.Message,
                retry: false,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        byte[]? compressed = null;

        if (result.Status == ContentExtractionStatus.Processed && result.Content is { } content)
        {
            try
            {
                compressed = await Task.Run(
                    () => ContentCompression.CompressBrotli(
                        System.Text.Encoding.UTF8.GetBytes(content.Text),
                        5),
                    cancellationToken).ConfigureAwait(false);

                var restored = ContentCompression.DecompressBrotliText(compressed);

                if (!string.Equals(restored, content.Text, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("La compresión no preservó el texto extraído.");
                }
            }
            catch (OperationCanceledException)
            {
                await _queue.ReleaseAsync(
                    job,
                    "Procesamiento interrumpido.",
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (Exception exception)
            {
                await _queue.DeferAsync(
                    job,
                    exception.Message,
                    retry: true,
                    _options.MaxAttempts,
                    CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }

        if (!IsUnchanged(job))
        {
            await _queue.DeferAsync(
                job,
                "El archivo cambió durante la extracción; se descartó el resultado y requiere un nuevo escaneo.",
                retry: false,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await _queue.CompleteAsync(job, result, compressed, CancellationToken.None).ConfigureAwait(false);
    }

    private static bool IsUnchanged(ContentQueueJob job)
    {
        var file = new FileInfo(job.FullPath);
        return file.Exists
            && file.Length == job.SizeBytes
            && file.LastWriteTimeUtc.Ticks == job.ModifiedTicks;
    }

    private async Task CheckpointIfDueAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _lastCheckpoint < TimeSpan.FromSeconds(5))
        {
            return;
        }

        _lastCheckpoint = DateTime.UtcNow;

        try
        {
            await _queue.CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
        }
    }

    private async Task DelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RaiseStatusChanged() => StatusChanged?.Invoke(this, EventArgs.Empty);
}
