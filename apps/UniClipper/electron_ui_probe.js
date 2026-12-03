const { app, BrowserWindow, ipcMain } = require('electron');
const fs = require('fs');
const path = require('path');
const http = require('http');
const assert = require('node:assert/strict');

const fixtureDir = process.argv[2];
app.disableHardwareAcceleration();
app.commandLine.appendSwitch('autoplay-policy', 'no-user-gesture-required');
app.setPath('userData', path.join(fixtureDir, 'profile'));
let window, server, origin, finished = false;
let edge = 8, expired = false, token = 0, outcome = 'failed', cancelled = false;
const calls = { analyze: [], recover: [], clip: [], reload: [] };
const metadata = (input, live = false) => {
    const url = typeof input === 'string' ? input : input.url;
    return { title: live ? 'T43 live fixture' : 'VOD fixture', stream_url: origin + (live ? '/live.m3u8?token=' + token : '/video.mp4'), duration: live ? 0 : 24, is_hls: live, is_live: live, source_url: url, source_key: url, requested_start_seconds: typeof input === 'object' ? input.timeSeconds : null };
};
ipcMain.handle('fixture-analyze', async (_, input) => {
    calls.analyze.push(input);
    await new Promise(resolve => setTimeout(resolve, 100));
    if ((typeof input === 'string' ? input : input.url).includes('error')) throw Error('fixture analysis failed with full detail');
    return metadata(input, (typeof input === 'string' ? input : input.url).includes('twitch'));
});
ipcMain.handle('fixture-recover', (_, request) => { calls.recover.push(request); token++; expired = false; return metadata(request.url, true); });
ipcMain.handle('fixture-save', () => cancelled ? null : path.join(fixtureDir, 'clip.mp4'));
ipcMain.handle('fixture-clip', (_, options) => { calls.clip.push(options); return { state: outcome, verified_produced_files: outcome === 'succeeded' ? [options.outputPath] : [], safe_error_summary: 'fixture export failure' }; });
ipcMain.handle('fixture-control', (_, command) => { if (command.outcome) outcome = command.outcome; if ('cancelled' in command) cancelled = command.cancelled; return calls; });
ipcMain.handle('fixture-reload', () => { calls.reload.push(true); setTimeout(() => window.reload(), 50); });

function serve(req, res) {
    const url = new URL(req.url, 'http://localhost');
    res.setHeader('Access-Control-Allow-Origin', '*');
    res.setHeader('Cache-Control', 'no-store');
    if (url.pathname === '/live.m3u8') {
        if (expired && Number(url.searchParams.get('token')) === token) { res.writeHead(403); res.end('expired token'); return; }
        const first = Math.max(0, edge - 8);
        const lines = ['#EXTM3U', '#EXT-X-VERSION:3', '#EXT-X-TARGETDURATION:1', '#EXT-X-MEDIA-SEQUENCE:' + first];
        for (let i = first; i < edge; i++) lines.push('#EXTINF:1.0,', `/segment${i}.ts`);
        res.setHeader('Content-Type', 'application/vnd.apple.mpegurl'); res.end(lines.join('\n') + '\n'); return;
    }
    const file = /^\/segment\d+\.ts$/.test(url.pathname) || url.pathname === '/video.mp4'
        ? path.join(fixtureDir, url.pathname.slice(1))
        : path.join(__dirname, 'dist', url.pathname === '/' ? 'index.html' : url.pathname.slice(1));
    if (!fs.existsSync(file)) { res.writeHead(404); res.end(); return; }
    const type = file.endsWith('.js') ? 'text/javascript' : file.endsWith('.css') ? 'text/css' : file.endsWith('.ts') ? 'video/mp2t' : file.endsWith('.mp4') ? 'video/mp4' : 'text/html';
    const size = fs.statSync(file).size;
    const match = req.headers.range?.match(/^bytes=(\d+)-(\d*)$/);
    const start = match ? Number(match[1]) : 0;
    const end = match && match[2] ? Math.min(size - 1, Number(match[2])) : size - 1;
    res.writeHead(match ? 206 : 200, { 'Content-Type': type, 'Content-Length': end - start + 1, 'Accept-Ranges': 'bytes', ...(match ? { 'Content-Range': `bytes ${start}-${end}/${size}` } : {}) });
    fs.createReadStream(file, { start, end }).pipe(res);
}
const execute = code => window.webContents.executeJavaScript(code, true);
async function waitFor(code, timeout = 15000) {
    const end = Date.now() + timeout;
    while (Date.now() < end) { if (await execute(code)) return; await new Promise(resolve => setTimeout(resolve, 100)); }
    throw Error('Renderer condition timed out: ' + code + '\n' + await execute('document.body.innerText'));
}
async function launch(input) {
    window.webContents.send('protocol-url', input);
    await waitFor(`document.querySelector('video')?.readyState >= 3 && document.querySelector('[aria-label="Analyze current source"]')?.getAttribute('aria-busy') === 'false'`);
}
async function setRange(start, end) {
    await execute(`(() => { const inputs = document.querySelectorAll('input[type="number"]'); const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set; setter.call(inputs[1], ${end}); inputs[1].dispatchEvent(new Event('input', {bubbles:true})); })()`);
    await execute(`(() => { const inputs = document.querySelectorAll('input[type="number"]'); const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set; setter.call(inputs[0], ${start}); inputs[0].dispatchEvent(new Event('input', {bubbles:true})); })()`);
}
async function clickClip() {
    await execute(`Array.from(document.querySelectorAll('button')).find(b => b.textContent.includes('Clip It')).click()`);
    await waitFor(`document.querySelector('[aria-label="Analyze current source"]').getAttribute('aria-busy') === 'false'`);
}
function finish(result, code = 0) {
    if (finished) return; finished = true;
    process.stdout.write(JSON.stringify(result) + '\n');
    server?.close(); app.exit(code);
}

