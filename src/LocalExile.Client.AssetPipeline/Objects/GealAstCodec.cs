using System.Text;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.Objects;

/// <summary>Token kind produced by <see cref="GealAstCodec.Tokenize"/>.</summary>
public enum GealTokenKind
{
    String,
    Number,
    Identifier,
    Operator,
}

/// <summary>A lexical token in a GEAL script.</summary>
public readonly record struct GealToken(GealTokenKind Kind, string Value, int Start, int Length);

/// <summary>Base record for GEAL statements.</summary>
public abstract record GealStatement;

public sealed record GealBlockStatement(IReadOnlyList<GealStatement> Body) : GealStatement;
public sealed record GealEmptyStatement() : GealStatement;
public sealed record GealIfStatement(GealExpression Condition, GealStatement Then, GealStatement? Else = null) : GealStatement;
public sealed record GealLocalStatement(string Name, string? Op = null, GealExpression? Value = null) : GealStatement;
public sealed record GealReturnStatement(GealExpression? Value = null) : GealStatement;
public sealed record GealAssignStatement(GealExpression Target, string Op, GealExpression Value) : GealStatement;
public sealed record GealExprStatement(GealExpression Value) : GealStatement;

/// <summary>Base record for GEAL expressions.</summary>
public abstract record GealExpression;

public sealed record GealIntLiteral(string Raw) : GealExpression;
public sealed record GealFloatLiteral(string Raw) : GealExpression;
public sealed record GealStringLiteral(string Raw) : GealExpression;
public sealed record GealNameExpression(string Name) : GealExpression;
public sealed record GealRawTokensExpression(IReadOnlyList<string> Tokens) : GealExpression;
public sealed record GealParenExpression(GealExpression Inner) : GealExpression;
public sealed record GealBinaryExpression(string Op, GealExpression Left, GealExpression Right) : GealExpression;
public sealed record GealUnaryExpression(string Op, GealExpression Operand) : GealExpression;
public sealed record GealMemberExpression(GealExpression Target, string Member) : GealExpression;
public sealed record GealIndexExpression(GealExpression Target, GealExpression Index) : GealExpression;
public sealed record GealLocationExpression(GealExpression X, GealExpression Y) : GealExpression;
public sealed record GealCallExpression(GealExpression Callee, IReadOnlyList<GealExpression> Arguments, GealBlockStatement? TrailingBlock = null) : GealExpression;
public sealed record GealLambdaExpression(IReadOnlyList<string> Parameters, GealBlockStatement Body) : GealExpression;
public sealed record GealBlockExpression(GealBlockStatement Block) : GealExpression;

/// <summary>Parsed GEAL script body (from an <c>on_* = { ... }</c> block in <c>.ot</c>/<c>.ao</c>/<c>.aoc</c>/<c>.it</c>).</summary>
public sealed record GealScript(IReadOnlyList<GealStatement> Statements);

/// <summary>
/// Lossless AST parser, canonical writer, and validator for Path of Exile's GEAL event scripting language
/// (matching the 3.29.3d client compiler grammar and binary operator precedence table at <c>0x142fc8558</c>).
/// </summary>
public static partial class GealAstCodec
{
    /// <summary>Maximum allowed AST/parser nesting depth to prevent stack overflow on hostile inputs.</summary>
    public const int MaxNestingDepth = 128;

    private static readonly Dictionary<string, int> BinaryPrecedence = new(StringComparer.Ordinal)
    {
        ["||"] = 1,
        ["&&"] = 2,
        ["=="] = 3,
        ["!="] = 3,
        ["<"] = 4,
        [">"] = 4,
        ["<="] = 4,
        [">="] = 4,
        ["[+]"] = 5,
        ["[-]"] = 5,
        ["+"] = 6,
        ["-"] = 6,
        ["*"] = 7,
        ["/"] = 7,
    };

    private static readonly HashSet<string> UnaryOps = new(StringComparer.Ordinal) { "-", "!" };
    private static readonly HashSet<string> AssignOps = new(StringComparer.Ordinal) { "=", "+=", "-=" };

