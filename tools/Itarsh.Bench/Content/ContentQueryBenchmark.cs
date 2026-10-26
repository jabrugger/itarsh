using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public static class ContentQueryBenchmark
{
    private const int PageSize = 10;

    public static QueryBenchmarkResult Run(
        IReadOnlyList<(ContentBaseKind Kind, string DatabasePath)> databases,
        IReadOnlyList<PlannedQuery> plan,
        int runs,
        int warmup,
        string workDirectory,
        bool skipConcurrency,
        CancellationToken cancellationToken)
    {
        var queries = new List<QueryMeasurement>();
        var snippets = new List<SnippetCheck>();
        var phraseNatives = new List<PhraseNativeCheck>();
        var mutations = new List<MutationCheck>();
        var rebuilds = new List<RebuildCheck>();
        var natives = new List<NativeCheck>();
        var concurrencyResults = new List<ConcurrencyResult>();
        var issues = new List<string>();
        var resources = new List<BaseQueryResources>();

        Directory.CreateDirectory(workDirectory);

        foreach (var (kind, path) in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (kind == ContentBaseKind.A_Text)
            {
                continue;
            }

            using var monitor = new ResourceMonitor();
            var inflateBefore = ContentCompression.InflateCalls;
            using var connection = ContentDatabaseBuilder.Open(path);

            foreach (var planned in plan)
            {
                var spec = planned.Spec;

                if (spec.Kind == ContentQueryKind.Substring && kind != ContentBaseKind.E_TextTrigram)
                {
                    continue;
                }

                if (spec.Kind != ContentQueryKind.Substring && kind == ContentBaseKind.E_TextTrigram)
                {
                    continue;
                }

                var actual = QuerySet(connection, spec.FtsQuery);
                var verified = actual.SetEquals(planned.ExpectedSeqs);

                if (!verified)
                {
                    issues.Add(
                        $"{kind} / {spec.Label}: FTS={actual.Count}, esperado={planned.ExpectedSeqs.Count}.");
                }

                var pageTimes = Measure(
                    () => _ = ExecutePage(connection, spec.FtsQuery),
                    runs,
                    warmup,
                    cancellationToken);
                var (pageP50, pageP95) = Percentiles(pageTimes);

                double? freshP50 = null;
                double? freshP95 = null;

                if (spec.Label == "Palabra frecuente")
                {
                    var fresh = Measure(
                        () =>
                        {
                            using var freshConnection = ContentDatabaseBuilder.Open(path, pooling: false);
                            _ = ExecutePage(freshConnection, spec.FtsQuery);
                        },
                        runs,
                        warmup,
                        cancellationToken);
                    (freshP50, freshP95) = Percentiles(fresh);
                }

                var fragmentP50 = (double?)null;
                var fragmentP95 = (double?)null;
                double? readP50 = null;
                double? readP95 = null;
                double? decompressP50 = null;
                double? decompressP95 = null;
                double? selectP50 = null;
                double? selectP95 = null;
                var fragmentDocuments = 0;
                var fragmentsVerified = 0;
                var inflateCallsPerRun = 0;
                var note = string.Empty;
                PhraseNativeCheck? phraseNative = null;

                if (kind == ContentBaseKind.D1_CompressedContentless)
                {
                    var fragments = MeasureOwnFragments(
                        connection,
                        kind,
                        spec,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);
                    fragmentP50 = fragments.P50;
                    fragmentP95 = fragments.P95;
                    readP50 = fragments.ReadP50;
                    readP95 = fragments.ReadP95;
                    decompressP50 = fragments.DecompressP50;
                    decompressP95 = fragments.DecompressP95;
                    selectP50 = fragments.SelectP50;
                    selectP95 = fragments.SelectP95;
                    fragmentDocuments = fragments.Documents;
                    fragmentsVerified = fragments.Verified;
                    inflateCallsPerRun = fragments.Documents;
                    note = "D1: lectura de BLOB, zlib y fragmento propio.";

                    snippets.Add(new SnippetCheck(
                        kind.ToString(), spec.Label, fragments.Documents, fragments.Verified, fragments.Failures));
                }
                else if (kind == ContentBaseKind.C_IndexOnly)
                {
                    note = "C: sin texto almacenado, no hay fragmentos.";
                }
                else if (spec.Kind == ContentQueryKind.Phrase)
                {
                    var nativeResult = MeasureNativeSnippet(
                        connection,
                        spec,
                        kind,
                        runs,
                        warmup,
                        cancellationToken,
                        issues,
                        reportIssues: false);
                    var ownResult = MeasureSqlSelection(
                        connection,
                        spec,
                        kind,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);
                    var hybrid = MeasurePhraseHybrid(
                        connection,
                        spec,
                        kind,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);

                    fragmentP50 = hybrid.P50;
                    fragmentP95 = hybrid.P95;
                    fragmentDocuments = hybrid.Documents;
                    fragmentsVerified = hybrid.Verified;
                    inflateCallsPerRun = hybrid.InflateCallsPerRun;
                    note = hybrid.FallbackDocuments == 0
                        ? $"{kind}: snippet() nativo cubre {hybrid.NativeVerified}/{hybrid.Documents} frases."
                        : $"{kind}: snippet() nativo cubre {hybrid.NativeVerified}/{hybrid.Documents}; " +
                          $"se completa {hybrid.FallbackDocuments} documento(s) con selección propia.";

                    phraseNative = new PhraseNativeCheck(
                        kind.ToString(),
                        spec.Label,
                        nativeResult.Documents,
                        nativeResult.Verified,
                        nativeResult.P50,
                        nativeResult.P95,
                        ownResult.P50,
                        ownResult.P95,
                        hybrid.FallbackDocuments == 0 ? "nativo" : "híbrido",
                        note);

                    snippets.Add(new SnippetCheck(
                        kind.ToString(), spec.Label, hybrid.Documents, hybrid.Verified, hybrid.Failures));
                }
                else if (spec.Kind == ContentQueryKind.MultiWord)
                {
                    var fragments = MeasureSqlSelection(
                        connection,
                        spec,
                        kind,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);
                    fragmentP50 = fragments.P50;
                    fragmentP95 = fragments.P95;
                    fragmentDocuments = fragments.Documents;
                    fragmentsVerified = fragments.Verified;
                    inflateCallsPerRun = fragments.InflateCallsPerRun;
                    note = $"{kind}: selección propia con ventana deslizante.";

                    snippets.Add(new SnippetCheck(
                        kind.ToString(), spec.Label, fragments.Documents, fragments.Verified, fragments.Failures));
                }
                else
                {
                    var fragments = MeasureNativeSnippet(
                        connection,
                        spec,
                        kind,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);
                    fragmentP50 = fragments.P50;
                    fragmentP95 = fragments.P95;
                    fragmentDocuments = fragments.Documents;
                    fragmentsVerified = fragments.Verified;
                    inflateCallsPerRun = fragments.InflateCallsPerRun;
                    note = ContentDatabaseBuilder.IsView(kind)
                        ? $"{kind}: snippet() nativo con descompresión."
                        : "Fragmento nativo de FTS5 sobre texto almacenado.";

                    snippets.Add(new SnippetCheck(
                        kind.ToString(), spec.Label, fragments.Documents, fragments.Verified, fragments.Failures));
                }

                if (phraseNative is not null)
                {
                    phraseNatives.Add(phraseNative);
                }

                queries.Add(new QueryMeasurement(
                    kind.ToString(),
                    spec.Label,
                    spec.FtsQuery,
                    actual.Count,
                    planned.ExpectedSeqs.Count,
                    verified,
                    pageP50,
                    pageP95,
                    fragmentP50,
                    fragmentP95,
                    readP50,
                    readP95,
                    decompressP50,
                    decompressP95,
                    selectP50,
                    selectP95,
                    freshP50,
                    freshP95,
                    fragmentDocuments,
                    fragmentsVerified,
                    inflateCallsPerRun,
                    note));
            }

            if (ContentDatabaseBuilder.IsView(kind))
            {
                natives.Add(CheckNativeHighlight(connection, kind, plan, issues));
            }

            var usage = monitor.Stop();
            resources.Add(new BaseQueryResources(
                kind.ToString(),
                usage,
                ContentCompression.InflateCalls - inflateBefore));
        }

        foreach (var (kind, path) in databases)
        {
            if (!ContentDatabaseBuilder.IsCompressed(kind))
            {
                continue;
            }

            var copy = Path.Combine(workDirectory, $"{kind}-copy.db");
            ContentDatabaseBuilder.CopyDatabase(path, copy);
            rebuilds.Add(ContentDatabaseBuilder.Rebuild(kind, copy));
            mutations.Add(ContentDatabaseBuilder.VerifyMutation(
                kind,
                copy,
                Path.Combine(workDirectory, $"{kind}-mutation.db")));

            if (!skipConcurrency)
            {
                concurrencyResults.Add(ConcurrencyBenchmark.Run(kind, copy, workDirectory, cancellationToken));
            }
        }

        return new QueryBenchmarkResult(
            queries,
            snippets,
            phraseNatives,
            mutations,
            rebuilds,
            natives,
            concurrencyResults,
            resources,
            runs,
            warmup,
            issues);
    }

    private static HashSet<int> QuerySet(SqliteConnection connection, string query)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT rowid FROM docs_fts WHERE docs_fts MATCH $query;";
        command.Add("$query", query);
        var set = new HashSet<int>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            set.Add((int)reader.GetInt64(0));
        }

        return set;
    }

    private static List<long> ExecutePage(SqliteConnection connection, string query)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.seq
              FROM docs_fts
              JOIN documents d ON d.seq = docs_fts.rowid
             WHERE docs_fts MATCH $query
             ORDER BY rank
             LIMIT $limit;
            """;
        command.Add("$query", query);
        command.Add("$limit", PageSize);

        var results = new List<long>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            results.Add(reader.GetInt64(0));
        }

        return results;
    }

    private static OwnFragments MeasureOwnFragments(
        SqliteConnection connection,
        ContentBaseKind kind,
        ContentQuerySpec spec,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        for (var index = 0; index < warmup; index++)
        {
            var page = ExecutePage(connection, spec.FtsQuery);
            ReadOwnFragments(connection, kind, page, spec);
        }

        var totals = new List<double>(runs);
        var read = new List<double>(runs);
        var decompress = new List<double>(runs);
        var select = new List<double>(runs);
        var documents = 0;
        var verified = 0;
        var failures = new List<string>();

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var page = ExecutePage(connection, spec.FtsQuery);
            var readTicks = 0L;
            var decompressTicks = 0L;
            var selectTicks = 0L;
            var built = new List<(long Seq, IReadOnlyList<SnippetFragment> Fragments)>();

            foreach (var seq in page)
            {
                var readWatch = Stopwatch.StartNew();
                var blob = ReadCompressedText(connection, seq);
                readWatch.Stop();
                readTicks += readWatch.ElapsedTicks;
                var inflateWatch = Stopwatch.StartNew();
                var text = ContentDatabaseBuilder.DecompressFor(kind, blob);
                inflateWatch.Stop();
                decompressTicks += inflateWatch.ElapsedTicks;

                var buildWatch = Stopwatch.StartNew();
                var fragments = ContentText.BuildSnippets(text, spec);
                buildWatch.Stop();
                selectTicks += buildWatch.ElapsedTicks;
                built.Add((seq, fragments));
            }

            watch.Stop();
            totals.Add(watch.Elapsed.TotalMilliseconds);
            read.Add(TimeSpan.FromTicks(readTicks).TotalMilliseconds);
            decompress.Add(TimeSpan.FromTicks(decompressTicks).TotalMilliseconds);
            select.Add(TimeSpan.FromTicks(selectTicks).TotalMilliseconds);

            // La verificación es parte del banco, no del costo de producción.
            if (index != 0)
            {
                continue;
            }

            foreach (var (seq, fragments) in built)
            {
                documents++;

                if (ContentText.VerifyFragments(fragments, spec))
                {
                    verified++;
                }
                else
                {
                    failures.Add($"seq {seq}: fragmento no contiene la coincidencia esperada.");
                }
            }
        }

        foreach (var failure in failures)
        {
            issues.Add($"D1 / {spec.Label}: {failure}");
        }

        var (p50, p95) = Percentiles(totals);
        var (r50, r95) = Percentiles(read);
        var (d50, d95) = Percentiles(decompress);
        var (s50, s95) = Percentiles(select);
        return new OwnFragments(p50, p95, r50, r95, d50, d95, s50, s95, documents, verified, failures);
    }

    private static void ReadOwnFragments(
        SqliteConnection connection,
        ContentBaseKind kind,
        IReadOnlyList<long> page,
        ContentQuerySpec spec)
    {
        foreach (var seq in page)
        {
            var text = ContentDatabaseBuilder.DecompressFor(kind, ReadCompressedText(connection, seq));
            _ = ContentText.BuildSnippets(text, spec);
        }
    }

    private static NativeFragments MeasureNativeSnippet(
        SqliteConnection connection,
        ContentQuerySpec spec,
        ContentBaseKind kind,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues,
        bool reportIssues = true)
    {
        for (var index = 0; index < warmup; index++)
        {
            _ = ExecuteNativeSnippets(connection, spec);
        }

        var inflateBefore = ContentCompression.InflateCalls;
        var totals = new List<double>(runs);
        var documents = 0;
        var verified = 0;
        var failures = new List<string>();

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var rows = ExecuteNativeSnippets(connection, spec);
            watch.Stop();
            totals.Add(watch.Elapsed.TotalMilliseconds);

            if (index != 0)
            {
                continue;
            }

            documents = rows.Count;

            foreach (var (seq, snippet) in rows)
            {
                if (VerifyNative(snippet, spec))
                {
                    verified++;
                }
                else
                {
                    var cleaned = snippet.Replace("\u0001", string.Empty, StringComparison.Ordinal)
                        .Replace("\u0002", string.Empty, StringComparison.Ordinal);
                    failures.Add($"seq {seq}: el fragmento nativo no muestra la coincidencia. «{cleaned}»");
                }
            }
        }

        var inflateCalls = ContentCompression.InflateCalls - inflateBefore;

        foreach (var failure in failures)
        {
            if (reportIssues)
            {
                issues.Add($"{kind} / {spec.Label}: {failure}");
            }
        }

        var (p50, p95) = Percentiles(totals);
        return new NativeFragments(
            p50,
            p95,
            documents,
            verified,
            failures,
            (int)Math.Max(0, inflateCalls / Math.Max(1, runs)));
    }

    /// <summary>
    /// Para frases se usa el snippet nativo por documento y se completa con
    /// selección propia sólo los documentos donde la verificación nativa falla.
    /// </summary>
    private static PhraseHybridResult MeasurePhraseHybrid(
        SqliteConnection connection,
        ContentQuerySpec spec,
        ContentBaseKind kind,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        var sample = ExecuteNativeSnippets(connection, spec);
        var fallback = sample
            .Where(row => !VerifyNative(row.Snippet, spec))
            .Select(row => row.Seq)
            .ToHashSet();

        for (var index = 0; index < warmup; index++)
        {
            _ = ExecuteHybridRows(connection, spec, kind, fallback);
        }

        var inflateBefore = ContentCompression.InflateCalls;
        var totals = new List<double>(runs);
        var documents = 0;
        var verified = 0;
        var failures = new List<string>();

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var rows = ExecuteHybridRows(connection, spec, kind, fallback);
            watch.Stop();
            totals.Add(watch.Elapsed.TotalMilliseconds);

            if (index != 0)
            {
                continue;
            }

            documents = rows.Count;

            foreach (var row in rows)
            {
                var ok = row.OwnFragments is not null
                    ? ContentText.VerifyFragments(row.OwnFragments, spec)
                    : VerifyNative(row.Snippet, spec);

                if (ok)
                {
                    verified++;
                }
                else
                {
                    failures.Add($"seq {row.Seq}: el fragmento híbrido no muestra la frase.");
                }
            }
        }

        var inflateCalls = ContentCompression.InflateCalls - inflateBefore;

        foreach (var failure in failures)
        {
            issues.Add($"{kind} / {spec.Label}: {failure}");
        }

        var (p50, p95) = Percentiles(totals);
        return new PhraseHybridResult(
            p50,
            p95,
            documents,
            verified,
            documents - fallback.Count,
            fallback.Count,
            (int)Math.Max(0, inflateCalls / Math.Max(1, runs)),
            failures);
    }

    private static List<(long Seq, string Snippet, IReadOnlyList<SnippetFragment>? OwnFragments)>
        ExecuteHybridRows(
            SqliteConnection connection,
            ContentQuerySpec spec,
            ContentBaseKind kind,
            IReadOnlySet<long> fallback)
    {
        var rows = ExecuteNativeSnippets(connection, spec);
        var results = new List<(long, string, IReadOnlyList<SnippetFragment>?)>(rows.Count);

        foreach (var (seq, snippet) in rows)
        {
            IReadOnlyList<SnippetFragment>? own = null;

            if (fallback.Contains(seq))
            {
                own = ContentText.BuildSnippets(FetchText(connection, kind, seq), spec);
            }

            results.Add((seq, snippet, own));
        }

        return results;
    }

    private static string FetchText(SqliteConnection connection, ContentBaseKind kind, long seq)
    {
        using var command = connection.CreateCommand();
        command.CommandText = ContentDatabaseBuilder.IsView(kind)
            ? "SELECT text FROM documents_text WHERE seq = $seq;"
            : "SELECT text FROM documents WHERE seq = $seq;";
        command.Add("$seq", seq);
        return (string)(command.ExecuteScalar()
            ?? throw new InvalidOperationException($"No se encontró texto para seq {seq}."));
    }

    /// <summary>
    /// Para varios términos se lee el texto desde la vista (o desde la tabla
    /// en B) y se elige la ventana con el mismo criterio que D1.
    /// </summary>
    private static NativeFragments MeasureSqlSelection(
        SqliteConnection connection,
        ContentQuerySpec spec,
        ContentBaseKind kind,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        for (var index = 0; index < warmup; index++)
        {
            _ = ExecuteSelectionRows(connection, spec, kind);
        }

        var inflateBefore = ContentCompression.InflateCalls;
        var totals = new List<double>(runs);
        var documents = 0;
        var verified = 0;
        var failures = new List<string>();

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var rows = ExecuteSelectionRows(connection, spec, kind);
            var built = new List<(long Seq, IReadOnlyList<SnippetFragment> Fragments)>();

            foreach (var (seq, text) in rows)
            {
                built.Add((seq, ContentText.BuildSnippets(text, spec)));
            }

            watch.Stop();
            totals.Add(watch.Elapsed.TotalMilliseconds);

            if (index != 0)
            {
                continue;
            }

            foreach (var (seq, fragments) in built)
            {
                documents++;

                if (ContentText.VerifyFragments(fragments, spec))
                {
                    verified++;
                }
                else
                {
                    failures.Add($"seq {seq}: la ventana elegida no contiene la coincidencia esperada.");
                }
            }
        }

        var inflateCalls = ContentCompression.InflateCalls - inflateBefore;

        foreach (var failure in failures)
        {
            issues.Add($"{kind} / {spec.Label}: {failure}");
        }

        var (p50, p95) = Percentiles(totals);
        return new NativeFragments(
            p50,
            p95,
            documents,
            verified,
            failures,
            (int)Math.Max(0, inflateCalls / Math.Max(1, runs)));
    }

    private static List<(long Seq, string Text)> ExecuteSelectionRows(
        SqliteConnection connection,
        ContentQuerySpec spec,
        ContentBaseKind kind)
    {
        using var command = connection.CreateCommand();
        command.CommandText = ContentDatabaseBuilder.IsView(kind)
            ? """
                SELECT d.seq, t.text
                  FROM docs_fts
                  JOIN documents d ON d.seq = docs_fts.rowid
                  JOIN documents_text t ON t.seq = d.seq
                 WHERE docs_fts MATCH $query
                 ORDER BY rank
                 LIMIT $limit;
                """
            : """
                SELECT d.seq, d.text
                  FROM docs_fts
                  JOIN documents d ON d.seq = docs_fts.rowid
                 WHERE docs_fts MATCH $query
                 ORDER BY rank
                 LIMIT $limit;
                """;
        command.Add("$query", spec.FtsQuery);
        command.Add("$limit", PageSize);

        var rows = new List<(long, string)>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.GetString(1)));
        }

        return rows;
    }

    private static List<(long Seq, string Snippet)> ExecuteNativeSnippets(
        SqliteConnection connection,
        ContentQuerySpec spec)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.seq, snippet(docs_fts, 0, $open, $close, '…', 24)
              FROM docs_fts
              JOIN documents d ON d.seq = docs_fts.rowid
             WHERE docs_fts MATCH $query
             ORDER BY rank
             LIMIT $limit;
            """;
        command.Add("$query", spec.FtsQuery);
        command.Add("$open", "\u0001");
        command.Add("$close", "\u0002");
        command.Add("$limit", PageSize);

        var rows = new List<(long, string)>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1)));
        }

        return rows;
    }

    private static bool VerifyNative(string snippet, ContentQuerySpec spec)
    {
        var clean = snippet.Replace("\u0001", string.Empty, StringComparison.Ordinal)
            .Replace("\u0002", string.Empty, StringComparison.Ordinal);

        if (spec.Kind == ContentQueryKind.Substring)
        {
            return ContentText.FoldCase(clean).Contains(spec.Substring ?? string.Empty, StringComparison.Ordinal);
        }

        if (spec.Kind == ContentQueryKind.Phrase)
        {
            return ContentText.VerifyFragments(
                new[] { new SnippetFragment(clean, Array.Empty<Itarsh.Core.Text.TextMatch>()) },
                spec);
        }

        if (spec.Kind == ContentQueryKind.MultiWord)
        {
            return spec.Terms.Any(term => ContentText.ContainsToken(clean, term, prefix: false));
        }

        return ContentText.VerifyFragments(
            new[] { new SnippetFragment(clean, Array.Empty<Itarsh.Core.Text.TextMatch>()) },
            spec);
    }

    private static NativeCheck CheckNativeHighlight(
        SqliteConnection connection,
        ContentBaseKind kind,
        IReadOnlyList<PlannedQuery> plan,
        List<string> issues)
    {
        var spec = plan.First(item => item.Spec.Label == "Palabra frecuente").Spec;

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT d.seq, highlight(docs_fts, 0, $open, $close)
                  FROM docs_fts
                  JOIN documents d ON d.seq = docs_fts.rowid
                 WHERE docs_fts MATCH $query
                 ORDER BY rank
                 LIMIT 1;
                """;
            command.Add("$query", spec.FtsQuery);
            command.Add("$open", "\u0001");
            command.Add("$close", "\u0002");
            using var reader = command.ExecuteReader();

            if (!reader.Read())
            {
                return new NativeCheck(kind.ToString(), false, "highlight() no devolvió resultados.");
            }

            var seq = reader.GetInt64(0);
            var highlighted = reader.GetString(1);
            var clean = highlighted.Replace("\u0001", string.Empty, StringComparison.Ordinal)
                .Replace("\u0002", string.Empty, StringComparison.Ordinal);
            var stored = ContentDatabaseBuilder.DecompressFor(
                kind,
                ReadCompressedText(connection, seq));

            var ok = clean.Equals(stored, StringComparison.Ordinal)
                && highlighted.Contains('\u0001');

            var detail = $"limpio={clean.Length}, guardado={stored.Length}";

            if (!ok)
            {
                var limit = Math.Min(clean.Length, stored.Length);
                var difference = -1;

                for (var index = 0; index < limit; index++)
                {
                    if (clean[index] != stored[index])
                    {
                        difference = index;
                        break;
                    }
                }

                detail += $", primera_diferencia={difference}";

                if (difference >= 0)
                {
                    var start = Math.Max(0, difference - 20);
                    detail += $", limpio=«{clean.Substring(start, Math.Min(60, clean.Length - start))}»" +
                        $", guardado=«{stored.Substring(start, Math.Min(60, stored.Length - start))}»";
                }
            }

            var message = ok
                ? "highlight() devuelve el texto completo desde la vista y marca la coincidencia."
                : $"highlight() no coincide con el texto comprimido ({detail}).";

            if (!ok)
            {
                issues.Add($"{kind} / highlight: {message}");
            }

            return new NativeCheck(kind.ToString(), ok, message);
        }
        catch (SqliteException exception)
        {
            issues.Add($"{kind} / highlight: {exception.Message}");
            return new NativeCheck(kind.ToString(), false, exception.Message);
        }
    }

    private static byte[] ReadCompressedText(SqliteConnection connection, long seq)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT text_zlib FROM documents WHERE seq = $seq;";
        command.Add("$seq", seq);
        return (byte[])(command.ExecuteScalar()
            ?? throw new InvalidOperationException($"No se encontró texto comprimido para seq {seq}."));
    }

    private static List<double> Measure(
        Action action,
        int runs,
        int warmup,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < warmup; index++)
        {
            action();
        }

        var times = new List<double>(runs);

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            action();
            watch.Stop();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        return times;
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

    private sealed record OwnFragments(
        double P50,
        double P95,
        double ReadP50,
        double ReadP95,
        double DecompressP50,
        double DecompressP95,
        double SelectP50,
        double SelectP95,
        int Documents,
        int Verified,
        IReadOnlyList<string> Failures);

    private sealed record NativeFragments(
        double P50,
        double P95,
        int Documents,
        int Verified,
        IReadOnlyList<string> Failures,
        int InflateCallsPerRun);

    private sealed record PhraseHybridResult(
        double P50,
        double P95,
        int Documents,
        int Verified,
        int NativeVerified,
        int FallbackDocuments,
        int InflateCallsPerRun,
        IReadOnlyList<string> Failures);
}
