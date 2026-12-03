using System;

namespace MeikoEmu
{
    /// <summary>
    /// Emulação do processador 65816 usado no Super Nintendo.
    ///
    /// Cobre a maior parte do conjunto de instruções (modos imediato, direct
    /// page, absoluto, absoluto longo, indireto, indexado, stack relative,
    /// etc.) e a troca entre modo de emulação (6502) e modo nativo (16-bit).
    ///
    /// O que NÃO está aqui (de propósito, para manter isso administrável):
    /// contagem de ciclos ciclo-a-ciclo exata, NMI/IRQ vindos da PPU/APU,
    /// e DMA/HDMA. Esses dependem da PPU, que ainda é um stub no Bus.cs.
    /// </summary>
    public class Cpu65816
    {
        private readonly Bus _bus;

        // Registradores
        public ushort A, X, Y;
        public ushort SP;
        public ushort D;      // Direct Page register
        public byte DB;       // Data Bank
        public byte PB;       // Program Bank
        public ushort PC;
        public byte P;        // Flags: N V M X D I Z C
        public bool E = true; // Emulation mode (true = modo 6502 clássico)

        public long Cycles;
        public long InstructionsExecuted;

        private const byte FLAG_N = 0x80;
        private const byte FLAG_V = 0x40;
        private const byte FLAG_M = 0x20;
        private const byte FLAG_X = 0x10;
        private const byte FLAG_D = 0x08;
        private const byte FLAG_I = 0x04;
        private const byte FLAG_Z = 0x02;
        private const byte FLAG_C = 0x01;

        public bool Is8BitA => E || (P & FLAG_M) != 0;
        public bool Is8BitIndex => E || (P & FLAG_X) != 0;

        public Cpu65816(Bus bus)
        {
            _bus = bus;
        }

        public void Reset()
        {
            E = true;
            P = 0x34; // I=1, M=1, X=1 (em modo de emulação M/X nem importam)
            D = 0;
            DB = 0;
            PB = 0;
            SP = 0x01FF;
            X &= 0x00FF;
            Y &= 0x00FF;

            // Vetor de reset fica em bank 0, 0xFFFC-0xFFFD
            PC = _bus.ReadWord(0x00, 0xFFFC);
        }

        private bool GetFlag(byte mask) => (P & mask) != 0;
        private void SetFlag(byte mask, bool value)
        {
            if (value) P |= mask; else P = (byte)(P & ~mask);
        }

        private void SetNZ8(byte value)
        {
            SetFlag(FLAG_Z, value == 0);
            SetFlag(FLAG_N, (value & 0x80) != 0);
        }

        private void SetNZ16(ushort value)
        {
            SetFlag(FLAG_Z, value == 0);
            SetFlag(FLAG_N, (value & 0x8000) != 0);
        }

        // ---------- Fetch ----------
        private byte FetchByte()
        {
            byte b = _bus.ReadByte(PB, PC);
            PC++;
            return b;
        }

        private ushort FetchWord()
        {
            byte lo = FetchByte();
            byte hi = FetchByte();
            return (ushort)(lo | (hi << 8));
        }

        private uint FetchLong()
        {
            byte lo = FetchByte();
            byte hi = FetchByte();
            byte bank = FetchByte();
            return (uint)(lo | (hi << 8) | (bank << 16));
        }

        // ---------- Acesso a memória (24 bits: banco + offset) ----------
        private byte Read8(int bank, int addr) => _bus.ReadByte(bank, addr);

        private ushort Read16(int bank, int addr)
        {
            byte lo = _bus.ReadByte(bank, addr);
            byte hi = _bus.ReadByte(bank, addr + 1);
            return (ushort)(lo | (hi << 8));
        }

        private void Write8(int bank, int addr, byte value) => _bus.WriteByte(bank, addr, value);

        private void Write16(int bank, int addr, ushort value)
        {
            _bus.WriteByte(bank, addr, (byte)(value & 0xFF));
            _bus.WriteByte(bank, addr + 1, (byte)(value >> 8));
        }

        // ---------- Pilha ----------
        private void Push8(byte value)
        {
            _bus.WriteByte(0x00, SP, value);
            SP--;
            if (E) SP = (ushort)(0x0100 | (SP & 0xFF)); // pilha fica fixa na página 1 em modo emulação
        }

        private byte Pull8()
        {
            SP++;
            if (E) SP = (ushort)(0x0100 | (SP & 0xFF));
            return _bus.ReadByte(0x00, SP);
        }

        private void Push16(ushort value)
        {
            Push8((byte)(value >> 8));
            Push8((byte)(value & 0xFF));
        }

        private ushort Pull16()
        {
            byte lo = Pull8();
            byte hi = Pull8();
            return (ushort)(lo | (hi << 8));
        }

        // ---------- Modos de endereçamento (retornam endereço efetivo) ----------
        private (int bank, int addr) AddrDP()
        {
            byte off = FetchByte();
            return (0, (D + off) & 0xFFFF);
        }

        private (int bank, int addr) AddrDPX()
        {
            byte off = FetchByte();
            int idx = Is8BitIndex ? (X & 0xFF) : X;
            return (0, (D + off + idx) & 0xFFFF);
        }

        private (int bank, int addr) AddrDPY()
        {
            byte off = FetchByte();
            int idx = Is8BitIndex ? (Y & 0xFF) : Y;
            return (0, (D + off + idx) & 0xFFFF);
        }

        private (int bank, int addr) AddrDPIndirect()
        {
            byte off = FetchByte();
            int ptrAddr = (D + off) & 0xFFFF;
            ushort ptr = Read16(0, ptrAddr);
            return (DB, ptr);
        }

        private (int bank, int addr) AddrDPIndirectX()
        {
            byte off = FetchByte();
            int idx = Is8BitIndex ? (X & 0xFF) : X;
            int ptrAddr = (D + off + idx) & 0xFFFF;
            ushort ptr = Read16(0, ptrAddr);
            return (DB, ptr);
        }

        private (int bank, int addr) AddrDPIndirectY()
        {
            byte off = FetchByte();
            int ptrAddr = (D + off) & 0xFFFF;
            ushort ptr = Read16(0, ptrAddr);
            int idx = Is8BitIndex ? (Y & 0xFF) : Y;
            return (DB, (ptr + idx) & 0xFFFF);
        }

        private (int bank, int addr) AddrDPIndirectLong()
        {
            byte off = FetchByte();
            int ptrAddr = (D + off) & 0xFFFF;
            byte lo = Read8(0, ptrAddr);
            byte hi = Read8(0, ptrAddr + 1);
            byte bank = Read8(0, ptrAddr + 2);
            return (bank, lo | (hi << 8));
        }

