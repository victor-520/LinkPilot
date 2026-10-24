param([switch]$RunNetworkChecks,[switch]$IncludeBrowser)
$ErrorActionPreference='Stop'
if(-not $RunNetworkChecks){throw '需要明确传入 -RunNetworkChecks；会短暂全禁，断开管道后恢复。'}
$taskRoot=Split-Path -Parent $PSScriptRoot
$taskOut=Join-Path $taskRoot '.vs\NetworkDiagnosis'
[IO.Directory]::CreateDirectory($taskOut)|Out-Null
$taskRun=[Guid]::NewGuid().ToString('N')
$taskResult=Join-Path $taskOut ('sequential-'+$taskRun+'.json')
$taskReport=[ordered]@{Run=$taskRun;Started=(Get-Date -Format o);Stages=@();Passed=$false;Restored=$false}
$taskConfig=Join-Path $env:LOCALAPPDATA 'LinkPilot\configuration.json'
$taskHash=(Get-FileHash -LiteralPath $taskConfig).Hash
$taskPipe=$null;$taskReader=$null;$taskWriter=$null;$taskBroker=$null
function Record([string]$Name,$Data){$taskReport.Stages+=@{Name=$Name;Time=(Get-Date -Format o);Data=$Data};$taskReport|ConvertTo-Json -Depth 12|Set-Content -LiteralPath $taskResult -Encoding utf8;Write-Host ($Name+': '+($Data|ConvertTo-Json -Depth 5 -Compress))}
function Reply([int]$Timeout=15000){$taskRead=$taskReader.ReadLineAsync();if(-not $taskRead.Wait($Timeout)){throw '响应超时，关闭管道恢复。'};$taskLine=$taskRead.GetAwaiter().GetResult();if($null -eq $taskLine){throw '控制进程已断开。'};$taskValue=[Text.Json.JsonSerializer]::Deserialize($taskLine,[LinkPilot.Core.Reply]);if(-not $taskValue.Ok){throw $taskValue.Message};return $taskValue}
function Beat{$taskWriter.WriteLine('status');$null=Reply}
function Apply($Policy){$taskWriter.WriteLine([Text.Json.JsonSerializer]::Serialize($Policy,[LinkPilot.Core.Policy]));$taskValue=Reply;Record 'Policy' @{Filters=$taskValue.Filters;Software=@($Policy.SoftwareRules|Where-Object {-not $_.Blocked}|ForEach-Object Name)}}
function Probe($Target,[bool]$Expected,[string]$Stage){
    Beat
    $taskInfo=[Diagnostics.ProcessStartInfo]::new($Target.Path);$taskInfo.UseShellExecute=$false;$taskInfo.CreateNoWindow=$true;$taskInfo.WindowStyle='Hidden';$taskInfo.RedirectStandardOutput=$true;$taskInfo.RedirectStandardError=$true
    if($Target.Name -eq 'curl'){$taskArgs=@('--noproxy','*','--resolve',('www.bing.com:80:'+$taskAddress),'--head','--connect-timeout','3','--max-time','5','--silent','--show-error','--output','NUL','--write-out','%{http_code}','http://www.bing.com/')}
    else{$taskCode='$ErrorActionPreference="Stop";try{$r=[Net.HttpWebRequest]::Create("http://LP_IP_ADDRESS/");$r.Host="www.bing.com";$r.Proxy=$null;$r.KeepAlive=$false;$r.AllowAutoRedirect=$false;$r.Timeout=4000;$r.ReadWriteTimeout=4000;$s=$r.GetResponse();[Console]::Write([int]$s.StatusCode);$s.Close();exit 0}catch{[Console]::Error.Write($_.Exception.GetBaseException().Message);exit 5}';$taskCode=$taskCode.Replace('LP_IP_ADDRESS',$taskAddress);$taskArgs=@('-NoProfile','-NonInteractive','-Command',$taskCode)}
    foreach($taskArg in $taskArgs){$taskInfo.ArgumentList.Add($taskArg)}
    $taskProcess=[Diagnostics.Process]::Start($taskInfo)
    try{$taskStdout=$taskProcess.StandardOutput.ReadToEndAsync();$taskStderr=$taskProcess.StandardError.ReadToEndAsync();if(-not $taskProcess.WaitForExit(10000)){throw '探测程序没有按超时退出。'};$taskText=$taskStdout.GetAwaiter().GetResult().Trim();$taskError=$taskStderr.GetAwaiter().GetResult().Trim();$taskOk=($taskProcess.ExitCode -eq 0 -and $taskText -match '^[23]\d\d$');Record ($Stage+' '+$Target.Name) @{Path=$Target.Path;Ok=$taskOk;Expected=$Expected;Status=$taskText;Error=$taskError};if($taskOk -ne $Expected){throw ($Stage+' '+$Target.Name+' 结果不符合预期。')}}finally{$taskProcess.Dispose()}
}
function Browser([string]$Stage,[bool]$Expected){
    $taskDeadline=[DateTimeOffset]::UtcNow.AddSeconds(90);$taskAck=Join-Path $taskOut ('ack-'+$taskRun+'.json')
    @{Run=$taskRun;Stage=$Stage;Expected=$Expected;Ack=$taskAck;Deadline=$taskDeadline.ToString('o');Result=$taskResult}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $taskOut 'browser-stage.json') -Encoding utf8
    Record ('READY '+$Stage) @{Ack=$taskAck;Deadline=$taskDeadline.ToString('o')}
    while([DateTimeOffset]::UtcNow -lt $taskDeadline){Beat;if(Test-Path -LiteralPath $taskAck){$taskAnswer=Get-Content -LiteralPath $taskAck -Raw|ConvertFrom-Json;if($taskAnswer.Run -eq $taskRun -and $taskAnswer.Stage -eq $Stage){Record $Stage $taskAnswer;if([bool]$taskAnswer.Ok -ne $Expected){throw '浏览器观察不符合预期。'};return}};Start-Sleep -Seconds 2}
    throw '浏览器验收到期；自动释放规则。'
}
try{
    if(Get-Process LinkPilot -ErrorAction SilentlyContinue){throw '已有 LinkPilot 进程；未启动第二套测试。'}
    Add-Type -Path (Join-Path $taskRoot 'LinkPilot.Core\bin\Debug\net8.0-windows\LinkPilot.Core.dll')
    $taskAddress=([Net.Dns]::GetHostAddressesAsync('www.bing.com').WaitAsync([TimeSpan]::FromSeconds(6)).GetAwaiter().GetResult()|Where-Object AddressFamily -eq InterNetwork|Select-Object -First 1).IPAddressToString
    if(-not $taskAddress){throw '基线 IPv4 解析失败。'}
    $taskTargets=@(@{Name='Windows PowerShell';Path=(Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe')},@{Name='curl';Path=(Join-Path $env:SystemRoot 'System32\curl.exe')},@{Name='Codex PowerShell runtime';Path=[Environment]::ProcessPath})
    $taskLocal=[LinkPilot.Core.Scanner]::Scan([string[]]@(),$null)
    $taskRequest=[LinkPilot.Core.ScanRequest]::new([Collections.Generic.List[string]]::new(),[Collections.Generic.List[LinkPilot.Core.SoftwareInstallation]]::new())
    foreach($taskTarget in $taskTargets){$taskRequest.Saved.Add($taskTarget.Path)}
    foreach($taskGroup in @($taskLocal.Software|Where-Object {$_.Name -eq 'Codex' -or [IO.Path]::GetFileName($_.Path) -in @('clash-verge.exe','msedge.exe')})){$taskRequest.Expanded.Add($taskGroup.Installation)}
    $taskName='LinkPilot-'+[Guid]::NewGuid().ToString('N');$taskPipe=[LinkPilot.Core.ControlChannel]::CreateServer($taskName)
    $taskBroker=Start-Process -FilePath (Join-Path $taskRoot 'LinkPilot\bin\Debug\net8.0-windows\LinkPilot.exe') -Verb RunAs -ArgumentList @('--broker',$taskName,$PID) -WindowStyle Hidden -PassThru
    if(-not $taskPipe.WaitForConnectionAsync().Wait(25000)){throw '控制会话连接超时。'}
    $taskReader=[IO.StreamReader]::new($taskPipe);$taskWriter=[IO.StreamWriter]::new($taskPipe);$taskWriter.AutoFlush=$true;$null=Reply
    $taskWriter.WriteLine('scan '+[Text.Json.JsonSerializer]::Serialize($taskRequest,[LinkPilot.Core.ScanRequest]));$taskScan=(Reply 60000).Scan
    if($taskScan.Incomplete.Count -ne 0){throw '组件扫描不完整。'}
    $taskClash=$taskScan.Software|Where-Object {[IO.Path]::GetFileName($_.Path) -eq 'clash-verge.exe'}|Select-Object -First 1
    $taskEdge=$taskScan.Software|Where-Object {[IO.Path]::GetFileName($_.Path) -eq 'msedge.exe'}|Select-Object -First 1
    if($null -eq $taskClash -or $null -eq $taskEdge){throw 'Clash 或 Edge 未发现。'}
    foreach($taskTarget in $taskTargets){$taskTarget.Group=$taskScan.Software|Where-Object {@($_.Components|Where-Object {[LinkPilot.Core.Policy]::SamePath($_.Path,$taskTarget.Path)}).Count -ne 0}|Select-Object -First 1;if($null -eq $taskTarget.Group){throw '测试程序归属缺失。'};Probe $taskTarget $true 'Baseline'}
    $taskAll=[LinkPilot.Core.Policy]::new();$taskAll.Mode='all';Apply $taskAll
    foreach($taskTarget in $taskTargets){Probe $taskTarget $false 'All blocked'}
    $taskMaintenance=@($taskScan.Software|Where-Object Name -eq 'Codex'|ForEach-Object Components|Where-Object {$_.Running -and [IO.Path]::GetFileName($_.Path) -in @('ChatGPT.exe','codex.exe','codex-code-mode-host.exe','node_repl.exe','codex-computer-use-swift.exe')}|ForEach-Object Path)
    foreach($taskPath in $taskMaintenance){$taskAll.Allowed.Add($taskPath)}
    $taskBase=$taskAll.SetSoftware($taskClash,$false);Apply $taskBase
    Record 'Proxy infrastructure' @{Components=$taskClash.Components.Count;MaintenancePaths=$taskMaintenance;ConfigurationWritten=$false}
    $taskPolicy=$taskBase.Copy()
    for($taskIndex=0;$taskIndex -lt $taskTargets.Count;$taskIndex++){$taskPolicy=$taskPolicy.SetSoftware($taskTargets[$taskIndex].Group,$false);Apply $taskPolicy;for($taskCheck=0;$taskCheck -lt $taskTargets.Count;$taskCheck++){Probe $taskTargets[$taskCheck] ($taskCheck -le $taskIndex) ('Allow step '+($taskIndex+1))}}
    $taskPolicy=$taskBase.Copy();Apply $taskPolicy;foreach($taskTarget in $taskTargets){Probe $taskTarget $false 'Revoked'}
    if($IncludeBrowser){Browser 'Edge blocked' $false;$taskPolicy=$taskPolicy.SetSoftware($taskEdge,$false);Apply $taskPolicy;Browser 'Edge allowed' $true;foreach($taskTarget in $taskTargets){Probe $taskTarget $false 'Edge allowed others blocked'}}
    Apply ([LinkPilot.Core.Policy]::new());foreach($taskTarget in $taskTargets){Probe $taskTarget $true 'Restored'};$taskReport.Passed=$true
}catch{$taskReport.Error=$_.Exception.GetBaseException().Message;Write-Host ('FAIL: '+$taskReport.Error)}
finally{if($null -ne $taskWriter){$taskWriter.Dispose()};if($null -ne $taskReader){$taskReader.Dispose()};if($null -ne $taskPipe){$taskPipe.Dispose()};if($null -ne $taskBroker){$taskReport.Restored=$taskBroker.WaitForExit(10000);$taskBroker.Dispose()}else{$taskReport.Restored=$true};$taskReport.ConfigurationUnchanged=((Get-FileHash -LiteralPath $taskConfig).Hash -eq $taskHash);$taskReport.Finished=Get-Date -Format o;$taskReport|ConvertTo-Json -Depth 12|Set-Content -LiteralPath $taskResult -Encoding utf8;[IO.File]::Copy($taskResult,(Join-Path $taskOut 'sequential-latest.json'),$true);Write-Host ('RESULT: '+$taskResult)}
if(-not $taskReport.Passed -or -not $taskReport.Restored -or -not $taskReport.ConfigurationUnchanged){exit 1}
