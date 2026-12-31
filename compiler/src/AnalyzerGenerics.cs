namespace Sablec;

// ---------------------------------------------------------------------------
// Analyzer part 6: generics via monomorphization.
//
// `class Stack<T> { ... }` is a TEMPLATE: it is never bound or emitted on its
// own. Every distinct `Stack<int>` used in a program produces one CLONED class
// (mangled `Stack$int`) whose member types are substituted, whose body is
// bound fresh, and which flows through layout/codegen like any hand-written
// class. Generic methods (`static T Max<T>(T a, T b)`) are instantiated the
// same way into a hidden static holder class.
//
// Instantiations discovered while binding user code are queued and their
// bodies are type-checked AFTER the main pass (binding a body may itself
// discover more instantiations, so the queue drains transitively).
// ---------------------------------------------------------------------------

// open type parameter used while substituting (never escapes into codegen)
public sealed class TypeParamType : SType
{
    public string Param;
    public TypeParamType(string p) { Param = p; }
    public override string Name => Param;
    public override bool IsNumeric => false;
    public override bool IsRef => true;
}

public partial class ClassSymbol
{
    public bool IsGenericTemplate;                       // open generic: never bound/emitted
    public ClassDecl GenericDecl;                        // template declaration (for cloning)
}

public partial class Analyzer
{
    readonly Dictionary<string, ClassSymbol> instantiated = new();          // mangled -> clone
    readonly Dictionary<string, MethodSymbol> instantiatedMethods = new();  // mangled -> clone
    readonly List<ClassDecl> pendingClones = new();
    ClassSymbol genericHolder;                           // hidden owner for instantiated generic methods

    // ---------------- naming ----------------
    static string TypeMangle(SType t) => t switch
    {
        PrimType p => p.Name,
        ClassType c => c.Sym.QualifiedName,
        ArrayType a => TypeMangle(a.Elem) + "[]",
        _ => "object",
    };

    string InstantiateKey(ClassSymbol g, SType[] args) => g.QualifiedName + "$" + string.Join("$", args.Select(TypeMangle));
    string MethodKey(MethodSymbol g, SType[] args) => g.Owner.QualifiedName + "." + g.Name + "$" + string.Join("$", args.Select(TypeMangle));

    // ---------------- class instantiation ----------------
    ClassSymbol InstantiateClass(ClassSymbol generic, SType[] args, Span s)
    {
        string key = InstantiateKey(generic, args);
        if (instantiated.TryGetValue(key, out var existing)) return existing;

        var clone = new ClassSymbol
        {
            Name = generic.Name + "$" + string.Join("$", args.Select(TypeMangle)),
            QualifiedName = key,
            File = generic.File,
            Namespace = generic.Namespace,
            IsStruct = generic.IsStruct,
            IsAbstract = generic.IsAbstract,
            IsSealed = generic.IsSealed,
            IsStaticClass = generic.IsStaticClass,
            IsTaskType = generic.IsTaskType,
        };
        instantiated[key] = clone;                        // register BEFORE binding (recursive refs)
        classes[key] = clone;
        if (!bySimpleName.TryGetValue(clone.Name, out var lst)) bySimpleName[clone.Name] = lst = new List<ClassSymbol>();
        lst.Add(clone);

        var cd = generic.GenericDecl;
        var sub = new Dictionary<string, SType>();
        for (int i = 0; i < generic.TypeParams.Count && i < args.Length; i++) sub[generic.TypeParams[i]] = args[i];
        var cloneDecl = CloneClassDecl(cd, sub, clone);
        clone.GenericDecl = null;
        Ordered.Add(clone);                               // laid out + emitted
        // collect member symbols NOW (types only): user code being bound in the
        // current pass must already see the clone's methods/fields/properties
        SetBindingContext(cloneDecl);
        CollectMembersFor(cloneDecl);
        SlotsForClass(clone);                             // vtable slots for instantiated virtuals
        pendingClones.Add(cloneDecl);                     // bodies checked after the main pass
        return clone;
    }

