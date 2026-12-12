using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

/// <summary>
/// A single editable row in the advanced key/value view of the configuration editor.
/// </summary>
public sealed partial class ConfigEntryViewModel : ObservableObject
{
    [ObservableProperty]
    public partial string Section { get; set; }

    [ObservableProperty]
    public partial string Key { get; set; }

    [ObservableProperty]
    public partial string Value { get; set; }

    internal IniEntry? Original { get; init; }

    public ConfigEntryViewModel(string section, string key, string value)
    {
        Section = section;
        Key = key;
        Value = value;
    }
}

/// <summary>
/// Edits an instance's <c>AppConfig.ini</c>. Known accessibility settings are exposed as typed
/// sliders while every section/key/value is also available in an advanced editable list. The
/// sliders and advanced rows share the same values. Each original row keeps its position in
/// the loaded INI so comments, empty sections and duplicate keys survive an edit.
/// </summary>
public sealed partial class GameConfigViewModel : ViewModelBase
{
    private readonly string configPath;
    private GameConfigurationEdit? edit;
    private long revision;
    private bool suppressDirty;

    /// <summary>Absolute path of the <c>AppConfig.ini</c> being edited.</summary>
    public string ConfigPath => configPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    public partial bool IsDirty { get; set; }

    [ObservableProperty]
    public partial bool IsLoaded { get; set; }

    /// <summary>Raised after a successful save so the host can show a confirmation.</summary>
    public event Action? Saved;

    public event Action<Exception?>? OperationErrorChanged;

    public ObservableCollection<ConfigEntryViewModel> Entries { get; } = new BatchObservableCollection<ConfigEntryViewModel>();

    public bool CanSave => IsDirty;

    public GameConfigViewModel(string configPath, GameId gameId = GameId.HollowKnight, string? displaySettingsPath = null)
    {
        this.configPath = configPath;
        this.gameId = gameId;
        DisplaySettingsPath = displaySettingsPath ?? Path.ChangeExtension(configPath, ".display.json");
    }

    public double ReducedCameraShake
    {
        get => GetAccessibility(AppConfigService.ReducedCameraShakeKey);
        set => SetAccessibility(AppConfigService.ReducedCameraShakeKey, value);
    }

    public double ReducedControllerRumble
    {
        get => GetAccessibility(AppConfigService.ReducedControllerRumbleKey);
        set => SetAccessibility(AppConfigService.ReducedControllerRumbleKey, value);
    }

