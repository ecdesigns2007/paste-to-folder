// Paste to Folder - paste a clipboard image straight into an Explorer folder as a PNG file.
//
// Opening a downloaded copy offers to install it (see Installer). The installed copy has two ways in:
//   * Tray mode (no args): a low-level keyboard hook catches Ctrl+V while an Explorer window or the
//     Desktop has focus AND the clipboard holds an image (not files). The keystroke is swallowed and a
//     small "name it / save to" popup appears. Every other Ctrl+V passes through untouched.
//   * --save "<folder>": used by the right-click "Paste image here" menu entry.
//
// Built with the .NET Framework 4 csc.exe that ships with Windows (C# 5 - no $"", ?., out var).
// Keep string literals ASCII: that csc reads BOM-less source in the system codepage.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Paste to Folder")]
[assembly: System.Reflection.AssemblyProduct("Paste to Folder")]
[assembly: System.Reflection.AssemblyCopyright("Copyright (c) 2026 Eric Cronin")]
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]

namespace PasteToFolder
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "";

            if (cmd == "--write-icon" && args.Length > 1)
            {
                AppIcon.WriteIco(args[1]);
                return 0;
            }
            if (cmd == "--diag")
            {
                ExplorerFolder.Diagnose();
                return 0;
            }
            if (cmd == "--show-menu")
            {
                // Dev aid: pops the tray menu at the mouse so it can be screenshotted without clicking the tray.
                using (var host = new Form { ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(1, 1) })
                {
                    host.Show();
                    TrayMenu.Build(Settings.Load(), delegate { }).Show(host, host.PointToClient(Cursor.Position));
                }
                return 0;
            }
            if (cmd == "--save" && args.Length > 1)
            {
                // %V for a drive root arrives as C:" because the trailing \" reads as an escaped quote.
                string folder = args[1].Trim().TrimEnd('"');
                if (folder.Length == 2 && folder[1] == ':') folder += "\\";
                Saver.Run(folder, Settings.Load(), null);
                return 0;
            }

            bool quiet = Array.IndexOf(args, "--quiet") >= 0;
            if (cmd == "--uninstall") return Installer.RunUninstall(quiet);
            if (cmd == "--install" || !Installer.IsInstalledCopy) return Installer.RunInstall(quiet);

            bool firstInstance;
            using (var mutex = new Mutex(true, @"Local\PasteToFolder.Tray", out firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("Paste to Folder is already running - look for it in the system tray.",
                        "Paste to Folder", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.Run(new TrayApp(cmd == "--welcome"));
            }
            return 0;
        }
    }

    // ---------------------------------------------------------------- tray app

    class TrayApp : ApplicationContext
    {
        readonly Settings settings = Settings.Load();
        readonly Control invoker = new Control();
        readonly NotifyIcon tray;
        readonly KeyboardHook hook;
        readonly EventWaitHandle quit = new EventWaitHandle(false, EventResetMode.AutoReset, Installer.QuitEvent);
        volatile bool busy;

        public TrayApp(bool welcome)
        {
            IntPtr forceHandle = invoker.Handle; // BeginInvoke needs a real window handle on this thread

            tray = new NotifyIcon
            {
                Icon = AppIcon.Small,
                Text = "Paste to Folder - Ctrl+V saves clipboard images",
                ContextMenu = TrayMenu.Build(settings, delegate { ExitThread(); }),
                Visible = true
            };

            if (settings.IsNew) settings.Save();
            if (welcome)
                tray.ShowBalloonTip(6000, "Paste to Folder is running",
                    "Take a screenshot, click into any folder, press Ctrl+V.", ToolTipIcon.Info);

            // Setup signals this so an update or uninstall can close the app cleanly.
            ThreadPool.RegisterWaitForSingleObject(quit, delegate
            {
                invoker.BeginInvoke((MethodInvoker)delegate { ExitThread(); });
            }, null, Timeout.Infinite, true);

            hook = new KeyboardHook(OnCtrlV);
        }

        // Runs on the hook thread - must stay fast. Returns true to swallow the keystroke.
        bool OnCtrlV()
        {
            IntPtr fg = Native.GetForegroundWindow();
            bool desktop;
            if (!Detector.IsFolderWindow(fg, out desktop)) return false;
            if (!Detector.ClipboardHasImage()) return false;
            if (!Detector.FocusIsFileView(fg)) return false;

            if (!busy)
            {
                busy = true;
                invoker.BeginInvoke((MethodInvoker)delegate { HandlePaste(fg, desktop); });
            }
            return true;
        }

        void HandlePaste(IntPtr window, bool desktop)
        {
            try
            {
                string folder;
                bool ambiguous = false;
                if (desktop) folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                else folder = ExplorerFolder.Get(window, out ambiguous);

                if (ambiguous)
                {
                    tray.ShowBalloonTip(5000, "Paste to Folder",
                        "Couldn't tell which tab is showing, so nothing was saved. Right-click in the folder and use \"Paste image here\" instead.",
                        ToolTipIcon.Warning);
                    return;
                }
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                {
                    Log.Write("No filesystem folder for this window (got: " + (folder ?? "null") + ")");
                    tray.ShowBalloonTip(4000, "Paste to Folder",
                        "This location isn't a regular folder (e.g. Home or This PC), so there's nowhere to save the image.",
                        ToolTipIcon.Warning);
                    return;
                }
                Saver.Run(folder, settings, tray);
            }
            catch (Exception ex)
            {
                Log.Write("Paste failed: " + ex);
                tray.ShowBalloonTip(4000, "Paste to Folder", "Couldn't save the image: " + ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                busy = false;
            }
        }

        protected override void ExitThreadCore()
        {
            tray.Visible = false;
            tray.Dispose();
            base.ExitThreadCore();
        }
    }

    // Native Win32 menu (not ContextMenuStrip): Windows 11 draws it with rounded corners and system spacing,
    // and uxtheme can switch it to dark to match the taskbar.
    static class TrayMenu
    {
        public static ContextMenu Build(Settings settings, EventHandler onExit)
        {
            var header = new MenuItem("Paste to Folder  \u00B7  Ctrl+V in a folder saves the image") { Enabled = false };
            var ask = new MenuItem("Ask for a file name", delegate
            {
                settings.AskForName = !settings.AskForName;
                settings.Save();
            });
            var rightClick = new MenuItem("Show \"Paste image here\" on right-click", delegate
            {
                if (ShellIntegration.MenuInstalled) ShellIntegration.RemoveMenu(); else ShellIntegration.InstallMenu();
            });
            var startup = new MenuItem("Start with Windows", delegate
            {
                ShellIntegration.SetStartup(!ShellIntegration.StartupEnabled);
            });

            var menu = new ContextMenu(new[]
            {
                header, new MenuItem("-"), ask, rightClick, startup, new MenuItem("-"), new MenuItem("Exit", onExit)
            });
            menu.Popup += delegate
            {
                ask.Checked = settings.AskForName;
                rightClick.Checked = ShellIntegration.MenuInstalled;
                startup.Checked = ShellIntegration.StartupEnabled;
                Theme.ApplyToMenus(Theme.TaskbarIsDark());
            };
            return menu;
        }
    }

    // ---------------------------------------------------------------- keyboard hook

    class KeyboardHook
    {
        readonly Func<bool> onCtrlV;
        readonly Native.LowLevelKeyboardProc proc; // held in a field so the GC never collects the callback
        IntPtr handle;

        public KeyboardHook(Func<bool> onCtrlV)
        {
            this.onCtrlV = onCtrlV;
            proc = Callback;
            // Own thread + message loop, so a busy UI thread (dialog, COM call into Explorer) never
            // delays keystrokes system-wide or gets the hook silently removed by Windows.
            var thread = new Thread(Loop) { IsBackground = true, Name = "PasteToFolder keyboard hook" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        void Loop()
        {
            handle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            if (handle == IntPtr.Zero) Log.Write("SetWindowsHookEx failed: " + Marshal.GetLastWin32Error());
            Application.Run();
        }

        IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && (int)wParam == Native.WM_KEYDOWN && Marshal.ReadInt32(lParam) == 'V' && Native.OnlyCtrlHeld())
            {
                bool swallow = false;
                try { swallow = onCtrlV(); }
                catch (Exception ex) { Log.Write("Hook error: " + ex.Message); }
                if (swallow) return (IntPtr)1;
            }
            return Native.CallNextHookEx(handle, nCode, wParam, lParam);
        }
    }

    // ---------------------------------------------------------------- should we handle this Ctrl+V?

    static class Detector
    {
        static readonly uint CF_PNG = Native.RegisterClipboardFormat("PNG");

        public static bool IsFolderWindow(IntPtr hwnd, out bool desktop)
        {
            string cls = Native.ClassOf(hwnd);
            desktop = cls == "Progman" ||
                      (cls == "WorkerW" && Native.FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero);
            return desktop || cls == "CabinetWClass";
        }

        public static bool ClipboardHasImage()
        {
            // Real files on the clipboard: let Explorer do its normal paste.
            if (Native.IsClipboardFormatAvailable(Native.CF_HDROP)) return false;
            return Native.IsClipboardFormatAvailable(Native.CF_DIB)
                || Native.IsClipboardFormatAvailable(Native.CF_DIBV5)
                || Native.IsClipboardFormatAvailable(Native.CF_BITMAP)
                || (CF_PNG != 0 && Native.IsClipboardFormatAvailable(CF_PNG));
        }

        // Only act when the file list has focus - not the address bar, search box or a rename box.
        public static bool FocusIsFileView(IntPtr fg)
        {
            var info = new Native.GUITHREADINFO();
            info.cbSize = Marshal.SizeOf(info);
            uint tid = Native.GetWindowThreadProcessId(fg, IntPtr.Zero);
            if (!Native.GetGUIThreadInfo(tid, ref info) || info.hwndFocus == IntPtr.Zero) return true;

            string cls = Native.ClassOf(info.hwndFocus);
            switch (cls)
            {
                case "DirectUIHWND":
                case "SysListView32":
                case "SHELLDLL_DefView":
                case "CabinetWClass":
                case "ShellTabWindowClass":
                case "Progman":
                case "WorkerW":
                    return true;
            }
            Log.Write("Ctrl+V passed through to Explorer: focus is on '" + cls + "'");
            return false;
        }
    }

    // ---------------------------------------------------------------- which folder is that Explorer window showing?

    static class ExplorerFolder
    {
        static readonly Guid SID_STopLevelBrowser = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");

        // Returns the folder shown in the window's visible tab. Never guesses: if the visible tab can't be
        // identified and the tabs show different folders, returns null with ambiguous = true.
        public static string Get(IntPtr explorerWindow, out bool ambiguous)
        {
            ambiguous = false;
            // Windows 11 tabs: every tab is its own shell window sharing the frame's HWND. The first
            // ShellTabWindowClass child in z-order is the visible tab.
            IntPtr activeTab = Native.FindWindowEx(explorerWindow, IntPtr.Zero, "ShellTabWindowClass", null);
            var candidates = new List<string>(); // null entry = a tab whose path couldn't be read

            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            try
            {
                foreach (dynamic w in shell.Windows())
                {
                    if (w == null) continue;
                    try
                    {
                        long hwnd = Convert.ToInt64(w.HWND);
                        if (new IntPtr(hwnd) != explorerWindow) continue;

                        bool isActive = false;
                        try { isActive = activeTab != IntPtr.Zero && TabOf((object)w) == activeTab; }
                        catch { }

                        string path = null;
                        try { path = w.Document.Folder.Self.Path; }
                        catch { }

                        if (isActive) return path;
                        candidates.Add(path);
                    }
                    catch { }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(shell);
            }

            // Visible tab not identified. Only safe when every tab shows the same (readable) folder,
            // which also covers the ordinary single-tab window.
            if (candidates.Count > 0 && candidates[0] != null &&
                candidates.TrueForAll(p => string.Equals(p, candidates[0], StringComparison.OrdinalIgnoreCase)))
                return candidates[0];

            if (candidates.Count > 1)
            {
                ambiguous = true;
                Log.Write("Couldn't identify the visible tab among " + candidates.Count + " tabs (activeTab=" +
                          activeTab.ToInt64().ToString("X") + ") - refusing to guess");
            }
            return null;
        }

        static IntPtr TabOf(object window)
        {
            var sp = window as Native.IServiceProvider;
            if (sp == null) return IntPtr.Zero;
            Guid sid = SID_STopLevelBrowser, iid = typeof(Native.IShellBrowser).GUID;
            object browser;
            if (sp.QueryService(ref sid, ref iid, out browser) != 0 || browser == null) return IntPtr.Zero;
            IntPtr hwnd;
            ((Native.IShellBrowser)browser).GetWindow(out hwnd);
            return hwnd;
        }

        // --diag: write every open Explorer window/tab and its path to the log.
        public static void Diagnose()
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            foreach (dynamic w in shell.Windows())
            {
                if (w == null) continue;
                try
                {
                    var frame = new IntPtr(Convert.ToInt64(w.HWND));
                    IntPtr active = Native.FindWindowEx(frame, IntPtr.Zero, "ShellTabWindowClass", null);
                    IntPtr tab = TabOf((object)w);
                    string path = w.Document.Folder.Self.Path;
                    Log.Write(string.Format("diag: frame={0:X} class={1} tab={2:X} activeTab={3:X} path={4}",
                        frame.ToInt64(), Native.ClassOf(frame), tab.ToInt64(), active.ToInt64(), path));
                }
                catch (Exception ex) { Log.Write("diag: " + ex.Message); }
            }

            // Run the real resolver against every open Explorer frame.
            for (IntPtr frame = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "CabinetWClass", null);
                 frame != IntPtr.Zero;
                 frame = Native.FindWindowEx(IntPtr.Zero, frame, "CabinetWClass", null))
            {
                bool ambiguous;
                string resolved = Get(frame, out ambiguous);
                Log.Write(string.Format("diag: frame={0:X} resolves to {1}{2}", frame.ToInt64(), resolved ?? "(null)", ambiguous ? " [ambiguous]" : ""));
            }
            Log.Write("diag: clipboard has image = " + Detector.ClipboardHasImage());
        }
    }

    // ---------------------------------------------------------------- saving

    static class Saver
    {
        public static void Run(string folder, Settings settings, NotifyIcon tray)
        {
            ClipImage clip = ClipImage.Read();
            if (clip == null)
            {
                Tell(tray, "There's no image on the clipboard.", ToolTipIcon.Info);
                return;
            }

            using (clip)
            {
                string defaultName = "Screenshot " + DateTime.Now.ToString("yyyy-MM-dd 'at' h.mm.ss tt", CultureInfo.InvariantCulture);
                string path;
                if (settings.AskForName)
                {
                    using (var dlg = new SaveForm(folder, defaultName, clip.Image))
                    {
                        if (dlg.ShowDialog() != DialogResult.OK) return;
                        path = dlg.ChosenPath;
                    }
                }
                else
                {
                    path = Unique(folder, defaultName);
                }

                try
                {
                    clip.Save(path);
                    Log.Write("Saved " + path);
                    if (!settings.AskForName) Tell(tray, "Saved " + Path.GetFileName(path), ToolTipIcon.None);
                }
                catch (Exception ex)
                {
                    Log.Write("Save failed for " + path + ": " + ex.Message);
                    Tell(tray, "Couldn't save " + Path.GetFileName(path) + ": " + ex.Message, ToolTipIcon.Error);
                }
            }
        }

        static string Unique(string folder, string name)
        {
            string path = Path.Combine(folder, name + ".png");
            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(folder, name + " (" + i + ").png");
            return path;
        }

        static void Tell(NotifyIcon tray, string message, ToolTipIcon icon)
        {
            if (tray != null)
                tray.ShowBalloonTip(3000, "Paste to Folder", message, icon);
            else if (icon == ToolTipIcon.Error || icon == ToolTipIcon.Info)
                MessageBox.Show(message, "Paste to Folder", MessageBoxButtons.OK,
                    icon == ToolTipIcon.Error ? MessageBoxIcon.Error : MessageBoxIcon.Information);
        }
    }

    class ClipImage : IDisposable
    {
        byte[] png; // the source's own PNG bytes when it offered them - saved as-is, no re-encode
        public Image Image { get; private set; }

        public static ClipImage Read()
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    IDataObject data = Clipboard.GetDataObject();
                    if (data == null) return null;

                    if (data.GetDataPresent("PNG"))
                    {
                        var ms = data.GetData("PNG") as MemoryStream;
                        if (ms != null)
                        {
                            var result = new ClipImage { png = ms.ToArray() };
                            result.Image = Image.FromStream(new MemoryStream(result.png));
                            return result;
                        }
                    }

                    Image img = Clipboard.GetImage();
                    return img == null ? null : new ClipImage { Image = img };
                }
                catch (ExternalException)
                {
                    Thread.Sleep(100); // another app has the clipboard open
                }
            }
            return null;
        }

        public void Save(string path)
        {
            if (png != null) File.WriteAllBytes(path, png);
            else Image.Save(path, ImageFormat.Png);
        }

        public void Dispose()
        {
            if (Image != null) Image.Dispose();
        }
    }

    // ---------------------------------------------------------------- the popup (Windows 11 ContentDialog look)

    class SaveForm : Form
    {
        readonly string folder;
        readonly Theme theme = Theme.ForApps();
        readonly FieldBox nameField;
        readonly Label status;
        readonly FluentButton save;
        bool confirmReplace;
        public string ChosenPath { get; private set; }

        public SaveForm(string folder, string defaultName, Image preview)
        {
            this.folder = folder;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 10F);
            Text = "Save clipboard image";
            Icon = AppIcon.Small;
            BackColor = theme.Content;
            ForeColor = theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle; // FixedDialog hides the caption icon
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = true;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(460, 282);

            var pic = new PreviewBox(theme, preview) { Bounds = new Rectangle(24, 20, 136, 102) };

            var saveTo = MakeLabel("Save to", theme.SubText, new Font("Segoe UI", 9F), new Rectangle(176, 22, 260, 18));
            var folderLabel = MakeLabel(new DirectoryInfo(folder).Name, theme.Text, new Font("Segoe UI Semibold", 13F), new Rectangle(175, 42, 261, 30));
            var pathLabel = MakeLabel(folder, theme.SubText, new Font("Segoe UI", 9F), new Rectangle(176, 74, 260, 36));
            var tip = new ToolTip();
            tip.SetToolTip(folderLabel, folder);
            tip.SetToolTip(pathLabel, folder);

            var nameHeader = MakeLabel("File name", theme.Text, Font, new Rectangle(24, 136, 412, 20));
            nameField = new FieldBox(theme, defaultName, ".png") { Bounds = new Rectangle(24, 160, 412, 34), TabIndex = 0 };
            nameField.Box.TextChanged += delegate { ResetReplace(); };
            status = MakeLabel("", theme.Warning, new Font("Segoe UI", 9F), new Rectangle(24, 198, 412, 18));

            // Footer: buttons are 108x32 visible; the control is 3px larger each side to hold the focus ring.
            var footer = new Footer(theme) { Dock = DockStyle.Bottom, Height = 62 };
            save = new FluentButton(theme, true, "Save") { Bounds = new Rectangle(209, 12, 114, 38), TabIndex = 1 };
            var cancel = new FluentButton(theme, false, "Cancel") { Bounds = new Rectangle(325, 12, 114, 38), TabIndex = 2, DialogResult = DialogResult.Cancel };
            save.Click += OnSave;
            footer.Controls.Add(save);
            footer.Controls.Add(cancel);
            AcceptButton = save;
            CancelButton = cancel;

            Controls.AddRange(new Control[] { nameField, pic, saveTo, folderLabel, pathLabel, nameHeader, status, footer });
            ResumeLayout(false);
            PerformLayout();
        }

        Label MakeLabel(string text, Color color, Font font, Rectangle bounds)
        {
            return new Label
            {
                Text = text,
                ForeColor = color,
                BackColor = theme.Content,
                Font = font,
                AutoEllipsis = true,
                UseMnemonic = false,
                Bounds = bounds
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.StyleTitleBar(Handle, theme.Dark, theme.Content);
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // Open just under the mouse, kept on the same screen.
            Point cursor = Cursor.Position;
            Rectangle area = Screen.FromPoint(cursor).WorkingArea;
            int x = Math.Max(area.Left, Math.Min(cursor.X - Width / 2, area.Right - Width));
            int y = Math.Max(area.Top, Math.Min(cursor.Y - 40, area.Bottom - Height));
            Location = new Point(x, y);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.ForceForeground(Handle);
            nameField.Box.Focus();
            nameField.Box.SelectAll();
        }

        void ResetReplace()
        {
            if (!confirmReplace) return;
            confirmReplace = false;
            status.Text = "";
            save.Text = "Save";
        }

        void OnSave(object sender, EventArgs e)
        {
            string name = nameField.Box.Text.Trim();
            if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c.ToString(), "");
            name = name.Trim().TrimEnd('.');
            if (name.Length == 0)
            {
                System.Media.SystemSounds.Beep.Play();
                nameField.Box.Focus();
                return;
            }

            string path = Path.Combine(folder, name + ".png");
            if (File.Exists(path) && !confirmReplace)
            {
                // Inline confirm instead of a (non-themed) MessageBox: second press replaces.
                confirmReplace = true;
                status.Text = "\"" + name + ".png\" already exists here. Replace it, or change the name.";
                save.Text = "Replace";
                nameField.Box.Focus();
                return;
            }

            ChosenPath = path;
            DialogResult = DialogResult.OK;
        }
    }

    // Install / update / uninstall window. The action runs when the main button is pressed; if it throws, the
    // message is shown and the window stays open.
    class SetupForm : Form
    {
        readonly Theme theme = Theme.ForApps();
        readonly Label status;
        readonly FluentButton go;
        readonly Action action;

        public SetupForm(string heading, string detail, string button, Action action, params CheckBox[] options)
        {
            this.action = action;

            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Segoe UI", 10F);
            Text = "Paste to Folder";
            Icon = AppIcon.Small;
            BackColor = theme.Content;
            ForeColor = theme.Text;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            Controls.Add(new PictureBox
            {
                Image = AppIcon.Draw((int)Math.Round(56 * Theme.Scale)),
                SizeMode = PictureBoxSizeMode.Zoom,
                Bounds = new Rectangle(24, 20, 56, 56)
            });
            Controls.Add(MakeLabel(heading, theme.Text, new Font("Segoe UI Semibold", 13F), new Rectangle(95, 18, 345, 30)));
            Controls.Add(MakeLabel(detail, theme.SubText, new Font("Segoe UI", 9.5F), new Rectangle(96, 50, 344, 58)));

            int y = 116;
            for (int i = 0; i < options.Length; i++, y += 32)
            {
                options[i].Bounds = new Rectangle(96, y, 344, 28);
                options[i].TabIndex = i + 2;
                Controls.Add(options[i]);
            }
            status = MakeLabel("", theme.Warning, new Font("Segoe UI", 9F), new Rectangle(24, y + 2, 416, 34));
            Controls.Add(status);

            var footer = new Footer(theme) { Dock = DockStyle.Bottom, Height = 62, TabIndex = 0 };
            go = new FluentButton(theme, true, button) { Bounds = new Rectangle(213, 12, 114, 38), TabIndex = 0 };
            var cancel = new FluentButton(theme, false, "Cancel") { Bounds = new Rectangle(329, 12, 114, 38), TabIndex = 1, DialogResult = DialogResult.Cancel };
            go.Click += OnGo;
            footer.Controls.Add(go);
            footer.Controls.Add(cancel);
            Controls.Add(footer);
            AcceptButton = go;
            CancelButton = cancel;
            ClientSize = new Size(464, y + 38 + 62);
            ResumeLayout(false);
            PerformLayout();
        }

        Label MakeLabel(string text, Color color, Font font, Rectangle bounds)
        {
            return new Label { Text = text, ForeColor = color, BackColor = theme.Content, Font = font, UseMnemonic = false, Bounds = bounds };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.StyleTitleBar(Handle, theme.Dark, theme.Content);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Native.ForceForeground(Handle);
            go.Focus();
        }

        void OnGo(object sender, EventArgs e)
        {
            go.Enabled = false;
            status.Text = "Working...";
            status.Update();
            try
            {
                action();
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex)
            {
                Log.Write("Setup failed: " + ex);
                status.Text = "That didn't work: " + ex.Message;
                go.Enabled = true;
            }
        }
    }

    class FluentCheckBox : CheckBox
    {
        readonly Theme theme;

        public FluentCheckBox(string text, bool isChecked)
        {
            theme = Theme.ForApps();
            Text = text;
            Checked = isChecked;
            AutoSize = false;
            UseMnemonic = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(theme.Content);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Scale, size = 18 * s, x = 3 * s, y = (Height - size) / 2;
            using (GraphicsPath box = Shapes.RoundRect(new RectangleF(x, y, size, size), 4 * s))
            using (var fill = new SolidBrush(Checked ? theme.Accent : theme.FieldFill))
            using (var border = new Pen(Checked ? theme.Accent : theme.FieldBottom))
            {
                g.FillPath(fill, box);
                g.DrawPath(border, box);
            }
            if (Checked)
                using (var pen = new Pen(theme.OnAccent, 1.6f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(pen, new[] { new PointF(x + 4.5f * s, y + 9.2f * s), new PointF(x + 7.7f * s, y + 12.4f * s), new PointF(x + 13.5f * s, y + 6 * s) });
            if (Focused && ShowFocusCues)
                using (GraphicsPath ring = Shapes.RoundRect(new RectangleF(x - 2 * s, y - 2 * s, size + 4 * s, size + 4 * s), 5 * s))
                using (var pen = new Pen(theme.Text, 1.5f * s))
                    g.DrawPath(pen, ring);
            int left = (int)(x + size + 9 * s);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(left, 0, Width - left, Height), theme.Text, theme.Content,
                TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    class Footer : Panel
    {
        readonly Theme theme;

        public Footer(Theme theme)
        {
            this.theme = theme;
            BackColor = theme.Footer;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(theme.Divider)) e.Graphics.DrawLine(pen, 0, 0, Width, 0);
        }
    }

    class FluentButton : Control, IButtonControl
    {
        readonly Theme theme;
        readonly bool primary;
        bool hover, pressed;

        public DialogResult DialogResult { get; set; }

        public FluentButton(Theme theme, bool primary, string text)
        {
            this.theme = theme;
            this.primary = primary;
            Text = text;
            TabStop = true;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardClick, true);
        }

        public void NotifyDefault(bool value) { }

        public void PerformClick()
        {
            if (CanSelect) OnClick(EventArgs.Empty);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            Form form = FindForm();
            if (form != null && DialogResult != DialogResult.None) form.DialogResult = DialogResult;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { pressed = true; Invalidate(); }
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && pressed) { pressed = false; Invalidate(); PerformClick(); }
            base.OnKeyUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Scale;
            float inset = 3 * s;
            var body = new RectangleF(inset, inset, Width - 2 * inset - 1, Height - 2 * inset - 1);

            Color fill, text;
            if (primary)
            {
                fill = pressed ? theme.AccentPressed : hover ? theme.AccentHover : theme.Accent;
                text = theme.OnAccent;
            }
            else
            {
                fill = pressed ? theme.ButtonPressed : hover ? theme.ButtonHover : theme.ButtonFill;
                text = pressed ? theme.SubText : theme.Text;
            }

            using (GraphicsPath p = Shapes.RoundRect(body, 4 * s))
            using (var b = new SolidBrush(fill))
            {
                g.FillPath(b, p);
                if (!primary)
                    using (var pen = new Pen(theme.ButtonBorder)) g.DrawPath(pen, p);
            }

            if (Focused && ShowFocusCues)
                using (GraphicsPath ring = Shapes.RoundRect(new RectangleF(s, s, Width - 2 * s - 1, Height - 2 * s - 1), 6 * s))
                using (var pen = new Pen(theme.Text, 2 * s))
                    g.DrawPath(pen, ring);

            TextRenderer.DrawText(g, Text, Font, Rectangle.Round(body), text, fill,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    // Borderless TextBox inside a painted Fluent text field: rounded, bottom stroke turns accent on focus.
    class FieldBox : Control
    {
        const TextFormatFlags SuffixFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        readonly Theme theme;
        readonly string suffix;
        public readonly TextBox Box;

        public FieldBox(Theme theme, string text, string suffix)
        {
            this.theme = theme;
            this.suffix = suffix;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.IBeam;

            Box = new TextBox { BorderStyle = BorderStyle.None, Text = text, BackColor = theme.FieldFill, ForeColor = theme.Text };
            Box.GotFocus += delegate { Box.BackColor = theme.FieldFillFocus; Invalidate(); };
            Box.LostFocus += delegate { Box.BackColor = theme.FieldFill; Invalidate(); };
            Controls.Add(Box);
        }

        // OnLayout places the TextBox in device pixels; letting the form's DPI autoscale also scale it double-counts.
        protected override bool ScaleChildren { get { return false; } }

        int Pad { get { return (int)Math.Round(11 * Theme.Scale); } }
        int SuffixWidth { get { return TextRenderer.MeasureText(suffix, Font, Size.Empty, SuffixFlags).Width; } }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            Box.Focus();
            base.OnMouseDown(e);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            Box.SetBounds(Pad, (Height - Box.Height) / 2, Width - Pad * 2 - SuffixWidth - 4, Box.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Theme.Scale;
            bool focused = Box.Focused;

            using (GraphicsPath p = Shapes.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 4 * s))
            {
                using (var b = new SolidBrush(focused ? theme.FieldFillFocus : theme.FieldFill)) g.FillPath(b, p);
                using (var pen = new Pen(theme.FieldBorder)) g.DrawPath(pen, p);

                g.SmoothingMode = SmoothingMode.None;
                using (var clip = new Region(p))
                {
                    g.Clip = clip;
                    float h = focused ? 2 * s : 1;
                    using (var b = new SolidBrush(focused ? theme.Accent : theme.FieldBottom))
                        g.FillRectangle(b, 0, Height - 1 - h, Width, h + 1);
                    g.ResetClip();
                }
            }

            // Baseline-align the suffix with the TextBox's own text.
            var suffixRect = new Rectangle(Width - Pad - SuffixWidth, Box.Top + 1, SuffixWidth, Box.Height);
            TextRenderer.DrawText(g, suffix, Font, suffixRect, theme.SubText, SuffixFlags);
        }
    }

    // Image scaled to fit (never upscaled) on a soft card with rounded, anti-aliased corners.
    class PreviewBox : Control
    {
        readonly Theme theme;
        readonly Image image;

        public PreviewBox(Theme theme, Image image)
        {
            this.theme = theme;
            this.image = image;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(Parent.BackColor);
            float s = Theme.Scale;

            using (var canvas = new Bitmap(Width, Height))
            {
                using (Graphics cg = Graphics.FromImage(canvas))
                {
                    cg.Clear(theme.PreviewBack);
                    cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float pad = 8 * s;
                    float scale = Math.Min(1f, Math.Min((Width - 2 * pad) / image.Width, (Height - 2 * pad) / image.Height));
                    float w = image.Width * scale, h = image.Height * scale;
                    var dest = new RectangleF((Width - w) / 2, (Height - h) / 2, w, h);
                    cg.DrawImage(image, dest);
                    using (var pen = new Pen(Color.FromArgb(theme.Dark ? 40 : 28, theme.Dark ? Color.White : Color.Black)))
                        cg.DrawRectangle(pen, dest.X, dest.Y, dest.Width - 1, dest.Height - 1);
                }

                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath p = Shapes.RoundRect(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 6 * s))
                using (var brush = new TextureBrush(canvas))
                using (var pen = new Pen(theme.Divider))
                {
                    g.FillPath(brush, p);
                    g.DrawPath(pen, p);
                }
            }
        }
    }

    // ---------------------------------------------------------------- theme (follows Windows light/dark + accent)

    class Theme
    {
        public bool Dark;
        public Color Content, Footer, Divider, Text, SubText, Warning, PreviewBack;
        public Color FieldFill, FieldFillFocus, FieldBorder, FieldBottom;
        public Color Accent, AccentHover, AccentPressed, OnAccent;
        public Color ButtonFill, ButtonHover, ButtonPressed, ButtonBorder;

        const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        static float scale;

        // System DPI scale (the process is system-DPI-aware).
        public static float Scale
        {
            get
            {
                if (scale == 0)
                    using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
                return scale;
            }
        }

        public static Theme ForApps() { return Create(IsDark("AppsUseLightTheme")); }
        public static bool TaskbarIsDark() { return IsDark("SystemUsesLightTheme"); }

        // PASTETOFOLDER_THEME=dark|light overrides the system setting (for testing).
        static bool IsDark(string value)
        {
            string forced = Environment.GetEnvironmentVariable("PASTETOFOLDER_THEME");
            if (forced == "dark") return true;
            if (forced == "light") return false;
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(PersonalizeKey))
                {
                    object v = k == null ? null : k.GetValue(value);
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        static Theme Create(bool dark)
        {
            var t = new Theme { Dark = dark };
            t.Accent = AccentColor(dark);
            if (dark)
            {
                t.Content = Rgb(0x2B2B2B); t.Footer = Rgb(0x202020); t.Divider = Rgb(0x1A1A1A);
                t.Text = Rgb(0xFFFFFF); t.SubText = Rgb(0xC5C5C5); t.Warning = Rgb(0xFCE100); t.PreviewBack = Rgb(0x1F1F1F);
                t.FieldFill = Rgb(0x373737); t.FieldFillFocus = Rgb(0x1F1F1F); t.FieldBorder = Rgb(0x3F3F3F); t.FieldBottom = Rgb(0x9A9A9A);
                t.ButtonFill = Rgb(0x2D2D2D); t.ButtonHover = Rgb(0x323232); t.ButtonPressed = Rgb(0x272727); t.ButtonBorder = Rgb(0x3A3A3A);
                t.OnAccent = Color.Black;
            }
            else
            {
                t.Content = Rgb(0xFFFFFF); t.Footer = Rgb(0xF3F3F3); t.Divider = Rgb(0xE5E5E5);
                t.Text = Rgb(0x1A1A1A); t.SubText = Rgb(0x5D5D5D); t.Warning = Rgb(0x9D5D00); t.PreviewBack = Rgb(0xF3F3F3);
                t.FieldFill = Rgb(0xFBFBFB); t.FieldFillFocus = Rgb(0xFFFFFF); t.FieldBorder = Rgb(0xE5E5E5); t.FieldBottom = Rgb(0x8A8A8A);
                t.ButtonFill = Rgb(0xFBFBFB); t.ButtonHover = Rgb(0xF6F6F6); t.ButtonPressed = Rgb(0xF0F0F0); t.ButtonBorder = Rgb(0xDCDCDC);
                t.OnAccent = Color.White;
            }
            t.AccentHover = Blend(t.Accent, t.Footer, 0.9f);
            t.AccentPressed = Blend(t.Accent, t.Footer, 0.8f);
            return t;
        }

        // Windows 11 uses AccentDark1 for accent buttons in light mode and AccentLight2 in dark mode.
        static Color AccentColor(bool dark)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
                {
                    var palette = k == null ? null : k.GetValue("AccentPalette") as byte[];
                    if (palette != null && palette.Length >= 32)
                    {
                        int i = (dark ? 1 : 4) * 4;
                        return Color.FromArgb(palette[i], palette[i + 1], palette[i + 2]);
                    }
                }
            }
            catch { }
            return dark ? Rgb(0x60CDFF) : Rgb(0x005FB8);
        }

        static Color Rgb(int rgb) { return Color.FromArgb((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF); }

        static Color Blend(Color a, Color b, float amountOfA)
        {
            return Color.FromArgb(
                (int)(a.R * amountOfA + b.R * (1 - amountOfA)),
                (int)(a.G * amountOfA + b.G * (1 - amountOfA)),
                (int)(a.B * amountOfA + b.B * (1 - amountOfA)));
        }

        // Undocumented but stable since Windows 10 1903: uxtheme ordinals 135/136 switch native menus dark/light.
        public static void ApplyToMenus(bool dark)
        {
            if (Native.WindowsBuild() < 18362) return;
            try
            {
                Native.SetPreferredAppMode(dark ? 2 : 3); // ForceDark : ForceLight
                Native.FlushMenuThemes();
            }
            catch { }
        }
    }

    static class Shapes
    {
        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Max(radius * 2, 0.5f);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    // ---------------------------------------------------------------- settings, registry, log

    class Settings
    {
        public bool AskForName = true;
        public bool IsNew;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PasteToFolder"); }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            if (!File.Exists(FilePath)) { s.IsNew = true; return s; }
            try
            {
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    string[] kv = line.Split(new[] { '=' }, 2);
                    if (kv.Length == 2 && kv[0].Trim() == "AskForName")
                        s.AskForName = kv[1].Trim().ToLowerInvariant() != "false";
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, "AskForName=" + (AskForName ? "true" : "false") + Environment.NewLine);
                IsNew = false;
            }
            catch { }
        }
    }

    // Per-user install, no admin: the downloaded exe copies itself to LocalAppData\Programs and registers with
    // Settings > Apps. Opening a newer exe updates it. "--install --quiet" and "--uninstall --quiet" skip the window.
    static class Installer
    {
        public const string QuitEvent = @"Local\PasteToFolder.Quit";
        const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PasteToFolder";

        static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\PasteToFolder"); }
        }
        public static string InstalledExe { get { return Path.Combine(Dir, "PasteToFolder.exe"); } }
        public static bool IsInstalledCopy
        {
            get { return string.Equals(Application.ExecutablePath, InstalledExe, StringComparison.OrdinalIgnoreCase); }
        }
        static string Shortcut
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Paste to Folder.lnk"); }
        }
        static string Version
        {
            get { return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(3); }
        }

        public static int RunInstall(bool quiet)
        {
            // Keep the user's current choices on an update; a first install defaults to both on.
            bool installed = File.Exists(InstalledExe);
            bool fresh = !installed && Settings.Load().IsNew;
            bool startup = fresh || ShellIntegration.StartupEnabled;
            bool menu = fresh || ShellIntegration.MenuInstalled;

            if (quiet) return Quietly(delegate { Install(startup, menu, false); });

            string heading = "Install Paste to Folder";
            string detail = "Press Ctrl+V in any folder to save a screenshot or copied image there. Installs just for you, no admin needed.";
            string button = "Install";
            if (installed)
            {
                string old = FileVersionInfo.GetVersionInfo(InstalledExe).ProductVersion ?? "?";
                if (old.EndsWith(".0") && old.Split('.').Length == 4) old = old.Substring(0, old.Length - 2);
                bool same = old == Version;
                heading = same ? "Reinstall Paste to Folder" : "Update Paste to Folder";
                detail = same ? "Version " + Version + " is already installed. Your settings are kept."
                              : "Version " + old + " will be replaced with version " + Version + ". Your settings are kept.";
                button = same ? "Reinstall" : "Update";
            }

            var startupBox = new FluentCheckBox("Start with Windows", startup);
            var menuBox = new FluentCheckBox("Add \"Paste image here\" to the right-click menu", menu);
            Show(new SetupForm(heading, detail, button,
                delegate { Install(startupBox.Checked, menuBox.Checked, true); }, startupBox, menuBox));
            return 0;
        }

        public static int RunUninstall(bool quiet)
        {
            if (quiet) return Quietly(Uninstall);
            Show(new SetupForm("Uninstall Paste to Folder?",
                "This removes the app and its settings. Images you've saved stay where they are.", "Uninstall", Uninstall));
            return 0;
        }

        static void Show(SetupForm form)
        {
            using (form) form.ShowDialog(); // a dialog, so setting DialogResult closes it
        }

        static int Quietly(Action action)
        {
            try { action(); return 0; }
            catch (Exception ex) { Log.Write("Setup failed: " + ex); return 1; }
        }

        static void Install(bool startup, bool menu, bool welcome)
        {
            if (!IsInstalledCopy)
            {
                byte[] self = File.ReadAllBytes(Application.ExecutablePath);
                StopRunning();
                Directory.CreateDirectory(Dir);
                for (int attempt = 1; ; attempt++)
                {
                    try { File.WriteAllBytes(InstalledExe, self); break; }
                    catch (IOException) { if (attempt == 20) throw; }              // the old copy is still closing
                    catch (UnauthorizedAccessException) { if (attempt == 20) throw; }
                    Thread.Sleep(150);
                }
            }

            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Paste to Folder");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", "Eric Cronin");
                k.SetValue("DisplayIcon", InstalledExe);
                k.SetValue("InstallLocation", Dir);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
                k.SetValue("UninstallString", "\"" + InstalledExe + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + InstalledExe + "\" --uninstall --quiet");
                k.SetValue("URLInfoAbout", "https://github.com/ecdesigns2007/paste-to-folder");
                k.SetValue("EstimatedSize", (int)(new FileInfo(InstalledExe).Length / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            if (menu) ShellIntegration.InstallMenu(); else ShellIntegration.RemoveMenu();
            ShellIntegration.SetStartup(startup);
            CreateShortcut();
            Process.Start(new ProcessStartInfo(InstalledExe, welcome ? "--welcome" : "") { UseShellExecute = false, WorkingDirectory = Dir });
        }

        static void Uninstall()
        {
            StopRunning();
            ShellIntegration.RemoveMenu();
            ShellIntegration.SetStartup(false);
            File.Delete(Shortcut);
            if (Directory.Exists(Settings.Dir)) Directory.Delete(Settings.Dir, true);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);

            // A running exe can't delete itself, so cmd removes it (and the folder, if empty) once this process exits.
            string cmd = string.Format("/d /c \"for /l %i in (1,1,15) do @if exist \"{0}\" (ping -n 2 127.0.0.1 >nul & del /f /q \"{0}\") & rd \"{1}\"\"", InstalledExe, Dir);
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory
            });
        }

        // Asks the tray app to exit, then ends whatever is left (1.2 and older don't know the quit event).
        static void StopRunning()
        {
            try { using (EventWaitHandle quit = EventWaitHandle.OpenExisting(QuitEvent)) quit.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }

            for (int i = 0; i < 20 && Others().Count > 0; i++) Thread.Sleep(100);
            foreach (Process p in Others())
            {
                try { p.Kill(); p.WaitForExit(3000); }
                catch { }
            }
        }

        // Other copies in this session, including browser-renamed ones like "PasteToFolder (1)".
        static List<Process> Others()
        {
            Process me = Process.GetCurrentProcess();
            var found = new List<Process>();
            foreach (Process p in Process.GetProcesses())
                if (p.Id != me.Id && p.SessionId == me.SessionId && p.ProcessName.StartsWith("PasteToFolder", StringComparison.OrdinalIgnoreCase))
                    found.Add(p);
            return found;
        }

        static void CreateShortcut()
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic link = shell.CreateShortcut(Shortcut);
            link.TargetPath = InstalledExe;
            link.WorkingDirectory = Dir;
            link.Description = "Press Ctrl+V in a folder to save the copied image there";
            link.Save();
        }
    }

    static class ShellIntegration
    {
        // HKCU only - no admin needed. On Windows 11 these show under "Show more options" (Shift+right-click).
        static readonly string[] MenuKeys =
        {
            @"Software\Classes\Directory\Background\shell\PasteToFolder",
            @"Software\Classes\DesktopBackground\shell\PasteToFolder"
        };
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        static string Exe { get { return Installer.InstalledExe; } } // never the downloaded copy

        public static bool MenuInstalled
        {
            get { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(MenuKeys[0])) return k != null; }
        }

        public static void InstallMenu()
        {
            foreach (string key in MenuKeys)
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(key))
                {
                    k.SetValue("MUIVerb", "Paste image here");
                    k.SetValue("Icon", Exe + ",0");
                }
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(key + @"\command"))
                    k.SetValue("", "\"" + Exe + "\" --save \"%V\"");
            }
        }

        public static void RemoveMenu()
        {
            foreach (string key in MenuKeys) Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }

        public static bool StartupEnabled
        {
            get { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("PasteToFolder") != null; }
        }

        public static void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("PasteToFolder", "\"" + Exe + "\"");
                else k.DeleteValue("PasteToFolder", false);
            }
        }
    }

    static class Log
    {
        static readonly object gate = new object();

        public static void Write(string message)
        {
            try
            {
                lock (gate)
                {
                    Directory.CreateDirectory(Settings.Dir);
                    string path = Path.Combine(Settings.Dir, "log.txt");
                    if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
                }
            }
            catch { }
        }
    }

    // ---------------------------------------------------------------- icon (drawn in code, no asset files)

    static class AppIcon
    {
        static Icon small;

        public static Icon Small
        {
            get
            {
                if (small == null)
                    using (Bitmap bmp = Draw(SystemInformation.SmallIconSize.Width))
                        small = Icon.FromHandle(bmp.GetHicon());
                return small;
            }
        }

        // A picture dropping into a folder. Laid out on a 32-unit grid; tiny sizes drop the fine detail.
        public static Bitmap Draw(int size)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(size / 32f, size / 32f);
                bool tiny = size < 32;

                // Folder back, with its tab
                using (GraphicsPath tab = Shapes.RoundRect(new RectangleF(1.5f, 6, 13, 10), 2.5f))
                using (GraphicsPath back = Shapes.RoundRect(new RectangleF(1.5f, 9, 29, 19), 2.5f))
                using (var b = new SolidBrush(Color.FromArgb(217, 119, 6)))
                {
                    g.FillPath(b, tab);
                    g.FillPath(b, back);
                }

                // The picture: white card, sky, sun, hills
                using (GraphicsPath card = Shapes.RoundRect(new RectangleF(6, 1.5f, 20, 21), 2.2f))
                using (var b = new SolidBrush(Color.White))
                    g.FillPath(b, card);
                float m = tiny ? 2f : 1.6f;
                var photo = new RectangleF(6 + m, 1.5f + m, 20 - 2 * m, 18);
                using (GraphicsPath frame = Shapes.RoundRect(photo, 1f))
                using (var sky = new LinearGradientBrush(new PointF(0, 1), new PointF(0, 18), Color.FromArgb(37, 99, 235), Color.FromArgb(96, 205, 255)))
                {
                    g.FillPath(sky, frame);
                    using (var b = new SolidBrush(Color.FromArgb(254, 240, 138)))
                        g.FillEllipse(b, 18.2f, 5, 3.8f, 3.8f);
                    g.SetClip(frame);
                    using (var far = new SolidBrush(Color.FromArgb(30, 64, 175)))
                        g.FillPolygon(far, new[] { new PointF(6, 17.5f), new PointF(12.5f, 7.5f), new PointF(20, 19), new PointF(6, 19) });
                    if (!tiny)
                        using (var near = new SolidBrush(Color.FromArgb(29, 78, 216)))
                            g.FillPolygon(near, new[] { new PointF(13, 19), new PointF(19.5f, 11), new PointF(27, 19) });
                    g.ResetClip();
                }

                // Folder front covers the bottom of the picture
                if (!tiny)
                    using (GraphicsPath shade = Shapes.RoundRect(new RectangleF(1.5f, 14.3f, 29, 15), 2.8f))
                    using (var b = new SolidBrush(Color.FromArgb(50, 69, 26, 3)))
                        g.FillPath(b, shade);
                using (GraphicsPath front = Shapes.RoundRect(new RectangleF(1.5f, 15, 29, 15), 2.8f))
                using (var b = new LinearGradientBrush(new PointF(0, 14.5f), new PointF(0, 30.5f), Color.FromArgb(253, 211, 77), Color.FromArgb(245, 158, 11)))
                    g.FillPath(b, front);

                // Down arrow: "goes in here"
                if (!tiny)
                    using (var pen = new Pen(Color.FromArgb(146, 64, 14), 2.1f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    {
                        g.DrawLine(pen, 16, 18.6f, 16, 26.2f);
                        g.DrawLines(pen, new[] { new PointF(12.7f, 23), new PointF(16, 26.3f), new PointF(19.3f, 23) });
                    }
            }
            return bmp;
        }

        // Multi-size .ico (PNG-compressed entries) for embedding into the exe at build time.
        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
            var images = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
                using (Bitmap bmp = Draw(sizes[i]))
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    images[i] = ms.ToArray();
                }

            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write((short)0);
                w.Write((short)1);
                w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    w.Write((byte)0);
                    w.Write((byte)0);
                    w.Write((short)1);
                    w.Write((short)32);
                    w.Write(images[i].Length);
                    w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (byte[] img in images) w.Write(img);
            }
        }
    }

    // ---------------------------------------------------------------- Win32

    static class Native
    {
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100;
        public const uint CF_BITMAP = 2, CF_DIB = 8, CF_HDROP = 15, CF_DIBV5 = 17;

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        static extern short GetAsyncKeyState(int vk);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder buf, int max);
        [DllImport("user32.dll")]
        public static extern bool GetGUIThreadInfo(uint threadId, ref GUITHREADINFO info);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern uint RegisterClipboardFormat(string name);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        public static extern int SetPreferredAppMode(int mode);
        [DllImport("uxtheme.dll", EntryPoint = "#136")]
        public static extern void FlushMenuThemes();

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct GUITHREADINFO
        {
            public int cbSize, flags;
            public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
            public RECT rcCaret;
        }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IServiceProvider
        {
            [PreserveSig]
            int QueryService(ref Guid service, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object obj);
        }

        // Only the first vtable slot (IOleWindow::GetWindow) is declared - it's the only one called.
        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IShellBrowser
        {
            [PreserveSig]
            int GetWindow(out IntPtr hwnd);
        }

        public static string ClassOf(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(256);
            GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

        public static bool OnlyCtrlHeld()
        {
            return Down(0x11) && !Down(0x10) && !Down(0x12) && !Down(0x5B) && !Down(0x5C); // Ctrl, not Shift/Alt/Win
        }

        // A background app isn't normally allowed to take focus; borrowing the foreground thread's input state gets around that.
        public static void ForceForeground(IntPtr hwnd)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;
            uint fgThread = GetWindowThreadProcessId(fg, IntPtr.Zero);
            uint me = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            if (attached) AttachThreadInput(me, fgThread, false);
        }

        // Dark title bar (Win10 20H1+) and a caption tinted to the content colour so it reads as one surface (Win11).
        public static void StyleTitleBar(IntPtr hwnd, bool dark, Color caption)
        {
            try
            {
                int on = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, 20, ref on, 4);        // DWMWA_USE_IMMERSIVE_DARK_MODE
                int colorref = caption.R | (caption.G << 8) | (caption.B << 16);
                DwmSetWindowAttribute(hwnd, 35, ref colorref, 4);  // DWMWA_CAPTION_COLOR
            }
            catch { }
        }

        // Environment.OSVersion lies without a manifest; the registry doesn't.
        public static int WindowsBuild()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    return int.Parse((string)k.GetValue("CurrentBuildNumber"));
            }
            catch { return 0; }
        }
    }
}
