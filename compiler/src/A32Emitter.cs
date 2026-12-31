namespace Sablec;

// ---------------------------------------------------------------------------
// A32 (ARMv7-A, ARM mode) byte-level instruction emitter.
//
// Every instruction is a fixed 32-bit word, little-endian in memory. Wide
// (long/double) values use the shared 32-bit model: lo in semantic reg 0,
// hi in semantic reg 2; SSE2-style double ops run on the VFP unit with the
// pair moved in/out via vmov dD, rlo, rhi. Only d0/d1 and s0 are used, so
// the code runs on VFPv3-D16 parts.
//
// Semantic register mapping (see Arch.cs):
//   0=r0(ret/arg) 1=r1(arg) 2=r2(arg) 3=r4(callee-saved scratch) 4=r13(SP)
//   5=r11(FP) 6=r5 7=r6 8=r8 9=r10 10=r12(IP) 11=r7 (Linux syscall number).
//   r9 is avoided (platform register), r7 is reserved for svc.
// Division intentionally does NOT use sdiv/udiv (absent on classic
// ARMv7-A cores): rt_udivmod32/64 shift-subtract helpers run everywhere.
// ---------------------------------------------------------------------------

public sealed class A32Emitter : IEmitter
{
    public List<byte> B { get; } = new();
    public List<Patch> Patches { get; } = new();
    public Dictionary<string, long> LabelPos { get; } = new();
    public long Here => B.Count;

    const int IP = 12;   // intra-call scratch (real r12)

    public void Label(string name) => LabelPos[name] = B.Count;
    void PatchTo(int kind, long at, string target, int addend = 0) => Patches.Add(new Patch(kind, at, target, addend));

    // semantic -> physical register map (see Arch.cs):
    // 0=r0 1=r1 2=r2 3=r4 4=SP(r13) 5=FP(r11) 6=r5 7=r6 8=r8 9=r10 10=IP(r12) 11=r7
    static readonly int[] Phy = { 0, 1, 2, 4, 13, 11, 5, 6, 8, 10, 12, 7 };
    static int P(int r)
    {
        r &= 0xF;
        return (r < Phy.Length ? Phy[r] : r) & 0xF;   // 12..15 pass through as physical
    }
    static int PB(int r)
    {
        r &= 0xF;
        return r < Phy.Length ? Phy[r] : r;
    }

    void Word(uint w)
    {
        if (B.Count % 4 != 0) { var prev = string.Join(" ", B.TakeLast(12).Select(b => b.ToString("X2"))); throw new Exception($"A32 misaligned at {B.Count:X}; last bytes: {prev}"); }
        EmitI32(unchecked((int)w));
    }

    public void EmitI32(int v) { B.Add((byte)v); B.Add((byte)(v >> 8)); B.Add((byte)(v >> 16)); B.Add((byte)(v >> 24)); }
    public void EmitI64(long v) { EmitI32((int)v); EmitI32((int)(v >> 32)); }

    // ARM condition codes (semantic cc string -> cond field)
    static int Cond(string cc) => cc switch
    {
        "e" => 0, "ne" => 1,
        "b" => 3,               // unsigned lower = CC
        "ae" => 2,              // unsigned >=   = CS
        "be" => 9,              // unsigned <=   = LS
        "a" => 8,               // unsigned >    = HI
        "l" => 11,              // signed <      = LT
        "ge" => 10,             // signed >=     = GE
        "le" => 13,             // signed <=     = LE
        "g" => 12,              // signed >      = GT
        "s" => 4, "ns" => 5, "o" => 6, "no" => 7,
        _ => throw new Exception("bad cc " + cc),
    };

    // ---------------- data processing ----------------
    const int OP_AND = 0, OP_EOR = 1, OP_SUB = 2, OP_RSB = 3, OP_ADD = 4, OP_ADC = 5, OP_SBC = 6,
              OP_TST = 8, OP_TEQ = 9, OP_CMP = 10, OP_CMN = 11, OP_ORR = 12, OP_MOV = 13, OP_BIC = 14, OP_MVN = 15;
    const int SH_LSL = 0, SH_LSR = 1, SH_ASR = 2, SH_ROR = 3;

