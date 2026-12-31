using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace Itarsh.Desktop;

public partial class AcercaDeWindow : Window
{
    public AcercaDeWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Versión {ReadVersion()}";
    }

    private static string ReadVersion()
    {
        var assembly = typeof(AcercaDeWindow).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        // El SDK agrega "+<commit>" a la versión informativa: no se muestra.
        return informational?.Split('+')[0] ?? assembly.GetName().Version?.ToString(3) ?? "desconocida";
    }

    private void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;

        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception exception)
        {
            MessageBox.Show(
                this,
                $"No se pudo abrir el enlace.\n\n{exception.Message}",
                "Itarsh",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
