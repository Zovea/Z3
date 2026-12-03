const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { createAppLogger, sanitizeLogValue } = require('./app_log');

test('durable app logger records actionable error context and redacts secrets', () => {
    const tempDir = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-log-test-'));
    const logPath = path.join(tempDir, 'uniclipper-debug.log');
    try {
        const logger = createAppLogger(logPath);
        logger.write('ERROR', 'media-playback-error', {
            error: new Error('MEDIA_ERR_SRC_NOT_SUPPORTED'),
            currentSrc: 'clipmedia://local/C%3A%5CMedia%5Cclip.mp4',
            remoteUrl: 'https://example.com/video?id=private-value',
            authorization: 'Bearer secret'
        });

        const lines = fs.readFileSync(logPath, 'utf8').trim().split(/\r?\n/);
        const entry = JSON.parse(lines.at(-1));
        assert.strictEqual(entry.level, 'ERROR');
        assert.strictEqual(entry.event, 'media-playback-error');
        assert.strictEqual(entry.data.error.message, 'MEDIA_ERR_SRC_NOT_SUPPORTED');
        assert.strictEqual(entry.data.authorization, '[redacted]');
        assert.strictEqual(entry.data.remoteUrl, 'https://example.com/video');
        assert.match(entry.data.currentSrc, /^clipmedia:\/\/local\//);
    } finally {
        const expectedPrefix = path.join(os.tmpdir(), 'uniclipper-log-test-');
        assert.ok(tempDir.startsWith(expectedPrefix), `Refusing to remove unexpected log fixture path: ${tempDir}`);
        fs.rmSync(tempDir, { recursive: true, force: true });
    }
});

test('log sanitizer handles circular renderer payloads without crashing', () => {
    const payload = { message: 'failure' };
    payload.self = payload;
    assert.deepStrictEqual(sanitizeLogValue(payload), {
        message: 'failure',
        self: '[circular]'
    });
});
