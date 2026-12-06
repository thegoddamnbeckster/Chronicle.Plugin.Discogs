namespace Chronicle.Plugin.Discogs;

/// <summary>How well a Discogs result fits what the library (or a person typing) has. Scores are 0 to 99; 100 is reserved for an id.</summary>
internal static class Matchers
{
    public const int Gate = 50;

    /// <summary>Title score alone: 60 exact, 52 equal once edition qualifiers are removed, 35 one contains the other, 25 most words shared, else 0.</summary>
    public static int TitleScore(string? wanted, string? found)
    {
        var a = TextRules.Key(TextRules.StripYearSuffix(wanted));
        var b = TextRules.Key(found);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 60;
        var ca = TextRules.Key(TextRules.CoreTitle(wanted));
        var cb = TextRules.Key(TextRules.CoreTitle(found));
        if (ca.Length > 0 && ca == cb) return 52;
        if (Math.Min(a.Length, b.Length) >= 4 && (a.Contains(b) || b.Contains(a))) return 35;
        var wa = Words(wanted);
        var wb = Words(found);
        if (wa.Count == 0 || wb.Count == 0) return 0;
        var shared = wa.Intersect(wb).Count();
        return shared >= 2 && shared >= 0.6 * Math.Min(wa.Count, wb.Count) ? 25 : 0;
    }

    private static HashSet<string> Words(string? text) =>
        new((text ?? "").Split([' ', '-', '(', ')', ',', ':', '.', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => TextRules.Key(w)).Where(w => w.Length > 1));

    /// <summary>
    /// An album found by artist and title. A different artist caps the score below the gate; a year that agrees adds, one that is
    /// far off takes away (a reissue is dated by its pressing, a master by its first release).
    /// </summary>
    public static int ScoreAlbum(string? wantedTitle, string? wantedArtist, int? wantedYear, string? foundTitle, string? foundArtist, int? foundYear)
    {
        var title = TitleScore(wantedTitle, foundTitle);
        if (title == 0) return 0;
        var score = title;

        if (string.IsNullOrWhiteSpace(wantedArtist)) score += 10;
        else
        {
            var wa = TextRules.Key(TextRules.CleanName(wantedArtist));
            var fa = TextRules.Key(TextRules.CleanName(foundArtist));
            if (wa.Length > 0 && wa == fa) score += 30;
            else if (wa.Length >= 3 && fa.Length >= 3 && (wa.Contains(fa) || fa.Contains(wa))) score += 18;
            else score = Math.Min(score, 35);
        }

        if (wantedYear is > 0 && foundYear is > 0)
        {
            var gap = Math.Abs(wantedYear.Value - foundYear.Value);
            score += gap == 0 ? 10 : gap == 1 ? 6 : gap == 2 ? 2 : -8;
        }
        return Math.Clamp(score, 0, 99);
    }

    /// <summary>
    /// An artist by name. Discogs tells namesakes apart with a number ("Nirvana (2)"): the exact written name scores highest, the same name
    /// without the number a little lower, so the library's "Nirvana" is not given to "Nirvana (2)" when both are there.
    /// </summary>
    public static int ScoreArtist(string? wantedName, string? foundRawName)
    {
        var wanted = (wantedName ?? "").Trim();
        var raw = (foundRawName ?? "").Trim();
        if (wanted.Length == 0 || raw.Length == 0) return 0;
        if (string.Equals(wanted, raw, StringComparison.OrdinalIgnoreCase)) return 92;
        var wk = TextRules.Key(TextRules.CleanName(wanted));
        var fk = TextRules.Key(TextRules.CleanName(raw));
        if (wk.Length > 0 && wk == fk) return 80;
        return 0;
    }

    /// <summary>A track found inside an album's list: 60 exact title, 52 without qualifiers, 35 contained; the number at that position adds 15.</summary>
    public static int ScoreTrack(string? wantedTitle, int? wantedNumber, string? foundTitle, int foundNumber)
    {
        var title = TitleScore(wantedTitle, foundTitle);
        if (title == 0) return 0;
        var score = title + 25;
        if (wantedNumber is > 0 && wantedNumber == foundNumber) score += 14;
        return Math.Clamp(score, 0, 99);
    }
}
