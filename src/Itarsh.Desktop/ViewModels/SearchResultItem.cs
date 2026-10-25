using System.Globalization;
using System.IO;
using Itarsh.Core.Model;
using Itarsh.Core.Search;
using Itarsh.Core.Text;

namespace Itarsh.Desktop.ViewModels;

public sealed class SearchResultItem
{
    public SearchResultItem(SearchHit hit, IReadOnlyList<string> highlightTokens)
    {
        Entry = hit.Entry;
        MatchField = hit.MatchField;
        NameHighlights = SearchText.FindMatches(hit.Entry.Name, highlightTokens);
    }

    public CatalogEntry Entry { get; }

    public MatchField MatchField { get; }

    public IReadOnlyList<TextMatch> NameHighlights { get; }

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

    public string MatchText => MatchField == MatchField.Name ? "nombre" : "ruta";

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
