using System;

namespace MeikoEmu
{
    /// <summary>
    /// Emulação do SPC700, o processador de 8 bits dedicado ao som do SNES.
    /// É um chip totalmente separado da CPU principal (65816): tem seus
    /// próprios 64KB de RAM (ARAM) e fala com a CPU principal só através de
    /// 4 "portas" de comunicação (que, do lado da CPU principal, são os
    /// registradores $2140-$2143).
    ///
    /// Cobre a maior parte do conjunto de instruções do SPC700. Opcodes não
    /// implementados são reportados (mesmo padrão usado no Cpu65816) em vez
    /// de travar silenciosamente.
    /// </summary>
    public class SpcCpu
    {
        private readonly Apu _apu;

        public byte A, X, Y, SP;
        public ushort PC;
        public byte PSW; // N V P B H I Z C

        private const byte FLAG_N = 0x80;
        private const byte FLAG_V = 0x40;
        private const byte FLAG_P = 0x20; // seleciona direct page 0x00xx ou 0x01xx
        private const byte FLAG_B = 0x10;
        private const byte FLAG_H = 0x08;
        private const byte FLAG_I = 0x04;
        private const byte FLAG_Z = 0x02;
        private const byte FLAG_C = 0x01;

        public long InstructionsExecuted;
        public byte? UnknownOpcode;
        public ushort UnknownOpcodeAt;
        public bool Stopped;

        public SpcCpu(Apu apu)
        {
            _apu = apu;
        }

        public void Reset()
        {
            A = X = Y = 0;
            SP = 0xEF;
            PSW = 0x02;
            PC = ReadWord(0xFFFE); // vetor de reset do SPC700
        }

        private bool GetFlag(byte mask) => (PSW & mask) != 0;
        private void SetFlag(byte mask, bool v) { if (v) PSW |= mask; else PSW = (byte)(PSW & ~mask); }
        private void SetNZ(byte v) { SetFlag(FLAG_Z, v == 0); SetFlag(FLAG_N, (v & 0x80) != 0); }
        private void SetNZ16(ushort v) { SetFlag(FLAG_Z, v == 0); SetFlag(FLAG_N, (v & 0x8000) != 0); }
        private ushort ReadWord16(int a) => (ushort)(Read(a) | (Read(a + 1) << 8));
        private void WriteWord16(int a, ushort v) { Write(a, (byte)v); Write(a + 1, (byte)(v >> 8)); }

        private int DpBase => GetFlag(FLAG_P) ? 0x100 : 0x000;

        private byte Read(int addr) => _apu.ReadAram((ushort)addr);
        private void Write(int addr, byte v) => _apu.WriteAram((ushort)addr, v);
        private ushort ReadWord(int addr) => (ushort)(Read(addr) | (Read(addr + 1) << 8));

        private byte FetchByte() => Read(PC++);
        private ushort FetchWord() { byte lo = FetchByte(); byte hi = FetchByte(); return (ushort)(lo | (hi << 8)); }

        private void Push(byte v) { Write(0x100 + SP, v); SP--; }
        private byte Pop() { SP++; return Read(0x100 + SP); }
        private void PushWord(ushort v) { Push((byte)(v >> 8)); Push((byte)v); }
        private ushort PopWord() { byte lo = Pop(); byte hi = Pop(); return (ushort)(lo | (hi << 8)); }

        // ---- Modos de endereçamento (devolvem o endereço efetivo de 16 bits) ----
        private int AddrDp() => DpBase + FetchByte();
        private int AddrDpX() => DpBase + ((FetchByte() + X) & 0xFF);
        private int AddrDpY() => DpBase + ((FetchByte() + Y) & 0xFF);
        private int AddrAbs() => FetchWord();
        private int AddrAbsX() => (FetchWord() + X) & 0xFFFF;
        private int AddrAbsY() => (FetchWord() + Y) & 0xFFFF;
        private int AddrDpIndX() { int ptr = DpBase + ((FetchByte() + X) & 0xFF); return Read(ptr) | (Read(ptr + 1) << 8); }
        private int AddrDpIndY() { int ptr = DpBase + FetchByte(); int baseAddr = Read(ptr) | (Read(ptr + 1) << 8); return (baseAddr + Y) & 0xFFFF; }
        private int AddrIndX => DpBase + X; // (X): usado por alguns opcodes (sem consumir operando)
        private int AddrIndY => DpBase + Y;

