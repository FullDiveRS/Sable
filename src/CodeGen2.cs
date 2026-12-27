namespace Sablec;

// ---------------------------------------------------------------------------
// CodeGen part 2: expressions, calls, boxing, strings, try/catch/finally,
// intrinsics. Result of every Eval lands in RAX.
// ---------------------------------------------------------------------------

public sealed partial class CodeGen
{
    public string ConcatFn = "rt_exit";

    MethodSymbol ThisSlotSym;

    // ================= expressions =================
    public void Eval(Expr e)
    {
        switch (e)
        {
            case LitExpr l: EvalLit(l); break;
            case ParenExpr p: Eval(p.Inner); break;
            case ThisExpr: LoadThis(); break;
            case NameExpr n: EvalName(n); break;
            case MemberExpr m: EvalMember(m); break;
            case IndexExpr i: EvalIndex(i); break;
            case NewExpr nw: EvalNew(nw); break;
            case CastExpr c: EvalCast(c); break;
            case IsExpr isE: EvalIs(isE); break;
            case AsExpr a: EvalAs(a); break;
            case UnaryExpr u: EvalUnary(u); break;
            case BinaryExpr b: EvalBinary(b); break;
            case LogicalExpr l2: EvalLogical(l2); break;
            case AssignExpr a2: EvalAssign(a2); break;
            case TernaryExpr t: EvalTernary(t); break;
            case IncDecExpr i2: EvalIncDec(i2); break;
            case InterpExpr i3: EvalInterp(i3); break;
            case BoxExpr bx: Eval(bx.Inner); BoxValue(0, bx.Inner.Type); break;
            case UnboxExpr u2: EvalUnbox(u2); break;
            case StrOfExpr s2: Eval(s2.Inner); EmitStrConvert(s2.Inner.Type); break;
            default: throw new Exception("codegen: unsupported expr " + e.GetType().Name);
        }
    }

    void EvalLit(LitExpr l)
    {
        switch (l.LitKind)
        {
            case 0: em.MovRI(0, l.IntVal); break;
            case 1: em.MovRI(0, l.IntVal); break;
            case 2: em.MovRI(0, BitConverter.DoubleToInt64Bits(l.DblVal)); break;
            case 3: em.MovRI(0, l.BoolVal ? 1 : 0); break;
            case 4: em.MovRI(0, l.CharVal); break;
            case 5: em.LeaRip(0, $"d_str_{StrIdx(l.StrVal)}"); break;
            case 6: em.XorRR(0, 0); break;
        }
    }

    string InternStr(string s) => s; // literal table contains all user strings; index lookup below
    int StrIdx(string s) => im.StringIndex.TryGetValue(s, out int i) ? i : AddRuntimeString(s);

    // strings the codegen needs that are not user literals (enum constant names, concat of names)
    int AddRuntimeString(string s)
    {
        // should not happen: BuildData adds enum constant names and class names.
        // fallback: reuse empty literal to stay correct-ish
        return im.StringIndex.TryGetValue("", out int i) ? i : 0;
    }

    void EvalName(NameExpr n)
    {
        if (n.CallSym != null)
        {
            var m = n.CallSym;
            if (m.IsStatic)
            {
                EmitArgsStatic(n.CallArgs, m);
                em.Call(ImageBuilder.FnLabel(im, m));
            }
            else
            {
                EmitArgsWithReceiverStaticThis(n.CallArgs, m);
                em.Call(ImageBuilder.FnLabel(im, m));
            }
            // stack-arg cleanup: per-arch register budget (x86: everything on the stack)
            if (RegArgs.Length == 0) em.AddRI(4, 4 * ((n.CallArgs?.Count ?? 0) + (m.IsStatic ? 0 : 1)));
            else
            {
                int regSlots = m.IsStatic ? RegArgs.Length : RegArgs.Length - 1;
                if ((n.CallArgs?.Count ?? 0) > regSlots) em.AddRI(4, Abi.PointerSize(arch) * (n.CallArgs.Count - regSlots));
            }
            return;
        }
        if (n.Lcl != null) { em.Load64(0, 5, SlotDispOf(n.Lcl)); return; }
        if (n.Fld != null) { LoadField(n.Fld); return; }
        if (n.PropSym2 != null) { LoadProperty(n.PropSym2, null); return; }
        if (n.IsBaseRef) { LoadThis(); return; }
        throw new Exception("codegen: unbound name " + n.Name);
    }

    void LoadField(FieldSymbol f)
    {
        if (f.IsConst && f.ConstValue != null && !f.IsEnumInternal) { LoadConstValue(f.ConstValue); return; }
        if (f.IsStatic) { em.Load64Rip(0, SfSym(f)); return; }
        LoadThis();
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        LoadFieldOfObj(0, f);
    }

    void LoadFieldOfObj(int objReg, FieldSymbol f)
    {
        // result -> rax
        if (objReg != 0) em.MovRR(0, objReg);
        LoadTyped(0, 0, f.Offset, f.Type);
    }

    void LoadTyped(int dst, int baseReg, int disp, SType t)
    {
        if (t == Analyzer.TInt) em.MovsxdMem(dst, baseReg, disp);
        else if (t == Analyzer.TChar) em.Movzx16(dst, baseReg, disp);
        else if (t == Analyzer.TBool) em.Movzx8(dst, baseReg, disp);
        else em.Load64(dst, baseReg, disp);
    }

