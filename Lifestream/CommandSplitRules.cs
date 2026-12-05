namespace Lifestream;

/// <summary>
/// <c>/li</c> 參數切成「第一段＋其餘各段」的純判斷；不碰遊戲、不讀設定，指令字清單由呼叫端給。
/// 契約：其餘各段由 <c>RemoveEmptyEntries | TrimEntries</c> 切出，非 null 時一定非空白。
/// </summary>
internal static class CommandSplitRules
{
    /// <summary>
    /// 「世界 mb」這種以空白接指令字結尾的寫法改成「世界,mb」。
    /// 結果只拿來切段：完全相同比對的分支（如 <c>free company</c>）仍讀原字串。
    /// </summary>
    internal static string MoveTrailingCommandToNextSegment(string arguments, IEnumerable<string> commandWords)
    {
        if(string.IsNullOrEmpty(arguments)) return arguments ?? "";
        foreach(var x in commandWords)
        {
            if(string.IsNullOrEmpty(x)) continue;
            if(arguments.EndsWith($" {x}", StringComparison.OrdinalIgnoreCase))
            {
                arguments = arguments[0..(arguments.Length - x.Length)] + $",{x}";
            }
        }
        return arguments;
    }

    internal static (string Primary, string Additional) Split(string arguments)
    {
        var parts = (arguments ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var primary = parts.Length > 0 ? parts[0] : "";
        var additional = parts.Length > 1 ? string.Join(",", parts[1..]) : null;
        return (primary, additional);
    }
}
