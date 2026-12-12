using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.Core.Models;
using System.ComponentModel;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel
{
    [ObservableProperty] public partial SaveGalleryViewModel? SaveGallery { get; private set; }
    [ObservableProperty] public partial string? UnavailableSnapshotPaths { get; private set; }
    public string SaveSourceName => SelectedSnapshot?.Name ?? Loc["CurrentSave"];
    public string SaveSourceTime => SelectedSnapshot?.CreatedAt.ToLocalTime().ToString("g", Loc.Culture) ?? SelectedInstance?.Name ?? "";
    public bool CanCreateMenuSnapshot => SelectedInstance is not null && !IsBusy && !IsGameRunning &&
        SaveEditor?.IsDirty != true && !string.IsNullOrWhiteSpace(SnapshotName);
    public string SaveEditorTitle => SaveGallery?.ActiveCard?.Title ?? Loc["SaveEditHeading"];
    public string SaveEditorSlotLabel => SaveGallery?.ActiveCard is { } c
        ? string.Format(Loc.Culture, Loc["SaveSlotNumber"], c.Number) : SaveEditor?.SelectedSlot ?? "";

    partial void OnSaveGalleryChanged(SaveGalleryViewModel? oldValue, SaveGalleryViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= GalleryCardChanged;
        if (newValue is not null) newValue.PropertyChanged += GalleryCardChanged;
    }

    private void GalleryCardChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(SaveGalleryViewModel.ActiveCard)) return;
        OnPropertyChanged(nameof(SaveEditorTitle));
        OnPropertyChanged(nameof(SaveEditorSlotLabel));
    }

    private bool BlockLeavingDirtySaveMenu()
    {
        if (CurrentPage != "Manage" || CurrentManageTab != "Snapshots" || SaveEditor?.IsDirty != true) return false;
        ErrorMessage = Loc["SaveBeforeGameSwitch"];
        return true;
    }

    partial void OnSaveEditorChanged(SaveEditorViewModel? oldValue, SaveEditorViewModel? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= SaveEditorStateChanged;
        if (newValue is not null) newValue.PropertyChanged += SaveEditorStateChanged;
        OnPropertyChanged(nameof(CanCreateMenuSnapshot));
        OnPropertyChanged(nameof(SaveEditorTitle));
        OnPropertyChanged(nameof(SaveEditorSlotLabel));
    }

    private void SaveEditorStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SaveEditorViewModel.IsDirty)) OnPropertyChanged(nameof(CanCreateMenuSnapshot));
        if (args.PropertyName == nameof(SaveEditorViewModel.SelectedSlot)) OnPropertyChanged(nameof(SaveEditorSlotLabel));
    }

    partial void OnSelectedSnapshotChanged(NamedSnapshot? value)
    {
        OnPropertyChanged(nameof(SaveSourceName));
        OnPropertyChanged(nameof(SaveSourceTime));
        RefreshSaveGallery();
    }

    internal bool ChooseSaveSource(NamedSnapshot? snapshot)
    {
        if (SaveEditor?.IsDirty == true) { ErrorMessage = Loc["SaveBeforeGameSwitch"]; return false; }
        if (snapshot is not null && !Snapshots.Contains(snapshot)) return false;
        SaveEditor = null;
        SelectedSnapshot = snapshot;
        RefreshSaveGallery();
        return true;
    }

    // Catalog recognition can replace the record without changing the save location.
    private static bool SameSaveInstance(InstanceRecord? previous, InstanceRecord? current) =>
        previous?.Id == current?.Id && previous?.GameId == current?.GameId
        && string.Equals(previous?.RootPath, current?.RootPath, StringComparison.OrdinalIgnoreCase);

    internal void RefreshSaveGallery(bool force = false)
    {
        var record = SelectedInstance?.Record;
        if (!lifetimeCancellation.IsCancellationRequested && SaveEditor is not null && SaveGallery is { } opened &&
            opened.Instance == record && opened.VersionRoot == VersionRoot && opened.SnapshotId == SelectedSnapshot?.Id &&
            (CurrentPage != "Manage" || CurrentManageTab != "Snapshots")) return;
        if (lifetimeCancellation.IsCancellationRequested || CurrentPage != "Manage" || CurrentManageTab != "Snapshots" || record is null || string.IsNullOrEmpty(VersionRoot))
        {
            SaveGallery?.Dispose();
            SaveGallery = null;
            return;
        }
        var previous = SaveGallery;
        var sameInstance = previous?.VersionRoot == VersionRoot && SameSaveInstance(previous?.Instance, record);
        if (!force && sameInstance && previous!.Instance == record && previous.SnapshotId == SelectedSnapshot?.Id) return;
        var profile = sameInstance ? previous!.SelectedProfile?.Prefix : null;
        var gallery = new SaveGalleryViewModel(record, VersionRoot, SelectedSnapshot?.Id, Loc,
            Path.Combine(paths.ApplicationDataRoot, "cache", "save-art"), lifetimeCancellation.Token)
            { LastSlot = sameInstance ? previous!.LastSlot : null };
        SaveGallery = gallery;
        previous?.Dispose();
        _ = gallery.LoadAsync(CreateSnapshotService(), profile);
        OnPropertyChanged(nameof(SaveSourceTime));
    }

    internal async Task<SaveEditorViewModel?> OpenGallerySlotAsync(SaveSlotCard card)
    {
        if (SaveGallery is not { } gallery || gallery.VersionRoot != VersionRoot || gallery.Instance != SelectedInstance?.Record ||
            !gallery.Cards.Contains(card) ||
            (!card.Exists && gallery.SnapshotId is not null) || IsBusy || IsGameRunning) return null;
        gallery.LastSlot = card.Path;
        var editor = await OpenSaveEditorAsync(gallery.SnapshotId, card.Path);
        if (!ReferenceEquals(SaveGallery, gallery) || editor is null) return null;
        if (card.Exists ? editor.SelectedSlot == card.Path : editor.SelectedSlot is null && editor.ImportSlot == card.Path)
            return editor;
        // The slot or profile may have changed on disk since the preview was read.
        ExitSaveEditor();
        return null;
    }
}
