import { spawn } from "node:child_process";
import { join } from "node:path";
import { connect } from "node:net";

export async function state(): Promise<string> {
  return new Promise((resolve, reject) => {
    const pipe = connect("\\\\.\\pipe\\SpeakerBlast.Control");
    let reply = "";
    pipe.setEncoding("utf8");
    pipe.setTimeout(4000, () => pipe.destroy(new Error("The mixer did not answer.")));
    pipe.on("connect", () => pipe.write("state\n"));
    pipe.on("data", chunk => {
      reply += chunk;
      if (reply.length > 1048576) return pipe.destroy(new Error("Invalid mixer reply."));
      if (!reply.includes("\n")) return;
      pipe.end();
      try { resolve(JSON.stringify(JSON.parse(reply.split("\n")[0]), null, 2)); }
      catch { reject(new Error("The mixer did not return a state reading.")); }
    });
    pipe.on("error", error => reject(error));
    pipe.on("close", () => reject(new Error("The mixer closed without a reading.")));
  });
}

export async function openMixer(folder: string, settings: string) {
  const exe = join(folder, "runtime", "dotnet.exe");
  const args = [join(folder, "desktop/build/SpeakerBlast.Desktop.dll")];
  const child = spawn(exe, args, { cwd: folder, detached: true, stdio: "ignore",
    env: {...process.env, DOTNET_ROOT: join(folder,"runtime"), DOTNET_MULTILEVEL_LOOKUP:"0", SPEAKERBLAST_SETTINGS:settings} });
  await new Promise<void>((resolve,reject) => { child.once("error",reject); child.once("spawn",resolve); });
  child.unref();
}
if (import.meta.main) {
  const [action, folder, settings] = Bun.argv.slice(2);
  if (action === "state") console.log(await state());
  else if (action === "open" && folder && settings) await openMixer(folder, settings);
  else console.log("bun index.ts state | open <built mixer folder> <settings file>");
}
