namespace Sablec;

// ---------------------------------------------------------------------------
// A64 (AArch64) byte-level instruction emitter.
//
// Every instruction is a fixed 32-bit word. Branch/call patches are relative
// WORD offsets (rel28/rel19); absolute symbol references are built with a
// movz/movk chain (4 words) recorded as PatchKind.AbsMovz — the writer splits
// the resolved address into four 16-bit fields.
//
// Semantic register mapping (see Arch.cs):
//   0=x0(ret) 1=x1 2=x2 3=x19(callee-saved: exception holder) 4=SP 5=x29(FP)
//   6=x6 7=x7 8=x8 9=x9 10=x10 11=x11; internal scratch = x16/x17 (IP0/IP1).
// Doubles live in GP registers as bit patterns and move to/from the FP unit
// with fmov — the x64 movq pattern maps 1:1.
// ---------------------------------------------------------------------------

public sealed class A64Emitter : IEmitter
{
    public List<byte> B { get; } = new();
    public List<Patch> Patches { get; } = new();
    public Dictionary<string, long> LabelPos { get; } = new();
    public long Here => B.Count;

    const int SP = 31, ZR = 31;
    const int IP0 = 16, IP1 = 17;

    public void Label(string name) => LabelPos[name] = B.Count;
    void PatchTo(int kind, long at, string target, int addend = 0) => Patches.Add(new Patch(kind, at, target, addend));
    public void EmitI32(int v) { B.Add((byte)v); B.Add((byte)(v >> 8)); B.Add((byte)(v >> 16)); B.Add((byte)(v >> 24)); }
    public void EmitI64(long v) { EmitI32((int)v); EmitI32((int)(v >> 32)); }

    void Word(uint w)
    {
        if (B.Count % 4 != 0) throw new Exception($"A64 stream misaligned before word at {B.Count:X} — an emitter path emitted a non-word-multiple byte count");
        EmitI32(unchecked((int)w));
    }

    static int Cond(string cc) => cc switch
    {
        "e" => 0, "ne" => 1,
        "b" or "lt" or "l" => 11,      // LT
        "ae" or "ge" => 10,            // GE
        "be" or "le" => 13,            // LE
        "a" or "gt" or "g" => 12,      // GT
        "s" => 4, "ns" => 5, "o" => 6, "no" => 7,
        _ => throw new Exception("bad cc " + cc),
    };

    // ---------------- absolute address construction (movz/movk x4) ----------------
    void BuildAddr(int reg, string sym, int addend)
    {
        long at = B.Count;
        Word(0); Word(0); Word(0); Word(0);
        PatchTo(PatchKind.AbsMovz, at, sym, addend);
        // register field is known statically — patch only the immediates
        Patches[^1].Addend = reg;                       // carry the reg in Addend
        Patches[^1].Kind = PatchKind.AbsMovz;
    }

    static uint Movz(int reg, int shift, int imm16) => unchecked((uint)(0xD2800000 | (shift << 21) | ((imm16 & 0xFFFF) << 5) | (reg & 31)));
    static uint Movk(int reg, int shift, int imm16) => unchecked((uint)(0xF2800000 | (shift << 21) | ((imm16 & 0xFFFF) << 5) | (reg & 31)));

    // ---------------- branches ----------------
    public void Jmp(string target) { long at = B.Count; Word(0x14000000); PatchTo(PatchKind.Rel28, at, target); }
    public void JmpShort(string target) => Jmp(target);
    public void Jcc(string cc, string target) { long at = B.Count; Word(0x54000000u | (uint)Cond(cc)); PatchTo(PatchKind.Rel19, at, target); }