    void LoadConstValue(object v)
    {
        switch (v)
        {
            case long l: em.MovRI(0, l); break;
            case int i: em.MovRI(0, i); break;
            case double d: em.MovRI(0, BitConverter.DoubleToInt64Bits(d)); break;
            case bool b: em.MovRI(0, b ? 1 : 0); break;
            case char c: em.MovRI(0, c); break;
            case string s: em.LeaRip(0, $"d_str_{im.StringIndex[s]}"); break;
            default: em.XorRR(0, 0); break;
        }
    }

    void LoadProperty(PropSym p, Expr target)
    {
        var getter = p.Getter;
        if (p.IsStatic) { em.Call(ImageBuilder.FnLabel(im, getter)); return; }
        if (target != null) Eval(target);
        else LoadThis();
        em.MovRR(7, 0);
        em.TestRR(7, 7);
        em.Jcc("e", "rt_throw_null");
        em.Call(ImageBuilder.FnLabel(im, getter));
    }

    // ================= member access =================
    void EvalMember(MemberExpr m)
    {
        if (m.PrimConstKind != 0)
        {
            switch (m.PrimConstKind)
            {
                case 1: em.MovRI(0, Convert.ToInt64(m.PrimConst)); break;
                case 2: em.MovRI(0, (long)m.PrimConst); break;
                case 3: em.MovRI(0, BitConverter.DoubleToInt64Bits((double)m.PrimConst)); break;
                case 4: em.MovRI(0, (bool)m.PrimConst ? 1 : 0); break;
                case 5: em.MovRI(0, (char)m.PrimConst); break;
                case 6: em.LeaRip(0, $"d_str_{StrIdx((string)m.PrimConst)}"); break;
            }
            return;
        }
        if (m.IsLengthProp)
        {
            Eval(m.Target);
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_null");
            em.Load64(0, 0, 8);
            return;
        }
        if (m.Field != null)
        {
            if (m.IsBareStatic || m.Field.IsStatic) { LoadField(m.Field); return; }
            Eval(m.Target);
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_null");
            LoadFieldOfObj(0, m.Field);
            return;
        }
        if (m.PropAccess != null)
        {
            LoadProperty(m.PropAccess, m.IsBareStatic ? null : m.Target);
            return;
        }
        if (m.Method != null)
        {
            EmitMethodCall(m.Target, m.Method, m.CallArgs, m.IsBareStatic, m.IsBaseCall);
            return;
        }
        throw new Exception("codegen: unbound member " + m.Name);
    }

    // ================= calls =================
    void EmitMethodCall(Expr target, MethodSymbol m, List<Expr> args, bool bareStatic, bool baseCall)
    {
        // enum builtins
        if (m.EnumBuiltin != 0)
        {
            string q = ImageBuilder.Sanitize(m.Owner.QualifiedName);
            string lbl = m.EnumBuiltin switch
            {
                1 => $"fn_enum_{q}_name",
                2 => $"fn_enum_{q}_ordinal",
                3 => $"fn_enum_{q}_compareTo",
                4 => $"fn_enum_{q}_values",
                _ => $"fn_enum_{q}_valueOf",
            };
            if (m.EnumBuiltin == 4) { em.Call(lbl); return; }
            if (m.IsStatic) // valueOf
            {
                EmitArgsStatic(args, m);
                em.Call(lbl);
                return;
            }
            // instance: name/ordinal/compareTo
            if (baseCall || target == null) LoadThis(); else { Eval(target); }
            em.MovRR(7, 0);
            EmitArgsStatic(args, null, skipRegs: true);   // compareTo's single arg into rsi
            em.Call(lbl);
            return;
        }

        if (m.IsStatic || bareStatic)
        {
            EmitArgsStatic(args, m);
            em.Call(ImageBuilder.FnLabel(im, m));
            return;
        }

        // interface-typed receiver?
        bool ifaceDispatch = m.Owner.IsInterface && target != null && target.Type is ClassType tt && tt.Sym.IsInterface;

        if (baseCall)
        {
            // non-virtual: this from current frame
            EmitArgsWithReceiverStaticThis(args, m);
            em.Call(ImageBuilder.FnLabel(im, m));
            return;
        }

        if (ifaceDispatch)
        {
            // evaluate receiver, then args, dispatch through itable
            EmitArgsWithReceiver(args, m, target, useIface: true, ifaceSym: ((ClassType)target.Type).Sym, slot: -1, method: m);
            return;
        }

        if (m.VtSlot >= 0)
        {
            EmitArgsWithReceiver(args, m, target, useIface: false, ifaceSym: null, slot: m.VtSlot, method: m);
            return;
        }

        // non-virtual instance method
        EmitArgsWithReceiver(args, m, target, useIface: false, ifaceSym: null, slot: -1, method: m);
    }

    // static args: extras pushed, first 6 popped into regs
    void EmitArgsStatic(List<Expr> args, MethodSymbol m, bool skipRegs = false)
    {
        int n = args?.Count ?? 0;
        int regs = RegArgs.Length;
        if (regs == 0)
        {
            // i386 cdecl: everything on the stack, right-to-left (arg0 on top)
            for (int i = n - 1; i >= 0; i--) { Eval(args[i]); em.Push(0); }
            return;
        }
        for (int i = n - 1; i >= regs; i--) { Eval(args[i]); em.Push(0); }
        for (int i = 0; i < Math.Min(n, regs); i++) { Eval(args[i]); em.Push(0); }
        if (!skipRegs)
            for (int i = Math.Min(n, regs) - 1; i >= 0; i--) em.Pop(RegArgs[i]);
        else
        {
            // single-arg convenience: leave one value in RegArgs[1] (used by enum compareTo)
            if (n == 1) { em.Pop(RegArgs[1]); }
        }
    }

