namespace Itarsh.Core.Search;

/// <summary>
/// Primera página de resultados. La interfaz no necesita un total exacto para
/// mostrarla; el cursor permite pedir la siguiente.
/// </summary>
public sealed record SearchPage(
    IReadOnlyList<SearchHit> Hits,
    bool HasMore,
    SearchCursor? NextCursor,
    TimeSpan Elapsed)
{
    public static SearchPage Empty(TimeSpan elapsed) =>
        new(Array.Empty<SearchHit>(), false, null, elapsed);
}
