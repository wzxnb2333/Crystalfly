using System.Security.Cryptography;
using System.Text;
using Crystalfly.App.Appearance;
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
            var bitmaps = UnityArtworkReader.Read(path, missing.Keys, token, includeTextures: false);
            try
            {
                foreach (var (name, bitmap) in bitmaps)
                {
                    token.ThrowIfCancellationRequested();
                    var output = missing[name];
                    var temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using var image = SKImage.FromBitmap(bitmap);
                        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                        using (var destination = File.Create(temp)) encoded.SaveTo(destination);
                        token.ThrowIfCancellationRequested();
                        File.Move(temp, output, true);
                        result[name] = output;
                    }
                    finally { File.Delete(temp); }
                }
            }
            finally
            {
                foreach (var bitmap in bitmaps.Values) bitmap.Dispose();
            }
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException or AccessViolationException))
        {
            System.Diagnostics.Trace.WriteLine($"Save artwork: {Path.GetFileName(path)}: {e.Message}");
        }
    }
}
