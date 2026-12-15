using AutoRetainerAPI;
using Dalamud.Game.Gui.Dtr;
using ECommons.Automation;
using ECommons.Automation.NeoTaskManager;
using Callback = ECommons.Automation.Callback;
using ECommons.ChatMethods;
using ECommons.Configuration;
using ECommons.Events;
using ECommons.ExcelServices;
using ECommons.GameHelpers;
using ECommons.MathHelpers;
using ECommons.SimpleGui;
using ECommons.Singletons;
using ECommons.Throttlers;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lifestream.Data;
using Lifestream.Enums;
using Lifestream.Game;
using Lifestream.GUI;
using Lifestream.GUI.Windows;
using Lifestream.IPC;
using Lifestream.Movement;
using Lifestream.Schedulers;
using Lifestream.Services;
using Lifestream.Systems;
using Lifestream.Systems.Custom;
using Lifestream.Systems.Legacy;
using Lifestream.Systems.Residential;
using Lifestream.Tasks;
using Lifestream.Tasks.CrossDC;
using Lifestream.Tasks.CrossWorld;
using Lifestream.Tasks.SameWorld;
using Lifestream.Tasks.Shortcuts;
using Lifestream.Tasks.Utility;
using Lumina.Excel.Sheets;
using NotificationMasterAPI;
using GrandCompany = ECommons.ExcelServices.GrandCompany;

namespace Lifestream;

public unsafe class Lifestream : IDalamudPlugin
{
    public string Name => "Lifestream";
    internal static Lifestream P;
    internal static Config C => P.Config;
    private Config Config;

    internal TinyAetheryte? ActiveAetheryte = null;
    internal AutoRetainerApi AutoRetainerApi;
    internal uint Territory => TerritoryWatcher.GetRealTerritoryType();
    internal NotificationMasterApi NotificationMasterApi;

    public TaskManager TaskManager;

    internal FollowPath followPath = null;
    public static IDtrBarEntry? Entry;

    public FollowPath FollowPath
    {
        get
        {
            followPath ??= new();
            return followPath;
        }
    }
    public bool DisableHousePathData = false;
    public CharaSelectOverlay CharaSelectOverlay;

    public Lifestream(IDalamudPluginInterface pluginInterface)
    {
        P = this;
        ECommonsMain.Init(pluginInterface, this, Module.SplatoonAPI);
        // 讓「呼叫了對方沒有的 IPC 方法」不再完全靜默。
        // 訂閱越早越好：事件只在 IPC **呼叫**當下才被查閱，在這裡訂閱就涵蓋往後所有呼叫。
        EzIpcFailureLog.Enable();
        ChatQueue.Enable();
        ECommons.LanguageHelpers.Localization.Init("ChineseTraditional");
#if CUSTOMCS
        PluginLog.Warning($"Using custom FFXIVClientStructs");
        var gameVersion = DalamudReflector.TryGetDalamudStartInfo(out var ver) ? ver.GameVersion.ToString() : "unknown";
        InteropGenerator.Runtime.Resolver.GetInstance.Setup(Svc.SigScanner.SearchBase, gameVersion, new(Svc.PluginInterface.ConfigDirectory.FullName + "/cs.json"));
        FFXIVClientStructs.Interop.Generated.Addresses.Register();
        InteropGenerator.Runtime.Resolver.GetInstance.Resolve();
#endif
        new TickScheduler(delegate
        {
            // 按窗守衛的幀時鐘排在本外掛所有 Framework.Update 處理常式(含 TaskManager)前面。
            AddonPressGuard.EnsureWatching();
            TerritoryWatcher.Initialize();
            Config = EzConfig.Init<Config>();
            Utils.CheckConfigMigration();
            // 「允許傳送到目前所在的城內乙太之晶」記憶體修補：預設關；驗證不過＝不寫、記一行 Information，不影響其餘功能。
            if(Config.SameAethernetTeleport) GenericHelpers.Safe(() => SameAethernetTeleportPatch.Enable());
            ImGuiStackWatch.AttachBefore();
            EzConfigGui.Init(MainGui.Draw);
            ImGuiStackWatch.AttachAfter();
            // TaskTimeoutLog.Attach()：逾時時多印一行「是哪一步逾時」的 Warning，
            // 並蓋掉 ECommons 那行完全匿名的（它擲的 TaskTimeoutException 連 Message 都沒有）。
            // showDebug: true 照舊：帶名字的那一行是 Debug 級，會被噪音淹沒，
            // 這裡補的是 Warning 級。理由與限制寫在 TaskTimeoutLog 的註解裡。
            TaskManager = TaskTimeoutLog.Attach(new(new(showDebug: true)), "Lifestream");
            TravelDiag.Enable(TaskManager);
            CharaSelectOverlay = new();
            EzConfigGui.WindowSystem.AddWindow(CharaSelectOverlay);
            EzCmd.Add("/lifestream", ProcessCommand, null);
            EzCmd.Add("/li", ProcessCommand, "\n" + Lang.Help);
            ProperOnLogin.RegisterAvailable(() =>
            {
                Config.CharaMap[Player.CID] = Player.NameWithWorld;
            });
            Svc.Framework.Update += Framework_Update;
            Svc.Toasts.ErrorToast += Toasts_ErrorToast;
            AutoRetainerApi = new();
            NotificationMasterApi = new(Svc.PluginInterface);
            SingletonServiceManager.Initialize(typeof(Service));
        });
    }

