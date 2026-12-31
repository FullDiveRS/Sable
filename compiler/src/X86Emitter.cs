namespace Sablec;

// ---------------------------------------------------------------------------
// i386 (32-bit x86) byte-level instruction emitter.
//
// Same semantic register numbers as the x64 emitter:
//   0=eax 1=ecx 2=edx 3=ebx 4=esp 5=ebp 6=esi 7=edi — registers 8..15 do NOT
//   exist and throw. No REX prefixes and no RIP-relative addressing: symbol
//   references use absolute 32-bit displacements recorded as PatchKind.Abs32
//   (the writers resolve them once the load address is known).
//
// Code model mirrors the x64 backend: EBP frames, callee-preserved EBX for
// the exception holder. Frame slots keep the x64 8-byte stride (pointers live
// in the low half) so slot arithmetic is identical across backends.
// NOTE: 64-bit values (long/double) in GP registers cannot exist at 32 bits —
// the codegen's long/double expression paths use their arch branches.
// ---------------------------------------------------------------------------

public sealed class X86Emitter : IEmitter
{
    public List<byte> B { get; } = new();
    public List<Patch> Patches { get; } = new();
    public Dictionary<string, long> LabelPos { get; } = new();
    public long Here => B.Count;

    static void CheckReg(int r) { if (r < 0 || r > 7) throw new Exception($"X86Emitter: register {r} does not exist on i386"); }

    public void Label(string name) => LabelPos[name] = B.Count;
    void PatchTo(int kind, long at, string target, int addend = 0) => Patches.Add(new Patch(kind, at, target, addend));

    void EmitRel32(string target)
    {
        long at = B.Count;
        B.AddRange(new byte[4]);
        PatchTo(PatchKind.Rel32, at, target);
    }

    public void EmitI32(int v) { B.Add((byte)v); B.Add((byte)(v >> 8)); B.Add((byte)(v >> 16)); B.Add((byte)(v >> 24)); }
    public void EmitI64(long v) { EmitI32((int)v); EmitI32((int)(v >> 32)); }

    public void Jmp(string target) { B.Add(0xE9); EmitRel32(target); }
    public void JmpShort(string target) { B.Add(0xEB); B.Add(0); PatchTo(PatchKind.Rel32, B.Count - 1, target); }
    public void Jcc(string cc, string target) { B.Add(0x0F); B.Add((byte)(0x80 + CcNum(cc))); EmitRel32(target); }

    static int CcNum(string cc) => cc switch
    {
        "o" => 0, "no" => 1, "b" => 2, "ae" => 3, "e" => 4, "ne" => 5, "be" => 6, "a" => 7,
        "s" => 8, "ns" => 9, "p" => 10, "np" => 11, "l" => 12, "ge" => 13, "le" => 14, "g" => 15,
        _ => throw new Exception("bad cc"),
    };

