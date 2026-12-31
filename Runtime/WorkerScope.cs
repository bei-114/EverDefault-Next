using System.Text.Json;

namespace EverDefault.Next;

// Scope controls scheduling. It never grants access to a registry target.
public readonly record struct WorkerScope(bool SplitDefaults, string? BlockReason = null)
{
    public static WorkerScope Conflict => new(false, "检测到 2.x 后台。请先停止旧后台，或到设置开启「与 2.x 分工」。");
    public static WorkerScope Unknown => new(false, "无法确认 2.x 后台状态，未启用 Next。");
    public void EnsureAllowed()
    {
        if (BlockReason != null) throw new InvalidOperationException(BlockReason);
    }

    // Check only the local rule types. Never deserialize a legacy type, start
    // another application or store legacy rule names, contents or identifiers.
    internal static WorkerScope Inspect(bool running, bool split, string? folder)
    {
        if (!running) return new(split);
        if (!split) return Conflict;
        const string unreadable = "无法核实 2.x 规则范围。请检查原版规则文件是否完整、可读。";
        if (string.IsNullOrWhiteSpace(folder)) return new(true, unreadable);
        try
        {
            var path = Path.Combine(folder, "rules.json");
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return new(true, unreadable);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is 0 or > 524288) return new(true, unreadable);
            using var document = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) return new(true, unreadable);
            var ids = new HashSet<Guid>();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return new(true, unreadable);
                keys.Clear();
                foreach (var field in item.EnumerateObject())
                    if (!keys.Add(field.Name)) return new(true, unreadable);
                if (!item.TryGetProperty("$type", out var type) || type.ValueKind != JsonValueKind.String ||
                    type.GetString() != "EverDefault.Core.Model.DefaultAppRule, EverDefault.Core" ||
                    !item.TryGetProperty("Module", out var module) || module.ValueKind != JsonValueKind.Number ||
                    !module.TryGetInt32(out int value) || value != (int)EverDefault.Core.Model.RuleModule.DefaultApp)
                    return new(true, "分工要求 2.x 只有默认应用规则。发现其他类型或无法识别的规则，Next 已阻止运行。");
                if (!item.TryGetProperty("Id", out var id) || id.ValueKind != JsonValueKind.String ||
                    !id.TryGetGuid(out var guid) || guid == Guid.Empty || !ids.Add(guid)) return new(true, unreadable);
            }
            return new(true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
            or System.Security.SecurityException or ArgumentException or InvalidOperationException)
        {
            return new(true, unreadable);
        }
    }
}
