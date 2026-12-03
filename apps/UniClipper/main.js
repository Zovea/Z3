// UniClipper main process: windows, tray, protocol launch, clip jobs and the local control port.
const { app, BrowserWindow, ipcMain, dialog, session, shell, Menu, protocol, Tray } = require('electron');
const { spawn } = require('child_process');
const path = require('path');
const fs = require('fs');
const { runProcess, stopRunningProcesses } = require('./process_runner');

app.setName('UniClipper');
if (process.platform === 'win32') {
    app.setAppUserModelId('com.uniclipper.app');
}
app.setPath('userData', path.join(app.getPath('appData'), 'electronclipper'));

const crypto = require('crypto');
const JobStore = require('./jobs');
const config = require('./uniclipper.config.json');
const { createAppLogger } = require('./app_log');
const {
    isAllowedForwardedUrl,
    normalizeLaunchMetadata,
    decodeProtocolPayload,
    parseLaunchInput,
    isMediaLocalPath
} = require('./launch_input');
const {
    getRemoteSelectors,
    getRemoteVideoCodecArgs,
    getRemoteVideoFallbackCodecArgs,
    selectPreviewStream
} = require('./media_policy');
const {
    CLIP_MEDIA_SCHEME,
    MEDIA_EXTENSIONS,
    toClipMediaUrl,
    fromClipMediaUrl,
    normalizeLocalPath,
    isLocalSource,
    isAllowedShellPath: isAllowedShellPathHelper,
    handleLocalMediaRequest,
    assertMediaOutput,
    getMediaKind,
    executeLocalClipTask,
    previewFrame
} = require('./local_media');
const { startControlServer } = require('./control_server');

let mainWindow;
let tray;
const windowContexts = new Map();
let windowsReady = false;
const startupLaunches = [];
function launchSourceKey(payload) {
    const launch = normalizeLaunchMetadata(payload);
    if (!launch) return null;
    return isLocalSource(launch.url) ? path.normalize(normalizeLocalPath(launch.url)).toLowerCase() : launch.url;
}
function contextFor(sender) { return windowContexts.get(sender); }
let jobStore;
const appLogger = createAppLogger(path.join(app.getPath('userData'), 'uniclipper-debug.log'));
const loggedMediaSources = new Set();

function writeAppLog(level, event, data) {
    return appLogger.write(level, event, data);
}

writeAppLog('INFO', 'main-process-start', {
    argv: process.argv,
    electron: process.versions.electron,
    chrome: process.versions.chrome,
    node: process.versions.node,
    appPath: __dirname
});

process.on('uncaughtExceptionMonitor', (error, origin) => {
    writeAppLog('ERROR', 'main-process-uncaught-exception', { origin, error });
});
process.on('unhandledRejection', (reason) => {
    writeAppLog('ERROR', 'main-process-unhandled-rejection', { reason });
});

/** Paths the main process has handed out (dialogs, clip outputs, analyzed locals). */
const allowedShellPaths = new Set();

protocol.registerSchemesAsPrivileged([
    {
        scheme: CLIP_MEDIA_SCHEME,
        privileges: {
            standard: true,
            secure: true,
            supportFetchAPI: true,
            stream: true,
            bypassCSP: true,
            corsEnabled: true
        }
    }
]);

const gotSingleInstanceLock = app.requestSingleInstanceLock();
if (!gotSingleInstanceLock) {
    app.quit();
}

function getBinPath(exe) {
    const appPath = app.getAppPath();
    const locations = [
        path.join(appPath, 'bin', exe),
        process.resourcesPath ? path.join(process.resourcesPath, 'bin', exe) : null,
        path.join(__dirname, 'bin', exe),
        path.join(__dirname, '..', 'bin', exe),
        path.join(process.cwd(), 'bin', exe),
    ].filter(Boolean);
    for (const loc of locations) {
        if (fs.existsSync(loc)) return loc;
    }
    return locations[0];
}

const YT_DLP = getBinPath('yt-dlp.exe');
const FFMPEG = getBinPath('ffmpeg.exe');
const FFPROBE = getBinPath('ffprobe.exe');
process.env.PATH = path.dirname(YT_DLP) + path.delimiter + (process.env.PATH || '');

function isYtDlpAccessGate(stderr) {
    return /Sign in to confirm|not a bot|anti-bot challenge|HTTP(?: Error| error)? 429|Too Many Requests/i.test(stderr);
}

function isYtDlpUpdateWorthy(stderr) {
    if (isYtDlpAccessGate(stderr)) return false;
    return stderr.includes('No supported JavaScript runtime') ||
        stderr.includes('HTTP Error 403') ||
        stderr.includes('HTTP error 403') ||
        stderr.includes('403 Forbidden') ||
        stderr.includes('This video is not available') ||
        stderr.includes('Sign in to confirm') ||
        stderr.includes('Unable to extract') ||
        stderr.includes('Requested format is not available') ||
        stderr.includes('Bad guest token');
}

function rememberAllowedPath(inputPath) {
    if (!inputPath || typeof inputPath !== 'string') return;
    try {
        allowedShellPaths.add(path.normalize(path.resolve(inputPath)));
    } catch (_) {
    }
}




function isAllowedShellPath(inputPath) {
    return isAllowedShellPathHelper(inputPath, allowedShellPaths);
}

