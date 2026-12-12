using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private int sampleLimit=20;
        private static double? MedianRate(IEnumerable<UsageAttempt> rows)
        {
            return Flow.Percentile(rows.Select(ResponseTiming.Throughput).Where(v=>v.HasValue).Select(v=>v.Value),.5);
        }
        private static List<double> Delays(IEnumerable<UsageAttempt> rows,bool observed)
        {
            return rows.Where(r=>ResponseTiming.First(r).HasValue && r.Timing.Observed==observed)
                .Select(r=>ResponseTiming.First(r).Value).ToList();
        }
        private void ResponseSummary(StackPanel view,HistoryThread book)
        {
            var rows=book.Rows.Where(r=>r.Post!=null && !r.Uncertain && r.Agent=="主代理")
                .OrderByDescending(r=>r.Time).Take(sampleLimit).ToList();
            var good=rows.Where(ResponseTiming.Complete).Where(r=>!IsAlert(r,4)).ToList();
            var observed=Delays(good,true);
            var events=Delays(good,false);
            var primary=observed.Count>=events.Count?observed:events;
            var panel=new StackPanel();
            panel.Children.Add(Pair(Strong("响应性能   /   主请求",14,Ink),Segments(new[]{"最近 20 次","最近 100 次"},sampleLimit==20?0:1,
                i=>{sampleLimit=i==0?20:100;Refresh();})));
            var metrics=new UniformGrid{Columns=4,Margin=new Thickness(0,9,0,2)};
            metrics.Children.Add(Metric("均速中位数 · tok/s",RateText(MedianRate(good)),Mint,21));
            metrics.Children.Add(Metric("首字 P50",FirstText(Flow.Percentile(primary,.5)),Accent,21));
            metrics.Children.Add(Metric("首字 P95",primary.Count<20?"样本不足":FirstText(Flow.Percentile(primary,.95)),Violet,20));
            metrics.Children.Add(Metric("首字有效 / 请求",primary.Count+" / "+rows.Count,Ink,20));
            panel.Children.Add(metrics);
            panel.Children.Add(Note("均速有效 "+good.Count(r=>ResponseTiming.Throughput(r).HasValue)+" 次，含等待及可能的推理输出。"+
                (primary.Count==0?"暂无首字样本。":primary==observed?"首字为界面观测值，含渲染延迟。":"首字来自流事件。")+
                "失败 "+rows.Count(r=>IsAlert(r,3))+"  ·  取消 "+rows.Count(r=>r.Status=="取消")+"  ·  重试 "+rows.Count(r=>IsAlert(r,4))+"，均不参与分位统计。",Muted));
            if(observed.Count>0 && events.Count>0)
            {
                var other=primary==events?observed:events;
                panel.Children.Add(Note((other==events?"流事件":"界面观测")+"另有 "+other.Count+" 次，P50 "+FirstText(Flow.Percentile(other,.5))+
                    "  ·  P95 "+(other.Count<20?"样本不足":FirstText(Flow.Percentile(other,.95))),Muted));
            }
            view.Children.Add(Block(panel));
            var compare=Section("模型对比   /   同一批成功且未重试的请求");
            foreach(var group in good.GroupBy(r=>r.Model).OrderByDescending(g=>g.Count()).Take(12))
            {
                var first=Delays(group,primary==observed);
                var measured=group.Where(r=>r.Price.HasValue).ToList();
                compare.Children.Add(Pair(Truncated(group.Key+"  ·  "+group.Count()+" 次",13,Ink),
                    Text("中位 "+RateText(MedianRate(group))+" tok/s     首字 P50 "+FirstText(Flow.Percentile(first,.5))+
                    "     均价 "+Cost(measured.Count==0?(decimal?)null:measured.Average(r=>r.Price)),12,Mint),5));
            }
            if(good.Count==0)compare.Children.Add(Note("暂无可对比的主请求。",Muted));
            else compare.Children.Add(Note("按各项可用样本计算。首字与上方同源，均价只含已计价请求。",Muted));
            view.Children.Add(Block(compare));
            var slow=Section("慢请求与异常   /   按总耗时排序");
            var issues=rows.Where(r=>r.Duration.HasValue || !ResponseTiming.Complete(r) || IsAlert(r,4))
                .OrderByDescending(r=>r.Duration).Take(5).ToList();
            foreach(var item in issues)
            {
                string state=(IsAlert(item,4)?"重试 · ":"")+item.Status;
                slow.Children.Add(Pair(Truncated(Local(item).ToString("HH:mm:ss",Format)+"   "+item.Model+"   "+state+"    "+
                    Seconds(item.Duration)+"    "+string.Join("   ",PerformanceText(item,false)),13,Ink),
                    Link("查看明细",()=>OpenPerformanceRow(item)),5));
            }
            if(issues.Count==0)slow.Children.Add(Note("无配对计时、失败、取消或重试记录。",Muted));
            view.Children.Add(Block(slow));
        }
    }
}
