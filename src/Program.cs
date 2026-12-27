namespace Sablec;

// ---------------------------------------------------------------------------
// sablec driver: parses CLI, runs the pipeline, writes ELF/PE images.
//
//   sablec build <files...> -o out        (ELF on linux, PE on windows)
//   sablec build app.sable -o app.exe     (PE executable)
//   sablec build app.sable --dll -o lib.dll
//   sablec run app.sable -- args...
// ---------------------------------------------------------------------------

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0) { Usage(); return 2; }
            string cmd = args[0].ToLowerInvariant();
            switch (cmd)
            {
                case "build": return CmdBuild(args.Skip(1).ToArray());
                case "run": return CmdRun(args.Skip(1).ToArray());
                case "version" or "--version": Console.WriteLine("sablec 1.0 — Sable compiler (native x86-64, zero dependencies)"); return 0;
                case "help" or "--help" or "-h": Usage(); return 0;
                default:
                    Console.Error.WriteLine($"unknown command '{args[0]}'");
                    Usage();
                    return 2;
            }
        }
        catch (CompileException ce)
        {
            Console.Error.WriteLine(ce.Message);
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"internal compiler error: {ex}");
            return 3;
        }
    }

    static void Usage()
    {
        Console.WriteLine("""
            sablec — compiler for the Sable language (native x86-64)

            usage:
              sablec build <files...> -o <out> [--os win|linux] [--dll] [--heap-mb N]
                                       [--main Class] [--export Class ...] [--emit S]
              sablec run <file.sable> [-- args...]

            targets (by -o extension or --os):
              .exe   Windows PE executable
              .dll   Windows PE dynamic library (exports public static methods
                     of --export classes, or of all classes if none given)
              .so    Linux ELF shared object (same export rules)
              other  Native executable for the host OS (ELF on linux, PE on win)

            examples:
              sablec build hello.sable -o hello.exe
              sablec build hello.sable -o hello && ./hello
              sablec run samples/01_hello.sable
            """);
    }

    static int CmdRun(string[] args)
    {
        var files = new List<string>();
        var rest = new List<string>();
        bool afterDash = false;
        foreach (var a in args)
        {
            if (a == "--") { afterDash = true; continue; }
            if (afterDash) rest.Add(a); else files.Add(a);
        }
        if (files.Count == 0) { Console.Error.WriteLine("run: no source file given"); return 2; }
        string src = files[0];
        if (!File.Exists(src)) { Console.Error.WriteLine($"run: file not found: {src}"); return 2; }
        string tmp = Path.Combine(Path.GetTempPath(), $"sable_{Path.GetFileNameWithoutExtension(src)}_{Guid.NewGuid():N}");
        int rc = CompileAndWrite(new List<string> { src }, tmp, OsDetect(), dll: false, heapMb: 1024, mainClass: null, exportClasses: null, quiet: true, debugMarkers: false);
        if (rc != 0) return rc;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(tmp) { UseShellExecute = false };
            foreach (var a in rest) psi.ArgumentList.Add(a);
            var p = System.Diagnostics.Process.Start(psi);
            p.WaitForExit();
            return p.ExitCode;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    static string OsDetect() => OperatingSystem.IsWindows() ? "win" : "linux";

    static int CmdBuild(string[] args)
    {
        var files = new List<string>();
        string output = null; string os = null; bool dll = false; int heapMb = 1024; bool dbgMarkers = false;
        string mainClass = null; var exportClasses = new List<string>();
        string archStr = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--trace-init") dbgMarkers = true;
            else if (a == "-o" && i + 1 < args.Length) output = args[++i];
            else if (a == "--arch" && i + 1 < args.Length) archStr = args[++i];
            else if (a == "--os" && i + 1 < args.Length) os = args[++i].ToLowerInvariant();
            else if (a == "--dll") dll = true;
            else if (a == "--heap-mb" && i + 1 < args.Length && int.TryParse(args[++i], out int mb)) heapMb = Math.Clamp(mb, 1, 4096);
            else if (a == "--main" && i + 1 < args.Length) mainClass = args[++i];
            else if (a == "--export" && i + 1 < args.Length) exportClasses.Add(args[++i]);
            else if (a == "--emit" && i + 1 < args.Length) { /* reserved */ i++; }
            else if (a.StartsWith('-')) { Console.Error.WriteLine($"unknown option '{a}'"); return 2; }
            else files.Add(a);
        }
        if (files.Count == 0) { Console.Error.WriteLine("build: no source files given"); return 2; }
        if (output == null) { Console.Error.WriteLine("build: -o <output> required"); return 2; }

        string effOs = os;
        if (effOs == null)
        {
            string ext = Path.GetExtension(output).ToLowerInvariant();
            effOs = ext switch { ".exe" => "win", ".dll" => "win", ".so" => "linux", _ => null };
            if (effOs == null) effOs = OsDetect();
        }
        if (Path.GetExtension(output).ToLowerInvariant() == ".dll") dll = true;
        if (Path.GetExtension(output).ToLowerInvariant() == ".so") dll = true;

        return CompileAndWrite(files, output, effOs, dll, heapMb, mainClass, exportClasses.Count > 0 ? exportClasses : null, quiet: false, debugMarkers: dbgMarkers, archStr: archStr);
    }

    public static List<Diagnostic> CompileFiles(List<string> files, out Compilation comp, out Analyzer analyzer)
    {
        var diags = new List<Diagnostic>();
        var sources = new Dictionary<string, string>();
        comp = new Compilation { Sources = sources };
        foreach (var f in files)
        {
            string text = File.ReadAllText(f);
            sources[f] = text;
            comp.Files.Add(f);
            var toks = new Lexer(text, f, diags).Tokenize();
            var parser = new Parser(toks, f, diags);
            var unit = parser.ParseCompilationUnit();
            comp.Classes.AddRange(unit.Classes);
        }
        // embed the standard library
        foreach (var (name, text) in LoadStdlib())
        {
            string vname = "<stdlib>/" + name;
            sources[vname] = text;
            var toks = new Lexer(text, vname, diags).Tokenize();
            var unit = new Parser(toks, vname, diags).ParseCompilationUnit();
            comp.Classes.AddRange(unit.Classes);
        }
        analyzer = new Analyzer(comp, diags);
        if (!diags.Any(d => d.IsError)) analyzer.Run();
        return diags;
    }

    static List<(string name, string text)> stdlibCache;
    public static List<(string name, string text)> LoadStdlib()
    {
        if (stdlibCache != null) return stdlibCache;
        stdlibCache = new List<(string, string)>();
        var asm = typeof(Program).Assembly;
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.Contains(".stdlib.") && n.EndsWith(".sable")).OrderBy(n => n))
        {
            using var sr = new StreamReader(asm.GetManifestResourceStream(res));
            stdlibCache.Add((Path.GetFileName(res), sr.ReadToEnd()));
        }
        return stdlibCache;
    }

    static int CompileAndWrite(List<string> files, string output, string os, bool dll, int heapMb, string mainClass, List<string> exportClasses, bool quiet, bool debugMarkers, string archStr = null)
    {
        Arch arch = Abi.Parse(archStr ?? "");
        if (arch == Arch.X86)
        {
            Console.Error.WriteLine(
                "--arch x86: the i386 backend is not finished. The encoder, calling convention,\n" +
                "runtime syscall layout and ELF32 writer are implemented, but 64-bit (long/double)\n" +
                "value arithmetic — which the embedded standard library requires — still needs a\n" +
                "memory-backed value model. See ARCHITECTURE.md (x86 status) for the design notes.");
            return 3;
        }
        if (arch == Arch.Arm32)
        {
            Console.Error.WriteLine(
                "--arch arm32: the ARM32 backend is planned but not implemented yet. The multi-arch\n" +
                "plumbing (Arch tables, IEmitter, ELF32 writer, per-arch ABI) is in place; the A32\n" +
                "encoder and runtime are not. See ARCHITECTURE.md (arm32 status).");
            return 3;
        }
        var diags = CompileFiles(files, out var comp, out var analyzer);
        var sources = comp.Sources;
        if (diags.Any(d => d.IsError))
        {
            Console.Error.Write(new CompileException(diags).Render(sources));
            return 1;
        }
        if (!quiet) Console.WriteLine($"compiled {comp.Files.Count} file(s), {comp.Classes.Count} classes");
        var options = new EmitOptions
        {
            Arch = arch,
            Os = os,
            Dll = dll,
            SharedLib = Path.GetExtension(output).ToLowerInvariant() == ".so",
            DebugMarkers = debugMarkers,
            OutputName = output,
            HeapMb = heapMb,
            MainClass = mainClass,
            ExportClasses = exportClasses,
        };
        EmitOptions.VerifyMain(analyzer, options);
        var im = ImageBuilder.Build(analyzer, comp, options);
        byte[] bytes = (os == "linux")
            ? ElfWriter.Write(im, shared: options.SharedLib)
            : PeWriter.Write(im);
        File.WriteAllBytes(output, bytes);
        // symbol map (debugging aid): code offset, data offset, size
        if (options.DebugMarkers)
        {
            var pd = new System.Text.StringBuilder();
            foreach (var p in im.Patches)
                pd.AppendLine($"{p.Kind} off={p.Off:X} target={p.Target}");
            File.WriteAllText(output + ".patches", pd.ToString());
        }
        var map = new System.Text.StringBuilder();
        map.AppendLine("# code symbols (offset in .text)");
        foreach (var kv in im.CodeSyms.OrderBy(x => x.Value)) map.AppendLine($"{kv.Value:X6}  {kv.Key}");
        map.AppendLine("# data symbols (offset in .data)");
        foreach (var kv in im.DataSyms.OrderBy(x => x.Value)) map.AppendLine($"D{kv.Value:X6}  {kv.Key}");
        File.WriteAllText(output + ".map", map.ToString());
        if (!quiet) Console.WriteLine($"wrote {output} ({bytes.Length} bytes)");
        return 0;
    }
}

public sealed class EmitOptions
{
    public Arch Arch = Arch.X64;
    public string Os = "linux";          // "win" | "linux"
    public bool Dll;
    public bool SharedLib;
    public bool DebugMarkers;
    public string OutputName;
    public int HeapMb = 1024;
    public string MainClass;
    public List<string> ExportClasses;
    public bool IsLinux => Os == "linux";

    public static void VerifyMain(Analyzer analyzer, EmitOptions o)
    {
        if (o.Dll) return;
        if (analyzer.MainMethod == null) return;
        if (o.MainClass != null && analyzer.MainClass.Name != o.MainClass)
        {
            // re-pick: find Main in requested class
            var m = analyzer.MainClass; // only one was allowed; report error
            throw new CompileException(new List<Diagnostic> {
                new($"--main '{o.MainClass}': no static Main found in that class (found '{analyzer.MainClass.Name}.Main')", new Span("<cmdline>", 1, 1)) });
        }
    }
}
