using System.Diagnostics;
using System.Globalization;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Itarsh.Core.Search;
using Itarsh.Core.Text;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

/// <summary>
/// Búsqueda sobre el catálogo local. Con FTS5 trigram resuelve fragmentos de
/// nombre y ruta; si no está disponible usa LIKE sobre las columnas plegadas.
/// </summary>
public sealed class SqliteSearchService : ISearchService
{
    private const int FtsUnknown = -1;
    private const int FtsUnavailable = 0;
    private const int FtsAvailable = 1;

    private const string EntryProjection = """
        f.id, f.root_id, r.path AS root_path, r.is_available AS root_available,
        f.relative_path, f.name, f.extension, f.size_bytes, f.created_utc,
        f.modified_utc, f.observed_utc, f.content_version, f.identity, f.state
        """;

    private readonly SqliteConnectionFactory _factory;
    private int _ftsState = FtsUnknown;

    public SqliteSearchService(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default)
    {
        var normalized = query.Clamp();
        return Task.Run(() => Execute(normalized, cancellationToken), cancellationToken);
    }

    private SearchPage Execute(SearchQuery query, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        using var connection = _factory.Open();

        var ftsAvailable = SupportsTrigram(connection);
        var tokens = query.Tokens;
        var extensions = query.NormalizedExtensions;

        var filters = new List<string>
        {
            "f.state = 'present'"
        };

        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (query.RootId is { } rootId)
        {
            filters.Add("f.root_id = $root");
            parameters["$root"] = SqliteValues.Text(rootId);
        }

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

        if (query.ModifiedFrom is { } modifiedFrom)
        {
            filters.Add("f.modified_utc >= $modified_from");
            parameters["$modified_from"] = SqliteValues.Text(modifiedFrom);
        }

        if (query.ModifiedTo is { } modifiedTo)
        {
            filters.Add("f.modified_utc <= $modified_to");
            parameters["$modified_to"] = SqliteValues.Text(modifiedTo);
        }

        var ftsTokens = tokens.Where(token => token.Length >= 3).ToArray();
        var shortTokens = tokens.Where(token => token.Length < 3).ToArray();
        var useFts = ftsAvailable && ftsTokens.Length > 0;

        if (useFts)
        {
            filters.Add("f.rowid IN (SELECT rowid FROM files_fts WHERE files_fts MATCH $match)");
            parameters["$match"] = BuildMatch(ftsTokens);
        }

        // Los términos cortos no se pueden resolver con trigram: se aplican
        // como LIKE sólo a las filas que ya filtró FTS, o a toda la tabla si
        // la consulta está compuesta únicamente por términos de 1 o 2 letras.
        foreach (var token in useFts ? shortTokens : tokens)
        {
            var name = $"$token{parameters.Count}";
            parameters[name] = $"%{SearchText.EscapeLike(token)}%";
            filters.Add($"(f.name_folded LIKE {name} ESCAPE '\\' OR f.relative_path_folded LIKE {name} ESCAPE '\\')");
        }

        // Las coincidencias en el nombre se muestran antes que las de la ruta.
        var nameConditions = new List<string>(tokens.Count);

        for (var index = 0; index < tokens.Count; index++)
        {
            var name = $"$name{index}";
            parameters[name] = $"%{SearchText.EscapeLike(tokens[index])}%";
            nameConditions.Add($"f.name_folded LIKE {name} ESCAPE '\\'");
        }

        var nameMatch = tokens.Count == 0 ? "1" : $"({string.Join(" AND ", nameConditions)})";

        var cursorConditionRanked = "1";
        var cursorConditionSimple = "1";

        if (query.Cursor is { } cursor)
        {
            if (query.Sort == SearchSort.ModifiedDesc)
            {
                cursorConditionRanked =
                    "(modified_utc < $cursor_modified OR (modified_utc = $cursor_modified AND id > $cursor_id))";
                cursorConditionSimple =
                    "(f.modified_utc < $cursor_modified OR (f.modified_utc = $cursor_modified AND f.id > $cursor_id))";
                parameters["$cursor_modified"] = SqliteValues.Text(cursor.ModifiedUtc);
            }
            else
            {
                cursorConditionRanked = """
                    (in_name > $cursor_in_name
                     OR (in_name = $cursor_in_name AND name_folded > $cursor_name)
                     OR (in_name = $cursor_in_name AND name_folded = $cursor_name AND id > $cursor_id))
                    """;
                cursorConditionSimple =
                    "(f.name_folded > $cursor_name OR (f.name_folded = $cursor_name AND f.id > $cursor_id))";
                parameters["$cursor_in_name"] = cursor.MatchedName ? 0 : 1;
                parameters["$cursor_name"] = cursor.NameFolded;
            }

            parameters["$cursor_id"] = SqliteValues.Text(cursor.Id);
        }

        var orderRanked = query.Sort == SearchSort.ModifiedDesc
            ? "modified_utc DESC, id"
            : "in_name, name_folded, id";

        var orderSimple = query.Sort == SearchSort.ModifiedDesc
            ? "f.modified_utc DESC, f.id"
            : "f.name_folded, f.id";

        string sql;

        if (tokens.Count == 0)
        {
            // Sin texto no hace falta calcular la prioridad nombre/ruta: el
            // recorrido por (name_folded, id) puede resolverse con el índice.
            var cursorFilter = cursorConditionSimple == "1"
                ? string.Empty
                : $"AND {cursorConditionSimple}";

            sql = $"""
                SELECT {EntryProjection}, 0 AS in_name
                  FROM files f
                  JOIN roots r ON r.id = f.root_id
                 WHERE {string.Join(" AND ", filters)}
                       {cursorFilter}
                 ORDER BY {orderSimple}
                 LIMIT $take;
                """;
        }
        else
        {
            sql = $"""
                WITH filtered AS (
                    SELECT {EntryProjection},
                           CASE WHEN {nameMatch} THEN 0 ELSE 1 END AS in_name,
                           f.name_folded
                      FROM files f
                      JOIN roots r ON r.id = f.root_id
                     WHERE {string.Join(" AND ", filters)}
                )
                SELECT id, root_id, root_path, root_available, relative_path, name, extension,
                       size_bytes, created_utc, modified_utc, observed_utc,
                       content_version, identity, state, in_name
                  FROM filtered
                 WHERE {cursorConditionRanked}
                 ORDER BY {orderRanked}
                 LIMIT $take;
                """;
        }

        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var parameter in parameters)
        {
            command.Add(parameter.Key, parameter.Value);
        }

