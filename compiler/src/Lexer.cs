namespace Sablec;

// ---------------------------------------------------------------------------
// Diagnostics: every compiler error carries a source span and renders with a
// caret pointing at the offending text.
// ---------------------------------------------------------------------------

public struct Span
{
    public int Line, Col, Len;      // 1-based line/col
    public string File;
    public Span(string file, int line, int col, int len = 1) { File = file; Line = line; Col = col; Len = len; }
    public static Span Merge(Span a, Span b) => new Span(a.File, a.Line, a.Col, Math.Max(1, b.Col + b.Len - a.Col));
}

public sealed class Diagnostic
{
    public string Message; public Span Span; public bool IsError;
    public Diagnostic(string msg, Span span, bool error = true) { Message = msg; Span = span; IsError = error; }
}

public sealed class CompileException : Exception
{
    public List<Diagnostic> Diagnostics;
    public CompileException(List<Diagnostic> diags) : base(Describe(diags)) { Diagnostics = diags; }

    public static string Describe(List<Diagnostic> diags)
    {
        var first = diags.FirstOrDefault(d => d.IsError);
        if (first == null) return "compilation failed";
        return $"{first.Span.File}({first.Span.Line},{first.Span.Col}): error: {first.Message}";
    }

    // Render all diagnostics with source context lines.
    public string Render(Dictionary<string, string> sources)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var d in Diagnostics)
        {
            string kind = d.IsError ? "error" : "warning";
            string fileKey = d.Span.File ?? "<unknown>";
            sb.Append($"{fileKey}({d.Span.Line},{d.Span.Col}): {kind}: {d.Message}\n");
            if (sources.TryGetValue(fileKey, out string src))
            {
                var lines = src.Split('\n');
                int ln = d.Span.Line - 1;
                if (ln >= 0 && ln < lines.Length)
                {
                    string text = lines[ln].TrimEnd('\r');
                    sb.Append("    " + text + "\n    ");
                    for (int i = 1; i < d.Span.Col && i <= text.Length; i++) sb.Append(text[i - 1] == '\t' ? '\t' : ' ');
                    sb.Append('^');
                    for (int i = 1; i < Math.Max(1, d.Span.Len); i++) sb.Append('~');
                    sb.Append('\n');
                }
            }
        }
        return sb.ToString();
    }
}

// ---------------------------------------------------------------------------
// Tokens
// ---------------------------------------------------------------------------

public enum Tok
{
    Eof, Error,
    Ident, IntLit, LongLit, DoubleLit, StringLit, CharLit, InterpStart, InterpMid, InterpEnd,
    // punctuation / operators
    LBrace, RBrace, LParen, RParen, LBracket, RBracket, Comma, Semi, Dot, Colon, Question, QuestQuest,
    Plus, Minus, Star, Slash, Percent, Amp, Pipe, Caret, Tilde, Bang,
    PlusPlus, MinusMinus,
    Eq, EqEq, BangEq, Lt, Gt, LtEq, GtEq, AmpAmp, PipePipe,
    LShift, RShift, URShift, PlusEq, MinusEq, StarEq, SlashEq, PercentEq, AmpEq, PipeEq, CaretEq, LShiftEq, RShiftEq,
    Arrow,                     // =>
    // keywords
    KwClass, KwInterface, KwEnum, KwNew, KwThis, KwBase, KwNull, KwTrue, KwFalse,
    KwIf, KwElse, KwWhile, KwDo, KwFor, KwForeach, KwIn, KwSwitch, KwCase, KwDefault,
    KwReturn, KwBreak, KwContinue, KwThrow, KwTry, KwCatch, KwFinally,
    KwPublic, KwPrivate, KwStatic, KwVirtual, KwOverride, KwAbstract, KwSealed, KwReadonly, KwConst, KwExtern, KwPartial,
    KwVar, KwIs, KwAs, KwValue,
    KwStruct, KwNamespace, KwUsing, KwRef, KwOut, KwAsync, KwAwait,
}

public sealed class Token
{
    public Tok Kind; public string Text; public Span Span;
    public long IntVal; public double DblVal; public char CharVal;
    // For interpolated strings: parts are literal text; holes are token ranges.
    public List<(string text, List<Token> hole, int line, int col)> InterpParts;

    public Token(Tok k, string text, Span s) { Kind = k; Text = text; Span = s; }
    public bool Is(Tok k) => Kind == k;
    public bool IsKw(string word) => Kind >= Tok.KwClass && KwWord[Kind - Tok.KwClass] == word;
    public static readonly string[] KwWord = {
        "class","interface","enum","new","this","base","null","true","false",
        "if","else","while","do","for","foreach","in","switch","case","default",
        "return","break","continue","throw","try","catch","finally",
        "public","private","static","virtual","override","abstract","sealed","readonly","const","extern","partial",
        "var","is","as","value",
        "struct","namespace","using","ref","out","async","await",
    };
}

