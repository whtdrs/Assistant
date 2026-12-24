using System.Text.RegularExpressions;

namespace Assistant.Services;

public static class VpnServerCountry
{
    // ISO 3166-1 alpha-2 codes. Regional-indicator flags are generated from this
    // complete list rather than a small hand-picked subset.
    private static readonly HashSet<string> SupportedCountryCodes = new(
        """
        AD AE AF AG AI AL AM AO AQ AR AS AT AU AW AX AZ
        BA BB BD BE BF BG BH BI BJ BL BM BN BO BQ BR BS BT BV BW BY BZ
        CA CC CD CF CG CH CI CK CL CM CN CO CR CU CV CW CX CY CZ
        DE DJ DK DM DO DZ
        EC EE EG EH ER ES ET
        FI FJ FK FM FO FR
        GA GB GD GE GF GG GH GI GL GM GN GP GQ GR GS GT GU GW GY
        HK HM HN HR HT HU
        ID IE IL IM IN IO IQ IR IS IT
        JE JM JO JP
        KE KG KH KI KM KN KP KR KW KY KZ
        LA LB LC LI LK LR LS LT LU LV LY
        MA MC MD ME MF MG MH MK ML MM MN MO MP MQ MR MS MT MU MV MW MX MY MZ
        NA NC NE NF NG NI NL NO NP NR NU NZ
        OM
        PA PE PF PG PH PK PL PM PN PR PS PT PW PY
        QA
        RE RO RS RU RW
        SA SB SC SD SE SG SH SI SJ SK SL SM SN SO SR SS ST SV SX SY SZ
        TC TD TF TG TH TJ TK TL TM TN TO TR TT TV TW TZ
        UA UG UM US UY UZ
        VA VC VE VG VI VN VU
        WF WS
        YE YT
        ZA ZM ZW
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
        StringComparer.OrdinalIgnoreCase);

    private static readonly (string Name, string Code)[] CountryNames =
    [
        ("Germany", "DE"), ("Deutschland", "DE"),
        ("Netherlands", "NL"), ("Nederland", "NL"),
        ("United States", "US"), ("United States of America", "US"), ("USA", "US"),
        ("United Kingdom", "GB"), ("Great Britain", "GB"), ("England", "GB"),
        ("France", "FR"), ("Finland", "FI"), ("Sweden", "SE"),
        ("Norway", "NO"), ("Denmark", "DK"), ("Poland", "PL"),
        ("Austria", "AT"), ("Switzerland", "CH"), ("Belgium", "BE"),
        ("Spain", "ES"), ("Italy", "IT"), ("Portugal", "PT"),
        ("Japan", "JP"), ("Singapore", "SG"), ("Canada", "CA"),
        ("Australia", "AU"), ("Turkey", "TR"), ("Türkiye", "TR"),
        ("Ukraine", "UA"), ("Russia", "RU")
    ];

    // Also accepts provider labels such as "key-3927129DE Основа", where the
    // two-letter country code is attached directly to a numeric server id.
    private static readonly Regex CountryCodeToken = new(
        @"(?<![A-Za-z])([A-Za-z]{2})(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex AttachedCountryCodeToken = new(
        @"[0-9](?<code>[A-Za-z]{2})(?=$|[\s._-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string GetFlag(string? serverName)
    {
        var code = GetCountryCode(serverName);
        return code is null ? string.Empty : ToFlag(code);
    }

    public static string GetDisplayName(string? serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return string.Empty;

        var result = serverName;
        foreach (var (name, _) in CountryNames.OrderByDescending(item => item.Name.Length))
            result = Regex.Replace(result, $@"(?<![\p{{L}}]){Regex.Escape(name)}(?![\p{{L}}])",
                string.Empty, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var attachedIndex = FindAttachedCountryCodeIndex(result);
        if (attachedIndex >= 0)
            result = result.Remove(attachedIndex, 2);
        result = CountryCodeToken.Replace(result, match =>
            SupportedCountryCodes.Contains(match.Groups[1].Value) ? string.Empty : match.Value);

        return Regex.Replace(result, @"\s{2,}", " ").Trim(' ', '-', '_', '.', '·');
    }

    public static string? GetCountryCode(string? serverName)
    {
        if (string.IsNullOrWhiteSpace(serverName))
            return null;

        foreach (var (name, code) in CountryNames.OrderByDescending(item => item.Name.Length))
        {
            if (serverName.Contains(name, StringComparison.OrdinalIgnoreCase))
                return code;
        }

        var attachedMatch = AttachedCountryCodeToken.Match(serverName);
        if (attachedMatch.Success)
        {
            var attachedCode = attachedMatch.Groups["code"].Value;
            if (SupportedCountryCodes.Contains(attachedCode))
                return attachedCode.ToUpperInvariant();
        }

        var attachedIndex = FindAttachedCountryCodeIndex(serverName);
        if (attachedIndex >= 0)
        {
            var attachedCode = serverName.Substring(attachedIndex, 2);
            if (SupportedCountryCodes.Contains(attachedCode))
                return attachedCode.ToUpperInvariant();
        }

        foreach (Match match in CountryCodeToken.Matches(serverName))
        {
            var code = match.Groups[1].Value;
            if (SupportedCountryCodes.Contains(code))
                return code.ToUpperInvariant();
        }

        return null;
    }

    private static int FindAttachedCountryCodeIndex(string value)
    {
        for (var index = 1; index + 1 < value.Length; index++)
        {
            if (!char.IsAsciiDigit(value[index - 1]) ||
                !char.IsAsciiLetter(value[index]) ||
                !char.IsAsciiLetter(value[index + 1]))
                continue;

            var end = index + 2;
            if (end < value.Length && char.IsAsciiLetter(value[end]))
                continue;

            return index;
        }

        return -1;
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
