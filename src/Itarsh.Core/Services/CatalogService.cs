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
    private readonly IContentSearchService? _contentSearch;
    private readonly IClock _clock;

    public CatalogService(
        ICatalogStore store,
        IFileEnumerator enumerator,
        ISearchService search,
        IClock clock,
        IContentSearchService? contentSearch = null)
    {
        _store = store;
        _enumerator = enumerator;
        _search = search;
        _contentSearch = contentSearch;
        _clock = clock;
    }

    public Task<IReadOnlyList<CatalogRoot>> GetRootsAsync(CancellationToken cancellationToken = default) =>
        _store.GetRootsAsync(cancellationToken);

    public Task RemoveRootAsync(Guid rootId, CancellationToken cancellationToken = default) =>
        _store.RemoveRootAsync(rootId, cancellationToken);

    public Task<IReadOnlyList<string>> GetExclusionsAsync(Guid rootId, CancellationToken cancellationToken = default) =>
        _store.GetExclusionsAsync(rootId, cancellationToken);

    public Task AddExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.NormalizeRelativeDirectory(relativePath);
        return _store.AddExclusionAsync(rootId, normalized, cancellationToken);
    }

    public Task RemoveExclusionAsync(Guid rootId, string relativePath, CancellationToken cancellationToken = default)
    {
        var normalized = RootPath.NormalizeRelativeDirectory(relativePath);
        return _store.RemoveExclusionAsync(rootId, normalized, cancellationToken);
    }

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

    public Task<ContentSearchResult> SearchContentAsync(
        ContentSearchQuery query,
        CancellationToken cancellationToken = default) =>
        _contentSearch is null
            ? Task.FromResult(ContentSearchResult.Empty(TimeSpan.Zero))
            : _contentSearch.SearchAsync(query.Clamp(), cancellationToken);

    public Task<IReadOnlyDictionary<Guid, ContentSnippet>> LoadContentSnippetsAsync(
        IReadOnlyList<SearchHit> hits,
        ContentSearchQuery query,
        CancellationToken cancellationToken = default) =>
        _contentSearch is null
            ? Task.FromResult<IReadOnlyDictionary<Guid, ContentSnippet>>(
                new Dictionary<Guid, ContentSnippet>())
            : _contentSearch.LoadSnippetsAsync(hits, query.Clamp(), cancellationToken);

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
        var exclusions = await _store.GetExclusionsAsync(rootId, cancellationToken).ConfigureAwait(false);
        var options = FileEnumerationOptions.Default with
        {
            ExcludedRelativePathKeys = exclusions
                .Select(SearchText.PathKey)
                .ToHashSet(StringComparer.Ordinal)
        };

        return await Task.Run(
            () => ScanCoreAsync(root, snapshot, options, progress, started, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Recorre y confirma en lotes para que los archivos ya vistos sean
    /// buscables y para no perder el trabajo si se cancela. La identidad se
    /// obtiene durante la misma enumeración.
    /// </summary>
    private async Task<ScanReport> ScanCoreAsync(
        CatalogRoot root,
        IReadOnlyList<ExistingFile> snapshot,
        FileEnumerationOptions options,
        IProgress<int>? progress,
        Stopwatch started,
        CancellationToken cancellationToken)
    {
        var planner = new ScanPlanner(
            snapshot,
            relativePath => File.Exists(RootPath.Combine(root.Path, relativePath)));
        var knownIdentities = KnownIdentityPaths(snapshot);
        var errors = new List<ScanError>();
        var observedUtc = _clock.UtcNow;

        var found = 0;
        var added = 0;
        var updated = 0;
        var renamed = 0;
        var restored = 0;
        var unchanged = 0;
        var completed = false;

        await foreach (var batch in _enumerator
            .EnumerateAsync(root.Path, options, knownIdentities, progress, cancellationToken)
            .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            found += batch.Files.Count;
            errors.AddRange(batch.Errors);

            if (batch.Files.Count > 0)
            {
                var planned = planner.PlanBatch(batch.Files);

                await _store
                    .ApplyScanBatchAsync(root.Id, planned, observedUtc, cancellationToken)
                    .ConfigureAwait(false);

                added += planned.Added;
                updated += planned.Updated;
                renamed += planned.Renamed;
                restored += planned.Restored;
                unchanged += planned.Unchanged;
            }

            if (batch.Completed)
            {
                completed = true;
            }
        }

        var missing = planner.Complete(completed);

        await _store
            .CompleteScanAsync(root.Id, missing, completed, observedUtc, cancellationToken)
            .ConfigureAwait(false);

        return new ScanReport(
            root.Id,
            root.Path,
            found,
            added,
            updated,
            renamed,
            restored,
            missing.Count,
            unchanged,
            errors,
            completed,
            started.Elapsed);
    }

    private static HashSet<string> KnownIdentityPaths(IReadOnlyList<ExistingFile> snapshot) =>
        snapshot
            .Where(entry => entry.State == EntryState.Present && !string.IsNullOrEmpty(entry.Identity))
            .Select(entry => SearchText.PathKey(entry.RelativePath))
            .ToHashSet(StringComparer.Ordinal);
}
