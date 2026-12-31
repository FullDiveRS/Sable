namespace Sablec;

// ---------------------------------------------------------------------------
// Analyzer part 4: expression binding.
// ---------------------------------------------------------------------------

public partial class BinaryExpr { public bool StringConcat; }
public partial class LocalSymbol { public bool IsForeachVar; }
public partial class PropSym { public PropertyDecl Decl; }

public partial class Analyzer
{
    public Expr Bind(Expr e) => Bind(e, null);

    // `target` is the type the context expects (variable type, parameter type,
    // return type) — it drives lambda/closure typing.
    public Expr Bind(Expr e, SType target)
    {
        if (e == null) return null;
        if (e is LambdaExpr le) return BindLambda(le, target);
        if (e.Type != null && e is not (NameExpr or MemberExpr or NewExpr or CastExpr or BinaryExpr or UnaryExpr or IndexExpr or AssignExpr or TernaryExpr or IncDecExpr or IsExpr or AsExpr or ParenExpr or ThisExpr or InterpExpr or LogicalExpr or BoxExpr or UnboxExpr or StrOfExpr or RefArgExpr or AwaitExpr))
            return e;   // literal already typed
        switch (e)
        {
            case LitExpr l: return BindLit(l);
            case ParenExpr p: p.Inner = Bind(p.Inner); p.Type = p.Inner.Type; return p;
            case ThisExpr t: return BindThis(t);
            case NameExpr n: return BindName(n);
            case MemberExpr m: return BindMember(m);
            case IndexExpr i: return BindIndex(i);
            case NewExpr nw: return BindNew(nw);
            case CastExpr c: return BindCast(c);
            case IsExpr isE: return BindIs(isE);
            case AsExpr asE: return BindAs(asE);
            case UnaryExpr u: return BindUnary(u);
            case BinaryExpr b: return BindBinary(b);
            case LogicalExpr lg: return BindLogical(lg);
            case AssignExpr a: return BindAssign(a);
            case TernaryExpr t2: return BindTernary(t2);
            case IncDecExpr i2: return BindIncDec(i2);
            case InterpExpr i3: return BindInterp(i3);
            case RefArgExpr r: return BindRefArg(r);
            case AwaitExpr aw: return BindAwait(aw);
        }
        Error($"internal: unhandled expression node {e.GetType().Name}", e.Span);
        e.Type = ErrorType.Inst;
        return e;
    }

    Expr BindLit(LitExpr l)
    {
        l.Type = l.LitKind switch { 0 => TInt, 1 => TLong, 2 => TDouble, 3 => TBool, 4 => TChar, 5 => TString, _ => TObject };
        return l;
    }

    Expr BindThis(ThisExpr t)
    {
        if (inStaticCtx || inFieldInit) Error("'this' is not available in a static context", t.Span);
        t.Type = new ClassType(curClass);
        return t;
    }

    Expr BindName(NameExpr n)
    {
        if (n.IsBaseRef)
        {
            if (inStaticCtx) Error("'base' is not available in a static context", n.Span);
            if (curClass.Base == null) Error("'base' used in a class with no base class", n.Span);
            n.Type = curClass.Base != null ? new ClassType(curClass.Base) : ErrorType.Inst;
            return n;
        }
        // local / param — search from the most recent scope outward so an inner
        // (lambda) parameter correctly shadows an outer local of the same name
        LocalSymbol l = null;
        for (int i = locals.Count - 1; i >= 0; i--) if (locals[i].Name == n.Name) { l = locals[i]; break; }
        if (l != null)
        {
            if (assigned.TryGetValue(l, out int st) && st < 2 && !l.IsTemp)
                Error($"use of unassigned local '{n.Name}'", n.Span);
            n.Lcl = l; n.Type = l.Type;
            return n;
        }
        // instance members of the current class (chain)
        if (!inStaticCtx && !inFieldInit)
        {
            var f = FindFieldChain(curClass, n.Name, wantStatic: false);
            if (f != null) { n.Fld = f; n.Type = f.Type; return n; }
            var p = FindPropChain(curClass, n.Name);
            if (p != null && p.HasGet) { n.PropSym2 = p; n.Type = p.Type; return p.HasGet ? n : n; }
        }
        // static members of the current class (chain)
        var sf = FindFieldChain(curClass, n.Name, wantStatic: true);
        if (sf != null) { n.Fld = sf; n.Type = sf.Type; return n; }
        var sp = FindPropChain(curClass, n.Name);
        if (sp != null && sp.IsStatic && sp.HasGet) { n.PropSym2 = sp; n.Type = sp.Type; return n; }
        if (Environment.GetEnvironmentVariable("SABLE_DBG_BN") != null && n.Call)
            Console.Error.WriteLine($"BARECALL {n.Name} curClass={curClass?.QualifiedName}");
        // bare method call: instance (implicit this) or static of the current class chain
        if (n.Call)
        {
            bool wantInstance = !inStaticCtx && !inFieldInit;
            List<MethodSymbol> cand = new List<MethodSymbol>();
            for (var s2 = curClass; s2 != null; s2 = s2.Base)
                cand.AddRange(s2.Methods.Where(x => x.Name == n.Name && !x.IsCtor && !x.IsUserOperator && x.EnumBuiltin == 0 && (wantInstance ? !x.IsStatic : x.IsStatic)));
            if (cand.Count == 0 && wantInstance)
                for (var s2 = curClass; s2 != null; s2 = s2.Base)
                    cand.AddRange(s2.Methods.Where(x => x.Name == n.Name && !x.IsCtor && x.IsStatic && x.EnumBuiltin == 0));
            BindArgs(n.CallArgs);
            var mm = cand.Count > 0 ? ResolveOverload(cand, n.CallArgs, n.Span, $"'{n.Name}'") : null;
            if (mm != null)
            {
                for (int i = 0; i < n.CallArgs.Count; i++) CheckCallArg(n.CallArgs, i, mm, n.Span);
                MarkOutArgsAssigned(n.CallArgs, mm);
                CheckAccessible(mm.Owner, mm.Decl, mm.SigWithTypes(), n.Span);
                n.CallSym = mm;
                n.Type = mm.RetType;
                return n;
            }
        }

        // inside a lambda body: fall back to the enclosing user class —
        // instance members go through the captured `this` (only when the
        // enclosing method had one); statics always resolve
        if (lambdaEnclosingClass != null || lambdaEnclosingStaticClass != null)
        {
            if (lambdaEnclosingClass != null)
            {
                var f2 = FindFieldChain(lambdaEnclosingClass, n.Name, wantStatic: false);
                if (f2 != null) { n.Fld = f2; n.Type = f2.Type; n.EnclosingThis = true; lambdaEnclosingThisUses++; return n; }
                var p2 = FindPropChain(lambdaEnclosingClass, n.Name);
                if (p2 != null && p2.HasGet) { n.PropSym2 = p2; n.Type = p2.Type; n.EnclosingThis = true; lambdaEnclosingThisUses++; return n; }
            }
            var staticCls = lambdaEnclosingClass ?? lambdaEnclosingStaticClass;
            var sf2 = FindFieldChain(staticCls, n.Name, wantStatic: true);
            if (sf2 != null) { n.Fld = sf2; n.Type = sf2.Type; return n; }
            if (n.Call)
            {
                // instance (through the captured this) or static of the user class
                List<MethodSymbol> cand2 = lambdaEnclosingClass != null
                    ? CollectMethods(lambdaEnclosingClass, n.Name, wantStatic: false) : new List<MethodSymbol>();
                if (cand2.Count == 0)
                    cand2 = CollectMethods(staticCls, n.Name, wantStatic: true);
                var mm2 = ResolveOverload(cand2, n.CallArgs, n.Span, $"'{staticCls.Name}.{n.Name}'");
                if (mm2 != null)
                {
                    for (int i2 = 0; i2 < n.CallArgs.Count; i2++) CheckCallArg(n.CallArgs, i2, mm2, n.Span);
                    MarkOutArgsAssigned(n.CallArgs, mm2);
                    n.CallSym = mm2; n.Type = mm2.RetType;
                    if (!mm2.IsStatic) { n.EnclosingThis = true; lambdaEnclosingThisUses++; }
                    return n;
                }
            }
        }
        // primitive type name (for int.Parse etc.)
        if (Parser.PrimNames.Contains(n.Name) && n.Name != "void") { n.IsType = true; n.Type = ErrorType.Inst; return n; }
        // class / enum / interface name
        if (FindClass(n.Name, n.Span) is ClassSymbol cs) { n.ClassNameSym = cs; n.Type = ErrorType.Inst; return n; }
        // namespace prefix in a dotted expression: App.Inner.Q.V
        if (NamespaceExists(n.Name)) { n.NsPath = n.Name; n.Type = ErrorType.Inst; return n; }
        Error($"unknown name '{n.Name}'", n.Span);
        n.Type = ErrorType.Inst;
        return n;
    }

