using System.Reflection;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Crystalfly.App.Diagnostics;
using Crystalfly.App.Tests.Diagnostics;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Diagnostics;

namespace Crystalfly.App.Tests.Ui;

public sealed class ErrorReportingUiTests
{
    [AvaloniaFact]
    public async Task Settings_toggle_localizes_and_notice_opt_out_persists()
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly-ReportingUi-" + Guid.NewGuid());
        try
        {
            await using var viewModel = new MainViewModel(root) { CurrentPage = "Settings", HasErrorReportingNotice = true };
            var window = new MainWindow { DataContext = viewModel };
            var toggle = window.FindControl<CheckBox>("ErrorReportingToggle")!;
            Assert.False(window.FindControl<Button>("ManualReportUpload")!.IsVisible);
            viewModel.Loc.Apply(UiLanguage.SimplifiedChinese);
            Assert.Equal("自动发送错误报告", toggle.Content);
            Assert.True(toggle.IsChecked);
            viewModel.Loc.Apply(UiLanguage.English);
            Assert.Equal("Automatically send error reports", toggle.Content);
            Assert.Contains("No cloud destination", viewModel.ErrorReportingDestination);
            viewModel.DisableErrorReportingCommand.Execute(null);
            Assert.False(toggle.IsChecked);
            Assert.False(viewModel.HasErrorReportingNotice);
            await viewModel.DisposeAsync();
            var settings = await CrystalflySettingsStore.LoadAsync(Path.Combine(root, "settings.json"));
            Assert.False(settings.ErrorReportingEnabled);
            Assert.Equal(1, settings.ErrorReportingNoticeVersion);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Upload_requires_a_preview_and_click_and_sends_only_the_selected_report()
    {
        using var directory = ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        var handler = new ErrorReportingServiceTests.Recorder();
        using var service = new ErrorReportingService(root, ErrorReportingServiceTests.TestDsn, "1.2.3+abc",
            () => handler, manualOnly: true);
        service.Configure(true, false);
        try { throw new IOException("Private text"); }
        catch (IOException error) { service.Capture(error, ErrorOperation.Download); }
        service.Capture(new InvalidDataException("Private text"), ErrorOperation.Install);
        await using var model = new MainViewModel(root, sharedLocalLowPathOverride: Path.Combine(root, "saves"),
            errorReporterOverride: service) { CurrentPage = "Settings" };
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        model.Loc.Apply(UiLanguage.SimplifiedChinese);
        var window = new MainWindow { Width = 880, Height = 580 };
        window.Show();
        window.DataContext = model;
        try
        {
            UiInteraction.Layout(window);
            Assert.False(window.FindControl<CheckBox>("ErrorReportingToggle")!.IsEffectivelyVisible);
            var open = window.FindControl<Button>("ManualReportUpload")!;
            open.BringIntoView();
            UiInteraction.Layout(window);
            async Task<ReportUploadDialogView> OpenAsync()
            {
                UiInteraction.Click(window, open);
                await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<ReportUploadDialogView>().Any());
                var view = Assert.Single(window.GetVisualDescendants().OfType<ReportUploadDialogView>());
                await UiInteraction.UntilAsync(() => view.GetVisualDescendants().OfType<Button>()
                    .Any(button => button.IsFocused && Equals(button.Content, model.Loc["WindowClose"])));
                return view;
            }

            var first = await OpenAsync();
            UiInteraction.Key(window, Key.Escape, PhysicalKey.Escape);
            await UiInteraction.UntilAsync(() => !first.IsAttachedToVisualTree());
            Assert.Empty(handler.Requests);
            var dialog = await OpenAsync();
            var preview = dialog.FindControl<SelectableTextBlock>("ReportPreviewText")!;
            Assert.Contains("InvalidDataException", preview.Text);
            var picker = Assert.Single(dialog.GetVisualDescendants().OfType<ComboBox>());
            Assert.True(picker.Focus());
            UiInteraction.Key(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.Equal(1, picker.SelectedIndex);
            Assert.Contains("IOException", preview.Text);
            Assert.Contains(nameof(ErrorReportingUiTests), preview.Text);
            Assert.DoesNotContain("Private text", preview.Text);
            var upload = dialog.FindControl<Button>("UploadSelectedReport")!;
            Assert.True(upload.IsEffectivelyEnabled);
            Assert.Empty(handler.Requests);
            UiInteraction.Capture(window, "manual-report");
            UiInteraction.Click(window, upload);
            var status = dialog.FindControl<TextBlock>("UploadStatus")!;
            await UiInteraction.UntilAsync(() => status.Text == model.Loc["ReportUploaded"]);
            Assert.False(upload.IsEffectivelyEnabled);
            var wire = Encoding.UTF8.GetString(Assert.Single(handler.Requests));
            Assert.Contains("Download", wire);
            Assert.DoesNotContain("Install", wire);
            Assert.DoesNotContain("Private text", wire);
            UiInteraction.Key(window, Key.Escape, PhysicalKey.Escape);
            await UiInteraction.UntilAsync(() => !dialog.IsAttachedToVisualTree());
        }
        finally
        {
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }
    }
}