        private (int bank, int addr) AddrDPIndirectLongY()
        {
            byte off = FetchByte();
            int ptrAddr = (D + off) & 0xFFFF;
            byte lo = Read8(0, ptrAddr);
            byte hi = Read8(0, ptrAddr + 1);
            byte bank = Read8(0, ptrAddr + 2);
            uint full = (uint)(lo | (hi << 8) | (bank << 16));
            int idx = Is8BitIndex ? (Y & 0xFF) : Y;
            full = (full + (uint)idx) & 0xFFFFFF;
            return ((int)(full >> 16), (int)(full & 0xFFFF));
        }

        private (int bank, int addr) AddrAbs()
        {
            ushort addr = FetchWord();
            return (DB, addr);
        }

        private (int bank, int addr) AddrAbsX()
        {
            ushort addr = FetchWord();
            int idx = Is8BitIndex ? (X & 0xFF) : X;
            return (DB, (addr + idx) & 0xFFFF);
        }

        private (int bank, int addr) AddrAbsY()
        {
            ushort addr = FetchWord();
            int idx = Is8BitIndex ? (Y & 0xFF) : Y;
            return (DB, (addr + idx) & 0xFFFF);
        }

        private (int bank, int addr) AddrLong()
        {
            uint full = FetchLong();
            return ((int)(full >> 16), (int)(full & 0xFFFF));
        }

        private (int bank, int addr) AddrLongX()
        {
            uint full = FetchLong();
            int idx = Is8BitIndex ? (X & 0xFF) : X;
            full = (full + (uint)idx) & 0xFFFFFF;
            return ((int)(full >> 16), (int)(full & 0xFFFF));
        }

        private (int bank, int addr) AddrStackRel()
        {
            byte off = FetchByte();
            return (0, (SP + off) & 0xFFFF);
        }

        private (int bank, int addr) AddrStackRelIndirectY()
        {
            byte off = FetchByte();
            int ptrAddr = (SP + off) & 0xFFFF;
            ushort ptr = Read16(0, ptrAddr);
            int idx = Is8BitIndex ? (Y & 0xFF) : Y;
            return (DB, (ptr + idx) & 0xFFFF);
        }

        // ---------- Operações aritméticas/lógicas genéricas (8 ou 16 bits) ----------
        private void OpAdc(int bank, int addr)
        {
            bool decimal_ = GetFlag(FLAG_D);
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                int c = GetFlag(FLAG_C) ? 1 : 0;
                int result = (A & 0xFF) + m + c;
                if (decimal_)
                {
                    // Ajuste BCD simplificado (modo decimal é raríssimo em jogos de SNES)
                    int lo = (A & 0xF) + (m & 0xF) + c;
                    int hi = ((A >> 4) & 0xF) + ((m >> 4) & 0xF);
                    if (lo > 9) { lo -= 10; hi++; }
                    if (hi > 9) { hi -= 10; SetFlag(FLAG_C, true); } else SetFlag(FLAG_C, false);
                    result = (hi << 4) | (lo & 0xF);
                }
                else
                {
                    SetFlag(FLAG_C, result > 0xFF);
                }
                SetFlag(FLAG_V, (~((A & 0xFF) ^ m) & ((A & 0xFF) ^ result) & 0x80) != 0);
                A = (ushort)((A & 0xFF00) | (result & 0xFF));
                SetNZ8((byte)A);
            }
            else
            {
                ushort m = Read16(bank, addr);
                int c = GetFlag(FLAG_C) ? 1 : 0;
                int result = A + m + c;
                SetFlag(FLAG_V, (~(A ^ m) & (A ^ result) & 0x8000) != 0);
                SetFlag(FLAG_C, result > 0xFFFF);
                A = (ushort)result;
                SetNZ16(A);
            }
        }

        private void OpSbc(int bank, int addr)
        {
            if (Is8BitA)
            {
                byte m = (byte)~Read8(bank, addr);
                int c = GetFlag(FLAG_C) ? 1 : 0;
                int result = (A & 0xFF) + m + c;
                SetFlag(FLAG_C, result > 0xFF);
                SetFlag(FLAG_V, (~((A & 0xFF) ^ m) & ((A & 0xFF) ^ result) & 0x80) != 0);
                A = (ushort)((A & 0xFF00) | (result & 0xFF));
                SetNZ8((byte)A);
            }
            else
            {
                ushort m = (ushort)~Read16(bank, addr);
                int c = GetFlag(FLAG_C) ? 1 : 0;
                int result = A + m + c;
                SetFlag(FLAG_C, result > 0xFFFF);
                SetFlag(FLAG_V, (~(A ^ m) & (A ^ result) & 0x8000) != 0);
                A = (ushort)result;
                SetNZ16(A);
            }
        }

        private void OpCmpGeneric(ref ushort reg, byte m, bool eightBit)
        {
            if (eightBit)
            {
                int result = (reg & 0xFF) - m;
                SetFlag(FLAG_C, result >= 0);
                SetNZ8((byte)result);
            }
        }

        private void OpCmp(int bank, int addr, ushort regValue, bool eightBit)
        {
            if (eightBit)
            {
                byte m = Read8(bank, addr);
                int result = (regValue & 0xFF) - m;
                SetFlag(FLAG_C, result >= 0);
                SetNZ8((byte)result);
            }
            else
            {
                ushort m = Read16(bank, addr);
                int result = regValue - m;
                SetFlag(FLAG_C, result >= 0);
                SetNZ16((ushort)result);
            }
        }

        private void OpAnd(int bank, int addr)
        {
            if (Is8BitA) { byte m = Read8(bank, addr); A = (ushort)((A & 0xFF00) | ((A & m) & 0xFF)); SetNZ8((byte)A); }
            else { ushort m = Read16(bank, addr); A = (ushort)(A & m); SetNZ16(A); }
        }

        private void OpOra(int bank, int addr)
        {
            if (Is8BitA) { byte m = Read8(bank, addr); A = (ushort)((A & 0xFF00) | ((A | m) & 0xFF)); SetNZ8((byte)A); }
            else { ushort m = Read16(bank, addr); A = (ushort)(A | m); SetNZ16(A); }
        }

        private void OpEor(int bank, int addr)
        {
            if (Is8BitA) { byte m = Read8(bank, addr); A = (ushort)((A & 0xFF00) | ((A ^ m) & 0xFF)); SetNZ8((byte)A); }
            else { ushort m = Read16(bank, addr); A = (ushort)(A ^ m); SetNZ16(A); }
        }

        private void OpLda(int bank, int addr)
        {
            if (Is8BitA) { byte m = Read8(bank, addr); A = (ushort)((A & 0xFF00) | m); SetNZ8(m); }
            else { ushort m = Read16(bank, addr); A = m; SetNZ16(A); }
        }

        private void OpLdx(int bank, int addr)
        {
            if (Is8BitIndex) { byte m = Read8(bank, addr); X = m; SetNZ8(m); }
            else { ushort m = Read16(bank, addr); X = m; SetNZ16(m); }
        }

