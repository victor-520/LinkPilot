# 软件放行后的代理与 DNS 恢复计划

目标：修复全禁后放行 Clash Verge 和 Edge 仍无法联网的问题；用户已授权源码修改、Debug/x64 构建及可恢复的联网验收。

> 执行方式：按 superpowers:executing-plans 在当前已存在的 `codex/software-groups` 分支顺序完成；不委派、不提交或推送。

**设计依据：** 管理员只读检查确认 PID 5564 使用 `C:\ProgramData\clash-verge-service\cores\verge-mihomo.exe`；安装资源和实际服务的 SHA-256 相同。当前仅放行安装目录的 9 个组件。DNS 服务 SID 已启用，现有全禁策略也覆盖其宿主。

**实现选择：** 保留精确 EXE 规则和现有界面。增加经认证管道的只读管理员扫描；只使用本机登记确认的目录扩展，不在管理员端递归客户端提供的任意目录。Clash 的外部服务目录须满足固定布局、服务登记与服务二进制一致性。全禁存在放行例外或处于独占时，增加仅出站、DNS 服务 SID、svchost 路径、TCP/UDP 53 的必要例外。纯全禁仍无例外。相比按名称或父进程合并，此方案具有明确身份依据；相比整体允许 svchost，放行范围更小。

## 执行步骤

- [ ] `SoftwareChecks.cs` / `PolicyExceptionChecks.cs`：先复现外部核心遗漏、纯全禁与 DNS 例外边界；Debug/x64 定向构建并确认失败。
- [ ] `SoftwareCatalog.cs` / `Scanner.cs`：按已验证的 Clash 服务身份补充专属目录；权限不足或身份不符不得冒充整组完成。
- [ ] `Policy.cs` / `Wfp.cs`：构造 DNS 专用计划及原生多条件过滤器；保持软允许、系统原有策略、事务及动态会话恢复。
- [ ] `ControlChannel.cs` / `MainViewModel.cs`：应用软件策略前启用控制会话并读取管理员扫描结果；现有定期更新沿用该通道。
- [ ] 更新受影响的提示文字和 `SOFTWARE-GROUPS.md`；执行目标 C# 的 CodeMaid → CSharpier、目标 XAML 的 Styler。
- [ ] Debug/x64 构建 Core/UI/Checks 相关项目，执行非破坏检查；临时动态 WFP 会话依次验证原故障、补核心、补 DNS、无关程序仍阻止及会话退出恢复。保留结果，网络策略不持久化。

## 重点检查

服务同名但二进制不一致、客户端伪造软件目录、缺失/不可读目录、无软件例外的纯全禁、DNS 例外不得允许其他宿主或其他端口；联网测试用新连接并设置短超时，独立会话到期自动释放。
