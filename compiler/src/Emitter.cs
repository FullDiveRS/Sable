namespace Sablec;

// ---------------------------------------------------------------------------
// x86-64 byte-level instruction emitter.
//
// Code model:
//  - Everything is position-independent: all data/code references use
//    RIP-relative addressing, so the same code bytes serve ELF and PE.
//  - Internal calling convention: integer/pointer args in RDI, RSI, RDX, RCX,
//    R8, R9 (extras on the stack, arg7 at [rsp+0] at call time). Return value
//    in RAX. Doubles travel through the same integer slots via MOVQ.
//    This makes Linux `syscall` marshalling nearly a pass-through.
//  - Frame: push rbp; mov rbp,rsp; sub rsp,frameSize. Locals, spills and
//    temps are all RBP-relative so exception unwinding (RSP restore) keeps
//    them intact. RSP returns to (rbp - frameSize) between statements.
// ---------------------------------------------------------------------------

public sealed class Emitter : IEmitter
{
    public List<byte> B { get; } = new();
    public List<Patch> Patches { get; } = new();
    public Dictionary<string, long> LabelPos { get; } = new();

    // patch kinds
    public const int PK_Rel32 = PatchKind.Rel32;         // call/jmp rel32 at offset
    public const int PK_RipRel32 = PatchKind.RipRel32;   // rip-relative disp32 at offset
    public const int PK_Abs64 = PatchKind.Abs64;         // absolute 8-byte value in data
    public const int PK_Rel32Data = PatchKind.Rel32Data; // rel32 inside data (unused so far)
    public const int PK_Abs32 = PatchKind.Abs32;         // absolute 4-byte value

    // ---------------- labels ----------------
    public void Label(string name) => LabelPos[name] = B.Count;
    public long Here => B.Count;

    void PatchTo(int kind, long at, string target, int addend = 0) => Patches.Add(new Patch(kind, at, target, addend));

    // Resolve rel32 for a branch already emitted at `at` (instruction started there, disp at at+len).
    void EmitRel32(string target, int instrStartLen)
    {
        long at = B.Count;
        B.AddRange(new byte[4]);
        PatchTo(PK_Rel32, at, target, instrStartLen); // Addend stores offset-of-disp-from-instr-start (unused; patches resolved by writer)
        Patches[^1].Addend = 0;
    }

    public void Jmp(string target) { B.Add(0xE9); EmitRel32(target, 0); }
    public void JmpShort(string target) { B.Add(0xEB); B.Add(0); Patches.Add(new Patch(PK_Rel32, B.Count - 1, target)); }
    public void Jcc(string cc, string target) { EmitOpBytes(CcBytes(cc)); B.Add(0x0F); B.Add((byte)(0x80 + CcNum(cc))); EmitRel32(target, 0); }

    static byte[] CcBytes(string cc) => cc switch
    {
        "e" => new byte[] { }, "ne" => new byte[] { }, "l" => new byte[] { }, "le" => new byte[] { },
        "g" => new byte[] { }, "ge" => new byte[] { }, "b" => new byte[] { }, "be" => new byte[] { },
        "a" => new byte[] { }, "ae" => new byte[] { }, "s" => new byte[] { }, "ns" => new byte[] { },
        "p" => new byte[] { }, "np" => new byte[] { }, "o" => new byte[] { }, "no" => new byte[] { },
        _ => throw new Exception("bad cc " + cc),
    };
    static int CcNum(string cc) => cc switch
    {
        "o" => 0, "no" => 1, "b" => 2, "ae" => 3, "e" => 4, "ne" => 5, "be" => 6, "a" => 7,
        "s" => 8, "ns" => 9, "p" => 10, "np" => 11, "l" => 12, "ge" => 13, "le" => 14, "g" => 15,
        _ => throw new Exception("bad cc"),
    };

    // ---------------- core encoding helpers ----------------
    const byte R = 0x50; // any register index 0..15

