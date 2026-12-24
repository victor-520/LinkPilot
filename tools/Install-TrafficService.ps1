#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Source,
    [string]$OwnerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
)
$ErrorActionPreference = 'Stop'
$name = 'LinkPilotTraffic'
$owner = [Security.Principal.SecurityIdentifier]::new($OwnerSid)
$account = $owner.Translate([Security.Principal.NTAccount]).Value
$sourcePath = (Resolve-Path -LiteralPath $Source).ProviderPath
$target = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'LinkPilotTraffic'
$exe = 'LinkPilot.TrafficService.exe'
if (Get-Process -Name LinkPilot -ErrorAction SilentlyContinue) { throw 'Exit LinkPilot before installing the service.' }
if ((Get-Service -Name $name -ErrorAction SilentlyContinue) -or (Test-Path -LiteralPath $target)) {
    throw 'Service or target already exists. Existing files and archives have been preserved.'
}
foreach ($file in @($exe,'LinkPilot.TrafficService.dll','LinkPilot.TrafficService.runtimeconfig.json','LinkPilot.TrafficService.deps.json','LinkPilot.Core.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path $sourcePath $file) -PathType Leaf)) { throw "Missing service file: $file" }
}
if ((Get-Item -LiteralPath $sourcePath).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Use a local build directory.' }
$files = @(Get-ChildItem -LiteralPath $sourcePath -Recurse -Force)
if ($files | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }) { throw 'Linked files are not supported.' }
if (!$PSCmdlet.ShouldProcess("$target ($account)",'Install and start automatic LocalSystem traffic collection from trusted build output')) { return }
$folder = New-Item -ItemType Directory -Path $target
$acl = Get-Acl -LiteralPath $folder.FullName
$acl.SetAccessRuleProtection($true,$false)
foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($id),'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
}
Set-Acl -LiteralPath $folder.FullName -AclObject $acl
foreach ($item in $files) {
    if ($item.PSIsContainer -or $item.Extension -notin '.dll','.json','.exe','.dat') { continue }
    $destination = Join-Path $target $item.FullName.Substring($sourcePath.TrimEnd('\').Length+1)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
    Copy-Item -LiteralPath $item.FullName -Destination $destination
}
New-Service -Name $name -DisplayName 'LinkPilot Traffic' -BinaryPathName ('"' + (Join-Path $target $exe) + '"') -StartupType Automatic
New-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -Name OwnerSid -PropertyType String -Value $owner.Value | Out-Null
Start-Service -Name $name
Get-Service -Name $name
