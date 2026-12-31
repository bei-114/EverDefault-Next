using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next;

/// <summary>
/// Local consent is separate from user-editable rules and backups. Windows
/// protects the grant for this user. Its payload never supplies repair targets.
/// The worker must still reconstruct each plan from a verified immutable archive.
/// </summary>
public static class RememberedGrants
{
    private const string Purpose = "EverDefault.Next/RuleConsent/1";
    private sealed record Consent(string Purpose, string Scope, string Version, Guid Epoch, Guid[] Ids);
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private static string Scope(string root, PauseOverrides? overrides) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Machine = Environment.MachineName,
            Location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant(),
            Overrides = overrides
        })));

    private static bool Valid(Guid[] ids) => ids is { Length: > 0 and <= 32 } &&
        !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Length;

    internal static (Guid Epoch, string Sealed) Seal(string root, string version, PauseOverrides? overrides, Guid[] ids)
    {
        if (!OperatingSystem.IsWindows() || !HandoverStore.IsVersion(version) || !Valid(ids))
            throw new InvalidOperationException("授权无效，未记住任何新规则。");
        var epoch = Guid.NewGuid();
        var data = new Consent(Purpose, Scope(root, overrides), version, epoch, ids);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Options);
        return (epoch, Convert.ToBase64String(UserDataProtection.Transform(bytes, protect: true)));
    }

    internal static Guid[] Open(string root, RuntimeJournal journal, Selection selection)
    {
        if (!OperatingSystem.IsWindows() || selection.Paused || !HandoverStore.IsVersion(selection.Version) ||
            selection.Grants is not { Length: > 0 and <= 16384 } blob)
            throw new InvalidDataException("未找到可恢复的授权。");
        var bytes = UserDataProtection.Transform(Convert.FromBase64String(blob), protect: false);
        var data = JsonSerializer.Deserialize<Consent>(bytes, Options);
        if (data == null || data.Purpose != Purpose || data.Scope != Scope(root, selection.Overrides) ||
            data.Version != selection.Version || data.Epoch == Guid.Empty || data.Epoch != journal.GrantEpoch ||
            !Valid(data.Ids))
            throw new InvalidDataException("保存的授权已失效，请重新确认。");
        return data.Ids;
    }

    // This read-only login probe never creates a profile or starts the worker.
    public static bool CanResume(string root)
    {
        try
        {
            var journal = new RuntimeJournal(root);
            if (journal.ReadSelection() is not { Version: string version, Grants: not null } selection) return false;
            var ids = Open(root, journal, selection);
            var data = new HandoverStore(root).Load(version);
            return data.Settings?.MonitoringEnabled == true &&
                ids.All(id => data.Rules.Any(r => r.Id == id && r.Enabled));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
