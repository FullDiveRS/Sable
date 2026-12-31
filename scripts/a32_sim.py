#!/usr/bin/env python3
"""a32_sim.py — ARMv7-A (ARM mode) user-mode interpreter for Sable output.

Verifies the compiler's ARM32 ELF executables on hosts without ARM emulation.
Covers exactly the instruction subset sablec emits (see A32Emitter.cs):

  * data processing: AND EOR SUB RSB ADD ADC SBC TST TEQ CMP CMN ORR MOV BIC MVN
    with rotated-immediate, register and register-shifted (imm or by-register) operands
  * movw / movt, mul, umull
  * LDR/STR/LDRB/STRB/LDRH/STRH with imm or reg offset, pre/post writeback
  * STMFD/LDMFD (push/pop multi-register), single-register push/pop
  * B/BL/BX/BLX(reg), svc #0 (EABI: nr in r7)
  * VFP doubles (d0/d1, s0): vmov, vadd/vsub/vmul/vdiv/vsqrt/vabs/vneg,
    vcmp+vmrs, vcvt, vldr/vstr

Usage:
  a32_sim.py [--selftest]
  a32_sim.py [--maxsteps N] [--trace] [--arg ...] program.elf [args...]
"""
import struct
import sys
import time

MASK = 0xFFFFFFFF

# semantic (compiler) register names for trace output
SEM = {0: "r0", 1: "r1", 2: "r2", 3: "r4", 4: "sp", 5: "fp", 6: "r5", 7: "r6", 8: "r8", 9: "r10", 10: "ip", 11: "r7"}
ARM = {i: f"r{i}" for i in range(13)}
ARM.update({13: "sp", 14: "lr", 15: "pc"})


def mask8(size):
    return 0xFFFFFFFF if size == 4 else (0xFF if size == 1 else 0xFFFF)


class Fault(Exception):
    pass


