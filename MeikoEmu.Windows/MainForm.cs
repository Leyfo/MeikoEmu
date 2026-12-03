using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MeikoEmu;

namespace MeikoEmu.Windows
{
    public class MainForm : Form
    {
        private const int Scale = 3;

        private readonly PictureBox _screen;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly OpenFileDialog _openDialog = new() { Filter = "ROMs de SNES (*.smc;*.sfc)|*.smc;*.sfc|Todos os arquivos (*.*)|*.*" };

        private readonly ToolStripMenuItem _showFpsItem;
        private readonly ToolStripMenuItem _showDebugItem;

        private EmulatorCore? _emu;
        private Bitmap? _bitmap;
        private bool _halted;
        private string _haltReason = "";
        private bool _autoCacheDone;
        private static readonly string CacheFolder = Path.Combine(AppContext.BaseDirectory, "cache");
        private static readonly string SaveFolder = Path.Combine(AppContext.BaseDirectory, "save");
        private readonly Stopwatch _autoSaveClock = Stopwatch.StartNew();
        private const int AutoSaveIntervalSeconds = 15;
        private WaveOutPlayer? _audio;
        private readonly ToolStripMenuItem _muteItem;

        private readonly Stopwatch _fpsClock = Stopwatch.StartNew();
        private int _framesSinceFpsTick;
        private double _currentFps;

