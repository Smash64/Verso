using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.Mac;

sealed partial class Workspace : Window
{
    static readonly IBrush Purple = Brush.Parse("#6946A4"), Paper = Brush.Parse("#F6F4FB"),
        Ink = Brush.Parse("#28233E"), Hairline = Brush.Parse("#E1DBEC");
    readonly LocalStore store;
    readonly string root;
    readonly ContentControl screen = new(){ HorizontalContentAlignment=HorizontalAlignment.Stretch, VerticalContentAlignment=VerticalAlignment.Stretch };
    readonly TextBlock status = Label("就绪");
    readonly StackPanel nav = Row();
    readonly Border top;
    BookDocument? book;
    int chapter, tab, filter;
    string? anchor;
    double font;
    string lang = "zh-Hans";
    Action? save;
    static readonly string[] languages = ["zh-Hans","zh-Hant","en","fr","de","it","ja","es","pt","ru","ko","ar","nl","pl","tr","sv"];
    static readonly string[] names = ["简体中文","繁體中文","English","Français","Deutsch","Italiano","日本語","Español","Português","Русский","한국어","العربية","Nederlands","Polski","Türkçe","Svenska"];

    static TextBlock Label(string text, double size=14, bool bold=false) => new()
    {
        Text=text, FontSize=size, Foreground=Ink, FontWeight=bold ? FontWeight.SemiBold : FontWeight.Normal,
        VerticalAlignment=VerticalAlignment.Center, TextWrapping=TextWrapping.Wrap
    };
    static StackPanel Row(params Control[] controls)
    {
        var row=new StackPanel{Orientation=Orientation.Horizontal, Spacing=8};
        foreach(var c in controls) row.Children.Add(c);
        return row;
    }
    static StackPanel Column(params Control[] controls)
    {
        var col=Row(controls); col.Orientation=Orientation.Vertical; col.Spacing=12; return col;
    }
    static Grid Split(string widths, params Control[] controls)
    {
        var grid=new Grid{ColumnDefinitions=new ColumnDefinitions(widths)};
        for(int i=0;i<controls.Length;i++){Grid.SetColumn(controls[i],i);grid.Children.Add(controls[i]);}
        return grid;
    }
    static DockPanel Below(Control head, Control body)
    {
        DockPanel.SetDock(head,Dock.Top);
        return new DockPanel{Children={head,body}};
    }
    static Border Card(Control body, int pad=16) => new(){Child=body, Background=Brushes.White,
        BorderBrush=Hairline,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(12),Padding=new Thickness(pad)};
    static TextBox Field(string value="",string hint="") => new(){Text=value,Watermark=hint,CornerRadius=new CornerRadius(7)};
    static ComboBox Select(IEnumerable<string> choices, int index, Action<int> change)
    {
        var box=new ComboBox {ItemsSource=choices.ToArray(),SelectedIndex=index,MinWidth=134,CornerRadius=new CornerRadius(7)};
        box.SelectionChanged+=(_,_)=> {if(box.SelectedIndex>=0) change(box.SelectedIndex);};
        return box;
    }
    Button Button(string caption,Action click,bool primary=false)
    {
        var button=new Button{Content=caption, Padding=new Thickness(13,7),CornerRadius=new CornerRadius(8),
            VerticalAlignment=VerticalAlignment.Center,Background=primary?Purple:Brushes.White,
            Foreground=primary?Brushes.White:Ink,BorderBrush=primary?Purple:Hairline,BorderThickness=new Thickness(1)};
        button.Click+=(_,_)=>Safe(click);
        return button;
    }
    void Say(string message){status.Text=message; ToolTip.SetTip(status,message);}
    void Safe(Action work){try{work();}catch(Exception e){Say(e.Message);}}
    async void Run(Func<Task> work){try{await work();}catch(Exception e){Say(e.Message);}}

