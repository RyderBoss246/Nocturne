using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace GlassPlayer;

/// <summary>
/// Background test runs only (NOCTURNE_BACKGROUND=1 and NOCTURNE_SNAP_DIR set). A test drops "name.request" into that
/// folder, optionally holding an element's x:Name, and gets back "name.png": Nocturne's own picture of itself.
/// Screen capture can't see a window on a desktop that is never shown, so the app draws it.
/// </summary>
static class TestSnapshots
{
    static FileSystemWatcher? watcher;

    /// <summary>A keyboard with nothing held down. The real one is in use: a Shift held in a game would reach the test's key presses too.</summary>
    sealed class QuietKeyboard : KeyboardDevice
    {
        public QuietKeyboard() : base(InputManager.Current) { }
        protected override KeyStates GetKeyStatesFromSystem(Key key) => KeyStates.None;
    }
    static QuietKeyboard? noKeysDown;

    public static void Enable(Window w)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTURNE_SNAP_DIR");
        if (!TestMode.Background || string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        watcher = new FileSystemWatcher(dir, "*.request") { EnableRaisingEvents = true };
        void Queue(string path)
        {
            // answers once the window has settled; while something keeps scrolling it never quite does, so after a second it answers anyway
            var op = w.Dispatcher.BeginInvoke(() => Save(w, path), DispatcherPriority.ApplicationIdle);
            System.Threading.Tasks.Task.Delay(1000).ContinueWith(_ => { if (op.Status == DispatcherOperationStatus.Pending) op.Priority = DispatcherPriority.Normal; });
        }
        watcher.Created += (_, e) => Queue(e.FullPath);
        watcher.Renamed += (_, e) => Queue(e.FullPath);
    }

    static void Save(Window w, string request)
    {
        try
        {
            string name = "";
            for (int i = 0; i < 10; i++)
            {
                try { name = File.ReadAllText(request).Trim(); break; }
                catch (IOException) { System.Threading.Thread.Sleep(50); }
            }
            // "key:Ctrl+Right" presses a shortcut; "focus:SearchBox" (or "focus:" for none) moves the focus. The answer goes in a .done file.
            // "rawkey:Space" sends a key press through the window's own key handling (no modifier keys: those come from the real keyboard);
            // "fullkey:Up" also hands it to what has the focus if the window has no use for it, as Windows would
            // "mouse:down QueueList 100 55" moves and presses a pretend mouse; "do:..." asks or does something (see TestHooks.cs)
            if (name.StartsWith("key:") || name.StartsWith("focus:") || name.StartsWith("rawkey:") || name.StartsWith("fullkey:") || name.StartsWith("mouse:") || name.StartsWith("do:") || name == "probe")
            {
                string answer;
                if (name == "probe") answer = (w as MainWindow)?.TestProbe() ?? "";
                else if (name.StartsWith("mouse:")) answer = TestMouse.Send(w, name[6..]);
                else if (name.StartsWith("do:")) answer = (w as MainWindow)?.TestCommand(name[3..]) ?? "";
                else if (name.StartsWith("key:")) answer = w is MainWindow mw && mw.TestKey(name[4..]) ? "handled" : "ignored";
                else if (name.StartsWith("rawkey:") || name.StartsWith("fullkey:"))
                {
                    KeyEventArgs Press(RoutedEvent e) => new(noKeysDown ??= new QuietKeyboard(), PresentationSource.FromVisual(w), Environment.TickCount, Enum.Parse<Key>(name[(name.IndexOf(':') + 1)..], true)) { RoutedEvent = e };
                    var args = Press(Keyboard.PreviewKeyDownEvent);
                    var target = (Keyboard.FocusedElement as UIElement) ?? (FocusManager.GetFocusedElement(w) as UIElement) ?? w;
                    target.RaiseEvent(args);
                    answer = args.Handled ? "handled" : $"ignored by {target.GetType().Name}{((target as FrameworkElement)?.Name is { Length: > 0 } called ? " " + called : "")}, modifiers {Keyboard.Modifiers}{(Window.GetWindow(target) == w ? "" : ", not in the window")}";
                    if (!args.Handled && name[0] == 'f')
                    {
                        target.RaiseEvent(args = Press(Keyboard.KeyDownEvent));
                        answer = args.Handled ? "handled by " + target.GetType().Name : "ignored";
                    }
                }
                else
                {
                    var target = name[6..];
                    if (target == "?") { } // only asking where the focus is
                    else if (target.Length == 0) { Keyboard.ClearFocus(); FocusManager.SetFocusedElement(w, null); }
                    else if (w.FindName(target) is UIElement fe) { FocusManager.SetFocusedElement(FocusManager.GetFocusScope(fe), fe); fe.Focus(); }
                    answer = (FocusManager.GetFocusedElement(w) as FrameworkElement)?.Name ?? "";
                }
                File.WriteAllText(Path.ChangeExtension(request, ".done"), answer);
                return;
            }
            var root = name == "(menu)" && (w as MainWindow)?.TestOpenMenu is { } menu ? menu : (FrameworkElement)w.Content;
            if (name.Length > 0 && w.FindName(name) is FrameworkElement want && want.IsVisible) { want.BringIntoView(); w.UpdateLayout(); } // scrolled into view first
            var dpi = VisualTreeHelper.GetDpi(w);
            var full = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX), (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
                                              dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var back = new DrawingVisual(); // the window's own background, which the root draws on top of
            using (var dc = back.RenderOpen()) dc.DrawRectangle(w.Background ?? Brushes.Black, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            full.Render(back);
            full.Render(root);
            BitmapSource pic = full;
            if (name.Length > 0 && w.FindName(name) is FrameworkElement el && el.IsVisible)
            {
                var r = el.TransformToAncestor(root).TransformBounds(new Rect(el.RenderSize));
                int x = Math.Max(0, (int)(r.X * dpi.DpiScaleX)), y = Math.Max(0, (int)(r.Y * dpi.DpiScaleY));
                int cw = Math.Min((int)(r.Right * dpi.DpiScaleX), full.PixelWidth) - x, ch = Math.Min((int)(r.Bottom * dpi.DpiScaleY), full.PixelHeight) - y;
                if (cw > 0 && ch > 0) pic = new CroppedBitmap(full, new Int32Rect(x, y, cw, ch));
            }
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(pic));
            using (var fs = File.Create(Path.ChangeExtension(request, ".png"))) enc.Save(fs);
        }
        catch (Exception ex) { try { File.WriteAllText(Path.ChangeExtension(request, ".error"), ex.ToString()); } catch { } }
        finally { try { File.Delete(request); } catch { } }
    }
}
