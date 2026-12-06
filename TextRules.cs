using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Chronicle.Plugin.Discogs;

/// <summary>Name and title handling: Discogs' own conventions ("Artist (2)", "Artist - Title", markup in profiles) and comparison.</summary>
internal static class TextRules
{
    private static readonly Regex NumberSuffix = new(@"\s*\(\d{1,3}\)\s*$", RegexOptions.Compiled);
    private static readonly Regex YearSuffix = new(@"\s*\((?:19|20)\d{2}\)\s*$", RegexOptions.Compiled);
    private static readonly Regex Markup = new(@"\[(?:a|l|m|r|b|u|i)=?[^\]]*\]|\[/(?:b|u|i)\]|\[url=([^\]]+)\]|\[/url\]", RegexOptions.Compiled);
    private static readonly Regex Bracketed = new(@"\[(?:a|l|m|r)(\d+)\]", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"[ \t]+", RegexOptions.Compiled);

    /// <summary>A name as people write it: Discogs' trailing disambiguation number removed ("Nirvana (2)" is "Nirvana"). The raw name is kept elsewhere.</summary>
    public static string CleanName(string? name)
    {
        var s = (name ?? "").Trim();
        s = NumberSuffix.Replace(s, "");
        return s.Trim();
    }

    public static string StripYearSuffix(string? text) => YearSuffix.Replace((text ?? "").Trim(), "").Trim();

    /// <summary>Discogs profile text with its link markup turned into plain words; line breaks kept. The raw text is kept in the record.</summary>
    public static string? PlainProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return null;
        var s = profile.Replace("\r\n", "\n").Replace('\r', '\n');
        s = Bracketed.Replace(s, "");                                   // [a123] id references carry no readable text
        s = Regex.Replace(s, @"\[(?:a|l|m|r)=([^\]]+)\]", "$1");       // [a=Name]
        s = Regex.Replace(s, @"\[url=[^\]]*\](.*?)\[/url\]", "$1", RegexOptions.Singleline);
        s = Regex.Replace(s, @"\[/?(?:b|i|u|q|quote|color|size)[^\]]*\]", "");
        s = Spaces.Replace(s, " ");
        s = Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>Lower-case letters and digits only, diacritics folded, "&amp;" read as "and", a leading "The" ignored: the form two titles are compared in.</summary>
    public static string Key(string? text)
    {
        var s = (text ?? "").Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            if (c == '&') { sb.Append(" and "); continue; }
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c)); else sb.Append(' ');
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] == "the") words.RemoveAt(0);
        return string.Concat(words);
    }

    public static bool SameKey(string? a, string? b)
    {
        var ka = Key(a);
        return ka.Length > 0 && ka == Key(b);
    }

    /// <summary>The title without edition qualifiers in brackets or after a dash ("Album (Deluxe Edition)", "Album - Remastered").</summary>
    public static string CoreTitle(string? title)
    {
        var s = StripYearSuffix(title);
        s = Regex.Replace(s, @"\s*[\(\[][^\)\]]*(?:edition|remaster|deluxe|version|expanded|anniversary|reissue|bonus|mono|stereo)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+[-–]\s+(?:remaster(?:ed)?|deluxe|expanded|special|anniversary)[^-]*$", "", RegexOptions.IgnoreCase);
        return s.Trim();
    }

    /// <summary>"Artist - Title" as Discogs search gives it: both halves, or the whole text as the title when there is no separator.</summary>
    public static (string? Artist, string Title) SplitSearchTitle(string? text)
    {
        var s = (text ?? "").Trim();
        var i = s.IndexOf(" - ", StringComparison.Ordinal);
        return i <= 0 ? (null, s) : (s[..i].Trim(), s[(i + 3)..].Trim());
    }

    /// <summary>"3:45" or "1:02:03" in seconds; null when blank or unreadable.</summary>
    public static int? DurationSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().Split(':');
        if (parts.Length is < 2 or > 3) return null;
        var total = 0;
        foreach (var p in parts)
        {
            if (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            total = total * 60 + n;
        }
        return total > 0 ? total : null;
    }

    public static int? YearOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = Regex.Match(text, @"\b(1[5-9]\d{2}|20\d{2})\b");
        return m.Success ? int.Parse(m.Value, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Text fit to send as a query: control characters and doubled spaces removed.</summary>
    public static string QueryText(string? text) =>
        Spaces.Replace(new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()), " ").Trim();
}
