using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Navigation;
using AI.HumanCollaboration.Abstractions.Common.Markdown;

namespace AI.HumanCollaboration.Wpf.Controls;

/// <summary>
/// Renders assistant Markdown as native WPF blocks inside the existing message ScrollViewer.
/// It intentionally does not create an inner scroll viewer: the full message grows vertically
/// and participates in the same single scroll region as plain messages.
/// </summary>
public sealed class MarkdownMessageView : ContentControl
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownMessageView),
        new PropertyMetadata(string.Empty, OnMarkdownChanged));

    private readonly StackPanel _root = new();
    private readonly FontFamily _proseFont = new("Segoe UI, Microsoft YaHei UI");
    private readonly FontFamily _codeFont = new("Consolas, Microsoft YaHei UI");

    public MarkdownMessageView()
    {
        Content = _root;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Focusable = false;
        FontFamily = _proseFont;
        FontSize = 12.5;
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    private static void OnMarkdownChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        if (dependencyObject is MarkdownMessageView view)
        {
            view.Render();
        }
    }

    private void Render()
    {
        _root.Children.Clear();
        var blocks = MarkdownDocumentParser.Parse(Markdown);
        for (var index = 0; index < blocks.Count; index++)
        {
            _root.Children.Add(BuildBlock(blocks[index], index == 0));
        }
    }

    private FrameworkElement BuildBlock(MarkdownBlock block, bool isFirst)
    {
        switch (block.Kind)
        {
            case MarkdownBlockKind.Heading:
                return BuildHeading(block, isFirst);
            case MarkdownBlockKind.CodeBlock:
                return BuildCodeBlock(block);
            case MarkdownBlockKind.List:
                return BuildList(block);
            case MarkdownBlockKind.Table:
                return BuildTable(block);
            case MarkdownBlockKind.Quote:
                return BuildQuote(block);
            case MarkdownBlockKind.HorizontalRule:
                return BuildHorizontalRule();
            default:
                return BuildParagraph(block, isFirst, bottomMargin: 8);
        }
    }

    private TextBlock BuildHeading(MarkdownBlock block, bool isFirst)
    {
        var text = CreateTextBox();
        text.FontSize = block.Level switch
        {
            1 => 17,
            2 => 15,
            3 => 13.5,
            _ => 12.5,
        };
        text.FontWeight = FontWeights.SemiBold;
        text.Margin = new Thickness(0, isFirst ? 0 : 9, 0, 4);
        AddInlines(text, block.Inlines);
        return text;
    }

    private TextBlock BuildParagraph(MarkdownBlock block, bool isFirst, double bottomMargin)
    {
        var text = CreateTextBox();
        text.Margin = new Thickness(0, isFirst ? 0 : 2, 0, bottomMargin);
        AddInlines(text, block.Inlines);
        return text;
    }

    private FrameworkElement BuildCodeBlock(MarkdownBlock block)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 2, 0, 9) };
        if (!string.IsNullOrWhiteSpace(block.Language))
        {
            var caption = new TextBlock
            {
                Text = block.Language,
                FontSize = 10.5,
                Margin = new Thickness(2, 0, 0, 3),
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
            panel.Children.Add(caption);
        }

        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(9, 7, 9, 7),
        };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceAlt");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        var code = new TextBlock
        {
            Text = block.Text,
            FontFamily = _codeFont,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 17,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        code.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextPrimary");
        border.Child = code;
        panel.Children.Add(border);
        return panel;
    }

    private FrameworkElement BuildList(MarkdownBlock block)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        foreach (var item in block.Items)
        {
            var row = new Grid
            {
                Margin = new Thickness(Math.Min(item.Level, 4) * 14, 0, 0, 3),
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var marker = new TextBlock
            {
                Text = item.Ordered ? item.Marker : "•",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Top,
                LineHeight = 19,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            };
            marker.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
            var content = CreateTextBox();
            content.Margin = new Thickness(0);
            AddInlines(content, item.Inlines);
            Grid.SetColumn(marker, 0);
            Grid.SetColumn(content, 1);
            row.Children.Add(marker);
            row.Children.Add(content);
            panel.Children.Add(row);
        }

        return panel;
    }

    private FrameworkElement BuildTable(MarkdownBlock block)
    {
        if (block.Rows.Count == 0)
        {
            return new Border();
        }

        var columns = block.Rows.Max(row => row.Cells.Count);
        if (columns == 0)
        {
            return new Border();
        }

        var weights = new int[columns];
        foreach (var row in block.Rows)
        {
            for (var column = 0; column < columns; column++)
            {
                var cell = column < row.Cells.Count ? row.Cells[column] : string.Empty;
                weights[column] = Math.Max(weights[column], Math.Clamp(cell.Length, 4, 40));
            }
        }

        var grid = new Grid();
        for (var column = 0; column < columns; column++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(Math.Max(4, weights[column]), GridUnitType.Star),
            });
        }

        for (var rowIndex = 0; rowIndex < block.Rows.Count; rowIndex++)
        {
            var row = block.Rows[rowIndex];
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var column = 0; column < columns; column++)
            {
                var cellText = column < row.Cells.Count ? row.Cells[column] : string.Empty;
                var cell = new Border
                {
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(6, 4, 6, 4),
                };
                cell.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
                if (row.IsHeader)
                {
                    cell.SetResourceReference(Border.BackgroundProperty, "Brush.SurfaceAlt");
                }

                var text = CreateTextBox();
                text.FontSize = 12;
                text.FontWeight = row.IsHeader ? FontWeights.SemiBold : FontWeights.Normal;
                text.LineHeight = 17;
                text.Margin = new Thickness(0);
                AddInlines(text, MarkdownInlineParser.Parse(cellText));
                cell.Child = text;
                Grid.SetRow(cell, rowIndex);
                Grid.SetColumn(cell, column);
                grid.Children.Add(cell);
            }
        }

        var outer = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 2, 0, 9),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = grid,
        };
        outer.SetResourceReference(Border.BorderBrushProperty, "Brush.Border");
        return outer;
    }

    private FrameworkElement BuildQuote(MarkdownBlock block)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 2, 8, 2),
        };
        bar.SetResourceReference(Border.BackgroundProperty, "Brush.BorderStrong");
        var text = CreateTextBox();
        text.Margin = new Thickness(0);
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextSecondary");
        AddInlines(text, block.Inlines);
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(bar);
        grid.Children.Add(text);
        return grid;
    }

    private FrameworkElement BuildHorizontalRule()
    {
        var rule = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 3, 0, 10),
        };
        rule.SetResourceReference(Border.BackgroundProperty, "Brush.Border");
        return rule;
    }

    private TextBlock CreateTextBox()
    {
        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontFamily = _proseFont,
            FontSize = 12.5,
            LineHeight = 19,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextPrimary");
        return text;
    }

    private void AddInlines(TextBlock target, IEnumerable<MarkdownInline> inlines)
    {
        foreach (var inline in inlines)
        {
            switch (inline.Kind)
            {
                case MarkdownInlineKind.Bold:
                    AddRuns(target.Inlines, inline.Text, run =>
                    {
                        run.FontWeight = FontWeights.Bold;
                    });
                    break;
                case MarkdownInlineKind.Italic:
                    AddRuns(target.Inlines, inline.Text, run =>
                    {
                        run.FontStyle = FontStyles.Italic;
                    });
                    break;
                case MarkdownInlineKind.InlineCode:
                    AddRuns(target.Inlines, inline.Text, run =>
                    {
                        run.FontFamily = _codeFont;
                        run.FontSize = 11.5;
                        run.SetResourceReference(TextElement.ForegroundProperty, "Brush.AccentText");
                    });
                    break;
                case MarkdownInlineKind.Link:
                    AddLink(target.Inlines, inline);
                    break;
                default:
                    AddRuns(target.Inlines, inline.Text, _ => { });
                    break;
            }
        }
    }

    private static void AddRuns(InlineCollection inlines, string text, Action<Run> configure)
    {
        var parts = text.Split('\n');
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index].Length > 0)
            {
                var run = new Run(parts[index]);
                configure(run);
                inlines.Add(run);
            }

            if (index < parts.Length - 1)
            {
                inlines.Add(new LineBreak());
            }
        }
    }

    private void AddLink(InlineCollection inlines, MarkdownInline inline)
    {
        if (Uri.TryCreate(inline.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
        {
            var link = new Hyperlink();
            AddRuns(link.Inlines, inline.Text, _ => { });
            link.NavigateUri = uri;
            link.ToolTip = uri.AbsoluteUri;
            link.SetResourceReference(TextElement.ForegroundProperty, "Brush.AccentText");
            link.RequestNavigate += OnHyperlinkRequestNavigate;
            inlines.Add(link);
            return;
        }

        var display = string.IsNullOrWhiteSpace(inline.Url) || inline.Url == inline.Text
            ? inline.Text
            : $"{inline.Text} ({inline.Url})";
        AddRuns(inlines, display, run => run.SetResourceReference(TextElement.ForegroundProperty, "Brush.AccentText"));
    }

    private static void OnHyperlinkRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            var uri = e.Uri;
            if (uri is not null
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
        }
        catch
        {
            // Opening a link is best-effort; the rendered link text remains fully visible.
        }

        e.Handled = true;
    }
}
