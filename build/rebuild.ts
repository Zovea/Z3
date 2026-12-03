import { mkdir,writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";

const root = resolve(import.meta.dir, "..");
const full = Bun.argv.includes("--full");
const archives = ["clipper","media",...(full ? ["ripper","ripper-source","speakerblast"] : [])];
const hashes:Record<string,string> = {};
for(const name of archives){
  const file=Bun.file(join(root,"assets",name+".zip"));
  if(!await file.exists()) throw Error("Missing "+name+".zip. Run the matching Z3 download with build-assets assets first.");
  const hash=new Bun.CryptoHasher("sha256");
  for await(const bytes of file.stream())hash.update(bytes);
  hashes[name]=hash.digest("hex");
}
await writeFile(join(root,"assets/manifest.json"),JSON.stringify(hashes,null,2));
await mkdir(join(root,"dist"),{recursive:true});
const embed=["manifest.json",...archives.map(name=>name+".zip")].flatMap(name=>["--asset","./assets/"+name]);
const proc=Bun.spawn([process.execPath,"build","--compile","--no-compile-autoload-dotenv","--no-compile-autoload-bunfig",...embed,"main.ts","--outfile","dist/"+(full?"Z3-full.exe":"Z3.exe")],{cwd:root,stdout:"inherit",stderr:"inherit"});
process.exitCode=await proc.exited;
