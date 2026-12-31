namespace Sablec;

// ---------------------------------------------------------------------------
// ELF64 writer: static executables (Linux syscalls) and shared objects with
// exported symbols (for dlopen / ctypes).
// ---------------------------------------------------------------------------

public static class ElfWriter
{
    const int PT_LOAD = 1, PT_DYNAMIC = 2, PT_GNU_STACK = 0x6474E551;
    const int PF_X = 1, PF_W = 2, PF_R = 4;

    public static byte[] Write(ImageBuild im, bool shared)
    {
        if (im.Opts.Arch == Arch.X86 || im.Opts.Arch == Arch.Arm32)
            return Write32(im, shared);

        // ---- dynamic blobs first (they extend the RW segment) ----
        List<byte> dynstrBlob = new(), dynsymBlob = new(), hashBlob = new();
        List<long> dynamics = new();
        List<(string name, string target)> exports = im.Exports;
        if (shared)
        {
            dynstrBlob.AddRange(new byte[] { 0 });
            var nameOffs = new List<int>();
            foreach (var (name, _) in exports)
            {
                nameOffs.Add(dynstrBlob.Count);
                foreach (var ch in name) dynstrBlob.Add((byte)ch);
                dynstrBlob.Add(0);
            }
            dynsymBlob.AddRange(new byte[24]);          // null symbol
            for (int i = 0; i < exports.Count; i++)
            {
                dynsymBlob.AddRange(BitConverter.GetBytes(nameOffs[i]));
                dynsymBlob.AddRange(new byte[] { 0x12, 0, 1, 0 });   // GLOBAL FUNC, shndx=1 (.text)
                dynsymBlob.AddRange(BitConverter.GetBytes(0L));      // value (patched below)
                dynsymBlob.AddRange(BitConverter.GetBytes(0L));      // size
            }
            int n = exports.Count + 1;
            int nbucket = Math.Max(1, n);
            var buckets = new int[nbucket];
            var chains = new int[n];
            for (int i = 0; i < exports.Count; i++)
            {
                uint h = ElfHash(exports[i].name) % (uint)nbucket;
                chains[i + 1] = buckets[h];
                buckets[h] = i + 1;
            }
            hashBlob.AddRange(BitConverter.GetBytes(nbucket));
            hashBlob.AddRange(BitConverter.GetBytes(n));
            foreach (var b in buckets) hashBlob.AddRange(BitConverter.GetBytes(b));
            foreach (var c in chains) hashBlob.AddRange(BitConverter.GetBytes(c));
        }

        // ---- layout ----
        long ehdrSize = 64;
        int phnum = shared ? 5 : 4;   // LOAD, LOAD, LOAD, GNU_STACK (+ PT_DYNAMIC when shared)
        long phoff = ehdrSize;
        long phdrsSize = (long)phnum * 56;
        long ldBase = shared ? 0 : 0x400000;

        long codeOff = Align(ehdrSize + phdrsSize, 0x1000);
        long codeAddr = ldBase + codeOff;
        long dataOff = Align(codeOff + im.Code.Length, 0x1000);
        long dataAddr = ldBase + dataOff;
        long dataFilesz = im.DataInit.Length;
        long dataMemSz = im.DataSize;

        long hashOff = 0, dynsymOff = 0, dynstrOff = 0, dynOff = 0, blobTotal = 0;
        if (shared)
        {
            hashOff = Align8(dataMemSz);
            dynsymOff = hashOff + hashBlob.Count;
            dynstrOff = dynsymOff + dynsymBlob.Count;
            dynOff = dynstrOff + dynstrBlob.Count;
            blobTotal = dynOff + dynamics.Count * 8 - hashOff;
            dataMemSz += blobTotal;
            void Dyn(long tag, long val) { dynamics.Add(tag); dynamics.Add(val); }
            Dyn(4, dataAddr + hashOff);            // HASH
            Dyn(5, dataAddr + dynstrOff);          // STRTAB
            Dyn(6, dataAddr + dynsymOff);          // SYMTAB
            Dyn(10, dynstrBlob.Count);             // STRSZ
            Dyn(11, 24);                           // SYMENT
            Dyn(12, im.CodeSyms.TryGetValue("__init", out long io) ? codeAddr + io : 0);  // INIT
            Dyn(0, 0);
        }

        // section headers (shared only; needed for sane symbol tables)
        long shoff = 0; int shnum = 0;
        if (shared)
        {
            shnum = 4;   // null, .text, .data, .dynsym-ish placeholder not needed
            shoff = dataOff + dataMemSz;
        }

        // ---- patch code ----
        var code = PatchCode(im, codeAddr, dataAddr);

        // fill symbol values now that addresses are known
        if (shared)
        {
            for (int i = 0; i < exports.Count; i++)
            {
                long addr = im.CodeSyms.TryGetValue(exports[i].target, out long off) ? codeAddr + off : 0;
                int symPos = 24 * (i + 1);
                // patch value inside dynsymBlob (offset 8 in the 24-byte entry)
                byte[] v = BitConverter.GetBytes(addr);
                dynsymBlob[symPos + 8] = v[0]; dynsymBlob[symPos + 9] = v[1];
                dynsymBlob[symPos + 10] = v[2]; dynsymBlob[symPos + 11] = v[3];
            }
        }

        // ---- assemble ----
        using var ms = new MemoryStream();
        var w = new BinaryWriter(ms);

        w.Write(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        w.Write((ushort)(shared ? 3 : 2));       // ET_DYN / ET_EXEC
        w.Write(Abi.ElfMachine(im.Opts.Arch));   // e_machine
        w.Write(1u);
        w.Write(shared ? 0L : im.CodeSyms.TryGetValue("__init", out long ie) ? codeAddr + ie : 0);
        w.Write(phoff);
        w.Write(shoff);
        w.Write(0u);
        w.Write((ushort)64);
        w.Write((ushort)56);
        w.Write((ushort)phnum);
        w.Write((ushort)0);
        w.Write((ushort)64);                     // e_shentsize
        w.Write((ushort)shnum);
        w.Write((ushort)4);                      // e_shstrndx placeholder (null)

        long pos = phoff;
        void Ph(int type, long offset, long vaddr, long filesz, long memsz, int flags, long align)
        {
            ms.Position = pos;
            w.Write(type); w.Write((int)flags);
            w.Write(offset); w.Write(vaddr); w.Write(vaddr); w.Write(filesz); w.Write(memsz);
            w.Write(align);
            pos += 56;
        }
        Ph(PT_LOAD, 0, ldBase, codeOff, codeOff, PF_R, 0x1000);
        Ph(PT_LOAD, codeOff, codeAddr, code.Length, code.Length, PF_R | PF_X, 0x1000);
        Ph(PT_LOAD, dataOff, dataAddr, dataFilesz, dataMemSz, PF_R | PF_W, 0x1000);
        Ph(PT_GNU_STACK, 0, 0, 0, 0, PF_R | PF_W, 0x10);
        if (shared) Ph(PT_DYNAMIC, dataOff + dynOff, dataAddr + dynOff, dynamics.Count * 8, dynamics.Count * 8, PF_R | PF_W, 8);

        ms.Position = codeOff;
        w.Write(code);
        ms.Position = dataOff;
        w.Write(im.DataInit);
        ms.Position = dataOff + dataMemSz - blobTotal;
        if (shared)
        {
            w.Write(hashBlob.ToArray());
            w.Write(dynsymBlob.ToArray());
            w.Write(dynstrBlob.ToArray());
            foreach (var d in dynamics) w.Write(d);
        }
        // section headers
        if (shared)
        {
            ms.Position = shoff;
            // null
            w.Write(new byte[64]);
            // .text
            w.Write(new byte[40]); // name=0? we skip shstrtab; loaders tolerate name 0
            ms.Position = shoff + 64;
            w.Write(0u); w.Write(1u); w.Write((long)0x60000022); w.Write(codeAddr); w.Write(codeOff);
            w.Write(code.Length); w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u);
            w.Write(0L); w.Write(0L);
            ms.Position = shoff + 128;
            // .data
            w.Write(0u); w.Write(2u); w.Write(1u); w.Write(dataAddr); w.Write(dataOff);
            w.Write(dataMemSz); w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u);
            w.Write(0L); w.Write(0L);
        }
        return ms.ToArray();
    }

    static byte[] PatchCode(ImageBuild im, long codeAddr, long dataAddr)
    {
        var code = (byte[])im.Code.Clone();
        foreach (var p in im.Patches)
        {
            long targetAddr = Resolve(im, p.Target, codeAddr, dataAddr);
            switch (p.Kind)
            {
                case PatchKind.Rel32:
                case PatchKind.RipRel32:
                {
                    long fromAddr = codeAddr + p.Off + 4;
                    long val = targetAddr - fromAddr;
                    code[p.Off] = (byte)val;
                    code[p.Off + 1] = (byte)(val >> 8);
                    code[p.Off + 2] = (byte)(val >> 16);
                    code[p.Off + 3] = (byte)(val >> 24);
                    break;
                }
                case PatchKind.Abs32:
                {
                    long val = targetAddr + p.Addend;
                    code[p.Off] = (byte)val;
                    code[p.Off + 1] = (byte)(val >> 8);
                    code[p.Off + 2] = (byte)(val >> 16);
                    code[p.Off + 3] = (byte)(val >> 24);
                    break;
                }
                case PatchKind.Abs64:
                {
                    long val = targetAddr + p.Addend;
                    for (int i = 0; i < 8; i++) code[p.Off + i] = (byte)(val >> (8 * i));
                    break;
                }
                case PatchKind.Rel28:
                {
                    // A64 b/bl: 26-bit word offset at bits 0..25
                    int idx = (int)(p.Off >> 2);
                    uint word = BitConverter.ToUInt32(code, (int)p.Off);
                    long delta = (targetAddr - (codeAddr + p.Off)) >> 2;
                    word = (word & 0xFC000000u) | unchecked((uint)(delta & 0x03FFFFFF));
                    byte[] w = BitConverter.GetBytes(word);
                    Array.Copy(w, 0, code, (int)p.Off, 4);
                    _ = idx;
                    break;
                }
                case PatchKind.Rel19:
                {
                    // A64 b.cond/cbz: 19-bit word offset at bits 5..23
                    uint word = BitConverter.ToUInt32(code, (int)p.Off);
                    long delta = (targetAddr - (codeAddr + p.Off)) >> 2;
                    word = (word & 0xFFFF001Fu) | unchecked(((uint)(delta & 0x7FFFF)) << 5);
                    byte[] w = BitConverter.GetBytes(word);
                    Array.Copy(w, 0, code, (int)p.Off, 4);
                    break;
                }
                case PatchKind.AbsMovz:
                {
                    // A64 movz/movk x4 chain: absolute address in four imm16 fields
                    int reg = p.Addend & 31;
                    long a = targetAddr;
                    for (int i = 0; i < 4; i++)
                    {
                        uint word = (i == 0 ? 0xD2800000u : 0xF2800000u)
                                  | unchecked(((uint)i) << 21)
                                  | unchecked((((uint)(a >> (16 * i))) & 0xFFFF) << 5)
                                  | unchecked((uint)reg);
                        byte[] w = BitConverter.GetBytes(word);
                        Array.Copy(w, 0, code, (int)p.Off + 4 * i, 4);
                    }
                    break;
                }
                case PatchKind.AbsA32B:
                {
                    // A32 b/bl: 24-bit word offset at bits 0..25 (PC reads as addr+8)
                    uint word = BitConverter.ToUInt32(code, (int)p.Off);
                    long delta = (targetAddr - (codeAddr + p.Off + 8)) >> 2;
                    word = (word & 0xFF000000u) | unchecked((uint)(delta & 0x00FFFFFF));
                    byte[] w = BitConverter.GetBytes(word);
                    Array.Copy(w, 0, code, (int)p.Off, 4);
                    break;
                }
                case PatchKind.AbsA32Movw:
                {
                    // A32 movw/movt pair: absolute address in two imm16 fields
                    // movw: imm16 = addr & 0xFFFF  ([19:16]=hi nibble, [11:0]=lo 12)
                    // movt: imm16 = addr >> 16
                    long a = targetAddr + p.Addend;
                    for (int half = 0; half < 2; half++)
                    {
                        int pos = (int)p.Off + 4 * half;
                        uint word = BitConverter.ToUInt32(code, pos);
                        uint imm16 = (uint)((a >> (16 * half)) & 0xFFFF);
                        word &= 0xFFF0F000u;
                        word |= ((imm16 >> 12) & 0xF) << 16;
                        word |= imm16 & 0xFFF;
                        byte[] w = BitConverter.GetBytes(word);
                        Array.Copy(w, 0, code, pos, 4);
                    }
                    break;
                }
                default:
                    throw new Exception($"unknown patch kind {p.Kind} for target '{p.Target}'");
            }
        }
        return code;
    }

    static long Resolve(ImageBuild im, string sym, long codeAddr, long dataAddr)
    {
        if (sym == null)
        {
            var bad = im.Patches.FirstOrDefault(q => q.Target == null);
            var near = im.Patches
                .Select((q, i) => (q, i))
                .Where(t2 => t2.q.Target == null || Math.Abs(t2.q.Off - (bad?.Off ?? 0)) < 64)
                .Take(12)
                .Select(t2 => $"[{t2.i}] off={t2.q.Off:X} kind={t2.q.Kind} target={t2.q.Target ?? "<NULL>"}");
            throw new Exception($"patch with null target at code offset {bad?.Off:X}\n  " + string.Join("\n  ", near));
        }
        if (im.CodeSyms.TryGetValue(sym, out long c)) return codeAddr + c;
        if (im.DataSyms.TryGetValue(sym, out long d)) return dataAddr + d;
        throw new Exception($"unresolved symbol '{sym}'");
    }

    static string EnclosingSym(ImageBuild im, long off)
    {
        string best = "<none>";
        foreach (var kv in im.CodeSyms)
            if (kv.Value <= off && kv.Value > (im.CodeSyms.TryGetValue(best, out long b) ? b : -1))
                best = kv.Key;
        return best;
    }

    static uint ElfHash(string s)
    {
        uint h = 0;
        foreach (var ch in s) { h = (h << 4) + ch; uint g = h & 0xF0000000; if (g != 0) h ^= g >> 24; h &= ~g; }
        return h;
    }

    // ------------------------------------------------------------------
    // ELF32 writer (i386 / ARM32) — static executables. Shared objects on
    // 32-bit targets are not supported yet (see ARCHITECTURE.md).
    // ------------------------------------------------------------------
    static byte[] Write32(ImageBuild im, bool shared)
    {
        if (shared) throw new Exception("ELF32 shared objects are not supported yet (arch " + im.Opts.Arch + ")");
        var arch = im.Opts.Arch;

        // compute the load layout FIRST, then relocate — the patch step must
        // see exactly the same codeAddr/dataAddr the program headers describe
        long ehdr = 52, phnum = 4, phentsize = 32;
        long phoff = ehdr;
        long baseAddr = arch == Arch.Arm32 ? 0x8000u : 0x08048000u;
        long codeOff = Align(ehdr + phnum * phentsize, 0x1000);
        long codeAddr = baseAddr + codeOff;
        long dataOff = Align(codeOff + im.Code.Length, 0x1000);
        long dataAddr = baseAddr + dataOff;

        var code = PatchCode(im, codeAddr, dataAddr);

        using var ms = new MemoryStream();
        var w = new BinaryWriter(ms);

        long entry = codeAddr;   // __init is the first code symbol? — use the init symbol when present

        if (im.CodeSyms.TryGetValue("__init", out long io)) entry = codeAddr + io;

        // ELF32 header
        w.Write(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        w.Write((ushort)2);                      // ET_EXEC
        w.Write(Abi.ElfMachine(arch));
        w.Write(1u);                             // version
        w.Write((uint)entry);
        w.Write((uint)phoff);
        w.Write(0u);                             // shoff
        w.Write(0u);                             // flags
        w.Write((ushort)ehdr);
        w.Write((ushort)phentsize);
        w.Write((ushort)phnum);
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)0);

        void Ph(uint type, uint offset, uint vaddr, uint filesz, uint memsz, uint flags, uint align)
        {
            w.Write(type); w.Write(offset); w.Write(vaddr); w.Write(vaddr);
            w.Write(filesz); w.Write(memsz); w.Write(flags); w.Write(align);
        }
        Ph(1, 0, (uint)baseAddr, (uint)codeOff, (uint)codeOff, 5, 0x1000);                    // R headers
        Ph(1, (uint)codeOff, (uint)codeAddr, (uint)code.Length, (uint)code.Length, 5, 0x1000); // RX code
        Ph(1, (uint)dataOff, (uint)dataAddr, (uint)im.DataInit.Length, (uint)im.DataSize, 6, 0x1000); // RW data
        Ph(0x6474E551, 0, 0, 0, 0, 6, 0x10);                                                   // GNU_STACK

        ms.Position = codeOff;
        w.Write(code);
        ms.Position = dataOff;
        w.Write(im.DataInit);
        return ms.ToArray();
    }

    static long Align(long v, long a) => (v + a - 1) / a * a;
    static long Align8(long v) => (v + 7) / 8 * 8;
}
