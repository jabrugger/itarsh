using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Itarsh.Desktop;

public partial class MainWindow : Window
{
    // DWMWA_CAPTION_COLOR y DWMWA_TEXT_COLOR: sólo tienen efecto en Windows 11.
    private const int CaptionColorAttribute = 35;
    private const int CaptionTextColorAttribute = 36;

    // COLORREF es 0x00BBGGRR: crema #F7F1E8 y marrón #3B2A20.
    private const int CaptionColor = 0x00E8F1F7;
    private const int CaptionTextColor = 0x00202A3B;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        var caption = CaptionColor;
        var text = CaptionTextColor;

        // Si el sistema no lo admite, la barra queda con el color de Windows.
        _ = DwmSetWindowAttribute(handle, CaptionColorAttribute, ref caption, sizeof(int));
        _ = DwmSetWindowAttribute(handle, CaptionTextColorAttribute, ref text, sizeof(int));
    }

    protected override void OnClosed(EventArgs e)
    {
        (DataContext as IDisposable)?.Dispose();
        base.OnClosed(e);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
