using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LinkPilot.Core;

/// <summary>
/// 通过 Windows Filtering Platform 动态子层安装、核对和释放本工具的网络过滤器
/// </summary>
public sealed class Wfp : IDisposable
{
    #region Field
    // FWP_SID 为 13；这里传入的是安全描述符 Blob，必须使用 FWP_SECURITY_DESCRIPTOR_TYPE 14。
    /// <summary>
    /// WFP 安全描述符值的原生类型编号
    /// </summary>
    private const uint SecurityDescriptorType = 14;

    /// <summary>
    /// 当前实例创建的 WFP 子层标识
    /// </summary>
    private readonly Guid sublayer = Guid.NewGuid();

    /// <summary>
    /// 当前实例已安装的过滤器标识，供核对与替换策略时使用
    /// </summary>
    private List<ulong> ids = [];

    /// <summary>
    /// WFP 应用程序标识条件的原生字段键
    /// </summary>
    private static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");

    /// <summary>
    /// 本工具用于应用流量规则的 IPv4 / IPv6 ALE 入站和出站层
    /// </summary>
    private IntPtr engine;

    /// <summary>
    /// 本工具用于应用流量规则的四个 ALE 过滤层标识
    /// </summary>
    private static readonly Guid[] Layers =
    [
        new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"),
        new("a3b42c97-9f04-4672-b87e-cee9c483257f"),
    ];
    #endregion

    #region Ctor
    /// <summary>
    /// 打开动态 WFP 引擎会话并创建本工具专属子层
    /// </summary>
    public Wfp()
    {
        var session = new Session
        {
            Key = Guid.NewGuid(),
            Display = new() { Name = "LinkPilot dynamic session" },
            Flags = 1,
        };
        Check(FwpmEngineOpen0(null, 10, IntPtr.Zero, ref session, out engine));
        try
        {
            var layer = new SubLayer
            {
                Key = sublayer,
                Display = new() { Name = "LinkPilot" },
                Weight = 0x7fff,
            };
            Check(FwpmSubLayerAdd0(engine, ref layer, IntPtr.Zero));
        }
        catch
        {
            Dispose();
            throw;
        }
    }
    #endregion

    #region Override IDisposable
    /// <summary>
    /// 关闭当前 WFP 引擎句柄
    /// </summary>
    public void Dispose()
    {
        if (engine != IntPtr.Zero)
        {
            FwpmEngineClose0(engine);
            engine = IntPtr.Zero;
        }
    }
    #endregion

    #region WFP 过滤器构造与应用
    /// <summary>
    /// 为归属 System 的地址获取流量补充与现有 DHCP 计划同方向、同端口的例外
    /// </summary>
    /// <param name="plans">当前策略的规则计划</param>
    /// <param name="systemBlob">System 应用标识</param>
    /// <returns>按地址族区分的过滤层和匹配条件</returns>
    public static IEnumerable<(Guid Layer, Condition[] Conditions)> SystemDhcpFilters(
        IReadOnlyList<RulePlan> plans,
        IntPtr systemBlob
    )
    {
        if (systemBlob == IntPtr.Zero)
            throw new ArgumentException("缺少 System 应用标识。", nameof(systemBlob));
        foreach (var plan in plans)
        {
            if (
                !plan.Permit || plan.Support is not (NetworkSupport.DhcpV4 or NetworkSupport.DhcpV6)
            )
                continue;
            var ports = SupportDefinition(plan.Support);
            Condition[] conditions =
            [
                new()
                {
                    Key = AppId,
                    Value = new() { Type = 12, Pointer = systemBlob },
                },
                new()
                {
                    Key = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"),
                    Value = new() { Type = 1, UInt8 = ports.Protocol },
                },
                new()
                {
                    Key = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"),
                    Value = new() { Type = 2, UInt16 = ports.RemotePort },
                },
                new()
                {
                    Key = new("0c1ba1af-5765-453f-af22-a8f791ac775b"),
                    Value = new() { Type = 2, UInt16 = ports.LocalPort },
                },
            ];
            foreach (var layer in FilterLayers(plan))
                yield return (layer, conditions);
        }
    }

