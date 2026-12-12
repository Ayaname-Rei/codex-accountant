using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
namespace CodexUsageMonitor
{
    internal static class QuotaReader
    {
        internal static string FindEngine()
        {
            foreach (var process in Process.GetProcessesByName("codex"))
            using (process)
            {
                try
                {
                    string file = process.MainModule.FileName;
                    const string prefix = @"C:\Program Files\WindowsApps\OpenAI.Codex_";
                    if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        file.EndsWith(@"_2p2nqsd0c76g0\app\resources\codex.exe", StringComparison.OrdinalIgnoreCase))
                        return file;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            return null;
        }

        internal static QuotaSample Fetch()
        {
            var path=FindEngine();
            if(path==null)throw new FileNotFoundException();
            using(var server=new Process {StartInfo=new ProcessStartInfo(path,"app-server --listen stdio://"){
                UseShellExecute=false,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
                CreateNoWindow=true }})
            {
                var clock=Stopwatch.StartNew();
                server.Start();
                server.ErrorDataReceived+=(sender,evt)=>{};
                server.BeginErrorReadLine();
                try
                {
                    Send(server,Ledger.Json.Serialize(new {id=1,method="initialize",@params=new {
                        clientInfo=new {name="codex-usage-monitor",version="0.8.0"},capabilities=new {explicitGatewayOauth=true}}}));
                    Receive(server,clock,1);
                    Send(server,Ledger.Json.Serialize(new {method="initialized"}));
                    Send(server,Ledger.Json.Serialize(new {id=2,method="account/rateLimits/read"}));
                    var result=Receive(server,clock,2);
                    var sample=Parse(result,DateTimeOffset.UtcNow);
                    // Identity stays in memory for continuity checks only. Never save account fields.
                    try
                    {
                        // Slow startup or rate-limit reads must not consume the identity lookup's budget.
                        clock.Restart();
                        Send(server,Ledger.Json.Serialize(new {id=3,method="account/read",@params=new {refreshToken=false}}));
                        var data=Ledger.Get(Receive(server,clock,3,3000),"account") as Dictionary<string,object>;
                        var account=Ledger.Text(data,"accountId");
                        if(string.IsNullOrWhiteSpace(account))account=Ledger.Text(data,"email");
                        if(!string.IsNullOrWhiteSpace(account))
                            using(var hash=System.Security.Cryptography.SHA256.Create())
                                sample.Owner=Convert.ToBase64String(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(account)));
                    }
                    catch(Exception) { sample.Owner=null; }
                    return sample;
                }
                finally { server.StandardInput.Close(); if(!server.WaitForExit(750))server.Kill(); }
            }
        }

        internal static QuotaSample Parse(Dictionary<string,object> result,DateTimeOffset stamp)
        {
            var sample=new QuotaSample{At=stamp};
            var pools=Ledger.Get(result,"rateLimitsByLimitId") as Dictionary<string,object>;
            if(pools!=null)
                foreach(var pair in pools.OrderBy(p=>p.Key))
                    sample.ReadPool(pair.Key,pair.Value as Dictionary<string,object>);
            if(sample.Windows.Count==0)sample.ReadPool("codex",Ledger.Get(result,"rateLimits") as Dictionary<string,object>);
            if(sample.Windows.Count==0)throw new InvalidDataException();
            return sample;
        }

        private static void Send(Process server, string line)
        {
            server.StandardInput.WriteLine(line);
            server.StandardInput.Flush();
        }

        private static Dictionary<string, object> Receive(Process server, Stopwatch clock, int id, int timeoutMs=10000)
        {
            while (clock.ElapsedMilliseconds < timeoutMs)
            {
                var read = server.StandardOutput.ReadLineAsync();
                if (!read.Wait(Math.Max(1, timeoutMs - (int)clock.ElapsedMilliseconds)) || read.Result == null) break;
                if (read.Result.Length > 262144) continue;
                var data = Ledger.Json.DeserializeObject(read.Result) as Dictionary<string, object>;
                if (Ledger.Number(data, "id") != id) continue;
                var result = Ledger.Get(data, "result") as Dictionary<string, object>;
                if(result==null)
                {
                    var error=Ledger.Get(data,"error") as Dictionary<string,object>;
                    var message=Ledger.Text(error,"message")??"";
                    if(Ledger.Number(error,"code")==401 || message.IndexOf("not logged in",StringComparison.OrdinalIgnoreCase)>=0 ||
                        message.IndexOf("unauthorized",StringComparison.OrdinalIgnoreCase)>=0)throw new UnauthorizedAccessException();
                    throw new InvalidDataException();
                }
                return result;
            }
            throw new TimeoutException();
        }

    }

