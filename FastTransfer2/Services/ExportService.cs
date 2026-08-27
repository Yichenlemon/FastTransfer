using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using FastTransfer.Models;

namespace FastTransfer.Services;

/// <summary>导出用的一行文件/目录条目。</summary>
public sealed class ExportRow
{
    public string Name = "";
    public string Path = "";
    public bool IsDirectory;
    public long Size;
    public DateTime Modified;
}

/// <summary>
/// 导出服务（§4.6）：把文件列表 / 文件树 / 分析汇总写成 CSV / JSON / Markdown / XLSX。
/// CSV 加 UTF-8 BOM 防中文乱码；XLSX 为真实可打开的 xlsx（首行加粗 + 自动筛选 + 汇总行）。
/// </summary>
public static class ExportService
{
    public static string Humanize(long bytes) => FileEntry.HumanizeBytes(bytes);

    #region CSV（UTF-8 BOM）

    public static void WriteCsv(string path, IEnumerable<ExportRow> rows)
    {
        // 直接用 UTF-8 带 BOM 编码，规避 Excel 打开中文乱码。
        using var sw = new StreamWriter(path, false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        sw.WriteLine("名称,路径,类型,大小,修改时间");
        foreach (var r in rows)
            sw.WriteLine(string.Join(",",
                EscapeCsv(r.Name), EscapeCsv(r.Path), r.IsDirectory ? "目录" : "文件",
                r.Size.ToString(CultureInfo.InvariantCulture), r.Modified.ToString("yyyy-MM-dd HH:mm:ss")));
    }

    private static string EscapeCsv(string v)
    {
        v = v ?? "";
        if (v.Contains(',') || v.Contains('"') || v.Contains('\n') || v.Contains('\r'))
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    #endregion

    #region JSON / Markdown

    public static void WriteJson(string path, IReadOnlyList<ExportRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append('[');
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"name\":").Append(Json(r.Name))
              .Append(",\"path\":").Append(Json(r.Path))
              .Append(",\"isDirectory\":").Append(r.IsDirectory ? "true" : "false")
              .Append(",\"size\":").Append(r.Size.ToString(CultureInfo.InvariantCulture))
              .Append(",\"modified\":").Append(Json(r.Modified.ToString("O")))
              .Append('}');
        }
        sb.Append(']');
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    private static string Json(string s)
        => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

    public static void WriteMarkdown(string path, IEnumerable<ExportRow> rows)
    {
        var sb = new StringBuilder();
        sb.Append("| 名称 | 路径 | 类型 | 大小 | 修改时间 |\n")
          .Append("|---|---|---|---|---|\n");
        foreach (var r in rows)
            sb.Append('|').Append(r.Name.Replace("|", "\\|"))
              .Append('|').Append(r.Path.Replace("|", "\\|"))
              .Append('|').Append(r.IsDirectory ? "目录" : "文件")
              .Append('|').Append(Humanize(r.Size))
              .Append('|').Append(r.Modified.ToString("yyyy-MM-dd HH:mm:ss")).Append("|\n");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    #endregion

    #region XLSX（真实可打开的最小实现）

    public static void WriteXlsx(string path, IEnumerable<ExportRow> rows, string sheetName = "文件列表")
    {
        var list = rows.ToList();
        byte[] zip = BuildXlsxZip(list, sheetName);
        File.WriteAllBytes(path, zip);
    }

    private static byte[] BuildXlsxZip(List<ExportRow> rows, string sheetName)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                "</Types>");
            WriteEntry(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                "<sheets><sheet name=\"" + Xml(sheetName) + "\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            WriteEntry(zip, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                "</Relationships>");
            // 表头加粗样式：style 1
            WriteEntry(zip, "xl/styles.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font>" +
                "<font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
                "<fills count=\"1\"><fill><patternFill patternType=\"none\"/></fill></fills>" +
                "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\"/></cellStyleXfs>" +
                "<cellXfs count=\"2\"><xf numFmtId=\"0\" fontId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" applyFont=\"1\"/></cellXfs>" +
                "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
                "</styleSheet>");
            // 数据 + 汇总行 + 自动筛选
            var sheet = new StringBuilder();
            sheet.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sheet.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
            // 行1 表头（style=1 加粗）
            sheet.Append("<row r=\"1\">");
            foreach (var (h, col) in new[] { ("名称", 1), ("路径", 2), ("类型", 3), ("大小", 4), ("修改时间", 5) })
                sheet.Append(Cell(col, 1, h, "1"));
            sheet.Append("</row>");
            int r = 2;
            long total = 0; int dirs = 0;
            foreach (var it in rows)
            {
                total += it.Size; if (it.IsDirectory) dirs++;
                sheet.Append("<row r=\"" + r + "\">")
                    .Append(Cell(1, r, it.Name, null))
                    .Append(Cell(2, r, it.Path, null))
                    .Append(Cell(3, r, it.IsDirectory ? "目录" : "文件", null))
                    .Append(Cell(4, r, it.Size.ToString(CultureInfo.InvariantCulture), null))
                    .Append(Cell(5, r, it.Modified.ToString("yyyy-MM-dd HH:mm:ss"), null))
                    .Append("</row>");
                r++;
            }
            // 汇总行
            sheet.Append("<row r=\"" + r + "\">")
                .Append(Cell(1, r, "合计: " + rows.Count() + " 项 (目录 " + dirs + ")", "1"))
                .Append(Cell(2, r, "总大小: " + Humanize(total), "1"))
                .Append("</row>");
            sheet.Append("</sheetData>");
            sheet.Append("<autoFilter ref=\"A1:E" + (r - 1) + "\"/>");
            sheet.Append("</worksheet>");
            WriteEntry(zip, "xl/worksheets/sheet1.xml", sheet.ToString());
        }
        return ms.ToArray();
    }

