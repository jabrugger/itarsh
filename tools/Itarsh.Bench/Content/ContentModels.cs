using System.Globalization;

namespace Itarsh.Bench.Content;

public sealed record ContentBenchLimits
{
    public long MaxEpubBytes { get; init; } = 256L * 1024 * 1024;
    public long MaxPdfBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxEntryBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxArchiveBytes { get; init; } = 512L * 1024 * 1024;
    public long MaxTextBytes { get; init; } = 64L * 1024 * 1024;
    public int MaxSpineItems { get; init; } = 2000;
    public int MaxEntries { get; init; } = 10000;
    public int MaxPdfPages { get; init; } = 5000;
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
    bool SkipConcurrency,
    bool SkipCompression,
    IReadOnlyList<ContentBaseKind> OnlyKinds,
    IReadOnlyList<int> BlockSizes,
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
        var skipConcurrency = false;
        var skipCompression = false;
        var onlyKinds = new List<ContentBaseKind>();
        var blocks = new List<int> { 32 * 1024, 64 * 1024 };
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
                case "--skip-concurrency":
                    skipConcurrency = true;
                    break;
                case "--skip-compression":
                    skipCompression = true;
                    break;
                case "--only" when index + 1 < args.Length:
                    onlyKinds = args[++index]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(ParseKind)
                        .Distinct()
                        .ToList();
                    break;
                case "--blocks" when index + 1 < args.Length:
                    blocks = args[++index]
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(value => Math.Clamp(int.Parse(value, CultureInfo.InvariantCulture), 1024, 1024 * 1024))
                        .Distinct()
                        .Order()
                        .ToList();
                    break;
                case "--max-text-mb" when index + 1 < args.Length:
                    limits = limits with
                    {
                        MaxTextBytes = long.Parse(args[++index], CultureInfo.InvariantCulture) * 1024 * 1024
                    };
                    break;
                case "--max-pdf-mb" when index + 1 < args.Length:
                    limits = limits with
                    {
                        MaxPdfBytes = long.Parse(args[++index], CultureInfo.InvariantCulture) * 1024 * 1024
                    };
                    break;
                case "--max-pdf-pages" when index + 1 < args.Length:
                    limits = limits with
                    {
                        MaxPdfPages = int.Parse(args[++index], CultureInfo.InvariantCulture)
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
            return new ContentBenchOptions(
                input ?? string.Empty, sample, seed, output ?? string.Empty, keep, runs, warmup,
                skipConcurrency, skipCompression, onlyKinds, blocks, true, limits);
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            throw new ArgumentException("Falta --content RUTA.");
        }

        output ??= Path.Combine(Path.GetTempPath(), "itarsh-content-bench");

