const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const { EventEmitter } = require('events');

function loadMain(responses = [], accelerateTimeout = false) {
    const handlers = new Map(), calls = [];
    const app = { setName() {}, setAppUserModelId() {}, setPath() {}, getPath: () => __dirname, getAppPath: () => __dirname, requestSingleInstanceLock: () => true, whenReady: () => new Promise(() => {}), on() {} };
    const spawn = (_, args) => {
        calls.push(args);
        const child = new EventEmitter(); child.stdout = new EventEmitter(); child.stderr = new EventEmitter();
        const response = args.includes('-J') ? responses.shift() || { code: 0, stdout: JSON.stringify({ title: 'fixture', duration: 120, is_live: false, url: 'https://example.com/fresh.mp4' }), stderr: '' } : { code: 0, stdout: 'version', stderr: '' };
        child.kill = () => child.emit('close', null);
        child.unref = () => {};
        child.stdout.destroy = child.stderr.destroy = () => {};
        if (!response.hang) queueMicrotask(() => { child.stdout.emit('data', response.stdout || ''); child.stderr.emit('data', response.stderr || ''); child.emit('close', response.code); });
        return child;
    };
    const nativeRequire = require;
    const runnerModule = { exports: {} };
    const testTimeout = (fn, ms) => setTimeout(fn, accelerateTimeout && ms === 45000 ? 5 : ms);
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'process_runner.js'), 'utf8'), { module: runnerModule, require: () => ({ spawn }), process: { platform: 'test' }, setTimeout: testTimeout, clearTimeout });
    const requireStub = name => name === './process_runner' ? runnerModule.exports
        : name === 'electron' ? { app, ipcMain: { on() {}, handle: (key, fn) => handlers.set(key, fn) }, protocol: { registerSchemesAsPrivileged() {} } }
        : name === 'child_process' ? { spawn }
        : name === './app_log' ? { createAppLogger: () => ({ write() {} }) }
        : nativeRequire(name);
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, 'main.js'), 'utf8'), { require: requireStub, __dirname, process: { ...process, on() {} }, console, URL, Buffer, setTimeout: (fn, ms) => setTimeout(fn, accelerateTimeout && ms === 45000 ? 5 : ms), clearTimeout, fetch });
    return { calls, invoke: (channel, input) => handlers.get(channel)({}, input) };
}

test('production recovery re-resolves on every player failure and ignores blind update requests', async () => {
    const main = loadMain();
    for (let i = 0; i < 3; i++) {
        const info = await main.invoke('recover-remote-playback', { url: 'https://www.twitch.tv/fixture', allowUpdate: true });
        assert.equal(info.stream_url, 'https://example.com/fresh.mp4');
    }
    assert.equal(main.calls.filter(args => args.includes('-J')).length, 3);
    assert.equal(main.calls.some(args => args.includes('-U')), false);
});

test('production extractor failure updates once only when its diagnostic justifies it', async () => {
    const main = loadMain([{ code: 1, stdout: '', stderr: 'Unable to extract fixture' }]);
    await main.invoke('recover-remote-playback', { url: 'https://www.twitch.tv/fixture' });
    assert.deepEqual(main.calls.map(args => args.includes('-J') ? '-J' : args[0]), ['-J', '--version', '-U', '--version', '-J']);
    const network = loadMain([{ code: 1, stdout: '', stderr: 'connection timed out' }]);
    await assert.rejects(network.invoke('recover-remote-playback', { url: 'https://www.twitch.tv/fixture' }), /timed out/);
    assert.equal(network.calls.length, 1);
});

test('production analysis passes generic launch source to yt-dlp and returns separate timestamp', async () => {
    const main = loadMain();
    const info = await main.invoke('fetch-stream-info', { url: 'https://example.com/video?id=1', timeSeconds: 95.25 });
    assert.equal(info.requested_start_seconds, 95.25);
    assert.equal(main.calls[0].at(-1), 'https://example.com/video?id=1');
    await assert.rejects(main.invoke('fetch-stream-info', { url: 'https://example.com/', timeSeconds: -1 }), /invalid launch/);
    const legacy = await main.invoke('fetch-stream-info', 'https://www.youtube.com/watch?v=fixture&t=1m35.25s');
    assert.equal(legacy.requested_start_seconds, 95.25);
    assert.equal(main.calls.at(-1).at(-1), 'https://www.youtube.com/watch?v=fixture');
});

test('hung production analysis kills its child, reports timeout, releases queue without updating', async () => {
    const main = loadMain([{ hang: true }], true);
    await assert.rejects(main.invoke('fetch-stream-info', 'https://example.com/video'), /timed out after 45000ms/);
    const info = await main.invoke('fetch-stream-info', 'https://example.com/video');
    assert.ok(info.stream_url);
    assert.equal(main.calls.some(args => args.includes('-U')), false);
});
