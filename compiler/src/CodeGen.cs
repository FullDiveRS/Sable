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
        sl = slotCount;
        slotCount += Math.Max(1, s.FrameSlots);       // struct locals occupy multiple slots
        slotOf[s] = sl;
        return sl;
    }
    int SlotDisp(LocalSymbol s) => -8 * (NewSlot(s) + 1);
    int SlotDispOf(LocalSymbol s) => slotOf.TryGetValue(s, out int sl) ? -8 * (sl + 1) : throw new Exception("temp slot missing");
    int TempSlot(object key, LocalSymbol proto)
    {
        if (nodeTemps.TryGetValue(key, out int sl)) return sl;
        sl = slotCount;
        slotCount += Math.Max(1, proto.FrameSlots);
        nodeTemps[key] = sl;
        proto.Slot = sl;
        return sl;
    }

    // ---------------- struct helpers ----------------
    protected bool IsStructType(SType t) => t is ClassType ct && ct.Sym.IsStruct;
    int StructSize(SType t) => ((ClassType)t).Sym.InstanceSize;
    int SlotsFor(int bytes) => Math.Max(1, (bytes + 7) / 8);
    LocalSymbol StructProto(string name, SType t) => new LocalSymbol { Name = name, Type = t, IsTemp = true, FrameSlots = SlotsFor(StructSize(t)) };
    LocalSymbol curRetBuf;                                // non-null for struct-returning methods

    // copy `size` bytes from [src] to [dst] (clobbers rt ABI arg regs + rax)
    void EmitMemCopy(int dstReg, int srcReg, int size)
    {
        int[] ra = Abi.RtArgRegs(arch);   // private runtime ABI — NOT the user-call ArgRegs
        if (dstReg != ra[0]) em.MovRR(ra[0], dstReg);
        if (srcReg != ra[1]) em.MovRR(ra[1], srcReg);
        em.MovRI(ra[2], size);
        em.Call("rt_memcpy");
    }

    // rax = address of the frame buffer at slot base disp
    void AddrOfSlot(int dst, int disp)
    {
        em.MovRR(dst, 5);
        em.AddRI(dst, disp);
    }

    // zero a frame range at [rbp+disp .. +size) (clobbers rax)
    void ZeroFrameRange(int disp, int size)
    {
        em.XorRR(0, 0);
        int off = 0;
        while (size - off >= 8) { em.Store64(5, disp + off, 0); off += 8; }
        if (size - off >= 4) { em.Store32(5, disp + off, 0); off += 4; }
        if (size - off >= 2) { em.Store16(5, disp + off, 0); off += 2; }
        if (size - off >= 1) em.Store8(5, disp + off, 0);
    }

    // hidden struct-return register handling: point the sret register at a
    // frame temp right before the call; afterwards rax = temp address.
    bool StructCallBegin(object key, MethodSymbol m, out int disp)
    {
        disp = 0;
        if (!(m.RetType is ClassType rt && rt.Sym.IsStruct)) return false;
        var proto = StructProto("$ret", m.RetType);
        int sl = TempSlot(key, proto);
        disp = -8 * (sl + 1);
        int sr = Abi.SretReg(arch);
        em.MovRR(sr, 5);
        em.AddRI(sr, disp);
        return true;
    }
    void StructCallEnd(int disp)
    {
        em.MovRR(0, 5);
        em.AddRI(0, disp);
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
            CopyStructReturn(m);
            EpilogueAndRet();
            FinishFrame();
            return;
        }
        if (m.Decl.Body != null)
        {
            CompileStmt(m.Decl.Body);
            CopyStructReturn(m);  // falls off end: void or checked by analyzer
            EpilogueAndRet();
        }
        FinishFrame();
    }

    // struct-returning methods copy the result (rax = source address) into the
    // caller-provided buffer saved in the prologue
    void CopyStructReturn(MethodSymbol m)
    {
        if (curRetBuf == null) return;
        int disp = SlotDispOf(curRetBuf);
        int[] ra = Abi.RtArgRegs(arch);
        em.Load64(ra[0], 5, disp);                 // dst = caller buffer
        em.MovRR(ra[1], 0);                        // src = rax
        em.MovRI(ra[2], StructSize(m.RetType));
        em.Call("rt_memcpy");
        em.Load64(0, 5, disp);                     // rax = buffer (convention)
    }

    public void CompileAccessor(ClassSymbol c, PropSym p, bool isGet)
    {
        var m = isGet ? p.Getter : p.Setter;
        curClass = c; curMethod = m;
        slotOf = new(); slotCount = 0;
        MethodPrologue(m);
        Block body = isGet ? (p.Decl?.GetBody) : (p.Decl?.SetBody);
        if (body != null) CompileStmt(body);
        CopyStructReturn(m);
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
                if (IsStructType(f.Type))
                {
                    // struct field: copy [rax] -> [this+off]
                    int[] ra = Abi.RtArgRegs(arch);
                    em.MovRR(ra[1], 0);                  // src
                    em.MovRR(ra[0], 1);                  // dst = this
                    em.AddRI(ra[0], off);
                    em.MovRI(ra[2], StructSize(f.Type));
                    em.Call("rt_memcpy");
                }
                else StoreTypedField(1, off, f.Type);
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
            if (RegArgs.Length == 0)
            {
                // i386: args are on the stack — push the receiver on top
                em.Load64(0, 5, -8 * (objSlot + 1));
                em.Push(0);
            }
            else
            {
                RestoreArgs(args);
                em.Load64(Abi.ReceiverReg(arch), 5, -8 * (objSlot + 1));   // this = obj
            }
            if (ec.Ctor != null) em.Call(ImageBuilder.FnLabel(im, ec.Ctor));
            if (RegArgs.Length == 0) CleanupStackArgs(AssignArgWords(args, hasReceiver: true), args);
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
        if (arch == Arch.Arm32)
        {
            // push {r11(fp), r14(lr)}; mov r11, sp — [fp+8] = first stack word
            EmitA32(0xE92D4C00u);
            EmitA32(0xE1A0B00Du);
        }
        else
        {
            em.Push(5);                // push rbp
            em.MovRR(5, 4);            // mov rbp, rsp
        }
        // struct return: the caller passes the destination buffer in the sret
        // register (r10/x64, x8/A64, reg6/i386+arm32) — save it FIRST, before
        // the rsp-alignment below clobbers it.
        curRetBuf = null;
        if (m.RetType is ClassType rtv && rtv.Sym.IsStruct)
        {
            curRetBuf = StructProto("$retbuf", m.RetType);
            int rb = NewSlot(curRetBuf);
            em.Store64(5, -8 * (rb + 1), Abi.SretReg(arch));
        }
        if (arch == Arch.X64) { em.MovRI(10, -16); em.AndRR(4, 10); }   // align rsp (arm64: sp stays aligned; x86: 4-byte alignment suffices)
        // reserve the frame (patched in FinishFrame)
        if (arch == Arch.Arm64)
        {
            framePatchPos = (int)em.B.Count;
            em.EmitI32(0);                    // placeholder word: sub sp, sp, #frame
        }
        else if (arch == Arch.Arm32)
        {
            framePatchPos = (int)em.B.Count;
            EmitA32(0xE300C000u | ((uint)IP_A32 << 12));   // movw ip, #frame (patched)
            EmitA32(0xE340C000u | ((uint)IP_A32 << 12));   // movt ip, #frame
            EmitA32(0xE04DD00Cu);                          // sub sp, sp, ip
        }
        else
        {
            if (arch == Arch.X64) em.B.Add(0x48);   // REX.W — x86-64 only; plain 81 /5 on i386
            em.B.Add(0x81); em.B.Add(0xEC);
            framePatchPos = (int)em.B.Count;
            em.EmitI32(0);
        }
        // spill `this` for instance methods (register-based archs: the
        // receiver register; i386: stack word 0).
        // NOTE: must happen before the stack-trace push below, which clobbers
        // rcx/rdx — live arg registers for methods with >= 3 parameters.
        if (!m.IsStatic)
        {
            int thisSlot = NewSlot(m.ThisSym());
            if (RegArgs.Length == 0)
            {
                int tmp = 0;
                em.Load64(tmp, 5, Abi.StackArgDisp(arch, 0));
                em.Store64(5, -8 * (thisSlot + 1), tmp);
            }
            else em.Store64(5, -8 * (thisSlot + 1), Abi.ReceiverReg(arch));
        }
        // spill params. Wide params (long/double on the 32-bit backends)
        // occupy two consecutive words of the arg sequence: register args
        // arrive in a register pair, stack args in two stack words (lo first).
        int n = m.Params.Count;
        int baseRegIdx = m.IsStatic ? 0 : 1;
        int[] paramSlots = new int[n];
        for (int i = 0; i < n; i++)
        {
            var ps = m.Params[i].Sym;
            int slot = NewSlot(ps);
            paramSlots[i] = slot;
            bool wideParam = Wide(ps.Type);
            int regIdx = baseRegIdx + i;                 // index in arg sequence (words)
            if (regIdx < RegArgs.Length)
            {
                int reg = RegArgs[regIdx];
                em.Store64(5, -8 * (slot + 1), reg);
                if (wideParam) em.Store64(5, -8 * (slot + 1) + 4, RegArgs[regIdx + 1]);
            }
            else
            {
                int tmp = arch == Arch.X86 ? 0 : 10;   // i386: eax scratch
                em.Load64(tmp, 5, Abi.StackArgDisp(arch, regIdx));
                em.Store64(5, -8 * (slot + 1), tmp);
                if (wideParam)
                {
                    em.Load64(tmp, 5, Abi.StackArgDisp(arch, regIdx) + 4);
                    em.Store64(5, -8 * (slot + 1) + 4, tmp);
                }
            }
        }
        // struct params arrive as a pointer to the caller's temp; by-value
        // semantics need a private copy in this frame (ref params alias).
        // Runs AFTER all spills: the copies clobber the arg registers.
        for (int i = 0; i < n; i++)
        {
            if (!IsStructType(m.Params[i].Sym.Type) || m.Params[i].Sym.IsRefParam) continue;
            int size = StructSize(m.Params[i].Sym.Type);
            var bufProto = StructProto("$pbuf" + i, m.Params[i].Sym.Type);
            int bufSlot = NewSlot(bufProto);
            int bufDisp = -8 * (bufSlot + 1);
            int slotDisp = -8 * (paramSlots[i] + 1);
            int[] ra = Abi.RtArgRegs(arch);
            AddrOfSlot(ra[0], bufDisp);                      // dst = my buffer
            em.Load64(ra[1], 5, slotDisp);                   // src = caller temp
            em.MovRI(ra[2], size);
            em.Call("rt_memcpy");
            AddrOfSlot(0, bufDisp);                          // slot = &my buffer
            em.Store64(5, slotDisp, 0);
        }
        // stack trace push (clobbers rcx/rdx/r10 — all dead by now; the
        // retbuf register was saved at the very top of the prologue)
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
            PlaceReceiver(0);
            em.Call(ImageBuilder.FnLabel(im, m.ThisCtor));
            if (RegArgs.Length == 0) CleanupStackArgs(AssignArgWords(m.Decl.BaseArgs, hasReceiver: true), m.Decl.BaseArgs);
            return;
        }
        var baseCtor = m.BaseCtor ?? ImageBuilder.GetDefaultCtor(im, curClass.Base);
        if (baseCtor != null)
        {
            var baseArgs = m.Decl.BaseArgs ?? new List<Expr>();
            EmitArgsStatic(baseArgs, null);
            LoadThis();
            PlaceReceiver(0);
            em.Call(ImageBuilder.FnLabel(im, baseCtor));
            if (RegArgs.Length == 0) CleanupStackArgs(AssignArgWords(baseArgs, hasReceiver: true), baseArgs);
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
            if (IsStructType(f.Type))
            {
                int[] ra = Abi.RtArgRegs(arch);
                em.MovRR(ra[1], 0);                   // src = rax
                em.MovRR(ra[0], 1);                   // dst = this + off
                em.AddRI(ra[0], f.Offset);
                em.MovRI(ra[2], StructSize(f.Type));
                em.Call("rt_memcpy");
            }
            else StoreTypedField(1, f.Offset, f.Type);
        }
    }

    readonly Arch arch;                    // target architecture
    readonly int[] RegArgs;                // Abi.ArgRegs(arch): [0]=receiver, [i+1]=arg i

    void EpilogueAndRet()
    {
        em.Load64Rip(1, "d_tdepth");
        em.SubRI(1, 1);
        em.Store64Rip("d_tdepth", 1);
        if (arch == Arch.Arm32)
        {
            // mov sp, r11; pop {r11, pc} — restores sp and returns
            EmitA32(0xE1A0D00Bu);
            EmitA32(0xE8BD8C00u);
        }
        else
        {
            em.MovRR(4, 5);
            em.Pop(5);
            em.Ret();
        }
    }

    // raw A32 word emission (frame patch sites)
    const int IP_A32 = 12;   // real r12 (A32 intra-call scratch)
    void EmitA32(uint w)
    {
        em.B.Add((byte)w); em.B.Add((byte)(w >> 8)); em.B.Add((byte)(w >> 16)); em.B.Add((byte)(w >> 24));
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
            else if (arch == Arch.Arm32)
            {
                // patch the movw/movt immediates: imm16 = frame
                uint lo = (uint)(frame & 0xFFFF), hi = (uint)((frame >> 16) & 0xFFFF);
                uint movw = 0xE3000000u | (((lo >> 12) & 0xF) << 16) | ((uint)IP_A32 << 12) | (lo & 0xFFF);
                uint movt = 0xE3400000u | (((hi >> 12) & 0xF) << 16) | ((uint)IP_A32 << 12) | (hi & 0xFFF);
                for (int i = 0; i < 4; i++) em.B[framePatchPos + i] = (byte)(movw >> (8 * i));
                for (int i = 0; i < 4; i++) em.B[framePatchPos + 4 + i] = (byte)(movt >> (8 * i));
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
            if (IsStructType(sym.Type)) sym.FrameSlots = SlotsFor(StructSize(sym.Type));
            int slot = NewSlot(sym);
            int disp = -8 * (slot + 1);
            if (IsStructType(sym.Type))
            {
                int size = StructSize(sym.Type);
                ZeroFrameRange(disp, size);
                if (init != null)
                {
                    Eval(init);                        // rax = source address
                    int[] ra = Abi.RtArgRegs(arch);
                    em.MovRR(ra[1], 0);
                    AddrOfSlot(ra[0], disp);
                    em.MovRI(ra[2], size);
                    em.Call("rt_memcpy");
                }
                continue;
            }
            if (init != null)
            {
                Eval(init);
                StoreValMem(5, disp, sym.Type);        // pair-aware store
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
        // struct loop variables occupy a full struct-sized frame buffer
        if (fe.EnumKind == 1 && IsStructType(varSym.Type))
        {
            var at0 = SeqArrayType(fe);
            if (at0 != null) varSym.FrameSlots = SlotsFor(StructSize(varSym.Type));
        }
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
                if (at.Elem is ClassType cts && cts.Sym.IsStruct)
                {
                    // struct element: copy into the loop-variable buffer
                    int shift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
                    if (shift > 0) em.ShlRI(3, shift);
                    em.AddRR(2, 3);
                    em.AddRI(2, 16);                       // r2 = element address
                    int[] ra = Abi.RtArgRegs(arch);
                    em.MovRR(ra[1], 2);                    // src
                    AddrOfSlot(ra[0], -8 * (varSlot + 1)); // dst = loop var buffer
                    em.MovRI(ra[2], StructSize(at.Elem));
                    em.Call("rt_memcpy");
                }
                else
                {
                    int shift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
                    if (shift > 0) em.ShlRI(3, shift);
                    em.AddRR(2, 3);
                    LoadElemBySize(0, 2, 16, at.Elem);
                    StoreForeachVar(fe, varSlot);
                }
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
            // string: load char element
            em.ShlRI(3, 1);
            em.AddRR(2, 3);
            em.Movzx16(0, 2, 16);               // char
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
            if (RegArgs.Length == 0)
            {
                em.Push(1);                          // i386: this at [esp]
                em.Load64(0, 1, 0);                  // vtable
                em.CallMem(0, 8 + gm.VtSlot * 8);
                em.AddRI(4, 4);                      // caller cleans the receiver word
            }
            else
            {
                em.MovRR(7, 1);                      // rdi = receiver — callees expect `this` in RDI
                em.Load64(0, 1, 0);
                em.CallMem(0, 8 + gm.VtSlot * 8);
            }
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
        else LoadValMem(dst, addrReg, disp, elem);   // long/double: both halves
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
        StoreValMem(5, -8 * (varSlot + 1), fe.VarSym.Type);   // pair-aware
    }

    void CompileReturn(ReturnStmt r)
    {
        if (r.Value != null) Eval(r.Value);
        CopyStructReturn(curMethod);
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
        string outerCont = loops.Count > 0 ? loops[^1].contLabel : null;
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
                    if (RegArgs.Length == 0)
                    {
                        // i386: Equals is a compiled method — pass (this, other)
                        // as stack words, receiver on top
                        em.LeaRip(6, $"d_str_{im.StringIndex[lit]}");
                        em.Push(6);                        // arg: literal
                        em.Push(0);                        // receiver: subject (eax)
                        em.TestRR(0, 0);
                        em.Jcc("e", "rt_throw_null");
                        em.Load64(1, 4, 0);                // ecx = receiver ([esp])
                        em.Load64(1, 1, 0);                // ecx = vtable
                        em.CallMem(1, 8 + ImageBuilder.VtEquals * 8);
                        em.AddRI(4, 8);
                    }
                    else
                    {
                        em.Push(0);
                        em.LeaRip(6, $"d_str_{im.StringIndex[lit]}");
                        em.Pop(7);
                        em.TestRR(7, 7);
                        em.Jcc("e", "rt_throw_null");
                        em.Load64(0, 7, 0);
                        em.CallMem(0, 8 + ImageBuilder.VtEquals * 8);
                    }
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
            loops.Add((after, outerCont));    // `break` exits the switch, `continue` passes through
            CompileStmt(body);
            loops.RemoveAt(loops.Count - 1);
            em.Jmp(after);
        }
        if (sw.HasDefault)
        {
            em.Label(defaultL);
            var (dcases, dbody) = sw.Sections.Last(s => s.Cases.Count == 0);
            loops.Add((after, outerCont));
            CompileStmt(dbody);
            loops.RemoveAt(loops.Count - 1);
        }
        em.Label(after);
    }
}
