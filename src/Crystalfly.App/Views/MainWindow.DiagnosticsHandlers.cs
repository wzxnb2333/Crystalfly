using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views.Dialogs;
using Ursa.Controls;

namespace Crystalfly.App.Views;

public partial class MainWindow
{
    private bool reportDialogOpen;

    private async void OpenReportUpload(object? sender, RoutedEventArgs eventArgs)
    {
        if (reportDialogOpen || DataContext is not MainViewModel viewModel) return;
        reportDialogOpen = true;
        ReportUploadDialogViewModel? dialog = null;
        void ClosePreview(object? _, EventArgs args) => dialog?.Close();
        try
        {
            dialog = await viewModel.PrepareReportUploadAsync();
            if (dialog is null || !IsVisible || closeRequested || DataContext != viewModel) return;
            DataContextChanged += ClosePreview;
            Closed += ClosePreview;
            await OverlayDialog.ShowCustomAsync<ReportUploadDialogView, ReportUploadDialogViewModel, object?>(
                dialog, OverlayHostId, CreateOverlayOptions());
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            viewModel.ErrorMessage = viewModel.Loc["ReportReadFailed"];
        }
        finally
        {
            dialog?.UploadCommand.Cancel();
            DataContextChanged -= ClosePreview;
            Closed -= ClosePreview;
            reportDialogOpen = false;
        }
    }

    private async void ExportErrorReports(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel) return;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = viewModel.Loc["ExportErrorReports"],
                SuggestedFileName = "crystalfly-error-reports.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (file is null) return;
            var reports = viewModel.ExportErrorReports();
            await using var output = await file.OpenWriteAsync();
            output.SetLength(0);
            await output.WriteAsync(reports);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
        }
    }
}