        /// <summary>Executa uma instrução. Retorna false se achou opcode desconhecido.</summary>
        public bool Step()
        {
            ushort opPC = PC;
            byte op = FetchByte();
            InstructionsExecuted++;

            switch (op)
            {
                case 0x00: break; // NOP
                case 0xEF: Stopped = true; break; // SLEEP
                case 0xFF: Stopped = true; break; // STOP

                // ---- Flags ----
                case 0x60: SetFlag(FLAG_C, false); break; // CLRC
                case 0x80: SetFlag(FLAG_C, true); break;  // SETC
                case 0xED: SetFlag(FLAG_C, !GetFlag(FLAG_C)); break; // NOTC
                case 0x20: SetFlag(FLAG_P, false); break; // CLRP
                case 0x40: SetFlag(FLAG_P, true); break;  // SETP
                case 0xA0: SetFlag(FLAG_I, true); break;  // EI
                case 0xC0: SetFlag(FLAG_I, false); break; // DI
                case 0xE0: SetFlag(FLAG_V, false); SetFlag(FLAG_H, false); break; // CLRV

                // ---- MOV: carregar A/X/Y ----
                case 0xE8: A = FetchByte(); SetNZ(A); break; // MOV A,#imm
                case 0xE4: A = Read(AddrDp()); SetNZ(A); break;
                case 0xF4: A = Read(AddrDpX()); SetNZ(A); break;
                case 0xE5: A = Read(AddrAbs()); SetNZ(A); break;
                case 0xF5: A = Read(AddrAbsX()); SetNZ(A); break;
                case 0xF6: A = Read(AddrAbsY()); SetNZ(A); break;
                case 0xE6: A = Read(AddrIndX); SetNZ(A); break;      // MOV A,(X)
                case 0xBF: A = Read(AddrIndX); X++; SetNZ(A); break; // MOV A,(X)+
                case 0xE7: A = Read(AddrDpIndX()); SetNZ(A); break;
                case 0xF7: A = Read(AddrDpIndY()); SetNZ(A); break;

                case 0xCD: X = FetchByte(); SetNZ(X); break; // MOV X,#imm
                case 0xF8: X = Read(AddrDp()); SetNZ(X); break;
                case 0xF9: X = Read(AddrDpY()); SetNZ(X); break;
                case 0xE9: X = Read(AddrAbs()); SetNZ(X); break;

                case 0x8D: Y = FetchByte(); SetNZ(Y); break; // MOV Y,#imm
                case 0xEB: Y = Read(AddrDp()); SetNZ(Y); break;
                case 0xFB: Y = Read(AddrDpX()); SetNZ(Y); break;
                case 0xEC: Y = Read(AddrAbs()); SetNZ(Y); break;

                // ---- MOV: guardar A/X/Y na memória ----
                case 0xC4: Write(AddrDp(), A); break;
                case 0xD4: Write(AddrDpX(), A); break;
                case 0xC5: Write(AddrAbs(), A); break;
                case 0xD5: Write(AddrAbsX(), A); break;
                case 0xD6: Write(AddrAbsY(), A); break;
                case 0xC6: Write(AddrIndX, A); break;
                case 0xAF: Write(AddrIndX, A); X++; break; // MOV (X)+,A
                case 0xC7: Write(AddrDpIndX(), A); break;
                case 0xD7: Write(AddrDpIndY(), A); break;

                case 0xD8: Write(AddrDp(), X); break;
                case 0xD9: Write(AddrDpY(), X); break;
                case 0xC9: Write(AddrAbs(), X); break;

                case 0xCB: Write(AddrDp(), Y); break;
                case 0xDB: Write(AddrDpX(), Y); break;
                case 0xCC: Write(AddrAbs(), Y); break;

                // ---- MOV entre registradores ----
                case 0x7D: A = X; SetNZ(A); break; // MOV A,X
                case 0x5D: X = A; SetNZ(X); break; // MOV X,A
                case 0xFD: Y = A; SetNZ(Y); break; // MOV Y,A
                case 0xDD: A = Y; SetNZ(A); break; // MOV A,Y
                case 0x9D: X = SP; SetNZ(X); break; // MOV X,SP
                case 0xBD: SP = X; break;           // MOV SP,X

                // ---- MOV dp,dp / dp,#imm ----
                case 0xFA: { int src = AddrDp(); byte v = Read(src); Write(AddrDp(), v); break; } // MOV dp,dp
                case 0x09: { int src = AddrDp(); int dest = AddrDp(); byte v = (byte)(Read(dest) | Read(src)); Write(dest, v); SetNZ(v); break; } // OR dp,dp
                case 0x29: { int src = AddrDp(); int dest = AddrDp(); byte v = (byte)(Read(dest) & Read(src)); Write(dest, v); SetNZ(v); break; } // AND dp,dp
                case 0x49: { int src = AddrDp(); int dest = AddrDp(); byte v = (byte)(Read(dest) ^ Read(src)); Write(dest, v); SetNZ(v); break; } // EOR dp,dp
                case 0x8F: { byte v = FetchByte(); Write(AddrDp(), v); break; } // MOV dp,#imm

                // ---- Pilha ----
                case 0x2D: Push(A); break; // PUSH A
                case 0x4D: Push(X); break; // PUSH X
                case 0x6D: Push(Y); break; // PUSH Y
                case 0x0D: Push(PSW); break; // PUSH PSW
                case 0xAE: A = Pop(); break; // POP A
                case 0xCE: X = Pop(); break; // POP X
                case 0xEE: Y = Pop(); break; // POP Y
                case 0x8E: PSW = Pop(); break; // POP PSW

                // ---- Aritmética: ADC ----
                case 0x88: Adc(ref A, FetchByte()); break;
                case 0x84: Adc(ref A, Read(AddrDp())); break;
                case 0x94: Adc(ref A, Read(AddrDpX())); break;
                case 0x85: Adc(ref A, Read(AddrAbs())); break;
                case 0x95: Adc(ref A, Read(AddrAbsX())); break;
                case 0x96: Adc(ref A, Read(AddrAbsY())); break;
                case 0x86: Adc(ref A, Read(AddrIndX)); break;
                case 0x87: Adc(ref A, Read(AddrDpIndX())); break;
                case 0x97: Adc(ref A, Read(AddrDpIndY())); break;
                case 0x99: { int d1 = AddrIndX; int d2 = DpBase + Y; byte v1 = Read(d1); byte v2 = Read(d2); byte r = v1; Adc(ref r, v2); Write(d1, r); break; } // ADC (X),(Y)

                // ---- SBC ----
                case 0xA8: Sbc(ref A, FetchByte()); break;
                case 0xA4: Sbc(ref A, Read(AddrDp())); break;
                case 0xB4: Sbc(ref A, Read(AddrDpX())); break;
                case 0xA5: Sbc(ref A, Read(AddrAbs())); break;
                case 0xB5: Sbc(ref A, Read(AddrAbsX())); break;
                case 0xB6: Sbc(ref A, Read(AddrAbsY())); break;
                case 0xA6: Sbc(ref A, Read(AddrIndX)); break;
                case 0xA7: Sbc(ref A, Read(AddrDpIndX())); break;
                case 0xB7: Sbc(ref A, Read(AddrDpIndY())); break;

                // ---- CMP A ----
                case 0x68: Cmp(A, FetchByte()); break;
                case 0x64: Cmp(A, Read(AddrDp())); break;
                case 0x74: Cmp(A, Read(AddrDpX())); break;
                case 0x65: Cmp(A, Read(AddrAbs())); break;
                case 0x75: Cmp(A, Read(AddrAbsX())); break;
                case 0x76: Cmp(A, Read(AddrAbsY())); break;
                case 0x66: Cmp(A, Read(AddrIndX)); break;
                case 0x67: Cmp(A, Read(AddrDpIndX())); break;
                case 0x77: Cmp(A, Read(AddrDpIndY())); break;
                // CMP X / Y
                case 0xC8: Cmp(X, FetchByte()); break;
                case 0x3E: Cmp(X, Read(AddrDp())); break;
                case 0x1E: Cmp(X, Read(AddrAbs())); break;
                case 0xAD: Cmp(Y, FetchByte()); break;
                case 0x7E: Cmp(Y, Read(AddrDp())); break;
                case 0x5E: Cmp(Y, Read(AddrAbs())); break;

                // ---- AND / OR / EOR (A) ----
                case 0x28: A &= FetchByte(); SetNZ(A); break;
                case 0x24: A &= Read(AddrDp()); SetNZ(A); break;
                case 0x34: A &= Read(AddrDpX()); SetNZ(A); break;
                case 0x25: A &= Read(AddrAbs()); SetNZ(A); break;
                case 0x35: A &= Read(AddrAbsX()); SetNZ(A); break;
                case 0x36: A &= Read(AddrAbsY()); SetNZ(A); break;
                case 0x26: A &= Read(AddrIndX); SetNZ(A); break;
                case 0x27: A &= Read(AddrDpIndX()); SetNZ(A); break;
                case 0x37: A &= Read(AddrDpIndY()); SetNZ(A); break;

                case 0x08: A |= FetchByte(); SetNZ(A); break;
                case 0x04: A |= Read(AddrDp()); SetNZ(A); break;
                case 0x14: A |= Read(AddrDpX()); SetNZ(A); break;
                case 0x05: A |= Read(AddrAbs()); SetNZ(A); break;
                case 0x15: A |= Read(AddrAbsX()); SetNZ(A); break;
                case 0x16: A |= Read(AddrAbsY()); SetNZ(A); break;
                case 0x06: A |= Read(AddrIndX); SetNZ(A); break;
                case 0x07: A |= Read(AddrDpIndX()); SetNZ(A); break;
                case 0x17: A |= Read(AddrDpIndY()); SetNZ(A); break;

                case 0x48: A ^= FetchByte(); SetNZ(A); break;
                case 0x44: A ^= Read(AddrDp()); SetNZ(A); break;
                case 0x54: A ^= Read(AddrDpX()); SetNZ(A); break;
                case 0x45: A ^= Read(AddrAbs()); SetNZ(A); break;
                case 0x55: A ^= Read(AddrAbsX()); SetNZ(A); break;
                case 0x56: A ^= Read(AddrAbsY()); SetNZ(A); break;
                case 0x46: A ^= Read(AddrIndX); SetNZ(A); break;
                case 0x47: A ^= Read(AddrDpIndX()); SetNZ(A); break;
                case 0x57: A ^= Read(AddrDpIndY()); SetNZ(A); break;

                // ---- INC/DEC registradores ----
                case 0xBC: A++; SetNZ(A); break;
                case 0x9C: A--; SetNZ(A); break;
                case 0x3D: X++; SetNZ(X); break;
                case 0x1D: X--; SetNZ(X); break;
                case 0xFC: Y++; SetNZ(Y); break;
                case 0xDC: Y--; SetNZ(Y); break;
                // INC/DEC memoria
                case 0xAB: { int a = AddrDp(); byte v = (byte)(Read(a) + 1); Write(a, v); SetNZ(v); break; }
                case 0xBB: { int a = AddrDpX(); byte v = (byte)(Read(a) + 1); Write(a, v); SetNZ(v); break; }
                case 0xAC: { int a = AddrAbs(); byte v = (byte)(Read(a) + 1); Write(a, v); SetNZ(v); break; }
                case 0x8B: { int a = AddrDp(); byte v = (byte)(Read(a) - 1); Write(a, v); SetNZ(v); break; }
                case 0x9B: { int a = AddrDpX(); byte v = (byte)(Read(a) - 1); Write(a, v); SetNZ(v); break; }
                case 0x8C: { int a = AddrAbs(); byte v = (byte)(Read(a) - 1); Write(a, v); SetNZ(v); break; }

                // ---- Deslocamentos (A e memória) ----
                case 0x1C: SetFlag(FLAG_C, (A & 0x80) != 0); A <<= 1; SetNZ(A); break; // ASL A
                case 0x0B: { int a = AddrDp(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)(v << 1); Write(a, v); SetNZ(v); break; }
                case 0x1B: { int a = AddrDpX(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)(v << 1); Write(a, v); SetNZ(v); break; }
                case 0x0C: { int a = AddrAbs(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)(v << 1); Write(a, v); SetNZ(v); break; }

                case 0x5C: SetFlag(FLAG_C, (A & 0x01) != 0); A >>= 1; SetNZ(A); break; // LSR A
                case 0x4B: { int a = AddrDp(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)(v >> 1); Write(a, v); SetNZ(v); break; }
                case 0x5B: { int a = AddrDpX(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)(v >> 1); Write(a, v); SetNZ(v); break; }
                case 0x4C: { int a = AddrAbs(); byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)(v >> 1); Write(a, v); SetNZ(v); break; }

                case 0x3C: { int c = GetFlag(FLAG_C) ? 1 : 0; SetFlag(FLAG_C, (A & 0x80) != 0); A = (byte)((A << 1) | c); SetNZ(A); break; } // ROL A
                case 0x2B: { int a = AddrDp(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)((v << 1) | c); Write(a, v); SetNZ(v); break; }
                case 0x3B: { int a = AddrDpX(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)((v << 1) | c); Write(a, v); SetNZ(v); break; }
                case 0x2C: { int a = AddrAbs(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x80) != 0); v = (byte)((v << 1) | c); Write(a, v); SetNZ(v); break; }

