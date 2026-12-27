namespace Sablec;

// ---------------------------------------------------------------------------
// CodeGen: compiles bound Sable methods to x86-64 via the Emitter.
// Stack-machine style: every expression leaves its result in RAX (doubles as
// bit patterns; bool as 0/1). Intermediates live on the machine stack.
// ---------------------------------------------------------------------------

public sealed partial class CodeGen
{
    readonly ImageBuild im; readonly Analyzer an; readonly Compilation comp; readonly EmitOptions opts; readonly IEmitter em;
    int labelSeq;
    MethodSymbol curMethod; ClassSymbol curClass;
    Dictionary<LocalSymbol, int> slotOf = new();
    int slotCount;
    int framePatchPos = -1;
    readonly List<(string breakLabel, string contLabel)> loops = new();
    readonly Dictionary<object, int> nodeTemps = new();      // per-node temp slots (compound prop/indexer assign, try)

    public CodeGen(ImageBuild im, Analyzer an, Compilation comp, EmitOptions opts, IEmitter em)
    {
        arch = opts.Arch;
        RegArgs = Abi.ArgRegs(arch);
        this.im = im; this.an = an; this.comp = comp; this.opts = opts; this.em = em;
        var concat = an.StringClass?.Methods.FirstOrDefault(m => m.IsStatic && m.Name == "Concat" && m.Params.Count == 2);
        ConcatFn = concat != null ? ImageBuilder.FnLabel(im, concat) : "rt_exit";
    }

    string L(string pfx) => $"{pfx}_{labelSeq++}";

    public int NewSlot(LocalSymbol s)
    {
        if (slotOf.TryGetValue(s, out int sl)) return sl;
        sl = slotCount++;
        slotOf[s] = sl;
        return sl;
    }
    int SlotDisp(LocalSymbol s) => -8 * (NewSlot(s) + 1);
    int SlotDispOf(LocalSymbol s) => slotOf.TryGetValue(s, out int sl) ? -8 * (sl + 1) : throw new Exception("temp slot missing");

    int TempSlot(object key, LocalSymbol proto)
    {
        if (nodeTemps.TryGetValue(key, out int sl)) return sl;
        sl = slotCount++;
        nodeTemps[key] = sl;
        proto.Slot = sl;
        return sl;
    }

    // ============ method entry points ============
    public void CompileMethod(MethodSymbol m)
    {
        curClass = m.Owner; curMethod = m;
        slotOf = new Dictionary<LocalSymbol, int>(); slotCount = 0;
        string fn = ImageBuilder.FnLabel(im, m);
        MethodPrologue(m);
        if (m.IsCtor && !m.IsStatic && m.EnumBuiltin == 0)
        {
            CompileCtorPreamble(m);
        }
        if (m.IsExtern) { CompileIntrinsic(m); EpilogueAndRet(); FinishFrame(); return; }
        if (m.Decl.ExprBody != null)
        {
            Eval(m.Decl.ExprBody);
            EpilogueAndRet();
            FinishFrame();
            return;
        }
        if (m.Decl.Body != null)
        {
            CompileStmt(m.Decl.Body);
            EpilogueAndRet();     // falls off end: void or checked by analyzer
        }
        FinishFrame();
    }

    public void CompileAccessor(ClassSymbol c, PropSym p, bool isGet)
    {
        var m = isGet ? p.Getter : p.Setter;
        curClass = c; curMethod = m;
        slotOf = new(); slotCount = 0;
        MethodPrologue(m);
        Block body = isGet ? (p.Decl?.GetBody) : (p.Decl?.SetBody);
        if (body != null) CompileStmt(body);
        EpilogueAndRet();
        FinishFrame();
    }

    public void CompileFieldInits(ClassSymbol c, MethodSymbol ms, bool static_)
    {
        curClass = c; curMethod = ms;
        slotOf = new(); slotCount = 0;
        MethodPrologue(ms);
        foreach (var f in c.Fields)
        {
            if (f.IsStatic || (f.Decl?.Init == null && f.AutoInitExpr == null)) continue;
            Expr init = f.Decl?.Init ?? f.AutoInitExpr;
            if (init == null) continue;
            if (!static_)
            {
                LoadThis();
                em.Push(0);              // save this
                Eval(init);
                em.Pop(1);               // rcx = this
                em.TestRR(1, 1);
                em.Jcc("e", "rt_throw_null");
                int off = f.Offset;
                StorePrimField(1, off, f.Type);
            }
        }
        EpilogueAndRet();
        FinishFrame();
    }

