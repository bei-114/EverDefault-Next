using System.Diagnostics;
using System.IO;
using Microsoft.Data.Sqlite;

namespace EverDefault.Next.Smoke;

// Use a separate process: disposing a failed transaction in this process would
// roll back cleanly and never exercise recovery of a hot journal on disk.
internal static class RecoveryProbe
{
    private const string Database = "crash-test.sqlite";
    private const int Interrupted = 9;

    public static void Verify()
    {
        var folder = Directory.CreateTempSubdirectory("EverDefaultNext-Smoke-");
        try
        {
            var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No smoke host.");
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = folder.FullName,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(RecoveryProbe).Assembly.Location);
            start.ArgumentList.Add("--interrupt-test-save");
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start writer.");
            if (!child.WaitForExit(30_000))
            {
                child.Kill();
                child.WaitForExit();
                throw new TimeoutException("Writer timed out.");
            }

            var file = Path.Combine(folder.FullName, Database);
            if (child.ExitCode != Interrupted || !File.Exists(file + "-journal"))
                throw new InvalidOperationException("The writer did not leave a rollback journal.");
            var snapshot = new PreviewStore(file).Load();
            if (snapshot is not { SourceName: "last-good", Rules.Count: 8, Baselines.Count: 0 })
                throw new InvalidOperationException("Lost the last committed snapshot.");
            Console.WriteLine("SQLite recovered all 8 rules after an interrupted save.");
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    public static void InterruptSave()
    {
        // CreateNew also protects existing files if the child is started by hand.
        using (File.Open(Database, FileMode.CreateNew, FileAccess.Write)) { }
        var store = new PreviewStore(Database);
        store.Save(Preview.Demo().Data with { SourceName = "last-good" });
        using var db = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        // A small cache and a large insert force dirty pages out before commit.
        cmd.CommandText = """
            PRAGMA journal_mode=DELETE;
            PRAGMA cache_size=4;
            BEGIN IMMEDIATE;
            DELETE FROM rules;
            DELETE FROM snapshot;
            INSERT INTO baselines VALUES(0, zeroblob(1048576));
            """;
        cmd.ExecuteNonQuery();
        Environment.Exit(Interrupted);
    }
}
