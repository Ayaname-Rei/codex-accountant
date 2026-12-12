using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CodexUsageMonitor
{
    internal sealed class LocalConversationDirectory : IDisposable
    {
        private Process server;
        private int sequence;
        private readonly string directory;
        private string indexPath;
        private string desktopIndexPath;
        internal string Diagnostic { get; private set; }

        internal LocalConversationDirectory(string directory) { this.directory = directory; }

        internal long? Tokens { get; private set; }

        internal string Find(string title,string hint=null)
        {
            Tokens = null;
            if (title == null) { Diagnostic = "title-unavailable"; return null; }
            try
            {
                if (indexPath == null)
                {
                    string config = Path.Combine(directory, "index-root.txt");
                    if (File.Exists(config)) SetHome(File.ReadAllText(config).Trim());
                    else { EnsureServer(); Dispose(); }
                }
                string reason;
                long? total;
                string id = LocalTitleIndex.Resolve(desktopIndexPath, indexPath, title, out total, out reason,hint);
                Tokens = total;
                Diagnostic = reason;
                return id;
            }
            catch (Exception error)
            {
                Diagnostic = "lookup-" + error.GetType().Name;
                Dispose();
                return null;
            }
        }

        internal string IndexHome()
        {
            string config=Path.Combine(directory,"index-root.txt");
            if(File.Exists(config)) SetHome(File.ReadAllText(config).Trim());
            else if(indexPath==null) { EnsureServer(); Dispose(); }
            return Path.GetDirectoryName(indexPath);
        }
        private void SetHome(string home)
        {
            if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home)) throw new InvalidDataException();
            desktopIndexPath = Path.Combine(home, "session_index.jsonl");
            indexPath = Path.Combine(home, "state_5.sqlite");
        }

        internal string OfficialBill(string id)
        {
            if(ConversationFocus.NormalizeThreadId(id)==null)return "缺少对话 ID";
            EnsureServer();
            var result=Request("account/usage/read",new Dictionary<string,object>{{"threadId",id}});
            var bill=Ledger.Get(result,"threadUsage") as Dictionary<string,object>;
            if(Ledger.Text(bill,"threadId")!=id)return "账户未返回该对话的费用";
            var usd=Ledger.Number(bill,"nativeUsageUsdMicros");
            var estimate=Ledger.Number(bill,"estimatedUsageUsdMicros");
            var credits=Ledger.Number(bill,"estimatedUsageCreditsMicros");
            if(usd.HasValue)return "官方美元用量 US$"+(usd.Value/1000000m).ToString("0.00####",System.Globalization.CultureInfo.InvariantCulture);
            if(estimate.HasValue)return "官方估算 US$"+(estimate.Value/1000000m).ToString("0.00####",System.Globalization.CultureInfo.InvariantCulture);
            return credits.HasValue?"官方估算积分 "+(credits.Value/1000000m).ToString("0.00####",System.Globalization.CultureInfo.InvariantCulture):"无官方金额";
        }
        private void EnsureServer()
        {
            if (server != null && !server.HasExited) return;
            Dispose();
            string engine = QuotaReader.FindEngine();
            if (engine == null) throw new InvalidOperationException();
            server = new Process { StartInfo = new ProcessStartInfo(engine, "app-server --listen stdio://") {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = directory,
                StandardOutputEncoding = Encoding.UTF8
            } };
            server.Start();
            server.BeginErrorReadLine();
            var bootstrap = Request("initialize", new Dictionary<string, object> {
                { "clientInfo", new { name = "codex-usage-monitor-metadata", version = "0.3" } },
                { "capabilities", new { explicitGatewayOauth = true } }
            });
            SetHome(Ledger.Text(bootstrap, "codexHome"));
            Send("{\"method\":\"initialized\"}");
        }

        private Dictionary<string, object> Request(string method, Dictionary<string, object> parameters)
        {
            int id = ++sequence;
            Send(Ledger.Json.Serialize(new Dictionary<string, object> { { "method", method }, { "id", id }, { "params", parameters } }));
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 8000)
            {
                var next = server.StandardOutput.ReadLineAsync();
                if (!next.Wait(Math.Max(1, 8000 - (int)elapsed.ElapsedMilliseconds)) || next.Result == null) break;
                if (next.Result.Length > 1048576) break;
                var obj = Ledger.Json.DeserializeObject(next.Result) as Dictionary<string, object>;
                if (Ledger.Number(obj, "id") != id) continue;
                var result = Ledger.Get(obj, "result") as Dictionary<string, object>;
                if (result == null) break;
                return result;
            }
            throw new IOException("Local metadata unavailable.");
        }

        private void Send(string payload)
        {
            // Serialize non-ASCII labels as JSON escapes so the redirected Windows
            // input code page cannot change a conversation name during lookup.
            var safe = new StringBuilder(payload.Length);
            foreach (char ch in payload)
                if (ch <= 127) safe.Append(ch);
                else safe.Append("\\u").Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            server.StandardInput.WriteLine(safe.ToString());
            server.StandardInput.Flush();
        }

        public void Dispose()
        {
            var active = server;
            server = null;
            if (active == null) return;
            try
            {
                active.StandardInput.Close();
                if (!active.WaitForExit(500)) active.Kill();
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            finally { active.Dispose(); }
        }
    }
}
