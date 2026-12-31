using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using EverDefault.Core.Model;

namespace EverDefault.Next.Smoke;

internal static class LegacyWorker
{
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    public static void Exercise(string path, IReadOnlyList<RuleBase> rules, Action exercise,
        bool sandbox = false, int repairs = 0)
    {
        bool active = repairs > 0;
        Require(!active || sandbox || rules.All(r => r is CustomRegistryRule),
            "Stock worker may only restore disposable preferences.");
        using var parent = Launch(Path.Combine(AppContext.BaseDirectory, "Next.Smoke.exe"), "--hold-parent", true);
        using var child = Launch(path, (sandbox ? "--fixture " : "--console --parent ") + parent.Id);
        try
        {
            var status = Status();
            VerifyStatus(status, rules.Count, active, 0);
            var catalog = QueryLegacy("getRules").GetAwaiter().GetResult();
            var rows = catalog.GetProperty("Rules").EnumerateArray().ToDictionary(r => r.GetProperty("Id").GetGuid());
            Require(rows.Count == rules.Count && catalog.GetProperty("Conflicts").GetArrayLength() == 0,
                "Unexpected 2.x library or conflicts.");
            foreach (var rule in rules)
            {
                var row = rows[rule.Id];
                Require(row.GetProperty("Enabled").GetBoolean() &&
                    row.GetProperty("Action").GetInt32() == (int)rule.Action &&
                    row.GetProperty("Module").GetInt32() == (int)rule.Module, "Unexpected module or action.");
                if (rule is not DefaultAppRule group) continue;
                Require(row.GetProperty("Extensions").EnumerateArray().Select(x => x.GetString()).SequenceEqual(group.Extensions) &&
                    row.GetProperty("Protocols").EnumerateArray().Select(x => x.GetString()).SequenceEqual(group.Protocols),
                    "2.x association list mismatch.");
            }
            Console.WriteLine($"Coexist: 2.1.0 {(sandbox ? "fixture host" : "stock")} loaded {rows.Count} rules, " +
                $"{status.GetProperty("ActiveWatchers")} registrations, execution={active}.");
            exercise();
            var after = Status();
            VerifyStatus(after, rules.Count, active, repairs);
            Require(!child.HasExited && status.GetProperty("StartedUtc").GetString() == after.GetProperty("StartedUtc").GetString() &&
                status.GetProperty("RulesRevision").GetInt32() == after.GetProperty("RulesRevision").GetInt32(),
                "Unexpected legacy restart or reload.");
            parent.StandardInput.Close();
            Require(parent.WaitForExit(5000) && child.WaitForExit(12000) && child.ExitCode == 0,
                "Legacy did not stop with its parent.");
        }
        finally
        {
            TerminateIfRunning(parent);
            TerminateIfRunning(child);
        }
    }

    public static JsonElement Status() => QueryLegacy("getStatus").GetAwaiter().GetResult();
    public static JsonElement Log() => QueryLegacy("getLog").GetAwaiter().GetResult().GetProperty("Entries");

    private static void VerifyStatus(JsonElement state, int count, bool active, int repairs)
    {
        Require(state.GetProperty("Running").GetBoolean() && state.GetProperty("MonitoringEnabled").GetBoolean() == active &&
            state.GetProperty("HostMode").GetInt32() == 0 && state.GetProperty("RuleCount").GetInt32() == count &&
            state.GetProperty("ActiveWatchers").GetInt32() > 0 && state.GetProperty("BlockedCount").GetInt32() == repairs &&
            state.GetProperty("FailedCount").GetInt32() == 0, "Unexpected 2.x console state.");
    }

    internal static Process Launch(string path, string args, bool input = false) =>
        Process.Start(new ProcessStartInfo(Path.GetFullPath(path), args)
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = input
        }) ?? throw new InvalidOperationException("Worker launch failed.");

    internal static void TerminateIfRunning(Process child)
    {
        if (child.HasExited) return;
        child.Kill();
        child.WaitForExit(5000);
    }

    // Read-only subset of the v1 IPC framing. Deserialize as JSON data only.
    private static async Task<JsonElement> QueryLegacy(string command)
    {
        Require(command is "getStatus" or "getRules" or "getLog", "Unexpected legacy command.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", "EverDefault.Service.v1", PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(15000, token);
        var request = JsonSerializer.SerializeToUtf8Bytes(new { Command = command });
        await pipe.WriteAsync(BitConverter.GetBytes(request.Length), token);
        await pipe.WriteAsync(request, token);
        await pipe.FlushAsync(token);
        byte[] header = new byte[4];
        await pipe.ReadExactlyAsync(header, token);
        int size = BitConverter.ToInt32(header);
        Require(size is > 0 and <= 1024 * 1024, "Invalid legacy reply.");
        byte[] body = new byte[size];
        await pipe.ReadExactlyAsync(body, token);
        var reply = JsonSerializer.Deserialize<JsonElement>(body);
        Require(reply.GetProperty("Success").GetBoolean(), "2.x rejected " + command);
        return JsonSerializer.Deserialize<JsonElement>(reply.GetProperty("Payload").GetString()!);
    }
}
