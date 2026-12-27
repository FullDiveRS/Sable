namespace Sablec;

// ---------------------------------------------------------------------------
// PE32+ writer: Windows executables and DLLs.
//   - .text (RX): position-independent code
//   - .data (RW): initialized data + bss tail + IAT + import/export tables
//   - imports: kernel32
//   - exports: DLLs expose `Class_method` for public static methods
// ---------------------------------------------------------------------------

public static class PeWriter
{
    public static byte[] Write(ImageBuild im)
    {
        bool dll = im.Opts.Dll;

        var kernel32 = new List<string>(im.ImportNames);
        if (dll) kernel32.Remove("GetCommandLineW");
        var dllImports = new List<(string dll, List<string> funcs)>
        {
            ("kernel32.dll", kernel32),
        };
        if (!dll && im.ImportShell32.Count > 0)
            dllImports.Add(("shell32.dll", new List<string>(im.ImportShell32)));

        // ---- layout ----
        const long ImageBase = 0x140000000;
        const long SecAlign = 0x1000, FileAlign = 0x200;
        const long dosStub = 0x80;
        long headersSize = Align(dosStub + 4 + 20 + 240 + 2 * 40, FileAlign);
        long textRva = Align(headersSize, SecAlign);
        long codeSize = im.Code.Length;
        long textRaw = Align(codeSize, FileAlign);
        long dataRva = Align(textRva + codeSize, SecAlign);
        long dataOffFile = headersSize + textRaw;
        long dataVSize = im.DataSize;

        long importOffInData = Align(dataVSize, 16);
        long importBaseRva = dataRva + importOffInData;
        var importBlob = BuildImportBlob(dllImports, importBaseRva, out long iatRelOff, out long iatSize);
        long exportOffInData = importOffInData + importBlob.Length;
        var exportBlob = dll ? BuildExportBlob(im, dataRva + exportOffInData, textRva) : Array.Empty<byte>();
        long newVSize = exportOffInData + exportBlob.Length;
        long dataRawTotal = Align(Math.Max(im.DataInit.Length, newVSize), FileAlign);

        long dataAddrAbs = ImageBase + dataRva;
        long codeAddrAbs = ImageBase + textRva;

        var code = PatchCode(im, codeAddrAbs, dataAddrAbs);

        long sizeOfImage = Align(dataRva + newVSize, SecAlign);
        long total = dataOffFile + dataRawTotal;
        var img = new byte[total];

        void Put(long at, byte[] b) { Array.Copy(b, 0, img, at, b.Length); }
        void Put32(long at, long v) { img[at] = (byte)v; img[at + 1] = (byte)(v >> 8); img[at + 2] = (byte)(v >> 16); img[at + 3] = (byte)(v >> 24); }
        void Put64(long at, long v) { Put32(at, v); Put32(at + 4, v >> 32); }
        void Put16(long at, int v) { img[at] = (byte)v; img[at + 1] = (byte)(v >> 8); }

        img[0] = (byte)'M'; img[1] = (byte)'Z';
        Put32(0x3C, dosStub);
        img[dosStub] = (byte)'P'; img[dosStub + 1] = (byte)'E';

        long coff = dosStub + 4;
        if (im.Opts.Arch != Arch.X64)
            throw new Exception($"PE output for {im.Opts.Arch} is not supported yet (use --arch x64 for Windows targets)");
        Put16(coff, Abi.PeMachine(im.Opts.Arch));
        Put16(coff + 2, 2);
        Put16(coff + 16, 240);
        Put16(coff + 18, dll ? 0x2022 : 0x0022);

        long oh = coff + 20;
        Put16(oh, 0x20B);
        img[oh + 2] = 1;
        Put32(oh + 4, Align(codeSize, 0x200));
        Put32(oh + 16, (int)textRva);
        Put32(oh + 20, (int)textRva);
        Put64(oh + 24, ImageBase);
        Put32(oh + 32, (int)SecAlign);
        Put32(oh + 36, (int)FileAlign);
        Put16(oh + 40, 6); Put16(oh + 42, 0);
        Put16(oh + 44, 6); Put16(oh + 46, 0);
        Put16(oh + 48, 6); Put16(oh + 50, 0);
        Put32(oh + 52, (int)sizeOfImage);
        Put32(oh + 56, (int)headersSize);
        Put16(oh + 60, 3);
        Put16(oh + 62, 0x0100);
        Put64(oh + 64, 0x400000);
        Put64(oh + 72, 0x1000);
        Put64(oh + 80, 0x100000);
        Put64(oh + 88, 0x1000);
        Put32(oh + 100, 16);

        long dirs = oh + 108;
        if (dll && exportBlob.Length > 0)
        {
            Put32(dirs, dataRva + exportOffInData);
            Put32(dirs + 4, exportBlob.Length);
        }
        Put32(dirs + 8, importBaseRva);
        Put32(dirs + 12, importBlob.Length);
        Put32(dirs + 12 * 8, importBaseRva + iatRelOff);
        Put32(dirs + 12 * 8 + 4, iatSize);

        long sh = oh + 240;
        Put(sh, Section(".text", codeSize, textRva, textRaw, headersSize, unchecked((int)0x60000020)));
        Put(sh + 40, Section(".data", newVSize, dataRva, dataRawTotal, dataOffFile, unchecked((int)0xC0000040)));

        Put(headersSize, code);
        Put(dataOffFile, im.DataInit);
        Put(dataOffFile + importOffInData, importBlob);
        Put(dataOffFile + exportOffInData, exportBlob);
        return img;
    }

