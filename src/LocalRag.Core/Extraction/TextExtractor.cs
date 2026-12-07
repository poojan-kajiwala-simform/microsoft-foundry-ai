using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using LocalRag.Core.Chunking;

namespace LocalRag.Core.Extraction;

/// <summary>
/// Extracts text from .pdf, .docx, .txt and .md.
/// PDF pages are separated by <see cref="IChunker.PageBreak"/> (so chunks can cite a page) and lines repeated on most pages
/// (running headers, footers, "Page 3 of 40") are removed. DOCX headings become Markdown headings (found via outline level or
/// style, not only English style names) and tables become one "Column: value" line per row.
/// </summary>
public sealed partial class TextExtractor
{
    /// <summary>Bump when extraction output changes, so documents extracted by an older version are re-indexed.</summary>
    public const int Version = 2;

    private static readonly string[] SupportedExtensions = [".pdf", ".docx", ".txt", ".md"];

    public static bool IsSupported(string filePath) =>
        SupportedExtensions.Contains(Path.GetExtension(filePath), StringComparer.OrdinalIgnoreCase);

    public Task<string> ExtractTextAsync(string filePath, CancellationToken ct = default)
    {
        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".pdf" => Task.Run(() => ExtractPdf(filePath), ct),
            ".docx" => Task.Run(() => ExtractDocx(filePath), ct),
            _ => File.ReadAllTextAsync(filePath, ct),
        };
    }

    private static string ExtractPdf(string filePath)
    {
        using var pdf = new PdfDocument(new PdfReader(filePath));
        var pages = new List<string>();
        for (var i = 1; i <= pdf.GetNumberOfPages(); i++)
            pages.Add(PdfTextExtractor.GetTextFromPage(pdf.GetPage(i)));
        return JoinPages(PdfNoise.StripRepeatedEdges(pages));
    }

    /// <summary>Pages joined with a form feed on its own line, so the chunker can number them. Empty pages still count.</summary>
    internal static string JoinPages(IReadOnlyList<string> pages) =>
        string.Join("\n" + IChunker.PageBreak + "\n", pages);

    private static string ExtractDocx(string filePath)
    {
        using var doc = WordprocessingDocument.Open(filePath, isEditable: false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return string.Empty;

        var styles = doc.MainDocumentPart?.StyleDefinitionsPart?.Styles;
        var sb = new StringBuilder();
        foreach (var child in body.ChildElements) Emit(child, styles, sb);
        return sb.ToString();
    }

    private static void Emit(OpenXmlElement element, Styles? styles, StringBuilder sb)
    {
        switch (element)
        {
            case Paragraph paragraph:
                EmitParagraph(paragraph, styles, sb);
                break;
            case Table table:
                EmitTable(table, sb);
                break;
            default: // content controls, sections, etc. wrap more paragraphs and tables
                foreach (var child in element.ChildElements) Emit(child, styles, sb);
                break;
        }
    }

    private static void EmitParagraph(Paragraph paragraph, Styles? styles, StringBuilder sb)
    {
        var text = paragraph.InnerText;
        if (string.IsNullOrWhiteSpace(text)) { sb.AppendLine(); return; }

        if (HeadingLevel(paragraph, styles) is { } level)
            sb.Append('#', Math.Clamp(level, 1, 6)).Append(' ');
        sb.AppendLine(text.Trim());
        sb.AppendLine();
    }

    /// <summary>
    /// A table cell's paragraphs would otherwise each become a separate paragraph, scattering a row across the index. Each data
    /// row becomes one line keyed by the header row ("Item: Hotel; Cap: $180"), so a value keeps its column label.
    /// </summary>
    private static void EmitTable(Table table, StringBuilder sb)
    {
        var rows = table.Elements<TableRow>()
            .Select(r => r.Elements<TableCell>().Select(CellText).ToList())
            .Where(r => r.Any(c => c.Length > 0))
            .ToList();
        if (rows.Count == 0) return;

        var header = rows[0];
        var hasHeader = rows.Count > 1 && header.All(h => h.Length > 0);
        foreach (var row in hasHeader ? rows.Skip(1) : rows)
        {
            var cells = row.Select((c, i) => (Label: hasHeader && i < header.Count ? header[i] : null, Value: c))
                .Where(x => x.Value.Length > 0)
                .Select(x => x.Label is null ? x.Value : $"{x.Label}: {x.Value}");
            sb.AppendLine(string.Join(hasHeader ? "; " : " | ", cells));
            sb.AppendLine();
        }
    }

    private static string CellText(TableCell cell) =>
        string.Join(" ", cell.Descendants<Paragraph>().Select(p => p.InnerText.Trim()).Where(t => t.Length > 0));

    [GeneratedRegex(@"^heading\s*(\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyleName();

    /// <summary>
    /// Heading level (1-based) or null. Language-independent signals first: the paragraph's own outline level, then the outline
    /// level of its style (following "based on" parents). The built-in "heading N" style name/id is only the last resort,
    /// because localized Word UIs and templates often use other style ids.
    /// </summary>
    private static int? HeadingLevel(Paragraph paragraph, Styles? styles)
    {
        if (OutlineToLevel(paragraph.ParagraphProperties?.OutlineLevel?.Val?.Value) is { } direct) return direct;

        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        for (var depth = 0; styleId is not null && depth < 10; depth++)
        {
            var style = styles?.Elements<Style>().FirstOrDefault(s => s.StyleId?.Value == styleId);
            if (style is null) break;

            if (OutlineToLevel(style.StyleParagraphProperties?.OutlineLevel?.Val?.Value) is { } fromStyle) return fromStyle;

            var named = HeadingStyleName().Match(style.StyleName?.Val?.Value ?? "");
            if (named.Success) return int.Parse(named.Groups[1].Value);

            styleId = style.BasedOn?.Val?.Value;
        }

        var id = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        var byId = id is null ? null : HeadingStyleName().Match(id);
        return byId is { Success: true } ? int.Parse(byId.Groups[1].Value) : null;
    }

    /// <summary>Word stores outline level 0-8 for headings 1-9 and 9 for body text.</summary>
    private static int? OutlineToLevel(int? outline) => outline is >= 0 and <= 8 ? outline + 1 : null;
}

/// <summary>Removes running headers/footers from extracted PDF pages.</summary>
public static partial class PdfNoise
{
    private const int EdgeLines = 3;

    [GeneratedRegex(@"\b\d+\b")]
    private static partial Regex StandaloneNumber();

    /// <summary>
    /// A line is noise when it appears in the first or last few lines of at least half of the pages (minimum three), where
    /// "Page 3" and "Page 4" count as the same line. Only standalone numbers equal to the page's own index or to the page count
    /// are treated as page numbers, so body text like "Step 3" or "unit7" is not mistaken for a footer. Only page edges are
    /// considered, so repeated text in the middle of a page is never removed. Documents with fewer than three pages are left
    /// alone: there is too little evidence to tell a header from content. A printed page number that is offset from the
    /// physical page index (front matter) is not recognised, so such a footer stays.
    /// </summary>
    public static List<string> StripRepeatedEdges(IReadOnlyList<string> pages)
    {
        if (pages.Count < 3) return pages.ToList();

        var split = pages.Select(p => p.Replace("\r\n", "\n").Split('\n').ToList()).ToList();
        var counts = new Dictionary<string, int>();
        for (var p = 0; p < split.Count; p++)
            foreach (var key in EdgeIndexes(split[p]).Select(i => Normalize(split[p][i], p + 1, pages.Count)).Where(k => k.Length > 0).Distinct())
                counts[key] = counts.GetValueOrDefault(key) + 1;

        var threshold = Math.Max(3, (pages.Count + 1) / 2);
        var noise = counts.Where(kv => kv.Value >= threshold).Select(kv => kv.Key).ToHashSet();
        if (noise.Count == 0) return pages.ToList();

        return split.Select((lines, p) =>
        {
            var edge = EdgeIndexes(lines).ToHashSet();
            return string.Join("\n", lines.Where((l, i) => !(edge.Contains(i) && noise.Contains(Normalize(l, p + 1, pages.Count)))));
        }).ToList();
    }

    /// <summary>Indexes of the first and last few non-blank lines.</summary>
    private static IEnumerable<int> EdgeIndexes(List<string> lines)
    {
        var nonBlank = Enumerable.Range(0, lines.Count).Where(i => lines[i].Trim().Length > 0).ToList();
        return nonBlank.Take(EdgeLines).Concat(nonBlank.Skip(Math.Max(EdgeLines, nonBlank.Count - EdgeLines))).Distinct();
    }

    private static string Normalize(string line, int pageIndex, int pageCount) =>
        StandaloneNumber().Replace(line.Trim().ToLowerInvariant(),
            m => int.TryParse(m.Value, out var n) && (n == pageIndex || n == pageCount) ? "#" : m.Value);
}
