using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Verso.App;

internal sealed class TrayIcon : IDisposable
{
    private static readonly Drawing.Color Surface = Drawing.Color.FromArgb(255, 254, 252);
    private static readonly Drawing.Color Ink = Drawing.Color.FromArgb(41, 35, 58);
    private static readonly Drawing.Color Line = Drawing.Color.FromArgb(220, 211, 232);
    private static readonly Drawing.Color Selection = Drawing.Color.FromArgb(238, 230, 250);
    private static readonly Drawing.Color Warning = Drawing.Color.FromArgb(139, 67, 62);
    private readonly Drawing.Icon mark = MakeIcon();
    private readonly TrayMenu menu = new();
    private readonly Forms.NotifyIcon icon;

    internal TrayIcon(Action open, Action library, Action tasks, Action settings, Action exit)
    {
        menu.Items.Add(Row("打开 Verso", open, primary: true));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Row("书库", library));
        menu.Items.Add(Row("任务", tasks));
        menu.Items.Add(Row("设置", settings));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Row("退出 Verso", exit, danger: true));
        icon = new Forms.NotifyIcon { Icon = mark, ContextMenuStrip = menu };
        RefreshLabels();
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) open();
        };
    }

    internal void Show() => icon.Visible = true;

    internal void RefreshLabels()
    {
        icon.Text = UiText.Get("Verso · 译书工作台");
        foreach (var row in menu.Items.OfType<Forms.ToolStripMenuItem>())
            if (row.Name is { } label) row.Text = UiText.Get(label);
    }

    private static Forms.ToolStripMenuItem Row(string label, Action action, bool primary = false, bool danger = false)
    {
        var row = new Forms.ToolStripMenuItem(label)
        {
            Name = label,
            Padding = new Forms.Padding(10, 5, 10, 5),
            Margin = new Forms.Padding(2, 1, 2, 1),
            ForeColor = Forms.SystemInformation.HighContrast ? Drawing.SystemColors.MenuText : danger ? Warning : Ink,
            Tag = danger
        };
        if (primary) row.Font = TrayMenu.HeadingFont;
        row.Click += (_, _) => System.Windows.Application.Current.Dispatcher.BeginInvoke(action);
        return row;
    }

    private static Drawing.Icon MakeIcon()
    {
        var resource = System.Windows.Application.GetResourceStream(new Uri("/Verso;component/Assets/Verso.ico", UriKind.Relative));
        using var stream = resource.Stream;
        using var embedded = new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
        return (Drawing.Icon)embedded.Clone();
    }

    private static Drawing.Color ThemeColor(string key, Drawing.Color fallback)
    {
        if (System.Windows.Application.Current.TryFindResource(key) is not System.Windows.Media.SolidColorBrush brush)
            return fallback;
        var color = brush.Color;
        return Drawing.Color.FromArgb(color.R, color.G, color.B);
    }

    private static Drawing2D.GraphicsPath Rounded(Drawing.RectangleF bounds, float radius)
    {
        var path = new Drawing2D.GraphicsPath();
        var arc = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.Left, bounds.Top, arc, arc, 180, 90);
        path.AddArc(bounds.Right - arc, bounds.Top, arc, arc, 270, 90);
        path.AddArc(bounds.Right - arc, bounds.Bottom - arc, arc, arc, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - arc, arc, arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        mark.Dispose();
    }

    private sealed class TrayMenu : Forms.ContextMenuStrip
    {
        internal static readonly Drawing.Font HeadingFont = new("Segoe UI", 10, Drawing.FontStyle.Bold);
        private readonly Drawing.Font menuFont = new("Segoe UI", 10);

        internal TrayMenu()
        {
            Font = menuFont;
            Padding = new Forms.Padding(6);
            MinimumSize = new Drawing.Size(175, 0);
            ShowImageMargin = false;
            ShowCheckMargin = false;
            DropShadowEnabled = true;
            if (!Forms.SystemInformation.HighContrast) Renderer = new RendererStyle();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            if (Forms.SystemInformation.HighContrast || Width <= 2 || Height <= 2) return;
            using var outline = Rounded(ClientRectangle, 11 * DeviceDpi / 96f);
            var old = Region;
            Region = new Drawing.Region(outline);
            old?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) menuFont.Dispose();
        }
    }

    private sealed class RendererStyle : Forms.ToolStripRenderer
    {
        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Tag is true ? ThemeColor("Warning", Warning) : ThemeColor("Ink", Ink);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var brush = new Drawing.SolidBrush(ThemeColor("Paper", Surface));
            e.Graphics.FillRectangle(brush, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            var size = e.ToolStrip.ClientSize;
            if (size.Width <= 2 || size.Height <= 2) return;
            e.Graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            using var pen = new Drawing.Pen(ThemeColor("Line", Line));
            using var outline = Rounded(new Drawing.RectangleF(.5f, .5f, size.Width - 1, size.Height - 1), 11 * e.ToolStrip.DeviceDpi / 96f);
            e.Graphics.DrawPath(pen, outline);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || e.Item.Width <= 2 || e.Item.Height <= 2) return;
            e.Graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new Drawing.SolidBrush(ThemeColor("Selection", Selection));
            using var outline = Rounded(new Drawing.RectangleF(1, 0, e.Item.Width - 2, e.Item.Height), 7);
            e.Graphics.FillPath(brush, outline);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Drawing.Pen(ThemeColor("Line", Line));
            e.Graphics.DrawLine(pen, 8, e.Item.Height / 2, e.Item.Width - 8, e.Item.Height / 2);
        }
    }
}