    private void Toasts_ErrorToast(ref Dalamud.Game.Text.SeStringHandling.SeString message, ref bool isHandled)
    {
        if(!Svc.ClientState.IsLoggedIn)
        {
            //430	60	8	0	False	Please wait and try logging in later.
            if(message.GetText().Trim() == Svc.Data.GetExcelSheet<LogMessage>().GetRow(430).Text.GetText().Trim())
            {
                PluginLog.Warning($"CharaSelectListMenuError encountered");
                EzThrottler.Throttle("CharaSelectListMenuError", 2.Minutes(), true);
            }
        }
    }

    /// <summary>
    /// <c>/li</c> / <c>/lifestream</c> 的指令進入點(使用者主動輸入的那條路)。
    /// </summary>
    /// <remarks>
    /// 這一層只做一件事：這次指令真的排出了任務時，在佇列尾端補上「抵達提醒」哨兵
    /// (<see cref="TaskAnnounceArrival"/>)。實際的指令處理在
    /// <see cref="ProcessCommandInternal"/>。
    /// <para>
    /// 📌 別的外掛透過 IPC <c>ExecuteCommand</c> 驅動時走的是 <see cref="ProcessCommandInternal"/>，
    /// 不會出聲 —— 那不是使用者主動下的指令。
    /// ⚠️ 例外：IPC <c>GoToMapPoint</c>（Mappy 地圖右鍵）雖然經 IPC 轉手，但來源是使用者
    /// 主動點地圖，所以在 <see cref="IPC.IPCProvider.GoToMapPoint"/> 裡自己排哨兵。
    /// </para>
    /// </remarks>
    internal void ProcessCommand(string command, string arguments)
    {
        var queuedBefore = TaskManager.NumQueuedTasks;
        var outerUserCommand = InUserCommand;
        InUserCommand = true;
        NextSegmentQueued = false;
        try
        {
            ProcessCommandInternal(command, arguments);
        }
        finally
        {
            InUserCommand = outerUserCommand;
        }
        // 有第二段時哨兵由第二段的 ProcessCommand 自己掛：第一段掛的話，送第二段那一刻哨兵還在，判忙碌的入口全部拒絕。
        TaskAnnounceArrival.EnqueueIfChainStarted(queuedBefore, nextSegmentPending: NextSegmentQueued);
    }

    /// <summary>目前在使用者主動下的指令（<see cref="ProcessCommand"/>）裡；只在框架執行緒讀寫。</summary>
    private bool InUserCommand;

    /// <summary>這次指令排了「送下一段」的步驟（<see cref="ProcessAdditionalCommand"/>）。</summary>
    private bool NextSegmentQueued;

    /// <summary>參數尾端可接在空白後當第二段的指令字：內建指令與啟用中的自訂別名、通訊錄別名。</summary>
    private static IEnumerable<string> TrailingCommandWords()
        => [
            ..Utils.LifestreamNativeCommands,
            ..C.CustomAliases.Where(x => x.Enabled && x.Alias != "").Select(x => x.Alias),
            ..C.AddressBookFolders.SelectMany(x => x.Entries).Where(x => x.AliasEnabled && x.Alias != "").Select(x => x.Alias)];

    /// <summary><c>friend</c>／<c>friendhome</c>／<c>friendfc</c>／<c>friendapt</c> 後接好友名字。</summary>
    private static bool TryParseFriendEstateCommand(string arguments, out string query, out FriendEstateKind? kind)
    {
        query = null;
        kind = null;
        var space = arguments.IndexOf(' ');
        var head = space < 0 ? arguments : arguments[..space];
        if(head.EqualsIgnoreCase("friend")) kind = null;
        else if(head.EqualsIgnoreCase("friendhome")) kind = FriendEstateKind.Private;
        else if(head.EqualsIgnoreCase("friendfc")) kind = FriendEstateKind.FreeCompany;
        else if(head.EqualsIgnoreCase("friendapt")) kind = FriendEstateKind.Apartment;
        else return false;
        query = space < 0 ? "" : arguments[(space + 1)..].Trim();
        return true;
    }

