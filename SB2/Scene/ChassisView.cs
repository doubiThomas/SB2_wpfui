using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace SB2;

/// <summary>四舵轮底盘。3D 模型和屏幕标注共用同一正投影。</summary>
public sealed class ChassisView : Grid
{
    private static readonly int[] MotorIds = [1, 4, 2, 3];
    private static readonly string[] Names = ["左前", "右前", "左后", "右后"];
    private static readonly string[] Sides = ["前", "左", "后", "右"];
    private const double CenterZ = .11;

    private readonly OrthographicCamera _camera = new() { UpDirection = new(0, 0, 1), NearPlaneDistance = .01, FarPlaneDistance = 10 };
    private readonly ChassisModel _model = new();
    private readonly Overlay _overlay;
    private readonly Target[] _targets = new Target[8];
    private readonly List<HitEffect> _effects = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private double _azimuth, _elevation, _zoom, _scale;
    private Vector3D _right, _down;
    private long _previous;
    private int _focus = -1;
    private Point _pointer;

    private sealed class Overlay(ChassisView owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc) => owner.DrawOverlay(dc);
    }

    private readonly record struct Target(int Index, Point Anchor, Point Tip, Rect Row, Brush Color);
    private readonly record struct HitEffect(int Side, bool Impact, long Start);

    public ChassisView()
    {
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        Background = new LinearGradientBrush(Color.FromRgb(248, 252, 253), Color.FromRgb(232, 241, 247), 90);
        var viewport = new Viewport3D { Camera = _camera, IsHitTestVisible = false };
        viewport.Children.Add(new ModelVisual3D { Content = _model.Root });
        Children.Add(viewport);
        _overlay = new Overlay(this) { IsHitTestVisible = false };
        Children.Add(_overlay);
        SizeChanged += (_, _) => PositionCamera();
        _timer.Tick += (_, _) => RefreshEffects();
        ResetCamera();
    }

    public void ResetCamera()
    {
        _azimuth = 2.81;
        _elevation = .68;
        _zoom = 1;
        FocusMotor(-1);
        PositionCamera();
    }

    public void ClearTelemetry()
    {
        ClearHits();
        Update(null, null);
    }

    internal void ClearHits()
    {
        _timer.Stop();
        foreach (var effect in _effects) _model.Flash(effect.Side, null);
        _effects.Clear();
        _overlay.InvalidateVisual();
    }

    public void Update(byte? mask, float[][]? wheels)
    {
        long now = Environment.TickCount64;
        long elapsed = now - _previous;
        _previous = mask.HasValue && wheels != null ? now : 0;
        double dt = elapsed is > 0 and <= 160 ? elapsed / 1000.0 : 0;
        bool changed = false;
        for (int i = 0; i < 4; i++)
        {
            int bit = 1 << (MotorIds[i] - 1);
            bool? steer = mask == null ? null : (mask & (bit << 4)) != 0;
            bool? drive = mask == null ? null : (mask & bit) != 0;
            var wheel = _model.Wheels[i];
            if (wheel.Update(steer, drive, wheels is { Length: 4 } ? wheels[i] : null, dt))
            {
                wheel.Highlight(_focus == i * 2, _focus == i * 2 + 1);
                changed = true;
            }
        }
        if (changed) _overlay.InvalidateVisual();
    }

    public void Hit(int side, bool impact) => Hit(side, impact, 0);

    public void Hit(int side, bool impact, int ageMs)
    {
        if (side is < 0 or > 3 || ageMs >= 1000) return;
        long start = Environment.TickCount64 - Math.Max(ageMs, 0);
        if (_effects.Any(e => e.Side == side && e.Start > start)) return;
        _effects.RemoveAll(e => e.Side == side);
        _effects.Add(new(side, impact, start));
        _model.Flash(side, impact);
        _overlay.InvalidateVisual();
        _timer.Start();
    }

    private void RefreshEffects()
    {
        long now = Environment.TickCount64;
        for (int i = _effects.Count - 1; i >= 0; i--)
        {
            var e = _effects[i];
            if (now - e.Start < 1000) continue;
            _model.Flash(e.Side, null);
            _effects.RemoveAt(i);
        }
        if (_effects.Count == 0) _timer.Stop();
        _overlay.InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (_focus != -1) return;
        _pointer = e.GetPosition(this);
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var point = e.GetPosition(this);
        if (IsMouseCaptured)
        {
            var delta = point - _pointer;
            _pointer = point;
            _azimuth -= delta.X * .01;
            _elevation = Math.Clamp(_elevation + delta.Y * .01, .2, 1.54);
            PositionCamera();
            return;
        }
        foreach (var target in _targets)
        {
            if (target.Row.Contains(point) || (target.Tip - point).LengthSquared < 100)
            {
                FocusMotor(target.Index);
                return;
            }
        }
        FocusMotor(-1);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        FocusMotor(-1);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        _zoom = Math.Clamp(_zoom * Math.Exp(e.Delta * .001), .625, 1.82);
        PositionCamera();
        e.Handled = true;
    }

    private void FocusMotor(int index)
    {
        if (_focus == index) return;
        _focus = index;
        for (int i = 0; i < 4; i++)
            _model.Wheels[i].Highlight(index == i * 2, index == i * 2 + 1);
        _overlay.InvalidateVisual();
    }

    private void PositionCamera()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        double ca = Math.Cos(_azimuth), sa = Math.Sin(_azimuth);
        double ce = Math.Cos(_elevation), se = Math.Sin(_elevation);
        var eye = new Vector3D(ca * ce, sa * ce, se);
        _right = new(-sa, ca, 0);
        _down = new(ca * se, sa * se, -ce);
        _scale = Math.Min(Math.Max(80, ActualWidth - LabelWidth * 2 - 20) / .65,
            ActualHeight / (.73 * se + .24 * ce + .035)) * _zoom;
        _camera.Position = new Point3D(0, 0, CenterZ) + eye;
        _camera.LookDirection = -eye;
        _camera.Width = ActualWidth / _scale;
        InvalidateVisual();
        _overlay.InvalidateVisual();
    }

    private Point Project(double x, double y, double z)
    {
        var v = new Vector3D(x, y, z - CenterZ);
        return new(ActualWidth / 2 + _scale * Vector3D.DotProduct(v, _right),
                   ActualHeight / 2 + _scale * Vector3D.DotProduct(v, _down));
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var grid = new Pen(BrushOf(0xdce8ef), .6);
        for (double x = ActualWidth / 2 % 24; x < ActualWidth; x += 24)
            dc.DrawLine(grid, new(x, 0), new(x, ActualHeight));
        for (double y = ActualHeight / 2 % 24; y < ActualHeight; y += 24)
            dc.DrawLine(grid, new(0, y), new(ActualWidth, y));

        var shadow = new RadialGradientBrush(Color.FromArgb(75, 22, 48, 75), Color.FromArgb(0, 22, 48, 75));
        double depth = Math.Sin(_elevation);
        dc.DrawEllipse(shadow, null, Project(0, 0, 0), .38 * _scale, .38 * depth * _scale);
        foreach (var wheel in _model.Wheels)
            dc.DrawEllipse(shadow, null, Project(wheel.X, wheel.Y, 0), .105 * _scale, .095 * depth * _scale);
    }

    private static SolidColorBrush BrushOf(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush Ink = BrushOf(0x1c354f), Muted = BrushOf(0x526d85), Neutral = BrushOf(0x9aafc1);
    private static readonly Brush Green = BrushOf(0x00ac87), Red = BrushOf(0xcc2441), Blue = BrushOf(0x246ac0), Amber = BrushOf(0xa96011);
    private static readonly Brush Line = BrushOf(0xbfd1de), Fault = BrushOf(0xfff1f3), Hover = BrushOf(0xe8f2ff);
    private static readonly Typeface Regular = new("Microsoft YaHei UI");
    private static readonly Typeface Bold = new(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private readonly Dictionary<(string, Brush, bool, int), FormattedText> _labels = [];
    private double _dpi;
    private double LabelWidth => ActualWidth < 465 ? 80 : 104;

    private void Caption(DrawingContext dc, string value, Brush brush, double x, double y, bool bold = false, bool right = false, int fontSize = 11)
    {
        var key = (value, brush, bold, fontSize);
        if (!_labels.TryGetValue(key, out var text))
        {
            text = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                bold ? Bold : Regular, fontSize, brush, _dpi);
            _labels[key] = text;
        }
        dc.DrawText(text, new Point(Math.Round(right ? x - text.Width : x), Math.Round(y - text.Height / 2)));
    }

    private void DrawOverlay(DrawingContext dc)
    {
        if (_scale <= 0) return;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_dpi != dpi) { _dpi = dpi; _labels.Clear(); }

        // 标注始终在左右各两块，旋转时按投影位置重新分配，背面的电机也可读。
        var ordered = Enumerable.Range(0, 4).Select(i =>
        {
            var wheel = _model.Wheels[i];
            return (Index: i, Top: Project(wheel.X, wheel.Y, .218));
        }).OrderBy(c => c.Top.X).ToArray();
        for (int i = 0; i < 4; i += 2)
        {
            if (ordered[i].Top.Y > ordered[i + 1].Top.Y)
                (ordered[i], ordered[i + 1]) = (ordered[i + 1], ordered[i]);
        }
        for (int i = 0; i < 4; i++)
            DrawLabel(dc, ordered[i].Index, ordered[i].Top, i >= 2, i % 2 == 1);

        foreach (var target in _targets)
            if (target.Index != _focus) DrawLeader(dc, target, false);
        if (_focus != -1) DrawLeader(dc, _targets[_focus], true);
        foreach (var e in _effects) DrawEffect(dc, e);
    }

    private void DrawLabel(DrawingContext dc, int index, Point top, bool right, bool lower)
    {
        var wheel = _model.Wheels[index];
        double w = LabelWidth;
        double x = right ? ActualWidth - w - 9 : 9;
        double y = Math.Round(ActualHeight * (lower ? .79 : .21));
        bool fault = wheel.Steer == false || wheel.Drive == false;
        dc.DrawRoundedRectangle(fault ? Fault : Brushes.White, new Pen(fault ? Red : Line, 1),
            new(x, y - 36, w, 72), 7, 7);
        Caption(dc, Names[index], fault ? Red : Ink, x + 8, y - 22, true, fontSize: 12);
        if (w > 90) Caption(dc, "ID " + MotorIds[index], Muted, x + 37, y - 22);
        string angle = wheel.HasAngle ? Math.Round(wheel.Yaw * 180 / Math.PI) + "°" : "—";
        Caption(dc, angle, Muted, x + w - 8, y - 22, right: true);
        dc.DrawLine(new Pen(Line, .7), new(x + 7, y - 10), new(x + w - 7, y - 10));

        // 选择朝向观察者的轴端。舵角变化时引线随轮毂运动。
        double side = Math.Sin(_azimuth - wheel.Yaw) >= 0 ? 1 : -1;
        var hub = Project(wheel.X - Math.Sin(wheel.Yaw) * .038 * side,
                          wheel.Y + Math.Cos(wheel.Yaw) * .038 * side, .058);
        for (int j = 0; j < 2; j++)
        {
            bool drive = j == 1;
            bool? online = drive ? wheel.Drive : wheel.Steer;
            Brush color = online == false ? Red : drive ? Amber : Blue;
            double rowY = y + 2 + j * 20;
            int id = 2 * index + j;
            var row = new Rect(x + 3, rowY - 9, w - 6, 18);
            if (_focus == id) dc.DrawRoundedRectangle(Hover, null, row, 3, 3);
            dc.DrawEllipse(online == true ? Green : online == false ? Red : Neutral, null, new(x + 10, rowY), 3.5, 3.5);
            string label = drive ? "行走" : "舵向";
            if (w > 90) label += drive ? " M3508" : " GM6020";
            Caption(dc, label, color, x + 18, rowY, true);
            if (w <= 90) Caption(dc, "ID" + MotorIds[index], color, x + w - 7, rowY, right: true);
            var tip = drive ? hub : new Point(top.X + (right ? 1 : -1) * .038 * _scale, top.Y);
            _targets[id] = new Target(id, new(right ? x : x + w, rowY), tip, row, color);
        }
    }

    private void DrawLeader(DrawingContext dc, Target target, bool selected)
    {
        bool drive = target.Index % 2 == 1;
        double weight = selected ? 2.7 : 1.45;
        var pen = new Pen(target.Color, weight) { LineJoin = PenLineJoin.Round };
        if (drive) pen.DashStyle = DashStyles.Dash;
        var path = new StreamGeometry();
        using (var drawing = path.Open())
        {
            drawing.BeginFigure(target.Anchor, false, false);
            drawing.LineTo(new Point(target.Anchor.X * .6 + target.Tip.X * .4, target.Anchor.Y), true, true);
            drawing.LineTo(target.Tip, true, true);
        }
        if (!selected && _focus != -1) dc.PushOpacity(.16);
        dc.DrawGeometry(null, new Pen(Brushes.White, weight + 2), path);
        dc.DrawGeometry(null, pen, path);
        dc.DrawEllipse(target.Color, null, target.Anchor, 2.5, 2.5);
        double r = selected ? 5.5 : 3.6;
        var edge = new Pen(Brushes.White, 1.35);
        if (drive) dc.DrawRectangle(target.Color, edge, new(target.Tip.X - r, target.Tip.Y - r, r * 2, r * 2));
        else dc.DrawEllipse(target.Color, edge, target.Tip, r, r);
        if (!selected && _focus != -1) dc.Pop();
    }

    private static readonly Brush Strike = BrushOf(0xff8616), Collision = BrushOf(0xb067ff);
    private static readonly Brush StrikeLabel = BrushOf(0xab3e00), CollisionLabel = BrushOf(0x6925ae);

    private void DrawEffect(DrawingContext dc, HitEffect e)
    {
        double t = Math.Clamp((Environment.TickCount64 - e.Start) / 1000.0, 0, 1);
        double a = e.Side * Math.PI / 2;
        var center = Project(.247 * Math.Cos(a), .247 * Math.Sin(a), .117);
        double r = Math.Min(48, _scale * .09);
        var pen = new Pen(e.Impact ? Collision : Strike, 3);
        dc.PushOpacity(Math.Min(1, 2 * (1 - t)));
        dc.DrawEllipse(null, pen, center, r * (.3 + t), r * (.3 + t));
        if (e.Impact) dc.DrawEllipse(null, pen, center, r * (.55 + t), r * (.55 + t));
        else
        {
            for (int i = 0; i < 12; i++)
            {
                var ray = new Vector(Math.Cos(i * Math.Tau / 12), Math.Sin(i * Math.Tau / 12)) * r;
                dc.DrawLine(pen, center + ray * (.4 + t), center + ray * (.7 + t + i % 3 * .18));
            }
        }
        dc.DrawRoundedRectangle(e.Impact ? CollisionLabel : StrikeLabel, null,
            new(center.X - 27, center.Y - 12, 54, 24), 5, 5);
        Caption(dc, Sides[e.Side] + (e.Impact ? " 撞击" : " 弹丸"), Brushes.White, center.X - 20, center.Y, true, fontSize: 12);
        dc.Pop();
    }
}