    bool NamespaceExists(string ns) => classes.Keys.Any(k => k == ns || k.StartsWith(ns + "."));

    // ---------------------------------------------------------------------
    // ref/out call arguments
    // ---------------------------------------------------------------------
    Expr BindRefArg(RefArgExpr r)
    {
        // `out` exempts a plain local from the definite-assignment check
        if (r.Kind == 2 && r.Inner is NameExpr n0 && n0.Lcl == null && !Parser.PrimNames.Contains(n0.Name))
        {
            LocalSymbol l0 = null;
            for (int i = locals.Count - 1; i >= 0; i--) if (locals[i].Name == n0.Name) { l0 = locals[i]; break; }
            if (l0 != null) assigned[l0] = 2;
        }
        Bind(r.Inner);
        bool ok = r.Inner switch
        {
            NameExpr nn => nn.Lcl != null || nn.Fld != null,
            MemberExpr mm => mm.Field != null,
            IndexExpr => true,
            _ => false,
        };
        if (!ok) Error("a ref/out argument must be a variable, field or array element", r.Span);
        if (r.Kind == 1 && r.Inner is NameExpr nv && nv.Lcl != null && assigned.TryGetValue(nv.Lcl, out int st) && st < 2 && !nv.Lcl.IsTemp)
            Error($"use of unassigned local '{nv.Lcl.Name}' in ref argument", r.Span);
        r.Type = r.Inner.Type;
        return r;
    }

    static int ArgRefKind(Expr a) => a is RefArgExpr r ? r.Kind : 0;

    // Per-argument type check + coercion used by every call-binding site.
    bool CheckCallArg(List<Expr> args, int i, MethodSymbol mm, Span s)
    {
        var ptype = mm.Params[i].Sym.Type;
        var a = args[i];
        if (a is LambdaExpr lam)
        {
            a = Bind(lam, ptype);             // bind the lambda against the param type
            args[i] = a;
            if (a.Type is ErrorType) return false;
        }
        if (a is RefArgExpr r)
        {
            if (r.Inner.Type == null || !TypeEquals(r.Inner.Type, ptype))
            {
                Error($"cannot pass '{r.Inner.Type?.Name}' by {(r.Kind == 2 ? "out" : "ref")} to parameter '{mm.Params[i].Name}' of type '{ptype.Name}' (types must match exactly)", s);
                return false;
            }
            if (mm.Params[i].RefKind == 0) Error($"parameter '{mm.Params[i].Name}' is not ref/out; remove the modifier at the call site", s);
            return true;
        }
        if (mm.Params[i].RefKind > 0) { Error($"parameter '{mm.Params[i].Name}' needs a '{(mm.Params[i].RefKind == 2 ? "out" : "ref")}' argument at the call site", s); return false; }
        if (!AssignableExpr(a, ptype))
        {
            Error($"cannot pass '{a.Type?.Name}' to parameter '{mm.Params[i].Name}'", s);
            return false;
        }
        args[i] = Coerce(a, ptype);
        return true;
    }

    // after a call binding succeeded: `out` args make their locals definitely assigned
    void MarkOutArgsAssigned(List<Expr> args, MethodSymbol mm)
    {
        for (int i = 0; i < args.Count && i < mm.Params.Count; i++)
            if (args[i] is RefArgExpr { Kind: 2 } r && r.Inner is NameExpr nn && nn.Lcl != null)
                assigned[nn.Lcl] = 2;
    }

    // lambdas: implemented in AnalyzerLambdas.cs (bound with a target type)
    internal Expr BindLambda(LambdaExpr l, SType targetType) => BindLambdaImpl(l, targetType);

    // await: implemented in AnalyzerAsync.cs
    Expr BindAwait(AwaitExpr aw) => BindAwaitImpl(aw);

    FieldSymbol FindFieldChain(ClassSymbol start, string name, bool wantStatic)
    {
        for (var s = start; s != null; s = s.Base)
        {
            var f = s.Fields.FirstOrDefault(x => x.Name == name && x.IsStatic == wantStatic && !x.IsEnumInternal);
            if (f != null) return f;
        }
        return null;
    }

    PropSym FindPropChain(ClassSymbol start, string name)
    {
        for (var s = start; s != null; s = s.Base)
        {
            var p = s.Props.FirstOrDefault(x => x.Name == name && !x.IsIndexer);
            if (p != null) return p;
        }
        return null;
    }

    MethodSymbol FindMethodChain(ClassSymbol start, string name, bool wantStatic)
    {
        for (var s = start; s != null; s = s.Base)
        {
            var m = s.Methods.FirstOrDefault(x => x.Name == name && x.IsStatic == wantStatic && !x.IsUserOperator && x.EnumBuiltin == 0);
            if (m != null) return m;
        }
        return null;
    }

