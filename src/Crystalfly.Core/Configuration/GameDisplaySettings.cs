using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Configuration;

public enum GameWindowMode { Borderless, Fullscreen, Windowed }
public enum GameFrameRateMode { Limited, Unlimited, VSync }

public sealed record GameDisplaySettings
{
    public bool Enabled { get; init; }
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public GameWindowMode WindowMode { get; init; } = GameWindowMode.Borderless;
    public GameFrameRateMode FrameRateMode { get; init; } = GameFrameRateMode.VSync;
    public int FrameRateLimit { get; init; } = 60;

    public void Validate(GameId gameId)
    {
        _ = GameDefinition.Get(gameId);
        if (!Enabled) return;
        if (Width is < 64 or > 16384 || Height is < 64 or > 16384
            || !Enum.IsDefined(WindowMode) || !Enum.IsDefined(FrameRateMode)
            || FrameRateMode == GameFrameRateMode.Limited && (FrameRateLimit is < 1 or > 10000
                || gameId == GameId.Silksong && FrameRateLimit is not (30 or 60 or 120)))
            throw new InvalidDataException("Invalid game display settings.");
    }

    public void AddLaunchArguments(ProcessStartInfo startInfo, GameId gameId)
    {
        Validate(gameId);
        if (!Enabled) return;
        startInfo.ArgumentList.Add("-screen-width");
        startInfo.ArgumentList.Add(Width.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-screen-height");
        startInfo.ArgumentList.Add(Height.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-screen-fullscreen");
        startInfo.ArgumentList.Add(WindowMode == GameWindowMode.Windowed ? "0" : "1");
        if (WindowMode != GameWindowMode.Windowed)
        {
            startInfo.ArgumentList.Add("-window-mode");
            startInfo.ArgumentList.Add(WindowMode == GameWindowMode.Fullscreen ? "exclusive" : "borderless");
        }
    }
}

public static class GameDisplaySettingsStore
{
    public static string GetPath(string instanceStateRoot) => Path.Combine(instanceStateRoot, "display-settings.json");

    public static async Task<GameDisplaySettings> LoadAsync(string path, GameId gameId, CancellationToken token = default)
    {
        var backup = path + ".bak";
        InstanceDirectory.RejectReparseAncestors(path);
        InstanceDirectory.RejectReparseAncestors(backup);
        if (!File.Exists(path) && !File.Exists(backup))
        {
            _ = GameDefinition.Get(gameId);
            return new GameDisplaySettings();
        }

        try
        {
            return await ReadProfileAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException && File.Exists(backup))
        {
            // Read precisely the same instance's backup once. Never mask a lock or permission failure.
            return await ReadProfileAsync(backup).ConfigureAwait(false);
        }

        async Task<GameDisplaySettings> ReadProfileAsync(string file)
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream);
            return DeserializeValidated(await reader.ReadToEndAsync(token).ConfigureAwait(false), gameId);
        }
    }

    // Both the launcher and editor must validate the candidate before deciding whether to try .bak.
    internal static GameDisplaySettings DeserializeValidated(string json, GameId gameId)
    {
        try
        {
            var settings = CrystalflyJson.Deserialize<GameDisplaySettings>(json);
            settings.Validate(gameId);
            return settings;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Invalid instance display settings file.", exception);
        }
    }

    public static Task SaveAsync(string path, GameDisplaySettings settings, GameId gameId, CancellationToken token = default)
    {
        settings.Validate(gameId);
        InstanceDirectory.RejectReparseAncestors(path);
        InstanceDirectory.RejectReparseAncestors(path + ".bak");
        return AtomicJsonStore.WriteAsync(path, settings, token);
    }

    public static async Task PrepareGameConfigAsync(GameDisplaySettings settings, string gameRoot,
        string savePath, GameId gameId, CancellationToken token = default)
    {
        settings.Validate(gameId);
        if (!settings.Enabled || gameId != GameId.HollowKnight || settings.FrameRateMode != GameFrameRateMode.Limited) return;
        var gameConfig = Path.Combine(gameRoot, GameDefinition.HollowKnight.DataDirectoryName, "Config.ini");
        try { await SetFrameRateAsync(gameConfig, settings.FrameRateLimit, token).ConfigureAwait(false); }
        catch (UnauthorizedAccessException)
        {
            // Hollow Knight falls back to LocalLow/AppConfig.ini when its game directory is read-only.
            await SetFrameRateAsync(Path.Combine(savePath, AppConfigService.FileName), settings.FrameRateLimit, token).ConfigureAwait(false);
        }
    }

    private static async Task SetFrameRateAsync(string path, int rate, CancellationToken token)
    {
        InstanceDirectory.RejectReparseAncestors(path);
        InstanceDirectory.RejectReparseAncestors(path + ".bak");
        var config = await AppConfigService.LoadAsync(path, token).ConfigureAwait(false);
        config.SetValue("VideoSettings", "FrameRateCap", rate.ToString(CultureInfo.InvariantCulture));
        await AppConfigService.SaveAsync(path, config, token).ConfigureAwait(false);
    }
}
