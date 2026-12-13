# LinkPilot · Windows 网络流量监控

实时查看上传和下载速度，找出最耗流量的软件，回看已采集的历史用量。

![LinkPilot 网络概览，展示实时网速曲线和今日软件流量排行](docs/network-overview.png)

## 快速上手

**运行 `LinkPilot.exe` → 在「网络概览」看实时网速 → 点击「开始监测（管理员）」→ 在「流量统计」查看软件用量和历史**

| 功能 | 能看到或操作什么 |
| --- | --- |
| 整机网速 | 查看整机或单张网卡的实时上传、下载和累计流量。普通权限即可使用。 |
| 软件流量 | 查看已归属的软件流量、今日排行和历史记录。启动软件监测需要管理员权限。 |
| 网速悬浮窗 | 在桌面随时查看实时网速和整机累计流量。 |
| 联网控制 | 在「网络控制」中禁止指定软件联网、仅允许指定软件联网或撤销限制。控制操作单独请求管理员权限。 |

依赖框架的版本需要 Windows x64 和 .NET 8 Desktop Runtime。软件与网卡的统计口径不同，代理和 VPN 会影响软件归属。LinkPilot 应用的联网限制在控制会话结束后释放。

<details>
<summary>源码运行、打包与验证</summary>

### 从源码运行

目标平台为 Windows 10/11 x64。源码构建需要支持 .NET 8 的 SDK，运行依赖框架的版本需要 .NET 8 Desktop Runtime。

```powershell
dotnet build LinkPilot.sln -c Debug -m:1 -p:UseSharedCompilation=false
dotnet run --project LinkPilot.Checks -c Debug --no-build
dotnet run --project LinkPilot -c Debug --no-build
```

手动启动时请使用生成的 `LinkPilot.exe`。程序通过同一个 EXE 启动按需提权的控制进程。

### 打包

生成依赖 .NET 8 Desktop Runtime 的 Windows x64 发布包。分发时请打包整个输出目录。

```powershell
dotnet publish LinkPilot/LinkPilot.csproj -c Release --self-contained false -o artifacts/win-x64 -m:1 -p:UseSharedCompilation=false
.\artifacts\win-x64\LinkPilot.exe
```

生成 Windows x64 免安装 ZIP，内置 .NET 8 Desktop Runtime。请在 ZIP 和发布输出目录尚不存在时执行，避免混入旧版本的文件或运行日志。

```powershell
dotnet publish LinkPilot/LinkPilot.csproj -c Release -p:PublishProfile=PortableWinX64 -o artifacts/LinkPilot-v1.0.1-win-x64 -m:1 -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) { throw 'LinkPilot 发布失败' }
Compress-Archive -LiteralPath artifacts/LinkPilot-v1.0.1-win-x64 -DestinationPath artifacts/LinkPilot-v1.0.1-win-x64.zip
```

使用时将整个 ZIP 解压到当前用户可写的目录，再双击其中的 `LinkPilot.exe`。

### 实现与验证

LinkPilot 使用 C#、WPF 和 .NET 8。软件流量通过 ETW 采集，联网控制使用 Windows Filtering Platform（WFP）。配置和快照位于 `%LOCALAPPDATA%\LinkPilot`，新操作日志写入 `LinkPilot.exe` 同目录的 `operations.log`。

已有记录覆盖 Windows 10 普通启动、整机流量界面、WFP 规则及控制进程集成。真实连接的阻断与恢复、Windows 11 以及自包含发布仍待验收。

- [流量统计设计](docs/TRAFFIC-PLAN.md)
- [联网控制设计与边界](docs/PLAN.md)
- [联网控制验收记录](docs/VALIDATION.md)
- [界面验证记录](docs/ui-redesign-validation.md)

</details>
