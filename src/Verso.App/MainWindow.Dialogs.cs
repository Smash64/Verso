using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.App;

public partial class MainWindow
{
    private bool? Ask(string title, FrameworkElement content, string acceptText, Func<bool>? accept = null,
        double width = 620, bool canCancel = true, string? secondaryText = null, Action? secondary = null, Window? owner = null, Action<Button>? setup = null, bool wide = false)
    {
        openDialogs++;
        try { return VersoDialog.Show(owner ?? this, title, content, acceptText, accept, width, canCancel, secondaryText, secondary, setup, wide); }
        finally
        {
            openDialogs--;
            SubmissionStateChanged();
        }
    }

    private void ShowInfo(string title, string text) => Ask(title, new TextBox
    {
        Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MinHeight = 100, MaxHeight = 390, BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Top
    }, "关闭", canCancel: false);

    private static TextBlock Note(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
    };

    private static CheckBox Check(Panel panel, string label, bool selected = false)
    {
        var control = new CheckBox { Content = UiText.Get(label), IsChecked = selected, Margin = new Thickness(0, 4, 10, 4) };
        panel.Children.Add(control);
        return control;
    }

    private static TextBox Field(Panel panel, string label, string? text = null)
    {
        panel.Children.Add(new TextBlock { Text = UiText.Get(label), Margin = new Thickness(0, 6, 0, 3) });
        var field = new TextBox { Text = text ?? "" };
        System.Windows.Automation.AutomationProperties.SetName(field, UiText.Get(label));
        panel.Children.Add(field);
        return field;
    }

    private static string UsageText(TokenUsage usage, int requests) =>
        UiText.Format("{0} 次请求 · 输入 {1} · 输出 {2} tokens", requests,
            usage.InputTokens?.ToString("N0") ?? "—", usage.OutputTokens?.ToString("N0") ?? "—");

