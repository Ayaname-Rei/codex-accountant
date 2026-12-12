using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;

namespace CodexUsageMonitor
{
    // Kept separately from billable requests. A compaction is never billed as a request.
    internal sealed class WindowSample
    {
        public long Stamp;
        public long? Used,Limit;
        public bool Compact;
        internal double? Percent {get{return Limit>0 && Used>=0?100d*Used/Limit:null;}}
        internal int Level {get{return Percent>=95?95:Percent>=90?90:Percent>=80?80:0;}}
        internal static WindowSample Latest(HistoryThread book)
        {
            if(book==null || book.Samples.Count==0)return null;
            var last=book.Samples.Last();
            if(last.Compact)return null;
            var request=book.Rows.FirstOrDefault(r=>r.Post!=null && r.Total.HasValue);
            if(request!=null && request.Time.ToUnixTimeMilliseconds()>last.Stamp+15000)return null;
            return last;
        }
        internal static int? Turns(List<WindowSample> samples)
        {
            var last=samples.LastOrDefault();
            if(last==null || !last.Percent.HasValue)return null;
            var series=samples.AsEnumerable().Reverse().TakeWhile(x=>!x.Compact && x.Limit==last.Limit && x.Used.HasValue).Take(6).ToList();
            if(series.Count<4)return null;
            var changes=series.Zip(series.Skip(1),(a,b)=>a.Used.Value-b.Used.Value).ToList();
            if(changes.Any(x=>x<=0))return null;
            return (int)Math.Min(99999,Math.Max(0,(last.Limit.Value-last.Used.Value)/changes.Average()));
        }
    }

    internal sealed class Flow
    {
        internal int Count, Priced;
        internal double? Tokens;
        internal decimal? Fee, Hour;
        internal static Flow Read(IEnumerable<UsageAttempt> rows,DateTimeOffset now,int minutes)
        {
            var cutoff=now.AddMinutes(-minutes);
            var window=rows.Where(x=>x.Post!=null && !x.Uncertain && x.Time<=now && x.Time>cutoff).ToList();
            var flow=new Flow{Count=window.Count,Priced=window.Count(x=>x.Price.HasValue)};
            if(window.Any(x=>x.Total.HasValue))flow.Tokens=window.Sum(x=>(double)(x.Total??0))/minutes;
            if(flow.Priced>0)flow.Fee=window.Sum(x=>x.Price)/minutes;
            if(flow.Priced>=3 && flow.Priced==flow.Count && (window.Max(x=>x.Time)-window.Min(x=>x.Time)).TotalMinutes>=2)
                flow.Hour=flow.Fee*60;
            return flow;
        }
        internal static double? Percentile(IEnumerable<double> values,double p)
        {
            var a=values.OrderBy(x=>x).ToArray();
            if(a.Length==0)return null;
            return a[Math.Max(0,(int)Math.Ceiling(a.Length*p)-1)];
        }
    }

    internal sealed partial class Monitor
    {
        private decimal highFee=1m;
        private int lowCache=20,minInput=1000;
        private static string Percent(double? n){return n.HasValue?n.Value.ToString("0.#",Format)+"%":"—";}
        private static string Speed(Flow flow){return flow.Tokens.HasValue?flow.Tokens.Value.ToString("N0",Format)+"/min":"—";}
        private static double? Cache(IEnumerable<UsageAttempt> rows)
        {
            var valid=rows.Where(r=>!r.Uncertain && r.Input>0 && r.ValidSplit).ToList();
            double total=valid.Sum(r=>(double)r.Input.Value);
            return total>0?(double?)(100*valid.Sum(r=>(double)r.Cached.Value)/total):null;
        }
        private List<string> Diagnose(HistoryThread book,DateTimeOffset now)
        {
            var notes=new List<string>();
            var completed=book.Rows.Where(x=>x.Post!=null && !x.Uncertain).ToList();
            var rows=completed.Where(x=>x.Input.HasValue).Take(10).ToList();
            if(rows.Count==10)
            {
                var a=rows.Skip(5).ToList();var b=rows.Take(5).ToList();
                double before=a.Average(x=>(double)x.Input.Value),after=b.Average(x=>(double)x.Input.Value);
                if(before>0 && after>=Math.Max(minInput,before*1.5))
                    notes.Add("最近 5 次的平均输入比前 5 次增长 "+Percent((after/before-1)*100)+"。若任务已换阶段，可考虑压缩上下文。");
                var old=Cache(a);var fresh=Cache(b);
                if(old-fresh>=20 && after>=minInput)
                    notes.Add("缓存命中率从 "+Percent(old)+" 降到 "+Percent(fresh)+"。检查模型切换或公共输入变化。");
                if(a.All(r=>r.Price.HasValue) && b.All(r=>r.Price.HasValue) && a.Sum(r=>r.Price)>0 && b.Sum(r=>r.Price)>=2*a.Sum(r=>r.Price))
                    notes.Add("最近 5 次的平均费用已翻倍，建议展开高费用请求检查输入和模型档位。");
            }
            int low=completed.Count(x=>IsAlert(x,2));
            if(low>0)notes.Add(low+" 次低缓存请求。复用相同前缀可能有帮助。");
            int fail=completed.Count(x=>IsAlert(x,3)),retry=completed.Count(x=>IsAlert(x,4));
            if(fail+retry>0)notes.Add(fail+" 次失败，"+retry+" 次重试。可按轮次检查重试是否集中。");
            if(book.Doubtful>0)notes.Add(book.Doubtful+" 条疑似重复记录已排除，请在对账页核查来源。");
            decimal paid=completed.Sum(r=>r.Price??0),child=book.Children.Sum(r=>r.Price??0);
            if(child>paid)notes.Add("子代理占任务已估费用的 "+Percent((double)(100*child/(paid+child)))+"。可在任务树核查分工。");
            var models=completed.Where(x=>x.Price.HasValue).GroupBy(x=>x.Model).OrderByDescending(g=>g.Sum(x=>x.Price)).ToList();
            if(models.Count>1 && paid>0 && models[0].Sum(r=>r.Price)>=paid*0.75m)
                notes.Add(models[0].Key+" 占本对话已估费用的 "+Percent((double)(100*models[0].Sum(r=>r.Price.Value)/paid))+"，可检查模型档位。");
            var recent=Flow.Read(completed,now,5);var reference=Flow.Read(completed,now.AddMinutes(-5),30);
            if(recent.Count>=3 && reference.Count>=5 && reference.Tokens>0 && recent.Tokens>=3*reference.Tokens)
                notes.Add("近 5 分钟消耗速度达到此前 30 分钟的 3 倍以上。请核查密集调用。");
            return notes;
        }

