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

## What WORKS end-to-end (verified by running compiled binaries)

The compiler builds with **0 errors**. Verification matrix (this session):

| Target | How verified | Result |
|---|---|---|
| x64 (native) | `tests/run.sh` — binaries executed directly | **23/23** |
| i386 | `tests/run_sim.py --arch i386` — every case executed under `scripts/i386_sim.py` (in-house i386 user-mode interpreter: ELF32 loader, `int 0x80`, full ModRM/SIB, SSE2 scalar, rep-strings) | **22/22** |
| ARM32 | `tests/run_sim.py --arch arm32` — executed under `scripts/a32_sim.py` (ARMv7-A interpreter; self-test 28/28) | **12/22** |
| ARM64 | assembles to valid ELF64 (`a64_decode.py` coverage); no execution validation (no qemu) | build-only |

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

## Multi-architecture status (updated this session)

- **x64**: reference backend; byte-for-byte identical encoder; 23/23 native.
- **i386 — FULL implementation, execution-verified**: complete 64-bit value
  model (long/double as register pairs lo=reg0/hi=reg2 with the same 8-slot
  memory layout as x64), all-stack cdecl calling convention (receiver = stack
  word 0, caller cleans), adc/sbc wide add/sub, shld/shrd shifts,
  rt_lmul64/rt_udivmod64 runtime helpers with div-by-zero and LONG_MIN/-1
  guards, mmap2-based startup, boxed-value rework, export thunks. The host
  kernel has no IA32 emulation, so the entire suite runs under the in-house
  `scripts/i386_sim.py` (ELF32 loader + int 0x80 + the exact emitted
  instruction subset; simulator self-test 14/14). **22/22 cases pass.**
- **ARM32 — implementation + partial execution-verified**: full ARMv7-A
  (ARM mode) encoder — no sdiv/udiv (classic cores lack them); division runs
  through the new `rt_udivmod32`/`rt_udivmod64` shift-subtract helpers with
  full C# signed-semantics fixups; doubles on VFP d0/d1 (vmov/vadd/vdiv/
  vsqrt/vcmp/vcvt, RZ conversion baked into the opcode); movw/movt absolute
  addressing with AbsA32Movw relocations; AAPCS-compatible kernel syscall
  layer (mmap2, EABI syscall numbers). This session's encoding audit (every
  emitted word checked against capstone + the ARM ARM) found and fixed
  11 hardware-invalid encodings; the in-house `scripts/a32_sim.py`
  (self-test **28/28**) executes the suite: **12/22 pass**, remaining 10
  fail in the boxing/interning/exception support layer (see known-remaining).
- **ARM64**: builds valid ELF64; the rt_alloc zero-fill loop was fixed this
  session (it stored to address 0); still execution-unvalidated.
- **PE writer**: PE32+ x64 only (unchanged).

## Fixed this session — 32-bit backends (all found by simulator execution)

1. **A32 LDR/STR word/byte forms missed bit 26** — every word/byte load/store
   encoded into the data-processing space (`ldr r0,[fp,#8]` assembled as
   `orrs`). (A32Emitter.LdStImm.)
2. **A32 halfword transfers swapped imm4H/imm4L** and used the wrong fixed
   pattern — all i16 accesses were undefined words. (A32Emitter LdStImm/
   LdStReg SZ_H.)
3. **A32 register-shifted-register operand2** encoded `0xF|rm` instead of
   `1<<4|rm` — variable shifts (`long << var`) emitted undefined instructions.
   (A32Emitter.DpRegShiftReg.)
4. **A32 BX/BLX-reg/MUL had cond=EQ (0x0)** — returns and multiplies were
   conditional on Z; the sim masked the condition and hid it. Now AL.
5. **A32 VFP encodings**: VCMP packed Dm at bits 4:1 (compared the wrong
   register), VMOV.F64/VCVT used non-standard words — all re-derived from the
   ARM ARM and verified with capstone; double→int casts now use the RZ
   (truncate) opcode directly instead of relying on an FPSCR store that the
   startup never performed. (A32Emitter Ucomisd/MovsdXmmFromXmm/Cvt*.)
