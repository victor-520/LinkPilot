using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace LinkPilot.Core;

/// <summary>
/// 软件流量专用认证管道；管理员辅助进程只开启 ETW，不创建 WFP 过滤器
/// </summary>
public sealed class ProcessTrafficChannel : IDisposable
{
    #region Field
    /// <summary>
    /// 串行化会话建立和快照读取请求
    /// </summary>
    private readonly SemaphoreSlim gate = new(1);

    /// <summary>
    /// 取消在途读取并阻止后续请求
    /// </summary>
    private readonly CancellationTokenSource stopping = new();

    /// <summary>
    /// 当前提升权限启动的流量采集辅助进程
    /// </summary>
    private Process? helper;

    /// <summary>
    /// 等待管理员辅助进程连接的受限管道
    /// </summary>
    private NamedPipeServerStream? pipe;

    /// <summary>
    /// 接收辅助进程快照响应的文本流
    /// </summary>
    private StreamReader? reader;

    /// <summary>
    /// 向辅助进程发送快照请求的文本流
    /// </summary>
    private StreamWriter? writer;
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 取消在途读取并断开管道，让辅助进程释放 ETW；不结束进程或改变网络规则
    /// </summary>
    public void Dispose()
    {
        stopping.Cancel();
        pipe?.Dispose();
        helper?.Dispose();
    }
    #endregion

    #region 流量采集管道
    /// <summary>
    /// 在同一主程序的独立模式中运行，只接受快照请求，断开或 25 秒无请求后退出
    /// </summary>
    /// <param name="name">由主界面创建的随机受限管道名</param>
    /// <param name="parentId">主界面进程 PID</param>
    public static async Task RunBrokerAsync(string name, int parentId)
    {
        if (
            !name.StartsWith("LinkPilot-Traffic-", StringComparison.Ordinal)
            || name.Length != "LinkPilot-Traffic-".Length + 32
        )
            return;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return;
        using var pipe = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
        );
        StreamWriter? write = null;
        try
        {
            using var parent = Process.GetProcessById(parentId);
            await pipe.ConnectAsync(15000);
            if (
                !Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User)
                || !GetNamedPipeServerProcessId(
                    pipe.SafePipeHandle.DangerousGetHandle(),
                    out var serverPid
                )
                || serverPid != parentId
                || !string.Equals(
                    parent.MainModule?.FileName,
                    Environment.ProcessPath,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                throw new UnauthorizedAccessException("流量监测主进程身份不匹配。");
            using var read = new StreamReader(pipe, leaveOpen: true);
            write = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var collector = new ProcessTrafficCollector();
            await write.WriteLineAsync(
                JsonSerializer.Serialize(new Reply(true, "软件流量监测已开启。"))
            );
            while (!parent.HasExited)
            {
                var request = await read.ReadLineAsync();
                if (request == null || request == "stop")
                    break;
                if (request is not ("snapshot" or "finish" or "live"))
                    throw new InvalidDataException("无效流量监测请求。");
                await write.WriteLineAsync(
                    JsonSerializer.Serialize(
                        request == "live"
                            ? collector.Preview()
                            : collector.Capture(request == "finish")
                    )
                );
                if (request == "finish")
                    break;
            }
        }
        catch (Exception error)
        {
            if (write != null)
            {
                try
                {
                    await write.WriteLineAsync(
                        JsonSerializer.Serialize(
                            new ProcessTrafficSnapshot(
                                false,
                                error.Message,
                                DateTimeOffset.Now,
                                0,
                                [],
                                0,
                                0
                            )
                        )
                    );
                }
                catch (IOException) { }
            }
        }
        finally
        {
            write?.Dispose();
        }
    }

    /// <summary>
    /// 显式启动时触发 UAC；之后仅请求快照，不自动反复弹出提权提示
    /// </summary>
    /// <param name="start">是否允许创建管理员采集进程</param>
    /// <param name="final">是否请求停止并取回最后一批事件。</param>
    /// <param name="preview">只读会话累计，不移交小时增量。</param>
    /// <returns>真实软件路径累计和采集完整性状态</returns>
    public async Task<ProcessTrafficSnapshot> ReadAsync(
        bool start = false,
        bool final = false,
        bool preview = false
    )
    {
        await gate.WaitAsync(stopping.Token);
        try
        {
            if (pipe == null)
            {
                if (!start)
                    throw new IOException("软件流量监测尚未开启。");
                var name = "LinkPilot-Traffic-" + Guid.NewGuid().ToString("N");
                pipe = ControlChannel.CreateServer(name);
                helper =
                    Process.Start(
                        new ProcessStartInfo(Environment.ProcessPath!)
                        {
                            UseShellExecute = true,
                            Verb = "runas",
                            Arguments = $"--traffic-broker {name} {Environment.ProcessId}",
                            WorkingDirectory = AppContext.BaseDirectory,
                            WindowStyle = ProcessWindowStyle.Hidden,
                        }
                    ) ?? throw new IOException("无法启动流量采集进程。");
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                startup.CancelAfter(TimeSpan.FromSeconds(45));
                await pipe.WaitForConnectionAsync(startup.Token);
                if (
                    !GetNamedPipeClientProcessId(
                        pipe.SafePipeHandle.DangerousGetHandle(),
                        out var clientPid
                    )
                    || clientPid != helper.Id
                )
                    throw new UnauthorizedAccessException("流量采集进程身份不匹配。");
                reader = new StreamReader(pipe, leaveOpen: true);
                writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                var greeting = await reader.ReadLineAsync(startup.Token);
                var reply = JsonSerializer.Deserialize<Reply>(
                    greeting ?? throw new IOException("流量采集进程启动时断开。")
                );
                if (reply?.Ok != true)
                    throw new IOException(reply?.Message ?? "无效流量采集响应。");
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(final ? 45 : 10));
            await writer!.WriteLineAsync(
                (
                    final ? "finish"
                    : preview ? "live"
                    : "snapshot"
                ).AsMemory(),
                timeout.Token
            );
            var line =
                await reader!.ReadLineAsync(timeout.Token)
                ?? throw new IOException("流量采集进程已断开。");
            var sample =
                JsonSerializer.Deserialize<ProcessTrafficSnapshot>(line)
                ?? throw new IOException("空流量快照。");
            if (!sample.Ok)
                throw new IOException(sample.Message);
            return sample;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 查询当前命名管道连接客户端的进程标识
    /// </summary>
    /// <param name="pipe">已连接管道的原生句柄</param>
    /// <param name="pid">接收客户端进程标识</param>
    /// <returns>查询成功时返回 <see langword="true"/></returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);

    /// <summary>
    /// 查询当前命名管道连接服务端的进程标识
    /// </summary>
    /// <param name="pipe">已连接管道的原生句柄</param>
    /// <param name="pid">接收服务端进程标识</param>
    /// <returns>查询成功时返回 <see langword="true"/></returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);
    #endregion
}
