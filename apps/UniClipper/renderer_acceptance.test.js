const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const os = require('os');
const path = require('path');
const { spawnSync } = require('child_process');
const { FFMPEG } = require('./local_media');

test('built renderer: growing/expired HLS, seeking, compact status, bookmark and success-only restore', { timeout: 80000 }, () => {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'uniclipper-ui-test-'));
    try {
        const generate = spawnSync(FFMPEG, ['-hide_banner', '-loglevel', 'error', '-f', 'lavfi', '-i', 'testsrc2=s=160x90:r=10', '-t', '24', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-g', '10', '-sc_threshold', '0', '-f', 'hls', '-hls_time', '1', '-hls_list_size', '0', '-hls_segment_filename', path.join(dir, 'segment%d.ts'), path.join(dir, 'all.m3u8')], { windowsHide: true, encoding: 'utf8', timeout: 15000 });
        assert.equal(generate.status, 0, generate.stderr);
        const mp4 = spawnSync(FFMPEG, ['-hide_banner', '-loglevel', 'error', '-i', path.join(dir, 'all.m3u8'), '-c', 'copy', '-movflags', '+faststart', path.join(dir, 'video.mp4')], { windowsHide: true, encoding: 'utf8', timeout: 15000 });
        assert.equal(mp4.status, 0, mp4.stderr);
        const result = spawnSync(require('electron'), [path.join(__dirname, 'electron_ui_probe.js'), dir, '--disable-gpu'], { windowsHide: true, encoding: 'utf8', timeout: 75000, maxBuffer: 2 * 1024 * 1024, env: Object.fromEntries(Object.entries(process.env).filter(([key]) => key !== 'ELECTRON_RUN_AS_NODE')) });
        assert.equal(result.status, 0, result.stdout + '\n' + result.stderr);
        const receipt = JSON.parse(result.stdout.trim().split(/\r?\n/).at(-1));
        assert.equal(receipt.ok, true);
        console.log('Renderer acceptance: ' + JSON.stringify(receipt));
    } finally {
        assert.ok(dir.startsWith(path.join(os.tmpdir(), 'uniclipper-ui-test-')));
        fs.rmSync(dir, { recursive: true, force: true });
    }
});
