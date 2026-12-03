using System;
using System.IO;

namespace MeikoEmu
{
    /// <summary>
    /// Barramento de memória v2. Além do mapeamento de ROM/WRAM da v1, agora
    /// liga de verdade os registradores de PPU (0x2100-0x213F) a uma PPU real,
    /// implementa DMA geral (0x4300-0x437F + gatilho em 0x420B), multiplicação
    /// e divisão por hardware (0x4202-0x4206/0x4214-0x4217), e um "stub" de APU
    /// (0x2140-0x2143) que apenas ecoa os valores escritos — o suficiente para
    /// destravar o protocolo de handshake de boot do driver de som em muitos
    /// jogos, mas SEM emular som de verdade.
    /// </summary>
    public class Bus
    {
        private readonly Rom _rom;
        public readonly Ppu Ppu;
        public readonly Joypad Pad1 = new();
        public readonly Joypad Pad2 = new();

        private readonly byte[] _wram = new byte[0x20000]; // 128 KB
        private readonly byte[] _sram = new byte[0x8000];  // 32 KB de save (SRAM), começa zerada de propósito
        public readonly Apu Apu = new();

        // --- Upload do driver de som pro APU (emulação de alto nível do
        // protocolo do IPL) ---
        // Descobrimos (gravando as escritas de verdade feitas pela ROM) que
        // o protocolo sempre segue este padrão: a CPU escreve um novo
        // endereço de destino nas portas 2+3, manda qualquer valor na porta
        // 0 como "gatilho de início de bloco", e depois manda os bytes de
        // dados em pares (dado na porta 1, um índice sequencial 0,1,2,...
        // na porta 0) até começar outro bloco (nova escrita em 2+3). A
        // gente usa esse padrão em vez de tentar adivinhar o valor exato de
        // "gatilho" (que muda a cada bloco e não documentamos por completo).
        private bool _apuAddrJustSet;
        private int _apuPendingAddr;
        private byte _apuPendingData;
        private int _apuWritePtr;
        private int? _apuFirstBlockAddr;
        private bool _apuBootComplete;
        private int _apuIdleFrames;
        private bool _apuFakeReadyMode; // uma vez disparado, mantém AA/BB firme nas DUAS portas até a próxima escrita
        public bool ApuBootComplete => _apuBootComplete;
        public byte DebugNmitimen => _nmitimen;
        public int DebugApuWritePtr => _apuWritePtr;
        public int? DebugApuFirstBlock => _apuFirstBlockAddr;
        public bool DebugApuAddrJustSet => _apuAddrJustSet;

        public static bool ApuPortLogEnabled = false;
        public static readonly System.Collections.Generic.List<string> ApuPortLog = new();
        public static readonly System.Collections.Generic.List<string> DspLog = new();
        private readonly byte[] _dmaRegs = new byte[8 * 0x10]; // 8 canais x 16 bytes cada (0x4300-0x437F)

        private byte _nmitimen;  // 0x4200
        private long _hvbjoyReadCounter;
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

            // O chip de som real (SPC700) sinaliza "pronto" escrevendo
            // 0xAA/0xBB nas portas 0/1 logo após seu próprio boot. Muitos
            // jogos (incluindo SMW) ficam presos num loop esperando por
            // exatamente esses valores antes de prosseguir. Como não há
            // APU de verdade aqui, simulamos só esse sinal inicial; depois
            // disso o "eco" genérico (ler de volta o que a CPU escreveu)
            // já é suficiente pra destravar o resto do protocolo de upload
            // do driver de som.
        }

