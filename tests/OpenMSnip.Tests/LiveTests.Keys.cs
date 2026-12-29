using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;

using OpenMSnip.Capture;
using OpenMSnip.Core;
using OpenMSnip.Native;
using OpenMSnip.Pictures;
using OpenMSnip.Services;
using static OpenMSnip.Tests.T;

namespace OpenMSnip.Tests;

/// <summary>Shortcuts pressed the way a keyboard does it: through the input of Windows, not as messages to a window.</summary>
public static partial class LiveTests
{
    const ushort Ctrl = 0x11, Alt = 0x12, Shift = 0x10;

    /// <summary>
    /// Presses the keys one after the other, holds them together and releases them. This happens on another thread: a
    /// dialog that opens meanwhile keeps the thread of the windows, and the keys would stay down until it closes.
    /// </summary>
    static async Task Press(params ushort[] keys)
    {
        await Task.Run(() =>
        {
            int down = 0;
            try { for (; down < keys.Length; down++) { Send(keys[down], up: false); Thread.Sleep(15); } }
            finally { while (--down >= 0) { Send(keys[down], up: true); Thread.Sleep(15); } }
        });
        await Task.Delay(120);

        static unsafe void Send(ushort key, bool up)
        {
            var i = new Win32.INPUT { type = 1 };
            i.u.ki.wVk = key; i.u.ki.wScan = (ushort)MapVirtualKeyW(key, 0); i.u.ki.dwFlags = up ? 2u : 0;
            Win32.SendInput(1, &i, sizeof(Win32.INPUT));
        }
    }

    /// <summary>All four keys in one call, as programs send them.</summary>
    static unsafe void CopyLikeAProgram()
    {
        var keys = stackalloc Win32.INPUT[4];
        foreach (var (i, key, up) in ((int, ushort, bool)[])[(0, Ctrl, false), (1, 'C', false), (2, 'C', true), (3, Ctrl, true)])
        {
            keys[i] = new Win32.INPUT { type = 1 };
            keys[i].u.ki.wVk = key; keys[i].u.ki.wScan = (ushort)MapVirtualKeyW(key, 0); keys[i].u.ki.dwFlags = up ? 2u : 0;
        }
        Win32.SendInput(4, keys, sizeof(Win32.INPUT));
    }

    /// <summary>Ctrl+C from a program within a second after a drag looks like a dictionary and is ignored, so this waits longer.</summary>
    static async Task PressCopy(nint window) { await Task.Delay(1100); await PressIn(window, Ctrl, (ushort)'C'); }

    /// <summary>Keys go to whoever is in front, so nothing is pressed while that is another program.</summary>
    static async Task PressIn(nint window, params ushort[] keys)
    {
        True(Win32.GetForegroundWindow() == window, "another window is in front: " + Kind(Win32.GetForegroundWindow()));
        await Press(keys);
    }

