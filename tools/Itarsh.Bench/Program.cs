using System.Diagnostics;
using System.Globalization;
using Itarsh.Bench.Content;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Services;
using Itarsh.Infrastructure.FileSystem;
using Itarsh.Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

if (args.Length >= 4 && args[0].Equals("--child-mutate", StringComparison.Ordinal))
{
    var kind = Enum.GetValues<ContentBaseKind>()
        .FirstOrDefault(value => value.ToString().Equals(args[2], StringComparison.OrdinalIgnoreCase));

    if (kind == default)
    {
        return 2;
    }

    return ChildMutations.Run(args[1], kind, int.Parse(args[3], CultureInfo.InvariantCulture));
}

if (args.Any(argument => argument.Equals("--content", StringComparison.Ordinal)))
{
    return await ContentBenchmark.RunAsync(args);
}

var options = BenchOptions.Parse(args);

if (options.ShowHelp)
{
    Console.WriteLine("""
        Uso:
          dotnet run -c Release --project tools/Itarsh.Bench -- [opciones]

        Opciones:
          --files N          Archivos sintéticos a insertar (por defecto 50000).
          --scan RUTA        Escanear una carpeta real en lugar de insertar datos sintéticos.
          --db RUTA          Base SQLite a usar. Por defecto se crea una temporal.
          --overwrite        Permite usar una base existente con --db.
          --runs N           Repeticiones por consulta (por defecto 8).
          --keep             Conserva la carpeta temporal al terminar.
          --content RUTA     Analiza EPUB y compara almacenamiento de contenido.
          --help             Muestra esta ayuda.
        """);
    return 0;
}

var temporaryDirectory = options.DatabasePath is null
    ? Path.Combine(Path.GetTempPath(), "itarsh-bench", Guid.NewGuid().ToString("N"))
    : null;

var databasePath = options.DatabasePath
    ?? Path.Combine(temporaryDirectory!, "catalog.db");

if (File.Exists(databasePath) && !options.Overwrite)
{
    Console.Error.WriteLine($"La base ya existe: {databasePath}. Usá --overwrite para reemplazarla.");
    return 2;
}

if (options.Overwrite)
{
    DeleteDatabase(databasePath);
}

var syntheticRoot = options.ScanPath is null
    ? Path.Combine(Path.GetTempPath(), "itarsh-bench", "root-" + Guid.NewGuid().ToString("N"))
    : null;

var rootPath = options.ScanPath ?? syntheticRoot!;

Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
Directory.CreateDirectory(rootPath);

var factory = new SqliteConnectionFactory(SqliteCatalogOptions.ForFile(databasePath));

