namespace Sablec;

// ---------------------------------------------------------------------------
// Multi-architecture support: target enum, patch kinds, the emitter interface
// every backend implements, and the per-architecture ABI tables the code
// generator drives itself with.
//
// Register numbers are SEMANTIC and shared by all backends:
//   0 = value / return register      6 = arg register 1
//   1 = scratch / arg                7 = arg register 2 / receiver (this)
//   2 = scratch / arg                8..11 = scratch (iface walk, shifts)
//   3 = callee-saved (exception holder across calls)
//   4 = stack pointer                ArgRegs = the per-arch argument sequence
//   5 = frame pointer
// Each backend maps these to physical registers in its RegNames table; the
// code generator never hardcodes a physical name.
// ---------------------------------------------------------------------------

public enum Arch
{
    X64 = 0,     // x86-64, System V AMD64 (linux/mac) or Win64 ABI (windows)
    X86 = 1,     // i386, System V i386 cdecl (all args + this on the stack)
    Arm64 = 2,   // AArch64, AAPCS64 (this = x0, args = x1..x7)
    Arm32 = 3,   // ARMv7-A 32-bit ARM mode, AAPCS/EABI (this = r0, args = r1..r3)
}

public static class PatchKind
{
    public const int Rel32 = 0;       // call/jmp rel32 (disp begins at Offset)
    public const int RipRel32 = 1;    // x86-64 rip-relative disp32 at Offset
    public const int Abs64 = 2;       // absolute 8-byte value (code or data)
    public const int Rel32Data = 3;   // rel32 inside data
    public const int Abs32 = 4;       // absolute 4-byte value (code or data) —
                                      // 32-bit and ARM absolute references
    public const int Rel28 = 5;       // A64 b/bl: word-relative 26-bit at Offset
    public const int Rel19 = 6;       // A64 b.cond/cbz: word-relative 19-bit at Offset+19..23
    public const int AbsMovz = 7;     // A64 movz/movk x4 chain: absolute address in four imm16 fields
    public const int AbsA32B = 8;     // A32 b/bl: word-relative 24-bit at bits 0..25 (PC = addr + 8)
    public const int AbsA32Movw = 9;  // A32 movw/movt pair: absolute address, two imm16 fields at Offset/Offset+4
}

public sealed class Patch
{
    public int Kind; public long Offset; public string Target; public int Addend;
    public Patch(int kind, long off, string target, int addend = 0) { Kind = kind; Offset = off; Target = target; Addend = addend; }
}

// ---------------------------------------------------------------------------
// IEmitter: the instruction-encoding surface the whole code generator drives.
// Every backend emits into B and records symbol references in Patches; the
// writers resolve patches per architecture.
// ---------------------------------------------------------------------------
public interface IEmitter
{
    List<byte> B { get; }
    List<Patch> Patches { get; }
    Dictionary<string, long> LabelPos { get; }
    long Here { get; }

    void Label(string name);
    void Jmp(string target);
    void JmpShort(string target);
    void Jcc(string cc, string target);
    void EmitI32(int v);
    void EmitI64(long v);

    void MovRR(int dst, int src);
    void Mov32RR(int dst, int src);
    void MovRI(int dst, long imm);
    void Mov32RI(int dst, int imm);
    void Mov64RI(int dst, long imm);
    void Load64(int dst, int baseR, int disp);
    void Store64(int baseR, int disp, int src);
    void Load64Rip(int dst, string sym, int addend = 0);
    void Store64Rip(string sym, int src, int addend = 0);
    void LeaRip(int dst, string sym, int addend = 0);
    void Load32(int dst, int baseR, int disp);
    void Store32(int baseR, int disp, int src);
    void Load32Rip(int dst, string sym, int addend = 0);
    void Store8(int baseR, int disp, int src);
    void Store16(int baseR, int disp, int src);

    void AddRR(int dst, int src);
    void SubRR(int dst, int src);
    void AndRR(int dst, int src);
    void OrRR(int dst, int src);
    void XorRR(int dst, int src);
    void CmpRR(int a, int b);
    void TestRR(int a, int b);
    void AddRI(int dst, int imm);
    void SubRI(int dst, int imm);
    void CmpRI(int reg, int imm);
    void CmpRI64(int reg, long imm);
    void AndRI32(int reg, int imm);
    void TestRI(int reg, int imm);
    void ImulRR(int dst, int src);
    void DivRR(int dst, int src);   // dst = dst / src (signed, native width)
    void ModRR(int dst, int src, int saved);   // dst = saved % src (arm64 msub path)
    void ImulRRI(int dst, int src, int imm);
    void ShlRC(int dst);
    void ShrRC(int dst);
    void SarRC(int dst);
    void ShlRI(int dst, int n);
    void ShrRI(int dst, int n);
    void SarRI(int dst, int n);
    void Neg(int r);
    void Not(int r);
    void Cqo();
    void Cdq();
    void Idiv(int r);
    void Idiv32(int r);
    void Cdq32();
    void MovsxdEax(int dst);
    void Cdqe();

