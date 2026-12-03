import { readdir } from "node:fs/promises";
import { resolve } from "node:path";
export async function files(folder: string) {
  const entries = await readdir(resolve(folder),{withFileTypes:true});
  return entries.map(e=>({name:e.name,kind:e.isDirectory()?"folder":e.isFile()?"file":"other"}))
    .sort((a,b)=>a.kind===b.kind?a.name.localeCompare(b.name):a.kind==="folder"?-1:b.kind==="folder"?1:a.kind.localeCompare(b.kind));
}
if (import.meta.main) console.log(JSON.stringify(await files(Bun.argv[2] || "."),null,2));
