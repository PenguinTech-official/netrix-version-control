using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Netrix.Core.Export;

/// <summary>A sheet: header row, then rows of text, numbers or dates.</summary>
public sealed record XlsxSheet(string Name, IReadOnlyList<string> Headers, IEnumerable<IReadOnlyList<object?>> Rows);

/// <summary>
/// Minimal Excel (.xlsx) writer with no dependencies: bold frozen header, auto filter, column widths,
/// numbers as numbers and dates as real Excel dates. Text that looks like a formula is stored as text (no formula injection).
/// </summary>
public static class XlsxWriter
{
    public static void Write(string path, params XlsxSheet[] sheets)
    {
        using var fs = File.Create(path);
        Write(fs, sheets);
    }

    public static void Write(Stream output, params XlsxSheet[] sheets)
    {
        if (sheets.Length == 0) throw new ArgumentException("At least one sheet is required.", nameof(sheets));
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var names = sheets.Select((s, i) => SheetName(s.Name, i)).ToList();

        Entry(zip, "[Content_Types].xml",
            """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>"""
            + string.Concat(sheets.Select((_, i) => $"""<Override PartName="/xl/worksheets/sheet{i + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""))
            + "</Types>");
        Entry(zip, "_rels/.rels",
            """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Entry(zip, "xl/workbook.xml",
            """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>"""
            + string.Concat(names.Select((n, i) => $"""<sheet name="{Esc(n)}" sheetId="{i + 1}" r:id="rId{i + 1}"/>"""))
            + "</sheets>"
            + (names.Count > 0 ? "<definedNames>" + string.Concat(sheets.Select((s, i) =>
                $"""<definedName name="_xlnm._FilterDatabase" localSheetId="{i}" hidden="1">'{Esc(names[i].Replace("'", "''"))}'!$A$1:${Col(Math.Max(1, s.Headers.Count) - 1)}$1</definedName>""")) + "</definedNames>" : "")
            + "</workbook>");
        Entry(zip, "xl/_rels/workbook.xml.rels",
            """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">"""
            + string.Concat(sheets.Select((_, i) => $"""<Relationship Id="rId{i + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i + 1}.xml"/>"""))
            + $"""<Relationship Id="rId{sheets.Length + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
        // Styles: 0 normal, 1 bold header, 2 date-time, 3 date.
        Entry(zip, "xl/styles.xml",
            """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="2"><numFmt numFmtId="164" formatCode="yyyy-mm-dd hh:mm:ss"/><numFmt numFmtId="165" formatCode="yyyy-mm-dd"/></numFmts><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFDDEBF7"/></patternFill></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="4"><xf/><xf fontId="1" fillId="2" applyFont="1" applyFill="1"/><xf numFmtId="164" applyNumberFormat="1"/><xf numFmtId="165" applyNumberFormat="1"/></cellXfs></styleSheet>""");

        for (var i = 0; i < sheets.Length; i++) WriteSheet(zip, i + 1, sheets[i]);
    }

    private static void WriteSheet(ZipArchive zip, int number, XlsxSheet sheet)
    {
        var rows = sheet.Rows.ToList();
        var cols = Math.Max(sheet.Headers.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count));
        var widths = new double[Math.Max(cols, 1)];
        for (var c = 0; c < sheet.Headers.Count; c++) widths[c] = sheet.Headers[c].Length;
        foreach (var r in rows)
            for (var c = 0; c < r.Count; c++)
                widths[c] = Math.Max(widths[c], r[c] switch { DateTime => 19, DateTimeOffset => 19, null => 0, var v => Text(v).Length });

        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        sb.Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");
        sb.Append("<cols>");
        for (var c = 0; c < widths.Length; c++)
            sb.Append(CultureInfo.InvariantCulture, $"""<col min="{c + 1}" max="{c + 1}" width="{Math.Clamp(widths[c] + 2, 6, 60):0.#}" customWidth="1"/>""");
        sb.Append("</cols><sheetData>");

        sb.Append("""<row r="1">""");
        for (var c = 0; c < sheet.Headers.Count; c++) sb.Append($"""<c r="{Col(c)}1" t="inlineStr" s="1"><is><t>{Esc(sheet.Headers[c])}</t></is></c>""");
        sb.Append("</row>");

        var rowNo = 1;
        foreach (var r in rows)
        {
            rowNo++;
            sb.Append(CultureInfo.InvariantCulture, $"""<row r="{rowNo}">""");
            for (var c = 0; c < r.Count; c++) Cell(sb, $"{Col(c)}{rowNo}", r[c]);
            sb.Append("</row>");
        }
        sb.Append("</sheetData>");
        if (sheet.Headers.Count > 0) sb.Append($"""<autoFilter ref="A1:{Col(sheet.Headers.Count - 1)}{Math.Max(rowNo, 1)}"/>""");
        sb.Append("</worksheet>");
        Entry(zip, $"xl/worksheets/sheet{number}.xml", sb.ToString());
    }

    private static void Cell(StringBuilder sb, string reference, object? value)
    {
        switch (value)
        {
            case null:
                return;
            case DateTime dt:
                sb.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}" s="{(dt.TimeOfDay == TimeSpan.Zero ? 3 : 2)}"><v>{dt.ToOADate():0.##########}</v></c>""");
                return;
            case DateTimeOffset dto:
                Cell(sb, reference, dto.LocalDateTime);
                return;
            case bool b:
                sb.Append($"""<c r="{reference}" t="b"><v>{(b ? 1 : 0)}</v></c>""");
                return;
            case int or long or short or byte or double or float or decimal:
                sb.Append($"""<c r="{reference}"><v>{Convert.ToString(value, CultureInfo.InvariantCulture)}</v></c>""");
                return;
            default:
                // Inline strings are never evaluated, so "=cmd|..." stays harmless text.
                sb.Append($"""<c r="{reference}" t="inlineStr"><is><t xml:space="preserve">{Esc(Text(value))}</t></is></c>""");
                return;
        }
    }

    private static string Text(object value) => Convert.ToString(value, CultureInfo.CurrentCulture) ?? "";

    internal static string Col(int index)
    {
        var s = "";
        for (index++; index > 0; index = (index - 1) / 26) s = (char)('A' + (index - 1) % 26) + s;
        return s;
    }

    private static string SheetName(string name, int index)
    {
        var clean = new string(name.Where(ch => ch is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\')).ToArray()).Trim();
        if (clean.Length == 0) clean = $"Sheet{index + 1}";
        return clean.Length > 31 ? clean[..31] : clean;
    }

    private static string Esc(string s)
    {
        // Drop characters XML 1.0 can't carry (devices sometimes return control bytes in names).
        var filtered = new string(s.Where(ch => ch is '\t' or '\n' or '\r' || ch >= ' ').ToArray());
        return SecurityElement.Escape(filtered) ?? "";
    }

    private static void Entry(ZipArchive zip, string name, string content)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
