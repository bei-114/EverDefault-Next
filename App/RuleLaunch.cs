using System.IO;

namespace EverDefault.Next.Desktop;

// The UI has already asked for the complete operation. Never infer permission
// to switch a newly discovered worker, resume a pause, or grant other rules.
internal static class RuleLaunch
{
    public const string UpgradeNotice = "旧后台不支持记住授权。请在「后台与保护」停止后台，再用新版重新启动。";

    public static WorkerStatus Execute(WorkerStatus? expected, string version, WorkerAction action, Guid id,
        Func<WorkerStatus> start, Func<WorkerRequest, WorkerStatus> send, string? basedOn = null)
    {
        bool observe = action == WorkerAction.Check;
        if (!HandoverStore.IsVersion(version) ||
            (!observe && (action is not (WorkerAction.Protect or WorkerAction.ProtectRemembered or WorkerAction.RepairOnce) ||
                id == Guid.Empty)))
            throw new InvalidDataException("请重新选择已保存的规则。");

        // A draft derived from the running rules must never fall back to a
        // fresh activation. That would also remove temporary pauses.
        if (basedOn != null)
        {
            if (!HandoverStore.IsVersion(basedOn) || basedOn == version || expected == null ||
                expected.Version != basedOn || expected.ScopeBlocked)
                throw new InvalidOperationException("运行中的规则已变化，未应用草稿。请重新核对「我的规则」。");
            if (expected.Paused || (!observe && expected.RulePauses?.ContainsKey(id) == true))
                throw new InvalidOperationException("规则已暂停，草稿尚未应用。请先恢复观察再试。");
        }
        var current = expected ?? start();
        if (expected == null && current.Version != null && current.Version != version)
            throw new InvalidOperationException("已连接到另一组运行中的规则。请核对后再切换，原有观察保持不变。");
        if (!observe && current.Protection is not { Available: true })
            throw new InvalidOperationException("此后台只能观察。请使用普通用户进程并检查撤销记录。");
        var remember = action == WorkerAction.ProtectRemembered;
        if (remember && current.Protection is not { SupportsRemembering: true })
            throw new InvalidOperationException(UpgradeNotice);
        if (!observe && current.Protection?.JournalVersion is string pending && pending != version)
            throw new InvalidOperationException("请先在「后台与保护」撤销或保留上次修复。");

        if (basedOn != null)
        {
            var applied = send(new(WorkerAction.ApplyEdits, current.Revision, version) { BasedOn = basedOn });
            if (applied.Version != version || applied.Revision == Guid.Empty || applied.Revision == current.Revision ||
                applied.ScopeBlocked || applied.SplitDefaults != current.SplitDefaults || RuleWorkspace.HasGrants(applied))
                throw new InvalidOperationException("后台未确认更改，未继续。请核对运行中的规则。");
            if (!observe && (applied.Protection is not { Available: true } ||
                applied.Protection.JournalVersion is string previous && previous != version))
                throw new InvalidOperationException("更改已应用，但后台无法修复。请检查保护状态和撤销记录。");
            current = applied;
        }
        else if (current.Version != version)
            current = send(new(WorkerAction.Activate, current.Revision, version));
        if (current.Version != version || current.Paused || (!observe && current.RulePauses?.ContainsKey(id) == true))
            throw new InvalidOperationException("规则已暂停或正在运行的规则已变化，未继续。请核对当前状态。");
        if (remember && current.Protection is not { Available: true, SupportsRemembering: true })
            throw new InvalidOperationException("后台未能确认可记住授权，未继续。请检查当前后台状态。");

        var granting = action is WorkerAction.Protect or WorkerAction.ProtectRemembered;
        if (granting && current.Protection?.Armed.Contains(id) == true &&
            (!remember || current.Protection.Remembered.Contains(id)))
            throw new InvalidOperationException("这条规则已在保护中，请核对当前授权状态。");
        var result = send(new(action, current.Revision, version, RuleId: observe ? Guid.Empty : id));
        if (result.Version != version || result.ScopeBlocked || result.Paused ||
            (!observe && result.RulePauses?.ContainsKey(id) == true) ||
            (basedOn != null && (result.SplitDefaults != current.SplitDefaults || result.Revision == Guid.Empty ||
                (!observe && result.Revision == current.Revision))) ||
            (granting && result.Protection?.Armed.Contains(id) != true) ||
            (remember && result.Protection?.Remembered.Contains(id) != true))
            throw new InvalidOperationException("后台未确认请求，请核对当前状态。");
        return result;
    }
}
