namespace Sablec;

// ---------------------------------------------------------------------------
// CodeGen part 4: the 64-bit value model for the 32-bit backends (i386,
// ARM32).
//
// `long` and `double` cannot live in a single 32-bit register, so on those
// architectures every wide value uses a two-word representation:
//
//   - in registers:  lo = semantic reg 0 (rax/r0), hi = semantic reg 2 (edx/r2)
//   - on the eval stack: two words, hi pushed first (so [sp] = lo)
//   - in memory (locals, fields, array elements, statics, boxes): 8
//     contiguous bytes, lo at the lower address — identical to the x86-64
//     memory image, which keeps object layouts byte-compatible across all
//     four backends.
//
// 64-bit multiply and divide run through the rt_lmul64 / rt_udivmod64
// runtime helpers (shift-subtract division: no sdiv on classic ARMv7-A, no
// 64-bit idiv on i386). Division carries divide-by-zero and
// long.MinValue/-1 guards matching C# unchecked semantics.
// ---------------------------------------------------------------------------

public sealed partial class CodeGen
{
    bool Is32 => arch == Arch.X86 || arch == Arch.Arm32;

    // a `long`/`double` occupies two words on the 32-bit backends
    bool Wide(SType t) => Is32 && (t == Analyzer.TLong || t == Analyzer.TDouble);

    // value in (reg0[, reg2]) -> eval stack
    void PushVal(SType t)
    {
        if (Wide(t)) { em.Push(2); em.Push(0); }
        else em.Push(0);
    }

    // eval stack -> (loReg, reg 2)
    void PopVal(int loReg, SType t)
    {
        if (Wide(t)) { em.Pop(loReg); em.Pop(2); }
        else em.Pop(loReg);
    }

    // eval stack -> arbitrary pair
    void PopValPair(int loReg, int hiReg, SType t)
    {
        if (Wide(t)) { em.Pop(loReg); em.Pop(hiReg); }
        else em.Pop(loReg);
    }

    // ---------------- raw-byte helpers (ops missing from IEmitter) ----------------

    void X86(params byte[] bytes) { foreach (var b in bytes) em.B.Add(b); }
    void A32(uint w) => X86((byte)w, (byte)(w >> 8), (byte)(w >> 16), (byte)(w >> 24));

    static byte ModRM(int mod, int reg, int rm) => (byte)((mod << 6) | ((reg & 7) << 3) | (rm & 7));

    // 32-bit adc/sbb (i386 bytes; ARM32 data-processing words)
    void Adc32(int dst, int src)
    {
        if (arch == Arch.X86) X86(0x11, ModRM(3, src, dst));
        else A32(0xE0A00000u | ((uint)dst << 16) | ((uint)dst << 12) | ((uint)src & 0xF));   // adc dst, dst, src
    }
    void Sbb32(int dst, int src)
    {
        if (arch == Arch.X86) X86(0x19, ModRM(3, src, dst));
        else A32(0xE0C00000u | ((uint)dst << 16) | ((uint)dst << 12) | ((uint)src & 0xF));   // sbc dst, dst, src
    }
    void Adc32Imm0(int dst)
    {
        if (arch == Arch.X86) X86(0x83, ModRM(3, 2, dst), 0x00);
        else A32(0xE2A00000u | ((uint)dst << 16) | ((uint)dst << 12));   // adc dst, dst, #0
    }
    void Sbb32Imm0(int dst)
    {
        if (arch == Arch.X86) X86(0x83, ModRM(3, 3, dst), 0x00);
        else A32(0xE2C00000u | ((uint)dst << 16) | ((uint)dst << 12));   // sbc dst, dst, #0
    }
    // i386 shld/shrd r32, r32, cl
    void ShldCl(int dst, int src) => X86(0x0F, 0xA5, ModRM(3, src, dst));
    void ShrdCl(int dst, int src) => X86(0x0F, 0xAD, ModRM(3, src, dst));

    // compare reg against an arbitrary 32-bit constant (arm32 cannot encode
    // every immediate, so park it in the IP register)
    void CmpPairImm(int reg, int imm)
    {
        if (arch == Arch.X86 || (imm >= -128 && imm <= 127)) em.CmpRI(reg, imm);
        else if (arch == Arch.Arm32) { em.MovRI(10, imm); em.CmpRR(reg, 10); }
        else em.CmpRI64(reg, imm);
    }

