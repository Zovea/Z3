using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace SpeakerBlast;

// Routine evidence stays in bounded RAM. Only incident onset and completion reach disk, in one
// bounded local journal. The watchdog and writer never dispatch to the UI or touch OneDrive.
static class Trace {
    static readonly string path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SpeakerBlast","diagnostics","episodes.json");
    const int MaxBytes=2*1024*1024;
    static readonly object state=new();
    static readonly Dictionary<string,string> names=new(StringComparer.OrdinalIgnoreCase);
    sealed record Evidence(long Tick,JsonObject Line);
    static readonly List<Evidence> recent=[];
    static readonly BlockingCollection<JsonObject> queue=new(8);
    static readonly Thread writer;
    static readonly System.Threading.Timer watchdog;
    static long seq,uiTick=Stopwatch.GetTimestamp(),watchTick=Stopwatch.GetTimestamp(),meterTick,clockWaitTick,alignmentTick;
    static double previousMeterElapsedMs=double.NaN;
    static bool uiExpected,closing;
    static string? routeId;
    static JsonObject? episode;
    static long episodeTick,healthyTick,eventCount,writes,dropped,writeErrors;
    static string? lastError,notice;
    static int journalCount;
    public static double Rate=48000;
    static Trace(){
        writer=new Thread(Writer){IsBackground=true,Name="SpeakerBlast episodes",Priority=ThreadPriority.BelowNormal};writer.Start();
        watchdog=new System.Threading.Timer(_=>Watch(),null,500,500);
    }
    static string Stamp(DateTimeOffset at)=>at.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz",CultureInfo.InvariantCulture);
    static double Ms(long ticks)=>ticks*1000.0/Stopwatch.Frequency;
    static JsonObject Head(DateTimeOffset at,string kind)=>new(){["t"]=Stamp(at),["seq"]=Interlocked.Increment(ref seq),["kind"]=kind};
    public static string Key(string? id){if(string.IsNullOrEmpty(id))return "";var i=id.LastIndexOf('{');var g=i>=0?id[(i+1)..]:id;var dash=g.IndexOf('-');return dash>0?g[..dash]:g.TrimEnd('}');}
    public static void SetName(string id,string name){lock(state)names[id]=name;}
    public static string Name(string? id){if(string.IsNullOrEmpty(id))return "";lock(state)return names.TryGetValue(id,out var n)?n+" ("+Key(id)+")":Key(id);}
    public static void UiHeartbeat()=>Interlocked.Exchange(ref uiTick,Stopwatch.GetTimestamp());
    public static void ExpectUi(bool expected){lock(state){UiHeartbeat();uiExpected=expected;}}
    public static void RouteStarted(string id){lock(state){routeId=id;meterTick=Stopwatch.GetTimestamp();clockWaitTick=alignmentTick=0;previousMeterElapsedMs=double.NaN;}}
    public static void RouteEnded(string id){lock(state)if(routeId==id){routeId=null;clockWaitTick=alignmentTick=0;previousMeterElapsedMs=double.NaN;}}
    public static object Snapshot(){lock(state)return new{path,active=episode?["id"]?.GetValue<string>(),bufferedEvents=recent.Count,journalEpisodes=journalCount,writes,dropped,writeErrors,lastError,notice};}
    static JsonObject Bounded(JsonObject line){
        var bytes=Encoding.UTF8.GetByteCount(line.ToJsonString(Js.Options));
        return bytes<=8192?line:new JsonObject{["t"]=line["t"]?.DeepClone(),["seq"]=line["seq"]?.DeepClone(),["kind"]=line["kind"]?.DeepClone(),["omittedBytes"]=bytes};
    }
    static void Tail(JsonArray list,JsonObject line,int max){list.Add(line.DeepClone());while(list.Count>max)list.RemoveAt(0);}
    static void Remember(JsonObject line){
        line=Bounded(line);var tick=Stopwatch.GetTimestamp();
        lock(state){
            if(closing)return;
            recent.RemoveAll(e=>Ms(tick-e.Tick)>30000);recent.Add(new(tick,line));while(recent.Count>128)recent.RemoveAt(0);
            if(episode!=null){
                episode["eventCount"]=++eventCount;Tail((JsonArray)episode["during"]!,line,16);
                var action=Js.Text(line["action"]);
                if(Js.Text(line["kind"])=="syncRecovery"||action is "recover" or "restart" or "recovered")Tail((JsonArray)episode["recoveryAttempts"]!,line,16);
            }
        }
    }
    public static void Write(string kind,JsonObject data){
        try{var line=Head(DateTimeOffset.Now,kind);foreach(var (k,v) in data.ToList()){data.Remove(k);line[k]=v;}Remember(line);}catch(Exception ex){lock(state)lastError="Evidence: "+ex.Message;}
    }
    static void Persist(JsonObject value){
        if(!queue.TryAdd((JsonObject)value.DeepClone())){dropped++;lastError="Episode writer queue full.";}
    }
    static void Finish(string outcome,long tick,DateTimeOffset at){
        if(episode==null)return;
        episode["status"]=outcome;episode["endedAt"]=Stamp(at);episode["durationMs"]=Math.Round(Ms(tick-episodeTick));
        episode["droppedWrites"]=dropped;episode["writeErrors"]=writeErrors;Persist(episode);episode=null;healthyTick=0;
    }
    static void Watch(){
        try{lock(state){
            if(closing)return;
            var tick=Stopwatch.GetTimestamp();var gap=Ms(tick-watchTick);watchTick=tick;
            // Sleep or a debugger stops the watcher too. Reset baselines instead of alleging a UI hang.
            if(gap>2000){Finish("monitoring interrupted",watchTick-(long)(gap*Stopwatch.Frequency/1000),DateTimeOffset.Now.AddMilliseconds(-gap));UiHeartbeat();meterTick=tick;clockWaitTick=alignmentTick=0;healthyTick=0;return;}
            var reasons=new List<string>();var start=tick;var uiAge=Ms(tick-Interlocked.Read(ref uiTick));
            if(uiExpected&&uiAge>2500){reasons.Add("UI heartbeat missing");start=Math.Min(start,Interlocked.Read(ref uiTick));}
            var meterAge=routeId==null?0:Ms(tick-meterTick);
            if(meterAge>=2500){alignmentTick=0;previousMeterElapsedMs=double.NaN;}
            if(routeId!=null&&meterAge>5000){reasons.Add("Native meter missing");start=Math.Min(start,meterTick);}
            if(routeId!=null&&clockWaitTick!=0&&Ms(tick-clockWaitTick)>15000){reasons.Add("Source clock missing during active capture");start=Math.Min(start,clockWaitTick);}
            if(routeId!=null&&meterAge<2500&&alignmentTick!=0&&Ms(tick-alignmentTick)>15000){reasons.Add("Output clocks disagree by more than 20 ms");start=Math.Min(start,alignmentTick);}
            var at=DateTimeOffset.Now;
            if(reasons.Count>0){
                healthyTick=0;
                if(episode==null){
                    episodeTick=start;eventCount=0;
                    episode=new JsonObject{["id"]=Guid.NewGuid().ToString("N"),["host"]=Environment.MachineName,["pid"]=Environment.ProcessId,["startedAt"]=Stamp(at.AddMilliseconds(-Ms(tick-start))),["detectedAt"]=Stamp(at),["status"]="open",["route"]=routeId,["reasons"]=new JsonArray(),["before"]=new JsonArray(recent.Where(e=>Ms(tick-e.Tick)<=30000).TakeLast(32).Select(e=>(JsonNode?)e.Line.DeepClone()).ToArray()),["during"]=new JsonArray(),["recoveryAttempts"]=new JsonArray(),["eventCount"]=0};
                    foreach(var reason in reasons)((JsonArray)episode["reasons"]!).Add(reason);
                    episode["onset"]=new JsonObject{["uiAgeMs"]=Math.Round(uiAge),["meterAgeMs"]=Math.Round(meterAge)};Persist(episode);
                }else foreach(var reason in reasons)if(!((JsonArray)episode["reasons"]!).Any(n=>Js.Text(n)==reason))((JsonArray)episode["reasons"]!).Add(reason);
            }else if(episode!=null){
                if(healthyTick==0)healthyTick=tick;
                if(Ms(tick-healthyTick)>=2000)Finish("recovered",healthyTick,at.AddMilliseconds(-Ms(tick-healthyTick)));
            }
        }}catch(Exception ex){lock(state)lastError="Watchdog: "+ex.Message;}
    }
    static void Writer(){
        var journal=new JsonArray();bool interrupted=false;
        try{
            if(File.Exists(path)){
                if(new FileInfo(path).Length>MaxBytes)throw new InvalidDataException("Journal exceeds 2 MB.");
                var root=JsonNode.Parse(File.ReadAllText(path)) as JsonObject??throw new InvalidDataException("Invalid journal root.");
                if(root["version"]?.GetValue<int>()!=1||root["episodes"] is not JsonArray loaded)throw new InvalidDataException("Invalid journal schema.");
                foreach(var value in loaded){
                    if(value is not JsonObject item||!DateTimeOffset.TryParse(Js.Text(item["startedAt"]),out _))throw new InvalidDataException("Invalid episode.");
                    if(Js.Text(item["status"])=="open"){item["status"]="interrupted";item["noticedAt"]=Stamp(DateTimeOffset.Now);interrupted=true;}
                }
                journal=(JsonArray)loaded.DeepClone();
            }
        }catch(Exception ex){
            try{if(File.Exists(path)){var bad=path+".bad-"+DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffff");File.Move(path,bad);lock(state)notice="Preserved unreadable journal: "+bad;}}
            catch(Exception move){lock(state){lastError="Cannot preserve journal: "+move.Message;writeErrors++;}return;}
            lock(state)notice=(notice??"Journal unavailable")+" ("+ex.Message+")";
        }
        foreach(var old in journal.Where(n=>DateTimeOffset.TryParse(Js.Text(n?["startedAt"]),out var at)&&at<DateTimeOffset.Now.AddDays(-7)).ToArray())journal.Remove(old);
        while(journal.Count>32)journal.RemoveAt(0);
        lock(state)journalCount=journal.Count;
        if(interrupted)SaveJournal(journal);
        foreach(var item in queue.GetConsumingEnumerable()){
            var id=Js.Text(item["id"]);var old=journal.FirstOrDefault(n=>Js.Text(n?["id"])==id);if(old!=null)journal.Remove(old);journal.Add(item);
            SaveJournal(journal);
        }
    }
    static void SaveJournal(JsonArray journal){
        try{
            foreach(var old in journal.Where(n=>DateTimeOffset.TryParse(Js.Text(n?["startedAt"]),out var at)&&at<DateTimeOffset.Now.AddDays(-7)).ToArray())journal.Remove(old);
            while(journal.Count>32)journal.RemoveAt(0);
            string Serialize()=>new JsonObject{["version"]=1,["episodes"]=journal.DeepClone()}.ToJsonString(Js.Options);
            var json=Serialize();while(Encoding.UTF8.GetByteCount(json)>MaxBytes&&journal.Count>1){journal.RemoveAt(0);json=Serialize();}
            if(Encoding.UTF8.GetByteCount(json)>MaxBytes)throw new InvalidDataException("Episode exceeds journal limit.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);var temp=path+".tmp";
            File.WriteAllText(temp,json,new UTF8Encoding(false));if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
            lock(state){writes++;journalCount=journal.Count;}
        }catch(Exception ex){lock(state){writeErrors++;dropped++;lastError="Journal: "+ex.Message;}}
    }
    public static void Close(){
        lock(state){if(closing)return;closing=true;Finish("closed",Stopwatch.GetTimestamp(),DateTimeOffset.Now);queue.CompleteAdding();}
        watchdog.Dispose();if(!writer.Join(500))lock(state){dropped+=Math.Max(1,queue.Count);lastError="Episode shutdown flush timed out.";}
    }
    static double R(JsonNode? n,int digits=1)=>Js.IsNumber(n,out var d)?Math.Round(d,digits):double.NaN;
    static JsonNode? Num(JsonNode? n,int digits=1){var d=R(n,digits);return double.IsNaN(d)?null:JsonValue.Create(d);}
    public static void Meter(JsonObject e){
        try{
            var sync=Js.Get(e,"sync");var syncOuts=Js.Get(sync,"outputs") as JsonArray;var outs=new JsonObject();
            foreach(var o in Js.Iterate(Js.Get(e,"outputs"))){
                if(!Js.IsString(Js.Get(o,"id"),out var id)||!Js.Truthy(Js.Get(o,"available")))continue;
                string? name;lock(state)names.TryGetValue(id,out name);
                var row=new JsonObject{["name"]=name,["on"]=Js.Truthy(Js.Get(o,"enabled")),["vol"]=Num(Js.Get(o,"volume"),3)};
                var so=syncOuts==null?null:Js.FindById(syncOuts,JsonValue.Create(id));
                if(so!=null){row["clock"]=Js.Truthy(Js.Get(so,"clockValid"));row["lagMs"]=Num(Js.Get(so,"lagMs"));row["errMs"]=Num(Js.Get(so,"phaseErrorMs"));row["ppm"]=Num(Js.Get(so,"rateCorrectionPpm"),0);}
                if(Js.IsNumber(Js.Get(o,"submittedFrames"),out var s)&&Js.IsNumber(Js.Get(o,"returnedFrames"),out var r))row["queueMs"]=Math.Round((s-r)*1000/Rate);
                if(R(Js.Get(o,"bufferDelayMs"),0) is var d&&d>0)row["delayMs"]=d;
                row["drops"]=Num(Js.Get(o,"droppedPackets"),0);
                if(so!=null)row["gaps"]=Num(Js.Get(so,"sourceGapResets"),0);
                outs[Key(id)]=row;
            }
            var at=DateTimeOffset.Now;var line=Head(at,"sync");
            line["route"]=Js.IsString(Js.Get(e,"requestId"),out var route)&&route.Length>=8?route[..8]:route;
            line["syncOn"]=Js.Get(sync,"enabled")?.DeepClone();line["phase"]=Js.Get(sync,"phase")?.DeepClone();line["refMs"]=Num(Js.Get(sync,"referenceLagMs"));
            line["spreadMs"]=Num(Js.Get(sync,"spreadMs"));line["discont"]=Num(Js.Get(e,"discontinuities"),0);line["out"]=outs;
            line["sourceClockAgeMs"]=Num(Js.Get(sync,"sourceClockAgeMs"));
            line["sourcePeak"]=Num(Js.Get(e,"peak"),4);
            foreach(var field in new[]{"capturedFrames","captureIdleMs","timestampErrorPackets","lastCaptureFlags"})line[field]=Num(Js.Get(e,field),0);
            lock(state)if(routeId==route){
                var tick=Stopwatch.GetTimestamp();var elapsed=R(Js.Get(e,"elapsedMs"),0);var sample=R(Js.Get(sync,"clockSampleElapsedMs"),0);
                bool fresh=Ms(tick-meterTick)<2500&&elapsed>previousMeterElapsedMs&&elapsed-previousMeterElapsedMs<2500&&sample>previousMeterElapsedMs&&sample<=elapsed;
                meterTick=Stopwatch.GetTimestamp();
                bool waiting=Js.Truthy(Js.Get(sync,"enabled"))&&Js.Text(Js.Get(sync,"phase"))=="waiting for source clock"&&R(Js.Get(e,"captureIdleMs"))<500;
                if(!waiting)clockWaitTick=0;else if(clockWaitTick==0)clockWaitTick=meterTick;
                // Clock evidence only: exclude fixed-delay/unavailable outputs and require two
                // measured peers. A transient rejoin gets 15 seconds to settle; this is not an acoustic claim.
                bool misaligned=fresh&&Js.Truthy(Js.Get(sync,"enabled"))&&syncOuts!=null&&syncOuts.Count(o=>Js.Truthy(Js.Get(o,"alignmentIncluded")))>=2&&R(Js.Get(sync,"spreadMs"))>20;
                if(!misaligned)alignmentTick=0;else if(alignmentTick==0)alignmentTick=meterTick;
                previousMeterElapsedMs=elapsed;
            }
            Remember(line);
        }catch(Exception ex){lock(state)lastError="Meter evidence: "+ex.Message;}
    }
}
