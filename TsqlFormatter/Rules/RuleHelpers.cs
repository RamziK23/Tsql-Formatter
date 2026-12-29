using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using TsqlFormatter.Core;
using TsqlFormatter.Formatting;

namespace TsqlFormatter.Rules
{

internal static class RuleHelpers
{
    public const string Tab = "\t";

    public static string Tabs(int n) => new string('\t', n);

    /// <summary>
    /// Rule 2.15: joins type/identifier tokens with smart spacing.
    /// Keywords are lowercased. No space before '(' or ')' or ','; one space after ','.
    /// Examples: [varchar, (, 50, )] -> "varchar(50)";  [decimal, (, 18, ,, 2, )] -> "decimal(18, 2)".
    /// </summary>
    public static string EmitTypeTokens(System.Collections.Generic.IEnumerable<Token> tokens)
    {
        var sb = new System.Text.StringBuilder();
        Token? prev = null;
        foreach (var t in tokens)
        {
            string val = t.Type == TokenType.Keyword ? t.Value.ToLowerInvariant() : t.Value;

            if (prev != null)
            {
                bool noSpaceBefore =
                    t.Type == TokenType.LeftParen  ||
                    t.Type == TokenType.RightParen ||
                    t.Type == TokenType.Comma      ||
                    // A dotted name is one word: "references dbo.Accounts(id)", not "dbo . Accounts".
                    t.Type == TokenType.Dot;
                bool prevOpensGroup = prev.Type == TokenType.LeftParen || prev.Type == TokenType.Dot;
                bool prevIsComma    = prev.Type == TokenType.Comma;
                // "declare @t table (id int)": TABLE is a keyword, not a function —
                // keep the conventional space before its column-list paren.
                bool prevIsTableKeyword = prev.Type == TokenType.Keyword
                    && prev.Value.Equals("TABLE", StringComparison.OrdinalIgnoreCase);

                if (prevIsComma)            sb.Append(' ');   // "18, 2"
                else if (t.Type == TokenType.LeftParen && prevIsTableKeyword) sb.Append(' ');
                else if (noSpaceBefore)     { }               // no space before ( ) ,
                else if (prevOpensGroup)    { }               // no space right after (
                else                        sb.Append(' ');   // normal token gap
            }
            sb.Append(val);
            prev = t;
        }
        return sb.ToString();
    }

    // ─── Expression emitter ─────────────────────────────────────────────────

    public static string EmitExpr(AstNode node, FormatterEngine engine, int indent = 0)
    {
        return node switch
        {
            LiteralNode   l => EmitLiteral(l, indent),
            ColumnRefNode c => EmitColumnRef(c),
            BinaryExprNode b => EmitBinary(b, engine, indent),
            ParenExprNode p => $"({EmitExpr(p.Inner, engine, indent)})",
            ConditionGroupNode cg => EmitConditionGroup(cg, engine, indent),
            OrderByItemNode ob => ob.TrailingComment != null
                                  ? AppendTrailing(EmitExpr(ob.Expression, engine, indent)
                                        + (ob.Direction != null ? " " + ob.Direction : ""), ob.TrailingComment)
                                  : EmitExpr(ob.Expression, engine, indent)
                                        + (ob.Direction != null ? " " + ob.Direction : ""),
            // A list item's own comments are rendered by the clause emitter (they need the
            // clause's indent); reached from elsewhere, only the expression matters.
            ListItemNode li => EmitExpr(li.Expression, engine, indent),
            InExprNode    i => EmitIn(i, engine, indent),
            BetweenExprNode bt => EmitBetween(bt, engine, indent),
            LikeExprNode  lk => EmitLike(lk, engine, indent),
            IsNullExprNode isn => EmitIsNull(isn, engine, indent),
            SubQueryNode  sq => EmitSubQuery(sq, engine, indent),
            WindowSpecNode ws => EmitOver(ws, engine, indent),
            FunctionCallNode fn => EmitFunction(fn, engine, indent),
            CaseExprNode  ce => EmitCase(ce, engine, indent),
            InValueGroupNode grp => grp.LeadingBlockComment
                                    + string.Join(", ", grp.Values.Select(v => EmitExpr(v, engine, indent))),
            NotExprNode n => $"not {EmitExpr(n.Inner, engine, indent)}",
            // A sign binds to its operand with no gap: "+14", "-(a + b)".
            UnaryExprNode u => $"{u.Op.Value}{EmitExpr(u.Operand, engine, indent)}",
            // Comments glued around an operand stay glued, exactly as written.
            InlineCommentedNode ic => $"{ic.Before}{EmitExpr(ic.Inner, engine, indent)}{ic.After}",
            RawTokensNode rt => EmitRawTokens(rt.Tokens),
            _ => engine.Format(node, indent)
        };
    }

    /// <summary>
    /// Joins raw tokens with smart spacing (no space around '(' ')' ',' '.', one space
    /// after ','), lowercasing keywords and function names (identifier immediately before
    /// '('). Whitespace/newline tokens are ignored. Shared by raw statements (RawTokensRule)
    /// and window/OVER specs so both render "order by a.[Id]" rather than "ORDER BY a . [Id]".
    /// </summary>
    /// <param name="indent">Indent of the line the tokens are placed on; a multi-line string
    /// literal among them is re-indented to it (rule `dynsql`).</param>
    public static string EmitRawTokens(IEnumerable<Token> tokens, int indent = 0)
    {
        var toks = tokens
            .Where(t => t.Type is not (TokenType.Whitespace or TokenType.Newline))
            .ToList();

        var sb = new System.Text.StringBuilder();
        Token? previousCode = null;
        for (int i = 0; i < toks.Count; i++)
        {
            var t = toks[i];

            // An identifier right before '(' is read as a function name and lowercased — but only
            // a bare one. A qualified name keeps its case (the rule functions follow everywhere),
            // and a name after ON is the target of "create index … on dbo.T (a, b)", a table, not
            // a call: lowercasing it rewrote the table's name.
            bool isFunction = t.Type == TokenType.Identifier
                && i + 1 < toks.Count && toks[i + 1].Type == TokenType.LeftParen
                && previousCode?.Type != TokenType.Dot && previousCode?.IsKeyword("ON") != true;
            if (t.Type is not (TokenType.LineComment or TokenType.BlockComment)) previousCode = t;
            string val = t.Type == TokenType.Keyword || isFunction ? t.Value.ToLowerInvariant() : t.Value;
            if (t.Type == TokenType.StringLiteral && IsSqlArgument(toks, i))
                val = ReindentStringLiteral(val, indent);

            if (i > 0)
            {
                var prev = toks[i - 1];
                bool noSpaceBefore = t.Type is TokenType.LeftParen or TokenType.RightParen
                                            or TokenType.Comma or TokenType.Dot
                                            or TokenType.Semicolon;
                if (t.Type == TokenType.BlockComment)
                {
                    // A size comment written flush with its type stays flush.
                    bool glued = prev.Type is TokenType.Identifier or TokenType.Keyword or TokenType.NumberLiteral
                        && !prev.IsKeyword("ON") && prev.Line == t.Line && prev.Column + prev.Value.Length == t.Column;
                    if (!glued) sb.Append(' ');
                }
                else if (prev.Type == TokenType.Comma)                         sb.Append(' ');  // "a, b"
                else if (noSpaceBefore)                                        { }               // before ( ) , .
                else if (prev.Type is TokenType.LeftParen or TokenType.Dot)    { }               // after ( or .
                else                                                           sb.Append(' ');   // normal gap
            }
            sb.Append(val);
        }
        return sb.ToString();
    }

