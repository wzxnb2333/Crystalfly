using System.Diagnostics;
using System.Text;

namespace Crystalfly.Core.Runtime;

public static partial class WindowsIsolatedGameLauncher
{
    // Hollow Knight 1.2.2.1 embeds the 32-bit Unity player in the executable.
    // Use the player's resolved Win32 imports. The launcher's own exports are x64.
    private static void InstallLegacyHollowKnightFolders(nint handle, ProcessModule player,
        ProcessModule[] modules, string profile)
    {
        var slots = FolderImports(handle, player, legacy: true).ToArray();
        uint Original(string name)
        {
            var slot = slots.FirstOrDefault(entry => entry.Name == name).Slot;
            if (slot == 0) throw new NotSupportedException(MissingFolderImports);
            var address = BitConverter.ToUInt32(Read(handle, slot, 4));
            return address != 0 ? address : throw new NotSupportedException(MissingFolderImports);
        }

        var shell = modules.FirstOrDefault(module => module.ModuleName.Equals("shell32.dll", StringComparison.OrdinalIgnoreCase))
            ?? throw new NotSupportedException(MissingFolderImports);
        var shellBase = checked((uint)shell.BaseAddress);
        var folderPath = Original("SHGetFolderPathW");
        var lookup = Original("GetProcAddress");
        var allocator = Original("CoTaskMemAlloc");

        // Keep the folder strings and the name of the dynamically requested API read-only.
        var paths = ProfileFolders(profile);
        var strings = new List<byte>("SHGetKnownFolderPath\0"u8.ToArray());
        var offsets = new int[paths.Length];
        for (var i = 0; i < paths.Length; i++)
        {
            offsets[i] = strings.Count;
            strings.AddRange(Encoding.Unicode.GetBytes(paths[i] + "\0"));
        }
        var data = checked((uint)AllocateFolderBlock(handle, strings.ToArray(), executable: false));
        var redirects = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["SHGetFolderPathW"] = AllocateCode(handle, FolderPath32(known: false)),
            ["SHGetKnownFolderPath"] = AllocateCode(handle, FolderPath32(known: true))
        };
        redirects["GetProcAddress"] = AllocateCode(handle, BuildExportRedirect(lookup, shellBase, redirects, legacy: true));
        foreach (var (name, slot) in slots)
        {
            if (redirects.TryGetValue(name, out var address))
                SetFolderImport(handle, slot, BitConverter.GetBytes(checked((uint)address)));
        }

        // Win32 stdcall. SHGetFolderPathW receives a caller-owned buffer; the
        // Known Folder API must return a buffer that the game can CoTaskMemFree.
        byte[] FolderPath32(bool known)
        {
            var code = new List<byte>();
            void Emit(params byte[] bytes) => code.AddRange(bytes);
            void UInt32Value(uint value) => code.AddRange(BitConverter.GetBytes(value));
            if (known) Emit(0x8b, 0x54, 0x24, 4); // EDX = folder GUID
            else Emit(0x0f, 0xb6, 0x44, 0x24, 8); // EAX = CSIDL without flags
            for (var i = known ? 0 : 1; i < paths.Length; i++)
            {
                var skips = new List<int>();
                if (known)
                {
                    var id = FolderIds[i].ToByteArray();
                    for (byte offset = 0; offset < 16; offset += 4)
                    {
                        Emit(0x81, 0x7a, offset); UInt32Value(BitConverter.ToUInt32(id, offset));
                        Emit(0x75, 0); skips.Add(code.Count - 1);
                    }
                }
                else
                {
                    Emit(0x83, 0xf8, (byte)FolderCsidls[i], 0x75, 0); skips.Add(code.Count - 1);
                }

                var length = (uint)(paths[i].Length + 1) * 2;
                if (known)
                {
                    Emit(0x68); UInt32Value(length); Emit(0xb8); UInt32Value(allocator); Emit(0xff, 0xd0);
                    Emit(0x8b, 0x54, 0x24, 16, 0x89, 0x02); // *ppszPath = allocation
                    Emit(0x85, 0xc0, 0x75, 8, 0xb8); UInt32Value(0x8007000e); Emit(0xc2, 16, 0); // E_OUTOFMEMORY
                }
                else Emit(0x8b, 0x44, 0x24, 20); // EAX = caller's output buffer

                // Preserve ESI/EDI, copy the UTF-16 path including its terminator, return S_OK.
                Emit(0x56, 0x57, 0x89, 0xc7, 0xbe); UInt32Value(checked(data + (uint)offsets[i]));
                Emit(0xb9); UInt32Value(length);
                Emit(0xfc, 0xf3, 0xa4, 0x5f, 0x5e, 0x31, 0xc0, 0xc2, (byte)(known ? 16 : 20), 0);
                foreach (var skip in skips) code[skip] = checked((byte)(code.Count - skip - 1));
            }

            // Forward every unrelated query with its original argument list.
            if (known)
            {
                Emit(0x68); UInt32Value(data); Emit(0x68); UInt32Value(shellBase);
                Emit(0xb8); UInt32Value(lookup); Emit(0xff, 0xd0);
            }
            else { Emit(0xb8); UInt32Value(folderPath); }
            Emit(0xff, 0xe0);
            return code.ToArray();
        }
    }
}
