using ECommons.EzIpcManager;

namespace Lifestream.IPC;
#pragma warning disable CS8632
public class VnavmeshIPC
{
    [EzIPC("Nav.IsReady", wrapper: SafeWrapper.None)] private readonly Func<bool> IsReadyNoWrapper;
    public bool? IsReady()
    {
        try
        {
            return IsReadyNoWrapper();
        }
        catch(Exception e)
        {
            DuoLog.Error($"Vnavmesh not found, navigation failed");
            e.LogInternal();
            return null;
        }
    }
    [EzIPC("Nav.%m")] public readonly Func<float> BuildProgress;
    [EzIPC("Nav.%m")] public readonly Func<bool> Reload;
    [EzIPC("Nav.%m")] public readonly Func<bool> Rebuild;
    /// <summary>
    /// Vector3 from, Vector3 to, bool fly
    /// </summary>
    [EzIPC("Nav.%m")] public readonly Func<Vector3, Vector3, bool, Task<List<Vector3>>> Pathfind;

    [EzIPC("SimpleMove.%m")] public readonly Func<Vector3, bool, bool> PathfindAndMoveTo;
    [EzIPC("SimpleMove.%m")] public readonly Func<bool> PathfindInProgress;

    [EzIPC("Nav.%m")] public readonly Action PathfindCancelAll;
    [EzIPC("Path.%m")] public readonly Action Stop;
    [EzIPC("Path.%m")] public readonly Func<bool> IsRunning;

    /// <summary>
    /// Vector3 p, float halfExtentXZ, float halfExtentY
    /// </summary>
    [EzIPC("Query.Mesh.%m")] public readonly Func<Vector3, float, float, Vector3?> NearestPoint;
    /// <summary>
    /// Vector3 p, bool allowUnlandable, float halfExtentXZ
    /// </summary>
    [EzIPC("Query.Mesh.%m")] public readonly Func<Vector3, bool, float, Vector3?> PointOnFloor;

    private Dalamud.Plugin.Ipc.ICallGateSubscriber<int> NoProgressMsSubscriber;

    /// <summary>
    /// 目前路徑距上次前進超過 1 碼的毫秒數；vnav 認定可以不動、沒有路徑、讀不到都回 0。只在框架執行緒呼叫。
    /// 刻意不經 EzIPC：舊版 vnav 沒這支時在這裡接住當 0（＝改動前的行為），不讓例外往外冒。
    /// </summary>
    public int NoProgressMs()
    {
        try
        {
            NoProgressMsSubscriber ??= Svc.PluginInterface.GetIpcSubscriber<int>("vnavmesh.Path.NoProgressMs");
            return NoProgressMsSubscriber.InvokeFunc();
        }
        catch(Dalamud.Plugin.Ipc.Exceptions.IpcError)
        {
            return 0;
        }
        catch(System.Reflection.TargetInvocationException)
        {
            return 0;
        }
    }

    public VnavmeshIPC()
    {
        ECommonsMain.ReducedLogging = true;
        EzIPC.Init(this, "vnavmesh", SafeWrapper.AnyException);
        ECommonsMain.ReducedLogging = false;
    }
}
