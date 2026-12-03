const test = require('node:test');
const assert = require('node:assert/strict');
const {
    REMOTE_SELECTOR_FALLBACKS,
    getRemoteSelectors,
    getRemoteVideoCodecArgs,
    getRemoteVideoFallbackCodecArgs,
    getLocalVideoCodecArgs,
    getFormatTbr,
    pickHighestTbrFormat,
    selectPreviewStream
} = require('./media_policy');

test('Remote selector fallbacks policy', () => {
    assert.deepEqual(REMOTE_SELECTOR_FALLBACKS, ['bv*+ba/b', 'b', 'best']);
    assert.deepEqual(getRemoteSelectors(), ['bv*+ba/b', 'b', 'best']);
});

test('Remote video final-cut args policy', () => {
    assert.deepEqual(getRemoteVideoCodecArgs(), ['-c', 'copy']);
    assert.deepEqual(
        getRemoteVideoFallbackCodecArgs(),
        ['-c:v', 'libx264', '-preset', 'faster', '-crf', '30', '-c:a', 'aac', '-b:a', '128k']
    );
});

test('Local video codec args policy', () => {
    const args = getLocalVideoCodecArgs();
    assert.deepEqual(args, ['-c:v', 'libx264', '-preset', 'faster', '-crf', '30', '-c:a', 'aac', '-b:a', '128k']);
    assert.equal(args.includes('-copyts'), false, 'local video codec args must not contain copyts');
});

test('Format TBR extraction and comparison', () => {
    assert.equal(getFormatTbr({ tbr: 1500 }), 1500);
    assert.equal(getFormatTbr({ vbr: 1000, abr: 200 }), 1200);
    assert.equal(getFormatTbr({ height: 720 }), 720);
    assert.equal(getFormatTbr(null), 0);

    const fmt1 = { format_id: 'f1', tbr: 1000 };
    const fmt2 = { format_id: 'f2', tbr: 2500 };
    const fmt3 = { format_id: 'f3', tbr: 1800 };
    assert.deepEqual(pickHighestTbrFormat([fmt1, fmt2, fmt3]), fmt2);
});

test('Preview selection - Priority 1: Direct combined with highest tbr', () => {
    const ytDlpJson = {
        title: 'Test Combined Video',
        duration: 120,
        formats: [
            { format_id: '1', protocol: 'https', vcodec: 'h264', acodec: 'aac', tbr: 500, url: 'https://example.com/low.mp4' },
            { format_id: '2', protocol: 'https', vcodec: 'h264', acodec: 'aac', tbr: 2500, url: 'https://example.com/high.mp4' },
            { format_id: '3', protocol: 'https', vcodec: 'h264', acodec: 'aac', tbr: 1200, url: 'https://example.com/mid.mp4' },
            { format_id: 'hls-1', protocol: 'm3u8', vcodec: 'h264', acodec: 'aac', tbr: 5000, url: 'https://example.com/hls.m3u8' }
        ]
    };

    const res = selectPreviewStream(ytDlpJson);
    assert.equal(res.title, 'Test Combined Video');
    assert.equal(res.stream_url, 'https://example.com/high.mp4');
    assert.equal(res.duration, 120);
    assert.equal(res.is_hls, false);
});

test('Preview selection - Priority 2: Direct MP4/http with highest tbr when direct combined absent', () => {
    const ytDlpJson = {
        title: 'Test MP4 Video',
        duration: 60,
        formats: [
            { format_id: 'http-360', protocol: 'https', ext: 'mp4', tbr: 600, url: 'https://example.com/360.mp4' },
            { format_id: 'http-1080', protocol: 'https', ext: 'mp4', tbr: 3000, url: 'https://example.com/1080.mp4' },
            { format_id: 'hls', protocol: 'm3u8_native', ext: 'm3u8', tbr: 4000, url: 'https://example.com/stream.m3u8' }
        ]
    };

    const res = selectPreviewStream(ytDlpJson);
    assert.equal(res.stream_url, 'https://example.com/1080.mp4');
    assert.equal(res.is_hls, false);
});

test('Preview selection - Priority 3: HLS format with highest tbr when direct formats absent', () => {
    const ytDlpJson = {
        title: 'HLS Stream',
        duration: 90,
        is_live: true,
        formats: [
            { format_id: 'hls-audio', protocol: 'm3u8', vcodec: 'none', url: 'https://example.com/audio.m3u8', tbr: 9000 },
            { format_id: 'hls-low', protocol: 'm3u8', vcodec: 'h264', url: 'https://example.com/low.m3u8', tbr: 800 },
            { format_id: 'hls-high', protocol: 'm3u8', vcodec: 'h264', url: 'https://example.com/high.m3u8', tbr: 3500 }
        ]
    };

    const res = selectPreviewStream(ytDlpJson);
    assert.equal(res.stream_url, 'https://example.com/high.m3u8');
    assert.equal(res.is_hls, true);
    assert.equal(res.is_live, true);
});

test('Preview selection - Priority 4 & Fallback', () => {
    const fallbackJson = {
        title: 'Fallback Stream',
        duration: 45,
        url: 'https://example.com/fallback.m3u8',
        protocol: 'm3u8'
    };

    const res = selectPreviewStream(fallbackJson);
    assert.equal(res.stream_url, 'https://example.com/fallback.m3u8');
    assert.equal(res.is_hls, true);
});