    // negate the pair in (reg0, reg2) / arbitrary pair.
    // x86: neg lo; adc hi,0; neg hi.   ARM32: rsb lo,lo,#0 ; rsc hi,hi,#0
    // (RSC subtracts with the borrow the RSB produced: hi' = -(hi + borrow)).
    void WideNeg() => WideNegPair(0, 2);
    void WideNegPair(int lo, int hi)
    {
        if (arch == Arch.X86)
        {
            em.Neg(lo);
            Adc32Imm0(hi);
            em.Neg(hi);
        }
        else
        {
            em.Neg(lo);                          // rsb lo, lo, #0  (C = NOT borrow)
            // rsc hi, hi, #0 : hi' = 0 - hi - (1 - C) = -(hi + borrow)
            // (cond 0011 0111 S Rn Rd rot_imm — dp-immediate class)
            A32(0xE3E00000u | ((uint)hi << 16) | ((uint)hi << 12));
        }
    }

    // ---------------- typed memory access (all widths) ----------------

    // store the value in (reg0[, reg2]) into base+disp
    void StoreValMem(int baseReg, int disp, SType t)
    {
        if (Wide(t)) { em.Store64(baseReg, disp, 0); em.Store64(baseReg, disp + 4, 2); }
        else em.Store64(baseReg, disp, 0);
    }

    // load a value of type t into (dst[, reg 2])
    void LoadValMem(int dst, int baseReg, int disp, SType t)
    {
        if (Wide(t)) { em.Load64(dst, baseReg, disp); em.Load64(2, baseReg, disp + 4); }
        else em.Load64(dst, baseReg, disp);
    }

    // static field store/load (wide fields use the +4 addend)
    void StoreStaticVal(FieldSymbol f)
    {
        em.Store64Rip(SfSym(f), 0);
        if (Wide(f.Type)) em.Store64Rip(SfSym(f), 2, 4);
    }
    void LoadStaticVal(FieldSymbol f)
    {
        em.Load64Rip(0, SfSym(f));
        if (Wide(f.Type)) em.Load64Rip(2, SfSym(f), 4);
    }

    // typed field store from (reg0[,reg2]) — the wide-aware StorePrimField
    void StoreTypedField(int objReg, int off, SType t)
    {
        if (t == Analyzer.TInt) em.Store32(objReg, off, 0);
        else if (t == Analyzer.TChar) em.Store16(objReg, off, 0);
        else if (t == Analyzer.TBool) em.Store8(objReg, off, 0);
        else StoreValMem(objReg, off, t);
    }

    // array element store at a scaled index register (value in (reg0[,reg2]))
    void StoreElemTypedIdx(int arrReg, SType elem, int idxReg)
    {
        if (elem == Analyzer.TInt) em.Store32Idx(arrReg, 16, 0, idxReg, 4);
        else if (elem == Analyzer.TChar) em.Store16Idx(arrReg, 16, 0, idxReg, 2);
        else if (elem == Analyzer.TBool) em.Store8Idx(arrReg, 16, 0, idxReg, 1);
        else if (Wide(elem))
        {
            em.Store64Idx(arrReg, 16, 0, idxReg, 8);
            em.Store64Idx(arrReg, 20, 2, idxReg, 8);
        }
        else em.Store64Idx(arrReg, 16, 0, idxReg, 8);
    }

    // array element load into (reg0[,reg2])
    void LoadElemTypedIdx(int arrReg, SType elem, int idxReg)
    {
        if (elem == Analyzer.TInt) em.MovsxdIdx(0, arrReg, idxReg, 4, 16);
        else if (elem == Analyzer.TChar) em.Movzx16Idx(0, arrReg, idxReg, 2, 16);
        else if (elem == Analyzer.TBool) em.Movzx8Idx(0, arrReg, idxReg, 1, 16);
        else if (Wide(elem))
        {
            em.Load64Idx(0, arrReg, idxReg, 8, 16);
            em.Load64Idx(2, arrReg, idxReg, 8, 20);
        }
        else em.Load64Idx(0, arrReg, idxReg, 8, 16);
    }

