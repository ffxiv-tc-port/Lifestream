namespace Lifestream.Services;

/// <summary>
/// 「傳送詠唱被打斷」的純判斷，不碰遊戲記憶體。
/// 契約：只在框架執行緒用；時間由呼叫端給（毫秒，單調遞增）。
/// 只有「看過詠唱、詠唱結束後超過寬限仍沒進轉場」才判定中斷；從頭到尾沒看過詠唱不判（那是 <see cref="TeleportStartWatch"/> 的事）。
/// 寬限刻意遠大於實測詠唱結束到進讀取畫面的最大間隔（3.02 秒）。
/// </summary>
internal sealed class TeleportCastBreakWatch
{
    internal const long GraceMs = 5000;

    private bool armed;
    private bool sawCast;
    private long castEndedAt = -1;

    internal bool Armed => armed;

    internal void Arm()
    {
        armed = true;
        sawCast = false;
        castEndedAt = -1;
    }

    internal void Clear()
    {
        armed = false;
        sawCast = false;
        castEndedAt = -1;
    }

    /// <summary>每幀呼叫。回 true＝詠唱已中斷，狀態不動（由呼叫端 <see cref="Clear"/>）；轉場開始或任務鏈結束就自行解除。</summary>
    internal bool Observe(bool casting, bool transitioning, bool chainBusy, long now, out long sinceCastEndMs)
    {
        sinceCastEndMs = 0;
        if(!armed) return false;
        if(!chainBusy || transitioning)
        {
            Clear();
            return false;
        }
        if(casting)
        {
            sawCast = true;
            castEndedAt = -1;
            return false;
        }
        if(!sawCast) return false;
        if(castEndedAt < 0) castEndedAt = now;
        sinceCastEndMs = now - castEndedAt;
        return sinceCastEndMs >= GraceMs;
    }
}
