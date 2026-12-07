using System.Text;
using System.Text.RegularExpressions;

namespace LocalRag.Core.Chunking;

/// <summary>
/// Splits on headings (Markdown "#", or short numbered lines like "3. Warranty"), then packs whole paragraphs
/// into chunks up to the size limit. Every chunk is prefixed with its heading path so the embedding and the
/// model both know which section it came from. Paragraphs longer than the limit fall back to a sliding window.
/// Form feeds (<see cref="IChunker.PageBreak"/>) in the text are page breaks; each chunk records the pages it came from.
/// </summary>
public sealed partial class StructureAwareChunker(int sizeWords, int overlapWords) : IChunker
{
    /// <summary>Bump when chunking output changes, so the ingestion pipeline re-indexes documents chunked by an older version.</summary>
    public const int Version = 2;

    [GeneratedRegex(@"^(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex MarkdownHeading();

    [GeneratedRegex(@"^(\d+(?:\.\d+)*)\.?\s+\p{Lu}[^.!?]{0,80}$")]
    private static partial Regex NumberedHeading();

    /// <summary>Any line that starts like a list item or step: "1. ", "2) ", "3.2 ".</summary>
    [GeneratedRegex(@"^\d+(?:\.\d+)*[.)]?\s+\S")]
    private static partial Regex NumberedLine();

    private sealed record Para(string Text, int? Page, int? PageEnd);

    private sealed class Section(string path)
    {
        public string Path { get; } = path;
        public List<Para> Paragraphs { get; } = [];
    }

    public IReadOnlyList<TextChunk> Chunk(string text, bool isMarkdown = false)
    {
        var chunks = new List<TextChunk>();
        var sections = Split(text, detectNumberedHeadings: !isMarkdown);
        PromoteTitle(sections);
        foreach (var section in sections)
            Pack(section, chunks);
        return chunks;
    }

    /// <summary>
    /// A short heading-less preamble ("Acme Handbook") would become a junk chunk that matches every query. Treat it as the
    /// document title instead and prefix it to each section path, which also gives every chunk document-level context.
    /// </summary>
    private static void PromoteTitle(List<Section> sections)
    {
        if (sections.Count < 2 || sections[0].Path.Length > 0) return;
        var title = string.Join(" ", sections[0].Paragraphs.Select(p => p.Text));
        if (title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 15) return;

        sections.RemoveAt(0);
        for (var i = 0; i < sections.Count; i++)
        {
            var promoted = new Section($"{title} › {sections[i].Path}");
            promoted.Paragraphs.AddRange(sections[i].Paragraphs);
            sections[i] = promoted;
        }
    }

    private static List<Section> Split(string text, bool detectNumberedHeadings)
    {
        var sections = new List<Section>();
        var headingStack = new List<(int Level, string Title)>();
        var current = new Section(string.Empty);
        var paragraph = new StringBuilder();
        var hasPages = text.Contains(IChunker.PageBreak);
        var page = 1;
        int paragraphStartPage = 1, paragraphEndPage = 1;

        void FlushParagraph()
        {
            if (paragraph.Length == 0) return;
            current.Paragraphs.Add(new Para(
                paragraph.ToString().Trim(),
                hasPages ? paragraphStartPage : null,
                hasPages && paragraphEndPage != paragraphStartPage ? paragraphEndPage : null));
            paragraph.Clear();
        }

        void StartSection(int level, string title)
        {
            FlushParagraph();
            if (current.Paragraphs.Count > 0) sections.Add(current);
            headingStack.RemoveAll(h => h.Level >= level);
            headingStack.Add((level, title));
            current = new Section(string.Join(" › ", headingStack.Select(h => h.Title)));
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            // A page break never lets a paragraph run across it, so every paragraph has a definite page.
            if (lines[i].Contains(IChunker.PageBreak))
            {
                FlushParagraph();
                page += lines[i].Count(c => c == IChunker.PageBreak);
            }

            var line = lines[i].Trim();
            if (line.Length == 0) { FlushParagraph(); continue; }

            var md = MarkdownHeading().Match(line);
            if (md.Success) { StartSection(md.Groups[1].Length, md.Groups[2].Value); continue; }

            // "3. Warranty" style headings in plain text/PDF: short, start with a capital, and body text follows.
            // A numbered line next to another numbered line is a step in a list, not a heading: treating it as one
            // would swallow the step into a section title and drop it from the index.
            if (detectNumberedHeadings && paragraph.Length == 0)
            {
                var numbered = NumberedHeading().Match(line);
                if (numbered.Success
                    && i + 1 < lines.Length && lines[i + 1].Trim().Length > 0
                    && !NumberedLine().IsMatch(lines[i + 1].Trim())
                    && !(i > 0 && NumberedLine().IsMatch(lines[i - 1].Trim())))
                {
                    var level = numbered.Groups[1].Value.Count(c => c == '.') + 1;
                    StartSection(Math.Min(level, 6), line.TrimEnd('.'));
                    continue;
                }
            }

            if (paragraph.Length > 0) paragraph.Append(' ');
            else paragraphStartPage = page;
            paragraphEndPage = page;
            paragraph.Append(line);
        }

        FlushParagraph();
        if (current.Paragraphs.Count > 0) sections.Add(current);
        return sections;
    }

    private void Pack(Section section, List<TextChunk> output)
    {
        var heading = section.Path.Length > 0 ? section.Path : null;
        var prefix = heading is null ? string.Empty : heading + "\n";
        var prefixWords = heading is null ? 0 : heading.Split(' ').Length;
        var budget = Math.Max(20, sizeWords - prefixWords);

        var buffer = new List<Para>();
        var bufferWords = 0;

        void Emit()
        {
            if (buffer.Count == 0) return;
            var (first, last) = PageSpan(buffer);
            output.Add(new TextChunk(output.Count, prefix + string.Join("\n\n", buffer.Select(p => p.Text)), heading, first, last));
            buffer.Clear();
            bufferWords = 0;
        }

        foreach (var paragraph in section.Paragraphs)
        {
            var words = paragraph.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length > budget)
            {
                Emit();
                var (first, last) = PageSpan([paragraph]);
                foreach (var piece in FixedSizeChunker.Window(words, budget, overlapWords, heading))
                    output.Add(new TextChunk(output.Count, prefix + piece.Content, heading, first, last));
                continue;
            }

            if (bufferWords + words.Length > budget) Emit();
            buffer.Add(paragraph);
            bufferWords += words.Length;
        }

        Emit();
    }

    /// <summary>First page and (only when different) last page covered by these paragraphs; both null when the text has no pages.</summary>
    private static (int? First, int? Last) PageSpan(IReadOnlyList<Para> paragraphs)
    {
        var starts = paragraphs.Where(p => p.Page is not null).Select(p => p.Page!.Value).ToList();
        if (starts.Count == 0) return (null, null);
        var first = starts.Min();
        var last = paragraphs.Where(p => p.Page is not null).Max(p => p.PageEnd ?? p.Page!.Value);
        return (first, last != first ? last : null);
    }
}
