using Crystalfly.Core.Models;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.App.ViewModels;

public sealed partial class SaveEntryViewModel : ObservableObject
{
    private LocalizationViewModel localization;
    private readonly GameId gameId;
    private SaveFieldLocalization.Field? localizedField;
    private string? cachedLocalizedValue;
    private bool localizedValueComputed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    [NotifyPropertyChangedFor(nameof(Description))]
    [NotifyPropertyChangedFor(nameof(HasLocalizedName))]
    [NotifyPropertyChangedFor(nameof(FieldToolTip))]
    [NotifyPropertyChangedFor(nameof(LocalizedValue))]
    [NotifyPropertyChangedFor(nameof(HasLocalizedValue))]
    public partial string Path { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BooleanValue))]
    [NotifyPropertyChangedFor(nameof(BooleanDisplayValue))]
    [NotifyPropertyChangedFor(nameof(LocalizedValue))]
    [NotifyPropertyChangedFor(nameof(HasLocalizedValue))]
    public partial string Value { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KindDisplayName))]
    [NotifyPropertyChangedFor(nameof(IsBoolean))]
    [NotifyPropertyChangedFor(nameof(IsNull))]
    public partial string Kind { get; set; }

    partial void OnPathChanged(string value)
    {
        localizedField = SaveFieldCatalog.Find(gameId, value);
        localizedValueComputed = false;
    }

    partial void OnValueChanged(string value) => localizedValueComputed = false;

    public string DisplayName => IsChinese ? localizedField?.Name ?? Path : Path;
    public string Description => IsChinese
        ? localizedField?.Description ?? localization["SaveFieldUntranslated"]
        : localization["SaveFieldRawHint"];
    public string? LocalizedValue
    {
        get
        {
            if (!IsChinese) return null;
            if (!localizedValueComputed)
            {
                cachedLocalizedValue = SaveFieldCatalog.ValueName(gameId, localizedField?.ValueType, Value);
                localizedValueComputed = true;
            }
            return cachedLocalizedValue;
        }
    }
    public bool HasLocalizedValue => LocalizedValue is not null;
    public bool HasLocalizedName => DisplayName != Path;
    public string FieldToolTip => HasLocalizedName
        ? Description.Length > 0 ? $"{DisplayName}\n{Description}\n{Path}" : $"{DisplayName}\n{Path}"
        : $"{Path}\n{Description}";
    public string KindDisplayName => localization[Kind switch
    {
        SaveEntry.KindBoolean => "SaveTypeBoolean",
        SaveEntry.KindNumber => "SaveTypeNumber",
        SaveEntry.KindString => "SaveTypeString",
        SaveEntry.KindNull => "SaveTypeNull",
        _ => "SaveTypeUnknown"
    }];
    public string CommonGlyph => Path switch
    {
        "playerData.health" or "playerData.maxHealth" => "♥",
        "playerData.geo" => "◇",
        "playerData.silk" or "playerData.MPCharge" => "◉",
        "playerData.ShellShards" => "◈",
        _ => "✧"
    };
    public bool IsBoolean => Kind == SaveEntry.KindBoolean;
    public bool IsNull => Kind == SaveEntry.KindNull;
    public bool BooleanValue
    {
        get => string.Equals(Value, "true", StringComparison.OrdinalIgnoreCase);
        set
        {
            if (IsBoolean && BooleanValue != value)
            {
                Value = value ? "true" : "false";
            }
        }
    }
    public string BooleanDisplayValue => localization[BooleanValue ? "SaveBooleanTrue" : "SaveBooleanFalse"];
    private bool IsChinese => localization.Culture.TwoLetterISOLanguageName == "zh";
    internal LocalizationViewModel Localization => localization;

    public SaveEntryViewModel(SaveEntry entry, GameId gameId = GameId.HollowKnight, LocalizationViewModel? localization = null)
    {
        this.localization = localization ?? new LocalizationViewModel();
        this.gameId = gameId;
        Path = entry.Path;
        Value = entry.Value;
        Kind = entry.Kind;
    }

    public SaveEntry ToEntry() => new(Path, Value, Kind);

    internal void RefreshLocalization(LocalizationViewModel value)
    {
        localization = value;
        localizedValueComputed = false;
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(HasLocalizedName));
        OnPropertyChanged(nameof(LocalizedValue));
        OnPropertyChanged(nameof(HasLocalizedValue));
        OnPropertyChanged(nameof(FieldToolTip));
        OnPropertyChanged(nameof(KindDisplayName));
        OnPropertyChanged(nameof(BooleanDisplayValue));
    }
}

