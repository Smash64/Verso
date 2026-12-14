using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.App;

public partial class MainWindow
{
    private bool accountUpdating;
    private bool connecting;
    private Func<string>? connectionCaption;
    private ServiceChoice? displayedService;
    private ServiceProfile displayedProfile = new();
    private readonly ConcurrentDictionary<Propagation, IReadOnlyList<ProviderModel>> modelCatalogs = new();

    private static readonly ServiceChoice[] ServiceList =
    [
        new("siwc", "ChatGPT · 登录账户"),
        new("agy", "Google Antigravity · 官方 CLI"),
        new("openai", "OpenAI API", "https://api.openai.com/v1"),
        new("gemini", "Google Gemini API", "https://generativelanguage.googleapis.com/v1beta/openai"),
        new("deepseek", "DeepSeek API", "https://api.deepseek.com"),
        new("openrouter", "OpenRouter API", "https://openrouter.ai/api/v1"),
        new("custom", "其他 OpenAI 兼容 API", "")
    ];

    private ServiceChoice SettingsService => Services.SelectedItem as ServiceChoice ?? ServiceList[0];
    private static ServiceChoice FindService(string id) => ServiceList.FirstOrDefault(item => item.Id == id) ?? ServiceList[0];
    private static string DefaultAgy => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");

    private void RefreshWorkspace()
    {
        WorkspacePath.Text = dataDirectory;
        PendingPath.Text = App.Location.Pending ?? "";
        PendingMove.Visibility = VisibleIf(PendingPath.Text.Length > 0);
    }

    private void CancelMoveClick(object sender, RoutedEventArgs e) => TryAction(() =>
    {
        App.Location.Cancel();
        RefreshWorkspace();
    });

