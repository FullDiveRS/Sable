namespace Sablec;

// ---------------------------------------------------------------------------
// Parser: Sable source -> AST. C#-flavored grammar (no namespaces/generics in
// v1; see docs/LANGUAGE.md for the full grammar).
// ---------------------------------------------------------------------------

public sealed class Parser
{
    readonly List<Token> toks;
    int pos = 0;
    readonly string file;
    readonly List<Diagnostic> diags;

    public Parser(List<Token> tokens, string file, List<Diagnostic> diags) { toks = tokens; this.file = file; this.diags = diags; }

    Token Cur => toks[pos];
    Token Peek(int n = 1) => pos + n < toks.Count ? toks[pos + n] : toks[^1];
    bool At(Tok k) => Cur.Kind == k;
    bool AtKw(string w) => Cur.Kind >= Tok.KwClass && Token.KwWord[Cur.Kind - Tok.KwClass] == w && Cur.Kind != Tok.KwValue;
    Token Next() { var t = toks[pos]; if (pos < toks.Count - 1) pos++; return t; }
    bool Eat(Tok k) { if (At(k)) { Next(); return true; } return false; }
    bool EatKw(string w) { if (AtKw(w)) { Next(); return true; } return false; }
    Span PrevSpan { get { int i = pos - 1; return i >= 0 && i < toks.Count ? toks[i].Span : toks[pos].Span; } }
    Span CurSpan => Cur.Span;

    void Error(string msg, Span s) => diags.Add(new Diagnostic(msg, s));
    void ErrorAtCur(string msg) => diags.Add(new Diagnostic(msg, CurSpan));

    Token Expect(Tok k, string what)
    {
        if (At(k)) return Next();
        ErrorAtCur($"expected {what}, found '{Cur.Text switch { "" => Token.KwWord[(int)Cur.Kind - (int)Tok.KwClass], var t => t }}'");
        return new Token(k, "", CurSpan);
    }
    string ExpectIdent(string what = "identifier")
    {
        if (At(Tok.Ident) || At(Tok.KwValue)) return Next().Text;
        ErrorAtCur($"expected {what}, found '{Show(Cur)}'");
        return "<error>";
    }
    static string Show(Token t) => t.Kind == Tok.Eof ? "end of file" : t.Kind >= Tok.KwClass ? Token.KwWord[(int)t.Kind - (int)Tok.KwClass] : t.Text;

    // ---------------- Compilation unit ----------------
    public Compilation ParseCompilationUnit()
    {
        var comp = new Compilation();
        ParseUnitBody(comp, comp.Usings, "", fileScoped: false);
        return comp;
    }

    // A unit body is a sequence of using directives, namespace declarations and
    // top-level type declarations. Nested namespace blocks merge prefixes.
    // A unit whose leading tokens are STATEMENTS (script mode) collects them
    // into comp.TopLevelStmts; type declarations may still follow them.
    void ParseUnitBody(Compilation comp, List<string> usings, string nsPrefix, bool fileScoped)
    {
        while (!At(Tok.Eof) && !(fileScoped && At(Tok.RBrace)))
        {
            if (Eat(Tok.Semi)) continue;
            if (AtKw("using")) { usings.Add(ParseUsing()); continue; }
            if (AtKw("namespace")) { ParseNamespace(comp, usings, nsPrefix); continue; }
            if (StartsStatement())
            {
                if (nsPrefix != "")
                    Error("top-level statements are only allowed outside a namespace (script mode)", CurSpan);
                var st = ParseStmt();
                comp.TopLevelStmts ??= new List<Stmt>();
                if (comp.TopLevelStmts.Count == 0) comp.ScriptSpan = st.Span;
                comp.TopLevelStmts.Add(st);
                continue;
            }
            var cls = ParseClass(nsPrefix);
            if (cls != null) comp.Classes.Add(cls);
        }
    }

    // true when the current token can begin a statement (script mode):
    // everything except end-of-file, braces that close an enclosing unit, and
    // the keywords that only appear at the head of a type declaration.
    bool StartsStatement()
    {
        switch (Cur.Kind)
        {
            case Tok.Eof:
            case Tok.RBrace:
            case Tok.KwClass: case Tok.KwInterface: case Tok.KwEnum: case Tok.KwStruct:
            case Tok.KwNamespace: case Tok.KwUsing:
            case Tok.KwPublic: case Tok.KwPrivate: case Tok.KwStatic: case Tok.KwVirtual:
            case Tok.KwOverride: case Tok.KwAbstract: case Tok.KwSealed: case Tok.KwReadonly:
            case Tok.KwConst: case Tok.KwExtern: case Tok.KwPartial: case Tok.KwAsync:
                return false;
            default:
                return true;
        }
    }

    string ParseUsing()
    {
        Next(); // 'using'
        var sb = new System.Text.StringBuilder();
        sb.Append(ExpectIdent("namespace name after 'using'"));
        while (Eat(Tok.Dot)) { sb.Append('.'); sb.Append(ExpectIdent("namespace name after '.'")); }
        Expect(Tok.Semi, "';' after using directive");
        return sb.ToString();
    }

    void ParseNamespace(Compilation comp, List<string> usings, string nsPrefix)
    {
        Next(); // 'namespace'
        var sb = new System.Text.StringBuilder(nsPrefix);
        if (sb.Length > 0) sb.Append('.');
        sb.Append(ExpectIdent("namespace name"));
        while (Eat(Tok.Dot)) { sb.Append('.'); sb.Append(ExpectIdent("namespace name after '.'")); }
        string ns = sb.ToString();
        if (Eat(Tok.Semi)) ParseUnitBody(comp, usings, ns, fileScoped: false);          // file-scoped
        else
        {
            Expect(Tok.LBrace, "'{' or ';' after namespace declaration");
            ParseUnitBody(comp, usings, ns, fileScoped: true);
            Expect(Tok.RBrace, "'}' to close namespace");
        }
    }

    static readonly string[] ModWords = { "public", "private", "static", "virtual", "override", "abstract", "sealed", "readonly", "const", "extern" };

    List<string> ParseModifiers(out Mods mods)
    {
        mods = Mods.None;
        var list = new List<string>();
        while (true)
        {
            if (Cur.Kind >= Tok.KwClass && Cur.Kind <= Tok.KwExtern && ModWords.Contains(Token.KwWord[Cur.Kind - Tok.KwClass]))
            {
                string w = Next().Text;
                list.Add(w);
                mods |= w switch
                {
                    "public" => Mods.Public, "private" => Mods.Private, "static" => Mods.Static,
                    "virtual" => Mods.Virtual, "override" => Mods.Override, "abstract" => Mods.Abstract,
                    "sealed" => Mods.Sealed, "readonly" => Mods.Readonly, "const" => Mods.Const, "extern" => Mods.Extern,
                    _ => Mods.None
                };
            }
            else if (At(Tok.KwAsync)) { Next(); list.Add("async"); mods |= Mods.Async; }
            else break;
        }
        return list;
    }

