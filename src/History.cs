using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Runtime.InteropServices;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed class HistoryThread
    {
        internal string Id, Title, Project, Model, Parent, File, Error;
        internal bool Archived, Child;
        internal long Total, Created, Updated;
        internal List<UsageAttempt> Rows = new List<UsageAttempt>();
        internal List<UsageAttempt> Children = new List<UsageAttempt>();
        internal List<WindowSample> Samples=new List<WindowSample>();
        internal long Measured, Priced;
        internal int Doubtful;
        internal string ProjectKey;
        internal IEnumerable<UsageAttempt> TaskRows { get { return Rows.Concat(Children); } }
        internal decimal? Fee;
        internal void Summarize()
        {
            Doubtful=Rows.Count(r=>r.Uncertain);
            Measured=Rows.Sum(r=>r.Total??0);
            Priced=Rows.Where(r=>r.Price.HasValue).Sum(r=>r.Total??0);
            Fee=Rows.Any(r=>r.Price.HasValue)?Rows.Sum(r=>r.Price):null;
        }
        internal string Coverage
        {
            get
            {
                if(Doubtful>0)return "待核对";
                if (!Fee.HasValue) return Rows.Any(r=>r.Reason=="缺少单价") ? "缺少单价" : Total>0 ? "仅有总量" : "暂无明细";
                if (Total<=0) return "未核对";
                if (Measured>Total) return "待核对";
                if (Priced==Total && Error==null) return "完整";
                return "部分 "+Math.Min(99.9,100.0*Priced/Total).ToString("0.#",CultureInfo.InvariantCulture)+"%";
            }
        }
        internal string Date(long seconds)
        {
            return seconds>0 && seconds<4102444800L ? DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(Monitor.DisplayZone).ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture) : "未知";
        }
    }

    internal sealed partial class Ledger
    {
        [DllImport("winsqlite3.dll",CallingConvention=CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] path,out IntPtr handle,int flags,IntPtr vfs);
        private Ledger() {}
        private static string Field(IntPtr values,int i)
        {
            IntPtr p=Marshal.ReadIntPtr(values,i*IntPtr.Size);
            return p==IntPtr.Zero ? "" : ReadUtf8(p);
        }
        private static long IntField(IntPtr values,int i)
        {
            long v; return long.TryParse(Field(values,i),out v) ? v : 0;
        }
        internal static List<HistoryThread> Catalog(string root,bool includeTitles=true)
        {
            var items=new List<HistoryThread>();
            var projects=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            using(var index=new Ledger())
            {
                if(sqlite3_open_v2(Utf8(Path.Combine(root,"state_5.sqlite")),out index.database,1,IntPtr.Zero)!=0)
                    throw new IOException("索引无法读取");
                index.Execute("PRAGMA busy_timeout=1200;");
                bool edges=false;
                index.Execute("SELECT name FROM sqlite_master WHERE type='table' AND name='thread_spawn_edges';",delegate {edges=true;return 0;});
                index.Execute("SELECT t.id,t.tokens_used,t.created_at,t.updated_at,t.archived,t.cwd,t.model,NULL,t.source LIKE '%subagent%',"+
                    (edges ? "(SELECT e.parent_thread_id FROM thread_spawn_edges e WHERE e.child_thread_id=t.id LIMIT 1)" : "NULL")+
                    " FROM threads t ORDER BY updated_at DESC;",delegate(IntPtr unused,int count,IntPtr values,IntPtr columns){
                        string id=ConversationFocus.NormalizeThreadId(Field(values,0));
                        if(id==null) return 0;
                        string project=Field(values,5).TrimEnd('\\','/');
                        string key;
                        if(!projects.TryGetValue(project,out key))
                            using(var hash=System.Security.Cryptography.SHA256.Create())
                                projects[project]=key=BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(project.ToUpperInvariant()))).Replace("-","");
                        project=project.Substring(Math.Max(project.LastIndexOf('\\'),project.LastIndexOf('/'))+1);
                        items.Add(new HistoryThread { Id=id,Title="对话 "+id.Substring(0,8),Total=IntField(values,1),Created=IntField(values,2),
                            Updated=IntField(values,3),Archived=IntField(values,4)!=0,ProjectKey=project.Length==0?null:"codex-"+key,Project=project.Length==0?"未分组":project,Model=Field(values,6),
                            File=Field(values,7),Child=IntField(values,8)!=0,Parent=ConversationFocus.NormalizeThreadId(Field(values,9)) });
                        return 0;
                    });
            }
            foreach(var group in items.GroupBy(t=>t.Project,StringComparer.OrdinalIgnoreCase).Where(g=>g.Select(t=>t.ProjectKey).Distinct().Count()>1))
                foreach(var t in group)t.Project+=" · "+(t.ProjectKey==null?"未知":t.ProjectKey.Substring(6,8));
            if(!includeTitles)return items;
            var byId=items.ToDictionary(t=>t.Id);
            string names=Path.Combine(root,"session_index.jsonl");
            if(File.Exists(names))
            using(var input=new StreamReader(File.Open(names,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)))
            {
                string line;
                while((line=input.ReadLine())!=null)
                {
                    if(line.Length>65536) continue;
                    try {
                        var row=Json.DeserializeObject(line) as Record;
                        HistoryThread item;
                        string label=DesktopConversationTitle.Normalize(Text(row,"thread_name"));
                        if(label!=null && byId.TryGetValue(Text(row,"id")??"",out item)) item.Title=label;
                    } catch(ArgumentException){} catch(InvalidOperationException){}
                }
            }
            return items;
        }

        internal void InitHistory()
        {
            Execute("CREATE TABLE IF NOT EXISTS meter_cache(thread TEXT PRIMARY KEY, stamp TEXT, offset INTEGER, payload TEXT);");
        }
        internal Dictionary<string,MeterFile> RestoreMeters(bool initialize=true,Dictionary<string,MeterFile> previous=null)
        {
            if(initialize)InitHistory();
            var map=new Dictionary<string,MeterFile>();
            Execute("SELECT thread,stamp,offset,payload FROM meter_cache;",delegate(IntPtr state,int count,IntPtr values,IntPtr names){
                try
                {
                    MeterFile existing;
                    if(previous!=null && previous.TryGetValue(Field(values,0),out existing) && existing.Stamp==Field(values,1))
                    {
                        map[Field(values,0)]=existing;
                        return 0;
                    }
                    var parsed=Json.DeserializeObject(Field(values,3)) as Record;
                    var file=new MeterFile { Stamp=Field(values,1),Offset=IntField(values,2),Model=Text(parsed,"model"),Effort=Text(parsed,"effort"),
                        Turn=Text(parsed,"turn"),Tier=Text(parsed,"tier"),Previous=Text(parsed,"prev"),Explicit=Number(parsed,"explicit")==1,Invalid=Number(parsed,"invalid")==1 };
                    foreach(var sample in (Ledger.Get(parsed,"windows") as object[]??new object[0]).Cast<Record>())
                        file.Samples.Add(new WindowSample {Stamp=Number(sample,"Stamp").Value,Used=Number(sample,"Used"),Limit=Number(sample,"Limit"),Compact=object.Equals(Get(sample,"Compact"),true)});
                    file.Data.AddRange(((object[])Get(parsed,"rows")).Cast<Record>());
                    map[Field(values,0)]=file;
                } catch(Exception) { /* Retry from the original meter on the next scan. */ }
                return 0;
            });
            return map;
        }
        internal void SaveMeter(string id,MeterFile file)
        {
            string json=Json.Serialize(new { windows=file.Samples,rows=file.Data,model=file.Model,turn=file.Turn,effort=file.Effort,tier=file.Tier,prev=file.Previous,
                @explicit=file.Explicit?1:0,invalid=file.Invalid?1:0 });
            Execute("INSERT OR REPLACE INTO meter_cache VALUES("+Sql(id)+","+Sql(file.Stamp)+","+file.Offset+","+Sql(json)+");");
        }
    }

    // The file cursor advances only at a full newline. Content and tool events are never deserialized.
    internal sealed class MeterFile
    {
        internal List<WindowSample> Samples=new List<WindowSample>();
        internal long Offset;
        internal string Stamp, Model, Effort, Turn, Tier, Previous;
        internal bool Explicit, Invalid;
        internal bool RequireOwnedResponse {get;set;}
        internal Func<Record,bool> ResponseAllowed {get;set;}
        internal Func<Record,bool> SnapshotAllowed {get;set;}
        // Editor-wide totals may include usage that cannot enter an account's quota.
        internal Func<Record,bool> QuotaAllowed {get;set;}
        private bool quotaBlocked;
        private bool rejectedResponse;
        private long responseSequence;
        internal Action<DateTimeOffset,Record> OnLimits {get;set;}
        // Only the editor opts in. One token_count can corroborate at most one
        // preceding response, even across an incremental read boundary.
        internal Action<Record,DateTimeOffset,Record> OnPairedUsage {get;set;}
        private Record awaitingSnapshot;
        internal List<Record> Data=new List<Record>();
        private static readonly Regex Header=new Regex(@"^\s*\{\s*""timestamp""\s*:\s*""([^""]+)""\s*,(?:\s*""[a-z_]+""\s*:\s*\d+\s*,)?\s*""type""\s*:\s*""(turn_context|event_msg|token_usage_record|compacted)""\s*,\s*""payload""\s*:\s*\{",RegexOptions.Compiled);
        private static readonly Regex MeterEvent=new Regex(@"^\s*""type""\s*:\s*""(token_count|thread_settings_applied)""",RegexOptions.Compiled);
        private static readonly Regex TurnBoundary=new Regex(@"^\s*""type""\s*:\s*""(task_started|task_complete|turn_aborted)""",RegexOptions.Compiled);
        private static readonly Regex Context=new Regex(@"""(model|effort|turn_id|service_tier)""\s*:\s*""([A-Za-z0-9_.:-]{1,160})""",RegexOptions.Compiled);
        private static readonly string[] Fields={"input_tokens","cached_input_tokens","output_tokens","reasoning_output_tokens","cache_write_input_tokens","total_tokens"};
        private static readonly string[] Keys={"input","cached","output","reasoning","cacheWrite","total"};
        private static string Code(Record row,string key)
        {
            var value=Ledger.Text(row,key);
            return value!=null && Regex.IsMatch(value,@"^[A-Za-z0-9_.:-]{1,200}$") ? value : null;
        }
        private void Accept(string line,HistoryThread item,long position)
        {
            Match m=Header.Match(line);
            if(!m.Success)return;
            string kind=m.Groups[2].Value;
            DateTimeOffset when;
            if(!DateTimeOffset.TryParse(m.Groups[1].Value,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out when))return;
            // Keep holes in the editor's sequence, including rejected responses.
            // Adjacent rows in a filtered list need not be consecutive in the file.
            if(OnPairedUsage!=null && kind!="event_msg")responseSequence++;
            if(kind=="compacted")
            {
                awaitingSnapshot=null;
                Samples.Add(new WindowSample{Stamp=when.ToUnixTimeMilliseconds(),Compact=true});
                return;
            }
            if(kind=="turn_context")
            {
                awaitingSnapshot=null;
                rejectedResponse=false;
                quotaBlocked=false;
                Effort=null; Turn=null;
                var found=new HashSet<string>();
                foreach(Match pair in Context.Matches(line))
                {
                    var key=pair.Groups[1].Value;
                    if(!found.Add(key))continue;
                    string v=pair.Groups[2].Value;
                    if(key=="turn_id")Turn=v;
                    if(key=="model")Model=v;
                    if(key=="effort")Effort=v;
                    if(key=="service_tier")Tier=v;
                }
                return;
            }
            if(kind=="event_msg")
            {
                string head=line.Substring(m.Length,Math.Min(80,line.Length-m.Length));
                if(OnPairedUsage!=null && TurnBoundary.IsMatch(head))
                {
                    awaitingSnapshot=null;
                    responseSequence++;
                }
                if(!MeterEvent.IsMatch(head))return;
            }
            var previous=awaitingSnapshot;
            awaitingSnapshot=null;
            bool exact=kind=="token_usage_record";
            if(exact && ResponseAllowed!=null)rejectedResponse=true;
            var raw=Ledger.Json.DeserializeObject(line) as Record;
            var record=Ledger.Get(raw,"payload") as Record;
            if(record==null)return;
            if(Ledger.Text(record,"type")=="thread_settings_applied")
            {
                var settings=Ledger.Get(record,"thread_settings") as Record ?? Ledger.Get(record,"settings") as Record;
                Model=Code(settings,"model")??Model;
                if(record.ContainsKey("service_tier"))Tier=Code(record,"service_tier");
                else if(settings!=null && settings.ContainsKey("service_tier"))Tier=Code(settings,"service_tier");
                return;
            }
            if(!exact && (rejectedResponse || (SnapshotAllowed!=null && !SnapshotAllowed(record))))
            {
                if(previous!=null)previous["quotaConflict"]=true;
                return;
            }
            if(exact)quotaBlocked=false;
            if(QuotaAllowed!=null && !QuotaAllowed(record))quotaBlocked=true;
            if(quotaBlocked && previous!=null)previous["quotaConflict"]=true;
            if(!quotaBlocked && OnLimits!=null && Ledger.Text(record,"type")=="token_count")
            {
                if(RequireOwnedResponse && !Explicit)return;
                var limits=Ledger.Get(record,"rate_limits") as Record;
                if(limits!=null)OnLimits(when,limits);
            }
            if(exact && ResponseAllowed!=null && !ResponseAllowed(record))return;
            var info=Ledger.Get(record,"info") as Record;
            var usage=exact?Ledger.Get(record,"usage") as Record:Ledger.Get(info,"last_token_usage") as Record;
            if(usage==null)return;
            if(exact && Code(record,"thread_id")!=null && Code(record,"thread_id")!=item.Id)return;
            if(exact && RequireOwnedResponse && (Code(record,"thread_id")!=item.Id || Code(record,"response_id")==null))return;
            long? input=Ledger.Number(usage,"input_tokens"),output=Ledger.Number(usage,"output_tokens");
            if(input==null || output==null || input+output<=0)return;
            if(!exact)
            {
                if(!quotaBlocked && previous!=null && OnPairedUsage!=null &&
                    Fields.Select((key,i)=>Ledger.Number(usage,key)==Ledger.Number(previous,Keys[i])).All(equal=>equal))
                    OnPairedUsage(previous,when,record);
                var cumulative=Ledger.Get(info,"total_token_usage") as Record;
                var marker=string.Join("/",Fields.Select(k=>Ledger.Number(usage,k)+"."+Ledger.Number(cumulative,k)));
                long? limit=Ledger.Number(info,"model_context_window");
                long? used=Ledger.Number(usage,"total_tokens")??(input+output);
                if(marker==Previous && Samples.Count>0 && (Samples.Last().Compact || Samples.Last().Limit==limit))return;
                if(used>=0 && used<=100000000000L)
                    Samples.Add(new WindowSample{Stamp=when.ToUnixTimeMilliseconds(),Used=used,Limit=limit>0 && limit<=100000000000L?limit:null});
                if(marker==Previous)return;
                Previous=marker;
            }
            else Explicit=true;
            string response=Code(record,"response_id");
            string turn=Code(record,"turn_id")??Turn;
            var row=new Record {
                {"snapshot",exact?0:1},{"origin",exact?"历史响应":"历史快照"},{"thread",item.Id},{"turn",turn},{"response",response},
                {"session",Code(record,"session_id")},{"root",Code(record,"root_turn_id")},{"request",response??("offset-"+position)},
                {"model",Code(record,"model")??Model??(string.IsNullOrEmpty(item.Model)?null:item.Model)},
                {"effort",Code(record,"reasoning_effort")??Effort},{"tier",Code(record,"service_tier")??Tier},
                {"utc",when.UtcDateTime.ToString("o")},{"status","completed"}
            };
            if(item.Child)row["agent"]="child";
            for(int i=0;i<Fields.Length;i++)
            {
                var number=Ledger.Number(usage,Fields[i]);
                if(number<0 || number>100000000000L){Invalid=true;return;}
                if(number.HasValue)row[Keys[i]]=number.Value;
            }
            if(quotaBlocked)row["quotaConflict"]=true;
            Data.Add(row);
            if(exact && OnPairedUsage!=null)
            {
                rejectedResponse=false;
                row["sequence"]=responseSequence;
                if(response!=null)awaitingSnapshot=row;
            }
        }

        internal void Append(string path,HistoryThread item,long end,string decoder)
        {
            if(path.EndsWith(".zst"))
            {
                if(decoder==null)throw new NotSupportedException();
                using(var proc=new Process {StartInfo=new ProcessStartInfo(decoder,"-qdc -- \""+path+"\"") {
                    CreateNoWindow=true,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,
                    WorkingDirectory=Path.GetDirectoryName(decoder) }})
                {
                    proc.Start();
                    proc.BeginErrorReadLine();
                    try
                    {
                        ReadMeter(proc.StandardOutput.BaseStream,item,long.MaxValue);
                        if(!proc.WaitForExit(3000) || proc.ExitCode!=0)throw new IOException("Archive incomplete");
                    }
                    finally{if(!proc.HasExited)proc.Kill();}
                }
            }
            else using(var input=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            {
                input.Position=Offset;
                ReadMeter(input,item,end);
            }
        }
        internal void ReadMeter(Stream input,HistoryThread item,long end)
        {
                var block=new byte[65536];
                var prefix=new byte[65536];
                int length=0;long n=Offset;
                while(n<end)
                {
                    int read=input.Read(block,0,(int)Math.Min(block.Length,end-n));
                    if(read==0)break;
                    int start=0;
                    while(start<read)
                    {
                        int newline=Array.IndexOf(block,(byte)10,start,read-start);
                        int amount=(newline<0?read:newline)-start;
                        int copy=Math.Min(amount,prefix.Length-length);
                        Buffer.BlockCopy(block,start,prefix,length,copy);
                        length+=copy;
                        if(newline<0)break;
                        try
                        {
                            string head=Encoding.UTF8.GetString(prefix,0,Math.Min(length,256));
                            if(Header.IsMatch(head)) Accept(Encoding.UTF8.GetString(prefix,0,length),item,Offset);
                        }
                        catch(ArgumentException){Invalid=true;}
                        catch(InvalidOperationException){Invalid=true;}
                        length=0; Offset=n+newline+1;start=newline+1;
                    }
                    n+=read;
                }
        }
    }
}
