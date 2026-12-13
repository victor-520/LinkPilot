using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace LinkPilot.Core;

public sealed class ControlChannel : IDisposable
{
    #region Field
    private readonly SemaphoreSlim gate = new(1);
    private Process? helper;
    private NamedPipeServerStream? pipe;
    private StreamReader? reader;
    private StreamWriter? writer;
    #endregion

    #region Prop
    public bool Connected => pipe?.IsConnected == true && helper?.HasExited == false;
    #endregion

    #region Override IDisposable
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
    /// 复用已经授权的控制会话读取受保护软件组件；管理员端只扩展本机登记目录
    /// </summary>
    /// <param name="saved">已知精确 EXE 路径</param>
    /// <param name="expanded">待重新核对归属的软件身份</param>
    /// <returns>只读组件快照；不改变过滤器</returns>
    public async Task<ScanResult> ScanAsync(List<string> saved, List<SoftwareInstallation> expanded)
    {
        var reply = await ExchangeAsync(
            "scan " + JsonSerializer.Serialize(new ScanRequest(saved, expanded)),
            false,
            TimeSpan.FromSeconds(60)
        );
        if (!reply.Ok || reply.Scan == null)
            throw new IOException(reply.Message);
        return reply.Scan;
    }

    public async Task<Reply> SendAsync(Policy? policy, bool start) =>
        await ExchangeAsync(
            policy == null ? "status" : JsonSerializer.Serialize(policy),
            start,
            TimeSpan.FromSeconds(15)
        );

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);

    private async Task<Reply> ExchangeAsync(string request, bool start, TimeSpan responseTimeout)
    {
        await gate.WaitAsync();
        try
        {
            if (!Connected)
            {
                Dispose();
                if (!start)
                    return new(true, "控制进程未运行；本工具动态过滤器已释放。", 0);
                var name = "LinkPilot-" + Guid.NewGuid().ToString("N");
                pipe = CreateServer(name);
                helper = Process.Start(
                    new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        Arguments = $"--broker {name} {Environment.ProcessId}",
                        WorkingDirectory = AppContext.BaseDirectory,
                    }
                );
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await pipe.WaitForConnectionAsync(timeout.Token);
                if (
                    !GetNamedPipeClientProcessId(
                        pipe.SafePipeHandle.DangerousGetHandle(),
                        out var pid
                    )
                    || pid != helper!.Id
                )
                    throw new UnauthorizedAccessException("控制进程身份不匹配。");
                reader = new StreamReader(pipe, leaveOpen: true);
                writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                using var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
            using var wait = new CancellationTokenSource(responseTimeout);
            var line =
                await reader!.ReadLineAsync(wait.Token)
                ?? throw new IOException("控制进程已断开，动态规则已释放。");
            return JsonSerializer.Deserialize<Reply>(line)
                ?? throw new IOException("控制进程返回空响应。");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            gate.Release();
        }
    }
    #endregion
}
