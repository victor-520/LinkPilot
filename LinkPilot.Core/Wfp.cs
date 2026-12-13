using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LinkPilot.Core;

public sealed class Wfp : IDisposable
{
    #region Field
    // FWP_SID 为 13；这里传入的是安全描述符 Blob，必须使用 FWP_SECURITY_DESCRIPTOR_TYPE 14。
    private const uint SecurityDescriptorType = 14;

    private readonly Guid sublayer = Guid.NewGuid();
    private List<ulong> ids = [];
    private static readonly Guid AppId = new("d78e1e87-8644-4ea5-9437-d809ecefc971");
    private IntPtr engine;
    private static readonly Guid[] Layers =
    [
        new("c38d57d1-05a7-4c33-904f-7fbceee60e82"),
        new("4a72393b-319f-44bc-84c3-ba54dcb3b6b4"),
        new("e1cd9fe7-f4b5-4273-96c0-592e487b8650"),
        new("a3b42c97-9f04-4672-b87e-cee9c483257f"),
    ];
    #endregion

    #region Ctor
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
    /// DNS 条件使用 AND 联合精确宿主、服务访问检查、传输协议及远端端口，不放行其他 svchost 通信
    /// </summary>
    /// <param name="appBlob">系统宿主的 WFP 应用标识</param>
    /// <param name="serviceDescriptor">只授予 DNS 服务 SID 的安全描述符 Blob</param>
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
            appBlob, serviceDescriptor, definition.Protocol, definition.RemotePort, definition.LocalPort
        );
    }

    /// <summary>
    /// DHCP 仅使用对应地址族的入站和出站层；DNS 与联网探测仅授权出站新连接
    /// </summary>
    /// <param name="plan">待安装的规则</param>
    /// <returns>该规则允许使用的 ALE 层</returns>
    public static Guid[] FilterLayers(RulePlan plan) => plan.Support switch
    {
        NetworkSupport.None => plan.DnsOnly ? Layers.Take(2).ToArray() : Layers.ToArray(),
        NetworkSupport.DhcpV4 => [Layers[0], Layers[2]],
        NetworkSupport.DhcpV6 => [Layers[1], Layers[3]],
        NetworkSupport.ConnectivityNla or NetworkSupport.ConnectivityProfile => Layers.Take(2).ToArray(),
        _ => throw new InvalidOperationException("未知系统网络依赖。"),
    };

    private static (string Service, byte Protocol, ushort RemotePort, ushort LocalPort) SupportDefinition(
        NetworkSupport support
    ) => support switch
    {
        NetworkSupport.DhcpV4 => ("Dhcp", 17, 67, 68),
        NetworkSupport.DhcpV6 => ("Dhcp", 17, 547, 546),
        NetworkSupport.ConnectivityNla => ("NlaSvc", 6, 80, 0),
        NetworkSupport.ConnectivityProfile => ("netprofm", 6, 80, 0),
        _ => throw new InvalidOperationException("未知系统网络依赖。"),
    };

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
        return [.. conditions, new()
        {
            Key = new("0c1ba1af-5765-453f-af22-a8f791ac775b"),
            Value = new() { Type = 2, UInt16 = localPort },
        }];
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
            if (!plan.Permit || plan.DnsOnly
                || conditionCount != (definition.LocalPort == 0 ? 4u : 5u)
                || !Policy.SamePath(plan.Path!, Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "svchost.exe"))
                || !FilterLayers(plan).Contains(layer))
                throw new InvalidOperationException("系统网络例外必须限定宿主、服务、协议、端口和适用层。");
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
                    plan.Support != NetworkSupport.None ? $"LinkPilot: network support {plan.Support}"
                    : plan.DnsOnly ? "LinkPilot: DNS Client TCP/UDP 53"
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
            foreach (byte protocol in plan.DnsOnly ? new byte[] { 6, 17 } : new byte[] { 0 })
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
                        if (plan.DnsOnly || plan.Support != NetworkSupport.None)
                        {
                            var service = plan.DnsOnly ? "Dnscache" : SupportDefinition(plan.Support).Service;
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
                        var filter = BuildFilter(
                            plan,
                            key,
                            sublayer,
                            condition,
                            conditionCount
                        );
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

    public int Verify()
    {
        foreach (var id in ids)
        {
            Check(FwpmFilterGetById0(engine, id, out var filter));
            FwpmFreeMemory0(ref filter);
        }
        return ids.Count;
    }

    private static void Check(uint result)
    {
        if (result != 0)
            throw new Win32Exception(
                unchecked((int)result),
                $"WFP 错误 0x{result:X8}：{new Win32Exception(unchecked((int)result)).Message}"
            );
    }

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmEngineClose0(IntPtr engine);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmEngineOpen0(
        string? server,
        uint auth,
        IntPtr identity,
        ref Session session,
        out IntPtr engine
    );

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterAdd0(
        IntPtr engine,
        ref Filter filter,
        IntPtr security,
        out ulong id
    );

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterDeleteById0(IntPtr engine, ulong id);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmFilterGetById0(IntPtr engine, ulong id, out IntPtr filter);

    [DllImport("fwpuclnt.dll")]
    private static extern void FwpmFreeMemory0(ref IntPtr memory);

    [DllImport("fwpuclnt.dll", CharSet = CharSet.Unicode)]
    private static extern uint FwpmGetAppIdFromFileName0(string path, out IntPtr blob);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmSubLayerAdd0(IntPtr engine, ref SubLayer layer, IntPtr security);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionAbort0(IntPtr engine);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionBegin0(IntPtr engine, uint flags);

    [DllImport("fwpuclnt.dll")]
    private static extern uint FwpmTransactionCommit0(IntPtr engine);
    #endregion

    #region 嵌套类型
    [StructLayout(LayoutKind.Sequential)]
    public struct ActionData
    {
        #region Field
        public uint Type;
        public Guid Key;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Blob
    {
        #region Field
        public uint Size;
        public IntPtr Data;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Condition
    {
        #region Field
        public Guid Key;
        public uint Match;
        public Value Value;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ContextData
    {
        #region Field
        public ulong Low;
        public ulong High;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DisplayData
    {
        #region Field
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Name;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Description;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Filter
    {
        #region Field
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public Blob Data;
        public Guid Layer;
        public Guid SubLayer;
        public Value Weight;
        public uint Count;
        public IntPtr Conditions;
        public ActionData Action;
        public ContextData Context;
        public IntPtr Reserved;
        public ulong Id;
        public Value EffectiveWeight;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct Session
    {
        #region Field
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public uint Timeout;
        public uint Pid;
        public IntPtr Sid;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? User;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Kernel;
        #endregion
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SubLayer
    {
        #region Field
        public Guid Key;
        public DisplayData Display;
        public uint Flags;
        public IntPtr Provider;
        public Blob Data;
        public ushort Weight;
        #endregion
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    public struct Value
    {
        #region Field
        [FieldOffset(0)]
        public uint Type;

        [FieldOffset(8)]
        public IntPtr Pointer;

        [FieldOffset(8)]
        public byte UInt8;

        [FieldOffset(8)]
        public ushort UInt16;
        #endregion
    }
    #endregion
}