    public Workspace(string root)
    {
        this.root=root;
        store=new LocalStore(root);
        config=store.ReadSetting<Config>("mac-service")??new();
        font=Math.Clamp(store.ReadSetting<double?>("mac-font")??18,12,36);
        Title="Verso · 译书工作台";
        Width=1220; Height=800; MinWidth=980; MinHeight=620; Background=Paper;
        var footer=new Border{Child=status,Padding=new Thickness(24,9),Background=Brushes.White};
        status.MaxLines=1; status.TextTrimming=TextTrimming.CharacterEllipsis;
        top=new Border{Child=nav,Padding=new Thickness(24,13),Background=Brushes.White};
        DockPanel.SetDock(top,Dock.Top);DockPanel.SetDock(footer,Dock.Bottom);
        screen.Margin=new Thickness(22,15);
        Content=new DockPanel{Children={top,footer,screen}};
        KeyDown+=(_,e)=>Safe(()=>{
            if(e.Key==Key.S && (e.KeyModifiers & (KeyModifiers.Meta|KeyModifiers.Control))!=0){save?.Invoke(); e.Handled=true;}
            if(e.Key==Key.F11 || (e.Key==Key.Escape && !top.IsVisible)) Full();
        });
        Closing+=(_,e)=>{try{save?.Invoke(); cancel?.Cancel();}catch(Exception ex){Say(ex.Message);e.Cancel=true;}};
        ShowTab(0);
        RestoreJobs();
    }
    WindowState previous;
    void Full()
    {
        if(top.IsVisible){previous=WindowState;WindowState=WindowState.FullScreen;top.IsVisible=false;}
        else {WindowState=previous;top.IsVisible=true;}
    }
    void ShowTab(int index)
    {
        save?.Invoke();save=null;
        if(book==null && index is 1 or 2){Say("请先在书库打开一本书");index=0;}
        tab=index;
        nav.Children.Clear();
        var logo=Label("Verso   ",25,true);logo.FontFamily=new FontFamily("Times New Roman");nav.Children.Add(logo);
        string[] pages=["书库","工作台","词汇表","任务","设置"];
        for(var i=0;i<pages.Length;i++){int n=i;nav.Children.Add(Button(pages[n],()=>ShowTab(n),n==tab));}
        screen.Content=tab switch{1=>Reader(),2=>Materials(),3=>Tasks(),4=>Settings(),_=>Library()};
    }
    void Open(BookDocument value)
    {
        save?.Invoke();save=null;
        book=value;chapter=Math.Clamp(store.ReadSetting<int>("chapter:"+value.Id),0,Math.Max(0,value.Chapters.Count-1));filter=0;
        lang=store.ReadSetting<string>("target:"+value.Id)??value.ImportedTranslationLanguage??store.ListEditions(value.Id).FirstOrDefault()??"zh-Hans";
        ShowTab(1);
    }
    Control Library()
    {
        var search=Field("","搜索书名或作者"); search.Width=270;
        var list=new ListBox{Background=Brushes.Transparent,SelectionMode=SelectionMode.Multiple|SelectionMode.Toggle};
        list.ItemTemplate=new FuncDataTemplate<BookSummary>((b,_)=>Card(Split("*,Auto",
            Column(Label(b.Title,19,true),Label(b.Author+"   ·   "+b.SourceLanguage)),Button("打开工作台",()=>Open(store.OpenBook(b.Id)),true))));
        list.DoubleTapped+=(_,_)=>Safe(()=>{if(list.SelectedItem is BookSummary b) Open(store.OpenBook(b.Id));});
        var books=store.ListBooks();
        void Refresh()=>list.ItemsSource=books.Where(b=>(b.Title+" "+b.Author).Contains(search.Text??"",StringComparison.OrdinalIgnoreCase)).ToArray();
        search.TextChanged+=(_,_)=>Refresh(); Refresh();
        var to=Select(names,0,_=>{});
        var selected=Label("点击书目可多选");
        BookSummary[] Selection()=>list.SelectedItems?.OfType<BookSummary>().ToArray()??[];
        list.SelectionChanged+=(_,_)=>selected.Text=$"已选 {Selection().Length} 本";
        void Translate()
        {
            if(string.IsNullOrEmpty(config.Model)){ShowTab(4);Say("请先设置翻译模型");return;}
            var items=Selection();
            if(items.Length==0){Say("请先选择要翻译的书");return;}
            foreach(var item in items)Enqueue(new(item.Id,item.Title,languages[to.SelectedIndex],"全书",-1,null,config));
            ShowTab(3);
        }
        async Task Remove()
        {
            var ids=Selection().Select(x=>x.Id).ToHashSet();
            if(ids.Count==0)return;
            var dialog=new Window{Title="从书库删除",Width=430,Height=175,WindowStartupLocation=WindowStartupLocation.CenterOwner};
            dialog.Content=Card(Column(Label($"删除 {ids.Count} 本书的本地副本和译文？原始 EPUB 将保留。",16),
                Row(Button("取消",()=>dialog.Close(false)),Button("删除",()=>dialog.Close(true),true))));
            if(!await dialog.ShowDialog<bool>(this))return;
            if(running!=null&&ids.Contains(running.BookId)){Say("请先暂停这些书的任务");return;}
            store.DeleteLibraryBooks(ids); jobs.RemoveAll(j=>ids.Contains(j.BookId));Persist();
            if(book!=null&&ids.Contains(book.Id))book=null;
            ShowTab(0);
        }
        var actions=Row(selected,to,Button("翻译",Translate,true),Button("删除",()=>Run(Remove)));
        return Below(Column(Split("*,Auto",Label("书库  ·  "+books.Count,22,true),Button("＋ 导入 EPUB",()=>Run(Import),true)),
            Split("Auto,*,Auto",search,new Border(),actions),new Separator()),
            books.Count==0?Card(Label("导入一本 EPUB，开始翻译与对照阅读。",18)):list);
    }
    async Task Import()
    {
        var paths=await StorageProvider.OpenFilePickerAsync(new(){AllowMultiple=true,FileTypeFilter=[new("EPUB"){Patterns=["*.epub"],AppleUniformTypeIdentifiers=["org.idpf.epub-container"]}]});
        var errors=new List<string>(); BookDocument? added=null;
        foreach(var file in paths)
        {
            try{var path=file.TryGetLocalPath()??throw new IOException("请先下载到本机"); added=await Task.Run(()=>store.ImportBook(path));}
            catch(Exception e){errors.Add(file.Name+" · "+e.Message);}
        }
        if(tab==0){if(paths.Count==1 && added!=null)Open(added);else ShowTab(0);}
        if(paths.Count>0)Say($"已导入 {paths.Count-errors.Count} 本   "+string.Join("  ",errors));
    }
    Control Target(BookDocument b)
    {
        var ids=languages.Concat(store.ListEditions(b.Id)).Append(lang).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return Select(ids.Select((s,i)=>i<names.Length?names[i]:s),Array.FindIndex(ids,x=>x.Equals(lang,StringComparison.OrdinalIgnoreCase)),i=>Safe(()=>{
            save?.Invoke(); save=null; lang=ids[i];store.SaveSetting("target:"+b.Id,lang);ShowTab(tab);
        }));
    }