    /// <summary>
    /// 将系统例外展开为按服务身份隔离的规则，兼容联网检测服务直接发起的 DNS 查询
    /// </summary>
    /// <param name="mode">生成过滤计划的策略模式</param>
    /// <param name="plan">待展开的单条过滤计划</param>
    /// <returns>服务名和协议号；普通应用规则不附加服务条件</returns>
    public static IEnumerable<(string? Service, byte Protocol)> ServiceBindings(
        string mode,
        RulePlan plan
    )
    {
        if (!plan.DnsOnly)
        {
            if (plan.Support == NetworkSupport.None)
                yield return (null, 0);
            else
            {
                var definition = SupportDefinition(plan.Support);
                yield return (definition.Service, definition.Protocol);
            }
            yield break;
        }
        if (!plan.Permit || plan.NotEqual || plan.Support != NetworkSupport.None)
            throw new InvalidOperationException("DNS 例外不能与其他规则混用。");
        foreach (byte protocol in new byte[] { 6, 17 })
        {
            yield return ("Dnscache", protocol);
            if (mode == "all")
            {
                yield return (SupportDefinition(NetworkSupport.ConnectivityNla).Service, protocol);
                yield return (
                    SupportDefinition(NetworkSupport.ConnectivityProfile).Service,
                    protocol
                );
            }
        }
    }

    /// <summary>
    /// DNS 条件使用 AND 联合精确宿主、服务访问检查、传输协议及远端端口，不放行其他 svchost 通信
    /// </summary>
    /// <param name="appBlob">系统宿主的 WFP 应用标识</param>
    /// <param name="serviceDescriptor">仅授予当前 DNS 查询服务 SID 的安全描述符 Blob</param>
    /// <param name="protocol">TCP 6 或 UDP 17</param>
    /// <returns>可封送到 ALE 出站层的四个等值条件</returns>
    public static Condition[] BuildDnsConditions(
        IntPtr appBlob,
        IntPtr serviceDescriptor,
        byte protocol
    ) => BuildServiceConditions(appBlob, serviceDescriptor, protocol, 53, 0);

    /// <summary>
    /// 将固定系统依赖转为精确宿主、服务身份及协议端口条件，DHCP 同时限定本地端口
    /// </summary>
    /// <param name="support">固定网络依赖白名单项</param>
    /// <param name="appBlob">系统宿主的 WFP 应用标识</param>
    /// <param name="serviceDescriptor">只授予对应服务 SID 的安全描述符 Blob</param>
    /// <returns>四个或五个联合匹配条件</returns>
    public static Condition[] BuildNetworkSupportConditions(
        NetworkSupport support,
        IntPtr appBlob,
        IntPtr serviceDescriptor
    )
    {
        var definition = SupportDefinition(support);
        return BuildServiceConditions(
            appBlob,
            serviceDescriptor,
            definition.Protocol,
            definition.RemotePort,
            definition.LocalPort
        );
    }

    /// <summary>
    /// 全禁模式有放行应用时，允许系统在新链路上发现 IPv6 路由器并解析邻居地址
    /// </summary>
    /// <param name="mode">当前策略模式</param>
    /// <param name="plans">当前策略生成的过滤计划</param>
    /// <param name="systemBlob">WFP 的 System 应用标识缓冲区</param>
    /// <returns>按方向限定的 ICMPv6 发现报文条件，类型和代码复用本地与远端端口字段</returns>
    public static IEnumerable<(Guid Layer, Condition[] Conditions)> DiscoveryFilters(
        string mode,
        IReadOnlyList<RulePlan> plans,
        IntPtr systemBlob
    )
    {
        if (
            mode != "all"
            || !plans.Any(p => p.Permit && !p.DnsOnly && p.Support == NetworkSupport.None)
        )
            yield break;
        if (systemBlob == IntPtr.Zero)
            throw new InvalidOperationException("IPv6 发现规则缺少系统应用标识。");
        foreach (ushort type in new ushort[] { 133, 134, 135, 136 })
        {
            Condition[] conditions =
            [
                new()
                {
                    Key = AppId,
                    Value = new() { Type = 12, Pointer = systemBlob },
                },
                new()
                {
                    Key = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"),
                    Value = new() { Type = 1, UInt8 = 58 },
                },
                new()
                {
                    Key = new("0c1ba1af-5765-453f-af22-a8f791ac775b"),
                    Value = new() { Type = 2, UInt16 = type },
                },
                new()
                {
                    Key = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"),
                    Value = new() { Type = 2, UInt16 = 0 },
                },
            ];
            if (type != 134)
                yield return (Layers[1], conditions);
            if (type != 133)
                yield return (Layers[3], conditions);
        }
    }

