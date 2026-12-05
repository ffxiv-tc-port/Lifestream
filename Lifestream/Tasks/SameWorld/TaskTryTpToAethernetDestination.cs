using ECommons.Automation.NeoTaskManager;
using ECommons.Automation.NeoTaskManager.Tasks;
using ECommons.ChatMethods;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using Lifestream.Schedulers;
using Lifestream.Services;
using Lifestream.Systems;
using Lifestream.Systems.Legacy;
using static FFXIVClientStructs.FFXIV.Client.UI.AddonAirShipExploration;
using static System.Net.Mime.MediaTypeNames;

namespace Lifestream.Tasks.SameWorld;

internal static class TaskTryTpToAethernetDestination
{
    /// <summary>傳送後備遇到暫時性不能傳送時最多等多久；要短於任務逾時（30 秒），等不到就照舊報錯。</summary>
    private const long TpFallbackWaitMs = 10000;

    /// <summary>
    /// 站在最佳威兔洞（175）旁時，<paramref name="targetName"/> 是渴望灣或行星法恩娜（英文名或在地化名的子字串）就回它的偽 id，否則 0。
    /// 渴望灣先比：兩者都中的輸入維持舊行為（進渴望灣）。各自只在對應開關開著時比。
    /// </summary>
    internal static uint MatchCosmicGatewayName(string targetName, bool sinusArdorum, bool phaenna, string sinusArdorumLocalized, string phaennaLocalized)
    {
        if(sinusArdorum && ((string[])["Sinus Ardorum", sinusArdorumLocalized]).Any(n => n != null && n.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName)))
            return TaskAetheryteAethernetTeleport.SinusArdorumAethernetId;
        if(phaenna && ((string[])["Phaenna", phaennaLocalized]).Any(n => n != null && n.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName)))
            return TaskAetheryteAethernetTeleport.PhaennaAethernetId;
        return 0;
    }

    /// <summary>
    /// <c>/li</c> 不站在 175 旁時：輸入明確指向渴望灣或行星法恩娜就回偽 id（呼叫端改走 <c>/li cosmic</c>／<c>/li phaenna</c> 的直達流程），否則 0。
    /// 站在 175 旁一律回 0，交給 <see cref="MatchCosmicGatewayName"/> 的舊路線。英文名要整個相等；在地化名要 ≥2 字的子字串，
    /// 且不能也是 <paramref name="otherNames"/>（地名、自訂改名；與玄關同名的略過）任一項的一部分，免得搶走一般地名。
    /// <paramref name="otherNames"/> 只在在地化名比中時才列舉。
    /// </summary>
    internal static uint MatchCosmicGatewayShortcut(string targetName, uint? activeAetheryteId, bool sinusArdorum, bool phaenna, string sinusArdorumLocalized, string phaennaLocalized, IEnumerable<string> otherNames)
    {
        var t = targetName?.Trim();
        if(string.IsNullOrEmpty(t) || activeAetheryteId == TaskAetheryteAethernetTeleport.SinusArdorumRootAetheryteId) return 0;
        if(sinusArdorum && t.Equals("Sinus Ardorum", StringComparison.OrdinalIgnoreCase)) return TaskAetheryteAethernetTeleport.SinusArdorumAethernetId;
        if(phaenna && t.Equals("Phaenna", StringComparison.OrdinalIgnoreCase)) return TaskAetheryteAethernetTeleport.PhaennaAethernetId;
        if(t.Length < 2) return 0;
        var gateway = sinusArdorum && sinusArdorumLocalized?.Contains(t, StringComparison.OrdinalIgnoreCase) == true ? TaskAetheryteAethernetTeleport.SinusArdorumAethernetId
            : phaenna && phaennaLocalized?.Contains(t, StringComparison.OrdinalIgnoreCase) == true ? TaskAetheryteAethernetTeleport.PhaennaAethernetId
            : 0u;
        if(gateway == 0 || otherNames == null) return gateway;
        foreach(var n in otherNames)
        {
            if(string.IsNullOrEmpty(n) || n.Equals(sinusArdorumLocalized, StringComparison.OrdinalIgnoreCase) || n.Equals(phaennaLocalized, StringComparison.OrdinalIgnoreCase)) continue;
            if(n.Contains(t, StringComparison.OrdinalIgnoreCase)) return 0;
        }
        return gateway;
    }

    /// <summary><see cref="MatchCosmicGatewayShortcut"/> 的 otherNames：PlaceName 全表＋使用者的乙太之光改名，延遲列舉。</summary>
    internal static IEnumerable<string> CosmicGatewayCompetingNames()
    {
        foreach(var row in Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.PlaceName>()) yield return row.Name.GetText();
        foreach(var rename in C.Renames.Values) yield return rename;
    }

    /// <summary>
    /// 回 true＝這一層已有結論、不再往下找（部分比對／傳送後備）：找到時 <paramref name="name"/> 為目的地名；
    /// 部分比對命中多項時為 null（已提示、不傳送，免得落到付費傳送的模糊比對）。
    /// </summary>
    private static bool TryPickLocalDestination<T>(IEnumerable<T> aetherytes, Func<T, string> nameOf, string targetName, out string name)
    {
        if(Utils.TryFindEqualsOrUniquePartial(aetherytes, nameOf, [targetName], out var hit, out var ambiguous))
        {
            name = nameOf(hit);
            return true;
        }
        name = null;
        if(ambiguous == null) return false;
        ChatQueue.Orange($"[Lifestream] {"?? has no exact match and partially matches ?? aethernet destinations (??), so no teleport was made. Please enter the full name.".Loc(targetName, ambiguous.Length, string.Join(" / ", ambiguous))}");
        return true;
    }

    public static void Enqueue(string targetName, bool allowPartial = false, bool allowTpFallback = false)
    {
        var tpWaitStartedAt = -1L;
        TaskManagerTask[] waiters = [new(WorldChange.WaitUntilMasterAetheryteExists), new FrameDelayTask(10), new(process)];
        if(C.WaitForScreenReady) P.TaskManager.Enqueue(Utils.WaitForScreen);
        if(P.ActiveAetheryte != null)
        {
            P.TaskManager.Enqueue(process);
        }
        // 本地網路裡沒有這個目的地（或區域表查不到）時不能停在這裡，要落到下面的部分比對／傳送後備。
        else if(S.Data.CustomAethernet.ActiveAetheryte != null
            && S.Data.CustomAethernet.ZoneInfo.TryGetValue(P.Territory, out var customZone)
            && TryPickLocalDestination(customZone.Aetherytes, x => x.Name, targetName, out var customDestination))
        {
            if(customDestination != null && customDestination.Contains(targetName, StringComparison.OrdinalIgnoreCase))
            {
                TaskAethernetTeleport.Enqueue(customDestination);
            }
        }
        else if(S.Data.ResidentialAethernet.ActiveAetheryte != null
            && S.Data.ResidentialAethernet.ZoneInfo.TryGetValue(S.Data.ResidentialAethernet.ActiveAetheryte.Value.TerritoryType, out var residentialZone)
            && TryPickLocalDestination(residentialZone.Aetherytes, x => x.Name, targetName, out var residentialDestination))
        {
            if(residentialDestination != null && residentialDestination.Contains(targetName, StringComparison.OrdinalIgnoreCase))
            {
                TaskAethernetTeleport.Enqueue(residentialDestination);
            }
        }
        else
        {
            P.TaskManager.Enqueue(() =>
            {
                if(P.ActiveAetheryte == null && Utils.GetReachableWorldChangeAetheryte() != null)
                {
                    P.TaskManager.InsertMulti([
                        new FrameDelayTask(10),
                        new(WorldChange.TargetReachableWorldChangeAetheryte),
                        new(WorldChange.LockOn),
                        new(WorldChange.EnableAutomove),
                        new(WorldChange.WaitUntilMasterAetheryteExists),
                        new(WorldChange.DisableAutomove),
                        ..waiters
                        ]);
                }
                else if(P.ActiveAetheryte == null)
                {
                    if(allowPartial && processPartial())
                    {
                        return;
                    }
                    if(allowTpFallback)
                    {
                        P.TaskManager.Insert(teleportFallback);
                    }
                    else
                    {
                        DuoLog.Error("Destination could not be found");
                    }
                }
                return;
            }, $"ConditionalLockonTask");

        }

        // 框架執行緒上的任務。暫時性的不能傳送（沒有角色、動畫鎖、移動／詠唱中等）最多等 TpFallbackWaitMs，
        // 不當成「找不到目的地」；其他拒絕與等太久都照舊交給 EnqueueTeleport（記錄原因並在聊天欄報錯）。
        bool teleportFallback()
        {
            if(!TeleportService.CanTeleport(out var err, out var status) && (status == 0 || TeleportRefusalWatch.IsTransient(status)))
            {
                var now = Environment.TickCount64;
                if(tpWaitStartedAt < 0) tpWaitStartedAt = now;
                if(now - tpWaitStartedAt < TpFallbackWaitMs)
                {
                    if(TravelDiag.ShouldLog($"TpFallback.wait.{status}"))
                    {
                        PluginLog.Information($"[Teleport] 目的地「{targetName}」改用傳送，先等暫時狀態解除：{err}。");
                    }
                    return false;
                }
            }
            if(!Utils.EnqueueTeleport(targetName, null))
            {
                DuoLog.Error("Destination could not be found");
            }
            return true;
        }

        bool processPartial()
        {
            PluginLog.Debug($"Processing partial command");
            foreach(var x in S.Data.DataStore.Aetherytes)
            {
                foreach(var a in (TinyAetheryte[])[x.Key, .. x.Value])
                {
                    if(a.Name.Contains(targetName, StringComparison.OrdinalIgnoreCase))
                    {
                        ChatQueue.Green($"[Lifestream] Destination: {ExcelTerritoryHelper.GetName(x.Key.TerritoryType)} - {a.Name}");
                        P.TaskManager.BeginStack();
                        try
                        {
                            TaskAetheryteAethernetTeleport.Enqueue(x.Key.ID, a.ID);
                        }
                        catch(Exception e)
                        {
                            e.Log();
                        }
                        P.TaskManager.InsertStack();
                        return true;
                    }
                }
            }
            return false;
        }

        void process()
        {
            var master = Utils.GetMaster();
            // 先比完全相同（含改名）：「陸行鳥廣場」是「陸行鳥廣場（寵物廣場）」的子字串，只比部分會依順序或收藏傳錯點。
            var exact = AethernetNameRules.PickExact((TinyAetheryte[])[master, .. S.Data.DataStore.Aetherytes[master]],
                x => x.Name, x => C.Renames.TryGetValue(x.ID, out var rename) ? rename : null, x => P.ActiveAetheryte == x,
                targetName, out var exactHit);
            if(exact == AethernetNameRules.ExactPick.AlreadyHere)
            {
                PluginLog.Information($"[Aethernet] 「{targetName}」完全相同的就是目前所在的 {exactHit.Name}({exactHit.ID})，不傳送。");
                Notify.Info("You are already at ??.".Loc(exactHit.Name));
                return;
            }
            if(exact == AethernetNameRules.ExactPick.Teleport)
            {
                P.TaskManager.BeginStack();
                TaskRemoveAfkStatus.Enqueue();
                TaskAethernetTeleport.Enqueue(exactHit);
                P.TaskManager.InsertStack();
                return;
            }
            {
                if(P.ActiveAetheryte != master)
                {
                    var name = master.Name;
                    if(name.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName) || C.Renames.TryGetValue(master.ID, out var value) && value.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName))
                    {
                        P.TaskManager.BeginStack();
                        TaskRemoveAfkStatus.Enqueue();
                        TaskAethernetTeleport.Enqueue(master);
                        P.TaskManager.InsertStack();
                        return;
                    }
                }
            }

            foreach(var x in S.Data.DataStore.Aetherytes[master])
            {
                if(P.ActiveAetheryte != x)
                {
                    var name = x.Name;
                    if(name.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName) || C.Renames.TryGetValue(x.ID, out var value) && value.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName))
                    {
                        P.TaskManager.BeginStack();
                        TaskRemoveAfkStatus.Enqueue();
                        TaskAethernetTeleport.Enqueue(x);
                        P.TaskManager.InsertStack();
                        return;
                    }
                }
            }

            if(P.ActiveAetheryte.Value.ID == 70 && C.Firmament)
            {
                // 也接受在地化名稱(例如 /li 蒼天街)
                if(((string[])["Firmament", "Firmament".Loc()]).Any(n => n.ContainsAny(StringComparison.OrdinalIgnoreCase, targetName)))
                {
                    P.TaskManager.InsertStack(() =>
                    {
                        TaskRemoveAfkStatus.Enqueue();
                        TaskFirmanentTeleport.Enqueue();
                    });
                    return;
                }
            }

            // 比照蒼天街:站在「最佳威兔洞」(175)旁時 /li 渴望灣、/li 法恩娜 直達
            if(P.ActiveAetheryte.Value.ID == TaskAetheryteAethernetTeleport.SinusArdorumRootAetheryteId && (C.SinusArdorum || C.Phaenna))
            {
                var gateway = MatchCosmicGatewayName(targetName, C.SinusArdorum, C.Phaenna, "Sinus Ardorum".Loc(), "Phaenna".Loc());
                if(gateway == TaskAetheryteAethernetTeleport.SinusArdorumAethernetId)
                {
                    // 解鎖行星法恩娜後選單不再有「前往渴望灣」⇒ 同樣走玄關路線（選單沒有就改走入口物件、沒到就中止佇列）。
                    PluginLog.Information($"[Gateway] 「{targetName}」比對到渴望灣，走與 /li cosmic 相同的直達流程。");
                    P.TaskManager.InsertStack(() => TaskAetheryteAethernetTeleport.Enqueue(TaskAetheryteAethernetTeleport.SinusArdorumRootAetheryteId, TaskAetheryteAethernetTeleport.SinusArdorumAethernetId));
                    return;
                }
                if(gateway == TaskAetheryteAethernetTeleport.PhaennaAethernetId)
                {
                    // 走玄關路線（含未解鎖判定、沒到就中止佇列）；離席移除由該流程自己排。
                    PluginLog.Information($"[Gateway] 「{targetName}」比對到行星法恩娜，走最佳威兔洞的選單。");
                    P.TaskManager.InsertStack(() => TaskAetheryteAethernetTeleport.Enqueue(TaskAetheryteAethernetTeleport.SinusArdorumRootAetheryteId, TaskAetheryteAethernetTeleport.PhaennaAethernetId));
                    return;
                }
            }

            if(allowPartial && processPartial())
            {
                return;
            }

            if(allowTpFallback)
            {
                P.TaskManager.Insert(teleportFallback);
                return;
            }

            Notify.Error($"No destination {targetName} found");
            return;
        }
    }
}
