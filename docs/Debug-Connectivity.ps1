param([switch]$RunNetworkChecks)
$ErrorActionPreference = 'Stop'
if (-not $RunNetworkChecks) { throw '必须明确传入 -RunNetworkChecks；测试会短暂执行全禁并自动释放。' }
$taskRoot = Split-Path -Parent $PSScriptRoot
$taskOutput = Join-Path $taskRoot '.vs\NetworkDiagnosis'
[IO.Directory]::CreateDirectory($taskOutput) | Out-Null
$taskReportPath = Join-Path $taskOutput 'connectivity-result.json'
$taskReport = [ordered]@{ Started = (Get-Date -Format o); Stages = @(); Restored = $false }
$taskConfigPath = Join-Path $env:LOCALAPPDATA 'LinkPilot\configuration.json'
$taskConfigHash = (Get-FileHash -LiteralPath $taskConfigPath).Hash
$taskPipe = $null; $taskReader = $null; $taskWriter = $null; $taskBroker = $null
function Save-Stage([string]$Name, $Result) {
    $taskReport.Stages += [ordered]@{ Name=$Name; Time=(Get-Date -Format o); Result=$Result }
    $taskReport | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $taskReportPath -Encoding utf8
    Write-Host ($Name + ': ' + ($Result | ConvertTo-Json -Depth 6 -Compress))
}
function Read-Reply([int]$Timeout = 15000) {
    $taskRead = $taskReader.ReadLineAsync()
    if (-not $taskRead.Wait($Timeout)) { throw '控制进程响应超时；关闭管道以释放动态规则。' }
    if ($null -eq $taskRead.Result) { throw '控制进程已断开。' }
    $taskReply = [Text.Json.JsonSerializer]::Deserialize($taskRead.Result, [LinkPilot.Core.Reply])
    if (-not $taskReply.Ok) { throw $taskReply.Message }
    return $taskReply
}
function Send-Policy($Policy) {
    $taskWriter.WriteLine([Text.Json.JsonSerializer]::Serialize($Policy, [LinkPilot.Core.Policy]))
    $taskReply = Read-Reply
    Save-Stage 'Policy' @{Mode=$Policy.Mode;Filters=$taskReply.Filters}
}
function Heartbeat {
    $taskWriter.WriteLine('status')
    $null = Read-Reply
}
function Probe-Dns {
    $taskQuery = 'linkpilot-' + [Guid]::NewGuid().ToString('N') + '.bing.com'
    try {
        $taskAddresses = [Net.Dns]::GetHostAddressesAsync($taskQuery).WaitAsync([TimeSpan]::FromSeconds(5)).GetAwaiter().GetResult()
        return @{Ok=($taskAddresses.Count -gt 0); Query=$taskQuery; Addresses=@($taskAddresses | ForEach-Object IPAddressToString)}
    } catch { return @{Ok=$false; Query=$taskQuery; Error=$_.Exception.GetBaseException().Message} }
}
function Probe-Http {
    $taskInfo = [Diagnostics.ProcessStartInfo]::new((Join-Path $env:SystemRoot 'System32\curl.exe'))
    $taskInfo.UseShellExecute = $false; $taskInfo.CreateNoWindow = $true; $taskInfo.WindowStyle = 'Hidden'
    $taskInfo.RedirectStandardOutput = $true; $taskInfo.RedirectStandardError = $true
    foreach ($taskArg in @('--noproxy','*','--head','--connect-timeout','3','--max-time','5','--silent','--show-error','--output','NUL','--write-out','%{http_code}','http://www.bing.com/')) { $taskInfo.ArgumentList.Add($taskArg) }
    $taskProbe = [Diagnostics.Process]::Start($taskInfo)
    try {
        $taskStdout = $taskProbe.StandardOutput.ReadToEndAsync(); $taskStderr = $taskProbe.StandardError.ReadToEndAsync()
        if (-not $taskProbe.WaitForExit(10000)) { throw 'curl 未按自身超时退出。' }
        return @{Ok=($taskProbe.ExitCode -eq 0 -and $taskStdout.Result -match '^[23]\d\d$'); ExitCode=$taskProbe.ExitCode; Status=$taskStdout.Result; Error=$taskStderr.Result.Trim()}
    } finally { $taskProbe.Dispose() }
}
function Probe-Edge([string]$Name, [string]$Path) {
    $taskProfile = Join-Path $taskOutput ('edge-' + $Name + '-' + [Guid]::NewGuid().ToString('N'))
    $taskInfo = [Diagnostics.ProcessStartInfo]::new($Path)
    $taskInfo.UseShellExecute = $false; $taskInfo.CreateNoWindow = $true; $taskInfo.WindowStyle = 'Hidden'
    $taskInfo.RedirectStandardOutput = $true; $taskInfo.RedirectStandardError = $true
    foreach ($taskArg in @('--headless','--disable-gpu','--no-first-run','--no-default-browser-check',('--user-data-dir='+$taskProfile),'--timeout=6000','--dump-dom','http://www.bing.com/')) { $taskInfo.ArgumentList.Add($taskArg) }
    $taskProbe = [Diagnostics.Process]::Start($taskInfo)
    try {
        $taskStdout = $taskProbe.StandardOutput.ReadToEndAsync(); $taskStderr = $taskProbe.StandardError.ReadToEndAsync()
        if (-not $taskProbe.WaitForExit(18000)) { throw "Edge 测试未按时退出；保留独立测试目录 $taskProfile。" }
        $taskDom = $taskStdout.Result
        $taskTitle = [regex]::Match($taskDom, '<title>(.*?)</title>', 'Singleline').Groups[1].Value
        return @{Ok=($taskProbe.ExitCode -eq 0 -and $taskDom -match 'id="sb_form"' -and $taskDom -notmatch 'ERR_NAME_NOT_RESOLVED|ERR_NETWORK_ACCESS_DENIED'); ExitCode=$taskProbe.ExitCode; Title=$taskTitle; Bytes=$taskDom.Length; ErrorPage=($taskDom -match 'neterror|ERR_NAME_NOT_RESOLVED|ERR_NETWORK_ACCESS_DENIED'); Profile=$taskProfile}
    } finally { $taskProbe.Dispose() }
}
try {
    if (Get-Process -Name LinkPilot -ErrorAction SilentlyContinue) { throw '检测到已有 LinkPilot 进程，未启动第二套全局测试。' }
    Add-Type -Path (Join-Path $taskRoot 'LinkPilot.Core\bin\Debug\net8.0-windows\LinkPilot.Core.dll')
    $taskSaved = [Text.Json.JsonSerializer]::Deserialize([IO.File]::ReadAllText($taskConfigPath), [LinkPilot.Core.Configuration])
    $taskOld = $taskSaved.Desired.Copy()
    if ($taskOld.Mode -ne 'all' -or $taskOld.SoftwareRules.Count -ne 2) { throw '此验收仅接受当前全禁且只有 Clash/Edge 两项软件规则的故障快照。' }
    $taskClash = $taskOld.SoftwareRules | Where-Object { [IO.Path]::GetFileName($_.MainPath) -eq 'clash-verge.exe' }
    $taskEdge = $taskOld.SoftwareRules | Where-Object { [IO.Path]::GetFileName($_.MainPath) -eq 'msedge.exe' }
    if ($null -eq $taskClash -or $null -eq $taskEdge -or $taskClash.Blocked -or $taskEdge.Blocked) { throw '故障快照的软件身份不符合预期。' }
    $taskBaselineDns = Probe-Dns
    Save-Stage 'Baseline DNS' $taskBaselineDns
    $taskBaselineEdge = Probe-Edge 'baseline' $taskEdge.MainPath
    Save-Stage 'Baseline Edge' $taskBaselineEdge
    if (-not $taskBaselineDns.Ok -or -not $taskBaselineEdge.Ok) { throw '基线联网未通过，未执行全禁测试。' }
    $taskName = 'LinkPilot-' + [Guid]::NewGuid().ToString('N')
    $taskPipe = [LinkPilot.Core.ControlChannel]::CreateServer($taskName)
    $taskBroker = Start-Process -FilePath (Join-Path $taskRoot 'LinkPilot\bin\Debug\net8.0-windows\LinkPilot.exe') -Verb RunAs -ArgumentList @('--broker',$taskName,$PID) -WindowStyle Hidden -PassThru
    if (-not $taskPipe.WaitForConnectionAsync().Wait(25000)) { throw '控制进程连接超时。' }
    $taskReader = [IO.StreamReader]::new($taskPipe); $taskWriter = [IO.StreamWriter]::new($taskPipe); $taskWriter.AutoFlush=$true
    $null = Read-Reply
    $taskRequest = [LinkPilot.Core.ScanRequest]::new([Collections.Generic.List[string]]::new(), [Collections.Generic.List[LinkPilot.Core.SoftwareInstallation]]::new())
    foreach ($taskRule in $taskOld.SoftwareRules) { $taskRequest.Expanded.Add($taskRule.Installation()) }
    $taskWriter.WriteLine('scan ' + [Text.Json.JsonSerializer]::Serialize($taskRequest, [LinkPilot.Core.ScanRequest]))
    $taskScan = (Read-Reply 60000).Scan
    if ($taskScan.Incomplete.Count -ne 0) { throw '管理员扫描不完整，未执行全禁。' }
    $taskFixed = $taskOld.Reconcile($taskScan.Software)
    $taskActualCore = Join-Path $env:ProgramData 'clash-verge-service\cores\verge-mihomo.exe'
    if ($taskFixed.IsBlocked($taskActualCore)) { throw '实际代理核心仍未归组，未执行全禁。' }
    Save-Stage 'Broker scan' @{ClashPaths=($taskFixed.SoftwareRules | Where-Object Id -eq $taskClash.Id).Paths.Count;EdgePaths=($taskFixed.SoftwareRules | Where-Object Id -eq $taskEdge.Id).Paths.Count;CoreAllowed=$true}
    Send-Policy $taskOld
    $taskOldEdge = Probe-Edge 'old-members' $taskEdge.MainPath
    Save-Stage 'Old members Edge' $taskOldEdge
    Send-Policy $taskFixed
    $taskFixedDns = Probe-Dns
    Save-Stage 'Fixed DNS' $taskFixedDns
    Heartbeat
    $taskFixedEdge = Probe-Edge 'fixed' $taskEdge.MainPath
    Save-Stage 'Fixed Edge' $taskFixedEdge
    Heartbeat
    $taskUnrelated = Probe-Http
    Save-Stage 'Unrelated curl under fixed policy' $taskUnrelated
    Send-Policy ([LinkPilot.Core.Policy]::new())
    $taskRestoredHttp = Probe-Http
    Save-Stage 'Restored curl' $taskRestoredHttp
    $taskReport.Passed = (-not $taskOldEdge.Ok -and $taskFixedDns.Ok -and $taskFixedEdge.Ok -and -not $taskUnrelated.Ok -and $taskRestoredHttp.Ok)
} catch { $taskReport.Error=$_.Exception.GetBaseException().Message; Write-Host ('FAIL: '+$taskReport.Error) }
finally {
    if ($null -ne $taskWriter) { $taskWriter.Dispose() }
    if ($null -ne $taskReader) { $taskReader.Dispose() }
    if ($null -ne $taskPipe) { $taskPipe.Dispose() }
    if ($null -ne $taskBroker) {
        $taskReport.Restored = $taskBroker.WaitForExit(10000)
        if ($taskReport.Restored) { $taskReport.BrokerExitCode=$taskBroker.ExitCode }
        $taskBroker.Dispose()
    } else { $taskReport.Restored=$true }
    $taskReport.ConfigurationUnchanged = ((Get-FileHash -LiteralPath $taskConfigPath).Hash -eq $taskConfigHash)
    $taskReport.Finished = Get-Date -Format o
    $taskReport | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $taskReportPath -Encoding utf8
}
if (-not $taskReport.Passed -or -not $taskReport.Restored -or -not $taskReport.ConfigurationUnchanged) { exit 1 }
