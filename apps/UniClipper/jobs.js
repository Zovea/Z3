const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

class JobStore {
    constructor(userDataPath) {
        this.storePath = path.join(userDataPath, 'jobs.json');
        this.jobs = {};
        this.load();
    }

    load() {
        try {
            if (fs.existsSync(this.storePath)) {
                const data = fs.readFileSync(this.storePath, 'utf8');
                this.jobs = JSON.parse(data);
            }
        } catch (e) {
            console.error('Failed to load jobs store:', e);
            this.jobs = {};
        }
    }

    save() {
        const data = JSON.stringify(this.jobs, null, 2);
        const tmpPath = this.storePath + '.tmp';
        fs.writeFileSync(tmpPath, data, 'utf8');
        let retries = 5;
        while (retries > 0) {
            try {
                fs.renameSync(tmpPath, this.storePath);
                break;
            } catch (e) {
                retries--;
                if (retries === 0) {
                    fs.writeFileSync(this.storePath, data, 'utf8');
                    try { fs.unlinkSync(tmpPath); } catch (_) {}
                }
            }
        }
    }

    createJob(intent, toolVersions) {
        const jobId = crypto.randomUUID ? crypto.randomUUID() : this.fallbackUUID();
        const requestFingerprint = JobStore.getFingerprint(intent);
        const now = new Date().toISOString();
        
        // Find prior successful job if its outputs still exist and are nonempty
        let priorJobId = null;
        for (const [id, job] of Object.entries(this.jobs)) {
            if (job.request_fingerprint === requestFingerprint && job.state === 'succeeded') {
                const files = job.verified_produced_files || job.produced_files || [];
                let allExist = files.length > 0;
                for (const file of files) {
                    try {
                        if (!fs.existsSync(file) || fs.statSync(file).size === 0) {
                            allExist = false;
                            break;
                        }
                    } catch (_) {
                        allExist = false;
                        break;
                    }
                }
                if (allExist) {
                    priorJobId = id;
                    break;
                }
            }
        }

        const redactedUrl = JobStore.redactUrl(intent.url);
        const format = intent.isAudio ? 'mp3' : 'mp4';
        const outputRoot = intent.outputPath ? path.dirname(intent.outputPath) : '';

        const job = {
            job_id: jobId,
            request_fingerprint: requestFingerprint,
            created_at: now,
            started_at: null,
            completed_at: null,
            state: 'queued',
            input_kind: intent.isLocal ? 'local' : 'remote',
            redacted_input_display: redactedUrl,
            start: intent.start,
            end: intent.end,
            mode: intent.isAudio ? 'audio' : 'video',
            format: format,
            output_root: outputRoot,
            produced_files: [],
            verified_produced_files: [],
            exit_code: null,
            error_fingerprint: null,
            safe_error_summary: null,
            available_tool_versions: toolVersions,
            prior_job_id: priorJobId
        };

        this.jobs[jobId] = job;
        this.save();
        return job;
    }

    updateJob(jobId, updates) {
        if (this.jobs[jobId]) {
            Object.assign(this.jobs[jobId], updates);
            this.save();
            return this.jobs[jobId];
        }
        return null;
    }

    completeJobSuccess(jobId, outputPath) {
        let outputOk = false;
        try {
            if (fs.existsSync(outputPath) && fs.statSync(outputPath).size > 0) {
                outputOk = true;
            }
        } catch (_) {}

        if (!outputOk) {
            const err = new Error(`Verification failed: output file is missing or empty at ${outputPath}`);
            err.code = -3;
            return this.completeJobFailure(jobId, err, -3);
        }

        const job = this.updateJob(jobId, {
            state: 'succeeded',
            completed_at: new Date().toISOString(),
            produced_files: [outputPath],
            verified_produced_files: [outputPath],
            exit_code: 0
        });
        return job;
    }

    completeJobFailure(jobId, error, exitCode = 1) {
        const errorMsg = error instanceof Error ? error.message : String(error);
        const errorFingerprint = crypto.createHash('sha256').update(errorMsg).digest('hex');
        const sanitizedMsg = JobStore.sanitizeError(errorMsg);

        const job = this.updateJob(jobId, {
            state: 'failed',
            completed_at: new Date().toISOString(),
            produced_files: [],
            verified_produced_files: [],
            exit_code: exitCode !== undefined ? exitCode : 1,
            error_fingerprint: errorFingerprint,
            safe_error_summary: sanitizedMsg
        });
        return job;
    }

    fallbackUUID() {
        return 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, function(c) {
            const r = Math.random() * 16 | 0, v = c === 'x' ? r : (r & 0x3 | 0x8);
            return v.toString(16);
        });
    }

    static redactUrl(url) {
        if (!url || typeof url !== 'string') return '';
        try {
            if (/^https?:\/\//i.test(url)) {
                const u = new URL(url);
                u.search = '';
                u.hash = '';
                u.username = '';
                u.password = '';
                return u.toString();
            }
            if (/^uniclipper:\/\//i.test(url)) {
                const u = new URL(url);
                u.search = '';
                u.hash = '';
                u.username = '';
                u.password = '';
                return u.toString();
            }
            if (/^clipmedia:\/\//i.test(url)) {
                const u = new URL(url);
                u.search = '';
                u.hash = '';
                u.username = '';
                u.password = '';
                return u.toString();
            }
        } catch (_) {
            return url.split(/[?#]/)[0];
        }
        return url.split(/[?#]/)[0];
    }

    static sanitizeError(errorStr) {
        if (!errorStr) return '';
        let sanitized = String(errorStr);

        // 1. Remove URLs with query string and hash completely or strip their queries/hashes
        sanitized = sanitized.replace(/https?:\/\/[^\s"'()]+/gi, (url) => {
            try {
                const u = new URL(url);
                u.search = '';
                u.hash = '';
                u.username = '';
                u.password = '';
                return u.toString();
            } catch (_) {
                return url.split(/[?#]/)[0];
            }
        });

        // 2. Redact bearer tokens
        sanitized = sanitized.replace(/(?:bearer|token)\s+[a-zA-Z0-9_\-\.]+/gi, '[REDACTED_SECRET]');

        // 3. Redact authorization/cookie headers (non-greedy)
        sanitized = sanitized.replace(/cookie:\s*[^\r\n;]+/gi, 'cookie: [REDACTED_SECRET]');
        sanitized = sanitized.replace(/authorization:\s*[^\r\n;]+/gi, 'authorization: [REDACTED_SECRET]');

        // 4. Redact auth/token/cookie/key/password/pass/secret/signature/sig followed by = or :
        sanitized = sanitized.replace(/(?:token|auth|cookie|key|password|pass|secret|signature|sig)(?:s|code)?\s*[:=]\s*(?:bearer\s+)?[^\s"'(),;]+/gi, '[REDACTED_SECRET]');

        return sanitized;
    }

    static getFingerprint(intent) {
        // Normalizes intent. The fingerprint hashes full intent (in memory).
        const normalized = {
            url: intent.url ? intent.url.trim() : '',
            start: String(intent.start || ''),
            end: String(intent.end || ''),
            isAudio: !!intent.isAudio,
            imagePath: intent.imagePath ? path.normalize(intent.imagePath) : '',
            outputPath: intent.outputPath ? path.normalize(intent.outputPath) : ''
        };
        const hash = crypto.createHash('sha256');
        hash.update(JSON.stringify(normalized));
        return hash.digest('hex');
    }
}

module.exports = JobStore;
