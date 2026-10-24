using System.IO;
using Microsoft.Win32;

namespace Itarsh.Desktop.Services;

public interface IFolderPicker
{
    string? PickFolder(string? initialPath);
}

public sealed class FolderPickerService : IFolderPicker
{
    public string? PickFolder(string? initialPath)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Elegir carpeta para catalogar",
            Multiselect = false
        };

        if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
        {
            dialog.InitialDirectory = initialPath;
        }

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }
}
