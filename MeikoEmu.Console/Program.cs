using System;
using System.IO;
using MeikoEmu;

string romPath = args.Length > 0 ? args[0] : "Super_Mario_World.smc";
int frames = 120;
foreach (var a in args)
    if (a.StartsWith("--frames=")) int.TryParse(a.Split('=')[1], out frames);

if (!File.Exists(romPath))
{
    Console.WriteLine($"ROM não encontrada: {romPath}");
    return;
}

var emu = new EmulatorCore(romPath);
Console.WriteLine("ROM: " + emu.Rom);
Console.WriteLine($"Rodando até {frames} frames (ou até travar)...\n");

int ran = 0;
for (; ran < frames; ran++)
{
    if (ran % 20 == 0) Console.WriteLine($"frame {ran}: {emu.Cpu.DumpRegisters()}");
    if (!emu.RunFrame())
    {
        if (emu.LastUnknownOpcode.HasValue)
            Console.WriteLine($"Parou no frame {ran}: opcode desconhecido 0x{emu.LastUnknownOpcode:X2} em PC=0x{emu.Cpu.UnknownOpcodeAt:X4}");
        else
            Console.WriteLine($"Parou no frame {ran}: CPU em STP.");
        break;
    }
}

Console.WriteLine($"\nFrames completos: {ran}");
Console.WriteLine(emu.Cpu.DumpRegisters());
Console.WriteLine($"Instruções totais: {emu.Cpu.InstructionsExecuted}  Leituras: {emu.Bus.TotalReads}  Escritas: {emu.Bus.TotalWrites}");

// Estatística simples pra saber se a VRAM/CGRAM receberam algo (sinal de que DMA/decompressão rodaram)
int vramNonZero = 0;
foreach (var b in emu.Bus.Ppu.Vram) if (b != 0) vramNonZero++;
int cgramNonZero = 0;
foreach (var b in emu.Bus.Ppu.Cgram) if (b != 0) cgramNonZero++;
Console.WriteLine($"Bytes não-zero na VRAM: {vramNonZero} / {emu.Bus.Ppu.Vram.Length}");
Console.WriteLine($"Bytes não-zero na CGRAM: {cgramNonZero} / {emu.Bus.Ppu.Cgram.Length}");

SaveFramebufferAsBmp(emu.Framebuffer, Ppu.ScreenWidth, Ppu.ScreenHeight, "/home/claude/MeikoEmuV3/frame_output.bmp");
Console.WriteLine("\nFramebuffer salvo em frame_output.bmp");

static void SaveFramebufferAsBmp(int[] fb, int width, int height, string path)
{
    // BMP 24-bit simples, sem dependências externas (System.Drawing não é
    // necessário aqui — isso é só pra eu inspecionar o resultado no Linux).
    int rowSize = (width * 3 + 3) / 4 * 4;
    int dataSize = rowSize * height;
    int fileSize = 54 + dataSize;

    using var fs = new FileStream(path, FileMode.Create);
    using var bw = new BinaryWriter(fs);

    bw.Write((byte)'B'); bw.Write((byte)'M');
    bw.Write(fileSize); bw.Write(0); bw.Write(54);
    bw.Write(40); bw.Write(width); bw.Write(height);
    bw.Write((short)1); bw.Write((short)24);
    bw.Write(0); bw.Write(dataSize); bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);

    byte[] row = new byte[rowSize];
    for (int y = height - 1; y >= 0; y--) // BMP é de baixo pra cima
    {
        Array.Clear(row, 0, row.Length);
        for (int x = 0; x < width; x++)
        {
            int c = fb[y * width + x];
            row[x * 3 + 0] = (byte)(c & 0xFF);         // B
            row[x * 3 + 1] = (byte)((c >> 8) & 0xFF);  // G
            row[x * 3 + 2] = (byte)((c >> 16) & 0xFF); // R
        }
        bw.Write(row);
    }
}
