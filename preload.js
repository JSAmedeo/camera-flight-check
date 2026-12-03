// Exposes window controls to the UI (contextIsolation is on).
const { contextBridge, ipcRenderer } = require("electron");

// Read once, synchronously, at preload time -- exposed as a plain value
// (not a function) since it can't change during the session. The renderer
// uses this to decide whether the global keyboard-shortcut bypass (CFC-03)
// should exist at all.
const isPackaged = ipcRenderer.sendSync("app:isPackagedSync");
// Same pattern -- package.json's version, shown in the Settings header so a
// field tech can confirm a station's build without opening file properties.
const appVersion = ipcRenderer.sendSync("app:versionSync");

contextBridge.exposeInMainWorld("cfc", {
  isPackaged,
  appVersion,
  minimize: () => ipcRenderer.send("win:minimize"),
  close: () => ipcRenderer.send("win:close"),
  launchRps: () => ipcRenderer.invoke("app:launchRps"),
  runs: {
    save: (event) => ipcRenderer.invoke("runs:save", event),
  },
  settings: {
    load: () => ipcRenderer.invoke("settings:load"),
    save: (partial) => ipcRenderer.invoke("settings:save", partial),
    hostname: () => ipcRenderer.invoke("settings:hostname"),
    pickFolder: () => ipcRenderer.invoke("settings:pickFolder"),
    pickImage: () => ipcRenderer.invoke("settings:pickImage"),
    pickDocFile: () => ipcRenderer.invoke("settings:pickDocFile"),
    lookupLocation: (number) => ipcRenderer.invoke("location:lookup", number),
    // Main pushes a fresh settings payload after a successful location
    // directory refresh. Returns an unsubscribe rather than exposing
    // ipcRenderer itself, so the renderer can't reach arbitrary channels.
    onChanged: (cb) => {
      const handler = (_e, next) => cb(next);
      ipcRenderer.on("settings:changed", handler);
      return () => ipcRenderer.removeListener("settings:changed", handler);
    },
  },
  help: {
    openDoc: (doc) => ipcRenderer.invoke("help:openDoc", doc),
  },
  calibration: {
    save: (payload) => ipcRenderer.invoke("calibration:save", payload),
  },
  camera: {
    mode: () => ipcRenderer.invoke("camera:mode"),
    detect: () => ipcRenderer.invoke("camera:detect"),
    settings: () => ipcRenderer.invoke("camera:settings"),
    capture: () => ipcRenderer.invoke("camera:capture"),
    set: (props) => ipcRenderer.invoke("camera:set", props),
    release: () => ipcRenderer.invoke("camera:release"),
    releaseForHandoff: () => ipcRenderer.invoke("camera:releaseForHandoff"),
    warm: () => ipcRenderer.invoke("camera:warm"),
    stop: () => ipcRenderer.invoke("camera:stop"),
  },
});