    public static readonly HashSet<string> PrimNames = new() { "int", "long", "bool", "double", "char", "string", "object", "void" };

    ClassDecl ParseClass(string nsPrefix = "")
    {
        var mods = ParseModifiers(out var modFlags);
        if (modFlags.HasFlag(Mods.Abstract) && modFlags.HasFlag(Mods.Sealed))
            Error("a class cannot be both abstract and sealed", CurSpan);

        if (EatKw("class") || EatKw("interface") || EatKw("enum") || EatKw("struct"))
        {
            bool isInterface = toks[pos - 1].Text == "interface";
            bool isEnum = toks[pos - 1].Text == "enum";
            bool isStruct = toks[pos - 1].Text == "struct";
            var cls = ParseClassBody(mods, modFlags, isInterface, isEnum, isStruct, nsPrefix);
            return cls;
        }
        ErrorAtCur("expected 'class', 'struct', 'interface', 'enum' or 'namespace' at top level");
        SyncToClassStart();
        return null;
    }

    void SyncToClassStart()
    {
        while (!At(Tok.Eof) && !AtKw("class") && !AtKw("interface") && !AtKw("enum") && !AtKw("struct") && !AtKw("namespace") && !AtKw("using")) Next();
    }

    ClassDecl ParseClassBody(List<string> mods, Mods modFlags, bool isInterface, bool isEnum, bool isStruct, string nsPrefix)
    {
        var cls = new ClassDecl
        {
            Modifiers = mods, Mods = modFlags, IsInterface = isInterface, IsEnum = isEnum, IsStruct = isStruct, File = file,
            Name = ExpectIdent(isInterface ? "interface name" : isEnum ? "enum name" : isStruct ? "struct name" : "class name"),
            Span = PrevSpan, Namespace = nsPrefix ?? ""
        };
        if (cls.Name == "<error>") { cls.Name = $"__anon{pos}"; }
        if (PrimNames.Contains(cls.Name) || cls.Name == "var")
            Error($"'{cls.Name}' is a reserved type name", cls.Span);
        cls.IsStaticClass = modFlags.HasFlag(Mods.Static);

        // generic type parameters: class Foo<T> / class Dict<K, V>
        // (parsed BEFORE the base clause so `class Task<R> : Task` works)
        if (At(Tok.Lt)) cls.TypeParams = ParseTypeParams();

        if (Eat(Tok.Colon))
        {
            var first = ParseTypeRef();
            if (isInterface) Error("interfaces cannot have a base type", first.Span);
            if (isStruct) Error("structs cannot have a base type (they cannot participate in inheritance)", first.Span);
            cls.BaseName = first.Name;
            while (Eat(Tok.Comma)) cls.InterfaceNames.Add(ParseTypeRef().Name);
        }

        Expect(Tok.LBrace, "'{'");
        if (isEnum) ParseEnumMembers(cls);
        else ParseClassMembers(cls);
        Expect(Tok.RBrace, "'}' or member declaration");
        return cls;
    }

    List<string> ParseTypeParams()
    {
        Expect(Tok.Lt, "'<' to open type parameter list");
        var ps = new List<string>();
        if (!At(Tok.Gt))
        {
            do { ps.Add(ExpectIdent("type parameter name")); } while (Eat(Tok.Comma));
        }
        Expect(Tok.Gt, "'>' to close type parameter list");
        return ps;
    }

    void ParseEnumMembers(ClassDecl cls)
    {
        // constants: NAME [ ( args ) [ { overrides } ] ] (, ...)* [ ; members ]
        if (At(Tok.RBrace)) return; // empty enum
        while (!At(Tok.Semi) && !At(Tok.RBrace) && !At(Tok.Eof))
        {
            var ec = new EnumConstDecl { Span = CurSpan, Modifiers = new List<string>() };
            ec.Name = ExpectIdent("enum constant");
            if (Eat(Tok.LParen))
            {
                ec.Args = new List<Expr>();
                if (!At(Tok.RParen))
                {
                    do { ec.Args.Add(ParseExpr()); } while (Eat(Tok.Comma));
                }
                Expect(Tok.RParen, "')' after enum constant arguments");
            }
            else ec.Args = new List<Expr>();
            if (At(Tok.LBrace))
            {
                Next();
                ec.Body = new List<MethodDecl>();
                while (!At(Tok.RBrace) && !At(Tok.Eof))
                {
                    var m = ParseMember(cls, inConstantBody: true);
                    if (m is MethodDecl md) ec.Body.Add(md);
                    else Error("enum constant bodies may only contain method overrides", CurSpan);
                }
                Expect(Tok.RBrace, "'}'");
            }
            cls.EnumConsts.Add(ec);
            if (!Eat(Tok.Comma)) break;
        }
        if (cls.EnumConsts.Count > 0 && !At(Tok.RBrace)) Expect(Tok.Semi, "';' after enum constants");
        else if (cls.EnumConsts.Count == 0 && At(Tok.Semi)) Error("enum with no constants is not allowed", CurSpan);
        ParseClassMembers(cls);
    }

    void ParseClassMembers(ClassDecl cls)
    {
        while (!At(Tok.RBrace) && !At(Tok.Eof))
        {
            if (Eat(Tok.Semi)) continue;
            ParseMember(cls, false);
        }
    }

