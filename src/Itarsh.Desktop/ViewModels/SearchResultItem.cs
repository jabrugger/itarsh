using System.Globalization;
using System.IO;
using Itarsh.Core.Model;
using Itarsh.Core.Search;
using Itarsh.Core.Text;

namespace Itarsh.Desktop.ViewModels;

public sealed class SearchResultItem : ObservableObject
{
    private string _snippetText = string.Empty;
    private IReadOnlyList<TextMatch> _snippetHighlights = Array.Empty<TextMatch>();

    public SearchResultItem(SearchHit hit, IReadOnlyList<string> highlightTokens)
    {
        Entry = hit.Entry;
        MatchField = hit.MatchField;
        NameHighlights = hit.MatchField == MatchField.Content
            ? Array.Empty<TextMatch>()
            : SearchText.FindMatches(hit.Entry.Name, highlightTokens);

        if (hit.Snippet is { } snippet)
        {
            SetSnippet(snippet);
        }
    }

    public CatalogEntry Entry { get; }

    public MatchField MatchField { get; }

    public bool IsContentMatch => MatchField == MatchField.Content;

    public IReadOnlyList<TextMatch> NameHighlights { get; }

    public string SnippetText => _snippetText;

    public IReadOnlyList<TextMatch> SnippetHighlights => _snippetHighlights;

    public bool HasSnippet => !string.IsNullOrEmpty(_snippetText);

    public void SetSnippet(ContentSnippet snippet)
    {
        // La celda tiene una sola línea. Se cambia carácter por carácter para no mover los resaltados.
        _snippetText = snippet.Text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        _snippetHighlights = snippet.Highlights;
        OnPropertyChanged(nameof(SnippetText));
        OnPropertyChanged(nameof(SnippetHighlights));
        OnPropertyChanged(nameof(HasSnippet));
    }

    public string Name => Entry.Name;

    public string Folder
    {
        get
        {
            var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(Entry.RootPath));
            rootName = string.IsNullOrEmpty(rootName) ? Entry.RootPath : rootName;

            return string.IsNullOrEmpty(Entry.Folder)
                ? rootName
                : Path.Combine(rootName, Entry.Folder);
        }
    }

    public string FullPath => Entry.FullPath;

    public string Kind => string.IsNullOrEmpty(Entry.Extension)
        ? "Archivo"
        : Entry.Extension.ToUpperInvariant();

    public string KindFamily => FileKinds.FamilyOf(Entry.Extension);

    public string SizeText => FormatSize(Entry.SizeBytes);

    public string ModifiedText => Entry.ModifiedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.CurrentCulture);

    public bool IsAvailable => Entry.RootAvailable;

    public string StateText => Entry.RootAvailable ? "Disponible" : "Raíz no disponible";

    public string MatchText => MatchField switch
    {
        MatchField.Name => "nombre",
        MatchField.Path => "ruta",
        _ => "contenido"
    };

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;

        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes:N0} B"
            : $"{value.ToString("N1", CultureInfo.CurrentCulture)} {units[unit]}";
    }
}