    void EmitArgsWithReceiverStaticThis(List<Expr> args, MethodSymbol m)
    {
        int n = args?.Count ?? 0;
        int regs = Abi.MaxRegArgs(arch);   // register slots for args (receiver holds ArgRegs[0])
        for (int i = n - 1; i >= regs; i--) { Eval(args[i]); em.Push(0); }
        for (int i = 0; i < Math.Min(n, regs); i++) { Eval(args[i]); em.Push(0); }
        for (int i = Math.Min(n, regs) - 1; i >= 0; i--) em.Pop(RegArgs[i + 1]);   // arg0 -> RegArgs[1] (receiver in ArgRegs[0])
        LoadThis();
        em.MovRR(7, 0);   // rdi = this (already there)
        em.TestRR(7, 7);
        em.Jcc("e", "rt_throw_null");
    }

    // receiver-first call. After: dispatch.
    void EmitArgsWithReceiver(List<Expr> args, MethodSymbol m, Expr receiver, bool useIface, ClassSymbol ifaceSym, int slot, MethodSymbol method)
    {
        int n = args?.Count ?? 0;
        // receiver evaluated FIRST (C# order) and parked in a frame slot
        var proto = new LocalSymbol { Name = "$recv", Type = receiver.Type, IsTemp = true };
        int recvSlot = TempSlot(("recv", receiver), proto);
        Eval(receiver);
        em.Store64(5, -8 * (recvSlot + 1), 0);
        // stack layout at the call must be [extras (arg5+)] with the receiver
        // popped before them: push extras (deepest first), then reg args, then
        // the receiver on top — pops take receiver, then reg args, leaving the
        // extras as the top of the stack for the callee
        int regs = Abi.MaxRegArgs(arch);
        for (int i = n - 1; i >= regs; i--) { Eval(args[i]); em.Push(0); }
        for (int i = 0; i < Math.Min(n, regs); i++) { Eval(args[i]); em.Push(0); }
        em.Load64(0, 5, -8 * (recvSlot + 1));
        em.Push(0);
        if (regs > 0)
        {
            em.Pop(Abi.ReceiverReg(arch));              // receiver register — never overlaps the arg regs above
            em.TestRR(Abi.ReceiverReg(arch), Abi.ReceiverReg(arch));
            em.Jcc("e", "rt_throw_null");
            for (int i = Math.Min(n, regs) - 1; i >= 0; i--) em.Pop(RegArgs[i + 1]);  // arg regs shifted by receiver
        }
        // i386: the receiver stays on the stack as the first stack word ([esp] at the call)

        int recv = Abi.ReceiverReg(arch);
        if (useIface)
        {
            EmitIfaceDispatch(recv, ifaceSym, method);
        }
        else if (slot >= 0)
        {
            if (regs > 0)
            {
                em.Load64(0, recv, 0);
                em.CallMem(0, 8 + slot * Abi.PointerSize(arch));
            }
            else
            {
                // i386: receiver is at [esp]; load its vtable and dispatch
                em.Load64(0, 4, 0);
                em.CallMem(0, 8 + slot * Abi.PointerSize(arch));
            }
        }
        else
        {
            em.Call(ImageBuilder.FnLabel(im, method));
        }
        // caller cleans the stack-arg area
        if (regs == 0) em.AddRI(4, 4 * (n + 1));        // i386: args + receiver word
        else if (n > regs) em.AddRI(4, Abi.PointerSize(arch) * (n - regs));
    }

    void IfaceCall(Expr target, ClassSymbol iface, MethodSymbol method)
    {
        Eval(target);
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        em.MovRR(1, 0);
        EmitIfaceDispatch(1, iface, method);
    }

    void IfaceCallLoaded(int objReg, ClassSymbol iface, MethodSymbol method)
    {
        em.MovRR(1, objReg);
        em.TestRR(1, 1);
        em.Jcc("e", "rt_throw_null");
        EmitIfaceDispatch(1, iface, method);
    }

    void EmitIfaceDispatch(int objReg, ClassSymbol iface, MethodSymbol method)
    {
        string tiSym = $"d_ti_{ImageBuilder.Sanitize(iface.QualifiedName)}";
        string q = null; // resolved at runtime
        em.Load64(0, objReg, 0);            // vtable
        em.Load64(0, 0, 0);                 // class typeinfo
        em.Load64(8, 0, 24);                // r8 = iface count
        em.Load64(9, 0, 32);                // r9 = iface array
        em.XorRR(10, 10);                   // r10 = i
        string loopL = L("ifl"), foundL = L("iff"), nf = L("ifnf"), done = L("ifd");
        em.Label(loopL);
        em.CmpRR(8, 10);
        em.Jcc("be", nf);                   // exhausted -> cast error
        em.Load64Idx(2, 9, 10, 8, 0);       // rdx = ifaces[i]
        em.LeaRip(11, tiSym);
        em.CmpRR(2, 11);
        em.Jcc("e", foundL);
        em.AddRI(10, 1);
        em.Jmp(loopL);
        em.Label(foundL);
        // pairs: [r9 + i*16] = ti, [r9 + i*16 + 8] = table
        em.MovRR(11, 10);
        em.ShlRI(11, 4);
        em.AddRR(11, 9);
        em.Load64(0, 11, 8);                // rax = slot table
        em.MovRR(7, objReg);                // rdi = receiver — callees expect `this` in RDI
        em.CallMem(0, method.IfaceSlot * 8);
        em.Jmp(done);
        em.Label(nf);
        em.Jmp("rt_throw_cast");            // not found (should not happen for verified programs)
        em.Label(done);
    }

