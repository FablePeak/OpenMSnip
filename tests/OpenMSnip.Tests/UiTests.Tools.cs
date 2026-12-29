using AwAUI;
using AwAUI.Graphics;
using AwAUI.Headless;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using OpenMSnip.Capture;
using OpenMSnip.Controls;
using OpenMSnip.Core;
using static OpenMSnip.Tests.T;

namespace OpenMSnip.Tests;

/// <summary>Every drawing tool goes the same way in a capture, in the editor and on a pin.</summary>
public static partial class UiTests
{
    /// <summary>A place to draw on. At gives the point in the window for a point of the marks.</summary>
    sealed record Canvas(HeadlessWindow Window, Func<HeadlessWindow> Bar, AnnotationInteractor Ink, Bitmap Below, Func<Point, Point> At)
    {
        public Point In(float x, float y) => new(Ink.Limit.X + x, Ink.Limit.Y + y);
        /// <summary>What would be saved now.</summary>
        public Bitmap Picture() => AnnotationRenderer.Export(Below, 1, Ink.Limit, Ink.Items, new ExportOptions());
        public Task Pull(Point from, Point to, KeyModifiers m = None) => Drag(Window, At(from), At(to), m);
        public Task Tap(Point p) => Click(Window, At(p));
        public Task Key(PhysicalKey key, KeyModifiers m = None) => Stroke(Window, key, m);

        public async Task Choose(ToolKind tool)
        {
            string group = tool switch
            {
                ToolKind.Ellipse or ToolKind.Spotlight => "Rectangle", ToolKind.Highlighter or ToolKind.Line => "Pen", ToolKind.Blur => "Mosaic", _ => AnnotationToolbar.Name(tool),
            };
            await Rest();
            await Push(Bar(), group);
            if (Ink.Tool != tool) await Push(Bar(), AnnotationToolbar.Name(tool));
            Equal(tool, Ink.Tool);
        }

        /// <summary>Nothing is chosen anymore, neither a mark nor a tool.</summary>
        public async Task Rest() { for (int i = 0; i < 4 && (Ink.Editing is not null || Ink.Selected is not null || Ink.Tool is not null); i++) await Key(PhysicalKey.Escape); }

        public async Task<Annotation> Draw(ToolKind tool)
        {
            await Choose(tool);
            if (tool == ToolKind.Text) { await Tap(In(60, 60)); await Frames(60); Window.TypeText("abc"); await Frames(); await Key(PhysicalKey.Enter); }
            else await Pull(In(60, 50), In(170, 130));
            return Ink.Items[^1];
        }

        /// <summary>A place where a press takes the mark itself, and none of its handles.</summary>
        public Point Hold()
        {
            var limit = Ink.Limit;
            for (float y = limit.Y + 8; y < limit.Bottom - 8; y += 2)
                for (float x = limit.X + 8; x < limit.Right - 8; x += 2)
                    if (new Point(x, y) is var p && Ink.Doc.HitMoveIndex(p, null, null, false) == 0 && Ink.Items[0].HitHandle(p, 12) is null) return p;
            throw new AssertException($"{Ink.Items[0].Tool} cannot be taken anywhere");
        }

        public async Task Clear() { if (Ink.Items.Count > 0) { await Choose(ToolKind.Eraser); await Push(Bar(), "Removes every mark"); } await Rest(); Equal(0, Ink.Items.Count); }
    }

    static int Different(Bitmap a, Bitmap b, Func<int, int, bool> where, int by = 40)
    {
        Equal(a.Size, b.Size); int n = 0;
        for (int y = 0; y < a.Height; y++) for (int x = 0; x < a.Width; x++)
            if (where(x, y) && a.Sample(x, y) is var p && b.Sample(x, y) is var q && Math.Abs(p.R - q.R) + Math.Abs(p.G - q.G) + Math.Abs(p.B - q.B) > by) n++;
        return n;
    }

