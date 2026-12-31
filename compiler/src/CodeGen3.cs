namespace Sablec;

// ---------------------------------------------------------------------------
// CodeGen part 3: assignment, inc/dec, interpolation, try/catch/finally,
// intrinsics, helpers.
// ---------------------------------------------------------------------------

public sealed partial class CodeGen
{
    // ================= assignment =================
    void EvalAssign(AssignExpr a)
    {
        // struct store: copy the whole value (rax = address)
        bool structStore = a.Target switch
        {
            NameExpr nn when nn.Lcl != null => IsStructType(nn.Lcl.Type),
            NameExpr nn2 when nn2.Fld != null => IsStructType(nn2.Fld.Type) && !nn2.Fld.IsStatic,
            MemberExpr mm => mm.Field != null && IsStructType(mm.Field.Type) && !mm.Field.IsStatic,
            IndexExpr ix => ix.IndexerProp == null && IsStructType(ix.Type),
            _ => false,
        };
        if (structStore && a.CompoundOp == null)
        {
            Eval(a.Value);                     // rax = source address
            em.Push(0);
            EmitAddressOf(a.Target);           // rax = destination address
            em.Pop(1);                         // rcx = source
            EmitMemCopy(0, 1, StructSize(a.Target.Type));
            return;
        }
        if (a.StringCompound)
        {
            LoadLValueVal(a.Target);         // current string -> rax
            em.Push(0);
            Eval(a.RightStr);
            em.Pop(7);                       // rdi = current
            em.MovRR(6, 0);                  // rsi = rhs
            em.Call(ConcatFn);
            StoreLValueVal(a.Target);
            return;
        }
        if (a.CompoundOp != null)
        {
            EvalCompoundAssign(a);
            return;
        }

        switch (a.Target)
        {
            case NameExpr n when n.Lcl != null:
                if (n.Lcl.IsRefParam)
                {
                    Eval(a.Value);
                    StoreThroughRefParam(n.Lcl);
                    return;
                }
                Eval(a.Value);
                StoreValMem(5, SlotDispOf(n.Lcl), n.Lcl.Type);
                return;
            case NameExpr n when n.Fld != null:
                StoreFieldSimple(n.Fld, a.Value, staticTarget: n.Fld.IsStatic);
                return;
            case NameExpr n when n.PropSym2 != null:
                StorePropertySimple(n.PropSym2, null, a.Value);
                return;
            case MemberExpr m when m.Field != null:
                StoreFieldSimple(m.Field, a.Value, staticTarget: m.Field.IsStatic, target: m.IsBareStatic ? null : m.Target);
                return;
            case MemberExpr m when m.PropAccess != null:
                StorePropertySimple(m.PropAccess, m.IsBareStatic ? null : m.Target, a.Value);
                return;
            case IndexExpr i:
                StoreIndex(i, a.Value);
                return;
            default:
                throw new Exception("codegen: bad assign target");
        }
    }

    void StoreFieldSimple(FieldSymbol f, Expr value, bool staticTarget, Expr target = null, bool fromRax = false)
    {
        if (staticTarget)
        {
            if (!fromRax) Eval(value);
            StoreStaticVal(f);
            return;
        }
        if (!fromRax)
        {
            if (target != null) Eval(target); else LoadThis();
            em.Push(0);
            Eval(value);
            em.Pop(1);                       // rcx = obj
        }
        else
        {
            em.MovRR(1, 0);                  // value in rax; obj already in rax? no: value moved aside
        }
        em.TestRR(1, 1);
        em.Jcc("e", "rt_throw_null");
        StoreTypedField(1, f.Offset, f.Type);
    }

    // legacy name kept for the non-wide paths
    void StorePrimField(int objReg, int off, SType t) => StoreTypedField(objReg, off, t);