                case 0x7C: { int c = GetFlag(FLAG_C) ? 1 : 0; SetFlag(FLAG_C, (A & 0x01) != 0); A = (byte)((A >> 1) | (c << 7)); SetNZ(A); break; } // ROR A
                case 0x6B: { int a = AddrDp(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)((v >> 1) | (c << 7)); Write(a, v); SetNZ(v); break; }
                case 0x7B: { int a = AddrDpX(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)((v >> 1) | (c << 7)); Write(a, v); SetNZ(v); break; }
                case 0x6C: { int a = AddrAbs(); int c = GetFlag(FLAG_C) ? 1 : 0; byte v = Read(a); SetFlag(FLAG_C, (v & 0x01) != 0); v = (byte)((v >> 1) | (c << 7)); Write(a, v); SetNZ(v); break; }

                // ---- Branches ----
                case 0x2F: Branch(true); break;             // BRA
                case 0xF0: Branch(GetFlag(FLAG_Z)); break;  // BEQ
                case 0xD0: Branch(!GetFlag(FLAG_Z)); break; // BNE
                case 0xB0: Branch(GetFlag(FLAG_C)); break;  // BCS
                case 0x90: Branch(!GetFlag(FLAG_C)); break; // BCC
                case 0x70: Branch(GetFlag(FLAG_V)); break;  // BVS
                case 0x50: Branch(!GetFlag(FLAG_V)); break; // BVC
                case 0x30: Branch(GetFlag(FLAG_N)); break;  // BMI
                case 0x10: Branch(!GetFlag(FLAG_N)); break; // BPL