    // rotated immediate: v == imm8 rotated right by 2*rot; returns 0xFFFFFFFF when impossible
    static uint RotImm(int v)
    {
        if (v == 0) return 0;
        uint uv = unchecked((uint)v);
        for (int rot = 0; rot < 16; rot++)
        {
            uint w = (uv << (2 * rot)) | (uv >> (32 - 2 * rot));   // uv ror? we need uv rotated LEFT so low byte remains
            if ((w & 0xFFu) == w)
            {
                // encoding: imm8=w, rot — decode gives w ror (2*rot) == uv ✓
                return ((uint)rot << 8) | w;
            }
        }
        return 0xFFFFFFFFu;
    }

    void DpWord(bool imm, int opcode, bool s, int rn, int rd, uint operand2, uint cond = 0xE)
        => Word((cond << 28) | (imm ? 1u << 25 : 0) | ((uint)opcode << 21) | (s ? 1u << 20 : 0)
                | ((uint)rn << 16) | ((uint)rd << 12) | (operand2 & 0xFFFu));

    void DpImm(int opcode, bool s, int rn, int rd, int v)
    {
        uint e = RotImm(v);
        if (e == 0xFFFFFFFFu) throw new Exception($"A32: immediate {v} not encodable as rotated imm8 (op {opcode})");
        DpWord(true, opcode, s, rn, rd, e);
    }
    void DpReg(int opcode, bool s, int rn, int rd, int rm) => DpWord(false, opcode, s, rn, rd, (uint)rm);
    void DpRegShift(int opcode, bool s, int rn, int rd, int rm, int shiftOp, int shiftImm)
        => DpWord(false, opcode, s, rn, rd, ((uint)shiftImm << 7) | ((uint)shiftOp << 5) | (uint)rm);
    void DpRegShiftReg(int opcode, bool s, int rn, int rd, int rm, int shiftOp, int rs)
        => DpWord(false, opcode, s, rn, rd, ((uint)rs << 8) | ((uint)shiftOp << 5) | 0x10u | (uint)rm);

    // ---------------- branches / calls ----------------
    public void Jmp(string target) { long at = B.Count; Word(0xEA000000u); PatchTo(PatchKind.AbsA32B, at, target); }
    public void JmpShort(string target) => Jmp(target);
    public void Jcc(string cc, string target) { long at = B.Count; Word(((uint)Cond(cc) << 28) | 0x0A000000u); PatchTo(PatchKind.AbsA32B, at, target); }
    public void Call(string target) { long at = B.Count; Word(0xEB000000u); PatchTo(PatchKind.AbsA32B, at, target); }
    public void CallReg(int r) => Word(0xE12FFF30u | ((uint)P(r) & 0xF));   // blx rm
    public void JmpReg(int r) => Word(0xE12FFF10u | ((uint)P(r) & 0xF));    // bx rm
    public void Ret() => Word(0xE12FFF1Eu);                              // bx lr

    // ---------------- absolute addresses: movw/movt (+ optional add) ----------------
    void BuildAddr(int reg, string sym, int addend)
    {
        long at = B.Count;
        Word(0xE3000000u | ((uint)IP << 12));                            // movw ip, #imm16 (patched)
        Word(0xE3400000u | ((uint)IP << 12));                            // movt ip, #imm16 (patched)
        if (addend != 0) DpImm(OP_ADD, false, IP, reg, addend);
        else if (reg != IP) DpReg(OP_MOV, false, 0, reg, IP);
        PatchTo(PatchKind.AbsA32Movw, at, sym, addend);
    }

    // ---------------- moves ----------------
    public void MovRR(int dst, int src) { if (P(dst) == P(src)) return; DpReg(OP_MOV, false, 0, P(dst), P(src)); }
    public void Mov32RR(int dst, int src) => MovRR(dst, src);
    public void MovRI(int dst, long imm)
    {
        int v = unchecked((int)imm);
        int d = P(dst);
        if (v == 0) { XorRR(dst, dst); return; }
        uint enc = RotImm(v);
        if (enc != 0xFFFFFFFFu) { DpWord(true, OP_MOV, false, 0, d, enc); return; }
        uint u = unchecked((uint)v);
        Word(0xE3000000u | (((u >> 12) & 0xF) << 16) | ((uint)d << 12) | (u & 0xFFF));            // movw
        if ((u >> 16) != 0)
            Word(0xE3400000u | (((u >> 28) & 0xF) << 16) | ((uint)d << 12) | ((u >> 16) & 0xFFF)); // movt
    }
    public void Mov32RI(int dst, int imm) => MovRI(dst, imm);
    public void Mov64RI(int dst, long imm) => MovRI(dst, imm);

