const fs = require('fs');
const path = require('path');

const DEFAULT_MAX_BYTES = 5 * 1024 * 1024;
const SENSITIVE_KEY = /(authorization|cookie|password|secret|token)/i;

function sanitizeString(value) {
    const text = String(value);
    if (/^https?:\/\//i.test(text)) {
        try {
            const parsed = new URL(text);
            parsed.search = '';
            parsed.hash = '';
            return parsed.toString();
        } catch (_) {}
    }
    return text.length > 2000 ? `${text.slice(0, 2000)}...[truncated]` : text;
}

function sanitizeLogValue(value, key = '', depth = 0, seen = new WeakSet()) {
    if (SENSITIVE_KEY.test(key)) return '[redacted]';
    if (value === null || value === undefined || typeof value === 'boolean' || typeof value === 'number') return value;
    if (typeof value === 'string') return sanitizeString(value);
    if (typeof value === 'bigint') return value.toString();
    if (typeof value === 'function' || typeof value === 'symbol') return String(value);

    if (value instanceof Error) {
        return {
            name: value.name,
            message: sanitizeString(value.message),
            stack: sanitizeString(value.stack || '')
        };
    }

    if (depth >= 5) return '[depth-limit]';
    if (typeof value === 'object') {
        if (seen.has(value)) return '[circular]';
        seen.add(value);
        if (Array.isArray(value)) {
            return value.slice(0, 100).map((item) => sanitizeLogValue(item, '', depth + 1, seen));
        }
        const output = {};
        for (const [childKey, childValue] of Object.entries(value).slice(0, 100)) {
            output[childKey] = sanitizeLogValue(childValue, childKey, depth + 1, seen);
        }
        return output;
    }

    return sanitizeString(value);
}

function createAppLogger(logPath, options = {}) {
    const resolvedLogPath = path.resolve(logPath);
    const maxBytes = Number(options.maxBytes) > 0 ? Number(options.maxBytes) : DEFAULT_MAX_BYTES;

    function rotateIfNeeded() {
        let stats;
        try {
            stats = fs.statSync(resolvedLogPath);
        } catch (_) {
            return;
        }
        if (stats.size < maxBytes) return;

        const backupPath = `${resolvedLogPath}.1`;
        if (fs.existsSync(backupPath)) fs.rmSync(backupPath, { force: true });
        fs.renameSync(resolvedLogPath, backupPath);
    }

    function write(level, event, data) {
        const entry = {
            timestamp: new Date().toISOString(),
            level: ['DEBUG', 'INFO', 'WARN', 'ERROR'].includes(level) ? level : 'INFO',
            event: sanitizeString(event || 'unspecified'),
            data: sanitizeLogValue(data)
        };

        try {
            fs.mkdirSync(path.dirname(resolvedLogPath), { recursive: true });
            rotateIfNeeded();
            fs.appendFileSync(resolvedLogPath, `${JSON.stringify(entry)}\n`, { encoding: 'utf8', flush: true });
        } catch (error) {
            console.error('UniClipper file logging failed:', error);
        }
        return entry;
    }

    return { path: resolvedLogPath, write };
}

module.exports = {
    DEFAULT_MAX_BYTES,
    sanitizeLogValue,
    createAppLogger
};
