namespace Sablec;

// ---------------------------------------------------------------------------
// ImageBuilder part 2: runtime helpers, box helpers, enum builtins, startup.
// Registers: rax=0 rcx=1 rdx=2 rbx=3 rsp=4 rbp=5 rsi=6 rdi=7 r8=8 r9=9 r10=10 r11=11.
// ---------------------------------------------------------------------------

public static partial class ImageBuilder
{
    // standard runtime exception messages (prepended to the literal table)
    public static readonly string[] RuntimeMsgs = {
        "Object reference not set to an instance of an object.",   // 0 null
        "Index was outside the bounds of the array.",               // 1 oob
        "Specified cast is not valid.",                             // 2 cast
        "Division by zero.",                                        // 3 div0
        "Insufficient memory: the arena heap is exhausted.",        // 4 oom
        "Stack overflow: call depth exceeded the limit.",           // 5 so
        "Array size cannot be negative.",                           // 6 negsize
    };

    // ---------- instance layout pre-pass (base fields first) ----------
    public static void ComputeLayout(ImageBuild im)
    {
        foreach (var c in im.TopoClasses)   // topo order: bases before derived
        {
            int off = c.Base != null ? c.Base.BodyEnd : Header;
            foreach (var f in c.Fields)
            {
                if (f.IsStatic || f.IsConst && !f.IsEnumInternal) continue;
                int size = ElemSize(f.Type);
                int align = Math.Min(8, size);
                off = (off + align - 1) / align * align;
                f.Offset = off;
                off += size;
            }
            c.BodyEnd = off;
            c.InstanceSize = (off + 15) / 16 * 16;
        }
    }