    internal sealed class QuotaWindow
    {
        internal string Id, Name;
        internal long Minutes, Reset;
        internal double Used;
        internal double Left {get{return 100-Used;}}
        internal string Key {get{return Id+"|"+Minutes+"|"+Reset;}}
        internal string Label {get{return Minutes==10080?"每周":Minutes<=0?"额度":Minutes%60==0?(Minutes/60)+"h":Minutes+"min";}}
        internal bool Expired(DateTimeOffset now) {return Reset>0 && Reset<=now.ToUnixTimeSeconds();}
    }

    internal sealed class QuotaSample
    {
        internal DateTimeOffset At;
        internal string Owner;
        internal readonly List<QuotaWindow> Windows=new List<QuotaWindow>();
        internal bool Stale(DateTimeOffset now){return now<At || (now-At).TotalMinutes>5;}
        internal void ReadPool(string id,Dictionary<string,object> pool)
        {
            foreach(string slot in new[]{"primary","secondary"})
            {
                var win=Ledger.Get(pool,slot) as Dictionary<string,object>;
                var value=Ledger.Get(win,"usedPercent");
                double used;
                if(value==null || !double.TryParse(Convert.ToString(value,CultureInfo.InvariantCulture),NumberStyles.Float,CultureInfo.InvariantCulture,out used)
                    || double.IsNaN(used) || used<0 || used>100)continue;
                long reset=Ledger.Number(win,"resetsAt")??0;
                Windows.Add(new QuotaWindow{Id=id+"/"+slot,Name=Ledger.Text(pool,"limitName")??id,Used=used,
                    Minutes=Ledger.Number(win,"windowDurationMins")??0,Reset=reset>0 && reset<4102444800L?reset:0});
            }
        }
        internal void Save(string home)
        {
            var file=Path.Combine(home,"quota.json");
            var temp=file+".pending";
            File.WriteAllText(temp,Ledger.Json.Serialize(new {at=At.ToString("o"),windows=Windows.Select(w=>
                new {id=w.Id,name=w.Name,minutes=w.Minutes,used=w.Used,reset=w.Reset}).ToArray()}));
            if(File.Exists(file))File.Replace(temp,file,null);else File.Move(temp,file);
        }
        internal static QuotaSample Load(string home)
        {
            try
            {
                var path=Path.Combine(home,"quota.json");
                if(!File.Exists(path)||new FileInfo(path).Length>262144)return null;
                var data=Ledger.Json.DeserializeObject(File.ReadAllText(path)) as Dictionary<string,object>;
                var sample=new QuotaSample{At=DateTimeOffset.ParseExact(Ledger.Text(data,"at"),"o",CultureInfo.InvariantCulture,DateTimeStyles.None)};
                foreach(Dictionary<string,object> row in (object[])Ledger.Get(data,"windows"))
                {
                    long reset=Ledger.Number(row,"reset")??0;
                    double used=Convert.ToDouble(Ledger.Get(row,"used"),CultureInfo.InvariantCulture);
                    if(used>=0 && used<=100 && Ledger.Get(row,"used")!=null)
                        sample.Windows.Add(new QuotaWindow{Id=Ledger.Text(row,"id")??"legacy",Name=Ledger.Text(row,"name")??"Codex",
                            Minutes=Ledger.Number(row,"minutes")??0,Used=used,Reset=reset>0 && reset<4102444800L?reset:0});
                }
                return sample.Windows.Count>0?sample:null;
            }
            catch(Exception){return null;}
        }
    }

    // A cumulative interval survives the short speed forecast's one-hour cutoff.
    // Only the endpoints and sample count are needed, never a second copy of usage.
    internal sealed class QuotaPeriod
    {
        internal DateTimeOffset FirstAt, LastAt;
        internal decimal FirstUsed, LastUsed;
        internal int Samples;
        internal long Reset;
        internal bool Interrupted;
        internal QuotaPeriod Previous;
    }

