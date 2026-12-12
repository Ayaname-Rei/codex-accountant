using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Security.Cryptography;

namespace CodexUsageMonitor
{
    // Latencies belong to attempts, not to turns. Do not persist the UI element, text or title.
    internal sealed class ResponseTiming
    {
        internal double? FirstMs;
        internal bool Observed;
        internal static bool Complete(UsageAttempt r)
        {
            return r!=null && !r.Uncertain && r.Post!=null && Ledger.Text(r.Post,"status")=="completed";
        }
        internal static double? Throughput(UsageAttempt r)
        {
            if(!Complete(r) || r.Duration.GetValueOrDefault()<=0 || r.Output.GetValueOrDefault()<=0)return null;
            return r.Output.Value/r.Duration.Value;
        }
        internal static double? First(UsageAttempt r)
        {
            if(r==null || r.Uncertain || r.Timing==null || (r.Post!=null && !Complete(r)))return null;
            double? ms=r.Timing.FirstMs;
            if(!(ms>0) || ms>600000 || (r.Post!=null && !(r.Duration*1000>=ms)))return null;
            return ms;
        }
        internal static string Source(UsageAttempt r)
        {
            if(!First(r).HasValue)return "—";
            return r.Timing.Observed?"界面观测":"首段事件";
        }
        internal static string Missing(UsageAttempt r)
        {
            if(r==null)return "没有主请求";
            if(r.Uncertain)return "疑似重复";
            if(r.Post==null)return r.Running?"等待请求结束":"缺少结束事件";
            if(!Complete(r))return r.Status;
            if(!(r.Duration>0))return "缺少配对的起止计时";
            if(!First(r).HasValue)return "未捕获可确认的首字，可能为工具请求或界面不可见";
            if(!r.Output.HasValue)return "无输出计数";
            return "";
        }
        internal static string Key(UsageAttempt r)
        {
            var pre=r.Pre;
            string request=Ledger.Text(pre,"request"),thread=Ledger.Text(pre,"thread"),turn=Ledger.Text(pre,"turn");
            var attempt=Ledger.Number(pre,"attempt");
            if(string.IsNullOrEmpty(thread)||string.IsNullOrEmpty(turn)||string.IsNullOrEmpty(request)||!attempt.HasValue)return null;
            using(var hash=SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(Ledger.Json.Serialize(
                    new object[]{thread,turn,request,attempt,Ledger.Text(pre,"utc"),Ledger.Number(pre,"tick")})))).Replace("-","");
        }
    }

    internal sealed class TimingStore
    {
        private readonly string file;
        private readonly Dictionary<string,double> measurements=new Dictionary<string,double>();
        internal bool Failed;
        internal TimingStore(string home)
        {
            file=Path.Combine(home,"first-visible-v1.txt");
            try
            {
                if(!File.Exists(file))return;
                foreach(string line in File.ReadLines(file))
                {
                    double value;
                    if(line.Length>65 && line[64]==' ' && double.TryParse(line.Substring(65),NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture,out value) && value>0 && value<=600000)measurements[line.Substring(0,64)]=value;
                }
            }
            catch(IOException){Failed=true;}
            catch(UnauthorizedAccessException){Failed=true;}
        }
        internal void Restore(UsageAttempt row)
        {
            if(row.Pre==null || row.Timing!=null || row.TimingChecked || row.Post==null)return;
            row.TimingChecked=true;
            if(!ResponseTiming.Complete(row) || !(row.Duration>0))return;
            var key=ResponseTiming.Key(row);
            double ms;
            if(key!=null && measurements.TryGetValue(key,out ms) && row.Duration*1000>=ms)
                row.Timing=new ResponseTiming{FirstMs=ms,Observed=true};
        }
        internal void Save(UsageAttempt row)
        {
            double? ms=ResponseTiming.First(row);
            if(!ms.HasValue || !ResponseTiming.Complete(row) || !row.Timing.Observed)return;
            var key=ResponseTiming.Key(row);
            if(key==null || measurements.ContainsKey(key))return;
            measurements[key]=ms.Value;
            try{File.AppendAllText(file,key+" "+ms.Value.ToString("0.###",CultureInfo.InvariantCulture)+Environment.NewLine);}
            catch(IOException){Failed=true;}
            catch(UnauthorizedAccessException){Failed=true;}
        }
    }

    internal sealed class VisualSignal
    {
        internal string Thread;
        internal long At,Confirmed,Since;
        internal static bool Match(UsageAttempt row,VisualSignal signal)
        {
            if(row.Pre==null || row.Uncertain || row.Thread!=signal.Thread || row.Agent!="主代理" ||
                Ledger.Number(row.Pre,"frequency")!=Stopwatch.Frequency || Ledger.Number(row.Pre,"attempt")==null ||
                string.IsNullOrEmpty(Ledger.Text(row.Pre,"request")) || string.IsNullOrEmpty(Ledger.Text(row.Pre,"turn")))return false;
            var start=Ledger.Number(row.Pre,"tick");
            var finish=Ledger.Number(row.Post,"tick");
            return start>=signal.Since && start<signal.At && signal.Confirmed>signal.At &&
                signal.At-start<=600L*Stopwatch.Frequency &&
                (row.Post==null?row.Running:row.Duration>0 && finish>=signal.Confirmed);
        }
        internal bool Apply(List<UsageAttempt> candidates,TimingStore store)
        {
            var matches=candidates.Where(r=>Match(r,this)).Take(2).ToList();
            if(matches.Count!=1)return false;
            var row=matches[0];
            if(row.Timing!=null || (row.Post!=null && !ResponseTiming.Complete(row)))return false;
            var began=Ledger.Number(row.Pre,"tick");
            if(candidates.Any(other=>other!=row && other.Pre!=null && other.Thread==Thread && other.Agent=="主代理"
                && Ledger.Number(other.Pre,"frequency")==Stopwatch.Frequency &&
                Ledger.Number(other.Pre,"tick")<=Confirmed && (other.Post==null?other.Running:Ledger.Number(other.Post,"tick")>began)))return false;
            var ms=(At-Ledger.Number(row.Pre,"tick").Value)*1000d/Stopwatch.Frequency;
            row.Timing=new ResponseTiming{Observed=true,FirstMs=ms};
            if(store!=null)store.Save(row);
            return true;
        }
    }

    internal sealed partial class Monitor
    {
        private TimingStore timings;
        private DesktopPerformance observer;
        private readonly List<VisualSignal> pendingSignals=new List<VisualSignal>();
        private string observedThread;
        private int observedVersion=-1;
        private IntPtr observedWindow;
        private DateTime nextPerformance;
        private void ObservePerformance(IntPtr window,string id)
        {
            if(observer==null)return;
            if(!observeFirst || id==null || window==IntPtr.Zero){window=IntPtr.Zero;id=null;}
            if(id!=observedThread || window!=observedWindow)
            {
                observedThread=id;observedWindow=window;
                pendingSignals.Clear();
                observer.Follow(window,id);
            }
            if(id==null)return;
            var book=Book(id);
            observer.Activity(book!=null && book.Rows.Take(20).Any(x=>x.Running));
            var incoming=observer.Drain();
            if(incoming.Length==0 && revision==observedVersion)return;
            observedVersion=revision;
            pendingSignals.AddRange(incoming);
            if(pendingSignals.Count==0)return;
            var now=Stopwatch.GetTimestamp();
            var active=attempts.TakeWhile(r=>r.Time>=DateTimeOffset.UtcNow.AddMinutes(-11))
                .Where(r=>r.Thread==id && r.Pre!=null && (r.Post==null || Ledger.Number(r.Post,"tick")>=now-610*Stopwatch.Frequency)).ToList();
            foreach(var signal in pendingSignals.ToArray())
            {
                if(now-signal.Confirmed>600*Stopwatch.Frequency || signal.Thread!=id){pendingSignals.Remove(signal);continue;}
                if(!signal.Apply(active,timings))
                {
                    if(now-signal.Confirmed>12*Stopwatch.Frequency && !active.Any(r=>r.Post==null && VisualSignal.Match(r,signal)))
                        pendingSignals.Remove(signal);
                    continue;
                }
                var row=active.First(x=>VisualSignal.Match(x,signal));
                if(book!=null)foreach(var item in book.Rows.Where(x=>x.Pre==row.Pre && !x.Uncertain))item.Timing=row.Timing;
                if(row.Post!=null)pendingSignals.Remove(signal);
                if(panel!=null && panel.IsVisible && !Searching() && (tabs.SelectedIndex==3 || tabs.SelectedIndex==7))Refresh();
            }
        }
        private UsageAttempt PrimaryRow(HistoryThread book)
        {
            if(book==null || book.Child)return null;
            return book.Rows.FirstOrDefault(x=>!x.Uncertain && x.Agent=="主代理");
        }
        private static string RateText(double? rate)
        {
            return rate.HasValue?rate.Value.ToString(rate>=100?"0":"0.#",Format):"—";
        }
        private static string FirstText(double? ms)
        {
            if(!ms.HasValue)return "—";
            return ms<1000?Math.Max(1,Math.Round(ms.Value)).ToString(Format)+"ms":(ms.Value/1000).ToString("0.##",Format)+"s";
        }
        private static string[] PerformanceText(UsageAttempt row,bool small)
        {
            var avg=ResponseTiming.Throughput(row);
            var first=ResponseTiming.First(row);
            string speed=(avg.HasValue?"均":"")+RateText(avg)+(small?" t/s":" tok/s");
            string latency=(small?"首":"首字")+(first.HasValue && row.Timing.Observed?"≈":" ")+FirstText(first);
            if(row!=null && row.Running && !first.HasValue)
            {
                var elapsed=Math.Max(0,(DateTimeOffset.UtcNow-row.Time).TotalSeconds);
                latency="等待 "+elapsed.ToString("0.0",Format)+"s";
            }
            if(row!=null && row.Post!=null && !ResponseTiming.Complete(row))speed=row.Status;
            return new[]{speed,latency};
        }
        private static string TimingHint(UsageAttempt r)
        {
            if(r==null)return "当前对话暂无主请求";
            string note=ResponseTiming.First(r).HasValue?ResponseTiming.Source(r)+" · 从请求开始到可见首字":ResponseTiming.Missing(r);
            return Local(r).ToString("MM-dd HH:mm:ss",Format)+"   "+r.Model+"\n平均输出 = 输出 Token ÷ 请求总秒数，含等待和可能的推理用量\n"+note;
        }
    }
}