    /// <summary>Loads (or reloads) the document from disk and rebuilds the editors.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        edit = await GameConfigurationEdit.LoadAsync(configPath, DisplaySettingsPath, gameId, cancellationToken);
        var display = edit.Display;
        suppressDirty = true;
        try
        {
            UseDisplaySettings = display.Enabled;
            DisplayWidth = display.Width;
            DisplayHeight = display.Height;
            WindowModeIndex = (int)display.WindowMode;
            FrameRateModeIndex = (int)display.FrameRateMode;
            FrameRateLimit = display.FrameRateLimit;
            RebuildEntries(edit.Document);
            RefreshAccessibilityProperties();
            IsDirty = false;
            IsLoaded = true;
        }
        finally
        {
            suppressDirty = false;
        }
    }

    [RelayCommand]
    private Task SaveAsync(CancellationToken cancellationToken) => RunCommandAsync(async () =>
    {
        if (edit is not { } current) return;
        var saving = revision;
        await current.SaveAsync(BuildDocument(current.Document), CreateDisplaySettings(), cancellationToken);
        if (ReferenceEquals(edit, current) && revision == saving)
        {
            IsDirty = false;
            Saved?.Invoke();
        }
    }, cancellationToken);

    [RelayCommand]
    private Task ResetAsync(CancellationToken cancellationToken) =>
        RunCommandAsync(() => LoadAsync(cancellationToken), cancellationToken);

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
            or UnauthorizedAccessException)
        {
            OperationErrorChanged?.Invoke(exception);
        }
    }

    [RelayCommand]
    private void AddEntry()
    {
        var entry = new ConfigEntryViewModel("Section", "Key", "Value");
        entry.PropertyChanged += OnEntryPropertyChanged;
        Entries.Add(entry);
        MarkDirty();
    }

    [RelayCommand]
    private void RemoveEntry(ConfigEntryViewModel? entry)
    {
        if (entry is null)
        {
            return;
        }

        entry.PropertyChanged -= OnEntryPropertyChanged;
        Entries.Remove(entry);
        RefreshAccessibilityProperties();
        MarkDirty();
    }

    private ConfigEntryViewModel? AccessibilityRow(string key) => Entries.FirstOrDefault(entry =>
        string.Equals(entry.Section, AppConfigService.AccessibilitySection, StringComparison.OrdinalIgnoreCase)
        && string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase));

    private double GetAccessibility(string key) =>
        double.TryParse(AccessibilityRow(key)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value : 0;

    private void SetAccessibility(string key, double value)
    {
        var text = Math.Clamp(value, 0, 1).ToString("0.###", CultureInfo.InvariantCulture);
        if (AccessibilityRow(key) is { } row)
        {
            row.Value = text;
            return;
        }

        var added = new ConfigEntryViewModel(AppConfigService.AccessibilitySection, key, text);
        added.PropertyChanged += OnEntryPropertyChanged;
        Entries.Add(added);
        RefreshAccessibilityProperties();
        MarkDirty();
    }

    private void RebuildEntries(IniDocument document)
    {
        foreach (var entry in Entries)
        {
            entry.PropertyChanged -= OnEntryPropertyChanged;
        }

        var next = new List<ConfigEntryViewModel>();
        foreach (var section in document.Sections)
        {
            foreach (var keyValue in section.KeyValues)
            {
                var entry = new ConfigEntryViewModel(
                    section.Name,
                    keyValue.Key ?? string.Empty,
                    keyValue.Value) { Original = keyValue };
                entry.PropertyChanged += OnEntryPropertyChanged;
                next.Add(entry);
            }
        }
        Entries.ReplaceAll(next);
    }

    private void OnEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        RefreshAccessibilityProperties();
        MarkDirty();
    }

    private IniDocument BuildDocument(IniDocument source)
    {
        var document = new IniDocument();
        var rows = Entries.Where(row => row.Original is not null).ToDictionary(row => row.Original!);
        var retained = new HashSet<ConfigEntryViewModel>();
        if (Entries.Any(row => string.IsNullOrEmpty(row.Section)))
            document.GetOrAddSection(IniDocument.DefaultSectionName);

        foreach (var original in source.Sections)
        {
            var section = document.GetOrAddSection(original.Name);
            foreach (var entry in original.Entries)
            {
                if (entry.Kind != IniEntryKind.KeyValue)
                {
                    section.Entries.Add(entry);
                }
                else if (rows.TryGetValue(entry, out var row)
                    && string.Equals(row.Section, original.Name, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(row.Key))
                {
                    section.Entries.Add(IniEntry.CreateKeyValue(row.Key, row.Value));
                    retained.Add(row);
                }
            }
        }
        // Append only new rows or rows explicitly moved to another section.
        foreach (var row in Entries.Where(row => !retained.Contains(row) && !string.IsNullOrWhiteSpace(row.Key)))
            document.GetOrAddSection(row.Section ?? IniDocument.DefaultSectionName).Entries.Add(IniEntry.CreateKeyValue(row.Key, row.Value));
        return document;
    }

    private void RefreshAccessibilityProperties()
    {
        OnPropertyChanged(nameof(ReducedCameraShake));
        OnPropertyChanged(nameof(ReducedControllerRumble));
    }

    private void MarkDirty()
    {
        if (!suppressDirty)
        {
            revision++;
            IsDirty = true;
        }
    }
}
