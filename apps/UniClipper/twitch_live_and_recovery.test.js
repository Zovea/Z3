const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const ts = require('typescript');

const { selectPreviewStream } = require('./media_policy');
const { parseYouTubeTimeToken, getYouTubeLaunchContext, decodeProtocolPayload } = require('./launch_input');

function loadTimelinePolicy() {
    const filePath = path.join(__dirname, 'src', 'timeline_policy.ts');
    const source = fs.readFileSync(filePath, 'utf8');
    const javascript = ts.transpileModule(source, {
        compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2020 }
    }).outputText;
    const module = { exports: {} };
    const evaluate = new Function('exports', 'module', 'require', '__filename', '__dirname', javascript);
    evaluate(module.exports, module, require, filePath, path.dirname(filePath));
    return module.exports;
}

const {
    getMediaBounds,
    syncMediaTimelineState,
    calculateResumePosition,
    applyResumeSeek,
    loadSavedClipRange,
    saveSuccessfulClipRange,
    resolveInitialRange
} = loadTimelinePolicy();

test('Twitch live stream detection and HLS selection via media_policy', () => {
    const twitchLiveJson = {
        title: 'Twitch Streamer Live Gaming',
        duration: 0,
        live_status: 'is_live',
        formats: [
            { format_id: 'audio_only', protocol: 'm3u8_native', vcodec: 'none', url: 'https://video-weaver.sfo01.hls.ttvnw.net/v1/playlist/audio.m3u8', tbr: 160 },
            { format_id: '160p', protocol: 'm3u8_native', vcodec: 'avc1.4D401F', url: 'https://video-weaver.sfo01.hls.ttvnw.net/v1/playlist/160p.m3u8', tbr: 230 },
            { format_id: '720p60', protocol: 'm3u8_native', vcodec: 'avc1.4D401F', url: 'https://video-weaver.sfo01.hls.ttvnw.net/v1/playlist/720p60.m3u8', tbr: 3200 },
            { format_id: '1080p60', protocol: 'm3u8_native', vcodec: 'avc1.64002A', url: 'https://video-weaver.sfo01.hls.ttvnw.net/v1/playlist/1080p60.m3u8', tbr: 6500 }
        ]
    };

    const res = selectPreviewStream(twitchLiveJson);
    assert.equal(res.title, 'Twitch Streamer Live Gaming');
    assert.equal(res.stream_url, 'https://video-weaver.sfo01.hls.ttvnw.net/v1/playlist/1080p60.m3u8');
    assert.equal(res.is_hls, true);
    assert.equal(res.is_live, true);
});

test('Twitch VOD stream marks is_live as false and selects highest TBR HLS', () => {
    const twitchVodJson = {
        title: 'Twitch Past Broadcast VOD',
        duration: 7200,
        live_status: 'was_live',
        is_live: false,
        formats: [
            { format_id: 'chunked', protocol: 'm3u8_native', vcodec: 'avc1.64002A', url: 'https://vod-secure.twitch.tv/vod/chunked.m3u8', tbr: 6000 },
            { format_id: '720p', protocol: 'm3u8_native', vcodec: 'avc1.4D401F', url: 'https://vod-secure.twitch.tv/vod/720p.m3u8', tbr: 3000 }
        ]
    };

    const res = selectPreviewStream(twitchVodJson);
    assert.equal(res.stream_url, 'https://vod-secure.twitch.tv/vod/chunked.m3u8');
    assert.equal(res.is_hls, true);
    assert.equal(res.is_live, false);
    assert.equal(res.duration, 7200);
});

test('Live media bounds extract sliding seekable window', () => {
    const liveMedia = {
        duration: Infinity,
        seekable: {
            length: 1,
            start: (i) => 120.5,
            end: (i) => 450.8
        }
    };

    const bounds = getMediaBounds(liveMedia, true);
    assert.deepEqual(bounds, { start: 120.5, end: 450.8 });

    const vodMedia = {
        duration: 360,
        seekable: {
            length: 1,
            start: (i) => 0,
            end: (i) => 360
        }
    };
    const vodBounds = getMediaBounds(vodMedia, false);
    assert.deepEqual(vodBounds, { start: 0, end: 360 });
});

test('Live timeline synchronization follows growing edge when user is at the edge', () => {
    // Initial state: user at edge (previousEnd was 300, matching previousTimelineEnd 300)
    const sync1 = syncMediaTimelineState({
        bounds: { start: 50, end: 320 },
        previousTimelineEnd: 300,
        previousStart: 50,
        previousEnd: 300
    });
    // Follows growing edge to 320
    assert.equal(sync1.timelineStart, 50);
    assert.equal(sync1.timelineEnd, 320);
    assert.equal(sync1.endSeconds, 320);

    // Shortened range: user moved end to 200 (far from previous edge 300)
    const sync2 = syncMediaTimelineState({
        bounds: { start: 60, end: 350 },
        previousTimelineEnd: 320,
        previousStart: 70,
        previousEnd: 200
    });
    // End bound stays fixed at 200 while timeline grows to 350
    assert.equal(sync2.timelineEnd, 350);
    assert.equal(sync2.endSeconds, 200);
    assert.equal(sync2.startSeconds, 70);

    // Sliding start window clamps start bound if it slipped behind the buffer
    const sync3 = syncMediaTimelineState({
        bounds: { start: 100, end: 400 },
        previousTimelineEnd: 350,
        previousStart: 80, // slipped behind buffer start 100
        previousEnd: 200
    });
    assert.equal(sync3.startSeconds, 100);
});

