using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private string priceDate,priceThread,priceAlias,priceFactor;
        private string[] priceBoxes=new string[4];
        private bool fromAudit;
        private PricePreview preview;
        private CancellationTokenSource previewJob;
        private int detailPage;
        private string previewTitle;
        private bool undoPreview;
        private void RenderPreviewFixture()
        {
            var rules=new List<RateRule>{new RateRule{Model="demo-pro",From="2000-01-01",Input=2,Read=.2m,Write=2,Output=10}};
            var keys=books.ToDictionary(x=>x.Key,x=>ProjectId(x.Value));
            preview=PricePreview.Build(all,new HashSet<UsageAttempt>(GlobalRows()),prices.WithRules(rules),keys,Today,DisplayZone,CancellationToken.None);
            preview.Scope="近 7 天 · 全部项目";preview.RuleFile=priceBaseline;preview.Revision=revision;
            previewTitle="demo-pro    ·    每百万 Token    ·    普通输入 2   /   缓存读 0.2   /   写 2   /   输出 10 USD";
            if(preview.Global.Added!=10)throw new InvalidDataException("Expected ten missing prices");
            Configure(2);
        }
        private void ClearDraft()
        {
            if(previewJob!=null)previewJob.Cancel();
            previewJob=null;
            preview=null;detailPage=0;
            priceModel=priceDate=priceThread=priceAlias=priceFactor=null;
            priceBoxes=new string[4];
            fromAudit=false;
        }
        private static string DescribeRule(RateRule row)
        {
            if(row==null)return "无同日规则";
            if(row.BuiltIn)return "内置价格";
            return (string.IsNullOrEmpty(row.Alias)?string.Join(" / ",new[]{row.Input,row.Read,row.Write,row.Output}.Select(v=>v.ToString(Format))):row.Alias)+
                " ×"+row.Factor.ToString(Format);
        }
        private void PreviewImport(List<RateRule> rows)
        {
            ClearDraft();
            Configure(2);
            StartPreview(rows,"导入 "+rows.Count+" 条价格规则 · 替换全部自定义价格",false);
        }
        private async void StartPreview(List<RateRule> rows,string title,bool undo)
        {
            if(prices.Current){settingsNotice="请先切换至历史价再修改规则。";Refresh();return;}
            if(previewJob!=null)previewJob.Cancel();
            var job=previewJob=new CancellationTokenSource();
            var token=job.Token;
            var version=revision;
            var day=Today;
            var zone=DisplayZone;
            preview=null;detailPage=0;previewTitle=title;undoPreview=undo;
            settingsNotice=null;
            if(tabs!=null)((ScrollViewer)((TabItem)tabs.Items[6]).Content).ScrollToHome();
            Refresh();
            try
            {
                var trial=prices.WithRules(rows);
                var snapshot=all;
                var keys=books.ToDictionary(p=>p.Key,p=>ProjectId(p.Value));
                var thread=priceThread;
                var selected=thread==null?new HashSet<UsageAttempt>(GlobalRows()):new HashSet<UsageAttempt>(snapshot.Where(r=>r.Thread==thread));
                var scope=thread==null?globalProject+" · "+RangeLabel():"所选对话 · 不含子代理";
                var file=priceBaseline;
                var result=await Task.Run(()=>PricePreview.Build(snapshot,selected,trial,keys,day,zone,token),token);
                if(job!=previewJob || closing)return;
                result.Revision=version;result.RuleFile=file;result.Scope=scope;
                preview=result;
            }
            catch(OperationCanceledException){}
            catch(Exception){if(job==previewJob)settingsNotice="无法完成试算，请检查规则或历史明细。";}
            finally
            {
                job.Dispose();
                if(job==previewJob){previewJob=null;if(!closing)Refresh();}
            }
        }
        private bool Fresh(PricePreview p)
        {
            return p!=null && p.Revision==revision && Today==p.Day && !prices.Current && p.RuleFile==priceBaseline;
        }
        private void ConfirmPrice(PricePreview p,bool accepted)
        {
            if(!Fresh(p) || p!=preview){settingsNotice="账单已更新，请重新预览。";Refresh();return;}
            if(p.Global.Lost>0 && !accepted){settingsNotice="请确认失去价格的请求后再保存。";Refresh();return;}
            try
            {
                if(RuleFileStamp(PricePath)!=p.RuleFile)
                {settingsNotice="价格文件已被其他程序修改。请重启后重新核对，原文件未覆盖。";Refresh();return;}
                ApplyPrices(p.Rules,false,true,undoPreview);
            }
            catch(Exception){settingsNotice="价格更新未完成，请检查文件权限和备份。";Refresh();}
        }
        private void ChangeLine(StackPanel body,string name,ChangeTotal t)
        {
            body.Children.Add(Pair(Truncated(name,13,Ink),Value(Cost(t.Before)+"   →   "+Cost(t.After),15,Mint),8));
            body.Children.Add(Note("新增计价 "+t.Added+" 次（"+Money(t.NewFees)+"）   ·   改价 "+t.Changed+" 次（差额 "+Money(t.Difference)+
                "）   ·   失去价格 "+t.Lost+" 次   ·   未计价共 "+t.Unknown+" 次",t.Lost>0?Warm:Muted));
        }
        private void PreviewPanel(StackPanel v)
        {
            var p=preview;
            var panel=Section("改价预览   /   正式账单、导出和提醒保持原值");
            panel.Children.Add(Note(previewTitle,Accent));
            if(p==null)
            {
                panel.Children.Add(Pair(Note("正在按历史生效时间重算…",Muted),Link("取消预览",()=>{ClearDraft();Refresh();})));
                v.Children.Add(Block(panel));return;
            }
            var bar=Horizontal();
            bar.Children.Add(Link("返回编辑",()=>{preview=null;settingsNotice=null;Refresh();}));
            bar.Children.Add(Link("取消预览",()=>{ClearDraft();settingsNotice="已取消，未更改价格。";Refresh();}));
            var lost=new CheckBox{Content="确认 "+p.Global.Lost+" 次请求将失去价格",Foreground=Warm,Margin=new Thickness(0,6,0,6)};
            if(!Fresh(p))
            {
                panel.Children.Add(Note("数据或统计日期已变化，上次预览已失效。",Warm));
                bar.Children.Add(Link("重新预览",()=>StartPreview(p.Rules,previewTitle,undoPreview),true));
                panel.Children.Add(bar);v.Children.Add(Block(panel));return;
            }
            ChangeLine(panel,p.Scope,p.Filter);
            ChangeLine(panel,"全部历史 · 所有项目与来源",p.Global);
            panel.Children.Add(Note("涉及 "+p.Projects.Count+" 个项目   ·   "+string.Join("、",p.Sources.DefaultIfEmpty("没有金额变化")),Muted));
            if(p.Global.Lost>0)panel.Children.Add(lost);
            bar.Children.Add(Link(undoPreview?"确认撤销":"确认保存",()=>ConfirmPrice(p,lost.IsChecked==true),true));
            panel.Children.Add(bar);
            v.Children.Add(Block(panel));
            var affected=p.Projects.OrderBy(k=>projectNames[k]).ToList();
            if(affected.Count==0)return;
            var projects=Section("受影响项目   /   本月预算按已知金额计算");
            foreach(var key in affected)
            {
                ChangeTotal t;
                if(!p.Monthly.TryGetValue(key,out t)){projects.Children.Add(Note(projectNames[key]+" · 本月无记录",Muted));continue;}
                var limit=LimitFor(key);
                var info=limit==0?"未设置预算":Percent((double?)(t.Before*100/limit))+" → "+Percent((double?)(t.After*100/limit))+"   /   "+Money(limit);
                var level=Level(t.After,limit);
                if(level>Level(t.Before,limit))info+="   跨过 "+level+"%";
                projects.Children.Add(Pair(Truncated(projectNames[key]+"   "+Cost(t.Before)+" → "+Cost(t.After)+
                    (t.Unknown>0?"   ·   "+t.Unknown+" 次未计价":""),13,Ink),Text(info,12,level>=80?Warm:Mint),7));
            }
            v.Children.Add(Block(projects));
            var changes=Section("金额变动明细   /   "+p.Changes.Count+" 次");
            foreach(var item in p.Changes.Skip(detailPage*10).Take(10))
            {
                var row=item.Item1;
                changes.Children.Add(Pair(Truncated(Local(row).ToString("yyyy-MM-dd HH:mm:ss",Format)+"    "+ProjectOf(row)+"   /   "+TitleOf(row)+"   ·   "+row.Model+"   ·   "+row.Origin,12,Ink),
                    Text(Cost(row.Price)+" → "+Cost(item.Item2),12,Accent),5));
            }
            var pages=Horizontal();
            if(detailPage>0)pages.Children.Add(Link("上一页",()=>{detailPage--;Refresh();}));
            if((detailPage+1)*10<p.Changes.Count)pages.Children.Add(Link("下一页",()=>{detailPage++;Refresh();}));
            changes.Children.Add(Pair(Text((detailPage+1)+" / "+((p.Changes.Count+9)/10),12,Muted),pages,6));
            v.Children.Add(Block(changes));
        }
    }
}