    static async Task EveryCase(Canvas c, ToolKind tool, string where)
    {
        string What(string s) => $"{where}, {tool}: {s}";
        var ink = c.Ink;
        bool inks = tool is ToolKind.Pen or ToolKind.Highlighter, plainStyle = tool is ToolKind.Mosaic or ToolKind.Blur or ToolKind.Spotlight;
        using var blank = c.Picture();

        var mark = await c.Draw(tool);
        Equal((1, tool), (ink.Items.Count, mark.Tool), What("drawn"));
        var bounds = mark.Bounds.Inflate(10).Offset(-ink.Limit.X, -ink.Limit.Y);
        using (var drawn = c.Picture())
        {
            True(Different(blank, drawn, (x, y) => bounds.Contains(new Point(x, y))) > 40, What("it is in the picture"));
            if (tool != ToolKind.Spotlight) Equal(0, Different(blank, drawn, (x, y) => !bounds.Contains(new Point(x, y)), 6), What("the rest of the picture stays"));
            await c.Rest(); Pointer(c.Window, RawPointerEventType.Move, c.At(c.In(285, 185))); await Frames(60);
            var origin = c.At(ink.Limit.TopLeft);
            using var screen = c.Window.Framebuffer!.Crop(new PixelRect((int)MathF.Round(origin.X), (int)MathF.Round(origin.Y), blank.Width, blank.Height));
            int other = Different(screen, drawn, (x, y) => x is > 14 and < 270 && y is > 14 and < 170, 60);
            True(other < 60, What($"what is shown is what is saved, but {other} pixels are not"));
        }

        await c.Key(PhysicalKey.KeyZ, Ctrl); Equal(0, ink.Items.Count, What("undone"));
        using (var undone = c.Picture()) Equal(0, Different(blank, undone, (_, _) => true, 0), What("nothing is left of it"));
        await c.Key(PhysicalKey.KeyY, Ctrl); Equal(mark, ink.Items.Single(), What("done again"));

        // ---- moved ----
        var hold = c.Hold();
        await c.Pull(hold, new Point(hold.X + 24, hold.Y + 16));
        var moved = ink.Items.Single();
        True(moved.Id == mark.Id && MathF.Abs(moved.Bounds.X - mark.Bounds.X - 24) < 1 && MathF.Abs(moved.Bounds.Y - mark.Bounds.Y - 16) < 1 && MathF.Abs(moved.Bounds.Width - mark.Bounds.Width) < 1, What($"moved from {mark.Bounds} to {moved.Bounds}"));

        // ---- every handle ----
        foreach (var grip in moved.Handles().Select(h => h.Grip).ToList())
        {
            if (ink.Selected is null) await c.Tap(c.Hold());
            Equal(0, ink.Selected, What("chosen with a click"));
            var at = moved.Handles().First(h => h.Grip == grip).Point; var center = moved is Annotation.Step s ? s.Center : moved.Bounds.Center;
            float Away(float v, float from) => MathF.Abs(v - from) < 2 ? 0 : v > from ? 12 : -12;
            var by = grip.Handle == AnnotationHandle.Insert ? new Point(12, -12) : new Point(Away(at.X, center.X), Away(at.Y, center.Y));
            await c.Pull(at, new Point(at.X + by.X, at.Y + by.Y));
            var changed = ink.Items.Single(); True(changed.Id == moved.Id && !changed.Equals(moved), What($"{grip} changes it"));
            await c.Key(PhysicalKey.KeyZ, Ctrl); Equal(moved, ink.Items.Single(), What($"{grip} taken back"));
        }

        // ---- size, color, copy, remove ----
        if (ink.Selected is null) await c.Tap(c.Hold());
        if (tool != ToolKind.Spotlight) { await c.Key(PhysicalKey.BracketRight); True(!ink.Items.Single().Style.Equals(moved.Style), What("thicker")); await c.Key(PhysicalKey.BracketLeft); }
        if (!plainStyle) { await Push(c.Bar(), "#34c759"); Equal(AnnotationStyle.Presets[3], ink.Items.Single().Style.Color, What("color")); }
        await c.Key(PhysicalKey.KeyD, Ctrl); Equal(2, ink.Items.Count, What("doubled")); True(ink.Items[0].Id != ink.Items[1].Id && ink.Items.All(i => i.Tool == tool));
        // The row gets two more buttons, and the one of a pin is a window of its own that follows a little later.
        await WaitFor(() => Has(c.Bar(), "Behind the next mark"), "the row for two marks"); await Frames(60);
        await Push(c.Bar(), "Remove this mark"); Equal(1, ink.Items.Count, What("the copy is removed"));
        // A second click at the same place would open the text.
        if (tool == ToolKind.Text) await Frames((int)ClickCounter.Interval + 60);
        await c.Tap(c.Hold()); True(ink is { Selected: 0, Editing: null }, What($"chosen for removing: {ink.Selected}, {ink.Editing}")); await c.Key(PhysicalKey.Delete); Equal(0, ink.Items.Count, What("removed with the key"));

        // ---- erased ----
        mark = await c.Draw(tool); float level = (mark is Annotation.Step step ? step.Center : mark.Bounds.Center).Y; await c.Choose(ToolKind.Eraser); await c.Pull(new Point(ink.Limit.X + 12, level), new Point(ink.Limit.Right - 12, level));
        Equal(inks ? 2 : 0, ink.Items.Count, What("erased with a stroke")); True(ink.Items.All(i => i.Tool == tool), What("the picture below is not erased with it"));
        await c.Key(PhysicalKey.KeyZ, Ctrl); Equal(mark, ink.Items.Single(), What("erasing is taken back")); await c.Clear();
        await c.Choose(ToolKind.Eraser); await c.Pull(c.In(20, 100), c.In(200, 100)); True(ink.Items.Single() is Annotation.Cover); mark = await c.Draw(tool); Equal(mark, ink.Items[^1], What("drawn over an erased place")); Equal(2, ink.Items.Count);
        await c.Rest(); await c.Key(PhysicalKey.KeyZ, Ctrl); await c.Key(PhysicalKey.KeyZ, Ctrl); Equal(0, ink.Items.Count);

        // ---- other ways to draw ----
        await c.Choose(tool);
        if (tool == ToolKind.Text)
        {
            await c.Tap(c.In(60, 60)); await c.Key(PhysicalKey.Escape); Equal(0, ink.Items.Count, What("given up"));
            await c.Choose(tool); await c.Pull(c.In(60, 60), c.In(150, 120)); await Frames(60); c.Window.TypeText("abc"); await Frames(); await c.Key(PhysicalKey.Enter); True(ink.Items.Single() is Annotation.Label { Tail: not null }, What("with a line")); await c.Clear();
        }
        else
        {
            await c.Tap(c.In(100, 100)); Equal(tool == ToolKind.Step ? 1 : 0, ink.Items.Count, What("a click")); await c.Clear();
            await c.Choose(tool); await c.Pull(c.In(170, 130), c.In(60, 50)); mark = ink.Items.Single(); if (mark is Annotation.Shape { Box: var box }) Equal(new Size(110, 80), new Size(MathF.Round(box.Width), MathF.Round(box.Height)), What("from the other corner")); await c.Clear();
            await c.Choose(tool); await c.Pull(c.In(230, 140), c.In(420, 330)); var limit = ink.Limit.Inflate(0.5f);
            True(ink.Items.Single() switch { Annotation.Shape a => limit.Contains(a.Box.TopLeft) && limit.Inflate(0.5f).Contains(a.Box.BottomRight), Annotation.Line a => limit.Contains(a.End), Annotation.Freehand a => a.Points.All(limit.Contains), Annotation.Step a => limit.Contains(a.Tail!.Value), Annotation.Label or Annotation.Cover => false }, What("it ends at the edge")); await c.Clear();
            await c.Choose(tool); await c.Pull(c.In(60, 50), c.In(170, 80), Shift);
            True(ink.Items.Single() switch { Annotation.Shape a => MathF.Abs(a.Box.Width - a.Box.Height) < 0.6f, Annotation.Line a => MathF.Abs(a.End.Y - a.Start.Y) < 0.6f, Annotation.Freehand a => a.Points.Length == 2 && MathF.Abs(a.Points[1].Y - a.Points[0].Y) < 0.6f, _ => true }, What("straight with Shift")); await c.Clear();
        }
        // Esc while the button is held.
        if (tool != ToolKind.Text)
        {
            await c.Choose(tool); s_time += TimeSpan.FromSeconds(1); var (a, b) = (c.At(c.In(60, 50)), c.At(c.In(170, 130)));
            Pointer(c.Window, RawPointerEventType.Move, a); Pointer(c.Window, RawPointerEventType.Down, a, PointerButtons.Left, PointerButtons.Left); Pointer(c.Window, RawPointerEventType.Move, b, PointerButtons.None, PointerButtons.Left);
            await c.Key(PhysicalKey.Escape); Pointer(c.Window, RawPointerEventType.Up, b, PointerButtons.Left); await Frames(); Equal(0, ink.Items.Count, What("given up with Esc"));
        }
        await c.Rest();
        await c.Draw(tool); await c.Rest();
    }

