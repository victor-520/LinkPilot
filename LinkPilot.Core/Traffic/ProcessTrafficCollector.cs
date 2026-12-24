using System.Diagnostics;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace LinkPilot.Core;

/// <summary>
/// 管理员只读采集 TCP/UDP 的 IPv4/IPv6 收发事件；仅持有本工具随机命名的 ETW 会话
/// </summary>
public sealed class ProcessTrafficCollector : IDisposable
{
    #region Field
    /// <summary>
    /// 保护事件计数、进程映射和失败状态的一致访问
    /// </summary>
    private readonly object gate = new();

    /// <summary>
    /// 计算本次 ETW 会话的单调运行时长
    /// </summary>
    private readonly Stopwatch clock = Stopwatch.StartNew();

    /// <summary>
    /// 按完整程序路径累计的当日网络事件字节
    /// </summary>
    private readonly Dictionary<string, ProcessTrafficCounter> counters = new(
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>
    /// 按进程 ID 缓存进程句柄、路径和启动时刻以识别 PID 重用
    /// </summary>
    private readonly Dictionary<int, (Process Process, string Path, DateTime Started)> processes =
    [];

    /// <summary>
    /// 消费 ETW 事件的专用后台任务
    /// </summary>
    private readonly Task processing;

    /// <summary>
    /// 本采集器独占的随机命名内核 ETW 会话
    /// </summary>
    private readonly TraceEventSession session;

    /// <summary>
    /// 当前计数所属的本地日期
    /// </summary>
    private DateOnly date = DateOnly.FromDateTime(DateTime.Now);

    /// <summary>
    /// ETW 事件处理线程最近报告的失败
    /// </summary>
    private string? failure;

    /// <summary>
    /// 因进程路径不可读取而无法归属的事件字节
    /// </summary>
    private long unattributed;

    /// <summary>尚未移交的小时增量，跨日后仍保留前一天的尾部事件。</summary>
    private readonly Dictionary<
        (DateOnly Date, int Hour, string Path),
        ProcessTrafficCounter
    > pending = [];

    /// <summary>会话已停止并等待事件消费完成。</summary>
    private bool drained;
    #endregion

    #region Ctor
    /// <summary>
    /// 创建独立内核网络事件会话并启动后台事件消费线程
    /// </summary>
    public ProcessTrafficCollector()
    {
        session = new TraceEventSession(
            "LinkPilot-Traffic-" + Guid.NewGuid().ToString("N"),
            TraceEventSessionOptions.NoRestartOnCreate
        );
        try
        {
            session.EnableKernelProvider(
                KernelTraceEventParser.Keywords.NetworkTCPIP
                    | KernelTraceEventParser.Keywords.Process
            );
            var kernel = session.Source.Kernel;
            kernel.ProcessStart += e => Forget(e.ProcessID);
            kernel.ProcessStop += e => Forget(e.ProcessID);
            kernel.TcpIpSend += e => Record(e.ProcessID, e.TimeStamp, e.size, false);
            kernel.TcpIpRecv += e => Record(e.ProcessID, e.TimeStamp, e.size, true);
            kernel.TcpIpSendIPV6 += e => Record(e.ProcessID, e.TimeStamp, e.size, false);
            kernel.TcpIpRecvIPV6 += e => Record(e.ProcessID, e.TimeStamp, e.size, true);
            kernel.UdpIpSend += e => Record(e.ProcessID, e.TimeStamp, e.size, false);
            kernel.UdpIpRecv += e => Record(e.ProcessID, e.TimeStamp, e.size, true);
            kernel.UdpIpSendIPV6 += e => Record(e.ProcessID, e.TimeStamp, e.size, false);
            kernel.UdpIpRecvIPV6 += e => Record(e.ProcessID, e.TimeStamp, e.size, true);
            processing = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        session.Source.Process();
                    }
                    catch (Exception error)
                    {
                        lock (gate)
                            failure = error.Message;
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default
            );
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 停止本工具会话并等待消费者结束，不停止其他监测工具的会话
    /// </summary>
    public void Dispose()
    {
        try
        {
            if (!drained)
                Drain();
        }
        finally
        {
            session.Dispose();
            foreach (var entry in processes.Values)
                entry.Process.Dispose();
            processes.Clear();
        }
    }
    #endregion

    #region 软件流量采集
    /// <summary>停止 ETW 后等待已缓冲事件处理完毕。</summary>
    private void Drain()
    {
        session.Stop();
        processing.GetAwaiter().GetResult();
        drained = true;
    }

    /// <summary>
    /// 复制当日事件累计；ETW 停止或失败时明确失败，不返回伪造零速率
    /// </summary>
    /// <param name="final">停止采集并取回尾部事件。</param>
    /// <returns>路径计数、未归属字节和内核报告的丢事件数</returns>
    public ProcessTrafficSnapshot Capture(bool final = false)
    {
        // 后台服务在界面退出后仍要采集，主动请求提交缓冲事件，迟到事件由下一批接收。
        if (!final && !drained)
            session.Flush();
        var lost = session.EventsLost;
        if (final && !drained)
            Drain();
        lock (gate)
        {
            if (failure != null || (!drained && processing.IsCompleted))
                throw new IOException("软件流量采集已停止：" + (failure ?? "事件处理线程已退出。"));
            var now = DateTimeOffset.Now;
            ResetDate(now.LocalDateTime);
            var hours = pending
                .Select(x => new TrafficHour(x.Key.Date, x.Key.Hour, x.Value))
                .ToArray();
            pending.Clear();
            return new(
                true,
                "正在采集",
                now,
                clock.Elapsed.TotalSeconds,
                counters.Values.ToArray(),
                unattributed,
                lost,
                session.SessionName
            )
            {
                Hours = hours,
            };
        }
    }

    /// <summary>
    /// 进程生命周期发生变化时丢弃路径缓存，避免 PID 重用沿用旧路径
    /// </summary>
    private void Forget(int pid)
    {
        if (processes.Remove(pid, out var entry))
            entry.Process.Dispose();
    }

    /// <summary>
    /// 将事件归入已确认路径；按事件时间保留跨小时及跨日延迟事件
    /// </summary>
    private void Record(int pid, DateTime timestamp, int size, bool received)
    {
        if (size <= 0)
            return;
        var path = Resolve(pid, timestamp);
        lock (gate)
        {
            ResetDate(DateTime.Now);
            var eventDate = DateOnly.FromDateTime(timestamp);
            if (path != null)
            {
                var key = (eventDate, timestamp.Hour, path);
                pending.TryGetValue(key, out var prior);
                pending[key] = new(
                    path,
                    (prior?.Received ?? 0) + (received ? size : 0),
                    (prior?.Sent ?? 0) + (received ? 0 : size)
                );
            }
            if (eventDate != date)
                return;
            if (path == null)
            {
                unattributed += size;
                return;
            }
            counters.TryGetValue(path, out var old);
            counters[path] = new(
                path,
                (old?.Received ?? 0) + (received ? size : 0),
                (old?.Sent ?? 0) + (received ? 0 : size)
            );
        }
    }

    /// <summary>
    /// 本地日期变化时清空当天事件累计，路径身份缓存可继续复用
    /// </summary>
    private void ResetDate(DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        if (date == today)
            return;
        date = today;
        counters.Clear();
        unattributed = 0;
    }

    /// <summary>
    /// 核对进程存活和启动时间；进程已退出、受保护或无法确认时不猜测软件身份
    /// </summary>
    private string? Resolve(int pid, DateTime timestamp)
    {
        try
        {
            if (processes.TryGetValue(pid, out var entry))
            {
                if (!entry.Process.HasExited)
                    return timestamp.ToUniversalTime() >= entry.Started ? entry.Path : null;
                Forget(pid);
            }
            var process = Process.GetProcessById(pid);
            try
            {
                var started = process.StartTime.ToUniversalTime();
                var path = process.MainModule?.FileName;
                if (timestamp.ToUniversalTime() < started || string.IsNullOrEmpty(path))
                    return null;
                if (processes.Count >= 32768)
                    return null;
                processes.Add(pid, (process, Policy.Normalize(path), started));
                process = null!;
                return processes[pid].Path;
            }
            finally
            {
                process?.Dispose();
            }
        }
        catch (Exception error)
            when (error
                    is ArgumentException
                        or InvalidOperationException
                        or System.ComponentModel.Win32Exception
                        or NotSupportedException
            )
        {
            Forget(pid);
            return null;
        }
    }
    #endregion
}
