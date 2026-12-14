using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Crystalfly.Core.Instances;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Models;
using Microsoft.Win32.SafeHandles;

namespace Crystalfly.Core.Runtime;

internal static class InstanceSaveProfile
{
    public static string Prepare(string profilePath, string savePath, GameId gameId) =>
        Prepare(profilePath, savePath, gameId, ResolveTarget);

    internal static string Prepare(string profilePath, string savePath, GameId gameId,
        Func<DirectoryInfo, string?> resolveTarget)
    {
        profilePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profilePath));
        savePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(savePath));
        InstanceDirectory.RejectReparseAncestors(savePath);
        if (!Directory.Exists(savePath)) throw new DirectoryNotFoundException(savePath);
        _ = LocalLowDirectory.EnumerateRelativeFiles(savePath);
        var gameFolder = GameDefinition.Get(gameId).LocalLowDirectoryName;
        var original = PrepareFolders(profilePath);
        try
        {
            EnsureMapping(original, savePath, CreateJunction, resolveTarget);
            return profilePath;
        }
        catch (SaveMappingBlockedException error) when (error.Stage == SaveMappingStage.VerifyExisting
            && string.Equals(new DirectoryInfo(original).LinkTarget, savePath, StringComparison.OrdinalIgnoreCase))
        {
            // An older junction can be readable but not traversable in this Windows session.
            // Keep it intact. Only use a separate profile after Windows verifies its mapping
            // to the exact same save directory. Never retry on a new or unknown target.
            var alternate = profilePath + ".remap";
            EnsureMapping(PrepareFolders(alternate), savePath, CreateJunction, resolveTarget);
            return alternate;
        }

        string PrepareFolders(string profile)
        {
            var parent = Path.Combine(profile, "AppData", "LocalLow", "Team Cherry");
            var local = Path.Combine(profile, "AppData", "Local");
            var roaming = Path.Combine(profile, "AppData", "Roaming");
            InstanceDirectory.RejectReparseAncestors(parent);
            InstanceDirectory.RejectReparseAncestors(local);
            InstanceDirectory.RejectReparseAncestors(roaming);
            Directory.CreateDirectory(parent);
            Directory.CreateDirectory(local);
            Directory.CreateDirectory(roaming);
            return Path.Combine(parent, gameFolder);
        }
    }

    private static string? ResolveTarget(DirectoryInfo link) => link.ResolveLinkTarget(true)?.FullName;

    internal static void EnsureMapping(string link, string savePath, Action<string, string> createJunction,
        Func<DirectoryInfo, string?>? resolveTarget = null)
    {
        var stage = SaveMappingStage.Inspect;
        try
        {
            if (!MappingExists(link))
            {
                stage = SaveMappingStage.Create;
                createJunction(link, savePath);
                stage = SaveMappingStage.VerifyNew;
            }
            else
            {
                stage = SaveMappingStage.VerifyExisting;
            }

            // Installing a junction doesn't establish that Windows will allow traversal.
            // Verify on the first launch too, before starting a process with this profile.
            var info = new DirectoryInfo(link);
            if (!string.Equals(info.LinkTarget, savePath, StringComparison.OrdinalIgnoreCase)
                || !string.Equals((resolveTarget ?? ResolveTarget)(info), savePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The instance save mapping points to a different directory.");
        }
        catch (Exception error) when (SaveMappingBlockedException.IsUntrustedMount(error))
        {
            throw new SaveMappingBlockedException(stage, error);
        }
    }

    private static bool MappingExists(string link)
    {
        // DirectoryInfo.Exists also returns false on access errors. Only a missing
        // entry allows creation; all other failures must stop the launch.
        try { _ = File.GetAttributes(link); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static void TryRemoveEmptyPlaceholder(string link)
    {
        try
        {
            if ((File.GetAttributes(link) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(link, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Cleanup must not replace the junction creation error.
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint security);

    private static void CreateJunction(string link, string target)
    {
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var display = Encoding.Unicode.GetBytes(target);
        var data = new byte[16 + substitute.Length + 2 + display.Length + 2];
        BitConverter.GetBytes(0xa0000003u).CopyTo(data, 0);
        BitConverter.GetBytes(checked((ushort)(data.Length - 8))).CopyTo(data, 4);
        BitConverter.GetBytes(checked((ushort)substitute.Length)).CopyTo(data, 10);
        BitConverter.GetBytes(checked((ushort)(substitute.Length + 2))).CopyTo(data, 12);
        BitConverter.GetBytes(checked((ushort)display.Length)).CopyTo(data, 14);
        substitute.CopyTo(data, 16);
        display.CopyTo(data, 18 + substitute.Length);
        // Do not adopt a directory that appeared after the existence check.
        if (!CreateDirectoryW(link, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            using var handle = CreateFileW(link, 0x40000000, 0, 0, 3, 0x02200000, 0);
            if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900a4, data, data.Length, 0, 0, out _, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            TryRemoveEmptyPlaceholder(link);
            throw;
        }
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int size,
        nint output, int outputSize, out int returned, nint overlapped);
}

public enum SaveMappingStage { Inspect, Create, VerifyNew, VerifyExisting }

public sealed class SaveMappingBlockedException : IOException
{
    public SaveMappingStage Stage { get; }

    internal SaveMappingBlockedException(SaveMappingStage stage, Exception error)
        : base($"Windows blocked the instance save mapping ({stage}, Win32 448).", error)
    {
        Stage = stage;
        HResult = error.HResult;
    }

    internal static bool IsUntrustedMount(Exception error) =>
        error is Win32Exception { NativeErrorCode: 448 } // ERROR_UNTRUSTED_MOUNT_POINT
        or IOException { HResult: unchecked((int)0x800701C0) };
}
