const { contextBridge, ipcRenderer, webUtils } = require('electron');

// Record the first decoded/ready frame once per media source, without polling.
const readyMediaSources = new WeakMap();
document.addEventListener('canplay', ({ target }) => {
    if (!(target instanceof HTMLMediaElement) || target.readyState < 3 || readyMediaSources.get(target) === target.currentSrc) return;
    readyMediaSources.set(target, target.currentSrc);
    ipcRenderer.send('renderer-log', { level: 'INFO', message: 'Media can play', timestamp: new Date().toISOString(),
        data: { source: target.currentSrc, readyState: target.readyState, width: target.videoWidth || 0, height: target.videoHeight || 0 } });
}, true);

contextBridge.exposeInMainWorld('electronAPI', {
    getPathForFile: (file) => webUtils.getPathForFile(file),
    fetchStreamInfo: (url) => ipcRenderer.invoke('fetch-stream-info', url),
    recoverRemotePlayback: (request) => ipcRenderer.invoke('recover-remote-playback', request),
    processClip: (opts) => ipcRenderer.invoke('process-clip', opts),
    checkDeps: () => ipcRenderer.invoke('check-deps'),
    checkPendingUrl: () => ipcRenderer.invoke('check-pending-url'),
    showSaveDialog: (opts) => ipcRenderer.invoke('show-save-dialog', opts),
    showOpenDialog: (opts) => ipcRenderer.invoke('show-open-dialog', opts),
    openPath: (path) => ipcRenderer.invoke('open-path', path),
    showItemInFolder: (path) => ipcRenderer.invoke('show-item-in-folder', path),
    getYtDlpVersion: () => ipcRenderer.invoke('get-yt-dlp-version'),
    previewFrame: (request) => ipcRenderer.invoke('preview-frame', request),
    writeLog: (entry) => ipcRenderer.send('renderer-log', entry),
    reloadApp: (state) => ipcRenderer.invoke('reload-app', state),
    checkReloadState: () => ipcRenderer.invoke('check-reload-state'),
    onReloadSnapshotRequested: (callback) => {
        const listener = (_event, token) => ipcRenderer.send('reload-state-response', token, callback());
        ipcRenderer.on('reload-snapshot-requested', listener);
        return () => ipcRenderer.removeListener('reload-snapshot-requested', listener);
    },
    onReloadAppRequested: (callback) => {
        const listener = () => callback();
        ipcRenderer.on('reload-app-requested', listener);
        return () => ipcRenderer.removeListener('reload-app-requested', listener);
    },

    // Event listeners
    onProtocolUrl: (callback) => {
        const listener = (event, url) => callback(url);
        ipcRenderer.on('protocol-url', listener);
        return () => ipcRenderer.removeListener('protocol-url', listener);
    },
    onControlRequest: (callback) => {
        const listener = (_event, token, request) => Promise.resolve().then(() => callback(request)).then(
            result => ipcRenderer.send('control-response', token, { ok: true, result }),
            error => ipcRenderer.send('control-response', token, { ok: false, error: String(error?.message || error) }));
        ipcRenderer.on('control-request', listener);
        return () => ipcRenderer.removeListener('control-request', listener);
    },
    onYtDlpVersionUpdated: (callback) => {
        const listener = (event, version) => callback(version);
        ipcRenderer.on('ytdlp-version-updated', listener);
        return () => ipcRenderer.removeListener('ytdlp-version-updated', listener);
    }
});
