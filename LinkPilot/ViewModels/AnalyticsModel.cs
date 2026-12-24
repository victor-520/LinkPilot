using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using LinkPilot.Core;
using static LinkPilot.TrafficViewModel;

namespace LinkPilot;

/// <summary>
/// 汇总软件流量历史、当日排行和实时趋势，并提供分析页面命令
/// </summary>
public sealed class AnalyticsModel : Observable, IDisposable
{
    #region Field
    /// <summary>
    /// 按软件标识缓存主界面提供的应用图标
    /// </summary>
    private Dictionary<string, ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 提供主界面当前的软件行，用于刷新分析列表图标
    /// </summary>
    private readonly Func<IEnumerable<AppRow>> softwareRows;

    /// <summary>
    /// 保存并读取按日汇总的软件流量记录
    /// </summary>
    private readonly TrafficHistory history;

    /// <summary>
    /// 提供软件进程流量采样和监测状态
    /// </summary>
    private readonly SoftwareTrafficViewModel monitor;

    /// <summary>
    /// 提供网卡总流量采样和速率
    /// </summary>
    private readonly TrafficViewModel machine;

    /// <summary>
    /// 保留最近 60 个网卡速率采样点
    /// </summary>
    private readonly Queue<(double Down, double Up)> rates = [];

    /// <summary>
    /// 按软件标识保留最近 60 个进程流量速率采样点
    /// </summary>
    private readonly Dictionary<string, Queue<(double Down, double Up)>> trends = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    /// 当前统计所用的本地日期
    /// </summary>
    private DateOnly today = DateOnly.FromDateTime(DateTime.Now);

    /// <summary>
    /// 当前搜索框中的软件名称或组件路径筛选词
    /// </summary>
    private string search = "";

    /// <summary>
    /// 当前选中的统计周期
    /// </summary>
    private int period;

    /// <summary>
    /// 当前选中详情的软件标识；空值表示未选中
    /// </summary>
    private string? selected;
    #endregion

    #region Prop
    /// <summary>
    /// 按统计流量排序并应用搜索条件后的软件行
    /// </summary>
    public ObservableCollection<UsageRow> Rows { get; } = [];

    /// <summary>
    /// 当日流量排名前五的软件行
    /// </summary>
    public UsageRow[] Top { get; private set; } = [];

    /// <summary>
    /// 当前选中软件的统计详情；无选中项时为空
    /// </summary>
    public UsageRow? Detail { get; private set; }

    /// <summary>
    /// 选择软件行并显示对应详情的命令
    /// </summary>
    public ActionCommand Inspect { get; }

    /// <summary>
    /// 关闭当前软件详情的命令
    /// </summary>
    public ActionCommand Close { get; }

    /// <summary>
    /// 网卡最近 60 次采样的速率趋势图
    /// </summary>
    public DrawingImage? Curve { get; private set; }

    /// <summary>
    /// 当前统计周期内各软件流量占比图
    /// </summary>
    public DrawingImage? Ring { get; private set; }

    /// <summary>
    /// 当前详情对应的小时或日期流量趋势图
    /// </summary>
    public DrawingImage? DetailCurve { get; private set; }

    /// <summary>
    /// 网卡速率趋势图纵轴的当前上限
    /// </summary>
    public string Scale { get; private set; } = "—";

    /// <summary>
    /// 当日已记录的软件流量总量
    /// </summary>
    public string TodayTotal { get; private set; } = "—";

    /// <summary>
    /// 当前显示的有流量软件数量；无法计算时显示占位符
    /// </summary>
    public string Active { get; private set; } = "—";

    /// <summary>
    /// 当前统计周期内数据覆盖情况摘要
    /// </summary>
    public string Summary { get; private set; } = "";

    /// <summary>
    /// 当前统计数据的完整性或计量范围提示
    /// </summary>
    public string Notice { get; private set; } = "";

    /// <summary>
    /// 当前周期是否显示实时网卡趋势
    /// </summary>
    public bool ShowLive => period != 1;

    /// <summary>
    /// 当前趋势图的横轴时间刻度说明
    /// </summary>
    public string Axis =>
        period < 2 || (period == 3 && today.Day == 1)
            ? "每小时流量 · 00 至 23 时"
            : "每日流量 · 首日至今天";

