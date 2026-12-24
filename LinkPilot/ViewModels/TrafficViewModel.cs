using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 可选择的网卡范围；物理与虚拟网卡分别汇总，其他标识对应单一接口
/// </summary>
/// <param name="Id">网卡标识；空字符串表示汇总范围</param>
/// <param name="Name">选择列表中的显示名称</param>
public sealed record NetworkChoice(string Id, string Name);

/// <summary>
/// 独立于网络控制会话的整机统计，后台读取、UI 线程发布，切换范围恢复各自的今日累计
/// </summary>
public sealed class TrafficViewModel : Observable, IDisposable
{
    #region Field
    /// <summary>
    /// 每秒触发一次整机网卡采样
    /// </summary>
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>
    /// 为采样间隔提供不受系统时间调整影响的单调时钟
    /// </summary>
    private readonly Stopwatch clock = Stopwatch.StartNew();

    /// <summary>
    /// 按网卡范围恢复当日累计并计算本次实时速率
    /// </summary>
    private readonly MachineTrafficHistory history;

    /// <summary>下次按分钟归档的单调时刻。</summary>
    private TimeSpan nextSave = TimeSpan.FromMinutes(1);

    /// <summary>切换范围后丢弃尚未发布的旧样本。</summary>
    private int generation;

    /// <summary>读取异常时保护原存档，并显示原因。</summary>
    private readonly string? loadError;

    /// <summary>
    /// 当前所选网卡范围的最新采样结果
    /// </summary>
    private TrafficReading reading = new(0, 0, 0, 0, false, 0);

    /// <summary>
    /// 当前范围是否有可读取的网卡计数
    /// </summary>
    private bool available;

    /// <summary>
    /// 视图模型是否已释放，释放后丢弃后台采样结果
    /// </summary>
    private bool disposed;

    /// <summary>
    /// 当前采集状态及可能的不完整提示
    /// </summary>
    private string state = "正在读取网卡…";

    /// <summary>
    /// 是否已有采样任务在运行，避免定时器重入
    /// </summary>
    private bool sampling;

    /// <summary>
    /// 当前选中的网卡范围
    /// </summary>
    private NetworkChoice selected;

    /// <summary>
    /// 当前范围中成功读取的网卡名称
    /// </summary>
    private string adapters = "等待首个样本";

    /// <summary>
    /// 最近一次采样完成的本地时刻文本
    /// </summary>
    private string updated = "—";

    #endregion
    #region Prop
    /// <summary>
    /// 当前范围的原始累计值和速率结果，供分析视图读取
    /// </summary>
    internal TrafficReading Latest => reading;

    /// <summary>
    /// 当前范围内成功读取的网卡名称
    /// </summary>
    public string Adapters => adapters;

    /// <summary>
    /// 当日累计统计日期、范围和采样缺口数量
    /// </summary>
    public string Coverage =>
        $"{DateTime.Now:yyyy-MM-dd} · 今日网卡原始累计 / 当前范围 · {reading.Gaps} 个采样缺口";

    /// <summary>
    /// 当前下载速率；无可用速率时显示占位符
    /// </summary>
    public string Download =>
        available && reading.HasRate ? FormatBytes(reading.Download) + "/s" : "—";

    /// <summary>
    /// 默认汇总物理网卡，虚拟网卡单列，未知类型保留单网卡入口
    /// </summary>
    public ObservableCollection<NetworkChoice> Interfaces { get; } =
    [new("physical", "全部物理网卡"), new("virtual", "全部虚拟网卡")];

    /// <summary>
    /// 当前范围内当日接收字节数的格式化文本
    /// </summary>
    public string Received => FormatBytes(reading.Received);

    /// <summary>
    /// 获取或设置当前统计范围；切换后恢复该范围的今日累计
    /// </summary>
    public NetworkChoice Selected
    {
        get => selected;
        set
        {
            if (value == null || selected == value)
                return;
            selected = value;
            generation++;
            history.Select(value, DateOnly.FromDateTime(DateTime.Now));
            reading = history.Restored;
            available = false;
            state = "范围已切换，已恢复今日累计，等待新基线";
            adapters = "等待当前范围采样";
            updated = "—";
            Notify();
            Publish();
        }
    }

    /// <summary>
    /// 当前范围内当日发送字节数的格式化文本
    /// </summary>
    public string Sent => FormatBytes(reading.Sent);

    /// <summary>
    /// 当前上传和下载速率的组合文本
    /// </summary>
    public string Speed => $"↑ {Upload}  /  ↓ {Download}";

    /// <summary>
    /// 当前采集状态文本
    /// </summary>
    public string State => state;

    /// <summary>
    /// 当前范围内当日收发字节总数的格式化文本
    /// </summary>
    public string Total => FormatBytes((double)reading.Received + reading.Sent);

    /// <summary>
    /// 最近一次采样完成的本地时间文本
    /// </summary>
    public string Updated => updated;

    /// <summary>
    /// 当前上传速率；无可用速率时显示占位符
    /// </summary>
    public string Upload => available && reading.HasRate ? FormatBytes(reading.Upload) + "/s" : "—";

    #endregion
    #region Ctor
    /// <summary>
    /// 初始化整机流量采样并启动一秒定时刷新
    /// </summary>
    public TrafficViewModel()
        : this(null) { }

