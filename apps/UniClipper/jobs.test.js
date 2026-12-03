const test = require('node:test');
const assert = require('node:assert');
const fs = require('fs');
const path = require('path');
const JobStore = require('./jobs');

const testDir = path.join(__dirname, 'test_userdata');

function resetTestDir() {
    if (fs.existsSync(testDir)) {
        fs.rmSync(testDir, { recursive: true, force: true });
    }
    fs.mkdirSync(testDir);
}

test('stable fingerprint calculation', () => {
    resetTestDir();
    const intent1 = { url: 'https://example.com/video?token=123', start: '10', end: '20', isAudio: false, outputPath: 'out.mp4' };
    const intent2 = { url: 'https://example.com/video?token=123', start: '10', end: '20', isAudio: false, outputPath: 'out.mp4' };
    const intent3 = { url: 'https://example.com/video?token=456', start: '10', end: '20', isAudio: false, outputPath: 'out.mp4' };
    const intent4 = { url: 'https://example.com/video?token=123', start: '10', end: '20', isAudio: true, outputPath: 'out.mp3' };

    const f1 = JobStore.getFingerprint(intent1);
    const f2 = JobStore.getFingerprint(intent2);
    const f3 = JobStore.getFingerprint(intent3);
    const f4 = JobStore.getFingerprint(intent4);

    assert.strictEqual(f1, f2, 'Identical intent must yield identical fingerprint');
    assert.notStrictEqual(f1, f3, 'Different tokens should change the fingerprint in memory');
    assert.notStrictEqual(f1, f4, 'Different mode must yield different fingerprint');
});

test('redaction and error sanitization', () => {
    resetTestDir();
    
    // URL/path redaction check
    const secretUrl = 'https://user:pass@example.com/path?token=123&cookie=abc#fragment';
    const redacted = JobStore.redactUrl(secretUrl);
    assert.strictEqual(redacted, 'https://example.com/path', 'URL secrets, credentials, queries, and fragments must be redacted');

    // Error message sanitization check
    const rawError = 'Failed to fetch from https://user:pass@example.com/path?token=123&cookie=abc#fragment: Cookie: session=12345; auth=bearer abcde12345; invalid credential';
    const sanitizedError = JobStore.sanitizeError(rawError);
    
    assert.ok(!sanitizedError.includes('token='), 'Should sanitize token');
    assert.ok(!sanitizedError.includes('user:pass'), 'Should sanitize credentials');
    assert.ok(!sanitizedError.includes('cookie=abc'), 'Should sanitize URL cookie');
    assert.ok(!sanitizedError.includes('session=12345'), 'Should sanitize Cookie header value');
    assert.ok(!sanitizedError.includes('abcde12345'), 'Should sanitize auth value');

    // Verify it actually gets stored in jobs.json without secrets
    const store = new JobStore(testDir);
    const intent = { url: secretUrl, start: '0', end: '10', isAudio: false, outputPath: 'out.mp4' };
    const job = store.createJob(intent, {});
    store.completeJobFailure(job.job_id, new Error(rawError), 1);

    const jobsFileContent = fs.readFileSync(path.join(testDir, 'jobs.json'), 'utf8');
    assert.ok(!jobsFileContent.includes('token='), 'Stored jobs.json must not contain query secrets');
    assert.ok(!jobsFileContent.includes('user:pass'), 'Stored jobs.json must not contain credentials');
    assert.ok(!jobsFileContent.includes('session=12345'), 'Stored jobs.json must not contain cookie header secrets');
});

test('fail-closed persistence (surfaced write failure)', () => {
    resetTestDir();
    // Point the JobStore to a non-existent, invalid directory or read-only/closed location to force write failure
    const invalidPath = path.join(testDir, 'non_existent_folder_xyz', 'jobs.json');
    const store = new JobStore(invalidPath); // Note: path.join(testDir, 'non_existent_folder_xyz') does not exist

    const intent = { url: 'https://example.com', start: '0', end: '10', isAudio: false, outputPath: 'out.mp4' };
    
    // Expect createJob or save to throw an error immediately due to ENOENT (no such file or directory)
    assert.throws(() => {
        store.createJob(intent, {});
    }, /ENOENT|EACCES/, 'Writing to an invalid path must throw a write/rename error and fail-closed');
});

