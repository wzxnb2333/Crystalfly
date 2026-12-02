using System.Security.Cryptography;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using Crystalfly.Core.Models;
using SkiaSharp;

namespace Crystalfly.App.Services.SaveArt;

// The class database is Unity serialization metadata, from nesrak1/UABEA
// ReleaseFiles/classdata.tpk at 5adb448deeefa1b88881f1fa44243009b352db3a.
// Game textures are read only from the selected installation.
internal static class LocalSaveArtwork
{
    private static readonly SemaphoreSlim DecodeGate = new(1);
    private const string SilkAtlas = "StreamingAssets/aa/StandaloneWindows64/atlases_assets_assets/sprites/_atlases";
    private sealed record SpriteCrop(string Name, string Destination, AssetTypeValueField Render, long TextureId);

    public static async Task<IReadOnlyDictionary<string, string>> ReadAsync(
        InstanceRecord instance, string cache, IEnumerable<string> sprites, CancellationToken token)
    {
        var names = sprites.Distinct(StringComparer.Ordinal).ToArray();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (names.Length == 0) return result;
        await DecodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var data = Path.Combine(instance.RootPath, GameDefinition.Get(instance.GameId).DataDirectoryName);
                string[] sources = instance.GameId == GameId.HollowKnight ? [Path.Combine(data, "resources.assets")]
                    : [Path.Combine(data, SilkAtlas, "area_art.spriteatlas.bundle"), Path.Combine(data, SilkAtlas, "areaartpatch.spriteatlas.bundle")];
                foreach (var file in sources)
                {
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(file)) continue;
                    ReadSource(file, instance.BuildId, cache, names, result, token);
                    if (result.Count == names.Length) break;
                }
            }, token).ConfigureAwait(false);
        }
        finally { DecodeGate.Release(); }
        return result;
    }

    private static void ReadSource(string path, string buildId, string cache, string[] names, Dictionary<string, string> result, CancellationToken token)
    {
        // Art is optional, including when a modded installation has an unsupported Unity format.
        var manager = new AssetsManager();
        try
        {
            var file = new FileInfo(path);
            var streamed = new FileInfo(path + ".resS");
            var stamp = $"v1|{buildId}|{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|{(streamed.Exists ? streamed.Length : 0)}|{streamed.LastWriteTimeUtc.Ticks}";
            Directory.CreateDirectory(cache);
            var missing = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in names.Where(n => !result.ContainsKey(n)))
            {
                var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp + "|" + name)));
                var output = Path.Combine(cache, id + ".png");
                if (File.Exists(output)) result[name] = output;
                else missing[name] = output;
            }
            if (missing.Count == 0) return;
            var bundle = path.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase);
            var instance = bundle
                ? manager.LoadAssetsFileFromBundle(manager.LoadBundleFile(path), 0)
                : manager.LoadAssetsFile(path);
            using var schema = typeof(LocalSaveArtwork).Assembly.GetManifestResourceStream("Crystalfly.SaveArt.ClassDatabase")!;
            manager.LoadClassPackage(schema);
            var unityVersion = instance.file.Metadata.UnityVersion;
            manager.LoadClassDatabaseFromPackage(string.IsNullOrEmpty(unityVersion) || unityVersion == "0.0.0" ? "6000.0.50f1" : unityVersion);
            var atlases = new Dictionary<long, AssetTypeValueField>();
            var crops = new List<SpriteCrop>();
            foreach (var info in instance.file.GetAssetsOfType(AssetClassID.Sprite))
            {
                token.ThrowIfCancellationRequested();
                var name = AssetHelper.GetAssetNameFast(instance.file, manager.ClassDatabase, info);
                if (!missing.TryGetValue(name, out var output)) continue;
                var sprite = manager.GetBaseField(instance, info);
                var render = sprite["m_RD"];
                var atlasId = LocalId(sprite["m_SpriteAtlas"]);
                if (atlasId != 0)
                {
                    if (!atlases.TryGetValue(atlasId, out var atlas))
                    {
                        atlas = manager.GetBaseField(instance, instance.file.GetAssetInfo(atlasId));
                        atlases.Add(atlasId, atlas);
                    }
                    var key = sprite["m_RenderDataKey"];
                    var entry = atlas["m_RenderDataMap"]["Array"].Children.FirstOrDefault(e => SameKey(e["first"], key));
                    if (entry is null) continue;
                    render = entry["second"];
                }
                var textureId = LocalId(render["texture"]);
                if (textureId == 0) continue;
                crops.Add(new(name, output, render, textureId));
                missing.Remove(name);
                if (missing.Count == 0) break;
            }
            // Several location banners and menu ornaments often occupy one large atlas.
            foreach (var group in crops.GroupBy(crop => crop.TextureId))
            {
                token.ThrowIfCancellationRequested();
                var texture = TextureFile.ReadTextureFile(manager.GetBaseField(instance, instance.file.GetAssetInfo(group.Key)));
                if (texture.m_Width is <= 0 or > 8192 || texture.m_Height is <= 0 or > 8192) continue;
                var source = texture.m_StreamData.path;
                if (!string.IsNullOrEmpty(source) && (bundle
                    ? !source.StartsWith("archive:/", StringComparison.Ordinal) || source.Contains("..", StringComparison.Ordinal)
                    : source != Path.GetFileName(source) || source.Contains(':'))) continue;
                var pixels = texture.DecodeTextureRaw(texture.FillPictureData(instance), false);
                if (pixels is null || pixels.Length < texture.m_Width * texture.m_Height * 4) continue;
                foreach (var crop in group)
                {
                    if (WriteCrop(crop, pixels, texture.m_Width, texture.m_Height, token))
                        result[crop.Name] = crop.Destination;
                }
            }
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException or AccessViolationException))
        {
            System.Diagnostics.Trace.WriteLine($"Save artwork: {Path.GetFileName(path)}: {e.Message}");
        }
        finally { manager.UnloadAll(true); }
    }

    private static bool WriteCrop(SpriteCrop sprite, byte[] pixels, int textureWidth, int textureHeight, CancellationToken token)
    {
        var rect = sprite.Render["textureRect"];
        var x = (int)rect["x"].AsFloat;
        var y = (int)rect["y"].AsFloat;
        var w = (int)rect["width"].AsFloat;
        var h = (int)rect["height"].AsFloat;
        if (w is <= 0 or > 4096 || h is <= 0 or > 4096 || x < 0 || y < 0 || x > textureWidth - w || y > textureHeight - h) return false;
        var settings = sprite.Render["settingsRaw"].AsUInt;
        var rotation = (settings & 1) == 0 ? 0 : (int)(settings >> 2) & 15;
        if (rotation > 4) return false;
        var outputWidth = rotation == 4 ? h : w;
        var outputHeight = rotation == 4 ? w : h;
        var crop = new byte[checked(w * h * 4)];
        for (var row = 0; row < h; row++)
        {
            token.ThrowIfCancellationRequested();
            if (rotation is 0 or 2)
            {
                var dy = rotation == 2 ? row : h - 1 - row;
                Buffer.BlockCopy(pixels, ((y + row) * textureWidth + x) * 4, crop, dy * w * 4, w * 4);
                continue;
            }
            for (var col = 0; col < w; col++)
            {
                var dx = rotation == 4 ? h - 1 - row : w - 1 - col;
                var dy = rotation switch { 3 => row, 4 => w - 1 - col, _ => h - 1 - row };
                Buffer.BlockCopy(pixels, ((y + row) * textureWidth + x + col) * 4, crop, (dy * outputWidth + dx) * 4, 4);
            }
        }
        var temp = sprite.Destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using var image = SKImage.FromPixelCopy(new SKImageInfo(outputWidth, outputHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul), crop);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            using (var destination = File.Create(temp)) encoded.SaveTo(destination);
            token.ThrowIfCancellationRequested();
            File.Move(temp, sprite.Destination, true);
            return true;
        }
        finally { File.Delete(temp); }
    }

    private static long LocalId(AssetTypeValueField field) => field.IsDummy || field["m_FileID"].AsInt != 0 ? 0 : field["m_PathID"].AsLong;

    private static bool SameKey(AssetTypeValueField a, AssetTypeValueField b) =>
        a["second"].AsLong == b["second"].AsLong &&
        a["first"].Children.Select(field => field.AsUInt).SequenceEqual(b["first"].Children.Select(field => field.AsUInt));
}
