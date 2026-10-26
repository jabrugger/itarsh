using System.Diagnostics;

namespace Itarsh.Bench.Content;

/// <summary>
/// Muestreo periódico de memoria y CPU del proceso, y del tamaño de una
/// carpeta temporal. Un muestreo da un máximo observado, no el pico absoluto.
/// </summary>
public sealed class ResourceMonitor : IDisposable
{
    private readonly Process _process = Process.GetCurrentProcess();
    private readonly string? _directory;
    private readonly int _intervalMs;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly Task _task;
    private readonly TimeSpan _cpuAtStart;
    private long _peakWorkingSet;
    private long _peakPrivate;
    private long _peakDirectory;
    private int _samples;
    private bool _stopped;

    public ResourceMonitor(string? directory = null, int intervalMs = 50)
    {
        _directory = directory;
        _intervalMs = Math.Max(10, intervalMs);
        _process.Refresh();
        _cpuAtStart = _process.TotalProcessorTime;
        _peakWorkingSet = _process.WorkingSet64;
        _peakPrivate = _process.PrivateMemorySize64;
        _task = Task.Run(SampleLoopAsync);
    }

    public ResourceUsage Stop()
    {
        if (_stopped)
        {
            return Snapshot();
        }

        _stopped = true;
        _cancellation.Cancel();

        try
        {
            _task.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        _watch.Stop();
        _process.Refresh();
        _peakWorkingSet = Math.Max(_peakWorkingSet, _process.WorkingSet64);
        _peakPrivate = Math.Max(_peakPrivate, _process.PrivateMemorySize64);
        return Snapshot();
    }

    public void Dispose()
    {
        Stop();
        _cancellation.Dispose();
        _process.Dispose();
    }

    private async Task SampleLoopAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            Sample();

            try
            {
                await Task.Delay(_intervalMs, _cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Sample()
    {
        _process.Refresh();
        _peakWorkingSet = Math.Max(_peakWorkingSet, _process.WorkingSet64);
        _peakPrivate = Math.Max(_peakPrivate, _process.PrivateMemorySize64);

        if (_directory is not null)
        {
            _peakDirectory = Math.Max(_peakDirectory, DirectorySize(_directory));
        }

        Interlocked.Increment(ref _samples);
    }

    private ResourceUsage Snapshot()
    {
        _process.Refresh();
        var cpu = _process.TotalProcessorTime - _cpuAtStart;
        return new ResourceUsage(
            _peakWorkingSet,
            _peakPrivate,
            _process.WorkingSet64,
            _peakDirectory,
            cpu < TimeSpan.Zero ? TimeSpan.Zero : cpu,
            _watch.Elapsed,
            Math.Max(0, _samples));
    }

    public long PeakDirectoryBytes
    {
        get
        {
            Sample();
            return _peakDirectory;
        }
    }

    public static long DirectorySize(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        long total = 0;

        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(path).Length;
                }
                catch (IOException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return total;
    }
}
