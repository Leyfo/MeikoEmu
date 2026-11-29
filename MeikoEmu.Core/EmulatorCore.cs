using System;

namespace MeikoEmu
{
    public class EmulatorCore
    {
        public readonly Rom Rom;
        public readonly Bus Bus;
        public readonly Cpu65816 Cpu;

        public long TotalFrames { get; private set; }
        public byte? LastUnknownOpcode => Cpu.UnknownOpcode;
        public bool Halted => Cpu.Stopped || Cpu.UnknownOpcode.HasValue;
        public int InstructionsPerFrame = 30000;

        public EmulatorCore(string romPath)
        {
            Rom = new Rom(romPath);
            Bus = new Bus(Rom);
            Cpu = new Cpu65816(Bus);
            Cpu.Reset();
        }

        public Joypad Pad1 => Bus.Pad1;
        public Joypad Pad2 => Bus.Pad2;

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

            TotalFrames++;
            return true;
        }

        public int[] Framebuffer => Bus.Ppu.Framebuffer;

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
