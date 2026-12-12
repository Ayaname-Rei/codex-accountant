using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed class CoverageStats
    {
        internal int Priced, MissingRate, MissingUsage, Excluded;
        internal int Count { get { return Priced+MissingRate+MissingUsage; } }
        internal string Ratio { get { return Count==0?"—":(100m*Priced/Count).ToString("0.##",CultureInfo.InvariantCulture)+"%"; } }
        internal string Label { get { return Priced<Count || Excluded>0?"部分估值":"API 估值"; } }
        internal void Add(UsageAttempt row)
        {
            if(row.Post==null)return;
            if(row.Uncertain)Excluded++;
            else if(row.Price.HasValue)Priced++;
            else if(row.Reason=="缺少单价")MissingRate++;
            else MissingUsage++;
        }
        internal CoverageStats(IEnumerable<UsageAttempt> rows)
        {
            foreach(var row in rows)Add(row);
        }
    }

    internal sealed class ChangeTotal
    {
        internal int Added, Changed, Lost, Unknown;
        internal decimal? Before, After;
        internal decimal NewFees, Difference;
        internal bool Affected { get { return Added+Changed+Lost>0; } }
        internal void Add(decimal? oldPrice,decimal? newPrice)
        {
            if(oldPrice.HasValue)Before=Before.GetValueOrDefault()+oldPrice.Value;
            if(newPrice.HasValue)After=After.GetValueOrDefault()+newPrice.Value;
            else Unknown++;
            if(oldPrice==newPrice)return;
            if(!oldPrice.HasValue){Added++;NewFees+=newPrice.Value;}
            else if(!newPrice.HasValue)Lost++;
            else{Changed++;Difference+=newPrice.Value-oldPrice.Value;}
        }
    }

    internal sealed class PricePreview
    {
        internal readonly ChangeTotal Global=new ChangeTotal(), Filter=new ChangeTotal();
        internal readonly Dictionary<string,ChangeTotal> Monthly=new Dictionary<string,ChangeTotal>();
        internal readonly HashSet<string> Projects=new HashSet<string>();
        internal readonly HashSet<string> Sources=new HashSet<string>();
        internal readonly List<Tuple<UsageAttempt,decimal?>> Changes=new List<Tuple<UsageAttempt,decimal?>>();
        internal List<RateRule> Rules;
        internal int Revision;
        internal string RuleFile, Scope;
        internal DateTime Day;
        internal static PricePreview Build(List<UsageAttempt> rows,HashSet<UsageAttempt> filter,Prices trial,
            Dictionary<string,string> projects,DateTime day,TimeSpan zone,CancellationToken cancel)
        {
            var result=new PricePreview{Rules=trial.Rules,Day=day};
            var month=new DateTime(day.Year,day.Month,1);
            foreach(var row in rows)
            {
                cancel.ThrowIfCancellationRequested();
                if(row.Uncertain || row.Post==null)continue;
                // Cost writes itemized prices and reasons. The dictionaries are read-only.
                var copy=new UsageAttempt{Pre=row.Pre,Post=row.Post};
                var next=trial.Cost(copy);
                string project=projects[row.Thread];
                result.Global.Add(row.Price,next);
                if(filter.Contains(row))result.Filter.Add(row.Price,next);
                var date=row.Time.ToOffset(zone).Date;
                if(date>=month && date<=day)
                {
                    ChangeTotal total;
                    if(!result.Monthly.TryGetValue(project,out total))result.Monthly[project]=total=new ChangeTotal();
                    total.Add(row.Price,next);
                }
                if(next==row.Price)continue;
                result.Changes.Add(Tuple.Create(row,next));
                result.Projects.Add(project);
                result.Sources.Add(row.Origin);
            }
            return result;
        }
    }

    internal sealed partial class Monitor
    {
        private int revision;
        private string PricePath { get { return Path.Combine(home,"custom-prices.json"); } }
        private string priceBaseline;
        private List<RateRule> undoRules;
        private static string RuleFileStamp(string path)
        {
            if(!File.Exists(path))return "absent";
            using(var file=File.OpenRead(path))
            using(var hash=System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(file));
        }
        private void CommitRules(List<RateRule> next,bool undo)
        {
            if(syncing || priceBaseline==null || RuleFileStamp(PricePath)!=priceBaseline)
                throw new IOException("价格文件已变化");
            var data=Ledger.Json.Serialize(next);
            if(System.Text.Encoding.UTF8.GetByteCount(data)>1048576)throw new InvalidDataException();
            var folder=Path.Combine(home,"Backups");
            Directory.CreateDirectory(folder);
            string key=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",Format)+"-price-"+Guid.NewGuid().ToString("N").Substring(0,6);
            var backup=Path.Combine(folder,key+".json");
            var previous=prices.Rules;
            string pending=PricePath+".pending";
            File.WriteAllText(pending,data);
            string nextStamp=RuleFileStamp(pending);
            if(RuleFileStamp(PricePath)!=priceBaseline)throw new IOException("价格文件已变化");
            if(priceBaseline=="absent")
            {
                File.WriteAllText(backup,"[]");
                File.Move(pending,PricePath);
            }
            else File.Replace(pending,PricePath,backup);
            priceBaseline=nextStamp;
            undoRules=undo?null:previous;
        }
    }
}
