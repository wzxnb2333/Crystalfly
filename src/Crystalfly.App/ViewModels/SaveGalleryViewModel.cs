using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.App.Services.SaveArt;
using Crystalfly.Core.Models;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.App.ViewModels;

public sealed partial class SaveSlotCard : ObservableObject
{
    private readonly LocalizationViewModel loc;
    internal SaveArea? Area { get; private set; }
    internal string? CrestSprite { get; private set; }
    public int Number { get; }
    public string Path { get; }
    public bool IsSilksong { get; }
    public bool Exists { get; }
    public bool Unreadable { get; private set; }
    public bool CanOpen => Exists;
    public bool IsActionable => CanOpen || !snapshot;
    public bool HasStats => CanOpen && !Unreadable && Area is not null;
    public int? Health { get; private set; }
    public string Money { get; private set; } = "";
    public string ShellShards { get; private set; } = "";
    public string Time { get; private set; } = "";
    public string Title => !Exists ? loc["SaveEmptySlot"] : Unreadable ? loc["SaveUnreadableSlot"]
        : (loc.Culture.TwoLetterISOLanguageName == "zh" ? Area?.Chinese : Area?.English) is { Length: > 0 } name
            ? name : string.Format(loc.Culture, loc["SaveSlotNumber"], Number);
    public string AccessibleName
    {
        get
        {
            var slot = string.Format(loc.Culture, loc["SaveSlotNumber"], Number);
            var parts = new List<string> { slot };
            if (Title != slot) parts.Add(Title);
            if (Time.Length > 0) parts.Add(Time);
            if (HasStats)
            {
                if (Health is int health) parts.Add(string.Format(loc.Culture, loc["SaveMaxHealthFormat"], health));
                if (Money.Length > 0) parts.Add(string.Format(loc.Culture, loc[IsSilksong ? "SaveRosariesFormat" : "SaveGeoFormat"], Money));
                if (IsSilksong && ShellShards.Length > 0) parts.Add(string.Format(loc.Culture, loc["SaveShardsFormat"], ShellShards));
            }
            return string.Join(" · ", parts);
        }
    }
    public string? ActionHint => IsActionable ? string.Format(loc.Culture, loc[Unreadable ? "SaveRecoverSlot" : Exists ? "SaveOpenSlot" : "SaveImportHere"], Number) : null;
    [ObservableProperty] public partial Bitmap? Artwork { get; set; }
    [ObservableProperty] public partial Bitmap? Crest { get; set; }

    private readonly bool snapshot;
    internal SaveSlotCard(int number, string path, bool exists, GameId game, LocalizationViewModel loc, bool snapshot)
    {
        Number = number;
        Path = path;
        Exists = exists;
        IsSilksong = game == GameId.Silksong;
        this.loc = loc;
        this.snapshot = snapshot;
    }

    internal void Read(string json, GameId game)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("playerData", out var player) || player.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing playerData");
        Area = SaveArea.Resolve(game, player);
        if (IsSilksong)
        {
            ShellShards = SaveArea.Text(player, "ShellShards");
            var crest = SaveArea.Text(player, "CurrentCrestID").ToLowerInvariant() switch
            {
                "hunter" => "0000_hunter", "hunter_v3" => "0001_hunter_v3", "cursed" => "0002_cursed",
                "hunter_v2" => "0003_hunter_v2", "reaper" => "0004_reaper", "shaman" => "0005_shaman",
                "architect" => "0006_architect", "warrior" => "0007_warrior", "wanderer" => "0008_wanderer",
                "witch" => "0009_witch", _ => null
            };
            if (crest is not null)
                CrestSprite = "Select_Game_Crest_Spools__" + crest + (SaveArea.Text(player, "permadeathMode") is "1" or "2" ? "_SS" : "");
        }
        if (int.TryParse(SaveArea.Text(player, "maxHealth"), out var health) && health >= 0) Health = health;
        Money = SaveArea.Text(player, "geo");
        if (double.TryParse(SaveArea.Text(player, "playTime"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds - 1)
        {
            var minutes = (long)(seconds / 60);
            Time = $"{minutes / 60}:{minutes % 60:00}";
        }
    }
    internal void MarkUnreadable() => Unreadable = true;
    internal void Relocalize()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(ActionHint));
    }
}

