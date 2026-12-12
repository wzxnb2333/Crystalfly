using Avalonia;
using Avalonia.Controls;

namespace Crystalfly.App.Views.Dialogs;

public partial class ReportUploadDialogView : UserControl
{
    public ReportUploadDialogView() => InitializeComponent();

    private void ResetPreview(object? sender, SelectionChangedEventArgs args)
    {
        if (PreviewScroll is { } scroll) scroll.Offset = default(Vector);
    }
}