app.whenReady().then(async () => {
    server = http.createServer(serve); await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
    origin = 'http://127.0.0.1:' + server.address().port;
    window = new BrowserWindow({ show: false, width: 900, height: 650, webPreferences: { preload: path.join(__dirname, 'electron_ui_preload.js'), contextIsolation: true, nodeIntegration: false, webSecurity: true } });
    await window.loadURL(origin);
    await waitFor(`!!document.querySelector('[aria-label="Analyze current source"]')`);
    const buttonRect = await execute(`(() => { const r=document.querySelector('[aria-label="Analyze current source"]').getBoundingClientRect(); return {width:r.width,height:r.height}; })()`);
    assert.equal(buttonRect.width, 134);
    assert.equal(await execute(`!!document.querySelector('.fixed')`), false);

    // Browser timestamp wins over saved success, then a plain visit restores it.
    const source = 'https://www.youtube.com/watch?v=fixture';
    window.webContents.send('protocol-url', { url: source, timeSeconds: 4 });
    await new Promise(resolve => setTimeout(resolve, 30));
    await launch({ url: source, timeSeconds: 12.5 });
    assert.deepEqual(await execute(`Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value))`), [7.5, 17.5]);
    await waitFor(`Math.abs(document.querySelector('video').currentTime - 12.5)<0.3`);
    assert.equal(calls.analyze.length, 1, 'duplicate launch during extraction starts no second extraction');
    assert.equal(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`), null);
    await setRange(3, 8); await clickClip();
    assert.equal(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`), null);
    cancelled = true; await clickClip();
    assert.equal(calls.clip.length, 1);
    assert.equal(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`), null);
    cancelled = false; outcome = 'succeeded'; await clickClip();
    const saved = JSON.parse(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`))[source];
    assert.deepEqual([saved.start, saved.end], [3, 8]);
    await launch({ url: source, timeSeconds: 18 });
    await waitFor(`Math.abs(document.querySelector('video').currentTime - 18)<0.3`);
    assert.deepEqual(await execute(`Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value))`), [13, 23]);
    await launch({ url: source, timeSeconds: null });
    assert.equal(calls.analyze.length, 1, 'same source timestamp/focus needs no extraction');
    assert.deepEqual(await execute(`Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value))`), [13, 23]);
    // Restart handoff is one-shot and never changes the last successful range.
    await setRange(14, 20);
    await execute(`document.querySelector('video').currentTime = 16`);
    const reloaded = new Promise(resolve => window.webContents.once('did-finish-load', resolve));
    window.webContents.send('reload-app-requested');
    await reloaded;
    await waitFor(`document.querySelector('video')?.readyState >= 3 && Math.abs(document.querySelector('video').currentTime - 16) < 0.3`);
    assert.deepEqual(await execute(`Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value))`), [14, 20]);
    assert.equal(calls.reload.length, 1);
    assert.equal(await execute(`localStorage.getItem('uniclipper_reload_state_v1')`), null);
    assert.deepEqual([JSON.parse(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`))[source].start, JSON.parse(await execute(`localStorage.getItem('uniclipper_saved_clip_ranges_v1')`))[source].end], [3, 8]);
    await new Promise(resolve => { window.webContents.once('did-finish-load', resolve); window.reload(); });
    await waitFor(`!!document.querySelector('[aria-label="Analyze current source"]')`); await launch(source);
    assert.deepEqual(await execute(`Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value))`), [3, 8]);

    // Live HLS grows while open, shortened range is stable, actual seek decodes.
    await launch('https://www.twitch.tv/fixture');
    await execute(`document.querySelector('video').play()`);
    const initial = await execute(`document.querySelector('video').seekable.end(0)`);
    edge = 12;
    await waitFor(`document.querySelector('video').seekable.end(0) > ${initial + 2}`);
    const bounds = await execute(`(() => {const v=document.querySelector('video');return [v.seekable.start(0),v.seekable.end(0)];})()`);
    const selectedEnd = bounds[1] - 2;
    await setRange(bounds[0] + 1, selectedEnd);
    await execute(`document.querySelector('video').currentTime = ${bounds[1] - 3}`);
    await waitFor(`Math.abs(document.querySelector('video').currentTime - ${bounds[1] - 3}) < 0.5`);
    edge = 14;
    await waitFor(`document.querySelector('video').seekable.end(0) > ${bounds[1] + 1}`);
    assert.equal(await execute(`Number(document.querySelectorAll('input[type="number"]')[1].value)`), selectedEnd);
    // Expire the actual manifest; HLS must emit fatal failure and re-resolve.
    await execute(`document.querySelector('video').pause()`);
    const oldOffset = await execute(`(() => {const v=document.querySelector('video');return v.seekable.end(0)-v.currentTime;})()`);
    expired = true;
    await waitFor(`window.fixture.control({}).then(c=>c.recover.length>0)`, 25000);
    await waitFor(`document.querySelector('video')?.readyState >= 3 && document.querySelector('[aria-label="Analyze current source"]').textContent.trim()==='Analyze'`, 15000);
    const newOffset = await execute(`(() => {const v=document.querySelector('video');return v.seekable.end(0)-v.currentTime;})()`);
    assert.ok(Math.abs(newOffset - oldOffset) < 1.5, `live offset changed ${oldOffset} -> ${newOffset}`);
    assert.deepEqual(Object.keys(calls.recover[0]), ['url']);
    assert.equal(calls.recover[0].url, 'https://www.twitch.tv/fixture');
    if (process.env.UNICLIPPER_UI_SCREENSHOT) {
        fs.writeFileSync(process.env.UNICLIPPER_UI_SCREENSHOT, (await window.webContents.capturePage()).toPNG());
    }
    // Error details stay in title; same-sized interactive control can retry.
    window.webContents.send('protocol-url', 'https://example.com/error');
    await waitFor(`document.querySelector('[aria-label="Analyze current source"]').textContent.includes('Retry')`);
    assert.equal(await execute(`document.querySelector('[aria-label="Analyze current source"]').disabled`), false);
    assert.match(await execute(`document.querySelector('[aria-label="Analyze current source"]').title`), /fixture analysis failed/);
    assert.equal(await execute(`document.querySelector('[aria-label="Analyze current source"]').getBoundingClientRect().width`), buttonRect.width);
    finish({ ok: true, checks: ['bookmark seek', 'success-only persistence', 'cancel/failure do not save', 'saved restore', 'bookmark precedence', 'one-shot reload source/range/seek restore', 'compact status footprint', 'live HLS growth', 'seek', 'short range stable', 'expired HLS refetch', 'live offset resume', 'interactive error'], recoveries: calls.recover.length, oldOffset, newOffset });
}).catch(error => finish({ ok: false, error: error.stack }, 1));
setTimeout(() => finish({ ok: false, error: 'UI probe timeout' }, 1), 70000);