    /// <summary>
    /// DHCP 仅使用对应地址族的入站和出站层；DNS 与联网探测仅授权出站新连接
    /// </summary>
    /// <param name="plan">待安装的规则</param>
    /// <returns>该规则允许使用的 ALE 层</returns>
    public static Guid[] FilterLayers(RulePlan plan) =>
        plan.Support switch
        {
            NetworkSupport.None => plan.DnsOnly ? Layers.Take(2).ToArray() : Layers.ToArray(),
            NetworkSupport.DhcpV4 => [Layers[0], Layers[2]],
            NetworkSupport.DhcpV6 => [Layers[1], Layers[3]],
            NetworkSupport.ConnectivityNla or NetworkSupport.ConnectivityProfile => Layers
                .Take(2)
                .ToArray(),
            _ => throw new InvalidOperationException("未知系统网络依赖。"),
        };

    /// <summary>
    /// 返回系统网络依赖对应的服务名、传输协议和端口
    /// </summary>
    /// <param name="support">系统网络依赖类别</param>
    /// <returns>服务名、IP 协议号、远端端口和本地端口；本地端口为零表示不限定</returns>
    private static (
        string Service,
        byte Protocol,
        ushort RemotePort,
        ushort LocalPort
    ) SupportDefinition(NetworkSupport support) =>
        support switch
        {
            NetworkSupport.DhcpV4 => ("Dhcp", 17, 67, 68),
            NetworkSupport.DhcpV6 => ("Dhcp", 17, 547, 546),
            NetworkSupport.ConnectivityNla => ("NlaSvc", 6, 80, 0),
            NetworkSupport.ConnectivityProfile => ("netprofm", 6, 80, 0),
            _ => throw new InvalidOperationException("未知系统网络依赖。"),
        };

    /// <summary>
    /// 构造同时限定宿主应用、服务 SID、协议和远端端口的 WFP 条件
    /// </summary>
    /// <param name="appBlob">宿主程序的 WFP 应用标识内存</param>
    /// <param name="serviceDescriptor">对应服务 SID 的安全描述符内存</param>
    /// <param name="protocol">TCP 6 或 UDP 17</param>
    /// <param name="remotePort">远端传输端口</param>
    /// <param name="localPort">本地端口；零表示不添加本地端口条件</param>
    /// <returns>用于 AND 匹配的条件数组</returns>
    private static Condition[] BuildServiceConditions(
        IntPtr appBlob,
        IntPtr serviceDescriptor,
        byte protocol,
        ushort remotePort,
        ushort localPort
    )
    {
        if (appBlob == IntPtr.Zero || serviceDescriptor == IntPtr.Zero || protocol is not (6 or 17))
            throw new InvalidOperationException("系统网络例外缺少应用、服务身份或有效协议。");
        Condition[] conditions =
        [
            new()
            {
                Key = AppId,
                Value = new() { Type = 12, Pointer = appBlob },
            },
            new()
            {
                Key = new("af043a0a-b34d-4f86-979c-c90371af6e66"),
                Value = new() { Type = SecurityDescriptorType, Pointer = serviceDescriptor },
            },
            new()
            {
                Key = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7"),
                Value = new() { Type = 1, UInt8 = protocol },
            },
            new()
            {
                Key = new("c35a604d-d22b-4e1a-91b4-68f674ee674b"),
                Value = new() { Type = 2, UInt16 = remotePort },
            },
        ];
        if (localPort == 0)
            return conditions;
        return
        [
            .. conditions,
            new()
            {
                Key = new("0c1ba1af-5765-453f-af22-a8f791ac775b"),
                Value = new() { Type = 2, UInt16 = localPort },
            },
        ];
    }

