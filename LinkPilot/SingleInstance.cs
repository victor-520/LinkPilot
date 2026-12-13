using System.Security.Principal;

namespace LinkPilot;

/// <summary>
/// 在当前用户的登录会话中保留一个主界面，并通过信号唤回已有窗口；不用于提权辅助进程
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    #region Field
    private readonly EventWaitHandle activation;
    private readonly Mutex mutex;
    private RegisteredWaitHandle? registration;
    private bool owned;
    #endregion

    #region Ctor
    public SingleInstance()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user =
            identity.User?.Value ?? throw new InvalidOperationException("无法读取当前用户身份。");
        activation = new EventWaitHandle(
            false,
            EventResetMode.AutoReset,
            @"Local\LinkPilot-Activate-" + user
        );
        try
        {
            mutex = new Mutex(false, @"Local\LinkPilot-UI-" + user);
        }
        catch
        {
            activation.Dispose();
            throw;
        }
    }
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 在取得锁的 UI 线程释放资源，使后续启动可以成为主实例
    /// </summary>
    public void Dispose()
    {
        registration?.Unregister(null);
        if (owned)
        {
            mutex.ReleaseMutex();
            owned = false;
        }
        mutex.Dispose();
        activation.Dispose();
    }
    #endregion

    #region 单实例激活
    /// <summary>
    /// 在 UI 线程尝试取得会话锁；已有实例时发送激活信号
    /// </summary>
    /// <returns>当前进程是否成为主实例</returns>
    public bool TryAcquire()
    {
        try
        {
            owned = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            owned = true;
        }
        if (!owned)
            activation.Set();
        return owned;
    }

    /// <summary>
    /// 在后台接收重复启动信号，由调用方将窗口操作调度回 UI 线程
    /// </summary>
    /// <param name="activate">唤回主窗口的调度操作</param>
    public void Listen(Action activate)
    {
        registration = ThreadPool.RegisterWaitForSingleObject(
            activation,
            (_, _) => activate(),
            null,
            Timeout.Infinite,
            false
        );
    }

    #endregion
}
