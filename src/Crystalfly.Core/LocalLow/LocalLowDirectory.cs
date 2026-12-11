using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace Crystalfly.Core.LocalLow;

internal static class LocalLowDirectory
{
    internal static async Task MoveAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(sourcePath, destinationPath);
                return;
            }
            catch (IOException exception) when (OperatingSystem.IsWindows() && attempt < 20
                && (uint)exception.HResult is 0x80070005 or 0x80070020 or 0x80070021)
            {
                // A short-lived reader of a child file can deny a directory rename on Windows.
                // Keep the verified staging data intact and bound the wait for persistent failures.
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    public static async Task CopyAsync(
        string sourceRoot,
        string destinationRoot,
        bool includeLogs,
        CancellationToken cancellationToken)
    {
        sourceRoot = ExistingDirectory(sourceRoot);
        destinationRoot = Path.GetFullPath(destinationRoot);
        if (Directory.Exists(destinationRoot) || File.Exists(destinationRoot))
        {
            throw new IOException($"Destination already exists: '{destinationRoot}'.");
        }

        Directory.CreateDirectory(destinationRoot);
        try
        {
            var entries = EnumerateTree(sourceRoot);
            foreach (var directory in entries
                .Where(entry => entry.IsDirectory)
                .OrderBy(entry => entry.RelativePath.Count(character => character == '/'))
                .ThenBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (includeLogs || !IsLogPath(directory.RelativePath, isDirectory: true))
                {
                    Directory.CreateDirectory(ResolveUnderRoot(destinationRoot, directory.RelativePath));
                }
            }

            foreach (var file in entries
                .Where(entry => !entry.IsDirectory)
                .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!includeLogs && IsLogPath(file.RelativePath, isDirectory: false))
                {
                    continue;
                }

                var destination = ResolveUnderRoot(destinationRoot, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var input = new FileStream(
                    file.Path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(
                    destination,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                await input.CopyToAsync(output, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
        }
        catch
        {
            DeleteIfExists(destinationRoot);
            throw;
        }
    }

    public static Task<string> HashAsync(
        string root,
        bool includeLogs,
        CancellationToken cancellationToken) =>
        HashCoreAsync(root, includeLogs, includeDirectories: true, cancellationToken);

    public static Task<string> HashFilesAsync(
        string root,
        bool includeLogs,
        CancellationToken cancellationToken) =>
        HashCoreAsync(root, includeLogs, includeDirectories: false, cancellationToken);

    public static IReadOnlyList<string> EnumerateRelativeFiles(string root) =>
        EnumerateTree(ExistingDirectory(root))
            .Where(entry => !entry.IsDirectory)
            .Select(entry => entry.RelativePath)
            .ToArray();

    private static async Task<string> HashCoreAsync(
        string root,
        bool includeLogs,
        bool includeDirectories,
        CancellationToken cancellationToken)
    {
        root = ExistingDirectory(root);
        RejectReparsePoint(root);
        using var directoryHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var entries = EnumerateTree(root);

        if (includeDirectories)
        {
            foreach (var directory in entries
                .Where(entry => entry.IsDirectory)
                .OrderBy(entry => entry.RelativePath, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (includeLogs || !IsLogPath(directory.RelativePath, isDirectory: true))
                {
                    Append(directoryHash, $"D\0{directory.RelativePath}\n");
                }
            }
        }

        var files = entries
            .Where(entry => !entry.IsDirectory && (includeLogs || !IsLogPath(entry.RelativePath, isDirectory: false)))
            .OrderBy(entry => entry.RelativePath, StringComparer.Ordinal)
            .ToArray();
        var fileResults = new (long Length, string Hash)[files.Length];
        if (files.Length <= 1)
        {
            for (var i = 0; i < files.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fileResults[i] = await HashSingleFileAsync(files[i].Path, cancellationToken);
            }
        }
        else
        {
            await Parallel.ForEachAsync(
                Enumerable.Range(0, files.Length),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 4),
                    CancellationToken = cancellationToken
                },
                async (index, token) =>
                {
                    fileResults[index] = await HashSingleFileAsync(files[index].Path, token);
                });
        }
        for (var i = 0; i < files.Length; i++)
        {
            var (length, fileHash) = fileResults[i];
            Append(directoryHash, $"F\0{files[i].RelativePath}\0{length}\0{fileHash}\n");
        }

        return Convert.ToHexString(directoryHash.GetHashAndReset());
    }

    private static async Task<(long Length, string Hash)> HashSingleFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
        return (length, hash);
    }

    public static void DeleteIfExists(string path)
    {
        path = Path.GetFullPath(path);
        if (!Directory.Exists(path))
        {
            return;
        }

        RejectReparsePoint(path);
        _ = EnumerateTree(path);
        Directory.Delete(path, recursive: true);
    }

    public static string ResolveUnderRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var path = Path.GetFullPath(Path.Combine(
            fullRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes its root: '{relativePath}'.");
        }
        return path;
    }

    public static bool PathEquals(string left, string right) => string.Equals(
        Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        StringComparison.OrdinalIgnoreCase);

    private static bool IsLogPath(string relativePath, bool isDirectory)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var directorySegments = isDirectory ? segments : segments[..^1];
        if (directorySegments.Any(segment => segment.Equals("logs", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        if (isDirectory || segments.Length == 0)
        {
            return false;
        }

        var fileName = segments[^1];
        return Path.GetExtension(fileName).Equals(".log", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("output_log.txt", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Player.log", StringComparison.OrdinalIgnoreCase)
            || fileName.Equals("Player-prev.log", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("ModLog.txt", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExistingDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        return Directory.Exists(fullPath)
            ? fullPath
            : throw new DirectoryNotFoundException($"Directory does not exist: '{fullPath}'.");
    }

    private static void RejectReparsePoint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"LocalLow data cannot contain reparse point '{path}'.");
        }
    }

    private static void Append(IncrementalHash hash, string value) =>
        hash.AppendData(Encoding.UTF8.GetBytes(value));

    private static IReadOnlyList<TreeEntry> EnumerateTree(string root)
    {
        var entries = new List<TreeEntry>();
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.None,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false
        };
        while (pending.Count != 0)
        {
            var directory = pending.Pop();
            var children = new FileSystemEnumerable<(string FullPath, FileAttributes Attributes)>(
                directory,
                static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes),
                options)
                .OrderByDescending(static item => item.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            foreach (var (path, attributes) in children)
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"LocalLow data cannot contain reparse point '{path}'.");
                }
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                entries.Add(new TreeEntry(
                    path,
                    Normalize(Path.GetRelativePath(root, path)),
                    isDirectory));
                if (isDirectory)
                {
                    pending.Push(path);
                }
            }
        }
        return entries;
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private sealed record TreeEntry(string Path, string RelativePath, bool IsDirectory);
}
