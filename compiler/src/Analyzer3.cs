namespace Sablec;

// ---------------------------------------------------------------------------
// Analyzer part 3: method-body type checking, definite assignment, name
// resolution, overload selection, and lowering annotations (boxing nodes,
// concat flags, foreach kinds) for the code generator.
// ---------------------------------------------------------------------------

public partial class MemberExpr { public bool IsBaseCall; public bool IsBareStatic; public int PrimConstKind; public object PrimConst; }
public partial class ClassSymbol { public FieldSymbol EnumOrdinalField, EnumNameField, EnumValuesField; }
public partial class PropSym { public bool IsStatic; }

public partial class Analyzer
{
    MethodSymbol curMethod;
    ClassSymbol curClass;
    readonly List<LocalSymbol> locals = new();
    readonly Dictionary<LocalSymbol, int> assigned = new();     // 0 unassigned, 1 maybe, 2 assigned
    int loopDepth, switchDepth;
    bool inStaticCtx, inCtorInit, inFieldInit;

    // =====================================================================
    // Class-level checking: field inits, enum constant args, then methods
    // =====================================================================
    void TypeCheckClass(ClassDecl cd)
    {
        curClass = cd.Sym;
        var sym = cd.Sym;

        // property static flags
        foreach (var pd in cd.Properties) pd.Sym.IsStatic = pd.Has(Mods.Static);

        // field initializers
        foreach (var fd in cd.Fields)
        {
            if (fd.Init == null) continue;
            inFieldInit = fd.Has(Mods.Static) || fd.Has(Mods.Const);
            inStaticCtx = inFieldInit;
            fd.Init = Bind(fd.Init);
            inStaticCtx = false; inFieldInit = false;
            if (fd.Init.Type == null || fd.Init.Type == TVoid) { Error($"initializer for '{fd.Name}' has no value", fd.Span); continue; }
            var ft = fd.Sym.Type;
            if (!AssignableExpr(fd.Init, ft))
            { Error($"cannot assign '{fd.Init.Type.Name}' to field '{fd.Name}' of type '{ft.Name}'", fd.Span); continue; }
            fd.Init = Coerce(fd.Init, ft);
            if (fd.Has(Mods.Const))
            {
                fd.Sym.ConstValue = ConstEval(fd.Init);
                if (fd.Sym.ConstValue == null)
                    Error($"const field '{fd.Name}' needs a constant initializer (literals, const fields or enum constants)", fd.Span);
            }
        }
        // auto-property initializers
        foreach (var pd in cd.Properties)
        {
            if (pd.AutoInit == null) continue;
            inStaticCtx = pd.Has(Mods.Static); inFieldInit = inStaticCtx;
            pd.AutoInit = Bind(pd.AutoInit);
            inStaticCtx = false; inFieldInit = false;
            if (!AssignableExpr(pd.AutoInit, pd.Sym.Type))
                Error($"cannot assign '{pd.AutoInit.Type?.Name}' to property '{pd.Name}' of type '{pd.Sym.Type.Name}'", pd.Span);
            pd.AutoInit = Coerce(pd.AutoInit, pd.Sym.Type);
            pd.Sym.Backing.AutoInitExpr = pd.AutoInit;
        }
        // enum constant ctor args
        if (sym.IsEnum)
        {
            inStaticCtx = true;
            foreach (var ec in cd.EnumConsts)
            {
                var typed = new List<Expr>();
                foreach (var a in ec.Args) typed.Add(Bind(a));
                ec.Args = typed;
                var ctor = ResolveOverload(sym.Methods.Where(m => m.IsCtor && !m.IsStatic), typed, ec.Span, $"enum '{sym.Name}' constant '{ec.Name}'");
                ec.Ctor = ctor;
            }
            inStaticCtx = false;
        }

        foreach (var m in sym.Methods) TypeCheckMethod(m);
        foreach (var p in sym.Props)
        {
            // accessors have synthesized Decl == null; shim a decl so bodies get checked
            if (p.Getter != null && p.Getter.EnumBuiltin == 0 && p.Decl?.GetBody != null)
            {
                p.Getter.Decl = new MethodDecl
                {
                    Name = p.Getter.Name, Body = p.Decl.GetBody,
                    Modifiers = p.Decl.Modifiers, Mods = p.Decl.Mods,
                    RetType = new TypeRef { Name = p.Type.Name, Resolved = p.Type, Span = p.Decl.Type.Span },
                };
                TypeCheckMethod(p.Getter);
            }
            if (p.Setter != null && p.Setter.EnumBuiltin == 0 && p.Decl?.SetBody != null)
            {
                p.Setter.Decl = new MethodDecl { Name = p.Setter.Name, RetType = new TypeRef { Name = "void", Resolved = TVoid }, Body = p.Decl.SetBody, Modifiers = p.Decl.Modifiers, Mods = p.Decl.Mods };
                TypeCheckMethod(p.Setter);
            }
        }
    }

