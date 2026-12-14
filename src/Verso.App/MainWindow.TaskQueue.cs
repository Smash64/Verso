using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Verso.Core;

namespace Verso.App;

public partial class MainWindow
{
    private bool queuePaused;
    private bool dispatchScheduled;
    private bool drainingQueue;
    private readonly Dictionary<string, (VerseJob Job, CancellationTokenSource Token)> running = new();
    private bool IsRunning(VerseJob job) => running.ContainsKey(job.Id);
    private bool Writing(string id, string lang) => running.Values.Any(r => r.Job.BookId == id &&
        r.Job.Language.Equals(lang, StringComparison.OrdinalIgnoreCase));
    private int openDialogs;
    private TaskCompletionSource? submissionClosed;

    private static bool IsQueued(VerseJob job) => job.State == "等待" && job.QueueOrder.HasValue;

    private void SubmitJobs(IReadOnlyList<VerseJob> requested, bool resume = false)
    {
        if (requested.Count == 0) return;
        var ids = requested.Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        var remaining = jobs.Where(job => !ids.Contains(job.Id)).ToArray();
        var order = resume ? remaining.Where(IsQueued).Select(job => job.QueueOrder!.Value).DefaultIfEmpty(0).Min() - requested.Count
            : remaining.Select(job => job.QueueOrder ?? 0).DefaultIfEmpty(0).Max() + 1;
        var queued = requested.Select(job => job with { State = "等待", QueueOrder = order++, Note = "", Submitted = resume ? null : job.Submitted }).ToArray();
        SaveQueue(queued.Concat(remaining), queued[0].Id);
        if (resume) SetQueuePaused(false);
        Say(queuePaused ? "已加入等待队列。队列已暂停，可在任务页继续。" : UiText.Format("已将 {0} 项任务加入队列。", requested.Count));
        ScheduleQueue();
    }

    private void SaveQueue(IEnumerable<VerseJob> next, string? selected = null)
    {
        var snapshot = next.ToArray();
        store.SaveSetting("jobs", snapshot);
        jobs.Clear();
        jobs.AddRange(snapshot);
        RefreshJobs(selected);
        if (LibraryPage.IsVisible) RefreshBooks();
    }

    private void SetQueuePaused(bool value)
    {
        if (queuePaused == value) return;
        queuePaused = value;
        TryAction(() => store.SaveSetting("job-queue-paused", value));
        UpdateJobSelectionActions();
    }

    private VerseJob? NextQueued()
    {
        if (!IsLoaded || exitRequested || closingAfterPause || queuePaused || preparingJobs || openDialogs != 0 ||
            activeWork != null && (running.Count == 0 || activeWork.IsCancellationRequested) || running.Count >= 2) return null;
        static bool Exclusive(VerseJob j) => (j.MaterialsOnly && j.Recipe?.AfterTranslation != true) || j.Throttled || j.Choice.Service == "agy" ||
            !j.Prepared && j.Recipe?.Review == true;
        var other = running.Values.FirstOrDefault().Job;
        if (other != null && Exclusive(other)) return null;
        var blocked = new HashSet<string>();
        foreach (var job in jobs.Where(j => IsQueued(j) && !IsRunning(j)).OrderBy(j => j.QueueOrder))
        {
            if (!blocked.Add(job.BookId)) continue;
            if (immersive != null && Exclusive(job)) continue;
            if (other == null) return job;
            if (Exclusive(job)) return null;
            if (other.BookId == job.BookId || job.Recipe?.SeriesBook == other.BookId ||
                other.Recipe?.SeriesBook == job.BookId) continue;
            return job;
        }
        return null;
    }

