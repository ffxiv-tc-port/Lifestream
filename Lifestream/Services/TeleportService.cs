using ECommons.GameHelpers;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lifestream.Systems;
using LogMessage = Lumina.Excel.Sheets.LogMessage;

namespace Lifestream.Services;
public unsafe class TeleportService
{
    private TeleportService() { }

    private readonly TeleportRefusalWatch refusal = new();
    private readonly TeleportStartWatch startWatch = new();
    private readonly TeleportCastBreakWatch castBreakWatch = new();

    /// <remarks>
    /// 只能在框架執行緒呼叫（IPC 由 <c>IpcFrameworkGate</c> 轉派）。
    /// <c>abortChainWhenRefused</c>＝false：被拒時不計入「中止任務鏈」的計時，送出後也不看有沒有開始（IPC 呼叫端自己管重試）。
    /// <c>watchStart</c>＝false：呼叫端自己每隔幾秒重送，不要再由這裡重送。
    /// </remarks>
    public bool TeleportToAetheryte(uint id, uint sub = 0, bool wait = false, bool abortChainWhenRefused = true, bool watchStart = true)
    {
        if(!CanTeleport(out var err, out var status))
        {
            if(abortChainWhenRefused && P.TaskManager.IsBusy)
            {
                refusal.Arm(status, Environment.TickCount64);
            }
            InternalLog.Warning(err);
            // InternalLog 只進 ECommons 的記憶體緩衝、不進 Dalamud 的記錄檔；呼叫端多半逐幀重試，所以要節流。
            if(TravelDiag.ShouldLog($"Teleport.refused.{id}.{sub}.{err}"))
            {
                PluginLog.Information($"[Teleport] 沒有送出傳送（乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}）：{err}。");
            }
            return false;
        }
        foreach(var x in Svc.AetheryteList)
        {
            if(x.AetheryteId == id && x.SubIndex == sub)
            {
                refusal.Clear();
                // 送出之前先給 GilDelta 一個歸因提示：接下來自己錢包的那筆減少是傳送費。
                // 這裡是 Lifestream 唯一一個會扣錢的傳送收口（乙太網與住宅乙太網免費，不經過這裡），
                // 所以提示只要打在這一行，不必每個 UI 入口各打一次。純通知。
                IPC.GilDeltaIPC.HintTeleportFee(id, sub);
                var accepted = Telepo.Instance()->Teleport(id, (byte)sub);
                TravelDiag.Record($"送出傳送：{TravelDiag.AetheryteName(id)}({id})、sub {sub}");
                PluginLog.Information($"[Teleport] 送出傳送：乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}，遊戲回傳 {accepted}。");
                if(watchStart && abortChainWhenRefused && P.TaskManager.IsBusy)
                {
                    startWatch.Arm(id, sub, Environment.TickCount64);
                    castBreakWatch.Arm();
                }
                if(wait)
                {
                    P.TaskManager.InsertMulti(
                        new(() => !IsScreenReady()),
                        new(() => IsScreenReady() && Player.Interactable)
                        );
                }
                return true;
            }
        }
        InternalLog.Warning($"Could not find teleport destination for {id}");
        if(TravelDiag.ShouldLog($"Teleport.notfound.{id}.{sub}"))
        {
            PluginLog.Information($"[Teleport] 沒有送出傳送：已解鎖的傳送清單裡沒有乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}。");
        }
        return false;
    }

    /// <summary>
    /// 框架執行緒每幀呼叫：任務鏈裡的傳送被遊戲以非暫時性的理由拒絕、持續約 3 秒，就中止任務鏈並在聊天欄說明。
    /// 沒有待判的拒絕時不碰遊戲記憶體。
    /// </summary>
    internal void Tick()
    {
        if(startWatch.Armed) TickStartWatch();
        if(castBreakWatch.Armed) TickCastBreakWatch();
        if(!refusal.Armed) return;
        var busy = P.TaskManager.IsBusy;
        var status = 0u;
        if(busy) CanTeleport(out _, out status);
        if(!refusal.Observe(status, busy, Environment.TickCount64, out var elapsedMs)) return;
        var refused = refusal.Status;
        refusal.Clear();
        var gameText = Svc.Data.GetExcelSheet<LogMessage>().GetRowOrDefault(refused)?.Text.ExtractText();
        if(string.IsNullOrWhiteSpace(gameText)) gameText = "Game status code ??.".Loc(refused);
        PluginLog.Information($"[Teleport] 傳送被遊戲拒絕已 {elapsedMs / 1000.0:F1} 秒（狀態 {refused}「{gameText}」），不再等待、中止任務鏈。");
        TravelDiag.LogAbort($"傳送被遊戲拒絕（狀態 {refused}）");
        Movement.TravelStop.StopAll("傳送被遊戲拒絕", disarmShutdown: false);
        ChatQueue.Red($"[Lifestream] {"Teleport refused by the game: ?? Stopped the remaining steps.".Loc(gameText)}");
    }

