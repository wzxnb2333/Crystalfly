using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Diagnostics;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.Core.Diagnostics;

namespace Crystalfly.App.ViewModels;

public sealed partial class MainViewModel
{
    private readonly IErrorReporter errorReporter;
    private readonly ErrorReportingService? diagnostics;
    private bool diagnosticSettingsLoaded;

    [ObservableProperty]
    public partial bool HasErrorReportingNotice { get; set; }

    public bool HasReportDestination => diagnostics?.IsConfigured == true;
    public bool IsManualReportingOnly => HasReportDestination && diagnostics?.ManualOnly == true;
    public bool CanConfigureAutomaticReporting => HasReportDestination && diagnostics?.ManualOnly == false;

    public bool ErrorReportingEnabled
    {
        get => settings.ErrorReportingEnabled;
        set
        {
            if (value == settings.ErrorReportingEnabled) return;
            settings = settings with { ErrorReportingEnabled = value };
            diagnostics?.Configure(value, IsOfflineMode, !value || diagnosticSettingsLoaded);
            OnPropertyChanged();
            _ = QueueSettingsSave();
        }
    }

    public string ErrorReportingDestination
    {
        get
        {
            if (diagnostics is not { IsConfigured: true }) return Loc["ErrorReportingNotConfigured"];
            var region = ErrorReportingRuntime.Region;
            var retention = ErrorReportingRuntime.GetMetadata("ErrorReportingRetention");
            if (region.Length == 0 || retention.Length == 0) return diagnostics.Destination;
            return string.Format(Loc["ErrorReportingDestinationFormat"], diagnostics.Destination,
                region == "US-NewYork" ? Loc["ErrorReportingRegionUs"] : region,
                retention == "90 days" ? Loc["ErrorReportingRetention90"] : retention);
        }
    }

    private void InitializeDiagnostics()
    {
        diagnosticSettingsLoaded = true;
        diagnostics?.Configure(settings.ErrorReportingEnabled, settings.OfflineMode);
        HasErrorReportingNotice = CanConfigureAutomaticReporting && settings.ErrorReportingNoticeVersion < 1;
        OnPropertyChanged(nameof(ErrorReportingEnabled));
        OnPropertyChanged(nameof(ErrorReportingDestination));
    }

    [RelayCommand]
    private void DismissErrorReportingNotice()
    {
        HasErrorReportingNotice = false;
        settings = settings with { ErrorReportingNoticeVersion = 1 };
        _ = QueueSettingsSave();
    }

    [RelayCommand]
    private void DisableErrorReporting()
    {
        ErrorReportingEnabled = false;
        DismissErrorReportingNotice();
    }

    public void ReportError(Exception exception, ErrorOperation operation) => errorReporter.Capture(exception, operation);
    public byte[] ExportErrorReports() => diagnostics?.Export() ?? "[]"u8.ToArray();

    internal async Task<ReportUploadDialogViewModel?> PrepareReportUploadAsync()
    {
        if (diagnostics is not { IsConfigured: true }) return null;
        var reports = await Task.Run(diagnostics.ReadReports, lifetimeCancellation.Token);
        return new ReportUploadDialogViewModel(Loc, ErrorReportingDestination, reports,
            IsOfflineMode, diagnostics.UploadAsync);
    }
}
