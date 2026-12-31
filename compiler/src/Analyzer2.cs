namespace Sablec;

// ---------------------------------------------------------------------------
// Analyzer part 2: enum synthesis, class-level structural checks, type
// utilities, conversions and overload resolution.
// ---------------------------------------------------------------------------

public sealed partial class EnumConstDecl { public int Ordinal; public MethodSymbol Ctor; }

public partial class MethodSymbol
{
    public int EnumBuiltin;   // 1=name 2=ordinal 3=compareTo 4=values 5=valueOf
}

public partial class Analyzer
{
    // =====================================================================
    // Enum constants: per-constant classes, static fields, builtin methods
    // =====================================================================
    void BindEnumConstants()
    {
        foreach (var sym in classes.Values.Where(c => c.IsEnum).ToList())
        {
            var cd = comp.Classes.First(c => c.Sym == sym);
            int ordinal = 0;
            foreach (var ec in cd.EnumConsts)
            {
                ec.Ordinal = ordinal++;
                ClassSymbol constClass = sym;
                if (ec.Body != null && ec.Body.Count > 0)
                {
                    string cn = Analyzer.Qualify(sym.Namespace, sym.Name + "$" + ec.Name);
                    constClass = new ClassSymbol { Name = sym.Name + "$" + ec.Name, QualifiedName = cn, Namespace = sym.Namespace, Base = sym, File = sym.File };
                    classes[cn] = constClass;
                    Ordered.Add(constClass);
                    foreach (var md in ec.Body) CollectMethod(constClass, md);
                    ec.ConstantClass = constClass;
                }
                var fs = new FieldSymbol
                {
                    Name = ec.Name, Type = new ClassType(sym), Owner = sym, IsStatic = true, IsReadonly = true,
                    IsEnumInternal = true, Decl = null,
                };
                sym.StaticFields.Add(fs);
                sym.Fields.Add(fs);
                ec.Sym = fs;
            }

            // user ctor must exist for constant args (checked per constant below)

            // instance state: ordinal + name (compiler-managed fields)
            var ordField = new FieldSymbol { Name = "__ordinal", Type = TInt, Owner = sym, IsEnumInternal = true };
            var nameField = new FieldSymbol { Name = "__name", Type = TString, Owner = sym, IsEnumInternal = true };
            sym.Fields.Add(ordField);
            sym.Fields.Add(nameField);
            sym.EnumOrdinalField = ordField;
            sym.EnumNameField = nameField;

            // built-in methods (bodies are codegen-direct; EnumBuiltin marks them)
            var nameM = new MethodSymbol { Name = "name", Owner = sym, RetType = TString, EnumBuiltin = 1, IsSynthesized = true };
            var ordM = new MethodSymbol { Name = "ordinal", Owner = sym, RetType = TInt, EnumBuiltin = 2, IsSynthesized = true };
            var cmpM = new MethodSymbol
            {
                Name = "compareTo", Owner = sym, RetType = TInt, EnumBuiltin = 3, IsSynthesized = true,
                Params = { new Param { Name = "other", Type = new TypeRef { Name = sym.Name }, Span = default } },
            };
            cmpM.Params[0].Sym = new LocalSymbol { Name = "other", Type = new ClassType(sym), IsParam = true };
            var valuesM = new MethodSymbol { Name = "values", Owner = sym, RetType = new ArrayType(new ClassType(sym)), EnumBuiltin = 4, IsStatic = true, IsSynthesized = true };
            var valueOfM = new MethodSymbol
            {
                Name = "valueOf", Owner = sym, RetType = new ClassType(sym), EnumBuiltin = 5, IsStatic = true, IsSynthesized = true,
                Params = { new Param { Name = "name", Type = new TypeRef { Name = "string" }, Span = default } },
            };
            valueOfM.Params[0].Sym = new LocalSymbol { Name = "name", Type = TString, IsParam = true };
            sym.Methods.AddRange(new[] { nameM, ordM, cmpM, valuesM, valueOfM });

            // static cache field for values()
            var cache = new FieldSymbol { Name = "__values", Type = new ArrayType(new ClassType(sym)), Owner = sym, IsStatic = true, IsEnumInternal = true };
            sym.StaticFields.Add(cache);
            sym.EnumValuesField = cache;

            // check constant ctor args + abstract coverage
            foreach (var ec in cd.EnumConsts)
            {
                var ctor = FindEnumCtor(sym, ec.Args, ec);
                if (ctor == null && ec.Args.Count > 0)
                    Error($"enum '{sym.Name}': no constructor matches the {ec.Args.Count} argument(s) of constant '{ec.Name}'", ec.Span);
                ec.Ctor = ctor;
                // abstract methods must be implemented by every constant
                foreach (var am in sym.Methods.Where(m => m.IsAbstract && !m.IsStatic))
                {
                    var impl = FindImplementation(ec.ConstantClass ?? sym, am.Name, am.Params.Count);
                    if (impl == null)
                        Error($"enum constant '{sym.Name}.{ec.Name}' must implement abstract method '{am.Name}'", ec.Span);
                }
            }
            // constant names must be unique
            var names = new HashSet<string>();
            foreach (var ec in cd.EnumConsts)
                if (!names.Add(ec.Name)) Error($"duplicate enum constant '{ec.Name}'", ec.Span);
        }
    }

