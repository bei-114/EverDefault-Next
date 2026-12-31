using EverDefault.Core.Model;

namespace EverDefault.Next;

public enum DefaultCoverage { Available, Covered, Disabled, Conflict }

// The picker adds targets to a particular saved list. A configured target
// still belongs to that list during pauses and when no worker is connected.
public sealed class DefaultRuleCoverage
{
    private readonly Dictionary<string, Claim> _claims = new(StringComparer.OrdinalIgnoreCase);
    private readonly record struct Claim(bool Enabled, string? ProgId);

    public DefaultRuleCoverage(IEnumerable<RuleBase> rules)
    {
        foreach (var app in rules.OfType<DefaultAppRule>())
        {
            var shared = app.ProgId?.Trim();
            foreach (var raw in app.Extensions)
            {
                var ext = DefaultAppRule.NormalizeExtension(raw);
                if (!AssociationFormat.IsExtension(ext)) continue;
                var id = app.ProgIdMap.TryGetValue(ext, out var mapped) && !string.IsNullOrWhiteSpace(mapped)
                    ? mapped.Trim() : shared;
                Add(ext, app.Enabled, id);
            }
            var protocolId = app.ResolveProtocolProgId();
            foreach (var raw in app.Protocols)
            {
                var protocol = DefaultAppRule.NormalizeProtocol(raw);
                if (AssociationFormat.IsProtocol(protocol, raw)) Add(protocol, app.Enabled, protocolId);
            }
        }
    }

    private void Add(string target, bool enabled, string? id)
    {
        if (_claims.TryGetValue(target, out var existing))
        {
            // An enabled rule takes precedence over historical disabled copies.
            if (!enabled) return;
            if (existing.Enabled && !string.Equals(existing.ProgId, id, StringComparison.OrdinalIgnoreCase))
                id = null; // Conflicting claims must stay visible regardless of their order.
        }
        _claims[target] = new(enabled, id);
    }

    public bool Contains(string target) => _claims.ContainsKey(target);

    public DefaultCoverage Check(string target, string progId)
    {
        var key = target.Trim();
        if (!key.StartsWith('.')) key = DefaultAppRule.NormalizeProtocol(key);
        if (key == null || !_claims.TryGetValue(key, out var claim)) return DefaultCoverage.Available;
        if (!claim.Enabled) return DefaultCoverage.Disabled;
        return string.Equals(claim.ProgId, progId.Trim(), StringComparison.OrdinalIgnoreCase)
            ? DefaultCoverage.Covered : DefaultCoverage.Conflict;
    }
}
