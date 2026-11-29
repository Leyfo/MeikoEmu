using System;

namespace MeikoEmu
{
    public class Bus
    {
        private readonly Rom _rom;
        public readonly Ppu Ppu;
        public readonly Joypad Pad1 = new();
        public readonly Joypad Pad2 = new();

        private readonly byte[] _wram = new byte[0x20000]; // 128 KB
        private readonly byte[] _sram = new byte[0x8000];  // 32 KB de save (SRAM), começa zerada de propósito
        private readonly byte[] _apuPorts = new byte[4];   // stub (eco)
        private bool _apuTransferStarted; // vira true quando a CPU escreve o byte de comando 0xCC na porta 0
        private long _apuSpinReads; // heurística: leituras consecutivas das portas da APU sem escrita no meio
        private readonly byte[] _dmaRegs = new byte[8 * 0x10]; // 8 canais x 16 bytes cada (0x4300-0x437F)

        private byte _nmitimen;  // 0x4200
        private bool _nmiOccurredFlag;
        private ushort _joy1, _joy2;

        private byte _wrmpyA, _wrmpyB;
        private ushort _rdmpy;
        private ushort _wrdiv;
        private byte _wrdivB;
        private ushort _rddiv;

        public long TotalReads { get; private set; }
        public long TotalWrites { get; private set; }

        public Bus(Rom rom)
        {
            _rom = rom;
            Ppu = new Ppu();
        }

        public byte ReadByte(int bank, int addr)
        {
            TotalReads++;
            bank &= 0xFF;
            addr &= 0xFFFF;

            if (bank == 0x7E || bank == 0x7F)
                return _wram[(bank - 0x7E) * 0x10000 + addr];

            int lowBank = bank & 0x7F;

            if (lowBank >= 0x70 && lowBank <= 0x7D)
            {
                return _sram[addr % _sram.Length];
            }

            if (lowBank <= 0x3F)
            {
                if (addr <= 0x1FFF) return _wram[addr];
                if (addr >= 0x6000 && addr <= 0x7FFF) return _sram[(addr - 0x6000) % _sram.Length];

                if (addr >= 0x2140 && addr <= 0x2143)
                {
                    if (!_apuTransferStarted)
                    {
                        if (addr == 0x2140) return 0xAA;
                        if (addr == 0x2141) return 0xBB;
                    }

                    _apuSpinReads++;
                    if (_apuSpinReads > 3000)
                    {
                        _apuTransferStarted = false;
                        _apuSpinReads = 0;
                    }

                    return _apuPorts[addr - 0x2140];
                }

                if (addr == 0x4210) // RDNMI
                {
                    byte v = (byte)((_nmiOccurredFlag ? 0x80 : 0x00) | 0x02); // bit1 = versão da CPU (fixo)
                    _nmiOccurredFlag = false;
                    return v;
                }
                if (addr == 0x4211) return 0x00; // TIMEUP (IRQ por H/V timer - não implementado)
                if (addr == 0x4212) return 0x00; // HVBJOY: simplificação, sempre reporta "fora do vblank/hblank"
                if (addr == 0x4214) return (byte)(_rddiv & 0xFF);
                if (addr == 0x4215) return (byte)(_rddiv >> 8);
                if (addr == 0x4216) return (byte)(_rdmpy & 0xFF);
                if (addr == 0x4217) return (byte)(_rdmpy >> 8);
                if (addr == 0x4218) return (byte)(_joy1 & 0xFF);
                if (addr == 0x4219) return (byte)(_joy1 >> 8);
                if (addr == 0x421A) return (byte)(_joy2 & 0xFF);
                if (addr == 0x421B) return (byte)(_joy2 >> 8);

                if (addr >= 0x4300 && addr <= 0x437F) return _dmaRegs[addr - 0x4300];

                if (addr >= 0x8000) return ReadRom(lowBank, addr);
                return 0x00;
            }

            return ReadRom(lowBank, addr);
        }

        private byte ReadRom(int lowBank, int addr)
        {
            if (_rom.Mode == MapMode.LoROM)
            {
                int romOffset = lowBank * 0x8000 + (addr & 0x7FFF);
                return romOffset < _rom.Data.Length ? _rom.Data[romOffset] : (byte)0x00;
            }
            else
            {
                int romOffset = (lowBank * 0x10000 + addr) & (_rom.Data.Length - 1);
                return romOffset < _rom.Data.Length ? _rom.Data[romOffset] : (byte)0x00;
            }
        }

