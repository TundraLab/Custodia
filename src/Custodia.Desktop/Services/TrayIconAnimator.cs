using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;

namespace TundraDrive.Desktop.Services;

public enum TrayVisualState
{
    Idle = 0,
    Syncing = 1,
    Uploading = 2,
    Downloading = 3,
    Deleting = 4,
    Error = 5
}

public sealed class TrayIconAnimator : IDisposable
{
    private readonly TrayIcon _trayIcon;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<TrayVisualState, WindowIcon[]> _framesByState = new();
    private WindowIcon? _idleIcon;
    private TrayVisualState _currentState = TrayVisualState.Idle;
    private int _frameIndex;
    private bool _disposed;

    private const int FrameCount = 8;

    public TrayIconAnimator(TrayIcon trayIcon)
    {
        _trayIcon = trayIcon;
        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        _timer.Tick += OnTick;
        InitializeBaseFrames();
    }

    public void SetState(TrayVisualState state)
    {
        if (_disposed || _currentState == state)
        {
            return;
        }

        _currentState = state;
        _frameIndex = 0;

        if (state == TrayVisualState.Idle)
        {
            _timer.Stop();
            ApplyIconSafely(_idleIcon);
            return;
        }

        if (!_framesByState.ContainsKey(state))
        {
            _framesByState[state] = BuildFramesForState(state);
        }

        ApplyCurrentFrame();
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || _currentState == TrayVisualState.Idle)
        {
            _timer.Stop();
            return;
        }

