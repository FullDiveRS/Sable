namespace Sablec;

// ---------------------------------------------------------------------------
// ImageBuilder part 3: box helpers, enum builtins, startup sequence.
// ---------------------------------------------------------------------------

public static partial class ImageBuilder
{
    public const int BoxValueOff = 8;   // vtable(8) + value

    public static void EmitBoxHelpers(ImageBuild im, IEmitter em, Analyzer an)
    {
        for (int b = 0; b < BoxNames.Length; b++)
        {
            em.Label("box_str_" + b);
            switch (b)
            {
                case 0: em.MovsxdMem(0, 7, BoxValueOff); em.MovRR(7, 0); break;   // int
                case 1: em.Load64(7, 7, BoxValueOff); break;                      // long
                case 2: em.Load64(7, 7, BoxValueOff); break;                      // double (bits)
                case 3: em.Movzx8(0, 7, BoxValueOff); em.MovRR(7, 0); break;      // bool
                case 4: em.Movzx16(0, 7, BoxValueOff); em.MovRR(7, 0); break;     // char
            }
            em.Call(b switch { 0 => im.StrIntFn, 1 => im.StrLongFn, 2 => im.StrDoubleFn, 3 => im.StrBoolFn, _ => im.StrCharFn });
            em.Ret();
        }

        // default Object.ToString: returns the runtime type's name string
        em.Label("obj_to_string");
        em.Load64(0, 7, 0);            // vtable
        em.Load64(0, 0, 0);            // typeinfo
        em.Load64(0, 0, 8);            // name string
        em.Ret();
    }

    public static void EmitEnumBuiltins(ImageBuild im, IEmitter em)
    {
        foreach (var c in im.TopoClasses.Where(x => x.IsEnum))
        {
            string q = Sanitize(c.QualifiedName);
            int offOrd = c.EnumOrdinalField.Offset;
            int offName = c.EnumNameField.Offset;
            string valuesSym = $"d_sf_{q}___values";

            bool x86e = im.Opts.Arch == Arch.X86;
            // i386: instance builtins receive `this` in reg7 from the caller,
            // but stack args (compareTo's `other`, valueOf's `name`) must be
            // loaded from the stack: [esp+4] at entry (after the return addr).
            em.Label($"fn_enum_{q}_name");
            em.Load64(0, 7, offName); em.Ret();

            em.Label($"fn_enum_{q}_ordinal");
            em.MovsxdMem(0, 7, offOrd); em.Ret();

            em.Label($"fn_enum_{q}_compareTo");
            if (x86e) { em.Load64(6, 4, 4); }                // rsi = other (stack word 1; this already in reg7)
            em.MovsxdMem(0, 7, offOrd);
            em.MovsxdMem(1, 6, offOrd);
            em.SubRR(0, 1);
            em.Ret();

            em.Label($"fn_enum_{q}_values");
            em.Load64Rip(0, valuesSym); em.Ret();

            // valueOf(name rdi): scan __values, match via String.Equals
            em.Label($"fn_enum_{q}_valueOf");
            if (x86e) { em.Load64(7, 4, 4); }                // rdi = name (stack word 0)
            em.MovRR(3, 7);                                  // rbx = name
            em.Load64Rip(10, valuesSym);
            em.Load64(1, 10, 8);                             // rcx = len
            em.XorRR(8, 8);                                  // r8 = i
            string loop = $"enum_vof_{q}_loop", found = $"enum_vof_{q}_found", nf = $"enum_vof_{q}_nf";
            em.Label(loop);
            em.CmpRR(1, 8);
            em.Jcc("be", nf);
            em.Load64Idx(9, 10, 8, 8, 16);                   // r9 = values[i]
            em.Load64(2, 9, offName);                        // rdx = values[i].__name
            em.Push(1); em.Push(8); em.Push(9); em.Push(im.Opts.Arch == Arch.X86 ? 6 : 10);
            em.MovRR(7, 2);                                  // rdi = this
            em.MovRR(6, 3);                                  // rsi = other
            if (im.Opts.Arch == Arch.X86)
            {
                // i386: push receiver (this) then load vtable — [esp] = this at call
                em.MovRR(0, 2);
                em.Push(0);
                em.Load64(0, 2, 0);                          // name vtable
            }
            else em.Load64(0, 2, 0);                         // name vtable
            em.CallMem(0, 8 + VtEquals * 8);                 // virtual Equals
            if (im.Opts.Arch == Arch.X86) em.AddRI(4, 4);    // pop the receiver word
            em.Pop(im.Opts.Arch == Arch.X86 ? 6 : 10); em.Pop(9); em.Pop(8); em.Pop(1);
            em.TestRR(0, 0);
            em.Jcc("ne", found);
            em.AddRI(8, 1);
            em.Jmp(loop);
            em.Label(found);
            em.MovRR(0, 9);
            em.Ret();
            em.Label(nf);
            em.MovRR(6, 3);                                  // rsi = requested name
            em.LeaRip(7, $"d_str_{im.ClassNameIdx[c]}");     // rdi = enum type name
            em.Call(im.NoEnumFn);                            // throws ArgumentException
            em.Ret();
        }
    }

