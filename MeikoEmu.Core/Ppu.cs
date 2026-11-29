using System;

namespace MeikoEmu
{
    public class Ppu
    {
        public const int ScreenWidth = 256;
        public const int ScreenHeight = 224;

        public byte[] Vram = new byte[0x10000];   // 64KB (32K words)
        public byte[] Cgram = new byte[0x200];    // 256 cores x 2 bytes (15-bit BGR)
        public byte[] Oam = new byte[0x220];      // 512 + 32 bytes

        // Registradores principais
        public byte INIDISP, OBSEL, BGMODE, MOSAIC;
        public byte[] BGSC = new byte[4];   // BG1SC..BG4SC
        public byte BG12NBA, BG34NBA;
        public int[] BGOFS_H = new int[4];
        public int[] BGOFS_V = new int[4];
        private readonly bool[] _hOfsToggle = new bool[4];
        private readonly bool[] _vOfsToggle = new bool[4];
        private readonly byte[] _hOfsLatch = new byte[4];
        private readonly byte[] _vOfsLatch = new byte[4];
        public byte TM, TS; // main/sub screen designation

        private ushort _vmaddr;
        private byte _vmain;
        private bool _vramHighLatch;

        private ushort _cgaddrByteIndex; // índice em bytes dentro de Cgram
        private bool _cgramHighLatch;
        private byte _cgramLowByte;

        private ushort _oamAddr;
        private bool _oamHighLatch;
        private byte _oamLowByte;

        public int[] Framebuffer = new int[ScreenWidth * ScreenHeight];

        public void WriteRegister(int reg, byte value)
        {
            switch (reg)
            {
                case 0x00: INIDISP = value; break; // INIDISP
                case 0x01: OBSEL = value; break;
                case 0x02: _oamAddr = (ushort)((_oamAddr & 0xFF00) | value); break; // OAMADDL
                case 0x03: _oamAddr = (ushort)(((value & 1) << 8) | (_oamAddr & 0xFF)); break; // OAMADDH
                case 0x04: WriteOamData(value); break; // OAMDATA
                case 0x05: BGMODE = value; break;
                case 0x06: MOSAIC = value; break;
                case 0x07: BGSC[0] = value; break;
                case 0x08: BGSC[1] = value; break;
                case 0x09: BGSC[2] = value; break;
                case 0x0A: BGSC[3] = value; break;
                case 0x0B: BG12NBA = value; break;
                case 0x0C: BG34NBA = value; break;
                case 0x0D: WriteBgOfsH(0, value); break; // BG1HOFS
                case 0x0E: WriteBgOfsV(0, value); break; // BG1VOFS
                case 0x0F: WriteBgOfsH(1, value); break;
                case 0x10: WriteBgOfsV(1, value); break;
                case 0x11: WriteBgOfsH(2, value); break;
                case 0x12: WriteBgOfsV(2, value); break;
                case 0x13: WriteBgOfsH(3, value); break;
                case 0x14: WriteBgOfsV(3, value); break;
                case 0x15: _vmain = value; break; // VMAIN
                case 0x16: _vmaddr = (ushort)((_vmaddr & 0xFF00) | value); break; // VMADDL
                case 0x17: _vmaddr = (ushort)((value << 8) | (_vmaddr & 0xFF)); break; // VMADDH
                case 0x18: WriteVram(0, value); break; // VMDATAL
                case 0x19: WriteVram(1, value); break; // VMDATAH
                case 0x21: _cgaddrByteIndex = (ushort)(value * 2); _cgramHighLatch = false; break; // CGADD
                case 0x22: WriteCgData(value); break; // CGDATA
                case 0x2C: TM = value; break;
                case 0x2D: TS = value; break;
                default: break; // registradores de window/mode7/color-math: não implementados
            }
        }

        private void WriteBgOfsH(int bg, byte value)
        {
            if (!_hOfsToggle[bg])
            {
                _hOfsLatch[bg] = value;
            }
            else
            {
                BGOFS_H[bg] = (value << 8) | _hOfsLatch[bg];
            }
            _hOfsToggle[bg] = !_hOfsToggle[bg];
        }

