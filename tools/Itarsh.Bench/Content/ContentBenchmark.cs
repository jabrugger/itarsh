using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public static class ContentBenchmark
{
    public static async Task<int> RunAsync(string[] args)
    {
        var options = ContentBenchOptions.Parse(args);

        if (options.ShowHelp)
        {
            Console.WriteLine(options.HelpText);
            return 0;
        }

        if (!Directory.Exists(options.InputPath))
        {
            Console.Error.WriteLine($"No existe la carpeta de entrada: {options.InputPath}");
            return 2;
        }

        var allEpubs = Directory
            .EnumerateFiles(options.InputPath, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        if (allEpubs.Count == 0)
        {
            Console.Error.WriteLine("No se encontraron EPUB en la carpeta de entrada.");
            return 2;
        }

        var selected = SelectSample(allEpubs, options.SampleSize, options.Seed);
        var runDirectory = Path.Combine(
            options.OutputPath,
            "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

        Directory.CreateDirectory(runDirectory);

        Console.WriteLine($"Modo contenido · entrada: {options.InputPath}");
        Console.WriteLine($"EPUB encontrados: {allEpubs.Count:N0} · seleccionados: {selected.Count:N0} · semilla: {options.Seed}");
        Console.WriteLine($"Salida: {runDirectory}");
        Console.WriteLine();

        var extractionWatch = Stopwatch.StartNew();
        var outcomes = new List<ExtractionOutcome>();
        var processed = new List<ExtractedContent>();

        for (var index = 0; index < selected.Count; index++)
        {
            var outcome = EpubTextExtractor.Extract(selected[index], options.Limits, CancellationToken.None);
            outcomes.Add(outcome);

            if (outcome is { Status: ExtractionStatus.Processed, Content: not null })
            {
                processed.Add(outcome.Content);
            }

            if ((index + 1) % 10 == 0 || index + 1 == selected.Count)
            {
                Console.WriteLine($"Extraídos {index + 1:N0} / {selected.Count:N0}…");
            }
        }

        extractionWatch.Stop();

        var selectedBytes = selected.Sum(path => new FileInfo(path).Length);
        var processedBytes = processed.Sum(document => document.OriginalBytes);
        var textBytes = processed.Sum(document => document.TextBytes);
        var failed = outcomes.Count(outcome => outcome.Status == ExtractionStatus.Failed);
        var limited = outcomes.Count(outcome => outcome.Status == ExtractionStatus.Limited);
        var skippedSpineItems = outcomes.Sum(outcome => outcome.SkippedSpineItems);
        var extractionTime = ExtractionTime(outcomes);

        Console.WriteLine();
        Console.WriteLine(
            $"Seleccionados: {selected.Count:N0} · procesados: {processed.Count:N0} · " +
            $"fallidos: {failed:N0} · limitados: {limited:N0} · ítems de spine omitidos: {skippedSpineItems:N0}");
        Console.WriteLine(
            $"EPUB originales: {FormatBytes(selectedBytes)} · procesados: {FormatBytes(processedBytes)} · " +
            $"texto UTF-8: {FormatBytes(textBytes)} · extracción: {extractionTime.TotalSeconds:N1} s");

        WriteDocuments(runDirectory, outcomes);

        if (processed.Count == 0)
        {
            Console.Error.WriteLine("Ningún EPUB produjo texto; no se construyen bases.");
            return 1;
        }

        var databases = new List<(ContentBaseKind Kind, string DatabasePath)>();
        var measurements = new List<BaseMeasurement>();

        foreach (var kind in Enum.GetValues<ContentBaseKind>())
        {
            var databasePath = Path.Combine(runDirectory, $"{kind}.db");

            try
            {
                var measurement = await ContentDatabaseBuilder.BuildAsync(
                    kind,
                    processed,
                    databasePath,
                    CancellationToken.None);

                measurements.Add(measurement);
                databases.Add((kind, databasePath));
                Console.WriteLine(
                    $"{kind}: {FormatBytes(measurement.NormalBytes)} normal · " +
                    $"{FormatBytes(measurement.CompactedBytes)} compacta · " +
                    $"construcción {measurement.BuildTime.TotalSeconds:N1} s");
            }
            catch (Exception exception) when (exception is SqliteException or InvalidOperationException)
            {
                Console.Error.WriteLine($"{kind}: no se pudo construir: {exception.Message}");
            }
        }

        if (databases.Count == 0)
        {
            Console.Error.WriteLine("No se pudo construir ninguna base.");
            return 1;
        }

        var queryResult = ContentQueryBenchmark.Run(
            databases,
            processed,
            options.Runs,
            options.Warmup,
            CancellationToken.None);

        WriteBases(runDirectory, measurements);
        WriteQueries(runDirectory, queryResult);
        WriteSummary(runDirectory, options, selected.Count, processed, failed, limited, skippedSpineItems,
            selectedBytes, processedBytes, textBytes, extractionWatch.Elapsed, extractionTime, measurements, queryResult);

        PrintBaseTable(measurements);
        PrintQueryTable(queryResult);
        PrintSnippets(queryResult);
        Console.WriteLine($"Mutación D: {(queryResult.Mutation.Passed ? "OK" : "FALLÓ")} · {queryResult.Mutation.Message}");

        if (queryResult.Issues.Count > 0)
        {
            Console.WriteLine($"Verificación: {queryResult.Issues.Count} discrepancia(s) entre FTS y el texto extraído.");
        }

        Console.WriteLine();
        Console.WriteLine($"Resultados detallados: {runDirectory}");
        Console.WriteLine("No se modificaron los EPUB de entrada.");

        if (!options.Keep)
        {
            TryDelete(runDirectory);
            Console.WriteLine("La carpeta de resultados se eliminó (usá --keep para conservarla).");
        }

        return 0;
    }

    private static List<string> SelectSample(IReadOnlyList<string> paths, int sampleSize, int seed)
    {
        if (sampleSize <= 0 || sampleSize >= paths.Count)
        {
            return paths.ToList();
        }

        var shuffled = paths.ToList();
        var random = new Random(seed);

        for (var index = shuffled.Count - 1; index > 0; index--)
        {
            var other = random.Next(index + 1);
            (shuffled[index], shuffled[other]) = (shuffled[other], shuffled[index]);
        }

        return shuffled
            .Take(sampleSize)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
    }

    private static TimeSpan ExtractionTime(IReadOnlyList<ExtractionOutcome> outcomes) =>
        TimeSpan.FromTicks(outcomes.Sum(outcome => outcome.Elapsed.Ticks));

    private static void WriteDocuments(string runDirectory, IReadOnlyList<ExtractionOutcome> outcomes)
    {
        var builder = new StringBuilder();
        builder.AppendLine("ruta,estado,bytes_originales,bytes_texto,spine_procesados,spine_omitidos,ms,mensaje");

        for (var index = 0; index < outcomes.Count; index++)
        {
            var outcome = outcomes[index];
            var content = outcome.Content;
            builder.AppendLine(string.Join(',',
                Escape(outcome.SourcePath),
                outcome.Status,
                outcome.OriginalBytes,
                content?.TextBytes ?? 0,
                content?.SpineItems ?? 0,
                outcome.SkippedSpineItems,
                outcome.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                Escape(outcome.Message)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "documents.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteBases(string runDirectory, IReadOnlyList<BaseMeasurement> measurements)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "base,normal_bytes,optimizada_bytes,compacta_bytes,contenido_bytes,fts_bytes,resto_bytes," +
            "wal_bytes,shm_bytes,paginas_bytes,construccion_ms,compresion_ms,optimizacion_ms,vacuum_ms");

        foreach (var measurement in measurements)
        {
            builder.AppendLine(string.Join(',',
                measurement.Kind,
                measurement.NormalBytes,
                measurement.OptimizedBytes,
                measurement.CompactedBytes,
                measurement.ContentBytes,
                measurement.FtsBytes,
                measurement.OtherBytes,
                measurement.WalBytes,
                measurement.ShmBytes,
                measurement.PageBytes,
                measurement.BuildTime.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
                measurement.CompressionTime.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
                measurement.OptimizeTime.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture),
                measurement.VacuumTime.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "bases.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteQueries(string runDirectory, QueryBenchmarkResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("base,consulta,query,coincidencias,esperadas,verificada,p50_ms,p95_ms,repeticiones");

        foreach (var query in result.Queries)
        {
            builder.AppendLine(string.Join(',',
                query.Base,
                Escape(query.Label),
                Escape(query.Query),
                query.Matches,
                query.Expected,
                query.Verified,
                query.P50Ms.ToString("F2", CultureInfo.InvariantCulture),
                query.P95Ms.ToString("F2", CultureInfo.InvariantCulture),
                query.Runs));
        }

        File.WriteAllText(Path.Combine(runDirectory, "queries.csv"), builder.ToString(), Encoding.UTF8);

        var snippets = new StringBuilder();
        snippets.AppendLine("consulta,documentos,verificados,p50_ms,p95_ms,advertencia");

        foreach (var snippet in result.Snippets)
        {
            snippets.AppendLine(string.Join(',',
                Escape(snippet.QueryLabel),
                snippet.Documents,
                snippet.Verified,
                snippet.P50Ms.ToString("F2", CultureInfo.InvariantCulture),
                snippet.P95Ms.ToString("F2", CultureInfo.InvariantCulture),
                Escape(snippet.Warning)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "snippets.csv"), snippets.ToString(), Encoding.UTF8);
    }

    private static void WriteSummary(
        string runDirectory,
        ContentBenchOptions options,
        int selected,
        IReadOnlyList<ExtractedContent> processed,
        int failed,
        int limited,
        int skippedSpineItems,
        long selectedBytes,
        long processedBytes,
        long textBytes,
        TimeSpan extractionWall,
        TimeSpan extractionTime,
        IReadOnlyList<BaseMeasurement> measurements,
        QueryBenchmarkResult queryResult)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Itarsh · banco de contenido");
        builder.AppendLine();
        builder.AppendLine($"Entrada: {options.InputPath}");
        builder.AppendLine($"Semilla: {options.Seed} · muestra: {options.SampleSize} · seleccionados: {selected}");
        builder.AppendLine($"Procesados: {processed.Count} · fallidos: {failed} · limitados: {limited}");
        builder.AppendLine($"Ítems de spine omitidos: {skippedSpineItems}");
        builder.AppendLine($"EPUB originales: {FormatBytes(selectedBytes)}");
        builder.AppendLine($"EPUB procesados: {FormatBytes(processedBytes)}");
        builder.AppendLine($"Texto UTF-8: {FormatBytes(textBytes)}");
        builder.AppendLine($"Extracción (suma): {extractionTime.TotalSeconds:N2} s · pared: {extractionWall.TotalSeconds:N2} s");
        builder.AppendLine();
        builder.AppendLine("## Bases");
        builder.AppendLine();
        builder.AppendLine("| Base | Normal | Optimizada | Compacta | Contenido | FTS | Resto | WAL | SHM | Construcción | Compresión | Optimización | Vacuum |");
        builder.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        foreach (var measurement in measurements)
        {
            builder.AppendLine(
                $"| {measurement.Kind} | {FormatBytes(measurement.NormalBytes)} | {FormatBytes(measurement.OptimizedBytes)} | " +
                $"{FormatBytes(measurement.CompactedBytes)} | {FormatBytes(measurement.ContentBytes)} | " +
                $"{FormatBytes(measurement.FtsBytes)} | {FormatBytes(measurement.OtherBytes)} | " +
                $"{FormatBytes(measurement.WalBytes)} | {FormatBytes(measurement.ShmBytes)} | " +
                $"{measurement.BuildTime.TotalSeconds:N2} s | {measurement.CompressionTime.TotalSeconds:N2} s | " +
                $"{measurement.OptimizeTime.TotalSeconds:N2} s | {measurement.VacuumTime.TotalSeconds:N2} s |");
        }

        builder.AppendLine();
        builder.AppendLine("## Consultas");
        builder.AppendLine();
        builder.AppendLine("| Base | Consulta | Coincidencias | Esperadas | Verificada | p50 | p95 |");
        builder.AppendLine("| --- | --- | ---: | ---: | --- | ---: | ---: |");

        foreach (var query in queryResult.Queries)
        {
            builder.AppendLine(
                $"| {query.Base} | {query.Label} | {query.Matches} | {query.Expected} | " +
                $"{(query.Verified ? "sí" : "no")} | {query.P50Ms:N2} ms | {query.P95Ms:N2} ms |");
        }

        builder.AppendLine();
        builder.AppendLine("## Fragmentos D");
        builder.AppendLine();

        foreach (var snippet in queryResult.Snippets)
        {
            builder.AppendLine(
                $"- {snippet.QueryLabel}: {snippet.Verified}/{snippet.Documents} verificados, " +
                $"p50 {snippet.P50Ms:N2} ms, p95 {snippet.P95Ms:N2} ms. {snippet.Warning}");
        }

        builder.AppendLine();
        builder.AppendLine($"Mutación D: {(queryResult.Mutation.Passed ? "OK" : "FALLÓ")} · {queryResult.Mutation.Message}");
        builder.AppendLine();
        builder.AppendLine("## Notas de interpretación");
        builder.AppendLine();
        builder.AppendLine("- Un EPUB es una sola fila de `documents`; el texto del spine se concatena con dos saltos de línea. Las frases pueden cruzar capítulos.");
        builder.AppendLine("- B, C y D usan FTS5 `unicode61 remove_diacritics 2` con `detail=full`; E usa `trigram remove_diacritics 2`. Las consultas de E son de subcadena y no tienen la misma semántica que las de palabra/frase. La fila de frase de E puede no coincidir y se informa como referencia.");
        builder.AppendLine("- C no conserva texto: sólo sirve como cota mínima de índice, sin fragmentos.");
        builder.AppendLine("- D comprime el texto con zlib en SQLite y usa un índice FTS5 contentless; los fragmentos se obtienen descomprimiendo sólo los resultados de la página.");
        builder.AppendLine("- El espacio temporal máximo no se midió de forma fiable.");

        File.WriteAllText(Path.Combine(runDirectory, "summary.md"), builder.ToString(), Encoding.UTF8);
    }

    private static void PrintBaseTable(IReadOnlyList<BaseMeasurement> measurements)
    {
        Console.WriteLine();
        Console.WriteLine("Base                         Normal   Optim.  Compacta  Contenido     FTS    Resto   Build");
        Console.WriteLine("-----------------------------------------------------------------------------------------");

        foreach (var measurement in measurements)
        {
            Console.WriteLine(
                $"{measurement.Kind,-26} {FormatBytes(measurement.NormalBytes),8} {FormatBytes(measurement.OptimizedBytes),8} " +
                $"{FormatBytes(measurement.CompactedBytes),8} {FormatBytes(measurement.ContentBytes),9} " +
                $"{FormatBytes(measurement.FtsBytes),7} {FormatBytes(measurement.OtherBytes),7} {measurement.BuildTime.TotalSeconds,6:N1}s");
        }
    }

    private static void PrintQueryTable(QueryBenchmarkResult result)
    {
        if (result.Queries.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Consultas FTS (primer página):");
        Console.WriteLine("Base                         Consulta              Coinc.  Esper.  p50      p95");

        foreach (var query in result.Queries)
        {
            Console.WriteLine(
                $"{query.Base,-26} {query.Label,-20} {query.Matches,6} {query.Expected,7} " +
                $"{query.P50Ms,6:N2}ms {query.P95Ms,6:N2}ms{(query.Verified ? string.Empty : "  !")}");
        }
    }

    private static void PrintSnippets(QueryBenchmarkResult result)
    {
        if (result.Snippets.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Fragmentos D (descompresión + recorte):");

        foreach (var snippet in result.Snippets)
        {
            Console.WriteLine(
                $"{snippet.QueryLabel,-20} {snippet.Verified}/{snippet.Documents} docs · " +
                $"p50 {snippet.P50Ms:N2} ms · p95 {snippet.P95Ms:N2} ms");
        }
    }

    private static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024.0 / 1024 / 1024:N2} GB"
        : bytes >= 1024L * 1024
            ? $"{bytes / 1024.0 / 1024:N1} MB"
            : bytes >= 1024
                ? $"{bytes / 1024.0:N1} KB"
                : $"{bytes} B";

    private static string Escape(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