    // =====================================================================
    // Method-level
    // =====================================================================
    void TypeCheckMethod(MethodSymbol m)
    {
        if (m.IsGeneric) return;                          // templates bind at instantiation
        curMethod = m;
        locals.Clear(); assigned.Clear();
        loopDepth = 0; switchDepth = 0;
        bool isPropAccessor = m.IsSynthesized && (m.Name.StartsWith("get_") || m.Name.StartsWith("set_") || m.Name == "get_Item" || m.Name == "set_Item");
        inStaticCtx = m.IsStatic || (m.IsCtor && m.Owner.IsStaticClass) || m.EnumBuiltin != 0;

        foreach (var p in m.Params)
        {
            if (p.Sym == null) p.Sym = new LocalSymbol { Name = p.Name, Type = ResolveTypeRef(p.Type), Span = p.Span, IsParam = true };
            if (p.Sym.Type == null) p.Sym.Type = ResolveTypeRef(p.Type);
            if (locals.Any(l => l.Name == p.Name)) Error($"duplicate parameter '{p.Name}'", p.Span);
            locals.Add(p.Sym);
            assigned[p.Sym] = 2;
        }

        MethodDecl md = m.Decl;
        if (m.IsCtor && !m.IsStatic && md != null && md.BaseCall != null)
        {
            inCtorInit = true;
            if (md.BaseCall.Name == "base")
            {
                if (m.Owner.Base == null) Error("'base(...)' call with no base class", md.Span);
                else
                {
                    var bc = ResolveOverload(m.Owner.Base.Methods.Where(x => x.IsCtor && !x.IsStatic), md.BaseArgs, md.Span, $"base constructor of '{m.Owner.Base.Name}'");
                    if (bc != null)
                    {
                        for (int i = 0; i < md.BaseArgs.Count; i++)
                        {
                            md.BaseArgs[i] = Bind(md.BaseArgs[i]);
                            if (!AssignableExpr(md.BaseArgs[i], bc.Params[i].Sym.Type))
                                Error($"cannot pass '{md.BaseArgs[i].Type?.Name}' to base constructor parameter '{bc.Params[i].Name}'", md.BaseArgs[i].Span);
                            else md.BaseArgs[i] = Coerce(md.BaseArgs[i], bc.Params[i].Sym.Type);
                        }
                        m.BaseCtor = bc;
                    }
                }
            }
            else // : this(...)
            {
                var tc = ResolveOverload(m.Owner.Methods.Where(x => x.IsCtor && !x.IsStatic && x != m), md.BaseArgs, md.Span, "constructor 'this(...)'");
                if (tc != null)
                {
                    for (int i = 0; i < md.BaseArgs.Count; i++)
                    {
                        md.BaseArgs[i] = Bind(md.BaseArgs[i]);
                        if (!AssignableExpr(md.BaseArgs[i], tc.Params[i].Sym.Type))
                            Error($"cannot pass '{md.BaseArgs[i].Type?.Name}' to constructor parameter '{tc.Params[i].Name}'", md.BaseArgs[i].Span);
                        else md.BaseArgs[i] = Coerce(md.BaseArgs[i], tc.Params[i].Sym.Type);
                    }
                    m.ThisCtor = tc;
                }
            }
            inCtorInit = false;
        }

        if (m.EnumBuiltin != 0) { curMethod = null; return; }
        if (md == null) { curMethod = null; return; }   // synthesized accessors handled below via bodies attached by caller

        // implicit base ctor check for ctors without explicit chain
        if (m.IsCtor && !m.IsStatic && md.BaseCall == null && m.Owner.Base != null && m.ThisCtor == null)
        {
            var bc = m.Owner.Base.Methods.FirstOrDefault(x => x.IsCtor && !x.IsStatic && x.Params.Count == 0);
            if (bc == null && m.Owner.Base.Methods.Any(x => x.IsCtor && !x.IsStatic))
                Error($"'{m.Owner.Base.Name}' has no parameterless constructor; add ': base(...)'", md.Span);
            m.BaseCtor = bc;
        }

        Block body = md.Body;
        // accessors: bodies stored on the property, not on the decl (Decl==null)
        if (body == null && md.ExprBody == null && isPropAccessor) { curMethod = null; return; }
        if (body == null && md.ExprBody == null)
        {
            if (!m.IsAbstract && !m.Owner.IsInterface && !m.IsExtern && !m.IsCtor)
                Error($"method '{m.SigWithTypes()}' has no body", default);
            curMethod = null;
            return;
        }

        // return-type checks
        if (md.ExprBody != null)
        {
            if (m.IsCtor) { curMethod = null; return; }
            var e = Bind(md.ExprBody);
            if (!AssignableExpr(e, m.RetType)) Error($"cannot return '{e.Type?.Name}' from method returning '{m.RetType.Name}'", e.Span);
            else md.ExprBody = Coerce(e, m.RetType);
            curMethod = null; return;
        }

        if (m.IsCtor && !m.IsStatic)
        {
            // ctor returns void; check readonly assignments allowed here
        }
        TypeCheckBlock(body, m.IsCtor ? TVoid : m.RetType, requireReturn: m.RetType != TVoid && !m.IsCtor);
        if (Environment.GetEnvironmentVariable("SABLE_DEBUG_AST") != null)
        {
            int CountStmts(Stmt s) => s switch
            {
                Block b => b.Stmts.Sum(CountStmts) + 1,
                IfStmt i => 1 + CountStmts(i.Then) + (i.Else != null ? CountStmts(i.Else) : 0),
                TryStmt t => 1 + CountStmts(t.Body) + t.Catches.Sum(c => CountStmts(c.Body)) + (t.Finally != null ? CountStmts(t.Finally) : 0),
                ForStmt f => 1 + (f.Body is Block fb ? fb.Stmts.Sum(CountStmts) : 1),
                WhileStmt w => 1 + (w.Body is Block wb ? wb.Stmts.Sum(CountStmts) : 1),
                _ => 1,
            };
            Console.Error.WriteLine($"AST {m.Owner?.Name}.{m.Name} stmts={body.Stmts.Count} total={CountStmts(body)}");
        }

        // readonly fields: only this ctor may assign them (checked via curMethod at assignment site)
        curMethod = null;
    }