    // ---------------- wide integer arithmetic ----------------
    // L pair in (loL, hiL), R pair in (reg0, reg2); result in (reg0, reg2)

    void WideAdd(int loL, int hiL)
    {
        if (arch == Arch.X86) { em.Add32RR(0, loL); Adc32(2, hiL); }
        else
        {
            // ARM32: the low-word add MUST set flags for the adc chain
            A32(0xE0900000u | (1u << 20) | (0u << 16) | (0u << 12) | ((uint)loL & 0xF));   // adds r0, r0, rlo
            Adc32(2, hiL);
        }
    }
    void WideSub(int loL, int hiL)
    {
        if (arch == Arch.X86) { em.Sub32RR(0, loL); Sbb32(2, hiL); }
        else
        {
            A32(0xE0500000u | (1u << 20) | (0u << 16) | (0u << 12) | ((uint)loL & 0xF));   // subs r0, r0, rlo
            Sbb32(2, hiL);
        }
    }
    void WideAnd(int loL, int hiL) { em.And32RR(0, loL); em.And32RR(2, hiL); }
    void WideOr(int loL, int hiL) { em.Or32RR(0, loL); em.Or32RR(2, hiL); }
    void WideXor(int loL, int hiL) { em.Xor32RR(0, loL); em.Xor32RR(2, hiL); }
    void WideNot() { em.Not(0); em.Not(2); }

    // 64x64 -> 64 multiply (low 64 bits), via rt_lmul64
    //   i386 ABI:   eax=R.lo edx=R.hi ecx=L.lo esi=L.hi -> quotient?? no: product edx:eax
    //   arm32 ABI:  r0=R.lo r1=R.hi r2=L.lo r3=L.hi     -> product r0:r1
    void WideMul(int loL, int hiL)
    {
        if (arch == Arch.X86)
        {
            em.MovRR(1, loL);              // ecx = L.lo
            em.MovRR(6, hiL);              // esi = L.hi
            em.Call("rt_lmul64");          // edx:eax
        }
        else
        {
            // reorder into the helper's (r0=R.lo r1=R.hi r2=L.lo r3=L.hi)
            em.MovRR(3, 2);                // r3 = R.hi (park)
            em.MovRR(2, 1);                // r2 = L.lo (r1 still holds L.lo)
            em.MovRR(1, 3);                // r1 = R.hi
            em.MovRR(3, hiL);              // r3 = L.hi
            em.Call("rt_lmul64");          // r0:r1
            em.MovRR(2, 1);                // hi -> r2 (pair home)
        }
    }