    Control Reader()
    {
        var b=book!;var target=lang;
        var data=store.ReadEdition(b.Id,target);
        var notes=store.FocusNotes(b.Id,target);
        bool Match(BookParagraph p)=>filter==0 || (filter==5?data.GetValueOrDefault(p.Id)?.Reviewed==true:
            FocusFacts.Get(p,data.GetValueOrDefault(p.Id),notes.GetValueOrDefault(p.Id)??new(),b.SourceLanguage,target).Matches(filter));
        var indices=Enumerable.Range(0,b.Chapters.Count).Where(i=>b.Chapters[i].Paragraphs.Any(Match)).ToArray();
        if(!indices.Contains(chapter)&&indices.Length>0)chapter=indices[0];
        var title=Label(b.Title,20,true);title.MaxLines=1;title.TextTrimming=TextTrimming.CharacterEllipsis;
        void Zoom(int delta){font=Math.Clamp(font+delta,12,36);store.SaveSetting("mac-font",font);ShowTab(1);}
        var bar=Column(Split("*,Auto",title,Row(Button("全屏 / 返回",Full),Button("导出 EPUB…",()=>Run(Export),true))),
            Row(Target(b),Select(["全部段落","未翻译","与原文相同","疑似异常","待审校","已审校"],filter,i=>Safe(()=>{filter=i;ShowTab(1);})),
                Button("翻译本章",()=>Queue("章节",chapter),true),Button("翻译全书",()=>Queue("全书")),Button("A−",()=>Zoom(-1)),Button("A＋",()=>Zoom(1)),
                Button("刷新",()=>ShowTab(1))));
        bar.Margin=new Thickness(0,0,0,12);
        if(indices.Length==0)return Below(bar,Card(Label("当前筛选下没有段落")));
        var sidebar=new ListBox{ItemsSource=indices.Select(i=>$"{i+1:D2}   {b.Chapters[i].Title}   ·   {b.Chapters[i].Paragraphs.Count(p=>data.ContainsKey(p.Id))}/{b.Chapters[i].Paragraphs.Count}").ToArray(),SelectedIndex=Array.IndexOf(indices,chapter)};
        sidebar.SelectionChanged+=(_,_)=>Safe(()=>{
            if(sidebar.SelectedIndex<0)return;
            chapter=indices[sidebar.SelectedIndex];store.SaveSetting("chapter:"+b.Id,chapter); ShowTab(1);
        });
        var list=new ListBox{ItemsSource=b.Chapters[chapter].Paragraphs.Where(Match).ToArray(),Background=Brushes.White};
        list.ItemTemplate=new FuncDataTemplate<BookParagraph>((p,_)=>Paragraph(b,target,p,data.GetValueOrDefault(p.Id),notes.GetValueOrDefault(p.Id)??new()));
        if(anchor!=null)
        {
            var index=b.Chapters[chapter].Paragraphs.ToList().FindIndex(x=>x.Id==anchor);
            anchor=null;
            if(index>=0)Dispatcher.UIThread.Post(()=>list.ScrollIntoView(index),DispatcherPriority.Loaded);
        }
        var header=Split("*,*",Label("原文  ·  "+b.SourceLanguage,16,true),Label("译文  ·  "+target,16,true));
        header.Margin=new Thickness(14,4,8,10);
        var chapters=Below(Split("*,Auto",Label("章节",17,true),Button("书签",()=>Run(()=>Bookmarks(b,target,data)))),sidebar);
        return Below(bar,Split("208,10,*",Card(chapters,9),new GridSplitter{Width=4,Background=Brushes.Transparent},Card(Below(header,list),10)));
    }

