using Avalonia.Controls;
using Avalonia.Threading;
using Verso.Core;
using Verso.Core.Providers;

namespace Verso.Mac;

sealed partial class Workspace
{
    sealed record Config(int Service=0,string Endpoint="https://api.openai.com/v1",string Tool="/opt/homebrew/bin/agy",string Model="",string? Effort=null,bool BuildSheet=true);
    Config config;
    string Vault=>Path.Combine(root,"Credentials");
    SiwcClient? account;
    SiwcClient Account=>account??=new SiwcClient(Vault);
    ITranslationProvider Connect(Config c)=>c.Service switch
    {
        0=>new SiwcProvider(Account){ReasoningEffort=c.Effort},
        1=>new CompatibleProvider(new Uri(c.Endpoint),c.Endpoint,new LocalSecrets(Vault)){ReasoningEffort=c.Effort},
        _=>new AntigravityProvider(c.Tool,Path.Combine(root,"Agent"))
    };
    Control Settings()
    {
        var model=Field(config.Model,"模型 ID");
        var endpoint=Field(config.Endpoint);
        var key=Field("","新密钥，留空保留现有密钥");key.PasswordChar='•';
        var tool=Field(config.Tool);
        var service=Select(["ChatGPT · 登录账户","兼容 API","Antigravity"],config.Service,i=>Safe(()=>{
            config=config with{Service=i,Model="",Effort=null};store.SaveSetting("mac-service",config);ShowTab(4);
        }));
        var models=new StackPanel{Spacing=8};
        var auto=new CheckBox{Content="全书翻译完成后自动编写词汇表和文风",IsChecked=config.BuildSheet};
        void Commit()
        {
            var next=config with{Model=model.Text?.Trim()??"",Endpoint=endpoint.Text?.Trim()??"",Tool=tool.Text?.Trim()??"",BuildSheet=auto.IsChecked==true};
            if(next.Service==1)
            {
                _=Connect(next);
                if(!string.IsNullOrWhiteSpace(key.Text)){new LocalSecrets(Vault).Write(next.Endpoint,key.Text);key.Text="";}
            }
            config=next;store.SaveSetting("mac-service",config);
        }
        save=Commit;
        var controls=Column(Label("翻译服务",22,true),service);
        if(config.Service==0)controls.Children.Add(Row(Button("登录 ChatGPT",()=>Run(async()=>{await Account.SignInAsync(); Say((await Account.StatusAsync()).Message);}),true),
            Button("连接状态",()=>Run(async()=>Say((await Account.StatusAsync()).Message))),Button("退出账户",()=>Run(async()=>{await Account.SignOutAsync();Say("已退出");}))));
        else if(config.Service==1)controls.Children.Add(Column(Label("API 根地址"),endpoint,key));
        else controls.Children.Add(Column(Label("agy 可执行文件路径"),tool));
        model.TextChanged+=(_,_)=>{if(model.Text!=config.Model)config=config with{Effort=null};};
        controls.Children.Add(Column(Label("当前模型"),model,models,Row(Button("获取可用模型",()=>Run(async()=>{
            Commit();var requested=config;
            var all=await Connect(requested).ModelsAsync();
            if(tab!=4 || requested!=config)return;
            models.Children.Clear();
            void Pick(int i)
            {
                var picked=all[i];model.Text=picked.Id;
                config=config with{Model=picked.Id,Effort=null};
                if(models.Children.Count>1)models.Children.RemoveAt(1);
                var levels=picked.ReasoningLevels??[];
                if(levels.Length>0)models.Children.Add(Select(new[]{"模型默认"}.Concat(levels),0,j=>config=config with{Effort=j==0?null:levels[j-1]}));
            }
            models.Children.Add(Select(all.Select(m=>m.Id),-1,Pick));
            Say("已获取 "+all.Count+" 个模型");
        })),Button("保存并返回书库",()=>ShowTab(0),true)),auto,Label("数据位置  ·  "+root)));
        return new ScrollViewer{Content=Card(controls,26)};
    }