    public void CompileStaticInit(ClassSymbol c, MethodSymbol ms, List<FieldSymbol> staticInits, MethodSymbol sctor)
    {
        curClass = c; curMethod = ms;
        slotOf = new(); slotCount = 0;
        MethodPrologue(ms);
        if (c.IsEnum) CompileEnumSinit(c);
        foreach (var f in staticInits)
        {
            Expr init = f.Decl?.Init ?? f.AutoInitExpr;
            if (init == null) continue;
            Eval(init);
            em.Store64Rip(SfSym(f), 0);
        }
        if (sctor != null) em.Call(ImageBuilder.FnLabel(im, sctor));
        EpilogueAndRet();
        FinishFrame();
    }

    void CompileEnumSinit(ClassSymbol c)
    {
        var cd = comp.Classes.First(x => x.Sym == c);
        int n = cd.EnumConsts.Count;
        // create each constant
        foreach (var ec in cd.EnumConsts)
        {
            var constClass = ec.ConstantClass ?? c;
            int size = constClass.InstanceSize;
            // evaluate ctor args into registers
            var args = ec.Args;
            // obj lives in a frame slot, NOT on the arg stack — the arg pushes
            // must stay top-most so RestoreArgs pops them (see EvalNew).
            var objProto = new LocalSymbol { Name = "$enumobj", Type = Analyzer.TObject, IsTemp = true };
            int objSlot = TempSlot(("enumobj", ec), objProto);
            EmitArgsPreamble(args, isInstanceCallee: true);
            // allocate
            em.MovRI(7, size);
            em.Call("rt_alloc");                    // rax = obj
            em.LeaRip(1, $"d_vt_{ImageBuilder.Sanitize(constClass.QualifiedName)}");
            em.Store64(0, 0, 1);
            em.Store64(5, -8 * (objSlot + 1), 0);   // save obj
            // ordinal + name (rax still = obj)
            em.MovRI(1, ec.Ordinal);
            em.Store32(0, c.EnumOrdinalField.Offset, 1);
            em.LeaRip(1, $"d_str_{im.StringIndex[ec.Name]}");
            em.Store64(0, c.EnumNameField.Offset, 1);
            RestoreArgs(args);
            em.Load64(7, 5, -8 * (objSlot + 1));    // rdi = obj
            if (ec.Ctor != null) em.Call(ImageBuilder.FnLabel(im, ec.Ctor));
            em.Load64(0, 5, -8 * (objSlot + 1));    // rax = obj
            em.Store64Rip(SfSym(ec.Sym), 0);
        }
        // build __values array
        if (n > 0)
        {
            long arrBytes = (16 + 8L * n + 15) / 16 * 16;
            em.MovRI(7, arrBytes);
            em.Call("rt_alloc");
            em.Push(0);
            em.LeaRip(1, $"d_vt_arr_{ImageBuilder.Sanitize(c.QualifiedName)}");
            em.Store64(0, 0, 1);
            em.MovRI(1, n);
            em.Store64(0, 8, 1);
            for (int i = 0; i < n; i++)
            {
                em.Load64Rip(1, SfSym(cd.EnumConsts[i].Sym));
                em.Store64(0, 16 + 8 * i, 1);
            }
            em.Pop(0);
            em.Store64Rip(SfSym(c.EnumValuesField), 0);
        }
    }

