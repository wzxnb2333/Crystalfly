using System.Runtime.InteropServices;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using AssetsTools.NET.Texture;
using Crystalfly.Core.Instances;
using SkiaSharp;

namespace Crystalfly.App.Appearance;

internal static class UnityArtworkReader
{
    private sealed record SpriteRegion(string Name, long TextureId, AssetTypeValueField? Render);

    // The caller owns the returned bitmaps. Texture pixels are decoded once per atlas.
    public static IReadOnlyDictionary<string, SKBitmap> Read(
        string sourcePath, IEnumerable<string> names, CancellationToken token, bool includeTextures = true)
    {
        var missing = names.ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
        if (missing.Count == 0) return result;

        var manager = new AssetsManager();
        try
        {
            token.ThrowIfCancellationRequested();
            InstanceDirectory.RejectReparseAncestors(sourcePath);
            var bundle = sourcePath.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase);
            var file = bundle
                ? manager.LoadAssetsFileFromBundle(manager.LoadBundleFile(sourcePath), 0)
                : manager.LoadAssetsFile(sourcePath, false);
            using var schema = typeof(UnityArtworkReader).Assembly.GetManifestResourceStream("Crystalfly.SaveArt.ClassDatabase")!;
            manager.LoadClassPackage(schema);
            LoadSchema(manager, file);
            var atlases = new Dictionary<long, AssetTypeValueField>();
            var regions = new List<SpriteRegion>();
            foreach (var info in file.file.GetAssetsOfType(AssetClassID.Sprite))
            {
                token.ThrowIfCancellationRequested();
                var name = AssetHelper.GetAssetNameFast(file.file, manager.ClassDatabase, info);
                if (!missing.Contains(name)) continue;
                var sprite = manager.GetBaseField(file, info);
                var render = SpriteRender(manager, file, sprite, atlases);
                if (render is null) continue;
                var textureId = LocalId(render["texture"]);
                if (textureId == 0) continue;
                regions.Add(new(name, textureId, render));
                missing.Remove(name);
                if (missing.Count == 0) break;
            }
            if (includeTextures && missing.Count > 0)
            {
                foreach (var info in file.file.GetAssetsOfType(AssetClassID.Texture2D))
                {
                    token.ThrowIfCancellationRequested();
                    var name = AssetHelper.GetAssetNameFast(file.file, manager.ClassDatabase, info);
                    if (missing.Remove(name)) regions.Add(new(name, info.PathId, null));
                    if (missing.Count == 0) break;
                }
            }

            foreach (var group in regions.GroupBy(region => region.TextureId))
            {
                token.ThrowIfCancellationRequested();
                var texture = TextureFile.ReadTextureFile(manager.GetBaseField(file, group.Key));
                if (texture.m_Width is <= 0 or > 8192 || texture.m_Height is <= 0 or > 8192) continue;
                var stream = texture.m_StreamData.path;
                if (!string.IsNullOrEmpty(stream))
                {
                    if (bundle)
                    {
                        if (!stream.StartsWith("archive:/", StringComparison.Ordinal) || stream.Contains("..", StringComparison.Ordinal)) continue;
                    }
                    else
                    {
                        if (stream != Path.GetFileName(stream) || stream.Contains(':')) continue;
                        InstanceDirectory.RejectReparseAncestors(Path.Combine(Path.GetDirectoryName(sourcePath)!, stream));
                    }
                }
                var pixels = texture.DecodeTextureRaw(texture.FillPictureData(file), false);
                if (pixels is null || pixels.Length < texture.m_Width * texture.m_Height * 4) continue;
                foreach (var region in group)
                {
                    var bitmap = Crop(region.Render, pixels, texture.m_Width, texture.m_Height, token);
                    if (bitmap is not null) result.Add(region.Name, bitmap);
                }
            }
            return result;
        }
        catch
        {
            foreach (var bitmap in result.Values) bitmap.Dispose();
            throw;
        }
        finally
        {
            manager.UnloadAll(true);
        }
    }

    private static SKBitmap? Crop(
        AssetTypeValueField? render, byte[] pixels, int textureWidth, int textureHeight, CancellationToken token)
    {
        var rect = render?["textureRect"];
        var x = (int)(rect?["x"].AsFloat ?? 0);
        var y = (int)(rect?["y"].AsFloat ?? 0);
        var width = (int)(rect?["width"].AsFloat ?? textureWidth);
        var height = (int)(rect?["height"].AsFloat ?? textureHeight);
        if (render is not null && (width > 4096 || height > 4096)) return null;
        if (width <= 0 || height <= 0 || x < 0 || y < 0 || x > textureWidth - width || y > textureHeight - height) return null;
        var settings = render?["settingsRaw"].AsUInt ?? 0;
        var rotation = (settings & 1) == 0 ? 0 : (int)(settings >> 2) & 15;
        if (rotation > 4) return null;
        var outputWidth = rotation == 4 ? height : width;
        var outputHeight = rotation == 4 ? width : height;
        var cropped = new byte[checked(width * height * 4)];
        for (var row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            if (rotation is 0 or 2)
            {
                var dy = rotation == 2 ? row : height - 1 - row;
                Buffer.BlockCopy(pixels, ((y + row) * textureWidth + x) * 4, cropped, dy * width * 4, width * 4);
                continue;
            }
            for (var col = 0; col < width; col++)
            {
                var dx = rotation == 4 ? height - 1 - row : width - 1 - col;
                var dy = rotation switch { 3 => row, 4 => width - 1 - col, _ => height - 1 - row };
                Buffer.BlockCopy(pixels, ((y + row) * textureWidth + x + col) * 4, cropped, (dy * outputWidth + dx) * 4, 4);
            }
        }
        var bitmap = new SKBitmap(new SKImageInfo(outputWidth, outputHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(cropped, 0, bitmap.GetPixels(), cropped.Length);
        return bitmap;
    }

    internal static AssetTypeValueField? SpriteRender(AssetsManager manager, AssetsFileInstance file,
        AssetTypeValueField sprite, Dictionary<long, AssetTypeValueField> atlases)
    {
        var atlasId = LocalId(sprite["m_SpriteAtlas"]);
        if (atlasId == 0) return sprite["m_RD"];
        if (!atlases.TryGetValue(atlasId, out var atlas))
        {
            atlas = manager.GetBaseField(file, atlasId);
            atlases.Add(atlasId, atlas);
        }
        var key = sprite["m_RenderDataKey"];
        var entry = atlas["m_RenderDataMap"]["Array"].Children.FirstOrDefault(e => SameKey(e["first"], key));
        return entry?["second"];
    }

    internal static void LoadSchema(AssetsManager manager, AssetsFileInstance file)
    {
        var version = file.file.Metadata.UnityVersion;
        manager.LoadClassDatabaseFromPackage(string.IsNullOrEmpty(version) || version == "0.0.0" ? "6000.0.50f1" : version);
    }

    private static long LocalId(AssetTypeValueField field) =>
        field.IsDummy || field["m_FileID"].AsInt != 0 ? 0 : field["m_PathID"].AsLong;

    private static bool SameKey(AssetTypeValueField a, AssetTypeValueField b) =>
        a["second"].AsLong == b["second"].AsLong &&
        a["first"].Children.Select(field => field.AsUInt).SequenceEqual(b["first"].Children.Select(field => field.AsUInt));
}
