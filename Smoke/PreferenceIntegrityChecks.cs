using System.IO;
using EverDefault.Next.Desktop;

namespace EverDefault.Next.Smoke;

internal static class PreferenceIntegrityChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Preference integrity: " + label);
    }

    private static void Reject(Action action, string label)
    {
        try { action(); }
        catch (InvalidDataException ex) when (ex.Message.Contains("preferences.json")) { return; }
        throw new InvalidOperationException("Unsafe preference fallback: " + label);
    }

    public static void Run()
    {
        var temporary = Directory.CreateTempSubdirectory("edn-preference-integrity-");
        try
        {
            var folder = Path.Combine(temporary.FullName, "profile");
            var path = Path.Combine(folder, "preferences.json");
            Check(NextPreferences.ReadForScope(folder) == new NextPreferences() && !Directory.Exists(folder),
                "first read must not create the profile");
            Directory.CreateDirectory(folder);
            File.WriteAllText(path, """{"HideOnLogin":true,"SplitDefaults":true}""");
            var legacy = NextPreferences.ReadForScope(folder);
            Check(legacy.HideOnLogin && legacy.SplitDefaults && legacy.ScopeRevision == Guid.Empty,
                "settings saved before ownership revisions");
            NextPreferences fallback;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                fallback = NextPreferences.Load(folder);
            try
            {
                fallback.Save(folder);
                throw new InvalidOperationException("Fallback replaced an old profile after its lock was released.");
            }
            catch (IOException) { }
            Check(NextPreferences.ReadForScope(folder) == legacy, "legacy profile survived stale draft");
            var updated = legacy with { Notifications = true };
            updated.Save(folder);
            var saved = File.ReadAllBytes(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Reject(() => NextPreferences.ReadForScope(folder), "locked profile");
                Reject(() => updated.Save(folder), "overwrite locked profile");
            }
            Check(NextPreferences.ReadForScope(folder) == updated && saved.SequenceEqual(File.ReadAllBytes(path)),
                "release of temporary lock");

            foreach (var invalid in new[]
            {
                "", "{", "null", """{"SplitDefaults":true,"SplitDefaults":false}""",
                """{"SplitDefaults":true,"splitDefaults":false}""", """{"ScopeRevision":"invalid"}""",
                "{}" + new string(' ', 65536)
            })
            {
                File.WriteAllText(path, invalid);
                var before = File.ReadAllBytes(path);
                var display = NextPreferences.Load(folder);
                Check(!display.SplitDefaults && !display.ResumeObservationOnLogin && display.Revision != Guid.Empty,
                    "desktop remains usable without accepting the fallback draft");
                Reject(() => NextPreferences.ReadForScope(folder), "invalid ownership");
                Reject(() => display.Save(folder), "overwrite corrupt profile");
                Check(before.SequenceEqual(File.ReadAllBytes(path)), "retain original bytes");
            }
            Console.WriteLine("Strict preference reads, lock handling, legacy settings and preservation of invalid files passed.");
        }
        finally { temporary.Delete(recursive: true); }
    }
}
