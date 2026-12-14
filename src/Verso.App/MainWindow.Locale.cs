using System.Windows;
using System.Windows.Controls;

namespace Verso.App;

public partial class MainWindow
{
    private static readonly LocaleChoice[] InterfaceLocales =
    [
        new("zh-Hans", "简体中文"),
        new("en", "English"),
        new("fr", "Français")
    ];

    private string? lastStatusSource;
    private readonly HashSet<string> pendingLocalePages = new(StringComparer.Ordinal);

    private void InitializeLocale()
    {
        InterfaceLanguage.ItemsSource = InterfaceLocales;
        InterfaceLanguage.SelectedValue = UiText.Current;
    }

    private void InterfaceLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updating || InterfaceLanguage.SelectedValue is not string code || code == UiText.Current) return;
        if (!TryAction(() => store.SaveSetting("interface-language", code)))
        {
            InterfaceLanguage.SelectedValue = UiText.Current;
            return;
        }

        UiText.Select(code);
        tray?.RefreshLabels();
        SetLanguageControl();
        RefreshSwatches();
        if (LibraryPage.IsVisible) RefreshLibraryLabels();
        pendingLocalePages.UnionWith(["Workbench", "Materials", "Tasks"]);
        if (WorkbenchPage.IsVisible) RefreshPageLocale("Workbench");
        if (MaterialsPage.IsVisible) RefreshPageLocale("Materials");
        if (TasksPage.IsVisible) RefreshPageLocale("Tasks");
        RefreshServiceLabels();
        if (lastStatusSource is not null) Say(lastStatusSource);
    }

    private void RefreshPageLocale(string page)
    {
        if (!pendingLocalePages.Remove(page)) return;
        switch (page)
        {
            case "Workbench": UpdateWorkbenchModel(); RefreshWorkbenchLocale(); break;
            case "Materials": RefreshMaterialLocale(); break;
            case "Tasks": RefreshJobs(); break;
        }
    }

    private void RefreshWorkbenchLocale() => RefreshFocus();

    private sealed record LocaleChoice(string Code, string Label);
    private sealed record LocalizedChoice(string Key)
    {
        public string Label => UiText.Get(Key);
    }
}
