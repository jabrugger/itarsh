using Itarsh.Core.Model;

namespace Itarsh.Core.Search;

public enum MatchField
{
    Name,
    Path,
    Content
}

public sealed record SearchHit(CatalogEntry Entry, MatchField MatchField)
{
    public ContentSnippet? Snippet { get; init; }
}