                // BBS/BBC (testa um bit específico de um endereço direct page e desvia)
                case 0x03: case 0x23: case 0x43: case 0x63: case 0x83: case 0xA3: case 0xC3: case 0xE3:
                    { int bit = (op >> 5) & 7; int a = AddrDp(); bool set = (Read(a) & (1 << bit)) != 0; Branch(set); break; } // BBS
                case 0x13: case 0x33: case 0x53: case 0x73: case 0x93: case 0xB3: case 0xD3: case 0xF3:
                    { int bit = (op >> 5) & 7; int a = AddrDp(); bool set = (Read(a) & (1 << bit)) != 0; Branch(!set); break; } // BBC

                // CBNE: compara A com um valor em memória e desvia se diferente
                case 0x2E: { int a = AddrDp(); byte v = Read(a); Branch(A != v); break; }
                case 0xDE: { int a = AddrDpX(); byte v = Read(a); Branch(A != v); break; }

                // DBNZ: decrementa e desvia se não chegou a zero
                case 0x6E: { int a = AddrDp(); byte v = (byte)(Read(a) - 1); Write(a, v); Branch(v != 0); break; }
                case 0xFE: { Y--; Branch(Y != 0); break; }

                // ---- CALL / RET ----
                case 0x5F: PC = FetchWord(); break; // JMP !a
                case 0x1F: { ushort baseAddr = FetchWord(); PC = ReadWord((baseAddr + X) & 0xFFFF); break; } // JMP [!a+X]
                case 0x3F: { ushort target = FetchWord(); PushWord(PC); PC = target; break; } // CALL
                case 0x6F: PC = PopWord(); break; // RET
                case 0x7F: { PC = PopWord(); PSW = Pop(); break; } // RETI

