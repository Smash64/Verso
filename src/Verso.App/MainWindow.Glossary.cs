using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private static readonly string[] SheetViewsList = ["需要确认","已采用","候选池","已忽略","全部词条"];
    private static readonly string[] SheetGroups = ["人物","地名","机构","书刊与作品","专业概念","固定表达","其他名称"];
    private static readonly string[] SheetColors = ["#8B73C0","#529D98","#6388C8","#CB9654","#BD769E","#779C6A","#958E9B"];
    private int sheetView = 4, exampleIndex;
    private string? sheetGroup, sheetEdition;
    private (BookMaterial Before, BookMaterial After)? sheetUndo;
    private bool updatingSheet, narrowSheet, showInspector;
    private GlossaryEntry[] visibleTerms = [];
    private sealed record Occurrence(BookChapter Chapter,BookParagraph Paragraph);
    private Dictionary<string,List<Occurrence>> termContexts = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<GlossaryEntry>? indexedTerms;
    private CancellationTokenSource? indexingTerms;
    private static string BaseKind(string group) => group switch { "专业概念"=>"术语","固定表达"=>"短语",_=>"名称" };
    private static string InferGroup(GlossaryEntry e)
    {
        if (e.Category=="术语") return "专业概念";
        if (e.Category=="短语") return "固定表达";
        var note = e.Note.ToLowerInvariant();
        if (e.Target.StartsWith('《') || Has("书名","专著","期刊","著作","作品名","book title","journal title")) return "书刊与作品";
        if (Has("作家","哲学家","研究者","人物","人名","译者","学者","主人公","protagonist","philosopher","personnage","character")) return "人物";
        if (Has("出版社","大学","学院","机构","医院","university","publisher","institution")) return "机构";
        if (Has("城市","地名","国家","首都","地区","city","country","ville de")) return "地名";
        return "其他名称";
        bool Has(params string[] words) => words.Any(note.Contains);
    }

    private async void ResetSheetEdition()
    {
        var key = book == null ? null : MaterialKey(book,language);
        if (sheetEdition==key) return;
        indexingTerms?.Cancel();
        indexedTerms=null;
        termContexts.Clear();
        sheetEdition=key;
        sheetGroup=null; sheetView=Entries(material).Any(e=>e.LocallyFolded)?1:4; sheetUndo=null;
        TermSearch.Clear(); TermIssue.SelectedIndex=0;
        SheetCover.Source=null;
        showInspector=false;
        var item=libraryItems.FirstOrDefault(i=>i.Id==book?.Id);
        if (item==null) return;
        try { var image=await CoverFor(item); if (sheetEdition==key) SheetCover.Source=image; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
    }

    private async void IndexSheet(IReadOnlyList<GlossaryEntry> terms)
    {
        if (terms.Count==0 && indexedTerms?.Count==0 || ReferenceEquals(terms,indexedTerms)) return;
        indexedTerms=terms;
        indexingTerms?.Cancel();
        termContexts=new(StringComparer.OrdinalIgnoreCase);
        if (book is not {} document || terms.Count==0) return;
        using var cancel=new CancellationTokenSource();
        indexingTerms=cancel;
        try
        {
            var result=await Task.Run(()=>{
                var index=new TermIndex(terms.Select(e=>e.Source));
                var found=new Dictionary<string,List<Occurrence>>(StringComparer.OrdinalIgnoreCase);
                foreach(var chapter in document.Chapters)
                foreach(var paragraph in chapter.Paragraphs)
                {
                    cancel.Token.ThrowIfCancellationRequested();
                    foreach(var name in index.Find(paragraph.Text).Select(v=>v.Term).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if(!found.TryGetValue(name,out var matches)) found[name]=matches=[];
                        matches.Add(new(chapter,paragraph));
                    }
                }
                return found;
            },cancel.Token);
            if(cancel.IsCancellationRequested || !ReferenceEquals(terms,indexedTerms)) return;
            termContexts=result;
            if (TermSort.SelectedIndex==2) RefreshTerms();
            else ShowExample();
        }
        catch(OperationCanceledException) { }
        catch(Exception ex) { Report(ex); }
        finally { if(indexingTerms==cancel) indexingTerms=null; }
    }

    private void UpdateSheetMeta()
    {
        SheetSource.Text=book==null?"":LanguageName(book.SourceLanguage)+"  →";
        SheetMeta.Text=UiText.Format("{0} 个词条", Entries(material).Count)+"  ·  "+UiText.Get(material.Enabled?"已启用词汇表":"词汇表已停用");
        UndoSheet.IsEnabled=ReferenceEquals(sheetUndo?.After,material);
    }

    private void RefreshTerms()
    {
        if(updatingSheet) return;
        updatingSheet=true;
        try
        {
            var all=Entries(material);
            UpdateSheetMeta();
            if (MaterialsPage.IsVisible) IndexSheet(all);
            var folded=all.Count(e=>e.LocallyFolded);
            CompactMaterialsButton.Visibility=VisibleIf(folded>0 || all.Count(e=>!e.Archived&&!e.Pinned)>=36);
            CompactMaterialsButton.Content=folded>0?UiText.Format("恢复 {0} 条",folded):UiText.Get("本地精简");
            ApplyAllMaterialsButton.IsEnabled=book!=null && all.Any(e=>!e.Archived&&(e.Target.Length>0||e.Keep));
            var query=TermSearch.Text.Trim();
            SheetHint.Visibility=VisibleIf(query.Length==0);
            var scope=all.Where(e=>sheetView==4||e.Bucket==sheetView).ToArray();
            SheetViews.Children.Clear(); SheetCategories.Children.Clear();
            var groupCounts=scope.GroupBy(e=>e.GroupKey).ToDictionary(g=>g.Key,g=>g.Count());
            string[] icons=["\uE9CE","\uE73E","\uE8F1","\uE7B3","\uE8A9"];
            for(int i=0;i<SheetViewsList.Length;i++)
            {
                var id=i;
                AddSide(SheetViews,SheetViewsList[i],i==4?all.Count:all.Count(e=>e.Bucket==id),sheetView==i,icons[i],null,
                    ()=>{sheetView=id;sheetGroup=null;TermSearch.Clear();TermIssue.SelectedIndex=0;});
            }
            for(int i=0;i<SheetGroups.Length;i++)
            {
                var group=SheetGroups[i];
                AddSide(SheetCategories,group,groupCounts.GetValueOrDefault(group),sheetGroup==group,
                    "●",SheetColors[i],()=>sheetGroup=sheetGroup==group?null:group);
            }
            var previous=(MaterialTerms.SelectedItem as GlossaryEntry)?.Source;
            bool Match(string s)=>s.Contains(query,StringComparison.CurrentCultureIgnoreCase);
            var rows=scope.Where(e=>(sheetGroup==null||e.GroupKey==sheetGroup) &&
                (query.Length==0 || Match(e.Source)||Match(e.Target)||Match(e.Note)||e.Aliases?.Any(Match)==true) &&
                (TermIssue.SelectedIndex switch {1=>e.Conflict,2=>!e.Keep&&e.Target.Length==0,3=>!e.Reviewed,4=>e.Keep,_=>true}));
            visibleTerms=(TermSort.SelectedIndex switch {
                1=>rows.OrderByDescending(e=>e.Count),
                2=>rows.OrderByDescending(ChapterHits).ThenByDescending(e=>e.Count),
                3=>rows.OrderBy(e=>e.Source,StringComparer.CurrentCultureIgnoreCase),
                _=>rows.OrderBy(e=>e.Bucket).ThenByDescending(e=>e.Count)
            }).ToArray();
            foreach(var entry in all) entry.Tick=false;
            MaterialTerms.ItemsSource=visibleTerms;
            MaterialTerms.SelectedItem=visibleTerms.FirstOrDefault(e=>e.Source==previous)??visibleTerms.FirstOrDefault();
            SheetEmpty.Visibility=VisibleIf(visibleTerms.Length==0);
            SheetTitle.Text=UiText.Get(sheetGroup??SheetViewsList[sheetView])+"   "+visibleTerms.Length;
            SheetFoot.Text=UiText.Format("显示 {0} / {1} 条",visibleTerms.Length,all.Count)+"    ·    / "+UiText.Get("搜索词汇")+"    ↑ ↓";
            KeepCategory.Visibility=VisibleIf(sheetGroup!=null);
            KeepCategory.Content=UiText.Get(material.OriginalGroups?.Contains(sheetGroup!)==true?"恢复整类翻译":"整类保留原文");
            UpdateSheetBatch();
        }
        finally { updatingSheet=false; }
        ShowTerm();
    }

    private void AddSide(StackPanel parent,string label,int count,bool active,string glyph,string? color,Action select)
    {
        var row=new DockPanel();
        var number=new TextBlock {Text=count.ToString(),Style=(Style)FindResource("Caption"),VerticalAlignment=VerticalAlignment.Center};
        DockPanel.SetDock(number,Dock.Right);row.Children.Add(number);
        var symbol=new TextBlock{Text=glyph,Width=22,FontSize=color==null?14:11,VerticalAlignment=VerticalAlignment.Center};
        if(color==null) symbol.FontFamily=new FontFamily("Segoe MDL2 Assets");
        else symbol.Foreground=(Brush)new BrushConverter().ConvertFromString(color)!;
        row.Children.Add(symbol);
        row.Children.Add(new TextBlock{Text=UiText.Get(label),TextTrimming=TextTrimming.CharacterEllipsis,TextWrapping=TextWrapping.NoWrap});
        var button=new RadioButton{Style=(Style)FindResource("Navigation"),Content=row,IsChecked=active,
            ToolTip=UiText.Get(label),Padding=new Thickness(7,8,7,8),Margin=new Thickness(0,1,0,1)};
        button.Click+=(_,_)=>{
            select();
            if(MaterialsPage.ActualWidth<1030) ToggleSide(this,new RoutedEventArgs());
            RefreshTerms();
            if(MaterialTerms.SelectedItem!=null) MaterialTerms.ScrollIntoView(MaterialTerms.SelectedItem);
        };
        parent.Children.Add(button);
    }

    private int ChapterHits(GlossaryEntry e)=>termContexts.TryGetValue(e.Source,out var hits)?hits.Select(h=>h.Chapter.Id).Distinct().Count():0;
    private void SheetSelected(object sender,SelectionChangedEventArgs args)
    {
        if(updatingSheet)return;
        ShowTerm();
    }
    private void ShowTerm()
    {
        var x=MaterialTerms.SelectedItem as GlossaryEntry;
        SheetInspector.Visibility=SheetCommit.Visibility=VisibleIf(x!=null);
        var index=MaterialTerms.SelectedIndex;
        SheetPrev.IsEnabled=index>0; SheetNext.IsEnabled=index>=0&&index+1<visibleTerms.Length;
        SheetPosition.Text=$"{index+1} / {visibleTerms.Length}";
        SheetChoices.Children.Clear();
        if(x==null)return;
        SheetScroll.ScrollToHome(); exampleIndex=0;
        SheetWord.Text=x.Source;SheetNote.Text=x.Note;
        SheetTarget.Text=x.RenderingText;
        SheetTarget.IsReadOnly=x.GroupOriginal;
        AdoptOne.Content=UiText.Get(x.GroupOriginal?"恢复整类翻译":x.Bucket==1?"保存译名":"采用并继续");
        IgnoreOne.Content=UiText.Get(x.Ignored?"恢复":"忽略");
        foreach(var name in (x.GroupOriginal?new[]{x.Source}:new[]{x.RenderingText}.Concat(x.Aliases??[])).Where(v=>v.Length>0).Distinct())
        {
            var choice=new RadioButton {Content=new TextBlock{Text=name,TextWrapping=TextWrapping.Wrap},
                IsChecked=name==x.RenderingText,Margin=new Thickness(9,7,9,7)};
            choice.Checked+=(_,_)=>SheetTarget.Text=name;
            choice.Click+=(_,_)=>SheetTarget.Text=name;
            var option=new Border{Child=choice,CornerRadius=new CornerRadius(8),Margin=new Thickness(0,2,0,2)};
            option.SetResourceReference(Border.BackgroundProperty,"Page");
            SheetChoices.Children.Add(option);
        }
        ShowExample();
    }

    private void ShowExample()
    {
        if(MaterialTerms.SelectedItem is not GlossaryEntry entry)return;
        var hits=termContexts.GetValueOrDefault(entry.Source)??[];
        SheetInfo.Text=entry.GroupLabel+"  ·  "+UiText.Format("出现 {0} 次 · 分布于 {1} 章",entry.Count,ChapterHits(entry));
        exampleIndex=Math.Clamp(exampleIndex,0,Math.Max(0,hits.Count-1));
        ExamplePrev.IsEnabled=exampleIndex>0; ExampleNext.IsEnabled=exampleIndex+1<hits.Count;
        SheetExampleTitle.Text=UiText.Get("书中语境")+(hits.Count==0?"":$"   {exampleIndex+1}/{hits.Count}");
        SheetOriginal.Inlines.Clear(); SheetTranslation.Inlines.Clear();
        if(hits.Count==0){SheetChapter.Text=UiText.Get("暂无匹配段落");return;}
        var item=hits[exampleIndex];var p=item.Paragraph;
        SheetChapter.Text=item.Chapter.Title;
        HighlightExample(SheetOriginal,p.Text,[entry.Source]);
        HighlightExample(SheetTranslation,edition.TryGetValue(p.Id,out var draft)?p.DisplayDraft(draft):UiText.Get("未翻译"),
            [entry.RenderingText,..entry.Aliases??[],entry.Source]);
    }

    private static void HighlightExample(TextBlock block,string text,string[] words)
    {
        var hit=new TermIndex(words).Find(text).OrderBy(x=>x.Start).ThenByDescending(x=>x.Term.Length).FirstOrDefault();
        if(hit.Term==null){block.Text=LimitSample(text,340);return;}
        int left=Math.Max(0,hit.Start-95),end=hit.Start+hit.Term.Length;
        if(char.IsLowSurrogate(text[left]))left--;
        block.Inlines.Add((left>0?"…":"")+text[left..hit.Start]);
        var word=new System.Windows.Documents.Run(text[hit.Start..end]){FontWeight=FontWeights.SemiBold};
        word.SetResourceReference(System.Windows.Documents.TextElement.BackgroundProperty,"Selection");
        block.Inlines.Add(word);
        block.Inlines.Add(LimitSample(text[end..],175)+(text.Length-end>175?"…":""));
    }

    private void StepExample(object sender,RoutedEventArgs args){exampleIndex+=sender==ExamplePrev?-1:1;ShowExample();}
    private void StepSheet(object sender,RoutedEventArgs args)=>MoveSheet(sender==SheetPrev?-1:1);
    private void MoveSheet(int delta)
    {
        if(visibleTerms.Length==0)return;
        MaterialTerms.SelectedIndex=Math.Clamp(MaterialTerms.SelectedIndex+delta,0,visibleTerms.Length-1);
        MaterialTerms.ScrollIntoView(MaterialTerms.SelectedItem);
    }

    private void ToggleRules(object sender,RoutedEventArgs args)=>SheetRules.Visibility=VisibleIf(SheetRules.Visibility!=Visibility.Visible);
    private void SheetTick(object sender,RoutedEventArgs args)
    {
        if(sender is CheckBox { DataContext:GlossaryEntry x } check)x.Tick=check.IsChecked==true;
        UpdateSheetBatch();
    }
    private void SelectSheetClick(object sender,RoutedEventArgs args)
    {
        foreach(var x in visibleTerms)x.Tick=SelectSheet.IsChecked==true;
        MaterialTerms.Items.Refresh();UpdateSheetBatch();
    }
    private void UpdateSheetBatch()
    {
        int n=visibleTerms.Count(e=>e.Tick);
        SheetBatch.Visibility=VisibleIf(n>0);
        SheetChosen.Text=UiText.Format("已选 {0} 条",n);
        SelectSheet.IsChecked=n==0?false:n==visibleTerms.Length?true:null;
    }
    private void AcceptMany(object sender,RoutedEventArgs args)=>SetDisposition(true,1);
    private void ParkMany(object sender,RoutedEventArgs args)=>SetDisposition(true,2);
    private void IgnoreMany(object sender,RoutedEventArgs args)=>SetDisposition(true,3);
    private void DeleteSheetSelectionClick(object sender, RoutedEventArgs args)
    {
        if (book == null || !SaveBeforeMoving()) return;
        var before = material;
        var selected = visibleTerms.Where(e => e.Tick).Select(e => e.Source).ToHashSet();
        if (selected.Count == 0) return;
        var summary = UiText.Format("已选 {0} 条", selected.Count) + "\n" +
            string.Join("\n", selected.Take(5)) + (selected.Count > 5 ? "\n…" : "");
        if (Ask("移除所选条目", Note(summary), "移除条目") == true && ReferenceEquals(before, material))
            SaveTerms(Entries(before).Where(e => !selected.Contains(e.Source)));
    }
    private void ParkOne(object sender,RoutedEventArgs args)=>SetDisposition(false,2);
    private void IgnoreSheet(object sender,RoutedEventArgs args)=>SetDisposition(false,MaterialTerms.SelectedItem is GlossaryEntry {Ignored:true}?2:3);
    private void SetDisposition(bool many,int state)
    {
        if(book==null||!SaveBeforeMoving())return;
        var chosen=visibleTerms.Where(e=>(many?e.Tick:ReferenceEquals(e,MaterialTerms.SelectedItem)) &&
            (state!=1 || e.Keep || e.Target.Length>0)).Select(e=>e.Source).ToHashSet();
        if(chosen.Count==0){Say("请先填写译名。");return;}
        SaveTerms(Entries(material).Select(e=>!chosen.Contains(e.Source)?e:e with {
            Archived=state!=1,Ignored=state==3,Parked=state==2,LocallyFolded=false,
            Reviewed=state==1||e.Reviewed,Pinned=state==1||e.Pinned
        }));
    }

    private void AdoptSheet(object sender,RoutedEventArgs args)
    {
        if(MaterialTerms.SelectedItem is not GlossaryEntry e||book==null||!SaveBeforeMoving())return;
        if(e.GroupOriginal){ChangeGroup(e.GroupKey);return;}
        string value=SheetTarget.Text.Trim();
        if(value.Length==0){Say("请先填写译名。");return;}
        var old=(e.Aliases??[]).Append(e.RenderingText).Append(e.Source).Where(s=>s!=value&&s.Length>0).Distinct().ToArray();
        var next=e with {Target=value,Aliases=old.Where(v=>v!=e.Source).ToArray(),Reviewed=true,Pinned=true,
            Archived=false,Ignored=false,Parked=false,LocallyFolded=false,Rendering=value==e.Source?1:e.Rendering==1?0:e.Rendering};
        var entries=Entries(material).Select(t=>t==e?next:t).ToArray();
        var change=BuildRevision(entries,old.Select(o=>new TermChange(e.Source,o,value)));
        var following=visibleTerms.ElementAtOrDefault(MaterialTerms.SelectedIndex+1)?.Source;
        if(change!=null && !PreviewTerm(change,out change))return;
        if(SaveTerms(entries,revision:change) && following!=null && e.Bucket!=1 &&
            visibleTerms.FirstOrDefault(t=>t.Source==following) is {} row)
        { MaterialTerms.SelectedItem=row;MaterialTerms.ScrollIntoView(row); }
    }

    private bool PreviewTerm(GlossaryRevision candidate,out GlossaryRevision? result)
    {
        result=null;
        if(book==null)return false;
        var examples=new StackPanel();
        var checks=new Dictionary<string,CheckBox>();
        foreach(var p in book.Chapters.SelectMany(ch=>ch.Paragraphs))
        {
            if(!edition.TryGetValue(p.Id,out var saved)||candidate.Apply(p,saved) is not {} update)continue;
            var draft=p.DisplayDraft(saved);
            var revised=p.DisplayDraft(update);
            int at=0;
            while(at<Math.Min(draft.Length,revised.Length)&&draft[at]==revised[at])at++;
            var start=Math.Max(0,at-40);
            if(start>0&&char.IsLowSurrogate(draft[start]))start--;
            var check=Check(examples,"",true);
            check.Content=new TextBlock { Text=LimitSample(draft[start..],150)+"  →  "+LimitSample(revised[start..],150),
                TextWrapping=TextWrapping.Wrap,MaxWidth=455 };
            checks[p.Id]=check;
        }
        if(checks.Count==0)return true;
        examples.Children.Insert(0,Note("只同步勾选的段落。全部取消勾选可仅保存词表。"));
        if(Ask("预览译文同步",examples,"保存译名")!=true)return false;
        var ids=checks.Where(c=>c.Value.IsChecked==true).Select(c=>c.Key).ToHashSet();
        if(ids.Count>0)result=candidate.RestrictTo(ids);
        return true;
    }

    private void KeepCategoryClick(object sender,RoutedEventArgs args){if(sheetGroup!=null)ChangeGroup(sheetGroup);}
    private void ChangeGroup(string group)
    {
        if(book==null||!SaveBeforeMoving())return;
        var groups=(material.OriginalGroups??[]).ToHashSet();
        bool restore=groups.Remove(group);
        if(!restore)groups.Add(group);
        var terms=Entries(material).ToArray();
        var selected=terms.Where(e=>e.GroupKey==group&&!e.Ignored).ToArray();
        var panel=new StackPanel();
        panel.Children.Add(Note(UiText.Format("「{0}」共 {1} 条，包含筛选之外的词条。保留之前的译名，可随时恢复。",UiText.Get(group),selected.Length)));
        var sync=Check(panel,"同步替换本书此语言的已存译文",false);
        var label=restore?"恢复整类翻译":"整类保留原文";
        if(Ask(label,panel,label)!=true)return;
        var updated=terms.Select(e=>e.GroupKey!=group?e:e with {GroupOriginal=!restore}).ToArray();
        var changes=selected.Where(e=>!e.Archived && e.Rendering!=1 && e.Target.Length>0).SelectMany(e=>
            restore?new[]{new TermChange(e.Source,e.Source,e.Target)}:
            (e.Aliases??[]).Append(e.Target).Select(old=>new TermChange(e.Source,old,e.Source)));
        var revision=sync.IsChecked==true?new GlossaryRevision(changes.Concat(updated.Where(e=>!e.Archived)
            .Select(e=>new TermChange(e.Source,e.RenderingText,e.RenderingText))),true):null;
        var prior=material;
        if(PersistMaterial(material with {Terms=updated,OriginalGroups=groups.ToArray(),Glossary=PromptTerms(updated)},revision))
        {
            sheetUndo=revision==null?(prior,material):null;
            RefreshTerms();
        }
    }
    private void UndoSheetClick(object sender,RoutedEventArgs args)
    {
        if(sheetUndo is not {} undo||!ReferenceEquals(undo.After,material))return;
        if(PersistMaterial(undo.Before)){sheetUndo=null;LoadMaterials(undo.Before);}
    }
    private void ExportSheetClick(object sender,RoutedEventArgs args)
    {
        if(book==null || !SaveBeforeMoving())return;
        var picker=new Microsoft.Win32.SaveFileDialog{FileName="Verso-Glossary-"+language+".json",Filter="JSON|*.json"};
        if(picker.ShowDialog(this)!=true)return;
        TryAction(()=>File.WriteAllText(picker.FileName,JsonSerializer.Serialize(new {book.Title,language,material},
            new JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping})));
    }

    private void GlossaryKey(object sender,KeyEventArgs args)
    {
        if(SheetBody.Visibility!=Visibility.Visible||args.OriginalSource is ComboBox)return;
        if(args.Key==Key.Escape){TermSearch.Clear();HideSheetDetail(sender,args);MaterialTerms.Focus();}
        else if(args.OriginalSource is TextBox)return;
        else if(args.Key==Key.OemQuestion)TermSearch.Focus();
        else if(args.Key==Key.Up||args.Key==Key.Down)MoveSheet(args.Key==Key.Up?-1:1);
        else return;
        args.Handled=true;
    }
    private void GlossarySize(object sender,SizeChangedEventArgs args)
    {
        var width=args.NewSize.Width;
        narrowSheet=width<780;
        SheetSpine.Visibility=VisibleIf(width>=830);
        DockPanel.SetDock(SheetActions,width<850?Dock.Bottom:Dock.Right);
        SideToggle.Visibility=VisibleIf(width<1030);
        SheetSideWidth.Width=new GridLength(width<1030?0:width<1250?160:185);
        StyleFields.Columns=width<770?1:2;
        SheetSide.Visibility=VisibleIf(width>=1030);
        CloseSheetDetail.Visibility=VisibleIf(narrowSheet);
        ArrangeInspector();
    }
    private void ArrangeInspector()
    {
        SheetDetailWidth.Width=narrowSheet?new GridLength(0):new GridLength(38,GridUnitType.Star);
        Grid.SetColumn(SheetDetail,narrowSheet?1:2);
        SheetDetail.Visibility=VisibleIf(!narrowSheet||showInspector);
    }
    private void OpenSheetDetail(object sender,MouseButtonEventArgs args)
    {
        if(narrowSheet && args.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(MaterialTerms,d) is ListBoxItem &&
            args.GetPosition(MaterialTerms).X>36)
        { showInspector=true;ArrangeInspector(); }
    }
    private void HideSheetDetail(object sender,RoutedEventArgs args){showInspector=false;ArrangeInspector();}
    private void ToggleSide(object sender,RoutedEventArgs args)
    {
        bool show=SheetSide.Visibility!=Visibility.Visible;
        SheetSide.Visibility=VisibleIf(show);
        SheetSideWidth.Width=new GridLength(show?158:0);
    }
}