    // ---------------- loads / stores ----------------
    const int SZ_W = 0, SZ_B = 1, SZ_H = 2;
    const uint AL = 14u << 28;   // condition = always
    void LdStImm(bool load, int size, int rt, int rn, int off, bool up)
    {
        // A5.4.2 LDR/STR (immediate): cond 010 P U B W L Rn Rt imm12
        if (size == SZ_H)
            Word(AL | (load ? 1u << 20 : 0) | (1u << 24) | (up ? 1u << 23 : 0) | (1u << 22)
                 | ((uint)rn << 16) | ((uint)rt << 12) | 0xB0u | (((uint)off >> 4) << 8) | ((uint)off & 0xFu));
        else
            Word(AL | 0x04000000u | (load ? 1u << 20 : 0) | (1u << 24) | (up ? 1u << 23 : 0) | (size == SZ_B ? 1u << 22 : 0)
                 | ((uint)rn << 16) | ((uint)rt << 12) | ((uint)off & 0xFFFu));
    }
    void LdStReg(bool load, int size, int rt, int rn, int rm, int shiftOp, int shiftImm, bool up)
    {
        // A5.4.3 LDR/STR (register): cond 011 P U B W L Rn Rt shift Rm
        if (size == SZ_H)
            Word(AL | (load ? 1u << 20 : 0) | (1u << 24) | (up ? 1u << 23 : 0)
                 | ((uint)rn << 16) | ((uint)rt << 12) | 0xB0u | (uint)rm);
        else
            Word(AL | 0x06000000u | (load ? 1u << 20 : 0) | (1u << 24) | (up ? 1u << 23 : 0) | (size == SZ_B ? 1u << 22 : 0)
                 | ((uint)rn << 16) | ((uint)rt << 12) | ((uint)shiftImm << 7) | ((uint)shiftOp << 5) | (uint)rm);
    }

    void DispAccess(bool load, int size, int rt, int rn, int disp)
    {
        if (size == SZ_H && disp is >= 0 and <= 255) { LdStImm(load, size, rt, rn, disp, up: true); return; }
        if (size != SZ_H && disp is >= 0 and <= 4095) { LdStImm(load, size, rt, rn, disp, up: true); return; }
        // chunked displacement through IP
        int d = disp, cur = rn;
        bool first = true;
        while (d != 0)
        {
            int step = d > 0 ? Math.Min(d, 4095) : Math.Max(d, -4095);
            if (RotImm(Math.Abs(step)) == 0xFFFFFFFFu) step = d > 0 ? 255 : -255;
            DpImm(d > 0 ? OP_ADD : OP_SUB, false, cur, IP, Math.Abs(step));
            cur = IP; first = false;
            d -= step;
        }
        if (first) DpReg(OP_MOV, false, 0, IP, rn);
        LdStImm(load, size, rt, cur, 0, up: true);   // ldr/str rt, [ip, #0]
    }

    public void Load64(int dst, int baseR, int disp) => DispAccess(true, SZ_W, P(dst), P(baseR), disp);
    public void Store64(int baseR, int disp, int src) => DispAccess(false, SZ_W, P(src), P(baseR), disp);
    public void Load32(int dst, int baseR, int disp) => DispAccess(true, SZ_W, P(dst), P(baseR), disp);
    public void Store32(int baseR, int disp, int src) => DispAccess(false, SZ_W, P(src), P(baseR), disp);
    public void Store8(int baseR, int disp, int src) => DispAccess(false, SZ_B, P(src), P(baseR), disp);
    public void Store16(int baseR, int disp, int src) => DispAccess(false, SZ_H, P(src), P(baseR), disp);
    public void Movzx8(int dst, int baseR, int disp) => DispAccess(true, SZ_B, P(dst), P(baseR), disp);
    public void Movzx16(int dst, int baseR, int disp) => DispAccess(true, SZ_H, P(dst), P(baseR), disp);
    public void MovsxdMem(int dst, int baseR, int disp) => DispAccess(true, SZ_W, P(dst), P(baseR), disp);

