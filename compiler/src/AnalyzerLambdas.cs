namespace Sablec;

// ---------------------------------------------------------------------------
// Analyzer part 5: lambda / closure binding and async lowering.
//
// `x => x * 2` with target `System.Func<int, int>` compiles to a synthesized
// closure class deriving from the instantiated delegate type and overriding
// Invoke. Captured locals (which must be effectively final) become closure
// fields; references to them in the body are rewritten to this.field loads.
// ---------------------------------------------------------------------------

public partial class Analyzer
{
    int lambdaCounter = 0;
    readonly List<LambdaExpr> lambdaBindStack = new();   // enclosing lambdas during body binding
    readonly Dictionary<LambdaExpr, List<LambdaExpr>> nestedLambdas = new();               // parent -> lambdas bound in its body
    readonly Dictionary<LambdaExpr, List<(LambdaExpr child, LocalSymbol l, int idx)>> pendingCaptures = new();  // patch child fields when parent captures

    // find (or create) the nested-lambda list for a parent
    List<LambdaExpr> NestedOf(LambdaExpr p)
    {
        if (!nestedLambdas.TryGetValue(p, out var nl)) nestedLambdas[p] = nl = new List<LambdaExpr>();
        return nl;
    }

    internal Expr BindLambdaImpl(LambdaExpr lam, SType targetType)
    {
        if (targetType is not ClassType tt || tt.Sym == null ||
            !(tt.Sym.QualifiedName.StartsWith("System.Func`") || tt.Sym.QualifiedName.StartsWith("System.Action`")))
        {
            Error("cannot infer a type for this lambda; give it an explicit delegate type, e.g. 'System.Func<int, int> f = x => x + 1;' (needs 'using System;')", lam.Span);
            lam.Type = ErrorType.Inst;
            return lam;
        }
        var delegateSym = tt.Sym;
        var invoke = delegateSym.Methods.FirstOrDefault(m => m.Name == "Invoke" && !m.IsStatic);
        if (invoke == null) { Error($"'{delegateSym.Name}' has no Invoke method", lam.Span); lam.Type = ErrorType.Inst; return lam; }

        if (lam.Params.Count != invoke.Params.Count)
        {
            Error($"lambda takes {lam.Params.Count} parameter(s) but '{delegateSym.Name}.Invoke' expects {invoke.Params.Count}", lam.Span);
            lam.Type = ErrorType.Inst;
            return lam;
        }
        var retType = invoke.RetType;

        // parameters: typed params are checked, untyped params take the delegate's types
        var paramSyms = new List<LocalSymbol>();
        var paramDecls = new List<Param>();
        for (int i = 0; i < lam.Params.Count; i++)
        {
            var want = invoke.Params[i].Sym.Type;
            var src = lam.Params[i];
            SType got;
            if (src.Type != null)
            {
                got = ResolveTypeRef(src.Type);
                if (!TypeEquals(got, want))
                    Error($"lambda parameter '{src.Name}' is '{got.Name}' but '{delegateSym.Name}.Invoke' expects '{want.Name}'", src.Span);
            }
            else got = want;
            var sym = new LocalSymbol { Name = src.Name, Type = got, Span = src.Span, IsParam = true };
            src.Sym = sym;
            paramSyms.Add(sym);
            paramDecls.Add(new Param { Name = src.Name, Type = new TypeRef { Name = got.Name, Resolved = got, Span = src.Span }, Span = src.Span, Sym = sym });
        }

        // synthesized closure class
        string name = $"$Lambda{lambdaCounter++}";
        var closure = new ClassSymbol
        {
            Name = name, QualifiedName = name, File = curFile,
            Base = delegateSym,
            IsSealed = true,
        };
        classes[name] = closure;
        Ordered.Add(closure);

        var invokeDecl = new MethodDecl
        {
            Name = "Invoke",
            RetType = new TypeRef { Name = retType.Name, Resolved = retType, Span = lam.Span },
            Modifiers = new List<string> { "public", "override" },
            Mods = Mods.Override | Mods.Public,
            Span = lam.Span,
            Body = lam.Body,
            ExprBody = lam.ExprBody,
        };
        invokeDecl.Params.AddRange(paramDecls);
        var invokeSym = new MethodSymbol
        {
            Name = "Invoke", QualifiedName = name + ".Invoke", Owner = closure,
            RetType = retType, IsOverride = true, Decl = invokeDecl,
        };
        foreach (var pd in paramDecls) invokeSym.Params.Add(pd);
        closure.Methods.Add(invokeSym);

        lam.ClosureSym = closure;
        lam.InvokeMethod = invokeSym;

        // bind the body inline in the closure's context (state save/restore),
        // with the ENCLOSING method's locals still visible so captures resolve
        var savedMethod = curMethod;
        var savedClass = curClass;
        var savedStaticCtx = inStaticCtx;
        var savedFieldInit = inFieldInit;
        var savedLoop = loopDepth;
        var savedSwitch = switchDepth;
        var savedTry = curTryDepth;
        int savedScope = scopeMarks.Count;
        int savedLocalsMark = locals.Count;
        var savedAssignedKeys = assigned.Keys.ToList();
        var savedAssignedVals = savedAssignedKeys.Select(k => assigned[k]).ToList();
        // locals visible in the ENCLOSING method — only these can be captured;
        // anything the lambda body declares itself is its own local
        var enclosingLocals = new HashSet<LocalSymbol>(locals.Take(savedLocalsMark));

        curClass = closure;
        curMethod = invokeSym;
        inStaticCtx = false; inFieldInit = false;
        loopDepth = 0; switchDepth = 0; curTryDepth = 0;
        foreach (var ps in paramSyms) { locals.Add(ps); assigned[ps] = 2; }
        // bare instance members / `this` inside the body resolve against the
        // innermost enclosing USER class (through any number of lambda layers)
        var savedLambdaEnc = lambdaEnclosingClass;
        var savedEncUses = lambdaEnclosingThisUses;
        var savedEncStatic = lambdaEnclosingStaticClass;
        lambdaEnclosingClass = (savedMethod != null && !savedMethod.IsStatic) ? (savedLambdaEnc ?? savedClass) : null;
        lambdaEnclosingStaticClass = savedClass;
        lambdaEnclosingThisUses = 0;
        lam.ParentLambda = lambdaBindStack.Count > 0 ? lambdaBindStack[^1] : null;
        if (lam.ParentLambda != null) NestedOf(lam.ParentLambda).Add(lam);

        // bind the body
        bool anyEnclosingThisUse = false;   // set below from the counter
        lambdaBindStack.Add(lam);
        if (invokeDecl.ExprBody != null)
        {
            var bound = Bind(invokeDecl.ExprBody, retType);   // target lets NESTED lambdas infer (Func<int, Func<int>>)
            if (!AssignableExpr(bound, retType))
                Error($"lambda body produces '{bound.Type?.Name}' but the delegate returns '{retType.Name}'", bound.Span);
            else invokeDecl.ExprBody = Coerce(bound, retType);
        }
        else if (invokeDecl.Body != null)
        {
            TypeCheckBlock(invokeDecl.Body, retType, requireReturn: retType != TVoid);
        }
        lambdaBindStack.RemoveAt(lambdaBindStack.Count - 1);

        // captures: locals of the ENCLOSING method referenced by the body
        var bodyStmt = invokeDecl.Body != null ? (Stmt)invokeDecl.Body : new ExprStmt { Expr = invokeDecl.ExprBody, Span = lam.Span };
        var used = new HashSet<LocalSymbol>();
        CollectFreeLocals(bodyStmt, paramSyms, used);
        // nested lambdas bound inside this body may have captured ancestors'
        // locals directly (their body was rewritten to this.$c_x, so the walk
        // above can no longer see them) — union them in so THIS closure also
        // captures the value and can feed the nested one
        var nestedBound = nestedLambdas.TryGetValue(lam, out var nlst) ? nlst : null;
        if (nestedBound != null)
            foreach (var nested in nestedBound)
                foreach (var (cl, _) in nested.Captures)
                    if (!paramSyms.Contains(cl) && enclosingLocals.Contains(cl)) used.Add(cl);
        foreach (var l in used)
        {
            if (!enclosingLocals.Contains(l)) continue;      // lambda-internal local, not a capture
            if (l.Type is ClassType clsL && clsL.Sym.IsStruct)
            {
                Error($"cannot capture struct value '{l.Name}' in a lambda yet", lam.Span);
                continue;
            }
            var field = new FieldSymbol { Name = "$c_" + l.Name, Type = l.Type, Owner = closure, Decl = null };
            closure.Fields.Add(field);
            lam.Captures.Add((l, field));
            // a capture of a local that lives in an ANCESTOR frame (declared
            // before this method's own frame began) is fed through the parent
            // closure's field instead of the raw frame slot; the parent patches
            // this entry when it creates its own field for the same local
            lam.TransitiveFields.Add(null);
            int li = locals.IndexOf(l);
            if (li >= 0 && li < savedLocalsMark && lam.ParentLambda != null)
            {
                if (!pendingCaptures.TryGetValue(lam.ParentLambda, out var pl)) pendingCaptures[lam.ParentLambda] = pl = new List<(LambdaExpr, LocalSymbol, int)>();
                pl.Add((lam, l, lam.TransitiveFields.Count - 1));
            }
            // patch any children waiting on THIS local's field
            if (pendingCaptures.TryGetValue(lam, out var pend))
                foreach (var (child, cl, idx) in pend)
                    if (cl == l) child.TransitiveFields[idx] = field;
        }
        // `this` transitivity: if a nested lambda captured the user object's
        // this, this layer must capture it too (its own this is the closure)
        anyEnclosingThisUse = lambdaEnclosingThisUses > 0
            || (nestedBound != null && nestedBound.Any(x2 => x2.CaptureThis));
        // restore lambda-specific fallback context
        lambdaEnclosingClass = savedLambdaEnc;
        lambdaEnclosingThisUses = savedEncUses;
        lambdaEnclosingStaticClass = savedEncStatic;

        // `this` capture
        bool thisUsed = UsesThis(invokeDecl.Body, invokeDecl.ExprBody) || anyEnclosingThisUse;
        bool enclosingIsStatic = savedMethod == null || savedMethod.IsStatic;
        if (thisUsed && enclosingIsStatic)
            Error("'this' is not available in this lambda (the enclosing method is static)", lam.Span);
        if (thisUsed && !enclosingIsStatic)
        {
            lam.ThisField = new FieldSymbol { Name = "$c_this", Type = new ClassType(savedClass), Owner = closure, Decl = null };
            closure.Fields.Add(lam.ThisField);
            lam.CaptureThis = true;
            // children that captured this before us get the value through OUR
            // closure field (their creation code runs in our Invoke frame)
            if (nestedBound != null)
                foreach (var nested2 in nestedBound)
                    if (nested2.CaptureThis) nested2.ThisFromParent = true;
        }

        // effectively-final check: the captured local must not be assigned
        // anywhere in the enclosing method (the value is copied at the lambda site)
        if (curMethod?.Decl?.Body != null)
        {
            foreach (var (l, _) in lam.Captures)
            {
                if (CollectAssignsIn(curMethod.Decl.Body, l))
                    Error($"captured variable '{l.Name}' must be effectively final: assign it before the lambda, never after", lam.Span);
            }
        }

        // restore enclosing context
        curMethod = savedMethod; curClass = savedClass;
        inStaticCtx = savedStaticCtx; inFieldInit = savedFieldInit;
        loopDepth = savedLoop; switchDepth = savedSwitch; curTryDepth = savedTry;
        while (scopeMarks.Count > savedScope) PopScope();
        while (locals.Count > savedLocalsMark)
        {
            var tl = locals[^1];
            locals.RemoveAt(locals.Count - 1);
            assigned.Remove(tl);
        }
        for (int i = 0; i < savedAssignedKeys.Count; i++) assigned[savedAssignedKeys[i]] = savedAssignedVals[i];

        // rewrite captured references to this.field accesses
        RewriteCaptures(invokeDecl.Body, lam);
        if (invokeDecl.ExprBody != null) invokeDecl.ExprBody = RewriteExprCaptures(invokeDecl.ExprBody, lam);

        if (Environment.GetEnvironmentVariable("SABLE_DBG_BN") != null)
        {
            var dbg = invokeDecl.ExprBody;
            Console.Error.WriteLine($"LAMBDABOUND closure={closure.QualifiedName} captures={lam.Captures.Count} thisCap={lam.CaptureThis} exprType={dbg?.Type?.Name} callSym={(invokeDecl.ExprBody is NameExpr ne2 ? ne2.CallSym?.QualifiedName : (invokeDecl.ExprBody is MemberExpr me2 ? me2.Method?.QualifiedName : "n/a"))}");
        }
        if (Environment.GetEnvironmentVariable("SABLE_DBG_BN") != null)
            Console.Error.WriteLine($"DIAGS-IN-LAMBDA count={diags.Count} errors={diags.Count(d => d.IsError)}");
        SlotsForClass(closure);
        lam.Type = new ClassType(closure);
        return lam;
    }