    static byte Rex(bool w, bool r, bool x, bool b) => (byte)(0x40 | (w ? 8 : 0) | (r ? 4 : 0) | (x ? 2 : 0) | (b ? 1 : 0));
    static byte ModRM(byte mod, byte reg, byte rm) => (byte)((mod << 6) | ((reg & 7) << 3) | (rm & 7));

    // reg index where sp=4, bp=5 need SIB/disp handling
    void EmitMemOp(byte opcode, int reg, int baseR, int disp, int indexR = -1, int scale = 1, bool w8 = true, bool byteOp = false)
    {
        bool needRexR = reg >= 8;
        bool needRexB = baseR >= 8;
        bool needRexX = indexR >= 8;
        bool any = needRexR || needRexB || needRexX || w8
            || (byteOp && (((reg & 7) >= 4) || ((baseR & 7) >= 4) || (indexR >= 0 && (indexR & 7) >= 4)));
        if (any) B.Add(Rex(w8, needRexR, needRexX, needRexB));
        B.Add(opcode);
        bool hasIndex = indexR >= 0;
        if (baseR == -1 && !hasIndex)
        {
            // absolute disp32 (moffs style); unused in PIC mode
            B.Add(ModRM(0, (byte)reg, 5));
            EmitI32(disp);
            return;
        }
        if (hasIndex || baseR == 4 || baseR == 13)
        {
            // SIB required (rsp/rbp base or explicit index)
            byte sib = (byte)((ScaleBits(scale) << 6) | ((indexR < 0 ? 4 : indexR & 7) << 3) | (baseR & 7));
            if (disp == 0 && baseR != 5 && baseR != 13)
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

    static int ScaleBits(int s) => s switch { 1 => 0, 2 => 1, 4 => 2, 8 => 3, _ => throw new Exception("bad scale") };

    public void EmitI32(int v) { B.Add((byte)v); B.Add((byte)(v >> 8)); B.Add((byte)(v >> 16)); B.Add((byte)(v >> 24)); }
    public void EmitI64(long v) { EmitI32((int)v); EmitI32((int)(v >> 32)); }

    // ---------------- register ops ----------------
    public void MovRR(int dst, int src) { if (dst == src) return; B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x89); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Mov32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x89); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }

    public void MovRI(int dst, long imm)
    {
        if (imm >= int.MinValue && imm <= int.MaxValue)
        {
            if (imm >= int.MinValue && imm <= int.MaxValue)
            {
                // mov r64, imm32 (sign-extended) C7 /0
                if (dst >= 8) B.Add(Rex(true, false, false, true));
                else B.Add(Rex(true, false, false, false));
                B.Add(0xC7); B.Add(ModRM(3, 0, (byte)(dst & 7)));
                EmitI32((int)imm);
                return;
            }
        }
        // movabs
        B.Add(Rex(true, false, false, dst >= 8));
        B.Add((byte)(0xB8 + (dst & 7)));
        EmitI64(imm);
    }

    public void Mov32RI(int dst, int imm)
    {
        if (dst >= 8) B.Add(Rex(false, false, false, true));   // r8-r15
        B.Add((byte)(0xB8 + (dst & 7)));                       // b8+rd -> mov r32, imm32
        EmitI32(imm);
    }

    public void Mov64RI(int dst, long imm)
    {
        B.Add(Rex(true, false, false, dst >= 8));
        B.Add((byte)(0xB8 + (dst & 7)));
        EmitI64(imm);
    }

