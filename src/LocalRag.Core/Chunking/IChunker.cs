namespace LocalRag.Core.Chunking;

/// <param name="Content">Text that gets embedded and shown to the model (includes the section heading for context).</param>
/// <param name="Section">Heading path such as "Refunds › Exceptions"; null when the chunker has no structure information.</param>
/// <param name="Page">First page the chunk's text came from (1-based); null when the source has no pages (txt, md, docx) or the chunker ignores them.</param>
/// <param name="PageEnd">Last page, when the chunk spans a page break; null when it equals <paramref name="Page"/> or there are no pages.</param>
public sealed record TextChunk(int Index, string Content, string? Section, int? Page = null, int? PageEnd = null);

public interface IChunker
{
    /// <summary>Form feed: separates pages in extracted text (the PDF extractor emits it between pages).</summary>
    public const char PageBreak = '\f';

    /// <param name="isMarkdown">Markdown files mark headings with '#', so numbered lines in them are list items, never headings.</param>
    IReadOnlyList<TextChunk> Chunk(string text, bool isMarkdown = false);
}