    Control Paragraph(BookDocument b,string target,BookParagraph p,SavedParagraph? draft,FocusNote note)
    {
        var original=Label(p.Text,font);original.VerticalAlignment=VerticalAlignment.Top;
        original.Margin=new Thickness(0,0,16,0);
        var edit=Field(draft==null?"":p.DisplayDraft(draft),"输入译文…");
        edit.FontSize=font;edit.TextWrapping=TextWrapping.Wrap;edit.AcceptsReturn=true;
        edit.BorderThickness=new Thickness(0);edit.Padding=new Thickness(2);
        var state=Label("",12);
        void Update()
        {
            var facts=FocusFacts.Get(p,draft,note,b.SourceLanguage,target);
            state.Text=facts.Issue??(facts.Missing?"未翻译":draft?.Reviewed==true?"✓ 已审校":"已翻译");
        }
        Update();
        var baseline=edit.Text;
        void Commit()
        {
            if(edit.Text==baseline)return;
            var expected=LocalStore.FocusVersion(draft,note)??"";
            store.FocusChange(b.Id,target,[new(p,FocusAction.Edit,edit.Text,Expected:expected)]);
            var snapshot=store.FocusRead(b.Id,target,p.Id);
            draft=snapshot.Current;note=snapshot.Note;baseline=edit.Text;Update();Say("已保存");
        }
        void Change(FocusAction action,string? text=null)
        {
            Commit();
            store.FocusChange(b.Id,target,[new(p,action,text,Expected:LocalStore.FocusVersion(draft,note)??"")]);
            anchor=p.Id;ShowTab(1); Say("已保存");
        }
        edit.GotFocus+=(_,_)=>save=Commit;
        edit.LostFocus+=(_,_)=>Safe(()=>{Commit();if(save==Commit)save=null;});
        var actions=new WrapPanel();
        actions.Children.Add(Button("保留原文",()=>Change(FocusAction.Keep)));
        actions.Children.Add(Button("重译",()=>Queue("段落",chapter,p.Id)));
        actions.Children.Add(Button("审校",()=>Change(FocusAction.Review)));
        var history=Button("历史",()=>{
            var items=store.ReadHistory(b.Id,target,p.Id).Select(p.DisplayDraft).ToArray();
            if(items.Length==0){Say("本段暂无历史版本");return;}
            var menu=new ContextMenu{ItemsSource=items.Select(t=>{
                var item=new MenuItem{Header=t.Length>56?t[..56]+"…":t};
                item.Click+=(_,_)=>Safe(()=>Change(FocusAction.Edit,t));return item;
            }).ToArray()};
            menu.Open(edit);
        });
        actions.Children.Add(history);
        var content=Column(edit,state,actions);content.Spacing=4;
        var row=Split("*,*",original,content);
        actions.Opacity=0;
        void Reveal()=>actions.Opacity=row.IsPointerOver||row.IsKeyboardFocusWithin?1:0;
        row.PointerEntered+=(_,_)=>Reveal();row.PointerExited+=(_,_)=>Reveal();
        row.GotFocus+=(_,_)=>Reveal();row.LostFocus+=(_,_)=>Dispatcher.UIThread.Post(Reveal);
        if(note.Candidate is {} c)
        {
            foreach(var value in new[]{c.Text}.Concat(c.Alternatives??[]).Where(v=>!string.IsNullOrWhiteSpace(v)).Distinct())
            {
                var runs=p.TryStructuredDraft(value);
                var candidate=runs==null?value:BookParagraph.DraftText(runs);
                content.Children.Add(Label(candidate,font));
                content.Children.Add(Button("采用候选",()=>{
                    Commit();
                    store.FocusChange(b.Id,target,[new(p,FocusAction.Adopt,candidate,Runs:runs,Expected:LocalStore.FocusVersion(draft,note)??"")]);
                    anchor=p.Id;ShowTab(1);Say("已采用候选译文");
                },true));
            }
            content.Children.Add(Button("忽略",()=>Change(FocusAction.Discard)));
        }
        return row;
    }
    async Task Export()
    {
        save?.Invoke();
        var b=book!;var target=lang;
        var source=new CheckBox{Content="原文",IsChecked=true};
        var translation=new CheckBox{Content="译文",IsChecked=true};
        var terms=new CheckBox{Content="词汇对照表"};
        var voice=new CheckBox{Content="文风"};
        var larger=new CheckBox{Content="主文字体偏大"};
        var first=new CheckBox{Content="译文优先"};
        var dialog=new Window{Title="导出 EPUB",Width=450,Height=240,CanResize=false,Background=Paper,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var ok=Button("选择保存位置",()=>dialog.Close(true),true);
        dialog.Content=Card(Column(Label(b.Title,16,true),Row(source,translation,terms,voice),Row(first,larger),ok),22);
        if(!await dialog.ShowDialog<bool>(this))return;
        EpubParts parts=0;
        if(source.IsChecked==true)parts|=EpubParts.Source;
        if(translation.IsChecked==true)parts|=EpubParts.Translation;
        if(terms.IsChecked==true)parts|=EpubParts.Glossary;
        if(voice.IsChecked==true)parts|=EpubParts.Style;
        if(parts==0)throw new InvalidOperationException("请至少选择一种导出内容");
        var options=new EpubExportOptions(OriginalFirst:first.IsChecked!=true,Contents:parts,LargerPrimary:larger.IsChecked==true);
        var file=await StorageProvider.SaveFilePickerAsync(new(){SuggestedFileName=EpubService.SuggestedFileName(b,target,options),DefaultExtension="epub"});
        if(file?.TryGetLocalPath() is not string destination)return;
        await Task.Run(()=>WriteBook(b,target,destination,options));Say("已导出到 "+destination);
    }
    void WriteBook(BookDocument b,string target,string path,EpubExportOptions options)
    {
        var s=SheetFor(b,target);
        EpubService.Export(b,target,path,store.ReadEdition(b.Id,target),options,Titles(b,target),new EpubSupplement(
            s.Terms.Where(x=>x.Active).Select(x=>new ExportTerm(x.Category,x.Source,x.Target,x.Note)).ToArray(),s.Voice));
    }

    static string BookmarkKey(BookDocument b,string target)=>$"bookmarks:{b.Id}:{target.ToLowerInvariant()}";
    Dictionary<string,string> Titles(BookDocument b,string target)=>store.ReadSetting<Dictionary<string,string>>(BookmarkKey(b,target))??new();
    async Task Bookmarks(BookDocument b,string target,IReadOnlyDictionary<string,SavedParagraph> data)
    {
        if(b.Bookmarks.Count==0){Say("本书没有目录书签");return;}
        var titles=Titles(b,target);
        var dialog=new Window{Title="书签与目录",Width=520,Height=480,WindowStartupLocation=WindowStartupLocation.CenterOwner};
        var list=new ListBox{ItemsSource=b.Bookmarks.Select(m=>new string(' ',2*Math.Min(m.Depth,8))+
            (EpubService.SavedBookmarkTitle(b,m,data,titles)??m.Title)).ToArray(),SelectedIndex=0};
        dialog.Content=Card(Below(Row(Button("跳转",()=>dialog.Close(true),true),Button("翻译未译书签",()=>{Queue("书签");dialog.Close(false);})),list));
        if(!await dialog.ShowDialog<bool>(this)||list.SelectedIndex<0)return;
        var mark=b.Bookmarks[list.SelectedIndex];
        var index=b.Chapters.ToList().FindIndex(c=>c.Id==mark.ChapterId);
        if(index<0)return;
        chapter=index;filter=0;anchor=mark.ParagraphId;store.SaveSetting("chapter:"+b.Id,index);ShowTab(1);
    }

    internal async Task CheckAsync(string fixture,string image)
    {
        var b=store.ImportBook(fixture);
        var items=b.Chapters.SelectMany(c=>c.Paragraphs).ToArray();
        store.FocusChange(b.Id,"zh-Hans",[new(items[0],FocusAction.Edit,"第一章"),new(items[1],FocusAction.Edit,"前天，我确实还在这座城里。")]);
        store.SaveSetting("target:"+b.Id,"zh-Hans");
        var reopened=new LocalStore(root);
        if(reopened.ReadEdition(b.Id,"zh-Hans").Count!=2)throw new IOException("Persistence check failed");
        Open(reopened.OpenBook(b.Id));
        foreach(int i in new[]{2,3,4,0,1}) { ShowTab(i);await Task.Delay(100); }
        var output=Path.Combine(root,"out.epub");
        WriteBook(b,"zh-Hans",output,new(true));
        if(store.ImportBook(output).ImportedTranslationLanguage==null)throw new IOException("EPUB round trip failed");
        await Task.Delay(400);
        using var shot=new RenderTargetBitmap(new PixelSize((int)Bounds.Width,(int)Bounds.Height));
        shot.Render(this); shot.Save(image);
        Console.WriteLine("Verso desktop smoke passed");
    }
}