    MethodSymbol FindEnumCtor(ClassSymbol sym, List<Expr> args, EnumConstDecl ec)
    {
        // Args are not typed yet at this stage; resolve lazily during TypeCheckClass
        // against symbol names only for arity, then re-check types during body check.
        var candidates = sym.Methods.Where(m => m.IsCtor && m.Params.Count == args.Count).ToList();
        if (candidates.Count == 0) return null;
        return candidates[0]; // arity match; type check deferred
    }

    static MethodSymbol FindImplementation(ClassSymbol start, string name, int arity)
    {
        for (var s = start; s != null; s = s.Base)
        {
            var m = s.Methods.FirstOrDefault(q => !q.IsStatic && !q.IsCtor && q.Name == name && q.Params.Count == arity && q.BodyOrExprPresent() && !q.IsAbstract);
            if (m != null) return m;
        }
        return null;
    }

    void BuildEnumStatics() { /* enum value/array construction is emitted by the codegen's static init */ }

    // =====================================================================
    // Structural checks per class declaration
    // =====================================================================
    void CheckClassBody(ClassDecl cd)
    {
        var sym = cd.Sym;
        if (sym.IsStruct)
        {
            if (sym.IsStaticClass) Error($"struct '{cd.Name}' cannot be static", cd.Span);
            foreach (var m in sym.Methods.Where(m => (m.IsVirtual || m.IsAbstract || m.IsOverride) && !m.IsCtor && !m.IsStatic))
                Error($"struct methods cannot be virtual/abstract/override ('{cd.Name}.{m.Name}')", m.Decl?.Span ?? default);
            foreach (var f in sym.Fields.Where(f => f.IsStatic && !f.IsConst))
                Error($"static fields of struct type are not supported yet ('{cd.Name}.{f.Name}')", f.Decl?.Span ?? default);
            foreach (var m in sym.Methods.Where(m => m.IsStatic && m.IsCtor))
                Error($"struct '{cd.Name}' cannot have a static constructor", m.Decl?.Span ?? default);
        }
        if (sym.IsStaticClass)
        {
            if (sym.Base != ObjectClass) Error($"static class '{cd.Name}' cannot have a base class", cd.Span);
            if (sym.IsSealed) Error($"static class '{cd.Name}' cannot be sealed (it already is)", cd.Span);
            foreach (var f in sym.Fields.Where(f => !f.IsStatic))
                Error($"static class '{cd.Name}' cannot contain instance members ('{f.Name}')", f.Decl?.Span ?? default);
            foreach (var p in sym.Props)
                if (!p.Getter.IsSynthesizedStatic() && !p.Setter.IsSynthesizedStatic())
                    Error($"static class '{cd.Name}' cannot contain instance properties ('{p.Name}')", default);
            foreach (var c in sym.Methods.Where(m => m.IsCtor && !m.IsStatic))
                Error($"static class '{cd.Name}' cannot have instance constructors", c.Decl?.Span ?? default);
            foreach (var m in sym.Methods.Where(m => !m.IsStatic && !m.IsCtor && m.EnumBuiltin == 0))
                Error($"static class '{cd.Name}' cannot contain instance methods ('{m.Name}')", m.Decl?.Span ?? default);
        }
        if (sym.IsInterface)
        {
            foreach (var f in sym.Fields.Where(f => !f.IsStatic))
                Error($"interface '{cd.Name}' cannot declare instance fields", f.Decl?.Span ?? default);
            foreach (var c in sym.Methods.Where(m => m.IsCtor))
                Error($"interface '{cd.Name}' cannot declare constructors", c.Decl?.Span ?? default);
            foreach (var p in sym.Props)
                if (!p.HasGet && !p.HasSet) Error($"interface property '{p.Name}' needs an accessor", default);
        }
        if (sym.IsEnum)
        {
            foreach (var m in sym.Methods.Where(m => m.IsCtor && m.Decl != null && m.Decl.Modifiers.Contains("public")))
                Error("enum constructors are implicitly private; drop the 'public' modifier", m.Decl.Span);
            foreach (var f in sym.Fields.Where(f => !f.IsStatic && !f.IsEnumInternal && f.Name == "__ordinal"))
                Error("enum field name reserved", default);
        }
        // duplicate member names across kinds
        var taken = new HashSet<string>();
        foreach (var f in sym.Fields) if (!taken.Add(f.Name)) Error($"duplicate member '{f.Name}' in '{cd.Name}'", f.Decl?.Span ?? default);
        foreach (var p in sym.Props) if (!taken.Add(p.Name)) Error($"duplicate member '{p.Name}' in '{cd.Name}'", default);
        // ctors of interfaces
        if (sym.IsInterface && sym.Methods.Any(m => m.IsCtor)) Error($"interface '{cd.Name}' cannot declare constructors", default);
        // static ctors: at most one, parameterless, void, no modifiers
        var sctors = sym.Methods.Where(m => m.IsCtor && m.IsStatic).ToList();
        if (sctors.Count > 1) Error($"'{cd.Name}' cannot have more than one static constructor", sctors[1].Decl?.Span ?? default);
        foreach (var sc in sctors)
            if (sc.Params.Count != 0) Error($"static constructor of '{cd.Name}' cannot take parameters", sc.Decl?.Span ?? default);
        // instance ctors of interfaces forbidden (covered), static class ctor ok
    }