    // Only the statement argument contains SQL. Subsequent parameters may be data.
    private static bool IsSqlArgument(List<Token> tokens, int i)
    {
        if (i < 2) return false;
        if (!tokens[0].IsKeyword("EXEC") && !tokens[0].IsKeyword("EXECUTE")) return false;
        return (i == 2 && tokens[1].Type == TokenType.LeftParen)
            || (tokens[i - 1].Value.Equals("sp_executesql", StringComparison.OrdinalIgnoreCase)
                && !tokens.Take(i).Any(t => t.Type == TokenType.Comma));
    }

    private static string EmitLiteral(LiteralNode l, int indent, bool dynamicSql = false)
    {
        // Only keyword literals are case-normalized; a string's content is the author's, except
        // for the indentation of a multi-line one (rule `dynsql`).
        var text = l.Token.Type == TokenType.Keyword ? l.Token.Value.ToLowerInvariant() : l.Token.Value;
        if (dynamicSql && l.Token.Type == TokenType.StringLiteral) text = ReindentStringLiteral(text, indent);
        // A comment the author glued to a VALUE stays glued to it (rule `blockcmt`); the space
        // rule applies to comments that trail a clause, not a literal.
        return l.TrailingComment != null ? $"{text}{TrailingCommentSuffix(l.TrailingComment)}" : text;
    }

    /// <summary>
    /// Re-indents a multi-line string literal — dynamic SQL, an OPENQUERY remote query — so its
    /// lines line up under the line the literal starts on instead of hanging at whatever column
    /// they had in the source. The lines keep their layout RELATIVE to each other: the common
    /// leading whitespace of the continuation lines is replaced by <paramref name="indent"/>
    /// tabs, so deeper-indented lines stay deeper. Applying it twice changes nothing, since the
    /// common indent is then exactly what it puts there.
    /// </summary>
    public static string ReindentStringLiteral(string text, int indent)
    {
        if (text.IndexOf('\n') < 0) return text;
        var lines = text.Split('\n');

        // The common leading whitespace of every non-blank line after the first.
        string? common = null;
        for (int i = 1; i < lines.Length && common != ""; i++)
        {
            var core = Core(lines[i]);
            if (core.Trim().Length == 0) continue;          // blank lines say nothing about it
            var lead = core.Substring(0, core.Length - core.TrimStart(' ', '\t').Length);
            common = common == null ? lead : CommonPrefix(common, lead);
        }
        if (common == null) return text;                     // nothing but blank lines below

        var tabs = Tabs(indent);
        var sb = new System.Text.StringBuilder(lines[0]);
        for (int i = 1; i < lines.Length; i++)
        {
            sb.Append('\n');
            var line = lines[i];
            var cr   = line.EndsWith("\r") ? "\r" : "";
            var core = Core(line);
            // A blank line carries no text, so it carries no indentation either.
            sb.Append(core.Trim().Length == 0 ? cr : tabs + core.Substring(common.Length) + cr);
        }
        return sb.ToString();

        static string Core(string line) => line.EndsWith("\r") ? line.Substring(0, line.Length - 1) : line;
    }

    private static string CommonPrefix(string a, string b)
    {
        int n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
        return a.Substring(0, n);
    }

    /// <summary>
    /// Renders a trailing comment. A /* */ block comment is transparent — it glues directly
    /// to the preceding text with no separator and no tabs. A -- line comment is offset by
    /// two tabs (the established trailing-comment gap).
    /// </summary>
    public static string TrailingCommentSuffix(string comment) =>
        comment.StartsWith("/*") ? comment : $"{Tabs(2)}{comment}";

    /// <summary>
    /// Renders a comment that CLOSES a line it did not end in the source — after "select", after
    /// a WHEN condition — where the author had written a space in front of it. A /* */ comment
    /// keeps that single space; a -- comment takes the usual two-tab trailing gap.
    /// </summary>
    public static string LineClosingCommentSuffix(string comment) =>
        comment.StartsWith("/*") ? $" {comment}" : $"{Tabs(2)}{comment}";

    /// <summary>See <see cref="CommentText.AsInline"/>: a comment with code behind it on the
    /// same line is rendered as a /* */ comment, whatever the author wrote.</summary>
    public static string AsInlineComment(string comment) => CommentText.AsInline(comment);

    /// <summary>
    /// Appends a trailing comment to text that is already built: a -- comment two tabs out, a
    /// /* */ comment after a single space (nothing at the start of a line).
    /// </summary>
    public static string AppendTrailing(string text, string comment) =>
        text + TrailingSeparator(text.Length > 0 ? text[text.Length - 1] : '\n', comment) + comment;

    /// <summary>
    /// Same, but keeps a /* */ comment the author wrote glued to the code glued ("into #wru/*n*/").
    /// The source decides: with a space in front it keeps the space, without one it stays flush.
    /// </summary>
    public static string AppendTrailing(string text, string comment, bool glued) =>
        glued && comment.StartsWith("/*") ? text + comment : AppendTrailing(text, comment);

    /// <summary>Same, appending to a StringBuilder that already holds the line.</summary>
    public static void AppendTrailing(System.Text.StringBuilder sb, string comment)
    {
        sb.Append(TrailingSeparator(sb.Length > 0 ? sb[sb.Length - 1] : '\n', comment));
        sb.Append(comment);
    }

    /// <summary>
    /// What separates a trailing comment from the text before it. A -- comment always takes the
    /// two-tab gap. A /* */ comment glues to a separator it annotates — a comma or an opening
    /// paren — and takes a single space after anything else; at the start of a line it needs
    /// nothing.
    /// </summary>
    private static string TrailingSeparator(char last, string comment)
    {
        if (!comment.StartsWith("/*")) return Tabs(2);
        // Nothing to separate from at the start of a line; a single space everywhere else,
        // including right after a comma or an opening paren.
        return last is '\n' or '\t' or ' ' ? "" : " ";
    }

    /// <summary>
    /// Splits a column's leading comments into two rendered parts: comments that take their own
    /// line above the column (prefixed by <paramref name="linePrefix"/>, ending in a newline) and
    /// comments glued inline before the expression. A -- comment always takes its own line, or the
    /// expression would be commented out; a /* */ comment glues only when the author wrote no line
    /// break after it, so the layout they chose survives.
    /// </summary>
    public static (string lineLead, string blockLead) SplitLeadingComments(
        System.Collections.Generic.List<LeadingComment> comments, string linePrefix)
    {
        var line = new System.Text.StringBuilder();
        var block = new System.Text.StringBuilder();
        foreach (var c in comments)
        {
            if (c.Text.StartsWith("/*") && !c.BreakAfter) block.Append(c.Text).Append(' ');
            else                                          line.Append(linePrefix).Append(c.Text).Append('\n');
        }
        return (line.ToString(), block.ToString());
    }