    private void WorkspaceClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = UiText.Get("数据保存位置"), InitialDirectory = Directory.GetParent(dataDirectory)?.FullName ?? dataDirectory };
        if (picker.ShowDialog(this) != true) return;
        var panel = new StackPanel();
        panel.Children.Add(Note(Path.Combine(picker.FolderName, "Verso-Data")));
        panel.Children.Add(Note(UiText.Get("任务不会立即中断。请在任务完成后从托盘退出并重新打开。原书、导出文件和加密登录凭据保持原位。")));
        var clean = Check(panel, "校验通过后清理旧数据库、书库和资料副本");
        if (Ask("数据保存位置", panel, "重启时迁移") != true) return;
        TryAction(() =>
        {
            App.Location.Schedule(picker.FolderName, clean.IsChecked == true);
            RefreshWorkspace();
        });
    }

    private void LoadSettingsUi()
    {
        RefreshWorkspace();
        Services.ItemsSource = ServiceList;
        Services.SelectedItem = FindService(preferences.SelectedService);
        LoadServiceFields();
    }

    private void Connection(string caption) => Connection(() => UiText.Get(caption));

    private void Connection(Func<string> caption)
    {
        connectionCaption = caption;
        ConnectionLabel.Text = caption();
    }

    private void RefreshServiceLabels()
    {
        var prior = updating;
        updating = true;
        try { Services.Items.Refresh(); }
        finally { updating = prior; }
        if (connectionCaption is not null) ConnectionLabel.Text = connectionCaption();
    }

    private void LoadServiceFields()
    {
        var choice = SettingsService;
        var saved = Profile(choice.Id);
        SiwcControls.Visibility = choice.Id == "siwc" ? Visibility.Visible : Visibility.Collapsed;
        ApiControls.Visibility = choice.BaseUri is null ? Visibility.Collapsed : Visibility.Visible;
        AntigravityControls.Visibility = choice.Id == "agy" ? Visibility.Visible : Visibility.Collapsed;
        Models.ItemsSource = null;
        Models.Text = saved.Model;
        ApiBase.IsReadOnly = choice.Id != "custom";
        ApiBase.Text = choice.Id == "custom" ? saved.Endpoint : choice.BaseUri ?? "";
        AgyPath.Text = string.IsNullOrWhiteSpace(saved.Executable) ? DefaultAgy : saved.Executable;
        ApiKey.Clear();
        displayedService = choice;
        displayedProfile = ProfileFromUi();
        Connection(choice.Id switch
        {
            "siwc" => "使用当前 ChatGPT 账户授予的模型与用量。",
            "agy" => "请选用支持隔离权限的官方 agy.exe。",
            _ => "密钥随服务地址保存在此 Windows 用户下。"
        });
        if (choice.BaseUri is not null && Uri.TryCreate(ApiBase.Text, UriKind.Absolute, out var uri))
        {
            try
            {
                if (secrets.Read(CredentialId(uri)) is not null) Connection("此地址已有保存的密钥。");
            }
            catch { Connection("无法读取此地址的密钥。"); }
        }
    }

    private void ServiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || Models is null || displayedService == SettingsService) return;
        if (!SaveServiceSettings(activateSelection: false))
        {
            updating = true;
            try { Services.SelectedItem = displayedService; }
            finally { updating = false; }
            return;
        }
        LoadServiceFields();
        if (SettingsService.Id == "siwc") _ = RefreshAccountUi();
    }

    private ServiceProfile Profile(string id) => preferences.Profiles.TryGetValue(id, out var profile) ? profile : new();
    private string ModelInUi() => Models.SelectedItem is ProviderModel item && Models.Text == item.Label ? item.Id : Models.Text.Trim();
    private ServiceProfile ProfileFromUi() => new(ModelInUi(), ApiBase.Text.Trim(), AgyPath.Text.Trim());
    private static string CredentialId(Uri endpoint) => "endpoint:" + endpoint.AbsoluteUri.TrimEnd('/');

    private Propagation CaptureCurrent() => ServiceRoute(FindService(preferences.SelectedService));

    private Propagation ServiceRoute(ServiceChoice choice, ServiceProfile? settings = null)
    {
        var profile = settings ?? Profile(choice.Id);
        var endpoint = choice.Id == "custom" ? profile.Endpoint : choice.BaseUri;
        return new Propagation(choice.Id, profile.Model, endpoint ?? "", profile.Executable)
        {
            EffortModel = profile.Model, Effort = SavedEffort(choice.Id, profile.Model), SupportedEfforts = string.Join(",", Levels(choice.Id, profile.Model))
        };
    }

    private bool SaveServiceSettingsOnLeave() =>
        SettingsPage.Visibility != Visibility.Visible || SaveServiceSettings(activateSelection: true);

    private bool SaveServiceSettings(bool activateSelection)
    {
        if (displayedService is not { } service) return true;
        var profile = ProfileFromUi();
        var changed = profile != displayedProfile;
        var selected = activateSelection ? service.Id : preferences.SelectedService;
        if (!changed && selected == preferences.SelectedService) return true;
        return TryAction(() =>
        {
            if (changed && service.Id == "custom" && profile.Endpoint.Length > 0) _ = CheckedEndpoint(profile.Endpoint);
            var profiles = changed
                ? new Dictionary<string, ServiceProfile>(preferences.Profiles) { [service.Id] = profile }
                : preferences.Profiles;
            var next = new AppPreferences(selected, profiles);
            store.SaveSetting("preferences", next);
            preferences = next;
            displayedProfile = profile;
            UpdateWorkbenchModel();
        });
    }

    private void StoreKeyClick(object sender, RoutedEventArgs e)
    {
        if (activeWork is not null || connecting) return;
        TryAction(() =>
        {
            var endpoint = CheckedEndpoint(ApiBase.Text);
            var key = ApiKey.Password.Trim();
            if (key.Length == 0) { Say("请先填写 API 密钥。"); return; }
            secrets.Write(CredentialId(endpoint), key);
            ApiKey.Clear();
            Connection("密钥已保存。请点「刷新模型」验证连接。");
        });
    }

    private void RemoveKeyClick(object sender, RoutedEventArgs e)
    {
        if (activeWork is not null || connecting) return;
        TryAction(() =>
        {
            var endpoint = CheckedEndpoint(ApiBase.Text);
            secrets.Remove(CredentialId(endpoint));
            ApiKey.Clear();
            Connection("此地址的密钥已移除。");
        });
    }

    private async void SignInClick(object sender, RoutedEventArgs e) => await ConnectAsync(siwc.SignInAsync);
    private async void AddAccountClick(object sender, RoutedEventArgs e) => await ConnectAsync(siwc.AddAccountAsync);

    private async void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (accountUpdating || activeWork is not null || connecting || Accounts.SelectedItem is not ChatGptRegistration account) return;
        try
        {
            await siwc.SelectAccountAsync(account.ClientId);
            if (SettingsService.Id == "siwc")
            {
                Models.ItemsSource = null;
                Models.Text = "";
            }
            await RefreshAccountUi();
            Say("已切换 ChatGPT 账户。请刷新该账户的模型。");
        }
        catch (Exception ex) { Report(ex); }
    }

    private async Task ConnectAsync(Func<CancellationToken, Task> action)
    {
        if (activeWork is not null || connecting) return;
        if (BeginWork() is not { } work) return;
        connecting = true;
        Connection("正在等待浏览器授权。可在任务页暂停。");
        try
        {
            await action(work.Token);
            await RefreshAccountUi();
            var status = await siwc.StatusAsync(work.Token);
            if (status.Connected && status.ActiveClientId is { } client && !store.ReadSetting<bool>("siwc-welcome:" + client))
            {
                ShowInfo("已连接 ChatGPT", "此应用中符合条件的 AI 请求将计入你的 ChatGPT 计划。你可以在「管理 ChatGPT 用量」查看和管理。");
                store.SaveSetting("siwc-welcome:" + client, true);
            }
            await LoadModelsAsync(work.Token);
        }
        catch (OperationCanceledException) { Connection("授权已取消或超时。"); }
        catch (Exception ex) { Report(ex); Connection(lastStatusSource ?? ""); }
        finally { connecting = false; EndWork(work); }
    }

    private async void SignOutClick(object sender, RoutedEventArgs e)
    {
        if (activeWork is not null || connecting) return;
        try
        {
            await siwc.SignOutAsync();
            if (SettingsService.Id == "siwc")
            {
                Models.ItemsSource = null;
                Models.Text = "";
            }
            await RefreshAccountUi();
            Say("已退出当前 ChatGPT 账户");
        }
        catch (Exception ex) { Report(ex); }
    }

    private async Task RefreshAccountUi()
    {
        if (SettingsService.Id != "siwc") return;
        try
        {
            var status = await siwc.StatusAsync();
            var accounts = await siwc.ListRegistrationsAsync();
            if (SettingsService.Id != "siwc") return;
            accountUpdating = true;
            try
            {
                Accounts.ItemsSource = accounts;
                Accounts.SelectedItem = accounts.FirstOrDefault(account => account.ClientId == status.ActiveClientId);
                Accounts.Visibility = accounts.Count < 2 ? Visibility.Collapsed : Visibility.Visible;
                if (status.Connected) Connection(() => UiText.Format("ChatGPT 已连接 · {0}", UiText.Get(status.Message)));
                else Connection(status.Message);
            }
            finally { accountUpdating = false; }
        }
        catch (Exception ex) { Report(ex); }
    }

    private void BrowseAgyClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Antigravity CLI (agy.exe)|agy.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) AgyPath.Text = dialog.FileName;
    }

    private async void ModelsClick(object sender, RoutedEventArgs e)
    {
        if (activeWork is not null || connecting) return;
        if (BeginWork() is not { } work) return;
        try { await LoadModelsAsync(work.Token); }
        catch (OperationCanceledException) { Say("刷新已取消"); }
        catch (Exception ex) { Report(ex); Connection(lastStatusSource ?? ""); }
        finally { EndWork(work); }
    }

    private async Task LoadModelsAsync(CancellationToken cancellationToken)
    {
        var choice = SettingsService;
        var profile = ProfileFromUi();
        Connection("正在读取可用模型…");
        var list = await ReadAvailableModelsAsync(ServiceRoute(choice, profile), force: true, cancellationToken);
        if (!SettingsPage.IsVisible || SettingsService.Id != choice.Id ||
            (ProfileFromUi() with { Model = profile.Model }) != profile) return;
        var selectedModel = ModelInUi();
        Models.ItemsSource = list;
        Models.SelectedItem = list.FirstOrDefault(item => item.Id == selectedModel) ??
            (selectedModel == profile.Model ? list.FirstOrDefault() : null);
        if (Models.SelectedItem is null) Models.Text = selectedModel;
        if (list.Count == 0) Connection("当前服务未返回可选模型。");
        else Connection(() => UiText.Format("{0} 个可用模型。", list.Count));
    }

    private async Task<IReadOnlyList<ProviderModel>> ReadAvailableModelsAsync(Propagation route, bool force, CancellationToken token)
    {
        if (route.Service == "siwc")
        {
            var connection = await siwc.StatusAsync(token);
            if (!connection.Connected || connection.ActiveClientId is not { } account)
                throw new InvalidOperationException(UiText.Get("请先在设置里连接 ChatGPT，再提交任务。"));
            route = route with { Account = account };
        }
        var key = route with { Model = "", Effort = null, EffortModel = null, SupportedEfforts = null };
        if (!force && modelCatalogs.TryGetValue(key, out var saved)) return saved;
        var models = await CreateProvider(key).ModelsAsync(token);
        token.ThrowIfCancellationRequested();
        if (models.Count > 0)
        {
            modelCatalogs[key] = models;
            foreach (var item in models)
                if (item.ReasoningLevels is { } levels)
                    effortCatalog[route.Service + ":" + item.Id] = levels.Where(EffortNames.ContainsKey).Distinct().ToArray();
        }
        return models;
    }

    private ITranslationProvider CreateProvider(Propagation choice) => choice.Service switch
    {
        "siwc" => new SiwcProvider(siwc, choice.Account) { ReasoningEffort = choice.ForModel() },
        "agy" => new AntigravityProvider(string.IsNullOrWhiteSpace(choice.Executable) ? DefaultAgy : choice.Executable,
            Path.Combine(dataDirectory, "Antigravity")),
        _ => CreateCompatible(choice)
    };

    private CompatibleProvider CreateCompatible(Propagation choice)
    {
        var endpoint = CheckedEndpoint(FindService(choice.Service).Id == "custom" ? choice.Endpoint : FindService(choice.Service).BaseUri ?? "");
        return new CompatibleProvider(endpoint, CredentialId(endpoint), secrets) { ReasoningEffort = choice.ForModel() };
    }

    private static Uri CheckedEndpoint(string address)
    {
        if (!Uri.TryCreate(address.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("请提供 HTTPS API 基础地址，或 HTTP 本机地址。地址应包含服务所需的版本路径。");
        return uri;
    }

    private void DataFolderClick(object sender, RoutedEventArgs e) =>
        TryAction(() => Process.Start(new ProcessStartInfo { FileName = dataDirectory, UseShellExecute = true }));

    private void ChatGptUsageClick(object sender, RoutedEventArgs e) =>
        TryAction(() => Process.Start(new ProcessStartInfo { FileName = "https://chatgpt.com/settings/usage", UseShellExecute = true }));

    private readonly ConcurrentDictionary<string, string[]> effortCatalog = new();
    private readonly Dictionary<string, string> effortSelections = new();
    private static readonly Dictionary<string, string> EffortNames = new()
    {
        ["none"] = "关闭", ["minimal"] = "极低", ["low"] = "轻度", ["medium"] = "中等",
        ["high"] = "高", ["xhigh"] = "超高", ["max"] = "最高"
    };

    private string[] Levels(string service, string model)
    {
        if (service is not ("siwc" or "openai")) return [];
        var key = service + ":" + model;
        if (effortCatalog.TryGetValue(key, out var levels)) return levels;
        return model switch
        {
            "gpt-6.3-astra" => ["low", "medium", "high", "xhigh", "max"],
            "gpt-6.2-astra" or "gpt-6.2-sol" or "gpt-6.1-sol" or "gpt-6-sol" or "gpt-6-astra" =>
                ["low", "medium", "high", "xhigh"],
            "gpt-5.2" or "gpt-5.4" or "gpt-5.5" => ["none", "low", "medium", "high", "xhigh"],
            "gpt-5" or "gpt-5-mini" or "gpt-5-nano" => ["minimal", "low", "medium", "high"],
            "o3" or "o4-mini" => ["low", "medium", "high"],
            _ => []
        };
    }

    private static readonly string[] AutoModes = [EffortPolicy.Quality, EffortPolicy.Balanced, EffortPolicy.Speed, ""];
    private static string ModeLabel(string? mode) => UiText.Get(mode switch
    {
        EffortPolicy.Quality => "质量优先", EffortPolicy.Balanced => "均衡",
        EffortPolicy.Speed => "速度优先", _ => "模型默认"
    });
    private static int ModeIndex(string? value) => value is null or "" ? 3 : Math.Max(0, Array.IndexOf(AutoModes, value));
    private static string EffortLabel(string? value) => EffortPolicy.Automatic(value)
        ? UiText.Get("智能调节") : string.IsNullOrEmpty(value) ? UiText.Get("模型默认") : UiText.Get(EffortNames[value]);

    private string? SavedEffort(string service, string model)
    {
        var levels = Levels(service, model);
        if (levels.Length == 0) return null;
        var key = service + ":" + model;
        if (!effortSelections.TryGetValue(key, out var value))
            effortSelections[key] = value = store.ReadSetting<string>("effort:" + key) ?? EffortPolicy.Quality;
        return levels.Contains(value) || EffortPolicy.Automatic(value) ? value : null;
    }

    private void UpdateEffort(Propagation route, IReadOnlyList<ProviderModel> models)
    {
        foreach (var item in models)
            if (item.ReasoningLevels is { } options)
                effortCatalog[route.Service + ":" + item.Id] = options.Where(EffortNames.ContainsKey).ToArray();
        var levels = Levels(route.Service, route.Model);
        var value = SavedEffort(route.Service, route.Model);
        EffortMode.ItemsSource = AutoModes.Select(ModeLabel).ToArray();
        EffortMode.SelectedIndex = ModeIndex(value);
        currentLevels = [AutoModes[EffortMode.SelectedIndex], ..levels];
        EffortChoice.Tag = levels;
        EffortChoice.Maximum = levels.Length;
        EffortChoice.Value = Math.Max(0, Array.IndexOf(currentLevels, value ?? ""));
        EffortChoice.IsEnabled = levels.Length > 0;
        ShowEffort();
    }

    private string[] currentLevels = [""];
    private void ShowEffort()
    {
        var value = currentLevels[(int)EffortChoice.Value];
        EffortMode.Visibility = VisibleIf(EffortChoice.IsEnabled && EffortChoice.Value == 0);
        EffortCaption.Text = EffortLabel(value);
        var name = (WorkbenchModel.SelectedItem as ProviderModel)?.Id;
        if (!string.IsNullOrEmpty(name))
        {
            ModelCaption.Text = name;
            ModelChip.ToolTip = EffortChoice.IsEnabled ? name + " · " + (EffortPolicy.Automatic(value) ? ModeLabel(value) : EffortCaption.Text) : name;
        }
        EffortChoice.ToolTip = EffortCaption.Text;
        System.Windows.Automation.AutomationProperties.SetItemStatus(EffortChoice, EffortCaption.Text);
    }

    private void OpenModelPanel(object sender, RoutedEventArgs e)
    {
        ModelPanel.IsOpen = true;
        EffortChoice.Focus();
    }

    private void ModelPanelKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape || WorkbenchModel.IsDropDownOpen) return;
        ModelPanel.IsOpen = false;
        ModelChip.Focus();
        e.Handled = true;
    }

    private void ResetEffort(object sender, RoutedEventArgs e)
    {
        EffortMode.SelectedIndex = 0;
        EffortChoice.Value = 0;
    }

    private void EffortModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (fillingWorkbenchModels || !IsInitialized || EffortMode.SelectedIndex < 0) return;
        currentLevels[0] = AutoModes[EffortMode.SelectedIndex];
        if (EffortChoice.Value == 0) SaveEffort();
    }

    private void EffortChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (fillingWorkbenchModels || !IsInitialized) return;
        SaveEffort();
    }

    private void SaveEffort()
    {
        ShowEffort();
        var value = currentLevels[(int)EffortChoice.Value];
        var route = CaptureCurrent();
        var key = route.Service + ":" + route.Model;
        if (!TryAction(() =>
        {
            store.SaveSetting("effort:" + key, value);
            effortSelections[key] = value;
        })) UpdateWorkbenchModel();
    }

    private bool fillingWorkbenchModels;
    private int modelRequest;

    private void UpdateWorkbenchModel() => FillWorkbenchModels(CaptureCurrent(), []);

    private void FillWorkbenchModels(Propagation route, IReadOnlyList<ProviderModel> models)
    {
        var label = route.Model.Length == 0 ? UiText.Get("请选择可用模型") : route.Model;
        ModelCaption.Text = label;
        ModelChip.ToolTip = label;
        fillingWorkbenchModels = true;
        try
        {
            WorkbenchModel.ItemsSource = new[] { new ProviderModel(route.Model, label) }
                .Concat(models.Where(m => m.Id != route.Model)).ToArray();
            WorkbenchModel.SelectedIndex = 0;
            UpdateEffort(route, models);
        }
        finally { fillingWorkbenchModels = false; }
    }

    private async void OpenWorkbenchModels(object sender, EventArgs e)
    {
        var request = ++modelRequest;
        var route = CaptureCurrent();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var models = await ReadAvailableModelsAsync(route, false, timeout.Token);
            var active = CaptureCurrent();
            if (request != modelRequest || route.Service != active.Service || route.Model != active.Model ||
                route.Endpoint != active.Endpoint || !WorkbenchModel.IsDropDownOpen) return;
            FillWorkbenchModels(active, models);
            if (models.Count == 0) Say("当前服务未返回可选模型。");
        }
        catch (Exception ex)
        {
            if (request == modelRequest && WorkbenchModel.IsDropDownOpen) Report(ex);
        }
    }

    private void ChooseWorkbenchModel(object sender, SelectionChangedEventArgs e)
    {
        if (fillingWorkbenchModels || WorkbenchModel.SelectedItem is not ProviderModel model ||
            model.Id.Length == 0 || model.Id == CaptureCurrent().Model) return;
        var service = preferences.SelectedService;
        TryAction(() =>
        {
            var profile = Profile(service) with { Model = model.Id };
            var next = new AppPreferences(service, new(preferences.Profiles) { [service] = profile });
            store.SaveSetting("preferences", next);
            preferences = next;
            if (displayedService?.Id == service)
            {
                Models.SelectedIndex = -1;
                Models.Text = model.Id;
                displayedProfile = ProfileFromUi();
            }
        });
        UpdateWorkbenchModel();
    }

    private sealed record ServiceChoice(string Id, string SourceLabel, string? BaseUri = null)
    {
        public string Label => UiText.Get(SourceLabel);
    }
    private sealed record ServiceProfile(string Model = "", string Endpoint = "", string Executable = "");
    private sealed record Propagation(string Service, string Model, string Endpoint, string Executable, string? Account = null)
    {
        public string? EffortModel { get; init; }
        public string? Effort { get; init; }
        public string? SupportedEfforts { get; init; }
        public string? ForModel() => Model == EffortModel && !EffortPolicy.Automatic(Effort) ? Effort : null;
    }
    private sealed record AppPreferences
    {
        public AppPreferences() { }
        public AppPreferences(string selectedService, Dictionary<string, ServiceProfile> profiles)
        { SelectedService = selectedService; Profiles = profiles; }
        public string SelectedService { get; init; } = "siwc";
        public Dictionary<string, ServiceProfile> Profiles { get; init; } = [];
    }
}