        return new ContentBenchOptions(
            input, sample, seed, output, keep, runs, warmup, skipConcurrency, skipCompression,
            onlyKinds, blocks, false, limits);
    }

    private static ContentBaseKind ParseKind(string value)
    {
        var alias = value.Trim().ToUpperInvariant() switch
        {
            "A" => ContentBaseKind.A_Text,
            "B" => ContentBaseKind.B_TextWordFts,
            "C" => ContentBaseKind.C_IndexOnly,
            "D1" => ContentBaseKind.D1_CompressedContentless,
            "D2" => ContentBaseKind.D2_CompressedView,
            "D2B" => ContentBaseKind.D2B_CompressedViewBrotli,
            "E" => ContentBaseKind.E_TextTrigram,
            _ => (ContentBaseKind?)null
        };

        if (alias is not null)
        {
            return alias.Value;
        }

        foreach (var kind in Enum.GetValues<ContentBaseKind>())
        {
            if (kind.ToString().Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return kind;
            }
        }

        throw new ArgumentException(
            $"Base desconocida: {value}. Valores: A, B, C, D1, D2, D2B, E.");
    }

    public string HelpText => """
        Modo contenido:
          --content RUTA       Carpeta con EPUB y PDF (obligatorio).
          --sample N           Cantidad de archivos a muestrear; 0 = todos (por defecto 60).
          --seed N             Semilla fija para la muestra (por defecto 12345).
          --out RUTA           Carpeta donde se conservan las bases y reportes.
          --keep               No borra la carpeta de la corrida.
          --runs N             Repeticiones por consulta (por defecto 10).
          --warmup N           Ejecuciones previas sin medir (por defecto 3).
          --skip-concurrency   Omite el escenario de concurrencia y terminación abrupta.
          --skip-compression   Omite la matriz separada de compresión.
          --only A,B           Construye sólo las bases indicadas (por ejemplo D2,D2B).
          --blocks N,M         Bloques de compresión en bytes (por defecto 32768,65536).
          --max-text-mb N      Límite de texto extraído por archivo (por defecto 64).
          --max-pdf-mb N       Límite de tamaño de PDF (por defecto 512).
          --max-pdf-pages N    Límite de páginas por PDF (por defecto 5000).
          --timeout S          Límite de tiempo por archivo (por defecto 60 s).

        Límites fijos:
          256 MB por EPUB, 32 MB por entrada descomprimida, 512 MB de
          descompresión acumulada, 2.000 ítems de spine y 10.000 entradas ZIP.

        Extracción:
          - EPUB: sigue el spine en orden, incluye linear="no" como contenido
            auxiliar y separa secciones con un token de corte para que FTS no
            invente frases entre ellas. Quedan fuera los recursos del manifest
            que no están en el spine (navegación, portadas, audio, fuentes).
          - PDF: texto por página con PdfPig. Sin OCR. Se conserva la cantidad
            de páginas y el texto por página en el reporte, no en el índice.
          - Un archivo sin texto es "sin texto", no un fallo. Un límite alcanzado
            es "limitado" y no se inserta como si fuera completo.
        """;
}

public enum ExtractionStatus
{
    Processed,
    NoText,
    Limited,
    Encrypted,
    Failed
}

public enum ContentFormat
{
    Epub,
    Pdf
}

public sealed record ExtractedContent(
    string SourcePath,
    ContentFormat Format,
    string Title,
    string Language,
    string Text,
    long OriginalBytes,
    long TextBytes,
    int Sections,
    int AuxiliarySections,
    int SkippedSections,
    long AuxiliaryTextBytes,
    int PageCount,
    IReadOnlyList<int> PageTextOffsets,
    IReadOnlyList<string> Warnings,
    TimeSpan ExtractionTime);

public sealed record ExtractionOutcome(
    ExtractionStatus Status,
    string SourcePath,
    ContentFormat Format,
    long OriginalBytes,
    ExtractedContent? Content,
    string Message,
    TimeSpan Elapsed,
    int SkippedSections);

/// <summary>Documento ya extraído. El texto vive en un archivo temporal, no en memoria.</summary>
public sealed record ExtractedDocument(
    int Seq,
    string SourcePath,
    ContentFormat Format,
    string Title,
    string Language,
    string TextPath,
    long OriginalBytes,
    long TextBytes,
    int Sections,
    int AuxiliarySections,
    int SkippedSections,
    long AuxiliaryTextBytes,
    int PageCount,
    IReadOnlyList<int> PageTextOffsets,
    IReadOnlyList<string> Warnings,
    TimeSpan ExtractionTime);

public enum ContentBaseKind
{
    A_Text,
    B_TextWordFts,
    C_IndexOnly,
    D1_CompressedContentless,
    D2_CompressedView,
    D2B_CompressedViewBrotli,
    E_TextTrigram
}

public sealed record StorageSnapshot(
    long DatabaseBytes,
    long PageBytes,
    long ContentBytes,
    long FtsBytes,
    long FreeBytes,
    long OtherBytes,
    long WalBytes,
    long ShmBytes,
    long JournalBytes,
    bool PageAccurate)
{
    public long AuxiliaryBytes => WalBytes + ShmBytes + JournalBytes;
}

public sealed record ResourceUsage(
    long PeakWorkingSetBytes,
    long PeakPrivateBytes,
    long CurrentWorkingSetBytes,
    long PeakDirectoryBytes,
    TimeSpan CpuTime,
    TimeSpan Duration,
    int Samples)
{
    public static ResourceUsage Empty { get; } = new(0, 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0);
}