    public static (string lineLead, string blockLead) SplitLeadingComments(
        System.Collections.Generic.List<string> comments, string linePrefix)
    {
        var line = new System.Text.StringBuilder();
        var block = new System.Text.StringBuilder();
        foreach (var c in comments)
        {
            // A /* */ comment glues inline only while it fits on one line. One that spans lines
            // (a commented-out block of columns, say) keeps its own lines — glued, it would drag
            // the column onto the comment's closing line.
            bool inlineBlock = c.StartsWith("/*") && !c.Contains('\n');
            if (inlineBlock) block.Append(c).Append(' ');
            else             line.Append(linePrefix).Append(c).Append('\n');
        }
        return (line.ToString(), block.ToString());
    }

    private static string EmitColumnRef(ColumnRefNode c)
    {
        var text = string.Join("", c.Parts.Select(p =>
            p.Type == TokenType.Keyword ? p.Value.ToLowerInvariant() : p.Value));
        return c.TrailingComment != null ? $"{text}{TrailingCommentSuffix(c.TrailingComment)}" : text;
    }

    // Legacy SQL builders also use arbitrary variable names. Restrict that
    // convention to concatenations with separate opening and closing lines.
    private static bool IsMultilineBuilder(AstNode node)
    {
        static string? LiteralText(AstNode value)
        {
            while (value is InlineCommentedNode commented) value = commented.Inner;
            return value is LiteralNode l && l.Token.Type == TokenType.StringLiteral ? l.Token.Value : null;
        }

        if (node is not BinaryExprNode sum || sum.Op.Type != TokenType.Plus
            || LiteralText(sum.Right) is not string last) return false;

        var end = last[..^1].TrimEnd(' ', '\t');
        if (!end.EndsWith("\n", StringComparison.Ordinal)) return false;

        node = sum.Left;
        while (node is BinaryExprNode part && part.Op.Type == TokenType.Plus)
        {
            if (StartsOnNewLine(part.Right)) return true;
            node = part.Left;
        }
        return StartsOnNewLine(node);

        static bool StartsOnNewLine(AstNode value)
        {
            if (LiteralText(value) is not string text) return false;
            int start = text.IndexOf('\'') + 1;
            return start < text.Length && text[start] is '\r' or '\n';
        }
    }

    public static string EmitInitializer(AstNode node, FormatterEngine engine, int indent, string target)
        => target.Equals("@sql", StringComparison.OrdinalIgnoreCase) || IsMultilineBuilder(node)
            ? EmitSqlFragment(node, engine, indent)
            : EmitExpr(node, engine, indent);

    private static string EmitSqlFragment(AstNode node, FormatterEngine engine, int indent) =>
        node switch
        {
            InlineCommentedNode c => $"{c.Before}{EmitSqlFragment(c.Inner, engine, indent)}{c.After}",
            LiteralNode literal => EmitLiteral(literal, indent, dynamicSql: true),
            BinaryExprNode sum when sum.Op.Type == TokenType.Plus => EmitBinary(sum, engine, indent, sqlFragments: true),
            _ => EmitExpr(node, engine, indent)
        };

    private static string EmitBinary(BinaryExprNode b, FormatterEngine engine, int indent, bool sqlFragments = false)
    {
        var left = sqlFragments ? EmitSqlFragment(b.Left, engine, indent) : EmitExpr(b.Left, engine, indent);
        var right = sqlFragments ? EmitSqlFragment(b.Right, engine, indent) : EmitExpr(b.Right, engine, indent);
        return JoinBinary(b, left, right);
    }

    public static string EmitAssignment(BinaryExprNode assignment, FormatterEngine engine, int indent)
    {
        var target = EmitExpr(assignment.Left, engine, indent);
        return JoinBinary(assignment, target, EmitInitializer(assignment.Right, engine, indent, target));
    }

    private static string JoinBinary(BinaryExprNode b, string left, string right)
    {
        // The parser normalizes keyword operators word by word. Their
        // intervening comments must keep the original spelling.
        var op = b.Op.Value;
        // A /* */ comment written in place of the space before the operator stays there.
        var cmt = b.OpLeadingComment != null ? $"{b.OpLeadingComment} " : "";
        return $"{left} {cmt}{op} {right}";
    }

    private static string EmitIn(InExprNode i, FormatterEngine engine, int indent)
    {
        var left = EmitExpr(i.Left, engine, indent);
        var not  = i.Negated ? "not in" : "in";

        // Rule 2.4: IN (subquery) — subquery on the next line, +1 tab, closing paren aligned.
        if (i.SubQuery != null)
        {
            return $"{left} {not} {EmitSubQuery(i.SubQuery, engine, indent)}";
        }

        if (!i.HasComments)
        {
            var vals = string.Join(", ", i.Values.Select(v => EmitExpr(v, engine, indent)));
            return $"{left} {not} ({vals})";
        }

        // Commented IN list — comma before comment, each value/group on its own line
        string ValueLine(AstNode v, int idx)
        {
            string comma = idx == i.Values.Count - 1 ? "" : ",";

            if (v is CommentedValueNode cv)
                return AppendTrailing($"{Tabs(indent + 1)}{EmitExpr(cv.Value, engine, indent)}{comma}",
                                      cv.TrailingComment!);

            if (v is InValueGroupNode grp)
            {
                // Multiple values sharing one comment
                var vals = string.Join(", ", grp.Values.Select(gv => EmitExpr(gv, engine, indent)));
                string leading  = grp.LeadingBlockComment  != null ? grp.LeadingBlockComment  : "";
                var text = $"{Tabs(indent + 1)}{leading}{vals}{comma}";
                return grp.TrailingLineComment != null ? AppendTrailing(text, grp.TrailingLineComment) : text;
            }

            return $"{Tabs(indent + 1)}{EmitExpr(v, engine, indent)}{comma}";
        }

        var inLines = new List<string>();
        for (int idx = 0; idx <= i.Values.Count; idx++)
        {
            if (i.StandaloneComments.TryGetValue(idx, out var comments))
                foreach (var comment in comments) inLines.Add(Tabs(indent + 1) + comment);
            if (idx < i.Values.Count) inLines.Add(ValueLine(i.Values[idx], idx));
        }
        return $"{left} {not} (\n{string.Join("\n", inLines)}\n{Tabs(indent)})";
    }