    // ---------------- generic methods ----------------
    ClassSymbol Holder
    {
        get
        {
            if (genericHolder == null)
            {
                genericHolder = new ClassSymbol { Name = "$generics", QualifiedName = "$generics", IsStaticClass = true, File = "<generics>" };
                classes["$generics"] = genericHolder;
                Ordered.Add(genericHolder);
            }
            return genericHolder;
        }
    }

    // Try to bind type arguments for a generic method from the call's argument
    // types. Returns null when inference fails.
    SType[] InferTypeArgs(MethodSymbol g, List<Expr> args)
    {
        var map = new Dictionary<string, SType>();
        for (int i = 0; i < g.Params.Count && i < args.Count; i++)
        {
            var pt = g.Params[i].Sym.Type;
            var at = args[i].Type;
            if (at == null || at is ErrorType) return null;
            if (!Unify(pt, at, map)) return null;
        }
        var result = new SType[g.TypeParams.Count];
        for (int i = 0; i < g.TypeParams.Count; i++)
        {
            if (!map.TryGetValue(g.TypeParams[i], out var t)) return null;   // unconstrained param: cannot infer
            result[i] = t;
        }
        return result;
    }

    bool Unify(SType formal, SType actual, Dictionary<string, SType> map)
    {
        if (formal is TypeParamType tp)
        {
            if (actual is TypeParamType) return true;
            if (map.TryGetValue(tp.Param, out var prev))
                return TypeEquals(prev, actual) || ScoreUpcast(prev, actual);
            map[tp.Param] = actual;
            return true;
        }
        if (TypeEquals(formal, actual)) return true;
        if (formal is ArrayType fa && actual is ArrayType aa) return Unify(fa.Elem, aa.Elem, map);
        if (formal is ClassType fc && actual is ClassType ac && fc.Sym == ac.Sym) return true;
        return false;
    }

    static bool ScoreUpcast(SType from, SType to)
    {
        if (from is ClassType fc && to is ClassType tc && fc.Sym.DerivesFrom(tc.Sym)) return true;
        if (from is ClassType fc2 && to is ClassType tc2 && fc2.Sym.Implements(tc2.Sym)) return true;
        return false;
    }

    // Instantiate a generic method with concrete type arguments.
    MethodSymbol InstantiateMethod(MethodSymbol generic, SType[] args, Span s)
    {
        string key = MethodKey(generic, args);
        if (instantiatedMethods.TryGetValue(key, out var existing)) return existing;

        var sub = new Dictionary<string, SType>();
        for (int i = 0; i < generic.TypeParams.Count && i < args.Length; i++) sub[generic.TypeParams[i]] = args[i];

        var md = CloneMethodDecl(generic.Decl, sub);

        var clone = new MethodSymbol
        {
            Name = generic.Name + "$" + string.Join("$", args.Select(TypeMangle)),
            QualifiedName = "$generics." + generic.Owner.QualifiedName + "." + generic.Name + "$" + string.Join("$", args.Select(TypeMangle)),
            IsStatic = true,
            Decl = md,
            GenericOrigin = generic.Owner,
            IsAsync = generic.IsAsync,
        };
        instantiatedMethods[key] = clone;
        md.Sym = clone;
        // resolve signature
        clone.RetType = ResolveTypeRef(md.RetType);
        // same async normalization as CollectMethod: `async Task` acts as void
        if (clone.IsAsync && clone.RetType is ClassType art && art.Sym != null && art.Sym.IsTaskType && !IsTaskOfR(art.Sym))
            clone.RetType = TVoid;
        foreach (var p in md.Params)
        {
            p.Sym = new LocalSymbol { Name = p.Name, Type = ResolveTypeRef(p.Type), Span = p.Span, IsParam = true, IsRefParam = p.RefKind > 0 };
            clone.Params.Add(p);
        }
        pendingClones.Add(WrapMethodForCheck(clone, generic.Owner));
        return clone;
    }