6. **`ImulRRI` dropped the immediate multiplier.**
7. **rt_alloc zero-fill (A32+ARM64) stored the COUNTER to address 0** (the
   x64 `rep stosb` zero-source register was reused as the destination base)
   and looped forever on non-multiple sizes — now walks a scratch pointer
   with a byte tail, and keeps the ORIGINAL pointer for the return value
   (the old loop destroyed it, so callers received bump+size).
8. **Startup mmap ABI wrote SP/-callee-saved regs**: the fd argument went to
   SEMANTIC 4 (= SP on ARM32/ARM64!) and flags to a register with no physical
   alias — on real kernels mmap fails; in-process the SP was set to -1.
   Physical-only registers are now emitted as raw words. (ImageBuilder3.)
9. **Absolute statics were double-addressed**: `Load64Rip/Store64Rip` emitted
   `ldr [ip, ip]` (addr+addr); the runtime "worked" only because every static
   access was consistently wrong. Fixed everywhere, including the chunked
   DispAccess fallback and all `*Idx` with-displacement variants.
10. **Indexed access scale confusion**: callers pass the element BYTE size
    (x64 convention); A32 used it as a shift amount (stride 2^size) and A64's
    S-bit was wrong for 4/8-byte elements. Array/string indexing now matches
    x64 semantics on all three backends.
11. **ARM32 integer division silently did nothing** (fell into the x86 idiv
    path whose emitters are no-ops on A32). New `rt_udivmod32` restoring
    shift-subtract helper + signed divmod wrapper with C# sign semantics
    (quotient sign = XOR, remainder sign = dividend), div-by-zero and
    INT_MIN/-1 guards preserved.
12. **Constant folding wired into general expression codegen** (was limited
    to field initializers/case labels) with the div-by-zero compile-time
    guard; also fixed a latent InvalidCastException in PrimConst handling
    (boxed long vs int). Compile time stays ~180 ms per binary end-to-end.

Known remaining (updated):

1. PE writer runtime validation on Windows still pending; .so dlopen-safe
   init still pending (unchanged).
2. **ARM32: 10/22 suite cases** still fail inside the boxing/string-interning
   and exception-delivery layer (a corrupted return address re-enters
   rt_write_packed with garbage args; the string literal and static data
   themselves are correct). The next step is auditing the ARM32 box/concat
   push/pop balance; everything below that layer (encoding, ABI, memory,
   arithmetic, syscalls) is verified green by the 28/28 simulator self-test
   plus the 12 passing cases.
3. ARM64 remains execution-unvalidated (no qemu; the in-house A64 simulator
   is future work).
4. Async is eager/synchronous (documented); a fiber/green-thread runtime
   could go under the same Task<R> surface later.
5. Effectively-final captures only (Java-style); mutable heap-captured
   closures would need box cells.
6. VSCode extension (explicitly deferred by the requester).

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

## Added this session (language expansion, all verified by the test suite)

New features (each with a regression case in tests/cases/, 23/23 green):

