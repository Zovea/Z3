import { existsSync, copyFileSync, constants } from "node:fs";
import { resolve } from "node:path";
import { dirsFor } from "./src/db";
import { listVideos, searchSegments, fmtTime } from "./src/read";
import { importVideo, extractVideoId } from "./src/import";
import { writeReadable } from "./src/readable";

export const usage = "list | search <words> | import <YouTube URL> | captions <YouTube URL> <local VTT> | readable <video id>";
export async function run(args: string[], data: string) {
  const [action, value, filename] = args;
  const dirs = dirsFor(data);
  if (action === "list") return existsSync(dirs.db) ? listVideos(dirs) : [];
  if (action === "search" && value) return existsSync(dirs.db) ? searchSegments(dirs,args.slice(1).join(" ")).map(hit => ({
    title: hit.video_title, text:hit.text, time:fmtTime(hit.start_time), url:"https://www.youtube.com/watch?v="+hit.video_id+"&t="+Math.floor(hit.start_time)
  })) : [];
  if (action === "readable" && value && /^[A-Za-z0-9_-]{11}$/.test(value)) return writeReadable(dirs,value);
  if (action === "import" && value) return importVideo(dirs,value);
  if (action === "captions" && value && filename) {
    if (!extractVideoId(value)) throw Error("Enter a YouTube video URL for these captions.");
    return importVideo(dirs,value,{
      fetchVtt:async (_id,dest) => copyFileSync(resolve(filename),dest+".en.vtt",constants.COPYFILE_EXCL),
      fetchMeta:async id => ({ title:null, channel:null, thumbnail:"https://img.youtube.com/vi/"+id+"/hqdefault.jpg" })
    });
  }
  throw Error(usage);
}
if (import.meta.main) console.log(JSON.stringify(await run(Bun.argv.slice(2), process.env.TLIB_DATA || resolve("data")),null,2));
