using System.Windows;
using Itarsh.Core.Abstractions;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;
using Itarsh.Desktop.ViewModels;
using Itarsh.Infrastructure.FileSystem;
using Itarsh.Infrastructure.Sqlite;

namespace Itarsh.Desktop;

public partial class App : Application
{
    private SqliteConnectionFactory? _factory;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            var configuredPath = Environment.GetEnvironmentVariable("ITARSH_CATALOG_PATH");
            var options = string.IsNullOrWhiteSpace(configuredPath)
                ? SqliteCatalogOptions.Default
                : SqliteCatalogOptions.ForFile(configuredPath);

            _factory = new SqliteConnectionFactory(options);

            var store = new SqliteCatalogStore(_factory);
            await store.EnsureCreatedAsync();

            var catalog = new CatalogService(
                store,
                new FileSystemEnumerator(),
                new SqliteSearchService(_factory),
                new WindowsFileIdentityReader(),
                SystemClock.Instance);

            var viewModel = new MainViewModel(catalog, new FolderPickerService());
            var window = new MainWindow { DataContext = viewModel };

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
        _factory?.Dispose();
        base.OnExit(e);
    }
}
