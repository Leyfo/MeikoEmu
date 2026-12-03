using System;
using System.Runtime.InteropServices;

namespace MeikoEmu.Windows
{
    /// <summary>
    /// Tocador de áudio simples usando a API clássica do Windows (winmm),
    /// via P/Invoke — não precisa de nenhum pacote NuGet extra. Usa buffer
    /// duplo (2 blocos alternados) pra tocar áudio continuamente conforme
    /// o emulador vai gerando amostras, um frame de vídeo por vez.
    /// </summary>
    public class WaveOutPlayer : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEFORMATEX
        {
            public ushort wFormatTag, nChannels;
            public uint nSamplesPerSec, nAvgBytesPerSec;
            public ushort nBlockAlign, wBitsPerSample, cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WAVEHDR
        {
            public IntPtr lpData;
            public uint dwBufferLength, dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags, dwLoops;
            public IntPtr lpNext, reserved;
        }

        [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr hwo, int uDeviceID, ref WAVEFORMATEX pwfx, IntPtr dwCallback, IntPtr dwInstance, int fdwOpen);
        [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
        [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, int cbwh);
        [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, int cbwh);
        [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hwo);
        [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hwo);

        private const int WHDR_DONE = 1;
        private const int CALLBACK_NULL = 0;

        private IntPtr _hwo;
        private readonly int _bufferCount;
        private readonly IntPtr[] _headerPtrs;
        private readonly IntPtr[] _dataPtrs;
        private readonly int _bufferBytes;
        private int _nextBuffer;
        private bool _opened;

        public WaveOutPlayer(int sampleRate, int channels, int bufferSamples, int bufferCount = 4)
        {
            _bufferCount = bufferCount;
            _bufferBytes = bufferSamples * channels * sizeof(short);

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1, // PCM
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                wBitsPerSample = 16,
                nBlockAlign = (ushort)(channels * 2),
            };
            fmt.nAvgBytesPerSec = fmt.nSamplesPerSec * fmt.nBlockAlign;

            int rc = waveOutOpen(out _hwo, -1, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL);
            _opened = rc == 0;

            _headerPtrs = new IntPtr[bufferCount];
            _dataPtrs = new IntPtr[bufferCount];
            for (int i = 0; i < bufferCount; i++)
            {
                _dataPtrs[i] = Marshal.AllocHGlobal(_bufferBytes);
                _headerPtrs[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            }
        }

        /// <summary>Envia um bloco de amostras (intercaladas L,R) pra tocar.
        /// Deve ser chamado uma vez por frame, sempre com o mesmo tamanho
        /// de buffer usado no construtor (ou menor).</summary>
        public void Submit(short[] samples, int count)
        {
            if (!_opened) return;

            int idx = _nextBuffer;
            _nextBuffer = (_nextBuffer + 1) % _bufferCount;

            IntPtr dataPtr = _dataPtrs[idx];
            IntPtr hdrPtr = _headerPtrs[idx];

            // Se esse buffer ainda estava marcado como "em uso" por uma
            // submissão anterior, desfaz o preparo antes de reusar.
            var existingHdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
            if ((existingHdr.dwFlags & WHDR_DONE) != 0 || existingHdr.lpData == IntPtr.Zero)
            {
                if (existingHdr.lpData != IntPtr.Zero) waveOutUnprepareHeader(_hwo, hdrPtr, Marshal.SizeOf<WAVEHDR>());
            }

            int bytes = Math.Min(count * sizeof(short), _bufferBytes);
            Marshal.Copy(samples, 0, dataPtr, bytes / sizeof(short));

            var hdr = new WAVEHDR
            {
                lpData = dataPtr,
                dwBufferLength = (uint)bytes,
                dwFlags = 0,
            };
            Marshal.StructureToPtr(hdr, hdrPtr, false);
            waveOutPrepareHeader(_hwo, hdrPtr, Marshal.SizeOf<WAVEHDR>());
            waveOutWrite(_hwo, hdrPtr, Marshal.SizeOf<WAVEHDR>());
        }

        public void Dispose()
        {
            if (_opened)
            {
                waveOutReset(_hwo);
                waveOutClose(_hwo);
                _opened = false;
            }
            for (int i = 0; i < _bufferCount; i++)
            {
                if (_dataPtrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(_dataPtrs[i]);
                if (_headerPtrs[i] != IntPtr.Zero) Marshal.FreeHGlobal(_headerPtrs[i]);
            }
        }
    }
}