    /// <summary>
    /// 获取或设置统计周期；0 为今天，1 为昨天，2 为最近七天，3 为本月
    /// </summary>
    public int Period
    {
        get => period;
        set
        {
            if (value < 0 || period == value)
                return;
            period = value;
            selected = null;
            Notify();
            Refresh();
        }
    }

    /// <summary>
    /// 获取或设置软件名称或组件路径筛选词
    /// </summary>
    public string Search
    {
        get => search;
        set
        {
            search = value.Trim();
            Notify();
            Refresh();
        }
    }
    #endregion

    #region Ctor
    /// <summary>
    /// 连接流量采样源并初始化本地历史记录和分析命令
    /// </summary>
    /// <param name="root">保存流量历史的应用数据目录</param>
    /// <param name="software">软件进程流量视图模型</param>
    /// <param name="traffic">网卡流量视图模型</param>
    /// <param name="softwareRows">获取主界面软件行的函数</param>
    internal AnalyticsModel(
        string root,
        SoftwareTrafficViewModel software,
        TrafficViewModel traffic,
        Func<IEnumerable<AppRow>> softwareRows
    )
    {
        this.softwareRows = softwareRows;
        history = new(root);
        monitor = software;
        monitor.AttachHistory(history);
        machine = traffic;
        Inspect = new(p =>
        {
            selected = (p as UsageRow)?.Id;
            Refresh();
        });
        Close = new(_ =>
        {
            selected = null;
            Refresh();
        });
        monitor.Sampled += Sample;
        monitor.Updated += Stopped;
        machine.PropertyChanged += MachineChanged;
        Refresh();
    }
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 取消采样事件订阅并立即保存流量历史
    /// </summary>
    public void Dispose()
    {
        monitor.Sampled -= Sample;
        monitor.Updated -= Stopped;
        machine.PropertyChanged -= MachineChanged;
        history.Save(true);
    }
    #endregion

