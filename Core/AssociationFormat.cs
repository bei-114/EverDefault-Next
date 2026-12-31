namespace EverDefault.Next;

// Preview, subscriptions and the on-demand report must accept the same inputs.
public static class AssociationFormat
{
    public static bool IsExtension(string? text) =>
        text is { Length: >= 2 and <= 255 } && text[0] == '.' && text[1] != '.' && text[^1] != '.' &&
        !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        text.IndexOfAny(['\\', '/', '?', '*', ':', '=', '<', '>', '|', '"', '%']) < 0;

    public static bool IsProtocol(string? normalized, string? raw) =>
        normalized is { Length: > 0 and <= 255 } && Uri.CheckSchemeName(normalized) &&
        (string.Equals(raw?.Trim(), normalized, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(raw?.Trim(), normalized + ":", StringComparison.OrdinalIgnoreCase));
}
