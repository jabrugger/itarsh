using Itarsh.Core.Model;

namespace Itarsh.Desktop.Services;

public interface IConfirmationService
{
    bool Confirm(string title, string message);
}

public sealed class ConfirmationService : IConfirmationService
{
    public bool Confirm(string title, string message)
    {
        var owner = System.Windows.Application.Current?.MainWindow;

        var result = owner is null
            ? System.Windows.MessageBox.Show(
                message,
                title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No)
            : System.Windows.MessageBox.Show(
                owner,
                message,
                title,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question,
                System.Windows.MessageBoxResult.No);

        return result == System.Windows.MessageBoxResult.Yes;
    }
}

public interface IExclusionsDialog
{
    void Show(CatalogRoot root);
}
