using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

#pragma warning disable VSTHRD001 // Dispatcher marshaling from the pty reader thread is intentional
#pragma warning disable VSTHRD110 // Fire-and-forget dispatcher marshal is intentional

namespace CnSharp.VSIX.Yolo
{
    /// <summary>
    /// The <see cref="ITerminalView"/> implementation used by the tool window: a
    /// WPF-rendered terminal. It owns the <see cref="TerminalSurface"/> (screen) and
    /// translates keystrokes into the byte sequences a pty expects.
    /// </summary>
    internal partial class WpfTerminalView : UserControl, ITerminalView
    {
        private readonly List<byte[]> _pending = new List<byte[]>();
        private int _flushScheduled;
        private bool _loggedFirstPaint;

        // Text-selection drag state.
        private Point _dragStart;
        private bool _mouseDown;
        private bool _dragging;
        private const double DragThreshold = 3.0;

        // Double-Esc detection: a quick second Esc clears the current input line (Ctrl+U).
        private DateTime _lastEscTime = DateTime.MinValue;
        private static readonly TimeSpan DoubleEscWindow = TimeSpan.FromMilliseconds(400);

        // True between TextInputStart and TextInput, i.e. while an IME owns the keyboard.
        // During that window the keys that drive the composition must never be turned into
        // terminal bytes, otherwise Space/Enter/Esc never reach the IME and the committed
        // text comes out blank.
        private bool _composing;

        // Scrollbar overlay: reflects scrollback position and fades out when idle.
        private readonly DispatcherTimer _scrollFade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        private bool _scrollSyncing;

        public event Action<byte[]>? InputReceived;
        public event Action? Resized;

        public WpfTerminalView()
        {
            InitializeComponent();
            Screen.CellSizeChanged += OnCellSizeChanged;
            PreviewMouseWheel += OnPreviewMouseWheel;
            // The capture box is invisible and holds no real text; suppress its built-in
            // editing commands so they never swallow the terminal's Ctrl+C / Ctrl+V etc.
            CommandManager.AddPreviewCanExecuteHandler(InputCapture, OnCaptureCanExecute);
            // Track IME composition on the capture box. A TextBox marks TextInputStart/TextInput
            // handled internally, so register with handledEventsToo to still observe them.
            // TextInput fires for ordinary keys too, so the flag resets after every keystroke.
            InputCapture.AddHandler(TextCompositionManager.TextInputStartEvent,
                new TextCompositionEventHandler(OnCompositionStart), true);
            InputCapture.AddHandler(TextCompositionManager.TextInputEvent,
                new TextCompositionEventHandler(OnCompositionEnd), true);
            // VS binds Ctrl+E as a chord prefix (Ctrl+E,D etc.) and consumes the first key in
            // TranslateAccelerator, before WPF raises PreviewKeyDown — so the Translate() path
            // never sees it. Catch the raw WM_KEYDOWN at the thread preprocess stage, ahead of
            // VS's accelerator hook, and forward \x05 (cursor-to-end-of-line) ourselves.
            _scrollFade.Tick += OnScrollFadeTick;
            Loaded += (_, __) =>
            {
                Log.Write($"WpfTerminalView loaded: {Screen.Columns}x{Screen.Rows}");
                ComponentDispatcher.ThreadPreprocessMessage += OnThreadPreprocessMessage;
                InputCapture.Focus();
            };
            Unloaded += (_, __) =>
            {
                ComponentDispatcher.ThreadPreprocessMessage -= OnThreadPreprocessMessage;
                RemoveKeyboardHook();
            };
        }

        public int Columns => Screen.Columns;
        public int Rows => Screen.Rows;

        /// <summary>
        /// Applies the active VS theme to this terminal's default background/foreground and link
        /// accent. Called from YoloPanel both for new sessions and on ThemeChanged. Explicit ANSI
        /// colors are intentionally untouched (real-console colors are theme-independent).
        /// </summary>
        public void ApplyTerminalTheme(int background, int foreground, bool isDark)
        {
            TerminalPalette.SetDefaultColors(background, foreground);
            Screen.ApplyTheme(background, foreground, isDark);
            if (Resources["TerminalBg"] is SolidColorBrush brush)
                brush.Color = Color.FromRgb(
                    (byte)(background >> 16), (byte)(background >> 8), (byte)background);
        }

