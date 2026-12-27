#!/usr/bin/env python3
"""Verify every patch in a Sable ELF binary resolves to its intended target.

Usage: verify_patches.py <binary> <binary.patches> <binary.map>

Patch kinds (from Emitter.cs):
  0 = PK_Rel32     call/jmp/jcc rel32; disp32 begins at Off; target = Off+4+disp
  1 = PK_RipRel32  rip-relative disp32 at Off;    target = Off+4+disp
  2 = PK_Abs64     8-byte absolute address stored at Off (code or data)
  3 = PK_Rel32Data rel32 inside data section
"""
import struct, sys

binpath, patchpath, mappath = sys.argv[1], sys.argv[2], sys.argv[3]
data = open(binpath, 'rb').read()

# ---- use program headers (custom writer may not have sane section names) ----
e_phoff = struct.unpack('<Q', data[0x20:0x28])[0]
e_phentsize = struct.unpack('<H', data[0x36:0x38])[0]
e_phnum = struct.unpack('<H', data[0x38:0x3a])[0]
text_va = text_off = data_va = data_off = 0
for i in range(e_phnum):
    o = e_phoff + i * e_phentsize
    p_type, p_flags = struct.unpack('<II', data[o:o+8])
    p_offset, p_vaddr, p_paddr, p_filesz, p_memsz = struct.unpack('<QQQQQ', data[o+8:o+48])
    if p_flags & 1:  # PF_X
        text_va, text_off = p_vaddr, p_offset
    elif p_type == 1 and p_flags & 2:  # PF_W load
        data_va, data_off = p_vaddr, p_offset

# ---- parse map: code symbols (6 hex) and data symbols (D + 6 hex) ----
code_syms, data_syms = {}, {}
for line in open(mappath):
    line = line.strip()
    if not line or line.startswith('#'): continue
    parts = line.split()
    if len(parts) != 2: continue
    sym, off = parts[1], parts[0]
    if off.startswith('D'):
        try: data_syms[sym] = int(off[1:], 16)
        except ValueError: pass
    else:
        try: code_syms[sym] = int(off, 16)
        except ValueError: pass

def addr_of(sym):
    if sym in code_syms: return text_va + code_syms[sym]
    if sym in data_syms: return data_va + data_syms[sym]
    return None

bad = 0
checked = 0
for line in open(patchpath):
    line = line.strip()
    if not line: continue
    kind_s, off_s, tgt_s = None, None, None
    toks = line.split()
    for t in toks:
        if t.startswith('kind='): kind_s = t[5:]
        elif t.startswith('off='): off_s = t[4:]
        elif t.startswith('target='): tgt_s = t[7:]
    if kind_s is None:  # format "K off=X target=Y"
        kind_s = toks[0]
        for t in toks[1:]:
            if t.startswith('off='): off_s = t[4:]
            elif t.startswith('target='): tgt_s = t[7:]
    kind = int(kind_s); off = int(off_s, 16); tgt = tgt_s

    want = addr_of(tgt)
    if want is None:
        print(f"MISSING-SYMBOL kind={kind} off={off:X} target={tgt}")
        bad += 1
        continue

    if kind in (0, 1):
        # disp32 at text_off+off; resolved = (text_va+off+4) + disp
        fo = text_off + off
        disp = struct.unpack('<i', data[fo:fo+4])[0]
        got = text_va + off + 4 + disp
        checked += 1
        if got != want:
            print(f"BAD kind={kind} off={off:X} target={tgt}: encoded->{got:X} want->{want:X} (delta {got-want})")
            bad += 1
    elif kind == 2:
        fo = text_off + off
        got = struct.unpack('<Q', data[fo:fo+8])[0]
        checked += 1
        if got != want:
            print(f"BAD-abs64 off={off:X} target={tgt}: {got:X} != {want:X}")
            bad += 1
    elif kind == 3:
        fo = data_off + off
        disp = struct.unpack('<i', data[fo:fo+4])[0]
        got = data_va + off + 4 + disp
        checked += 1
        if got != want:
            print(f"BAD-rel32data off={off:X} target={tgt}: {got:X} != {want:X}")
            bad += 1

print(f"checked {checked} patches, {bad} bad, "
      f"{len(code_syms)} code syms, {len(data_syms)} data syms")
