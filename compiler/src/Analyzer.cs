namespace Sablec;

// Extra AST nodes synthesized during analysis.
public sealed partial class BoxExpr : Expr { public Expr Inner; }          // prim -> object
public sealed partial class UnboxExpr : Expr { public Expr Inner; public PrimType UnboxType; }
public sealed partial class StrOfExpr : Expr { public Expr Inner; }        // value -> string (for concat/interp)
public sealed partial class EnumConstRef : Expr { public FieldSymbol ConstField; }  // enum constant as value
public sealed partial class RefArgExpr : Expr { public Expr Inner; public int Kind; }   // 1=ref 2=out call argument

// ---------------------------------------------------------------------------
// Analyzer: builds symbols, checks types, resolves every reference, and
// annotates the AST for codegen. All errors are reported with spans.
// ---------------------------------------------------------------------------

public partial class Analyzer
{
    readonly Compilation comp;
    readonly List<Diagnostic> diags;
    readonly Dictionary<string, ClassSymbol> classes = new();       // keyed by QualifiedName
    readonly Dictionary<string, List<ClassSymbol>> bySimpleName = new();
    public List<ClassSymbol> Ordered = new();           // declaration order
    public int NextMethodId = 0;
    int anonCounter = 0;                                // unique names for synthesized types

    // name-lookup context of the class currently being bound
    string curNs = "";
    List<string> curUsings = new();
    string curFile = "";
    // while binding a lambda body: the class whose `this` the lambda captured
    internal ClassSymbol lambdaEnclosingClass;
    internal int lambdaEnclosingThisUses;
    internal ClassSymbol lambdaEnclosingStaticClass;   // user class for STATIC lookups (set even in static methods)

    public static readonly PrimType TInt = new(Prim.Int), TLong = new(Prim.Long), TBool = new(Prim.Bool),
        TDouble = new(Prim.Double), TChar = new(Prim.Char), TString = new(Prim.String),
        TObject = new(Prim.Object), TVoid = new(Prim.Void);

    public ClassSymbol ObjectClass, StringClass, SysClass, ExceptionClass, IEnumerableClass, IEnumeratorClass;

    public Analyzer(Compilation comp, List<Diagnostic> diags) { this.comp = comp; this.diags = diags; }
    void Error(string msg, Span s) => diags.Add(new Diagnostic(msg, s));

    // =====================================================================
    // Pass 1: declare all classes
    // =====================================================================
    void DeclareClasses()
    {
        foreach (var cd in comp.Classes)
        {
            var sym = new ClassSymbol
            {
                Name = cd.TypeParams != null ? cd.Name + "`" + cd.TypeParams.Count : cd.Name,
                QualifiedName = cd.TypeParams != null ? Qualify(cd.Namespace, cd.Name + "`" + cd.TypeParams.Count) : Qualify(cd.Namespace, cd.Name),
                File = cd.File,
                Namespace = cd.Namespace ?? "",
                IsInterface = cd.IsInterface, IsEnum = cd.IsEnum, IsStruct = cd.IsStruct,
                IsAbstract = cd.Has(Mods.Abstract) || cd.IsInterface,
                IsSealed = cd.Has(Mods.Sealed),
                IsStaticClass = cd.Has(Mods.Static),
                EnumConsts = cd.EnumConsts,
                TypeParams = cd.TypeParams,
                GenericDecl = cd.TypeParams != null ? cd : null,
                IsTaskType = Qualify(cd.Namespace, cd.Name) is "System.Task",
                IsGenericTemplate = cd.TypeParams != null,
            };
            if (classes.ContainsKey(sym.QualifiedName)) { Error($"duplicate type name '{sym.QualifiedName}'", cd.Span); cd.Sym = null; continue; }
            if (sym.IsGenericTemplate && sym.IsEnum) { Error($"generic enum '{cd.Name}' is not supported", cd.Span); continue; }
            if (sym.IsGenericTemplate && sym.IsInterface) { Error($"generic interface '{cd.Name}' is not supported", cd.Span); continue; }
            if (sym.IsGenericTemplate && cd.InterfaceNames.Count > 0)
            { Error($"generic type '{cd.Name}' cannot implement interfaces", cd.Span); continue; }
            cd.Sym = sym;
            classes[sym.QualifiedName] = sym;
            if (!bySimpleName.TryGetValue(sym.Name, out var lst)) bySimpleName[sym.Name] = lst = new List<ClassSymbol>();
            lst.Add(sym);
            if (!sym.IsGenericTemplate) Ordered.Add(sym);     // templates are never laid out or emitted
        }
    }