        /// <summary>The link filter that paints + hit-tests clickable spans on the screen.</summary>
        public YoloLinkFilters? LinkFilter
        {
            get => Screen.LinkFilter;
            set => Screen.LinkFilter = value;
        }

        /// <summary>The agent's working directory; resolves relative paths in clicked links.</summary>
        public string? BaseDirectory { get; set; }

        private void OnCellSizeChanged()
        {
            Resized?.Invoke();
            UpdateScrollBarValues();
        }

        /// <summary>
        /// Queues pty bytes and coalesces them into a single UI-thread flush per frame,
        /// so a chatty TUI cannot flood the dispatcher.
        /// </summary>
        public void WriteOutput(byte[] data)
        {
            if (data == null || data.Length == 0) return;
            lock (_pending) _pending.Add(data);

            if (Interlocked.Exchange(ref _flushScheduled, 1) == 0)
                Dispatcher.BeginInvoke(new Action(Flush), DispatcherPriority.Render);
        }

        private void Flush()
        {
            List<byte[]> batch;
            lock (_pending)
            {
                batch = new List<byte[]>(_pending);
                _pending.Clear();
            }
            Interlocked.Exchange(ref _flushScheduled, 0);

            int total = 0;
            foreach (var chunk in batch)
            {
                Screen.Emulator.Write(chunk);
                total += chunk.Length;
            }
            Screen.InvalidateVisual();
            UpdateScrollBarValues();

            if (!_loggedFirstPaint && total > 0)
            {
                _loggedFirstPaint = true;
                Log.Write($"WpfTerminalView: first paint, {total} bytes into {Screen.Columns}x{Screen.Rows}");
            }
        }

        private bool IsOnScrollBar(RoutedEventArgs e)
        {
            var src = e.OriginalSource as DependencyObject;
            return src != null && ScrollBar.IsAncestorOf(src);
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            // Tunneling handler: kept (rather than the Grid's bubbling MouseDown) so the link
            // hit-test and the selection start both run before InputCapture sees the press.
            if (IsOnScrollBar(e)) return;

            // The click lands on the UI thread, but the vs-threading analyzer cannot see through WPF's
            // event dispatch — assert it so VSTHRD010 stays quiet and Navigate's own thread contract holds.
            ThreadHelper.ThrowIfNotOnUIThread();
            if (e.ChangedButton != MouseButton.Left)
            {
                // Right/middle click still focuses the terminal (so the context menu acts on it).
                InputCapture.Focus();
                return;
            }

            var pos = e.GetPosition(Screen);

            // A left-click on a painted link navigates to it.
            if (LinkFilter != null)
            {
                var hit = Screen.HitTest(pos);
                if (hit.HasValue)
                {
                    var links = Screen.GetRowLinks(hit.Value.virtualRow);
                    if (links != null)
                    {
                        foreach (var m in links)
                        {
                            if (m.Target != null && hit.Value.col >= m.Start && hit.Value.col < m.End)
                            {
                                e.Handled = true;
                                YoloLinkNavigator.Navigate(m.Target, BaseDirectory);
                                // Navigating may have moved focus to the opened document/browser; return
                                // keyboard focus to the terminal so it keeps capturing keystrokes.
                                InputCapture.Focus();
                                return;
                            }
                        }
                    }
                }
            }

            // Not a link: begin a (possibly zero-length) selection and focus the terminal, exactly as the
            // old bubbling MouseDown did — but handled here in the tunneling phase so the TextBox never
            // starts its own selection over our drawn grid.
            _dragStart = pos;
            _mouseDown = true;
            _dragging = false;
            var hit2 = Screen.HitTest(pos);
            if (hit2.HasValue) Screen.BeginSelection(hit2.Value.virtualRow, hit2.Value.col);
            else Screen.ClearSelection();
            InputCapture.Focus();
            Screen.CaptureMouse();
            e.Handled = true;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (IsOnScrollBar(e)) return;
            // Hover feedback: show a hand cursor over a clickable link. This runs on plain
            // hover (no button held) and is independent of the drag-selection path below.
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                UpdateHoverCursor(e);
                return;
            }