    // ================= index =================
    void EvalIndex(IndexExpr i)
    {
        if (i.IndexerProp != null)
        {
            // target[index]
            Eval(i.Target);
            em.Push(0);
            Eval(i.Index);
            em.Push(0);
            em.Pop(6);                       // rsi = index (arg1)
            em.Pop(7);                       // rdi = target
            em.TestRR(7, 7);
            em.Jcc("e", "rt_throw_null");
            em.Call(ImageBuilder.FnLabel(im, i.IndexerProp.Getter));
            return;
        }
        Eval(i.Target);
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        em.Push(0);
        Eval(i.Index);
        em.Pop(1);                           // rcx = array/string
        // bounds
        em.Load64(2, 1, 8);                  // len
        em.CmpRR(0, 2);
        em.Jcc("ge", "rt_throw_oob");
        em.TestRR(0, 0);
        em.Jcc("s", "rt_throw_oob");
        if (i.TypeString)
        {
            em.ShlRI(0, 1);
            em.AddRR(1, 0);
            em.Movzx16(0, 1, 16);
            return;
        }
        var at = (ArrayType)i.Target.Type;
        int sz = ImageBuilder.ElemSize(at.Elem);
        switch (sz)
        {
            case 1: em.Movzx8Idx(0, 1, 0, 1, 16); break;
            case 2: em.Movzx16Idx(0, 1, 0, 2, 16); break;
            case 4: em.MovsxdIdx(0, 1, 0, 4, 16); break;
            default: em.Load64Idx(0, 1, 0, 8, 16); break;
        }
    }

    // ================= new =================
    void EvalNew(NewExpr n)
    {
        if (n.ArrayDepth == 1)
        {
            var elem = n.ElemType;
            int sz = ImageBuilder.ElemSize(elem);
            string vtSym = $"d_vt_arr_{ImageBuilder.Sanitize(ArrayKeyOf(elem))}";
            if (n.ArrayInit != null)
            {
                int count = n.ArrayInit.Count;
                long bytes = (16 + (long)sz * count + 15) / 16 * 16;
                em.MovRI(7, bytes);
                em.Call("rt_alloc");
                em.LeaRip(1, vtSym);
                em.Store64(0, 0, 1);
                em.MovRI(1, count);
                em.Store64(0, 8, 1);
                var proto = new LocalSymbol { Name = "$arr", Type = Analyzer.TObject, IsTemp = true };
                int arrSlot = TempSlot(("arr", n), proto);
                em.Store64(5, -8 * (arrSlot + 1), 0);
                for (int i = 0; i < count; i++)
                {
                    Eval(n.ArrayInit[i]);
                    em.Load64(1, 5, -8 * (arrSlot + 1));
                    StoreElem(1, 16 + i * sz, 0, elem);
                }
                em.Load64(0, 5, -8 * (arrSlot + 1));
                return;
            }
            // dynamic size
            Eval(n.ArraySize);
            em.TestRR(0, 0);
            em.Jcc("s", "rt_throw_negsize");
            em.Push(0);                   // count
            // bytes = align16(16 + count*sz)
            em.MovRI(2, sz);
            em.ImulRR(2, 0);              // rdx = count*sz  (count in rax)
            em.AddRI(2, 16);
            em.AddRI(2, 15);
            em.MovRI(10, -16);
            em.AndRR(2, 10);
            em.MovRR(7, 2);
            em.Call("rt_alloc");
            em.Pop(1);                    // rcx = count
            em.Push(0);                   // arr
            em.LeaRip(10, vtSym);
            em.Store64(0, 0, 10);
            em.Store64(0, 8, 1);          // len
            em.Pop(0);                    // rax = arr
            return;
        }

        // object creation
        var cs = n.CtorOwner;
        int size = cs.InstanceSize;
        // NOTE: obj lives in a frame slot, NOT on the arg stack — the arg
        // pushes must be the top-most entries so RestoreArgs pops them.
        var objProto = new LocalSymbol { Name = "$newobj", Type = Analyzer.TObject, IsTemp = true };
        int objSlot = TempSlot(("newobj", n), objProto);
        em.MovRI(7, size);
        em.Call("rt_alloc");
        em.LeaRip(10, $"d_vt_{ImageBuilder.Sanitize(cs.QualifiedName)}");
        em.Store64(0, 0, 10);
        em.Store64(5, -8 * (objSlot + 1), 0);             // save obj
        EmitArgsPreamble(n.Args, isInstanceCallee: true);
        RestoreArgs(n.Args);                              // args -> rsi..r9
        em.Load64(7, 5, -8 * (objSlot + 1));              // rdi = obj
        if (n.Ctor != null)
        {
            em.Call(ImageBuilder.FnLabel(im, n.Ctor));
        }
        em.Load64(0, 5, -8 * (objSlot + 1));              // rax = obj
        int regSlots = RegArgs.Length - 1;                // instance callee: ArgRegs[0] holds `this`
        if (regSlots == 0) em.AddRI(4, 4 * (n.Args?.Count ?? 0) + 4);      // i386: args + this
        else if ((n.Args?.Count ?? 0) > regSlots) em.AddRI(4, Abi.PointerSize(arch) * (n.Args.Count - regSlots));
    }

