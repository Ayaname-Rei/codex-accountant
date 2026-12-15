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
        readonly string data,root;
        readonly string catalog=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"prices.json");
        readonly Dictionary<string,MeterFile> live=new Dictionary<string,MeterFile>();
        Dictionary<string,MeterFile> cache=new Dictionary<string,MeterFile>();
        Dictionary<MeterFile,List<UsageAttempt>> parsed=new Dictionary<MeterFile,List<UsageAttempt>>();
        string cacheStamp,priceStamp;
        Prices prices;
        QuotaSample latest;
        int gaps;
        static string Stamp(string path)
        {
            var f=new FileInfo(path);
            return f.Exists?f.LastWriteTimeUtc.Ticks+"."+f.Length:"-";
        }
        internal EditorBridge(string data,string root){this.data=data;this.root=root;}
        static void Main()
        {
            Console.InputEncoding=new UTF8Encoding(false);
            Console.OutputEncoding=new UTF8Encoding(false);
            var home=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CodexUsageMonitor","Data");
            EditorBridge reader=null;
            string line;
            while((line=Console.ReadLine())!=null)
            {
                try
                {
                    if(line.Length>65536)throw new InvalidDataException();
                    var request=Ledger.Json.DeserializeObject(line) as Record;
                    var dir=Ledger.Text(request,"index");
                    if(!string.IsNullOrEmpty(dir))
                    {
                        if(!System.Text.RegularExpressions.Regex.IsMatch(dir,@"^[A-Za-z]:\\") ||
                            !File.Exists(Path.Combine(dir,"state_5.sqlite")))throw new InvalidDataException();
                        dir=Path.GetFullPath(dir);
                    }
                    else dir=null;
                    if(reader==null || reader.root!=dir)reader=new EditorBridge(home,dir);
                    var keys=(Ledger.Get(request,"folders") as object[]??new object[0]).OfType<string>();
                    Console.WriteLine(Ledger.Json.Serialize(reader.Read(keys,DateTimeOffset.UtcNow)));
                }
                catch(Exception)
                {
                    reader=null;
                    Console.WriteLine("{\"error\":\"read\"}");
                }
            }
        }
        // Only the two Codex percentages and reset times survive a token_count event.
        void Limits(DateTimeOffset at,Record limits)
        {
            var pool=Ledger.Text(limits,"limit_id");
            if((pool!=null && pool!="codex") || (latest!=null && at<=latest.At) || at>DateTimeOffset.UtcNow)return;
            var sample=new QuotaSample{At=at};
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
            if(sample.Windows.Any(w=>w.Minutes==300 || w.Minutes==10080))latest=sample;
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
                if(!paths.TryGetValue(t.Id,out parts)){if(t.Total>0)gaps++;continue;}
                foreach(var path in parts)
                {
                    if(path.EndsWith(".zst",StringComparison.OrdinalIgnoreCase)){gaps++;continue;}
                    seen.Add(path);
                    var f=new FileInfo(path);
                    string prefix=f.CreationTimeUtc.Ticks+".",stamp=prefix+Stamp(path);
                    MeterFile file;
                    if(!live.TryGetValue(path,out file) || file.Stamp!=stamp)
                    {
                        if(file==null || f.Length<=file.Offset || !file.Stamp.StartsWith(prefix,StringComparison.Ordinal))
                            file=new MeterFile{OnLimits=Limits};
                        file.Append(path,t,f.Length,null);
                        file.Stamp=stamp;
                        live[path]=file;
                        parsed.Remove(file);
                    }
                    yield return file;
                }
            }
            foreach(var key in live.Keys.Where(k=>!seen.Contains(k)).ToList())live.Remove(key);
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
        static object Summary(List<UsageAttempt> rows,DateTime today)
        {
            var priced=rows.Where(r=>r.Price.HasValue).ToList();
            var input=rows.Sum(r=>r.Input??0);
            var cached=rows.Sum(r=>r.Cached??0);
            return new {
                count=rows.Count,priced=priced.Count,tokens=rows.Sum(r=>r.Total??0),input,cached,
                output=rows.Sum(r=>r.Output??0),usd=priced.Count==0?(decimal?)null:priced.Sum(r=>r.Price),
                models=rows.GroupBy(r=>r.Model).OrderByDescending(g=>g.Sum(r=>r.Total??0)).Take(6)
                    .Select(g=>new {name=g.Key,count=g.Count(),tokens=g.Sum(r=>r.Total??0),
                        usd=g.Any(r=>r.Price.HasValue)?g.Sum(r=>r.Price):null}).ToArray(),
                calls=rows.Take(12).Select(r=>new {at=r.Time.ToUnixTimeMilliseconds(),model=r.Model,
                    tokens=r.Total,usd=r.Price,status=r.Status,speed=ResponseTiming.Throughput(r),first=ResponseTiming.First(r)}).ToArray()
            };
        }
        internal object Read(IEnumerable<string> folders,DateTimeOffset now)
        {
            gaps=0;
            var zone=TimeSpan.FromHours(8);
            var today=now.ToOffset(zone).Date;
            var books=new Dictionary<string,HistoryThread>();
            var history=Path.Combine(data,"PriceHistory");
            var stamp=Stamp(Path.Combine(data,"custom-prices.json"))+(Directory.Exists(history)?
                string.Join("|",Directory.GetFiles(history,"*.json").OrderBy(x=>x).Select(Stamp)):"");
            if(priceStamp!=stamp)
            {
                prices=new Prices(catalog,data,true);
                parsed.Clear();
                priceStamp=stamp;
            }
            var next=new Dictionary<MeterFile,List<UsageAttempt>>();
            var files=root==null?Desktop():Direct(now,books);
            foreach(var file in files)
            {
                if(file.Invalid)gaps++;
                List<UsageAttempt> list;
                if(!parsed.TryGetValue(file,out list))
                {
                    list=file.Data.Select(d=>new UsageAttempt{Post=d}).Where(r=>r.Thread!=null).ToList();
                    foreach(var row in list)row.Price=prices.Cost(row);
                }
                next[file]=list;
                foreach(var row in list)
                {
                    if(row.Time>now || row.Time.ToOffset(zone).Date<today.AddDays(-29))continue;
                    HistoryThread book;
                    if(!books.TryGetValue(row.Thread,out book))books[row.Thread]=book=new HistoryThread{Id=row.Thread};
                    book.Rows.Add(row);
                }
            }
            parsed=next;
            foreach(var book in books.Values)book.Rows=HistorySync.Normalize(book.Rows);
            var hooks=new List<UsageAttempt>();
            string dbPath=Path.Combine(data,"usage.sqlite");
            if(root==null && File.Exists(dbPath))
            {
                using(var db=Ledger.OpenForEditor(dbPath))hooks=db.Attempts(prices)
                    .Where(r=>r.Post!=null && r.Time<=now && r.Time.ToOffset(zone).Date>=today.AddDays(-29)).ToList();
                var timing=new TimingStore(data);
                foreach(var row in hooks)timing.Restore(row);
            }
            var all=HistorySync.Combine(books,hooks,prices).Values.SelectMany(b=>b.Rows)
                .Where(r=>r.Post!=null).OrderByDescending(r=>r.Time).ToList();
            var keys=new HashSet<string>(folders.Select(Project));
            var workspace=root!=null && keys.Count>0;
            var selected=all.Where(r=>!r.Uncertain && (!workspace || keys.Contains(books[r.Thread].ProjectKey))).ToList();
            var sample=root==null?QuotaSample.Load(data):latest;
            var windows=new List<object>();
            if(sample!=null)
            foreach(var w in sample.Windows.Where(w=>(w.Minutes==300 || w.Minutes==10080) &&
                (w.Id??"").StartsWith("codex/",StringComparison.OrdinalIgnoreCase)).OrderBy(w=>w.Minutes))
            {
                bool fresh=!sample.Stale(now) && w.Reset>0 && !w.Expired(now) &&
                    w.Reset-w.Minutes*60<=sample.At.ToUnixTimeSeconds();
                var value=fresh?QuotaValue.Measure(all,DateTimeOffset.FromUnixTimeSeconds(w.Reset).AddMinutes(-w.Minutes),
                    sample.At,(decimal)w.Used,(decimal)w.Left,false,null):new QuotaValue();
                windows.Add(new {minutes=w.Minutes,remaining=w.Left,reset=w.Reset*1000,at=sample.At.ToUnixTimeMilliseconds(),
                    fresh,capacity=value.Capacity,left=value.Remaining,priced=value.Count,missing=value.Missing});
            }
            var daily=selected.GroupBy(r=>r.Time.ToOffset(zone).Date).ToDictionary(g=>g.Key,g=>g.Sum(r=>r.Total??0));
            return new {
                source=root==null?"desktop":"direct",workspace,gaps,warning=prices.Warning,
                available=root!=null || File.Exists(dbPath) || cache.Count>0,
                windows,at=now.ToUnixTimeMilliseconds(),last=selected.Count==0?(long?)null:selected[0].Time.ToUnixTimeMilliseconds(),
                days=Enumerable.Range(0,7).Select(i=>{var d=today.AddDays(i-6);return new {day=d.ToString("MM-dd",CultureInfo.InvariantCulture),
                    tokens=daily.ContainsKey(d)?daily[d]:0};}).ToArray(),
                periods=new[]{1,7,30}.Select(n=>Summary(selected.Where(r=>r.Time.ToOffset(zone).Date>=today.AddDays(1-n)).ToList(),today)).ToArray()
            };
        }
    }
}
