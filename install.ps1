#Requires -Version 5.1
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$ConfigurationFile
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Run this installer in Windows PowerShell (powershell.exe).'
}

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
Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $app -Recurse
}
Copy-Item -LiteralPath $configuration -Destination (Join-Path $data 'config.json')

if (-not [System.Diagnostics.EventLog]::SourceExists($name)) {
    New-EventLog -LogName Application -Source $name
}
$exe = Join-Path $app 'ScreenTime.Windows.exe'
New-Service -Name $name -DisplayName 'Screen Time' -BinaryPathName ('"{0}"' -f $exe) `
    -StartupType Automatic | Out-Null
Start-Service -Name $name
