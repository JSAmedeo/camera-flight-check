// Camera bridge: gives the renderer one camera API backed by either
//  - CameraHost.exe (digiCamControl stack — real Canon/Nikon over USB), or
//  - a built-in simulator (no hardware; used for dev and demos).
//
// Both expose: detect(), settings(), capture(), set(props), release(), quit(), mode

const { spawn, spawnSync } = require("child_process");
const path = require("path");
const fs = require("fs");

const REQUEST_TIMEOUT_MS = 40000;
// A Nikon capture can legitimately take longer: just after connecting the body answers
// nothing for ~8-10s, the helper waits that out (up to 15s) before switching focus to MF,
// then waits up to 20s for the photo and 5s to put the focus setting back. 1.5.8.
const CAPTURE_TIMEOUT_MS = 60000;

// With no camera request for this long, the helper is stopped and the camera
// freed. The next request starts it again (and re-runs detect) transparently.
// Covers a copy left open mid-check, so RPS isn't locked out by it.
const IDLE_STOP_MS = Number(process.env.CFC_CAMERA_IDLE_MS) || 5 * 60 * 1000; // env override is for testing

// Errors that mean the helper's camera session is dead, not just that one
// command failed. The helper is restarted so the next try gets a fresh session
// instead of hitting the same dead handle forever (gotcha #29, and location
// 0282, 2026-11-30: 11 minutes of "Invalid Handle" until the app was killed).
const DEAD_SESSION = /Invalid Handle|did not respond|helper exited|Camera helper is not running/i;

// ---------------------------------------------------------------- helper-backed
// CameraHost.exe runs only while the camera is actually needed (check steps
// 2-4, Camera Setting Bypass, Settings). Since 1.5.7 it is NOT started at app
// launch: a helper that is running claims the camera whenever it is powered
// on, so a copy sitting on the Welcome screen (e.g. the 6:30am Kaseya launch
// at 0282) locked RPS out of the camera all morning.
class HelperCamera {
  constructor(exePath, logFile) {
    this.mode = "hardware";
    this._exePath = exePath;
    this._nextId = 1;
    this._pending = new Map();
    this._buf = "";
    this._logFile = logFile || null;
    this._proc = null;
    this._starting = null; // promise while a spawn + detect is in progress
    this._stopping = null; // promise while the helper is being shut down
    this._idleTimer = null;
    this._orphansChecked = false;
    this._stopGen = 0; // bumped by every stop(); see _request
  }

  // Start the helper (if it isn't running) and open the camera session.
  // Every spawn runs detect first: settings/capture/set fail on a helper that
  // hasn't connected yet.
  _ensure() {
    // A request that arrives while the helper is being stopped waits for the
    // stop to finish and gets a fresh helper. Before this it was sent to the
    // dying one and hung for the full request timeout (location 1100,
    // 2026-12-08: Camera Setting Bypass closed and reopened within a second,
    // then 40 seconds of waiting and "Camera helper is not running").
    if (this._stopping) return this._stopping.then(() => this._ensure());
    if (this._starting) return this._starting;
    if (this._proc) return Promise.resolve();
    this._starting = (async () => {
      this._spawn();
      this._lastDetect = null;
      // A "not found" here is fine; the caller's own command reports it.
      try { this._lastDetect = await this._send("detect"); } catch {}
    })().finally(() => { this._starting = null; });
    return this._starting;
  }

  _spawn() {
    // A CameraHost orphaned by a crashed/force-closed session keeps the camera's
    // USB session open and blocks every new run — reclaim it before the first
    // spawn. Only once: later spawns follow our own helper's confirmed exit.
    if (!this._orphansChecked) {
      this._orphansChecked = true;
      try {
        const r = spawnSync("taskkill", ["/F", "/IM", "CameraHost.exe"], { windowsHide: true });
        if (r.status === 0) this._log("[camera-bridge] killed orphaned CameraHost.exe from a previous session");
      } catch {}
    }

    this._log(`[camera-bridge] spawning helper: ${this._exePath}`);
    this._buf = "";
    const proc = spawn(this._exePath, [], { cwd: path.dirname(this._exePath), windowsHide: true });
    this._proc = proc;
    proc.stdout.on("data", (chunk) => this._onData(chunk));
    proc.stderr.on("data", (chunk) => this._log(String(chunk).trim()));
    proc.on("error", (e) => this._log("[camera-bridge] helper failed to start: " + e.message));
    proc.on("exit", (code) => {
      this._log("[camera-bridge] helper exited " + code);
      if (this._proc !== proc) return;
      for (const [, p] of this._pending) { clearTimeout(p.timer); p.reject(new Error("Camera helper exited")); }
      this._pending.clear();
      this._proc = null;
      this._clearIdle();
    });
  }

