using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal static class UsageHook
    {
        private const int MaxInput = 131072;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = MaxInput, RecursionLimit = 32 };
        private static readonly string[] Names = {
            "PreModelRequest", "PostModelRequest", "SessionStart", "SessionEnd",
            "SubagentStart", "SubagentStop", "Stop", "Interrupt", "UserPromptSubmit"
        };
        private const string BindPhrase = "绑定本对话的用量监控";

        private static int Main(string[] args)
        {
            long tick = Stopwatch.GetTimestamp();
            DateTime stamp = DateTime.UtcNow;
            try
            {
                if (args.Length != 2) return 0;
                string raw;
                using (var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true), true))
                    raw = ReadBounded(input);
                if (raw == null) return 0;
                var source = Json.DeserializeObject(raw) as Dictionary<string, object>;
                if (source == null) return 0;
                string name = Text(source, "hook_event_name");
                if (Array.IndexOf(Names, name) < 0) return 0;
                string thread = Text(source, "thread_id") ?? Text(source, "session_id");
                if (thread == null) return 0;
                string cwd = Value(source, "cwd") as string;
                string workspace = AllowedWorkspace(cwd, args[1]);
                bool installed = string.Equals(Path.GetFileName(args[1]), "projects.txt", StringComparison.OrdinalIgnoreCase);
                string settings = installed ? Path.GetDirectoryName(Path.GetFullPath(args[1])) : null;
                string explicitlyAllowed = settings == null ? null : Path.Combine(settings, "threads.txt");
                string observedThreads = settings == null ? null : Path.Combine(settings, "observed-threads.txt");
                string session = Text(source, "session_id");
                if (settings != null && name == "SessionStart") StartCompanion(settings);
                string prompt = name == "UserPromptSubmit" ? Value(source, "prompt") as string : null;
                Guid boundThread;
                bool binding = explicitlyAllowed != null &&
                    string.Equals(prompt == null ? null : prompt.Trim(), BindPhrase, StringComparison.Ordinal) &&
                    Guid.TryParseExact(thread, "D", out boundThread) && boundThread != Guid.Empty;
                if (workspace == null && explicitlyAllowed != null &&
                    (binding || ReadThreadBinding(explicitlyAllowed, thread) || ReadThreadBinding(observedThreads, thread) ||
                    (session != null && (ReadThreadBinding(explicitlyAllowed, session) || ReadThreadBinding(observedThreads, session)))))
                {
                    if (!string.IsNullOrWhiteSpace(cwd) && Path.IsPathRooted(cwd))
                        workspace = Path.GetFileName(Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar));
                    if (string.IsNullOrWhiteSpace(workspace)) workspace = "对话";
                }
                if (workspace == null) return 0;
                var data = new Dictionary<string, object> {
                    { "v", 1 }, { "project", workspace }, { "thread", thread },
                    { "event", name }, { "utc", stamp.ToString("o", CultureInfo.InvariantCulture) },
                    { "tick", tick }, { "frequency", Stopwatch.Frequency }
                };
                CopyId(source, data, "session_id", "session");
                CopyId(source, data, "turn_id", "turn");
                CopyId(source, data, "request_id", "request");
                CopyId(source, data, "response_id", "response");
                CopyId(source, data, "agent_id", "agent");
                CopyId(source, data, "agent_type", "agentType");
                CopyId(source, data, "model", "model");
                CopyId(source, data, "kind", "kind");
                CopyId(source, data, "status", "status");
                CopyId(source, data, "service_tier", "tier");
                CopyNumber(source, data, "attempt_number", "attempt");
                var usage = Value(source, "token_usage") as Dictionary<string, object>;
                if (usage != null)
                {
                    CopyNumber(usage, data, "input_tokens", "input");
                    CopyNumber(usage, data, "cached_input_tokens", "cached");
                    CopyNumber(usage, data, "cache_write_input_tokens", "cacheWrite");
                    CopyNumber(usage, data, "output_tokens", "output");
                    CopyNumber(usage, data, "reasoning_output_tokens", "reasoning");
                    CopyNumber(usage, data, "total_tokens", "total");
                }
                if (binding)
                {
                    WriteThreadBinding(explicitlyAllowed, thread);
                    data["event"] = "ConversationBound";
                }
                WriteEvent(args[0], data);
                if (settings != null && (binding || name == "PreModelRequest"))
                    StartCompanion(settings);
            }
            catch (Exception)
            {
                // A telemetry failure must never change the Codex turn or echo hook input.
            }
            return 0;
        }

        private static bool ReadThreadBinding(string path, string id)
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 65536) return false;
            foreach (var line in File.ReadLines(path))
                if (string.Equals(line.Trim(), id, StringComparison.Ordinal)) return true;
            return false;
        }

        private static void WriteThreadBinding(string path, string id)
        {
            if (ReadThreadBinding(path, id)) return;
            if (File.Exists(path) && new FileInfo(path).Length > 65536) return;
            File.AppendAllText(path, id + Environment.NewLine, new UTF8Encoding(false));
        }

        private static void StartCompanion(string data)
        {
            if (!DesktopRunning()) return;
            string app = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CodexUsageMonitor.exe");
            if (!File.Exists(app)) return;
            foreach (var process in Process.GetProcessesByName("CodexUsageMonitor"))
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule.FileName, app, StringComparison.OrdinalIgnoreCase)) return;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            using (var launched = Process.Start(new ProcessStartInfo(app, "--home \"" + data.TrimEnd(Path.DirectorySeparatorChar) + "\"") {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            })) { }
        }

        private static bool DesktopRunning()
        {
            foreach (var process in Process.GetProcessesByName("ChatGPT"))
            using (process)
            {
                try
                {
                    string path = process.MainModule.FileName;
                    if (path.IndexOf(@"\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0 &&
                        path.EndsWith(@"_2p2nqsd0c76g0\app\ChatGPT.exe", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (System.ComponentModel.Win32Exception) { }
                catch (InvalidOperationException) { }
            }
            return false;
        }

        private static string ReadBounded(TextReader input)
        {
            var buffer = new char[4096];
            var result = new StringBuilder();
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (result.Length + read > MaxInput) return null;
                result.Append(buffer, 0, read);
            }
            return result.ToString();
        }

        private static string AllowedWorkspace(string cwd, string scope)
        {
            if (string.IsNullOrEmpty(cwd) || !Path.IsPathRooted(cwd)) return null;
            var candidate = Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar);
            // For an isolated probe the second argument is a folder. For the installed plugin it
            // is an explicit list of workspaces chosen in the control center.
            var roots = Directory.Exists(scope) ? new[] { scope } :
                (File.Exists(scope) && new FileInfo(scope).Length < 65536 ? File.ReadAllLines(scope) : new string[0]);
            foreach (var root in roots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root)) continue;
                var path = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
                if (path.Length < 3) continue;
                if (candidate.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                    candidate.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return path.Substring(path.LastIndexOf(Path.DirectorySeparatorChar) + 1);
            }
            return null;
        }

        private static void WriteEvent(string spool, Dictionary<string, object> data)
        {
            if (!Directory.Exists(spool)) return;
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(spool, "*.evt"))
                if (++count >= 4096) return;
            string stem = Path.Combine(spool, Guid.NewGuid().ToString("N"));
            File.WriteAllText(stem + ".part", Json.Serialize(data), new UTF8Encoding(false));
            File.Move(stem + ".part", stem + ".evt");
        }

        private static object Value(Dictionary<string, object> record, string key)
        {
            object value;
            return record.TryGetValue(key, out value) ? value : null;
        }

        private static string Text(Dictionary<string, object> record, string key)
        {
            string text = Value(record, key) as string;
            if (string.IsNullOrWhiteSpace(text) || text.Length > 200) return null;
            foreach (char ch in text)
                if (!char.IsLetterOrDigit(ch) && ch != '-' && ch != '_' && ch != '.' && ch != ':') return null;
            return text;
        }

        private static void CopyId(Dictionary<string, object> source, Dictionary<string, object> data, string key, string alias)
        {
            string value = Text(source, key);
            if (value != null) data[alias] = value;
        }

        private static void CopyNumber(Dictionary<string, object> source, Dictionary<string, object> data, string key, string alias)
        {
            var raw = Value(source, key);
            if (raw is int || raw is long)
            {
                long value = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
                if (value >= 0 && value <= 100000000000L) data[alias] = value;
            }
        }
    }
}
