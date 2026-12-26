using Avalonia.Input.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdInline = Markdig.Syntax.Inlines.Inline;
using MdBlock = Markdig.Syntax.Block;

namespace AgentWorkspace.Desktop.Markdown;

/// <summary>
/// Native Markdown renderer: Markdig parses, Avalonia controls display. No HTML, no web view.
/// Rendering is incremental per top-level block, so a streaming message only rebuilds the block that is still growing.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));
    public static readonly FontFamily Mono = new("Cascadia Mono,Cascadia Code,Consolas,DejaVu Sans Mono,Liberation Mono,Menlo,monospace");
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().UseEmphasisExtras().UseAutoLinks().Build();
    /// <summary>Upper bound for syntax highlighting; larger blocks render as plain monospace text.</summary>
    private const int MaxHighlightChars = 200_000;

    private readonly List<string> _sources = [];
    private bool _attached;

    static MarkdownView() => TextProperty.Changed.AddClassHandler<MarkdownView>((v, _) => v.Render());

    public MarkdownView() => Spacing = 8;

    public string? Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    /// <summary>Number of top-level block controls built since creation (diagnostics/tests for incremental rendering).</summary>
    public int BuiltBlocks { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ActualThemeVariantChanged += OnThemeChanged;
        Reset();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        ActualThemeVariantChanged -= OnThemeChanged;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => Reset();
    private void Reset() { _sources.Clear(); Children.Clear(); Render(); }

    private void Render()
    {
        if (!_attached) return;   // theme resources are resolved through the tree
        var text = Text ?? "";
        if (text.Length == 0) { _sources.Clear(); Children.Clear(); return; }
        var doc = Markdig.Markdown.Parse(text, Pipeline);
        var index = 0;
        foreach (var block in doc)
        {
            if (block is LinkReferenceDefinitionGroup) continue;
            var start = Math.Clamp(block.Span.Start, 0, text.Length);
            var end = Math.Clamp(block.Span.End + 1, start, text.Length);
            var source = text[start..end];
            if (index < _sources.Count && _sources[index] == source) { index++; continue; }
            var control = BuildBlock(block);
            BuiltBlocks++;
            if (index < _sources.Count) { _sources[index] = source; Children[index] = control; }
            else { _sources.Add(source); Children.Add(control); }
            index++;
        }
        while (_sources.Count > index) { _sources.RemoveAt(_sources.Count - 1); Children.RemoveAt(Children.Count - 1); }
    }

    // ---------------------------------------------------------------- blocks

    private IBrush Brush(string key, IBrush fallback) => this.TryFindResource(key, ActualThemeVariant, out var v) && v is IBrush b ? b : fallback;

    private Control BuildBlock(MdBlock block)
    {
        switch (block)
        {
            case HeadingBlock h:
            {
                var tb = Paragraph(h.Inline);
                tb.FontWeight = FontWeight.SemiBold;
                tb.FontSize = h.Level switch { 1 => 22, 2 => 19, 3 => 16.5, 4 => 15, _ => 14 };
                tb.Margin = new Thickness(0, h.Level <= 2 ? 6 : 2, 0, 0);
                return tb;
            }
            case ParagraphBlock p: return Paragraph(p.Inline);
            case FencedCodeBlock f: return CodeBlock(f.Lines.ToString(), f.Info);
            case CodeBlock c: return CodeBlock(c.Lines.ToString(), null);
            case ThematicBreakBlock: return new Border { Height = 1, Background = Brush("PanelBorderBrush", Brushes.Gray), Margin = new Thickness(0, 4) };
            case QuoteBlock q:
                return new Border
                {
                    BorderBrush = Brush("QuoteBorderBrush", Brushes.Gray), BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(10, 2, 0, 2),
                    Child = Container(q), Opacity = 0.9,
                };
            case ListBlock l: return List(l);
            case Table t: return TableBlock(t);
            case HtmlBlock html: return CodeBlock(html.Lines.ToString(), "html");   // shown as source, never interpreted
            case ContainerBlock cb: return Container(cb);
            case LeafBlock leaf when leaf.Inline != null: return Paragraph(leaf.Inline);
            default: return new TextBlock { Text = "" };
        }
    }

    private StackPanel Container(ContainerBlock container)
    {
        var panel = new StackPanel { Spacing = 6 };
        foreach (var child in container) if (child is not LinkReferenceDefinitionGroup) panel.Children.Add(BuildBlock(child));
        return panel;
    }

    private Control List(ListBlock list)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var number = 1;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, out var s)) number = s;
        var row = 0;
        foreach (var item in list)
        {
            if (item is not ListItemBlock li) continue;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var marker = new TextBlock { Text = list.IsOrdered ? $"{number++}." : "•", Margin = new Thickness(4, 0, 8, 0), Opacity = 0.75, HorizontalAlignment = HorizontalAlignment.Right, TextAlignment = TextAlignment.Right };
            var body = Container(li); body.Spacing = 4; body.Margin = new Thickness(0, 0, 0, 3);
            Grid.SetRow(marker, row); Grid.SetColumn(marker, 0); Grid.SetRow(body, row); Grid.SetColumn(body, 1);
            grid.Children.Add(marker); grid.Children.Add(body);
            row++;
        }
        return grid;
    }

    private Control TableBlock(Table table)
    {
        var grid = new Grid();
        var columns = table.Max(r => r is TableRow tr ? tr.Count : 0);
        for (var c = 0; c < columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        var border = Brush("PanelBorderBrush", Brushes.Gray);
        var r = 0;
        foreach (var rowBlock in table)
        {
            if (rowBlock is not TableRow row) continue;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < row.Count; c++)
            {
                if (row[c] is not TableCell cell) continue;
                var content = Container(cell);
                if (row.IsHeader) foreach (var tb in content.Children.OfType<TextBlock>()) tb.FontWeight = FontWeight.SemiBold;
                var cellBorder = new Border { BorderBrush = border, BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(8, 4), Child = content, Background = row.IsHeader ? Brush("CodeBackgroundBrush", Brushes.Transparent) : null };
                Grid.SetRow(cellBorder, r); Grid.SetColumn(cellBorder, c);
                grid.Children.Add(cellBorder);
            }
            r++;
        }
        return new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new Border { BorderBrush = border, BorderThickness = new Thickness(1, 1, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Child = grid },
        };
    }

    private Control CodeBlock(string code, string? language)
    {
        code = code.TrimEnd('\r', '\n');
        language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        var text = new SelectableTextBlock { FontFamily = Mono, FontSize = 12.5, TextWrapping = TextWrapping.NoWrap, LineHeight = 18 };
        if (CodeHighlighter.IsKnown(language) && code.Length <= MaxHighlightChars)
        {
            var kw = Brush("CodeKeywordBrush", Brushes.SteelBlue); var str = Brush("CodeStringBrush", Brushes.Peru); var com = Brush("CodeCommentBrush", Brushes.Gray);
            var num = Brush("CodeNumberBrush", Brushes.OliveDrab); var type = Brush("CodeTypeBrush", Brushes.Teal);
            var inlines = new InlineCollection();
            foreach (var t in CodeHighlighter.Tokenize(code, language))
            {
                var run = new Run(t.Text);
                switch (t.Kind)
                {
                    case TokenKind.Keyword: run.Foreground = kw; break;
                    case TokenKind.String: run.Foreground = str; break;
                    case TokenKind.Comment: run.Foreground = com; run.FontStyle = FontStyle.Italic; break;
                    case TokenKind.Number: run.Foreground = num; break;
                    case TokenKind.Type: run.Foreground = type; break;
                }
                inlines.Add(run);
            }
            text.Inlines = inlines;
        }
        else text.Text = code;

        var copy = new Button { Content = "Copy", FontSize = 11, Padding = new Thickness(8, 1), MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Right, Classes = { "subtle" } };
        copy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
            try { await clipboard.SetTextAsync(code); copy.Content = "Copied"; } catch (Exception) { copy.Content = "Copy failed"; }
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 4, 6, 0) };
        header.Children.Add(new TextBlock { Text = language ?? "text", FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(copy, 1); header.Children.Add(copy);
        var scroll = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = text, Padding = new Thickness(10, 4, 10, 10) };
        var panel = new StackPanel(); panel.Children.Add(header); panel.Children.Add(scroll);
        return new Border { Background = Brush("CodeBackgroundBrush", Brushes.Transparent), BorderBrush = Brush("PanelBorderBrush", Brushes.Gray), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = panel, Tag = "code" };
    }

    // ---------------------------------------------------------------- inlines

    private sealed record LinkSpan(int Start, int End, string Url);
    private readonly record struct Style(bool Bold, bool Italic, bool Strike, string? Link);

    private SelectableTextBlock Paragraph(ContainerInline? inline)
    {
        var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        var inlines = new InlineCollection();
        var links = new List<LinkSpan>();
        var pos = 0;
        if (inline != null) AddInlines(inlines, inline, default, links, ref pos);
        tb.Inlines = inlines;
        if (links.Count > 0)
        {
            tb.Tag = links;
            tb.PointerMoved += (s, e) => { var block = (SelectableTextBlock)s!; block.Cursor = LinkAt(block, e.GetPosition(block)) != null ? new Cursor(StandardCursorType.Hand) : Cursor.Default; };
            tb.PointerReleased += (s, e) =>
            {
                var block = (SelectableTextBlock)s!;
                if (e.InitialPressMouseButton != MouseButton.Left || block.SelectionStart != block.SelectionEnd) return;
                if (LinkAt(block, e.GetPosition(block)) is { } url) OpenLink(url);
            };
        }
        return tb;
    }

    private static string? LinkAt(SelectableTextBlock block, Point p)
    {
        if (block.Tag is not List<LinkSpan> links) return null;
        var hit = block.TextLayout.HitTestPoint(new Point(p.X - block.Padding.Left, p.Y - block.Padding.Top));
        if (!hit.IsInside) return null;
        foreach (var l in links) if (hit.TextPosition >= l.Start && hit.TextPosition < l.End) return l.Url;
        return null;
    }

    /// <summary>Links open in the system's default handler. Only web and mail schemes are followed; nothing is fetched by the app itself.</summary>
    private void OpenLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto")) return;
        _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(uri);
    }

    private void AddInlines(InlineCollection target, ContainerInline container, Style style, List<LinkSpan> links, ref int pos)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit: Add(target, lit.Content.ToString(), style, false, ref pos); break;
                case CodeInline code: Add(target, code.Content, style, true, ref pos); break;
                case LineBreakInline br: Add(target, br.IsHard ? "\n" : " ", style, false, ref pos); break;
                case HtmlEntityInline entity: Add(target, entity.Transcoded.ToString(), style, false, ref pos); break;
                case HtmlInline html: Add(target, html.Tag, style, true, ref pos); break;
                case TaskList task: Add(target, task.Checked ? "☑ " : "☐ ", style, false, ref pos); break;
                case AutolinkInline auto:
                {
                    var start = pos;
                    Add(target, auto.Url, style with { Link = auto.Url }, false, ref pos);
                    links.Add(new LinkSpan(start, pos, auto.IsEmail ? "mailto:" + auto.Url : auto.Url));
                    break;
                }
                case LinkInline link:
                {
                    var start = pos;
                    var url = link.Url ?? "";
                    if (link.IsImage) Add(target, "[image: ", style, false, ref pos);
                    var before = pos;
                    AddInlines(target, link, style with { Link = url }, links, ref pos);
                    if (pos == before) Add(target, url, style with { Link = url }, false, ref pos);
                    if (link.IsImage) Add(target, "]", style, false, ref pos);
                    if (url.Length > 0) links.Add(new LinkSpan(start, pos, url));
                    break;
                }
                case EmphasisInline em:
                {
                    var next = em.DelimiterChar switch
                    {
                        '~' when em.DelimiterCount == 2 => style with { Strike = true },
                        '*' or '_' => em.DelimiterCount >= 2 ? style with { Bold = true } : style with { Italic = true },
                        _ => style,
                    };
                    AddInlines(target, em, next, links, ref pos);
                    break;
                }
                case ContainerInline nested: AddInlines(target, nested, style, links, ref pos); break;
                default: Add(target, inline.ToString() ?? "", style, false, ref pos); break;
            }
        }
    }

    private void Add(InlineCollection target, string text, Style style, bool code, ref int pos)
    {
        if (text.Length == 0) return;
        var run = new Run(text);
        if (style.Bold) run.FontWeight = FontWeight.SemiBold;
        if (style.Italic) run.FontStyle = FontStyle.Italic;
        if (style.Strike) run.TextDecorations = TextDecorations.Strikethrough;
        if (style.Link != null) { run.Foreground = Brush("LinkBrush", Brushes.DodgerBlue); run.TextDecorations = TextDecorations.Underline; }
        if (code) { run.FontFamily = Mono; run.FontSize = 12.5; run.Background = Brush("CodeInlineBrush", Brushes.Transparent); }
        target.Add(run);
        pos += text.Length;
    }
}