    void CheckAccessible(ClassSymbol owner, MemberDecl decl, string what, Span span)
    {
        if (owner == curClass || owner == curClass?.Base) return;
        if (decl != null && decl.Has(Mods.Private))
            Error($"'{what}' is inaccessible due to its protection level (private in '{owner.Name}')", span);
    }

    Expr BindMember(MemberExpr m)
    {
        // base.Member
        if (m.Target is NameExpr bn && bn.IsBaseRef)
        {
            Bind(bn);
            var start = curClass.Base;
            if (start == null) { Error("'base' with no base class", m.Span); m.Type = ErrorType.Inst; return m; }
            var f = FindFieldChain(start, m.Name, wantStatic: false);
            if (f != null && !m.Call) { CheckAccessible(f.Owner, f.Decl, f.Owner.Name + "." + f.Name, m.Span); m.Field = f; m.Type = f.Type; return m; }
            var p = FindPropChain(start, m.Name);
            if (p != null && !m.Call) { CheckAccessible(p.Owner, p.Decl, p.Owner.Name + "." + p.Name, m.Span); if (!p.HasGet) { Error($"property '{p.Name}' has no getter", m.Span); m.Type = ErrorType.Inst; return m; } m.PropAccess = p; m.Type = p.Type; return m; }
            if (m.Call)
            {
                BindArgs(m.CallArgs);
                var cand = CollectMethods(start, m.Name, wantStatic: false);
                var mm = ResolveOverload(cand, m.CallArgs, m.Span, $"'{start.Name}.{m.Name}'");
                if (mm != null) { CheckAccessible(mm.Owner, mm.Decl, mm.SigWithTypes(), m.Span); m.Method = mm; m.IsBaseCall = true; m.Type = mm.RetType; }
                else m.Type = ErrorType.Inst;
                return m;
            }
            Error($"unknown member '{m.Name}' in base class '{start.Name}'", m.Span);
            m.Type = ErrorType.Inst;
            return m;
        }

        Bind(m.Target);
        // partially-qualified namespace path: App.Inner -> App.Inner.Q / .Class.member
        string tp = m.Target?.NsPath;
        if (tp != null)
        {
            string newPath = tp + "." + m.Name;
            if (FindClass(newPath) is ClassSymbol reached)
            {
                var tnNs = new NameExpr { Name = newPath, ClassNameSym = reached, Span = m.Target.Span };
                if (m.Call) return BindStaticMember(m, tnNs);
                var f0 = reached.Fields.FirstOrDefault(x => x.Name == m.Name && x.IsStatic);
                if (f0 != null) { m.Field = f0; m.IsBareStatic = true; m.TargetClass = reached; m.Type = f0.Type; return m; }
                var p0 = reached.Props.FirstOrDefault(x => x.Name == m.Name && x.IsStatic);
                if (p0 != null && p0.HasGet) { m.PropAccess = p0; m.IsBareStatic = true; m.TargetClass = reached; m.Type = p0.Type; return m; }
                if (reached.Methods.Any(x => x.Name == m.Name)) { Error($"'{reached.Name}.{m.Name}' is a method; add parentheses to call it", m.Span); m.Type = ErrorType.Inst; return m; }
                // the segment names the type itself (e.g. `App.Inner.Q.V`): leave a
                // type-token node; the NEXT segment binds static members against it
                m.TargetClass = reached;
                m.Type = ErrorType.Inst;
                return m;
            }
            if (NamespaceExists(newPath)) { m.NsPath = newPath; m.Type = ErrorType.Inst; return m; }
            Error($"unknown namespace or type '{newPath}'", m.Span);
            m.Type = ErrorType.Inst;
            return m;
        }
        // static access through a type name (BindName marks type/class names;
        // ns-path walking leaves MemberExpr type-token nodes with TargetClass)
        if (m.Target is NameExpr tn && (tn.IsType || tn.ClassNameSym != null))
            return BindStaticMember(m, tn);
        if (m.Target is MemberExpr tm && tm.TargetClass != null && !tm.Call && tm.Method == null && tm.Field == null && tm.PropAccess == null)
            return BindStaticMember(m, new NameExpr { Name = tm.TargetClass.QualifiedName, ClassNameSym = tm.TargetClass, Span = tm.Span });

        var t = m.Target?.Type;
        if (t == null || t is ErrorType) { m.Type = ErrorType.Inst; return m; }

        if (m.Target is MemberExpr && ((MemberExpr)m.Target).IsLengthProp && m.Call)
            Error("arrays have no methods", m.Span);

        // array .Length
        if (t is ArrayType && m.Name == "Length" && !m.Call)
        { m.IsLengthProp = true; m.Type = TInt; return m; }

        if (t is PrimType pt0 && t != TString && pt0.Kind != Prim.Object)
        {
            Error($"primitives have no members ('{t.Name}.{m.Name}'); use interpolation or the Str/Num helpers", m.Span);
            m.Type = ErrorType.Inst;
            return m;
        }

        // this.Member inside a lambda: `this` is the closure, but the member
        // lives on the enclosing class — retarget the ThisExpr
        if (t is ClassType ctThis && ctThis.Sym.Name.StartsWith("$Lambda") &&
            lambdaEnclosingClass != null && m.Target is ThisExpr te && te.Type == t)
        {
            var encOwner = lambdaEnclosingClass;
            var fld3 = FindFieldChain(encOwner, m.Name, wantStatic: false) ?? FindFieldChain(encOwner, m.Name, wantStatic: true);
            var pr3 = FindPropChain(encOwner, m.Name);
            var mth3 = encOwner.Methods.Where(x => x.Name == m.Name && !x.IsCtor && !x.IsUserOperator && x.EnumBuiltin == 0).ToList();
            bool hit = fld3 != null || pr3 != null || mth3.Any();
            if (hit)
            {
                te.Type = new ClassType(encOwner);
                te.EnclosingThis = true;
                lambdaEnclosingThisUses++;
                return BindMember(m);   // re-resolve against the enclosing type
            }
        }

        ClassSymbol owner = t switch { ClassType c => c.Sym, _ => TypeEquals(t, TString) ? StringClass : ObjectClass };
        if (owner == null) { m.Type = ErrorType.Inst; return m; }

        if (m.Call)
        {
            BindArgs(m.CallArgs);
            bool wantStatic = m.Target is ThisExpr || (m.Target is NameExpr n2 && n2.Lcl == null && n2.Fld == null && n2.PropSym2 == null && !n2.IsBaseRef && n2.ClassNameSym == null && !n2.IsType);
            var cand = CollectMethods(owner, m.Name, wantStatic: false);
            // interface-typed receivers can still call Object's virtuals
            if (owner.IsInterface)
                cand = cand.Concat(ObjectClass.Methods.Where(x => x.Name == m.Name && !x.IsStatic && !x.IsCtor && !x.IsUserOperator && x.EnumBuiltin == 0)).ToList();
            cand = cand.Distinct().ToList();
            var mm = ResolveOverload(cand, m.CallArgs, m.Span, $"'{owner.Name}.{m.Name}'");
            if (mm != null)
            {
                for (int i = 0; i < m.CallArgs.Count; i++) CheckCallArg(m.CallArgs, i, mm, m.Span);
                MarkOutArgsAssigned(m.CallArgs, mm);
                CheckAccessible(mm.Owner, mm.Decl, mm.SigWithTypes(), m.Span);
                if (mm.IsAbstract && (m.Target is ThisExpr))
                    Error($"cannot call abstract method '{mm.Name}' without an implementation (it is dispatched virtually)", m.Span);
                m.Method = mm;
                m.Type = mm.RetType;
            }
            else m.Type = ErrorType.Inst;
            return m;
        }

        // field?
        var fld = FindFieldChain(owner, m.Name, wantStatic: false) ?? FindFieldChain(owner, m.Name, wantStatic: true);
        if (fld != null)
        {
            CheckAccessible(fld.Owner, fld.Decl, fld.Owner.Name + "." + fld.Name, m.Span);
            m.Field = fld; m.Type = fld.Type;
            return m;
        }
        // property get?
        var pr = FindPropChain(owner, m.Name);
        if (pr != null)
        {
            CheckAccessible(pr.Owner, pr.Decl, pr.Owner.Name + "." + pr.Name, m.Span);
            if (!pr.HasGet) { Error($"property '{pr.Name}' has no getter", m.Span); m.Type = ErrorType.Inst; return m; }
            m.PropAccess = pr; m.Type = pr.Type;
            return m;
        }
        // method group used as value?
        if (owner.Methods.Any(x => x.Name == m.Name))
        { Error($"'{owner.Name}.{m.Name}' is a method; add parentheses to call it", m.Span); m.Type = ErrorType.Inst; return m; }
        // interface-typed receiver: interface methods
        if (t is ClassType ct2 && ct2.Sym.IsInterface)
        {
            var im = ct2.Sym.Methods.FirstOrDefault(x => x.Name == m.Name && !x.IsStatic && x.Params.Count == (m.Call ? -1 : 0));
            // non-call member on interface = property; handled above via Props
            if (im != null && m.Call) { Error("internal: interface call should hit CollectMethods", m.Span); }
        }
        Error($"'{owner.Name}' has no member '{m.Name}'", m.Span);
        m.Type = ErrorType.Inst;
        return m;
    }