    void CheckInterfaceImpls()
    {
        foreach (var sym in classes.Values)
        {
            if (sym.IsInterface || sym.IsAbstract || sym.IsGenericTemplate) continue;
            var ifaces = new List<ClassSymbol>();
            for (var s = sym; s != null; s = s.Base)
                foreach (var i in s.Interfaces)
                    if (!ifaces.Contains(i)) ifaces.Add(i);
            foreach (var iface in ifaces)
            {
                foreach (var im in iface.Methods.Where(m => m.IsInterfaceMethod))
                {
                    var impl = FindImplementation(sym, im.Name, im.Params.Count);
                    if (impl == null)
                        Error($"'{sym.Name}' does not implement interface member '{iface.Name}.{im.Name}(...)'", new Span(sym.File ?? "<stdlib>", 1, 1));
                }
                foreach (var ip in iface.Props)
                {
                    PropSym implP = null;
                    for (var s = sym; s != null && implP == null; s = s.Base)
                        implP = s.Props.FirstOrDefault(x => x.Name == ip.Name);
                    if (implP == null)
                        Error($"'{sym.Name}' does not implement interface property '{iface.Name}.{ip.Name}'", new Span(sym.File ?? "<stdlib>", 1, 1));
                    else
                    {
                        if (ip.HasGet && implP.Getter == null)
                            Error($"'{sym.Name}.{ip.Name}' does not implement the 'get' accessor of '{iface.Name}.{ip.Name}'", new Span(sym.File ?? "<stdlib>", 1, 1));
                        if (ip.HasSet && implP.Setter == null)
                            Error($"'{sym.Name}.{ip.Name}' does not implement the 'set' accessor of '{iface.Name}.{ip.Name}'", new Span(sym.File ?? "<stdlib>", 1, 1));
                    }
                }
            }
        }
    }

