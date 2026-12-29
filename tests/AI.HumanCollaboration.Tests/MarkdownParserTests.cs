using AI.HumanCollaboration.Abstractions.Common.Markdown;
using Xunit;

namespace AI.HumanCollaboration.Tests;

public sealed class MarkdownParserTests
{
    [Fact]
    public void Parse_MixedBlocks_PreservesFullTextAndExpectedStructure()
    {
        var code = string.Join("\n", Enumerable.Range(1, 120).Select(index => $"line_{index:000} = {index}  # code"));
        var markdown =
            "# Heading one\n\n"
            + "## Heading two\n\n"
            + "Paragraph with **bold**, *italic*, `inline code` and [link](https://example.org/docs).\n\n"
            + "- unordered a\n"
            + "  - nested b\n"
            + "1. ordered one\n"
            + "2. ordered two\n\n"
            + "| Column A | Column B |\n"
            + "| --- | :---: |\n"
            + "| x1 | y1 |\n"
            + "| x2 | y2 |\n\n"
            + "```python\n" + code + "\n```\n\n"
            + "> quoted line\n\n"
            + "---\n\n"
            + "Tail text remains complete.";

        var blocks = MarkdownDocumentParser.Parse(markdown);

        var headings = blocks.Where(block => block.Kind == MarkdownBlockKind.Heading).ToArray();
        Assert.Equal(2, headings.Length);
        Assert.Equal(1, headings[0].Level);
        Assert.Equal("Heading one", headings[0].Text);
        Assert.Equal(2, headings[1].Level);
        Assert.Equal("Heading two", headings[1].Text);

        var codeBlock = Assert.Single(blocks, block => block.Kind == MarkdownBlockKind.CodeBlock);
        Assert.Equal("python", codeBlock.Language);
        Assert.Equal(code, codeBlock.Text);
        Assert.True(codeBlock.Text.Length > 2_000);

        var table = Assert.Single(blocks, block => block.Kind == MarkdownBlockKind.Table);
        Assert.Equal(3, table.Rows.Count);
        Assert.True(table.Rows[0].IsHeader);
        Assert.Equal(["Column A", "Column B"], table.Rows[0].Cells.ToArray());
        Assert.Equal(["x1", "y1"], table.Rows[1].Cells.ToArray());
        Assert.Equal(["x2", "y2"], table.Rows[2].Cells.ToArray());

        var list = Assert.Single(blocks, block => block.Kind == MarkdownBlockKind.List);
        Assert.Equal(4, list.Items.Count);
        Assert.False(list.Items[0].Ordered);
        Assert.Equal("unordered a", list.Items[0].Text);
        Assert.Equal(1, list.Items[1].Level);
        Assert.Equal("nested b", list.Items[1].Text);
        Assert.True(list.Items[2].Ordered);
        Assert.Equal("1.", list.Items[2].Marker);
        Assert.Equal("ordered one", list.Items[2].Text);

        var paragraph = blocks.First(block => block.Kind == MarkdownBlockKind.Paragraph);
        Assert.Contains(paragraph.Inlines, inline => inline.Kind == MarkdownInlineKind.Bold && inline.Text == "bold");
        Assert.Contains(paragraph.Inlines, inline => inline.Kind == MarkdownInlineKind.Italic && inline.Text == "italic");
        Assert.Contains(paragraph.Inlines, inline => inline.Kind == MarkdownInlineKind.InlineCode && inline.Text == "inline code");
        Assert.Contains(paragraph.Inlines, inline => inline.Kind == MarkdownInlineKind.Link && inline.Text == "link" && inline.Url == "https://example.org/docs");

        var quote = Assert.Single(blocks, block => block.Kind == MarkdownBlockKind.Quote);
        Assert.Equal("quoted line", quote.Text);
        Assert.Contains(blocks, block => block.Kind == MarkdownBlockKind.HorizontalRule);
        Assert.Contains(blocks, block => block.Kind == MarkdownBlockKind.Paragraph && block.Text == "Tail text remains complete.");
    }

    [Fact]
    public void Parse_UnclosedCodeFence_PreservesRemainingLinesAsCode()
    {
        const string markdown = "Intro paragraph\n\n```csharp\nline 1\n\nline 3 with `backticks` and **stars**";
        var blocks = MarkdownDocumentParser.Parse(markdown);
        Assert.Equal(2, blocks.Count);
        Assert.Equal(MarkdownBlockKind.Paragraph, blocks[0].Kind);
        Assert.Equal("Intro paragraph", blocks[0].Text);
        Assert.Equal(MarkdownBlockKind.CodeBlock, blocks[1].Kind);
        Assert.Equal("csharp", blocks[1].Language);
        Assert.Equal("line 1\n\nline 3 with `backticks` and **stars**", blocks[1].Text);
    }

    [Fact]
    public void Parse_UnmatchedInlineMarkers_AreShownLiterally()
    {
        const string markdown = "plain **unclosed and `tick and [x](bad url with spaces) end";
        var blocks = MarkdownDocumentParser.Parse(markdown);
        var paragraph = Assert.Single(blocks);
        Assert.Equal(MarkdownBlockKind.Paragraph, paragraph.Kind);
        Assert.Equal(markdown, string.Concat(paragraph.Inlines.Select(inline => inline.Text)));
    }

    [Fact]
    public void InlineParser_PreservesTextAcrossFormattingAndLineBreaks()
    {
        const string markdown = "A **bold** B *italic* C `code` D [link](https://example.org/x) E\nnext";
        var inlines = MarkdownInlineParser.Parse(markdown);
        Assert.Equal(
            "A bold B italic C code D link E\nnext",
            string.Concat(inlines.Select(inline => inline.Text)));
        Assert.Contains(inlines, inline => inline.Kind == MarkdownInlineKind.Link && inline.Url == "https://example.org/x");
    }
}