    List<MethodSymbol> CollectMethods(ClassSymbol start, string name, bool wantStatic)
    {
        var list = new List<MethodSymbol>();
        for (var s = start; s != null; s = s.Base)
            list.AddRange(s.Methods.Where(x => x.Name == name && (wantStatic ? x.IsStatic : !x.IsStatic) && !x.IsUserOperator && x.EnumBuiltin == 0));
        return list;
    }

    void BindArgs(List<Expr> args)
    {
        if (args == null) return;
        for (int i = 0; i < args.Count; i++)
        {
            // lambdas bind later, against the resolved parameter type
            if (args[i] is LambdaExpr) continue;
            args[i] = Bind(args[i]);
        }
    }

    Expr BindStaticMember(MemberExpr m, NameExpr tn)
    {
        // primitive companions: int.Parse, int.MaxValue, double.NaN, string.Empty ...
        if (tn.IsType)
        {
            string prim = tn.Name;
            bool isCall = m.Call;
            BindArgs(m.CallArgs);
            m.IsBareStatic = true;
            switch (prim)
            {
                case "int" or "long" when m.Name is "MaxValue" or "MinValue" && !isCall:
                    { long v = m.Name == "MaxValue" ? (prim == "int" ? int.MaxValue : long.MaxValue) : (prim == "int" ? int.MinValue : long.MinValue); m.PrimConstKind = prim == "int" ? 1 : 2; m.PrimConst = v; m.Type = prim == "int" ? TInt : TLong; return m; }
                case "double" when m.Name == "NaN" && !isCall: m.PrimConstKind = 3; m.PrimConst = double.NaN; m.Type = TDouble; return m;
                case "double" when m.Name == "Infinity" && !isCall: m.PrimConstKind = 3; m.PrimConst = double.PositiveInfinity; m.Type = TDouble; return m;
                case "double" when m.Name == "MaxValue" && !isCall: m.PrimConstKind = 3; m.PrimConst = double.MaxValue; m.Type = TDouble; return m;
                case "double" when m.Name == "MinValue" && !isCall: m.PrimConstKind = 3; m.PrimConst = double.MinValue; m.Type = TDouble; return m;
                case "char" when m.Name == "MaxValue" && !isCall: m.PrimConstKind = 5; m.PrimConst = '\uFFFF'; m.Type = TChar; return m;
                case "char" when m.Name == "MinValue" && !isCall: m.PrimConstKind = 5; m.PrimConst = '\0'; m.Type = TChar; return m;
                case "string" when m.Name == "Empty" && !isCall: m.PrimConstKind = 6; m.PrimConst = ""; m.Type = TString; return m;
                case "int" or "long" or "double" when isCall && m.Name == "Parse":
                    {
                        var helper = classes.Values.SelectMany(c => c.Methods).FirstOrDefault(x => x.IsStatic && x.Owner.Name == "Str" && x.Name == (prim == "int" ? "ParseInt" : prim == "long" ? "ParseLong" : "ParseDouble"));
                        if (helper == null) { Error($"Str.{(prim == "int" ? "ParseInt" : prim == "long" ? "ParseLong" : "ParseDouble")} not found in stdlib", m.Span); m.Type = ErrorType.Inst; return m; }
                        var mm = ResolveOverload(new[] { helper }, m.CallArgs, m.Span, $"int.Parse");
                        m.Method = mm; m.Type = mm?.RetType ?? ErrorType.Inst; m.TargetClass = helper.Owner;
                        return m;
                    }
                default:
                    Error($"'{prim}.{m.Name}' is not a known member of primitive type '{prim}'", m.Span);
                    m.Type = ErrorType.Inst;
                    return m;
            }
        }
        var cs = tn.ClassNameSym;
        // static field / enum constant
        var f = cs.Fields.FirstOrDefault(x => x.Name == m.Name && x.IsStatic);
        if (f != null && !m.Call)
        {
            CheckAccessible(f.Owner, f.Decl, cs.Name + "." + f.Name, m.Span);
            if (f.Decl == null && f.IsEnumInternal && f.Owner != curClass) { /* enum constants are public */ }
            m.Field = f; m.IsBareStatic = true; m.TargetClass = cs; m.Type = f.Type;
            return m;
        }
        // static property
        var p = cs.Props.FirstOrDefault(x => x.Name == m.Name && x.IsStatic);
        if (p != null && !m.Call)
        {
            CheckAccessible(p.Owner, p.Decl, cs.Name + "." + p.Name, m.Span);
            if (!p.HasGet) { Error($"property '{p.Name}' has no getter", m.Span); m.Type = ErrorType.Inst; return m; }
            m.PropAccess = p; m.IsBareStatic = true; m.TargetClass = cs; m.Type = p.Type;
            return m;
        }
        // static method
        if (m.Call)
        {
            BindArgs(m.CallArgs);
            var cand = cs.Methods.Where(x => x.Name == m.Name && x.IsStatic && x.EnumBuiltin == 0).ToList();
            var mm = ResolveOverload(cand, m.CallArgs, m.Span, $"'{cs.Name}.{m.Name}'");
            if (mm != null)
            {
                for (int i = 0; i < m.CallArgs.Count; i++) CheckCallArg(m.CallArgs, i, mm, m.Span);
                MarkOutArgsAssigned(m.CallArgs, mm);
                CheckAccessible(mm.Owner, mm.Decl, mm.SigWithTypes(), m.Span);
                m.Method = mm; m.IsBareStatic = true; m.TargetClass = cs; m.Type = mm.RetType;
            }
            else m.Type = ErrorType.Inst;
            return m;
        }
        // enum builtin statics without call? values/valueOf need parens
        if (cs.Methods.Any(x => x.Name == m.Name))
        { Error($"'{cs.Name}.{m.Name}' is a method; add parentheses to call it", m.Span); m.Type = ErrorType.Inst; return m; }
        Error($"'{cs.Name}' has no static member '{m.Name}'", m.Span);
        m.Type = ErrorType.Inst;
        return m;
    }

