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
            // structs have NO header: fields start at offset 0
            int off = c.Base != null ? c.Base.BodyEnd : (c.IsStruct ? 0 : Header);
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
            // structs are 8-aligned; classes 16-aligned (header + fields)
            c.InstanceSize = c.IsStruct ? (off + 7) / 8 * 8 : (off + 15) / 16 * 16;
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

        // ---------- rt_alloc: bump allocation with zero fill (reg7 = size, rax = ptr) ----------
        // ptr scratch: r10 on x64/arm64, reg6 (esi/r5) on i386/arm32
        bool a32 = im.Opts.Arch == Arch.Arm32, x86 = im.Opts.Arch == Arch.X86;
        int ptrR = (x86 || a32) ? 6 : 10;
        em.Label("rt_alloc");
        em.Load64Rip(0, "d_bump");        // rax = old bump
        em.MovRR(ptrR, 0);                // ptr
        em.MovRR(2, 0); em.AddRR(2, 7);   // rdx = old + size
        em.Load64Rip(1, "d_commit_end");  // rcx = commit end
        em.CmpRR(2, 1);
        em.Jcc("a", "rt_alloc_grow");
        em.Label("rt_alloc_ok");
        em.Store64Rip("d_bump", 2);
        em.MovRR(1, 7);                   // rcx = size
        em.MovRR(7, ptrR);                // rdi = dst
        em.XorRR(0, 0);
        em.Cld();
        if (im.Opts.Arch == Arch.Arm64)
        {
            // A64 has no rep stosb — zero 8 bytes per step (sizes are 16-aligned).
            // Walk SEMANTIC 2 (dead: new bump already stored) so ptrR keeps the original.
            string zl = "rt_alloc_zero", zd = "rt_alloc_zdone";
            em.MovRR(2, ptrR);
            em.Label(zl);
            em.CmpRI(1, 8);
            em.Jcc("b", zd);
            em.Store64(2, 0, 31);                 // str xzr, [x2]
            em.AddRI(2, 8);
            em.SubRI(1, 8);
            em.Jmp(zl);
            em.Label(zd);
        }
        else if (a32)
        {
            // A32: zero 4 bytes per step, then a byte tail for non-word sizes.
            // reg0 is the zero value (XorRR above); SEMANTIC 2 is the walking copy
            // (dead: new bump already stored), ptrR keeps the ORIGINAL pointer.
            string zl = "rt_alloc_zero32", zb = "rt_alloc_zbytes32", zd = "rt_alloc_zdone32";
            em.MovRR(2, ptrR);
            em.Label(zl);
            em.CmpRI(1, 4);
            em.Jcc("b", zb);
            em.Store32(2, 0, 0);                  // str r0 (zero), [r2]
            em.AddRI(2, 4);
            em.SubRI(1, 4);
            em.Jmp(zl);
            em.Label(zb);
            em.CmpRI(1, 0);
            em.Jcc("e", zd);
            em.Store8(2, 0, 0);
            em.AddRI(2, 1);
            em.SubRI(1, 1);
            em.Jmp(zb);
            em.Label(zd);
        }
        else em.RepStosb();
        em.MovRR(0, ptrR);                // rax = ptr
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
            em.Load64Rip(0, "d_bump");        // recompute (ptrR/rax were caller-saved)
            em.MovRR(ptrR, 0);
            em.MovRR(2, 0); em.AddRR(2, 7);
            em.Jmp("rt_alloc_ok");
        }
        else em.Jmp("rt_throw_oom");

        // ---------- rt_memcpy: (dst, src, len) -> void (struct copies) ----------
        // args in the ABI arg registers: x64 rdi/rsi/rdx, A64 x0/x1/x2
        em.Label("rt_memcpy");
        if (im.Opts.Arch == Arch.Arm64 || a32)
        {
            // A64/A32: byte loop (dst, src, len in the rt arg regs)
            string mcp = "rt_mcp_loop", mdone = "rt_mcp_done";
            em.Label(mcp);
            em.CmpRI(2, 0);
            em.Jcc("e", mdone);
            em.Movzx8(3, 1, 0);                  // scratch = [src]
            em.Store8(0, 0, 3);                  // [dst] = scratch
            em.AddRI(0, 1);
            em.AddRI(1, 1);
            em.SubRI(2, 1);
            em.Jmp(mcp);
            em.Label(mdone);
        }
        else
        {
            // x64/i386: rep movsb (rdi=dst, rsi=src, rdx=len)
            em.MovRR(1, 2);                      // rcx = len
            em.Cld();
            em.RepMovsb();
        }
        em.Ret();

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
        em.ShlRI(2, 6);
        em.LeaRip(x86 ? 6 : 10, "d_handlers");
        em.AddRR(2, x86 ? 6 : 10);                     // rdx = record
        em.Load64(1, 2, 16);
        em.Store64Rip("d_hcount", 1);                  // pop handler(s)
        em.Load64(1, 2, 24);
        em.Store64Rip("d_tdepth", 1);                  // restore trace depth
        em.MovRI(1, 0);
        em.Store64Rip("d_inthrow", 1);                 // re-arm trace for the next throw
        if (x86)
        {
            em.Load64(6, 2, 0);                        // rsi = catchAddr
            em.Load64(3, 2, 8);                        // rbx = rsp state (scratch here)
            em.Load64Rip(0, "d_exc");                  // rax = exception
            em.MovRR(4, 3);                            // rsp = state at try entry
            em.Load64(1, 2, 32);                       // rcx = caller's rbp
            em.MovRR(5, 1);                            // rbp = frame at try entry
            em.JmpReg(6);
        }
        else
        {
            em.Load64(6, 2, 0);                        // rsi = catchAddr
            em.Load64(8, 2, 8);                        // r8 = rsp state
            em.Load64Rip(0, "d_exc");                  // rax = exception
            em.MovRR(4, 8);                            // rsp = state at try entry
            em.Load64(1, 2, 32);                       // caller's rbp/fp
            em.MovRR(5, 1);
            em.JmpReg(6);
        }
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
        if (win && opts.Arch == Arch.X64) { em.MovRR(1, 7); em.CallRipMem("d_iat_ExitProcess"); }
        else if (opts.Arch == Arch.X64) { em.Mov32RI(0, 231); em.Syscall(); }
        else if (opts.Arch == Arch.Arm64) { em.MovRR(0, 7); em.Mov32RI(8, 94); em.Syscall(); }   // exit_group, code in x0, nr in x8
        else if (a32) { em.MovRR(0, 7); em.Mov32RI(11, 248); em.Syscall(); }                     // exit_group (EABI 248), nr in r7 (semantic 11)
        else { em.MovRR(3, 7); em.Mov32RI(0, 1); em.Syscall(); }                                  // i386: code in ebx, exit in eax
        em.Ret();

        // ---------- rt_write_packed(rdi = char[] obj, rsi = char count, rdx = fd) ----------
        // Packs the low byte of each 16-bit element into a fresh buffer, then writes it.
        em.Label("rt_write_packed");
        bool narrowPk = x86 || a32;
        int pk = narrowPk ? 3 : 9;          // packed buffer register: on 32-bit use the
                                            // callee-saved slot (ebx / r4) — reg6 holds n!
        if (narrowPk) em.Push(3);           // preserve caller's reg3 across the helper
        em.Push(2);                          // fd
        em.Push(6);                          // n
        em.Push(7);                          // obj
        em.MovRR(7, 6);                      // rdi = size = n bytes
        em.Call("rt_alloc");                 // rax = packed buffer
        em.Pop(7);                           // rdi = obj
        em.Pop(6);                           // rsi = n
        em.Pop(2);                           // rdx = fd
        em.MovRR(pk, 0);                     // pk = packed
        em.XorRR(1, 1);                      // rcx = 0
        em.Label("wp_loop");
        em.CmpRR(1, 6);
        em.Jcc("ge", "wp_done");
        em.Movzx16Idx(0, 7, 1, 2, 16);       // eax = obj.data[rcx] (16-bit element)
        em.Store8Idx(pk, 0, 0, 1, 1);        // packed[rcx] = al
        em.AddRI(1, 1);
        em.Jmp("wp_loop");
        em.Label("wp_done");
        if (win && opts.Arch == Arch.X64)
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
            else if (a32)
            {
                em.MovRR(0, 2);              // r0 = fd
                em.MovRR(1, pk);             // r1 = buf (pk = r4)
                em.MovRR(2, 6);              // r2 = n
                em.Mov32RI(11, 4);           // __NR_write (r7 = semantic 11)
                em.Syscall();
            }
            else
            {
                em.MovRR(1, pk);             // ecx = buf
                em.MovRR(3, 2);              // ebx = fd (syscall ABI needs fd in ebx; pk is dead)
                em.MovRR(2, 6);              // edx = n
                em.Mov32RI(0, 4);            // __NR_write (i386)
                em.Syscall();
            }
            if (narrowPk) em.Pop(3);         // restore caller's reg3
            em.Ret();
        }

        // ---------- rt_sys_millis -> long (low in reg0, high in reg2 on 32-bit) ----------
        em.Label("rt_sys_millis");
        if (win && opts.Arch == Arch.X64) em.CallRipMem("d_iat_GetTickCount64");
        if (x86 || a32)
        {
            // i386/arm32 Linux: clock_gettime(26) — tv_sec and tv_nsec are
            // 4-byte fields. millis = sec*1000 + nsec/1e6 in 64-bit pair math.
            em.LeaRip(7, "d_timespec");
            if (x86)
            {
                em.Mov32RI(3, 1);                // ebx = CLOCK_MONOTONIC
                em.MovRR(1, 7);                  // ecx = tp
                em.Mov32RI(0, 26);               // eax = __NR_clock_gettime
                em.Syscall();
            }
            else
            {
                em.Mov32RI(6, 1);                // r5 = CLOCK_MONOTONIC
                em.MovRR(0, 6);                  // r0 = clock id
                em.MovRR(1, 7);                  // r1 = tp
                em.Mov32RI(11, 263);             // r7 = __NR_clock_gettime (EABI 263)
                em.Syscall();
            }
            // sec = [7], nsec = [7+4]
            if (x86)
            {
                // quotient first: q = nsec / 1000000 (park in reg3, preserved by rt_lmul64)
                em.Load64(0, 7, 4);              // eax = nsec
                em.Cdq32();                      // edx = sign (nsec >= 0)
                em.Mov32RI(1, 1000000);          // ecx = divisor
                em.B.AddRange(new byte[] { 0xF7, 0xF9 });   // idiv ecx -> eax = q
                em.MovRR(3, 0);                  // ebx = q (rt_lmul64 preserves ebx)
                // sec*1000 -> 64-bit
                em.Load64(2, 7, 0);              // ecx-side: sec
                em.Mov32RI(0, 1000);             // eax = R.lo
                em.XorRR(2, 2);                  // edx = R.hi = 0
                em.Load64(1, 7, 0);              // ecx = sec
                em.XorRR(6, 6);                  // esi = L.hi = 0
                em.Call("rt_lmul64");            // edx:eax = sec*1000
                em.AddRR(0, 3);                  // lo += q
                em.B.AddRange(new byte[] { 0x83, 0xD2, 0x00 });   // adc edx, 0
                // pair (eax, edx) -> convention (reg0, reg2)
            }
            else
            {
                // q = nsec / 1e6 via rt_udivmod64 (quotient only)
                em.Load64(2, 7, 4);              // r2 = nsec
                em.Mov32RI(0, 1000000);          // R.lo
                em.XorRR(1, 1);                  // R.hi
                em.XorRR(3, 3);                  // L.hi
                em.Call("rt_udivmod64");         // quot r0:r1
                em.MovRR(6, 0);                  // r5 = q (park; preserved by rt_lmul64)
                // sec*1000
                em.Load64(2, 7, 0);              // r2 = sec
                em.Mov32RI(0, 1000);             // R.lo
                em.XorRR(1, 1);                  // R.hi
                em.XorRR(3, 3);                  // L.hi
                em.Call("rt_lmul64");            // r0:r1 = sec*1000
                em.MovRR(2, 1);                  // pair (0,2)
                em.AddRR(0, 6);                  // lo += q
                EmitWord(em, 0xE2A22000u);       // adc r2, r2, #0
            }
            em.Ret();
        }
        else if (opts.Arch == Arch.Arm64)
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

        // ---------- rt_sys_sqrt / floor / ceil (d0 -> d0; pair on 32-bit) ----------
        em.Label("rt_sys_sqrt"); em.SqrtSD(0, 0); em.Ret();
        if (opts.Arch == Arch.X64 || opts.Arch == Arch.Arm64)
        {
            em.Label("rt_sys_floor"); em.RoundSD(0, 0, 10); em.Ret();
            em.Label("rt_sys_ceil"); em.RoundSD(0, 0, 11); em.Ret();
        }
        else
        {
            // ARM32: no vector floor — trunc via vcvt (FPSCR RZ) + adjust.
            // double comes in as the (reg0, reg2) pair and returns the same way.
            em.Label("rt_sys_floor");
            em.MovsdXmmFromGpr(0, 0);            // d0 = x
            em.CvtTsd2si32(6, 0);                // t = (int)x  (trunc)
            em.CvtSi2sd32(1, 6);                 // d1 = (double)t
            em.Ucomisd(1, 0);                    // t vs x
            string fDone = "rt_floor_done";
            em.Jcc("le", fDone);                 // t <= x  -> floor = t
            em.SubRI(6, 1);                      // t-- (x < t: x was not integer)
            em.Label(fDone);
            em.CvtSi2sd32(0, 6);                 // d0 = (double)floor
            em.MovsdGprFromXmm(0, 0);
            em.Ret();
            em.Label("rt_sys_ceil");
            em.MovsdXmmFromGpr(0, 0);
            em.CvtTsd2si32(6, 0);
            em.CvtSi2sd32(1, 6);
            em.Ucomisd(1, 0);
            string cDone = "rt_ceil_done";
            em.Jcc("ge", cDone);                 // t >= x -> ceil = t
            em.AddRI(6, 1);                      // t++
            em.Label(cDone);
            em.CvtSi2sd32(0, 6);
            em.MovsdGprFromXmm(0, 0);
            em.Ret();
        }

        // ---------- rt_isinstance(obj reg7, ti reg6) -> rax ----------
        em.Label("rt_isinstance");
        if (x86)
        {
            // i386 register budget: walk=r0, tmp=r1, array=r2, idx=r3
            em.TestRR(7, 7);
            em.Jcc("e", "rt_is_no");
            em.Load64(0, 7, 0);                        // vtable
            em.Load64(1, 0, 0);                        // obj ti (kept in r1)
            em.Load64(0, 6, 16);                       // TARGET flags decide class/iface
            em.TestRI(0, 1);
            em.Jcc("ne", "rt_is_iface");
            em.MovRR(0, 1);                            // cur = obj ti
            em.Label("rt_is_walk");
            em.CmpRR(0, 6);
            em.Jcc("e", "rt_is_yes");
            em.Load64(0, 0, 0);
            em.TestRR(0, 0);
            em.Jcc("ne", "rt_is_walk");
            em.Jmp("rt_is_no");
            em.Label("rt_is_iface");
            em.Load64(1, 1, 24);                       // iface count (obj ti still in r1)
            em.Load64(2, 1, 32);                       // iface ptr array
            em.XorRR(3, 3);
            em.Label("rt_is_loop");
            em.CmpRR(1, 3);
            em.Jcc("e", "rt_is_no");
            em.Load64Idx(0, 2, 3, 8, 0);               // ifaces[i]
            em.CmpRR(0, 6);
            em.Jcc("e", "rt_is_yes");
            em.AddRI(3, 1);
            em.Jmp("rt_is_loop");
        }
        else
        {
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
        }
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
        em.Label("rt_ref_hash");                       // reg7 -> rax
        em.MovRR(0, 7);
        em.ShrRI(0, 4);
        em.MovRI(x86 ? 6 : 10, unchecked((int)0x9E3779B9));   // mix (low half of golden constant)
        em.ImulRR(0, x86 ? 6 : 10);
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
        // ---------- rt_lmul64: 64x64 -> 64 multiply (low 64 bits) ----------
        //   i386:  eax=R.lo edx=R.hi ecx=L.lo esi=L.hi -> product edx:eax
        //   arm32: r0=R.lo r1=R.hi r2=L.lo r3=L.hi     -> product r0:r1
        // (the low 64 bits of the product are identical for signed/unsigned)
        em.Label("rt_lmul64");
        if (x86)
        {
            // push ebx; push edi; mov edi,edx; push eax; mul ecx;
            // mov ebx,edx; mov eax,edi; imul eax,ecx; add ebx,eax;
            // mov eax,[esp]; imul eax,esi; add ebx,eax; mov eax,[esp];
            // mul ecx; add edx,ebx; add esp,4; pop edi; pop ebx; ret
            foreach (var b in new byte[] {
                0x53, 0x57, 0x89, 0xD7, 0x50, 0xF7, 0xE1, 0x89, 0xD3, 0x89, 0xF8,
                0x0F, 0xAF, 0xC1, 0x01, 0xC3, 0x8B, 0x04, 0x24, 0x0F, 0xAF, 0xC6,
                0x01, 0xC3, 0x8B, 0x04, 0x24, 0xF7, 0xE1, 0x01, 0xDA, 0x83, 0xC4,
                0x04, 0x5F, 0x5B, 0xC3 }) em.B.Add(b);
        }
        else if (a32)
        {
            // sem3 (L.hi) arrives in physical r4; copy to r3 first.
            // mov r3, r4; push {r4,r5,r6}; umull r4,r5,r0,r2; mul r6,r1,r2;
            // add r5,r5,r6; mul r6,r0,r3; add r5,r5,r6; mov r0,r4; mov r1,r5;
            // pop {r4,r5,r6}; bx lr
            foreach (var w in new uint[] {
                0xE1A03004u, 0xE92D0070u, 0xE0854092u, 0xE0600192u, 0xE0855006u,
                0xE0600093u, 0xE0855006u, 0xE1A00004u, 0xE1A01005u,
                0xE8BD0070u, 0xE12FFF1Eu }) EmitWord(em, w);
        }

        // ---------- rt_udivmod64: unsigned 64/64 -> quotient + remainder ----------
        //   i386:  eax=R.lo edx=R.hi ecx=L.lo esi=L.hi -> quot edx:eax, rem ecx:esi
        //   arm32: r0=R.lo r1=R.hi r2=L.lo r3=L.hi     -> quot r0:r1,  rem r2:r3
        // Restoring shift-subtract division, 64 iterations. Preserves reg 3.
        em.Label("rt_udivmod64");
        if (x86)
        {
            foreach (var b in new byte[] {
                /* push ebx; push edi */ 0x53, 0x57,
                /* mov ebx,edx (R.hi) */ 0x89, 0xD3,
                /* mov edi,eax (R.lo) */ 0x89, 0xC7,
                /* mov eax,ecx (L.lo) */ 0x89, 0xC8,
                /* mov edx,esi (L.hi) */ 0x89, 0xF2,
                /* xor ecx,ecx */       0x31, 0xC9,
                /* push ecx x3 (remhi, remlo, counter) */ 0x51, 0x51, 0x51,
                /* mov dword [esp+8], 64 */ 0xC7, 0x44, 0x24, 0x08, 0x40, 0x00, 0x00, 0x00,
                /* loop: */
                /* shl eax,1 */        0xD1, 0xE0,
                /* rcl edx,1 */        0xD1, 0xD2,
                /* rcl dword [esp+4],1 */ 0xD1, 0x54, 0x24, 0x04,
                /* rcl dword [esp],1 */   0xD1, 0x14, 0x24,
                /* mov ecx,[esp+4] */  0x8B, 0x4C, 0x24, 0x04,
                /* sub ecx,edi */      0x29, 0xF9,
                /* mov esi,[esp] */    0x8B, 0x34, 0x24,
                /* sbb esi,ebx */      0x19, 0xDE,
                /* jnc keep (+9) */    0x73, 0x09,
                /* add [esp+4],edi */  0x01, 0x7C, 0x24, 0x04,
                /* adc [esp],ebx */    0x11, 0x1C, 0x24,
                /* jmp next (+3) */    0xEB, 0x03,
                /* keep: or eax,1 */   0x83, 0xC8, 0x01,
                /* next: dec [esp+8] */ 0xFF, 0x4C, 0x24, 0x08,
                /* jnz loop (back 42) */ 0x75, 0xD6,
                /* mov ecx,[esp+4] */  0x8B, 0x4C, 0x24, 0x04,
                /* mov esi,[esp] */    0x8B, 0x34, 0x24,
                /* add esp,12 */       0x83, 0xC4, 0x0C,
                /* pop edi */          0x5F,
                /* pop ebx */          0x5B,
                /* ret */              0xC3 }) em.B.Add(b);
        }
        else if (a32)
        {
            foreach (var w in new uint[] {
                0xE1A03004u,   /* mov r3, r4 (sem3 L.hi arrives in physical r4) */
                0xE92D01F0u,   /* push {r4-r8} */
                0xE1A04000u,   /* mov r4, r0   ; divisor lo */
                0xE1A05001u,   /* mov r5, r1   ; divisor hi */
                0xE1A06002u,   /* mov r6, r2   ; dividend lo */
                0xE1A07003u,   /* mov r7, r3   ; dividend hi */
                0xE3A08040u,   /* mov r8, #64 */
                0xE3A02000u,   /* mov r2, #0   ; rem lo */
                0xE3A03000u,   /* mov r3, #0   ; rem hi */
                0xE1B06096u,   /* loop: movs r6, r6, lsl #1 */
                0xE0A77007u,   /* adc r7, r7, r7 */
                0xE0A22002u,   /* adc r2, r2, r2 */
                0xE0A33003u,   /* adc r3, r3, r3 */
                0xE0522004u,   /* subs r2, r2, r4 */
                0xE0C33005u,   /* sbc r3, r3, r5 */
                0x2A000002u,   /* bcs keep (branch@6 -> keep@10, imm=+2) */
                0xE0922004u,   /* adds r2, r2, r4 */
                0xE0B33005u,   /* adc r3, r3, r5 */
                0xEA000000u,   /* b next (branch@9 -> subs@11, imm=0) */
                0xE3866001u,   /* keep: orr r6, r6, #1 */
                0xE2588001u,   /* next: subs r8, r8, #1 */
                0x1AFFFFF2u,   /* bne loop (branch@12 -> loop@0, imm=-14) */
                0xE1A00006u,   /* mov r0, r6 */
                0xE1A01007u,   /* mov r1, r7 */
                0xE8BD01F0u,   /* pop {r4-r8} */
                0xE12FFF1Eu }) /* bx lr */
            EmitWord(em, w);
        }

    // ---------- rt_udivmod32: unsigned 32/32 -> quotient + remainder ----------
    //   arm32 only: r0=divisor, r1=dividend -> r0=quotient, r1=remainder.
    //   Restoring shift-subtract, 32 iterations. Preserves r2/r3/r4 (sem 2/3/…).
    em.Label("rt_udivmod32");
    if (a32)
    {
        foreach (var w in new uint[] {
            0xE92D001Cu,   /* push {r2,r3,r4} */
            0xE3A02000u,   /* mov r2, #0      ; q = 0 */
            0xE3A03000u,   /* mov r3, #0      ; rem = 0 */
            0xE3A0C020u,   /* mov ip, #32 */
            0xE1B01081u,   /* loop: lsls r1, r1, #1        ; C = shifted-out bit */
            0xE0A33003u,   /* adc r3, r3, r3              ; rem = rem*2 + C */
            0xE1530000u,   /* cmp r3, r0                  ; rem >= divisor? */
            0x20433000u,   /* subhs r3, r3, r0            ; rem -= divisor */
            0xE0A22002u,   /* adc r2, r2, r2              ; q = q*2 + (rem>=div) */
            0xE25CC001u,   /* subs ip, ip, #1 */
            0x1AFFFFF8u,   /* bne loop */
            0xE1A00002u,   /* mov r0, r2      ; quotient -> r0 */
            0xE1A01003u,   /* mov r1, r3      ; remainder -> r1 */
            0xE8BD001Cu,   /* pop {r2,r3,r4} */
            0xE12FFF1Eu }) /* bx lr */
        EmitWord(em, w);
    }

    }

    static void EmitWord(IEmitter em, uint w)
    {
        em.B.Add((byte)w); em.B.Add((byte)(w >> 8)); em.B.Add((byte)(w >> 16)); em.B.Add((byte)(w >> 24));
    }

    static int FieldOffsetOf(ClassSymbol c, string name) =>
        c?.Fields.FirstOrDefault(f => f.Name == name)?.Offset ?? 8;
}
