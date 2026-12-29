using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using AwAUI.Platform;
using OpenMSnip.Controls;
using OpenMSnip.Native;

namespace OpenMSnip.Services;

/// <summary>Uses the clipboard for a moment and puts back everything that was on it, in every format.</summary>
public static class BorrowedClipboard
{
    /// <summary>Pictures lie there uncompressed, once for each format.</summary>
    const long Limit = 128L << 20;
    public const uint UnicodeText = 13;
    /// <summary>Says that the content was put there by the app and only for a moment, or put back by it.</summary>
    const string Mark = "OpenMSnip Restored";
    const string Hidden = "ExcludeClipboardContentFromMonitorProcessing", History = "CanIncludeInClipboardHistory", Cloud = "CanUploadToCloudClipboard";

    static readonly SemaphoreSlim s_gate = new(1, 1);
    static int s_loan;

    public static ClipboardItem TextItem(string text) => new(UnicodeText, Encoding.Unicode.GetBytes(text.ReplaceLineEndings("\r\n") + "\0"));

    /// <summary>Formats that ask Windows not to put the content into its clipboard history or on other devices, and the mark of the app.</summary>
    public static ClipboardItem[] Marks(IRawClipboard raw) => [.. ((string[])[Hidden, History, Cloud, Mark]).Select(name => new ClipboardItem(raw.Format(name), new byte[4]))];

    public static string? TextIn(IClipboardContent content)
    {
        if (!content.TryRead(UnicodeText, Limit, out var data) || data is null) return null;
        var text = Encoding.Unicode.GetString(data);
        return text.IndexOf('\0') is >= 0 and var end ? text[..end] : text;
    }

    /// <summary>Everything on the clipboard. Null when it could not be put back completely, or when a password manager watches over it.</summary>
    static List<ClipboardItem>? Snapshot(IRawClipboard raw, IClipboardContent content)
    {
        var formats = content.Formats;
        // Files that exist only inside another program, such as attachments, are handed out one by one and only by that program.
        if (formats.Contains(raw.Format("FileContents"))) return null;
        bool own = formats.Contains(raw.Format(Mark));
        if (!own && (formats.Contains(raw.Format(Hidden)) || formats.Contains(raw.Format("Clipboard Viewer Ignore"))
            || content.TryRead(raw.Format(History), 64, out var allowed) && allowed is { Length: >= 4 } && BinaryPrimitives.ReadInt32LittleEndian(allowed) == 0)) return null;
        // The last one names a window of the program that copied, which no longer answers for the content.
        uint[] skipped = [.. Marks(raw).Select(m => m.Format), raw.Format("DataObject")];
        var items = new List<ClipboardItem>();
        long left = Limit;
        var clock = Stopwatch.StartNew();
        foreach (var format in formats)
        {
            if (skipped.Contains(format)) continue;
            // Some programs calculate each format only now.
            if (clock.ElapsedMilliseconds > 1000 || !content.TryRead(format, left, out var data)) return null;
            if (data is null) continue;
            left -= data.Length;
            items.Add(new(format, data));
        }
        return items;
    }

    static void Restore(IRawClipboard raw, IClipboardContent content, List<ClipboardItem> kept) => content.Replace(kept.Count == 0 ? [] : [.. kept, .. Marks(raw)]);

    static async Task<List<ClipboardItem>?> SnapshotAsync(IRawClipboard raw)
    {
        List<ClipboardItem>? kept = null;
        await Task.Run(() => raw.Use(c => kept = Snapshot(raw, c)));
        return kept;
    }

    /// <summary>What the user, or another program, does while the clipboard is borrowed.</summary>
    sealed class Bystander : IDisposable
    {
        readonly IOtherPrograms _programs;
        readonly IDisposable _watch;
        volatile bool _acted, _copied;
        /// <summary>A key or a button was pressed.</summary>
        public bool Acted { get => _acted; set => _acted = value; }
        /// <summary>Somebody else copied something. What comes to the clipboard from now on is theirs.</summary>
        public bool Copied => _copied;

        public Bystander(IOtherPrograms programs) => (_programs, _watch) = (programs, programs.Watch(m => _acted |= m.Kind == MouseKind.Down, OnKey));

        void OnKey(int key, bool down)
        {
            const int Insert = 0x2D;
            if (!down) return;
            _acted = true;
            if (key is 'C' or 'X' or Insert && _programs.Modifiers.Has(KeyModifiers.Control)) _copied = true;
        }

        public void Dispose() => _watch.Dispose();
    }

