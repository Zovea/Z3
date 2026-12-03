const test = require('node:test');
const assert = require('node:assert/strict');
const { createYtDlpRunner } = require('./yt_dlp_runner');

test('update waits for active extraction, coalesces callers, and blocks all executable reads', async () => {
    const calls = [];
    let release;
    const gate = new Promise(resolve => { release = resolve; });
    const runner = createYtDlpRunner(async (_, args) => {
        calls.push(args.join(' '));
        if (args[0] === '-J') await gate;
        return { code: 0, stdout: 'version', stderr: '' };
    }, 'yt-dlp');
    const extraction = runner.run(['-J', 'source']);
    await Promise.resolve();
    const update = runner.update();
    assert.equal(update, runner.update());
    const version = runner.run(['--version']);
    assert.deepEqual(calls, ['-J source']);
    release();
    await Promise.all([extraction, update, version]);
    assert.deepEqual(calls, ['-J source', '--version', '-U', '--version', '--version']);
});

test('failed update releases queue and lock for later extraction and retry', async () => {
    let failures = 1;
    const runner = createYtDlpRunner(async (_, args) => ({ code: args[0] === '-U' && failures-- > 0 ? 1 : 0, stdout: 'version', stderr: '' }), 'yt-dlp');
    await assert.rejects(runner.update(), /Update failed/);
    assert.equal((await runner.run(['-J'])).code, 0);
    assert.equal((await runner.update()).newVersion, 'version');
});
