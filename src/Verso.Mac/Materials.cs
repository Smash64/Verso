using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Verso.Core;

namespace Verso.Mac;

sealed partial class Workspace
{
    sealed record Entry(string Source,string Target,string Category,string Note="",string[]? Aliases=null,bool Active=true);
    sealed record Sheet(Entry[] Terms,string Voice)
    {
        public string Glossary=>string.Join("\n",Terms.Where(x=>x.Active).Select(x=>$"{x.Source} → {x.Target}"));
    }
    Sheet SheetFor(BookDocument b,string target)=>store.ReadSetting<Sheet>($"material:{b.Id}:{target.ToLowerInvariant()}")??new([],"");
    Control Materials()
    {
        var b=book!;var target=lang;
        var sheet=SheetFor(b,target);
        var entries=sheet.Terms.ToList();
        var search=Field("","搜索原词或译名");
        var voice=Field(sheet.Voice,"文风说明"); voice.AcceptsReturn=true; voice.TextWrapping=Avalonia.Media.TextWrapping.Wrap;voice.Height=100;
        var source=Field("","原词");var translation=Field("","译名");var note=Field("","备注");
        var categories=new[]{"名称","术语","短语"};
        var category=Select(categories,0,_=>{});
        var active=new CheckBox{Content="翻译时采用",IsChecked=true};
        var list=new ListBox();
        Entry? editing=null; int view=0;
        void Refresh()=>list.ItemsSource=entries.Where(x=>(view==0||x.Category==categories[view-1])&&
            (x.Source+" "+x.Target).Contains(search.Text??"",StringComparison.OrdinalIgnoreCase)).ToArray();
        void Load(Entry? term)
        {
            editing=term;source.Text=term?.Source??"";translation.Text=term?.Target??"";note.Text=term?.Note??"";
            active.IsChecked=term?.Active??true;category.SelectedIndex=Math.Max(0,Array.IndexOf(categories,term?.Category));
        }
        list.ItemTemplate=new FuncDataTemplate<Entry>((x,_)=>Split("*,*,88",Label(x.Source,16,true),Label(x.Target,16),Label(x.Active?x.Category:"候选池")));
        list.SelectionChanged+=(_,_)=>{if(list.SelectedItem is Entry x)Load(x);};
        search.TextChanged+=(_,_)=>Refresh();Refresh();
        void Write(bool apply)
        {
            var current=SheetFor(b,target);
            var stale=current.Voice!=sheet.Voice || !current.Terms.Select(t=>t.Source).SequenceEqual(sheet.Terms.Select(t=>t.Source));
            if(stale)throw new InvalidOperationException("词汇表已更新，请重新打开词汇表后保存。");
            var changes=entries.Where(x=>x.Active).SelectMany(x=>(x.Aliases??[]).Append(x.Source)
                .Where(old=>old!=x.Target).Select(old=>new TermChange(x.Source,old,x.Target))).ToArray();
            var next=new Sheet(entries.ToArray(),voice.Text??"");
            var affected=store.SaveBookMaterial(b,target,next,
                apply&&changes.Length>0?new GlossaryRevision(changes,true):null);
            sheet=next;
            Say(apply?$"已统一 {affected.Count} 个段落":"词汇表和文风已保存");Refresh();
        }
        void Update()
        {
            var from=source.Text?.Trim()??"";var to=translation.Text?.Trim()??"";
            if(from==""||to=="")throw new InvalidOperationException("请填写原词和译名");
            if(entries.Any(x=>x!=editing&&x.Source.Equals(from,StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("已存在该原词");
            var aliases=editing==null?Array.Empty<string>():(editing.Aliases??[]).Append(editing.Target).Distinct().ToArray();
            var entry=new Entry(from,to,categories[category.SelectedIndex],note.Text??"",aliases,active.IsChecked==true);
            if(editing!=null)entries.Remove(editing);
            entries.Insert(0,entry);Write(false);Load(entry);
        }
        var header=Column(Split("*,Auto",Label(b.Title,20,true),Row(Target(b),Button("全部应用",()=>Write(true)),Button("✦ AI 编写",()=>Queue("词汇表"),true))),new Separator());
        var details=Column(Label("词条详情",18,true),category,source,translation,note,active,
            Row(Button("保存词条",Update,true),Button("保留原名",()=>translation.Text=source.Text),Button("删除",()=>{
                if(editing!=null){entries.Remove(editing);Load(null);Write(false);}
            })),Label("语调与文风",16,true),voice,Button("保存文风",()=>Write(false)));
        return Below(header,Split("*,12,334",Card(Below(Column(Row(Select(["全部词条","名称","术语","短语"],view,i=>{view=i;Refresh();}),Button("＋ 新增",()=>Load(null))),search),list)),
            new Border(),Card(new ScrollViewer{Content=details})));
    }

    async Task Generate(Job job,BookDocument b,Func<ModelPrompt,CancellationToken,Task<ModelReply>> call,CancellationToken ct)
    {
        var target=job.Target;
        var original=SheetFor(b,target);
        var edition=store.ReadEdition(b.Id,target);
        var pairs=b.Chapters.SelectMany(c=>c.Paragraphs).Where(p=>edition.ContainsKey(p.Id))
            .ToDictionary(p=>p.Id,p=>new MaterialPair(p.Text,p.DisplayDraft(edition[p.Id])));
        var parts=GlossaryPlan.Create(b.Chapters,GlossaryKinds.All,ct);
        var pages=parts.ToDictionary(part=>part.Page);
        GlossaryQuery Prepare(TranslationPreparation.Excerpt page,IEnumerable<PreparedEntry> prior)
        {
            var examples=page.ParagraphIds.Where(pairs.ContainsKey).Select(id=>pairs[id]).Where(p=>p.Original.Length+p.Translation.Length<=1600).Take(10).ToArray();
            var reference=string.Join("\n",original.Terms.Where(t=>t.Active&&page.Text.Contains(t.Source,StringComparison.OrdinalIgnoreCase))
                .Take(60).Select(t=>$"{t.Source} → {t.Target}"));
            return GlossaryPlan.Query(pages[page],b,target,0,reference,examples);
        }
        GlossaryScan scan=new();
        await GlossaryAudit.RunAsync(parts.Select(part=>part.Page),GlossaryKinds.All,scan,()=>job.Service.Service==2?1:3,
            Prepare,call,next=>{scan=next;Progress(job,$"词汇表 · {next.Next}/{parts.Length}");},ct);
        var selected=GlossarySelection.Choose(scan.Entries??[],b.Chapters,ct);
        Progress(job,"分析文风");
        var voice=TranslationPreparation.ReadVoice((await call(TranslationPreparation.VoicePrompt(b,target,b.Chapters,original.Voice),ct)).Text);
        ct.ThrowIfCancellationRequested();
        await Dispatcher.UIThread.InvokeAsync(()=>{
            var latest=SheetFor(b,target);
            var known=latest.Terms.Select(t=>t.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var additions=(scan.Entries??[]).Where(e=>selected.Contains(e.Source)&&known.Add(e.Source))
                .Select(e=>new Entry(e.Source,e.Target,e.Category,e.Note,e.Observed));
            var result=new Sheet(latest.Terms.Concat(additions).ToArray(),latest.Voice==original.Voice?voice.Summary:latest.Voice);
            store.SaveBookMaterial(b,target,result);
            Progress(job,$"已保存 {result.Terms.Length} 个词条，请重新打开词汇表查看");
        });
    }
}
