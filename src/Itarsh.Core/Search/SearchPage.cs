namespace Itarsh.Core.Search;

/// <summary>
/// Primera página de resultados. La interfaz no necesita un total exacto para mostrarla.
/// </summary>
public sealed record SearchPage(IReadOnlyList<SearchHit> Hits, bool HasMore, TimeSpan Elapsed)
{
    public static SearchPage Empty(TimeSpan elapsed) => new(Array.Empty<SearchHit>(), false, elapsed);
}
