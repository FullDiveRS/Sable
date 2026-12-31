#!/usr/bin/env python3
"""i386 user-mode simulator for Sable compiler output.

Loads a static ELF32 executable produced by `sablec --arch x86` and runs it,
emulating the x86 instruction subset the backend emits plus the Linux int 0x80
syscall gate. Exits with the guest's exit code.

  python3 i386_sim.py <elf> [args...] [--arg X]... [--trace] [--maxsteps N]
  python3 i386_sim.py --selftest
"""
import sys, struct, time, math

MASK = 0xFFFFFFFF

class Fault(Exception):
    pass

def mask8(size):
    return 0xFFFFFFFF if size == 4 else 0xFF

class Sim:
    def __init__(self, trace=False, maxsteps=500_000_000):
        self.pages = {}                        # sparse paged memory (4 KB pages, full 4 GB space)
        self.PAGEBITS = 12
        self.PAGESZ = 1 << self.PAGEBITS
        self.trace = trace
        self.maxsteps = maxsteps
        self.regs = [0] * 8                    # eax ecx edx ebx esp ebp esi edi
        self.xmm = [0.0] * 8
        self.cf = self.pf = self.zf = self.sf = self.of = 0
        self.df = 0
        self.eip = 0
        self.exit_code = None
        self.bump = 0
        self.brk = 0
        self.warned = set()
        self.out = {1: sys.stdout.buffer, 2: sys.stderr.buffer}

    # ---------- memory ----------
    def _page(self, a):
        idx = a >> self.PAGEBITS
        pg = self.pages.get(idx)
        if pg is None:
            pg = self.pages[idx] = bytearray(self.PAGESZ)
        return pg, a & (self.PAGESZ - 1)

    def rd8(self, a):
        a &= MASK
        pg, o = self._page(a)
        return pg[o]

    def rd(self, a, n):
        a &= MASK
        pg, o = self._page(a)
        if o + n <= self.PAGESZ:
            return int.from_bytes(pg[o:o+n], 'little')
        v = 0
        for i in range(n):
            v |= self.rd8(a + i) << (8 * i)
        return v

    def wr(self, a, v, n):
        a &= MASK
        pg, o = self._page(a)
        if o + n <= self.PAGESZ:
            pg[o:o+n] = (v & ((1 << (8*n)) - 1)).to_bytes(n, 'little')
            return
        for i in range(n):
            p2, o2 = self._page(a + i)
            p2[o2] = (v >> (8*i)) & 0xFF

    def blit(self, a, data):
        """Bulk copy bytes into memory (ELF loading, argv strings)."""
        n = len(data)
        if n == 0: return
        pg, o = self._page(a)
        if o + n <= self.PAGESZ:
            pg[o:o+n] = data
            return
        first = self.PAGESZ - o
        pg[o:] = data[:first]
        self.blit(a + first, bytes(data[first:]))

    # ---------- flags ----------
    def set_parity(self, v):
        self.pf = 1 if bin(v & 0xFF).count('1') % 2 == 0 else 0
    def set_sz(self, v):
        self.sf = (v >> 31) & 1
        self.zf = 1 if (v & MASK) == 0 else 0
    def do_add(self, a, b, carry=0):
        r = a + b + carry
        res = r & MASK
        self.cf = 1 if r > MASK else 0
        self.of = 1 if ((~(a ^ b)) & (a ^ res) & 0x80000000) else 0
        self.set_sz(res); self.set_parity(res)
        return res
    def do_sub(self, a, b, borrow=0):
        r = a - b - borrow
        res = r & MASK
        self.cf = 1 if r < 0 else 0
        self.of = 1 if ((a ^ b) & (a ^ res) & 0x80000000) else 0
        self.set_sz(res); self.set_parity(res)
        return res
    def do_logic(self, res):
        self.cf = self.of = 0
        self.set_sz(res); self.set_parity(res)
        return res & MASK

    # ---------- ModRM ----------
    def modrm(self):
        op = self.rd8(self.eip); self.eip += 1
        mod = op >> 6; reg = (op >> 3) & 7; rm = op & 7
        if mod == 3:
            return reg, rm, None
        off = 0
        if rm == 4:   # SIB
            sib = self.rd8(self.eip); self.eip += 1
            scale = sib >> 6; idx = (sib >> 3) & 7; base = sib & 7
            off = self.regs[base]
            if idx != 4: off += self.regs[idx] << scale
            if base == 5 and mod == 0:
                off = self.rd(self.eip, 4); self.eip += 4
        elif rm == 5 and mod == 0:
            off = self.rd(self.eip, 4); self.eip += 4
        else:
            off = self.regs[rm]
        if mod == 1:
            d = self.rd8(self.eip); self.eip += 1
            if d >= 128: d -= 256
            off += d
        elif mod == 2:
            off = self.rd(self.eip, 4); self.eip += 4
        return reg, rm, off & MASK

    # ---------- execution ----------
    def run(self):
        steps = 0
        while self.exit_code is None:
            steps += 1
            if steps > self.maxsteps:
                print(f"i386_sim: step limit exceeded pc={self.eip:#x}", file=sys.stderr); sys.exit(4)
            pc0 = self.eip
            if self.trace:
                print(f"pc={pc0:#x} {self.rd(pc0, 6).to_bytes(6,'little').hex()}")
            try:
                self.step()
            except Fault as e:
                print(f"i386_sim: fault at pc={pc0:#x}: {e}", file=sys.stderr); sys.exit(3)

    def step(self):
        R = self.regs
        op = self.rd8(self.eip); self.eip += 1
        # rep prefix: dispatch string ops
        if op == 0xF3:
            nxt = self.rd8(self.eip)
            if nxt in (0xA4, 0xA5, 0xAA, 0xAB):
                self.eip += 1
                self.rep_op(nxt); return
            # else fall through (e.g. F2-escaped SSE handled below)
            op = nxt; self.eip += 1
        if op == 0x0F:
            self.op0f(); return
        if 0x50 <= op <= 0x57:
            R[4] -= 4; self.wr(R[4], R[op & 7], 4); return
        if 0x58 <= op <= 0x5F:
            R[op & 7] = self.rd(R[4], 4); R[4] += 4; return
        if op == 0x6A:
            d = self.rd8(self.eip); self.eip += 1
            if d >= 128: d -= 256
            R[4] -= 4; self.wr(R[4], d & MASK, 4); return
        if op == 0x68:
            d = self.rd(self.eip, 4); self.eip += 4
            R[4] -= 4; self.wr(R[4], d, 4); return
        if op == 0x90: return
        if op == 0xA1:   # mov eax, [moffs32]
            a = self.rd(self.eip, 4); self.eip += 4
            R[0] = self.rd(a, 4); return
        if op == 0xA3:   # mov [moffs32], eax
            a = self.rd(self.eip, 4); self.eip += 4
            self.wr(a, R[0], 4); return
        if op == 0xC3:
            self.eip = self.rd(R[4], 4); R[4] += 4; return
        if op in (0xFE, 0xFF):
            # group: ext0=inc, ext1=dec, ext2=call r/m, ext4=jmp r/m, ext6=push
            reg, rm, addr = self.modrm()
            size = 1 if op == 0xFE else 4
            m = mask8(size)
            ext = reg
            if ext in (0, 1):
                v = (R[rm] & m) if addr is None else self.rd(addr, size)
                res = self.do_add(v, 1) if ext == 0 else self.do_sub(v, 1)
                res &= m
                if addr is None:
                    R[rm] = (R[rm] & ~m & MASK) | res if size == 1 else res
                else:
                    self.wr(addr, res, size)
                return
            if ext == 2:   # call r/m32
                tgt = R[rm] if addr is None else self.rd(addr, 4)
                R[4] -= 4; self.wr(R[4], self.eip, 4)
                self.eip = tgt; return
            if ext == 4:   # jmp r/m32
                self.eip = R[rm] if addr is None else self.rd(addr, 4); return
            if ext == 6 and size == 4:   # push r/m32
                v = R[rm] if addr is None else self.rd(addr, 4)
                R[4] -= 4; self.wr(R[4], v, 4); return
            print(f"i386_sim: unimplemented FF ext {ext} at pc={self.eip-2:#x}", file=sys.stderr); sys.exit(3)
        if op == 0xC9:   # leave
            R[4] = R[5]
            R[5] = self.rd(R[4], 4); R[4] += 4; return
        if op == 0x60:   # pusha
            orig_esp = R[4]
            for r in (0, 1, 2, 3, 4, 5, 6, 7):
                v = orig_esp if r == 4 else R[r]
                R[4] -= 4; self.wr(R[4], v, 4)
            return
        if op == 0x61:   # popa
            for r in (7, 6, 5, 3, 2, 1, 0):   # esp slot is discarded
                R[r] = self.rd(R[4], 4); R[4] += 4
            R[4] += 4
            return
        if op == 0xE8:
            rel = self.rd(self.eip, 4); self.eip += 4
            nxt = self.eip
            R[4] -= 4; self.wr(R[4], nxt, 4)
            self.eip = (self.eip + rel) & MASK; return
        if op == 0xE9:
            rel = self.rd(self.eip, 4); self.eip = (self.eip + 4 + rel) & MASK; return
        if op == 0xEB:
            rel = self.rd8(self.eip); self.eip += 1
            if rel >= 128: rel -= 256
            self.eip = (self.eip + rel) & MASK; return
        if 0x70 <= op <= 0x7F:
            rel = self.rd8(self.eip); self.eip += 1
            if rel >= 128: rel -= 256
            if self.cond(op & 0xF): self.eip = (self.eip + rel) & MASK
            return
        if op == 0xCD:
            n = self.rd8(self.eip); self.eip += 1
            if n == 0x80: self.syscall()
            else: print(f"i386_sim: int {n:#x}", file=sys.stderr); sys.exit(3)
            return
        if op == 0xFC: self.df = 0; return
        if op == 0xFD: self.df = 1; return
        if op == 0x98:   # cwde
            v = R[0] & 0xFFFF
            if v & 0x8000: v |= 0xFFFF0000
            R[0] = v; return
        if op == 0x99:   # cdq
            R[2] = MASK if R[0] & 0x80000000 else 0; return
        if op == 0x88:
            reg, rm, addr = self.modrm()
            if addr is None: R[rm] = (R[rm] & 0xFFFFFF00) | (R[reg] & 0xFF)
            else: self.wr(addr, R[reg] & 0xFF, 1)
            return
        if op == 0x89:
            reg, rm, addr = self.modrm()
            if addr is None: R[rm] = R[reg]
            else: self.wr(addr, R[reg], 4)
            return
        if op == 0x8A:
            reg, rm, addr = self.modrm()
            v = self.rd(addr, 1) if addr is not None else R[rm] & 0xFF
            R[reg] = (R[reg] & 0xFFFFFF00) | v
            return
        if op == 0x8B:
            reg, rm, addr = self.modrm()
            R[reg] = self.rd(addr, 4) if addr is not None else R[rm]
            return
        if op == 0x8D:   # lea
            reg, rm, addr = self.modrm()
            R[reg] = addr if addr is not None else R[rm]
            return
        if op in (0x69, 0x6B):  # imul r32, r/m32, imm
            reg, rm, addr = self.modrm()
            b = R[rm] if addr is None else self.rd(addr, 4)
            if op == 0x6B:
                v = self.rd8(self.eip); self.eip += 1
                if v >= 128: v -= 256
            else:
                v = self.rd(self.eip, 4); self.eip += 4
                if v >= (1 << 31): v -= (1 << 32)
            sa = b - (1<<32) if b & 0x80000000 else b
            full = sa * v
            self.cf = self.of = 0 if -(1 << 31) <= full < (1 << 31) else 1
            R[reg] = full & MASK; return
        if op in (0x00,0x01,0x02,0x03,0x08,0x09,0x0A,0x0B,0x10,0x11,0x12,0x13,0x18,0x19,0x1A,0x1B,
                  0x20,0x21,0x22,0x23,0x28,0x29,0x2A,0x2B,0x30,0x31,0x32,0x33,0x38,0x39,0x3A,0x3B,
                  0x84,0x85):
            self.alu(op); return
        if op in (0x83, 0x81):
            reg, rm, addr = self.modrm()
            if op == 0x83:
                v = self.rd8(self.eip); self.eip += 1
                if v >= 128: v -= 256
                v &= MASK
            else:
                v = self.rd(self.eip, 4); self.eip += 4
            self.alu_ext(reg, rm, addr, v); return
        if op == 0xF7:
            reg, rm, addr = self.modrm()
            v = R[rm] if addr is None else self.rd(addr, 4)
            self.f7group(reg, rm, addr, v); return
        if 0x40 <= op <= 0x47:  # inc r32
            r = op & 7; R[r] = self.do_add(R[r], 1); return
        if 0x48 <= op <= 0x4F:  # dec r32
            r = op & 7; R[r] = self.do_sub(R[r], 1); return
        if 0xB0 <= op <= 0xB7:  # mov r8, imm8
            R[op & 7] = (R[op & 7] & 0xFFFFFF00) | self.rd8(self.eip); self.eip += 1; return
        if 0xB8 <= op <= 0xBF:  # mov r32, imm32
            R[op & 7] = self.rd(self.eip, 4); self.eip += 4; return
        if op in (0xC0, 0xC1, 0xD0, 0xD1, 0xD2, 0xD3):
            self.shiftgrp(op); return
        if op == 0xC6:
            reg, rm, addr = self.modrm()
            v = self.rd8(self.eip); self.eip += 1
            if addr is None: R[rm] = (R[rm] & 0xFFFFFF00) | v
            else: self.wr(addr, v, 1)
            return
        if op == 0xC7:
            reg, rm, addr = self.modrm()
            v = self.rd(self.eip, 4); self.eip += 4
            if addr is None: R[rm] = v
            else: self.wr(addr, v, 4)
            return
        if op == 0xF2:
            op2 = self.rd8(self.eip); self.eip += 1
            if op2 == 0x0F:
                op3 = self.rd8(self.eip); self.eip += 1
                if op3 in (0x2A, 0x2C):   # cvtsi2sd / cvttsd2si
                    self.sse_f2(op3); return
                self.sse0f(op3); return
            self.sse_f2(op2); return
        if op == 0x66:
            op2 = self.rd8(self.eip); self.eip += 1
            if op2 == 0x0F:
                op3 = self.rd8(self.eip); self.eip += 1
                if op3 == 0x2E:
                    reg, rm, addr = self.modrm()
                    b = self.xmm[rm] if addr is None else struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
                    self.ucomisd(self.xmm[reg], b); return
                if op3 == 0x3A:
                    op4 = self.rd8(self.eip); self.eip += 1
                    if op4 == 0x0B:  # roundsd
                        reg, rm, addr = self.modrm()
                        mode = self.rd8(self.eip); self.eip += 1
                        b = self.xmm[rm] if addr is None else struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
                        if mode == 10: self.xmm[reg] = float(math.floor(b))
                        elif mode == 11: self.xmm[reg] = float(math.ceil(b))
                        elif mode == 1: self.xmm[reg] = float(math.trunc(b))
                        else: self.xmm[reg] = float(round(b))
                        return
            if op2 in (0x89, 0x8B):  # 16-bit mov
                reg, rm, addr = self.modrm()
                if op2 == 0x89:
                    v = R[reg] & 0xFFFF
                    if addr is None: R[rm] = (R[rm] & 0xFFFF0000) | v
                    else: self.wr(addr, v, 2)
                else:
                    v = self.rd(addr, 2) if addr is not None else R[rm] & 0xFFFF
                    R[reg] = v
                return
        if op in (0x04, 0x0C, 0x14, 0x1C, 0x24, 0x2C, 0x34, 0x3C):
            # short ALU forms with AL as implicit destination
            v = self.rd8(self.eip); self.eip += 1
            ext = (op >> 3) & 7
            self.alu_ext8(ext, 0, None, v); return
        print(f"i386_sim: unimplemented opcode {op:02x} at pc={self.eip-1:#x}", file=sys.stderr); sys.exit(3)

    def op0f(self):
        R = self.regs
        op2 = self.rd8(self.eip); self.eip += 1
        if 0x80 <= op2 <= 0x8F:   # jcc rel32
            rel = self.rd(self.eip, 4); self.eip += 4
            if self.cond(op2 & 0xF): self.eip = (self.eip + rel) & MASK
            return
        if 0x90 <= op2 <= 0x9F:   # setcc r/m8
            reg, rm, addr = self.modrm()
            v = 1 if self.cond(op2 & 0xF) else 0
            if addr is None: R[rm] = (R[rm] & 0xFFFFFF00) | v
            else: self.wr(addr, v, 1)
            return
        if op2 in (0xB6, 0xB7, 0xBE, 0xBF):  # movzx/movsx
            reg, rm, addr = self.modrm()
            if addr is None:
                v = R[rm] & (0xFF if op2 in (0xB6, 0xBE) else 0xFFFF)
            else:
                v = self.rd(addr, 1 if op2 in (0xB6, 0xBE) else 2)
            if op2 >= 0xBE:
                bits = 8 if op2 == 0xBE else 16
                if v & (1 << (bits-1)): v -= (1 << bits)
            R[reg] = v & MASK; return
        if op2 == 0xAF:  # imul r32, r/m32
            reg, rm, addr = self.modrm()
            b = R[rm] if addr is None else self.rd(addr, 4)
            sa = R[reg] - (1<<32) if R[reg] & 0x80000000 else R[reg]
            sb = b - (1<<32) if b & 0x80000000 else b
            full = sa * sb
            self.cf = self.of = 0 if -(1 << 31) <= full < (1 << 31) else 1
            R[reg] = full & MASK; return
        if op2 in (0xA4, 0xA5, 0xAC, 0xAD):  # shld/shrd
            reg, rm, addr = self.modrm()
            srcv = R[reg]
            dstv = R[rm] if addr is None else self.rd(addr, 4)
            if op2 in (0xA5, 0xAD):
                n = R[1] & 0x1F      # cl (masked)
            else:
                n = self.rd8(self.eip); self.eip += 1
                n &= 31
            if n == 0: return
            if op2 in (0xA4, 0xA5):   # shld dst, src
                res = ((dstv << n) | (srcv >> (32 - n))) & MASK
                self.cf = (srcv >> (32 - n)) & 1
            else:                      # shrd dst, src
                res = ((dstv >> n) | (srcv << (32 - n))) & MASK
                self.cf = (dstv >> (n - 1)) & 1
            self.set_sz(res); self.set_parity(res)
            if addr is None: R[rm] = res
            else: self.wr(addr, res, 4)
            return
        if op2 in (0x10, 0x11, 0x2E, 0x58, 0x59, 0x5C, 0x5E, 0x51):
            self.sse0f(op2); return
        if op2 in (0x2A, 0x2C):
            self.sse_f2(op2); return
        print(f"i386_sim: unimplemented 0F {op2:02x} at pc={self.eip-2:#x}", file=sys.stderr); sys.exit(3)

    def alu(self, op):
        R = self.regs
        base = op & 0xFE
        reg, rm, addr = self.modrm()
        src = R[reg]
        if base == 0x84:  # test
            if addr is None: self.do_logic(src & R[rm])
            else: self.do_logic(src & self.rd(addr, 4))
            return
        size = 4 if op & 1 else 1
        dst = R[rm] if addr is None else self.rd(addr, size)
        m = mask8(size)
        if op & 2:  # forms like 02/0A/..: reg <- reg op r/m
            ext = (op >> 3) & 7
            if ext == 0: res = self.do_add(src & m, dst & m)
            elif ext == 1: res = self.do_logic((src | dst) & m)
            elif ext == 2: res = self.do_add(src & m, dst & m, self.cf)
            elif ext == 3: res = self.do_sub(src & m, dst & m, self.cf)
            elif ext == 4: res = self.do_logic((src & dst) & m)
            elif ext == 5: res = self.do_sub(src & m, dst & m)
            elif ext == 6: res = self.do_logic((src ^ dst) & m)
            elif ext == 7: self.do_sub(src & m, dst & m); return
            R[reg] = res & MASK if size == 4 else (R[reg] & 0xFFFFFF00) | (res & 0xFF)
            return
        # 00/01.. forms: r/m <- r/m op reg
        if base == 0x00: res = self.do_add(dst & m, src & m)
        elif base == 0x08: res = self.do_logic((dst | src) & m)
        elif base == 0x10: res = self.do_add(dst & m, src & m, self.cf)
        elif base == 0x18: res = self.do_sub(dst & m, src & m, self.cf)
        elif base == 0x20: res = self.do_logic((dst & src) & m)
        elif base == 0x28: res = self.do_sub(dst & m, src & m)
        elif base == 0x30: res = self.do_logic((dst ^ src) & m)
        elif base == 0x38: self.do_sub(dst & m, src & m); return
        else: return
        if addr is None: R[rm] = res
        else: self.wr(addr, res, size)

    def alu_ext(self, ext, rm, addr, v):
        R = self.regs
        dst = R[rm] if addr is None else self.rd(addr, 4)
        if ext == 0: res = self.do_add(dst, v)
        elif ext == 1: res = self.do_logic(dst | v)
        elif ext == 2: res = self.do_add(dst, v, self.cf)
        elif ext == 3: res = self.do_sub(dst, v, self.cf)
        elif ext == 4: res = self.do_logic(dst & v)
        elif ext == 5: res = self.do_sub(dst, v)
        elif ext == 6: res = self.do_logic(dst ^ v)
        elif ext == 7: self.do_sub(dst, v); return
        else: return
        if addr is None: R[rm] = res
        else: self.wr(addr, res, 4)

    def alu_ext8(self, ext, rm, addr, v):
        R = self.regs
        dst = (R[rm] & 0xFF) if addr is None else self.rd(addr, 1)
        if ext == 0: res = self.do_add(dst, v & 0xFF)
        elif ext == 1: res = self.do_logic((dst | v) & 0xFF)
        elif ext == 2: res = self.do_add(dst, v & 0xFF, self.cf)
        elif ext == 3: res = self.do_sub(dst, v & 0xFF, self.cf)
        elif ext == 4: res = self.do_logic((dst & v) & 0xFF)
        elif ext == 5: res = self.do_sub(dst, v & 0xFF)
        elif ext == 6: res = self.do_logic((dst ^ v) & 0xFF)
        elif ext == 7: self.do_sub(dst, v & 0xFF); return
        else: return
        if addr is None: R[rm] = (R[rm] & 0xFFFFFF00) | (res & 0xFF)
        else: self.wr(addr, res & 0xFF, 1)

    def f7group(self, ext, rm, addr, v):
        R = self.regs
        if ext == 0:  # test imm32
            imm = self.rd(self.eip, 4); self.eip += 4
            self.do_logic(v & imm); return
        if ext == 2:  # not
            res = (~v) & MASK
            if addr is None: R[rm] = res
            else: self.wr(addr, res, 4)
            return
        if ext == 3:  # neg
            res = self.do_sub(0, v)
            if addr is None: R[rm] = res
            else: self.wr(addr, res, 4)
            return
        if ext == 4:  # mul
            full = R[0] * v
            R[0] = full & MASK; R[2] = (full >> 32) & MASK
            self.cf = self.of = 1 if R[2] != 0 else 0
            return
        if ext == 5:  # imul
            sa = R[0] - (1<<32) if R[0] & 0x80000000 else R[0]
            sv = v - (1<<32) if v & 0x80000000 else v
            full = sa * sv
            R[0] = full & MASK; R[2] = (full >> 32) & MASK
            self.cf = self.of = 0 if -(1<<31) <= full < (1<<31) else 1
            return
        if ext == 6:  # div
            if v == 0: raise Fault("divide by zero (div)")
            num = (R[2] << 32) | R[0]
            R[0] = (num // v) & MASK; R[2] = (num % v) & MASK
            return
        if ext == 7:  # idiv
            sa = R[2] - (1<<32) if R[2] & 0x80000000 else R[2]
            sb = R[0] - (1<<32) if R[0] & 0x80000000 else R[0]
            num = (sa << 32) | sb
            sv = v - (1<<32) if v & 0x80000000 else v
            if sv == 0: raise Fault("divide by zero (idiv)")
            q = int(abs(num) // abs(sv)) * (1 if (num < 0) == (sv < 0) else -1)
            r = num - q * sv
            R[0] = q & MASK; R[2] = r & MASK
            return

    def shiftgrp(self, op):
        R = self.regs
        reg, rm, addr = self.modrm()
        v = R[rm] if addr is None else self.rd(addr, 4)
        kind = reg
        if op in (0xC0, 0xC1):
            n = self.rd8(self.eip); self.eip += 1
        elif op in (0xD0, 0xD1):
            n = 1
        else:
            n = R[1] & 0xFF
        n &= 31
        if n == 0: return
        if kind in (4, 6):   # shl/sal
            self.cf = (v >> (32 - n)) & 1
            res = (v << n) & MASK
            self.of = (((res >> 31) & 1) ^ self.cf) if n == 1 else 0
        elif kind == 5:      # shr
            self.cf = (v >> (n - 1)) & 1
            res = (v >> n) & MASK
            self.of = (res >> 31) & 1 if n == 1 else 0
        elif kind == 7:      # sar
            sv = v - (1<<32) if v & 0x80000000 else v
            self.cf = (v >> (n - 1)) & 1
            res = (sv >> n) & MASK
            self.of = (res >> 31) & 1 if n == 1 else 0
        elif kind == 0:      # rol
            res = ((v << n) | (v >> (32 - n))) & MASK
            self.cf = res & 1
        elif kind == 1:      # ror
            res = ((v >> n) | (v << (32 - n))) & MASK
            self.cf = (res >> 31) & 1
        elif kind == 2:      # rcl: 33-bit rotate left through carry
            old_cf = self.cf
            if n == 1:
                self.cf = (v >> 31) & 1
                res = ((v << 1) | old_cf) & MASK
            else:
                res = ((v << n) | (old_cf << (n - 1)) | (v >> (33 - n))) & MASK
                self.cf = (v >> (32 - n)) & 1
        elif kind == 3:      # rcr: 33-bit rotate right through carry
            old_cf = self.cf
            res = ((v >> n) | (old_cf << (32 - n)) | (v << (33 - n))) & MASK
            self.cf = (v >> (n - 1)) & 1
        else:
            raise Fault(f"shift kind {kind}")
        self.set_sz(res); self.set_parity(res)
        if addr is None: R[rm] = res
        else: self.wr(addr, res, 4)

    def sse0f(self, op3):
        reg, rm, addr = self.modrm()
        if op3 == 0x2E:   # ucomisd
            b = self.xmm[rm] if addr is None else struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
            self.ucomisd(self.xmm[reg], b); return
        if op3 == 0x10:   # movsd
            if addr is None: self.xmm[reg] = self.xmm[rm]
            else: self.xmm[reg] = struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
            return
        if op3 == 0x11:
            if addr is None: self.xmm[rm] = self.xmm[reg]
            else: self.wr(addr, int.from_bytes(struct.pack('<d', self.xmm[reg]), 'little'), 8)
            return
        self.arith_sd(op3, reg, rm, addr)

    def sse_f2(self, op2):
        reg, rm, addr = self.modrm()
        if op2 == 0x2A:   # cvtsi2sd xmm, r/m32
            v = self.regs[rm] if addr is None else self.rd(addr, 4)
            if v & 0x80000000: v -= (1 << 32)
            self.xmm[reg] = float(v); return
        if op2 == 0x2C:   # cvttsd2si r32, xmm
            b = self.xmm[rm] if addr is None else struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
            self.regs[reg] = int(b) & MASK; return
        if op2 == 0x10:
            if addr is None: self.xmm[reg] = self.xmm[rm]
            else: self.xmm[reg] = struct.unpack('<d', self.rd(addr, 8).to_bytes(8,'little'))[0]
            return
        if op2 == 0x11:
            if addr is None: self.xmm[rm] = self.xmm[reg]
            else: self.wr(addr, int.from_bytes(struct.pack('<d', self.xmm[reg]), 'little'), 8)
            return
        self.arith_sd(op2, reg, rm, addr)

    def arith_sd(self, op3, reg, rm, addr):
        b = self.xmm[rm] if addr is None else struct.unpack('<d', self.rd(addr, 8).to_bytes(8, 'little'))[0]
        a = self.xmm[reg]
        if op3 == 0x58: self.xmm[reg] = a + b
        elif op3 == 0x5C: self.xmm[reg] = a - b
        elif op3 == 0x59: self.xmm[reg] = a * b
        elif op3 == 0x5E: self.xmm[reg] = a / b
        elif op3 == 0x51: self.xmm[reg] = math.sqrt(a)
        else: raise Fault(f"sse op {op3:02x}")

    def ucomisd(self, a, b):
        if a != a or b != b:
            self.zf = self.pf = self.cf = 1
        elif a == b: self.zf, self.pf, self.cf = 1, 0, 0
        elif a < b: self.zf, self.pf, self.cf = 0, 0, 1
        else: self.zf, self.pf, self.cf = 0, 0, 0
        self.sf = self.of = 0

    def cond(self, c):
        return [
            self.of, 1 - self.of,
            self.cf, 1 - self.cf,
            self.zf, 1 - self.zf,
            1 if (self.cf or self.zf) else 0, 0 if (self.cf or self.zf) else 1,
            self.sf, 1 - self.sf,
            self.pf, 1 - self.pf,
            1 if self.sf != self.of else 0, 1 if self.sf == self.of else 0,
            1 if (self.zf or self.sf != self.of) else 0,
            0 if (self.zf or self.sf != self.of) else 1,
        ][c]

    def rep_op(self, base):
        R = self.regs
        d = 4 if self.df == 0 else -4
        db = 1 if self.df == 0 else -1
        if base == 0xA4:
            while R[1]:
                self.wr(R[7], self.rd8(R[6]), 1); R[7] += db; R[6] += db; R[1] -= 1
        elif base == 0xA5:
            while R[1]:
                self.wr(R[7], self.rd(R[6], 4), 4); R[7] += d; R[6] += d; R[1] -= 1
        elif base == 0xAA:
            while R[1]:
                self.wr(R[7], R[0] & 0xFF, 1); R[7] += db; R[1] -= 1
        elif base == 0xAB:
            while R[1]:
                self.wr(R[7], R[0], 4); R[7] += d; R[1] -= 1

    def syscall(self):
        R = self.regs
        nr = R[0]
        if nr in (1, 252):
            code = R[3] & 0xFF
            self.exit_code = code
            return
        if nr == 4:
            fd, buf, cnt = R[3], R[1], R[2]
            data = bytes(self.rd(buf + i, 1) for i in range(cnt))
            f = self.out.get(fd)
            if f: f.write(data); f.flush()
            R[0] = cnt & MASK; return
        if nr == 3:
            fd, buf, cnt = R[3], R[1], R[2]
            data = sys.stdin.buffer.read(cnt) if fd == 0 else b""
            for i, b in enumerate(data): self.wr(buf + i, b, 1)
            R[0] = len(data); return
        if nr in (90, 192):
            if nr == 90:
                ptr = R[3]
                ln = self.rd(ptr + 4, 4)
            else:
                ln = R[1]
            size = (ln + 4095) & ~4095
            a = (self.bump + 4095) & ~4095
            self.bump = a + size
            # fresh pages are zero-filled by construction; nothing to zero here
            R[0] = a; return
        if nr == 26:
            tp = R[1]
            now = time.time()
            sec = int(now); nsec = int((now - sec) * 1e9)
            self.wr(tp, sec & MASK, 4); self.wr(tp + 4, nsec & MASK, 4)
            R[0] = 0; return
        if nr == 45:
            self.brk = R[1] if R[1] else self.brk
            R[0] = self.brk; return
        if nr not in self.warned:
            self.warned.add(nr)
            print(f"i386_sim: warning unimplemented syscall {nr} (ENOSYS)", file=sys.stderr)
        R[0] = (-38) & MASK

def load_elf(path, argv_extra):
    data = open(path, 'rb').read()
    if data[:4] != b'\x7fELF' or data[4] != 1:
        print("i386_sim: not an ELF32 file", file=sys.stderr); sys.exit(2)
    e_entry, e_phoff = struct.unpack_from('<II', data, 24)
    e_phentsize, e_phnum = struct.unpack_from('<HH', data, 42)
    sim = Sim()
    highest = 0
    for i in range(e_phnum):
        off = e_phoff + i * e_phentsize
        ptype = struct.unpack_from('<I', data, off)[0]
        if ptype != 1: continue
        p_offset, p_vaddr = struct.unpack_from('<II', data, off + 4)
        p_filesz, p_memsz = struct.unpack_from('<II', data, off + 16)
        sim.blit(p_vaddr, data[p_offset:p_offset + p_filesz])
        highest = max(highest, p_vaddr + p_memsz)
    sim.bump = (highest + 0x400000) & ~0xFFF
    sim.brk = sim.bump
    top = 0xBFFFF000          # classic i386 Linux stack top
    args = ["prog"] + argv_extra
    sp = top
    strs = []
    for a in args:
        b = a.encode() + b"\0"
        sp -= len(b)
        sim.blit(sp, b)
        strs.append(sp)
    sp &= ~0xF
    count = len(args)
    sp -= 4 * (count + 2)
    sp &= ~0xF
    sim.wr(sp, count, 4)
    for i, s in enumerate(strs): sim.wr(sp + 4 + 4 * i, s, 4)
    sim.wr(sp + 4 + 4 * count, 0, 4)
    sim.regs[4] = sp
    sim.eip = e_entry
    return sim

def selftest():
    ok = fail = 0
    def t(name, fn):
        nonlocal ok, fail
        try:
            fn(); print(f"ok   {name}"); ok += 1
        except AssertionError as e:
            print(f"FAIL {name}: {e}"); fail += 1
    def run(code, setup=None):
        s = Sim()
        # epilogue: snapshot eax/ecx/edx/ebx/esi/edi to 0x9000, then exit(26)
        code = bytes(code) + bytes([
            0xA3, 0x00, 0x90, 0x00, 0x00,             # mov [0x9000], eax
            0x89, 0x0D, 0x04, 0x90, 0x00, 0x00,       # mov [0x9004], ecx
            0x89, 0x15, 0x08, 0x90, 0x00, 0x00,       # mov [0x9008], edx
            0x89, 0x1D, 0x0C, 0x90, 0x00, 0x00,       # mov [0x900C], ebx
            0x89, 0x35, 0x10, 0x90, 0x00, 0x00,       # mov [0x9010], esi
            0x89, 0x3D, 0x14, 0x90, 0x00, 0x00,       # mov [0x9014], edi
            0xB8, 0x01, 0x00, 0x00, 0x00, 0xBB, 0x1A, 0x00, 0x00, 0x00, 0xCD, 0x80,
        ])
        s.blit(0x1000, bytes(code))
        s.regs[4] = 0xBFF00000
        s.eip = 0x1000
        if setup: setup(s)
        s.run()
        return s

    def regs(s):
        return [s.rd(0x9000 + 4*i, 4) for i in range(6)]

    def t64add():
        s = run([
            0xB8, 0xEF, 0xBE, 0xAD, 0xDE, 0xBA, 0x01, 0x00, 0x00, 0x00,
            0xBB, 0x78, 0x56, 0x34, 0x12, 0xB9, 0x02, 0x00, 0x00, 0x00,
            0x01, 0xD8, 0x11, 0xCA,
        ])
        total = 0xDEADBEEF + 0x12345678
        r = regs(s)
        assert r[0] == total & MASK, hex(r[0])
        assert r[2] == 1 + 2 + (1 if total > MASK else 0), hex(r[2])
    t("64-bit add/adc", t64add)

    def t64neg():
        s = run([0xB8, 0x01, 0x00, 0x00, 0x00, 0xBA, 0x00, 0x00, 0x00, 0x00,
                 0xF7, 0xD8, 0x83, 0xD2, 0x00, 0xF7, 0xDA])
        r = regs(s)
        assert r[0] == MASK and r[2] == MASK, (hex(r[0]), hex(r[2]))
    t("64-bit neg", t64neg)

    def t_shld():
        # shld edx, eax, 4  (modrm C2: dst=rm=edx, src=reg=eax)
        # edx=0, eax=0x80000001 -> edx = (0<<4) | (0x80000001 >> 28) = 8
        s = run([0xB8, 0x01, 0x00, 0x00, 0x80, 0xBA, 0x00, 0x00, 0x00, 0x00,
                 0x0F, 0xA4, 0xC2, 0x04])
        assert regs(s)[2] == 0x8, hex(regs(s)[2])
    t("shld", t_shld)

    def t_shrd():
        # shrd edx, eax, 4  (modrm C2: dst=rm=edx, src=reg=eax)
        # edx=0x80000000, eax=0xFFFFFFFF
        # -> edx = (0x80000000>>4) | ((0xFFFFFFFF << 28) & 0xFFFFFFFF) = 0xF8000000
        s = run([0xB8, 0xFF, 0xFF, 0xFF, 0xFF, 0xBA, 0x00, 0x00, 0x00, 0x80,
                 0x0F, 0xAC, 0xC2, 0x04])
        assert regs(s)[2] == 0xF8000000, hex(regs(s)[2])
    t("shrd", t_shrd)

    def t_mul():
        s = run([0xB8, 0x00, 0x00, 0x01, 0x00, 0xB9, 0x00, 0x00, 0x01, 0x00, 0xF7, 0xE1])
        r = regs(s)
        assert r[0] == 0 and r[2] == 1
    t("mul 32x32->64", t_mul)

    def t_idiv():
        s = run([0xB8, 0x9C, 0xFF, 0xFF, 0xFF, 0x99, 0xB9, 0x07, 0x00, 0x00, 0x00, 0xF7, 0xF9])
        r = regs(s)
        assert r[0] == (-14) & MASK, hex(r[0])
        assert r[2] == (-2) & MASK, hex(r[2])
    t("idiv signed", t_idiv)

    def t_ucomisd_nan():
        s = run([0x66, 0x0F, 0x2E, 0xC1],
                setup=lambda s: (s.xmm.__setitem__(0, float('nan')), s.xmm.__setitem__(1, 1.0)))
        assert s.zf == 1 and s.pf == 1 and s.cf == 1
    t("ucomisd NaN", t_ucomisd_nan)

    def t_roundsd():
        s = run([0x66, 0x0F, 0x3A, 0x0B, 0xC8, 0x0A],
                setup=lambda s: s.xmm.__setitem__(0, 3.7))
        assert s.xmm[1] == 3.0, s.xmm[1]
    t("roundsd floor", t_roundsd)

    def t_rep_movsb():
        def setup(s):
            s.blit(0x2000, bytes([1,2,3,4]))
        s = run([0xBE, 0x00, 0x20, 0x00, 0x00, 0xBF, 0x00, 0x30, 0x00, 0x00,
                 0xB9, 0x04, 0x00, 0x00, 0x00, 0xFC, 0xF3, 0xA4], setup=setup)
        assert [s.rd8(0x3000 + i) for i in range(4)] == [1,2,3,4]
    t("rep movsb", t_rep_movsb)

    def t_setcc():
        s = run([0xB8, 0x05, 0x00, 0x00, 0x00, 0x83, 0xF8, 0x05, 0x0F, 0x94, 0xC3])
        assert regs(s)[3] & 0xFF == 1
    t("setcc", t_setcc)

    def t_cvt():
        s = run([0xB8, 0x07, 0x00, 0x00, 0x00, 0xF2, 0x0F, 0x2A, 0xC0, 0xF2, 0x0F, 0x2C, 0xC8])
        assert regs(s)[1] == 7, hex(regs(s)[1])
    t("cvtsi2sd/cvttsd2si", t_cvt)

    def t_call_ret():
        # 0x1000 call 0x100C | 0x1005 mov eax,42 | 0x100A jmp 0x1012
        # 0x100C mov eax,7 | 0x1011 ret -> back to 0x1005, then jmp past function
        s = run([0xE8, 0x07, 0x00, 0x00, 0x00, 0xB8, 0x2A, 0x00, 0x00, 0x00,
                 0xEB, 0x06, 0xB8, 0x07, 0x00, 0x00, 0x00, 0xC3])
        assert regs(s)[0] == 42, hex(regs(s)[0])
    t("call/ret", t_call_ret)

    def t_imul_imm8():
        s = run([0xB8, 0x0A, 0x00, 0x00, 0x00, 0x6B, 0xC8, 0x07])   # imul ecx, eax, 7
        assert regs(s)[1] == 70, hex(regs(s)[1])
    t("imul imm8", t_imul_imm8)

    def t_integration():
        expect = (1234 * 5678) // 10 & 0xFF
        code = bytes([
            0xB8, 0xD2, 0x04, 0x00, 0x00,   # mov eax, 1234
            0xBB, 0x2E, 0x16, 0x00, 0x00,   # mov ebx, 5678
            0xF7, 0xE3,                     # mul ebx
            0xB9, 0x0A, 0x00, 0x00, 0x00,   # mov ecx, 10
            0xF7, 0xF1,                     # div ecx
            0x89, 0xC3,                     # mov ebx, eax
            0xB8, 0x01, 0x00, 0x00, 0x00,   # mov eax, 1 (exit)
            0xCD, 0x80,
        ])
        eh = b'\x7fELF' + bytes([1,1,1,0]) + bytes(8)
        eh += struct.pack('<HHIIIIIHHHHHH', 2, 3, 1, 0x08048000, 52, 0, 0, 32, 52, 1, 0, 0, 0)
        ph = struct.pack('<IIIIIIII', 1, 84, 0x08048000, 0x08048000, len(code), len(code), 5, 0x1000)
        import subprocess, os
        p = '/tmp/_i386sim_test.elf'
        open(p, 'wb').write(eh + ph + code)
        r = subprocess.run([sys.executable, os.path.abspath(__file__), p], capture_output=True)
        assert r.returncode == expect, (r.returncode, expect, r.stderr[:200])
    t("integration ELF", t_integration)

    print(f"selftest: {ok} passed, {fail} failed")
    sys.exit(1 if fail else 0)

def main():
    if len(sys.argv) >= 2 and sys.argv[1] == "--selftest":
        selftest(); return
    path = None; trace = False; maxsteps = 500_000_000; argv = []
    i = 1
    while i < len(sys.argv):
        a = sys.argv[i]
        if a == "--trace": trace = True
        elif a == "--maxsteps": i += 1; maxsteps = int(sys.argv[i])
        elif a == "--arg": i += 1; argv.append(sys.argv[i])
        elif path is None: path = a
        else: argv.append(a)
        i += 1
    if not path:
        print(__doc__); sys.exit(2)
    sim = load_elf(path, argv)
    sim.trace = trace
    sim.maxsteps = maxsteps
    sim.run()
    sys.exit(sim.exit_code if sim.exit_code is not None else 1)

if __name__ == "__main__":
    main()
