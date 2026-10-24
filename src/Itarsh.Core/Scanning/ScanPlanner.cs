using Itarsh.Core.Model;
using Itarsh.Core.Text;

namespace Itarsh.Core.Scanning;

public static class ScanPlanner
{
    /// <summary>
    /// Compara el catálogo con lo observado. La ruta (sin distinguir mayúsculas
    /// pero conservando acentos) conserva el identificador. Un archivo que cambió
    /// de ubicación sólo conserva su identificador cuando la identidad de archivo
    /// y volumen lo confirma de forma única. Tamaño y fecha no son evidencia
    /// suficiente y nunca se usan para fusionar registros.
    /// </summary>
    public static ScanPlan Plan(
        IReadOnlyList<ExistingFile> existing,
        IReadOnlyList<ScannedFile> found,
        bool complete)
    {
        var byPath = new Dictionary<string, ExistingFile>(StringComparer.Ordinal);
        foreach (var entry in existing)
        {
            byPath.TryAdd(SearchText.PathKey(entry.RelativePath), entry);
        }

        // Los registros que siguen en su ruta no pueden ser renombrados.
        var pathMatched = new HashSet<Guid>();
        foreach (var file in found)
        {
            if (byPath.TryGetValue(SearchText.PathKey(file.RelativePath), out var entry))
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

        var claimed = new HashSet<Guid>(pathMatched);
        var processed = new HashSet<Guid>();
        var changes = new List<ScanChange>();
        var identityUpdates = new List<FileIdentityUpdate>();
        var unchanged = 0;

        foreach (var file in found)
        {
            var pathKey = SearchText.PathKey(file.RelativePath);

            if (byPath.TryGetValue(pathKey, out var samePath) && processed.Add(samePath.Id))
            {
                var contentChanged = samePath.SizeBytes != file.SizeBytes
                    || samePath.ModifiedUtc != file.ModifiedUtc;
                var pathChanged = !string.Equals(samePath.RelativePath, file.RelativePath, StringComparison.Ordinal);

                if (contentChanged)
                {
                    changes.Add(new ScanChange(ScanChangeKind.Updated, samePath.Id, file, samePath.ContentVersion + 1));
                }
                else if (pathChanged)
                {
                    changes.Add(new ScanChange(ScanChangeKind.Renamed, samePath.Id, file, samePath.ContentVersion));
                }
                else if (samePath.State == EntryState.Missing)
                {
                    changes.Add(new ScanChange(ScanChangeKind.Restored, samePath.Id, file, samePath.ContentVersion));
                }
                else
                {
                    unchanged++;

                    if (!string.IsNullOrEmpty(file.Identity)
                        && !string.Equals(file.Identity, samePath.Identity, StringComparison.Ordinal))
                    {
                        identityUpdates.Add(new FileIdentityUpdate(samePath.Id, file.Identity));
                    }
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
            IdentityUpdates = identityUpdates,
            Unchanged = unchanged,
            Found = found.Count,
            Complete = complete
        };
    }
}