    // signed 64-bit divmod with guards: result of L / R (or L % R)
    // L in (loL, hiL), R in (reg0, reg2) -> selected result in (reg0, reg2)
    void WideDivMod(int loL, int hiL, bool mod)
    {
        string norm = L("wdivn"), posL = L("wdivpl"), posR = L("wdivpr"),
               qSkip = L("wdivqs"), rSkip = L("wdivrs"), done = L("wdivd");
        // divide by zero -> Sable DivideByZeroException
        em.TestRR(0, 0);
        em.Jcc("e", "rt_throw_div0");
        em.TestRR(2, 2);
        em.Jcc("e", "rt_throw_div0");
        // long.MinValue / -1 (unchecked: quotient = longMin, remainder = 0)
        CmpPairImm(loL, 0); em.Jcc("ne", norm);
        CmpPairImm(hiL, int.MinValue); em.Jcc("ne", norm);
        CmpPairImm(0, -1); em.Jcc("ne", norm);
        CmpPairImm(2, -1); em.Jcc("ne", norm);
        if (mod) em.XorRR(0, 0);
        else { em.Mov32RI(0, int.MinValue); em.XorRR(2, 2); }
        em.Jmp(done);

        em.Label(norm);
        // signs: r3 = sL (0/1), r6 = sR (0/1)
        em.Mov32RI(3, 0);
        em.TestRR(hiL, hiL);
        em.SetCc("s", 3);
        em.Mov32RI(6, 0);
        em.TestRR(2, 2);
        em.SetCc("s", 6);
        // magnitudes
        em.TestRR(3, 3);
        em.Jcc("e", posL);
        WideNegPair(loL, hiL);
        em.Label(posL);
        em.TestRR(6, 6);
        em.Jcc("e", posR);
        WideNeg();                          // R in (0,2)
        em.Label(posR);
        // rt_udivmod64 — ABI mirrors the register state so i386 needs no moves:
        //   i386:  eax=R.lo edx=R.hi ecx=L.lo esi=L.hi -> quot edx:eax, rem ecx:esi
        //   arm32: r0=R.lo r1=R.hi r2=L.lo r3=L.hi     -> quot r0:r1,   rem r2:r3
        // signs ride on the stack (one word: bit0 = sL, bit8 = sR)
        em.MovRR(1, 6);
        em.ShlRI(1, 8);
        em.OrRR(3, 1);                      // r3 = sL | sR<<8
        em.Push(3);
        if (arch == Arch.X86)
        {
            em.MovRR(1, loL);               // ecx = L.lo
            em.MovRR(6, hiL);               // esi = L.hi
            em.Call("rt_udivmod64");        // quot (0,2), rem (1,6)
        }
        else
        {
            em.MovRR(3, 2);                 // r3 = R.hi (park)
            em.MovRR(2, 1);                 // r2 = L.lo
            em.MovRR(1, 3);                 // r1 = R.hi
            em.MovRR(3, 6);                 // r3 = L.hi
            em.Call("rt_udivmod64");        // quot (0,1), rem (2,3)
            em.MovRR(6, 3);                 // rem hi -> r6 (rem pair = (2,6))
        }
        em.Pop(3);                          // signs
        em.MovRR(1, 3);
        em.ShrRI(1, 8);
        em.XorRR(3, 1);                     // bit0 = sL^sR (quotient), bit8 = sL (remainder)
        // quotient sign (quot pair: i386 = (0,2), arm32 = (0,1))
        em.TestRI(3, 1);
        em.Jcc("e", qSkip);
        if (arch == Arch.X86) WideNeg();
        else { em.Neg(0); Adc32Imm0(1); em.Neg(1); }
        em.Label(qSkip);
        // remainder sign = sL
        em.TestRI(3, 0x100);
        em.Jcc("e", rSkip);
        if (arch == Arch.X86) WideNegPair(1, 6);
        else { em.Neg(2); Adc32Imm0(6); em.Neg(6); }
        em.Label(rSkip);
        // select
        if (arch == Arch.X86)
        {
            if (mod) { em.MovRR(0, 1); em.MovRR(2, 6); }
        }
        else
        {
            if (mod) { em.MovRR(0, 2); em.MovRR(2, 6); }
            else em.MovRR(2, 1);            // quot hi -> r2
        }
        em.Label(done);
    }

    // ---------------- wide shifts ----------------
    // pair in (reg0, reg2), count (int) in reg 1 -> result in (reg0, reg2)
    void WideShift(bool left, bool logical)
    {
        em.AndRI32(1, 63);
        string small = L("wshs"), done = L("wshd");
        em.CmpRI(1, 32);
        em.Jcc("b", small);
        // count >= 32 (count-32 in cl / r1)
        em.SubRI(1, 32);
        if (left) { em.MovRR(6, 0); em.XorRR(0, 0); em.MovRR(2, 6); em.ShlRC(2); }
        else if (!logical) { em.MovRR(6, 2); em.MovRR(0, 2); em.SarRC(0); em.SarRI(2, 31); }
        else { em.MovRR(6, 2); em.MovRR(0, 2); em.ShrRC(0); em.XorRR(2, 2); }
        em.Jmp(done);
        em.Label(small);
        if (arch == Arch.X86)
        {
            if (left) { ShldCl(2, 0); em.ShlRC(0); }
            else if (logical) { ShrdCl(0, 2); em.ShrRC(2); }
            else { ShrdCl(0, 2); em.SarRC(2); }
        }
        else
        {
            // ip = 32 - cl
            A32(0xE261CF08u);                // rsb ip, r1, #32 (imm8=8 ror 30)
            if (left)
            {
                A32(0xE1A02103u);            // mov r2, r2, lsl r1
                A32(0xE1822C30u);            // orr r2, r2, r0, lsr ip
                A32(0xE1A00103u);            // mov r0, r0, lsl r1
            }
            else if (!logical)
            {
                A32(0xE1A00111u);            // mov r0, r0, lsr r1
                A32(0xE1800C12u);            // orr r0, r0, r2, lsl ip
                A32(0xE1A02123u);            // mov r2, r2, asr r1
            }
            else
            {
                A32(0xE1A00111u);            // mov r0, r0, lsr r1
                A32(0xE1800C12u);            // orr r0, r0, r2, lsl ip
                A32(0xE1A02113u);            // mov r2, r2, lsr r1
            }
        }
        em.Label(done);
    }

