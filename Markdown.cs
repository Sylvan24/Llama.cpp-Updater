using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using WpfTable = System.Windows.Documents.Table;

namespace LlamaUpdater;

/// <summary>
/// A small GitHub-flavoured Markdown renderer for release notes: headings, paragraphs, nested lists, task lists,
/// fenced code, quotes, tables, rules, emphasis, inline code, links, auto-links and #PR references.
/// </summary>
sealed class MarkdownRenderer
{
    readonly Func<string, Brush> brush;
    readonly string repoUrl;

    Brush Ink => brush("Ink");
    Brush Muted => brush("Muted");
    Brush Accent => brush("Accent");
    Brush Link => brush("Link");
    Brush CodeBack => brush("CodeBack");
    Brush Rule => brush("Line");

    readonly FontFamily ui, Mono;

    public MarkdownRenderer(Func<string, Brush> brush, string repoUrl, FontFamily uiFont, FontFamily monoFont)
    {
        ui = uiFont;
        Mono = monoFont;
        this.brush = brush;
        this.repoUrl = repoUrl.TrimEnd('/');
    }

    public FlowDocument Render(string markdown)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0, 0, 10, 0),
            FontFamily = ui,
            FontSize = 14,
            LineHeight = 24,
            Foreground = Ink,
            TextAlignment = TextAlignment.Left
        };
        var all = Clean(markdown).Split('\n');
        var trailers = all.Where(line => Trailer.IsMatch(line)).Select(line => line.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var lines = all.Where(line => !Trailer.IsMatch(line)).ToArray();
        // A rule that only separated the body from the trailers would dangle at the end.
        int end = lines.Length;
        while (end > 0 && (string.IsNullOrWhiteSpace(lines[end - 1]) || HorizontalRule.IsMatch(lines[end - 1]))) end--;
        lines = lines[..end];
        int index = 0;
        foreach (var block in ParseBlocks(lines, ref index, 0)) document.Blocks.Add(block);
        if (trailers.Count > 0) document.Blocks.Add(TrailerBlock(trailers));
        if (document.Blocks.Count == 0)
            document.Blocks.Add(new Paragraph(new Run("此版本未提供更新说明。") { Foreground = Muted }));
        if (document.Blocks.FirstBlock is { } first) first.Margin = new Thickness(0, 0, 0, first.Margin.Bottom);
        return document;
    }

    static string Clean(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Regex.Replace(text, @"<!--.*?-->", "", RegexOptions.Singleline);
        text = Regex.Replace(text, @"(?im)^\s*</?details\b[^>]*>\s*$", "");
        text = Regex.Replace(text, @"(?is)<summary>(.*?)</summary>", m => "**" + m.Groups[1].Value.Trim() + "**");
        text = Regex.Replace(text, @"(?i)<br\s*/?>", "  \n");
        return text.Trim('\n');
    }

    // ---------- block level ----------

    static readonly Regex Heading = new(@"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$");
    static readonly Regex Fence = new(@"^(\s*)(```+|~~~+)\s*([\w+-]*)");
    static readonly Regex Bullet = new(@"^(\s*)([*+-])\s+(.*)$");
    static readonly Regex Ordered = new(@"^(\s*)(\d{1,9})[.)]\s+(.*)$");
    static readonly Regex HorizontalRule = new(@"^\s{0,3}([-*_])(?:\s*\1){2,}\s*$");
    static readonly Regex Quote = new(@"^\s{0,3}>\s?(.*)$");
    static readonly Regex TableDivider = new(@"^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$");
    static readonly Regex Trailer = new(@"^\s*(Co-authored-by|Assisted-by|Signed-off-by|Reviewed-by):\s*(.*)$", RegexOptions.IgnoreCase);

    static int Indent(string line)
    {
        int width = 0;
        foreach (var c in line)
        {
            if (c == ' ') width++;
            else if (c == '\t') width += 4;
            else break;
        }
        return width;
    }

    IEnumerable<Block> ParseBlocks(string[] lines, ref int i, int baseIndent)
    {
        var blocks = new List<Block>();
        var paragraph = new List<string>();
        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 10) };
            AddInlines(p.Inlines, JoinLines(paragraph));
            blocks.Add(p);
            paragraph.Clear();
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) { FlushParagraph(); i++; continue; }
            int indent = Indent(line);
            if (baseIndent > 0 && indent < baseIndent) break;

            Match m;
            if ((m = Fence.Match(line)).Success)
            {
                FlushParagraph();
                var fence = m.Groups[2].Value;
                var code = new List<string>();
                int fenceIndent = m.Groups[1].Value.Length;
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(fence)) code.Add(StripIndent(lines[i++], fenceIndent));
                i++;
                blocks.Add(CodeBlock(string.Join("\n", code)));
                continue;
            }
            if ((m = Heading.Match(line)).Success)
            {
                FlushParagraph();
                blocks.Add(HeadingBlock(m.Groups[1].Value.Length, m.Groups[2].Value));
                i++;
                continue;
            }
            if (HorizontalRule.IsMatch(line))
            {
                FlushParagraph();
                blocks.Add(RuleBlock());
                i++;
                continue;
            }
            if (Quote.IsMatch(line))
            {
                FlushParagraph();
                var quoted = new List<string>();
                while (i < lines.Length && (m = Quote.Match(lines[i])).Success) { quoted.Add(m.Groups[1].Value); i++; }
                int inner = 0;
                var section = new Section
                {
                    BorderBrush = Accent, BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(12, 2, 0, 2), Margin = new Thickness(0, 0, 0, 10), Foreground = Muted
                };
                foreach (var b in ParseBlocks(quoted.ToArray(), ref inner, 0)) section.Blocks.Add(b);
                blocks.Add(section);
                continue;
            }
            if (line.Contains('|') && i + 1 < lines.Length && TableDivider.IsMatch(lines[i + 1]) && lines[i + 1].Contains('-'))
            {
                FlushParagraph();
                blocks.Add(TableBlock(lines, ref i));
                continue;
            }
            if (Bullet.IsMatch(line) || Ordered.IsMatch(line))
            {
                // A list interrupts a paragraph only when it's unambiguous (commit bodies often start bullets right
                // after a sentence, which GitHub also renders as a list).
                FlushParagraph();
                blocks.Add(ListBlock(lines, ref i));
                continue;
            }
            paragraph.Add(line.Trim());
            i++;
        }
        FlushParagraph();
        return blocks;
    }

    static string StripIndent(string line, int count)
    {
        int n = 0;
        while (n < count && n < line.Length && line[n] == ' ') n++;
        return line[n..];
    }

    static string JoinLines(List<string> lines)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            bool hard = raw.EndsWith("  ") || raw.EndsWith('\\');
            sb.Append(raw.TrimEnd('\\', ' '));
            if (i < lines.Count - 1) sb.Append(hard ? "\u2028" : " ");
        }
        return sb.ToString();
    }

    Block HeadingBlock(int level, string text)
    {
        double[] sizes = [24, 20, 17, 15, 14, 13];
        var p = new Paragraph
        {
            FontSize = sizes[level - 1],
            FontWeight = level <= 2 ? FontWeights.Bold : FontWeights.SemiBold,
            Margin = new Thickness(0, level <= 2 ? 14 : 10, 0, 8),
            LineHeight = sizes[level - 1] * 1.35
        };
        AddInlines(p.Inlines, text);
        if (level <= 2)
        {
            p.BorderBrush = Rule;
            p.BorderThickness = new Thickness(0, 0, 0, 1);
            p.Padding = new Thickness(0, 0, 0, 6);
        }
        return p;
    }

    Block TrailerBlock(List<string> trailers)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(0, 10, 0, 0), FontSize = 12, Foreground = Muted, LineHeight = 19,
            BorderBrush = Rule, BorderThickness = new Thickness(0, 1, 0, 0)
        };
        for (int t = 0; t < trailers.Count; t++)
        {
            if (t > 0) p.Inlines.Add(new LineBreak());
            var m = Trailer.Match(trailers[t]);
            p.Inlines.Add(new Run(m.Groups[1].Value + "  ") { FontWeight = FontWeights.SemiBold });
            p.Inlines.Add(new Run(Regex.Replace(m.Groups[2].Value, @"\s*<[^>]+@[^>]+>", "")));
        }
        return p;
    }

    Block RuleBlock() => new Paragraph
    {
        Margin = new Thickness(0, 6, 0, 12), FontSize = 1, LineHeight = 1,
        BorderBrush = Rule, BorderThickness = new Thickness(0, 1, 0, 0)
    };

    Block CodeBlock(string code)
    {
        var p = new Paragraph
        {
            FontFamily = Mono, FontSize = 12.5, LineHeight = 19, Background = CodeBack,
            Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 2, 0, 12),
            BorderBrush = Rule, BorderThickness = new Thickness(1)
        };
        var lines = code.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) p.Inlines.Add(new LineBreak());
            p.Inlines.Add(new Run(lines[i]));
        }
        return p;
    }

    Block TableBlock(string[] lines, ref int i)
    {
        static string[] Cells(string row)
        {
            row = row.Trim();
            if (row.StartsWith('|')) row = row[1..];
            if (row.EndsWith('|')) row = row[..^1];
            return Regex.Split(row, @"(?<!\\)\|").Select(c => c.Trim().Replace("\\|", "|")).ToArray();
        }
        var header = Cells(lines[i]);
        i += 2;
        var rows = new List<string[]>();
        while (i < lines.Length && lines[i].Contains('|') && !string.IsNullOrWhiteSpace(lines[i])) rows.Add(Cells(lines[i++]));
        var table = new WpfTable { CellSpacing = 0, Margin = new Thickness(0, 2, 0, 12), BorderBrush = Rule, BorderThickness = new Thickness(1, 1, 0, 0) };
        for (int c = 0; c < header.Length; c++) table.Columns.Add(new TableColumn());
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        void AddRow(string[] cells, bool head)
        {
            var row = new TableRow { Background = head ? CodeBack : null };
            for (int c = 0; c < header.Length; c++)
            {
                var p = new Paragraph { Margin = new Thickness(0), FontSize = 13 };
                if (head) p.FontWeight = FontWeights.SemiBold;
                AddInlines(p.Inlines, c < cells.Length ? cells[c] : "");
                row.Cells.Add(new TableCell(p) { Padding = new Thickness(8, 5, 8, 5), BorderBrush = Rule, BorderThickness = new Thickness(0, 0, 1, 1) });
            }
            group.Rows.Add(row);
        }
        AddRow(header, true);
        foreach (var row in rows) AddRow(row, false);
        return table;
    }

    Block ListBlock(string[] lines, ref int i)
    {
        var first = lines[i];
        bool ordered = !Bullet.IsMatch(first);
        int indent = Indent(first);
        var list = new List
        {
            MarkerStyle = ordered ? TextMarkerStyle.Decimal : indent >= 2 ? TextMarkerStyle.Circle : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 0, 0, 10),
            Padding = new Thickness(22, 0, 0, 0)
        };
        if (ordered && int.TryParse(Ordered.Match(first).Groups[2].Value, out var start) && start > 1) list.StartIndex = start;

        while (i < lines.Length)
        {
            var line = lines[i];
            var m = ordered ? Ordered.Match(line) : Bullet.Match(line);
            if (!m.Success || Indent(line) != indent)
            {
                // Bullets with a different marker type at the same depth end this list.
                break;
            }
            var content = m.Groups[3].Value;
            var item = new ListItem();
            var text = new List<string> { content };
            int contentIndent = indent + m.Length - m.Groups[3].Value.Length - m.Groups[1].Value.Length;
            if (contentIndent <= indent) contentIndent = indent + 2;
            i++;
            var children = new List<Block>();
            bool sawBlank = false;
            while (i < lines.Length)
            {
                var next = lines[i];
                if (string.IsNullOrWhiteSpace(next))
                {
                    // A blank line continues the item only if the next content is indented under it.
                    int look = i + 1;
                    while (look < lines.Length && string.IsNullOrWhiteSpace(lines[look])) look++;
                    if (look < lines.Length && Indent(lines[look]) > indent) { sawBlank = true; i = look; continue; }
                    break;
                }
                int nextIndent = Indent(next);
                if (nextIndent > indent && (Bullet.IsMatch(next) || Ordered.IsMatch(next) || Fence.IsMatch(next)))
                {
                    children.AddRange(ParseBlocks(lines, ref i, Math.Min(nextIndent, contentIndent)));
                    continue;
                }
                if (nextIndent <= indent && (Bullet.IsMatch(next) || Ordered.IsMatch(next) || Heading.IsMatch(next) || HorizontalRule.IsMatch(next)))
                    break;
                if (nextIndent <= indent && sawBlank) break;
                if (children.Count > 0)
                {
                    children.AddRange(ParseBlocks(lines, ref i, Math.Min(nextIndent, contentIndent)));
                    continue;
                }
                text.Add(next.Trim());
                i++;
            }
            var task = Regex.Match(text[0], @"^\[([ xX])\]\s+(.*)$");
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
            if (task.Success)
            {
                text[0] = task.Groups[2].Value;
                paragraph.Inlines.Add(new Run(task.Groups[1].Value == " " ? "☐ " : "☑ ") { Foreground = Accent });
            }
            AddInlines(paragraph.Inlines, JoinLines(text));
            item.Blocks.Add(paragraph);
            foreach (var child in children)
            {
                if (child is List nested) nested.Margin = new Thickness(0, 2, 0, 4);
                item.Blocks.Add(child);
            }
            list.ListItems.Add(item);
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i]))
            {
                int look = i + 1;
                while (look < lines.Length && string.IsNullOrWhiteSpace(lines[look])) look++;
                if (look < lines.Length && Indent(lines[look]) == indent &&
                    (ordered ? Ordered.IsMatch(lines[look]) : Bullet.IsMatch(lines[look]))) i = look;
                else break;
            }
        }
        return list;
    }

    // ---------- inline level ----------

    static readonly Regex InlineToken = new(
        @"(?<code>`+)(?<codetext>.+?)\k<code>" +
        @"|!\[(?<imgalt>[^\]]*)\]\((?<imgurl>[^)\s]+)[^)]*\)" +
        @"|\[(?<linktext>(?:[^\[\]]|\[[^\]]*\])+)\]\((?<linkurl>[^)\s]+)(?:\s+""[^""]*"")?\)" +
        @"|<(?<auto>https?://[^>\s]+)>" +
        @"|(?<strong>\*\*|__)(?=\S)(?<strongtext>.+?)(?<=\S)\k<strong>" +
        @"|~~(?=\S)(?<strike>.+?)(?<=\S)~~" +
        @"|(?<![\w*])\*(?=[^\s*])(?<em>[^*]+?)(?<=\S)\*(?![\w*])" +
        @"|(?<![\w])_(?=[^\s_])(?<em2>[^_]+?)(?<=\S)_(?![\w])" +
        @"|(?<bare>https?://[^\s<>()\[\]]+[^\s<>()\[\].,;:!?'""])" +
        @"|(?<![\w/&])#(?<pr>\d{2,6})\b" +
        @"|(?<![\w`])@(?<user>[A-Za-z0-9](?:[A-Za-z0-9-]{0,38}))\b" +
        @"|<(?<tag>/?[a-zA-Z][^>]*)>" +
        @"|\u2028",
        RegexOptions.Compiled);

    void AddInlines(InlineCollection target, string text, int depth = 0)
    {
        int last = 0;
        foreach (Match m in InlineToken.Matches(text))
        {
            if (m.Index > last) target.Add(new Run(Unescape(text[last..m.Index])));
            last = m.Index + m.Length;
            if (m.Value == "\u2028") target.Add(new LineBreak());
            else if (m.Groups["code"].Success)
            {
                target.Add(new Run(" " + m.Groups["codetext"].Value.Trim() + " ")
                {
                    FontFamily = Mono, FontSize = 12.5, Background = CodeBack, Foreground = brush("CodeInk")
                });
            }
            else if (m.Groups["imgurl"].Success)
                target.Add(MakeLink("🖼 " + (m.Groups["imgalt"].Value is { Length: > 0 } alt ? alt : "图片"), m.Groups["imgurl"].Value, depth));
            else if (m.Groups["linkurl"].Success)
                target.Add(MakeLink(m.Groups["linktext"].Value, m.Groups["linkurl"].Value, depth));
            else if (m.Groups["auto"].Success)
                target.Add(MakeLink(m.Groups["auto"].Value, m.Groups["auto"].Value, depth, plain: true));
            else if (m.Groups["strongtext"].Success)
            {
                var bold = new Bold();
                AddInlines(bold.Inlines, m.Groups["strongtext"].Value, depth + 1);
                target.Add(bold);
            }
            else if (m.Groups["strike"].Success)
            {
                var span = new Span { TextDecorations = TextDecorations.Strikethrough };
                AddInlines(span.Inlines, m.Groups["strike"].Value, depth + 1);
                target.Add(span);
            }
            else if (m.Groups["em"].Success || m.Groups["em2"].Success)
            {
                var italic = new Italic();
                AddInlines(italic.Inlines, m.Groups["em"].Success ? m.Groups["em"].Value : m.Groups["em2"].Value, depth + 1);
                target.Add(italic);
            }
            else if (m.Groups["bare"].Success)
                target.Add(MakeLink(ShortUrl(m.Groups["bare"].Value), m.Groups["bare"].Value, depth, plain: true));
            else if (m.Groups["pr"].Success)
                target.Add(MakeLink("#" + m.Groups["pr"].Value, $"{repoUrl}/pull/{m.Groups["pr"].Value}", depth, plain: true));
            else if (m.Groups["user"].Success)
                target.Add(MakeLink("@" + m.Groups["user"].Value, $"https://github.com/{m.Groups["user"].Value}", depth, plain: true));
            // Other HTML tags are dropped.
        }
        if (last < text.Length) target.Add(new Run(Unescape(text[last..])));
    }

    static string ShortUrl(string url)
    {
        var m = Regex.Match(url, @"^https://github\.com/([^/]+/[^/]+)/(pull|issues)/(\d+)");
        if (m.Success) return (m.Groups[1].Value == "ggml-org/llama.cpp" ? "" : m.Groups[1].Value) + "#" + m.Groups[3].Value;
        return url.Length > 70 ? url[..67] + "…" : url;
    }

    static string Unescape(string text) =>
        Regex.Replace(text, @"\\([\\`*_{}\[\]()#+\-.!|>~])", "$1")
            .Replace("&amp;", "&").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&#39;", "'").Replace("&nbsp;", " ");

    bool insideLink;

    Inline MakeLink(string text, string url, int depth, bool plain = false)
    {
        // WPF forbids a Hyperlink inside a Hyperlink: e.g. [#123](url) would auto-link "#123" again.
        if (insideLink) return new Run(Unescape(text));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return new Run(text);
        var link = new Hyperlink { NavigateUri = uri, Foreground = Link, TextDecorations = null, Cursor = System.Windows.Input.Cursors.Hand, ToolTip = uri.AbsoluteUri };
        if (plain || depth > 3) link.Inlines.Add(new Run(text));
        else
        {
            insideLink = true;
            try { AddInlines(link.Inlines, text, depth + 1); }
            finally { insideLink = false; }
        }
        link.RequestNavigate += (_, e) =>
        {
            try { Releases.OpenInBrowser(e.Uri.AbsoluteUri); } catch (Exception) { }
            e.Handled = true;
        };
        link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
        link.MouseLeave += (_, _) => link.TextDecorations = null;
        return link;
    }
}
