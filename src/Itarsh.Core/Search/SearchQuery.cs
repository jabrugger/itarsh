using Itarsh.Core.Text;

namespace Itarsh.Core.Search;

/// <summary>
/// Consulta al catálogo local. Los filtros son opcionales y se combinan con AND.
/// </summary>
public sealed record SearchQuery
{
    public const int DefaultLimit = 200;
    public const int MaxLimit = 1000;

    public string Text { get; init; } = string.Empty;

    public Guid? RootId { get; init; }

    /// <summary>Extensiones sin punto. Vacío significa cualquier tipo.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();

    public DateTimeOffset? ModifiedFrom { get; init; }

    public DateTimeOffset? ModifiedTo { get; init; }

    public int Limit { get; init; } = DefaultLimit;

    public int Offset { get; init; }

    public SearchSort Sort { get; init; } = SearchSort.Name;

    public IReadOnlyList<string> Tokens => SearchText.Tokenize(Text);

    public IReadOnlyList<string> NormalizedExtensions =>
        Extensions
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.Trim().TrimStart('.').ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public SearchQuery Clamp()
    {
        var limit = Math.Clamp(Limit, 1, MaxLimit);
        var offset = Math.Max(0, Offset);

        return limit == Limit && offset == Offset
            ? this
            : this with { Limit = limit, Offset = offset };
    }
}
