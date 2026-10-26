using System.Diagnostics;
using System.Globalization;
using System.Text;
using Itarsh.Core.Content;
using Itarsh.Core.Model;
using Itarsh.Core.Search;
using Itarsh.Core.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Búsqueda de contenido sobre D2B: FTS5 por palabras con vista externa que
/// descomprime Brotli. El primer resultado no calcula fragmentos; se piden
/// después sólo para la página visible.
/// </summary>
public sealed class SqliteContentSearchService : IContentSearchService
{
    private const string EntryProjection = """
        f.id, f.root_id, r.path AS root_path, r.is_available AS root_available,
        f.relative_path, f.name, f.extension, f.size_bytes, f.created_utc,
        f.modified_utc, f.observed_utc, f.content_version, f.identity, f.state
        """;

    private readonly SqliteConnectionFactory _factory;

    public SqliteContentSearchService(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public Task<ContentSearchResult> SearchAsync(
        ContentSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var normalized = query.Clamp();
        return Task.Run(() => ExecuteSearch(normalized, cancellationToken), cancellationToken);
    }

    public Task<IReadOnlyDictionary<Guid, ContentSnippet>> LoadSnippetsAsync(
        IReadOnlyList<SearchHit> hits,
        ContentSearchQuery query,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteSnippets(hits, query, cancellationToken), cancellationToken);

    private ContentSearchResult ExecuteSearch(ContentSearchQuery query, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var parsed = ContentQueryParser.Parse(query.Text);

        if (parsed.IsEmpty)
        {
            return ContentSearchResult.Empty(stopwatch.Elapsed);
        }

        using var connection = _factory.Open();
        var filters = BuildFilters(query, out var parameters);
        var cursor = query.Cursor;
        var cursorCondition = "1";
        string order = "rank, name_folded, id";

        if (cursor is { } c)
        {
            cursorCondition = """
                (rank > $cursor_rank
                 OR (rank = $cursor_rank AND name_folded > $cursor_name)
                 OR (rank = $cursor_rank AND name_folded = $cursor_name AND id > $cursor_id))
                """;
            parameters["$cursor_rank"] = c.Rank;
            parameters["$cursor_name"] = c.NameFolded;
            parameters["$cursor_id"] = SqliteValues.Blob(c.Id);
        }

        var sql = $"""
            WITH ranked AS (
                SELECT {EntryProjection},
                       bm25(content_fts) AS rank,
                       f.name_folded AS name_folded
                  FROM content_fts
                  JOIN file_content c ON c.document_seq = content_fts.rowid
                  JOIN files f ON f.seq = c.document_seq
                  JOIN roots r ON r.id = f.root_id
                 WHERE content_fts MATCH $match
                   AND {string.Join(" AND ", filters)}
            )
            SELECT id, root_id, root_path, root_available, relative_path, name, extension,
                   size_bytes, created_utc, modified_utc, observed_utc,
                   content_version, identity, state, rank
              FROM ranked
             WHERE {cursorCondition}
             ORDER BY {order}
             LIMIT $take;
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Add("$match", parsed.FtsQuery);
        command.Add("$take", query.Limit + 1);

        foreach (var parameter in parameters)
        {
            command.Add(parameter.Key, parameter.Value);
        }

        var rankedHits = new List<(SearchHit Hit, double Rank)>(query.Limit + 1);
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            rankedHits.Add((
                new SearchHit(ReadEntry(reader), MatchField.Content),
                reader.GetDouble(14)));
        }

        var hasMore = rankedHits.Count > query.Limit;

        if (hasMore)
        {
            rankedHits.RemoveAt(rankedHits.Count - 1);
        }

        var hits = rankedHits.Select(item => item.Hit).ToArray();
        ContentSearchCursor? next = null;

        if (hasMore && rankedHits.Count > 0)
        {
            var last = rankedHits[^1];
            next = new ContentSearchCursor(
                last.Rank,
                SearchText.Fold(last.Hit.Entry.Name),
                last.Hit.Entry.Id);
        }

        var (pending, indexed) = Counts(connection, query);

        return new ContentSearchResult(
            hits,
            hasMore,
            next,
            pending,
            indexed,
            stopwatch.Elapsed);
    }

    private IReadOnlyDictionary<Guid, ContentSnippet> ExecuteSnippets(
        IReadOnlyList<SearchHit> hits,
        ContentSearchQuery query,
        CancellationToken cancellationToken)
    {
        if (hits.Count == 0)
        {
            return new Dictionary<Guid, ContentSnippet>();
        }

        var parsed = ContentQueryParser.Parse(query.Text);
        using var connection = _factory.Open();
        var byId = hits.ToDictionary(hit => hit.Entry.Id);
        var ids = byId.Keys.ToArray();
        var parameters = new List<string>(ids.Length);

        for (var index = 0; index < ids.Length; index++)
        {
            parameters.Add($"$id{index}");
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT c.file_id,
                   c.document_seq,
                   snippet(content_fts, 0, $open, $close, '…', 24)
              FROM content_fts
              JOIN file_content c ON c.document_seq = content_fts.rowid
             WHERE content_fts MATCH $match
               AND c.file_id IN ({string.Join(", ", parameters)});
            """;
        command.Add("$match", parsed.FtsQuery);
        command.Add("$open", "\u0001");
        command.Add("$close", "\u0002");

        for (var index = 0; index < ids.Length; index++)
        {
            command.Add(parameters[index], SqliteValues.Blob(ids[index]));
        }

        var snippets = new Dictionary<Guid, ContentSnippet>();
        var fallback = new List<(Guid Id, long Seq)>();

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = reader.GetGuid(0);
                var seq = reader.GetInt64(1);
                var native = ParseMarkedSnippet(reader.GetString(2));

                if (Verify(native, parsed))
                {
                    snippets[id] = native;
                }
                else
                {
                    fallback.Add((id, seq));
                }
            }
        }

