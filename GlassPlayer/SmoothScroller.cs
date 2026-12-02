using System;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GlassPlayer;

/// <summary>
/// Eased, frame-rate independent scrolling for any ScrollViewer: the mouse wheel glides
/// instead of jumping, and ScrollTo() animates to an offset (used by the Settings sidebar).
/// The render hook only runs while moving.
/// </summary>
sealed class SmoothScroller
{
    readonly ScrollViewer viewer;
    readonly double speed;
    double target, current;
    bool moving;
    TimeSpan lastFrame;

    public SmoothScroller(ScrollViewer viewer, double speed = 12)
    {
        this.viewer = viewer;
        this.speed = speed;
        viewer.PreviewMouseWheel += OnWheel;
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ScrollTo((moving ? target : viewer.VerticalOffset) - e.Delta * .9);
    }

    public void ScrollTo(double offset)
    {
        if (!moving) current = viewer.VerticalOffset;
        target = Math.Clamp(offset, 0, viewer.ScrollableHeight);
        if (moving) return;
        moving = true;
        lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == lastFrame) return;
        double dt = lastFrame == TimeSpan.Zero ? 1 / 60.0 : Math.Min((now - lastFrame).TotalSeconds, .05);
        lastFrame = now;
        target = Math.Clamp(target, 0, viewer.ScrollableHeight);
        double diff = target - current;
        if (Math.Abs(diff) < .5)
        {
            viewer.ScrollToVerticalOffset(target);
            moving = false;
            CompositionTarget.Rendering -= OnFrame;
            return;
        }
        current += diff * (1 - Math.Exp(-dt * speed));
        viewer.ScrollToVerticalOffset(current);
    }
}