        public MainForm(string? romPath)
        {
            Text = "MeikoEmu";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            KeyPreview = true;

            var menu = new MenuStrip();

            var fileMenu = new ToolStripMenuItem("Arquivo");
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("Carregar ROM...", null, (s, e) => OpenRomDialog())
            { ShortcutKeys = Keys.Control | Keys.O });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("Salvar jogo agora", null, (s, e) => SaveGameNow(manual: true))
            { ShortcutKeys = Keys.Control | Keys.S });
            fileMenu.DropDownItems.Add(new ToolStripSeparator());
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("Sair", null, (s, e) => Close()));
            menu.Items.Add(fileMenu);

            var debugMenu = new ToolStripMenuItem("Debug");
            _showFpsItem = new ToolStripMenuItem("Mostrar FPS") { CheckOnClick = true };
            _showDebugItem = new ToolStripMenuItem("Mostrar informações de debug") { CheckOnClick = true };
            _muteItem = new ToolStripMenuItem("Mudo") { CheckOnClick = true };
            debugMenu.DropDownItems.Add(_showFpsItem);
            debugMenu.DropDownItems.Add(_showDebugItem);
            debugMenu.DropDownItems.Add(new ToolStripSeparator());
            debugMenu.DropDownItems.Add(new ToolStripMenuItem("Atualizar cache de sprites (pasta \"cache\")", null,
                (s, e) => ExportSpriteCacheNow()));
            debugMenu.DropDownItems.Add(_muteItem);
            menu.Items.Add(debugMenu);

            Controls.Add(menu);
            MainMenuStrip = menu;

            // Áudio: buffer do tamanho de ~1 frame de vídeo (32kHz/60Hz).
            try { _audio = new WaveOutPlayer(EmulatorCore.AudioSampleRate, 2, EmulatorCore.AudioSampleRate / 60 + 4); }
            catch { _audio = null; } // sem áudio disponível, segue sem som em vez de travar

            _screen = new PictureBox
            {
                Location = new Point(0, menu.Height),
                Size = new Size(Ppu.ScreenWidth * Scale, Ppu.ScreenHeight * Scale),
                SizeMode = PictureBoxSizeMode.StretchImage,
                BackColor = Color.Black,
            };
            _screen.Paint += Screen_Paint;
            Controls.Add(_screen);

            // Janela do tamanho exato do jogo (+ a barra de menu), sem
            // nenhum texto ou painel extra embaixo.
            ClientSize = new Size(Ppu.ScreenWidth * Scale, Ppu.ScreenHeight * Scale + menu.Height);

            KeyDown += MainForm_KeyDown;
            KeyUp += MainForm_KeyUp;

            _timer = new System.Windows.Forms.Timer { Interval = 16 }; // ~60 Hz (aproximado, não cravado em VSync real)
            _timer.Tick += Timer_Tick;

            if (!string.IsNullOrEmpty(romPath))
            {
                LoadRom(romPath);
            }
        }

        private void OpenRomDialog()
        {
            if (_openDialog.ShowDialog(this) == DialogResult.OK)
            {
                LoadRom(_openDialog.FileName);
            }
        }

        private void LoadRom(string path)
        {
            try
            {
                _timer.Stop();
                _emu = new EmulatorCore(path);
                _halted = false;
                _haltReason = "";
                _autoCacheDone = false;
                _bitmap = new Bitmap(Ppu.ScreenWidth, Ppu.ScreenHeight, PixelFormat.Format32bppRgb);
                _screen.Image = _bitmap;

                // Tenta carregar o estado completo de um boot já feito antes
                // (pula a inicialização inteira, "roda direto da memória").
                // Se não tiver cache ainda, segue o boot normal e o cache é
                // criado automaticamente mais abaixo (ver Timer_Tick).
                bool fromCache = _emu.TryLoadBootCache(CacheFolder);

                // O save do jogo (SRAM) é carregado por cima, tanto faz se
                // veio do cache de boot ou do boot normal.
                bool hadSave = _emu.TryLoadGame(SaveFolder);

                string status = fromCache ? " (boot em cache)" : "";
                status += hadSave ? " (save carregado)" : "";
                Text = $"MeikoEmu - {_emu.Rom.Title}{status}";

                _autoCacheDone = fromCache; // se já veio do cache, não precisa gerar de novo
                _framesSinceFpsTick = 0;
                _fpsClock.Restart();
                _autoSaveClock.Restart();
                _timer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Não foi possível carregar a ROM:\n{ex.Message}", "Erro",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (_emu == null || _halted || _bitmap == null) return;

            bool ok = _emu.RunFrame();
            if (!ok)
            {
                _halted = true;
                _timer.Stop();
                _haltReason = _emu.LastUnknownOpcode.HasValue
                    ? $"Parou: opcode desconhecido 0x{_emu.LastUnknownOpcode:X2} em PC=0x{_emu.Cpu.UnknownOpcodeAt:X4} (frame {_emu.TotalFrames})"
                    : $"Parou: instrução STP (frame {_emu.TotalFrames})";
                Text = $"MeikoEmu - {_emu.Rom.Title} - {_haltReason}";
                _screen.Invalidate();
                return;
            }

            DrawFramebuffer();

            if (_audio != null && !_muteItem.Checked)
            {
                _audio.Submit(_emu.AudioBuffer, _emu.AudioSamplesReady * 2);
            }

            // Assim que as primeiras texturas provavelmente já carregaram
            // (depois de ~2 segundos), salva o cache de BOOT (pra próxima
            // vez carregar isso tudo instantâneo) e exporta o cache de
            // sprites, automaticamente, sem precisar que o usuário peça.
            if (!_autoCacheDone && _emu.TotalFrames >= 120)
            {
                _autoCacheDone = true;
                try { _emu.SaveBootCache(CacheFolder); } catch { /* não interrompe o jogo */ }
                TryExportSpriteCache(auto: true);
            }

            _framesSinceFpsTick++;
            if (_fpsClock.Elapsed.TotalSeconds >= 1.0)
            {
                _currentFps = _framesSinceFpsTick / _fpsClock.Elapsed.TotalSeconds;
                _framesSinceFpsTick = 0;
                _fpsClock.Restart();
            }

            if (_autoSaveClock.Elapsed.TotalSeconds >= AutoSaveIntervalSeconds)
            {
                _autoSaveClock.Restart();
                SaveGameNow(manual: false);
            }

            _screen.Invalidate();
        }

        private void DrawFramebuffer()
        {
            if (_emu == null || _bitmap == null) return;

            var rect = new Rectangle(0, 0, Ppu.ScreenWidth, Ppu.ScreenHeight);
            BitmapData data = _bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
            try
            {
                int[] fb = _emu.Framebuffer;
                int stride = data.Stride;
                byte[] row = new byte[stride];

                for (int y = 0; y < Ppu.ScreenHeight; y++)
                {
                    for (int x = 0; x < Ppu.ScreenWidth; x++)
                    {
                        int c = fb[y * Ppu.ScreenWidth + x];
                        int o = x * 4;
                        row[o + 0] = (byte)(c & 0xFF);         // B
                        row[o + 1] = (byte)((c >> 8) & 0xFF);  // G
                        row[o + 2] = (byte)((c >> 16) & 0xFF); // R
                        row[o + 3] = 0xFF;                      // A (ignorado em Format32bppRgb)
                    }
                    Marshal.Copy(row, 0, data.Scan0 + y * stride, stride);
                }
            }
            finally
            {
                _bitmap.UnlockBits(data);
            }
        }

        /// <summary>
        /// Desenha os overlays de FPS/debug POR CIMA da imagem do jogo, sem
        /// ocupar espaço fixo na janela (só aparece se habilitado no menu).
        /// </summary>
        private void Screen_Paint(object? sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            using var font = new Font("Consolas", 9f, FontStyle.Bold);
            using var shadowBrush = new SolidBrush(Color.Black);
            using var textBrush = new SolidBrush(Color.Lime);

            void DrawLine(string text, int line)
            {
                float y = 4 + line * 14;
                g.DrawString(text, font, shadowBrush, 5, y + 1);
                g.DrawString(text, font, textBrush, 4, y);
            }

            int lineIdx = 0;

            if (_showFpsItem.Checked)
            {
                DrawLine($"FPS: {_currentFps:0.0}", lineIdx++);
            }

            if (_showDebugItem.Checked && _emu != null)
            {
                DrawLine($"Frame: {_emu.TotalFrames}", lineIdx++);
                DrawLine(_emu.Cpu.DumpRegisters(), lineIdx++);
                DrawLine($"Instrucoes: {_emu.Cpu.InstructionsExecuted}", lineIdx++);
                int vramNz = 0; foreach (var b in _emu.Bus.Ppu.Vram) if (b != 0) vramNz++;
                int cgramNz = 0; foreach (var b in _emu.Bus.Ppu.Cgram) if (b != 0) cgramNz++;
                DrawLine($"VRAM !=0: {vramNz}/{_emu.Bus.Ppu.Vram.Length}  CGRAM !=0: {cgramNz}/{_emu.Bus.Ppu.Cgram.Length}", lineIdx++);
            }

            if (_halted)
            {
                using var haltBrush = new SolidBrush(Color.Red);
                g.DrawString(_haltReason, font, shadowBrush, 5, _screen.Height - 19);
                g.DrawString(_haltReason, font, haltBrush, 4, _screen.Height - 20);
            }
        }

        /// <summary>
        /// Salva a SRAM (save do jogo) na pasta "save". Chamado sozinho a
        /// cada <see cref="AutoSaveIntervalSeconds"/> segundos, ao fechar a
        /// janela, e manualmente via Arquivo > Salvar jogo agora.
        /// </summary>
        private void SaveGameNow(bool manual)
        {
            if (_emu == null) return;
            try
            {
                string path = _emu.SaveGame(SaveFolder);
                if (manual)
                {
                    MessageBox.Show(this, $"Jogo salvo em:\n{path}", "Salvo",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                if (manual)
                {
                    MessageBox.Show(this, $"Não foi possível salvar:\n{ex.Message}", "Erro",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                // Auto-save silencioso: uma falha aqui não deve interromper o jogo.
            }
        }

        private void ExportSpriteCacheNow() => TryExportSpriteCache(auto: false);

        /// <summary>
        /// Decodifica todos os sprites que estão na VRAM agora (nas 8
        /// paletas de OBJ) e salva como imagens .bmp na pasta "cache", ao
        /// lado do executável. Útil pra ver se as texturas carregaram
        /// direito e também evita redecodificar tudo do zero se for
        /// reaproveitado depois.
        /// </summary>
        private void TryExportSpriteCache(bool auto)
        {
            if (_emu == null) return;
            try
            {
                Directory.CreateDirectory(CacheFolder);
                string? last = null;
                for (int pal = 0; pal < 8; pal++)
                {
                    last = _emu.ExportSpriteCache(CacheFolder, pal);
                }
                if (!auto)
                {
                    MessageBox.Show(this, $"Cache de sprites (8 paletas) salvo em:\n{CacheFolder}",
                        "Cache atualizado", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                if (!auto)
                {
                    MessageBox.Show(this, $"Não foi possível salvar o cache:\n{ex.Message}", "Erro",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                // Em modo automático, uma falha aqui não deve interromper o jogo.
            }
        }

        private void MainForm_KeyDown(object? sender, KeyEventArgs e) => SetKey(e.KeyCode, true);
        private void MainForm_KeyUp(object? sender, KeyEventArgs e) => SetKey(e.KeyCode, false);

        private void SetKey(Keys key, bool pressed)
        {
            if (_emu == null) return;
            var pad = _emu.Pad1;
            switch (key)
            {
                case Keys.Up: pad.Up = pressed; break;
                case Keys.Down: pad.Down = pressed; break;
                case Keys.Left: pad.Left = pressed; break;
                case Keys.Right: pad.Right = pressed; break;
                case Keys.Z: pad.B = pressed; break;       // pulo (B)
                case Keys.X: pad.A = pressed; break;       // spin/corrida (A)
                case Keys.A: pad.Y = pressed; break;       // correr/segurar item (Y)
                case Keys.S: pad.X = pressed; break;       // (X)
                case Keys.Enter: pad.Start = pressed; break;
                case Keys.ShiftKey: pad.Select = pressed; break;
                case Keys.Q: pad.L = pressed; break;
                case Keys.W: pad.R = pressed; break;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _timer.Stop();
            SaveGameNow(manual: false); // garante que o save mais recente não se perde ao fechar
            _audio?.Dispose();
            base.OnFormClosing(e);
        }
    }
}