    // ---------------- moves ----------------
    public void MovRR(int dst, int src) { if (dst == src) return; Word(unchecked((uint)(0xAA000000 | ((src & 31) << 16) | ZR << 5 | (dst & 31)))); }   // orr dst, xzr, src
    public void Mov32RR(int dst, int src) { if (dst == src) return; Word(unchecked((uint)(0x2A000000 | ((src & 31) << 16) | ZR << 5 | (dst & 31)))); }
    public void MovRI(int dst, long imm)
    {
        int v = unchecked((int)imm);
        if (v == 0) { Word(unchecked((uint)(0xAA000000 | (ZR << 16) | (ZR << 5) | (dst & 31)))); return; }   // mov dst, xzr
        if (v >= 0 && v <= 0xFFFF) { Word(Movz(dst, 0, v)); return; }
        if (v >= 0 && v <= 0xFFFFFFFF)
        {
            Word(Movz(dst, 0, v & 0xFFFF));
            if ((v >> 16) != 0) Word(Movk(dst, 1, (v >> 16) & 0xFFFF));
            return;
        }
        // 64-bit pattern (two's complement)
        ulong u = unchecked((ulong)imm);
        Word(Movz(dst, 0, (int)(u & 0xFFFF)));
        for (int sh = 1; sh < 4; sh++)
        {
            int part = (int)((u >> (16 * sh)) & 0xFFFF);
            if (part != 0) Word(Movk(dst, sh, part));
        }
    }
    public void Mov32RI(int dst, int imm) => MovRI(dst, imm);
    public void Mov64RI(int dst, long imm) => MovRI(dst, imm);

    // ---------------- loads/stores ----------------
    // opScaled: ldr/str with imm12 scaled by `scale`; opUnscaled: ldur/stur
    // with signed imm9. Large offsets go through IP1 = base + disp chunks.
    void LdStr(uint opScaled, uint opUnscaled, int scale, int reg, int baseR, int disp)
    {
        if (disp >= 0 && disp / scale <= 4095 && (disp % scale) == 0)
            Word(unchecked((uint)(opScaled | (((uint)disp / (uint)scale) << 10) | (((uint)baseR & 31) << 5) | ((uint)reg & 31))));
        else if (disp >= -256 && disp <= 255)
            Word(unchecked((uint)(opUnscaled | (((uint)disp & 0x1FF) << 12) | (((uint)baseR & 31) << 5) | ((uint)reg & 31))));
        else
        {
            // IP1 = base + disp, then load/store [IP1] (zero index)
            int d = disp;
            while (d != 0)
            {
                int step = d > 0 ? (d > 4095 ? 4095 : d) : (-d > 4095 ? -4095 : -d);
                if (d > 0) Word(unchecked((uint)(0x91000000 | ((uint)step << 10) | ((baseR & 31) << 5) | IP1)));
                else Word(unchecked((uint)(0xD1000000 | ((uint)step << 10) | ((baseR & 31) << 5) | IP1)));
                baseR = IP1;
                d -= step;
            }
            Word(unchecked((uint)(opScaled | (((uint)baseR & 31) << 5) | ((uint)reg & 31))));
        }
    }

    public void Load64(int dst, int baseR, int disp) => LdStr(0xF9400000u, 0xF8400000u, 8, dst, baseR, disp);
    public void Store64(int baseR, int disp, int src) => LdStr(0xF9000000u, 0xF8000000u, 8, src, baseR, disp);
    public void Load32(int dst, int baseR, int disp) => LdStr(0xB9400000u, 0xB8400000u, 4, dst, baseR, disp);
    public void Store32(int baseR, int disp, int src) => LdStr(0xB9000000u, 0xB8000000u, 4, src, baseR, disp);

    public void Load64Rip(int dst, string sym, int addend = 0)
    {
        int tmp = dst == IP0 ? IP1 : IP0;
        BuildAddr(tmp, sym, addend);
        Word(unchecked((uint)(0xF9400000 | (tmp << 5) | (dst & 31))));    // ldr dst, [tmp]
    }
    public void Store64Rip(string sym, int src, int addend = 0)
    {
        int tmp = src == IP0 ? IP1 : IP0;
        BuildAddr(tmp, sym, addend);
        Word(unchecked((uint)(0xF9000000 | (tmp << 5) | (src & 31))));    // str src, [tmp]
    }
    public void LeaRip(int dst, string sym, int addend = 0) => BuildAddr(dst, sym, addend);
    public void Load32Rip(int dst, string sym, int addend = 0)
    {
        int tmp = dst == IP0 ? IP1 : IP0;
        BuildAddr(tmp, sym, addend);
        Word(unchecked((uint)(0xB9400000 | (tmp << 5) | (dst & 31))));    // ldr wdst, [tmp]
    }