test('Live stream refresh preserves viewer offset from live edge', () => {
    const url = 'https://www.twitch.tv/example_live';
    const oldBounds = { start: 100, end: 500 };
    // Viewer was 30 seconds behind the live edge at time 470
    const resume = calculateResumePosition({
        url,
        currentTime: 470,
        bounds: oldBounds,
        isLive: true
    });
    assert.equal(resume.liveOffset, 30);

    // Stream re-resolved after token expiration; live edge progressed to 540
    const newBounds = { start: 140, end: 540 };
    const seekTime = applyResumeSeek({
        resume,
        bounds: newBounds
    });
    // Preserves 30 seconds behind the new live edge (540 - 30 = 510)
    assert.equal(seekTime, 510);
});

test('Non-live stream refresh preserves absolute playback time', () => {
    const url = 'https://www.youtube.com/watch?v=example';
    const bounds = { start: 0, end: 600 };
    const resume = calculateResumePosition({
        url,
        currentTime: 142.5,
        bounds,
        isLive: false
    });
    assert.equal(resume.liveOffset, null);
    assert.equal(resume.absolute, 142.5);

    const seekTime = applyResumeSeek({ resume, bounds });
    assert.equal(seekTime, 142.5);
});

test('Clip range persistence: saved ONLY on successful clip, never on live, restored duration-clamped', () => {
    const mockStorage = {
        store: {},
        getItem(key) { return this.store[key] || null; },
        setItem(key, val) { this.store[key] = String(val); }
    };

    const sourceKey = 'https://www.youtube.com/watch?v=abc1234';

    // Live streams do not persist sticky range
    const liveSaved = saveSuccessfulClipRange(sourceKey, 10, 20, true, mockStorage);
    assert.equal(liveSaved, false);
    assert.equal(loadSavedClipRange(sourceKey, mockStorage), null);

    // Invalid range does not save
    assert.equal(saveSuccessfulClipRange(sourceKey, 30, 20, false, mockStorage), false);

    // Successful clip saves range
    const saved = saveSuccessfulClipRange(sourceKey, 15.5, 45.2, false, mockStorage);
    assert.equal(saved, true);
    const loaded = loadSavedClipRange(sourceKey, mockStorage);
    assert.ok(loaded);
    assert.equal(loaded.start, 15.5);
    assert.equal(loaded.end, 45.2);

    // Restore on later visit duration-clamped (e.g. if video duration is 30s)
    const initialClamped = resolveInitialRange({
        duration: 30,
        sourceKey,
        savedRange: loaded,
        isLive: false
    });
    assert.equal(initialClamped.startSeconds, 15.5);
    assert.equal(initialClamped.endSeconds, 30); // clamped to duration 30
    assert.equal(initialClamped.initialSeek, 15.5);
});

test('Precedence: one-shot bookmark timestamp overrides saved clip range', () => {
    const savedRange = { start: 10, end: 50, savedAt: '2026-10-02T00:00:00.000Z' };

    // With bookmark requestedStartSeconds = 95
    const initial = resolveInitialRange({
        duration: 300,
        requestedStartSeconds: 95,
        savedRange,
        isLive: false
    });

    // Bookmark wins: seeds start near max(0, T - 5s) = 90, end near min(300, T + 5s) = 100, seek at 95
    assert.equal(initial.startSeconds, 90);
    assert.equal(initial.endSeconds, 100);
    assert.equal(initial.initialSeek, 95);
});


test('successful live range restores relative to a new live edge and clamps to its window', () => {
    const storage = { value: null, getItem() { return this.value; }, setItem(_, value) { this.value = value; } };
    assert.equal(saveSuccessfulClipRange('live', 470, 490, true, storage, 500), true);
    const savedRange = loadSavedClipRange('live', storage);
    const range = resolveInitialRange({ isLive: true, bounds: { start: 140, end: 540 }, savedRange });
    assert.equal(range.startSeconds, 510);
    assert.equal(range.endSeconds, 530);
    const clipped = resolveInitialRange({ isLive: true, bounds: { start: 535, end: 540 }, savedRange });
    assert.equal(clipped.startSeconds, 535);
    assert.ok(clipped.endSeconds <= 540 && clipped.endSeconds > clipped.startSeconds);
});

test('short saved ranges and deliberately shortened near-end ranges remain inside bounds', () => {
    const short = resolveInitialRange({ duration: 0.05, savedRange: { start: 4, end: 8 } });
    assert.equal(short.startSeconds, 0);
    assert.equal(short.endSeconds, 0.05);
    const vod = syncMediaTimelineState({ bounds: { start: 0, end: 24 }, previousTimelineEnd: 24, previousStart: 13, previousEnd: 23, followEdge: false });
    assert.equal(vod.endSeconds, 23);
});
