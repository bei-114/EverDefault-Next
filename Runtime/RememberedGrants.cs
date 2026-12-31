using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EverDefault.Core.Model;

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

    private static string Scope(string root, PauseOverrides? overrides, ScopeKey ownership) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Machine = Environment.MachineName,
            Location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant(),
            Overrides = overrides,
            Ownership = ownership
        })));

    private static bool Valid(Guid[] ids) => ids is { Length: > 0 and <= 32 } &&
        !ids.Contains(Guid.Empty) && ids.Distinct().Count() == ids.Length;

    internal static (Guid Epoch, string Sealed) Seal(string root, string version, PauseOverrides? overrides, Guid[] ids,
        ScopeKey ownership)
    {
        if (!OperatingSystem.IsWindows() || !HandoverStore.IsVersion(version) || !Valid(ids))
            throw new InvalidOperationException("授权无效，未记住任何新规则。");
        var epoch = Guid.NewGuid();
        var data = new Consent(Purpose, Scope(root, overrides, ownership), version, epoch, ids);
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
        if (data == null || data.Purpose != Purpose || data.Scope != Scope(root, selection.Overrides, selection.Scope) ||
            data.Version != selection.Version || data.Epoch == Guid.Empty || data.Epoch != journal.GrantEpoch ||
            !Valid(data.Ids))
            throw new InvalidDataException("保存的授权已失效，请重新确认。");
        return data.Ids;
    }

    // This read-only login probe never creates a profile or starts the worker.
    public static bool CanResume(string root) => CanResumeAtLogin(root, false, OsFamily.Unknown);

    public static bool CanResumeAtLogin(string root, bool allowObservation, OsFamily system, bool splitDefaults = false,
        Guid scopeRevision = default)
    {
        try
        {
            var journal = new RuntimeJournal(root);
            if (journal.ReadSelection() is not { Version: string version, Paused: false } selection) return false;
            if (selection.Scope != new ScopeKey(splitDefaults, scopeRevision)) return false;
            // Only a grant-free selection may use the separate read-only opt-in.
            // Never reinterpret invalid or revoked consent as an observation request.
            if (selection.Grants == null)
                return allowObservation && CanObserve(root, version, selection.Overrides, system, splitDefaults);
            var ids = Open(root, journal, selection);
            var data = new HandoverStore(root).Load(version);
            return data.Settings?.MonitoringEnabled == true &&
                ids.All(id => data.Rules.Any(r => r.Id == id && r.Enabled));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    private static bool CanObserve(string root, string version, PauseOverrides? overrides, OsFamily system, bool splitDefaults)
    {
        var data = new HandoverStore(root).Load(version);
        if (data.Settings is not { MonitoringEnabled: true } settings) return false;
        ObservationPlan.ApplyPauses(data, overrides);
        var now = DateTime.UtcNow;
        if (settings.PauseUntilUtc > now) return false;
        var owned = ObservationPlan.Owned(data, splitDefaults);
        return ObservationPlan.Candidates(owned, now, system, includePaused: false)
            .Any(rule => rule.Mode is RuleMode.Monitor or RuleMode.Schedule);
    }
}