    // ---------------- memory ops (64-bit) ----------------
    public void Load64(int dst, int baseR, int disp) => EmitMemOp(0x8B, dst, baseR, disp);
    public void Store64(int baseR, int disp, int src) => EmitMemOp(0x89, src, baseR, disp);
    public void Load64Rip(int dst, string sym, int addend = 0) { if (dst >= 8) B.Add(Rex(true, true, false, false)); else B.Add(Rex(true, false, false, false)); B.Add(0x8B); B.Add(ModRM(0, (byte)(dst & 7), 5)); long at = B.Count; EmitI32(0); PatchTo(PK_RipRel32, at, sym, addend); }
    public void Store64Rip(string sym, int src, int addend = 0) { if (src >= 8) B.Add(Rex(true, true, false, false)); else B.Add(Rex(true, false, false, false)); B.Add(0x89); B.Add(ModRM(0, (byte)(src & 7), 5)); long at = B.Count; EmitI32(0); PatchTo(PK_RipRel32, at, sym, addend); }
    public void LeaRip(int dst, string sym, int addend = 0) { if (dst >= 8) B.Add(Rex(true, true, false, false)); else B.Add(Rex(true, false, false, false)); B.Add(0x8D); B.Add(ModRM(0, (byte)(dst & 7), 5)); long at = B.Count; EmitI32(0); PatchTo(PK_RipRel32, at, sym, addend); }

    // 32-bit memory ops
    public void Load32(int dst, int baseR, int disp) => EmitMemOp(0x8B, dst, baseR, disp, w8: false);
    public void Store32(int baseR, int disp, int src) => EmitMemOp(0x89, src, baseR, disp, w8: false);
    public void Load32Rip(int dst, string sym, int addend = 0) { if (dst >= 8) B.Add(Rex(false, true, false, false)); B.Add(0x8B); B.Add(ModRM(0, (byte)(dst & 7), 5)); long at = B.Count; EmitI32(0); PatchTo(PK_RipRel32, at, sym, addend); }

    // 8-bit / 16-bit
    public void Store8(int baseR, int disp, int src) => EmitMemOp(0x88, src, baseR, disp, w8: false, byteOp: true);
    public void Store16(int baseR, int disp, int src) { B.Add(0x66); EmitMemOp(0x89, src, baseR, disp, w8: false); }

