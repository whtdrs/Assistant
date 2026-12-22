using System.Text.RegularExpressions;

namespace Assistant.Services;

public static class VpnServerCountry
{
    private static readonly HashSet<string> SupportedCountryCodes = new(
        """
        AE AR AT AU BE BG BR CA CH CL CN CY CZ DE DK EE ES FI FR GB GR HK HR HU ID IE IL IN IS IT JP KR LT LU LV MX MY NL NO NZ PL PT RO RS RU SE SG SI SK TH TR TW UA US VN ZA
        """.Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.OrdinalIgnoreCase);

    private static readonly (string Name, string Code)[] CountryNames =
    [
        ("Germany", "DE"), ("Deutschland", "DE"),
        ("Netherlands", "NL"), ("Nederland", "NL"),
        ("United States", "US"), ("USA", "US"),
        ("United Kingdom", "GB"), ("Great Britain", "GB"),
        ("France", "FR"), ("Finland", "FI"), ("Sweden", "SE"),
        ("Norway", "NO"), ("Denmark", "DK"), ("Poland", "PL"),
        ("Austria", "AT"), ("Switzerland", "CH"), ("Belgium", "BE"),
        ("Spain", "ES"), ("Italy", "IT"), ("Portugal", "PT"),
        ("Japan", "JP"), ("Singapore", "SG"), ("Canada", "CA"),
        ("Australia", "AU"), ("Turkey", "TR"), ("Türkiye", "TR"),
        ("Ukraine", "UA"), ("Russia", "RU")
    ];

    private static readonly Regex CountryCodeToken = new(
        @"(?<![A-Za-z])([A-Za-z]{2})(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string GetFlag(string? serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return string.Empty;

        foreach (var (name, code) in CountryNames)
        {
            if (serverName.Contains(name, StringComparison.OrdinalIgnoreCase))
                return ToFlag(code);
        }

        foreach (Match match in CountryCodeToken.Matches(serverName))
        {
            var code = match.Groups[1].Value;
            if (SupportedCountryCodes.Contains(code))
                return ToFlag(code.ToUpperInvariant());
        }

        return string.Empty;
    }

    private static string ToFlag(string countryCode)
    {
        if (countryCode.Length != 2 ||
            countryCode.Any(character => character is < 'A' or > 'Z'))
            return string.Empty;

        return string.Concat(countryCode.Select(character =>
            char.ConvertFromUtf32(0x1F1E6 + character - 'A')));
    }
}
