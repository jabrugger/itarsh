using System.Diagnostics;
using System.Text;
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

    /// <summary>
    /// Espera antes de reintentar un archivo que estaba inaccesible. No consume
    /// el presupuesto de errores; sólo evita consultar la cola en un bucle.
    /// </summary>
    public TimeSpan UnavailableRetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    public ContentLimits Limits { get; init; } = new();
}

/// <summary>
/// Worker hospedado en el proceso de Desktop. La fuente de verdad es la cola
/// persistente; este objeto sólo coordina el procesamiento en segundo plano.
/// </summary>
public sealed class ContentWorker : IContentIndexStatus, IAsyncDisposable
{
    private const int MaxMeasurements = 4096;

    private readonly IContentQueueStore _queue;
    private readonly IContentExtractor _extractor;
    private readonly ContentWorkerOptions _options;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly object _processGate = new();
    private readonly object _measurementsGate = new();
    private readonly Queue<ContentWorkMeasurement> _measurements = new();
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

    /// <summary>Últimas mediciones por documento, acotadas para no crecer sin límite.</summary>
    public IReadOnlyList<ContentWorkMeasurement> RecentMeasurements
    {
        get
        {
            lock (_measurementsGate)
            {
                return _measurements.ToArray();
            }
        }
    }

    public event EventHandler? StatusChanged;

    public event EventHandler<ContentWorkMeasurement>? MeasurementRecorded;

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
            _process.Dispose();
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
        _process.Dispose();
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
        var before = SampleMemory();
        var availability = Inspect(job);

        if (availability == FileAvailability.Unavailable)
        {
            await DeferUnavailableAsync(
                job,
                "El archivo no está disponible en este momento; se reintentará sin consumir intentos.")
                .ConfigureAwait(false);
            return;
        }

        if (availability == FileAvailability.Changed)
        {
            await _queue.DeferAsync(
                job,
                "El archivo cambió desde el escaneo; requiere un nuevo escaneo.",
                retry: false,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        ContentExtractionResult result;
        var extractWatch = Stopwatch.StartNew();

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
        catch (IOException exception)
        {
            await DeferUnavailableAsync(job, exception.Message).ConfigureAwait(false);
            return;
        }
        catch (UnauthorizedAccessException exception)
        {
            await _queue.DeferAsync(
                job,
                exception.Message,
                retry: false,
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

        extractWatch.Stop();
        var afterExtract = SampleMemory();

        if (result.Status == ContentExtractionStatus.Unavailable)
        {
            await DeferUnavailableAsync(
                job,
                string.IsNullOrWhiteSpace(result.Message)
                    ? "El archivo no está disponible en este momento; se reintentará."
                    : result.Message).ConfigureAwait(false);

            RecordMeasurement(
                job,
                result,
                compressed: null,
                before,
                afterExtract,
                afterExtract,
                afterExtract,
                afterExtract,
                extractWatch.Elapsed,
                TimeSpan.Zero,
                TimeSpan.Zero,
                TimeSpan.Zero);
            return;
        }

        byte[]? compressed = null;
        var compressTime = TimeSpan.Zero;
        var verifyTime = TimeSpan.Zero;
        var afterCompress = afterExtract;
        var afterVerify = afterExtract;

        if (result.Status == ContentExtractionStatus.Processed && result.Content is { } content)
        {
            try
            {
                var compressWatch = Stopwatch.StartNew();
                var utf8 = Encoding.UTF8.GetBytes(content.Text);

                compressed = await Task.Run(
                    () => ContentCompression.CompressBrotli(utf8, 5),
                    cancellationToken).ConfigureAwait(false);

                compressWatch.Stop();
                compressTime = compressWatch.Elapsed;
                afterCompress = SampleMemory();

                var verifyWatch = Stopwatch.StartNew();
                var verified = await Task.Run(
                    () => ContentCompression.VerifyBrotli(compressed, utf8),
                    cancellationToken).ConfigureAwait(false);
                verifyWatch.Stop();
                verifyTime = verifyWatch.Elapsed;
                afterVerify = SampleMemory();

                if (!verified)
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

        availability = Inspect(job);

        if (availability == FileAvailability.Unavailable)
        {
            await DeferUnavailableAsync(
                job,
                "El archivo dejó de estar disponible durante la extracción; se reintentará sin consumir intentos.")
                .ConfigureAwait(false);

            RecordMeasurement(
                job,
                result,
                compressed,
                before,
                afterExtract,
                afterCompress,
                afterVerify,
                afterVerify,
                extractWatch.Elapsed,
                compressTime,
                verifyTime,
                TimeSpan.Zero);
            return;
        }

        if (availability == FileAvailability.Changed)
        {
            await _queue.DeferAsync(
                job,
                "El archivo cambió durante la extracción; se descartó el resultado y requiere un nuevo escaneo.",
                retry: false,
                _options.MaxAttempts,
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var publishWatch = Stopwatch.StartNew();
        await _queue.CompleteAsync(job, result, compressed, CancellationToken.None).ConfigureAwait(false);
        publishWatch.Stop();
        var afterPublish = SampleMemory();

        RecordMeasurement(
            job,
            result,
            compressed,
            before,
            afterExtract,
            afterCompress,
            afterVerify,
            afterPublish,
            extractWatch.Elapsed,
            compressTime,
            verifyTime,
            publishWatch.Elapsed);
    }

    private Task DeferUnavailableAsync(ContentQueueJob job, string reason) =>
        _queue.DeferUnavailableAsync(
            job,
            reason,
            _options.UnavailableRetryDelay,
            CancellationToken.None);

    private void RecordMeasurement(
        ContentQueueJob job,
        ContentExtractionResult result,
        byte[]? compressed,
        ContentMemorySample before,
        ContentMemorySample afterExtract,
        ContentMemorySample afterCompress,
        ContentMemorySample afterVerify,
        ContentMemorySample afterPublish,
        TimeSpan extractTime,
        TimeSpan compressTime,
        TimeSpan verifyTime,
        TimeSpan publishTime)
    {
        var measurement = new ContentWorkMeasurement(
            job.FileId,
            job.Extension,
            result.OriginalBytes > 0 ? result.OriginalBytes : job.SizeBytes,
            result.Content?.TextBytes ?? 0,
            compressed?.LongLength ?? 0,
            result.Status,
            extractTime,
            compressTime,
            verifyTime,
            publishTime,
            before,
            afterExtract,
            afterCompress,
            afterVerify,
            afterPublish);

        lock (_measurementsGate)
        {
            _measurements.Enqueue(measurement);

            while (_measurements.Count > MaxMeasurements)
            {
                _measurements.Dequeue();
            }
        }

        MeasurementRecorded?.Invoke(this, measurement);
    }

    private ContentMemorySample SampleMemory()
    {
        lock (_processGate)
        {
            _process.Refresh();

            return new ContentMemorySample(
                _process.WorkingSet64,
                _process.PrivateMemorySize64,
                GC.GetTotalMemory(forceFullCollection: false),
                GC.GetTotalAllocatedBytes(precise: false));
        }
    }

    private static FileAvailability Inspect(ContentQueueJob job)
    {
        try
        {
            var file = new FileInfo(job.FullPath);

            if (!file.Exists)
            {
                return FileAvailability.Unavailable;
            }

            return file.Length == job.SizeBytes
                && file.LastWriteTimeUtc.Ticks == job.ModifiedTicks
                    ? FileAvailability.Unchanged
                    : FileAvailability.Changed;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return FileAvailability.Unavailable;
        }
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

    private enum FileAvailability
    {
        Unchanged,
        Changed,
        Unavailable
    }
}
