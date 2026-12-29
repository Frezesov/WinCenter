using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace WinCenter.Core;

internal sealed record LayoutMonitor(string Id, string Device, Rectangle Bounds, Rectangle Work, bool Primary)
{
    public string Number => Device.Replace(@"\\.\DISPLAY", "", StringComparison.OrdinalIgnoreCase);
    public string Caption => $"Монитор {Number} · {Bounds.Width} × {Bounds.Height}";

    public static LayoutMonitor[] Read() => Screen.AllScreens.Select(screen =>
    {
        var device = new Native.DISPLAY_DEVICE { Size = Marshal.SizeOf<Native.DISPLAY_DEVICE>() };
        // Номера DISPLAY1 и DISPLAY2 могут поменяться после перезагрузки.
        string id = Native.EnumDisplayDevices(screen.DeviceName, 0, ref device, 1) && !string.IsNullOrEmpty(device.Id)
            ? device.Id : screen.DeviceName;
        return new LayoutMonitor(id, screen.DeviceName, screen.Bounds, screen.WorkingArea, screen.Primary);
    }).OrderBy(m => m.Device).ToArray();
}

public sealed record SavedWindow
{
    public string Path { get; init; } = "";
    public string WindowClass { get; init; } = "";
    public string MonitorId { get; init; } = "";
    public int AreaWidth { get; init; }
    public int AreaHeight { get; init; }
    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public bool Maximized { get; init; }
    public bool Enabled { get; init; } = true;

    [JsonIgnore] public string Exe => System.IO.Path.GetFileName(Path);
    internal bool Valid => !string.IsNullOrWhiteSpace(Path) && !string.IsNullOrWhiteSpace(WindowClass)
        && !string.IsNullOrWhiteSpace(MonitorId) && AreaWidth > 0 && AreaHeight > 0 && Width > 0 && Height > 0;

    internal LayoutMonitor? Find(IEnumerable<LayoutMonitor> monitors) =>
        monitors.FirstOrDefault(m => m.Id.Equals(MonitorId, StringComparison.OrdinalIgnoreCase));

    internal Rectangle Target(LayoutMonitor monitor)
    {
        var area = monitor.Work;
        if (Maximized) return area;
        // Масштабируем границы по отдельности, чтобы соседние окна делили одну и ту же линию.
        int X(int x) => (int)Math.Round(x * (double)area.Width / AreaWidth);
        int Y(int y) => (int)Math.Round(y * (double)area.Height / AreaHeight);
        int width = Math.Clamp(X(Left + Width) - X(Left), 1, area.Width);
        int height = Math.Clamp(Y(Top + Height) - Y(Top), 1, area.Height);
        return new Rectangle(area.Left + Math.Clamp(X(Left), 0, area.Width - width),
            area.Top + Math.Clamp(Y(Top), 0, area.Height - height), width, height);
    }
}

internal sealed record LayoutWindow(IntPtr Handle, string Path, string WindowClass, Rectangle Frame, bool Maximized)
{
    public string Exe => System.IO.Path.GetFileName(Path);
    public bool Matches(SavedWindow rule) => Exe.Equals(rule.Exe, StringComparison.OrdinalIgnoreCase)
        && WindowClass == rule.WindowClass;

    public SavedWindow? Capture(IReadOnlyList<LayoutMonitor> monitors)
    {
        var monitor = monitors.MaxBy(m => Area(Rectangle.Intersect(m.Bounds, Frame)));
        if (monitor is null || !monitor.Bounds.IntersectsWith(Frame)) return null;
        var area = monitor.Work;
        return new SavedWindow
        {
            Path = Path, WindowClass = WindowClass, MonitorId = monitor.Id,
            AreaWidth = area.Width, AreaHeight = area.Height, Maximized = Maximized,
            Left = Frame.Left - area.Left, Top = Frame.Top - area.Top, Width = Frame.Width, Height = Frame.Height
        };
    }

    private static long Area(Rectangle r) => (long)r.Width * r.Height;

    internal static string ClassKey(string name)
    {
        // WPF и WinForms добавляют к классу окна уникальную часть при каждом запуске.
        if (name.StartsWith("HwndWrapper[")) return "HwndWrapper";
        if (name.StartsWith("WindowsForms10.")) return name.Split(".app.")[0];
        if (name.StartsWith("Qt") && name.EndsWith("QWindowIcon")) return "QtQWindowIcon";
        return name;
    }

    public static LayoutWindow? Read(IntPtr hwnd)
    {
        if (!WindowCenterer.IsCandidate(hwnd) || WindowCenterer.IsOwnWindow(hwnd) || WindowCenterer.IsToolWindow(hwnd)
            || Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero || Native.IsHungAppWindow(hwnd)
            || !WindowCenterer.TryGetBounds(hwnd, out _, out var frame) || frame.Width < 120 || frame.Height < 80)
            return null;

        var style = Native.GetStyle(hwnd);
        if ((style & (Native.WS_THICKFRAME | Native.WS_SYSMENU)) == 0) return null;
        string cls = Native.GetClassName(hwnd);
        if (cls is "#32770" or "" || WindowInfo.GetProcessPath(hwnd) is not { } path
            || System.IO.Path.GetFileName(path).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        // Заставка Discord может иметь тот же класс, что и главное окно.
        if (cls == "Chrome_WidgetWin_1" && (frame.Width < 400 || frame.Height < 300)
            && System.IO.Path.GetFileName(path).StartsWith("Discord", StringComparison.OrdinalIgnoreCase))
            return null;
        return new(hwnd, path, ClassKey(cls), Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom),
            (style & Native.WS_MAXIMIZE) != 0);
    }

    public static List<LayoutWindow> OpenWindows(IReadOnlyList<SavedWindow>? rules = null)
    {
        var list = new List<LayoutWindow>();
        Native.EnumWindows((h, _) =>
        {
            if (rules != null)
            {
                if (!Native.IsWindowVisible(h)) return true;
                var cls = ClassKey(Native.GetClassName(h));
                if (!rules.Any(r => r.WindowClass == cls)) return true;
            }
            if (Read(h) is { } w && (rules == null || rules.Any(w.Matches))) list.Add(w);
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(w => Area(w.Frame)).ToList();
    }

    public bool IsPlaced(SavedWindow rule, LayoutMonitor monitor)
    {
        if (Maximized != rule.Maximized) return false;
        if (Maximized) return Frame.Contains(new Point(monitor.Work.Left + monitor.Work.Width / 2,
            monitor.Work.Top + monitor.Work.Height / 2));
        return Frame == rule.Target(monitor);
    }

    public void Place(SavedWindow rule, LayoutMonitor monitor)
    {
        var target = rule.Target(monitor);
        if (Maximized)
        {
            Native.ShowWindowAsync(Handle, Native.SW_SHOWNOACTIVATE);
            return;
        }
        if (rule.Maximized && monitor.Bounds.Contains(new Point(Frame.Left + Frame.Width / 2, Frame.Top + Frame.Height / 2)))
        {
            Native.ShowWindowAsync(Handle, Native.SW_MAXIMIZE);
            return;
        }
        if (!WindowCenterer.TryGetBounds(Handle, out var rect, out var frame)) return;
        // Учитываем невидимые рамки заново после перехода между экранами с разным DPI.
        Native.SetWindowPos(Handle, IntPtr.Zero, target.X + rect.Left - frame.Left, target.Y + rect.Top - frame.Top,
            target.Width + rect.Width - frame.Width, target.Height + rect.Height - frame.Height,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER | Native.SWP_ASYNCWINDOWPOS);
    }
}
