#!/usr/bin/env python3
"""A64 instruction verifier: decodes the exact instruction subset the Sable
A64Emitter emits and reports any word it cannot decode. Full-binary sweep.

Usage: a64_decode.py <elf> [--verbose N]
"""
import struct, sys

def sext(v, bits):
    if v & (1 << (bits - 1)): v -= 1 << bits
    return v

def decode(w):
    op = w & 0xFFFFFFFF
    if op == 0xD65F03C0: return ("ret", "")
    if op == 0xD4000001: return ("svc", "#0")
    sf = (op >> 31) & 1
    R = 'x' if sf else 'w'
    hi = (op >> 24) & 0xFF

    # movz / movk (64-bit)
    if hi == 0xD2 or hi == 0xF2:
        hw = (op >> 21) & 3; imm = (op >> 5) & 0xFFFF; rd = op & 31
        return (f"{'movz' if hi==0xD2 else 'movk'} x{rd}, #{hex(imm)}, lsl #{hw*16}", "")
    # add/sub immediate (incl. adds/subs -> cmp)
    if hi in (0x11, 0x51, 0x91, 0xD1, 0x31, 0x71, 0xB1, 0xF1):
        sh = (op >> 22) & 1; imm = (op >> 10) & 0xFFF; rn = (op >> 5) & 31; rd = op & 31
        setf = hi in (0x31, 0x71, 0xB1, 0xF1)
        sub = (hi & 0x60) == 0x40
        nm = ("subs" if setf else "add") if not sub else ("cmp" if setf else "sub")
        if rd == 31 and setf: nm = "cmp" if sub else "cmn"
        if rd == 31 and not setf: return (f"mov sp/nz", "")
        return (f"{nm} {R}{rd}, {R}{rn}, #{imm << sh}", "")
    # add/sub/logic shifted register: pattern 010 01000 / 101 01010
    if (op >> 24) & 0xFF in (0x0B, 0x2B, 0x4B, 0x6B, 0x8B, 0xAB, 0xCB, 0xEB):
        nm = "add"
        if (op >> 29) & 3 == 2: nm = "sub"
        if (op >> 29) & 3 == 3: nm = "subs"
        rm = (op >> 16) & 31; rn = (op >> 5) & 31; rd = op & 31
        if (op >> 21) & 0x7 == 5 and nm == "sub": return ("msub-family", "")
        if rd == 31 and nm in ("subs",): return (f"cmp {R}{rn}, {R}{rm}", "")
        return (f"{nm} {R}{rd}, {R}{rn}, {R}{rm}", "")
    if (op >> 24) & 0xFF in (0x0A, 0x2A, 0x4A, 0x6A, 0x8A, 0xAA, 0xCA, 0xEA):
        rm = (op >> 16) & 31; rn = (op >> 5) & 31; rd = op & 31
        opc = (op >> 29) & 3
        nm = ("and", "orr", "eor", "ands")[opc]
        if rd == 31 and opc in (0, 3): return (f"{nm}/tst {R}{rn}, {R}{rm}", "")
        if opc == 1 and rn == 31: return (f"mov {R}{rd}, {R}{rm}", "")
        return (f"{nm} {R}{rd}, {R}{rn}, {R}{rm}", "")
    # ldr/str unsigned imm: 1x111001 opc imm12
    if (op >> 24) & 0x3F == 0x39:
        size = (op >> 30) & 3
        ld = (op >> 22) & 1
        imm = (op >> 10) & 0xFFF; rn = (op >> 5) & 31; rt = op & 31
        scale = 1 << size
        nm = ("ldr" if ld else "str")
        if size == 1: nm += "b"
        if size == 2: nm += "h"
        reg = 'x' if size == 3 else 'w'
        return (f"{nm} {reg}{rt}, [{'x' if (rn&31)==31 else 'x'}{rn & 31}, #{imm*scale}]", "")
    # ldur/stur: 1x111000 00 imm9 00
    if (op >> 24) & 0x3F == 0x38 or ((op >> 24) & 0x3F) in (0xF8 & 0x3F, 0xB8 & 0x3F, 0x78 & 0x3F):
        bits1011 = (op >> 10) & 3
        if bits1011 == 0 and (op >> 24) & 0x3F in (0xF8 & 0x3F, 0xB8 & 0x3F, 0x38 & 0x3F, 0x78 & 0x3F):
            imm = (op >> 12) & 0x1FF; rn = (op >> 5) & 31; rt = op & 31
            size = (op >> 30) & 3
            ld = (op >> 22) & 1
            nm = ("ldur" if ld else "stur")
            if size == 1: nm += "b"
            elif size == 2: nm += "h"
            return (f"{nm} {'x' if size==3 else 'w'}{rt}, [x{rn}, #{sext(imm, 9)}]", "")
    # ldr/str pre/post index (imm9 with bits 10-11 != 00)
    if (op >> 24) & 0x3F in (0xF8 & 0x3F, 0xB8 & 0x3F, 0x38, 0x78 & 0x3F):
        imm = (op >> 12) & 0x1FF; rn = (op >> 5) & 31; rt = op & 31
        mode = (op >> 10) & 3
        size = (op >> 30) & 3
        if mode in (1, 3):
            nm = ("ldr" if ((op >> 22) & 1) else "str")
            if size == 1: nm += "b"
            elif size == 2: nm += "h"
            return (f"{nm} {'x' if size==3 else 'w'}{rt}, pre/post", "")
    # ldrsw
    if (op >> 24) & 0x3F == 0xB0 or ((op >> 24) & 0xFF) == 0xB8 and False:
        pass
    if ((op >> 26) & 0x3F) == 0x2E and (op >> 28) == 0xA:
        return ("ldrsw", "")
    # b / bl
    if (op >> 26) == 0b100101: return ("bl", f"+{sext(op & 0x3FFFFFF, 26) * 4}")
    if (op >> 26) == 0b00101: return ("b", f"+{sext(op & 0x3FFFFFF, 26) * 4}")
    # b.cond
    if (op >> 24) == 0x54: return ("b.cond", f"+{sext((op >> 5) & 0x7FFFF, 19) * 4}")
    # cbz/cbnz
    if (op >> 24) & 0x7F in (0x34, 0x35, 0xB4, 0xB5):
        return ("cbz/cbnz", "")
    # br/blr
    if (op >> 10) & 0x3FFFFF == 0xD61F: return (f"br x{(op >> 5) & 31}", "")
    if (op >> 10) & 0x3FFFFF == 0xD63F: return (f"blr x{(op >> 5) & 31}", "")
    # cset/csinc family (Rn = wzr, cond field present)
    if (op >> 24) == 0x1A and ((op >> 5) & 31) == 31:
        rd = op & 31; cond = (op >> 12) & 15
        return (f"cset w{rd}, {['eq','ne','cs','cc','mi','pl','vs','vc','hi','ls','ge','lt','gt','le','al','nv'][cond]}", "")
    # sdiv/udiv (0x9AC00C00 / 0x9AC00800, 32-bit variants 0x1AC00C00 / 0x1AC00800)
    if (op & 0xFFE0FC00) in (0x9AC00C00, 0x9AC00800, 0x1AC00C00, 0x1AC00800):
        return ("sdiv/udiv", "")
    # lslv/lsrv/asrv (0x9AC22000 family)
    if (op & 0xFFE0FC00) in (0x9AC22000, 0x9AC22400, 0x9AC22800, 0x1AC22000, 0x1AC22400, 0x1AC22800):
        return ("lslv/lsrv/asrv", "")
    # msub/mul (0x9B000000 / 0x1B000000 family)
    if (op >> 24) in (0x9B, 0x1B) and (op >> 21) & 7 == 0:
        return ("mul/msub", "")
    # FP: 0001 1110 / 1001 1110
    if (op >> 24) & 0xFF in (0x1E, 0x9E):
        return ("fp-op", f"{op:08x}")
    # shifts via ubfm/sbfm (64/32-bit: 0b110100110, 0b100100110, 0b000100110, 0b010100110)
    if (op >> 23) & 0x1FF in (0b110100110, 0b100100110, 0b000100110, 0b010100110):
        immr = (op >> 16) & 63; imms = (op >> 10) & 63; rd = op & 31; rn = (op >> 5) & 31
        return (f"ubfm/sbfm x{rd}, x{rn}, #{immr}, #{imms}", "")
    # adr/adrp
    if (op >> 24) & 0x1F in (0x10, 0x90):
        return ("adr/adrp", "")
    # extended register-offset load/store region (0x28-0x3F high nibbles)
    if (op >> 24) & 0x3F in (0x38, 0x78, 0xB8 & 0x3F, 0xF8 & 0x3F):
        return ("ext ld/st reg-offset", "")
    return None

