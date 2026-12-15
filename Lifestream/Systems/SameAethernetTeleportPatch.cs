using Dalamud.Memory;
using System.Runtime.CompilerServices;

namespace Lifestream.Systems;

/// <summary>
/// 「允許傳送到目前所在的城內乙太之晶」記憶體修補(移植自 DailyRoutines 的 SameAethernetTeleport)。
/// 遊戲送出城內乙太之晶傳送前會比對「選的節點」與「現在站的節點」，相同就顯示 LogMessage 1478 並中止。
/// 本修補把兩個相鄰函式(A：選清單上的節點；B：上次使用地點)裡那道 jne(0x75) 改成 jmp(0xEB)，其餘檢查照舊。
/// </summary>
/// <remarks>
/// 使用者已裁決要做：送出原版客戶端不會送出的請求、伺服器反應未知、可能被視為非法用戶端行為 ⇒ 預設關、設定頁寫明風險。
/// 不變式：只寫遊戲主模組 .text 內、由 ScanAllText 換算成真實位址且命中恰好一次的位置；每次寫入前在真實位址重驗；
/// 兩處都驗過才寫(不做半套)；還原只在位元組仍是本插件寫的 0xEB 時才寫回。Enable／Disable 只在框架執行緒呼叫，
/// 任何失敗＝不寫、記一行 Information，例外不穿出。
/// </remarks>
public static unsafe class SameAethernetTeleportPatch
{
    private const byte Jne = 0x75;
    private const byte Jmp = 0xEB;
    private const byte MovEdx = 0xBA;

    /// <summary>落點 +0x0F 是 mov edx, imm32；imm32＝被拒時顯示的 LogMessage 列(1478「此處為目前所在地。」)。</summary>
    private const int MovEdxOffset = 0x0F;
    private const uint LogSamePlace = 1478;

    /// <summary>jmp 落點起 <see cref="TargetWindow"/> 位元組內要載入 1477(尚未共鳴)：證明只略過「同一處」那一支、共鳴檢查還在。</summary>
    private const uint LogNotAttuned = 1477;
    private const int TargetWindow = 0x30;

    /// <summary>驗證最遠讀到 +2+127+窗；解析時要求整段落在 .text 內，之後的讀取不會出界。</summary>
    private const int MaxRead = 2 + sbyte.MaxValue + TargetWindow;

    private sealed class Site(string name, string signature)
    {
        public readonly string Name = name;
        public readonly string Signature = signature;
        public nint Address;
        public bool Written;
    }

    private static readonly Site[] Sites =
    [
        new("A", "75 ?? 48 8B 49 ?? 48 8B 01 FF 50 ?? 48 8B C8 BA ?? ?? ?? ?? 48 83 C4 ?? 5E 5D"),
        new("B", "75 ?? 48 8B 4E ?? 48 8B 01 FF 50 ?? 48 8B C8 BA ?? ?? ?? ?? E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 80 7D"),
    ];

    /// <summary>解析只跑一次(不論成敗)：特徵碼不會在同一場遊戲中途變好；位址在模組映像內、整場不變。</summary>
    private static bool resolveAttempted;
    private static bool resolved;
    private static bool shutDown;

    /// <summary>沒套用的原因(給設定頁)；null＝沒有問題或還沒試過。</summary>
    public static string NotAppliedReason { get; private set; }

    /// <summary>上次 Enable 發現別的程式已改成 0xEB：本插件不接手，不寫也不還原。</summary>
    public static bool PatchedElsewhere { get; private set; }

    public static bool IsApplied => Sites.All(x => x.Written);

    /// <summary>遊戲現在會不會放行「傳送到同一處」：兩處目前都是 0xEB(不論誰寫的)；沒解析過一律 false。</summary>
    public static bool GameAllowsSamePlace => resolved && Sites.All(x => *(byte*)x.Address == Jmp);

    public static bool Enable()
    {
        try
        {
            if(shutDown) return false;
            if(IsApplied) return true;
            PatchedElsewhere = false;
            if(!Resolve()) return false;

            var foundJmp = false;
            foreach(var site in Sites)
            {
                var why = Verify(site, out var isJmp);
                if(why != null) return Fail($"Site {site.Name} at 0x{site.Address:X}: {why}. Nothing was written.");
                foundJmp |= isJmp;
            }
            if(foundJmp)
            {
                PatchedElsewhere = true;
                NotAppliedReason = null;
                PluginLog.Information($"[SameAethernetTeleport] Already patched by another program (A=0x{Peek(Sites[0]):X2} B=0x{Peek(Sites[1]):X2}); Lifestream does not take over and writes nothing.");
                return false;
            }

            foreach(var site in Sites)
            {
                if(!WriteByte(site, Jne, Jmp))
                {
                    RevertOwn();
                    return Fail($"Site {site.Name} at 0x{site.Address:X} changed right before writing (now 0x{Peek(site):X2}). Nothing is left patched.");
                }
                site.Written = true;
            }
            NotAppliedReason = null;
            PluginLog.Information($"[SameAethernetTeleport] Patched A=0x{Sites[0].Address:X} B=0x{Sites[1].Address:X} (75 -> EB).");
            return true;
        }
        catch(Exception e)
        {
            // 只有受管理例外(改權限失敗等)會到這裡；已寫的收回，不留半套。
            RevertOwn();
            NotAppliedReason = $"Patching threw {e.GetType().Name}: {e.Message}";
            PluginLog.Error($"[SameAethernetTeleport] {NotAppliedReason}");
            return false;
        }
    }

