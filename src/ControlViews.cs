using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private int settingPage;
        private string priceModel,settingsNotice;
        private int customWidth,fontSize=13,opacity=100,extraLeft;
        private static bool Amount(string value,out decimal result)
        {
            return decimal.TryParse(value.Trim(),NumberStyles.AllowDecimalPoint,Format,out result) && result>=0 && result<=1000000 && decimal.Round(result,6)==result;
        }
        private static bool ReadMoney(string line,int n,out decimal[] values)
        {
            var parts=line.Split(',');
            values=new decimal[n];
            if(parts.Length!=n)return false;
            for(int i=0;i<n;i++)if(!Amount(parts[i],out values[i]))return false;
            return true;
        }
        private void ReadControls(string[] lines)
        {
            notifyBudget=lines.Contains("budgetAlert=on");
            notifyContext=lines.Contains("contextAlert=on");
            foreach(var line in lines)
            {
                decimal[] numbers;
                if(line.StartsWith("budgets=") && ReadMoney(line.Substring(8),7,out numbers))budgets=numbers;
                if(line.StartsWith("diagnosis=") && ReadMoney(line.Substring(10),3,out numbers) && numbers[0]>0 &&
                    numbers[1]>=1 && numbers[1]<=100 && numbers[2]>=1)
                {highFee=numbers[0];lowCache=(int)numbers[1];minInput=(int)numbers[2];}
                int hours;
                if(line.StartsWith("offset=") && int.TryParse(line.Substring(7),NumberStyles.AllowLeadingSign,Format,out hours) && hours>=-12 && hours<=14)
                    DisplayZone=TimeSpan.FromHours(hours);
                if(line.StartsWith("layout="))
                {
                    var p=ParseList(line.Substring(7),4,600);
                    if(p!=null && (p[0]==0 || p[0]>=220) && p[1]>=10 && p[1]<=16 && p[2]>=40 && p[2]<=100 && p[3]<=300)
                    {customWidth=p[0];fontSize=p[1];opacity=p[2];extraLeft=p[3];}
                }
            }
        }
        private void Configure(int i)
        {
            settingPage=i;settingsNotice=null;
            tabs.SelectedIndex=6;
            ((ScrollViewer)((TabItem)tabs.Items[6]).Content).ScrollToHome();
            Refresh();
        }
        private static FrameworkElement Field(string name,TextBox input)
        {
            var field=Section(name);
            input.HorizontalAlignment=HorizontalAlignment.Left;
            field.Children.Add(input);
            field.Margin=new Thickness(0,5,0,6);
            return field;
        }
        private void BudgetSettings(StackPanel v)
        {
            var options=new StackPanel();
            var items=new UniformGrid{Columns=4};
            var entries=budgets.Select(x=>Entry(x.ToString(Format),144)).ToArray();
            for(int i=0;i<entries.Length;i++)items.Children.Add(Field(BudgetNames[i],entries[i]));
            options.Children.Add(items);
            options.Children.Add(Note("预算单位为 USD，0 关闭。项目可单独覆盖默认值。按已计价部分在 50%、80%、100% 提醒。",Muted));
            var high=Entry(highFee.ToString(Format),120);var low=Entry(lowCache.ToString(Format),120);var min=Entry(minInput.ToString(Format),120);
            var thresholds=new UniformGrid{Columns=3};
            thresholds.Children.Add(Field("单次高费用 ≥ USD",high));
            thresholds.Children.Add(Field("缓存命中率低于 %",low));
            thresholds.Children.Add(Field("最低输入 Token",min));
            options.Children.Add(thresholds);
            var status=Note("异常筛选使用上述阈值。单次、对话和子代理提醒跟随前台对话。",Muted);
            options.Children.Add(Pair(status,Link("保存预算与规则",()=>{
                decimal[] limitsUsd;
                decimal cost;
                int percent,input;
                if(!ReadMoney(string.Join(",",entries.Select(e=>e.Text)),7,out limitsUsd) || !Amount(high.Text,out cost)||cost<=0 ||
                    !int.TryParse(low.Text,NumberStyles.None,Format,out percent)||percent<1||percent>100 ||
                    !int.TryParse(min.Text,NumberStyles.None,Format,out input)||input<1||input>1000000)
                {status.Text="请检查金额、整数百分比和最低输入量，金额最多 6 位小数。";status.Foreground=Warm;return;}
                highFee=cost;lowCache=percent;minInput=input;budgets=limitsUsd;settingsNotice="预算与规则已保存";SaveOptions();
            },true),8));
            v.Children.Add(Block(options));
            ProjectSettings(v);
            var reminders=new StackPanel();
            reminders.Children.Add(Toggle("费用预算桌面提醒",notifyBudget,b=>notifyBudget=b));
            reminders.Children.Add(Toggle("上下文桌面提醒  ·  80% / 90% / 95%",notifyContext,b=>notifyContext=b));
            reminders.Children.Add(Note("仅在本机提醒，不阻断任务。项目预算包含后台项目，重启后保留本月提醒记录。",Muted));
            v.Children.Add(Block(reminders));
        }
        private void ApplyPrices(List<RateRule> rows,bool current,bool persist,bool undo=false)
        {
            if(syncing){settingsNotice="历史同步中，稍后再试。";Refresh();return;}
            if(persist)CommitRules(rows,undo);
            ClearDraft();
            prices.Use(rows);
            prices.Current=current;
            if(sync!=null)sync.Reprice();
            foreach(var row in attempts.Concat(catalog.Values.SelectMany(b=>b.Rows)))
                row.Price=prices.Cost(row);
            foreach(var ext in imported.Values)
            {
                foreach(var row in ext.Rows)row.Price=prices.Cost(row);
                ext.Summarize();
            }
            Reconcile();
            settingsNotice=current?"正在按当前价格试算，返回历史价即可还原。":"已按生效时间更新估值。";
            if(persist)settingsNotice=(undo?"已撤销本次改价。":settingsNotice)+QuietBudgets();
            Refresh();
        }
        private void Pricing(StackPanel v)
        {
            if(preview!=null || previewJob!=null){PreviewPanel(v);return;}
            if(fromAudit)v.Children.Add(Pair(Note("已按最早缺价日期预填，保存前请核实价格与生效日。",Accent),
                Link("返回核对",()=>{ClearDraft();Inspect(3);})));
            var body=new StackPanel();
            body.Children.Add(Pair(Truncated(prices.Label,13,Mint),
                Segments(new[]{"历史价","当前价试算"},prices.Current?1:0,i=>ApplyPrices(prices.Rules,i==1,false))));
            body.Children.Add(Note("首次启用前的记录使用首份参考快照。试算影响展示及导出，不覆盖台账。自定义规则按 UTC+08 自指定日零点起生效。",Muted));
            var model=Entry(priceModel??"",182);model.MaxLength=120;
            var date=Entry(priceDate??DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",Format),120);
            var alias=Entry(priceAlias??"",178);alias.MaxLength=120;
            var factor=Entry(priceFactor??"1",88);
            var row=new UniformGrid{Columns=4};
            row.Children.Add(Field("模型 ID",model));row.Children.Add(Field("生效日期",date));row.Children.Add(Field("映射内置模型（可选）",alias));row.Children.Add(Field("价格倍率",factor));body.Children.Add(row);
            var fields=new UniformGrid{Columns=4};
            var boxes=new List<TextBox>();
            foreach(var title in new[]{"普通输入","缓存读取","缓存写入","输出"})
            {
                var box=Entry(priceBoxes[boxes.Count]??"",130);
                boxes.Add(box);fields.Children.Add(Field(title,box));
            }
            body.Children.Add(fields);
            body.Children.Add(Note("单价为 USD / 百万 Token。填齐四项后统一应用于所有档位。填写映射时按内置档位和倍率计价，忽略四项单价。",Muted));
            var reference=Note("选择模型后可在此核对内置价格。",Accent);
            Action describe=()=>reference.Text=prices.ShowRates(string.IsNullOrWhiteSpace(alias.Text)?model.Text.Trim():alias.Text.Trim());
            model.TextChanged+=(s,e)=>describe();alias.TextChanged+=(s,e)=>describe();
            if(model.Text.Length>0)describe();
            body.Children.Add(reference);
            foreach(var entry in boxes.Concat(new[]{model,date,alias,factor}))
                entry.TextChanged+=(s,e)=>{
                    priceModel=model.Text;priceDate=date.Text;priceAlias=alias.Text;priceFactor=factor.Text;
                    priceBoxes=boxes.Select(x=>x.Text).ToArray();
                };
            var status=Note("仅在预览确认后写入，自动备份旧规则。",Muted);
            Action<bool> save=reset=>{
                decimal mult;decimal[] rates=new decimal[4];
                string name=model.Text.Trim(),target=alias.Text.Trim();
                if(!Amount(factor.Text,out mult) || mult<=0 || mult>1000 || (!reset && (target.Length>0?!prices.Names.Contains(target):
                    !ReadMoney(string.Join(",",boxes.Select(t=>t.Text)),4,out rates))))
                {status.Text="请填写有效倍率、单价或内置映射。";status.Foreground=Warm;return;}
                var rule=new RateRule{Model=name,From=date.Text.Trim(),Factor=mult,Alias=target,Input=rates[0],Read=rates[1],Write=rates[2],Output=rates[3],BuiltIn=reset};
                if(!rule.Valid()){status.Text="检查模型 ID 与 yyyy-MM-dd 日期。";status.Foreground=Warm;return;}
                var next=prices.Rules.Where(x=>x.Model!=name||x.From!=rule.From).Concat(new[]{rule}).ToList();
                if(next.Count>2000){status.Text="已达到 2000 条规则上限。";return;}
                var prior=prices.Rules.FirstOrDefault(x=>x.Model==name && x.From==rule.From);
                var until=next.Where(x=>x.Model==name && string.CompareOrdinal(x.From,rule.From)>0)
                    .OrderBy(x=>x.From,StringComparer.Ordinal).FirstOrDefault();
                StartPreview(next,name+"   ·   "+rule.From+" 起"+(until==null?"":" 至 "+until.From+" 前")+
                    "（UTC+08）   ·   "+DescribeRule(prior)+"  →  "+DescribeRule(rule)+
                    (!reset && target.Length==0?"   ·   统一价覆盖所有档位":""),false);
            };
            var bar=Horizontal();
            bar.Children.Add(MenuChoice("选择模型",prices.Names.Union(all.Select(x=>x.Model)),x=>model.Text=x));
            bar.Children.Add(MenuChoice("选择映射",prices.Names,x=>alias.Text=x));
            bar.Children.Add(Link("预览内置价",()=>save(true)));
            bar.Children.Add(Link("预览影响",()=>save(false),true));
            body.Children.Add(Pair(status,bar,6));
            v.Children.Add(Block(body));
            if(undoRules!=null)v.Children.Add(Pair(Note("上一次保存前的规则已备份，可预览撤销。",Muted),
                Link("撤销本次改价",()=>StartPreview(undoRules,"将恢复上次保存前的 "+undoRules.Count+" 条规则",true)),8));
            var rules=Section("已保存的规则   /   "+prices.Rules.Count+" 条");
            foreach(var r in prices.Rules.AsEnumerable().Reverse().Take(20))
            {
                var caption=r.BuiltIn?"内置":string.IsNullOrEmpty(r.Alias)?string.Join(" / ",new[]{r.Input,r.Read,r.Write,r.Output}.Select(x=>x.ToString(Format))):r.Alias;
                rules.Children.Add(Pair(Truncated(r.From+"    "+r.Model+"    "+caption+"  ×"+r.Factor.ToString(Format),13,Ink),Link("载入",()=>{
                    model.Text=r.Model;date.Text=r.From;alias.Text=r.Alias??"";factor.Text=r.Factor.ToString(Format);
                    var values=new[]{r.Input,r.Read,r.Write,r.Output};
                    for(int j=0;j<4;j++)boxes[j].Text=r.BuiltIn?"":values[j].ToString(Format);
                }),5));
            }
            rules.Children.Add(Note("显示最近编辑的 20 条。可从备份页导入和导出完整规则。",Muted));
            v.Children.Add(Block(rules));
        }
        private void LayoutSettings(StackPanel v)
        {
            var card=Section("胶囊外观");
            var grid=new UniformGrid{Columns=4};
            string[] titles={"前四位宽度 · 0 自动","字号 · 10–16","不透明度 · 40–100","左移 · 0–300"};
            var inputs=new[]{customWidth,fontSize,opacity,extraLeft}.Select(x=>Entry(x.ToString(Format),90)).ToList();
            for(int i=0;i<4;i++)grid.Children.Add(Field(titles[i],inputs[i]));
            card.Children.Add(grid);
            var hint=Note("前四位宽度可选 220–600。第五位单独加宽，高度固定 30。窄窗自动紧凑或回到托盘。",Muted);
            card.Children.Add(Pair(hint,Link("应用外观",()=>{
                var p=ParseList(string.Join(",",inputs.Select(x=>x.Text)),4,600);
                if(p==null || (p[0]!=0 && p[0]<220)||p[1]<10||p[1]>16||p[2]<40||p[2]>100||p[3]>300)
                {hint.Text="外观数值超出范围。";hint.Foreground=Warm;return;}
                customWidth=p[0];fontSize=p[1];opacity=p[2];extraLeft=p[3];SaveOptions();
            })));
            card.Children.Add(Pair(Note("统计和显示使用手动偏移量。价格生效日始终按 UTC+08 计算。",Muted),
                MenuChoice(Zone,Enumerable.Range(-12,27).Select(h=>"UTC"+h.ToString("+00;-00;+00",Format)),value=>{
                    DisplayZone=TimeSpan.FromHours(int.Parse(value.Substring(3),Format));ResetTotals();SaveOptions();
                }),8));
            card.Children.Add(Pair(Note("暂时隐藏后可从托盘提前恢复。",Muted),Link("隐藏 15 分钟",()=>{hiddenUntil=DateTime.UtcNow.AddMinutes(15);needsTrayFallback=true;}),6));
            v.Children.Add(Block(card));
        }
        private void Backup(StackPanel v)
        {
            var section=Section("本地备份");
            var folder=Path.Combine(home,"Backups");
            section.Children.Add(Note("备份仅包含偏好和自定义价格。不含账户、台账和历史内容。恢复偏好时关闭自动查询和全部桌面提醒。",Muted));
            section.Children.Add(Note(folder,Accent));
            var actions=Horizontal();
            actions.Children.Add(Link("备份设置和价格",()=>{
                try
                {
                    Directory.CreateDirectory(folder);
                    string id=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",Format);
                    File.WriteAllLines(Path.Combine(folder,id+".txt"),OptionLines());
                    File.WriteAllText(Path.Combine(folder,id+".json"),Ledger.Json.Serialize(prices.Rules));
                    settingsNotice="已创建备份 "+id;
                }
                catch(Exception){settingsNotice="备份失败。";}
                Refresh();
            },true));
            try
            {
                if(Directory.Exists(folder))
                {
                    foreach(string suffix in new[]{".txt",".json"})
                    {
                        var names=Directory.GetFiles(folder,"*"+suffix).Select(p=>Path.GetFileName(p)).OrderByDescending(x=>x);
                        actions.Children.Add(MenuChoice(suffix==".txt"?"恢复偏好":"导入价格",names,name=>{
                            try
                            {
                                var path=Path.Combine(folder,name);
                                if(suffix==".json")
                                {
                                    var rules=Prices.ReadRules(path);
                                    if(rules.Any(x=>!x.BuiltIn && !string.IsNullOrEmpty(x.Alias) && !prices.Names.Contains(x.Alias)))throw new InvalidDataException();
                                    PreviewImport(rules);
                                    return;
                                }
                                if(new FileInfo(path).Length>1048576)throw new InvalidDataException();
                                var lines=File.ReadAllLines(path);
                                if(!lines.Any(l=>l.StartsWith("slots=")) || !lines.Any(l=>l.StartsWith("budgets=")))throw new InvalidDataException();
                                ReadOptions(lines);
                                showCost=!lines.Contains("cost=off");hover=!lines.Contains("hover=off");showCount=!lines.Contains("count=off");
                                autoQuota=notifyBudget=notifyContext=notifyQuota=false;
                                ResetTotals();settingsNotice="已恢复本地偏好。";SaveOptions();return;
                            }
                            catch(Exception){settingsNotice="无法恢复，请检查文件格式或权限。";}
                            Refresh();
                        }));
                    }
                }
            }
            catch(IOException){section.Children.Add(Note("备份目录不可用",Warm));}
            catch(UnauthorizedAccessException){section.Children.Add(Note("无权读取备份目录",Warm));}
            section.Children.Add(actions);
            section.Children.Add(Note("将规则 JSON 放入此目录后重新进入本页即可导入。预览并确认后会替换现行规则并备份旧文件。",Muted));
            v.Children.Add(Block(section));
            ImportSection(v);
        }
    }
}