    MemberDecl ParseMember(ClassDecl cls, bool inConstantBody)
    {
        var mods = ParseModifiers(out var modFlags);
        if (modFlags.HasFlag(Mods.Abstract) && !cls.IsInterface && modFlags.HasFlag(Mods.Private))
            Error("abstract members cannot be private", CurSpan);

        var type = ParseTypeRef();

        // indexer: Type this[params]
        if (AtKw("this") && Peek().Is(Tok.LBracket))
        {
            Next();
            var prop = ParseIndexer(cls, mods, modFlags, type);
            return prop;
        }

        // constructor: `public ClassName(...) : base(...) { ... }`
        if (At(Tok.LParen) && type.ArrayDepth == 0 && type.Name == cls.Name && !inConstantBody)
        {
            var m = new CtorDecl
            {
                Modifiers = mods, Mods = modFlags, Name = cls.Name,
                RetType = new TypeRef { Name = "void", Span = type.Span },
                IsCtor = true, Span = PrevSpan,
            };
            ParseParams(m.Params);
            if (At(Tok.Colon) && (Peek().IsKw("base") || Peek().IsKw("this")))
            {
                Next();
                bool thisCall = Next().Text == "this";
                m.BaseCall = new TypeRef { Name = thisCall ? "this" : "base", Span = PrevSpan };
                Expect(Tok.LParen, "'('");
                m.BaseArgs = new List<Expr>();
                if (!At(Tok.RParen)) { do { m.BaseArgs.Add(ParseExpr()); } while (Eat(Tok.Comma)); }
                Expect(Tok.RParen, "')'");
            }
            if (At(Tok.LBrace)) m.Body = ParseBlock();
            else if (Eat(Tok.Semi)) { }
            else ErrorAtCur("expected constructor body");
            cls.Ctors.Add(m);
            return m;
        }

        string name = ExpectIdent("member name");

        // operator overload: `public static Vec operator +(Vec a, Vec b)`
        if (name == "operator" && IsOperatorToken(Cur))
        {
            string op = Next().Text;
            var od = new OperatorDecl { Modifiers = mods, Mods = modFlags, Name = "operator", RetType = type, Span = PrevSpan, OpName = op };
            ParseParams(od.Params);
            if (At(Tok.Arrow))
            {
                Next();
                od.ExprBody = ParseExpr();
                Expect(Tok.Semi, "';'");
            }
            else if (At(Tok.LBrace)) od.Body = ParseBlock();
            else Expect(Tok.Semi, "operator body");
            cls.Operators.Add(od);
            return od;
        }

        // generic method type parameters: T Max<T>(T a, T b)
        List<string> methodTypeParams = null;
        if (At(Tok.Lt) && !isCtorName(type.Name, cls.Name)) methodTypeParams = ParseTypeParams();

        if (At(Tok.LParen))  // method or constructor
        {
            bool isCtor = name == cls.Name && !inConstantBody;
            var m = ParseMethodOrCtor(cls, mods, modFlags, type, name, isCtor);
            if (methodTypeParams != null) m.TypeParams = methodTypeParams;
            return m;
        }
        if (At(Tok.Arrow))   // expression-bodied property getter
        {
            Next();
            var p = new PropertyDecl { Name = name, Type = type, Modifiers = mods, Mods = modFlags, Span = PrevSpan,
                                       HasGet = true, GetExpr = ParseExpr() };
            Expect(Tok.Semi, "';'");
            cls.Properties.Add(p);
            return p;
        }
        if (At(Tok.LBrace))  // property with accessors
        {
            var p = ParseProperty(cls, mods, modFlags, type, name);
            cls.Properties.Add(p);
            return p;
        }
        // field
        var f = new FieldDecl { Name = name, Type = type, Modifiers = mods, Mods = modFlags, Span = PrevSpan };
        if (Eat(Tok.Eq)) f.Init = ParseExpr();
        cls.Fields.Add(f);
        while (Eat(Tok.Comma))
        {
            string n2 = ExpectIdent("field name");
            var f2 = new FieldDecl { Name = n2, Type = type, Modifiers = mods, Mods = modFlags, Span = PrevSpan };
            if (Eat(Tok.Eq)) f2.Init = ParseExpr();
            f2.Span = PrevSpan;
            cls.Fields.Add(f2);
        }
        Expect(Tok.Semi, "';' after field declaration");
        return f;
    }

    static bool IsOperatorToken(Token t)
    {
        return t.Is(Tok.Plus) || t.Is(Tok.Minus) || t.Is(Tok.Star) || t.Is(Tok.Slash) || t.Is(Tok.Percent)
            || t.Is(Tok.EqEq) || t.Is(Tok.BangEq) || t.Is(Tok.Lt) || t.Is(Tok.LtEq) || t.Is(Tok.Gt)
            || t.Is(Tok.GtEq) || t.Is(Tok.Bang) || t.Is(Tok.Tilde);
    }

    static bool isCtorName(string a, string b) => a == b;

    MethodDecl ParseMethodOrCtor(ClassDecl cls, List<string> mods, Mods modFlags, TypeRef retType, string name, bool isCtor)
    {
        var m = new MethodDecl
        {
            Modifiers = mods, Mods = modFlags, Name = name, RetType = retType, IsCtor = isCtor, Span = PrevSpan
        };
        if (retType.Name == "var") Error("'var' cannot be used as a return type", retType.Span);
        ParseParams(m.Params);
        if (isCtor && At(Tok.Colon) && (Peek().IsKw("base") || Peek().IsKw("this")))
        {
            Next();
            bool thisCall = Next().Text == "this";
            m.BaseCall = new TypeRef { Name = thisCall ? "this" : "base", Span = PrevSpan };
            Expect(Tok.LParen, "'('");
            m.BaseArgs = new List<Expr>();
            if (!At(Tok.RParen)) { do { m.BaseArgs.Add(ParseExpr()); } while (Eat(Tok.Comma)); }
            Expect(Tok.RParen, "')'");
        }
        if (At(Tok.Arrow))
        {
            if (isCtor) Error("constructors cannot have an expression body", CurSpan);
            Next();
            m.ExprBody = ParseExpr();
            Expect(Tok.Semi, "';'");
        }
        else if (At(Tok.LBrace)) m.Body = ParseBlock();
        else { Expect(Tok.Semi, "method body"); if (!modFlags.HasFlag(Mods.Abstract) && !cls.IsInterface && !modFlags.HasFlag(Mods.Extern) && !cls.IsEnum) Error($"method '{name}' has no body", m.Span); }
        if (isCtor) cls.Ctors.Add((CtorDecl)m);
        else cls.Methods.Add(m);
        return m;
    }

    void ParseParams(List<Param> ps)
    {
        Expect(Tok.LParen, "'('");
        if (!At(Tok.RParen))
        {
            do
            {
                var p = new Param { Span = CurSpan };
                // ref/out parameter modifiers
                if (At(Tok.KwRef)) { Next(); p.RefKind = 1; }
                else if (At(Tok.KwOut)) { Next(); p.RefKind = 2; }
                ParseModifiers(out _);   // no other parameter modifiers
                p.Type = ParseTypeRef();
                p.Name = ExpectIdent("parameter name");
                ps.Add(p);
            } while (Eat(Tok.Comma));
        }
        Expect(Tok.RParen, "')' in parameter list");
    }

    PropertyDecl ParseProperty(ClassDecl cls, List<string> mods, Mods modFlags, TypeRef type, string name)
    {
        var p = new PropertyDecl { Name = name, Type = type, Modifiers = mods, Mods = modFlags, Span = PrevSpan };
        Expect(Tok.LBrace, "'{'");
        while (At(Tok.Ident) && (Cur.Text == "get" || Cur.Text == "set"))
        {
            bool isGet = Next().Text == "get";
            if (isGet && p.HasGet) Error($"duplicate 'get' accessor on property '{name}'", PrevSpan);
            if (!isGet && p.HasSet) Error($"duplicate 'set' accessor on property '{name}'", PrevSpan);
            if (isGet) p.HasGet = true; else p.HasSet = true;
            if (At(Tok.Arrow))
            {
                Next();
                var e = ParseExpr();
                var blk = new Block { Span = PrevSpan };
                blk.Stmts.Add(new ReturnStmt { Value = e, Span = e.Span });
                if (isGet) p.GetBody = blk; else p.SetBody = blk;
                Expect(Tok.Semi, "';'");
            }
            else if (At(Tok.LBrace))
            {
                var blk = ParseBlock();
                if (isGet) p.GetBody = blk; else p.SetBody = blk;
            }
            else if (Eat(Tok.Semi)) { if (isGet) p.AutoGet = true; else p.AutoSet = true; }
            else ErrorAtCur("expected accessor body, ';' or '=>'");
        }
        Expect(Tok.RBrace, "'}' after accessors");
        if (!p.HasGet && !p.HasSet) Error($"property '{name}' needs at least one accessor", p.Span);
        if (p.HasGet && p.GetBody == null && !p.AutoGet) Error($"property '{name}': 'get' has no body", p.Span);
        if (p.HasSet && p.SetBody == null && !p.AutoSet) Error($"property '{name}': 'set' has no body", p.Span);
        if (Eat(Tok.Eq))
        {
            if (p.AutoGet && p.AutoSet) p.AutoInit = ParseExpr();
            else Error($"only auto-properties can have an initializer ('{name}')", PrevSpan);
            Expect(Tok.Semi, "';' after property");
        }
        return p;
    }

