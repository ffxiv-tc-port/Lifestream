namespace Lifestream.Services;

/// <summary>
/// 「傳送送出後有沒有真的開始」的純判斷，不碰遊戲記憶體。
/// 契約：只在框架執行緒用；時間由呼叫端給（毫秒，單調遞增）；「開始了」＝詠唱、轉場或畫面未就緒任一成立。
/// </summary>
internal sealed class TeleportStartWatch
{
    internal const long WindowMs = 5000;

    internal enum Verdict
    {
        /// <summary>沒在看、還在等，或已經開始。零值。</summary>
        None = 0,
        /// <summary>送出後一段時間沒開始、現在可以傳送：重送一次。</summary>
        Resend,
        /// <summary>重送後仍沒開始。</summary>
        AbortAfterResend,
        /// <summary>沒開始，而且一直無法重送（第一次送出後兩個視窗）。</summary>
        AbortCannotResend,
    }

    private long since = -1;
    private bool resent;

    internal bool Armed => since >= 0;
    internal uint AetheryteId { get; private set; }
    internal uint SubIndex { get; private set; }

    /// <summary>任務鏈裡送出一次傳送時呼叫；重新計時、重送次數歸零。</summary>
    internal void Arm(uint aetheryteId, uint subIndex, long now)
    {
        since = now;
        resent = false;
        AetheryteId = aetheryteId;
        SubIndex = subIndex;
    }

    /// <summary>重送送出之後呼叫：重新計時，但記得已經重送過。</summary>
    internal void MarkResent(long now)
    {
        since = now;
        resent = true;
    }

    internal void Clear()
    {
        since = -1;
        resent = false;
    }

    /// <summary>每幀呼叫。開始了或任務鏈已結束就清掉、回 None；回 Resend／Abort* 時狀態不動，由呼叫端處置。</summary>
    internal Verdict Observe(bool started, bool chainBusy, bool canTeleport, long now, out long elapsedMs)
    {
        elapsedMs = 0;
        if(since < 0) return Verdict.None;
        if(started || !chainBusy)
        {
            Clear();
            return Verdict.None;
        }
        elapsedMs = now - since;
        if(elapsedMs < WindowMs) return Verdict.None;
        if(resent) return Verdict.AbortAfterResend;
        if(canTeleport) return Verdict.Resend;
        return elapsedMs >= WindowMs * 2 ? Verdict.AbortCannotResend : Verdict.None;
    }
}