    public static void Disable()
    {
        PatchedElsewhere = false;
        RevertOwn();
    }

    /// <summary>插件卸載時呼叫：之後才排進框架的 Enable 一律不寫，卸載後不會留著修補。</summary>
    public static void Shutdown()
    {
        shutDown = true;
        Disable();
    }

    private static void RevertOwn()
    {
        foreach(var site in Sites)
        {
            if(!site.Written) continue;
            try
            {
                if(WriteByte(site, Jmp, Jne))
                    PluginLog.Information($"[SameAethernetTeleport] Site {site.Name} at 0x{site.Address:X} restored (EB -> 75).");
                else
                    PluginLog.Information($"[SameAethernetTeleport] Site {site.Name} at 0x{site.Address:X} is 0x{Peek(site):X2}, not the EB Lifestream wrote; left untouched.");
                site.Written = false;
            }
            catch(Exception e)
            {
                PluginLog.Error($"[SameAethernetTeleport] FAILED to restore site {site.Name} at 0x{site.Address:X}: {e.Message}");
            }
        }
    }

    private static bool Fail(string reason)
    {
        NotAppliedReason = reason;
        PluginLog.Information($"[SameAethernetTeleport] {reason}");
        return false;
    }

    private static byte Peek(Site site) => *(byte*)site.Address;

    /// <summary>位元組仍是 <paramref name="expected"/> 才寫成 <paramref name="value"/>；不是就不寫、回 false。</summary>
    private static bool WriteByte(Site site, byte expected, byte value)
    {
        var p = (byte*)site.Address;
        if(*p != expected) return false;
        var old = MemoryHelper.ChangePermission(site.Address, 1, MemoryProtection.ExecuteReadWrite);
        try
        {
            *p = value;
        }
        finally
        {
            MemoryHelper.ChangePermission(site.Address, 1, old);
            FlushInstructionCache(GetCurrentProcess(), site.Address, 1);
        }
        return true;
    }

    /// <summary>回 null＝三項都符合；否則回不符的那一項。<paramref name="isJmp"/>＝目前已是 0xEB(別人改過)。</summary>
    private static string Verify(Site site, out bool isJmp)
    {
        var p = (byte*)site.Address;
        isJmp = p[0] == Jmp;
        if(p[0] != Jne && !isJmp) return $"opcode is 0x{p[0]:X2}, expected 75 (jne)";
        if(p[MovEdxOffset] != MovEdx) return $"+0x{MovEdxOffset:X} is 0x{p[MovEdxOffset]:X2}, expected BA (mov edx)";
        var imm = Unsafe.ReadUnaligned<uint>(p + MovEdxOffset + 1);
        if(imm != LogSamePlace) return $"refused branch loads message {imm}, expected {LogSamePlace}";
        var rel = (sbyte)p[1];
        if(2 + rel < MovEdxOffset + 5) return $"jump offset {rel} does not skip the refused branch";
        var target = p + 2 + rel;
        for(var i = 0; i <= TargetWindow - 5; i++)
        {
            if(target[i] == MovEdx && Unsafe.ReadUnaligned<uint>(target + i + 1) == LogNotAttuned) return null;
        }
        return $"jump target +0x{2 + rel:X} has no 'not attuned' ({LogNotAttuned}) check within 0x{TargetWindow:X} bytes";
    }

    private static bool Resolve()
    {
        if(resolveAttempted) return resolved;
        resolveAttempted = true;

        var scanner = Svc.SigScanner;
        var moduleBase = scanner.Module.BaseAddress;
        var moduleEnd = moduleBase + scanner.Module.ModuleMemorySize;
        var textStart = moduleBase + (nint)scanner.TextSectionOffset;
        var textEnd = textStart + scanner.TextSectionSize;
        if(moduleBase == nint.Zero || scanner.TextSectionSize <= MaxRead || textStart <= moduleBase || textEnd > moduleEnd)
            return Fail($"Could not determine the game's code section (module 0x{moduleBase:X} size 0x{scanner.Module.ModuleMemorySize:X}, .text +0x{scanner.TextSectionOffset:X} size 0x{scanner.TextSectionSize:X}).");

        foreach(var site in Sites)
        {
            // ScanAllText 掃 Dalamud 的模組複本、回傳前換算成遊戲真實位址；TextSectionBase／SearchBase 是複本，寫了不生效。
            var hits = scanner.ScanAllText(site.Signature);
            PluginLog.Information($"[SameAethernetTeleport] Signature {site.Name}: {hits.Length} match(es) in .text"
                + (hits.Length > 0 ? $" [{string.Join(", ", hits.Take(8).Select(x => $"0x{x:X}"))}]" : ""));
            if(hits.Length != 1)
                return Fail($"Signature {site.Name} matched {hits.Length} times (expected exactly 1) - patch not applied.");
            var addr = hits[0];
            if(addr < textStart || addr > textEnd - MaxRead)
                return Fail($"Signature {site.Name} resolved to 0x{addr:X}, outside the game's code section 0x{textStart:X}..0x{textEnd:X} - patch not applied.");
            site.Address = addr;
        }

        resolved = true;
        PluginLog.Information($"[SameAethernetTeleport] Resolved A=0x{Sites[0].Address:X} B=0x{Sites[1].Address:X} (module 0x{moduleBase:X}, delta 0x{Math.Abs(Sites[1].Address - Sites[0].Address):X}).");
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern int FlushInstructionCache(nint hProcess, nint lpBaseAddress, nuint dwSize);
}
