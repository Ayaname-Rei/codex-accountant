using System;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Record=System.Collections.Generic.Dictionary<string,object>;

namespace CodexUsageMonitor
{
    internal sealed class RateRule
    {
        public string Model,From,Alias;
        public decimal Input,Read,Write,Output,Factor=1m;
        public bool BuiltIn;
        internal bool Valid()
        {
            DateTime day;
            return Regex.IsMatch(Model??"",@"^[a-zA-Z0-9_.:/-]{1,120}$") &&
                (string.IsNullOrEmpty(Alias)||Regex.IsMatch(Alias,@"^[a-zA-Z0-9_.:/-]{1,120}$")) &&
                DateTime.TryParseExact(From,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out day)
                && Factor>0 && Factor<=1000 && new[]{Input,Read,Write,Output}.All(x=>x>=0 && x<=1000000);
        }
        internal Record Rates()
        {
            return new Record{{"input",Input},{"cached_input",Read},{"cache_write",Write},{"output",Output}};
        }
    }

    internal sealed partial class Prices
    {
        private readonly List<Tuple<long,Prices>> editions=new List<Tuple<long,Prices>>();
        internal List<RateRule> Rules=new List<RateRule>();
        private Dictionary<string,List<RateRule>> byModel=new Dictionary<string,List<RateRule>>();
        internal bool Current;
        internal string Warning;
        internal IEnumerable<string> Names {get{return models.Keys.OrderBy(k=>k);}}
        internal string ShowRates(string name)
        {
            var model=Ledger.Get(models,name) as Record;
            if(model==null)return "当前内置价格表没有该模型。";
            var result=new List<string>();
            foreach(string key in new[]{"standard","fast","flex"})
            {
                var band=Ledger.Get(model,key) as Record;
                if(band==null)continue;
                result.Add(key+"   "+string.Join(" / ",new[]{"input","cached_input","cache_write","output"}
                    .Select(field=>Rate(band,field).HasValue?Rate(band,field).Value.ToString(CultureInfo.InvariantCulture):"—")));
            }
            return "内置常规长度   "+string.Join("     ",result);
        }
        internal string Label {get{return (Current?"当前价试算":"按生效时间")+" · "+AsOf;}}
        internal Prices(string source,string home,bool readOnly=false):this(source)
        {
            // Pin each installed catalog at first observation. Earlier records only have a reference price.
            var folder=Path.Combine(home,"PriceHistory");
            try
            {
                if(!readOnly)Directory.CreateDirectory(folder);
                var files=(Directory.Exists(folder)?Directory.GetFiles(folder,"*.json"):new string[0])
                    .OrderBy(x=>x,StringComparer.Ordinal).ToList();
                foreach(var path in files)
                {
                    long stamp;
                    if(!long.TryParse(Path.GetFileNameWithoutExtension(path),NumberStyles.None,CultureInfo.InvariantCulture,out stamp))continue;
                    editions.Add(Tuple.Create(stamp,new Prices(path)));
                }
                if(!readOnly && (editions.Count==0 || !File.ReadAllBytes(files.Last()).SequenceEqual(File.ReadAllBytes(source))))
                {
                    var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var destination=Path.Combine(folder,now.ToString("D13",CultureInfo.InvariantCulture)+".json");
                    File.Copy(source,destination+".pending",true);
                    File.Move(destination+".pending",destination);
                    editions.Add(Tuple.Create(now,this));
                }
            }
            catch(Exception){Warning="价格快照存取失败，请检查本地价格目录。";}
            try
            {
                var path=Path.Combine(home,"custom-prices.json");
                if(File.Exists(path))
                {
                    var rules=ReadRules(path);
                    if(rules.Any(x=>!x.BuiltIn && !string.IsNullOrEmpty(x.Alias) && !models.ContainsKey(x.Alias)))throw new InvalidDataException();
                    Use(rules);
                }
            }
            catch(Exception){Warning="自定义价格无效，暂用内置快照。原文件未改动。";}
        }
        internal static List<RateRule> ReadRules(string path)
        {
            if(new FileInfo(path).Length>1048576)throw new InvalidDataException();
            var json=File.ReadAllText(path);
            var records=Ledger.Json.DeserializeObject(json) as object[];
            if(records==null || records.Any(value=>{
                var item=value as Record;
                if(item==null || item.ContainsKey("__type"))return true;
                if(object.Equals(Ledger.Get(item,"BuiltIn"),true) || !string.IsNullOrEmpty(Ledger.Text(item,"Alias")))return false;
                return new[]{"Input","Read","Write","Output"}.Any(k=>Ledger.Get(item,k)==null);
            }))throw new InvalidDataException();
            var rows=Ledger.Json.Deserialize<RateRule[]>(json);
            if(rows==null || rows.Length>2000 || rows.Any(x=>x==null || !x.Valid()) ||
                rows.GroupBy(x=>new{x.Model,x.From}).Any(g=>g.Count()>1))throw new InvalidDataException();
            return rows.ToList();
        }
        internal void Use(List<RateRule> rows)
        {
            Rules=rows;
            byModel=rows.GroupBy(x=>x.Model).ToDictionary(g=>g.Key,g=>g.OrderByDescending(x=>x.From,StringComparer.Ordinal).ToList());
        }
        // Share immutable catalogs, never the active rule index or trial mode.
        internal Prices WithRules(List<RateRule> rows)
        {
            var copy=(Prices)MemberwiseClone();
            copy.Current=false;
            copy.Use(rows);
            return copy;
        }
        internal decimal? Cost(UsageAttempt item)
        {
            if(item.Post==null || item.Uncertain)return null;
            item.Reason="缺少用量";
            item.Problem=!item.Input.HasValue?"缺输入量":!item.Output.HasValue?"缺输出量":
                !item.Cached.HasValue?"缺缓存读取量":"用量拆分无效";
            item.Band="";
            item.NetSaved=item.Saved=item.InputPrice=item.OutputPrice=item.CachedPrice=item.WritePrice=0;
            var edition=this;
            var time=Current?DateTimeOffset.UtcNow:item.Time;
            bool reference=false;
            if(!Current && editions.Count>0)
            {
                var at=time.ToUnixTimeMilliseconds();
                var chosen=editions.LastOrDefault(e=>e.Item1<=at);
                reference=chosen==null;
                edition=(chosen??editions.First()).Item2;
            }
            RateRule rule=null;
            List<RateRule> entries;
            if(byModel.TryGetValue(item.Model,out entries))
            {
                string day=time.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
                rule=entries.FirstOrDefault(x=>string.CompareOrdinal(x.From,day)<=0);
                if(rule!=null && rule.BuiltIn)rule=null;
            }
            bool flat=rule!=null && string.IsNullOrEmpty(rule.Alias);
            item.Basis=(Current?"试算 · ":"")+(flat?"":(reference?"参考快照 ":"内置 ")+edition.AsOf)+
                (rule==null?"":"  自定义 "+rule.From+" "+rule.Alias+" ×"+rule.Factor.ToString(CultureInfo.InvariantCulture));
            return edition.Calculate(item,rule,flat);
        }
    }
}