    // generic methods are type-checked via a shim ClassDecl holding just the method
    ClassDecl WrapMethodForCheck(MethodSymbol clone, ClassSymbol originOwner)
    {
        var cd = new ClassDecl
        {
            Name = "$generics",
            Namespace = "",
            File = clone.Decl?.Span.File ?? "<generics>",
            IsStaticClass = true,
        };
        cd.Methods.Add(clone.Decl);
        var sym = new ClassSymbol { Name = "$generics$", QualifiedName = "$generics$" + clone.Name, IsStaticClass = true, File = cd.File, IsGenericTemplate = false, Base = ObjectClass };
        cd.Sym = sym;
        clone.Owner = sym;                                // owner is the shim, not the shared holder
        classes[sym.QualifiedName] = sym;
        Ordered.Add(sym);                                 // emitted (its one method)
        sym.Methods.Add(clone);
        return cd;
    }

    // ---------------- type substitution ----------------
    SType SubstType(SType t, Dictionary<string, SType> sub)
    {
        if (t is TypeParamType tp && sub.TryGetValue(tp.Param, out var r)) return r;
        if (t is ArrayType a) return new ArrayType(SubstType(a.Elem, sub));
        return t;
    }

    TypeRef CloneTypeRef(TypeRef t, Dictionary<string, SType> sub)
    {
        var c = new TypeRef { Span = t.Span, ArrayDepth = t.ArrayDepth };
        if (t.Name != null && sub.TryGetValue(t.Name, out var arg) && t.TypeArgs == null)
        {
            // the name IS a type parameter: bake the substituted type (keep
            // array depth by wrapping)
            SType st = arg;
            for (int i = 0; i < t.ArrayDepth; i++) st = new ArrayType(st);
            c.Name = TypeMangle(arg);
            c.Resolved = st;
            return c;
        }
        c.Name = t.Name;
        if (t.TypeArgs != null)
        {
            c.TypeArgs = t.TypeArgs.Select(a => CloneTypeRef(a, sub)).ToList();
            // bake the instantiation now
            if (FindClass(c.Name) is ClassSymbol g && g.TypeParams != null && g.TypeParams.Count == c.TypeArgs.Count)
            {
                var args = c.TypeArgs.Select(a => ResolveCloneTypeRef(a)).ToArray();
                var inst = InstantiateClass(g, args, t.Span);
                SType st = new ClassType(inst);
                for (int i = 0; i < t.ArrayDepth; i++) st = new ArrayType(st);
                c.Resolved = st;
            }
        }
        return c;
    }

    // resolve a cloned TypeRef to an SType (for computing instantiation args)
    SType ResolveCloneTypeRef(TypeRef t)
    {
        if (t.Resolved != null) return t.Resolved;
        var st = ResolveTypeRef(t);
        return st;
    }

    // ---------------- declaration cloning ----------------
    ClassDecl CloneClassDecl(ClassDecl cd, Dictionary<string, SType> sub, ClassSymbol sym)
    {
        var c = new ClassDecl
        {
            Name = sym.Name,
            BaseName = cd.BaseName,
            Modifiers = cd.Modifiers, Mods = cd.Mods,
            IsInterface = cd.IsInterface, IsEnum = cd.IsEnum, IsStruct = cd.IsStruct,
            IsStaticClass = cd.IsStaticClass,
            File = cd.File, Namespace = cd.Namespace,
            Span = cd.Span,
        };
        c.Sym = sym;
        sym.Base = sym.IsStruct || sym.IsInterface ? null : ObjectClass;
        // resolve the template's base class for the clone (Task<R> : Task ...)
        if (cd.BaseName != null)
        {
            var savedNs = curNs; var savedFile = curFile; var savedUsings = curUsings;
            curNs = cd.Namespace ?? ""; curFile = cd.File ?? "";
            curUsings = comp.UsingsByFile.TryGetValue(curFile, out var bu) ? bu : new List<string>();
            var baseSym = cd.BaseName.Contains('.') && classes.TryGetValue(cd.BaseName, out var b2) ? b2 : FindClass(cd.BaseName);
            curNs = savedNs; curFile = savedFile; curUsings = savedUsings;
            if (baseSym != null && !baseSym.IsInterface && !baseSym.IsEnum && !baseSym.IsStruct && !baseSym.IsGenericTemplate)
                sym.Base = baseSym;
            else if (baseSym != null)
                Error($"generic type '{cd.Name}' can only inherit from a plain class", cd.Span);
        }
        foreach (var f in cd.Fields) c.Fields.Add(CloneField(f, sub));
        foreach (var m in cd.Ctors) c.Ctors.Add((CtorDecl)CloneMethodDecl(m, sub));
        foreach (var m in cd.Methods) c.Methods.Add(CloneMethodDecl(m, sub));
        foreach (var p in cd.Properties) c.Properties.Add(CloneProperty(p, sub));
        foreach (var o in cd.Operators) c.Operators.Add((OperatorDecl)CloneMethodDecl(o, sub));
        return c;
    }

