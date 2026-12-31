namespace Sablec;

// ---------------------------------------------------------------------------
// ImageEmitter: turns a bound program into a flat memory image (code + data)
// plus a startup sequence and runtime helpers, then delegates to the ELF or
// PE writer. All code is position-independent (RIP-relative).
// ---------------------------------------------------------------------------

public sealed class ImageBuild
{
    public byte[] Code;                       // patched per output format
    public List<ImageBuilder.PatchRec> Patches = new();
    public Dictionary<string, long> CodeSyms = new();   // name -> offset in code
    public Dictionary<string, long> DataSyms = new();   // name -> offset in data
    public byte[] DataInit;                   // initialized part of data (strings)
    public long DataSize;                     // total data (init + bss)
    public long DataWriteOffset;
    public string EntryPoint = "__init";
    public List<(string name, string target)> Exports = new();
    public EmitOptions Opts; public Analyzer An; public Compilation Comp;
    public List<long> StringObjDataOffsets = new();     // runtime patches string vtable ptrs here
    public List<string> ImportNames = new();            // windows imports (kernel32)
    public List<string> ImportShell32 = new();          // windows imports (shell32)
    public List<ClassSymbol> TopoClasses = new();
    public List<string> SyscallNames = new();           // linux syscalls used (for docs)
    public long HeapBytes;
    public List<string> StringLiterals = new();
    public Dictionary<string, int> StringIndex = new();
    public Dictionary<string, int> ArrayTi = new();
    public Dictionary<ClassSymbol, MethodSymbol> SyntheticInitMethods = new();
    public Dictionary<ClassSymbol, MethodSymbol> StaticInitMethods = new();
    public Dictionary<string, MethodSymbol> ExportMethod = new();
    public Dictionary<ClassSymbol, MethodSymbol> DefaultCtor = new();
    public List<MethodSymbol> ExtraMethods = new();
    public int[] RuntimeMsgIdx = new int[7];
    public Dictionary<ClassSymbol, int> ClassNameIdx = new();
    public Dictionary<int, int> MethodNameIdx = new();
    public Dictionary<string, int> ArrayNameIdx = new();
    public Dictionary<string, int> BoxNameIdx = new();
    public string TraceFnLabel = "rt_exit", UnhandledFnLabel = "rt_exit", NoEnumFn = "rt_exit", ArgsBuildFnLabel = "rt_exit";
    public string StrIntFn = "rt_exit", StrLongFn = "rt_exit", StrDoubleFn = "rt_exit", StrBoolFn = "rt_exit", StrCharFn = "rt_exit";
}

public static partial class ImageBuilder
{
    public static IEmitter MakeEmitter(Arch a) => a switch
    {
        Arch.X64 => new Emitter(),
        Arch.X86 => new X86Emitter(),
        Arch.Arm64 => new A64Emitter(),
        Arch.Arm32 => new A32Emitter(),
        _ => throw new Exception($"no emitter for {a}"),
    };

    public const int Header = 8;                 // vtable pointer
    public static PrimType TInt => Analyzer.TInt;
    public const int VtToString = 0, VtEquals = 1, VtGetHash = 2;

    public sealed class PatchRec { public int Kind; public long Off; public string Target; public bool InCode; public int Addend; }

    // box pseudo-classes
    public static readonly string[] BoxNames = { "__BoxInt", "__BoxLong", "__BoxDouble", "__BoxBool", "__BoxChar" };

