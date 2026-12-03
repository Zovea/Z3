// Optional network acceptance, never run by npm test.
// Set UNICLIPPER_TWITCH_SOURCE and UNICLIPPER_TWITCH_RECEIPT, then electron electron_twitch_probe.js
// Uses production main/preload/dist. Isolated userData is a test boundary;
// extraction, player, clip processing and output validation are real.
process.on('uncaughtException', error => { process.stdout.write(JSON.stringify({bootstrapError:String(error.stack)})+'\n'); process.exit(1); });
const electron = require('electron');
const { app, BrowserWindow } = electron;
const fs = require('fs');
const os = require('os');
const path = require('path');
const Module = require('module');
const assert = require('node:assert/strict');
const childProcess = require('child_process');
const invocations = [], children = new Set();
const spawn = childProcess.spawn;
childProcess.spawn = function(exe, args, options) {
    const started = Date.now();
    const child = spawn.call(this, exe, args, options);
    children.add(child);
    const operation = { exe, args, startedAt: new Date().toISOString(), stderr: '' };
    invocations.push(operation);
    child.stderr?.on('data', data => operation.stderr += data);
    child.on('close', code => { children.delete(child); operation.code = code; operation.durationMs = Date.now() - started; });
    return child;
};
const source = process.env.UNICLIPPER_TWITCH_SOURCE, receiptPath = process.env.UNICLIPPER_TWITCH_RECEIPT;
if (!/^https:\/\/www\.twitch\.tv\/[\w]+$/.test(source || '') || !receiptPath) throw Error('Explicit Twitch channel and receipt path required');
const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-twitch-test-'));
const getPath = app.getPath.bind(app);
app.getPath = name => name === 'appData' ? dir : getPath(name);
app.disableHardwareAcceleration();
app.commandLine.appendSwitch('autoplay-policy', 'no-user-gesture-required');
class ObservedWindow extends BrowserWindow {
    constructor(options) { super(options); window = this; }
}
const load = Module._load;
Module._load = function(name, parent, ...rest) {
    if (name === 'electron' && parent?.filename === path.join(__dirname, 'main.js')) return { ...electron, BrowserWindow: ObservedWindow };
    return load.call(this, name, parent, ...rest);
};
process.argv = [process.argv[0], path.join(__dirname, 'main.js'), source];
require('./main');
Module._load = load;
let window, finished = false, phase = 'analysis';
const execute = code => window.webContents.executeJavaScript(code, true);
async function waitFor(code, timeout = 15000) {
    const end = Date.now() + timeout;
    while (Date.now() < end) {
        if (await execute(code)) return;
        const error = await execute(`document.querySelector('[aria-label="Analyze current source"]')?.textContent.includes('Retry')`);
        if (error) throw Error(await execute(`document.querySelector('[aria-label="Analyze current source"]').title`));
        await new Promise(resolve => setTimeout(resolve, 200));
    }
    throw Error('Timed out: ' + code);
}
async function finish(result, code) {
    if (finished) return; finished = true;
    let receiving;
    try {
        receiving = await execute(`(() => {const v=document.querySelector('video'), b=document.querySelector('[aria-label="Analyze current source"]');return {url:document.querySelector('input')?.value,button:b?.textContent,title:b?.title,body:document.body.innerText,player:v?{readyState:v.readyState,currentTime:v.currentTime,paused:v.paused,width:v.videoWidth,bounds:v.seekable.length?[v.seekable.start(0),v.seekable.end(v.seekable.length-1)]:null}:null};})()`);
        fs.writeFileSync(receiptPath.replace(/\.json$/, '.png'), (await window.webContents.capturePage()).toPNG());
    } catch (_) {}
    const debug = path.join(dir, 'electronclipper', 'uniclipper-debug.log');
    const logPath = receiptPath.replace(/\.json$/, '.ndjson');
    if (fs.existsSync(debug)) fs.copyFileSync(debug, logPath);
    const receipt = { checkedAt: new Date().toISOString(), source, phase, ...result, receiving, invocations, logPath, fixtureDir: dir };
    fs.writeFileSync(receiptPath, JSON.stringify(receipt, null, 2));
    process.stdout.write(JSON.stringify(receipt) + '\n');
    for (const child of children) child.kill();
    window?.destroy();
    app.exit(code);
}
app.whenReady().then(async () => {
    const windowDeadline = Date.now() + 5000;
    while (!window && Date.now() < windowDeadline) await new Promise(resolve => setTimeout(resolve, 50));
    if (!window) throw Error('Production window was not created; inspect native debug log');
    if (window.webContents.isLoading()) await new Promise(resolve => window.webContents.once('did-finish-load', resolve));
    // Cover production extraction, queued checks and a justified update/retry.
    await waitFor(`document.querySelector('video')?.readyState >= 3`, 270000);
    phase = 'playback';
    await execute(`document.querySelector('video').muted=true;document.querySelector('video').play()`);
    const initial = await execute(`(() => {const v=document.querySelector('video');return {end:v.seekable.end(v.seekable.length-1),time:v.currentTime,width:v.videoWidth};})()`);
    const began = Date.now();
    await waitFor(`document.querySelector('video').seekable.end(0) > ${initial.end + 12}`, 30000);
    await execute(`(() => {const v=document.querySelector('video');v.pause();v.currentTime=Math.max(v.seekable.start(0),v.seekable.end(0)-6);})()`);
    await waitFor(`!document.querySelector('video').seeking && document.querySelector('video').readyState>=3`);
    const oldOffset = await execute(`(() => {const v=document.querySelector('video');return v.seekable.end(0)-v.currentTime;})()`);
    phase = 'export';
    const selectedRange = await execute(`(() => {const v=document.querySelector('video');const end=v.seekable.end(0)-2;return {start:Math.max(v.seekable.start(0),end-4),end};})()`);
    const outputPath = receiptPath.replace(/\.json$/, '-clip.mp4');
    const clip = await Promise.race([
        execute(`window.electronAPI.processClip(${JSON.stringify({url:source, ...selectedRange, outputPath, isAudio:false})})`),
        new Promise((_, reject) => setTimeout(() => reject(Error('Production clip exceeded90s observation deadline')), 90000))
    ]);
    assert.equal(clip.state, 'succeeded', clip.safe_error_summary);
    phase = 'recovery';
    await execute(`document.querySelector('video').dispatchEvent(new Event('error'))`);
    await waitFor(`document.querySelector('[aria-label="Analyze current source"]').textContent.trim()==='Analyze' && document.querySelector('video')?.readyState>=3`, 270000);
    const newOffset = await execute(`(() => {const v=document.querySelector('video');return v.seekable.end(0)-v.currentTime;})()`);
    assert.ok(Math.abs(oldOffset-newOffset)<2, `live-edge offset changed ${oldOffset} -> ${newOffset}`);
    const logs = fs.readFileSync(path.join(dir, 'electronclipper', 'uniclipper-debug.log'), 'utf8').trim().split('\n').map(JSON.parse);
    assert.equal(logs.filter(e=>e.event==='analysis-requested').length, 2);
    assert.equal(invocations.filter(op=>op.args.includes('-J') && op.args.at(-1)===source).length, 2);
    assert.ok(logs.some(e=>e.event==='playback-recovery-refetch-only'));
    assert.equal(logs.some(e=>e.event==='yt-dlp-fallback-update-started'), false);
    const selected = logs.filter(e=>e.event==='remote-preview-selected');
    assert.equal(selected.length, 2);
    assert.equal(selected[0].data.isLive, true);
    assert.equal(selected[1].data.isLive, true);
    // Signed query parameters are redacted in logs; equal URLs do not disprove re-resolution.
    finish({ ok: true, initial, selectedRange, clip, openDurationMs: Date.now()-began, oldOffset, newOffset, reResolutionConfirmed: true, refetchOnly: true, limitation: 'Forced player error; natural hours-long expiration remains unobserved. Controlled403 is separate evidence.' }, 0);
}).catch(error => finish({ ok: false, error: error.stack }, 1));
setTimeout(()=>finish({ok:false,error:'native Twitch acceptance timeout'},1),680000);
