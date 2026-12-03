const test = require('node:test');
const assert = require('node:assert');
const path = require('path');
const {
    isAllowedForwardedUrl,
    parseYouTubeTimeToken,
    getYouTubeLaunchContext,
    normalizeLaunchMetadata,
    decodeProtocolPayload,
    parseLaunchInput,
    getDirectRegistrationCommand,
    getDirectRegistrationIcon,
    config
} = require('./launch_input');

test('shared extension config integrity', () => {
    assert.strictEqual(config.protocol, 'uniclipper');
    assert.strictEqual(config.protocolName, 'UniClipper Protocol');
    assert.strictEqual(config.verbKey, 'UniClipper');
    assert.strictEqual(config.verbLabel, 'Open with UniClipper');
    assert.strictEqual(config.videoVerbLabel, 'Open with UniClipper');
    assert.strictEqual(config.audioVerbLabel, 'Open with UniClipper');

    const expectedVideoExts = ['.mp4', '.mkv', '.webm', '.mov', '.avi', '.m4v', '.flv'];
    const expectedAudioExts = ['.mp3', '.m4a', '.wav', '.flac', '.aac', '.ogg', '.opus'];
    const expectedExts = [...expectedVideoExts, ...expectedAudioExts];

    assert.deepStrictEqual(config.videoExtensions, expectedVideoExts);
    assert.deepStrictEqual(config.audioExtensions, expectedAudioExts);
    assert.deepStrictEqual(config.mediaExtensions, expectedExts);
});


test('encoded protocol payloads', () => {
    const encodedUrl = 'uniclipper://https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3DdQw4w9WgXcQ';
    const decodedUrl = decodeProtocolPayload(encodedUrl);
    assert.strictEqual(decodedUrl, 'https://www.youtube.com/watch?v=dQw4w9WgXcQ');

    const encodedPath = 'uniclipper://C%3A%5CVideos%5CSample.mp4';
    const decodedPath = decodeProtocolPayload(encodedPath);
    assert.strictEqual(decodedPath, 'C:\\Videos\\Sample.mp4');

    const rawUrl = 'uniclipper://https://example.com/stream.m3u8';
    const decodedRawUrl = decodeProtocolPayload(rawUrl);
    assert.strictEqual(decodedRawUrl, 'https://example.com/stream.m3u8');
});

test('Windows ShellExecute protocol payload keeps encoded query and wins over incidental URL argv', () => {
    const shellArg = 'uniclipper://https%3A%2F%2Fwww.youtube.com%2Fwatch%3Fv%3DdQw4w9WgXcQ%26t%3D95s/';
    const expected = 'https://www.youtube.com/watch?v=dQw4w9WgXcQ&t=95s';
    assert.strictEqual(decodeProtocolPayload(shellArg), expected);
    assert.strictEqual(parseLaunchInput([
        'C:\\Electron\\electron.exe',
        'https://www.youtube.com/watch',
        shellArg
    ], { projectRoot: 'D:\\Work Folder\\Uni Clipper' }), expected);
});

test('YouTube bookmark timestamps normalize to a clean source plus seconds', () => {
    assert.strictEqual(parseYouTubeTimeToken('95'), 95);
    assert.strictEqual(parseYouTubeTimeToken('1m35s'), 95);
    assert.strictEqual(parseYouTubeTimeToken('1h2m3s'), 3723);
    assert.strictEqual(parseYouTubeTimeToken('junk'), null);

    const ctx = getYouTubeLaunchContext('https://www.youtube.com/watch?v=abc123&t=1m35s&list=PL1');
    assert.deepStrictEqual(ctx, {
        sourceUrl: 'https://www.youtube.com/watch?v=abc123&list=PL1',
        sourceKey: 'https://www.youtube.com/watch?v=abc123&list=PL1',
        requestedTimeSeconds: 95
    });
    assert.strictEqual(getYouTubeLaunchContext('https://example.com/watch?t=95'), null);
});

test('actual analysis boundary preserves URL timestamps and explicit bookmark precedence', () => {
    const source = 'https://www.youtube.com/watch?v=fixture';
    for (const suffix of ['&t=95.25', '&start=95.25', '#t=1m35.25s']) {
        assert.deepStrictEqual(normalizeLaunchMetadata(source + suffix), { url: source, timeSeconds: 95.25 });
    }
    assert.deepStrictEqual(normalizeLaunchMetadata({ url: source + '&t=95', timeSeconds: 0 }), { url: source, timeSeconds: 0 });
    assert.deepStrictEqual(normalizeLaunchMetadata(source), { url: source, timeSeconds: null });
    const generic = 'https://example.com/video?t=95';
    assert.deepStrictEqual(normalizeLaunchMetadata(generic), { url: generic, timeSeconds: null });
    assert.strictEqual(parseYouTubeTimeToken('9'.repeat(400)), null);
});

test('protocol argv rejects a cmd-mangled URL and accepts the original encoded URL', () => {
    const root = 'D:\\Work Folder\\Uni Clipper';
    const executable = path.join(root, 'node_modules', 'electron', 'dist', 'electron.exe');
    const mainScript = path.join(root, 'main.js');
    const options = { isPackaged: false, projectRoot: root };
    const validUrl = 'https://x.com/Joeythebigboss/status/2102749793491857515/';
    const validProtocolArg = 'uniclipper://https%3A%2F%2Fx.com%2FJoeythebigboss%2Fstatus%2F2102749793491857515%2F';
    const mangledProtocolArg = 'uniclipper://httpsAFFx.comFJoeythebigbossFstatusF2102749793491857515F';

    assert.strictEqual(parseLaunchInput([executable, mainScript, validProtocolArg], options), validUrl);
    assert.strictEqual(parseLaunchInput([executable, mainScript, mangledProtocolArg], options), null);
});