    string ArrayKeyOf(SType t) => t switch
    {
        PrimType p => p.Name,
        ClassType c => c.Sym.QualifiedName,
        _ => "object",
    };

    void StoreElem(int arrReg, int disp, int src, SType elem)
    {
        // [arr + disp] = src (src=rax convention callers pass src reg)
        if (elem == Analyzer.TInt) em.Store32(arrReg, disp, src);
        else if (elem == Analyzer.TChar) em.Store16(arrReg, disp, src);
        else if (elem == Analyzer.TBool) em.Store8(arrReg, disp, src);
        else em.Store64(arrReg, disp, src);
    }

    void EmitArgsPreamble(List<Expr> args, bool isInstanceCallee)
    {
        int n = args?.Count ?? 0;
        int regSlots = RegArgs.Length - (isInstanceCallee ? 1 : 0);   // instance callees lose ArgRegs[0] to `this`
        for (int i = n - 1; i >= regSlots; i--) { Eval(args[i]); em.Push(0); }
        for (int i = 0; i < Math.Min(n, regSlots); i++) { Eval(args[i]); em.Push(0); }
    }

    void RestoreArgs(List<Expr> args, bool isInstanceCallee = true)
    {
        int n = args?.Count ?? 0;
        int regSlots = RegArgs.Length - (isInstanceCallee ? 1 : 0);
        for (int i = Math.Min(n, regSlots) - 1; i >= 0; i--) em.Pop(RegArgs[i + 1]);
        // extras remain on the stack — callee reads them; caller cleans after call
    }

    // ================= casts / is / as =================
    void EvalCast(CastExpr c)
    {
        var tt = c.TargetType;
        var it = c.Inner.Type;
        Eval(c.Inner);
        var tpT = tt as PrimType;
        if (tpT != null && it is PrimType)
        {
            ConvertNum(it, tpT);
            return;
        }
        if (tpT != null && it.IsRef) { EvalUnboxFrom(0, tpT); return; }
        if (tt.IsRef && it is PrimType pt2)
        {
            // `string`/`object` values are already heap references (builtin
            // aliases of String/Object) — casting them to a ref type is an
            // identity upcast, NOT a box
            if (pt2.Kind == Prim.String || pt2.Kind == Prim.Object) return;
            BoxValue(0, pt2); return;
        }
        if (tt.IsRef && it.IsRef)
        {
            if (tt is ArrayType && it is ArrayType)
            {
                // exact element type check
                em.TestRR(0, 0);
                string okA = L("castok");
                em.Jcc("e", okA);
                em.MovRR(7, 0);
                em.Load64(1, 7, 0);
                em.Load64(1, 1, 0);
                em.LeaRip(2, $"d_ti_{ImageBuilder.Sanitize(ArrayKeyOf(((ArrayType)tt).Elem))}");
                em.CmpRR(1, 2);
                em.Jcc("ne", "rt_throw_cast");
                em.Label(okA);
                return;
            }
            em.TestRR(0, 0);
            string ok = L("castok");
            em.Jcc("e", ok);
            em.Push(0);
            em.MovRR(7, 0);
            em.LeaRip(6, $"d_ti_{ImageBuilder.Sanitize(((ClassType)tt).Sym.QualifiedName)}");
            em.Call("rt_isinstance");
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_cast");
            em.Pop(0);
            em.Label(ok);
            return;
        }
    }

    void ConvertNum(SType from, SType to)
    {
        if (to == Analyzer.TDouble)
        {
            if (from == Analyzer.TDouble) return;
            em.CvtSi2sd(0, 0);               // 64-bit src (int is sign-extended)
            em.MovsdGprFromXmm(0, 0);
            return;
        }
        if (from == Analyzer.TDouble)
        {
            em.MovsdXmmFromGpr(0, 0);
            if (to == Analyzer.TLong) { em.CvtTsd2si(0, 0); }
            else { em.CvtTsd2si32(0, 0); em.MovsxdEax(0); }
            return;
        }
        if (to == Analyzer.TChar)
        {
            em.ShlRI(0, 48);
            em.ShrRI(0, 48);                 // zero-extend low 16
            return;
        }
        if (from == Analyzer.TChar)
        {
            // char -> int/long: already zero-extended
            return;
        }
        if (to == Analyzer.TInt && from == Analyzer.TLong) em.MovsxdEax(0);
        // int->long: already sign-extended
    }

    void EvalUnboxFrom(int objReg, PrimType tp)
    {
        // obj in objReg (or rax if objReg==0? we standardize: rax holds obj on entry)
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        em.MovRR(1, 0);
        em.Load64(0, 1, 0);                  // vtable
        em.Load64(0, 0, 0);                  // ti
        em.LeaRip(2, $"d_ti_{BoxNameOf(tp)}");
        em.CmpRR(0, 2);
        em.Jcc("ne", "rt_throw_cast");
        em.MovRR(0, 1);
        switch (tp.Kind)
        {
            case Prim.Int: em.MovsxdMem(0, 1, ImageBuilder.BoxValueOff); break;
            case Prim.Long or Prim.Double: em.Load64(0, 1, ImageBuilder.BoxValueOff); break;
            case Prim.Bool: em.Movzx8(0, 1, ImageBuilder.BoxValueOff); break;
            case Prim.Char: em.Movzx16(0, 1, ImageBuilder.BoxValueOff); break;
        }
    }

