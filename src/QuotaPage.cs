using System;
using System.Linq;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Controls.Primitives;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private QuotaSample quotaSample;
        private readonly QuotaTrend quotaTrend=new QuotaTrend();
        private bool autoQuota, notifyQuota, quotaFailed, fromDisk;
        private DateTime nextQuota, nextCountdown, alertUntil;
        private string quotaMessage;
        private int[] limits={30,15,5};

        private void InitQuota()
        {
            if(!demo)
            {
                quotaSample=QuotaSample.Load(home);
                fromDisk=quotaSample!=null;
                return;
            }
            var now=DateTimeOffset.UtcNow;
            for(int i=2;i>=0;i--)
            {
                quotaSample=new QuotaSample{At=now.AddMinutes(-i*6),Owner="example"};
                quotaSample.Windows.Add(new QuotaWindow{Id="codex/primary",Name="Codex",Minutes=300,Reset=now.AddMinutes(135).ToUnixTimeSeconds(),Used=24-i*2});
                quotaSample.Windows.Add(new QuotaWindow{Id="codex/secondary",Name="Codex",Minutes=10080,Reset=now.AddDays(3).ToUnixTimeSeconds(),Used=56-i*0.2});
                quotaTrend.Add(quotaSample);
            }
        }
        private bool UsableQuota
        {
            get{return quotaSample!=null && !fromDisk && !quotaFailed && !quotaSample.Stale(DateTimeOffset.UtcNow);}
        }
        private IEnumerable<QuotaWindow> ActiveWindows()
        {
            return UsableQuota?quotaSample.Windows.Where(w=>!w.Expired(DateTimeOffset.UtcNow)).OrderBy(w=>w.Left).AsEnumerable():Enumerable.Empty<QuotaWindow>();
        }
        private Brush LevelColor(double left)
        {
            return left<=limits[2]?Brush("#FF818A"):left<=limits[1]?Brush("#FFAB64"):left<=limits[0]?Warm:Mint;
        }
        private async void RefreshQuota()
        {
            if(refreshing || demo)return;
            refreshing=true;
            try
            {
                var sample=await System.Threading.Tasks.Task.Run(()=>QuotaReader.Fetch());
                if(closing)return;
                quotaSample=sample;
                fromDisk=quotaFailed=false;
                quotaTrend.Add(sample);
                quotaMessage=null;
                try{sample.Save(home);}catch(Exception){quotaMessage="已更新，未能保存快照。";}
                if(notifyQuota && tray!=null)
                {
                    var alerts=ActiveWindows().Where(w=>quotaTrend.Alert(w,limits)>0)
                        .Select(w=>w.Name+" "+w.Label+" 剩余 "+w.Left.ToString("0.#",Format)+"%").ToList();
                    if(alerts.Count>0)
                    {
                        alertUntil=DateTime.UtcNow.AddSeconds(15);
                        tray.Visible=true;
                        var message=string.Join("  ·  ",alerts);
                        tray.ShowBalloonTip(9000,"Codex 额度提醒",message.Substring(0,Math.Min(240,message.Length)),System.Windows.Forms.ToolTipIcon.Warning);
                    }
                }
            }
            catch(Exception error)
            {
                quotaFailed=true;
                quotaMessage=(error is TimeoutException?"额度查询超时，请稍后重试。":error is System.IO.FileNotFoundException?"未找到运行中的 Codex 引擎。":
                    error is UnauthorizedAccessException?"账户未登录或无权读取额度。":error is System.IO.InvalidDataException?"额度接口未返回可用窗口。":"额度服务暂不可用。")+"旧快照仅供参考。";
            }
            finally
            {
                nextQuota=DateTime.UtcNow.AddMinutes(4);
                refreshing=false;
                if(!closing && !Searching() && panel!=null && panel.IsVisible)Refresh();
            }
        }
        private void QuotaTick(DateTime now)
        {
            if(demo && quotaSample!=null && quotaSample.Stale(DateTimeOffset.UtcNow))InitQuota();
            if(!demo && autoQuota && now>=nextQuota && !refreshing)RefreshQuota();
            if(now<nextCountdown)return;
            nextCountdown=now.AddSeconds(20);
            if(panel!=null && panel.IsVisible && (tabs.SelectedIndex==5 || tabs.SelectedIndex==1 || tabs.SelectedIndex==7) && !Searching())Refresh();
        }
        private static string Interval(double minutes)
        {
            long m=(long)Math.Ceiling(Math.Max(0,minutes));
            return (m>=1440?m/1440+" 天 ":"")+(m>=60?(m/60)%24+" 小时 ":"")+m%60+" 分";
        }
        private StackPanel QuotaView(bool compact)
        {
            var v=new StackPanel();
            var now=DateTimeOffset.UtcNow;
            if(quotaMessage!=null)v.Children.Add(Note(quotaMessage,Warm));
            if(quotaSample==null)
            {
                v.Children.Add(Note("尚无额度数据。点击刷新额度，通过 Codex 查询当前账户。",Muted));
                return v;
            }
            string status=fromDisk?"上次运行快照 · 账户未核对":!UsableQuota?"快照过期或不可用":"已更新";
            v.Children.Add(Note(status+"   ·   上次刷新 "+quotaSample.At.ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format),UsableQuota?Muted:Warm));
            foreach(var w in quotaSample.Windows.OrderBy(w=>w.Left).Take(compact?2:int.MaxValue))
            {
                bool valid=UsableQuota && !w.Expired(now);
                var color=valid?LevelColor(w.Left):Muted;
                var body=new StackPanel();
                body.Children.Add(Pair(Truncated(w.Name+"   ·   "+w.Label,compact?12:15,Ink),
                    Value("剩余 "+w.Left.ToString("0.#",Format)+"%",compact?13:18,color),5));
                body.Children.Add(new ProgressBar{Height=compact?4:7,Maximum=100,Value=w.Left,Foreground=color,Background=Track,Margin=new Thickness(0,7,0,5)});
                if(compact && valid && w.Reset>0)body.Children.Add(Text(Interval((w.Reset-now.ToUnixTimeSeconds())/60d)+" 后重置",11,Muted));
                if(!compact)
                {
                    double remaining=(w.Reset-now.ToUnixTimeSeconds())/60d;
                    string reset=w.Reset==0?"重置时间未知":w.Expired(now)?"已到重置时间，等待刷新":
                        Interval(remaining)+" 后重置    ·    "+DateTimeOffset.FromUnixTimeSeconds(w.Reset).ToOffset(DisplayZone).ToString("MM-dd HH:mm",Format);
                    var speed=valid?quotaTrend.Speed(w,now):null;
                    string forecast="耗尽时间待测";
                    if(valid && w.Left==0)forecast="当前窗口已用尽";
                    else if(speed.HasValue)
                    {
                        var mins=w.Left*60/speed.Value;
                        forecast=speed.Value.ToString("0.##",Format)+" 个百分点 / 小时    ·    "+
                            (mins>=remaining?"预计可用至重置":"预计 "+Interval(mins)+" 后耗尽");
                    }
                    body.Children.Add(Pair(Text(reset,12,Muted),Text(valid?forecast:"预测已暂停",12,color),6));
                    AddWindowValue(body,w,now,false);
                    var card=Card(body);card.Margin=new Thickness(0,6,0,4);v.Children.Add(card);
                }
                else
                {
                    if(valid)AddWindowValue(body,w,now,true);
                    v.Children.Add(body);
                }
            }
            return v;
        }
        private StackPanel QuotaPage()
        {
            var v=View();
            v.Children.Add(Toolbar("账户额度   /   "+Zone,QuotaButton()));
            var options=Horizontal();
            options.Children.Add(Toggle("每 4 分钟自动刷新    ",autoQuota,b=>{autoQuota=b;nextQuota=DateTime.MinValue;}));
            options.Children.Add(Toggle("低额度桌面提醒",notifyQuota,b=>notifyQuota=b));
            v.Children.Add(Pair(options,Text("剩余阈值   "+string.Join(" / ",limits)+" %",12,Muted)));
            v.Children.Add(QuotaView(false));
            v.Children.Add(Note("API 等值按本机历史价费用 ÷ 同期消耗比例估算，随刷新和补价更新。跨设备或缺价会影响结果。两个窗口不可相加。",Muted));
            if(UsableQuota && string.IsNullOrEmpty(quotaSample.Owner))
                v.Children.Add(Note("账户未核实，按本机同一账户粗估。多账户混用会影响金额，暂不预测耗尽时间。",Warm));
            else v.Children.Add(Note("耗尽时间单独预测，要求最近一小时内同账户同周期至少 3 次连续采样、跨度 10 分钟且用量上升。",Muted));
            v.Children.Add(Note("提醒在刷新时检查。可在控制中心调整阈值。",Muted));
            return v;
        }
    }
}