    public static void EmitRuntimeHelpers(ImageBuild im, IEmitter em, EmitOptions opts)
    {
        bool win = !opts.IsLinux;
        if (win)
        {
            im.ImportNames.AddRange(new[] { "GetStdHandle", "WriteFile", "ExitProcess", "VirtualAlloc", "GetCommandLineW", "GetTickCount64", "LocalFree" });
            im.ImportShell32.AddRange(new[] { "CommandLineToArgvW" });
        }

        // ---------- rt_alloc: bump allocation with zero fill (rdi = size, rax = ptr) ----------
        em.Label("rt_alloc");
        em.Load64Rip(0, "d_bump");        // rax = old bump
        em.MovRR(10, 0);                  // r10 = ptr
        em.MovRR(2, 0); em.AddRR(2, 7);   // rdx = old + size
        em.Load64Rip(1, "d_commit_end");  // rcx = commit end
        em.CmpRR(2, 1);
        em.Jcc("a", "rt_alloc_grow");
        em.Label("rt_alloc_ok");
        em.Store64Rip("d_bump", 2);
        em.MovRR(1, 7);                   // rcx = size
        em.MovRR(7, 10);                  // rdi = dst
        em.XorRR(0, 0);
        em.Cld();
        if (im.Opts.Arch == Arch.Arm64)
        {
            // A64 has no rep stosb — zero 8 bytes per step (sizes are 16-aligned)
            string zl = "rt_alloc_zero", zd = "rt_alloc_zdone";
            em.Label(zl);
            em.CmpRI(1, 0);
            em.Jcc("e", zd);
            em.Store64(0, 0, 31);                 // str xzr, [x0]  (Rt=31 = zero register)
            em.AddRI(0, 8);
            em.SubRI(1, 8);
            em.Jmp(zl);
            em.Label(zd);
        }
        else em.RepStosb();
        em.MovRR(0, 10);                  // rax = ptr
        em.Ret();
        em.Label("rt_alloc_grow");
        em.Load64Rip(1, "d_heap_end");
        em.CmpRR(2, 1);
        em.Jcc("a", "rt_throw_oom");
        if (win)
        {
            em.Load64Rip(7, "d_commit_end");  // rdi = addr
            em.MovRR(6, 2); em.SubRR(6, 7);   // rsi = size needed
            em.MovRI(9, 0x3FFFFFF); em.AddRR(6, 9);
            em.MovRI(9, -0x4000000); em.AndRR(6, 9);   // round up to 64 MB
            em.MovRI(2, 0x1000);              // MEM_COMMIT
            em.MovRI(1, 4);                   // PAGE_READWRITE
            em.CallRipMem("d_iat_VirtualAlloc");
            em.TestRR(0, 0);
            em.Jcc("e", "rt_throw_oom");
            em.Load64Rip(1, "d_commit_end"); em.AddRR(1, 6);
            em.Store64Rip("d_commit_end", 1);
            em.Load64Rip(0, "d_bump");        // recompute (r10/rax were caller-saved)
            em.MovRR(10, 0);
            em.MovRR(2, 0); em.AddRR(2, 7);
            em.Jmp("rt_alloc_ok");
        }
        else em.Jmp("rt_throw_oom");

        // ---------- throwing helpers ----------
        var an = im.An;
        int excSize = an.ExceptionClass?.InstanceSize ?? 32;
        int offMsg = an.ExceptionClass?.Fields.FirstOrDefault(f => f.Name == "Message")?.Offset ?? 8;
        int offTrace = an.ExceptionClass?.Fields.FirstOrDefault(f => f.Name == "__trace")?.Offset ?? 16;
        string vtException = an.ExceptionClass != null ? $"d_vt_{Sanitize(an.ExceptionClass.QualifiedName)}" : "d_vt_Exception";

        (int, string, string)[] throws = {
            (0, "rt_throw_null", "NullReferenceException"),
            (1, "rt_throw_oob", "IndexOutOfRangeException"),
            (2, "rt_throw_cast", "InvalidCastException"),
            (3, "rt_throw_div0", "DivideByZeroException"),
            (4, "rt_throw_oom", "OutOfMemoryException"),
            (5, "rt_throw_so", "StackOverflowException"),
            (6, "rt_throw_negsize", "OverflowException"),
        };
        foreach (var (msgIdx, label, excCls) in throws)
        {
            var excSym = an.Ordered.FirstOrDefault(c => c.Name == excCls) ?? an.ExceptionClass;
            int size = excSym.InstanceSize;
            string vt = $"d_vt_{Sanitize(excSym.QualifiedName)}";
            em.Label(label);
            em.MovRI(7, size);
            em.Call("rt_alloc");
            em.LeaRip(1, vt);
            em.Store64(0, 0, 1);
            em.LeaRip(1, $"d_str_{im.RuntimeMsgIdx[msgIdx]}");
            em.Store64(0, offMsg, 1);
            em.MovRI(1, 0);
            em.Store64(0, offTrace, 1);
            em.Store64Rip("d_exc", 0);
            em.Jmp("rt_throw_sable");
        }

        // ---------- rt_throw_sable ----------
        em.Label("rt_throw_sable");
        // save the exception FIRST: the marker syscalls below clobber rax
        em.Store64Rip("d_exc", 0);
        if (!win && opts.Arch == Arch.X64) { em.Mov32RI(7, 2); em.LeaRip(6, "d_markT"); em.Mov32RI(2, 2); em.Mov32RI(0, 1); em.Syscall(); }
        em.Load64Rip(1, "d_inthrow");
        em.TestRR(1, 1);
        em.Jcc("ne", "rt_no_trace");
        if (!win && opts.Arch == Arch.X64) { em.Mov32RI(7, 2); em.LeaRip(6, "d_markF"); em.Mov32RI(2, 2); em.Mov32RI(0, 1); em.Syscall(); }
        em.MovRI(1, 1);
        em.Store64Rip("d_inthrow", 1);
        em.Load64Rip(7, "d_exc");          // rdi = exception (rax was clobbered above)
        // em.Call(im.TraceFnLabel);   // TEMP: disabled while debugging startup
        em.MovRI(1, 1);                      // stdlib __FillTrace(Exception)
        em.Load64Rip(1, "d_inthrow");                  // keep flag: cleared by Unhandled; set again here
        em.MovRI(1, 1);
        em.Store64Rip("d_inthrow", 1);
        em.Label("rt_no_trace");
        em.Load64Rip(1, "d_hcount");
        em.TestRR(1, 1);
        em.Jcc("e", "rt_unhandled");
        em.SubRI(1, 1);
        em.MovRR(2, 1);
        em.ShlRI(2, 5);
        em.LeaRip(10, "d_handlers");
        em.AddRR(2, 10);                               // rdx = record
        em.Load64(1, 2, 16);
        em.Store64Rip("d_hcount", 1);                  // pop handler(s)
        em.Load64(1, 2, 24);
        em.Store64Rip("d_tdepth", 1);                  // restore trace depth
        em.MovRI(1, 0);
        em.Store64Rip("d_inthrow", 1);                 // re-arm trace for the next throw
        em.Load64(6, 2, 0);                            // rsi = catchAddr
        em.Load64(8, 2, 8);                            // r8 = rsp state
        em.Load64Rip(0, "d_exc");                      // rax = exception
        em.MovRR(4, 8);                                // rsp = state at try entry
        em.JmpReg(6);
        // note: loading record fields is safe after rsp restore — records live in static data

        // ---------- rt_unhandled ----------
        em.Label("rt_unhandled");
        if (!win && opts.Arch == Arch.X64) { em.Mov32RI(7, 2); em.LeaRip(6, "d_markU"); em.Mov32RI(2, 2); em.Mov32RI(0, 1); em.Syscall(); }
        em.Load64Rip(7, "d_exc");
        em.Call(im.UnhandledFnLabel);                  // stdlib prints + exits
        em.MovRI(7, 1);
        em.Jmp("rt_exit");

        // ---------- rt_exit ----------
        em.Label("rt_exit");
        if (win) { em.MovRR(1, 7); em.CallRipMem("d_iat_ExitProcess"); }
        else if (opts.Arch == Arch.X64) { em.Mov32RI(0, 231); em.Syscall(); }
        else if (opts.Arch == Arch.Arm64) { em.MovRR(0, 7); em.Mov32RI(8, 94); em.Syscall(); }   // exit_group, code in x0, nr in x8
        else { em.MovRR(3, 7); em.Mov32RI(0, 1); em.Syscall(); }                                  // i386: code in ebx, exit in eax
        em.Ret();

        // ---------- rt_write_packed(rdi = char[] obj, rsi = char count, rdx = fd) ----------
        // Packs the low byte of each 16-bit element into a fresh buffer, then writes it.
        em.Label("rt_write_packed");
        em.Push(2);                          // fd
        em.Push(6);                          // n
        em.Push(7);                          // obj
        em.MovRR(7, 6);                      // rdi = size = n bytes
        em.Call("rt_alloc");                 // rax = packed buffer
        em.Pop(7);                           // rdi = obj
        em.Pop(6);                           // rsi = n
        em.Pop(2);                           // rdx = fd
        em.MovRR(9, 0);                      // r9 = packed
        em.XorRR(1, 1);                      // rcx = 0
        em.Label("wp_loop");
        em.CmpRR(1, 6);
        em.Jcc("ge", "wp_done");
        em.Movzx16Idx(0, 7, 1, 2, 16);       // eax = obj.data[rcx] (16-bit element)
        em.Store8Idx(9, 0, 0, 1, 1);         // packed[rcx] = al
        em.AddRI(1, 1);
        em.Jmp("wp_loop");
        em.Label("wp_done");
        if (win)
        {
            em.MovRR(10, 9);                 // r10 = packed buf
            em.MovRR(11, 6);                 // r11 = len
            em.CmpRI(2, 1);
            em.Load64Rip(1, "d_stdhandle_out");
            em.Jcc("e", "wp_h");
            em.Load64Rip(1, "d_stdhandle_err");
            em.Label("wp_h");
            em.Push(5); em.MovRR(5, 4);      // save rbp, align stack
            em.MovRI(10, -16); em.AndRR(4, 10);
            em.SubRI(4, 48);
            em.MovRI(0, 0);
            em.Store64(4, 32, 0);            // lpOverlapped = NULL
            em.MovRR(1, 1);                  // rcx = handle
            em.MovRR(2, 10);                 // rdx = buf
            em.MovRR(8, 11);                 // r8 = len
            em.LeaRip(9, "d_written");
            em.CallRipMem("d_iat_WriteFile");
            em.MovRR(4, 5); em.Pop(5);       // restore rsp/rbp
            em.Ret();
        }
        else
        {
            if (opts.Arch == Arch.X64)
            {
                em.MovRR(7, 2);              // rdi = fd
                em.MovRR(2, 6);              // rdx = n
                em.MovRR(6, 9);              // rsi = buf
                em.Mov32RI(0, 1);
                em.Syscall();
            }
            else if (opts.Arch == Arch.Arm64)
            {
                em.MovRR(0, 2);              // x0 = fd (arg3 of the packed-write ABI)
                em.MovRR(1, 9);              // x1 = buf
                em.MovRR(2, 6);              // x2 = n
                em.Mov32RI(8, 64);           // write
                em.Syscall();
            }
            else
            {
                em.MovRR(3, 2);              // ebx = fd
                em.MovRR(1, 9);              // ecx = buf
                em.MovRR(2, 6);              // edx = n
                em.Mov32RI(0, 4);            // __NR_write (i386)
                em.Syscall();
            }
            em.Ret();
        }

        // ---------- rt_sys_millis -> rax ----------
        em.Label("rt_sys_millis");
        if (win) em.CallRipMem("d_iat_GetTickCount64");
        if (opts.Arch == Arch.Arm64)
        {
            em.LeaRip(7, "d_timespec");
            em.Mov32RI(6, 1);                          // CLOCK_MONOTONIC
            em.MovRR(0, 7);
            em.MovRR(1, 6);
            em.Mov32RI(8, 113);                        // clock_gettime
            em.Syscall();
            em.Load64(0, 7, 0);
            em.MovRI(10, 1000);
            em.ImulRR(0, 10);
            em.Push(0);
            em.Load64(1, 7, 8);
            em.MovRR(0, 1);
            em.MovRI(10, 1000000);
            em.MovRR(2, 2);
            em.DivRR(0, 10);                           // x0 = nsec / 1e6
            em.Pop(1);
            em.AddRR(0, 1);
        }
        else
        {
            em.LeaRip(7, "d_timespec");
            em.Mov32RI(6, 1);                          // CLOCK_MONOTONIC
            em.Mov32RI(0, 228);
            em.Syscall();
            em.Load64(0, 7, 0);                        // sec
            em.MovRI(10, 1000);
            em.ImulRR(0, 10);
            em.Push(0);
            em.Load64(1, 7, 8);                        // nsec
            em.MovRR(0, 1);
            em.MovRI(10, 1000000);
            em.XorRR(2, 2);
            em.Idiv(10);                               // rax = nsec / 1e6
            em.Pop(1);                                 // sec*1000
            em.AddRR(0, 1);
        }
        em.Ret();

        // ---------- rt_sys_sqrt / floor / ceil (xmm0 -> xmm0) ----------
        em.Label("rt_sys_sqrt"); em.SqrtSD(0, 0); em.Ret();
        em.Label("rt_sys_floor"); em.RoundSD(0, 0, 10); em.Ret();
        em.Label("rt_sys_ceil"); em.RoundSD(0, 0, 11); em.Ret();

        // ---------- rt_isinstance(obj rdi, ti rsi) -> rax ----------
        em.Label("rt_isinstance");
        em.TestRR(7, 7);
        em.Jcc("e", "rt_is_no");
        em.Load64(0, 7, 0);                            // vtable
        em.Load64(2, 0, 0);                            // obj ti
        em.Load64(0, 6, 16);                           // target flags
        em.TestRI(0, 1);
        em.Jcc("ne", "rt_is_iface");
        em.Label("rt_is_walk");
        em.CmpRR(2, 6);
        em.Jcc("e", "rt_is_yes");
        em.Load64(2, 2, 0);
        em.TestRR(2, 2);
        em.Jcc("ne", "rt_is_walk");
        em.Jmp("rt_is_no");
        em.Label("rt_is_iface");
        em.Load64(8, 2, 24);                           // iface count
        em.Load64(9, 2, 32);                           // iface ptr array
        em.XorRR(10, 10);
        em.Label("rt_is_loop");
        em.CmpRR(8, 10);
        em.Jcc("e", "rt_is_no");
        em.Load64Idx(0, 9, 10, 8, 0);                  // rax = ifaces[i]
        em.CmpRR(0, 6);
        em.Jcc("e", "rt_is_yes");
        em.AddRI(10, 1);
        em.Jmp("rt_is_loop");
        em.Label("rt_is_yes");
        em.MovRI(0, 1);
        em.Ret();
        em.Label("rt_is_no");
        em.XorRR(0, 0);
        em.Ret();

        // ---------- default object helpers ----------
        em.Label("rt_ref_equals");                     // (rdi, rsi) -> bool
        em.CmpRR(7, 6);
        em.SetCc("e", 0);
        em.MovzxRR8(0, 0);
        em.Ret();
        em.Label("rt_ref_hash");                       // rdi -> rax
        em.MovRR(0, 7);
        em.ShrRI(0, 4);
        em.MovRI(10, unchecked((int)0x9E3779B9));      // mix (low half of golden constant)
        em.ImulRR(0, 10);
        em.Ret();

        // ---------- rt_win_write for windows uses import directly at call sites ----------
        if (win)
        {
            em.Label("rt_win_write");                  // (fd rdi: -11/-12, buf rsi, len rdx)
            em.Push(5);                                // push rbp
            em.MovRR(5, 4);                            // mov rbp, rsp
            em.MovRI(10, -16); em.AndRR(4, 10);        // and rsp, -16
            em.SubRI(4, 48);                           // shadow(32) + arg5 slot
            em.MovRI(0, 0);
            em.Store64(4, 32, 0);                      // [rsp+32] = NULL (5th arg)
            em.Load64Rip(1, "d_stdhandle_out");
            em.CmpRI(7, -11);
            em.Jcc("e", "rt_win_write_h");
            em.Load64Rip(1, "d_stdhandle_err");
            em.Label("rt_win_write_h");
            em.MovRR(8, 2);                            // r8 = len
            em.MovRR(2, 6);                            // rdx = buf
            em.LeaRip(9, "d_written");                 // r9 = &written
            em.CallRipMem("d_iat_WriteFile");
            em.MovRR(4, 5);                            // mov rsp, rbp
            em.Pop(5);                                 // pop rbp
            em.Ret();
        }
    }

    static int FieldOffsetOf(ClassSymbol c, string name) =>
        c?.Fields.FirstOrDefault(f => f.Name == name)?.Offset ?? 8;
}