    Expr BindIndex(IndexExpr i)
    {
        Bind(i.Target);
        var t = i.Target.Type;
        Bind(i.Index);
        if (t is ArrayType at)
        {
            if (!(i.Index.Type is PrimType ip && (ip.Kind == Prim.Int || ip.Kind == Prim.Long)))
                Error($"array index must be int or long, got '{i.Index.Type?.Name}'", i.Index.Span);
            i.Type = at.Elem;
            i.ElemType = at.Elem;
            return i;
        }
        if (t == TString)
        {
            if (!(i.Index.Type is PrimType ip2 && ip2.Kind == Prim.Int))
                Error("string index must be int", i.Index.Span);
            i.TypeString = true;
            i.Type = TChar;
            return i;
        }
        if (t is ClassType ct)
        {
            var pr = FindPropChain(ct.Sym, "Item");
            if (pr != null && pr.IsIndexer)
            {
                CheckAccessible(pr.Owner, pr.Decl, ct.Name + "[...]", i.Span);
                if (!pr.HasGet) { Error("indexer has no getter", i.Span); i.Type = ErrorType.Inst; return i; }
                BindArgs(new List<Expr> { i.Index });
                var getter = pr.Getter;
                if (getter.Params.Count != 1 || !Assignable(i.Index.Type, getter.Params[0].Sym.Type))
                    Error($"no indexer on '{ct.Name}' takes an index of type '{i.Index.Type?.Name}'", i.Span);
                i.IndexerProp = pr;
                i.Type = pr.Type;
                return i;
            }
        }
        Error($"cannot index into '{t.Name}'", i.Span);
        i.Type = ErrorType.Inst;
        return i;
    }

    Expr BindNew(NewExpr n)
    {
        if (n.ArrayDepth == 1)
        {
            var elemT = n.ResolvedRef != null && n.ResolvedRef.ArrayDepth == 0
                ? ResolveTypeRef(n.ResolvedRef)
                : ResolveTypeRef(new TypeRef { Name = n.TypeName, Span = n.Span });
            n.ElemType = elemT;
            if (n.ArraySize != null)
            {
                Bind(n.ArraySize);
                if (!(n.ArraySize.Type is PrimType ps && (ps.Kind == Prim.Int || ps.Kind == Prim.Long)))
                    Error("array size must be int or long", n.ArraySize.Span);
            }
            if (n.ArrayInit != null)
            {
                for (int k = 0; k < n.ArrayInit.Count; k++)
                {
                    var el = Bind(n.ArrayInit[k]);
                    if (!AssignableExpr(el, elemT)) Error($"cannot put '{el.Type?.Name}' into a '{n.TypeName}[]'", el.Span);
                    else n.ArrayInit[k] = Coerce(el, elemT);
                }
            }
            if (n.ArraySize == null && (n.ArrayInit == null || n.ArrayInit.Count == 0))
                Error($"array creation needs a size or an initializer", n.Span);
            n.Type = new ArrayType(elemT);
            return n;
        }
        // object creation — resolve via the TypeRef (handles generics + namespaces)
        ClassSymbol cs = null;
        if (n.ResolvedRef != null && n.ResolvedRef.ArrayDepth == 0 && !Parser.PrimNames.Contains(n.TypeName))
        {
            var rt = ResolveTypeRef(n.ResolvedRef);
            cs = rt is ClassType rct ? rct.Sym : null;
        }
        else if (FindClass(n.TypeName, n.Span) is ClassSymbol fcs) cs = fcs;
        if (cs == null)
        {
            if (!(n.TypeName.Contains('.') || n.ResolvedRef != null))
                Error($"unknown class '{n.TypeName}'", n.Span);
            n.Type = ErrorType.Inst;
            return n;
        }
        if (cs.IsInterface) { Error($"cannot instantiate interface '{cs.Name}'", n.Span); n.Type = ErrorType.Inst; return n; }
        if (cs.IsAbstract) { Error($"cannot instantiate abstract class '{cs.Name}'", n.Span); n.Type = ErrorType.Inst; return n; }
        if (cs.IsEnum) { Error($"cannot instantiate enum '{cs.Name}' (use its constants or valueOf)", n.Span); n.Type = ErrorType.Inst; return n; }
        if (cs.IsStaticClass) { Error($"cannot instantiate static class '{cs.Name}'", n.Span); n.Type = ErrorType.Inst; return n; }
        BindArgs(n.Args);
        var ctors = cs.Methods.Where(x => x.IsCtor && !x.IsStatic).ToList();
        MethodSymbol ctor;
        if (ctors.Count == 0)
        {
            if (n.Args.Count != 0) { Error($"class '{cs.Name}' has no constructors taking {n.Args.Count} argument(s)", n.Span); n.Type = ErrorType.Inst; return n; }
            ctor = null; // implicit default ctor (codegen calls base default)
        }
        else
        {
            ctor = ResolveOverload(ctors, n.Args, n.Span, $"constructor of '{cs.Name}'");
            if (ctor != null)
                for (int i = 0; i < n.Args.Count; i++) CheckCallArg(n.Args, i, ctor, n.Args[i].Span);
        }
        n.CtorOwner = cs; n.Ctor = ctor;
        n.Type = new ClassType(cs);
        return n;
    }

