const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const vm = require('vm');
const { EventEmitter } = require('events');
const { runProcess } = require('./process_runner');

test('reload cleanup settles in-flight extraction and blocks new executable work', async () => {
    const child = new EventEmitter();
    child.stdout = new EventEmitter(); child.stderr = new EventEmitter();
    child.kill = child.stdout.destroy = child.stderr.destroy = child.unref = () => {};
    const loaded = { exports: {} };
    vm.runInNewContext(fs.readFileSync(require.resolve('./process_runner'), 'utf8'), {
        module: loaded, require: () => ({ spawn: () => child }), process: { platform: 'test' }, setTimeout, clearTimeout
    });
    const extraction = loaded.exports.runProcess('fixture', []);
    await loaded.exports.stopRunningProcesses();
    assert.match((await extraction).stderr, /cancelled for app reload/);
    await assert.rejects(loaded.exports.runProcess('fixture', []), /App is reloading/);
});

test('timeout settles even when a killed child never closes its inherited pipes', async () => {
    const child = new EventEmitter();
    child.stdout = new EventEmitter(); child.stderr = new EventEmitter();
    let killed = false;
    child.kill = () => { killed = true; };
    child.stdout.destroy = child.stderr.destroy = child.unref = () => {};
    const loaded = { exports: {} };
    vm.runInNewContext(fs.readFileSync(require.resolve('./process_runner'), 'utf8'), {
        module: loaded, require: () => ({ spawn: () => child }), process: { platform: 'test' }, setTimeout, clearTimeout
    });
    const result = await loaded.exports.runProcess('fixture', [], { timeoutMs: 10 });
    assert.equal(killed, true);
    assert.equal(result.code, null);
    assert.match(result.stderr, /timed out after 10ms/);
});

test('Windows timeout terminates real parent and worker processes that share stdout', { skip: process.platform !== 'win32', timeout: 10000 }, async () => {
    const script = `const { spawn } = require('child_process');
        const worker = spawn(process.execPath, ['-e', 'setInterval(() => {}, 1000)'], { stdio: ['ignore', process.stdout, process.stderr], windowsHide: true });
        console.log(JSON.stringify({ parent: process.pid, worker: worker.pid }));
        setInterval(() => {}, 1000);`;
    const result = await runProcess(process.execPath, ['-e', script], { timeoutMs: 1500 });
    const ids = JSON.parse(result.stdout.trim());
    try {
        assert.match(result.stderr, /timed out after 1500ms/);
        for (const pid of Object.values(ids)) assert.throws(() => process.kill(pid, 0), { code: 'ESRCH' });
        const next = await runProcess(process.execPath, ['-e', 'console.log("next extraction")'], { timeoutMs: 3000 });
        assert.equal(next.code, 0);
        assert.equal(next.stdout.trim(), 'next extraction');
    } finally {
        for (const pid of Object.values(ids)) { try { process.kill(pid); } catch (_) {} }
    }
});
