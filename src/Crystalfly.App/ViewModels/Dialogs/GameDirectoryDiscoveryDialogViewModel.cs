using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Irihi.Avalonia.Shared.Contracts;

namespace Crystalfly.App.ViewModels.Dialogs;

public enum GameDirectoryDiscoveryDialogResult
{
    StartScan,
    AddCustom,
    Confirm,
    Skip
}

public sealed partial class GameDirectoryDiscoveryDialogViewModel : ViewModelBase, IDialogContext, IDisposable
{
    public GameDirectoryDiscoveryDialogViewModel(string title, string message, IReadOnlyList<GameDirectoryCandidateItemViewModel> candidates,
        string scanText, string addText, string confirmText, string skipText)
    {
        Title = title;
        Message = message;
        Candidates = candidates.ToArray();
        ScanText = scanText;
        AddText = addText;
        ConfirmText = confirmText;
        SkipText = skipText;
        foreach (var item in Candidates) item.PropertyChanged += SelectionChanged;
    }
    public string Title { get; }
    public string Message { get; }
    public IReadOnlyList<GameDirectoryCandidateItemViewModel> Candidates { get; }
    public string ScanText { get; }
    public string AddText { get; }
    public string ConfirmText { get; }
    public string SkipText { get; }
    public bool HasCandidates => Candidates.Count > 0;
    private bool CanConfirm => Candidates.Any(item => item.IsConfirmed);
    public event EventHandler<object?>? RequestClose;
    public void Close() => Skip();
    [RelayCommand] private void Scan() => RequestClose?.Invoke(this, GameDirectoryDiscoveryDialogResult.StartScan);
    [RelayCommand] private void AddCustom() => RequestClose?.Invoke(this, GameDirectoryDiscoveryDialogResult.AddCustom);
    [RelayCommand] private void Skip() => RequestClose?.Invoke(this, GameDirectoryDiscoveryDialogResult.Skip);
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        if (CanConfirm) RequestClose?.Invoke(this, GameDirectoryDiscoveryDialogResult.Confirm);
    }
    private void SelectionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(GameDirectoryCandidateItemViewModel.IsConfirmed)) ConfirmCommand.NotifyCanExecuteChanged();
    }
    public void Dispose()
    {
        foreach (var item in Candidates) item.PropertyChanged -= SelectionChanged;
    }
}
