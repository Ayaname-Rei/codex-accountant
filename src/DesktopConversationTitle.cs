using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;

namespace CodexUsageMonitor
{
    internal static class DesktopConversationTitle
    {
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);

        private sealed class Node
        {
            internal AutomationElement Element;
            internal bool InsideHeader;
            internal double HeaderLeft;
        }

        internal static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 240) return null;
            return Regex.Replace(value.Normalize(NormalizationForm.FormC).Trim(), @"\s+", " ");
        }

        internal static string Read(IntPtr window,out string hint)
        {
            hint=null;
            if (window == IntPtr.Zero || !WindowAnchor.IsCodexWindow(window)) return null;
            var originalDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                var root = AutomationElement.FromHandle(window);
                if (root == null) return null;
                Rect windowBox = root.Current.BoundingRectangle;
                uint dpi = GetDpiForWindow(window);
                if (windowBox.IsEmpty || dpi == 0) return null;
                double scale = dpi / 96d;
                var links=new HashSet<string>();
                var candidates = new HashSet<string>(StringComparer.Ordinal);
                var queue = new Queue<Node>();
                queue.Enqueue(new Node { Element = root });
                var walker = TreeWalker.RawViewWalker;
                int count = 0;
                while (queue.Count != 0 && count++ < 600)
                {
                    var node = queue.Dequeue();
                    var info = node.Element.Current;
                    Rect box = info.BoundingRectangle;
                    var type = info.ControlType;
                    if (type == ControlType.Edit || (!box.IsEmpty && box.Top > windowBox.Top + 105 * scale)) continue;
                    bool header = node.InsideHeader;
                    double left = node.HeaderLeft;
                    double y = box.IsEmpty ? double.PositiveInfinity : (box.Top - windowBox.Top) / scale;
                    if (!header && type == ControlType.Group && !box.IsEmpty &&
                        y >= 30 && y <= 68 && box.Height >= 36 * scale && box.Height <= 82 * scale &&
                        box.Width >= 275 * scale && windowBox.Right - box.Right <= 12 * scale)
                    {
                        header = true;
                        left = box.Left;
                    }
                    if (header && type == ControlType.Button && !box.IsEmpty && !info.IsOffscreen &&
                        y >= 42 && y <= 79 && box.Height >= 22 * scale && box.Height <= 44 * scale &&
                        box.Width >= 34 * scale && box.Left >= left + 7 * scale && box.Left <= left + 39 * scale)
                    {
                        string label = Normalize(info.Name);
                        if (label != null)
                        {
                            candidates.Add(label);
                            var id=ConversationFocus.ThreadIdFromLink(info.AutomationId)??ConversationFocus.NormalizeThreadId(info.AutomationId);
                            if(id!=null)links.Add(id);
                        }
                        // The button label already represents the title. Do not descend into it.
                        continue;
                    }
                    for (var child = walker.GetFirstChild(node.Element); child != null && queue.Count < 600; child = walker.GetNextSibling(child))
                        queue.Enqueue(new Node { Element = child, InsideHeader = header, HeaderLeft = left });
                }
                if (candidates.Count != 1) return null;
                foreach (var title in candidates)
                {
                    switch (title)
                    {
                        case "Codex": case "ChatGPT": case "New chat": case "New conversation":
                        case "新对话": case "新聊天": case "新建对话": case "新建聊天": return null;
                        default: if(links.Count==1)foreach(var id in links)hint=id;
                                 return title;
                    }
                }
                return null;
            }
            catch (ElementNotAvailableException) { return null; }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
            finally { if (originalDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(originalDpi); }
        }
    }
}
