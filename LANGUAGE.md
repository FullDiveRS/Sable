# The Sable Language — Reference (v1)

Sable is a C#-flavored, memory-safe systems language with Java-style enums.
This reference describes the language as implemented by `sablec` v1 — every
section reflects real, working behavior, not aspirations.

## 1. Lexical structure

- **Comments**: `// line` and `/* block */`.
- **Identifiers**: letters, digits, `_`, starting with a letter or `_`. Case-sensitive.
- **Keywords**: `class interface enum new this base null true false if else while do
  for foreach in switch case default return break continue throw try catch finally
  public private static virtual override abstract sealed readonly const extern partial
  var is as value`.
- **Numeric literals**: `42`, `0x2A` (hex), `3.14`, `1e9`. Integer literals that fit
  in 32 bits are `int`; larger ones are `long`; those with a dot or exponent are `double`.
- **String literals**: `"text\n"` with the usual escapes (`\n \t \" \\`). Adjacent
  literals are not concatenated — use `+`.
- **Character literals**: `'A'`, `'\n'` — type `char` (16-bit UTF-16 code unit).

## 2. Types

| Type | Size | Meaning |
|---|---|---|
| `int` | 32-bit | signed integer |
| `long` | 64-bit | signed integer |
| `bool` | 8-bit | `true` / `false` |
| `char` | 16-bit | UTF-16 code unit |
| `double` | 64-bit | IEEE-754 binary64 |
| `string` | reference | immutable UTF-16 string (the builtin alias of the `String` class) |
| `object` | reference | the root of every class hierarchy (`Object`) |
| `T[]` | reference | array of `T`, 0-based, bounds-checked |
| `C` | reference | any user-defined class / enum / interface |

Reference types are nullable; value types never are. `null` is assignable to any
reference type. Assignment between a primitive and `object` boxes/unboxes the
value automatically (`object o = 5; int v = (int)o;`). `string` → `object` is an
upcast, never a box.

## 3. Variables

```
int x = 10;
var name = "Ada";              // type inferred from the initializer
string a, b;                   // multiple declarators
long big = 0x1_0000;           // (no digit separators — 0x10000)
```

Definite assignment is enforced: every local must be provably assigned before use.
`for`/`while`/`do` bodies, `try`/`catch` blocks and switch sections each get their
own scope — two consecutive `for (int i = 0; ...)` loops are fine.

Constants: `const int Max = 100;` — must be compile-time constant expressions
(arithmetic, comparisons, `+` on string literals).

## 4. Operators

Precedence, high → low:

1. `()` `[]` `.` `++` `--` (postfix)
2. `++` `--` (prefix) `-` (negate) `!` `~`
3. `(T)` casts
4. `*` `/` `%`
5. `+` `-` (string `+` concatenates)
6. `<<` `>>` `>>>`
7. `<` `<=` `>` `>=`
8. `==` `!=`
9. `&` `^` `|`
10. `&&` `||`
11. `?:` (ternary)
12. `=` `+=` `-=` `*=` `/=` `%=` (compound assignment)
13. `??` (null-coalescing)

- `/` and `%` on integers truncate toward zero; dividing by zero throws
  `DivideByZeroException`. Integer division overflow (`int.MinValue / -1`) is
  guarded and returns the saturated result.
- `==` on reference types compares references; `string` `==` compares content.
  (Note: `object`-typed operands use reference equality — cast first or use
  `.Equals`.)
- `&&`/`||` short-circuit.
- `is` / `as`: type tests and checked downcasts. `(T)` casts are checked at
  runtime and throw `InvalidCastException`.

## 5. Statements

```
if (cond) { } else if (cond) { } else { }
while (cond) { }
do { } while (cond);
for (int i = 0; i < n; i++) { }
foreach (T x in collection) { }        // arrays, strings, IEnumerable
switch (value) { case 1: ... break; default: ... }
try { } catch (ExceptionType e) { } finally { }
throw new MyError("...");
throw;                                  // rethrow inside catch
return expr;
break; continue;
```

