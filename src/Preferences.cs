using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private static readonly string[] Slots={"隐藏","Token","对话费用","次数","本轮费用","今日费用","短窗口","长窗口","重置时间","紧缺额度","消耗速度","上下文","缓存率","模型","子代理","本轮 Token","对话跨度","日预算"};
        private static readonly string[] Modes={"经典","费用","额度","综合","实时"};
        private static readonly int[][] Presets={new[]{1,2,3,0},new[]{4,2,5,0},new[]{6,7,8,0},new[]{1,2,6,7},new[]{10,11,2,9}};
        private int[] slots=(int[])Presets[0].Clone();
        private bool cny,redact;
        private decimal fx=7m;
        private decimal ConvertMoney(decimal dollars){return cny?dollars*fx:dollars;}
        private string PriceOf(UsageAttempt r){return r.Price.HasValue?Money(r.Price.Value):r.PriceLabel;}
        private bool performance=true,observeFirst=true;
        private double BaseWidth {get{return customWidth>0?customWidth:slots.SequenceEqual(Presets[0])?(showCost?CapsuleCostWidth:CapsuleWidth):402;}}
        private double PerformanceWidth {get{return Math.Max(198,Math.Ceiling(15.5*fontSize));}}
        private double BarWidth {get{return !performance?BaseWidth:customWidth>0?customWidth+PerformanceWidth:Math.Max(560,350+PerformanceWidth);}}
        private UsageAttempt lastRoundRequest;
        private decimal? lastRoundAmount;
        private string ShortCost(decimal? usd)
        {
            if(!usd.HasValue)return "—";
            decimal value=ConvertMoney(usd.Value);
            return (cny?"¥":"$")+value.ToString(Math.Abs(value)>=1?"0.00":"0.0000",Format);
        }
        private Brush CapsuleColor()
        {
            var sample=WindowSample.Latest(Book(conversation.Focus.ThreadId));
            if((sample!=null && sample.Level>0 && slots.Contains(11)) || (slots.Contains(17) && Level(todayFee,budgets[2])>=80))return Warm;
            var w=ActiveWindows().FirstOrDefault();
            return w!=null && w.Left<=limits[0]?LevelColor(w.Left):Ink;
        }
        private HistoryThread recentBook;
        private DateTime nextFlow;
        private Flow recentFlow;
        private double? recentCache;
        private long? recentTokens;
        private int agentCount;
        private string CapsuleText(bool compact=false)
        {
            var book=Book(conversation.Focus.ThreadId);
            if(totalsDate!=Today)ResetTotals();
            long? total=current.Tokens??(book==null?(long?)null:book.Measured);
            bool running=book!=null && book.Rows.Take(30).Any(r=>r.Running);
            string flag=book==null||!book.Fee.HasValue?"":book.Coverage=="待核对"||book.Priced>total?"待核对 ":
                book.Coverage.StartsWith("部分")||book.Priced<total?"部分 ":"";
            var parts=new List<string>();
            var windows=ActiveWindows().ToList();
            foreach(int slot in slots)
            {
                if(slot==0)continue;
                if(slot>=6 && slot<=9)
                {
                    var win=slot==6?windows.FirstOrDefault(w=>w.Id.EndsWith("/primary")):
                        slot==7?windows.FirstOrDefault(w=>w.Id.EndsWith("/secondary")):windows.FirstOrDefault();
                    if(win==null)
                    {
                        string hint=windows.Count>0?(slot==7?"长窗 —":"短窗 —"):quotaSample==null?"额度未查询":"额度待刷新";
                        if(!parts.Contains(hint))parts.Add(hint);
                    }
                    else if(slot==8)parts.Add(win.Reset==0?"重置 —":Interval((win.Reset-DateTimeOffset.UtcNow.ToUnixTimeSeconds())/60d)+" 后重置");
                    else parts.Add(win.Label+" "+win.Left.ToString("0.#",Format)+"%");
                    continue;
                }
                if(slot==5){parts.Add("今日 "+ShortCost(todayFee));continue;}
                if(book==null && !total.HasValue)
                {
                    if(!parts.Contains(current.State))parts.Add(current.State);
                    continue;
                }
                if(slot>=10)
                {
                    if(book==null){parts.Add("—");continue;}
                    if(recentBook!=book || DateTime.UtcNow>=nextFlow)
                    {
                        recentFlow=Flow.Read(book.Rows,DateTimeOffset.UtcNow,5);
                        if(recentBook!=book)
                        {
                            recentCache=Cache(book.Rows);
                            var recent=book.Rows.FirstOrDefault(x=>x.Turn!=null);
                            recentTokens=recent==null?null:Sum(book.Rows.Where(x=>x.Turn==recent.Turn),x=>x.Total);
                            agentCount=book.Children.Select(x=>x.Thread).Distinct().Count();
                        }
                        recentBook=book;nextFlow=DateTime.UtcNow.AddSeconds(10);
                    }
                    var latest=book.Rows.FirstOrDefault();
                    var sample=WindowSample.Latest(book);
                    switch(slot)
                    {
                        case 10:parts.Add(Speed(recentFlow));break;
                        case 11:parts.Add("上下文 "+Percent(sample==null?null:sample.Percent));break;
                        case 12:parts.Add("缓存 "+Percent(recentCache));break;
                        case 13:parts.Add(latest==null?book.Model??"—":latest.Model);break;
                        case 14:parts.Add(agentCount+" 子代理");break;
                        case 15:parts.Add("本轮 "+Num(recentTokens));break;
                        case 16:parts.Add(latest==null?"—":Interval((latest.Time-book.Rows.Last().Time).TotalMinutes));break;
                        case 17:parts.Add("日预算 "+Percent(budgets[2]>0?(double?)(100*todayFee/budgets[2]):null));break;
                    }
                    continue;
                }
                switch(slot)
                {
                    case 1:parts.Add(Num(total)+" Token");break;
                    case 2:if(showCost)parts.Add(book==null||!book.Fee.HasValue?"暂无估值":flag+"≈"+ShortCost(book.Fee));break;
                    case 3:if(showCount && book!=null)parts.Add(book.Rows.Count+" 次");break;
                    case 4:
                        var recent=book==null?null:book.Rows.FirstOrDefault(r=>r.Turn!=null);
                        if(recent!=null && recent!=lastRoundRequest)
                        {
                            lastRoundRequest=recent;
                            lastRoundAmount=Estimate(book.Rows.Where(r=>r.Turn==recent.Turn).ToList());
                        }
                        parts.Add("本轮 "+(recent==null?"—":ShortCost(lastRoundAmount)));
                        break;
                }
            }
            if(compact)for(int i=0;i<parts.Count;i++)
            {
                string value=parts[i];
                if(value.EndsWith(" Token") && total.HasValue)
                    parts[i]=total>=1000000?(total.Value/1000000d).ToString("0.##",Format)+"M":total>=1000?(total.Value/1000d).ToString("0.#",Format)+"k":Num(total);
                else parts[i]=value.Replace("上下文 ","窗").Replace("缓存 ","缓").Replace("本轮 ","轮").Replace("今日 ","日").Replace(" 后重置","").Replace("小时","h").Replace(" 分","m");
                if(parts[i].Length>14 && slots.Contains(13) && book!=null && value==(book.Rows.Count>0?book.Rows[0].Model:book.Model))parts[i]=parts[i].Substring(0,13)+"…";
            }
            return (prices.Current?"试算  ":"")+(bound!=null?"手动  ":"")+(running?"请求中  ":"")+(parts.Count==0?"用量监控":string.Join(compact?" · ":"  ·  ",parts));
        }
        private static TextBox Entry(string value,int width)
        {
            return new TextBox{Text=value,Width=width,Background=Page,Foreground=Ink,CaretBrush=Ink,BorderBrush=Track,
                Padding=new Thickness(7,4,7,4),FontSize=13,MaxLength=30,Margin=new Thickness(0,0,8,0)};
        }
        private static int[] ParseList(string value,int count,int max)
        {
            var result=new List<int>();
            foreach(var v in value.Split(','))
            {
                int n;
                if(!int.TryParse(v.Trim(),NumberStyles.None,Format,out n) || n<0 || n>max)return null;
                result.Add(n);
            }
            return result.Count==count?result.ToArray():null;
        }
        private static bool ValidLimits(int[] values){return values!=null && values[0]>values[1] && values[1]>values[2] && values[2]>0;}
        private void EnsureSlot(int id)
        {
            if(slots.Contains(id))return;
            int blank=Array.IndexOf(slots,0);
            if(blank>=0)slots[blank]=id;
            else
            {
                if(id==2)showCost=false;
                if(id==3)showCount=false;
                settingsNotice="前四位已满，请在下方选择要替换的位置。";
            }
        }
        private void ReadOptions(string[] lines)
        {
            performance=!lines.Contains("performance=off");
            observeFirst=!lines.Contains("observeFirst=off");
            ReadControls(lines);
            ReadProjectLimits(lines);
            autoQuota=lines.Contains("autoQuota=on");
            notifyQuota=lines.Contains("notify=on");
            redact=lines.Contains("redact=on");
            foreach(string line in lines)
            {
                if(line.StartsWith("fx="))
                {
                    decimal rate;
                    if(decimal.TryParse(line.Substring(3),NumberStyles.AllowDecimalPoint,Format,out rate)&&rate>0&&rate<=1000)fx=rate;
                }
                if(line.StartsWith("slots="))
                {
                    var list=ParseList(line.Substring(6),4,Slots.Length-1);
                    if(list!=null && list.Any(v=>v>0))slots=list;
                }
                if(line.StartsWith("limits="))
                {
                    var list=ParseList(line.Substring(7),3,99);
                    if(ValidLimits(list))limits=list;
                }
            }
            cny=lines.Contains("currency=CNY");
        }
        private string[] OptionLines()
        {
            return new[]{performance?"performance=on":"performance=off",observeFirst?"observeFirst=on":"observeFirst=off","offset="+DisplayZone.TotalHours.ToString(Format),"budgets="+string.Join(",",budgets.Select(x=>x.ToString(Format))),
                    "diagnosis="+highFee.ToString(Format)+","+lowCache+","+minInput,
                    "layout="+customWidth+","+fontSize+","+opacity+","+extraLeft,
                    notifyBudget?"budgetAlert=on":"budgetAlert=off",notifyContext?"contextAlert=on":"contextAlert=off",
                    showCost?"cost=on":"cost=off",hover?"hover=on":"hover=off",showCount?"count=on":"count=off",
                    autoQuota?"autoQuota=on":"autoQuota=off",notifyQuota?"notify=on":"notify=off",redact?"redact=on":"redact=off",
                    "limits="+string.Join(",",limits),"slots="+string.Join(",",slots),"fx="+fx.ToString(Format),cny?"currency=CNY":"currency=USD"}
                .Concat(overrides.Select(p=>"projectLimit="+p.Key+","+p.Value.ToString(Format))).ToArray();
        }
        private void SaveOptions()
        {
            if(capsule!=null){capsule.Width=BarWidth;capsule.Opacity=opacity/100d;label.FontSize=fontSize;nextPerformance=DateTime.MinValue;}
            try
            {
                var path=Path.Combine(home,"display.txt");
                File.WriteAllLines(path+".pending",OptionLines());
                if(File.Exists(path))File.Replace(path+".pending",path,null);else File.Move(path+".pending",path);
                preferenceError=null;
            }
            catch(Exception){preferenceError="无法保存偏好，本次设置仅在运行期间生效。";}
            Refresh();
        }
        private FrameworkElement OptionControls()
        {
            var body=new StackPanel();
            body.Children.Add(Pair(Strong("胶囊指标  /  从左到右",14,Ink),
                Segments(Modes,Array.FindIndex(Presets,p=>p.SequenceEqual(slots)),i=>{
                    slots=(int[])Presets[i].Clone();showCost=slots.Contains(2);showCount=slots.Contains(3);SaveOptions();})));
            var picker=Horizontal();
            for(int i=0;i<4;i++)
            {
                int index=i;
                picker.Children.Add(MenuChoice((index+1)+"  "+Slots[slots[index]],Slots,v=>{
                    int choice=Array.IndexOf(Slots,v);
                    int existing=Array.IndexOf(slots,choice);
                    if(choice!=0 && existing>=0)slots[existing]=slots[index];
                    slots[index]=choice;
                    if(slots.All(x=>x==0))slots[0]=1;
                    showCost=slots.Contains(2);showCount=slots.Contains(3);
                    SaveOptions();}));
            }
            body.Children.Add(Pair(picker,Toggle("⑤ 响应性能  ·  速度与首字",performance,b=>performance=b),10));
            body.Children.Add(CapsulePreview());
            body.Children.Add(Pair(Toggle("观测前台助手首字（仅保存耗时）",observeFirst,b=>observeFirst=b),
                Toggle("导出时脱敏",redact,b=>redact=b),8));
            var settings=Horizontal();
            settings.Children.Add(Segments(new[]{"USD","CNY"},cny?1:0,i=>{cny=i==1;SaveOptions();}));
            settings.Children.Add(Text("    1 USD ≈ ",12,Muted));
            var rate=Entry(fx.ToString(Format),70);
            var levels=Entry(string.Join(",",limits),100);
            settings.Children.Add(rate);
            settings.Children.Add(Text(" CNY       额度阈值 %   ",12,Muted));
            settings.Children.Add(levels);
            var apply=Action("保存设置",true);
            var status=Note("汇率为手动参考值。API 估值可换算，报表保留 USD，选择 CNY 后附换算列。",Muted);
            apply.Click+=(s,e)=>{
                decimal f;
                var values=ParseList(levels.Text,3,99);
                if(!ValidLimits(values)||!decimal.TryParse(rate.Text,NumberStyles.AllowDecimalPoint,Format,out f)||f<=0||f>1000)
                {status.Text="请输入正数汇率及三个递减的整数阈值，例如 30,15,5。";status.Foreground=Warm;return;}
                limits=values;fx=f;SaveOptions();status.Text="设置已保存";
            };
            body.Children.Add(Pair(settings,apply,10));body.Children.Add(status);
            var card=Card(body);card.Margin=new Thickness(0,10,0,0);return card;
        }
    }
}