        if (_framesByState.TryGetValue(_currentState, out var frames) && frames.Length > 0)
        {
            _frameIndex = (_frameIndex + 1) % frames.Length;
            ApplyCurrentFrame();
        }
    }

    private void ApplyCurrentFrame()
    {
        if (_framesByState.TryGetValue(_currentState, out var frames) && frames.Length > 0)
        {
            ApplyIconSafely(frames[_frameIndex % frames.Length]);
        }
    }

    private void ApplyIconSafely(WindowIcon? icon)
    {
        if (_disposed || icon is null)
        {
            return;
        }

        try
        {
            _trayIcon.Icon = icon;
        }
        catch
        {
        }
    }

    private void InitializeBaseFrames()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Custodia/Assets/custodia-tray.png"));
            _idleIcon = new WindowIcon(stream);
        }
        catch
        {
        }
    }

    private WindowIcon[] BuildFramesForState(TrayVisualState state)
    {
        try
        {
            var frames = new WindowIcon[FrameCount];

            for (var i = 0; i < FrameCount; i++)
            {
                frames[i] = RenderStateFrame(state, i);
            }

            return frames;
        }
        catch
        {
            return _idleIcon is not null ? [_idleIcon] : [];
        }
    }

    private static WindowIcon RenderStateFrame(TrayVisualState state, int step)
    {
        using var rtb = new RenderTargetBitmap(new PixelSize(64, 64), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext(clear: true))
        {
            const double center = 32.0;
            const double strokeWidth = 5.5;

            var primaryColor = Color.Parse("#E2E2E9");
            var blueColor = Color.Parse("#A8C7FA");
            var greenColor = Color.Parse("#6DD58C");
            var errorColor = Color.Parse("#F28B82");
            var warnColor = Color.Parse("#F5C26B");

            var primaryPen = new Pen(new SolidColorBrush(primaryColor), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            var progress = step / (double)FrameCount;

            switch (state)
            {
                case TrayVisualState.Uploading:
                {
                    var arrowPen = new Pen(new SolidColorBrush(blueColor), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    // Steady horizontal base bar matching GNOME symbolic tray style.
                    ctx.DrawLine(primaryPen, new Point(15, 51), new Point(49, 51));
                    ctx.DrawLine(primaryPen, new Point(15, 44), new Point(15, 51));
                    ctx.DrawLine(primaryPen, new Point(49, 44), new Point(49, 51));

                    var travel = Math.Sin(progress * Math.PI * 2.0) * 4.0;
                    var topY = 14.0 - travel;
                    var botY = 39.0 - travel;
                    ctx.DrawLine(arrowPen, new Point(center, botY), new Point(center, topY));
                    ctx.DrawLine(arrowPen, new Point(21, topY + 11), new Point(center, topY));
                    ctx.DrawLine(arrowPen, new Point(43, topY + 11), new Point(center, topY));
                    break;
                }
                case TrayVisualState.Downloading:
                {
                    var arrowPen = new Pen(new SolidColorBrush(greenColor), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    ctx.DrawLine(primaryPen, new Point(15, 51), new Point(49, 51));
                    ctx.DrawLine(primaryPen, new Point(15, 44), new Point(15, 51));
                    ctx.DrawLine(primaryPen, new Point(49, 44), new Point(49, 51));

                    var travel = Math.Sin(progress * Math.PI * 2.0) * 4.0;
                    var topY = 14.0 + travel;
                    var botY = 39.0 + travel;
                    ctx.DrawLine(arrowPen, new Point(center, topY), new Point(center, botY));
                    ctx.DrawLine(arrowPen, new Point(21, botY - 11), new Point(center, botY));
                    ctx.DrawLine(arrowPen, new Point(43, botY - 11), new Point(center, botY));
                    break;
                }
                case TrayVisualState.Deleting:
                {
                    var tint = step % 2 == 0 ? errorColor : primaryColor;
                    var crossPen = new Pen(new SolidColorBrush(tint), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    ctx.DrawLine(crossPen, new Point(19, 19), new Point(45, 45));
                    ctx.DrawLine(crossPen, new Point(45, 19), new Point(19, 45));
                    break;
                }
                case TrayVisualState.Error:
                {
                    var tint = (step / 2) % 2 == 0 ? errorColor : warnColor;
                    var alertPen = new Pen(new SolidColorBrush(tint), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    var ringPen = new Pen(new SolidColorBrush(primaryColor), 4.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    ctx.DrawEllipse(null, ringPen, new Point(center, center), 22.0, 22.0);
                    ctx.DrawLine(alertPen, new Point(center, 20), new Point(center, 34));
                    ctx.DrawEllipse(new SolidColorBrush(tint), null, new Point(center, 43), 3.0, 3.0);
                    break;
                }
                default:
                {
                    // Clean two-tone arcs rotating smoothly counterclockwise without opaque backdrop distortion.
                    var accentPen = new Pen(new SolidColorBrush(blueColor), strokeWidth, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    const double arcRadius = 20.5;
                    var startAngle = -step * (Math.PI / 4.0);
                    DrawSyncArc(ctx, accentPen, center, arcRadius, startAngle);
                    DrawSyncArc(ctx, primaryPen, center, arcRadius, startAngle + Math.PI);
                    break;
                }
            }
        }

        using var ms = new MemoryStream();
        rtb.Save(ms);
        ms.Position = 0;
        return new WindowIcon(ms);
    }

    private static void DrawSyncArc(DrawingContext ctx, Pen pen, double center, double arcRadius, double startAngleRad)
    {
        var sweepRad = Math.PI * 0.65;
        var endAngleRad = startAngleRad + sweepRad;

        var startPt = new Point(center + Math.Cos(startAngleRad) * arcRadius, center + Math.Sin(startAngleRad) * arcRadius);
        var endPt = new Point(center + Math.Cos(endAngleRad) * arcRadius, center + Math.Sin(endAngleRad) * arcRadius);

        var arcGeometry = new StreamGeometry();
        using (var geoCtx = arcGeometry.Open())
        {
            geoCtx.BeginFigure(startPt, isFilled: false);
            geoCtx.ArcTo(
                endPt,
                new Size(arcRadius, arcRadius),
                rotationAngle: 0,
                isLargeArc: false,
                SweepDirection.Clockwise);
        }

        ctx.DrawGeometry(null, pen, arcGeometry);

        var tangentAngle = endAngleRad + Math.PI / 2.0;
        var headLen = arcRadius * 0.45;
        var wing1 = new Point(
            endPt.X - Math.Cos(tangentAngle - 0.55) * headLen,
            endPt.Y - Math.Sin(tangentAngle - 0.55) * headLen);
        var wing2 = new Point(
            endPt.X - Math.Cos(tangentAngle + 0.55) * headLen,
            endPt.Y - Math.Sin(tangentAngle + 0.55) * headLen);
        ctx.DrawLine(pen, endPt, wing1);
        ctx.DrawLine(pen, endPt, wing2);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
    }
}