public sealed partial class SaveEditorViewModel : ViewModelBase
{
    private readonly NamedSnapshotService snapshotService;
    private readonly string instanceId;
    private readonly GameId gameId;
    private string? targetVersion;
    private readonly string? snapshotId;
    private string originalJson = string.Empty;
    private string originalSha256 = string.Empty;
    private string currentSlot = string.Empty;
    private int slotLoadVersion;
    private bool lastCommonView;
    private IReadOnlyList<string> profilePrefixes = [];
    private LocalizationViewModel localization;

    [ObservableProperty]
    public partial IReadOnlyList<SaveEntryViewModel> Entries { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SaveEntryViewModel> VisibleEntries { get; set; } = [];

    [ObservableProperty]
    public partial bool ShowAllFields { get; set; }
    public IReadOnlyList<SaveEntryViewModel> CommonEntries { get; private set; } = [];
    public bool IsCommonView => !ShowAllFields && CommonEntries.Count > 0 && string.IsNullOrWhiteSpace(SearchText);
    public IReadOnlyList<SaveEntryViewModel> DisplayedEntries => IsCommonView ? CommonEntries : VisibleEntries;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    public LoadingProgress Progress { get; } = new();
    public bool HasNoSearchResults => IsLoaded && Entries.Count > 0 && VisibleEntries.Count == 0;
    public ObservableCollection<string> Slots { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(CanImport))]
    public partial bool IsLoaded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(CanImport))]
    [NotifyPropertyChangedFor(nameof(ExportLabel))]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial string SourceLabel { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SelectedSlot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial bool IsReadOnly { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadOnlyReason))]
    public partial bool IsUnreadable { get; private set; }
    public string ReadOnlyReason => localization[IsUnreadable
        ? snapshotId is null ? "SaveRecoverSlotHint" : "SaveRecoverSnapshotHint"
        : "SaveReadOnlyFormat"];
    public string ExportLabel => localization[IsDirty ? "SaveExportDraft" : "SaveExport"];
    public bool CanSave => IsLoaded && IsDirty && !IsReadOnly;

    public IReadOnlyList<string> ImportSlots => gameId == GameId.Silksong
        ? profilePrefixes
            .Append("default/").Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(profile => Enumerable.Range(1, 4).Select(slot => $"{profile}user{slot}.dat")).ToArray()
        : ["user1.dat", "user2.dat", "user3.dat", "user4.dat"];
    [ObservableProperty] public partial string ImportSlot { get; set; } = "user1.dat";
    public bool CanImport => IsLoaded && snapshotId is null && !IsDirty;
    internal void UpdateTargetVersion(string? version) => targetVersion = version;
    public Task<SaveImportPreview> PreviewImportAsync(string path, string slot) =>
        snapshotService.PreviewImportAsync(instanceId, slot, path, targetVersion);
    public Task ImportFileAsync(string path, string slot, SaveImportPreview preview) => RunCommandAsync(async () =>
    {
        if (!CanImport) throw new InvalidOperationException(localization["SaveBeforeGameSwitch"]);
        try
        {
            await snapshotService.ImportSaveAsync(instanceId, slot, path, targetVersion,
                acceptVersionRisk: preview.NeedsVersionWarning, preview: preview);
        }
        catch (SaveChangedException changed)
        {
            throw new InvalidOperationException(localization["SaveImportChanged"], changed);
        }
        await InitializeAsync(targetSlot: slot);
    }, default);
    public Task ExportFileAsync(string path) => RunCommandAsync(async () =>
    {
        string? editedJson = null;
        if (IsDirty)
        {
            var baseJson = originalJson;
            var entries = Entries.Select(e => e.ToEntry()).ToArray();
            editedJson = await Task.Run(() => SaveGameEditor.Rebuild(baseJson, entries));
        }
        await snapshotService.ExportSaveAsync(
            instanceId, snapshotId, currentSlot, path, editedJson: editedJson);
    }, default);

    public event Action<Exception?>? OperationErrorChanged;

    public SaveEditorViewModel(
        NamedSnapshotService snapshotService,
        string instanceId,
        string? snapshotId,
        string sourceLabel,
        LocalizationViewModel? localization = null, GameId gameId = GameId.HollowKnight, string? targetVersion = null)
    {
        this.gameId = gameId;
        this.targetVersion = targetVersion;
        this.snapshotService = snapshotService;
        this.instanceId = instanceId;
        this.snapshotId = snapshotId;
        SourceLabel = sourceLabel;
        this.localization = localization ?? new LocalizationViewModel();
    }

    public void RefreshLocalization(LocalizationViewModel value)
    {
        localization = value;
        foreach (var entry in Entries)
        {
            entry.RefreshLocalization(value);
        }
        OnPropertyChanged(nameof(ReadOnlyReason));
        OnPropertyChanged(nameof(ExportLabel));
        RefreshVisibleEntries();
    }

    partial void OnEntriesChanged(IReadOnlyList<SaveEntryViewModel> value)
    {
        CommonEntries = value.Where(e => e.Path is "playerData.health" or "playerData.maxHealth" or "playerData.geo"
            || (gameId == GameId.Silksong ? e.Path is "playerData.silk" or "playerData.ShellShards"
                : e.Path is "playerData.MPCharge" or "playerData.hasDash")).ToArray();
        for (var i = 0; i < value.Count; i++)
        {
            if (!ReferenceEquals(value[i].Localization, localization))
            {
                value[i].RefreshLocalization(localization);
            }
        }
        OnPropertyChanged(nameof(CommonEntries));
        var previousVisible = VisibleEntries;
        RefreshVisibleEntries();
        if (ReferenceEquals(previousVisible, VisibleEntries))
        {
            NotifyDisplayedEntries();
        }
    }

    partial void OnVisibleEntriesChanged(IReadOnlyList<SaveEntryViewModel> value) => NotifyDisplayedEntries();

    partial void OnShowAllFieldsChanged(bool value) => NotifyDisplayedEntries();

    partial void OnSearchTextChanged(string value)
    {
        var previousVisible = VisibleEntries;
        RefreshVisibleEntries();
        if (ReferenceEquals(previousVisible, VisibleEntries))
        {
            NotifyDisplayedEntries();
        }
    }

    private void NotifyDisplayedEntries()
    {
        var isCommon = IsCommonView;
        var wasCommon = lastCommonView;
        lastCommonView = isCommon;
        if (wasCommon && !isCommon)
        {
            // Detach UniformGrid in favor of VirtualizingStackPanel BEFORE binding all entries,
            // otherwise UniformGrid synchronously materializes every field in the save file.
            OnPropertyChanged(nameof(IsCommonView));
            OnPropertyChanged(nameof(DisplayedEntries));
        }
        else if (!wasCommon && isCommon)
        {
            // Shrink DisplayedEntries to CommonEntries BEFORE attaching UniformGrid,
            // otherwise UniformGrid briefly materializes all visible entries.
            OnPropertyChanged(nameof(DisplayedEntries));
            OnPropertyChanged(nameof(IsCommonView));
        }
        else
        {
            OnPropertyChanged(nameof(DisplayedEntries));
        }
    }

    partial void OnIsLoadedChanged(bool value)
    {
        if (value) Progress.Start(string.Empty);
        OnPropertyChanged(nameof(HasNoSearchResults));
    }

    private void RefreshVisibleEntries()
    {
        var query = SearchText?.Trim() ?? string.Empty;
        VisibleEntries = query.Length == 0
            ? Entries
            : Entries.Where(entry => entry.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.LocalizedValue?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToArray();
        OnPropertyChanged(nameof(HasNoSearchResults));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default, string? targetSlot = null)
    {
        Progress.Start(localization["LoadingSaveSlots"]);
        IsLoaded = false;
        var service = snapshotService;
        var instId = instanceId;
        var snapId = snapshotId;
        var inventory = await Task.Run(
            () => service.ListSaveInventory(instId, snapId, cancellationToken),
            cancellationToken);
        profilePrefixes = inventory.Profiles;
        Slots.Clear();
        foreach (var slot in inventory.Slots)
        {
            Slots.Add(slot);
        }
        OnPropertyChanged(nameof(ImportSlots));
        if (!ImportSlots.Contains(ImportSlot)) ImportSlot = ImportSlots[0];

        var initialSlot = targetSlot ?? Slots.FirstOrDefault();
        if (initialSlot is not null && Slots.Contains(initialSlot))
        {
            SelectedSlot = initialSlot;
            await LoadSlotAsync(initialSlot, cancellationToken, allowRecovery: targetSlot is not null);
            return;
        }

        if (targetSlot is not null && ImportSlots.Contains(targetSlot)) ImportSlot = targetSlot;
        SelectedSlot = null;
        currentSlot = string.Empty;
        originalSha256 = originalJson = string.Empty;
        IsUnreadable = IsReadOnly = false;
        Entries = [];
        IsDirty = false;
        IsLoaded = true;
    }

    public async Task SelectSlotAsync(string slot, CancellationToken cancellationToken = default)
    {
        if (string.Equals(slot, currentSlot, StringComparison.OrdinalIgnoreCase))
        {
            slotLoadVersion++;
            IsLoaded = true;
            return;
        }

        await LoadSlotAsync(slot, cancellationToken);
    }

    [RelayCommand]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (!CanSave)
        {
            return;
        }
        await RunCommandAsync(async () =>
        {
            var version = slotLoadVersion;
            var baseJson = originalJson;
            var entries = Entries.Select(entry => entry.ToEntry()).ToArray();
            var json = await Task.Run(() => SaveGameEditor.Rebuild(baseJson, entries), cancellationToken);
            var savedHash = await snapshotService.UpdateSaveAsync(instanceId, snapshotId, currentSlot, json, cancellationToken, originalSha256);
            if (version == slotLoadVersion)
            {
                originalJson = json;
                originalSha256 = savedHash;
                IsDirty = !Entries.Select(entry => entry.ToEntry()).SequenceEqual(entries);
            }
        }, cancellationToken);
    }

    [RelayCommand]
    private async Task ResetAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(currentSlot))
        {
            await RunCommandAsync(() => LoadSlotAsync(currentSlot, cancellationToken), cancellationToken);
        }
    }

    private async Task RunCommandAsync(Func<Task> operation, CancellationToken cancellationToken)
    {
        OperationErrorChanged?.Invoke(null);
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or FormatException
            or System.Text.Json.JsonException
            or InvalidOperationException
            or System.Security.Cryptography.CryptographicException)
        {
            OperationErrorChanged?.Invoke(exception);
        }
    }

    private async Task LoadSlotAsync(string slot, CancellationToken cancellationToken, bool allowRecovery = false)
    {
        var version = ++slotLoadVersion;
        Progress.Start(localization["LoadingSaveEditor"], Path.GetFileName(slot));
        var progress = Progress.Track<(int Done, int Total)>(value =>
            string.Format(localization.Culture, localization["LoadingSaveFields"], value.Done, value.Total));
        IsLoaded = false;
        var service = snapshotService;
        var instId = instanceId;
        var snapId = snapshotId;
        var currentLocalization = localization;
        try
        {
            var (source, viewModels) = await Task.Run(async () =>
            {
                var data = await service.ReadSaveForEditingAsync(instId, snapId, slot, cancellationToken, requirePlayerData: allowRecovery);
                var result = new SaveEntryViewModel[data.Entries.Count];
                for (var i = 0; i < data.Entries.Count; i++)
                {
                    if (i % 256 == 0) progress.Report((i, result.Length));
                    result[i] = new SaveEntryViewModel(data.Entries[i], gameId, currentLocalization);
                }
                return (data, result);
            }, cancellationToken);
            if (version != slotLoadVersion)
            {
                return;
            }
            if (IsDirty && currentSlot.Length > 0 && !string.Equals(currentSlot, slot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(localization["SaveBeforeGameSwitch"]);
            foreach (var vm in Entries)
            {
                vm.PropertyChanged -= OnEntryPropertyChanged;
            }
            IsUnreadable = false;
            IsReadOnly = !source.CanEdit;
            currentSlot = slot;
            originalJson = source.Json;
            originalSha256 = source.Sha256;
            foreach (var vm in viewModels)
            {
                vm.PropertyChanged += OnEntryPropertyChanged;
            }
            Entries = viewModels;
            SelectedSlot = slot;
            ImportSlot = slot;
            IsDirty = false;
        }
        catch (Exception error) when ((allowRecovery || currentSlot.Length == 0) && version == slotLoadVersion && !IsDirty
            && error is not (FileNotFoundException or DirectoryNotFoundException)
            && error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or System.Text.Json.JsonException
                or System.Security.Cryptography.CryptographicException or System.Text.DecoderFallbackException)
        {
            foreach (var entry in Entries) entry.PropertyChanged -= OnEntryPropertyChanged;
            currentSlot = ImportSlot = slot;
            originalJson = originalSha256 = string.Empty;
            Entries = [];
            IsUnreadable = IsReadOnly = true;
            if (!allowRecovery) throw;
        }
        finally
        {
            if (version == slotLoadVersion)
            {
                SelectedSlot = currentSlot;
                IsLoaded = !string.IsNullOrEmpty(currentSlot);
            }
        }
    }

    private void OnEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SaveEntryViewModel.Value))
        {
            IsDirty = true;
        }
    }
}
