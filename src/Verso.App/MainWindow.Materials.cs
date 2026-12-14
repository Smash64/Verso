using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private static readonly string[] TermTypes = ["名称", "术语", "短语"];
    private static readonly string[] RegisterChoices = ["自动", "偏正式", "偏亲近", "中性"];
    private static readonly string[] NamingChoices = ["自动", "保留原名", "音译", "按含义翻译"];
    private BookMaterial material = new("", "");
    private bool loadingMaterial;
    private static readonly string[] StyleLabels = ["语调", "语体", "叙述视角", "句子节奏", "幽默", "节奏", "标志性手法"];

    private void InitializeMaterials()
    {
        TermThreshold.ItemsSource = new[] { 1, 2, 3, 5, 10 };
        RefreshMaterialLocale();
        LoadMaterials();
    }

    private void RefreshMaterialLocale()
    {
        loadingMaterial = true;
        try
        {
            var sort = Math.Max(0, TermSort.SelectedIndex);
            SetChoices(MaterialRegister, RegisterChoices, Math.Clamp(material.Register, 0, RegisterChoices.Length - 1));
            SetChoices(MaterialNaming, NamingChoices, Math.Clamp(material.Naming, 0, NamingChoices.Length - 1));
            SetChoices(TermSort, ["优先级", "出现次数 ↓", "跨章数 ↓", "原词 A–Z"], sort);
            SetChoices(TermIssue, ["全部原因","译名冲突","缺少译名","仅 AI 编写","保留原文"], Math.Max(0,TermIssue.SelectedIndex));
            BuildStyleFields();
            RefreshMaterialLanguage();
            RefreshTerms();
        }
        finally { loadingMaterial = false; }

        static void SetChoices(ComboBox box, IEnumerable<string> options, int selected)
        {
            box.DisplayMemberPath = nameof(LocalizedChoice.Label);
            box.SelectedValuePath = nameof(LocalizedChoice.Key);
            box.ItemsSource = options.Select(key => new LocalizedChoice(key)).ToArray();
            box.SelectedIndex = selected;
        }
    }

    private void RefreshMaterialLanguage()
    {
        MaterialBook.Text = book?.Title ?? UiText.Get("词汇表");
        GenerateMaterialsButton.IsEnabled = book is not null;
        MaterialLanguage.ItemsSource = Languages.ItemsSource ?? BuildLanguageChoices();
        MaterialLanguage.SelectedValue = language;
    }

    private void LoadMaterials(BookMaterial? loaded = null)
    {
        loadingMaterial = true;
        try
        {
            material = loaded ?? new("", "");
            ResetSheetEdition();
            RefreshMaterialLanguage();
            TermThreshold.SelectedItem = material.MinimumUses;
            Voice.Text = material.Voice;
            RefreshStyleFields();
            MaterialRegister.SelectedIndex = Math.Clamp(material.Register, 0, RegisterChoices.Length - 1);
            MaterialNaming.SelectedIndex = Math.Clamp(material.Naming, 0, NamingChoices.Length - 1);
            UseGlossary.IsChecked = material.Enabled;
            RefreshTerms();
        }
        finally { loadingMaterial = false; }
    }

    private BookMaterial ReadMaterial(BookDocument document, string target)
    {
        var scoped = store.ReadSetting<BookMaterial>(MaterialKey(document, target));
        if (scoped is not null) return CountLegacy(document, scoped);
        var legacy = store.ReadSetting<BookMaterial>("material:" + document.Id);
        if (legacy is null) return new("", "");
        var legacyLanguage = store.ReadSetting<string>("legacy-material-language:" + document.Id) ??
            store.ReadSetting<ReadingCursor>("cursor:" + document.Id)?.Language ?? "zh-Hans";
        return target.Equals(legacyLanguage, StringComparison.OrdinalIgnoreCase)
            ? CountLegacy(document, legacy) : new("", "");
    }

    private void RememberLegacyMaterialLanguage(BookDocument document, string target)
    {
        var key = "legacy-material-language:" + document.Id;
        if (store.ReadSetting<string>(key) is null && store.ReadSetting<BookMaterial>("material:" + document.Id) is not null)
            store.SaveSetting(key, target);
    }

    private static string MaterialKey(BookDocument document, string target) => $"material:{document.Id}:{target.ToLowerInvariant()}";

    private void MaterialLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loadingMaterial && book is not null && MaterialLanguage.SelectedItem is LanguageChoice choice)
        {
            SwitchLanguage(choice.Code);
            if (!choice.Code.Equals(language, StringComparison.OrdinalIgnoreCase))
            {
                loadingMaterial = true;
                try { MaterialLanguage.SelectedValue = language; }
                finally { loadingMaterial = false; }
            }
        }
    }

    private void MaterialPolicyChanged(object sender, RoutedEventArgs e)
    {
        if (loadingMaterial || book is null || UseGlossary is null) return;
        if (!PersistMaterial(material with
        {
            Register = MaterialRegister.SelectedIndex,
            Naming = MaterialNaming.SelectedIndex,
            MinimumUses = TermThreshold.SelectedItem as int? ?? 1,
            Enabled = UseGlossary.IsChecked == true
        })) LoadMaterials(material);
    }

    private void VoiceLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!loadingMaterial && book is not null && material.Voice != Voice.Text)
            PersistMaterial(material with { Voice = Voice.Text });
    }

    private bool PersistMaterial(BookMaterial state, GlossaryRevision? revision = null)
    {
        if (book is null) return false;
        return TryAction(() =>
        {
            if (Writing(book.Id, language)) throw new InvalidOperationException(UiText.Get("请先暂停本书的翻译，再修改译书资料。"));
            var updated = store.SaveBookMaterial(book, language, state, revision);
            material = state;
            UpdateSheetMeta();
            ApplyCommittedDrafts(book, language, updated);
            Say(updated.Count == 0 ? UiText.Get(revision is null ? "词汇表已保存" : "没有可安全替换的旧译名，译文未变。") :
                UiText.Format("词汇表已保存，已统一 {0} 个段落的译名。", updated.Count));
        });
    }

    private static BookMaterial CountLegacy(BookDocument document, BookMaterial value)
    {
        var entries = Entries(value);
        if (entries.All(e => e.Count >= 0)) return value.Terms is null ? value with { Terms=entries.ToArray() } : value;
        var counts = new TermIndex(entries.Select(e => e.Source)).Count(document.Chapters);
        return value with { Terms = entries.Select(e => e with { Count = counts.GetValueOrDefault(e.Source), Reviewed = e.Reviewed || e.Count < 0 }).ToArray() };
    }

    private void BuildStyleFields()
    {
        StyleFields.Children.Clear();
        for (var i = 0; i < StyleLabels.Length; i++)
        {
            var cell = new StackPanel { Margin = new Thickness(0, 0, 8, 3) };
            var key = TranslationPreparation.StyleKeys[i];
            var field = Field(cell, StyleLabels[i], material.Style?.GetValueOrDefault(key));
            field.Tag = key;
            field.TextWrapping = TextWrapping.Wrap;
            field.AcceptsReturn = true;
            field.LostKeyboardFocus += (_, _) =>
            {
                if (loadingMaterial || book is null || (material.Style?.GetValueOrDefault(key) ?? "") == field.Text) return;
                var values = new Dictionary<string,string>(material.Style ?? []) { [key] = field.Text.Trim() };
                PersistMaterial(material with { Style = values });
            };
            StyleFields.Children.Add(cell);
        }
    }

    private void RefreshStyleFields()
    {
        foreach (var cell in StyleFields.Children.OfType<StackPanel>())
            foreach (var field in cell.Children.OfType<TextBox>()) field.Text = material.Style?.GetValueOrDefault((string)field.Tag) ?? "";
    }

    private void MaterialSectionChanged(object sender, RoutedEventArgs e)
    {
        if (SheetBody is null) return;
        var style = SheetTab.IsChecked != true;
        StyleEditor.Visibility = VisibleIf(style);
        SheetBody.Visibility = VisibleIf(!style);
        if (!style) RefreshTerms();
    }

    private void MaterialFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!loadingMaterial && MaterialTerms is not null) RefreshTerms();
    }

    private void AddTermClick(object sender, RoutedEventArgs e) => EditTerm(null);
    private void EditTermClick(object sender, RoutedEventArgs e)
    {
        if (MaterialTerms.SelectedItem is GlossaryEntry entry) EditTerm(entry);
    }

    private void EditTerm(GlossaryEntry? entry)
    {
        if (book is null || !SaveBeforeMoving()) return;
        var panel = new StackPanel();
        var category = FormCombo(panel, "类别", SheetGroups);
        category.SelectedValue = entry?.GroupKey ?? sheetGroup ?? "人物";
        var source = Field(panel, "原文", entry?.Source);
        var target = Field(panel, "译名", entry?.Target);
        var notes = Field(panel, "备注／使用场景", entry?.Note);
        var rendering = FormCombo(panel, "姓名处理", new[] { "采用译名", "保留原名", "音译", "按含义翻译" });
        rendering.SelectedIndex = entry?.Rendering ?? 0;
        var frequency = FormCombo(panel, "短语使用频率", new[] { "自动", "很少", "有时", "经常" });
        frequency.SelectedIndex = Array.IndexOf(new[] { "", "rare", "sometimes", "often" }, entry?.Frequency ?? "") is var pos && pos >= 0 ? pos : 0;
        void SetKind()
        {
            rendering.IsEnabled = BaseKind((string)category.SelectedValue) == "名称";
            frequency.IsEnabled = (string)category.SelectedValue == "固定表达";
        }
        category.SelectionChanged += (_, _) => SetKind();
        SetKind();
        var aliases = Field(panel, "译文中的其他旧译名（每行一个）", string.Join("\n", entry?.Aliases ?? []));
        aliases.AcceptsReturn = true;
        var apply = Check(panel, "同步替换本书此语言的已存译文", true);
        var error = Note("");
        panel.Children.Add(error);
        Ask(entry is null ? "添加词汇条目" : "编辑词汇条目", panel, "保存条目", () =>
        {
            var left = source.Text.Trim();
            var right = target.Text.Trim();
            if (left.Length == 0) { error.Text = UiText.Get("请填写原文。"); return false; }
            var terms = Entries(material).Where(item => item != entry).ToList();
            if (terms.Any(item => item.Source.Equals(left, StringComparison.OrdinalIgnoreCase)))
            { error.Text = UiText.Get("这个原文已有条目，请编辑现有条目。"); return false; }
            var count = new TermIndex([left]).Count(book.Chapters).GetValueOrDefault(left);
            var group = (string)category.SelectedValue;
            var updated = new GlossaryEntry(BaseKind(group), left, right, notes.Text.Trim(), count,
                rendering.IsEnabled ? rendering.SelectedIndex : 0,
                frequency.IsEnabled ? new[] { "", "rare", "sometimes", "often" }[frequency.SelectedIndex] : "",
                Subtype: group, GroupOriginal: material.OriginalGroups?.Contains(group)==true);
            var previousForms = aliases.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).AsEnumerable();
            if (entry?.RenderingText is { Length: > 0 } previous && previous != updated.RenderingText)
                previousForms = previousForms.Append(previous);
            updated = updated with { Reviewed = true, Pinned = true, Aliases = previousForms.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
            terms.Add(updated);
            var old = updated.Aliases!
                .Append(entry?.RenderingText ?? left);
            var revision = apply.IsChecked == true ? BuildRevision(terms, old.Select(previous =>
                new TermChange(entry?.Source ?? left, previous, updated.RenderingText))) : null;
            return SaveTerms(terms, revision: revision);
        });
    }



    private void RemoveTermClick(object sender, RoutedEventArgs e)
    {
        if (MaterialTerms.SelectedItem is not GlossaryEntry entry || book is null) return;
        var accepted = Ask("移除词汇条目", Note(entry.Source), "移除条目");
        if (accepted == true) SaveTerms(Entries(material).Where(item => item != entry));
    }

    private static GlossaryRevision? BuildRevision(IEnumerable<GlossaryEntry> terms, IEnumerable<TermChange> proposals)
    {
        var changes = proposals.Where(c => c.Previous != c.Preferred && c.Preferred.Length > 0 && c.Previous.Length > 0).ToList();
        if (changes.Count == 0) return null;
        var modified = changes.Select(c => c.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        changes.AddRange(terms.Where(t => !modified.Contains(t.Source)).Select(t => new TermChange(t.Source, t.RenderingText, t.RenderingText)));
        return new GlossaryRevision(changes);
    }

    private bool SaveTerms(IEnumerable<GlossaryEntry> entries, string? voice = null, GlossaryRevision? revision = null)
    {
        var terms = entries.ToArray();
        var previous = material;
        if (!PersistMaterial(material with { Terms = terms, Glossary = PromptTerms(terms), Voice = voice ?? Voice.Text }, revision)) return false;
        sheetUndo = revision == null ? (previous,material) : null;
        if (voice is not null) Voice.Text = voice;
        RefreshTerms();
        return true;
    }

    private async void CompactMaterialsClick(object sender, RoutedEventArgs e)
    {
        if (book is null || !SaveBeforeMoving()) return;
        var document = book;
        var previous = material;
        var target = language;
        var terms = Entries(previous);
        CompactMaterialsButton.IsEnabled = false;
        try
        {
            if (terms.Any(e => e.LocallyFolded))
            {
                sheetView=4;
                SaveTerms(terms.Select(e => e.LocallyFolded ? e with { LocallyFolded = false, Archived = false } : e));
                return;
            }
            // Previous versions marked an entire batch as reviewed. Only an explicit local
            // compaction may fold these entries. Never fold an individually pinned edit.
            var keep = await Task.Run(() => GlossarySelection.Choose(terms.Where(e => !e.Archived && !e.Pinned)
                .Select(e => new PreparedEntry(e.Category, e.Source, e.Target, e.Note, e.Frequency, e.Aliases, e.Essential)),
                document.Chapters, CancellationToken.None));
            if (book != document || language != target || !ReferenceEquals(previous, material)) return;
            var next = terms.Select(e => e.Archived || e.Pinned || keep.Contains(e.Source) ? e :
                e with { Archived = true, LocallyFolded = true }).ToArray();
            var folded = next.Count(e => e.LocallyFolded);
            if (folded == 0) { Say("没有需要收起的条目。"); return; }
            if (SaveTerms(next))
            {
                sheetView = 1;
                RefreshTerms();
                Say(UiText.Format("已收起 {0} 条，译文未变。", folded));
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { CompactMaterialsButton.IsEnabled = true; }
    }

    private void ApplyAllMaterialsClick(object sender, RoutedEventArgs e)
    {
        if (book is null || !SaveBeforeMoving()) return;
        var terms = Entries(material).Where(e => !e.Archived && (e.Target.Length > 0 || e.Keep)).ToArray();
        var rules = terms.SelectMany(e => (e.Aliases ?? []).Append(e.Source)
            .Where(previous => e.Reviewed || GlossarySelection.Meaningful(previous))
            .Select(previous => new TermChange(e.Source, previous, e.RenderingText)));
        // Include canonical spellings as identity rules so a shorter or ambiguous alias
        // cannot rewrite a valid translation belonging to another source in the paragraph.
        var revision = new GlossaryRevision(rules.Concat(terms.Select(e =>
            new TermChange(e.Source, e.RenderingText, e.RenderingText))), strict: true);
        if (PersistMaterial(material, revision)) { sheetUndo=null; RefreshTerms(); }
    }

    private async void GenerateMaterialsClick(object sender, RoutedEventArgs e)
    {
        if (book is null || preparingJobs || !SaveBeforeMoving()) return;
        var document = book;
        var target = language;
        SetPreparingJobs(true);
        try
        {
            using var loadingModels = new CancellationTokenSource();
            var panel = new StackPanel();
            panel.Children.Add(Note($"{document.Title} · {LanguageName(target)}"));
            var models = ModelChoice(panel, CaptureCurrent(), CreateDialogModelCatalog(loadingModels.Token));
            var form = PreparationForm(panel, [document], models, manual: true);
            var error = Note("");
            panel.Children.Add(error);
            var wait = activeWork is not null || queuePaused || jobs.Any(IsQueued);
            var accepted = Ask("AI 编写／修订词汇表", panel, wait ? "加入队列" : "编写并保存", () =>
            {
                if (models.Read().Model.Length == 0)
                    error.Text = UiText.Get("请选择可用模型");
                else if (form() is { Kinds: GlossaryKinds.None, AnalyzeStyle: false, SeriesBook: null })
                    error.Text = UiText.Get("请选择要编写或继承的资料。");
                else return true;
                return false;
            });
            loadingModels.Cancel();
            if (accepted != true || await AuthorizeJobRouteAsync(models.Read()) is not { } choice) return;
            var recipe = form();
            if (jobs.Any(job => job.MaterialsOnly && (IsQueued(job) || IsRunning(job)) &&
                job.BookId == document.Id && job.Language.Equals(target, StringComparison.OrdinalIgnoreCase) &&
                job.Choice == choice && job.Recipe == recipe))
            {
                Say("该词汇表任务已在队列中。");
                return;
            }
            SubmitJobs([new VerseJob(Guid.NewGuid().ToString("N"), document.Id, document.Title, target, choice,
                [], [], "等待", 0, DateTimeOffset.Now, "") { Recipe = recipe, MaterialsOnly = true }]);
        }
        catch (Exception ex) { Report(ex); }
        finally { SetPreparingJobs(false); }
    }

    private async Task RunMaterialJobAsync(VerseJob job, BookDocument document, CancellationTokenSource work)
    {
        var key = "job-materials:" + job.Id;

        try
        {
            var checkpoint = store.ReadSetting<PreparationProgress>(key) ?? new();
            var selected = job.Chapters.Length == 0 ? document.Chapters :
                document.Chapters.Where(c => job.Chapters.Contains(c.Id)).ToArray();
            var draft = await PrepareMaterialAsync(document, job.Language, selected, job.Choice,
                job.Recipe ?? new PreparationRecipe(SelectedOnly: false), checkpoint,
                state => store.SaveSetting(key, state), work.Token, job.Throttled, refresh: true);
            work.Token.ThrowIfCancellationRequested();
            CommitPreparedMaterial(document, job.Language, draft, harmonize: false);
            SetJob(job with { State = "完成", Note = "词汇表已保存" });
            TryAction(() => store.DiscardPreparation(job.Id));
            Say("词汇表已保存");
        }
        catch (Verso.Core.Providers.ProviderServiceException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            SetJob(job with { State = "已暂停", Throttled = true, Note = ex.Message });
            Say(ex.Message);
        }

    }

    private static string LimitSample(string value, int limit) =>
        value.Length <= limit ? value : value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];

    private static IReadOnlyList<GlossaryEntry> Entries(BookMaterial value) => value.Terms ?? ParseTerms(value.Glossary);

    private static GlossaryEntry[] ParseTerms(string value)
    {
        return value.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line =>
        {
            var category = TermTypes.FirstOrDefault(type => line.StartsWith($"[{type}]", StringComparison.Ordinal)) ?? "术语";
            if (line.StartsWith($"[{category}]", StringComparison.Ordinal)) line = line[(category.Length + 2)..].Trim();
            var split = line.IndexOfAny(['→', '\t']);
            return new GlossaryEntry(category, split > 0 ? line[..split].Trim() : line,
                split > 0 ? line[(split + 1)..].Trim() : "");
        }).Where(item => item.Source.Length > 0).DistinctBy(item => item.Source, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string PromptTerms(IEnumerable<GlossaryEntry> entries) => string.Join("\n", entries.Where(item => !item.Archived).Select(item =>
        $"{item.Source} → {item.RenderingText}" +
        (item.Category == "名称" && item.Rendering > 0 ? $" [{TranslationPreparation.NamingInstruction(item.Rendering)}]" : "") +
        (item.Category == "短语" && item.Frequency.Length > 0 ? $" [{item.Frequency}]" : "") +
        (item.Note.Length == 0 ? "" : $" ({item.Note})")));

    private sealed record GlossaryEntry(string Category, string Source, string Target, string Note = "",
        int Count = -1, int Rendering = 0, string Frequency = "", bool Reviewed = false, string[]? Aliases = null,
        bool Archived = false, bool Essential = false, bool LocallyFolded = false, bool Pinned = false,
        string? Subtype = null, bool Ignored = false, bool GroupOriginal = false, bool Parked = false)
    {
        public string CountLabel => Count < 0 ? "" : $"× {Count}";
        [System.Text.Json.Serialization.JsonIgnore] public bool Tick {get; set;}
        [System.Text.Json.Serialization.JsonIgnore] public string GroupKey => SheetGroups.Contains(Subtype) ? Subtype! : InferGroup(this);
        [System.Text.Json.Serialization.JsonIgnore] public string GroupLabel => UiText.Get(GroupKey);
        [System.Text.Json.Serialization.JsonIgnore] public string Dot => SheetColors[Array.IndexOf(SheetGroups,GroupKey)];
        [System.Text.Json.Serialization.JsonIgnore] public bool Keep => Rendering == 1 || GroupOriginal;
        [System.Text.Json.Serialization.JsonIgnore] public bool Conflict => !Keep && !Reviewed && Aliases?.Any(a=>a!=Target)==true;
        [System.Text.Json.Serialization.JsonIgnore] public int Bucket => Ignored ? 3 : Archived ? 2 : !Keep && (Target.Length==0 || Conflict) ? 0 : 1;
        [System.Text.Json.Serialization.JsonIgnore] public string ReviewLabel => UiText.Get(Bucket==0 ? Target.Length==0 ? "缺少译名" : "译名冲突" : Bucket==1 && Keep ? "保留原文" : SheetViewsList[Bucket]);
        [System.Text.Json.Serialization.JsonIgnore] public string BadgeColor => Bucket switch {0=>"#FFF1DC",1=>"#E5F2EB",_=>"#EFEDF4"};
        [System.Text.Json.Serialization.JsonIgnore] public string BadgeInk => Bucket switch {0=>"#96551B",1=>"#27644B",_=>"#696279"};
        public string RenderingText => Keep || Target.Length == 0 ? Source : Target;
    }
    private sealed record BookMaterial(string Glossary, string Voice, GlossaryEntry[]? Terms = null,
        int Register = 0, int Naming = 0, bool Enabled = true, int MinimumUses = 1, Dictionary<string,string>? Style = null, int Depth = 2,
        AnalysisCoverage? Coverage = null, string[]? OriginalGroups = null)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string VoiceProfile => string.Join("\n", new[] { Voice }.Concat((Style ?? []).Where(pair => !string.IsNullOrWhiteSpace(pair.Value) && TranslationPreparation.StyleKeys.Contains(pair.Key))
            .Select(pair => $"{UiText.Get(StyleLabels[Array.IndexOf(TranslationPreparation.StyleKeys, pair.Key)])} · {pair.Value}")).Where(v => v.Length > 0));
    }
}
