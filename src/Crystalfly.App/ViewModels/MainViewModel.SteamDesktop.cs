using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Runtime;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel
{
    private CancellationTokenSource? steamDesktopWait;

    [ObservableProperty]
    public partial bool IsWaitingForSteamDesktop { get; private set; }

    [RelayCommand]
    private void CancelSteamDesktopWait() => steamDesktopWait?.Cancel();

    private async Task<bool> WaitForSteamDesktopAsync()
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        steamDesktopWait = wait;
        IsWaitingForSteamDesktop = true;
        Loading.Step(Loc["LoadingSteamDesktop"]);
        try
        {
            if (steamDesktop.Inspect() == SteamDesktopState.Stopped) steamDesktop.Open();
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(350, wait.Token);
                if (steamDesktop.Inspect() is SteamDesktopState.Ready or SteamDesktopState.Unknown)
                    return !wait.IsCancellationRequested;
            }
            ErrorMessage = Loc["SteamDesktopNotReady"];
            return false;
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException or NotSupportedException)
        {
            ErrorMessage = Loc["SteamDesktopOpenFailed"];
            return false;
        }
        finally
        {
            steamDesktopWait = null;
            IsWaitingForSteamDesktop = false;
        }
    }

    // The Steam-wrapped 1.2.2.1 executable can hand off to Steam and quit before Unity starts.
    // Keep the instance registered, but don't open its splits for a failed hand-off.
    private async Task ObserveSteamGameStartupAsync(Process process, InstanceRecord record, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            while (clock.Elapsed < TimeSpan.FromSeconds(10))
            {
                token.ThrowIfCancellationRequested();
                process.Refresh();
                if (process.HasExited)
                {
                    if (process.ExitCode != 0)
                        ErrorMessage = process.ExitCode == 53 ? Loc["SteamDesktopExit53"]
                            : string.Format(Loc.Culture, Loc["GameStartupExit"], record.Name, process.ExitCode);
                    return;
                }
                if (process.MainWindowHandle != IntPtr.Zero) break;
                await Task.Delay(100, token);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Window enumeration is best effort. The caller still owns the process until exit.
        }
        if (!token.IsCancellationRequested && !process.HasExited) OpenBoundLiveSplit(record);
    }
}