- `switch` works on `int`, `string` (content comparison) and enum values;
  sections fall through only if empty, `break` exits.
- `finally` runs on normal completion, exception propagation and `return`.
- Exceptions propagate up the call stack via a software handler stack; an
  uncaught exception prints the message and stack trace to stderr and exits
  with code 1.

## 6. Classes

```
public class Animal
{
    public string Name;                       // field
    private int age;                          // private field
    public const int Legs = 4;                // constant

    public Animal(string name) { Name = name; }
    public Animal() : this("unnamed") { }     // ctor chaining
    public Animal(string name, int age) : base(name) { ... }   // base ctor

    public virtual string Speak() { return "..."; }
    public override string ToString() { return Name; }
    public abstract void Feed();              // class must then be abstract
    public sealed override string Speak() { ... }   // no further overriding
}
```

- **Members**: fields, constructors, methods, properties, indexers, operator
  overloads, nested constants. Overload resolution prefers the most-derived
  candidate.
- **Visibility**: `public` / `private`. Members are private by default.
- **`this`** and **`base`** work as expected; `base.M()` calls the base
  implementation.
- **Properties**:

```
public int Count { get; set; }                    // auto-property
public int Age { get { return age; } set { age = value; } }   // full accessor
public string Label => Name + "!";                // expression-bodied
```

- **Indexers**: `public T this[int i] { get { ... } set { ... } }` — enables
  `obj[i]`.
- **Operator overloading**: `public static int operator +(Vec a, Vec b) { ... }`
  for `+ - * / == != < <= > >=`.
- **Inheritance**: single inheritance, `class Dog : Animal`. Every class without
  an explicit base derives from `Object`. `virtual` / `override` / `abstract` /
  `sealed` as in C#. `Object` provides virtual `ToString()`, `Equals(object)`,
  `GetHashCode()` — override any of them; they dispatch correctly through
  `object`-typed receivers (this is what makes `Dictionary` work).

## 7. Interfaces

```
public interface IEnumerable { IEnumerator GetEnumerator(); }
public class List : IEnumerable
{
    public IEnumerator GetEnumerator() { ... }
}
```

Interfaces have method and property signatures (no default bodies). Classes
implement them implicitly by declaring matching public members; assignments to
interface types are checked and dispatch via an interface table.

## 8. Enums (Java-style)

```
public enum Color
{
    Red(255, 0, 0),
    Green(0, 255, 0),
    Blue(0, 0, 255),
    Custom(1, 2, 3) { public string Tag() { return "c"; } };

    private int r, g, b;
    private Color(int r, int g, int b) { this.r = r; this.g = g; this.b = b; }
    public virtual string Tag() { return "plain"; }
}
```

- Constructors, fields, methods and per-constant bodies are supported; a
  per-constant body overrides a `virtual` method for that constant only.
- Built-ins: `Color.values()`, `Color.valueOf("Red")` (throws
  `ArgumentException` on a miss), `c.name()`, `c.ordinal()`, `c.compareTo(other)`.
- Enums are reference types; `==` compares identity (singletons).

## 9. Statics

```
public static class Math
{
    public static int Abs(int x) { return x < 0 ? -x : x; }
    public static readonly int Version = 3;
}
Math.Abs(-5);
```

Static fields, methods, constructors and constants; static classes cannot be
instantiated. Enum constant singletons are built by a synthetic static
initializer at startup.

## 10. Strings

- Immutable; `+` concatenates (any operand type is converted — numbers via the
  `Str` helpers, objects via `ToString()`).
- Interpolated strings: `$"x = {x}, name = {name}"`.
- Members: `Length`, `CharAt(i)`, `Substring`, `IndexOf`, `LastIndexOf`,
  `Contains`, `StartsWith`, `EndsWith`, `Replace`, `CompareTo`, `Equals`,
  `GetHashCode`, `ToString`. Static: `String.Join`, `String.IsNullOrEmpty`,
  `String.Compare`.
