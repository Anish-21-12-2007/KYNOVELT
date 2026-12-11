using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using DocumentBlock = System.Windows.Documents.Block;
using MarkdownBlock = Markdig.Syntax.Block;
using WpfList = System.Windows.Documents.List;

namespace KYNOVELT.Desktop.Controls;

public sealed class MarkdownReply : RichTextBox
{
    private static readonly FontFamily CodeFont = new("Cascadia Mono, Consolas");
    public static readonly DependencyProperty BlocksProperty = DependencyProperty.Register(nameof(Blocks),
        typeof(IReadOnlyList<MarkdownBlock>), typeof(MarkdownReply),
        new PropertyMetadata(null, (sender, args) => ((MarkdownReply)sender).Render((IReadOnlyList<MarkdownBlock>?)args.NewValue)));

    public IReadOnlyList<MarkdownBlock>? Blocks
    {
        get => (IReadOnlyList<MarkdownBlock>?)GetValue(BlocksProperty);
        set => SetValue(BlocksProperty, value);
    }

    private void Render(IReadOnlyList<MarkdownBlock>? blocks)
    {
        var document = new FlowDocument { PagePadding = new Thickness(0), LineHeight = 23 };
        if (blocks != null)
            AppendBlocks(document.Blocks, blocks);
        Document = document;
    }

    private static void AppendBlocks(BlockCollection destination, IEnumerable<MarkdownBlock> blocks)
    {
        foreach (MarkdownBlock block in blocks)
            if (CreateBlock(block) is { } rendered)
                destination.Add(rendered);
    }

    private static DocumentBlock? CreateBlock(MarkdownBlock block)
    {
        switch (block)
        {
            case ListBlock items:
                var list = new WpfList
                {
                    MarkerStyle = items.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 1, 0, 6),
                    Padding = new Thickness(24, 0, 0, 0)
                };
                if (items.IsOrdered && int.TryParse(items.OrderedStart, out int start) && start > 0)
                    list.StartIndex = start;
                foreach (var item in items.OfType<ListItemBlock>())
                {
                    var row = new ListItem();
                    AppendBlocks(row.Blocks, item);
                    list.ListItems.Add(row);
                }
                return list;
            case QuoteBlock quote:
                var section = new Section { Margin = new Thickness(14, 0, 0, 4) };
                AppendBlocks(section.Blocks, quote);
                return section;
            case CodeBlock code:
                return new Paragraph(CodeRun(code.Lines.ToString()));
            case LeafBlock { Inline: { } inline }:
                var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 5) };
                if (block is HeadingBlock) paragraph.FontWeight = FontWeights.SemiBold;
                AppendInline(paragraph.Inlines, inline);
                return paragraph;
            default:
                return null;
        }
    }

    private static void AppendInline(InlineCollection destination, ContainerInline source)
    {
        foreach (var inline in source)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    destination.Add(new Run(literal.Content.ToString()));
                    break;
                case HtmlEntityInline entity:
                    destination.Add(new Run(entity.Transcoded.ToString()));
                    break;
                case AutolinkInline link:
                    destination.Add(new Run(link.Url));
                    break;
                case CodeInline code:
                    destination.Add(CodeRun(code.Content));
                    break;
                case LineBreakInline line:
                    if (line.IsHard) destination.Add(new LineBreak());
                    else destination.Add(new Run(" "));
                    break;
                case EmphasisInline emphasis:
                    Span span = emphasis.DelimiterCount == 2 ? new Bold() : new Italic();
                    AppendInline(span.Inlines, emphasis);
                    destination.Add(span);
                    break;
                case ContainerInline container:
                    // Link and image labels are text. Model Markdown cannot load resources or navigate.
                    AppendInline(destination, container);
                    break;
            }
        }
    }

    private static Run CodeRun(string text)
    {
        var run = new Run(text) { FontFamily = CodeFont };
        run.SetResourceReference(TextElement.BackgroundProperty, "HudTerminalBg");
        return run;
    }
}
