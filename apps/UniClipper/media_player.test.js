const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');
const { FFMPEG, assertMediaOutput, executeLocalClipTask } = require('./local_media');

const PROJECT_ROOT = __dirname;
const ELECTRON = require('electron');
const PROBE = path.join(PROJECT_ROOT, 'electron_media_probe.js');
const FIXTURE_DIR = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-player-test-'));
const MP4_FIXTURE = path.join(FIXTURE_DIR, 'video with spaces.mp4');
const MP3_FIXTURE = path.join(FIXTURE_DIR, 'audio with spaces.mp3');

function run(exe, args) {
    const result = spawnSync(exe, args, {
        cwd: PROJECT_ROOT,
        encoding: 'utf8',
        timeout: 30000,
        windowsHide: true,
        maxBuffer: 4 * 1024 * 1024,
        env: Object.fromEntries(Object.entries(process.env).filter(([key]) => key !== 'ELECTRON_RUN_AS_NODE'))
    });
    if (result.error) throw result.error;
    return result;
}

function createFixtures() {
    const video = run(FFMPEG, [
        '-hide_banner', '-loglevel', 'error',
        '-f', 'lavfi', '-i', 'color=c=black:s=320x180:r=30',
        '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000',
        '-t', '1', '-c:v', 'libx264', '-pix_fmt', 'yuv420p',
        '-c:a', 'aac', '-movflags', '+faststart', '-y', MP4_FIXTURE
    ]);
    assert.strictEqual(video.status, 0, `MP4 fixture creation failed: ${video.stderr}`);

    const audio = run(FFMPEG, [
        '-hide_banner', '-loglevel', 'error',
        '-f', 'lavfi', '-i', 'sine=frequency=880:sample_rate=48000',
        '-t', '1', '-c:a', 'libmp3lame', '-q:a', '2', '-y', MP3_FIXTURE
    ]);
    assert.strictEqual(audio.status, 0, `MP3 fixture creation failed: ${audio.stderr}`);
}

function probeMedia(mediaPath, elementTag) {
    const result = run(ELECTRON, [PROBE, PROJECT_ROOT, mediaPath, elementTag, '--disable-gpu']);
    const lines = String(result.stdout || '').trim().split(/\r?\n/).filter(Boolean);
    const receipt = lines.length ? JSON.parse(lines.at(-1)) : null;
    assert.strictEqual(result.status, 0, `Electron media probe failed: ${result.stderr}\n${result.stdout}`);
    assert.ok(receipt?.ok, `Chromium did not load media metadata: ${JSON.stringify(receipt)}`);
    assert.strictEqual(receipt.event, 'loadedmetadata');
    assert.match(receipt.currentSrc, /^clipmedia:\/\/local\//);
    assert.ok(receipt.duration > 0);
    return receipt;
}

test.before(createFixtures);

test.after(() => {
    const expectedPrefix = path.join(os.tmpdir(), 'uniclipper-player-test-');
    assert.ok(FIXTURE_DIR.startsWith(expectedPrefix), `Refusing to remove unexpected fixture path: ${FIXTURE_DIR}`);
    fs.rmSync(FIXTURE_DIR, { recursive: true, force: true });
});

test('Chromium loads a real local MP4 through the production clipmedia handler', () => {
    const receipt = probeMedia(MP4_FIXTURE, 'video');
    assert.strictEqual(receipt.videoWidth, 320);
    assert.strictEqual(receipt.videoHeight, 180);
});

test('Chromium loads a real local MP3 through the same player and production clipmedia handler', () => {
    const receipt = probeMedia(MP3_FIXTURE, 'video');
    assert.strictEqual(receipt.videoWidth, 0);
    assert.strictEqual(receipt.videoHeight, 0);
});

test('production clipping code trims a real local MP3 to a verified MP3 output', async () => {
    const output = path.join(FIXTURE_DIR, 'trimmed audio.mp3');
    const result = await executeLocalClipTask({
        url: MP3_FIXTURE,
        start: '00:00:00.125',
        end: '00:00:00.875',
        outputPath: output,
        isAudio: true
    });
    assert.strictEqual(result, 'Clip created successfully!');
    await assertMediaOutput(output, { isAudio: true, expectedDuration: 0.75 });
});
