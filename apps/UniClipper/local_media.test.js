const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const os = require('os');
const {
    CLIP_MEDIA_SCHEME,
    toClipMediaUrl,
    fromClipMediaUrl,
    normalizeLocalPath,
    isLocalSource,
    isAllowedShellPath,
    parseRangeHeader,
    handleLocalMediaRequest,
    getMediaKind,
    assertMediaOutput,
    executeLocalClipTask,
    FFPROBE,
    runProcess
} = require('./local_media');

// A 10-second test video made with the bundled ffmpeg, so the tests need no personal file.
const SAMPLE_VIDEO = path.join(os.tmpdir(), 'uniclipper-test-sample.mp4');
if (!fs.existsSync(SAMPLE_VIDEO)) {
    const partial = `${SAMPLE_VIDEO}.${process.pid}.mp4`;
    const made = require('child_process').spawnSync(path.join(__dirname, 'bin', 'ffmpeg.exe'), ['-y', '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=30', '-f', 'lavfi', '-i', 'sine=frequency=440', '-t', '10', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-c:a', 'aac', partial], { windowsHide: true, encoding: 'utf8' });
    if (made.status !== 0) throw new Error(`could not make the test video with bin\\ffmpeg.exe: ${made.stderr || made.error}`);
    fs.renameSync(partial, SAMPLE_VIDEO);
}

function readFileSlice(filePath, start, length) {
    const buffer = Buffer.alloc(length);
    const fd = fs.openSync(filePath, 'r');
    try {
        const bytesRead = fs.readSync(fd, buffer, 0, length, start);
        return buffer.subarray(0, bytesRead);
    } finally {
        fs.closeSync(fd);
    }
}

test('1. encoded local path roundtrip and normalization', () => {
    const rawPath = 'C:\\Users\\friend\\Videos\\2026-08-10 23-48-44.mp4';
    const clipUrl = toClipMediaUrl(rawPath);
    assert.strictEqual(clipUrl, 'clipmedia://local/C%3A%5CUsers%5Cfriend%5CVideos%5C2026-08-10%2023-48-44.mp4');

    const decoded = fromClipMediaUrl(clipUrl);
    assert.strictEqual(path.normalize(decoded), path.normalize(rawPath));

    const normalized = normalizeLocalPath(clipUrl);
    assert.strictEqual(path.normalize(normalized), path.normalize(rawPath));

    assert.strictEqual(isLocalSource(clipUrl), true);
    assert.strictEqual(isLocalSource(rawPath), true);

    // The handler continues to understand URLs produced by the broken version,
    // including Chromium's canonical clipmedia://c/... request form.
    assert.strictEqual(
        path.normalize(fromClipMediaUrl('clipmedia://c/Users/friend/Videos/2026-08-10%2023-48-44.mp4')),
        path.normalize(rawPath)
    );
    assert.strictEqual(getMediaKind(rawPath), 'video');
    assert.strictEqual(getMediaKind('C:\\Music\\track.mp3'), 'audio');
});

test('2. missing and forbidden path responses', async () => {
    // Missing file -> 404
    const missingUrl = 'clipmedia:///C:/non_existent_file_99999.mp4';
    const res404 = await handleLocalMediaRequest(missingUrl);
    assert.strictEqual(res404.status, 404);

    // Relative/invalid drive path -> 400 or 403
    const forbiddenUrl = 'clipmedia:///relative/path/video.mp4';
    const resForbidden = await handleLocalMediaRequest(forbiddenUrl);
    assert.ok(resForbidden.status === 403 || resForbidden.status === 400, `Expected 403 or 400, got ${resForbidden.status}`);

    // A real media file is still forbidden until the main process has explicitly allowed it.
    if (fs.existsSync(SAMPLE_VIDEO)) {
        const resNotAllowed = await handleLocalMediaRequest(toClipMediaUrl(SAMPLE_VIDEO), undefined, new Set());
        assert.strictEqual(resNotAllowed.status, 403);
    }

    // The protocol never serves non-media files, even when their path is allowlisted.
    const nonMediaPath = path.join(os.tmpdir(), `uniclipper-non-media-${process.pid}-${Date.now()}.txt`);
    fs.writeFileSync(nonMediaPath, 'not media');
    try {
        const allowed = new Set([path.normalize(path.resolve(nonMediaPath))]);
        const resNonMedia = await handleLocalMediaRequest(toClipMediaUrl(nonMediaPath), undefined, allowed);
        assert.strictEqual(resNonMedia.status, 403);
    } finally {
        fs.rmSync(nonMediaPath, { force: true });
    }
});

test('3. full response for sample media file (200 OK)', async () => {
    assert.ok(fs.existsSync(SAMPLE_VIDEO), 'Sample video file must exist for test');
    const stat = fs.statSync(SAMPLE_VIDEO);
    const clipUrl = toClipMediaUrl(SAMPLE_VIDEO);

    const allowed = new Set([path.normalize(path.resolve(SAMPLE_VIDEO))]);
    const response = await handleLocalMediaRequest(clipUrl, undefined, allowed);
    assert.strictEqual(response.status, 200);
    assert.strictEqual(response.headers.get('content-type'), 'video/mp4');
    assert.strictEqual(response.headers.get('content-length'), String(stat.size));
    assert.strictEqual(response.headers.get('accept-ranges'), 'bytes');

    // Read initial chunk from body stream
    const reader = response.body.getReader();
    const { value, done } = await reader.read();
    assert.strictEqual(done, false);
    assert.ok(value.length > 0);
    await reader.cancel();
});

test('4. byte range & seek response (206 Partial Content & 416 Range Not Satisfiable)', async () => {
    assert.ok(fs.existsSync(SAMPLE_VIDEO), 'Sample video file must exist for test');
    const stat = fs.statSync(SAMPLE_VIDEO);
    const clipUrl = toClipMediaUrl(SAMPLE_VIDEO);

    // Initial Range request: bytes=0-1023
    const allowed = new Set([path.normalize(path.resolve(SAMPLE_VIDEO))]);
    const res206 = await handleLocalMediaRequest(clipUrl, { range: 'bytes=0-1023' }, allowed);
    assert.strictEqual(res206.status, 206);
    assert.strictEqual(res206.headers.get('content-type'), 'video/mp4');
    assert.strictEqual(res206.headers.get('content-length'), '1024');
    assert.strictEqual(res206.headers.get('content-range'), `bytes 0-1023/${stat.size}`);
    assert.strictEqual(res206.headers.get('accept-ranges'), 'bytes');

    const reader1 = res206.body.getReader();
    let readBytes = Buffer.alloc(0);
    while (true) {
        const { value, done } = await reader1.read();
        if (done) break;
        readBytes = Buffer.concat([readBytes, Buffer.from(value)]);
    }
    assert.strictEqual(readBytes.length, 1024);

    // Verify streamed bytes match file slice at offset 0
    const expectedSlice0 = readFileSlice(SAMPLE_VIDEO, 0, 1024);
    assert.deepStrictEqual(readBytes, expectedSlice0);

    // Seek Range request: bytes=10000-19999
    const resSeek = await handleLocalMediaRequest(clipUrl, { range: 'bytes=10000-19999' }, allowed);
    assert.strictEqual(resSeek.status, 206);
    assert.strictEqual(resSeek.headers.get('content-length'), '10000');
    assert.strictEqual(resSeek.headers.get('content-range'), `bytes 10000-19999/${stat.size}`);

    const reader2 = resSeek.body.getReader();
    let seekBytes = Buffer.alloc(0);
    while (true) {
        const { value, done } = await reader2.read();
        if (done) break;
        seekBytes = Buffer.concat([seekBytes, Buffer.from(value)]);
    }
    assert.strictEqual(seekBytes.length, 10000);

    const expectedSlice10k = readFileSlice(SAMPLE_VIDEO, 10000, 10000);
    assert.deepStrictEqual(seekBytes, expectedSlice10k);

    // Out of bounds Range request -> 416 Range Not Satisfiable
    const res416 = await handleLocalMediaRequest(clipUrl, { range: `bytes=${stat.size + 1000}-` }, allowed);
    assert.strictEqual(res416.status, 416);
    assert.strictEqual(res416.headers.get('content-range'), `bytes */${stat.size}`);
});

test('5. real fractional-boundary clip from sample video via production clipping code', async () => {
    assert.ok(fs.existsSync(SAMPLE_VIDEO), 'Sample video file must exist for test');
    const tempOutput = path.join(os.tmpdir(), `test-clip-${Date.now()}-${Math.random().toString(36).slice(2)}.mp4`);

    try {
        const result = await executeLocalClipTask({
            url: SAMPLE_VIDEO,
            start: '00:00:00.125',
            end: '00:00:01.375',
            outputPath: tempOutput,
            isAudio: false
        });

        assert.strictEqual(result, 'Clip created successfully!');
        assert.ok(fs.existsSync(tempOutput), 'Temp output file must exist');

        // Verify with production assertMediaOutput
        await assertMediaOutput(tempOutput, { isAudio: false, expectedDuration: 1.25 });

        // Explicit ffprobe verification check
        const probe = await runProcess(FFPROBE, [
            '-v', 'error',
            '-print_format', 'json',
            '-show_format',
            '-show_streams',
            tempOutput
        ]);
        assert.strictEqual(probe.code, 0, 'ffprobe on clipped output must succeed');
        const json = JSON.parse(probe.stdout);
        assert.ok(Array.isArray(json.streams) && json.streams.length > 0, 'Clipped video must contain streams');
        const duration = parseFloat(json.format?.duration || 0);
        assert.ok(Math.abs(duration - 1.25) <= 0.25, `Clip duration should be within 0.25s of 1.25s, got ${duration}`);
    } finally {
        // Clean up only the exact temp output file
        if (fs.existsSync(tempOutput)) {
            fs.rmSync(tempOutput, { force: true });
        }
    }
});

test('6. packaged runtime includes every main-process module', () => {
    const packageJson = JSON.parse(fs.readFileSync(path.join(__dirname, 'package.json'), 'utf8'));
    const packagedFiles = new Set(packageJson.build?.files || []);
    for (const required of ['main.js', 'preload.js', 'jobs.js', 'launch_input.js', 'local_media.js', 'media_policy.js', 'app_log.js', 'uniclipper.config.json']) {
        assert.ok(packagedFiles.has(required), `Packaged runtime is missing ${required}`);
    }
});

test('7. case-insensitive drive letter path matching for Windows in allowedMediaPaths', async () => {
    assert.ok(fs.existsSync(SAMPLE_VIDEO), 'Sample video file must exist for test');
    const upperPath = SAMPLE_VIDEO.toUpperCase();
    const lowerPath = SAMPLE_VIDEO.toLowerCase();

    const allowed = new Set([upperPath]);
    const clipUrlLower = toClipMediaUrl(lowerPath);
    const res = await handleLocalMediaRequest(clipUrlLower, undefined, allowed);
    assert.strictEqual(res.status, 200, 'Case-insensitive drive path must be allowed');
});