    public void Load64Rip(int dst, string sym, int addend = 0) { BuildAddr(IP, sym, addend); LdStImm(true, SZ_W, P(dst), IP, 0, up: true); }   // ldr dst, [ip, #0]
    public void Store64Rip(string sym, int src, int addend = 0) { BuildAddr(IP, sym, addend); LdStImm(false, SZ_W, P(src), IP, 0, up: true); } // str src, [ip, #0]
    public void LeaRip(int dst, string sym, int addend = 0) => BuildAddr(P(dst), sym, addend);
    public void Load32Rip(int dst, string sym, int addend = 0) => Load64Rip(dst, sym, addend);

    static int ShOf(int scale) => scale switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new Exception($"A32: unsupported index scale {scale}") };

    // ip = (index << log2(scale)) + disp  — `scale` is the element BYTE size (x64 convention)
    void BuildIndex(int baseR, int indexR, int scale, int disp)
    {
        int sh = scale switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => -1 };
        if (sh < 0) throw new Exception($"A32: unsupported index scale {scale}");
        DpRegShift(OP_ADD, false, baseR, IP, indexR, SH_LSL, sh);
        if (disp != 0) DpImm(OP_ADD, false, IP, IP, disp);
    }

    public void Load64Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (disp == 0) { LdStReg(true, SZ_W, P(dst), P(baseR), P(indexR), SH_LSL, ShOf(scale), up: true); return; }
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(true, SZ_W, P(dst), IP, 0, up: true);
    }
    public void Store64Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        if (disp == 0) { LdStReg(false, SZ_W, P(src), P(baseR), P(indexR), SH_LSL, ShOf(scale), up: true); return; }
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(false, SZ_W, P(src), IP, 0, up: true);
    }
    public void Store32Idx(int baseR, int disp, int src, int indexR, int scale) => Store64Idx(baseR, disp, src, indexR, scale);
    public void Store8Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(false, SZ_B, P(src), IP, 0, up: true);
    }
    public void Store16Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(false, SZ_H, P(src), IP, 0, up: true);
    }
    public void Movzx16Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(true, SZ_H, P(dst), IP, 0, up: true);
    }
    public void Movzx8Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        BuildIndex(P(baseR), P(indexR), scale, disp);
        LdStImm(true, SZ_B, P(dst), IP, 0, up: true);
    }
    public void MovsxdIdx(int dst, int baseR, int indexR, int scale, int disp) => Load64Idx(dst, baseR, indexR, scale, disp);   // translated inside

    // ---------------- arithmetic ----------------
    public void AddRR(int dst, int src) => DpReg(OP_ADD, false, P(dst), P(dst), P(src));
    public void SubRR(int dst, int src) => DpReg(OP_SUB, false, P(dst), P(dst), P(src));
    public void AndRR(int dst, int src) => DpReg(OP_AND, false, P(dst), P(dst), P(src));
    public void OrRR(int dst, int src) => DpReg(OP_ORR, false, P(dst), P(dst), P(src));
    public void XorRR(int dst, int src) => DpReg(OP_EOR, false, P(dst), P(dst), P(src));
    public void CmpRR(int a, int b) => DpReg(OP_CMP, true, P(a), 0, P(b));
    public void TestRR(int a, int b) => DpReg(OP_TST, true, P(a), 0, P(b));

    public void AddRI(int dst, int imm) { if (imm == 0) return; if (imm > 0) DpImm(OP_ADD, false, P(dst), P(dst), imm); else DpImm(OP_SUB, false, P(dst), P(dst), -imm); }
    public void SubRI(int dst, int imm) => AddRI(dst, -imm);
    public void CmpRI(int reg, int imm) { if (imm >= 0) DpImm(OP_CMP, true, P(reg), 0, imm); else DpImm(OP_CMN, true, P(reg), 0, -imm); }
    public void CmpRI64(int reg, long imm) => CmpRI(reg, unchecked((int)imm));
    public void AndRI32(int reg, int imm) => DpImm(OP_AND, false, P(reg), P(reg), imm);
    public void TestRI(int reg, int imm) => DpImm(OP_TST, true, P(reg), 0, imm);

    public void DivRR(int dst, int src) { }
    public void ModRR(int dst, int src, int saved) { }
    public void ImulRR(int dst, int src) => Word(0xE0000090u | ((uint)P(dst) << 16) | ((uint)P(dst) << 8) | ((uint)P(src) & 0xF));   // mul rd, src, rd
    public void ImulRRI(int dst, int src, int imm) { MovRI(IP, imm); Word(0xE0000090u | ((uint)P(dst) << 16) | ((uint)12 << 8) | ((uint)P(src) & 0xF)); }   // mul dst, src, ip

    public void ShlRC(int dst) => DpRegShiftReg(OP_MOV, false, 0, P(dst), P(dst), SH_LSL, 1);   // mov dst, dst, lsl r1
    public void ShrRC(int dst) => DpRegShiftReg(OP_MOV, false, 0, P(dst), P(dst), SH_LSR, 1);
    public void SarRC(int dst) => DpRegShiftReg(OP_MOV, false, 0, P(dst), P(dst), SH_ASR, 1);
    public void ShlRI(int dst, int n) { if (n != 0) DpRegShift(OP_MOV, false, 0, P(dst), P(dst), SH_LSL, n); }
    public void ShrRI(int dst, int n) { if (n != 0) DpRegShift(OP_MOV, false, 0, P(dst), P(dst), SH_LSR, n); }
    public void SarRI(int dst, int n) { if (n != 0) DpRegShift(OP_MOV, false, 0, P(dst), P(dst), SH_ASR, n); }

    public void Neg(int r) => DpImm(OP_RSB, false, P(r), P(r), 0);
    public void Not(int r) => DpReg(OP_MVN, false, 0, P(r), P(r));
    public void Cqo() { }
    public void Cdq() { }
    public void Idiv(int r) { }
    public void Idiv32(int r) { }
    public void Cdq32() { }
    public void MovsxdEax(int dst) { if (dst != 0) MovRR(dst, 0); }
    public void Cdqe() { }

    // ---------------- stack ----------------
    public void Push(int r) => Word(0xE52D0004u | ((uint)P(r) << 12));   // str r, [sp, #-4]!
    public void Pop(int r) => Word(0xE49D0004u | ((uint)P(r) << 12));    // ldr r, [sp], #4
    public void PushImm(long imm) { MovRI(IP, imm); Push(IP); }
    public void PushRipSym(string sym) { LeaRip(IP, sym); Push(IP); }

    public void CallMem(int baseR, int disp) { DispAccess(true, SZ_W, IP, P(baseR), disp); CallReg(IP); }
    public void CallRipMem(string sym) { Load64Rip(IP, sym); CallReg(IP); }

    public void MovzxRR8(int dst, int src) => DpImm(OP_AND, false, P(src), P(dst), 0xFF);

    public void Syscall() => Word(0xEF000000u);   // svc #0 (number in r7 = semantic 11)

    // setcc: movcc rd, #1 ; mov<inv> rd, #0  (conditions are exclusive)
    public void SetCc(string cc, int reg8)
    {
        int c = Cond(cc);
        int d = P(reg8);
        DpWord(true, OP_MOV, false, 0, d, 1, cond: (uint)c);
        DpWord(true, OP_MOV, false, 0, d, 0, cond: (uint)((c ^ 1) & 0xF));
    }

    // ---------------- VFP doubles (d0/d1 only — VFPv3-D16 safe) ----------------
    static uint Fld(int d) => ((uint)(d & 0xF) << 12) | ((uint)((d >> 4) & 1) << 22);   // Vd + D bit
    static uint Flm(int m) => ((uint)(m & 0xF)) | ((uint)((m >> 4) & 1) << 5);          // Vm + M bit
    static uint Fln(int n) => ((uint)(n & 0xF) << 16) | ((uint)((n >> 4) & 1) << 7);    // Vn + N bit

    public void MovsdXmmFromXmm(int dstX, int srcX) => Word(0xEEB00B40u | Fld(dstX) | Flm(srcX));                       // vmov dD, dS
    public void MovsdXmmFromGpr(int dstX, int lo, int hi) => Word(0xEC400B10u | ((uint)hi << 16) | ((uint)lo << 12) | Flm(dstX)); // vmov dD, rlo, rhi (double in M:Vm)
    public void MovsdXmmFromGpr(int dstX, int src64) => MovsdXmmFromGpr(dstX, src64, 2);                                // pair convention: hi = reg 2
    public void MovsdGprFromXmm(int lo, int hi, int srcX) => Word(0xEC500B10u | ((uint)hi << 16) | ((uint)lo << 12) | Flm(srcX));
    public void MovsdGprFromXmm(int dst64, int srcX) => MovsdGprFromXmm(dst64, 2, srcX);

    public void AddSD(int d, int s) => Word(0xEE300B00u | Fld(d) | Fln(s) | Flm(s));   // vadd dD, dD, dS
    public void SubSD(int d, int s) => Word(0xEE300B40u | Fld(d) | Fln(s) | Flm(s));
    public void MulSD(int d, int s) => Word(0xEE200B00u | Fld(d) | Fln(s) | Flm(s));
    public void DivSD(int d, int s) => Word(0xEE800B00u | Fld(d) | Fln(s) | Flm(s));
    public void SqrtSD(int d, int s) => Word(0xEEB10BC0u | Fld(d) | Flm(s));           // vsqrt dD, dS
    public void AbsSD(int d, int s) => Word(0xEEB00BC0u | Fld(d) | Flm(s));            // vabs dD, dS
    public void NegSD(int d, int s) => Word(0xEEB10B40u | Fld(d) | Flm(s));            // vneg dD, dS

    public void Ucomisd(int a, int b)   // vcmp dA, dB ; vmrs APSR_nzcv, fpscr
    {
        Word(0xEEB40B40u | Fld(a) | Flm(b));   // vcmp dA, dB (Vm[3:0] at bits 3:0, M at bit 5)
        Word(0xEEF1FA10u);
    }

    public void CvtSi2sd(int dstX, int src64) => CvtSi2sd32(dstX, src64);
    public void CvtSi2sd32(int dstX, int src32)
    {
        Word(0xEE000A10u | ((uint)P(src32) << 12));                    // vmov s0, rsrc
        Word(0xEEB80BC0u | Fld(dstX));                                 // vcvt.f64.s32 dD, s0
    }
    public void CvtTsd2si32(int dst32, int srcX)
    {
        Word(0xEEBD0BC0u | Flm(srcX));                                 // vcvt.s32.f64 s0, dS (RZ baked into opcode)
        Word(0xEE100A10u | ((uint)P(dst32) << 12));                    // vmov rD, s0
    }
    public void CvtTsd2si(int dst64, int srcX) => CvtTsd2si32(dst64, srcX);

    public void VldrD(int d, int baseR, int disp)
    {
        if (disp is >= 0 and <= 1020 && (disp & 3) == 0)
            Word(0xED900B00u | ((uint)P(baseR) << 16) | Fld(d) | ((uint)(disp >> 2)));
        else { DispAccess(true, SZ_W, IP, P(baseR), disp); Word(0xED900B00u | ((uint)IP << 16) | Fld(d)); }
    }
    public void VstrD(int d, int baseR, int disp)
    {
        if (disp is >= 0 and <= 1020 && (disp & 3) == 0)
            Word(0xED800B00u | ((uint)P(baseR) << 16) | Fld(d) | ((uint)(disp >> 2)));
        else { DispAccess(true, SZ_W, IP, P(baseR), disp); Word(0xED800B00u | ((uint)IP << 16) | Fld(d)); }
    }

    public void Vmrs(int rt) => Word(0xEEF10A10u | ((uint)P(rt) << 12));   // vmrs rt, fpscr
    public void Vmsr(int rt) => Word(0x0EEE10A10u | ((uint)P(rt) << 12));  // vmsr fpscr, rt

    public void Add32RR(int dst, int src) => AddRR(dst, src);
    public void Sub32RR(int dst, int src) => SubRR(dst, src);
    public void Imul32RR(int dst, int src) => ImulRR(dst, src);
    public void And32RR(int dst, int src) => AndRR(dst, src);
    public void Or32RR(int dst, int src) => OrRR(dst, src);
    public void Xor32RR(int dst, int src) => XorRR(dst, src);
    public void Cmp32RR(int a, int b) => CmpRR(a, b);

    public void Cld() { }
    public void RepStosb() { }
    public void RepMovsb() { }

    public void RoundSD(int dst, int src, int mode) => throw new Exception("A32: roundsd unavailable — floor/ceil go through rt_sys_floor/ceil");

    public byte[] ToBytes() => B.ToArray();
}