class Sim:
    def __init__(self, trace=False, maxsteps=500_000_000):
        self.pages = {}
        self.PAGEBITS = 12
        self.PAGESZ = 1 << self.PAGEBITS
        self.trace = trace
        self.maxsteps = maxsteps
        self.r = [0] * 16          # r0..r12, sp(r13), lr(r14), pc(r15)
        self.N = self.Z = self.C = self.V = 0
        self.d = [0.0, 0.0]        # VFP double d0, d1
        self.s0i = 0               # s0 as raw bits (int results)
        self.fpscr = [0, 0, 0, 0]  # N Z C V from vcmp
        self.exit_code = None
        self.bump = 0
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
            return int.from_bytes(pg[o:o + n], 'little')
        v = 0
        for i in range(n):
            v |= self.rd8(a + i) << (8 * i)
        return v

    def wr(self, a, v, n):
        a &= MASK
        pg, o = self._page(a)
        if o + n <= self.PAGESZ:
            pg[o:o + n] = (v & ((1 << (8 * n)) - 1)).to_bytes(n, 'little')
            return
        for i in range(n):
            p2, o2 = self._page(a + i)
            p2[o2] = (v >> (8 * i)) & 0xFF

    def blit(self, a, data):
        n = len(data)
        if n == 0:
            return
        pg, o = self._page(a)
        if o + n <= self.PAGESZ:
            pg[o:o + n] = data
            return
        first = self.PAGESZ - o
        pg[o:] = data[:first]
        self.blit(a + first, bytes(data[first:]))

    # ---------- flags ----------
    def nz(self, res):
        self.N = (res >> 31) & 1
        self.Z = 1 if (res & MASK) == 0 else 0

    def conds(self, op, a, b):
        """evaluate CMP/CMN/TST/TEQ side effects"""
        if op == 10:   # cmp: a - b
            r = (a - b) & MASK
            self.C = 1 if a >= b else 0
            self.V = 1 if ((a ^ b) & (a ^ r) & 0x80000000) else 0
            self.nz(r)
        elif op == 11:  # cmn: a + b
            r = (a + b) & MASK
            self.C = 1 if (a + b) > MASK else 0
            self.V = 1 if ((~(a ^ b)) & (a ^ r) & 0x80000000) else 0
            self.nz(r)
        elif op == 8:   # tst
            self.nz(a & b); self.C = self.shc; self.V = 0
        elif op == 9:   # teq
            self.nz(a ^ b); self.C = self.shc; self.V = 0

    def cond_ok(self, c):
        N, Z, C, V = self.N, self.Z, self.C, self.V
        return [
            Z == 1,                    # 0 EQ
            Z == 0,                    # 1 NE
            C == 1,                    # 2 CS/HS
            C == 0,                    # 3 CC/LO
            N == 1,                    # 4 MI
            N == 0,                    # 5 PL
            V == 1,                    # 6 VS
            V == 0,                    # 7 VC
            C == 1 and Z == 0,         # 8 HI
            C == 0 or Z == 1,          # 9 LS
            N == V,                    # 10 GE
            N != V,                    # 11 LT
            Z == 0 and N == V,         # 12 GT
            Z == 1 or N != V,          # 13 LE
            True,                      # 14 AL
            True,                      # 15 (NV: treat as AL in v7)
        ][c]

    # ---------- operand2 ----------
    shc = 0

    def op2(self, w, I):
        if I:
            imm = w & 0xFF
            rot = ((w >> 8) & 0xF) * 2
            r = ((imm >> rot) | (imm << (32 - rot))) & MASK if rot else imm
            self.shc = (r >> 31) & 1 if rot else 0
            return r
        rm = w & 0xF
        val = self.r[rm]
        shift_kind = (w >> 5) & 3
        if (w >> 4) & 1:               # register shift (rs = bits 11..8)
            amt = self.r[(w >> 8) & 0xF] & 0xFF
        else:
            amt = (w >> 7) & 0x1F
        if shift_kind == 0:            # lsl
            if amt == 0:
                self.shc = 0
            elif amt <= 32:
                self.shc = (val >> (32 - amt)) & 1 if amt <= 32 else 0
                val = (val << amt) & MASK
            else:
                val, self.shc = 0, 0
        elif shift_kind == 1:          # lsr
            if amt == 0:
                amt = 32
            if amt <= 32:
                self.shc = (val >> (amt - 1)) & 1 if amt > 0 else 0
                val = (val >> amt) & MASK if amt < 32 else 0
            else:
                val, self.shc = 0, 0
        elif shift_kind == 2:          # asr
            if amt == 0:
                amt = 32
            sv = val - (1 << 32) if val & 0x80000000 else val
            self.shc = (sv >> (amt - 1)) & 1
            val = (sv >> amt) & MASK if amt < 32 else (MASK if sv < 0 else 0)
        else:                          # ror
            if amt == 0:               # rrx
                self.shc = val & 1
                val = (val >> 1) | (self.C << 31)
            else:
                amt &= 31
                if amt:
                    val = ((val >> amt) | (val << (32 - amt))) & MASK
                    self.shc = (val >> 31) & 1
                else:
                    self.shc = self.C
        return val & MASK

    # ---------- execution ----------
    def run(self):
        steps = 0
        while self.exit_code is None:
            steps += 1
            if steps > self.maxsteps:
                print(f"a32_sim: step limit exceeded pc={self.r[15]:#x}", file=sys.stderr)
                sys.exit(4)
            pc0 = self.r[15]
            if self.trace:
                w = self.rd(pc0, 4)
                print(f"pc={pc0:#x} {w:08x} r0={self.r[0]:#x} r1={self.r[1]:#x} r2={self.r[2]:#x} sp={self.r[13]:#x}")
            try:
                self.step()
            except Fault as e:
                print(f"a32_sim: fault at pc={pc0:#x}: {e}", file=sys.stderr)
                sys.exit(3)

    def step(self):
        w = self.rd(self.r[15], 4)
        self.r[15] = (self.r[15] + 4) & MASK
        cond = (w >> 28) & 0xF
        if not self.cond_ok(cond):
            return
        op = (w >> 25) & 0x7
        if op in (6, 7):                               # 110x/111x: svc / coproc / vfp
            self.special(w)
            return
        if op == 5:                                    # 101x: B / BL
            off = w & 0x00FFFFFF
            if off & 0x800000:
                off -= 1 << 24
            tgt = (self.r[15] + 4 + (off << 2)) & MASK
            if (w >> 24) & 1:                          # BL
                self.r[14] = self.r[15]
            self.r[15] = tgt
            return
        if op == 4:                                    # 100x: LDM/STM
            self.ldstm(w)
            return
        if op == 2:                                    # 010: LDR/STR (immediate)
            self.ldst_imm(w)
            return
        if op == 3:                                    # 011: LDR/STR (register)
            self.ldst_reg(w)
            return
        b2720 = (w >> 20) & 0xFF
        if op == 1 and b2720 == 0x30:                  # movw (0011 0000)
            rd = (w >> 12) & 0xF
            self.r[rd] = (((w >> 4) & 0xF000) | (w & 0xFFF)) & MASK
            return
        if op == 1 and b2720 == 0x34:                  # movt (0011 0100)
            rd = (w >> 12) & 0xF
            self.r[rd] = (self.r[rd] & 0xFFFF) | ((((w >> 4) & 0xF000) | (w & 0xFFF)) << 16)
            self.r[rd] &= MASK
            return
        # 000x group
        if (w & 0x0FFFFFF0) == 0x012FFF10 or (w & 0x0FFFFFF0) == 0x012FFF30:   # bx/blx reg
            rm = w & 0xF
            tgt = self.r[rm]
            if (w & 0x20):                             # blx
                self.r[14] = self.r[15]
            self.r[15] = tgt & MASK
            return
        if op == 0 and (w & 0x90) == 0x90 and ((w >> 6) & 1) == 0:
            if ((w >> 24) & 3) == 0:                   # MUL/MLA (bit23=0) + UMULL/SMULL (bit23=1)
                self.mul_family(w)
                return
            if ((w >> 24) & 1) == 1 and ((w >> 7) & 1) == 1 and ((w >> 4) & 1) == 1:
                self.ldst_half(w)                      # halfword, pre-index (only emitted form)
                return
        self.dp(w)

    def dp(self, w):
        I = (w >> 25) & 1
        opc = (w >> 21) & 0xF
        S = (w >> 20) & 1
        rn = (w >> 16) & 0xF
        rd = (w >> 12) & 0xF
        a = self.r[rn] if opc not in (13, 15) else 0   # MOV/MVN ignore rn
        b = self.op2(w, I)
        if opc in (8, 9, 10, 11):                      # TST TEQ CMP CMN
            self.conds(opc, a, b)
            return
        r = 0
        if opc == 0:                                   # AND
            r = a & b
            self.C = self.shc if S else self.C
        elif opc == 1:                                 # EOR
            r = a ^ b
            self.C = self.shc if S else self.C
        elif opc == 2:                                 # SUB
            r = (a - b) & MASK
            if S:
                self.C = 1 if a >= b else 0
                self.V = 1 if ((a ^ b) & (a ^ r) & 0x80000000) else 0
        elif opc == 3:                                 # RSB
            r = (b - a) & MASK
            if S:
                self.C = 1 if b >= a else 0
                self.V = 1 if ((b ^ a) & (b ^ r) & 0x80000000) else 0
        elif opc == 4:                                 # ADD
            r = (a + b) & MASK
            if S:
                self.C = 1 if (a + b) > MASK else 0
                self.V = 1 if ((~(a ^ b)) & (a ^ r) & 0x80000000) else 0
        elif opc == 5:                                 # ADC
            r = (a + b + self.C) & MASK
            if S:
                t = a + b + self.C
                self.C = 1 if t > MASK else 0
                self.V = 1 if ((~(a ^ b)) & (a ^ r) & 0x80000000) else 0
        elif opc == 6:                                 # SBC
            r = (a - b - 1 + self.C) & MASK
            if S:
                self.C = 1 if (a >= b + 1 - self.C) else 0
                self.V = 1 if ((a ^ b) & (a ^ r) & 0x80000000) else 0
        elif opc == 7:                                 # RSC (unused)
            r = (b - a - 1 + self.C) & MASK
        elif opc == 12:                                # ORR
            r = a | b
            self.C = self.shc if S else self.C
        elif opc == 13:                                # MOV
            r = b
            self.C = self.shc if S else self.C
        elif opc == 14:                                # BIC
            r = a & (~b & MASK)
            self.C = self.shc if S else self.C
        elif opc == 15:                                # MVN
            r = (~b) & MASK
            self.C = self.shc if S else self.C
        if S:
            self.nz(r)
        if rd != 15:
            self.r[rd] = r & MASK
        else:
            self.r[15] = r & MASK

    def ldst_imm(self, w):
        P = (w >> 24) & 1
        U = (w >> 23) & 1
        B = (w >> 22) & 1
        W = (w >> 21) & 1
        L = (w >> 20) & 1
        rn = (w >> 16) & 0xF
        rd = (w >> 12) & 0xF
        off = w & 0xFFF
        if not U:
            off = -off
        base = self.r[rn]
        addr = (base + off) & MASK if P else base
        if L:
            v = self.rd(addr, 4 if not B else 1)
            if rd != 15:
                self.r[rd] = v
            else:
                self.r[15] = v
        else:
            self.wr(addr, self.r[rd], 4 if not B else 1)
        if P and W:
            self.r[rn] = addr
        elif not P:
            self.r[rn] = (base + off) & MASK      # post-index: writeback is implicit (W=0)

    def shifted(self, val, kind, amt):
        """register-shifted value for LDR/STR register offset (flags untouched)"""
        if kind == 0:                                  # lsl
            return (val << amt) & MASK if amt else val
        if kind == 1:                                  # lsr
            n = 32 if amt == 0 else amt
            return (val >> n) & MASK
        if kind == 2:                                  # asr
            n = 32 if amt == 0 else amt
            sv = val - (1 << 32) if val & 0x80000000 else val
            return (sv >> n) & MASK
        if amt == 0:                                   # rrx
            return ((val >> 1) | (self.C << 31)) & MASK
        amt &= 31
        return ((val >> amt) | (val << (32 - amt))) & MASK

    def ldst_reg(self, w):
        P = (w >> 24) & 1
        U = (w >> 23) & 1
        B = (w >> 22) & 1
        W = (w >> 21) & 1
        L = (w >> 20) & 1
        rn = (w >> 16) & 0xF
        rd = (w >> 12) & 0xF
        off = self.shifted(self.r[w & 0xF], (w >> 5) & 3, (w >> 7) & 0x1F)
        base = self.r[rn]
        addr = ((base + off) & MASK) if U else ((base - off) & MASK)
        ea = addr if P else base
        size = 1 if B else 4
        if L:
            v = self.rd(ea, size)
            if rd != 15:
                self.r[rd] = v
            else:
                self.r[15] = v
        else:
            self.wr(ea, self.r[rd], size)
        if P and W:
            self.r[rn] = ea
        elif not P and W:
            self.r[rn] = addr

    def ldst_half(self, w):
        """LDRH/STRH: cond 000 P U 1 W L Rn Rd imm4H 1011 imm4L  (register form: bit22=0)"""
        P = (w >> 24) & 1
        U = (w >> 23) & 1
        W = (w >> 21) & 1
        L = (w >> 20) & 1
        rn = (w >> 16) & 0xF
        rd = (w >> 12) & 0xF
        if (w >> 22) & 1:                              # immediate offset
            off = (((w >> 8) & 0xF) << 4) | (w & 0xF)
        else:                                          # register offset
            off = self.r[w & 0xF]
        base = self.r[rn]
        addr = ((base + off) & MASK) if U else ((base - off) & MASK)
        ea = addr if P else base
        if L:
            self.r[rd] = self.rd(ea, 2)
        else:
            self.wr(ea, self.r[rd], 2)
        if P and W:
            self.r[rn] = ea
        elif not P and W:
            self.r[rn] = addr

    def ldstm(self, w):
        P = (w >> 24) & 1
        U = (w >> 23) & 1
        W = (w >> 21) & 1
        L = (w >> 20) & 1
        rn = (w >> 16) & 0xF
        lst = w & 0xFFFF
        n = bin(lst).count('1')
        base = self.r[rn]
        if L:                                          # LDM: ascending loads
            addr = base if U else (base - 4 * n)
            for rnum in range(16):
                if lst & (1 << rnum):
                    v = self.rd(addr, 4)
                    if rnum != 15:
                        self.r[rnum] = v
                    else:
                        self.r[15] = v
                    addr += 4
            if W:
                self.r[rn] = (base - 4 * n) & MASK if not U else (base + 4 * n) & MASK
        else:                                          # STM: store lowest register at lowest address
            addr = (base - 4 * n) & MASK if not U else base
            cur = addr
            for rnum in range(16):
                if lst & (1 << rnum):
                    self.wr(cur, self.r[rnum], 4)
                    cur += 4
            if W:
                self.r[rn] = (base - 4 * n) & MASK if not U else (base + 4 * n) & MASK

    def mul_family(self, w):
        if ((w >> 23) & 1) == 0:                       # MUL/MLA: bits 27-20 = 0000 000AS
            rn = (w >> 12) & 0xF
            rs = (w >> 8) & 0xF
            rm = w & 0xF
            rd = (w >> 16) & 0xF
            prod = (self.r[rm] * self.r[rs]) & MASK
            if (w >> 21) & 1:                          # MLA
                prod = (prod + self.r[rn]) & MASK
            self.r[rd] = prod
        else:                                          # UMULL/SMULL (+AL): bits 27-21 = 0000100
            rdlo = (w >> 12) & 0xF
            rdhi = (w >> 16) & 0xF
            rs = (w >> 8) & 0xF
            rm = w & 0xF
            U = (w >> 22) & 1                          # 0 = unsigned, 1 = signed
            A = (w >> 21) & 1
            a = self.r[rm]
            b = self.r[rs]
            if U:
                sa = a - (1 << 32) if a & 0x80000000 else a
                sb = b - (1 << 32) if b & 0x80000000 else b
                full = sa * sb
            else:
                full = a * b
            if A:
                full += (self.r[rdhi] << 32) | self.r[rdlo]
            self.r[rdlo] = full & MASK
            self.r[rdhi] = (full >> 32) & MASK

    # ---------- VFP / special ----------
    def special(self, w):
        if (w & 0x0F000000) == 0x0F000000:             # svc
            self.syscall()
            return
        bits = (w >> 24) & 0xF
        if bits in (0xC, 0xD, 0xE, 0xF):               # coprocessor / VFP
            self.vfp(w)
            return
        raise Fault(f"unimplemented word {w:08x}")

    def dget(self, w):
        vd = (w >> 12) & 0xF
        D = (w >> 22) & 1
        return vd | (D << 4)

    def dsrc(self, w):
        vm = w & 0xF
        M = (w >> 5) & 1
        return vm | (M << 4)

    def vfp(self, w):
        """Exact-table decode of the VFP subset emitted by A32Emitter.cs."""
        hi24 = (w >> 24) & 0xF
        opc1 = (w >> 20) & 0xF
        opc2 = (w >> 16) & 0xF
        b8 = (w >> 8) & 0xF
        b4 = (w >> 4) & 0xF
        d = self.dget(w)
        m = self.dsrc(w)
        if hi24 == 0xC and b8 == 0xB and b4 == 1:      # vmov dD, rlo, rhi / vmov rlo, rhi, dD
            lo = (w >> 12) & 0xF
            hi = (w >> 16) & 0xF
            dd = self.dsrc(w)                          # the double register is in M:Vm (both ways)
            if opc1 == 4:                              # core regs -> double
                bitsv = (self.r[hi] << 32) | self.r[lo]
                self.d[dd] = struct.unpack('<d', bitsv.to_bytes(8, 'little'))[0]
            elif opc1 == 5:                            # double -> core regs
                bitsv = int.from_bytes(struct.pack('<d', self.d[dd]), 'little')
                self.r[lo] = bitsv & MASK
                self.r[hi] = (bitsv >> 32) & MASK
            else:
                raise Fault(f"unimplemented VFP word {w:08x}")
            return
        if hi24 == 0xD and b8 == 0xB:                  # vldr / vstr dD, [rn, #imm8*4]
            L = opc1 & 1
            rn = (w >> 16) & 0xF
            off = (w & 0xFF) << 2
            U = (w >> 23) & 1
            addr = (self.r[rn] + (off if U else -off)) & MASK
            if L:
                self.d[d] = struct.unpack('<d', self.rd(addr, 8))[0]
            else:
                self.wr(addr, int.from_bytes(struct.pack('<d', self.d[d]), 'little'), 8)
            return
        if hi24 == 0xE and b8 == 0xB:                  # VFP data-processing (double)
            n = self.dsrc_n(w)
            if opc1 == 3 and b4 == 0: self.d[d] = self.d[n] + self.d[m]; return      # vadd
            if opc1 == 3 and b4 == 4: self.d[d] = self.d[n] - self.d[m]; return      # vsub
            if opc1 == 2 and b4 == 0: self.d[d] = self.d[n] * self.d[m]; return      # vmul
            if opc1 == 8 and b4 == 0: self.d[d] = self.d[n] / self.d[m]; return      # vdiv
            if opc1 == 0xB and opc2 == 0 and b4 == 4: self.d[d] = self.d[m]; return  # vmov.f64
            if opc1 == 0xB and opc2 == 0 and b4 == 0xC: self.d[d] = abs(self.d[m]); return   # vabs
            if opc1 == 0xB and opc2 == 1 and b4 == 0xC: self.d[d] = self.d[m] ** 0.5; return # vsqrt
            if opc1 == 0xB and opc2 == 1 and b4 == 4: self.d[d] = -self.d[m]; return  # vneg
            if opc1 == 0xB and opc2 == 4 and b4 == 4:                                 # vcmp
                a = self.d[d]
                b = self.d[m]
                if a != a or b != b:
                    self.fpscr = [0, 1, 0, 0]          # unordered - mirrors x86 ucomisd setcc
                else:
                    self.fpscr = [1 if a < b else 0, 1 if a == b else 0, 1 if a >= b else 0, 0]
                return
            if opc1 == 0xB and opc2 == 8 and b4 == 0xC:                               # vcvt.f64.s32
                v = self.s0i
                if v & 0x80000000:
                    v -= 1 << 32
                self.d[d] = float(v)
                return
            if opc1 == 0xB and opc2 == 0xD and b4 == 0xC:                             # vcvt.s32.f64 (RZ)
                self.s0i = int(self.d[m]) & MASK
                return
        if hi24 == 0xE and b8 == 0xA and b4 == 1:
            rt = (w >> 12) & 0xF
            if opc1 == 0xF and opc2 == 1:              # vmrs rt/APSR, fpscr
                if rt == 15:
                    self.N, self.Z, self.C, self.V = self.fpscr
                else:
                    self.r[rt] = 0                     # full FPSCR read not modeled
                return
            if opc1 == 0xE and opc2 == 1:              # vmsr fpscr, rt (rounding etc. not modeled)
                return
            if opc1 == 0 and opc2 == 0:                # vmov s0, rt
                self.s0i = self.r[rt]
                return
            if opc1 == 1 and opc2 == 0:                # vmov rt, s0
                self.r[rt] = self.s0i
                return
        raise Fault(f"unimplemented VFP word {w:08x}")

    def dsrc_n(self, w):
        vn = (w >> 16) & 0xF
        N = (w >> 7) & 1
        return vn | (N << 4)

    # ---------- syscalls (Linux EABI: nr in r7, args r0-r5) ----------
    def syscall(self):
        nr = self.r[7]
        r = self.r
        if nr in (248, 1):                             # exit_group / exit
            self.exit_code = r[0] & 0xFF
            return
        if nr == 4:                                    # write
            fd, buf, cnt = r[0], r[1], r[2]
            data = bytes(self.rd(buf + i, 1) for i in range(cnt))
            f = self.out.get(fd)
            if f:
                f.write(data)
                f.flush()
            r[0] = cnt & MASK
            return
        if nr == 3:                                    # read
            fd, buf, cnt = r[0], r[1], r[2]
            data = sys.stdin.buffer.read(cnt) if fd == 0 else b""
            for i, b in enumerate(data):
                self.wr(buf + i, b, 1)
            r[0] = len(data)
            return
        if nr == 192:                                  # mmap2
            ln = r[1]
            size = (ln + 4095) & ~4095
            a = (self.bump + 4095) & ~4095
            self.bump = a + size
            r[0] = a
            return
        if nr in (263, 26):                            # clock_gettime (EABI 263; 26 = old i386 nr)
            tp = r[1]
            now = time.time()
            sec = int(now)
            nsec = int((now - sec) * 1e9)
            self.wr(tp, sec & MASK, 4)
            self.wr(tp + 4, nsec & MASK, 4)
            r[0] = 0
            return
        if nr == 45:                                   # brk
            r[0] = self.bump
            return
        if nr not in self.warned:
            self.warned.add(nr)
            print(f"a32_sim: warning unimplemented syscall {nr} (ENOSYS)", file=sys.stderr)
        r[0] = 0xFFFFFFDA                              # -ENOSYS


