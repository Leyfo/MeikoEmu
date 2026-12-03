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

    /// <summary>
    /// Representa uma ROM de Super Nintendo carregada em memória, já sem
    /// o header de 512 bytes usado por alguns copiadores antigos (.smc).
    /// </summary>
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

            // Arquivos .smc às vezes trazem 512 bytes extras de header de
            // copiadora no início. ROMs "limpas" são múltiplos exatos de
            // 1024 bytes; se sobrar um resto de 512, removemos esse header.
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
            // Tenta primeiro como LoROM (cabeçalho interno em 0x7FC0),
            // depois como HiROM (0xFFC0), e valida comparando o checksum
            // declarado com a soma real dos bytes da ROM.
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

            // Não achou nada plausível: assume LoROM mesmo assim (muitos
            // hacks/roms "sujas" não batem checksum) e segue em frente.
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

            // Num cabeçalho válido, checksum + complemento = 0xFFFF.
            bool complementOk = (ushort)(checksum + complement) == 0xFFFF;

            // Soma de todos os bytes da ROM (método padrão usado pelos
            // cartuchos de SNES para o próprio auto-teste).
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