    // =====================================================================
    // Blocks and statements
    // =====================================================================
    void TypeCheckBlock(Block b, SType retType, bool requireReturn)
    {
        var saved = new Dictionary<LocalSymbol, int>(assigned);
        var savedLocals = locals.Count;
        bool anyExit = false;
        foreach (var s in b.Stmts)
        {
            TypeCheckStmt(s, retType);
            anyExit |= StmtAlwaysExits(s);
        }
        if (requireReturn && !anyExit)
            Error($"not all code paths return a value (method returns '{retType.Name}')", b.Span);
        // locals declared in the block go out of scope
        while (locals.Count > savedLocals) { var l = locals[^1]; locals.RemoveAt(locals.Count - 1); assigned.Remove(l); }
        foreach (var kv in saved) if (assigned.ContainsKey(kv.Key)) assigned[kv.Key] = kv.Value;
    }

    bool StmtAlwaysExits(Stmt s) => s switch
    {
        ReturnStmt => true,
        ThrowStmt => true,
        BreakStmt or ContinueStmt => false,
        IfStmt i => i.Else != null && StmtAlwaysExits(i.Then) && StmtAlwaysExits(i.Else),
        Block b => b.Stmts.Count > 0 && b.Stmts.Any(StmtAlwaysExits),
        TryStmt t => t.Finally != null
            ? StmtAlwaysExits(t.Finally)
            : t.Catches.Count > 0 && StmtAlwaysExits(t.Body) && t.Catches.All(c => StmtAlwaysExits(c.Body)),
        SwitchStmt sw => sw.HasDefault && sw.Sections.All(sec => sec.Body.Stmts.Any(StmtAlwaysExits)),
        WhileStmt w => IsTrueLiteral(w.Cond) && w.Body is Block wb && wb.Stmts.Any(StmtAlwaysExits) || IsTrueLiteral(w.Cond) && !HasBreak(w.Body),
        _ => false,
    };

    static bool IsTrueLiteral(Expr e) => e is LitExpr l && l.LitKind == 3 && l.BoolVal;
    static bool HasBreak(Stmt s)
    {
        switch (s)
        {
            case Block b: return b.Stmts.Any(HasBreak);
            case BreakStmt: return true;
            case IfStmt i: return HasBreak(i.Then) || i.Else != null && HasBreak(i.Else);
            case TryStmt t: return t.Catches.Any(c => HasBreak(c.Body)) || t.Finally != null && HasBreak(t.Finally);
            default: return false;
        }
    }