    private void ScheduleQueue()
    {
        if (dispatchScheduled || drainingQueue || NextQueued() == null) return;
        dispatchScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainQueue));
    }

    private void DrainQueue()
    {
        dispatchScheduled = false;
        if (drainingQueue) return;
        drainingQueue = true;
        try
        {
            while (NextQueued() is { } job)
            {
                var group = activeWork ?? BeginWork();
                if (group == null) break;
                RunQueued(job, group);
            }
        }
        finally { drainingQueue = false; }
    }

    private async void RunQueued(VerseJob job, CancellationTokenSource group)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(group.Token);
        running.Add(job.Id, (job, work));
        try { await ExecuteJobAsync(job, work); }
        catch (Exception ex) { SetQueuePaused(true); Report(ex); }
        finally
        {
            running.Remove(job.Id);
            if (running.Count == 0) EndWork(group);
            else UpdateJobSelectionActions();
            ScheduleQueue();
        }
    }

    private async Task RunBatchAsync(IReadOnlyList<VerseJob> queue)
    {
        if (BeginWork() is not { } work) return;
        try
        {
            foreach (var queued in queue)
            {
                if (work.IsCancellationRequested) break;
                var job = jobs.FirstOrDefault(item => item.Id == queued.Id);
                if (job is null || job.State == "完成") continue;
                running.Add(job.Id, (job, work));
                try { await ExecuteJobAsync(job, work); }
                finally { running.Remove(job.Id); }
                if (jobs.First(item => item.Id == job.Id).State != "完成") break;
            }
        }
        finally { EndWork(work); }
    }

    private async Task ExecuteJobAsync(VerseJob job, CancellationTokenSource work)
    {
        try
        {
            SetJob(job with { State = "进行中", Note = "" });
            var document = await Task.Run(() => store.OpenBook(job.BookId), work.Token);
            work.Token.ThrowIfCancellationRequested();
            if (job.Choice.Service == "siwc")
            {
                var connection = await siwc.StatusAsync(work.Token);
                if (!connection.Connected || job.Choice.Account is null || job.Choice.Account != connection.ActiveClientId)
                {
                    SetJob(job with { State = "已暂停", Note = "请切回创建此任务的 ChatGPT 账户后继续。" });
                    return;
                }
            }
            if (job.MaterialsOnly) await RunMaterialJobAsync(job, document, work);
            else await RunJobAsync(job, document, work);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            SetJob(job with { State = "已暂停", Note = "已保留写入的进度" });
        }
        catch (Exception ex)
        {
            Report(ex);
            SetJob(job with { State = "待重试", Note = Status.Text });
        }
    }

    private void PauseWaitingClick(object sender, RoutedEventArgs e)
    {
        var waiting = Jobs.SelectedItems.OfType<VerseJob>().Where(IsQueued).Select(job => job.Id).ToHashSet(StringComparer.Ordinal);
        if (waiting.Count == 0) return;
        TryAction(() =>
        {
            SaveQueue(jobs.Select(job => waiting.Contains(job.Id) ? job with { State = "已暂停", Note = "尚未发送" } : job));
            Say(UiText.Format("已暂停 {0} 项等待任务。", waiting.Count));
        });
    }

    private void SubmissionStateChanged()
    {
        if (preparingJobs || openDialogs != 0) return;
        submissionClosed?.TrySetResult();
        submissionClosed = null;
        ScheduleQueue();
    }

    private async Task<BookMaterial?> ReviewJobMaterialAsync(BookDocument document, string target, BookMaterial draft, CancellationToken token)
    {
        while (preparingJobs || openDialogs != 0)
        {
            submissionClosed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await submissionClosed.Task.WaitAsync(token);
        }
        token.ThrowIfCancellationRequested();
        return immersive==null && IsVisible && WindowState != WindowState.Minimized ? ReviewMaterial(document, target, draft) : null;
    }

    private async Task<Propagation?> AuthorizeJobRouteAsync(Propagation choice)
    {
        if (choice.Service != "siwc") return choice;
        var connection = await siwc.StatusAsync();
        if (connection.Connected && connection.ActiveClientId is { } account)
            return choice with { Account = account };
        Say("请先在设置里连接 ChatGPT，再提交任务。");
        return null;
    }
}
