using System.Text.Json;
using System.Text.Json.Serialization;
using EverDefault.Core.Model;
using Microsoft.Data.Sqlite;

namespace EverDefault.Next;

/// <summary>
/// One explicitly saved snapshot, independent of the 2.x data folder. Readers see
/// one committed generation even if a second window replaces the snapshot.
/// </summary>
public sealed class PreviewStore
{
    private const int SchemaVersion = 1;
    private const int ApplicationId = 0x45444e58; // EDNX
    private sealed record Header(string SourceName, AppSettings? Settings, string[] Warnings, int RuleCount, int BaselineCount);
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string DatabasePath { get; }

    public PreviewStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EverDefault.Next", "preview.sqlite")) { }

    public PreviewStore(string path) => DatabasePath = Path.GetFullPath(path);

    // Use Windows' SQLite instead of shipping an extra architecture-specific database engine.
    private static class Provider
    {
        static Provider() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        public static void Initialize() { }
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        Provider.Initialize();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = mode,
            DefaultTimeout = 4,
            Pooling = false
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return command;
    }

    private static void CheckDatabase(SqliteTransaction tx, bool allowCreate)
    {
        long Read(string sql)
        {
            using var q = Command(tx, sql);
            return (long)q.ExecuteScalar()!;
        }

        var version = Read("PRAGMA user_version");
        var app = Read("PRAGMA application_id");
        if (version == SchemaVersion && app == ApplicationId) return;
        if (!allowCreate || version != 0 || app != 0 || Read("SELECT count(*) FROM sqlite_master") != 0)
            throw new InvalidDataException("本地文件不是兼容的 Next 预览库，已保留原文件。");

        using var schema = Command(tx, $"""
            CREATE TABLE snapshot (id INTEGER PRIMARY KEY CHECK (id = 1), payload TEXT NOT NULL);
            CREATE TABLE rules (ordinal INTEGER PRIMARY KEY, id TEXT NOT NULL UNIQUE, module INTEGER NOT NULL, payload TEXT NOT NULL);
            CREATE TABLE baselines (ordinal INTEGER PRIMARY KEY, payload TEXT NOT NULL);
            PRAGMA application_id = {ApplicationId};
            PRAGMA user_version = {SchemaVersion};
            """);
        schema.ExecuteNonQuery();
    }

    private static void DeleteRows(SqliteTransaction tx)
    {
        using var clear = Command(tx, "DELETE FROM baselines; DELETE FROM rules; DELETE FROM snapshot;");
        clear.ExecuteNonQuery();
    }

