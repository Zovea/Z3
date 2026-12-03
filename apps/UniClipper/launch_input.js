// Parses UniClipper launch input: uniclipper:// links, file paths and seeded clip ranges.
const path = require('path');
const fs = require('fs');
const { fileURLToPath } = require('url');
const config = require('./uniclipper.config.json');

function parseUrlShortcutFile(filePath) {
    if (!filePath || typeof filePath !== 'string') return null;
    if (!filePath.toLowerCase().endsWith('.url')) return null;
    try {
        if (!fs.existsSync(filePath)) return null;
        const content = fs.readFileSync(filePath, 'utf8');
        const match = content.match(/^URL\s*=\s*(https?:\/\/[^\r\n]+)/im);
        if (match && match[1]) {
            return match[1].trim();
        }
    } catch (_) {}
    return null;
}

const MEDIA_EXTENSIONS = new Set(
    (config.mediaExtensions || []).map((ext) => String(ext).toLowerCase())
);

/**
 * Whitelist for protocol handler / pending_url.txt: http(s) or drive-letter paths only.
 * Rejects javascript:, data:, relative junk, UNC paths, and bare hostnames without scheme.
 */
function isAllowedForwardedUrl(raw) {
    if (!raw || typeof raw !== 'string') return false;
    const value = raw.trim();
    if (!value) return false;

    if (value.startsWith('\\\\') || value.startsWith('//')) return false;

    if (/^javascript:/i.test(value)) return false;

    if (/^https?:\/\//i.test(value)) {
        try {
            const u = new URL(value);
            return u.protocol === 'http:' || u.protocol === 'https:';
        } catch (_) {
            return false;
        }
    }

    if (/^[a-zA-Z]:[\\/]/.test(value)) return true;

    if (/^file:/i.test(value)) {
        try {
            const p = fileURLToPath(value);
            if (p.startsWith('\\\\') || p.startsWith('//')) return false;
            return /^[a-zA-Z]:[\\/]/.test(p);
        } catch (_) {
            return false;
        }
    }

    return false;
}

function normalizeComparablePath(input) {
    try {
        let value = String(input || '').trim();
        if (!value) return '';
        if (/^file:/i.test(value)) {
            value = fileURLToPath(value);
        }
        return path.normalize(path.resolve(value)).toLowerCase();
    } catch (_) {
        return String(input || '').trim().toLowerCase();
    }
}

function isHttpUrl(value) {
    return /^https?:\/\//i.test(String(value || '').trim());
}

function parseYouTubeTimeToken(value) {
    const raw = String(value || '').trim().toLowerCase();
    if (!raw) return null;
    if (/^\d+(?:\.\d+)?$/.test(raw)) return Number.isFinite(Number(raw)) ? Number(raw) : null;
    let total = 0;
    let matched = '';
    for (const m of raw.matchAll(/(\d+(?:\.\d+)?)(h|m|s)/g)) {
        matched += m[0];
        const n = Number(m[1]);
        total += m[2] === 'h' ? n * 3600 : m[2] === 'm' ? n * 60 : n;
    }
    return matched === raw && Number.isFinite(total) ? Math.max(0, total) : null;
}