    FieldDecl CloneField(FieldDecl f, Dictionary<string, SType> sub)
    {
        return new FieldDecl
        {
            Name = f.Name, Type = CloneTypeRef(f.Type, sub),
            Modifiers = f.Modifiers, Mods = f.Mods, Span = f.Span,
            Init = CloneExpr(f.Init, sub),
        };
    }

    MethodDecl CloneMethodDecl(MethodDecl m, Dictionary<string, SType> sub)
    {
        MethodDecl c = m.IsCtor ? new CtorDecl() : (m is OperatorDecl ? new OperatorDecl { OpName = ((OperatorDecl)m).OpName } : new MethodDecl());
        c.Name = m.Name;
        c.RetType = m.IsCtor ? new TypeRef { Name = "void", Span = m.RetType?.Span ?? default } : CloneTypeRef(m.RetType, sub);
        c.Modifiers = m.Modifiers; c.Mods = m.Mods; c.Span = m.Span;
        c.IsCtor = m.IsCtor;
        c.BaseCall = m.BaseCall == null ? null : new TypeRef { Name = m.BaseCall.Name, Span = m.BaseCall.Span };
        c.Body = m.Body == null ? null : CloneBlock(m.Body, sub);
        c.ExprBody = CloneExpr(m.ExprBody, sub);
        foreach (var p in m.Params)
            c.Params.Add(new Param
            {
                Name = p.Name, Type = CloneTypeRef(p.Type, sub), Span = p.Span, RefKind = p.RefKind
            });
        if (m.BaseArgs != null) c.BaseArgs = m.BaseArgs.Select(a => CloneExpr(a, sub)).ToList();
        return c;
    }

    PropertyDecl CloneProperty(PropertyDecl p, Dictionary<string, SType> sub)
    {
        var c = new PropertyDecl
        {
            Name = p.Name, Type = CloneTypeRef(p.Type, sub),
            Modifiers = p.Modifiers, Mods = p.Mods, Span = p.Span,
            HasGet = p.HasGet, HasSet = p.HasSet, AutoGet = p.AutoGet, AutoSet = p.AutoSet,
            GetExpr = CloneExpr(p.GetExpr, sub),
            GetBody = p.GetBody == null ? null : CloneBlock(p.GetBody, sub),
            SetBody = p.SetBody == null ? null : CloneBlock(p.SetBody, sub),
        };
        if (p.AsIndexer != null)
        {
            c.AsIndexer = new IndexerDecl();
            foreach (var ip in p.AsIndexer.Params)
                c.AsIndexer.Params.Add(new Param { Name = ip.Name, Type = CloneTypeRef(ip.Type, sub), Span = ip.Span });
        }
        return c;
    }

    // ---------------- statement cloning ----------------
    Block CloneBlock(Block b, Dictionary<string, SType> sub)
    {
        if (b == null) return null;
        var c = new Block { Span = b.Span };
        foreach (var s in b.Stmts) c.Stmts.Add(CloneStmt(s, sub));
        return c;
    }