def load_elf(path, argv_extra):
    data = open(path, 'rb').read()
    if data[:4] != b'\x7fELF' or data[4] != 1 or struct.unpack_from('<H', data, 18)[0] != 40:
        print("a32_sim: not an ELF32 ARM file", file=sys.stderr)
        sys.exit(2)
    e_entry, = struct.unpack_from('<I', data, 24)
    phoff, = struct.unpack_from('<I', data, 28)
    phentsize, phnum = struct.unpack_from('<HH', data, 42)
    sim = Sim()
    highest = 0
    for i in range(phnum):
        o = phoff + i * phentsize
        ptype = struct.unpack_from('<I', data, o)[0]
        if ptype != 1:
            continue
        p_offset, p_vaddr = struct.unpack_from('<II', data, o + 4)
        p_filesz, p_memsz = struct.unpack_from('<II', data, o + 16)
        sim.blit(p_vaddr, data[p_offset:p_offset + p_filesz])
        highest = max(highest, p_vaddr + p_memsz)
    sim.bump = (highest + 0x400000) & ~0xFFF
    top = 0xBFFF0000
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
    for i, s in enumerate(strs):
        sim.wr(sp + 4 + 4 * i, s, 4)
    sim.wr(sp + 4 + 4 * count, 0, 4)
    sim.r[13] = sp
    sim.r[14] = 0xDEAD0000                 # lr sentinel
    sim.eip_entry = e_entry
    sim.r[15] = e_entry
    return sim


