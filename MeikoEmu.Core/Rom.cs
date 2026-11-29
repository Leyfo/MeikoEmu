using System;
using System.IO;
using System.Text;

namespace MeikoEmu
{
    public enum MapMode
    {
        LoROM,
        HiROM,
        Unknown
    }

    public class Rom
    {
        public byte[] Data { get; }
        public MapMode Mode { get; private set; }
        public string Title { get; private set; } = "";
        public ushort DeclaredChecksum { get; private set; }
        public ushort ComputedChecksum { get; private set; }
        public bool ChecksumValid => DeclaredChecksum == ComputedChecksum;

        public Rom(string path)
        {
            byte[] raw = File.ReadAllBytes(path);

            int remainder = raw.Length % 1024;
            if (remainder == 512)
            {
                Data = new byte[raw.Length - 512];
                Array.Copy(raw, 512, Data, 0, Data.Length);
            }
            else
            {
                Data = raw;
            }

            ParseHeader();
        }

        private void ParseHeader()
        {
            if (TryHeaderAt(0x7FC0, out var loInfo))
            {
                Mode = MapMode.LoROM;
                ApplyHeader(loInfo);
                return;
            }

            if (TryHeaderAt(0xFFC0, out var hiInfo))
            {
                Mode = MapMode.HiROM;
                ApplyHeader(hiInfo);
                return;
            }

            Mode = MapMode.LoROM;
            if (Data.Length >= 0x7FE0)
            {
                ApplyHeader((0x7FC0, Encoding.ASCII.GetString(Data, 0x7FC0, 21)));
            }
        }

        private bool TryHeaderAt(int offset, out (int offset, string title) info)
        {
            info = default;
            if (offset + 0x20 > Data.Length) return false;

            ushort complement = (ushort)(Data[offset + 0x1C] | (Data[offset + 0x1D] << 8));
            ushort checksum = (ushort)(Data[offset + 0x1E] | (Data[offset + 0x1F] << 8));

            bool complementOk = (ushort)(checksum + complement) == 0xFFFF;

            uint sum = 0;
            foreach (byte b in Data) sum += b;
            ComputedChecksumGuess = (ushort)sum;

            if (complementOk)
            {
                string title = Encoding.ASCII.GetString(Data, offset, 21);
                info = (offset, title);
                DeclaredChecksum = checksum;
                ComputedChecksum = (ushort)sum;
                return true;
            }
            return false;
        }

        private ushort ComputedChecksumGuess;

        private void ApplyHeader((int offset, string title) info)
        {
            Title = info.title.TrimEnd();
        }

        public override string ToString()
        {
            return $"\"{Title}\" | Modo: {Mode} | Tamanho: {Data.Length / 1024} KB | " +
                   $"Checksum: {(ChecksumValid ? "OK" : "divergente")} (declarado={DeclaredChecksum:X4}, calculado={ComputedChecksum:X4})";
        }
    }
}
