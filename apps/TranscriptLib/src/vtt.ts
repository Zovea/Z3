export type Seg = { text: string; offset: number; duration: number };

const TIMING = /(?:(\d{2}):)?(\d{2}):(\d{2}\.\d{3})\s*-->\s*(?:(\d{2}):)?(\d{2}):(\d{2}\.\d{3})/;

function seconds(h: string | undefined, m: string, s: string): number {
  return (h ? parseInt(h) : 0) * 3600 + parseInt(m) * 60 + parseFloat(s);
}

/** Every cue in the file, blank or not, in order. */
export function parseCues(content: string): Seg[] {
  const lines = content.split("\n");
  const cues: Seg[] = [];
  let i = 0;
  while (i < lines.length) {
    const m = lines[i].match(TIMING);
    if (!m) { i++; continue; }
    const start = seconds(m[1], m[2], m[3]);
    const end = seconds(m[4], m[5], m[6]);
    i++;
    const textLines: string[] = [];
    while (i < lines.length && lines[i].trim() && !lines[i].includes("-->")) {
      const clean = lines[i]
        .replace(/<\d{2}:\d{2}:\d{2}\.\d{3}>/g, "")
        .replace(/<\/?c>/g, "")
        .trim();
      if (clean) textLines.push(clean);
      i++;
    }
    cues.push({ text: textLines.join(" ").trim(), offset: start, duration: end - start });
  }
  return cues;
}

/** Law 2: segments are the cues minus blank cues and cues repeating the previous cue's text. */
export function parseVTT(content: string): Seg[] {
  const out: Seg[] = [];
  let prev: string | null = null;
  for (const cue of parseCues(content)) {
    if (cue.text && cue.text !== prev) out.push(cue);
    prev = cue.text;
  }
  return out;
}
