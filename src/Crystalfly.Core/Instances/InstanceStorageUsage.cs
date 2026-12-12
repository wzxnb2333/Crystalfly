using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Crystalfly.Core.Instances;

public sealed record InstanceStorageUsage(long AllocatedBytes, long SharedSavingsBytes, int UnreadableEntries)
{
    public int SkippedReparsePoints { get; init; }
    public bool IsPartial => UnreadableEntries > 0 || SkippedReparsePoints > 0;

    public static InstanceStorageUsage Measure(IEnumerable<string> instanceRoots,
        IEnumerable<string> auxiliaryRoots, CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var identities = new HashSet<(uint Volume, ulong File)>();
        // A directory can be reached via overlapping roots or different spellings.
        // Enumerate it once, but keep all names inside it, including A.assets and a.assets.
        var directories = new HashSet<(uint Volume, ulong File)>();
        var clusters = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        long allocated = 0, savings = 0;
        var unreadable = 0;
        var skipped = 0;
        foreach (var root in instanceRoots) Scan(root, primary: true);
        foreach (var root in auxiliaryRoots) Scan(root, primary: false);
        return new(allocated, savings, unreadable) { SkippedReparsePoints = skipped };

        void Scan(string root, bool primary)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (Path.GetDirectoryName(root) is { } parent) InstanceDirectory.RejectReparseAncestors(parent);
                try
                {
                    if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) { skipped++; return; }
                }
                catch (Exception error) when (!primary && error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Optional saves and content pools need not have been created yet.
                    return;
                }
                var volume = Path.GetPathRoot(root)!;
                if (!clusters.TryGetValue(volume, out var cluster))
                {
                    if (!GetDiskFreeSpaceW(volume, out var sectors, out var bytes, out _, out _))
                        throw new IOException("Cannot query allocation unit.", new Win32Exception());
                    clusters[volume] = cluster = checked(sectors * bytes);
                }
                var enumOptions = new EnumerationOptions
                {
                    AttributesToSkip = FileAttributes.None,
                    IgnoreInaccessible = false,
                    RecurseSubdirectories = false
                };
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.TryPop(out var directory))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
                        using var folder = CreateFileW(directory, 0, 7, 0, 3, backupSemantics | openReparsePoint, 0);
                        if (folder.IsInvalid || !GetFileInformationByHandle(folder, out var folderInfo))
                            throw new IOException("Cannot query directory identity.", new Win32Exception());
                        if ((folderInfo.Attributes & (uint)FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                        if (!directories.Add(folderInfo.Identity)) continue;
                        var entries = new FileSystemEnumerable<(string FullPath, FileAttributes Attributes)>(
                            directory,
                            static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes),
                            enumOptions);
                        foreach (var (path, attributes) in entries)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                if ((attributes & FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                                if ((attributes & FileAttributes.Directory) != 0) { pending.Push(path); continue; }
                                // Metadata-only access also works for files held open by the running game.
                                using var handle = CreateFileW(path, 0, 7, 0, 3, openReparsePoint, 0);
                                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
                                    || !GetFileInformationByHandleEx(handle, 1, out var standard, (uint)Marshal.SizeOf<StandardInfo>()))
                                    throw new IOException("Cannot query file allocation.", new Win32Exception());
                                if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0) { skipped++; continue; }
                                // Resident data belongs to MFT metadata, outside the file-data total.
                                var size = standard.AllocationSize < cluster ? 0 : standard.AllocationSize;
                                if (identities.Add(info.Identity)) allocated += size;
                                else if (primary) savings += size;
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { unreadable++; }
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { unreadable++; }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { unreadable++; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        public readonly (uint Volume, ulong File) Identity => (Volume, ((ulong)IndexHigh << 32) | IndexLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectors, out uint bytes, out uint free, out uint total);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
}