    // collect enclosing-method locals referenced by the lambda body
    void CollectFreeLocals(Stmt s, List<LocalSymbol> paramSyms, HashSet<LocalSymbol> into)
    {
        void WalkExpr(Expr e)
        {
            if (e == null) return;
            switch (e)
            {
                case NameExpr n when n.Lcl != null && !paramSyms.Contains(n.Lcl): into.Add(n.Lcl); break;
                case MemberExpr m2: WalkExpr(m2.Target); if (m2.CallArgs != null) foreach (var a in m2.CallArgs) WalkExpr(a); break;
                case NameExpr nc when nc.CallArgs != null: foreach (var a in nc.CallArgs) WalkExpr(a); break;
                case IndexExpr i2: WalkExpr(i2.Target); WalkExpr(i2.Index); break;
                case NewExpr nw: if (nw.Args != null) foreach (var a in nw.Args) WalkExpr(a); if (nw.ArraySize != null) WalkExpr(nw.ArraySize); if (nw.ArrayInit != null) foreach (var a in nw.ArrayInit) WalkExpr(a); break;
                case CastExpr c: WalkExpr(c.Inner); break;
                case IsExpr i3: WalkExpr(i3.Inner); break;
                case AsExpr a2: WalkExpr(a2.Inner); break;
                case UnaryExpr u: WalkExpr(u.Operand); break;
                case IncDecExpr i4: WalkExpr(i4.Operand); break;
                case BinaryExpr b: WalkExpr(b.Left); WalkExpr(b.Right); break;
                case LogicalExpr lg: WalkExpr(lg.Left); WalkExpr(lg.Right); break;
                case AssignExpr a3: WalkExpr(a3.Target); WalkExpr(a3.Value); break;
                case TernaryExpr t: WalkExpr(t.Cond); WalkExpr(t.Then); WalkExpr(t.Else); break;
                case InterpExpr i5: foreach (var p2 in i5.Parts) WalkExpr(p2.hole); break;
                case RefArgExpr r: WalkExpr(r.Inner); break;
                case BoxExpr bx: WalkExpr(bx.Inner); break;
                case UnboxExpr ux: WalkExpr(ux.Inner); break;
                case StrOfExpr so: WalkExpr(so.Inner); break;
                case AwaitExpr aw: WalkExpr(aw.Inner); break;
                case LambdaExpr lam2: if (lam2.ExprBody != null) WalkExpr(lam2.ExprBody); break;
            }
        }
        void WalkStmt(Stmt st)
        {
            if (st == null) return;
            switch (st)
            {
                case Block b: foreach (var s2 in b.Stmts) WalkStmt(s2); break;
                case VarStmt v: foreach (var vv in v.Vars) WalkExpr(vv.init); break;
                case ExprStmt es: WalkExpr(es.Expr); break;
                case IfStmt i: WalkExpr(i.Cond); WalkStmt(i.Then); WalkStmt(i.Else); break;
                case WhileStmt w: WalkExpr(w.Cond); WalkStmt(w.Body); break;
                case DoWhileStmt d: WalkExpr(d.Cond); WalkStmt(d.Body); break;
                case ForStmt f: WalkStmt(f.Init); WalkExpr(f.Cond); WalkExpr(f.Step); WalkStmt(f.Body); break;
                case ForeachStmt fe: WalkExpr(fe.Sequence); WalkStmt(fe.Body); break;
                case ReturnStmt r: WalkExpr(r.Value); break;
                case ThrowStmt t: WalkExpr(t.Value); break;
                case TryStmt t2:
                    WalkStmt(t2.Body);
                    foreach (var cc in t2.Catches) WalkStmt(cc.Body);
                    WalkStmt(t2.Finally);
                    break;
                case SwitchStmt sw:
                    WalkExpr(sw.Subject);
                    foreach (var sec in sw.Sections) { foreach (var c2 in sec.Cases) WalkExpr(c2); WalkStmt(sec.Body); }
                    break;
            }
        }
        WalkStmt(s);
    }