def main():
    path = sys.argv[1]
    data = open(path, 'rb').read()
    e_phoff = struct.unpack('<Q', data[0x20:0x28])[0]
    e_phentsize = struct.unpack('<H', data[0x36:0x38])[0]
    e_phnum = struct.unpack('<H', data[0x38:0x3A])[0]
    text_va = text_off = text_sz = None
    for i in range(e_phnum):
        off = e_phoff + i * e_phentsize
        p_type, p_flags = struct.unpack('<II', data[off:off+8])
        p_offset, p_vaddr, _, p_filesz = struct.unpack('<QQQQ', data[off+8:off+40])
        if p_flags & 1:
            text_va, text_off, text_sz = p_vaddr, p_offset, p_filesz
    n = text_sz // 4
    bad = 0
    kinds = {}
    for i in range(n):
        w = struct.unpack('<I', data[text_off + i*4:text_off + i*4 + 4])[0]
        if w == 0: continue
        d = decode(w)
        if d is None:
            if bad < 12:
                print(f"UNDECODED @va={text_va + i*4:#x} word={w:08x}")
            bad += 1
        else:
            kinds[d[0].split()[0]] = kinds.get(d[0].split()[0], 0) + 1
    print(f"decoded {n - bad}/{n} words; undecoded={bad}")
    top = sorted(kinds.items(), key=lambda x: -x[1])[:14]
    print("top:", ", ".join(f"{k}={v}" for k, v in top))

main()
