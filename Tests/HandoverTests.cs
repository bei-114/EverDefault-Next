using System.Text;
using EverDefault.Core.Model;

namespace EverDefault.Next.Tests;

public sealed class HandoverTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("ed-").FullName;
    private string Source => Path.Combine(_temp, "src");
    private string Root => Path.Combine(_temp, "next");
    private string Target => Path.Combine(_temp, "out");
    private HandoverStore Store => new(Root);

    public HandoverTests()
    {
        Directory.CreateDirectory(Source);
        Write("rules.json", "[ ]\r\n");
        Write("settings.json", """{ "MonitoringEnabled":false, "Theme":2 }""");
        Write("baselines.json", "[]");
    }

    public void Dispose() => Directory.Delete(_temp, true);

    private void Write(string name, string text) =>
        File.WriteAllText(Path.Combine(Source, name), text, new UTF8Encoding(true));

    private string Data(string version) => Path.Combine(Root, "versions", version, "data");

    [Fact]
    public void FullV2TreeSurvivesCaptureAndRollbackByteForByte()
    {
        foreach (var file in new[] { "rules.json", "settings.json", "baselines.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "v2", file),
                Path.Combine(Source, file), overwrite: true);
        Write("changelog.json", "{\"Id\":1}\r\n{\"Id\":2");
        Directory.CreateDirectory(Path.Combine(Source, "备份", "empty"));
        File.WriteAllBytes(Path.Combine(Source, "备份", "extra.bin"), [0, 1, 255, 0]);
        var original = Directory.GetFiles(Source, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Source, path), File.ReadAllBytes);

        var version = Store.Capture(Source);
        Assert.Equal(version, Assert.Single(Store.Versions()));
        foreach (var (file, bytes) in original)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Source, file)));

        Write("rules.json", "[]");
        Write("baselines.json", "[]");
        var later = Store.Capture(Source);
        Assert.NotEqual(version, later);
        Assert.Empty(Store.Load(later).Rules);
        Assert.NotEmpty(Store.Load(version).Rules);
        Assert.Contains(version, Store.Versions());

        Store.Export(version, Target);
        Assert.True(Directory.Exists(Path.Combine(Target, "备份", "empty")));
        foreach (var (file, bytes) in original)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Target, file)));
        Assert.Equal(original.Count, Directory.GetFiles(Target, "*", SearchOption.AllDirectories).Length);
        Assert.Equal(Store.Load(version).Rules.Select(r => r.Id), LegacyReader.Read(Target).Rules.Select(r => r.Id));
        Assert.Throws<IOException>(() => Store.Export(later, Target));
        Assert.Equal(original["rules.json"], File.ReadAllBytes(Path.Combine(Target, "rules.json")));
    }

    [Fact]
    public void MissingBaselineIsAllowedOnlyForAnIndependentRuleSet()
    {
        File.Delete(Path.Combine(Source, "baselines.json"));
        Write("rules.json", """
            [{"$type":"EverDefault.Core.Model.DefaultAppRule, EverDefault.Core",
              "Id":"451bc3aa-bba6-4578-acc3-cebc7c69d19a","Extensions":[".txt"],"ProgId":"Example"}]
            """);
        var version = Store.Capture(Source);
        Assert.Contains(Store.Load(version).Warnings, w => w.Contains("baselines.json"));
        Store.Export(version, Target);
        Assert.False(File.Exists(Path.Combine(Target, "baselines.json")));

        Write("rules.json", """
            [{"$type":"EverDefault.Core.Model.CustomRegistryRule, EverDefault.Core",
              "Id":"451bc3aa-bba6-4578-acc3-cebc7c69d19a","KeyPatterns":["HKCU\\Software\\Example"]}]
            """);
        Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
        Assert.Equal(version, Assert.Single(Store.Versions()));
    }

    [Theory]
    [InlineData("rules.json", "")]
    [InlineData("rules.json", """{"Version":1,"Rules":[]}""")]
    [InlineData("settings.json", "null")]
    [InlineData("baselines.json", "{")]
    public void InvalidInputCannotReplaceAValidVersion(string name, string invalid)
    {
        var version = Store.Capture(Source);
        Write(name, invalid);
        Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
        Assert.Equal(version, Assert.Single(Store.Versions()));
        Assert.Equal(invalid, File.ReadAllText(Path.Combine(Source, name)));
        Assert.Equal(ThemeMode.Dark, Store.Load(version).Settings!.Theme);
    }

    [Fact]
    public void ExportDocumentsMissingSettingsAndLockedFilesDoNotCommit()
    {
        var single = Path.Combine(Source, "export.json");
        Write("export.json", """{"Version":1,"Rules":[]}""");
        Assert.Throws<IOException>(() => Store.Capture(single));
        using (File.Open(single, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => Store.Capture(Source));
        File.Delete(Path.Combine(Source, "settings.json"));
        Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
        Assert.Empty(Store.Versions());
    }

    [Fact]
    public void RefusesOverlapTraversalAndInterruptedStaging()
    {
        Assert.Throws<InvalidDataException>(() => new HandoverStore(Path.Combine(Source, "next")).Capture(Source));
        Assert.False(Directory.Exists(Path.Combine(Source, "next")));
        var version = Store.Capture(Source);
        Directory.CreateDirectory(Path.Combine(Root, "versions", ".partial-interrupted"));
        Assert.Equal(version, Assert.Single(Store.Versions()));
        Assert.Throws<InvalidDataException>(() => Store.Load("../" + version));
        Assert.Throws<InvalidDataException>(() => Store.Export(Path.GetFullPath(Source), Target));
        Assert.Throws<InvalidDataException>(() => Store.Export(version, Path.Combine(Data(version), "nested")));
        Assert.Throws<InvalidDataException>(() => Store.Capture(Data(version)));
        Assert.False(Directory.Exists(Target));
    }

    [Theory]
    [InlineData("change")]
    [InlineData("rename")]
    [InlineData("extra")]
    [InlineData("missing")]
    public void VerifiesEntireTreeBeforePublishingAnExport(string mutation)
    {
        Write("notes.txt", "abc");
        var version = Store.Capture(Source);
        var notes = Path.Combine(Data(version), "notes.txt");
        var other = Path.Combine(Data(version), "other");
        switch (mutation)
        {
            case "change": File.WriteAllText(notes, "xyz", new UTF8Encoding(true)); break;
            case "rename": File.Move(notes, other); break;
            case "extra": Directory.CreateDirectory(other); break;
            case "missing": File.Delete(notes); break;
        }
        Assert.Throws<InvalidDataException>(() => Store.Load(version));
        Assert.Throws<InvalidDataException>(() => Store.Export(version, Target));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void DoesNotFollowDirectoryLinksInInputOrOutputPaths()
    {
        var outside = Directory.CreateDirectory(Path.Combine(_temp, "outside"));
        var link = Path.Combine(Source, "linked");
        try { Directory.CreateSymbolicLink(link, outside.FullName); }
        catch (UnauthorizedAccessException) { return; } // Non-developer Windows accounts may not create links.
        catch (IOException ex) when ((ex.HResult & 0xffff) == 1314) { return; }

        try
        {
            Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
            Assert.Empty(Store.Versions());
            Assert.Throws<InvalidDataException>(() => new HandoverStore(Path.Combine(link, "repo")).Versions());
            Assert.Empty(outside.GetFileSystemInfos());
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void RejectsOversizedSidecarsAndDeeplyNestedTrees()
    {
        var large = Path.Combine(Source, "huge.bin");
        using (var stream = File.Create(large)) stream.SetLength((64L << 20) + 1);
        Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
        File.Delete(large);
        var deep = Source;
        for (var i = 0; i < 17; i++) deep = Path.Combine(deep, "d");
        Directory.CreateDirectory(deep);
        Assert.Throws<InvalidDataException>(() => Store.Capture(Source));
        Assert.Empty(Store.Versions());
    }
}