    bool UsesThis(Block body, Expr exprBody)
    {
        if (body != null) return WalkThisStmt(body);
        return WalkThisExpr(exprBody);
    }
    bool WalkThisStmt(Stmt st)
    {
        switch (st)
        {
            case null: return false;
            case Block b: return b.Stmts.Any(WalkThisStmt);
            case VarStmt v: return v.Vars.Any(vv => WalkThisExpr(vv.init));
            case ExprStmt es: return WalkThisExpr(es.Expr);
            case IfStmt i: return WalkThisExpr(i.Cond) || WalkThisStmt(i.Then) || WalkThisStmt(i.Else);
            case WhileStmt w: return WalkThisExpr(w.Cond) || WalkThisStmt(w.Body);
            case DoWhileStmt d: return WalkThisExpr(d.Cond) || WalkThisStmt(d.Body);
            case ForStmt f: return WalkThisStmt(f.Init) || WalkThisExpr(f.Cond) || WalkThisExpr(f.Step) || WalkThisStmt(f.Body);
            case ForeachStmt fe: return WalkThisExpr(fe.Sequence) || WalkThisStmt(fe.Body);
            case ReturnStmt r: return WalkThisExpr(r.Value);
            case ThrowStmt t: return WalkThisExpr(t.Value);
            case TryStmt t2: return WalkThisStmt(t2.Body) || t2.Catches.Any(c2 => WalkThisStmt(c2.Body)) || WalkThisStmt(t2.Finally);
            case SwitchStmt sw: return WalkThisExpr(sw.Subject) || sw.Sections.Any(sec => sec.Cases.Any(WalkThisExpr) || WalkThisStmt(sec.Body));
            default: return false;
        }
    }
    bool WalkThisExpr(Expr e)
    {
        if (e == null) return false;
        switch (e)
        {
            // a compiler-synthesized `this` (a closure's captured-value load,
            // typed $LambdaN) is NOT a use of the enclosing method's this
            case ThisExpr te: return !(te.Type is ClassType tc && tc.Sym != null && tc.Sym.Name.StartsWith("$Lambda"));
            case MemberExpr m: return WalkThisExpr(m.Target) || (m.CallArgs?.Any(WalkThisExpr) ?? false);
            case NameExpr n: return n.CallArgs?.Any(WalkThisExpr) ?? false;
            case IndexExpr i: return WalkThisExpr(i.Target) || WalkThisExpr(i.Index);
            case NewExpr nw: return (nw.Args?.Any(WalkThisExpr) ?? false) || WalkThisExpr(nw.ArraySize) || (nw.ArrayInit?.Any(WalkThisExpr) ?? false);
            case CastExpr c: return WalkThisExpr(c.Inner);
            case IsExpr i2: return WalkThisExpr(i2.Inner);
            case AsExpr a: return WalkThisExpr(a.Inner);
            case UnaryExpr u: return WalkThisExpr(u.Operand);
            case IncDecExpr i3: return WalkThisExpr(i3.Operand);
            case BinaryExpr b: return WalkThisExpr(b.Left) || WalkThisExpr(b.Right);
            case LogicalExpr lg: return WalkThisExpr(lg.Left) || WalkThisExpr(lg.Right);
            case AssignExpr a2: return WalkThisExpr(a2.Target) || WalkThisExpr(a2.Value);
            case TernaryExpr t: return WalkThisExpr(t.Cond) || WalkThisExpr(t.Then) || WalkThisExpr(t.Else);
            case InterpExpr i4: return i4.Parts.Any(p => WalkThisExpr(p.hole));
            case RefArgExpr r: return WalkThisExpr(r.Inner);
            case BoxExpr bx: return WalkThisExpr(bx.Inner);
            case UnboxExpr ux: return WalkThisExpr(ux.Inner);
            case StrOfExpr so: return WalkThisExpr(so.Inner);
            case AwaitExpr aw: return WalkThisExpr(aw.Inner);
            case LambdaExpr lam: return lam.ExprBody != null && WalkThisExpr(lam.ExprBody);
            default: return false;
        }
    }

