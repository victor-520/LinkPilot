using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using LinkPilot.Core;

namespace LinkPilot.TrafficService;

/// <summary>独立于桌面会话的 ETW 采集服务，按本地日期保存每个路径的小时累计。</summary>
internal sealed class TrafficService : ServiceBase
{
    #region Field
    /// <summary>串行化定时归档、手动归档和停止。</summary>
    private readonly object gate = new();

    /// <summary>取消等待中的客户端连接。</summary>
    private readonly CancellationTokenSource shutdown = new();

    /// <summary>指定唯一有权读取本机进程流量的用户。</summary>
    private readonly SecurityIdentifier user = new(
        TrafficServiceClient.Owner ?? throw new InvalidOperationException("未指定服务用户。")
    );

    /// <summary>每分钟移交一次 ETW 增量。</summary>
    private Timer? timer;

    /// <summary>暂停时不持有内核事件会话。</summary>
    private ProcessTrafficCollector? collector;

    /// <summary>按天持久化的路径小时累计。</summary>
    private readonly HourArchive archive = new(Path.Combine(AppContext.BaseDirectory, "Archive"));

    /// <summary>最近一次成功采集的计数和时间。</summary>
    private ProcessTrafficSnapshot? latest;

    /// <summary>定时归档出错时，下次读取必须重试。</summary>
    private bool retry;
    #endregion

    #region Ctor
    /// <summary>允许系统关机时执行最后一次归档。</summary>
    private TrafficService()
    {
        ServiceName = TrafficServiceClient.Name;
        CanShutdown = true;
    }
    #endregion

    #region Override ServiceBase
    /// <inheritdoc/>
    protected override void OnStart(string[] args)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "paused")))
            collector = new();
        timer = new Timer(
            _ =>
            {
                lock (gate)
                {
                    if (collector == null || shutdown.IsCancellationRequested)
                        return;
                    try
                    {
                        Capture(false);
                    }
                    catch (Exception error)
                    {
                        retry = true;
                        try
                        {
                            EventLog.WriteEntry(error.Message);
                        }
                        catch (Exception) { }
                    }
                }
            },
            null,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1)
        );
        _ = Task.Run(ListenAsync);
    }

    /// <inheritdoc/>
    protected override void OnStop()
    {
        shutdown.Cancel();
        lock (gate)
        {
            try
            {
                Capture(true);
            }
            finally
            {
                timer?.Dispose();
                collector?.Dispose();
                collector = null;
            }
        }
    }

    /// <inheritdoc/>
    protected override void OnShutdown() => OnStop();
    #endregion

    #region 后台采集
    /// <summary>由服务控制管理器启动。</summary>
    private static void Main() => Run(new TrafficService());

    /// <summary>先接收增量，再落盘，写失败的日期留在内存等待重试。</summary>
    /// <param name="final">是否停止并排空 ETW。</param>
    private void Capture(bool final)
    {
        if (collector != null)
        {
            latest = collector.Capture(final);
            archive.Add(latest);
            if (final)
            {
                collector.Dispose();
                collector = null;
            }
        }
        retry = true;
        archive.Save();
        retry = false;
        timer?.Change(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>处理用户指令，正常退出界面只归档，不暂停服务。</summary>
    /// <param name="command">受限的本地控制指令。</param>
    /// <returns>桌面端可重复导入的累计快照。</returns>
    private ProcessTrafficSnapshot Execute(string command)
    {
        lock (gate)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            if (command == "live")
            {
                if (collector != null)
                    return collector.Preview();
                command = "attach";
            }
            var marker = Path.Combine(AppContext.BaseDirectory, "paused");
            if (command == "start" && collector == null)
            {
                File.Delete(marker);
                collector = new();
                latest = null;
            }
            if (command == "pause")
            {
                File.WriteAllText(marker, "");
                Capture(true);
            }
            else if (command is "read" or "attach" or "start" or "flush")
            {
                if (collector == null && command != "flush")
                {
                    archive.Save();
                    return new(true, "paused", DateTimeOffset.Now, 0, [], 0, 0)
                    {
                        Archived = true,
                        Hours = archive.Read(true),
                    };
                }
                if (
                    command != "read"
                    || latest == null
                    || retry
                    || DateTimeOffset.Now - latest.LocalTime >= TimeSpan.FromMinutes(1)
                )
                    Capture(false);
            }
            else
                throw new InvalidDataException("无效流量服务请求。");
            return (
                latest
                ?? new ProcessTrafficSnapshot(true, "paused", DateTimeOffset.Now, 0, [], 0, 0)
            ) with
            {
                Archived = true,
                Hours = archive.Read(command != "read"),
            };
        }
    }
    #endregion

    #region 本机通信
    /// <summary>限定本机指定用户，客户端断开不结束采集。</summary>
    private async Task ListenAsync()
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.SetOwner(system);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(
            new(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny
            )
        );
        security.AddAccessRule(new(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(
            new(
                user,
                PipeAccessRights.ReadWrite
                    | PipeAccessRights.Synchronize
                    | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow
            )
        );
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(
                    TrafficServiceClient.Name,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                    0,
                    0,
                    security
                );
                await pipe.WaitForConnectionAsync(shutdown.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(40));
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true);
                var buffer = new char[16];
                int count = 0;
                while (
                    count < buffer.Length
                    && await reader.ReadAsync(buffer.AsMemory(count, 1), timeout.Token) > 0
                    && buffer[count] != '\n'
                )
                    count++;
                ProcessTrafficSnapshot reply;
                try
                {
                    reply = Execute(new string(buffer, 0, count).TrimEnd('\r'));
                }
                catch (Exception error)
                {
                    reply = new(false, error.Message, DateTimeOffset.Now, 0, [], 0, 0);
                }
                await writer.WriteLineAsync(
                    JsonSerializer.Serialize(reply).AsMemory(),
                    timeout.Token
                );
                await writer.FlushAsync(timeout.Token);
            }
            catch (Exception) when (!shutdown.IsCancellationRequested)
            {
                await Task.Delay(500, shutdown.Token);
            }
        }
    }
    #endregion
}
