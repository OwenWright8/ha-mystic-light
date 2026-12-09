# Supervisor for the Mystic Light bridge. Must run elevated (the MSI SDK requires admin).
# MSI's SDK can crash the process outright (seen: heap corruption after days of polling),
# which nothing inside the process can catch, so the bridge runs as a child and is
# restarted whenever it exits.
#
# The SDK also only works while MSI's LEDKeeper2.exe is running and healthy, and the
# bridge can't fix that from inside. Seen so far: LEDKeeper2 gone entirely (SDK error -3,
# "MSI Application not found"), and LEDKeeper2 wedged after hours of device-change
# events (SDK error -2, timeout) until it was restarted. So when the bridge keeps
# failing to start, this script restarts the MSI side as well.
$here = $PSScriptRoot
$log = Join-Path $here 'bridge.log'
$worker = Join-Path $here 'bridge-worker.ps1'
$keeperExe = 'C:\Program Files (x86)\MSI\MSI Center\Mystic Light\LEDKeeper2.exe'
$keeperTask = 'Mystic Light LEDKeeper'

function Write-Log([string]$msg) { Add-Content $log "$((Get-Date).ToString('s')) $msg" }

function Test-Keeper { [bool](Get-Process LEDKeeper2 -ErrorAction SilentlyContinue) }

function Start-Keeper {
    # Started through its own task so LEDKeeper2 doesn't live in this task's process
    # tree: stopping or restarting the bridge task must not take it down with it.
    try {
        if (Get-ScheduledTask -TaskName $keeperTask -ErrorAction SilentlyContinue) {
            Start-ScheduledTask -TaskName $keeperTask
        } else {
            Start-Process $keeperExe -WorkingDirectory (Split-Path $keeperExe)
        }
    } catch { Write-Log "Couldn't start LEDKeeper2: $_" }
    for ($i = 0; $i -lt 30 -and -not (Test-Keeper); $i++) { Start-Sleep 1 }
    if (Test-Keeper) { Start-Sleep 10 } else { Write-Log 'LEDKeeper2 did not start' }
}

function Restart-Keeper {
    Get-Process LEDKeeper2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep 2
    Start-Keeper
}

# Text the worker appended to the log since $offset (the worker rotates the log at
# start-up, in which case the whole new file is its output).
function Read-LogSince([long]$offset) {
    if (-not (Test-Path $log)) { return '' }
    $fs = [IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
    try {
        if ($fs.Length -lt $offset) { $offset = 0 }
        [void]$fs.Seek($offset, 'Begin')
        (New-Object IO.StreamReader($fs)).ReadToEnd()
    } finally { $fs.Dispose() }
}

# A bridge left over from an earlier supervisor would hold the port and make every
# new one fail to start, so clear any out first.
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" |
    Where-Object { $_.CommandLine -like '*bridge-worker.ps1*' } |
    ForEach-Object {
        Write-Log "Stopping leftover bridge process $($_.ProcessId)"
        Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
    }

# Bridge runs in a row that never got the SDK working.
$failures = 0

while ($true) {
    $started = Get-Date
    $logStart = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }
    $proc = Start-Process powershell.exe -PassThru -Wait -WindowStyle Hidden `
        -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$worker`" -ParentPid $PID"
    $code = '0x{0:X8}' -f $proc.ExitCode
    $ranFor = (Get-Date) - $started
    $output = Read-LogSince $logStart
    Write-Log "Bridge exited with $code after $([int]$ranFor.TotalMinutes) min; restarting"

    if ($output -match 'SDK ready') { $failures = 0 } else { $failures++ }

    # Escalate while the SDK won't come up. Leave the first failure alone: right after
    # logon MSI Center is still starting LEDKeeper2 itself.
    if ($failures -ge 2 -and -not (Test-Keeper)) {
        Write-Log 'LEDKeeper2 is not running; starting it'
        Start-Keeper
    } elseif ($failures -gt 0 -and $failures % 6 -eq 3) {
        Write-Log "SDK failed to start $failures times in a row; restarting LEDKeeper2"
        Restart-Keeper
    } elseif ($failures -gt 0 -and $failures % 6 -eq 0) {
        Write-Log "SDK failed to start $failures times in a row; restarting Mystic_Light_Service and LEDKeeper2"
        try { Restart-Service Mystic_Light_Service -Force -ErrorAction Stop } catch { Write-Log "Couldn't restart Mystic_Light_Service: $_" }
        Restart-Keeper
    }

    # Back off if it is dying immediately, and much further once restarting MSI's side
    # hasn't helped either (e.g. an MSI Center update the SDK doesn't support).
    if ($failures -ge 12) { Start-Sleep 300 }
    elseif ($ranFor.TotalSeconds -lt 30) { Start-Sleep 30 }
    else { Start-Sleep 3 }
}
