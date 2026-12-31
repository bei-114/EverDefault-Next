namespace EverDefault.Next.Desktop;

// Presentation policy. An archive ID is an implementation detail, never
// evidence that a saved set of rules is currently being observed.
internal static class RuleWorkspace
{
    internal const string Introduction = "选择要管理的设置。Next 会自动连接后台，自动还原需要你逐条授权。";

    // A more recent file might just be a saved draft or a backup.
    public static string? Preferred(WorkerStatus? worker, IReadOnlyList<string> saved) =>
        worker?.Version ?? saved.FirstOrDefault();

    public static string? AdditionBase(string? open, bool fromHome, WorkerStatus? worker,
        IReadOnlyList<string> saved) => fromHome ? worker?.Version ?? open ?? saved.FirstOrDefault() : open;

    public static string Button(WorkerStatus? current, bool live) => live
        ? current?.Paused == true ? "继续观察" : "立即检查"
        : current?.Version != null ? "应用更改" : "开始观察";

    public static string Summary(WorkerStatus? current, bool live, int skipped)
    {
        if (!live) return current?.Version != null
            ? "可先核对内容，再决定是否应用" : "已保存在本机，尚未开始观察";
        var state = current!;
        var text = state.Paused ? "已暂停" :
            $"自动检查 {state.Monitored + state.Scheduled} 条   ·   自动还原 {state.Protection?.Armed.Length ?? 0} 条";
        if (state.Manual != 0) text += $"   ·   手动 {state.Manual} 条";
        if (skipped > 0) text += $"   ·   分工跳过 {skipped} 条";
        return text;
    }

    public static bool HasGrants(WorkerStatus? state) =>
        state?.Protection is { Armed.Length: > 0 } or { Remembered.Length: > 0 };

    // Caller has already confirmed any loss of protection. Require an exact
    // acknowledgement, including the last-rule case where the worker goes idle.
    public static WorkerStatus Apply(WorkerStatus expected, string parent, string saved, PreviewData data,
        Func<WorkerRequest, WorkerStatus> send)
    {
        if (expected.Version != parent || parent == saved)
            throw new InvalidOperationException("当前规则已变化，请重新打开「我的规则」。");
        var reply = send(new WorkerRequest(WorkerAction.ApplyEdits, expected.Revision, saved) { BasedOn = parent });
        bool active = WorkerScope.HasTargets(data, expected.SplitDefaults);
        if (reply.ScopeBlocked || reply.Version != (active ? saved : null) || reply.Revision == Guid.Empty ||
            reply.Revision == expected.Revision ||
            (active && reply.SplitDefaults != expected.SplitDefaults) || HasGrants(reply))
            throw new InvalidOperationException("未确认更改生效，请检查正在运行的规则。");
        return reply;
    }
}
