#Requires -Version 7
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$ConfigurationFile
)

$ErrorActionPreference = 'Stop'
$name = 'ScreenTime'
$root = Join-Path $env:ProgramFiles $name
$app = Join-Path $root 'app'
$data = Join-Path $root 'data'
$source = (Resolve-Path -LiteralPath $PublishDirectory).Path
$configuration = (Resolve-Path -LiteralPath $ConfigurationFile).Path
if (Test-Path -LiteralPath $root) {
    throw "$root already exists. See the README for manual build replacement."
}
if (-not (Test-Path -LiteralPath (Join-Path $source 'ScreenTime.Windows.exe') -PathType Leaf)) {
    throw 'Expected ScreenTime.Windows.exe in the framework-dependent publish output.'
}
if (-not (Test-Path -LiteralPath $configuration -PathType Leaf)) {
    throw 'Expected a JSON configuration file.'
}

New-Item -ItemType Directory -Path $root | Out-Null
$acl = Get-Acl -LiteralPath $root
$acl.SetAccessRuleProtection($true, $false)
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $identity = [System.Security.Principal.SecurityIdentifier]::new($sid)
    $rule = [System.Security.AccessControl.FileSystemAccessRule]::new(
        $identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.SetAccessRule($rule)
}
Set-Acl -LiteralPath $root -AclObject $acl
New-Item -ItemType Directory -Path $app, $data | Out-Null
# The child's tray runs from app: let users traverse the root (this folder only) and read app.
$users = [System.Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
foreach ($grant in @(@($root, 'None'), @($app, 'ContainerInherit,ObjectInherit'))) {
    $acl = Get-Acl -LiteralPath $grant[0]
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
        $users, 'ReadAndExecute', $grant[1], 'None', 'Allow'))
    Set-Acl -LiteralPath $grant[0] -AclObject $acl
}
Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $app -Recurse
}
Copy-Item -LiteralPath $configuration -Destination (Join-Path $data 'config.json')

if (-not [System.Diagnostics.EventLog]::SourceExists($name)) {
    [System.Diagnostics.EventLog]::CreateEventSource($name, 'Application')
}
$exe = Join-Path $app 'ScreenTime.Windows.exe'
New-Service -Name $name -DisplayName 'Screen Time' -BinaryPathName ('"{0}"' -f $exe) `
    -StartupType Automatic | Out-Null
Start-Service -Name $name