    internal static string Qualify(string ns, string name) => string.IsNullOrEmpty(ns) ? name : ns + "." + name;

    // ---------------------------------------------------------------------
    // Name lookup with namespaces: an unqualified simple name resolves in
    // order — (1) the namespace currently being bound, (2) namespaces named
    // by this file's `using` directives, (3) the global namespace. A dotted
    // name is always an exact qualified-name lookup.
    // ---------------------------------------------------------------------
    ClassSymbol FindClass(string name, Span s = default)
    {
        if (name.Contains('.'))
            return classes.TryGetValue(name, out var c) ? c : null;
        if (!bySimpleName.TryGetValue(name, out var cands) || cands.Count == 0) return null;
        var exact = cands.FirstOrDefault(c => c.Namespace == curNs);
        if (exact != null) return exact;
        ClassSymbol viaUsing = null;
        foreach (var c in cands)
        {
            if (curUsings == null) break;
            foreach (var u in curUsings)
                if (c.Namespace == u || c.Namespace.StartsWith(u + ".")) { viaUsing ??= c; break; }
        }
        if (viaUsing != null) return viaUsing;
        var global = cands.FirstOrDefault(c => c.Namespace == "");
        if (global != null) return global;
        if (cands.Count == 1) return cands[0];
        Error($"'{name}' is ambiguous between: {string.Join(", ", cands.Select(c => c.QualifiedName))}", s);
        return null;
    }

    // generic template lookup by simple name + arity (`Func<int,int>` -> Func`2)
    ClassSymbol FindClassArity(string name, int arity)
    {
        string mangled = name + "`" + arity;
        if (!bySimpleName.TryGetValue(mangled, out var cands) || cands.Count == 0) return null;
        var exact = cands.FirstOrDefault(c => c.Namespace == curNs);
        if (exact != null) return exact;
        foreach (var c in cands)
        {
            if (curUsings == null) break;
            foreach (var u in curUsings)
                if (c.Namespace == u || c.Namespace.StartsWith(u + ".")) return c;
        }
        var global = cands.FirstOrDefault(c => c.Namespace == "");
        return global;
    }

    void SetBindingContext(ClassDecl cd)
    {
        curNs = cd.Namespace ?? "";
        curFile = cd.File ?? "";
        curUsings = comp.UsingsByFile.TryGetValue(curFile, out var u) ? u : new List<string>();
    }