                // ---- Multiplicação / Divisão ----
                case 0xCF: { ushort result = (ushort)(Y * A); A = (byte)(result & 0xFF); Y = (byte)(result >> 8); SetNZ(Y); break; } // MUL YA
                case 0x9E: // DIV YA,X
                    {
                        int ya = (Y << 8) | A;
                        if (X == 0) { A = 0xFF; Y = (byte)ya; SetFlag(FLAG_V, true); }
                        else { A = (byte)(ya / X); Y = (byte)(ya % X); SetFlag(FLAG_V, (ya / X) > 0xFF); }
                        SetNZ(A);
                        break;
                    }

                case 0x9F: // XCN (troca os nibbles de A)
                    A = (byte)((A << 4) | (A >> 4)); SetNZ(A); break;

                // CMP dp,#imm / CMP (X),(Y) e variantes memoria-memoria
                case 0x78: { byte imm = FetchByte(); int a = AddrDp(); Cmp(Read(a), imm); break; }
                case 0x79: { int d1 = AddrIndX; int d2 = DpBase + Y; Cmp(Read(d1), Read(d2)); break; } // CMP (X),(Y)

                // AND dp,#imm / OR dp,#imm / EOR dp,#imm (memoria com imediato)
                case 0x38: { byte imm = FetchByte(); int a = AddrDp(); byte v = (byte)(Read(a) & imm); Write(a, v); SetNZ(v); break; }
                case 0x18: { byte imm = FetchByte(); int a = AddrDp(); byte v = (byte)(Read(a) | imm); Write(a, v); SetNZ(v); break; }
                case 0x58: { byte imm = FetchByte(); int a = AddrDp(); byte v = (byte)(Read(a) ^ imm); Write(a, v); SetNZ(v); break; }