// ---------------------------------------------------------------------------
// Lexer
// ---------------------------------------------------------------------------

public sealed class Lexer
{
    readonly string src, file;
    int pos = 0, line = 1, col = 1;
    readonly List<Diagnostic> diags;

    public Lexer(string source, string file, List<Diagnostic> diags) { src = source; this.file = file; this.diags = diags; }

    static readonly Dictionary<string, Tok> keywords = BuildKeywords();
    static Dictionary<string, Tok> BuildKeywords()
    {
        var d = new Dictionary<string, Tok>();
        for (int i = 0; i < Token.KwWord.Length; i++) d[Token.KwWord[i]] = (Tok)((int)Tok.KwClass + i);
        return d;
    }

    char Cur => pos < src.Length ? src[pos] : '\0';
    char Peek(int n = 1) => pos + n < src.Length ? src[pos + n] : '\0';
    void Adv() { if (pos < src.Length) { if (src[pos] == '\n') { line++; col = 1; } else col++; pos++; } }
    Span Here(int len = 1) => new Span(file, line, col, len);
    void Error(string msg, Span s) => diags.Add(new Diagnostic(msg, s));

    public List<Token> Tokenize()
    {
        // shebang: a script may start with `#!...` on the first line
        if (src.StartsWith("#!"))
            while (pos < src.Length && Cur != '\n') Adv();
        var toks = new List<Token>();
        while (true)
        {
            SkipWs();
            if (pos >= src.Length) { toks.Add(new Token(Tok.Eof, "", Here())); return toks; }
            char c = Cur;
            int sl = line, sc = col;

            if (char.IsLetter(c) || c == '_') { toks.Add(IdentOrKeyword()); continue; }
            if (char.IsDigit(c) || (c == '.' && char.IsDigit(Peek()))) { toks.Add(Number()); continue; }
            if (c == '"')
            {
                toks.Add(StringToken(false)); continue;
            }
            if (c == '@' && Peek() == '"') { Adv(); toks.Add(StringToken(true)); continue; }
            if (c == '$' && Peek() == '"') { Adv(); toks.Add(InterpToken()); continue; }
            if (c == '\'') { toks.Add(CharToken()); continue; }

            Tok t = Operator();
            if (t == Tok.Error) { Error($"unexpected character '{c}'", Here()); Adv(); continue; }
            toks.Add(new Token(t, src.Substring(pos - (col - sc), Math.Max(1, col - sc)), new Span(file, sl, sc, Math.Max(1, col - sc))));
        }
    }

    void SkipWs()
    {
        while (pos < src.Length)
        {
            char c = Cur;
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { Adv(); continue; }
            if (c == '/' && Peek() == '/') { while (pos < src.Length && Cur != '\n') Adv(); continue; }
            if (c == '/' && Peek() == '*')
            {
                var s = Here(2); Adv(); Adv();
                while (pos < src.Length && !(Cur == '*' && Peek() == '/')) Adv();
                if (pos >= src.Length) Error("unterminated block comment", s); else { Adv(); Adv(); }
                continue;
            }
            break;
        }
    }

    Token IdentOrKeyword()
    {
        int sl = line, sc = col, start = pos;
        while (char.IsLetterOrDigit(Cur) || Cur == '_') Adv();
        string text = src.Substring(start, pos - start);
        return keywords.TryGetValue(text, out Tok k) ? new Token(k, text, new Span(file, sl, sc, pos - start))
                                                     : new Token(Tok.Ident, text, new Span(file, sl, sc, pos - start));
    }