    Expr BindCast(CastExpr c)
    {
        var tt = ResolveCastType(c.CastTypeName, c.CastArrayDepth, c.Span);
        Bind(c.Inner);
        c.TargetType = tt;
        if (c.Inner.Type is ErrorType || tt is ErrorType) { c.Type = tt; return c; }
        var it = c.Inner.Type;
        if (TypeEquals(it, tt)) { c.Type = tt; return c; }
        if (tt is PrimType tp && it is PrimType ipt && !ipt.IsRef)
        {
            if (it == TBool || tp.Kind == Prim.Bool) { Error("cannot cast bool to another type", c.Span); c.Type = ErrorType.Inst; return c; }
            c.Type = tt; return c;                    // numeric conversion (narrowing ok, codegen truncates)
        }
        if (tt is PrimType && it.IsRef)               // unbox
        {
            if (it == TString) { Error("cannot unbox a string", c.Span); c.Type = ErrorType.Inst; return c; }
            c.Type = tt; return c;
        }
        if (tt.IsRef && it is PrimType itp)           // box then upcast
        {
            // `string` and `object` are reference types (builtin aliases of
            // String/Object) — casting them to a ref type is an upcast, not a box
            if (itp.Kind != Prim.String && itp.Kind != Prim.Object)
                c.Inner = new BoxExpr { Inner = c.Inner, Span = c.Inner.Span, Type = TObject };
            c.Type = tt; return c;
        }
        if (tt.IsRef && it.IsRef)                     // reference downcast/upcast (runtime checked)
        { c.Type = tt; return c; }
        Error($"cannot cast '{it.Name}' to '{tt.Name}'", c.Span);
        c.Type = ErrorType.Inst;
        return c;
    }

    SType ResolveCastType(string name, int depth, Span span)
    {
        if (Parser.PrimNames.Contains(name) && name != "void")
        {
            SType b = name switch { "int" => TInt, "long" => TLong, "bool" => TBool, "double" => TDouble, "char" => TChar, "string" => TString, _ => TObject };
            for (int i = 0; i < depth; i++) b = new ArrayType(b);
            return b;
        }
        if (FindClass(name) is ClassSymbol cs)
        {
            SType b = new ClassType(cs);
            for (int i = 0; i < depth; i++) b = new ArrayType(b);
            return b;
        }
        Error($"unknown type '{name}' in cast", span);
        return ErrorType.Inst;
    }

    Expr BindIs(IsExpr e)
    {
        Bind(e.Inner);
        if (e.Inner.Type is ClassType ics && ics.Sym.IsStruct)
            Error($"'is' cannot be used on struct values ('{ics.Sym.Name}' has no type identity)", e.Span);
        e.TestType = e.TestTypeName != null ? ResolveCastType(e.TestTypeName, 0, e.Span) as ClassType : null;
        if (!e.IsNullTest && (e.TestType == null || !e.TestType.IsRef))
            Error($"'is' needs a reference type, got '{e.TestType?.Name}'", e.Span);
        if (e.TestType is PrimType) Error($"'is' cannot test primitive types", e.Span);
        e.Type = TBool;
        return e;
    }

    Expr BindAs(AsExpr e)
    {
        Bind(e.Inner);
        if (e.Inner.Type is ClassType acs && acs.Sym.IsStruct)
            Error($"'as' cannot be used on struct values ('{acs.Sym.Name}' has no type identity)", e.Span);
        e.AsType = ResolveCastType(e.AsTypeName, 0, e.Span) as ClassType;
        if (e.AsType == null || !e.AsType.IsRef)
        { Error($"'as' needs a reference type, got '{e.AsType?.Name}'", e.Span); e.Type = ErrorType.Inst; return e; }
        e.Type = e.AsType;
        return e;
    }

    Expr BindUnary(UnaryExpr u)
    {
        Bind(u.Operand);
        var t = u.Operand.Type;
        // user-defined operator on a class?
        if (t is ClassType ct && !ct.Sym.IsInterface)
        {
            var op = ct.Sym.Methods.FirstOrDefault(x => x.IsUserOperator && x.OpName == u.Op && x.Params.Count == 1);
            if (op == null && ct.Sym.Base != null)
                op = FindUserUnary(ct.Sym.Base, u.Op);
            if (op != null)
            {
                if (!AssignableExpr(u.Operand, op.Params[0].Sym.Type)) Error($"cannot apply operator '{u.Op}' to '{t.Name}'", u.Span);
                else u.Operand = Coerce(u.Operand, op.Params[0].Sym.Type);
                u.UserOp = op; u.Type = op.RetType;
                return u;
            }
            if (u.Op == "unary-") { }
        }
        if (t is PrimType pt)
        {
            switch (u.Op)
            {
                case "-" when pt.Kind is Prim.Int or Prim.Long or Prim.Double or Prim.Char:
                    u.Type = pt.Kind == Prim.Char ? TInt : pt; return u;
                case "~" when pt.Kind is Prim.Int or Prim.Long or Prim.Char:
                    u.Type = pt.Kind == Prim.Char ? TInt : pt; return u;
                case "!" when pt.Kind == Prim.Bool: u.Type = TBool; return u;
            }
        }
        Error($"operator '{u.Op}' cannot be applied to '{t?.Name}'", u.Span);
        u.Type = ErrorType.Inst;
        return u;
    }

    static MethodSymbol FindUserUnary(ClassSymbol s, string op)
    {
        for (var x = s; x != null; x = x.Base)
        {
            var m = x.Methods.FirstOrDefault(q => q.IsUserOperator && q.OpName == op && q.Params.Count == 1);
            if (m != null) return m;
        }
        return null;
    }