    public void Save(PreviewData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        using var db = Open(DatabaseExists() ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate);
        using var tx = db.BeginTransaction();
        CheckDatabase(tx, true);
        DeleteRows(tx);

        using var head = Command(tx, "INSERT INTO snapshot (id, payload) VALUES (1, $data)");
        head.Parameters.AddWithValue("$data", JsonSerializer.Serialize(new Header(
            data.SourceName, data.Settings, data.Warnings.ToArray(), data.Rules.Count, data.Baselines.Count)));
        head.ExecuteNonQuery();

        using var rule = Command(tx, "INSERT INTO rules (ordinal, id, module, payload) VALUES ($n, $id, $kind, $data)");
        var index = rule.Parameters.Add("$n", SqliteType.Integer);
        var id = rule.Parameters.Add("$id", SqliteType.Text);
        var module = rule.Parameters.Add("$kind", SqliteType.Integer);
        var json = rule.Parameters.Add("$data", SqliteType.Text);
        for (var i = 0; i < data.Rules.Count; i++)
        {
            var row = data.Rules[i];
            index.Value = i;
            id.Value = row.Id.ToString("D");
            module.Value = (int)row.Module;
            json.Value = JsonSerializer.Serialize(row, row.GetType());
            rule.ExecuteNonQuery();
        }

        using var baseline = Command(tx, "INSERT INTO baselines (ordinal, payload) VALUES ($n, $data)");
        var ordinal = baseline.Parameters.Add("$n", SqliteType.Integer);
        var record = baseline.Parameters.Add("$data", SqliteType.Text);
        for (var i = 0; i < data.Baselines.Count; i++)
        {
            ordinal.Value = i;
            record.Value = JsonSerializer.Serialize(data.Baselines[i]);
            baseline.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private bool DatabaseExists()
    {
        try
        {
            var attrs = File.GetAttributes(DatabasePath);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("预览库应为普通文件。");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public PreviewData? Load()
    {
        if (!DatabaseExists()) return null;
        try { return Load(SqliteOpenMode.ReadOnly); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 8 && File.Exists(DatabasePath + "-journal"))
        {
            // An interrupted save can leave a hot rollback journal. Only the
            // existing Next database may be reopened to let SQLite undo it.
            return Load(SqliteOpenMode.ReadWrite);
        }
    }

    private PreviewData? Load(SqliteOpenMode mode)
    {
        using var db = Open(mode);
        using var tx = db.BeginTransaction(deferred: true);
        CheckDatabase(tx, false);
        try { return ReadSnapshot(tx); }
        catch (JsonException ex) { throw Corrupt(ex); }
    }

    private static PreviewData? ReadSnapshot(SqliteTransaction tx)
    {
        using var meta = Command(tx, "SELECT payload FROM snapshot WHERE id = 1");
        if (meta.ExecuteScalar() is not string raw)
        {
            // Clear removes all three sets of rows in one transaction.
            using var remaining = Command(tx, """
                SELECT EXISTS(SELECT 1 FROM snapshot) OR EXISTS(SELECT 1 FROM rules)
                    OR EXISTS(SELECT 1 FROM baselines)
                """);
            if ((long)remaining.ExecuteScalar()! != 0) throw Corrupt();
            return null;
        }

        var header = JsonSerializer.Deserialize<Header>(raw, ReadOptions) ?? throw Corrupt();
        if (header.SourceName == null || header.Warnings == null ||
            header.Warnings.Any(w => w == null) || header.RuleCount < 0 || header.BaselineCount < 0)
            throw Corrupt();

        var rules = new List<RuleBase>();
        var ids = new HashSet<Guid>();
        using (var q = Command(tx, "SELECT ordinal, id, module, payload FROM rules ORDER BY ordinal"))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.GetInt64(0) != rules.Count || rules.Count >= header.RuleCount) throw Corrupt();
                var payload = Payload(r, 3);
                if (!payload.TryGetProperty(nameof(RuleBase.Module), out var module) ||
                    module.ValueKind != JsonValueKind.Number || !module.TryGetInt32(out var kind) ||
                    r.GetValue(2) is not long stored || stored != kind) throw Corrupt();
                RuleBase? item = (RuleModule)kind switch
                {
                    RuleModule.DefaultApp => payload.Deserialize<DefaultAppRule>(ReadOptions),
                    RuleModule.CustomRegistry => payload.Deserialize<CustomRegistryRule>(ReadOptions),
                    RuleModule.NameSpace => payload.Deserialize<NameSpaceRule>(ReadOptions),
                    _ => throw Corrupt()
                };
                if (item == null || item.Id == Guid.Empty || item.Id.ToString("D") != r.GetString(1) ||
                    !ids.Add(item.Id)) throw Corrupt();
                rules.Add(item);
            }
        }

        var baselines = new List<BaselineRecord>();
        using (var q = Command(tx, "SELECT ordinal, payload FROM baselines ORDER BY ordinal"))
        using (var r = q.ExecuteReader())
        {
            while (r.Read())
            {
                if (r.GetInt64(0) != baselines.Count || baselines.Count >= header.BaselineCount) throw Corrupt();
                var payload = Payload(r, 1);
                // A missing flag is unknown, never evidence that the value was absent.
                if (!payload.TryGetProperty(nameof(BaselineRecord.Exists), out _)) throw Corrupt();
                var row = payload.Deserialize<BaselineRecord>(ReadOptions) ?? throw Corrupt();
                if (!ids.Contains(row.RuleId) || string.IsNullOrWhiteSpace(row.KeyPath)) throw Corrupt();
                baselines.Add(row);
            }
        }

        if (header.RuleCount != rules.Count || header.BaselineCount != baselines.Count) throw Corrupt();
        return new PreviewData(header.SourceName, rules, baselines, header.Settings, header.Warnings);
    }

    public void Clear()
    {
        if (!DatabaseExists()) return;
        using var db = Open(SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        CheckDatabase(tx, false);
        using var scrub = Command(tx, "PRAGMA secure_delete = ON");
        scrub.ExecuteNonQuery();
        DeleteRows(tx);
        tx.Commit();
    }

    private static JsonElement Payload(SqliteDataReader reader, int column)
    {
        if (reader.GetValue(column) is not string text) throw Corrupt();
        var payload = JsonElement.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
        return payload.ValueKind == JsonValueKind.Object ? payload : throw Corrupt();
    }

    private static InvalidDataException Corrupt(Exception? cause = null) =>
        new("本地预览数据不完整，请重新导入。", cause);
}