        private void WriteBgOfsV(int bg, byte value)
        {
            if (!_vOfsToggle[bg])
            {
                _vOfsLatch[bg] = value;
            }
            else
            {
                BGOFS_V[bg] = (value << 8) | _vOfsLatch[bg];
            }
            _vOfsToggle[bg] = !_vOfsToggle[bg];
        }

        private void WriteVram(int half, byte value)
        {
            int addr = _vmaddr * 2 + half;
            if (addr < Vram.Length) Vram[addr] = value;
            bool incOnHigh = (_vmain & 0x80) != 0;
            if ((half == 1) == incOnHigh)
            {
                int step = (_vmain & 0x03) switch { 0 => 1, 1 => 32, 2 => 128, _ => 128 };
                _vmaddr = (ushort)(_vmaddr + step);
            }
        }

        private void WriteCgData(byte value)
        {
            if (_cgaddrByteIndex % 2 == 0)
            {
                _cgramLowByte = value;
                _cgaddrByteIndex++;
            }
            else
            {
                int baseIdx = _cgaddrByteIndex - 1;
                Cgram[baseIdx] = _cgramLowByte;
                Cgram[baseIdx + 1] = (byte)(value & 0x7F);
                _cgaddrByteIndex++;
            }
            if (_cgaddrByteIndex >= Cgram.Length) _cgaddrByteIndex = 0;
        }

        private void WriteOamData(byte value)
        {
            int addr = (_oamAddr * 2) % Oam.Length;
            if (_oamAddr * 2 % 2 == 0 && !_oamHighLatch)
            {
                _oamLowByte = value;
                Oam[addr] = value;
                _oamHighLatch = true;
            }
            else
            {
                if (addr + 1 < Oam.Length) Oam[addr + 1] = value;
                _oamHighLatch = false;
                _oamAddr++;
            }
        }

        public void DmaWriteVmData(bool high, byte value) => WriteVram(high ? 1 : 0, value);
        public void DmaWriteCgData(byte value) => WriteCgData(value);
        public void DmaWriteOamData(byte value) => WriteOamData(value);

        private static int Color15ToRgb(int c15)
        {
            int r = c15 & 0x1F;
            int g = (c15 >> 5) & 0x1F;
            int b = (c15 >> 10) & 0x1F;
            r = r * 255 / 31; g = g * 255 / 31; b = b * 255 / 31;
            return (r << 16) | (g << 8) | b;
        }

        public int[] DecodeSpriteSheet(out int sheetWidth, out int sheetHeight, int palette = 0)
        {
            const int tilesPerRow = 16;
            const int totalTiles = 512; // duas name tables de 256 tiles cada
            int rows = totalTiles / tilesPerRow;
            sheetWidth = tilesPerRow * 8;
            sheetHeight = rows * 8;
            var pixels = new int[sheetWidth * sheetHeight];

            int table0Base = (OBSEL & 0x07) * 0x2000;
            int table1Base = table0Base + ((((OBSEL >> 3) & 0x03) + 1) * 0x1000);

            for (int t = 0; t < totalTiles; t++)
            {
                int tileWordAddr = t < 256 ? table0Base + t * 16 : table1Base + (t - 256) * 16;
                int tx = (t % tilesPerRow) * 8;
                int ty = (t / tilesPerRow) * 8;
                for (int row = 0; row < 8; row++)
                {
                    for (int col = 0; col < 8; col++)
                    {
                        int pix = Decode4bppPixel(tileWordAddr, row, col);
                        int color = pix == 0 ? 0x101010 : GetCgramColor(128 + palette * 16 + pix);
                        pixels[(ty + row) * sheetWidth + (tx + col)] = color;
                    }
                }
            }
            return pixels;
        }

        private int GetCgramColor(int index)
        {
            int lo = Cgram[(index * 2) % Cgram.Length];
            int hi = Cgram[(index * 2 + 1) % Cgram.Length];
            return Color15ToRgb(lo | (hi << 8));
        }

