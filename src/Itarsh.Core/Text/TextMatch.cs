namespace Itarsh.Core.Text;

/// <summary>Rango de texto que coincide con un término de búsqueda.</summary>
public readonly record struct TextMatch(int Start, int Length);
