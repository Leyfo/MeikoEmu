using System;
using System.IO;

namespace MeikoEmu
{
    /// <summary>
    /// Escritor de BMP 24-bit bem simples, sem depender de System.Drawing
    /// (que não é garantido em todas as plataformas). Usado tanto pelo
    /// harness de console quanto pelo cache de sprites.
    /// </summary>
    public static class BmpWriter
    {
        public static void Save(int[] pixelsRgb, int width, int height, string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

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
                    int c = pixelsRgb[y * width + x];
                    row[x * 3 + 0] = (byte)(c & 0xFF);         // B
                    row[x * 3 + 1] = (byte)((c >> 8) & 0xFF);  // G
                    row[x * 3 + 2] = (byte)((c >> 16) & 0xFF); // R
                }
                bw.Write(row);
            }
        }
    }
}