    void TypeCheckStmt(Stmt s, SType retType)
    {
        switch (s)
        {
            case Block b: TypeCheckBlock(b, retType, false); break;
            case VarStmt vs: TypeCheckVarStmt(vs); break;
            case ExprStmt es:
                var e = Bind(es.Expr);
                if (e.Type == TVoid && e is not (MemberExpr or NameExpr)) Error("expression has no value", es.Span);
                break;
            case IfStmt i:
                i.Cond = RequireBool(i.Cond, "if condition");
                Merge2(i.Then, i.Else);
                TypeCheckStmt(i.Then, retType);
                if (i.Else != null) TypeCheckStmt(i.Else, retType);
                break;
            case WhileStmt w:
                {
                    PushScope();
                    w.Cond = RequireBool(w.Cond, "while condition");
                    loopDepth++;
                    TypeCheckStmt(w.Body, retType);
                    loopDepth--;
                    DemoteMaybe(w.Body);
                    PopScope();
                    break;
                }
            case DoWhileStmt d:
                {
                    PushScope();
                    d.Cond = RequireBool(d.Cond, "do-while condition");
                    loopDepth++;
                    TypeCheckStmt(d.Body, retType);
                    loopDepth--;
                    DemoteMaybe(d.Body);
                    PopScope();
                    break;
                }
            case ForStmt f:
                {
                    PushScope();                   // for-init variables live in their own scope
                    if (f.Init != null) TypeCheckStmt(f.Init, retType);
                    if (f.Cond != null) f.Cond = RequireBool(f.Cond, "for condition");
                    if (f.Step != null) Bind(f.Step);
                    loopDepth++;
                    TypeCheckStmt(f.Body, retType);
                    loopDepth--;
                    DemoteMaybe(f.Body);
                    PopScope();
                    break;
                }
            case ForeachStmt fe: TypeCheckForeach(fe, retType); break;
            case ReturnStmt r:
                if (curMethod == null) { Error("return outside method", r.Span); break; }
                bool isVoid = curMethod.RetType == TVoid || curMethod.IsCtor;
                // async Task<R>: the body returns R values; auto-wrap each
                // return in `new Task<R>(value)` so the method really hands
                // back a (completed) task object.
                if (!isVoid && curMethod.IsAsync && curMethod.RetType is ClassType taskRet
                    && taskRet.Sym != null && IsTaskOfR(taskRet.Sym))
                {
                    var rField = taskRet.Sym.Fields.FirstOrDefault(f => f.Name == "Result");
                    var innerR = rField?.Type ?? TObject;
                    if (r.Value == null)
                        Error($"async method '{curMethod.Name}' must return a value of type '{innerR.Name}'", r.Span);
                    else
                    {
                        r.Value = Bind(r.Value, innerR);
                        if (!AssignableExpr(r.Value, innerR))
                            Error($"cannot return '{r.Value.Type?.Name}' from async method returning 'Task<{innerR.Name}>'", r.Span);
                        else
                        {
                            r.Value = Coerce(r.Value, innerR);
                            var nw = new NewExpr { Span = r.Span, TypeName = taskRet.Sym.QualifiedName, ResolvedRef = new TypeRef { Name = taskRet.Sym.QualifiedName, Resolved = taskRet, Span = r.Span }, Args = new List<Expr> { r.Value } };
                            r.Value = Bind(nw, taskRet);
                        }
                    }
                    break;
                }
                if (r.Value == null)
                {
                    if (!isVoid) Error($"method '{curMethod.Name}' must return a value of type '{curMethod.RetType.Name}'", r.Span);
                }
                else
                {
                    if (isVoid) Error("cannot return a value from a void method or constructor", r.Span);
                    r.Value = Bind(r.Value, curMethod.RetType);
                    if (!AssignableExpr(r.Value, curMethod.RetType))
                        Error($"cannot return '{r.Value.Type?.Name}' from method returning '{curMethod.RetType.Name}'", r.Span);
                    else r.Value = Coerce(r.Value, curMethod.RetType);
                }
                break;
            case BreakStmt b:
                if (loopDepth == 0 && switchDepth == 0) Error("'break' outside of a loop or switch", b.Span);
                break;
            case ContinueStmt c:
                if (loopDepth == 0) Error("'continue' outside of a loop", c.Span);
                break;
            case ThrowStmt t:
                if (t.Rethrow) { if (curTryDepth == 0) Error("'throw;' outside of a catch block", t.Span); break; }
                t.Value = Bind(t.Value);
                if (t.Value.Type is ClassType ct && ExceptionClass != null && ct.Sym.DerivesFrom(ExceptionClass)) { /* ok */ }
                else Error($"can only throw values of a type derived from Exception, got '{t.Value.Type?.Name}'", t.Span);
                break;
            case TryStmt t: TypeCheckTry(t, retType); break;
            case SwitchStmt sw: TypeCheckSwitch(sw, retType); break;
            default: Error("unsupported statement", s.Span); break;
        }
    }