    // ============ prologue / epilogue ============
    void MethodPrologue(MethodSymbol m)
    {
        em.Label(ImageBuilder.FnLabel(im, m));
        im.CodeSyms[ImageBuilder.FnLabel(im, m)] = em.Here;
        em.Push(5);                    // push rbp
        em.MovRR(5, 4);                // mov rbp, rsp
        if (arch == Arch.X64) { em.MovRI(10, -16); em.AndRR(4, 10); }   // align rsp (arm64: sp stays aligned; x86: 4-byte alignment suffices)
        // sub rsp, frameSize (patched)
        if (arch == Arch.Arm64)
        {
            framePatchPos = (int)em.B.Count;
            em.EmitI32(0);                    // placeholder word: sub sp, sp, #frame
        }
        else
        {
            em.B.Add(0x48); em.B.Add(0x81); em.B.Add(0xEC);
            framePatchPos = (int)em.B.Count;
            em.EmitI32(0);
        }
        // spill `this` for instance methods (arrives in RDI, never touched above)
        // NOTE: must happen before the stack-trace push below, which clobbers
        // rcx/rdx — live arg registers for methods with >= 3 parameters.
        if (!m.IsStatic)
        {
            int thisSlot = NewSlot(m.ThisSym());
            em.Store64(5, -8 * (thisSlot + 1), 7);
        }
        // spill params
        int n = m.Params.Count;
        int baseRegIdx = m.IsStatic ? 0 : 1;
        for (int i = 0; i < n; i++)
        {
            int slot = NewSlot(m.Params[i].Sym);
            int regIdx = baseRegIdx + i;                 // index in arg sequence
            if (regIdx < RegArgs.Length)
            {
                int reg = RegArgs[regIdx];
                em.Store64(5, -8 * (slot + 1), reg);
            }
            else
            {
                int tmp = arch == Arch.X86 ? 0 : 10;   // i386: eax scratch
                em.Load64(tmp, 5, Abi.StackArgDisp(arch, regIdx));
                em.Store64(5, -8 * (slot + 1), tmp);
            }
        }
        // stack trace push (clobbers rcx/rdx/r10 — all dead by now)
        int tr = arch == Arch.X86 ? 0 : 10;   // trace scratch: eax on i386, r10 elsewhere
        em.Load64Rip(1, "d_tdepth");
        em.MovRI(tr, 8000);
        em.CmpRR(1, tr);
        em.Jcc("ae", "rt_throw_so");
        em.LeaRip(2, "d_trace");
        em.ShlRI(1, 4);
        em.AddRR(2, 1);
        em.Mov32RI(tr, m.Id);
        em.Store32(2, 0, tr);
        em.Store64(2, 8, 5);           // rbp / fp
        em.Load64Rip(1, "d_tdepth");
        em.AddRI(1, 1);
        em.Store64Rip("d_tdepth", 1);
    }

