using System.Windows;
using System.Windows.Media;

namespace LinkPilot;

/// <summary>
/// 将速率样本绘制为固定尺寸的趋势图或流量占比环图
/// </summary>
internal static class TrafficCharts
{
    #region Field
    /// <summary>
    /// 趋势线和占比环图依次使用的强调色
    /// </summary>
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
    /// <summary>
    /// 绘制下载和上传速率曲线；负值样本会断开对应曲线
    /// </summary>
    /// <param name="samples">按时间顺序排列的下载和上传速率，负值表示无效样本</param>
    /// <param name="capacity">横轴可容纳的采样点数</param>
    /// <param name="grid">是否绘制网格背景</param>
    /// <returns>已冻结、可安全绑定到界面的趋势图像</returns>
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

    /// <summary>
    /// 绘制最多四个软件占比的环形图
    /// </summary>
    /// <param name="shares">按显示顺序排列的流量占比</param>
    /// <returns>已冻结、可安全绑定到界面的占比图像</returns>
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

    /// <summary>
    /// 将绘图组封装为冻结的图像对象，供界面跨线程读取
    /// </summary>
    /// <param name="group">待封装的绘图内容</param>
    /// <returns>冻结后的绘图图像</returns>
    private static DrawingImage Image(DrawingGroup group)
    {
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
    #endregion
}
