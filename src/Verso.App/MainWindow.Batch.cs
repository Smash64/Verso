using System.IO;
using System.Windows;
using System.Windows.Controls;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private readonly SemaphoreSlim importQueue = new(1, 1);

    private void FileDragOver(object sender, DragEventArgs e)
    {
        if (immersive!=null){e.Handled=true;e.Effects=DragDropEffects.None;return;}
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void FilesDropped(object sender, DragEventArgs e)
    {
        if (immersive!=null){e.Handled=true;e.Effects=DragDropEffects.None;return;}
        if (!e.Data.GetDataPresent(DataFormats.FileDrop, false)) return;
        e.Handled = true;
        e.Effects = e.AllowedEffects & DragDropEffects.Copy;
        try
        {
            if (e.Effects == DragDropEffects.Copy && e.Data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths)
                await ImportBooksAsync(paths);
        }
        catch (Exception ex) { Report(ex); }
    }

    private async Task ImportBooksAsync(IReadOnlyList<string> paths)
    {
        await importQueue.WaitAsync();
        try { await ImportFilesAsync(paths); }
        finally { importQueue.Release(); }
    }

    private async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        var imported = new Dictionary<string, BookDocument>(StringComparer.Ordinal);
        var errors = new List<string>();
        for (var index = 0; index < paths.Count; index++)
        {
            var path = paths[index];
            Say($"正在导入 EPUB · {index + 1}/{paths.Count}");
            try
            {
                if (Directory.Exists(path) || !Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add($"{Path.GetFileName(path)} · {UiText.Get("仅支持 EPUB 文件")}");
                    continue;
                }
                var document = await Task.Run(() => store.ImportBook(path));
                imported.TryAdd(document.Id, document);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                errors.Add($"{Path.GetFileName(path)} · {ex.Message}");
            }
        }
        if (imported.ContainsKey(book?.Id ?? ""))
        {
            previousEditionView = null;
            activeEdition = activeEdition with { Revision = -1 };
        }
        if (!IsLoaded) return;
        if (imported.Count > 0 && immersive is not null) LeaveImmersive();
        if (imported.Count > 0) RefreshBooks();
        if (imported.Count == 1)
        {
            var document = imported.Values.Single();
            OpenDocument(document, document.ImportedTranslationLanguage);
        }
        else if (imported.Count > 0)
        {
            LibraryTab.IsChecked = true;
            LibrarySearch.Clear();
            LibraryFilter.SelectedIndex = 0;
            SetLibraryMultiSelect(true);
            Books.SelectedItems.Clear();
            foreach (var item in Books.Items.OfType<LibraryItem>().Where(item => imported.ContainsKey(item.Id)))
                Books.SelectedItems.Add(item);
        }
        var bilingualCount = imported.Values.Count(document => document.ImportedTranslationLanguage is not null);
        Say($"导入完成 · {imported.Count} 本可用" +
            (bilingualCount == 0 ? "" : $" · 已分离 {bilingualCount} 本双语书的原文和译文") +
            (errors.Count == 0 ? "" : $" · {errors.Count} 个文件未导入"));
        if (errors.Count > 0) ShowInfo("导入结果", UiText.Format("已导入 {0} 本，以下 {1} 项导入失败。", imported.Count, errors.Count)
            + "\n\n" + string.Join("\n\n", errors));
    }

    private async void BatchClick(object sender, RoutedEventArgs e)
    {
        if (preparingJobs || !SaveBeforeMoving()) return;
        var selection = Books.Items.OfType<LibraryItem>().Where(item => Books.SelectedItems.Contains(item)).ToArray();
        if (selection.Length == 0) { Say("请在书库选择要翻译的书。"); return; }
        SetPreparingJobs(true);
        try
        {
            var selected = await Task.Run(() => selection.Select(item => store.OpenBook(item.Id)).ToArray());
            await ConfigureBatchAsync(selected);
        }
        catch (Exception ex) { Report(ex); }
        finally { SetPreparingJobs(false); }
    }

    private async Task ConfigureBatchAsync(BookDocument[] selected, string? targetOverride = null, string[]? initialChapters = null)
    {
        using var loadingModels = new CancellationTokenSource();
        var catalog = CreateDialogModelCatalog(loadingModels.Token);
        var model = CaptureCurrent();
        var panel = new StackPanel();
        panel.Children.Add(Note(selected.Length == 1 ? selected[0].Title : UiText.Format("已选 {0} 本", selected.Length)));
        var defaultLanguage = targetOverride ?? (selected.Length == 1
            ? store.ReadSetting<ReadingCursor>("cursor:" + selected[0].Id)?.Language ?? selected[0].ImportedTranslationLanguage ?? language
            : language);
        var target = TranslationLanguages(panel, selected, defaultLanguage);
        var common = ModelChoice(panel, model, catalog);
        var entries = new List<BookBatchForm>();
        var scope = selected.Length == 1
            ? CreateChapterScope(panel, selected[0], initialChapters?.ToHashSet(StringComparer.Ordinal)) : null;
        var preparation = PreparationForm(panel, selected, common);
        if (scope is not null)
            entries.Add(new(selected[0], () => target.SelectedValue as string ?? "", common.Read, scope, preparation));
        else
        {
            var individual = new StackPanel();
            var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 3) };
            individual.Children.Add(actions);
            BatchScopeAction("翻译全部", entry => entry.Scope.SelectAll());
            BatchScopeAction("恢复默认选择", entry => entry.Scope.Reset());
            foreach (var document in selected)
            {
                var body = new StackPanel { Margin = new Thickness(8, 4, 0, 7) };
                individual.Children.Add(new Expander { Header = $"{document.Title} · {document.Chapters.Count} 章",
                    Content = body, Margin = new Thickness(0, 4, 0, 0) });
                var ownScope = CreateChapterScope(body, document, null);
                var ownLanguage = TranslationLanguages(body, [document], "", inherit: true);
                var ownModel = ModelChoice(body, model, catalog, common);
                var custom = Check(body, "为本书单独设置译前资料");
                var overrides = new StackPanel { Visibility = Visibility.Collapsed };
                body.Children.Add(overrides);
                Func<PreparationRecipe>? overrideForm = null;
                custom.Checked += (_, _) =>
                {
                    overrideForm ??= PreparationForm(overrides, [document], ownModel, initial: preparation());
                    overrides.Visibility = Visibility.Visible;
                };
                custom.Unchecked += (_, _) => overrides.Visibility = Visibility.Collapsed;
                entries.Add(new(document,
                    () => ownLanguage.SelectedValue as string is { Length: > 0 } code ? code : target.SelectedValue as string ?? "",
                    ownModel.Read, ownScope, () =>
                    {
                        if (custom.IsChecked == true && overrideForm is not null) return overrideForm();
                        var recipe = preparation();
                        return ownModel.Read().Service == common.Read().Service ? recipe :
                            recipe with { GlossaryModel = "", StyleModel = "" };
                    }));
            }
            panel.Children.Add(new Expander { Header = UiText.Get("逐本调整"), Content = individual, Margin = new Thickness(0, 12, 0, 4) });

            void BatchScopeAction(string label, Action<BookBatchForm> apply)
            {
                var button = new Button { Content = UiText.Get(label), Style = (Style)FindResource("CompactButton") };
                button.Click += (_, _) =>
                {
                    foreach (var entry in entries) apply(entry);
                };
                actions.Children.Add(button);
            }
        }

        var error = Note("");
        panel.Children.Add(error);
        var configured = new List<BookBatchChoice>();
        var accepted = Ask("翻译设置", panel, "开始翻译", () =>
        {
            configured.Clear();
            foreach (var entry in entries)
            {
                var chapters = entry.Scope.Read();
                if (chapters.Length == 0) continue;
                var targetCode = entry.Language();
                var route = entry.Model();
                if (route.Model.Length == 0)
                {
                    error.Text = UiText.Format("请为《{0}》选择模型。", entry.Document.Title);
                    return false;
                }
                configured.Add(new(entry.Document, targetCode, route, chapters, entry.Recipe()));
            }
            if (configured.Count > 0) return true;
            error.Text = UiText.Get("请至少选择一个章节。");
            return false;
        }, width: 730);
        loadingModels.Cancel();
        if (accepted != true) return;

        var batchId = selected.Length > 1 ? Guid.NewGuid().ToString("N") : null;
        var queue = new List<VerseJob>();
        var review = new StackPanel();
        Propagation? chat = null;
        foreach (var item in configured)
        {
            var saved = store.ReadSavedParagraphIds(item.Document.Id, item.Language);
            var reserved = jobs.Where(j=>j.BookId==item.Document.Id && !j.MaterialsOnly && (IsQueued(j)||IsRunning(j))
                && j.Language.Equals(item.Language,StringComparison.OrdinalIgnoreCase)).SelectMany(j=>j.Paragraphs).ToHashSet();
            var notes=store.FocusNotes(item.Document.Id,item.Language);
            var paragraphs = item.Chapters.SelectMany(ch => ch.Paragraphs)
                .Where(p => !saved.Contains(p.Id) && !reserved.Contains(p.Id) && notes.GetValueOrDefault(p.Id)?.Candidate==null).Select(p => p.Id).ToArray();
            var chapterIds = item.Chapters.Select(ch => ch.Id).ToArray();
            if (paragraphs.Length == 0)
            {
                review.Children.Add(Note(UiText.Format("《{0}》的所选章节均已有译文。", item.Document.Title)));
                continue;
            }
            if (jobs.Any(job => !job.MaterialsOnly && (IsQueued(job) || IsRunning(job)) &&
                job.BookId == item.Document.Id && job.Language.Equals(item.Language, StringComparison.OrdinalIgnoreCase) &&
                job.Chapters.SequenceEqual(chapterIds)))
            {
                review.Children.Add(Note(UiText.Format("《{0}》的所选章节已在队列中。", item.Document.Title)));
                continue;
            }
            var route = item.Choice;
            if (route.Service == "siwc")
            {
                chat ??= await AuthorizeJobRouteAsync(route);
                if (chat is null) return;
                route = route with { Account = chat.Account };
            }
            queue.Add(new VerseJob(Guid.NewGuid().ToString("N"), item.Document.Id, item.Document.Title, item.Language, route,
                paragraphs, chapterIds, "等待", 0, DateTimeOffset.Now, "", batchId, queue.Count + 1) { Recipe = item.Recipe, Submitted=paragraphs.Where(notes.ContainsKey).ToDictionary(id=>id,id=>notes[id].Stamp) });
        }
        if (queue.Count == 0)
        {
            ShowInfo("翻译范围", string.Join("\n", review.Children.OfType<TextBlock>().Select(block => block.Text)));
            return;
        }
        SubmitJobs(queue.Select(job => job with { BatchSize = queue.Count }).ToArray());
    }

    private ComboBox TranslationLanguages(Panel panel, IEnumerable<BookDocument> documents, string defaultLanguage, bool inherit = false)
    {
        var entries = LanguageList.Select(item => item with { Label = UiText.Get(item.Label) }).ToList();
        var editions = documents.SelectMany(doc => store.ListEditions(doc.Id).Append(doc.ImportedTranslationLanguage))
            .Append(defaultLanguage).OfType<string>().Where(code => code.Length > 0 && code != "und").Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var code in editions)
            if (!entries.Any(option => option.Code.Equals(code, StringComparison.OrdinalIgnoreCase)))
                entries.Add(new(code, WorkbenchLanguage(code) is null ? LanguageName(code) : $"{LanguageName(code)} · {code}"));
        if (inherit) entries.Insert(0, new("", UiText.Get("沿用批次")));
        var combo = FormCombo(panel, "目标语言", entries, nameof(LanguageChoice.Label));
        combo.SelectedValuePath = nameof(LanguageChoice.Code);
        combo.SelectedItem = entries.FirstOrDefault(item => item.Code.Equals(defaultLanguage, StringComparison.OrdinalIgnoreCase)) ?? entries[0];
        return combo;
    }

    private sealed record BookBatchForm(BookDocument Document, Func<string> Language, Func<Propagation> Model,
        ChapterScope Scope, Func<PreparationRecipe> Recipe);
    private sealed record BookBatchChoice(BookDocument Document, string Language, Propagation Choice, BookChapter[] Chapters, PreparationRecipe Recipe);
}