    public void Store8(int baseR, int disp, int src) => LdStr(0x39000000u, 0x38000000u, 1, src, baseR, disp);   // strb
    public void Store16(int baseR, int disp, int src) => LdStr(0x79000000u, 0x78000000u, 2, src, baseR, disp);  // strh

    // ---------------- arithmetic ----------------
    public void AddRR(int dst, int src) => Word(unchecked((uint)(0x8B000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void SubRR(int dst, int src) => Word(unchecked((uint)(0xCB000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void AndRR(int dst, int src) => Word(unchecked((uint)(0x8A000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void OrRR(int dst, int src) => Word(unchecked((uint)(0xAA000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void XorRR(int dst, int src) => Word(unchecked((uint)(0xCA000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void CmpRR(int a, int b) => Word(unchecked((uint)(0xEB000000 | ((b & 31) << 16) | ((a & 31) << 5) | ZR)));
    public void TestRR(int a, int b) => Word(unchecked((uint)(0xEA000000 | ((b & 31) << 16) | ((a & 31) << 5) | ZR)));

    public void AddRI(int dst, int imm)
    {
        if (imm == 0) return;
        if (imm > 0 && imm <= 4095) { Word(unchecked((uint)(0x91000000 | ((uint)imm << 10) | ((dst & 31) << 5) | (dst & 31)))); return; }
        if (imm < 0 && -imm <= 4095) { Word(unchecked((uint)(0xD1000000 | ((uint)(-imm) << 10) | ((dst & 31) << 5) | (dst & 31)))); return; }
        MovRI(IP1, imm);
        Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((dst & 31) << 5) | (dst & 31))));
    }
    public void SubRI(int dst, int imm) => AddRI(dst, -imm);
    public void CmpRI(int reg, int imm)
    {
        if (imm >= 0 && imm <= 4095) { Word(unchecked((uint)(0xF1000000 | ((uint)imm << 10) | ((reg & 31) << 5) | ZR))); return; }
        if (imm < 0 && -imm <= 4095) { Word(unchecked((uint)(0xF1000000 | ((uint)(-imm) << 10) | ((reg & 31) << 5) | ZR)) | 0x20000000u); return; } // cmn
        MovRI(IP1, imm);
        CmpRR(reg, IP1);
    }
    public void CmpRI64(int reg, long imm) => CmpRI(reg, unchecked((int)imm));
    public void AndRI32(int reg, int imm)
    {
        int enc = LogicalImm(imm);
        if (enc >= 0) { Word(unchecked((uint)(0x92000000 | (unchecked((uint)enc) << 10) | ((reg & 31) << 5) | (reg & 31)))); return; }
        MovRI(IP1, imm);
        Word(unchecked((uint)(0x8A000000 | (IP1 << 16) | ((reg & 31) << 5) | (reg & 31))));
    }
    public void TestRI(int reg, int imm)
    {
        MovRI(IP1, imm);
        TestRR(reg, IP1);
    }
    public void DivRR(int dst, int src) => Word(unchecked((uint)(0x9AC00C00 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));   // sdiv dst, dst, src
    public void ModRR(int dst, int src, int saved) => Word(unchecked((uint)(0x9B000000 | ((src & 31) << 16) | ((saved & 31) << 10) | ((dst & 31) << 5) | (dst & 31))));   // msub dst, dst, src, saved
    public void ImulRR(int dst, int src) => Word(unchecked((uint)(0x9B000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));   // mul dst, dst, src
    public void ImulRRI(int dst, int src, int imm) { MovRI(IP1, imm); Word(unchecked((uint)(0x9B000000 | (IP1 << 16) | ((src & 31) << 5) | (dst & 31)))); }

    // ARM logical immediate: N,immr,imms from a run of ones (simplified for the
    // masks the compiler actually emits: powers of two minus one, and single bits)
    static int LogicalImm(int v)
    {
        ulong u = unchecked((ulong)(long)v);
        if (u == 0 || u == ulong.MaxValue) return -1;
        // find the leading-ones run pattern r = highest set bit index+1
        int hb = 63;
        while (((u >> hb) & 1) == 0) hb--;
        int lb = 0;
        while (((u >> lb) & 1) == 1) lb++;
        // must be a single contiguous run of ones (cyclically)
        int len = hb - lb + 1;
        ulong mask = len == 64 ? ulong.MaxValue : ((1UL << len) - 1UL);
        if (u != (mask << lb)) return -1;
        // A64: immr = -lb mod size, imms = (N:size-1... ) — encode for 64-bit (N=1, size=64)
        int immr = (64 - lb) & 63;
        int imms = 63 - len;                       // N=1 → imms = 0b0111111 - len... imms field = ~(len) for 64-bit
        return (1 << 12) | (immr << 8) | (imms << 0) & 0x1FFF;   // bit12 = N for 64-bit move; immr:imms packed by caller
    }

    public void ShlRC(int dst) => Word(unchecked((uint)(0x9AC22000 | (1 << 16) | ((dst & 31) << 5) | (dst & 31))));       // lsl dst, dst, x1
    public void ShrRC(int dst) => Word(unchecked((uint)(0x9AC22400 | (1 << 16) | ((dst & 31) << 5) | (dst & 31))));       // lsr dst, dst, x1
    public void SarRC(int dst) => Word(unchecked((uint)(0x9AC22800 | (1 << 16) | ((dst & 31) << 5) | (dst & 31))));       // asr dst, dst, x1
    public void ShlRI(int dst, int n) { if (n == 0) return; Word(unchecked((uint)(0xD3400000 | (((64 - n) & 63) << 16) | (63 << 10) | ((dst & 31) << 5) | (dst & 31)))); }
    public void ShrRI(int dst, int n) { if (n == 0) return; Word(unchecked((uint)(0xD3400000 | ((n & 63) << 16) | (63 << 10) | ((dst & 31) << 5) | (dst & 31)))); }
    public void SarRI(int dst, int n) { if (n == 0) return; Word(unchecked((uint)(0x13000000 | ((n & 63) << 16) | (63 << 10) | ((dst & 31) << 5) | (dst & 31)))); }

    public void Neg(int r) => Word(unchecked((uint)(0xCB000000 | ((r & 31) << 16) | (ZR << 5) | (r & 31))));
    public void Not(int r) => Word(unchecked((uint)(0xAA200000 | ((r & 31) << 16) | (ZR << 5) | (r & 31))));
    public void Cqo() { }                    // A64 sdiv needs no sign extension
    public void Cdq() { }
    public void Idiv(int r) { }              // handled by the codegen branch: sdiv/msub
    public void Idiv32(int r) { }
    public void Cdq32() { }
    public void MovsxdEax(int dst) => Word(unchecked((uint)(0x93400000 | ((0 & 31) << 5) | (dst & 31))));    // sxtw dst, w0
    public void Cdqe() { }

    // ---------------- stack ----------------
    public void Push(int r)
    {
        if (r == SP) throw new Exception("push sp");
        Word(unchecked((uint)(0xF8000C00 | ((-16 & 0x1FF) << 12) | (SP << 5) | (r & 31))));   // str x, [sp, #-16]!
    }
    public void Pop(int r) => Word(unchecked((uint)(0xF8404400 | (16u << 12) | (SP << 5) | (r & 31))));       // ldr x, [sp], #16
    public void PushImm(long imm) { MovRI(IP1, imm); Push(IP1); }
    public void PushRipSym(string sym) { LeaRip(IP1, sym); Push(IP1); }

    // ---------------- calls ----------------
    public void Call(string target) { long at = B.Count; Word(0x94000000u); PatchTo(PatchKind.Rel28, at, target); }
    public void CallReg(int r) => Word(unchecked((uint)(0xD63F0000 | ((r & 31) << 5))));
    public void CallMem(int baseR, int disp)
    {
        LdStr(0xF9400000u, 0xF8400000u, 8, IP0, baseR, disp);
        CallReg(IP0);
    }
    public void CallRipMem(string sym) { Load64Rip(IP0, sym); CallReg(IP0); }
    public void Ret() => Word(0xD65F03C0u);
    public void JmpReg(int r) => Word(unchecked((uint)(0xD61F0000 | ((r & 31) << 5))));

    // ---------------- moves between widths ----------------
    public void MovzxRR8(int dst, int src) { if (dst == src) return; Word(unchecked((uint)(0x53001C00 | ((src & 31) << 5) | (dst & 31)))); }   // uxtb wd, wn
    public void Load64Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        uint sbit = scale >= 4 ? (1u << 12) : 0u;   // scale is the element byte size (x64 convention)
        Word(unchecked((uint)(0xF8606000u | sbit | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (dst & 31))));
    }
    public void Store64Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        uint sbit = scale >= 4 ? (1u << 12) : 0u;
        Word(unchecked((uint)(0xF8006000u | sbit | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (src & 31))));
    }
    public void Store32Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        uint sbit = scale >= 4 ? (1u << 12) : 0u;
        Word(unchecked((uint)(0xB8206000u | sbit | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (src & 31))));
    }
    public void Store8Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        Word(unchecked((uint)(0x38206800u | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (src & 31))));
    }
    public void Store16Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        Word(unchecked((uint)(0x78206800u | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (src & 31))));
    }
    public void Movzx16Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        Word(unchecked((uint)(0x78606800u | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (dst & 31))));   // ldrh w
    }
    public void Movzx8Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (disp != 0) { AddRI(IP1, disp); Word(unchecked((uint)(0x8B000000 | (IP1 << 16) | ((baseR & 31) << 5) | IP1))); baseR = IP1; }
        Word(unchecked((uint)(0x38606800u | ((indexR & 31) << 16) | ((baseR & 31) << 5) | (dst & 31))));   // ldrb w
    }
    public void Syscall() => Word(0xD4000001u);     // svc #0 (x8 = syscall number, x0..x5 args)

    public void SetCc(string cc, int reg8) => Word(unchecked((uint)(0x1A800000 | ((uint)Cond(cc) << 12) | (ZR << 5) | (reg8 & 31))));   // cset wd, cond
    public void Movzx8(int dst, int baseR, int disp) => LdStr(0x39400000u, 0x38400000u, 1, dst, baseR, disp);   // ldrb
    public void Movzx16(int dst, int baseR, int disp) => LdStr(0x79400000u, 0x78400000u, 2, dst, baseR, disp);  // ldrh
    public void MovsxdMem(int dst, int baseR, int disp)
    {
        if (disp >= 0 && disp <= 0x3FFC && (disp & 3) == 0)
            Word(unchecked((uint)(0xB9800000 | (unchecked((uint)disp) >> 2) << 10 | ((baseR & 31) << 5) | (dst & 31))));   // ldrsw
        else
        {
            Load32(dst, baseR, disp);
            Word(unchecked((uint)(0x93400000 | ((dst & 31) << 5) | (dst & 31))));   // sxtw
        }
    }

    // ---------------- FP (movq ↔ fmov) ----------------
    public void MovsdXmmFromXmm(int dstX, int srcX) => Word(unchecked((uint)(0x1E604000 | ((srcX & 31) << 5) | (dstX & 31))));   // fmov dD, dS
    public void MovsdXmmFromGpr(int dstX, int src64) => Word(unchecked((uint)(0x9E660000 | ((src64 & 31) << 5) | (dstX & 31)))); // fmov dD, xS
    public void MovsdGprFromXmm(int dst64, int srcX) => Word(unchecked((uint)(0x9E670000 | ((srcX & 31) << 5) | (dst64 & 31)))); // fmov xD, dS

    public void AddSD(int d, int s) => Word(unchecked((uint)(0x1E602800 | ((s & 31) << 16) | ((d & 31) << 5) | (d & 31))));   // fadd dD = dD, dS
    public void SubSD(int d, int s) => Word(unchecked((uint)(0x1E603800 | ((s & 31) << 16) | ((d & 31) << 5) | (d & 31))));
    public void MulSD(int d, int s) => Word(unchecked((uint)(0x1E600800 | ((s & 31) << 16) | ((d & 31) << 5) | (d & 31))));
    public void DivSD(int d, int s) => Word(unchecked((uint)(0x1E601800 | ((s & 31) << 16) | ((d & 31) << 5) | (d & 31))));
    public void Ucomisd(int a, int b) => Word(unchecked((uint)(0x1E602000 | ((b & 31) << 16) | ((a & 31) << 5) | (a & 31))));  // fcmp
    public void CvtSi2sd(int dstX, int src64) => Word(unchecked((uint)(0x9E620000 | ((src64 & 31) << 5) | (dstX & 31))));      // scvtf dD, xS
    public void CvtSi2sd32(int dstX, int src32) => Word(unchecked((uint)(0x1E620000 | ((src32 & 31) << 5) | (dstX & 31))));     // scvtf dD, wS
    public void CvtTsd2si(int dst64, int srcX) => Word(unchecked((uint)(0x9E790000 | ((srcX & 31) << 5) | (dst64 & 31))));     // fcvtzs xD, dS
    public void CvtTsd2si32(int dst32, int srcX) => Word(unchecked((uint)(0x1E790000 | ((srcX & 31) << 5) | (dst32 & 31))));   // fcvtzs wD, dS
    public void Add32RR(int dst, int src) => Word(unchecked((uint)(0x0B000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void Sub32RR(int dst, int src) => Word(unchecked((uint)(0x4B000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void Imul32RR(int dst, int src) => Word(unchecked((uint)(0x1B000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void And32RR(int dst, int src) => Word(unchecked((uint)(0x0A000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void Or32RR(int dst, int src) => Word(unchecked((uint)(0x2A000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void Xor32RR(int dst, int src) => Word(unchecked((uint)(0x4A000000 | ((src & 31) << 16) | ((dst & 31) << 5) | (dst & 31))));
    public void Cmp32RR(int a, int b) => Word(unchecked((uint)(0x6B000000 | ((b & 31) << 16) | ((a & 31) << 5) | 31)));
    public void MovsxdIdx(int dst, int baseR, int indexR, int scale, int disp) => Load64Idx(dst, baseR, indexR, scale, disp);   // refine when exercised
    public void Cld() { }                     // no string ops on A64
    public void RepStosb() { }                // no rep stosb on A64
    public void RepMovsb() { }                // rt_memcpy uses an explicit loop on A64
    public void SqrtSD(int d, int s) => Word(unchecked((uint)(0x1E61C000 | ((s & 31) << 5) | (d & 31))));   // fsqrt dD, dS
    public void RoundSD(int dst, int src, int mode)   // frintp/frintm/frinta via msr? use FCVTAS-style: frinti family
    {
        uint op = mode switch { 10 => 0x1E66C000u, 11 => 0x1E66A000u, _ => 0x1E668000u };
        // (switch arms are uint already)  // rintp(+) / rintm(-) / rintn
        Word(unchecked((uint)(op | (((uint)src & 31) << 5) | ((uint)dst & 31))));
    }
    public byte[] ToBytes() => B.ToArray();
}