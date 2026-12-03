# Morning reset for a station: closes RPS and Camera Flight Check (and its camera helper),
# then opens a fresh Camera Flight Check on the logged-on user's desktop. Run as SYSTEM by the
# scheduled Kaseya procedure (6:30am). Needs nothing else delivered. Documentation: DEPLOY.md.
# Exit codes: 0 completed (possibly with warnings), 1 ERROR, 2 INCOMPLETE (nobody logged on).
param(
    [ValidateSet('Yes', 'No')]
    [string]$CloseRps       = 'Yes',
    [ValidateSet('Yes', 'No')]
    [string]$OpenApp        = 'Yes',
    [string]$MinOpenVersion = '1.5.7'   # older builds hold the camera while waiting; don't open them
)

$ErrorActionPreference = 'Stop'

# --- CONFIG ---
$Root       = 'C:\preflight-ops-check'
$ExeName    = 'Camera Flight Check.exe'
$HelperName = 'CameraHost'             # the camera helper; holds the camera's USB connection
$RpsName    = 'CentricsRPSClient'      # RPS, the photo sales app
$Log        = Join-Path $Root 'restart.log'
$VersionTxt = Join-Path $Root 'version' # "Camera Flight Check <ver>" written by the build
$AppName    = 'CameraFlightCheck'      # task-name prefix
$StartWaitS = 45                       # how long to wait for the app's process to appear

$script:WarnCount = 0
function Write-Log([string]$Msg) {
    if ($Msg -like 'WARNING*') { $script:WarnCount++ }
    $line = '{0}  {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Msg
    Write-Output $line                                                  # -> procedure log
    Add-Content -Path $Log -Value $line -ErrorAction SilentlyContinue   # -> on-machine log
}

function Get-AppProcesses {
    # By install path or exe name, plus the camera helper. Killing the app alone would leave
    # CameraHost.exe running, and that is the process that keeps RPS out of the camera.
    $exeBase = [IO.Path]::GetFileNameWithoutExtension($ExeName)
    @(Get-Process | Where-Object {
        ($_.Path -and $_.Path -like "$Root\*") -or $_.ProcessName -eq $exeBase -or $_.ProcessName -eq $HelperName
    })
}

function Stop-Named([string]$Label, [scriptblock]$Find) {
    $procs = @(& $Find)
    if (-not $procs.Count) { Write-Log "$Label is not running"; return }
    Write-Log "$Label is open ($($procs.Count) process(es)), closing it"
    $procs | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 15 -and @(& $Find).Count; $i++) { Start-Sleep -Seconds 1 }
    if (@(& $Find).Count) { throw "$Label could not be closed" }
    Write-Log "$Label closed"
}

function Get-LoggedOnUserId {
    # A logged-on desktop always has an explorer.exe owned by that user (covers RDP too), and
    # this gives the DOMAIN\user form the scheduled task needs. Stations log on as chp, so
    # prefer it if more than one user is signed in.
    $owners = @()
    foreach ($p in @(Get-CimInstance Win32_Process -Filter "Name='explorer.exe'")) {
        $o = Invoke-CimMethod -InputObject $p -MethodName GetOwner
        if ($o.ReturnValue -eq 0 -and $o.User) { $owners += "$($o.Domain)\$($o.User)" }
    }
    $owners = @($owners | Select-Object -Unique)
    if (-not $owners.Count) { return $null }
    $chp = @($owners | Where-Object { $_ -like '*\chp' })
    if ($chp.Count) { return $chp[0] }
    if ($owners.Count -gt 1) { Write-Log "WARNING: several users signed in ($($owners -join ', ')), opening the app for $($owners[0])" }
    return $owners[0]
}