    sealed record Job(string BookId,string Title,string Target,string Kind,int Chapter,string? Paragraph,Config Service)
    {
        public string State {get;set;}="等待中";
        public string Detail {get;set;}="";
    }
    List<Job> jobs=[];
    CancellationTokenSource? cancel;
    Job? running;
    void Persist()=>store.SaveSetting("mac-jobs",jobs);
    void RestoreJobs()
    {
        jobs=store.ReadSetting<List<Job>>("mac-jobs")??[];
        foreach(var job in jobs.Where(j=>j.State=="进行中"))job.State="已暂停";
        Pump();
    }
    void Queue(string kind,int index=-1,string? paragraph=null)
    {
        save?.Invoke();
        if(string.IsNullOrWhiteSpace(config.Model)){ShowTab(4);Say("请先选择翻译模型");return;}
        Enqueue(new(book!.Id,book.Title,lang,kind,index,paragraph,config));
    }
    void Enqueue(Job task)
    {
        if(jobs.Any(j=>j.BookId==task.BookId&&j.Target==task.Target&&j.Kind==task.Kind&&j.Chapter==task.Chapter&&j.Paragraph==task.Paragraph&&j.State is "等待中" or "进行中"))
        {Say("该任务已加入队列");return;}
        jobs.Add(task);
        Persist();Say("已加入队列 · "+task.Title);Pump();
    }
    Control Tasks()
    {
        var panel=Column(Label("任务  ·  "+jobs.Count,22,true));
        foreach(var job in jobs.AsEnumerable().Reverse())
        {
            var actions=Row();
            if(job.State is "等待中" or "进行中")actions.Children.Add(Button("暂停",()=>{
                if(ReferenceEquals(job,running))cancel?.Cancel();else job.State="已暂停"; Persist();ShowTab(3);
            }));
            if(job.State is "已暂停" or "中断")actions.Children.Add(Button("继续",()=>{job.State="等待中";Persist();ShowTab(3);Pump();},true));
            actions.Children.Add(Button("删除",()=>{
                if(ReferenceEquals(job,running))cancel?.Cancel();
                jobs.Remove(job);Persist();ShowTab(3);
            }));
            panel.Children.Add(Card(Split("*,Auto",Column(Label(job.Title,17,true),
                Label($"{job.Kind}   ·   {job.Target}   ·   {job.Service.Model}   ·   {job.State}    {job.Detail}")),actions)));
        }
        return new ScrollViewer{Content=panel};
    }
    void Pump()
    {
        if(running!=null)return;
        Run(async()=>{
            while(jobs.FirstOrDefault(j=>j.State=="等待中") is {} job)
            {
                running=job;job.State="进行中";cancel=new();
                try
                {
                    Persist();if(tab==3)ShowTab(3);
                    await Task.Run(()=>Execute(job,cancel.Token));
                    job.State="完成";
                }
                catch(OperationCanceledException){job.State="已暂停";}
                catch(Exception ex){job.State="中断";job.Detail=ex.Message;}
                finally{cancel.Dispose();cancel=null;running=null;}
                Persist();Say($"{job.Title} · {job.State} · {job.Detail}");
                if(tab==3 || (book?.Id==job.BookId&&lang==job.Target&&tab==1&&save==null))
                {
                    if(tab==1&&chapter==job.Chapter)anchor=job.Paragraph;
                    ShowTab(tab);
                }
            }
        });
    }
    void Progress(Job j,string text)=>Dispatcher.UIThread.Post(()=>{
        if(!ReferenceEquals(j,running))return;
        j.Detail=text;Say(j.Title+"  ·  "+text);if(tab==3)ShowTab(3);
    });
    async Task Execute(Job job,CancellationToken token)
    {
        var b=store.OpenBook(job.BookId);var target=job.Target;
        var provider=Connect(job.Service);
        async Task<ModelReply> Call(ModelPrompt p,CancellationToken ct)
        {
            var reply=await provider.CompleteAsync(job.Service.Model,p.Instructions,p.Input,ct);
            return new(reply.Text,new(reply.InputTokens,reply.OutputTokens,reply.CachedInputTokens));
        }
        if(job.Kind!="词汇表")
        {
            var s=SheetFor(b,target);
            var options=new TranslationOptions(b.SourceLanguage,target,s.Glossary,s.Voice)
            {
                MaxParallelPassages=job.Service.Service==2?1:3,
                PreferredNames=s.Terms.Where(x=>x.Active&&x.Category=="名称").ToDictionary(x=>x.Source,x=>x.Target)
            };
            var data=store.ReadEdition(b.Id,target);
            if(job.Kind=="书签")
            {
                var titles=Titles(b,target);
                var pending=b.Bookmarks.Where(m=>EpubService.SavedBookmarkTitle(b,m,data,titles)==null)
                    .Select(m=>new TranslationUnit(m.Id,m.Title)).ToArray();
                if(pending.Length==0){Progress(job,"所有书签均已翻译");return;}
                await TranslationEngine.RunAsync(pending,options,TranslationOperation.Translate,Call,
                    x=>Progress(job,$"书签 · {x.Completed}/{x.Total}"),token,c=>{
                        if(c is {IsComplete:true,FormatValid:true,Issue:null} && !string.IsNullOrWhiteSpace(c.Text))
                        {
                            titles[c.Id]=c.Text.Trim();
                            store.SaveSetting(BookmarkKey(b,target),titles);
                        }
                    });
                return;
            }
            var notes=store.FocusNotes(b.Id,target);
            var map=b.Chapters.Where((_,i)=>job.Chapter<0||job.Chapter==i).SelectMany(c=>c.Paragraphs)
                .Where(p=>(job.Paragraph==null?!data.ContainsKey(p.Id):job.Paragraph==p.Id)&&notes.GetValueOrDefault(p.Id)?.Candidate==null).ToDictionary(p=>p.Id);
            var units=new List<TranslationUnit>();
            foreach(var c in b.Chapters)
            {
                BookParagraph? previous=null;bool start=true;
                foreach(var p in c.Paragraphs)
                {
                    if(map.ContainsKey(p.Id))
                    {
                        var context=start?new TranslationContext(previous?.Text??"",previous!=null&&data.TryGetValue(previous.Id,out var old)?previous.DisplayDraft(old):"",""):null;
                        units.Add(new(p.Id,p.TranslationSource){StartContext=context});start=false;
                    }
                    else start=true;
                    previous=p;
                }
            }
            var operation=job.Paragraph!=null&&data.ContainsKey(job.Paragraph)?TranslationOperation.Alternatives:TranslationOperation.Translate;
            if(units.Count>0)await TranslationEngine.RunAsync(units,options,operation,Call,
                progress:x=>Progress(job,$"翻译 · {x.Completed}/{x.Total}"),cancellationToken:token,onCandidate:c=>{
                    var expected=LocalStore.FocusVersion(data.GetValueOrDefault(c.Id),notes.GetValueOrDefault(c.Id)??new());
                    store.FocusResults(b.Id,target,[new(map[c.Id],c,null,expected,Model:job.Service.Model)]);
                },retainCandidates:false);
            else Progress(job,"无需补译，请在工作台查看已有译文或候选");
        }
        if(job.Kind=="词汇表"||job.Kind=="全书"&&job.Service.BuildSheet)
            await Generate(job,b,Call,token);
    }
}