    static byte ModRM(byte mod, byte reg, byte rm) => (byte)((mod << 6) | ((reg & 7) << 3) | (rm & 7));
    static int ScaleBits(int s) => s switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new Exception("bad scale") };

    // identical shape to the x64 EmitMemOp minus the REX prefixes
    void EmitMemOp(byte opcode, int reg, int baseR, int disp, int indexR = -1, int scale = 1, bool byteOp = false)
    {
        CheckReg(reg); if (baseR >= 0) CheckReg(baseR); if (indexR >= 0) CheckReg(indexR);
        bool hasIndex = indexR >= 0;
        B.Add(opcode);                      // opcode always precedes modrm/sib/disp
        if (baseR == -1 && !hasIndex)
        {
            B.Add(ModRM(0, (byte)reg, 5)); EmitI32(disp); return;
        }
        if (hasIndex || baseR == 4)
        {
            byte sib = (byte)((ScaleBits(scale) << 6) | ((indexR < 0 ? 4 : indexR & 7) << 3) | (baseR & 7));
            if (disp == 0 && baseR != 5)
            {
                B.Add(ModRM(0, (byte)reg, 4)); B.Add(sib);
            }
            else if (disp >= -128 && disp <= 127)
            {
                B.Add(ModRM(1, (byte)reg, 4)); B.Add(sib); B.Add((byte)disp);
            }
            else { B.Add(ModRM(2, (byte)reg, 4)); B.Add(sib); EmitI32(disp); }
            return;
        }
        if (disp == 0 && (baseR & 7) != 5)
        {
            B.Add(ModRM(0, (byte)reg, (byte)baseR));
            return;
        }
        if (disp >= -128 && disp <= 127)
        {
            B.Add(ModRM(1, (byte)reg, (byte)baseR));
            B.Add((byte)disp);
            return;
        }
        B.Add(ModRM(2, (byte)reg, (byte)baseR));
        EmitI32(disp);
    }

    // opcode already emitted; just modrm/sib/disp (used by the 0F-prefixed ops).
    // indexR >= 0 selects SIB addressing: [base + index*scale + disp]
    void EncodeMem(int reg, int baseR, int disp, int indexR = -1, int scale = 1)
    {
        CheckReg(reg); if (baseR >= 0) CheckReg(baseR); if (indexR >= 0) CheckReg(indexR);
        bool hasIndex = indexR >= 0;
        if (baseR == 4 || (hasIndex && baseR < 0))
        {
            // [esp] needs SIB too; pure-index form uses esp=0 base inside SIB
            int idx = hasIndex ? indexR & 7 : 4;
            byte sib = (byte)((ScaleBits(scale) << 6) | (idx << 3) | (baseR & 7));
            if (disp == 0 && baseR != 5) { B.Add(ModRM(0, (byte)(reg & 7), 4)); B.Add(sib); }
            else if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), 4)); B.Add(sib); B.Add((byte)disp); }
            else { B.Add(ModRM(2, (byte)(reg & 7), 4)); B.Add(sib); EmitI32(disp); }
            return;
        }
        if (hasIndex)
        {
            byte sib = (byte)((ScaleBits(scale) << 6) | ((indexR & 7) << 3) | (baseR & 7));
            if (disp == 0 && (baseR & 7) != 5) { B.Add(ModRM(0, (byte)(reg & 7), 4)); B.Add(sib); }
            else if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), 4)); B.Add(sib); B.Add((byte)disp); }
            else { B.Add(ModRM(2, (byte)(reg & 7), 4)); B.Add(sib); EmitI32(disp); }
            return;
        }
        if (disp == 0 && (baseR & 7) != 5) { B.Add(ModRM(0, (byte)(reg & 7), (byte)(baseR & 7))); return; }
        if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), (byte)(baseR & 7))); B.Add((byte)disp); return; }
        B.Add(ModRM(2, (byte)(reg & 7), (byte)(baseR & 7)));
        EmitI32(disp);
    }

    public void MovRR(int dst, int src) { CheckReg(dst); CheckReg(src); if (dst == src) return; B.Add(0x89); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Mov32RR(int dst, int src) => MovRR(dst, src);
    public void MovRI(int dst, long imm)
    {
        CheckReg(dst);
        int v = unchecked((int)imm);
        if (v == 0) { XorRR(dst, dst); return; }
        B.Add((byte)(0xB8 + (dst & 7))); EmitI32(v);
    }
    public void Mov32RI(int dst, int imm) => MovRI(dst, imm);
    public void Mov64RI(int dst, long imm) => MovRI(dst, imm);
    public void Load64(int dst, int baseR, int disp) => EmitMemOp(0x8B, dst, baseR, disp);
    public void Store64(int baseR, int disp, int src) => EmitMemOp(0x89, src, baseR, disp);
    public void Load64Rip(int dst, string sym, int addend = 0) { CheckReg(dst); B.Add(0x8B); B.Add(ModRM(0, (byte)(dst & 7), 5)); long at = B.Count; EmitI32(addend); PatchTo(PatchKind.Abs32, at, sym); }
    public void Store64Rip(string sym, int src, int addend = 0) { CheckReg(src); B.Add(0x89); B.Add(ModRM(0, (byte)(src & 7), 5)); long at = B.Count; EmitI32(addend); PatchTo(PatchKind.Abs32, at, sym); }
    public void LeaRip(int dst, string sym, int addend = 0) { CheckReg(dst); B.Add((byte)(0xB8 + (dst & 7))); long at = B.Count; EmitI32(addend); PatchTo(PatchKind.Abs32, at, sym); }  // mov dst, imm32 = address
    public void Load32(int dst, int baseR, int disp) => EmitMemOp(0x8B, dst, baseR, disp);
    public void Store32(int baseR, int disp, int src) => EmitMemOp(0x89, src, baseR, disp);
    public void Load32Rip(int dst, string sym, int addend = 0) => Load64Rip(dst, sym, addend);
    public void Store8(int baseR, int disp, int src) => EmitMemOp(0x88, src, baseR, disp);
    public void Store16(int baseR, int disp, int src) { B.Add(0x66); EmitMemOp(0x89, src, baseR, disp); }

    public void AddRR(int dst, int src) { B.Add(0x01); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void SubRR(int dst, int src) { B.Add(0x29); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void AndRR(int dst, int src) { B.Add(0x21); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void OrRR(int dst, int src) { B.Add(0x09); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void XorRR(int dst, int src) { B.Add(0x31); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void CmpRR(int a, int b) { B.Add(0x39); B.Add(ModRM(3, (byte)(b & 7), (byte)(a & 7))); }
    public void TestRR(int a, int b) { B.Add(0x85); B.Add(ModRM(3, (byte)(b & 7), (byte)(a & 7))); }
    public void AddRI(int dst, int imm) { if (imm == 0) return; if (imm >= -128 && imm <= 127) { B.Add(0x83); B.Add(ModRM(3, 0, (byte)(dst & 7))); B.Add((byte)imm); } else { B.Add(0x81); B.Add(ModRM(3, 0, (byte)(dst & 7))); EmitI32(imm); } }
    public void SubRI(int dst, int imm) => AddRI(dst, -imm);
    public void CmpRI(int reg, int imm) { if (imm >= -128 && imm <= 127) { B.Add(0x83); B.Add(ModRM(3, 7, (byte)(reg & 7))); B.Add((byte)imm); } else { B.Add(0x81); B.Add(ModRM(3, 7, (byte)(reg & 7))); EmitI32(imm); } }
    public void CmpRI64(int reg, long imm) => CmpRI(reg, unchecked((int)imm));
    public void AndRI32(int reg, int imm) { B.Add(0x81); B.Add(ModRM(3, 4, (byte)(reg & 7))); EmitI32(imm); }
    public void TestRI(int reg, int imm) { B.Add(0xF7); B.Add(ModRM(3, 0, (byte)(reg & 7))); EmitI32(imm); }
    public void DivRR(int dst, int src) { }   // unused on i386: DivMod paths keep cdq/idiv
    public void ModRR(int dst, int src, int saved) { }
    public void ImulRR(int dst, int src) { B.Add(0x0F); B.Add(0xAF); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); }
    public void ImulRRI(int dst, int src, int imm) { B.Add(0x6B); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); B.Add((byte)imm); }

    public void ShlRC(int dst) { B.Add(0xD3); B.Add(ModRM(3, 4, (byte)(dst & 7))); }
    public void ShrRC(int dst) { B.Add(0xD3); B.Add(ModRM(3, 5, (byte)(dst & 7))); }
    public void SarRC(int dst) { B.Add(0xD3); B.Add(ModRM(3, 7, (byte)(dst & 7))); }
    public void ShlRI(int dst, int n) { if (n == 0) return; B.Add(0xC1); B.Add(ModRM(3, 4, (byte)(dst & 7))); B.Add((byte)n); }
    public void ShrRI(int dst, int n) { if (n == 0) return; B.Add(0xC1); B.Add(ModRM(3, 5, (byte)(dst & 7))); B.Add((byte)n); }
    public void SarRI(int dst, int n) { if (n == 0) return; B.Add(0xC1); B.Add(ModRM(3, 7, (byte)(dst & 7))); B.Add((byte)n); }

    public void Neg(int r) { B.Add(0xF7); B.Add(ModRM(3, 3, (byte)(r & 7))); }
    public void Not(int r) { B.Add(0xF7); B.Add(ModRM(3, 2, (byte)(r & 7))); }
    public void Cqo() { B.Add(0x99); }     // cdq: sign-extend eax into edx
    public void Cdq() { B.Add(0x99); }
    public void Idiv(int r) { B.Add(0xF7); B.Add(ModRM(3, 7, (byte)(r & 7))); }
    public void Idiv32(int r) => Idiv(r);
    public void Cdq32() { B.Add(0x99); }
    public void MovsxdEax(int dst) => MovRR(dst, 0);   // eax already sign-extends into the 32-bit reg
    public void Cdqe() { }

    public void Push(int r) { CheckReg(r); B.Add((byte)(0x50 + (r & 7))); }
    public void Pop(int r) { CheckReg(r); B.Add((byte)(0x58 + (r & 7))); }
    public void PushImm(long imm)
    {
        if (imm >= -128 && imm <= 127) { B.Add(0x6A); B.Add((byte)imm); }
        else { B.Add(0x68); EmitI32((int)imm); }
    }
    public void PushRipSym(string sym) { LeaRip(0, sym); Push(0); }   // eax scratch

    public void Call(string target) { B.Add(0xE8); EmitRel32(target); }
    public void CallReg(int r) { B.Add(0xFF); B.Add(ModRM(3, 2, (byte)(r & 7))); }
    public void CallMem(int baseR, int disp) => EmitMemOp(0xFF, 2, baseR, disp);
    public void CallRipMem(string sym) { B.Add(0xFF); B.Add(ModRM(0, 2, 5)); long at = B.Count; EmitI32(0); PatchTo(PatchKind.Abs32, at, sym); }

    public void Ret() { B.Add(0xC3); }
    public void JmpReg(int r) { B.Add(0xFF); B.Add(ModRM(3, 4, (byte)(r & 7))); }
    public void MovzxRR8(int dst, int src) { B.Add(0x0F); B.Add(0xB6); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); }
    public void Load64Idx(int dst, int baseR, int indexR, int scale, int disp) => EmitMemOp(0x8B, dst, baseR, disp, indexR, scale);
    public void Store64Idx(int baseR, int disp, int src, int indexR, int scale) => EmitMemOp(0x89, src, baseR, disp, indexR, scale);
    public void Store32Idx(int baseR, int disp, int src, int indexR, int scale) => EmitMemOp(0x89, src, baseR, disp, indexR, scale);
    public void Store8Idx(int baseR, int disp, int src, int indexR, int scale) => EmitMemOp(0x88, src, baseR, disp, indexR, scale);
    public void Store16Idx(int baseR, int disp, int src, int indexR, int scale) { B.Add(0x66); EmitMemOp(0x89, src, baseR, disp, indexR, scale); }
    public void Movzx16Idx(int dst, int baseR, int indexR, int scale, int disp) { B.Add(0x0F); B.Add(0xB7); EncodeMem(dst, baseR, disp, indexR, scale); }
    public void Movzx8Idx(int dst, int baseR, int indexR, int scale, int disp) { B.Add(0x0F); B.Add(0xB6); EncodeMem(dst, baseR, disp, indexR, scale); }
    public void Syscall() { B.Add(0xCD); B.Add(0x80); }   // int 0x80 — 32-bit syscall numbers

    public void SetCc(string cc, int reg8)
    {
        // setcc r/m8; on i386 regs 4..7 in byte form are AH/CH/DH/BH — setcc
        // needs the full byte register, so route 4..7 through the high-byte form
        int r = reg8 & 7;
        B.Add(0x0F); B.Add((byte)(0x90 + CcNum(cc)));
        B.Add(ModRM(3, 0, (byte)r));
    }
    public void Movzx8(int dst, int baseR, int disp) { B.Add(0x0F); B.Add(0xB6); EncodeMem(dst, baseR, disp); }
    public void Movzx16(int dst, int baseR, int disp) { B.Add(0x0F); B.Add(0xB7); EncodeMem(dst, baseR, disp); }
    public void MovsxdMem(int dst, int baseR, int disp) => Load64(dst, baseR, disp);  // 32-bit loads are already signed

    // SSE2 (baseline on every i386 target since 2004). Doubles use the wide
    // pair convention: the "64-bit GP value" is the (lo=src64, hi=reg2) pair;
    // the bits round-trip through [esp-8].
    public void MovsdXmmFromXmm(int dstX, int srcX) { B.Add(0xF2); B.Add(0x0F); B.Add(0x10); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(srcX & 7))); }
    public void MovsdXmmFromGpr(int dstX, int src64)
    {
        // push hi then lo so [esp] = lo, [esp+4] = hi (little-endian pair)
        Push(2);
        Push(src64);
        B.Add(0xF2); B.Add(0x0F); B.Add(0x10); B.Add(ModRM(0, (byte)(dstX & 7), 4)); B.Add(0x24);   // movsd xmm, [esp]
        AddRI(4, 8);
    }
    public void MovsdGprFromXmm(int dst64, int srcX)
    {
        SubRI(4, 8);
        B.Add(0xF2); B.Add(0x0F); B.Add(0x11); B.Add(ModRM(0, (byte)(srcX & 7), 4)); B.Add(0x24);   // movsd [esp], xmm
        B.Add(0x8B); B.Add(ModRM(1, (byte)(dst64 & 7), 4)); B.Add(0x24);                            // mov dst64, [esp]
        B.Add(0x8B); B.Add(ModRM(1, 2, 4)); B.Add(0x24); B.Add(0x04);                                      // mov edx, [esp+4]
    }

    public void AddSD(int d, int s) { B.Add(0xF2); B.Add(0x0F); B.Add(0x58); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }
    public void SubSD(int d, int s) { B.Add(0xF2); B.Add(0x0F); B.Add(0x5C); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }
    public void MulSD(int d, int s) { B.Add(0xF2); B.Add(0x0F); B.Add(0x59); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }
    public void DivSD(int d, int s) { B.Add(0xF2); B.Add(0x0F); B.Add(0x5E); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }
    public void Ucomisd(int a, int b) { B.Add(0x66); B.Add(0x0F); B.Add(0x2E); B.Add(ModRM(3, (byte)(a & 7), (byte)(b & 7))); }
    public void CvtSi2sd(int dstX, int src64) { B.Add(0xF2); B.Add(0x0F); B.Add(0x2A); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(src64 & 7))); }        // cvtsi2sd xmm, r32
    public void CvtTsd2si(int dst64, int srcX) { B.Add(0xF2); B.Add(0x0F); B.Add(0x2C); B.Add(ModRM(3, (byte)(dst64 & 7), (byte)(srcX & 7))); }        // cvttsd2si r32, xmm
    public void CvtTsd2si32(int dst32, int srcX) => CvtTsd2si(dst32, srcX);
    public void CvtSi2sd32(int dstX, int src32) { B.Add(0xF2); B.Add(0x0F); B.Add(0x2A); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(src32 & 7))); }   // cvtsi2sd xmm, r32
    public void Add32RR(int dst, int src) => AddRR(dst, src);
    public void Sub32RR(int dst, int src) => SubRR(dst, src);
    public void Imul32RR(int dst, int src) => ImulRR(dst, src);
    public void And32RR(int dst, int src) => AndRR(dst, src);
    public void Or32RR(int dst, int src) => OrRR(dst, src);
    public void Xor32RR(int dst, int src) => XorRR(dst, src);
    public void Cmp32RR(int a, int b) => CmpRR(a, b);
    public void MovsxdIdx(int dst, int baseR, int indexR, int scale, int disp) => Load64Idx(dst, baseR, indexR, scale, disp);
    public void Cld() { B.Add(0xFC); }
    public void RepStosb() { B.AddRange(new byte[] { 0xF3, 0xAA }); }
    public void RepMovsb() { B.AddRange(new byte[] { 0xF3, 0xA4 }); }
    public void SqrtSD(int d, int s) { B.Add(0xF2); B.Add(0x0F); B.Add(0x51); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }
    public void RoundSD(int dst, int src, int mode) { B.Add(0x66); B.Add(0x0F); B.Add(0x3A); B.Add(0x0B); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); B.Add((byte)mode); }
    public byte[] ToBytes() => B.ToArray();
}