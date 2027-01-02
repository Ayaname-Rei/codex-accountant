using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed partial class Ledger
    {
        // Do not call the desktop constructor here: it initializes a writable schema.
        internal static Ledger OpenForEditor(string file)
        {
            var db=new Ledger();
            try
            {
                if(sqlite3_open_v2(Utf8(file),out db.database,1,IntPtr.Zero)!=0)throw new IOException();
                db.Execute("PRAGMA busy_timeout=1200; PRAGMA query_only=ON;");
                return db;
            }
            catch {db.Dispose();throw;}
        }
    }

    // One serial reader per extension host. No background UI, hooks or account requests.
    internal sealed class EditorBridge
    {
        readonly string data,root,account,user,plan;
        readonly bool aggregate;
        bool Editor {get{return aggregate || account!=null;}}
        readonly Dictionary<MeterFile,Dictionary<string,QuotaSample>> snapshots=new Dictionary<MeterFile,Dictionary<string,QuotaSample>>();
        sealed class Session
        {
            internal bool Fork,Native,OtherOwner,Anonymous;
            internal string Parent,Id;
        }
        readonly Dictionary<string,Tuple<string,bool?,Session>> ownership=new Dictionary<string,Tuple<string,bool?,Session>>();
        readonly Dictionary<MeterFile,Session> resumed=new Dictionary<MeterFile,Session>();
        readonly HashSet<string> turnKeys=new HashSet<string>(),threadKeys=new HashSet<string>();
        static string Digest(string value)
        {
            using(var hash=SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-","").ToLowerInvariant();
        }
        static string Reference(string thread,string turn)
        {
            return string.IsNullOrEmpty(thread) || string.IsNullOrEmpty(turn)?null:Digest(thread)+Digest(thread+"\n"+turn);
        }
        readonly string catalog=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"prices.json");
        readonly Dictionary<string,MeterFile> live=new Dictionary<string,MeterFile>();
        Dictionary<string,MeterFile> cache=new Dictionary<string,MeterFile>();
        Dictionary<MeterFile,List<UsageAttempt>> parsed=new Dictionary<MeterFile,List<UsageAttempt>>();
        string cacheStamp,priceStamp;
        Prices prices;
        QuotaSample latest;
        int gaps,unknown;
        bool archives;
        // One request at a time on the existing private extension pipe.
        // A failed decode never contributes partial rows or quota evidence.
        byte[] Archive(string path)
        {
            if(!archives)return null;
            Console.WriteLine(Ledger.Json.Serialize(new {archive=path}));
            var line=Console.ReadLine();
            if(string.IsNullOrEmpty(line) || line=="!" || line.Length>45000000)return null;
            try{return Convert.FromBase64String(line);}
            catch(FormatException){return null;}
        }
        static string Stamp(string path)
        {
            var f=new FileInfo(path);
            return f.Exists?f.LastWriteTimeUtc.Ticks+"."+f.Length:"-";
        }
        internal EditorBridge(string data,string root,string account=null,string user=null,string plan=null,bool aggregate=false)
        {
            if(aggregate && string.IsNullOrEmpty(root))throw new InvalidDataException();
            this.aggregate=aggregate;
            if(account!=null || user!=null)
                if(string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(root))
                    throw new InvalidDataException();
            this.data=data;this.root=root;this.account=account;this.user=user;this.plan=plan;
        }
        static void Main()
        {
            Console.InputEncoding=new UTF8Encoding(false);
            Console.OutputEncoding=new UTF8Encoding(false);
            EditorBridge reader=null;
            string line;
            while((line=Console.ReadLine())!=null)
            {
                try
                {
                    // 8192 turn digests plus 30 days of bounded numeric evidence.
                    if(line.Length>2000000)throw new InvalidDataException();
                    var request=Ledger.Json.DeserializeObject(line) as Record;
                    if(request==null)throw new InvalidDataException();
                    var account=Ledger.Text(request,"accountId");
                    var user=Ledger.Text(request,"userId");
                    bool aggregate=object.Equals(Ledger.Get(request,"aggregate"),true);
                    if(request.ContainsKey("accountId") && account==null)throw new InvalidDataException();
                    var dir=Ledger.Text(request,"index");
                    if(!string.IsNullOrEmpty(dir))
                    {
                        if(!System.Text.RegularExpressions.Regex.IsMatch(dir,@"^[A-Za-z]:\\") ||
                            (!aggregate && account==null && !File.Exists(Path.Combine(dir,"state_5.sqlite"))))throw new InvalidDataException();
                        dir=Path.GetFullPath(dir);
                    }
                    else dir=null;
                    var plan=Ledger.Text(request,"plan");
                    if(reader==null || reader.root!=dir || reader.account!=account || reader.user!=user || reader.plan!=plan || reader.aggregate!=aggregate)
                    {
                        var home=aggregate || account!=null?null:Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CodexUsageMonitor","Data");
                        reader=new EditorBridge(home,dir,account,user,plan,aggregate);
                    }
                    reader.archives=dir!=null && object.Equals(Ledger.Get(request,"archives"),true);
                    var keys=(Ledger.Get(request,"folders") as object[]??new object[0]).OfType<string>();
                    var turns=(Ledger.Get(request,"turns") as object[]??new object[0]).OfType<string>();
                    Console.WriteLine(Ledger.Json.Serialize(reader.Read(keys,DateTimeOffset.UtcNow,Ledger.Get(request,"quota") as Record,turns)));
                }
                catch(Exception)
                {
                    reader=null;
                    Console.WriteLine("{\"error\":\"read\"}");
                }
            }
        }
        // Only the two Codex percentages and reset times survive a token_count event.
        static QuotaSample LocalSample(DateTimeOffset at,Record limits)
        {
            var sample=new QuotaSample{At=at,Owner=Ledger.Text(limits,"plan_type")};
            var normalized=new Record();
            foreach(string slot in new[]{"primary","secondary"})
            {
                var source=Ledger.Get(limits,slot) as Record;
                if(source==null)continue;
                normalized[slot]=new Record{{"usedPercent",Ledger.Get(source,"used_percent")},
                    {"windowDurationMins",Ledger.Get(source,"window_minutes")??Ledger.Get(source,"window_duration_mins")},
                    {"resetsAt",Ledger.Get(source,"resets_at")}};
            }
            sample.ReadPool("codex",normalized);
            return sample;
        }
        void Limits(DateTimeOffset at,Record limits,Dictionary<string,QuotaSample> periods)
        {
            var pool=Ledger.Text(limits,"limit_id");
            if((pool!=null && pool!="codex") || at>DateTimeOffset.UtcNow)return;
            var sample=LocalSample(at,limits);
            var tier=sample.Owner;
            if(!string.IsNullOrEmpty(plan) && !string.IsNullOrEmpty(tier) && !string.Equals(plan,tier,StringComparison.OrdinalIgnoreCase))return;
            foreach(var w in sample.Windows.Where(w=>w.Minutes==300 || w.Minutes==10080))
            {
                if(w.Reset<=at.ToUnixTimeSeconds() || w.Reset-w.Minutes*60>at.ToUnixTimeSeconds())continue;
                if(periods==null){if(latest==null || at>latest.At)latest=sample;continue;}
                // Untagged snapshots can supply the current percentage, never seed past plans.
                var key=w.Minutes+"|"+(string.IsNullOrEmpty(tier)?"current":w.Reset.ToString());
                QuotaSample old;
                if(periods.TryGetValue(key,out old) && old.At>=at)continue;
                var entry=new QuotaSample{At=at,Owner=tier};
                entry.Windows.Add(w);
                periods[key]=entry;
            }
        }
        // Only inspect the first record. No inference from filenames, cwd, email or conversation text.
        bool? Owned(string path,string id,out Session session,byte[] archive=null)
        {
            session=new Session();
            try
            {
                using(var stream=archive==null?(Stream)File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete):
                    new MemoryStream(archive,false))
                using(var input=new StreamReader(stream,Encoding.UTF8))
                {
                    var line=new StringBuilder();
                    int ch;
                    while((ch=input.Read())>=0 && ch!='\n')
                    {
                        if(line.Length>=2097152)return null;
                        line.Append((char)ch);
                    }
                    if(ch<0)return null;
                    var header=Ledger.Json.DeserializeObject(line.ToString()) as Record;
                    var meta=Ledger.Get(header,"payload") as Record;
                    if(Ledger.Text(header,"type")!="session_meta" || Ledger.Text(meta,"id")!=id)return null;
                    session.Parent=Ledger.Text(meta,"parent_thread_id");
                    session.Id=Ledger.Text(meta,"session_id");
                    session.Fork=Ledger.Text(meta,"forked_from_id")!=null || session.Parent!=null;
                    var client=Ledger.Text(meta,"originator");
                    session.Native=client=="VS Code" || client=="codex_vscode" || client=="codex_vscode_copilot" ||
                        (string.IsNullOrEmpty(client) && Ledger.Text(meta,"source")=="vscode");
                    string a=Ledger.Text(meta,"creator_account_id"),u=Ledger.Text(meta,"creator_user_id");
                    session.Anonymous=string.IsNullOrEmpty(a) || string.IsNullOrEmpty(u);
                    if(session.Anonymous && !aggregate)return null;
                    session.OtherOwner=session.Anonymous || a!=account || u!=user;
                    return !session.OtherOwner;
                }
            }
            catch(ArgumentException){return null;}
            catch(InvalidOperationException){return null;}
            catch(IOException){return null;}
            catch(UnauthorizedAccessException){return null;}
        }
        bool IdentityMatches(Record record)
        {
            if(record==null)return true;
            foreach(var key in new[]{"account_id","creator_account_id","chatgpt_account_id","user_id","creator_user_id","chatgpt_user_id"})
                if(record.ContainsKey(key) && Ledger.Text(record,key)!=(key.EndsWith("user_id")?user:account))return false;
            return true;
        }
        bool QuotaAllowed(Record record)
        {
            var info=Ledger.Get(record,"info") as Record;
            return IdentityMatches(record) && IdentityMatches(Ledger.Get(record,"usage") as Record) &&
                IdentityMatches(info) && IdentityMatches(Ledger.Get(info,"last_token_usage") as Record) &&
                IdentityMatches(Ledger.Get(record,"rate_limits") as Record);
        }
        bool AllowedResponse(Record record,Session session)
        {
            if(!aggregate && !QuotaAllowed(record))return false;
            if(session.Id!=null && record.ContainsKey("session_id") && Ledger.Text(record,"session_id")!=session.Id)return false;
            if(session.Native && (aggregate || !session.OtherOwner))return true;
            // Never infer a foreign turn from nearby context or replayed snapshots.
            return System.Text.RegularExpressions.Regex.IsMatch(Ledger.Text(record,"turn_id")??"",@"\A[A-Za-z0-9_.:-]{1,200}\z") &&
                (session.Id==null || Ledger.Text(record,"session_id")==session.Id);
        }
        bool AllowedSnapshot(Record record,Session session,string thread)
        {
            var info=Ledger.Get(record,"info") as Record;
            foreach(var part in new[]{record,info,Ledger.Get(info,"last_token_usage") as Record,Ledger.Get(record,"rate_limits") as Record})
            {
                if(part==null)continue;
                if((!aggregate && !IdentityMatches(part)) || (part.ContainsKey("thread_id") && Ledger.Text(part,"thread_id")!=thread) ||
                    (session.Id!=null && part.ContainsKey("session_id") && Ledger.Text(part,"session_id")!=session.Id))return false;
            }
            return true;
        }
        // Attach only numeric quota evidence, never the event or identity fields.
        // A turn can continue under a new login without changing session_meta.
        void PairedUsage(Record post,DateTimeOffset at,Record payload)
        {
            var limits=Ledger.Get(payload,"rate_limits") as Record;
            var info=Ledger.Get(payload,"info") as Record;
            if(limits==null || info==null)return;
            var response=new UsageAttempt{Post=post};
            // Tool execution can delay the adjacent snapshot by many minutes.
            // MeterFile has already checked the usage vector and turn boundary.
            if(at<response.Time || (at-response.Time).TotalMinutes>=300)return;
            if(Ledger.Text(limits,"limit_id")!="codex")
            {
                if(Ledger.Text(limits,"limit_id")!=null)post["quotaConflict"]=true;
                return;
            }
            foreach(var part in new[]{payload,info,limits})
            {
                if(!IdentityMatches(part)){post["quotaConflict"]=true;return;}
                if((part.ContainsKey("turn_id") && Ledger.Text(part,"turn_id")!=response.Turn) ||
                    (part.ContainsKey("thread_id") && Ledger.Text(part,"thread_id")!=response.Thread) ||
                    (part.ContainsKey("session_id") && Ledger.Text(part,"session_id")!=response.Session) ||
                    (part.ContainsKey("response_id") && Ledger.Text(part,"response_id")!=response.Response))
                {post["quotaConflict"]=true;return;}
            }
            post["quotaEvidence"]=LocalSample(at,limits);
            if(SingleWeek(limits,true))post["weeklyOnly"]=true;
        }
        // Count the original slots before normalization. An invalid 5h slot
        // or a partial dual-window snapshot cannot prove weekly-only usage.
        static bool SingleWeek(Record source,bool local)
        {
            var a=Ledger.Get(source,"primary");
            var b=Ledger.Get(source,"secondary");
            if((a==null)==(b==null))return false;
            var w=(a??b) as Record;
            if(w==null)return false;
            var minutes=local?Ledger.Get(w,"window_minutes")??Ledger.Get(w,"window_duration_mins"):Ledger.Get(w,"windowDurationMins");
            var used=Ledger.Get(w,local?"used_percent":"usedPercent");
            var reset=Ledger.Get(w,local?"resets_at":"resetsAt");
            return (minutes is int || minutes is long) && Convert.ToInt64(minutes)==10080 &&
                (reset is int || reset is long) && Convert.ToInt64(reset)>0 &&
                (used is int || used is long || used is double || used is decimal);
        }
        static QuotaWindow Slot(QuotaSample sample,long minutes,DateTimeOffset? responseTime=null)
        {
            if(sample==null || sample.Windows.Count(w=>w.Minutes==minutes)!=1)return null;
            var slot=sample.Windows.First(w=>w.Minutes==minutes);
            // A tool can finish after the short reset. The evidence must have
            // arrived by the online read, but it describes the earlier response.
            var at=(responseTime??sample.At).ToUnixTimeSeconds();
            return slot.Reset>at && slot.Reset-minutes*60<=at?slot:null;
        }
        bool Consistent(UsageAttempt row,QuotaWindow window)
        {
            if(Ledger.Get(row.Post,"quotaConflict")!=null)return false;
            var evidence=Ledger.Get(row.Post,"quotaEvidence") as QuotaSample;
            if(evidence==null)return true;
            if(!string.IsNullOrEmpty(plan) && !string.IsNullOrEmpty(evidence.Owner) &&
                !string.Equals(plan,evidence.Owner,StringComparison.OrdinalIgnoreCase))return false;
            var local=Slot(evidence,window.Minutes,row.Time)??Slot(evidence,window.Minutes);
            // An unused window can move by seconds as the first request starts.
            return local==null || Math.Abs(local.Reset-window.Reset)<=(local.Used==0?5:1);
        }
        static QuotaWindow OnlineShort(QuotaSample online)
        {
            var slot=Slot(online,300);
            if(slot!=null)return slot;
            // Some idle reads have no 5h reset yet. They can still confirm a
            // week with previously authenticated, already finished periods.
            var slots=online.Windows.Where(w=>w.Minutes==300).ToList();
            return slots.Count==1 && slots[0].Reset==0 && slots[0].Used==0?slots[0]:null;
        }
        bool Eligible(UsageAttempt row,QuotaSample online,out QuotaWindow localShort,out QuotaWindow localWeek,bool weeklyOnly=false)
        {
            var evidence=Ledger.Get(row.Post,"quotaEvidence") as QuotaSample;
            localShort=Slot(evidence,300,row.Time);
            localWeek=Slot(evidence,10080,row.Time);
            if(evidence==null || evidence.At>online.At || !row.Price.HasValue || Ledger.Get(row.Post,"quotaConflict")!=null ||
                !string.Equals(plan,evidence.Owner,StringComparison.OrdinalIgnoreCase))return false;
            var liveWeek=Slot(online,10080);
            if(weeklyOnly)return Ledger.Get(row.Post,"weeklyOnly")!=null && !string.IsNullOrEmpty(plan) &&
                localWeek!=null && liveWeek!=null && localWeek.Used>0 && localWeek.Used<=liveWeek.Used &&
                row.Time.ToUnixTimeSeconds()>=liveWeek.Reset-10080*60 && Math.Abs(localWeek.Reset-liveWeek.Reset)<=1;
            return localShort!=null && localWeek!=null && liveWeek!=null &&
                Math.Abs(localWeek.Reset-liveWeek.Reset)<=1 && localWeek.Used<=liveWeek.Used;
        }
        bool MatchesOnline(UsageAttempt row,QuotaSample online,HashSet<Tuple<long,long>> observed,bool weeklyOnly)
        {
            QuotaWindow localShort,localWeek;
            if(!Eligible(row,online,out localShort,out localWeek,weeklyOnly))return false;
            if(weeklyOnly)return localWeek.Reset==Slot(online,10080).Reset;
            // A countdown can oscillate between adjacent seconds. Never infer a
            // pair from proximity or combine halves from separate online reads.
            if(!observed.Contains(Tuple.Create(localShort.Reset,localWeek.Reset)))return false;
            var liveShort=OnlineShort(online);
            // A later verified weekly observation can close a previously
            // authenticated pair. No synthetic 5h read or new reset pair.
            if(liveShort==null)return localWeek.Reset==Slot(online,10080).Reset &&
                localShort.Reset<=online.At.ToUnixTimeSeconds();
            if(liveShort.Reset==0)return localShort.Reset<=online.At.ToUnixTimeSeconds();
            return Math.Abs(localShort.Reset-liveShort.Reset)<=1 ? localShort.Used<=liveShort.Used :
                localShort.Reset<=online.At.ToUnixTimeSeconds() && localShort.Reset<=liveShort.Reset-300*60+1;
        }
        // Only the original exact matches can be endpoints. Do not add a
        // reconstructed pair to the online observations, even for this read.
        bool BoundedDrift(List<UsageAttempt> file,int left,int right,QuotaSample online,HashSet<string> counted,bool weeklyOnly)
        {
            var first=file[left];
            QuotaWindow anchorShort,anchorWeek;
            if(!Eligible(first,online,out anchorShort,out anchorWeek,weeklyOnly))return false;
            var shortUsed=weeklyOnly?0:anchorShort.Used;
            var weekUsed=anchorWeek.Used;
            var distinct=new HashSet<string>{first.Response};
            for(int i=left+1;i<=right;i++)
            {
                var row=file[i];
                var prev=file[i-1];
                QuotaWindow localShort,localWeek;
                if(row.Thread!=first.Thread || row.Turn!=first.Turn || row.Session!=first.Session ||
                    !distinct.Add(row.Response) || (i!=right && counted.Contains(row.Response)) ||
                    Ledger.Number(row.Post,"sequence")!=Ledger.Number(prev.Post,"sequence")+1 ||
                    ((QuotaSample)prev.Post["quotaEvidence"]).At>row.Time ||
                    !Eligible(row,online,out localShort,out localWeek,weeklyOnly))return false;
                int tolerance=i==right?0:1;
                long when=row.Time.ToUnixTimeSeconds();
                if(!weeklyOnly && (Math.Abs(localShort.Reset-anchorShort.Reset)>tolerance || when>=anchorShort.Reset ||
                    localShort.Used<shortUsed || localShort.Used>shortUsed+1))return false;
                if(Math.Abs(localWeek.Reset-anchorWeek.Reset)>tolerance || when>=anchorWeek.Reset ||
                    localWeek.Used<weekUsed || localWeek.Used>weekUsed+1)return false;
                if(!weeklyOnly)shortUsed=localShort.Used;
                weekUsed=localWeek.Used;
            }
            return true;
        }
        static HashSet<Tuple<long,long>> PreviousPairs(Record read,long week,int limit=260)
        {
            var pairs=new HashSet<Tuple<long,long>>();
            foreach(var pair in (Ledger.Get(read,"previous") as object[]??new object[0]).OfType<Record>().Take(limit))
            {
                long a=Ledger.Number(pair,"short")??0,b=Ledger.Number(pair,"week")??0;
                if(a>0 && a<4102444800L && b>=week-1 && b<=week+1)pairs.Add(Tuple.Create(a,b));
            }
            return pairs;
        }
        // One response can belong to both quota windows. Return individual
        // responses once, before either window adds any historical subtotal.
        List<UsageAttempt> Infer(QuotaSample sample,HashSet<Tuple<long,long>> observed,
            IEnumerable<UsageAttempt> candidates,HashSet<string> counted,HashSet<UsageAttempt> drift,
            Dictionary<string,long> matched,bool weeklyOnly=false)
        {
            var rows=new List<UsageAttempt>();
            foreach(var row in candidates)
            {
                if(!MatchesOnline(row,sample,observed,weeklyOnly) || !counted.Add(row.Response))continue;
                rows.Add(row);
                if(matched==null)continue;
                var key=Reference(row.Thread,row.Turn);
                long previous;matched.TryGetValue(key,out previous);
                matched[key]=Math.Max(previous,row.Time.ToUnixTimeMilliseconds());
            }
            if(rows.Count<2)return rows;
            var anchors=new HashSet<UsageAttempt>(rows);
            foreach(var entry in resumed.Where(p=>p.Value.OtherOwner))
            {
                var file=parsed[entry.Key];
                int left=-1;
                for(int i=0;i<file.Count;i++)
                {
                    if(!anchors.Contains(file[i]))continue;
                    if(left>=0 && i>left+1 && BoundedDrift(file,left,i,sample,counted,weeklyOnly))
                        for(int j=left+1;j<i;j++){
                            counted.Add(file[j].Response);
                            if(drift!=null)drift.Add(file[j]);
                            rows.Add(file[j]);
                        }
                    left=i;
                }
            }
            return rows;
        }
        sealed class ApiBlock
        {
            public long Start,End,At,Count;
            public decimal Usd;
        }
        // The JS ledger has reconciled the old week's carried count and cost
        // against its exhausted 5h segments. Never allocate a subtotal to rows.
        void CheckBlocks(Record check,QuotaSample sample,List<UsageAttempt> candidates,
            List<UsageAttempt> accounted,HashSet<string> counted,List<ApiBlock> blocks)
        {
            var week=Slot(sample,10080);
            foreach(var part in (Ledger.Get(check,"parts") as object[]??new object[0]).OfType<Record>().Take(34))
            {
                long end=Ledger.Number(part,"reset")??0,at=Ledger.Number(part,"at")??0;
                long count=Ledger.Number(part,"inferred")??0;
                if(end<=0 || end%1000!=0 || end>sample.At.ToUnixTimeMilliseconds() || count<=0)continue;
                long start=end-18000000;
                decimal usd;
                if(start<(week.Reset-7*86400)*1000 || at<start || at>=end ||
                    !decimal.TryParse(Convert.ToString(Ledger.Get(part,"inferredUsd"),CultureInfo.InvariantCulture),
                        NumberStyles.Float,CultureInfo.InvariantCulture,out usd) || usd<=0 ||
                    blocks.Any(b=>b.Start<end && b.End>start))continue;
                Func<UsageAttempt,bool> within=r=>r.Time.ToUnixTimeMilliseconds()>=start && r.Time.ToUnixTimeMilliseconds()<end;
                // The subtotal contains inferred responses only. An unrelated
                // identified direct response may occur in the very same second.
                // Reject ambiguous snapshots and any candidate already counted
                // anywhere, including in a different local client or segment.
                if(accounted.Any(r=>r.Price.HasValue && within(r) && (Ledger.Number(r.Post,"snapshot")!=0 ||
                    string.IsNullOrEmpty(r.Response) || !counted.Contains(r.Response))) ||
                    candidates.Any(r=>within(r) && counted.Contains(r.Response)))continue;
                var ids=new HashSet<string>();
                decimal total=0;
                foreach(var row in candidates.Where(within))
                {
                    QuotaWindow localShort,localWeek;
                    if(!Eligible(row,sample,out localShort,out localWeek) || localWeek.Reset!=week.Reset ||
                        Math.Abs(localShort.Reset-end/1000)>1 ||
                        ((QuotaSample)row.Post["quotaEvidence"]).At.ToUnixTimeMilliseconds()>at || !ids.Add(row.Response))continue;
                    total+=row.Price.Value;
                }
                if(ids.Count<count || total+.00000001m<usd)continue;
                counted.UnionWith(ids);
                blocks.Add(new ApiBlock{Start=start,End=end,At=sample.At.ToUnixTimeMilliseconds(),Count=count,Usd=usd});
            }
        }
        static readonly int[] Ranges={1,7,30};
        object[] ApiPeriods(Record quota,DateTimeOffset now,DateTimeOffset midnight,bool workspace,
            Func<UsageAttempt,bool> visible,List<UsageAttempt> selected,List<UsageAttempt> accounted,
            List<UsageAttempt> candidates,HashSet<string> responses,List<UsageAttempt> inferred,QuotaSample active)
        {
            var live=inferred.Where(visible).ToList();
            var extra=new Dictionary<UsageAttempt,long>();
            var counted=new HashSet<string>(responses);
            var checks=new List<Tuple<Record,QuotaSample>>();
            var blocks=new List<ApiBlock>();
            long first=midnight.AddDays(-29).ToUnixTimeMilliseconds();
            foreach(var check in (Ledger.Get(quota,"apiChecks") as object[]??new object[0]).OfType<Record>().Take(96))
            {
                long at=Ledger.Number(check,"at")??0;
                if(at<first || at>now.ToUnixTimeMilliseconds())continue;
                var sample=new QuotaSample{At=DateTimeOffset.FromUnixTimeMilliseconds(at)};
                sample.ReadPool("codex",check);
                var brief=Slot(sample,300);
                var week=Slot(sample,10080);
                if(week==null || (brief==null && check.ContainsKey("primary")))continue;
                if(!workspace && check.ContainsKey("parts"))checks.Add(Tuple.Create(check,sample));
                if(active!=null && (sample.At>=active.At || Math.Abs(week.Reset-Slot(active,10080).Reset)<=1))continue;
                var seen=PreviousPairs(check,week.Reset,1024);
                if(seen.Count==0 || (brief!=null && !seen.Contains(Tuple.Create(brief.Reset,week.Reset))))continue;
                foreach(var row in Infer(sample,seen,candidates,counted,null,null).Where(visible))extra.Add(row,at);
            }
            // Exact responses take priority over every historical subtotal.
            foreach(var item in checks)
                CheckBlocks(item.Item1,item.Item2,candidates,accounted,counted,blocks);
            return Ranges.Select(n=>{
                var start=midnight.AddDays(1-n);
                var current=live.Where(r=>r.Time>=start).ToList();
                var past=extra.Where(p=>p.Key.Time>=start).ToList();
                var full=blocks.Where(b=>n!=1 && b.Start>=start.ToUnixTimeMilliseconds()).ToList();
                if(current.Count+past.Count+full.Count==0)return null;
                long at=current.Count>0?active.At.ToUnixTimeMilliseconds():0;
                at=Math.Max(at,past.Select(p=>p.Value).Concat(full.Select(b=>b.At)).DefaultIfEmpty(0).Max());
                decimal direct=selected.Where(r=>r.Time>=start).Sum(r=>r.Price??0);
                decimal inferredUsd=current.Sum(r=>r.Price.Value)+past.Sum(p=>p.Key.Price.Value);
                decimal carriedUsd=full.Sum(b=>b.Usd);
                // Old daily totals have no response IDs. Keep any day touched
                // by supplementary charges out of the daily fallback.
                Func<long,long> day=ms=>(ms+28800000)/86400000;
                var coveredDays=current.Concat(past.Select(p=>p.Key)).Select(r=>day(r.Time.ToUnixTimeMilliseconds()))
                    .Concat(full.SelectMany(b=>new[]{day(b.Start),day(b.End-1)})).Distinct().OrderBy(d=>d).ToArray();
                return (object)new {usd=direct+inferredUsd+carriedUsd,inferred=current.Count+past.Count,inferredUsd,
                    carried=full.Sum(b=>b.Count),carriedUsd,coveredDays,at,cached=current.Count==0};
            }).ToArray();
        }
        IEnumerable<MeterFile> Direct(DateTimeOffset now,Dictionary<string,HistoryThread> books)
        {
            var from=now.AddDays(-31).ToUnixTimeSeconds();
            var threads=Ledger.Catalog(root,false).Where(t=>t.Updated>=from).ToList();
            var paths=HistorySync.Discover(root,threads);
            var seen=new HashSet<string>();
            foreach(var t in threads)
            {
                books.Add(t.Id,t);
                List<string> parts;
                if(!paths.TryGetValue(t.Id,out parts)){if(t.Total>0 && account==null)gaps++;continue;}
                foreach(var path in parts)
                {
                    bool compressed=path.EndsWith(".zst",StringComparison.OrdinalIgnoreCase);
                    if(compressed && !archives){gaps++;continue;}
                    byte[] content=null;
                    seen.Add(path);
                    var f=new FileInfo(path);
                    // Use one metadata snapshot for both the read limit and the
                    // cache stamp. A concurrent append belongs to the next scan.
                    long end=f.Length;
                    string revision=f.LastWriteTimeUtc.Ticks+"."+end;
                    string prefix=f.CreationTimeUtc.Ticks+".",stamp=prefix+revision;
                    Session session=null;
                    if(Editor)
                    {
                        Tuple<string,bool?,Session> match;
                        if(!ownership.TryGetValue(path,out match) || match.Item1!=stamp)
                        {
                            if(compressed && (content=Archive(path))==null){gaps++;continue;}
                            ownership[path]=match=Tuple.Create(stamp,Owned(path,t.Id,out session,content),session);
                        }
                        if(!match.Item2.HasValue){unknown++;live.Remove(path);ownership.Remove(path);continue;}
                        session=match.Item3;
                        // All editor sessions count. For an unrelated client require
                        // a local turn reference to the thread or its parent.
                        if(session.OtherOwner && (aggregate?
                            !session.Native && !threadKeys.Contains(Digest(t.Id)) &&
                                (session.Parent==null || !threadKeys.Contains(Digest(session.Parent))):
                            string.IsNullOrEmpty(plan) || string.IsNullOrEmpty(session.Id) ||
                                !threadKeys.Contains(Digest(t.Id)))){live.Remove(path);continue;}
                        prefix+=session.OtherOwner?"candidate.":session.Native?"native.":"resumed.";
                        stamp=prefix+revision;
                    }
                    MeterFile file;
                    if(!live.TryGetValue(path,out file) || file.Stamp!=stamp)
                    {
                        if(compressed && content==null && (content=Archive(path))==null){gaps++;continue;}
                        if(compressed || file==null || end<=file.Offset || !file.Stamp.StartsWith(prefix,StringComparison.Ordinal))
                        {
                            file=new MeterFile();
                            if(session!=null){
                                file.RequireOwnedResponse=session.Fork || !session.Native || (!aggregate && session.OtherOwner);
                                file.ResponseAllowed=r=>AllowedResponse(r,session);
                                file.SnapshotAllowed=r=>AllowedSnapshot(r,session,t.Id);
                                if(aggregate)file.QuotaAllowed=r=>QuotaAllowed(r) &&
                                    (!session.OtherOwner || !r.ContainsKey("usage") ||
                                        (Ledger.Text(r,"thread_id")==t.Id && !string.IsNullOrEmpty(Ledger.Text(r,"turn_id"))));
                                file.OnPairedUsage=PairedUsage;
                            }
                            // A mixed thread's token_count has no trustworthy client attribution.
                            if(session==null || (session.Native && !session.OtherOwner)){
                                var cycles=account==null?null:new Dictionary<string,QuotaSample>();
                                file.OnLimits=(at,limits)=>Limits(at,limits,cycles);
                                if(cycles!=null)snapshots[file]=cycles;
                            }
                        }
                        if(compressed)
                        {
                            using(var stream=new MemoryStream(content,false))file.ReadMeter(stream,t,content.Length);
                        }
                        else file.Append(path,t,end,null);
                        file.Stamp=stamp;
                        live[path]=file;
                        parsed.Remove(file);
                    }
                    if(session!=null && (!session.Native || session.OtherOwner))resumed[file]=session;
                    yield return file;
                }
            }
            foreach(var key in live.Keys.Where(k=>!seen.Contains(k)).ToList())live.Remove(key);
            foreach(var key in ownership.Keys.Where(k=>!seen.Contains(k)).ToList())ownership.Remove(key);
        }
        IEnumerable<MeterFile> Desktop()
        {
            string history=Path.Combine(data,"history-v6.sqlite");
            string stamp=Stamp(history)+"/"+Stamp(history+"-wal");
            if(stamp!=cacheStamp)
            {
                if(!File.Exists(history))cache.Clear();
                else using(var db=Ledger.OpenForEditor(history))cache=db.RestoreMeters(false,cache);
                cacheStamp=stamp;
            }
            return cache.Values;
        }
        static string Project(string folder)
        {
            using(var hash=SHA256.Create())
                return "codex-"+BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(
                    folder.TrimEnd('\\','/').ToUpperInvariant()))).Replace("-","");
        }
        static List<UsageAttempt> EditorRows(List<UsageAttempt> rows,HashSet<string> responses)
        {
            var turns=new HashSet<string>(rows.Where(r=>Ledger.Number(r.Post,"snapshot")==0 && r.Response!=null)
                .Select(r=>r.Turn));
            if(turns.Count>0)
                rows=rows.Where(r=>Ledger.Number(r.Post,"snapshot")==0
                    ? r.Response!=null && responses.Add(r.Response)
                    : r.Turn!=null && !turns.Contains(null) && !turns.Contains(r.Turn)).ToList();
            return HistorySync.Normalize(rows);
        }
        static object Summary(List<UsageAttempt> rows,HashSet<UsageAttempt> recovered)
        {
            var priced=rows.Where(r=>r.Price.HasValue).ToList();
            var input=rows.Sum(r=>r.Input??0);
            var cached=rows.Sum(r=>r.Cached??0);
            return new {
                count=rows.Count,recovered=rows.Count(recovered.Contains),priced=priced.Count,tokens=rows.Sum(r=>r.Total??0),input,cached,
                reviews=rows.Count(r=>!r.Price.HasValue && r.Model=="codex-auto-review"),
                output=rows.Sum(r=>r.Output??0),usd=priced.Count==0?(decimal?)null:priced.Sum(r=>r.Price),
                models=rows.GroupBy(r=>r.Model).OrderByDescending(g=>g.Sum(r=>r.Total??0)).Take(6)
                    .Select(g=>new {name=g.Key,count=g.Count(),tokens=g.Sum(r=>r.Total??0),
                        usd=g.Any(r=>r.Price.HasValue)?g.Sum(r=>r.Price):null}).ToArray(),
                calls=rows.Take(12).Select(r=>new {at=r.Time.ToUnixTimeMilliseconds(),model=r.Model,
                    tokens=r.Total,usd=r.Price,status=r.Status,speed=ResponseTiming.Throughput(r),first=ResponseTiming.First(r)}).ToArray()
            };
        }
        internal object Read(IEnumerable<string> folders,DateTimeOffset now,Record quota=null,IEnumerable<string> turnsFromEditor=null)
        {
            gaps=unknown=0;
            resumed.Clear();turnKeys.Clear();threadKeys.Clear();
            if(Editor && turnsFromEditor!=null)
                foreach(var key in turnsFromEditor.Take(8192))
                    if(key.Length==128 && System.Text.RegularExpressions.Regex.IsMatch(key,"^[0-9a-f]+$")){
                        turnKeys.Add(key);threadKeys.Add(key.Substring(0,64));
                    }
            var matched=new Dictionary<string,long>();
            var recovered=new HashSet<UsageAttempt>();
            var quotaRows=new HashSet<UsageAttempt>();
            var otherClients=new List<UsageAttempt>();
            var candidates=new List<UsageAttempt>();
            var zone=TimeSpan.FromHours(8);
            var today=now.ToOffset(zone).Date;
            var books=new Dictionary<string,HistoryThread>();
            if(Editor)
            {
                if(prices==null)prices=new Prices(catalog);
            }
            else
            {
                var history=Path.Combine(data,"PriceHistory");
                var stamp=Stamp(Path.Combine(data,"custom-prices.json"))+(Directory.Exists(history)?
                    string.Join("|",Directory.GetFiles(history,"*.json").OrderBy(x=>x).Select(Stamp)):"");
                if(priceStamp!=stamp)
                {
                    prices=new Prices(catalog,data,true);
                    parsed.Clear();
                    priceStamp=stamp;
                }
            }
            var next=new Dictionary<MeterFile,List<UsageAttempt>>();
            string warning=prices.Warning;
            bool unavailable=false;
            IEnumerable<MeterFile> files;
            if(!Editor)files=root==null?Desktop():Direct(now,books);
            else
            {
                try
                {
                    files=Direct(now,books).ToList();
                    if(unknown>0)warning="已排除 "+unknown+" 个无法核实来源的会话。";
                }
                catch(Exception)
                {
                    unavailable=true;
                    latest=null;
                    snapshots.Clear();
                    live.Clear();
                    ownership.Clear();
                    files=new MeterFile[0];
                    warning="暂无可读的 VS Code 计量索引，请在 Codex 中发起请求后刷新。";
                }
            }
            foreach(var file in files)
            {
                if(file.Invalid)gaps++;
                List<UsageAttempt> list;
                if(!parsed.TryGetValue(file,out list))
                {
                    list=file.Data.Where(d=>!file.RequireOwnedResponse || Ledger.Number(d,"snapshot")==0)
                        .Select(d=>new UsageAttempt{Post=d}).Where(r=>r.Thread!=null).ToList();
                    foreach(var row in list)row.Price=prices.Cost(row);
                }
                next[file]=list;
                Session session;
                resumed.TryGetValue(file,out session);
                foreach(var row in list)
                {
                    if(row.Time>now || row.Time.ToOffset(zone).Date<today.AddDays(-29))continue;
                    if(session!=null)
                    {
                        var key=Reference(row.Thread,row.Turn);
                        if(session.OtherOwner && !aggregate)
                        {
                            if(turnKeys.Contains(key))candidates.Add(row);
                            continue;
                        }
                        if(aggregate && session.OtherOwner && !session.Anonymous && account!=null &&
                            !string.IsNullOrEmpty(session.Id) && row.Session==session.Id &&
                            row.Response!=null && Ledger.Number(row.Post,"snapshot")==0 && turnKeys.Contains(key))
                            candidates.Add(row);
                        if(!session.Native && !turnKeys.Contains(key))
                            key=Reference(session.Parent,Ledger.Text(row.Post,"root"));
                        if(!session.Native && !turnKeys.Contains(key))
                        {
                            if(!session.OtherOwner && Ledger.Get(row.Post,"quotaEvidence")!=null)otherClients.Add(row);
                            continue;
                        }
                        if(turnKeys.Contains(key)){
                            long previous;matched.TryGetValue(key,out previous);
                            matched[key]=Math.Max(previous,row.Time.ToUnixTimeMilliseconds());
                            if(!session.Native)recovered.Add(row);
                        }
                    }
                    if(aggregate && account!=null && (session==null || !session.OtherOwner) &&
                        Ledger.Get(row.Post,"quotaConflict")==null)quotaRows.Add(row);
                    HistoryThread book;
                    if(!books.TryGetValue(row.Thread,out book))books[row.Thread]=book=new HistoryThread{Id=row.Thread};
                    book.Rows.Add(row);
                }
            }
            parsed=next;
            foreach(var key in snapshots.Keys.Where(k=>!next.ContainsKey(k)).ToList())snapshots.Remove(key);
            // A delayed token_count can be minutes away from the matching response.
            // Retain legacy turns with no explicit records when formats change mid-thread.
            var responses=new HashSet<string>();
            var usageResponses=aggregate?new HashSet<string>():responses;
            var accountRows=new List<UsageAttempt>();
            foreach(var book in books.Values)
            {
                // An archived copy from another login may be visited first.
                // It must not suppress a matching response in the quota view.
                if(aggregate && account!=null)
                    accountRows.AddRange(EditorRows(book.Rows.Where(quotaRows.Contains).ToList(),responses));
                book.Rows=Editor?EditorRows(book.Rows,usageResponses):HistorySync.Normalize(book.Rows);
            }
            var hooks=new List<UsageAttempt>();
            string dbPath=root==null?Path.Combine(data,"usage.sqlite"):null;
            if(root==null && File.Exists(dbPath))
            {
                using(var db=Ledger.OpenForEditor(dbPath))hooks=db.Attempts(prices)
                    .Where(r=>r.Post!=null && r.Time<=now && r.Time.ToOffset(zone).Date>=today.AddDays(-29)).ToList();
                var timing=new TimingStore(data);
                foreach(var row in hooks)timing.Restore(row);
            }
            var all=HistorySync.Combine(books,hooks,prices).Values.SelectMany(b=>b.Rows)
                .Where(r=>r.Post!=null).OrderByDescending(r=>r.Time).ToList();
            // Deduplicate quota independently. An editor response already in the
            // aggregate may still need verification for the active subscription.
            if(!aggregate)accountRows=all;
            if(account!=null)accountRows=accountRows.Concat(otherClients.Where(r=>responses.Add(r.Response))).ToList();
            var keys=new HashSet<string>(folders.Select(Project));
            var workspace=root!=null && keys.Count>0;
            Func<UsageAttempt,bool> visible=r=>!r.Uncertain && (!workspace || keys.Contains(books[r.Thread].ProjectKey));
            var selected=all.Where(visible).ToList();
            var samples=new List<QuotaSample>();
            var prior=new List<object>();
            var local=root==null?QuotaSample.Load(data):latest;
            if(local!=null)samples.Add(local);
            if(account!=null)
            {
                var first=new DateTimeOffset(today.AddDays(-29),zone);
                var cycles=snapshots.Values.SelectMany(d=>d.Values).Where(s=>s.At>=first && s.At<=now)
                    .GroupBy(s=>s.Windows[0].Minutes+"|"+s.Windows[0].Reset)
                    .Select(g=>g.OrderByDescending(s=>s.At).First()).OrderByDescending(s=>s.At).Take(180).ToList();
                samples.AddRange(cycles.GroupBy(s=>s.Windows[0].Minutes).Select(g=>g.First()));
                foreach(var s in cycles)
                {
                    var slot=s.Windows[0];
                    var start=DateTimeOffset.FromUnixTimeSeconds(slot.Reset).AddMinutes(-slot.Minutes);
                    if(start<first || slot.Used<=0 || string.IsNullOrEmpty(plan) ||
                        !string.Equals(plan,s.Owner,StringComparison.OrdinalIgnoreCase))continue;
                    var rows=accountRows.Where(r=>r.Time>=start && r.Time<=s.At && Consistent(r,slot));
                    var value=QuotaValue.Measure(rows,start,s.At,(decimal)slot.Used,(decimal)slot.Left,false,null);
                    if(value.Cost>0)prior.Add(new {minutes=slot.Minutes,reset=slot.Reset*1000,at=s.At.ToUnixTimeMilliseconds(),
                        remaining=slot.Left,spent=value.Cost,priced=value.Count,missing=value.Missing});
                }
            }
            QuotaSample remote=null;
            if(account!=null && quota!=null && Ledger.Number(quota,"at").HasValue)
            {
                var stamp=DateTimeOffset.FromUnixTimeMilliseconds(Ledger.Number(quota,"at").Value);
                var check=new QuotaSample{At=stamp};
                check.ReadPool("codex",quota);
                if(check.Windows.Count>0 && stamp<=now){remote=check;samples.Add(check);}
            }
            var inferred=new List<UsageAttempt>();
            var drift=new HashSet<UsageAttempt>();
            var observed=new HashSet<Tuple<long,long>>();
            bool paired=remote!=null && !remote.Stale(now) && OnlineShort(remote)!=null && Slot(remote,10080)!=null;
            bool weeklyOnly=remote!=null && !remote.Stale(now) && SingleWeek(quota,false) && Slot(remote,10080)!=null &&
                !samples.Any(s=>Slot(s,300)!=null && !Slot(s,300).Expired(now));
            if(paired)
            {
                var week=Slot(remote,10080).Reset;
                var currentShort=OnlineShort(remote);
                observed=PreviousPairs(quota,week);
                if(currentShort.Reset>0)observed.Add(Tuple.Create(currentShort.Reset,week));
                inferred=Infer(remote,observed,candidates,responses,drift,matched);
            }
            else if(weeklyOnly)inferred=Infer(remote,observed,candidates,responses,drift,matched,true);
            var windows=new List<object>();
            foreach(var item in samples.SelectMany(s=>s.Windows.Select(win=>new {sample=s,win}))
                .Where(x=>(x.win.Minutes==300 || x.win.Minutes==10080) && (x.win.Id??"").StartsWith("codex/",StringComparison.OrdinalIgnoreCase))
                .GroupBy(x=>x.win.Minutes).OrderBy(g=>g.Key)
                .Select(g=>g.OrderByDescending(x=>x.sample==remote && !remote.Stale(now) && !x.win.Expired(now))
                    .ThenByDescending(x=>x.sample.At).First()))
            {
                var sample=item.sample;
                var w=item.win;
                var online=sample==remote;
                bool fresh=!sample.Stale(now) && ((online && w.Reset==0 && w.Used==0) ||
                    (w.Reset>0 && !w.Expired(now) && w.Reset-w.Minutes*60<=sample.At.ToUnixTimeSeconds()));
                var extra=online && fresh?inferred.Where(r=>Math.Abs(Slot(Ledger.Get(r.Post,"quotaEvidence") as QuotaSample,w.Minutes,r.Time).Reset-w.Reset)<=1 &&
                    r.Time.ToUnixTimeSeconds()>=w.Reset-w.Minutes*60)
                    .ToList():new List<UsageAttempt>();
                var adjusted=extra.Where(drift.Contains).ToList();
                var start=DateTimeOffset.FromUnixTimeSeconds(w.Reset).AddMinutes(-w.Minutes);
                var rows=account==null?all:accountRows.Where(r=>r.Time>=start && r.Time<=sample.At && Consistent(r,w)).Concat(extra).ToList();
                var value=fresh && w.Reset>0?QuotaValue.Measure(rows,start,
                    sample.At,(decimal)w.Used,(decimal)w.Left,false,null):new QuotaValue();
                int reviews=account!=null && value.Missing>0?rows.Count(r=>!r.Price.HasValue && r.Model=="codex-auto-review"):0;
                var unverified=new HashSet<string>();
                var pending=new HashSet<string>();
                if(extra.Count>0)
                {
                    // Diagnose gaps only within already matched turns. Do not
                    // assign the other responses or expose their prices.
                    var turns=new HashSet<Tuple<string,string>>(extra.Select(r=>Tuple.Create(r.Thread,r.Turn)));
                    foreach(var row in candidates)
                    {
                        if(row.Time<start || row.Time>sample.At || !row.Price.HasValue || responses.Contains(row.Response) ||
                            Ledger.Get(row.Post,"quotaConflict")!=null || !turns.Contains(Tuple.Create(row.Thread,row.Turn)))continue;
                        unverified.Add(row.Response);
                        var evidence=Ledger.Get(row.Post,"quotaEvidence") as QuotaSample;
                        if(evidence!=null && evidence.At>sample.At)pending.Add(row.Response);
                    }
                }
                // If an entire file disappeared, the JS ledger can check whether
                // an exhausted, authenticated short period preserves its cost.
                var closed=new List<object>();
                if(online && fresh && w.Minutes==10080 && w.Used>0 && OnlineShort(remote)!=null)
                {
                    long current=OnlineShort(remote).Reset;
                    long boundary=current==0?remote.At.ToUnixTimeSeconds():current-300*60;
                    var ended=new Dictionary<long,long>();
                    foreach(var part in (Ledger.Get(quota,"ended") as object[]??new object[0]).OfType<Record>().Take(34))
                    {
                        long reset=Ledger.Number(part,"reset")??0,at=Ledger.Number(part,"at")??0;
                        if(reset>0 && reset%1000==0 && at>=reset-18000000 && at<reset)ended[reset/1000]=at;
                    }
                    var known=observed.Where(p=>p.Item2==w.Reset).Select(p=>p.Item1);
                    foreach(var reset in known.Union(ended.Keys)
                        .Where(s=>s<=boundary && s-300*60>=w.Reset-10080*60))
                    {
                        var until=DateTimeOffset.FromUnixTimeSeconds(reset);
                        var since=until.AddMinutes(-300);
                        if(accountRows.Any(r=>r.Time>=since && r.Time<until && r.Price.HasValue && Consistent(r,w)))continue;
                        var segment=extra.Where(r=>r.Time>=since && r.Time<until).ToList();
                        if(observed.Contains(Tuple.Create(reset,w.Reset))){
                            closed.Add(new {reset=reset*1000,inferred=segment.Count,inferredUsd=segment.Sum(r=>r.Price.Value)});
                            continue;
                        }
                        // An older v4 cache may have evicted all exact pairs.
                        // Only corroborate a stored total for an empty segment.
                        // Never promote candidates to ledger rows or new online pairs.
                        if(segment.Count!=0)continue;
                        var checkedAt=ended[reset];
                        var ids=new HashSet<string>();
                        decimal checkedUsd=0;
                        foreach(var row in candidates)
                        {
                            if(row.Time<since || row.Time>=until || responses.Contains(row.Response))continue;
                            QuotaWindow localShort,localWeek;
                            if(!Eligible(row,remote,out localShort,out localWeek) || localWeek.Reset!=w.Reset ||
                                Math.Abs(localShort.Reset-reset)>1 ||
                                ((QuotaSample)row.Post["quotaEvidence"]).At.ToUnixTimeMilliseconds()>checkedAt ||
                                !ids.Add(row.Response))continue;
                            checkedUsd+=row.Price.Value;
                        }
                        closed.Add(new {reset=reset*1000,inferred=0,inferredUsd=0m,checkedAt,checkedWeek=w.Reset*1000,
                            @checked=ids.Count,checkedUsd,overlap=ids.Count(unverified.Contains)});
                    }
                }
                windows.Add(new {minutes=w.Minutes,remaining=w.Left,reset=w.Reset*1000,at=sample.At.ToUnixTimeMilliseconds(),
                    closed,reviews,unverified=unverified.Count,pending=pending.Count,drift=adjusted.Count,driftUsd=adjusted.Sum(r=>r.Price.Value),
                    paired,weeklyOnly=weeklyOnly && online,unavailable,
                    online,fresh,capacity=value.Capacity,left=value.Remaining,priced=value.Count,missing=value.Missing,
                    inferred=extra.Count,inferredUsd=extra.Sum(r=>r.Price.Value),
                    spent=value.Count>0?(decimal?)value.Cost:null});
            }
            // Display only. All three calendar ranges use the same deduplicated evidence.
            var apiPeriods=!aggregate && account!=null && candidates.Count>0?ApiPeriods(quota,now,new DateTimeOffset(today,zone),
                workspace,visible,selected,accountRows,candidates,responses,inferred,paired || weeklyOnly?remote:null):null;
            if(Editor && all.Count==0 && (apiPeriods==null || apiPeriods[2]==null) && string.IsNullOrEmpty(warning))
                warning="近 30 天没有可读取的 Windows VS Code 请求明细。请使用 Codex 后刷新。";
            var daily=selected.GroupBy(r=>r.Time.ToOffset(zone).Date).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Total??0));
            var totals=!Editor?null:all.Where(r=>!r.Uncertain).GroupBy(r=>r.Time.ToOffset(zone).Date)
                .Select(g=>new {day=(g.Key-new DateTime(1970,1,1)).Days,tokens=g.Sum(r=>r.Total??0),count=g.Count(),
                    priced=g.Count(r=>r.Price.HasValue),usd=g.Any(r=>r.Price.HasValue)?g.Sum(r=>r.Price):null}).ToArray();
            return new {
                source=Editor?"vscode":root==null?"desktop":"direct",aggregate,workspace,gaps,warning,unavailable,
                matchedTurns=matched.Select(p=>new { @ref=p.Key,at=p.Value }).ToArray(),
                available=root!=null || File.Exists(dbPath) || cache.Count>0,
                windows,prior,apiPeriods,daily=totals,at=now.ToUnixTimeMilliseconds(),last=selected.Count==0?(long?)null:selected[0].Time.ToUnixTimeMilliseconds(),
                days=Enumerable.Range(0,30).Select(i=>{var d=today.AddDays(i-29);return new {day=d.ToString("MM-dd",CultureInfo.InvariantCulture),
                    tokens=daily.ContainsKey(d)?daily[d]:0};}).ToArray(),
                periods=Ranges.Select(n=>Summary(selected.Where(r=>r.Time.ToOffset(zone).Date>=today.AddDays(1-n)).ToList(),recovered)).ToArray()
            };
        }
    }
}
