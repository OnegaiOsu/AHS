using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace HSAssist.Desktop;

internal static class Pointers
{
    /// <summary>
    /// Whether the mouse is on this control or on something in it. A handler gets more than that: what happens in an open list
    /// passes through the button it hangs from, and so through all that button is in, though the list lies somewhere else.
    /// </summary>
    public static bool IsIn(this PointerEventArgs e, Visual control) => e.Source is Visual on && (on == control || control.IsVisualAncestorOf(on));
}