    int curTryDepth;

    // scope helper: locals declared inside are popped when the scope ends
    void PushScope() { scopeMarks.Add(locals.Count); }
    void PopScope()
    {
        int mark = scopeMarks[^1];
        scopeMarks.RemoveAt(scopeMarks.Count - 1);
        while (locals.Count > mark)
        {
            var l = locals[^1];
            locals.RemoveAt(locals.Count - 1);
            assigned.Remove(l);
        }
    }
    readonly List<int> scopeMarks = new();

    void Merge2(Stmt a, Stmt b) { /* definite-assignment merging is handled inside TypeCheckVarStmt/branches via conservative copies */ }

    bool AssignedOnlyIn(LocalSymbol l, Stmt body)
    {
        // conservative: any assignment to l inside body counts (we don't track positions)
        return CollectAssigns(body).Contains(l);
    }

    readonly HashSet<LocalSymbol> assignScan = new();
    HashSet<LocalSymbol> CollectAssigns(Stmt s)
    {
        assignScan.Clear();
        ScanAssigns(s);
        return assignScan;
    }
    void ScanAssigns(Stmt s)
    {
        switch (s)
        {
            case Block b: foreach (var x in b.Stmts) ScanAssigns(x); break;
            case VarStmt v: foreach (var (_, _, init) in v.Vars) if (init != null) ScanAssignExpr(init); break;
            case ExprStmt e: ScanAssignExpr(e.Expr); break;
            case IfStmt i: ScanAssignExpr(i.Cond); ScanAssigns(i.Then); if (i.Else != null) ScanAssigns(i.Else); break;
            case WhileStmt w: ScanAssignExpr(w.Cond); ScanAssigns(w.Body); break;
            case DoWhileStmt d: ScanAssigns(d.Body); ScanAssignExpr(d.Cond); break;
            case ForStmt f: if (f.Init != null) ScanAssigns(f.Init); if (f.Cond != null) ScanAssignExpr(f.Cond); if (f.Step != null) ScanAssignExpr(f.Step); ScanAssigns(f.Body); break;
            case ForeachStmt fe: ScanAssignExpr(fe.Sequence); ScanAssigns(fe.Body); break;
            case SwitchStmt sw: ScanAssignExpr(sw.Subject); foreach (var (_, body) in sw.Sections) ScanAssigns(body); break;
            case TryStmt t: ScanAssigns(t.Body); foreach (var c in t.Catches) ScanAssigns(c.Body); if (t.Finally != null) ScanAssigns(t.Finally); break;
            case ReturnStmt r: if (r.Value != null) ScanAssignExpr(r.Value); break;
            case ThrowStmt th: if (th.Value != null) ScanAssignExpr(th.Value); break;
        }
    }
    void ScanAssignExpr(Expr e)
    {
        switch (e)
        {
            case AssignExpr a: MarkAssignTarget(a.Target); ScanAssignExpr(a.Value); break;
            case IncDecExpr i: MarkAssignTarget(i.Operand); break;
            case TernaryExpr t: ScanAssignExpr(t.Cond); ScanAssignExpr(t.Then); ScanAssignExpr(t.Else); break;
            case LogicalExpr l: ScanAssignExpr(l.Left); ScanAssignExpr(l.Right); break;
            case BinaryExpr b: ScanAssignExpr(b.Left); ScanAssignExpr(b.Right); break;
            case UnaryExpr u: ScanAssignExpr(u.Operand); break;
            case ParenExpr p: ScanAssignExpr(p.Inner); break;
            case MemberExpr m: if (m.Target != null) ScanAssignExpr(m.Target); if (m.Call && m.CallArgs != null) foreach (var a in m.CallArgs) ScanAssignExpr(a); break;
            case IndexExpr i: ScanAssignExpr(i.Target); ScanAssignExpr(i.Index); break;
            case NewExpr n: if (n.ArraySize != null) ScanAssignExpr(n.ArraySize); if (n.Args != null) foreach (var a in n.Args) ScanAssignExpr(a); if (n.ArrayInit != null) foreach (var a in n.ArrayInit) ScanAssignExpr(a); break;
            case IsExpr i: ScanAssignExpr(i.Inner); break;
            case AsExpr a2: ScanAssignExpr(a2.Inner); break;
            case CastExpr c: ScanAssignExpr(c.Inner); break;
            case BoxExpr b2: ScanAssignExpr(b2.Inner); break;
            case UnboxExpr u2: ScanAssignExpr(u2.Inner); break;
            case StrOfExpr s2: ScanAssignExpr(s2.Inner); break;
            case InterpExpr i2: foreach (var (_, hole) in i2.Parts) if (hole != null) ScanAssignExpr(hole); break;
        }
    }
    void MarkAssignTarget(Expr t)
    {
        switch (t)
        {
            case NameExpr n when n.Lcl != null: assignScan.Add(n.Lcl); break;
            case MemberExpr m when m.Field != null && m.Field.IsStatic: assignScan.Add(m.Field.TempLocal()); break;
        }
    }

