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
        // constant folding: pure arithmetic / const-field expressions become literals
        // (ConstEval returns null for anything with side effects or unknown values)
        if (e is BinaryExpr or UnaryExpr or ParenExpr or NameExpr or MemberExpr)
        {
            object cv = an.ConstEval(e);
            if (cv != null)
            {
                var lt = e.Type as PrimType;
                if (lt != null || e.Type == null)
                {
                    var lit = new LitExpr { Type = e.Type };
                    bool ok = true;
                    if (cv is long l2)
                        switch (lt?.Kind)
                        {
                            case Prim.Long: lit.IntVal = l2; lit.LitKind = 1; break;
                            case Prim.Char: lit.CharVal = unchecked((char)l2); lit.LitKind = 4; break;
                            case Prim.Bool: lit.BoolVal = l2 != 0; lit.LitKind = 3; break;
                            default: lit.IntVal = l2; lit.LitKind = 0; break;
                        }
                    else if (cv is double d2) { lit.DblVal = d2; lit.LitKind = 2; }
                    else if (cv is bool b2) { lit.BoolVal = b2; lit.LitKind = 3; }
                    else if (cv is char c2) { lit.CharVal = c2; lit.LitKind = 4; }
                    else if (cv is string s2) { lit.StrVal = s2; lit.LitKind = 5; }
                    else ok = false;
                    if (ok) { EvalLit(lit); return; }
                }
            }
        }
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
            case RefArgExpr r: EmitAddressOf(r.Inner); break;
            case LambdaExpr lam: EvalLambdaStub(lam); break;
            case AwaitExpr aw: EvalAwaitStub(aw); break;
            default: throw new Exception("codegen: unsupported expr " + e.GetType().Name);
        }
    }

    // lambdas/await: full implementations arrive with the closure + async passes
    void EvalLambdaStub(LambdaExpr l) => EvalLambda(l);
    void EvalAwaitStub(AwaitExpr a) => EvalAwait(a);

    // Closure allocation: heap object with the closure class's vtable and one
    // field per captured local (values copied at creation). rax = object.
    void EvalLambda(LambdaExpr lam)
    {
        var cs = lam.ClosureSym;
        em.MovRI(7, cs.InstanceSize);
        em.Call("rt_alloc");
        int vtR = arch == Arch.X86 ? 6 : 10;
        em.LeaRip(vtR, $"d_vt_{ImageBuilder.Sanitize(cs.QualifiedName)}");
        em.Store64(0, 0, vtR);
        var proto = new LocalSymbol { Name = "$closure", Type = Analyzer.TObject, IsTemp = true };
        int objSlot = TempSlot(("closure", lam), proto);
        int objDisp = -8 * (objSlot + 1);
        em.Store64(5, objDisp, 0);                    // park the object
        for (int ci = 0; ci < lam.Captures.Count; ci++)
        {
            var (local, field) = lam.Captures[ci];
            var viaParent = ci < lam.TransitiveFields.Count ? lam.TransitiveFields[ci] : null;
            em.Push(0);
            em.Load64(0, 5, objDisp);                 // obj
            em.Push(0);
            if (viaParent != null)
            {
                // value lives in the PARENT closure (this closure is created
                // inside the parent's Invoke, so `this` is the parent object)
                LoadThis();
                em.Load64(0, 0, viaParent.Offset);
            }
            else
            {
                int disp = SlotDispOf(local);
                em.Load64(0, 5, disp);                // captured value
                if (local.IsRefParam) em.Load64(0, 0, 0); // ref param: deref
            }
            em.Pop(1);                                // rcx = obj
            em.Store64(1, field.Offset, 0);           // [obj+off] = value
            em.Pop(1);                                // balance
        }
        if (lam.CaptureThis)
        {
            em.Push(0);
            em.Load64(0, 5, objDisp);                 // obj
            em.Push(0);
            if (lam.ThisFromParent)
            {
                LoadThis();
                em.Load64(0, 0, lam.ParentLambda.ThisField.Offset);   // parent.$c_this
            }
            else LoadThis();                          // the user object directly
            em.Pop(1);                                // rcx = obj
            em.Store64(1, lam.ThisField.Offset, 0);
            em.Pop(1);                                // balance
        }
        em.Load64(0, 5, objDisp);                     // rax = closure object
    }

    void EvalAwait(AwaitExpr a) => throw new Exception("codegen: await outside async (analyzer bug)");

    void EvalLit(LitExpr l)
    {
        switch (l.LitKind)
        {
            case 0: em.MovRI(0, l.IntVal); break;
            case 1:
                if (Is32) { em.Mov32RI(0, unchecked((int)l.IntVal)); em.Mov32RI(2, unchecked((int)(l.IntVal >> 32))); }
                else em.MovRI(0, l.IntVal);
                break;
            case 2:
                long bits = BitConverter.DoubleToInt64Bits(l.DblVal);
                if (Is32) { em.Mov32RI(0, unchecked((int)bits)); em.Mov32RI(2, unchecked((int)(bits >> 32))); }
                else em.MovRI(0, bits);
                break;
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
                if (StructCallBegin(("ret", m, n, "ns"), m, out int sd)) { em.Call(ImageBuilder.FnLabel(im, m)); StructCallEnd(sd); }
                else em.Call(ImageBuilder.FnLabel(im, m));
            }
            else
            {
                EmitArgsWithReceiverStaticThis(n.CallArgs, m);
                if (StructCallBegin(("ret", m, n, "ni"), m, out int nd)) { em.Call(ImageBuilder.FnLabel(im, m)); StructCallEnd(nd); }
                else em.Call(ImageBuilder.FnLabel(im, m));
            }
            // stack-arg cleanup: word-based (wide args push two words on 32-bit)
            var cslots = AssignArgWords(n.CallArgs ?? new List<Expr>(), hasReceiver: !m.IsStatic);
            CleanupStackArgs(cslots, n.CallArgs ?? new List<Expr>(), !m.IsStatic);
            return;
        }
        if (n.Lcl != null)
        {
            // struct locals evaluate to their STORAGE ADDRESS: plain locals
            // store the bytes inline in the frame; params (by-value or ref)
            // store a POINTER to the storage in their slot
            if (IsStructType(n.Lcl.Type))
            {
                int d = SlotDispOf(n.Lcl);
                if (n.Lcl.IsParam || n.Lcl.IsRefParam)
                {
                    em.Load64(0, 5, d);
                    return;
                }
                em.MovRR(0, 5);
                em.AddRI(0, d);
                return;
            }
            em.Load64(0, 5, SlotDispOf(n.Lcl));
            if (n.Lcl.IsRefParam) em.Load64(0, 0, 0);    // ref/out param: slot holds a pointer
            return;
        }
        if (n.Fld != null) { LoadField(n.Fld); return; }
        if (n.PropSym2 != null) { LoadProperty(n.PropSym2, null); return; }
        if (n.IsBaseRef) { LoadThis(); return; }
        throw new Exception("codegen: unbound name " + n.Name);
    }

    // &lvalue for ref/out arguments: leaves the ADDRESS of the storage in rax.
    void EmitAddressOf(Expr lv)
    {
        switch (lv)
        {
            case NameExpr n when n.Lcl != null:
                if (IsStructType(n.Lcl.Type) && (n.Lcl.IsParam || n.Lcl.IsRefParam))
                { em.Load64(0, 5, SlotDispOf(n.Lcl)); return; }   // slot holds the pointer
                if (n.Lcl.IsRefParam) { em.Load64(0, 5, SlotDispOf(n.Lcl)); return; }   // already a pointer
                em.MovRR(0, 5);
                em.AddRI(0, SlotDispOf(n.Lcl));
                return;
            case NameExpr n when n.Fld != null && !n.Fld.IsStatic:
                LoadThis();
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                em.AddRI(0, n.Fld.Offset);
                return;
            case NameExpr n when n.Fld != null:
                em.Load64Rip(0, SfSym(n.Fld));
                return;
            case MemberExpr m when m.Field != null && !m.Field.IsStatic:
                Eval(m.Target);
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                em.AddRI(0, m.Field.Offset);
                return;
            case MemberExpr m when m.Field != null:
                em.Load64Rip(0, SfSym(m.Field));
                return;
            case IndexExpr i when i.IndexerProp == null:
            {
                Eval(i.Target);
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                em.Push(0);
                Eval(i.Index);
                em.Pop(3);                       // rbx = array
                em.MovRR(1, 0);                  // rcx = index
                int lenR2 = arch == Arch.X86 ? 6 : 10;
                em.Load64(lenR2, 3, 8);          // length
                em.CmpRR(1, lenR2);
                em.Jcc("ge", "rt_throw_oob");
                em.TestRR(1, 1);
                em.Jcc("s", "rt_throw_oob");
                var at = (ArrayType)i.Target.Type;
                int sz = ImageBuilder.ElemSize(at.Elem);
                int shift = sz switch { 1 => 0, 2 => 1, 4 => 2, _ => 3 };
                em.ShlRI(1, shift);
                em.MovRR(0, 3);
                em.AddRI(0, 16);
                em.AddRR(0, 1);
                return;
            }
            default:
                throw new Exception("codegen: bad ref/out argument target");
        }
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
        // struct-typed loads yield an ADDRESS (value lives inline)
        if (t is ClassType cst && cst.Sym.IsStruct)
        {
            em.MovRR(dst, baseReg);
            em.AddRI(dst, disp);
            return;
        }
        if (t == Analyzer.TInt) em.MovsxdMem(dst, baseReg, disp);
        else if (t == Analyzer.TChar) em.Movzx16(dst, baseReg, disp);
        else if (t == Analyzer.TBool) em.Movzx8(dst, baseReg, disp);
        else LoadValMem(dst, baseReg, disp, t);   // long/double load both halves on 32-bit
    }

    void LoadConstValue(object v)
    {
        switch (v)
        {
            case long l:
                if (Is32) { em.Mov32RI(0, unchecked((int)l)); em.Mov32RI(2, unchecked((int)(l >> 32))); }
                else em.MovRI(0, l);
                break;
            case int i: em.MovRI(0, i); break;
            case double d:
                if (Is32)
                {
                    long b = BitConverter.DoubleToInt64Bits(d);
                    em.Mov32RI(0, unchecked((int)b)); em.Mov32RI(2, unchecked((int)(b >> 32)));
                }
                else em.MovRI(0, BitConverter.DoubleToInt64Bits(d));
                break;
            case bool b: em.MovRI(0, b ? 1 : 0); break;
            case char c: em.MovRI(0, c); break;
            case string s: em.LeaRip(0, $"d_str_{im.StringIndex[s]}"); break;
            default: em.XorRR(0, 0); break;
        }
    }

    void LoadProperty(PropSym p, Expr target)
    {
        var getter = p.Getter;
        if (p.IsStatic)
        {
            if (StructCallBegin(("ret", getter, p, "ps"), getter, out int sd)) { em.Call(ImageBuilder.FnLabel(im, getter)); StructCallEnd(sd); }
            else em.Call(ImageBuilder.FnLabel(im, getter));
            return;
        }
        if (target != null) Eval(target);
        else LoadThis();
        em.MovRR(7, 0);
        em.TestRR(7, 7);
        em.Jcc("e", "rt_throw_null");
        if (StructCallBegin(("ret", getter, p, "pi"), getter, out int gd)) { CallWithStackArgs(getter, 7); StructCallEnd(gd); }
        else CallWithStackArgs(getter, 7);
    }

    // ================= member access =================
    void EvalMember(MemberExpr m)
    {
        if (m.PrimConstKind != 0)
        {
            switch (m.PrimConstKind)
            {
                case 1: em.MovRI(0, Convert.ToInt64(m.PrimConst)); break;
                case 2:
                    long lv = (long)m.PrimConst;
                    if (Is32) { em.Mov32RI(0, unchecked((int)lv)); em.Mov32RI(2, unchecked((int)(lv >> 32))); }
                    else em.MovRI(0, lv);
                    break;
                case 3:
                    long db = BitConverter.DoubleToInt64Bits((double)m.PrimConst);
                    if (Is32) { em.Mov32RI(0, unchecked((int)db)); em.Mov32RI(2, unchecked((int)(db >> 32))); }
                    else em.MovRI(0, db);
                    break;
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
            // struct-typed fields load as an ADDRESS (no copy)
            if (m.Field.Type is ClassType sft && sft.Sym.IsStruct)
            {
                em.AddRI(0, m.Field.Offset);
                return;
            }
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
            if (StructCallBegin(("ret", m, target, "st"), m, out int sd)) { em.Call(ImageBuilder.FnLabel(im, m)); StructCallEnd(sd); }
            else em.Call(ImageBuilder.FnLabel(im, m));
            var sslots = AssignArgWords(args ?? new List<Expr>(), hasReceiver: false);
            CleanupStackArgs(sslots, args ?? new List<Expr>(), false);
            return;
        }

        // interface-typed receiver?
        bool ifaceDispatch = m.Owner.IsInterface && target != null && target.Type is ClassType tt && tt.Sym.IsInterface;

        if (baseCall)
        {
            // non-virtual: this from current frame
            EmitArgsWithReceiverStaticThis(args, m);
            if (StructCallBegin(("ret", m, target, "bc"), m, out int bd)) { em.Call(ImageBuilder.FnLabel(im, m)); StructCallEnd(bd); }
            else em.Call(ImageBuilder.FnLabel(im, m));
            if (RegArgs.Length == 0) CleanupStackArgs(AssignArgWords(args, hasReceiver: true), args);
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

    // static args: extras pushed, first words popped into regs
    void EmitArgsStatic(List<Expr> args, MethodSymbol m, bool skipRegs = false)
    {
        int n = args?.Count ?? 0;
        if (RegArgs.Length == 0)
        {
            // i386 cdecl: everything on the stack, right-to-left (arg0 on top)
            for (int i = n - 1; i >= 0; i--) { Eval(args[i]); PushVal(args[i].Type); }
            return;
        }
        var slots = AssignArgWords(args, hasReceiver: false);
        int regWords = RegArgs.Length;
        // stack words first, in descending word order (PushVal pushes hi, then lo)
        for (int i = n - 1; i >= 0; i--)
            if (slots[i] >= regWords) { Eval(args[i]); PushVal(args[i].Type); }
        // register words in ascending order, popped into RegArgs[0..]
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) { Eval(args[i]); PushVal(args[i].Type); }
        if (!skipRegs)
        {
            int last = -1;
            for (int i = 0; i < n; i++)
                if (slots[i] < regWords) last = slots[i] + ArgWords(args[i].Type) - 1;
            for (int w = last; w >= 0; w--) em.Pop(RegArgs[w]);
        }
        else
        {
            // single-arg convenience: leave one value in RegArgs[1] (enum compareTo)
            if (n == 1) em.Pop(RegArgs[1]);
        }
    }

    void EmitArgsWithReceiverStaticThis(List<Expr> args, MethodSymbol m)
    {
        int n = args?.Count ?? 0;
        if (RegArgs.Length == 0)
        {
            // i386: receiver is stack word 0, pushed LAST (top of stack at call)
            for (int i = n - 1; i >= 0; i--) { Eval(args[i]); PushVal(args[i].Type); }
            LoadThis();
            em.Push(0);
            return;
        }
        var slots = AssignArgWords(args, hasReceiver: true);
        int regWords = RegArgs.Length;
        for (int i = n - 1; i >= 0; i--)
            if (slots[i] >= regWords) { Eval(args[i]); PushVal(args[i].Type); }
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) { Eval(args[i]); PushVal(args[i].Type); }
        int last = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) last = slots[i] + ArgWords(args[i].Type) - 1;
        for (int w = last; w >= 1; w--) em.Pop(RegArgs[w]);   // arg words; word 0 = receiver
        LoadThis();
        PlaceReceiver(0);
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
        // stack layout at the call: [stack words ... | reg words | receiver]
        // stack words pushed first (descending), then reg words ascending,
        // then the receiver on top — pops take receiver, then reg args,
        // leaving the stack words top-most for the callee
        var slots = AssignArgWords(args, hasReceiver: true);
        int regWords = RegArgs.Length;
        for (int i = n - 1; i >= 0; i--)
            if (slots[i] >= regWords) { Eval(args[i]); PushVal(args[i].Type); }
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) { Eval(args[i]); PushVal(args[i].Type); }
        em.Load64(0, 5, -8 * (recvSlot + 1));
        em.Push(0);                                 // receiver on top (stays there on i386)
        if (regWords > 0)
        {
            em.Pop(Abi.ReceiverReg(arch));              // receiver word 0
            em.TestRR(Abi.ReceiverReg(arch), Abi.ReceiverReg(arch));
            em.Jcc("e", "rt_throw_null");
            int last = 0;
            for (int i = 0; i < n; i++)
                if (slots[i] < regWords) last = slots[i] + ArgWords(args[i].Type) - 1;
            for (int w = last; w >= 1; w--) em.Pop(RegArgs[w]);
        }
        // i386: the receiver stays on the stack as the first stack word ([esp] at the call)

        int recv = Abi.ReceiverReg(arch);
        // struct return: the destination buffer register is set here (after arg
        // eval, before dispatch) so nothing clobbers it
        int sretDisp;
        bool hasSret = StructCallBegin(("ret", method, receiver, "vr"), method, out sretDisp);
        if (useIface)
        {
            EmitIfaceDispatch(recv, ifaceSym, method);
        }
        else if (slot >= 0)
        {
            if (regWords > 0)
            {
                em.Load64(0, recv, 0);
                em.CallMem(0, 8 + slot * 8);   // vt slots are 8 bytes on every arch
            }
            else
            {
                // i386: receiver is at [esp]; null-check it, load its vtable,
                // then dispatch through the slot
                em.Load64(0, 4, 0);              // eax = receiver
                em.TestRR(0, 0);
                em.Jcc("e", "rt_throw_null");
                em.Load64(0, 0, 0);              // eax = vtable
                em.CallMem(0, 8 + slot * 8);
            }
        }
        else
        {
            em.Call(ImageBuilder.FnLabel(im, method));
        }
        if (hasSret) StructCallEnd(sretDisp);
        // caller cleans the stack-arg area
        CleanupStackArgs(slots, args);
    }

    void IfaceCall(Expr target, ClassSymbol iface, MethodSymbol method)
    {
        Eval(target);
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_null");
        if (RegArgs.Length == 0)
        {
            em.Push(0);                          // i386: this at [esp] for the callee
            EmitIfaceDispatch(0, iface, method);
            em.AddRI(4, 4);
        }
        else
        {
            em.MovRR(1, 0);
            EmitIfaceDispatch(1, iface, method);
        }
    }

    void IfaceCallLoaded(int objReg, ClassSymbol iface, MethodSymbol method)
    {
        em.TestRR(objReg, objReg);
        em.Jcc("e", "rt_throw_null");
        if (RegArgs.Length == 0)
        {
            em.Push(objReg);                     // i386: this at [esp] for the callee
            EmitIfaceDispatch(objReg, iface, method);
            em.AddRI(4, 4);
        }
        else
        {
            em.MovRR(1, objReg);
            EmitIfaceDispatch(1, iface, method);
        }
    }

    void EmitIfaceDispatch(int objReg, ClassSymbol iface, MethodSymbol method)
    {
        string tiSym = $"d_ti_{ImageBuilder.Sanitize(iface.QualifiedName)}";
        // per-arch scratch sets (i386 has no regs 8-11):
        //   x64/arm64: count=r8 array=r9 idx=r10 target=r11
        //   i386:      count=r2 array=r1 idx=r3 target=r6 (obj rides in reg7)
        //   arm32:     count=r8 array=r9 idx=r10 target=IP
        bool x86 = arch == Arch.X86;
        int rCount = x86 ? 2 : 8, rArray = x86 ? 1 : 9, rIdx = x86 ? 3 : 10, rTarget = x86 ? 6 : (arch == Arch.Arm32 ? 10 : 11);
        int walk = x86 ? 0 : 0;
        string loopL = L("ifl"), foundL = L("iff"), nf = L("ifnf"), done = L("ifd");
        // i386: the receiver sits at [esp] (pushed by every call path); the
        // vtable load must deref the stack word, not objReg
        em.Load64(0, RegArgs.Length == 0 ? 4 : objReg, 0);   // vtable
        em.Load64(0, 0, 0);                 // class typeinfo
        em.Load64(rCount, 0, 24);           // iface count
        em.Load64(rArray, 0, 32);           // iface array
        em.XorRR(rIdx, rIdx);
        em.Label(loopL);
        em.CmpRR(rCount, rIdx);
        em.Jcc("be", nf);                   // exhausted -> cast error
        em.Load64Idx(walk, rArray, rIdx, 8, 0);   // ifaces[i]
        em.LeaRip(rTarget, tiSym);
        em.CmpRR(walk, rTarget);
        em.Jcc("e", foundL);
        em.AddRI(rIdx, 1);
        em.Jmp(loopL);
        em.Label(foundL);
        // pairs: [array + i*16] = ti, +8 = table
        em.MovRR(rTarget, rIdx);
        em.ShlRI(rTarget, 4);
        em.AddRR(rTarget, rArray);
        em.Load64(0, rTarget, 8);           // slot table
        if (RegArgs.Length > 0 && Abi.ReceiverReg(arch) != objReg) em.MovRR(Abi.ReceiverReg(arch), objReg);   // i386: receiver already at [esp]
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
            CallWithStackArgs(i.IndexerProp.Getter, 7, 6);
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
        var at = i.Target.Type as ArrayType;
        // struct elements: return the element's ADDRESS (inline storage)
        if (at != null && at.Elem is ClassType sts && sts.Sym.IsStruct)
        {
            int sz2 = ImageBuilder.ElemSize(at.Elem);
            em.MovRI(2, sz2);
            em.ImulRR(2, 0);                 // rdx = sz * idx
            em.AddRR(2, 1);                  // + array
            em.AddRI(2, 16);
            em.MovRR(0, 2);
            return;
        }
        if (i.TypeString)
        {
            em.ShlRI(0, 1);
            em.AddRR(1, 0);
            em.Movzx16(0, 1, 16);
            return;
        }
        var at2 = (ArrayType)i.Target.Type;
        int sz = ImageBuilder.ElemSize(at2.Elem);
        switch (sz)
        {
            case 1: em.Movzx8Idx(0, 1, 0, 1, 16); break;
            case 2: em.Movzx16Idx(0, 1, 0, 2, 16); break;
            case 4: em.MovsxdIdx(0, 1, 0, 4, 16); break;
            default: LoadElemTypedIdx(1, at2.Elem, 0); break;   // wide: loads both halves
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
            em.MovRI(arch == Arch.X86 ? 6 : 10, -16);
            em.AndRR(2, arch == Arch.X86 ? 6 : 10);
            em.MovRR(7, 2);
            em.Call("rt_alloc");
            em.Pop(1);                    // rcx = count
            em.Push(0);                   // arr
            int vtR2 = arch == Arch.X86 ? 6 : 10;
            em.LeaRip(vtR2, vtSym);
            em.Store64(0, 0, vtR2);
            em.Store64(0, 8, 1);          // len
            em.Pop(0);                    // rax = arr
            return;
        }

        // object creation
        var cs = n.CtorOwner;
        // struct creation: zero a frame temp, run the ctor with this = temp
        if (cs.IsStruct)
        {
            int ssize = cs.InstanceSize;
            var sproto = StructProto("$newstruct", n.Type);
            int sobjSlot = TempSlot(("newstruct", n), sproto);
            int sdisp = -8 * (sobjSlot + 1);
            ZeroFrameRange(sdisp, ssize);
            EmitArgsPreamble(n.Args, isInstanceCallee: true);
            if (RegArgs.Length == 0) { em.Load64(0, 5, sdisp); em.Push(0); }   // i386: receiver on top
            else RestoreArgs(n.Args);
            if (RegArgs.Length > 0) em.Load64(Abi.ReceiverReg(arch), 5, sdisp);   // this = temp
            if (n.Ctor != null) em.Call(ImageBuilder.FnLabel(im, n.Ctor));
            int regSlots2 = RegArgs.Length - 1;
            CleanupStackArgs(AssignArgWords(n.Args, hasReceiver: true), n.Args);
            em.MovRR(0, 5);
            em.AddRI(0, sdisp);                               // rax = temp address
            return;
        }
        int size = cs.InstanceSize;
        // NOTE: obj lives in a frame slot, NOT on the arg stack — the arg
        // pushes must be the top-most entries so RestoreArgs pops them.
        var objProto = new LocalSymbol { Name = "$newobj", Type = Analyzer.TObject, IsTemp = true };
        int objSlot = TempSlot(("newobj", n), objProto);
        em.MovRI(7, size);
        em.Call("rt_alloc");
        em.LeaRip(arch == Arch.X86 ? 6 : 10, $"d_vt_{ImageBuilder.Sanitize(cs.QualifiedName)}");
        em.Store64(0, 0, arch == Arch.X86 ? 6 : 10);
        em.Store64(5, -8 * (objSlot + 1), 0);             // save obj
        EmitArgsPreamble(n.Args, isInstanceCallee: true);
        if (RegArgs.Length == 0) { em.Load64(0, 5, -8 * (objSlot + 1)); em.Push(0); }   // i386: receiver on top
        else RestoreArgs(n.Args);
        if (RegArgs.Length > 0)
            em.Load64(Abi.ReceiverReg(arch), 5, -8 * (objSlot + 1));          // this = obj
        if (n.Ctor != null)
        {
            em.Call(ImageBuilder.FnLabel(im, n.Ctor));
        }
        else
        {
            // no user ctor: run the synthesized default ctor so instance field
            // initializers actually execute
            var dc = ImageBuilder.GetDefaultCtor(im, cs);
            if (dc != null) em.Call(ImageBuilder.FnLabel(im, dc));
        }
        em.Load64(0, 5, -8 * (objSlot + 1));              // rax = obj
        int regSlots = RegArgs.Length - 1;                // instance callee: ArgRegs[0] holds `this`
        CleanupStackArgs(AssignArgWords(n.Args, hasReceiver: true), n.Args);
    }

    string ArrayKeyOf(SType t) => t switch
    {
        PrimType p => p.Name,
        ClassType c => c.Sym.QualifiedName,
        _ => "object",
    };

    void StoreElem(int arrReg, int disp, int src, SType elem)
    {
        // [arr + disp] = value (fixed offset — array-init lists)
        if (elem == Analyzer.TInt) em.Store32(arrReg, disp, src);
        else if (elem == Analyzer.TChar) em.Store16(arrReg, disp, src);
        else if (elem == Analyzer.TBool) em.Store8(arrReg, disp, src);
        else StoreValMem(arrReg, disp, elem);
    }

    void EmitArgsPreamble(List<Expr> args, bool isInstanceCallee)
    {
        int n = args?.Count ?? 0;
        if (RegArgs.Length == 0)
        {
            // i386 cdecl: args on the stack (caller pushes the receiver after)
            for (int i = n - 1; i >= 0; i--) { Eval(args[i]); PushVal(args[i].Type); }
            return;
        }
        var slots = AssignArgWords(args, hasReceiver: true);
        int regWords = RegArgs.Length;
        for (int i = n - 1; i >= 0; i--)
            if (slots[i] >= regWords) { Eval(args[i]); PushVal(args[i].Type); }
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) { Eval(args[i]); PushVal(args[i].Type); }
    }

    void RestoreArgs(List<Expr> args, bool isInstanceCallee = true)
    {
        int n = args?.Count ?? 0;
        if (RegArgs.Length == 0) return;   // i386: args remain on the stack
        var slots = AssignArgWords(args, hasReceiver: true);
        int regWords = RegArgs.Length;
        int last = 0;
        for (int i = 0; i < n; i++)
            if (slots[i] < regWords) last = slots[i] + ArgWords(args[i].Type) - 1;
        for (int w = last; w >= 1; w--) em.Pop(RegArgs[w]);
        // extras remain on the stack — callee reads them; caller cleans after call
    }

    // ================= casts / is / as =================
    void EvalCast(CastExpr c)
    {
        var tt = c.TargetType;
        var it = c.Inner.Type;
        Eval(c.Inner);
        var tpT = tt as PrimType;
        if (tpT != null && it is PrimType && !it.IsRef)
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
            if (from == Analyzer.TLong && Is32) { WideL2D(); return; }
            if (Is32)
            {
                // int -> double: cvtsi2sd reads the 32-bit register
                em.CvtSi2sd32(0, 0);
                em.MovsdGprFromXmm(0, 0);
                return;
            }
            em.CvtSi2sd(0, 0);               // 64-bit src (int is sign-extended)
            em.MovsdGprFromXmm(0, 0);
            return;
        }
        if (from == Analyzer.TDouble)
        {
            if (to == Analyzer.TLong)
            {
                if (Is32) { WideD2L(); return; }
                em.MovsdXmmFromGpr(0, 0);
                em.CvtTsd2si(0, 0);
                return;
            }
            em.MovsdXmmFromGpr(0, 0);
            em.CvtTsd2si32(0, 0);
            if (!Is32) em.MovsxdEax(0);
            return;
        }
        if (to == Analyzer.TChar)
        {
            if (arch == Arch.X86) { em.AndRI32(0, 0xFFFF); return; }   // keep low 16 bits
            if (arch == Arch.Arm32) { A32(0xE6C00070u); return; }      // uxth r0, r0
            em.ShlRI(0, 48);
            em.ShrRI(0, 48);                 // zero-extend low 16
            return;
        }
        if (from == Analyzer.TChar)
        {
            // char -> int/long: already zero-extended (hi word already 0 on 32-bit loads)
            return;
        }
        if (to == Analyzer.TInt && from == Analyzer.TLong)
        {
            // long -> int: low word is the value mod 2^32 — on 32-bit the low
            // word IS reg0; just keep it
            if (!Is32) em.MovsxdEax(0);
            return;
        }
        if (to == Analyzer.TLong && from == Analyzer.TInt)
        {
            // int -> long: sign-extend into the high word on 32-bit
            if (Is32) em.Cdq();              // edx = sign(eax)
            return;
        }
        // int->long on 64-bit: already sign-extended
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
            case Prim.Long or Prim.Double:
                LoadValMem(0, 1, ImageBuilder.BoxValueOff, tp.Kind == Prim.Long ? Analyzer.TLong : Analyzer.TDouble);
                break;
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

    // box value in (rax[,edx]) of prim type -> rax = object
    void BoxValue(int valReg, SType t)
    {
        if (valReg != 0) em.MovRR(0, valReg);
        PushVal(t);                          // save value (pair-aware)
        em.MovRI(7, 16);
        em.Call("rt_alloc");
        PopValPair(1, 6, t);                 // rcx/r6 = value pair
        int b = BoxIndexOf((PrimType)t);
        em.LeaRip(arch == Arch.X86 ? 6 : 2, $"d_vt___Box{b switch { 0 => "Int", 1 => "Long", 2 => "Double", 3 => "Bool", _ => "Char" }}");
        em.Store64(0, 0, arch == Arch.X86 ? 6 : 2);
        switch (((PrimType)t).Kind)
        {
            case Prim.Int: em.Store32(0, ImageBuilder.BoxValueOff, 1); break;
            case Prim.Long or Prim.Double:
                em.Store64(0, ImageBuilder.BoxValueOff, 1);
                if (Is32) em.Store64(0, ImageBuilder.BoxValueOff + 4, 6);
                break;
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
            if (StructCallBegin(("ret", u.UserOp, u, "u"), u.UserOp, out int ud)) { em.Call(ImageBuilder.FnLabel(im, u.UserOp)); StructCallEnd(ud); }
            else em.Call(ImageBuilder.FnLabel(im, u.UserOp));
            return;
        }
        Eval(u.Operand);
        var t = u.Operand.Type;
        if (Is32 && Wide(t))
        {
            switch (u.Op)
            {
                case "-":
                    if (t == Analyzer.TDouble)
                    {
                        // sign-flip: xor the high word with 0x80000000
                        if (arch == Arch.X86) X86(0x81, ModRM(3, 6, 2), 0x00, 0x00, 0x00, 0x80);   // xor edx, 0x80000000
                        else
                        {
                            A32(0xE3A06001u);          // mov r6, #1
                            A32(0xE1A06FF6u);          // mov r6, r6, ror 31
                            A32(0xE0222006u);          // eor r2, r2, r6
                        }
                    }
                    else WideNeg();
                    break;
                case "~": WideNot(); break;
            }
            return;
        }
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
                    em.Neg(0);
                    em.MovsxdEax(0);
                }
                else em.Neg(0);
                break;
            case "~":
                if (t == Analyzer.TInt || t == Analyzer.TChar)
                {
                    em.Not(0);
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
            if (RegArgs.Length == 0)
            {
                em.Push(0);                  // i386: push right on top of left
                em.Call(ConcatFn);
                em.AddRI(4, 8);              // caller cleans both words
            }
            else
            {
                em.Pop(7);                   // rdi = left
                em.MovRR(6, 0);              // rsi = right
                em.Call(ConcatFn);
            }
            return;
        }
        if (b.UserOp != null)
        {
            Eval(b.Left);
            em.Push(0);
            Eval(b.Right);
            em.Pop(7);                       // rdi = left
            em.MovRR(6, 0);                  // rsi = right
            if (StructCallBegin(("ret", b.UserOp, b, "b"), b.UserOp, out int bd)) { em.Call(ImageBuilder.FnLabel(im, b.UserOp)); StructCallEnd(bd); }
            else em.Call(ImageBuilder.FnLabel(im, b.UserOp));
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
            if (Wide(b.Type)) { WideShift(op == "<<", op == ">>>"); return; }
            if (isInt)
            {
                switch (op)
                {
                    case "<<": em.ShlRC(0); em.MovsxdEax(0); break;
                    case ">>": em.SarRC(0); em.MovsxdEax(0); break;
                    case ">>>": em.ShrRC(0); em.MovsxdEax(0); break;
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

        // wide (long/double) path on the 32-bit backends: L pair on the stack,
        // R pair in (0,2); pop L into (1,6) and dispatch to the wide ops
        bool isDoubleW = b.Type == Analyzer.TDouble || b.Left.Type == Analyzer.TDouble || b.Right.Type == Analyzer.TDouble;
        if (Is32 && (Wide(b.Type) || isDoubleW))
        {
            Eval(b.Left);
            PushVal(b.Left.Type);
            Eval(b.Right);
            PopValPair(1, 6, b.Left.Type);   // (1,6) = L pair, (0,2) = R pair
            switch (op)
            {
                case "+": if (isDoubleW) { WideDoubleLoad(1, 6); em.AddSD(0, 1); WideDoubleStoreBack(); } else WideAdd(1, 6); break;
                case "-": if (isDoubleW) { WideDoubleLoad(1, 6); em.SubSD(0, 1); WideDoubleStoreBack(); } else WideSub(1, 6); break;
                case "*": if (isDoubleW) { WideDoubleLoad(1, 6); em.MulSD(0, 1); WideDoubleStoreBack(); } else WideMul(1, 6); break;
                case "/": if (isDoubleW) { WideDoubleLoad(1, 6); em.DivSD(0, 1); WideDoubleStoreBack(); } else WideDivMod(1, 6, false); break;
                case "%": WideDivMod(1, 6, true); break;
                case "&": WideAnd(1, 6); break;
                case "|": WideOr(1, 6); break;
                case "^": WideXor(1, 6); break;
                case "==": case "!=": case "<": case "<=": case ">": case ">=":
                    if (isDoubleW) WideDoubleCmp(op); else WideCmp(op, 1, 6);
                    break;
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
        // reg1 = L (dividend), reg0 = R (divisor)
        string done = L("divdone"), normal = L("divnorm");
        // divide by zero -> Sable DivideByZeroException (not a SIGFPE crash)
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_div0");
        // guard INT_MIN / -1 (idiv raises #DE; C# unchecked: result = INT_MIN / 0)
        em.CmpRI(0, -1);
        em.Jcc("ne", normal);
        em.Mov32RI(2, int.MinValue);
        em.Cmp32RR(1, 2);
        string notMin = L("divnotmin");
        em.Jcc("ne", notMin);
        if (mod) em.XorRR(0, 0);
        else em.Mov32RI(0, int.MinValue);    // result = INT_MIN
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
        else if (arch == Arch.Arm32)
        {
            // signed divmod via the unsigned rt_udivmod32 helper + sign fixup.
            // sem3 (physical r4) tracks signs: bit0 = L was negative, bit1 = R negative.
            string lpos = L("divlpos32"), dodiv = L("divdo32"),
                   qneg = L("divqneg32"), qdone = L("divqdone32"),
                   rdone = L("divrdone32");
            em.Push(3);
            em.TestRR(1, 1);
            em.Jcc("ns", lpos);              // L >= 0
            em.Neg(1);                       // L = |L|
            em.MovRI(3, 1);                  // bit0: L negative
            em.TestRR(0, 0);
            em.Jcc("ns", dodiv);             // R >= 0 (bits 01)
            em.Neg(0);                       // R = |R|
            em.AddRI(3, 2);                  // R < 0 too (bits 11)
            em.Jmp(dodiv);
            em.Label(lpos);
            em.XorRR(3, 3);                  // L >= 0 (bits 0x)
            em.TestRR(0, 0);
            em.Jcc("ns", dodiv);             // R >= 0 (bits 00)
            em.Neg(0);                       // R = |R|
            em.MovRI(3, 2);                  // R < 0 (bits 10)
            em.Label(dodiv);
            em.Call("rt_udivmod32");         // sem0 = |L|/|R|, sem1 = |L|%|R|
            if (mod)
            {
                // remainder sign follows the dividend (bit0)
                em.MovRR(0, 1);
                em.TestRI(3, 1);
                em.Jcc("e", rdone);
                em.Neg(0);
                em.Label(rdone);
                em.Pop(3);
                em.Jmp(done);
            }
            // negate quotient if exactly one operand was negative
            em.TestRI(3, 2);                 // R negative?
            em.Jcc("e", qneg);
            em.TestRI(3, 1);                 // R<0: negate iff L >= 0
            em.Jcc("ne", qdone);
            em.Neg(0);
            em.Jmp(qdone);
            em.Label(qneg);
            em.TestRI(3, 1);                 // R>=0: negate iff L < 0
            em.Jcc("e", qdone);
            em.Neg(0);
            em.Label(qdone);
            em.Pop(3);
            em.Jmp(done);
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
        // 32-bit backends: full wide divmod with the same guards
        if (Is32) { WideDivMod(1, 6, mod); return; }
        // reg1 = L (dividend), reg0 = R (divisor)
        string done = L("divdone64"), normal = L("divnorm64");
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_div0");
        em.CmpRI(1, -1);
        em.Jcc("ne", normal);
        em.MovRI(2, long.MinValue);
        em.CmpRR(1, 2);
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
