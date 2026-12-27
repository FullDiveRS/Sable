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
                Eval(a.Value);
                em.Store64(5, SlotDispOf(n.Lcl), 0);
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
            em.Store64Rip(SfSym(f), 0);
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
        StorePrimField(1, f.Offset, f.Type);
    }

    void StorePrimField(int objReg, int off, SType t)
    {
        // value in rax
        if (t == Analyzer.TInt) em.Store32(objReg, off, 0);
        else if (t == Analyzer.TChar) em.Store16(objReg, off, 0);
        else if (t == Analyzer.TBool) em.Store8(objReg, off, 0);
        else em.Store64(objReg, off, 0);
    }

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
        em.Call(ImageBuilder.FnLabel(im, setter));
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
            em.Call(ImageBuilder.FnLabel(im, setter));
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
        em.Load64(10, 3, 8);                 // len
        em.CmpRR(1, 10);
        em.Jcc("ge", "rt_throw_oob");
        em.TestRR(1, 1);
        em.Jcc("s", "rt_throw_oob");
        var at = (ArrayType)i.Target.Type;
        int sz = ImageBuilder.ElemSize(at.Elem);
        // boxed store? storing prim into object[] handled by analyzer (BoxExpr inside value)
        int scaleShift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
        if (at.Elem == Analyzer.TInt) em.Store32Idx(3, 16, 2, 1, 4);
        else if (at.Elem == Analyzer.TChar) em.Store16Idx(3, 16, 2, 1, 2);
        else if (at.Elem == Analyzer.TBool) em.Store8Idx(3, 16, 2, 1, 1);
        else em.Store64Idx(3, 16, 2, 1, 8);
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
                em.Load64(0, 5, disp);           // current
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);                       // rcx = current
                ApplyCompoundOp(op, tt, a.CompoundPromoted, inRaxIsValue: true);
                // result in rax; truncate to target type
                TruncateTo(tt);
                em.Store64(5, disp, 0);
                return;
            }
            case NameExpr n when n.Fld != null:
            {
                var f = n.Fld;
                if (f.IsStatic)
                {
                    em.Load64Rip(0, SfSym(f));
                    em.Push(0);
                    Eval(a.Value);
                    em.Pop(1);
                    ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                    TruncateTo(tt);
                    em.Store64Rip(SfSym(f), 0);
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
                em.Push(0);                      // current
                Eval(a.Value);
                em.Pop(1);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                StorePrimField(3, f.Offset, tt);
                return;
            }
            case MemberExpr m when m.Field != null:
            {
                var f = m.Field;
                if (f.IsStatic)
                {
                    em.Load64Rip(0, SfSym(f));
                    em.Push(0);
                    Eval(a.Value);
                    em.Pop(1);
                    ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                    TruncateTo(tt);
                    em.Store64Rip(SfSym(f), 0);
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
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                StorePrimField(3, f.Offset, tt);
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
                em.Call(ImageBuilder.FnLabel(im, p.Getter));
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
                em.Call(ImageBuilder.FnLabel(im, i.IndexerProp.Getter));
                em.Push(0);
                Eval(a.Value);
                em.Pop(1);
                ApplyCompoundOp(op, tt, a.CompoundPromoted, true);
                TruncateTo(tt);
                em.MovRR(2, 0);
                em.Load64(7, 5, -8 * (objSlot + 1));
                em.Load64(6, 5, -8 * (idxSlot + 1));
                em.Call(ImageBuilder.FnLabel(im, i.IndexerProp.Setter));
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
        switch (op)
        {
            case "+":
                if (isDouble) { throw X86LongError(); }
                else if (isInt32) { em.Add32RR(0, 1); }
                else { if (arch == Arch.X86) throw X86LongError(); em.AddRR(0, 1); }
                break;
            case "-":
                if (isDouble) { throw X86LongError(); }
                else if (isInt32) { em.MovRR(2, 0); em.MovRR(0, 1); em.Sub32RR(0, 2); }
                else { if (arch == Arch.X86) throw X86LongError(); em.MovRR(2, 0); em.MovRR(0, 1); em.SubRR(0, 2); }
                break;
            case "*":
                if (isDouble) { throw X86LongError(); }
                else if (isInt32) { em.Imul32RR(0, 1); }
                else { if (arch == Arch.X86) throw X86LongError(); em.ImulRR(0, 1); }
                break;
            case "/":
                if (isDouble) { throw X86LongError(); }
                else if (isInt32) { em.MovRR(2, 0); em.MovRR(0, 1); em.Cdq32(); em.Idiv32(2); }
                else { if (arch == Arch.X86) throw X86LongError(); em.MovRR(2, 0); em.MovRR(0, 1); em.Cqo(); em.Idiv(2); }
                break;
            case "%":
                if (isInt32) { em.MovRR(2, 0); em.MovRR(0, 1); em.Cdq32(); em.Idiv32(2); em.MovRR(0, 2); }
                else { if (arch == Arch.X86) throw X86LongError(); em.MovRR(2, 0); em.MovRR(0, 1); em.Cqo(); em.Idiv(2); em.MovRR(0, 2); }
                break;
            default:
                throw new Exception("codegen: compound op " + op);
        }
        if (isInt32) em.MovsxdEax(0);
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
        Action<int> apply = (int regUnused) => { };
        // compute current+1 (or -1) with current in rcx, result in rax
        void ApplyOp()
        {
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
                if (arch == Arch.Arm64) em.AddRI(0, inc ? 1 : -1);
                else
                {
                    em.B.Add(0x83);
                    em.B.Add((byte)(inc ? 0xC0 : 0xE8));   // add/sub eax, 1
                    em.B.Add(1);
                }
                em.MovsxdEax(0);
            }
            else
            {
                em.MovRR(0, 1);
                if (inc) em.AddRI(0, 1); else em.AddRI(0, -1);
            }
        }

        switch (e.Operand)
        {
            case NameExpr n when n.Lcl != null:
            {
                int disp = SlotDispOf(n.Lcl);
                em.Load64(1, 5, disp);           // rcx = current
                if (e.Prefix)
                {
                    ApplyOp();
                    em.Store64(5, disp, 0);
                }
                else
                {
                    em.MovRR(2, 1);              // save old
                    ApplyOp();
                    em.Store64(5, disp, 0);
                    em.MovRR(0, 2);              // result = old
                }
                return;
            }
            case NameExpr n when n.Fld != null:
            {
                var f = n.Fld;
                if (f.IsStatic)
                {
                    em.Load64Rip(1, SfSym(f));
                    if (e.Prefix) { ApplyOp(); em.Store64Rip(SfSym(f), 0); }
                    else { em.MovRR(2, 1); ApplyOp(); em.Store64Rip(SfSym(f), 0); em.MovRR(0, 2); }
                    return;
                }
                LoadThis();
                em.MovRR(3, 0);
                em.TestRR(3, 3);
                em.Jcc("e", "rt_throw_null");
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
                    em.Load64Rip(1, SfSym(f));
                    if (e.Prefix) { ApplyOp(); em.Store64Rip(SfSym(f), 0); }
                    else { em.MovRR(2, 1); ApplyOp(); em.Store64Rip(SfSym(f), 0); em.MovRR(0, 2); }
                    return;
                }
                Eval(m.Target);
                em.MovRR(3, 0);
                em.TestRR(3, 3);
                em.Jcc("e", "rt_throw_null");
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
                em.LeaRip(0, $"d_str_{StrIdx(text)}");
            }
            em.Pop(7);
            em.MovRR(6, 0);
            em.Call(ConcatFn);
        }
    }

    // value in rax of type t -> string in rax
    void EmitStrConvert(SType t)
    {
        if (t == Analyzer.TString) return;
        if (t == Analyzer.TInt) { em.MovRR(7, 0); em.Call(im.StrIntFn); return; }
        if (t == Analyzer.TLong) { em.MovRR(7, 0); em.Call(im.StrLongFn); return; }
        if (t == Analyzer.TDouble) { em.MovRR(7, 0); em.Call(im.StrDoubleFn); return; }
        if (t == Analyzer.TBool) { em.MovRR(7, 0); em.Call(im.StrBoolFn); return; }
        if (t == Analyzer.TChar) { em.MovRR(7, 0); em.Call(im.StrCharFn); return; }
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
        em.LeaRip(0, catchLabel);            // rax = catch addr
        em.Load64Rip(1, "d_hcount");         // rcx = count
        em.MovRR(2, 1);
        em.ShlRI(2, 5);                      // rdx = count * 32
        em.LeaRip(11, "d_handlers");
        em.AddRR(2, 11);                     // rdx = &records[count]
        em.Store64(2, 0, 0);                 // catchAddr
        em.MovRR(10, 4);
        em.Store64(2, 8, 10);                // rsp state
        em.Store64(2, 16, 1);                // hcount at entry
        em.Load64Rip(10, "d_tdepth");
        em.Store64(2, 24, 10);               // tdepth at entry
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
        em.MovRI(10, 1);
        string k1 = L("k1"), k2 = L("k2"), k3 = L("k3"), k4 = L("k4"), endK = L("kend");
        em.CmpRR(0, 10);
        em.Jcc("e", k1);
        em.MovRI(10, 2);
        em.CmpRR(0, 10);
        em.Jcc("e", k2);
        em.MovRI(10, 3);
        em.CmpRR(0, 10);
        em.Jcc("e", k3);
        em.MovRI(10, 4);
        em.CmpRR(0, 10);
        em.Jcc("e", k4);
        em.Jmp(afterL);
        em.Label(k1);                        // return
        em.Load64(0, 5, -8 * (ctx.ValSlot + 1));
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
            em.Store64(5, -8 * (ctx.ValSlot + 1), 0);   // rax = value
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
                em.MovsdXmmFromGpr(0, 7); em.Call("rt_sys_sqrt"); em.MovsdGprFromXmm(0, 0);
                break;
            case "Floor":
                em.MovsdXmmFromGpr(0, 7); em.Call("rt_sys_floor"); em.MovsdGprFromXmm(0, 0);
                break;
            case "Ceil":
                em.MovsdXmmFromGpr(0, 7); em.Call("rt_sys_ceil"); em.MovsdGprFromXmm(0, 0);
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
                // rdi = char[] src, rsi = n
                em.Push(7);                  // save src obj FIRST (rdi is reused below)
                em.Push(6);                  // save n
                em.MovRR(2, 6);
                em.ShlRI(2, 1);
                em.AddRI(2, 16);
                em.AddRI(2, 15);
                em.MovRI(10, -16);
                em.AndRR(2, 10);
                em.MovRR(7, 2);              // rdi = size
                em.Call("rt_alloc");
                em.Pop(6);                   // rsi = n
                em.Pop(10);                  // r10 = src obj
                em.Push(0);                  // save dst
                em.LeaRip(1, $"d_vt_{ImageBuilder.Sanitize(an.StringClass.QualifiedName)}");
                em.Store64(0, 0, 1);
                em.Store64(0, 8, 6);         // len
                // copy n chars: rax=dst, r10=src
                em.AddRI(10, 16);
                em.AddRI(0, 16);
                string cp = L("cp"), cd = L("cpd");
                em.Label(cp);
                em.TestRR(6, 6);
                em.Jcc("e", cd);
                em.Movzx16(2, 10, 0);
                em.Store16(0, 0, 2);
                em.AddRI(10, 2);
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
        em.MovRR(1, 7);
        em.Load64Rip(2, "d_argclen");
        em.CmpRR(1, 2);
        em.Jcc("ge", oob);
        em.TestRR(1, 1);
        em.Jcc("s", oob);
        em.Load64Rip(2, "d_argvptr");
        em.ShlRI(1, 3);
        em.AddRR(2, 1);
        em.Load64(2, 2, 0);                  // rdx = arg ptr
        em.TestRR(2, 2);
        em.Jcc("e", oob);
        em.MovRR(10, 2);                     // r10 = walk ptr
        em.XorRR(1, 1);                      // rcx = unit count

        em.Label(scan);
        if (opts.IsLinux)
        {
            em.Movzx8(0, 10, 0);
            em.TestRR(0, 0);
            em.Jcc("e", scanEnd);
            em.CmpRI(0, 0xC0); em.Jcc("b", s1);
            em.CmpRI(0, 0xE0); em.Jcc("b", s2);
            em.CmpRI(0, 0xF0); em.Jcc("b", s3);
            em.Jmp(s4);
        }
        else
        {
            em.Movzx16(0, 10, 0);
            em.TestRR(0, 0);
            em.Jcc("e", scanEnd);
            em.Jmp(s1);
        }
        em.Label(s1);
        em.AddRI(10, opts.IsLinux ? 1 : 2);
        em.AddRI(1, 1);
        em.Jmp(scan);
        em.Label(s2); em.AddRI(10, 2); em.AddRI(1, 1); em.Jmp(scan);
        em.Label(s3); em.AddRI(10, 3); em.AddRI(1, 1); em.Jmp(scan);
        em.Label(s4); em.AddRI(10, 4); em.AddRI(1, 2); em.Jmp(scan);
        em.Label(scanEnd);

        // rcx = unit count; alloc char[rcx]
        em.Push(1);                          // count
        em.Push(10);                         // ptr
        em.MovRR(2, 1);
        em.ShlRI(2, 1);
        em.AddRI(2, 16);
        em.AddRI(2, 15);
        em.MovRI(10, -16);
        em.AndRR(2, 10);
        em.MovRR(7, 2);
        em.Call("rt_alloc");                 // rax = char[] object
        em.Pop(10);                          // ptr back
        em.Pop(1);                           // count back
        em.LeaRip(2, "d_vt_arr_char");
        em.Store64(0, 0, 2);
        em.Store64(0, 8, 1);                 // length
        em.Push(0);                          // save obj
        em.AddRI(0, 16);                     // r8? rax = dst walker
        em.MovRR(8, 0);                      // r8 = dst ptr

        em.Label(fillLoop);
        if (opts.IsLinux)
        {
            em.Movzx8(11, 10, 0);            // lead byte
            em.TestRR(11, 11);
            em.Jcc("e", fillEnd);
            em.CmpRI(11, 0xC0); em.Jcc("b", f1);
            em.CmpRI(11, 0xE0); em.Jcc("b", f2);
            em.CmpRI(11, 0xF0); em.Jcc("b", f3);
            em.Jmp(f4);
            // 1-byte: unit = byte
            em.Label(f1);
            em.Store16(8, 0, 11);
            em.AddRI(8, 2); em.AddRI(10, 1);
            em.Jmp(fillLoop);
            // 2-byte: ((b0 & 0x1F) << 6) | (b1 & 0x3F)
            em.Label(f2);
            em.Movzx8(2, 10, 1);             // b1
            em.AndRI32(2, 0x3F);
            em.Movzx8(1, 10, 0);             // b0
            em.AndRI32(1, 0x1F);
            em.ShlRI(1, 6);
            em.OrRR(2, 1);
            em.Store16(8, 0, 2);
            em.AddRI(8, 2); em.AddRI(10, 2);
            em.Jmp(fillLoop);
            // 3-byte
            em.Label(f3);
            em.Movzx8(2, 10, 2); em.AndRI32(2, 0x3F);
            em.Movzx8(1, 10, 1); em.AndRI32(1, 0x3F); em.ShlRI(1, 6); em.OrRR(2, 1);
            em.Movzx8(1, 10, 0); em.AndRI32(1, 0x0F); em.ShlRI(1, 12); em.OrRR(2, 1);
            em.Store16(8, 0, 2);
            em.AddRI(8, 2); em.AddRI(10, 3);
            em.Jmp(fillLoop);
            // 4-byte -> surrogate pair
            em.Label(f4);
            em.Movzx8(2, 10, 3); em.AndRI32(2, 0x3F);
            em.Movzx8(1, 10, 2); em.AndRI32(1, 0x3F); em.ShlRI(1, 6); em.OrRR(2, 1);
            em.Movzx8(1, 10, 1); em.AndRI32(1, 0x3F); em.ShlRI(1, 12); em.OrRR(2, 1);
            em.Movzx8(1, 10, 0); em.AndRI32(1, 0x07); em.ShlRI(1, 18); em.OrRR(2, 1);
            em.SubRI(2, 0x10000);            // cp - 0x10000 (32-bit ops keep low 32)
            em.MovRR(1, 2);
            em.ShrRI(1, 10);                 // hi bits
            em.MovRI(9, 0xD800);
            em.AddRR(1, 9);
            em.Store16(8, 0, 1);
            em.AndRI32(2, 0x3FF);            // low bits (edx)
            em.MovRI(9, 0xDC00);
            em.AddRR(2, 9);
            em.Store16(8, 2, 2);
            em.AddRI(8, 4); em.AddRI(10, 4);
            em.Jmp(fillLoop);
        }
        else
        {
            em.Movzx16(2, 10, 0);
            em.TestRR(2, 2);
            em.Jcc("e", fillEnd);
            em.Store16(8, 0, 2);
            em.AddRI(8, 2); em.AddRI(10, 2);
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

    // read the current value of an lvalue -> rax
    void LoadLValueVal(Expr t)
    {
        switch (t)
        {
            case NameExpr n when n.Lcl != null: em.Load64(0, 5, SlotDispOf(n.Lcl)); return;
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
            case NameExpr n when n.Lcl != null: em.Store64(5, SlotDispOf(n.Lcl), 0); return;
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
                if (m.PropAccess.IsStatic) { em.MovRR(7, 0); em.Call(ImageBuilder.FnLabel(im, m.PropAccess.Setter)); return; }
                Eval(m.Target);
                em.MovRR(7, 0);                  // rdi = obj
                em.Push(0);                      // value
                em.Pop(6);                       // rsi = value
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                em.Call(ImageBuilder.FnLabel(im, m.PropAccess.Setter));
                return;
            case IndexExpr i when i.IndexerProp != null:
                Eval(i.Target); em.Push(0);
                Eval(i.Index); em.Push(0);
                em.Push(0);                      // value
                em.Pop(2); em.Pop(6); em.Pop(7);
                em.TestRR(7, 7);
                em.Jcc("e", "rt_throw_null");
                em.Call(ImageBuilder.FnLabel(im, i.IndexerProp.Setter));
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