  // Console + persistent log so field problems leave evidence we can read later
  _log(line) {
    console.log(line);
    if (!this._logFile) return;
    try {
      if (fs.existsSync(this._logFile) && fs.statSync(this._logFile).size > 2_000_000) {
        fs.writeFileSync(this._logFile, ""); // simple rotation
      }
      fs.appendFileSync(this._logFile, `${new Date().toISOString()} ${line}\n`);
    } catch {}
  }

  _onData(chunk) {
    this._buf += String(chunk);
    let nl;
    while ((nl = this._buf.indexOf("\n")) >= 0) {
      const line = this._buf.slice(0, nl).trim();
      this._buf = this._buf.slice(nl + 1);
      if (!line) continue;
      let msg;
      try { msg = JSON.parse(line); } catch { continue; }
      const pending = this._pending.get(msg.id);
      if (!pending) continue;
      this._pending.delete(msg.id);
      clearTimeout(pending.timer);
      msg.ok ? pending.resolve(msg.data) : pending.reject(new Error(msg.error || "Camera error"));
    }
  }

  // Raw send to the running helper (no spawn).
  _send(cmd, args) {
    if (!this._proc) return Promise.reject(new Error("Camera helper is not running"));
    const id = this._nextId++;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this._pending.delete(id);
        reject(new Error(`Camera did not respond (${cmd})`));
      }, cmd === "capture" ? CAPTURE_TIMEOUT_MS : REQUEST_TIMEOUT_MS);
      this._pending.set(id, { resolve, reject, timer });
      try { this._proc.stdin.write(JSON.stringify({ id, cmd, args: args || {} }) + "\n"); }
      catch (e) { clearTimeout(timer); this._pending.delete(id); reject(e); }
    });
  }

  // Every camera command: start the helper on demand, send, and on a dead
  // session restart the helper so the operator's next "Try again" works.
  async _request(cmd, args) {
    this._clearIdle();
    let proc = null;
    const stopGen = this._stopGen;
    try {
      const wasRunning = !!this._proc && !this._stopping;
      await this._ensure();
      // A stop() happened while this request waited for the helper: it was
      // meant for the session that just ended (its screen has usually closed),
      // so fail it rather than send it to the fresh helper a newer request
      // started.
      if (this._stopGen !== stopGen) throw new Error("Camera helper exited");
      // _ensure() already ran detect on a fresh helper -- don't run it twice.
      if (cmd === "detect" && !wasRunning && this._lastDetect) return this._lastDetect;
      proc = this._proc;
      const data = await this._send(cmd, args);
      return data;
    } catch (e) {
      if (DEAD_SESSION.test(e && e.message)) {
        this._log(`[camera-bridge] camera session lost (${cmd}: ${e.message}) -- restarting helper on next use`);
        // Only stop the helper this request actually went to, never a newer one
        if (proc && this._proc === proc) this.stop();
      }
      throw e;
    } finally {
      this._armIdle();
    }
  }

  _armIdle() {
    this._clearIdle();
    if (!this._proc) return;
    this._idleTimer = setTimeout(() => {
      if (this._pending.size || this._starting) return this._armIdle();
      this._log("[camera-bridge] camera idle -- stopping helper to free the camera");
      this.stop();
    }, IDLE_STOP_MS);
  }

  _clearIdle() {
    if (this._idleTimer) { clearTimeout(this._idleTimer); this._idleTimer = null; }
  }

  detect() { return this._request("detect"); }
  settings() { return this._request("settings"); }
  set(props) { return this._request("set", props); }
  release() { return this._proc ? this._request("release") : Promise.resolve({}); }

  async capture(saveDir) {
    const savePath = path.join(saveDir, `cfc-capture-${Date.now()}.jpg`);
    const { file } = await this._request("capture", { savePath });
    return { file, dataUrl: fileToDataUrl(file) };
  }

  // Start the helper ahead of need (the operator is on the checklist), so the
  // camera step doesn't wait on process start. Errors are ignored here; the
  // first real command reports them.
  warm() {
    this._clearIdle();
    return this._ensure().catch(() => {}).finally(() => this._armIdle());
  }

  quit() { this.stop(); }

  // Stops the helper and resolves once the process has actually exited.
  // release() alone closes the EDSDK/PTP session but leaves CameraHost.exe
  // running — the vendor SDK ties the USB claim to the *process*, not just
  // the session, so a handoff to another app (RPS) can still find the camera
  // busy even after a successful release.
  stop() {
    this._clearIdle();
    if (this._stopping) return this._stopping;
    const proc = this._proc;
    if (!proc) return Promise.resolve();
    this._stopGen++;
    this._stopping = new Promise((resolve) => {
      let done = false;
      const finish = () => { if (!done) { done = true; resolve(); } };
      proc.once("exit", finish);
      try { proc.stdin.write(JSON.stringify({ id: 0, cmd: "quit" }) + "\n"); } catch {}
      setTimeout(() => { try { proc.kill(); } catch {}; finish(); }, 3000);
    }).finally(() => {
      if (this._proc === proc) {
        // Killed after the 3s grace: the exit event comes later and finds
        // _proc already cleared, so it skips rejecting. Fail anything still
        // waiting on this helper now instead of leaving it to time out at 40s.
        for (const [, p] of this._pending) { clearTimeout(p.timer); p.reject(new Error("Camera helper exited")); }
        this._pending.clear();
        this._proc = null;
      }
      this._stopping = null;
    });
    return this._stopping;
  }

  releaseForHandoff() { return this.stop(); }
}