    /// <summary>任務鏈裡送出的傳送，一段時間內沒看到詠唱或轉場就重送一次；再不行就中止任務鏈並在聊天欄說明。</summary>
    private void TickStartWatch()
    {
        var busy = P.TaskManager.IsBusy;
        var started = busy && TeleportLooksStarted();
        string err = null;
        var status = 0u;
        var canTeleport = busy && !started && CanTeleport(out err, out status);
        var now = Environment.TickCount64;
        var verdict = startWatch.Observe(started, busy, canTeleport, now, out var elapsedMs);
        if(verdict == TeleportStartWatch.Verdict.None) return;
        var id = startWatch.AetheryteId;
        var sub = startWatch.SubIndex;
        var seconds = $"{elapsedMs / 1000.0:F1}";
        if(verdict == TeleportStartWatch.Verdict.Resend)
        {
            IPC.GilDeltaIPC.HintTeleportFee(id, sub);
            var accepted = Telepo.Instance()->Teleport(id, (byte)sub);
            startWatch.MarkResent(now);
            TravelDiag.Record($"重送傳送：{TravelDiag.AetheryteName(id)}({id})、sub {sub}");
            PluginLog.Information($"[Teleport] 送出後 {seconds} 秒沒開始詠唱或轉場，重送一次：乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}，遊戲回傳 {accepted}。");
            return;
        }
        startWatch.Clear();
        string chat;
        if(verdict == TeleportStartWatch.Verdict.AbortAfterResend)
        {
            PluginLog.Information($"[Teleport] 重送後 {seconds} 秒仍沒開始詠唱或轉場（乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}），中止任務鏈。");
            chat = "Teleport did not start (no casting or loading screen) ?? seconds after it was sent again. Stopped the remaining steps.".Loc(seconds);
        }
        else
        {
            var reason = status != 0 ? Svc.Data.GetExcelSheet<LogMessage>().GetRowOrDefault(status)?.Text.ExtractText() : null;
            if(string.IsNullOrWhiteSpace(reason)) reason = status != 0 ? "Game status code ??.".Loc(status) : "The character cannot act right now.".Loc();
            PluginLog.Information($"[Teleport] 送出後 {seconds} 秒沒開始詠唱或轉場，也一直無法重送（{err}；狀態 {status}），中止任務鏈（乙太之光 {TravelDiag.AetheryteName(id)}({id})、sub {sub}）。");
            chat = "Teleport did not start ?? seconds after it was sent, and it cannot be sent again: ?? Stopped the remaining steps.".Loc(seconds, reason);
        }
        TravelDiag.LogAbort("傳送送出後沒有開始");
        Movement.TravelStop.StopAll("傳送送出後沒有開始", disarmShutdown: false);
        ChatQueue.Red($"[Lifestream] {chat}");
    }

    /// <summary>
    /// 看過傳送詠唱、詠唱結束後超過寬限仍沒進轉場＝詠唱被打斷：中止任務鏈並在聊天欄說明。
    /// 沒有詠唱的路徑（城內乙太之晶）不經過 <see cref="TeleportToAetheryte"/>，不會被武裝。
    /// </summary>
    private void TickCastBreakWatch()
    {
        var busy = P.TaskManager.IsBusy;
        var casting = Svc.Condition[ConditionFlag.Casting] || (Player.Available && Player.Object.IsCasting);
        var transitioning = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] || !IsScreenReady();
        if(!castBreakWatch.Observe(casting, transitioning, busy, Environment.TickCount64, out var sinceMs)) return;
        castBreakWatch.Clear();
        var seconds = $"{sinceMs / 1000.0:F1}";
        PluginLog.Information($"[Teleport] 傳送詠唱結束已 {seconds} 秒仍沒進入讀取畫面（詠唱被打斷），中止任務鏈。");
        TravelDiag.LogAbort("傳送詠唱被打斷");
        Movement.TravelStop.StopAll("傳送詠唱被打斷", disarmShutdown: false);
        ChatQueue.Red($"[Lifestream] {"Teleport casting was interrupted: no loading screen ?? seconds after it ended. Stopped the remaining steps.".Loc(seconds)}");
    }

    /// <summary>詠唱中、轉場中或畫面未就緒，任一成立就算傳送已經開始。</summary>
    private static bool TeleportLooksStarted()
        => Svc.Condition[ConditionFlag.Casting] || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]
        || !IsScreenReady() || (Player.Available && Player.Object.IsCasting);

    public static bool CanTeleport(out string error) => CanTeleport(out error, out _);

    /// <remarks><c>status</c>＝遊戲的拒絕狀態碼（LogMessage 列號）；0＝不是遊戲狀態碼造成的（沒有角色、動畫鎖）或可以傳送。</remarks>
    public static bool CanTeleport(out string error, out uint status)
    {
        error = null;
        status = 0;
        if(!Player.Interactable)
        {
            error = ("Can't teleport - no player");
            return false;
        }
        status = ActionManager.Instance()->GetActionStatus(ActionType.Action, 5);
        if(status != 0)
        {
            error = $"Can't execute teleport action (status {status})";
            return false;
        }
        if(Player.IsAnimationLocked)
        {
            error = ("Can't teleport - animation locked");
            return false;
        }
        return true;
    }
}