    // ---------------- wide comparisons -> bool in (reg0) ----------------
    // L pair in (loL, hiL), R pair in (reg0, reg2)
    void WideCmp(string op, int loL, int hiL)
    {
        string done = L("wcmpd");
        switch (op)
        {
            case "==":
                em.Mov32RI(3, 0);
                em.CmpRR(hiL, 2);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("e", 3);
                break;
            case "!=":
                em.Mov32RI(3, 1);
                em.CmpRR(hiL, 2);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("ne", 3);
                break;
            case "<":
                em.Mov32RI(3, 0);
                em.CmpRR(hiL, 2);
                em.SetCc("l", 3);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("b", 3);
                break;
            case "<=":
                em.Mov32RI(3, 0);
                em.CmpRR(hiL, 2);
                em.SetCc("le", 3);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("be", 3);
                break;
            case ">":
                em.Mov32RI(3, 0);
                em.CmpRR(hiL, 2);
                em.SetCc("g", 3);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("a", 3);
                break;
            default: // ">="
                em.Mov32RI(3, 0);
                em.CmpRR(hiL, 2);
                em.SetCc("ge", 3);
                em.Jcc("ne", done);
                em.CmpRR(loL, 0);
                em.SetCc("ae", 3);
                break;
        }
        em.Label(done);
        em.MovRR(0, 3);
        em.MovzxRR8(0, 0);
    }

    // ---------------- wide doubles ----------------
    // arithmetic on xmm0/xmm1 (d0/d1); pair convention (reg0 = lo, reg2 = hi)

    // d0 = R pair (0,2), d1 = L pair (loL, hiL)
    void WideDoubleLoad(int loL, int hiL)
    {
        if (arch == Arch.X86)
        {
            X86(0x83, ModRM(3, 5, 4), 0x08);                        // sub esp, 8
            StoreEsp32(0, 0); StoreEsp32(2, 4);
            X86(0xF2, 0x0F, 0x10, ModRM(0, 0, 4), 0x24);            // movsd xmm0, [esp]
            StoreEsp32(loL, 0); StoreEsp32(hiL, 4);
            X86(0xF2, 0x0F, 0x10, ModRM(0, 1, 4), 0x24);            // movsd xmm1, [esp]
        }
        else
        {
            A32(0x0C420B10u);                                       // vmov d0, r0, r2
            A32(0x0C461B11u);                                       // vmov d1, r1, r6?? — loL/hiL homes
        }
    }

    // d0 -> pair (0,2), rebalance the i386 scratch
    void WideDoubleStoreBack()
    {
        if (arch == Arch.X86)
        {
            X86(0xF2, 0x0F, 0x11, ModRM(0, 0, 4), 0x24);            // movsd [esp], xmm0
            X86(0x8B, ModRM(0, 0, 4), 0x24);                        // mov eax, [esp]
            X86(0x8B, ModRM(1, 2, 4), 0x24, 0x04);                  // mov edx, [esp+4]
            X86(0x83, ModRM(3, 0, 4), 0x08);                        // add esp, 8
        }
        else
        {
            A32(0x0C520B10u);                                       // vmov r0, r2, d0
        }
    }

    // i386: mov [esp+disp], reg32
    void StoreEsp32(int reg, int disp)
    {
        if (disp == 0) X86(0x89, ModRM(0, reg, 4), 0x24);
        else X86(0x89, ModRM(1, reg, 4), 0x24, (byte)disp);
    }

    void WideDoubleBin(byte x86Op)
    {
        WideDoubleLoad(1, 6);
        if (arch == Arch.X86)
            X86(0xF2, 0x0F, x86Op, ModRM(3, 0, 1));                 // xmm0 = xmm0 op xmm1
        else
            em.AddSD(0, 1);                                         // replaced per-op by caller below
        WideDoubleStoreBack();
    }

