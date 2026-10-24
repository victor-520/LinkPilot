$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$taskLog = Join-Path $PSScriptRoot 'channel-debug-result.txt'
$taskLines = [Collections.Generic.List[string]]::new()
function Record([string]$Text) {
    $taskLines.Add("$(Get-Date -Format o) $Text")
    [IO.File]::WriteAllLines($taskLog, $taskLines)
    Write-Host $Text
}
function Read-Reply {
    $taskRead = $taskReader.ReadLineAsync()
    if (-not $taskRead.Wait(15000)) { throw 'Timed out waiting for broker response.' }
    if ($null -eq $taskRead.Result) { throw 'Broker disconnected without response.' }
    $taskReply = $taskRead.Result | ConvertFrom-Json
    Record ($taskRead.Result)
    return $taskReply
}
$taskPipe = $null
$taskReader = $null
$taskWriter = $null
$taskBroker = $null
try {
    Record 'START: real WPF broker transport; only Checks.exe may be blocked.'
    $taskName = 'LinkPilot-' + [Guid]::NewGuid().ToString('N')
    Add-Type -Path (Join-Path $taskRoot 'LinkPilot.Core/bin/Debug/net8.0-windows/LinkPilot.Core.dll')
    $taskPipe = [LinkPilot.Core.ControlChannel]::CreateServer($taskName)
    $taskExe = Join-Path $taskRoot 'LinkPilot/bin/Debug/net8.0-windows/LinkPilot.exe'
    $taskBroker = Start-Process -FilePath $taskExe -Verb RunAs -ArgumentList @('--broker', $taskName, $PID) -WindowStyle Hidden -PassThru
    $taskConnect = $taskPipe.WaitForConnectionAsync()
    if (-not $taskConnect.Wait(20000)) { throw "Broker connection timed out. Exited=$($taskBroker.HasExited)" }
    $taskReader = [IO.StreamReader]::new($taskPipe)
    $taskWriter = [IO.StreamWriter]::new($taskPipe)
    $taskWriter.AutoFlush = $true
    $taskReply = Read-Reply
    if (-not $taskReply.Ok) { throw $taskReply.Message }
    $taskPolicy = @{ Mode = 'custom'; Blocked = @((Join-Path $taskRoot 'LinkPilot.Checks/bin/Debug/net8.0-windows/LinkPilot.Checks.exe')) }
    $taskWriter.WriteLine(($taskPolicy | ConvertTo-Json -Compress))
    $taskReply = Read-Reply
    if (-not $taskReply.Ok -or $taskReply.Filters -ne 4) { throw 'Broker failed to apply four filters.' }
    $taskWriter.WriteLine('status')
    $taskReply = Read-Reply
    if (-not $taskReply.Ok -or $taskReply.Filters -ne 4) { throw 'Broker readback mismatch.' }
    $taskWriter.WriteLine('{"Mode":"custom","Blocked":[]}')
    $taskReply = Read-Reply
    if (-not $taskReply.Ok -or $taskReply.Filters -ne 0) { throw 'Broker did not clear its filters.' }
    Record 'PASS: real broker startup, four-filter application, heartbeat/readback, removal.'
} catch {
    Record "FAIL: $($_.Exception.ToString())"
    throw
} finally {
    if ($null -ne $taskWriter) { try { $taskWriter.Dispose() } catch { Record "Writer close: $($_.Exception.GetBaseException().Message)" } }
    if ($null -ne $taskReader) { try { $taskReader.Dispose() } catch { Record "Reader close: $($_.Exception.GetBaseException().Message)" } }
    if ($null -ne $taskPipe) { $taskPipe.Dispose() }
    if ($null -ne $taskBroker) {
        if ($taskBroker.WaitForExit(10000)) { Record "Broker exit code after pipe disconnect: $($taskBroker.ExitCode)" }
        else { Record "Broker still running PID $($taskBroker.Id); inspect before further testing." }
        $taskBroker.Dispose()
    }
}
