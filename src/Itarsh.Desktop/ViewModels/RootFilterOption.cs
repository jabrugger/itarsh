namespace Itarsh.Desktop.ViewModels;

/// <summary>
/// Entrada del filtro de carpetas. RootId nulo representa "Todas las carpetas".
/// </summary>
public sealed record RootFilterOption(string Name, string? Path, Guid? RootId)
{
    public static RootFilterOption All { get; } = new("Todas las carpetas", null, null);

    public static RootFilterOption From(Itarsh.Core.Model.CatalogRoot root) =>
        new(root.DisplayName, root.Path, root.Id);
}