    // ---- imports ----
    // blob layout: [IDT (n+1)*20][dll names][hint/name entries][IFT arrays][IAT arrays]
    static byte[] BuildImportBlob(List<(string dll, List<string> funcs)> dlls, long baseRva, out long iatRelOff, out long iatSize)
    {
        var blob = new List<byte>();
        int n = dlls.Count;
        long idtSize = (n + 1) * 20;
        long cur = idtSize;

        var dllNameOff = new List<long>();
        foreach (var (dll, _) in dlls)
        {
            dllNameOff.Add(cur);
            foreach (var ch in dll) blob.Add((byte)ch);
            blob.Add(0);
            cur += dll.Length + 1;
        }
        var nameOffs = new List<List<long>>();
        foreach (var (_, funcs) in dlls)
        {
            var nl = new List<long>();
            foreach (var f in funcs)
            {
                nl.Add(cur);
                blob.Add(0); blob.Add(0);           // hint
                foreach (var ch in f) blob.Add((byte)ch);
                blob.Add(0);
                cur += 2 + f.Length + 1;
            }
            nameOffs.Add(nl);
        }
        var iftOffs = new List<long>();
        for (int d = 0; d < n; d++)
        {
            iftOffs.Add(cur);
            foreach (var off in nameOffs[d])
            {
                blob.AddRange(BitConverter.GetBytes(baseRva + off));
                cur += 8;
            }
            blob.AddRange(BitConverter.GetBytes(0L));
            cur += 8;
        }
        iatRelOff = cur;
        iatSize = 0;
        for (int d = 0; d < n; d++)
        {
            iatSize += (dlls[d].funcs.Count + 1) * 8;
            foreach (var off in nameOffs[d])
            {
                blob.AddRange(BitConverter.GetBytes(baseRva + off));
                cur += 8;
            }
            blob.AddRange(BitConverter.GetBytes(0L));
            cur += 8;
        }

        var idt = new byte[idtSize];
        for (int i = 0; i < n; i++)
        {
            Put(idt, i * 20, baseRva + iftOffs[i]);
            Put(idt, i * 20 + 12, baseRva + dllNameOff[i]);
            Put(idt, i * 20 + 16, baseRva + iatRelOff + i * (dlls[i].funcs.Count + 1) * 8);
        }
        var full = new byte[cur];
        Array.Copy(idt, full, idtSize);
        Array.Copy(blob.ToArray(), 0, full, idtSize, blob.Count);
        return full;
    }