- `string` ↔ `char[]` conversions via `Sys.NewString` / manual loops; every
  access is bounds-checked.

## 11. Arrays

```
int[] a = new int[10];
int[] b = new int[] { 1, 2, 3 };
int[] c = { 4, 5, 6 };
string[][] grid = new string[3][];
```

Bounds-checked — out-of-range access throws `IndexOutOfRangeException`. Arrays
are reference types; `foreach` iterates their values.

## 12. Boxing

Assigning a primitive to `object` (or a parameter / return of type `object`)
boxes it into a heap object; `(int)obj` unboxes with a runtime type check
(`InvalidCastException` on a mismatch). This is how `Dictionary` stores values:
`d.Put("k", 5); int v = (int)d.Get("k");`

## 13. The standard library (always embedded)

- `Sys` — the only escape hatch into the runtime: `WriteStdout`, `Exit`,
  `Millis`, `Sqrt`, `Floor`, `Ceil`, `StrLen`, `StrChar`, `NewString`,
  `ArgCount`, `ArgUnits`, `TypeName`, `TraceAt`, `TraceDepth`. All methods are
  compiler intrinsics; they cannot be used to forge pointers.
- `Console` — `WriteLine`, `Write`, `ErrorLine` (strings, numbers, objects).
- `String`, `Str` (OfInt/OfLong/OfDouble/OfBool/OfChar), `Math`, `StringBuilder`.
- `Exception` and its hierarchy: `NullReferenceException`,
  `IndexOutOfRangeException`, `InvalidCastException`, `DivideByZeroException`,
  `OutOfMemoryException`, `StackOverflowException`, `OverflowException`,
  `ArgumentException`, `KeyNotFoundException`.
- `Collections`: `List`, `IntList`, `Dictionary`, `HashSet`, `Stack`, `Queue`,
  `IEnumerable`/`IEnumerator`.
- `System.Func<R>`, `Func<A,R>`, `Func<A,B,R>`, `Action`, `Action<A>`,
  `Action<A,B>` — delegate types for lambdas (call with `.Invoke(...)`).
- `System.Task`, `Task<R>` — the result type of `async` methods (§18).

## 14. Memory model

- **Arena heap**: a bump allocator over a large reserved region (default 1024
  MB, `--heap-mb` to tune). No garbage collector — objects live for the process
  lifetime. Exhaustion throws `OutOfMemoryException`.
- **Safety**: array bounds checks, null-dereference checks on every member
  access, checked casts, checked unboxes, definite assignment, and no pointer
  arithmetic in the source language. There is no `unsafe`.

## 15. Structs

```
struct Point
{
    public int X;
    public int Y;
    public int Sum() { return X + Y; }
}
```

- Value types with by-value copy semantics (assignment and argument passing
  copy the whole struct; a struct local occupies one frame slot per 8 bytes).
- No inheritance, no base type, no interface implementation in v1. Methods,
  constructors and properties are allowed; fields are laid out inline.
- Structs cannot be captured by lambdas yet (the compiler reports an error).
- `struct S?`/nullable structs are not supported; use a class for that.

## 16. Generics (monomorphized)

```
class Stack<T>
{
    T[] items = new T[16];
    int n;
    public void Push(T v) { items[n] = v; n = n + 1; }
    public T Pop() { n = n - 1; return items[n]; }
}
class Pair<K, V> { public K Key; public V Val; }
class Task<R> : Task { ... }              // generic base classes are allowed

static T First<T>(T a, T b) { return a; } // generic methods (static only)
```

- Every distinct `Stack<int>` used in a program becomes one cloned class
  (`Stack$int`) whose member types are substituted and whose body is bound
  fresh — the template itself is never emitted. Instantiations discovered
  while binding are queued and type-checked after the main pass.
- Type arguments are inferred for generic method calls (`First(1, 2)`).
- No constraints (`where T : ...`), no generic interfaces or enums, no
  generic instance methods. Recursive instantiation is depth-limited.

## 17. Lambdas and closures

