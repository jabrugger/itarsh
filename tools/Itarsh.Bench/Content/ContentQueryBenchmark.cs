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
        var issues = new List<string>();
        var resources = new List<BaseQueryResources>();
        NativeCheck native = new("—", false, "No se evaluó highlight().");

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

                double? fragmentP50 = null;
                double? fragmentP95 = null;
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

                if (kind is ContentBaseKind.D1_CompressedContentless)
                {
                    var fragments = MeasureOwnFragments(
                        connection,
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
                else if (kind is ContentBaseKind.D2_CompressedView or ContentBaseKind.B_TextWordFts
                    or ContentBaseKind.E_TextTrigram)
                {
                    var fragments = MeasureNativeFragments(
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
                    note = kind == ContentBaseKind.D2_CompressedView
                        ? spec.Kind is ContentQueryKind.Phrase or ContentQueryKind.MultiWord
                            ? "D2: texto de la vista + selección propia (frase/multi)."
                            : "D2: snippet() nativo sobre vista con descompresión."
                        : spec.Kind is ContentQueryKind.Phrase or ContentQueryKind.MultiWord
                            ? "Texto almacenado + selección propia (frase/multi)."
                            : "Fragmento nativo de FTS5 sobre texto almacenado.";

                    snippets.Add(new SnippetCheck(
                        kind.ToString(), spec.Label, fragments.Documents, fragments.Verified, fragments.Failures));
                }
                else
                {
                    note = "C: sin texto almacenado, no hay fragmentos.";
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

            if (kind == ContentBaseKind.D2_CompressedView && native.Base == "—")
            {
                native = CheckNativeHighlight(connection, plan, issues);
            }

            var usage = monitor.Stop();
            resources.Add(new BaseQueryResources(
                kind.ToString(),
                usage,
                ContentCompression.InflateCalls - inflateBefore));
        }

        var d1 = databases.FirstOrDefault(item => item.Kind == ContentBaseKind.D1_CompressedContentless);
        var d2 = databases.FirstOrDefault(item => item.Kind == ContentBaseKind.D2_CompressedView);

        var mutation = new MutationCheck(false, "No se evaluó.");
        var rebuild = new RebuildCheck(false, "No se evaluó.", 0, 0);
        ConcurrencyResult? concurrency = null;

        if (d1.DatabasePath is not null)
        {
            var copy = Path.Combine(workDirectory, "d1-copy.db");
            ContentDatabaseBuilder.CopyDatabase(d1.DatabasePath, copy);
            rebuild = ContentDatabaseBuilder.Rebuild(ContentBaseKind.D1_CompressedContentless, copy);
            mutation = ContentDatabaseBuilder.VerifyMutation(
                ContentBaseKind.D1_CompressedContentless,
                copy,
                Path.Combine(workDirectory, "d1-mutation.db"));

            if (!skipConcurrency)
            {
                concurrency = ConcurrencyBenchmark.Run(copy, workDirectory, cancellationToken);
            }
        }

        if (d2.DatabasePath is not null)
        {
            var copy = Path.Combine(workDirectory, "d2-copy.db");
            ContentDatabaseBuilder.CopyDatabase(d2.DatabasePath, copy);
            var d2Rebuild = ContentDatabaseBuilder.Rebuild(ContentBaseKind.D2_CompressedView, copy);

            rebuild = new RebuildCheck(
                rebuild.Passed && d2Rebuild.Passed,
                $"{rebuild.Message} {d2Rebuild.Message}".Trim(),
                rebuild.Documents + d2Rebuild.Documents,
                rebuild.InflateCalls + d2Rebuild.InflateCalls);

            var d2Mutation = ContentDatabaseBuilder.VerifyMutation(
                ContentBaseKind.D2_CompressedView,
                copy,
                Path.Combine(workDirectory, "d2-mutation.db"));

            mutation = new MutationCheck(
                mutation.Passed && d2Mutation.Passed,
                $"D1: {mutation.Message} D2: {d2Mutation.Message}");
        }

        return new QueryBenchmarkResult(
            queries, snippets, mutation, rebuild, native, concurrency, resources, runs, warmup, issues);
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
        ContentQuerySpec spec,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        for (var index = 0; index < warmup; index++)
        {
            var page = ExecutePage(connection, spec.FtsQuery);
            ReadOwnFragments(connection, page, spec);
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
                var text = ContentCompression.Decompress(blob);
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

    private static void ReadOwnFragments(SqliteConnection connection, IReadOnlyList<long> page, ContentQuerySpec spec)
    {
        foreach (var seq in page)
        {
            var text = ContentCompression.Decompress(ReadCompressedText(connection, seq));
            _ = ContentText.BuildSnippets(text, spec);
        }
    }

    private static NativeFragments MeasureNativeFragments(
        SqliteConnection connection,
        ContentQuerySpec spec,
        ContentBaseKind kind,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        if (spec.Kind is ContentQueryKind.Phrase or ContentQueryKind.MultiWord)
        {
            return MeasureSqlSelection(connection, spec, kind, runs, warmup, cancellationToken, issues);
        }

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

    /// <summary>
    /// Para frase y varios términos, snippet() no garantiza una ventana que
    /// contenga todos los términos. Se lee el texto desde la vista (o desde la
    /// tabla en B) y se elige la ventana con el mismo criterio que D1.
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
        command.CommandText = kind == ContentBaseKind.D2_CompressedView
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
                return new NativeCheck("D2", false, "highlight() no devolvió resultados.");
            }

            var seq = reader.GetInt64(0);
            var highlighted = reader.GetString(1);
            var clean = highlighted.Replace("\u0001", string.Empty, StringComparison.Ordinal)
                .Replace("\u0002", string.Empty, StringComparison.Ordinal);
            var stored = ContentCompression.Decompress(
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
                issues.Add($"D2 / highlight: {message}");
            }

            return new NativeCheck("D2", ok, message);
        }
        catch (SqliteException exception)
        {
            issues.Add($"D2 / highlight: {exception.Message}");
            return new NativeCheck("D2", false, exception.Message);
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
}