        public void WriteByte(int bank, int addr, byte value)
        {
            TotalWrites++;
            bank &= 0xFF;
            addr &= 0xFFFF;

            if (bank == 0x7E || bank == 0x7F)
            {
                _wram[(bank - 0x7E) * 0x10000 + addr] = value;
                return;
            }

            int lowBank = bank & 0x7F;

            if (lowBank >= 0x70 && lowBank <= 0x7D)
            {
                _sram[addr % _sram.Length] = value;
                return;
            }

            if (lowBank > 0x3F) return; // escrita em ROM pura, ignorada

            if (addr <= 0x1FFF) { _wram[addr] = value; return; }
            if (addr >= 0x6000 && addr <= 0x7FFF) { _sram[(addr - 0x6000) % _sram.Length] = value; return; }

            if (addr >= 0x2100 && addr <= 0x213F) { Ppu.WriteRegister(addr - 0x2100, value); return; }
            if (addr >= 0x2140 && addr <= 0x2143)
            {
                _apuPorts[addr - 0x2140] = value;
                if (addr == 0x2140 && value == 0xCC) _apuTransferStarted = true;
                _apuSpinReads = 0; // qualquer escrita conta como "progresso", zera o vigia
                return;
            }

            if (addr == 0x4200) { _nmitimen = value; return; }
            if (addr == 0x4202) { _wrmpyA = value; return; }
            if (addr == 0x4203) { _wrmpyB = value; _rdmpy = (ushort)(_wrmpyA * _wrmpyB); return; } // multiplicação 8x8
            if (addr == 0x4204) { _wrdiv = (ushort)((_wrdiv & 0xFF00) | value); return; }
            if (addr == 0x4205) { _wrdiv = (ushort)((value << 8) | (_wrdiv & 0xFF)); return; }
            if (addr == 0x4206)
            {
                _wrdivB = value;
                if (value == 0) { _rddiv = 0xFFFF; _rdmpy = _wrdiv; }
                else { _rddiv = (ushort)(_wrdiv / value); _rdmpy = (ushort)(_wrdiv % value); }
                return;
            }

            if (addr >= 0x4300 && addr <= 0x437F) { _dmaRegs[addr - 0x4300] = value; return; }
            if (addr == 0x420B) { RunGeneralDma(value); return; } // MDMAEN
            if (addr == 0x420C) { /* HDMAEN - não implementado */ return; }

        }

        private void RunGeneralDma(byte channelMask)
        {
            for (int ch = 0; ch < 8; ch++)
            {
                if (((channelMask >> ch) & 1) == 0) continue;
                int b = ch * 0x10;
                byte dmap = _dmaRegs[b + 0];
                byte bbad = _dmaRegs[b + 1];
                int aAddrLow = _dmaRegs[b + 2] | (_dmaRegs[b + 3] << 8);
                byte aBank = _dmaRegs[b + 4];
                int size = _dmaRegs[b + 5] | (_dmaRegs[b + 6] << 8);
                if (size == 0) size = 0x10000;

                bool aToB = (dmap & 0x80) == 0; // 0 = CPU->PPU (o caso comum pra carregar gráficos)
                int step = ((dmap & 0x10) != 0) ? -1 : (((dmap & 0x08) != 0) ? 0 : 1); // fixed / decremento / incremento
                int pattern = dmap & 0x07;
                int[] regOffsets = pattern switch
                {
                    0 => new[] { 0 },
                    1 => new[] { 0, 1 },
                    2 => new[] { 0, 0 },
                    3 => new[] { 0, 0, 1, 1 },
                    4 => new[] { 0, 1, 2, 3 },
                    _ => new[] { 0 },
                };

                int srcAddr = aAddrLow;
                for (int i = 0; i < size; i++)
                {
                    int regOff = regOffsets[i % regOffsets.Length];
                    int bAddr = 0x2100 + bbad + regOff;

                    if (aToB)
                    {
                        byte v = ReadByte(aBank, srcAddr);
                        WriteByte(0x00, bAddr, v);
                    }
                    else
                    {
                        byte v = ReadByte(0x00, bAddr);
                        WriteByte(aBank, srcAddr, v);
                    }

                    srcAddr = (srcAddr + step) & 0xFFFF;
                }

                _dmaRegs[b + 2] = (byte)(srcAddr & 0xFF);
                _dmaRegs[b + 3] = (byte)(srcAddr >> 8);
                _dmaRegs[b + 5] = 0;
                _dmaRegs[b + 6] = 0;
            }
        }

        public bool OnVBlankStart()
        {
            _nmiOccurredFlag = true;
            if ((_nmitimen & 0x01) != 0) // auto-joypad read habilitada
            {
                _joy1 = Pad1.ToRegisterValue();
                _joy2 = Pad2.ToRegisterValue();
            }
            return (_nmitimen & 0x80) != 0; // retorna se NMI está habilitada
        }

        public ushort ReadWord(int bank, int addr)
        {
            byte lo = ReadByte(bank, addr);
            byte hi = ReadByte(bank, addr + 1);
            return (ushort)(lo | (hi << 8));
        }
    }
}
