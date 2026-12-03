import { join,delimiter,resolve } from "node:path";
import { homedir } from "node:os";
import { run as library } from "./apps/TranscriptLib/index";
import { run as ripper } from "./apps/UniRipper/index";
import { openEditor } from "./apps/UniClipper/index";
import { cut } from "./apps/UniClipper/cut";
import { run as note } from "./apps/NoteShot/index";
import { state,openMixer } from "./apps/SpeakerBlast/index";
import { files } from "./apps/Navigator/index";
import { menu, type Action } from "./apps/Navigator/menu";
import { dataHome,native,buildAssets,hasMixer } from "./native";

const help = `Z3 | Windows portable tools
  library list | search <words> | import <YouTube URL> | captions <URL> <local.vtt> | readable <id>
  media list [folder]
  clipper open [file or URL] | cut <file> <start seconds> <end seconds> <new.mp4>
  ripper mp3|video <URL> [folder] | portable <UniRipper command and arguments>
  noteshot read <png> | annotate <png> <new.png> <note> | capture <new.png> [note]
  speakerblast open | state
  navigator files [folder]
  build-assets <folder>   Copy the bundled packages for a source rebuild
Open Z3 without arguments for the menu.`;
async function run(args:string[]){
 const [app,action,...values]=args;
 if(!app||app==="help"||app==="--help")return help;
 if(app==="build-assets" && action) return buildAssets(resolve(action));
 if(app==="library"){
   if(action==="import") {
     const paths=join(await native("media"),"tools");
     process.env.PATH=[paths,join(paths,"deno"),process.env.PATH||""].join(delimiter);
   }
   return library([action,...values],process.env.TLIB_DATA || join(dataHome,"library"));
 }
 if(app==="media"&&action==="list")return ripper(["list",...values]);
 if(app==="ripper"){
   if(!["list","mp3","video","portable"].includes(action)) throw Error(help);
   const folder=action==="list"?undefined:await native(action==="portable"?"ripper":"media");
   return ripper([action,...values],folder);
 }
 if(app==="clipper"&&action==="open")return openEditor(join(await native("clipper"),"UniClipper.exe"),values[0]);
 if(app==="clipper"&&action==="cut"&&values.length===4)return cut(values[0],values[1],values[2],values[3],join(await native("media"),"tools","ffmpeg.exe"));
 if(app==="noteshot")return note([action,...values]);
 if(app==="speakerblast"&&action==="state")return JSON.parse(await state());
 if(app==="speakerblast"&&action==="open")return openMixer(await native("speakerblast"),join(dataHome,"mixer","settings.json"));
 if(app==="navigator"&&action==="files")return files(values[0] || join(homedir(),"Downloads"));
 throw Error(help);
}
const actions:Action[]=[
 {label:"Browse media in a folder",command:["media","list"],fields:["Folder (Enter for Downloads):"]},
 {label:"Open the UniClipper editor",command:["clipper","open"]},
 {label:"Cut a local video",command:["clipper","cut"],fields:["Video file:","Start in seconds:","End in seconds:","Save as a new .mp4 file:"]},
 {label:"Find words in your transcript library",command:["library","search"],fields:["Words to find:"]},
 {label:"Import captions from YouTube",command:["library","import"],fields:["Video URL:"]},
 {label:"Import a saved caption file",command:["library","captions"],fields:["Original YouTube URL:","Caption file (.vtt):"]},
 {label:"Save a recording as MP3",command:["ripper","mp3"],fields:["Media URL:"]},
 {label:"Capture a region and save a note inside the PNG",command:["noteshot","capture"],fields:["Save as a new .png file:","Note:"]},
 {label:"Read the note in a picture",command:["noteshot","read"],fields:["PNG file:"]},
 {label:"Open the SpeakerBlast mixer",command:["speakerblast","open"]},
 {label:"Browse files with Navigator",command:["navigator","files"],fields:["Folder (Enter for Downloads):"]}
];
try{
 const args=Bun.argv.slice(2);
 if (!args.length)await menu(actions.filter(a=>a.command[0]!=="speakerblast"||hasMixer()),run);
 else{const result=await run(args);if(result!==undefined)console.log(typeof result==="string"?result:JSON.stringify(result,null,2));}
}catch(e){console.error(e instanceof Error?e.message:String(e));process.exitCode=1;}
