using System.Windows;
using System.Windows.Documents;
using Itarsh.Core.Text;

namespace Itarsh.Desktop.Controls;

/// <summary>
/// TextBlock que resalta los rangos indicados. Se usa en la columna Nombre y
/// mantiene la virtualización porque cada celda es un control liviano.
/// </summary>
public sealed class HighlightTextBlock : System.Windows.Controls.TextBlock
{
    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText),
        typeof(string),
        typeof(HighlightTextBlock),
        new PropertyMetadata(string.Empty, OnContentChanged));

    public static readonly DependencyProperty SpansProperty = DependencyProperty.Register(
        nameof(Spans),
        typeof(IReadOnlyList<TextMatch>),
        typeof(HighlightTextBlock),
        new PropertyMetadata(null, OnContentChanged));

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public IReadOnlyList<TextMatch>? Spans
    {
        get => (IReadOnlyList<TextMatch>?)GetValue(SpansProperty);
        set => SetValue(SpansProperty, value);
    }

    private static void OnContentChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args) =>
        ((HighlightTextBlock)dependencyObject).Rebuild();

    private void Rebuild()
    {
        Inlines.Clear();

        var text = SourceText ?? string.Empty;
        var spans = Spans;

        if (text.Length == 0)
        {
            return;
        }

        if (spans is null || spans.Count == 0)
        {
            Inlines.Add(new Run(text));
            return;
        }

        var cursor = 0;

        foreach (var span in spans)
        {
            var start = Math.Clamp(span.Start, 0, text.Length);
            var end = Math.Clamp(span.Start + span.Length, start, text.Length);

            if (start > cursor)
            {
                Inlines.Add(new Run(text[cursor..start]));
            }

            if (end > start)
            {
                var highlighted = new Run(text[start..end]);
                highlighted.SetResourceReference(TextElement.BackgroundProperty, "HighlightBrush");
                highlighted.SetResourceReference(TextElement.ForegroundProperty, "OnHighlightBrush");
                Inlines.Add(highlighted);
            }

            cursor = Math.Max(cursor, end);
        }

        if (cursor < text.Length)
        {
            Inlines.Add(new Run(text[cursor..]));
        }
    }
}
