using ECommons.ExcelServices;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.Interop;
using System.Runtime.CompilerServices;

namespace Lifestream.Game;

/// <summary>
/// 選角畫面每幀把角色清單抄進 <c>Config.CharaMap</c>（值＝「名字@原始伺服器」）。
/// 契約：結果與「每幀逐筆 <c>map[cid] = $"{NameString}@{伺服器名}"</c>」完全相同；值已相同的那筆不重組字串，清單沒變時每幀不配置。
/// 只在主執行緒呼叫、每次現讀代理人，不保存任何指標。
/// </summary>
internal static unsafe class CharaMapLobbySync
{
    // 伺服器名來自靜態資料表，同一個 id 的答案不會變；連查不到的 null 也記住。
    private static readonly Dictionary<uint, string> WorldNames = [];

    public static void Tick(Dictionary<ulong, string> map)
    {
        // 與 ECommons 的 AddonMaster._CharaSelectListMenu.Characters 同一道防護：取得器要靠的位址沒解出時它會擲例外。
        var agent = CSFramework.StaticAddressPointers.ppInstance != null
            && CSFramework.MemberFunctionPointers.GetUIModule != null
            && AgentModule.MemberFunctionPointers.GetAgentByInternalId != null
            ? AgentLobby.Instance() : null;
        if(agent == null) return;
        Apply(map, agent->LobbyData.CharaSelectEntries.AsSpan(), WorldName);
    }

    private static string WorldName(uint id)
    {
        if(!WorldNames.TryGetValue(id, out var name))
        {
            name = ExcelWorldHelper.GetName(id);
            WorldNames[id] = name;
        }
        return name;
    }

    internal static void Apply(Dictionary<ulong, string> map, ReadOnlySpan<Pointer<CharaSelectCharacterEntry>> entries, Func<uint, string> worldName)
    {
        foreach(var p in entries)
        {
            var e = p.Value;
            if(e == null) continue;
            var world = worldName(e->HomeWorldId);
            // 與產生器的 NameString 取同一段位元組（讀到 NUL 為止）。
            var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)Unsafe.AsPointer(ref e->Name[0]));
            if(map.TryGetValue(e->ContentId, out var current) && Matches(current, name, world)) continue;
            map[e->ContentId] = $"{e->NameString}@{world}";
        }
    }

    private static bool Matches(string current, ReadOnlySpan<byte> nameUtf8, string world)
    {
        if(current == null || nameUtf8.Length > 256) return false;
        Span<char> buf = stackalloc char[nameUtf8.Length];
        var n = Encoding.UTF8.GetChars(nameUtf8, buf);
        var w = world ?? "";
        return current.Length == n + 1 + w.Length
            && current[n] == '@'
            && current.AsSpan(0, n).SequenceEqual(buf[..n])
            && current.AsSpan(n + 1).SequenceEqual(w);
    }
}
