using System.Windows;
using System.Windows.Media;

namespace LinkPilot;

/// <summary>固定绘图边界，双线共用纵轴，缺失样本断开。</summary>
internal static class TrafficCharts
{
    #region Field
    private static readonly Brush[] colors =
    {
        Brushes.DeepSkyBlue,
        Brushes.MediumPurple,
        Brushes.Turquoise,
        Brushes.Goldenrod,
        Brushes.SlateGray,
    };
    #endregion

    #region 图表
    internal static DrawingImage Trend(
        IEnumerable<(double Down, double Up)> samples,
        int capacity,
        bool grid = false
    )
    {
        var data = samples.TakeLast(capacity).ToArray();
        var max = Math.Max(1, data.Select(p => Math.Max(p.Down, p.Up)).DefaultIfEmpty().Max());
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 400, 120));
            if (grid)
                for (int i = 0; i <= 4; i++)
                    dc.DrawLine(
                        new Pen(new SolidColorBrush(Color.FromRgb(42, 63, 86)), .7),
                        new Point(0, i * 30),
                        new Point(400, i * 30)
                    );
            for (int line = 0; line < 2; line++)
            {
                var pen = new Pen(colors[line], grid ? 2 : 5);
                Point? last = null;
                for (int i = 0; i < data.Length; i++)
                {
                    var v = line == 0 ? data[i].Down : data[i].Up;
                    if (v < 0)
                    {
                        last = null;
                        continue;
                    }
                    var point = new Point(
                        (capacity - data.Length + i) * 400d / (capacity - 1),
                        116 - 112 * v / max
                    );
                    if (last.HasValue)
                        dc.DrawLine(pen, last.Value, point);
                    else
                        dc.DrawEllipse(colors[line], null, point, 2, 2);
                    last = point;
                }
            }
        }
        return Image(group);
    }

    internal static DrawingImage Ring(IEnumerable<double> shares)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            var center = new Point(50, 50);
            dc.DrawEllipse(null, new Pen(Brushes.SlateGray, 12), center, 43, 43);
            double angle = -Math.PI / 2;
            int i = 0;
            foreach (var share in shares.Take(4))
            {
                var path = new StreamGeometry();
                Point At(double a) => new(50 + 43 * Math.Cos(a), 50 + 43 * Math.Sin(a));
                using (var ctx = path.Open())
                {
                    ctx.BeginFigure(At(angle), false, false);
                    angle += Math.Min(.999999, share) * Math.Tau;
                    ctx.ArcTo(
                        At(angle),
                        new Size(43, 43),
                        0,
                        share > .5,
                        SweepDirection.Clockwise,
                        true,
                        false
                    );
                }
                dc.DrawGeometry(null, new Pen(colors[i++], 12), path);
            }
        }
        return Image(group);
    }

    private static DrawingImage Image(DrawingGroup group)
    {
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
    #endregion
}