public sealed record SaveProfileOption(string Prefix, string Name);

public sealed partial class SaveGalleryViewModel : ObservableObject, IDisposable
{
    private readonly LocalizationViewModel loc;
    private readonly InstanceRecord instance;
    private readonly CancellationTokenSource cancellation;
    private readonly string cache;
    private Dictionary<string, SaveSlotCard> files = new(StringComparer.OrdinalIgnoreCase);
    public string? SnapshotId { get; }
    internal InstanceRecord Instance => instance;
    internal string VersionRoot { get; }
    public LoadingProgress Progress { get; } = new();
    public Task Loading { get; private set; } = Task.CompletedTask;
    [ObservableProperty] public partial bool IsLoading { get; private set; } = true;
    [ObservableProperty] public partial string? LoadError { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SaveSlotCard> Cards { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<SaveProfileOption> Profiles { get; private set; } = [];
    [ObservableProperty] public partial SaveProfileOption? SelectedProfile { get; set; }
    public bool HasMultipleProfiles => Profiles.Count > 1;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveCard))]
    public partial string? LastSlot { get; set; }
    public SaveSlotCard? ActiveCard => Cards.FirstOrDefault(c => c.Path == LastSlot);
    public int Rows => instance.GameId == GameId.Silksong ? 1 : 4;
    public int Columns => instance.GameId == GameId.Silksong ? 4 : 1;
    [ObservableProperty] public partial SaveSlotIcons Icons { get; private set; }
    private bool disposed;
    private IReadOnlyDictionary<string, Bitmap> pictures = new Dictionary<string, Bitmap>();

    internal SaveGalleryViewModel(InstanceRecord instance, string versionRoot, string? snapshotId, LocalizationViewModel loc, string cache, CancellationToken token)
    {
        this.instance = instance;
        Icons = new(instance.GameId);
        VersionRoot = versionRoot;
        SnapshotId = snapshotId;
        this.loc = loc;
        this.cache = cache;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
    }

    internal Task LoadAsync(NamedSnapshotService service, string? preferredProfile) => Loading = LoadCoreAsync(service, preferredProfile, cancellation.Token);

    private async Task LoadCoreAsync(NamedSnapshotService service, string? preferredProfile, CancellationToken token)
    {
        try
        {
            Progress.Start(loc["LoadingSaveSlots"]);
            var progress = Progress.Track<(int Done, int Total)>(value => $"{value.Done} / {value.Total}");
            var (slots, prefixes) = await Task.Run(async () =>
            {
                SaveFieldCatalog.Prewarm(instance.GameId);
                var found = new Dictionary<string, SaveSlotCard>(StringComparer.OrdinalIgnoreCase);
                var inventory = service.ListSaveInventory(instance.Id, SnapshotId, token);
                var completed = 0;
                if (inventory.Slots.Count > 0) progress.Report((0, inventory.Slots.Count));
                var loaded = await Task.WhenAll(inventory.Slots.Select(async path =>
                {
                    token.ThrowIfCancellationRequested();
                    var name = path.Replace('\\', '/');
                    var card = new SaveSlotCard(System.IO.Path.GetFileName(name)[4] - '0', name, true, instance.GameId, loc, SnapshotId is not null);
                    try { card.Read(await service.DecryptSaveAsync(instance.Id, SnapshotId, path, token), instance.GameId); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or CryptographicException or JsonException or InvalidDataException or InvalidOperationException or System.Text.DecoderFallbackException)
                    { card.MarkUnreadable(); }
                    progress.Report((Interlocked.Increment(ref completed), inventory.Slots.Count));
                    return (name, card);
                }));
                foreach (var (name, card) in loaded) found[name] = card;
                return (found, inventory.Profiles);
            }, token);
            token.ThrowIfCancellationRequested();
            files = slots;
            Profiles = prefixes.Select(p => new SaveProfileOption(p, ProfileName(p))).ToArray();
            OnPropertyChanged(nameof(HasMultipleProfiles));
            SelectedProfile = Profiles.FirstOrDefault(p => p.Prefix == preferredProfile) ??
                Profiles.FirstOrDefault(p => slots.Keys.Any(path => path[..(path.LastIndexOf('/') + 1)] == p.Prefix)) ?? Profiles[0];
            IsLoading = false;
            Progress.Start(string.Empty);
            if (slots.Count == 0) return;
            var silk = instance.GameId == GameId.Silksong;
            var mask = silk ? "Hornet_Game_Select_UI_0000_5" : "select_game_HUD_0001_health";
            var soul = silk ? null : "select_game_HUD_0002_health_frame";
            var currency = silk ? "Hornet_Game_Select_UI_0002_3" : "select_game_HUD_coin_v020004";
            var shards = silk ? "Hornet_Game_Select_UI_0001_4" : null;
            var names = slots.Values.Select(c => c.Area?.Sprite).Concat(slots.Values.Select(c => c.CrestSprite))
                .Concat([mask, soul, currency, shards]).OfType<string>().Distinct().ToArray();
            var paths = await LocalSaveArtwork.ReadAsync(instance, cache, names, token);
            var decoded = await Task.Run(() => LoadPictures(paths, token), token);
            if (token.IsCancellationRequested) foreach (var image in decoded.Values) image.Dispose();
            token.ThrowIfCancellationRequested();
            pictures = decoded;
            Bitmap? Picture(string? name) => name is not null ? pictures.GetValueOrDefault(name) : null;
            Icons = new(instance.GameId, Picture(mask), Picture(soul), Picture(currency), Picture(shards));
            foreach (var card in slots.Values)
            {
                card.Artwork = Picture(card.Area?.Sprite);
                card.Crest = Picture(card.CrestSprite);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { if (!token.IsCancellationRequested) LoadError = loc.ErrorMessageFor(e); }
        finally { if (!token.IsCancellationRequested) IsLoading = false; }
    }

    private static IReadOnlyDictionary<string, Bitmap> LoadPictures(IReadOnlyDictionary<string, string> paths, CancellationToken token)
    {
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, Bitmap>(StringComparer.Ordinal);
        Parallel.ForEach(
            paths,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8) },
            (entry, state) =>
            {
                if (token.IsCancellationRequested)
                {
                    state.Stop();
                    return;
                }
                try { result[entry.Key] = new Bitmap(entry.Value); }
                catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException)
                {
                    // Discard an incomplete local cache entry so the next visit can rebuild it.
                    try { File.Delete(entry.Value); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            });
        return result;
    }

    private string ProfileName(string prefix) => prefix switch
    {
        "" => loc["SaveLocalProfile"], "default/" => loc["SaveDefaultProfile"], _ => "Steam · " + prefix.TrimEnd('/')
    };

    partial void OnSelectedProfileChanged(SaveProfileOption? value)
    {
        if (value is null) return;
        Cards = Enumerable.Range(1, 4).Select(number =>
        {
            var path = $"{value.Prefix}user{number}.dat";
            return files.TryGetValue(path, out var c) ? c : new SaveSlotCard(number, path, false, instance.GameId, loc, SnapshotId is not null);
        }).ToArray();
        OnPropertyChanged(nameof(ActiveCard));
    }

    internal void RefreshLanguage()
    {
        foreach (var c in files.Values.Concat(Cards).Distinct()) c.Relocalize();
        var prefix = SelectedProfile?.Prefix;
        Profiles = Profiles.Select(p => new SaveProfileOption(p.Prefix, ProfileName(p.Prefix))).ToArray();
        SelectedProfile = Profiles.FirstOrDefault(p => p.Prefix == prefix);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancellation.Cancel();
        cancellation.Dispose();
        foreach (var card in files.Values) card.Artwork = card.Crest = null;
        Icons = new(instance.GameId);
        foreach (var picture in pictures.Values) picture.Dispose();
    }
}
