using System.Text;
using System.Text.RegularExpressions;

namespace PdfReader.Core.Text;

/// <summary>
/// Cleans extracted PDF text before sending to DeepSeek:
/// fixes hyphenated line wraps, removes spurious hard line breaks, and preserves CJK spacing.
/// </summary>
public static partial class PdfTextCleaner
{
    [GeneratedRegex(@"([A-Za-z])-\s*\r?\n\s*([a-z])")]
    private static partial Regex HyphenWrapRegex();

    [GeneratedRegex(@"[ \t\u00A0]+")]
    private static partial Regex MultiSpaceRegex();

    public static string CleanForTranslation(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // Normalize CRLF -> LF and soft hyphens
        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\u00AD", string.Empty);

        // Merge English hyphenated line breaks: "algo-\nrithm" -> "algorithm"
        text = HyphenWrapRegex().Replace(text, "$1$2");

        // Replace remaining single newlines smartly depending on CJK adjacency
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n')
            {
                // Preserve intentional paragraph breaks (blank line)
                var nextNonWs = i + 1;
                while (nextNonWs < text.Length && (text[nextNonWs] == ' ' || text[nextNonWs] == '\t'))
                    nextNonWs++;

                if (nextNonWs < text.Length && text[nextNonWs] == '\n')
                {
                    if (sb.Length > 0 && sb[^1] != '\n')
                        sb.Append('\n');
                    while (nextNonWs < text.Length && (text[nextNonWs] == '\n' || text[nextNonWs] == ' ' || text[nextNonWs] == '\t'))
                        nextNonWs++;
                    i = nextNonWs - 1;
                    continue;
                }

                var prevChar = sb.Length > 0 ? sb[^1] : '\0';
                var nextChar = nextNonWs < text.Length ? text[nextNonWs] : '\0';
                if (IsCjk(prevChar) && IsCjk(nextChar))
                {
                    i = nextNonWs - 1;
                    continue;
                }

                if (sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                    sb.Append(' ');
                i = nextNonWs - 1;
                continue;
            }

            sb.Append(c);
        }

        // Collapse multiple horizontal spaces per line
        var lines = sb.ToString().Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = MultiSpaceRegex().Replace(lines[i], " ").Trim();

        return string.Join('\n', lines.Where(l => l.Length > 0)).Trim();
    }

    public static bool IsShortTerm(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var trimmed = text.Trim();
        if (trimmed.Contains('\n'))
            return false;

        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 4 && trimmed.Length <= 48)
            return true;

        return false;
    }

    private static bool IsCjk(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF')
          or (>= '\u3400' and <= '\u4DBF')
          or (>= '\u3000' and <= '\u303F')
          or (>= '\uFF00' and <= '\uFFEF');
}
