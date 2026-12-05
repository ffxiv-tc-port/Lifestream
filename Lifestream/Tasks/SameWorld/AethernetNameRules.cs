namespace Lifestream.Tasks.SameWorld;

/// <summary>
/// 主城乙太網「名稱完全相同」優先的純判斷；不碰遊戲，候選順序由呼叫端給（主水晶在前、其餘照清單順序）。
/// </summary>
internal static class AethernetNameRules
{
    internal enum ExactPick
    {
        /// <summary>沒有完全相同的名稱：照舊走部分比對。零值。</summary>
        None = 0,
        /// <summary>完全相同的就是現在站的點：不傳送。</summary>
        AlreadyHere,
        /// <summary>傳到完全相同的那一點。</summary>
        Teleport,
    }

    /// <summary>
    /// 名稱或使用者改名與 <paramref name="targetName"/> 完全相同（不分大小寫、去前後空白）的第一個候選。
    /// 現在站的點也算候選，才分得出「已在此處」與「傳到另一個名稱較長的點」。
    /// </summary>
    internal static ExactPick PickExact<T>(IEnumerable<T> candidates, Func<T, string> nameOf, Func<T, string> renameOf, Func<T, bool> isHere, string targetName, out T hit)
    {
        hit = default;
        var target = targetName?.Trim();
        if(string.IsNullOrEmpty(target)) return ExactPick.None;
        foreach(var c in candidates)
        {
            if(!IsSame(nameOf(c), target) && !IsSame(renameOf(c), target)) continue;
            hit = c;
            return isHere(c) ? ExactPick.AlreadyHere : ExactPick.Teleport;
        }
        return ExactPick.None;
    }

    private static bool IsSame(string name, string target)
        => name != null && name.Trim().Equals(target, StringComparison.OrdinalIgnoreCase);
}