public sealed record BaseMeasurement(
    ContentBaseKind Kind,
    string DatabasePath,
    int DocumentCount,
    long TextBytes,
    long CompressedBytes,
    StorageSnapshot Normal,
    StorageSnapshot Optimized,
    StorageSnapshot Compacted,
    long MaxObservedRunDirectoryBytes,
    TimeSpan BuildTime,
    TimeSpan CompressionTime,
    TimeSpan OptimizeTime,
    TimeSpan VacuumTime,
    ResourceUsage BuildResources,
    ResourceUsage TotalResources);

public sealed record CompressionVariant(
    string Algorithm,
    string Level,
    string Unit,
    int UnitBytes,
    long OriginalBytes,
    long CompressedBytes,
    TimeSpan CompressTime,
    TimeSpan DecompressTime,
    long PeakWorkingSetBytes,
    int Units);

public sealed record BlockLocatorMeasurement(
    int BlockBytes,
    string Target,
    int Blocks,
    int BlocksRead,
    long BytesRead,
    double LocateP50Ms,
    double LocateP95Ms,
    double AllP50Ms,
    double AllP95Ms,
    bool Found);

public sealed record QueryMeasurement(
    string Base,
    string Label,
    string Query,
    int Matches,
    int Expected,
    bool SetVerified,
    double PageP50Ms,
    double PageP95Ms,
    double? FragmentP50Ms,
    double? FragmentP95Ms,
    double? ReadP50Ms,
    double? ReadP95Ms,
    double? DecompressP50Ms,
    double? DecompressP95Ms,
    double? SelectP50Ms,
    double? SelectP95Ms,
    double? FreshConnectionP50Ms,
    double? FreshConnectionP95Ms,
    int FragmentDocuments,
    int FragmentsVerified,
    int InflateCallsPerRun,
    string Note);

public sealed record BaseQueryResources(string Base, ResourceUsage Usage, long InflateCalls);

public sealed record NativeCheck(string Base, bool Passed, string Message);

public sealed record PhraseNativeCheck(
    string Base,
    string Label,
    int Documents,
    int NativeVerified,
    double NativeP50Ms,
    double NativeP95Ms,
    double OwnP50Ms,
    double OwnP95Ms,
    string Chosen,
    string Note);

public sealed record SnippetCheck(
    string Base,
    string Label,
    int Documents,
    int Verified,
    IReadOnlyList<string> Failures);

public sealed record MutationCheck(string Base, bool Passed, string Message);

public sealed record RebuildCheck(
    string Base,
    bool Passed,
    string Message,
    int Documents,
    int InflateCalls);

public sealed record ConcurrencyResult(
    string Base,
    bool SearchesCompleted,
    int Searches,
    int StaleResults,
    int BatchDocuments,
    bool Cancelled,
    bool ChildKilled,
    bool IntegrityOk,
    bool FtsIntegrityOk,
    bool RebuildOk,
    string Message);

public sealed record QueryBenchmarkResult(
    IReadOnlyList<QueryMeasurement> Queries,
    IReadOnlyList<SnippetCheck> Snippets,
    IReadOnlyList<PhraseNativeCheck> PhraseNatives,
    IReadOnlyList<MutationCheck> Mutations,
    IReadOnlyList<RebuildCheck> Rebuilds,
    IReadOnlyList<NativeCheck> Natives,
    IReadOnlyList<ConcurrencyResult> Concurrency,
    IReadOnlyList<BaseQueryResources> Resources,
    int Runs,
    int Warmup,
    IReadOnlyList<string> Issues);

public sealed record ExtractionSummary(
    int Selected,
    int Processed,
    int NoText,
    int Limited,
    int Encrypted,
    int Failed,
    long SelectedBytes,
    long ProcessedBytes,
    long TextBytes,
    long AuxiliaryTextBytes,
    int SkippedSections,
    TimeSpan WallTime,
    TimeSpan SumTime,
    ResourceUsage ExtractionResources);
