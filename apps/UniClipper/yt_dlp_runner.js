// Serialize executable access, including the complete version/update/version swap.
// Sharing the update promise also prevents several failed requests running -U.
function createYtDlpRunner(runProcess, executable) {
    let tail = Promise.resolve();
    let updateInFlight = null;
    const enqueue = (operation) => {
        const result = tail.then(operation);
        tail = result.catch(() => {});
        return result;
    };
    return {
        run: (args) => enqueue(() => runProcess(executable, args)),
        update: () => {
            if (!updateInFlight) {
                updateInFlight = enqueue(async () => {
                    const before = await runProcess(executable, ['--version']);
                    const update = await runProcess(executable, ['-U']);
                    if (update.code !== 0) throw new Error(`Update failed: ${(update.stdout + update.stderr).trim()}`);
                    const after = await runProcess(executable, ['--version']);
                    return { oldVersion: before.stdout.trim(), newVersion: after.stdout.trim(), output: (update.stdout + update.stderr).trim() };
                }).finally(() => { updateInFlight = null; });
            }
            return updateInFlight;
        }
    };
}

module.exports = { createYtDlpRunner };