    string BoxNameOf(PrimType tp) => tp.Kind switch
    {
        Prim.Int => "__BoxInt", Prim.Long => "__BoxLong", Prim.Double => "__BoxDouble",
        Prim.Bool => "__BoxBool", _ => "__BoxChar",
    };
    int BoxIndexOf(PrimType tp) => tp.Kind switch
    {
        Prim.Int => 0, Prim.Long => 1, Prim.Double => 2, Prim.Bool => 3, _ => 4,
    };

    void EvalUnbox(UnboxExpr u) { Eval(u.Inner); EvalUnboxFrom(0, u.UnboxType); }

    // box value in rax of prim type -> rax = object
    void BoxValue(int valReg, SType t)
    {
        if (valReg != 0) em.MovRR(0, valReg);
        em.Push(0);                          // save value
        em.MovRI(7, 16);
        em.Call("rt_alloc");
        em.Pop(1);                           // rcx = value
        int b = BoxIndexOf((PrimType)t);
        em.LeaRip(2, $"d_vt___Box{b switch { 0 => "Int", 1 => "Long", 2 => "Double", 3 => "Bool", _ => "Char" }}");
        em.Store64(0, 0, 2);
        switch (((PrimType)t).Kind)
        {
            case Prim.Int: em.Store32(0, ImageBuilder.BoxValueOff, 1); break;
            case Prim.Long or Prim.Double: em.Store64(0, ImageBuilder.BoxValueOff, 1); break;
            case Prim.Bool: em.Store8(0, ImageBuilder.BoxValueOff, 1); break;
            case Prim.Char: em.Store16(0, ImageBuilder.BoxValueOff, 1); break;
        }
    }

    void EvalIs(IsExpr e)
    {
        Eval(e.Inner);
        if (e.IsNullTest)
        {
            em.TestRR(0, 0);
            em.SetCc("ne", 0);
            em.MovzxRR8(0, 0);
            return;
        }
        string done = L("isdone");
        em.TestRR(0, 0);
        em.Jcc("e", done);                   // null -> false
        em.MovRR(7, 0);
        em.LeaRip(6, $"d_ti_{ImageBuilder.Sanitize(e.TestType.Sym.QualifiedName)}");
        em.Call("rt_isinstance");
        em.Label(done);
    }

    void EvalAs(AsExpr e)
    {
        Eval(e.Inner);
        em.TestRR(0, 0);
        string done = L("asdone");
        em.Jcc("e", done);
        em.Push(0);
        em.MovRR(7, 0);
        em.LeaRip(6, $"d_ti_{ImageBuilder.Sanitize(e.AsType.Sym.QualifiedName)}");
        em.Call("rt_isinstance");
        em.TestRR(0, 0);
        string isNull = L("asnull");
        em.Jcc("e", isNull);
        em.Pop(0);                            // obj
        em.Jmp(done);
        em.Label(isNull);
        em.AddRI(4, 8);
        em.XorRR(0, 0);
        em.Label(done);
    }

    // ================= unary =================
    void EvalUnary(UnaryExpr u)
    {
        if (u.UserOp != null)
        {
            Eval(u.Operand);
            em.MovRR(7, 0);
            em.Call(ImageBuilder.FnLabel(im, u.UserOp));
            return;
        }
        Eval(u.Operand);
        var t = u.Operand.Type;
        switch (u.Op)
        {
            case "-":
                if (t == Analyzer.TDouble)
                {
                    em.MovRI(10, unchecked((long)0x8000000000000000));
                    em.XorRR(0, 10);
                }
                else if (t == Analyzer.TInt || t == Analyzer.TChar)
                {
                    if (arch == Arch.Arm64) em.Neg(0); else { em.B.Add(0xF7); em.B.Add(ModRMByte(3, 3, 0)); }   // neg eax
                    em.MovsxdEax(0);
                }
                else em.Neg(0);
                break;
            case "~":
                if (t == Analyzer.TInt || t == Analyzer.TChar)
                {
                    if (arch == Arch.Arm64) em.Not(0); else { em.B.Add(0xF7); em.B.Add(ModRMByte(3, 2, 0)); }   // not eax
                    em.MovsxdEax(0);
                }
                else em.Not(0);
                break;
            case "!":
                em.TestRR(0, 0);
                em.SetCc("e", 0);
                em.MovzxRR8(0, 0);
                break;
        }
    }

    static byte ModRMByte(int mod, int reg, int rm) => (byte)((mod << 6) | ((reg & 7) << 3) | (rm & 7));

