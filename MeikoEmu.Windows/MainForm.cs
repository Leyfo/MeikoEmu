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
            fileMenu.DropDownItems.Add(new ToolStripMenuItem("Sair", null, (s, e) => Close()));
            menu.Items.Add(fileMenu);

            var debugMenu = new ToolStripMenuItem("Debug");
            _showFpsItem = new ToolStripMenuItem("Mostrar FPS") { CheckOnClick = true };
            _showDebugItem = new ToolStripMenuItem("Mostrar informações de debug") { CheckOnClick = true };
            debugMenu.DropDownItems.Add(_showFpsItem);
            debugMenu.DropDownItems.Add(_showDebugItem);
            debugMenu.DropDownItems.Add(new ToolStripSeparator());
            debugMenu.DropDownItems.Add(new ToolStripMenuItem("Atualizar cache de sprites (pasta \"cache\")", null,
                (s, e) => ExportSpriteCacheNow()));
            menu.Items.Add(debugMenu);

            Controls.Add(menu);
            MainMenuStrip = menu;

            _screen = new PictureBox
            {
                Location = new Point(0, menu.Height),
                Size = new Size(Ppu.ScreenWidth * Scale, Ppu.ScreenHeight * Scale),
                SizeMode = PictureBoxSizeMode.StretchImage,
                BackColor = Color.Black,
            };
            _screen.Paint += Screen_Paint;
            Controls.Add(_screen);

            ClientSize = new Size(Ppu.ScreenWidth * Scale, Ppu.ScreenHeight * Scale + menu.Height);

            KeyDown += MainForm_KeyDown;
            KeyUp += MainForm_KeyUp;

            _timer = new System.Windows.Forms.Timer { Interval = 16 };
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
                Text = $"MeikoEmu - {_emu.Rom.Title}";
                _framesSinceFpsTick = 0;
                _fpsClock.Restart();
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

            if (!_autoCacheDone && _emu.TotalFrames >= 120)
            {
                _autoCacheDone = true;
                TryExportSpriteCache(auto: true);
            }

            _framesSinceFpsTick++;
            if (_fpsClock.Elapsed.TotalSeconds >= 1.0)
            {
                _currentFps = _framesSinceFpsTick / _fpsClock.Elapsed.TotalSeconds;
                _framesSinceFpsTick = 0;
                _fpsClock.Restart();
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

        private void ExportSpriteCacheNow() => TryExportSpriteCache(auto: false);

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
            base.OnFormClosing(e);
        }
    }
}
