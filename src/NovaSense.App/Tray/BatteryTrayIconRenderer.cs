using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using NovaSense.Core.Native;

namespace NovaSense.App.Tray;

/// <summary>
/// Renders a crisp 32x32 dynamic Windows system-tray icon showing live DualSense battery % digits,
/// colored charge bar, and charging lightning badge. Properly frees previous unmanaged HICON handles.
/// </summary>
public sealed class BatteryTrayIconRenderer : IDisposable
{
    private IntPtr _currentHIcon = IntPtr.Zero;
    private Icon? _currentIcon;
    private string _lastKey = string.Empty;

    public Icon Render(bool connected, int batteryPercent, bool isCharging, bool mouseMode, bool isPluggedIn = false)
    {
        string key = $"{connected}:{batteryPercent}:{isCharging}:{isPluggedIn}:{mouseMode}";
        if (_currentIcon != null && key == _lastKey)
            return _currentIcon;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            Color bg = !connected
                ? Color.FromArgb(245, 36, 40, 54)
                : (isCharging || isPluggedIn)
                    ? Color.FromArgb(250, 14, 52, 68)
                    : batteryPercent <= 15
                        ? Color.FromArgb(250, 96, 22, 30)
                        : Color.FromArgb(250, 18, 22, 34);

            Color accent = !connected
                ? Color.FromArgb(130, 140, 165)
                : isCharging
                    ? Color.FromArgb(0, 220, 255)
                    : isPluggedIn
                        ? Color.FromArgb(52, 220, 165)
                        : batteryPercent <= 20
                            ? Color.FromArgb(255, 78, 86)
                            : batteryPercent <= 50
                                ? Color.FromArgb(255, 180, 40)
                                : Color.FromArgb(52, 220, 130);

            using (var path = CreateRoundedRect(new Rectangle(1, 1, 30, 30), 6))
            using (var fill = new SolidBrush(bg))
            using (var pen = new Pen(mouseMode && connected ? Color.FromArgb(170, 120, 255) : accent, 2f))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            // Bottom battery level bar
            int barWidth = connected ? Math.Max(2, (int)Math.Round(24.0 * Math.Clamp(batteryPercent, 0, 100) / 100.0)) : 24;
            using (var trackBrush = new SolidBrush(Color.FromArgb(70, 255, 255, 255)))
                g.FillRectangle(trackBrush, 4, 24, 24, 4);
            if (connected)
            {
                using var fillBrush = new SolidBrush(accent);
                g.FillRectangle(fillBrush, 4, 24, barWidth, 4);
            }

            // Text (% number or "--" when disconnected)
            string text = !connected ? "--" : (batteryPercent >= 100 ? "100" : batteryPercent.ToString());
            float fontSize = text.Length >= 3 ? 9.5f : 12f;
            using var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(connected ? Color.White : Color.FromArgb(165, 175, 195));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, font, textBrush, new RectangleF(1, 2, 30, 21), sf);

            // Small charging dot/bolt indicator in top-right
            if (connected && isCharging)
            {
                Point[] bolt =
                [
                    new(25, 3), new(22, 8), new(25, 8), new(23, 13), new(28, 7), new(25, 7)
                ];
                using var boltBrush = new SolidBrush(Color.FromArgb(255, 235, 85));
                g.FillPolygon(boltBrush, bolt);
            }
        }

        IntPtr newHIcon = bmp.GetHicon();
        Icon newIcon = (Icon)Icon.FromHandle(newHIcon).Clone();
        Win32Hid.DestroyIcon(newHIcon);

        // Dispose old managed Icon cleanly (Wait: Clone owns its handle so Dispose cleans it properly).
        _currentIcon?.Dispose();
        if (_currentHIcon != IntPtr.Zero)
        {
            Win32Hid.DestroyIcon(_currentHIcon);
            _currentHIcon = IntPtr.Zero;
        }

        _currentIcon = newIcon;
        _lastKey = key;
        return newIcon;
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _currentIcon?.Dispose();
        _currentIcon = null;
        if (_currentHIcon != IntPtr.Zero)
        {
            Win32Hid.DestroyIcon(_currentHIcon);
            _currentHIcon = IntPtr.Zero;
        }
    }
}