function registerClipMediaProtocol() {
    protocol.handle(CLIP_MEDIA_SCHEME, async (request) => {
        const requestedRange = request.headers.get('range') || null;
        try {
            const response = await handleLocalMediaRequest(request, undefined, allowedShellPaths);
            const receipt = {
                url: request.url,
                method: request.method,
                requestedRange,
                status: response.status,
                contentType: response.headers.get('content-type'),
                contentLength: response.headers.get('content-length'),
                contentRange: response.headers.get('content-range')
            };
            if (response.status >= 400) {
                writeAppLog('ERROR', 'local-media-request-rejected', receipt);
            } else if (!loggedMediaSources.has(request.url)) {
                loggedMediaSources.add(request.url);
                writeAppLog('INFO', 'local-media-stream-opened', receipt);
            }
            return response;
        } catch (error) {
            writeAppLog('ERROR', 'local-media-handler-crash', {
                url: request.url,
                method: request.method,
                requestedRange,
                error
            });
            throw error;
        }
    });
}



function isTwitterUrl(url) {
    return /^https?:\/\/(?:www\.)?(?:twitter|x)\.com\//i.test(url);
}

function toVxTwitterApiUrl(url) {
    return url.replace(/^https?:\/\/(?:www\.)?(?:twitter|x)\.com\//i, 'https://api.vxtwitter.com/');
}

async function fetchVxTwitterMedia(url) {
    const response = await fetch(toVxTwitterApiUrl(url));
    if (!response.ok) {
        throw new Error(`vxtwitter API failed with HTTP ${response.status}`);
    }

    const json = await response.json();
    const media = Array.isArray(json.media_extended)
        ? json.media_extended.find(item => item?.type === 'video' && item?.url)
        : null;

    if (!json.hasMedia || !media) {
        throw new Error('vxtwitter API found no video media');
    }

    return {
        title: json.text || `${json.user_screen_name || 'twitter'}_${json.tweetID || Date.now()}`,
        streamUrl: media.url,
        duration: Number(media.duration_millis || 0) / 1000,
        filename: `${json.user_screen_name || 'twitter'}_${json.tweetID || Date.now()}.mp4`
    };
}

async function downloadUrlToFile(url, outputPath) {
    const response = await fetch(url);
    if (!response.ok) {
        throw new Error(`download failed with HTTP ${response.status}`);
    }

    const bytes = Buffer.from(await response.arrayBuffer());
    await fs.promises.writeFile(outputPath, bytes);
    return outputPath;
}

const { createYtDlpRunner } = require('./yt_dlp_runner');
const ytDlpRunner = createYtDlpRunner((exe, args) => runProcess(exe, args, {
    timeoutMs: args.includes('-J') ? 45000 : args[0] === '--version' ? 15000 : args[0] === '-U' ? 90000 : 0
}), YT_DLP);
let ytDlpVersionPromise = null;
function getYtDlpVersion() {
    if (!ytDlpVersionPromise) {
        const pending = ytDlpRunner.run(['--version']).then(result => {
            if (result.code !== 0) throw new Error(result.stderr || 'Failed to get yt-dlp version');
            return result.stdout.trim();
        });
        ytDlpVersionPromise = pending;
        pending.catch(() => { if (ytDlpVersionPromise === pending) ytDlpVersionPromise = null; });
    }
    return ytDlpVersionPromise;
}
async function updateYtDlpBinary() {
    ytDlpVersionPromise = null;
    try {
        const result = await ytDlpRunner.update();
        ytDlpVersionPromise = Promise.resolve(result.newVersion);
        return result;
    } catch (error) {
        ytDlpVersionPromise = null;
        throw error;
    }
}

async function getToolVersions() {
    const versions = { yt_dlp: 'unknown', ffmpeg: 'unknown', ffprobe: 'unknown' };
    try {
        versions.yt_dlp = await getYtDlpVersion();
    } catch (_) {}
    try {
        const ffRes = await runProcess(FFMPEG, ['-version']);
        if (ffRes.code === 0) {
            versions.ffmpeg = ffRes.stdout.split('\n')[0].trim();
        }
    } catch (_) {}
    try {
        const fpRes = await runProcess(FFPROBE, ['-version']);
        if (fpRes.code === 0) {
            versions.ffprobe = fpRes.stdout.split('\n')[0].trim();
        }
    } catch (_) {}
    return versions;
}

async function runYtDlpWithUpdateRetry(args) {
    let result = await ytDlpRunner.run(args);
    if (result.code === 0) return result;

    writeAppLog('ERROR', 'yt-dlp-command-failed', {
        code: result.code,
        stderr: result.stderr,
        args
    });

    if (!isYtDlpUpdateWorthy(result.stderr)) {
        return result;
    }

    console.log('yt-dlp failed with an update-worthy error; running -U before one retry.');
    writeAppLog('WARN', 'yt-dlp-fallback-update-started', { originalCode: result.code });
    const updateSucceeded = await updateYtDlpBinary()
        .then(() => true)
        .catch((err) => {
            console.error('yt-dlp update failed; returning the original failure without retry:', err);
            writeAppLog('ERROR', 'yt-dlp-fallback-update-failed', { error: err });
            return false;
        });

    if (!updateSucceeded) return result;

    const retry = await ytDlpRunner.run(args);
    writeAppLog(retry.code === 0 ? 'INFO' : 'ERROR', 'yt-dlp-command-retried', {
        code: retry.code,
        stderr: retry.code === 0 ? '' : retry.stderr
    });
    return retry;
}

function baseYtDlpArgs() {
    return [
        '--js-runtimes', 'deno',
        '--js-runtimes', 'node',
        '--no-playlist',
        '-N', '4',
        '--throttled-rate', '100K',
        '--buffer-size', '16K',
        '--retries', '5',
        '--fragment-retries', '5'
    ];
}

function parseTime(t) {
    if (typeof t === 'number') return t;
    const parts = String(t).split(':').map(parseFloat);
    if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2];
    if (parts.length === 2) return parts[0] * 60 + parts[1];
    return parts[0];
}

function formatSectionTime(seconds) {
    const clamped = Math.max(0, seconds);
    const hours = Math.floor(clamped / 3600);
    const minutes = Math.floor((clamped % 3600) / 60);
    const secs = clamped % 60;
    return `${String(hours).padStart(2, '0')}:${String(minutes).padStart(2, '0')}:${secs.toFixed(3).padStart(6, '0')}`;
}

