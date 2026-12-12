using System;
using System.Linq;
using System.IO;
using System.Globalization;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Windows.Controls;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    // Opt-in interchange format. No discovery of other tools, conversations or credentials.
    internal static class ExternalUsage
    {
        private static string Identifier(Record row,string key)
        {
            var id=Ledger.Text(row,key);
            if(!Regex.IsMatch(id??"",@"\A[A-Za-z0-9_.:/-]{1,120}\z"))throw new InvalidDataException();
            return id;
        }
        internal static Dictionary<string,HistoryThread> Read(string path,Prices prices)
        {
            if(new FileInfo(path).Length>4194304 || (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException();
            var data=Ledger.Json.DeserializeObject(File.ReadAllText(path)) as object[];
            if(data==null || data.Length>10000)throw new InvalidDataException();
            var result=new Dictionary<string,HistoryThread>();
            var used=new Dictionary<string,string>();
            foreach(var row in data.Cast<Record>())
            {
                var source=Identifier(row,"source").ToLowerInvariant();
                if(source!="antigravity" && source!="zcode" && source!="dsh")throw new InvalidDataException();
                var request=Identifier(row,"request");
                var id=source+"|"+Identifier(row,"task");
                var time=Ledger.Text(row,"utc");
                DateTimeOffset end;
                if(time==null || !time.EndsWith("Z") || !DateTimeOffset.TryParse(time,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out end)
                    || end.Year<2000 || end>DateTimeOffset.UtcNow.AddMinutes(5))throw new InvalidDataException();
                var record=new Record{{"utc",end.UtcDateTime.ToString("o")},{"origin",source},{"model",Identifier(row,"model")},
                    {"thread",id},{"turn",request},{"request",request},{"response",request},{"status","completed"},{"project",source}};
                foreach(string key in new[]{"input","cached","output","cacheWrite"})
                {
                    long? n=Ledger.Number(row,key);
                    if(key=="cacheWrite" && !row.ContainsKey(key))n=0;
                    if(!n.HasValue || n<0 || n>100000000000L)throw new InvalidDataException();
                    record[key]=n.Value;
                }
                var entry=new UsageAttempt{Post=record};
                if(!entry.ValidSplit)throw new InvalidDataException();
                string signature=Ledger.Json.Serialize(record),keyId=source+"|"+request;
                if(used.ContainsKey(keyId))
                {
                    if(used[keyId]!=signature)throw new InvalidDataException();
                    continue;
                }
                used.Add(keyId,signature);
                entry.Price=prices.Cost(entry);
                if(!result.ContainsKey(id))result[id]=new HistoryThread{Id=id,Title=source+" · "+Ledger.Text(row,"task"),Project=source,ProjectKey="external-"+source};
                result[id].Rows.Add(entry);
            }
            foreach(var b in result.Values)
            {
                b.Rows=b.Rows.OrderByDescending(x=>x.Time).ToList();
                b.Summarize();b.Total=b.Measured;
                b.Created=b.Rows.Last().Time.ToUnixTimeSeconds();b.Updated=b.Rows.First().Time.ToUnixTimeSeconds();
            }
            return result;
        }
    }

    internal sealed partial class Monitor
    {
        private Dictionary<string,HistoryThread> imported=new Dictionary<string,HistoryThread>();
        private void ImportSection(StackPanel view)
        {
            var panel=Section("外部用量   /   手动加载");
            var path=Path.Combine(home,"external-usage.json");
            panel.Children.Add(Note("支持 Antigravity、ZCode、DSH 的标准化请求明细。仅在本次运行中计入全局统计和预算，重复加载会替换上次导入。",Muted));
            panel.Children.Add(Note(path,Accent));
            var bar=Horizontal();
            bar.Children.Add(Link("加载 JSON",()=>{
                try
                {
                    var parsed=ExternalUsage.Read(path,prices);
                    imported=parsed;
                    settingsNotice="外部用量已载入。缺少价格的模型请在模型价格中补齐。";
                    Reconcile();
                    settingsNotice+=QuietBudgets();
                }
                catch(Exception){settingsNotice="未能导入，请检查文件、时间、用量字段和重复请求 ID。";}
                Refresh();
            }));
            bar.Children.Add(Link("停止计入",()=>{imported.Clear();Reconcile();settingsNotice="外部文件已停止计入。";Refresh();}));
            panel.Children.Add(Pair(Note("本次载入 "+imported.Count+" 项任务",Muted),bar,7));
            view.Children.Add(Block(panel));
        }
    }
}
