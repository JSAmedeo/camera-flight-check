# DEPLOY.md — Field Installation Guide

Two ways to put Camera Flight Check on a station PC. Both are built with `npm run package`
and land in `dist\`.

**For the fleet rollout, use Option B (portable + Kaseya)** — that's the validated
path and the one the deployment procedure is written against. Option A is for
one-off or manual installs.

## Option A — Installer (one-off / manual installs)

**File:** `dist\installer\Camera Flight Check Setup.exe`

1. Copy `Camera Flight Check Setup.exe` to the station PC (USB stick is fine).
2. Double-click it. There are no prompts — it installs per-user in a few seconds and
   creates a **Start menu and desktop shortcut** ("Camera Flight Check").
3. Windows SmartScreen will likely warn because the exe is unsigned:
   click **More info → Run anyway**. (Code signing is a future item.)

- Installs to `%LocalAppData%\CameraFlightCheck\` — **no admin rights needed**.
- To uninstall: Settings → Apps → Camera Flight Check.

## Option B — Portable (no install at all)

**File:** `dist\CameraFlightCheck-<version>-portable.zip`

**This is the deployment path used for the Kaseya rollout.** The five steps
below are the whole procedure — an untouched machine taken through them
launches clean, with no SmartScreen or Defender prompt. Validated end to end on
a field machine 2026-09-24.

### What ships in the zip besides the app

Three field-tech files sit at the root of the extracted folder, next to the exe:

| File | What it's for |
|---|---|
| `First Launch.bat` | Clears Mark of the Web and starts the app — for hand-built machines (see below) |
| `Check Camera Helper.bat` | Diagnoses **"Camera helper is not running"** — double-click it |
| `diagnose-camera-helper.ps1` | What that .bat runs; can be called directly |

`Check Camera Helper.bat` is written for a support agent, not a developer: it explains
what it's for, refuses nothing it doesn't have to, and drops a **report folder on the
Desktop** — `camera-helper-report_<PC>_<date>` holding `report.txt` (the full on-screen
output, with machine name and Windows version) and a copy of `camera-host.log`. The
closing screen tells the agent to zip that folder and email it, so the log reaches IT
instead of a verdict being read out over the phone. If the app is open it offers to run
everything except the live camera test rather than turning the agent away — the log scan
that names the cause doesn't need the app closed.

They're shipped deliberately: a station has the deploy folder and nothing else, so a
troubleshooting tool that lives only in the repo can't be run where it's needed. Both are
read-only or self-contained — nothing that rewrites a station's config ships here.

### Setting a machine up by hand — use `First Launch.bat`

For a one-off or test machine, unzip anywhere and **double-click
`First Launch.bat`** (it sits at the top of the folder, next to the exe). It
does step 5 below and then starts the app, so a hand-built machine gets the
same clean first launch the Kaseya procedure produces.

It prints what it did (`Unblocked 12 file(s)`, or `Nothing was blocked`),
needs no admin rights, and is safe to run again — **run it again after
dropping in a new version**, because the mark is per file and a new zip
arrives tagged.

It is a convenience for manual setups, not a replacement for the procedure
below: Kaseya should still run step 5 itself rather than invoking this file.

### Kaseya deployment procedure

| # | Step | Detail |
|---|---|---|
| 0 | Close the app if it's open | `taskkill /F /IM "Camera Flight Check.exe"` then `taskkill /F /IM CameraHost.exe` — "not found" errors are fine and mean it wasn't running |
| 1 | Create the install folder | `C:\preflight-ops-check` |
| 2 | Download the portable zip | from the FTP server, `0bk.net/chp/installers` |
| 3 | Extract into the folder | contents go directly in `C:\preflight-ops-check` — the exe sits at the root, not in a subfolder |
| 4 | Create a desktop shortcut | target `C:\preflight-ops-check\Camera Flight Check.exe`, named **`Pre-Flight Ops Check`** |
| 5 | Clear Mark of the Web | `Get-ChildItem "C:\preflight-ops-check" -Recurse -File \| Unblock-File` |

Notes that matter for the procedure:

- **Step 0 matters on every update, not just the first install.** Only one copy of
  the app can run, so opening it while an older copy is still running (even
  minimized) just brings the old copy forward, and the station keeps running the
  old code until it's fully closed. That's what made a 1.5.6 update look like it
  hadn't applied on a test machine (2026-11-10). A running copy also locks its
  files, so extracting over it can fail part-way. Kill `CameraHost.exe` too: it's
  the camera helper, and one left behind holds the camera's USB connection.
- **Close the app right before the old files are removed, not before the
  download.** `Deploy-PreflightOpsCheck.ps1` does this on an update since
  2026-12-09. At location 1100 on 2026-12-01 the app was closed first, an operator
  opened it again during the one-minute download, and the delete stopped partway on
  a file the camera helper had open. That left a half-removed install, and the
  station logged no check runs until the deploy was re-run on 12-03. Schedule
  deploys outside opening hours as well.

- **Step 5 must run before the app is ever launched.** A zip that arrived over a
  network carries Windows' "Mark of the Web", and Windows propagates it to every
  extracted file — that tag, not the app, is what triggers SmartScreen. Clearing
  it avoids the prompt outright rather than relying on someone at the station
  clicking through it. No admin rights needed, and it prints nothing on success.
- **Delete the superseded zip from the distribution point when you upload a new
  one.** Builds up to and including 1.5.1 packaged internal data files inside
  `resources/app` (fixed in 1.5.2 — see CONTEXT.md § Open Items #22), so old
  copies shouldn't linger. It also removes any chance of a station pulling the
  wrong version.
- **It has to run again for every version pushed.** The mark is per file, not
  per folder, so a new zip arrives tagged again. Unblocking the *zip* before
  extracting works too and is one call instead of ~180 —
  `Unblock-File "<path>\CameraFlightCheck-<version>-portable.zip"` — since the
  tag propagates from the archive to whatever comes out of it.
- **Verify step 5 worked** by re-running the check; empty output means clean:
  ```powershell
  Get-ChildItem "C:\preflight-ops-check" -Recurse -File |
    Where-Object { Get-Item $_.FullName -Stream Zone.Identifier -ErrorAction SilentlyContinue } |
    Select-Object -ExpandProperty FullName
  ```
- **No Defender exclusion is needed.** A clean machine taken through these steps
  launches without one. If a prompt still appears, read it before excluding
  anything — "Windows protected your PC" means step 5 didn't run or ran against
  the wrong path, whereas an actual Defender threat notice is a different problem
  and worth investigating rather than excluding away.
- **Name the shortcut `Pre-Flight Ops Check`, not the exe's own name.** Windows
  would default it to "Camera Flight Check" after the exe, but what operators see
  in the app's top bar is **Pre-Flight Ops Check** — the shortcut should match the
  app, not the filename. (If that title is ever changed, it lives in `strings.js`
  under `app.title`, and this step should change with it.)
- **The shortcut needs no icon file.** A Windows shortcut takes its icon from the
  target exe, which carries the app icon, so step 4 is just target + name.
- **The folder must stay writable.** The app writes `location-directory.json`
  (~145KB of mall names and manager contacts) next to the exe, and by default
  also creates `Logs\`, `Photos\` and `Diagnostics\` under the same root.
- **To confirm which build is running** without launching it: right-click
  `Camera Flight Check.exe` → Properties → Details → ProductVersion.
- **To remove it completely**, delete the folder and the shortcut.

## Collecting logs from the field (Kaseya)

Until the app posts to the company API, every station's logs exist only on that
station. The **Pre-Flight Harvest Logs** procedure pulls them back as one zip per
machine. It uses the same pattern as the deploy procedure: the PowerShell does the
work and the Kaseya steps just deliver it, run it and collect the result. The
script is [kaseya-procedure-files/Harvest-PreflightLogs.ps1](kaseya-procedure-files/Harvest-PreflightLogs.ps1),
uploaded to VSA as `VSASharedFiles\Harvest-PreflightLogs.ps1`. Verified end to end on
PGI-TEST01, 2026-11-18.

### What it collects

It copies these files and never moves or deletes them:

| Item | Path on the station |
|---|---|
| Run log, every run on the machine | `C:\Users\<user>\AppData\Roaming\Camera Flight Check\check-runs.jsonl` |
| Station settings | `...\Camera Flight Check\settings.json` |
| Pre-1.5.6-reset backup | `...\Camera Flight Check\settings.json.before-reset` (only where it exists) |
| Camera helper log (fallback) | `...\Camera Flight Check\camera-host.log` (only where Diagnostics wasn't usable) |
| Crash dumps | `...\Camera Flight Check\Crashpad\reports\` (only if the app crashed) |
| Installed build | `C:\preflight-ops-check\version`, `installed-version.txt`, `deploy.log` |
| Morning reset log | `C:\preflight-ops-check\restart.log` (only once the 6:30am reset has run there) |
| Per-run session logs | `C:\preflight-ops-check\Logs\sessions\*.jsonl` |
| Camera helper log | `C:\preflight-ops-check\Diagnostics\camera-host.log` |
| Grey-card attempts | `C:\preflight-ops-check\Diagnostics\calibrations\<run>\analysis.json` |
| Helper diagnostic reports | `C:\Users\*\Desktop\camera-helper-report_*\` (only if one was run with `-Report`) |

- **It checks every profile under `C:\Users`**, not just `chp`.
- **It reads each profile's `settings.json`** for the Completion Logs and
  Diagnostics folders, so it follows an admin who moved them in Settings > File
  Output Paths. The defaults above are always checked as well.
- **There are no test photos to collect.** Nothing in the app saves them yet.

Each zip opens to a single `COMPUTERNAME_yyyy-MM-dd_HHmm` folder, so any number of
them can be extracted side by side. Inside, `manifest.txt` lists what was collected,
what wasn't on the machine (normal for most of the "only where" rows) and anything
that couldn't be copied.

### Procedure steps

All paths are in the agent's temp folder, `#vAgentConfiguration.agentTempSecureDir#`,
shown below as `<tmp>`.

