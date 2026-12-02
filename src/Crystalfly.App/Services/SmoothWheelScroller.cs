using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Crystalfly.App.Services;

/// <summary>
/// Glides mouse-wheel scrolling instead of jumping a whole notch per frame.
/// </summary>
/// <remarks>
/// The native scroll logic still decides every offset: chaining, clamping, line sizes and
/// controls that consume the wheel themselves (the dependency graph zoom) are untouched.
/// A tunnel handler snapshots each <see cref="ScrollViewer"/> under the pointer, the
/// bubble handler sees where native scrolling moved it, puts the viewer back and eases it
/// to that destination. Wheel ticks during a glide accumulate on the pending destination,
/// so fast scrolling travels exactly as far as it would natively. Any offset change from
/// elsewhere (scroll bar drag, BringIntoView, content shrinking) cancels the glide.
/// </remarks>
internal sealed class SmoothWheelScroller
{
    internal static readonly TimeSpan GlideDuration = TimeSpan.FromMilliseconds(280);

    // Precision touchpads stream many tiny deltas with their own inertia; easing those
    // would only add lag, so short hops that do not continue a glide stay native.
    internal const double MinimumGlideDistance = 24d;

    private readonly TopLevel owner;
    private readonly Func<bool> isEnabled;
    private readonly Dictionary<ScrollViewer, Glide> glides = [];
    private readonly List<Snapshot> pending = [];
    private readonly List<ScrollViewer> finished = [];
    private bool attached;
    private bool frameScheduled;

    internal SmoothWheelScroller(TopLevel owner, Func<bool> isEnabled)
    {
        this.owner = owner;
        this.isEnabled = isEnabled;
    }

    internal bool IsGliding(ScrollViewer viewer) => glides.ContainsKey(viewer);

    internal void Attach()
    {
        if (attached)
        {
            return;
        }

        attached = true;
        owner.AddHandler(InputElement.PointerWheelChangedEvent, OnWheelTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        owner.AddHandler(InputElement.PointerWheelChangedEvent, OnWheelBubble, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    internal void Detach()
    {
        if (!attached)
        {
            return;
        }

        attached = false;
        owner.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheelTunnel);
        owner.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheelBubble);
        FinishAll();
    }

    /// <summary>Lands every glide on its destination immediately.</summary>
    internal void FinishAll()
    {
        foreach (var (viewer, glide) in glides)
        {
            if (viewer.Offset == glide.LastApplied)
            {
                viewer.Offset = glide.To;
            }
        }

        glides.Clear();
        pending.Clear();
    }

    private void OnWheelTunnel(object? sender, PointerWheelEventArgs args)
    {
        pending.Clear();
        if (!isEnabled())
        {
            FinishAll();
            return;
        }

        if (args.Source is not Visual source)
        {
            return;
        }

        foreach (var viewer in source.GetSelfAndVisualAncestors().OfType<ScrollViewer>())
        {
            var visual = viewer.Offset;
            var continuing = false;
            if (glides.TryGetValue(viewer, out var glide))
            {
                if (visual == glide.LastApplied)
                {
                    // Let native scrolling add this tick to where the glide is heading.
                    viewer.Offset = glide.To;
                    continuing = true;
                }
                else
                {
                    glides.Remove(viewer);
                }
            }

            pending.Add(new Snapshot(viewer, visual, viewer.Offset, continuing));
        }
    }

    private void OnWheelBubble(object? sender, PointerWheelEventArgs args)
    {
        if (!isEnabled())
        {
            pending.Clear();
            return;
        }

        foreach (var snapshot in pending)
        {
            var viewer = snapshot.Viewer;
            var destination = viewer.Offset;
            if (destination == snapshot.Before && !snapshot.Continuing)
            {
                continue;
            }

            var distance = (destination - snapshot.Visual).Length;
            if (distance < 0.5 || !snapshot.Continuing && distance < MinimumGlideDistance)
            {
                glides.Remove(viewer);
                continue;
            }

            viewer.Offset = snapshot.Visual;
            glides[viewer] = new Glide(viewer.Offset, destination, viewer.Offset, Stopwatch.GetTimestamp());
        }

        pending.Clear();
        if (glides.Count > 0)
        {
            ScheduleFrame();
        }
    }

    private void ScheduleFrame()
    {
        if (frameScheduled)
        {
            return;
        }

        frameScheduled = true;
        owner.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan _)
    {
        frameScheduled = false;
        if (!attached || !isEnabled())
        {
            FinishAll();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        finished.Clear();
        foreach (var (viewer, glide) in glides)
        {
            if (viewer.Offset != glide.LastApplied)
            {
                // Someone else moved the viewer; never fight a scroll bar drag or BringIntoView.
                finished.Add(viewer);
                continue;
            }

            if (!viewer.IsEffectivelyVisible)
            {
                viewer.Offset = glide.To;
                finished.Add(viewer);
                continue;
            }

            var progress = Math.Clamp(
                Stopwatch.GetElapsedTime(glide.Started, now).TotalMilliseconds / GlideDuration.TotalMilliseconds,
                0d,
                1d);
            var eased = SmoothDecelerateEasing.Instance.Ease(progress);
            viewer.Offset = progress >= 1d ? glide.To : glide.From + ((glide.To - glide.From) * eased);
            glide.LastApplied = viewer.Offset;
            if (progress >= 1d)
            {
                finished.Add(viewer);
            }
        }

        foreach (var viewer in finished)
        {
            glides.Remove(viewer);
        }

        finished.Clear();
        if (glides.Count > 0)
        {
            ScheduleFrame();
        }
    }

    private readonly record struct Snapshot(ScrollViewer Viewer, Vector Visual, Vector Before, bool Continuing);

    private sealed class Glide(Vector from, Vector to, Vector lastApplied, long started)
    {
        public Vector From { get; } = from;
        public Vector To { get; } = to;
        public Vector LastApplied { get; set; } = lastApplied;
        public long Started { get; } = started;
    }
}