    // =====================================================================
    // Types: parsing names into SType
    // =====================================================================
    public SType ResolveTypeRef(TypeRef t)
    {
        if (t.Resolved != null) return t.Resolved;
        SType base0;
        if (Parser.PrimNames.Contains(t.Name) && t.Name != "void") base0 = t.Name switch
        {
            "int" => TInt, "long" => TLong, "bool" => TBool, "double" => TDouble,
            "char" => TChar, "string" => TString, "object" => TObject, _ => ErrorType.Inst,
        };
        else if (t.Name == "void") base0 = TVoid;
        else if (t.IsGeneric && FindClassArity(t.Name, t.TypeArgs.Count) is ClassSymbol gs) base0 = new ClassType(gs);
        else if (classes.TryGetValue(t.Name, out var cs)) base0 = new ClassType(cs);   // already-qualified / mangled name
        else if (FindClass(t.Name, t.Span) is ClassSymbol fc) base0 = new ClassType(fc);
        else
        {
            Error($"unknown type '{t.Name}'", t.Span);
            base0 = ErrorType.Inst;
        }
        // generic instantiation: List<int> -> cloned monomorphized class
        if (t.IsGeneric)
        {
            if (base0 is ClassType gct && gct.Sym.TypeParams != null && gct.Sym.TypeParams.Count > 0)
            {
                if (t.TypeArgs.Count != gct.Sym.TypeParams.Count)
                {
                    Error($"generic type '{t.Name}' takes {gct.Sym.TypeParams.Count} type argument(s), got {t.TypeArgs.Count}", t.Span);
                    base0 = ErrorType.Inst;
                }
                else
                {
                    var args = new SType[t.TypeArgs.Count];
                    for (int i = 0; i < t.TypeArgs.Count; i++) args[i] = ResolveTypeRef(t.TypeArgs[i]);
                    var inst = InstantiateClass(gct.Sym, args, t.Span);
                    base0 = new ClassType(inst);
                }
            }
            else
            {
                Error($"'{t.Name}' is not a generic type", t.Span);
                base0 = ErrorType.Inst;
            }
        }
        else if (base0 is ClassType bct && bct.Sym.IsGenericTemplate)
        {
            Error($"generic type '{t.Name}' needs type arguments (e.g. '{t.Name}<int>')", t.Span);
            base0 = ErrorType.Inst;
        }
        for (int i = 0; i < t.ArrayDepth; i++) base0 = new ArrayType(base0);
        t.Resolved = base0;
        return base0;
    }

    public static bool TypeEquals(SType a, SType b)
    {
        if (a == b) return true;
        if (a is PrimType pa && b is PrimType pb) return pa.Kind == pb.Kind;
        if (a is ClassType ca && b is ClassType cb) return ca.Sym == cb.Sym;
        if (a is ArrayType aa && b is ArrayType ab) return TypeEquals(aa.Elem, ab.Elem);
        // the stdlib String class and the builtin `string` type share one runtime layout
        if (a is ClassType sa && sa.Sym.Name == "String" && b is PrimType sb && sb.Kind == Prim.String) return true;
        if (b is ClassType sc && sc.Sym.Name == "String" && a is PrimType sd && sd.Kind == Prim.String) return true;
        return false;
    }

    // Conversion score: 3 exact, 2 lossless widening, 1 boxing/ref upcast, 0 none.
    public static int ConvScore(SType from, SType to)
    {
        if (from is ErrorType || to is ErrorType) return 3;
        if (TypeEquals(from, to)) return 3;
        // structs never convert to object/string (no boxing)
        if (from is ClassType fcs && fcs.Sym.IsStruct) return 0;
        // `object` is the prim-typed root: every type converts to it (refs as
        // upcasts, prims via boxing). Check BEFORE the numeric prim-prim rules,
        // which would otherwise return 0 for e.g. string -> object.
        if (to is PrimType toObj && toObj.Kind == Prim.Object)
        {
            if (from is PrimType fp && fp.Kind == Prim.Void) return 0;
            return 1;
        }
        if (from is PrimType f && to is PrimType t2)
        {
            if (f.Kind == Prim.Char && (t2.Kind == Prim.Int || t2.Kind == Prim.Long || t2.Kind == Prim.Double)) return 2;
            if (f.Kind == Prim.Int && (t2.Kind == Prim.Long || t2.Kind == Prim.Double)) return 2;
            if (f.Kind == Prim.Long && t2.Kind == Prim.Double) return 2;
            return 0;
        }
        if (from.IsRef && to is PrimType tp) return 0;               // ref -> prim needs explicit unbox (cast)
        if (from is PrimType && to is PrimType) return 0;
        if (from is PrimType pf && to is ClassType ct)               // prim -> object (boxing)
            return ct.Sym == ObjectClassStatic ? 1 : 0;
        if (from is ClassType fc && to is ClassType tc) return fc.Sym.DerivesFrom(tc.Sym) || fc.Sym.Implements(tc.Sym) ? 2 : 0;
        if (from is ArrayType fa && to is ClassType toc) return toc.Sym == ObjectClassStatic ? 1 : 0;
        if (from is ClassType fc2 && to is ArrayType) return fc2.Sym == ObjectClassStatic ? 0 : 0;  // object -> array only via cast
        if (from is ArrayType fa2 && to is ArrayType tb) return TypeEquals(fa2.Elem, tb.Elem) ? 3 : 0;
        return 0;
    }

