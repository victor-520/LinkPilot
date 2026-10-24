# LinkPilot · 联网控制中心

已交付可构建、可启动的第一阶段源码：C# / WPF / .NET 8 / MVVM，Windows x64。管理员 WFP 规则与真实控制进程集成测试已通过，实际联网阻止/独占验收尚未完成，不能视为已通过全部网络验收的成品。第二阶段流量统计尚未启用。

![真实窗口扫描结果](docs/preview.png)

## 构建与运行

目标 Windows 10/11 x64；需要支持 .NET 8 的 SDK，运行需要 .NET 8 Desktop Runtime。本次使用 SDK 10.0.402 构建 net8.0-windows，Windows 10 上完成普通权限启动检查；Windows 11 未验证。无第三方 NuGet 依赖。

在此解决方案目录执行：

```powershell
dotnet build LinkPilot.sln -c Debug -m:1 -p:UseSharedCompilation=false
dotnet run --project LinkPilot.Checks -c Debug --no-build
dotnet run --project LinkPilot -c Debug --no-build
```

也可以打开 `LinkPilot.sln`。必须通过生成的 apphost EXE 启动界面，提权控制进程由该 EXE 的 `--broker` 模式启动；不支持 `dotnet LinkPilot.dll` 启动方式。

## 发布

以下为依赖桌面运行时的发布，交付整个输出目录：

```powershell
dotnet publish LinkPilot/LinkPilot.csproj -c Release --self-contained false -o artifacts/win-x64 -m:1 -p:UseSharedCompilation=false
.\artifacts\win-x64\LinkPilot.exe
```

如需自包含发布，以下命令需要对应运行时包；本次未执行自包含发布，也未做签名、安装器或 Windows 11 发布验收：

```powershell
dotnet publish LinkPilot/LinkPilot.csproj -c Release -r win-x64 --self-contained true -o artifacts/self-contained -m:1 -p:UseSharedCompilation=false
```

## 控制与恢复方案

过滤器仅由按需 UAC 提权的控制进程持有，普通权限 UI 不直接改网络。命名管道限制当前用户，并双向核对进程 PID。控制进程不以管理员身份读写用户配置文件，也不执行 shell 命令。单用户同一登录会话只允许一个控制进程。

```mermaid
flowchart LR
 U[普通权限界面] --> S[全局操作先保存快照]
 S --> P[受限管道 / 按需 UAC]
 P --> T[WFP 事务替换本工具过滤器]
 T --> V[按 ID 回读核对]
 V --> R[显示生效状态 / 保存配置及日志]
 P --> E[断开 / UI退出 / 25秒无心跳]
 E --> C[关闭动态会话 / 系统释放限制]
```

| 操作 | 实现与语义 |
|---|---|
| 单应用禁止 | 对 EXE App ID 正向匹配阻止，所有同路径实例一起受控 |
| 单应用允许 | 移除本工具对应阻止规则，原有系统策略继续裁决 |
| 全部允许 | 本工具规则集合清空；不增加系统放行、不关闭防火墙 |
| 全部禁止 | 无应用条件的阻止过滤器，覆盖新启动进程 |
| 仅此应用 | App ID 不等于目标路径的阻止过滤器；目标进入原有系统策略裁决，不强行绕过已有阻止规则 |
| 恢复上次配置 | 全局操作前快照恢复；恢复本身也保存操作前配置，支持来回切换 |
| 退出独占 | 恢复进入独占前的基线；连续切换独占目标保留基线 |
| 重启恢复 | 读取已保存意图；初始实际状态为未启用，点击“应用已保存配置”后重新 UAC、应用及核对 |

所有过滤器都在独立随机子层的动态会话中。事务失败回滚到上一组过滤器。仅删除本进程持有的过滤器 ID；不枚举删除他人规则，不修改防火墙配置、服务、默认策略或现有规则。UI 退出、控制进程退出或系统重启后本工具限制释放，是明确的故障开放策略；不提供开机前或无人值守的持续阻止。

配置、快照和操作日志位于 `%LOCALAPPDATA%\LinkPilot`。配置原子替换；损坏时保留文件、阻止写操作并显示错误。全局操作在应用前保存快照；成功后才保存新的配置意图。磁盘保存失败可能发生在系统已应用之后，须以界面当前模式和回读核对为准。

