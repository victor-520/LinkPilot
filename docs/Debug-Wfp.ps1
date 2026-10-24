param([switch]$Worker)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$taskLog = Join-Path $PSScriptRoot 'wfp-debug-result.txt'
if (-not $Worker) {
    $taskShell = (Get-Process -Id $PID).Path
    $taskArguments = '-NoProfile -ExecutionPolicy RemoteSigned -File "' + $PSCommandPath + '" -Worker'
    $taskProcess = Start-Process -FilePath $taskShell -Verb RunAs -ArgumentList $taskArguments -WindowStyle Hidden -PassThru
    Write-Output "WFP debug worker PID: $($taskProcess.Id)"
    if ($taskProcess.WaitForExit(30000)) { if (Test-Path -LiteralPath $taskLog) { Get-Content -LiteralPath $taskLog }; exit $taskProcess.ExitCode }
    Write-Output 'Worker still running; inspect wfp-debug-result.txt for progress.'
    exit 2
}
$taskWfp = $null
$taskLines = [Collections.Generic.List[string]]::new()
function Record([string]$Text) {
    $taskLines.Add("$(Get-Date -Format o) $Text")
    [IO.File]::WriteAllLines($taskLog, $taskLines)
}
try {
    Record 'START: only LinkPilot.Checks.exe will be filtered; no global policy.'
    $taskIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not ([Security.Principal.WindowsPrincipal]$taskIdentity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Worker is not elevated.' }
    $taskAssembly = Join-Path $taskRoot 'LinkPilot.Core/bin/Debug/net8.0-windows/LinkPilot.Core.dll'
    $taskTarget = Join-Path $taskRoot 'LinkPilot.Checks/bin/Debug/net8.0-windows/LinkPilot.Checks.exe'
    if (-not (Test-Path -LiteralPath $taskTarget -PathType Leaf)) { throw 'Build Checks project first.' }
    Add-Type -Path $taskAssembly
    $taskWfp = [LinkPilot.Core.Wfp]::new()
    Record 'PASS: native WFP engine and dynamic sublayer opened.'
    $taskPolicy = [LinkPilot.Core.Policy]::new()
    $taskPolicy.Blocked.Add($taskTarget)
    $taskCount = $taskWfp.Apply($taskPolicy)
    if ($taskCount -ne 4) { throw "Expected 4 filters, got $taskCount" }
    Record 'PASS: single-EXE IPv4/IPv6 connect/receive filters added and read back (4).'
    $taskInvalid = [LinkPilot.Core.Policy]::new()
    $taskInvalid.Blocked.Add((Join-Path $taskRoot 'missing-debug-target.exe'))
    $taskFailed = $false
    try { $null = $taskWfp.Apply($taskInvalid) } catch { $taskFailed = $true; Record "EXPECTED failure: $($_.Exception.GetBaseException().Message)" }
    if (-not $taskFailed -or $taskWfp.Verify() -ne 4) { throw 'Transaction rollback failed.' }
    Record 'PASS: invalid EXE request rolled back; original four filters remain.'
    $taskCount = $taskWfp.Apply([LinkPilot.Core.Policy]::new())
    if ($taskCount -ne 0) { throw 'Failed to remove owned filters.' }
    Record 'PASS: owned filters removed and read back (0).'
    $taskWfp.Dispose()
    $taskWfp = $null
    Record 'PASS: dynamic session disposed. Network connectivity itself was not tested.'
    exit 0
} catch {
    Record "FAIL: $($_.Exception.ToString())"
    exit 1
} finally {
    if ($null -ne $taskWfp) { $taskWfp.Dispose(); Record 'CLEANUP: dynamic session disposed.' }
}