// ---------------------------------------------------------------- simulator
class SimulatorCamera {
  constructor(assetsDir) {
    this.mode = "simulator";
    this._assets = assetsDir;
    this._corrected = false;
    this._detectCalls = 0;
    this._state = {
      model: "Canon EOS Rebel T7 (simulated)",
      serial: "SIM-000123",
      battery: Number(process.env.CFC_SIM_BATTERY || 93), // override to test battery warnings
      mode: process.env.CFC_SIM_MODE || "M", // e.g. "Auto" for the mode-dial warning
      quality: "Fine JPEG",
      iso: "800",
      shutter: "1/160",
      aperture: "5.6",
      wb: process.env.CFC_SIM_WB || "Shade", // wrong on purpose → warm capture until corrected
      isoValues: ["100", "200", "400", "800", "1600", "3200", "6400"],
      shutterValues: ["1/250", "1/200", "1/160", "1/125", "1/100", "1/80", "1/60", "1/30"],
      apertureValues: ["4.0", "4.5", "5.0", "5.6", "6.3", "7.1", "8.0", "9.0", "10", "11"],
      wbValues: ["Auto", "Daylight", "Shade", "Cloudy", "Tungsten", "Fluorescent", "Flash"],
    };
    // No WB at all -- what a body on the Auto dial reports, or (with the
    // default mode M) the stale-table state a Canon showed at 0882
    if (process.env.CFC_SIM_WB_MISSING) { this._state.wb = null; this._state.wbValues = []; }
  }

  async detect() {
    await sleep(1200);
    this._detectCalls++;
    if (process.env.CFC_SIM_DISCONNECTED) return { connected: false };
    // Connects normally for the first N checks, then reports disconnected --
    // for testing a mid-session drop (Lost Connection), not just "never found".
    if (process.env.CFC_SIM_DISCONNECT_AFTER && this._detectCalls > Number(process.env.CFC_SIM_DISCONNECT_AFTER)) {
      return { connected: false };
    }
    return { connected: true, model: this._state.model, serial: this._state.serial };
  }

  async settings() {
    await sleep(400);
    return { ...this._state, exposureComp: "0" };
  }

  async capture() {
    await sleep(1500);
    const file = path.join(
      this._assets,
      this._corrected ? "sim-capture-neutral.png" : "sim-capture-warm.png"
    );
    return { file, dataUrl: fileToDataUrl(file) };
  }

  async set(props) {
    await sleep(700);
    const applied = {}, rejected = {};
    for (const key of ["iso", "shutter", "aperture", "wb"]) {
      if (props[key] == null) continue;
      const allowed = this._state[key + "Values"];
      if (allowed && allowed.includes(String(props[key]))) {
        this._state[key] = String(props[key]);
        applied[key] = String(props[key]);
      } else {
        rejected[key] = String(props[key]);
      }
    }
    // any accepted correction "fixes" the simulated scene
    if (Object.keys(applied).length) this._corrected = true;
    return { applied, rejected };
  }

  async release() { return {}; }
  async releaseForHandoff() { return {}; }
  async warm() {}
  async stop() {}
  quit() {}
}

// ---------------------------------------------------------------- factory
function fileToDataUrl(file) {
  const ext = path.extname(file).toLowerCase();
  const mime = ext === ".png" ? "image/png" : "image/jpeg";
  return `data:${mime};base64,${fs.readFileSync(file).toString("base64")}`;
}

function sleep(ms) { return new Promise((r) => setTimeout(r, ms)); }

function createCamera({ forceSimulator, appDir, resourcesDir, isPackaged, logFile }) {
  const assetsDir = path.join(appDir, "assets");
  if (!forceSimulator) {
    const helperExe = isPackaged
      ? path.join(resourcesDir, "camera-host", "CameraHost.exe")
      : path.join(appDir, "camera-host", "bin", "Release", "CameraHost.exe");
    if (fs.existsSync(helperExe)) {
      console.log("[camera-bridge] using hardware helper:", helperExe);
      return new HelperCamera(helperExe, logFile);
    }
    console.log("[camera-bridge] helper not found, falling back to simulator");
  }
  console.log("[camera-bridge] simulator mode");
  return new SimulatorCamera(assetsDir);
}

module.exports = { createCamera };
