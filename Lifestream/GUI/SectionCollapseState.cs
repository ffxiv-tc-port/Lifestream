using NightmareUI.PrimaryUI;

namespace Lifestream.GUI;

/// <summary>
/// 讓 NightmareUI 的可收合區段跨場記住開合，存在 <see cref="Data.Config.ExpandedSettingsSections"/>（以英文原名為鍵）。
/// NightmareUI 把開合放在視窗的 ImGui 狀態儲存區，鍵＝表格 ID 底下的「名稱+NuiSection」；
/// 這裡在 Draw 前照同一算法寫入設定值、Draw 後讀回點擊結果，不必改共用的 NightmareUI。
/// 契約：同一幀內同一個 builder 只能建一次、Draw 一次；區段之間不可有 PushID。
/// </summary>
internal sealed class SectionCollapseState(HashSet<string> expanded)
{
    private static bool MismatchLogged;

    private readonly HashSet<string> Expanded = expanded;
    private readonly List<(string Key, string Label)> Registered = [];
    private readonly HashSet<string> BodyDrawn = [];

    internal void Register(string key, string label) => Registered.Add((key, label));
    internal void MarkBodyDrawn(string key) => BodyDrawn.Add(key);

    internal void Draw(NuiBuilder builder)
    {
        var storage = ImGui.GetStateStorage();
        var keys = new uint[Registered.Count];
        for(var i = 0; i < Registered.Count; i++)
        {
            keys[i] = StorageKey(Registered[i].Label);
            storage.SetBool(keys[i], Expanded.Contains(Registered[i].Key));
        }
        builder.Draw();
        var isOpen = new bool[Registered.Count];
        for(var i = 0; i < Registered.Count; i++)
        {
            isOpen[i] = storage.GetBool(keys[i]);
            // 內容畫了、算出來的鍵卻是關的＝鍵算錯；此時整批不寫回設定，退回 NightmareUI 的本場記憶。
            if(BodyDrawn.Contains(Registered[i].Key) && !isOpen[i])
            {
                if(!MismatchLogged)
                {
                    MismatchLogged = true;
                    PluginLog.Information($"[SectionCollapse] state key mismatch for settings section \"{Registered[i].Key}\"; open/close state will not be remembered");
                }
                return;
            }
        }
        for(var i = 0; i < Registered.Count; i++)
        {
            if(isOpen[i]) Expanded.Add(Registered[i].Key);
            else Expanded.Remove(Registered[i].Key);
        }
    }

    // 必須和 Section.Draw 一致：BeginTable(label) 以 GetID(label) 為表格 ID 並 PushOverrideID，裡面再 GetID(label+"NuiSection")。
    private static uint StorageKey(string label)
    {
        var tableId = ImGui.GetID(label);
        ImGuiP.PushOverrideID(tableId);
        try
        {
            return ImGui.GetID(label + "NuiSection");
        }
        finally
        {
            ImGui.PopID();
        }
    }
}

internal static class SectionCollapseExtensions
{
    internal static NuiBuilder CollapsibleSection(this NuiBuilder builder, SectionCollapseState state, string englishName)
    {
        var label = englishName.Loc();
        state.Register(englishName, label);
        return builder.Section(label, null, true).Widget(() => state.MarkBodyDrawn(englishName));
    }

    internal static void Draw(this NuiBuilder builder, SectionCollapseState state) => state.Draw(builder);
}
