using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal static class LocalTitleIndex
    {
        [ThreadStatic] private static string cachedNames;
        [ThreadStatic] private static long cachedLength, cachedWrite;
        [ThreadStatic] private static Dictionary<string,string> cachedLabels;
        private static Dictionary<string,string> Labels(string names)
        {
            var info=new FileInfo(names);
            long length=info.Length,stamp=info.LastWriteTimeUtc.Ticks;
            if(cachedLabels!=null && cachedNames==names && length==cachedLength && stamp==cachedWrite)return cachedLabels;
            var parsed=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            var json=new JavaScriptSerializer{MaxJsonLength=65536,RecursionLimit=12};
            using(var file=File.Open(names,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            using(var reader=new StreamReader(file,new UTF8Encoding(false,true),true))
            {
                string line;
                while((line=reader.ReadLine())!=null)
                {
                    if(line.Length==0)continue;
                    var row=json.DeserializeObject(line) as Dictionary<string,object>;
                    string key=ConversationFocus.NormalizeThreadId(Ledger.Text(row,"id"));
                    if(key!=null)parsed[key]=DesktopConversationTitle.Normalize(Ledger.Text(row,"thread_name"));
                }
            }
            info.Refresh();
            if(info.Length!=length || info.LastWriteTimeUtc.Ticks!=stamp)throw new IOException("标题索引正在更新");
            cachedLabels=parsed;cachedLength=length;cachedWrite=stamp;cachedNames=names;
            return parsed;
        }

        // Desktop can rename a conversation without changing threads.title.
        // The last desktop label wins for each ID. Never pick the newest of two matches.
        internal static string Resolve(string names, string database, string title, out long? total, out string reason,string hint=null)
        {
            total = null;
            reason = "index-unavailable";
            if (!File.Exists(names) || !File.Exists(database) || string.IsNullOrWhiteSpace(title)) return null;
            var labels=Labels(names);
            string id=ConversationFocus.NormalizeThreadId(hint);
            if(id!=null)
            {
                string known;
                bool matches=labels.TryGetValue(id,out known)?known==title:Read(database,"SELECT id FROM threads WHERE title=?1 COLLATE BINARY",title).Contains(id);
                if(!matches){reason="no-match";return null;}
            }
            else
            {
            foreach (var pair in labels)
            {
                if (!string.Equals(pair.Value, title, StringComparison.Ordinal)) continue;
                if (id != null) { reason = "ambiguous"; return null; }
                id = pair.Key;
            }
            // Also check unnamed threads. A stale SQL title on a renamed ID is ignored.
            foreach (string candidate in Read(database, "SELECT id FROM threads WHERE title=?1 COLLATE BINARY", title))
            {
                if (labels.ContainsKey(candidate)) continue;
                if (id != null) { reason = "ambiguous"; return null; }
                id = candidate;
            }
            if (id == null) { reason = "no-match"; return null; }
            }
            var values = Read(database, "SELECT CAST(tokens_used AS TEXT) FROM threads WHERE id=?1", id);
            if (values.Count != 1) { reason = "missing-id"; return null; }
            long value;
            if (long.TryParse(values[0], out value) && value > 0) total = value;
            reason = labels.ContainsKey(id) ? "desktop" : "state";
            return id;
        }

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] query, int size, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr statement, int parameter, byte[] value, int count, IntPtr destroy);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr statement);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr statement, int column);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr statement);

        private static List<string> Read(string index, string sql, string parameter)
        {

            IntPtr db, statement = IntPtr.Zero;
            int code = sqlite3_open_v2(Encoding.UTF8.GetBytes(index + "\0"), out db, 1, IntPtr.Zero);
            try
            {
                if (code != 0) throw new IOException();
                var query = Encoding.UTF8.GetBytes(sql);
                if (sqlite3_prepare_v2(db, query, query.Length, out statement, IntPtr.Zero) != 0) throw new IOException();
                var value = Encoding.UTF8.GetBytes(parameter);
                if (sqlite3_bind_text(statement, 1, value, value.Length, new IntPtr(-1)) != 0) throw new IOException();
                var ids = new List<string>(2);
                while ((code = sqlite3_step(statement)) == 100)
                {
                    var length = sqlite3_column_bytes(statement, 0);
                    if (length > 36 || ids.Count >= 256) throw new InvalidDataException();
                    var bytes = new byte[length];
                    if (length > 0) Marshal.Copy(sqlite3_column_text(statement, 0), bytes, 0, length);
                    var id = Encoding.UTF8.GetString(bytes);
                    if (sql.StartsWith("SELECT id") && ConversationFocus.NormalizeThreadId(id) == null) throw new InvalidDataException();
                    ids.Add(id);
                }
                if (code != 101) throw new IOException();
                return ids;
            }
            finally
            {
                if (statement != IntPtr.Zero) sqlite3_finalize(statement);
                if (db != IntPtr.Zero) sqlite3_close(db);
            }
        }
    }
}
