using Itarsh.Core.Text;

namespace Itarsh.Core.Scanning;

public static class ScanPlanner
{
    /// <summary>
    /// Compara el catálogo con lo observado. La ruta conserva el identificador.
    /// Para un archivo que cambió de ubicación se usa la identidad de archivo y
    /// volumen cuando identifica a un único registro y, si no está disponible,
    /// tamaño y fecha de modificación únicos. Las coincidencias ambiguas no se
    /// fusionan: se tratan como una baja y un alta.
    /// </summary>
    public static ScanPlan Plan(
        IReadOnlyList<ExistingFile> existing,
        IReadOnlyList<ScannedFile> found,
        bool complete)
    {
        var byPath = new Dictionary<string, ExistingFile>(StringComparer.Ordinal);
        foreach (var entry in existing)
        {
            byPath.TryAdd(SearchText.Fold(entry.RelativePath), entry);
        }

        // Los registros que siguen en su ruta no pueden ser renombrados.
        var pathMatched = new HashSet<Guid>();
        foreach (var file in found)
        {
            if (byPath.TryGetValue(SearchText.Fold(file.RelativePath), out var entry))
            {
                pathMatched.Add(entry.Id);
            }
        }

        var candidates = existing.Where(entry => !pathMatched.Contains(entry.Id)).ToArray();

        var uniqueIdentities = candidates
            .Where(entry => !string.IsNullOrEmpty(entry.Identity))
            .GroupBy(entry => entry.Identity!, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);

        var uniqueSignatures = candidates
            .GroupBy(entry => (entry.SizeBytes, entry.ModifiedUtc))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single());

        var claimed = new HashSet<Guid>();
        var changes = new List<ScanChange>();
        var unchanged = 0;

        foreach (var file in found)
        {
            var foldedPath = SearchText.Fold(file.RelativePath);

            if (byPath.TryGetValue(foldedPath, out var samePath) && claimed.Add(samePath.Id))
            {
                var changed = samePath.SizeBytes != file.SizeBytes || samePath.ModifiedUtc != file.ModifiedUtc;

                if (changed)
                {
                    changes.Add(new ScanChange(ScanChangeKind.Updated, samePath.Id, file, samePath.ContentVersion + 1));
                }
                else
                {
                    unchanged++;
                }

                continue;
            }

            if (!string.IsNullOrEmpty(file.Identity)
                && uniqueIdentities.TryGetValue(file.Identity, out var renamed)
                && claimed.Add(renamed.Id))
            {
                changes.Add(new ScanChange(ScanChangeKind.Renamed, renamed.Id, file, renamed.ContentVersion));
                continue;
            }

            if (uniqueSignatures.TryGetValue((file.SizeBytes, file.ModifiedUtc), out var moved)
                && claimed.Add(moved.Id))
            {
                changes.Add(new ScanChange(ScanChangeKind.Renamed, moved.Id, file, moved.ContentVersion));
                continue;
            }

            var id = Guid.NewGuid();
            claimed.Add(id);
            changes.Add(new ScanChange(ScanChangeKind.Added, id, file, 0));
        }

        // Una ausencia sólo se confirma con un recorrido completo y sin errores.
        var missing = complete
            ? existing.Where(entry => !claimed.Contains(entry.Id)).Select(entry => entry.Id).ToArray()
            : Array.Empty<Guid>();

        return new ScanPlan
        {
            Changes = changes,
            Missing = missing,
            Unchanged = unchanged,
            Found = found.Count,
            Complete = complete
        };
    }
}
