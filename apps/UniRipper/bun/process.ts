export interface CommandResult {
  exitCode: number;
  stdout: string;
  stderr: string;
}

export interface CommandOptions {
  signal?: AbortSignal;
  timeoutMs?: number;
  cwd?: string;
  onProgress?: (message: string) => void;
}

export type CommandRunner = (command: readonly string[], options?: CommandOptions) => Promise<CommandResult>;

export class UniRipperError extends Error {
  constructor(message: string, public readonly code: string, options?: ErrorOptions) {
    super(message, options);
    this.name = "UniRipperError";
  }
}

/** Drain pipes continuously, retaining a bounded tail rather than unbounded logs. */
async function readTail(stream: ReadableStream<Uint8Array>, limit = 256 * 1024, onProgress?: (message: string) => void): Promise<string> {
  const reader = stream.getReader();
  const decoder = new TextDecoder();
  let result = "";
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      result = (result + decoder.decode(value, { stream: true })).slice(-limit);
      const progress = result.match(/\[download\][^\r\n]*\d+(?:\.\d+)?%[^\r\n]*/g)?.at(-1);
      if (progress) onProgress?.(progress.slice(0, 240));
    }
    return (result + decoder.decode()).slice(-limit);
  } finally {
    reader.releaseLock();
  }
}

/** argv is never passed through a shell. On POSIX, cancel the whole process group. */
export const runCommand: CommandRunner = async (command, options = {}) => {
  if (options.signal?.aborted) throw new UniRipperError("Operation cancelled.", "CANCELLED");
  if (!command.length || !command[0]) throw new UniRipperError("Empty tool command.", "INVALID_TOOL");
  const timeoutMs = options.timeoutMs ?? 15 * 60_000;
  if (!Number.isSafeInteger(timeoutMs) || timeoutMs <= 0 || timeoutMs > 2_147_483_647) {
    throw new UniRipperError("Timeout must be an integer between 1 and 2147483647 milliseconds.", "INVALID_TIMEOUT");
  }
  let child;
  try {
    child = Bun.spawn([...command], {
      cwd: options.cwd,
      stdin: "ignore", stdout: "pipe", stderr: "pipe",
      detached: process.platform !== "win32",
      windowsHide: true,
    });
  } catch (cause) {
    throw new UniRipperError(`Could not start ${command[0]}. Install it or set its executable path.`, "TOOL_UNAVAILABLE", { cause });
  }
  let stopped: "CANCELLED" | "TIMEOUT" | undefined;
  const stop = (reason: typeof stopped) => {
    stopped ??= reason;
    try {
      if (process.platform !== "win32") process.kill(-child.pid, "SIGKILL");
      else {
        Bun.spawnSync([`${process.env.SystemRoot || "C:\\Windows"}\\System32\\taskkill.exe`, "/PID", String(child.pid), "/T", "/F"], { windowsHide: true, stdout: "ignore", stderr: "ignore" });
        child.kill("SIGKILL");
      }
    } catch { /* A process that already exited needs no signal. */ }
  };
  const onAbort = () => stop("CANCELLED");
  options.signal?.addEventListener("abort", onAbort, { once: true });
  if (options.signal?.aborted) onAbort();
  const timer = setTimeout(() => stop("TIMEOUT"), timeoutMs);
  try {
    const [exitCode, stdout, stderr] = await Promise.all([
      child.exited, readTail(child.stdout, undefined, options.onProgress), readTail(child.stderr, undefined, options.onProgress),
    ]);
    if (stopped) throw new UniRipperError(stopped === "TIMEOUT" ? "Tool execution timed out." : "Operation cancelled.", stopped);
    return { exitCode, stdout, stderr };
  } finally {
    clearTimeout(timer);
    options.signal?.removeEventListener("abort", onAbort);
  }
};

export async function runChecked(
  runner: CommandRunner, command: readonly string[], options?: CommandOptions,
): Promise<CommandResult> {
  const result = await runner(command, options);
  if (result.exitCode !== 0) {
    const detail = result.stderr.trim().slice(-2000) || result.stdout.trim().slice(-2000);
    throw new UniRipperError(`${command[0]} failed (exit ${result.exitCode}).${detail ? `\n${detail}` : ""}`, "TOOL_FAILED");
  }
  return result;
}