    Stmt CloneStmt(Stmt s, Dictionary<string, SType> sub) => s switch
    {
        null => null,
        Block b => CloneBlock(b, sub),
        VarStmt v => new VarStmt
        {
            Span = v.Span,
            DeclType = v.DeclType == null ? null : CloneTypeRef(v.DeclType, sub),
            Vars = v.Vars.Select(x => (x.name, x.span, CloneExpr(x.init, sub))).ToList(),
        },
        ExprStmt e => new ExprStmt { Span = e.Span, Expr = CloneExpr(e.Expr, sub) },
        IfStmt i => new IfStmt { Span = i.Span, Cond = CloneExpr(i.Cond, sub), Then = CloneStmt(i.Then, sub), Else = CloneStmt(i.Else, sub) },
        WhileStmt w => new WhileStmt { Span = w.Span, Cond = CloneExpr(w.Cond, sub), Body = CloneStmt(w.Body, sub) },
        DoWhileStmt d => new DoWhileStmt { Span = d.Span, Cond = CloneExpr(d.Cond, sub), Body = CloneStmt(d.Body, sub) },
        ForStmt f => new ForStmt { Span = f.Span, Init = CloneStmt(f.Init, sub), Cond = CloneExpr(f.Cond, sub), Step = CloneExpr(f.Step, sub), Body = CloneStmt(f.Body, sub) },
        ForeachStmt fe => new ForeachStmt
        {
            Span = fe.Span, VarName = fe.VarName,
            VarType = fe.VarType == null ? null : CloneTypeRef(fe.VarType, sub),
            Sequence = CloneExpr(fe.Sequence, sub), Body = CloneStmt(fe.Body, sub),
        },
        ReturnStmt r => new ReturnStmt { Span = r.Span, Value = CloneExpr(r.Value, sub) },
        BreakStmt b2 => new BreakStmt { Span = b2.Span },
        ContinueStmt c2 => new ContinueStmt { Span = c2.Span },
        ThrowStmt t => new ThrowStmt { Span = t.Span, Value = CloneExpr(t.Value, sub), Rethrow = t.Rethrow },
        TryStmt t2 => new TryStmt
        {
            Span = t2.Span,
            Body = CloneBlock(t2.Body, sub),
            Finally = CloneBlock(t2.Finally, sub),
            Catches = t2.Catches.Select(cc => new CatchClause
            {
                VarName = cc.VarName,
                Type = cc.Type == null ? null : CloneTypeRef(cc.Type, sub),
                Body = CloneBlock(cc.Body, sub),
            }).ToList(),
        },
        SwitchStmt sw => new SwitchStmt
        {
            Span = sw.Span,
            Subject = CloneExpr(sw.Subject, sub),
            HasDefault = sw.HasDefault,
            Sections = sw.Sections.Select(sec => (sec.Cases.Select(cc2 => CloneExpr(cc2, sub)).ToList(), CloneBlock(sec.Body, sub))).ToList(),
        },
        _ => throw new Exception("generics: cannot clone stmt " + s.GetType().Name),
    };

