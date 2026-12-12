using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.Core.Instances;

namespace Crystalfly.App.ViewModels;

/// <summary>Transient activity under the walking animation, separate from the launch status badge.</summary>
public sealed partial class LoadingProgress : ObservableObject
{
    private int stage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Message))]
    public partial string Title { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Message))]
    public partial string Detail { get; private set; } = string.Empty;

    public string Message => string.IsNullOrWhiteSpace(Detail) ? Title : $"{Title} · {Detail}";

    internal void Start(string title, string? target = null, string detail = "")
    {
        Title = string.IsNullOrWhiteSpace(target) ? title : $"{title} · {target}";
        Step(detail);
    }

    internal void Step(string detail)
    {
        stage++;
        Detail = detail;
    }

    // Capture the UI context before entering Task.Run. Reports from a previous step
    // must never replace the current message, even when the UI queue is busy.
    internal IProgress<T> Track<T>(Func<T, string> format, IProgress<T>? forwardTo = null)
    {
        var current = ++stage;
        return new LatestProgress<T>(forwardTo, value =>
        {
            if (current == stage) Detail = format(value);
        });
    }

    internal IProgress<(string Step, int Completed, int Total)> TrackChecks(LocalizationViewModel loc) =>
        Track<(string Step, int Completed, int Total)>(value => value.Total > 0
            ? string.Format(loc.Culture, loc[value.Step], value.Completed, value.Total) : loc[value.Step]);

    internal IProgress<InstanceCloneProgress> TrackClone(LocalizationViewModel loc) =>
        Track<InstanceCloneProgress>(value => value.Stage switch
        {
            InstanceCloneStage.Sharing => string.Format(loc.Culture, loc["SharedContentProgress"], value.Completed, value.Total),
            InstanceCloneStage.GameFiles => string.Format(loc.Culture, loc["LoadingCloneFiles"], value.Completed)
                + (value.FileName is null ? "" : " · " + value.FileName),
            InstanceCloneStage.InstanceData => string.Format(loc.Culture, loc["LoadingCloneState"], value.Completed),
            _ => loc["LoadingRegister"]
        });

    // Keep at most one pending UI callback, even for thousands of small files.
    private sealed class LatestProgress<T>(IProgress<T>? forwardTo, Action<T> apply) : IProgress<T>
    {
        private readonly SynchronizationContext? context = SynchronizationContext.Current;
        private readonly object gate = new();
        private T latest = default!;
        private bool queued;

        public void Report(T value)
        {
            forwardTo?.Report(value);
            if (context is null) { apply(value); return; }
            lock (gate)
            {
                latest = value;
                if (queued) return;
                queued = true;
            }
            context.Post(Flush, null);
        }

        private void Flush(object? state)
        {
            T value;
            lock (gate)
            {
                value = latest;
                queued = false;
            }
            apply(value);
        }
    }
}
