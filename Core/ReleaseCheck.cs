using System.Text.Json;
using System.Text.Json.Serialization;

namespace EverDefault.Next;

public sealed record ReleaseResult(string? Latest, bool UpdateAvailable, bool IsPreview, string Message);

/// <summary>仅查询公开发行版的标签。忽略响应中的链接、资源和说明，不访问下载地址。</summary>
public static class ReleaseCheck
{
    public const string Page = "https://github.com/bei-114/EverDefault-Next/releases";
    private const string Api = "https://api.github.com/repos/bei-114/EverDefault-Next/releases?per_page=100&page=";
    private sealed record Item([property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool Draft, [property: JsonPropertyName("prerelease")] bool Preview);

    public static async Task<ReleaseResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default,
        HttpMessageHandler? handler = null)
    {
        var current = Release.Parse(currentVersion, false)
            ?? throw new InvalidDataException("无法识别当前版本，请在发布页手动核对。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseDefaultCredentials = false
        }, disposeHandler: handler == null) { MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EverDefault-Next");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        Release? latest = null;
        bool published = false;
        for (int page = 1; ; page++)
        {
            // Never follow a URL supplied by a response. Bound both the number and size of pages.
            if (page > 5) throw new InvalidDataException("发行版列表过长，请打开发布页核对。");
            using var response = await client.GetAsync(Api + page, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            var entries = JsonSerializer.Deserialize<Item?[]>(bytes) ?? throw new JsonException();
            foreach (var entry in entries)
            {
                if (entry == null) throw new JsonException();
                if (entry.Draft) continue;
                published = true;
                if (Release.Parse(entry.Tag, entry.Preview) is { } candidate &&
                    (latest == null || candidate.CompareTo(latest) > 0))
                    latest = candidate;
            }

            if (!response.Headers.TryGetValues("Link", out var links) ||
                !links.Any(link => link.Contains("rel=\"next\"", StringComparison.OrdinalIgnoreCase)))
                break;
        }

        if (!published) return new(null, false, false, "GitHub 上尚无公开发行版。");
        if (latest == null) throw new InvalidDataException("发行版标签未包含可识别的版本号，请打开发布页核对。");
        var label = (latest.Preview ? "预览版 " : "正式版 ") + latest.Text;
        var newer = latest.CompareTo(current) > 0;
        return new(latest.Text, newer, latest.Preview,
            newer ? $"发现新版本，{label}。可在发布页查看。" : $"没有更新的版本。最新公开版本为{label}。");
    }

    private sealed record Release(string Text, Version Number, string[] Suffix) : IComparable<Release>
    {
        public bool Preview => Suffix.Length != 0;

        private static bool Numeric(string part) => part.Length > 0 && part.All(char.IsAsciiDigit);
        private static bool LeadingZero(string part) => part.Length > 1 && part[0] == '0';
        private static bool ValidPart(string part) =>
            part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

        public static Release? Parse(string? tag, bool markedPreview)
        {
            if (tag is not { Length: > 0 and <= 128 }) return null;
            var parts = (tag[0] is 'v' or 'V' ? tag[1..] : tag).Split('+', 2);
            if (parts.Length == 2 && !parts[1].Split('.').All(ValidPart)) return null;
            var split = parts[0].Split('-', 2);
            var main = split[0].Split('.');
            if (main.Length != 3 || main.Any(x => !Numeric(x) || LeadingZero(x)) ||
                !Version.TryParse(split[0], out var number)) return null;
            string[] suffix = split.Length == 2 ? split[1].Split('.') : markedPreview ? ["preview"] : [];
            if (suffix.Any(x => !ValidPart(x) || Numeric(x) && LeadingZero(x))) return null;
            return new(parts[0], number, suffix);
        }

        // SemVer precedence. Metadata is ignored and numeric identifiers are compared by magnitude.
        public int CompareTo(Release? other)
        {
            if (other == null) return 1;
            int order = Number.CompareTo(other.Number);
            if (order != 0) return order;
            if (Preview != other.Preview) return Preview ? -1 : 1;
            for (int i = 0; i < Math.Min(Suffix.Length, other.Suffix.Length); i++)
            {
                var left = Suffix[i];
                var right = other.Suffix[i];
                bool numeric = Numeric(left);
                if (numeric != Numeric(right)) return numeric ? -1 : 1;
                if (numeric && left.Length != right.Length) return left.Length.CompareTo(right.Length);
                order = string.CompareOrdinal(left, right);
                if (order != 0) return order;
            }
            return Suffix.Length.CompareTo(other.Suffix.Length);
        }
    }
}
