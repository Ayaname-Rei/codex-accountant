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
        internal int Count, Missing, Samples;
        internal string Reason;
        internal bool Recent, Previous, Gap, LocalOnly;
        internal bool Partial { get { return Missing>0 || Gap; } }
        internal DateTimeOffset Start;

        internal static QuotaValue Measure(IEnumerable<UsageAttempt> rows,DateTimeOffset start,DateTimeOffset end,
            decimal points,decimal left,bool recent,Prices historical)
        {
            var value=new QuotaValue{Start=start,Points=points,Recent=recent};
            foreach(var row in rows)
            {
                if(row.Post==null || row.Time>end || (recent?row.Time<=start:row.Time<start))continue;
                // Keep an active price preview out of the estimate and leave the bill untouched.
                var price=row.Uncertain ? null : historical==null ? row.Price :
                    historical.Cost(new UsageAttempt{Post=row.Post});
                if(!price.HasValue){value.Missing++;continue;}
                value.Count++;
                value.Cost+=price.Value;
            }
            if(points<=0)value.Reason="等待额度使用比例上升";
            else if(value.Cost<=0)value.Reason=value.Missing>0?"同期请求尚无可用价格，请检查账单核对":"同期尚无本机计费记录";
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
            bool localOnly=string.IsNullOrEmpty(sample.Owner);
            if(sample.Windows.Select(x=>(x.Id??"").Split('/')[0]).Distinct().Skip(1).Any() &&
                !(w.Id??"").StartsWith("codex/",StringComparison.OrdinalIgnoreCase))
                return new QuotaValue{Reason="无法区分该额度池的请求"};
            var start=DateTimeOffset.FromUnixTimeSeconds(w.Reset).AddMinutes(-w.Minutes);
            if(start>sample.At)return new QuotaValue{Reason="周期起点尚未确定"};
            // Each refresh recomputes a single cumulative ratio. Never sum overlapping snapshots.
            var period=localOnly?null:quotaTrend.Period(w);
            var end=sample.At;
            var points=(decimal)w.Used;
            var left=100m-points;
            bool recent=quotaTrend.ChangedSince(w,start);
            bool previous=false;
            if(recent)
            {
                if(period==null || period.LastAt!=sample.At || period.FirstAt<start || points<=period.FirstUsed)
                    return new QuotaValue{Reason="账户或周期变化，等待新的额度消耗"};
                start=period.FirstAt;
                points-=period.FirstUsed;
            }
            else if(points<=0)
            {
                if(period==null || period.Previous==null)
                    return new QuotaValue{Reason="已用 0%，首次消耗后自动估算"};
                previous=true;
                period=period.Previous;
                start=DateTimeOffset.FromUnixTimeSeconds(period.Reset).AddMinutes(-w.Minutes);
                end=period.LastAt;
                points=period.LastUsed;
            }
            var usage=imported.Count==0 ? all : all.Where(r=>r.Thread!=null && !imported.ContainsKey(r.Thread));
            var historical=prices.Current?prices.WithRules(prices.Rules):null;
            var result=QuotaValue.Measure(usage,start,end,points,left,recent,historical);
            result.LocalOnly=localOnly;
            result.Previous=previous;
            result.Samples=period==null?1:period.Samples;
            result.Gap=(!demo && !historyReady) || books.Values.Any(b=>b.Id!=null && !imported.ContainsKey(b.Id) &&
                b.Updated>=start.ToUnixTimeSeconds() && b.Updated<=end.ToUnixTimeSeconds() &&
                (b.Error!=null || (b.Total>0 && !b.Rows.Any(r=>r.Post!=null))));
            return result;
        }
        private string Approx(decimal amount)
        {
            var value=ConvertMoney(amount);
            return (cny?"¥":"US$")+(value>0 && value<.01m?"<0.01":value.ToString("N2",Format));
        }
        private void AddWindowValue(StackPanel body,QuotaWindow w,DateTimeOffset now,bool compact)
        {
            if(w.Minutes!=300 && w.Minutes!=10080)return;
            var value=EstimateWindow(w,now);
            var coverage="已计价 "+value.Count+"/"+(value.Count+value.Missing)+" 次";
            if(!value.Capacity.HasValue)
            {
                if(!compact)body.Children.Add(Note("API 等值   ·   "+value.Reason+
                    (value.Missing>0?"   ·   "+coverage:""),Muted));
                return;
            }
            var label=value.LocalOnly?"本机粗估 · 账户未核实":value.Previous?"上周期参考":value.Recent?"变更后样本":"本周期";
            var warning=value.Gap?"记录不全，可能偏低":value.Partial?"部分计价，可能偏低":value.Points<5?"消耗较少，波动较大":"";
            var remaining=Approx(value.Remaining.Value);
            var capacity=Approx(value.Capacity.Value);
            if(compact)
            {
                body.Children.Add(Text("API 剩余约 "+remaining+" / "+capacity+
                    (value.LocalOnly?"  ·  本机粗估":value.Previous?"  ·  上期参考":value.Partial?"  ·  可能偏低":""),12,Muted));
                return;
            }
            body.Children.Add(Pair(Strong("API 等值上限约 "+capacity,14,Ink),
                Value("剩余约 "+remaining,15,Mint),8));
            body.Children.Add(Note(label+"   ·   "+value.Start.ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format)+
                " 起   ·   "+coverage+"   ·   "+Money(value.Cost)+" / "+value.Points.ToString("0.####",Format)+
                " 个百分点"+(value.LocalOnly?"":"   ·   "+value.Samples+" 次采样")+(warning.Length==0?"":"   ·   "+warning),Muted));
        }
    }
}
