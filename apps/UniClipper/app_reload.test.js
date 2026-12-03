const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const { EventEmitter } = require('events');
const os = require('os');

async function loadApp() {
    const handlers = new Map(), events = new EventEmitter(), ipcEvents = new EventEmitter(), windows = [];
    const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-routing-test-'));
    const receipt = { sends: [], restarts: [], quits: 0, stops: 0, dialogs: [] };
    let window;
    const app = { setName() {}, setAppUserModelId() {}, setPath() {}, getPath: name => name === 'userData' ? profile : __dirname,
        getAppPath: () => __dirname, requestSingleInstanceLock: () => true,
        whenReady: () => Promise.resolve(), on: (...args) => events.on(...args), relaunch: opts => receipt.restarts.push(opts), quit: () => receipt.quits++ };
    class FakeWindow extends EventEmitter {
        constructor() { super(); window = this; windows.push(this); this._contents = new EventEmitter(); this.sends = [];
            Object.assign(this.webContents, { send: (...args) => { receipt.sends.push(args); this.sends.push(args);
                if (args[0] === 'reload-snapshot-requested') ipcEvents.emit('reload-state-response', { sender: this.webContents }, args[1], this.snapshot || { url: '', range: null }); }, isLoading: () => false }); }
        loadFile() {} isDestroyed() { return !!this.destroyed; }
        get webContents() { if (this.destroyed) throw new Error('Object has been destroyed'); return this._contents; }
        isMinimized() { return !!this.minimized; } restore() { this.minimized = false; this.restored = true; }
        show() {} focus() { this.focused = (this.focused || 0) + 1; }
        close() { this.destroyed = true; this.emit('closed'); }
    }
    class FakeJobs {
        constructor() { this.jobs = {}; }
        createJob() { return { job_id: 'fixture' }; }
        updateJob() {}
    }
    const electron = { app, BrowserWindow: FakeWindow, ipcMain: { on: (...args) => ipcEvents.on(...args), handle: (name, fn) => handlers.set(name, fn) },
        dialog: { showSaveDialog: async parent => { receipt.dialogs.push(parent); return {}; }, showOpenDialog: async parent => { receipt.dialogs.push(parent); return { filePaths: [] }; } },
        Menu: { setApplicationMenu() {} }, protocol: { registerSchemesAsPrivileged() {}, handle() {} },
        session: { defaultSession: { flushStorageData() {}, webRequest: { onBeforeSendHeaders() {} } } } };
    const stub = name => name === 'electron' ? electron : name === './jobs' ? FakeJobs
        : name === './app_log' ? { createAppLogger: () => ({ write() {} }) }
        : name === './process_runner' ? { runProcess: () => new Promise(() => {}), stopRunningProcesses: async () => { receipt.stops++; } }
        : require(name);
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'main.js'), 'utf8'), {
        require: stub, __dirname, process: { ...process, argv: ['electron.exe', path.join(__dirname, 'main.js'), '--mute-audio', 'uniclipper://https%3A%2F%2Fexample.com', 'https://example.com/old', 'C:\\Videos\\old.mp4'], on() {} }, console, URL, Buffer, setTimeout, clearTimeout, fetch
    });
    await Promise.resolve();
    return { receipt, window, windows, profile, events, invoke: (name, data, sender = window.webContents) => handlers.get(name)({ sender }, data) };
}

test('production Ctrl+R shortcut works without menu, avoids repeats and unrelated keys', async () => {
    const app = await loadApp();
    let prevented = 0;
    const event = { preventDefault: () => prevented++ };
    for (const input of [ { key: 'r', control: false }, { key: 'x', control: true }, { key: 'r', control: true, alt: true }, { key: 'r', control: true, isAutoRepeat: true } ]) {
        app.window.webContents.emit('before-input-event', event, { type: 'keyDown', ...input });
    }
    assert.equal(prevented, 0);
    app.window.webContents.emit('before-input-event', event, { type: 'keyDown', key: 'R', control: true });
    assert.equal(prevented, 1);
    assert.ok(app.receipt.sends.some(args => args[0] === 'reload-app-requested'));
});