    #region 采样
    /// <summary>
    /// 网卡视图模型更新时刷新实时趋势，并在跨日本地日期后重置软件趋势
    /// </summary>
    private void MachineChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(machine.Selected))
            rates.Clear();
        if (e.PropertyName != nameof(machine.Updated))
            return;
        var r = machine.Latest;
        Push(rates, r.HasRate ? (r.Download, r.Upload) : (-1, -1));
        Curve = TrafficCharts.Trend(rates, 60, true);
        Scale = FormatBytes(Math.Max(1, rates.Max(x => Math.Max(x.Down, x.Up)))) + "/s";
        Notify(nameof(Curve));
        Notify(nameof(Scale));
        var now = DateOnly.FromDateTime(DateTime.Now);
        if (today != now)
        {
            today = now;
            monitor.RestoreDay(now);
            trends.Clear();
            Refresh();
        }
    }

    /// <summary>
    /// 将速率采样加入队列并将长度限制为 60 个点
    /// </summary>
    /// <param name="q">待更新的速率队列</param>
    /// <param name="point">下载和上传速率，单位为字节每秒</param>
    private static void Push(Queue<(double Down, double Up)> q, (double, double) point)
    {
        q.Enqueue(point);
        if (q.Count > 60)
            q.Dequeue();
    }

    /// <summary>
    /// 软件监测停止后清除本次趋势并保存历史状态
    /// </summary>
    private void Stopped()
    {
        if (monitor.IsRunning)
            return;
        history.Reset();
        trends.Clear();
        Active = "—";
        history.Save(true);
        Refresh();
    }

    /// <summary>
    /// 接收一份完整的软件流量采样，更新历史、实时趋势和分析结果
    /// </summary>
    /// <param name="snapshot">本次监测的进程流量快照</param>
    /// <param name="apps">按软件归组的当日流量和速率</param>
    internal void Sample(
        ProcessTrafficSnapshot snapshot,
        IReadOnlyList<SoftwareTrafficReading> apps
    )
    {
        var date = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
        if (date != today)
            trends.Clear();
        today = date;
        if (snapshot.Hours == null)
            history.Add(snapshot, apps);
        var activeIds = apps.Where(x => x.Received + x.Sent > 0)
            .Select(x => x.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var missing in trends.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            trends.Remove(missing);
        foreach (var app in apps.Where(a => a.Received + a.Sent > 0))
        {
            if (!trends.TryGetValue(app.Id, out var q))
                trends[app.Id] = q = new();
            Push(q, app.HasRate ? (app.Download, app.Upload) : (-1, -1));
        }
        Active = apps.Any(x => x.HasRate)
            ? apps.Count(x => x.Download + x.Upload > 0).ToString()
            : "—";
        Refresh();
    }
    #endregion

    #region 排行与详情
    /// <summary>
    /// 从主界面软件行重新加载图标并刷新分析列表
    /// </summary>
    internal void ReloadIcons()
    {
        icons = softwareRows()
            .DistinctBy(a => a.Group.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(a => a.Group.Id, a => a.Icon, StringComparer.OrdinalIgnoreCase);
        Refresh();
    }

    /// <summary>
    /// 根据周期、搜索词和详情选择重建统计行及图表
    /// </summary>
    private void Refresh()
    {
        var start = period switch
        {
            1 => today.AddDays(-1),
            2 => today.AddDays(-6),
            3 => today.AddDays(1 - today.Day),
            _ => today,
        };
        var end = period == 1 ? start : today;
        var days = history.Days.Where(x => x.Key >= start && x.Key <= end).ToArray();
        var items = days.SelectMany(d => d.Value.Applications.Select(e => (Date: d.Key, Item: e)))
            .ToArray();
        var total = items.Sum(x => x.Item.Down + x.Item.Up);
        var balance = new TrafficBalance(days.Select(x => x.Value).ToArray());
        Summary =
            days.Length == 0
                ? "此时段暂无监测记录"
                : $"已归属 {FormatBytes(total)} · 整机进程 {FormatBytes(balance.Total)} · {days.Length} 天有记录";
        Notice =
            history.Warning.Length > 0
                ? history.Warning
                : (days.Any(x => x.Value.Incomplete) ? "存在丢事件 · " : "")
                    + balance.Breakdown
                    + " · "
                    + balance.Reference;
        var current = history.Days.GetValueOrDefault(today);
        TodayTotal =
            current == null ? "—" : FormatBytes(current.Applications.Sum(x => x.Down + x.Up));
        var top =
            current
                ?.Applications.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => new UsageRow(g.Key)
                {
                    Icon = icons.GetValueOrDefault(g.Key),
                    Name = g.First().Name,
                    Bytes = g.Sum(x => x.Down + x.Up),
                })
                .OrderByDescending(x => x.Bytes)
                .ToArray() ?? [];
        var sum = top.Sum(x => x.Bytes);
        Top = top.Take(5).ToArray();
        foreach (var row in Top)
            row.Share = sum == 0 ? 0 : (double)row.Bytes / sum;
        var groups = items
            .GroupBy(x => x.Item.Id, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.Item.Down + x.Item.Up))
            .ToArray();
        Ring = TrafficCharts.Ring(
            groups.Select(g => g.Sum(x => (double)x.Item.Down + x.Item.Up) / Math.Max(1, total))
        );
        var existing = Rows.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        int index = 0,
            rank = 0;
        Detail = null;
        foreach (var group in groups)
        {
            rank++;
            var name = group.First().Item.Name;
            if (
                !name.Contains(search, StringComparison.OrdinalIgnoreCase)
                && !group.Any(x =>
                    x.Item.Component.Contains(search, StringComparison.OrdinalIgnoreCase)
                )
            )
                continue;
            if (!existing.TryGetValue(group.Key, out var row))
            {
                row = new(group.Key);
                Rows.Insert(index, row);
            }
            else if (Rows[index] != row)
                Rows.Move(Rows.IndexOf(row), index);
            row.Name = name;
            row.Rank = rank;
            row.Icon = icons.GetValueOrDefault(group.Key);
            row.Down = group.Sum(x => x.Item.Down);
            row.Up = group.Sum(x => x.Item.Up);
            row.Bytes = row.Down + row.Up;
            row.Share = (double)row.Bytes / Math.Max(1, total);
            row.Parts = group
                .GroupBy(x => x.Item.Component, StringComparer.OrdinalIgnoreCase)
                .Select(g => new UsageRow(g.Key)
                {
                    Name = g.Key,
                    Down = g.Sum(x => x.Item.Down),
                    Up = g.Sum(x => x.Item.Up),
                    Bytes = g.Sum(x => x.Item.Down + x.Item.Up),
                })
                .OrderByDescending(x => x.Bytes)
                .ToArray();
            row.Spark = null;
            row.Speed = "—";
            if (end == today && trends.TryGetValue(row.Id, out var q))
            {
                row.Spark = TrafficCharts.Trend(q, 60);
                var last = q.Last();
                if (last.Down >= 0)
                    row.Speed = FormatBytes(last.Down + last.Up) + "/s";
            }
            row.Publish();
            index++;
            if (selected == row.Id)
            {
                Detail = row;
                int count = start == end ? 24 : end.DayNumber - start.DayNumber + 1;
                var points = group
                    .GroupBy(x => start == end ? x.Item.Hour : x.Date.DayNumber - start.DayNumber)
                    .ToDictionary(
                        g => g.Key,
                        g => (g.Sum(x => (double)x.Item.Down), g.Sum(x => (double)x.Item.Up))
                    );
                DetailCurve = TrafficCharts.Trend(
                    Enumerable.Range(0, count).Select(i => points.GetValueOrDefault(i, (-1d, -1d))),
                    count,
                    true
                );
            }
        }
        while (Rows.Count > index)
            Rows.RemoveAt(Rows.Count - 1);
        Notify(string.Empty);
    }
    #endregion
}

