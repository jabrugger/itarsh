namespace Itarsh.Infrastructure.Content;

/// <summary>
/// Medición de asignaciones por etapa en el hilo actual. Sólo se crea cuando
/// hay un observador de diagnóstico; en producción no interviene.
/// </summary>
internal sealed class StageMeter(Action<string, long> observer)
{
    private long _last = GC.GetAllocatedBytesForCurrentThread();

    public void Mark(string stage)
    {
        var current = GC.GetAllocatedBytesForCurrentThread();
        observer(stage, current - _last);
        _last = current;
    }
}
