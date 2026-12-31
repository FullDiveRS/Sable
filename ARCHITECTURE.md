# Sable Compiler Architecture

`sablec` compiles Sable source to raw machine code — no IL, no transpiling —
and writes standalone ELF / PE binaries. It is a single .NET 8 console app with
**zero NuGet dependencies**: every instruction byte is emitted by hand.

```
.sable sources ─┐
                ├─▶ Lexer ─▶ Parser ─▶ AST ─▶ Analyzer (passes 1-4)
stdlib (embedded)┘                                    │
                                    class symbols, methods, types
                                                      ▼
                                     ImageBuilder ── object image
                                     ├─ runtime (hand-encoded machine code)
                                     ├─ startup (__init), string literals
                                     ├─ vtables + typeinfo + interface tables
                                     ├─ per-class static init functions
                                     └─ CodeGen ── per-method code
                                                      ▼
                                     ElfWriter (ELF64/ELF32) ──or── PeWriter (PE32+/PE)
```

## 1. Pipeline stages

### Lexer / Parser (`Lexer.cs`, `Parser.cs`)
Straightforward recursive descent. The lexer handles string interpolation
(`$"...{expr}..."`) by splitting into literal parts and hole token ranges. The
parser builds a typed AST (`Ast.cs`).

### Analyzer (`Analyzer.cs` … `Analyzer4.cs`, four passes)
1. **Declare**: class/interface/enum symbols, duplicate detection.
2. **Hierarchy**: bases, interfaces, cycles, `Object` root + synthesized virtual
   slots (`ToString` slot 0, `Equals` slot 1, `GetHashCode` slot 2 — builtin
   methods are marked and never reassigned).
3. **Members**: fields (instance layout — base-first), methods, properties,
   indexers, operators; override/virtual slot assignment; enum constant
   synthesis.
4. **Type check**: binding, overload resolution (most-derived tiebreak),
   definite assignment (per-scope), interface implementation checks, `Main`
   selection.

### CodeGen (`CodeGen.cs` + partials `CodeGen2/3.cs`)
One pass per method. The code generator is written against **semantic register
numbers** shared by all backends (see §3) and a stack of value pushes/pops
(`Push`/`Pop` on the machine stack). Frame layout: everything at fixed slots
below the frame pointer; the prologue spills receiver + parameters into slots
so exception unwinding (which restores RSP from the handler record) keeps them
intact.

### ImageBuilder (`ImageBuilder.cs` + partials)
Lays out the object image: code bytes, data (string literal table, vtables,
typeinfo, interface tables, runtime globals, enum statics), the runtime
helpers, the `__init` startup, per-class static initializers, export thunks.
The standard library is compiled from source embedded as a resource — `sablec`
is self-contained.

### Writers (`ElfWriter.cs`, `PeWriter.cs`)
Position-independent layouts patched at write time. ELF64 (x86-64/AArch64:
static executables + shared objects with a dynsym/hash/dynamic table) and
ELF32 (i386/ARM32 executables). PE32+ for x86-64 (imports via kernel32 IAT,
exports via an export table).

## 2. Runtime design

- **Arena heap**: `rt_alloc` bumps a pointer over a region reserved at startup
  via mmap (NORESERVE) / VirtualAlloc. Sizes are 16-aligned; allocations are
  zero-filled. Exhaustion throws OOM.
- **Object layout**: `[vtable][typeinfo? — no: vtable word 0 points at
  typeinfo] [fields...]`; every heap word has the vtable first. `typeinfo`
  carries the base-class pointer, class name, flags, interface list (for
  `isinstance`) and the interface slot tables.
- **Virtual dispatch**: `call [vtable + 8 + slot*8]`. **Interface dispatch**:
  walk the object's interface list, match typeinfo, call
  `[slotTable + ifaceSlot*8]`.
- **Exceptions**: a software handler stack (`d_handlers`, 32-byte records:
  catch address, RSP state, handler-count watermark, trace-depth watermark).
  `try` pushes a record; the runtime `rt_throw` path walks it, restores RSP and
  jumps into the catch dispatcher, which runs `rt_isinstance` against each
  catch type. The exception object travels in RAX (x86-64) / X0 (AArch64).
- **Stack traces**: each prologue pushes a 16-byte frame record (method id +
  frame pointer) into `d_trace`; `__FillTrace` renders `at ...` lines, and
  `__Unhandled` prints them before `Sys.Exit(1)`.
- **Strings**: `{vtable, length, utf16 data...}`; literals live in the data
  image with headers patched at startup.

## 3. Multi-architecture design

All backends implement the same `IEmitter` interface (`Arch.cs`) — the code
generator is written once against it. Backends: `Emitter` (x86-64),
`X86Emitter` (i386), `A64Emitter` (AArch64). Selected via `--arch`.

**Semantic register numbers** (the codegen never names a physical register):

| # | meaning | x86-64 | i386 | AArch64 |
|---|---|---|---|---|
| 0 | value / return | rax | eax | x0 |
| 1 | scratch / arg | rcx | ecx | x1 |
| 2 | scratch / arg | rdx | edx | x2 |
| 3 | callee-saved (exception holder) | rbx | ebx | x19 |
| 4 | stack pointer | rsp | esp | sp |
| 5 | frame pointer | rbp | ebp | x29 |
| 6 | arg | rsi | esi | x6 |
| 7 | arg / receiver | rdi | edi | x7 |
| 8-11 | scratch | r8-r11 | — | x8-x11 |

**Calling conventions**:

| arch | receiver | args | extras | return |
|---|---|---|---|---|
| x86-64 | rdi | rsi, rdx, rcx, r8, r9 | stack, caller-cleaned | rax |
| i386 | [esp+0] at call | stack, right-to-left | stack, caller-cleaned | eax |
| AArch64 | x0 | x1..x7 | stack, caller-cleaned | x0 |