    internal sealed class QuotaTrend
    {
        private readonly List<QuotaSample> samples=new List<QuotaSample>();
        private readonly Dictionary<string,int> notified=new Dictionary<string,int>();
        private Dictionary<string,QuotaPeriod> periods=new Dictionary<string,QuotaPeriod>();
        internal QuotaPeriod Period(QuotaWindow w)
        {
            QuotaPeriod period;
            return periods.TryGetValue(w.Key,out period)?period:null;
        }
        private string lastKnownOwner;
        private DateTimeOffset changedOwner;
        private readonly Dictionary<string,DateTimeOffset> changedWindows=new Dictionary<string,DateTimeOffset>();
        internal bool ChangedSince(QuotaWindow w,DateTimeOffset start)
        {
            DateTimeOffset changed;
            return changedOwner>=start || (changedWindows.TryGetValue(w.Id,out changed) && changed>=start);
        }
        internal void Add(QuotaSample next)
        {
            var last=samples.LastOrDefault();
            // A missing identity interrupts forecasting, but is not evidence of a switch.
            // Remember the last verified owner across gaps so A -> unknown -> B is isolated.
            bool verified=!string.IsNullOrEmpty(next.Owner);
            bool continuous=last!=null && next.Owner==last.Owner && next.At>last.At;
            if((last!=null && next.At<=last.At) ||
                (verified && lastKnownOwner!=null && next.Owner!=lastKnownOwner))changedOwner=next.At;
            if(verified)lastKnownOwner=next.Owner;
            var current=new Dictionary<string,QuotaPeriod>();
            foreach(var w in next.Windows)
            {
                if((w.Minutes!=300 && w.Minutes!=10080) ||
                    w.Reset<=0 || w.Expired(next.At) || w.Reset-w.Minutes*60>next.At.ToUnixTimeSeconds())continue;
                var start=DateTimeOffset.FromUnixTimeSeconds(w.Reset).AddMinutes(-w.Minutes);
                var previous=last==null?null:last.Windows.FirstOrDefault(p=>p.Id==w.Id);
                var old=continuous && previous!=null?Period(previous):null;
                bool reset=previous!=null && previous.Reset>0 && previous.Reset<=start.ToUnixTimeSeconds()
                    && previous.Minutes==w.Minutes;
                bool same=previous!=null && previous.Key==w.Key && previous.Used<=w.Used;
                if(previous!=null && !same && !reset)changedWindows[w.Id]=next.At;
                if(!verified)continue;
                var period=same?old:null;
                if(period==null)
                {
                    period=new QuotaPeriod{FirstAt=next.At,FirstUsed=(decimal)w.Used,
                        Reset=w.Reset,Interrupted=ChangedSince(w,start)};
                    // Keep only one same-account reference, never an unbounded chain.
                    if(reset && old!=null && !period.Interrupted && !old.Interrupted && old.LastUsed>=5 &&
                        (next.At-old.LastAt).TotalMinutes<=w.Minutes)
                    {
                        old.Previous=null;
                        period.Previous=old;
                    }
                }
                period.LastAt=next.At;
                period.LastUsed=(decimal)w.Used;
                period.Samples++;
                current[w.Key]=period;
            }
            periods=current;
            if(!continuous || (next.At-last.At).TotalMinutes>15)
            {
                samples.Clear();
                notified.Clear();
            }
            samples.RemoveAll(s=>(next.At-s.At).TotalMinutes>60);
            samples.Add(next);
        }
        private QuotaSample Baseline(QuotaWindow window,DateTimeOffset now)
        {
            var last=samples.LastOrDefault();
            if(last==null || string.IsNullOrEmpty(last.Owner) || last.Stale(now) || window.Reset==0 || window.Expired(now))return null;
            double prev=window.Used;
            int count=0;
            double duration=0;
            for(int i=samples.Count-1;i>=0;i--)
            {
                var point=samples[i].Windows.FirstOrDefault(w=>w.Key==window.Key);
                if(point==null || point.Used>prev)break;
                count++; prev=point.Used;
                duration=(last.At-samples[i].At).TotalHours;
            }
            return count>=3 && duration>=1.0/6 && window.Used>prev?samples[samples.Count-count]:null;
        }
        internal double? Speed(QuotaWindow window,DateTimeOffset now)
        {
            var start=Baseline(window,now);
            if(start==null)return null;
            var first=start.Windows.First(w=>w.Key==window.Key);
            return (window.Used-first.Used)/(samples.Last().At-start.At).TotalHours;
        }
        internal int Alert(QuotaWindow win,int[] levels)
        {
            int level=levels.Where(v=>win.Left<=v).DefaultIfEmpty(0).Min();
            int old;
            if(level==0 || (notified.TryGetValue(win.Key,out old) && old<=level))return 0;
            notified[win.Key]=level;
            return level;
        }
    }
}