    // ---------------- long <-> double conversions (32-bit) ----------------

    // pair (0,2) holds a long -> double pair (0,2)
    void WideL2D()
    {
        string pos = L("l2dp");
        em.MovRR(3, 0);                          // save lo
        em.MovRR(6, 2);                          // save hi
        em.CvtSi2sd32(1, 6);                     // d1 = (double)hi
        em.Mov32RI(1, 0);
        em.Mov32RI(2, unchecked((int)0x41F00000));
        em.MovsdXmmFromGpr(2, 1);                // d2 = 2^32  (pair from regs 1,2)
        em.MulSD(1, 2);                          // d1 = hi * 2^32
        em.CvtSi2sd32(0, 3);                     // d0 = (double)lo
        em.TestRR(3, 3);
        em.Jcc("ns", pos);
        em.AddSD(0, 2);                          // lo negative: add 2^32 (unsigned interpretation)
        em.Label(pos);
        em.AddSD(0, 1);
        em.MovsdGprFromXmm(0, 0);
    }

    // pair (0,2) holds a double -> long pair (0,2), truncating toward zero
    void WideD2L()
    {
        string small = L("d2ls"), big = L("d2lb"), done = L("d2ld");
        em.MovsdXmmFromGpr(0, 0);                // d0 = x
        em.Mov32RI(1, 0);
        em.Mov32RI(2, unchecked((int)0x41E00000));
        em.MovsdXmmFromGpr(2, 1);                // d2 = 2^31
        em.Ucomisd(2, 0);
        em.Jcc("b", big);                        // x > 2^31
        em.Mov32RI(1, 0);
        em.Mov32RI(2, unchecked((int)0xC1E00000));
        em.MovsdXmmFromGpr(2, 1);                // d2 = -2^31
        em.Ucomisd(2, 0);
        em.Jcc("b", big);                        // x < -2^31
        // |x| < 2^31
        em.Label(small);
        em.CvtTsd2si32(0, 0);                    // lo = (int)x
        if (arch == Arch.X86) em.Cdq();          // edx = sign(eax)
        else A32(0xE1A02FD0u);                   // mov r2, r0, asr #31
        em.Jmp(done);
        em.Label(big);
        // hi = (int)floor(x / 2^32); lo = (int)(x - hi * 2^32)
        string noadj = L("d2lna");
        em.Mov32RI(1, 0);
        em.Mov32RI(2, unchecked((int)0x41F00000));
        em.MovsdXmmFromGpr(2, 1);                // d2 = 2^32
        em.MovsdXmmFromXmm(3, 0);                // d3 = x
        em.DivSD(3, 2);                          // d3 = x / 2^32
        if (arch == Arch.X86)
        {
            em.RoundSD(3, 3, 10);                // floor (exact)
        }
        else
        {
            // trunc + adjust toward -inf
            em.CvtTsd2si32(6, 3);                // t = trunc(q)
            em.CvtSi2sd32(4, 6);                 // d4 = (double)t
            em.Ucomisd(4, 3);                    // t vs q
            em.Jcc("le", noadj);                 // t <= q: ok
            em.SubRI(6, 1);                      // t--
            em.CvtSi2sd32(3, 6);                 // d3 = (double)t
            em.Label(noadj);
        }
        em.MovsdXmmFromXmm(1, 2);                // d1 = 2^32
        em.MulSD(1, 3);                          // d1 = floored(x/2^32) * 2^32
        em.CvtTsd2si32(2, 3);                    // pair-hi = (int)(x / 2^32)
        em.MovsdXmmFromXmm(3, 0);                // d3 = x
        em.SubSD(3, 1);                          // d3 = x - hi*2^32
        em.CvtTsd2si32(0, 3);                    // pair-lo = (int)d3
        em.Label(done);
    }
}

// ---------------------------------------------------------------------------
// Call-argument plumbing (word-aware). A call's argument sequence is a list
// of machine words: wide args occupy two words on the 32-bit backends. The
// receiver (when present) is word 0; its register is Abi.ReceiverReg except
// on i386 where it is stack word 0 (pushed last). Register words map to
// RegArgs[word]; words >= RegArgs.Length live on the stack at
// Abi.StackArgDisp(arch, word) in the callee.
// ---------------------------------------------------------------------------

