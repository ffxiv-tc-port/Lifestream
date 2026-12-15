using ECommons.Automation;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lifestream.Data;
using Action = Lumina.Excel.Sheets.Action;

namespace Lifestream.Tasks.Utility;
public static unsafe class TaskMoveToHouse
{
    public static void Enqueue(PlotInfo info, bool includeFirst)
    {
        P.TaskManager.EnqueueMulti(
            new(() => UseSprint(distance: PathLength(includeFirst ? info.Path : info.Path.Skip(1)))),
            new(() => LoadPath(info, includeFirst), "LoadPath"),
            new(WaitUntilPathCompleted, TaskSettings.Timeout5M),
            C.AutoDismount?new(Utils.DismountIfNeeded):null
            );
    }

    /// <param name="mount">null＝照「自動移動時使用坐騎」設定。</param>
    /// <param name="distance">這次要走的距離（米）；null＝不知道，照舊每次都放。</param>
    public static bool? UseSprint(bool? mount = null, float? distance = null)
    {
        if(Player.IsAnimationLocked) return false;
        if(mount ?? C.UseMount)
        {
            if(!TaskMount.MountIfCan())
            {
                return false;
            }
        }
        if(!C.UseSprintPeloton && !C.UsePeloton) return true;
        if(Player.Object.StatusList.Any(x => x.StatusId.EqualsAny<uint>(50, 1199, 4209)))
        {
            PluginLog.Information("[Sprint] 移動前加速：沒放——身上已有加速狀態（衝刺／速行等）。");
            return true;
        }
        List<uint> abilities = [];
        if(C.UseSprintPeloton)
        {
            // 只擋衝刺：它冷卻 60 秒，短路線放掉之後下一段長路線常遇到冷卻；速行冷卻短，照放。
            if(distance is { } d && d < C.SprintMinDistance)
                PluginLog.Information($"[Sprint] 移動前加速：衝刺沒放——距離 {d:F1} 米 < 設定 {C.SprintMinDistance:F0} 米。");
            else
                abilities.Add(3);
        }
        if(C.UsePeloton) abilities.Add(7557);
        if(abilities.Count == 0) return true;
        var am = ActionManager.Instance();
        foreach(var ability in abilities)
        {
            if(am->GetActionStatus(ActionType.Action, ability) == 0)
            {
                if(EzThrottler.Throttle("ExecSpritAction"))
                {
                    var name = Svc.Data.GetExcelSheet<Action>().GetRow(ability).Name.GetText();
                    Chat.ExecuteCommand($"/action \"{name}\"");
                    PluginLog.Information($"[Sprint] 移動前加速：送出「{name}」（距離 {(distance is { } dd ? $"{dd:F1} 米" : "未知")}）。");
                    return true;
                }
            }
        }
        LogSprintNotSent(am, abilities);
        return true;
    }

    /// <summary>只寫 log：每個技能的遊戲動作狀態碼與冷卻剩餘秒數（0＝可用但被 0.5 秒節流擋下）。</summary>
    private static void LogSprintNotSent(ActionManager* am, List<uint> abilities)
    {
        var parts = new List<string>(abilities.Count);
        foreach(var a in abilities)
        {
            var status = am->GetActionStatus(ActionType.Action, a);
            var remain = am->GetRecastTime(ActionType.Action, a) - am->GetRecastTimeElapsed(ActionType.Action, a);
            parts.Add($"技能 {a} 狀態 {status}、冷卻剩 {Math.Max(0f, remain):F1} 秒");
        }
        PluginLog.Information($"[Sprint] 移動前加速：沒放——{string.Join("；", parts)}。");
    }

    /// <summary>從角色目前位置依序走過各點的水平總長（米）；沒有點或角色不在回 null。</summary>
    public static float? PathLength(IEnumerable<Vector3> points)
    {
        if(points == null || !Player.Available) return null;
        var prev = Player.Position;
        var length = 0f;
        var any = false;
        foreach(var p in points)
        {
            length += Vector2.Distance(new(prev.X, prev.Z), new(p.X, p.Z));
            prev = p;
            any = true;
        }
        return any ? length : null;
    }

    public static bool? LoadPath(PlotInfo info, bool includeFirst)
    {
        if(info.Path.Count == 0) return null;
        P.FollowPath.Stop();
        P.FollowPath.Move([.. info.Path], true);
        if(!includeFirst) P.FollowPath.RemoveFirst();
        return true;
    }

    public static bool WaitUntilPathCompleted() => P.FollowPath.Waypoints.Count == 0;
}
