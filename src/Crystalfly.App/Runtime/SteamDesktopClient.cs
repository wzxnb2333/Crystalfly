using System.Diagnostics;
using System.Security;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Microsoft.Win32;

namespace Crystalfly.App.Runtime;

internal enum SteamDesktopState { Stopped, Starting, Ready, Unknown }

// SteamKit's download session cannot tell us whether the desktop client is ready.
internal sealed record SteamDesktopClient(
    string? ExecutableSha256, Func<SteamDesktopState> Inspect, Action Open)
{
    internal static SteamDesktopClient ForHollowKnight(IEnumerable<GameBuild> builds) => new(
        builds.FirstOrDefault(b => b.GameId == GameId.HollowKnight && b.Id == "1.2.2.1")?.ExecutableSha256,
        ReadState,
        // Only open the client. A steam://run request could start the default installation
        // instead of the selected instance and would skip its isolated save profile.
        () => Process.Start(new ProcessStartInfo("steam://open/main") { UseShellExecute = true })?.Dispose());

    internal bool Matches(BuildFingerprint? fingerprint) =>
        fingerprint is { GameId: GameId.HollowKnight } && !string.IsNullOrEmpty(ExecutableSha256)
        && string.Equals(fingerprint.ExecutableSha256, ExecutableSha256, StringComparison.OrdinalIgnoreCase);

    private static SteamDesktopState ReadState()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            if (key?.GetValue("pid") is int pid && pid > 0)
            {
                try
                {
                    using var client = Process.GetProcessById(pid);
                    if (client.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase))
                        return key.GetValue("ActiveUser") is int active
                            ? active == 0 ? SteamDesktopState.Starting : SteamDesktopState.Ready
                            : SteamDesktopState.Unknown;
                }
                catch (ArgumentException) { } // Stale pid after exit.
            }
            return new SystemHollowKnightProcessProbe("steam").IsRunning()
                ? SteamDesktopState.Starting : SteamDesktopState.Stopped;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // An inaccessible registry must not prevent an otherwise valid launch.
            return SteamDesktopState.Unknown;
        }
    }
}