    // ================= binary =================
    void EvalBinary(BinaryExpr b)
    {
        if (b.StringConcat)
        {
            Eval(b.Left);
            em.Push(0);
            Eval(b.Right);
            em.Pop(7);                       // rdi = left
            em.MovRR(6, 0);                  // rsi = right
            em.Call(ConcatFn);
            return;
        }
        if (b.UserOp != null)
        {
            Eval(b.Left);
            em.Push(0);
            Eval(b.Right);
            em.Pop(7);                       // rdi = left
            em.MovRR(6, 0);                  // rsi = right
            em.Call(ImageBuilder.FnLabel(im, b.UserOp));
            return;
        }
        string op = b.Op;
        if (op == "??")
        {
            Eval(b.Left);
            em.TestRR(0, 0);
            string end = L("nullok");
            em.Jcc("ne", end);
            Eval(b.Right);
            em.Label(end);
            return;
        }
        if (op == "<<" || op == ">>" || op == ">>>")
        {
            Eval(b.Right);
            em.Push(0);
            Eval(b.Left);
            em.Pop(1);                       // rcx = count
            bool isInt = b.Type == Analyzer.TInt;
            if (isInt)
            {
                switch (op)
                {
                    case "<<": if (arch == Arch.Arm64) { em.ShlRC(0); em.MovsxdEax(0); } else { em.B.Add(0xD3); em.B.Add(ModRMByte(3, 4, 0)); em.MovsxdEax(0); } break;
                    case ">>": if (arch == Arch.Arm64) { em.SarRC(0); em.MovsxdEax(0); } else { em.B.Add(0xD3); em.B.Add(ModRMByte(3, 7, 0)); em.MovsxdEax(0); } break;
                    case ">>>": if (arch == Arch.Arm64) { em.ShrRC(0); em.MovsxdEax(0); } else { em.B.Add(0xD3); em.B.Add(ModRMByte(3, 5, 0)); em.MovsxdEax(0); } break;
                }
            }
            else
            {
                switch (op)
                {
                    case "<<": em.ShlRC(0); break;
                    case ">>": em.SarRC(0); break;
                    case ">>>": em.ShrRC(0); break;
                }
            }
            return;
        }

        // generic: L pushed, R in rax, pop L into rcx
        bool isDouble = b.Type == Analyzer.TDouble || b.Left.Type == Analyzer.TDouble || b.Right.Type == Analyzer.TDouble;
        bool isInt32 = b.Type == Analyzer.TInt;
        Eval(b.Left);
        em.Push(0);
        Eval(b.Right);
        em.Pop(1);                           // rcx = L, rax = R

        switch (op)
        {
            case "+":
                if (isDouble) DoubleBin(0x58);
                else if (isInt32) { em.Add32RR(0, 1); em.MovsxdEax(0); }
                else em.AddRR(0, 1);
                break;
            case "-":
                if (isDouble) DoubleBinRev(0x5C);
                else if (isInt32) { em.MovRR(2, 0); em.MovRR(0, 1); em.Sub32RR(0, 2); em.MovsxdEax(0); }
                else { em.MovRR(2, 0); em.MovRR(0, 1); em.SubRR(0, 2); }
                break;
            case "*":
                if (isDouble) DoubleBin(0x59);
                else if (isInt32) { em.Imul32RR(0, 1); em.MovsxdEax(0); }
                else em.ImulRR(0, 1);
                break;
            case "/":
                if (isDouble) { DoubleBinRev(0x5E); }
                else if (isInt32) DivMod32(false);
                else DivMod64(false);
                break;
            case "%":
                if (isDouble) { /* double % not supported */ em.XorRR(0, 0); }
                else if (isInt32) DivMod32(true);
                else DivMod64(true);
                break;
            case "&": case "|": case "^":
                if (isInt32)
                {
                    if (op == "&") { em.And32RR(0, 1); }
                    else if (op == "|") { em.Or32RR(0, 1); }
                    else em.Xor32RR(0, 1);
                    em.MovsxdEax(0);
                }
                else if (op == "&") em.AndRR(0, 1);
                else if (op == "|") em.OrRR(0, 1);
                else em.XorRR(0, 1);
                break;
            case "==": case "!=":
                if (isDouble) DoubleCmp(op, false);
                else
                {
                    if (isInt32) em.Cmp32RR(1, 0); else em.CmpRR(1, 0);
                    em.SetCc(op == "==" ? "e" : "ne", 0);
                    em.MovzxRR8(0, 0);
                }
                break;
            case "<": case "<=": case ">": case ">=":
                if (isDouble) DoubleCmp(op, true);
                else
                {
                    if (isInt32) em.Cmp32RR(1, 0); else em.CmpRR(1, 0);
                    string cc = op switch { "<" => "l", "<=" => "le", ">" => "g", _ => "ge" };
                    em.SetCc(cc, 0);
                    em.MovzxRR8(0, 0);
                }
                break;
            default:
                throw new Exception("codegen: op " + op);
        }
    }

    // xmm0 = L (already as bits in rcx), xmm1 = R (rax); op xmm0 = L op R
    void DoubleBin(byte opcode)
    {
        if (arch == Arch.X86) throw X86LongError();
        em.MovsdXmmFromGpr(0, 1);            // xmm0 = L
        em.MovsdXmmFromGpr(1, 0);            // xmm1 = R
        if (arch == Arch.Arm64) { em.MovsdXmmFromGpr(0, 0); em.MovsdXmmFromGpr(1, 1); em.Ucomisd(1, 0); em.MovsdGprFromXmm(0, 0); }
        else { em.B.Add(0xF2); em.B.Add(0x0F); em.B.Add(opcode); em.B.Add(ModRMByte(3, 0, 1)); }
        em.MovsdGprFromXmm(0, 0);
    }

    // non-commutative: result = L op R with L in rcx, R in rax
    void DoubleBinRev(byte opcode) => DoubleBin(opcode);