    PropertyDecl ParseIndexer(ClassDecl cls, List<string> mods, Mods modFlags, TypeRef type)
    {
        var p = new PropertyDecl { Name = "Item", Type = type, Modifiers = mods, Mods = modFlags, Span = PrevSpan, AsIndexer = new IndexerDecl() };
        Expect(Tok.LBracket, "'['");
        if (!At(Tok.RBracket))
        {
            do
            {
                var pr = new Param { Span = CurSpan };
                pr.Type = ParseTypeRef();
                pr.Name = ExpectIdent("indexer parameter name");
                p.AsIndexer.Params.Add(pr);
            } while (Eat(Tok.Comma));
        }
        Expect(Tok.RBracket, "']'");
        if (p.AsIndexer.Params.Count != 1) Error("indexers must take exactly one parameter", p.Span);
        Expect(Tok.LBrace, "'{'");
        while (At(Tok.Ident) && (Cur.Text == "get" || Cur.Text == "set"))
        {
            bool isGet = Next().Text == "get";
            if (isGet) { p.HasGet = true; p.GetBody = ParseAccessorBody(); }
            else { p.HasSet = true; p.SetBody = ParseAccessorBody(); }
        }
        Expect(Tok.RBrace, "'}' after accessors");
        return p;
    }

    Block ParseAccessorBody()
    {
        if (At(Tok.Arrow))
        {
            Next();
            var e = ParseExpr();
            var blk = new Block { Span = PrevSpan };
            blk.Stmts.Add(new ReturnStmt { Value = e, Span = e.Span });
            Expect(Tok.Semi, "';'");
            return blk;
        }
        return ParseBlock();
    }

    // ---------------- Types ----------------
    TypeRef ParseTypeRef(bool inDecl = true)
    {
        var t = new TypeRef { Span = CurSpan };
        if (At(Tok.Ident) || (Cur.Kind >= Tok.KwClass && PrimNames.Contains(Token.KwWord[Cur.Kind - Tok.KwClass])))
        {
            t.Name = Next().Text;
            // dotted namespace-qualified type name: App.Inner.Q
            while (At(Tok.Dot) && Peek().Is(Tok.Ident))
            {
                Next();
                t.Name += "." + Next().Text;
            }
        }
        else { ErrorAtCur("expected a type name"); t.Name = "<error>"; Next(); }
        while (At(Tok.Lt))
        {
            var args = TryParseTypeArgs(acceptIdentAfter: inDecl);
            if (args == null) break;                      // not a type-arg list (comparison)
            t.TypeArgs = args;
        }
        while (At(Tok.LBracket))
        {
            if (Peek().Is(Tok.RBracket)) { Next(); Next(); t.ArrayDepth++; }
            else break;   // not `[]`: leave for the caller (e.g. `new T[size]`)
        }
        return t;
    }

    // Speculative parse of `<T, U[]>` — returns null (and restores the stream)
    // if what follows the name is not a type-argument list.
    List<TypeRef> TryParseTypeArgs(bool acceptIdentAfter)
    {
        if (!At(Tok.Lt)) return null;
        int save = pos, d0 = diags.Count;
        Next();
        var list = new List<TypeRef>();
        if (!At(Tok.Gt) && !At(Tok.RShift))
        {
            do
            {
                bool startsType = At(Tok.Ident) || (Cur.Kind >= Tok.KwClass && PrimNames.Contains(Token.KwWord[Cur.Kind - Tok.KwClass]));
                if (!startsType) { pos = save; diags.RemoveRange(d0, diags.Count - d0); return null; }
                list.Add(ParseTypeRef(inDecl: true));
            } while (Eat(Tok.Comma));
        }
        // closing '>' — split '>>' / '>>>' if present
        if (At(Tok.RShift)) { SplitShift(2); }
        else if (At(Tok.URShift)) { SplitShift(3); }
        if (!At(Tok.Gt)) { pos = save; diags.RemoveRange(d0, diags.Count - d0); return null; }
        Next();
        Tok nx = Cur.Kind;
        bool identOk = acceptIdentAfter && (nx == Tok.Ident || nx >= Tok.KwClass);
        // '>' / '>>' / '>>>' right after the closer = this list closes an OUTER
        // generic list (Func<int, Func<int>>, Dict<K, List<V>>, ...)
        bool opOk = nx == Tok.Gt || nx == Tok.RShift || nx == Tok.URShift
                 || nx == Tok.LParen || nx == Tok.RParen || nx == Tok.LBracket || nx == Tok.RBracket || nx == Tok.LBrace || nx == Tok.RBrace
                 || nx == Tok.Comma || nx == Tok.Semi || nx == Tok.Dot || nx == Tok.Eq || nx == Tok.Eof
                 || nx == Tok.Lt || nx == Tok.LtEq || nx == Tok.GtEq || nx == Tok.EqEq || nx == Tok.BangEq
                 || nx == Tok.AmpAmp || nx == Tok.PipePipe || nx == Tok.Question || nx == Tok.QuestQuest || nx == Tok.Colon
                 || nx == Tok.Arrow || nx == Tok.PlusEq || nx == Tok.MinusEq || nx == Tok.StarEq || nx == Tok.SlashEq || nx == Tok.PercentEq;
        if (!identOk && !opOk) { pos = save; diags.RemoveRange(d0, diags.Count - d0); return null; }
        return list;
    }

    // Replace a '>>' (or '>>>') token with single '>' tokens so nested generic
    // closers parse naturally. The stream is mutable by design.
    void SplitShift(int n)
    {
        var t = Cur;
        var parts = new List<Token>();
        for (int k = 0; k < n; k++) parts.Add(new Token(Tok.Gt, ">", new Span(t.Span.File, t.Span.Line, t.Span.Col + k, 1)));
        parts.AddRange(toks.Skip(pos + 1));
        toks.RemoveRange(pos, toks.Count - pos);
        toks.AddRange(parts);
    }

