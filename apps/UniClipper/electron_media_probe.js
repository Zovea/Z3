// Hidden Chromium acceptance runner for the production clipmedia:// handler.
// Usage: electron electron_media_probe.js <project-root> <media-file> [video|audio]
const os = require('os');
const path = require('path');
const { app, BrowserWindow, protocol } = require('electron');

const args = process.argv.filter((arg) => arg !== '--disable-gpu');
const projectRoot = args[2];
const mediaPath = args[3];
const elementTag = args[4] || 'video';

if (!projectRoot || !mediaPath || !['video', 'audio'].includes(elementTag)) {
    process.stderr.write(`Invalid media probe arguments: ${JSON.stringify(process.argv)}\n`);
    process.exit(2);
}

const {
    CLIP_MEDIA_SCHEME,
    toClipMediaUrl,
    handleLocalMediaRequest
} = require(path.join(projectRoot, 'local_media.js'));

protocol.registerSchemesAsPrivileged([{
    scheme: CLIP_MEDIA_SCHEME,
    privileges: {
        standard: true,
        secure: true,
        supportFetchAPI: true,
        stream: true,
        bypassCSP: true,
        corsEnabled: true
    }
}]);

app.disableHardwareAcceleration();
app.setPath('userData', path.join(os.tmpdir(), `uniclipper-media-probe-${process.pid}`));

const normalizedMediaPath = path.normalize(path.resolve(mediaPath));
const allowedMediaPaths = new Set([normalizedMediaPath]);
const mediaUrl = toClipMediaUrl(normalizedMediaPath);
let finished = false;

function finish(result, code = 0) {
    if (finished) return;
    finished = true;
    process.stdout.write(`${JSON.stringify(result)}\n`);
    app.exit(code);
}

app.whenReady().then(async () => {
    protocol.handle(CLIP_MEDIA_SCHEME, (request) => {
        return handleLocalMediaRequest(request, undefined, allowedMediaPaths);
    });

    const window = new BrowserWindow({
        show: false,
        webPreferences: {
            contextIsolation: true,
            nodeIntegration: false,
            webSecurity: true
        }
    });

    window.webContents.on('render-process-gone', (_event, details) => {
        finish({ ok: false, stage: 'render-process-gone', details, mediaUrl, elementTag }, 1);
    });

    await window.loadURL('data:text/html;charset=utf-8,' + encodeURIComponent('<!doctype html><meta charset="utf-8"><body></body>'));
    const result = await Promise.race([
        window.webContents.executeJavaScript(`new Promise((resolve) => {
            const media = document.createElement(${JSON.stringify(elementTag)});
            media.preload = 'metadata';
            media.addEventListener('loadedmetadata', () => resolve({
                ok: true,
                event: 'loadedmetadata',
                duration: media.duration,
                readyState: media.readyState,
                networkState: media.networkState,
                currentSrc: media.currentSrc,
                videoWidth: media.videoWidth || 0,
                videoHeight: media.videoHeight || 0
            }), { once: true });
            media.addEventListener('error', () => resolve({
                ok: false,
                event: 'error',
                errorCode: media.error && media.error.code,
                errorMessage: media.error && media.error.message,
                readyState: media.readyState,
                networkState: media.networkState,
                currentSrc: media.currentSrc
            }), { once: true });
            document.body.appendChild(media);
            media.src = ${JSON.stringify(mediaUrl)};
            media.load();
        })`, true),
        new Promise((resolve) => setTimeout(() => resolve({
            ok: false,
            event: 'timeout',
            mediaUrl,
            elementTag
        }), 15000))
    ]);

    finish({ ...result, mediaUrl, elementTag }, result.ok ? 0 : 1);
}).catch((error) => {
    finish({
        ok: false,
        stage: 'main',
        error: String(error?.stack || error),
        mediaUrl,
        elementTag
    }, 1);
});

setTimeout(() => finish({ ok: false, event: 'process-timeout', mediaUrl, elementTag }, 1), 20000);