        command.Add("$take", query.Limit + 1);

        var hits = new List<SearchHit>(query.Limit + 1);
        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            hits.Add(ReadHit(reader));
        }

        var hasMore = hits.Count > query.Limit;
        if (hasMore)
        {
            hits.RemoveAt(hits.Count - 1);
        }

        SearchCursor? nextCursor = null;

        if (hasMore && hits.Count > 0)
        {
            var last = hits[^1];
            nextCursor = new SearchCursor(
                last.MatchField == MatchField.Name,
                SearchText.Fold(last.Entry.Name),
                last.Entry.ModifiedUtc,
                last.Entry.Id);
        }

        return new SearchPage(hits, hasMore, nextCursor, stopwatch.Elapsed);
    }

    private static SearchHit ReadHit(SqliteDataReader reader)
    {
        var entry = new CatalogEntry
        {
            Id = SqliteValues.ParseGuid(reader.GetString(0)),
            RootId = SqliteValues.ParseGuid(reader.GetString(1)),
            RootPath = reader.GetString(2),
            RootAvailable = reader.GetInt64(3) != 0,
            RelativePath = reader.GetString(4),
            Name = reader.GetString(5),
            Extension = reader.GetString(6),
            SizeBytes = reader.GetInt64(7),
            CreatedUtc = SqliteValues.ParseDateTimeOffset(reader.GetString(8)),
            ModifiedUtc = SqliteValues.ParseDateTimeOffset(reader.GetString(9)),
            ObservedUtc = SqliteValues.ParseDateTimeOffset(reader.GetString(10)),
            ContentVersion = reader.GetInt64(11),
            Identity = reader.GetNullableString(12),
            State = reader.GetString(13) == SqliteValues.StatePresent ? EntryState.Present : EntryState.Missing
        };

        var matchField = reader.GetInt64(14) == 0 ? MatchField.Name : MatchField.Path;
        return new SearchHit(entry, matchField);
    }

    private static string BuildMatch(IReadOnlyList<string> tokens) =>
        string.Join(" AND ", tokens.Select(token => $"\"{token.Replace("\"", "\"\"", StringComparison.Ordinal)}\""));

    private bool SupportsTrigram(SqliteConnection connection)
    {
        var state = Volatile.Read(ref _ftsState);

        if (state != FtsUnknown)
        {
            return state == FtsAvailable;
        }

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
              FROM sqlite_master
             WHERE type = 'table'
               AND name = 'files_fts'
               AND EXISTS (SELECT 1 FROM app_meta WHERE key = 'fts5_trigram' AND value = '1');
            """;

        var available = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        Volatile.Write(ref _ftsState, available ? FtsAvailable : FtsUnavailable);
        return available;
    }
}
