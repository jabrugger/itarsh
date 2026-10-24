using System.Diagnostics;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Model;
using Itarsh.Core.Scanning;
using Itarsh.Core.Search;
using Itarsh.Core.Text;

namespace Itarsh.Core.Services;

/// <summary>
/// Fachada de casos de uso que consume la interfaz. No conoce SQLite ni WPF.
/// </summary>
public sealed class CatalogService
{
    private readonly ICatalogStore _store;
    private readonly IFileEnumerator _enumerator;
    private readonly ISearchService _search;
    private readonly IFileIdentityReader _identityReader;
    private readonly IClock _clock;

    public CatalogService(
        ICatalogStore store,
        IFileEnumerator enumerator,
        ISearchService search,
        IFileIdentityReader identityReader,
        IClock clock)
    {
        _store = store;
        _enumerator = enumerator;
        _search = search;
        _identityReader = identityReader;
        _clock = clock;
    }

    public Task<IReadOnlyList<CatalogRoot>> GetRootsAsync(CancellationToken cancellationToken = default) =>
        _store.GetRootsAsync(cancellationToken);

    public async Task<CatalogRoot> AddRootAsync(string path, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.Normalize(path);

        if (!Directory.Exists(normalized))
        {
            throw new DirectoryNotFoundException($"La carpeta no existe o no es accesible: {normalized}");
        }

        return await _store.AddRootAsync(normalized, cancellationToken).ConfigureAwait(false);
    }

    public Task<SearchPage> SearchAsync(SearchQuery query, CancellationToken cancellationToken = default) =>
        _search.SearchAsync(query.Clamp(), cancellationToken);

    public async Task<ScanReport> ScanAsync(
        Guid rootId,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        var root = await _store.GetRootAsync(rootId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"La raíz {rootId} no existe en el catálogo.");

        if (!Directory.Exists(root.Path))
        {
            await _store.SetRootAvailabilityAsync(rootId, false, cancellationToken).ConfigureAwait(false);
            throw new DirectoryNotFoundException($"La raíz no está disponible: {root.Path}");
        }

        await _store.SetRootAvailabilityAsync(rootId, true, cancellationToken).ConfigureAwait(false);

        var snapshot = await _store.LoadScanSnapshotAsync(rootId, cancellationToken).ConfigureAwait(false);
        var enumeration = await _enumerator
            .EnumerateAsync(root.Path, FileEnumerationOptions.Default, progress, cancellationToken)
            .ConfigureAwait(false);

        var files = await CaptureIdentitiesAsync(root.Path, snapshot, enumeration.Files, cancellationToken)
            .ConfigureAwait(false);

        var plan = ScanPlanner.Plan(snapshot, files, enumeration.Completed);
        var observedUtc = _clock.UtcNow;

        await _store.ApplyScanAsync(rootId, plan, observedUtc, cancellationToken).ConfigureAwait(false);

        return new ScanReport(
            rootId,
            root.Path,
            plan.Found,
            plan.Added,
            plan.Updated,
            plan.Renamed,
            plan.Restored,
            plan.Missing.Count,
            plan.Unchanged,
            enumeration.Errors,
            plan.Complete,
            started.Elapsed);
    }

    /// <summary>
    /// Lee la identidad nativa sólo de archivos nuevos o de registros que todavía
    /// no la tienen. No se calcula sobre hashes ni sobre toda la biblioteca en
    /// cada escaneo.
    /// </summary>
    private async Task<IReadOnlyList<ScannedFile>> CaptureIdentitiesAsync(
        string rootPath,
        IReadOnlyList<ExistingFile> snapshot,
        IReadOnlyList<ScannedFile> files,
        CancellationToken cancellationToken)
    {
        var byPath = new Dictionary<string, ExistingFile>(StringComparer.Ordinal);
        foreach (var entry in snapshot)
        {
            byPath.TryAdd(SearchText.PathKey(entry.RelativePath), entry);
        }

        var pending = new List<string>();

        foreach (var file in files)
        {
            if (!byPath.TryGetValue(SearchText.PathKey(file.RelativePath), out var existing)
                || string.IsNullOrEmpty(existing.Identity)
                || existing.State == EntryState.Missing)
            {
                pending.Add(file.RelativePath);
            }
        }

        if (pending.Count == 0)
        {
            return files;
        }

        IReadOnlyDictionary<string, string> identities;

        try
        {
            identities = await _identityReader
                .ReadIdentitiesAsync(rootPath, pending, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // La identidad es una ayuda opcional: sin ella el escaneo sigue.
            return files;
        }

        if (identities.Count == 0)
        {
            return files;
        }

        return files
            .Select(file => identities.TryGetValue(file.RelativePath, out var identity)
                ? file with { Identity = identity }
                : file)
            .ToArray();
    }
}