    /// <summary>在首次采样前恢复当天整机累计。</summary>
    /// <param name="isolatedRoot">检查模式使用独立目录，正常运行使用配置目录。</param>
    internal TrafficViewModel(string? isolatedRoot)
    {
        var root = isolatedRoot ?? new ConfigStore().DirectoryPath;
        try
        {
            history = new(root);
        }
        catch (Exception error)
        {
            loadError = "整机历史读取失败，已保留原文件：" + error.Message;
            history = new(root, recovery: true);
        }
        selected = history.Selected;
        if (selected.Id.Length == 0)
        {
            selected = Interfaces[0];
            history.Select(selected, DateOnly.FromDateTime(DateTime.Now));
        }
        else if (!Interfaces.Any(x => x.Id == selected.Id))
            Interfaces.Add(selected);
        else
            selected = Interfaces.First(x => x.Id == selected.Id);
        reading = history.Restored;
        timer.Tick += OnTick;
        timer.Start();
        _ = SampleAsync();
    }

    #endregion
    #region Override IDisposable
    /// <inheritdoc />
    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        timer.Tick -= OnTick;
    }

    #endregion
    #region 流量采样
    /// <summary>物理和虚拟汇总互斥，未识别驱动只计入显式选择的单接口。</summary>
    /// <param name="counter">当前网卡的系统计数。</param>
    /// <param name="scope">选中的统计范围。</param>
    /// <returns>网卡是否属于当前范围。</returns>
    private static bool Includes(NetworkCounter counter, string scope) =>
        scope switch
        {
            "physical" => counter.Physical == true,
            "virtual" => counter.Physical == false,
            _ => counter.Id == scope,
        };

    /// <summary>退出前读取最后一份网卡计数并等待写入完成，失败交由退出入口提示。</summary>
    internal void CommitForExit()
    {
        generation++;

        try
        {
            var sample = NetworkTrafficSampler.Capture(clock);
            var counters = sample.Counters.Where(x => Includes(x, Selected.Id)).ToArray();
            reading = history.Update(counters, sample.LocalTime, sample.Elapsed);
        }
        finally
        {
            history.Save();
        }
    }

    /// <summary>
    /// 按二进制字节单位显示，速率由调用方补充每秒单位
    /// </summary>
    /// <param name="bytes">非负字节数或每秒字节数</param>
    /// <returns>带 B / KiB / MiB / GiB / TiB 单位的文本</returns>
    internal static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        var unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1)
        {
            bytes /= 1024;
            unit++;
        }
        return bytes.ToString(unit == 0 ? "0" : "0.##", CultureInfo.CurrentCulture)
            + " "
            + units[unit];
    }

    /// <summary>
    /// 驱动独立采样，避免扫描和规则操作影响统计节奏
    /// </summary>
    private async void OnTick(object? sender, EventArgs e) => await SampleAsync();

    /// <summary>
    /// 同步依赖同一采样结果的显示属性
    /// </summary>
    private void Publish()
    {
        foreach (
            var name in new[]
            {
                nameof(Download),
                nameof(Upload),
                nameof(Speed),
                nameof(Total),
                nameof(Received),
                nameof(Sent),
                nameof(State),
                nameof(Adapters),
                nameof(Updated),
                nameof(Coverage),
            }
        )
            Notify(name);
    }

    /// <summary>
    /// 串行采样；失败时清除旧基线，退出后丢弃仍在完成的后台结果
    /// </summary>
    private async Task SampleAsync()
    {
        if (sampling || disposed)
            return;
        sampling = true;
        var scope = Selected.Id;
        var currentGeneration = generation;
        try
        {
            var sample = await Task.Run(() => NetworkTrafficSampler.Capture(clock));
            if (disposed || currentGeneration != generation)
                return;
            foreach (var counter in sample.Counters)
            {
                if (!Interfaces.Any(x => x.Id == counter.Id))
                    Interfaces.Add(
                        new(
                            counter.Id,
                            counter.Name
                                + (
                                    counter.Physical switch
                                    {
                                        true => "（物理）",
                                        false => "（虚拟）",
                                        null => "（类型未知）",
                                    }
                                )
                        )
                    );
            }
            var counters = sample.Counters.Where(x => Includes(x, scope)).ToArray();
            reading = history.Update(counters, sample.LocalTime, sample.Elapsed);
            available = counters.Length > 0;
            state =
                !available ? "无可读取的已连接网卡"
                : reading.HasRate ? "正在采集 · 约每秒刷新"
                : "基线已建立，等待下个有效样本";
            if (sample.Failed > 0)
                state += $" · {sample.Failed} 个网卡读取失败，统计可能不完整";
            adapters =
                counters.Length == 0
                    ? "当前范围无连接；曾发现的网卡仍保留在选择列表"
                    : string.Join("、", counters.Select(x => x.Name));
            updated = sample.LocalTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            Publish();
        }
        catch (Exception e)
        {
            if (disposed || currentGeneration != generation)
                return;
            reading = history.Update([], DateTimeOffset.Now, clock.Elapsed);
            available = false;
            state = "采集失败，将自动重试：" + e.Message;
            Publish();
        }
        finally
        {
            if (!disposed && currentGeneration == generation)
            {
                if (loadError != null)
                    state = loadError;
                if (clock.Elapsed >= nextSave)
                {
                    try
                    {
                        history.Save();
                    }
                    catch (Exception error)
                    {
                        state = "整机归档失败，将重试：" + error.Message;
                    }
                    nextSave = clock.Elapsed + TimeSpan.FromMinutes(1);
                }
                Notify(nameof(State));
            }
            sampling = false;
        }
    }
    #endregion
}
