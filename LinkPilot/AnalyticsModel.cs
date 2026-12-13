using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Media;
using LinkPilot.Core;
using static LinkPilot.TrafficViewModel;

namespace LinkPilot;

public sealed class AnalyticsModel : Observable, IDisposable
{
    #region Field
    private Dictionary<string, ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IEnumerable<AppRow>> softwareRows;
    private readonly TrafficHistory history;
    private readonly SoftwareTrafficViewModel monitor;
    private readonly TrafficViewModel machine;
    private readonly Queue<(double Down, double Up)> rates = [];
    private readonly Dictionary<string, Queue<(double Down, double Up)>> trends = new(
        StringComparer.OrdinalIgnoreCase
    );
    private DateOnly today = DateOnly.FromDateTime(DateTime.Now);
    private DateTime nextWrite;
    private string search = "";
    private int period;
    private string? selected;
    #endregion

    #region Prop
    public ObservableCollection<UsageRow> Rows { get; } = [];
    public UsageRow[] Top { get; private set; } = [];
    public UsageRow? Detail { get; private set; }
    public ActionCommand Inspect { get; }
    public ActionCommand Close { get; }
    public DrawingImage? Curve { get; private set; }
    public DrawingImage? Ring { get; private set; }
    public DrawingImage? DetailCurve { get; private set; }
    public string Scale { get; private set; } = "—";
    public string TodayTotal { get; private set; } = "—";
    public string Active { get; private set; } = "—";
    public string Summary { get; private set; } = "";
    public string Notice { get; private set; } = "";
    public bool ShowLive => period != 1;
    public string Axis =>
        period < 2 || (period == 3 && today.Day == 1)
            ? "每小时流量 · 00 至 23 时"
            : "每日流量 · 首日至今天";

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
    public void Dispose()
    {
        monitor.Sampled -= Sample;
        monitor.Updated -= Stopped;
        machine.PropertyChanged -= MachineChanged;
        history.Save(true);
    }
    #endregion

    #region 采样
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
            trends.Clear();
            Refresh();
        }
    }

    private static void Push(Queue<(double Down, double Up)> q, (double, double) point)
    {
        q.Enqueue(point);
        if (q.Count > 60)
            q.Dequeue();
    }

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

    internal void Sample(
        ProcessTrafficSnapshot snapshot,
        IReadOnlyList<SoftwareTrafficReading> apps
    )
    {
        var date = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
        if (date != today)
            trends.Clear();
        today = date;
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
        if (DateTime.UtcNow >= nextWrite)
        {
            history.Save();
            nextWrite = DateTime.UtcNow.AddSeconds(30);
        }
        Refresh();
    }
    #endregion

    #region 排行与详情
    internal void ReloadIcons()
    {
        icons = softwareRows()
            .DistinctBy(a => a.Group.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(a => a.Group.Id, a => a.Icon, StringComparer.OrdinalIgnoreCase);
        Refresh();
    }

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
        var items = days.SelectMany(d => d.Value.Entries.Select(e => (Date: d.Key, Item: e)))
            .ToArray();
        var total = items.Sum(x => x.Item.Down + x.Item.Up);
        Summary =
            days.Length == 0
                ? "此时段暂无监测记录"
                : $"已归属 {FormatBytes(total)} · {days.Length} 天有记录";
        Notice =
            history.Warning.Length > 0 ? history.Warning
            : days.Any(x => x.Value.Incomplete) ? "存在丢失事件，统计不完整"
            : "仅含监测期间已归属流量，代理可能重复计入";
        var current = history.Days.GetValueOrDefault(today);
        TodayTotal = current == null ? "—" : FormatBytes(current.Entries.Sum(x => x.Down + x.Up));
        var top =
            current
                ?.Entries.GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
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

public sealed class UsageRow(string id) : Observable
{
    #region Prop
    public string Id => id;
    public ImageSource? Icon { get; internal set; }
    public Brush Accent =>
        Rank switch
        {
            1 => Brushes.DeepSkyBlue,
            2 => Brushes.MediumPurple,
            3 => Brushes.Turquoise,
            4 => Brushes.Goldenrod,
            _ => Brushes.SlateGray,
        };
    public int Rank { get; internal set; }
    public string Name { get; internal set; } = "";
    public long Down { get; internal set; }
    public long Up { get; internal set; }
    public long Bytes { get; internal set; }
    public double Share { get; internal set; }
    public string ShareLabel => Share is > 0 and < 0.001 ? "<0.1%" : Share.ToString("P1");
    public string Total => FormatBytes(Bytes);
    public string Download => FormatBytes(Down);
    public string Upload => FormatBytes(Up);
    public string Speed { get; internal set; } = "—";
    public DrawingImage? Spark { get; internal set; }
    public UsageRow[] Parts { get; internal set; } = [];
    #endregion
    #region MethodExternalUsing
    internal void Publish() => Notify(string.Empty);
    #endregion
}
