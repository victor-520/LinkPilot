using System.IO;
using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 按本地日期和采样小时保存软件流量增量，组件路径仅用于本次会话内差分
/// </summary>
internal sealed class TrafficHistory
{
    #region Field
    /// <summary>
    /// 保存每日流量 JSON 文件的目录
    /// </summary>
    private readonly string directory;

    /// <summary>
    /// 用组件路径记录上一份样本，以便计算本次会话增量
    /// </summary>
    private readonly Dictionary<string, ProcessTrafficCounter> previous = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    /// 自上次保存后发生变更的日期
    /// </summary>
    private readonly HashSet<DateOnly> dirty = [];

    /// <summary>
    /// 无法读取的历史日期；这些原文件不会被覆盖
    /// </summary>
    private readonly HashSet<DateOnly> unreadable = [];

    /// <summary>
    /// 上次累计流量的本地日期，用于跨日重建差分基线
    /// </summary>
    private DateOnly? lastDay;

    /// <summary>
    /// 当前串行执行的异步历史写入任务，结果为错误提示或空值
    /// </summary>
    private Task<string?> writing = Task.FromResult<string?>(null);

    /// <summary>
    /// 当前写入任务对应的待保存日期，用于失败后重新标记
    /// </summary>
    private DateOnly[] pending = [];
    #endregion

    #region Prop
    /// <summary>
    /// 已加载或本次运行中创建的每日统计
    /// </summary>
    internal Dictionary<DateOnly, Day> Days { get; } = [];

    /// <summary>
    /// 最近的历史读取或写入问题提示
    /// </summary>
    internal string Warning { get; private set; } = "";
    #endregion

    #region Ctor
    /// <summary>
    /// 从应用数据目录加载最近 31 天的历史，并保留无法读取日期的原文件
    /// </summary>
    /// <param name="root">应用数据根目录</param>
    internal TrafficHistory(string root)
    {
        directory = Path.Combine(root, "Traffic");
        var today = DateOnly.FromDateTime(DateTime.Now);
        for (int i = 0; i < 31; i++)
        {
            var date = today.AddDays(-i);
            try
            {
                var file = FileName(date);
                if (!File.Exists(file))
                    continue;
                var day = JsonSerializer.Deserialize<Day>(File.ReadAllBytes(file));
                if (
                    day?.Entries == null
                    || day.Entries.Any(x =>
                        x == null
                        || string.IsNullOrEmpty(x.Id)
                        || x.Name == null
                        || x.Component == null
                        || x.Hour is < 0 or > 23
                        || x.Down < 0
                        || x.Up < 0
                    )
                    || day.Entries.DistinctBy(x => (x.Id, x.Hour, x.Component)).Count()
                        != day.Entries.Count
                    || day.Entries.Sum(x => (decimal)x.Down + x.Up) > long.MaxValue / 32
                )
                    throw new InvalidDataException();
                Days[date] = day;
            }
            catch (Exception)
            {
                unreadable.Add(date);
                Warning = "异常日期只在内存统计，原文件已保留";
            }
        }
    }
    #endregion

    #region 采样与持久化
    /// <summary>
    /// 生成指定本地日期对应的历史文件路径
    /// </summary>
    /// <param name="date">历史记录日期</param>
    /// <returns>该日期的 JSON 文件完整路径</returns>
    private string FileName(DateOnly date) =>
        Path.Combine(
            directory,
            date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".json"
        );

    /// <summary>
    /// 清除会话内的组件差分基线，不更改已保存的历史累计
    /// </summary>
    internal void Reset() => previous.Clear();

    /// <summary>
    /// 根据完整采样快照累计到本地日期和小时，并标记历史待保存
    /// </summary>
    /// <param name="snapshot">当前进程流量快照</param>
    /// <param name="apps">当前软件分组及各组件累计计数</param>
    internal void Add(ProcessTrafficSnapshot snapshot, IReadOnlyList<SoftwareTrafficReading> apps)
    {
        var date = DateOnly.FromDateTime(snapshot.LocalTime.DateTime);
        if (lastDay != date)
        {
            Reset();
            lastDay = date;
        }
        if (!Days.TryGetValue(date, out var day))
            Days[date] = day = new();
        day.Incomplete |= snapshot.EventsLost > 0;
        var hour = snapshot.LocalTime.Hour;
        var index = day.Entries.Where(x => x.Hour == hour).ToDictionary(x => (x.Id, x.Component));
        foreach (var app in apps)
        foreach (var part in app.Components)
        {
            previous.TryGetValue(part.Path, out var old);
            previous[part.Path] = part;
            long down = Math.Max(0, part.Received - (old?.Received ?? 0)),
                up = Math.Max(0, part.Sent - (old?.Sent ?? 0));
            if (down + up == 0)
                continue;
            var key = (app.Id, Path.GetFileName(part.Path));
            if (!index.TryGetValue(key, out var entry))
            {
                index[key] = entry = new(app.Id, app.Name, key.Item2, hour);
                day.Entries.Add(entry);
            }
            entry.Down += down;
            entry.Up += up;
        }
        if (!unreadable.Contains(date))
            dirty.Add(date);
    }

    /// <summary>
    /// 后台串行替换每日文件，失败后保留待写日期；关闭时等待最后一次写入
    /// </summary>
    /// <param name="closing">是否在返回前等待本次写入完成</param>
    internal void Save(bool closing = false)
    {
        if (!closing && !writing.IsCompleted)
            return;
        Finish();
        if (dirty.Count == 0)
            return;
        pending = dirty.ToArray();
        dirty.Clear();
        var files = pending
            .Select(d => (File: FileName(d), Data: JsonSerializer.SerializeToUtf8Bytes(Days[d])))
            .ToArray();
        writing = Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                foreach (var (file, data) in files)
                {
                    File.WriteAllBytes(file + ".new", data);
                    File.Move(file + ".new", file, true);
                }
                return (string?)null;
            }
            catch (Exception e)
            {
                return "历史保存失败 · " + e.Message;
            }
        });
        if (closing)
            Finish();
    }

    /// <summary>
    /// 等待当前写入完成，并在失败时恢复待保存日期标记
    /// </summary>
    private void Finish()
    {
        var error = writing.GetAwaiter().GetResult();
        if (error != null)
            dirty.UnionWith(pending);
        Warning = error ?? (unreadable.Count > 0 ? "异常日期只在内存统计，原文件已保留" : "");
    }
    #endregion

    #region 嵌套类型
    /// <summary>
    /// 本地日期对应的小时流量条目和完整性标记
    /// </summary>
    internal sealed class Day
    {
        #region Prop
        /// <summary>
        /// 当日统计是否因事件丢失而不完整
        /// </summary>
        public bool Incomplete { get; set; }

        /// <summary>
        /// 当日按软件、组件名称和小时累计的流量条目
        /// </summary>
        public List<Entry> Entries { get; set; } = [];
        #endregion
    }

    /// <summary>
    /// 单个软件组件在某一本地小时内的收发流量汇总
    /// </summary>
    /// <param name="Id">软件分组标识</param>
    /// <param name="Name">软件显示名称</param>
    /// <param name="Component">组件文件名</param>
    /// <param name="Hour">本地小时，范围为 0 到 23</param>
    internal sealed record Entry(string Id, string Name, string Component, int Hour)
    {
        #region Prop
        /// <summary>
        /// 接收累计字节数
        /// </summary>
        /// <summary>
        /// 接收字节累计值
        /// </summary>
        public long Down { get; set; }

        /// <summary>
        /// 发送字节累计值
        /// </summary>
        public long Up { get; set; }
        #endregion
    }
    #endregion
}
