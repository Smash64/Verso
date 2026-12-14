using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Verso.App;

internal static class VersoDialog
{
    internal static bool? Show(Window? owner, string title, FrameworkElement content, string action,
        Func<bool>? accept = null, double width = 620, bool canCancel = true, string? secondaryText = null,
        Action? secondary = null, Action<Button>? setup = null, bool wide = false)
    {
        title = UiText.Get(title);
        var bounds = SystemParameters.WorkArea;
        var dialog = new Window
        {
            Title = title, WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height, Width = Math.Min(width, bounds.Width - 30),
            MaxHeight = bounds.Height - 32, FontFamily = owner?.FontFamily ?? new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = owner?.FontSize ?? 14, UseLayoutRounding = true
        };
        if (owner is not null) dialog.Owner = owner;
        dialog.SetResourceReference(Control.ForegroundProperty, "Ink");
        var surface = new Border
        {
            CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), Padding = new Thickness(18, 12, 18, 16),
            Margin = new Thickness(8), Effect = new System.Windows.Media.Effects.DropShadowEffect
            { BlurRadius = 18, ShadowDepth = 3, Opacity = .23 }
        };
        surface.SetResourceReference(Border.BackgroundProperty, "Paper");
        surface.SetResourceReference(Border.BorderBrushProperty, "Line");

        var panel = new DockPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        var close = new Button { Content = "×", IsCancel = true, Width = 34, MinHeight = 31, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(close, UiText.Get("关闭弹窗"));
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var label = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.FontFamilyProperty, "HeadingFont");
        header.Children.Add(label);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed || close.IsMouseOver) return;
            dialog.DragMove();
            e.Handled = true;
        };
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        if (canCancel) buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true });
        if (secondaryText is not null)
        {
            var alternate = new Button { Content = UiText.Get(secondaryText) };
            alternate.Click += (_, _) => { secondary?.Invoke(); dialog.DialogResult = false; };
            buttons.Children.Add(alternate);
        }
        var done = new Button { Content = UiText.Get(action), IsDefault = true, Style = (Style)Application.Current.FindResource("Primary") };
        done.Click += (_, _) =>
        {
            if (accept?.Invoke() != false) dialog.DialogResult = true;
        };
        setup?.Invoke(done);
        buttons.Children.Add(done);
        panel.Children.Add(buttons);
        if (wide)
        {
            dialog.SizeToContent=SizeToContent.Manual;
            dialog.Width=Math.Min(1140,bounds.Width*.94);
            dialog.Height=Math.Min(840,bounds.Height*.88);
            panel.Children.Add(content);
        }
        else panel.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        surface.Child = panel;
        dialog.Content = surface;
        var focus = owner is null ? null : FocusManager.GetFocusedElement(owner) as IInputElement;
        var result = dialog.ShowDialog();
        if (focus is not null) Keyboard.Focus(focus);
        return result;
    }
}
