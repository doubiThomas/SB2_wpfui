using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace SB2;

// 所有曲线使用板端时钟。无效点、遥测缺口和舵角回绕处断线。
internal sealed class TracePlot : FrameworkElement
{
    internal sealed record Series(Brush Color, bool Dash, (long Time, double Value)[] Points, double Jump = double.PositiveInfinity);
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(224,233,242)), 1);
    private static readonly Typeface Typeface = new("Consolas");
    private Series[] curves = [];
    private long end;
    private int seconds = 10, gap;
    public TracePlot() => Height = 170;
    public void Set(long clock, int window, int gapMs, params Series[] data)
    {
        end = clock;
        seconds = window;
        gap = gapMs;
        curves = data;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth - 66, height = ActualHeight - 35;
        if (width < 50 || height < 40) return;
        const int left = 48, top = 10;
        long begin = end - seconds * 1000;
        double min = 0, max = 0;
        foreach (var curve in curves)
            foreach (var p in curve.Points)
                if (p.Time >= begin && p.Time <= end && double.IsFinite(p.Value))
                {
                    min = Math.Min(min, p.Value);
                    max = Math.Max(max, p.Value);
                }
        if (min == max) { min = -1; max = 1; }
        double pad = (max - min) * .08;
        min -= pad;
        max += pad;
        void Label(string s, double x, double y, bool center)
        {
            var label = new FormattedText(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface, 11, Brushes.SlateGray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(label, new(x - (center ? label.Width / 2 : label.Width), y - label.Height / 2));
        }
        for (int i = 0; i <= 4; i++)
        {
            double x = left + width * i / 4, y = top + height * i / 4;
            dc.DrawLine(GridPen, new(left, y), new(left + width, y));
            dc.DrawLine(GridPen, new(x, top), new(x, top + height));
            Label((max - (max - min) * i / 4).ToString("G3", CultureInfo.InvariantCulture), left - 6, y, false);
            Label($"{(i - 4) * seconds / 4.0:0.#}s", x, height + top + 14, true);
        }
        foreach (var curve in curves)
        {
            var geometry = new StreamGeometry();
            using (var ctx = geometry.Open())
            {
                long prev = 0;
                double last = double.NaN;
                foreach (var (time, value) in curve.Points)
                {
                    if (time < begin || time > end || !double.IsFinite(value)) { last = double.NaN; continue; }
                    Point pos = new(left + (time - begin) * width / (end - begin), top + (max - value) * height / (max - min));
                    if (double.IsNaN(last) || time - prev > gap || time < prev || Math.Abs(value - last) > curve.Jump)
                        ctx.BeginFigure(pos, false, false);
                    else ctx.LineTo(pos, true, false);
                    last = value;
                    prev = time;
                }
            }
            geometry.Freeze();
            var pen = new Pen(curve.Color, curve.Dash ? 1.3 : 1.7);
            if (curve.Dash) pen.DashStyle = DashStyles.Dash;
            dc.DrawGeometry(null, pen, geometry);
        }
    }
}
