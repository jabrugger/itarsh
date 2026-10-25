using System.Windows;
using Itarsh.Desktop.ViewModels;

namespace Itarsh.Desktop;

public partial class ExclusionsWindow : Window
{
    public ExclusionsWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExclusionsViewModel viewModel)
        {
            await viewModel.InitializeAsync();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