    // ---- exports ----
    // blob layout: [dir 40][dll name][addr table][names][ordinals][name strings]
    static byte[] BuildExportBlob(ImageBuild im, long baseRva, long textRva)
    {
        var exports = im.Exports;
        string dllName = im.Opts.OutputName != null ? Path.GetFileName(im.Opts.OutputName) : "sable.dll";
        long afterName = 40 + dllName.Length + 1;
        long addrTableOff = Align(afterName, 4);
        long namesOff = addrTableOff + 4 * exports.Count;
        long ordOff = namesOff + 4 * exports.Count;

        var body = new List<byte>();
        foreach (var ch in dllName) body.Add((byte)ch);
        body.Add(0);
        body.AddRange(new byte[ordOff + 2 * exports.Count - (40 + body.Count)]);
        var nameStrOff = new List<long>();
        foreach (var (name, _) in exports)
        {
            nameStrOff.Add(body.Count);
            foreach (var ch in name) body.Add((byte)ch);
            body.Add(0);
        }
        for (int i = 0; i < exports.Count; i++)
        {
            long fnOff = im.CodeSyms.TryGetValue(exports[i].target, out long o) ? o : 0;
            PutL(body, addrTableOff - 40 + 4 * i, textRva + fnOff);
            PutL(body, namesOff - 40 + 4 * i, baseRva + nameStrOff[i]);
            PutL(body, ordOff - 40 + 2 * i, i);
        }
        var dir = new byte[40];
        Put(dir, 12, baseRva + 40);          // module name
        Put(dir, 16, 1);                     // ordinal base
        Put(dir, 20, exports.Count);
        Put(dir, 24, exports.Count);
        Put(dir, 28, baseRva + addrTableOff);
        Put(dir, 32, baseRva + namesOff);
        Put(dir, 36, baseRva + ordOff);

        var full = new byte[40 + body.Count];
        Array.Copy(dir, full, 40);
        Array.Copy(body.ToArray(), 0, full, 40, body.Count);
        return full;
    }

    static byte[] PatchCode(ImageBuild im, long codeAddrAbs, long dataAddrAbs)
    {
        var code = (byte[])im.Code.Clone();
        foreach (var p in im.Patches)
        {
            long targetAddr = Resolve(im, p.Target, codeAddrAbs, dataAddrAbs);
            long fromAddr = codeAddrAbs + p.Off + 4;
            long val = targetAddr - fromAddr;
            code[p.Off] = (byte)val;
            code[p.Off + 1] = (byte)(val >> 8);
            code[p.Off + 2] = (byte)(val >> 16);
            code[p.Off + 3] = (byte)(val >> 24);
        }
        return code;
    }

    static long Resolve(ImageBuild im, string sym, long codeAddr, long dataAddr)
    {
        if (im.CodeSyms.TryGetValue(sym, out long c)) return codeAddr + c;
        if (im.DataSyms.TryGetValue(sym, out long d)) return dataAddr + d;
        throw new Exception($"unresolved symbol '{sym}'");
    }

    static byte[] Section(string name, long vsize, long rva, long rawSize, long rawPtr, int chars)
    {
        var b = new byte[40];
        for (int i = 0; i < Math.Min(8, name.Length); i++) b[i] = (byte)name[i];
        Put(b, 8, vsize); Put(b, 12, rva); Put(b, 16, rawSize); Put(b, 20, rawPtr);
        Put(b, 36, chars);
        return b;
    }

    static void Put(byte[] b, long at, long v) { b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24); }
    static void PutL(List<byte> b, long at, long v) { b[(int)at] = (byte)v; b[(int)at + 1] = (byte)(v >> 8); b[(int)at + 2] = (byte)(v >> 16); b[(int)at + 3] = (byte)(v >> 24); }
    static long Align(long v, long a) => (v + a - 1) / a * a;
}