    void CompileCtorPreamble(MethodSymbol m)
    {
        if (m.ThisCtor != null)
        {
            EmitArgsStatic(m.Decl.BaseArgs, null);
            LoadThis();
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, m.ThisCtor));
            return;
        }
        var baseCtor = m.BaseCtor ?? ImageBuilder.GetDefaultCtor(im, curClass.Base);
        if (baseCtor != null)
        {
            EmitArgsStatic(m.Decl.BaseArgs ?? new List<Expr>(), null);
            LoadThis();
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, baseCtor));
        }
        foreach (var f in curClass.Fields)
        {
            if (f.IsStatic) continue;
            Expr init = f.Decl?.Init ?? f.AutoInitExpr;
            if (init == null) continue;
            LoadThis();
            em.Push(0);
            Eval(init);
            em.Pop(1);
            em.TestRR(1, 1);
            em.Jcc("e", "rt_throw_null");
            StorePrimField(1, f.Offset, f.Type);
        }
    }

    readonly Arch arch;                    // target architecture
    readonly int[] RegArgs;                // Abi.ArgRegs(arch): [0]=receiver, [i+1]=arg i

    void EpilogueAndRet()
    {
        em.Load64Rip(1, "d_tdepth");
        em.SubRI(1, 1);
        em.Store64Rip("d_tdepth", 1);
        em.MovRR(4, 5);
        em.Pop(5);
        em.Ret();
    }

    void FinishFrame()
    {
        int frame = (8 * slotCount + 15) / 16 * 16;
        if (frame == 0) frame = 16;
        if (framePatchPos >= 0 && frame > 0x7FFFFFF0 == false)
        {
            byte[] b = em.B.ToArray();
            if (arch == Arch.Arm64)
            {
                // rewrite the placeholder word as: sub sp, sp, #frame (imm12, unscaled)
                if (frame > 4095) throw new Exception($"frame size {frame} exceeds the A64 imm12 limit (4095)");
                uint word = 0xD1000000u | ((uint)frame << 10) | (31u << 5) | 31u;
                b = BitConverter.GetBytes(word).Concat(BitConverter.GetBytes(0u)).ToArray();
                for (int i = 0; i < 4; i++) em.B[framePatchPos + i] = b[i];
            }
            else
            {
                b[framePatchPos] = (byte)frame;
                b[framePatchPos + 1] = (byte)(frame >> 8);
                b[framePatchPos + 2] = (byte)(frame >> 16);
                b[framePatchPos + 3] = (byte)(frame >> 24);
                // write back
                for (int i = 0; i < 4; i++) em.B[framePatchPos + i] = b[framePatchPos + i];
            }
        }
        framePatchPos = -1;
    }

    void LoadThis() => em.Load64(0, 5, SlotDisp(curMethod.ThisSym()));

    // ============ statements ============
    public void CompileStmt(Stmt s)
    {
        switch (s)
        {
            case Block b: foreach (var st in b.Stmts) CompileStmt(st); break;
            case VarStmt v: CompileVarStmt(v); break;
            case ExprStmt e: Eval(e.Expr); break;
            case IfStmt i: CompileIf(i); break;
            case WhileStmt w: CompileWhile(w); break;
            case DoWhileStmt d: CompileDoWhile(d); break;
            case ForStmt f: CompileFor(f); break;
            case ForeachStmt fe: CompileForeach(fe); break;
            case ReturnStmt r: CompileReturn(r); break;
            case BreakStmt:
                if (loops.Count == 0) throw new Exception("break outside loop");
                BreakViaFinally(loops[^1].breakLabel, loops[^1].contLabel, true);
                break;
            case ContinueStmt:
                if (loops.Count == 0) throw new Exception("continue outside loop");
                BreakViaFinally(loops[^1].breakLabel, loops[^1].contLabel, false);
                break;
            case ThrowStmt t: CompileThrow(t); break;
            case TryStmt t: CompileTry(t); break;
            case SwitchStmt sw: CompileSwitch(sw); break;
            default: throw new Exception("codegen: unsupported stmt " + s.GetType().Name);
        }
    }

    void CompileVarStmt(VarStmt v)
    {
        for (int i = 0; i < v.Vars.Count; i++)
        {
            var (name, span, init) = v.Vars[i];
            var sym = v.Syms[i];
            int slot = NewSlot(sym);
            if (init != null)
            {
                Eval(init);
                em.Store64(5, -8 * (slot + 1), 0);
            }
        }
    }

    void CompileIf(IfStmt i)
    {
        Eval(i.Cond);
        em.TestRR(0, 0);
        if (i.Else != null)
        {
            string elseL = L("else"), endL = L("endif");
            em.Jcc("e", elseL);
            CompileStmt(i.Then);
            em.Jmp(endL);
            em.Label(elseL);
            CompileStmt(i.Else);
            em.Label(endL);
        }
        else
        {
            string endL = L("endif");
            em.Jcc("e", endL);
            CompileStmt(i.Then);
            em.Label(endL);
        }
    }

    void CompileWhile(WhileStmt w)
    {
        string top = L("while"), end = L("wend");
        em.Label(top);
        Eval(w.Cond);
        em.TestRR(0, 0);
        em.Jcc("e", end);
        loops.Add((end, top));
        CompileStmt(w.Body);
        loops.RemoveAt(loops.Count - 1);
        em.Jmp(top);
        em.Label(end);
    }

    void CompileDoWhile(DoWhileStmt d)
    {
        string body = L("dobody"), cond = L("docond"), end = L("dend");
        em.Label(body);
        loops.Add((end, cond));
        CompileStmt(d.Body);
        loops.RemoveAt(loops.Count - 1);
        em.Label(cond);
        Eval(d.Cond);
        em.TestRR(0, 0);
        em.Jcc("ne", body);
        em.Label(end);
    }

    void CompileFor(ForStmt f)
    {
        if (f.Init != null) CompileStmt(f.Init);
        string top = L("for"), step = L("fstep"), end = L("fend");
        em.Label(top);
        if (f.Cond != null)
        {
            Eval(f.Cond);
            em.TestRR(0, 0);
            em.Jcc("e", end);
        }
        loops.Add((end, step));
        CompileStmt(f.Body);
        loops.RemoveAt(loops.Count - 1);
        em.Label(step);
        if (f.Step != null) Eval(f.Step);
        em.Jmp(top);
        em.Label(end);
    }

    void CompileForeach(ForeachStmt fe)
    {
        var varSym = fe.VarSym;
        int varSlot = NewSlot(varSym);
        int idxSlot = NewSlot(fe.HiddenIdx);
        int lenSlot = NewSlot(fe.HiddenLen);
        string top = L("fe"), cont = L("festep"), end = L("fend");

        if (fe.EnumKind == 1 || fe.EnumKind == 2)
        {
            int seqSlot = NewSlot(new LocalSymbol { Name = "$seq", Type = Analyzer.TObject, IsTemp = true });
            Eval(fe.Sequence);
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_null");
            em.Store64(5, -8 * (seqSlot + 1), 0);
            em.Load64(0, 5, -8 * (seqSlot + 1));
            em.Load64(1, 0, 8);                     // len
            em.Store64(5, -8 * (lenSlot + 1), 1);
            em.XorRR(2, 2);
            em.Store64(5, -8 * (idxSlot + 1), 2);
            em.Label(top);
            em.Load64(0, 5, -8 * (idxSlot + 1));
            em.Load64(1, 5, -8 * (lenSlot + 1));
            em.CmpRR(0, 1);
            em.Jcc("ge", end);
            // load element
            em.Load64(2, 5, -8 * (seqSlot + 1));    // seq
            em.Load64(3, 5, -8 * (idxSlot + 1));    // idx
            if (fe.EnumKind == 1)
            {
                var at = SeqArrayType(fe) ?? throw new Exception("foreach: not an array");
                int sz = ImageBuilder.ElemSize(at.Elem);
                int shift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
                if (shift > 0) em.ShlRI(3, shift);
                em.AddRR(2, 3);
                LoadElemBySize(0, 2, 16, at.Elem);
            }
            else
            {
                em.ShlRI(3, 1);
                em.AddRR(2, 3);
                em.Movzx16(0, 2, 16);               // char
            }
            StoreForeachVar(fe, varSlot);
            loops.Add((end, cont));
            CompileStmt(fe.Body);
            loops.RemoveAt(loops.Count - 1);
            em.Label(cont);
            em.Load64(0, 5, -8 * (idxSlot + 1));
            em.AddRI(0, 1);
            em.Store64(5, -8 * (idxSlot + 1), 0);
            em.Jmp(top);
            em.Label(end);
            return;
        }

        // IEnumerable
        int enumSlot = NewSlot(fe.HiddenEnum);
        // enumerator = seq.GetEnumerator()
        Eval(fe.Sequence);
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        var gm = fe.GetEnumeratorMethod;
        if (gm != null && gm.VtSlot >= 0)
        {
            em.MovRR(1, 0);                          // rcx = obj
            em.MovRR(7, 1);                          // rdi = receiver — callees expect `this` in RDI
            em.Load64(0, 1, 0);
            em.CallMem(0, 8 + gm.VtSlot * 8);
        }
        else if (gm != null)
        {
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, gm));
        }
        else
        {
            // interface dispatch: GetEnumerator slot on IEnumerable
            IfaceCall(fe.Sequence, an.IEnumerableClass, FindIfaceMethod(an.IEnumerableClass, "GetEnumerator", 0));
        }
        em.Store64(5, -8 * (enumSlot + 1), 0);
        em.Label(top);
        // MoveNext()
        em.Load64(0, 5, -8 * (enumSlot + 1));
        IfaceCallLoaded(0, an.IEnumeratorClass, FindIfaceMethod(an.IEnumeratorClass, "MoveNext", 0));
        em.TestRR(0, 0);
        em.Jcc("e", end);
        // var = (vartype) Current
        em.Load64(0, 5, -8 * (enumSlot + 1));
        IfaceCallLoaded(0, an.IEnumeratorClass, FindIfaceMethod(an.IEnumeratorClass, "get_Current", 0));
        if (varSym.Type is ClassType ct && ct.Sym != an.ObjectClass)
        {
            // runtime checked downcast
            em.MovRR(3, 0);                          // save
            em.TestRR(0, 0);
            string okL = L("feok");
            em.Jcc("e", okL);                        // null passes
            em.MovRR(7, 0);
            em.LeaRip(6, $"d_ti_{ImageBuilder.Sanitize(ct.Sym.QualifiedName)}");
            em.Call("rt_isinstance");
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_cast");
            em.Label(okL);
            em.MovRR(0, 3);
        }
        em.Store64(5, -8 * (varSlot + 1), 0);
        loops.Add((end, cont));
        CompileStmt(fe.Body);
        loops.RemoveAt(loops.Count - 1);
        em.Label(cont);
        em.Jmp(top);
        em.Label(end);
    }

    void LoadElemBySize(int dst, int addrReg, int disp, SType elem)
    {
        if (elem == Analyzer.TInt) em.MovsxdMem(dst, addrReg, disp);
        else if (elem == Analyzer.TChar) em.Movzx16(dst, addrReg, disp);
        else if (elem == Analyzer.TBool) em.Movzx8(dst, addrReg, disp);
        else em.Load64(dst, addrReg, disp);
    }

    ArrayType SeqArrayType(ForeachStmt fe) => fe.Sequence.Type as ArrayType;
    MethodSymbol FindIfaceMethod(ClassSymbol iface, string name, int arity) =>
        iface?.Methods.FirstOrDefault(m => m.Name == name && m.Params.Count == arity);

    void StoreForeachVar(ForeachStmt fe, int varSlot)
    {
        var vt = fe.VarSym.Type;
        if (fe.EnumKind == 1)
        {
            var elem = SeqArrayType(fe).Elem;
            if (vt == Analyzer.TObject && elem is PrimType)
            {
                BoxValue(0, elem);
            }
        }
        em.Store64(5, -8 * (varSlot + 1), 0);
    }

    void CompileReturn(ReturnStmt r)
    {
        if (r.Value != null) Eval(r.Value);
        ReturnViaFinally();
    }

    void CompileThrow(ThrowStmt t)
    {
        if (t.Rethrow)
        {
            // rethrow the exception bound in the nearest catch var (stored by Try dispatch)
            em.Load64Rip(0, "d_exc");
        }
        else
        {
            Eval(t.Value);
        }
        em.Jmp("rt_throw_sable");
    }

    void CompileSwitch(SwitchStmt sw)
    {
        string after = L("swend");
        string defaultL = sw.HasDefault ? L("swdefault") : after;
        var bodyLabels = new List<string>();
        foreach (var _ in sw.Sections) bodyLabels.Add(L("swcase"));
        Eval(sw.Subject);
        int subjSlot = NewSlot(new LocalSymbol { Name = "$subj", Type = sw.Subject.Type, IsTemp = true });
        em.Store64(5, -8 * (subjSlot + 1), 0);
        bool isEnum = sw.Subject.Type is ClassType cet && cet.Sym.IsEnum;
        bool isStr = sw.Subject.Type == Analyzer.TString;
        var pending = new List<(string target, List<Action>)>();
        for (int si = 0; si < sw.Sections.Count; si++)
        {
            var (cases, body) = sw.Sections[si];
            string bl = cases.Count == 0 ? defaultL : bodyLabels[si];
            foreach (var c in cases)
            {
                em.Load64(0, 5, -8 * (subjSlot + 1));
                if (isEnum)
                {
                    var me = (MemberExpr)c;
                    em.TestRR(0, 0);
                    em.Jcc("e", "rt_throw_null");
                    em.LeaRip(1, SfSym(me.Field));
                    em.CmpRR(0, 1);
                    em.Jcc("e", bl);
                }
                else if (isStr)
                {
                    string lit = ((LitExpr)c).StrVal;
                    em.Push(0);
                    em.LeaRip(6, $"d_str_{im.StringIndex[lit]}");
                    em.Pop(7);
                    em.TestRR(7, 7);
                    em.Jcc("e", "rt_throw_null");
                    em.Load64(0, 7, 0);
                    em.CallMem(0, 8 + ImageBuilder.VtEquals * 8);
                    em.TestRR(0, 0);
                    em.Jcc("ne", bl);
                }
                else
                {
                    long v = (long)an.ConstEval(c)!;
                    em.CmpRI64(0, v);
                    em.Jcc("e", bl);
                }
            }
        }
        em.Jmp(defaultL);
        for (int si = 0; si < sw.Sections.Count; si++)
        {
            var (cases, body) = sw.Sections[si];
            if (cases.Count == 0) continue;   // default-only section: entered via defaultL below
            em.Label(bodyLabels[si]);
            CompileStmt(body);
            em.Jmp(after);
        }
        if (sw.HasDefault)
        {
            em.Label(defaultL);
            var (dcases, dbody) = sw.Sections.Last(s => s.Cases.Count == 0);
            loops.Add((after, loops.Count > 0 ? loops[^1].contLabel : null));
            CompileStmt(dbody);
            loops.RemoveAt(loops.Count - 1);
        }
        em.Label(after);
    }
}