function createWindow(payload = null, reloadState = null) {
    const initialSource = payload || reloadState?.url;
    const initialAnalysis = normalizeLaunchMetadata(initialSource) ? {
        sourceKey: launchSourceKey(initialSource), promise: fetchStreamInfo(initialSource)
    } : null;
    initialAnalysis?.promise.catch(() => {});
    const useViteDevServer = process.env.ELECTRONCLIPPER_USE_VITE === '1' && !app.isPackaged;
    const builtIndex = path.join(__dirname, 'dist', 'index.html');

    const window = new BrowserWindow({
        width: 800,
        height: 600,
        title: 'UniClipper Electron',
        icon: path.join(__dirname, 'public', 'uniclipper.ico'),
        autoHideMenuBar: true,
        show: false,
        webPreferences: {
            preload: path.join(__dirname, 'preload.js'),
            contextIsolation: true,
            nodeIntegration: false,
            devTools: useViteDevServer
        }
    });

    mainWindow = window;
    const contents = window.webContents;
    const context = { window, sourceKey: launchSourceKey(payload || reloadState?.url), pendingPayload: payload, reloadState, rendererReady: false, initialAnalysis };
    windowContexts.set(contents, context);
    window.on('closed', () => {
        windowContexts.delete(contents);
        if (mainWindow === window) mainWindow = Array.from(windowContexts.values()).at(-1)?.window;
    });

    window.once('ready-to-show', () => {
        if (!window.isDestroyed()) {
            if (mainWindow === window) window.show();
            else window.showInactive();
        }
    });

    window.webContents.on('before-input-event', (event, input) => {
        if (input.type === 'keyDown' && input.control && !input.alt && !input.meta && !input.isAutoRepeat && input.key.toLowerCase() === 'r') {
            event.preventDefault();
            window.webContents.send('reload-app-requested');
        }
    });

    window.webContents.on('did-fail-load', (_event, errorCode, errorDescription, validatedURL, isMainFrame) => {
        writeAppLog('ERROR', 'renderer-load-failed', { errorCode, errorDescription, validatedURL, isMainFrame });
    });
    window.webContents.on('preload-error', (_event, preloadPath, error) => {
        writeAppLog('ERROR', 'preload-failed', { preloadPath, error });
    });
    window.webContents.on('render-process-gone', (_event, details) => {
        writeAppLog('ERROR', 'renderer-process-gone', details);
    });
    window.webContents.on('unresponsive', () => {
        writeAppLog('ERROR', 'renderer-unresponsive', { url: window.webContents.getURL() });
    });

    if (useViteDevServer) {
        window.loadURL('http://localhost:5173');
        window.webContents.openDevTools({ mode: 'detach' });
    } else if (fs.existsSync(builtIndex)) {
        window.loadFile(builtIndex);
    } else {
        dialog.showErrorBox(
            'ElectronClipper — UI missing',
            'Built UI not found at dist/index.html.\n\n' +
            'Run `npm run build`, then launch with `npm run start:app`.\n' +
            'For development only: set ELECTRONCLIPPER_USE_VITE=1 (via `npm run start`).'
        );
        app.quit();
        return;
    }
    return window;
}

/**
 * Launch payload held until the renderer consumes it.
 * IPC 'protocol-url' can fire before React mounts; check-pending-url is the
 * reliable one-shot handoff on cold start.
 */
