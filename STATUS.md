# STATUS — where Sable stands (current hand-off state)

## Design decisions (locked in with the requester)

- Language name: **Sable** (file extension `.sable`)
- Backend: **native x86-64 machine code**, emitted byte-by-byte; no IL, no transpiling
- Memory: **arena heap** (bump allocator, no GC; objects live for the process lifetime)
- v1 features: classes, inheritance, virtual/override, abstract/sealed, interfaces,
  Java-style enums (ctors, fields, methods, per-constant bodies, `values()/valueOf()/name()/ordinal()/compareTo`),
  statics (fields/methods/ctors/consts), properties (auto + full + expression-bodied),
  indexers, operator overloading, foreach (arrays/strings/IEnumerable), string
  interpolation, exceptions (try/catch/finally/throw/rethrow), boxing/unboxing,
  arrays + strings with safety checks, core + collections stdlib written in Sable,
  compile to **exe + dll** (PE) and native ELF (+ .so for the sandbox demo)

## What WORKS end-to-end (verified by running compiled ELF binaries)

The compiler builds with **0 errors** and the full test suite passes **14/14**
(`tests/run.sh`):

| Program | Feature | Result |
|---|---|---|
| hello | `Console.WriteLine` string + int, prints "Hello from Sable!" / "42" | ✓ |
| m1 | `Main()` + exit code | 42 ✓ |
| m3 | `Main(string[] args)` — argv capture | 5 ✓ |
| m4 | classes, instance methods, fields, ctor, `b.V = 41`, `b.Get()` | 42 ✓ |
| m5 | `string.Length` (property → Sys.StrLen intrinsic) | 3 ✓ |
| m9 | array create/store/load roundtrip | 88 ✓ |
| m10 | `string.CharAt(i)` | 101 ✓ |
| m11 | computed-value element stores | 133 ✓ |
| m12 | inline UTF-8 encode loop + `Sys.WriteStdout` → prints "AB" | 131 ✓ |
| m16 | char[] passed to a user static method, stores through the param | 131 ✓ |
| m17 | 6-arg static call + paren-ternary string concat + Dictionary put/get | 102 ✓ |
| m18 | try/catch: Dictionary.Get miss → KeyNotFoundException → caught | 33 ✓ |
| m19 | same as m17 (kept as the combination regression) | 102 ✓ |
| m20 | virtual dispatch (Dog/Cat override) + foreach over Animal[] | 71 ✓ |

The stdlib (Core + Collections, ~1200 lines of Sable) compiles cleanly, and the
whole 4-pass analyzer (binding, overload resolution incl. most-derived
tiebreak, definite assignment with proper loop scoping, enum synthesis,
interface checks, boxing/concat lowering) runs over it.

The earlier "ONE remaining blocking bug" (reference params broken through user
static methods, m16 = 0) is **fixed** — see below.

## Fixed this session (all verified by tests)