            if (!_mouseDown) return;
            if (!_dragging)
            {
                var pos = e.GetPosition(Screen);
                if (Math.Abs(pos.X - _dragStart.X) > DragThreshold ||
                    Math.Abs(pos.Y - _dragStart.Y) > DragThreshold)
                    _dragging = true;
            }
            if (_dragging)
            {
                var hit = Screen.HitTest(e.GetPosition(Screen));
                if (hit.HasValue) Screen.UpdateSelection(hit.Value.virtualRow, hit.Value.col);
                e.Handled = true;
            }
        }

        /// <summary>
        /// Sets the hand cursor when the pointer is over a painted link, otherwise the text
        /// (I-beam) cursor. Set on the control itself (not <see cref="InputCapture"/>, which is
        /// <c>IsHitTestVisible=False</c> and therefore never the element under the pointer); the
        /// value inherits down to the drawn surface and the grid.
        /// </summary>
        private void UpdateHoverCursor(MouseEventArgs e)
        {
            bool overLink = false;
            if (LinkFilter != null)
            {
                var hit = Screen.HitTest(e.GetPosition(Screen));
                if (hit.HasValue)
                {
                    var links = Screen.GetRowLinks(hit.Value.virtualRow);
                    if (links != null)
                    {
                        foreach (var m in links)
                        {
                            if (hit.Value.col >= m.Start && hit.Value.col < m.End)
                            {
                                overLink = true;
                                break;
                            }
                        }
                    }
                }
            }
            this.Cursor = overLink ? Cursors.Hand : Cursors.IBeam;
        }

        private void OnMouseLeave(object sender, MouseEventArgs e)
        {
            // Drop the hand cursor when the pointer leaves the terminal.
            this.Cursor = Cursors.IBeam;
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (IsOnScrollBar(e)) return;
            if (e.ChangedButton != MouseButton.Left || !_mouseDown) return;
            _mouseDown = false;
            Screen.ReleaseMouseCapture();
            if (_dragging)
            {
                // A drag = selection; keep it and focus the terminal. (Copy via Ctrl+C or the context menu.)
                _dragging = false;
                InputCapture.Focus();
                e.Handled = true;
                return;
            }
            // A plain click clears any selection and focuses the terminal.
            Screen.ClearSelection();
            InputCapture.Focus();
            e.Handled = true;
        }

        private void CopySelection()
        {
            string? text = Screen.GetSelectionText();
            if (string.IsNullOrEmpty(text)) return;
            try { Clipboard.SetText(text); }
            catch (Exception ex) { Log.Write("WpfTerminalView copy failed: " + ex.Message); }
        }