    public static void EmitStartup(ImageBuild im, IEmitter em, EmitOptions opts)
    {
        bool win = !opts.IsLinux;
        var an = im.An;
        string msgFail = "sable: failed to reserve heap memory\n";
        em.Label("__init");
        void Mark(int n)   // linux debug marker: write "n\n" to stderr
        {
            if (!opts.DebugMarkers || win || opts.Arch != Arch.X64) return;   // markers are x64-ABI writes
            em.Mov32RI(7, 2);
            em.LeaRip(6, $"d_mark{n}");
            em.Mov32RI(2, 2);
            em.Mov32RI(0, 1);
            em.Syscall();
        }
        Mark(1);

        if (!win)
        {
            // C# convention: Main's args[] excludes the program name.
            //   argc==0 (exec edge case) -> 0 args, NULL base
            //   else                     -> argclen = argc-1, argvptr = &argv[1]
            string az = "init_argc0";
            em.Load64(0, 4, 0);                    // rax = argc
            em.TestRR(0, 0);
            em.Jcc("e", az);
            em.SubRI(0, 1);                        // user arg count
            em.MovRR(2, 4);                        // rsp
            em.AddRI(2, Abi.PointerSize(opts.Arch) == 8 ? 16 : 8);   // &argv[1] (char** base; argc + argv[0] words)
            em.Store64Rip("d_argvptr", 2);
            em.Jmp(az + "_end");
            em.Label(az);
            em.XorRR(2, 2);
            em.Store64Rip("d_argvptr", 2);
            em.XorRR(0, 0);
            em.Label(az + "_end");
            em.Store64Rip("d_argclen", 0);
            if (opts.Arch == Arch.X64)
            {
                em.XorRR(7, 7);                    // addr = NULL
                em.MovRI(6, im.HeapBytes);         // len
                em.Mov32RI(2, 3);                  // PROT_READ|WRITE
                em.Mov32RI(10, 0x4022);            // MAP_PRIVATE|ANON|NORESERVE
                em.MovRI(8, -1);
                em.XorRR(9, 9);
                em.Mov32RI(0, 9);                  // SYS_mmap
                em.Syscall();
            }
            else if (opts.Arch == Arch.Arm64)
            {
                em.XorRR(0, 0);                    // x0 = addr = NULL
                em.MovRI(1, im.HeapBytes);         // x1 = len
                em.Mov32RI(2, 3);                  // x2 = PROT_READ|WRITE
                // physical x3/x4/x5 have no semantic aliases (sem3=x19, sem4=SP) — raw:
                em.EmitI32(unchecked((int)0xD2880443u));   // mov x3, #0x4022 (MAP_PRIVATE|ANON|NORESERVE)
                em.EmitI32(unchecked((int)0x92800004u));   // mov x4, #-1   (fd)
                em.EmitI32(unchecked((int)0xAA1F03E5u));   // mov x5, xzr   (offset)
                em.Mov32RI(8, 222);                // x8 = SYS_mmap (arm64)
                em.Syscall();
            }
            else if (opts.Arch == Arch.Arm32)
            {
                em.XorRR(0, 0);                    // r0 = addr = NULL
                em.MovRI(1, im.HeapBytes);         // r1 = len
                em.Mov32RI(2, 3);                  // r2 = PROT_READ|WRITE
                // physical r3 has no semantic alias (sem3=r4, sem4=SP) — raw:
                em.EmitI32(unchecked((int)0xE0233003u));   // eor r3, r3, r3
                em.EmitI32(unchecked((int)0xE3043022u));   // movw r3, #0x4022 (MAP_PRIVATE|ANON|NORESERVE)
                em.Mov32RI(3, -1);                 // semantic 3 -> physical r4 = fd
                em.XorRR(6, 6);                    // semantic 6 -> physical r5 = offset
                em.Mov32RI(11, 192);               // r7 = SYS_mmap2 (page offset = 0)
                em.Syscall();
            }
            else
            {
                em.XorRR(3, 3);                    // ebx = addr = NULL
                em.MovRI(1, im.HeapBytes);         // ecx = len
                em.Mov32RI(2, 3);                  // edx = PROT
                em.Mov32RI(6, 0x4022);             // esi = flags
                em.Mov32RI(7, -1);                 // edi = fd
                em.XorRR(5, 5);                    // ebp = offset (pages for mmap2)
                em.Mov32RI(0, 192);                // SYS_mmap2 (i386 — 90 takes a struct)
                em.Syscall();
            }
            em.TestRR(0, 0);
            em.Jcc("s", "rt_initfail");
            em.Store64Rip("d_bump", 0);
            em.AddRR(0, opts.Arch == Arch.X64 ? 6 : 1);   // len register differs per arch (arm32 uses r1 too)
            em.Store64Rip("d_heap_end", 0);
            em.Store64Rip("d_commit_end", 0);
        }
        else
        {
            em.Mov32RI(1, -11);
            em.CallRipMem("d_iat_GetStdHandle");
            em.Store64Rip("d_stdhandle_out", 0);
            em.Mov32RI(1, -12);
            em.CallRipMem("d_iat_GetStdHandle");
            em.Store64Rip("d_stdhandle_err", 0);
            em.XorRR(1, 1);
            em.MovRI(2, im.HeapBytes);
            em.Mov32RI(8, 0x2000);                 // MEM_RESERVE
            em.Mov32RI(9, 4);                      // PAGE_READWRITE
            em.CallRipMem("d_iat_VirtualAlloc");
            em.TestRR(0, 0);
            em.Jcc("e", "rt_initfail");
            em.Store64Rip("d_bump", 0);
            em.MovRR(1, 0);
            em.AddRR(1, 2);
            em.Store64Rip("d_heap_end", 1);
            em.MovRR(1, 0);
            em.MovRI(2, 0x1000000);
            em.AddRR(1, 2);                        // initial 16 MB committed
            em.Store64Rip("d_commit_end", 1);
        }

        Mark(2);
        // ---- patch string literal headers ----
        for (int i = 0; i < im.StringLiterals.Count; i++)
        {
            em.LeaRip(0, $"d_str_{i}");
            em.LeaRip(1, $"d_vt_{Sanitize(an.StringClass.QualifiedName)}");
            em.Store64(0, 0, 1);
        }

        // ---- patch class metadata ----
        foreach (var c in im.TopoClasses)
        {
            string q = Sanitize(c.QualifiedName);
            em.LeaRip(0, $"d_vt_{q}");
            em.LeaRip(1, $"d_ti_{q}");
            em.Store64(0, 0, 1);
            int vtSlots = VtSize(c);
            for (int s = 0; s < vtSlots; s++)
            {
                string fn = VtEntryFn(im, c, s);
                if (fn == null) continue;
                em.LeaRip(1, fn);
                em.Store64(0, 8 + s * 8, 1);
            }
            em.LeaRip(0, $"d_ti_{q}");
            if (c.Base != null)
            {
                em.LeaRip(1, $"d_ti_{Sanitize(c.Base.QualifiedName)}");
                em.Store64(0, 0, 1);
            }
            em.LeaRip(1, $"d_str_{im.ClassNameIdx[c]}");
            em.Store64(0, 8, 1);
            long flags = (c.IsInterface ? 1 : 0) | (c.IsEnum ? 2 : 0);
            em.MovRI(1, flags);
            em.Store64(0, 16, 1);
            var ifaces = AllInterfaces(c);
            em.MovRI(1, ifaces.Count);
            em.Store64(0, 24, 1);
            if (ifaces.Count > 0)
            {
                em.LeaRip(1, $"d_if_{q}");
                em.Store64(0, 32, 1);
                for (int i = 0; i < ifaces.Count; i++)
                {
                    em.LeaRip(2, $"d_if_{q}");
                    em.LeaRip(1, $"d_ti_{Sanitize(ifaces[i].QualifiedName)}");
                    em.Store64(2, i * 8, 1);
                }
            }
            for (int i = 0; i < ifaces.Count; i++)
            {
                em.LeaRip(2, $"d_itab_{q}_{i}");
                em.LeaRip(1, $"d_ti_{Sanitize(ifaces[i].QualifiedName)}");
                em.Store64(2, 0, 1);
                em.LeaRip(1, $"d_slots_{q}_{i}");
                em.Store64(2, 8, 1);
                var slots = ItableSlots(c, ifaces[i]);
                for (int s = 0; s < slots.Count; s++)
                {
                    var impl = slots[s];
                    if (impl == null) continue;
                    em.LeaRip(1, FnLabel(im, impl));
                    em.Store64(2, s * 8, 1);
                }
            }
        }

        Mark(4);
        // ---- patch array typeinfos ----
        foreach (var kv in im.ArrayTi)
        {
            em.LeaRip(0, $"d_vt_arr_{Sanitize(kv.Key)}");
            em.LeaRip(1, $"d_ti_arr_{Sanitize(kv.Key)}");
            em.Store64(0, 0, 1);
            em.LeaRip(0, $"d_ti_arr_{Sanitize(kv.Key)}");
            em.LeaRip(1, $"d_ti_{Sanitize(an.ObjectClass.QualifiedName)}");
            em.Store64(0, 0, 1);
            em.LeaRip(1, $"d_str_{im.ArrayNameIdx[kv.Key]}");
            em.Store64(0, 8, 1);
        }

        // ---- patch box metadata ----
        for (int b = 0; b < BoxNames.Length; b++)
        {
            em.LeaRip(0, $"d_vt_{BoxNames[b]}");
            em.LeaRip(1, $"d_ti_{BoxNames[b]}");
            em.Store64(0, 0, 1);
            em.LeaRip(1, $"box_str_{b}");
            em.Store64(0, 8 + VtToString * 8, 1);
            em.LeaRip(1, "rt_ref_equals");
            em.Store64(0, 8 + VtEquals * 8, 1);
            em.LeaRip(1, "rt_ref_hash");
            em.Store64(0, 8 + VtGetHash * 8, 1);
            em.LeaRip(0, $"d_ti_{BoxNames[b]}");
            em.LeaRip(1, $"d_ti_{Sanitize(an.ObjectClass.QualifiedName)}");
            em.Store64(0, 0, 1);
            em.LeaRip(1, $"d_str_{im.BoxNameIdx[BoxNames[b]]}");
            em.Store64(0, 8, 1);
        }

        Mark(3);
        // ---- patch the method-name table (stack traces) ----
        em.LeaRip(2, "d_mnames");
        foreach (var kv in im.MethodNameIdx)
        {
            em.LeaRip(1, $"d_str_{kv.Value}");
            em.Store64(2, kv.Key * 8, 1);
        }

        Mark(5);
        // ---- run static initializers (topo order: bases first) ----
        foreach (var c in im.TopoClasses)
            if (im.StaticInitMethods.TryGetValue(c, out var sm))
                em.Call(FnLabel(im, sm));

        // ---- windows argv via CommandLineToArgvW ----
        if (win)
        {
            em.CallRipMem("d_iat_GetCommandLineW");
            em.MovRR(1, 0);                        // rcx = cmdline
            em.LeaRip(2, "d_argclen");             // rdx = pNumArgs
            em.CallRipMem("d_iat_CommandLineToArgvW");
            em.Store64Rip("d_argvptr", 0);
            // exclude the program name from args[] (C# convention)
            em.Load64Rip(0, "d_argclen");
            em.SubRI(0, 1);
            em.Store64Rip("d_argclen", 0);
            em.Load64Rip(0, "d_argvptr");
            em.AddRI(0, 8);                        // &argv[1]
            em.Store64Rip("d_argvptr", 0);
        }

        // ---- libraries (DLL / .so): done here; DllMain/DT_INIT returns ----
        if (im.Opts.Dll)
        {
            em.Mov32RI(0, 1);
            em.Ret();
        }

        Mark(6);
        // ---- call Main ----
        var main = an.MainMethod;
        Mark(61);
        if (main == null) { em.MovRI(7, 0); em.Jmp("rt_exit"); }
        else
        {
            if (main.Params.Count == 1)
            {
                em.Call(im.ArgsBuildFnLabel);
                em.Store64Rip("d_mainargs", 0);
                em.Load64Rip(7, "d_mainargs");
            }
            Mark(62);
            em.Call(FnLabel(im, main));
            if (main.RetType == Analyzer.TVoid) em.XorRR(7, 7);
            else em.MovRR(7, 0);
            em.Jmp("rt_exit");
        }

        em.Label("rt_initfail");
        if (!win)
        {
            em.LeaRip(opts.Arch == Arch.X64 ? 6 : 4, "d_msg_initfail");
            if (opts.Arch == Arch.X64)
            {
                em.Mov32RI(7, 2);
                em.MovRI(2, msgFail.Length);
                em.Mov32RI(0, 1);
                em.Syscall();
                em.Mov32RI(7, 1);
                em.Mov32RI(0, 231);
                em.Syscall();
            }
            else if (opts.Arch == Arch.Arm64)
            {
                em.MovRR(0, 2);                    // x0 = fd (stderr)
                em.MovRR(1, 6);                    // x1 = buf
                em.MovRI(2, msgFail.Length);       // x2 = len
                em.Mov32RI(8, 64);                 // write
                em.Syscall();
                em.MovRI(0, 1);
                em.Mov32RI(8, 94);
                em.Syscall();
            }
            else if (opts.Arch == Arch.Arm32)
            {
                em.Mov32RI(5, 2);                  // r5 = fd (stderr)
                em.MovRR(0, 5);                    // r0 = fd
                em.MovRR(1, 4);                    // r1 = buf (lea target r4)
                em.MovRI(2, msgFail.Length);       // r2 = len
                em.Mov32RI(11, 4);                 // __NR_write
                em.Syscall();
                em.MovRI(0, 1);
                em.Mov32RI(11, 1);                 // exit
                em.Syscall();
            }
            else
            {
                em.Mov32RI(3, 2);                  // ebx = fd
                em.MovRR(1, 4);                    // ecx = buf (lea target r4)
                em.MovRI(2, msgFail.Length);       // edx = len
                em.Mov32RI(0, 4);                  // __NR_write
                em.Syscall();
                em.Mov32RI(3, 1);                  // ebx = exit code
                em.Mov32RI(0, 1);                  // eax = exit
                em.Syscall();
            }
        }
        else
        {
            em.Push(5); em.MovRR(5, 4);
            em.MovRI(10, -16); em.AndRR(4, 10);
            em.SubRI(4, 48);
            em.MovRI(0, 0);
            em.Store64(4, 32, 0);
            em.Load64Rip(1, "d_stdhandle_err");
            em.LeaRip(2, "d_msg_initfail");
            em.Mov32RI(8, msgFail.Length);
            em.LeaRip(9, "d_written");
            em.CallRipMem("d_iat_WriteFile");
            em.Mov32RI(1, 1);
            em.CallRipMem("d_iat_ExitProcess");
            em.MovRR(4, 5); em.Pop(5); em.Ret();
        }
    }