        private static readonly string[] BudgetNames={"单次请求","当前对话","今日","本周","本月","单个项目 / 月","子代理合计 / 任务"};
        private decimal[] budgets=new decimal[7];
        private bool notifyBudget,notifyContext;
        private readonly Dictionary<string,int> sent=new Dictionary<string,int>();
        private static int Level(decimal? amount,decimal budget)
        {
            if(!amount.HasValue || budget<=0)return 0;
            return amount>=budget?100:amount>=budget*.8m?80:amount>=budget*.5m?50:0;
        }
        private decimal? weekFee,monthFee;
        private Dictionary<string,decimal?> projectFees;
        private void ComputeBudgets()
        {
            var today=totalsDate;
            var start=StartOfWeek(today);
            var month=Bucket(today,3);
            var monthly=new List<UsageAttempt>();
            weekFee=null;
            foreach(var row in all)
            {
                var date=Local(row).Date;
                if(date>today)continue;
                if(date>=start && row.Price.HasValue)weekFee=(weekFee??0)+row.Price;
                if(date>=month)monthly.Add(row);
            }
            monthFee=Estimate(monthly);
            projectFees=monthly.GroupBy(x=>ProjectOf(x)??"").ToDictionary(g=>g.Key,g=>Estimate(g));
        }
        private decimal?[] Amounts(HistoryThread b)
        {
            decimal? project=null;
            if(b!=null && projectFees!=null)projectFees.TryGetValue(b.Project??"",out project);
            var last=b==null?null:b.Rows.FirstOrDefault(r=>r.Post!=null && !r.Uncertain);
            return new decimal?[]{last==null?null:last.Price,b==null?null:b.Fee,todayFee,weekFee,monthFee,project,b==null?null:Estimate(b.Children)};
        }
        private bool Crossed(string key,int level)
        {
            int prior;
            sent.TryGetValue(key,out prior);
            if(level<=prior)return false;
            sent[key]=level;
            return true;
        }
        private DateTime nextWarning;
        private void Warn(DateTime now)
        {
            if(demo || tray==null || (!notifyBudget && !notifyContext) || now<nextWarning)return;
            nextWarning=now.AddSeconds(5);
            var b=Book(conversation.Focus.ThreadId);
            var alerts=new List<string>();
            if(notifyContext && b!=null)
            {
                var context=WindowSample.Latest(b);
                if(context!=null && context.Level>0 && Crossed("c"+b.Id+"|"+b.Samples.Where(x=>x.Compact).Select(x=>x.Stamp).LastOrDefault(),context.Level))
                    alerts.Add("上下文约 "+Percent(context.Percent));
            }
            if(notifyBudget && !prices.Current)
            {
                var amounts=Amounts(b);
                var last=b==null?null:b.Rows.FirstOrDefault(r=>r.Post!=null && !r.Uncertain);
                string id=b==null?"":b.Id,month=Today.ToString("yyyyMM",Format);
                var keys=new[]{last==null?"":id+RequestKey(last),id,Today.Ticks.ToString(),StartOfWeek(Today).Ticks.ToString(),month,month+(b==null?"":b.Project),id};
                for(int i=0;i<budgets.Length;i++)
                {
                    int level=Level(amounts[i],budgets[i]);
                    if(level>0 && Crossed(i+"|"+keys[i]+"|"+budgets[i].ToString(Format),level))
                        alerts.Add(BudgetNames[i]+"估值达到预算 "+level+"%");
                }
            }
            if(alerts.Count==0)return;
            alertUntil=now.AddSeconds(15);
            tray.Visible=true;
            tray.ShowBalloonTip(9000,"Codex 用量提醒",string.Join("  ·  ",alerts),System.Windows.Forms.ToolTipIcon.Warning);
        }
    }
}
