using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;

namespace Crystalfly.App.ViewModels.Dialogs;

public enum InstanceDeletionChoice { Cancel, Delete, Unregister }

public sealed partial class InstanceDeletionDialogViewModel(
    LocalizationViewModel loc, string target, bool isSteam, bool bulk) : ViewModelBase, IDialogContext
{
    public string Title { get; } = loc[isSteam ? "DeleteSteamInstanceTitle" : bulk ? "DeleteSelectedInstances" : "DeleteInstanceTitle"];
    public string Message { get; } = loc[isSteam ? "DeleteSteamInstanceHint" : "DeleteInstanceMessage"];
    public string Target { get; } = target;
    public string Prompt { get; } = loc["DeleteInstancePrompt"];
    public string DeleteText { get; } = loc[isSteam ? "PermanentlyDeleteDirectory" : bulk ? "DeleteSelectedInstances" : "DeleteInstance"];
    public string UnregisterText { get; } = loc["UnregisterOnly"];
    public string CancelText { get; } = loc["Cancel"];
    public bool IsSteam { get; } = isSteam;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand), nameof(UnregisterCommand))]
    public partial string? Input { get; set; }

    public bool CanConfirm => string.Equals(Input?.Trim(), "ok", StringComparison.OrdinalIgnoreCase);
    private bool CanUnregister => IsSteam && CanConfirm;

    // Steam offers two different actions. Enter in the input must not choose one for the user.
    public IRelayCommand? EnterCommand => IsSteam ? null : DeleteCommand;

    public event EventHandler<object?>? RequestClose;
    public void Close() => Cancel();

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, InstanceDeletionChoice.Cancel);

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Delete()
    {
        if (CanConfirm) RequestClose?.Invoke(this, InstanceDeletionChoice.Delete);
    }

    [RelayCommand(CanExecute = nameof(CanUnregister))]
    private void Unregister()
    {
        if (CanUnregister) RequestClose?.Invoke(this, InstanceDeletionChoice.Unregister);
    }
}