function resolveLaunchPayload(rawInputOrArgv) {
    if (!rawInputOrArgv) return null;
    if (typeof rawInputOrArgv === 'object' && !Array.isArray(rawInputOrArgv)) return normalizeLaunchMetadata(rawInputOrArgv);
    if (Array.isArray(rawInputOrArgv)) {
        return parseLaunchInput(rawInputOrArgv, {
            isPackaged: app.isPackaged,
            projectRoot: app.isPackaged ? null : (app.getAppPath ? app.getAppPath() : __dirname),
            defaultApp: !!process.defaultApp
        });
    }
    if (typeof rawInputOrArgv === 'string') {
        if (rawInputOrArgv.toLowerCase().startsWith('uniclipper://')) {
            return decodeProtocolPayload(rawInputOrArgv);
        }
        const trimmed = rawInputOrArgv.trim();
        if (/^https?:\/\//i.test(trimmed) && isAllowedForwardedUrl(trimmed)) return trimmed;
        if (isAllowedForwardedUrl(trimmed) && MEDIA_EXTENSIONS.has(path.extname(trimmed).toLowerCase())) {
            return trimmed;
        }
    }
    return null;
}

function sendProtocolUrl(rawInputOrArgv) {
    const launch = normalizeLaunchMetadata(resolveLaunchPayload(rawInputOrArgv));
    if (!launch) return;
    if (!windowsReady) { startupLaunches.push(launch); return; }
    const sourceKey = launchSourceKey(launch);
    const contexts = Array.from(windowContexts.values()).filter(context => !context.window.isDestroyed());
    let context = contexts.find(context => context.sourceKey === sourceKey) || contexts.find(context => !context.sourceKey);
    const reused = !!context;
    if (!context) context = contextFor(createWindow(launch).webContents);
    else {
        context.sourceKey = sourceKey;
        if (context.rendererReady) context.window.webContents.send('protocol-url', launch);
        else context.pendingPayload = { ...launch, timeSeconds: launch.timeSeconds ?? context.pendingPayload?.timeSeconds ?? null };
    }
    mainWindow = context.window;
    if (context.window.isMinimized()) context.window.restore();
    context.window.show();
    context.window.focus();
    writeAppLog('INFO', 'launch-window-routed', { reused, source: launch.url, timeSeconds: launch.timeSeconds });
    return context.window;
}

function takePendingLaunchPayload(sender) {
    const context = contextFor(sender);
    if (!context) return null;
    context.rendererReady = true;
    const payload = context.pendingPayload;
    context.pendingPayload = null;
    return payload;
}

const SETTINGS_PATH = path.join(app.getPath('userData'), 'settings.json');
function readSettings() {
    try { return JSON.parse(fs.readFileSync(SETTINGS_PATH, 'utf8')) || {}; } catch { return {}; }
}
async function askClipFolder() {
    const settings = readSettings();
    if (settings.clipFolder) return;
    const beside = path.join(process.env.PORTABLE_EXECUTABLE_DIR || path.dirname(app.getPath('exe')), 'Clips');
    const choices = [app.getPath('downloads'), beside];
    const { response } = await dialog.showMessageBox({ type: 'question', title: 'UniClipper', message: 'Where should UniClipper save clips?', detail: 'You can change this later in ' + SETTINGS_PATH, buttons: ['Downloads folder', 'Clips folder next to UniClipper', 'Choose a folder...'], defaultId: 0, cancelId: 0 });
    let folder = choices[response];
    if (response === 2) {
        const picked = await dialog.showOpenDialog({ properties: ['openDirectory', 'createDirectory'] });
        folder = picked.canceled ? choices[0] : picked.filePaths[0];
    }
    fs.mkdirSync(path.dirname(SETTINGS_PATH), { recursive: true });
    fs.writeFileSync(SETTINGS_PATH, JSON.stringify({ ...settings, clipFolder: folder }, null, 2));
}

app.whenReady().then(() => {
    windowsReady = true;
    Menu.setApplicationMenu(null);
    tray = new Tray(path.join(__dirname, 'public', 'uniclipper.ico'));
    tray.setToolTip('UniClipper — middle-click to exit');
    tray.on('middle-click', () => app.quit());
    registerClipMediaProtocol();
    writeAppLog('INFO', 'clipmedia-protocol-registered', {
        scheme: CLIP_MEDIA_SCHEME,
        contract: 'clipmedia://local/<encoded-absolute-path>',
        webSecurity: true
    });

    session.defaultSession.webRequest.onBeforeSendHeaders(
        { urls: ['*://video.twimg.com/*', '*://pbs.twimg.com/*'] },
        (details, callback) => {
            details.requestHeaders['Referer'] = 'https://twitter.com/';
            callback({ requestHeaders: details.requestHeaders });
        }
    );

    const restorePath = path.join(app.getPath('userData'), 'reload-windows.json');
    let restored = [];
    if (fs.existsSync(restorePath)) {
        try {
            restored = JSON.parse(fs.readFileSync(restorePath, 'utf8'));
            fs.unlinkSync(restorePath);
            if (!Array.isArray(restored)) restored = [];
        } catch (error) { writeAppLog('ERROR', 'reload-windows-restore-failed', { error }); }
    }
    for (const state of restored) if (state && (state.url === '' || normalizeLaunchMetadata(state.url))) createWindow(null, state);
    const launch = resolveLaunchPayload(process.argv);
    if (launch) sendProtocolUrl(launch);
    else if (!windowContexts.size) createWindow();
    for (const pending of startupLaunches.splice(0)) sendProtocolUrl(pending);
    if (config.controlPort) startControlServer(config.controlPort, handleControl, writeAppLog);


    app.on('activate', () => {
        if (BrowserWindow.getAllWindows().length === 0) createWindow();
    });
});

app.on('window-all-closed', () => {
    if (process.platform !== 'darwin') app.quit();
});

if (process.env.ELECTRONCLIPPER_REGISTER_PROTOCOL === '1') {
    app.setAsDefaultProtocolClient(config.protocol || 'uniclipper');
}

app.on('open-url', (event, url) => {
    event.preventDefault();
    sendProtocolUrl(url);
});

app.on('second-instance', (event, argv) => {
    sendProtocolUrl(argv);
});// IPC HandlersIPC Handlers

ipcMain.on('renderer-log', (event, entry) => {
    const level = ['DEBUG', 'INFO', 'WARN', 'ERROR'].includes(entry?.level) ? entry.level : 'INFO';
    writeAppLog(level, `renderer:${entry?.message || 'unspecified'}`, {
        rendererTimestamp: entry?.timestamp,
        detail: entry?.data
    });
});

let reloadInProgress = false;
let activeClipRequests = 0;
const reloadSnapshots = new Map();
ipcMain.on('reload-state-response', (event, token, state) => {
    const pending = reloadSnapshots.get(token);
    if (pending?.sender === event.sender) pending.resolve(state);
});
function requestReloadSnapshot(context) {
    return new Promise((resolve, reject) => {
        const token = crypto.randomUUID();
        const timer = setTimeout(() => { reloadSnapshots.delete(token); reject(new Error('A window did not respond; reload cancelled')); }, 5000);
        reloadSnapshots.set(token, { sender: context.window.webContents, resolve: state => { clearTimeout(timer); reloadSnapshots.delete(token); resolve(state); } });
        context.window.webContents.send('reload-snapshot-requested', token);
    });
}
const controlRequests = new Map();
ipcMain.on('control-response', (event, token, reply) => {
    const pending = controlRequests.get(token);
    if (pending?.sender === event.sender) pending.resolve(reply);
});
function requestControl(context, request, timeoutMs) {
    return new Promise((resolve, reject) => {
        const token = crypto.randomUUID();
        const timer = setTimeout(() => { controlRequests.delete(token); reject(Object.assign(new Error('The window did not answer'), { status: 504 })); }, timeoutMs);
        controlRequests.set(token, { sender: context.window.webContents, resolve: reply => {
            clearTimeout(timer);
            controlRequests.delete(token);
            if (reply?.ok) resolve(reply.result);
            else reject(Object.assign(new Error(reply?.error || 'The window refused the request'), { status: 409 }));
        } });
        context.window.webContents.send('control-request', token, request);
    });
}
async function handleControl(route, input) {
    const fail = (status, message) => { throw Object.assign(new Error(message), { status }); };
    if (route === 'POST /open') {
        const source = typeof input.source === 'string' ? input.source.trim() : '';
        if (!source || !sendProtocolUrl(source)) fail(400, 'source must be an http(s) URL or an absolute path to a media file');
        return { opened: source };
    }
    const context = mainWindow && !mainWindow.isDestroyed() ? contextFor(mainWindow.webContents) : null;
    if (!context?.rendererReady) fail(409, 'No UniClipper window is ready');
    if (route === 'GET /state') return { state: await requestControl(context, { action: 'state' }, 5000) };
    if (route === 'POST /range') {
        const { start, end, edge, time } = input;
        return { range: await requestControl(context, { action: 'range', start, end, edge, time }, 15000) };
    }
    if (route === 'POST /export') {
        const outputPath = typeof input.outputPath === 'string' ? input.outputPath : '';
        if (!path.isAbsolute(outputPath) || !['.mp4', '.mp3'].includes(path.extname(outputPath).toLowerCase())) fail(400, 'outputPath must be an absolute .mp4 or .mp3 path');
        return { job: await requestControl(context, { action: 'export', outputPath: path.resolve(outputPath) }, 30 * 60 * 1000) };
    }
    fail(404, 'Unknown route: GET /state, POST /open, POST /range, POST /export');
}
ipcMain.handle('check-reload-state', (event) => {
    const context = contextFor(event.sender);
    const state = context?.reloadState || null;
    if (context) context.reloadState = null;
    return state;
});
ipcMain.handle('reload-app', async (event, state) => {
    const initiating = contextFor(event.sender);
    if (!initiating) throw new Error('Reload rejected an unknown window');
    if (reloadInProgress) return;
    if (activeClipRequests > 0) {
        throw new Error('Finish the current clip before reloading');
    }
    reloadInProgress = true;
    try {
        const others = Array.from(windowContexts.values()).filter(context => context !== initiating);
        const states = await Promise.all(others.map(requestReloadSnapshot));
        states.push(state);
        if (activeClipRequests > 0 || states.some(state => state?.busy)) throw new Error('Finish the current clip before reloading');
        if (states.some(state => !state || typeof state.url !== 'string' || (state.url && !normalizeLaunchMetadata(state.url)))) throw new Error('A window could not save its state; reload cancelled');
        fs.writeFileSync(path.join(app.getPath('userData'), 'reload-windows.json'), JSON.stringify(states));
        const args = process.argv.slice(1).filter(arg => !/^uniclipper:/i.test(arg) && !/^https?:/i.test(arg) && !isMediaLocalPath(arg));
        writeAppLog('INFO', 'app-reload-requested');
        await stopRunningProcesses();
        session.defaultSession.flushStorageData();
        app.relaunch({ args });
        app.quit();
    } catch (error) { reloadInProgress = false; throw error; }
});

async function fetchStreamInfo(input) {
    const launch = normalizeLaunchMetadata(input);
    if (!launch) throw new Error('Analysis rejected invalid launch metadata');
    const url = launch.url;
    const isLocal = isLocalSource(url);
    const cleanUrl = normalizeLocalPath(url);
    writeAppLog('INFO', 'analysis-requested', {
        source: isLocal ? 'local' : 'remote',
        input: isLocal ? cleanUrl : url
    });

    if (isLocal) {
        if (!cleanUrl || !fs.existsSync(cleanUrl)) {
            throw new Error(`Local file not found: ${cleanUrl}`);
        }
        let st;
        try {
            st = fs.statSync(cleanUrl);
        } catch (err) {
            throw new Error(`Cannot read local path: ${cleanUrl} (${err.message})`);
        }
        if (!st.isFile()) {
            throw new Error(`Not a media file (path is a directory): ${cleanUrl}`);
        }

        const ext = path.extname(cleanUrl).toLowerCase();
        if (!MEDIA_EXTENSIONS.has(ext)) {
            throw new Error(`Unsupported media type (${ext || 'no extension'}): ${cleanUrl}`);
        }
        if (!FFPROBE || !fs.existsSync(FFPROBE)) {
            throw new Error(`ffprobe binary missing: ${FFPROBE}`);
        }

        return await new Promise((resolve, reject) => {
            const proc = spawn(FFPROBE, [
                '-v', 'error',
                '-print_format', 'json',
                '-show_format',
                cleanUrl
            ], { windowsHide: true });

            let stdout = '';
            let stderr = '';
            proc.stdout.on('data', (data) => { stdout += data; });
            proc.stderr.on('data', (data) => { stderr += data; });
            proc.on('error', (err) => {
                console.error('ffprobe spawn error:', err);
                writeAppLog('ERROR', 'ffprobe-spawn-failed', { input: cleanUrl, binary: FFPROBE, error: err });
                reject(new Error(`ffprobe spawn failed: ${err.message} (bin=${FFPROBE})`));
            });
            proc.on('close', (code) => {
                if (code !== 0) {
                    const detail = (stderr || stdout || '').trim().slice(0, 400);
                    writeAppLog('ERROR', 'ffprobe-failed', { input: cleanUrl, code, detail });
                    return reject(new Error(
                        detail
                            ? `ffprobe failed (code ${code}): ${detail}`
                            : `ffprobe failed (code ${code}) for ${cleanUrl}`
                    ));
                }
                try {
                    const json = JSON.parse(stdout);
                    rememberAllowedPath(cleanUrl);
                    const result = {
                        title: path.basename(cleanUrl),
                        stream_url: toClipMediaUrl(cleanUrl),
                        duration: parseFloat(json.format?.duration || 0),
                        is_hls: false,
                        is_local: true,
                        source_url: cleanUrl,
                        source_key: cleanUrl,
                        media_kind: getMediaKind(cleanUrl)
                    };
                    writeAppLog('INFO', 'local-analysis-ready', {
                        input: cleanUrl,
                        title: result.title,
                        duration: result.duration,
                        mediaKind: result.media_kind,
                        streamUrl: result.stream_url
                    });
                    resolve(result);
                } catch (e) {
                    writeAppLog('ERROR', 'ffprobe-json-invalid', { input: cleanUrl, error: e });
                    reject(new Error(`ffprobe returned invalid JSON for ${cleanUrl}`));
                }
            });
        });
    }

    const analysisUrl = url;

    const result = await runYtDlpWithUpdateRetry([
        ...baseYtDlpArgs(),
        '-J',
        '--no-warnings',
        analysisUrl
    ]);
    if (result.code !== 0) {
        console.error('yt-dlp error:', result.stderr);
        if (isTwitterUrl(url)) {
            const fallback = await fetchVxTwitterMedia(url);
            return {
                title: fallback.title,
                stream_url: fallback.streamUrl,
                duration: fallback.duration,
                is_hls: false
            };
        }
        throw new Error('yt-dlp failed: ' + result.stderr);
    }

    let json;
    try {
        json = JSON.parse(result.stdout);
    } catch (e) {
        throw new Error('Failed to parse yt-dlp output');
    }

    const preview = {
        ...selectPreviewStream(json),
        source_url: analysisUrl,
        source_key: analysisUrl,
        requested_start_seconds: launch.timeSeconds
    };
    writeAppLog('INFO', 'remote-preview-selected', {
        title: preview.title,
        duration: preview.duration,
        isHls: preview.is_hls,
        isLive: preview.is_live,
        requestedStartSeconds: preview.requested_start_seconds,
        streamUrl: preview.stream_url
    });
    return preview;
}

ipcMain.handle('fetch-stream-info', async (event, url) => {
    const context = contextFor(event.sender);
    if (context) context.sourceKey = launchSourceKey(url);
    if (context?.initialAnalysis?.sourceKey === launchSourceKey(url)) {
        const { promise } = context.initialAnalysis;
        context.initialAnalysis = null;
        return promise;
    }
    if (context) context.initialAnalysis = null;
    return fetchStreamInfo(url);
});

ipcMain.handle('recover-remote-playback', async (event, request) => {
    const url = typeof request === 'string' ? request : request?.url;
    if (!url || !isAllowedForwardedUrl(url) || isLocalSource(url)) {
        throw new Error('Playback recovery rejected an invalid remote source URL');
    }
    writeAppLog('WARN', 'playback-recovery-refetch-only', { url });
    return fetchStreamInfo(url);
});

async function executeClipTask({ url, start, end, outputPath, isAudio, isLocal, imagePath }) {
    if (imagePath) {
        const image = path.resolve(normalizeLocalPath(imagePath));
        const output = path.resolve(outputPath);
        if (!['.png', '.jpg', '.jpeg', '.webp'].includes(path.extname(image).toLowerCase()) || !fs.statSync(image).isFile()) {
            throw new Error('Choose a PNG, JPEG or WebP picture');
        }
        if (output.toLowerCase() === image.toLowerCase() || (isLocal && output.toLowerCase() === path.resolve(normalizeLocalPath(url)).toLowerCase())) {
            throw new Error('Save the picture clip to a different file from its inputs');
        }
        if (path.extname(output).toLowerCase() !== '.mp4') throw new Error('Picture clips must be saved as MP4');
        const temporary = fs.mkdtempSync(path.join(app.getPath('temp'), 'uniclipper-picture-'));
        try {
            const audio = path.join(temporary, 'audio.mp3');
            await executeClipTask({ url, start, end, outputPath: audio, isAudio: true, isLocal });
            const seconds = parseTime(end) - parseTime(start);
            const result = await runProcess(FFMPEG, ['-loop', '1', '-framerate', '24', '-i', image, '-i', audio,
                '-map', '0:v:0', '-map', '1:a:0', '-vf', 'scale=min(1920\\,iw):min(1080\\,ih):force_original_aspect_ratio=decrease,pad=ceil(iw/2)*2:ceil(ih/2)*2',
                '-c:v', 'libx264', '-tune', 'stillimage', '-pix_fmt', 'yuv420p', '-c:a', 'aac', '-b:a', '192k',
                '-t', seconds.toFixed(6), '-shortest', '-movflags', '+faststart', '-y', output]);
            if (result.code !== 0) throw new Error('Picture export failed: ' + result.stderr);
            await assertMediaOutput(output, { isAudio: false, expectedDuration: seconds });
            return;
        } finally {
            fs.rmSync(temporary, { recursive: true, force: true });
        }
    }
    if (isLocal) {
        console.log('process-clip execution:', {
            source: 'local',
            input: normalizeLocalPath(url),
            start: parseTime(start),
            end: parseTime(end),
            outputPath
        });
        return executeLocalClipTask({ url, start, end, outputPath, isAudio });
    }

    let inputUrl = isLocal ? normalizeLocalPath(url) : url;
    const startSec = parseTime(start);
    const endSec = parseTime(end);
    const duration = endSec - startSec;

    console.log('process-clip execution:', {
        source: isLocal ? 'local' : 'remote',
        input: inputUrl,
        start: startSec,
        end: endSec,
        outputPath
    });

    if (!Number.isFinite(startSec) || !Number.isFinite(endSec) || duration <= 0) {
        const err = new Error(`Invalid clip range: start=${start}, end=${end}`);
        err.code = -1;
        throw err;
    }

    if (!isLocal) {
        const tempPath = path.join(app.getPath('temp'), `electronclipper-${Date.now()}.mp4`);
        const paddedStart = Math.max(0, startSec - 5);
        const paddedEnd = endSec + 5;
        const sectionArg = `*${formatSectionTime(paddedStart)}-${formatSectionTime(paddedEnd)}`;

        const selectors = getRemoteSelectors();
        let downloadSucceeded = false;
        let downloadedWholeSource = false;
        let lastDlResult = null;

        for (const selector of selectors) {
            const dlArgs = [
                ...baseYtDlpArgs(),
                '--download-sections', sectionArg,
                '--merge-output-format', 'mp4',
                '--remux-video', 'mp4',
                '--force-overwrite',
                '--no-continue',
                '--embed-metadata',
                '--xattrs',
                '-f', selector,
                '-o', tempPath,
                url
            ];

            const dl = await runYtDlpWithUpdateRetry(dlArgs);
            if (dl.code === 0) {
                downloadSucceeded = true;
                break;
            }
            lastDlResult = dl;
            if (isYtDlpAccessGate(dl.stderr)) break;
        }

        if (!downloadSucceeded) {
            if (!isTwitterUrl(url)) {
                const err = new Error('Segment download failed: ' + (lastDlResult ? lastDlResult.stderr : 'all selectors failed'));
                err.code = lastDlResult ? lastDlResult.code : 1;
                throw err;
            }

            try {
                const fallback = await fetchVxTwitterMedia(url);
                await downloadUrlToFile(fallback.streamUrl, tempPath);
                downloadedWholeSource = true;
            } catch (fallbackErr) {
                const err = new Error('Segment download and fallback failed: ' + fallbackErr.message);
                err.code = lastDlResult ? lastDlResult.code : 1;
                throw err;
            }
        }

        inputUrl = tempPath;
        const seekIntoSegment = downloadedWholeSource ? startSec : startSec - paddedStart;
        const ffArgs = [
            '-ss', seekIntoSegment.toFixed(6),
            '-i', inputUrl,
            '-t', duration.toFixed(6)
        ];

        if (isAudio) {
            ffArgs.push('-vn', '-acodec', 'libmp3lame', '-q:a', '0', '-af', 'loudnorm=I=-14:LRA=11:TP=-1.0');
        } else {
            ffArgs.push(...getRemoteVideoCodecArgs());
        }
        ffArgs.push('-avoid_negative_ts', 'make_zero', '-y', outputPath);

        try {
            const ff = await runProcess(FFMPEG, ffArgs);
            let primaryError = null;

            if (ff.code !== 0) {
                primaryError = new Error('FFmpeg failed: ' + ff.stderr);
                primaryError.code = ff.code;
            } else {
                try {
                    await assertMediaOutput(outputPath, { isAudio, expectedDuration: duration });
                } catch (validationError) {
                    primaryError = validationError;
                }
            }

            if (primaryError && !isAudio) {
                console.warn('Lossless remote cut was not accurate/valid; using the compatibility encode:', primaryError.message);
                const fallbackArgs = [
                    '-ss', seekIntoSegment.toFixed(6),
                    '-i', inputUrl,
                    '-t', duration.toFixed(6),
                    ...getRemoteVideoFallbackCodecArgs(),
                    '-avoid_negative_ts', 'make_zero',
                    '-y', outputPath
                ];
                const fallback = await runProcess(FFMPEG, fallbackArgs);
                if (fallback.code !== 0) {
                    const err = new Error('FFmpeg compatibility encode failed: ' + fallback.stderr);
                    err.code = fallback.code;
                    throw err;
                }
                await assertMediaOutput(outputPath, { isAudio: false, expectedDuration: duration });
            } else if (primaryError) {
                throw primaryError;
            }

            return 'Clip created successfully!';
        } finally {
            try { fs.unlinkSync(tempPath); } catch (_) {}
        }
    }
}

async function processClip({ url, start, end, outputPath, isAudio, imagePath }) {
    const isLocal = isLocalSource(url);
    const intent = {
        url,
        start,
        end,
        outputPath,
        isAudio,
        imagePath,
        isLocal
    };
    writeAppLog('INFO', 'clip-requested', intent);

    if (!jobStore) {
        const userDataPath = app.getPath('userData');
        fs.mkdirSync(userDataPath, { recursive: true });
        jobStore = new JobStore(userDataPath);
    }

    let job;
    let jobId;

    try {
        job = jobStore.createJob(intent, { yt_dlp: 'unknown', ffmpeg: 'unknown', ffprobe: 'unknown' });
        jobId = job.job_id;

        jobStore.updateJob(jobId, {
            state: 'running',
            started_at: new Date().toISOString()
        });
    } catch (persistErr) {
        console.error('JobStore initial persistence failed. Failing closed:', persistErr);
        writeAppLog('ERROR', 'clip-job-initial-persistence-failed', { intent, error: persistErr });
        throw persistErr;
    }

    let toolVersions;
    try {
        toolVersions = await getToolVersions();

        jobStore.updateJob(jobId, {
            available_tool_versions: toolVersions
        });
    } catch (persistErr) {
        console.error('JobStore tool versions persistence failed. Failing closed:', persistErr);
        writeAppLog('ERROR', 'clip-job-version-persistence-failed', { jobId, error: persistErr });
        throw persistErr;
    }

    try {
        await executeClipTask(intent);

        const completedJob = jobStore.completeJobSuccess(jobId, outputPath);

        if (completedJob.state === 'succeeded') {
            rememberAllowedPath(outputPath);
        }
        writeAppLog('INFO', 'clip-succeeded', {
            jobId,
            outputPath,
            verifiedProducedFiles: completedJob.verified_produced_files,
            toolVersions
        });
        return completedJob;
    } catch (err) {
        const completedJob = jobStore.completeJobFailure(jobId, err, err.code !== undefined ? err.code : 1);
        writeAppLog('ERROR', 'clip-failed', { jobId, intent, error: err, completedJob });
        return completedJob;
    }
}

ipcMain.handle('process-clip', async (_event, request) => {
    if (reloadInProgress) throw new Error('App is reloading; try the clip again after restart');
    activeClipRequests++;
    try { return await processClip(request); }
    finally { activeClipRequests--; }
});

ipcMain.handle('check-deps', async () => {
    const checkExe = (exe, args = ['--version']) => new Promise((resolve) => {
        if (!fs.existsSync(exe)) {
            return resolve({ ok: false, path: exe, error: 'not found' });
        }

        const proc = spawn(exe, args, {
            cwd: path.dirname(exe),
            windowsHide: true
        });
        let stderr = '';
        proc.stderr.on('data', (data) => stderr += data);
        proc.on('close', (code) => resolve({ ok: code === 0, path: exe, code, error: stderr.trim() }));
        proc.on('error', (err) => resolve({ ok: false, path: exe, error: err.message }));
    });

    const [ytDlp, ffmpeg, ffprobe] = await Promise.all([
        getYtDlpVersion().then(() => ({ ok: true, path: YT_DLP, error: '' }),
            err => ({ ok: false, path: YT_DLP, error: String(err) })),
        checkExe(FFMPEG, ['-hide_banner', '-version']),
        checkExe(FFPROBE, ['-hide_banner', '-version'])
    ]);

    const dependencyStatus = {
        yt_dlp: ytDlp.ok,
        ffmpeg: ffmpeg.ok,
        ffprobe: ffprobe.ok,
        paths: {
            yt_dlp: ytDlp.path,
            ffmpeg: ffmpeg.path,
            ffprobe: ffprobe.path
        },
        errors: {
            yt_dlp: ytDlp.error,
            ffmpeg: ffmpeg.error,
            ffprobe: ffprobe.error
        }
    };
    writeAppLog(
        dependencyStatus.yt_dlp && dependencyStatus.ffmpeg && dependencyStatus.ffprobe ? 'INFO' : 'ERROR',
        'dependency-check-completed',
        dependencyStatus
    );
    return dependencyStatus;
});

ipcMain.handle('check-pending-url', async (event) => {
    if (!contextFor(event.sender)) return null;
    const fromLaunch = takePendingLaunchPayload(event.sender);
    if (fromLaunch) return fromLaunch;

    const userDataPending = path.join(app.getPath('userData'), 'pending_url.txt');
    const locations = [
        userDataPending,
        path.join(__dirname, 'pending_url.txt'),
        path.join(__dirname, 'bin', 'pending_url.txt'),
        path.join(process.cwd(), 'pending_url.txt'),
    ];

    for (const loc of locations) {
        if (fs.existsSync(loc)) {
            try {
                const raw = fs.readFileSync(loc, 'utf-8').replace(/^\uFEFF/, '').trim();
                fs.unlinkSync(loc);
                let decoded = null;
                if (raw.toLowerCase().startsWith('uniclipper://')) {
                    decoded = decodeProtocolPayload(raw);
                } else if (
                    isAllowedForwardedUrl(raw) &&
                    (/^https?:\/\//i.test(raw) || MEDIA_EXTENSIONS.has(path.extname(raw).toLowerCase()))
                ) {
                    decoded = raw;
                }
                if (decoded) {
                    const context = contextFor(event.sender);
                    if (context?.sourceKey && context.sourceKey !== launchSourceKey(decoded)) { sendProtocolUrl(decoded); return null; }
                    if (context) context.sourceKey = launchSourceKey(decoded);
                    return decoded;
                }
                console.warn('Rejected pending_url.txt payload:', raw.slice(0, 200));
                return null;
            } catch (e) { console.error(e); }
        }
    }
    return null;
});

ipcMain.handle('show-save-dialog', async (event, options) => {
    await askClipFolder();
    const clipFolder = readSettings().clipFolder;
    if (clipFolder && options?.defaultPath && path.basename(options.defaultPath) === options.defaultPath) {
        fs.mkdirSync(clipFolder, { recursive: true });
        options = { ...options, defaultPath: path.join(clipFolder, options.defaultPath) };
    }
    const { filePath } = await dialog.showSaveDialog(contextFor(event.sender)?.window, options);
    if (filePath) rememberAllowedPath(filePath);
    writeAppLog('INFO', filePath ? 'save-destination-selected' : 'save-dialog-cancelled', { filePath });
    return filePath;
});

ipcMain.handle('show-open-dialog', async (event, options) => {
    const { filePaths } = await dialog.showOpenDialog(contextFor(event.sender)?.window, options);
    const selected = filePaths && filePaths.length > 0 ? filePaths[0] : null;
    if (selected) rememberAllowedPath(selected);
    writeAppLog('INFO', selected ? 'media-import-selected' : 'media-import-cancelled', { selected });
    return selected;
});

ipcMain.handle('open-path', async (event, targetPath) => {
    if (!isAllowedShellPath(targetPath)) {
        throw new Error('open-path denied: path not allowlisted');
    }
    const result = await shell.openPath(path.normalize(path.resolve(normalizeLocalPath(targetPath))));
    if (result) throw new Error(result);
    return true;
});

ipcMain.handle('show-item-in-folder', async (event, targetPath) => {
    if (!isAllowedShellPath(targetPath)) {
        throw new Error('show-item-in-folder denied: path not allowlisted');
    }
    shell.showItemInFolder(path.normalize(path.resolve(normalizeLocalPath(targetPath))));
    return true;
});

ipcMain.handle('get-yt-dlp-version', () => getYtDlpVersion());
ipcMain.handle('preview-frame', (_event, request) => previewFrame(request || {}));