The **internal runtime ABI** (rt_alloc, rt_isinstance, Str.* helpers, …) is
arch-independent: first argument in semantic reg 7, second in reg 6, third in
reg 2. Only the syscall boundaries are per-arch (rax vs x8 vs eax numbering;
i386 `int 0x80`, x86-64 `syscall`, AArch64 `svc #0`).

**Patch kinds** (`PatchKind`, resolved by the writers):
`Rel32` (x86 branch/call), `RipRel32` (x86-64 rip-relative), `Abs32` (i386
absolute — no rip-relative at 32 bits), `Abs64` (8-byte data), `Rel28`/`Rel19`
(A64 b/bl / b.cond word offsets), `AbsMovz` (A64 movz/movk ×4 absolute address
chain).

## 4. Backend status (honest)

| Backend | Encoder | CodeGen | Runtime | Writers | Verification |
|---|---|---|---|---|---|
| **x86-64** | ✔ | ✔ | ✔ | ELF64 + PE32+ | **executed on this host: 23/23 tests** |
| **i386** | ✔ | ✔ | ✔ | ELF32 (executables) | **executed in-simulator: 22/22 tests** (`scripts/i386_sim.py`; sim self-test 14/14) |
| **ARM32** | ✔ | ✔ | ✔ | ELF32 ✔ | executed in-simulator: 12/22 (`scripts/a32_sim.py`; sim self-test 28/28) — boxing/exception layer pending |
| **AArch64** | ✔ | ✔ | ✔ | ELF64 (exec + .so layout) | static: every emitted word decoded by `scripts/a64_decode.py` (99.9% of the stream decodes to the intended instructions). **Not executed — no ARM hardware or qemu in the build sandbox.** |

**i386 status**: complete. The 64-bit value model is implemented: `long` and
`double` live as register pairs (lo = semantic reg 0, hi = semantic reg 2)
with the same 8-slot memory layout as x86-64, so all four backends share one
object model. Wide add/sub are `adc`/`sbb` chains, shifts are `shld`/`shrd`,
multiply/divide go through the `rt_lmul64` / `rt_udivmod64` runtime helpers
(div-by-zero and LONG_MIN/-1 guarded), and doubles run on SSE2 with
stack-slot spill/reload. Calling convention is all-stack cdecl (receiver =
stack word 0, caller-cleaned), startup uses mmap2, and codegen covers the
full feature set (boxing, string concat, exceptions, generics, lambdas).
Because the host kernel has no IA32 emulation, the whole suite executes under
the project's own interpreter (`scripts/i386_sim.py`) — 22/22 cases pass.

**ARM32 status**: full ARMv7-A (ARM mode) implementation. Division
deliberately avoids sdiv/udiv (absent on classic cores): `rt_udivmod32` /
`rt_udivmod64` are restoring shift-subtract routines with C# signed-semantics
fixups (quotient sign = XOR of operand signs; remainder sign = dividend).
Doubles use VFP d0/d1 (VFPv3-D16 safe); double→int casts bake RZ rounding
into the opcode. movw/movt absolute addressing is patched by AbsA32Movw
relocations; the syscall layer is Linux EABI (nr in r7; mmap2 for the heap).
Every emitted encoding was audited against capstone and the ARM ARM this
session (11 hardware-invalid encodings found and fixed — see STATUS.md).
Executed under the project's ARMv7 interpreter: 12/22 cases pass; the
remaining 10 fail in the boxing/string-interning and exception-delivery
layer (a corrupted return address re-enters rt_write_packed with garbage
args) — the next audit target.

**AArch64 caveats**: frame sizes are limited to 4095 bytes by the `sub sp,
sp, #imm12` patch (deep locals will fail compilation with a clear error —
extendable via a `movz`+register subtract); PE output for ARM64 is not wired
(`--os win` requires `--arch x64`); the `.so` runtime-init ABI for dlopen is
the same known follow-up as on x86-64.

## 5. Verification workflow

Because the compilers emit bytes directly, verification is layered:

1. **Test suite**: `tests/run.sh` builds every `tests/cases/*.sable`, runs the
   binary, and compares the exit code with the `// expect N` marker. 15/15 on
   x86-64, including `try/catch` propagation, `Dictionary`, virtual dispatch,
   6-argument calls and string concatenation edge cases.
2. **Patch verification**: `scripts/verify_patches.py` decodes every recorded
   patch in the final binary and asserts it resolves to its intended symbol.
3. **A64 decode sweep**: `scripts/a64_decode.py` walks every word of the .text
   segment of an AArch64 binary and decodes it against the instruction subset
   the backend emits — any undecoded word is flagged with its address.
4. **Core-dump post-mortem**: `scripts/parse_core.py` walks RBP frames in a
   core file and maps RIPs to symbols via the `.map` file.
5. **Debug dumps**: `--trace-init` writes init-phase markers and the
   `.patches`/`.map` files; `SABLE_DEBUG_VT=1` dumps every method's vtable
   slot; `SABLE_DEBUG_AST=1` dumps per-method statement counts.

## 6. Deliberate v1 simplifications

- Arguments are evaluated right-to-left for stack arguments (left-to-right for
  register arguments) — documented in LANGUAGE.md §15.
- No register allocation: values live on the machine stack between operations;
  the fixed semantic registers are reused. Correctness over speed.
- `sub rsp, frameSize` is patched after the body is emitted; A64 frames are
  capped at 4095 bytes by the imm12 encoding (clear error if exceeded).
- One arena, no GC: long-running server workloads would fragment; v1 targets
  batch/CLI programs.