function getYouTubeLaunchContext(rawUrl) {
    if (!isHttpUrl(rawUrl)) return null;
    try {
        const url = new URL(String(rawUrl).trim());
        const host = url.hostname.toLowerCase().replace(/^www\./, '');
        if (!(host === 'youtube.com' || host.endsWith('.youtube.com') || host === 'youtu.be')) return null;
        const hashParams = new URLSearchParams(url.hash.replace(/^#/, ''));
        const token = url.searchParams.get('t') || url.searchParams.get('start') || hashParams.get('t');
        const requestedTimeSeconds = parseYouTubeTimeToken(token);
        const source = new URL(url.toString());
        source.searchParams.delete('t');
        source.searchParams.delete('start');
        source.searchParams.delete('time_continue');
        source.hash = '';
        return { sourceUrl: source.toString(), sourceKey: source.toString(), requestedTimeSeconds };
    } catch (_) {
        return null;
    }
}

function isMediaLocalPath(value) {
    const raw = String(value || '').trim();
    if (!raw || isHttpUrl(raw)) return false;
    let local = raw;
    if (/^file:/i.test(local)) {
        try {
            local = fileURLToPath(local);
        } catch (_) {
            return false;
        }
    }
    if (!/^[a-zA-Z]:[\\/]/.test(local)) return false;
    return MEDIA_EXTENSIONS.has(path.extname(local).toLowerCase());
}

function normalizeLaunchMetadata(input) {
    const url = typeof input === 'string' ? input.trim() : input?.url;
    if (!isAllowedForwardedUrl(url)) return null;
    const value = typeof input === 'object' && input !== null ? input.timeSeconds : null;
    if (value != null && (typeof value !== 'number' || !Number.isFinite(value) || value < 0)) return null;
    const context = getYouTubeLaunchContext(url);
    return { url: context?.sourceUrl || url, timeSeconds: value ?? context?.requestedTimeSeconds ?? null };
}

function decodeProtocolPayload(rawProtocolUrl) {
    if (!rawProtocolUrl || typeof rawProtocolUrl !== 'string') return null;
    if (!rawProtocolUrl.toLowerCase().startsWith('uniclipper://')) return null;

    if (/^uniclipper:\/\/launch\/?\?/i.test(rawProtocolUrl)) {
        try {
            const protocol = new URL(rawProtocolUrl.endsWith('/') ? rawProtocolUrl.slice(0, -1) : rawProtocolUrl);
            const url = protocol.searchParams.get('url');
            const time = protocol.searchParams.get('time');
            if (time !== null && !/^\d+(?:\.\d+)?$/.test(time)) return null;
            return normalizeLaunchMetadata({ url, timeSeconds: time === null ? null : Number(time) });
        } catch (_) { return null; }
    }

    let withoutScheme = rawProtocolUrl.replace(/^uniclipper:\/\//i, '');
    if (/%[0-9a-f]{2}/i.test(withoutScheme) && withoutScheme.endsWith('/')) {
        withoutScheme = withoutScheme.slice(0, -1);
    }
    let decoded;
    try {
        decoded = decodeURIComponent(withoutScheme);
    } catch (_) {
        decoded = withoutScheme;
    }
    const cleaned = String(decoded || '').trim();
    if (!isAllowedForwardedUrl(cleaned)) {
        return null;
    }
    return cleaned;
}

/**
 * Parse Electron process.argv to extract launch payload.
 *
 * Prefer the media/URL payload to Electron's executable and app script. The
 * registered direct command is `electron.exe <main.js> <payload>`; parsing by
 * a fixed argv index is fragile when flags or packaging heuristics disagree.
 *
 * @param {string[]} argv
 * @param {boolean|object} isPackagedOrOptions - boolean packaged flag, or
 *   `{ isPackaged, projectRoot, defaultApp }`
 */
function parseLaunchInput(argv = process.argv, isPackagedOrOptions = false) {
    if (!Array.isArray(argv)) return null;

    let isPackaged = false;
    let projectRoot = null;
    if (typeof isPackagedOrOptions === 'boolean') {
        isPackaged = isPackagedOrOptions;
    } else if (isPackagedOrOptions && typeof isPackagedOrOptions === 'object') {
        isPackaged = !!isPackagedOrOptions.isPackaged;
        if (isPackagedOrOptions.projectRoot) {
            projectRoot = isPackagedOrOptions.projectRoot;
        }
    }

    const skipRoots = new Set();
    if (projectRoot) {
        skipRoots.add(normalizeComparablePath(projectRoot));
    }

    for (const arg of argv) {
        if (typeof arg !== 'string' || !arg.trim().toLowerCase().startsWith('uniclipper://')) continue;
        const payload = decodeProtocolPayload(arg.trim());
        if (payload) return payload;
    }

    const candidates = [];

    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (typeof arg !== 'string') continue;
        const trimmed = arg.trim();
        if (!trimmed) continue;

        if (trimmed.startsWith('-')) continue;

        if (/electron\.exe$/i.test(trimmed)) continue;

        if (skipRoots.has(normalizeComparablePath(trimmed))) continue;

        if (trimmed.toLowerCase().startsWith('uniclipper://')) {
            const payload = decodeProtocolPayload(trimmed);
            if (payload) candidates.push(payload);
            continue;
        }

        if (!isAllowedForwardedUrl(trimmed)) continue;

        if (trimmed.toLowerCase().endsWith('.url')) {
            const shortcutUrl = parseUrlShortcutFile(trimmed);
            if (shortcutUrl && isAllowedForwardedUrl(shortcutUrl)) {
                candidates.push(shortcutUrl);
                continue;
            }
        }

        if (isHttpUrl(trimmed) || isMediaLocalPath(trimmed)) {
            candidates.push(trimmed);
        }
    }

    for (const c of candidates) {
        if (isHttpUrl(c)) return c;
    }
    for (const c of candidates) {
        if (isMediaLocalPath(c)) return c;
    }

    void isPackaged;
    return null;
}

function getDirectRegistrationCommand(projectRoot) {
    const absRoot = path.resolve(projectRoot);
    const electronExe = path.join(absRoot, 'node_modules', 'electron', 'dist', 'electron.exe');
    const mainJs = path.join(absRoot, 'main.js');
    return `"${electronExe}" "${mainJs}" "%1"`;
}

function getDirectRegistrationIcon(projectRoot) {
    const absRoot = path.resolve(projectRoot);
    const electronExe = path.join(absRoot, 'node_modules', 'electron', 'dist', 'electron.exe');
    return `"${electronExe}",0`;
}

module.exports = {
    isAllowedForwardedUrl,
    normalizeLaunchMetadata,
    parseYouTubeTimeToken,
    getYouTubeLaunchContext,
    decodeProtocolPayload,
    parseLaunchInput,
    parseUrlShortcutFile,
    isMediaLocalPath,
    getDirectRegistrationCommand,
    getDirectRegistrationIcon,
    config
};