    void DoubleCmp(string op, bool ordered)
    {
        if (arch == Arch.X86) throw X86LongError();
        if (arch == Arch.Arm64)
        {
            // A64: fcmp sets the VS (overflow) flag for unordered — no parity flag
            em.MovsdXmmFromGpr(0, 0);
            em.MovsdXmmFromGpr(1, 1);
            em.Ucomisd(1, 0);
            string cc2 = op switch { "==" => "e", "!=" => "ne", "<" => "lt", "<=" => "le", ">" => "gt", _ => "ge" };
            string nanL = L("dnan"), end = L("dend");
            em.Jcc("o", nanL);               // unordered
            em.SetCc(cc2, 0);
            em.Jmp(end);
            em.Label(nanL);
            if (op == "!=" && !ordered) em.MovRI(0, 1); else em.XorRR(0, 0);
            em.Label(end);
            return;                           // cset already yields a clean 0/1
        }
        em.MovsdXmmFromGpr(0, 0);            // xmm0 = R
        em.MovsdXmmFromGpr(1, 1);            // xmm1 = L
        em.Ucomisd(1, 0);                    // compare L vs R
        string cc = op switch { "==" => "e", "!=" => "ne", "<" => "b", "<=" => "be", ">" => "a", _ => "ae" };
        if (ordered)  // < <= > >= : NaN -> false
        {
            string nanL = L("dnan");
            em.Jcc("p", nanL);
            em.SetCc(cc, 0);
            string end = L("dend");
            em.Jmp(end);
            em.Label(nanL);
            em.XorRR(0, 0);
            em.Label(end);
            em.MovzxRR8(0, 0);
        }
        else if (op == "==")
        {
            em.SetCc("e", 0);
            string end = L("dend");
            string nanL = L("dnan");
            em.Jcc("p", nanL);               // unordered -> false
            em.Jmp(end);
            em.Label(nanL);
            em.XorRR(0, 0);
            em.Label(end);
            em.MovzxRR8(0, 0);
        }
        else // != : NaN -> true
        {
            string nanL = L("dnan");
            string end = L("dend");
            em.Jcc("p", nanL);
            em.SetCc("ne", 0);
            em.Jmp(end);
            em.Label(nanL);
            em.MovRI(0, 1);
            em.Label(end);
            em.MovzxRR8(0, 0);
        }
    }

    void DivMod32(bool mod)
    {
        // rcx = L, rax = R
        string done = L("divdone");
        // guard INT_MIN / -1
        em.CmpRI(1, -1);
        string normal = L("divnorm");
        em.Jcc("ne", normal);
        em.Mov32RI(10, int.MinValue);
        em.Cmp32RR(0, 10);
        string notMin = L("divnotmin");
        em.Jcc("ne", notMin);
        em.Mov32RI(0, int.MinValue);         // result = INT_MIN (mod -> 0)
        if (mod) em.XorRR(0, 0);
        em.MovsxdEax(0);
        em.Jmp(done);
        em.Label(notMin);
        em.Label(normal);
        if (arch == Arch.Arm64)
        {
            // sdiv is well-defined for INT_MIN / -1 on AArch64 — no guard needed
            em.MovRR(2, 0);                  // w2 = L
            em.DivRR(0, 1);                  // w0 = L / R (sdiv via helper op)
            if (mod) em.ModRR(0, 1, 2);      // w0 = L % R (msub)
        }
        else
        {
            em.MovRR(2, 1);                      // rdx = L
            em.MovRR(1, 0);                      // rcx = R (reuse rcx: old L saved in rdx)
            em.MovRR(0, 2);                      // rax = L
            em.Cdq32();
            em.Idiv32(1);
            if (mod) { em.MovRR(0, 2); }         // remainder in edx
            em.MovsxdEax(0);
        }
        em.Label(done);
    }

    void DivMod64(bool mod)
    {
        if (arch == Arch.X86)
            throw new CompileException(new List<Diagnostic> { new Diagnostic($"--arch x86: 64-bit (long) arithmetic is not implemented yet — the value model needs a memory-backed redesign. Plumbing (encoder, ABI, ELF32) is in place; see ARCHITECTURE.md.", new Span("<codegen>", 1, 1), true) });
        string done = L("divdone64");
        em.CmpRI(1, -1);
        string normal = L("divnorm64");
        em.Jcc("ne", normal);
        em.MovRI(10, long.MinValue);
        em.CmpRR(0, 10);
        string notMin = L("divnotmin64");
        em.Jcc("ne", notMin);
        if (mod) em.XorRR(0, 0); else em.MovRI(0, long.MinValue);
        em.Jmp(done);
        em.Label(notMin);
        em.Label(normal);
        if (arch == Arch.Arm64)
        {
            em.MovRR(2, 0);                  // x2 = L
            em.DivRR(0, 1);                  // x0 = L / R
            if (mod) em.ModRR(0, 1, 2);      // x0 = L % R
        }
        else
        {
            em.MovRR(2, 1);
            em.MovRR(1, 0);
            em.MovRR(0, 2);
            em.Cqo();
            em.Idiv(1);
            if (mod) em.MovRR(0, 2);
        }
        em.Label(done);
    }

    void EvalLogical(LogicalExpr l)
    {
        string falseL = L("lf"), end = L("lend");
        Eval(l.Left);
        em.TestRR(0, 0);
        if (l.IsAnd) em.Jcc("e", falseL); else em.Jcc("ne", end);
        Eval(l.Right);
        em.TestRR(0, 0);
        if (l.IsAnd) em.Jcc("e", falseL);
        else em.Jcc("ne", end);
        em.MovRI(0, 1);
        em.Jmp(end);
        em.Label(falseL);
        em.XorRR(0, 0);
        em.Label(end);
    }

    void EvalTernary(TernaryExpr t)
    {
        string elseL = L("telse"), end = L("tend");
        Eval(t.Cond);
        em.TestRR(0, 0);
        em.Jcc("e", elseL);
        Eval(t.Then);
        em.Jmp(end);
        em.Label(elseL);
        Eval(t.Else);
        em.Label(end);
    }
}
