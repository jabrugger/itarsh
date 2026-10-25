using System.Collections.ObjectModel;
using System.IO;
using Itarsh.Core.Model;
using Itarsh.Core.Services;
using Itarsh.Desktop.Services;

namespace Itarsh.Desktop.ViewModels;

public sealed class ExclusionsViewModel : ObservableObject, IDisposable
{
    private readonly CatalogService _catalog;
    private readonly IFolderPicker _folderPicker;
    private readonly CancellationTokenSource _lifetime = new();

    private string _newExclusion = string.Empty;
    private string? _selectedExclusion;
    private string _statusMessage = "Las exclusiones se aplican en el próximo escaneo.";
    private bool _isBusy;
    private bool _disposed;

    public ExclusionsViewModel(CatalogService catalog, IFolderPicker folderPicker, CatalogRoot root)
    {
        _catalog = catalog;
        _folderPicker = folderPicker;
        Root = root;

        AddCommand = new AsyncRelayCommand(AddExclusionAsync, () => !IsBusy);
        RemoveCommand = new AsyncRelayCommand(RemoveSelectedExclusionAsync, () => !IsBusy && SelectedExclusion is not null);
        PickFolderCommand = new RelayCommand(PickFolder, () => !IsBusy);
    }

    public CatalogRoot Root { get; }

    public string RootPath => Root.Path;

    public ObservableCollection<string> Exclusions { get; } = [];

    public AsyncRelayCommand AddCommand { get; }

    public AsyncRelayCommand RemoveCommand { get; }

    public RelayCommand PickFolderCommand { get; }

    public string NewExclusion
    {
        get => _newExclusion;
        set => SetProperty(ref _newExclusion, value);
    }

    public string? SelectedExclusion
    {
        get => _selectedExclusion;
        set
        {
            if (SetProperty(ref _selectedExclusion, value))
            {
                RemoveCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                AddCommand.RaiseCanExecuteChanged();
                RemoveCommand.RaiseCanExecuteChanged();
                PickFolderCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public async Task InitializeAsync()
    {
        IsBusy = true;

        try
        {
            await ReloadAsync();
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudieron cargar las exclusiones: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task AddExclusionAsync()
    {
        if (string.IsNullOrWhiteSpace(NewExclusion))
        {
            StatusMessage = "Escribí una subcarpeta relativa a la raíz o elegila con el botón.";
            return;
        }

        IsBusy = true;

        try
        {
            await _catalog.AddExclusionAsync(Root.Id, NewExclusion, _lifetime.Token);
            NewExclusion = string.Empty;
            await ReloadAsync();
            StatusMessage = "Exclusión agregada. Se aplicará en el próximo escaneo.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo agregar la exclusión: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RemoveSelectedExclusionAsync()
    {
        if (SelectedExclusion is not { } exclusion)
        {
            return;
        }

        IsBusy = true;

        try
        {
            await _catalog.RemoveExclusionAsync(Root.Id, exclusion, _lifetime.Token);
            SelectedExclusion = null;
            await ReloadAsync();
            StatusMessage = "Exclusión quitada. Se aplicará en el próximo escaneo.";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            StatusMessage = $"No se pudo quitar la exclusión: {exception.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void PickFolder()
    {
        var picked = _folderPicker.PickFolder(Root.Path);

        if (string.IsNullOrWhiteSpace(picked))
        {
            return;
        }

        var relative = Path.GetRelativePath(Root.Path, picked);

        if (relative == "."
            || Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith("..\\", StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            StatusMessage = "La exclusión debe ser una subcarpeta dentro de la raíz.";
            return;
        }

        NewExclusion = relative;
        StatusMessage = "Revisá la ruta y presioná Agregar.";
    }

    private async Task ReloadAsync()
    {
        var exclusions = await _catalog.GetExclusionsAsync(Root.Id, _lifetime.Token);

        Exclusions.Clear();
        foreach (var exclusion in exclusions)
        {
            Exclusions.Add(exclusion);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