function Start-AsUser([string]$TaskUser, [string]$Exe, [string]$WorkDir) {
    # Starts the app in the user's desktop session through a one-off scheduled task
    # (Interactive, no password stored) and removes the task right away; the app keeps running.
    # Same method as Start-UserWindow in the kaseya-procedures templates.
    $taskName = "$AppName-MorningOpen"
    Unregister-ScheduledTask -TaskPath '\' -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    $action    = New-ScheduledTaskAction -Execute $Exe -WorkingDirectory $WorkDir
    $principal = New-ScheduledTaskPrincipal -UserId $TaskUser -LogonType Interactive -RunLevel Limited
    $settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Days 1)
    Register-ScheduledTask -TaskPath '\' -TaskName $taskName -Action $action -Principal $principal -Settings $settings | Out-Null
    try {
        Start-ScheduledTask -TaskPath '\' -TaskName $taskName
        Start-Sleep -Seconds 2
    } finally {
        Unregister-ScheduledTask -TaskPath '\' -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    }
}

function Get-InstalledVersion {
    if (-not (Test-Path -LiteralPath $VersionTxt)) { return $null }
    $first = @(Get-Content -LiteralPath $VersionTxt -TotalCount 1)[0]
    if ($first -match '(\d+\.\d+\.\d+)') { return [version]$Matches[1] }
    return $null
}

$exitCode = 0
try {
    Write-Log "=== Morning reset started on $env:COMPUTERNAME ==="

    # --- 0. File path check ---
    $exePath = Join-Path $Root $ExeName
    if (Test-Path -LiteralPath $exePath) { Write-Log "OK       $exePath" }
    else { throw "File path check: $exePath is missing (app not installed). Nothing was changed." }

    # --- 1. Close RPS ---
    if ($CloseRps -eq 'Yes') {
        Stop-Named 'RPS' { Get-Process -Name $RpsName -ErrorAction SilentlyContinue }
    }

    # --- 2. Close Camera Flight Check and its camera helper ---
    # Always, even if it looks fine: a copy left open from yesterday (or one with no window)
    # keeps the camera, and the old procedure skipped opening when one was already running.
    Stop-Named 'Camera Flight Check' { Get-AppProcesses }

    # --- 3. Open a fresh copy for the logged-on user ---
    if ($OpenApp -ne 'Yes') {
        Write-Log 'Opening the app is turned off (-OpenApp No)'
    } else {
        $ver = Get-InstalledVersion
        if (-not $ver -or $ver -lt [version]$MinOpenVersion) {
            # 1.5.6 and older start the camera helper at launch, so a copy waiting on the
            # Welcome screen holds the camera and RPS can't use it (location 0282, 2026-11-27/30).
            Write-Log "WARNING: not opening the app: this station has version $(if ($ver) { $ver } else { 'unknown' }), which holds the camera while it waits. It opens automatically once the station has $MinOpenVersion or newer (run the deploy procedure)."
        } else {
            $taskUser = Get-LoggedOnUserId
            if (-not $taskUser) {
                Write-Log 'Nobody is signed in, so the app was not opened'
                $exitCode = 2
            } else {
                Write-Log "Opening Camera Flight Check $ver for $taskUser"
                Start-AsUser -TaskUser $taskUser -Exe $exePath -WorkDir $Root
                $exeBase = [IO.Path]::GetFileNameWithoutExtension($ExeName)
                $up = $false
                for ($i = 0; $i -lt $StartWaitS; $i++) {
                    if (@(Get-Process -Name $exeBase -ErrorAction SilentlyContinue).Count) { $up = $true; break }
                    Start-Sleep -Seconds 1
                }
                if ($up) { Write-Log 'Camera Flight Check is open' }
                else     { Write-Log "WARNING: Camera Flight Check did not start within $StartWaitS s" }
            }
        }
    }

    if ($exitCode -eq 2) {
        Write-Log '=== Morning reset INCOMPLETE: apps closed, nobody signed in to open Camera Flight Check for ==='
    } elseif ($script:WarnCount) {
        Write-Log "=== Morning reset completed with $($script:WarnCount) WARNING(S), check the lines above ==="
    } else {
        Write-Log '=== Morning reset completed successfully ==='
    }
} catch {
    Write-Log "ERROR: $($_.Exception.Message)"
    $exitCode = 1
}
exit $exitCode