    /// <summary>
    /// Renders a window function's OVER clause: the keyword on its own line one tab in, each
    /// PARTITION BY / ORDER BY item on a line of its own one tab further, the closing paren back
    /// at the OVER's indent — so a long window spec reads as a list, like every other list here.
    /// </summary>
    private static string EmitOver(AstNode over, FormatterEngine engine, int indent,
                                   string keyword = "over")
    {
        // A spec the parser could not break down stays inline, as before.
        if (over is not WindowSpecNode w) return $" {keyword} ({EmitExpr(over, engine, indent)})";

        var t1 = Tabs(indent + 1);
        var t2 = Tabs(indent + 2);
        var t3 = Tabs(indent + 3);
        var sb = new System.Text.StringBuilder();
        sb.Append($"\n{t1}{keyword} (");
        foreach (var c in w.LeadingComments) sb.Append($"\n{t2}{c}");
        AppendWindowList(sb, "partition by", w.PartitionBy, engine, t2, t3, indent + 3);
        AppendWindowList(sb, "order by",     w.OrderBy,     engine, t2, t3, indent + 3);
        // A line comment ends the current frame fragment. Keep any following SQL
        // on a fresh line so it cannot become part of the comment.
        var fragment = new List<Token>();
        foreach (var token in w.Frame)
        {
            if (token.Type is TokenType.Whitespace or TokenType.Newline) continue;
            if (token.Type != TokenType.LineComment)
            {
                fragment.Add(LowerFrameWord(token));
                continue;
            }

            if (fragment.Count > 0) sb.Append($"\n{t2}{EmitRawTokens(fragment)}");
            if (fragment.Count > 0 && fragment[^1].Line == token.Line)
                AppendTrailing(sb, token.Value);
            else
                sb.Append($"\n{t2}{token.Value}");
            fragment.Clear();
        }
        if (fragment.Count > 0) sb.Append($"\n{t2}{EmitRawTokens(fragment)}");
        sb.Append($"\n{t1})");
        return sb.ToString();
    }

    /// <summary>
    /// The words of a window frame clause are fixed vocabulary, not identifiers, so they go to
    /// lower case like every other keyword. They are not in the lexer's keyword list because
    /// "row", "range" and "current" are perfectly good column names elsewhere.
    /// </summary>
    private static readonly System.Collections.Generic.HashSet<string> FrameWords =
        new(StringComparer.OrdinalIgnoreCase)
        { "rows", "range", "between", "and", "unbounded", "preceding", "following", "current", "row" };

    private static Token LowerFrameWord(Token t) =>
        t.Type is TokenType.Identifier or TokenType.Keyword && FrameWords.Contains(t.Value)
            ? new Token(t.Type, t.Value.ToLowerInvariant(), t.Line, t.Column)
            : t;

    private static void AppendWindowList(System.Text.StringBuilder sb, string keyword,
        List<AstNode> items, FormatterEngine engine, string keywordIndent, string itemIndent, int indent)
    {
        if (items.Count == 0) return;
        sb.Append($"\n{keywordIndent}{keyword}");
        for (int i = 0; i < items.Count; i++)
        {
            sb.Append($"\n{itemIndent}{EmitExpr(items[i], engine, indent)}");
            if (i < items.Count - 1) sb.Append(",");
        }
    }

    private static string EmitBetween(BetweenExprNode bt, FormatterEngine engine, int indent)
        => $"{EmitExpr(bt.Left, engine, indent)} {(bt.Negated ? "not between" : "between")} "
         + $"{EmitExpr(bt.Low, engine, indent)} and {EmitExpr(bt.High, engine, indent)}";

    private static string EmitLike(LikeExprNode lk, FormatterEngine engine, int indent)
    {
        var text = $"{EmitExpr(lk.Left, engine, indent)} {(lk.Negated ? "not like" : "like")} {EmitExpr(lk.Pattern, engine, indent)}";
        if (lk.Escape == null) return text;
        var gap = lk.BeforeEscape == null ? " " : TrailingCommentSuffix(lk.BeforeEscape) + "\n" + Tabs(indent + 1);
        return $"{text}{gap}escape {EmitExpr(lk.Escape, engine, indent)}";
    }

    private static string EmitIsNull(IsNullExprNode isn, FormatterEngine engine, int indent)
        => $"{EmitExpr(isn.Left, engine, indent)} is{(isn.IsNotNull ? " not" : "")} null";

    // UPDATE and MERGE share the SET list, including disabled assignments.
    public static void AppendAssignments(StringBuilder sb, List<AssignmentNode> assignments,
                                         FormatterEngine engine, int indent)
    {
        var prefix = "\n" + Tabs(indent);
        for (int i = 0; i < assignments.Count; i++)
        {
            var a = assignments[i];
            foreach (var comment in a.LeadingComments) sb.Append(prefix).Append(comment);
            sb.Append(prefix).Append(EmitExpr(a.Target, engine, indent)).Append(" = ")
                .Append(EmitExpr(a.Value, engine, indent));
            if (i < assignments.Count - 1) sb.Append(',');
            if (a.TrailingComment != null) AppendTrailing(sb, a.TrailingComment);
        }
    }

    public static void AppendRowComments(StringBuilder sb, ValuesNode values, int row, string prefix)
    {
        foreach (var comment in values.BeforeRows[row])
        {
            sb.Append('\n');
            if (comment.Length > 0) sb.Append(prefix).Append(comment);
        }
    }

    private static string EmitDerivedValues(ValuesNode values, FormatterEngine engine, int indent)
    {
        var sb = new StringBuilder();
        foreach (var comment in values.HeaderComments) sb.Append(Tabs(indent)).Append(comment).Append('\n');
        sb.Append(Tabs(indent)).Append("values");
        var prefix = Tabs(indent + 1);
        for (int r = 0; r < values.Rows.Count; r++)
        {
            AppendRowComments(sb, values, r, prefix);
            var cells = values.Rows[r].Select(v => EmitExpr(v, engine, indent + 1));
            sb.Append('\n').Append(prefix).Append('(').AppendJoin(", ", cells).Append(')');
            if (r + 1 < values.Rows.Count) sb.Append(',');
            if (values.RowComments[r] is string comment) AppendTrailing(sb, comment);
        }
        return sb.ToString();
    }

    public static string EmitSubQuery(SubQueryNode sq, FormatterEngine engine, int indent)
    {
        // A comment on the same line as '(' stays on that line (trailing the open paren).
        var open = sq.OpenComment != null ? TrailingCommentSuffix(sq.OpenComment) : "";
        var inner = sq.Select is ValuesNode values
            ? EmitDerivedValues(values, engine, indent + 1)
            : engine.Format(sq.Select, indent + 1);
        // Comments written just before the ')' stay at the bottom of the subquery.
        var closeIndent = Tabs(indent + (sq.Select is ValuesNode ? 2 : 1));
        var close = string.Concat(sq.CloseComments.Select(c => $"{closeIndent}{c}\n"));
        return $"({open}\n{inner}\n{close}{Tabs(indent)})";
    }