    // ---------------- Statements ----------------
    Block ParseBlock()
    {
        var b = new Block { Span = CurSpan };
        Expect(Tok.LBrace, "'{'");
        while (!At(Tok.RBrace) && !At(Tok.Eof))
        {
            if (Eat(Tok.Semi)) continue;
            b.Stmts.Add(ParseStmt());
        }
        Expect(Tok.RBrace, "'}'");
        return b;
    }

    bool LooksLikeVarDecl()
    {
        // Type name (= | , | ; | in) — ident ident pattern, or primitive name ident
        if (AtKw("var")) return Cur.Kind != Tok.KwValue && Peek().Is(Tok.Ident) && (Peek(2).Is(Tok.Eq) || Peek(2).Is(Tok.Semi) || Peek(2).Is(Tok.Comma));
        int i = pos;
        if (toks[i].Kind != Tok.Ident && !(toks[i].Kind >= Tok.KwClass && PrimNames.Contains(Token.KwWord[toks[i].Kind - Tok.KwClass]))) return false;
        i++;
        if (i < toks.Count && toks[i].Is(Tok.Lt)) { i = SkipTypeArgs(i); if (i < 0) return false; }
        while (i + 1 < toks.Count && toks[i].Is(Tok.LBracket) && toks[i + 1].Is(Tok.RBracket)) i += 2;
        if (i >= toks.Count || toks[i].Kind != Tok.Ident) return false;
        i++;
        while (i + 1 < toks.Count && toks[i].Is(Tok.LBracket) && toks[i + 1].Is(Tok.RBracket)) i += 2;
        return i < toks.Count && (toks[i].Is(Tok.Eq) || toks[i].Is(Tok.Semi) || toks[i].Is(Tok.Comma) || toks[i].Is(Tok.KwIn));
    }

    // Balanced-skip a type-argument list starting at '<' from index i. Returns
    // the index after the closing '>', or -1 if unbalanced.
    int SkipTypeArgs(int i)
    {
        int depth = 0;
        while (i < toks.Count)
        {
            var k = toks[i].Kind;
            if (k == Tok.Lt) depth++;
            else if (k == Tok.Gt) { depth--; if (depth == 0) return i + 1; }
            else if (k == Tok.RShift) { depth -= 2; if (depth <= 0) return depth == 0 ? i + 1 : -1; }
            else if (k == Tok.URShift) { depth -= 3; if (depth <= 0) return depth == 0 ? i + 1 : -1; }
            else if (k == Tok.Eof || k == Tok.Semi) return -1;
            i++;
        }
        return -1;
    }

    Stmt ParseStmt()
    {
        Span s = CurSpan;
        switch (Cur.Kind)
        {
            case Tok.LBrace: return ParseBlock();
            case Tok.KwIf: return ParseIf();
            case Tok.KwWhile: return ParseWhile();
            case Tok.KwDo: return ParseDoWhile();
            case Tok.KwFor: return ParseFor();
            case Tok.KwForeach: return ParseForeach();
            case Tok.KwSwitch: return ParseSwitch();
            case Tok.KwReturn:
                Next();
                var rs = new ReturnStmt { Span = s };
                if (!At(Tok.Semi)) rs.Value = ParseExpr();
                Expect(Tok.Semi, "';' after return");
                return rs;
            case Tok.KwBreak: Next(); Expect(Tok.Semi, "';' after break"); return new BreakStmt { Span = s };
            case Tok.KwContinue: Next(); Expect(Tok.Semi, "';' after continue"); return new ContinueStmt { Span = s };
            case Tok.KwThrow:
                Next();
                var ts = new ThrowStmt { Span = s };
                if (At(Tok.Semi)) { ts.Rethrow = true; }
                else ts.Value = ParseExpr();
                Expect(Tok.Semi, "';' after throw");
                return ts;
            case Tok.KwTry: return ParseTry();
            default:
                if (LooksLikeVarDecl()) return ParseVarDecl();
                var e = ParseExpr();
                Expect(Tok.Semi, "';'");
                return new ExprStmt { Expr = e, Span = s };
        }
    }

    Stmt ParseVarDecl()
    {
        var st = new VarStmt { Span = CurSpan };
        TypeRef declared = null;
        bool isVar = AtKw("var") && Cur.Kind != Tok.KwValue;
        if (isVar) Next();
        else declared = ParseTypeRef();
        st.DeclType = declared;
        st.Vars = new List<(string, Span, Expr)>();
        while (true)
        {
            var span = CurSpan;
            string name = ExpectIdent("variable name");
            Expr init = null;
            if (Eat(Tok.Eq)) init = ParseExpr();
            st.Vars.Add((name, span, init));
            if (!Eat(Tok.Comma)) break;
        }
        Expect(Tok.Semi, "';' after variable declaration");
        return st;
    }

    Stmt ParseIf()
    {
        var s = new IfStmt { Span = CurSpan };
        Next();
        Expect(Tok.LParen, "'(' after 'if'");
        s.Cond = ParseExpr();
        Expect(Tok.RParen, "')' after if condition");
        s.Then = ParseStmt();
        if (EatKw("else")) s.Else = ParseStmt();
        return s;
    }

    Stmt ParseWhile()
    {
        var s = new WhileStmt { Span = CurSpan };
        Next();
        Expect(Tok.LParen, "'(' after 'while'");
        s.Cond = ParseExpr();
        Expect(Tok.RParen, "')' after while condition");
        s.Body = ParseStmt();
        return s;
    }

    Stmt ParseDoWhile()
    {
        var s = new DoWhileStmt { Span = CurSpan };
        Next();
        s.Body = ParseStmt();
        ExpectKw("while");
        Expect(Tok.LParen, "'(' after 'while'");
        s.Cond = ParseExpr();
        Expect(Tok.RParen, "')' after while condition");
        Expect(Tok.Semi, "';' after do-while");
        return s;
    }

    void ExpectKw(string w) { if (!EatKw(w)) ErrorAtCur($"expected '{w}'"); }

    Stmt ParseFor()
    {
        var s = new ForStmt { Span = CurSpan };
        Next();
        Expect(Tok.LParen, "'(' after 'for'");
        if (!At(Tok.Semi)) s.Init = LooksLikeVarDecl() ? ParseVarDecl() : (Stmt)new ExprStmt { Expr = ParseExpr(), Span = CurSpan };
        else { /* empty init */ }
        if (s.Init == null && At(Tok.Semi)) Next();
        s.Cond = At(Tok.Semi) ? null : ParseExpr();
        Expect(Tok.Semi, "';' after for condition");
        if (!At(Tok.RParen)) s.Step = ParseExpr();
        Expect(Tok.RParen, "')' after for header");
        s.Body = ParseStmt();
        return s;
    }

