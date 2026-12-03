import { spawn } from "node:child_process";
import { resolve } from "node:path";
export async function openEditor(exe: string, source?: string) {
  const child = spawn(resolve(exe),source ? [source] : [],{detached:true,stdio:"ignore",shell:false});
  await new Promise<void>((done,fail)=>{child.once("error",fail);child.once("spawn",done);});
  child.unref();
}
if (import.meta.main) await openEditor(process.env.UNICLIPPER_EXE || "UniClipper.exe",Bun.argv[2]);