    private static string EmitFunction(FunctionCallNode fn, FormatterEngine engine, int indent)
    {
        // A comment the author wrote after an argument, glued to that argument's text. A /* */
        // comment stays inline; a -- comment forces the call onto several lines below, so it can
        // close its own line without commenting anything out.
        string? RawArgComment(int i) =>
            i < fn.ArgumentComments.Count ? fn.ArgumentComments[i] : null;
        // Inline, the comment stands where the author wrote it — one space after the argument.
        string ArgComment(int i) =>
            RawArgComment(i) is string c ? LineClosingCommentSuffix(c) : "";
        // Broken across lines, the comma comes first and the comment follows it in the usual
        // trailing style (a -- comment two tabs out, a /* */ one glued).
        string ArgCommentAfterComma(int i) =>
            RawArgComment(i) is string c ? AppendTrailing("", c) : "";
        bool anyLineComment = fn.ArgumentComments.Any(c => c != null && c.StartsWith("--"));

        // Preserve the case of qualified names and of the comment itself.
        var fnName = (fn.IsKeywordFunction || !fn.Name.Contains('.'))
            ? fn.Name.ToLowerInvariant() : fn.Name;
        fnName += fn.NameCommentSuffix;

        bool isCast = !anyLineComment
                   && (fn.Name.Equals("CAST", StringComparison.OrdinalIgnoreCase)
                   || fn.Name.Equals("TRY_CAST", StringComparison.OrdinalIgnoreCase)
                   || fn.Name.Equals("CONVERT", StringComparison.OrdinalIgnoreCase)
                   || fn.Name.Equals("TRY_CONVERT", StringComparison.OrdinalIgnoreCase));

        if (isCast)
        {
            bool isConvert = fn.Name.Equals("CONVERT", StringComparison.OrdinalIgnoreCase)
                          || fn.Name.Equals("TRY_CONVERT", StringComparison.OrdinalIgnoreCase);
            if (isConvert)
            {
                var argStrs = fn.Arguments.Select((a, i) => EmitExpr(a, engine, indent) + ArgComment(i)).ToList();
                var gap = fn.Arguments.FirstOrDefault() is InlineCommentedNode { Before: not null } ? " " : "";
                return $"{fnName}({gap}{string.Join(", ", argStrs)})";
            }
            else
            {
                if (fn.Arguments.Count >= 2)
                {
                    var expr     = EmitExpr(fn.Arguments[0], engine, indent) + ArgComment(0);
                    var dataType = EmitExpr(fn.Arguments[1], engine, indent) + ArgComment(1);
                    return $"{fnName}({expr} as {dataType})";
                }
            }
        }

        if (fn.Name.Equals("EXISTS", StringComparison.OrdinalIgnoreCase) && fn.Arguments.Count == 1)
            return $"{(fn.Negated ? "not " : "")}exists {EmitExpr(fn.Arguments[0], engine, indent)}";

        // WITHIN GROUP comes first, then OVER — the order T-SQL writes them in.
        var overStr = (fn.WithinGroup != null ? EmitOver(fn.WithinGroup, engine, indent, "within group") : "")
                    + (fn.BeforeOver != null ? LineClosingCommentSuffix(fn.BeforeOver) : "")
                    + (fn.OverClause != null ? EmitOver(fn.OverClause, engine, indent) : "");

        // Decide whether to break arguments onto their own lines:
        // do so when at least one argument renders as multiline (contains a CASE,
        // a subquery, or a nested function that itself broke). Otherwise keep inline.
        var rendered = fn.Arguments.Select(a => EmitExpr(a, engine, indent + 1)).ToList();
        bool anyMultiline = rendered.Any(r => r.Contains('\n')) || anyLineComment;
        var quant = fn.SetQuantifier != null ? fn.SetQuantifier + " " : "";

        if (anyMultiline && fn.Arguments.Count > 0)
        {
            var t0 = Tabs(indent);
            var t1 = Tabs(indent + 1);
            var sb = new System.Text.StringBuilder();
            sb.Append($"{fnName}(\n");
            for (int i = 0; i < rendered.Count; i++)
            {
                // DISTINCT/ALL prefixes the first argument.
                var pref = i == 0 ? quant : "";
                sb.Append($"{t1}{pref}{rendered[i]}");
                // The comma belongs to the argument, before its comment — inside the comment it
                // would be commented out.
                if (i < rendered.Count - 1) sb.Append(",");
                sb.Append(ArgCommentAfterComma(i));
                sb.Append("\n");
            }
            sb.Append($"{t0}){overStr}");
            return sb.ToString();
        }

        var args = string.Join(", ", fn.Arguments.Select((a, i) => EmitExpr(a, engine, indent) + ArgComment(i)));
        return $"{fnName}({quant}{args}){overStr}";
    }

    private static string EmitCase(CaseExprNode ce, FormatterEngine engine, int indent)
    {
        var sb = new System.Text.StringBuilder();
        string baseIndent = Tabs(indent);
        string whenIndent = Tabs(indent + 1);

        sb.Append("case");
        if (ce.InputExpr != null)
            sb.Append($" {EmitExpr(ce.InputExpr, engine, indent)}");
        // A comment written on the case line stays on it.
        if (ce.HeaderComment != null) AppendTrailing(sb, ce.HeaderComment);

        foreach (var wc in ce.WhenClauses)
        {
            foreach (var c in wc.LeadingComments)
                sb.Append($"\n{whenIndent}{c}");
            var conditions = wc.Conditions.Select((c, idx) =>
            {
                var cn   = c as ConditionNode;
                // Each condition is emitted at the indent of the line it lands on: the first sits
                // on the "when" line (+1), the rest one tab further. Emitting them all at +1 put
                // a nested "( … )" group's body and closing paren a tab too far left.
                string cStr = EmitExpr(cn?.Expression ?? c, engine, idx == 0 ? indent + 1 : indent + 2);
                // Continuation conditions start the next line with a lowercase and/or,
                // rather than trailing "AND" at the end of the previous line.
                string op = cn?.LogicalOp ?? "and";
                return idx == 0 ? cStr : $"\n{Tabs(indent + 2)}{op} {cStr}";
            });
            string condStr = string.Concat(conditions);
            string thenStr = EmitExpr(wc.Then, engine, indent + 1);
            string thenComment = wc.ThenComment != null ? $"{Tabs(2)}{wc.ThenComment}" : "";
            // A comment between the condition and THEN closes the when line; one in front of the
            // value stays in front of it.
            string condComment = wc.ConditionComment != null
                ? LineClosingCommentSuffix(wc.ConditionComment) : "";
            string thenLead = wc.ThenLeadingComment != null ? $"{wc.ThenLeadingComment} " : "";
            // when and then on separate lines, both at the same indent
            sb.Append($"\n{whenIndent}when {condStr}{condComment}");
            sb.Append($"\n{whenIndent}then {thenLead}{thenStr}{thenComment}");
        }

        if (ce.ElseExpr != null)
        {
            foreach (var c in ce.ElseLeadingComments)
                sb.Append($"\n{whenIndent}{c}");
            string elseStr = EmitExpr(ce.ElseExpr, engine, indent + 1);
            string elseComment = ce.ElseComment != null ? $"{Tabs(2)}{ce.ElseComment}" : "";
            sb.Append($"\n{whenIndent}else {elseStr}{elseComment}");
        }

        foreach (var c in ce.EndLeadingComments)
            sb.Append($"\n{whenIndent}{c}");

        sb.Append($"\n{baseIndent}end");
        return sb.ToString();
    }

    // ─── Condition list emitter ──────────────────────────────────────────────