    private ModelChoiceForm ModelChoice(StackPanel panel, Propagation initial, ModelCatalog catalog, ModelChoiceForm? inherit = null)
    {
        var inheritService = new ServiceChoice("", "沿用批次");
        var services = inherit is null ? ServiceList : [inheritService, ..ServiceList];
        var select = FormCombo(panel, "AI 服务", services, nameof(ServiceChoice.Label));
        select.SelectedItem = inherit is null ? FindService(initial.Service) : inheritService;
        var model = FormCombo(panel, "模型", Array.Empty<ProviderModel>(), nameof(ProviderModel.Label));
        model.SelectedValuePath = nameof(ProviderModel.Id);
        var status = Note("");
        status.Style = (Style)FindResource("Caption");
        status.Visibility = Visibility.Collapsed;
        var reload = new Button
        {
            Content = UiText.Get("刷新模型"), Style = (Style)FindResource("CompactButton"),
            Margin = new Thickness(6, 0, 0, 0)
        };
        var row = new DockPanel();
        panel.Children.Remove(model);
        DockPanel.SetDock(reload, Dock.Right);
        row.Children.Add(reload);
        var chipLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var chipBody = new StackPanel { Orientation = Orientation.Horizontal };
        chipBody.Children.Add(new System.Windows.Shapes.Path
        {
            Data = System.Windows.Media.Geometry.Parse("M8,0 L1,9 6,9 4,15 13,5 8,5 Z"),
            Fill = (System.Windows.Media.Brush)FindResource("Accent"), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        chipBody.Children.Add(chipLabel);
        var chip = new Button { Content = chipBody, Height = 34, Padding = ModelChip.Padding,
            HorizontalAlignment = HorizontalAlignment.Left };
        row.Children.Add(chip);
        var title = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var reset = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE72C",
            HorizontalAlignment = HorizontalAlignment.Right, ToolTip = UiText.Get("智能调节") };
        var header = new Grid();
        header.Children.Add(title);
        header.Children.Add(reset);
        var slider = new Slider { Template = EffortChoice.Template, Height = 30, IsSnapToTickEnabled = true,
            SmallChange = 1, LargeChange = 1, IsMoveToPointEnabled = true, FocusVisualStyle = null };
        System.Windows.Automation.AutomationProperties.SetName(slider, UiText.Get("推理强度"));
        var track = new Border { CornerRadius = new CornerRadius(16), Padding = new Thickness(8, 2, 8, 2), Child = slider };
        track.SetResourceReference(Border.BackgroundProperty, "FocusTint");
        var body = new StackPanel();
        body.Children.Add(header);
        model.Height = 34;
        model.Margin = new Thickness(0, 5, 0, 5);
        body.Children.Add(model);
        body.Children.Add(track);
        var mode = new ComboBox { ItemsSource = AutoModes.Select(ModeLabel).ToArray(), SelectedIndex = 0,
            Height = 32, Margin = new Thickness(0,6,0,0) };
        System.Windows.Automation.AutomationProperties.SetName(mode, UiText.Get("智能调节"));
        body.Children.Add(mode);
        var card = new Border { Width = 248, CornerRadius = new CornerRadius(14), Padding = new Thickness(14,10,14,10),
            BorderThickness = new Thickness(1), Child = body };
        card.SetResourceReference(Border.BackgroundProperty, "Paper");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        var popup = new Popup { PlacementTarget = chip, Placement = PlacementMode.Bottom, VerticalOffset = 4,
            AllowsTransparency = true, StaysOpen = false, PopupAnimation = PopupAnimation.Fade, Child = card };
        row.Children.Insert(0, popup);
        chip.Click += (_, _) => popup.IsOpen = true;
        chip.Unloaded += (_, _) => popup.IsOpen = false;
        popup.Opened += (_, _) => { if (slider.IsEnabled) slider.Focus(); else model.Focus(); };
        popup.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !model.IsDropDownOpen) { popup.IsOpen = false; chip.Focus(); e.Handled = true; }
        };
        var choices = new Dictionary<(string, string), string?>();
        string[] levels = [];
        bool filling = false;
        reset.Click += (_, _) => { mode.SelectedIndex = 0; slider.Value = 0; };
        slider.ValueChanged += (_, _) => Changed();
        mode.SelectionChanged += (_, _) => Changed();
        void Changed()
        {
            if (filling || model.SelectedValue is not string { Length: > 0 } id) return;
            choices[(ServiceId(), id)] = slider.Value == 0 ? AutoModes[mode.SelectedIndex] : levels[(int)slider.Value - 1];
            Caption();
        }
        string ServiceId() => CurrentService().Id is { Length: > 0 } service ? service : inherit!.Read().Service;
        string? Effort(string service, string id) => choices.TryGetValue((service,id), out var value)
            ? value != null && (Levels(service,id).Contains(value) || EffortPolicy.Automatic(value)) ? value : null : SavedEffort(service,id);
        void Caption()
        {
            mode.Visibility = VisibleIf(slider.IsEnabled && slider.Value == 0);
            var value = slider.Value == 0 ? AutoModes[mode.SelectedIndex] : levels[(int)slider.Value-1];
            var label = EffortLabel(value);
            title.Text = label;
            slider.ToolTip = label;
            var name = (model.SelectedItem as ProviderModel)?.Label ?? UiText.Get("请选择可用模型");
            chipLabel.Text = levels.Length == 0 ? name : name + "  ·  " + (EffortPolicy.Automatic(value) ? ModeLabel(value) : label);
            System.Windows.Automation.AutomationProperties.SetName(chip, chipLabel.Text);
        }
        void FillLevels()
        {
            var id = model.SelectedValue as string ?? "";
            var service = ServiceId();
            levels = Levels(service, id);
            filling = true;
            mode.SelectedIndex = ModeIndex(Effort(service,id));
            slider.Tag = levels;
            slider.Maximum = levels.Length;
            slider.Value = Array.IndexOf(levels, Effort(service,id)) + 1;
            slider.IsEnabled = levels.Length != 0;
            track.Visibility = header.Visibility = VisibleIf(slider.IsEnabled);
            filling = false;
            Caption();
        }
        panel.Children.Add(row);
        panel.Children.Add(status);
        var generation = 0;
        var inheritedModel = new ProviderModel("", UiText.Get("沿用批次模型"));

        select.SelectionChanged += (_, _) => Refresh();
        chip.IsVisibleChanged += (_, _) => { if (chip.IsVisible) Refresh(keepSelection: true); };
        model.SelectionChanged += (_, _) =>
        {
            FillLevels();
            if (model.SelectedIndex >= 0 && status.Text == UiText.Get("请选择可用模型")) status.Visibility = Visibility.Collapsed;
        };
        reload.Click += (_, _) => Refresh(force: true, keepSelection: true);
        if (inherit is not null)
            ((INotifyCollectionChanged)inherit.Model.Items).CollectionChanged += (_, _) =>
            {
                if (CurrentService().Id.Length == 0) CopyInherited();
            };
        Refresh();
        FillLevels();
        return new(model, Read);

        ServiceChoice CurrentService() => select.SelectedItem as ServiceChoice ?? ServiceList[0];

        Propagation Read()
        {
            var id = (model.SelectedItem as ProviderModel)?.Id ?? "";
            if (CurrentService().Id.Length == 0)
            {
                var common = inherit!.Read();
                return id.Length == 0 ? common : common with { Model = id, EffortModel = id, Effort = Effort(common.Service, id), SupportedEfforts = string.Join(",",Levels(common.Service,id)) };
            }
            return ServiceRoute(CurrentService()) with { Model = id, EffortModel = id, Effort = Effort(CurrentService().Id, id), SupportedEfforts = string.Join(",",Levels(CurrentService().Id,id)) };
        }