    // =====================================================================
    // Pass 2: inheritance + members
    // =====================================================================
    void BindHierarchy()
    {
        foreach (var cd in comp.Classes)
        {
            var sym = cd.Sym;
            if (sym == null) continue;   // duplicate class name — already reported in DeclareClasses
            if (cd.BaseName != null)
            {
                var baseSym = FindClass(cd.BaseName, cd.Span);
                if (baseSym == null)
                    Error($"unknown base class '{cd.BaseName}'", cd.Span);
                else if (baseSym.IsInterface)
                    sym.Interfaces.Add(baseSym);   // `class X : ISomething` with no base class
                else if (baseSym == sym)
                    Error($"'{cd.Name}' cannot inherit from itself", cd.Span);
                else if (baseSym.IsSealed)
                    Error($"cannot inherit from sealed class '{cd.BaseName}'", cd.Span);
                else if (baseSym.IsEnum)
                    Error($"cannot inherit from enum '{cd.BaseName}'", cd.Span);
                else if (baseSym.IsStruct)
                    Error($"cannot inherit from struct '{cd.BaseName}'", cd.Span);
                else sym.Base = baseSym;
            }
            foreach (var iname in cd.InterfaceNames)
            {
                var iface = FindClass(iname, cd.Span);
                if (iface == null || !iface.IsInterface)
                    Error($"'{iname}' is not an interface", cd.Span);
                else sym.Interfaces.Add(iface);
            }
            if (sym.IsStruct && sym.Interfaces.Count > 0)
                Error("structs cannot implement interfaces in Sable v1", cd.Span);
            if (sym.IsInterface && sym.Interfaces.Count > 0)
                Error("interfaces cannot extend other interfaces in Sable v1", cd.Span);
            if (sym.IsEnum && sym.Interfaces.Count > 0)
                Error("enums cannot implement interfaces in Sable v1", cd.Span);
        }
        // cycles
        foreach (var c in classes.Values)
        {
            var seen = new HashSet<ClassSymbol>();
            for (var s = c; s != null; s = s.Base)
            {
                if (!seen.Add(s)) { Error($"inheritance cycle involving '{c.Name}'", c.File != null ? new Span(c.File, 1, 1) : default); break; }
            }
        }
        // Object root (synthesized if the program doesn't define it)
        if (!classes.TryGetValue("Object", out ObjectClass))
        {
            ObjectClass = new ClassSymbol { Name = "Object", QualifiedName = "Object", IsAbstract = false };
            classes["Object"] = ObjectClass;
            Ordered.Insert(0, ObjectClass);
        }
        foreach (var c in classes.Values) if (c != ObjectClass && c.Base == null && !c.IsInterface && !c.IsStruct) c.Base = ObjectClass;
        // Object's built-in virtual methods (default implementations live in the runtime)
        if (ObjectClass.Methods.Count == 0)
        {
            var ts = new MethodSymbol { Name = "ToString", Owner = ObjectClass, RetType = TString, IsVirtual = true, IsSynthesized = true, VtSlot = 0, IsBuiltinObject = true };
            var eq = new MethodSymbol
            {
                Name = "Equals", Owner = ObjectClass, RetType = TBool, IsVirtual = true, IsSynthesized = true, VtSlot = 1, IsBuiltinObject = true,
                Params = { new Param { Name = "other", Type = new TypeRef { Name = "object" }, Span = default } },
            };
            eq.Params[0].Sym = new LocalSymbol { Name = "other", Type = TObject, IsParam = true };
            var gh = new MethodSymbol { Name = "GetHashCode", Owner = ObjectClass, RetType = TInt, IsVirtual = true, IsSynthesized = true, VtSlot = 2, IsBuiltinObject = true };
            ObjectClass.Methods.AddRange(new[] { ts, eq, gh });
            ObjectClass.VtSlots = 3;
        }
        if (!classes.TryGetValue("String", out StringClass))
            Error("internal: String class missing from stdlib", new Span("<stdlib>", 1, 1));
        classes.TryGetValue("Sys", out SysClass);
        classes.TryGetValue("Exception", out ExceptionClass);
        classes.TryGetValue("IEnumerable", out IEnumerableClass);
        classes.TryGetValue("IEnumerator", out IEnumeratorClass);
    }

    void CollectMembers()
    {
        foreach (var cd in comp.Classes)
        {
            if (cd.Sym == null) continue;
            SetBindingContext(cd);
            CollectMembersFor(cd);
        }
    }

