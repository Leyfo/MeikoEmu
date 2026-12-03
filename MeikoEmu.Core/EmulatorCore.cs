using System;
using System.IO;

namespace MeikoEmu
{
    /// <summary>
    /// Junta Rom+Bus+Cpu+Ppu e expõe um método RunFrame() simples: roda a CPU
    /// por um orçamento aproximado de instruções (não é timing ciclo-a-ciclo
    /// real, já que não há contagem de ciclos da PPU implementada), depois
    /// dispara o V-Blank/NMI e manda a PPU desenhar o framebuffer.
    /// </summary>
    public class EmulatorCore
    {
        public readonly Rom Rom;
        public readonly Bus Bus;
        public readonly Cpu65816 Cpu;
        public readonly SpcCpu Spc;

        // Áudio: quantas amostras estéreo (32kHz) cabem num frame de vídeo
        // (~60Hz) e o buffer onde elas ficam prontas pra tocar.
        public const int AudioSampleRate = 32000;
        private const int AudioSamplesPerFrame = AudioSampleRate / 60 + 4; // folga pra variações de frame rate
        public short[] AudioBuffer { get; } = new short[AudioSamplesPerFrame * 2];
        public int AudioSamplesReady { get; private set; }
        public bool ApuAudioRunning { get; private set; }

        // Orçamento aproximado de instruções do SPC700 por frame (o SPC700
        // roda numa frequência bem menor que a CPU principal).
        public int SpcInstructionsPerFrame = 15000;

        public long TotalFrames { get; private set; }
        public byte? LastUnknownOpcode => Cpu.UnknownOpcode;
        public bool Halted => Cpu.Stopped || Cpu.UnknownOpcode.HasValue;

        // Orçamento aproximado de "instruções por frame". Não é preciso,
        // mas dá à CPU tempo suficiente pra rodar a lógica de um quadro
        // típico de jogo antes de simularmos o V-Blank.
        public int InstructionsPerFrame = 30000;

        /// <summary>Nome de arquivo (sem pasta/extensão) usado pra identificar os
        /// arquivos de save e cache desta ROM — baseado no título interno
        /// dela, então funciona independente de onde o .smc está salvo.</summary>
        public string SaveSlug { get; }

        public EmulatorCore(string romPath)
        {
            Rom = new Rom(romPath);
            Bus = new Bus(Rom);
            Cpu = new Cpu65816(Bus);
            Cpu.Reset();
            Spc = new SpcCpu(Bus.Apu);
            Spc.Reset();

            string raw = string.IsNullOrWhiteSpace(Rom.Title) ? "rom" : Rom.Title;
            var cleaned = new System.Text.StringBuilder();
            foreach (char c in raw.Trim())
                cleaned.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
            SaveSlug = cleaned.ToString().Trim('_');
            if (SaveSlug.Length == 0) SaveSlug = "rom";
        }

        /// <summary>
        /// Salva a SRAM (memória de save com bateria) num arquivo .srm
        /// dentro da pasta indicada. Isso é o save "de verdade" do jogo —
        /// equivalente a uma pilha de bateria num cartucho real.
        /// </summary>
        public string SaveGame(string saveFolder)
        {
            Directory.CreateDirectory(saveFolder);
            string path = Path.Combine(saveFolder, SaveSlug + ".srm");
            File.WriteAllBytes(path, Bus.GetSramSnapshot());
            return path;
        }

        /// <summary>
        /// Carrega a SRAM salva anteriormente, se existir. Devolve true se
        /// achou e carregou um save.
        /// </summary>
        public bool TryLoadGame(string saveFolder)
        {
            string path = Path.Combine(saveFolder, SaveSlug + ".srm");
            if (!File.Exists(path)) return false;
            Bus.LoadSram(File.ReadAllBytes(path));
            return true;
        }

        private const uint BootCacheMagic = 0x53454D32; // "SEM2"

        /// <summary>
        /// Salva um "cache de boot": o estado completo do emulador (CPU,
        /// RAM, VRAM/CGRAM/OAM, registradores da PPU, etc.) neste exato
        /// momento. Rodar a partir daqui é como carregar isso tudo "direto
        /// da memória" em vez de reprocessar a inicialização do zero.
        /// </summary>
        public string SaveBootCache(string cacheFolder)
        {
            Directory.CreateDirectory(cacheFolder);
            string path = Path.Combine(cacheFolder, SaveSlug + "_boot.state");
            using var fs = new FileStream(path, FileMode.Create);
            using var w = new BinaryWriter(fs);
            w.Write(BootCacheMagic);
            w.Write(Rom.ComputedChecksum);
            w.Write(TotalFrames);
            Cpu.SaveState(w);
            Bus.SaveState(w);
            return path;
        }

