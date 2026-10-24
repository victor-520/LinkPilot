# LinkPilot 调试记录

2026-10-23 已修复跨 UAC 提权通信失败：管道 CurrentUserOnly 同时检查用户与提权级别，与普通 UI / 管理员控制进程的设计冲突。修复后真实 WPF 控制进程集成测试通过。

| 环节 | 修复前 | 修复后 |
|---|---|---|
| 直接调用 WFP | 动态会话、4 层规则、事务回滚、撤销通过 | 保留原实现 |
| 管道连接后启动响应 | 无响应即断开，控制进程退出码 0 | 正常返回启动成功 |
| 权限控制 | CurrentUserOnly，隐含要求相同提权级别 | 显式用户 SID ACL、禁止继承、FirstPipeInstance；客户端核对所有者 SID，双方核对 PID |
| 应用与核对 | 不能进入请求处理 | 创建并回读 4 个过滤器、status 回读 4 个、撤销回读 0 个 |
| 会话释放 | 未进入过滤阶段 | 断开管道后控制进程正常退出，退出码 0 |

原始证据：`wfp-debug-result.txt`、`channel-debug-result.txt`。测试只阻止本项目 `LinkPilot.Checks.exe`，未做全禁或独占。管道测试使用生产 CreateServer 工厂与真实 WPF `--broker` 进程。未验证实际网络连接阻止、独占新进程、DNS、系统策略前后完整对比。

修复后的 Debug 解决方案构建为 0 警告、0 错误；15 项非破坏性断言通过；Release 发布输出已更新。本次修改的 C# 文件为 ControlChannel.cs 与 Checks/Program.cs，CodeMaid 预检仍因不存在唯一已有 VS 实例而停止，未启动 VS、未降级替代整理。

附加修复：启动阶段的身份/锁异常尽可能以结构化错误回传，避免完全吞掉原因；管道已经关闭时仍以释放动态会话恢复为准。连接前失败仍可能表现为超时或断开，不能保证所有早期错误都能通过管道发送。

复现脚本（PowerShell 7；会请求 UAC）：

```powershell
.\docs\Debug-Wfp.ps1
.\docs\Debug-Channel.ps1
```

参考：[微软 PipeOptions 文档](https://learn.microsoft.com/en-us/dotnet/api/system.io.pipes.pipeoptions)明确说明 Windows 上 CurrentUserOnly 同时验证用户账户与提权级别。管道 ACL API 来自已有 .NET 8 运行时，无新增包依赖。
