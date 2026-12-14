using System.ComponentModel;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.App;

public partial class MainWindow : Window
{
    private readonly string dataDirectory;
    private readonly LocalStore store;
    private readonly SiwcClient siwc;
    private readonly LocalSecrets secrets;
    private readonly List<VerseJob> jobs;
    private BookDocument? book;
    private BookChapter? chapter;
    private BookParagraph? paragraph;
    private sealed record EditionView(string Language, long Revision, ImmutableDictionary<string, SavedParagraph> Drafts,
        Dictionary<string, FocusNote> Notes, Dictionary<string, FocusFacts> Facts)
    {
        public Dictionary<string, ChapterStats> Chapters { get; } = new();
        public Dictionary<string, ChapterStats> ByParagraph { get; } = new();
    }
    private EditionView activeEdition = new("", -1, ImmutableDictionary<string, SavedParagraph>.Empty, new(), new());
    private EditionView? previousEditionView;
    private ImmutableDictionary<string, SavedParagraph> edition => activeEdition.Drafts;
    private string language = "zh-Hans";
    private bool updating;
    private bool closingAfterPause;
    private CancellationTokenSource? activeWork;
    private AppPreferences preferences;
    private ReadingCursor? persistedCursor;

    public MainWindow()
    {
        dataDirectory = App.DataDirectory;
        store = new LocalStore(dataDirectory);
        UiText.Select(store.ReadSetting<string>("interface-language"));
        var credentials = Path.Combine(App.HomeDirectory, "Credentials");
        siwc = new SiwcClient(credentials);
        secrets = new LocalSecrets(credentials);
        preferences = store.ReadSetting<AppPreferences>("preferences") ?? new();
        jobs = store.ReadSetting<List<VerseJob>>("jobs") ?? [];
        // Legacy versions persisted a global stop after any failed job. Only individual pauses survive restart.
        RecoverJobProgress();
        updating = true;
        InitializeComponent();
        InitializeLocale();
        InitializeDesktop();
        InitializeFocus();
        InitializeThemes();
        InitializeMaterials();
        SetLanguageControl();
        LoadSettingsUi();
        UpdateWorkbenchModel();
        RefreshBooks();
        RefreshJobs();
        updating = false;
        Loaded += async (_, _) =>
        {
            ScheduleQueue();
            await RefreshAccountUi();
        };
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (updating || LibraryPage is null || sender is not RadioButton { Tag: string page }) return;
        if (page != "Settings" && !SaveServiceSettingsOnLeave())
        {
            updating = true;
            try { SettingsTab.IsChecked = true; }
            finally { updating = false; }
            return;
        }
        if (page != "Workbench" && WorkbenchPage.IsVisible && !SaveBeforeMoving())
        {
            updating = true;
            WorkbenchTab.IsChecked = true;
            updating = false;
            return;
        }
        Counters.Visibility = VisibleIf(page == "Workbench");
        KeyHint.Visibility = VisibleIf(page == "Workbench" && ActualWidth > 1080);
        LibraryPage.Visibility = page == "Library" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Library") TryAction(RefreshBooks);
        WorkbenchPage.Visibility = page == "Workbench" ? Visibility.Visible : Visibility.Collapsed;

        TasksPage.Visibility = page == "Tasks" ? Visibility.Visible : Visibility.Collapsed;
        MaterialsPage.Visibility = page == "Materials" ? Visibility.Visible : Visibility.Collapsed;
        if (page == "Materials") RefreshTerms();
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        RefreshPageLocale(page);
    }

    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "EPUB 书籍 (*.epub)|*.epub", Multiselect = true, CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (sender is Button button) button.IsEnabled = false;
            await ImportBooksAsync(dialog.FileNames);
        }
        catch (Exception ex) { Report(ex); }
        finally { if (sender is Button button) button.IsEnabled = true; }
    }

    private void BookKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OpenSelectedBook(sender, e);
    }

    private void OpenSelectedBook(object sender, RoutedEventArgs e)
    {
        if (Books.SelectedItem is not LibraryItem item) return;
        try { OpenDocument(store.OpenBook(item.Id)); }
        catch (Exception ex) { Report(ex); }
    }

    private void OpenDocument(BookDocument document, string? target = null)
    {
        if (!SaveBeforeMoving()) return;
        var cursor = store.ReadSetting<ReadingCursor>("cursor:" + document.Id);
        RememberLegacyMaterialLanguage(document, cursor?.Language ?? "zh-Hans");
        var imported = document.ImportedTranslationLanguage;
        var revision = store.LatestTranslationRevision();
        var languages = store.ListEditions(document.Id);
        var importedEdition = imported is not null && !languages.Contains(imported, StringComparer.OrdinalIgnoreCase) &&
            languages.Contains("und", StringComparer.OrdinalIgnoreCase) ? "und" : imported;
        if (target == imported) target = importedEdition;
        var next = target ?? cursor?.Language ?? importedEdition ?? "zh-Hans";
        var view = ReadEditionView(document, next, revision);
        var materials = ReadMaterial(document, next);
        previousEditionView = null;
        activeEdition = view;
        book = document;
        BookHeading.Text = document.Title;
        persistedCursor = cursor;
        savedEditionLanguages = languages;
        parallelEditionLanguage = importedEdition;
        language = next;
        SetLanguageControl();
        LoadMaterials(materials);
        StartFocus(cursor?.Chapter, cursor?.Paragraph);
        if (WorkbenchTab.IsChecked == true)
            Navigate(WorkbenchTab, new RoutedEventArgs());
        else
            WorkbenchTab.IsChecked = true;
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating && Languages.SelectedItem is LanguageChoice choice) SwitchLanguage(choice.Code);
    }

    private void LanguageEntry(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!updating && Languages.SelectedItem is null) SwitchLanguage(Languages.Text.Trim());
    }

    private void SwitchLanguage(string target)
    {
        if (book is not { } document || target.Equals(language, StringComparison.OrdinalIgnoreCase)) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(target, "^[A-Za-z]{2,8}(?:-[A-Za-z0-9]{1,8}){0,4}$"))
        {
            Say("请输入有效的语言代码，例如 zh-Hans 或 en。");
            SetLanguageControl();
            return;
        }
        if (!SaveBeforeMoving()) { SetLanguageControl(); return; }
        if (!TryAction(() =>
        {
            var revision = store.LatestTranslationRevision();
            var languages = revision == activeEdition.Revision ? savedEditionLanguages : store.ListEditions(document.Id);
            var next = languages.FirstOrDefault(code => code.Equals(target, StringComparison.OrdinalIgnoreCase))
                ?? LanguageList.FirstOrDefault(item => item.Code.Equals(target, StringComparison.OrdinalIgnoreCase))?.Code
                ?? string.Join('-', target.Split('-').Select((part, index) => index == 0 ? part.ToLowerInvariant()
                    : part.Length == 2 ? part.ToUpperInvariant()
                    : part.Length == 4 ? char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant() : part.ToLowerInvariant()));
            var cached = previousEditionView;
            var view = cached is not null && cached.Revision == revision && cached.Language.Equals(next, StringComparison.OrdinalIgnoreCase)
                ? cached : ReadEditionView(document, next, revision);
            var materials = ReadMaterial(document, next);
            previousEditionView = activeEdition;
            activeEdition = view;
            savedEditionLanguages = languages;
            language = next;
            SetLanguageControl();
            StartFocus(chapter?.Id, paragraph?.Id);
            LoadMaterials(materials);
        })) SetLanguageControl();
    }

    private static bool IsBookHeading(BookParagraph? item) => item?.Kind is "h1" or "h2" or "h3" or "h4" or "h5" or "h6";

    private void HandleClose(object? sender, CancelEventArgs e)
    {
        if (closingAfterPause) return;
        if (!SaveBeforeMoving() || !SaveServiceSettingsOnLeave()) { e.Cancel = true; return; }
        if (tray is not null && !exitRequested)
        {
            e.Cancel = true;
            Dispatcher.BeginInvoke(HideToTray);
            return;
        }

        if (activeWork is null) return;
        if (Ask("关闭 Verso", Note(UiText.Get("结束当前请求。已保存的结果可在下次打开时继续。")), "退出 Verso") != true)
        {
            e.Cancel = true;
            return;
        }
        if (activeWork is not { } work) return;
        closingAfterPause = true;
        work.Cancel();
        e.Cancel = true;
    }

    private static string MarkedText(IReadOnlyList<string> runs) =>
        string.Concat(runs.Select((run, index) => index == 0 ? run : $"⟦R{index}⟧{run}"));

    private bool TryAction(Action action)
    {
        try { action(); return true; }
        catch (Exception ex) { Report(ex); return false; }
    }

    private void Say(string message)
    {
        lastStatusSource = message;
        Status.Text = UiText.Get(message);
        Status.ToolTip = Status.Text;
    }
    private void Report(Exception ex)
    {
        var expected = ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException or UnauthorizedAccessException;
        Say(expected ? ex.Message : UiText.Format("操作未完成（{0}）。", ex.GetType().Name));
    }

    private sealed record ReadingCursor(string Language, string Chapter, string? Paragraph);
    private static string TileCaption(string text, int number)
    {
        const int limit = 90;
        var content = text.AsSpan().TrimStart();
        var end = Math.Min(content.Length, limit);
        if (end < content.Length && char.IsHighSurrogate(content[end - 1])) end--;
        var excerpt = string.Join(' ', content[..end].ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return $"{number} · {excerpt}{(end < content.Length ? "…" : "")}";
    }
}
