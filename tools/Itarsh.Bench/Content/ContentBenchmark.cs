using System.Diagnostics;
using System.IO.Compression;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public static class ContentBenchmark
{
    public static Task<int> RunAsync(string[] args)
    {
        var options = ContentBenchOptions.Parse(args);

        if (options.ShowHelp)
        {
            Console.WriteLine(options.HelpText);
            return Task.FromResult(0);
        }

        if (!Directory.Exists(options.InputPath))
        {
            Console.Error.WriteLine($"No existe la carpeta de entrada: {options.InputPath}");
            return Task.FromResult(2);
        }

        var allFiles = Directory
            .EnumerateFiles(options.InputPath, "*", SearchOption.AllDirectories)
            .Where(path => IsSupported(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

        if (allFiles.Count == 0)
        {
            Console.Error.WriteLine("No se encontraron EPUB ni PDF en la carpeta de entrada.");
            return Task.FromResult(2);
        }

        var selected = SelectSample(allFiles, options.SampleSize, options.Seed);
        var runDirectory = Path.Combine(
            options.OutputPath,
            "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
        var corpusDirectory = Path.Combine(runDirectory, "corpus");

        Directory.CreateDirectory(runDirectory);
        Directory.CreateDirectory(corpusDirectory);

        using var runMonitor = new ResourceMonitor(runDirectory);
        var exit = 1;

        try
        {
            exit = RunCore(options, selected, allFiles.Count, runDirectory, corpusDirectory, runMonitor);
            return Task.FromResult(exit);
        }
        finally
        {
            // El corpus extraído no se conserva: es material temporal con
            // contenido de los documentos.
            TryDeleteDirectory(corpusDirectory);

            if (!options.Keep)
            {
                TryDeleteDirectory(runDirectory);
            }
        }
    }

    private static int RunCore(
        ContentBenchOptions options,
        IReadOnlyList<string> selected,
        int foundCount,
        string runDirectory,
        string corpusDirectory,
        ResourceMonitor runMonitor)
    {
        Console.WriteLine($"Modo contenido · entrada: {options.InputPath}");
        Console.WriteLine(
            $"Archivos encontrados: {foundCount:N0} · seleccionados: {selected.Count:N0} · " +
            $"semilla: {options.Seed}");
        Console.WriteLine($"Salida: {runDirectory}");
        Console.WriteLine();

        var extractionWatch = Stopwatch.StartNew();
        using var extractionMonitor = new ResourceMonitor(runDirectory);
        var outcomes = new List<ExtractionOutcome>();
        var documents = new List<ExtractedDocument>();
        var pageRows = new List<(int Seq, int Page, int Offset)>();

        for (var index = 0; index < selected.Count; index++)
        {
            var path = selected[index];
            var outcome = ExtractFile(path, options.Limits, CancellationToken.None);
            outcomes.Add(outcome);

            if (outcome is { Status: ExtractionStatus.Processed, Content: not null })
            {
                var content = outcome.Content;
                var seq = documents.Count + 1;
                var textPath = Path.Combine(corpusDirectory, $"{seq:D5}.txt");
                File.WriteAllText(textPath, content.Text, new UTF8Encoding(false));

                documents.Add(new ExtractedDocument(
                    seq,
                    content.SourcePath,
                    content.Format,
                    content.Title,
                    content.Language,
                    textPath,
                    content.OriginalBytes,
                    content.TextBytes,
                    content.Sections,
                    content.AuxiliarySections,
                    content.SkippedSections,
                    content.AuxiliaryTextBytes,
                    content.PageCount,
                    content.PageTextOffsets,
                    content.Warnings,
                    content.ExtractionTime));

                for (var page = 0; page < content.PageTextOffsets.Count; page++)
                {
                    if (content.PageTextOffsets[page] >= 0)
                    {
                        pageRows.Add((seq, page + 1, content.PageTextOffsets[page]));
                    }
                }
            }

            if ((index + 1) % 10 == 0 || index + 1 == selected.Count)
            {
                Console.WriteLine($"Extraídos {index + 1:N0} / {selected.Count:N0}…");
            }
        }

        extractionWatch.Stop();
        var extractionResources = extractionMonitor.Stop();

        var summary = Summarize(
            selected, outcomes, documents, extractionWatch.Elapsed, extractionResources);
        WriteDocuments(runDirectory, outcomes, documents);
        WritePages(runDirectory, pageRows);

        Console.WriteLine();
        Console.WriteLine(
            $"Procesados: {summary.Processed:N0} · sin texto: {summary.NoText:N0} · " +
            $"limitados: {summary.Limited:N0} · cifrados: {summary.Encrypted:N0} · " +
            $"fallidos: {summary.Failed:N0}");
        Console.WriteLine(
            $"Originales: {ContentCompression.FormatBytes(summary.SelectedBytes)} · " +
            $"procesados: {ContentCompression.FormatBytes(summary.ProcessedBytes)} · " +
            $"texto UTF-8: {ContentCompression.FormatBytes(summary.TextBytes)}");
        Console.WriteLine(
            $"Extracción: {summary.WallTime.TotalSeconds:N2} s de pared · " +
            $"{summary.SumTime.TotalSeconds:N2} s sumados por archivo");

        if (documents.Count == 0)
        {
            Console.Error.WriteLine("Ningún archivo produjo texto; no se construyen bases.");
            WriteSummary(
                runDirectory,
                options,
                summary,
                Array.Empty<BaseMeasurement>(),
                Array.Empty<CompressionVariant>(),
                Array.Empty<BlockLocatorMeasurement>(),
                null,
                runMonitor.Stop(),
                new List<string> { "No hubo documentos procesados." });
            return 1;
        }

        var plan = CorpusPlanner.Plan(documents);
        var databases = new List<(ContentBaseKind Kind, string DatabasePath)>();
        var measurements = new List<BaseMeasurement>();
        var issues = new List<string>();

        var kinds = options.OnlyKinds.Count > 0
            ? options.OnlyKinds
            : Enum.GetValues<ContentBaseKind>();

        foreach (var kind in kinds)
        {
            var directory = Path.Combine(runDirectory, "bases", kind.ToString());
            Directory.CreateDirectory(directory);
            var databasePath = Path.Combine(directory, $"{kind}.db");

            try
            {
                var measurement = ContentDatabaseBuilder.Build(
                    kind,
                    documents,
                    databasePath,
                    CancellationToken.None);
                measurements.Add(measurement);
                databases.Add((kind, databasePath));
                Console.WriteLine(
                    $"{kind}: {ContentCompression.FormatBytes(measurement.Compacted.DatabaseBytes)} " +
                    $"compacta · construcción {measurement.BuildTime.TotalSeconds:N2} s");
            }
            catch (Exception exception) when (exception is SqliteException or InvalidOperationException
                or IOException)
            {
                issues.Add($"{kind}: no se pudo construir: {exception.Message}");
                Console.Error.WriteLine($"{kind}: no se pudo construir: {exception.Message}");
            }
        }

        if (databases.Count == 0)
        {
            WriteSummary(runDirectory, options, summary, measurements,
                Array.Empty<CompressionVariant>(), Array.Empty<BlockLocatorMeasurement>(), null,
                runMonitor.Stop(), issues);
            return 1;
        }

        var compression = options.SkipCompression
            ? new List<CompressionVariant>()
            : MeasureCompression(documents, options.BlockSizes);
        var blockLocators = options.SkipCompression
            ? new List<BlockLocatorMeasurement>()
            : MeasureBlockLocator(documents, options.BlockSizes);
        var queryResult = ContentQueryBenchmark.Run(
            databases,
            plan,
            options.Runs,
            options.Warmup,
            Path.Combine(runDirectory, "checks"),
            options.SkipConcurrency,
            CancellationToken.None);

        WriteBases(runDirectory, measurements);
        WriteCompression(runDirectory, compression);
        WriteBlockLocators(runDirectory, blockLocators);
        WriteQueries(runDirectory, queryResult);
        WriteResources(runDirectory, measurements, queryResult, runMonitor, summary.ExtractionResources);
        var finalUsage = runMonitor.Stop();
        WriteSummary(
            runDirectory,
            options,
            summary,
            measurements,
            compression,
            blockLocators,
            queryResult,
            finalUsage,
            issues);

        PrintBases(measurements);
        PrintCompression(compression);
        PrintBlockLocators(blockLocators);
        PrintQueries(queryResult);
        PrintChecks(queryResult);
        PrintRecommendation(measurements, queryResult);

        Console.WriteLine();
        Console.WriteLine($"Resultados detallados: {runDirectory}");
        Console.WriteLine("No se modificaron los archivos de entrada.");
        Console.WriteLine("El corpus extraído se elimina; sólo quedan reportes y bases.");

        return queryResult.Issues.Count == 0 ? 0 : 3;
    }

    private static ExtractionOutcome ExtractFile(
        string path,
        ContentBenchLimits limits,
        CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);

        return extension.Equals(".epub", StringComparison.OrdinalIgnoreCase)
            ? EpubTextExtractor.Extract(path, limits, cancellationToken)
            : PdfTextExtractor.Extract(path, limits, cancellationToken);
    }

    private static ExtractionSummary Summarize(
        IReadOnlyList<string> selected,
        IReadOnlyList<ExtractionOutcome> outcomes,
        IReadOnlyList<ExtractedDocument> documents,
        TimeSpan wallTime,
        ResourceUsage extractionResources)
    {
        return new ExtractionSummary(
            selected.Count,
            Count(outcomes, ExtractionStatus.Processed),
            Count(outcomes, ExtractionStatus.NoText),
            Count(outcomes, ExtractionStatus.Limited),
            Count(outcomes, ExtractionStatus.Encrypted),
            Count(outcomes, ExtractionStatus.Failed),
            selected.Sum(path => new FileInfo(path).Length),
            outcomes.Where(outcome => outcome.Status == ExtractionStatus.Processed)
                .Sum(outcome => outcome.OriginalBytes),
            documents.Sum(document => document.TextBytes),
            documents.Sum(document => document.AuxiliaryTextBytes),
            outcomes.Sum(outcome => outcome.SkippedSections),
            wallTime,
            TimeSpan.FromTicks(outcomes.Sum(outcome => outcome.Elapsed.Ticks)),
            extractionResources);
    }

    private static int Count(IReadOnlyList<ExtractionOutcome> outcomes, ExtractionStatus status) =>
        outcomes.Count(outcome => outcome.Status == status);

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

    private static bool IsSupported(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".epub", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    private static List<CompressionVariant> MeasureCompression(
        IReadOnlyList<ExtractedDocument> documents,
        IReadOnlyList<int> blockSizes)
    {
        var variants = new List<CompressionVariant>
        {
            new("zlib", "SmallestSize", "documento", 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0),
            new("brotli", "q5", "documento", 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0),
            new("brotli", "q9", "documento", 0, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0)
        };

        foreach (var block in blockSizes)
        {
            variants.Add(new("zlib", "SmallestSize", "bloques", block, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0));
            variants.Add(new("brotli", "q5", "bloques", block, 0, 0, TimeSpan.Zero, TimeSpan.Zero, 0, 0));
        }

        var results = new List<CompressionVariant>(variants.Count);

        foreach (var variant in variants)
        {
            Console.WriteLine(
                $"Compresión {variant.Algorithm} {variant.Level} " +
                $"{(variant.Unit == "documento" ? "documento" : $"{variant.UnitBytes / 1024} KiB")}…");

            using var monitor = new ResourceMonitor();
            long originalBytes = 0;
            long compressedBytes = 0;
            var units = 0;
            var compressTicks = 0L;

            foreach (var document in documents)
            {
                var bytes = File.ReadAllBytes(document.TextPath);
                originalBytes += bytes.Length;

                if (variant.Unit == "documento")
                {
                    var watch = Stopwatch.StartNew();
                    var compressed = CompressVariant(variant, bytes);
                    watch.Stop();
                    compressTicks += watch.ElapsedTicks;
                    compressedBytes += compressed.Sum(item => item.Length);
                    units++;
                }
                else
                {
                    var blocks = ContentCompression.SplitBlocks(bytes, variant.UnitBytes);
                    ContentCompression.VerifyBlocks(bytes, blocks);

                    foreach (var block in blocks)
                    {
                        var watch = Stopwatch.StartNew();
                        var compressed = CompressVariant(variant, block);
                        watch.Stop();
                        compressTicks += watch.ElapsedTicks;
                        compressedBytes += compressed.Sum(item => item.Length);
                        units++;
                    }
                }
            }

            var decompressTicks = 0L;

            foreach (var document in documents)
            {
                var bytes = File.ReadAllBytes(document.TextPath);

                if (variant.Unit == "documento")
                {
                    var compressed = CompressVariant(variant, bytes);
                    var watch = Stopwatch.StartNew();
                    var restored = DecompressVariant(variant, compressed);
                    watch.Stop();
                    decompressTicks += watch.ElapsedTicks;
                    VerifyRoundTrip(bytes, restored);
                }
                else
                {
                    var blocks = ContentCompression.SplitBlocks(bytes, variant.UnitBytes);

                    foreach (var block in blocks)
                    {
                        var compressed = CompressVariant(variant, block);
                        var watch = Stopwatch.StartNew();
                        var restored = DecompressVariant(variant, compressed);
                        watch.Stop();
                        decompressTicks += watch.ElapsedTicks;
                        VerifyRoundTrip(block, restored);
                    }
                }
            }

            var usage = monitor.Stop();
            results.Add(variant with
            {
                OriginalBytes = originalBytes,
                CompressedBytes = compressedBytes,
                CompressTime = TimeSpan.FromTicks(compressTicks),
                DecompressTime = TimeSpan.FromTicks(decompressTicks),
                PeakWorkingSetBytes = usage.PeakWorkingSetBytes,
                Units = units
            });
        }

        return results;
    }

    private static List<BlockLocatorMeasurement> MeasureBlockLocator(
        IReadOnlyList<ExtractedDocument> documents,
        IReadOnlyList<int> blockSizes)
    {
        var largest = documents.OrderByDescending(document => document.TextBytes).First();
        var text = File.ReadAllText(largest.TextPath);
        var bytes = Encoding.UTF8.GetBytes(text);
        var tokens = ContentText.Tokenize(text)
            .Where(token => !token.IsBoundary && token.Folded.Length >= 4)
            .ToArray();

        if (tokens.Length == 0)
        {
            return new List<BlockLocatorMeasurement>();
        }

        var targets = new List<(string Label, string Term)>
        {
            ("primer término", tokens[0].Folded)
        };

        if (tokens.Length > 1)
        {
            targets.Add(("último término", tokens[^1].Folded));
        }

        var results = new List<BlockLocatorMeasurement>();

        foreach (var blockSize in blockSizes)
        {
            var blocks = ContentCompression.SplitBlocks(bytes, blockSize);
            ContentCompression.VerifyBlocks(bytes, blocks);
            var compressed = blocks
                .Select(block => ContentCompression.CompressZlib(block))
                .ToArray();

            foreach (var (label, term) in targets)
            {
                var locate = new List<double>();
                var all = new List<double>();
                var blocksRead = 0;
                var bytesRead = 0L;
                var found = false;

                for (var run = 0; run < 3; run++)
                {
                    var watch = Stopwatch.StartNew();
                    found = false;

                    for (var index = 0; index < blocks.Count; index++)
                    {
                        var blockText = ContentCompression.Decompress(compressed[index]);
                        blocksRead = index + 1;
                        bytesRead += blocks[index].Length;

                        if (ContentText.Tokenize(blockText)
                            .Any(token => !token.IsBoundary
                                && token.Folded.Equals(term, StringComparison.Ordinal)))
                        {
                            found = true;
                            break;
                        }
                    }

                    watch.Stop();
                    locate.Add(watch.Elapsed.TotalMilliseconds);

                    var allWatch = Stopwatch.StartNew();

                    foreach (var block in compressed)
                    {
                        _ = ContentText.Tokenize(ContentCompression.Decompress(block));
                    }

                    allWatch.Stop();
                    all.Add(allWatch.Elapsed.TotalMilliseconds);
                }

                var (locateP50, locateP95) = Percentiles(locate);
                var (allP50, allP95) = Percentiles(all);                results.Add(new BlockLocatorMeasurement(
                    blockSize,
                    label,
                    blocks.Count,
                    blocksRead,
                    bytesRead / Math.Max(1, 3),
                    locateP50,
                    locateP95,
                    allP50,
                    allP95,
                    found));
            }
        }

        return results;
    }

    private static void WriteBlockLocators(
        string runDirectory,
        IReadOnlyList<BlockLocatorMeasurement> measurements)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "bloque_bytes,objetivo,bloques,bloques_leidos,bytes_leidos," +
            "localizar_p50_ms,localizar_p95_ms,descomprimir_todo_p50_ms," +
            "descomprimir_todo_p95_ms,encontrado");

        foreach (var item in measurements)
        {
            builder.AppendLine(string.Join(',',
                item.BlockBytes,
                Escape(item.Target),
                item.Blocks,
                item.BlocksRead,
                item.BytesRead,
                item.LocateP50Ms.ToString("F2", CultureInfo.InvariantCulture),
                item.LocateP95Ms.ToString("F2", CultureInfo.InvariantCulture),
                item.AllP50Ms.ToString("F2", CultureInfo.InvariantCulture),
                item.AllP95Ms.ToString("F2", CultureInfo.InvariantCulture),
                item.Found));
        }

        File.WriteAllText(Path.Combine(runDirectory, "blocks.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void PrintBlockLocators(IReadOnlyList<BlockLocatorMeasurement> measurements)
    {
        if (measurements.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine(
            "Localización en bloques comprimidos (sin índice por bloque, búsqueda secuencial):");
        Console.WriteLine("Bloque  Objetivo          Bloques  Leídos  Bytes leídos  Localizar  Descomprimir todo");

        foreach (var item in measurements)
        {
            Console.WriteLine(
                $"{item.BlockBytes / 1024,5} KiB  {item.Target,-16} {item.Blocks,7} " +
                $"{item.BlocksRead,7} {ContentCompression.FormatBytes(item.BytesRead),13} " +
                $"{item.LocateP50Ms,8:N2}ms {item.AllP50Ms,17:N2}ms");
        }
    }

    private static List<byte[]> CompressVariant(CompressionVariant variant, byte[] bytes) =>
        variant.Algorithm == "zlib"
            ? new List<byte[]> { ContentCompression.CompressZlib(bytes, CompressionLevel.SmallestSize) }
            : new List<byte[]>
            {
                ContentCompression.CompressBrotli(
                    bytes,
                    int.Parse(variant.Level[1..], CultureInfo.InvariantCulture))
            };

    private static byte[] DecompressVariant(CompressionVariant variant, IReadOnlyList<byte[]> compressed) =>
        variant.Algorithm == "zlib"
            ? ContentCompression.DecompressZlib(compressed[0])
            : ContentCompression.DecompressBrotli(compressed[0]);

    private static void VerifyRoundTrip(byte[] original, byte[] restored)
    {
        if (!original.AsSpan().SequenceEqual(restored))
        {
            throw new InvalidOperationException("La compresión no preservó el texto.");
        }
    }

    private static void WriteDocuments(
        string runDirectory,
        IReadOnlyList<ExtractionOutcome> outcomes,
        IReadOnlyList<ExtractedDocument> documents)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "ruta,formato,estado,bytes_originales,bytes_texto,secciones,auxiliares," +
            "omitidas,paginas,ms,mensaje");

        foreach (var outcome in outcomes)
        {
            builder.AppendLine(string.Join(',',
                Escape(outcome.SourcePath),
                outcome.Format,
                outcome.Status,
                outcome.OriginalBytes,
                outcome.Content?.TextBytes ?? 0,
                outcome.Content?.Sections ?? 0,
                outcome.Content?.AuxiliarySections ?? 0,
                outcome.SkippedSections,
                outcome.Content?.PageCount ?? 0,
                outcome.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                Escape(outcome.Message)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "documents.csv"), builder.ToString(), Encoding.UTF8);

        var sizes = documents
            .GroupBy(document => document.Format)
            .Select(group => new
            {
                Format = group.Key,
                Count = group.Count(),
                Min = group.Min(item => item.OriginalBytes),
                P50 = Percentile(group.Select(item => item.OriginalBytes).ToList(), 0.50),
                P95 = Percentile(group.Select(item => item.OriginalBytes).ToList(), 0.95),
                Max = group.Max(item => item.OriginalBytes)
            });

        var distribution = new StringBuilder();
        distribution.AppendLine("formato,archivos,bytes_min,bytes_p50,bytes_p95,bytes_max");

        foreach (var item in sizes)
        {
            distribution.AppendLine(string.Join(',',
                item.Format, item.Count, item.Min, item.P50, item.P95, item.Max));
        }

        File.WriteAllText(
            Path.Combine(runDirectory, "sizes.csv"),
            distribution.ToString(),
            Encoding.UTF8);
    }

    private static void WritePages(string runDirectory, IReadOnlyList<(int Seq, int Page, int Offset)> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine("seq,pagina,offset_utf16");

        foreach (var (seq, page, offset) in rows)
        {
            builder.AppendLine($"{seq},{page},{offset}");
        }

        File.WriteAllText(Path.Combine(runDirectory, "pages.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteBases(string runDirectory, IReadOnlyList<BaseMeasurement> measurements)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "base,db,documentos,texto_bytes,comprimido_bytes," +
            "normal_bytes,normal_contenido_bytes,normal_fts_bytes,normal_libre_bytes,normal_otro_bytes," +
            "normal_wal_bytes,normal_shm_bytes,normal_journal_bytes,normal_paginas_bytes," +
            "optimizada_bytes,optimizada_contenido_bytes,optimizada_fts_bytes,optimizada_libre_bytes," +
            "optimizada_otro_bytes,optimizada_wal_bytes,optimizada_shm_bytes,optimizada_journal_bytes," +
            "compacta_bytes,compacta_contenido_bytes,compacta_fts_bytes,compacta_libre_bytes," +
            "compacta_otro_bytes,compacta_wal_bytes,compacta_shm_bytes,compacta_journal_bytes," +
            "atribucion_paginas_exacta," +
            "pico_directorio_bytes,construccion_ms,compresion_ms,optimizacion_ms,vacuum_ms," +
            "pico_ws_construccion_bytes,pico_privada_construccion_bytes,cpu_construccion_ms," +
            "pico_ws_total_bytes,pico_privada_total_bytes,cpu_total_ms");

        foreach (var item in measurements)
        {
            builder.AppendLine(string.Join(',',
                item.Kind,
                Escape(Path.GetFileName(item.DatabasePath)),
                item.DocumentCount,
                item.TextBytes,
                item.CompressedBytes,
                item.Normal.DatabaseBytes,
                item.Normal.ContentBytes,
                item.Normal.FtsBytes,
                item.Normal.FreeBytes,
                item.Normal.OtherBytes,
                item.Normal.WalBytes,
                item.Normal.ShmBytes,
                item.Normal.JournalBytes,
                item.Normal.PageBytes,
                item.Optimized.DatabaseBytes,
                item.Optimized.ContentBytes,
                item.Optimized.FtsBytes,
                item.Optimized.FreeBytes,
                item.Optimized.OtherBytes,
                item.Optimized.WalBytes,
                item.Optimized.ShmBytes,
                item.Optimized.JournalBytes,
                item.Compacted.DatabaseBytes,
                item.Compacted.ContentBytes,
                item.Compacted.FtsBytes,
                item.Compacted.FreeBytes,
                item.Compacted.OtherBytes,
                item.Compacted.WalBytes,
                item.Compacted.ShmBytes,
                item.Compacted.JournalBytes,
                item.Compacted.PageAccurate,
                item.MaxObservedRunDirectoryBytes,
                item.BuildTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.CompressionTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.OptimizeTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.VacuumTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.BuildResources.PeakWorkingSetBytes,
                item.BuildResources.PeakPrivateBytes,
                item.BuildResources.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.TotalResources.PeakWorkingSetBytes,
                item.TotalResources.PeakPrivateBytes,
                item.TotalResources.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "bases.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteCompression(
        string runDirectory,
        IReadOnlyList<CompressionVariant> variants)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "algoritmo,nivel,unidad,unidad_bytes,unidades,original_bytes,comprimido_bytes," +
            "compresion_ms,descompresion_ms,pico_ws_bytes");

        foreach (var item in variants)
        {
            builder.AppendLine(string.Join(',',
                item.Algorithm,
                item.Level,
                item.Unit,
                item.UnitBytes,
                item.Units,
                item.OriginalBytes,
                item.CompressedBytes,
                item.CompressTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.DecompressTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.PeakWorkingSetBytes));
        }

        File.WriteAllText(Path.Combine(runDirectory, "compression.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteQueries(string runDirectory, QueryBenchmarkResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "base,consulta,query,coincidencias,esperadas,conjunto_verificado," +
            "pagina_p50_ms,pagina_p95_ms,fragmento_p50_ms,fragmento_p95_ms," +
            "lectura_p50_ms,lectura_p95_ms,descompresion_p50_ms,descompresion_p95_ms," +
            "seleccion_p50_ms,seleccion_p95_ms,conexion_nueva_p50_ms,conexion_nueva_p95_ms," +
            "documentos_fragmento,fragmentos_verificados,inflate_por_corrida,nota," +
            "repeticiones,calentamiento");

        foreach (var query in result.Queries)
        {
            builder.AppendLine(string.Join(',',
                query.Base,
                Escape(query.Label),
                Escape(query.Query),
                query.Matches,
                query.Expected,
                query.SetVerified,
                FormatNullable(query.PageP50Ms),
                FormatNullable(query.PageP95Ms),
                FormatNullable(query.FragmentP50Ms),
                FormatNullable(query.FragmentP95Ms),
                FormatNullable(query.ReadP50Ms),
                FormatNullable(query.ReadP95Ms),
                FormatNullable(query.DecompressP50Ms),
                FormatNullable(query.DecompressP95Ms),
                FormatNullable(query.SelectP50Ms),
                FormatNullable(query.SelectP95Ms),
                FormatNullable(query.FreshConnectionP50Ms),
                FormatNullable(query.FreshConnectionP95Ms),
                query.FragmentDocuments,
                query.FragmentsVerified,
                query.InflateCallsPerRun,
                Escape(query.Note),
                result.Runs,
                result.Warmup));
        }

        File.WriteAllText(Path.Combine(runDirectory, "queries.csv"), builder.ToString(), Encoding.UTF8);

        var snippets = new StringBuilder();
        snippets.AppendLine("base,consulta,documentos,verificados,fallos");

        foreach (var item in result.Snippets)
        {
            snippets.AppendLine(string.Join(',',
                item.Base,
                Escape(item.Label),
                item.Documents,
                item.Verified,
                Escape(string.Join(" | ", item.Failures))));
        }

        File.WriteAllText(Path.Combine(runDirectory, "snippets.csv"), snippets.ToString(), Encoding.UTF8);

        var checks = new StringBuilder();
        checks.AppendLine("control,base,resultado,mensaje");

        foreach (var mutation in result.Mutations)
        {
            checks.AppendLine(
                $"mutacion,{mutation.Base},{(mutation.Passed ? "ok" : "fallo")},{Escape(mutation.Message)}");
        }

        foreach (var rebuild in result.Rebuilds)
        {
            checks.AppendLine(
                $"reconstruccion,{rebuild.Base},{(rebuild.Passed ? "ok" : "fallo")},{Escape(rebuild.Message)}");
        }

        foreach (var native in result.Natives)
        {
            checks.AppendLine(
                $"highlight_nativo,{native.Base},{(native.Passed ? "ok" : "fallo")},{Escape(native.Message)}");
        }

        foreach (var concurrency in result.Concurrency)
        {
            checks.AppendLine(
                $"concurrencia,{concurrency.Base}," +
                $"{(concurrency.SearchesCompleted && concurrency.StaleResults == 0 ? "ok" : "fallo")}," +
                Escape(
                    $"búsquedas={concurrency.Searches}; obsoletos={concurrency.StaleResults}; " +
                    $"lote={concurrency.BatchDocuments}; cancelado={concurrency.Cancelled}; " +
                    $"hijo_terminado={concurrency.ChildKilled}; integridad={concurrency.IntegrityOk}; " +
                    $"fts={concurrency.FtsIntegrityOk}; reconstrucción={concurrency.RebuildOk}; " +
                    concurrency.Message));
        }

        File.WriteAllText(Path.Combine(runDirectory, "checks.csv"), checks.ToString(), Encoding.UTF8);

        var phrases = new StringBuilder();
        phrases.AppendLine(
            "base,consulta,documentos,nativo_verificados,nativo_p50_ms,nativo_p95_ms," +
            "propio_p50_ms,propio_p95_ms,elegido,nota");

        foreach (var phrase in result.PhraseNatives)
        {
            phrases.AppendLine(string.Join(',',
                phrase.Base,
                Escape(phrase.Label),
                phrase.Documents,
                phrase.NativeVerified,
                phrase.NativeP50Ms.ToString("F2", CultureInfo.InvariantCulture),
                phrase.NativeP95Ms.ToString("F2", CultureInfo.InvariantCulture),
                phrase.OwnP50Ms.ToString("F2", CultureInfo.InvariantCulture),
                phrase.OwnP95Ms.ToString("F2", CultureInfo.InvariantCulture),
                phrase.Chosen,
                Escape(phrase.Note)));
        }

        File.WriteAllText(Path.Combine(runDirectory, "phrases.csv"), phrases.ToString(), Encoding.UTF8);
    }

    private static void WriteResources(
        string runDirectory,
        IReadOnlyList<BaseMeasurement> measurements,
        QueryBenchmarkResult result,
        ResourceMonitor runMonitor,
        ResourceUsage extractionResources)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "fase,pico_ws_bytes,pico_privada_bytes,ws_actual_bytes,pico_directorio_bytes,cpu_ms,duracion_ms,muestras");

        builder.AppendLine(string.Join(',',
            "extraccion",
            extractionResources.PeakWorkingSetBytes,
            extractionResources.PeakPrivateBytes,
            extractionResources.CurrentWorkingSetBytes,
            extractionResources.PeakDirectoryBytes,
            extractionResources.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
            extractionResources.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
            extractionResources.Samples));

        foreach (var item in measurements)
        {
            builder.AppendLine(string.Join(',',
                $"construccion:{item.Kind}",
                item.BuildResources.PeakWorkingSetBytes,
                item.BuildResources.PeakPrivateBytes,
                item.BuildResources.CurrentWorkingSetBytes,
                item.BuildResources.PeakDirectoryBytes,
                item.BuildResources.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.BuildResources.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.BuildResources.Samples));
            builder.AppendLine(string.Join(',',
                $"mantenimiento:{item.Kind}",
                item.TotalResources.PeakWorkingSetBytes,
                item.TotalResources.PeakPrivateBytes,
                item.TotalResources.CurrentWorkingSetBytes,
                item.TotalResources.PeakDirectoryBytes,
                item.TotalResources.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.TotalResources.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.TotalResources.Samples));
        }

        foreach (var item in result.Resources)
        {
            builder.AppendLine(string.Join(',',
                $"consultas:{item.Base}",
                item.Usage.PeakWorkingSetBytes,
                item.Usage.PeakPrivateBytes,
                item.Usage.CurrentWorkingSetBytes,
                item.Usage.PeakDirectoryBytes,
                item.Usage.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.Usage.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
                item.Usage.Samples));
        }

        var total = runMonitor.Stop();
        builder.AppendLine(string.Join(',',
            "corrida",
            total.PeakWorkingSetBytes,
            total.PeakPrivateBytes,
            total.CurrentWorkingSetBytes,
            total.PeakDirectoryBytes,
            total.CpuTime.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
            total.Duration.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture),
            total.Samples));

        File.WriteAllText(Path.Combine(runDirectory, "resources.csv"), builder.ToString(), Encoding.UTF8);
    }

    private static void WriteSummary(
        string runDirectory,
        ContentBenchOptions options,
        ExtractionSummary summary,
        IReadOnlyList<BaseMeasurement> measurements,
        IReadOnlyList<CompressionVariant> compression,
        IReadOnlyList<BlockLocatorMeasurement> blockLocators,
        QueryBenchmarkResult? queries,
        ResourceUsage totalUsage,
        IReadOnlyList<string> issues)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Itarsh · banco de contenido");
        builder.AppendLine();
        builder.AppendLine($"Entrada: {options.InputPath}");
        builder.AppendLine($"Semilla: {options.Seed} · muestra: {options.SampleSize} · seleccionados: {summary.Selected}");
        builder.AppendLine(
            $"Procesados: {summary.Processed} · sin texto: {summary.NoText} · limitados: {summary.Limited} · " +
            $"cifrados: {summary.Encrypted} · fallidos: {summary.Failed}");
        builder.AppendLine(
            $"Auxiliares: {summary.AuxiliaryTextBytes} bytes · ítems omitidos: {summary.SkippedSections}");
        builder.AppendLine($"EPUB/PDF originales: {summary.SelectedBytes} bytes");
        builder.AppendLine($"Procesados: {summary.ProcessedBytes} bytes");
        builder.AppendLine($"Texto UTF-8: {summary.TextBytes} bytes");
        builder.AppendLine(
            $"Extracción: {summary.SumTime.TotalSeconds:N2} s sumados · {summary.WallTime.TotalSeconds:N2} s de pared");
        builder.AppendLine();
        builder.AppendLine("## Bases");
        builder.AppendLine();
        builder.AppendLine(
            "| Base | Normal | Optimizada | Compacta | Contenido | FTS | Resto | Libre | WAL | SHM | " +
            "Construcción | Compresión | Optimización | Vacuum |");
        builder.AppendLine(
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        foreach (var item in measurements)
        {
            builder.AppendLine(
                $"| {item.Kind} | {Format(item.Normal.DatabaseBytes)} | {Format(item.Optimized.DatabaseBytes)} | " +
                $"{Format(item.Compacted.DatabaseBytes)} | {Format(item.Compacted.ContentBytes)} | " +
                $"{Format(item.Compacted.FtsBytes)} | {Format(item.Compacted.OtherBytes)} | " +
                $"{Format(item.Compacted.FreeBytes)} | {Format(item.Compacted.WalBytes)} | " +
                $"{Format(item.Compacted.ShmBytes)} | {item.BuildTime.TotalSeconds:N2} s | " +
                $"{item.CompressionTime.TotalSeconds:N2} s | {item.OptimizeTime.TotalSeconds:N2} s | " +
                $"{item.VacuumTime.TotalSeconds:N2} s |");
        }

        builder.AppendLine();
        builder.AppendLine("## Compresión");
        builder.AppendLine();
        builder.AppendLine(
            "| Algoritmo | Nivel | Unidad | Bytes | Comprimido | Compresión | Descompresión |");
        builder.AppendLine("| --- | --- | --- | ---: | ---: | ---: | ---: |");

        foreach (var item in compression)
        {
            builder.AppendLine(
                $"| {item.Algorithm} | {item.Level} | {item.Unit} " +
                $"{(item.UnitBytes > 0 ? item.UnitBytes.ToString(CultureInfo.InvariantCulture) : "·")} | " +
                $"{Format(item.OriginalBytes)} | {Format(item.CompressedBytes)} | " +
                $"{item.CompressTime.TotalSeconds:N2} s | {item.DecompressTime.TotalSeconds:N2} s |");
        }

        builder.AppendLine();
        builder.AppendLine("## Bloques");
        builder.AppendLine();
        builder.AppendLine(
            "Localización secuencial de un término dentro de bloques comprimidos del documento más " +
            "grande, sin índice por bloque. «Leídos» es cuántos bloques hubo que descomprimir; " +
            "un término en el último bloque no ahorra trabajo frente a descomprimir todo.");
        builder.AppendLine();
        builder.AppendLine(
            "| Bloque | Objetivo | Bloques | Leídos | Bytes leídos | Localizar p50 | Todo p50 |");
        builder.AppendLine("| ---: | --- | ---: | ---: | ---: | ---: | ---: |");

        foreach (var item in blockLocators)
        {
            builder.AppendLine(
                $"| {item.BlockBytes / 1024} KiB | {item.Target} | {item.Blocks} | {item.BlocksRead} | " +
                $"{item.BytesRead} | {item.LocateP50Ms:N2} ms | {item.AllP50Ms:N2} ms |");
        }

        builder.AppendLine();
        builder.AppendLine("## Consultas");
        builder.AppendLine();
        builder.AppendLine(
            "| Base | Consulta | Coincidencias | Esperadas | Conjunto | Página p50/p95 | " +
            "Fragmento p50/p95 | Documentos | Verificados | Inflate/corrida |");
        builder.AppendLine("| --- | --- | ---: | ---: | --- | ---: | ---: | ---: | ---: | ---: |");

        if (queries is not null)
        {
            foreach (var item in queries.Queries)
            {
                builder.AppendLine(
                    $"| {item.Base} | {item.Label} | {item.Matches} | {item.Expected} | " +
                    $"{(item.SetVerified ? "ok" : "no")} | {Ms(item.PageP50Ms)}/{Ms(item.PageP95Ms)} | " +
                    $"{Ms(item.FragmentP50Ms)}/{Ms(item.FragmentP95Ms)} | {item.FragmentDocuments} | " +
                    $"{item.FragmentsVerified} | {item.InflateCallsPerRun} |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Frases: nativo vs propio");
        builder.AppendLine();
        builder.AppendLine(
            "| Base | Consulta | Docs | Nativo verificados | Nativo p50/p95 | Propio p50/p95 | Elegido |");
        builder.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | --- |");

        if (queries is not null)
        {
            foreach (var phrase in queries.PhraseNatives)
            {
                builder.AppendLine(
                    $"| {phrase.Base} | {phrase.Label} | {phrase.Documents} | " +
                    $"{phrase.NativeVerified}/{phrase.Documents} | " +
                    $"{phrase.NativeP50Ms:N2}/{phrase.NativeP95Ms:N2} ms | " +
                    $"{phrase.OwnP50Ms:N2}/{phrase.OwnP95Ms:N2} ms | {phrase.Chosen} |");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Controles");
        builder.AppendLine();

        if (queries is not null)
        {
            foreach (var mutation in queries.Mutations)
            {
                builder.AppendLine(
                    $"- Mutación {mutation.Base}: {(mutation.Passed ? "OK" : "FALLÓ")} · {mutation.Message}");
            }

            foreach (var rebuild in queries.Rebuilds)
            {
                builder.AppendLine(
                    $"- Reconstrucción {rebuild.Base}: {(rebuild.Passed ? "OK" : "FALLÓ")} · {rebuild.Message}");
            }

            foreach (var native in queries.Natives)
            {
                builder.AppendLine(
                    $"- highlight() {native.Base}: {(native.Passed ? "OK" : "FALLÓ")} · {native.Message}");
            }

            foreach (var concurrency in queries.Concurrency)
            {
                builder.AppendLine(
                    $"- Concurrencia {concurrency.Base}: búsquedas={concurrency.Searches}, " +
                    $"obsoletos={concurrency.StaleResults}, lote={concurrency.BatchDocuments}, " +
                    $"cancelado={concurrency.Cancelled}, hijo terminado={concurrency.ChildKilled}, " +
                    $"integridad={concurrency.IntegrityOk}, FTS={concurrency.FtsIntegrityOk}, " +
                    $"reconstrucción={concurrency.RebuildOk}. {concurrency.Message}");
            }
        }

        builder.AppendLine();
        builder.AppendLine("## Recursos");
        builder.AppendLine();
        builder.AppendLine(
            $"Extracción: pico WS {Format(summary.ExtractionResources.PeakWorkingSetBytes)} · " +
            $"privada {Format(summary.ExtractionResources.PeakPrivateBytes)} · " +
            $"CPU {summary.ExtractionResources.CpuTime.TotalSeconds:N2} s");
        builder.AppendLine(
            $"Pico de working set de la corrida: {Format(totalUsage.PeakWorkingSetBytes)} · " +
            $"memoria privada: {Format(totalUsage.PeakPrivateBytes)} · " +
            $"pico observado de carpeta: {Format(totalUsage.PeakDirectoryBytes)} · " +
            $"CPU: {totalUsage.CpuTime.TotalSeconds:N2} s");
        builder.AppendLine();
        builder.AppendLine(
            "En las bases D1/D2 la columna «Contenido» es el BLOB comprimido; en A/B/E es el " +
            "texto UTF-8. «Otro» incluye páginas de esquema y, si dbstat no está disponible, " +
            "el resto derivado del tamaño de página. La columna `atribucion_paginas_exacta` " +
            "indica si la separación por tabla se midió con dbstat.");
        builder.AppendLine();
        builder.AppendLine("## Metodología y límites");
        builder.AppendLine();
        builder.AppendLine(
            "- Un EPUB se indexa como un documento; un PDF también. Las secciones del spine se " +
            "separan con un token de corte para no inventar frases entre secciones. El token se " +
            "descarta al construir fragmentos.");
        builder.AppendLine(
            "- `linear=\"no\"` se incluye como contenido auxiliar; la navegación del manifest queda fuera. " +
            "Se registran secciones auxiliares y bytes auxiliares.");
        builder.AppendLine(
            "- Los nombres internos del ZIP se comparan de forma sensible a mayúsculas y con '/', sin " +
            "reglas de rutas de Windows.");
        builder.AppendLine(
            "- D1 usa FTS5 contentless-delete con `unicode61 remove_diacritics 2`, `detail=full` y " +
            "`columnsize=1`; el texto comprimido vive en `documents`. D2 usa una vista con una función " +
            "escalar registrada por conexión; FTS5 external-content lee la vista.");
        builder.AppendLine(
            "- Los fragmentos de D1 se construyen descomprimiendo sólo los resultados de la página. " +
            "D2 usa `snippet()` nativo para palabra y prefijo, y selección propia sobre el texto de la " +
            "vista para frase y varios términos; una sola ventana nativa puede no cubrir todos los " +
            "términos de una consulta multi-palabra.");
        builder.AppendLine(
            "- Las búsquedas de E son de subcadena (trigram) y no son equivalentes a palabra o frase.");
        builder.AppendLine(
            "- Los tiempos de consulta usan páginas de 10 resultados, con " +
            $"{options.Runs} repeticiones y {options.Warmup} calentamientos. Los tiempos son de una " +
            "máquina y un corpus concretos. La caché del sistema operativo no se controla: conexión " +
            "nueva no implica caché fría.");
        builder.AppendLine(
            "- El máximo de memoria es un muestreo periódico (50 ms) y el tamaño de carpeta se muestrea " +
            "durante la corrida; no garantiza el pico absoluto. El corpus extraído se elimina al final.");
        builder.AppendLine(
            "- Los informes no incluyen nombres de archivos en el repositorio; este resumen queda en una " +
            "carpeta local ignorada.");

        if (issues.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("## Problemas");
            builder.AppendLine();

            foreach (var issue in issues)
            {
                builder.AppendLine($"- {issue}");
            }
        }

        File.WriteAllText(Path.Combine(runDirectory, "summary.md"), builder.ToString(), Encoding.UTF8);
    }

    private static void PrintBases(IReadOnlyList<BaseMeasurement> measurements)
    {
        Console.WriteLine();
        Console.WriteLine(
            "Base                         Normal    Optim.   Compacta  Contenido      FTS     Resto    Build");
        Console.WriteLine(
            "----------------------------------------------------------------------------------------------");

        foreach (var item in measurements)
        {
            Console.WriteLine(
                $"{item.Kind,-26} {ContentCompression.FormatBytes(item.Normal.DatabaseBytes),9} " +
                $"{ContentCompression.FormatBytes(item.Optimized.DatabaseBytes),9} " +
                $"{ContentCompression.FormatBytes(item.Compacted.DatabaseBytes),9} " +
                $"{ContentCompression.FormatBytes(item.Compacted.ContentBytes),10} " +
                $"{ContentCompression.FormatBytes(item.Compacted.FtsBytes),8} " +
                $"{ContentCompression.FormatBytes(item.Compacted.OtherBytes),8} " +
                $"{item.BuildTime.TotalSeconds,6:N1}s");
        }
    }

    private static void PrintCompression(IReadOnlyList<CompressionVariant> variants)
    {
        Console.WriteLine();
        Console.WriteLine("Compresión (texto UTF-8 completo):");
        Console.WriteLine("Algoritmo  Nivel  Unidad          Bytes   Comprimido   Compr.  Descompr.");

        foreach (var item in variants)
        {
            var unit = item.Unit == "documento" ? "documento" : $"{item.UnitBytes / 1024} KiB";
            Console.WriteLine(
                $"{item.Algorithm,-10} {item.Level,-6} {unit,-15} " +
                $"{ContentCompression.FormatBytes(item.OriginalBytes),9} " +
                $"{ContentCompression.FormatBytes(item.CompressedBytes),11} " +
                $"{item.CompressTime.TotalSeconds,7:N2}s {item.DecompressTime.TotalSeconds,8:N2}s");
        }
    }

    private static void PrintQueries(QueryBenchmarkResult result)
    {
        Console.WriteLine();
        Console.WriteLine("Consultas (primer página, sin/con fragmentos):");
        Console.WriteLine(
            "Base                       Consulta              Coinc.  Pág. p95  Frag. p95  Docs  Verif.  Inflate");

        foreach (var item in result.Queries)
        {
            Console.WriteLine(
                $"{item.Base,-26} {item.Label,-22} {item.Matches,7} " +
                $"{Ms(item.PageP95Ms),9} {Ms(item.FragmentP95Ms),10} " +
                $"{item.FragmentDocuments,5} {item.FragmentsVerified,7} {item.InflateCallsPerRun,8}");
        }
    }

    private static void PrintChecks(QueryBenchmarkResult result)
    {
        Console.WriteLine();

        foreach (var mutation in result.Mutations)
        {
            Console.WriteLine(
                $"Mutación {mutation.Base}: {(mutation.Passed ? "OK" : "FALLÓ")} · {mutation.Message}");
        }

        foreach (var rebuild in result.Rebuilds)
        {
            Console.WriteLine(
                $"Reconstrucción {rebuild.Base}: {(rebuild.Passed ? "OK" : "FALLÓ")} · {rebuild.Message}");
        }

        foreach (var native in result.Natives)
        {
            Console.WriteLine(
                $"highlight() {native.Base}: {(native.Passed ? "OK" : "FALLÓ")} · {native.Message}");
        }

        foreach (var concurrency in result.Concurrency)
        {
            Console.WriteLine(
                $"Concurrencia {concurrency.Base}: {concurrency.Searches} búsquedas · " +
                $"obsoletos {concurrency.StaleResults} · integridad {concurrency.IntegrityOk} · " +
                $"FTS {concurrency.FtsIntegrityOk} · hijo terminado {concurrency.ChildKilled} · " +
                $"reconstrucción {concurrency.RebuildOk}");
        }

        if (result.Issues.Count > 0)
        {
            Console.WriteLine($"Verificación: {result.Issues.Count} discrepancia(s).");
        }
    }

    private static void PrintRecommendation(
        IReadOnlyList<BaseMeasurement> measurements,
        QueryBenchmarkResult result)
    {
        var candidates = measurements
            .Where(item => item.Kind is ContentBaseKind.D1_CompressedContentless
                or ContentBaseKind.D2_CompressedView
                or ContentBaseKind.D2B_CompressedViewBrotli)
            .ToArray();

        if (candidates.Length == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.WriteLine("Cierre de la comparación de almacenamiento comprimido:");

        foreach (var candidate in candidates)
        {
            var name = candidate.Kind.ToString();
            var fragment = result.Queries
                .Where(item => item.Base == name && item.FragmentP95Ms is not null)
                .Select(item => item.FragmentP95Ms!.Value)
                .DefaultIfEmpty(0)
                .Max();
            var inflate = result.Queries
                .Where(item => item.Base == name)
                .Select(item => item.InflateCallsPerRun)
                .DefaultIfEmpty(0)
                .Max();

            Console.WriteLine(
                $"  {name}: {ContentCompression.FormatBytes(candidate.Compacted.DatabaseBytes)} · " +
                $"fragmento p95 máx {fragment:N2} ms · hasta {inflate} descompresiones por consulta");
        }

        var d1 = candidates.FirstOrDefault(item => item.Kind == ContentBaseKind.D1_CompressedContentless);
        var d2 = candidates.FirstOrDefault(item => item.Kind == ContentBaseKind.D2_CompressedView);

        if (d1 is not null && d2 is not null)
        {
            Console.WriteLine(
                $"  Diferencia de tamaño (D2 - D1): " +
                $"{ContentCompression.FormatBytes(d2.Compacted.DatabaseBytes - d1.Compacted.DatabaseBytes)}");
        }

        Console.WriteLine(
            "  La recomendación depende de la cobertura de los fragmentos nativos y del costo de " +
            "mantener la vista y la función en todas las conexiones.");
    }

    private static (double P50, double P95) Percentiles(List<double> values)
    {
        if (values.Count == 0)
        {
            return (0, 0);
        }

        values.Sort();
        var p50 = values[values.Count / 2];
        var p95 = values[Math.Min(values.Count - 1, (int)Math.Ceiling(values.Count * 0.95) - 1)];
        return (p50, p95);
    }

    private static long Percentile(List<long> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        values.Sort();
        var index = (int)Math.Ceiling(values.Count * percentile) - 1;
        return values[Math.Clamp(index, 0, values.Count - 1)];
    }

    private static string Format(long bytes) => ContentCompression.FormatBytes(bytes);

    private static string Ms(double? value) => value is null ? "—" : $"{value.Value:N2} ms";

    private static string FormatNullable(double? value) =>
        value is null ? string.Empty : value.Value.ToString("F2", CultureInfo.InvariantCulture);

    private static string Escape(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