    bool CollectAssignsIn(Block b, LocalSymbol target)
    {
        foreach (var kv in CollectAssigns(b)) if (kv == target) return true;
        return false;
    }

    // rewrite references to captured locals into this.<capture field> loads/stores
    void RewriteCaptures(Stmt s, LambdaExpr lam)
    {
        if (s == null) return;
        switch (s)
        {
            case Block b: foreach (var s2 in b.Stmts) RewriteCaptures(s2, lam); break;
            case VarStmt v:
                for (int i = 0; i < v.Vars.Count; i++)
                {
                    var (nm, sp, init) = v.Vars[i];
                    v.Vars[i] = (nm, sp, RewriteExprCaptures(init, lam));
                }
                break;
            case ExprStmt es: es.Expr = RewriteExprCaptures(es.Expr, lam); break;
            case IfStmt i: i.Cond = RewriteExprCaptures(i.Cond, lam); RewriteCaptures(i.Then, lam); RewriteCaptures(i.Else, lam); break;
            case WhileStmt w: w.Cond = RewriteExprCaptures(w.Cond, lam); RewriteCaptures(w.Body, lam); break;
            case DoWhileStmt d: d.Cond = RewriteExprCaptures(d.Cond, lam); RewriteCaptures(d.Body, lam); break;
            case ForStmt f: RewriteCaptures(f.Init, lam); f.Cond = RewriteExprCaptures(f.Cond, lam); f.Step = RewriteExprCaptures(f.Step, lam); RewriteCaptures(f.Body, lam); break;
            case ForeachStmt fe: fe.Sequence = RewriteExprCaptures(fe.Sequence, lam); RewriteCaptures(fe.Body, lam); break;
            case ReturnStmt r: r.Value = RewriteExprCaptures(r.Value, lam); break;
            case ThrowStmt t: t.Value = RewriteExprCaptures(t.Value, lam); break;
            case TryStmt t2:
                RewriteCaptures(t2.Body, lam);
                foreach (var cc in t2.Catches) RewriteCaptures(cc.Body, lam);
                RewriteCaptures(t2.Finally, lam);
                break;
            case SwitchStmt sw:
                sw.Subject = RewriteExprCaptures(sw.Subject, lam);
                for (int i = 0; i < sw.Sections.Count; i++)
                {
                    var (cases, body) = sw.Sections[i];
                    var nc = cases.Select(c2 => RewriteExprCaptures(c2, lam)).ToList();
                    RewriteCaptures(body, lam);
                    sw.Sections[i] = (nc, body);
                }
                break;
        }
    }