        public byte ReadByte(int bank, int addr)
        {
            TotalReads++;
            bank &= 0xFF;
            addr &= 0xFFFF;

            if (bank == 0x7E || bank == 0x7F)
                return _wram[(bank - 0x7E) * 0x10000 + addr];

            int lowBank = bank & 0x7F;

            // SRAM (memória de save com bateria). Antes isso não existia
            // como área própria, e qualquer leitura nesses endereços caía
            // sem querer em bytes da própria ROM — o jogo então calculava
            // um checksum de save "válido" por coincidência e carregava um
            // save fantasma (frequentemente apontando pra uma sala/posição
            // qualquer, como uma sala bônus, em vez de mostrar o mapa do
            // mundo do zero). Com uma SRAM de verdade, zerada, o checksum
            // de save dá inválido e o jogo deve iniciar um arquivo novo.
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
                    int port = addr - 0x2140;
                    if (ApuPortLogEnabled && !_apuBootComplete && ApuPortLog.Count < 20000)
                        ApuPortLog.Add($"R port{port}={Apu.ReadFromMainCpu(port):X2} (firstBlockNull={_apuFirstBlockAddr == null})");
                    // Antes do upload começar de verdade, o chip de som real
                    // sinaliza "pronto" com 0xAA/0xBB nas portas 0/1, de
                    // forma assíncrona (o SPC700 real faz isso sozinho, sem
                    // depender da CPU principal). Simulamos esse sinal
                    // inicial; uma vez que o upload começa, as portas
                    // refletem o eco de verdade vindo do Apu.
                    if (!_apuBootComplete && _apuFirstBlockAddr == null)
                    {
                        if (port == 0) return 0xAA;
                        if (port == 1) return 0xBB;
                    }

                    // Rede de segurança: o jogo real às vezes pede essa
                    // mesma confirmação de "pronto" de novo mais tarde (por
                    // exemplo, antes de carregar uma música nova), e nosso
                    // SPC700 pode estar ocupado fazendo outra coisa nesse
                    // momento em vez de reafirmar o sinal sozinho. Se a CPU
                    // ficar martelando essas portas por tempo demais sem
                    // nenhuma escrita no meio, passamos a devolver AA/BB
                    // firme nas duas portas (não só numa de cada vez) até
                    // a CPU escrever algo de novo — senão a comparação de
                    // 16 bits (que lê as duas portas em sequência) nunca
                    // bate as duas ao mesmo tempo.
                    if (_apuFakeReadyMode && (port == 0 || port == 1))
                        return port == 0 ? (byte)0xAA : (byte)0xBB;
                    return Apu.ReadFromMainCpu(port);
                }

                if (addr == 0x4210) // RDNMI
                {
                    byte v = (byte)((_nmiOccurredFlag ? 0x80 : 0x00) | 0x02); // bit1 = versão da CPU (fixo)
                    _nmiOccurredFlag = false;
                    return v;
                }
                if (addr == 0x4211) return 0x00; // TIMEUP (IRQ por H/V timer - não implementado)
                if (addr == 0x4212)
                {
                    // HVBJOY: bit7=V-Blank, bit6=H-Blank, bit0=leitura automática
                    // de joypad em andamento. Sem um contador de scanline real,
                    // não dá pra saber a posição exata do "feixe" — mas vários
                    // jogos (como a Super Metroid) ficam presos num loop
                    // esperando esse valor MUDAR de 0 pra 1 (ou vice-versa) ao
                    // inicializar. Um valor sempre fixo trava esses jogos pra
                    // sempre. Em vez disso, alternamos os bits periodicamente
                    // a cada leitura, garantindo que qualquer loop de espera
                    // "até mudar" sempre progride.
                    _hvbjoyReadCounter++;
                    bool vblank = (_hvbjoyReadCounter / 400) % 2 == 0;
                    bool hblank = (_hvbjoyReadCounter / 40) % 2 == 0;
                    return (byte)((vblank ? 0x80 : 0) | (hblank ? 0x40 : 0));
                }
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
                if (ApuPortLogEnabled && !_apuBootComplete && ApuPortLog.Count < 20000)
                    ApuPortLog.Add($"W port{addr - 0x2140}={value:X2}");

