// CameraHost — stdio JSON bridge between the Electron UI and real cameras.
//
// Speaks newline-delimited JSON on stdin/stdout:
//   request:  {"id":1,"cmd":"detect"}
//   response: {"id":1,"ok":true,"data":{...}}
//
// Commands:
//   detect                       -> { connected, model, serial }
//   settings                     -> { model, battery, iso, shutter, aperture, wb, quality,
//                                     isoValues, shutterValues, apertureValues, wbValues }
//   capture  {savePath}          -> { file }
//   set      {iso?, shutter?, aperture?, wb?} -> { applied: {..}, rejected: {..} }
//   afmode   {set?}              -> { supported, raw, label }  (Nikon focus setting; set is for support/testing)
//   release                      -> {}    (closes the USB session so RPS can attach)
//   quit                         -> {}    (release + exit)
//
// Built against digiCamControl's CameraControl.Devices (Canon EDSDK + Nikon PTP/WPD).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using CameraControl.Devices;
using CameraControl.Devices.Classes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CameraHost
{
    internal static class Program
    {
        private static CameraDeviceManager _manager;
        private static ICameraDevice _connectedDevice; // set by the CameraConnected event
        private static readonly object _captureLock = new object();
        private static ManualResetEvent _photoReady;
        private static PhotoCapturedEventArgs _lastPhoto;
        private static Control _pump; // marshals camera calls onto the message-pumped STA thread
        private static ApplicationContext _appContext;
        // The device whose CameraInitDone has fired. IsConnected flips earlier than that on
        // Nikon, and a focus write sent in between (~1-2s) is silently not taken (D5100).
        private static volatile ICameraDevice _initDone;

        [STAThread]
        private static void Main()
        {
            Log("CameraHost starting");

            // EDSDK requires a Windows message pump on the thread that initializes it —
            // without one, session-open callbacks never fire and the camera never
            // finishes connecting. Camera work runs on this pumped STA thread; the
            // stdio protocol runs on a background thread and marshals in via _pump.
            _pump = new Control();
            var _ = _pump.Handle; // force handle creation on this thread

            _manager = new CameraDeviceManager();
            // Without this, vendor SDK drivers (Canon EDSDK / Nikon) may not be used and
            // cameras fall back to the generic MTP driver, which cannot capture.
            _manager.UseExperimentalDrivers = true;
            _manager.PhotoCaptured += OnPhotoCaptured;
            _manager.CameraConnected += d =>
            {
                Log($"Camera connected: {d.DeviceName} via {d.GetType().Name} (IsConnected={d.IsConnected})");
                // Keep the best real camera: vendor-driver devices beat generic ones,
                // webcams (WebCameraDevice) are never eligible.
                if (IsRealCamera(d) && (_connectedDevice == null || Priority(d) > Priority(_connectedDevice)))
                    _connectedDevice = d;
                d.CameraInitDone += dev =>
                {
                    _initDone = dev;
                    Log($"Camera init done: {dev.DeviceName} (IsConnected={dev.IsConnected})");
                };
            };
            _manager.CameraDisconnected += d =>
            {
                if (ReferenceEquals(_connectedDevice, d)) _connectedDevice = null;
                Log("Camera disconnected: " + d.DeviceName);
            };

            var stdio = new Thread(StdioLoop) { IsBackground = true, Name = "stdio" };
            stdio.Start();

            _appContext = new ApplicationContext();
            Application.Run(_appContext); // pumps messages until quit
            Log("CameraHost exiting");
        }

        private static void StdioLoop()
        {
            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                long id = 0;
                try
                {
                    var req = JObject.Parse(line);
                    id = req.Value<long>("id");
                    var cmd = req.Value<string>("cmd") ?? "";
                    var args = req["args"] as JObject ?? new JObject();
                    var data = Dispatch(cmd, args);
                    Reply(id, true, data, null);
                    if (cmd == "quit") break;
                }
                catch (Exception ex)
                {
                    Log("ERROR " + ex);
                    Reply(id, false, null, ex.Message);
                }
            }
            _pump.BeginInvoke((Action)(() => _appContext.ExitThread()));
        }

        // Run a camera call on the pumped STA thread and return its result.
        private static T OnPump<T>(Func<T> fn)
        {
            if (!_pump.InvokeRequired) return fn();
            T result = default;
            Exception error = null;
            _pump.Invoke((Action)(() =>
            {
                try { result = fn(); } catch (Exception ex) { error = ex; }
            }));
            if (error != null) throw error;
            return result;
        }

        private static object Dispatch(string cmd, JObject args)
        {
            switch (cmd)
            {
                case "detect": return Detect();
                case "settings": return Settings();
                case "capture": return Capture(args.Value<string>("savePath"));
                case "set": return SetProps(args);
                case "release": Release(); return new { };
                case "quit": Release(); return new { };
                case "ping": return new { pong = true };
                case "afmode": // read the Nikon focus setting; {set:n} writes it (support/testing only)
                {
                    var dev = RequireDevice(); WaitForInit(dev);
                    var set = args.Value<int?>("set");
                    if (set.HasValue && IsNikon(dev))
                    {
                        if (set < 0 || set > 4 || set == 3) throw new Exception("set must be 0 (AF-S), 1 (AF-C), 2 (AF-A) or 4 (MF)");
                        bool ok = OnPump<bool>(() => WriteNikonAfVerified(dev, set.Value, 5000));
                        Log($"focus: set to {AfLabel(set)} by afmode command ({(ok ? "checked" : "NOT confirmed")})");
                    }
                    return OnPump<object>(() => ReadNikonAfMode(dev));
                }
                default: throw new Exception("Unknown command: " + cmd);
            }
        }

        // ---------------- commands ----------------

        private static object Detect()
        {
            OnPump<bool>(() => _manager.ConnectToCamera());
            // Device enumeration is asynchronous for some transports — give it a moment
            for (int i = 0; i < 20 && GetDevice() == null; i++) Thread.Sleep(250);
            foreach (var d in _manager.ConnectedDevices)
                Log($"  candidate: {d.DeviceName} [{d.GetType().Name}] IsConnected={d.IsConnected} real={IsRealCamera(d)} prio={Priority(d)}");
            Log($"  _connectedDevice: {(_connectedDevice == null ? "null" : _connectedDevice.GetType().Name)}");
            var dev = GetDevice();
            if (dev == null) return new { connected = false };
            Log("Device claimed by driver: " + dev.GetType().FullName);
            return new
            {
                connected = true,
                model = dev.DeviceName,
                serial = dev.SerialNumber,
                driver = dev.GetType().Name,
            };
        }

        private static object Settings()
        {
            var dev = RequireDevice();
            WaitForInit(dev);
            // Property values fill in asynchronously after init (Canon fires an event
            // per property) — IsConnected alone isn't enough. A populated ISO table is
            // the reliable "settings are loaded" signal (present even in Auto mode), but
            // on a Nikon D3400 (NikonD600Base driver) ISO's table arrives ~6s before
            // WB/battery/mode/quality do — gating on ISO alone read WB as null while the
            // camera was actually in a valid mode (A), which the UI mistakes for a
            // genuine Auto-dial warning. Wait for both; a true Auto-dial body still
            // exits via the same 12s cap since its WB table never arrives either.
            bool wbReread = false;
            for (int waited = 0; waited < 12000; waited += 250)
            {
                var loaded = OnPump<bool>(() =>
                    dev.IsoNumber != null && dev.IsoNumber.Values != null && dev.IsoNumber.Values.Count > 0 &&
                    dev.WhiteBalance != null && dev.WhiteBalance.Values != null && dev.WhiteBalance.Values.Count > 0 &&
                    dev.CompressionSetting != null && dev.CompressionSetting.Values != null && dev.CompressionSetting.Values.Count > 0);
                if (loaded) break;
                if (!wbReread) wbReread = OnPump<bool>(() => RereadStaleWb(dev));
                Thread.Sleep(250);
            }
            int? focusRaw = null;
            try { focusRaw = EnsureNikonFocus(dev); } catch (Exception ex) { Log("focus: " + ex.Message); }
            return OnPump<object>(() => new
            {
                model = dev.DeviceName,
                focusMode = focusRaw.HasValue ? AfLabel(focusRaw) : null, // Nikon only; lands in analysis.json

                battery = dev.Battery,
                mode = Val(dev.Mode),
                iso = Val(dev.IsoNumber),
                shutter = Val(dev.ShutterSpeed),
                aperture = Val(dev.FNumber),
                wb = Val(dev.WhiteBalance),
                quality = Val(dev.CompressionSetting),
                exposureComp = Val(dev.ExposureCompensation),
                isoValues = Vals(dev.IsoNumber),
                shutterValues = Vals(dev.ShutterSpeed),
                apertureValues = Vals(dev.FNumber),
                wbValues = Vals(dev.WhiteBalance),
            });
        }

        // Dial positions where the camera accepts WB/exposure writes (Canon and Nikon names).
        private static readonly HashSet<string> CreativeModes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "M", "Av", "Tv", "P", "A", "S", "B", "Bulb" };

        // digiCamControl's Canon driver builds the WB table once, at session start, and on a
        // dial change rebuilds ISO/shutter/aperture (ReInitIso etc.) but never WB. A body that
        // connected on the Auto dial (empty WB table) therefore kept reporting no WB after the
        // operator turned it to M, and the UI kept showing the Auto-mode warning over a
        // camera reading "M" (location 0882, 2026-11-21). When the mode is a creative one
        // but the table is empty, call the driver's own private InitWb() to read it again.
        // Returns true once it has tried, so it runs at most once per settings read.
        private static bool RereadStaleWb(ICameraDevice dev)
        {
            if (dev.IsoNumber == null || dev.IsoNumber.Values == null || dev.IsoNumber.Values.Count == 0) return false;
            var mode = Val(dev.Mode);
            if (mode == null || !CreativeModes.Contains(mode)) return false;
            var initWb = dev.GetType().GetMethod("InitWb",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (initWb == null) return true; // not a Canon driver; nothing to re-read with
            try
            {
                initWb.Invoke(dev, null);
                Log($"WB table empty in mode {mode}; re-read it -> {Vals(dev.WhiteBalance).Count} values, current={Val(dev.WhiteBalance) ?? "null"}");
            }
            catch (Exception ex)
            {
                Log("WB re-read failed: " + (ex.InnerException ?? ex).Message);
            }
            return true;
        }

        private static object Capture(string savePath)
        {
            var dev = RequireDevice();
            WaitForInit(dev);
            if (string.IsNullOrEmpty(savePath))
                savePath = Path.Combine(Path.GetTempPath(), "cfc-capture-" + DateTime.Now.Ticks + ".jpg");
            Directory.CreateDirectory(Path.GetDirectoryName(savePath));

            lock (_captureLock)
            {
                _photoReady = new ManualResetEvent(false);
                _lastPhoto = null;
            }

            // Nikon: we switch focus to MF for the shot ourselves and put it back ourselves.
            // digiCamControl's CapturePhotoNoAf does the same switch but its restore gives up
            // silently on a busy camera, skips the restore entirely when its first read came
            // back empty, and never happens at all if the helper is killed mid-shot. Field
            // stations' Nikons were being left on MF (reported 2026-12-18; reproduced on a
            // D5100 by killing the helper mid-capture). See NikonFocusGuard below.
            int? focusToRestore = null;
            bool focusUnknown = false;
            if (IsNikon(dev))
            {
                WaitForNikonInitDone(dev);
                var prep = OnPump<Tuple<int?, bool>>(() => PrepareNikonFocus(dev));
                focusToRestore = prep.Item1;
                focusUnknown = prep.Item2;
            }

            try
            {
                OnPump<object>(() =>
                {
                    dev.IsBusy = true;
                    if (IsNikon(dev) && focusUnknown)
                        dev.CapturePhotoNoAf(); // the 1.5.7 path: never worse than before when we can't read focus
                    else if (IsNikon(dev))
                        NikonCaptureRetryingBusy(dev);
                    else
                    {
                        try { dev.CapturePhotoNoAf(); }
                        catch { dev.CapturePhoto(); } // some bodies only expose AF capture
                    }
                    return null;
                });

                // wait on the stdio thread — the pump must stay free to deliver the photo event
                if (!_photoReady.WaitOne(TimeSpan.FromSeconds(20)))
                {
                    dev.IsBusy = false;
                    throw new Exception("Timed out waiting for the camera to return the photo");
                }

                var photo = _lastPhoto;
                OnPump<object>(() =>
                {
                    photo.CameraDevice.TransferFile(photo.Handle, savePath);
                    photo.CameraDevice.IsBusy = false;
                    return null;
                });
                return new { file = savePath };
            }
            finally
            {
                if (focusToRestore.HasValue)
                    RestoreNikonFocus(dev, focusToRestore.Value, "after capture");
            }
        }

        // ---------------- Nikon focus guard ----------------

        private static bool IsNikon(ICameraDevice dev) =>
            dev is CameraControl.Devices.Nikon.NikonBase && dev is CameraControl.Devices.BaseMTPCamera;

        private const uint PTP_SetDevicePropValue = 0x1016;

        // The driver's own lock (BaseCameraDevice.Locker, protected). Its background event
        // poll takes it every few hundred ms; a PTP call made outside it collides with the
        // poll and comes back busy or empty. On a D5100 that made focus reads fail for
        // seconds at a time and a restore give up after 30s. Hold it per operation only:
        // the photo-arrived event is delivered by that same poll.
        private static readonly System.Reflection.FieldInfo LockerField =
            typeof(BaseCameraDevice).GetField("Locker", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        private static T WithDeviceLock<T>(ICameraDevice dev, Func<T> fn)
        {
            var locker = LockerField?.GetValue(dev);
            if (locker == null) return fn();
            lock (locker) return fn();
        }

        private static int? ReadNikonAfRaw(ICameraDevice dev) => WithDeviceLock(dev, () =>
        {
            var r = ((CameraControl.Devices.BaseMTPCamera)dev).ExecuteReadDataEx(PTP_GetDevicePropValue, NIKON_AFModeSelect);
            return r == null || r.Data == null || r.Data.Length == 0 ? (int?)null : (int?)r.Data[0];
        });

        // A busy camera answers reads with no data; keep asking for a while.
        // Both loops are bounded by wall-clock time, not attempt count: a single call into a
        // busy Nikon can itself take seconds (one restore ran 32s on a D5100 when counted by
        // attempts), and a capture must stay well inside the bridge's 40s request timeout.
        private static int? ReadNikonAfSettled(ICameraDevice dev, int timeoutMs)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                int? v = null;
                try { v = ReadNikonAfRaw(dev); } catch { }
                if (v.HasValue || clock.ElapsedMilliseconds >= timeoutMs) return v;
                Thread.Sleep(200);
            }
        }

        // Write, then read back; repeat until the camera reports the value or time runs out.
        private static bool WriteNikonAfVerified(ICameraDevice dev, int value, int timeoutMs)
        {
            var mtp = (CameraControl.Devices.BaseMTPCamera)dev;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try { WithDeviceLock(dev, () => { mtp.SetProperty(PTP_SetDevicePropValue, new[] { (byte)value }, NIKON_AFModeSelect); return 0; }); } catch { }
                int? now = null;
                try { now = ReadNikonAfRaw(dev); } catch { }
                if (now == value) return true;
                if (clock.ElapsedMilliseconds >= timeoutMs) return false;
                Thread.Sleep(250);
            }
        }

        private static string AfLabel(int? v) =>
            v == null ? "unknown" : v.Value < AfModeLabels.Length ? AfModeLabels[v.Value] : "value " + v.Value;

        // Returns (focus setting to put back after the shot or null when nothing was changed,
        // true when the setting couldn't be read at all).
        private static Tuple<int?, bool> PrepareNikonFocus(ICameraDevice dev)
        {
            // A setting left behind by a helper that was killed mid-shot comes first: the camera
            // is on MF because of us, and reading it now would only say "MF".
            int? pending = PendingFocus.Get(dev.SerialNumber);
            // 15s: a D5100 answered nothing for ~4s after any focus write and ~8-10s after
            // connecting (2026-12-18; the field logs show the same "busy right after init",
            // e.g. 1393 on 12-02). Waiting it out beats failing the photo. The bridge gives
            // capture 60s (CAPTURE_TIMEOUT_MS) to fit this plus the photo and the restore.
            int? current = ReadNikonAfSettled(dev, 15000);
            if (pending.HasValue)
            {
                Log($"focus: found {AfLabel(pending)} saved from an interrupted capture (camera now {AfLabel(current)})");
                // only a successful read that isn't MF means someone already changed it;
                // an empty read (busy camera) must not throw the saved value away
                if (current.HasValue && current != 4) { PendingFocus.Clear(dev.SerialNumber); pending = null; }
            }
            int? original = pending ?? current;
            if (original == null)
            {
                Log("focus: could not read the focus setting; using the driver's own no-autofocus capture");
                return Tuple.Create((int?)null, true);
            }
            if (original == 3) { Log("focus: lens switch is on M; can't change that over USB, leaving it"); return Tuple.Create((int?)null, false); }
            if (original == 4)
            {
                // Policy (user, 2026-12-18): a station found on manual focus goes back to auto.
                // Older builds left many Nikons on MF, so MF here is almost always our leftover.
                // The shot itself still uses MF; the restore below then lands on autofocus.
                Log($"focus: found on {AfLabel(4)}; will set it to {AfLabel(AUTOFOCUS)} after the shot");
                original = AUTOFOCUS;
            }

            PendingFocus.Set(dev.SerialNumber, original.Value);
            bool ok = WriteNikonAfVerified(dev, 4, 2000);
            Log(ok ? $"focus: {AfLabel(original)} -> MF for the shot"
                   : $"focus: could not switch {AfLabel(original)} to MF; shooting anyway");
            return Tuple.Create(original, false);
        }

        // 5s cap keeps a capture inside the bridge's request timeout; a restore that runs out
        // of time stays in the restore file and is retried on the next settings read,
        // capture or release.
        // AF-A is what every fleet body (D3000-D3400, D5x00) offers in the viewfinder; a body
        // that refuses it falls back to AF-S, which every Nikon AF body has.
        private const int AUTOFOCUS = 2;          // AF-A
        private const int AUTOFOCUS_FALLBACK = 0; // AF-S

        // Returns the value now confirmed on the camera, or null if the write didn't take.
        private static int? RestoreNikonFocus(ICameraDevice dev, int value, string when)
        {
            bool ok;
            try
            {
                ok = OnPump<bool>(() => WriteNikonAfVerified(dev, value, 5000));
                if (!ok && value == AUTOFOCUS)
                {
                    ok = OnPump<bool>(() => WriteNikonAfVerified(dev, AUTOFOCUS_FALLBACK, 2000));
                    if (ok) value = AUTOFOCUS_FALLBACK;
                }
            }
            catch (Exception ex) { Log($"focus: restore {when} failed: {ex.Message}"); return null; }
            if (ok) PendingFocus.Clear(dev.SerialNumber);
            Log(ok ? $"focus: restored {AfLabel(value)} {when} (checked)"
                   : $"focus: could NOT restore {AfLabel(value)} {when}; will try again next time the camera is used");
            return ok ? value : (int?)null;
        }

        // Called from the camera screens' settings read and from release, so the camera is
        // right before an operator shoots and before RPS gets it:
        //  - put back a setting saved by a helper that died mid-shot;
        //  - otherwise, a camera on MF (camera setting) goes back to autofocus (policy, 2026-12-18).
        // Off the pump thread only: CameraInitDone is raised from the driver while we wait.
        private static void WaitForNikonInitDone(ICameraDevice dev)
        {
            for (int waited = 0; !ReferenceEquals(_initDone, dev) && waited < 8000; waited += 100) Thread.Sleep(100);
        }

        // Returns the focus setting as last known (read or just written), or null if unknown.
        private static int? EnsureNikonFocus(ICameraDevice dev)
        {
            if (dev == null || !IsNikon(dev)) return null;
            WaitForNikonInitDone(dev);
            int? pending = PendingFocus.Get(dev.SerialNumber);
            int? current = OnPump<int?>(() => ReadNikonAfSettled(dev, 2000));
            if (pending.HasValue)
            {
                if (current.HasValue && current != 4) { PendingFocus.Clear(dev.SerialNumber); return current; } // changed by hand since
                return RestoreNikonFocus(dev, pending.Value, "from an interrupted capture") ?? current;
            }
            if (current == 4)
            {
                Log($"focus: found on {AfLabel(4)}; switching to {AfLabel(AUTOFOCUS)}");
                return RestoreNikonFocus(dev, AUTOFOCUS, "from manual focus") ?? current;
            }
            if (current == 3) Log("focus: lens switch is on M; can't change that over USB");
            return current;
        }

        // Plain shutter release, retried while the camera reports busy (the previous photo is
        // still being written). Field logs at 1393/1346 show "MTP device busy" on retakes,
        // and a D5100 reproduced it on photos ~1.5s apart.
        // Sends the same no-autofocus release digiCamControl's CapturePhotoNoAf sends
        // (0x90C0 InitiateCaptureRecInSdram, or 0x100E when not capturing to SDRAM), without
        // its focus-mode juggling. dev.CapturePhoto() is NOT equivalent: on Nikon it sends
        // 0x90CB "AF and capture", which a D5100 on MF answered with busy until it failed.
        private const uint PTP_InitiateCapture = 0x100E;
        private const uint NIKON_InitiateCaptureRecInSdram = 0x90C0;
        private const uint PTP_RC_DeviceBusy = 0x2019;

        private static void NikonCaptureRetryingBusy(ICameraDevice dev)
        {
            var mtp = (CameraControl.Devices.BaseMTPCamera)dev;
            var nikon = (CameraControl.Devices.Nikon.NikonBase)dev;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                long waited = clock.ElapsedMilliseconds;
                uint rc;
                try
                {
                    rc = WithDeviceLock(dev, () =>
                    {
                        nikon.DeviceReady();
                        return dev.CaptureInSdRam
                            ? mtp.ExecuteWithNoData(NIKON_InitiateCaptureRecInSdram, 0xFFFFFFFF)
                            : mtp.ExecuteWithNoData(PTP_InitiateCapture);
                    });
                }
                catch (Exception ex) when (waited < 3000 && (ex.Message ?? "").IndexOf("busy", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    rc = PTP_RC_DeviceBusy; // the driver throws for busy instead of returning it
                }
                if (rc == PTP_RC_DeviceBusy && waited < 3000) { Thread.Sleep(250); continue; }
                if (waited > 0) Log($"capture: camera was busy, released after {waited} ms");
                ErrorCodes.GetException(rc); // throws for anything but OK
                return;
            }
        }

        // Survives the helper being killed: one line per camera serial, "serial=value".
        private static class PendingFocus
        {
            private static string FilePath => Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Camera Flight Check", "nikon-focus-restore.txt");

            private static Dictionary<string, int> Load()
            {
                var map = new Dictionary<string, int>();
                try
                {
                    if (!File.Exists(FilePath)) return map;
                    foreach (var line in File.ReadAllLines(FilePath))
                    {
                        var i = line.LastIndexOf('=');
                        if (i > 0 && int.TryParse(line.Substring(i + 1), out var v)) map[line.Substring(0, i)] = v;
                    }
                }
                catch (Exception ex) { Log("focus: could not read restore file: " + ex.Message); }
                return map;
            }

            private static void Save(Dictionary<string, int> map)
            {
                try
                {
                    if (map.Count == 0) { if (File.Exists(FilePath)) File.Delete(FilePath); return; }
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    File.WriteAllLines(FilePath, map.Select(kv => kv.Key + "=" + kv.Value));
                }
                catch (Exception ex) { Log("focus: could not write restore file: " + ex.Message); }
            }

            private static string Key(string serial) => string.IsNullOrEmpty(serial) ? "unknown" : serial;
            public static int? Get(string serial) => Load().TryGetValue(Key(serial), out var v) ? v : (int?)null;
            public static void Set(string serial, int v) { var m = Load(); m[Key(serial)] = v; Save(m); }
            public static void Clear(string serial) { var m = Load(); if (m.Remove(Key(serial))) Save(m); }
        }

        // Nikon's body focus-mode setting (PTP 0xD161, "AF mode select"). Read straight from
        // the camera, not from the driver's cached FocusMode property. Values (the driver's
        // own labels): 0 AF-S, 1 AF-C, 2 AF-A, 3 "MF (hard)" = lens switch on M,
        // 4 "MF (soft)" = MF chosen in the body's menu or written over USB.
        private const uint PTP_GetDevicePropValue = 0x1015;
        private const uint NIKON_AFModeSelect = 0xD161;
        private static readonly string[] AfModeLabels = { "AF-S", "AF-C", "AF-A", "MF (lens switch)", "MF (camera setting)" };

        private static object ReadNikonAfMode(ICameraDevice dev)
        {
            if (!IsNikon(dev)) return new { supported = false };
            int? raw = ReadNikonAfSettled(dev, 2000);
            return new { supported = true, raw, label = raw.HasValue ? AfLabel(raw) : null };
        }

        private static object SetProps(JObject args)
        {
            var dev = RequireDevice();
            var applied = new Dictionary<string, string>();
            var rejected = new Dictionary<string, string>();

            void Apply<T>(string key, PropertyValue<T> prop)
            {
                var wanted = args.Value<string>(key);
                if (wanted == null) return;
                if (prop == null || !prop.IsEnabled || prop.Values == null || !prop.Values.Contains(wanted))
                {
                    rejected[key] = wanted ?? "";
                    return;
                }
                prop.SetValue(wanted, true);
                applied[key] = wanted;
            }

            OnPump<object>(() =>
            {
                Apply("iso", dev.IsoNumber);
                Apply("shutter", dev.ShutterSpeed);
                Apply("aperture", dev.FNumber);
                Apply("wb", dev.WhiteBalance);
                return null;
            });
            return new { applied, rejected };
        }

        private static void Release()
        {
            // last chance to put back a Nikon focus setting before RPS gets the camera
            try { var d = GetDevice(); if (d != null && d.IsConnected) EnsureNikonFocus(d); }
            catch (Exception ex) { Log("focus: " + ex.Message); }
            try
            {
                OnPump<object>(() => { _manager.CloseAll(); return null; });
                Log("Camera sessions released");
            }
            catch (Exception ex) { Log("release: " + ex.Message); }
        }

        // ---------------- plumbing ----------------

        private static void OnPhotoCaptured(object sender, PhotoCapturedEventArgs e)
        {
            lock (_captureLock)
            {
                _lastPhoto = e;
                _photoReady?.Set();
            }
        }

        // Webcams and virtual cameras are enumerated too — never treat them as the set camera.
        private static bool IsRealCamera(ICameraDevice d)
        {
            if (d == null) return false;
            var name = d.GetType().Name;
            return !name.Contains("WebCamera") && !name.Contains("Fake") && !name.Contains("NotConnected");
        }

        // Vendor SDK drivers (Canon/Nikon/Sony namespaces) outrank generic MTP/WPD ones.
        private static int Priority(ICameraDevice d)
        {
            var ns = d.GetType().FullName ?? "";
            if (ns.Contains(".Canon.") || ns.Contains(".Nikon.") || ns.Contains(".Sony.")) return 2;
            return 1;
        }

        private static ICameraDevice GetDevice()
        {
            // Prefer the device the CameraConnected event handed us — vendor drivers
            // can report IsConnected=false while still initializing.
            if (_connectedDevice != null) return _connectedDevice;
            var candidates = _manager.ConnectedDevices.Where(d => d.IsConnected && IsRealCamera(d)).ToList();
            var sel = _manager.SelectedCameraDevice;
            if (sel != null && sel.IsConnected && IsRealCamera(sel)) candidates.Add(sel);
            return candidates.OrderByDescending(Priority).FirstOrDefault();
        }

        private static ICameraDevice RequireDevice()
        {
            var dev = GetDevice();
            if (dev == null) throw new Exception("No camera connected");
            return dev;
        }

        // Vendor drivers finish initializing (and populate properties) asynchronously
        // after CameraConnected fires; IsConnected flips true when init completes.
        private static void WaitForInit(ICameraDevice dev, int timeoutMs = 15000)
        {
            for (int waited = 0; !dev.IsConnected && waited < timeoutMs; waited += 250)
                Thread.Sleep(250);
            if (!dev.IsConnected) Log("WaitForInit: timed out; proceeding anyway");
        }

        private static string Val<T>(PropertyValue<T> p) => p == null ? null : p.Value;
        private static List<string> Vals<T>(PropertyValue<T> p) =>
            p?.Values != null ? p.Values.ToList() : new List<string>();

        private static void Reply(long id, bool ok, object data, string error)
        {
            var payload = JsonConvert.SerializeObject(new { id, ok, data, error });
            Console.Out.WriteLine(payload);
            Console.Out.Flush();
        }

        private static void Log(string msg) => Console.Error.WriteLine("[camera-host] " + msg);
    }
}
