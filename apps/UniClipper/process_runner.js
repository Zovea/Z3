const { spawn } = require('child_process');
const runningProcesses = new Set();
let stopping = false;

function terminateProcessTree(proc) {
    if (process.platform !== 'win32' || !proc.pid) {
        proc.kill();
        return Promise.resolve();
    }
    // Windows bundled executables can leave a worker holding the parent's pipes.
    // Kill the tree before releasing the executable queue, not just the parent.
    return new Promise(resolve => {
        const killer = spawn('taskkill.exe', ['/PID', String(proc.pid), '/T', '/F'], { windowsHide: true, stdio: 'ignore' });
        const deadline = setTimeout(() => { killer.kill(); proc.kill(); resolve(); }, 5000);
        const finish = () => { clearTimeout(deadline); resolve(); };
        killer.on('error', () => { proc.kill(); finish(); });
        killer.on('close', code => { if (code !== 0) proc.kill(); finish(); });
    });
}

function runProcess(exe, args, { timeoutMs = 0 } = {}) {
    if (stopping) return Promise.reject(new Error('App is reloading'));
    return new Promise((resolve, reject) => {
        const proc = spawn(exe, args, { windowsHide: true });
        let stdout = '', stderr = '', timedOut = false, settled = false;
        const finish = (code) => {
            if (settled) return;
            settled = true;
            runningProcesses.delete(stop);
            if (timer) clearTimeout(timer);
            resolve({ code, stdout, stderr });
        };
        const stop = async (message = `Command timed out after ${timeoutMs}ms`) => {
            timedOut = true;
            if (timer) clearTimeout(timer);
            stderr += `\n${message}`;
            await terminateProcessTree(proc);
            // Never depend on close: a detached descendant can retain stdio.
            proc.stdout.destroy();
            proc.stderr.destroy();
            proc.unref();
            finish(null);
        };
        const timer = timeoutMs ? setTimeout(() => void stop(), timeoutMs) : null;
        runningProcesses.add(stop);
        proc.stdout.on('data', data => stdout += data);
        proc.stderr.on('data', data => stderr += data);
        proc.on('close', code => { if (!timedOut) finish(code); });
        proc.on('error', error => {
            if (settled || timedOut) return;
            settled = true;
            runningProcesses.delete(stop);
            if (timer) clearTimeout(timer);
            reject(error);
        });
    });
}

async function stopRunningProcesses() {
    stopping = true;
    await Promise.all(Array.from(runningProcesses, stop => stop('Command cancelled for app reload')));
}

module.exports = { runProcess, stopRunningProcesses };
