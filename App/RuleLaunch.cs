using System.IO;

namespace EverDefault.Next.Desktop;

// The UI has already asked for the complete operation. Never infer permission
// to switch a newly discovered worker, resume a pause, or grant other rules.
internal static class RuleLaunch
{
    public static WorkerStatus Execute(WorkerStatus? expected, string version, WorkerAction action, Guid id,
        Func<WorkerStatus> start, Func<WorkerRequest, WorkerStatus> send)
    {
        bool observe = action == WorkerAction.Check;
        if (!HandoverStore.IsVersion(version) ||
            (!observe && (action is not (WorkerAction.Protect or WorkerAction.RepairOnce) || id == Guid.Empty)))
            throw new InvalidDataException("请重新选择已保存的规则。");

        var current = expected ?? start();
        if (expected == null && current.Version != null && current.Version != version)
            throw new InvalidOperationException("已连接到另一组运行中的规则。请核对后再切换，原有观察保持不变。");
        if (!observe && current.Protection is not { Available: true })
            throw new InvalidOperationException("此后台只能观察。请使用普通用户进程并检查撤销记录。");
        if (!observe && current.Protection?.JournalVersion is string pending && pending != version)
            throw new InvalidOperationException("请先在「后台与保护」撤销或保留上次修复。");

        if (current.Version != version)
            current = send(new(WorkerAction.Activate, current.Revision, version));
        if (current.Version != version || current.Paused || (!observe && current.RulePauses?.ContainsKey(id) == true))
            throw new InvalidOperationException("规则已暂停或运行版本已变化，未继续。请核对当前状态。");

        var result = send(new(action, current.Revision, version, RuleId: observe ? Guid.Empty : id));
        if (result.Version != version || (action == WorkerAction.Protect &&
            result.Protection?.Armed.Contains(id) != true))
            throw new InvalidOperationException("后台未确认请求，请核对当前状态。");
        return result;
    }
}