| # | Step | Settings |
|---|---|---|
| 1 | `writeFile` | `VSASharedFiles\Harvest-PreflightLogs.ps1` → `<tmp>\Harvest-PreflightLogs.ps1` |
| 2 | `executeShellCommandToVariable` | System, 64-bit: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<tmp>\Harvest-PreflightLogs.ps1" -OutFile "<tmp>\PreflightLogs.zip"` |
| 3 | `writeProcedureLogEntry` | `#global:cmdresults#` (the harvest's own output) |
| 4 | `executeShellCommandToVariable` | System, 64-bit: `powershell.exe -NoProfile -Command "[Console]::Write((Get-Date -Format yyyy-MM-dd_HHmm))"` |
| 5 | `getFile` | `<tmp>\PreflightLogs.zip` → `PreflightLogs-#vMachine.ComputerName#-#global:cmdresults#.zip`, "Save existing version then get file without alert" |
| 6 | `deleteFile` | `<tmp>\Harvest-PreflightLogs.ps1` |
| 7 | `deleteFile` | `<tmp>\PreflightLogs.zip` |
| 8 | `writeProcedureLogEntry` | `Stamp: #global:cmdresults#` |

The uploaded file lands in each machine's GetFiles folder on the VSA server, named
like `PreflightLogs-PGI-TEST01-2026-11-18_1526.zip`.

Notes that matter for the procedure:

- **It's safe to run during a shift.** It never closes the app or touches the
  camera, unlike the deploy. Run as System, it has no window on the operator's
  screen. It runs at idle CPU priority. It reads files in a sharing mode that lets
  the app keep writing to them. A plain `Copy-Item` blocks the app's run-log
  write, and the app doesn't retry that write, so the run's record would be lost.
- **Step 4 overwrites `#global:cmdresults#` with just the date stamp.** That's why
  step 3 has to log the harvest output before it. `[Console]::Write` (not
  `Write-Output`) keeps a line break out of the file name.
- **Steps 2 and 4 must run as System, not User.** With User, a station with nobody
  logged in fails the step and the zip is never uploaded.
- **Size: about 7–100 KB per station with the default `-Calibrations Json`.** That's
  fine over a venue's cellular router. Adding `-Calibrations All` to step 2 also
  collects the grey-card photos, up to about 60 MB per station. Keep that for a
  single station you're troubleshooting, not a fleet sweep. `-Calibrations None`
  skips grey-card attempts entirely.
- **Check a run in the procedure log.** The harvest output should end with
  `Zip written: ... (NN KB)` and `=== Log harvest completed ===`, and the `Stamp:`
  line should show only the date with nothing after it.
- **Harvested zips are real field data.** Zips saved into `kaseya-procedure-files/`
  are gitignored, and the folder is excluded from the packaged build in
  `scripts/dist.js`. Keep it that way.
- **History from before 2026-11-20 may be gone.** Until then, the deploy script
  cleared `C:\preflight-ops-check` on every update, keeping only `deploy.log` and
  `installed-version.txt`. That deleted `Logs\` and `Diagnostics\`, so a station's
  session logs and helper log only go back to its last update. `check-runs.jsonl`
  is in AppData and was never affected. `Deploy-PreflightOpsCheck.ps1` now also
  keeps `Logs`, `Diagnostics`, `Photos` and `location-directory.json` (commit
  `ed80519`). It only takes effect once that copy is uploaded to VSA as
  `VSASharedFiles\Deploy-PreflightOpsCheck.ps1`.

## Morning reset (Kaseya, scheduled 6:30am)

The **Camera Flight Check - Morning Reset** procedure replaces the earlier
`CloseRPS_Start_Preflight` procedure. It closes RPS, closes Camera Flight Check
**and its camera helper**, then opens a fresh copy on the signed-in user's desktop,
so the app is waiting on the Welcome screen when staff arrive. The script is
[kaseya-procedure-files/Restart-PreflightOpsCheck.ps1](kaseya-procedure-files/Restart-PreflightOpsCheck.ps1),
uploaded as `VSASharedFiles\Restart-PreflightOpsCheck.ps1`. The importable procedure
is [kaseya-procedure-files/Procedure-MorningReset.xml](kaseya-procedure-files/Procedure-MorningReset.xml).

**Why it changed (location 0282, 2026-11-27 and 11-30).** The old procedure opened
the app only if it wasn't already running, and never closed the camera helper.
Two things went wrong:
- A 1.5.6 copy opened at 6:30 starts its camera helper at launch. When staff power
  the camera on hours later, that copy claims it, so RPS can't use it.
- A copy that opened without a window (screen locked at 6:30) was then left
  alone every morning after, because the procedure saw it as already running.

1.5.7 only runs the camera helper while a check is actually using the camera, and
this procedure always closes everything and starts fresh.

### What it does

| Step | Runs as | What |
|---|---|---|
| File path check | SYSTEM | `C:\preflight-ops-check\Camera Flight Check.exe` must exist, otherwise it stops with nothing changed |
| Close RPS | SYSTEM | `CentricsRPSClient.exe` (skip with `-CloseRps No`) |
| Close the app | SYSTEM | `Camera Flight Check.exe` and `CameraHost.exe`, waits up to 15 s |
| Open the app | Signed-in user (one-off scheduled task, removed right after) | Only if the installed build is **1.5.7 or newer** (read from `C:\preflight-ops-check\version`). Older builds are closed but not reopened, with a WARNING, so this procedure is safe to schedule before 1.5.7 reaches every station |

It prefers the `chp` user if several are signed in. With nobody signed in, it
closes the apps, opens nothing, and ends `INCOMPLETE` (exit 2).

### Procedure steps

| # | Step | Settings |
|---|---|---|
| 1 | `writeFile` | `VSASharedFiles\Restart-PreflightOpsCheck.ps1` → `<tmp>\Restart-PreflightOpsCheck.ps1` |
| 2 | `executeShellCommandToVariable` | System, 64-bit: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "<tmp>\Restart-PreflightOpsCheck.ps1"` |
| 3 | `writeProcedureLogEntry` | `#global:cmdresults#` |
| 4 | `IF checkVariable` | `#global:cmdresults#` Does Not Contain `Morning reset completed` → log "FAILED or INCOMPLETE" |
| 5 | `IF checkVariable` | `#global:cmdresults#` Contains `WARNING(S)` → log "finished with warnings" |
| 6 | `deleteFile` | `<tmp>\Restart-PreflightOpsCheck.ps1` |

After importing the XML, open the procedure in the editor and check both IF steps
came through; if not, add them by hand as above. A run takes under a minute, so a
5-minute time limit is plenty.

A good run ends with `Camera Flight Check is open` and
`=== Morning reset completed successfully ===`. The full history is in
`C:\preflight-ops-check\restart.log` on the station (kept across updates by the
deploy script).

## Station PC requirements

| Requirement | Notes |
|---|---|
| Windows 10/11 64-bit | tested on Windows 10 Pro 19045 |
| .NET Framework 4.8 | preinstalled on Windows 10 1903+ — only very old images need it ([download](https://dotnet.microsoft.com/download/dotnet-framework/net48)) |
| USB port + camera cable | camera must be ON and the mode dial on **M** for setting corrections |
| No vendor software needed | Canon EDSDK / Nikon PTP drivers are bundled; EOS Utility etc. does NOT need to be installed (and must not be running — it would hold the camera) |
| Outbound HTTPS to `db0.cherryhillprograms.com:8090` | **Optional but wanted.** The app's only network call — one background request per launch to fetch the location directory (mall name + Regional/District Manager contacts). Everything else works offline; a station that can never reach it just shows no mall name and no manager contacts. Reached successfully from three different mall networks 2026-09-24 |
| A writable install folder | The app writes `location-directory.json` beside the exe, and by default creates `Logs\`, `Photos\` and `Diagnostics\` under `C:\preflight-ops-check` |

## Field-test checklist

1. Close anything that may own the camera (RPS, EOS Utility, webcam apps).
2. Plug in the camera, power ON, mode dial on **M**.
3. Launch Camera Flight Check → Welcome → Set Checklist → Camera (grey-card
   calibration) → Test photo → **Finish and Launch RPS** (or **Finish and
   Close** if no exit app is configured — this releases the camera either way).
4. Data lands in `%APPDATA%\Camera Flight Check\check-runs.jsonl`, plus a
   per-run session log under whatever folder Settings → General → File
   Output Paths → Completion Logs points to (one JSON record per run
   start/completion — this is what will POST to the API later).

## Per-station admin setup (gear icon, top-right)

The Settings screen is **password-protected by default** (`Santa2026`) so
seasonal staff don't wander into camera limits or the RPS path — change it
(or turn the lock off) under General → Settings password. Per-station items
worth setting on first install: location number/station name, the exit app
to launch on Finish (or turn it off if the station doesn't use one), the
three File Output Paths if they shouldn't point at the default
`C:\preflight-ops-check\...` folders, and Help Config's contacts/docs list.

## Troubleshooting

- **"We can't find the camera"** — check cable/power, make sure no other app has the
  camera open, then Try again. Webcams are ignored by design.
- **"We can't find the camera" with the sub-line "Camera helper is not running"** — a
  *different* fault from the one above, and the sub-line is the whole diagnosis. It means
  `CameraHost.exe` was found and launched (a missing helper falls back to the simulator and
  shows a **Simulator** badge instead), then **exited**. So the build and the package are
  fine — the question is why the helper died. **Close the app**, then double-click
  **`Check Camera Helper.bat`** in the install folder (it ships in the zip, next to the
  exe, alongside `First Launch.bat`). It refuses to run while the app is open, since the
  app owns the helper. From a command prompt instead:
  ```powershell
  powershell -ExecutionPolicy Bypass -File "C:\preflight-ops-check\diagnose-camera-helper.ps1"
  ```
  The script takes its install root from **its own folder**, so it works wherever the
  build was extracted — no `-InstallRoot` needed unless you're running the copy in the
  repo's `scripts\` folder against a station elsewhere. It checks the whole chain in order
  — orphaned helper processes, Mark of the Web on `resources\camera-host`, .NET 4.8, the
  vendored DLLs, other apps holding the camera — tails `camera-host.log`, decodes the last
  exit code, and then actually launches the helper and sends it a `detect`, which surfaces
  the error Windows hides when the app spawns it with `windowsHide`. It is read-only: it
  changes no settings and deletes nothing. Most likely causes, in field order:
  1. **Mark of the Web on the helper.** The top suspect, because it looks like a working
     install: step 5 of the Kaseya procedure was skipped, somebody clicked **Run anyway**
     to get the *main* exe open, and that choice does not carry to a child process. The app
     launches fine and the helper is killed silently. Fix: `Get-ChildItem "C:\preflight-ops-check" -Recurse -File | Unblock-File`.
  2. **.NET Framework 4.8 missing** on an older image — the helper won't start at all
     (exit `0xC0000135`).
  3. **Antivirus quarantining `CameraHost.exe`** — an unsigned exe that drives USB.
  4. **A clean exit (code 0)** — the helper was told to quit at the end of a run and the
     camera screen was reached again without relaunching. Restarting the app clears it.

  **"Try again" on that screen cannot recover from this**, whatever the cause: the app only
  spawns the helper at startup (`setupCamera` in `main.js`), so once the process is gone every
  retry hits the same dead handle. Always close and reopen the app after fixing anything.
- **Yellow "camera is in Auto mode" warning** — turn the mode dial to M and press Re-check.
- **App opens as "Simulator"** (badge in the top bar) — the camera helper is missing
  from the package; rebuild with `npm run package`. Forcing simulator on purpose:
  run with `--simulate`.
- **SmartScreen blocks the app** ("Windows protected your PC") — the build is unsigned,
  so any copy that still carries Windows' "Mark of the Web" (anything that arrived over
  a network rather than local media) triggers this. Step 5 of the Kaseya procedure
  (see Option B) clears it before first launch — if it's still prompting, that step
  didn't run or ran against the wrong path. Confirm with the Zone.Identifier check in
  Option B, which lists exactly which files are still tagged. One-off fix on a single
  machine: `Get-ChildItem "C:\preflight-ops-check" -Recurse -File | Unblock-File`, or
  More info → Run anyway to get past it once without fixing the cause.
- **No mall name on the Welcome screen, or no manager contacts in Need Help** — both come from
  the location directory, so check them in this order under Settings → General. (1) Is a
  **location number** set? It's taken from the PC name when that matches `MALL####-Camera`,
  otherwise an admin has to enter it. (2) Does the line under Location Name say **"No location
  data for this number yet"**? Then either the station has never reached the feed, or this venue
  isn't in it — Settings → Help Config spells out which in plain language. (3) Has the fetch ever
  succeeded? `location-directory.json` sits next to the exe; no file means it never has. A station
  that fetched once keeps working offline indefinitely, so this is almost always a first-launch or
  firewall question, not an intermittent one. Note ~17 real venues (mostly zoos, aquariums and
  other attractions) genuinely have no managers listed at source — one card or none is correct
  there, not a fault.
- **A new build's changed default doesn't show up** (password still the old one, a
  list still showing the old entries) — the station has a saved `settings.json`, and a
  saved file always outranks the build's defaults: single values lose to the saved one,
  and lists are replaced wholesale. The build is almost certainly fine; confirm by
  checking `dist\Camera Flight Check-win32-x64\resources\app\main.js` before suspecting
  packaging. To fix a station without losing its location number, station name, output
  paths or feed settings, remove just the affected keys and let the defaults take over:
  ```powershell
  powershell -ExecutionPolicy Bypass -File scripts\reset-settings-keys.ps1 -Keys settingsPassword,skipReasons
  ```
  It keeps a `settings.json.bak`, supports `-WhatIf`, and the app picks the defaults up on
  the next launch. Note this only affects machines that have saved Settings at least once —
  a freshly deployed station has no `settings.json` and gets the new defaults automatically.
- **Grey-card correction looks wrong** (bad white balance, unexpected result, or the box
  keeps getting rejected as "doesn't look like a grey card") — every attempt is saved
  under Settings → General → File Output Paths → Diagnostics →
  `calibrations\<runId>-<timestamp>\`: the exact photo analyzed (`capture.jpg`, only for
  attempts that got far enough to be analyzed) plus the full record (`analysis.json`),
  including ones the app rejected (`"outcome": "rejected"`) or reverted
  (`"outcome": "reverted"`). Grab that folder before troubleshooting further — it's the
  fastest way to tell whether the sampled box was actually on the card. If a station's
  lighting makes every box placement fail (badly over/underexposed, glare, a shadow the
  strobe can't reach), the rejection message points at a "Revert to default settings"
  button next to Retake photo — it sets the camera to this station's configured defaults
  (Settings → Camera → Default Camera Settings — ISO/shutter/f-stop/white balance,
  shipped as ISO 400, 1/125, f/7, Auto) instead of leaving it at whatever it was
  mid-adjustment, shows a popup confirming what it's now set to, and takes a fresh photo
  on "Retake photo" so the operator lands right back on box-selection to try the grey
  card again. Turn diagnostics off under the General Settings tab ("Save a copy of each
  grey-card photo and reading") if a station shouldn't collect it; the newest 30 attempts
  stay in `calibrations\`, and older ones move to `calibrations\.trash\` rather than being
  deleted outright — recoverable there for a while (60 more generations) if something
  needed gets pruned before you grab it.

## Rebuilding the artifacts

```
npm run package
```
Builds the .NET camera helper, packages the Electron app, and produces both the
portable zip and the Squirrel installer. Bump `version` in `package.json` for each
field drop so installs and logs are traceable.
