using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Packwright.App.Views;

/// <summary>
/// A progress bar that shows it is alive: while <see cref="IsActive"/> a soft sheen keeps sliding along the filled part,
/// and with no amount known yet (<see cref="IsIndeterminate"/>) a short segment sweeps across the track. It draws only
/// while it is active and on screen, a frame at a time.
/// </summary>
public sealed class ActivityBar : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<ActivityBar, double>(nameof(Value));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<ActivityBar, double>(nameof(Maximum), 100);

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<ActivityBar, bool>(nameof(IsActive));

    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<ActivityBar, bool>(nameof(IsIndeterminate));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<ActivityBar, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<ActivityBar, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> RadiusProperty =
        AvaloniaProperty.Register<ActivityBar, double>(nameof(Radius), 3);

    private const double SweepSeconds = 1.6;
    private bool _frameQueued;
    // One clock for every bar, so a bar that is rebuilt (the task list refreshes its rows) carries on where it was.
    private static readonly DateTime Clock = DateTime.UtcNow;

    static ActivityBar()
    {
        AffectsRender<ActivityBar>(ValueProperty, MaximumProperty, IsActiveProperty, IsIndeterminateProperty,
            ForegroundProperty, TrackProperty, RadiusProperty);
        IsActiveProperty.Changed.AddClassHandler<ActivityBar>((bar, _) => bar.QueueFrame());
        IsIndeterminateProperty.Changed.AddClassHandler<ActivityBar>((bar, _) => bar.QueueFrame());
    }

    public ActivityBar() => Height = 6;

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public bool IsActive { get => GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }
    public bool IsIndeterminate { get => GetValue(IsIndeterminateProperty); set => SetValue(IsIndeterminateProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public IBrush? Track { get => GetValue(TrackProperty); set => SetValue(TrackProperty, value); }
    public double Radius { get => GetValue(RadiusProperty); set => SetValue(RadiusProperty, value); }

    private bool Animating => IsActive || IsIndeterminate;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        QueueFrame();
    }

    private void QueueFrame()
    {
        if (_frameQueued || !Animating || TopLevel.GetTopLevel(this) is not { } top) return;
        _frameQueued = true;
        top.RequestAnimationFrame(_ =>
        {
            _frameQueued = false;
            if (!Animating) return;
            InvalidateVisual();
            QueueFrame();
        });
    }

    public override void Render(DrawingContext context)
    {
        Rect bounds = new(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        double radius = Math.Min(Radius, bounds.Height / 2);
        IBrush fill = Foreground ?? Brushes.SteelBlue;
        if (Track is { } track) context.DrawRectangle(track, null, bounds, radius, radius);

        double phase = (DateTime.UtcNow - Clock).TotalSeconds % SweepSeconds / SweepSeconds;
        if (IsIndeterminate)
        {
            // A segment a third of the track wide sweeps from just off the left edge to just off the right.
            double width = Math.Max(24, bounds.Width / 3);
            double x = -width + phase * (bounds.Width + width);
            Rect segment = new Rect(x, 0, width, bounds.Height).Intersect(bounds);
            if (segment.Width > 0) context.DrawRectangle(fill, null, segment, radius, radius);
            return;
        }

        double fraction = Maximum > 0 ? Math.Clamp(Value / Maximum, 0, 1) : 0;
        Rect done = new(0, 0, bounds.Width * fraction, bounds.Height);
        if (done.Width <= 0) return;
        context.DrawRectangle(fill, null, done, radius, radius);
        if (!IsActive || done.Width < 8) return;

        // The sheen: a band of white, faded at both ends, that moves along the filled part.
        double band = Math.Clamp(done.Width * 0.35, 40, 180);
        double left = -band + phase * (done.Width + band);
        var sheen = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(left, 0, RelativeUnit.Absolute),
            EndPoint = new RelativePoint(left + band, 0, RelativeUnit.Absolute),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
                new GradientStop(Color.FromArgb(110, 255, 255, 255), 0.5),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
            }
        };
        using (context.PushClip(new RoundedRect(done, radius)))
            context.DrawRectangle(sheen, null, done);
    }
}
