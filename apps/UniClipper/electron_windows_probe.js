// Isolated acceptance host: execute production main/preload/build without showing windows.
const { app, BrowserWindow, dialog } = require('electron');
const fs = require('fs');
const path = require('path');
const Module = require('module');
const assert = require('node:assert/strict');
const fixtureDir = process.argv[2];
const profile = path.join(fixtureDir, 'profile');
const setPath = app.setPath.bind(app);
app.setPath = (name, value) => setPath(name, name === 'userData' ? profile : value);
BrowserWindow.prototype.show = function () {};
BrowserWindow.prototype.showInactive = function () {};
BrowserWindow.prototype.focus = function () {};
app.disableHardwareAcceleration();
global.windowProbe = { fixtureDir, assert };
process.on('uncaughtException', failed);
process.on('unhandledRejection', failed);
dialog.showErrorBox = (title, message) => failed(new Error(title + ': ' + message));
async function runProbe() {
    const { fixtureDir, assert } = global.windowProbe;
    const a = path.join(fixtureDir, 'first.mp4');
    const b = path.join(fixtureDir, 'second.mp4');
    const beforePath = path.join(fixtureDir, 'before.json');
    const resultPath = path.join(fixtureDir, 'result.json');
    const evaluate = (window, code) => window.webContents.executeJavaScript(code, true);
    const wait = async (window, code) => {
        const deadline = Date.now() + 12000;
        while (Date.now() < deadline) { if (await evaluate(window, code)) return; await new Promise(r => setTimeout(r, 50)); }
        throw Error('Native window acceptance timed out: ' + code);
    };
    const mediaReady = "document.querySelector('video')?.readyState >= 3";
    const observe = window => evaluate(window, `({ url:document.querySelector('input').value, range:Array.from(document.querySelectorAll('input[type="number"]')).map(e=>Number(e.value)), time:document.querySelector('video').currentTime, paused:document.querySelector('video').paused, saved:localStorage.getItem('uniclipper_saved_clip_ranges_v1') })`);
    const select = async (window, start, end, time) => {
        for (const [index,value] of [[1,end],[0,start]]) await evaluate(window, `(() => {const input=document.querySelectorAll('input[type="number"]')[${index}];const set=Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,'value').set;set.call(input,${value});input.dispatchEvent(new Event('input',{bubbles:true}));})()`);
        await evaluate(window, `document.querySelector('video').currentTime=${time}`);
        await wait(window, `Math.abs(document.querySelector('video').currentTime-${time})<0.1`);
    };
    if (!fs.existsSync(beforePath)) {
        await wait(mainWindow, "!!document.querySelector('input')");
        const first = sendProtocolUrl(a);
        await wait(first, mediaReady);
        await select(first, .25, 1.25, .75);
        const second = sendProtocolUrl(b);
        await wait(second, mediaReady);
        await select(second, .5, 1.75, 1.25);
        assert.notEqual(first, second);
        assert.equal(windowContexts.size, 2);
        assert.deepEqual((await observe(first)).range, [.25, 1.25]);
        assert.equal(sendProtocolUrl({url:a,timeSeconds:1.1}), first);
        await wait(first, "Math.abs(document.querySelector('video').currentTime-1.1)<0.1");
        assert.equal(windowContexts.size, 2);
        assert.deepEqual((await observe(second)).range, [.5, 1.75]);
        await select(first, .25, 1.25, .75);
        assert.equal(sendProtocolUrl(a), first);
        await new Promise(r => setTimeout(r, 150));
        assert.deepEqual((await observe(first)).range, [.25, 1.25]);
        const logs = fs.readFileSync(path.join(app.getPath('userData'),'uniclipper-debug.log'),'utf8');
        assert.equal(logs.split('"event":"analysis-requested"').length-1, 2, 'same-source launches must not extract again');
        fs.writeFileSync(beforePath, JSON.stringify({ pid:process.pid, first:await observe(first), second:await observe(second) }));
        first.webContents.sendInputEvent({type:'keyDown',keyCode:'R',modifiers:['control']});
        first.webContents.sendInputEvent({type:'keyUp',keyCode:'R',modifiers:['control']});
    } else {
        assert.equal(windowContexts.size, 2);
        const first = Array.from(windowContexts.values()).find(c => c.sourceKey === launchSourceKey(a)).window;
        const second = Array.from(windowContexts.values()).find(c => c.sourceKey === launchSourceKey(b)).window;
        await wait(first, mediaReady); await wait(second, mediaReady);
        await wait(first, "Math.abs(document.querySelector('video').currentTime-.75)<0.1");
        await wait(second, "Math.abs(document.querySelector('video').currentTime-1.25)<0.1");
        const before = JSON.parse(fs.readFileSync(beforePath));
        const observed = { first:await observe(first), second:await observe(second) };
        assert.notEqual(process.pid, before.pid);
        assert.deepEqual(observed.first.range, [.25, 1.25]);
        assert.deepEqual(observed.second.range, [.5, 1.75]);
        assert.equal(observed.first.url, a); assert.equal(observed.second.url, b);
        assert.equal(observed.first.paused, true); assert.equal(observed.second.paused, true);
        assert.equal(observed.first.saved, null);
        assert.equal(fs.existsSync(path.join(app.getPath('userData'),'reload-windows.json')), false);
        fs.writeFileSync(resultPath, JSON.stringify({ok:true,beforePid:before.pid,afterPid:process.pid,observed}));
        app.quit();
    }
}
function failed(error) {
    try { fs.writeFileSync(path.join(global.windowProbe.fixtureDir,'result.json'),JSON.stringify({ok:false,error:error?.stack || String(error)})); }
    finally { app.exit(1); }
}
const probe = 'app.whenReady().then(' + runProbe.toString() + ').catch(' + failed.toString() + ');';
setTimeout(() => failed(new Error('native window deadline')),18000);
const compiled = new Module(path.join(__dirname, 'main.js'), module);
compiled.filename = path.join(__dirname, 'main.js');
compiled.paths = Module._nodeModulePaths(__dirname);
try { compiled._compile(fs.readFileSync(compiled.filename, 'utf8') + '\n' + probe, compiled.filename); }
catch (error) { failed(error); }