    public static bool Assignable(SType from, SType to) => ConvScore(from, to) > 0;
    static ClassSymbol ObjectClassStatic => _objStatic ?? throw new InvalidOperationException("analyzer not initialized");
    static ClassSymbol _objStatic;
    public void InitStatics() { _objStatic = ObjectClass; }

    // =====================================================================
    // Overload resolution
    // =====================================================================
    public MethodSymbol ResolveOverload(IEnumerable<MethodSymbol> candidates, List<Expr> args, Span span, string what)
    {
        int ArgKind(Expr a) => a is RefArgExpr r ? r.Kind : 0;
        // generic methods: try inference, swap the template for its instantiation
        var expanded = new List<MethodSymbol>();
        foreach (var c in candidates.Distinct())
        {
            if (c.IsGeneric && c.IsStatic && c.TypeParams.Count == 1 || c.IsGeneric && c.IsStatic)
            {
                if (args.All(a => a.Type != null))
                {
                    var ta = InferTypeArgs(c, args);
                    if (ta != null) { expanded.Add(InstantiateMethod(c, ta, span)); continue; }
                }
                continue;   // cannot infer: drop the template
            }
            expanded.Add(c);
        }
        candidates = expanded;
        var arityOk = candidates.Where(c => c.Params.Count == args.Count).Distinct().ToList();
        var matching = arityOk.Where(c => !args.Select((a, i) => (a, i)).Any(x => ArgKind(x.a) != (c.Params[x.i].RefKind > 0 ? c.Params[x.i].RefKind : 0))).Distinct().ToList();
        if (matching.Count == 0)
        {
            if (arityOk.Count > 0)
                Error($"{what}: ref/out modifiers do not match any overload; candidates: " + string.Join(", ", arityOk.Select(c => c.SigWithTypes())), span);
            else
            {
                var any = candidates.ToList();
                if (any.Count > 0)
                    Error($"{what}: no overload takes {args.Count} argument(s); candidates: " + string.Join(", ", any.Select(c => c.SigWithTypes())), span);
                else Error($"{what}: method not found", span);
            }
            return null;
        }
        if (matching.Count == 1) return matching[0];
        var scored = new List<(MethodSymbol m, int score)>();
        foreach (var m in matching)
        {
            int total = 0, ok = 0;
            for (int i = 0; i < args.Count; i++)
            {
                int s = ConvScore(args[i].Type, m.Params[i].Sym.Type);
                if (s == 0) { ok = -1; break; }
                total += s;
            }
            if (ok == 0) scored.Add((m, total));
        }
        if (scored.Count == 0)
        {
            Error($"{what}: no overload matches the given argument types: " + string.Join(", ", args.Select(a => a.Type?.Name ?? "?")), span);
            return null;
        }
        var best = scored.GroupBy(x => x.score).OrderByDescending(g => g.Key).First().ToList();
        if (best.Count > 1)
        {
            // prefer the most-derived declaring type (virtual override resolution)
            int Depth(ClassSymbol c) { int d = 0; for (var s = c; s != null; s = s.Base) d++; return d; }
            int maxD = best.Max(x => Depth(x.m.Owner));
            var derived = best.Where(x => Depth(x.m.Owner) == maxD).ToList();
            if (derived.Count == 1) return derived[0].m;
            Error($"{what}: ambiguous call between: " + string.Join(", ", best.Select(x => x.m.SigWithTypes())), span);
            return null;
        }
        return best[0].m;
    }
}

public static class MethodExt
{
    public static bool BodyOrExprPresent(this MethodSymbol m) => m.Decl != null && (m.Decl.Body != null || m.Decl.ExprBody != null);
    public static bool IsSynthesizedStatic(this MethodSymbol m) => m != null && m.IsSynthesized && m.IsStatic;
}
