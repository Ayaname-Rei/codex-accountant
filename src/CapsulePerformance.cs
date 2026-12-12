using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private Border performancePanel;
        private bool compactBar;
        private string lastPerformanceThread;
        private double availableWidth;
        private string measuredCaption;
        private int measuredSize;
        private double measuredWidth;
        private double CompactFieldWidth {get{return Math.Max(145,Math.Min(fontSize,12)*13);}}
        private Border CreatePerformanceField(bool active)
        {
            var rate=Value("",fontSize,Mint);
            var latency=Text("",fontSize,Accent);
            rate.TextWrapping=latency.TextWrapping=TextWrapping.NoWrap;
            latency.Margin=new Thickness(10,0,0,0);
            var group=Horizontal();group.Children.Add(rate);group.Children.Add(latency);
            var field=new Border{Background=Brushes.Transparent,BorderBrush=Brush("#455B79"),BorderThickness=new Thickness(1,0,0,0),
                Padding=new Thickness(7,0,6,0),VerticalAlignment=VerticalAlignment.Center,
                Child=new Viewbox{Child=group,Stretch=Stretch.Uniform,StretchDirection=StretchDirection.DownOnly,Height=21}};
            if(active)
            {
                field.MouseEnter+=(s,e)=>{hoverOpen.Stop();};
                ToolTipService.SetInitialShowDelay(field,180);
            }
            return field;
        }
        private void DrawPerformance(Border field,UsageAttempt row,bool small)
        {
            field.Visibility=performance?Visibility.Visible:Visibility.Collapsed;
            if(!performance)return;
            var group=(StackPanel)((Viewbox)field.Child).Child;
            var words=PerformanceText(row,small);
            field.Width=small?CompactFieldWidth:PerformanceWidth;
            for(int i=0;i<2;i++)
            {
                var label=(TextBlock)group.Children[i];
                label.FontSize=small?Math.Min(12,fontSize):fontSize;
                if(label.Text!=words[i])label.Text=words[i];
            }
            var hint=TimingHint(row);
            if(!observeFirst && !ResponseTiming.First(row).HasValue)hint+="\n首字观测已关闭";
            if(timings!=null && timings.Failed)hint+="\n本地计时文件不可用，读数可能仅本次有效";
            if((string)field.ToolTip!=hint)field.ToolTip=hint;
            AutomationProperties.SetName(field,"响应性能 "+string.Join("  ",words));
        }
        private double CaptionWidth(string text)
        {
            if(measuredCaption==text && measuredSize==fontSize)return measuredWidth;
            var metric=Text(text,fontSize,Ink);
            metric.TextWrapping=TextWrapping.NoWrap;
            metric.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            measuredCaption=text;measuredSize=fontSize;
            return measuredWidth=Math.Ceiling(metric.DesiredSize.Width)+62;
        }
        private double DesiredBarWidth()
        {
            if(!performance || customWidth>0)return BarWidth;
            return Math.Min(720,Math.Max(BarWidth,CaptionWidth(CapsuleText())+PerformanceWidth));
        }
        private double FitCapsule(double available)
        {
            availableWidth=available;
            double wanted=DesiredBarWidth();
            double settled=compactBar && available<wanted+12?Math.Min(wanted-1,available):available;
            bool compact=performance && (settled<wanted || CaptionWidth(CapsuleText())+PerformanceWidth>wanted);
            if(compact!=compactBar)
            {
                compactBar=compact;
                label.Text=CapsuleText(compact);label.ToolTip=CapsuleText();
                DrawPerformance(performancePanel,PrimaryRow(Book(conversation.Focus.ThreadId)),compact);
            }
            if(!compact)return wanted<=available?wanted:0;
            double minimum=CompactFieldWidth+Math.Max(190,CaptionWidth(CapsuleText(true)));
            return Math.Min(available,wanted)>=minimum?Math.Min(available,wanted):0;
        }
        private FrameworkElement CapsulePreview()
        {
            var container=new StackPanel{Margin=new Thickness(0,10,0,2)};
            var bar=new DockPanel();
            var wave=Pulse(14,Accent);
            DockPanel.SetDock(wave,Dock.Left);bar.Children.Add(wave);
            var field=CreatePerformanceField(false);
            var row=PrimaryRow(Book(conversation.Focus.ThreadId));
            DrawPerformance(field,row,compactBar);
            DockPanel.SetDock(field,Dock.Right);bar.Children.Add(field);
            var summary=Truncated(CapsuleText(compactBar),fontSize,CapsuleColor());
            summary.Margin=new Thickness(8,0,5,0);bar.Children.Add(summary);
            var width=DesiredBarWidth();
            if(availableWidth>=CompactFieldWidth+190 && compactBar)width=Math.Min(width,availableWidth);
            container.Children.Add(new Border{Child=bar,Width=width,Height=30,HorizontalAlignment=HorizontalAlignment.Left,
                Padding=new Thickness(10,0,17,0),Background=CapsuleBackground(false),BorderBrush=Brush("#394B68"),
                BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(15)});
            container.Children.Add(Note("预览   "+width.ToString("0",Format)+" × 30 DIP   ·   "+
                (availableWidth>0?"可用 "+availableWidth.ToString("0",Format)+" DIP   ·   ":"")+
                (compactBar?"紧凑":"标准")+"   ·   "+(performance?"第 5 位同时显示平均输出与首字延迟":"第 5 位已隐藏"),Muted));
            return container;
        }
        private void OpenPerformanceRow(UsageAttempt row)
        {
            if(row==null){Inspect(2);return;}
            var book=Book(row.Thread);
            if(book==null)return;
            var sorted=book.TaskRows.OrderByDescending(x=>x.Time).ToList();
            int position=sorted.IndexOf(row);
            browsing=conversation.Focus.ThreadId==book.Id?null:book.Id;
            agent="全部";drill=null;reviewDrill=false;byTurn=false;openTurn=null;
            callOrder=anomaly=0;callsPage=Math.Max(0,position)/7;selectedCall=RequestKey(row);
            tabs.SelectedIndex=3;Refresh();
            ((ScrollViewer)((TabItem)tabs.Items[3]).Content).ScrollToHome();
        }
        private void ShowPerformanceRequest()
        {
            var id=conversation.Focus.ThreadId;
            ShowPanel();
            browsing=null;
            OpenPerformanceRow(PrimaryRow(Book(id)));
        }
    }
}
