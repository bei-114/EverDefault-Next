using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using EverDefault.Core.Model;

namespace EverDefault.Next;

/// <summary>Publishes a detached, verified edition. The worker's selection and grants are never touched.</summary>
public sealed class EditionWriter(string root)
{
    private readonly HandoverStore _archive = new(root);
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public string Save(PreviewData data, string? parentVersion = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Rules.Count > 10_000 || data.Baselines.Count > 100_000)
            throw new InvalidDataException("规则或基线数量超限。");

        // Export and Capture both require an independent directory outside the archive.
        // Only the three known files in this private copy may be replaced.
        var stage = Directory.CreateTempSubdirectory("ede-");
        try
        {
            var folder = Path.Combine(stage.FullName, "data");
            if (parentVersion != null)
                _archive.Export(parentVersion, folder);
            else
                Directory.CreateDirectory(folder);

            Write(folder, "rules.json", writer => WriteArray(writer, data.Rules));
            Write(folder, "settings.json", writer => WriteObject(writer, data.Settings ?? RuleBook.New().Settings!));
            Write(folder, "baselines.json", writer => WriteArray(writer, data.Baselines));

            // HandoverStore validates the legacy format before committing its verified copy.
            return _archive.Capture(folder);
        }
        finally
        {
            try { stage.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Write(string folder, string name, Action<Utf8JsonWriter> serialize)
    {
        var path = Path.Combine(folder, name);
        File.Delete(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(stream);
        serialize(writer);
        writer.Flush();
    }

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable<object> rows)
    {
        writer.WriteStartArray();
        foreach (var row in rows)
        {
            WriteObject(writer, row);
            if (writer.BytesPending >= 64 * 1024) writer.Flush();
        }
        writer.WriteEndArray();
    }

    private static void WriteObject(Utf8JsonWriter writer, object value)
    {
        var tag = value switch
        {
            DefaultAppRule => nameof(DefaultAppRule),
            NameSpaceRule => nameof(NameSpaceRule),
            CustomRegistryRule => nameof(CustomRegistryRule),
            AppSettings => nameof(AppSettings),
            BaselineRecord => nameof(BaselineRecord),
            _ => throw new InvalidDataException("版本中包含未知记录。")
        };
        // Newtonsoft.Json 2.x expects the metadata property first, with the old
        // assembly name, and no type metadata on dictionaries or arrays.
        writer.WriteStartObject();
        writer.WriteString("$type", $"EverDefault.Core.Model.{tag}, EverDefault.Core");
        foreach (var field in JsonSerializer.SerializeToElement(value, Json).EnumerateObject())
            field.WriteTo(writer);
        writer.WriteEndObject();
        if (writer.BytesCommitted + writer.BytesPending > 16 * 1024 * 1024)
            throw new InvalidDataException("版本数据文件超过 16 MiB。");
    }
}