    private static string Cell(int col, int row, string value, string? style)
    {
        string s = style == null ? "" : " s=\"" + style + "\"";
        return "<c r=\"" + (char)('A' + col - 1) + row + "\"" + s + " t=\"inlineStr\"><is><t xml:space=\"preserve\">" + Xml(value) + "</t></is></c>";
    }

    private static string Xml(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        using var s = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    /// <summary>带功能的可视化 Excel：原数据 Sheet + 按类型/目录两个汇总 Sheet + 真实柱状图。</summary>
    public static void WriteAnalysisXlsx(string path, IEnumerable<ExportRow> rows,
        IReadOnlyList<(string Key, long Count, long Bytes)> byTop,
        IReadOnlyList<(string Key, long Count, long Bytes)> byType)
    {
        var list = rows.ToList();
        byte[] zip = BuildAnalysisZip(list, byTop, byType);
        File.WriteAllBytes(path, zip);
    }

    private static byte[] BuildAnalysisZip(List<ExportRow> rows,
        IReadOnlyList<(string Key, long Count, long Bytes)> byTop,
        IReadOnlyList<(string Key, long Count, long Bytes)> byType)
    {
        // “按目录汇总”工作表名与图表 refs 固定，无需依赖外部名称。
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet3.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                "<Override PartName=\"/xl/drawings/drawing1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>" +
                "<Override PartName=\"/xl/charts/chart1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawingml.chart+xml\"/>" +
                "</Types>");
            WriteEntry(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/workbook.xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                "<sheets>" +
                "<sheet name=\"文件列表\" sheetId=\"1\" r:id=\"rId1\"/>" +
                "<sheet name=\"按类型汇总\" sheetId=\"2\" r:id=\"rId2\"/>" +
                "<sheet name=\"按目录汇总\" sheetId=\"3\" r:id=\"rId3\"/>" +
                "</sheets></workbook>");
            WriteEntry(zip, "xl/_rels/workbook.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/>" +
                "<Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet3.xml\"/>" +
                "<Relationship Id=\"rId4\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/styles.xml", StylesXml);
            // sheet1 原数据
            WriteEntry(zip, "xl/worksheets/sheet1.xml", BuildDataSheet(rows));
            // sheet2 按类型汇总
            WriteEntry(zip, "xl/worksheets/sheet2.xml", BuildSummarySheet("类型", "项数", "大小(字节)", byType));
            // sheet3 按目录汇总（含占位图锚定，图由 drawing 挂载）
            WriteEntry(zip, "xl/worksheets/sheet3.xml",
                BuildSummarySheetWithDrawing(byTop));
            // drawing + chart
            WriteEntry(zip, "xl/worksheets/_rels/sheet3.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing1.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/drawings/drawing1.xml", BuildDrawingXml(byTop.Count));
            WriteEntry(zip, "xl/drawings/_rels/drawing1.xml.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart\" Target=\"../charts/chart1.xml\"/>" +
                "</Relationships>");
            WriteEntry(zip, "xl/charts/chart1.xml", BuildChartXml(byTop.Count));
        }
        return ms.ToArray();
    }

    private static string StylesXml =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
        "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
        "<fonts count=\"3\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font>" +
        "<font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font>" +
        "<font><b/><color rgb=\"FFFFFFFF\"/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
        "<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill>" +
        "<fill><patternFill patternType=\"gray125\"/></fill>" +
        "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1F6FAE\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
        "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"4\"><xf numFmtId=\"0\" fontId=\"0\"/><xf numFmtId=\"0\" fontId=\"1\" applyFont=\"1\"/>" +
        "<xf numFmtId=\"0\" fontId=\"2\" fillId=\"2\" applyFill=\"1\"/><xf numFmtId=\"0\" fontId=\"0\" applyNumberFormat=\"0\"/></cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>" +
        "</styleSheet>";

    private static string BuildDataSheet(List<ExportRow> rows)
    {
        var sheet = new StringBuilder();
        sheet.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sheet.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        sheet.Append("<row r=\"1\">");
        foreach (var (h, col) in new[] { ("名称", 1), ("路径", 2), ("类型", 3), ("大小", 4), ("修改时间", 5) })
            sheet.Append(Cell(col, 1, h, "2"));
        sheet.Append("</row>");
        int r = 2;
        foreach (var it in rows)
        {
            sheet.Append("<row r=\"" + r + "\">")
                .Append(Cell(1, r, it.Name, null))
                .Append(Cell(2, r, it.Path, null))
                .Append(Cell(3, r, it.IsDirectory ? "目录" : "文件", null))
                .Append(Cell(4, r, it.Size.ToString(CultureInfo.InvariantCulture), null))
                .Append(Cell(5, r, it.Modified.ToString("yyyy-MM-dd HH:mm:ss"), null))
                .Append("</row>");
            r++;
        }
        string? lastRef = r > 2 ? "A1:E" + (r - 1) : null;
        sheet.Append("</sheetData>");
        if (lastRef != null) sheet.Append("<autoFilter ref=\"" + lastRef + "\"/>");
        sheet.Append("</worksheet>");
        return sheet.ToString();
    }

    private static string BuildSummarySheet(string keyHeader, string countHeader, string bytesHeader,
        IReadOnlyList<(string Key, long Count, long Bytes)> data)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        sb.Append("<row r=\"1\">");
        foreach (var (h, col) in new[] { (keyHeader, 1), (countHeader, 2), (bytesHeader, 3) })
            sb.Append(Cell(col, 1, h, "2"));
        sb.Append("</row>");
        int r = 2;
        long totalBytes = data.Sum(d => d.Bytes);
        foreach (var (key, count, bytes) in data)
        {
            string pct = totalBytes > 0 ? (bytes * 100.0 / totalBytes).ToString("0.0") + "%" : "0%";
            sb.Append("<row r=\"" + r + "\">")
                .Append(Cell(1, r, key, null))
                .Append(Cell(2, r, count.ToString(CultureInfo.InvariantCulture), null))
                .Append(Cell(3, r, bytes.ToString(CultureInfo.InvariantCulture), null))
                .Append(Cell(4, r, pct, null))
                .Append("</row>");
            r++;
        }
        sb.Append("</sheetData>");
        sb.Append("<autoFilter ref=\"A1:D" + (r - 1) + "\"/>");
        sb.Append("</worksheet>");
        return sb.ToString();
    }

    /// <summary>按目录汇总 sheet，含一个用于承载图表的抽像元素（drawing 引用）。</summary>
    private static string BuildSummarySheetWithDrawing(IReadOnlyList<(string Key, long Count, long Bytes)> data)
    {
        var baseSheet = BuildSummarySheet("目录", "项数", "大小(字节)", data);
        // 在 </worksheet> 前插入 <drawing r:id="rId1"/>
        return baseSheet.Replace("</worksheet>",
            "<drawing r:id=\"rId1\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"/></worksheet>");
    }

    private static string BuildDrawingXml(int n)
    {
        // 一张绝对定位图片式图形锚定，挂载图表（大小按数据行数/30 估算高度，简单稳定）
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" " +
            "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\">" +
            "<xdr:absoluteAnchor>" +
            "<xdr:pos x=\"0\" y=\"0\"/><xdr:ext cx=\"4600000\" cy=\"3000000\"/>" +
            "<xdr:graphicFrame macro=\"\">" +
            "<xdr:nvGraphicFramePr><xdr:cNvPr id=\"2\" name=\"存储柱状图\"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr>" +
            "<xdr:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"4600000\" cy=\"3000000\"/></xdr:xfrm>" +
            "<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/chart\">" +
            "<c:chart xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" r:id=\"rId1\"/>" +
            "</a:graphicData></a:graphic></xdr:graphicFrame>" +
            "</xdr:absoluteAnchor></xdr:wsDr>";
    }

    private static string BuildChartXml(int n)
    {
        int dataRows = n + 1; // 含表头
        string catRef = "\u0027按目录汇总\u0027!$A$2:$A$" + dataRows;
        string valRef = "\u0027按目录汇总\u0027!$C$2:$C$" + dataRows;
        string catLit = "按目录";
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<c:chartSpace xmlns:c=\"http://schemas.openxmlformats.org/drawingml/2006/chart\" " +
            "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
            "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            "<c:chart><c:plotArea><c:layout/>" +
            "<c:barChart>" +
            "<c:barDir val=\"col\"/><c:grouping val=\"clustered\"/><c:varyColors val=\"1\"/>" +
            "<c:ser>" +
            "<c:idx val=\"0\"/><c:order val=\"0\"/>" +
            "<c:tx><c:strRef><c:f>" + catLit + "</c:f><c:strCache><c:ptCount val=\"1\"/><c:pt idx=\"0\"><c:v>" + catLit + "</c:v></c:pt></c:strCache></c:strRef></c:tx>" +
            "<c:cat><c:strRef><c:f>" + catRef + "</c:f><c:strCache><c:ptCount val=\"0\"/></c:strCache></c:strRef></c:cat>" +
            "<c:val><c:numRef><c:f>" + valRef + "</c:f><c:numCache><c:formatCode>0</c:formatCode><c:ptCount val=\"0\"/></c:numCache></c:numRef></c:val>" +
            "</c:ser>" +
            "<c:axId val=\"10001\"/><c:axId val=\"10002\"/>" +
            "</c:barChart>" +
            "<c:catAx><c:axId val=\"10001\"/><c:scaling><c:orientation val=\"minMax\"/></c:scaling><c:delete val=\"0\"/>" +
            "<c:axPos val=\"b\"/><c:crossAx val=\"10002\"/><c:crosses val=\"autoZero\"/></c:catAx>" +
            "<c:valAx><c:axId val=\"10002\"/><c:scaling><c:orientation val=\"minMax\"/></c:scaling><c:delete val=\"0\"/>" +
            "<c:axPos val=\"l\"/><c:crossAx val=\"10001\"/><c:crosses val=\"autoZero\"/></c:valAx>" +
            "</c:plotArea>" +
            "<c:legend><c:legendPos val=\"b\"/><c:overlay val=\"0\"/></c:legend>" +
            "</c:chart></c:chartSpace>";
    }

    #endregion

    /// <summary>按顶层目录聚合：目录名 → (项数, 字节)。</summary>
    public static List<(string Key, long Count, long Bytes)> AggregateByTopDir(IEnumerable<(string Path, long Size)> rows)
    {
        var map = new Dictionary<string, (long C, long B)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, size) in rows)
        {
            var top = TopDir(path);
            var e = map.TryGetValue(top, out var v) ? v : (C: 0L, B: 0L);
            e.C++; e.B += size;
            map[top] = e;
        }
        return map.OrderByDescending(kv => kv.Value.B)
            .Select(kv => (kv.Key, kv.Value.C, kv.Value.B)).ToList();
    }

    /// <summary>按文件类型（扩展名）聚合。</summary>
    public static List<(string Key, long Count, long Bytes)> AggregateByType(IEnumerable<(string Path, long Size)> rows)
    {
        var map = new Dictionary<string, (long C, long B)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, size) in rows)
        {
            var ext = Path.GetExtension(path);
            ext = string.IsNullOrEmpty(ext) ? "(无扩展名)" : ext.TrimStart('.').ToUpperInvariant();
            var e = map.TryGetValue(ext, out var v) ? v : (C: 0L, B: 0L);
            e.C++; e.B += size;
            map[ext] = e;
        }
        return map.OrderByDescending(kv => kv.Value.B)
            .Select(kv => (kv.Key, kv.Value.C, kv.Value.B)).ToList();
    }

    private static string TopDir(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            var first = path.Replace('/', '\\');
            int idx = first.IndexOf('\\', root?.Length ?? 0);
            return idx > 0 && idx < path.Length - 1 ? path.Substring(0, idx) : path;
        }
        catch { return path; }
    }
}