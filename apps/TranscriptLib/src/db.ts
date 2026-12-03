import { Database } from "bun:sqlite";
import { existsSync, mkdirSync } from "fs";
import { join } from "path";

export const ROOT = join(import.meta.dir, "..");

export type Dirs = { data: string; db: string; transcripts: string; readable: string };

/** Data folder is `data\` beside tlib.ts; TLIB_DATA overrides it (tests use a temp folder). */
export function dirsFor(data = process.env.TLIB_DATA || join(ROOT, "data")): Dirs {
  return {
    data,
    db: join(data, "transcripts.db"),
    transcripts: join(data, "Transcripts"),
    readable: join(data, "Readable"),
  };
}

/** mkdir -p that tolerates EEXIST; Bun throws it for existing folders on OneDrive (measured 2026-09-28). */
export function ensureDir(dir: string) {
  if (existsSync(dir)) return;
  try { mkdirSync(dir, { recursive: true }); } catch (e: any) { if (e?.code !== "EEXIST") throw e; }
}

const SCHEMA = `
  CREATE TABLE IF NOT EXISTS videos (
    id TEXT PRIMARY KEY,
    url TEXT UNIQUE NOT NULL,
    video_id TEXT NOT NULL,
    channel_name TEXT,
    video_title TEXT,
    thumbnail_url TEXT,
    created_at INTEGER DEFAULT (unixepoch())
  );

  CREATE TABLE IF NOT EXISTS segments (
    id TEXT PRIMARY KEY,
    video_id TEXT REFERENCES videos(id) ON DELETE CASCADE,
    text TEXT NOT NULL,
    start_time REAL,
    duration REAL
  );

  CREATE VIRTUAL TABLE IF NOT EXISTS segments_fts USING fts5(
    text, content='segments', content_rowid='rowid'
  );

  CREATE TRIGGER IF NOT EXISTS segments_ai AFTER INSERT ON segments BEGIN
    INSERT INTO segments_fts(rowid, text) VALUES (NEW.rowid, NEW.text);
  END;

  CREATE TRIGGER IF NOT EXISTS segments_ad AFTER DELETE ON segments BEGIN
    INSERT INTO segments_fts(segments_fts, rowid, text) VALUES('delete', OLD.rowid, OLD.text);
  END;
`;

/** Open for writing, creating the schema if needed. Pair every use with closeWrite(). */
export function openWrite(d: Dirs): Database {
  ensureDir(d.data);
  const db = new Database(d.db);
  db.exec("PRAGMA journal_mode = WAL;");
  db.exec(SCHEMA);
  return db;
}

/** Law 8: fold the WAL into the main file so OneDrive syncs one complete database. */
export function closeWrite(db: Database) {
  db.exec("PRAGMA wal_checkpoint(TRUNCATE);");
  db.close();
}

export function openRead(d: Dirs): Database {
  if (!existsSync(d.db)) throw new Error(`no library yet: ${d.db} does not exist`);
  return new Database(d.db, { readonly: true });
}
