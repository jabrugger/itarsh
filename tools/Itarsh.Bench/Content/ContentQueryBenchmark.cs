using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Itarsh.Core.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

public enum ContentQueryKind
{
    Word,
    MultiWord,
    Phrase,
    Substring
}

public sealed record ContentQuerySpec(
    string Label,
    ContentQueryKind Kind,
    IReadOnlyList<string> Terms,
    string? Substring,
    string FtsQuery);

public sealed record QueryMeasurement(
    string Base,
    string Label,
    string Query,
    int Matches,
    int Expected,
    bool Verified,
    double P50Ms,
    double P95Ms,
    int Runs);

public sealed record SnippetMeasurement(
    string QueryLabel,
    int Documents,
    int Verified,
    double P50Ms,
    double P95Ms,
    string Warning);

public sealed record MutationCheck(bool Passed, string Message);

public sealed record QueryBenchmarkResult(
    IReadOnlyList<QueryMeasurement> Queries,
    IReadOnlyList<SnippetMeasurement> Snippets,
    MutationCheck Mutation,
    IReadOnlyList<string> Issues);

public static class ContentQueryBenchmark
{
    private static readonly Regex WordPattern = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);

    public static QueryBenchmarkResult Run(
        IReadOnlyList<(ContentBaseKind Kind, string DatabasePath)> databases,
        IReadOnlyList<ExtractedContent> documents,
        int runs,
        int warmup,
        CancellationToken cancellationToken)
    {
        var analysis = new Analysis(documents);
        var specs = analysis.BuildQueries();
        var queries = new List<QueryMeasurement>();
        var snippets = new List<SnippetMeasurement>();
        var issues = new List<string>();

        foreach (var (kind, path) in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (kind == ContentBaseKind.A_Text)
            {
                continue;
            }

            using var connection = ContentDatabaseBuilder.Open(path);

            foreach (var spec in specs)
            {
                if (kind is not ContentBaseKind.E_TextTrigram && spec.Kind == ContentQueryKind.Substring)
                {
                    continue;
                }

                var expected = analysis.ExpectedCount(spec, kind);
                var matches = CountMatches(connection, spec.FtsQuery);
                var verified = matches == expected;

                if (!verified)
                {
                    issues.Add($"{kind} / {spec.Label}: FTS={matches}, esperado={expected}.");
                }

                var times = new List<double>(runs);
                var page = ExecutePage(connection, spec.FtsQuery, 10);

                for (var index = 0; index < warmup; index++)
                {
                    ExecutePage(connection, spec.FtsQuery, 10);
                }

                for (var index = 0; index < runs; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var watch = Stopwatch.StartNew();
                    _ = ExecutePage(connection, spec.FtsQuery, 10);
                    watch.Stop();
                    times.Add(watch.Elapsed.TotalMilliseconds);
                }

                var (p50, p95) = Percentiles(times);
                queries.Add(new QueryMeasurement(
                    kind.ToString(),
                    spec.Label,
                    spec.FtsQuery,
                    matches,
                    expected,
                    verified,
                    p50,
                    p95,
                    runs));

                if (kind == ContentBaseKind.D_CompressedWordFts && page.Count > 0)
                {
                    var snippet = MeasureSnippets(
                        connection,
                        spec,
                        page,
                        documents,
                        runs,
                        warmup,
                        cancellationToken,
                        issues);
                    snippets.Add(snippet);
                }
            }
        }

        var mutation = VerifyMutations(databases);
        return new QueryBenchmarkResult(queries, snippets, mutation, issues);
    }

    private static SnippetMeasurement MeasureSnippets(
        SqliteConnection connection,
        ContentQuerySpec spec,
        IReadOnlyList<long> page,
        IReadOnlyList<ExtractedContent> documents,
        int runs,
        int warmup,
        CancellationToken cancellationToken,
        List<string> issues)
    {
        var tokens = spec.Terms;
        var verified = 0;
        var warning = string.Empty;

        foreach (var seq in page)
        {
            if (seq < 1 || seq > documents.Count)
            {
                warning = "Resultado de FTS fuera del rango de documentos.";
                continue;
            }

            try
            {
                var compressed = ContentDatabaseBuilder.ReadCompressedText(connection, seq);
                var text = ContentCompression.Decompress(compressed);

                if (!string.Equals(text, documents[(int)seq - 1].Text, StringComparison.Ordinal))
                {
                    warning = "El texto descomprimido no coincide con el extraído.";
                    continue;
                }

                var snippet = BuildSnippet(text, tokens);

                if (snippet.Verified)
                {
                    verified++;
                }
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException)
            {
                warning = exception.Message;
            }
        }

        var times = new List<double>(runs);

        for (var index = 0; index < warmup; index++)
        {
            ReadPage(connection, page, tokens);
        }

        for (var index = 0; index < runs; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            ReadPage(connection, page, tokens);
            watch.Stop();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        if (verified < page.Count && string.IsNullOrEmpty(warning))
        {
            warning = "Algunos fragmentos no contienen el término buscado.";
        }

        var (p50, p95) = Percentiles(times);
        return new SnippetMeasurement(spec.Label, page.Count, verified, p50, p95, warning);
    }

    private static void ReadPage(
        SqliteConnection connection,
        IReadOnlyList<long> page,
        IReadOnlyList<string> tokens)
    {
        foreach (var seq in page)
        {
            var bytes = ContentDatabaseBuilder.ReadCompressedText(connection, seq);
            var text = ContentCompression.Decompress(bytes);
            _ = BuildSnippet(text, tokens);
        }
    }

    private static (string Text, bool Verified) BuildSnippet(string text, IReadOnlyList<string> tokens)
    {
        var matches = SearchText.FindMatches(text, tokens);

        if (matches.Count == 0)
        {
            var fallback = text.Length <= 240 ? text : text[..240];
            return (NormalizeSnippet(fallback), false);
        }

        var match = matches[0];
        var start = Math.Max(0, match.Start - 80);
        var length = Math.Min(260, text.Length - start);
        var snippet = text.Substring(start, length);
        return (NormalizeSnippet(snippet), SearchText.FindMatches(snippet, tokens).Count > 0);
    }

    private static string NormalizeSnippet(string value) =>
        Regex.Replace(value, @"\s+", " ").Trim();

    private static MutationCheck VerifyMutations(
        IReadOnlyList<(ContentBaseKind Kind, string DatabasePath)> databases)
    {
        var d = databases.FirstOrDefault(item => item.Kind == ContentBaseKind.D_CompressedWordFts);

        if (d.DatabasePath is null)
        {
            return new MutationCheck(false, "No se construyó la base D.");
        }

        try
        {
            using var connection = ContentDatabaseBuilder.Open(d.DatabasePath);
            var seq = Convert.ToInt64(
                Scalar(connection, "SELECT COALESCE(MAX(seq), 0) + 1 FROM documents;"),
                CultureInfo.InvariantCulture);

            var alpha = "zzalphaunico";
            var beta = "zzgammaunico";
            var original = ContentCompression.Compress(alpha);

            using (var transaction = connection.BeginTransaction())
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO documents (
                        seq, source_path, title, language, original_bytes, text_bytes, compressed_bytes, text_zlib)
                    VALUES ($seq, 'mutation-check', 'mutation-check', '', 0, $textBytes, $compressedBytes, $blob);
                    """;
                insert.Add("$seq", seq);
                insert.Add("$textBytes", Encoding.UTF8.GetByteCount(alpha));
                insert.Add("$compressedBytes", original.Length);
                insert.Add("$blob", original);
                insert.ExecuteNonQuery();

                using var fts = connection.CreateCommand();
                fts.Transaction = transaction;
                fts.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
                fts.Add("$seq", seq);
                fts.Add("$text", alpha);
                fts.ExecuteNonQuery();

                transaction.Commit();
            }

            var inserted = CountMatches(connection, Quote(alpha)) == 1;

            using (var transaction = connection.BeginTransaction())
            {
                var replacement = ContentCompression.Compress(beta);

                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE documents
                       SET text_zlib = $blob, text_bytes = $textBytes, compressed_bytes = $compressedBytes
                     WHERE seq = $seq;
                    """;
                update.Add("$blob", replacement);
                update.Add("$textBytes", Encoding.UTF8.GetByteCount(beta));
                update.Add("$compressedBytes", replacement.Length);
                update.Add("$seq", seq);
                update.ExecuteNonQuery();

                using var deleteFts = connection.CreateCommand();
                deleteFts.Transaction = transaction;
                deleteFts.CommandText = "DELETE FROM docs_fts WHERE rowid = $seq;";
                deleteFts.Add("$seq", seq);
                deleteFts.ExecuteNonQuery();

                using var insertFts = connection.CreateCommand();
                insertFts.Transaction = transaction;
                insertFts.CommandText = "INSERT INTO docs_fts (rowid, text) VALUES ($seq, $text);";
                insertFts.Add("$seq", seq);
                insertFts.Add("$text", beta);
                insertFts.ExecuteNonQuery();

                transaction.Commit();
            }

            var oldGone = CountMatches(connection, Quote(alpha)) == 0;
            var newFound = CountMatches(connection, Quote(beta)) == 1;

            using (var transaction = connection.BeginTransaction())
            {
                using var delete = connection.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM docs_fts WHERE rowid = $seq;
                    DELETE FROM documents WHERE seq = $seq;
                    """;
                delete.Add("$seq", seq);
                delete.ExecuteNonQuery();
                transaction.Commit();
            }

            var deleted = CountMatches(connection, Quote(beta)) == 0;
            var passed = inserted && oldGone && newFound && deleted;
            var message = passed
                ? "Alta, actualización y baja sin coincidencias obsoletas."
                : $"Alta={inserted}, viejo ausente={oldGone}, nuevo={newFound}, baja={deleted}.";

            return new MutationCheck(passed, message);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException)
        {
            return new MutationCheck(false, exception.Message);
        }
    }

    private static int CountMatches(SqliteConnection connection, string query)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM docs_fts WHERE docs_fts MATCH $query;";
        command.Add("$query", query);
        return (int)Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static List<long> ExecutePage(SqliteConnection connection, string query, int limit)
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
        command.Add("$limit", limit);

        var results = new List<long>();
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            results.Add(reader.GetInt64(0));
        }

        return results;
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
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

    private static string Quote(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed class Analysis
    {
        private readonly string[] _folded;
        private readonly HashSet<string>[] _words;
        private readonly string[][] _tokens;
        private readonly Dictionary<string, int> _documentFrequency;

        public Analysis(IReadOnlyList<ExtractedContent> documents)
        {
            _folded = new string[documents.Count];
            _words = new HashSet<string>[documents.Count];
            _tokens = new string[documents.Count][];
            _documentFrequency = new Dictionary<string, int>(StringComparer.Ordinal);

            for (var index = 0; index < documents.Count; index++)
            {
                var folded = SearchText.Fold(documents[index].Text);
                var tokens = WordPattern.Matches(folded)
                    .Select(match => match.Value)
                    .ToArray();

                _folded[index] = folded;
                _tokens[index] = tokens;
                _words[index] = tokens.ToHashSet(StringComparer.Ordinal);

                foreach (var word in _words[index])
                {
                    _documentFrequency[word] = _documentFrequency.GetValueOrDefault(word) + 1;
                }
            }
        }

        public IReadOnlyList<ContentQuerySpec> BuildQueries()
        {
            var specs = new List<ContentQuerySpec>();
            var selectable = _documentFrequency
                .Where(pair => pair.Key.Length >= 4)
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToArray();

            if (selectable.Length == 0)
            {
                return specs;
            }

            var frequent = selectable[0].Key;
            var rare = selectable
                .OrderBy(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .FirstOrDefault(pair => pair.Key != frequent)
                .Key;

            specs.Add(new ContentQuerySpec(
                "Palabra frecuente",
                ContentQueryKind.Word,
                [frequent],
                null,
                Quote(frequent)));

            if (!string.IsNullOrEmpty(rare))
            {
                specs.Add(new ContentQuerySpec(
                    "Palabra poco frecuente",
                    ContentQueryKind.Word,
                    [rare],
                    null,
                    Quote(rare)));
            }

            var multi = FindPair((left, right) => true);

            if (multi is { } pair)
            {
                specs.Add(new ContentQuerySpec(
                    "Varias palabras",
                    ContentQueryKind.MultiWord,
                    [pair.Left, pair.Right],
                    null,
                    $"{Quote(pair.Left)} AND {Quote(pair.Right)}"));
            }

            var phrase = FindAdjacentPair();

            if (phrase is { } adjacent)
            {
                specs.Add(new ContentQuerySpec(
                    "Frase",
                    ContentQueryKind.Phrase,
                    [adjacent.Left, adjacent.Right],
                    null,
                    Quote($"{adjacent.Left} {adjacent.Right}")));
            }

            if (frequent.Length >= 4)
            {
                var start = frequent.Length >= 5 ? 1 : 0;
                var substring = frequent.Substring(start, 3);
                specs.Add(new ContentQuerySpec(
                    "Subcadena",
                    ContentQueryKind.Substring,
                    [substring],
                    substring,
                    Quote(substring)));
            }

            return specs;
        }

        public int ExpectedCount(ContentQuerySpec spec, ContentBaseKind kind)
        {
            var trigram = kind == ContentBaseKind.E_TextTrigram;
            var count = 0;

            for (var index = 0; index < _folded.Length; index++)
            {
                var matches = spec.Kind switch
                {
                    ContentQueryKind.Word => trigram
                        ? _folded[index].Contains(spec.Terms[0], StringComparison.Ordinal)
                        : _words[index].Contains(spec.Terms[0]),
                    ContentQueryKind.MultiWord => spec.Terms.All(term => trigram
                        ? _folded[index].Contains(term, StringComparison.Ordinal)
                        : _words[index].Contains(term)),
                    ContentQueryKind.Phrase => trigram
                        ? _folded[index].Contains(string.Join(' ', spec.Terms), StringComparison.Ordinal)
                        : ContainsAdjacent(_tokens[index], spec.Terms[0], spec.Terms[1]),
                    ContentQueryKind.Substring => _folded[index].Contains(spec.Substring!, StringComparison.Ordinal),
                    _ => false
                };

                if (matches)
                {
                    count++;
                }
            }

            return count;
        }

        private (string Left, string Right)? FindPair(Func<string, string, bool> predicate)
        {
            foreach (var tokenList in _tokens)
            {
                var candidates = tokenList
                    .Where(token => token.Length >= 3)
                    .Distinct(StringComparer.Ordinal)
                    .OrderByDescending(token => _documentFrequency.GetValueOrDefault(token))
                    .ThenBy(token => token, StringComparer.Ordinal)
                    .ToArray();

                for (var left = 0; left < candidates.Length; left++)
                {
                    for (var right = left + 1; right < candidates.Length; right++)
                    {
                        if (predicate(candidates[left], candidates[right]))
                        {
                            return (candidates[left], candidates[right]);
                        }
                    }
                }
            }

            return null;
        }

        private (string Left, string Right)? FindAdjacentPair()
        {
            for (var documentIndex = 0; documentIndex < _tokens.Length; documentIndex++)
            {
                var tokenList = _tokens[documentIndex];

                for (var index = 0; index + 1 < tokenList.Length; index++)
                {
                    if (tokenList[index].Length >= 3
                        && tokenList[index + 1].Length >= 3
                        && _folded[documentIndex].Contains(
                            $"{tokenList[index]} {tokenList[index + 1]}",
                            StringComparison.Ordinal))
                    {
                        return (tokenList[index], tokenList[index + 1]);
                    }
                }
            }

            return null;
        }

        private static bool ContainsAdjacent(IReadOnlyList<string> tokens, string left, string right)
        {
            for (var index = 0; index + 1 < tokens.Count; index++)
            {
                if (tokens[index] == left && tokens[index + 1] == right)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
