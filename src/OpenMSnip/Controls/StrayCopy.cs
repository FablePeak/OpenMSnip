using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using OpenMSnip.Core;
using OpenMSnip.Native;

namespace OpenMSnip.Controls;

/// <summary>
/// Dictionaries and similar programs press Ctrl+C by themselves after every drag and double click, to get the text that was selected.
/// Where Ctrl+C copies a picture, that would end a capture or replace what is on the clipboard. Such a key comes from a program, soon
/// after the mouse, and together with its Ctrl key. People who control this computer from afar send keys through a program as well,
/// but not both at the same moment. Text that is selected in a window of this program can still be copied by others.
/// </summary>
static class StrayCopy
{
    /// <summary>
    /// Milliseconds after a selection in which other programs react to it: many ask for the text in another way first. And between two
    /// keys that no person presses so quickly.
    /// </summary>
    const int Reaction = 1000, Together = 40;
    const long Never = long.MinValue / 2;

    /// <summary>Whether the input that is being handled was made by a program. Tests put their own answer here.</summary>
    internal static Func<bool> FromProgram { get; set; } = Win32.IsInputInjected;
    /// <summary>The time of the input itself: the first picture with the bars takes a while, and keys wait meanwhile.</summary>
    internal static Func<long> Clock { get; set; } = () => Win32.GetMessageTime();
    /// <summary>Whether the middle button or one at the side of the mouse is down. Such a button is often set to press Ctrl+C.</summary>
    internal static Func<bool> OtherButton { get; set; } = () => Win32.GetAsyncKeyState(4) < 0 || Win32.GetAsyncKeyState(5) < 0 || Win32.GetAsyncKeyState(6) < 0;

    static readonly ClickCounter s_clicks = new();
    static Point s_start;
    /// <summary>The button is down, and what is done with it selects something.</summary>
    static bool s_selecting;
    /// <summary>Ctrl on the keyboard itself is down. A C from a program that gives keys another meaning is then meant by the user.</summary>
    static bool s_held;
    static long s_selected = Never, s_control = Never;

    /// <summary>Lets the root of a window tell about its input. The selection and the key can be in different windows.</summary>
    public static Div Watch(Div root)
    {
        root.OnPointerDownCapture += PointerDown;
        root.OnPointerMoveCapture += PointerMove;
        root.OnPointerUpCapture += PointerUp;
        root.OnKeyDownCapture += KeyDown;
        root.OnKeyUpCapture += KeyUp;
        return root;
    }

    static void PointerDown(PointerEvent e)
    {
        Released(e.Modifiers);
        if (e.Button != PointerButtons.Left) return;
        (s_start, s_selecting) = (e.Position, s_clicks.Press(e) > 1);
    }

    static void PointerMove(PointerEvent e)
    {
        if (!e.Buttons.HasFlag(PointerButtons.Left)) return;
        s_selecting |= Geometry.Distance(s_start, e.Position) > 4;
        // A drag into another program ends there.
        if (s_selecting) s_selected = Clock();
    }

    static void PointerUp(PointerEvent e) { if (s_selecting && e.Button == PointerButtons.Left) (s_selecting, s_selected) = (false, Clock()); }

    /// <summary>Ctrl may have come up while another program had the keyboard. Input without it tells.</summary>
    static void Released(KeyModifiers modifiers) { if (s_held && !modifiers.Has(KeyModifiers.Control) && !FromProgram()) s_held = false; }

    static bool IsControl(KeyEvent e) => e.PhysicalKey is PhysicalKey.ControlLeft or PhysicalKey.ControlRight;

    static void KeyDown(KeyEvent e)
    {
        if (!IsControl(e)) { Released(e.Modifiers); return; }
        bool program = FromProgram();
        if (!program) s_held = true;
        if (!e.IsRepeat) s_control = program ? Clock() : Never;
    }

    static void KeyUp(KeyEvent e) { if (IsControl(e) && !FromProgram()) s_held = false; else Released(e.Modifiers); }

    /// <summary>Whether this key is a Ctrl+C that has to be ignored. Asked where it would copy something else than a text.</summary>
    public static bool Is(KeyEvent e)
    {
        if (e.PhysicalKey != PhysicalKey.KeyC || e.Modifiers != KeyModifiers.Control || s_held || !FromProgram()) return false;
        long now = Clock();
        if (now - s_selected > Reaction || now - s_control > Together || OtherButton()) return false;
        Log.Info("copy", "Ignored a Ctrl+C that another program sent after a selection");
        return true;
    }
}