    void CollectMembersFor(ClassDecl cd)
    {
        {
            var sym = cd.Sym;
            var classTp = sym.TypeParams != null ? sym.TypeParams.ToDictionary(p => p, p => (SType)new TypeParamType(p)) : null;
            var fieldSet = new HashSet<string>();
            var methodNames = new HashSet<string>();

            foreach (var fd in cd.Fields)
            {
                if (!fieldSet.Add(fd.Name)) { Error($"duplicate field '{fd.Name}' in class '{cd.Name}'", fd.Span); continue; }
                SType ft = ResolveTemplateRef(fd.Type, classTp);
                if (ft == TVoid) Error($"field '{fd.Name}' cannot have type void", fd.Span);
                bool isConst = fd.Has(Mods.Const);
                bool isStatic = fd.Has(Mods.Static) || isConst;
                var fs = new FieldSymbol
                {
                    Name = fd.Name, Type = ft, Owner = sym, IsStatic = isStatic, IsConst = isConst,
                    IsReadonly = fd.Has(Mods.Readonly), Decl = fd,
                };
                fd.Sym = fs;
                sym.Fields.Add(fs);
                if (isStatic) sym.StaticFields.Add(fs);
            }

            foreach (var md in cd.Ctors) { CollectMethod(sym, md); }
            foreach (var md in cd.Methods) CollectMethod(sym, md);

            foreach (var pd in cd.Properties)
            {
                SType pt = ResolveTemplateRef(pd.Type, classTp);
                var ps = new PropSym { Name = pd.Name, Type = pt, Owner = sym, HasGet = pd.HasGet, HasSet = pd.HasSet };
                if (pd.AsIndexer != null)
                {
                    ps.IsIndexer = true;
                    ps.IndexParams = pd.AsIndexer.Params;
                    ps.Name = "Item";
                }
                if (pd.HasGet)
                {
                    ps.Getter = new MethodSymbol
                    {
                        Name = ps.IsIndexer ? "get_Item" : "get_" + pd.Name, Owner = sym, RetType = pt,
                        Params = ps.IsIndexer ? ps.IndexParams : new List<Param>(),
                        IsSynthesized = true, Decl = null,
                    };
                }
                if (pd.HasSet)
                {
                    var valParam = new Param { Name = "value", Type = pd.Type, Span = pd.Span };
                    ps.Setter = new MethodSymbol
                    {
                        Name = ps.IsIndexer ? "set_Item" : "set_" + pd.Name, Owner = sym, RetType = TVoid,
                        Params = ps.IsIndexer ? ps.IndexParams.Concat(new[] { valParam }).ToList() : new List<Param> { valParam },
                        IsSynthesized = true, Decl = null,
                    };
                }
                if (!ps.IsIndexer && sym.Props.Any(q => q.Name == pd.Name)) { Error($"duplicate property '{pd.Name}' in class '{cd.Name}'", pd.Span); continue; }
                if (sym.Methods.Any(m => m.Name == ps.Getter?.Name) || sym.Methods.Any(m => m.Name == ps.Setter?.Name))
                    Error($"a member named 'get_{pd.Name}' or 'set_{pd.Name}' already exists in '{cd.Name}'", pd.Span);
                // auto-properties get a compiler-managed backing field (not for interfaces)
                if ((pd.AutoGet || pd.AutoSet) && !ps.IsIndexer && !sym.IsInterface)
                {
                    var bf = new FieldSymbol
                    {
                        Name = "<" + pd.Name + ">k__BackingField", Type = pt, Owner = sym,
                        IsStatic = pd.Has(Mods.Static), GeneratedBacking = true, Decl = null,
                    };
                    sym.Fields.Add(bf);
                    if (bf.IsStatic) sym.StaticFields.Add(bf);
                    ps.Backing = bf;
                }
                ps.Decl = pd;
                if (sym.IsInterface)
                {
                    if (ps.Getter != null) ps.Getter.IsInterfaceMethod = true;
                    if (ps.Setter != null) ps.Setter.IsInterfaceMethod = true;
                }
                sym.Props.Add(ps);
                pd.Sym = ps;
            }
        }
    }

    // Task<R> instantiation: the monomorphized clone (concrete Result field,
    // no open type parameters). The open template `Task\`1` does not qualify.
    internal static bool IsTaskOfR(ClassSymbol s) =>
        s != null && s.IsTaskType && (s.TypeParams == null || s.TypeParams.Count == 0)
        && !s.IsGenericTemplate && s.Fields.Any(f => f.Name == "Result");

