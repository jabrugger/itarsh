using System.Windows;
using Itarsh.Core.Model;
using Itarsh.Core.Services;
using Itarsh.Desktop.ViewModels;

namespace Itarsh.Desktop.Services;

public sealed class ExclusionsDialogService : IExclusionsDialog
{
    private readonly CatalogService _catalog;
    private readonly IFolderPicker _folderPicker;

    public ExclusionsDialogService(CatalogService catalog, IFolderPicker folderPicker)
    {
        _catalog = catalog;
        _folderPicker = folderPicker;
    }

    public void Show(CatalogRoot root)
    {
        var viewModel = new ExclusionsViewModel(_catalog, _folderPicker, root);
        var window = new ExclusionsWindow
        {
            DataContext = viewModel,
            Owner = Application.Current?.MainWindow
        };

        window.ShowDialog();
    }
}