    public static ImageBuild Build(Analyzer an, Compilation comp, EmitOptions opts)
    {
        var im = new ImageBuild { An = an, Comp = comp, Opts = opts };
        im.HeapBytes = (long)opts.HeapMb << 20;
        var topo = TopoOrder(an, comp);
        im.TopoClasses = topo;
        ComputeLayout(im);
        AssignMethodIds(an);    // before ResolveStdlibFns (labels embed method ids)
        ResolveStdlibFns(im);
        BuildStringTable(im);   // must precede codegen (EvalLit indexes it)
        // synthesize default constructors for classes without explicit ctors
        foreach (var c in topo)
        {
            if (c.IsInterface || c.IsStaticClass) continue;
            if (c.Methods.Any(m => m.IsCtor && !m.IsStatic)) continue;
            var ms = new MethodSymbol
            {
                Name = ".ctor", Owner = c, RetType = Analyzer.TVoid, IsCtor = true, IsSynthesized = true,
                Id = an.NextMethodId++,
                Decl = new MethodDecl { Name = ".ctor", RetType = new TypeRef { Name = "void" }, Body = new Block() },
            };
            im.DefaultCtor[c] = ms;
            im.ExtraMethods.Add(ms);
        }
        var em = ImageBuilder.MakeEmitter(opts.Arch);
        var cg = new CodeGen(im, an, comp, opts, em);

        // ---- code symbols & method bodies ----
        EmitRuntimeHelpers(im, em, opts);
        foreach (var c in topo) EmitClassInits(im, cg, em, c, opts);
        foreach (var c in topo)
        {
            foreach (var m in c.Methods.Concat(c == null ? new List<MethodSymbol>() : new List<MethodSymbol>()))
            {
                if (m.EnumBuiltin != 0 || m.IsBuiltinObject) continue;
                if (m.IsAbstract) continue;
                if (m.IsGeneric) continue;   // generic template: only instantiations are emitted
                if (m.Decl == null && !m.IsSynthesized) continue;
                cg.CompileMethod(m);
            }
            foreach (var m in im.ExtraMethods.Where(x => x.Owner == c))
            {
                cg.CompileMethod(m);
            }
            foreach (var p in c.Props)
            {
                // property accessors: MethodSymbols are synthesized; bodies live on the PropertyDecl
                if (p.Getter != null && p.Getter.EnumBuiltin == 0)
                {
                    em.Label(FnLabel(im, p.Getter));
                    cg.CompileAccessor(c, p, true);
                }
                if (p.Setter != null && p.Setter.EnumBuiltin == 0)
                {
                    em.Label(FnLabel(im, p.Setter));
                    cg.CompileAccessor(c, p, false);
                }
            }
        }
        EmitEnumBuiltins(im, em);
        EmitBoxHelpers(im, em, an);
        EmitStartup(im, em, opts);

        // ---- data image ----
        BuildData(im);

        // ---- exports ----
        CollectExports(im, cg);
        if (opts.Dll) EmitExportThunks(im, em, cg);

        im.Code = em.ToBytes();
        foreach (var kv in em.LabelPos)
            im.CodeSyms[kv.Key] = kv.Value;
        foreach (var p in em.Patches)
            im.Patches.Add(new PatchRec { Kind = p.Kind, Off = p.Offset, Target = p.Target, InCode = true, Addend = p.Addend });
        return im;
    }

    // =========== topological class order (base before derived) ===========
    public static List<ClassSymbol> TopoOrder(Analyzer an, Compilation comp)
    {
        var list = new List<ClassSymbol>();
        var seen = new HashSet<ClassSymbol>();
        void Visit(ClassSymbol c)
        {
            if (c == null || !seen.Add(c)) return;
            Visit(c.Base);
            list.Add(c);
        }
        if (an.ObjectClass != null) Visit(an.ObjectClass);
        // an.Ordered = declared classes + generic instantiations (+ shims);
        // generic TEMPLATES are excluded (never laid out or emitted)
        foreach (var c in an.Ordered) Visit(c);
        // box pseudo classes are handled separately (no ClassSymbol)
        return list;
    }

    static void AssignMethodIds(Analyzer an)
    {
        foreach (var c in an.Ordered)
            foreach (var m in c.Methods)
                m.Id = an.NextMethodId++;
        // accessors
        foreach (var c in an.Ordered)
            foreach (var p in c.Props)
            {
                if (p.Getter != null) p.Getter.Id = an.NextMethodId++;
                if (p.Setter != null) p.Setter.Id = an.NextMethodId++;
            }
    }

