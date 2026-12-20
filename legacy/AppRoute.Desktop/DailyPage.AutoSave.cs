using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AppRoute.Contracts;

namespace AppRoute.Desktop;

internal sealed partial class DailyPage
{
    sealed record SaveAttempt(DailyConfiguration Draft, long Revision, long EditVersion);
    readonly DispatcherTimer saveTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    long? draftBaseRevision;
    SaveAttempt? unconfirmedSave;
    Task? saveOperation;
    string? saveIssue;
    bool saving, closingAfterSave, allowClose;

    bool SaveReady => dirty && !busy && !uncertain && editorLayer is null && unconfirmedSave is null &&
        state is { State: ExperimentalRunState.Idle or ExperimentalRunState.Stopped };

    void QueueAutoSave()
    {
        if (host is null || !SaveReady || saveIssue is not null) return;
        saveTimer.Stop();
        saveTimer.Start();
    }

    Task Save(bool retry = false)
    {
        if (saveOperation is { IsCompleted: false }) return saveOperation;
        return saveOperation = SaveCore(retry);
    }

    async Task SaveCore(bool retry)
    {
        if (!SaveReady || (!retry && saveIssue is not null) || state is not { } current) return;
        var missing = checks.Children.Cast<CheckBox>().Where(box => box.IsChecked != true).ToArray();
        if (missing.Length > 0)
        {
            if (selectedSection == "代理服务器") proxyLimitEditor.IsExpanded = true;
            if (selectedSection == "应用规则") ruleLimitEditor.IsExpanded = true;
            SetFormError("请确认流量限制后自动保存：" + string.Join("、", missing.Select(box => box.Content)));
            UpdateStatus(message); UpdateButtons();
            return;
        }

        DailyConfiguration draft;
        try { draft = Draft(); }
        catch (InvalidDataException ex) { SetFormError(ex.Message); UpdateStatus(message); UpdateButtons(); return; }
        SetFormError("");
        if (Matches(current.SavedConfiguration, draft))
        {
            AcceptSavedDraft(editVersion, current.SavedRevision);
            Apply(current);
            return;
        }

        long revision = current.SavedRevision;
        if ((draftBaseRevision ?? 0) != revision)
        {
            saveIssue = "已保存配置发生变化，当前编辑已保留。";
            UpdateStatus(message); UpdateButtons();
            if (!retry || MessageBox.Show(host, "用当前编辑替换服务中的已保存配置？", "重试保存",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            // The service still checks the revision captured before confirmation.
        }

        var attempt = new SaveAttempt(draft, revision, editVersion);
        await Busy(async () =>
        {
            saving = true; saveIssue = null; UpdateStatus(message);
            try
            {
                var receipt = await client.Send<ExperimentalSaveResult>(DailyRoutingProtocol.Save, new DailySavePayload(revision, draft));
                if (receipt.SavedRevision != checked(revision + 1)) throw new InvalidDataException("保存修订不匹配。");
                AcceptSavedDraft(attempt.EditVersion, receipt.SavedRevision);
                Apply(current with { SavedRevision = receipt.SavedRevision, SavedConfiguration = draft,
                    ReasonCode = DriverOpenFailure(current).HasValue ? current.ReasonCode : "daily_saved" });
            }
            catch (RoutingServiceException)
            {
                saveIssue = "保存未完成，当前编辑已保留。";
            }
            catch
            {
                unconfirmedSave = attempt;
                saveIssue = "等待确认保存结果，当前编辑已保留。";
            }
            finally { saving = false; UpdateStatus(message); }
        }, lockView: false);
        if (saveIssue is not null && CanPoll) _ = AutoRefresh();
    }

    void ReconcileAutoSave(DailyRoutingState current)
    {
        if (unconfirmedSave is not { } attempt || current.State is ExperimentalRunState.Unavailable or ExperimentalRunState.Unknown) return;
        unconfirmedSave = null;
        if (current.SavedRevision > attempt.Revision && Matches(current.SavedConfiguration, attempt.Draft))
            AcceptSavedDraft(attempt.EditVersion, current.SavedRevision);
        else saveIssue = "保存未确认，当前编辑已保留。";
    }

    void AcceptSavedDraft(long version, long revision)
    {
        if (editVersion == version) dirty = false;
        draftBaseRevision = displayedRevision = revision;
        saveIssue = null;
        if (!dirty) { commitState = CommitState.Saved; commitRevision = revision; }
    }

    static bool Matches(DailyConfiguration? saved, DailyConfiguration draft) =>
        saved is not null && saved.SchemaVersion == draft.SchemaVersion && saved.Acknowledge == draft.Acknowledge &&
        saved.Upstreams.SequenceEqual(draft.Upstreams) && saved.Rules.SequenceEqual(draft.Rules);

    async void SaveOnClose(object? sender, CancelEventArgs e)
    {
        if (allowClose || !dirty || sender is not Window window) return;
        e.Cancel = true;
        if (closingAfterSave) return;
        closingAfterSave = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Normal);
            saveTimer.Stop();
            if (saveOperation is { IsCompleted: false } pending) await pending;
            if (SaveReady && saveIssue is null) await Save();
            if (dirty && MessageBox.Show(window, "仍有修改未确认保存或应用。关闭后可能丢失这些编辑，仍要关闭吗？", "Winflux",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            allowClose = true;
            window.Close();
        }
        finally { closingAfterSave = false; allowClose = false; }
    }
}
