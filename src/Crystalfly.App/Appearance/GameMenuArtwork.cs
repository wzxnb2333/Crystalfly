using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Appearance;

internal static class GameMenuArtwork
{
    internal static GameId? GameFor(UiTheme theme) => theme switch
    {
        UiTheme.HollowKnight => GameId.HollowKnight,
        UiTheme.Silksong => GameId.Silksong,
        _ => null
    };

    internal static string[] SearchRoots(CrystalflySettings settings, InstanceRecord? selected, GameId game)
    {
        var roots = new List<string?>();
        if (selected?.GameId == game) roots.Add(selected.RootPath);
        if (settings.SelectedGameId == game) roots.Add(settings.VersionRoot);
        roots.AddRange(settings.GameWorkspaces.Where(item => item.GameId == game).Select(item => item.VersionRoot));
        roots.AddRange(settings.GameDirectories.Where(item => item.GameId == game).Select(item => item.Path));
        return roots.OfType<string>().Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<GameMenuScene?> LoadAsync(
        GameId game, string[] roots, string cache, GameMenuScene? current, CancellationToken token)
    {
        var scanner = new GameDirectoryScanner();
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            token.ThrowIfCancellationRequested();
            GameDirectoryScanResult scan;
            try
            {
                scan = await scanner.ScanAsync(root, token).ConfigureAwait(false);
            }
            catch (Exception e) when (IsArtworkFailure(e))
            {
                continue;
            }
            foreach (var candidate in scan.Candidates)
            {
                if (!attempted.Add(candidate.Path)) continue;
                try
                {
                    if (GameDefinition.Detect(candidate.Path)?.Id != game) continue;
                    var data = Path.Combine(candidate.Path, GameDefinition.Get(game).DataDirectoryName);
                    var scene = await Task.Run(() => ReadInstallation(game, data, cache, current, token), token).ConfigureAwait(false);
                    if (scene is not null) return scene;
                }
                catch (Exception e) when (IsArtworkFailure(e))
                {
                    System.Diagnostics.Trace.WriteLine($"Menu artwork: {game}: {e.Message}");
                }
            }
        }
        return null;
    }

    private static GameMenuScene? ReadInstallation(
        GameId game, string data, string cache, GameMenuScene? current, CancellationToken token)
    {
        var sources = game == GameId.HollowKnight
            ? HollowKnightMenuArtwork.SourceFiles(data)
            : SilksongMenuArtwork.SourceFiles(data);
        var files = sources.Append(Path.Combine(data, "globalgamemanagers")).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var fingerprint = Fingerprint(files, token);
        var destination = Path.Combine(cache, $"{game}-{fingerprint}.zip");
        if (current?.CachePath == destination && File.Exists(destination)) return current;
        InstanceDirectory.RejectReparseAncestors(destination);
        if (File.Exists(destination))
        {
            try { return GameMenuScene.Load(game, destination, destination); }
            catch (Exception e) when (IsArtworkFailure(e))
            {
                System.Diagnostics.Trace.WriteLine($"Rebuilding menu artwork cache: {e.Message}");
            }
        }

        Directory.CreateDirectory(cache);
        var staging = Directory.CreateDirectory(Path.Combine(cache, Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var rendered = game == GameId.HollowKnight
                ? HollowKnightMenuArtwork.Render(data, staging, token)
                : SilksongMenuArtwork.Render(data, staging, token);
            if (!rendered || fingerprint != Fingerprint(files, token)) return null;
            var packed = Path.Combine(staging, "scene.zip");
            using (var archive = ZipFile.Open(packed, ZipArchiveMode.Create))
            {
                foreach (var name in GameMenuScene.LayerFiles)
                {
                    token.ThrowIfCancellationRequested();
                    var layer = Path.Combine(staging, name);
                    if (File.Exists(layer)) archive.CreateEntryFromFile(layer, name, CompressionLevel.NoCompression);
                }
            }
            var scene = GameMenuScene.Load(game, packed, destination);
            try
            {
                token.ThrowIfCancellationRequested();
                File.Move(packed, destination, overwrite: true);
                return scene;
            }
            catch
            {
                scene.Dispose();
                throw;
            }
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static string Fingerprint(string[] paths, CancellationToken token)
    {
        var signature = new StringBuilder("default-menu-v1");
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            InstanceDirectory.RejectReparseAncestors(path);
            var file = new FileInfo(path);
            signature.Append('|').Append(file.FullName).Append('|').Append(file.Exists ? file.Length : -1)
                .Append('|').Append(file.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature.ToString())));
    }

    // Game versions and mods can use Unity formats that this optional reader cannot decode.
    internal static bool IsArtworkFailure(Exception error) =>
        error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException);
}
