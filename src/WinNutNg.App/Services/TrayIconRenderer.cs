using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace WinNutNg.App.Services;

public enum TrayState
{
    Disconnected,
    Connecting,
    Online,
    OnBattery,
    Critical,
}

/// <summary>Draws a battery glyph for the notification area: fill shows charge, color shows state.</summary>
public sealed partial class TrayIconRenderer : IDisposable
{
    private IntPtr _currentHandle;
    private Icon? _current;
    private (TrayState, int, bool, int)? _currentKey;

    public Icon Render(TrayState state, double? charge)
    {
        var size = System.Windows.Forms.SystemInformation.SmallIconSize.Width;
        var lightTaskbar = IsLightTaskbar();
        var bucket = charge is { } c ? (int)Math.Round(Math.Clamp(c, 0, 100) / 10) : -1;
        var key = (state, bucket, lightTaskbar, size);
        if (_current is not null && _currentKey == key)
        {
            return _current;
        }

        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var s = size / 16f;
            var outline = lightTaskbar ? Color.FromArgb(32, 32, 32) : Color.FromArgb(240, 240, 240);
            var body = new RectangleF(1 * s, 4 * s, 12.5f * s, 8 * s);
            using var outlinePen = new Pen(outline, Math.Max(1, 1.2f * s));
            using var nub = new SolidBrush(outline);
            g.FillRectangle(nub, 13.5f * s, 6.5f * s, 1.5f * s, 3 * s);

            if (bucket >= 0 && state != TrayState.Disconnected)
            {
                var fill = state switch
                {
                    TrayState.Online => Color.FromArgb(16, 160, 64),
                    TrayState.OnBattery => Color.FromArgb(240, 160, 0),
                    TrayState.Critical => Color.FromArgb(220, 40, 40),
                    _ => Color.FromArgb(128, 128, 128),
                };
                using var fillBrush = new SolidBrush(fill);
                var inner = RectangleF.Inflate(body, -1.6f * s, -1.6f * s);
                var width = Math.Max(1.2f * s, inner.Width * bucket / 10f);
                g.FillRectangle(fillBrush, inner.X, inner.Y, width, inner.Height);
            }

            using (var path = Rounded(body, 1.5f * s))
            {
                g.DrawPath(outlinePen, path);
            }

            if (state == TrayState.Disconnected)
            {
                using var slash = new Pen(Color.FromArgb(220, 40, 40), Math.Max(1.5f, 1.8f * s));
                g.DrawLine(slash, 3 * s, 14 * s, 12 * s, 2 * s);
            }
            else if (state == TrayState.Online)
            {
                // Plug/bolt hint so "online" reads differently from "on battery" at a glance.
                using var bolt = new SolidBrush(outline);
                g.FillPolygon(bolt, [
                    new PointF(8.2f * s, 4.6f * s), new PointF(5.4f * s, 8.6f * s), new PointF(7.4f * s, 8.6f * s),
                    new PointF(6.6f * s, 11.4f * s), new PointF(9.6f * s, 7.2f * s), new PointF(7.6f * s, 7.2f * s),
                ]);
            }
        }

        var handle = bitmap.GetHicon();
        var icon = Icon.FromHandle(handle);
        ReleaseCurrent();
        (_current, _currentHandle, _currentKey) = (icon, handle, key);
        return icon;
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static bool IsLightTaskbar()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v != 0;
    }

    private void ReleaseCurrent()
    {
        _current?.Dispose();
        if (_currentHandle != IntPtr.Zero)
        {
            DestroyIcon(_currentHandle);
        }

        (_current, _currentHandle, _currentKey) = (null, IntPtr.Zero, null);
    }

    public void Dispose() => ReleaseCurrent();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr handle);
}