    static async Task KeyTests()
    {
        var region = Target.Region(20, 12, 620, 400);
        await Live("live mouse: every global shortcut reaches its function", async () =>
        {
            var pressed = new List<GlobalAction>();
            var actions = Enum.GetValues<GlobalAction>();
            // Combinations that no other program has, on the keys F1 to F12 and then the digits.
            for (int i = 0; i < actions.Length; i++)
                App.Config.HotKeys[actions[i]] = new KeyCombo(i < 12 ? (PhysicalKey)((int)PhysicalKey.F1 + i) : (PhysicalKey)((int)PhysicalKey.Digit1 + i - 12), KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
            App.Config.HotKeysEnabled = true;
            AppController.Started = pressed.Add;
            try
            {
                App.Controller.RegisterHotKeys();
                Equal("", string.Join(", ", App.Controller.FailedHotKeys), "shortcuts that Windows refused");
                for (int i = 0; i < actions.Length; i++) await Press(Ctrl, Alt, Shift, (ushort)(i < 12 ? 0x70 + i : 0x31 + i - 12));
                Equal(string.Join(", ", actions), string.Join(", ", pressed));
                App.Config.HotKeysEnabled = false; App.Controller.RegisterHotKeys(); pressed.Clear();
                await Press(Ctrl, Alt, Shift, 0x70);
                Equal(0, pressed.Count, "shortcuts that are turned off");
            }
            finally { AppController.Started = null; App.Config.HotKeys.Clear(); App.Config.HotKeysEnabled = false; App.Controller.RegisterHotKeys(); }
        });
        await Live("live mouse: the toolbar starts a capture, is not in the picture, and is still there afterwards", async () =>
        {
            await Target.Set();
            using var expected = ScreenCapture.Capture(region);
            App.Config.ToolbarHintSeen = true;
            App.Config.WindowPlaces["toolbar"] = new WindowPlace(region.X + 8, region.Y + 200, 817, 78);
            async Task Click(int x, int y)
            {
                s_movedMouse = true; s_placed = null;
                MoveTo(x, y); await Task.Delay(150); MoveTo(x, y);
                Mouse(2); await Task.Delay(80); Mouse(4);
            }
            try
            {
                AppController.ShowHome();
                nint bar = await Until("the toolbar", () => OwnWindow(MainBar.Title));
                await Until("the keyboard for the toolbar", () => Win32.GetForegroundWindow() == bar);
                Win32.GetWindowRect(bar, out var place);
                await Task.Delay(400);
                // Programs for remote control and screen sharing see the same as this capture.
                int right = Math.Min(place.Right, Target.Bounds.X + Target.Bounds.Width);
                using (var seen = ScreenCapture.Capture(new PixelRect(place.Left, place.Top, right - place.Left, place.Bottom - place.Top)))
                {
                    Keep(seen, "toolbar");
                    var colors = new HashSet<Rgb>();
                    for (int y = 0; y < seen.Height; y += 2) for (int x = 0; x < seen.Width; x += 2) colors.Add(seen.Sample(x, y));
                    True(colors.Count > 30, $"{colors.Count} colors");
                }

                double scale = Displays.At(place.Left, place.Top).Scale;
                uint before = Win32.GetClipboardSequenceNumber();
                await Click(place.Left + (int)(60 * scale), (place.Top + place.Bottom) / 2);
                nint overlay = await Until("the overlay", () => Overlay());
                await Until("the keyboard for the overlay", () => Win32.GetForegroundWindow() == overlay);
                // The pointer still lies on the toolbar. Its own movements would end a drag that only consists of messages.
                await RealDrag((region.X, region.Y), (region.X + region.Width, region.Y + region.Height), w => w == overlay);
                await PressCopy(overlay);
                using (var copied = await ClipboardImage(before)) Equal(0.0, Difference(expected, copied), "the toolbar is not in the picture");
                await Task.Delay(500);
                Equal(bar, OwnWindow(MainBar.Title), "the same toolbar is there again");
                await Click(place.Right - (int)(33 * scale), (place.Top + place.Bottom) / 2);
                await Until("closing the toolbar", () => OwnWindow(MainBar.Title) == 0);
            }
            finally { MainBar.CloseWindow(); App.Config.WindowPlaces.Remove("toolbar"); }
        });
        await Live("live mouse: letters are commands in a pin and in the editor, whatever watches the keyboard", async () =>
        {
            using var other = new Stranger();
            try
            {
                await Target.Set();
                var pin = App.Controller.Pins.Pin(ScreenCapture.Capture(region), 1, region); nint own = pin.Window.Hwnd();
                pin.Window.ForceForeground(); await PostDrag(own, new PixelRect(region.X + 200, region.Y + 150, 0, 0)); await Until("the keyboard for the pin", () => Win32.GetForegroundWindow() == own && LetterKeys.IsTyping == false);
                var size = pin.Content.Image.Size;
                await PressIn(own, (ushort)'R'); await Until("the turned pin", () => pin.Content.Image.Size == new PixelSize(size.Height, size.Width));
                var turned = pin.Content.Image; await PressIn(own, (ushort)'F'); await Until("the mirrored pin", () => pin.Content.Image != turned);
                True(!other.Saw('R', 'F'), "commands stay in the pin"); App.Controller.Pins.CloseAll();

                PictureEditor.Show(ScreenCapture.Capture(region), 1); nint editor = await Until("the editor", () => OwnWindow(L.T("Edit picture")));
                await Until("the keyboard for the editor", () => Win32.GetForegroundWindow() == editor && LetterKeys.IsTyping == false); await Task.Delay(400);
                var r = BoundsOf(editor); int x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
                await PressIn(editor, (ushort)'A'); await PostDrag(editor, new PixelRect(x - 100, y - 60, 160, 20));
                // Shift goes the usual way and the letter does not, but together they still are the ellipse. The picture is for the eye.
                await PressIn(editor, Shift, (ushort)'R'); await PostDrag(editor, new PixelRect(x + 90, y - 60, 80, 50));
                await PressIn(editor, (ushort)'W'); await PostDrag(editor, new PixelRect(x - 60, y + 40, 0, 0)); await Task.Delay(200);
                True(LetterKeys.IsTyping == true, "W chose the text tool"); True(!other.Saw('A', 'W'), "commands stay in the editor");
                foreach (char c in "VIEETJ") await PressIn(editor, c); await Task.Delay(300); True(other.SawAll("VIETJ"), "a text goes through the programs for typing");
                using (var look = ScreenCapture.Capture(r)) Keep(look, "editor-typing");
            }
            finally { App.Controller.Pins.CloseAll(); foreach (var w in AwAUI.UI.Application.Current!.WindowManager!.Windows.ToList()) if (w.Title == L.T("Edit picture")) w.Close(); }
        });
        await Live("live mouse: a region, clicks beside it, the eraser and every tool with the real mouse", async () =>
        {
            await Target.Set();
            using var expected = ScreenCapture.Capture(region);
            float s = Displays.At(region.X, region.Y).Scale; s_movedMouse = true;
            async Task<nint> Capture()
            {
                s_placed = null; MoveTo(region.X + 30, region.Y + 30);
                App.Controller.Run(GlobalAction.Capture); nint overlay = await Until("the overlay", () => Overlay());
                await Until("the keyboard for the overlay", () => Win32.GetForegroundWindow() == overlay); await Task.Delay(250);
                await RealDrag((region.X, region.Y), (region.X + region.Width, region.Y + region.Height), w => w == overlay); await Task.Delay(400);
                return overlay;
            }
            Task Pull(nint own, float x0, float y0, float x1, float y1) => RealDrag((region.X + (int)(x0 * s), region.Y + (int)(y0 * s)), (region.X + (int)(x1 * s), region.Y + (int)(y1 * s)), w => w == own);
            async Task<Bitmap> Copied(nint own)
            {
                uint before = Win32.GetClipboardSequenceNumber(); await Task.Delay(1100); await PressIn(own, 13);
                var image = await ClipboardImage(before); await Until("the end of the capture", () => !CaptureSession.IsActive); return image;
            }

            nint own = await Capture();
            foreach (var (x, y) in new[] { (680f, 100f), (680f, 380f), (300f, 520f) })
            {
                await Pull(own, x, y, x, y);
                using (var look = ScreenCapture.Capture(Target.Bounds)) Keep(look, $"mouse-beside-{x}-{y}");
                True(CaptureSession.IsActive, $"the capture goes on after a click at {x}, {y}");
            }
            using (var image = await Copied(own)) Equal(0.0, Difference(expected, image), "clicks beside the region leave it as it is");

            // The second line of the window lies at 48 to 72, and the region begins at 12. The stroke begins and ends beside the region.
            own = await Capture(); await PressIn(own, (ushort)'E');
            foreach (float y in new[] { 40f, 48f, 56f }) await Pull(own, 24, y, 660, y);
            using (var look = ScreenCapture.Capture(region)) Keep(look, "mouse-erasing");
            using (var image = await Copied(own))
            {
                Keep(image, "mouse-eraser");
                int Dark(Bitmap b, float y0, float y1) { int n = 0; for (int y = (int)(y0 * s); y < (int)(y1 * s); y++) for (int x = (int)(32 * s); x < b.Width; x++) if (b.Sample(x, y).Luma < 120) n++; return n; }
                True(Dark(expected, 36, 60) > 300, "there is a text"); Equal(0, Dark(image, 36, 60), "it is gone"); Equal(Dark(expected, 100, 390), Dark(image, 100, 390), "the others are there");
            }

            // The right column shows no text, and there is nothing to blur. So the last row goes from right to left.
            static int Column(int i) => i < 6 ? i % 3 : 2 - i % 3;
            own = await Capture(); var keys = "123456789"; var missing = new List<string>();
            for (int i = 0; i < keys.Length; i++)
            {
                await PressIn(own, keys[i]); float x = 30 + Column(i) * 200, y = 30 + i / 3 * 125; await Pull(own, x, y, x + 130, y + 80);
                using var shown = ScreenCapture.Capture(region); Keep(shown, $"mouse-tool-{keys[i]}");
            }
            using (var image = await Copied(own))
            {
                Keep(image, "mouse-tools");
                // The copy has no handles and bars, so what differs in the field of a tool is what the tool drew.
                for (int i = 0; i < keys.Length; i++)
                {
                    int changed = 0, left = (int)((25 + Column(i) * 200) * s), top = (int)((25 + i / 3 * 125) * s);
                    for (int y = top; y < top + (int)(90 * s); y++) for (int x = left; x < left + (int)(140 * s); x++) if (expected.Sample(x, y) != image.Sample(x, y)) changed++;
                    if (changed < 100) missing.Add($"key {keys[i]}: {changed} pixels");
                }
                True(missing.Count == 0, "every tool draws, but " + string.Join(", ", missing));
            }

            own = await Capture(); await PressIn(own, (ushort)'1'); await Pull(own, 60, 60, 260, 200); await PressIn(own, Ctrl, (ushort)'Z'); await PressIn(own, (ushort)'1');
            await Pull(own, 620, 400, 560, 340); await Pull(own, 200, 150, 220, 160);
            using (var image = await Copied(own)) Equal((region.Width - (int)(60 * s), region.Height - (int)(60 * s)), (image.Width, image.Height), "resized at the corner, then moved");
        });
        await Live("live mouse: a capture from the first key to the last", async () =>
        {
            await Target.Set();
            using var expected = ScreenCapture.Capture(region);
            App.Config.HotKeys[GlobalAction.Capture] = new KeyCombo(PhysicalKey.F9, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
            App.Config.HotKeysEnabled = true;
            App.Controller.RegisterHotKeys();
            try
            {
                async Task<nint> Capture()
                {
                    // The keyboard goes to the display with the pointer.
                    s_movedMouse = true; s_placed = null; MoveTo(region.X + 30, region.Y + 30);
                    await Press(Ctrl, Alt, Shift, 0x78);
                    nint overlay = await Until("the overlay", () => Overlay());
                    await Until("the keyboard for the overlay", () => Win32.GetForegroundWindow() == overlay);
                    await PostDrag(overlay, region); await Task.Delay(300);
                    return overlay;
                }

                // Dictionaries copy after every drag of the mouse. That must not end the capture, but Ctrl+C of a person does.
                nint own = 0; uint untouched = 0;
                for (int i = 0; i < 5; i++)
                {
                if (own != 0) { CaptureSession.CancelCurrent(); await Until("the end of the capture", () => !CaptureSession.IsActive); }
                s_movedMouse = true; s_placed = null; MoveTo(region.X + 30, region.Y + 30);
                await Press(Ctrl, Alt, Shift, 0x78);
                own = await Until("the overlay", () => Overlay());
                await Until("the keyboard for the overlay", () => Win32.GetForegroundWindow() == own);
                untouched = Win32.GetClipboardSequenceNumber();
                await RealDrag((region.X, region.Y), (region.X + region.Width, region.Y + region.Height), w => w == own, then: CopyLikeAProgram);
                await Task.Delay(500);
                True(CaptureSession.IsActive && Win32.GetClipboardSequenceNumber() == untouched, $"the capture goes on after the copy of another program, round {i + 1}");
                }
                await PressCopy(own);
                using (var copied = await ClipboardImage(untouched)) Equal(0.0, Difference(expected, copied), "a drag with the real mouse, Ctrl+C");
                await Until("the end of the capture", () => !CaptureSession.IsActive);

                // An arrow is bent, and a text points at something. The picture is for the eye. Programs for typing Vietnamese
                // join letters that are pressed one after the other: they must not see commands, but the letters of a text.
                using var other = new Stranger();
                own = await Capture(); untouched = Win32.GetClipboardSequenceNumber();
                await PressIn(own, (ushort)'A'); await PostDrag(own, new PixelRect(region.X + 60, region.Y + 60, 240, 20));
                await PostDrag(own, new PixelRect(region.X + 180, region.Y + 70, 0, 60));
                await PressIn(own, (ushort)'W'); await PostDrag(own, new PixelRect(region.X + 60, region.Y + 260, 120, -60));
                True(LetterKeys.IsTyping == true, "W chose the text tool"); True(!other.Saw('A', 'W'), "commands stay in the capture");
                foreach (char c in "VIEETJ") await PressIn(own, c); True(other.SawAll("VIETJ"), "a text goes through the programs for typing"); PostMessageW(own, 0x102, ' ', 1);
                foreach (char c in "Look here") PostMessageW(own, 0x102, c, 1); await Task.Delay(300); using (var middle = ScreenCapture.Capture(region)) Keep(middle, "marks-typing");
                await PostKey(own, 13); await Task.Delay(100); await PostKey(own, 27); await Task.Delay(100); await PressCopy(own);
                using (var copied = await ClipboardImage(untouched)) { Keep(copied, "marks"); True(Difference(expected, copied) is > 0.005 and < 0.3, $"{Difference(expected, copied)}"); }
                await Until("the end of the capture", () => !CaptureSession.IsActive);

                // A mark is drawn, undone, brought back and undone again: the picture is the untouched one.
                nint window = await Capture();
                uint before = Win32.GetClipboardSequenceNumber();
                await PressIn(window, (ushort)'R');
                await PostDrag(window, new PixelRect(region.X + 300, region.Y + 200, 200, 120));
                await PressIn(window, Ctrl, (ushort)'Z'); await PressIn(window, Ctrl, (ushort)'Y'); await PressIn(window, Ctrl, (ushort)'Z');
                await PressCopy(window);
                using (var copied = await ClipboardImage(before)) Equal(0.0, Difference(expected, copied), "Ctrl+Z, Ctrl+Y, Ctrl+C");

                App.Config.FilenameTemplate = "typed";
                window = await Capture();
                await PressIn(window, Ctrl, (ushort)'S');
                var path = Path.Combine(ImageActions.SaveFolder, "typed.png");
                await Until("the file of Ctrl+S", () => File.Exists(path) && UiTests.Unlocked(path));
                await UiTests.CheckSaved(path, expected, ExportFormat.Png);

                window = await Capture();
                // The dialog keeps the thread of the windows until it closes, so somebody else has to press Esc.
                var title = L.T("Save screenshot");
                var person = Task.Run(async () =>
                {
                    nint dialog = await Until("the dialog of Ctrl+Shift+S", () => OwnWindow(title));
                    try
                    {
                        await Until("the keyboard for the dialog", () => Win32.GetForegroundWindow() == dialog);
                        // The dialog is on the screen before it listens to keys, so Esc is pressed until it is gone.
                        for (int i = 0; i < 15 && OwnWindow(title) != 0; i++) { await Task.Delay(400); if (Win32.GetForegroundWindow() == dialog) await Press(27); }
                        await Until("the end of the dialog", () => OwnWindow(title) == 0);
                    }
                    // Never leave it on the screen, whatever happened: WM_COMMAND with "Cancel".
                    finally { if (OwnWindow(title) != 0) PostMessageW(dialog, 0x111, 2, 0); }
                });
                await PressIn(window, Ctrl, Shift, (ushort)'S');
                await person;
                await Until("the end of the capture", () => !CaptureSession.IsActive || Overlay() != 0);
                CaptureSession.CancelCurrent();

                // Esc goes back one step at a time, and with Enter the picture is copied.
                window = await Capture();
                await PressIn(window, 27); True(CaptureSession.IsActive, "the first Esc only gives up the region");
                await PressIn(window, 27); await Until("the end of the capture", () => !CaptureSession.IsActive);
                window = await Capture();
                before = Win32.GetClipboardSequenceNumber();
                await PressIn(window, 13);
                using (var copied = await ClipboardImage(before)) Equal(0.0, Difference(expected, copied), "Enter");
            }
            finally { CaptureSession.CancelCurrent(); App.Config.FilenameTemplate = FilenameTemplate.Default; App.Config.HotKeys.Clear(); App.Config.HotKeysEnabled = false; App.Controller.RegisterHotKeys(); }
        });
    }
}
