using Itarsh.Core.Text;

namespace Itarsh.Core.Search;

/// <summary>Orden estable: ranking BM25 y luego nombre e ID.</summary>
public sealed record ContentSearchCursor(
    double Rank,
    string NameFolded,
    Guid Id);

public sealed record ContentSnippet(
    string Text,
    IReadOnlyList<TextMatch> Highlights);

public sealed record ContentSearchQuery
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    public string Text { get; init; } = string.Empty;

    public Guid? RootId { get; init; }

    public IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();

    public DateTimeOffset? ModifiedFrom { get; init; }

    public DateTimeOffset? ModifiedTo { get; init; }

    public int Limit { get; init; } = DefaultLimit;

    public ContentSearchCursor? Cursor { get; init; }

    public IReadOnlyList<string> NormalizedExtensions =>
        Extensions
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.Trim().TrimStart('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public ContentSearchQuery Clamp()
    {
        var limit = Math.Clamp(Limit, 1, MaxLimit);
        return limit == Limit ? this : this with { Limit = limit };
    }
}

public sealed record ContentSearchResult(
    IReadOnlyList<SearchHit> Hits,
    bool HasMore,
    ContentSearchCursor? NextCursor,
    int Pending,
    int Indexed,
    TimeSpan Elapsed)
{
    public static ContentSearchResult Empty(TimeSpan elapsed, int pending = 0, int indexed = 0) =>
        new(Array.Empty<SearchHit>(), false, null, pending, indexed, elapsed);
}

public interface IContentSearchService
{
    Task<ContentSearchResult> SearchAsync(
        ContentSearchQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Genera fragmentos sólo para la página solicitada.</summary>
    Task<IReadOnlyDictionary<Guid, ContentSnippet>> LoadSnippetsAsync(
        IReadOnlyList<SearchHit> hits,
        ContentSearchQuery query,
        CancellationToken cancellationToken = default);
}

public sealed record ContentIndexStatus(
    int Pending,
    int Processing,
    int Completed,
    int NoText,
    int LimitedOrFailed)
{
    public int Outstanding => Pending + Processing;

    public string? Error { get; init; }

    public static ContentIndexStatus Empty { get; } = new(0, 0, 0, 0, 0);
}

public interface IContentIndexStatus
{
    Task<ContentIndexStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}
