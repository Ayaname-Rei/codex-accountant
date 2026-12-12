using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Security;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    internal sealed partial class Monitor
    {
        private FrameworkElement ExportButtons(IEnumerable<HistoryThread> source,bool detail)
        {
            var bar=Horizontal();
            var notice=Truncated("",11,Mint);
            notice.MaxWidth=124;
            bar.Children.Add(notice);
            foreach(string kind in new[]{"CSV","Excel","HTML"})
            {
                var b=Action(kind,false);
                b.Padding=new Thickness(8,3,8,3);
                b.Margin=new Thickness(5,0,0,0);
                b.ToolTip="导出"+(detail?"当前对话明细":"筛选的对话汇总")+"到本机 Data / Exports";
                b.IsEnabled=source.Any();
                b.Click+=(s,e)=>{
                    try
                    {
                        string saved=Export(source,detail,kind);
                        notice.Text="已保存 · 打开目录";
                        notice.ToolTip=saved;
                        notice.Cursor=System.Windows.Input.Cursors.Hand;
                        notice.Tag=Path.GetDirectoryName(saved);
                        exportNotice="已保存到 "+saved;
                    }
                    catch(Exception){notice.Text="保存失败";notice.Foreground=Warm;}
                };
                bar.Children.Add(b);
            }
            notice.MouseLeftButtonUp+=(s,e)=>{
                if(notice.Tag==null)return;
                try {System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo((string)notice.Tag){UseShellExecute=true});}
                catch(Exception){notice.Text="无法打开目录";}
            };
            return bar;
        }
        private static IEnumerable<object[]> Report(IEnumerable<HistoryThread> source,bool detail)
        {
            if(detail)yield return new object[]{"对话","对话 ID","时间 UTC+08","轮次","模型","代理","状态","输入","缓存读取","缓存写入","输出","推理","Token","API 估值 USD","未缓存输入 USD","缓存读取 USD","缓存写入 USD","输出 USD","档位","强度","耗时(秒)","来源","响应 ID","备注"};
            else yield return new object[]{"对话","对话 ID","项目","创建 UTC+08","更新 UTC+08","已归档","累计 Token","有明细 Token","已计价 Token","请求数","API 估值 USD","覆盖情况","关联子代理 USD（单列）"};
            foreach(var b in source)
            {
                if(!detail)
                {
                    yield return new object[]{b.Title,b.Id,b.Project,b.Date(b.Created),b.Date(b.Updated),b.Archived?"是":"否",b.Total>0?(long?)b.Total:null,
                        Sum(b.Rows,r=>r.Total),b.Priced,b.Rows.Count==0?(int?)null:b.Rows.Count,b.Fee,b.Coverage,Estimate(b.Children)};
                    continue;
                }
                foreach(var r in b.Rows.Concat(b.Children).OrderByDescending(x=>x.Time))
                {
                    bool paid=r.Price.HasValue;
                    yield return new object[]{b.Title,r.Thread,r.Time.ToOffset(DisplayZone).ToString("yyyy-MM-dd HH:mm:ss",Format),r.Turn,r.Model,r.Agent,r.Status,
                        r.Input,r.Cached,Ledger.Number(r.Post,"cacheWrite"),r.Output,r.Reasoning,r.Total,r.Price,
                        paid?(decimal?)r.InputPrice:null,paid?(decimal?)r.CachedPrice:null,paid?(decimal?)r.WritePrice:null,paid?(decimal?)r.OutputPrice:null,
                        r.Band,r.Effort,r.Duration,r.Origin,r.Response,r.Thread!=b.Id?"关联子代理，单列":r.Reason};
                }
            }
        }
        private static string Esc(string s) {return SecurityElement.Escape(new string(s.Where(c=>c>=32 || c=='\n').ToArray()));}
        private static string Csv(object v)
        {
            var s=Convert.ToString(v,Format);
            if(v is string && s.TrimStart().Length>0 && "=+-@".Contains(s.TrimStart()[0]))s="'"+s;
            return "\""+s.Replace("\"","\"\"")+"\"";
        }
        private static void Part(ZipArchive zip,string name,string xml)
        {
            using(var w=new StreamWriter(zip.CreateEntry(name).Open(),new UTF8Encoding(false)))w.Write(xml);
        }
        private static void Workbook(Stream file,IEnumerable<object[]> rows)
        {
            const string ns="http://schemas.openxmlformats.org/";
            const string rel=ns+"officeDocument/2006/relationships";
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
            {
                Part(zip,"[Content_Types].xml","<Types xmlns='"+ns+"package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>");
                string links="<Relationships xmlns='"+ns+"package/2006/relationships'><Relationship Id='rId1' Type='"+rel+"/";
                Part(zip,"_rels/.rels",links+"officeDocument' Target='xl/workbook.xml'/></Relationships>");
                Part(zip,"xl/_rels/workbook.xml.rels",links+"worksheet' Target='worksheets/sheet1.xml'/></Relationships>");
                string schema=ns+"spreadsheetml/2006/main";
                Part(zip,"xl/workbook.xml","<workbook xmlns='"+schema+"' xmlns:r='"+rel+"'><sheets><sheet name='API 估值' sheetId='1' r:id='rId1'/></sheets></workbook>");
                using(var output=new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open(),new UTF8Encoding(false)))
                {
                    output.Write("<worksheet xmlns='"+schema+"'><sheetViews><sheetView workbookViewId='0'><pane ySplit='1' topLeftCell='A2' activePane='bottomLeft' state='frozen'/></sheetView></sheetViews><cols><col min='1' max='2' width='40' customWidth='1'/><col min='3' max='24' width='22' customWidth='1'/></cols><sheetData>");
                    foreach(var row in rows)
                    {
                        output.Write("<row>");
                        foreach(var value in row)output.Write(value==null?"<c/>":value is string?"<c t='inlineStr'><is><t>"+Esc((string)value)+"</t></is></c>":"<c><v>"+Convert.ToString(value,Format)+"</v></c>");
                        output.Write("</row>");
                    }
                    output.Write("</sheetData></worksheet>");
                }
            }
        }
        private string Export(IEnumerable<HistoryThread> source,bool detail,string kind)
        {
            string directory=Path.Combine(home,"Exports");
            Directory.CreateDirectory(directory);
            string path=Path.Combine(directory,(detail?"requests-":"history-")+DateTimeOffset.UtcNow.ToOffset(DisplayZone).ToString("yyyyMMdd-HHmmss-fff",Format)+"."+(kind=="Excel"?"xlsx":kind.ToLowerInvariant()));
            var rows=Report(source,detail);
            using(var file=File.Open(path,FileMode.CreateNew,FileAccess.Write))
            {
                if(kind=="Excel")Workbook(file,rows);
                else using(var output=new StreamWriter(file,new UTF8Encoding(true)))
                {
                    if(kind=="CSV")foreach(var row in rows)output.WriteLine(string.Join(",",row.Select(Csv)));
                    else
                    {
                        output.Write("<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>Codex 用量监控</title><style>body{background:#101318;color:#edf3ff;font:14px system-ui;margin:32px}table{border-collapse:collapse;white-space:nowrap}td,th{padding:12px;border-bottom:1px solid #324158;text-align:right}th{background:#20314e;color:#95e6da;position:sticky;top:0}tr:hover{background:#1c2a41}td:first-child{text-align:left;max-width:340px;overflow:hidden;text-overflow:ellipsis}</style><h1>Codex · "+(detail?"调用明细":"历史对话")+"</h1><p>API 价格估算，未计价项留空。子代理单列。价格快照 "+Esc(prices.AsOf)+"</p><table>");
                        string tag="th";
                        foreach(var row in rows)
                        {
                            output.Write("<tr>");
                            foreach(var v in row)output.Write("<"+tag+">"+Esc(Convert.ToString(v,Format))+"</"+tag+">");
                            output.Write("</tr>");tag="td";
                        }
                        output.Write("</table></html>");
                    }
                }
            }
            return path;
        }
    }
}
