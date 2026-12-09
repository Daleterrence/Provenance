using Provenance.Common.Game;
using Provenance.Common.Hook;

namespace Provenance.Common.Social;

public enum PreLaunchResult { Play, Stop, ShowHandles }

public sealed class PreLaunchLink
{
    public const string Title = "Link Content ID";
    public const string UnlinkedText = "There is a Content ID that is not linked to a handle.";
    public const string AskText = UnlinkedText + "\nLink Content ID to the current active handle \"{0}\"?";
    public const string FullStopText = "The handle \"{0}\" is already linked to 8 Content IDs.";
    public const string FullText = FullStopText + "\nDisplay Handle List?";
    public const string ShowListText = "Display Handle List\nand link Content ID?";
    public const string SavingText = "Updating Content ID list...";
    public const string PageGaveUpText = "Your last handle change hasn't finished, so your characters couldn't be linked. Try again in a moment.";

    public sealed record Plan(PolHandle Active, IReadOnlyList<PolContentId> Unlinked, IReadOnlyList<PolContentId> Fit, bool Ask);

    public static Plan? For(PolSocialSnapshot snap)
    {
        if (snap.Handles.FirstOrDefault(h => h.Active) is not { } active) return null;
        var unlinked = snap.ContentIds.Where(Unlinked).OrderBy(c => c.Index).ToList();
        if (unlinked.Count == 0) return null;
        int room = Math.Max(0, HandleList.MaxContentIds - active.ContentIds.Count);
        return new Plan(active, unlinked, unlinked.Take(room).ToList(), snap.Handles.Count > 1);
    }

    private static bool Unlinked(PolContentId c) => c.Type == ContentIdType.Ffxi && c.Handle < 0;

    public static bool AnyUnlinked(PolSocialSnapshot snap) => snap.ContentIds.Any(Unlinked);

    public static string FailedText(string failure, bool inRun = false) => failure + (inRun ? " " : "\n\n") + "FINAL FANTASY XI wasn't started.";

    public bool InRun { get; init; }
    public required Func<int?> Pid { get; init; }
    public required Func<string, bool> Ask { get; init; }
    public required Action<string> Failed { get; init; }
    public Action<string>? Saying { get; init; }
    public Func<string?> PageWaiting { get; init; } = () => null;
    public required Func<int, bool> Alive { get; init; }
    public Func<int, PolSocialSnapshot?> Read { get; init; } = SocialSnapshotFiles.TryRead;
    public Func<TimeSpan, Task> Delay { get; init; } = t => Task.Delay(t);
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;

    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(250);

    public async Task<PreLaunchResult> RunAsync()
    {
        if (Pid() is not { } pid) return PreLaunchResult.Play;
        var page = new HookJobWatch();
        page.Begin(HookLimits.HandleUntaken, Now());
        while (PageWaiting() is { } note)
        {
            if (!Alive(pid)) return PreLaunchResult.Play;
            if (page.Reached(Now()))
            {
                if (Read(pid) is not { } now || For(now) is null) return PreLaunchResult.Play;
                return Stop(PageGaveUpText);
            }
            Saying?.Invoke(note);
            await Delay(Tick);
        }
        if (Read(pid) is not { } snap || For(snap) is not { } plan) return PreLaunchResult.Play;
        if (plan.Ask && !Ask(string.Format(AskText, plan.Active.Name)))
            return InRun ? Stop(UnlinkedText) : Ask(ShowListText) ? PreLaunchResult.ShowHandles : PreLaunchResult.Stop;
        if (plan.Fit.Count > 0)
        {
            var (gone, failed) = await SaveAsync(pid, plan);
            if (gone) return PreLaunchResult.Play;
            if (failed != null) return Stop(failed);
        }
        if (plan.Fit.Count < plan.Unlinked.Count && Alive(pid))
            return InRun ? Stop(string.Format(FullStopText, plan.Active.Name))
                 : Ask(string.Format(FullText, plan.Active.Name)) ? PreLaunchResult.ShowHandles : PreLaunchResult.Stop;
        return PreLaunchResult.Play;
    }

    private PreLaunchResult Stop(string why)
    {
        Failed(FailedText(why, InRun));
        return PreLaunchResult.Stop;
    }

    private static string Failure(string state) =>
        state == "failed:-7168" ? HookFailures.Handles.PreLaunchAlreadyLinked : HandleList.Failed(HandleChange.Link, state);

    private async Task<(bool Gone, string? Failed)> SaveAsync(int pid, Plan plan)
    {
        if (!Alive(pid)) return (true, null);
        var token = HookFiles.NewToken();
        if (!SocialRequests.LinkAll(pid, token, plan.Active, plan.Fit)) return (false, "Provenance couldn't pass the change to PlayOnline.");
        Saying?.Invoke(SavingText);
        var untaken = new HookJobWatch();
        untaken.Begin(token, HookLimits.HandleUntaken, Now());
        DateTime? taken = null;
        while (true)
        {
            await Delay(Tick);
            if (Pid() != pid || !Alive(pid)) return (true, null);
            var snap = Read(pid);
            var state = snap is not null && snap.HandleJob.Token == token ? snap.HandleJob.State : "";
            if (state == "saved") return (false, null);
            if (state.StartsWith("failed", StringComparison.Ordinal)) return (false, Failure(state));
            if (state == "working") taken ??= Now();
            if (taken is { } t)
            {
                if (Now() - t >= HookLimits.HandleWorking) return (false, Failure("timeout"));
            }
            else if (untaken.Reached(Now()))
            {
                if (HookFiles.Withdraw(pid, HookContract.Requests.Handle) == Withdrawal.Withdrawn) return (false, Failure("timeout"));
                taken = Now();
            }
        }
    }
}