    void Push(int r);
    void Pop(int r);
    void PushImm(long imm);
    void PushRipSym(string sym);
    void Call(string target);
    void CallReg(int r);
    void CallMem(int baseR, int disp);
    void CallRipMem(string sym);
    void Ret();
    void JmpReg(int r);
    void MovzxRR8(int dst, int src);
    void Load64Idx(int dst, int baseR, int indexR, int scale, int disp);
    void Store64Idx(int baseR, int disp, int src, int indexR, int scale);
    void Store32Idx(int baseR, int disp, int src, int indexR, int scale);
    void Store8Idx(int baseR, int disp, int src, int indexR, int scale);
    void Store16Idx(int baseR, int disp, int src, int indexR, int scale);
    void Movzx16Idx(int dst, int baseR, int indexR, int scale, int disp);
    void Movzx8Idx(int dst, int baseR, int indexR, int scale, int disp);
    void Syscall();
    void SetCc(string cc, int reg8);
    void Movzx8(int dst, int baseR, int disp);
    void Movzx16(int dst, int baseR, int disp);
    void MovsxdMem(int dst, int baseR, int disp);
    void MovsdXmmFromXmm(int dstX, int srcX);
    void MovsdXmmFromGpr(int dstX, int src64);
    void MovsdGprFromXmm(int dst64, int srcX);
    void AddSD(int d, int s);
    void SubSD(int d, int s);
    void MulSD(int d, int s);
    void DivSD(int d, int s);
    void Ucomisd(int a, int b);
    void CvtSi2sd(int dstX, int src64);
    void CvtSi2sd32(int dstX, int src32);
    void CvtTsd2si(int dst64, int srcX);
    void CvtTsd2si32(int dst32, int srcX);
    void Add32RR(int dst, int src);
    void Sub32RR(int dst, int src);
    void Imul32RR(int dst, int src);
    void And32RR(int dst, int src);
    void Or32RR(int dst, int src);
    void Xor32RR(int dst, int src);
    void Cmp32RR(int a, int b);
    void MovsxdIdx(int dst, int baseR, int indexR, int scale, int disp);
    void Cld();
    void RepStosb();
    void RepMovsb();
    void SqrtSD(int d, int s);
    void RoundSD(int dst, int src, int mode);
    byte[] ToBytes();
}

// ---------------------------------------------------------------------------
// Per-architecture ABI tables
// ---------------------------------------------------------------------------
public static class Abi
{
    public static int PointerSize(Arch a) => a switch { Arch.X64 or Arch.Arm64 => 8, _ => 4 };

    // true for the 32-bit backends: `long` and `double` need the two-word
    // (lo in reg 0, hi in reg 2) value model — see CodeGenWide.cs
    public static bool Is32(Arch a) => a == Arch.X86 || a == Arch.Arm32;

    // argument registers for INTERNAL runtime helper calls (rt_memcpy,
    // rt_alloc, ...). This is the private runtime ABI and stays fixed even on
    // i386 where user-call arguments are all on the stack: helpers receive
    // arg1..arg3 in semantic regs 7/6/2 on every arch.
    public static int[] RtArgRegs(Arch a) => a switch
    {
        Arch.Arm64 or Arch.Arm32 => new[] { 0, 1, 2 },
        _ => new[] { 7, 6, 2 },
    };

    // hidden struct-return destination pointer register (set by the caller
    // right before the call, saved by the callee prologue):
    //   x64 = r10, arm64 = x8, i386/arm32 = reg 6 (esi / r5, free scratch)
    public static int SretReg(Arch a) => a switch
    {
        Arch.X64 => 10,
        Arch.Arm64 => 8,
        _ => 6,
    };

    public static string MachineName(Arch a) => a switch
    {
        Arch.X64 => "x86-64",
        Arch.X86 => "i386",
        Arch.Arm64 => "aarch64",
        Arch.Arm32 => "arm",
        _ => "?",
    };