        private int Decode4bppPixel(int tileWordAddr, int row, int col)
        {
            int baseByte = tileWordAddr * 2 + row * 2;
            byte p0 = Vram[baseByte % Vram.Length];
            byte p1 = Vram[(baseByte + 1) % Vram.Length];
            byte p2 = Vram[(baseByte + 16) % Vram.Length];
            byte p3 = Vram[(baseByte + 17) % Vram.Length];
            int bit = 7 - col;
            int b0 = (p0 >> bit) & 1, b1 = (p1 >> bit) & 1, b2 = (p2 >> bit) & 1, b3 = (p3 >> bit) & 1;
            return b0 | (b1 << 1) | (b2 << 2) | (b3 << 3);
        }

        private int Decode2bppPixel(int tileWordAddr, int row, int col)
        {
            int baseByte = tileWordAddr * 2 + row * 2;
            byte p0 = Vram[baseByte % Vram.Length];
            byte p1 = Vram[(baseByte + 1) % Vram.Length];
            int bit = 7 - col;
            int b0 = (p0 >> bit) & 1, b1 = (p1 >> bit) & 1;
            return b0 | (b1 << 1);
        }

        public void RenderFrame()
        {
            bool forcedBlank = (INIDISP & 0x80) != 0;
            if (forcedBlank)
            {
                Array.Clear(Framebuffer, 0, Framebuffer.Length);
                return;
            }

            int mode = BGMODE & 0x07;
            int[] bpp = mode switch
            {
                0 => new[] { 2, 2, 2, 2 },
                1 => new[] { 4, 4, 2, 2 },
                2 => new[] { 4, 4, 0, 0 },
                3 => new[] { 8, 4, 0, 0 }, // modo 3 BG1 é 8bpp (direct color) - tratamos como 4bpp por simplicidade
                _ => new[] { 4, 4, 2, 2 },
            };

            for (int i = 0; i < Framebuffer.Length; i++) Framebuffer[i] = GetCgramColor(0);

            // Desenha das camadas de fundo mais distantes para as mais próximas (BG4->BG1)
            for (int bg = 3; bg >= 0; bg--)
            {
                if (((TM >> bg) & 1) == 0) continue;
                int layerBpp = bpp[bg];
                if (layerBpp == 0) continue;
                DrawBackground(bg, layerBpp == 8 ? 4 : layerBpp);
            }

            DrawSprites();
        }

        private void DrawBackground(int bg, int bppEff)
        {
            int mapBase = ((BGSC[bg] >> 2) & 0x3F) * 0x400; // endereço (em words) do tilemap
            int sizeBits = BGSC[bg] & 0x03;
            int mapWidthTiles = (sizeBits & 1) != 0 ? 64 : 32;
            int mapHeightTiles = (sizeBits & 2) != 0 ? 64 : 32;

            int chrBaseWords = bg switch
            {
                0 => (BG12NBA & 0x0F) * 0x1000,
                1 => ((BG12NBA >> 4) & 0x0F) * 0x1000,
                2 => (BG34NBA & 0x0F) * 0x1000,
                _ => ((BG34NBA >> 4) & 0x0F) * 0x1000,
            };

            int hOfs = BGOFS_H[bg];
            int vOfs = BGOFS_V[bg];

            for (int y = 0; y < ScreenHeight; y++)
            {
                int worldY = (y + vOfs) & (mapHeightTiles * 8 - 1);
                int tileRow = worldY / 8;
                int rowInTile = worldY % 8;

                for (int x = 0; x < ScreenWidth; x++)
                {
                    int worldX = (x + hOfs) & (mapWidthTiles * 8 - 1);
                    int tileCol = worldX / 8;
                    int colInTile = worldX % 8;

                    int mapW32Blocks = mapWidthTiles / 32;
                    int blockX = tileCol / 32, blockY = tileRow / 32;
                    int blockIndex = blockX + blockY * mapW32Blocks; // ordenação padrão de blocos de 32x32 do SNES
                    int localCol = tileCol % 32, localRow = tileRow % 32;
                    int entryWordAddr = mapBase + blockIndex * 0x400 + localRow * 32 + localCol;
                    int entryByteAddr = (entryWordAddr * 2) % Vram.Length;
                    int entryLo = Vram[entryByteAddr];
                    int entryHi = Vram[(entryByteAddr + 1) % Vram.Length];
                    int entry = entryLo | (entryHi << 8);

                    int tileNum = entry & 0x3FF;
                    int palette = (entry >> 10) & 0x07;
                    bool flipH = (entry & 0x4000) != 0;
                    bool flipV = (entry & 0x8000) != 0;

                    int effRow = flipV ? 7 - rowInTile : rowInTile;
                    int effCol = flipH ? 7 - colInTile : colInTile;

                    int tileWordAddr = chrBaseWords + tileNum * (bppEff == 4 ? 16 : 8);
                    int pix = bppEff == 4
                        ? Decode4bppPixel(tileWordAddr, effRow, effCol)
                        : Decode2bppPixel(tileWordAddr, effRow, effCol);

                    if (pix == 0) continue; // transparente, mantém o que já tem (camada de trás ou cor de fundo)

                    int colorIndex = bppEff == 4 ? palette * 16 + pix : 128 + palette * 4 + pix;
                    Framebuffer[y * ScreenWidth + x] = GetCgramColor(colorIndex);
                }
            }
        }

