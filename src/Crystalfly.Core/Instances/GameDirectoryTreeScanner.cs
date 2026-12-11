using System.Collections.Concurrent;
using System.IO.Enumeration;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Instances;

public sealed class GameDirectoryTreeScanner
{
    private const int DefaultMaxDepth = 8;

    private readonly Func<IEnumerable<string>> getRoots;
    private readonly Func<string, GameDirectoryIntegrityReport> inspect;
    private readonly int maxDepth;

    public GameDirectoryTreeScanner(int? maxDepth = null)
        : this(GetDriveRoots, path => GameDirectoryIntegrityChecker.Inspect(path), maxDepth)
    {
    }

    internal GameDirectoryTreeScanner(
        Func<IEnumerable<string>> getRoots,
        Func<string, GameDirectoryIntegrityReport> inspect,
        int? maxDepth = null)
    {
        ArgumentNullException.ThrowIfNull(getRoots);
        ArgumentNullException.ThrowIfNull(inspect);
        if (maxDepth is < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Max depth must be at least 1.");
        }
        this.getRoots = getRoots;
        this.inspect = inspect;
        this.maxDepth = maxDepth ?? DefaultMaxDepth;
    }

    public Task<GameDirectoryScanResult> ScanAllDrivesAsync(
        CancellationToken cancellationToken = default,
        IProgress<int>? progress = null) =>
        Task.Run(() => ScanAllDrives(cancellationToken, progress), cancellationToken);

    private GameDirectoryScanResult ScanAllDrives(
        CancellationToken cancellationToken,
        IProgress<int>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var roots = getRoots().Where(static root => !string.IsNullOrWhiteSpace(root)).ToArray();
        var candidates = new ConcurrentBag<GameDirectoryCandidate>();
        var skipped = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var seen = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        var visited = 0;

        if (roots.Length <= 1)
        {
            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScanRoot(root, candidates, skipped, seen, cancellationToken, progress, ref visited);
            }
        }
        else
        {
            Parallel.ForEach(
                roots,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(roots.Length, 2, 4),
                    CancellationToken = cancellationToken
                },
                root => ScanRoot(root, candidates, skipped, seen, cancellationToken, progress, ref visited));
        }

        return new GameDirectoryScanResult
        {
            RootPath = string.Empty,
            Candidates = candidates
                .OrderBy(candidate => candidate.Path, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            SkippedPaths = skipped.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    private void ScanRoot(
        string root,
        ConcurrentBag<GameDirectoryCandidate> candidates,
        ConcurrentDictionary<string, byte> skipped,
        ConcurrentDictionary<string, byte> seen,
        CancellationToken cancellationToken,
        IProgress<int>? progress,
        ref int visited)
    {
        string fullRoot;
        try
        {
            fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            skipped.TryAdd(root, 0);
            return;
        }

        try
        {
            InstanceDirectory.RejectReparseAncestors(fullRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            skipped.TryAdd(fullRoot, 0);
            return;
        }

        var enumOptions = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false
        };
        var pending = new Stack<(string Path, int Depth)>();
        pending.Push((fullRoot, 1));
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (path, depth) = pending.Pop();
            var count = Interlocked.Increment(ref visited);
            if (count % 250 == 0)
            {
                progress?.Report(count);
            }
            if (!seen.TryAdd(path, 0))
            {
                continue;
            }
            if (IsMetadataDirectory(path))
            {
                continue;
            }

            // Enumerate direct child directories once to simultaneously perform the fast
            // game-data pre-check and collect non-reparse child directories for DFS.
            bool preCheck = false;
            List<string>? nextChildren = null;
            if (depth < maxDepth)
            {
                try
                {
                    var children = new FileSystemEnumerable<(string FullPath, string Name, FileAttributes Attributes)>(
                        path,
                        static (ref FileSystemEntry entry) =>
                            (entry.ToFullPath(), entry.FileName.ToString(), entry.Attributes),
                        enumOptions)
                    {
                        ShouldIncludePredicate = static (ref FileSystemEntry entry) => entry.IsDirectory
                    };
                    nextChildren = [];
                    foreach (var (childPath, childName, attributes) in children)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            skipped.TryAdd(childPath, 0);
                            continue;
                        }
                        if (!preCheck && IsGameDataDirectoryName(childName))
                        {
                            preCheck = true;
                        }
                        nextChildren.Add(childPath);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
                {
                    skipped.TryAdd(path, 0);
                    continue;
                }
            }
            else
            {
                try
                {
                    for (var i = 0; i < GameDefinition.All.Count; i++)
                    {
                        if (Directory.Exists(Path.Combine(path, GameDefinition.All[i].DataDirectoryName)))
                        {
                            preCheck = true;
                            break;
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    skipped.TryAdd(path, 0);
                    continue;
                }
            }

            if (preCheck)
            {
                GameDirectoryIntegrityReport report;
                try
                {
                    report = inspect(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    skipped.TryAdd(path, 0);
                    continue;
                }
                if (report.IsValid)
                {
                    var displayName = Path.GetFileName(path);
                    candidates.Add(new GameDirectoryCandidate
                    {
                        Path = path,
                        DisplayName = string.IsNullOrWhiteSpace(displayName) ? path : displayName,
                        Source = SharedGameContentStore.IsSteamDirectory(path) ? GameDirectorySourceKind.Steam : GameDirectorySourceKind.Custom
                    });
                    // A game root is a leaf; do not descend into a found game.
                    continue;
                }
                if (!report.DirectoryExists || report.IsReparsePoint)
                {
                    skipped.TryAdd(path, 0);
                    continue;
                }
            }

            if (nextChildren is not null)
            {
                for (var i = 0; i < nextChildren.Count; i++)
                {
                    pending.Push((nextChildren[i], depth + 1));
                }
            }
        }
    }

    private static bool IsGameDataDirectoryName(string name)
    {
        for (var i = 0; i < GameDefinition.All.Count; i++)
        {
            if (string.Equals(name, GameDefinition.All[i].DataDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsMetadataDirectory(string path) =>
        string.Equals(Path.GetFileName(path), ".crystalfly", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> GetDriveRoots()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is DriveType.CDRom or DriveType.Network || !drive.IsReady)
            {
                continue;
            }
            yield return drive.RootDirectory.FullName;
        }
    }
}
