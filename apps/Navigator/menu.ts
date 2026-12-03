import { createInterface } from "node:readline";
export type Action = {label:string; command:string[]; fields?:string[]};
export async function menu(actions:Action[],run:(args:string[])=>Promise<unknown>){
  const lines=createInterface({input:process.stdin,output:process.stdout,terminal:!!process.stdin.isTTY});
  const iterator=lines[Symbol.asyncIterator]();
  async function ask(label:string){process.stdout.write(label+" ");const next=await iterator.next();return next.done?undefined:next.value.trim().replace(/^"(.*)"$/,"$1");}
  try{
    console.log("Z3 | Portable tools");
    for(;;){
      actions.forEach((a,i)=>console.log((i+1)+". "+a.label));
      const choice=await ask("Choose a number, or Q to quit.");
      if(choice===undefined||/^q$/i.test(choice))return;
      const action=actions[Number(choice)-1];
      if(!action){console.log("Choose one of the numbers above.");continue;}
      const args=action.command.slice();
      for(const field of action.fields||[]){const value=await ask(field);if(value===undefined)return;args.push(value);}
      try{const result=await run(args);if(result!==undefined)console.log(typeof result==="string"?result:JSON.stringify(result,null,2));}
      catch(e){console.error(e instanceof Error?e.message:String(e));}
    }
  }finally{lines.close();}
}
