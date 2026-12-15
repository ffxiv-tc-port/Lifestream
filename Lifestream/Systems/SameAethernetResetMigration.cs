namespace Lifestream.Systems;

/// <summary>
/// 「允許傳送到目前所在的城內乙太之晶」改成真的寫遊戲記憶體時的一次性重置：舊勾選一律先關，看過風險說明再自己勾回來。
/// 本檔只放不碰 Dalamud／ECommons 的純判斷，好讓它能單獨編譯驗證；套用在 <c>Utils.CheckConfigMigration</c>。
/// </summary>
internal static class SameAethernetResetMigration
{
    internal readonly record struct Result(bool Enabled, bool Done, bool Notify);

    /// <summary>
    /// 契約：<paramref name="done"/> 為真＝什麼都不動（之後使用者自己勾的照常生效）；
    /// 為假＝一律回傳關閉並設旗標，只有原本開著的才要提示。
    /// </summary>
    internal static Result Decide(bool enabled, bool done)
    {
        if(done) return new(enabled, true, false);
        return new(false, true, enabled);
    }
}