        foreach (var (id, seq) in fallback)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var text = FetchText(connection, seq);
            var fragments = ContentText.BuildSnippets(text, parsed.SnippetSpec);
            snippets[id] = Combine(fragments);
        }

        // Si FTS no devolvió una fila para algún resultado (por una versión
        // recién cambiada), se entrega un fragmento vacío en lugar de fallar.
        foreach (var id in ids)
        {
            snippets.TryAdd(id, new ContentSnippet(string.Empty, Array.Empty<TextMatch>()));
        }

        return snippets;
    }

    private static List<string> BuildFilters(
        ContentSearchQuery query,
        out Dictionary<string, object?> parameters)
    {
        var filters = new List<string>
        {
            "f.state = 'present'",
            "c.state = 'processed'"
        };
        parameters = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (query.RootId is { } rootId)
        {
            filters.Add("f.root_id = $root");
            parameters["$root"] = SqliteValues.Blob(rootId);
        }

        var extensions = query.NormalizedExtensions;

        if (extensions.Count > 0)
        {
            var names = new List<string>(extensions.Count);

            for (var index = 0; index < extensions.Count; index++)
            {
                var name = $"$extension{index}";
                names.Add(name);
                parameters[name] = extensions[index];
            }

            filters.Add($"f.extension IN ({string.Join(", ", names)})");
        }

        if (query.ModifiedFrom is { } from)
        {
            filters.Add("f.modified_utc >= $modified_from");
            parameters["$modified_from"] = SqliteValues.ToTicks(from);
        }

        if (query.ModifiedTo is { } to)
        {
            filters.Add("f.modified_utc <= $modified_to");
            parameters["$modified_to"] = SqliteValues.ToTicks(to);
        }

        return filters;
    }

    private static (int Pending, int Indexed) Counts(SqliteConnection connection, ContentSearchQuery query)
    {
        var filters = new List<string> { "f.state = 'present'" };
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (query.RootId is { } rootId)
        {
            filters.Add("f.root_id = $root");
            parameters["$root"] = SqliteValues.Blob(rootId);
        }

        var extensions = query.NormalizedExtensions;

        if (extensions.Count > 0)
        {
            var names = new List<string>(extensions.Count);

            for (var index = 0; index < extensions.Count; index++)
            {
                var name = $"$extension{index}";
                names.Add(name);
                parameters[name] = extensions[index];
            }

            filters.Add($"f.extension IN ({string.Join(", ", names)})");
        }

        using var pending = connection.CreateCommand();
        pending.CommandText = $"""
            SELECT COUNT(*)
              FROM content_queue q
              JOIN files f ON f.id = q.file_id
             WHERE q.state IN ('pending', 'processing')
               AND {string.Join(" AND ", filters)};
            """;
        using var indexed = connection.CreateCommand();
        indexed.CommandText = $"""
            SELECT COUNT(*)
              FROM file_content c
              JOIN files f ON f.id = c.file_id
             WHERE c.state = 'processed'
               AND {string.Join(" AND ", filters)};
            """;

        foreach (var parameter in parameters)
        {
            pending.Add(parameter.Key, parameter.Value);
            indexed.Add(parameter.Key, parameter.Value);
        }

        return (
            Convert.ToInt32(pending.ExecuteScalar(), CultureInfo.InvariantCulture),
            Convert.ToInt32(indexed.ExecuteScalar(), CultureInfo.InvariantCulture));
    }

    private static CatalogEntry ReadEntry(SqliteDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        RootId = reader.GetGuid(1),
        RootPath = reader.GetString(2),
        RootAvailable = reader.GetInt64(3) != 0,
        RelativePath = reader.GetString(4),
        Name = reader.GetString(5),
        Extension = reader.GetString(6),
        SizeBytes = reader.GetInt64(7),
        CreatedUtc = SqliteValues.FromTicks(reader.GetInt64(8)),
        ModifiedUtc = SqliteValues.FromTicks(reader.GetInt64(9)),
        ObservedUtc = SqliteValues.FromTicks(reader.GetInt64(10)),
        ContentVersion = reader.GetInt64(11),
        Identity = reader.GetNullableString(12),
        State = reader.GetString(13) == SqliteValues.StatePresent ? EntryState.Present : EntryState.Missing
    };

    private static ContentSnippet ParseMarkedSnippet(string marked)
    {
        var text = new StringBuilder(marked.Length);
        var highlights = new List<TextMatch>();
        var start = -1;

        foreach (var character in marked)
        {
            if (character == '\u0001')
            {
                start = text.Length;
            }
            else if (character == '\u0002')
            {
                if (start >= 0 && text.Length > start)
                {
                    highlights.Add(new TextMatch(start, text.Length - start));
                }

                start = -1;
            }
            else
            {
                text.Append(character);
            }
        }

        var clean = StripBoundary(text.ToString(), highlights);
        return new ContentSnippet(clean, highlights);
    }

    private static string StripBoundary(string text, List<TextMatch> highlights)
    {
        var boundary = ContentText.SectionBoundaryToken;
        var searchFrom = 0;

        while (true)
        {
            var index = text.IndexOf(boundary, searchFrom, StringComparison.Ordinal);

            if (index < 0)
            {
                break;
            }

            text = text[..index] + " " + text[(index + boundary.Length)..];
            var removed = boundary.Length - 1;

            for (var item = 0; item < highlights.Count; item++)
            {
                if (highlights[item].Start >= index + boundary.Length)
                {
                    highlights[item] = new TextMatch(
                        highlights[item].Start - removed,
                        highlights[item].Length);
                }
            }

            searchFrom = index + 1;
        }

        return text;
    }

    private static bool Verify(ContentSnippet snippet, ParsedContentQuery query)
    {
        var fragment = new SnippetFragment(
            snippet.Text,
            Array.Empty<TextMatch>());

        if (query.Phrases.Count == 1 && query.Words.Count == 0)
        {
            return ContentText.VerifyFragments(
                new[] { fragment },
                new ContentQuerySpec("frase", ContentQueryKind.Phrase, query.Phrases[0], query.FtsQuery));
        }

        var terms = query.Words
            .Concat(query.Phrases.SelectMany(phrase => phrase))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return terms.All(term => ContentText.ContainsToken(snippet.Text, term, prefix: false));
    }

    private static string FetchText(SqliteConnection connection, long seq)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT text FROM content_text WHERE document_seq = $seq;";
        command.Add("$seq", seq);
        return command.ExecuteScalar() as string ?? string.Empty;
    }

    private static ContentSnippet Combine(IReadOnlyList<SnippetFragment> fragments)
    {
        if (fragments.Count == 0)
        {
            return new ContentSnippet(string.Empty, Array.Empty<TextMatch>());
        }

        if (fragments.Count == 1)
        {
            return new ContentSnippet(fragments[0].Text, fragments[0].Highlights);
        }

        var text = new StringBuilder();
        var highlights = new List<TextMatch>();

        foreach (var fragment in fragments)
        {
            if (text.Length > 0)
            {
                text.Append(" … ");
            }

            var offset = text.Length;
            text.Append(fragment.Text);

            foreach (var highlight in fragment.Highlights)
            {
                highlights.Add(new TextMatch(offset + highlight.Start, highlight.Length));
            }
        }

        return new ContentSnippet(text.ToString(), highlights);
    }
}
