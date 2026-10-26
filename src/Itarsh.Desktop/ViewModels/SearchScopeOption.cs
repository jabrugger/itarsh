using Itarsh.Core.Search;

namespace Itarsh.Desktop.ViewModels;

public sealed record SearchScopeOption(string Name, SearchScope Scope)
{
    public static IReadOnlyList<SearchScopeOption> Default { get; } =
    [
        new("Nombres y rutas", SearchScope.NamePath),
        new("Contenido", SearchScope.Content)
    ];
}