    Token Number()
    {
        int sl = line, sc = col, start = pos;
        bool isDouble = false, isLong = false, isHex = false, isBin = false;
        if (Cur == '0' && (Peek() == 'x' || Peek() == 'X')) { isHex = true; Adv(); Adv(); }
        else if (Cur == '0' && (Peek() == 'b' || Peek() == 'B')) { isBin = true; Adv(); Adv(); }

        while (char.IsLetterOrDigit(Cur) || Cur == '_' || Cur == '.')
        {
            if (Cur == '_') { Adv(); continue; }
            if (Cur == '.') { if (isHex || isBin) break; isDouble = true; Adv(); continue; }
            if ((Cur == 'e' || Cur == 'E') && !isHex && !isBin) { isDouble = true; Adv(); if (Cur == '+' || Cur == '-') Adv(); continue; }
            Adv();
        }
        if (Cur == 'f' || Cur == 'F' || Cur == 'd' || Cur == 'D') { isDouble = true; Adv(); }
        else if (Cur == 'l' || Cur == 'L') { isLong = true; Adv(); }

        string raw = src.Substring(start, pos - start);
        var span = new Span(file, sl, sc, pos - start);
        if (isDouble)
        {
            string s = raw.Replace("_", "").TrimEnd('f', 'F', 'd', 'D');
            if (!double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out double d))
            { Error($"invalid double literal '{raw}'", span); d = 0; }
            return new Token(Tok.DoubleLit, raw, span) { DblVal = d };
        }
        string digits = raw.Replace("_", "");
        if (isLong) digits = digits.TrimEnd('l', 'L');
        try
        {
            ulong v = isHex ? Convert.ToUInt64(digits.Substring(2), 16)
                     : isBin ? Convert.ToUInt64(digits.Substring(2), 2)
                     : ulong.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
            if (isLong || v > int.MaxValue) return new Token(Tok.LongLit, raw, span) { IntVal = unchecked((long)v) };
            return new Token(Tok.IntLit, raw, span) { IntVal = (int)v };
        }
        catch
        {
            Error($"invalid numeric literal '{raw}'", span);
            return new Token(Tok.IntLit, raw, span) { IntVal = 0 };
        }
    }

    char ReadEscape(bool raw)
    {
        if (raw) { char r0 = Cur; Adv(); return r0; } // verbatim strings: "" handled by caller, backslash literal
        char c = Cur; Adv();
        switch (c)
        {
            case 'n': return '\n'; case 't': return '\t'; case 'r': return '\r'; case '0': return '\0';
            case '\\': return '\\'; case '"': return '"'; case '\'': return '\'';
            case 'u':
                {
                    var s = Here(6); string hex = "";
                    for (int i = 0; i < 4; i++) { if (!Uri.IsHexDigit(Cur)) { Error("\\u escape needs 4 hex digits", s); return '\0'; } hex += Cur; Adv(); }
                    return (char)Convert.ToUInt32(hex, 16);
                }
            default:
                Error($"invalid escape '\\{c}'", new Span(file, line, col - 1, 2));
                return c;
        }
    }

    Token StringToken(bool verbatim)
    {
        int sl = line, sc = col; Adv(); // opening quote
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            if (pos >= src.Length) { Error("unterminated string literal", new Span(file, sl, sc)); break; }
            char c = Cur;
            if (c == '"')
            {
                if (verbatim && Peek() == '"') { sb.Append('"'); Adv(); Adv(); continue; }
                Adv(); break;
            }
            if (c == '\\' && !verbatim) { Adv(); sb.Append(ReadEscape(false)); continue; }
            if (c == '\n') { Error("newline in string literal", new Span(file, line, col)); break; }
            sb.Append(c); Adv();
        }
        return new Token(Tok.StringLit, sb.ToString(), new Span(file, sl, sc, pos - sc));
    }

    // $"...{expr}...{expr}..." -> InterpStart token carrying parts and hole tokens.
    Token InterpToken()
    {
        int sl = line, sc = col; Adv(); // $
        Adv();                          // "
        var parts = new List<(string, List<Token>, int, int)>();
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            if (pos >= src.Length) { Error("unterminated interpolated string", new Span(file, sl, sc)); break; }
            char c = Cur;
            if (c == '"') { Adv(); parts.Add((sb.ToString(), null, 0, 0)); break; }
            if (c == '\\' && Peek() != '{' && Peek() != '}') { Adv(); sb.Append(ReadEscape(false)); continue; }
            if (c == '{' && Peek() == '{') { sb.Append('{'); Adv(); Adv(); continue; }
            if (c == '}' && Peek() == '}') { sb.Append('}'); Adv(); Adv(); continue; }
            if (c == '{')
            {
                parts.Add((sb.ToString(), null, 0, 0)); sb.Clear();
                Adv(); // consume '{'
                var hole = new List<Token>();
                int depth = 0, hl = line, hc = col;
                // Reuse a nested lexer over the raw span until the matching '}'.
                int start = pos; int parenDepth = 0; bool inStr = false; char strQ = '\0';
                while (pos < src.Length)
                {
                    char h = Cur;
                    if (inStr) { if (h == '\\') { Adv(); Adv(); continue; } if (h == strQ) inStr = false; Adv(); continue; }
                    if (h == '"' || h == '\'') { inStr = true; strQ = h; Adv(); continue; }
                    if (h == '(' || h == '[') { parenDepth++; Adv(); continue; }
                    if (h == ')' || h == ']') { parenDepth--; Adv(); continue; }
                    if (h == '}' && parenDepth == 0) break;
                    Adv();
                }
                if (pos >= src.Length) { Error("unterminated interpolation hole", new Span(file, hl, hc)); break; }
                string holeSrc = src.Substring(start, pos - start);
                if (holeSrc.Trim().Length == 0) Error("empty interpolation hole", new Span(file, hl, hc));
                var sub = new Lexer(holeSrc, file, diags);
                hole = sub.Tokenize();
                Adv(); // consume '}'
                parts.Add(("", hole, hl, hc));
                continue;
            }
            if (c == '\\') { Adv(); sb.Append(ReadEscape(false)); continue; } // \{ \}
            sb.Append(c); Adv();
        }
        var tok = new Token(Tok.InterpStart, "", new Span(file, sl, sc, pos - sc)) { InterpParts = parts };
        return tok;
    }

    Token CharToken()
    {
        int sl = line, sc = col; Adv();
        char v;
        if (pos >= src.Length) { Error("unterminated char literal", new Span(file, sl, sc)); return new Token(Tok.CharLit, "", new Span(file, sl, sc)); }
        if (Cur == '\\') { Adv(); v = ReadEscape(false); }
        else { v = Cur; Adv(); }
        if (Cur == '\'') Adv();
        else { Error("char literal must contain exactly one character", new Span(file, sl, sc, 2)); while (pos < src.Length && Cur != '\'') Adv(); if (pos < src.Length) Adv(); }
        return new Token(Tok.CharLit, v.ToString(), new Span(file, sl, sc, 1)) { CharVal = v };
    }

    Tok Operator()
    {
        char c = Cur;
        Span s = Here(2);
        switch (c)
        {
            case '{': Adv(); return Tok.LBrace; case '}': Adv(); return Tok.RBrace;
            case '(': Adv(); return Tok.LParen; case ')': Adv(); return Tok.RParen;
            case '[': Adv(); return Tok.LBracket; case ']': Adv(); return Tok.RBracket;
            case ',': Adv(); return Tok.Comma; case ';': Adv(); return Tok.Semi;
            case '.': Adv(); return Tok.Dot; case ':': Adv(); return Tok.Colon;
            case '?':
                Adv();
                if (Cur == '?') { Adv(); return Tok.QuestQuest; }
                return Tok.Question;
            case '+':
                Adv();
                if (Cur == '+') { Adv(); return Tok.PlusPlus; }
                if (Cur == '=') { Adv(); return Tok.PlusEq; }
                return Tok.Plus;
            case '-':
                Adv();
                if (Cur == '-') { Adv(); return Tok.MinusMinus; }
                if (Cur == '=') { Adv(); return Tok.MinusEq; }
                if (Cur == '>') { Adv(); return Tok.Arrow; }
                return Tok.Minus;
            case '*': Adv(); if (Cur == '=') { Adv(); return Tok.StarEq; } return Tok.Star;
            case '/': Adv(); if (Cur == '=') { Adv(); return Tok.SlashEq; } return Tok.Slash;
            case '%': Adv(); if (Cur == '=') { Adv(); return Tok.PercentEq; } return Tok.Percent;
            case '&':
                Adv();
                if (Cur == '&') { Adv(); return Tok.AmpAmp; }
                if (Cur == '=') { Adv(); return Tok.AmpEq; }
                return Tok.Amp;
            case '|':
                Adv();
                if (Cur == '|') { Adv(); return Tok.PipePipe; }
                if (Cur == '=') { Adv(); return Tok.PipeEq; }
                return Tok.Pipe;
            case '^': Adv(); if (Cur == '=') { Adv(); return Tok.CaretEq; } return Tok.Caret;
            case '~': Adv(); return Tok.Tilde;
            case '!': Adv(); if (Cur == '=') { Adv(); return Tok.BangEq; } return Tok.Bang;
            case '=': Adv(); if (Cur == '=') { Adv(); return Tok.EqEq; } if (Cur == '>') { Adv(); return Tok.Arrow; } return Tok.Eq;
            case '<':
                Adv();
                if (Cur == '<')
                {
                    Adv();
                    if (Cur == '=') { Adv(); return Tok.LShiftEq; }
                    return Tok.LShift;
                }
                if (Cur == '=') { Adv(); return Tok.LtEq; }
                return Tok.Lt;
            case '>':
                Adv();
                if (Cur == '>')
                {
                    Adv();
                    if (Cur == '>') { Adv(); return Tok.URShift; }
                    if (Cur == '=') { Adv(); return Tok.RShiftEq; }
                    return Tok.RShift;
                }
                if (Cur == '=') { Adv(); return Tok.GtEq; }
                return Tok.Gt;
            default: return Tok.Error;
        }
    }
}
