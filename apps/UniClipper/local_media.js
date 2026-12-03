const fs = require('fs');
const path = require('path');
const { randomUUID } = require('crypto');
const { spawn } = require('child_process');
const { fileURLToPath } = require('url');
const { Readable } = require('stream');
const config = require('./uniclipper.config.json');
const { getLocalVideoCodecArgs } = require('./media_policy');

const CLIP_MEDIA_SCHEME = 'clipmedia';
const CLIP_MEDIA_HOST = 'local';
const MEDIA_EXTENSIONS = new Set(config.mediaExtensions);
const AUDIO_EXTENSIONS = new Set(config.audioExtensions);

const MIME_TYPES = {
    '.mp4': 'video/mp4',
    '.m4v': 'video/mp4',
    '.mkv': 'video/x-matroska',
    '.webm': 'video/webm',
    '.mov': 'video/quicktime',
    '.avi': 'video/x-msvideo',
    '.flv': 'video/x-flv',
    '.mp3': 'audio/mpeg',
    '.m4a': 'audio/mp4',
    '.wav': 'audio/wav',
    '.flac': 'audio/flac',
    '.aac': 'audio/aac',
    '.ogg': 'audio/ogg',
    '.opus': 'audio/opus'
};

function getBinPath(exe) {
    let appPath = __dirname;
    try {
        const { app } = require('electron');
        if (app && typeof app.getAppPath === 'function') {
            appPath = app.getAppPath();
        }
    } catch (_) {}

    const locations = [
        path.join(appPath, 'bin', exe),
        process.resourcesPath ? path.join(process.resourcesPath, 'bin', exe) : null,
        path.join(__dirname, 'bin', exe),
        path.join(__dirname, '..', 'bin', exe),
        path.join(process.cwd(), 'bin', exe),
    ].filter(Boolean);
    for (const loc of locations) {
        if (fs.existsSync(loc)) return loc;
    }
    return locations[0];
}

const FFMPEG = getBinPath('ffmpeg.exe');
const FFPROBE = getBinPath('ffprobe.exe');

function runProcess(exe, args) {
    return new Promise((resolve, reject) => {
        const proc = spawn(exe, args);
        let stdout = '';
        let stderr = '';
        proc.stdout.on('data', (data) => stdout += data);
        proc.stderr.on('data', (data) => stderr += data);
        proc.on('close', (code) => resolve({ code, stdout, stderr }));
        proc.on('error', reject);
    });
}

function getMimeType(filePath) {
    const ext = path.extname(filePath || '').toLowerCase();
    return MIME_TYPES[ext] || 'application/octet-stream';
}

function getMediaKind(filePath) {
    return AUDIO_EXTENSIONS.has(path.extname(filePath || '').toLowerCase()) ? 'audio' : 'video';
}

function toClipMediaUrl(filePath) {
    const abs = path.resolve(filePath);
    // A standard custom scheme treats the first path segment after // as a host.
    // Encoding the complete absolute path under a fixed host prevents Chromium
    // from turning clipmedia:///C:/... into clipmedia://c/... and losing the
    // Windows drive separator before the request reaches the protocol handler.
    return `${CLIP_MEDIA_SCHEME}://${CLIP_MEDIA_HOST}/${encodeURIComponent(abs)}`;
}