    // ELF e_machine
    public static ushort ElfMachine(Arch a) => a switch
    {
        Arch.X64 => 0x3E,       // EM_X86_64
        Arch.X86 => 0x03,       // EM_386
        Arch.Arm64 => 0xB7,     // EM_AARCH64
        Arch.Arm32 => 0x28,     // EM_ARM
        _ => 0,
    };

    // PE machine
    public static ushort PeMachine(Arch a) => a switch
    {
        Arch.X64 => 0x8664,     // IMAGE_FILE_MACHINE_AMD64
        Arch.X86 => 0x014C,     // IMAGE_FILE_MACHINE_I386
        Arch.Arm64 => 0xAA64,   // IMAGE_FILE_MACHINE_ARM64
        Arch.Arm32 => 0x01C4,   // IMAGE_FILE_MACHINE_ARMNT (thumb) — we emit ARM mode: 0x01C2
        _ => 0,
    };

    // codegen argument sequence: RegArgs[0] = receiver/this, [i+1] = arg i.
    // x64: rdi, rsi, rdx, rcx, r8, r9 (6 slots: this + 5 args)
    // x86: i386 cdecl passes EVERYTHING on the stack — no register sequence.
    // arm64: x0 = this, x1..x7 = args (8 slots: this + 7 args)
    // arm32: r0 = this, r1..r3 = args (4 slots: this + 3 args)
    public static int[] ArgRegs(Arch a) => a switch
    {
        Arch.X64 => new[] { 7, 6, 2, 1, 8, 9 },
        Arch.X86 => Array.Empty<int>(),
        Arch.Arm64 => new[] { 0, 1, 2, 3, 4, 5, 6, 7 },
        Arch.Arm32 => new[] { 0, 1, 2, 3 },
        _ => Array.Empty<int>(),
    };

    // number of REGISTERED args (excluding receiver) before spilling to the stack
    public static int MaxRegArgs(Arch a) => ArgRegs(a).Length == 0 ? 0 : ArgRegs(a).Length - 1;

    // index in ArgRegs where parameters start (0 = static, 1 = instance: skip receiver)
    public static int ParamBase(Arch a, bool isStatic) => isStatic ? 0 : 1;

    // the receiver (this) register at a call site, per arch.
    // x64: rdi. AArch64/ARM32: the first argument register (x0/r0, AAPCS-style)
    // so param words 1..N never collide with the receiver. i386: everything is
    // on the stack — the receiver is stack word 0 (pushed last).
    public static int ReceiverReg(Arch a) => a switch
    {
        Arch.X64 => 7,          // rdi
        Arch.X86 => 0,          // on the stack (word 0)
        Arch.Arm64 => 0,        // x0
        Arch.Arm32 => 0,        // r0
        _ => 0,
    };

    // return-value register
    public static int RetReg(Arch a) => 0;   // rax / eax / x0 / r0

    // stack alignment at a call, per arch (bytes)
    public static int StackAlign(Arch a) => a switch { Arch.X64 or Arch.X86 or Arch.Arm64 => 16, Arch.Arm32 => 8, _ => 8 };

    public static int WordShift(Arch a) => PointerSize(a) == 8 ? 3 : 2;

    // displacement of stack arg slot `wordIdx` (counts 32-bit words on 32-bit
    // archs, 64-bit words on 64-bit archs; the receiver is word 0 when it
    // occupies the first stack word) relative to the callee's frame pointer:
    public static int StackArgDisp(Arch a, int wordIdx) => a switch
    {
        Arch.X64 => 16 + 8 * (wordIdx - 6),    // ret(8) + saved rbp(8); first stack word = arg6
        Arch.Arm64 => 16 + 8 * (wordIdx - 8),  // stp pushes fp+lr (16B); first stack word = arg8
        _ => 8 + 4 * wordIdx,                  // i386/ARM32: [fp+8] is the first stack word
    };

    public static Arch Parse(string s) => s.ToLowerInvariant() switch
    {
        "x64" or "x86-64" or "amd64" or "" => Arch.X64,
        "x86" or "x86-32" or "i386" or "ia32" => Arch.X86,
        "arm64" or "aarch64" => Arch.Arm64,
        "arm32" or "arm" or "armv7" => Arch.Arm32,
        _ => throw new Exception($"unknown architecture '{s}' (supported: x64, x86, arm64, arm32)"),
    };
}