    /// <summary>
    /// Emits a list of ConditionNodes with AND/OR operators.
    /// Each condition on its own indented line.
    /// </summary>
    public static string EmitConditions(List<AstNode> conditions, FormatterEngine engine, int indent)
    {
        var lines = new List<string>();
        foreach (var c in conditions)
        {
            if (c is ConditionNode cond)
            {
                // Standalone comments on their own line(s) above the condition.
                foreach (var lc in cond.LeadingComments)
                    lines.Add($"{Tabs(indent)}{lc}");
                string prefix = cond.LogicalOp != null ? $"{cond.LogicalOp} " : "";
                string expr   = EmitExpr(cond.Expression, engine, indent);
                string line   = $"{Tabs(indent)}{prefix}{expr}";
                if (cond.TrailingComment != null) line = AppendTrailing(line, cond.TrailingComment);
                lines.Add(line);
            }
            else
            {
                lines.Add($"{Tabs(indent)}{EmitExpr(c, engine, indent)}");
            }
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Emits a condition list whose FIRST condition stays on the keyword's line ("if @i &lt; 1"):
    /// the returned text starts with the first condition (no leading tabs, for appending after
    /// "if ") and every following condition sits on its own line at <paramref name="indent"/> + 1
    /// tab. Returns null when the first condition carries standalone -- comments, which must keep
    /// their own line above the condition — the caller then falls back to the keyword-only layout.
    /// </summary>
    public static string? EmitConditionsInline(List<AstNode> conditions, FormatterEngine engine, int indent)
    {
        if (conditions.Count == 0) return null;
        if (conditions[0] is ConditionNode head && head.LeadingComments.Count > 0) return null;

        var lines = new List<string>();
        for (int i = 0; i < conditions.Count; i++)
        {
            var c = conditions[i];
            // The first condition stays on the keyword's line, so it renders at that line's
            // indent; the rest sit one tab in. A "( … )" group closes at its own line's indent.
            int lineIndent = i == 0 ? indent : indent + 1;
            if (c is ConditionNode cond)
            {
                // Standalone comments on their own line(s) above the condition.
                lines.AddRange(cond.LeadingComments);
                string prefix = cond.LogicalOp != null ? $"{cond.LogicalOp} " : "";
                string expr   = EmitExpr(cond.Expression, engine, lineIndent);
                string line   = $"{prefix}{expr}";
                if (cond.TrailingComment != null) line = AppendTrailing(line, cond.TrailingComment);
                lines.Add(line);
            }
            else
            {
                lines.Add(EmitExpr(c, engine, lineIndent));
            }
        }
        return lines[0] + string.Concat(lines.Skip(1).Select(l => $"\n{Tabs(indent + 1)}{l}"));
    }

    /// <summary>
    /// Renders the body of an IF / ELSE branch: on the next line at the IF's own indent, with no
    /// blank line and no extra tab. A BEGIN…END block is the same — the blank lines it already
    /// carries inside are what set the executed statements apart from the conditions.
    /// </summary>
    public static string EmitBranchBody(AstNode body, FormatterEngine engine, int indent)
        => $"\n{engine.Format(body, indent)}";

    // ─── Table ref emitter ──────────────────────────────────────────────────

    /// <param name="withColumnAliases">Emit a derived table's column list inline — "as t (a, b)".
    /// MERGE's USING passes false: there the list is laid out one name per line.</param>
    public static string EmitTableRef(TableRefNode t, FormatterEngine engine, int indent = 0,
                                      bool withColumnAliases = true)
    {
        string nameStr;
        if (t.Group is JoinedTableGroup group)
        {
            var inner = Tabs(indent + 1);
            var sb = new StringBuilder("(\n").Append(inner).Append(EmitTableRef(group.First, engine, indent + 1));
            if (group.First.TrailingComment is string note) AppendTrailing(sb, note);
            var previous = group.First;
            foreach (var join in group.Joins)
            {
                sb.Append(FormatJoin(join, engine, indent + 1, !JoinLinksTo(join, previous)));
                previous = join.Table;
            }
            foreach (var comment in group.CloseComments) sb.Append('\n').Append(inner).Append(comment);
            nameStr = sb.Append('\n').Append(Tabs(indent)).Append(')').ToString();
        }
        else if (t.SubQuery != null)
        {
            nameStr = EmitSubQuery(t.SubQuery, engine, indent);
        }
        else if (t.IsOpenQuery && t.FuncArgs != null && t.FuncArgs.Count >= 1)
        {
            // Rule 7: openquery(server, 'remote sql')
            //   openquery(
            //       server_name,
            //       'remote sql'
            //   )
            // Server name on its own line (7.1), remote query at +1 tab (7.2),
            // closing paren back at the opening line's indent (7.4 / 2.14.1.3).
            var t0 = Tabs(indent);
            var t1 = Tabs(indent + 1);
            var args = t.FuncArgs.Select((a, i) => i == 1 && a is LiteralNode query
                ? EmitLiteral(query, indent + 1, dynamicSql: true)
                : EmitExpr(a, engine, indent + 1)).ToList();
            var sb = new System.Text.StringBuilder();
            sb.Append("openquery(\n");
            for (int i = 0; i < args.Count; i++)
            {
                sb.Append($"{t1}{args[i]}");
                if (i < args.Count - 1) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append($"{t0})");
            nameStr = sb.ToString();
        }
        else if (t.FuncArgs != null)
        {
            // Function-valued table source: func(arg1, arg2)
            var funcName = string.Join("", t.Name.Select(p => p.Value));
            var argsStr  = string.Join(", ", t.FuncArgs.Select(a => EmitExpr(a, engine, indent)));
            nameStr = $"{funcName}({argsStr})";
        }
        else
        {
            nameStr = string.Join("", t.Name.Select(p => p.Value));
        }
        // OPENJSON's schema: the column list opens on the source's line and closes at its indent,
        // like a CREATE TABLE body; the alias follows the closing paren.
        if (t.JsonColumns != null)
            nameStr += $" with (\n{EmitColumnDefs(t.JsonColumns, indent)}{Tabs(indent)})";
        if (t.SystemTime != null) nameStr += " " + t.SystemTime;
        var withAlias = t.Alias != null ? $"{nameStr} as {t.Alias.Value}" : nameStr;
        // The column list a derived table declares after its alias stays on that line.
        if (withColumnAliases && t.ColumnAliases.Count > 0)
            withAlias += (t.SubQuery?.Select is ValuesNode ? "" : " ") +
                         $"({string.Join(", ", t.ColumnAliases.Select(c => c.Value))})";
        var withHint  = t.HintNolock != null ? $"{withAlias} with ({t.HintNolock})" : withAlias;
        // A comment written before the name keeps its place, in front of the table.
        if (t.LeadingComment != null) withHint = $"{t.LeadingComment} {withHint}";
        return t.Pivot != null ? withHint + EmitPivot(t.Pivot, engine, indent) : withHint;
    }

    // ─── Rule `joingap`: an empty line in front of a join that starts a new chain ──────

    /// <summary>
    /// True when this join is joined TO <paramref name="previous"/> — the source written directly
    /// above it — i.e. its ON conditions name at least one column of that source. A join that
    /// links to something else (an earlier table, a variable, nothing at all) starts a new chain
    /// and gets an empty line in front of it.
    ///
    /// Only the join's OWN conditions count; a link stated in the WHERE or in a later join's ON
    /// is not one you can see on the join's line. A column written without a qualifier says
    /// nothing about which source it belongs to — the formatter has no schema — so such names are
    /// ignored, and a condition made only of them counts as no link. A join with no ON at all
    /// (CROSS JOIN, APPLY) is linked only through the applied expression itself.
    /// </summary>
    public static bool JoinLinksTo(JoinNode join, TableRefNode? previous)
    {
        if (previous == null) return true;
        // Separate APPLY from a multiline VALUES block even when it uses its alias.
        if (previous.SubQuery?.Select is ValuesNode &&
            join.JoinType.EndsWith("APPLY", StringComparison.OrdinalIgnoreCase)) return false;
        var names = SourceNames(previous);
        if (names.Count == 0) return true;

        var qualifiers = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        if (join.Conditions.Count > 0)
            foreach (var c in join.Conditions) CollectQualifiers(c, qualifiers);
        else
            // CROSS / OUTER APPLY: the correlation is written inside the applied function or
            // subquery. A plain CROSS JOIN has neither, and no link.
            CollectQualifiers(join.Table, qualifiers);

        return qualifiers.Overlaps(names);
    }

    /// <summary>
    /// The names a source answers to in a column reference: its alias, or — with no alias — the
    /// last part of its name ("webcar.dbo.city" is referenced as "city.id").
    /// </summary>
    private static HashSet<string> SourceNames(TableRefNode t)
    {
        var names = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        if (t.Group is JoinedTableGroup group)
        {
            names.UnionWith(SourceNames(group.First));
            foreach (var join in group.Joins) AddJoinedNames(join);
        }
        void AddJoinedNames(JoinNode join)
        {
            names.UnionWith(SourceNames(join.Table));
            foreach (var nested in join.NestedJoins) AddJoinedNames(nested);
        }
        // A PIVOT closes with an alias of its own, and that is what the columns are qualified
        // with: "… pivot ( … ) as p … on d.id = p.id".
        if (t.Pivot?.Alias != null) names.Add(Unquote(t.Pivot.Alias.Value));
        if (t.Alias != null) names.Add(Unquote(t.Alias.Value));
        else if (t.Name.Count > 0) names.Add(Unquote(t.Name[^1].Value));
        return names;
    }

    /// <summary>Strips the [brackets] or "quotes" around an identifier, so "a"."id" and a.id
    /// name the same source.</summary>
    private static string Unquote(string name) =>
        name.Length > 1 && (name[0] == '[' && name[^1] == ']' || name[0] == '"' && name[^1] == '"')
            ? name.Substring(1, name.Length - 2) : name;

    /// <summary>
    /// Collects the qualifiers of every qualified column reference inside an expression —
    /// the "a" of "a.id", the "city" of "webcar.dbo.city.id".
    /// </summary>
    private static void CollectQualifiers(AstNode? node, HashSet<string> sink)
    {
        switch (node)
        {
            case null: return;

            case ColumnRefNode c when c.Parts.Count >= 3:
                // Parts are name, '.', name, '.', … — the qualifier is the name before the last dot.
                sink.Add(Unquote(c.Parts[^3].Value));
                return;

            case ConditionNode cn:      CollectQualifiers(cn.Expression, sink); return;
            case ConditionGroupNode g:  foreach (var c in g.Conditions) CollectQualifiers(c, sink); return;
            case BinaryExprNode b:      CollectQualifiers(b.Left, sink); CollectQualifiers(b.Right, sink); return;
            case ParenExprNode p:       CollectQualifiers(p.Inner, sink); return;
            case NotExprNode n:         CollectQualifiers(n.Inner, sink); return;
            case UnaryExprNode u:       CollectQualifiers(u.Operand, sink); return;
            case InlineCommentedNode i: CollectQualifiers(i.Inner, sink); return;
            case CommentedValueNode cv: CollectQualifiers(cv.Value, sink); return;
            case ListItemNode li:       CollectQualifiers(li.Expression, sink); return;
            case OrderByItemNode ob:    CollectQualifiers(ob.Expression, sink); return;
            case InValueGroupNode ivg:  foreach (var v in ivg.Values) CollectQualifiers(v, sink); return;
            case IsNullExprNode isn:    CollectQualifiers(isn.Left, sink); return;
            case LikeExprNode lk:       CollectQualifiers(lk.Left, sink); CollectQualifiers(lk.Pattern, sink); CollectQualifiers(lk.Escape, sink); return;

            case BetweenExprNode bt:
                CollectQualifiers(bt.Left, sink); CollectQualifiers(bt.Low, sink);
                CollectQualifiers(bt.High, sink); return;

            case InExprNode ie:
                CollectQualifiers(ie.Left, sink);
                foreach (var v in ie.Values) CollectQualifiers(v, sink);
                CollectQualifiers(ie.SubQuery, sink); return;

            case FunctionCallNode fn:
                foreach (var a in fn.Arguments) CollectQualifiers(a, sink);
                CollectQualifiers(fn.OverClause, sink); return;

            case CaseExprNode ce:
                CollectQualifiers(ce.InputExpr, sink);
                foreach (var w in ce.WhenClauses) CollectQualifiers(w, sink);
                CollectQualifiers(ce.ElseExpr, sink); return;

            case WhenClauseNode wc:
                foreach (var c in wc.Conditions) CollectQualifiers(c, sink);
                CollectQualifiers(wc.Then, sink); return;

            // A correlated subquery names the outer source it correlates with — that is a link.
            case SubQueryNode sq:  CollectQualifiers(sq.Select, sink); return;
            case SelectStatementNode sel:
                foreach (var c in sel.Columns)          CollectQualifiers(c.Expression, sink);
                foreach (var c in sel.WhereConditions)  CollectQualifiers(c, sink);
                foreach (var c in sel.HavingConditions) CollectQualifiers(c, sink);
                foreach (var f in sel.FromClauses)      CollectQualifiers(f, sink);
                return;

            // A function-valued or derived table source: "cross apply dbo.f(a.id) as x".
            case TableRefNode tr:
                if (tr.Group is JoinedTableGroup group)
                {
                    CollectQualifiers(group.First, sink);
                    foreach (var join in group.Joins) CollectQualifiers(join, sink);
                }
                if (tr.FuncArgs != null) foreach (var a in tr.FuncArgs) CollectQualifiers(a, sink);
                CollectQualifiers(tr.SubQuery, sink); return;
            case JoinNode jn:
                foreach (var nested in jn.NestedJoins) CollectQualifiers(nested, sink);
                foreach (var c in jn.Conditions) CollectQualifiers(c, sink);
                return;
        }
    }

    /// <summary>
    /// Rule `pivot`: the PIVOT/UNPIVOT keyword starts its own line at the source's indent, the
    /// aggregate and the FOR line sit one tab in, and every value of the IN list gets its own
    /// line one tab further. The alias closes the block on the closing paren's line.
    ///
    ///     pivot (
    ///         count(PurchaseOrderID)
    ///         for EmployeeID in (
    ///             [250],
    ///             [251]
    ///         )
    ///     ) as pvt
    /// </summary>
    public static string EmitPivot(PivotNode p, FormatterEngine engine, int indent)
    {
        var t0 = Tabs(indent);
        var t1 = Tabs(indent + 1);
        var t2 = Tabs(indent + 2);
        var sb = new System.Text.StringBuilder();
        foreach (var c in p.LeadingComments) sb.Append($"\n{t0}{c}");
        sb.Append($"\n{t0}{p.Kind} (");
        sb.Append($"\n{t1}{EmitExpr(p.Head, engine, indent + 1)}");
        if (p.HeadComment != null) sb.Append(LineClosingCommentSuffix(p.HeadComment));
        sb.Append($"\n{t1}for {EmitExpr(p.ForColumn, engine, indent + 1)} in (");
        for (int i = 0; i < p.InValues.Count; i++)
        {
            var comma = i < p.InValues.Count - 1 ? "," : "";
            sb.Append($"\n{t2}{EmitExpr(p.InValues[i], engine, indent + 2)}{comma}");
        }
        sb.Append($"\n{t1})");
        if (p.InComment != null) AppendTrailing(sb, p.InComment);
        sb.Append($"\n{t0})");
        if (p.Alias != null) sb.Append($" as {p.Alias.Value}");
        return sb.ToString();
    }

    /// <summary>
    /// Renders the "with a as ( … ), b as ( … )" header a statement carries, ending in a newline
    /// so the statement itself starts on the next line. Empty when there are no CTEs. Shared by
    /// SELECT, INSERT, UPDATE and DELETE — all four can be headed by a CTE list.
    /// </summary>
    public static string EmitCteHeader(AstNode node, FormatterEngine engine, int indent)
    {
        if (node.CteDefinitions.Count == 0) return "";
        var tabs = Tabs(indent);
        var sb = new System.Text.StringBuilder($"{tabs}with ");
        for (int i = 0; i < node.CteDefinitions.Count; i++)
        {
            var cte = (CteDefinitionNode)node.CteDefinitions[i];
            sb.Append($"{cte.Name.Value} as (\n");
            sb.Append(engine.Format(cte.Body, indent + 1));
            sb.Append($"\n{tabs})");
            if (i < node.CteDefinitions.Count - 1) sb.Append($",\n{tabs}");
            foreach (var comment in cte.FollowingComments) sb.Append($"\n{tabs}{comment}");
        }
        sb.Append("\n");
        return sb.ToString();
    }

    /// <summary>
    /// Renders a column definition list — CREATE TABLE's body and a table variable's type — one
    /// column per line at +1 tab, each line ending in a newline. The comma closes the column
    /// BEFORE its comment, so the separator is never commented out.
    /// </summary>
    public static string EmitColumnDefs(System.Collections.Generic.List<ColumnDefNode> columns, int indent)
    {
        var tabs = Tabs(indent);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            var col   = columns[i];
            var comma = i < columns.Count - 1 ? "," : "";
            foreach (var c in col.LeadingComments) sb.Append($"{tabs}\t{c}\n");
            // Column name preserves original case; definition kept as-is
            var line = $"{col.Name} {col.Definition}{comma}";
            if (col.TrailingComment != null) line = AppendTrailing(line, col.TrailingComment);
            sb.Append($"{tabs}\t{line}\n");
        }
        return sb.ToString();
    }

    // ─── Shared JOIN formatter ───────────────────────────────────────────────

    /// <summary>
    /// Rule 2.2: JOIN at +1 tab, ON at +2 tabs.
    /// First condition always on same line as ON.
    /// Additional conditions on new lines at +2 tabs.
    /// </summary>
    /// <param name="blankLineBefore">Set by <see cref="JoinLinksTo"/>: the join hangs off
    /// something other than the source right above it, so an empty line separates the two. It goes
    /// above the join's own comments — they belong to the join and travel with it.</param>
    public static string FormatJoin(JoinNode join, FormatterEngine engine, int indent,
                                    bool blankLineBefore = false)
    {
        var tabs = Tabs(indent);
        var sb   = new System.Text.StringBuilder();
        if (blankLineBefore) sb.Append('\n');

        // Standalone comments that preceded this join, each on its own line at join indent.
        foreach (var c in join.LeadingComments)
            sb.Append($"\n{tabs}\t{c}");

        var joinType = join.JoinType.ToLowerInvariant();
        if (join.TypeComment != null)
            joinType = joinType.Insert(joinType.LastIndexOf(' ') + 1, join.TypeComment + " ");
        var joinLine = $"{joinType} {EmitTableRef(join.Table, engine, indent + 1)}";
        if (join.TrailingComment != null) joinLine = AppendTrailing(joinLine, join.TrailingComment);
        sb.Append($"\n{tabs}\t{joinLine}");

        foreach (var nested in join.NestedJoins)
            sb.Append(FormatJoin(nested, engine, indent + 1));

        if (join.Conditions.Count == 0) return sb.ToString();

        // Comments between the join line and ON go above the ON line.
        if (join.Conditions[0] is ConditionNode head)
            foreach (var lc in head.LeadingComments)
                sb.Append($"\n{tabs}\t\t{lc}");

        // First condition always on same line as ON
        sb.Append($"\n{tabs}\t\ton");

        if (join.Conditions[0] is ConditionNode first)
        {
            var firstLine = $" {EmitExpr(first.Expression, engine, indent + 2)}";
            if (first.TrailingComment != null) firstLine = AppendTrailing(firstLine, first.TrailingComment);
            sb.Append(firstLine);
            // Remaining conditions on new lines
            foreach (var c in join.Conditions.Skip(1))
            {
                if (c is ConditionNode rest)
                {
                    // Standalone comments on their own line(s) above the condition.
                    foreach (var lc in rest.LeadingComments)
                        sb.Append($"\n{tabs}\t\t{lc}");
                    string prefix = rest.LogicalOp != null ? $"{rest.LogicalOp} " : "";
                    var line = $"{tabs}\t\t{prefix}{EmitExpr(rest.Expression, engine, indent + 2)}";
                    if (rest.TrailingComment != null) line = AppendTrailing(line, rest.TrailingComment);
                    sb.Append($"\n{line}");
                }
            }
        }
        else
        {
            sb.Append($"\n{EmitConditions(join.Conditions, engine, indent + 2)}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Renders a parenthesised boolean group inline within a condition:
    ///   (
    ///       a = 1
    ///       or b = 2
    ///   )
    /// Indented one level deeper than the enclosing condition.
    /// </summary>
    public static string EmitConditionGroup(ConditionGroupNode cg, FormatterEngine engine, int indent)
    {
        var t0 = Tabs(indent);
        var t1 = Tabs(indent + 1);
        var sb = new System.Text.StringBuilder();
        sb.Append("(");
        // A comment written on the '(' line stays there.
        if (cg.OpenComment != null) AppendTrailing(sb, cg.OpenComment);
        sb.Append("\n");
        for (int i = 0; i < cg.Conditions.Count; i++)
        {
            if (cg.Conditions[i] is ConditionNode cn)
            {
                // Standalone comments on their own line(s) above the condition.
                foreach (var lc in cn.LeadingComments)
                    sb.Append($"{t1}{lc}\n");
                string prefix = cn.LogicalOp != null ? $"{cn.LogicalOp} " : "";
                var line = $"{prefix}{EmitExpr(cn.Expression, engine, indent + 1)}";
                if (cn.TrailingComment != null) line = AppendTrailing(line, cn.TrailingComment);
                sb.Append($"{t1}{line}\n");
            }
        }
        // A commented-out condition at the end of the group keeps its line above the ')'.
        foreach (var cc in cg.CloseComments)
            sb.Append($"{t1}{cc}\n");
        sb.Append($"{t0})");
        return sb.ToString();
    }

}

}
