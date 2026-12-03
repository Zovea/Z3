import { link, lstat, mkdir, mkdtemp, readdir, realpath, rm, stat } from "node:fs/promises";
import { basename, extname, isAbsolute, join, relative, resolve, sep } from "node:path";
import { runChecked, runCommand, UniRipperError, type CommandOptions, type CommandRunner } from "./process.ts";

export { UniRipperError } from "./process.ts";
export type MediaMode = "mp3" | "video";
export interface ToolCommands {
  ytDlp: readonly string[];
  ffmpeg: readonly string[];
  ffprobe: readonly string[];
}
export interface DownloadOptions extends CommandOptions {
  url: string;
  mode?: MediaMode;
  outputDir?: string;
  tools?: Partial<ToolCommands>;
}
export interface MediaFile {
  name: string;
  path: string;
  bytes: number;
  modifiedAt: string;
}
export interface MediaProbe {
  streams: Array<{ codec_type?: string; codec_name?: string; bit_rate?: string; sample_rate?: string; disposition?: { attached_pic?: number } }>;
  format?: { duration?: string; bit_rate?: string; format_name?: string };
}
export interface DownloadResult extends MediaFile {
  url: string;
  mode: MediaMode;
  probe: MediaProbe;
}

export const DEFAULT_OUTPUT_DIR = "downloads";
export const MP3_BITRATE = 192_000;
const FILE_MARKER = "UNIRIPPER_FILE=";
const mediaExtensions = new Set([".mp3", ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi", ".flv", ".ogg", ".opus", ".m4a", ".wav", ".ts", ".m2ts", ".3gp", ".mpeg", ".mpg", ".wmv", ".asf", ".f4v", ".ogv", ".mpe", ".vob", ".mxf", ".3g2", ".mka", ".aac", ".flac", ".aiff", ".wma", ".weba", ".f4a"]);

export function validateUrl(value: string): string {
  if (!value || value !== value.trim() || /[\u0000-\u0020\u007f]/.test(value)) {
    throw new UniRipperError("Provide one valid HTTP or HTTPS media URL without spaces or control characters.", "INVALID_URL");
  }
  let url: URL;
  try { url = new URL(value); } catch { throw new UniRipperError("Provide a complete HTTP or HTTPS media URL.", "INVALID_URL"); }
  if (!["http:", "https:"].includes(url.protocol) || !url.hostname || url.username || url.password) {
    throw new UniRipperError("Only HTTP or HTTPS URLs without embedded credentials are supported.", "INVALID_URL");
  }
  return value;
}

export function toolCommands(overrides: Partial<ToolCommands> = {}): ToolCommands {
  const tools = {
    ytDlp: overrides.ytDlp ?? [process.env.YTDLP_BIN || "yt-dlp"],
    ffmpeg: overrides.ffmpeg ?? [process.env.FFMPEG_BIN || "ffmpeg"],
    ffprobe: overrides.ffprobe ?? [process.env.FFPROBE_BIN || "ffprobe"],
  };
  for (const command of Object.values(tools)) {
    if (!command.length || command.some((arg) => typeof arg !== "string" || !arg || arg.includes("\0"))) {
      throw new UniRipperError("Each tool needs a nonempty executable and valid arguments.", "INVALID_TOOL");
    }
  }
  if (tools.ffmpeg.length !== 1) throw new UniRipperError("ffmpeg must be a single executable path so yt-dlp can also use it for merging.", "INVALID_TOOL");
  for (const key of ["ytDlp", "ffmpeg", "ffprobe"] as const) {
    const [executable, ...args] = tools[key];
    if (executable!.includes("/") || executable!.includes("\\")) tools[key] = [resolve(executable!), ...args];
  }
  return tools;
}

export function buildDownloadArgs(url: string, mode: MediaMode, stagingDir: string, ffmpegLocation?: string): string[] {
  return [
    "--ignore-config", "--no-plugin-dirs", "--no-cache-dir",
    "--no-playlist", "--playlist-items", "1", "--no-progress", "--newline",
    "--no-simulate", "--no-overwrites", "--restrict-filenames",
    "--socket-timeout", "30", "--retries", "2", "--fragment-retries", "2",
    "--paths", stagingDir, "--output", "%(title).140B [%(id).60B].%(ext)s",
    "--format", mode === "mp3" ? "bestaudio/best" : "bestvideo*+bestaudio/best",
    ...(mode === "video" ? ["--merge-output-format", "mkv"] : []),
    ...(ffmpegLocation ? ["--ffmpeg-location", ffmpegLocation] : []),
    "--print", `after_move:${FILE_MARKER}%(filepath)j`, "--", url,
  ];
}

export function buildMp3Args(source: string, output: string): string[] {
  return ["-hide_banner", "-loglevel", "error", "-nostdin", "-n", "-i", source,
    "-map", "0:a:0", "-vn", "-codec:a", "libmp3lame", "-b:a", "192k", "-ar", "44100",
    "-map_metadata", "0", "-f", "mp3", output];
}

export async function probeMedia(path: string, tools: ToolCommands, runner: CommandRunner = runCommand, options?: CommandOptions): Promise<MediaProbe> {
  const result = await runChecked(runner, [...tools.ffprobe, "-v", "error", "-show_streams", "-show_format", "-of", "json", path], options);
  try {
    const parsed: unknown = JSON.parse(result.stdout);
    if (!parsed || typeof parsed !== "object" || !("streams" in parsed) || !Array.isArray(parsed.streams)
      || parsed.streams.some((stream) => !stream || typeof stream !== "object")) throw new Error("No stream data");
    return parsed as MediaProbe;
  } catch (cause) {
    throw new UniRipperError("ffprobe returned invalid media metadata.", "INVALID_MEDIA", { cause });
  }
}

async function ensureStagedFile(path: string, stagingDir: string): Promise<string> {
  if (!isAbsolute(path)) throw new UniRipperError("Downloader returned a non-absolute file path.", "INVALID_OUTPUT");
  const info = await lstat(path);
  const canonical = await realpath(path);
  const within = relative(await realpath(stagingDir), canonical);
  if (!info.isFile() || info.isSymbolicLink() || info.size === 0 || !within || within === ".." || within.startsWith(`..${sep}`) || isAbsolute(within)) {
    throw new UniRipperError("Downloader output is empty, unsafe, or outside the job directory.", "INVALID_OUTPUT");
  }
  return canonical;
}

function downloadedPath(stdout: string): string {
  const values = stdout.split(/\r?\n/).filter((line) => line.startsWith(FILE_MARKER));
  if (values.length !== 1) throw new UniRipperError("Expected exactly one completed download.", "INVALID_OUTPUT");
  try {
    const path: unknown = JSON.parse(values[0]!.slice(FILE_MARKER.length));
    if (typeof path !== "string") throw new Error("Not a string");
    return path;
  } catch (cause) { throw new UniRipperError("Downloader returned an invalid output path.", "INVALID_OUTPUT", { cause }); }
}

async function describeFile(path: string): Promise<MediaFile> {
  const info = await stat(path);
  return { name: basename(path), path, bytes: info.size, modifiedAt: info.mtime.toISOString() };
}

/** Atomic, no-clobber publication on the same filesystem; concurrent jobs get distinct names. */
async function publishFile(source: string, outputDir: string, filename: string): Promise<string> {
  const extension = extname(filename);
  const stem = filename.slice(0, filename.length - extension.length);
  for (let suffix = 0; suffix < 10_000; suffix++) {
    const destination = join(outputDir, suffix ? `${stem} (${suffix})${extension}` : filename);
    try { await link(source, destination); return destination; }
    catch (error) { if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error; }
  }
  throw new UniRipperError("Too many files with the same name in the output directory.", "NAME_COLLISION");
}

export async function downloadMedia(options: DownloadOptions, runner: CommandRunner = runCommand): Promise<DownloadResult> {
  const url = validateUrl(options.url);
  const mode = options.mode ?? "video";
  if (mode !== "mp3" && mode !== "video") throw new UniRipperError("Mode must be mp3 or video.", "INVALID_MODE");
  if (options.signal?.aborted) throw new UniRipperError("Operation cancelled.", "CANCELLED");
  const outputDir = resolve(options.outputDir ?? DEFAULT_OUTPUT_DIR);
  const tools = toolCommands(options.tools);
  await mkdir(outputDir, { recursive: true });
  const stagingDir = await mkdtemp(join(outputDir, ".uniripper-"));
  const commandOptions: CommandOptions = { signal: options.signal, timeoutMs: options.timeoutMs, cwd: stagingDir, onProgress: options.onProgress };
  try {
    // Fail before spending bandwidth if a required dependency cannot start.
    await runChecked(runner, [...tools.ffprobe, "-version"], commandOptions);
    await runChecked(runner, [...tools.ffmpeg, "-version"], commandOptions);
    const ffmpegLocation = Bun.which(tools.ffmpeg[0]!) ?? tools.ffmpeg[0]!;
    options.onProgress?.("Downloading");
    const args = buildDownloadArgs(url, mode, stagingDir, ffmpegLocation).filter((arg) => !options.onProgress || arg !== "--no-progress");
    if (options.onProgress) args.unshift("--progress", "--progress-delta", "1");
    const download = await runChecked(runner, [...tools.ytDlp, ...args], commandOptions);
    const source = await ensureStagedFile(downloadedPath(download.stdout), stagingDir);
    let resultFile = source;
    let filename = basename(source);
    if (mode === "mp3") {
      options.onProgress?.("Converting to MP3 192 kbps");
      resultFile = join(stagingDir, "converted.mp3");
      await runChecked(runner, [...tools.ffmpeg, ...buildMp3Args(source, resultFile)], commandOptions);
      await ensureStagedFile(resultFile, stagingDir);
      filename = `${basename(source, extname(source))}.mp3`;
    }
    options.onProgress?.("Checking completed media");
    const probe = await probeMedia(resultFile, tools, runner, commandOptions);
    if (mode === "mp3") {
      const audio = probe.streams.filter((stream) => stream.codec_type === "audio");
      if (audio.length !== 1 || audio[0]!.codec_name !== "mp3" || Number(audio[0]!.bit_rate) !== MP3_BITRATE || probe.streams.some((stream) => stream.codec_type === "video")) {
        throw new UniRipperError("Output is not a verified audio-only MP3 at 192000 bit/s.", "INVALID_MEDIA");
      }
    } else if (!probe.streams.some((stream) => stream.codec_type === "video" && !stream.disposition?.attached_pic)) {
      throw new UniRipperError("This URL produced no video stream. Try --mp3 for audio.", "INVALID_MEDIA");
    }
    if (options.signal?.aborted) throw new UniRipperError("Operation cancelled.", "CANCELLED");
    const path = await publishFile(resultFile, outputDir, filename);
    return { ...await describeFile(path), mode, url, probe };
  } finally {
    await rm(stagingDir, { recursive: true, force: true });
  }
}

export async function listOutputFiles(outputDir = DEFAULT_OUTPUT_DIR): Promise<MediaFile[]> {
  const directory = resolve(outputDir);
  let entries;
  try { entries = await readdir(directory, { withFileTypes: true }); }
  catch (error) { if ((error as NodeJS.ErrnoException).code === "ENOENT") return []; throw error; }
  const files: MediaFile[] = [];
  for (const entry of entries) {
    if (!entry.isFile() || entry.name.startsWith(".") || !mediaExtensions.has(extname(entry.name).toLowerCase())) continue;
    try { files.push(await describeFile(join(directory, entry.name))); }
    catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
  }
  return files.sort((a, b) => a.name.localeCompare(b.name));
}