/// <summary>
/// 分析列表中的软件或组件统计行
/// </summary>
/// <param name="id">软件或组件的稳定标识</param>
public sealed class UsageRow(string id) : Observable
{
    #region Prop
    /// <summary>
    /// 软件或组件的稳定标识
    /// </summary>
    public string Id => id;

    /// <summary>
    /// 软件或组件图标
    /// </summary>
    public ImageSource? Icon { get; internal set; }

    /// <summary>
    /// 按排名为列表行选择的强调色
    /// </summary>
    public Brush Accent =>
        Rank switch
        {
            1 => Brushes.DeepSkyBlue,
            2 => Brushes.MediumPurple,
            3 => Brushes.Turquoise,
            4 => Brushes.Goldenrod,
            _ => Brushes.SlateGray,
        };

    /// <summary>
    /// 当前统计结果中的排名
    /// </summary>
    public int Rank { get; internal set; }

    /// <summary>
    /// 软件或组件的显示名称
    /// </summary>
    public string Name { get; internal set; } = "";

    /// <summary>
    /// 统计周期内接收的字节数
    /// </summary>
    public long Down { get; internal set; }

    /// <summary>
    /// 统计周期内发送的字节数
    /// </summary>
    public long Up { get; internal set; }

    /// <summary>
    /// 统计周期内收发字节总数
    /// </summary>
    public long Bytes { get; internal set; }

    /// <summary>
    /// 当前行流量占统计总量的比例
    /// </summary>
    public double Share { get; internal set; }

    /// <summary>
    /// 适合界面显示的流量占比文本
    /// </summary>
    public string ShareLabel => Share is > 0 and < 0.001 ? "<0.1%" : Share.ToString("P1");

    /// <summary>
    /// 收发字节总数的格式化文本
    /// </summary>
    public string Total => FormatBytes(Bytes);

    /// <summary>
    /// 接收字节数的格式化文本
    /// </summary>
    public string Download => FormatBytes(Down);

    /// <summary>
    /// 发送字节数的格式化文本
    /// </summary>
    public string Upload => FormatBytes(Up);

    /// <summary>
    /// 最近一次有效采样的总速率文本
    /// </summary>
    public string Speed { get; internal set; } = "—";

    /// <summary>
    /// 最近采样的流量趋势图；无趋势时为空
    /// </summary>
    public DrawingImage? Spark { get; internal set; }

    /// <summary>
    /// 当前软件包含的组件流量明细行
    /// </summary>
    public UsageRow[] Parts { get; internal set; } = [];
    #endregion
    #region 行状态通知
    /// <summary>
    /// 通知界面重新读取该行的全部绑定属性
    /// </summary>
    internal void Publish() => Notify(string.Empty);
    #endregion
}