    Stmt ParseForeach()
    {
        var s = new ForeachStmt { Span = CurSpan };
        Next();
        Expect(Tok.LParen, "'(' after 'foreach'");
        if (AtKw("var") && Cur.Kind != Tok.KwValue) Next();
        else s.VarType = ParseTypeRef();
        s.VarName = ExpectIdent("loop variable");
        ExpectKw("in");
        s.Sequence = ParseExpr();
        Expect(Tok.RParen, "')' after foreach header");
        s.Body = ParseStmt();
        return s;
    }

    Stmt ParseSwitch()
    {
        var s = new SwitchStmt { Span = CurSpan };
        Next();
        Expect(Tok.LParen, "'(' after 'switch'");
        s.Subject = ParseExpr();
        Expect(Tok.RParen, "')' after switch expression");
        Expect(Tok.LBrace, "'{'");
        while (!At(Tok.RBrace) && !At(Tok.Eof))
        {
            var cases = new List<Expr>();
            bool sawDefault = false;
            while (AtKw("case") || AtKw("default"))
            {
                if (EatKw("case"))
                {
                    cases.Add(ParseExpr());
                    Expect(Tok.Colon, "':' after case label");
                }
                else { Next(); Expect(Tok.Colon, "':' after 'default'"); sawDefault = true; }
            }
            if (cases.Count == 0 && !sawDefault) { ErrorAtCur("expected 'case' or 'default'"); break; }
            var body = new Block { Span = CurSpan };
            while (!At(Tok.RBrace) && !AtKw("case") && !AtKw("default") && !At(Tok.Eof))
            {
                if (Eat(Tok.Semi)) continue;
                body.Stmts.Add(ParseStmt());
            }
            s.Sections.Add((cases, body));
            if (sawDefault) s.HasDefault = true;
        }
        Expect(Tok.RBrace, "'}' after switch body");
        return s;
    }

    Stmt ParseTry()
    {
        var s = new TryStmt { Span = CurSpan };
        Next();
        s.Body = ParseBlock();
        while (AtKw("catch"))
        {
            Next();
            var cc = new CatchClause();
            if (Eat(Tok.LParen))
            {
                cc.Type = ParseTypeRef();
                if (At(Tok.Ident)) cc.VarName = Next().Text;
                Expect(Tok.RParen, "')' after catch clause");
            }
            else cc.Type = new TypeRef { Name = "object", Span = CurSpan };
            cc.Body = ParseBlock();
            s.Catches.Add(cc);
        }
        if (EatKw("finally")) s.Finally = ParseBlock();
        if (s.Catches.Count == 0 && s.Finally == null) Error("try needs at least one 'catch' or a 'finally'", s.Span);
        return s;
    }

    // ---------------- Expressions ----------------
    static readonly (Tok op, string name)[] AssignOps = {
        (Tok.Eq, "="), (Tok.PlusEq, "+="), (Tok.MinusEq, "-="), (Tok.StarEq, "*="), (Tok.SlashEq, "/="),
        (Tok.PercentEq, "%="), (Tok.AmpEq, "&="), (Tok.PipeEq, "|="), (Tok.CaretEq, "^="),
        (Tok.LShiftEq, "<<="), (Tok.RShiftEq, ">>=")
    };

    public Expr ParseExpr() => ParseAssign();

    Expr ParseAssign()
    {
        var left = ParseTernary();
        foreach (var (op, name) in AssignOps)
        {
            if (At(op))
            {
                Next();
                if (op != Tok.Eq && left is not (NameExpr or MemberExpr or IndexExpr))
                    Error("invalid assignment target", left.Span);
                var right = ParseAssign();
                return new AssignExpr { Target = left, Value = right, CompoundOp = name == "=" ? null : name[0..^1], Span = left.Span };
            }
        }
        return left;
    }

    Expr ParseTernary()
    {
        var cond = ParseNullCoalesce();
        if (At(Tok.Question))
        {
            Next();
            var then = ParseAssign();
            Expect(Tok.Colon, "':' in ternary expression");
            var els = ParseAssign();
            return new TernaryExpr { Cond = cond, Then = then, Else = els, Span = cond.Span };
        }
        return cond;
    }

    Expr ParseNullCoalesce()
    {
        var left = ParseOrOr();
        while (At(Tok.QuestQuest))
        {
            Next();
            var right = ParseOrOr();
            var n = new BinaryExpr { Op = "??", Left = left, Right = right, Span = left.Span };
            left = n;
        }
        return left;
    }

    Expr ParseOrOr()
    {
        var left = ParseAndAnd();
        while (At(Tok.PipePipe)) { Next(); left = new LogicalExpr { IsAnd = false, Left = left, Right = ParseAndAnd(), Span = left.Span }; }
        return left;
    }

    Expr ParseAndAnd()
    {
        var left = ParseBitOr();
        while (At(Tok.AmpAmp)) { Next(); left = new LogicalExpr { IsAnd = true, Left = left, Right = ParseBitOr(), Span = left.Span }; }
        return left;
    }

    Expr ParseBitOr()
    {
        var left = ParseBitXor();
        while (At(Tok.Pipe)) { Next(); left = new BinaryExpr { Op = "|", Left = left, Right = ParseBitXor(), Span = left.Span }; }
        return left;
    }

    Expr ParseBitXor()
    {
        var left = ParseBitAnd();
        while (At(Tok.Caret)) { Next(); left = new BinaryExpr { Op = "^", Left = left, Right = ParseBitAnd(), Span = left.Span }; }
        return left;
    }

    Expr ParseBitAnd()
    {
        var left = ParseEquality();
        while (At(Tok.Amp)) { Next(); left = new BinaryExpr { Op = "&", Left = left, Right = ParseEquality(), Span = left.Span }; }
        return left;
    }

    Expr ParseEquality()
    {
        var left = ParseRelational();
        while (At(Tok.EqEq) || At(Tok.BangEq))
        {
            string op = Next().Text;
            left = new BinaryExpr { Op = op, Left = left, Right = ParseRelational(), Span = left.Span };
        }
        return left;
    }

    Expr ParseRelational()
    {
        var left = ParseShift();
        while (true)
        {
            if (At(Tok.Lt) || At(Tok.Gt) || At(Tok.LtEq) || At(Tok.GtEq))
            {
                string op = Next().Text;
                left = new BinaryExpr { Op = op, Left = left, Right = ParseShift(), Span = left.Span };
            }
            else if (AtKw("is") || AtKw("as"))
            {
                bool isAs = Next().Text == "as";
                if (isAs)
                {
                    var t = ParseTypeRef();
                    left = new AsExpr { Inner = left, Span = left.Span, AsType = new ClassType(null) };
                    ((AsExpr)left).AsTypeName = t.Name;
                }
                else
                {
                    if (AtKw("null")) { Next(); left = new IsExpr { Inner = left, IsNullTest = true, Span = left.Span }; }
                    else
                    {
                        var t = ParseTypeRef();
                        left = new IsExpr { Inner = left, Span = left.Span, TestType = new ClassType(null) };
                        ((IsExpr)left).TestTypeName = t.Name;
                    }
                }
            }
            else break;
        }
        return left;
    }

