namespace EverDefault.Next;

// Preview, subscriptions and the on-demand report must accept the same inputs.
public static class AssociationFormat
{
    // Windows can return "Undecided" to describe a missing association,
    // but it cannot be selected as the intended handler of a rule.
    public static bool IsExpectedProgId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 255 || id != id.Trim() ||
            id.Equals("Undecided", StringComparison.OrdinalIgnoreCase) || id.Any(char.IsControl) ||
            id.IndexOfAny(['"', ':', '/', '*', '?', '%', '|', '<', '>']) >= 0)
            return false;
        // The Shell can report Applications\example.exe as an identifier.
        const string prefix = @"Applications\";
        return !id.Contains('\\') ||
               (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && id.Length > prefix.Length &&
                !id.AsSpan(prefix.Length).Contains('\\'));
    }

    public static bool IsExtension(string? text) =>
        text is { Length: >= 2 and <= 255 } && text[0] == '.' && text[1] != '.' && text[^1] != '.' &&
        !text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) &&
        text.IndexOfAny(['\\', '/', '?', '*', ':', '=', '<', '>', '|', '"', '%']) < 0;

    public static bool IsProtocol(string? normalized, string? raw) =>
        normalized is { Length: > 0 and <= 255 } && Uri.CheckSchemeName(normalized) &&
        (string.Equals(raw?.Trim(), normalized, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(raw?.Trim(), normalized + ":", StringComparison.OrdinalIgnoreCase));
}
