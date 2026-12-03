import { openRead, type Dirs } from "./db";

export function fmtTime(sec: number): string {
  const h = Math.floor(sec / 3600), m = Math.floor((sec % 3600) / 60), s = Math.floor(sec % 60);
  const mm = String(m).padStart(h ? 2 : 1, "0"), ss = String(s).padStart(2, "0");
  return h ? `${h}:${mm}:${ss}` : `${mm}:${ss}`;
}

export type VideoRow = { video_id: string; video_title: string | null; channel_name: string | null; segments: number };

export function listVideos(d: Dirs): VideoRow[] {
  const db = openRead(d);
  try {
    return db.query(`
      SELECT v.video_id, v.video_title, v.channel_name, COUNT(s.id) AS segments
      FROM videos v LEFT JOIN segments s ON s.video_id = v.id
      GROUP BY v.id ORDER BY v.created_at DESC, v.video_id
    `).all() as VideoRow[];
  } finally { db.close(); }
}

export type Hit = { text: string; start_time: number; video_id: string; video_title: string | null; channel_name: string | null };

/** Bare words are each quoted (AND); a query containing a double quote is passed to FTS5 as written. */
export function ftsQuery(q: string): string {
  return q.includes('"') ? q : q.split(/\s+/).filter(Boolean).map((t) => `"${t}"`).join(" ");
}

export function searchSegments(d: Dirs, term: string, limit = 20): Hit[] {
  const db = openRead(d);
  try {
    return db.query(`
      SELECT s.text, s.start_time, v.video_id, v.video_title, v.channel_name
      FROM segments_fts
      JOIN segments s ON segments_fts.rowid = s.rowid
      JOIN videos v ON s.video_id = v.id
      WHERE segments_fts MATCH ?
      ORDER BY rank LIMIT ?
    `).all(ftsQuery(term), limit) as Hit[];
  } finally { db.close(); }
}