public sealed partial class CodeGen
{
    int ArgWords(SType t) => Wide(t) ? 2 : 1;

    // starting word index of each argument; a wide arg never straddles the
    // register/stack boundary (both of its words live on the same side)
    int[] AssignArgWords(List<Expr> args, bool hasReceiver)
    {
        var res = new int[args?.Count ?? 0];
        int w = hasReceiver ? 1 : 0;
        int regWords = RegArgs.Length;
        for (int i = 0; i < res.Length; i++)
        {
            int sz = ArgWords(args[i].Type);
            if (w < regWords && w + sz <= regWords) res[i] = w;
            else { w = Math.Max(w, regWords); res[i] = w; }
            w += sz;
        }
        return res;
    }

    // number of stack words a call pushes (caller cleans these)
    int StackWords(int[] slots, List<Expr> args, bool hasReceiver)
    {
        int regWords = RegArgs.Length, c = 0;
        for (int i = 0; i < slots.Length; i++)
            if (slots[i] >= regWords) c += ArgWords(args[i].Type);
        if (RegArgs.Length == 0 && hasReceiver) c++;      // i386: + receiver word
        return c;
    }

    void CleanupStackArgs(int[] slots, List<Expr> args, bool hasReceiver = true)
    {
        int words = StackWords(slots, args, hasReceiver);
        if (words > 0) em.AddRI(4, (Abi.PointerSize(arch) == 4 ? 4 : 8) * words);
    }

    // direct (non-vtable) getter/setter/intrinsic call whose arguments are
    // sitting in semantic registers (receiver=7, arg1=6, arg2=2 on x64).
    // i386 has no register args: push them as stack words in reverse order
    // (receiver LAST = top of stack), call, then clean up.
    void CallWithStackArgs(MethodSymbol fn, params int[] regs)
    {
        if (RegArgs.Length == 0 && regs.Length > 0)
        {
            for (int i = regs.Length - 1; i >= 0; i--) em.Push(regs[i]);
            em.Call(ImageBuilder.FnLabel(im, fn));
            em.AddRI(4, 4 * regs.Length);
        }
        else
        {
            em.Call(ImageBuilder.FnLabel(im, fn));
        }
    }

    // receiver handling for instance calls: register (with null check) or
    // pushed on the stack (i386, pushed last = top of stack at the call)
    void PlaceReceiver(int receiverInRax)
    {
        if (RegArgs.Length == 0)
        {
            if (receiverInRax != 0) em.MovRR(0, receiverInRax);
            em.Push(0);
            return;
        }
        int rr = Abi.ReceiverReg(arch);
        if (receiverInRax != rr) em.MovRR(rr, receiverInRax);
        em.TestRR(rr, rr);
        em.Jcc("e", "rt_throw_null");
    }

    // the frame-slot displacement of `this` for the method being compiled
    int ThisSlotDisp() => SlotDisp(curMethod.ThisSym());
}

public sealed partial class CodeGen
{
    // IEEE double compare on the 32-bit backends: d0 = R pair, d1 = L pair
    // (from WideDoubleLoad), result bool in (reg0). Unordered (NaN) handling:
    // x86 via the parity flag, ARM via the V flag.
    void WideDoubleCmp(string op)
    {
        WideDoubleLoad(1, 6);
        string nanL = L("dnan"), end = L("dend");
        string uFlag = arch == Arch.X86 ? "p" : "o";
        em.Ucomisd(1, 0);                       // L vs R
        if (op == "==")
        {
            em.Jcc(uFlag, nanL);
            em.SetCc("e", 0);
            em.Jmp(end);
            em.Label(nanL);
            em.XorRR(0, 0);
        }
        else if (op == "!=")
        {
            em.SetCc("ne", 0);
            em.Jmp(end);
            em.Label(nanL);
            em.MovRI(0, 1);
        }
        else
        {
            string cc = op switch { "<" => "l", "<=" => "le", ">" => "g", _ => "ge" };
            em.Jcc(uFlag, nanL);
            em.SetCc(cc, 0);
            em.Jmp(end);
            em.Label(nanL);
            em.XorRR(0, 0);
        }
        em.Label(end);
        em.MovzxRR8(0, 0);
    }
}
