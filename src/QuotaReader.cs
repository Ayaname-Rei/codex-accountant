using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexUsageMonitor
{
    internal static class QuotaReader
    {
        internal static string FindEngine()
        {
            foreach (var process in Process.GetProcessesByName("codex"))
            using (process)
            {
                try
                {
                    string file = process.MainModule.FileName;
                    const string prefix = @"C:\Program Files\WindowsApps\OpenAI.Codex_";
                    if (file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        file.EndsWith(@"_2p2nqsd0c76g0\app\resources\codex.exe", StringComparison.OrdinalIgnoreCase))
                        return file;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            return null;
        }

        internal static void Refresh(string home)
        {
            var summary = new Dictionary<string, object> { { "at", DateTime.UtcNow.ToString("o") } };
            try
            {
                var path = FindEngine();
                if (path == null) throw new InvalidOperationException();
                using (var server = new Process { StartInfo = new ProcessStartInfo(path, "app-server --listen stdio://") {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    CreateNoWindow = true, WorkingDirectory = home
                } })
                {
                    var clock = Stopwatch.StartNew();
                    server.Start();
                    server.ErrorDataReceived += (sender, evt) => { };
                    server.BeginErrorReadLine();
                    try
                    {
                        Send(server, "{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex-usage-monitor\",\"version\":\"0.1\"},\"capabilities\":{\"explicitGatewayOauth\":true}}}");
                        Receive(server, clock, 1);
                        Send(server, "{\"method\":\"initialized\"}");
                        Send(server, "{\"id\":2,\"method\":\"account/rateLimits/read\"}");
                        var result = Receive(server, clock, 2);
                        var caps = Ledger.Get(result, "rateLimits") as Dictionary<string, object>;
                        if (caps == null) throw new InvalidDataException();
                        var windows = new List<Dictionary<string, object>>();
                        foreach (var key in new[] { "primary", "secondary" })
                        {
                            var win = Ledger.Get(caps, key) as Dictionary<string, object>;
                            var used = Ledger.Get(win, "usedPercent");
                            if (used == null) continue;
                            double value = Convert.ToDouble(used, CultureInfo.InvariantCulture);
                            if (value < 0 || value > 100) continue;
                            windows.Add(new Dictionary<string, object> {
                                { "used", value }, { "minutes", Ledger.Number(win, "windowDurationMins") },
                                { "reset", Ledger.Number(win, "resetsAt") }
                            });
                        }
                        if (windows.Count == 0) throw new InvalidDataException();
                        summary["windows"] = windows;
                    }
                    finally
                    {
                        server.StandardInput.Close();
                        if (!server.WaitForExit(750)) server.Kill();
                    }
                }
            }
            catch (Exception) { summary["unavailable"] = true; }
            if (summary.ContainsKey("unavailable") && File.Exists(Path.Combine(home, "quota.json")))
            {
                File.WriteAllText(Path.Combine(home, "quota-refresh-error.txt"), DateTime.UtcNow.ToString("o"));
                return;
            }
            var file = Path.Combine(home, "quota.json");
            var temp = file + ".pending";
            File.WriteAllText(temp, Ledger.Json.Serialize(summary));
            if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
        }

        private static void Send(Process server, string line)
        {
            server.StandardInput.WriteLine(line);
            server.StandardInput.Flush();
        }

        private static Dictionary<string, object> Receive(Process server, Stopwatch clock, int id)
        {
            while (clock.ElapsedMilliseconds < 10000)
            {
                var read = server.StandardOutput.ReadLineAsync();
                if (!read.Wait(Math.Max(1, 10000 - (int)clock.ElapsedMilliseconds)) || read.Result == null) break;
                if (read.Result.Length > 262144) continue;
                var data = Ledger.Json.DeserializeObject(read.Result) as Dictionary<string, object>;
                if (Ledger.Number(data, "id") != id) continue;
                var result = Ledger.Get(data, "result") as Dictionary<string, object>;
                if (result == null) throw new InvalidDataException();
                return result;
            }
            throw new TimeoutException();
        }

        internal static FrameworkElement View(string home)
        {
            var panel = new StackPanel();
            var text = Monitor.Brush("#A3AEC1");
            string file = Path.Combine(home, "quota.json");
            try
            {
                var snapshot = File.Exists(file) && new FileInfo(file).Length < 8192
                    ? Ledger.Json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object> : null;
                var rows = Ledger.Get(snapshot, "windows") as object[];
                DateTimeOffset stamp;
                if (rows != null && DateTimeOffset.TryParseExact(Ledger.Text(snapshot, "at"), "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp))
                {
                    bool stale = DateTimeOffset.UtcNow - stamp > TimeSpan.FromMinutes(5);
                    panel.Children.Add(Monitor.Text((stale ? "已过期 · " : "已更新 · ") + stamp.ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture), 12, text));
                    foreach (var raw in rows)
                    {
                        var row = raw as Dictionary<string, object>;
                        var minutes = Ledger.Number(row, "minutes");
                        var reset = Ledger.Number(row, "reset");
                        var used = Convert.ToDouble(Ledger.Get(row, "used"), CultureInfo.InvariantCulture);
                        string label = minutes == 300 ? "5 小时" : minutes == 10080 ? "每周" : (minutes.HasValue ? minutes.Value + " 分钟" : "额度窗口");
                        string until = reset.HasValue && reset.Value > 0 && reset.Value < 4102444800L
                            ? "  ·  重置 " + DateTimeOffset.FromUnixTimeSeconds(reset.Value).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "";
                        var caption = Monitor.Text(label + "  ·  剩余 " + (100 - used).ToString("0.#", CultureInfo.InvariantCulture) + "%" + until, 12, text);
                        caption.Margin=new Thickness(0,6,0,4);
                        panel.Children.Add(caption);
                        panel.Children.Add(new ProgressBar { Value=100-used, Maximum=100, Height=5, Background=Monitor.Brush("#303847"),
                            Foreground=Monitor.Brush(used>=90 ? "#FFCA89" : "#6DDFCB") });
                    }
                    if (File.Exists(Path.Combine(home, "quota-refresh-error.txt")) &&
                        File.GetLastWriteTimeUtc(Path.Combine(home, "quota-refresh-error.txt")) > stamp.UtcDateTime)
                        panel.Children.Add(Monitor.Text("最近刷新失败，显示上次快照。", 12, text));
                    return panel;
                }
                if (snapshot != null) return Monitor.Text("当前额度不可用，可重试刷新。", 13, text);
            }
            catch (Exception) { }
            return new TextBlock { Text="尚未获取额度。点击“刷新额度”查看剩余比例和重置时间。", FontSize=13,TextWrapping=TextWrapping.Wrap,Foreground=text,Margin=new Thickness(0,12,0,0) };
        }
    }
}
