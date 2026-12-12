using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Diagnostics;
using Crystalfly.Core.Diagnostics;
using Irihi.Avalonia.Shared.Contracts;

namespace Crystalfly.App.ViewModels.Dialogs;

public sealed class ReportUploadItem(ErrorReport report, string title)
{
    public ErrorReport Report { get; } = report;
    public string Title { get; } = title;
    public bool Sent { get; internal set; } = report.Uploaded;
}

public sealed partial class ReportUploadDialogViewModel : ViewModelBase, IDialogContext
{
    private readonly Func<ErrorReport, CancellationToken, Task<ReportUploadResult>> send;
    private readonly bool offline;

    internal ReportUploadDialogViewModel(LocalizationViewModel loc, string destination, IReadOnlyList<ErrorReport> reports,
        bool offline, Func<ErrorReport, CancellationToken, Task<ReportUploadResult>> send)
    {
        Loc = loc;
        Destination = destination;
        this.offline = offline;
        this.send = send;
        Items = reports.Select(report => new ReportUploadItem(report,
            $"{report.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}   ·   {loc["ReportOp" + report.Operation]}   ·   {report.Errors[0].Type.Split('.').Last()}")).ToArray();
        Selected = Items.FirstOrDefault(item => !item.Sent) ?? Items.FirstOrDefault();
    }

    public LocalizationViewModel Loc { get; }
    public string Destination { get; }
    public IReadOnlyList<ReportUploadItem> Items { get; }
    public bool HasReports => Items.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Preview))]
    [NotifyCanExecuteChangedFor(nameof(UploadCommand))]
    public partial ReportUploadItem? Selected { get; set; }

    [ObservableProperty]
    public partial string Status { get; private set; } = string.Empty;

    partial void OnSelectedChanged(ReportUploadItem? value) =>
        Status = value?.Sent == true ? Loc["ReportUploaded"] : offline ? Loc["ReportOffline"] : string.Empty;

    public string Preview
    {
        get
        {
            if (Selected?.Report is not { } report) return Loc["ReportEmpty"];
            var text = new StringBuilder()
                .AppendLine($"Crystalfly {report.Release}")
                .AppendLine($"Windows {report.OperatingSystem} · {report.Architecture} · {Loc[report.Fatal ? "ReportFatal" : "ReportError"]}");
            foreach (var error in report.Errors)
            {
                text.AppendLine().AppendLine($"{error.Type}  ({error.Code})");
                foreach (var frame in error.Frames)
                    text.AppendLine($"  {frame.Module} · {frame.Type}.{frame.Method}");
            }
            return text.AppendLine().AppendLine($"ID  {report.Id:N}")
                .Append($"{Loc["ReportFingerprint"]}  {report.Fingerprint}").ToString();
        }
    }

    private bool CanUpload => !offline && Selected is { Sent: false };

    [RelayCommand(CanExecute = nameof(CanUpload))]
    private async Task UploadAsync(CancellationToken token)
    {
        if (!CanUpload || Selected is not { } item) return;
        Status = Loc["ReportUploading"];
        var result = await send(item.Report, token);
        item.Sent = result is ReportUploadResult.Accepted or ReportUploadResult.AlreadySent;
        Status = Loc[result switch
        {
            ReportUploadResult.Accepted or ReportUploadResult.AlreadySent => "ReportUploaded",
            ReportUploadResult.Changed => "ReportChanged",
            ReportUploadResult.RetryLater => "ReportRetryLater",
            ReportUploadResult.Unavailable => "ReportUnavailable",
            _ => "ReportFailed"
        }];
        UploadCommand.NotifyCanExecuteChanged();
    }

    public event EventHandler<object?>? RequestClose;

    [RelayCommand]
    public void Close()
    {
        UploadCommand.Cancel();
        RequestClose?.Invoke(this, null);
    }
}