test('drive-letter input validation', () => {
    assert.strictEqual(isAllowedForwardedUrl('C:\\Videos\\test.mp4'), true);
    assert.strictEqual(isAllowedForwardedUrl('D:/Media/song.mp3'), true);
    assert.strictEqual(isAllowedForwardedUrl('file:///C:/Videos/test.mp4'), true);
});

test('rejected javascript, relative, and UNC inputs', () => {
    assert.strictEqual(isAllowedForwardedUrl('javascript:alert(1)'), false);
    assert.strictEqual(decodeProtocolPayload('uniclipper://javascript:alert(1)'), null);

    assert.strictEqual(isAllowedForwardedUrl('relative/path/video.mp4'), false);
    assert.strictEqual(decodeProtocolPayload('uniclipper://relative/path/video.mp4'), null);

    assert.strictEqual(isAllowedForwardedUrl('\\\\server\\share\\video.mp4'), false);
    assert.strictEqual(isAllowedForwardedUrl('//server/share/video.mp4'), false);
    assert.strictEqual(decodeProtocolPayload('uniclipper://\\\\server\\share\\video.mp4'), null);
    assert.strictEqual(decodeProtocolPayload('uniclipper:////server/share/video.mp4'), null);
});

test('defaultApp argv offset parsing', () => {
    const argv = [
        'C:\\Electron\\electron.exe',
        'D:\\Work Folder\\Uni Clipper',
        'uniclipper://https%3A%2F%2Fexample.com%2Fvideo.mp4'
    ];
    const parsed = parseLaunchInput(argv, {
        isPackaged: false,
        projectRoot: 'D:\\Work Folder\\Uni Clipper'
    });
    assert.strictEqual(parsed, 'https://example.com/video.mp4');
});

test('defaultApp prefers media file over project root', () => {
    const root = 'D:\\Work Folder\\Uni Clipper';
    const video = 'D:\\Media\\sample clip.mp4';
    const argv = [
        path.join(root, 'node_modules', 'electron', 'dist', 'electron.exe'),
        root,
        video
    ];
    const parsed = parseLaunchInput(argv, { isPackaged: false, projectRoot: root });
    assert.strictEqual(parsed, video);
    // Even if packaged flag is wrong, must not return the project folder
    const wrongFlag = parseLaunchInput(argv, { isPackaged: true, projectRoot: root });
    assert.strictEqual(wrongFlag, video);
});

test('project root alone is not a launch payload', () => {
    const root = 'D:\\Work Folder\\Uni Clipper';
    const argv = [
        path.join(root, 'node_modules', 'electron', 'dist', 'electron.exe'),
        root
    ];
    assert.strictEqual(parseLaunchInput(argv, { isPackaged: false, projectRoot: root }), null);
    assert.strictEqual(parseLaunchInput(argv, true), null);
});

test('packaged argv parsing', () => {
    const argv = [
        'C:\\Program Files\\ElectronClipper\\ElectronClipper.exe',
        'uniclipper://C%3A%5CMovies%5Cclip.mp4'
    ];
    const parsed = parseLaunchInput(argv, true);
    assert.strictEqual(parsed, 'C:\\Movies\\clip.mp4');
});

test('ignored Chromium switches', () => {
    const argv = [
        'C:\\Electron\\electron.exe',
        'D:\\Work Folder\\Uni Clipper',
        '--inspect=9229',
        '--no-sandbox',
        '-psn_0_12345',
        'C:\\Videos\\movie.mkv'
    ];
    const parsed = parseLaunchInput(argv, {
        isPackaged: false,
        projectRoot: 'D:\\Work Folder\\Uni Clipper'
    });
    assert.strictEqual(parsed, 'C:\\Videos\\movie.mkv');
});

test('byte-exact direct registration command for root with spaces', () => {
    const spaceRoot = 'D:\\Work Folder\\Uni Clipper';
    const command = getDirectRegistrationCommand(spaceRoot);
    const icon = getDirectRegistrationIcon(spaceRoot);

    const expectedCommand = '"D:\\Work Folder\\Uni Clipper\\node_modules\\electron\\dist\\electron.exe" "D:\\Work Folder\\Uni Clipper\\main.js" "%1"';
    const expectedIcon = '"D:\\Work Folder\\Uni Clipper\\node_modules\\electron\\dist\\electron.exe",0';

    assert.strictEqual(command, expectedCommand);
    assert.strictEqual(icon, expectedIcon);
});

test('Internet Shortcut .url file parsing and launch input resolution', () => {
    const fs = require('fs');
    const os = require('os');
    const tempUrlFile = path.join(os.tmpdir(), `test_shortcut_${Date.now()}.url`);
    fs.writeFileSync(tempUrlFile, '[InternetShortcut]\r\nURL=https://www.youtube.com/watch?v=dQw4w9WgXcQ\r\n');

    try {
        const { parseUrlShortcutFile } = require('./launch_input');
        const extracted = parseUrlShortcutFile(tempUrlFile);
        assert.strictEqual(extracted, 'https://www.youtube.com/watch?v=dQw4w9WgXcQ');

        const argv = [
            'C:\\Electron\\electron.exe',
            'D:\\Work Folder\\Uni Clipper',
            tempUrlFile
        ];
        const parsed = parseLaunchInput(argv, { isPackaged: false, projectRoot: 'D:\\Work Folder\\Uni Clipper' });
        assert.strictEqual(parsed, 'https://www.youtube.com/watch?v=dQw4w9WgXcQ');
    } finally {
        try { fs.unlinkSync(tempUrlFile); } catch (_) {}
    }
});
