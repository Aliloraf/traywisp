using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Native;

// TrayWisp's own icons, drawn in code at the system's small icon size: one shared icon per visual state, created when first
// needed and destroyed only when the factory is disposed, after every NotifyIcon that uses them (the shell disposes its
// icons first). Nothing is ever loaded from a plugin, a URL, a file or metadata. Each state has its own shape as well as its
// own colour, and every shape has a dark outline and a light inner edge, so it stays visible on light, dark and
// high-contrast taskbars.
internal sealed class IconFactory : IDisposable
{
    private readonly Dictionary<IconVisual, (Icon Icon, IntPtr Handle)> _icons = [];
    private readonly int _size;
    private Bitmap? _glyph;
    private bool _disposed;

    public IconFactory(int? size = null)
    {
        _size = Math.Clamp(size ?? System.Windows.Forms.SystemInformation.SmallIconSize.Width, 16, 64);
    }

    // Native icon handles owned now (for tests).
    public int OwnedHandles => _icons.Count;

    public Icon Get(IconVisual visual)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_icons.TryGetValue(visual, out (Icon Icon, IntPtr Handle) existing))
        {
            return existing.Icon;
        }

        using Bitmap bitmap = Draw(visual, _size);
        IntPtr handle = bitmap.GetHicon();
        var icon = Icon.FromHandle(handle);
        _icons.Add(visual, (icon, handle));
        return icon;
    }

    // The small mark that host-controlled menu entries carry and plugin entries never do.
    public Image HostGlyph() => _glyph ??= Draw(IconVisual.Host, 16);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach ((Icon icon, IntPtr handle) in _icons.Values)
        {
            icon.Dispose();
            NativeMethods.DestroyIcon(handle);
        }

        _icons.Clear();
        _glyph?.Dispose();
        _glyph = null;
    }

    internal static Bitmap Draw(IconVisual visual, int size)
    {
        var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.Clear(Color.Transparent);
        float s = size;
        float pad = Math.Max(1f, s / 16f);
        float stroke = Math.Max(1.5f, s / 10f);
        var bounds = new RectangleF(pad, pad, s - (2 * pad) - 1, s - (2 * pad) - 1);
        using var outline = new Pen(Color.FromArgb(255, 20, 20, 20), stroke);
        using var light = new Pen(Color.White, Math.Max(1f, stroke * 0.8f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        switch (visual)
        {
            case IconVisual.Host:
            case IconVisual.HostWarning:
            {
                // A diamond (the host), with a dot, or an exclamation bar when TrayWisp needs attention.
                PointF[] diamond = [new(s / 2, pad), new(s - pad - 1, s / 2), new(s / 2, s - pad - 1), new(pad, s / 2)];
                using var fill = new SolidBrush(visual == IconVisual.Host ? Color.FromArgb(255, 106, 79, 200) : Color.FromArgb(255, 222, 120, 20));
                graphics.FillPolygon(fill, diamond);
                graphics.DrawPolygon(outline, diamond);
                if (visual == IconVisual.Host)
                {
                    float r = s / 7f;
                    graphics.FillEllipse(Brushes.White, (s / 2) - r, (s / 2) - r, 2 * r, 2 * r);
                }
                else
                {
                    graphics.DrawLine(light, s / 2, s * 0.3f, s / 2, s * 0.56f);
                    graphics.DrawLine(light, s / 2, s * 0.68f, s / 2, s * 0.70f);
                }

                break;
            }

            case IconVisual.Normal:
            {
                // A filled disc.
                using var fill = new SolidBrush(Color.FromArgb(255, 26, 158, 143));
                graphics.FillEllipse(fill, bounds);
                graphics.DrawEllipse(outline, bounds);
                break;
            }

            case IconVisual.Pending:
            {
                // A thick ring with a centre dot: waiting for approval.
                using var ring = new Pen(Color.FromArgb(255, 224, 161, 0), stroke * 1.6f);
                RectangleF inner = Inset(bounds, stroke);
                graphics.DrawEllipse(outline, bounds);
                graphics.DrawEllipse(ring, inner);
                float r = s / 9f;
                using var dot = new SolidBrush(Color.FromArgb(255, 224, 161, 0));
                graphics.FillEllipse(dot, (s / 2) - r, (s / 2) - r, 2 * r, 2 * r);
                break;
            }

            case IconVisual.Active:
            {
                // A disc with a white quarter wedge: running, queued or checking.
                using var fill = new SolidBrush(Color.FromArgb(255, 47, 127, 216));
                graphics.FillEllipse(fill, bounds);
                graphics.FillPie(Brushes.White, Inset(bounds, stroke), -90, 90);
                graphics.DrawEllipse(outline, bounds);
                break;
            }

            case IconVisual.Failed:
            {
                // A disc with a white cross.
                using var fill = new SolidBrush(Color.FromArgb(255, 210, 60, 60));
                graphics.FillEllipse(fill, bounds);
                graphics.DrawEllipse(outline, bounds);
                float a = s * 0.33f;
                float b = s * 0.67f;
                graphics.DrawLine(light, a, a, b, b);
                graphics.DrawLine(light, a, b, b, a);
                break;
            }

            default:
            {
                // A grey ring with a slash: unavailable, disabled, uncertain or not runnable.
                using var ring = new Pen(Color.FromArgb(255, 138, 138, 138), stroke * 1.4f);
                graphics.DrawEllipse(outline, bounds);
                graphics.DrawEllipse(ring, Inset(bounds, stroke));
                graphics.DrawLine(outline, s * 0.25f, s * 0.75f, s * 0.75f, s * 0.25f);
                break;
            }
        }

        return bitmap;
    }

    private static RectangleF Inset(RectangleF rectangle, float by) => new(rectangle.X + by, rectangle.Y + by, rectangle.Width - (2 * by), rectangle.Height - (2 * by));
}
