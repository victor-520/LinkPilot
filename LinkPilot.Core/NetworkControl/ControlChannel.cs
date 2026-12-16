using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace LinkPilot.Core;

/// <summary>
/// 通过当前用户 ACL 受限的命名管道与管理员网络控制辅助进程通信
/// </summary>
public sealed class ControlChannel : IDisposable
{
    #region Field
    /// <summary>
    /// 串行化对辅助进程的管道请求
    /// </summary>
    private readonly SemaphoreSlim gate = new(1);

    /// <summary>
    /// 当前启动的管理员辅助进程
    /// </summary>
    private Process? helper;

    /// <summary>
    /// 供管理员辅助进程连接的受限命名管道
    /// </summary>
    private NamedPipeServerStream? pipe;

    /// <summary>
    /// 读取辅助进程响应的文本流
    /// </summary>
    private StreamReader? reader;

    /// <summary>
    /// 向辅助进程发送请求的文本流
    /// </summary>
    private StreamWriter? writer;
    #endregion

    #region Prop
    /// <summary>
    /// 管道已连接且管理员辅助进程仍在运行
    /// </summary>
    public bool Connected => pipe?.IsConnected == true && helper?.HasExited == false;
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 断开管道并释放辅助进程句柄
    /// </summary>
    public void Dispose()
    {
        writer?.Dispose();
        reader?.Dispose();
        pipe?.Dispose();
        helper?.Dispose();
        writer = null;
        reader = null;
        pipe = null;
        helper = null;
    }
    #endregion