    // ---------------- expression cloning ----------------
    Expr CloneExpr(Expr e, Dictionary<string, SType> sub) => e switch
    {
        null => null,
        LitExpr l => new LitExpr { Span = l.Span, IntVal = l.IntVal, DblVal = l.DblVal, BoolVal = l.BoolVal, CharVal = l.CharVal, StrVal = l.StrVal, LitKind = l.LitKind, Type = l.Type },
        ParenExpr p => new ParenExpr { Span = p.Span, Inner = CloneExpr(p.Inner, sub) },
        ThisExpr t2 => new ThisExpr { Span = t2.Span },
        NameExpr n => new NameExpr { Span = n.Span, Name = n.Name, Call = n.Call, CallArgs = n.CallArgs?.Select(a => CloneExpr(a, sub)).ToList(), IsBaseRef = n.IsBaseRef },
        MemberExpr m => new MemberExpr
        {
            Span = m.Span, Target = CloneExpr(m.Target, sub), Name = m.Name, Call = m.Call,
            CallArgs = m.CallArgs?.Select(a => CloneExpr(a, sub)).ToList(),
        },
        IndexExpr i => new IndexExpr { Span = i.Span, Target = CloneExpr(i.Target, sub), Index = CloneExpr(i.Index, sub) },
        NewExpr nw => CloneNew(nw, sub),
        CastExpr c => new CastExpr
        {
            Span = c.Span, Inner = CloneExpr(c.Inner, sub), IsCast = c.IsCast,
            CastTypeName = c.CastTypeName, CastArrayDepth = c.CastArrayDepth,
            CastTypeArgs = c.CastTypeArgs?.Select(a => CloneTypeRef(a, sub)).ToList(),
        },
        IsExpr isE => new IsExpr { Span = isE.Span, Inner = CloneExpr(isE.Inner, sub), IsNullTest = isE.IsNullTest, TestTypeName = isE.TestTypeName },
        AsExpr asE => new AsExpr { Span = asE.Span, Inner = CloneExpr(asE.Inner, sub), AsTypeName = asE.AsTypeName },
        UnaryExpr u => new UnaryExpr { Span = u.Span, Op = u.Op, Operand = CloneExpr(u.Operand, sub) },
        IncDecExpr i2 => new IncDecExpr { Span = i2.Span, Op = i2.Op, Operand = CloneExpr(i2.Operand, sub), Prefix = i2.Prefix },
        BinaryExpr b => new BinaryExpr { Span = b.Span, Op = b.Op, Left = CloneExpr(b.Left, sub), Right = CloneExpr(b.Right, sub) },
        LogicalExpr lg => new LogicalExpr { Span = lg.Span, IsAnd = lg.IsAnd, Left = CloneExpr(lg.Left, sub), Right = CloneExpr(lg.Right, sub) },
        AssignExpr a => new AssignExpr { Span = a.Span, Target = CloneExpr(a.Target, sub), Value = CloneExpr(a.Value, sub), CompoundOp = a.CompoundOp },
        TernaryExpr t3 => new TernaryExpr { Span = t3.Span, Cond = CloneExpr(t3.Cond, sub), Then = CloneExpr(t3.Then, sub), Else = CloneExpr(t3.Else, sub) },
        InterpExpr i3 => new InterpExpr
        {
            Span = i3.Span, WasSingleHole = i3.WasSingleHole,
            Parts = i3.Parts.Select(p2 => (p2.text, p2.hole == null ? null : CloneExpr(p2.hole, sub))).ToList(),
        },
        RefArgExpr r => new RefArgExpr { Span = r.Span, Inner = CloneExpr(r.Inner, sub), Kind = r.Kind },
        LambdaExpr lam => new LambdaExpr
        {
            Span = lam.Span,
            Params = lam.Params.Select(p => new Param { Name = p.Name, Type = p.Type == null ? null : CloneTypeRef(p.Type, sub), Span = p.Span }).ToList(),
            Body = lam.Body == null ? null : CloneBlock(lam.Body, sub),
            ExprBody = CloneExpr(lam.ExprBody, sub),
        },
        AwaitExpr aw => new AwaitExpr { Span = aw.Span, Inner = CloneExpr(aw.Inner, sub) },
        _ => throw new Exception("generics: cannot clone expr " + e.GetType().Name),
    };

    NewExpr CloneNew(NewExpr nw, Dictionary<string, SType> sub)
    {
        var c = new NewExpr
        {
            Span = nw.Span,
            TypeName = nw.TypeName,
            ArrayDepth = nw.ArrayDepth,
            Args = nw.Args?.Select(a => CloneExpr(a, sub)).ToList(),
            ArraySize = CloneExpr(nw.ArraySize, sub),
            ArrayInit = nw.ArrayInit?.Select(a => CloneExpr(a, sub)).ToList(),
            ResolvedRef = nw.ResolvedRef == null ? null : CloneTypeRef(nw.ResolvedRef, sub),
        };
        if (c.TypeName != null && sub.TryGetValue(c.TypeName, out var arg))
            c.TypeName = TypeMangle(arg);
        return c;
    }

    // ---------------- deferred drain ----------------
    void DrainInstantiations()
    {
        int guard = 0;
        while (pendingClones.Count > 0)
        {
            if (++guard > 512) throw new Exception("generic instantiation limit exceeded (recursive expansion?)");
            var cd = pendingClones[0];
            pendingClones.RemoveAt(0);
            SetBindingContext(cd);
            CheckClassBody(cd);
            TypeCheckClass(cd);
        }
    }
}
