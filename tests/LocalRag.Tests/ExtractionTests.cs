using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using iText.IO.Font.Constants;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using LocalRag.Core;
using LocalRag.Core.Chunking;
using LocalRag.Core.Extraction;
using LocalRag.Core.Generation;
using Xunit;

namespace LocalRag.Tests;

public class NumberedStepTests
{
    private const string Lockout =
        "Lockout procedure\n\n" +
        "1. Isolate the supply valve\n" +
        "2. Apply your personal lock and tag\n" +
        "3. Verify zero energy at the pump\n" +
        "4. Begin work";

    [Fact]
    public void Every_step_of_a_numbered_checklist_reaches_the_index()
    {
        var chunks = new StructureAwareChunker(300, 40).Chunk(Lockout);
        var all = string.Join("\n", chunks.Select(c => c.Content));

        Assert.Contains("1. Isolate the supply valve", all);
        Assert.Contains("2. Apply your personal lock and tag", all);
        Assert.Contains("3. Verify zero energy at the pump", all);
        Assert.Contains("4. Begin work", all);
        // No step was promoted to a section title.
        Assert.DoesNotContain(chunks, c => c.Section is not null && c.Section.StartsWith("1.", StringComparison.Ordinal));
    }

    [Fact]
    public void A_last_step_followed_by_a_plain_line_is_not_a_heading()
    {
        var text = "Steps\n\n1. Isolate the supply valve\n2. Lock it\n3. Verify zero energy\nThen tag the valve.";
        var all = string.Join("\n", new StructureAwareChunker(300, 40).Chunk(text).Select(c => c.Content));
        Assert.Contains("3. Verify zero energy", all);
    }

    [Fact]
    public void Numbered_lines_are_never_headings_in_markdown_files()
    {
        var text = "# Lockout\n\n1. Isolate the supply valve\nThen close it fully.";
        var chunks = new StructureAwareChunker(300, 40).Chunk(text, isMarkdown: true);

        Assert.Single(chunks);
        Assert.Equal("Lockout", chunks[0].Section);
        Assert.Contains("1. Isolate the supply valve", chunks[0].Content);
    }

    [Fact]
    public void Numbered_headings_in_plain_text_still_work()
    {
        var text = "1. Refund Policy\nCustomers may request a refund.\n\n2. Shipping Policy\nStandard shipping takes a week.";
        Assert.Equal(2, new StructureAwareChunker(100, 10).Chunk(text).Count);
    }
}

public class PageNumberTests
{
    [Fact]
    public void Chunks_record_the_page_they_came_from()
    {
        // 15-word paragraphs against a 20-word budget: one paragraph per chunk, so each chunk has exactly one page.
        string Para(string name) => $"{name} " + string.Join(' ', Enumerable.Repeat("filler", 14));
        var text = $"# Manual\n\n{Para("First")}\n{IChunker.PageBreak}\n\n{Para("Second")}\n{IChunker.PageBreak}\n\n{Para("Third")}";
        var chunks = new StructureAwareChunker(20, 1).Chunk(text);
        Assert.Equal(3, chunks.Count);

        Assert.Contains(chunks, c => c.Content.Contains("First") && c.Page == 1);
        Assert.Contains(chunks, c => c.Content.Contains("Second") && c.Page == 2);
        Assert.Contains(chunks, c => c.Content.Contains("Third") && c.Page == 3);
    }

    [Fact]
    public void A_chunk_spanning_pages_reports_the_range()
    {
        var text = $"# Manual\n\nAlpha on one.\n{IChunker.PageBreak}\n\nBeta on two.";
        var chunk = Assert.Single(new StructureAwareChunker(300, 40).Chunk(text));
        Assert.Equal(1, chunk.Page);
        Assert.Equal(2, chunk.PageEnd);
    }

    [Fact]
    public void Text_without_page_breaks_has_no_page()
    {
        var chunks = new StructureAwareChunker(300, 40).Chunk("# A\n\nText.");
        Assert.All(chunks, c => { Assert.Null(c.Page); Assert.Null(c.PageEnd); });
    }

    [Fact]
    public void Citation_formats_a_page_label()
    {
        Assert.Equal("p. 3", new Citation(1, "a.pdf", null, 0.5, "t", 3).PageLabel);
        Assert.Equal("pp. 3–4", new Citation(1, "a.pdf", null, 0.5, "t", 3, 4).PageLabel);
        Assert.Null(new Citation(1, "a.md", null, 0.5, "t").PageLabel);
    }