    static async Task ToolScenarios()
    {
        foreach (var tool in Enum.GetValues<ToolKind>().Where(t => t != ToolKind.Eraser))
        {
            await TestAsync($"ui tools: {AnnotationToolbar.Name(tool)} in a capture, every case", () => WithPlainStyle(async () =>
            {
                Canvas? canvas = null; Bitmap? expected = null;
                var r = await After(async w =>
                {
                    var view = (CaptureView)((DesktopApplicationLifetime)Application.Current!.Lifetime!).Windows.First(x => x.Host?.Window == w).Content!;
                    canvas = new(w, () => w, view.Ink, Desktop(1280, 720), p => p);
                    await EveryCase(canvas, tool, "capture"); expected = canvas.Picture(); await Stroke(w, PhysicalKey.Enter);
                });
                Equal(0, Different(expected!, r!.Render(), (_, _) => true, 0), "the result");
            }));
            await TestAsync($"ui tools: {AnnotationToolbar.Name(tool)} in the editor, every case", () => WithPlainStyle(async () =>
            {
                using var picture = Desktop(1280, 720).Crop(s_region);
                var t = await OpenEditor(picture);
                var canvas = new Canvas(t.Window, () => t.Window, t.View.Ink, picture, p => t.At(p.X, p.Y));
                await EveryCase(canvas, tool, "editor"); using var expected = canvas.Picture();
                Equal(0, Different(expected, await t.Finish(), (_, _) => true, 0), "the result"); CloseAll();
            }));
            await TestAsync($"ui tools: {AnnotationToolbar.Name(tool)} on a pin, every case", () => WithPlainStyle(() => OnDesk(async () =>
            {
                using var picture = Desktop(1280, 720).Crop(s_region);
                var pin = App.Controller.Pins.Pin(picture.Clone(), 1, new PixelRect(700, 400, 300, 200)); await Frames(100);
                await Click(PinWindow, new Point(40, 40)); await Stroke(PinWindow, PhysicalKey.KeyE); await Frames(60);
                var canvas = new Canvas(PinWindow, () => PinTools, pin.View.Ink!, picture, p => new Point(p.X + Pins.PinWindow.Margin, p.Y + Pins.PinWindow.Margin));
                await EveryCase(canvas, tool, "pin"); using var expected = canvas.Picture();
                await Push(PinTools, "Done"); await Frames(60); Equal(0, Different(expected, pin.Content.Image, (_, _) => true, 0), "the result");
            })));
        }
    }

    /// <summary>The style that was used last is remembered, and here it changes with every test.</summary>
    static async Task WithPlainStyle(Func<Task> body)
    {
        var c = App.Config; var before = (c.LineWidth, c.FontSize, c.BlockSize, c.ColorIndex);
        (c.LineWidth, c.FontSize, c.BlockSize, c.ColorIndex) = (4, 18, 10, 0); AnnotationToolbar.ForgetLast();
        try { await body(); }
        finally { (c.LineWidth, c.FontSize, c.BlockSize, c.ColorIndex) = before; AnnotationToolbar.ForgetLast(); }
    }
}
