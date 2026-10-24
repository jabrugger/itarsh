using Itarsh.Core.Model;
using Itarsh.Core.Text;

namespace Itarsh.Core.Scanning;

/// <summary>
/// Compara el catálogo con lo observado, por lotes y sin perder estado entre
/// lotes. La ruta (sin distinguir mayúsculas pero conservando acentos) conserva
/// el identificador. Un archivo que cambió de ubicación sólo conserva su
/// identificador cuando la identidad de archivo y volumen lo confirma de forma
/// única. Tamaño y fecha no son evidencia suficiente y nunca se usan para
/// fusionar registros.
/// </summary>
public sealed class ScanPlanner
{
    private readonly IReadOnlyList<ExistingFile> _existing;
    private readonly Dictionary<string, ExistingFile> _byPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ExistingFile> _uniqueIdentities;
    private readonly HashSet<Guid> _processed = new();
    private readonly Func<string, bool> _oldPathExists;

    public ScanPlanner(IReadOnlyList<ExistingFile> existing, Func<string, bool> oldPathExists)
    {
        _existing = existing;
        _oldPathExists = oldPathExists;

        foreach (var entry in existing)
        {
            _byPath.TryAdd(SearchText.PathKey(entry.RelativePath), entry);
        }

        _uniqueIdentities = existing
            .Where(entry => !string.IsNullOrEmpty(entry.Identity))
            .GroupBy(entry => entry.Identity!, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
    }

    public ScanBatch PlanBatch(IReadOnlyList<ScannedFile> found)
    {
        var changes = new List<ScanChange>();
        var identityUpdates = new List<FileIdentityUpdate>();
        var unchanged = 0;

        foreach (var file in found)
        {
            var pathKey = SearchText.PathKey(file.RelativePath);

            if (_byPath.TryGetValue(pathKey, out var samePath) && _processed.Add(samePath.Id))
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
                && _uniqueIdentities.TryGetValue(file.Identity, out var renamed)
                && !_oldPathExists(renamed.RelativePath)
                && _processed.Add(renamed.Id))
            {
                changes.Add(new ScanChange(ScanChangeKind.Renamed, renamed.Id, file, renamed.ContentVersion));
                continue;
            }

            var id = Guid.NewGuid();
            _processed.Add(id);
            changes.Add(new ScanChange(ScanChangeKind.Added, id, file, 0));
        }

        return new ScanBatch(changes, identityUpdates, unchanged);
    }

    /// <summary>
    /// Ausencias confirmadas. Sólo se informan si el recorrido fue completo; de
    /// lo contrario, los archivos no vistos permanecen sin cambios.
    /// </summary>
    public IReadOnlyList<Guid> Complete(bool complete) =>
        complete
            ? _existing.Where(entry => !_processed.Contains(entry.Id)).Select(entry => entry.Id).ToArray()
            : Array.Empty<Guid>();

    /// <summary>Plan completo en memoria, usado por pruebas y por escaneos pequeños.</summary>
    public static ScanPlan Plan(
        IReadOnlyList<ExistingFile> existing,
        IReadOnlyList<ScannedFile> found,
        bool complete,
        Func<string, bool>? oldPathExists = null)
    {
        var planner = new ScanPlanner(existing, oldPathExists ?? (_ => false));
        var batch = planner.PlanBatch(found);

        return new ScanPlan
        {
            Changes = batch.Changes,
            Missing = planner.Complete(complete),
            IdentityUpdates = batch.IdentityUpdates,
            Unchanged = batch.Unchanged,
            Found = found.Count,
            Complete = complete
        };
    }
}