try
{
    var store = new SqliteCatalogStore(factory);
    await store.EnsureCreatedAsync();

    var root = await store.AddRootAsync(rootPath);
    var clock = Stopwatch.StartNew();

    if (options.ScanPath is not null)
    {
        var service = new CatalogService(
            store,
            new FileSystemEnumerator(new WindowsFileIdentityReader()),
            new SqliteSearchService(factory),
            SystemClock.Instance);

        var report = await service.ScanAsync(root.Id);
        clock.Stop();

        Console.WriteLine($"Modo: escaneo real de {options.ScanPath}");
        Console.WriteLine($"Archivos: {report.Found:N0} · nuevos: {report.Added:N0} · {report.Duration.TotalMilliseconds:N0} ms");
    }
    else
    {
        await InsertSyntheticAsync(store, root.Id, options.Files);
        clock.Stop();

        Console.WriteLine($"Modo: sintético ({options.Files:N0} archivos)");
        Console.WriteLine($"Inserción por lotes: {clock.Elapsed.TotalSeconds:N1} s");
    }

    Checkpoint(factory);

    var databaseBytes = new FileInfo(databasePath).Length;
    Console.WriteLine($"Base: {databaseBytes / 1024.0 / 1024.0:N1} MB · {databasePath}");
    Console.WriteLine($"Índice FTS trigram (aprox.): {FormatBytes(IndexOfFts(factory))}");

    var tokens = SampleTokens(factory);
    var search = new SqliteSearchService(factory);

    Console.WriteLine();
    Console.WriteLine($"Consultas (límite {SearchQuery.DefaultLimit}, {options.Runs} repeticiones):");
    Measure("Sin texto (primera página)", "", search, options.Runs);
    Measure("Nombre o título", tokens.LongTerm, search, options.Runs);
    Measure("Fragmento de nombre", tokens.Fragment, search, options.Runs);
    Measure("Fragmento de ruta", tokens.PathTerm, search, options.Runs);
    Measure("Mixta larga + corta", $"{tokens.Fragment} {tokens.ShortTerm}", search, options.Runs);
    Measure("Solo término corto", tokens.ShortTerm, search, options.Runs);

    Console.WriteLine();
    await MeasurePaginationAsync(search, options.Runs);

    return 0;
}
finally
{
    factory.Dispose();

    if (syntheticRoot is not null)
    {
        TryDelete(syntheticRoot);
    }

    if (temporaryDirectory is not null && !options.Keep)
    {
        TryDelete(temporaryDirectory);
    }
    else if (options.Keep && temporaryDirectory is not null)
    {
        Console.WriteLine($"Directorio temporal conservado: {temporaryDirectory}");
    }
}

static async Task InsertSyntheticAsync(SqliteCatalogStore store, Guid rootId, int totalFiles)
{
    const int batchSize = 500;
    var planner = new ScanPlanner(await store.LoadScanSnapshotAsync(rootId), _ => false);
    var now = DateTimeOffset.UtcNow;

    for (var start = 0; start < totalFiles; start += batchSize)
    {
        var count = Math.Min(batchSize, totalFiles - start);
        var files = Enumerable.Range(start, count).Select(index => new ScannedFile
        {
            RelativePath = $"grupo-{index % 50:00}/documento-{index:000000}.pdf",
            Name = $"documento-{index:000000}.pdf",
            Extension = "pdf",
            SizeBytes = index,
            CreatedUtc = now.AddMinutes(-index),
            ModifiedUtc = now.AddMinutes(-index)
        }).ToArray();

        var batch = planner.PlanBatch(files);
        await store.ApplyScanBatchAsync(rootId, batch, now);
    }

    await store.CompleteScanAsync(rootId, planner.Complete(complete: true), complete: true, now);
}

static void Measure(string label, string text, SqliteSearchService search, int runs)
{
    _ = search.SearchAsync(new SearchQuery { Text = text }).GetAwaiter().GetResult();

    var times = new List<double>(runs);

    for (var run = 0; run < runs; run++)
    {
        var timer = Stopwatch.StartNew();
        _ = search.SearchAsync(new SearchQuery { Text = text }).GetAwaiter().GetResult();
        times.Add(timer.Elapsed.TotalMilliseconds);
    }

    times.Sort();
    var p50 = times[times.Count / 2];
    var p95 = times[Math.Min(times.Count - 1, (int)Math.Ceiling(times.Count * 0.95) - 1)];

    Console.WriteLine($"  {label,-30} p50 {p50,7:N1} ms   p95 {p95,7:N1} ms");
}

static async Task MeasurePaginationAsync(SqliteSearchService search, int runs)
{
    var pages = 20;
    var totals = new List<double>(runs);

    for (var run = 0; run < runs; run++)
    {
        var timer = Stopwatch.StartNew();
        SearchCursor? cursor = null;
        var pageCount = 0;

        do
        {
            var page = await search.SearchAsync(new SearchQuery { Cursor = cursor });
            cursor = page.NextCursor;
            pageCount++;
        } while (cursor is not null && pageCount < pages);

        totals.Add(timer.Elapsed.TotalMilliseconds);
    }

    totals.Sort();
    var p50 = totals[totals.Count / 2];
    Console.WriteLine($"  {"Paginación por cursor",-30} {pages} páginas: p50 {p50,7:N1} ms   ({p50 / pages:N1} ms/página)");
}