## 范围与边界

| 项目 | 实际范围与限制 |
|---|---|
| 扫描 | 合并可读取的进程路径、HKLM/HKCU 32/64 位 App Paths、卸载项 DisplayIcon、已有防火墙应用规则、保存及手动路径。按规范化完整路径忽略大小写去重。不递归磁盘、不发现所有便携软件或商店应用；权限受限项计入跳过数量 |
| IPv4 / IPv6 | 对 ALE_AUTH_CONNECT 和 ALE_AUTH_RECV_ACCEPT 两个地址族共四层创建阻止过滤器。未区分协议或接口 |
| DNS | 严格独占不额外豁免系统 DNS 服务。常规 DNS、DHCP、网络探测可能受限；目标可能依赖缓存或自己实现的 DoH。DNS 请求由系统服务代发时不能冒充目标程序流量 |
| 系统服务 | EXE 规则覆盖宿主全部实例；拒绝将常见系统宿主作为独占目标。不提供按服务 SID 细分功能 |
| 代理 / VPN | 按授权层看到的进程身份裁决；共享代理、隧道和转发会丢失最终应用身份。严格独占可能切断代理/VPN；不自动放行这些宿主，不声称支持所有第三方驱动、硬放行或重定向场景 |
| 已有连接 | 主要控制连接授权；策略变化是否及时影响已有 TCP/UDP 流取决于重授权行为。不能承诺立即切断所有存量连接；必须用新建连接验收 |
| 系统策略 | 不提升目标应用权限，也不绕过组织策略。第三方 WFP callout、硬放行、受保护进程需实际兼容验证 |
| 路径 | 以路径为身份，不能防御同路径 EXE 被替换；不以签名/哈希做安全身份认证。不适合作为恶意管理员对抗边界 |
| 状态 | “运行中”是扫描时快照；“本工具未限制”不是允许成功；“未采集”不是离线。列表支持搜索、筛选、点击列头排序、EXE 图标、长路径省略与悬停查看 |

## 流量统计第二阶段

尚未实现，不显示模拟速度或累计流量。拟使用管理员 ETW 内核网络事件采集，按 PID 与进程启动时间关联，发送/接收字节按本地日历日分桶，速率按采样间隔差分。需验证事件丢失、重传、PID 复用、系统代理归属、VPN 封装、IPv6、休眠和跨日处理；其口径不等于运营商计费。待第一阶段隔离网络验收通过后实施。

## 交付与验证

完整验收矩阵见 [VALIDATION.md](docs/VALIDATION.md)，架构与执行顺序见 [PLAN.md](docs/PLAN.md)。

本轮修复与管理员集成证据见 [DEBUG.md](docs/DEBUG.md)。

| 分类 | 状态 |
|---|---|
| 已实现 | 扫描、MVVM 界面、单应用/全局/独占过滤、快照、退出独占、动态异常恢复、配置持久化、回读及错误显示 |
| 已验证 | Debug 构建（0 警告/0 错误）、15 项非破坏性断言、真实窗口启动和真实扫描、XAML 内容保留/格式稳定性、Release 发布；管理员 WFP 创建/回读/事务回滚/撤销及真实控制进程通信/退出 |
| 未验证 | 真实网络连接阻止/恢复、独占新进程、IPv4/IPv6 连通性、DNS、异常释放后的网络恢复、既有策略前后对比、Windows 11/多屏 DPI |
| 未完成 | 流量采集；C# CodeMaid 整理受唯一已有 VS 条件阻塞，未降级替代 |

原生接口依据：[FWPM_FILTER0](https://learn.microsoft.com/en-us/windows/win32/api/fwpmtypes/ns-fwpmtypes-fwpm_filter0)、[FWP_VALUE0](https://learn.microsoft.com/en-us/windows/win32/api/fwptypes/ns-fwptypes-fwp_value0)、[过滤条件](https://learn.microsoft.com/en-us/windows/win32/fwp/filtering-condition-identifiers-)。结构布局断言只证明托管布局，不等同于系统过滤行为验证。