test('durable running & production-code output verification (success & failure)', () => {
    resetTestDir();
    const store = new JobStore(testDir);
    const outPathSuccess = path.join(testDir, 'success.mp4');
    const outPathMissing = path.join(testDir, 'missing.mp4');

    // Create success output file
    fs.writeFileSync(outPathSuccess, 'dummy-media-content');

    const intentSuccess = { url: 'https://example.com/video', start: '0', end: '10', isAudio: false, outputPath: outPathSuccess };
    const intentMissing = { url: 'https://example.com/video', start: '0', end: '10', isAudio: false, outputPath: outPathMissing };

    // 1. Success Job Flow
    const jobSuccess = store.createJob(intentSuccess, { yt_dlp: '1.0' });
    assert.strictEqual(jobSuccess.state, 'queued');

    // Transition to running (durable running)
    store.updateJob(jobSuccess.job_id, { state: 'running', started_at: new Date().toISOString() });
    
    // Check running state is persistent
    const reloadStore = new JobStore(testDir);
    assert.strictEqual(reloadStore.jobs[jobSuccess.job_id].state, 'running');

    // Run production-code success verification & completion
    store.completeJobSuccess(jobSuccess.job_id, outPathSuccess);

    // Verify it succeeded
    const reloadStore2 = new JobStore(testDir);
    assert.strictEqual(reloadStore2.jobs[jobSuccess.job_id].state, 'succeeded');
    assert.deepStrictEqual(reloadStore2.jobs[jobSuccess.job_id].verified_produced_files, [outPathSuccess]);

    // 2. Missing Output Job Flow (Failure)
    const jobMissing = store.createJob(intentMissing, { yt_dlp: '1.0' });
    store.updateJob(jobMissing.job_id, { state: 'running', started_at: new Date().toISOString() });

    // Run production-code success verification (which will fail due to missing output)
    store.completeJobSuccess(jobMissing.job_id, outPathMissing);

    // Verify it failed-closed and state transitioned to failed
    const reloadStore3 = new JobStore(testDir);
    assert.strictEqual(reloadStore3.jobs[jobMissing.job_id].state, 'failed');
    assert.strictEqual(reloadStore3.jobs[jobMissing.job_id].exit_code, -3);
    assert.ok(reloadStore3.jobs[jobMissing.job_id].safe_error_summary.includes('Verification failed'), 'Error summary should report verification failure');
});

test('equivalent-prior identification only while output still exists', () => {
    resetTestDir();
    const store = new JobStore(testDir);
    const outputPath = path.join(testDir, 'prior.mp4');
    fs.writeFileSync(outputPath, 'dummy-media-content');

    const intent = { url: 'https://example.com/video?token=abc', start: '0', end: '10', isAudio: false, outputPath: outputPath };

    // 1. First run: succeed it using production-code verification
    const job1 = store.createJob(intent, {});
    store.completeJobSuccess(job1.job_id, outputPath);

    // 2. Second run: prior output exists. Should identify prior_job_id
    const job2 = store.createJob(intent, {});
    assert.strictEqual(job2.prior_job_id, job1.job_id, 'Should identify the prior successful job ID');

    // 3. Delete prior output file
    fs.unlinkSync(outputPath);

    // 4. Third run: prior output is missing. Should NOT identify prior_job_id
    const job3 = store.createJob(intent, {});
    assert.strictEqual(job3.prior_job_id, null, 'Should not identify prior job ID because output was deleted');
});

// Cleanup test folder
test.after(() => {
    try {
        fs.rmSync(testDir, { recursive: true, force: true });
    } catch (_) {}
});