    Expr RewriteExprCaptures(Expr e, LambdaExpr lam)
    {
        if (e == null) return null;
        // enclosing `this` references become loads of the captured-this field
        if (e.EnclosingThis)
        {
            MemberExpr ThisLoad()
            {
                var th = new ThisExpr { Span = e.Span, Type = new ClassType(lam.ClosureSym) };
                return new MemberExpr { Span = e.Span, Target = th, Name = lam.ThisField.Name, Field = lam.ThisField, Type = lam.ThisField.Type };
            }
            switch (e)
            {
                case ThisExpr:
                    return ThisLoad();
                case NameExpr nc when nc.CallSym != null:
                {
                    var load = ThisLoad();
                    for (int i = 0; i < nc.CallArgs.Count; i++) nc.CallArgs[i] = RewriteExprCaptures(nc.CallArgs[i], lam);
                    return new MemberExpr { Span = nc.Span, Target = load, Name = nc.CallSym.Name, Method = nc.CallSym, CallArgs = nc.CallArgs, Call = true, Type = nc.Type };
                }
                case NameExpr nf when nf.Fld != null:
                    return new MemberExpr { Span = nf.Span, Target = ThisLoad(), Name = nf.Fld.Name, Field = nf.Fld, Type = nf.Type, IsLValue = true };
                case NameExpr np when np.PropSym2 != null:
                    return new MemberExpr { Span = np.Span, Target = ThisLoad(), Name = np.PropSym2.Name, PropAccess = np.PropSym2, Type = np.Type };
                case MemberExpr mret:
                    mret.Target = RewriteExprCaptures(mret.Target, lam);
                    return mret;
            }
        }
        switch (e)
        {
            case NameExpr n when n.Lcl != null:
            {
                var (loc, fld) = lam.Captures.FirstOrDefault(c2 => c2.local == n.Lcl);
                if (fld == null) return e;
                var th = new ThisExpr { Span = n.Span, Type = new ClassType(lam.ClosureSym) };
                return new MemberExpr { Span = n.Span, Target = th, Name = fld.Name, Field = fld, Type = fld.Type, IsLValue = true };
            }
            case NameExpr plain:
                if (plain.CallArgs != null) for (int i = 0; i < plain.CallArgs.Count; i++) plain.CallArgs[i] = RewriteExprCaptures(plain.CallArgs[i], lam);
                return plain;
            case MemberExpr m:
                m.Target = RewriteExprCaptures(m.Target, lam);
                if (m.CallArgs != null) for (int i = 0; i < m.CallArgs.Count; i++) m.CallArgs[i] = RewriteExprCaptures(m.CallArgs[i], lam);
                return m;
            case IndexExpr i:
                i.Target = RewriteExprCaptures(i.Target, lam); i.Index = RewriteExprCaptures(i.Index, lam); return i;
            case NewExpr nw:
                if (nw.Args != null) for (int i = 0; i < nw.Args.Count; i++) nw.Args[i] = RewriteExprCaptures(nw.Args[i], lam);
                nw.ArraySize = RewriteExprCaptures(nw.ArraySize, lam);
                if (nw.ArrayInit != null) for (int i = 0; i < nw.ArrayInit.Count; i++) nw.ArrayInit[i] = RewriteExprCaptures(nw.ArrayInit[i], lam);
                return nw;
            case CastExpr c: c.Inner = RewriteExprCaptures(c.Inner, lam); return c;
            case IsExpr i2: i2.Inner = RewriteExprCaptures(i2.Inner, lam); return i2;
            case AsExpr a: a.Inner = RewriteExprCaptures(a.Inner, lam); return a;
            case UnaryExpr u: u.Operand = RewriteExprCaptures(u.Operand, lam); return u;
            case IncDecExpr i3: i3.Operand = RewriteExprCaptures(i3.Operand, lam); return i3;
            case BinaryExpr b: b.Left = RewriteExprCaptures(b.Left, lam); b.Right = RewriteExprCaptures(b.Right, lam); return b;
            case LogicalExpr lg: lg.Left = RewriteExprCaptures(lg.Left, lam); lg.Right = RewriteExprCaptures(lg.Right, lam); return lg;
            case AssignExpr a2: a2.Target = RewriteExprCaptures(a2.Target, lam); a2.Value = RewriteExprCaptures(a2.Value, lam); return a2;
            case TernaryExpr t: t.Cond = RewriteExprCaptures(t.Cond, lam); t.Then = RewriteExprCaptures(t.Then, lam); t.Else = RewriteExprCaptures(t.Else, lam); return t;
            case InterpExpr i4:
                for (int i = 0; i < i4.Parts.Count; i++)
                {
                    var (txt, hole) = i4.Parts[i];
                    i4.Parts[i] = (txt, hole == null ? null : RewriteExprCaptures(hole, lam));
                }
                return i4;
            case RefArgExpr r: r.Inner = RewriteExprCaptures(r.Inner, lam); return r;
            case BoxExpr bx: bx.Inner = RewriteExprCaptures(bx.Inner, lam); return bx;
            case UnboxExpr ux: ux.Inner = RewriteExprCaptures(ux.Inner, lam); return ux;
            case StrOfExpr so: so.Inner = RewriteExprCaptures(so.Inner, lam); return so;
            case AwaitExpr aw: aw.Inner = RewriteExprCaptures(aw.Inner, lam); return aw;
            default: return e;
        }
    }

