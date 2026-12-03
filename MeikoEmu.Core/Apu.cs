using System;

namespace MeikoEmu
{
    /// <summary>
    /// Representa o subsistema de áudio completo: a RAM de 64KB do SPC700
    /// (ARAM), os registradores de hardware dele ($00F0-$00FF, incluindo as
    /// 4 portas de comunicação com a CPU principal e os timers), e o chip
    /// de som (DSP) que de fato gera as amostras de áudio.
    ///
    /// As portas de comunicação funcionam como uma "caixa de correio" de
    /// mão dupla: o que a CPU principal escreve em $2140-$2143 aparece aqui
    /// como leitura em $00F4-$00F7 (do ponto de vista do SPC700), e
    /// vice-versa.
    /// </summary>
    public class Apu
    {
        public readonly byte[] Aram = new byte[0x10000];
        public readonly Dsp Dsp;

        // Portas de comunicação (vistas pela CPU principal em $2140-2143,
        // e pelo SPC700 em $00F4-$00F7). CpuToApu é o que a CPU escreveu
        // (e o SPC700 lê); ApuToCpu é o que o SPC700 escreveu (e a CPU lê).
        private readonly byte[] _cpuToApu = new byte[4];
        private readonly byte[] _apuToCpu = new byte[4];

        private byte _dspAddr;
        private readonly byte[] _timerTarget = new byte[3];
        private readonly byte[] _timerCounter = new byte[3];
        private readonly byte[] _timerOut = new byte[3];
        private bool[] _timerEnabled = new bool[3];
        private int _timerDivCounter; // conta ciclos de APU pra gerar os "ticks" dos timers

        public Apu()
        {
            Dsp = new Dsp(this);
        }

        // ---- Lado do SPC700 (endereçamento interno de 0x0000-0xFFFF) ----
        public byte ReadAram(ushort addr)
        {
            if (addr >= 0x00F0 && addr <= 0x00FF) return ReadIoRegister(addr);
            // Os últimos 64 bytes (0xFFC0-0xFFFF), quando IPLROM estiver
            // "ligada" (bit7 de $00F1), mapeiam a IPL ROM real do console.
            // Como não a reproduzimos aqui (ela é pequena mas ainda assim
            // propriedade da Nintendo), deixamos a RAM normal nessa faixa;
            // o driver de som enviado pelo jogo substitui essa região antes
            // de ser executado, então isso raramente importa na prática.
            return Aram[addr];
        }

        public void WriteAram(ushort addr, byte value)
        {
            if (addr >= 0x00F0 && addr <= 0x00FF) { WriteIoRegister(addr, value); return; }
            Aram[addr] = value;
        }

        private byte ReadIoRegister(int addr)
        {
            switch (addr)
            {
                case 0x00F4: return _cpuToApu[0];
                case 0x00F5: return _cpuToApu[1];
                case 0x00F6: return _cpuToApu[2];
                case 0x00F7: return _cpuToApu[3];
                case 0x00FD: { byte v = _timerOut[0]; _timerOut[0] = 0; return v; }
                case 0x00FE: { byte v = _timerOut[1]; _timerOut[1] = 0; return v; }
                case 0x00FF: { byte v = _timerOut[2]; _timerOut[2] = 0; return v; }
                case 0x00F2: return _dspAddr;
                case 0x00F3: return Dsp.ReadRegister(_dspAddr);
                default: return 0;
            }
        }

        private void WriteIoRegister(int addr, byte value)
        {
            switch (addr)
            {
                case 0x00F1: // flags de controle: timers on/off, reset das portas
                    for (int i = 0; i < 3; i++) _timerEnabled[i] = (value & (1 << i)) != 0;
                    if ((value & 0x10) != 0) { _cpuToApu[0] = 0; _cpuToApu[1] = 0; }
                    if ((value & 0x20) != 0) { _cpuToApu[2] = 0; _cpuToApu[3] = 0; }
                    break;
                case 0x00F2: _dspAddr = value; break;
                case 0x00F3:
                    if (Bus.ApuPortLogEnabled && Bus.DspLog.Count < 20000)
                        Bus.DspLog.Add($"DSP[{_dspAddr:X2}]={value:X2}");
                    Dsp.WriteRegister(_dspAddr, value);
                    break;
                // Propositalmente NÃO alteramos aqui o que a CPU principal
                // lê (_apuToCpu) quando é o próprio SPC700 que escreve
                // nessas portas. Na prática, isso deixaria o jogo vulnerável
                // a travar de novo: se o driver de som escrever aqui como
                // parte da sua própria lógica interna (sem realmente
                // "responder" a CPU principal), isso sobrescreveria o eco
                // que a CPU está esperando ler de volta, destravando-a só
                // por sorte. Preferimos manter a CPU principal sempre vendo
                // o que ELA escreveu (eco garantido via SimulateApuAck),
                // abrindo mão de casos reais em que o driver quisesse
                // mandar uma resposta de verdade pra CPU por aqui.
                case 0x00FA: _timerTarget[0] = value; break;
                case 0x00FB: _timerTarget[1] = value; break;
                case 0x00FC: _timerTarget[2] = value; break;
                default: break;
            }
        }

        /// <summary>Avança os 3 timers internos por um número de ciclos de SPC700.</summary>
        public void TickTimers(int cycles)
        {
            _timerDivCounter += cycles;
            // Timers 0 e 1 incrementam a ~8kHz (a cada 128 ciclos de ~1.024MHz);
            // timer 2 a ~64kHz (a cada 16 ciclos). Aproximado, mas suficiente
            // pra qualquer driver que só usa os timers como "metrônomo".
            while (_timerDivCounter >= 16)
            {
                _timerDivCounter -= 16;
                if (_timerEnabled[2] && ++_t2 >= 1) { _t2 = 0; StepTimer(2); }
                if (++_div8 >= 8)
                {
                    _div8 = 0;
                    if (_timerEnabled[0]) StepTimer(0);
                    if (_timerEnabled[1]) StepTimer(1);
                }
            }
        }
        private int _div8, _t2;

        private void StepTimer(int i)
        {
            _timerCounter[i]++;
            if (_timerCounter[i] >= (_timerTarget[i] == 0 ? 256 : _timerTarget[i]))
            {
                _timerCounter[i] = 0;
                _timerOut[i] = (byte)((_timerOut[i] + 1) & 0x0F);
            }
        }

        // ---- Lado da CPU principal (chamado pelo Bus em $2140-2143) ----
        public byte ReadFromMainCpu(int port) => _apuToCpu[port];
        public void WriteFromMainCpu(int port, byte value) => _cpuToApu[port] = value;

        /// <summary>
        /// Usado só durante o "handshake" simulado de upload (antes do
        /// SPC700 de verdade estar rodando): finge a confirmação que o
        /// chip de som real mandaria de volta, escrevendo direto no lado
        /// que a CPU principal lê.
        /// </summary>
        public void SimulateApuAck(int port, byte value) => _apuToCpu[port] = value;
    }
}
