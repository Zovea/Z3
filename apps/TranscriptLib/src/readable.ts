import { existsSync } from "fs";
import { readFile, writeFile } from "fs/promises";
import { join } from "path";
import { ensureDir, openRead, type Dirs } from "./db";
import { fmtTime } from "./read";

type Line = { start: number; end: number; text: string };

const PARA_WORDS = 80;      // start a new paragraph once this many words are in it
const SENTENCE_WORDS = 30;  // auto-captions carry no punctuation, so cap a "sentence" here
const PARAS_PER_SECTION = 6;

function stamp(t: string): number {
  const p = t.replace(",", ".").split(":");
  const [h, m, s] = p.length === 2 ? ["0", p[0], p[1]] : [p[0], p[1], p[2]];
  return +h * 3600 + +m * 60 + parseFloat(s);
}

function clean(text: string): string {
  return text
    .replace(/<[^>]+>/g, "")
    .replace(/\[(music|applause|laughter)\]/gi, "")
    .replace(/\s{2,}/g, " ")
    .trim();
}

/** Line-level parse of a VTT/SRT: keeps each caption line so roll-up repeats can be removed. */
export function captionLines(content: string): Line[] {
  const out: Line[] = [];
  let start = 0, end = 0;
  for (const raw of content.split("\n")) {
    const line = raw.trim();
    if (line.includes("-->")) {
      const [a, b] = line.split("-->").map((s) => s.trim().split(" ")[0]);
      start = stamp(a); end = stamp(b);
      continue;
    }
    if (!line || /^(WEBVTT|Kind:|Language:|NOTE)/.test(line) || /^\d+$/.test(line)) continue;
    const text = clean(line);
    if (text) out.push({ start, end, text });
  }
  return out;
}

export function dedupe(lines: Line[]): Line[] {
  const out: Line[] = [];
  for (const cur of lines) {
    const last = out[out.length - 1];
    if (last && cur.start <= last.end &&
        (cur.text === last.text || last.text.includes(cur.text))) {
      last.end = Math.max(last.end, cur.end);
      continue;
    }
    out.push(cur);
  }
  return out;
}

export function paragraphs(lines: Line[]): { at: number; text: string }[] {
  // Group caption lines into sentences: end on punctuation, or at SENTENCE_WORDS words.
  const sentences: { at: number; text: string; words: number; end: number }[] = [];
  let buf: string[] = [], at = 0, end = 0, words = 0;
  const flush = () => {
    if (buf.length) sentences.push({ at, text: buf.join(" "), words, end });
    buf = []; words = 0;
  };
  for (const l of lines) {
    if (!buf.length) at = l.start;
    buf.push(l.text); end = l.end; words += l.text.split(/\s+/).length;
    if (/[.!?]["')\]]*$/.test(l.text) || words >= SENTENCE_WORDS) flush();
  }
  flush();

  const out: { at: number; text: string }[] = [];
  let cur: string[] = [], curAt = 0, curWords = 0, prevEnd = 0;
  for (const s of sentences) {
    const gap = s.at - prevEnd;
    const speaker = /^(>>|- )/.test(s.text);
    if (cur.length && (curWords >= PARA_WORDS || speaker || gap > 1.5 || (curWords >= 50 && gap > 0.5))) {
      out.push({ at: curAt, text: cur.join(" ") });
      cur = []; curWords = 0;
    }
    if (!cur.length) curAt = s.at;
    cur.push(s.text); curWords += s.words; prevEnd = s.end;
  }
  if (cur.length) out.push({ at: curAt, text: cur.join(" ") });
  return out;
}

/** Law 6: `# <stored title>` heading, then timestamped paragraphs grouped into sections. */
export async function writeReadable(d: Dirs, id: string): Promise<{ path: string; paragraphs: number; sections: number }> {
  const key = id.replace(/\.(en\.)?(vtt|srt|md)$/, "");
  const db = openRead(d);
  let row: any, dbSegs: Line[] = [];
  try {
    row = db.query("SELECT id, video_id, video_title, channel_name FROM videos WHERE video_id = ? OR id = ?").get(key, key);
    if (row) dbSegs = (db.query("SELECT text, start_time, duration FROM segments WHERE video_id = ? ORDER BY rowid").all(row.id) as any[])
      .map((s) => ({ text: s.text, start: s.start_time, end: s.start_time + s.duration }));
  } finally { db.close(); }
  if (!row) throw new Error(`no video with id ${key} in the library`);
  if (!row.video_title) throw new Error(`video ${row.video_id} has no stored title; readable output needs the real title`);

  const vtt = join(d.transcripts, `${row.video_id}.en.vtt`);
  const lines = dedupe(existsSync(vtt) ? captionLines(await readFile(vtt, "utf-8")) : dbSegs);
  const paras = paragraphs(lines);
  if (!paras.length) throw new Error(`video ${row.video_id} has no caption text`);

  const md = [`# ${row.video_title}`, ""];
  if (row.channel_name) md.push(`**Channel:** ${row.channel_name}`);
  md.push(`**Source:** [YouTube](https://www.youtube.com/watch?v=${row.video_id})`, "", "---", "");
  let sections = 0;
  paras.forEach((p, i) => {
    if (i % PARAS_PER_SECTION === 0) { sections++; md.push(`## Part ${sections} (${fmtTime(p.at)})`, ""); }
    md.push(`**[${fmtTime(p.at)}]** ${p.text}`, "");
  });

  ensureDir(d.readable);
  const path = join(d.readable, `${row.video_id}.md`);
  await writeFile(path, md.join("\n"), "utf-8");
  return { path, paragraphs: paras.length, sections };
}