    Expr BindBinary(BinaryExpr b)
    {
        Bind(b.Left); Bind(b.Right);
        var lt = b.Left.Type; var rt = b.Right.Type;
        if (lt == null || rt == null) { b.Type = ErrorType.Inst; return b; }
        if (lt is ErrorType || rt is ErrorType) { b.Type = ErrorType.Inst; return b; }

        // string concat
        if (b.Op == "+" && (TypeEquals(lt, TString) || TypeEquals(rt, TString)))
        {
            b.StringConcat = true;
            b.Left = ToStrForConcat(b.Left);
            b.Right = ToStrForConcat(b.Right);
            b.Type = TString;
            return b;
        }

        // user-defined operator
        if (lt is ClassType lc && rt is ClassType rc && (lc.Sym == rc.Sym || TypeEquals(rt, TObject)))
        {
            var op = FindUserBinary(lc.Sym, b.Op, 2);
            if (op != null && AssignableExpr(b.Left, op.Params[0].Sym.Type) && AssignableExpr(b.Right, op.Params[1].Sym.Type))
            {
                b.Left = Coerce(b.Left, op.Params[0].Sym.Type);
                b.Right = Coerce(b.Right, op.Params[1].Sym.Type);
                b.UserOp = op; b.Type = op.RetType;
                return b;
            }
            // structs must define the operator they use
            if ((lc.Sym.IsStruct || rc.Sym.IsStruct) && lc.Sym == rc.Sym)
            {
                Error($"struct '{lc.Sym.Name}' does not define operator '{b.Op}'; add a 'public static {lc.Sym.Name} operator {b.Op}(...)' member", b.Span);
                b.Type = ErrorType.Inst;
                return b;
            }
        }

        switch (b.Op)
        {
            case "==": case "!=":
                // enums: same enum type -> reference comparison
                if (lt is ClassType le && rt is ClassType re && le.Sym == re.Sym && le.Sym.IsEnum) { b.Type = TBool; return b; }
                if (lt.IsRef && rt.IsRef) { b.Type = TBool; return b; }
                if (lt == TBool && rt == TBool) { b.Type = TBool; return b; }
                if (lt is PrimType lp && rt is PrimType rp && lp.IsNumeric && rp.IsNumeric) { b.Type = TBool; return b; }
                if (b.Left is LitExpr nl && nl.LitKind == 6 && rt.IsRef || b.Right is LitExpr nr && nr.LitKind == 6 && lt.IsRef) { b.Type = TBool; return b; }
                Error($"operator '{b.Op}' cannot compare '{lt.Name}' and '{rt.Name}'", b.Span);
                b.Type = ErrorType.Inst; return b;
            case "<": case "<=": case ">": case ">=":
                if (lt is PrimType la && rt is PrimType ra && la.IsNumeric && ra.IsNumeric) { b.Type = TBool; return b; }
                Error($"operator '{b.Op}' needs numeric operands, got '{lt.Name}' and '{rt.Name}'", b.Span);
                b.Type = ErrorType.Inst; return b;
            case "+": case "-": case "*": case "/": case "%":
                if (lt is PrimType l2 && rt is PrimType r2 && l2.IsNumeric && r2.IsNumeric)
                { b.Type = Promote(l2, r2); b.Left = CoercePrim(b.Left, b.Type); b.Right = CoercePrim(b.Right, b.Type); return b; }
                Error($"operator '{b.Op}' needs numeric operands, got '{lt.Name}' and '{rt.Name}'", b.Span);
                b.Type = ErrorType.Inst; return b;
            case "<<": case ">>": case ">>>":
                if (lt is PrimType l3 && rt is PrimType r3 && (l3.Kind is Prim.Int or Prim.Long) && (r3.Kind is Prim.Int or Prim.Long))
                { b.Type = l3.Kind == Prim.Int ? TInt : TLong; return b; }
                Error($"shift needs integer operands, got '{lt.Name}' and '{rt.Name}'", b.Span);
                b.Type = ErrorType.Inst; return b;
            case "&": case "|": case "^":
                if (lt == TBool && rt == TBool) { b.Type = TBool; return b; }
                if (lt is PrimType l4 && rt is PrimType r4 && l4.IsNumeric && r4.IsNumeric)
                {
                    if (l4.Kind == Prim.Double || r4.Kind == Prim.Double) { Error($"operator '{b.Op}' is not defined on double", b.Span); b.Type = ErrorType.Inst; return b; }
                    b.Type = Promote(l4, r4); b.Left = CoercePrim(b.Left, b.Type); b.Right = CoercePrim(b.Right, b.Type); return b;
                }
                Error($"operator '{b.Op}' cannot be applied to '{lt.Name}' and '{rt.Name}'", b.Span);
                b.Type = ErrorType.Inst; return b;
            case "??":
                if (!lt.IsRef) { Error($"left operand of '??' must be a reference type, got '{lt.Name}'", b.Span); b.Type = ErrorType.Inst; return b; }
                if (!AssignableExpr(b.Right, lt) && !(TypeEquals(lt, TObject) && rt is PrimType))
                { Error($"right operand of '??' must be assignable to '{lt.Name}', got '{rt.Name}'", b.Span); b.Type = ErrorType.Inst; return b; }
                if (TypeEquals(lt, TObject) && rt is PrimType rpq && rpq.Kind != Prim.String)
                    b.Right = new BoxExpr { Inner = b.Right, Span = b.Right.Span, Type = TObject };
                b.Type = lt;
                return b;
        }
        Error($"unknown operator '{b.Op}'", b.Span);
        b.Type = ErrorType.Inst;
        return b;
    }

    static MethodSymbol FindUserBinary(ClassSymbol s, string op, int arity)
    {
        for (var x = s; x != null; x = x.Base)
        {
            var m = x.Methods.FirstOrDefault(q => q.IsUserOperator && q.OpName == op && q.Params.Count == arity);
            if (m != null) return m;
        }
        return null;
    }

    static SType Promote(PrimType a, PrimType b)
    {
        if (a.Kind == Prim.Double || b.Kind == Prim.Double) return TDouble;
        if (a.Kind == Prim.Long || b.Kind == Prim.Long) return TLong;
        return TInt;
    }

    Expr CoercePrim(Expr e, SType t)
    {
        if (TypeEquals(e.Type, t)) return e;
        // widening happens implicitly in codegen by using the promoted op; char -> int too.
        return e;
    }

    Expr ToStrForConcat(Expr e)
    {
        if (e.Type == TString) return e;
        if (e is LitExpr nl && nl.LitKind == 6) return new LitExpr { LitKind = 5, StrVal = "", Span = e.Span, Type = TString };
        // structs must provide ToString() to join a string context
        if (e.Type is ClassType st && st.Sym.IsStruct &&
            !st.Sym.Methods.Any(x => !x.IsStatic && x.Name == "ToString" && x.Params.Count == 0 && x.RetType == TString))
        {
            Error($"struct '{st.Sym.Name}' used in a string context: define a 'public string ToString()' method first", e.Span);
        }
        return new StrOfExpr { Inner = e, Span = e.Span, Type = TString };
    }

    Expr BindLogical(LogicalExpr l)
    {
        l.Left = RequireBool(l.Left, "operand of &&/||");
        l.Right = RequireBool(l.Right, "operand of &&/||");
        l.Type = TBool;
        return l;
    }

    Expr BindAssign(AssignExpr a)
    {
        Bind(a.Target);
        ClassifyLValue(a.Target, a.Span, forCompound: a.CompoundOp != null);
        var tt = a.Target.Type;
        if (a.CompoundOp != null && tt is ClassType cts && cts.Sym.IsStruct)
        {
            Error($"compound assignment '{a.CompoundOp}=' on struct values is not supported; assign a new value instead", a.Span);
            a.Type = tt;
            return a;
        }
        if (a.CompoundOp == null)
        {
            a.Value = Bind(a.Value, tt);
            if (!AssignableExpr(a.Value, tt))
                Error($"cannot assign '{a.Value.Type?.Name}' to '{DescribeTarget(a.Target)}' of type '{tt?.Name}'", a.Span);
            else a.Value = Coerce(a.Value, tt);
            a.Type = tt;
            return a;
        }
        // compound: s += e (string) or numeric op
        if (tt == TString)
        {
            a.Value = Bind(a.Value);
            a.StringCompound = true;
            a.LeftForCompound = a.Target;
            a.RightStr = ToStrForConcat(a.Value);
            a.Type = TString;
            return a;
        }
        // numeric: bind like binary op then store back
        a.Value = Bind(a.Value);
        var vt = a.Value.Type;
        if (tt is PrimType tp && vt is PrimType vp && tp.IsNumeric && vp.IsNumeric)
        {
            // evaluate target once: codegen handles via local temp
            a.CompoundPromoted = Promote(tp, vp);
            a.Type = tp;
            return a;
        }
        if (tt == TObject && vt is PrimType) { a.Type = tt; return a; }
        Error($"operator '{a.CompoundOp}=' cannot be applied to '{tt?.Name}' and '{vt?.Name}'", a.Span);
        a.Type = ErrorType.Inst;
        return a;
    }

