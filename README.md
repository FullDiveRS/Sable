# Sable — a memory-safe systems language with a from-scratch native compiler

Sable is a C#-flavored, memory-safe programming language with **Java-style enums**
(constructors, methods, per-constant bodies, `values()`/`valueOf()`/`name()`/`ordinal()`).
Its compiler is written in **pure C# (no Roslyn, no NuGet packages)** and emits
**raw machine code** — every instruction byte is produced by hand-written
encoders for:

- **x86-64** — Linux ELF + Windows PE32+ (.exe / .dll)
- **AArch64 (ARM64)** — Linux ELF64 (encoder + codegen + runtime complete;
  statically verified, not yet executed on hardware — see below)
- **i386 (x86 32-bit)** — FULL implementation; the entire test suite executes
  under the in-house i386 interpreter: **22/22 pass**
- **ARM32** — full ARMv7-A encoder + runtime; suite executes under the
  in-house ARMv7 interpreter: **12/22 pass** (boxing/exception layer pending)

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

Or as a **script** — no class, no Main, run it directly (shebang supported):

```csharp
#!/usr/bin/env sablec
using System;
int total = 0;
for (int i = 1; i <= 10; i++) total += i;
Console.WriteLine($"sum {total}");
return total == 55 ? 0 : 1;
```

Classes with inheritance / virtual-override / abstract / sealed, interfaces,
Java-style enums with per-constant bodies, structs, statics, auto & full
properties, indexers, operator overloading, `switch` statements (int and
string subjects), `ref`/`out` parameters, generics (monomorphized: classes,
methods, generic bases like `Task<R> : Task`), lambdas & closures with
capture checking (`System.Func<>` / `System.Action<>`), `async` / `await`
with `System.Task<R>`, namespaces + multi-file `using`, `foreach` over
arrays/strings/IEnumerable, string interpolation,
`try`/`catch`/`finally`/`throw;`, boxing/unboxing, and a standard library
written **in Sable itself** (`List`, `Dictionary`, `HashSet`, `Stack`, `Queue`,
`String`, `StringBuilder`, `Console`, `Math`, `Task`, the `Exception`
hierarchy). The full reference is in [LANGUAGE.md](LANGUAGE.md).

Multi-file programs just list the files; `using Demo;` imports a namespace.
For anything beyond a handful of files, use a **`.sableproj`** project file:

```xml
<Project Sable="1.0">
  <PropertyGroup>
    <AssemblyName>myapp</AssemblyName>
    <TargetArch>x64</TargetArch>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="src/**/*.sable" />
  </ItemGroup>
</Project>
```
```bash
sablec build myapp.sableproj -o myapp     # globs expand relative to the project
sablec run   myapp.sableproj -- args...   # build + execute in one step
```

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
dotnet run --no-build -- build program.sable -o program32 --arch x86    # i386 ELF (verified in-simulator)
dotnet run --no-build -- build program.sable -o programa32 --arch arm32 # ARMv7 ELF (verified in-simulator)

# compile to a Windows PE executable / DLL (x86-64):
dotnet run --no-build -- build program.sable -o program.exe
dotnet run --no-build -- build lib.sable --dll -o lib.dll

# Linux shared object:
dotnet run --no-build -- build lib.sable --dll -o lib.so --export MyClass

# script mode — statements at the top level, compiled + executed in one step:
dotnet run --no-build -- run script.sable -- arg1 arg2

# project files:
dotnet run --no-build -- build app.sableproj -o app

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
it, runs it and compares the exit code. The 23 checks cover the core pipeline
(exit codes, argv, classes & fields, properties, arrays, string operations,
inline UTF-8 encoding, reference params, concatenation edge cases,
`try`/`catch`, 6-argument calls, virtual dispatch) plus the newer features:
script mode (`s1`), `switch` on int and string (`s2`), structs (`s3`),
`ref`/`out` (`s4`), generic classes + generic methods (`s5`), lambdas with
nested closures and statement bodies (`s6`), `async`/`await` with `Task<R>`
(`s7`), and a `.sableproj` multi-file project with globs and two namespaces
(`cases/proj/`).

## Multi-arch status at a glance

| Target | Encoder | CodeGen | Runtime | Binary format | Verification |
|---|---|---|---|---|---|
| x86-64 | ✔ | ✔ | ✔ | ELF64 + PE32+ | **executed: 23/23 tests** |
| i386 | ✔ | ✔ | ✔ | ELF32 | **executed in-simulator: 22/22 tests** |
| ARM32 | ✔ | ✔ | ✔ | ELF32 | executed in-simulator: 12/22 (boxing/exception layer pending) |
| AArch64 | ✔ | ✔ | ✔ | ELF64 | static decode sweep 99.9%; not executed on hardware |

The honest details — including what "statically verified" means and the
remaining ARM32 runtime work — are in [ARCHITECTURE.md §4](ARCHITECTURE.md)
and [STATUS.md](STATUS.md).
No claims beyond what is tested: the i386/ARM32 binaries are executed by the
project's own instruction interpreters (`scripts/i386_sim.py`,
`scripts/a32_sim.py`), not on real hardware.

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