                int port = addr - 0x2140;
                _apuIdleFrames = 0; // qualquer escrita conta como atividade
                // (o "modo de sinal forçado" só é desligado no próximo tick
                // de frame — ver TickApuUploadWatchdog — pra não cortar o
                // próprio ciclo de escritas que está respondendo a ele)

                // Captura bytes tanto durante o upload inicial quanto em
                // qualquer upload posterior que a gente tenha "destravado"
                // oferecendo o sinal AA/BB de novo (ver TickApuUploadWatchdog).
                if (!_apuBootComplete || _apuFakeReadyMode)
                {
                    switch (port)
                    {
                        case 2: _apuPendingAddr = (_apuPendingAddr & 0xFF00) | value; break;
                        case 3: _apuPendingAddr = (_apuPendingAddr & 0x00FF) | (value << 8); _apuAddrJustSet = true; break;
                        case 0:
                            // A porta 0 só serve de "gatilho de bloco novo"
                            // (consumido junto com as portas 2+3) — fora
                            // isso, os valores que a CPU manda aqui (um
                            // índice sequencial 0,1,2,...) são só um aperto
                            // de mão e não carregam dado nenhum.
                            if (_apuAddrJustSet)
                            {
                                if (ApuPortLogEnabled)
                                    ApuPortLog.Add($"BLOCO fim={_apuWritePtr:X4} inicio_novo={_apuPendingAddr:X4}");
                                _apuWritePtr = _apuPendingAddr;
                                _apuFirstBlockAddr ??= _apuPendingAddr;
                                _apuAddrJustSet = false;
                            }
                            break;
                        case 1:
                            // O dado de verdade chega AQUI, depois do índice
                            // da porta 0 — é essa escrita que de fato grava
                            // o byte na ARAM, não a da porta 0.
                            if (!_apuAddrJustSet && _apuFirstBlockAddr != null)
                            {
                                Apu.Aram[_apuWritePtr & 0xFFFF] = value;
                                _apuWritePtr++;
                            }
                            break;
                    }
                }

                if (ApuPortLogEnabled && _apuBootComplete && DspLog.Count < 20000)
                    DspLog.Add($"POS-BOOT W port{port}={value:X2}");

                Apu.WriteFromMainCpu(port, value);
                // Sempre ecoa de volta o que a CPU principal escreveu. Isso
                // garante que qualquer padrão "escrevo X, espero ler X de
                // volta" sempre resolve na hora — mesmo que o driver de som
                // real, rodando por conta própria, quisesse responder outra
                // coisa. É uma simplificação deliberada: preferimos nunca
                // travar o jogo por causa de um protocolo de áudio que não
                // reproduzimos 100% fielmente.
                Apu.SimulateApuAck(port, value);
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

            // demais registradores (joypad serial 4016/4017, etc.) são ignorados neste núcleo simplificado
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

        /// <summary>
        /// Chamado uma vez por frame. Se o upload do driver de som ficar
        /// "quieto" (sem nenhuma escrita nas portas) por um tempo, considera
        /// que a CPU principal terminou de mandar os dados e que já é hora
        /// de começar a rodar o SPC700 de verdade a partir do primeiro
        /// endereço que recebeu dados (convenção comum: o driver de som
        /// começa logo no início do bloco carregado primeiro).
        /// Devolve o endereço de entrada na primeira vez que detecta isso
        /// (pra quem chamou poder inicializar o PC do SpcCpu), ou null.
        /// </summary>
        public ushort? TickApuUploadWatchdog()
        {
            // Se houve escrita(s) desde o último tick (idleFrames foi
            // resetado pra 0), a CPU já respondeu ao sinal forçado — agora
            // sim podemos desligá-lo. Fazer essa checagem só aqui (uma vez
            // por frame) em vez de dentro do próprio manipulador de escrita
            // evita desligar o modo forçado no meio das escritas que
            // estão respondendo a ele.
            if (_apuIdleFrames == 0 && _apuFakeReadyMode) _apuFakeReadyMode = false;

            _apuIdleFrames++;

            // Rede de segurança (checada por FRAME, não por leitura — bem
            // mais robusta contra falsos positivos durante uma transferência
            // legítima, que pode envolver muitas leituras rápidas): se as
            // portas ficarem mudas por tempo demais, mesmo depois do boot
            // já ter completado (o jogo real às vezes pede essa confirmação
            // de novo antes de carregar outra música), voltamos a oferecer
            // o sinal de "pronto".
            if (_apuIdleFrames >= 90) _apuFakeReadyMode = true;

            if (_apuBootComplete || _apuFirstBlockAddr == null) return null;
            if (_apuIdleFrames < 30) return null; // ~0.5s sem nenhuma escrita nas portas
            _apuBootComplete = true;
            return (ushort)_apuFirstBlockAddr.Value;
        }