        private void OpLdy(int bank, int addr)
        {
            if (Is8BitIndex) { byte m = Read8(bank, addr); Y = m; SetNZ8(m); }
            else { ushort m = Read16(bank, addr); Y = m; SetNZ16(m); }
        }

        private void OpSta(int bank, int addr)
        {
            if (Is8BitA) Write8(bank, addr, (byte)A); else Write16(bank, addr, A);
        }

        private void OpStx(int bank, int addr)
        {
            if (Is8BitIndex) Write8(bank, addr, (byte)X); else Write16(bank, addr, X);
        }

        private void OpSty(int bank, int addr)
        {
            if (Is8BitIndex) Write8(bank, addr, (byte)Y); else Write16(bank, addr, Y);
        }

        private void OpBit(int bank, int addr, bool isImmediate)
        {
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                if (!isImmediate) { SetFlag(FLAG_N, (m & 0x80) != 0); SetFlag(FLAG_V, (m & 0x40) != 0); }
                SetFlag(FLAG_Z, ((A & 0xFF) & m) == 0);
            }
            else
            {
                ushort m = Read16(bank, addr);
                if (!isImmediate) { SetFlag(FLAG_N, (m & 0x8000) != 0); SetFlag(FLAG_V, (m & 0x4000) != 0); }
                SetFlag(FLAG_Z, (A & m) == 0);
            }
        }

        private void OpInc(int bank, int addr)
        {
            if (Is8BitA) { byte v = (byte)(Read8(bank, addr) + 1); Write8(bank, addr, v); SetNZ8(v); }
            else { ushort v = (ushort)(Read16(bank, addr) + 1); Write16(bank, addr, v); SetNZ16(v); }
        }

        private void OpDec(int bank, int addr)
        {
            if (Is8BitA) { byte v = (byte)(Read8(bank, addr) - 1); Write8(bank, addr, v); SetNZ8(v); }
            else { ushort v = (ushort)(Read16(bank, addr) - 1); Write16(bank, addr, v); SetNZ16(v); }
        }

        private void OpAsl(int bank, int addr)
        {
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                SetFlag(FLAG_C, (m & 0x80) != 0);
                m = (byte)(m << 1);
                Write8(bank, addr, m);
                SetNZ8(m);
            }
            else
            {
                ushort m = Read16(bank, addr);
                SetFlag(FLAG_C, (m & 0x8000) != 0);
                m = (ushort)(m << 1);
                Write16(bank, addr, m);
                SetNZ16(m);
            }
        }

        private void OpLsr(int bank, int addr)
        {
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                SetFlag(FLAG_C, (m & 0x01) != 0);
                m = (byte)(m >> 1);
                Write8(bank, addr, m);
                SetNZ8(m);
            }
            else
            {
                ushort m = Read16(bank, addr);
                SetFlag(FLAG_C, (m & 0x0001) != 0);
                m = (ushort)(m >> 1);
                Write16(bank, addr, m);
                SetNZ16(m);
            }
        }

        private void OpRol(int bank, int addr)
        {
            int carryIn = GetFlag(FLAG_C) ? 1 : 0;
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                SetFlag(FLAG_C, (m & 0x80) != 0);
                m = (byte)((m << 1) | carryIn);
                Write8(bank, addr, m);
                SetNZ8(m);
            }
            else
            {
                ushort m = Read16(bank, addr);
                SetFlag(FLAG_C, (m & 0x8000) != 0);
                m = (ushort)((m << 1) | carryIn);
                Write16(bank, addr, m);
                SetNZ16(m);
            }
        }

        private void OpRor(int bank, int addr)
        {
            int carryIn = GetFlag(FLAG_C) ? 1 : 0;
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                SetFlag(FLAG_C, (m & 0x01) != 0);
                m = (byte)((m >> 1) | (carryIn << 7));
                Write8(bank, addr, m);
                SetNZ8(m);
            }
            else
            {
                ushort m = Read16(bank, addr);
                SetFlag(FLAG_C, (m & 0x0001) != 0);
                m = (ushort)((m >> 1) | (carryIn << 15));
                Write16(bank, addr, m);
                SetNZ16(m);
            }
        }

        private void Branch(bool cond)
        {
            sbyte offset = (sbyte)FetchByte();
            if (cond) PC = (ushort)(PC + offset);
        }

        /// <summary>
        /// Executa uma instrução. Retorna false se encontrou um opcode ainda
        /// não implementado (CPU para, útil pra saber até onde foi).
        /// </summary>
        public bool Step()
        {
            ushort opPC = PC;
            byte op = FetchByte();
            InstructionsExecuted++;
            Cycles += 2; // valor nominal; não é contagem ciclo-a-ciclo real

            switch (op)
            {
                case 0x18: SetFlag(FLAG_C, false); break; // CLC
                case 0x38: SetFlag(FLAG_C, true); break;  // SEC
                case 0x58: SetFlag(FLAG_I, false); break; // CLI
                case 0x78: SetFlag(FLAG_I, true); break;  // SEI
                case 0xB8: SetFlag(FLAG_V, false); break; // CLV
                case 0xD8: SetFlag(FLAG_D, false); break; // CLD
                case 0xF8: SetFlag(FLAG_D, true); break;  // SED
                case 0xEA: break;                          // NOP

                case 0xFB: // XCE - troca carry com emulation flag
                    {
                        bool oldE = E;
                        E = GetFlag(FLAG_C);
                        SetFlag(FLAG_C, oldE);
                        if (E) { P |= FLAG_M | FLAG_X; SP = (ushort)(0x0100 | (SP & 0xFF)); X &= 0xFF; Y &= 0xFF; }
                        break;
                    }

                case 0xC2: { byte mask = FetchByte(); P = (byte)(P & ~mask); break; } // REP
                case 0xE2: { byte mask = FetchByte(); P = (byte)(P | mask); if (E) P |= FLAG_M | FLAG_X; break; } // SEP

                // ---- Transferências ----
                case 0xAA: X = Is8BitIndex ? (byte)A : A; if (Is8BitIndex) SetNZ8((byte)X); else SetNZ16(X); break; // TAX
                case 0xA8: Y = Is8BitIndex ? (byte)A : A; if (Is8BitIndex) SetNZ8((byte)Y); else SetNZ16(Y); break; // TAY
                case 0x8A: A = Is8BitA ? (ushort)((A & 0xFF00) | (byte)X) : X; if (Is8BitA) SetNZ8((byte)A); else SetNZ16(A); break; // TXA
                case 0x98: A = Is8BitA ? (ushort)((A & 0xFF00) | (byte)Y) : Y; if (Is8BitA) SetNZ8((byte)A); else SetNZ16(A); break; // TYA
                case 0x9A: SP = E ? (ushort)(0x0100 | (byte)X) : X; break; // TXS
                case 0xBA: X = E ? (byte)(SP & 0xFF) : SP; if (Is8BitIndex) SetNZ8((byte)X); else SetNZ16(X); break; // TSX
                case 0x9B: Y = X; if (Is8BitIndex) SetNZ8((byte)Y); else SetNZ16(Y); break; // TXY
                case 0xBB: X = Y; if (Is8BitIndex) SetNZ8((byte)X); else SetNZ16(X); break; // TYX
                case 0x5B: D = A; break; // TCD
                case 0x7B: A = D; SetNZ16(A); break; // TDC
                case 0x1B: SP = A; break; // TCS
                case 0x3B: A = SP; SetNZ16(A); break; // TSC
                case 0xEB: A = (ushort)(((A & 0xFF) << 8) | (A >> 8)); break; // XBA

                // ---- Pilha ----
                case 0x48: if (Is8BitA) Push8((byte)A); else Push16(A); break; // PHA
                case 0x68: if (Is8BitA) { byte v = Pull8(); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { A = Pull16(); SetNZ16(A); } break; // PLA
                case 0xDA: if (Is8BitIndex) Push8((byte)X); else Push16(X); break; // PHX
                case 0xFA: if (Is8BitIndex) { byte v = Pull8(); X = v; SetNZ8(v); } else { X = Pull16(); SetNZ16(X); } break; // PLX
                case 0x5A: if (Is8BitIndex) Push8((byte)Y); else Push16(Y); break; // PHY
                case 0x7A: if (Is8BitIndex) { byte v = Pull8(); Y = v; SetNZ8(v); } else { Y = Pull16(); SetNZ16(Y); } break; // PLY
                case 0x08: Push8(P); break; // PHP
                case 0x28: P = Pull8(); if (E) P |= FLAG_M | FLAG_X; break; // PLP
                case 0x8B: Push8(DB); break; // PHB
                case 0xAB: DB = Pull8(); break; // PLB
                case 0x0B: Push16(D); break; // PHD
                case 0x2B: D = Pull16(); break; // PLD
                case 0x4B: Push8(PB); break; // PHK
                case 0xF4: { ushort v = FetchWord(); Push16(v); break; } // PEA
                case 0xD4: { var a = AddrDP(); Push16(Read16(a.bank, a.addr)); break; } // PEI

                // ---- Branches ----
                case 0x10: Branch(!GetFlag(FLAG_N)); break; // BPL
                case 0x30: Branch(GetFlag(FLAG_N)); break;  // BMI
                case 0x50: Branch(!GetFlag(FLAG_V)); break; // BVC
                case 0x70: Branch(GetFlag(FLAG_V)); break;  // BVS
                case 0x90: Branch(!GetFlag(FLAG_C)); break; // BCC
                case 0xB0: Branch(GetFlag(FLAG_C)); break;  // BCS
                case 0xD0: Branch(!GetFlag(FLAG_Z)); break; // BNE
                case 0xF0: Branch(GetFlag(FLAG_Z)); break;  // BEQ
                case 0x80: Branch(true); break;             // BRA
                case 0x82: { short offset = (short)FetchWord(); PC = (ushort)(PC + offset); break; } // BRL
                case 0x62: { short offset = (short)FetchWord(); Push16((ushort)(PC + offset)); break; } // PER

                // ---- Saltos / sub-rotinas ----
                case 0x4C: { var a = AddrAbs(); PC = (ushort)a.addr; break; } // JMP abs
                case 0x5C: { var a = AddrLong(); PB = (byte)a.bank; PC = (ushort)a.addr; break; } // JMP long
                case 0x6C: { ushort ptr = FetchWord(); PC = Read16(0, ptr); break; } // JMP (abs)
                case 0x7C: { ushort ptr = FetchWord(); int idx = Is8BitIndex ? (X & 0xFF) : X; PC = Read16(PB, (ptr + idx) & 0xFFFF); break; } // JMP (abs,X)
                case 0xDC: { ushort ptr = FetchWord(); byte lo = Read8(0, ptr); byte hi = Read8(0, ptr + 1); byte bank = Read8(0, ptr + 2); PC = (ushort)(lo | (hi << 8)); PB = bank; break; } // JML [abs]
                case 0x20: { ushort target = FetchWord(); Push16((ushort)(PC - 1)); PC = target; break; } // JSR abs
                case 0x22: { uint full = FetchLong(); Push8(PB); Push16((ushort)(PC - 1)); PB = (byte)(full >> 16); PC = (ushort)(full & 0xFFFF); break; } // JSL long
                case 0xFC: { ushort baseAddr = FetchWord(); int idx = Is8BitIndex ? (X & 0xFF) : X; Push16((ushort)(PC - 1)); PC = Read16(PB, (baseAddr + idx) & 0xFFFF); break; } // JSR (abs,X)
                case 0x60: PC = (ushort)(Pull16() + 1); break; // RTS
                case 0x6B: { PC = (ushort)(Pull16() + 1); PB = Pull8(); break; } // RTL
                case 0x40: { P = Pull8(); if (E) P |= FLAG_M | FLAG_X; PC = Pull16(); if (!E) PB = Pull8(); break; } // RTI

                case 0x00: // BRK
                    {
                        FetchByte(); // signature byte (ignorado)
                        if (!E) Push8(PB);
                        Push16(PC);
                        Push8(P);
                        SetFlag(FLAG_I, true);
                        SetFlag(FLAG_D, false);
                        PB = 0;
                        PC = Read16(0, E ? (ushort)0xFFFE : (ushort)0xFFE6);
                        break;
                    }

                case 0xCB: // WAI - nesta emulação simplificada apenas "não faz nada" (sem IRQ/NMI real)
                    break;
                case 0xDB: // STP
                    Stopped = true;
                    break;
                case 0x02: FetchByte(); break; // COP (coprocessador - não implementado, só consome o operando)
                case 0x42: FetchByte(); break; // WDM (reservado)

                // ---- MVN / MVP (block move) ----
                case 0x54: // MVN srcBank,destBank  (A = contador-1, X=src, Y=dest)
                    {
                        byte srcBank = FetchByte();
                        byte destBank = FetchByte();
                        byte v = Read8(srcBank, X);
                        Write8(destBank, Y, v);
                        X++; Y++; A--;
                        DB = destBank;
                        if (A != 0xFFFF) PC -= 3; // repete a instrução até A==0xFFFF
                        break;
                    }
                case 0x44: // MVP
                    {
                        byte srcBank = FetchByte();
                        byte destBank = FetchByte();
                        byte v = Read8(srcBank, X);
                        Write8(destBank, Y, v);
                        X--; Y--; A--;
                        DB = destBank;
                        if (A != 0xFFFF) PC -= 3;
                        break;
                    }

                // ---- LDA ----
                case 0xA9: { if (Is8BitA) { byte v = FetchByte(); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { ushort v = FetchWord(); A = v; SetNZ16(v); } break; }
                case 0xA5: { var a = AddrDP(); OpLda(a.bank, a.addr); break; }
                case 0xB5: { var a = AddrDPX(); OpLda(a.bank, a.addr); break; }
                case 0xAD: { var a = AddrAbs(); OpLda(a.bank, a.addr); break; }
                case 0xBD: { var a = AddrAbsX(); OpLda(a.bank, a.addr); break; }
                case 0xB9: { var a = AddrAbsY(); OpLda(a.bank, a.addr); break; }
                case 0xAF: { var a = AddrLong(); OpLda(a.bank, a.addr); break; }
                case 0xBF: { var a = AddrLongX(); OpLda(a.bank, a.addr); break; }
                case 0xA1: { var a = AddrDPIndirectX(); OpLda(a.bank, a.addr); break; }
                case 0xB1: { var a = AddrDPIndirectY(); OpLda(a.bank, a.addr); break; }
                case 0xB2: { var a = AddrDPIndirect(); OpLda(a.bank, a.addr); break; }
                case 0xA7: { var a = AddrDPIndirectLong(); OpLda(a.bank, a.addr); break; }
                case 0xB7: { var a = AddrDPIndirectLongY(); OpLda(a.bank, a.addr); break; }
                case 0xA3: { var a = AddrStackRel(); OpLda(a.bank, a.addr); break; }
                case 0xB3: { var a = AddrStackRelIndirectY(); OpLda(a.bank, a.addr); break; }

                // ---- LDX / LDY ----
                case 0xA2: { if (Is8BitIndex) { byte v = FetchByte(); X = v; SetNZ8(v); } else { ushort v = FetchWord(); X = v; SetNZ16(v); } break; }
                case 0xA6: { var a = AddrDP(); OpLdx(a.bank, a.addr); break; }
                case 0xB6: { var a = AddrDPY(); OpLdx(a.bank, a.addr); break; }
                case 0xAE: { var a = AddrAbs(); OpLdx(a.bank, a.addr); break; }
                case 0xBE: { var a = AddrAbsY(); OpLdx(a.bank, a.addr); break; }
                case 0xA0: { if (Is8BitIndex) { byte v = FetchByte(); Y = v; SetNZ8(v); } else { ushort v = FetchWord(); Y = v; SetNZ16(v); } break; }
                case 0xA4: { var a = AddrDP(); OpLdy(a.bank, a.addr); break; }
                case 0xB4: { var a = AddrDPX(); OpLdy(a.bank, a.addr); break; }
                case 0xAC: { var a = AddrAbs(); OpLdy(a.bank, a.addr); break; }
                case 0xBC: { var a = AddrAbsX(); OpLdy(a.bank, a.addr); break; }

                // ---- STA ----
                case 0x85: { var a = AddrDP(); OpSta(a.bank, a.addr); break; }
                case 0x95: { var a = AddrDPX(); OpSta(a.bank, a.addr); break; }
                case 0x8D: { var a = AddrAbs(); OpSta(a.bank, a.addr); break; }
                case 0x9D: { var a = AddrAbsX(); OpSta(a.bank, a.addr); break; }
                case 0x99: { var a = AddrAbsY(); OpSta(a.bank, a.addr); break; }
                case 0x8F: { var a = AddrLong(); OpSta(a.bank, a.addr); break; }
                case 0x9F: { var a = AddrLongX(); OpSta(a.bank, a.addr); break; }
                case 0x81: { var a = AddrDPIndirectX(); OpSta(a.bank, a.addr); break; }
                case 0x91: { var a = AddrDPIndirectY(); OpSta(a.bank, a.addr); break; }
                case 0x92: { var a = AddrDPIndirect(); OpSta(a.bank, a.addr); break; }
                case 0x87: { var a = AddrDPIndirectLong(); OpSta(a.bank, a.addr); break; }
                case 0x97: { var a = AddrDPIndirectLongY(); OpSta(a.bank, a.addr); break; }
                case 0x83: { var a = AddrStackRel(); OpSta(a.bank, a.addr); break; }
                case 0x93: { var a = AddrStackRelIndirectY(); OpSta(a.bank, a.addr); break; }

                // ---- STX / STY / STZ ----
                case 0x86: { var a = AddrDP(); OpStx(a.bank, a.addr); break; }
                case 0x96: { var a = AddrDPY(); OpStx(a.bank, a.addr); break; }
                case 0x8E: { var a = AddrAbs(); OpStx(a.bank, a.addr); break; }
                case 0x84: { var a = AddrDP(); OpSty(a.bank, a.addr); break; }
                case 0x94: { var a = AddrDPX(); OpSty(a.bank, a.addr); break; }
                case 0x8C: { var a = AddrAbs(); OpSty(a.bank, a.addr); break; }
                case 0x64: { var a = AddrDP(); if (Is8BitA) Write8(a.bank, a.addr, 0); else Write16(a.bank, a.addr, 0); break; } // STZ dp
                case 0x74: { var a = AddrDPX(); if (Is8BitA) Write8(a.bank, a.addr, 0); else Write16(a.bank, a.addr, 0); break; } // STZ dp,X
                case 0x9C: { var a = AddrAbs(); if (Is8BitA) Write8(a.bank, a.addr, 0); else Write16(a.bank, a.addr, 0); break; } // STZ abs
                case 0x9E: { var a = AddrAbsX(); if (Is8BitA) Write8(a.bank, a.addr, 0); else Write16(a.bank, a.addr, 0); break; } // STZ abs,X

                // ---- Transferência de registradores de índice (INX/DEX/etc) ----
                case 0xE8: { if (Is8BitIndex) { byte v = (byte)(X + 1); X = v; SetNZ8(v); } else { X++; SetNZ16(X); } break; } // INX
                case 0xCA: { if (Is8BitIndex) { byte v = (byte)(X - 1); X = v; SetNZ8(v); } else { X--; SetNZ16(X); } break; } // DEX
                case 0xC8: { if (Is8BitIndex) { byte v = (byte)(Y + 1); Y = v; SetNZ8(v); } else { Y++; SetNZ16(Y); } break; } // INY
                case 0x88: { if (Is8BitIndex) { byte v = (byte)(Y - 1); Y = v; SetNZ8(v); } else { Y--; SetNZ16(Y); } break; } // DEY
                case 0x1A: { if (Is8BitA) { byte v = (byte)((A & 0xFF) + 1); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { A++; SetNZ16(A); } break; } // INC A
                case 0x3A: { if (Is8BitA) { byte v = (byte)((A & 0xFF) - 1); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { A--; SetNZ16(A); } break; } // DEC A

                // ---- INC/DEC memória ----
                case 0xE6: { var a = AddrDP(); OpInc(a.bank, a.addr); break; }
                case 0xF6: { var a = AddrDPX(); OpInc(a.bank, a.addr); break; }
                case 0xEE: { var a = AddrAbs(); OpInc(a.bank, a.addr); break; }
                case 0xFE: { var a = AddrAbsX(); OpInc(a.bank, a.addr); break; }
                case 0xC6: { var a = AddrDP(); OpDec(a.bank, a.addr); break; }
                case 0xD6: { var a = AddrDPX(); OpDec(a.bank, a.addr); break; }
                case 0xCE: { var a = AddrAbs(); OpDec(a.bank, a.addr); break; }
                case 0xDE: { var a = AddrAbsX(); OpDec(a.bank, a.addr); break; }

                // ---- ADC / SBC ----
                case 0x69: { if (Is8BitA) { byte imm = FetchByte(); AdcImmediate8(imm); } else { ushort imm = FetchWord(); AdcImmediate16(imm); } break; }
                case 0x65: { var a = AddrDP(); OpAdc(a.bank, a.addr); break; }
                case 0x75: { var a = AddrDPX(); OpAdc(a.bank, a.addr); break; }
                case 0x6D: { var a = AddrAbs(); OpAdc(a.bank, a.addr); break; }
                case 0x7D: { var a = AddrAbsX(); OpAdc(a.bank, a.addr); break; }
                case 0x79: { var a = AddrAbsY(); OpAdc(a.bank, a.addr); break; }
                case 0x6F: { var a = AddrLong(); OpAdc(a.bank, a.addr); break; }
                case 0x7F: { var a = AddrLongX(); OpAdc(a.bank, a.addr); break; }
                case 0x61: { var a = AddrDPIndirectX(); OpAdc(a.bank, a.addr); break; }
                case 0x71: { var a = AddrDPIndirectY(); OpAdc(a.bank, a.addr); break; }
                case 0x72: { var a = AddrDPIndirect(); OpAdc(a.bank, a.addr); break; }
                case 0x67: { var a = AddrDPIndirectLong(); OpAdc(a.bank, a.addr); break; }
                case 0x77: { var a = AddrDPIndirectLongY(); OpAdc(a.bank, a.addr); break; }
                case 0x63: { var a = AddrStackRel(); OpAdc(a.bank, a.addr); break; }
                case 0x73: { var a = AddrStackRelIndirectY(); OpAdc(a.bank, a.addr); break; }

                case 0xE9: { if (Is8BitA) { byte imm = (byte)~FetchByte(); AdcImmediate8(imm); } else { ushort imm = (ushort)~FetchWord(); AdcImmediate16(imm); } break; }
                case 0xE5: { var a = AddrDP(); OpSbc(a.bank, a.addr); break; }
                case 0xF5: { var a = AddrDPX(); OpSbc(a.bank, a.addr); break; }
                case 0xED: { var a = AddrAbs(); OpSbc(a.bank, a.addr); break; }
                case 0xFD: { var a = AddrAbsX(); OpSbc(a.bank, a.addr); break; }
                case 0xF9: { var a = AddrAbsY(); OpSbc(a.bank, a.addr); break; }
                case 0xEF: { var a = AddrLong(); OpSbc(a.bank, a.addr); break; }
                case 0xFF: { var a = AddrLongX(); OpSbc(a.bank, a.addr); break; }
                case 0xE1: { var a = AddrDPIndirectX(); OpSbc(a.bank, a.addr); break; }
                case 0xF1: { var a = AddrDPIndirectY(); OpSbc(a.bank, a.addr); break; }
                case 0xF2: { var a = AddrDPIndirect(); OpSbc(a.bank, a.addr); break; }
                case 0xE7: { var a = AddrDPIndirectLong(); OpSbc(a.bank, a.addr); break; }
                case 0xF7: { var a = AddrDPIndirectLongY(); OpSbc(a.bank, a.addr); break; }
                case 0xE3: { var a = AddrStackRel(); OpSbc(a.bank, a.addr); break; }
                case 0xF3: { var a = AddrStackRelIndirectY(); OpSbc(a.bank, a.addr); break; }

                // ---- CMP / CPX / CPY ----
                case 0xC9: { if (Is8BitA) { byte imm = FetchByte(); int r = (A & 0xFF) - imm; SetFlag(FLAG_C, r >= 0); SetNZ8((byte)r); } else { ushort imm = FetchWord(); int r = A - imm; SetFlag(FLAG_C, r >= 0); SetNZ16((ushort)r); } break; }
                case 0xC5: { var a = AddrDP(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD5: { var a = AddrDPX(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xCD: { var a = AddrAbs(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xDD: { var a = AddrAbsX(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD9: { var a = AddrAbsY(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xCF: { var a = AddrLong(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xDF: { var a = AddrLongX(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xC1: { var a = AddrDPIndirectX(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD1: { var a = AddrDPIndirectY(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD2: { var a = AddrDPIndirect(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xC7: { var a = AddrDPIndirectLong(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD7: { var a = AddrDPIndirectLongY(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xC3: { var a = AddrStackRel(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }
                case 0xD3: { var a = AddrStackRelIndirectY(); OpCmp(a.bank, a.addr, A, Is8BitA); break; }

                case 0xE0: { if (Is8BitIndex) { byte imm = FetchByte(); int r = (X & 0xFF) - imm; SetFlag(FLAG_C, r >= 0); SetNZ8((byte)r); } else { ushort imm = FetchWord(); int r = X - imm; SetFlag(FLAG_C, r >= 0); SetNZ16((ushort)r); } break; }
                case 0xE4: { var a = AddrDP(); OpCmp(a.bank, a.addr, X, Is8BitIndex); break; }
                case 0xEC: { var a = AddrAbs(); OpCmp(a.bank, a.addr, X, Is8BitIndex); break; }
                case 0xC0: { if (Is8BitIndex) { byte imm = FetchByte(); int r = (Y & 0xFF) - imm; SetFlag(FLAG_C, r >= 0); SetNZ8((byte)r); } else { ushort imm = FetchWord(); int r = Y - imm; SetFlag(FLAG_C, r >= 0); SetNZ16((ushort)r); } break; }
                case 0xC4: { var a = AddrDP(); OpCmp(a.bank, a.addr, Y, Is8BitIndex); break; }
                case 0xCC: { var a = AddrAbs(); OpCmp(a.bank, a.addr, Y, Is8BitIndex); break; }

                // ---- AND / ORA / EOR ----
                case 0x29: { if (Is8BitA) { byte imm = FetchByte(); A = (ushort)((A & 0xFF00) | ((A & imm) & 0xFF)); SetNZ8((byte)A); } else { ushort imm = FetchWord(); A &= imm; SetNZ16(A); } break; }
                case 0x25: { var a = AddrDP(); OpAnd(a.bank, a.addr); break; }
                case 0x35: { var a = AddrDPX(); OpAnd(a.bank, a.addr); break; }
                case 0x2D: { var a = AddrAbs(); OpAnd(a.bank, a.addr); break; }
                case 0x3D: { var a = AddrAbsX(); OpAnd(a.bank, a.addr); break; }
                case 0x39: { var a = AddrAbsY(); OpAnd(a.bank, a.addr); break; }
                case 0x2F: { var a = AddrLong(); OpAnd(a.bank, a.addr); break; }
                case 0x3F: { var a = AddrLongX(); OpAnd(a.bank, a.addr); break; }
                case 0x21: { var a = AddrDPIndirectX(); OpAnd(a.bank, a.addr); break; }
                case 0x31: { var a = AddrDPIndirectY(); OpAnd(a.bank, a.addr); break; }
                case 0x32: { var a = AddrDPIndirect(); OpAnd(a.bank, a.addr); break; }
                case 0x27: { var a = AddrDPIndirectLong(); OpAnd(a.bank, a.addr); break; }
                case 0x37: { var a = AddrDPIndirectLongY(); OpAnd(a.bank, a.addr); break; }
                case 0x23: { var a = AddrStackRel(); OpAnd(a.bank, a.addr); break; }
                case 0x33: { var a = AddrStackRelIndirectY(); OpAnd(a.bank, a.addr); break; }

                case 0x09: { if (Is8BitA) { byte imm = FetchByte(); A = (ushort)((A & 0xFF00) | ((A | imm) & 0xFF)); SetNZ8((byte)A); } else { ushort imm = FetchWord(); A |= imm; SetNZ16(A); } break; }
                case 0x05: { var a = AddrDP(); OpOra(a.bank, a.addr); break; }
                case 0x15: { var a = AddrDPX(); OpOra(a.bank, a.addr); break; }
                case 0x0D: { var a = AddrAbs(); OpOra(a.bank, a.addr); break; }
                case 0x1D: { var a = AddrAbsX(); OpOra(a.bank, a.addr); break; }
                case 0x19: { var a = AddrAbsY(); OpOra(a.bank, a.addr); break; }
                case 0x0F: { var a = AddrLong(); OpOra(a.bank, a.addr); break; }
                case 0x1F: { var a = AddrLongX(); OpOra(a.bank, a.addr); break; }
                case 0x01: { var a = AddrDPIndirectX(); OpOra(a.bank, a.addr); break; }
                case 0x11: { var a = AddrDPIndirectY(); OpOra(a.bank, a.addr); break; }
                case 0x12: { var a = AddrDPIndirect(); OpOra(a.bank, a.addr); break; }
                case 0x07: { var a = AddrDPIndirectLong(); OpOra(a.bank, a.addr); break; }
                case 0x17: { var a = AddrDPIndirectLongY(); OpOra(a.bank, a.addr); break; }
                case 0x03: { var a = AddrStackRel(); OpOra(a.bank, a.addr); break; }
                case 0x13: { var a = AddrStackRelIndirectY(); OpOra(a.bank, a.addr); break; }

                case 0x49: { if (Is8BitA) { byte imm = FetchByte(); A = (ushort)((A & 0xFF00) | ((A ^ imm) & 0xFF)); SetNZ8((byte)A); } else { ushort imm = FetchWord(); A ^= imm; SetNZ16(A); } break; }
                case 0x45: { var a = AddrDP(); OpEor(a.bank, a.addr); break; }
                case 0x55: { var a = AddrDPX(); OpEor(a.bank, a.addr); break; }
                case 0x4D: { var a = AddrAbs(); OpEor(a.bank, a.addr); break; }
                case 0x5D: { var a = AddrAbsX(); OpEor(a.bank, a.addr); break; }
                case 0x59: { var a = AddrAbsY(); OpEor(a.bank, a.addr); break; }
                case 0x4F: { var a = AddrLong(); OpEor(a.bank, a.addr); break; }
                case 0x5F: { var a = AddrLongX(); OpEor(a.bank, a.addr); break; }
                case 0x41: { var a = AddrDPIndirectX(); OpEor(a.bank, a.addr); break; }
                case 0x51: { var a = AddrDPIndirectY(); OpEor(a.bank, a.addr); break; }
                case 0x52: { var a = AddrDPIndirect(); OpEor(a.bank, a.addr); break; }
                case 0x47: { var a = AddrDPIndirectLong(); OpEor(a.bank, a.addr); break; }
                case 0x57: { var a = AddrDPIndirectLongY(); OpEor(a.bank, a.addr); break; }
                case 0x43: { var a = AddrStackRel(); OpEor(a.bank, a.addr); break; }
                case 0x53: { var a = AddrStackRelIndirectY(); OpEor(a.bank, a.addr); break; }

                // ---- BIT ----
                case 0x89: { if (Is8BitA) { byte imm = FetchByte(); SetFlag(FLAG_Z, ((A & 0xFF) & imm) == 0); } else { ushort imm = FetchWord(); SetFlag(FLAG_Z, (A & imm) == 0); } break; } // BIT # (não afeta N/V)
                case 0x24: { var a = AddrDP(); OpBit(a.bank, a.addr, false); break; }
                case 0x34: { var a = AddrDPX(); OpBit(a.bank, a.addr, false); break; }
                case 0x2C: { var a = AddrAbs(); OpBit(a.bank, a.addr, false); break; }
                case 0x3C: { var a = AddrAbsX(); OpBit(a.bank, a.addr, false); break; }

                // ---- TRB / TSB ----
                case 0x14: { var a = AddrDP(); TrbTsb(a.bank, a.addr, true); break; }
                case 0x1C: { var a = AddrAbs(); TrbTsb(a.bank, a.addr, true); break; }
                case 0x04: { var a = AddrDP(); TrbTsb(a.bank, a.addr, false); break; }
                case 0x0C: { var a = AddrAbs(); TrbTsb(a.bank, a.addr, false); break; }

                // ---- Deslocamentos em acumulador ----
                case 0x0A: { if (Is8BitA) { byte v = (byte)(A & 0xFF); SetFlag(FLAG_C, (v & 0x80) != 0); v <<= 1; A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { SetFlag(FLAG_C, (A & 0x8000) != 0); A <<= 1; SetNZ16(A); } break; } // ASL A
                case 0x4A: { if (Is8BitA) { byte v = (byte)(A & 0xFF); SetFlag(FLAG_C, (v & 0x01) != 0); v >>= 1; A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { SetFlag(FLAG_C, (A & 1) != 0); A >>= 1; SetNZ16(A); } break; } // LSR A
                case 0x2A: { int c = GetFlag(FLAG_C) ? 1 : 0; if (Is8BitA) { byte v = (byte)(A & 0xFF); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)((v << 1) | c); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { SetFlag(FLAG_C, (A & 0x8000) != 0); A = (ushort)((A << 1) | c); SetNZ16(A); } break; } // ROL A
                case 0x6A: { int c = GetFlag(FLAG_C) ? 1 : 0; if (Is8BitA) { byte v = (byte)(A & 0xFF); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)((v >> 1) | (c << 7)); A = (ushort)((A & 0xFF00) | v); SetNZ8(v); } else { SetFlag(FLAG_C, (A & 1) != 0); A = (ushort)((A >> 1) | (c << 15)); SetNZ16(A); } break; } // ROR A

                // ---- Deslocamentos em memória ----
                case 0x06: { var a = AddrDP(); OpAsl(a.bank, a.addr); break; }
                case 0x16: { var a = AddrDPX(); OpAsl(a.bank, a.addr); break; }
                case 0x0E: { var a = AddrAbs(); OpAsl(a.bank, a.addr); break; }
                case 0x1E: { var a = AddrAbsX(); OpAsl(a.bank, a.addr); break; }
                case 0x46: { var a = AddrDP(); OpLsr(a.bank, a.addr); break; }
                case 0x56: { var a = AddrDPX(); OpLsr(a.bank, a.addr); break; }
                case 0x4E: { var a = AddrAbs(); OpLsr(a.bank, a.addr); break; }
                case 0x5E: { var a = AddrAbsX(); OpLsr(a.bank, a.addr); break; }
                case 0x26: { var a = AddrDP(); OpRol(a.bank, a.addr); break; }
                case 0x36: { var a = AddrDPX(); OpRol(a.bank, a.addr); break; }
                case 0x2E: { var a = AddrAbs(); OpRol(a.bank, a.addr); break; }
                case 0x3E: { var a = AddrAbsX(); OpRol(a.bank, a.addr); break; }
                case 0x66: { var a = AddrDP(); OpRor(a.bank, a.addr); break; }
                case 0x76: { var a = AddrDPX(); OpRor(a.bank, a.addr); break; }
                case 0x6E: { var a = AddrAbs(); OpRor(a.bank, a.addr); break; }
                case 0x7E: { var a = AddrAbsX(); OpRor(a.bank, a.addr); break; }

                default:
                    UnknownOpcode = op;
                    UnknownOpcodeAt = opPC;
                    return false;
            }

            return true;
        }

        public byte? UnknownOpcode;
        public ushort UnknownOpcodeAt;
        public bool Stopped;

        private void AdcImmediate8(byte imm)
        {
            int c = GetFlag(FLAG_C) ? 1 : 0;
            int result = (A & 0xFF) + imm + c;
            SetFlag(FLAG_V, (~((A & 0xFF) ^ imm) & ((A & 0xFF) ^ result) & 0x80) != 0);
            SetFlag(FLAG_C, result > 0xFF);
            A = (ushort)((A & 0xFF00) | (result & 0xFF));
            SetNZ8((byte)A);
        }

        private void AdcImmediate16(ushort imm)
        {
            int c = GetFlag(FLAG_C) ? 1 : 0;
            int result = A + imm + c;
            SetFlag(FLAG_V, (~(A ^ imm) & (A ^ result) & 0x8000) != 0);
            SetFlag(FLAG_C, result > 0xFFFF);
            A = (ushort)result;
            SetNZ16(A);
        }

        private void TrbTsb(int bank, int addr, bool isTrb)
        {
            if (Is8BitA)
            {
                byte m = Read8(bank, addr);
                SetFlag(FLAG_Z, ((byte)A & m) == 0);
                m = isTrb ? (byte)(m & ~(byte)A) : (byte)(m | (byte)A);
                Write8(bank, addr, m);
            }
            else
            {
                ushort m = Read16(bank, addr);
                SetFlag(FLAG_Z, (A & m) == 0);
                m = isTrb ? (ushort)(m & ~A) : (ushort)(m | A);
                Write16(bank, addr, m);
            }
        }

        /// <summary>
        /// Dispara uma interrupção NMI (chamada uma vez por frame, no início
        /// do V-Blank, se habilitada em NMITIMEN). Empilha o estado e pula
        /// para o vetor de NMI.
        /// </summary>
        public void TriggerNmi()
        {
            if (!E) Push8(PB);
            Push16(PC);
            Push8(P);
            SetFlag(FLAG_I, true);
            SetFlag(FLAG_D, false);
            PB = 0;
            PC = Read16(0, E ? (ushort)0xFFFA : (ushort)0xFFEA);
        }

        /// <summary>
        /// Dispara uma interrupção IRQ (usada por alguns jogos via H/V-IRQ
        /// da PPU). Só age se a flag I estiver desabilitada.
        /// </summary>
        public void TriggerIrq()
        {
            if (GetFlag(FLAG_I)) return;
            if (!E) Push8(PB);
            Push16(PC);
            Push8(P);
            SetFlag(FLAG_I, true);
            PB = 0;
            PC = Read16(0, E ? (ushort)0xFFFE : (ushort)0xFFEE);
        }

        public void SaveState(System.IO.BinaryWriter w)
        {
            w.Write(A); w.Write(X); w.Write(Y); w.Write(SP); w.Write(D);
            w.Write(DB); w.Write(PB); w.Write(PC); w.Write(P); w.Write(E);
            w.Write(Cycles); w.Write(InstructionsExecuted);
        }

        public void LoadState(System.IO.BinaryReader r)
        {
            A = r.ReadUInt16(); X = r.ReadUInt16(); Y = r.ReadUInt16(); SP = r.ReadUInt16(); D = r.ReadUInt16();
            DB = r.ReadByte(); PB = r.ReadByte(); PC = r.ReadUInt16(); P = r.ReadByte(); E = r.ReadBoolean();
            Cycles = r.ReadInt64(); InstructionsExecuted = r.ReadInt64();
            UnknownOpcode = null; Stopped = false;
        }

        public string DumpRegisters()
        {
            return $"PC={PB:X2}:{PC:X4} A={A:X4} X={X:X4} Y={Y:X4} SP={SP:X4} D={D:X4} DB={DB:X2} " +
                   $"P={P:X2} ({(E ? "EMU" : "NATIVE")}) [N={(GetFlag(FLAG_N) ? 1 : 0)} V={(GetFlag(FLAG_V) ? 1 : 0)} " +
                   $"M={(Is8BitA ? 8 : 16)} X={(Is8BitIndex ? 8 : 16)} D={(GetFlag(FLAG_D) ? 1 : 0)} " +
                   $"I={(GetFlag(FLAG_I) ? 1 : 0)} Z={(GetFlag(FLAG_Z) ? 1 : 0)} C={(GetFlag(FLAG_C) ? 1 : 0)}]";
        }
    }
}