    // abortSource：「stop」中止任務鏈時寫進診斷的來源；null＝使用者自己下的指令。
    internal void ProcessCommandInternal(string command, string arguments, string abortSource = null)
    {
        var splitSource = CommandSplitRules.MoveTrailingCommandToNextSegment(arguments, TrailingCommandWords());
        if(splitSource != arguments) PluginLog.Information($"[指令] 「{arguments}」尾端是指令字，切成「{splitSource}」。");
        var (primary, additionalCommand) = CommandSplitRules.Split(splitSource);
        if(arguments.StartsWith("debug TaskAetheryteAethernetTeleport "))
        {
            var args = arguments.Split(" ");
            if(args.Length == 4 && args[3] == "firmament")
            {
                args[3] = TaskAetheryteAethernetTeleport.FirmamentAethernetId.ToString();
            }
            if(args.Length != 4 || !uint.TryParse(args[2], out var a) || !uint.TryParse(args[3], out var b))
            {
                DuoLog.Error("Invalid arguments");
                return;
            }

            try
            {
                TaskAetheryteAethernetTeleport.Enqueue(a, b);
            }
            catch(Exception e)
            {
                DuoLog.Error(e.Message);
            }
        }
        else if(arguments == "debug WotsitManager clear")
        {
            S.Ipc.WotsitManager.TryClearWotsit();
            Notify.Info("WotsitManager cleared, see logs for details");
        }
        else if(arguments == "debug WotsitManager init")
        {
            S.Ipc.WotsitManager.MaybeTryInit();
            Notify.Info("WotsitManager reinitialized, see logs for details");
        }
        else if(arguments == "stop")
        {
            TravelDiag.LogAbort(abortSource ?? $"{command} stop 指令");
            Notify.Info($"Discarding {TaskManager.NumQueuedTasks + (TaskManager.IsBusy ? 1 : 0)} tasks");
            TravelStop.StopAll("stop 指令", disarmShutdown: true);
        }
        else if(arguments != "" && C.AllowCustomOverrides && ProcessCustomShortcuts(arguments))
        {
            return;
        }
        else if(arguments.Length == 1 && int.TryParse(arguments, out var val) && val.InRange(1, 9))
        {
            if(S.InstanceHandler.GetInstance() == val)
            {
                DuoLog.Warning($"Already in instance {val}");
            }
            else if(S.InstanceHandler.CanChangeInstance())
            {
                TaskChangeInstance.Enqueue(val);
            }
            else
            {
                DuoLog.Error($"Can't change instance now");
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("open", "select", "window", "w", "world", "travel"))
        {
            S.Gui.SelectWorldWindow.IsOpen = true;
        }
        else if(arguments == "auto")
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.Auto);
        }
        else if(arguments.EqualsIgnoreCaseAny("home", "house", "private"))
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.Home);
        }
        else if(arguments.EqualsIgnoreCaseAny("fc", "free", "company", "free company"))
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.FC);
        }
        else if(arguments.EqualsIgnoreCaseAny("ws", "workshop"))
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.FC, workshop: true);
        }
        else if(arguments.EqualsIgnoreCaseAny("apartment", "apt"))
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.Apartment);
        }
        else if(arguments.EqualsIgnoreCaseAny("shared"))
        {
            TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.Shared_Estate);
        }
        else if(arguments.EqualsIgnoreCaseAny("inn", "hinn") || arguments.StartsWithAny(StringComparison.OrdinalIgnoreCase, "inn ", "hinn "))
        {
            var x = arguments.Split(" ");
            int? innNum = x.Length == 1 ? null : int.Parse(x[1]) - 1;
            if(innNum != null && !innNum.Value.InRange(0, TaskPropertyShortcut.InnData.Count))
            {
                var num = 1;
                DuoLog.Warning($"Invalid inn index. Valid inns are: \n{TaskPropertyShortcut.InnData.Select(s => $"{num++} - {Utils.GetInnNameFromTerritory(s.Key)}").Print("\n")}");
            }
            else
            {
                TaskPropertyShortcut.Enqueue(TaskPropertyShortcut.PropertyType.Inn, innIndex: innNum, useSameWorld: !arguments.StartsWithAny("hinn"));
            }
        }
        else if(arguments.EqualsAny("gc", "gcc", "hc", "hcc", "fcgc", "gcfc") || arguments.StartsWithAny("gc ", "gcc ", "hc ", "hcc ", "fcgc ", "gcfc "))
        {
            var arglist = arguments.Split(" ");
            var isChest = arguments.StartsWithAny("gcc", "hcc");
            var fcgc = arguments.StartsWithAny("fcgc", "gcfc");
            var returnHome = arguments[0] == 'h';
            if(arglist.Length == 1)
            {
                TaskGCShortcut.Enqueue(null, isChest, returnHome, fcgc);
            }
            else
            {
                if(arglist[1].EqualsIgnoreCaseAny(GrandCompany.TwinAdder.ToString(), "Twin Adder", "Twin", "Adder", "TA", "A", "serpent"))
                {
                    TaskGCShortcut.Enqueue(GrandCompany.TwinAdder, isChest, returnHome, fcgc);
                }
                else if(arglist[1].EqualsIgnoreCaseAny(GrandCompany.Maelstrom.ToString(), "Mael", "S", "M", "storm", "strom"))
                {
                    TaskGCShortcut.Enqueue(GrandCompany.Maelstrom, isChest, returnHome, fcgc);
                }
                else if(arglist[1].EqualsIgnoreCaseAny(GrandCompany.ImmortalFlames.ToString(), "Immortal Flames", "Immortal", "Flames", "IF", "F", "flame"))
                {
                    TaskGCShortcut.Enqueue(GrandCompany.ImmortalFlames, isChest, returnHome, fcgc);
                }
                else if(Enum.TryParse<GrandCompany>(arglist[1], out var result))
                {
                    TaskGCShortcut.Enqueue(result, isChest, returnHome, fcgc);
                }
                else
                {
                    DuoLog.Error($"Could not parse input: {arglist[1]}");
                }
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("mb", "market"))
        {
            if(!P.TaskManager.IsBusy && Player.Interactable)
            {
                TaskMBShortcut.Enqueue();
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("island", "is", "sanctuary") || arguments.StartsWithAny("island ", "is ", "sanctuary "))
        {
            var arglist = arguments.Split(" ");
            if(arglist.Length == 1)
                TaskISShortcut.Enqueue();
            else
            {
                var name = arglist[1];
                if(S.Data.DataStore.IslandNPCs.TryGetFirst(x => x.Value.Any(y => y.Contains(name, StringComparison.OrdinalIgnoreCase)), out var npc))
                    TaskISShortcut.Enqueue(npc.Key);
                else
                    DuoLog.Error($"Could not parse input: {name}");
            }
        }
        else if(arguments.EqualsIgnoreCaseAny("cosmic", "ardorum", "moon"))
        {
            // 走乙太之光 175 的「前往渴望灣」選單項;
            // 失敗時 TaskCosmicShortcut 會自己退回舊的 StaticAlias.CosmicExploration 流程。
            EnqueueCosmicShortcutCommand(TaskCosmicShortcut.Destination.SinusArdorum);
        }
        else if(arguments.EqualsIgnoreCase("phaenna"))
        {
            EnqueueCosmicShortcutCommand(TaskCosmicShortcut.Destination.Phaenna);
        }
        else if(arguments.EqualsIgnoreCase("occult"))
        {
            if(!Utils.IsBusy())
            {
                StaticAlias.OccultCrescent.Enqueue(true);
            }
            else
            {
                Notify.Error("Lifestream is busy");
            }
        }
        else if(arguments.EqualsIgnoreCase("panel"))
        {
            // 傳送面板(搜尋/我的最愛/備註/地圖預覽)。用 Toggle：再下一次指令會關掉，
            // 跟其他外掛主視窗指令的慣例一致。
            S.Gui.TeleportPanelWindow.IsOpen = !S.Gui.TeleportPanelWindow.IsOpen;
        }
        else if(arguments.EqualsIgnoreCase("fav") || arguments.EqualsIgnoreCase("favorites") || arguments.EqualsIgnoreCase("favourites"))
        {
            // 我的最愛視窗(自訂排序/分類)。跟傳送面板一樣用 Toggle。
            S.Gui.TeleportFavoritesWindow.IsOpen = !S.Gui.TeleportFavoritesWindow.IsOpen;
        }
        else if(arguments.StartsWithAny(StringComparison.OrdinalIgnoreCase, "tp"))
        {
            var destination = primary[(primary.IndexOf("tp", StringComparison.OrdinalIgnoreCase) + 2)..].Trim();
            if(destination == null || destination == "")
            {
                DuoLog.Error($"Please type something");
            }
            else
            {
                if(!P.TaskManager.IsBusy && Player.Interactable)
                {
                    if(Utils.EnqueueTeleport(destination, additionalCommand))
                    {
                        ProcessAdditionalCommand(additionalCommand);
                    }
                }
            }
        }
        else if(arguments.EqualsIgnoreCase("goto") || arguments.StartsWith("goto ", StringComparison.OrdinalIgnoreCase))
        {
            // 自訂座標地點:傳送至該區最近以太之光 + vnavmesh 走路(安全版,非瞬移)
            var destName = arguments.Length > 5 ? arguments[5..].Trim() : "";
            if(destName == "")
            {
                if(C.CustomDestinations.Count == 0)
                {
                    DuoLog.Warning("No custom destinations saved. Add them on the Destinations tab.".Loc());
                }
                else
                {
                    ChatQueue.Green($"[Lifestream] {"Saved destinations:".Loc()} {C.CustomDestinations.Select(d => d.Name).Print(", ")}");
                }
            }
            else if(!P.TaskManager.IsBusy && Player.Interactable)
            {
                var dest = C.CustomDestinations.FirstOrDefault(d => d.Name.EqualsIgnoreCase(destName))
                    ?? C.CustomDestinations.FirstOrDefault(d => d.Name.Contains(destName, StringComparison.OrdinalIgnoreCase));
                if(dest == null)
                {
                    DuoLog.Error($"Destination not found: {destName}");
                }
                else
                {
                    TaskGotoDestination.Enqueue(dest);
                }
            }
            else
            {
                DuoLog.Error("Lifestream is busy");
            }
        }
        else if(TryParseFriendEstateCommand(arguments, out var friendQuery, out var friendKind))
        {
            TaskFriendEstateTeleport.Enqueue(friendQuery, friendKind);
        }
        else if(Utils.TryParseAddressBookEntry(arguments, out var entry))
        {
            ChatQueue.Green($"[Lifestream] Address parsed: {entry.GetAddressString()}");
            entry.GoTo();
        }
        else
        {
            if(command.EqualsIgnoreCase("/lifestream") && arguments == "")
            {
                // 用 Toggle 不用 Open：再下一次指令會關閉視窗，跟大多數外掛主指令的慣例一致。
                // vnavmesh 的 DTR 右鍵就是呼叫這個指令，用 Open 的話「右鍵關閉」不會有反應。
                EzConfigGui.Toggle();
            }
            else
            {
                if(arguments == "")
                {
                    if(Config.LiCommandBehavior == LiCommandBehavior.Open_World_Change_Menu)
                    {
                        S.Gui.SelectWorldWindow.IsOpen = true;
                        return;
                    }
                    else if(Config.LiCommandBehavior == LiCommandBehavior.Open_Configuration)
                    {
                        EzConfigGui.Open();
                        return;
                    }
                    else if(Config.LiCommandBehavior == LiCommandBehavior.Do_Nothing)
                    {
                        return;
                    }
                }
                if(ProcessCustomShortcuts(primary))
                {
                    ProcessAdditionalCommand(additionalCommand);
                    return;
                }

                WorldChangeAetheryte? gateway = null;
                if(additionalCommand == "mb")
                {
                    gateway = WorldChangeAetheryte.Uldah;
                }

                // 台服別名(火神/風神/巴哈…)先正規化成 World 表的正式名稱再比對
                var requestedWorld = PublicWorlds.NormalizeTaiwanWorldName(primary == "" ? Player.HomeWorld : primary);
                if(S.Data.DataStore.Worlds.TryGetFirst(x => x.StartsWith(requestedWorld, StringComparison.OrdinalIgnoreCase), out var w))
                {
                    PluginLog.Information($"Same dc/{primary}/{w}");
                    TPAndChangeWorld(w, false, gateway: gateway);
                }
                else if(S.Data.DataStore.DCWorlds.TryGetFirst(x => x.StartsWith(requestedWorld, StringComparison.OrdinalIgnoreCase), out var dcw))
                {
                    PluginLog.Information($"Cross dc/{primary}/{w}");
                    TPAndChangeWorld(dcw, true, gateway: gateway);
                }
                else if(Utils.TryGetWorldFromDataCenter(primary, out var world, out var dc))
                {
                    Utils.DisplayInfo($"Random world from {Svc.Data.GetExcelSheet<WorldDCGroupType>().GetRow(dc).Name}: {world}");
                    TPAndChangeWorld(world, Player.Object.CurrentWorld.ValueNullable?.DataCenter.RowId != dc, gateway: gateway);
                }
                else if(TaskTryTpToAethernetDestination.MatchCosmicGatewayShortcut(primary, P.ActiveAetheryte?.ID, C.SinusArdorum, C.Phaenna, "Sinus Ardorum".Loc(), "Phaenna".Loc(), TaskTryTpToAethernetDestination.CosmicGatewayCompetingNames()) is var cosmicGateway and not 0)
                {
                    var destination = cosmicGateway == TaskAetheryteAethernetTeleport.PhaennaAethernetId ? TaskCosmicShortcut.Destination.Phaenna : TaskCosmicShortcut.Destination.SinusArdorum;
                    PluginLog.Information($"[Gateway] 「{primary}」比對到 {destination.Name}，不在乙太之光 {TaskAetheryteAethernetTeleport.SinusArdorumRootAetheryteId} 旁，改走與 /li cosmic／/li phaenna 相同的直達流程。");
                    EnqueueCosmicShortcutCommand(destination);
                }
                else
                {
                    TaskTryTpToAethernetDestination.Enqueue(primary, true, true);
                }

                ProcessAdditionalCommand(additionalCommand);
            }
        }
    }

    /// <summary><c>/li cosmic</c>、<c>/li phaenna</c> 與 <c>/li 渴望灣</c> 等名稱共用：忙碌時報錯、已在行星法恩娜時提示，否則走 <see cref="TaskCosmicShortcut.EnqueueReturnHomeFirst(TaskCosmicShortcut.Destination)"/>。</summary>
    private static void EnqueueCosmicShortcutCommand(TaskCosmicShortcut.Destination destination)
    {
        if(Utils.IsBusy())
        {
            Notify.Error("Lifestream is busy");
        }
        else if(destination == TaskCosmicShortcut.Destination.Phaenna && P.Territory == TaskAetheryteAethernetTeleport.PhaennaTerritoryId)
        {
            Notify.Info("You are already in Phaenna.".Loc());
        }
        else
        {
            TaskCosmicShortcut.EnqueueReturnHomeFirst(destination);
        }
    }

    private void ProcessAdditionalCommand(string additionalCommand)
    {
        if(additionalCommand != null)
        {
            NextSegmentQueued = true;
            // IPC 起頭的鏈第二段照樣走內層：不掛抵達哨兵、不標成使用者的鏈（與 ExecuteCommand 的契約一致）。
            var fromUser = InUserCommand;
            TaskManager.Enqueue(() => IsScreenReady() && Player.Interactable);
            TaskManager.Enqueue(() => Svc.Framework.RunOnTick(() =>
            {
                if(fromUser)
                {
                    Svc.Commands.ProcessCommand($"/li {additionalCommand}");
                    return;
                }
                try
                {
                    ProcessCommandInternal("/li", additionalCommand);
                }
                catch(Exception e)
                {
                    e.Log();
                }
            }, delayTicks: 1));
        }
    }

    internal void TPAndChangeWorld(string destinationWorld, bool isDcTransfer = false, string secondaryTeleport = null, bool noSecondaryTeleport = false, WorldChangeAetheryte? gateway = null, bool? doNotify = null, bool? returnToGateway = null, bool skipChecks = false)
    {
        try
        {
            if(!Player.Available)
            {
                Notify.Error("No player");
                return;
            }
            Utils.AssertCanTravel(Player.Name, Player.Object.HomeWorld.RowId, Player.Object.CurrentWorld.RowId, destinationWorld);
            CharaSelectVisit.ApplyDefaults(ref returnToGateway, ref gateway, ref doNotify);
            if(!skipChecks)
            {
                if(isDcTransfer && !C.AllowDcTransfer)
                {
                    Notify.Error($"Data center transfers are not enabled in the configuration.");
                    return;
                }
                if(TaskManager.IsBusy)
                {
                    Notify.Error("Another task is in progress");
                    return;
                }
            }
            if(destinationWorld == Player.CurrentWorld)
            {
                Notify.Error("Already in this world");
                return;
            }
            /*if(ActionManager.Instance()->GetActionStatus(ActionType.Spell, 5) != 0)
            {
                Notify.Error("You are unable to teleport at this time");
                return;
            }*/
            if(Svc.Party.Length > 1 && !C.LeavePartyBeforeWorldChange && !C.LeavePartyBeforeWorldChange)
            {
                Notify.Warning("You must disband party in order to switch worlds");
            }
            Utils.DisplayInfo($"Destination: {destinationWorld}");
            if(isDcTransfer)
            {
                var type = DCVType.Unknown;
                var homeDC = Player.Object.HomeWorld.ValueNullable?.DataCenter.ValueNullable?.Name.ToString() ?? throw new NullReferenceException("Home DC is null ??????");
                var currentDC = Player.Object.CurrentWorld.ValueNullable?.DataCenter.ValueNullable?.Name.ToString() ?? throw new NullReferenceException("Current DC is null ??????"); ;
                var targetDC = Utils.GetDataCenterName(destinationWorld);
                if(currentDC == homeDC)
                {
                    type = DCVType.HomeToGuest;
                }
                else
                {
                    if(targetDC == homeDC)
                    {
                        type = DCVType.GuestToHome;
                    }
                    else
                    {
                        type = DCVType.GuestToGuest;
                    }
                }
                TaskRemoveAfkStatus.Enqueue();
                if(type != DCVType.Unknown)
                {
                    if(Config.TeleportToGatewayBeforeLogout && !(currentDC == homeDC && Player.HomeWorld != Player.CurrentWorld))
                    {
                        // wait to be able to teleport to know whether the teleport to the gateway is actually necessary
                        TaskManager.Enqueue(() => TeleportService.CanTeleport(out _));

                        var finalGateway = gateway.Value.AdjustGateway();
                        TaskManager.Enqueue(() =>
                        {
                            if (TerritoryInfo.Instance()->InSanctuary || Utils.IsLoggingOutInstant(P.Territory))
                            {
                                return;
                            }

                            TaskTpToAethernetDestination.Insert(finalGateway);
                        });
                    }

                    if(Config.LeavePartyBeforeLogout)
                    {
                        if(Svc.Party.Length > 1 || Svc.Condition[ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance])
                        {
                            TaskManager.EnqueueTask(new(WorldChange.LeaveAnyParty));
                        }
                    }
                }
                if(type == DCVType.HomeToGuest)
                {
                    if(!Player.IsInHomeWorld) TaskTPAndChangeWorld.Enqueue(Player.HomeWorld, gateway.Value.AdjustGateway(), false);
                    TaskWaitUntilInHomeWorld.Enqueue();
                    TaskLogoutAndRelog.Enqueue(Player.NameWithWorld);
                    CharaSelectVisit.HomeToGuest(destinationWorld, Player.Name, Player.HomeWorldId, Player.HomeWorldId, secondaryTeleport, noSecondaryTeleport, gateway, doNotify, returnToGateway);
                }
                else if(type == DCVType.GuestToHome)
                {
                    TaskLogoutAndRelog.Enqueue(Player.NameWithWorld);
                    CharaSelectVisit.GuestToHome(destinationWorld, Player.Name, Player.HomeWorldId, Player.CurrentWorldId, secondaryTeleport, noSecondaryTeleport, gateway, doNotify, returnToGateway);
                }
                else if(type == DCVType.GuestToGuest)
                {
                    TaskLogoutAndRelog.Enqueue(Player.NameWithWorld);
                    CharaSelectVisit.GuestToGuest(destinationWorld, Player.Name, Player.HomeWorldId, Player.CurrentWorldId, secondaryTeleport, noSecondaryTeleport, gateway, doNotify, returnToGateway);
                }
                else
                {
                    DuoLog.Error($"Error - unknown data center visit type");
                }
                PluginLog.Information($"Data center visit: {type}");
            }
            else
            {
                TaskRemoveAfkStatus.Enqueue();
                /*if(Config.LeavePartyBeforeWorldChangeSameWorld && (Svc.Party.Length > 1 || Svc.Condition[ConditionFlag.ParticipatingInCrossWorldPartyOrAlliance]))
                {
                    TaskManager.EnqueueTask(new(WorldChange.LeaveAnyParty));
                }*/
                TaskTPAndChangeWorld.Enqueue(destinationWorld, gateway.Value.AdjustGateway(), false);
                if(doNotify == true) TaskDesktopNotification.Enqueue($"Arrived to {destinationWorld}");
                CharaSelectVisit.EnqueueSecondary(noSecondaryTeleport, secondaryTeleport);
            }
        }
        catch(Exception e)
        {
            e.Log();
        }
    }

    private void Framework_Update(object framework)
    {
        YesAlreadyManager.Tick();
        TextAdvanceManager.Tick();
        followPath?.Update();
        UserTakeover.Tick();
        VnavMoveOwner.Tick();
        AutomoveOwner.Tick();
        Tasks.Shortcuts.TaskOccultDirectEnter.Tick();
        Tasks.Shortcuts.TaskDirectEnter.Tick();
        S.TeleportService?.Tick();
        // IPC 端點 Lifestream.IsBusy 讀的每幀快照。必須排在 followPath?.Update() 之後（理由見 UpdateBusySnapshot 的註解）。
        // 這支只讀兩個計數、不碰原生記憶體，所以不另外包 try —— 它擲例外的唯一可能是
        // 上面兩行已經先擲了，那時 Tick 本來就進行不下去。
        IPC.IPCProvider.UpdateBusySnapshot();
        if(Svc.Objects.LocalPlayer != null && S.Data.DataStore.Territories.Contains(P.Territory))
        {
            UpdateActiveAetheryte();
        }
        else
        {
            ActiveAetheryte = null;
        }
        S.Data.ResidentialAethernet.Tick();
        S.Data.CustomAethernet.Tick();
        // 傳送面板索引的每幀預熱點:建索引會讀原生記憶體,只在 framework 執行緒做;
        // IPC 端點只讀既有快照、不自己去建索引。
        Systems.TeleportPanel.TeleportPanelIndex.Tick();
        MonitorChatInput();
        if(!Svc.ClientState.IsLoggedIn)
        {
            // 明給窗名：不帶名字的多載每次呼叫都用 Split 從型別名切出窗名（登出時每幀 32 B）。
            if(TryGetAddonMaster<AddonMaster._CharaSelectListMenu>("_CharaSelectListMenu", out var m) && m.IsAddonReady)
            {
                foreach(var chara in m.Characters)
                {
                    Config.CharaMap[chara.Entry->ContentId] = $"{chara.Name}@{ExcelWorldHelper.GetName(chara.HomeWorld)}";
                }
            }
        }
        // 🔴 「Trade 存在就每幀送 -1」會從 addon 剛配置到按下取消後正在關閉的每一幀都再送;
        //    對關閉中的窗再送 callback 是攔不到的 AccessViolation。
        //    所以先過 IsAddonReady,再經 AddonPressGuard:同一扇窗只送一次,窗消失後才會對下一扇再送。
        // 忙碌判斷與 IPC IsBusy 同一個：AutoRetainer 等消費端看到 Lifestream 忙就讓給這裡按，邊界要一致。
        if(IPCProvider.IsBusyCore() && TryGetAddonByName<AtkUnitBase>("Trade", out var trade) && IsAddonReady(trade)
            && AddonPressGuard.TryPressOnce("Trade", trade, "Framework_Update.CancelTrade"))
        {
            PluginLog.Information("[Lifestream] 忙碌中（任務鏈或自動移動），拒絕交易請求。");
            Callback.Fire(trade, true, -1);
        }
        if(P.TaskManager.IsBusy)
        {
            // Talk 是「按一次翻一頁、窗不消失」的多次互動窗:同一扇窗 15 幀內只點一次(艦隊 Talk 政策),
            // 同時也擋掉了任務(TaskISShortcut / TaskPropertyShortcut)與這裡在同一幀對同一扇 Talk 各點一次的重疊。
            // TextAdvance 那邊靠 StopRequests 鎖讓位(MayClickTalk)。
            if(TextAdvanceManager.MayClickTalk && TryGetAddonMaster<AddonMaster.Talk>("Talk", out var m) && m.IsAddonReady
                && AddonPressGuard.TryPressOnce("Talk", m.Base, "Framework_Update.Talk", escapeIsRoutine: true))
            {
                m.Click();
            }
        }
        // 目標可能被別的執行緒（IPC Abort）清成 0：整段用同一份快照，關遊戲前再確認一次沒被解除。
        var shutdownTarget = ShutdownOnArrival.TargetWorldID;
        if(shutdownTarget != 0)
        {
            if(Player.Available && Player.Object.CurrentWorld.RowId == shutdownTarget && IsScreenReady())
            {
                if(EzThrottler.Throttle("TerminateGame", 60000))
                {
                    if(ShutdownOnArrival.TargetWorldID == shutdownTarget) Environment.Exit(0);
                }
                else
                {
                    if(EzThrottler.Throttle("WarnTerminate", 1000))
                    {
                        DuoLog.Warning($"Arrived to {ExcelWorldHelper.GetName(shutdownTarget)}. Game is shutting down in {EzThrottler.GetRemainingTime("TerminateGame") / 1000} seconds. Type \"/li stop\" to cancel.");
                    }
                }
            }
            else
            {
                EzThrottler.Throttle("TerminateGame", 60000, true);
            }
        }
    }

    public void Dispose()
    {
        // 建構子訂了 9 個 AutoRetainer IPC 事件；不退訂的話 CallGate 握著委派，整個舊版本卸不掉。
        // 放最前面：後面沒包 Safe 的步驟擲例外時也不會被跳過。
        GenericHelpers.Safe(() => AutoRetainerApi?.Dispose());
        GenericHelpers.Safe(ImGuiStackWatch.Detach);
        GenericHelpers.Safe(TravelDiag.Disable);
        Svc.Framework.Update -= Framework_Update;
        Svc.Toasts.ErrorToast -= Toasts_ErrorToast;
        GenericHelpers.Safe(AddonPressGuard.ForceTeardown);
        // 忙碌中卸載時兩把鎖都要還；放在 ECommonsMain.Dispose 之前(它會釋放共享資料)。
        GenericHelpers.Safe(TextAdvanceManager.Release);
        GenericHelpers.Safe(YesAlreadyManager.EnableIfNeeded);
        // 要在 ECommonsMain.Dispose 之前：它會釋放 vnavmesh 的 IPC 綁定與聊天指令送出端。
        TravelStop.StopOwnMovementOnUnload();
        followPath?.Dispose();
        GenericHelpers.Safe(EzIpcFailureLog.Disable);
        GenericHelpers.Safe(ChatQueue.Disable);
        // 🔴 一定要還原記憶體修補 —— 外掛卸載後遊戲還帶著被改過的碼是最糟的殘留。
        GenericHelpers.Safe(SameAethernetTeleportPatch.Shutdown);
        ECommonsMain.Dispose();
        P = null;
    }

    private void UpdateActiveAetheryte()
    {
        var a = Utils.GetValidAetheryte();
        if(a != null)
        {
            var pos2 = a.Position.ToVector2();
            foreach(var x in S.Data.DataStore.Aetherytes)
            {
                if(x.Key.TerritoryType == P.Territory && Vector2.Distance(x.Key.Position, pos2) < 10)
                {
                    if(ActiveAetheryte == null)
                    {
                        S.Gui.Overlay.IsOpen = true;
                    }
                    ActiveAetheryte = x.Key;
                    return;
                }
                foreach(var l in x.Value)
                {
                    if(l.TerritoryType == P.Territory && Vector2.Distance(l.Position, pos2) < 10)
                    {
                        if(ActiveAetheryte == null)
                        {
                            S.Gui.Overlay.IsOpen = true;
                        }
                        ActiveAetheryte = l;
                        return;
                    }
                }
            }
        }
        else
        {
            ActiveAetheryte = null;
        }
        if(!S.Gui.Overlay.IsOpen)
        {
            if(C.ShowInstanceSwitcher && S.InstanceHandler.GetInstance() != 0 && TaskChangeInstance.GetAetheryte() == null && ActiveAetheryte == null)
            {
                S.Gui.Overlay.IsOpen = true;
            }
        }
    }

    private unsafe void MonitorChatInput()
    {
        try
        {
            if(S.SearchHelperOverlay == null) return;

            if(!C.EnableAutoCompletion)
            {
                if(S.SearchHelperOverlay.IsOpen)
                {
                    S.SearchHelperOverlay.IsOpen = false;
                }
                return;
            }

            var component = GetActiveTextInput();
            if(component == null)
            {
                if(S.SearchHelperOverlay.IsOpen)
                {
                    S.SearchHelperOverlay.IsOpen = false;
                }
                return;
            }

            var addon = component->ContainingAddon;
            if(addon == null) addon = component->ContainingAddon2;
            if(addon == null || addon->NameString != "ChatLog")
            {
                if(S.SearchHelperOverlay.IsOpen)
                {
                    S.SearchHelperOverlay.IsOpen = false;
                }
                return;
            }

            var currentText = component->UnkText1.ToString();

            if(currentText.StartsWith("/li", StringComparison.OrdinalIgnoreCase))
            {
                if(currentText.Length >= 3)
                {
                    S.SearchHelperOverlay.UpdateFilter(currentText);
                    S.SearchHelperOverlay.IsOpen = true;
                }
            }
            else
            {
                if(S.SearchHelperOverlay.IsOpen)
                {
                    S.SearchHelperOverlay.IsOpen = false;
                }
            }
        }
        catch(Exception ex)
        {
            if(EzThrottler.Throttle("ChatMonitorError", 5000))
            {
                PluginLog.Debug($"Chat monitor error: {ex.Message}");
            }
        }
    }

    private unsafe AtkComponentTextInput* GetActiveTextInput()
    {
        try
        {
            var mod = RaptureAtkModule.Instance();
            if(mod == null) return null;

            var basePtr = mod->TextInput.TargetTextInputEventInterface;
            if(basePtr == null) return null;

            // Memory signature from Dalamud's Completion.cs (line 102)
            // Used to identify the correct text input component vtable
            // 每幀都會走到這裡：位址只掃一次（對不上也只掃一次），不可在這裡直接掃特徵碼。
            if(!SearchHelperOverlay.TryGetWantedVtblPtr(out var wantedVtblPtr)) return null;

            var vtblPtr = *(nint*)basePtr;
            if(vtblPtr != wantedVtblPtr) return null;

            return (AtkComponentTextInput*)((AtkComponentInputBase*)basePtr - 1);
        }
        catch
        {
            return null;
        }
    }

    private bool ProcessCustomShortcuts(string arguments)
    {
        foreach(var b in Config.AddressBookFolders)
        {
            foreach(var e in b.Entries)
            {
                if(e.AliasEnabled && e.Alias != "" && e.Alias.EqualsIgnoreCase(arguments))
                {
                    e.GoTo();
                    return true;
                }
            }
        }
        foreach(var x in Config.CustomAliases)
        {
            if(!x.Enabled || x.Alias == "") continue;
            if(x.Alias.EqualsIgnoreCase(arguments))
            {
                x.Enqueue();
                return true;
            }
        }
        return false;
    }
}