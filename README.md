## this project was made by GLM 5.3 FLASH, you may use it, study it or fork it as long as it retains the MIT license

# Sable — a memory-safe systems language with a from-scratch native compiler

Sable is a C#-flavored, memory-safe programming language with **Java-style enums**
(constructors, methods, per-constant bodies, `values()`/`valueOf()`/`name()`/`ordinal()`).
Its compiler is written in **pure C# (no Roslyn, no NuGet packages)** and emits
**raw machine code** — every instruction byte is produced by hand-written
encoders for:

- **x86-64** — Linux ELF + Windows PE32+ (.exe / .dll)
- **AArch64 (ARM64)** — Linux ELF64 (encoder + codegen + runtime complete;
  statically verified, not yet executed on hardware — see below)
- **i386 (x86 32-bit)** — ELF32 (encoder, ABI, runtime syscall layout and
  writer in place; 64-bit value arithmetic pending — see below)
- **ARM32** — plumbing ready, encoder planned

Target the output with `--arch x64 | x86 | arm64 | arm32`.

Binary formats: **Windows PE** `.exe`/`.dll` (imports via kernel32, exports via
an export table), **Linux ELF** executables (static, syscalls only) and `.so`
shared objects (dlopen/ctypes-loadable).

Memory safety comes from an **arena heap** (bump allocator, no GC), bounds-checked
arrays, null checks, checked casts, definite-assignment analysis and no pointer
arithmetic in the source language.

## Language in one minute

```csharp
public class Program
{
    public static int Main()
    {
        Console.WriteLine($"hello from sable, {1 + 1}");
        var d = new Dictionary();
        d.Put("k", 5);
        try   { int v = (int)d.Get("k"); return v; }
        catch (KeyNotFoundException e) { return 1; }
    }
}
```

Classes with inheritance / virtual-override / abstract / sealed, interfaces,
Java-style enums with per-constant bodies, statics, auto & full properties,
indexers, operator overloading, `foreach` over arrays/strings/IEnumerable,
string interpolation, `try`/`catch`/`finally`/`throw;`, boxing/unboxing, and a
standard library written **in Sable itself** (`List`, `Dictionary`, `HashSet`,
`Stack`, `Queue`, `String`, `StringBuilder`, `Console`, `Math`, the `Exception`
hierarchy). The full reference is in [LANGUAGE.md](LANGUAGE.md).

## Repository layout

```
compiler/          sablec — the compiler (C# .NET 8 console app, zero dependencies)
  src/             Arch.cs (multi-arch tables, IEmitter), Emitter.cs (x86-64),
                   X86Emitter.cs, A64Emitter.cs, Lexer, Parser, AST,
                   Analyzer (4 passes), CodeGen (arch-agnostic),
                   ImageBuilder (object model / runtime / startup),
                   ElfWriter (ELF64+ELF32), PeWriter (PE32+)
stdlib/            The Sable standard library, written in Sable
  Core.sable       Sys intrinsics, Exception hierarchy, String, Str, Console, Math,
                   StringBuilder, IEnumerable/IEnumerator, runtime helpers
  Collections.sable List, IntList, Dictionary, HashSet, Stack, Queue
tests/             Test suite: cases/*.sable + run.sh (expect-code harness)
scripts/           verify_patches.py, a64_decode.py, parse_core.py (debug tooling)
docs/              LANGUAGE.md, ARCHITECTURE.md
STATUS.md          precise current state of every pipeline stage
```

## Build & run the compiler

Requires the .NET 8 SDK (tested with 8.0.x):

```bash
cd compiler
dotnet build

# compile a Sable program to a native Linux ELF executable (x86-64 default), then run it:
dotnet run --no-build -- build program.sable -o program
./program

# other architectures:
dotnet run --no-build -- build program.sable -o program64 --arch arm64   # AArch64 ELF
# (x86/arm32 currently stop with an explanatory status message — see ARCHITECTURE.md §4)

# compile to a Windows PE executable / DLL (x86-64):
dotnet run --no-build -- build program.sable -o program.exe
dotnet run --no-build -- build lib.sable --dll -o lib.dll

# Linux shared object:
dotnet run --no-build -- build lib.sable --dll -o lib.so --export MyClass

# other flags: --os win|linux, --heap-mb N, --main Class, --export Class, --trace-init
```

The Sable standard library is **embedded inside the compiler binary** — `sablec`
is fully self-contained. `sablec run program.sable` compiles to a temp file and
executes it in one step.

## Test suite

```bash
cd compiler && dotnet build
cd .. && SABLEC=compiler/bin/Debug/net8.0/sablec bash tests/run.sh
```

Each case in `tests/cases/` carries a `// expect N` marker; the harness builds
it, runs it and compares the exit code. The 15 cases cover the core pipeline:
exit codes, argv, classes & fields, properties, arrays, string operations,
inline UTF-8 encoding, reference params into static methods, string
concatenation edge cases, `try`/`catch` around dictionary misses, 6-argument
calls (register + stack), and virtual dispatch through base-class arrays.

## Multi-arch status at a glance

| Target | Encoder | CodeGen | Runtime | Binary format | Verification |
|---|---|---|---|---|---|
| x86-64 | ✔ | ✔ | ✔ | ELF64 + PE32+ | **executed: 15/15 tests** |
| AArch64 | ✔ | ✔ | ✔ | ELF64 | static decode sweep 99.9%; not executed on hardware |
| i386 | ✔ | partial | partial | ELF32 | gated: 64-bit value model pending |
| ARM32 | ✖ | ✖ | ✖ | ELF32 | planned |

The honest details — including what "statically verified" means and exactly
what the i386 backend is missing — are in [ARCHITECTURE.md §4](ARCHITECTURE.md).
No claims beyond what is tested: only the x86-64 backend has executed the test
suite on this host.

## Debugging tooling

- `--trace-init` — init-phase markers + `out.map` (symbol offsets) + `out.patches`.
- `scripts/verify_patches.py` — assert every recorded patch resolves to its target.
- `scripts/a64_decode.py` — decode sweep of an AArch64 .text segment.
- `scripts/parse_core.py` — RBP frame walk over a core file with symbol mapping.
- `SABLE_DEBUG_VT=1` / `SABLE_DEBUG_AST=1` — dump vtable slots / AST statement counts.

## Documentation

- [LANGUAGE.md](LANGUAGE.md) — the language reference (types, statements,
  classes, enums, interfaces, strings, arrays, boxing, stdlib, memory model).
- [ARCHITECTURE.md](ARCHITECTURE.md) — the compiler pipeline, runtime design,
  multi-arch design and per-backend status.
- [STATUS.md](STATUS.md) — the precise, current state: which pipeline stages
  are complete, which runtime pieces are done, and the exact list of remaining
  known issues with file/line pointers.

## Design principles

1. **Zero dependencies** — the compiler is plain C#; the binaries it emits are
   static and self-contained.
2. **Safety without a GC** — the arena heap plus runtime checks; the language
   has no way to forge a pointer.
3. **Bytes over abstractions** — machine code is emitted directly; the ELF/PE
   writers are hand-rolled; every claim is verifiable by reading the bytes.
4. **Honest status** — the docs state what is tested versus what is merely
   implemented, and every unfinished path fails loudly instead of silently
   emitting wrong code.