                // TCALL 0-15: chama um vetor fixo de uma tabela no topo da memoria (0xFFDE-n*2)
                case 0x01: case 0x11: case 0x21: case 0x31: case 0x41: case 0x51: case 0x61: case 0x71:
                case 0x81: case 0x91: case 0xA1: case 0xB1: case 0xC1: case 0xD1: case 0xE1: case 0xF1:
                    { int n = (op >> 4) & 0xF; PushWord(PC); PC = ReadWord(0xFFDE - n * 2); break; }

                // SET1/CLR1 dp.bit (liga/desliga um bit especifico de um endereco direct page)
                case 0x02: case 0x22: case 0x42: case 0x62: case 0x82: case 0xA2: case 0xC2: case 0xE2:
                    { int bit = (op >> 5) & 7; int a = AddrDp(); Write(a, (byte)(Read(a) | (1 << bit))); break; }
                case 0x12: case 0x32: case 0x52: case 0x72: case 0x92: case 0xB2: case 0xD2: case 0xF2:
                    { int bit = (op >> 5) & 7; int a = AddrDp(); Write(a, (byte)(Read(a) & ~(1 << bit))); break; }

                // INCW/DECW dp: incrementa/decrementa uma palavra de 16 bits na direct page
                case 0x3A: { int a = AddrDp(); ushort v = (ushort)(ReadWord16(a) + 1); WriteWord16(a, v); SetNZ16(v); break; }
                case 0x1A: { int a = AddrDp(); ushort v = (ushort)(ReadWord16(a) - 1); WriteWord16(a, v); SetNZ16(v); break; }

