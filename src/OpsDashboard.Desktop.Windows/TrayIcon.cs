using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Interop;
using ImageSource = System.Windows.Media.ImageSource;
using Color = System.Drawing.Color;
using Pen = System.Drawing.Pen;
using System.Windows.Media.Imaging;
using OpsDashboard.Core.Findings;
using OpsDashboard.Core.Model;

namespace OpsDashboard.Desktop.Windows;

/// <summary>The notification-area icon: coloured by the worst open finding, with Open and Exit in its menu.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private Severity? _worst = Severity.Info;

    public TrayIcon(Action open, Action exit)
    {
        var menu = new ContextMenuStrip();
        var openItem = menu.Items.Add("Open Ops Dashboard", null, (_, _) => open());
        openItem.Font = new Font(openItem.Font, System.Drawing.FontStyle.Bold);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _icon = new NotifyIcon
        {
            Text = "Ops Dashboard",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
        _icon.BalloonTipClicked += (_, _) => open();
        Show(new DesktopStatus(0, null, "Nothing open"));
    }

    public void Show(DesktopStatus status)
    {
        var text = $"Ops Dashboard: {status.Summary}";
        _icon.Text = text.Length > 63 ? text[..63] : text;
        if (status.Worst == _worst)
            return;

        _worst = status.Worst;
        var old = _icon.Icon;
        _icon.Icon = Draw(status.Worst, 32);
        old?.Dispose();
    }

    public void Notify(string title, string message) =>
        _icon.ShowBalloonTip(8000, title, message, ToolTipIcon.Warning);

    /// <summary>The same mark for the window and taskbar, in its "all clear" colour.</summary>
    public static ImageSource WindowIcon()
    {
        using var icon = Draw(null, 64);
        return Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
    }

    private static Icon Draw(Severity? worst, int size)
    {
        var colour = worst switch
        {
            Severity.Critical => Color.FromArgb(0xA4, 0x26, 0x2C),
            Severity.Error => Color.FromArgb(0xD1, 0x34, 0x38),
            Severity.Warning => Color.FromArgb(0xE0, 0x7A, 0x10),
            Severity.Info => Color.FromArgb(0x0F, 0x6C, 0xBD),
            _ => Color.FromArgb(0x10, 0x7C, 0x10),
        };

        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var pad = size / 16f;
            using var fill = new SolidBrush(colour);
            g.FillEllipse(fill, pad, pad, size - 2 * pad, size - 2 * pad);

            // A pulse line across the middle.
            using var pen = new Pen(Color.White, size / 10f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            float s = size;
            g.DrawLines(pen, new[]
            {
                new PointF(s * .2f, s * .55f), new PointF(s * .38f, s * .55f), new PointF(s * .46f, s * .3f),
                new PointF(s * .56f, s * .72f), new PointF(s * .64f, s * .5f), new PointF(s * .8f, s * .5f),
            });
        }

        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Icon?.Dispose();
        _icon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
