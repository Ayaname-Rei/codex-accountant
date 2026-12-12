using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private bool reviewGlobal,reviewDrill;
        private int reviewPage;
        private void OpenReview()
        {
            reviewGlobal=true;reviewPage=0;
            Inspect(3);
        }
        private void FillRate(IEnumerable<UsageAttempt> source,string thread)
        {
            ClearDraft();
            var rows=source.OrderBy(x=>x.Time).ToList();
            if(rows.Count!=0)
            {
                priceModel=rows[0].Model;
                priceDate=rows[0].Time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",Format);
            }
            priceThread=thread;
            fromAudit=true;
            Configure(2);
        }
        private static string ProblemGroup(UsageAttempt r)
        {
            if(r.Uncertain)return "疑似重复 · "+r.Origin;
            if(r.Reason=="缺少单价")return r.Model+"  /  "+r.Band+"  /  "+r.Issue;
            return r.Issue??"未知原因";
        }
        private void RangeAudit(StackPanel view)
        {
            var rows=GlobalRows();
            var stats=new CoverageStats(rows);
            var panel=new StackPanel();
            panel.Children.Add(Pair(Truncated(globalProject+"   ·   "+RangeLabel(),13,Ink),Link("返回全局总览",()=>{overview=0;tabs.SelectedIndex=0;})));
            var grid=new UniformGrid{Columns=4};
            grid.Children.Add(Metric(stats.Label,Cost(Estimate(rows)),Mint,21));
            grid.Children.Add(Metric("请求计价率",stats.Ratio,Accent,21));
            grid.Children.Add(Metric("已计价 / 已结束",stats.Priced+" / "+stats.Count,Ink,20));
            grid.Children.Add(Metric("疑似重复 · 已排除",Num(stats.Excluded),Warm,21));
            panel.Children.Add(grid);
            panel.Children.Add(Note("按结束时间统计，主对话和子代理各计一次。缺价或用量不全的请求不计入金额。",Muted));
            view.Children.Add(Block(panel));
            var groups=rows.Where(r=>!r.Price.HasValue).GroupBy(ProblemGroup)
                .OrderByDescending(g=>g.Sum(r=>r.Total??0)).ThenBy(g=>g.Key).ToList();
            var pageCount=Math.Max(1,(groups.Count+4)/5);
            reviewPage=Math.Min(reviewPage,pageCount-1);
            var issues=Section("缺少价格 "+stats.MissingRate+" 次     /     用量问题 "+stats.MissingUsage+" 次     /     疑似重复 "+stats.Excluded+" 条");
            if(groups.Count==0)issues.Children.Add(Note(rows.Count==0?"范围内暂无已结束请求。":"范围内的请求均已计价。",Mint));
            foreach(var g in groups.Skip(5*reviewPage).Take(5))
            {
                var first=g.First();
                var actions=Horizontal();
                actions.Children.Add(Link("明细",()=>Drill(g.Key,r=>!r.Price.HasValue && ProblemGroup(r)==g.Key,0,true)));
                if(first.Reason=="缺少单价")actions.Children.Add(Link("补价",()=>FillRate(g,null),true));
                if(first.Reason=="缺少用量")
                {
                    var ids=g.Select(x=>x.Thread).Distinct().Where(x=>catalog.ContainsKey(x)).ToArray();
                    if(ids.Length>0 && !demo)actions.Children.Add(Link("重解析 "+ids.Length+" 条对话",()=>Synchronize(true,null,ids)));
                }
                var text=new StackPanel();
                text.Children.Add(Truncated(g.Key,13,Warm));
                text.Children.Add(Truncated(g.Count()+" 次   ·   "+g.Select(r=>r.Thread).Distinct().Count()+" 条对话   ·   已知 "+
                    Num(Sum(g,r=>r.Total))+" Token",12,Muted));
                issues.Children.Add(Pair(text,actions,10));
                if(first.Uncertain)
                {
                    var related=Book(first.Thread).Rows.Where(r=>!r.Uncertain && r.Post!=null && r.Input==first.Input &&
                        r.Output==first.Output && Math.Abs((r.Time-first.Time).TotalSeconds)<15).ToList();
                    var sample=first;
                    var inspect=Link("比对相关请求",()=>Drill("疑似重复 · 邻近请求",r=>r.Thread==sample.Thread &&
                        Math.Abs((r.Time-sample.Time).TotalSeconds)<15,0,true));
                    issues.Children.Add(Pair(Truncated("首条候选 "+Local(first).ToString("HH:mm:ss",Format)+"   /   相同用量 "+
                        related.Count+" 条   "+string.Join("、",related.Select(r=>r.Origin).Distinct()),12,Muted),inspect,4));
                }
            }
            if(pageCount>1)
            {
                var actions=Horizontal();
                if(reviewPage>0)actions.Children.Add(Link("上一页",()=>{reviewPage--;Refresh();}));
                if(reviewPage+1<pageCount)actions.Children.Add(Link("下一页",()=>{reviewPage++;Refresh();}));
                issues.Children.Add(Pair(Text((reviewPage+1)+" / "+pageCount,12,Muted),actions,6));
            }
            view.Children.Add(Block(issues));
            var booksHere=books.Values.Where(b=>globalProject=="全部项目"||b.Project==globalProject).ToList();
            var syncPanel=Section("项目同步诊断   /   不按请求日期分摊");
            var noRows=booksHere.Where(b=>b.Total>0 && !b.Rows.Any(r=>r.Post!=null)).ToList();
            syncPanel.Children.Add(Note("只有索引总量的对话 "+noRows.Count+" 条   ·   "+syncLabel,Muted));
            foreach(var g in booksHere.Where(b=>b.Error!=null).GroupBy(b=>b.Error))
            {
                var actions=Horizontal();
                actions.Children.Add(Link("查看示例",()=>Browse(g.First().Id)));
                if(g.Key=="同步失败，将重试" || g.Key=="部分记录无法解析")
                    actions.Children.Add(Link("重新解析",()=>Synchronize(true,null,g.Select(b=>b.Id).ToArray())));
                syncPanel.Children.Add(Pair(Text(g.Key+"  ·  "+g.Count()+" 条",13,Warm),actions,6));
                if(g.Key=="缺少 Zstandard 解码器")syncPanel.Children.Add(Note("请配置 zstd.exe 后重新启动监控。",Muted));
            }
            view.Children.Add(Block(syncPanel));
        }
    }
}
