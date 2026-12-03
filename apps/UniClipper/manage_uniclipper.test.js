const test = require('node:test');
const assert = require('node:assert');
const { spawnSync } = require('child_process');
const path = require('path');

test('PowerShell manager dry-run execution', () => {
    const scriptPath = path.join(__dirname, 'bin', 'manage_uniclipper.ps1');
    const res = spawnSync('powershell', [
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', scriptPath,
        'dry-run'
    ], { encoding: 'utf8' });

    assert.strictEqual(res.status, 0, `dry-run exited with code ${res.status}: ${res.stderr}`);
    assert.match(res.stdout, /UniClipper Manager Dry Run/);
    assert.match(res.stdout, /Would register protocol \(uniclipper:\/\/\):/);
    assert.match(res.stdout, /Would register context menus \(UniClipper\) for extensions:/);
    const expectedCommand = `"${path.join(__dirname, 'node_modules', 'electron', 'dist', 'electron.exe')}" "${path.join(__dirname, 'main.js')}" "%1"`;
    assert.ok(res.stdout.includes(expectedCommand), `dry-run did not report the direct Electron main.js command: ${res.stdout}`);
    assert.match(res.stdout, /Zero registry writes executed/);
});

test('PowerShell manager status check execution', () => {
    const scriptPath = path.join(__dirname, 'bin', 'manage_uniclipper.ps1');
    const res = spawnSync('powershell', [
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', scriptPath,
        'status'
    ], { encoding: 'utf8' });

    // Status returns 0 if zero drift, 1 if drift exists. In both cases it must execute cleanly and output status headers.
    assert.ok(res.status === 0 || res.status === 1, `status check unexpected return status: ${res.status}`);
    assert.match(res.stdout, /UniClipper Manager Status Check/);
    assert.match(res.stdout, /electron\.exe present at/);
    assert.match(res.stdout, /dist\/index\.html present at/);
});

test('PowerShell manager status fails on missing required values and passes after reinstall', {
    skip: process.env.ELECTRONCLIPPER_ALLOW_REGISTRY_MUTATION !== '1'
}, () => {
    const scriptPath = path.join(__dirname, 'bin', 'manage_uniclipper.ps1');
    const run = (action) => spawnSync('powershell', [
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', scriptPath,
        action
    ], { encoding: 'utf8' });
    const mutate = (script) => spawnSync('powershell', [
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-Command', script
    ], { encoding: 'utf8' });

    const baseline = run('install');
    assert.strictEqual(baseline.status, 0, `install failed: ${baseline.stderr}`);

    const removeRequiredValues = mutate(`
        $ErrorActionPreference = 'Stop'
        $protocol = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('SOFTWARE\\Classes\\uniclipper', $true)
        $protocol.DeleteValue('URL Protocol', $false)
        $protocol.DeleteValue('FriendlyTypeName', $false)
        $protocol.Close()
        $media = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('SOFTWARE\\Classes\\SystemFileAssociations\\.mp4\\shell\\UniClipper', $true)
        $media.DeleteValue('Icon', $false)
        $media.DeleteValue('', $false)
        $media.Close()
    `);

    const drift = run('status');
    const restored = run('install');
    const healthy = run('status');

    assert.strictEqual(removeRequiredValues.status, 0, `registry mutation failed: ${removeRequiredValues.stderr}`);
    assert.strictEqual(drift.status, 1, `status should fail for missing values: ${drift.stdout}\n${drift.stderr}`);
    assert.match(drift.stdout, /URL Protocol marker is not registered/);
    assert.match(drift.stdout, /Protocol FriendlyTypeName is not registered/);
    assert.match(drift.stdout, /Icon missing for \.mp4/);
    assert.match(drift.stdout, /Label missing for \.mp4/);
    assert.strictEqual(restored.status, 0, `restore install failed: ${restored.stderr}`);
    assert.strictEqual(healthy.status, 0, `status should pass after reinstall: ${healthy.stdout}\n${healthy.stderr}`);
});
