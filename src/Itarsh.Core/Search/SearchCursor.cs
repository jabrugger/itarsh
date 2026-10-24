namespace Itarsh.Core.Search;

/// <summary>
/// Posición del último resultado entregado. Permite continuar una búsqueda sin
/// usar OFFSET y sin repetir ni saltear filas si el catálogo cambia.
/// </summary>
public sealed record SearchCursor(
    bool MatchedName,
    string NameFolded,
    DateTimeOffset ModifiedUtc,
    Guid Id);
