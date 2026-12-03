using System;

namespace MeikoEmu
{
    /// <summary>
    /// O chip de som (DSP) do SNES: 8 "vozes" (canais) que tocam amostras
    /// comprimidas no formato BRR (Bit Rate Reduction, um ADPCM específico
    /// da Nintendo) guardadas na ARAM, cada uma com seu próprio volume,
    /// afinação (pitch) e envelope de volume (ADSR/GAIN).
    ///
    /// Simplificações assumidas (documentadas):
    ///  - Sem eco (echo buffer) nem filtro FIR de eco.
    ///  - Envelope ADSR simplificado: ataque é instantâneo, "release" é uma
    ///    rampa linear curta em vez da curva exponencial real. Modo GAIN
    ///    direto é tratado como volume fixo.
    ///  - Sem modulação de pitch entre vozes (PMON) nem ruído (noise/NON).
    /// Essas simplificações significam que a música toca com as notas e o
    /// ritmo certos, mas o "timbre" exato de alguns efeitos pode soar um
    /// pouco diferente do hardware real.
    /// </summary>
    public class Dsp
    {
        private readonly Apu _apu;
        private readonly byte[] _regs = new byte[128];

        private const int SampleRate = 32000;

        private class Voice
        {
            public int BrrAddr;      // endereço atual do bloco BRR na ARAM
            public int LoopAddr;
            public int NibblePos;    // 0-15: qual amostra decodificada do bloco atual
            public short[] Decoded = new short[16];
            public int Prev1, Prev2;
            public double PitchCounter;
            public bool Active;
            public bool Looped;
            public double Envelope;   // 0.0 - 1.0
            public bool Releasing;
            public bool BlockEndFlag;
        }

        private readonly Voice[] _voices = new Voice[8];

        public Dsp(Apu apu)
        {
            _apu = apu;
            for (int i = 0; i < 8; i++) _voices[i] = new Voice();
        }

        public byte ReadRegister(byte addr)
        {
            addr &= 0x7F;
            int voice = addr >> 4;
            int reg = addr & 0x0F;
            if (reg == 0x08) return (byte)(_voices[voice].Envelope * 127); // ENVX aproximado
            if (reg == 0x09) return (byte)(_lastOut[voice] >> 8);          // OUTX aproximado
            if (addr == 0x7C) { byte v = _endx; _endx = 0; return v; }     // ENDX (lê e limpa, aproximação)
            return _regs[addr];
        }
        private readonly int[] _lastOut = new int[8];
        private byte _endx;

        public void WriteRegister(byte addr, byte value)
        {
            addr &= 0x7F;
            _regs[addr] = value;

            if (addr == 0x4C) // KON: liga as vozes marcadas nos bits
            {
                for (int v = 0; v < 8; v++)
                {
                    if ((value & (1 << v)) != 0) KeyOn(v);
                }
            }
            else if (addr == 0x5C) // KOFF: inicia o "release"
            {
                for (int v = 0; v < 8; v++)
                {
                    if ((value & (1 << v)) != 0) _voices[v].Releasing = true;
                }
            }
        }

        private void KeyOn(int v)
        {
            var voice = _voices[v];
            byte srcn = _regs[v * 0x10 + 0x04];
            int dirBase = _regs[0x5D] << 8;
            int entry = dirBase + srcn * 4;
            int startAddr = _apu.Aram[entry & 0xFFFF] | (_apu.Aram[(entry + 1) & 0xFFFF] << 8);
            int loopAddr = _apu.Aram[(entry + 2) & 0xFFFF] | (_apu.Aram[(entry + 3) & 0xFFFF] << 8);

            voice.BrrAddr = startAddr;
            voice.LoopAddr = loopAddr;
            voice.NibblePos = 16; // força decodificar o primeiro bloco já na próxima amostra
            voice.Prev1 = 0;
            voice.Prev2 = 0;
            voice.PitchCounter = 0;
            voice.Active = true;
            voice.Releasing = false;
            voice.Envelope = 1.0;
            voice.BlockEndFlag = false;
        }

