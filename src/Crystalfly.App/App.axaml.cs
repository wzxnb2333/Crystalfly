using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using MarkView.Avalonia;
using Ursa.Controls;

namespace Crystalfly.App;

public partial class App : Application
{
    private static readonly ConcurrentQueue<string> PendingExternalMessages = new();

    internal static void EnqueueExternalMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }
        PendingExternalMessages.Enqueue(message);
        Dispatcher.UIThread.Post(DrainExternalMessages);
    }

    internal static void DrainExternalMessages()
    {
        if (Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime
            {
                MainWindow: MainWindow window
            }
            || !window.IsExternalCommandReady)
        {
            return;
        }
        while (PendingExternalMessages.TryDequeue(out var message))
        {
            window.EnqueueExternalMessage(message);
        }
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        ConfigureToastCardTheme();
        ConfigureProgressBarTheme();
        MarkdownViewer.LinkClickedEvent.AddClassHandler<MarkdownViewer>((_, eventArgs) =>
            OpenMarkdownLink(eventArgs.Url));
    }

    private void ConfigureToastCardTheme()
    {
        if (!this.TryFindResource(typeof(ToastCard), ThemeVariant.Default, out var resource)
            || resource is not ControlTheme toastTheme)
        {
            return;
        }

        // Remove Ursa's unconditional 300ms/-100px/ScaleY entrance & exit animations so
        // CrystalflyTheme motion-mode styles own ToastCard transitions across Full/Reduced/Off.
        for (var i = toastTheme.Children.Count - 1; i >= 0; i--)
        {
            if (toastTheme.Children[i] is Style style && style.Animations.Count > 0)
            {
                toastTheme.Children.RemoveAt(i);
            }
        }
    }

    private void ConfigureProgressBarTheme()
    {
        if (!this.TryFindResource(typeof(ProgressBar), ThemeVariant.Default, out var resource)
            || resource is not ControlTheme progressTheme)
        {
            return;
        }

        // Move Semi's infinite indeterminate animations out of the unconditional ControlTheme so
        // Window.cfp-motion-off stops background animation frames while Full/Reduced preserve them.
        var animatedSubStyles = new List<Style>();
        foreach (var child in progressTheme.Children)
        {
            if (child is not Style parentStyle)
            {
                continue;
            }
            for (var i = parentStyle.Children.Count - 1; i >= 0; i--)
            {
                if (parentStyle.Children[i] is Style subStyle && subStyle.Animations.Count > 0)
                {
                    parentStyle.Children.RemoveAt(i);
                    animatedSubStyles.Add(subStyle);
                }
            }
        }

        if (animatedSubStyles.Count == 0)
        {
            return;
        }

        var motionGate = new Style(x => x.OfType<Window>()
            .Not(n => n.Class(MotionCoordinator.OffMotionWindowClass))
            .Descendant()
            .OfType<ProgressBar>()
            .Class(":indeterminate"));
        foreach (var subStyle in animatedSubStyles)
        {
            motionGate.Children.Add(subStyle);
        }
        Styles.Add(motionGate);
    }

    private static void OpenMarkdownLink(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow?.DataContext is MainViewModel viewModel)
            {
                viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
            }
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainViewModel();
            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
