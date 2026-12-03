import { homedir } from "node:os";
import { join,resolve } from "node:path";
import { spawn } from "node:child_process";
import { listOutputFiles, downloadMedia } from "./bun/uniripper";

export const usage = "list [folder] | mp3 <URL> [folder] | video <URL> [folder] | portable <command> [arguments]";
export async function run(args: string[], app?: string) {
  const [action,value,folder] = args;
  const downloads = join(homedir(),"Downloads");
  if (action === "list") return listOutputFiles(resolve(value || downloads));
  if (action === "mp3" || action === "video") {
    if (!value) throw Error(usage);
    const tools = app && join(app,"tools");
    const ytDlp = tools && [join(tools,"yt-dlp.exe"),"--js-runtimes","deno:"+join(tools,"deno","deno.exe")];
    return downloadMedia({url:value, mode:action, outputDir:resolve(folder || downloads),
      ...(tools && { tools:{ ytDlp:ytDlp!, ffmpeg:[join(tools,"ffmpeg.exe")], ffprobe:[join(tools,"ffprobe.exe")] } })});
  }
  if(action === "portable" && app) {
    const command = join(process.env.SystemRoot || "C:/Windows","System32/WindowsPowerShell/v1.0/powershell.exe");
    const child = spawn(command,["-NoProfile","-ExecutionPolicy","Bypass","-File",join(app,"UniRipper.ps1"),...args.slice(1)],{cwd:app,stdio:"inherit",shell:false});
    const code = await new Promise<number|null>((resolve,reject)=>{child.once("error",reject);child.once("exit",resolve);});
    if(code!==0) throw Error("UniRipper exited with code "+code);
    return;
  }
  throw Error(usage);
}
if (import.meta.main) console.log(JSON.stringify(await run(Bun.argv.slice(2),process.env.UNIRIPPER_APP_ROOT),null,2));
