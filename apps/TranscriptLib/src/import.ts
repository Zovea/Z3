import { existsSync } from "fs";
import { readFile, rename, rm } from "fs/promises";
import { join } from "path";
import { closeWrite, ensureDir, openRead, openWrite, type Dirs } from "./db";
import { parseVTT, type Seg } from "./vtt";

export type Meta = { title: string | null; channel: string | null; thumbnail: string };
export type Deps = {
  /** Writes <dest>.en.vtt for the video; throws with a one-line reason on failure. */
  fetchVtt: (videoId: string, dest: string) => Promise<void>;
  fetchMeta: (videoId: string) => Promise<Meta>;
};

export function extractVideoId(input: string): string | null {
  let u: URL;
  try { u = new URL(input); } catch { return null; }
  const host = u.hostname.replace(/^www\.|^m\./, "");
  let id: string | null = null;
  if (host === "youtube.com") {
    id = u.pathname === "/watch" ? u.searchParams.get("v")
      : (u.pathname.match(/^\/(?:embed|shorts|live)\/([^/]+)/)?.[1] ?? null);
  } else if (host === "youtu.be") {
    id = u.pathname.slice(1).split("/")[0] || null;
  }
  return id && /^[A-Za-z0-9_-]{11}$/.test(id) ? id : null;
}

const newId = () => Math.random().toString(36).substring(2, 15);

export async function ytdlpFetchVtt(videoId: string, dest: string): Promise<void> {
  let proc;
  try {
    proc = Bun.spawn(
      ["yt-dlp", "--no-cache-dir", "--write-auto-sub", "--sub-lang", "en-orig", "--skip-download", "--sub-format", "vtt",
        "-o", dest, `https://www.youtube.com/watch?v=${videoId}`],
      { stdout: "ignore", stderr: "pipe" },
    );
  } catch (e) {
    throw new Error(`yt-dlp is not installed or not on PATH (${e instanceof Error ? e.message : e})`);
  }
  const [code, err] = await Promise.all([proc.exited, new Response(proc.stderr).text()]);
  if (code !== 0) {
    const last = err.trim().split("\n").filter(Boolean).pop() ?? "";
    throw new Error(`yt-dlp exited ${code}${last ? `: ${last}` : ""}`);
  }
  const enVtt = `${dest}.en.vtt`;
  const enOrigVtt = `${dest}.en-orig.vtt`;
  if (!existsSync(enVtt) && existsSync(enOrigVtt)) {
    await rename(enOrigVtt, enVtt);
  } else if (existsSync(enOrigVtt)) {
    await rm(enOrigVtt, { force: true });
  }
}

export async function oembedMeta(videoId: string): Promise<Meta> {
  const thumb = `https://img.youtube.com/vi/${videoId}/hqdefault.jpg`;
  if (process.env.TLIB_OFFLINE) return { title: null, channel: null, thumbnail: thumb };
  try {
    const res = await fetch(`https://www.youtube.com/oembed?url=https://www.youtube.com/watch?v=${videoId}&format=json`);
    if (!res.ok) throw new Error(String(res.status));
    const data: any = await res.json();
    return { title: data.title || null, channel: data.author_name || null, thumbnail: data.thumbnail_url || thumb };
  } catch {
    return { title: null, channel: null, thumbnail: thumb };
  }
}

export const realDeps: Deps = { fetchVtt: ytdlpFetchVtt, fetchMeta: oembedMeta };

export type ImportResult = { videoId: string; title: string | null; segments: number; already: boolean };

/** Laws 1-4 and 8. Throws Error(one-line reason) on failure and writes no row. */
export async function importVideo(d: Dirs, url: string, deps: Deps = realDeps): Promise<ImportResult> {
  const videoId = extractVideoId(url);
  if (!videoId) throw new Error(`not a YouTube video URL: ${url}`);

  if (existsSync(d.db)) {
    const db = openRead(d); try {
      const have = db.query("SELECT id FROM videos WHERE video_id = ?").get(videoId) as { id: string } | null;
      if (have) return { videoId, title: null, segments: (db.query("SELECT COUNT(*) AS n FROM segments WHERE video_id = ?").get(have.id) as { n: number }).n, already: true };
    } finally { db.close(); } }

  const base = join(d.transcripts, videoId);
  const vttPath = `${base}.en.vtt`;
  const cached = existsSync(vttPath);
  let segs: Seg[];

  ensureDir(d.transcripts);
  if (!cached) await deps.fetchVtt(videoId, base);
  try {
    if (!existsSync(vttPath)) throw new Error("no English caption track was saved for this video");
    segs = parseVTT(await readFile(vttPath, "utf-8"));
    if (segs.length === 0) throw new Error("caption file has no text");
  } catch (e) {
    if (!cached) await rm(vttPath, { force: true });
    throw e;
  }

  const meta = await deps.fetchMeta(videoId);
  const db = openWrite(d);
  try {
    const id = newId();
    const insertSeg = db.prepare("INSERT INTO segments (id, video_id, text, start_time, duration) VALUES (?, ?, ?, ?, ?)");
    db.transaction(() => {
      db.run(
        "INSERT INTO videos (id, url, video_id, channel_name, video_title, thumbnail_url) VALUES (?, ?, ?, ?, ?, ?)",
        [id, `https://www.youtube.com/watch?v=${videoId}`, videoId, meta.channel, meta.title, meta.thumbnail],
      );
      for (const s of segs) insertSeg.run(newId(), id, s.text, s.offset, s.duration);
    })();
  } finally {
    closeWrite(db);
  }
  return { videoId, title: meta.title, segments: segs.length, already: false };
}