    void TypeCheckVarStmt(VarStmt vs)
    {
        for (int vi = 0; vi < vs.Vars.Count; vi++)
        {
            var (name, span, init) = vs.Vars[vi];
            if (locals.Any(l => l.Name == name) && !vs.IsRedeclareSafe())
                Error($"a local named '{name}' is already defined in this scope", span);
            SType t;
            var sym = new LocalSymbol { Name = name, Span = span };
            if (vs.DeclType != null)
            {
                t = ResolveTypeRef(vs.DeclType);
                if (t == TVoid) Error($"variable '{name}' cannot have type void", span);
            }
            else
            {
                if (init == null) { Error($"'var' declaration of '{name}' needs an initializer", span); t = ErrorType.Inst; }
                else
                {
                    init = Bind(init);
                    if (init.Type == null || init.Type == TVoid) { Error($"initializer of '{name}' has no value", span); t = ErrorType.Inst; }
                    else if (init is LitExpr nl && nl.LitKind == 6) { Error($"cannot infer the type of '{name}' from null", span); t = ErrorType.Inst; }
                    else t = init.Type;
                }
            }
            sym.Type = t;
            vs.Syms ??= new List<LocalSymbol>();
            vs.Syms.Add(sym);
            locals.Add(sym);
            assigned[sym] = 0;
            if (init != null)
            {
                init = Bind(init, t);
                if (!AssignableExpr(init, t))
                    Error($"cannot assign '{init.Type?.Name}' to '{name}' of type '{t.Name}'", span);
                else init = Coerce(init, t);
                vs.Vars[vi] = (name, span, init);
                assigned[sym] = 2;
            }
        }
    }