```
using System;
Func<int, int> square = (n) => n * n;
Func<int, int, int> add = (x, y) => { int t = x + y; return t; };
Action<int> log = (v) => Console.WriteLine($"{v}");
int base2 = 10;
Func<int, int> plusBase = (n) => n + base2;     // captures `base2`
```

- A lambda's target delegate type must be explicit (a variable, parameter or
  return type of type `System.Func<...>` / `System.Action<...>`); the return
  type may also flow through a nested lambda (`Func<int, Func<int>>`).
- The compiler synthesizes a closure class deriving from the delegate; each
  captured local becomes a closure field copied at lambda creation.
- Captured locals must be **effectively final** — assign them before the
  lambda, never after (assignment inside the lambda body is an error).
- `this` is captured automatically when the body uses instance members;
  nested lambdas chain captures transitively (inner closures read values
  through the outer closure's fields).
- Struct values cannot be captured yet.

## 18. async / await (Task<R>)

```
using System;
static async Task<int> Fetch() { return 42; }
static async Task<int> Outer()
{
    int v = await Fetch();        // unwraps Task<int> -> int
    return v * 2;
}
```

- `async` methods declare `System.Task<R>` (or plain `Task`, which behaves as
  a void method). Inside the body you `return` the R value; the compiler wraps
  each `return` in a `new Task<R>(...)` automatically.
- `await expr` requires a `Task<R>` value and evaluates to `R`.
- **v1 execution model: tasks are eager and synchronous.** Calling an async
  method runs its body to completion and returns the completed task; there is
  no thread pool or scheduler yet. The syntax, types and composability are
  stable — a future runtime can add real concurrency without changing user
  code.
- `await` is only valid inside `async` methods (top-level script statements
  are not async in v1).

## 19. Namespaces, multi-file programs, project files

```
namespace Demo {
  class Util { public static int Six() { return 6; } }
}
using Demo;                    // file-level import; `using System;` too
namespace A.B { }              // nested names merge: A.B.Class
namespace A.B;                 // file-scoped form also accepted
```

- A bare name resolves in order: the current namespace, namespaces named by
  this file's `using` directives, then the global namespace. Dotted names
  (`Demo.Util`) always resolve exactly.
- Programs may span any number of files: `sablec build a.sable b.sable -o out`.
  Top-level statements (script mode) may appear in one file only.
- `.sableproj` (csproj-flavoured XML): `<PropertyGroup>` properties
  `AssemblyName`, `OutputType` (`Exe`/`Library`), `TargetArch`, `TargetOs`,
  `HeapMb`, `MainClass`; `<ItemGroup>` entries `<Compile Include="glob" />`
  with `*` (within a segment) and `**` (across directories) globs resolved
  relative to the project file. CLI flags override project properties.

## 20. Script mode

- A `.sable` file may start with STATEMENTS instead of type declarations
  (after `using` directives). `sablec run script.sable -- args` compiles and
  executes it in one step; a `#!/usr/bin/env sablec` shebang line is ignored
  by the lexer.
- The statements become the body of a synthesized `Main(string[] args)`:
  `args` is available, `return expr;` sets the exit code, falling off the end
  returns 0. Class declarations may follow the statements.
- Top-level statements are allowed in exactly one file per program.

## 21. Known v1 limitations

- Arguments of a call are evaluated right-to-left for stack arguments
  (left-to-right for register arguments); avoid side-effecting argument
  expressions if the order matters.
- `switch` ranges (`case 1..5:`) are not supported; `switch` sections do not
  fall through (C# style).
- No generic constraints (`where`), no generic interfaces/enums, no generic
  instance methods, no variadic generics.
- Captured locals are effectively-final only (no heap-captured mutable
  closures); structs cannot be captured.
- async/await is eager/synchronous (see §18); no async lambdas yet, and
  `await` cannot be used at the top level of a script.
- The `i386` backend cannot yet run programs using `long`/`double` (no
  memory-backed 64-bit value model); `arm32` is not implemented.
