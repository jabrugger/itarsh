using System.Globalization;

namespace Itarsh.Bench.Content;

public sealed record ContentBenchLimits
{
    public long MaxEpubBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxEntryBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxArchiveBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxTextBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxSpineItems { get; init; } = 2000;
    public int MaxEntries { get; init; } = 10000;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(60);
}

public sealed record ContentBenchOptions(
    string InputPath,
    int SampleSize,
    int Seed,
    string OutputPath,
    bool Keep,
    int Runs,
    int Warmup,
    bool ShowHelp,
    ContentBenchLimits Limits)
{
    public const int DefaultSampleSize = 60;
    public const int DefaultSeed = 12345;

    public static ContentBenchOptions Parse(string[] args)
    {
        string? input = null;
        var sample = DefaultSampleSize;
        var seed = DefaultSeed;
        string? output = null;
        var keep = false;
        var runs = 10;
        var warmup = 3;
        var help = false;
        var limits = new ContentBenchLimits();

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--content" when index + 1 < args.Length:
                    input = Path.GetFullPath(args[++index]);
                    break;
                case "--sample" when index + 1 < args.Length:
                    sample = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--seed" when index + 1 < args.Length:
                    seed = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--out" when index + 1 < args.Length:
                    output = Path.GetFullPath(args[++index]);
                    break;
                case "--keep":
                    keep = true;
                    break;
                case "--runs" when index + 1 < args.Length:
                    runs = Math.Max(1, int.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
                case "--warmup" when index + 1 < args.Length:
                    warmup = Math.Max(0, int.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
                case "--max-text-mb" when index + 1 < args.Length:
                    limits = limits with
                    {
                        MaxTextBytes = long.Parse(args[++index], CultureInfo.InvariantCulture) * 1024 * 1024
                    };
                    break;
                case "--timeout" when index + 1 < args.Length:
                    limits = limits with
                    {
                        Timeout = TimeSpan.FromSeconds(int.Parse(args[++index], CultureInfo.InvariantCulture))
                    };
                    break;
                case "--help":
                case "-h":
                    help = true;
                    break;
                default:
                    throw new ArgumentException($"Opción desconocida en modo contenido: {args[index]}");
            }
        }

        if (help)
        {
            return new ContentBenchOptions(input ?? string.Empty, sample, seed, output ?? string.Empty, keep, runs, warmup, true, limits);
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("Falta --content RUTA.");
        }

        output ??= Path.Combine(Path.GetTempPath(), "itarsh-content-bench");

        return new ContentBenchOptions(input, sample, seed, output, keep, runs, warmup, false, limits);
    }

    public string HelpText => """
        Modo contenido:
          --content RUTA       Carpeta con EPUB (obligatorio).
          --sample N           Cantidad de EPUB a muestrear; 0 = todos (por defecto 60).
          --seed N             Semilla fija para la muestra (por defecto 12345).
          --out RUTA           Carpeta donde se conservan las bases y reportes.
          --keep               No borra la carpeta de la corrida.
          --runs N             Repeticiones por consulta (por defecto 10).
          --warmup N           Ejecuciones previas sin medir (por defecto 3).
          --max-text-mb N      Límite de texto extraído por EPUB (por defecto 64).
          --timeout S          Límite de tiempo por EPUB (por defecto 60 s).

        Límites fijos:
          256 MB por EPUB, 32 MB por entrada descomprimida, 512 MB de
          descompresión acumulada, 2.000 ítems de spine y 10.000 entradas ZIP.
        """;
}

public enum ExtractionStatus
{
    Processed,
    Failed,
    Limited
}

public sealed record ExtractedContent(
    string SourcePath,
    string Title,
    string Language,
    string Text,
    long OriginalBytes,
    long TextBytes,
    int SpineItems,
    int SkippedSpineItems,
    IReadOnlyList<string> Warnings,
    TimeSpan ExtractionTime);

public sealed record ExtractionOutcome(
    ExtractionStatus Status,
    string SourcePath,
    long OriginalBytes,
    ExtractedContent? Content,
    string Message,
    TimeSpan Elapsed,
    int SkippedSpineItems);

public enum ContentBaseKind
{
    A_Text,
    B_TextWordFts,
    C_IndexOnly,
    D_CompressedWordFts,
    E_TextTrigram
}

public sealed record BaseMeasurement(
    ContentBaseKind Kind,
    string DatabasePath,
    long NormalBytes,
    long OptimizedBytes,
    long CompactedBytes,
    long ContentBytes,
    long FtsBytes,
    long OtherBytes,
    long WalBytes,
    long ShmBytes,
    long PageBytes,
    TimeSpan BuildTime,
    TimeSpan CompressionTime,
    TimeSpan OptimizeTime,
    TimeSpan VacuumTime);
