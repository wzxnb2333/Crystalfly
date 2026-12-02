using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;

namespace Crystalfly.App.ViewModels.Dialogs;

public sealed partial class ConfirmationDialogViewModel : ViewModelBase, IDialogContext
{
    public ConfirmationDialogViewModel(
        string title,
        string message,
        string target,
        string confirmText,
        string cancelText,
        bool canConfirm,
        bool isDangerous,
        string? alternateText = null)
    {
        Title = title;
        Message = message;
        Target = target;
        ConfirmText = confirmText;
        CancelText = cancelText;
        CanConfirm = canConfirm;
        IsDangerous = isDangerous;
        AlternateText = alternateText;
    }

    public string Title { get; }

    public string Message { get; }

    public string Target { get; }

    public string ConfirmText { get; }

    public string CancelText { get; }
    public string? AlternateText { get; }
    public bool HasAlternate => AlternateText is not null;
    public bool ChoseAlternate { get; private set; }

    public bool CanConfirm { get; }

    public bool IsDangerous { get; }

    public event EventHandler<object?>? RequestClose;

    public void Close() => Cancel();

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, false);

    [RelayCommand]
    private void ChooseAlternate()
    {
        if (!HasAlternate) return;
        ChoseAlternate = true;
        RequestClose?.Invoke(this, true);
    }

    [RelayCommand]
    private void Confirm()
    {
        if (CanConfirm)
        {
            RequestClose?.Invoke(this, true);
        }
    }
}
