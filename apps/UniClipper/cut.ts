import { resolve,dirname,extname,join } from "node:path";
import { stat,mkdtemp,link,rm } from "node:fs/promises";
import { getLocalVideoCodecArgs } from "./media_policy.js";
export async function cut(input:string,startText:string,endText:string,output:string,ffmpeg:string){
  const start=Number(startText),end=Number(endText);
  if(!startText?.trim()||!endText?.trim()||!Number.isFinite(start)||!Number.isFinite(end)||start<0||end<=start) throw Error("Choose start and end times in seconds, with the end after the start.");
  if(extname(output).toLowerCase()!==".mp4") throw Error("Choose a new .mp4 file.");
  if(!(await stat(input)).isFile()) throw Error("Choose a local video file.");
  const target=resolve(output), stage=await mkdtemp(join(dirname(target),".z3-clip-"));
  try{
    const clip=join(stage,"clip.mp4"),lead=Math.max(0,start-2);
    const proc=Bun.spawn([ffmpeg,"-nostdin","-hide_banner","-loglevel","error","-ss",lead.toFixed(6),"-i",resolve(input),"-ss",(start-lead).toFixed(6),"-t",(end-start).toFixed(6),...getLocalVideoCodecArgs(),"-avoid_negative_ts","make_zero","-f","mp4",clip],{stdout:"ignore",stderr:"pipe"});
    const [code,detail]=await Promise.all([proc.exited,new Response(proc.stderr).text()]);
    if(code!==0)throw Error(detail.trim()||"FFmpeg could not export that range.");
    const probe=Bun.spawn([join(dirname(ffmpeg),"ffprobe.exe"),"-v","error","-select_streams","v:0","-show_entries","stream=duration","-of","csv=p=0",clip],{stdout:"pipe",stderr:"ignore"});
    const [status,duration]=await Promise.all([probe.exited,new Response(probe.stdout).text()]);
    if(status!==0||!(Number(duration)>0))throw Error("The selected range produced no video.");
    const {copyFile,constants}=await import("node:fs/promises");
    try {await link(clip,target);} catch(e:any) {if(!["ENOTSUP","EPERM","EXDEV","ENOSYS"].includes(e.code))throw e;await copyFile(clip,target,constants.COPYFILE_EXCL);}
    return {file:target,seconds:Number(duration)};
  }finally{await rm(stage,{recursive:true,force:true});}
}
