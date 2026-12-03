import { mkdir,mkdtemp,rename,rm,readFile,access } from "node:fs/promises";
import { join,basename,resolve } from "node:path";
import { homedir } from "node:os";

type Name = "clipper" | "ripper" | "speakerblast" | "media";
const current = new Map<Name,Promise<string>>();
function asset(name:string):Blob {
  const embedded = Bun.embeddedFiles.find(f=>basename(f.name.replaceAll("\\","/"))===name);
  return embedded || Bun.file(join(process.env.PORTABLE_TOOLS_ASSETS || join(import.meta.dir,"assets"),name));
}
export const dataHome = resolve(process.env.PORTABLE_TOOLS_DATA || join(process.env.LOCALAPPDATA || homedir(),"Z3"));
const required:Record<Name,string>={media:"tools/ffmpeg.exe",clipper:"UniClipper.exe",ripper:"UniRipper.ps1",speakerblast:"desktop/build/SpeakerBlast.Desktop.dll"};
async function unpack(name:Name){
  const archives = name==="ripper"?["ripper","ripper-source"]:[name];
  const manifest = JSON.parse(await asset("manifest.json").text().catch(()=>{throw Error("Prepare the native assets with build/pack.ps1 first, or use the portable executable.");}));
  for(const key of archives) if(!asset(key+".zip").size) throw Error("This action uses the full edition. Open Z3-full.exe.");
  for(const key of archives) if(!/^[a-f0-9]{64}$/.test(manifest[key])) throw Error("Invalid native asset identity.");
  const cache = join(dataHome,"cache",name);
  const version = new Bun.CryptoHasher("sha256").update(archives.map(k=>manifest[k]).join(":")).digest("hex").slice(0,24);
  const dest=join(cache,version);
  const ready=()=>access(join(dest,required[name])).then(()=>true,()=>false);
  if(await ready())return dest;
  await mkdir(cache,{recursive:true});
  const stage=await mkdtemp(join(cache,"preparing-"));
  try{
    const zip=join(stage,"package.zip");
    for(const archive of archives){
      await Bun.write(zip,asset(archive+".zip"));
      const hash = new Bun.CryptoHasher("sha256");
      for await(const bytes of Bun.file(zip).stream()) hash.update(bytes);
      if(hash.digest("hex")!==manifest[archive])throw Error("Damaged "+archive+" package.");
      const tar=join(process.env.SystemRoot || "C:/Windows","System32/tar.exe");
      const proc=Bun.spawn([tar,"-xf",zip,"-C",stage],{stdout:"ignore",stderr:"pipe"});
      const [code,error]=await Promise.all([proc.exited,new Response(proc.stderr).text()]);
      if(code!==0)throw Error("Could not unpack "+archive+": "+error.slice(-500));
      await rm(zip);
    }
    await access(join(stage,required[name]));
    try{await rename(stage,dest);}catch(e){if(!await ready())throw e;}
    return dest;
  }finally{await rm(stage,{recursive:true,force:true});}
}
export async function native(name:Name) {
  if(!current.has(name)) current.set(name,unpack(name).catch(e=>{current.delete(name);throw e;}));
  return current.get(name)!;
}

export function hasMixer() {return asset("speakerblast.zip").size>0;}
export async function buildAssets(folder:string){
  await mkdir(folder,{recursive:true});
  const wrote:string[]=[];
  for(const name of ["clipper.zip","media.zip","ripper.zip","ripper-source.zip","speakerblast.zip"]){
    const blob=asset(name);
    if (!blob.size) continue;
    const path=join(folder,name);
    const {open}=await import("node:fs/promises");
    const output=await open(path,"wx");
    try {
      for await(const bytes of blob.stream()) await output.writeFile(bytes);
    }catch(e){
      await output.close();
      await rm(path,{force:true});
      throw e;
    }finally{await output.close();}
    wrote.push(path);
  }
  return wrote;
}
