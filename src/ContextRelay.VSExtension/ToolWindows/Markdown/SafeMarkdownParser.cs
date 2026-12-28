using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace ContextRelay.VSExtension.ToolWindows.Markdown;

internal enum MarkdownBlockKind
{
    Heading,
    Paragraph,
    ListItem,
    Code,
    Rule,
    Table
}

/// <summary>
/// One flattened display block. Remote UI cannot use recursive templates, so nesting is carried as
/// depths (list indent, quote depth) that the template turns into margins and a quote rule.
/// </summary>
internal sealed class MarkdownBlock
{
    public MarkdownBlockKind Kind { get; init; }

    /// <summary>Heading level, clamped to 1-3.</summary>
    public int Level { get; init; }

    public string Text { get; init; } = string.Empty;

    /// <summary>List nesting depth, 0-2 (three levels; deeper items stay at the last level).</summary>
    public int ListDepth { get; init; }

    public string ListMarker { get; init; } = string.Empty;

    /// <summary>Block quote depth, 0-3.</summary>
    public int QuoteDepth { get; init; }

    /// <summary>The fenced code language, if any.</summary>
    public string Language { get; init; } = string.Empty;
}

internal sealed class MarkdownLink
{
    public string Text { get; init; } = string.Empty;

    public string Url { get; init; } = string.Empty;
}

internal sealed class MarkdownDocumentModel
{
    public IReadOnlyList<MarkdownBlock> Blocks { get; init; } = Array.Empty<MarkdownBlock>();

    /// <summary>Distinct https links that passed the safety check, in order of appearance.</summary>
    public IReadOnlyList<MarkdownLink> Links { get; init; } = Array.Empty<MarkdownLink>();
}

/// <summary>
/// Turns an answer into plain-text display blocks. HTML is disabled and tags are dropped, images keep
/// only their alt text (nothing is fetched), emphasis becomes plain text, and link bodies keep only
/// their text while safe https targets are collected for separate open buttons.
/// </summary>
internal static class SafeMarkdownParser
{
    internal const int MaxListDepth = 2;
    internal const int MaxQuoteDepth = 3;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .DisableHtml()
        .Build();

    // Only known HTML element names are stripped. Other angle-bracket text, such as List<string>
    // and comparisons, remains ordinary prose. Attributes may contain formatting but cannot cross
    // a line break, which keeps comparisons on adjacent lines from being consumed as one tag.
    private const string HtmlElementNames = "a|abbr|address|area|article|aside|audio|b|base|bdi|bdo|blockquote|body|br|button|canvas|caption|cite|code|col|colgroup|data|datalist|dd|del|details|dfn|dialog|div|dl|dt|em|embed|fieldset|figcaption|figure|footer|form|h1|h2|h3|h4|h5|h6|head|header|hr|html|i|iframe|img|input|ins|kbd|label|legend|li|link|main|map|mark|menu|meta|meter|nav|noscript|object|ol|optgroup|option|output|p|param|picture|pre|progress|q|rp|rt|ruby|s|samp|script|search|section|select|slot|small|source|span|strong|style|sub|summary|sup|svg|table|tbody|td|template|textarea|tfoot|th|thead|time|title|tr|track|u|ul|var|video|wbr|[a-z][a-z0-9]*-[a-z0-9-]+";
    private const char ProtectedValueMarker = '\uE000';
    private const char ProtectedValueEndMarker = '\uE001';
    private static readonly Regex HtmlTagPattern = new(
        $@"</?(?<name>{HtmlElementNames})(?:[ \t](?:[^<>\r\n""']|""[^""\r\n]*""|'[^'\r\n]*')*)?/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static MarkdownDocumentModel Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return new MarkdownDocumentModel();
        }

        var document = Markdig.Markdown.Parse(markdown!, Pipeline);
        var context = new ParseContext();
        foreach (var block in document)
        {
            AddBlock(block, context, listDepth: -1, quoteDepth: 0);
        }

