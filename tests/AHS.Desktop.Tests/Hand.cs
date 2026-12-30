using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;

namespace HSAssist.Desktop.Tests;

/// <summary>The mouse and the keys in one window. They go in where the system's do; places are given in a control's own pixels.</summary>
internal class Hand
{
    protected Hand() { }
    public Hand(Window window) => Window = window;

    public Window Window { get; protected init; } = null!;

    // ---- What is on the screen ---------------------------------------------------------------------

    public Point At(Visual on, double x, double y) => on.TranslatePoint(new Point(x, y), Window) ?? throw new InvalidOperationException($"{on} is not in the window.");

    /// <summary>What shows of a kind now, in the window and in the lists and menus open over it.</summary>
    public IEnumerable<T> Seen<T>() where T : Visual => (Window.GetVisualAncestors().LastOrDefault() ?? Window).GetVisualDescendants().OfType<T>().Where(v => v.IsEffectivelyVisible);

    /// <summary>An item of the menu that is open, by how its text begins.</summary>
    public MenuItem Item(string begins) => Seen<MenuItem>().FirstOrDefault(i => TextOf(i).StartsWith(begins, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException($"No \"{begins}\" among: {string.Join(", ", Seen<MenuItem>().Select(TextOf))}");
    private static string TextOf(MenuItem item) => item.Header as string ?? (item.Header as TextBlock)?.Text ?? "";

    /// <summary>A picture of the window as it is now, for a look at it.</summary>
    public void Picture(string file)
    {
        Ui.Pump(60);
        using var frame = Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was drawn.");
        frame.Save(file, PngBitmapEncoderOptions.Default);
    }

    // ---- The mouse ---------------------------------------------------------------------------------

    public void Move(Point to, bool pressed = false, RawInputModifiers keys = 0) { Window.MouseMove(to, pressed ? keys | RawInputModifiers.LeftMouseButton : keys); Ui.Pump(); }
    public void Down(Point at, MouseButton button = MouseButton.Left, RawInputModifiers keys = 0) { Move(at, keys: keys); Window.MouseDown(at, button, keys); Ui.Pump(); }
    public void Up(Point at, MouseButton button = MouseButton.Left, RawInputModifiers keys = 0) { Window.MouseUp(at, button, keys); Ui.Pump(); }

    public void Click(Visual on, double x, double y, MouseButton button = MouseButton.Left, RawInputModifiers keys = 0) => Click(At(on, x, y), button, keys);
    public void Click(Point at, MouseButton button = MouseButton.Left, RawInputModifiers keys = 0) { Down(at, button, keys); Up(at, button, keys); }

    /// <summary>Presses at one place, moves to another in ten steps and lets go there (unless it is to be held).</summary>
    public void Drag(Point from, Point to, RawInputModifiers keys = 0, bool letGo = true)
    {
        Down(from, keys: keys);
        for (int i = 1; i <= 10; i++) Move(from + (to - from) * i / 10, pressed: true, keys);
        if (letGo) Up(to, keys: keys);
    }

    public void Wheel(Point at, double lines, RawInputModifiers keys = 0) { Move(at, keys: keys); Window.MouseWheel(at, new Vector(0, lines), keys); Ui.Pump(); }

    /// <summary>Presses closer together than a double-click are one: the next is a first press again.</summary>
    public static void Apart() => Ui.Pump(550);

    public void Press(Key key, RawInputModifiers keys = 0)
    {
        Window.KeyPress(key, keys, PhysicalKey.None, null);
        if (Window.IsVisible) Window.KeyRelease(key, keys, PhysicalKey.None, null);       // a dialog's Enter closes it
        Ui.Pump();
    }

    /// <summary>Text typed into whatever has the keyboard.</summary>
    public void Type(string text) { Window.KeyTextInput(text); Ui.Pump(); }
}
