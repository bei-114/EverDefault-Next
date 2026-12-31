using System.Diagnostics;
using System.IO;
using EverDefault.Core.Model;
using Microsoft.Win32;
using WinRegistry = Microsoft.Win32.Registry;

namespace EverDefault.Next.Smoke;

// A volatile, unrelated HKCU application value stands in for each target.
// Compare both the final state and the 2.x audit trail, including duplicate writes.
internal sealed class RestoreFixture : IDisposable
{
    private sealed record Slot(Guid Group, string Path, RegistryKey Key);
    private readonly List<Slot> _slots = [];
    public List<CustomRegistryRule> Preferences { get; } = [];

    public void Prepare(DefaultAppRule[] groups)
    {
        foreach (var group in groups)
        {
            var id = group.Id.ToString("N");
            var rule = new CustomRegistryRule
            {
                Id = group.Id, Name = group.Name, ValueName = "Choice",
                MatchType = ValueMatchType.Exact, ExpectedKind = "String", ExpectedData = id,
                Action = RuleAction.Restore, OnMismatch = RuleAction.Restore
            };
            foreach (var _ in group.Extensions.Concat(group.Protocols))
            {
                string path = $@"Software\EDNFixture-{id}-{rule.KeyPatterns.Count}";
                using var before = WinRegistry.CurrentUser.OpenSubKey(path);
                if (before != null) throw new InvalidOperationException("Unexpected fixture key.");
                var key = WinRegistry.CurrentUser.CreateSubKey(path, true, RegistryOptions.Volatile);
                _slots.Add(new(group.Id, path, key));
                key.SetValue("Choice", id);
                key.SetValue("Neighbour", "untouched");
                rule.KeyPatterns.Add(@"HKEY_CURRENT_USER\" + path);
            }
            Preferences.Add(rule);
        }
        if (_slots.Count != 38 || Preferences.Count != 6) throw new InvalidDataException("Unexpected fixture size.");
    }

    public void Round(int round, Action concurrent)
    {
        var start = Stopwatch.StartNew();
        foreach (var slot in _slots) slot.Key.SetValue("Choice", "changed-" + round);
        concurrent();
        int expected = round * _slots.Count;
        while (_slots.Any(s => (string?)s.Key.GetValue("Choice") != s.Group.ToString("N")) ||
               LegacyWorker.Status().GetProperty("BlockedCount").GetInt32() < expected)
        {
            if (start.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("2.x fixture did not converge.");
            Thread.Sleep(40);
        }
        // Include a second settling window for notifications raised by the repairs.
        Thread.Sleep(1000);
        var log = LegacyWorker.Log().EnumerateArray().ToArray();
        if (log.Length != expected) throw new InvalidDataException($"Expected {expected} repairs, got {log.Length}.");
        foreach (var slot in _slots)
        {
            var rows = log.Where(row => row.GetProperty("RuleId").GetGuid() == slot.Group &&
                row.GetProperty("KeyPath").GetString()!.EndsWith(@"\" + slot.Path, StringComparison.OrdinalIgnoreCase));
            var changes = rows.Select(row => row.GetProperty("OldData").GetString()).Order().ToArray();
            if (changes.Length != round || !changes.SequenceEqual(Enumerable.Range(1, round).Select(i => "changed-" + i)) ||
                rows.Any(row => row.GetProperty("Origin").GetInt32() != 0 || row.GetProperty("Result").GetString() != "restored" ||
                    row.GetProperty("ValueName").GetString() != "Choice" ||
                    row.GetProperty("NewData").GetString() != slot.Group.ToString("N")) ||
                (string?)slot.Key.GetValue("Choice") != slot.Group.ToString("N") ||
                (string?)slot.Key.GetValue("Neighbour") != "untouched")
                throw new InvalidDataException("Missing, repeated or unexpected repair in fixture.");
        }
        Console.WriteLine($"Restore: 6 groups, 38/38 volatile values restored, round {round}, " +
            $"{expected} total automatic writes, no duplicates or neighbour changes.");
    }

    public void Dispose()
    {
        foreach (var slot in _slots)
        {
            slot.Key.Dispose();
            WinRegistry.CurrentUser.DeleteSubKey(slot.Path, throwOnMissingSubKey: false);
        }
    }
}
