#Requires -Version 7
param(
    [Parameter(Mandatory)][string]$Source,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version
)

$ErrorActionPreference = 'Stop'
$name = 'ScreenTime'
$app = Join-Path $env:ProgramFiles "$name\app"
$backup = "$app.previous"
$updates = Join-Path $env:ProgramData "$name\updates"
$marker = Join-Path $updates 'started-version'
$replaced = $false

function Stop-ScreenTime {
    Stop-Service -Name $name
    # Lock screen helpers run the same executable and keep the app folder open.
    $helpers = Get-Process -Name 'ScreenTime.Windows' -ErrorAction SilentlyContinue
    $helpers | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    $helpers | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 1
}

try {
    if (-not (Test-Path -LiteralPath (Join-Path $Source 'ScreenTime.Windows.exe'))) {
        throw 'The release does not contain ScreenTime.Windows.exe.'
    }
    Stop-ScreenTime
    Remove-Item -LiteralPath $backup, $marker -Recurse -Force -ErrorAction SilentlyContinue
    Move-Item -LiteralPath $app -Destination $backup
    $replaced = $true
    Copy-Item -LiteralPath $Source -Destination $app -Recurse
    Start-Service -Name $name
    $deadline = (Get-Date).AddSeconds(60)
    do {
        Start-Sleep -Seconds 2
        $started = (Get-Service -Name $name).Status -eq 'Running' -and
            (Get-Content -LiteralPath $marker -Raw -ErrorAction SilentlyContinue)?.Trim() -eq $Version
    } until ($started -or (Get-Date) -gt $deadline)
    if (-not $started) { throw "Version $Version did not start within 60 seconds." }
    [System.Diagnostics.EventLog]::WriteEntry($name, "Updated Screen Time to $Version.", 'Information')
}
catch {
    [System.Diagnostics.EventLog]::WriteEntry($name, "Screen Time update to $Version failed: $_", 'Error')
    if ($replaced) {
        try { Stop-ScreenTime } catch { }
        Remove-Item -LiteralPath $app -Recurse -Force -ErrorAction SilentlyContinue
        Move-Item -LiteralPath $backup -Destination $app
        Set-Content -LiteralPath (Join-Path $updates 'failed-version') -Value $Version
    }
    Start-Service -Name $name
    exit 1
}
