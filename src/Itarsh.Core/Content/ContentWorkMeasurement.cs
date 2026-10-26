namespace Itarsh.Core.Content;

/// <summary>
/// Lectura del proceso en un instante. <see cref="AllocatedBytes"/> es el total
/// acumulado por el GC; la diferencia entre dos muestras indica lo asignado en
/// esa etapa, aunque no todo siga vivo.
/// </summary>
public sealed record ContentMemorySample(
    long WorkingSet,
    long PrivateBytes,
    long ManagedHeap,
    long AllocatedBytes);

/// <summary>
/// Instrumentación por documento. Los valores de memoria son lecturas del
/// proceso, no un pico aislado del documento; sirven para ubicar qué etapa
/// conviene investigar.
/// </summary>
public sealed record ContentWorkMeasurement(
    Guid FileId,
    string Extension,
    long OriginalBytes,
    long TextBytes,
    long CompressedBytes,
    ContentExtractionStatus Status,
    TimeSpan ExtractTime,
    TimeSpan CompressTime,
    TimeSpan VerifyTime,
    TimeSpan PublishTime,
    ContentMemorySample Before,
    ContentMemorySample AfterExtract,
    ContentMemorySample AfterCompress,
    ContentMemorySample AfterVerify,
    ContentMemorySample AfterPublish)
{
    public long PeakWorkingSet => Max(sample => sample.WorkingSet);

    public long PeakPrivateBytes => Max(sample => sample.PrivateBytes);

    public long PeakManagedHeap => Max(sample => sample.ManagedHeap);

    public long ExtractAllocatedBytes => AfterExtract.AllocatedBytes - Before.AllocatedBytes;

    public long CompressAllocatedBytes => AfterCompress.AllocatedBytes - AfterExtract.AllocatedBytes;

    public long VerifyAllocatedBytes => AfterVerify.AllocatedBytes - AfterCompress.AllocatedBytes;

    public long PublishAllocatedBytes => AfterPublish.AllocatedBytes - AfterVerify.AllocatedBytes;

    public string PeakStage
    {
        get
        {
            var stages = new (string Name, long Value)[]
            {
                ("inicio", Before.WorkingSet),
                ("extraccion", AfterExtract.WorkingSet),
                ("compresion", AfterCompress.WorkingSet),
                ("verificacion", AfterVerify.WorkingSet),
                ("publicacion", AfterPublish.WorkingSet)
            };

            return stages.MaxBy(stage => stage.Value).Name;
        }
    }

    private long Max(Func<ContentMemorySample, long> selector) => new[]
    {
        Before,
        AfterExtract,
        AfterCompress,
        AfterVerify,
        AfterPublish
    }.Max(selector);
}
