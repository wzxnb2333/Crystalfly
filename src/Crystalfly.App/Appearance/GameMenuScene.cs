using System.IO.Compression;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Appearance;

public sealed partial class GameMenuScene : IDisposable
{
    internal static readonly string[] LayerFiles = ["background.png", "light.png", "particle.png", "mist.png", "foreground.png"];
    private readonly Dictionary<string, Bitmap> layers = new(StringComparer.Ordinal);

    private GameMenuScene(GameId game, string cachePath)
    {
        Game = game;
        CachePath = cachePath;
    }

    internal Lock RenderLock { get; } = new();
    internal bool IsDisposed => layers.Count == 0;
    internal GameId Game { get; }
    internal string CachePath { get; }
    internal Bitmap Background => layers["background.png"];
    internal Bitmap? Light => layers.GetValueOrDefault("light.png");
    internal Bitmap? Particle => layers.GetValueOrDefault("particle.png");
    internal Bitmap? Mist => layers.GetValueOrDefault("mist.png");
    internal Bitmap? Foreground => layers.GetValueOrDefault("foreground.png");

    internal static GameMenuScene Load(GameId game, string path, string cachePath)
    {
        var scene = new GameMenuScene(game, cachePath);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            foreach (var name in LayerFiles)
            {
                if (archive.GetEntry(name) is not { } entry) continue;
                if (entry.Length is <= 0 or > 32 * 1024 * 1024) throw new InvalidDataException("Invalid menu layer size.");
                using var stream = entry.Open();
                // Skia's PNG decoder seeks within the input. Zip entry streams cannot seek.
                using var png = new MemoryStream(checked((int)entry.Length));
                stream.CopyTo(png);
                png.Position = 0;
                scene.layers.Add(name, new Bitmap(png));
            }
            if (!scene.layers.ContainsKey("background.png")) throw new InvalidDataException("Missing menu background.");
            return scene;
        }
        catch
        {
            scene.Dispose();
            throw;
        }
    }

    internal static GameMenuScene LoadBundled(GameId game, string assetDirectoryUri, CancellationToken token)
    {
        var scene = new GameMenuScene(game, assetDirectoryUri);
        try
        {
            foreach (var name in LayerFiles)
            {
                token.ThrowIfCancellationRequested();
                var uri = ResolveBundledLayerUri(assetDirectoryUri, name);
                if (uri is null) continue;
                using var stream = AssetLoader.Open(uri);
                scene.layers.Add(name, new Bitmap(stream));
            }
            if (!scene.layers.ContainsKey("background.png")) throw new InvalidDataException("Missing menu background.");
            return scene;
        }
        catch
        {
            scene.Dispose();
            throw;
        }
    }

    private static Uri? ResolveBundledLayerUri(string assetDirectoryUri, string layerFileName)
    {
        var pngUri = new Uri($"{assetDirectoryUri}{layerFileName}", UriKind.Absolute);
        if (AssetLoader.Exists(pngUri)) return pngUri;
        var webpUri = new Uri($"{assetDirectoryUri}{Path.ChangeExtension(layerFileName, ".webp")}", UriKind.Absolute);
        return AssetLoader.Exists(webpUri) ? webpUri : null;
    }

    public void Dispose()
    {
        lock (RenderLock)
        {
            foreach (var bitmap in layers.Values) bitmap.Dispose();
            layers.Clear();
        }
    }
}
