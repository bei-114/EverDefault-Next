using System.Text;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class ActivityLogTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eda-");
    private string Root => Path.Combine(_temp.FullName, "worker");
    private static readonly DateTime Start = new(2033, 2, 10, 8, 0, 0, DateTimeKind.Utc);
    private static readonly Guid First = Guid.Parse("a5d1c9b2-6213-4390-ab34-2a2c26a99652");
    private static readonly Guid Second = Guid.Parse("c1ed1c3e-c3f5-47cf-a185-a417ec1bb87e");
    private const string Private = "=private-target\r\nprivate-data";

    private static Observation Entry(int seconds, bool success = true, bool? matches = false) =>
        new(Start.AddSeconds(seconds), First, Private, success, matches, Private);

    public void Dispose() => _temp.Delete(true);

    private sealed class ManualEnvironment : IRuntimeEnvironment
    {
        public Inspection Result { get; set; } = new(true, true, Private);
        public bool LegacyRunning => false;
        public OsFamily SystemVersion => OsFamily.Win11;
        public IChangeFeed Subscribe(Action<Guid> notify) => throw new NotSupportedException();
        public Inspection Inspect(RuleBase rule, IReadOnlyList<BaselineRecord> baselines) => Result;
    }

    [Theory]
    [InlineData(32, 1, 2)]
    [InlineData(32, 5, 3)]
    [InlineData(5, 1, 1)]
    public void OnlyShortSharingConflictsAreRetriedBeforeOpening(int error, int failures, int expectedAttempts)
    {
        int attempts = 0;
        FileStream Open()
        {
            if (++attempts <= failures) throw new IOException("simulated", error);
            Directory.CreateDirectory(Root);
            return File.Create(Path.Combine(Root, "snapshot"));
        }
        if (expectedAttempts > failures)
        {
            using var snapshot = ActivityLog.OpenSnapshot(Open);
            Assert.True(snapshot.CanWrite);
        }
        else Assert.Throws<IOException>(() => ActivityLog.OpenSnapshot(Open));
        Assert.Equal(expectedAttempts, attempts);
    }

    [Fact]
    public void WorkerOnlyLogsTransitionsAndRepairsAfterAnExplicitActivation()
    {
        var book = RuleBook.Put(RuleBook.New(), new CustomRegistryRule
        {
            Name = "fixture", ValueName = "Theme", KeyPatterns = [@"HKCU\Software\Example\Editor"],
            Action = RuleAction.LogOnly, Mode = RuleMode.Manual
        });
        var version = new EditionWriter(Root).Save(book);
        var activity = new ActivityLog(Root);
        var environment = new ManualEnvironment();
        using var worker = new WorkerEngine(Root, environment, "test", Start);
        var now = Start;
        worker.Tick(now);
        Assert.Empty(activity.Read());
        Assert.Null(worker.Execute(new(WorkerAction.Activate, worker.Status().Revision, version), now).Error);

        void Inspect(Inspection result)
        {
            environment.Result = result;
            now = now.AddSeconds(1);
            Assert.Null(worker.Execute(new(WorkerAction.Check, worker.Status().Revision), now).Error);
            worker.Tick(now);
        }
        Inspect(new(true, true, Private));
        Assert.Empty(activity.Read());
        Inspect(new(true, false, Private));
        Inspect(new(true, false, Private));
        Assert.Single(activity.Read());
        Inspect(new(true, true, Private));
        Inspect(new(true, true, Private, Repaired: true));
        Inspect(new(true, true, Private, Repaired: true));
        var rows = activity.Read();
        Assert.Equal(new[] { "已修复", "已修复", "一致", "发现差异" }, rows.Select(r => r.Message));
        File.WriteAllText(Path.Combine(Root, "activity.bin"), "corrupt");
        Inspect(new(false, null, Private));
        Assert.Equal(7L, worker.Status().Checks);
        Assert.Equal(version, worker.Status().Version);
        Assert.Equal("corrupt", File.ReadAllText(Path.Combine(Root, "activity.bin")));
    }

    [Fact]
    public void NoFileBeforeFirstActivityAndNoAccessToUnrelatedDataWhenClearing()
    {
        var log = new ActivityLog(Root);
        Assert.Empty(log.Read());
        log.Clear();
        Assert.False(Directory.Exists(Root));
        log.Append(Entry(1));
        var other = Path.Combine(Root, "repairs.json");
        File.WriteAllText(other, "keep");
        new ActivityLog(Root).Clear();
        Assert.Empty(log.Read());
        Assert.Equal("keep", File.ReadAllText(other));
        log.Append(Entry(2));
        Assert.Equal(Entry(2).CheckedUtc, Assert.Single(log.Read()).CheckedUtc);
    }

    [Fact]
    public void HistoryIsNewestFirstAndBoundedAcrossRestartsAndWraps()
    {
        var log = new ActivityLog(Root);
        for (var i = 0; i < ActivityLog.Capacity; i++) log.Append(Entry(i));
        var file = Assert.Single(Directory.GetFiles(Root));
        var length = new FileInfo(file).Length;
        var restarted = new ActivityLog(Root);
        for (var i = ActivityLog.Capacity; i <= 2 * ActivityLog.Capacity + 4; i++)
            restarted.Append(Entry(i));
        var rows = log.Read();
        Assert.Equal(ActivityLog.Capacity, rows.Count);
        Assert.Equal(Entry(2 * ActivityLog.Capacity + 4).CheckedUtc, rows[0].CheckedUtc);
        Assert.Equal(Entry(ActivityLog.Capacity + 5).CheckedUtc, rows[^1].CheckedUtc);
        Assert.Equal(rows.Take(2), restarted.Read(2));
        Assert.Equal(length, new FileInfo(file).Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => log.Read(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => log.Read(ActivityLog.Capacity + 1));
        Assert.Empty(log.Read(0));
    }

    [Fact]
    public void OutcomeAndIdFiltersPreserveAmbiguousFailureAndMatchStates()
    {
        var log = new ActivityLog(Root);
        log.Append(Entry(1));
        log.Append(Entry(2, matches: null));
        log.Append(Entry(3, success: false, matches: null) with { RuleId = Second });
        log.Append(Entry(4, matches: true));
        var rows = new ActivityLog(Root).Read();
        Assert.Equal(3, ActivityLog.Filter(rows, ActivityFilter.All, "A5D1C9B2-6213").Count);
        Assert.Empty(ActivityLog.Filter(rows, ActivityFilter.Failed, First.ToString()));
        Assert.False(Assert.Single(ActivityLog.Filter(rows, ActivityFilter.Failed, "")).Success);
        Assert.Null(Assert.Single(ActivityLog.Filter(rows, ActivityFilter.Review, "")).Matches);
        Assert.False(Assert.Single(ActivityLog.Filter(rows, ActivityFilter.Difference, "")).Matches);
        Assert.True(Assert.Single(ActivityLog.Filter(rows, ActivityFilter.Matching, "")).Matches);
        Assert.All(rows, r => Assert.Equal(DateTimeKind.Utc, r.CheckedUtc.Kind));
    }

    [Fact]
    public void RepairedIsDistinctFromAnOrdinaryMatchAndSurvivesExport()
    {
        var log = new ActivityLog(Root);
        log.Append(Entry(1, matches: true));
        log.Append(Entry(2, matches: true) with { Repaired = true });
        var saved = new ActivityLog(Root).Read();
        var repairs = ActivityLog.Filter(saved, ActivityFilter.Repaired, "");
        var repaired = Assert.Single(repairs);
        Assert.True(repaired.Repaired);
        Assert.True(repaired.Matches);
        Assert.Equal("已修复", repaired.Message);
        Assert.False(Assert.Single(ActivityLog.Filter(saved, ActivityFilter.Matching, "")).Repaired);
        var path = Path.Combine(_temp.FullName, "repairs.csv");
        ActivityLog.Export(repairs, path);
        Assert.EndsWith(",已修复", File.ReadAllLines(path)[1]);
    }

    [Fact]
    public void LogAndExportNeverSerializeArbitraryRuleNamesOrMessages()
    {
        var log = new ActivityLog(Root);
        var unsafeEntry = Entry(1) with { Message = Private + new string('z', 200_000) };
        log.Append(unsafeEntry);
        var file = Assert.Single(Directory.GetFiles(Root));
        var bytes = File.ReadAllBytes(file);
        Assert.True(bytes.Length < 128);
        Assert.DoesNotContain("private", Encoding.UTF8.GetString(bytes));
        var row = Assert.Single(log.Read());
        Assert.DoesNotContain("private", row.Summary);
        Assert.DoesNotContain("private", row.Message);
        var path = Path.Combine(_temp.FullName, "selected.csv");
        ActivityLog.Export([unsafeEntry], path);
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Equal($"{unsafeEntry.CheckedUtc:O},{First:D},发现差异", lines[1]);
        Assert.Throws<IOException>(() => ActivityLog.Export([Entry(2)], path));
        Assert.Equal(lines, File.ReadAllLines(path));
        Assert.Throws<InvalidDataException>(() => ActivityLog.Export([unsafeEntry], path + ".other"));
    }

    [Fact]
    public void InvalidObservationCannotCreateHistoryOrPartialExport()
    {
        var log = new ActivityLog(Root);
        var invalid = Entry(1) with { RuleId = Guid.Empty };
        Assert.Throws<InvalidDataException>(() => log.Append(invalid));
        Assert.Throws<InvalidDataException>(() => log.Append(Entry(1) with { CheckedUtc = Start.ToLocalTime() }));
        Assert.False(Directory.Exists(Root));
        var path = Path.Combine(_temp.FullName, "partial.csv");
        Assert.Throws<InvalidDataException>(() => ActivityLog.Export([Entry(1), invalid], path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void CorruptOrLockedHistoryIsNotReportedAsEmptyOrSilentlyReplaced()
    {
        var log = new ActivityLog(Root);
        log.Append(Entry(0));
        var file = Assert.Single(Directory.GetFiles(Root));
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => log.Read());
            Assert.ThrowsAny<IOException>(() => log.Append(Entry(1)));
        }
        Assert.Single(log.Read());
        File.WriteAllText(file, Private);
        var error = Assert.Throws<InvalidDataException>(() => log.Read());
        Assert.DoesNotContain("private", error.Message);
        Assert.Throws<InvalidDataException>(() => log.Append(Entry(2)));
        Assert.Equal(Private, File.ReadAllText(file));
        using (var stream = File.OpenWrite(file)) stream.SetLength(1_000_000);
        Assert.Throws<InvalidDataException>(() => log.Read());
        Assert.Throws<InvalidDataException>(() => log.Append(Entry(3)));
        log.Clear();
        Assert.Empty(log.Read());
    }
}
