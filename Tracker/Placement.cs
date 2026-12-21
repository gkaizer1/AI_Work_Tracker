using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;

namespace AIWorkTracker;

// Positions and extents are stored in physical pixels, including on secondary monitors.
internal record Placement([property: System.Text.Json.Serialization.JsonRequired] int X,
    [property: System.Text.Json.Serialization.JsonRequired] int Y, int Width, int Height, bool Compact, bool Pinned, int Version = 1, bool Dense = false)
{
    static readonly string FileName = Path.Combine(WorkStore.DataDirectory, "window.json");
    [StructLayout(LayoutKind.Sequential)]
    struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo { public int Size; public Bounds Monitor, Work; public int Flags; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromRect(ref Bounds bounds, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Bounds bounds);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    internal bool Fits(Rect area) => Width >= 338 && Height >= 290 && area.Contains(new Rect(X, Y, Width, Height));

    bool FitsMonitor()
    {
        if (Width < 338 || Height < 290 || (long)X + Width > int.MaxValue || (long)Y + Height > int.MaxValue) return false;
        var bounds = new Bounds { Left = X, Top = Y, Right = X + Width, Bottom = Y + Height };
        var monitor = MonitorFromRect(ref bounds, 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfoW(monitor, ref info)) return false;
        var area = info.Work;
        return Fits(new Rect(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top));
    }

    internal static Placement? Read()
    {
        try
        {
            if (!File.Exists(FileName)) return null;
            var p = JsonSerializer.Deserialize<Placement>(File.ReadAllText(FileName));
            return p is { Version: 1 } ? p : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal bool Apply(IntPtr handle) =>
        FitsMonitor() && SetWindowPos(handle, IntPtr.Zero, X, Y, Width, Height, 0x0014); // Preserve Z order and focus.

    internal static Placement? Capture(IntPtr handle, bool compact, bool pinned, int fullWidth, int fullHeight)
    {
        if (!GetWindowRect(handle, out var r)) return null;
        return new(r.Left, r.Top, compact ? fullWidth : r.Right - r.Left,
            compact ? fullHeight : r.Bottom - r.Top, compact, pinned);
    }

    internal void Save()
    {
        var temp = FileName + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, FileName, overwrite: true);
    }
}