    #region 控制管道会话
    /// <summary>
    /// 创建仅允许当前用户 SID 访问的首实例命名管道服务端
    /// </summary>
    /// <param name="name">本次会话使用的管道名称</param>
    /// <returns>已设置当前用户所有者和访问规则的双向管道</returns>
    public static NamedPipeServerStream CreateServer(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("无法读取当前用户 SID。");
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(user);
        security.AddAccessRule(
            new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow)
        );
        return NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            0,
            0,
            security
        );
    }

    /// <summary>
    /// 以管理员身份处理主进程控制请求，退出时释放本进程拥有的规则
    /// </summary>
    /// <param name="name">主进程创建的随机管道名称</param>
    /// <param name="parentId">发起请求的主界面进程 PID</param>
    /// <returns>表示辅助进程请求循环完成的任务</returns>
    public static async Task RunBrokerAsync(string name, int parentId)
    {
        if (!name.StartsWith("LinkPilot-", StringComparison.Ordinal) || name.Length != 42)
            return;
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return;
        StreamWriter? responseWriter = null;
        string stage = "连接管道";
        using var connection = new NamedPipeClientStream(
            ".",
            name,
            PipeDirection.InOut,
            PipeOptions.Asynchronous
        );
        try
        {
            using var parent = Process.GetProcessById(parentId);
            await connection.ConnectAsync(15000);
            using var read = new StreamReader(connection, leaveOpen: true);
            var write = new StreamWriter(connection, leaveOpen: true) { AutoFlush = true };
            responseWriter = write;
            stage = "核对父进程";
            if (
                !Equals(
                    connection.GetAccessControl().GetOwner(typeof(SecurityIdentifier)),
                    identity.User
                )
            )
                throw new UnauthorizedAccessException("管道所有者与当前用户 SID 不符。");
            if (
                !GetNamedPipeServerProcessId(
                    connection.SafePipeHandle.DangerousGetHandle(),
                    out var serverPid
                )
            )
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (serverPid != parentId)
                throw new UnauthorizedAccessException(
                    $"管道服务端 PID {serverPid} 与预期父进程 {parentId} 不符。"
                );
            stage = "获取控制会话锁";
            using var mutex = new Mutex(false, "Local\\LinkPilot-Broker-" + identity.User!.Value);
            bool owned;
            try
            {
                owned = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            if (!owned)
            {
                await write.WriteLineAsync(
                    JsonSerializer.Serialize(
                        new Reply(false, "已有 LinkPilot 控制会话运行，请先关闭另一窗口。")
                    )
                );
                return;
            }
            Wfp wfp;
            try
            {
                wfp = new Wfp();
            }
            catch (Exception e)
            {
                await write.WriteLineAsync(JsonSerializer.Serialize(new Reply(false, e.Message)));
                mutex.ReleaseMutex();
                return;
            }
            using var session = wfp;
            stage = "发送启动响应";
            await write.WriteLineAsync(
                JsonSerializer.Serialize(new Reply(true, "WFP 动态会话已打开。"))
            );
            try
            {
                while (!parent.HasExited)
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                    var line = await read.ReadLineAsync(timeout.Token);
                    if (line == null)
                        break;
                    Reply reply;
                    try
                    {
                        if (line.Length > 1024 * 1024)
                            throw new InvalidDataException("请求超长。");
                        if (line.StartsWith("scan ", StringComparison.Ordinal))
                        {
                            var request =
                                JsonSerializer.Deserialize<ScanRequest>(line[5..])
                                ?? throw new InvalidDataException("空扫描请求");
                            var scan = Scanner.Scan(
                                request.Saved,
                                request.Expanded,
                                registeredOnly: true
                            );
                            reply = new(true, "管理员只读组件扫描完成。", wfp.Verify(), scan);
                        }
                        else
                        {
                            var count =
                                line == "status"
                                    ? wfp.Verify()
                                    : wfp.Apply(
                                        JsonSerializer.Deserialize<Policy>(line)
                                            ?? throw new InvalidDataException("空策略")
                                    );
                            reply = new(true, $"WFP 已回读核对 {count} 个过滤器。", count);
                        }
                    }
                    catch (Exception e)
                    {
                        reply = new(false, e.Message);
                    }
                    await write.WriteLineAsync(JsonSerializer.Serialize(reply));
                }
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
        catch (Exception e)
        {
            if (responseWriter != null)
            {
                try
                {
                    await responseWriter.WriteLineAsync(
                        JsonSerializer.Serialize(
                            new Reply(
                                false,
                                $"控制进程在{stage}失败：{e.GetType().Name}：{e.Message}"
                            )
                        )
                    );
                }
                catch
                { /* The peer may already have closed its pipe. Dynamic session disposal still restores policy. */
                }
            }
        }
        finally
        {
            try
            {
                responseWriter?.Dispose();
            }
            catch { }
        }
    }

    /// <summary>
    /// 请求管理员辅助进程重新扫描已保存路径及登记软件组件，不改变过滤器
    /// </summary>
    /// <param name="saved">已保存的精确程序路径</param>
    /// <param name="expanded">需要扫描专属组件目录的软件登记</param>
    /// <param name="start">连接尚未建立时是否启动管理员辅助进程</param>
    /// <returns>管理员进程返回的软件扫描结果</returns>
    public async Task<ScanResult> ScanAsync(
        List<string> saved,
        List<SoftwareInstallation> expanded,
        bool start = false
    )
    {
        var reply = await ExchangeAsync(
            "scan " + JsonSerializer.Serialize(new ScanRequest(saved, expanded)),
            start,
            "软件组件扫描",
            TimeSpan.FromMinutes(5)
        );
        if (!reply.Ok || reply.Scan == null)
            throw new IOException(reply.Message);
        return reply.Scan;
    }

    /// <summary>
    /// 将启动、应用或释放网络策略请求发送给管理员辅助进程
    /// </summary>
    /// <param name="policy">待应用的策略；空值表示释放当前控制规则</param>
    /// <param name="start">连接尚未建立时是否启动管理员辅助进程</param>
    /// <returns>辅助进程返回的执行结果</returns>
    public async Task<Reply> SendAsync(Policy? policy, bool start) =>
        await ExchangeAsync(
            policy == null ? "status" : JsonSerializer.Serialize(policy),
            start,
            policy == null ? "会话状态核对" : "规则应用",
            TimeSpan.FromSeconds(15)
        );

    /// <summary>
    /// 查询命名管道连接客户端的进程标识
    /// </summary>
    /// <param name="pipe">已连接管道的原生句柄</param>
    /// <param name="pid">接收客户端进程标识</param>
    /// <returns>查询成功时返回 <see langword="true"/></returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);

    /// <summary>
    /// 查询命名管道连接服务端的进程标识
    /// </summary>
    /// <param name="pipe">已连接管道的原生句柄</param>
    /// <param name="pid">接收服务端进程标识</param>
    /// <returns>查询成功时返回 <see langword="true"/></returns>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);

    /// <summary>
    /// 发送一条管道请求并在指定时限内读取响应
    /// </summary>
    /// <param name="request">序列化后的控制请求</param>
    /// <param name="start">是否允许启动管理员辅助进程</param>
    /// <param name="operation">用于标识响应超时阶段的操作名称</param>
    /// <param name="responseTimeout">等待辅助进程响应的时限</param>
    /// <returns>反序列化后的控制响应</returns>
    private async Task<Reply> ExchangeAsync(
        string request,
        bool start,
        string operation,
        TimeSpan responseTimeout
    )
    {
        await gate.WaitAsync();
        var stage = "连接管理员控制进程";
        var timeout = TimeSpan.FromSeconds(45);
        try
        {
            if (!Connected)
            {
                Dispose();
                if (!start)
                    return new(true, "控制进程未运行；本工具动态过滤器已释放。", 0);
                var name = "LinkPilot-" + Guid.NewGuid().ToString("N");
                pipe = CreateServer(name);
                helper =
                    Process.Start(
                        new ProcessStartInfo(Environment.ProcessPath!)
                        {
                            UseShellExecute = true,
                            Verb = "runas",
                            Arguments = $"--broker {name} {Environment.ProcessId}",
                            WorkingDirectory = AppContext.BaseDirectory,
                        }
                    ) ?? throw new IOException("无法启动管理员控制进程。");
                using var connect = new CancellationTokenSource(timeout);
                await pipe.WaitForConnectionAsync(connect.Token);
                if (
                    !GetNamedPipeClientProcessId(
                        pipe.SafePipeHandle.DangerousGetHandle(),
                        out var pid
                    )
                    || pid != helper.Id
                )
                    throw new UnauthorizedAccessException("控制进程身份不匹配。");
                reader = new StreamReader(pipe, leaveOpen: true);
                writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                stage = "等待 WFP 控制会话就绪";
                using var startupTimeout = new CancellationTokenSource(timeout);
                var greeting =
                    await reader.ReadLineAsync(startupTimeout.Token)
                    ?? throw new IOException("控制进程启动时断开。");
                var startup =
                    JsonSerializer.Deserialize<Reply>(greeting)
                    ?? throw new IOException("无效启动响应。");
                if (!startup.Ok)
                    throw new InvalidOperationException(startup.Message);
            }
            await writer!.WriteLineAsync(request);
            stage = $"等待{operation}结果";
            timeout = responseTimeout;
            using var wait = new CancellationTokenSource(timeout);
            var line =
                await reader!.ReadLineAsync(wait.Token)
                ?? throw new IOException("控制进程已断开，动态规则已释放。");
            return JsonSerializer.Deserialize<Reply>(line)
                ?? throw new IOException("控制进程返回空响应。");
        }
        catch (Exception error)
        {
            Dispose();
            if (error is OperationCanceledException)
                throw new TimeoutException($"{stage}超时（{timeout.TotalSeconds:0} 秒）。", error);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
    #endregion
}
