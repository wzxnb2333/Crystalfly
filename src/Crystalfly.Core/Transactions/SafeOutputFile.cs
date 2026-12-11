using Crystalfly.Core.Instances;

namespace Crystalfly.Core.Transactions;

/// <summary>
/// Shared destination-path validation and non-masking temporary file cleanup for
/// atomic external file exports. Prevents drive-relative paths, device prefixes,
/// bare UNC roots, directory targets, reserved names, ADS streams, un-normalized
/// managed-root containment bypasses, and reparse-point escapes.
/// </summary>
public static class SafeOutputFile
{
    public static string PrepareDestination(string destinationPath, string? forbiddenRoot = null, bool createParentDirectory = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (destinationPath.IndexOf('\0') >= 0)
        {
            throw new ArgumentException("Destination path contains a NUL character.", nameof(destinationPath));
        }

        if (destinationPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || destinationPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            || destinationPath.StartsWith("//?/", StringComparison.Ordinal)
            || destinationPath.StartsWith("//./", StringComparison.Ordinal))
        {
            throw new ArgumentException("Windows device path prefixes are not allowed.", nameof(destinationPath));
        }

        if (!Path.IsPathFullyQualified(destinationPath))
        {
            throw new ArgumentException("Destination path must be fully qualified.", nameof(destinationPath));
        }

        if (destinationPath.EndsWith(Path.DirectorySeparatorChar)
            || destinationPath.EndsWith(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Destination path must refer to a file, not a directory.", nameof(destinationPath));
        }

        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new ArgumentException("Destination path must include a parent directory and file name.", nameof(destinationPath));
        }

        var fileName = Path.GetFileName(fullPath);
        InstanceDirectory.ValidateSegmentName(fileName, nameof(destinationPath));
        if (fileName.Contains(':'))
        {
            throw new ArgumentException("Destination file name must not contain alternate data stream syntax.", nameof(destinationPath));
        }

        if (!string.IsNullOrWhiteSpace(forbiddenRoot))
        {
            var normalizedForbidden = Path.TrimEndingDirectorySeparator(Path.GetFullPath(forbiddenRoot));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(fullPath, normalizedForbidden, comparison)
                || fullPath.StartsWith(normalizedForbidden + Path.DirectorySeparatorChar, comparison))
            {
                throw new InvalidOperationException($"Destination path '{fullPath}' falls inside protected root '{normalizedForbidden}'.");
            }
        }

        InstanceDirectory.RejectReparseAncestors(fullPath);
        if (Directory.Exists(fullPath))
        {
            throw new IOException($"Destination path '{fullPath}' is an existing directory.");
        }

        if (createParentDirectory)
        {
            Directory.CreateDirectory(directory);
            InstanceDirectory.RejectReparseAncestors(fullPath);
        }
        else if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException($"Destination parent directory does not exist: '{directory}'.");
        }

        return fullPath;
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