def selftest():
    ok = fail = 0

    def t(name, fn):
        nonlocal ok, fail
        try:
            fn()
            print(f"ok   {name}")
            ok += 1
        except AssertionError as e:
            print(f"FAIL {name}: {e}")
            fail += 1

    def movw(dst, imm16):
        return 0xE3000000 | (((imm16 >> 12) & 0xF) << 16) | (dst << 12) | (imm16 & 0xFFF)

    def movt(dst, imm16):
        return 0xE3400000 | (((imm16 >> 12) & 0xF) << 16) | (dst << 12) | (imm16 & 0xFFF)

    Fld = lambda d: ((d & 0xF) << 12) | (((d >> 4) & 1) << 22)
    Flm = lambda m: (m & 0xF) | (((m >> 4) & 1) << 5)
    Fln = lambda n: ((n & 0xF) << 16) | (((n >> 4) & 1) << 7)

    TAIL = [
        movw(3, 0x9008),
        0xE5831000,                  # str r1, [r3]   (save test's r1 first)
        movw(1, 0x9000),
        0xE5810000,                  # str r0, [r1]
        movw(1, 0x9004),
        0xE5812000,                  # str r2, [r1]
        0xE3A0001A,                  # mov r0, #26
        0xE3A070F8,                  # mov r7, #248 (exit_group)
        0xEF000000,                  # svc #0
    ]

    def run(words, setup=None):
        s = Sim()
        code = b"".join(struct.pack('<I', w & MASK) for w in words + TAIL)
        s.blit(0x1000, code)
        s.r[13] = 0xBFF00000
        s.r[15] = 0x1000
        if setup:
            setup(s)
        try:
            s.run()
        except SystemExit:
            pass
        s.r0_saved = s.rd(0x9000, 4)
        s.r2_saved = s.rd(0x9004, 4)
        s.r1_saved = s.rd(0x9008, 4)
        return s

    def t_adds():
        s = run([0xE0900001])                       # adds r0, r0, r1
        assert s.Z == 1 and s.C == 0
    t("adds zero", t_adds)

    def t_adc():
        def setup(s):
            s.r[0] = 0xFFFFFFFF
            s.r[1] = 1
        s = run([0xE0900001, 0xE2A22000], setup=setup)   # adds r0,r0,r1 ; adc r2,r2,#0
        assert s.r0_saved == 0, hex(s.r0_saved)
        assert s.r2_saved == 1, hex(s.r2_saved)
    t("64-bit add/adc", t_adc)

    def t_sbc():
        def setup(s):
            s.r[0] = 0
            s.r[1] = 1
        s = run([0xE0500001, 0xE2C22000], setup=setup)   # subs r0,r0,r1 ; sbc r2,r2,#0
        assert s.r0_saved == MASK, hex(s.r0_saved)
        assert s.r2_saved == MASK, hex(s.r2_saved)
    t("64-bit sub/sbc", t_sbc)

    def t_umull():
        def setup(s):
            s.r[2] = 0x10000
        s = run([0xE0810292], setup=setup)          # umull r0, r1, r2, r2
        assert s.r0_saved == 0 and s.r1_saved == 1, (hex(s.r0_saved), hex(s.r1_saved))
    t("umull 32x32->64", t_umull)

    def t_umull_big():
        def setup(s):
            s.r[2] = 0x12345678
        s = run([0xE0810292], setup=setup)
        want = 0x12345678 * 0x12345678
        assert s.r0_saved == want & MASK and s.r1_saved == want >> 32
    t("umull wide", t_umull_big)

    def t_smull():
        def setup(s):
            s.r[2] = 0xFFFFFFFF                     # -1
            s.r[3] = 1
        s = run([0xE0C10392], setup=setup)          # smull r0, r1, r2, r3
        assert s.r0_saved == MASK and s.r1_saved == MASK, (hex(s.r0_saved), hex(s.r1_saved))
    t("smull signed", t_smull)

    def t_mul():
        def setup(s):
            s.r[2] = 7
            s.r[4] = 9
        s = run([0xE0000492], setup=setup)          # mul r0, r2, r4
        assert s.r0_saved == 63, hex(s.r0_saved)
    t("mul", t_mul)

    def t_shift_reg():
        def setup(s):
            s.r[2] = 0x80000001
            s.r[1] = 4
        s = run([0xE1A00112], setup=setup)          # mov r0, r2, lsl r1
        assert s.r0_saved == 0x10, hex(s.r0_saved)

        def setup2(s):
            s.r[0] = 0x80000000
            s.r[1] = 4
        s = run([0xE1A00150], setup=setup2)         # mov r0, r0, asr r1
        assert s.r0_saved == 0xF8000000, hex(s.r0_saved)

        def setup3(s):
            s.r[0] = 0x80000000
            s.r[1] = 4
        s = run([0xE1A00130], setup=setup3)         # mov r0, r0, lsr r1
        assert s.r0_saved == 0x08000000, hex(s.r0_saved)
    t("register shifts", t_shift_reg)

    def t_ldrh():
        def setup(s):
            s.wr(0x2000, 0x1234, 2)
        s = run([movw(1, 0x2000), 0xE1D100B0], setup=setup)   # ldrh r0, [r1]
        assert s.r0_saved == 0x1234, hex(s.r0_saved)
    t("ldrh", t_ldrh)

    def t_strh():
        def setup(s):
            s.r[2] = 0xABCD
        s = run([movw(1, 0x2000), 0xE1C120B0], setup=setup)   # strh r2, [r1]
        assert s.rd(0x2000, 2) == 0xABCD and s.rd8(0x2002) == 0
    t("strh", t_strh)

    def t_strb_ldrb():
        def setup(s):
            s.r[2] = 0x123
        s = run([movw(1, 0x2000), 0xE5C12000, 0xE5D10000], setup=setup)  # strb r2,[r1] ; ldrb r0,[r1]
        assert s.r0_saved == 0x23, hex(s.r0_saved)
    t("strb/ldrb", t_strb_ldrb)

    def t_str_ldr_imm():
        def setup(s):
            s.r[2] = 77
        s = run([movw(1, 0x2000), 0xE5812008, 0xE5910008], setup=setup)  # str/ldr [r1, #8]
        assert s.r0_saved == 77, hex(s.r0_saved)
    t("str/ldr imm", t_str_ldr_imm)

    def t_ldr_reg():
        def setup(s):
            s.wr(0x2008, 555, 4)
        s = run([movw(1, 0x2000), 0xE3A02002, 0xE7910102], setup=setup)  # ldr r0, [r1, r2, lsl #2]
        assert s.r0_saved == 555, hex(s.r0_saved)
    t("ldr reg scaled", t_ldr_reg)

    def t_push_pop():
        def setup(s):
            s.r[4] = 0x1234
        s = run([0xE52D4004, 0xE3A04000, 0xE49D4004], setup=setup)
        assert s.r[4] == 0x1234 and s.r[13] == 0xBFF00000
    t("push/pop single", t_push_pop)

    def t_push_pop_multi():
        def setup(s):
            s.r[4] = 0x1111
            s.r[5] = 0x2222
        s = run([0xE92D0030, 0xE3A04000, 0xE3A05000, 0xE8BD0030], setup=setup)
        # push {r4,r5} ; mov r4,#0 ; mov r5,#0 ; pop {r4,r5}
        assert s.r[4] == 0x1111 and s.r[5] == 0x2222 and s.r[13] == 0xBFF00000
    t("push/pop multi", t_push_pop_multi)

    def t_bl_bx():
        # bl callee ; b tail ; (pad) ; callee: mov r0,#42 ; bx lr
        s = run([0xEB000001, 0xEA000002, 0xE3A0004D, 0xE3A0002A, 0xE12FFF1E])
        assert s.r0_saved == 42 and s.exit_code == 26, (hex(s.r0_saved), s.exit_code)
    t("bl/bx lr", t_bl_bx)

    def t_vfp_i2d():
        def setup(s):
            s.r[2] = 7
        words = [0xEE002A10,                  # vmov s0, r2
                 0xEEB80BC0,                  # vcvt.f64.s32 d0, s0
                 0xEEB00B40 | Fld(1) | Flm(0),  # vmov d1, d0
                 (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16) | (0 << 12) | Flm(1)]   # vmov r0, r2, d1
        s = run(words, setup=setup)
        assert s.r0_saved == 0 and s.r2_saved == 0x401C0000, (hex(s.r0_saved), hex(s.r2_saved))   # 7.0
    t("vmov/vcvt i2d", t_vfp_i2d)

    def t_vcmp():
        def setup(s):
            s.d[0] = 3.0
            s.d[1] = 5.0
        s = run([0xEEB40B41, 0xEEF1FA10], setup=setup)   # vcmp d0, d1 ; vmrs
        assert s.N == 1 and s.V == 0 and s.Z == 0, (s.N, s.Z, s.C, s.V)

        def setup2(s):
            s.d[0] = s.d[1] = 2.5
        s = run([0xEEB40B41, 0xEEF1FA10], setup=setup2)
        assert s.Z == 1 and s.C == 1 and s.N == 0, (s.N, s.Z, s.C, s.V)
    t("vcmp/vmrs", t_vcmp)

    def t_vsqrt():
        s = run([0xEEB10BC0, (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16)], setup=lambda s: s.d.__setitem__(0, 16.0))
        assert s.r0_saved == 0 and s.r2_saved == 0x40100000, (hex(s.r0_saved), hex(s.r2_saved))
    t("vsqrt", t_vsqrt)

    def t_vadd():
        def setup(s):
            s.d[0] = 3.0
            s.d[1] = 5.0
        s = run([0xEE300B01, (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16)], setup=setup)   # vadd d0, d0, d1
        assert s.r0_saved == 0 and s.r2_saved == 0x40200000, (hex(s.r0_saved), hex(s.r2_saved))
    t("vadd", t_vadd)

    def t_vdiv():
        def setup(s):
            s.d[0] = 1.0
            s.d[1] = 4.0
        s = run([0xEE800B01, (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16)], setup=setup)   # vdiv d0, d0, d1
        assert s.r0_saved == 0 and s.r2_saved == 0x3FD00000, (hex(s.r0_saved), hex(s.r2_saved))
    t("vdiv", t_vdiv)

    def t_d2i_trunc():
        s = run([0xEEBD0BC0, 0xEE100A10], setup=lambda s: s.d.__setitem__(0, -3.7))
        assert s.r0_saved == 0xFFFFFFFD, hex(s.r0_saved)   # -3
    t("vcvt d2i truncate", t_d2i_trunc)

    def t_vcvt_roundtrip():
        def setup(s):
            s.r[2] = -7
        s = run([0xEE002A10, 0xEEB80BC0, 0xEEBD0BC0, 0xEE100A10], setup=setup)
        assert s.r0_saved == 0xFFFFFFF9, hex(s.r0_saved)
    t("vcvt roundtrip", t_vcvt_roundtrip)

    def t_vneg_vabs():
        s = run([0xEEB10B40, (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16)], setup=lambda s: s.d.__setitem__(0, -6.5))
        assert s.r0_saved == 0 and s.r2_saved == 0x401A0000   # 6.5
        s = run([0xEEB00BC0, (0xEC500B10 & ~0xF000) | (0 << 12) | (2 << 16)], setup=lambda s: s.d.__setitem__(0, -6.5))
        assert s.r0_saved == 0 and s.r2_saved == 0x401A0000
    t("vneg/vabs", t_vneg_vabs)

    def t_movw_movt():
        s = run([0xE3000011, 0xE3400022])   # movw r0, #0x011 ; movt r0, #0x022
        assert s.r0_saved == 0x220011, hex(s.r0_saved)
        s = run([movw(0, 0xABCD)])
        assert s.r0_saved == 0xABCD, hex(s.r0_saved)
    t("movw/movt", t_movw_movt)

    def t_cond():
        def setup(s):
            s.r[1] = 5
        s = run([0xE3510005, 0x03A00001, 0x13A00002], setup=setup)
        assert s.r0_saved == 1, hex(s.r0_saved)
    t("cond exec", t_cond)

    def t_neg():
        s = run([0xE2600000], setup=lambda s: s.r.__setitem__(0, 5))
        assert s.r0_saved == 0xFFFFFFFB, hex(s.r0_saved)
        s = run([0xE2600000], setup=lambda s: s.r.__setitem__(0, 0x80000000))
        assert s.r0_saved == 0x80000000, hex(s.r0_saved)
    t("rsb neg", t_neg)

    def t_ldm_stm_chunk():
        # stmfd sp!, {r0} / ldmfd sp!, {r2} round-trip via multi-register push/pop
        def setup(s):
            s.r[0] = 0xCAFEBABE
        s = run([0xE92D0001, 0xE8BD0400], setup=setup)   # push {r0} ; pop {r10}
        assert s.r[10] == 0xCAFEBABE and s.r[13] == 0xBFF00000
    t("stm/ldm multi", t_ldm_stm_chunk)

    print(f"a32 selftest: {ok} passed, {fail} failed")
    sys.exit(1 if fail else 0)


def main():
    if len(sys.argv) >= 2 and sys.argv[1] == "--selftest":
        selftest()
        return
    path = None
    trace = False
    maxsteps = 500_000_000
    argv = []
    i = 1
    while i < len(sys.argv):
        a = sys.argv[i]
        if a == "--trace":
            trace = True
        elif a == "--maxsteps":
            i += 1
            maxsteps = int(sys.argv[i])
        elif a == "--arg":
            i += 1
            argv.append(sys.argv[i])
        elif path is None:
            path = a
        else:
            argv.append(a)
        i += 1
    if not path:
        print(__doc__)
        sys.exit(2)
    sim = load_elf(path, argv)
    sim.trace = trace
    sim.maxsteps = maxsteps
    sim.run()
    sys.exit(sim.exit_code if sim.exit_code is not None else 1)


if __name__ == "__main__":
    main()
