using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows.Threading;
using LinkPilot.Core;

namespace LinkPilot;

/// <summary>
/// 可选择的网卡范围；空标识表示汇总全部已连接的非回环网卡
/// </summary>
public sealed record NetworkChoice(string Id, string Name);

/// <summary>
/// 独立于网络控制会话的整机统计，后台读取、UI 线程发布，切换范围重建今日采集累计
/// </summary>
public sealed class TrafficViewModel : Observable, IDisposable
{
    #region Field
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TrafficAccumulator accumulator = new();
    private TrafficReading reading = new(0, 0, 0, 0, false, 0);
    private bool available;
    private bool disposed;
    private string state = "正在读取网卡…";
    private bool sampling;
    private NetworkChoice selected;
    private string adapters = "等待首个样本";
    private string updated = "—";

    #endregion
    #region Prop
    internal TrafficReading Latest => reading;
    public string Adapters => adapters;
    public string Coverage =>
        $"{DateTime.Now:yyyy-MM-dd} · 本次运行 / 当前范围 · {reading.Gaps} 个采样缺口";
    public string Download =>
        available && reading.HasRate ? FormatBytes(reading.Download) + "/s" : "—";
    public ObservableCollection<NetworkChoice> Interfaces { get; } = [new("", "全部已连接网卡")];
    public string Received => FormatBytes(reading.Received);

    public NetworkChoice Selected
    {
        get => selected;
        set
        {
            if (value == null || selected == value)
                return;
            selected = value;
            accumulator = new();
            reading = new(0, 0, 0, 0, false, 0);
            available = false;
            state = "范围已切换，等待新基线；累计已清零";
            adapters = "等待当前范围采样";
            updated = "—";
            Notify();
            Publish();
        }
    }
    public string Sent => FormatBytes(reading.Sent);
    public string Speed => $"↑ {Upload}  /  ↓ {Download}";
    public string State => state;
    public string Total => FormatBytes((double)reading.Received + reading.Sent);
    public string Updated => updated;
    public string Upload => available && reading.HasRate ? FormatBytes(reading.Upload) + "/s" : "—";

    #endregion
    #region Ctor
    public TrafficViewModel()
    {
        selected = Interfaces[0];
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
        var currentAccumulator = accumulator;
        try
        {
            var sample = await Task.Run(() => NetworkTrafficSampler.Capture(clock));
            if (disposed || !ReferenceEquals(currentAccumulator, accumulator))
                return;
            foreach (var counter in sample.Counters)
            {
                if (!Interfaces.Any(x => x.Id == counter.Id))
                    Interfaces.Add(new(counter.Id, counter.Name));
            }
            var counters = sample.Counters.Where(x => scope.Length == 0 || x.Id == scope).ToArray();
            reading = accumulator.Update(counters, sample.LocalTime, sample.Elapsed);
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
            if (disposed || !ReferenceEquals(currentAccumulator, accumulator))
                return;
            reading = accumulator.Update([], DateTimeOffset.Now, clock.Elapsed);
            available = false;
            state = "采集失败，将自动重试：" + e.Message;
            Publish();
        }
        finally
        {
            sampling = false;
        }
    }
    #endregion
}