    void CollectMethod(ClassSymbol sym, MethodDecl md)
    {
        var ms = new MethodSymbol
        {
            Name = md.Name, Owner = sym, Decl = md,
            IsStatic = md.Has(Mods.Static), IsVirtual = md.Has(Mods.Virtual),
            IsOverride = md.Has(Mods.Override), IsAbstract = md.Has(Mods.Abstract) || md.Body == null && md.ExprBody == null && (md.Has(Mods.Abstract) || sym.IsInterface),
            IsCtor = md.IsCtor, IsUserOperator = md.Name == "operator",
            IsExtern = md.Has(Mods.Extern),
            TypeParams = md.TypeParams,
        };
        if (ms.IsGeneric && !ms.IsStatic)
            Error($"generic method '{sym.Name}.{md.Name}<T>' must be static", md.Span);
        if (ms.IsGeneric && sym.TypeParams != null)
            Error($"generic methods are not allowed inside generic class '{sym.Name}'", md.Span);
        if (md.Name == "operator")
        {
            // parser stores operator symbol in md.Name? We encode the operator token as the method name.
        }
        // generic method templates keep open signatures: type parameters stay
        // unresolved (as TypeParamType) so call-site inference can unify them.
        // The enclosing generic CLASS's type parameters map too.
        Dictionary<string, SType> tpmap = null;
        if (sym.TypeParams != null)
            tpmap = sym.TypeParams.ToDictionary(p => p, p => (SType)new TypeParamType(p));
        if (ms.IsGeneric)
        {
            tpmap ??= new Dictionary<string, SType>();
            foreach (var p in md.TypeParams) tpmap[p] = new TypeParamType(p);
        }
        ms.RetType = md.IsCtor ? TVoid : ResolveTemplateRef(md.RetType, tpmap);
        ms.IsAsync = md.Has(Mods.Async);
        if (ms.IsAsync)
        {
            if (md.IsCtor || ms.IsStatic == false && md.Name == "Main")
                Error("'async' is not allowed on constructors", md.Span);
            // v1 model: `async Task` (no type argument) behaves as a plain void
            // method — it runs eagerly and its completion carries no value.
            if (ms.RetType is ClassType art && art.Sym != null && art.Sym.IsTaskType && !IsTaskOfR(art.Sym))
                ms.RetType = TVoid;
            else if (ms.RetType != TVoid && !(ms.RetType is ClassType tt && tt.Sym != null && tt.Sym.IsTaskType && IsTaskOfR(tt.Sym)))
                Error($"async method '{sym.Name}.{md.Name}' must return System.Task<R> (got '{ms.RetType.Name}')", md.Span);
        }
        foreach (var p in md.Params)
        {
            p.Sym = new LocalSymbol { Name = p.Name, Type = ResolveTemplateRef(p.Type, tpmap), Span = p.Span, IsParam = true, IsRefParam = p.RefKind > 0 };
            if (p.Sym.Type == TVoid) Error($"parameter '{p.Name}' cannot have type void", p.Span);
            ms.Params.Add(p);
        }
        if (sym.IsInterface && !md.Has(Mods.Static))
        {
            ms.IsInterfaceMethod = true;
            ms.IsAbstract = true;
        }
        sym.Methods.Add(ms);
        md.Sym = ms;
    }

    // resolve a TypeRef inside a generic template: type parameter names map to
    // TypeParamType, everything else resolves normally
    SType ResolveTemplateRef(TypeRef t, Dictionary<string, SType> tpmap)
    {
        if (tpmap != null && t.TypeArgs == null && t.Name != null && tpmap.TryGetValue(t.Name, out var tp))
        {
            SType st = tp;
            for (int i = 0; i < t.ArrayDepth; i++) st = new ArrayType(st);
            return st;
        }
        return ResolveTypeRef(t);
    }

    // =====================================================================
    // Entry point
    // =====================================================================
    void CheckOverridesAndSlots()
    {
        foreach (var sym in classes.Values) SlotsForClass(sym);
    }

