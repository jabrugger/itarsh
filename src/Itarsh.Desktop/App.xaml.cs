using System.IO;
using System.Windows;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;
using Itarsh.Desktop.ViewModels;
using Itarsh.Infrastructure.Content;
using Itarsh.Infrastructure.FileSystem;
using Itarsh.Infrastructure.Sqlite;
using Itarsh.Worker;

namespace Itarsh.Desktop;

public partial class App : Application
{
    private SqliteConnectionFactory? _factory;
    private ThemeService? _themes;
    private ContentWorker? _worker;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            var configuredPath = Environment.GetEnvironmentVariable("ITARSH_CATALOG_PATH");
            var options = string.IsNullOrWhiteSpace(configuredPath)
                ? SqliteCatalogOptions.Default
                : SqliteCatalogOptions.ForFile(configuredPath);

            // Las preferencias viven junto al catálogo, así una base de prueba
            // aislada tampoco toca las preferencias personales.
            var settingsPath = Path.Combine(Path.GetDirectoryName(options.DatabasePath)!, "preferencias.json");
            _themes = new ThemeService(this, settingsPath);
            _themes.Apply();

            _factory = new SqliteConnectionFactory(options);

            var store = new SqliteCatalogStore(_factory);
            await store.EnsureCreatedAsync();

            var catalog = new CatalogService(
                store,
                new FileSystemEnumerator(new WindowsFileIdentityReader()),
                new SqliteSearchService(_factory),
                SystemClock.Instance,
                new SqliteContentSearchService(_factory));

            var queue = new SqliteContentQueueStore(_factory);
            _worker = new ContentWorker(queue, new ContentExtractor(), new ContentWorkerOptions());
            await _worker.StartAsync();

            var folderPicker = new FolderPickerService();
            var viewModel = new MainViewModel(
                catalog,
                folderPicker,
                new ConfirmationService(),
                new ExclusionsDialogService(catalog, folderPicker),
                _worker);
            var window = new MainWindow(_themes) { DataContext = viewModel };

            MainWindow = window;
            window.Show();

            await viewModel.InitializeAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"No se pudo iniciar Itarsh.\n\n{exception.Message}",
                "Itarsh",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _worker?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
        }

        _themes?.Dispose();
        _factory?.Dispose();
        base.OnExit(e);
    }
}
