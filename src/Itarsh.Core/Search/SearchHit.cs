using Itarsh.Core.Model;

namespace Itarsh.Core.Search;

public enum MatchField
{
    Name,
    Path
}

public sealed record SearchHit(CatalogEntry Entry, MatchField MatchField);
