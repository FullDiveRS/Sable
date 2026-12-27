#!/usr/bin/env python3
"""Core dump frame walker: read memory via PT_LOAD segments, walk RBP chain."""
import struct, sys

core_path, map_path, bin_path = sys.argv[1], sys.argv[2], sys.argv[3]
bdata = open(bin_path, 'rb').read()
e_phoff2 = struct.unpack_from('<Q', bdata, 0x20)[0]
e_phnum2 = struct.unpack_from('<H', bdata, 0x38)[0]
CODE_BASE = DATA_BASE = None
o2 = e_phoff2
for _ in range(e_phnum2):
    t2 = struct.unpack_from('<I', bdata, o2)[0]
    v2 = struct.unpack_from('<Q', bdata, o2+0x10)[0]
    fsz2 = struct.unpack_from('<Q', bdata, o2+0x20)[0]
    msz2 = struct.unpack_from('<Q', bdata, o2+0x28)[0]
    if t2 == 1:
        fl2 = struct.unpack_from('<I', bdata, o2+4)[0]
        if fl2 & 1: CODE_BASE = v2          # executable segment
        elif CODE_BASE is not None and DATA_BASE is None: DATA_BASE = v2
    o2 += 56
data = open(core_path, 'rb').read()

e_phoff = struct.unpack_from('<Q', data, 0x20)[0]
e_phentsize = struct.unpack_from('<H', data, 0x36)[0]
e_phnum = struct.unpack_from('<H', data, 0x38)[0]

segs = []
rip = rsp = rbp = rdi = None
off = e_phoff
for _ in range(e_phnum):
    p_type = struct.unpack_from('<I', data, off)[0]
    p_offset = struct.unpack_from('<Q', data, off + 0x08)[0]
    p_vaddr = struct.unpack_from('<Q', data, off + 0x10)[0]
    p_filesz = struct.unpack_from('<Q', data, off + 0x20)[0]
    if p_type == 1 and p_filesz > 0:
        segs.append((p_vaddr, p_filesz, p_offset))
    if p_type == 4:
        pos, end = p_offset, p_offset + p_filesz
        while pos + 12 <= end:
            namesz, descsz, ntype = struct.unpack_from('<III', data, pos)
            name = data[pos+12:pos+12+namesz]
            desc = pos + 12 + ((namesz + 3) & ~3)
            if desc + descsz > end: break
            if name.startswith(b'CORE') and ntype == 1 and descsz >= 144:
                base = desc + 112
                vals = struct.unpack_from('<20Q', data, base)
                rbp, rax, rsi, rdi, rip, rsp = vals[4], vals[10], vals[13], vals[14], vals[16], vals[19]
            pos = desc + ((descsz + 3) & ~3)
    off += e_phentsize

def read(addr, n):
    for vaddr, filesz, offset in segs:
        if vaddr <= addr < vaddr + filesz:
            fo = offset + (addr - vaddr)
            return data[fo:fo+n]
    return None

def sym_of(code_addr):
    code_off = code_addr - CODE_BASE
    syms = []
    for line in open(map_path):
        parts = line.split()
        if len(parts) == 2 and not line.startswith('#') and not parts[0].startswith('D'):
            try: syms.append((int(parts[0], 16), parts[1]))
            except ValueError: pass
    syms.sort()
    lo = None
    for o, name in syms:
        if o <= code_off: lo = (o, name)
        else: break
    return f"{lo[1]} + {code_off - lo[0]:#x}" if lo else f"code+{code_off:#x}"

print(f"RIP = {rip:#x}  ->  {sym_of(rip)}")
print(f"RSP = {rsp:#x}  RBP = {rbp:#x}  RDI = {rdi:#x}")
print("\nframe walk:")
cur_rbp = rbp
for i in range(12):
    if cur_rbp is None or cur_rbp == 0: break
    b = read(cur_rbp, 16)
    if not b: print("  <stack unreadable>"); break
    saved_rbp, ret = struct.unpack('<QQ', b)
    print(f"  frame {i}: rbp={cur_rbp:#x} ret={ret:#x} -> {sym_of(ret) if ret >= 0x401000 and ret < 0x413000 else '(not code)'}")
    if saved_rbp <= cur_rbp or saved_rbp - cur_rbp > 0x100000: break
    cur_rbp = saved_rbp
if rdi:
    v = read(rdi, 24)
    if v: print(f"\nobj@rdi: vt={struct.unpack_from('<Q', v, 0)[0]:#x} f8={struct.unpack_from('<Q', v, 8)[0]:#x} f16={struct.unpack_from('<Q', v, 16)[0]:#x}")