    // per-class virtual slot assignment (also used for generic instantiations
    // and analyzer-synthesized closure classes, which appear after the main pass)
    void SlotsForClass(ClassSymbol sym)
    {
        {
            if (sym.IsInterface)
            {
                int slot = 0;
                foreach (var m in sym.Methods.Where(m => m.IsInterfaceMethod)) m.IfaceSlot = slot++;
                foreach (var p in sym.Props)
                {
                    if (p.Getter != null) p.Getter.IfaceSlot = slot++;
                    if (p.Setter != null) p.Setter.IfaceSlot = slot++;
                }
                return;
            }

            foreach (var m in sym.Methods.ToList())
            {
                if (m.IsCtor || m.IsStatic) continue;
                if (m.IsUserOperator) continue;
                if (m.IsGeneric) continue;   // template: slots assigned per instantiation
                if (sym.IsGenericTemplate)
                {
                    // generic TEMPLATES are never emitted; their instantiated
                    // clones get their own virtual slots (see SlotsForClass on
                    // each instantiation), so abstract/virtual members are fine
                    continue;
                }
                if (m.IsOverride)
                {
                    var baseM = FindVirtualCandidate(sym.Base, m.Name, m.Params.Count);
                    if (baseM == null)
                        Error($"'{sym.QualifiedName}.{m.Name}(...)': no suitable virtual method found to override", m.Decl?.Span ?? default);
                    else
                    {
                        if (!TypeEquals(baseM.RetType, m.RetType))
                            Error($"return type of override must match '{baseM.QualifiedName}': expected '{baseM.RetType.Name}', got '{m.RetType.Name}'", m.Decl?.Span ?? default);
                        for (int i = 0; i < m.Params.Count; i++)
                            if (!TypeEquals(baseM.Params[i].Sym.Type, m.Params[i].Sym.Type))
                                Error($"parameter {i + 1} type of override must match '{baseM.QualifiedName}'", m.Params[i].Span);
                        m.VtSlot = baseM.VtSlot;
                        if (baseM.IsSealedMethod)
                            Error($"cannot override sealed method '{baseM.QualifiedName}'", m.Decl?.Span ?? default);
                        if (!baseM.IsVirtual && !baseM.IsAbstract && !baseM.IsOverride)
                            Error($"'{baseM.QualifiedName}.{m.Name}' is not virtual; cannot override", m.Decl?.Span ?? default);
                        baseM.IsSealedMethod = baseM.IsSealedMethod;
                    }
                    m.IsVirtual = true;
                    if (m.Decl != null && m.Decl.Has(Mods.Sealed)) m.IsSealedMethod = true;
                }
                else if ((m.IsVirtual || m.IsAbstract) && !m.IsBuiltinObject)
                {
                    // hiding a base method? require override
                    var baseM = FindVirtualCandidate(sym.Base, m.Name, m.Params.Count);
                    if (baseM != null && (baseM.IsVirtual || baseM.IsAbstract))
                        Error($"'{sym.QualifiedName}.{m.Name}' hides virtual method '{baseM.QualifiedName}'; use 'override'", m.Decl?.Span ?? default);
                    m.VtSlot = sym.VtSlots++;
                }
            }
        }
    }

    static string OpTokenName(string op) => op switch
    {
        "+" => "Addition", "-" => "Subtraction", "*" => "Multiplication", "/" => "Division",
        "%" => "Modulus", "==" => "Equality", "!=" => "Inequality", "<" => "LessThan",
        "<=" => "LessThanOrEqual", ">" => "GreaterThan", ">=" => "GreaterThanOrEqual",
        "!" => "LogicalNot", "~" => "OnesComplement",
        _ => op,
    };

    static MethodSymbol FindVirtualCandidate(ClassSymbol start, string name, int arity)
    {
        for (var s = start; s != null; s = s.Base)
        {
            var m = s.Methods.FirstOrDefault(q => !q.IsStatic && !q.IsCtor && !q.IsUserOperator && q.Name == name && q.Params.Count == arity && (q.IsVirtual || q.IsAbstract || q.IsOverride));
            if (m != null) return m;
        }
        return null;
    }

    // =====================================================================
    // Entry point
    // =====================================================================
    public void Run()
    {
        DeclareClasses();
        BindHierarchy();
        InitStatics();
        CollectMembers();
        CollectOperators();
        BindOperatorSignatures();
        CheckOverridesAndSlots();
        BindEnumConstants();
        BuildEnumStatics();
        foreach (var cd in comp.Classes) { if (cd.Sym == null || cd.Sym.IsGenericTemplate) continue; SetBindingContext(cd); CheckClassBody(cd); }
        if (diags.Any(d => d.IsError)) return;
        foreach (var cd in comp.Classes) { if (cd.Sym == null || cd.Sym.IsGenericTemplate) continue; SetBindingContext(cd); TypeCheckClass(cd); }
        DrainInstantiations();
        CheckInterfaceImpls();
        CheckMain();
        if (Environment.GetEnvironmentVariable("SABLE_DEBUG_VT") != null)
            foreach (var c in classes.Values.OrderBy(x => x.Name))
                foreach (var m in c.Methods.Where(x => x.VtSlot >= 0))
                    Console.Error.WriteLine($"VT {c.Name}.{m.Name}({m.Params.Count}) slot={m.VtSlot} override={m.IsOverride} id={m.Id}");
    }

