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

        var useFts = ftsAvailable && tokens.Count > 0 && tokens.All(token => token.Length >= 3);

        if (useFts)
        {
            filters.Add("f.rowid IN (SELECT rowid FROM files_fts WHERE files_fts MATCH $match)");
            parameters["$match"] = BuildMatch(tokens);
        }
        else
        {
            for (var index = 0; index < tokens.Count; index++)
            {
                var name = $"$token{index}";
                parameters[name] = $"%{SearchText.EscapeLike(tokens[index])}%";
                filters.Add($"(f.name_folded LIKE {name} ESCAPE '\\' OR f.relative_path_folded LIKE {name} ESCAPE '\\')");
            }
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

        var order = query.Sort == SearchSort.ModifiedDesc
            ? "f.modified_utc DESC, f.id"
            : $"CASE WHEN {nameMatch} THEN 0 ELSE 1 END, f.name_folded, f.id";

        var sql = $"""
            SELECT f.id, f.root_id, r.path, r.is_available, f.relative_path, f.name, f.extension,
                   f.size_bytes, f.created_utc, f.modified_utc, f.observed_utc,
                   f.content_version, f.identity, f.state,
                   CASE WHEN {nameMatch} THEN 1 ELSE 0 END AS in_name
              FROM files f
              JOIN roots r ON r.id = f.root_id
             WHERE {string.Join(" AND ", filters)}
             ORDER BY {order}
             LIMIT $take OFFSET $offset;
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var parameter in parameters)
        {
            command.Add(parameter.Key, parameter.Value);
        }

        command.Add("$take", query.Limit + 1);
        command.Add("$offset", query.Offset);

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

        return new SearchPage(hits, hasMore, stopwatch.Elapsed);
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

        var matchField = reader.GetInt64(14) == 1 ? MatchField.Name : MatchField.Path;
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