        private void DrawSprites()
        {
            if (((TM >> 4) & 1) == 0) return; // sprites desabilitados no main screen

            int sizeSel = (OBSEL >> 5) & 0x07;
            (int sm, int lg) sizes = sizeSel switch
            {
                0 => (8, 16),
                1 => (8, 32),
                2 => (8, 64),
                3 => (16, 32),
                4 => (16, 64),
                5 => (32, 64),
                _ => (16, 32),
            };
            int chrBaseWords = (OBSEL & 0x07) * 0x2000;

            for (int i = 0; i < 128; i++)
            {
                int o = i * 4;
                byte y = Oam[o + 1];
                if (y >= 0xE0) continue;
                byte xLow = Oam[o];
                byte tileLow = Oam[o + 2];
                byte attr = Oam[o + 3];

                int hiTableByte = Oam[512 + i / 4];
                int hiShift = (i % 4) * 2;
                bool xHighBit = ((hiTableByte >> hiShift) & 1) != 0;
                bool useLarge = ((hiTableByte >> (hiShift + 1)) & 1) != 0;

                int size = useLarge ? sizes.lg : sizes.sm;
                int tileNum = tileLow | ((attr & 0x01) << 8);
                int palette = (attr >> 1) & 0x07;
                bool flipH = (attr & 0x40) != 0;
                bool flipV = (attr & 0x80) != 0;

                int spriteX = xLow | (xHighBit ? 0x100 : 0);
                if (spriteX >= 256) spriteX -= 512; // valor de 9 bits com sinal (-256..255)
                int spriteY = y;

                int tilesPerSide = size / 8;
                for (int ty = 0; ty < tilesPerSide; ty++)
                {
                    for (int tx = 0; tx < tilesPerSide; tx++)
                    {
                        int subTile = tileNum + tx + ty * 16; // layout padrão de folha de sprites do SNES (16 tiles por linha)
                        int tileWordAddr = chrBaseWords + subTile * 16;

                        for (int row = 0; row < 8; row++)
                        {
                            int screenY = spriteY + (flipV ? (tilesPerSide - 1 - ty) : ty) * 8 + (flipV ? 7 - row : row);
                            if (screenY < 0 || screenY >= ScreenHeight) continue;
                            for (int col = 0; col < 8; col++)
                            {
                                int screenX = spriteX + (flipH ? (tilesPerSide - 1 - tx) : tx) * 8 + (flipH ? 7 - col : col);
                                if (screenX < 0 || screenX >= ScreenWidth) continue;
                                int pix = Decode4bppPixel(tileWordAddr, row, col);
                                if (pix == 0) continue;
                                int colorIndex = 128 + palette * 16 + pix; // paleta de sprites começa em 128 (8 paletas de 16 cores)
                                Framebuffer[screenY * ScreenWidth + screenX] = GetCgramColor(colorIndex);
                            }
                        }
                    }
                }
            }
        }
    }
}
