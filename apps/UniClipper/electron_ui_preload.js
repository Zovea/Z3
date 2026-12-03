// Test-only bridge. The production App/HLS/player/trimmer code runs unchanged.
const { contextBridge, ipcRenderer } = require('electron');
const call = channel => (...args) => ipcRenderer.invoke(channel, ...args);
contextBridge.exposeInMainWorld('electronAPI', {
    fetchStreamInfo: call('fixture-analyze'), recoverRemotePlayback: call('fixture-recover'),
    processClip: call('fixture-clip'), checkDeps: async () => ({ yt_dlp: true, ffmpeg: true, ffprobe: true }),
    checkPendingUrl: async () => null, getYtDlpVersion: async () => 'fixture',
    showSaveDialog: call('fixture-save'), showOpenDialog: async () => null,
    showItemInFolder: async () => {}, writeLog: () => {},
    reloadApp: call('fixture-reload'),
    onReloadAppRequested: callback => { const listener = () => callback(); ipcRenderer.on('reload-app-requested', listener); return () => ipcRenderer.removeListener('reload-app-requested', listener); },
    onProtocolUrl: callback => { const listener = (_, input) => callback(input); ipcRenderer.on('protocol-url', listener); return () => ipcRenderer.removeListener('protocol-url', listener); },
    onYtDlpVersionUpdated: () => () => {}
});
contextBridge.exposeInMainWorld('fixture', { control: call('fixture-control') });