    void CheckMain()
    {
        var candidates = new List<(ClassSymbol c, MethodSymbol m)>();
        foreach (var c in classes.Values)
            foreach (var m in c.Methods)
                if (m.IsStatic && m.Name == "Main" && (m.Params.Count == 0 || (m.Params.Count == 1 && m.Params[0].Sym.Type is ArrayType at && at.Elem == TString)))
                    candidates.Add((c, m));
        if (candidates.Count == 0) { Error("no suitable 'Main' method found (expected 'public static int/void Main()' or 'Main(string[])')", new Span(comp.Files.FirstOrDefault() ?? "<source>", 1, 1)); return; }
        if (candidates.Count > 1) Error($"ambiguous entry point: {string.Join(", ", candidates.Select(x => x.c.Name + ".Main"))}", new Span(comp.Files.First(), 1, 1));
        MainMethod = candidates[0].m; MainClass = candidates[0].c;
        if (MainMethod.RetType != TVoid && MainMethod.RetType != TInt && MainMethod.RetType != TLong)
            Error("Main must return void or int", MainMethod.Decl?.Span ?? default);
    }
    public MethodSymbol MainMethod; public ClassSymbol MainClass;

    // =====================================================================
    // Operators (declared as `public static Vec operator +(Vec a, Vec b)`)
    // =====================================================================
    void CollectOperators()
    {
        // The parser stores operator methods in cls.Operators with the operator token
        // recorded on the decl. Their signatures were already collected as regular methods
        // only if they ended up in cls.Methods — collect them here.
        foreach (var cd in comp.Classes)
        {
            if (cd.Sym == null) continue;
            SetBindingContext(cd);
            foreach (var od in cd.Operators)
            {
                var sym = cd.Sym;
                if (sym.Methods.Any(m => m.Decl == od)) continue;
                var ms = new MethodSymbol
                {
                    Name = "op_" + OpTokenName(od.OpName), Owner = sym, Decl = od, OpName = od.OpName,
                    IsStatic = true, IsUserOperator = true,
                    RetType = ResolveTypeRef(od.RetType),
                };
                foreach (var p in od.Params)
                {
                    p.Sym = new LocalSymbol { Name = p.Name, Type = ResolveTypeRef(p.Type), Span = p.Span, IsParam = true };
                    ms.Params.Add(p);
                }
                sym.Methods.Add(ms);
                od.Sym = ms;
            }
        }
    }

    void BindOperatorSignatures()
    {
        foreach (var sym in classes.Values)
        {
            foreach (var m in sym.Methods.Where(m => m.IsUserOperator))
            {
                bool unary = m.Params.Count == 1;
                if (!m.IsStatic) Error($"operator '{m.OpName}' must be static", m.Decl?.Span ?? default);
                var legal = unary
                    ? new[] { "-", "!", "~" }
                    : new[] { "+", "-", "*", "/", "%", "==", "!=", "<", "<=", ">", ">=" };
                if (!legal.Contains(m.OpName))
                    Error($"operator '{m.OpName}' is not supported (legal: + - * / % == != < <= > >= ! ~ unary-)", m.Decl?.Span ?? default);
                if (m.RetType == TVoid) Error($"operator '{m.OpName}' must return a value", m.Decl?.Span ?? default);
                if (unary && (m.OpName == "==" || m.OpName == "!=" || m.OpName == "<" || m.OpName == "<=" || m.OpName == ">" || m.OpName == ">="))
                    Error($"comparison operator '{m.OpName}' must take two parameters", m.Decl?.Span ?? default);
                if (!unary && (m.OpName == "!" || m.OpName == "~" || m.OpName == "unary-"))
                    Error($"operator '{m.OpName}' takes one parameter", m.Decl?.Span ?? default);
                if (m.OpName == "==" || m.OpName == "!=" || m.OpName == "<" || m.OpName == "<=" || m.OpName == ">" || m.OpName == ">=")
                {
                    var other = sym.Methods.FirstOrDefault(q => q.IsUserOperator && q.OpName == (m.OpName == "==" ? "!=" : m.OpName == "!=" ? "==" : m.OpName));
                    if (other == null)
                        Error($"when defining '{m.OpName}' you must also define the paired operator", m.Decl?.Span ?? default);
                }
            }
        }
    }
}

// small helper used across analyzer parts
public static class AnalyzerExt
{
    public static bool SameTypes(SType a, SType b) => Analyzer.TypeEquals(a, b);
}