1. **Script mode** — a `.sable` file may start with statements instead of
   type declarations. The parser collects them into `Compilation.TopLevelStmts`
   (Parser.ParseUnitBody/StartsStatement); Program.cs synthesizes
   `class $Script { public static int Main(string[] args) { ... } }` so the
   rest of the pipeline is unchanged. `#!` shebang lines are skipped by the
   lexer. `sablec run script.sable -- args` builds and executes in one step
   (the temp binary is chmod'ed +x now). Return value sets the exit code.
2. **`.sableproj` project files** (SableProj.cs) — csproj-flavoured XML with
   a hand-rolled scanner (no System.Xml dependency): PropertyGroup
   (AssemblyName/OutputType/TargetArch/TargetOs/HeapMb/MainClass) + ItemGroup
   `<Compile Include="glob"/>` with `*`/`**` globs resolved relative to the
   project. `sablec build/run app.sableproj` expands it; CLI flags override.
3. **async / await** — `System.Task` / `Task<R>` added to the stdlib;
   `async Task<R> M()` bodies return R and the analyzer auto-wraps each
   `return` in `new Task<R>(value)` (Analyzer3 ReturnStmt); `await expr`
   lowers to a `GetResult()` call so codegen needs nothing new
   (AnalyzerLambdas.BindAwaitImpl). `async Task` acts as a plain void method
   (documented, eager/synchronous v1 model). `IsAsync` flows through generic
   method instantiation.
4. The earlier feature set was verified end-to-end and hardened (see "Fixed
   this session" below): struct, switch (int + string), ref/out, generics,
   lambdas/closures, namespaces + multi-file `using`.

Fixed this session (bugs found while wiring the new features):

1. **argv decoded to all-zero strings** — EmitArgUnits saved the SCAN loop's
   walked pointer (already at the NUL terminator) for the fill loop, so the
   char[] was allocated with the right length but never written. The BASE
   arg pointer is now pushed instead. (CodeGen3.cs EmitArgUnits.)
2. **args[] included the program name** — C# semantics: Linux startup now
   stores argclen = argc-1 and argvptr = &argv[1] (with an argc==0 guard);
   Windows subtracts one after CommandLineToArgvW. (ImageBuilder3.cs.)
3. **`class Task<R> : Task` did not parse** — the parser read the base list
   BEFORE the type parameters; order swapped. Generic templates may now
   declare a plain-class base and clones resolve it (CloneClassDecl).
4. **ClassSymbol.Namespace was never set** — every class looked like it was
   in the global namespace, so `using Lib;` lost to registration order when
   two namespaces declared the same simple name. Ambiguity resolution
   (exact ns -> usings -> global) now works as documented.
5. **Nested generics `Func<int, Func<int>>` failed to parse** — the closing
   '>' of an inner type-arg list was rejected by the follow-set; '>' / '>>' /
   '>>>' are now accepted closers (the token stream already splits shifts).
6. **Statement-lambda bodies ICEd ("temp slot missing")** — the lambda's own
   local variables were collected as captures of the enclosing method.
   Captures are now restricted to locals visible in the enclosing frame.
7. **Lambda parameter shadowing was broken** — locals were resolved with
   FirstOrDefault (outermost-first), so an inner lambda's parameter with the
   same name as an outer local silently bound to the outer one (and its
   synthetic capture rewrite then produced bogus 'this' errors). Local
   lookup now searches innermost-scope first.
8. **Nested closures (3+ levels) referenced ancestors' frame slots** —
   captures are now transitive: each closure level unions its nested
   lambdas' captures and feeds them through its own fields
   (LambdaExpr.TransitiveFields / ParentLambda / ThisFromParent; EvalLambda
   reads parent fields when the value lives in an ancestor frame).
9. **Bare static calls inside lambdas failed** ('unknown name') — the
   lambda fallback now resolves statics of the user class even when the
   enclosing method is static (lambdaEnclosingStaticClass), and instance
   members still go through the captured this (lambdaEnclosingClass chains
   through closure layers).
10. **sablec run didn't set the executable bit** on the temp binary.

Known remaining (updated):

1. PE writer runtime validation on Windows still pending; .so dlopen-safe
   init still pending (unchanged).
2. i386 64-bit value model and the ARM32 encoder are DONE (see the
   multi-architecture section above); ARM32 runtime parity (boxing/exception
   layer) is the remaining work.
3. Async is eager/synchronous (documented); a fiber/green-thread runtime
   could go under the same Task<R> surface later.
4. Effectively-final captures only (Java-style); mutable heap-captured
   closures would need box cells.
5. VSCode extension (explicitly deferred by the requester).