    // find the function implementing vtable slot s for class c (inheritance-aware)
    static string VtEntryFn(ImageBuild im, ClassSymbol c, int slot)
    {
        for (var s = c; s != null; s = s.Base)
        {
            var m = s.Methods.FirstOrDefault(x => !x.IsStatic && !x.IsCtor && !x.IsUserOperator && x.VtSlot == slot && !x.IsAbstract);
            if (m == null) continue;
            if (m.IsBuiltinObject)
                return slot == VtToString ? "obj_to_string" : slot == VtEquals ? "rt_ref_equals" : "rt_ref_hash";
            return FnLabel(im, m);
        }
        if (slot == VtToString) return "obj_to_string";
        if (slot == VtEquals) return "rt_ref_equals";
        if (slot == VtGetHash) return "rt_ref_hash";
        return null;
    }

    // default (implicit) constructor lookup: explicit parameterless ctor or synthesized one
    public static MethodSymbol GetDefaultCtor(ImageBuild im, ClassSymbol c)
    {
        if (c == null || c.IsInterface || c.IsStaticClass) return null;
        var explicitCtors = c.Methods.Where(m => m.IsCtor && !m.IsStatic).ToList();
        if (explicitCtors.Count > 0)
            return explicitCtors.FirstOrDefault(x => x.Params.Count == 0);
        return im.DefaultCtor.TryGetValue(c, out var m) ? m : null;
    }

