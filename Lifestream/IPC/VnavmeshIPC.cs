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

    // 連通查詢（vnavmesh 7.30.0.19 起）；型別與提供端逐字一致。刻意不經 EzIPC：AnyException 失敗回 default，
    // IsConnected 的 0 會被當成「走不到」。沒有這兩支（舊版、沒裝、型別不符）＝回 false，呼叫端照舊做法。
    private Dalamud.Plugin.Ipc.ICallGateSubscriber<Vector3, Vector3, float, float, int> IsConnectedSubscriber;
    private Dalamud.Plugin.Ipc.ICallGateSubscriber<Vector3, Vector3, float, Vector3?> ReachablePointNearSubscriber;
    private long ReachQueryRetryAt;
    private bool ReachQueryFallbackLogged;
    private const int ReachQueryRetryMs = 60000;

    /// <summary>Query.Mesh.IsConnected：<paramref name="result"/> 1 走得到、0 走不到、-1 不知道。回 false＝端點不可用。只在框架執行緒呼叫。</summary>
    public bool TryIsConnected(Vector3 from, Vector3 to, float halfExtentXZ, float halfExtentY, out int result)
    {
        result = -1;
        if(Environment.TickCount64 < ReachQueryRetryAt) return false;
        try
        {
            IsConnectedSubscriber ??= Svc.PluginInterface.GetIpcSubscriber<Vector3, Vector3, float, float, int>("vnavmesh.Query.Mesh.IsConnected");
            result = IsConnectedSubscriber.InvokeFunc(from, to, halfExtentXZ, halfExtentY);
            return true;
        }
        catch(Exception e) when(e is Dalamud.Plugin.Ipc.Exceptions.IpcError or System.Reflection.TargetInvocationException)
        {
            OnReachQueryUnavailable(e);
            return false;
        }
    }

    /// <summary>
    /// Query.Mesh.ReachablePointNear：<paramref name="result"/> null＝半徑內沒有 from 走得到的點（或沒有網格）；
    /// 連通索引還在建時提供端照回 PointOnFloor 的結果。回 false＝端點不可用。只在框架執行緒呼叫。
    /// </summary>
    public bool TryReachablePointNear(Vector3 target, Vector3 from, float radiusXZ, out Vector3? result)
    {
        result = null;
        if(Environment.TickCount64 < ReachQueryRetryAt) return false;
        try
        {
            ReachablePointNearSubscriber ??= Svc.PluginInterface.GetIpcSubscriber<Vector3, Vector3, float, Vector3?>("vnavmesh.Query.Mesh.ReachablePointNear");
            result = ReachablePointNearSubscriber.InvokeFunc(target, from, radiusXZ);
            return true;
        }
        catch(Exception e) when(e is Dalamud.Plugin.Ipc.Exceptions.IpcError or System.Reflection.TargetInvocationException)
        {
            OnReachQueryUnavailable(e);
            return false;
        }
    }

    // 一分鐘重探一次，中途更新 vnavmesh 不必重開遊戲。
    private void OnReachQueryUnavailable(Exception e)
    {
        ReachQueryRetryAt = Environment.TickCount64 + ReachQueryRetryMs;
        if(ReachQueryFallbackLogged) return;
        ReachQueryFallbackLogged = true;
        PluginLog.Information($"[Goto] vnavmesh 沒有連通查詢端點（沒裝、版本早於 7.30.0.19，或型別不符：{e.GetType().Name}），落點照舊不檢查走不走得到。");
    }

    public VnavmeshIPC()
    {
        ECommonsMain.ReducedLogging = true;
        EzIPC.Init(this, "vnavmesh", SafeWrapper.AnyException);
        ECommonsMain.ReducedLogging = false;
    }
}
