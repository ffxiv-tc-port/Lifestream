using Lifestream.Enums;

namespace Lifestream;

/// <summary>
/// 通訊錄地址字串解析的純判斷：正則樣板、住宅區名比對。不碰遊戲；世界名與在地化住宅區名由呼叫端讀好傳進來。
/// </summary>
internal static class AddressBookRules
{
    /// <summary>英文住宅區寫法（說明文字與範例用的就是這些），在地化名稱接在後面。</summary>
    internal const string EnglishCities = "goblet|the goblet|lavender beds|the lavender beds|lavender|lb|empy|empyreum|shiro|shirogane|mist";

    /// <summary>樣板與群組位置；照順序試，前一個比中但組不出條目才試下一個。</summary>
    internal readonly record struct Pattern(string Template, int WardGroup, int NumberGroup, bool IsApartment, bool IsSubdivision);

    internal static readonly Pattern[] Patterns =
    [
        new(@"(%worlds)%delimiter(%city)%delimiter(W|ward)%shortDelimiter%numeric%delimiter(P|plot)%shortDelimiter%numeric", 4, 6, false, false),
        new(@"(%worlds)%delimiter(%city)%delimiter(W|ward)%shortDelimiter%numeric%optDelimiter(s|sub|subdivision)%delimiter(A|apartment)%shortDelimiter%numeric", 4, 7, true, true),
        new(@"(%worlds)%delimiter(%city)%delimiter(W|ward)%shortDelimiter%numeric%delimiter(A|apartment)%shortDelimiter%numeric%optDelimiter(s|sub|subdivision)", 4, 6, true, true),
        new(@"(%worlds)%delimiter(%city)%delimiter(W|ward)%shortDelimiter%numeric%delimiter(A|apartment)%shortDelimiter%numeric", 4, 6, true, false),
        new(@"(%worlds)%delimiter(%city)%delimiter(W|ward|)%shortDelimiter%numeric%delimiter(P|plot|)%shortDelimiter%numeric", 4, 6, false, false),
    ];

    /// <summary>住宅區的正則選項：英文寫法＋在地化名稱（逐一 <c>Regex.Escape</c>）。</summary>
    internal static string CityAlternation(IEnumerable<string> localizedNames)
    {
        var extra = (localizedNames ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => System.Text.RegularExpressions.Regex.Escape(x.Trim()));
        return string.Join("|", new[] { EnglishCities }.Concat(extra));
    }

    internal static string Expand(string template, string worlds, string cities)
        => template.Replace("%worlds", worlds)
            .Replace("%delimiter", @"[\s\.\,\-\(\)\t]{1,10}")
            .Replace("%optDelimiter", @"[\s\.\,\-\(\)\t]{0,10}")
            .Replace("%city", cities)
            .Replace("%shortDelimiter", @"[\s\.\-\t]{0,3}")
            .Replace("%numeric", "([0-9]{1,2})");

    /// <summary>英文寫法先比（與舊行為相同），都不中才比在地化名稱（輸入含整個名稱）。</summary>
    internal static ResidentialAetheryteKind? ParseCity(string s, IEnumerable<(ResidentialAetheryteKind Kind, string Name)> localized)
    {
        if(string.IsNullOrEmpty(s)) return null;
        if(s.Contains("mist", StringComparison.OrdinalIgnoreCase)) return ResidentialAetheryteKind.Limsa;
        if(s.Contains("goblet", StringComparison.OrdinalIgnoreCase)) return ResidentialAetheryteKind.Uldah;
        if(s.Contains("empy", StringComparison.OrdinalIgnoreCase)) return ResidentialAetheryteKind.Foundation;
        if(s.Contains("shiro", StringComparison.OrdinalIgnoreCase)) return ResidentialAetheryteKind.Kugane;
        if(s.Contains("lavender", StringComparison.OrdinalIgnoreCase) || s.Contains("beds", StringComparison.OrdinalIgnoreCase) || s.Contains("lb", StringComparison.OrdinalIgnoreCase)) return ResidentialAetheryteKind.Gridania;
        foreach(var (kind, name) in localized ?? [])
        {
            if(!string.IsNullOrWhiteSpace(name) && s.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)) return kind;
        }
        return null;
    }
}