                // MOVW: move uma palavra de 16 bits entre YA e a direct page
                case 0xBA: { int a = AddrDp(); ushort v = ReadWord16(a); A = (byte)v; Y = (byte)(v >> 8); SetNZ16(v); break; } // MOVW YA,dp
                case 0xDA: { int a = AddrDp(); WriteWord16(a, (ushort)(A | (Y << 8))); break; } // MOVW dp,YA

                // ADDW/SUBW YA,dp / CMPW YA,dp
                case 0x7A: { int a = AddrDp(); ushort ya = (ushort)(A | (Y << 8)); ushort m = ReadWord16(a); int result = ya + m; SetFlag(FLAG_C, result > 0xFFFF); SetFlag(FLAG_V, (~(ya ^ m) & (ya ^ result) & 0x8000) != 0); ya = (ushort)result; A = (byte)ya; Y = (byte)(ya >> 8); SetNZ16(ya); break; }
                case 0x9A: { int a = AddrDp(); ushort ya = (ushort)(A | (Y << 8)); ushort m = ReadWord16(a); int result = ya - m; SetFlag(FLAG_C, result >= 0); ya = (ushort)result; A = (byte)ya; Y = (byte)(ya >> 8); SetNZ16(ya); break; }
                case 0x5A: { int a = AddrDp(); ushort ya = (ushort)(A | (Y << 8)); ushort m = ReadWord16(a); int result = ya - m; SetFlag(FLAG_C, result >= 0); SetNZ16((ushort)result); break; }