    // `await expr`: expr must be a Task<R> instantiation. Lowered to a plain
    // GetResult() call so codegen needs no new evaluation rules (v1 tasks are
    // eager — the awaited task is always already completed).
    Expr BindAwaitImpl(AwaitExpr aw)
    {
        if (curMethod == null || !curMethod.IsAsync)
        {
            Error("'await' is only valid inside an async method", aw.Span);
            aw.Type = ErrorType.Inst;
            return aw;
        }
        aw.Inner = Bind(aw.Inner);
        if (aw.Inner.Type is ClassType ct && ct.Sym != null && ct.Sym.IsTaskType && IsTaskOfR(ct.Sym))
        {
            var getResult = ct.Sym.Methods.FirstOrDefault(m => m.Name == "GetResult" && !m.IsStatic);
            if (getResult != null)
            {
                return new MemberExpr
                {
                    Span = aw.Span, Target = aw.Inner, Name = "GetResult",
                    Method = getResult, Call = true, CallArgs = new List<Expr>(),
                    Type = getResult.RetType,
                };
            }
        }
        else if (aw.Inner.Type is ClassType vt && vt.Sym != null && vt.Sym.IsTaskType)
        {
            Error("'await' on a plain Task is unnecessary in Sable v1 — async Task methods already ran to completion; call them directly", aw.Span);
            aw.Type = ErrorType.Inst;
            return aw;
        }
        Error($"'await' needs a System.Task<R> value, got '{aw.Inner.Type?.Name ?? "void"}'", aw.Span);
        aw.Type = ErrorType.Inst;
        return aw;
    }
}
