using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using MarkView.Avalonia;

namespace Crystalfly.App.Views.Controls;

public sealed class ReleaseNotesViewer : MarkdownViewer
{
    protected override Type StyleKeyOverride => typeof(MarkdownViewer);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ContentProperty || change.NewValue is not ScrollViewer { Content: Control document })
            return;

        // Use the same plain text rendering path as list markers. Leave links,
        // spans and styled runs intact for MarkView's formatting and hit testing.
        foreach (var block in document.GetLogicalDescendants().OfType<TextBlock>())
        {
            if (!block.Classes.Contains("markdown-heading") && !block.Classes.Contains("markdown-paragraph"))
                continue;
            if (block.Inlines is not { Count: 1 } inlines ||
                inlines[0] is not Run { Text: { Length: > 0 } text, Classes.Count: 0 })
                continue;
            inlines.Clear();
            block.Text = text;
        }
    }
}
