namespace AI.HumanCollaboration.Abstractions.Common.Markdown;

/// <summary>
/// Dependency-free, lossless Markdown block/inline model used by the WPF message view.
/// Unsupported syntax stays as literal text; the parser never truncates or drops content.
/// </summary>
public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    CodeBlock,
    List,
    Table,
    Quote,
    HorizontalRule,
}

public enum MarkdownInlineKind
{
    Text,
    Bold,
    Italic,
    InlineCode,
    Link,
}

public sealed record MarkdownInline
{
    public MarkdownInlineKind Kind { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? Url { get; init; }
}

public sealed record MarkdownListItem
{
    public int Level { get; init; }
    public string Marker { get; init; } = string.Empty;
    public bool Ordered { get; init; }
    public string Text { get; init; } = string.Empty;
    public IReadOnlyList<MarkdownInline> Inlines { get; init; } = [];
}

public sealed record MarkdownTableRow
{
    public bool IsHeader { get; init; }
    public IReadOnlyList<string> Cells { get; init; } = [];
}

public sealed record MarkdownBlock
{
    public MarkdownBlockKind Kind { get; init; }
    public int Level { get; init; }
    public string Text { get; init; } = string.Empty;
    public string? Language { get; init; }
    public IReadOnlyList<MarkdownInline> Inlines { get; init; } = [];
    public IReadOnlyList<MarkdownListItem> Items { get; init; } = [];
    public IReadOnlyList<MarkdownTableRow> Rows { get; init; } = [];
}
