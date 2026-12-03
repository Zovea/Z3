import { readFile,writeFile,mkdtemp,rm } from "node:fs/promises";
import { join } from "node:path";
import { tmpdir } from "node:os";
import { inflateSync } from "node:zlib";
import captureScript from "./capture.ps1" with {type:"text"};

const signature=Buffer.from([137,80,78,71,13,10,26,10]);
const crcTable = Array.from({length:256},(_,i)=>{let c=i;for(let k=0;k<8;k++) c=c&1?0xedb88320^(c>>>1):c>>>1;return c>>>0;});
function checksum(data:Buffer) {let c=0xffffffff; for (const byte of data)c=crcTable[(c^byte)&255]^(c>>>8);return (c^0xffffffff)>>>0;}
function chunks(png:Buffer) {
  if(!png.subarray(0,8).equals(signature)) throw Error("Choose a PNG image.");
  const rows:Buffer[]=[];
  for(let pos=8;pos+12<=png.length;){
    const end=pos+12+png.readUInt32BE(pos); if(end>png.length) break;
    const chunk=png.subarray(pos,end); rows.push(chunk); pos=end;
    if(chunk.toString("ascii",4,8)==="IEND") return rows;
  }
  throw Error("Incomplete PNG file.");
}
function description(chunk:Buffer) {
  const type=chunk.toString("ascii",4,8), data=chunk.subarray(8,-4);
  if(!["iTXt","tEXt","zTXt"].includes(type)||!data.subarray(0,12).equals(Buffer.from("Description\0"))) return undefined;
  if(type==="tEXt") return data.subarray(12).toString("latin1");
  if(type==="zTXt") return inflateSync(data.subarray(13),{maxOutputLength:8*1024*1024}).toString("latin1");
  const lang=data.indexOf(0,14), name=lang<0?-1:data.indexOf(0,lang+1);
  if(name<0) throw Error("Invalid PNG note.");
  const bytes=data.subarray(name+1);
  return (data[12]===1?inflateSync(bytes,{maxOutputLength:8*1024*1024}):bytes).toString("utf8");
}
async function annotate(input:string,output:string,note:string){
  const rows=chunks(await readFile(input)).filter(row=>description(row)===undefined);
  const text=Buffer.concat([Buffer.from("iTXtDescription\0","latin1"),Buffer.alloc(4),Buffer.from(note,"utf8")]);
  const head=Buffer.alloc(4),tail=Buffer.alloc(4);head.writeUInt32BE(text.length-4);tail.writeUInt32BE(checksum(text));
  rows.splice(rows.length-1,0,Buffer.concat([head,text,tail]));
  await writeFile(output,Buffer.concat([signature,...rows]),{flag:"wx"}); return output;
}
export const usage="capture <new.png> [note] | read <picture.png> | annotate <input.png> <new.png> <note>";
export async function run(args:string[]){
  const [action,input,output,...words]=args;
  if(action==="read" && input) return chunks(await readFile(input)).map(description).find(s=>s!==undefined)??"";
  if(action==="annotate" && input && output && words.length) return annotate(input,output,words.join(" "));
  if(action==="capture" && input){
    const dir=await mkdtemp(join(tmpdir(),"NoteShot-"));
    try {
      const script=join(dir,"capture.ps1"), raw=join(dir,"capture.png");
      await writeFile(script,captureScript);
      const ps=join(process.env.SystemRoot || "C:/Windows","System32/WindowsPowerShell/v1.0/powershell.exe");
      const child=Bun.spawn([ps,"-NoProfile","-STA","-ExecutionPolicy","Bypass","-File",script,raw],{stdout:"ignore",stderr:"inherit"});
      if(await child.exited!==0) throw Error("Screen capture failed.");
      if(!await Bun.file(raw).exists()) return "Capture cancelled.";
      return annotate(raw,input,args.slice(2).join(" "));
    } finally {await rm(dir,{recursive:true,force:true});}
  }
  throw Error(usage);
}
if(import.meta.main) console.log(await run(Bun.argv.slice(2)));
