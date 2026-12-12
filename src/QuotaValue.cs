using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    // This extrapolates local API list-price costs. The account snapshot contains no dollar allowance.
    internal sealed class QuotaValue
    {
        internal decimal? Capacity, Remaining;
        internal decimal Cost, Points;
        internal int Count, Missing;
        internal string Reason;
        internal bool Recent;
        internal DateTimeOffset Start;

        internal static QuotaValue Measure(IEnumerable<UsageAttempt> rows,DateTimeOffset start,DateTimeOffset end,
            decimal points,decimal left,bool recent)
        {
            var value=new QuotaValue{Start=start,Points=points,Recent=recent};
            foreach(var row in rows)
            {
                if(row.Post==null || row.Time>end || (recent?row.Time<=start:row.Time<start))continue;
                if(row.Uncertain || !row.Price.HasValue){value.Missing++;continue;}
                value.Count++;
                value.Cost+=row.Price.Value;
            }
            if(points<1)value.Reason="额度消耗不足 1 个百分点";
            else if(value.Missing>0)value.Reason=value.Missing+" 次未计价或待核对";
            else if(value.Cost<=0)value.Reason="同期没有可用的本机费用";
            else
            {
                value.Capacity=value.Cost*100m/points;
                value.Remaining=value.Cost*left/points;
            }
            return value;
        }
    }

    internal sealed partial class Monitor
    {
        private bool historyReady;
        private QuotaValue EstimateWindow(QuotaWindow w,DateTimeOffset now)
        {
            var sample=quotaSample;
            if(sample==null || fromDisk || quotaFailed || sample.Stale(now) || w.Expired(now))
                return new QuotaValue{Reason="请刷新额度"};
            if(w.Reset<=0 || (w.Minutes!=300 && w.Minutes!=10080))return new QuotaValue{Reason="重置周期未知"};
            if(prices.Current)return new QuotaValue{Reason="切回历史价后可估算"};
            if(string.IsNullOrEmpty(sample.Owner))return new QuotaValue{Reason="无法确认账户"};
            if(!demo && !historyReady)return new QuotaValue{Reason="等待历史同步成功"};
            if(sample.Windows.Select(x=>(x.Id??"").Split('/')[0]).Distinct().Skip(1).Any() &&
                !(w.Id??"").StartsWith("codex/",StringComparison.OrdinalIgnoreCase))
                return new QuotaValue{Reason="无法区分该额度池的请求"};
            var start=DateTimeOffset.FromUnixTimeSeconds(w.Reset).AddMinutes(-w.Minutes);
            if(start>sample.At)return new QuotaValue{Reason="周期起点尚未确定"};
            if(w.Used<1)return new QuotaValue{Reason="额度消耗不足 1 个百分点"};
            var usage=all.Where(r=>!imported.ContainsKey(r.Thread));
            var left=100m-(decimal)w.Used;
            var blocked=quotaTrend.ChangedSince(w,start);
            var gaps=books.Values.Where(b=>!imported.ContainsKey(b.Id) && (b.Error!=null ||
                (b.Total>0 && !b.Rows.Any(r=>r.Post!=null)))).Select(b=>b.Updated).ToList();
            var cycle=blocked?new QuotaValue{Reason="账户或周期变化，等待新样本"}:
                gaps.Any(t=>t>=start.ToUnixTimeSeconds() && t<=sample.At.ToUnixTimeSeconds())?
                new QuotaValue{Reason="同期历史同步不完整"}:
                QuotaValue.Measure(usage,start,sample.At,100m-left,left,false);
            if(cycle.Capacity.HasValue)return cycle;
            // Use a clean measured interval if older records lack rates or ownership changed.
            var baseline=quotaTrend.Baseline(w,now);
            if(baseline==null || baseline.At<start || gaps.Any(t=>t>=baseline.At.ToUnixTimeSeconds() && t<=sample.At.ToUnixTimeSeconds()))return cycle;
            var first=baseline.Windows.First(x=>x.Key==w.Key);
            decimal delta=(decimal)w.Used-(decimal)first.Used;
            if(delta<1)return cycle;
            var recent=QuotaValue.Measure(usage,baseline.At,sample.At,delta,left,true);
            return recent.Capacity.HasValue?recent:cycle;
        }
        private string Approx(decimal amount)
        {
            var value=ConvertMoney(amount);
            return (cny?"¥":"US$")+(value>0 && value<.01m?"<0.01":value.ToString("N2",Format));
        }
        private void AddWindowValue(StackPanel body,QuotaWindow w,DateTimeOffset now)
        {
            if(w.Minutes!=300 && w.Minutes!=10080)return;
            var value=EstimateWindow(w,now);
            if(!value.Capacity.HasValue)
            {
                body.Children.Add(Note("API 等值暂不可估算   ·   "+value.Reason,Muted));
                return;
            }
            var line=Strong("API 等值上限约 "+Approx(value.Capacity.Value),14,Ink);
            body.Children.Add(Pair(line,Value("剩余约 "+Approx(value.Remaining.Value),15,Mint),10));
            body.Children.Add(Note((value.Recent?"近期样本":"本周期粗估")+"   ·   "+
                value.Start.ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format)+" 起   ·   本机 "+value.Count+" 次 "+
                Money(value.Cost)+"   /   消耗 "+value.Points.ToString("0.##",Format)+" 个百分点"+
                (value.Points<5?"   ·   样本偏少，波动较大":""),Muted));
        }
    }
}
