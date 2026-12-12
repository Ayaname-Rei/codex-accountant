using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal sealed partial class Ledger : IDisposable
    {
        private const string OpenSql = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=1500;" +
            " CREATE TABLE IF NOT EXISTS telemetry(id TEXT PRIMARY KEY, utc TEXT NOT NULL, record TEXT NOT NULL);" +
            " CREATE INDEX IF NOT EXISTS telemetry_utc ON telemetry(utc);";
        [ThreadStatic] private static JavaScriptSerializer serializer;
        internal static JavaScriptSerializer Json { get { return serializer ?? (serializer = new JavaScriptSerializer { MaxJsonLength = 16777216 }); } }
        private delegate int Row(IntPtr state, int count, IntPtr values, IntPtr columns);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open(byte[] path, out IntPtr database);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close(IntPtr database);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr database, byte[] query, Row row, IntPtr state, out IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern void sqlite3_free(IntPtr pointer);

        private IntPtr database;
        internal Ledger(string path)
        {
            if (sqlite3_open(Utf8(path), out database) != 0)
            {
                if (database != IntPtr.Zero) sqlite3_close(database);
                database = IntPtr.Zero;
                throw new IOException("SQLite 数据库无法打开。");
            }
            try { Execute(OpenSql); }
            catch { Dispose(); throw; }
        }

        internal static object Get(Dictionary<string, object> data, string field)
        {
            object value;
            return data != null && data.TryGetValue(field, out value) ? value : null;
        }
        internal static string Text(Dictionary<string, object> data, string field) { return Get(data, field) as string; }
        internal static long? Number(Dictionary<string, object> data, string field)
        {
            var value = Get(data, field);
            if (value is int) return (int)value;
            return value is long ? (long?)value : null;
        }
        private static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
        private static string Sql(string text) { return "'" + text.Replace("'", "''").Replace("\0", "") + "'"; }
        private static string ReadUtf8(IntPtr ptr)
        {
            int size = 0;
            while (Marshal.ReadByte(ptr, size) != 0) size++;
            var bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, size);
            return Encoding.UTF8.GetString(bytes);
        }
        private void Execute(string sql, Row reader = null)
        {
            IntPtr error;
            int code = sqlite3_exec(database, Utf8(sql), reader, IntPtr.Zero, out error);
            if (error != IntPtr.Zero) sqlite3_free(error);
            if (code != 0) throw new IOException("用量数据库操作失败，SQLite 代码 " + code + "。");
        }
        public void Dispose()
        {
            if (database == IntPtr.Zero) return;
            sqlite3_close(database);
            database = IntPtr.Zero;
        }

        internal int Import(string spool)
        {
            var consumed = new List<string>();
            var rejects = new List<string>();
            Execute("BEGIN IMMEDIATE;");
            try
            {
                foreach (var file in Directory.EnumerateFiles(spool, "*.evt").Take(512))
                {
                    try
                    {
                        if (new FileInfo(file).Length > 8192) { rejects.Add(file); continue; }
                        var data = Json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                        if (!Put(data)) { rejects.Add(file); continue; }
                        consumed.Add(file);
                    }
                    catch (ArgumentException) { rejects.Add(file); }
                    catch (InvalidOperationException) { rejects.Add(file); }
                    catch (FileNotFoundException) { }
                }
                Execute("COMMIT;");
            }
            catch
            {
                Execute("ROLLBACK;");
                throw;
            }
            foreach (var file in consumed)
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var file in rejects)
            {
                try { File.Move(file, file + ".invalid"); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return consumed.Count;
        }

        internal bool Put(Dictionary<string, object> data)
        {
            string name = Text(data, "event"), thread = Text(data, "thread"), utc = Text(data, "utc");
            DateTimeOffset when;
            if (Number(data, "v") != 1 || string.IsNullOrEmpty(name) || string.IsNullOrEmpty(thread) ||
                !DateTimeOffset.TryParseExact(utc, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
                return false;
            string attempt = AttemptKey(data);
            var key = attempt == null ? name + "|" + thread + "|" + utc : name + "|" + attempt;
            Execute("INSERT OR IGNORE INTO telemetry(id,utc,record) VALUES(" + Sql(key) + "," +
                Sql(when.UtcDateTime.ToString("o")) + "," + Sql(Json.Serialize(data)) + ");");
            return true;
        }

        private static string AttemptKey(Dictionary<string, object> data)
        {
            var req = Text(data, "request");
            var turn = Text(data, "turn");
            var attempt = Number(data, "attempt");
            if (string.IsNullOrEmpty(req) || string.IsNullOrEmpty(turn) || !attempt.HasValue) return null;
            return Text(data, "thread") + "|" + turn + "|" + req + "|" + attempt.Value;
        }

        // telemetry is append-only. A late Post replaces its Pre-only view without
        // re-parsing or repricing the entire ledger during every desktop tick.
        private long lastRow;
        private Prices loadedPrices;
        private readonly Dictionary<string,UsageAttempt> attemptCache=new Dictionary<string,UsageAttempt>();
        internal List<UsageAttempt> Attempts(Prices prices)
        {
            if(loadedPrices!=prices){attemptCache.Clear();lastRow=0;loadedPrices=prices;}
            long through=lastRow;
            Execute("SELECT rowid,record FROM telemetry WHERE rowid>"+lastRow.ToString(CultureInfo.InvariantCulture)+" ORDER BY rowid;",
                delegate(IntPtr state,int columns,IntPtr values,IntPtr names){
                through=IntField(values,0);
                var data=Json.DeserializeObject(Field(values,1)) as Dictionary<string,object>;
                var name=Text(data,"event");
                if(name!="PreModelRequest" && name!="PostModelRequest")return 0;
                var key=AttemptKey(data);
                if(key==null)return 0;
                UsageAttempt old;
                if(!attemptCache.TryGetValue(key,out old))old=new UsageAttempt();
                var item=new UsageAttempt{Pre=name=="PreModelRequest"?data:old.Pre,Post=name=="PostModelRequest"?data:old.Post};
                item.Price=prices.Cost(item);
                attemptCache[key]=item;
                return 0;
            });
            lastRow=through;
            return attemptCache.Values.OrderByDescending(item=>item.Time).ToList();
        }

        internal Dictionary<string, object> RecentConversation()
        {
            Dictionary<string, object> latest = null;
            Execute("SELECT record FROM telemetry " +
                "WHERE id LIKE 'ConversationBound|%' OR id LIKE 'UserPromptSubmit|%' " +
                "ORDER BY utc DESC LIMIT 1;", delegate(IntPtr state, int columns, IntPtr values, IntPtr names) {
                latest = Json.DeserializeObject(ReadUtf8(Marshal.ReadIntPtr(values))) as Dictionary<string, object>;
                return 0;
            });
            return latest;
        }
    }

    internal sealed class UsageAttempt
    {
        internal Dictionary<string, object> Pre, Post;
        internal decimal? Price;
        internal bool Uncertain,TimingChecked;
        internal ResponseTiming Timing;
        internal long Written { get { return Ledger.Number(Post,"cacheWrite")??0; } }
        internal long? Ordinary { get { return Input-Cached-Written; } }
        internal bool ValidSplit { get { return Ordinary>=0 && Cached>=0 && Written>=0 && Output>=0; } }
        internal decimal NetSaved;
        internal decimal InputPrice, CachedPrice, OutputPrice, WritePrice, Saved;
        internal string Turn { get { return Ledger.Text(Post ?? Pre,"turn"); } }
        internal string Response { get { return Ledger.Text(Post ?? Pre,"response"); } }
        internal string Origin { get { return Ledger.Text(Post ?? Pre,"origin") ?? "实时钩子"; } }
        internal string Effort { get { return Ledger.Text(Post ?? Pre,"effort") ?? "未知"; } }
        internal string Reason = "缺少用量";
        internal string Basis, Problem;
        internal string Issue { get { return Uncertain?"疑似重复":Price.HasValue?null:Problem??Reason; } }
        internal string Band = "";
        internal string PriceLabel { get { return Price.HasValue ? "$"+Price.Value.ToString("0.0000##",CultureInfo.InvariantCulture) : Running ? "进行中" : Reason; } }
        internal string Project { get { return Ledger.Text(Post ?? Pre, "project") ?? "未知项目"; } }
        internal string Thread { get { return Ledger.Text(Post ?? Pre, "thread"); } }
        internal string Session { get { return Ledger.Text(Post ?? Pre, "session"); } }
        internal string Model { get { return Ledger.Text(Post ?? Pre, "model") ?? "未知模型"; } }
        internal string Agent { get { return Ledger.Text(Post ?? Pre, "agent") == null ? "主代理" : "子代理"; } }
        internal string Tier { get { return Ledger.Text(Post ?? Pre, "tier"); } }
        internal long? Input { get { return Ledger.Number(Post, "input"); } }
        internal long? Cached { get { return Ledger.Number(Post, "cached"); } }
        internal long? Output { get { return Ledger.Number(Post, "output"); } }
        internal long? Total { get { return Uncertain?null:Input.HasValue && Output.HasValue ? Input + Output : Ledger.Number(Post, "total"); } }
        internal long? Reasoning { get { return Ledger.Number(Post, "reasoning"); } }
        private DateTimeOffset? time;
        internal DateTimeOffset Time { get { if (!time.HasValue) time=DateTimeOffset.ParseExact(Ledger.Text(Post ?? Pre, "utc"), "o", CultureInfo.InvariantCulture); return time.Value; } }
        internal double? Duration
        {
            get
            {
                if (Pre == null || Post == null) return null;
                var start = Ledger.Number(Pre, "tick");
                var end = Ledger.Number(Post, "tick");
                var freq = Ledger.Number(Pre, "frequency");
                if (freq > 0 && freq == Ledger.Number(Post, "frequency") && end >= start && start.HasValue && end.HasValue)
                {
                    double elapsed = (double)(end.Value - start.Value) / freq.Value;
                    if (elapsed <= 21600) return elapsed;
                }
                return null;
            }
        }
        internal bool Running { get { return Post == null && DateTimeOffset.UtcNow - Time < TimeSpan.FromMinutes(10); } }
        internal string Status
        {
            get
            {
                if (Post == null) return Running ? "请求中" : "状态未知";
                switch (Ledger.Text(Post, "status"))
                {
                    case "completed": return "完成";
                    case "failed": return "失败";
                    case "cancelled": return "取消";
                    default: return "状态未知";
                }
            }
        }
    }

    internal sealed partial class Prices
    {
        private readonly Dictionary<string, object> models;
        internal readonly string AsOf;
        private readonly long longThreshold;
        internal Prices(string path)
        {
            var root = Ledger.Json.DeserializeObject(File.ReadAllText(path)) as Dictionary<string, object>;
            models = Ledger.Get(root, "models") as Dictionary<string, object>;
            if (models == null) throw new InvalidDataException("价格表格式异常");
            AsOf = Ledger.Text(root, "as_of");
            longThreshold = Ledger.Number(root, "long_context_threshold") ?? 272000;
        }
        private static decimal? Rate(Dictionary<string, object> p, string field)
        {
            object value = Ledger.Get(p, field);
            if (value == null) return null;
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        private decimal? Calculate(UsageAttempt item,RateRule rule,bool flat)
        {
            if (!item.Input.HasValue || !item.Output.HasValue || !item.Cached.HasValue || item.Cached > item.Input) return null;
            long write = item.Written;
            if(!item.ValidSplit) return null;
            if (item.Cached + write > item.Input) return null;
            item.Reason = "缺少单价";
            var rates = Ledger.Get(models, rule==null||flat?item.Model:rule.Alias) as Dictionary<string, object>;
            string tier = item.Tier ?? "standard";
            if (tier == "priority") tier = "fast";
            if (tier == "default" || tier == "auto") tier = "standard";
            item.Band = (item.Tier == null ? "默认标准档" : tier);
            var band = Ledger.Get(rates, tier) as Dictionary<string, object>;
            if(flat){item.Band="自定义统一档";band=rule.Rates();}
            else if (item.Input > longThreshold && object.Equals(Ledger.Get(rates, "long_context"), true))
            {
                item.Band += " · 长上下文";
                band = Ledger.Get(band, "long") as Dictionary<string, object>;
            }
            var inputRate = Rate(band, "input"); var outputRate = Rate(band, "output");
            var cachedRate = Rate(band, "cached_input"); var writeRate = Rate(band, "cache_write");
            if(rule!=null)
            {
                inputRate*=rule.Factor;outputRate*=rule.Factor;cachedRate*=rule.Factor;writeRate*=rule.Factor;
            }
            item.Problem=rates==null && !flat?"模型未收录":band==null?"缺少档位价格":
                inputRate==null?"缺普通输入价":outputRate==null?"缺输出价":
                item.Cached>0 && cachedRate==null?"缺缓存读取价":write>0 && writeRate==null?"缺缓存写入价":null;
            if(item.Problem!=null)return null;
            item.InputPrice=(item.Input.Value-item.Cached.Value-write)*inputRate.Value/1000000m;
            item.CachedPrice=item.Cached.Value*(cachedRate??0)/1000000m;
            item.OutputPrice=item.Output.Value*outputRate.Value/1000000m;
            item.WritePrice=write*(writeRate??0)/1000000m;
            item.Saved=item.Cached.Value*inputRate.Value/1000000m-item.CachedPrice;
            item.NetSaved=item.Saved+write*inputRate.Value/1000000m-item.WritePrice;
            item.Reason=null;
            return item.InputPrice+item.CachedPrice+item.OutputPrice+item.WritePrice;
        }
    }
}
