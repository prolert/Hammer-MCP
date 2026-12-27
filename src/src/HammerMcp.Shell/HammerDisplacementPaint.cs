using System.Globalization;
using HammerMcp.Core.Maps;

namespace HammerMcp.Shell;

// Hammer++ 8873. One standard non-spatial Raise/Lower click creates one entry in Hammer's history.
// Everything is addressed to windows in the selected process. Never send foreground input.
public sealed partial class HammerBrushWindow
{
    private const int FaceEdit = 0x8091;
    private const uint SelectTab = 0x400 + 101, GetTab = 0x130b;
    private const int PowerEdit = 1478, BrushList = 1007, AxisList = 1545;
    private const uint ComboGet = 0x0147, ComboSet = 0x014e;

    public void PaintDisplacement(TerrainDab dab, int power, Action checkAim, Action beforeDown)
    {
        EnsureReady();
        var pane = HammerViewportCapture.SingleCameraCenter(Document);
        var point = pane.X | (pane.Y << 16);
        bool alpha = dab.Channel == "alpha";
        int amountId = alpha ? 1009 : 1550;
        string title = alpha ? "Displacement Paint Alpha" : "Displacement Paint Geometry";
        nint sheet = 0;
        int originalTab = 0;

        void Guard()
        {
            if (ActiveDocument(Frame) != Document || !NativeMethods.IsWindowEnabled(Frame) ||
                HammerViewportCapture.SingleCameraCenter(Document) != pane || !SameDialog(sheet, "Face Edit Sheet"))
                throw new InvalidOperationException("The selected document, camera pane or face sheet changed.");
            checkAim();
        }

        try
        {
            if (PaintDialog("Face Edit Sheet") != 0 || PaintDialog("Displacement Paint Geometry") != 0 ||
                PaintDialog("Displacement Paint Alpha") != 0)
                throw new InvalidOperationException("Close any active face or displacement tools first.");
            Post(Frame, WmCommand, FaceEdit, 0);
            if (!WaitUntil(() => (sheet = PaintDialog("Face Edit Sheet")) != 0))
                throw new InvalidOperationException("Face Edit Sheet did not open.");
            var tabs = Control(sheet, 12320, "SysTabControl32");
            originalTab = (int)Send(tabs, GetTab);
            Send(sheet, SelectTab, 1);
            nint displacement = 0;
            if (!WaitUntil(() => Send(tabs, GetTab) == 1 &&
                (displacement = NativeMethods.FindWindowEx(sheet, 0, "#32770", "Displacement")) != 0 &&
                NativeMethods.IsWindowVisible(displacement)))
                throw new InvalidOperationException("Displacement tab is unavailable.");

            // Never paint a pre-existing face selection or leave an old paint tool armed.
            if (NativeMethods.IsWindowEnabled(NativeMethods.GetDlgItem(displacement, PowerEdit)) ||
                PaintDialog("Displacement Paint Geometry") != 0 || PaintDialog("Displacement Paint Alpha") != 0)
                throw new InvalidOperationException("Clear the Hammer face selection and close paint tools first.");
            Click(pane.Handle, point, right: false, Guard);
            if (!WaitUntil(() => NativeMethods.IsWindowEnabled(NativeMethods.GetDlgItem(displacement, PowerEdit))))
                throw new InvalidOperationException("The centered surface is not an editable displacement.");
            if (TextOf(Edit(displacement, PowerEdit)) != power.ToString(CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Selected displacement power disagrees with the target.");
            Send(Control(displacement, alpha ? 1559 : 1558, "Button"), BmClick);
            nint paint = 0;
            if (!WaitUntil(() => (paint = PaintDialog(title)) != 0))
                throw new InvalidOperationException("Hammer did not enter the requested paint mode.");
            int[] switches = alpha ? [1546, 1549] : [1546, 1549, 1543, 1548];
            int[] effects = alpha ? [1192, 1560, 1561] : [1192, 1541, 1542];
            int previousEffect = effects.Single(i => IsChecked(paint, i));
            int previousBrush = (int)Send(NativeMethods.GetDlgItem(paint, BrushList), ComboGet);
            int previousAxis = alpha ? -1 : (int)Send(NativeMethods.GetDlgItem(paint, AxisList), ComboGet);
            var prior = switches.ToDictionary(i => i, i => IsChecked(paint, i));
            var amount = Edit(paint, amountId);
            string previousAmount = TextOf(amount);
            try
            {
                foreach (int id in switches) SetCheck(paint, id, false);
                SetCheck(paint, 1192, true);
                SetCombo(paint, BrushList, (dab.Size - 1) / 2);
                string expectedFilter = $"Add{dab.Size}x{dab.Size}.ico";
                if (!Path.GetFileName(TextOf(Control(paint, BrushList, "ComboBox")))
                    .Equals(expectedFilter, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Hammer's displacement filter list differs from the supported layout.");
                if (!alpha)
                {
                    int axis = dab.Channel switch { "x" => 0, "y" => 1, "z" => 2, _ => throw new ArgumentException("Unknown axis.") };
                    SetCombo(paint, AxisList, axis);
                    if (TextOf(Control(paint, AxisList, "ComboBox")) != dab.Channel.ToUpperInvariant() + "-Axis")
                        throw new InvalidOperationException("Unexpected painting axis.");
                }
                SetAmount(paint, amountId, Math.Abs(dab.Amount).ToString("G9", CultureInfo.InvariantCulture));
                if (!float.TryParse(TextOf(amount), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    value != Math.Abs(dab.Amount) || switches.Any(i => IsChecked(paint, i)) || !IsChecked(paint, 1192))
                    throw new InvalidOperationException("Hammer did not accept the requested non-spatial paint settings.");
                Click(pane.Handle, point, dab.Amount < 0, () =>
                {
                    Guard();
                    if (!SameDialog(paint, title) || Send(tabs, GetTab) != 1 ||
                        !NativeMethods.IsWindowVisible(displacement) || !NativeMethods.IsWindowEnabled(amount) ||
                        !IsChecked(paint, 1192) || switches.Any(i => IsChecked(paint, i)) ||
                        Send(NativeMethods.GetDlgItem(paint, BrushList), ComboGet) != (dab.Size - 1) / 2 ||
                        (!alpha && TextOf(Control(paint, AxisList, "ComboBox")) != dab.Channel.ToUpperInvariant() + "-Axis") ||
                        !float.TryParse(TextOf(amount), NumberStyles.Float, CultureInfo.InvariantCulture, out var current) ||
                        current != Math.Abs(dab.Amount))
                        throw new InvalidOperationException("The selected paint settings changed before the dab.");
                    beforeDown();
                });
            }
            finally
            {
                if (SameDialog(paint, title))
                {
                    SetCheck(paint, previousEffect, true);
                    if (previousBrush >= 0 && NativeMethods.IsWindowEnabled(NativeMethods.GetDlgItem(paint, BrushList)))
                        SetCombo(paint, BrushList, previousBrush);
                    if (previousAxis >= 0 && NativeMethods.IsWindowEnabled(NativeMethods.GetDlgItem(paint, AxisList)))
                        SetCombo(paint, AxisList, previousAxis);
                    SetAmount(paint, amountId, previousAmount);
                    foreach (int id in switches.Reverse()) SetCheck(paint, id, prior[id]);
                }
            }
        }
        finally
        {
            if (SameDialog(sheet, "Face Edit Sheet"))
            {
                if (originalTab == 0) Post(sheet, SelectTab, 0, 0);
                Post(sheet, 0x0010, 0, 0); // WM_CLOSE, only our own Face Edit Sheet.
                if (!WaitUntil(() => !NativeMethods.IsWindowVisible(sheet) && PaintDialog(title) == 0))
                    throw new InvalidOperationException("Check the open face sheet in Hammer.");
            }
        }
        EnsureReady();
    }

    private bool SameDialog(nint dialog, string title) => dialog != 0 && NativeMethods.IsWindowVisible(dialog) &&
        NativeMethods.GetWindowThreadProcessId(dialog, out var pid) != 0 && pid == ProcessId &&
        ClassIs(dialog, "#32770") && WindowText(dialog) == title;

    private nint PaintDialog(string title)
    {
        nint found = 0;
        NativeMethods.EnumWindows((h, _) =>
        {
            if (SameDialog(h, title)) found = h;
            return found == 0;
        }, 0);
        return found;
    }

    private static void Post(nint hwnd, uint message, nint wParam, nint lParam)
    {
        if (!NativeMethods.PostMessage(hwnd, message, wParam, lParam))
            throw new InvalidOperationException("Hammer did not accept the window command.");
    }

    private static void Click(nint pane, int point, bool right, Action? check)
    {
        Post(pane, 0x0200, 0, point);
        Thread.Sleep(65);
        check?.Invoke();
        Post(pane, right ? 0x0204u : 0x0201u, right ? 2 : 1, point);
        try { Thread.Sleep(50); }
        finally { Post(pane, right ? 0x0205u : 0x0202u, 0, point); }
        Thread.Sleep(100);
    }

    private static bool IsChecked(nint h, int id) => Send(NativeMethods.GetDlgItem(h, id), BmGetCheck) == 1;

    private static void SetCheck(nint h, int id, bool expected)
    {
        if (IsChecked(h, id) == expected) return;
        var button = Control(h, id, "Button");
        if (id is 1546 or 1549 or 1543 or 1548)
        {
            Send(button, 0x00f1, expected ? 1 : 0); // BM_SETCHECK, including when the viewport holds focus.
            Send(h, WmCommand, id, button); // BN_CLICKED
        }
        else Send(button, BmClick);
        if (!WaitUntil(() => IsChecked(h, id) == expected))
            throw new InvalidOperationException($"Unexpected paint switch {id}, expected {expected}.");
    }

    private static void SetCombo(nint h, int id, int index)
    {
        var box = Control(h, id, "ComboBox");
        if (Send(box, ComboSet, index) != index) throw new InvalidOperationException($"Cannot select paint option {id}.");
        Send(h, WmCommand, id | (1 << 16), box); // CBN_SELCHANGE
    }

    private static void SetAmount(nint h, int id, string value)
    {
        var field = Edit(h, id);
        SetText(field, value);
        Send(h, WmCommand, id | (0x0200 << 16), field); // EN_KILLFOCUS
    }

    private static unsafe string TextOf(nint control)
    {
        char* text = stackalloc char[1024];
        int length = (int)Send(control, 0x000d, 1024, (nint)text);
        return new string(text, 0, length);
    }
}