function fromClipMediaUrl(url) {
    const value = String(url || '');
    if (!/^clipmedia:/i.test(value)) return null;

    const parsed = new URL(value);
    const host = parsed.hostname.toLowerCase();

    if (host === CLIP_MEDIA_HOST) {
        const encodedPath = parsed.pathname.replace(/^\/+/, '');
        return encodedPath ? decodeURIComponent(encodedPath) : null;
    }

    // Backward compatibility for URLs emitted before the fixed-host contract.
    // Chromium canonicalizes clipmedia:///C:/folder/video.mp4 as clipmedia://c/folder/video.mp4.
    if (/^[a-z]$/i.test(host)) {
        return `${host.toUpperCase()}:${decodeURIComponent(parsed.pathname)}`;
    }

    if (!host) {
        let decodedPath = decodeURIComponent(parsed.pathname);
        if (/^\/[a-z]:\//i.test(decodedPath)) decodedPath = decodedPath.slice(1);
        return decodedPath;
    }

    return null;
}

function normalizeLocalPath(input) {
    const value = String(input || '').trim();
    if (!value) return value;
    if (/^clipmedia:/i.test(value)) {
        try {
            return fromClipMediaUrl(value);
        } catch (_) {
            return value.replace(/^clipmedia:\/+/i, '');
        }
    }
    if (/^file:\/\//i.test(value)) {
        try {
            return fileURLToPath(value);
        } catch (_) {
            return value.replace(/^file:\/+/i, '');
        }
    }
    return value;
}

function isLocalSource(input) {
    const value = normalizeLocalPath(input);
    return /^[a-zA-Z]:[\\/]/.test(value) || value.startsWith('\\\\') || value.startsWith('/');
}

function isPathInSet(targetPath, pathSet) {
    if (!pathSet || !(pathSet instanceof Set)) return false;
    if (pathSet.has(targetPath)) return true;
    if (process.platform === 'win32') {
        const lowerTarget = targetPath.toLowerCase();
        for (const p of pathSet) {
            if (typeof p === 'string' && p.toLowerCase() === lowerTarget) {
                return true;
            }
        }
    }
    return false;
}

function isAllowedShellPath(inputPath, allowedShellPaths) {
    if (!inputPath || typeof inputPath !== 'string') return false;
    let resolved;
    try {
        resolved = path.normalize(path.resolve(normalizeLocalPath(inputPath)));
    } catch (_) {
        return false;
    }

    if (allowedShellPaths && isPathInSet(resolved, allowedShellPaths)) return true;

    try {
        if (!fs.existsSync(resolved)) return false;
        const st = fs.statSync(resolved);
        if (!st.isFile()) return false;
        return MEDIA_EXTENSIONS.has(path.extname(resolved).toLowerCase());
    } catch (_) {
        return false;
    }
}

function parseRangeHeader(rangeHeader, totalSize) {
    if (!rangeHeader || typeof rangeHeader !== 'string') return null;
    const match = rangeHeader.trim().match(/^bytes=(\d*)-(\d*)$/i);
    if (!match) return { invalid: true };

    const rawStart = match[1];
    const rawEnd = match[2];

    if (!rawStart && !rawEnd) return { invalid: true };

    let start;
    let end;

    if (!rawStart) {
        const suffixLength = parseInt(rawEnd, 10);
        if (isNaN(suffixLength) || suffixLength <= 0) return { invalid: true };
        start = Math.max(0, totalSize - suffixLength);
        end = totalSize - 1;
    } else if (!rawEnd) {
        start = parseInt(rawStart, 10);
        if (isNaN(start)) return { invalid: true };
        end = totalSize - 1;
    } else {
        start = parseInt(rawStart, 10);
        end = parseInt(rawEnd, 10);
        if (isNaN(start) || isNaN(end)) return { invalid: true };
    }

    if (start < 0 || start >= totalSize || start > end) {
        return { unsatisfiable: true };
    }

    end = Math.min(end, totalSize - 1);
    return { start, end };
}

function getHeaderValue(headers, key) {
    if (!headers) return null;
    if (typeof headers.get === 'function') {
        return headers.get(key) || headers.get(key.toLowerCase());
    }
    const lowerKey = key.toLowerCase();
    for (const [k, v] of Object.entries(headers)) {
        if (k.toLowerCase() === lowerKey) return v;
    }
    return null;
}

async function handleLocalMediaRequest(requestOrUrl, requestHeaders, allowedMediaPaths) {
    let rawUrl = '';
    let headers = requestHeaders;

    if (typeof requestOrUrl === 'string') {
        rawUrl = requestOrUrl;
    } else if (requestOrUrl && typeof requestOrUrl === 'object') {
        rawUrl = requestOrUrl.url || '';
        headers = headers || requestOrUrl.headers;
    }

    let filePath;
    try {
        filePath = fromClipMediaUrl(rawUrl);
    } catch (err) {
        return new Response('Bad path', {
            status: 400,
            headers: { 'content-type': 'text/plain' }
        });
    }

    if (!filePath || !/^[a-zA-Z]:[\\/]/.test(filePath)) {
        return new Response('Forbidden', {
            status: 403,
            headers: { 'content-type': 'text/plain' }
        });
    }

    const resolved = path.normalize(path.resolve(filePath));
    if (!MEDIA_EXTENSIONS.has(path.extname(resolved).toLowerCase())) {
        return new Response('Forbidden', {
            status: 403,
            headers: { 'content-type': 'text/plain' }
        });
    }
    if (allowedMediaPaths instanceof Set && !isPathInSet(resolved, allowedMediaPaths)) {
        return new Response('Forbidden', {
            status: 403,
            headers: { 'content-type': 'text/plain' }
        });
    }

    let stat;
    try {
        if (!fs.existsSync(resolved)) {
            return new Response('Not found', {
                status: 404,
                headers: { 'content-type': 'text/plain' }
            });
        }
        stat = fs.statSync(resolved);
        if (!stat.isFile()) {
            return new Response('Not found', {
                status: 404,
                headers: { 'content-type': 'text/plain' }
            });
        }
    } catch (err) {
        return new Response('File error', {
            status: 500,
            headers: { 'content-type': 'text/plain' }
        });
    }

    const totalSize = stat.size;
    const mimeType = getMimeType(resolved);
    const rangeStr = getHeaderValue(headers, 'range');

    const rangeInfo = parseRangeHeader(rangeStr, totalSize);

    if (rangeInfo && (rangeInfo.invalid || rangeInfo.unsatisfiable)) {
        return new Response('Range Not Satisfiable', {
            status: 416,
            headers: {
                'content-range': `bytes */${totalSize}`,
                'accept-ranges': 'bytes',
                'content-type': 'text/plain'
            }
        });
    }

    if (rangeInfo) {
        const { start, end } = rangeInfo;
        const chunkSize = end - start + 1;
        const stream = fs.createReadStream(resolved, { start, end });
        const webStream = Readable.toWeb(stream);

        return new Response(webStream, {
            status: 206,
            headers: {
                'content-type': mimeType,
                'content-length': String(chunkSize),
                'content-range': `bytes ${start}-${end}/${totalSize}`,
                'accept-ranges': 'bytes'
            }
        });
    }

    const stream = fs.createReadStream(resolved);
    const webStream = Readable.toWeb(stream);

    return new Response(webStream, {
        status: 200,
        headers: {
            'content-type': mimeType,
            'content-length': String(totalSize),
            'accept-ranges': 'bytes'
        }
    });
}

async function assertMediaOutput(outputPath, expectations = {}) {
    const stats = await fs.promises.stat(outputPath).catch(() => null);
    if (!stats || stats.size === 0) {
        throw new Error(`FFmpeg produced no output at ${outputPath}`);
    }

    const probe = await runProcess(FFPROBE, [
        '-v', 'error',
        '-print_format', 'json',
        '-show_format',
        '-show_streams',
        outputPath
    ]);

    if (probe.code !== 0) {
        throw new Error('ffprobe validation failed: ' + probe.stderr);
    }

    let json;
    try {
        json = JSON.parse(probe.stdout || '{}');
    } catch (err) {
        throw new Error('ffprobe validation returned invalid JSON');
    }

    const streams = Array.isArray(json.streams) ? json.streams : [];
    const videoStreams = streams.filter((stream) => stream.codec_type === 'video');
    const audioStreams = streams.filter((stream) => stream.codec_type === 'audio');
    const hasMediaStream = videoStreams.length > 0 || audioStreams.length > 0;

    if (!hasMediaStream) {
        throw new Error(`FFmpeg produced an output file with no audio/video streams: ${outputPath}`);
    }

    if (expectations.isAudio === true && audioStreams.length === 0) {
        throw new Error(`FFmpeg produced an audio clip with no audio stream: ${outputPath}`);
    }

    if (expectations.isAudio === false) {
        const validVideo = videoStreams.some((stream) => Number(stream.width) > 0 && Number(stream.height) > 0);
        if (!validVideo) {
            throw new Error(`FFmpeg produced a video clip with no valid video dimensions: ${outputPath}`);
        }
    }

    const expectedDuration = Number(expectations.expectedDuration);
    if (Number.isFinite(expectedDuration) && expectedDuration > 0) {
        const actualDuration = Number(json.format?.duration);
        const tolerance = Math.max(0.25, expectedDuration * 0.05);
        if (!Number.isFinite(actualDuration) || Math.abs(actualDuration - expectedDuration) > tolerance) {
            throw new Error(
                `FFmpeg output duration ${actualDuration} differs from requested ${expectedDuration} by more than ${tolerance} seconds: ${outputPath}`
            );
        }

        if (expectations.isAudio === false) {
            const video = videoStreams[0];
            const videoStart = Number(video.start_time);
            const videoDuration = Number(video.duration);
            if (Number.isFinite(videoStart) && videoStart > tolerance) {
                throw new Error(
                    `FFmpeg video begins ${videoStart} seconds after the clip starts, beyond ${tolerance} seconds: ${outputPath}`
                );
            }
            if (Number.isFinite(videoDuration) && Math.abs(videoDuration - expectedDuration) > tolerance) {
                throw new Error(
                    `FFmpeg video duration ${videoDuration} differs from requested ${expectedDuration} by more than ${tolerance} seconds: ${outputPath}`
                );
            }
        }
    }
}

function parseTime(t) {
    if (typeof t === 'number') return t;
    const parts = String(t).split(':').map(parseFloat);
    if (parts.length === 3) return parts[0] * 3600 + parts[1] * 60 + parts[2];
    if (parts.length === 2) return parts[0] * 60 + parts[1];
    return parts[0];
}

async function executeLocalClipTask({ url, start, end, outputPath, isAudio }) {
    const inputUrl = normalizeLocalPath(url);
    const startSec = parseTime(start);
    const endSec = parseTime(end);
    const duration = endSec - startSec;

    if (!Number.isFinite(startSec) || !Number.isFinite(endSec) || duration <= 0) {
        const err = new Error(`Invalid clip range: start=${start}, end=${end}`);
        err.code = -1;
        throw err;
    }

    if (!fs.existsSync(inputUrl)) {
        const err = new Error(`Local file not found: ${inputUrl}`);
        err.code = -2;
        throw err;
    }

    const preSeek = Math.max(0, startSec - 2);
    const fineSeek = startSec - preSeek;
    const args = [
        '-ss', preSeek.toFixed(6),
        '-i', inputUrl,
        '-ss', fineSeek.toFixed(6),
        '-t', duration.toFixed(6)
    ];

    if (isAudio) {
        args.push('-vn', '-acodec', 'libmp3lame', '-q:a', '0', '-af', 'loudnorm=I=-14:LRA=11:TP=-1.0');
    } else {
        args.push(...getLocalVideoCodecArgs());
    }

    // Saving over the source: FFmpeg refuses an output that is its own input, so write a
    // sibling part file and replace the source only after the clip is verified.
    const savesOverSource = path.resolve(inputUrl).toLowerCase() === path.resolve(outputPath).toLowerCase();
    const ext = path.extname(outputPath);
    const writePath = savesOverSource
        ? path.join(path.dirname(outputPath), '.uniclipper-' + randomUUID() + ext)
        : outputPath;

    args.push('-avoid_negative_ts', 'make_zero', '-y', writePath);
    try {
        const ff = await runProcess(FFMPEG, args);
        if (ff.code !== 0) {
            const err = new Error('FFmpeg failed: ' + ff.stderr);
            err.code = ff.code;
            throw err;
        }
        await assertMediaOutput(writePath, { isAudio, expectedDuration: duration });
        if (savesOverSource) fs.renameSync(writePath, outputPath);
    } finally {
        if (savesOverSource) { try { fs.unlinkSync(writePath); } catch (_) {} }
    }
    return 'Clip created successfully!';
}

async function previewFrame({ source, time, edge, start }) {
    const input = path.resolve(normalizeLocalPath(source));
    if (!isLocalSource(source) || !MEDIA_EXTENSIONS.has(path.extname(input).toLowerCase()) || !fs.existsSync(input)) {
        throw new Error('Frame lookup needs a local media file');
    }
    const at = Number(time);
    if (!Number.isFinite(at) || at < 0 || !['start', 'end', 'at'].includes(edge)) throw new Error('Invalid frame lookup');
    const probe = await require('./process_runner').runProcess(FFPROBE, [
        '-v', 'error', '-select_streams', 'v:0', '-read_intervals', `${Math.max(0, at - 2)}%${at + 2}`,
        '-show_entries', 'packet=pts_time:format=start_time:stream=r_frame_rate', '-of', 'json', input
    ], { timeoutMs: 10000 });
    if (probe.code !== 0) throw new Error('ffprobe failed: ' + probe.stderr.trim());
    const parsed = JSON.parse(probe.stdout);
    const origin = Number(parsed.format?.start_time) || 0;
    const frames = [...new Set((parsed.packets || []).map(p => Number(p.pts_time) - origin).filter(Number.isFinite))].sort((a, b) => a - b);
    const gaps = frames.slice(1).map((t, i) => t - frames[i]).filter(gap => gap > 1e-4).sort((a, b) => a - b);
    const [num, den] = String(parsed.streams?.[0]?.r_frame_rate || '').split('/').map(Number);
    const step = num > 0 && den > 0 ? den / num : gaps.length ? gaps[Math.floor(gaps.length / 2)] : 1 / 30;
    const tolerance = 1e-6;
    const clipStart = Number.isFinite(Number(start)) ? Number(start) : at;
    const slot = t => Math.floor((t - clipStart) / step + 0.5);
    const slots = Math.ceil((at - clipStart) / step - tolerance);
    const index = edge === 'start' ? frames.findIndex(t => t >= at - tolerance)
        : edge === 'end' ? frames.findLastIndex(t => t >= clipStart - tolerance && slot(t) < slots)
        : frames.findLastIndex(t => t <= at + tolerance);
    if (index < 0) throw new Error('No video frame near ' + at.toFixed(3) + 's');
    const frameTime = frames[index];
    return {
        frameTime,
        seekTime: frameTime + step / 2,
        inPoint: frameTime - 0.0006,
        outPoint: clipStart + (slot(frameTime) + 0.5) * step
    };
}

module.exports = {
    previewFrame,
    CLIP_MEDIA_SCHEME,
    MEDIA_EXTENSIONS,
    FFMPEG,
    FFPROBE,
    getBinPath,
    runProcess,
    getMimeType,
    getMediaKind,
    toClipMediaUrl,
    fromClipMediaUrl,
    normalizeLocalPath,
    isLocalSource,
    isPathInSet,
    isAllowedShellPath,
    parseRangeHeader,
    handleLocalMediaRequest,
    assertMediaOutput,
    parseTime,
    executeLocalClipTask
};