        /// <summary>Chamado uma vez por frame pelo laço principal, no início do V-Blank.</summary>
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

        public void SaveState(BinaryWriter w)
        {
            w.Write(_wram); w.Write(_sram);
            w.Write(Apu.Aram);
            w.Write(_apuAddrJustSet); w.Write(_apuPendingAddr); w.Write(_apuPendingData);
            w.Write(_apuWritePtr); w.Write(_apuFirstBlockAddr.HasValue);
            if (_apuFirstBlockAddr.HasValue) w.Write(_apuFirstBlockAddr.Value);
            w.Write(_apuBootComplete); w.Write(_apuIdleFrames);
            w.Write(_dmaRegs);
            w.Write(_nmitimen); w.Write(_nmiOccurredFlag); w.Write(_joy1); w.Write(_joy2);
            w.Write(_wrmpyA); w.Write(_wrmpyB); w.Write(_rdmpy);
            w.Write(_wrdiv); w.Write(_wrdivB); w.Write(_rddiv);
            Ppu.SaveState(w);
        }

        public void LoadState(BinaryReader r)
        {
            Array.Copy(r.ReadBytes(_wram.Length), _wram, _wram.Length);
            Array.Copy(r.ReadBytes(_sram.Length), _sram, _sram.Length);
            Array.Copy(r.ReadBytes(Apu.Aram.Length), Apu.Aram, Apu.Aram.Length);
            _apuAddrJustSet = r.ReadBoolean(); _apuPendingAddr = r.ReadInt32(); _apuPendingData = r.ReadByte();
            _apuWritePtr = r.ReadInt32();
            bool hasFirst = r.ReadBoolean();
            _apuFirstBlockAddr = hasFirst ? r.ReadInt32() : null;
            _apuBootComplete = r.ReadBoolean(); _apuIdleFrames = r.ReadInt32();
            Array.Copy(r.ReadBytes(_dmaRegs.Length), _dmaRegs, _dmaRegs.Length);
            _nmitimen = r.ReadByte(); _nmiOccurredFlag = r.ReadBoolean(); _joy1 = r.ReadUInt16(); _joy2 = r.ReadUInt16();
            _wrmpyA = r.ReadByte(); _wrmpyB = r.ReadByte(); _rdmpy = r.ReadUInt16();
            _wrdiv = r.ReadUInt16(); _wrdivB = r.ReadByte(); _rddiv = r.ReadUInt16();
            Ppu.LoadState(r);
        }

        /// <summary>Cópia da SRAM atual (pra salvar em disco).</summary>
        public byte[] GetSramSnapshot() => (byte[])_sram.Clone();

        /// <summary>Restaura a SRAM a partir de um save carregado do disco.</summary>
        public void LoadSram(byte[] data)
        {
            int n = Math.Min(data.Length, _sram.Length);
            Array.Copy(data, _sram, n);
        }

        public ushort ReadWord(int bank, int addr)
        {
            byte lo = ReadByte(bank, addr);
            byte hi = ReadByte(bank, addr + 1);
            return (ushort)(lo | (hi << 8));
        }
    }
}
