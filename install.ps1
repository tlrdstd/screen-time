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

# SYSTEM and Administrators control everything; Users can read and run the app (the child's tray and
# lock screen run from it) but not open data, which has its own protected access list.
function New-ProtectedFolder([string]$Path, [string[]]$ReadOnly) {
    New-Item -ItemType Directory -Path $Path | Out-Null
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18', 'S-1-5-32-544') + $ReadOnly) {
        $rights = if ($ReadOnly -contains $sid) { 'ReadAndExecute' } else { 'FullControl' }
        $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
            [System.Security.Principal.SecurityIdentifier]::new($sid), $rights,
            'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}
New-ProtectedFolder $root @('S-1-5-32-545')
New-ProtectedFolder $data @()
New-Item -ItemType Directory -Path $app | Out-Null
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