    [GeneratedRegex(
        @"(?<ws>\s+|//[^\r\n]*|/\*[\s\S]*?\*/)|(?<str>""[^""]*""|'[^']*')|(?<num>\d+\.\d*(?:[eE][+-]?\d+)?[fF]?|\.\d+(?:[eE][+-]?\d+)?[fF]?|\d+(?:[eE][+-]?\d+)?[fF]?)|(?<id>[A-Za-z_][A-Za-z0-9_]*)|(?<op>\[\+\]|\[-\]|==|!=|<=|>=|\+=|-=|\|\||&&|[-+*/<>=!&|^%(){}\[\],;.:?~])",
        RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    /// <summary>Tokenizes GEAL source code, stripping whitespace and comments.</summary>
    public static IReadOnlyList<GealToken> Tokenize(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tokens = new List<GealToken>();
        Regex regex = TokenRegex();
        int i = 0;
        while (i < source.Length)
        {
            Match m = regex.Match(source, i);
            if (!m.Success || m.Index != i)
            {
                int ctxStart = Math.Max(0, i - 20);
                int ctxLen = Math.Min(source.Length - ctxStart, 40);
                throw new InvalidDataException(
                    $"Unexpected GEAL character '{source[i]}' at offset {i} near '{source.Substring(ctxStart, ctxLen)}'.");
            }

            i = m.Index + m.Length;
            if (m.Groups["ws"].Success)
            {
                continue;
            }

            GealTokenKind kind =
                m.Groups["str"].Success ? GealTokenKind.String :
                m.Groups["num"].Success ? GealTokenKind.Number :
                m.Groups["id"].Success ? GealTokenKind.Identifier :
                GealTokenKind.Operator;
            tokens.Add(new GealToken(kind, m.Value, m.Index, m.Length));
        }

        return tokens;
    }

    /// <summary>Parses a GEAL script body (without outer braces) into a <see cref="GealScript"/> AST.</summary>
    public static GealScript Parse(string source)
    {
        IReadOnlyList<GealToken> tokens = Tokenize(source);
        var parser = new Parser(tokens);
        return new GealScript(parser.ParseStatements(endToken: null));
    }

    /// <summary>Formats a <see cref="GealScript"/> back into canonical GEAL source whose tokens round-trip identically.</summary>
    public static string Format(GealScript script, int baseIndent = 0)
    {
        ArgumentNullException.ThrowIfNull(script);
        var sb = new StringBuilder();
        string pad = new('\t', Math.Max(0, baseIndent));
        foreach (GealStatement stmt in script.Statements)
        {
            AppendStatement(sb, stmt, baseIndent, pad, depth: 0);
        }

        return sb.ToString();
    }

    /// <summary>Validates a <see cref="GealScript"/> AST and returns structured diagnostics.</summary>
    public static IReadOnlyList<AssetDiagnostic> Validate(GealScript script, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(script);
        var diagnostics = new List<AssetDiagnostic>();
        for (int i = 0; i < script.Statements.Count; i++)
        {
            ValidateStatement(script.Statements[i], diagnostics, path, $"stmt[{i}]", depth: 0);
        }

        return diagnostics;
    }

    private static void ValidateStatement(GealStatement stmt, List<AssetDiagnostic> diagnostics, string? path, string location, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        switch (stmt)
        {
            case GealBlockStatement block:
                for (int i = 0; i < block.Body.Count; i++)
                {
                    ValidateStatement(block.Body[i], diagnostics, path, $"{location}.body[{i}]", depth + 1);
                }
                break;

            case GealEmptyStatement:
                break;

            case GealIfStatement ifStmt:
                ValidateExpression(ifStmt.Condition, diagnostics, path, $"{location}.cond", depth + 1);
                ValidateStatement(ifStmt.Then, diagnostics, path, $"{location}.then", depth + 1);
                if (ifStmt.Else is not null)
                {
                    ValidateStatement(ifStmt.Else, diagnostics, path, $"{location}.else", depth + 1);
                }
                break;

            case GealLocalStatement local:
                if (string.IsNullOrWhiteSpace(local.Name))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL001", "Local declaration has an empty variable name.", path, location));
                }
                if (local.Op is not null && !AssignOps.Contains(local.Op))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL002", $"Invalid local assignment operator '{local.Op}'.", path, location));
                }
                if (local.Value is not null)
                {
                    ValidateExpression(local.Value, diagnostics, path, $"{location}.value", depth + 1);
                }
                break;

            case GealReturnStatement ret:
                if (ret.Value is not null)
                {
                    ValidateExpression(ret.Value, diagnostics, path, $"{location}.value", depth + 1);
                }
                break;

            case GealAssignStatement assign:
                if (!AssignOps.Contains(assign.Op))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL002", $"Invalid assignment operator '{assign.Op}'.", path, location));
                }
                ValidateExpression(assign.Target, diagnostics, path, $"{location}.target", depth + 1);
                ValidateExpression(assign.Value, diagnostics, path, $"{location}.value", depth + 1);
                break;

            case GealExprStatement expr:
                ValidateExpression(expr.Value, diagnostics, path, $"{location}.value", depth + 1);
                break;
        }
    }

    private static void ValidateExpression(GealExpression expr, List<AssetDiagnostic> diagnostics, string? path, string location, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        switch (expr)
        {
            case GealBinaryExpression bin:
                if (!BinaryPrecedence.ContainsKey(bin.Op))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL003", $"Unknown GEAL binary operator '{bin.Op}'.", path, location));
                }
                ValidateExpression(bin.Left, diagnostics, path, $"{location}.l", depth + 1);
                ValidateExpression(bin.Right, diagnostics, path, $"{location}.r", depth + 1);
                break;

            case GealUnaryExpression un:
                if (!UnaryOps.Contains(un.Op))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL004", $"Unknown GEAL unary operator '{un.Op}'.", path, location));
                }
                ValidateExpression(un.Operand, diagnostics, path, $"{location}.v", depth + 1);
                break;

            case GealParenExpression paren:
                ValidateExpression(paren.Inner, diagnostics, path, $"{location}.inner", depth + 1);
                break;

            case GealMemberExpression mem:
                if (string.IsNullOrWhiteSpace(mem.Member))
                {
                    diagnostics.Add(new AssetDiagnostic(AssetDiagnosticSeverity.Error, "GEAL005", "Member access has an empty member name.", path, location));
                }
                ValidateExpression(mem.Target, diagnostics, path, $"{location}.of", depth + 1);
                break;

            case GealIndexExpression idx:
                ValidateExpression(idx.Target, diagnostics, path, $"{location}.of", depth + 1);
                ValidateExpression(idx.Index, diagnostics, path, $"{location}.i", depth + 1);
                break;

            case GealLocationExpression loc:
                ValidateExpression(loc.X, diagnostics, path, $"{location}.x", depth + 1);
                ValidateExpression(loc.Y, diagnostics, path, $"{location}.y", depth + 1);
                break;

            case GealCallExpression call:
                ValidateExpression(call.Callee, diagnostics, path, $"{location}.fn", depth + 1);
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    ValidateExpression(call.Arguments[i], diagnostics, path, $"{location}.args[{i}]", depth + 1);
                }
                if (call.TrailingBlock is not null)
                {
                    ValidateStatement(call.TrailingBlock, diagnostics, path, $"{location}.block", depth + 1);
                }
                break;

            case GealLambdaExpression lambda:
                ValidateStatement(lambda.Body, diagnostics, path, $"{location}.body", depth + 1);
                break;

            case GealBlockExpression blk:
                ValidateStatement(blk.Block, diagnostics, path, $"{location}.block", depth + 1);
                break;
        }
    }

    private static string FormatExpression(GealExpression expr, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        return expr switch
        {
            GealIntLiteral i => i.Raw,
            GealFloatLiteral f => f.Raw,
            GealStringLiteral s => s.Raw,
            GealNameExpression n => n.Name,
            GealRawTokensExpression r => string.Join(' ', r.Tokens),
            GealParenExpression p => $"({FormatExpression(p.Inner, depth + 1)})",
            GealBinaryExpression b => FormatBinary(b, depth + 1),
            GealUnaryExpression u => u.Operand is GealBinaryExpression
                ? $"{u.Op}({FormatExpression(u.Operand, depth + 1)})"
                : $"{u.Op}{FormatExpression(u.Operand, depth + 1)}",
            GealMemberExpression m => $"{FormatPostfixTarget(m.Target, depth + 1)}.{m.Member}",
            GealIndexExpression x => $"{FormatPostfixTarget(x.Target, depth + 1)}[{FormatExpression(x.Index, depth + 1)}]",
            GealLocationExpression loc => $"[{FormatExpression(loc.X, depth + 1)}, {FormatExpression(loc.Y, depth + 1)}]",
            GealCallExpression c => FormatCall(c, depth + 1),
            GealLambdaExpression l => $"({string.Join(", ", l.Parameters)}) {FormatBlock(l.Body, 0, depth + 1)}",
            GealBlockExpression b => FormatBlock(b.Block, 0, depth + 1),
            _ => throw new InvalidDataException($"Unsupported GEAL expression node '{expr.GetType().Name}'."),
        };
    }

    private static string FormatBinary(GealBinaryExpression b, int depth)
    {
        int parentPrec = BinaryPrecedence.GetValueOrDefault(b.Op, 0);
        string leftText = FormatExpression(b.Left, depth);
        if (b.Left is GealBinaryExpression leftBin
            && BinaryPrecedence.TryGetValue(leftBin.Op, out int leftPrec)
            && leftPrec < parentPrec)
        {
            leftText = $"({leftText})";
        }

        string rightText = FormatExpression(b.Right, depth);
        if (b.Right is GealBinaryExpression rightBin
            && BinaryPrecedence.TryGetValue(rightBin.Op, out int rightPrec)
            && rightPrec <= parentPrec)
        {
            rightText = $"({rightText})";
        }

        return $"{leftText} {b.Op} {rightText}";
    }

    private static string FormatPostfixTarget(GealExpression target, int depth)
    {
        string text = FormatExpression(target, depth);
        return target is GealBinaryExpression or GealUnaryExpression ? $"({text})" : text;
    }

    private static string FormatCall(GealCallExpression call, int depth)
    {
        string args = string.Join(", ", call.Arguments.Select(a => FormatExpression(a, depth))).TrimEnd();
        string text = $"{FormatPostfixTarget(call.Callee, depth)}({args})";
        if (call.TrailingBlock is not null)
        {
            text += " " + FormatBlock(call.TrailingBlock, 0, depth);
        }

        return text;
    }

    private static string FormatBlock(GealBlockStatement block, int indent, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        if (block.Body.Count == 0)
        {
            return "{ }";
        }

        var sb = new StringBuilder();
        sb.Append("{\n");
        string childPad = new('\t', indent + 1);
        foreach (GealStatement stmt in block.Body)
        {
            AppendStatement(sb, stmt, indent + 1, childPad, depth + 1);
        }

        sb.Append(new string('\t', indent));
        sb.Append('}');
        return sb.ToString();
    }

    private static void AppendStatement(StringBuilder sb, GealStatement stmt, int indent, string pad, int depth)
    {
        if (depth > MaxNestingDepth)
        {
            throw new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        }

        switch (stmt)
        {
            case GealBlockStatement block:
                sb.Append(pad).Append(FormatBlock(block, indent, depth + 1)).Append('\n');
                break;

            case GealEmptyStatement:
                sb.Append(pad).Append(";\n");
                break;

            case GealIfStatement ifStmt:
                sb.Append(pad).Append("if (").Append(FormatExpression(ifStmt.Condition, depth + 1)).Append(")\n");
                GealStatement thenStmt = ifStmt.Else is not null && ifStmt.Then is GealIfStatement
                    ? new GealBlockStatement([ifStmt.Then])
                    : ifStmt.Then;
                AppendStatement(sb, thenStmt, indent, pad, depth + 1);
                if (ifStmt.Else is not null)
                {
                    sb.Append(pad).Append("else\n");
                    AppendStatement(sb, ifStmt.Else, indent, pad, depth + 1);
                }
                break;

            case GealLocalStatement local:
                sb.Append(pad).Append("local ").Append(local.Name);
                if (local.Op is not null && local.Value is not null)
                {
                    sb.Append(' ').Append(local.Op).Append(' ').Append(FormatExpression(local.Value, depth + 1));
                }
                sb.Append(";\n");
                break;

            case GealReturnStatement ret:
                sb.Append(pad).Append("return");
                if (ret.Value is not null)
                {
                    sb.Append(' ').Append(FormatExpression(ret.Value, depth + 1));
                }
                sb.Append(";\n");
                break;

            case GealAssignStatement assign:
                sb.Append(pad)
                    .Append(FormatExpression(assign.Target, depth + 1))
                    .Append(' ')
                    .Append(assign.Op)
                    .Append(' ')
                    .Append(FormatExpression(assign.Value, depth + 1))
                    .Append(";\n");
                break;

            case GealExprStatement expr:
                sb.Append(pad).Append(FormatExpression(expr.Value, depth + 1)).Append(";\n");
                break;

            default:
                throw new InvalidDataException($"Unsupported GEAL statement node '{stmt.GetType().Name}'.");
        }
    }

    private static readonly object DepthExceededDataKey = new();

    private static InvalidDataException CreateDepthExceededException()
    {
        var ex = new InvalidDataException($"GEAL nesting depth exceeds maximum of {MaxNestingDepth}.");
        ex.Data[DepthExceededDataKey] = true;
        return ex;
    }

    private sealed class Parser
    {
        private readonly IReadOnlyList<GealToken> _tokens;
        private int _index;
        private int _depth;

        public Parser(IReadOnlyList<GealToken> tokens, int initialDepth = 0)
        {
            _tokens = tokens;
            _depth = initialDepth;
            if (_depth > MaxNestingDepth)
            {
                throw CreateDepthExceededException();
            }
        }

        private void EnterDepth()
        {
            if (++_depth > MaxNestingDepth)
            {
                throw CreateDepthExceededException();
            }
        }

        private void ExitDepth() => _depth--;

        public bool IsDone => _index >= _tokens.Count;

        private string? Peek(int offset = 0)
        {
            int j = _index + offset;
            return j < _tokens.Count ? _tokens[j].Value : null;
        }

        private GealTokenKind? Kind(int offset = 0)
        {
            int j = _index + offset;
            return j < _tokens.Count ? _tokens[j].Kind : null;
        }

        private bool At(string text)
            => _index < _tokens.Count
               && _tokens[_index].Kind is GealTokenKind.Operator or GealTokenKind.Identifier
               && string.Equals(_tokens[_index].Value, text, StringComparison.Ordinal);

        private string Next()
        {
            if (_index >= _tokens.Count)
            {
                throw new InvalidDataException("Unexpected end of GEAL script.");
            }

            return _tokens[_index++].Value;
        }

        private void Expect(string text)
        {
            if (!At(text))
            {
                throw new InvalidDataException($"Expected '{text}' in GEAL script, found {Context()}.");
            }

            _index++;
        }

        private string Context()
        {
            int start = Math.Max(0, _index - 6);
            int end = Math.Min(_tokens.Count, _index + 6);
            var slice = new List<string>(end - start);
            for (int k = start; k < end; k++)
            {
                slice.Add(_tokens[k].Value);
            }

            return $"'{string.Join(' ', slice)}'";
        }

        public List<GealStatement> ParseStatements(string? endToken)
        {
            var statements = new List<GealStatement>();
            while (!(endToken is not null ? At(endToken) : _index >= _tokens.Count))
            {
                if (_index >= _tokens.Count)
                {
                    throw new InvalidDataException($"Missing '{endToken}' in GEAL script.");
                }

                statements.Add(ParseStatement());
            }

            return statements;
        }

        private GealBlockStatement ParseBlock()
        {
            EnterDepth();
            try
            {
                Expect("{");
                IReadOnlyList<GealStatement> body = ParseStatements("}");
                Expect("}");
                return new GealBlockStatement(body);
            }
            finally
            {
                ExitDepth();
            }
        }

        private GealStatement ParseStatement()
        {
            EnterDepth();
            try
            {
                if (At("{"))
                {
                    return ParseBlock();
                }

                if (At(";"))
                {
                    Next();
                    return new GealEmptyStatement();
                }

                if (At("if"))
                {
                    Next();
                    Expect("(");
                    GealExpression cond = ParseExpression();
                    Expect(")");
                    GealStatement thenBranch = ParseStatement();
                    GealStatement? elseBranch = null;
                    if (At("else"))
                    {
                        Next();
                        elseBranch = ParseStatement();
                    }

                    return new GealIfStatement(cond, thenBranch, elseBranch);
                }

                if (At("local"))
                {
                    Next();
                    if (Kind() != GealTokenKind.Identifier)
                    {
                        throw new InvalidDataException($"Expected identifier after 'local' in GEAL script, found {Context()}.");
                    }

                    string name = Next();
                    string? op = null;
                    GealExpression? val = null;
                    if (Kind() == GealTokenKind.Operator && Peek() is string assignOp && AssignOps.Contains(assignOp))
                    {
                        op = Next();
                        val = ParseExpression();
                    }

                    Expect(";");
                    return new GealLocalStatement(name, op, val);
                }

                if (At("return"))
                {
                    Next();
                    GealExpression? val = null;
                    if (!At(";"))
                    {
                        val = ParseExpression();
                    }

                    Expect(";");
                    return new GealReturnStatement(val);
                }

                GealExpression expr = ParseExpression();
                GealStatement result;
                if (Kind() == GealTokenKind.Operator && Peek() is string opToken && AssignOps.Contains(opToken))
                {
                    string op = Next();
                    result = new GealAssignStatement(expr, op, ParseExpression());
                }
                else
                {
                    result = new GealExprStatement(expr);
                }

                Expect(";");
                return result;
            }
            finally
            {
                ExitDepth();
            }
        }

        public GealExpression ParseExpression(int minPrecedence = 0)
        {
            EnterDepth();
            int chainDepth = 0;
            try
            {
                GealExpression left = ParseUnary();
                while (Kind() == GealTokenKind.Operator
                       && Peek() is string op
                       && BinaryPrecedence.TryGetValue(op, out int prec)
                       && prec >= minPrecedence)
                {
                    EnterDepth();
                    chainDepth++;
                    Next();
                    GealExpression right = ParseExpression(prec + 1);
                    left = new GealBinaryExpression(op, left, right);
                }

                return left;
            }
            finally
            {
                for (int k = 0; k < chainDepth; k++)
                {
                    ExitDepth();
                }

                ExitDepth();
            }
        }

        private GealExpression ParseUnary()
        {
            if (Kind() == GealTokenKind.Operator && Peek() is string op && UnaryOps.Contains(op))
            {
                EnterDepth();
                try
                {
                    Next();
                    return new GealUnaryExpression(op, ParseUnary());
                }
                finally
                {
                    ExitDepth();
                }
            }

            return ParsePostfix(ParsePrimary());
        }

        private bool IsLambda()
        {
            int j = _index + 1;
            if (j < _tokens.Count && !(_tokens[j].Kind == GealTokenKind.Operator && _tokens[j].Value == ")"))
            {
                if (_tokens[j].Kind != GealTokenKind.Identifier)
                {
                    return false;
                }

                j++;
                while (j < _tokens.Count && _tokens[j].Kind == GealTokenKind.Operator && _tokens[j].Value == ",")
                {
                    j++;
                    if (j >= _tokens.Count || _tokens[j].Kind != GealTokenKind.Identifier)
                    {
                        return false;
                    }

                    j++;
                }
            }

            return j + 1 < _tokens.Count
                   && _tokens[j].Kind == GealTokenKind.Operator
                   && _tokens[j].Value == ")"
                   && _tokens[j + 1].Kind == GealTokenKind.Operator
                   && _tokens[j + 1].Value == "{";
        }

        private GealExpression ParsePrimary()
        {
            GealTokenKind? kind = Kind();
            string? value = Peek();
            if (kind is null || value is null)
            {
                throw new InvalidDataException("Expected a value, found end of GEAL script.");
            }

            if (kind == GealTokenKind.Number)
            {
                Next();
                bool isFloat = value.Contains('.', StringComparison.Ordinal)
                               || value.Contains('e', StringComparison.OrdinalIgnoreCase)
                               || value.EndsWith('f')
                               || value.EndsWith('F');
                return isFloat ? new GealFloatLiteral(value) : new GealIntLiteral(value);
            }

            if (kind == GealTokenKind.String)
            {
                Next();
                return new GealStringLiteral(value);
            }

            if (kind == GealTokenKind.Identifier)
            {
                Next();
                return new GealNameExpression(value);
            }

            if (value == "(")
            {
                if (IsLambda())
                {
                    Next();
                    var parameters = new List<string>();
                    if (!At(")"))
                    {
                        while (true)
                        {
                            if (Kind() != GealTokenKind.Identifier)
                            {
                                throw new InvalidDataException($"Expected parameter identifier in GEAL lambda, found {Context()}.");
                            }

                            parameters.Add(Next());
                            if (!At(","))
                            {
                                break;
                            }

                            Next();
                        }
                    }

                    Expect(")");
                    return new GealLambdaExpression(parameters, ParseBlock());
                }

                Next();
                GealExpression inner = ParseExpression();
                Expect(")");
                return new GealParenExpression(inner);
            }

            if (value == "[")
            {
                Next();
                GealExpression x = ParseExpression();
                Expect(",");
                GealExpression y = ParseExpression();
                Expect("]");
                return new GealLocationExpression(x, y);
            }

            if (value == "{")
            {
                return new GealBlockExpression(ParseBlock());
            }

            throw new InvalidDataException($"Unexpected token in GEAL expression at {Context()}.");
        }

        private List<GealExpression> ParseArguments()
        {
            var args = new List<GealExpression>();
            while (!At(")"))
            {
                int end = FindArgumentEnd();
                int start = _index;
                GealExpression value;
                try
                {
                    var slice = new GealToken[end - start];
                    for (int k = 0; k < slice.Length; k++)
                    {
                        slice[k] = _tokens[start + k];
                    }

                    var sub = new Parser(slice, _depth + 1);
                    value = sub.ParseExpression();
                    if (!sub.IsDone)
                    {
                        throw new InvalidDataException("Trailing tokens after argument expression.");
                    }
                }
                catch (InvalidDataException ex) when (!ex.Data.Contains(DepthExceededDataKey))
                {
                    for (int k = start; k < end; k++)
                    {
                        if (_tokens[k].Kind == GealTokenKind.Operator && _tokens[k].Value is "{" or "}")
                        {
                            throw;
                        }
                    }

                    var raw = new string[end - start];
                    for (int k = 0; k < raw.Length; k++)
                    {
                        raw[k] = _tokens[start + k].Value;
                    }

                    value = new GealRawTokensExpression(raw);
                }

                args.Add(value);
                _index = end;
                if (At(","))
                {
                    Next();
                    if (At(")"))
                    {
                        args.Add(new GealRawTokensExpression([]));
                    }
                }
                else if (!At(")"))
                {
                    throw new InvalidDataException($"Expected ',' or ')' in GEAL call arguments near {Context()}.");
                }
            }

            Next();
            return args;
        }

        private int FindArgumentEnd()
        {
            var stack = new Stack<char>();
            for (int j = _index; j < _tokens.Count; j++)
            {
                if (_tokens[j].Kind == GealTokenKind.Operator)
                {
                    string v = _tokens[j].Value;
                    if (v is "(" or "{" or "[")
                    {
                        stack.Push(v[0]);
                    }
                    else if (v is ")" or "}" or "]")
                    {
                        if (stack.Count == 0)
                        {
                            if (v == ")")
                            {
                                return j;
                            }

                            throw new InvalidDataException($"Unexpected '{v}' in GEAL call arguments near {Context()}.");
                        }

                        char open = stack.Pop();
                        char expectedClose = open switch
                        {
                            '(' => ')',
                            '{' => '}',
                            '[' => ']',
                            _ => '\0',
                        };
                        if (v[0] != expectedClose)
                        {
                            throw new InvalidDataException($"Mismatched delimiter '{v}' (expected '{expectedClose}') in GEAL call arguments near {Context()}.");
                        }
                    }
                    else if (v == "," && stack.Count == 0)
                    {
                        return j;
                    }
                }
            }

            throw new InvalidDataException("Missing ')' after GEAL call arguments.");
        }

        private GealExpression ParsePostfix(GealExpression expr)
        {
            int postfixDepth = 0;
            try
            {
                while (Kind() == GealTokenKind.Operator)
                {
                    if (At("."))
                    {
                        EnterDepth();
                        postfixDepth++;
                        Next();
                        if (Kind() != GealTokenKind.Identifier)
                        {
                            throw new InvalidDataException($"Expected member identifier after '.' in GEAL script, found {Context()}.");
                        }

                        expr = new GealMemberExpression(expr, Next());
                    }
                    else if (At("["))
                    {
                        EnterDepth();
                        postfixDepth++;
                        Next();
                        GealExpression idx = ParseExpression();
                        Expect("]");
                        expr = new GealIndexExpression(expr, idx);
                    }
                    else if (At("("))
                    {
                        EnterDepth();
                        postfixDepth++;
                        Next();
                        IReadOnlyList<GealExpression> args = ParseArguments();
                        GealBlockStatement? trailingBlock = At("{") ? ParseBlock() : null;
                        expr = new GealCallExpression(expr, args, trailingBlock);
                    }
                    else
                    {
                        break;
                    }
                }

                return expr;
            }
            finally
            {
                for (int k = 0; k < postfixDepth; k++)
                {
                    ExitDepth();
                }
            }
        }
    }
}