static (string LongTerm, string Fragment, string PathTerm, string ShortTerm) SampleTokens(SqliteConnectionFactory factory)
{
    using var connection = factory.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT name, relative_path FROM files WHERE state = 'present' LIMIT 1;";
    using var reader = command.ExecuteReader();

    if (!reader.Read())
    {
        return ("documento", "docu", "grupo", "do");
    }

    var name = Path.GetFileNameWithoutExtension(reader.GetString(0));
    var relativePath = reader.GetString(1);
    var folder = relativePath.Split('\\', '/').FirstOrDefault(part => part.Length >= 3) ?? "grupo";

    var longTerm = name.Length >= 5 ? name : "documento";
    var fragment = longTerm.Length > 5 ? longTerm[1..Math.Min(5, longTerm.Length)] : longTerm;
    var shortTerm = longTerm.Length >= 2 ? longTerm[..2] : "do";

    return (longTerm, fragment, folder, shortTerm);
}

static long? IndexOfFts(SqliteConnectionFactory factory)
{
    using var connection = factory.Open();

    try
    {
        using var dbstat = connection.CreateCommand();
        dbstat.CommandText = "SELECT COALESCE(SUM(pgsize), 0) FROM dbstat WHERE name LIKE 'files_fts%';";
        return Convert.ToInt64(dbstat.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    catch (SqliteException)
    {
        // SQLite sin dbstat: se aproxima con las tablas internas de FTS5.
        try
        {
            using var fallback = connection.CreateCommand();
            fallback.CommandText = """
                SELECT
                    (SELECT COALESCE(SUM(LENGTH(block)), 0) FROM files_fts_data) +
                    (SELECT COALESCE(SUM(LENGTH(term)), 0) FROM files_fts_idx) +
                    (SELECT COALESCE(SUM(LENGTH(sz)), 0) FROM files_fts_docsize);
                """;
            return Convert.ToInt64(fallback.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (SqliteException)
        {
            return null;
        }
    }
}

static void Checkpoint(SqliteConnectionFactory factory)
{
    using var connection = factory.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
    command.ExecuteNonQuery();
}

static void DeleteDatabase(string databasePath)
{
    foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
    {
        try
        {
            File.Delete(databasePath + suffix);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

static string FormatBytes(long? bytes) => bytes is null
    ? "no medible"
    : $"{bytes.Value / 1024.0 / 1024.0:N1} MB";

static void TryDelete(string directory)
{
    try
    {
        Directory.Delete(directory, recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
    }
}

internal sealed record BenchOptions(
    int Files,
    string? ScanPath,
    string? DatabasePath,
    bool Overwrite,
    int Runs,
    bool Keep,
    bool ShowHelp)
{
    public static BenchOptions Parse(string[] args)
    {
        var files = 50_000;
        string? scanPath = null;
        string? databasePath = null;
        var overwrite = false;
        var runs = 8;
        var keep = false;
        var help = false;

        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--files" when index + 1 < args.Length:
                    files = int.Parse(args[++index], CultureInfo.InvariantCulture);
                    break;
                case "--scan" when index + 1 < args.Length:
                    scanPath = Path.GetFullPath(args[++index]);
                    break;
                case "--db" when index + 1 < args.Length:
                    databasePath = Path.GetFullPath(args[++index]);
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                case "--runs" when index + 1 < args.Length:
                    runs = Math.Max(1, int.Parse(args[++index], CultureInfo.InvariantCulture));
                    break;
                case "--keep":
                    keep = true;
                    break;
                case "--help":
                case "-h":
                    help = true;
                    break;
                default:
                    throw new ArgumentException($"Opción desconocida: {args[index]}");
            }
        }

        return new BenchOptions(files, scanPath, databasePath, overwrite, runs, keep, help);
    }
}