    void StorePropertySimple(PropSym p, Expr target, Expr value)
    {
        var setter = p.Setter;
        bool isIndexer = p.IsIndexer;
        if (p.IsStatic)
        {
            Eval(value);
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, setter));
            return;
        }
        if (target != null) Eval(target); else LoadThis();
        em.Push(0);
        // value (and index) evaluation
        if (isIndexer)
        {
            var indexExpr = ((IndexExpr)(value is IndexExpr ? value : null)) ?? throw new Exception("codegen: indexer assign shape");
            // handled via StoreIndex instead
            throw new Exception("codegen: unreachable");
        }
        Eval(value);
        em.Pop(7);                           // rdi = obj
        em.MovRR(6, 0);                      // rsi = value
        em.TestRR(7, 7);
        em.Jcc("e", "rt_throw_null");
        CallWithStackArgs(setter, 7, 6);
    }

    void StoreIndex(IndexExpr i, Expr value)
    {
        if (i.IndexerProp != null)
        {
            var setter = i.IndexerProp.Setter;
            Eval(i.Target);
            em.Push(0);
            Eval(i.Index);
            em.Push(0);
            Eval(value);
            em.Pop(2);                       // rdx = value (arg2)
            em.Pop(6);                       // rsi = index (arg1)
            em.Pop(7);                       // rdi = obj
            em.TestRR(7, 7);
            em.Jcc("e", "rt_throw_null");
            CallWithStackArgs(setter, 7, 6, 2);
            return;
        }
        // array store
        Eval(i.Target);
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        em.Push(0);
        Eval(i.Index);
        em.Push(0);
        Eval(value);                         // value -> rax
        em.Pop(1);                           // rcx = index
        em.Pop(3);                           // rbx = arr
        em.MovRR(2, 0);                      // rdx = value
        int lenR = arch == Arch.X86 ? 6 : 10;
        em.Load64(lenR, 3, 8);               // len
        em.CmpRR(1, lenR);
        em.Jcc("ge", "rt_throw_oob");
        em.TestRR(1, 1);
        em.Jcc("s", "rt_throw_oob");
        var at = (ArrayType)i.Target.Type;
        int sz = ImageBuilder.ElemSize(at.Elem);
        // boxed store? storing prim into object[] handled by analyzer (BoxExpr inside value)
        int scaleShift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
        StoreElemTypedIdx(3, at.Elem, 1);
    }

    void EvalCompoundAssign(AssignExpr a)
    {
        string op = a.CompoundOp;
        var tt = a.Target.Type;
        switch (a.Target)
        {
            case NameExpr n when n.Lcl != null:
            {
                int disp = SlotDispOf(n.Lcl);
                LoadTyped(0, 5, disp, n.Lcl.Type);              // current (pair-aware)
                if (n.Lcl.IsRefParam) em.Load64(0, 0, 0);
                PushVal(a.CompoundPromoted);
                Eval(a.Value);
                PopValPair(1, 6, a.CompoundPromoted);            // (1,6) = current
                ApplyCompoundOp(op, tt, a.CompoundPromoted, inRaxIsValue: true);
                // result in (0[,2]); truncate to target type
                TruncateTo(tt);
                if (n.Lcl.IsRefParam) StoreThroughRefParam(n.Lcl);
                else StoreValMem(5, disp, n.Lcl.Type);
                return;
            }
            case NameExpr n when n.Fld != null:
            {
                var f = n.Fld;
                if (f.IsStatic)
                {
                    LoadStaticVal(f);
                    PushVal(a.CompoundPromoted);
                    Eval(a.Value);
                    PopValPair(1, 6, a.CompoundPromoted);
                    ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                    TruncateTo(tt);
                    StoreStaticVal(f);
                    return;
                }
                LoadThis();
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);                       // rcx = obj
                em.MovRR(3, 1);                  // rbx = obj
                em.TestRR(1, 1);
                em.Jcc("e", "rt_throw_null");
                LoadTyped(0, 1, f.Offset, f.Type);
                PushVal(a.CompoundPromoted);     // current
                Eval(a.Value);
                PopValPair(1, 6, a.CompoundPromoted);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                StoreTypedField(3, f.Offset, tt);
                return;
            }
            case MemberExpr m when m.Field != null:
            {
                var f = m.Field;
                if (f.IsStatic)
                {
                    LoadStaticVal(f);
                    PushVal(a.CompoundPromoted);
                    Eval(a.Value);
                    PopValPair(1, 6, a.CompoundPromoted);
                    ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                    TruncateTo(tt);
                    StoreStaticVal(f);
                    return;
                }
                Eval(m.Target);
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);
                em.MovRR(3, 1);
                em.TestRR(1, 1);
                em.Jcc("e", "rt_throw_null");
                LoadTyped(0, 1, f.Offset, f.Type);
                PushVal(a.CompoundPromoted);
                Eval(a.Value);
                PopValPair(1, 6, a.CompoundPromoted);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                StoreTypedField(3, f.Offset, tt);
                return;
            }
            case MemberExpr m when m.PropAccess != null:
            {
                var p = m.PropAccess;
                var objProto = new LocalSymbol { Name = "$obj", Type = Analyzer.TObject, IsTemp = true };
                int objSlot = TempSlot(a, objProto);
                Eval(m.IsBareStatic ? null : m.Target);
                em.Store64(5, -8 * (objSlot + 1), 0);
                // current = getter(obj)
                em.Load64(7, 5, -8 * (objSlot + 1));
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                CallWithStackArgs(p.Getter, 7);
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                em.MovRR(2, 0);                  // rdx = new value (arg2)
                em.Load64(7, 5, -8 * (objSlot + 1));
                // setter(obj, value): rdi=obj rsi=value
                em.MovRR(6, 2);
                em.Call(ImageBuilder.FnLabel(im, p.Setter));
                return;
            }
            case IndexExpr i:
            {
                var protoObj = new LocalSymbol { Name = "$obj2", Type = Analyzer.TObject, IsTemp = true };
                var protoIdx = new LocalSymbol { Name = "$idx", Type = Analyzer.TInt, IsTemp = true };
                int objSlot = TempSlot(("o", a), protoObj);
                int idxSlot = TempSlot(("i", a), protoIdx);
                Eval(i.Target);
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                em.Store64(5, -8 * (objSlot + 1), 0);
                Eval(i.Index);
                em.Store64(5, -8 * (idxSlot + 1), 0);
                // current = getter(obj, index)
                em.Load64(7, 5, -8 * (objSlot + 1));
                em.Load64(6, 5, -8 * (idxSlot + 1));
                CallWithStackArgs(i.IndexerProp.Getter, 7, 6);
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                em.MovRR(2, 0);
                em.Load64(7, 5, -8 * (objSlot + 1));
                em.Load64(6, 5, -8 * (idxSlot + 1));
                CallWithStackArgs(i.IndexerProp.Setter, 7, 6, 2);
                return;
            }
            default:
                throw new Exception("codegen: compound target");
        }
    }

    static Exception X86LongError() => new Exception(
        "--arch x86: long/double value arithmetic is not implemented yet " +
        "(the 64-bit value model needs a memory-backed redesign; the embedded stdlib requires it). " +
        "Encoder, ABI and ELF32 writer are in place — see ARCHITECTURE.md for the design notes.");

    // rcx = current, rax = value -> rax = current op value
    void ApplyCompoundOp(string op, SType targetType, SType promoted, bool inRaxIsValue)
    {
        bool isDouble = promoted == Analyzer.TDouble;
        bool isInt32 = targetType == Analyzer.TInt && promoted == Analyzer.TInt;
        if (Is32 && Wide(promoted))
        {
            // wide pair path: current pair in (1,6), value pair in (0,2)
            switch (op)
            {
                case "+": WideAdd(1, 6); break;
                case "-": WideSub(1, 6); break;
                case "*": WideMul(1, 6); break;
                case "/": WideDivMod(1, 6, false); break;
                case "%": WideDivMod(1, 6, true); break;
                default: throw new Exception("codegen: compound op " + op);
            }
            return;
        }
        if (Is32 && isDouble)
        {
            // double compound: current pair (1,6), value pair (0,2)
            switch (op)
            {
                case "+": WideDoubleLoad(1, 6); em.AddSD(0, 1); WideDoubleStoreBack(); break;
                case "-": WideDoubleLoad(1, 6); em.SubSD(0, 1); WideDoubleStoreBack(); break;
                case "*": WideDoubleLoad(1, 6); em.MulSD(0, 1); WideDoubleStoreBack(); break;
                case "/": WideDoubleLoad(1, 6); em.DivSD(0, 1); WideDoubleStoreBack(); break;
                default: throw new Exception("codegen: compound op " + op);
            }
            return;
        }
        switch (op)
        {
            case "+":
                if (isDouble) DoubleBin(0x58);
                else if (isInt32) { em.Add32RR(0, 1); }
                else em.AddRR(0, 1);
                break;
            case "-":
                if (isDouble) DoubleBinRev(0x5C);
                else if (isInt32) { em.MovRR(2, 0); em.MovRR(0, 1); em.Sub32RR(0, 2); }
                else { em.MovRR(2, 0); em.MovRR(0, 1); em.SubRR(0, 2); }
                break;
            case "*":
                if (isDouble) DoubleBin(0x59);
                else if (isInt32) { em.Imul32RR(0, 1); }
                else em.ImulRR(0, 1);
                break;
            case "/":
                if (isDouble) { DoubleBinRev(0x5E); }
                else if (isInt32) DivModCompound(false);
                else DivModCompound64(false);
                break;
            case "%":
                if (isInt32) DivModCompound(true);
                else DivModCompound64(true);
                break;
            default:
                throw new Exception("codegen: compound op " + op);
        }
        if (isInt32) em.MovsxdEax(0);
    }

    // compound / and % : current in reg1, value in reg0 -> reg0
    void DivModCompound(bool mod)
    {
        string done = L("cdivd"), normal = L("cdivn");
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_div0");
        em.CmpRI(0, -1);
        em.Jcc("ne", normal);
        em.Mov32RI(2, int.MinValue);
        em.Cmp32RR(1, 2);
        string notMin = L("cdivnm");
        em.Jcc("ne", notMin);
        if (mod) em.XorRR(0, 0); else em.Mov32RI(0, int.MinValue);
        em.MovsxdEax(0);
        em.Jmp(done);
        em.Label(notMin);
        em.Label(normal);
        if (arch == Arch.Arm64)
        {
            em.DivRR(0, 1);
            if (mod) em.ModRR(0, 1, 2);
        }
        else
        {
            em.MovRR(2, 0);                  // rcx = divisor
            em.MovRR(0, 1);                  // rax = dividend (current)
            em.Cdq32();                      // edx = sign(rax) — divisor already in rcx
            em.Idiv32(2);
            if (mod) em.MovRR(0, 2);         // remainder in edx
        }
        em.Label(done);
    }

    // compound 64-bit / and % : current in reg1, value in reg0 -> reg0 (64-bit archs)
    void DivModCompound64(bool mod)
    {
        if (Is32) { WideDivMod(1, 6, mod); return; }
        string done = L("cdivd64"), normal = L("cdivn64");
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_div0");
        em.CmpRI(0, -1);
        em.Jcc("ne", normal);
        em.MovRI(2, long.MinValue);
        em.CmpRR(1, 2);
        string notMin = L("cdivnm64");
        em.Jcc("ne", notMin);
        if (mod) em.XorRR(0, 0); else em.MovRI(0, long.MinValue);
        em.Jmp(done);
        em.Label(notMin);
        em.Label(normal);
        if (arch == Arch.Arm64)
        {
            em.DivRR(0, 1);
            if (mod) em.ModRR(0, 1, 2);
        }
        else
        {
            em.MovRR(2, 0);                  // rcx = divisor
            em.MovRR(0, 1);                  // rax = dividend
            em.Cqo();                        // rdx = sign(rax)
            em.Idiv(2);
            if (mod) em.MovRR(0, 2);
        }
        em.Label(done);
    }

    void TruncateTo(SType t)
    {
        if (t == Analyzer.TInt) em.MovsxdEax(0);
        else if (t == Analyzer.TDouble) { /* already double bits */ }
    }

    // ================= inc/dec =================
    void EvalIncDec(IncDecExpr e)
    {
        bool inc = e.Op == "++";
        var t = e.Type;
        bool wide = Is32 && Wide(t);
        // compute current+1 (or -1) with current in rcx (or pair (0,2) when
        // wide), result in rax (or pair (0,2))
        void ApplyOp()
        {
            if (wide)
            {
                if (t == Analyzer.TDouble)
                {
                    // d0 = current pair, d1 = 1.0
                    em.MovsdXmmFromGpr(0, 0);
                    em.Mov32RI(1, 0);
                    em.Mov32RI(2, unchecked((int)0x3FF00000));   // 1.0 bits (hi)
                    em.MovsdXmmFromGpr(1, 1);
                    if (inc) em.AddSD(0, 1); else em.SubSD(0, 1);
                    em.MovsdGprFromXmm(0, 0);
                }
                else
                {
                    if (inc) { em.AddRI(0, 1); Adc32Imm0(2); }
                    else { em.SubRI(0, 1); Sbb32Imm0(2); }
                }
                return;
            }
            if (t == Analyzer.TDouble)
            {
                em.MovsdXmmFromGpr(0, 1);
                em.MovRI(2, BitConverter.DoubleToInt64Bits(1.0));
                em.MovsdXmmFromGpr(1, 2);
                if (inc) em.AddSD(0, 1); else em.SubSD(0, 1);
                em.MovsdGprFromXmm(0, 0);
            }
            else if (t == Analyzer.TInt)
            {
                em.MovRR(0, 1);
                em.AddRI(0, inc ? 1 : -1);       // add/sub eax, 1 (all archs)
                em.MovsxdEax(0);
            }
            else
            {
                em.MovRR(0, 1);
                if (inc) em.AddRI(0, 1); else em.AddRI(0, -1);
            }
        }
        // load current into the value position (pair (0,2) when wide)
        void LoadCurWide(int baseReg, int disp, SType ty)
        {
            LoadValMem(0, baseReg, disp, ty);
        }

        switch (e.Operand)
        {
            case NameExpr n when n.Lcl != null:
            {
                int disp = SlotDispOf(n.Lcl);
                if (wide)
                {
                    LoadCurWide(5, disp, t);
                    if (n.Lcl.IsRefParam) { em.Load64(0, 0, 0); em.Load64(2, 0, 4); }
                    if (e.Prefix)
                    {
                        ApplyOp();
                        if (n.Lcl.IsRefParam) StoreThroughRefParam(n.Lcl);
                        else StoreValMem(5, disp, t);
                    }
                    else
                    {
                        PushVal(t);              // save old
                        ApplyOp();
                        if (n.Lcl.IsRefParam) StoreThroughRefParam(n.Lcl);
                        else StoreValMem(5, disp, t);
                        PopVal(0, t);            // result = old
                    }
                    return;
                }
                em.Load64(1, 5, disp);           // rcx = current
                if (n.Lcl.IsRefParam) em.Load64(1, 1, 0);
                if (e.Prefix)
                {
                    ApplyOp();
                    if (n.Lcl.IsRefParam) StoreThroughRefParam(n.Lcl);
                    else em.Store64(5, disp, 0);
                }
                else
                {
                    em.MovRR(2, 1);              // save old
                    ApplyOp();
                    if (n.Lcl.IsRefParam) StoreThroughRefParam(n.Lcl);
                    else em.Store64(5, disp, 0);
                    em.MovRR(0, 2);              // result = old
                }
                return;
            }
            case NameExpr n when n.Fld != null:
            {
                var f = n.Fld;
                if (f.IsStatic)
                {
                    if (wide)
                    {
                        LoadStaticVal(f);
                        if (e.Prefix) { ApplyOp(); StoreStaticVal(f); }
                        else { PushVal(t); ApplyOp(); StoreStaticVal(f); PopVal(0, t); }
                        return;
                    }
                    em.Load64Rip(1, SfSym(f));
                    if (e.Prefix) { ApplyOp(); em.Store64Rip(SfSym(f), 0); }
                    else { em.MovRR(2, 1); ApplyOp(); em.Store64Rip(SfSym(f), 0); em.MovRR(0, 2); }
                    return;
                }
                LoadThis();
                em.MovRR(3, 0);
                em.TestRR(3, 3);
                em.Jcc("e", "rt_throw_null");
                if (wide)
                {
                    LoadTyped(0, 3, f.Offset, f.Type);       // pair (0,2)
                    if (e.Prefix) { ApplyOp(); StoreTypedField(3, f.Offset, t); }
                    else { PushVal(t); ApplyOp(); StoreTypedField(3, f.Offset, t); PopVal(0, t); }
                    return;
                }
                LoadTyped(1, 3, f.Offset, f.Type);
                if (e.Prefix) { ApplyOp(); StorePrimField(3, f.Offset, t); }
                else { em.MovRR(2, 1); ApplyOp(); StorePrimField(3, f.Offset, t); em.MovRR(0, 2); }
                return;
            }
            case MemberExpr m when m.Field != null:
            {
                var f = m.Field;
                if (f.IsStatic)
                {
                    if (wide)
                    {
                        LoadStaticVal(f);
                        if (e.Prefix) { ApplyOp(); StoreStaticVal(f); }
                        else { PushVal(t); ApplyOp(); StoreStaticVal(f); PopVal(0, t); }
                        return;
                    }
                    em.Load64Rip(1, SfSym(f));
                    if (e.Prefix) { ApplyOp(); em.Store64Rip(SfSym(f), 0); }
                    else { em.MovRR(2, 1); ApplyOp(); em.Store64Rip(SfSym(f), 0); em.MovRR(0, 2); }
                    return;
                }
                Eval(m.Target);
                em.MovRR(3, 0);
                em.TestRR(3, 3);
                em.Jcc("e", "rt_throw_null");
                if (wide)
                {
                    LoadTyped(0, 3, f.Offset, f.Type);       // pair (0,2)
                    if (e.Prefix) { ApplyOp(); StoreTypedField(3, f.Offset, t); }
                    else { PushVal(t); ApplyOp(); StoreTypedField(3, f.Offset, t); PopVal(0, t); }
                    return;
                }
                LoadTyped(1, 3, f.Offset, f.Type);
                if (e.Prefix) { ApplyOp(); StorePrimField(3, f.Offset, t); }
                else { em.MovRR(2, 1); ApplyOp(); StorePrimField(3, f.Offset, t); em.MovRR(0, 2); }
                return;
            }
            default:
                throw new Exception("codegen: ++/-- target");
        }
    }

    // ================= interpolation =================
    void EvalInterp(InterpExpr e)
    {
        // acc = "" ; for each part: acc = Concat(acc, part)
        em.LeaRip(0, $"d_str_{StrIdx("")}");
        foreach (var (text, hole) in e.Parts)
        {
            em.Push(0);
            if (hole != null)
            {
                Eval(hole);
                EmitStrConvert(hole.Type);
            }
            else
            {
                // (fall through to the shared concat below)
            }
            {
                em.LeaRip(0, $"d_str_{StrIdx(text)}");
            }
            if (RegArgs.Length == 0)
            {
                em.Push(0);                  // i386: right part on top of left
                em.Call(ConcatFn);
                em.AddRI(4, 8);
            }
            else
            {
                em.Pop(7);
                em.MovRR(6, 0);
                em.Call(ConcatFn);
            }
        }
    }

    // value in (rax[,edx]) of type t -> string in rax.
    // The Str.Of* helpers are user static methods — their argument must go
    // through the normal call ABI. On i386 the value is moved to the top of
    // the stack (two words for long/double); on register archs it pops into
    // the first argument register.
    void EmitStrConvert(SType t)
    {
        if (t == Analyzer.TString) return;
        string fn = t == Analyzer.TInt ? im.StrIntFn
                  : t == Analyzer.TLong ? im.StrLongFn
                  : t == Analyzer.TDouble ? im.StrDoubleFn
                  : t == Analyzer.TBool ? im.StrBoolFn
                  : im.StrCharFn;
        if (RegArgs.Length == 0)
        {
            PushVal(t);                      // value (pair-aware) on top of the stack
            em.Call(fn);
            em.AddRI(4, Wide(t) ? 8 : 4);    // caller cleans
            return;
        }
        em.MovRR(7, 0); em.Call(fn); return;
        // structs: call the user's ToString (analyzer guarantees it exists for
        // any struct used in a string context)
        if (t is ClassType sct && sct.Sym.IsStruct)
        {
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, sct.Sym.Methods.First(x => !x.IsStatic && x.Name == "ToString" && x.Params.Count == 0)));
            return;
        }
        // reference: null -> ""; else ToString()
        string nonNull = L("nn");
        em.TestRR(0, 0);
        string done = L("scd");
        em.Jcc("ne", nonNull);
        em.LeaRip(0, $"d_str_{StrIdx("")}");
        em.Jmp(done);
        em.Label(nonNull);
        em.MovRR(7, 0);
        em.Load64(2, 7, 0);
        em.Load64(2, 2, 0);
        em.CallMem(2, 8 + ImageBuilder.VtToString * 8);
        em.Label(done);
    }

    // ================= try / catch / finally =================
    sealed class TryCtx
    {
        public string FinEntry; public int KindSlot, ValSlot; public string BreakL, ContL;
        public bool HasFinally;
        // true while compiling the try BODY (its handler is live at runtime);
        // false while compiling a CATCH (the runtime dispatch already popped it)
        public bool Active;
    }
    readonly List<TryCtx> tryCtxs = new();

    void PushHandler(string catchLabel)
    {
        // per-arch scratch set (i386 has no regs 8-11): records live in static
        // data, the base address is materialized into a scratch register
        bool x86 = arch == Arch.X86;
        int rBase = x86 ? 6 : 11;
        em.LeaRip(0, catchLabel);            // rax = catch addr
        em.Load64Rip(1, "d_hcount");         // rcx = count
        em.MovRR(2, 1);
        em.ShlRI(2, 6);                      // rdx = count * 64
        em.LeaRip(rBase, "d_handlers");
        em.AddRR(2, rBase);                  // rdx = &records[count]
        em.Store64(2, 0, 0);                 // catchAddr
        em.MovRR(x86 ? 1 : 10, 4);
        em.Store64(2, 8, x86 ? 1 : 10);      // rsp state
        if (x86) em.Load64Rip(1, "d_hcount"); // i386: reg1 was clobbered by the rsp copy
        em.Store64(2, 16, 1);                // hcount at entry
        em.Load64Rip(x86 ? 1 : 10, "d_tdepth");
        em.Store64(2, 24, x86 ? 1 : 10);     // tdepth at entry
        em.Store64(2, 32, 5);                // caller's rbp/fp — restored by the dispatch
        if (x86) em.Load64Rip(1, "d_hcount"); // i386: reg1 now holds tdepth; reload hcount
        em.AddRI(1, 1);
        em.Store64Rip("d_hcount", 1);
    }

    void PopHandler()
    {
        em.Load64Rip(1, "d_hcount");
        em.SubRI(1, 1);
        em.Store64Rip("d_hcount", 1);
    }

    void CompileTry(TryStmt t)
    {
        string dispatchL = L("dispatch");
        var protoKind = new LocalSymbol { Name = "$kind", Type = Analyzer.TInt, IsTemp = true };
        var protoVal = new LocalSymbol { Name = "$val", Type = Analyzer.TLong, IsTemp = true };
        int kindSlot = TempSlot(("k", t), protoKind);
        int valSlot = TempSlot(("v", t), protoVal);
        var ctx = new TryCtx
        {
            FinEntry = t.Finally != null ? L("fin") : null,
            KindSlot = kindSlot, ValSlot = valSlot,
            HasFinally = t.Finally != null,
            BreakL = loops.Count > 0 ? loops[^1].breakLabel : null,
            ContL = loops.Count > 0 ? loops[^1].contLabel : null,
        };

        PushHandler(dispatchL);
        ctx.Active = true;
        tryCtxs.Add(ctx);
        CompileStmt(t.Body);
        tryCtxs.RemoveAt(tryCtxs.Count - 1);
        PopHandler();
        string afterTry = L("aftertry");
        if (ctx.HasFinally)
        {
            em.MovRI(0, 0);
            em.Store64(5, -8 * (kindSlot + 1), 0);
            em.Jmp(ctx.FinEntry);
            EmitFinallyAndEnd(t, ctx, dispatchL, afterTry, t.Catches);
        }
        else
        {
            em.Jmp(afterTry);
            EmitCatchDispatch(t, ctx, dispatchL, afterTry, finallyEnd: null);
        }
        em.Label(afterTry);
    }

    void EmitCatchDispatch(TryStmt t, TryCtx ctx, string dispatchL, string afterL, string finallyEnd)
    {
        em.Label(dispatchL);
        // rax = exception; rsp/rbp intact; handler popped by runtime
        em.MovRR(3, 0);                      // rbx = exception (survives calls)
        int ci = 0;
        foreach (var cc in t.Catches)
        {
            int slot = NewSlot(cc.VarSym);
            string nextL = L("cnext");
            em.MovRR(7, 3);
            em.LeaRip(6, $"d_ti_{ImageBuilder.Sanitize(cc.CatchType.Sym.QualifiedName)}");
            em.Call("rt_isinstance");
            em.TestRR(0, 0);
            em.Jcc("e", nextL);
            em.MovRR(0, 3);
            em.Store64(5, -8 * (slot + 1), 0);
            ctx.Active = false;              // handler already popped by the dispatch
            tryCtxs.Add(ctx);
            CompileStmt(cc.Body);
            tryCtxs.RemoveAt(tryCtxs.Count - 1);
            if (ctx.HasFinally)
            {
                em.MovRI(0, 0);
                em.Store64(5, -8 * (ctx.KindSlot + 1), 0);
                em.Jmp(ctx.FinEntry);
            }
            else em.Jmp(afterL);
            em.Label(nextL);
            ci++;
        }
        // no catch matched
        if (ctx.HasFinally)
        {
            em.MovRI(0, 4);
            em.Store64(5, -8 * (ctx.KindSlot + 1), 0);
            em.Jmp(ctx.FinEntry);
        }
        else
        {
            em.MovRR(0, 3);
            em.Jmp("rt_throw_sable");
        }
    }

    void EmitFinallyAndEnd(TryStmt t, TryCtx ctx, string dispatchL, string afterL, List<CatchClause> catches)
    {
        // exception path goes through the finally stub with kind=4 (rethrow) when no catch matches
        EmitCatchDispatch(t, ctx, dispatchL, afterL, finallyEnd: ctx.FinEntry);
        // finally entry
        em.Label(ctx.FinEntry);
        CompileStmt(t.Finally);
        // dispatch on kind
        em.Load64(0, 5, -8 * (ctx.KindSlot + 1));
        int kr = arch == Arch.X86 ? 6 : 10;
        em.MovRI(kr, 1);
        string k1 = L("k1"), k2 = L("k2"), k3 = L("k3"), k4 = L("k4"), endK = L("kend");
        em.CmpRR(0, kr);
        em.Jcc("e", k1);
        em.MovRI(kr, 2);
        em.CmpRR(0, kr);
        em.Jcc("e", k2);
        em.MovRI(kr, 3);
        em.CmpRR(0, kr);
        em.Jcc("e", k3);
        em.MovRI(kr, 4);
        em.CmpRR(0, kr);
        em.Jcc("e", k4);
        em.Jmp(afterL);
        em.Label(k1);                        // return
        LoadValMem(0, 5, -8 * (ctx.ValSlot + 1), curMethod.RetType);   // pair-aware
        EpilogueAndRet();
        em.Label(k2);                        // break
        if (ctx.BreakL != null) em.Jmp(ctx.BreakL); else em.Jmp(afterL);
        em.Label(k3);                        // continue
        if (ctx.ContL != null) em.Jmp(ctx.ContL); else em.Jmp(afterL);
        em.Label(k4);                        // rethrow
        em.Load64Rip(0, "d_exc");
        em.Jmp("rt_throw_sable");
        // kind 0 falls through to afterL
    }

    // return routed through active finally contexts
    public void ReturnViaFinally()
    {
        // Walk innermost→outermost over contexts whose handler is still live.
        // Every region we exit needs its handler popped; the innermost active
        // context WITH a finally gets the return routed through its stub.
        // Finally-less contexts (e.g. plain try/catch) just pop and fall back
        // to the plain epilogue — FinEntry is null there.
        TryCtx finCtx = null;
        for (int i = tryCtxs.Count - 1; i >= 0; i--)
        {
            var c = tryCtxs[i];
            if (!c.Active) continue;
            if (finCtx == null && c.HasFinally) { finCtx = c; continue; }
            PopHandler();
        }
        if (finCtx != null)
        {
            var ctx = finCtx;
            StoreValMem(5, -8 * (ctx.ValSlot + 1), curMethod.RetType);   // value (pair-aware)
            em.MovRI(0, 1);
            em.Store64(5, -8 * (ctx.KindSlot + 1), 0);
            PopHandler();
            em.Jmp(ctx.FinEntry);
            em.Label(L("afterfin_ret"));
            return;
        }
        EpilogueAndRet();
        em.Label(L("afterret"));
    }

    public void BreakViaFinally(string breakL, string contL, bool isBreak)
    {
        // same handler-pop walk as ReturnViaFinally; if no active finally
        // encloses this jump target, jump straight to the loop label
        TryCtx finCtx = null;
        for (int i = tryCtxs.Count - 1; i >= 0; i--)
        {
            var c = tryCtxs[i];
            if (!c.Active) continue;
            if (finCtx == null && c.HasFinally) { finCtx = c; continue; }
            PopHandler();
        }
        if (finCtx != null)
        {
            var ctx = finCtx;
            em.MovRI(0, isBreak ? 2 : 3);
            em.Store64(5, -8 * (ctx.KindSlot + 1), 0);
            PopHandler();
            em.Jmp(ctx.FinEntry);
            em.Label(L("afterfin_bc"));
            return;
        }
        em.Jmp(isBreak ? breakL : contL);
    }

    // ================= intrinsics (Sys extern methods) =================
    void CompileIntrinsic(MethodSymbol m)
    {
        // The intrinsic bodies below read their arguments from the internal
        // runtime-ABI registers (first arg = reg 7, second = reg 6, third =
        // reg 2; doubles as the (0,2) pair). On i386 user args arrive on the
        // stack, so load them from their spilled frame slots first.
        if (Is32 && m.Params.Count > 0)
        {
            var ps0 = m.Params[0].Sym;
            if (Wide(ps0.Type)) LoadValMem(0, 5, SlotDisp(ps0), ps0.Type);
            else
            {
                em.Load64(7, 5, SlotDisp(ps0));
                if (m.Params.Count > 1) em.Load64(6, 5, SlotDisp(m.Params[1].Sym));
                if (m.Params.Count > 2) em.Load64(2, 5, SlotDisp(m.Params[2].Sym));
            }
        }
        switch (m.Name)
        {
            case "WriteStdout":
                EmitWrite(-11);
                break;
            case "WriteStderr":
                EmitWrite(-12);
                break;
            case "Exit":
                if (opts.IsLinux) { em.MovRR(7, 0); em.Jmp("rt_exit"); }
                else { em.MovRR(1, 0); em.CallRipMem("d_iat_ExitProcess"); }
                break;
            case "Millis":
                em.Call("rt_sys_millis");
                break;
            case "Sqrt":
                em.MovsdXmmFromGpr(0, Is32 ? 0 : 7); em.Call("rt_sys_sqrt"); em.MovsdGprFromXmm(0, 0);
                break;
            case "Floor":
                em.MovsdXmmFromGpr(0, Is32 ? 0 : 7); em.Call("rt_sys_floor"); em.MovsdGprFromXmm(0, 0);
                break;
            case "Ceil":
                em.MovsdXmmFromGpr(0, Is32 ? 0 : 7); em.Call("rt_sys_ceil"); em.MovsdGprFromXmm(0, 0);
                break;
            case "StrLen":
                em.Load64(0, 7, 8);
                em.MovsxdEax(0);
                break;
            case "StrChar":
            {
                // rdi = s, rsi = i
                em.Load64(2, 7, 8);
                em.CmpRR(6, 2);
                em.Jcc("ge", "rt_throw_oob");
                em.TestRR(6, 6);
                em.Jcc("s", "rt_throw_oob");
                em.ShlRI(6, 1);
                em.AddRR(7, 6);
                em.Movzx16(0, 7, 16);
                break;
            }
            case "NewString":
            {
                // rdi = char[] src, rsi = n  (i386: loaded from slots above)
                int srcR = arch == Arch.X86 ? 3 : 10;    // src walker
                int alignR = arch == Arch.X86 ? 6 : 10;  // align mask scratch
                em.Push(7);                  // save src obj FIRST (rdi is reused below)
                em.Push(6);                  // save n
                em.MovRR(2, 6);
                em.ShlRI(2, 1);
                em.AddRI(2, 16);
                em.AddRI(2, 15);
                em.MovRI(alignR, -16);
                em.AndRR(2, alignR);
                em.MovRR(7, 2);              // rdi = size
                em.Call("rt_alloc");
                em.Pop(6);                   // rsi = n
                em.Pop(srcR);                // src obj
                em.Push(0);                  // save dst
                em.LeaRip(1, $"d_vt_{ImageBuilder.Sanitize(an.StringClass.QualifiedName)}");
                em.Store64(0, 0, 1);
                em.Store64(0, 8, 6);         // len
                // copy n chars: rax=dst, srcR=src
                em.AddRI(srcR, 16);
                em.AddRI(0, 16);
                string cp = L("cp"), cd = L("cpd");
                em.Label(cp);
                em.TestRR(6, 6);
                em.Jcc("e", cd);
                em.Movzx16(2, srcR, 0);
                em.Store16(0, 0, 2);
                em.AddRI(srcR, 2);
                em.AddRI(0, 2);
                em.SubRI(6, 1);
                em.Jmp(cp);
                em.Label(cd);
                em.Pop(0);                   // rax = string obj
                break;
            }
            case "ArgCount":
                em.Load64Rip(0, "d_argclen");
                em.MovsxdEax(0);
                break;
            case "ArgUnits":
                EmitArgUnits();
                break;
            case "CurrentException":
                em.Load64Rip(0, "d_exc");
                break;
            case "TypeName":
            {
                // rdi = object -> its runtime type name string (null -> "")
                string nn = L("tnn"), nd = L("tnd");
                em.TestRR(7, 7);
                em.Jcc("ne", nn);
                em.LeaRip(0, $"d_str_{StrIdx("")}");
                em.Jmp(nd);
                em.Label(nn);
                em.Load64(0, 7, 0);      // vtable
                em.Load64(0, 0, 0);      // typeinfo
                em.Load64(0, 0, 8);      // name string
                em.Label(nd);
                break;
            }
            case "TraceAt":
            {
                // rdi = frame index -> method name string
                string oob = L("troob"), ok = L("trok");
                em.MovRR(1, 7);
                em.Load64Rip(2, "d_tdepth");
                em.CmpRR(1, 2);
                em.Jcc("ge", oob);
                em.TestRR(1, 1);
                em.Jcc("s", oob);
                em.Load64Rip(2, "d_trace");
                em.ShlRI(1, 4);
                em.AddRR(2, 1);
                em.Load64(1, 2, 0);          // methodId
                em.Load64Rip(2, "d_mnames");
                em.ShlRI(1, 3);
                em.AddRR(2, 1);
                em.Load64(0, 2, 0);
                em.Jmp(ok);
                em.Label(oob);
                em.LeaRip(0, $"d_str_{StrIdx("")}");
                em.Label(ok);
                break;
            }
            case "TraceDepth":
                em.Load64Rip(0, "d_tdepth");
                em.MovsxdEax(0);
                break;
            default:
                throw new Exception($"codegen: unknown intrinsic Sys.{m.Name}");
        }
    }

    void EmitWrite(int fd)
    {
        // rdi = char[] (low bytes of each element are the byte stream), rsi = count
        em.Mov32RI(2, fd == -11 ? 1 : 2);    // rdx = fd
        em.Call("rt_write_packed");
    }

    // Sys.ArgUnits(int i) -> char[]: the arg's UTF-16 code units (Linux decodes UTF-8)
    void EmitArgUnits()
    {
        string oob = L("au_oob"), scan = L("au_scan"), scanEnd = L("au_send"),
               s1 = L("au_s1"), s2 = L("au_s2"), s3 = L("au_s3"), s4 = L("au_s4"),
               fillLoop = L("au_fill"), fillEnd = L("au_fend"),
               f1 = L("au_f1"), f2 = L("au_f2"), f3 = L("au_f3"), f4 = L("au_f4"),
               done = L("au_done");
        // rdi = arg index
        int walk = arch == Arch.X86 ? 6 : 10;    // argv walker
        int dstw = arch == Arch.X86 ? 3 : 8;     // char[] writer
        int lead = arch == Arch.X86 ? 2 : 11;    // lead byte scratch
        int argStride = Abi.PointerSize(arch) == 8 ? 3 : 2;   // argv[] element stride
        em.MovRR(1, 7);
        em.Load64Rip(2, "d_argclen");
        em.CmpRR(1, 2);
        em.Jcc("ge", oob);
        em.TestRR(1, 1);
        em.Jcc("s", oob);
        em.Load64Rip(2, "d_argvptr");
        em.ShlRI(1, argStride);
        em.AddRR(2, 1);
        em.Load64(2, 2, 0);                  // rdx = arg ptr
        em.TestRR(2, 2);
        em.Jcc("e", oob);
        em.MovRR(walk, 2);                   // walk ptr
        em.XorRR(1, 1);                      // rcx = unit count

        em.Label(scan);
        if (opts.IsLinux)
        {
            em.Movzx8(0, walk, 0);
            em.TestRR(0, 0);
            em.Jcc("e", scanEnd);
            em.CmpRI(0, 0xC0); em.Jcc("b", s1);
            em.CmpRI(0, 0xE0); em.Jcc("b", s2);
            em.CmpRI(0, 0xF0); em.Jcc("b", s3);
            em.Jmp(s4);
        }
        else
        {
            em.Movzx16(0, walk, 0);
            em.TestRR(0, 0);
            em.Jcc("e", scanEnd);
            em.Jmp(s1);
        }
        em.Label(s1);
        em.AddRI(walk, opts.IsLinux ? 1 : 2);
        em.AddRI(1, 1);
        em.Jmp(scan);
        em.Label(s2); em.AddRI(walk, 2); em.AddRI(1, 1); em.Jmp(scan);
        em.Label(s3); em.AddRI(walk, 3); em.AddRI(1, 1); em.Jmp(scan);
        em.Label(s4); em.AddRI(walk, 4); em.AddRI(1, 2); em.Jmp(scan);
        em.Label(scanEnd);

        // rcx = unit count; alloc char[rcx]
        em.Push(1);                          // count
        em.Push(2);                          // BASE arg pointer (r2 is untouched by the scan;
                                             //  pushing the walked pointer made the fill loop
                                             //  start at the NUL terminator and write nothing)
        em.MovRR(2, 1);
        em.ShlRI(2, 1);
        em.AddRI(2, 16);
        em.AddRI(2, 15);
        em.MovRI(arch == Arch.X86 ? 6 : 10, -16);
        em.AndRR(2, arch == Arch.X86 ? 6 : 10);
        em.MovRR(7, 2);
        em.Call("rt_alloc");                 // rax = char[] object
        em.Pop(walk);                        // ptr back
        em.Pop(1);                           // count back
        em.LeaRip(2, "d_vt_arr_char");
        em.Store64(0, 0, 2);
        em.Store64(0, 8, 1);                 // length
        em.Push(0);                          // save obj
        em.AddRI(0, 16);                     // rax = dst walker
        em.MovRR(dstw, 0);                   // dst ptr

        em.Label(fillLoop);
        if (opts.IsLinux)
        {
            em.Movzx8(lead, walk, 0);        // lead byte
            em.TestRR(lead, lead);
            em.Jcc("e", fillEnd);
            em.CmpRI(lead, 0xC0); em.Jcc("b", f1);
            em.CmpRI(lead, 0xE0); em.Jcc("b", f2);
            em.CmpRI(lead, 0xF0); em.Jcc("b", f3);
            em.Jmp(f4);
            // 1-byte: unit = byte
            em.Label(f1);
            em.Store16(dstw, 0, lead);
            em.AddRI(dstw, 2); em.AddRI(walk, 1);
            em.Jmp(fillLoop);
            // 2-byte: ((b0 & 0x1F) << 6) | (b1 & 0x3F)
            em.Label(f2);
            em.Movzx8(2, walk, 1);           // b1
            em.AndRI32(2, 0x3F);
            em.Movzx8(1, walk, 0);           // b0
            em.AndRI32(1, 0x1F);
            em.ShlRI(1, 6);
            em.OrRR(2, 1);
            em.Store16(dstw, 0, 2);
            em.AddRI(dstw, 2); em.AddRI(walk, 2);
            em.Jmp(fillLoop);
            // 3-byte
            em.Label(f3);
            em.Movzx8(2, walk, 2); em.AndRI32(2, 0x3F);
            em.Movzx8(1, walk, 1); em.AndRI32(1, 0x3F); em.ShlRI(1, 6); em.OrRR(2, 1);
            em.Movzx8(1, walk, 0); em.AndRI32(1, 0x0F); em.ShlRI(1, 12); em.OrRR(2, 1);
            em.Store16(dstw, 0, 2);
            em.AddRI(dstw, 2); em.AddRI(walk, 3);
            em.Jmp(fillLoop);
            // 4-byte -> surrogate pair
            em.Label(f4);
            em.Movzx8(2, walk, 3); em.AndRI32(2, 0x3F);
            em.Movzx8(1, walk, 2); em.AndRI32(1, 0x3F); em.ShlRI(1, 6); em.OrRR(2, 1);
            em.Movzx8(1, walk, 1); em.AndRI32(1, 0x3F); em.ShlRI(1, 12); em.OrRR(2, 1);
            em.Movzx8(1, walk, 0); em.AndRI32(1, 0x07); em.ShlRI(1, 18); em.OrRR(2, 1);
            em.SubRI(2, 0x10000);            // cp - 0x10000 (32-bit ops keep low 32)
            em.MovRR(1, 2);
            em.ShrRI(1, 10);                 // hi bits
            em.MovRI(arch == Arch.X86 ? 1 : 9, 0xD800);
            em.AddRR(1, arch == Arch.X86 ? 1 : 9);
            em.Store16(dstw, 0, 1);
            if (arch == Arch.X86) em.AndRI32(2, 0x3FF);   // low bits (edx)
            else { em.MovRI(10, 0x3FF); em.AndRR(2, 10); } // arm32: 0x3FF is not an immediate
            em.MovRI(arch == Arch.X86 ? 1 : 9, 0xDC00);
            em.AddRR(2, arch == Arch.X86 ? 1 : 9);
            em.Store16(dstw, 2, 2);
            em.AddRI(dstw, 4); em.AddRI(walk, 4);
            em.Jmp(fillLoop);
        }
        else
        {
            em.Movzx16(2, walk, 0);
            em.TestRR(2, 2);
            em.Jcc("e", fillEnd);
            em.Store16(dstw, 0, 2);
            em.AddRI(dstw, 2); em.AddRI(walk, 2);
            em.Jmp(fillLoop);
        }
        em.Label(fillEnd);
        em.Pop(0);                           // rax = char[] obj
        em.Jmp(done);
        em.Label(oob);
        em.MovRI(7, 16);
        em.Call("rt_alloc");
        em.LeaRip(2, "d_vt_arr_char");
        em.Store64(0, 0, 2);
        em.XorRR(1, 1);
        em.Store64(0, 8, 1);
        em.Label(done);
    }

    string SfSym(FieldSymbol f) => $"d_sf_{ImageBuilder.Sanitize(f.Owner.QualifiedName)}_{ImageBuilder.Sanitize(f.Name)}";

    // store (rax[,edx]) through a ref/out parameter's pointer slot
    void StoreThroughRefParam(LocalSymbol l)
    {
        if (Wide(l.Type))
        {
            em.Push(2);
            em.Push(0);
            em.Load64(0, 5, SlotDispOf(l));      // pointer
            em.Pop(2);
            em.Store64(0, 0, 2);                 // [ptr] = lo
            em.Pop(2);
            em.Store64(0, 4, 2);                 // [ptr+4] = hi
            return;
        }
        em.Push(0);                          // value
        em.Load64(0, 5, SlotDispOf(l));      // pointer
        em.Pop(2);                           // value
        em.Store64(0, 0, 2);                 // *ptr = value
    }

    // read the current value of an lvalue -> rax
    void LoadLValueVal(Expr t)
    {
        switch (t)
        {
            case NameExpr n when n.Lcl != null:
                em.Load64(0, 5, SlotDispOf(n.Lcl));
                if (n.Lcl.IsRefParam) em.Load64(0, 0, 0);
                return;
            case NameExpr n when n.Fld != null: LoadField(n.Fld); return;
            case NameExpr n when n.PropSym2 != null: LoadProperty(n.PropSym2, null); return;
            case MemberExpr m when m.Field != null:
                if (m.Field.IsStatic) { em.Load64Rip(0, SfSym(m.Field)); return; }
                Eval(m.Target);
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                LoadTyped(0, 0, m.Field.Offset, m.Field.Type);
                return;
            case MemberExpr m when m.PropAccess != null:
                LoadProperty(m.PropAccess, m.IsBareStatic ? null : m.Target);
                return;
            case IndexExpr i when i.IndexerProp != null:
                Eval(i.Target); em.Push(0);
                Eval(i.Index); em.Push(0);
                em.Pop(6); em.Pop(7);
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                em.Call(ImageBuilder.FnLabel(im, i.IndexerProp.Getter));
                return;
            case IndexExpr i:
                EvalIndex(i);
                return;
            default:
                throw new Exception("codegen: bad lvalue read");
        }
    }

    // store rax into an lvalue
    void StoreLValueVal(Expr t)
    {
        switch (t)
        {
            case NameExpr n when n.Lcl != null:
                if (!n.Lcl.IsRefParam) { em.Store64(5, SlotDispOf(n.Lcl), 0); return; }
                StoreThroughRefParam(n.Lcl);
                return;
            case NameExpr n when n.Fld != null: StoreFieldSimple(n.Fld, null, n.Fld.IsStatic, null, fromRax: true); return;
            case NameExpr n when n.PropSym2 != null: throw new Exception("codegen: prop needs setter path");
            case MemberExpr m when m.Field != null:
                if (m.Field.IsStatic) { em.Store64Rip(SfSym(m.Field), 0); return; }
                Eval(m.Target);
                em.MovRR(1, 0);
                em.TestRR(1, 1);
                em.Jcc("e", "rt_throw_null");
                StorePrimField(1, m.Field.Offset, m.Field.Type);
                return;
            case MemberExpr m when m.PropAccess != null:
                if (m.PropAccess.IsStatic) { if (RegArgs.Length == 0) { em.Push(7); em.Call(ImageBuilder.FnLabel(im, m.PropAccess.Setter)); em.AddRI(4, 4); } else { em.MovRR(7, 0); em.Call(ImageBuilder.FnLabel(im, m.PropAccess.Setter)); } return; }
                Eval(m.Target);
                em.MovRR(7, 0);                  // rdi = obj
                em.Push(0);                      // value
                em.Pop(6);                       // rsi = value
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                CallWithStackArgs(m.PropAccess.Setter, 7, 6);
                return;
            case IndexExpr i when i.IndexerProp != null:
                Eval(i.Target); em.Push(0);
                Eval(i.Index); em.Push(0);
                em.Push(0);                      // value
                em.Pop(2); em.Pop(6); em.Pop(7);
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                CallWithStackArgs(i.IndexerProp.Setter, 7, 6, 2);
                return;
            case IndexExpr i:
                // array element store with value already in rax
                Eval(i.Target); em.Push(0);
                Eval(i.Index); em.Push(0);
                em.Push(0);
                em.Pop(2); em.Pop(1); em.Pop(3);
                em.Load64(10, 3, 8);
                em.CmpRR(1, 10);
                em.Jcc("ge", "rt_throw_oob");
                em.TestRR(1, 1);
                em.Jcc("s", "rt_throw_oob");
                var at = (ArrayType)i.Target.Type;
                int sz = ImageBuilder.ElemSize(at.Elem);
                if (at.Elem == Analyzer.TInt) em.Store32Idx(3, 16, 2, 1, 4);
                else if (at.Elem == Analyzer.TChar) em.Store16Idx(3, 16, 2, 1, 2);
                else if (at.Elem == Analyzer.TBool) em.Store8Idx(3, 16, 2, 1, 1);
                else em.Store64Idx(3, 16, 2, 1, 8);
                return;
            default:
                throw new Exception("codegen: bad lvalue store");
        }
    }
}

public static class MethodSymExt
{
    public static LocalSymbol ThisSym(this MethodSymbol m) => m.ThisSlotSym ??= new LocalSymbol { Name = "this", IsParam = true };
}

public partial class MethodSymbol { public LocalSymbol ThisSlotSym; }