    [Fact]
    public async Task Page_survives_ingestion_storage_restart_and_reaches_the_citation()
    {
        var text = $"# Manual\n\nThe pump needs recalibration after any power loss.\n{IChunker.PageBreak}\n\n# Safety\n\nLockout locks must be personal and tagged.";
        using var rig = new Rig();
        rig.Write("manual.txt", text);
        await rig.Ingestion.SyncFolderAsync(rig.Docs);

        var done = (DoneEvent)(await rig.Answers(new ScriptedChat("Personal locks [1].")).AskAsync("lockout locks personal tagged").ToListAsync())[^1];
        Assert.Equal("manual.txt", done.Retrieved[0].Source);
        Assert.Equal(2, done.Retrieved[0].Page);
        Assert.Equal("p. 2", done.Retrieved[0].PageLabel);

        // A restart rebuilds the index from SQLite, so the page must also come back from storage, not only from memory.
        var stored = await new LocalRag.Core.Storage.SqliteChunkRepository(Microsoft.Extensions.Options.Options.Create(rig.Options))
            .LoadAllChunksAsync().ToListAsync();
        Assert.Contains(stored, c => c.Page == 2);
    }

    [Fact]
    public async Task A_database_created_before_page_numbers_existed_is_upgraded_in_place()
    {
        using var rig = new Rig();
        await using (var old = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={rig.Options.DatabasePath}"))
        {
            await old.OpenAsync();
            await using var cmd = old.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Documents (Source TEXT PRIMARY KEY, Hash TEXT NOT NULL, ConfigSignature TEXT NOT NULL, ChunkCount INTEGER NOT NULL, IndexedUtc TEXT NOT NULL);
                CREATE TABLE Chunks (Id TEXT PRIMARY KEY, Source TEXT NOT NULL, Section TEXT NULL, ChunkIndex INTEGER NOT NULL, Content TEXT NOT NULL, Embedding BLOB NOT NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await rig.Repository.EnsureCreatedAsync();
        await rig.Repository.EnsureCreatedAsync(); // idempotent

        await rig.Repository.ReplaceDocumentAsync(
            new IndexedDocument("a.pdf", "h", "c", 1, DateTime.UtcNow),
            [new LocalRag.Core.Storage.StoredChunk("a#0", "a.pdf", null, 0, "text", [1f], 7, 8)]);
        var chunk = Assert.Single(await rig.Repository.LoadAllChunksAsync().ToListAsync());
        Assert.Equal((7, 8), (chunk.Page, chunk.PageEnd));
    }
}

public class PdfExtractionTests
{
    [Fact]
    public void Repeated_headers_footers_and_page_numbers_are_removed_but_body_text_stays()
    {
        var pages = Enumerable.Range(1, 6).Select(n =>
            $"Company Confidential – Page {n}\nBody paragraph unique{n} about pumps.\nAnother line {n * 10}\nAcme Corp © 2026\n{n}").ToList();

        var cleaned = PdfNoise.StripRepeatedEdges(pages);

        Assert.All(cleaned, p =>
        {
            Assert.DoesNotContain("Company Confidential", p);
            Assert.DoesNotContain("Acme Corp", p);
        });
        for (var n = 1; n <= 6; n++) Assert.Contains($"Body paragraph unique{n} about pumps.", cleaned[n - 1]);
    }

    [Fact]
    public void Short_documents_are_left_alone()
    {
        var pages = new[] { "Header\nBody one", "Header\nBody two" };
        Assert.Equal(pages, PdfNoise.StripRepeatedEdges(pages));
    }

    [Fact]
    public void Repeated_text_in_the_middle_of_pages_is_kept()
    {
        var pages = Enumerable.Range(1, 5).Select(n => $"Top {n}\nl1\nl2\nl3\nl4\nWarning: disconnect power first\nl5\nl6\nl7\nl8\nBottom {n}").ToList();
        Assert.All(PdfNoise.StripRepeatedEdges(pages), p => Assert.Contains("Warning: disconnect power first", p));
    }

    [Fact]
    public async Task Real_pdf_yields_numbered_pages_without_the_running_header()
    {
        var path = Path.Combine(Path.GetTempPath(), $"localrag-{Guid.NewGuid():N}.pdf");
        try
        {
            using (var pdf = new PdfDocument(new PdfWriter(path)))
            {
                var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
                for (var n = 1; n <= 4; n++)
                {
                    var canvas = new PdfCanvas(pdf.AddNewPage());
                    void Line(float y, string text) => canvas.BeginText().SetFontAndSize(font, 12).MoveText(50, y).ShowText(text).EndText();
                    Line(800, $"Company Confidential - Page {n}");
                    Line(600, $"Procedure text for page{n}");
                    Line(30, $"Page {n} of 4");
                }
            }

            var text = await new TextExtractor().ExtractTextAsync(path);

            Assert.DoesNotContain("Company Confidential", text);
            Assert.DoesNotContain(" of 4", text);
            Assert.Equal(3, text.Count(c => c == IChunker.PageBreak));

            // The four short pages share one chunk, which must report the whole span.
            var chunk = Assert.Single(new StructureAwareChunker(300, 40).Chunk(text));
            Assert.Equal((1, 4), (chunk.Page, chunk.PageEnd));
            Assert.Contains("page4", chunk.Content);
        }
        finally { File.Delete(path); }
    }
}

public class DocxExtractionTests
{
    private static string Build(Action<MainDocumentPart> populate)
    {
        var path = Path.Combine(Path.GetTempPath(), $"localrag-{Guid.NewGuid():N}.docx");
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.Document = new Document(new Body());
        populate(main);
        main.Document.Save();
        return path;
    }

    private static Paragraph Para(string text, string? styleId = null, int? outline = null)
    {
        var props = new ParagraphProperties();
        if (styleId is not null) props.Append(new ParagraphStyleId { Val = styleId });
        if (outline is not null) props.Append(new OutlineLevel { Val = outline });
        return new Paragraph(props, new Run(new Text(text)));
    }

    private static TableCell Cell(string text) => new(new Paragraph(new Run(new Text(text))));

    [Fact]
    public async Task Headings_are_found_by_outline_level_even_when_the_style_is_not_named_Heading()
    {
        var path = Build(main =>
        {
            // A German template: style id "berschrift1" (localized), but its outline level marks it as a heading.
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                new Style(new StyleName { Val = "Überschrift 1" }, new StyleParagraphProperties(new OutlineLevel { Val = 0 }))
                { Type = StyleValues.Paragraph, StyleId = "berschrift1" });
            var body = main.Document!.Body!;
            body.Append(Para("Erstattungen", "berschrift1"));
            body.Append(Para("Erstattungen sind innerhalb von 30 Tagen möglich."));
            body.Append(Para("Ausnahmen", outline: 1)); // direct outline level, no style at all
            body.Append(Para("Geschenkkarten sind ausgeschlossen."));
        });
        try
        {
            var text = await new TextExtractor().ExtractTextAsync(path);
            Assert.Contains("# Erstattungen", text);
            Assert.Contains("## Ausnahmen", text);
            Assert.DoesNotContain("# Erstattungen sind", text);

            var chunks = new StructureAwareChunker(300, 40).Chunk(text);
            Assert.Contains(chunks, c => c.Section == "Erstattungen › Ausnahmen" && c.Content.Contains("Geschenkkarten"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task English_Heading_style_names_still_work()
    {
        var path = Build(main => main.Document!.Body!.Append(Para("Policy", "Heading1"), Para("Body text.")));
        try { Assert.Contains("# Policy", await new TextExtractor().ExtractTextAsync(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Table_rows_stay_together_and_keep_their_column_labels()
    {
        var path = Build(main => main.Document!.Body!.Append(
            Para("Lodging", "Heading1"),
            new Table(
                new TableRow(new TableCell(new Paragraph(new Run(new Text("City")))), Cell("Cap per night")),
                new TableRow(Cell("London"), Cell("$260")),
                new TableRow(Cell("Leeds"), Cell("$180")))));
        try
        {
            var text = await new TextExtractor().ExtractTextAsync(path);
            Assert.Contains("City: London; Cap per night: $260", text);
            Assert.Contains("City: Leeds; Cap per night: $180", text);
        }
        finally { File.Delete(path); }
    }
}