    /// <summary>Lets the active program copy its selection and takes the text away again. Null when it copied nothing.</summary>
    /// <param name="asked">The user gave a command. Otherwise nobody knows of the copy, and it has to vanish whatever the user does meanwhile.</param>
    public static async Task<string?> CopyAsync(int patience, bool asked = true)
    {
        var programs = OtherPrograms.Current;
        if (programs.Clipboard is not { } raw || !await s_gate.WaitAsync(0)) return null;
        int loan = Interlocked.Increment(ref s_loan);
        Bystander? user = null;
        try
        {
            var from = programs.Active;
            user = new Bystander(programs);
            // Looking at everything takes a while. The keys must not go to another program, where they could mean something else.
            if (await SnapshotAsync(raw) is not { } kept || user.Copied || programs.Active.Window != from.Window) return null;
            uint before = raw.Version;
            await programs.PressAsync('C');
            string? text = null;
            bool done = false;
            var clock = Stopwatch.StartNew();
            while (!done && !user.Copied && clock.ElapsedMilliseconds < patience)
            {
                await Task.Delay(8);
                if (raw.Version == before || user.Copied) continue;
                bool last = clock.ElapsedMilliseconds > patience - 40;
                // Reading and putting back in one go: nothing can come between, and the history of Windows has hardly time to notice.
                await Task.Run(() => raw.Use(c =>
                {
                    if (!Wrote(c, from)) { done = true; return; }
                    text = CopiedWithoutSelection(raw, c) ? "" : TextIn(c);
                    if (text is null && !last) return;
                    Restore(raw, c, kept);
                    done = true;
                }));
            }
            // The repeats of a shortcut that is still held say nothing.
            if (asked) user.Acted = false;
            _ = WatchLateCopy(raw, from, kept, done ? raw.Version : before, loan, user, clock, expected: !asked && !done);
            user = null;
            return string.IsNullOrEmpty(text) ? null : text;
        }
        finally { user?.Dispose(); s_gate.Release(); }
    }

    /// <summary>Apps from the store show their window through another process, and some programs do not leave a name.</summary>
    static bool Wrote(IClipboardContent content, ActiveProgram program) => content.Owner == program.Process || content.Owner == 0 || program.WindowClass == "ApplicationFrameWindow";

    /// <summary>Visual Studio Code and its relatives copy the whole line when nothing is selected, and say so.</summary>
    static bool CopiedWithoutSelection(IRawClipboard raw, IClipboardContent content) =>
        content.TryRead(raw.Format("Chromium Web Custom MIME Data Format"), 1 << 20, out var data) && data is not null && data.AsSpan().IndexOf(Encoding.Unicode.GetBytes("\"isFromEmptySelection\":true")) >= 0;

    /// <summary>Milliseconds after the key in which nobody has chosen "Copy" in a menu yet, so that a copy is still the borrowed one.</summary>
    internal static int Soon { get; set; } = 600;

    /// <summary>
    /// A slow program may copy after the wait, which would leave its text on the clipboard. What the user does counts more, but a click
    /// or a turn of the wheel does not call back a copy that the program is <paramref name="expected"/> to make because of our key.
    /// </summary>
    static async Task WatchLateCopy(IRawClipboard raw, ActiveProgram from, List<ClipboardItem> kept, uint version, int loan, Bystander user, Stopwatch clock, bool expected)
    {
        using (user)
            for (int i = 0; i < 30 && !Over(); i++)
            {
                await Task.Delay(50);
                if (raw.Version == version || Over()) continue;
                if (await Task.Run(() => raw.Use(c => { if (Wrote(c, from)) Restore(raw, c, kept); }))) (version, expected) = (raw.Version, false);
            }

        bool Over() => user.Copied || loan != s_loan || user.Acted && !(expected && clock.ElapsedMilliseconds < Soon);
    }

    /// <summary>Pastes a text into the active program. False when the clipboard could not be borrowed, and then nothing was pressed.</summary>
    public static async Task<bool> PasteAsync(string text)
    {
        var programs = OtherPrograms.Current;
        if (programs.Clipboard is not { } raw) return false;
        await s_gate.WaitAsync();
        Interlocked.Increment(ref s_loan);
        try
        {
            if (await SnapshotAsync(raw) is not { } kept || !await Task.Run(() => raw.Use(c => c.Replace([TextItem(text), .. Marks(raw)])))) return false;
            uint version = raw.Version;
            await Task.Delay(40);
            await programs.PressAsync('V');
            // The program reads the clipboard only after it handled the key.
            await Task.Delay(350);
            // Something that was copied in the meantime is newer and stays.
            if (raw.Version == version) await Task.Run(() => raw.Use(c => Restore(raw, c, kept)));
            return true;
        }
        finally { s_gate.Release(); }
    }
}
