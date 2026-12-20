using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Aura.Presence.App.Watchlist;

public readonly partial record struct TitleKey(string Title, int Season)
{
    public const int WholeSeries = 0;

    public static TitleKey Of(string title, int? season)
    {
        var match = SeasonSuffix().Match(title);
        var named = match.Success && match.Index > 0 ? int.Parse(match.Groups["season"].ValueSpan, CultureInfo.InvariantCulture) : (int?)null;
        var text = Comparable(named is null ? title : title[..match.Index]);

        return new TitleKey(text.Length > 0 ? text : title, season is null or 1 ? named ?? 1 : season.Value);
    }

    private static string Comparable(string title)
    {
        var text = new StringBuilder(title.Length);

        foreach (var letter in title.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsLetterOrDigit(letter))
                text.Append(char.ToLowerInvariant(letter));
        }

        return text.ToString();
    }

    [GeneratedRegex(@"\W*\b(?:season\s+(?<season>\d{1,2})|(?<season>\d{1,2})(?:st|nd|rd|th)\s+season|s(?<season>\d{1,2}))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeasonSuffix();
}