    // resolve labels of stdlib helper functions the runtime needs
    public static void ResolveStdlibFns(ImageBuild im)
    {
        var an = im.An;
        MethodSymbol Find(string cls, string name) =>
            an.Ordered.FirstOrDefault(c => c.Name == cls)?.Methods.FirstOrDefault(m => m.Name == name)
            ?? an.Ordered.FirstOrDefault(c => c.Name == cls)?.Props.SelectMany(p => new[] { p.Getter, p.Setter }).FirstOrDefault(m => m != null && m.Name == name);
        im.StrIntFn = Lbl("Str", "OfInt"); im.StrLongFn = Lbl("Str", "OfLong");
        im.StrDoubleFn = Lbl("Str", "OfDouble"); im.StrBoolFn = Lbl("Str", "OfBool"); im.StrCharFn = Lbl("Str", "OfChar");
        im.TraceFnLabel = Lbl("Core", "__FillTrace");
        im.UnhandledFnLabel = Lbl("Core", "__Unhandled");
        im.NoEnumFn = Lbl("Core", "__NoEnum");
        im.ArgsBuildFnLabel = Lbl("Core", "__BuildArgs");

        string Lbl(string cls, string name)
        {
            var m = Find(cls, name);
            return m != null ? FnLabel(im, m) : "rt_exit";
        }
    }
}