        private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            CopyMenuItem.IsEnabled = Screen.HasSelection;
            PasteMenuItem.IsEnabled = Clipboard.ContainsText();
        }

        /// <summary>
        /// Shows the copy cursor while a file is dragged over the terminal, and accepts the drop.
        /// Only file drops are allowed; everything else is rejected.
        /// </summary>
        private void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            e.Handled = true;
        }

        /// <summary>
        /// Drops one or more files into the terminal by typing their (space-quoted) paths onto the
        /// current input line. The bytes flow through <see cref="SendInput"/> → <see cref="Send"/>, so
        /// <see cref="TerminalSurface.TypedInputGuard"/> treats them as typed text and keeps the echoed
        /// path from becoming a hyperlink until the user submits the line (Enter).
        /// </summary>
        private void OnDrop(object sender, DragEventArgs e)
        {
            if (IsOnScrollBar(e)) return;
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            e.Handled = true;

            var sb = new StringBuilder();
            foreach (var file in files)
            {
                string path = file;
                // Quote paths containing spaces so the shell treats each as one argument.
                if (path.IndexOf(' ') >= 0) path = "\"" + path + "\"";
                sb.Append(path).Append(' ');
            }
            SendInput(sb.ToString().TrimEnd());
            InputCapture.Focus();
        }

        private void OnCopyMenu(object sender, RoutedEventArgs e) => CopySelection();

        private void OnPasteMenu(object sender, RoutedEventArgs e)
        {
            if (Clipboard.ContainsText())
            {
                try { Send(Clipboard.GetText()); }
                catch (Exception ex) { Log.Write("WpfTerminalView paste failed: " + ex.Message); }
            }
            e.Handled = true;
        }

        private void OnCompositionStart(object sender, TextCompositionEventArgs e) => _composing = true;

        private void OnCompositionEnd(object sender, TextCompositionEventArgs e) => _composing = false;

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        // VS consumes Ctrl+E / Ctrl+K before WPF's dispatcher and even before
        // ComponentDispatcher.ThreadPreprocessMessage see the key. A thread-local
        // WH_KEYBOARD hook is the first place we can observe WM_KEYDOWN — it runs as
        // the message is pulled from the queue, ahead of VS's accelerator loop.
        private delegate IntPtr KeyboardProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, KeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hHook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hHook, int code, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private const int WH_KEYBOARD = 2;
        private const int HC_ACTION = 0;
        private const int WM_KEYDOWN = 0x0100;
        private const int VK_CONTROL = 0x11;
        private const int VK_E = 0x45;
        private const int VK_K = 0x4B;
        private const int VK_G = 0x47;
        private const int KeyPressedMask = 0x8000; // GetKeyState: high bit = key is down

        // Control bytes for the chords stolen from VS.
        private const string SeqCursorToEnd = "\x05"; // Ctrl+E
        private const string SeqKillToEnd = "\x0b";   // Ctrl+K

        private IntPtr _keyboardHook;
        private KeyboardProc? _keyboardProc;

        private void InstallKeyboardHook()
        {
            if (_keyboardHook != IntPtr.Zero) return;
            _keyboardProc = OnKeyboardHook; // keep the delegate alive for the hook's lifetime
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD, _keyboardProc, IntPtr.Zero, GetCurrentThreadId());
            if (_keyboardHook == IntPtr.Zero)
                Log.Write("WpfTerminalView: SetWindowsHookEx failed: " + Marshal.GetLastWin32Error());
        }

        private void RemoveKeyboardHook()
        {
            if (_keyboardHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_keyboardHook);
                _keyboardHook = IntPtr.Zero;
            }
            _keyboardProc = null;
        }

        private IntPtr OnKeyboardHook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code == HC_ACTION)
            {
                int vk = wParam.ToInt32();
                // E = cursor to end, K = kill to end of line, G = dump to editor.
                if ((vk == VK_E || vk == VK_K || vk == VK_G)
                    && (GetKeyState(VK_CONTROL) & KeyPressedMask) != 0
                    && !_composing && InputCapture.IsKeyboardFocused)
                {
                    if (vk == VK_G) OpenAllTextInEditor();
                    else Send(vk == VK_E ? SeqCursorToEnd : SeqKillToEnd);
                    return new IntPtr(1); // swallow: VS never sees the chord / Edit.GoTo
                }
            }
            return CallNextHookEx(_keyboardHook, code, wParam, lParam);
        }

        /// <summary>
        /// Fallback for the unlikely case the WH_KEYBOARD hook could not be installed.
        /// </summary>
        private void OnThreadPreprocessMessage(ref MSG msg, ref bool handled)
        {
            if (_keyboardHook != IntPtr.Zero) return; // the real hook handles these keys earlier
            if (handled || msg.message != WM_KEYDOWN) return;
            int vk = msg.wParam.ToInt32();
            if (vk != VK_E && vk != VK_K && vk != VK_G) return;
            if ((GetKeyState(VK_CONTROL) & KeyPressedMask) == 0) return;
            if (_composing || !InputCapture.IsKeyboardFocused) return;

            if (vk == VK_G) OpenAllTextInEditor();
            else Send(vk == VK_E ? SeqCursorToEnd : SeqKillToEnd);
            handled = true;
        }

        /// <summary>
        /// Ctrl+G: VS owns Ctrl+A, so copy-all is offered by dumping the whole terminal
        /// (scrollback + screen) into a temp file and opening it in an external editor,
        /// where select-all / copy works normally.
        /// </summary>
        private void OpenAllTextInEditor()
        {
            string text = Screen.GetAllText();
            if (string.IsNullOrWhiteSpace(text)) return;
            try
            {
                string path = Path.Combine(Path.GetTempPath(), $"yolo-terminal-{Guid.NewGuid():N}.txt");
                File.WriteAllText(path, text, Encoding.UTF8);
                Process.Start(new ProcessStartInfo("notepad.exe", "\"" + path + "\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Log.Write("WpfTerminalView: open terminal text in editor failed: " + ex.Message);
            }
        }

        private void OnFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
        {
            bool focused = InputCapture.IsKeyboardFocused;
            if (focused) InstallKeyboardHook();
            else
            {
                RemoveKeyboardHook();
                // Losing focus while composing leaves no TextInput to end the composition —
                // reset so the next keystroke is treated as a normal terminal key.
                _composing = false;
            }
            Screen.ShowCursor = focused;
            Screen.InvalidateVisual();
        }

        private void Send(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            // Record what the user is typing so the link filter can keep the input line un-clickable
            // (the shell echoes keystrokes back into the same byte stream as the agent's output).
            Screen.TypedInputGuard?.OnUserInput(s);
            // Any keystroke snaps the view back to the live prompt instead of typing into
            // the history that the user happened to be reviewing.
            if (!Screen.Emulator.AtBottom)
            {
                Screen.Emulator.ScrollToBottom();
                Screen.InvalidateVisual();
            }
            InputReceived?.Invoke(Encoding.UTF8.GetBytes(s));
        }

        /// <summary>
        /// Public send entry used by <c>YoloToolWindowPane</c>'s <see cref="IOleCommandTarget"/>
        /// so intercepted VS editor commands (Ctrl+C/H/E/A/...) forward their control byte to
        /// the pty. Mirrors the private <see cref="Send"/> exactly.
        /// </summary>
        public void SendInput(string bytes) => Send(bytes);

        /// <summary>
        /// Public paste entry used by <c>YoloToolWindowPane</c>'s <see cref="IOleCommandTarget"/>
        /// to handle VS's PASTE command. Replicates the clipboard logic from <see cref="OnPasteMenu"/>.
        /// </summary>
        public void PasteInput()
        {
            if (!Clipboard.ContainsText()) return;
            try { Send(Clipboard.GetText()); }
            catch (Exception ex) { Log.Write("WpfTerminalView paste failed: " + ex.Message); }
        }

        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // Wheel over the terminal reviews scrollback (unless a full-screen app owns it).
            if (Screen.Emulator.InAltScreen) return;
            int lines = e.Delta > 0 ? 3 : -3;
            Screen.Emulator.Scroll(lines);
            Screen.InvalidateVisual();
            ShowScrollBar();
            e.Handled = true;
        }

        /// <summary>
        /// Syncs the overlay scrollbar to the emulator's scrollback state. WPF's thumb
        /// size/position are derived from Minimum/Maximum/ViewportSize/Value:
        ///   Maximum = scrollable rows (HistoryCount), ViewportSize = visible rows,
        ///   Value = HistoryCount - viewOffset  (0 = top, Maximum = bottom/live).
        /// </summary>
        private void UpdateScrollBarValues()
        {
            int history = Screen.Emulator.HistoryCount;
            if (history <= 0)
            {
                ScrollBar.Visibility = Visibility.Collapsed;
                return;
            }
            _scrollSyncing = true;
            try
            {
                ScrollBar.Minimum = 0;
                ScrollBar.Maximum = history;
                ScrollBar.ViewportSize = Screen.Rows;
                ScrollBar.Value = history - Screen.Emulator.ViewOffset;
            }
            finally
            {
                _scrollSyncing = false;
            }
        }

        /// <summary>
        /// Shows the scrollbar (flashing it to full opacity) and (re)starts the idle fade.
        /// Called whenever the user scrolls or drags, so the thumb "appears on scroll".
        /// </summary>
        private void ShowScrollBar()
        {
            if (Screen.Emulator.HistoryCount <= 0) return;
            ScrollBar.Visibility = Visibility.Visible;
            ScrollBar.Opacity = 1.0;
            UpdateScrollBarValues();
            _scrollFade.Stop();
            _scrollFade.Start();
        }

        private void OnScrollFadeTick(object sender, EventArgs e)
        {
            _scrollFade.Stop();
            // Keep the thumb visible (dimmed) while scrolled back so its position shows;
            // only fully hide once the view returns to the live bottom.
            if (Screen.Emulator.AtBottom)
                ScrollBar.Visibility = Visibility.Collapsed;
            else
                ScrollBar.Opacity = 0.5;
        }

        private void OnScrollBarValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_scrollSyncing) return;
            int history = Screen.Emulator.HistoryCount;
            if (history <= 0) return;
            int offset = history - (int)Math.Round(ScrollBar.Value);
            offset = Math.Max(0, Math.Min(history, offset));
            Screen.Emulator.SetViewOffset(offset);
            Screen.InvalidateVisual();
            ShowScrollBar();
        }

        private void OnPreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            // PreviewTextInput is raised when a composition is committed (ordinary keys produce
            // it immediately, IME candidates produce it on Space/Enter), so the composition is
            // over by now. Reset here as well: setting Handled below stops the bubbling
            // TextInput event, which is the other place we clear the flag.
            _composing = false;
            // Keep the capture box empty; it exists only to receive input, never to display.
            InputCapture.Clear();
            if (string.IsNullOrEmpty(e.Text)) return;
            Send(e.Text);
            e.Handled = true;
        }

        /// <summary>
        /// Stops the invisible capture box from acting on its built-in editing commands
        /// (Copy / Paste / Cut / SelectAll), which would otherwise hijack the terminal's
        /// own key bindings on Ctrl+C / Ctrl+V / Ctrl+A.
        /// </summary>
        private static void OnCaptureCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            if (e.Command == ApplicationCommands.Copy ||
                e.Command == ApplicationCommands.Paste ||
                e.Command == ApplicationCommands.Cut ||
                e.Command == ApplicationCommands.SelectAll)
            {
                e.CanExecute = false;
                e.Handled = true;
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            // While an IME composition is in progress the keyboard belongs to the IME:
            // Space commits the selected candidate, Enter confirms, Esc cancels, and
            // Backspace/arrows edit the pre-edit string. Handling any of them here (or
            // converting them into a terminal byte) starves the IME, so the candidate is
            // never committed and the input comes out blank. Let all of them fall through.
            // Key.ImeProcessed covers WPF builds that report the key that way instead.
            if (e.Key == Key.ImeProcessed) return;
            if (_composing)
            {
                // Esc is how the user aborts a composition; no TextInput will follow, so
                // clear our own flag or every later key would be treated as IME input.
                if (e.Key == Key.Escape) _composing = false;
                return;
            }

            var mods = Keyboard.Modifiers;
            bool ctrl = (mods & ModifierKeys.Control) != 0;
            bool alt = (mods & ModifierKeys.Alt) != 0;
            bool shift = (mods & ModifierKeys.Shift) != 0;

            // Ctrl+C ALWAYS sends SIGINT so a running TUI can always be interrupted — it must
            // never be swallowed by selection-copy (that used to make Ctrl+C copy instead of
            // killing the process). Copy lives on Ctrl+Shift+C / Ctrl+Insert / the context menu.
            if (ctrl && !alt && e.Key == Key.C)
            {
                Send("\x03");
                e.Handled = true;
                return;
            }

            // Copy the current selection: Ctrl+Shift+C or Ctrl+Insert.
            if ((ctrl && shift && !alt && e.Key == Key.C) ||
                (ctrl && !alt && e.Key == Key.Insert))
            {
                CopySelection();
                e.Handled = true;
                return;
            }

            // Paste from the clipboard: Ctrl+V / Ctrl+Shift+V / Shift+Insert.
            if ((ctrl && !alt && e.Key == Key.V) ||
                (ctrl && shift && !alt && e.Key == Key.V) ||
                (shift && !ctrl && !alt && e.Key == Key.Insert))
            {
                if (Clipboard.ContainsText())
                {
                    try { Send(Clipboard.GetText()); }
                    catch (Exception ex) { Log.Write("WpfTerminalView paste failed: " + ex.Message); }
                }
                e.Handled = true;
                return;
            }

            // Esc: a quick second press clears the current input line (Ctrl+U, \x15). A
            // single Esc still sends the normal ESC byte so TUIs that depend on it work.
            if (e.Key == Key.Escape && !ctrl && !alt && !shift)
            {
                if (!e.IsRepeat)
                {
                    var now = DateTime.UtcNow;
                    if (now - _lastEscTime <= DoubleEscWindow)
                    {
                        _lastEscTime = DateTime.MinValue;
                        Send("\x15");
                        e.Handled = true;
                        return;
                    }
                    _lastEscTime = now;
                }
                Send("\x1b");
                e.Handled = true;
                return;
            }

            // Ctrl+T forwards the control byte \x14 to the terminal. Without this, the VS shell
            // would instead run Edit.GoToAll (bound to Ctrl+T) the moment the terminal is focused
            // (upstream 56609e0 forwards Ctrl+T to the embedded terminal).
            if (ctrl && !alt && !shift && e.Key == Key.T)
            {
                Send("\x14");
                e.Handled = true;
                return;
            }

            // Plain Space is sent directly. Relying on PreviewTextInput alone drops spaces: a
            // focused TextBox frequently raises PreviewTextInput for Space with an empty/whitespace
            // Text, so OnPreviewTextInput's IsNullOrEmpty guard silently discards it. Ctrl+Space
            // is left to the IME toggle instead.
            if (e.Key == Key.Space && !ctrl && !alt)
            {
                Send(" ");
                e.Handled = true;
                return;
            }

            string? seq = Translate(e.Key, ctrl, alt, shift, Screen.Emulator.ApplicationCursor);
            if (seq == null) return;

            Send(seq);
            e.Handled = true;
        }

        /// <summary>
        /// Maps a WPF key to the bytes a VT terminal would send. Returns null for keys
        /// that should fall through to <see cref="OnTextInput"/> (ordinary characters).
        /// </summary>
        private static string? Translate(Key key, bool ctrl, bool alt, bool shift, bool appCursor)
        {
            if (ctrl && !alt)
            {
                if (key >= Key.A && key <= Key.Z)
                    return ((char)(key - Key.A + 1)).ToString();
                switch (key)
                {
                    case Key.OemOpenBrackets: return "\x1b";
                    case Key.OemCloseBrackets: return "\x1d";
                    case Key.Oem5: return "\x1c";      // backslash
                    // Ctrl+Space is deliberately not mapped: Windows uses it to toggle the
                    // IME, and swallowing it here prevents Chinese input from being enabled
                    // while the terminal has focus.
                }
            }

            switch (key)
            {
                case Key.Enter: return "\r";
                case Key.Back: return "\x7f";
                case Key.Tab: return shift ? "\x1b[Z" : "\t";
                case Key.Escape: return "\x1b";
                case Key.Up: return appCursor ? "\x1bOA" : "\x1b[A";
                case Key.Down: return appCursor ? "\x1bOB" : "\x1b[B";
                case Key.Right: return appCursor ? "\x1bOC" : "\x1b[C";
                case Key.Left: return appCursor ? "\x1bOD" : "\x1b[D";
                case Key.Home: return appCursor ? "\x1bOH" : "\x1b[H";
                case Key.End: return appCursor ? "\x1bOF" : "\x1b[F";
                case Key.Insert: return "\x1b[2~";
                case Key.Delete: return "\x1b[3~";
                case Key.PageUp: return "\x1b[5~";
                case Key.PageDown: return "\x1b[6~";
                case Key.F1: return "\x1bOP";
                case Key.F2: return "\x1bOQ";
                case Key.F3: return "\x1bOR";
                case Key.F4: return "\x1bOS";
                case Key.F5: return "\x1b[15~";
                case Key.F6: return "\x1b[17~";
                case Key.F7: return "\x1b[18~";
                case Key.F8: return "\x1b[19~";
                case Key.F9: return "\x1b[20~";
                case Key.F10: return "\x1b[21~";
                case Key.F11: return "\x1b[23~";
                case Key.F12: return "\x1b[24~";
            }

            return null;
        }

        /// <summary>Moves keyboard focus into the terminal (used by the tool window).</summary>
        public void FocusTerminal()
        {
            // Keyboard.Focus moves the focus within the WPF focus scope; the TextBox.Focus()
            // call also requests Win32 focus so the VS shell hands keystrokes to the box.
            Keyboard.Focus(InputCapture);
            InputCapture.Focus();
            Log.Write($"WpfTerminalView.FocusTerminal: focused={InputCapture.IsKeyboardFocused}");
        }
    }
}