        /// <summary>
        /// Carrega um cache de boot salvo anteriormente, se existir e for
        /// compatível com a ROM atual (mesmo checksum). Devolve true se
        /// carregou com sucesso — nesse caso a emulação já começa exatamente
        /// de onde o cache foi tirado, sem precisar rodar nada antes.
        /// </summary>
        public bool TryLoadBootCache(string cacheFolder)
        {
            string path = Path.Combine(cacheFolder, SaveSlug + "_boot.state");
            if (!File.Exists(path)) return false;
            try
            {
                using var fs = new FileStream(path, FileMode.Open);
                using var r = new BinaryReader(fs);
                uint magic = r.ReadUInt32();
                if (magic != BootCacheMagic) return false;
                ushort checksum = r.ReadUInt16();
                if (checksum != Rom.ComputedChecksum) return false; // cache de outra ROM/versão
                long frames = r.ReadInt64();
                Cpu.LoadState(r);
                Bus.LoadState(r);
                TotalFrames = frames;
                ApuAudioRunning = Bus.ApuBootComplete; // sincroniza com o estado restaurado
                return true;
            }
            catch
            {
                return false; // cache corrompido/incompatível: segue o boot normal
            }
        }

        public Joypad Pad1 => Bus.Pad1;
        public Joypad Pad2 => Bus.Pad2;

        /// <summary>Roda um frame. Retorna false se a CPU travou (opcode desconhecido/STP).</summary>
        public bool RunFrame()
        {
            if (Halted) return false;

            for (int i = 0; i < InstructionsPerFrame; i++)
            {
                if (!Cpu.Step()) return false;
                if (Cpu.Stopped) break;
            }

            bool nmiEnabled = Bus.OnVBlankStart();
            Bus.Ppu.RenderFrame();
            if (nmiEnabled) Cpu.TriggerNmi();

            RunAudio();

            TotalFrames++;
            return true;
        }

        private void RunAudio()
        {
            // Enquanto o driver de som ainda está sendo "enviado" pela CPU
            // principal pro APU, o SPC700 ainda não tem programa nenhum
            // rodando (só a gente copiando os bytes recebidos pra ARAM).
            // Uma vez que a transferência fica "quieta" por um tempo, a
            // gente assume que terminou e começa a rodar o SPC700 de
            // verdade a partir de onde o primeiro bloco foi carregado.
            // Chamado todo frame (não só antes da APU começar a rodar),
            // porque o vigia também cuida de destravar pedidos de upload
            // posteriores (ex: trocar de música) que aconteçam bem depois
            // do boot inicial já ter completado.
            ushort? entry = Bus.TickApuUploadWatchdog();
            if (!ApuAudioRunning && entry.HasValue)
            {
                Spc.PC = entry.Value;
                ApuAudioRunning = true;
            }

            if (ApuAudioRunning)
            {
                for (int i = 0; i < SpcInstructionsPerFrame; i++)
                {
                    if (!Spc.Step() || Spc.Stopped) break;
                    Bus.Apu.TickTimers(1);
                }
            }

            AudioSamplesReady = AudioSamplesPerFrame;
            if (ApuAudioRunning)
            {
                Bus.Apu.Dsp.GenerateSamples(AudioSamplesPerFrame, AudioBuffer);
            }
            else
            {
                Array.Clear(AudioBuffer, 0, AudioBuffer.Length); // silêncio antes do driver estar pronto
            }
        }

        public int[] Framebuffer => Bus.Ppu.Framebuffer;

        /// <summary>
        /// Decodifica todos os sprites atualmente na VRAM e salva como uma
        /// folha de sprites (.bmp) na pasta de cache indicada. Devolve o
        /// caminho do arquivo salvo. Chamar isso não afeta a emulação (só
        /// lê o estado atual da PPU).
        /// </summary>
        public string ExportSpriteCache(string cacheFolder, int palette = 0)
        {
            var pixels = Bus.Ppu.DecodeSpriteSheet(out int w, out int h, palette);
            string fileName = $"sprites_frame{TotalFrames}_pal{palette}.bmp";
            string path = System.IO.Path.Combine(cacheFolder, fileName);
            BmpWriter.Save(pixels, w, h, path);
            return path;
        }
    }
}