        private void DecodeNextBlock(Voice voice, int v)
        {
            byte header = _apu.Aram[voice.BrrAddr & 0xFFFF];
            int shift = (header >> 4) & 0x0F;
            int filter = (header >> 2) & 0x03;
            bool loopFlag = (header & 0x02) != 0;
            bool endFlag = (header & 0x01) != 0;

            for (int i = 0; i < 8; i++)
            {
                byte dataByte = _apu.Aram[(voice.BrrAddr + 1 + i) & 0xFFFF];
                DecodeNibble(voice, (dataByte >> 4) & 0x0F, shift, filter, i * 2);
                DecodeNibble(voice, dataByte & 0x0F, shift, filter, i * 2 + 1);
            }

            voice.NibblePos = 0;

            if (endFlag)
            {
                _endx |= (byte)(1 << v);
                if (loopFlag)
                {
                    voice.BrrAddr = voice.LoopAddr;
                }
                else
                {
                    voice.Active = false;
                    voice.BrrAddr = voice.LoopAddr; // próxima vez que religar, recomeça do endereço de loop por segurança
                }
            }
            else
            {
                voice.BrrAddr += 9;
            }
        }

        private static void DecodeNibble(Voice voice, int nibble, int shift, int filter, int outIdx)
        {
            int s = nibble >= 8 ? nibble - 16 : nibble; // sinaliza 4 bits
            int sample = shift <= 12 ? (s << shift) >> 1 : (s < 0 ? -2048 : 0);

            int p1 = voice.Prev1, p2 = voice.Prev2;
            switch (filter)
            {
                case 1: sample += (p1 * 15) >> 4; break;
                case 2: sample += (p1 * 61) >> 5; sample -= (p2 * 15) >> 4; break;
                case 3: sample += (p1 * 115) >> 6; sample -= (p2 * 13) >> 4; break;
            }

            if (sample > 32767) sample = 32767;
            if (sample < -32768) sample = -32768;

            voice.Decoded[outIdx] = (short)sample;
            voice.Prev2 = voice.Prev1;
            voice.Prev1 = sample;
        }

        /// <summary>Gera `count` pares de amostras estéreo (32kHz, 16-bit) e
        /// escreve em outBuffer (intercalado L,R,L,R,...).</summary>
        public void GenerateSamples(int count, short[] outBuffer)
        {
            byte mvoll = _regs[0x0C], mvolr = _regs[0x1C];

            for (int i = 0; i < count; i++)
            {
                int mixL = 0, mixR = 0;

                for (int v = 0; v < 8; v++)
                {
                    var voice = _voices[v];
                    if (!voice.Active) continue;

                    if (voice.NibblePos >= 16) DecodeNextBlock(voice, v);
                    if (!voice.Active && voice.NibblePos >= 16) continue;

                    int pos = Math.Min(voice.NibblePos, 15);
                    short sample = voice.Decoded[pos];
                    _lastOut[v] = sample;

                    // Avança a posição fracionária conforme o pitch (14 bits; 0x1000 = velocidade normal)
                    int pitchReg = _regs[v * 0x10 + 0x02] | (_regs[v * 0x10 + 0x03] << 8);
                    pitchReg &= 0x3FFF;
                    double step = pitchReg / 4096.0;
                    voice.PitchCounter += step;
                    while (voice.PitchCounter >= 1.0)
                    {
                        voice.PitchCounter -= 1.0;
                        voice.NibblePos++;
                        if (voice.NibblePos >= 16 && voice.Active) DecodeNextBlock(voice, v);
                    }

                    // Envelope simplificado: GAIN direto ou release linear curto.
                    byte adsr1 = _regs[v * 0x10 + 0x05];
                    bool useAdsr = (adsr1 & 0x80) != 0;
                    if (voice.Releasing)
                    {
                        voice.Envelope -= 1.0 / 2000.0; // ~60ms de release em 32kHz
                        if (voice.Envelope <= 0) { voice.Envelope = 0; voice.Active = false; }
                    }
                    else if (!useAdsr)
                    {
                        byte gain = _regs[v * 0x10 + 0x07];
                        voice.Envelope = (gain & 0x7F) / 127.0;
                    }
                    // (modo ADSR completo não implementado: mantém volume cheio
                    // depois do ataque instantâneo, até receber KOFF)

                    sbyte volL = unchecked((sbyte)_regs[v * 0x10 + 0x00]);
                    sbyte volR = unchecked((sbyte)_regs[v * 0x10 + 0x01]);

                    int scaled = (int)(sample * voice.Envelope);
                    mixL += scaled * volL / 128;
                    mixR += scaled * volR / 128;
                }

                mixL = mixL * unchecked((sbyte)mvoll) / 128;
                mixR = mixR * unchecked((sbyte)mvolr) / 128;

                outBuffer[i * 2] = (short)Math.Clamp(mixL, short.MinValue, short.MaxValue);
                outBuffer[i * 2 + 1] = (short)Math.Clamp(mixR, short.MinValue, short.MaxValue);
            }
        }
    }
}