    // ---------------- arithmetic ----------------
    public void AddRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x01); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void SubRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x29); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void AndRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x21); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void OrRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x09); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void XorRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x31); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void CmpRR(int a, int b) { B.Add(Rex(true, b >= 8, false, a >= 8)); B.Add(0x39); B.Add(ModRM(3, (byte)(b & 7), (byte)(a & 7))); }
    public void TestRR(int a, int b) { B.Add(Rex(true, b >= 8, false, a >= 8)); B.Add(0x85); B.Add(ModRM(3, (byte)(b & 7), (byte)(a & 7))); }

    public void AddRI(int dst, int imm) { if (imm == 0) return; if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0x83); B.Add(ModRM(3, 0, (byte)(dst & 7))); B.Add((byte)imm); }
    public void SubRI(int dst, int imm) { AddRI(dst, -imm); }
    public void CmpRI(int reg, int imm) { if (reg >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0x83); B.Add(ModRM(3, 7, (byte)(reg & 7))); B.Add((byte)imm); }
    public void CmpRI64(int reg, long imm)
    {
        if (imm >= -128 && imm <= 127) { CmpRI(reg, (int)imm); return; }
        if (reg == 0 && imm >= int.MinValue && imm <= int.MaxValue) { B.Add(Rex(true, false, false, false)); B.Add(0x3D); EmitI32((int)imm); return; }
        // move to r11 then compare
        MovRI(11, imm); CmpRR(reg, 11);
    }
    public void AndRI32(int reg, int imm) { if (reg >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0x81); B.Add(ModRM(3, 4, (byte)(reg & 7))); EmitI32(imm); }
    public void TestRI(int reg, int imm) { if (reg >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xF7); B.Add(ModRM(3, 0, (byte)(reg & 7))); EmitI32(imm); }

    public void DivRR(int dst, int src) { }   // unused on x64: DivMod32/64 keep the cqo/idiv sequence
    public void ModRR(int dst, int src, int saved) { }
    public void ImulRR(int dst, int src) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x0F); B.Add(0xAF); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); }
    public void ImulRRI(int dst, int src, int imm) { B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x6B); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); B.Add((byte)imm); }

    public void ShlRC(int dst) { ShlShift(dst, 4); }  // by cl
    public void ShrRC(int dst) { ShlShift(dst, 5); }
    public void SarRC(int dst) { ShlShift(dst, 7); }
    void ShlShift(int dst, int op) { if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xD3); B.Add(ModRM(3, (byte)op, (byte)(dst & 7))); }
    public void ShlRI(int dst, int n) { if (n == 0) return; if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xC1); B.Add(ModRM(3, 4, (byte)(dst & 7))); B.Add((byte)n); }
    public void ShrRI(int dst, int n) { if (n == 0) return; if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xC1); B.Add(ModRM(3, 5, (byte)(dst & 7))); B.Add((byte)n); }
    public void SarRI(int dst, int n) { if (n == 0) return; if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xC1); B.Add(ModRM(3, 7, (byte)(dst & 7))); B.Add((byte)n); }

    public void Neg(int r) { if (r >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xF7); B.Add(ModRM(3, 3, (byte)(r & 7))); }
    public void Not(int r) { if (r >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xF7); B.Add(ModRM(3, 2, (byte)(r & 7))); }

    public void Cqo() { B.AddRange(new byte[] { 0x48, 0x99 }); }
    public void Cdq() { B.AddRange(new byte[] { 0x99 }); }
    public void Idiv(int r) { if (r >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0xF7); B.Add(ModRM(3, 7, (byte)(r & 7))); }

    public void Push(int r) { if (r >= 8) B.Add(0x41); B.Add((byte)(0x50 + (r & 7))); }
    public void Pop(int r) { if (r >= 8) B.Add(0x41); B.Add((byte)(0x58 + (r & 7))); }
    public void PushImm(long imm)
    {
        if (imm >= -128 && imm <= 127) { B.Add(0x6A); B.Add((byte)imm); }
        else { B.Add(0x68); EmitI32((int)imm); }
    }
    public void PushRipSym(string sym) { LeaRip(10, sym); Push(10); }   // uses r10 scratch

    public void Call(string target) { B.Add(0xE8); EmitRel32(target, 0); }
    public void CallReg(int r) { if (r >= 8) B.Add(Rex(true, false, false, true)); B.Add(0xFF); B.Add(ModRM(3, 2, (byte)(r & 7))); }
    public void CallMem(int baseR, int disp) { EmitMemOp(0xFF, 2, baseR, disp, w8: false); }
    public void CallRipMem(string sym) { if (false) B.Add(Rex(true, false, false, false)); B.Add(0xFF); B.Add(ModRM(0, 2, 5)); long at = B.Count; EmitI32(0); PatchTo(PK_RipRel32, at, sym); }

    public void Ret() { B.Add(0xC3); }
    public void JmpReg(int r) { if (r >= 8) B.Add(Rex(true, false, false, false)); B.Add(0xFF); B.Add(ModRM(3, 4, (byte)(r & 7))); }
    public void MovzxRR8(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, dst >= 8, false, src >= 8)); B.Add(0x0F); B.Add(0xB6); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); }
    public void Load64Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        EmitMemOp(0x8B, dst, baseR, disp, indexR, scale);
    }
    public void Store64Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        EmitMemOp(0x89, src, baseR, disp, indexR, scale);
    }
    public void Store32Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        EmitMemOp(0x89, src, baseR, disp, indexR, scale, w8: false);
    }
    public void Store8Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        EmitMemOp(0x88, src, baseR, disp, indexR, scale, w8: false);
    }
    public void Store16Idx(int baseR, int disp, int src, int indexR, int scale)
    {
        B.Add(0x66);
        EmitMemOp(0x89, src, baseR, disp, indexR, scale, w8: false);
    }
    public void Movzx16Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (dst >= 8 || baseR >= 8 || indexR >= 8) B.Add(Rex(true, dst >= 8, indexR >= 8, baseR >= 8));
        B.Add(0x0F); B.Add(0xB7);
        EmitMemTail(dst, baseR, disp, indexR, scale);
    }
    public void Movzx8Idx(int dst, int baseR, int indexR, int scale, int disp)
    {
        if (dst >= 8 || baseR >= 8 || indexR >= 8) B.Add(Rex(true, dst >= 8, indexR >= 8, baseR >= 8));
        B.Add(0x0F); B.Add(0xB6);
        EmitMemTail(dst, baseR, disp, indexR, scale);
    }
    public void MovsxdIdx(int dst, int baseR, int indexR, int scale, int disp)
    {
        B.Add(Rex(true, dst >= 8, indexR >= 8, baseR >= 8));
        B.Add(0x63);
        EmitMemTail(dst, baseR, disp, indexR, scale);
    }
    // modrm/sib/disp with optional index (opcode already emitted)
    void EmitMemTail(int reg, int baseR, int disp, int indexR, int scale)
    {
        if (indexR >= 0 || baseR == 4 || baseR == 13)
        {
            byte sib = (byte)((ScaleBits(scale) << 6) | ((indexR < 0 ? 4 : indexR & 7) << 3) | (baseR & 7));
            if (disp == 0 && baseR != 5 && baseR != 13) { B.Add(ModRM(0, (byte)(reg & 7), 4)); B.Add(sib); }
            else if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), 4)); B.Add(sib); B.Add((byte)disp); }
            else { B.Add(ModRM(2, (byte)(reg & 7), 4)); B.Add(sib); EmitI32(disp); }
            return;
        }
        EncodeMem(reg, baseR, disp);
    }
    public void Syscall() { B.AddRange(new byte[] { 0x0F, 0x05 }); }
    public void Nop() { B.Add(0x90); }

    public void SetCc(string cc, int reg8)
    {
        EmitOpBytes(CcBytes(cc));
        B.Add(0x0F); B.Add((byte)(0x90 + CcNum(cc)));
        B.Add(ModRM(3, 0, (byte)(reg8 & 7)));
    }
    void EmitOpBytes(byte[] b) => B.AddRange(b);

    public void Movzx8(int dst, int baseR, int disp)
    {
        if (dst >= 8 || baseR >= 8) B.Add(Rex(true, dst >= 8, false, baseR >= 8));
        B.Add(0x0F); B.Add(0xB6);
        // reuse mem encoding manually
        EncodeMem(dst, baseR, disp);
    }
    public void Movzx16(int dst, int baseR, int disp)
    {
        if (dst >= 8 || baseR >= 8) B.Add(Rex(true, dst >= 8, false, baseR >= 8));
        B.Add(0x0F); B.Add(0xB7);
        EncodeMem(dst, baseR, disp);
    }
    public void Movsx16(int dst, int baseR, int disp)
    {
        if (dst >= 8 || baseR >= 8) B.Add(Rex(true, dst >= 8, false, baseR >= 8));
        B.Add(0x0F); B.Add(0xBF);
        EncodeMem(dst, baseR, disp);
    }
    public void Movsx8(int dst, int baseR, int disp)
    {
        if (dst >= 8 || baseR >= 8) B.Add(Rex(true, dst >= 8, false, baseR >= 8));
        B.Add(0x0F); B.Add(0xBE);
        EncodeMem(dst, baseR, disp);
    }
    void EncodeMem(int reg, int baseR, int disp)
    {
        // like EmitMemOp but opcode already emitted; just modrm/sib/disp
        if (baseR == 4 || baseR == 13)
        {
            if (disp == 0) { B.Add(ModRM(0, (byte)(reg & 7), 4)); B.Add(0x24); }
            else if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), 4)); B.Add(0x24); B.Add((byte)disp); }
            else { B.Add(ModRM(2, (byte)(reg & 7), 4)); B.Add(0x24); EmitI32(disp); }
            return;
        }
        if (disp == 0 && (baseR & 7) != 5) { B.Add(ModRM(0, (byte)(reg & 7), (byte)(baseR & 7))); return; }
        if (disp >= -128 && disp <= 127) { B.Add(ModRM(1, (byte)(reg & 7), (byte)(baseR & 7))); B.Add((byte)disp); return; }
        B.Add(ModRM(2, (byte)(reg & 7), (byte)(baseR & 7)));
        EmitI32(disp);
    }

    // movsxd r64, r/m32
    public void Movsxd(int dst, int srcReg)
    {
        B.Add(Rex(true, dst >= 8, false, srcReg >= 8));
        B.Add(0x63); B.Add(ModRM(3, (byte)(dst & 7), (byte)(srcReg & 7)));
    }
    public void MovsxdMem(int dst, int baseR, int disp)
    {
        B.Add(Rex(true, dst >= 8, false, baseR >= 8));
        B.Add(0x63);
        EncodeMem(dst, baseR, disp);
    }
    // 32-bit ops on eax-family (upper bits zeroed): add/sub/and/or/xor/cmp with 32-bit operands
    public void Add32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x01); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Sub32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x29); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Imul32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x0F); B.Add(0xAF); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); }
    public void And32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x21); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Or32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x09); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Xor32RR(int dst, int src) { if (dst >= 8 || src >= 8) B.Add(Rex(false, src >= 8, false, dst >= 8)); B.Add(0x31); B.Add(ModRM(3, (byte)(src & 7), (byte)(dst & 7))); }
    public void Cmp32RR(int a, int b) { if (a >= 8 || b >= 8) B.Add(Rex(false, b >= 8, false, a >= 8)); B.Add(0x39); B.Add(ModRM(3, (byte)(b & 7), (byte)(a & 7))); }
    public void Idiv32(int r) { if (r >= 8) B.Add(Rex(false, false, false, true)); B.Add(0xF7); B.Add(ModRM(3, 7, (byte)(r & 7))); }
    public void Cdq32() { B.Add(0x99); }
    public void MovsxdEax(int dst) { if (dst >= 8) B.Add(Rex(true, false, false, true)); else B.Add(Rex(true, false, false, false)); B.Add(0x63); B.Add(ModRM(3, (byte)(dst & 7), 0)); }
    public void Cqo64() { B.AddRange(new byte[] { 0x48, 0x99 }); }
    public void Cdqe() { B.AddRange(new byte[] { 0x48, 0x98 }); }
    public void MovEaxR(int r) { if (r >= 8) B.Add(Rex(false, false, false, true)); B.Add(0x89); B.Add(ModRM(3, 0, (byte)(r & 7))); } // mov r32, eax

    // ---------------- SSE2 doubles ----------------
    public void MovsdXmmFromXmm(int dstX, int srcX) { B.Add(0xF2); if (dstX >= 8 || srcX >= 8) B.Add(Rex(true, srcX >= 8, false, dstX >= 8)); B.Add(0x0F); B.Add(0x10); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(srcX & 7))); }
    public void MovsdXmmFromGpr(int dstX, int src64) { B.Add(0x66); if (src64 >= 8 || dstX >= 8) B.Add(Rex(true, dstX >= 8, false, src64 >= 8)); B.Add(0x0F); B.Add(0x6E); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(src64 & 7))); }
    public void MovsdGprFromXmm(int dst64, int srcX) { B.Add(0x66); if (dst64 >= 8 || srcX >= 8) B.Add(Rex(true, srcX >= 8, false, dst64 >= 8)); B.Add(0x0F); B.Add(0x7E); B.Add(ModRM(3, (byte)(srcX & 7), (byte)(dst64 & 7))); }
    public void AddSD(int d, int s) { DoubleOp(0x58, d, s); }
    public void SubSD(int d, int s) { DoubleOp(0x5C, d, s); }
    public void MulSD(int d, int s) { DoubleOp(0x59, d, s); }
    public void DivSD(int d, int s) { DoubleOp(0x5E, d, s); }
    public void SqrtSD(int d, int s) { DoubleOp(0x51, d, s); }
    public void Ucomisd(int a, int b) { B.Add(0x66); if (a >= 8 || b >= 8) B.Add(Rex(true, b >= 8, false, a >= 8)); B.Add(0x0F); B.Add(0x2E); B.Add(ModRM(3, (byte)(a & 7), (byte)(b & 7))); }
    void DoubleOp(byte op, int d, int s) { B.Add(0xF2); if (d >= 8 || s >= 8) B.Add(Rex(true, s >= 8, false, d >= 8)); B.Add(0x0F); B.Add(op); B.Add(ModRM(3, (byte)(d & 7), (byte)(s & 7))); }

    public void CvtSi2sd(int dstX, int src64)
    {
        // cvtsi2sd xmm, r/m64: F2 REX.W 0F 2A
        B.Add(0xF2); B.Add(Rex(true, dstX >= 8, false, src64 >= 8)); B.Add(0x0F); B.Add(0x2A); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(src64 & 7)));
    }
    public void CvtTsd2si(int dst64, int srcX)
    {
        // cvttsd2si r64, xmm: F2 REX.W 0F 2C
        B.Add(0xF2); B.Add(Rex(true, srcX >= 8, false, dst64 >= 8)); B.Add(0x0F); B.Add(0x2C); B.Add(ModRM(3, (byte)(dst64 & 7), (byte)(srcX & 7)));
    }
    public void CvtTsd2si32(int dst32, int srcX)
    {
        // cvttsd2si r32, xmm: F2 0F 2C
        B.Add(0xF2); if (dst32 >= 8 || srcX >= 8) B.Add(Rex(false, srcX >= 8, false, dst32 >= 8)); B.Add(0x0F); B.Add(0x2C); B.Add(ModRM(3, (byte)(dst32 & 7), (byte)(srcX & 7)));
    }
    public void CvtSi2sd32(int dstX, int src32)
    {
        B.Add(0xF2); if (dstX >= 8 || src32 >= 8) B.Add(Rex(false, dstX >= 8, false, src32 >= 8)); B.Add(0x0F); B.Add(0x2A); B.Add(ModRM(3, (byte)(dstX & 7), (byte)(src32 & 7)));
    }
    // roundsd xmm, xmm, imm8: 66 REX.W 0F 3A 0B /ib  (mode 10 = floor, 11 = ceil)
    public void RoundSD(int dst, int src, int mode)
    {
        B.Add(0x66); B.Add(Rex(true, src >= 8, false, dst >= 8)); B.Add(0x0F); B.Add(0x3A); B.Add(0x0B); B.Add(ModRM(3, (byte)(dst & 7), (byte)(src & 7))); B.Add((byte)mode);
    }
    // xorpd xmm,xmm (zero) : 66 0F 57
    public void XorpdSelf(int x) { B.Add(0x66); if (x >= 8) B.Add(Rex(true, false, false, true)); B.Add(0x0F); B.Add(0x57); B.Add(ModRM(3, (byte)(x & 7), (byte)(x & 7))); }

    // rep stosq: zero memory at rdi, rcx quads
    public void RepStosq() { B.AddRange(new byte[] { 0xF3, 0x48, 0xAB }); }
    public void RepStosb() { B.AddRange(new byte[] { 0xF3, 0xAA }); }
    public void RepMovsb() { B.AddRange(new byte[] { 0xF3, 0xA4 }); }
    public void Cld() { B.Add(0xFC); }

    public byte[] ToBytes() => B.ToArray();
}
