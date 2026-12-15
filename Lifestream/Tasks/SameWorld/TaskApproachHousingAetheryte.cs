using Dalamud.Game.ClientState.Objects.Enums;
using ECommons.Automation;
using ECommons.ExcelServices.TerritoryEnumeration;
using ECommons.GameHelpers;
using ECommons.Throttlers;
using Lifestream.Schedulers;
using Lifestream.Tasks.Utility;

namespace Lifestream.Tasks.SameWorld;
public static class TaskApproachHousingAetheryte
{
    public static readonly (Vector3 Pos, float Distance) EmpyreumIMP = (new Vector3(20.540209f, -15.2f, 179.47063f), 29.78f);
    public static readonly (Vector3 Pos, float Distance) LavenderIMP = (new Vector3(3.1033986f, 2.8884888f, 191.80864f), 9.35f);
    public static readonly (Vector3 Pos, float Distance) ShiroIMP = (new Vector3(-103.11274f, 2.02f, 129.29942f), 8f);
    public static void Enqueue()
    {
        P.TaskManager.EnqueueMulti(
            C.WaitForScreenReady ? new(Utils.WaitForScreen) : null,
            new(() => TaskMoveToHouse.UseSprint(false, ApproachDistance())),
            new(MoveIMP),
            new(WaitUntilArrivesAtIMP),
            new(TargetNearestShard),
            new(WorldChange.LockOn),
            new(WorldChange.EnableAutomove),
            new(() => S.Data.ResidentialAethernet.ActiveAetheryte != null, "Wait until residential aetheryte exists"),
            new(WorldChange.DisableAutomove)
            );
    }

    public static void MoveIMP()
    {
        if(P.Territory.EqualsAny(ResidentalAreas.Empyreum))
        {
            P.FollowPath.Move([EmpyreumIMP.Pos], true);
        }
        else if(P.Territory.EqualsAny(ResidentalAreas.Shirogane, ResidentalAreas.The_Lavender_Beds))
        {
            Movement.AutomoveOwner.On();
        }
    }

    public static bool WaitUntilArrivesAtIMP()
    {
        if(P.Territory == ResidentalAreas.Empyreum)
        {
            return !P.FollowPath.Waypoints.Any();
        }
        if(P.Territory == ResidentalAreas.The_Lavender_Beds)
        {
            return Svc.Objects.Any(x => Utils.AethernetShards.Contains(x.BaseId) && Vector3.Distance(Player.Object.Position, x.Position) < LavenderIMP.Distance);
        }
        if(P.Territory == ResidentalAreas.Shirogane)
        {
            return Player.Object.Position.Z < 128f;
        }
        return true;
    }

    //public static bool WaitUntilMovementStopped() => P.FollowPath.Waypoints.Count == 0;

    /// <summary>
    /// 這段要走的距離（米）：到最近的城內乙太之晶的直線距離，穹頂皓天先繞固定點再過去。
    /// 找不到乙太之晶回 null（照舊放衝刺）。每次呼叫重查物件表、不保存物件。
    /// </summary>
    private static float? ApproachDistance()
    {
        if(!Player.Available) return null;
        var me = Player.Object.Position;
        Vector3? shard = null;
        foreach(var x in Svc.Objects)
        {
            if(!Utils.AethernetShards.Contains(x.BaseId) || x.ObjectKind != ObjectKind.EventObj) continue;
            if(shard == null || Vector3.Distance(me, x.Position) < Vector3.Distance(me, shard.Value)) shard = x.Position;
        }
        if(shard == null) return null;
        return TaskMoveToHouse.PathLength(P.Territory.EqualsAny(ResidentalAreas.Empyreum) ? [EmpyreumIMP.Pos, shard.Value] : [shard.Value]);
    }

    public static bool TargetNearestShard()
    {
        if(!Player.Interactable) return false;
        foreach(var x in Svc.Objects.OrderBy(z => Vector3.Distance(Player.Object.Position, z.Position)))
        {
            if(Utils.AethernetShards.Contains(x.BaseId) && x.IsTargetable && x.ObjectKind == ObjectKind.EventObj)
            {
                if(EzThrottler.Throttle("TargetNearestShard"))
                {
                    Svc.Targets.SetTarget(x);
                    return true;
                }
            }
        }
        return false;
    }
}