    void TypeCheckForeach(ForeachStmt fe, SType retType)
    {
        var seq = Bind(fe.Sequence);
        SType elem;
        if (seq.Type is ArrayType at) { fe.EnumKind = 1; elem = at.Elem; }
        else if (seq.Type == TString) { fe.EnumKind = 2; elem = TChar; }
        else if (seq.Type is ClassType ct && IEnumerableClass != null && ct.Sym.Implements(IEnumerableClass))
        {
            fe.EnumKind = 0; elem = TObject;
            // resolve GetEnumerator() to the implementation
            var gm = ct.Sym.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "GetEnumerator" && m.Params.Count == 0)
                  ?? ct.Sym.Base?.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "GetEnumerator" && m.Params.Count == 0);
            if (gm == null) Error($"'{ct.Name}' implements IEnumerable but has no GetEnumerator()", fe.Sequence.Span);
            fe.GetEnumeratorMethod = gm;
        }
        else { Error($"cannot foreach over '{seq.Type.Name}' (needs an array, string or IEnumerable)", fe.Sequence.Span); elem = ErrorType.Inst; }

        var vsym = new LocalSymbol { Name = fe.VarName, Span = fe.Span };
        if (fe.VarType != null)
        {
            var want = ResolveTypeRef(fe.VarType);
            if (!Assignable(elem, want) && !(elem.IsRef && want.IsRef))
                Error($"cannot convert foreach element '{elem.Name}' to loop variable type '{want.Name}'", fe.Span);
            vsym.Type = want;
        }
        else vsym.Type = elem;
        fe.VarSym = vsym;

        fe.HiddenIdx = new LocalSymbol { Name = "__idx", Type = TInt, IsTemp = true };
        fe.HiddenLen = new LocalSymbol { Name = "__len", Type = TInt, IsTemp = true };
        fe.HiddenEnum = fe.EnumKind == 0 ? new LocalSymbol { Name = "__enum", Type = new ClassType(IEnumeratorClass ?? ObjectClass), IsTemp = true } : null;

        loopDepth++;
        locals.Add(vsym); assigned[vsym] = 2;
        TypeCheckStmt(fe.Body, retType);
        locals.Remove(vsym); assigned.Remove(vsym);
        loopDepth--;
        DemoteMaybe(fe.Body);
    }

    // variables first assigned inside a loop become "maybe" afterwards;
    // variables already assigned before the loop stay assigned.
    void DemoteMaybe(Stmt body)
    {
        var inside = CollectAssigns(body);
        foreach (var k in locals)
        {
            if (assigned.TryGetValue(k, out int v) && v == 2 && inside.Contains(k) && !assignedBefore(k))
                assigned[k] = 1;
        }
    }
    bool assignedBefore(LocalSymbol k) => true;  // conservative: all pre-loop assignments tracked by state == 2


    void TypeCheckTry(TryStmt t, SType retType)
    {
        TypeCheckBlock(t.Body, retType, false);
        curTryDepth++;
        foreach (var cc in t.Catches)
        {
            var ct = ResolveTypeRef(cc.Type);
            if (ct is ClassType cct && ExceptionClass != null && cct.Sym.DerivesFrom(ExceptionClass))
                cc.CatchType = cct;
            else { Error($"catch type must derive from Exception, got '{ct.Name}'", cc.Type.Span); ct = TObject; }
            var sym = new LocalSymbol { Name = cc.VarName ?? "__exc", Type = ct, Span = cc.Type.Span };
            if (cc.VarName != null) sym.Name = cc.VarName;
            cc.VarSym = sym;
            locals.Add(sym); assigned[sym] = 2;
            TypeCheckBlock(cc.Body, retType, false);
            locals.Remove(sym); assigned.Remove(sym);
        }
        curTryDepth--;
        if (t.Finally != null) TypeCheckBlock(t.Finally, retType, false);
    }

    void TypeCheckSwitch(SwitchStmt sw, SType retType)
    {
        sw.Subject = Bind(sw.Subject);
        var st = sw.Subject.Type;
        bool isEnum = st is ClassType ect && ect.Sym.IsEnum;
        bool isStr = st == TString;
        bool isInt = st is PrimType pt2 && (pt2.Kind == Prim.Int || pt2.Kind == Prim.Long || pt2.Kind == Prim.Char);
        if (!isEnum && !isStr && !isInt)
            Error($"switch subject must be int, long, char, string or an enum, got '{st?.Name}'", sw.Subject.Span);

        var seen = new HashSet<object>();
        switchDepth++;
        foreach (var (cases, body) in sw.Sections)
        {
            for (int ci = 0; ci < cases.Count; ci++)
            {
                var c = Bind(cases[ci]);
                if (isEnum)
                {
                    if (c is not MemberExpr me || me.Field == null || me.Field.Owner != ((ClassType)st).Sym)
                        Error($"case label must be a constant of enum '{st.Name}'", c.Span);
                    else if (!seen.Add(me.Field)) Error($"duplicate case label '{me.Field.Name}'", c.Span);
                }
                else if (isStr)
                {
                    if (ConstEval(c) is not string sval) Error("case label must be a constant string", c.Span);
                    else if (!seen.Add(sval)) Error($"duplicate case label \"{sval}\"", c.Span);
                }
                else
                {
                    var v = ConstEval(c);
                    if (v is not long && !(v is int)) { if (v is not double) Error("case label must be a constant expression", c.Span); }
                    long lv = v switch { long l => l, int i2 => i2, char ch => ch, _ => 0 };
                    if (!seen.Add(lv)) Error($"duplicate case label {lv}", c.Span);
                }
                cases[ci] = c;
            }
            TypeCheckBlock(body, retType, false);
        }
        switchDepth--;
    }

    // =====================================================================
    // Helpers
    // =====================================================================
    Expr RequireBool(Expr e, string what)
    {
        e = Bind(e);
        if (!TypeEquals(e.Type, TBool)) Error($"'{what}' must be bool, got '{e.Type?.Name}'", e.Span);
        return e;
    }

    bool AssignableExpr(Expr e, SType to)
    {
        if (e.Type is ErrorType || to is ErrorType) return true;
        if (e is LitExpr l && l.LitKind == 6) return to.IsRef;             // null literal
        return Assignable(e.Type, to);
    }

    // Wrap expression so its static type matches the target (boxing / string coercion).
    Expr Coerce(Expr e, SType to)
    {
        if (e.Type is ErrorType || to is ErrorType) return e;
        if (TypeEquals(e.Type, to)) return e;
        if (e is LitExpr l && l.LitKind == 6) return e;
        // `string` is the builtin alias of the String class — a reference type.
        // string -> object is an upcast: identity, NOT boxing.
        if (e.Type is PrimType ps && ps.Kind == Prim.String && to is PrimType po && po.Kind == Prim.Object) return e;
        if (e.Type is PrimType && to == TObject) return new BoxExpr { Inner = e, Span = e.Span, Type = TObject };
        if (e.Type is PrimType && to == TString) return new StrOfExpr { Inner = e, Span = e.Span, Type = TString };
        return e;
    }

    static long ToI(object v) => v switch { long l => l, int i => i, char c => c, _ => 0 };
    static long ToI2(object v) => ToI(v);

    // Constant evaluation: returns long/int/double/bool/string/char or null.
    public object ConstEval(Expr e)
    {
        switch (e)
        {
            case LitExpr l:
                return l.LitKind switch { 0 => (long)l.IntVal, 1 => l.IntVal, 2 => (object)l.DblVal, 3 => (object)l.BoolVal, 4 => (object)l.CharVal, 5 => (object)l.StrVal, _ => null };
            case UnaryExpr u when u.Op == "-":
                var v = ConstEval(u.Operand); return v is long or int ? -(Convert.ToInt64(v)) : (object)null;
            case UnaryExpr u2 when u2.Op == "~":
                var v2 = ConstEval(u2.Operand); return v2 is long or int ? ~Convert.ToInt64(v2) : (object)null;
            case UnaryExpr u3 when u3.Op == "!":
                return ConstEval(u3.Operand) is bool b3 ? !b3 : (object)null;
            case ParenExpr p: return ConstEval(p.Inner);
            case BinaryExpr b when b.UserOp == null:
                {
                    var l = ConstEval(b.Left); var r = ConstEval(b.Right);
                    if (l == null || r == null) return null;
                    bool lNum = l is long or int or char, rNum = r is long or int or char;
                    if (lNum && rNum)
                    {
                        long li = ToI(l), ri = ToI(r);
                        return b.Op switch
                        {
                            "+" => li + ri, "-" => li - ri, "*" => li * ri,
                            "/" => ri == 0 ? null : li / ri, "%" => ri == 0 ? null : li % ri,
                            "<<" => li << (int)(ri & 63), ">>" => li >> (int)(ri & 63),
                            "&" => li & ri, "|" => li | ri, "^" => li ^ ri,
                            _ => null,
                        };
                    }
                    if (l is double ld && r is double rd)
                        return b.Op switch { "+" => ld + rd, "-" => ld - rd, "*" => ld * rd, "/" => ld / rd, _ => null };
                    if (l is bool lb && r is bool rb)
                        return b.Op switch { "&" => lb && rb, "|" => lb || rb, "^" => lb ^ rb, _ => null };
                    if (l is string ls && r is string rs && b.Op == "+") return ls + rs;
                    return null;
                }
            case NameExpr n when n.Lcl == null && n.FieldSym != null && n.FieldSym.IsConst && n.FieldSym.ConstValue is Expr ce:
                return ConstEval(ce);
            case MemberExpr m when m.Field != null && m.Field.IsConst && m.IsBareStatic && m.Field.ConstValue is Expr ce2:
                return ConstEval(ce2);
            case MemberExpr m2 when m2.PrimConstKind != 0:
                return m2.PrimConstKind switch { 1 => (long)ToI(m2.PrimConst), 2 => (long)ToI(m2.PrimConst), 3 => (object)(double)m2.PrimConst, 4 => (object)(bool)m2.PrimConst, 5 => (object)(char)m2.PrimConst, 6 => (object)(string)m2.PrimConst, _ => null };
            default: return null;
        }
    }
}

public static class LocalExt2
{
    public static LocalSymbol TempLocal(this FieldSymbol f) => new LocalSymbol { Name = "$static$" + f.Owner.Name + "." + f.Name, Type = f.Type, IsTemp = true };
    public static bool IsRedeclareSafe(this VarStmt v) => false;
}

public partial class FieldSymbol { public Expr AutoInitExpr; }
public partial class MethodSymbol { public bool IsBuiltinObject; }
public partial class ClassSymbol { public int BodyEnd; }
public partial class MethodSymbol { public MethodSymbol BaseCtor, ThisCtor; }
public partial class ForeachStmt { public MethodSymbol GetEnumeratorMethod; }
public partial class NameExpr { public FieldSymbol FieldSym; public PropSym PropSym2; public MethodSymbol CallSym; public ClassSymbol ClassNameSym; }