    void ClassifyLValue(Expr t, Span span, bool forCompound)
    {
        switch (t)
        {
            case NameExpr n:
                if (n.Lcl == null && n.Fld == null && n.PropSym2 == null)
                { Error("cannot assign to this expression", span); n.Type = ErrorType.Inst; return; }
                if (n.Lcl != null)
                {
                    if (n.Lcl.IsParam && curMethod != null && curMethod.IsSynthesized && curMethod.Name.StartsWith("set_") && n.Lcl.Name == "value")
                        Error("'value' cannot be assigned to", span);
                    if (n.Lcl.IsForeachVar) Error($"the foreach variable '{n.Lcl.Name}' cannot be assigned", span);
                }
                if (n.Fld != null)
                {
                    if (n.Fld.IsConst) { Error($"cannot assign to constant '{n.Fld.Name}'", span); return; }
                    bool inCtor = curMethod != null && curMethod.IsCtor && !curMethod.IsStatic;
                    bool inOwnInit = inFieldInit;
                    if (n.Fld.IsReadonly && !inCtor && !inOwnInit && !(curMethod != null && curMethod.IsSynthesized))
                        Error($"readonly field '{n.Fld.Name}' can only be assigned in a constructor or initializer", span);
                    if (n.Fld.IsStatic && !inStaticCtx && !forCompound && curMethod != null && !curMethod.IsStatic && !curMethod.IsCtor)
                        { /* accessing static via instance is fine */ }
                }
                if (n.PropSym2 != null)
                    Error($"property '{n.PropSym2.Name}' has no setter; use a set accessor target", span);
                break;
            case MemberExpr m:
                if (m.IsLengthProp) { Error("array Length cannot be assigned", span); return; }
                if (m.Field != null)
                {
                    if (m.Field.IsConst) { Error($"cannot assign to constant '{m.Field.Name}'", span); return; }
                    bool inCtor2 = curMethod != null && curMethod.IsCtor && !curMethod.IsStatic;
                    if (m.Field.IsReadonly && !inCtor2 && !inFieldInit && !(curMethod != null && curMethod.IsSynthesized))
                        Error($"readonly field '{m.Field.Name}' can only be assigned in a constructor or initializer", span);
                    if (m.Field.IsStatic && m.Target != null && m.IsBareStatic == false && !inStaticCtx)
                        { /* static via instance ok */ }
                    if (!m.Field.IsStatic && (inStaticCtx || inFieldInit) && m.Target == null)
                        Error($"instance field '{m.Field.Name}' cannot be accessed from a static context", span);
                    if (m.Field.IsStatic && !m.IsBareStatic && (inStaticCtx || inFieldInit))
                        Error($"static field '{m.Field.Name}' cannot be accessed through an instance in a static context", span);
                }
                else if (m.PropAccess != null)
                {
                    if (!m.PropAccess.HasSet) Error($"property '{m.PropAccess.Name}' has no setter", span);
                }
                else if (m.Method != null) Error("cannot assign to a method", span);
                else Error("cannot assign to this expression", span);
                break;
            case IndexExpr i:
                if (i.TypeString) Error("string characters cannot be assigned (strings are immutable)", span);
                if (i.IndexerProp != null && !i.IndexerProp.HasSet) Error("indexer has no setter", span);
                if (i.Target?.Type is not (ArrayType or ClassType) || i.Target?.Type is PrimType)
                    Error("cannot assign to this expression", span);
                break;
            default:
                Error("cannot assign to this expression", span);
                break;
        }
    }

    static string DescribeTarget(Expr t) => t switch
    {
        NameExpr n => n.Name,
        MemberExpr m => m.Name,
        IndexExpr => "array element",
        _ => "expression",
    };

    Expr BindTernary(TernaryExpr t)
    {
        t.Cond = RequireBool(t.Cond, "ternary condition");
        t.Then = Bind(t.Then); t.Else = Bind(t.Else);
        var a = t.Then.Type; var b = t.Else.Type;
        if (a is ErrorType || b is ErrorType) { t.Type = ErrorType.Inst; return t; }
        if (TypeEquals(a, b)) t.Type = a;
        else if (t.Then is LitExpr l1 && l1.LitKind == 6) t.Type = b;
        else if (t.Else is LitExpr l2 && l2.LitKind == 6) t.Type = a;
        else if (a is PrimType pa && b is PrimType pb && pa.IsNumeric && pb.IsNumeric) { t.Type = Promote(pa, pb); }
        else if (a is ClassType ca && b is ClassType cb)
        {
            for (var s = cb.Sym; s != null; s = s.Base)
                if (ca.Sym.DerivesFrom(s)) { t.Type = new ClassType(s); return t; }
            if (ObjectClass != null) t.Type = TObject; else { Error($"ternary branches have incompatible types '{a.Name}' and '{b.Name}'", t.Span); t.Type = ErrorType.Inst; }
        }
        else { Error($"ternary branches have incompatible types '{a.Name}' and '{b.Name}'", t.Span); t.Type = ErrorType.Inst; }
        return t;
    }

    Expr BindIncDec(IncDecExpr e)
    {
        Bind(e.Operand);
        ClassifyLValue(e.Operand, e.Span, false);
        var t = e.Operand.Type;
        if (t is PrimType pt && pt.Kind is Prim.Int or Prim.Long or Prim.Double or Prim.Char)
            e.Type = pt.Kind == Prim.Char ? TInt : pt;
        else { Error($"++/-- needs a numeric variable, got '{t?.Name}'", e.Span); e.Type = ErrorType.Inst; }
        return e;
    }

    Expr BindInterp(InterpExpr e)
    {
        for (int i = 0; i < e.Parts.Count; i++)
        {
            var (text, hole) = e.Parts[i];
            if (hole != null) e.Parts[i] = ("", Bind(hole));
        }
        e.Type = TString;
        return e;
    }
}

public partial class IndexExpr { public SType ElemType; public bool TypeString; public PropSym IndexerProp; }
public partial class CastExpr { public SType TargetType; }
public partial class AssignExpr { public bool StringCompound; public Expr LeftForCompound, RightStr; public SType CompoundPromoted; }
public partial class NewExpr { public SType ElemType; }