test('production reload cleans up extractors, preserves entrypoint and removes stale launch URLs', async () => {
    const app = await loadApp();
    await assert.rejects(app.invoke('reload-app', null, {}), /unknown window/);
    await app.invoke('reload-app', { url: 'https://example.com/old', range: { start: 3, end: 8 } });
    await app.invoke('reload-app');
    assert.equal(app.receipt.stops, 1);
    assert.equal(app.receipt.quits, 1);
    assert.deepEqual(Array.from(app.receipt.restarts[0].args), [path.join(__dirname, 'main.js'), '--mute-audio']);
    assert.deepEqual(JSON.parse(fs.readFileSync(path.join(app.profile, 'reload-windows.json'))), [{ url: 'https://example.com/old', range: { start: 3, end: 8 } }]);
});

test('launches reuse only their own source, keep pending timestamps per window and restore minimized windows', async () => {
    const app = await loadApp();
    const launch = input => app.events.emit('open-url', { preventDefault() {} }, input);
    const yt = time => 'uniclipper://launch?url=' + encodeURIComponent('https://www.youtube.com/watch?v=fixture') + '&time=' + time;
    launch(yt(12));
    const youtube = app.windows.at(-1);
    launch('https://example.com/other');
    const other = app.windows.at(-1);
    launch(yt(18));
    assert.equal(app.windows.length, 3);
    assert.equal((await app.invoke('check-pending-url', null, youtube.webContents)).timeSeconds, 18);
    assert.equal((await app.invoke('check-pending-url', null, other.webContents)).url, 'https://example.com/other');
    youtube.minimized = true;
    launch(yt(22));
    assert.equal(youtube.restored, true);
    assert.equal(youtube.sends.at(-1)[1].timeSeconds, 22);
    assert.equal(other.sends.length, 0);
    await app.invoke('show-save-dialog', {}, other.webContents);
    await app.invoke('show-open-dialog', {}, youtube.webContents);
    assert.equal(app.receipt.dialogs[0], other);
    assert.equal(app.receipt.dialogs[1], youtube);
    youtube.close(); launch(yt(25));
    assert.equal(app.windows.length, 4);
    assert.equal((await app.invoke('check-pending-url', null, app.windows.at(-1).webContents)).timeSeconds, 25);
});

test('reload from any window snapshots every window and refuses a busy save dialog', async () => {
    const app = await loadApp();
    app.events.emit('open-url', { preventDefault() {} }, 'https://example.com/new');
    app.window.snapshot = { url: 'https://example.com/old', range: { start: 3, end: 8 }, busy: true };
    const newest = app.windows.at(-1);
    await assert.rejects(app.invoke('reload-app', { url: 'https://example.com/new' }, newest.webContents), /Finish the current clip/);
    assert.equal(app.receipt.quits, 0);
    app.window.snapshot.busy = false;
    await app.invoke('reload-app', { url: 'https://example.com/new', range: { start: 14, end: 20 } }, newest.webContents);
    const states = JSON.parse(fs.readFileSync(path.join(app.profile, 'reload-windows.json')));
    assert.equal(states.length, 2);
    assert.deepEqual(states.map(state => state.range), [{ start: 3, end: 8 }, { start: 14, end: 20 }]);
});

test('production reload refuses to interrupt an active clip', async () => {
    const app = await loadApp();
    void app.invoke('process-clip', { url: 'https://example.com/video', start: '0', end: '10', outputPath: 'C:\\Videos\\fixture.mp4' });
    await assert.rejects(app.invoke('reload-app'), /Finish the current clip/);
    assert.equal(app.receipt.restarts.length, 0);
    assert.equal(app.receipt.stops, 0);
});