    public static string FnLabel(ImageBuild im, MethodSymbol m)
    {
        string owner = m.Owner != null ? m.Owner.QualifiedName : "?";
        string name = m.Name;
        if (m.IsUserOperator && m.OpName != null) name = "op_" + OpTok(m.OpName);
        return $"fn_{Sanitize(owner)}_{Sanitize(name)}_{m.Id}";
    }
    static string OpTok(string op) => op switch { "+" => "add", "-" => "sub", "*" => "mul", "/" => "div", "%" => "mod",
        "==" => "eq", "!=" => "ne", "<" => "lt", "<=" => "le", ">" => "gt", ">=" => "ge", "!" => "not", "~" => "complement", _ => "op" };
    public static string Sanitize(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s) sb.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        return sb.ToString();
    }

    // =========== string literal table (built BEFORE codegen) ===========
    public static void BuildStringTable(ImageBuild im)
    {
        var an = im.An;
        var literals = new List<string>();
        var seen = new HashSet<string>();
        void AddL(string s) { if (s != null && seen.Add(s)) literals.Add(s); }
        AddL("");
        foreach (var m in RuntimeMsgs) AddL(m);
        im.RuntimeMsgIdx = RuntimeMsgs.Select(m => literals.IndexOf(m)).ToArray();
        foreach (var c in im.TopoClasses) AddL(c.QualifiedName);
        foreach (var c in im.TopoClasses) im.ClassNameIdx[c] = literals.IndexOf(c.QualifiedName);
        foreach (var key in ArrayTiKeys(im)) AddL(key + "[]");
        foreach (var key in ArrayTiKeys(im)) im.ArrayNameIdx[key] = literals.IndexOf(key + "[]");
        foreach (var b in BoxNames) AddL(b);
        foreach (var b in BoxNames) im.BoxNameIdx[b] = literals.IndexOf(b);
        // method names for stack traces (indexed by method id)
        foreach (var c in im.TopoClasses)
        {
            foreach (var m in c.Methods)
            {
                if (m.Id < 0) continue;
                AddL($"{c.QualifiedName}.{m.Name}");
                im.MethodNameIdx[m.Id] = literals.IndexOf($"{c.QualifiedName}.{m.Name}");
            }
            foreach (var p in c.Props)
            {
                if (p.Getter != null && p.Getter.Id >= 0)
                {
                    AddL($"{c.QualifiedName}.get_{p.Name}");
                    im.MethodNameIdx[p.Getter.Id] = literals.IndexOf($"{c.QualifiedName}.get_{p.Name}");
                }
                if (p.Setter != null && p.Setter.Id >= 0)
                {
                    AddL($"{c.QualifiedName}.set_{p.Name}");
                    im.MethodNameIdx[p.Setter.Id] = literals.IndexOf($"{c.QualifiedName}.set_{p.Name}");
                }
            }
        }
        foreach (var s in CollectStringLiterals(an)) AddL(s);
        im.StringLiterals = literals;
        im.StringIndex = new Dictionary<string, int>();
        for (int i = 0; i < literals.Count; i++) im.StringIndex[literals[i]] = i;
    }

    // =========== data image ===========
    static void BuildData(ImageBuild im)
    {
        var em = new List<byte>();
        long pos = 0;
        void Align(long a) { while (pos % a != 0) { em.Add(0); pos++; } }
        void AddSym(string name) => im.DataSyms[name] = pos;

        // string literal objects (table was built before codegen)
        var literals = im.StringLiterals;
        for (int i = 0; i < literals.Count; i++)
        {
            string s = literals[i];
            AddSym($"d_str_{i}");
            im.StringObjDataOffsets.Add(pos);
            em.AddRange(new byte[8]); pos += 8;                        // vtable ptr (patched at startup)
            em.AddRange(BitConverter.GetBytes((long)s.Length)); pos += 8;
            foreach (var ch in s) { ushort u = ch; em.AddRange(BitConverter.GetBytes(u)); pos += 2; }
            Align(16);
        }
        // init-failure message (ASCII)
        AddSym("d_msg_initfail");
        foreach (var ch in "sable: failed to reserve heap memory\n") em.Add((byte)ch);
        pos += "sable: failed to reserve heap memory\n".Length;

        // vtables, typeinfos, iface lists, itables (all zero: runtime-patched)
        foreach (var c in im.TopoClasses)
        {
            int vtSlots = VtSize(c);
            AddSym($"d_vt_{Sanitize(c.QualifiedName)}");
            int bytes = 8 + 8 * vtSlots;
            em.AddRange(new byte[bytes]); pos += bytes;
        }
        foreach (var c in im.TopoClasses)
        {
            AddSym($"d_ti_{Sanitize(c.QualifiedName)}");
            em.AddRange(new byte[48]); pos += 48;   // parent,name,flags,ifcount,ifptr,itabptr (6*8)
            int n = AllInterfaces(c).Count;
            if (n > 0)
            {
                AddSym($"d_if_{Sanitize(c.QualifiedName)}");
                em.AddRange(new byte[8 * n]); pos += 8 * n;
            }
            int i = 0;
            foreach (var iface in AllInterfaces(c))
            {
                var slots = ItableSlots(c, iface);
                AddSym($"d_itab_{Sanitize(c.QualifiedName)}_{i}");
                em.AddRange(new byte[16]); pos += 16;    // [ifaceTi, tablePtr]
                AddSym($"d_slots_{Sanitize(c.QualifiedName)}_{i}");
                em.AddRange(new byte[8 * Math.Max(1, slots.Count)]); pos += 8 * Math.Max(1, slots.Count);
                i++;
            }
        }
        // arrays typeinfos + vtables (one per distinct element type)
        im.ArrayTi = new Dictionary<string, int>();
        foreach (var key in ArrayTiKeys(im))
        {
            AddSym($"d_vt_arr_{Sanitize(key)}");
            em.AddRange(new byte[8]); pos += 8;
            AddSym($"d_ti_arr_{Sanitize(key)}");
            em.AddRange(new byte[48]); pos += 48;
        }
        // box classes: vtable + ti
        for (int b = 0; b < BoxNames.Length; b++)
        {
            AddSym($"d_vt_{BoxNames[b]}");
            em.AddRange(new byte[8 + 8 * 3]); pos += 8 + 24;
            AddSym($"d_ti_{BoxNames[b]}");
            em.AddRange(new byte[48]); pos += 48;
        }
        // statics (8-byte slots; zero unless const scalar initial value)
        foreach (var c in im.TopoClasses)
        {
            foreach (var f in c.StaticFields)
            {
                if (f.IsConst && !f.IsEnumInternal) continue;   // inlined, no slot
                AddSym($"d_sf_{Sanitize(c.QualifiedName)}_{Sanitize(f.Name)}");
                long init = 0;
                if (f.ConstValue is long l) init = l;
                else if (f.ConstValue is int ii) init = ii;
                else if (f.ConstValue is char ch) init = ch;
                em.AddRange(BitConverter.GetBytes(init)); pos += 8;
            }
        }
        // runtime globals
        AddSym("d_bump"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_heap_end"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_commit_end"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_hcount"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_handlers"); em.AddRange(new byte[8 * 1024 * 64]); pos += 8 * 1024 * 64;  // 1024 records x 64B (catchAddr, rsp, hcount, tdepth, rbp/fp)
        AddSym("d_tdepth"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_trace"); em.AddRange(new byte[8 * 8192 * 2]); pos += 8 * 8192 * 2;       // 8192 frames x {id, rbp}
        AddSym("d_exc"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_inthrow"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_mainargs"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_exitcode"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_timespec"); em.AddRange(new byte[16]); pos += 16;
        AddSym("d_written"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_argvptr"); em.AddRange(new byte[8]); pos += 8;      // linux argv / win cmdline ptr
        AddSym("d_argclen"); em.AddRange(new byte[8]); pos += 8;      // win cmdline code-unit count
        AddSym("d_stdhandle_out"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_stdhandle_err"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_mnames"); em.AddRange(new byte[8 * Math.Max(1, im.An.NextMethodId)]); pos += 8 * Math.Max(1, im.An.NextMethodId);
        // init progress markers (linux debug): "<n>\n" per phase
        foreach (int mk in new[] { 1, 2, 3, 4, 5, 6, 7, 61, 62 })
        {
            AddSym($"d_mark{mk}");
            em.Add((byte)('0' + mk)); em.Add((byte)'\n'); pos += 2;
        }
        AddSym("d_markW"); em.Add((byte)'W'); em.Add((byte)'\n'); pos += 2;
        AddSym("d_dbgbuf"); em.AddRange(new byte[8]); pos += 8;
        AddSym("d_markA"); em.Add((byte)'A'); em.Add((byte)'\n'); pos += 2;
        AddSym("d_markB"); em.Add((byte)'B'); em.Add((byte)'\n'); pos += 2;
        AddSym("d_markT"); em.Add((byte)'T'); em.Add((byte)'\n'); pos += 2;
        AddSym("d_markU"); em.Add((byte)'U'); em.Add((byte)'\n'); pos += 2;
        AddSym("d_markF"); em.Add((byte)'F'); em.Add((byte)'\n'); pos += 2;
        // IAT slots
        foreach (var imp in im.ImportNames)
        {
            AddSym($"d_iat_{imp}");
            em.AddRange(new byte[8]); pos += 8;
        }
        foreach (var imp in im.ImportShell32)
        {
            AddSym($"d_iat_{imp}");
            em.AddRange(new byte[8]); pos += 8;
        }

        while (pos % 8 != 0) { em.Add(0); pos++; }   // keep data size 8-aligned
        im.DataInit = em.ToArray();
        im.DataSize = pos;
        im.DataWriteOffset = pos; // everything after DataInit is zero (bss tail)
    }

    public static List<string> CollectStringLiterals(Analyzer an)
    {
        var set = new List<string>();
        var seen = new HashSet<string>();
        void Add(string s) { if (s != null && seen.Add(s)) set.Add(s); }
        foreach (var c in an.Ordered)
        {
            foreach (var m in c.Methods)
            {
                if (m.Decl?.Body != null) WalkStrings(m.Decl.Body, Add);
                if (m.Decl?.ExprBody != null) WalkStringsExpr(m.Decl.ExprBody, Add);
                if (m.Decl?.BaseArgs != null) foreach (var a in m.Decl.BaseArgs) WalkStringsExpr(a, Add);
            }
            foreach (var f in c.Fields) if (f.Decl?.Init != null) WalkStringsExpr(f.Decl.Init, Add);
            foreach (var p in c.Props)
            {
                if (p.Decl?.GetBody != null) WalkStrings(p.Decl.GetBody, Add);
                if (p.Decl?.SetBody != null) WalkStrings(p.Decl.SetBody, Add);
                if (p.Backing?.AutoInitExpr != null) WalkStringsExpr(p.Backing.AutoInitExpr, Add);
            }
        }
        return set;
    }
    static void WalkStrings(Block b, Action<string> add)
    {
        foreach (var s in b.Stmts) WalkStringsStmt(s, add);
    }
    static void WalkStringsStmt(Stmt s, Action<string> add)
    {
        switch (s)
        {
            case Block b: WalkStrings(b, add); break;
            case VarStmt v: foreach (var (_, _, e) in v.Vars) if (e != null) WalkStringsExpr(e, add); break;
            case ExprStmt e: WalkStringsExpr(e.Expr, add); break;
            case IfStmt i: WalkStringsExpr(i.Cond, add); WalkStringsStmt(i.Then, add); if (i.Else != null) WalkStringsStmt(i.Else, add); break;
            case WhileStmt w: WalkStringsExpr(w.Cond, add); WalkStringsStmt(w.Body, add); break;
            case DoWhileStmt d: WalkStringsStmt(d.Body, add); WalkStringsExpr(d.Cond, add); break;
            case ForStmt f: if (f.Init != null) WalkStringsStmt(f.Init, add); if (f.Cond != null) WalkStringsExpr(f.Cond, add); if (f.Step != null) WalkStringsExpr(f.Step, add); WalkStringsStmt(f.Body, add); break;
            case ForeachStmt fe: WalkStringsExpr(fe.Sequence, add); WalkStringsStmt(fe.Body, add); break;
            case ReturnStmt r: if (r.Value != null) WalkStringsExpr(r.Value, add); break;
            case ThrowStmt t: if (t.Value != null) WalkStringsExpr(t.Value, add); break;
            case TryStmt t: WalkStrings(t.Body, add); foreach (var c in t.Catches) WalkStrings(c.Body, add); if (t.Finally != null) WalkStrings(t.Finally, add); break;
            case SwitchStmt sw: WalkStringsExpr(sw.Subject, add); foreach (var (cases, body) in sw.Sections) { foreach (var c in cases) WalkStringsExpr(c, add); WalkStrings(body, add); } break;
        }
    }
    static void WalkStringsExpr(Expr e, Action<string> add)
    {
        switch (e)
        {
            case LitExpr l when l.LitKind == 5: add(l.StrVal); break;
            case ParenExpr p: WalkStringsExpr(p.Inner, add); break;
            case UnaryExpr u: WalkStringsExpr(u.Operand, add); break;
            case BinaryExpr b: WalkStringsExpr(b.Left, add); WalkStringsExpr(b.Right, add); break;
            case LogicalExpr l: WalkStringsExpr(l.Left, add); WalkStringsExpr(l.Right, add); break;
            case AssignExpr a: WalkStringsExpr(a.Target, add); WalkStringsExpr(a.Value, add); if (a.RightStr != null) WalkStringsExpr(a.RightStr, add); if (a.LeftForCompound != null) WalkStringsExpr(a.LeftForCompound, add); break;
            case TernaryExpr t: WalkStringsExpr(t.Cond, add); WalkStringsExpr(t.Then, add); WalkStringsExpr(t.Else, add); break;
            case IncDecExpr i: WalkStringsExpr(i.Operand, add); break;
            case MemberExpr m: if (m.Target != null) WalkStringsExpr(m.Target, add); if (m.CallArgs != null) foreach (var a in m.CallArgs) WalkStringsExpr(a, add); break;
            case NameExpr n: if (n.CallArgs != null) foreach (var a in n.CallArgs) WalkStringsExpr(a, add); break;
            case IndexExpr i: WalkStringsExpr(i.Target, add); WalkStringsExpr(i.Index, add); break;
            case NewExpr n: if (n.ArraySize != null) WalkStringsExpr(n.ArraySize, add); if (n.Args != null) foreach (var a in n.Args) WalkStringsExpr(a, add); if (n.ArrayInit != null) foreach (var a in n.ArrayInit) WalkStringsExpr(a, add); break;
            case CastExpr c: WalkStringsExpr(c.Inner, add); break;
            case IsExpr i2: WalkStringsExpr(i2.Inner, add); break;
            case AsExpr a2: WalkStringsExpr(a2.Inner, add); break;
            case BoxExpr b2: WalkStringsExpr(b2.Inner, add); break;
            case UnboxExpr u2: WalkStringsExpr(u2.Inner, add); break;
            case StrOfExpr s2: WalkStringsExpr(s2.Inner, add); break;
            case InterpExpr i3: foreach (var (_, hole) in i3.Parts) if (hole != null) WalkStringsExpr(hole, add); break;
        }
    }

    // =========== vtable / typeinfo helpers ===========
    public static int VtSize(ClassSymbol c)
    {
        int sz = 3;
        for (var s = c; s != null; s = s.Base)
            foreach (var m in s.Methods)
                if (!m.IsStatic && !m.IsCtor && !m.IsUserOperator && m.VtSlot >= 0)
                    sz = Math.Max(sz, m.VtSlot + 1);
        return sz;
    }

    public static List<ClassSymbol> AllInterfaces(ClassSymbol c)
    {
        var list = new List<ClassSymbol>();
        for (var s = c; s != null; s = s.Base)
            foreach (var i in s.Interfaces)
                if (!list.Contains(i)) list.Add(i);
        return list;
    }

    // interface slot list for class c implementing iface: MethodSymbol per slot
    public static List<MethodSymbol> ItableSlots(ClassSymbol c, ClassSymbol iface)
    {
        var slots = new List<MethodSymbol>();
        foreach (var im in iface.Methods.Where(m => m.IsInterfaceMethod))
        {
            var impl = FindImpl(c, im);
            slots.Add(impl);
        }
        return slots;
    }

    static MethodSymbol FindImpl(ClassSymbol c, MethodSymbol ifaceMethod)
    {
        for (var s = c; s != null; s = s.Base)
        {
            var m = s.Methods.FirstOrDefault(x => !x.IsStatic && !x.IsCtor && x.Name == ifaceMethod.Name && x.Params.Count == ifaceMethod.Params.Count && !x.IsAbstract);
            if (m != null) return m;
        }
        // property accessors
        for (var s = c; s != null; s = s.Base)
        {
            var p = s.Props.FirstOrDefault(x => x.Name == ifaceMethod.Name && x.Type == ifaceMethod.RetType);
            if (p != null) return ifaceMethod.Name.StartsWith("get_") ? p.Getter : p.Setter;
        }
        return ifaceMethod; // unresolved (analyzer errors earlier); keep slot stable
    }

    public static IEnumerable<string> ArrayTiKeys(ImageBuild im)
    {
        var keys = new List<string> { "int", "long", "bool", "double", "char", "string", "object" };
        foreach (var c in im.TopoClasses) if (!c.IsInterface) keys.Add(c.QualifiedName);
        foreach (var bn in BoxNames) keys.Add(bn);
        return keys.Distinct();
    }

    public static int ElemSize(SType t) => t switch
    {
        PrimType p => p.Kind switch { Prim.Int => 4, Prim.Char => 2, Prim.Bool => 1, Prim.Double => 8, Prim.Long => 8, _ => 8 },
        ClassType cs when cs.Sym.IsStruct => Math.Max(8, cs.Sym.InstanceSize),   // struct elements are stored inline
        _ => 8,
    };

    static void EmitClassInits(ImageBuild im, CodeGen cg, IEmitter em, ClassSymbol c, EmitOptions opts)
    {
        // instance field initializer method
        var instInits = c.Fields.Where(f => !f.IsStatic && (f.Decl?.Init != null || f.AutoInitExpr != null)).ToList();
        if (instInits.Count > 0 || c.Props.Any(p => p.Backing != null && !p.Backing.IsStatic && p.Backing.AutoInitExpr != null))
        {
            var ms = new MethodSymbol { Name = "__ifinit", Owner = c, RetType = Analyzer.TVoid, IsStatic = false, IsSynthesized = true, Id = im.An.NextMethodId++ };
            im.SyntheticInitMethods[c] = ms;
            em.Label(FnLabel(im, ms));
            cg.CompileFieldInits(c, ms, static_: false);
        }
        // static init: field inits + user static ctor + enum constants
        var staticInits = c.StaticFields.Where(f => !f.IsConst && (f.Decl?.Init != null || f.AutoInitExpr != null)).ToList();
        var sctor = c.Methods.FirstOrDefault(m => m.IsCtor && m.IsStatic);
        bool isEnum = c.IsEnum;
        if (staticInits.Count > 0 || sctor != null || isEnum)
        {
            var ms = new MethodSymbol { Name = "__sinit", Owner = c, RetType = Analyzer.TVoid, IsStatic = true, IsSynthesized = true, Id = im.An.NextMethodId++ };
            im.StaticInitMethods[c] = ms;
            em.Label(FnLabel(im, ms));
            cg.CompileStaticInit(c, ms, staticInits, sctor);
        }
    }

    static void EmitExportThunks(ImageBuild im, IEmitter em, CodeGen cg)
    {
        // x64: win64 ABI -> internal. i386: cdecl args on the stack ->
        // internal regs (with callee-saved rbx preserved). arm32: AAPCS
        // r0-r3 -> internal (r4 preserved). Long/double exports are not
        // supported on the 32-bit targets (documented limitation).
        if (im.Opts.Arch == Arch.Arm64) return;   // ELF64 exports come straight from the dynsym table
        foreach (var (expName, targetFn) in im.Exports)
        {
            var ms = im.ExportMethod[expName];
            int arity = ms.Params.Count;
            em.Label("exp_" + expName);
            if (im.Opts.Arch == Arch.X64)
            {
                em.Push(6);  // rsi
                em.Push(7);  // rdi
                // map win64 -> internal
                em.MovRR(7, 1);    // rdi = rcx (arg0)
                em.MovRR(6, 2);    // rsi = rdx (arg1)
                em.MovRR(2, 8);    // rdx = r8  (arg2)
                em.MovRR(1, 9);    // rcx = r9  (arg3)
                if (arity > 4)
                {
                    for (int i = arity - 1; i >= 4; i--)
                    {
                        int off = 16 + 8 * (i - 4) + 8;  // rsp: rdi,rsi pushed; ret addr; shadow 32
                        em.Load64(10, 4, off);           // r10 = win arg i
                        em.Push(10);
                    }
                }
                em.Call(targetFn);
                if (arity > 4) em.AddRI(4, 8 * (arity - 4));
                em.Pop(7);
                em.Pop(6);
                em.Ret();
                continue;
            }
            if (im.Opts.Arch == Arch.X86)
            {
                if (arity > 4)
                    throw new Exception($"export '{expName}': more than 4 arguments are not supported on i386 exports yet (documented limitation)");
                // cdecl: [esp+16+4*i] = arg i once rdi/rsi/ebx are saved
                em.Push(3);                       // preserve ebx (exception holder)
                em.Push(6); em.Push(7);
                for (int i = arity - 1; i >= 0; i--)
                {
                    int off = 16 + 4 * i;         // 3 pushes (12) + ret (4)
                    em.Load64(i switch { 0 => 7, 1 => 6, 2 => 2, _ => 1 }, 4, off);
                }
                em.Call(targetFn);
                em.Pop(7); em.Pop(6);
                em.Pop(3);
                em.Ret();
                continue;
            }
            // ARM32: AAPCS r0-r3 (identical to the internal arg registers for
            // pointer/int args); preserve r4 (the exception holder)
            em.Push(3);
            em.Call(targetFn);
            em.Pop(3);
            em.Ret();
        }
    }

    static void CollectExports(ImageBuild im, CodeGen cg)
    {
        var opts = im.Opts;
        if (!opts.Dll) return;
        IEnumerable<ClassSymbol> classes = opts.ExportClasses != null
            ? opts.ExportClasses.Select(n => im.An.Ordered.FirstOrDefault(c => c.Name == n)).Where(c => c != null)
            : im.TopoClasses.Where(c => c.Methods.Any(m => m.IsStatic && !m.IsCtor && m.Decl != null) && im.Comp.Classes.Any(cd => cd.Sym == c));
        foreach (var c in classes)
        {
            foreach (var m in c.Methods.Where(m => m.IsStatic && !m.IsCtor && m.Decl != null && !m.IsUserOperator))
            {
                string expName = Sanitize(c.Name) + "_" + Sanitize(m.Name);
                im.Exports.Add((expName, FnLabel(im, m)));
                im.ExportMethod[expName] = m;
            }
        }
    }
}

public static class ImageExt
{
    public static void Add(this Dictionary<ClassSymbol, MethodSymbol> d, ClassSymbol c, MethodSymbol m) => d[c] = m;
}