                // Operações de bit único (testa/liga/desliga um bit específico
                // de um endereço de memória, combinando com o carry)
                case 0x0A: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) != 0; SetFlag(FLAG_C, GetFlag(FLAG_C) | m); break; } // OR1 C,m.b
                case 0x2A: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) == 0; SetFlag(FLAG_C, GetFlag(FLAG_C) | m); break; } // OR1 C,/m.b
                case 0x4A: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) != 0; SetFlag(FLAG_C, GetFlag(FLAG_C) & m); break; } // AND1 C,m.b
                case 0x6A: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) == 0; SetFlag(FLAG_C, GetFlag(FLAG_C) & m); break; } // AND1 C,/m.b
                case 0x8A: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) != 0; SetFlag(FLAG_C, GetFlag(FLAG_C) ^ m); break; } // EOR1 C,m.b
                case 0xAA: { var (a, bit) = FetchMemBit(); bool m = (Read(a) & (1 << bit)) != 0; SetFlag(FLAG_C, m); break; } // MOV1 C,m.b
                case 0xCA: { var (a, bit) = FetchMemBit(); byte v = Read(a); v = GetFlag(FLAG_C) ? (byte)(v | (1 << bit)) : (byte)(v & ~(1 << bit)); Write(a, v); break; } // MOV1 m.b,C
                case 0xEA: { var (a, bit) = FetchMemBit(); byte v = (byte)(Read(a) ^ (1 << bit)); Write(a, v); break; } // NOT1 m.b

                // TSET1/TCLR1 !a: testa (Z = A==mem) e liga/desliga os bits de A em mem
                case 0x0E: { int a = AddrAbs(); byte v = Read(a); SetFlag(FLAG_Z, (byte)(A & v) == 0); SetFlag(FLAG_N, (v & 0x80) != 0); Write(a, (byte)(v | A)); break; }
                case 0x4E: { int a = AddrAbs(); byte v = Read(a); SetFlag(FLAG_Z, (byte)(A & v) == 0); SetFlag(FLAG_N, (v & 0x80) != 0); Write(a, (byte)(v & ~A)); break; }

                // Variantes dp,dp e (X),(Y) de ADC/SBC/CMP (mesmo padrão de AND/OR/EOR dp,dp já implementados)
                case 0x89: { int src = AddrDp(); int dest = AddrDp(); byte m = Read(src); byte v = Read(dest); Adc(ref v, m); Write(dest, v); break; } // ADC dp,dp
                case 0xA9: { int src = AddrDp(); int dest = AddrDp(); byte m = Read(src); byte v = Read(dest); Sbc(ref v, m); Write(dest, v); break; } // SBC dp,dp
                case 0x69: { int src = AddrDp(); int dest = AddrDp(); Cmp(Read(dest), Read(src)); break; } // CMP dp,dp
                case 0x98: { byte imm = FetchByte(); int a = AddrDp(); byte v = Read(a); Adc(ref v, imm); Write(a, v); break; } // ADC dp,#imm
                case 0xB8: { byte imm = FetchByte(); int a = AddrDp(); byte v = Read(a); Sbc(ref v, imm); Write(a, v); break; } // SBC dp,#imm
                case 0x19: { int d1 = AddrIndX; int d2 = DpBase + Y; byte v = (byte)(Read(d1) | Read(d2)); Write(d1, v); SetNZ(v); break; } // OR (X),(Y)
                case 0x39: { int d1 = AddrIndX; int d2 = DpBase + Y; byte v = (byte)(Read(d1) & Read(d2)); Write(d1, v); SetNZ(v); break; } // AND (X),(Y)
                case 0x4F: { byte imm = FetchByte(); PushWord(PC); PC = (ushort)(0xFF00 | imm); break; } // PCALL u
                case 0x59: { int d1 = AddrIndX; int d2 = DpBase + Y; byte v = (byte)(Read(d1) ^ Read(d2)); Write(d1, v); SetNZ(v); break; } // EOR (X),(Y)
                case 0xB9: { int d1 = AddrIndX; int d2 = DpBase + Y; byte v1 = Read(d1); byte v2 = Read(d2); Sbc(ref v1, v2); Write(d1, v1); break; } // SBC (X),(Y)

                case 0xBE: // DAS (ajuste decimal pra subtração)
                    if (!GetFlag(FLAG_C) || A > 0x99) { A -= 0x60; SetFlag(FLAG_C, false); }
                    if (!GetFlag(FLAG_H) || (A & 0x0F) > 9) A -= 0x06;
                    SetNZ(A);
                    break;

                case 0x0F: Stopped = true; break; // BRK (raro em driver de som; tratamos como parada)

                case 0xDF: // DAA (ajuste decimal, raramente usado em driver de som)
                    if (GetFlag(FLAG_C) || A > 0x99) { A += 0x60; SetFlag(FLAG_C, true); }
                    if (GetFlag(FLAG_H) || (A & 0x0F) > 9) A += 0x06;
                    SetNZ(A);
                    break;

                default:
                    UnknownOpcode = op;
                    UnknownOpcodeAt = opPC;
                    return false;
            }

            return true;
        }

        private (int addr, int bit) FetchMemBit()
        {
            ushort w = FetchWord();
            return (w & 0x1FFF, (w >> 13) & 7);
        }

        private void Branch(bool cond)
        {
            sbyte off = (sbyte)FetchByte();
            if (cond) PC = (ushort)(PC + off);
        }

        private void Adc(ref byte reg, byte m)
        {
            int c = GetFlag(FLAG_C) ? 1 : 0;
            int result = reg + m + c;
            SetFlag(FLAG_H, ((reg & 0xF) + (m & 0xF) + c) > 0xF);
            SetFlag(FLAG_V, (~(reg ^ m) & (reg ^ result) & 0x80) != 0);
            SetFlag(FLAG_C, result > 0xFF);
            reg = (byte)result;
            SetNZ(reg);
        }

        private void Sbc(ref byte reg, byte m)
        {
            Adc(ref reg, (byte)~m);
        }

        private void Cmp(byte reg, byte m)
        {
            int result = reg - m;
            SetFlag(FLAG_C, result >= 0);
            SetNZ((byte)result);
        }

        public string DumpRegisters() =>
            $"PC={PC:X4} A={A:X2} X={X:X2} Y={Y:X2} SP={SP:X2} PSW={PSW:X2}";
    }
}