        return new MarkdownDocumentModel { Blocks = context.Blocks, Links = context.Links };
    }

    private static void AddBlock(Block block, ParseContext context, int listDepth, int quoteDepth)
    {
        switch (block)
        {
            case HeadingBlock heading:
                context.Blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Heading,
                    Level = Math.Clamp(heading.Level, 1, 3),
                    Text = RenderInlines(heading.Inline, context),
                    QuoteDepth = quoteDepth
                });
                break;
            case ParagraphBlock paragraph:
                AddText(context, RenderInlines(paragraph.Inline, context), listDepth, quoteDepth, marker: string.Empty);
                break;
            case FencedCodeBlock fenced:
                context.Blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Code,
                    Text = GetCodeText(fenced),
                    Language = fenced.Info?.Trim() ?? string.Empty,
                    ListDepth = Math.Max(0, listDepth),
                    QuoteDepth = quoteDepth
                });
                break;
            case CodeBlock code:
                context.Blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Code,
                    Text = GetCodeText(code),
                    ListDepth = Math.Max(0, listDepth),
                    QuoteDepth = quoteDepth
                });
                break;
            case ThematicBreakBlock:
                context.Blocks.Add(new MarkdownBlock { Kind = MarkdownBlockKind.Rule, QuoteDepth = quoteDepth });
                break;
            case Table table:
                context.Blocks.Add(new MarkdownBlock
                {
                    Kind = MarkdownBlockKind.Table,
                    Text = RenderTable(table, context),
                    QuoteDepth = quoteDepth
                });
                break;
            case QuoteBlock quote:
                foreach (var child in quote)
                {
                    AddBlock(child, context, listDepth, Math.Min(quoteDepth + 1, MaxQuoteDepth));
                }

                break;
            case ListBlock list:
                AddList(list, context, Math.Min(listDepth + 1, MaxListDepth), quoteDepth);
                break;
            case ContainerBlock container:
                foreach (var child in container)
                {
                    AddBlock(child, context, listDepth, quoteDepth);
                }

                break;
            case LeafBlock leaf:
                AddText(context, leaf.Inline is not null ? RenderInlines(leaf.Inline, context) : GetCodeText(leaf), listDepth, quoteDepth, marker: string.Empty);
                break;
        }
    }

    private static void AddList(ListBlock list, ParseContext context, int depth, int quoteDepth)
    {
        var number = 1;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start))
        {
            number = start;
        }

        foreach (var child in list)
        {
            if (child is not ListItemBlock item)
            {
                continue;
            }

            var marker = list.IsOrdered ? string.Create(CultureInfo.InvariantCulture, $"{number}.") : "•";
            number++;
            var markerUsed = false;
            foreach (var itemChild in item)
            {
                if (!markerUsed && itemChild is ParagraphBlock paragraph)
                {
                    AddText(context, RenderInlines(paragraph.Inline, context), depth, quoteDepth, marker);
                    markerUsed = true;
                    continue;
                }

                if (!markerUsed)
                {
                    // An item that starts with a nested list or code block still shows its marker
                    // before any child rows are appended.
                    AddText(context, string.Empty, depth, quoteDepth, marker);
                    markerUsed = true;
                }

                AddBlock(itemChild, context, depth, quoteDepth);
            }

            if (!markerUsed)
            {
                AddText(context, string.Empty, depth, quoteDepth, marker);
            }
        }
    }

    private static void AddText(ParseContext context, string text, int listDepth, int quoteDepth, string marker)
    {
        var isListItem = listDepth >= 0;
        if (!isListItem && string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        context.Blocks.Add(new MarkdownBlock
        {
            Kind = isListItem ? MarkdownBlockKind.ListItem : MarkdownBlockKind.Paragraph,
            Text = text,
            ListDepth = Math.Max(0, listDepth),
            ListMarker = marker,
            QuoteDepth = quoteDepth
        });
    }

    private static string RenderInlines(ContainerInline? container, ParseContext context)
    {
        if (container is null)
        {
            return string.Empty;
        }

        var rendered = new StringBuilder();
        var pending = new StringBuilder();
        var protectedValues = new List<string>();
        AppendInlines(container, pending, rendered, protectedValues, context);
        var result = rendered.Append(StripTags(pending.ToString())).ToString();
        return RestoreProtectedValues(result, protectedValues).Trim();
    }

    // Markdig can split a tag across emphasis nodes. Accumulate ordinary text across those nodes,
    // but flush it before code or an independently rendered link label so neither is stripped twice.
    private static void AppendInlines(
        ContainerInline container,
        StringBuilder pending,
        StringBuilder rendered,
        ICollection<string> protectedValues,
        ParseContext context)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    pending.Append(EscapeProtectedValueMarker(literal.Content.ToString()));
                    break;
                case CodeInline code:
                    rendered.Append(StripTags(pending.ToString()));
                    pending.Clear();
                    rendered.Append('`').Append(EscapeProtectedValueMarker(code.Content.ToString())).Append('`');
                    break;
                case LineBreakInline:
                    pending.Append('\n');
                    break;
                case HtmlEntityInline entity:
                    AppendProtectedValue(pending, protectedValues, entity.Transcoded.ToString());
                    break;
                case HtmlInline:
                    break;
                case AutolinkInline autolink:
                    AppendProtectedValue(pending, protectedValues, autolink.Url);
                    if (!autolink.IsEmail)
                    {
                        context.AddLink(autolink.Url, autolink.Url);
                    }

                    break;
                case LinkInline link:
                    rendered.Append(StripTags(pending.ToString()));
                    pending.Clear();
                    var text = RenderInlines(link, context);
                    if (link.IsImage)
                    {
                        // Alt text only; the image is never fetched.
                        rendered.Append(EscapeProtectedValueMarker(text));
                        break;
                    }

                    rendered.Append(EscapeProtectedValueMarker(text.Length > 0 ? text : link.Url ?? string.Empty));
                    context.AddLink(text.Length > 0 ? text : link.Url ?? string.Empty, link.Url);
                    break;
                case ContainerInline nested:
                    AppendInlines(nested, pending, rendered, protectedValues, context);
                    break;
            }
        }
    }

    private static string RenderTable(Table table, ParseContext context)
    {
        var rows = new List<string[]>();
        var headerRows = 0;
        foreach (var rowBlock in table)
        {
            if (rowBlock is not TableRow row)
            {
                continue;
            }

            var cells = row
                .OfType<TableCell>()
                .Select(cell => string.Join(" ", cell.OfType<ParagraphBlock>().Select(paragraph => RenderInlines(paragraph.Inline, context))).Replace('\n', ' '))
                .ToArray();
            rows.Add(cells);
            if (row.IsHeader)
            {
                headerRows = rows.Count;
            }
        }

        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var columnCount = rows.Max(row => row.Length);
        var widths = new int[columnCount];
        foreach (var row in rows)
        {
            for (var column = 0; column < row.Length; column++)
            {
                widths[column] = Math.Max(widths[column], GetDisplayWidth(row[column]));
            }
        }

        var builder = new StringBuilder();
        for (var index = 0; index < rows.Count; index++)
        {
            AppendTableRow(builder, rows[index], widths);
            if (index + 1 == headerRows)
            {
                AppendTableRow(builder, widths.Select(width => new string('-', Math.Max(width, 1))).ToArray(), widths);
            }
        }

        return builder.ToString().TrimEnd('\n');
    }

    private static void AppendTableRow(StringBuilder builder, IReadOnlyList<string> cells, IReadOnlyList<int> widths)
    {
        builder.Append("| ");
        for (var column = 0; column < widths.Count; column++)
        {
            var cell = column < cells.Count ? cells[column] : string.Empty;
            builder.Append(cell).Append(' ', Math.Max(0, widths[column] - GetDisplayWidth(cell)));
            builder.Append(column + 1 < widths.Count ? " | " : " |");
        }

        builder.Append('\n');
    }

    private static string GetCodeText(LeafBlock block)
    {
        var lines = block.Lines.Lines?
            .Take(block.Lines.Count)
            .Select(line => line.Slice.ToString())
            ?? Enumerable.Empty<string>();
        return string.Join("\n", lines).TrimEnd('\n', '\r');
    }

    private static string StripTags(string text) => HtmlTagPattern.Replace(text, static match =>
        string.Equals(match.Groups["name"].Value, "br", StringComparison.OrdinalIgnoreCase) ? "\n" : string.Empty);

    private static void AppendProtectedValue(
        StringBuilder pending,
        ICollection<string> protectedValues,
        string value)
    {
        // The numbered marker keeps decoded entities from being mistaken for markup. Literal
        // private-use markers are doubled before scanning so they cannot collide with this token.
        var token = string.Concat(ProtectedValueMarker, protectedValues.Count.ToString(CultureInfo.InvariantCulture), ProtectedValueEndMarker);
        protectedValues.Add(value);
        pending.Append(token);
    }

    private static string EscapeProtectedValueMarker(string value) =>
        value.Replace(ProtectedValueMarker.ToString(), new string(ProtectedValueMarker, 2), StringComparison.Ordinal);

    private static string RestoreProtectedValues(string text, IReadOnlyList<string> protectedValues)
    {
        var builder = new StringBuilder(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != ProtectedValueMarker)
            {
                builder.Append(text[index]);
                continue;
            }

            if (index + 1 < text.Length && text[index + 1] == ProtectedValueMarker)
            {
                builder.Append(ProtectedValueMarker);
                index++;
                continue;
            }

            var end = text.IndexOf(ProtectedValueEndMarker, index + 1);
            if (end > index + 1 && int.TryParse(text.AsSpan(index + 1, end - index - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var valueIndex) &&
                valueIndex >= 0 && valueIndex < protectedValues.Count)
            {
                builder.Append(protectedValues[valueIndex]);
                index = end;
                continue;
            }

            builder.Append(text[index]);
        }

        return builder.ToString();
    }

    private static int GetDisplayWidth(string text)
    {
        var width = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            {
                continue;
            }

            width += IsWideCharacter(rune.Value) ? 2 : 1;
        }

        return width;
    }

    private static bool IsWideCharacter(int value) =>
        value is >= 0x1100 and <= 0x115F or
        0x2329 or 0x232A or
        >= 0x2E80 and <= 0x303E or
        >= 0x3040 and <= 0xA4CF or
        >= 0xAC00 and <= 0xD7A3 or
        >= 0xF900 and <= 0xFAFF or
        >= 0xFE10 and <= 0xFE19 or
        >= 0xFE30 and <= 0xFE6F or
        >= 0xFF01 and <= 0xFF60 or
        >= 0xFFE0 and <= 0xFFE6 or
        >= 0x1F300 and <= 0x1FAFF or
        >= 0x20000 and <= 0x3FFFD;

    private sealed class ParseContext
    {
        private readonly HashSet<string> linkUrls = new(StringComparer.Ordinal);

        public List<MarkdownBlock> Blocks { get; } = new();

        public List<MarkdownLink> Links { get; } = new();

        public void AddLink(string text, string? url)
        {
            if (SafeLinks.TryGetOpenableUrl(url, out var openableUrl) && linkUrls.Add(openableUrl))
            {
                Links.Add(new MarkdownLink { Text = string.IsNullOrWhiteSpace(text) ? openableUrl : text.Trim(), Url = openableUrl });
            }
        }
    }
}