        void CopyInherited()
        {
            var id = model.SelectedValue as string;
            model.ItemsSource = new[] { inheritedModel }.Concat(inherit!.Model.Items.OfType<ProviderModel>().Where(p => p.Id.Length > 0)).ToArray();
            model.SelectedValue = id ?? "";
            if (model.SelectedIndex < 0) model.SelectedIndex = 0;
        }

        async void Refresh(bool force = false, bool keepSelection = false)
        {
            var version = ++generation;
            var service = CurrentService();
            if (service.Id.Length == 0)
            {
                reload.Visibility = status.Visibility = Visibility.Collapsed;
                CopyInherited();
                return;
            }
            reload.Visibility = Visibility.Visible;
            var route = ServiceRoute(service);
            var saved = (keepSelection ? model.SelectedValue as string : null) ??
                (initial.Service == service.Id ? initial.Model : route.Model);
            model.ItemsSource = saved.Length == 0 ? Array.Empty<ProviderModel>() : [new ProviderModel(saved, saved)];
            model.SelectedIndex = model.Items.Count == 0 ? -1 : 0;
            status.Visibility = Visibility.Visible;
            status.Text = UiText.Get(saved.Length == 0 ? "请选择可用模型" : "正在使用已配置的模型");
            if (!chip.IsVisible || catalog.Token.IsCancellationRequested) return;
            reload.IsEnabled = false;
            status.Text = UiText.Get("正在读取可用模型…");
            IReadOnlyList<ProviderModel>? available = null;
            try { available = await catalog.Read(route, force).ConfigureAwait(false); }
            catch (OperationCanceledException) when (catalog.Token.IsCancellationRequested) { return; }
            catch (Exception) { }
            if (catalog.Token.IsCancellationRequested || Dispatcher.HasShutdownStarted) return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (version != generation || catalog.Token.IsCancellationRequested) return;
                reload.IsEnabled = true;
                if (available is not { Count: > 0 })
                {
                    status.Text = UiText.Get(saved.Length > 0 ? "模型列表不可用。可使用设置中已配置的模型。" :
                        available is null ? "无法读取模型。请检查服务设置后刷新。" : "当前服务未返回可选模型。");
                    return;
                }
                foreach (var item in available)
                    if (item.ReasoningLevels is { } options)
                        effortCatalog[service.Id + ":" + item.Id] = options.Where(EffortNames.ContainsKey).ToArray();
                model.ItemsSource = available;
                model.SelectedValue = saved;
                status.Visibility = model.SelectedIndex >= 0 ? Visibility.Collapsed : Visibility.Visible;
                status.Text = UiText.Get("请选择可用模型");
            }));
        }
    }

    private ModelCatalog CreateDialogModelCatalog(CancellationToken token)
    {
        var loading = new Dictionary<Propagation, Task<IReadOnlyList<ProviderModel>>>();
        return new(token, (route, force) =>
        {
            var key = route with { Model = "" };
            if (!force && loading.TryGetValue(key, out var request) && !request.IsFaulted) return request;
            return loading[key] = ReadAvailableModelsAsync(key, force, token);
        });
    }

    private static ComboBox PreparationModel(Panel panel, string label, ModelChoiceForm models, string selectedModel)
    {
        var control = FormCombo(panel, label, Array.Empty<ProviderModel>(), nameof(ProviderModel.Label));
        control.SelectedValuePath = nameof(ProviderModel.Id);
        Refresh();
        ((INotifyCollectionChanged)models.Model.Items).CollectionChanged += (_, _) => Refresh();
        return control;

        void Refresh()
        {
            var selected = control.SelectedValue as string ?? selectedModel;
            control.ItemsSource = new[] { new ProviderModel("", UiText.Get("沿用翻译模型")) }
                .Concat(models.Model.Items.OfType<ProviderModel>().Where(p => p.Id.Length > 0)).ToArray();
            control.SelectedValue = selected;
            if (control.SelectedIndex < 0) control.SelectedIndex = 0;
        }
    }

    private static ComboBox FormCombo<T>(Panel panel, string label, IEnumerable<T> items, string? display = null)
    {
        panel.Children.Add(new TextBlock { Text = UiText.Get(label), Margin = new Thickness(0, 6, 0, 3) });
        var control = typeof(T) == typeof(string) && display is null
            ? new ComboBox { ItemsSource = items.OfType<string>().Select(key => new LocalizedChoice(key)).ToArray(),
                DisplayMemberPath = nameof(LocalizedChoice.Label), SelectedValuePath = nameof(LocalizedChoice.Key), SelectedIndex = 0 }
            : new ComboBox { ItemsSource = items, DisplayMemberPath = display ?? "", SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(control, UiText.Get(label));
        panel.Children.Add(control);
        return control;
    }

    private sealed record ModelChoiceForm(ComboBox Model, Func<Propagation> Read);
    private sealed record ModelCatalog(CancellationToken Token, Func<Propagation, bool, Task<IReadOnlyList<ProviderModel>>> Read);
}