1. **Prologue clobbered live arg registers** (m16's root cause): the
   stack-trace push ran BEFORE the parameter spill and destroyed rcx/rdx —
   live arg registers for methods with >= 3 parameters. Spill now happens
   first. (CodeGen.cs `MethodPrologue`.)
2. **`TryStmt` always-exits logic was inverted** for finally-less try/catch —
   every `try { … } catch { … }` method failed "not all code paths return a
   value". (Analyzer3.cs `StmtAlwaysExits`.)
3. **`ReturnViaFinally`/`BreakViaFinally` jumped through a null FinEntry** when
   the innermost try had no finally (ICE: patch with null target), and popped
   a handler that the runtime dispatch had already popped inside catch
   bodies. Both now track handler liveness (`TryCtx.Active`), pop only live
   handlers and fall back to the plain epilogue/jump. (CodeGen3.cs.)
4. **`rt_throw_sable` stored a clobbered RAX into `d_exc`**: the debug-marker
   syscalls ran BEFORE the exception was saved, so every catch received a
   garbage exception object (rt_isinstance crashed on ptr=1). The exception is
   saved first and reloaded after the syscalls. (ImageBuilder2.cs.)
5. **`EvalNew` pushed the new object ON TOP of the ctor args** — `RestoreArgs`
   popped the object into the first-arg register; `new Exception("boom")`
   threw the string "boom" as the exception. Object now lives in a frame slot.
   Same bug fixed in `CompileEnumSinit` (enum constants with ctor args).
   (CodeGen2.cs / CodeGen.cs.)
6. **Synthesized Object virtuals got wrong vtable slots** (3/4/5 instead of
   0/1/2): the slot pass reassigned their explicit slots via `VtSlots++`, so
   any object-typed receiver call (`a.Equals(b)` in Dictionary.KeyEq)
   dispatched through vtable+0x28 — past the 3-slot vtable. Builtin methods
   are now skipped. (Analyzer.cs `CheckOverridesAndSlots`.)
7. **`string -> object` was not assignable** (ConvScore returned 0 — TObject is
   a PrimType, so the prim-prim numeric branch rejected it before the
   prim-to-object branch), while call-arg coercion silently BOXED strings
   into 16-byte box objects. Dictionary keys boxed per call site → keys never
   found. string/object are now ref upcasts end to end: ConvScore scores 1,
   `Coerce` is identity, `??` and `(String)obj` casts no longer box.
   (Analyzer2.cs `ConvScore`, Analyzer3.cs `Coerce`, Analyzer4.cs `??`/cast
   binding, CodeGen2.cs `EvalCast`.)
8. **Virtual/iface dispatch never set RDI = receiver** — callees expect `this`
   in RDI (the non-virtual path did `mov rdi, rcx`; the virtual path didn't),
   so every virtual call ran with a garbage `this` (GetHashCode hashing a
   zeroed heap object; hangs, wrong results, crashes). Fixed in
   `EmitArgsWithReceiver`, `EmitIfaceDispatch` and foreach's GetEnumerator.
9. **Shared-object writer declared 4 program headers but emitted 5** — the
   PT_DYNAMIC segment landed outside the table, so dlopen rejected the .so
   ("no dynamic section"). phnum is now 5 for shared and 4 for executables
   (GNU_STACK was previously declared away too). (ElfWriter.cs.)
10. **Duplicate class names crashed BindHierarchy** with an NRE instead of the
    recorded error; null-Sym classes are now skipped. (Analyzer.cs.)

Known remaining (follow-up list, unchanged):
1. PE writer: emit + validate a Windows .exe/.dll from the same samples —
   PE32+ x64 builds and validates structurally (file/python check); runtime
   validation on Windows still pending.
2. **.so runtime init ABI**: after the PT_DYNAMIC fix dlopen succeeds, but
   calling an exported function segfaults — the runtime `__init` (heap setup,
   trace table) is wired for the process-startup path; it needs a dlopen-safe
   init (no argv assumptions) and per-call readiness. Debug dumps
   (`SABLE_DEBUG_VT=1`, `SABLE_DEBUG_AST=1`) were added to the analyzer to
   support that work.
3. docs/ (LANGUAGE.md, ARCHITECTURE.md), samples/.

## Multi-architecture status (added this session)

- **Plumbing**: `--arch x64|arm64|x86|arm32`; `Arch`/`Abi` tables (per-arch
  argument registers, pointer width, ELF e_machine, PE machine); the `IEmitter`
  interface all backends implement; patch kinds extended with `Abs32`,
  `Rel28`/`Rel19`/`AbsMovz` (A64 word-relative branches and movz/movk address
  chains). The x86-64 encoder was untouched by the refactor (still byte-for-byte
  identical) and the test suite stayed green through it.
- **AArch64 backend**: encoder, codegen branches (prologue/epilogue, arg
  passing via x0-x7, div/mod via sdiv+msub, fmov-based double handling, FP
  compare via fcmp+VS instead of the x86 parity flag), runtime syscall branches
  (mmap/exit_group/write/clock_gettime via `svc #0`), zero-fill loop replacing
  `rep stosb`, ELF64 writer emitting `EM_AARCH64`. All 15 test cases build as
  valid `aarch64` ELF binaries; `scripts/a64_decode.py` decodes 99.9%+ of the
  .text stream (the remainder is decoder coverage). NOT executed on hardware —
  the sandbox has no ARM hardware or qemu. Known limit: A64 frame size ≤ 4095
  bytes (`sub sp, #imm12`); PE for ARM64 not wired.
- **i386 backend**: encoder, cdecl ABI, `int 0x80` syscall layout, ELF32 writer
  implemented. **64-bit value arithmetic is not implemented** — `long`/`double`
  need a memory-backed value model that the embedded stdlib requires — so
  `--arch x86` fails early with an explanatory message instead of emitting
  wrong code. Design sketch in ARCHITECTURE.md §4.
- **ARM32**: plumbing ready, encoder planned — fails early with the same style
  of message.
- While wiring this, two more latent x86-64 bugs were found and fixed: instance
  calls with >= 3 arguments had the receiver clobbering argument 2 (and the
  6-argument receiver/stack-arg ordering was inverted), and the A64 alignment
  assertion caught a brace-less `else` bug in the ported FP-compare path.

## Key debugging tools built this session

- `sablec build X.sable -o out --trace-init` — init-phase + write-path markers.
- `out.map` (code/data symbol offsets) and `out.patches` (patch records) land
  next to every binary.
- `scripts/verify_patches.py <bin> <bin.patches> <bin.map>` — verifies every
  recorded patch's encoded rel32/abs64 actually resolves to its target
  (4773–4791 patches, 0 bad on the probe programs).
- `scripts/parse_core.py core map binary` — parses ELF cores: RIP/regs, RBP
  frame walk, RIP→symbol mapping.
- `SABLE_DEBUG_VT=1` — dump every method's vtable slot; `SABLE_DEBUG_AST=1` —
  dump per-method statement counts.

## Fixed in earlier sessions (for the record)

- Parser: constructors `Ctor(...)`; `get`/`set` accessor tokens; `value` as an
  identifier; optional `;` after block-bodied properties; empty string
  literals; array-type var-decl lookahead (`string[] r = ...`).
- Analyzer: static-type target binding (`Str.OfInt`, `long.MinValue`, `Sys.*`)
  — BindMember binds the target name before the static path; primitive
  companions mutate MemberExpr in place (PrimConst payload); overload dedup +
  most-derived tiebreak; for-init scoping (PushScope/PopScope); class↔`string`
  type equivalence; accessor bodies type-checked via a shimmed decl; interface
  accessor slots; interface implementation checks.
- Runtime: base-first instance layout (derived classes previously overlapped
  base fields — the big corruption); `this` spilled in instance prologues;
  extern methods get epilogues; `Sys.TypeName` intrinsic; method-name table
  for stack traces; argv capture stores `&argv[0]` (char**), `Sys.ArgUnits`
  decodes UTF-8→UTF-16; `Sys.NewString` no longer clobbers its source-object
  register; `EmitWrite` rewritten around `rt_write_packed` (packs the low
  bytes of 16-bit elements; correct fd/buf/len order); the emitter-wide
  **REX.W bug** (64-bit ops on rax–rdi silently 32-bit) fixed across all RR
  helpers, movsxd, Mov32RI, CmpRR/TestRR.