    Expr ParseShift()
    {
        var left = ParseAdditive();
        while (At(Tok.LShift) || At(Tok.RShift) || At(Tok.URShift))
        {
            string op = Next().Text;
            left = new BinaryExpr { Op = op, Left = left, Right = ParseAdditive(), Span = left.Span };
        }
        return left;
    }

    Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (At(Tok.Plus) || At(Tok.Minus))
        {
            string op = Next().Text;
            left = new BinaryExpr { Op = op, Left = left, Right = ParseMultiplicative(), Span = left.Span };
        }
        return left;
    }

    Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (At(Tok.Star) || At(Tok.Slash) || At(Tok.Percent))
        {
            string op = Next().Text;
            left = new BinaryExpr { Op = op, Left = left, Right = ParseUnary(), Span = left.Span };
        }
        return left;
    }

    bool TypeStartsHere()
    {
        if (At(Tok.Ident)) return true;
        if (Cur.Kind >= Tok.KwClass && PrimNames.Contains(Token.KwWord[Cur.Kind - Tok.KwClass]) && Token.KwWord[Cur.Kind - Tok.KwClass] != "void") return true;
        return false;
    }

    Expr ParseUnary()
    {
        Span s = CurSpan;
        if (At(Tok.Minus) || At(Tok.Plus) || At(Tok.Bang) || At(Tok.Tilde))
        {
            string op = Next().Text;
            // negative literals keep full precision
            if (op == "-" && (At(Tok.IntLit) || At(Tok.LongLit)))
            {
                var t = Next();
                var lit = new LitExpr { LitKind = t.Kind == Tok.IntLit ? 0 : 1, IntVal = -t.IntVal, Span = s };
                lit.Type = t.Kind == Tok.IntLit ? Analyzer.TInt : Analyzer.TLong;
                return lit;
            }
            return new UnaryExpr { Op = op, Operand = ParseUnary(), Span = s };
        }
        if (At(Tok.PlusPlus) || At(Tok.MinusMinus))
        {
            string op = Next().Text;
            return new IncDecExpr { Op = op, Operand = ParseUnary(), Prefix = true, Span = s };
        }
        // lambda with parenthesized parameter list: (x, y) => ... / (int x) => { ... }
        if (At(Tok.LParen) && LooksLikeLambda()) return ParseLambda();
        // cast attempt: '(' TypeName ')' followed by an expression start
        if (At(Tok.LParen))
        {
            int save = pos;
            Next();
            if (TypeStartsHere())
            {
                var t = ParseTypeRef(inDecl: false);
                if (At(Tok.RParen))
                {
                    Next();
                    if (ExprStartsAfterCast())
                    {
                        var inner = ParseUnary();
                        var ce = new CastExpr { Inner = inner, Span = s, IsCast = true };
                        ce.CastTypeName = t.Name; ce.CastArrayDepth = t.ArrayDepth;
                        ce.CastTypeArgs = t.TypeArgs;
                        return ce;
                    }
                }
            }
            pos = save; // not a cast: re-parse as parenthesized
            Next();
            var e = ParseExpr();
            Expect(Tok.RParen, "')'");
            return new ParenExpr { Inner = e, Span = s };
        }
        return ParsePostfix();
    }

    // At '(' — is this a lambda parameter list? Scan to the matching ')' and
    // check that '=>' follows.
    bool LooksLikeLambda()
    {
        int i = pos + 1, depth = 1;
        while (i < toks.Count && depth > 0)
        {
            var k = toks[i].Kind;
            if (k == Tok.LParen || k == Tok.LBracket) depth++;
            else if (k == Tok.RParen) { depth--; if (depth == 0) break; }
            else if (k == Tok.Eof) return false;
            i++;
        }
        if (i >= toks.Count || depth != 0) return false;
        return i + 1 < toks.Count && toks[i + 1].Kind == Tok.Arrow;
    }

    Expr ParseLambda()
    {
        var s = CurSpan;
        Next(); // '('
        var lam = new LambdaExpr { Span = s };
        if (!At(Tok.RParen))
        {
            do
            {
                var p = new Param { Span = CurSpan };
                ParseModifiers(out _);
                bool typed = At(Tok.Ident) && (Peek().Is(Tok.Ident) || Peek().Is(Tok.Lt) || (Peek().Is(Tok.LBracket) && Peek(2).Is(Tok.RBracket)));
                if (typed)
                {
                    p.Type = ParseTypeRef();
                    p.Name = ExpectIdent("lambda parameter name");
                }
                else p.Name = ExpectIdent("lambda parameter name");
                lam.Params.Add(p);
            } while (Eat(Tok.Comma));
        }
        Expect(Tok.RParen, "')' after lambda parameters");
        Expect(Tok.Arrow, "'=>' after lambda parameters");
        FinishLambda(lam);
        return lam;
    }

    void FinishLambda(LambdaExpr lam)
    {
        if (At(Tok.LBrace)) lam.Body = ParseBlock();
        else lam.ExprBody = ParseExpr();
    }

    bool ExprStartsAfterCast()
    {
        return At(Tok.Ident) || At(Tok.IntLit) || At(Tok.LongLit) || At(Tok.DoubleLit) || At(Tok.StringLit)
            || At(Tok.CharLit) || At(Tok.InterpStart) || At(Tok.LParen) || At(Tok.Minus) || At(Tok.Bang)
            || At(Tok.Tilde) || At(Tok.Plus) || At(Tok.PlusPlus) || At(Tok.MinusMinus) || AtKw("new")
            || AtKw("this") || AtKw("base") || AtKw("null") || AtKw("true") || AtKw("false") || AtKw("value");
    }

    Expr ParsePostfix()
    {
        var e = ParsePrimary();
        while (true)
        {
            if (At(Tok.Dot))
            {
                Next();
                string name;
                if (At(Tok.Ident) || (Cur.Kind >= Tok.KwClass && Token.KwWord[Cur.Kind - Tok.KwClass] is "int" or "long" or "bool" or "double" or "char" or "string" or "object")) name = Next().Text;
                else { ErrorAtCur("expected member name after '.'"); name = "<error>"; Next(); }
                if (At(Tok.LParen))
                {
                    var args = ParseArgs();
                    e = new MemberExpr { Target = e, Name = name, Call = true, CallArgs = args, Span = e.Span };
                }
                else e = new MemberExpr { Target = e, Name = name, Span = e.Span };
            }
            else if (At(Tok.LBracket))
            {
                Next();
                var idx = ParseExpr();
                Expect(Tok.RBracket, "']' after index");
                e = new IndexExpr { Target = e, Index = idx, Span = e.Span };
            }
            else if (At(Tok.PlusPlus) || At(Tok.MinusMinus))
            {
                string op = Next().Text;
                if (e is not (NameExpr or MemberExpr or IndexExpr)) Error("invalid operand for ++/--", e.Span);
                e = new IncDecExpr { Op = op, Operand = e, Prefix = false, Span = e.Span };
            }
            else break;
        }
        return e;
    }

    List<Expr> ParseArgs()
    {
        Expect(Tok.LParen, "'('");
        var args = new List<Expr>();
        if (!At(Tok.RParen))
        {
            do
            {
                if (At(Tok.KwRef) || At(Tok.KwOut))
                {
                    var s = CurSpan;
                    int kind = Cur.Kind == Tok.KwRef ? 1 : 2;
                    Next();
                    args.Add(new RefArgExpr { Inner = ParseExpr(), Kind = kind, Span = s });
                }
                else args.Add(ParseExpr());
            } while (Eat(Tok.Comma));
        }
        Expect(Tok.RParen, "')' after arguments");
        return args;
    }

    Expr ParsePrimary()
    {
        Span s = CurSpan;
        switch (Cur.Kind)
        {
            case Tok.IntLit: { var t = Next(); return new LitExpr { LitKind = 0, IntVal = t.IntVal, Span = s, Type = Analyzer.TInt }; }
            case Tok.LongLit: { var t = Next(); return new LitExpr { LitKind = 1, IntVal = t.IntVal, Span = s, Type = Analyzer.TLong }; }
            case Tok.DoubleLit: { var t = Next(); return new LitExpr { LitKind = 2, DblVal = t.DblVal, Span = s, Type = Analyzer.TDouble }; }
            case Tok.StringLit: { var t = Next(); return new LitExpr { LitKind = 5, StrVal = t.Text, Span = s, Type = Analyzer.TString }; }
            case Tok.CharLit: { var t = Next(); return new LitExpr { LitKind = 4, CharVal = t.CharVal, Span = s, Type = Analyzer.TChar }; }
            case Tok.InterpStart: return ParseInterp();
            case Tok.LParen: { Next(); var e = ParseExpr(); Expect(Tok.RParen, "')'"); return new ParenExpr { Inner = e, Span = s }; }
            case Tok.Ident:
                {
                    string name = Next().Text;
                    if (At(Tok.LParen))  // bare call
                    {
                        var args = ParseArgs();
                        return new NameExpr { Name = name, Call = true, CallArgs = args, Span = s };
                    }
                    if (At(Tok.Arrow))   // single-parameter lambda: x => expr
                    {
                        var lam = new LambdaExpr { Span = s };
                        lam.Params.Add(new Param { Name = name, Span = s });
                        Next(); // '=>'
                        FinishLambda(lam);
                        return lam;
                    }
                    return new NameExpr { Name = name, Span = s };
                }
            case Tok.KwValue: { Next(); return new NameExpr { Name = "value", Span = s }; }
            case Tok.KwAwait: { Next(); return new AwaitExpr { Inner = ParseUnary(), Span = s }; }
            case Tok.KwNull: { Next(); return new LitExpr { LitKind = 6, Span = s, Type = Analyzer.TObject }; }
            case Tok.KwTrue: case Tok.KwFalse: { bool b = Next().Text == "true"; return new LitExpr { LitKind = 3, BoolVal = b, Span = s, Type = Analyzer.TBool }; }
            case Tok.KwThis: { Next(); return new ThisExpr { Span = s }; }
            case Tok.KwBase: { Next(); return new NameExpr { Name = "base", IsBaseRef = true, Span = s }; }
            case Tok.KwNew: return ParseNew();
        }
        ErrorAtCur($"unexpected '{Show(Cur)}' in expression");
        Next();
        return new LitExpr { LitKind = 6, Span = s, Type = ErrorType.Inst };
    }

    Expr ParseInterp()
    {
        var tok = Next();  // InterpStart
        var ie = new InterpExpr { Span = tok.Span, Parts = new List<(string, Expr)>() };
        bool singleHole = true;
        foreach (var (text, holeToks, hl, hc) in tok.InterpParts)
        {
            if (text.Length > 0 || holeToks == null) { ie.Parts.Add((text, null)); if (text.Length > 0) singleHole = false; }
            else
            {
                var sub = new Parser(holeToks, file, diags);
                var e = sub.ParseExpr();
                if (!sub.At(Tok.Eof)) Error($"unexpected '{Show(sub.Cur)}' in interpolation hole", new Span(file, hl, hc));
                ie.Parts.Add(("", e));
            }
        }
        ie.WasSingleHole = singleHole;
        ie.Type = new PrimType(Prim.String);
        return ie;
    }

    Expr ParseNew()
    {
        Span s = CurSpan;
        Next(); // 'new'
        var t = ParseTypeRef();
        if (At(Tok.LParen))
        {
            var args = ParseArgs();
            return new NewExpr { TypeName = t.Name, ArrayDepth = 0, Args = args, Span = s, ResolvedRef = t };
        }
        if (At(Tok.LBracket))
        {
            // new T[size]  or  new T[size] { ... }
            if (t.ArrayDepth != 0) Error("only one-dimensional arrays are supported", t.Span);
            Next();
            Expr size = null; List<Expr> init = null;
            if (!At(Tok.RBracket)) size = ParseExpr();
            Expect(Tok.RBracket, "']' after array size");
            if (Eat(Tok.LBrace))
            {
                init = new List<Expr>();
                if (!At(Tok.RBrace)) { do { init.Add(ParseExpr()); } while (Eat(Tok.Comma)); }
                Expect(Tok.RBrace, "'}' after array initializer");
                if (size != null) Error("cannot specify both an array size and an initializer", t.Span);
            }
            return new NewExpr { TypeName = t.Name, ArrayDepth = 1, ArraySize = size, ArrayInit = init, Span = s, ResolvedRef = t };
        }
        if (At(Tok.LBrace) && t.ArrayDepth == 1)
        {
            // new T[] { ... }
            Next();
            var init = new List<Expr>();
            if (!At(Tok.RBrace)) { do { init.Add(ParseExpr()); } while (Eat(Tok.Comma)); }
            Expect(Tok.RBrace, "'}' after array initializer");
            return new NewExpr { TypeName = t.Name, ArrayDepth = 1, ArraySize = null, ArrayInit = init, Span = s, ResolvedRef = t };
        }
        ErrorAtCur($"expected '(' or '[' after 'new {t.Name}'");
        return new NewExpr { TypeName = t.Name, Args = new List<Expr>(), Span = s };
    }
}

// Parser-side extension fields (partial declarations of the AST classes).
public partial class AsExpr { public string AsTypeName; }
public partial class IsExpr { public string TestTypeName; }
public partial class NameExpr { public bool Call; public List<Expr> CallArgs; public bool IsBaseRef; }
public partial class CastExpr { public string CastTypeName; public int CastArrayDepth; public List<TypeRef> CastTypeArgs; }