    /// <summary>
    /// 构造同子层规则描述；高权重的软允许跳过本工具的全禁规则，仍服从其他子层的阻止
    /// </summary>
    /// <param name="plan">应用匹配及允许或阻止动作</param>
    /// <param name="layer">IPv4 / IPv6 的入站或出站 ALE 层</param>
    /// <param name="subLayer">本工具拥有的独立子层</param>
    /// <param name="condition">已分配的原生应用条件地址，零表示无条件</param>
    /// <param name="conditionCount">条件数量；DNS 和联网检测使用四个条件，DHCP 使用五个条件</param>
    /// <returns>可在事务内提交的过滤器描述；不设置 CLEAR_ACTION_RIGHT</returns>
    public static Filter BuildFilter(
        RulePlan plan,
        Guid layer,
        Guid subLayer,
        IntPtr condition,
        uint conditionCount = 1
    )
    {
        if (plan.Permit && (plan.Path == null || plan.NotEqual || condition == IntPtr.Zero))
            throw new InvalidOperationException("放行例外必须精确匹配应用路径。");
        if (plan.Support != NetworkSupport.None)
        {
            var definition = SupportDefinition(plan.Support);
            if (
                !plan.Permit
                || plan.DnsOnly
                || conditionCount != (definition.LocalPort == 0 ? 4u : 5u)
                || !Policy.SamePath(
                    plan.Path!,
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "svchost.exe"
                    )
                )
                || !FilterLayers(plan).Contains(layer)
            )
                throw new InvalidOperationException(
                    "系统网络例外必须限定宿主、服务、协议、端口和适用层。"
                );
        }
        if (
            plan.DnsOnly
            && (
                !plan.Permit
                || conditionCount != 4
                || !Policy.SamePath(
                    plan.Path!,
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.System),
                        "svchost.exe"
                    )
                )
                || !Layers.Take(2).Contains(layer)
            )
        )
            throw new InvalidOperationException(
                "DNS 例外必须限定系统宿主、服务身份、协议、端口和出站层。"
            );
        return new Filter
        {
            Key = Guid.NewGuid(),
            Display = new()
            {
                Name =
                    plan.Support != NetworkSupport.None
                        ? $"LinkPilot: network support {plan.Support}"
                    : plan.DnsOnly ? "LinkPilot: system DNS TCP/UDP 53"
                    : plan.Permit ? "LinkPilot: application exception"
                    : "LinkPilot: block",
            },
            Layer = layer,
            SubLayer = subLayer,
            Count = condition == IntPtr.Zero ? 0u : conditionCount,
            Conditions = condition,
            Weight = new() { Type = 1, UInt8 = plan.Permit ? (byte)1 : (byte)0 },
            Flags = 0,
            Action = new() { Type = plan.Permit ? 0x1002u : 0x1001u },
        };
    }

    /// <summary>
    /// 在 WFP 事务中替换本实例拥有的过滤器并应用指定策略
    /// </summary>
    /// <param name="policy">待转换为动态过滤器的网络策略</param>
    /// <returns>成功安装的过滤器数量</returns>
    public int Apply(Policy policy)
    {
        var plans = policy.Plan();
        if (plans.Count > 4096)
            throw new InvalidOperationException("规则数量超过安全上限。");
        Check(FwpmTransactionBegin0(engine, 0));
        var next = new List<ulong>();
        try
        {
            foreach (var id in ids)
                Check(FwpmFilterDeleteById0(engine, id));
            foreach (var plan in plans)
            foreach (var (service, protocol) in ServiceBindings(policy.Mode, plan))
            {
                IntPtr blob = IntPtr.Zero,
                    condition = IntPtr.Zero,
                    descriptorData = IntPtr.Zero,
                    descriptorBlob = IntPtr.Zero;
                uint conditionCount = 0;
                try
                {
                    if (plan.Path != null)
                    {
                        if (
                            !File.Exists(plan.Path)
                            || !plan.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        )
                            throw new FileNotFoundException("目标 EXE 不存在", plan.Path);
                        Check(FwpmGetAppIdFromFileName0(plan.Path, out blob));
                        Condition[] conditions =
                        [
                            new()
                            {
                                Key = AppId,
                                Match = plan.NotEqual ? 10u : 0u,
                                Value = new() { Type = 12, Pointer = blob },
                            },
                        ];
                        if (service != null)
                        {
                            var sid = (SecurityIdentifier)
                                new NTAccount("NT SERVICE", service).Translate(
                                    typeof(SecurityIdentifier)
                                );
                            var descriptor = new RawSecurityDescriptor(
                                $"O:SYG:SYD:(A;;CCRC;;;{sid.Value})"
                            );
                            var bytes = new byte[descriptor.BinaryLength];
                            descriptor.GetBinaryForm(bytes, 0);
                            descriptorData = Marshal.AllocHGlobal(bytes.Length);
                            Marshal.Copy(bytes, 0, descriptorData, bytes.Length);
                            descriptorBlob = Marshal.AllocHGlobal(Marshal.SizeOf<Blob>());
                            Marshal.StructureToPtr(
                                new Blob { Size = (uint)bytes.Length, Data = descriptorData },
                                descriptorBlob,
                                false
                            );
                            conditions = plan.DnsOnly
                                ? BuildDnsConditions(blob, descriptorBlob, protocol)
                                : BuildNetworkSupportConditions(plan.Support, blob, descriptorBlob);
                        }
                        var size = Marshal.SizeOf<Condition>();
                        conditionCount = (uint)conditions.Length;
                        condition = Marshal.AllocHGlobal(size * conditions.Length);
                        for (int index = 0; index < conditions.Length; index++)
                            Marshal.StructureToPtr(
                                conditions[index],
                                IntPtr.Add(condition, size * index),
                                false
                            );
                    }
                    foreach (var key in FilterLayers(plan))
                    {
                        var filter = BuildFilter(plan, key, sublayer, condition, conditionCount);
                        Check(FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out var id));
                        next.Add(id);
                    }
                }
                finally
                {
                    if (condition != IntPtr.Zero)
                        Marshal.FreeHGlobal(condition);
                    if (blob != IntPtr.Zero)
                        FwpmFreeMemory0(ref blob);
                    if (descriptorBlob != IntPtr.Zero)
                        Marshal.FreeHGlobal(descriptorBlob);
                    if (descriptorData != IntPtr.Zero)
                        Marshal.FreeHGlobal(descriptorData);
                }
            }
            if (plans.Any(p => p.Support is NetworkSupport.DhcpV4 or NetworkSupport.DhcpV6))
            {
                const string system = "System";
                var data = Marshal.StringToHGlobalUni(system);
                IntPtr app = IntPtr.Zero,
                    buffer = IntPtr.Zero;
                try
                {
                    app = Marshal.AllocHGlobal(Marshal.SizeOf<Blob>());
                    Marshal.StructureToPtr(
                        new Blob { Size = (uint)((system.Length + 1) * sizeof(char)), Data = data },
                        app,
                        false
                    );
                    var size = Marshal.SizeOf<Condition>();
                    foreach (
                        var (layer, conditions) in DiscoveryFilters(policy.Mode, plans, app)
                            .Concat(SystemDhcpFilters(plans, app))
                    )
                    {
                        buffer = Marshal.AllocHGlobal(size * conditions.Length);
                        for (var i = 0; i < conditions.Length; i++)
                            Marshal.StructureToPtr(
                                conditions[i],
                                IntPtr.Add(buffer, i * size),
                                false
                            );
                        var filter = BuildFilter(
                            new(system, false, true),
                            layer,
                            sublayer,
                            buffer,
                            (uint)conditions.Length
                        );
                        filter.Display.Name =
                            conditions[1].Value.UInt8 == 17
                                ? "LinkPilot: System DHCP"
                                : "LinkPilot: IPv6 neighbor discovery";
                        Check(FwpmFilterAdd0(engine, ref filter, IntPtr.Zero, out var id));
                        next.Add(id);
                        Marshal.FreeHGlobal(buffer);
                        buffer = IntPtr.Zero;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                    Marshal.FreeHGlobal(app);
                    Marshal.FreeHGlobal(data);
                }
            }
            Check(FwpmTransactionCommit0(engine));
            ids = next;
        }
        catch
        {
            FwpmTransactionAbort0(engine);
            throw;
        }
        return Verify();
    }

    /// <summary>
    /// 查询并核对当前实例登记的过滤器仍存在于 WFP 中
    /// </summary>
    /// <returns>核对通过的过滤器数量</returns>
    public int Verify()
    {
        foreach (var id in ids)
        {
            Check(FwpmFilterGetById0(engine, id, out var filter));
            FwpmFreeMemory0(ref filter);
        }
        return ids.Count;
    }

    /// <summary>
    /// 将非零 WFP 错误码转换为 Windows 异常
    /// </summary>
    /// <param name="result">WFP API 返回的状态码</param>
    private static void Check(uint result)
    {
        if (result != 0)
            throw new Win32Exception(
                unchecked((int)result),
                $"WFP 错误 0x{result:X8}：{new Win32Exception(unchecked((int)result)).Message}"
            );
    }

    /// <summary>
    /// 关闭 Windows Filtering Platform 引擎会话
    /// </summary>
    /// <param name="engine">待关闭的引擎句柄</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engine);

    /// <summary>
    /// 打开 Windows Filtering Platform 引擎会话
    /// </summary>
    /// <param name="server">远程服务器名称；空值表示本机</param>
    /// <param name="auth">RPC 身份验证服务类型</param>
    /// <param name="identity">RPC 身份验证身份结构地址</param>
    /// <param name="session">动态或持久会话配置</param>
    /// <param name="engine">接收已打开的引擎句柄</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(
        string? server,
        uint auth,
        IntPtr identity,
        ref Session session,
        out IntPtr engine
    );

    /// <summary>
    /// 将过滤器加入指定 WFP 引擎
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <param name="filter">待添加的原生过滤器描述</param>
    /// <param name="security">过滤器安全描述符；空值表示默认安全性</param>
    /// <param name="id">接收新过滤器标识</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(
        IntPtr engine,
        ref Filter filter,
        IntPtr security,
        out ulong id
    );

    /// <summary>
    /// 按标识从指定 WFP 引擎删除过滤器
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <param name="id">待删除的过滤器标识</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteById0(IntPtr engine, ulong id);

    /// <summary>
    /// 按标识从指定 WFP 引擎读取过滤器描述
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <param name="id">待查询的过滤器标识</param>
    /// <param name="filter">接收由 WFP 分配的过滤器描述指针</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterGetById0(IntPtr engine, ulong id, out IntPtr filter);

    /// <summary>
    /// 释放由 WFP API 分配的原生内存
    /// </summary>
    /// <param name="memory">需要释放的内存地址</param>
    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr memory);

    /// <summary>
    /// 根据 EXE 路径获取 WFP 应用标识 Blob
    /// </summary>
    /// <param name="path">程序完整路径</param>
    /// <param name="blob">接收由 WFP 分配的应用标识 Blob 指针</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string path, out IntPtr blob);

    /// <summary>
    /// 将子层描述加入指定 WFP 引擎
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <param name="layer">待添加的子层描述</param>
    /// <param name="security">子层安全描述符；空值表示默认安全性</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(IntPtr engine, ref SubLayer layer, IntPtr security);

    /// <summary>
    /// 回滚指定 WFP 引擎中尚未提交的事务
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr engine);

    /// <summary>
    /// 开始指定 WFP 引擎的原子事务
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <param name="flags">事务标志</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);

    /// <summary>
    /// 提交指定 WFP 引擎中当前事务
    /// </summary>
    /// <param name="engine">目标引擎句柄</param>
    /// <returns>WFP 状态码；零表示成功</returns>
    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr engine);
    #endregion

    #region 嵌套类型
    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWPM_ACTION0 对应的原生动作描述
    /// </summary>
    public struct ActionData
    {
        #region Field
        /// <summary>
        /// WFP 动作类型编号
        /// </summary>
        public uint Type;

        /// <summary>
        /// 动作类型对应的标识
        /// </summary>
        public Guid Key;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWP_BYTE_BLOB 对应的原生字节缓冲区描述
    /// </summary>
    public struct Blob
    {
        #region Field
        /// <summary>
        /// 缓冲区字节数
        /// </summary>
        public uint Size;

        /// <summary>
        /// 缓冲区起始地址
        /// </summary>
        public IntPtr Data;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWPM_FILTER_CONDITION0 对应的原生匹配条件
    /// </summary>
    public struct Condition
    {
        #region Field
        /// <summary>
        /// 条件字段的 WFP 标识
        /// </summary>
        public Guid Key;

        /// <summary>
        /// 条件使用的匹配运算符
        /// </summary>
        public uint Match;

        /// <summary>
        /// 待比较的原生条件值
        /// </summary>
        public Value Value;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWPM_FILTER0 原生上下文联合体对应的 16 字节数据
    /// </summary>
    public struct ContextData
    {
        #region Field
        /// <summary>
        /// 联合体低 64 位
        /// </summary>
        public ulong Low;

        /// <summary>
        /// 联合体高 64 位
        /// </summary>
        public ulong High;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    /// <summary>
    /// 与 FWPM_DISPLAY_DATA0 对应的 Unicode 显示信息
    /// </summary>
    public struct DisplayData
    {
        #region Field
        [MarshalAs(UnmanagedType.LPWStr)]
        /// <summary>
        /// WFP 对象名称
        /// </summary>
        public string? Name;

        [MarshalAs(UnmanagedType.LPWStr)]
        /// <summary>
        /// WFP 对象说明
        /// </summary>
        public string? Description;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWPM_FILTER0 对应的原生过滤器布局；字段顺序须匹配 Windows ABI
    /// </summary>
    public struct Filter
    {
        #region Field
        /// <summary>
        /// 过滤器唯一标识
        /// </summary>
        public Guid Key;

        /// <summary>
        /// 过滤器显示名称和说明
        /// </summary>
        public DisplayData Display;

        /// <summary>
        /// 过滤器标志
        /// </summary>
        public uint Flags;

        /// <summary>
        /// 提供程序对象地址；未指定时为空
        /// </summary>
        public IntPtr Provider;

        /// <summary>
        /// 过滤器附加数据
        /// </summary>
        public Blob Data;

        /// <summary>
        /// 过滤器所属的 WFP 层标识
        /// </summary>
        public Guid Layer;

        /// <summary>
        /// 过滤器所属的子层标识
        /// </summary>
        public Guid SubLayer;

        /// <summary>
        /// 过滤器权重
        /// </summary>
        public Value Weight;

        /// <summary>
        /// 匹配条件数量
        /// </summary>
        public uint Count;

        /// <summary>
        /// 匹配条件数组的原生内存地址
        /// </summary>
        public IntPtr Conditions;

        /// <summary>
        /// 过滤器匹配后的处理动作
        /// </summary>
        public ActionData Action;

        /// <summary>
        /// 过滤器的原生上下文数据
        /// </summary>
        public ContextData Context;

        /// <summary>
        /// WFP 保留字段
        /// </summary>
        public IntPtr Reserved;

        /// <summary>
        /// WFP 分配的过滤器标识
        /// </summary>
        public ulong Id;

        /// <summary>
        /// WFP 计算出的有效权重
        /// </summary>
        public Value EffectiveWeight;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    /// <summary>
    /// 与 FWPM_SESSION0 对应的动态引擎会话描述
    /// </summary>
    public struct Session
    {
        #region Field
        /// <summary>
        /// 会话唯一标识
        /// </summary>
        public Guid Key;

        /// <summary>
        /// 会话显示名称和说明
        /// </summary>
        public DisplayData Display;

        /// <summary>
        /// 会话标志；本工具使用动态会话标志
        /// </summary>
        public uint Flags;

        /// <summary>
        /// 会话空闲超时秒数
        /// </summary>
        public uint Timeout;

        /// <summary>
        /// 创建会话的进程标识
        /// </summary>
        public uint Pid;

        /// <summary>
        /// 会话安全主体标识的原生地址
        /// </summary>
        public IntPtr Sid;

        [MarshalAs(UnmanagedType.LPWStr)]
        /// <summary>
        /// 会话所属用户名称
        /// </summary>
        public string? User;

        [MarshalAs(UnmanagedType.Bool)]
        /// <summary>
        /// 会话是否由内核创建
        /// </summary>
        public bool Kernel;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    /// <summary>
    /// 与 FWPM_SUBLAYER0 对应的过滤器子层描述
    /// </summary>
    public struct SubLayer
    {
        #region Field
        /// <summary>
        /// 子层唯一标识
        /// </summary>
        public Guid Key;

        /// <summary>
        /// 子层显示名称和说明
        /// </summary>
        public DisplayData Display;

        /// <summary>
        /// 子层标志
        /// </summary>
        public uint Flags;

        /// <summary>
        /// 提供程序对象地址；未指定时为空
        /// </summary>
        public IntPtr Provider;

        /// <summary>
        /// 子层附加数据
        /// </summary>
        public Blob Data;

        /// <summary>
        /// 子层权重
        /// </summary>
        public ushort Weight;
        #endregion
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    /// <summary>
    /// 与 FWP_VALUE0 对应的 16 字节显式布局联合体
    /// </summary>
    public struct Value
    {
        #region Field
        [FieldOffset(0)]
        /// <summary>
        /// 联合体中数值的 WFP 类型编号
        /// </summary>
        public uint Type;

        [FieldOffset(8)]
        /// <summary>
        /// 联合体中的原生指针值
        /// </summary>
        public IntPtr Pointer;

        [FieldOffset(8)]
        /// <summary>
        /// 联合体中的 8 位无符号整数值
        /// </summary>
        public byte UInt8;

        [FieldOffset(8)]
        /// <summary>
        /// 联合体中的 16 位无符号整数值
        /// </summary>
        public ushort UInt16;
        #endregion
    }
    #endregion
}
