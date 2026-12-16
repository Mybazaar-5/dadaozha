using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BazaarLauncher.Core;
using BazaarModSdk;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 原生游戏界面深度嵌入宿主（实现 INativeUiHost，彻底告别割裂浮窗！同时 100% 保留 F8 兜底）：
///   锚点一：主大厅模式选择区（PlaymodeSelectionViewComponent / MainMenuBaseView / MainMenuController）
///           —— 原生深色鎏金风格的 7 大玩法模式/预设一键直达栏：
///           「经典官方」「爽玩增强」「极限肉鸽」「无尽爬塔」「跨职业大乱斗」「每日挑战」「肉鸽词条」「Boss 车轮战」「沙盒实验室」
///           自动记住上次选择并同步服务端 /custom-rules/me/mode/{id} 或 /preset/{id}；
///   锚点二：全局左侧原生导航抽屉（NavigationMenuController + SceneSelectOptionContainer 哨兵 SceneID 9001..9003）
///           —— 自然融入「自建工坊 &amp; Mod 中心」「多人社交与观战」「性能监控与诊断」；
///   锚点三：局内 ESC 暂停菜单（FightMenuDialog.Start / UpdateButtonsState）与原生设置页（OptionsDialogController.Awake）
///           —— 克隆原版按钮预制体自然嵌入上述三大入口；
///   锚点四：支持第三方 Mod 通过 INativeUiHost 动态注册导航项、模式项、ESC 按钮、工坊扩展页签与原生 Toast 通知。
/// </summary>
internal sealed class NativeMenuEmbedModule : IBuiltInPatchModule, INativeUiHost
{
    internal static NativeMenuEmbedModule Instance { get; private set; }

    internal const int SentinelSceneWorkshop = 9001;
    internal const int SentinelSceneSocial = 9002;
    internal const int SentinelScenePerf = 9003;
    internal const int SentinelSceneHistoryCompendium = 9004;

    internal const string MainMenuHistoryBtnName = "BazaarNativeHistoryCompendiumBtn";
    internal const string HeroSelectHistoryBtnName = "BazaarHeroSelectHistoryBtn";

    public ModManifest Manifest { get; } = new()
    {
        Id = "bazaar.ui.native_embed",
        Name = "原生界面深度嵌入宿主",
        Version = "2.1.0",
        Author = "BazaarModKit",
        Description = "在主大厅模式区、左侧导航抽屉、局内 ESC 菜单与原生设置页深度嵌入 7 模式直达、工坊中心、多人社交与性能诊断入口。",
        IsBuiltIn = true,
        DefaultEnabled = true,
        Category = "UI",
        SupportsHotReload = true,
    };

    public SafeHarmonyPatcher Patcher { get; private set; }

    private readonly object _sync = new();
    private readonly List<NativeNavEntryDescriptor> _navEntries = new();
    private readonly List<NativePlaymodeOptionDescriptor> _playmodeOptions = new();
    private readonly List<NativeMenuButtonDescriptor> _escapeButtons = new();
    private readonly List<NativeOptionsSectionDescriptor> _optionsSections = new();
    private readonly List<NativeWorkshopTabDescriptor> _workshopTabs = new();
    private int _nextDynamicSentinelId = 9100;

    // 主大厅原生嵌入模式选择器与克隆按钮运行时引用（P2-41 & D4-P1-11：热卸载时全量回收并恢复原版布局与 SceneID）
    private GameObject _embeddedLobbyModeBarGo;
    private readonly List<GameObject> _clonedButtons = new();
    private readonly List<WeakReference<FightMenuLayoutMemory>> _trackedFightMenuMemories = new();
    private readonly List<WeakReference<IList>> _trackedNavDataLists = new();
    private readonly Dictionary<string, (Image Bg, Image Border, TextMeshProUGUI Label)> _lobbyModeChips = new(StringComparer.OrdinalIgnoreCase);
    private TextMeshProUGUI _lobbyModeHintText;
    private GameObject _mainMenuHistoryBtnGo;
    private GameObject _loadoutButtonTemplateGo;
    private TMP_Text _mainMenuHistoryBtnLabel;
    private GameObject _heroSelectHistoryBtnGo;
    private string _selectedQuickModeId = "classic";
    private IModContext _ctx;

    // 反射缓存
    private static FieldInfo _navDataField;
    private static Type _sceneIdEnumType;
    private static Type _traversableSceneType;
    private static FieldInfo _fightOptionsBtnField;
    private static FieldInfo _fightMenuDialogRootField;
    private static MethodInfo _fightHideDialogsMethod;
    private static FieldInfo _optionsGameplayBtnField;
    private static MethodInfo _optionsOnCloseBtnClickMethod;
    private static FieldInfo _scrollSpyEntriesField;
    private static FieldInfo _scrollSpyScrollRectField;
    private static FieldInfo _scrollSpyNavGroupField;
    private static FieldInfo _scrollSpyEntryNavBtnField;
    private static FieldInfo _scrollSpyEntrySectionField;
    private static Type _buttonCustomType;
    private static bool _buttonCustomTypeResolved;
    private static FieldInfo _heroSelectExitBtnField;
    private static MethodInfo _mainMenuGetPopupMethod;
    private static PropertyInfo _menuPopupObjectProp;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo> _playmodeViewFieldCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo> _loadoutBtnFieldCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo> _heroSelectBtnFieldCache = new();

    internal string SelectedQuickModeId => _selectedQuickModeId;

    public void OnLoad(IModContext context)
    {
        _ctx = context;
        Instance = this;
        _selectedQuickModeId = context?.Config?.GetString("lastQuickModeId", "classic") ?? "classic";
        RegisterBuiltInEntries();
    }

    public void OnEnable()
    {
        Patcher = new SafeHarmonyPatcher(Manifest.Id);
        InstallNativeUiAnchorPatches(Patcher);
        BazaarLauncherPlugin.Log?.LogInfo(
            $"[NativeMenuEmbed] 原生 UI 4 组锚点嵌入已激活 (成功={Patcher.SucceededCount}/{Patcher.AttemptedCount})");
    }

    public void OnDisable()
    {
        Patcher?.UnpatchAll();
        MainThreadDispatcher.Enqueue(() =>
        {
            if (_embeddedLobbyModeBarGo != null)
            {
                UnityEngine.Object.Destroy(_embeddedLobbyModeBarGo);
                _embeddedLobbyModeBarGo = null;
                _lobbyModeChips.Clear();
            }

            // P2-41 & D4-P1-11：热卸载时销毁全部注入按钮、还原 FightMenuDialog 原版布局并从左侧抽屉摘除哨兵 SceneID >= 9001
            for (int i = 0; i < _clonedButtons.Count; i++)
            {
                var btnGo = _clonedButtons[i];
                if (btnGo != null)
                {
                    UnityEngine.Object.Destroy(btnGo);
                }
            }
            _clonedButtons.Clear();
            _mainMenuHistoryBtnGo = null;
            _mainMenuHistoryBtnLabel = null;
            _heroSelectHistoryBtnGo = null;

            for (int i = _trackedFightMenuMemories.Count - 1; i >= 0; i--)
            {
                if (_trackedFightMenuMemories[i].TryGetTarget(out var mem) && mem != null && mem.Captured)
                {
                    try
                    {
                        var vlg = mem.GetComponent<VerticalLayoutGroup>();
                        if (vlg != null)
                        {
                            vlg.spacing = mem.OriginalSpacing;
                            vlg.padding.top = mem.OriginalPadTop;
                            vlg.padding.bottom = mem.OriginalPadBottom;
                        }
                        if (mem.DialogRt != null && mem.OriginalDialogHeight > 10f)
                        {
                            mem.DialogRt.sizeDelta = new Vector2(mem.DialogRt.sizeDelta.x, mem.OriginalDialogHeight);
                        }
                        if (mem.transform is RectTransform cRt)
                        {
                            LayoutRebuilder.ForceRebuildLayoutImmediate(cRt);
                        }
                    }
                    catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L142", diagEx); }
                }
            }
            _trackedFightMenuMemories.Clear();

            for (int i = _trackedNavDataLists.Count - 1; i >= 0; i--)
            {
                if (_trackedNavDataLists[i].TryGetTarget(out var list) && list != null)
                {
                    try
                    {
                        for (int k = list.Count - 1; k >= 0; k--)
                        {
                            object item = list[k];
                            if (item == null) continue;
                            Type dt = item.GetType();
                            var sp = dt.GetProperty("Scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            var sf = dt.GetField("Scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                                ?? dt.GetField("_scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            int? sid = TryExtractTraversableSceneId(item, sp, sf);
                            if (sid.HasValue && sid.Value >= 9001)
                            {
                                list.RemoveAt(k);
                            }
                        }
                    }
                    catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L168", diagEx); }
                }
            }
            _trackedNavDataLists.Clear();
        });
    }

    private void TrackClonedButton(GameObject clonedGo)
    {
        if (clonedGo == null) return;
        for (int i = _clonedButtons.Count - 1; i >= 0; i--)
        {
            if (_clonedButtons[i] == null)
            {
                _clonedButtons.RemoveAt(i);
            }
        }
        _clonedButtons.Add(clonedGo);
    }

    private static void StripNativeButtonCustomComponents(GameObject clonedGo)
    {
        if (clonedGo == null) return;
        if (!_buttonCustomTypeResolved)
        {
            _buttonCustomType = GameInspector.FindTypeSafe("ButtonCustom", "TheBazaar.ButtonCustom");
            _buttonCustomTypeResolved = true;
        }
        if (_buttonCustomType == null) return;

        var comps = clonedGo.GetComponentsInChildren(_buttonCustomType, includeInactive: true);
        if (comps == null || comps.Length == 0) return;
        for (int i = 0; i < comps.Length; i++)
        {
            if (comps[i] != null)
            {
                UnityEngine.Object.Destroy(comps[i]);
            }
        }
    }

    public void OnUnload()
    {
        OnDisable();
        if (Instance == this) Instance = null;
    }

    // ── 内置 5 核心主模式直达 + 精简原生导航/ESC/原版设置「大盗扎」入口注册 ──

    private void RegisterBuiltInEntries()
    {
        // 主大厅右下角模式条精简为与双端 100% 同构的 5 个核心主模式（更多娱乐模式收拢在 F8「模式玩法」折叠区）
        var builtInModes = new[]
        {
            new NativePlaymodeOptionDescriptor { Id = "classic", Title = "标准经典", Subtitle = "1:1 原版平衡", ModeId = "Standard", PresetId = "PureOfficial", Order = 10 },
            new NativePlaymodeOptionDescriptor { Id = "hextech_augments", Title = "海克斯强化", Subtitle = "三选一银金棱彩强化", ModeId = "HextechAugments", PresetId = "PureOfficial", Order = 20 },
            new NativePlaymodeOptionDescriptor { Id = "cross_hero", Title = "跨职业大乱斗", Subtitle = "全英雄跨界混池", ModeId = "CrossHeroMayhem", PresetId = "PureOfficial", Order = 30 },
            new NativePlaymodeOptionDescriptor { Id = "boss_rush", Title = "Boss车轮战", Subtitle = "传奇连战挑战", ModeId = "BossRush", PresetId = "PureOfficial", Order = 40 },
            new NativePlaymodeOptionDescriptor { Id = "sandbox", Title = "沙盒实验室", Subtitle = "无限刷新自由发卡测试", ModeId = "SandboxLab", PresetId = "PureOfficial", Order = 50 },
        };

        foreach (var opt in builtInModes)
        {
            var captured = opt;
            captured.OnSelected = () => SelectQuickMode(captured);
            RegisterPlaymodeOption(captured);
        }

        // 全局左侧导航抽屉精简为 2 大入口（设置已归入原版 ESC→设置→大盗扎，不再重复挂载「体验与性能」）
        RegisterNavDrawerEntry(new NativeNavEntryDescriptor
        {
            Id = "nav.workshop",
            Title = "模式与 Mod (F8)",
            Tooltip = "切换核心模式/无尽/词条、沙盒发卡与单局 Mod 管理",
            SentinelSceneId = SentinelSceneWorkshop,
            Order = 10,
            OnClick = () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Normal),
        });

        RegisterNavDrawerEntry(new NativeNavEntryDescriptor
        {
            Id = "nav.history_compendium",
            Title = "历史图鉴",
            Tooltip = "浏览 1.0.0+ 全部历史版本卡牌、对比改动并自由切换版本",
            SentinelSceneId = SentinelSceneHistoryCompendium,
            Order = 15,
            OnClick = () => MainThreadDispatcher.Enqueue(() => Historical.HistoricalCompendiumModule.Instance?.Open()),
        });

        RegisterNavDrawerEntry(new NativeNavEntryDescriptor
        {
            Id = "nav.social",
            Title = "社交与排行",
            Tooltip = "世界聊天、联机公开/密码房、实时观战与模式排行榜",
            SentinelSceneId = SentinelSceneSocial,
            Order = 20,
            OnClick = () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Social),
        });

        // 局内 ESC 菜单 3 枚单行紧凑暗金按钮（玩法·沙盒 / 历史图鉴 / Mod·社交）
        RegisterEscapeMenuButton(new NativeMenuButtonDescriptor
        {
            Id = "esc.modes",
            Label = "玩法 · 沙盒",
            Order = 10,
            OnClick = () =>
            {
                var target = CustomGameplayUI.Instance?.IsCurrentRunSandboxMode() == true
                    ? CustomGameplayUI.UiTab.Sandbox
                    : CustomGameplayUI.UiTab.Normal;
                OpenWorkspacePanelTab(target);
            },
        });

        RegisterEscapeMenuButton(new NativeMenuButtonDescriptor
        {
            Id = "esc.history",
            Label = "历史图鉴",
            Order = 15,
            OnClick = () => MainThreadDispatcher.Enqueue(() => Historical.HistoricalCompendiumModule.Instance?.Open()),
        });

        RegisterEscapeMenuButton(new NativeMenuButtonDescriptor
        {
            Id = "esc.mod_social",
            Label = "Mod · 社交",
            Order = 20,
            OnClick = () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Workshop),
        });

        // 原版设置页回退描述符（ScrollSpyController.Awake 主路径已直接原生注入「大盗扎」页签；仅极端异常时回退使用）
        RegisterOptionsSection(new NativeOptionsSectionDescriptor
        {
            Id = "opt.dadaozha",
            Title = "大盗扎",
            Order = 10,
            OnOpen = () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Normal),
        });
    }

    internal void SelectQuickMode(NativePlaymodeOptionDescriptor opt, bool syncServer = true)
    {
        if (opt == null) return;
        _selectedQuickModeId = opt.Id;
        _ctx?.Config?.SetString("lastQuickModeId", opt.Id);
        _ctx?.Config?.Save();

        RefreshLobbyModeBarVisuals();

        if (syncServer)
        {
            CustomGameplayUI.Instance?.ApplyQuickModeFromNativeLobby(opt.Id, opt.ModeId, opt.PresetId, opt.Title);
        }
    }

    internal void SyncSelectedQuickModeFromRules(string modeId, string presetId)
    {
        string targetId = MapRulesToQuickModeId(modeId, presetId);
        if (!string.Equals(_selectedQuickModeId, targetId, StringComparison.OrdinalIgnoreCase))
        {
            _selectedQuickModeId = targetId;
            _ctx?.Config?.SetString("lastQuickModeId", targetId);
            _ctx?.Config?.Save();
        }
        RefreshLobbyModeBarVisuals();
    }

    private static string MapRulesToQuickModeId(string modeId, string presetId)
    {
        // 主大厅快捷高亮始终严格反映第 1 层核心玩法（不再因选了爽玩增强/自定义数值而丢失核心玩法高亮）
        if (string.Equals(modeId, "EndlessTower", StringComparison.OrdinalIgnoreCase)) return "classic";
        if (string.Equals(modeId, "MutatorChallenge", StringComparison.OrdinalIgnoreCase)) return "classic";
        if (string.Equals(modeId, "CrossHeroMayhem", StringComparison.OrdinalIgnoreCase)) return "cross_hero";
        if (string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase)) return "daily_challenge";
        if (string.Equals(modeId, "HextechAugments", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "hextech", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "hextech_augments", StringComparison.OrdinalIgnoreCase)) return "hextech_augments";
        if (string.Equals(modeId, "RandomTags", StringComparison.OrdinalIgnoreCase)) return "random_tags";
        if (string.Equals(modeId, "RandomSize", StringComparison.OrdinalIgnoreCase)) return "random_size";
        if (string.Equals(modeId, "AllMini", StringComparison.OrdinalIgnoreCase)) return "all_mini";
        if (string.Equals(modeId, "MultiEnchant", StringComparison.OrdinalIgnoreCase)) return "multi_enchant";
        if (string.Equals(modeId, "BossRush", StringComparison.OrdinalIgnoreCase)) return "boss_rush";
        if (string.Equals(modeId, "SandboxLab", StringComparison.OrdinalIgnoreCase)) return "sandbox";
        return "classic";
    }

    private static void OpenWorkspacePanelTab(CustomGameplayUI.UiTab tab)
    {
        MainThreadDispatcher.Enqueue(() =>
        {
            CustomGameplayUI.Instance?.OpenPanelOnTab(tab);
        });
    }

    // ── INativeUiHost 接口实现 ───────────────────────────────────────────────

    public IDisposable RegisterNavDrawerEntry(NativeNavEntryDescriptor descriptor)
    {
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
        lock (_sync)
        {
            if (descriptor.SentinelSceneId < 9001)
            {
                descriptor.SentinelSceneId = _nextDynamicSentinelId++;
            }
            _navEntries.RemoveAll(x => string.Equals(x.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _navEntries.Add(descriptor);
            _navEntries.Sort((a, b) => a.Order.CompareTo(b.Order));
        }
        return new CallbackDisposable(() => { lock (_sync) { _navEntries.Remove(descriptor); } });
    }

    public IDisposable RegisterPlaymodeOption(NativePlaymodeOptionDescriptor descriptor)
    {
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
        lock (_sync)
        {
            _playmodeOptions.RemoveAll(x => string.Equals(x.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _playmodeOptions.Add(descriptor);
            _playmodeOptions.Sort((a, b) => a.Order.CompareTo(b.Order));
        }
        return new CallbackDisposable(() => { lock (_sync) { _playmodeOptions.Remove(descriptor); } });
    }

    public IDisposable RegisterEscapeMenuButton(NativeMenuButtonDescriptor descriptor)
    {
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
        lock (_sync)
        {
            _escapeButtons.RemoveAll(x => string.Equals(x.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _escapeButtons.Add(descriptor);
            _escapeButtons.Sort((a, b) => a.Order.CompareTo(b.Order));
        }
        return new CallbackDisposable(() => { lock (_sync) { _escapeButtons.Remove(descriptor); } });
    }

    public IDisposable RegisterOptionsSection(NativeOptionsSectionDescriptor descriptor)
    {
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
        lock (_sync)
        {
            _optionsSections.RemoveAll(x => string.Equals(x.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _optionsSections.Add(descriptor);
            _optionsSections.Sort((a, b) => a.Order.CompareTo(b.Order));
        }
        return new CallbackDisposable(() => { lock (_sync) { _optionsSections.Remove(descriptor); } });
    }

    public IDisposable RegisterWorkshopTab(NativeWorkshopTabDescriptor descriptor)
    {
        if (descriptor == null) throw new ArgumentNullException(nameof(descriptor));
        lock (_sync)
        {
            _workshopTabs.RemoveAll(x => string.Equals(x.Id, descriptor.Id, StringComparison.OrdinalIgnoreCase));
            _workshopTabs.Add(descriptor);
            _workshopTabs.Sort((a, b) => a.Order.CompareTo(b.Order));
        }
        return new CallbackDisposable(() => { lock (_sync) { _workshopTabs.Remove(descriptor); } });
    }

    public void OpenNativePopup(string popupId, Action<object> buildContent = null)
    {
        MainThreadDispatcher.Enqueue(() =>
        {
            if (string.Equals(popupId, "social", StringComparison.OrdinalIgnoreCase))
            {
                CustomGameplayUI.Instance?.OpenPanelOnTab(CustomGameplayUI.UiTab.Social);
            }
            else if (string.Equals(popupId, "sandbox", StringComparison.OrdinalIgnoreCase))
            {
                CustomGameplayUI.Instance?.OpenPanelOnTab(CustomGameplayUI.UiTab.Sandbox);
            }
            else if (string.Equals(popupId, "performance", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(popupId, "perf", StringComparison.OrdinalIgnoreCase))
            {
                CustomGameplayUI.Instance?.OpenPanelOnTab(CustomGameplayUI.UiTab.Performance);
            }
            else
            {
                CustomGameplayUI.Instance?.OpenPanelOnTab(CustomGameplayUI.UiTab.Workshop);
                if (buildContent != null && CustomGameplayUI.Instance != null)
                {
                    CustomGameplayUI.Instance.InvokeExternalCustomPopupBuilder(buildContent);
                }
            }
        });
    }

    public void CloseNativePopup(string popupId)
    {
        MainThreadDispatcher.Enqueue(() => CustomGameplayUI.Instance?.ClosePanel());
    }

    public void ShowToast(string message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        MainThreadDispatcher.Enqueue(() => CustomGameplayUI.Instance?.ShowToastBanner(message, isError));
    }

    public IReadOnlyList<NativeNavEntryDescriptor> GetRegisteredNavEntries()
    {
        lock (_sync) return _navEntries.ToArray();
    }

    public IReadOnlyList<NativePlaymodeOptionDescriptor> GetRegisteredPlaymodeOptions()
    {
        lock (_sync) return _playmodeOptions.ToArray();
    }

    public IReadOnlyList<NativeMenuButtonDescriptor> GetRegisteredEscapeMenuButtons()
    {
        lock (_sync) return _escapeButtons.ToArray();
    }

    public IReadOnlyList<NativeWorkshopTabDescriptor> GetRegisteredWorkshopTabs()
    {
        lock (_sync) return _workshopTabs.ToArray();
    }

    // ── 安装 4 组原生 UI 锚点 Harmony 钩子 ────────────────────────────────────

    private static void InstallNativeUiAnchorPatches(SafeHarmonyPatcher patcher)
    {
        // 锚点一：主大厅模式选择区 (PlaymodeSelectionViewComponent.Initialize)
        patcher.TryPatch(
            "TheBazaar.UI.MainMenu.PlaymodeSelectionViewComponent",
            "Initialize",
            postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(PlaymodeSelectionInitializePostfix)),
            optional: true,
            label: "NativeUi.PlaymodeSelectionViewComponent.Initialize");

        patcher.TryPatch(
            "TheBazaar.UI.MainMenu.MainMenuBaseView",
            "OnEnable",
            postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(MainMenuBaseViewOnEnablePostfix)),
            optional: true,
            label: "NativeUi.MainMenuBaseView.OnEnable");

        // 锚点一扩展：选英雄页「查看本英雄历史卡」原生按钮（双钩子：HeroSelectPopupController.Show + MainMenuController.RequestPopup）
        var heroSelectPopupType = GameInspector.FindTypeSafe("TheBazaar.UI.Menu.HeroSelectPopupController");
        if (heroSelectPopupType != null)
        {
            _heroSelectExitBtnField = AccessTools.Field(heroSelectPopupType, "_exitButton");
            patcher.TryPatch(
                heroSelectPopupType,
                "Show",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(HeroSelectPopupShowPostfix)),
                optional: true,
                label: "NativeUi.HeroSelectPopupController.Show");
        }

        var mainMenuCtrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Menu.MainMenuController");
        if (mainMenuCtrlType != null)
        {
            _mainMenuGetPopupMethod = AccessTools.Method(mainMenuCtrlType, "GetPopup");
            patcher.TryPatch(
                mainMenuCtrlType,
                "RequestPopup",
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(MainMenuRequestPopupPostfix)),
                optional: true,
                label: "NativeUi.MainMenuController.RequestPopup");
        }

        // 锚点二：全局左侧导航抽屉 (NavigationMenuController.PopulateData & SceneSelectOptionContainer.HandleSceneChange)
        var navType = GameInspector.FindTypeSafe("TheBazaar.UI.Menu.NavigationMenuController");
        if (navType != null)
        {
            _navDataField = AccessTools.Field(navType, "_data");
            patcher.TryPatch(
                navType,
                "PopulateData",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(NavigationMenuPopulateDataPostfix)),
                optional: true,
                label: "NativeUi.NavigationMenuController.PopulateData");
        }

        // 优先使用真实全局命名空间类型名并静默查找，彻底清零 HarmonyX 反射告警 #6
        _sceneIdEnumType = GameInspector.FindTypeSafe("TheBazaar.SceneID", "TheBazaar.UI.Menu.SceneID");
        _traversableSceneType = GameInspector.FindTypeSafe(
            "TraversableScenesSO+TraversableScene",
            "TheBazaar.UI.Menu.TraversableScenesSO+TraversableScene");

        patcher.TryPatch(
            "TheBazaar.UI.Menu.SceneSelectOptionContainer",
            "HandleSceneChange",
            prefix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(SceneSelectHandleSceneChangePrefix)),
            optional: true,
            label: "NativeUi.SceneSelectOptionContainer.HandleSceneChange");

        // 锚点三：局内 ESC 暂停菜单 (FightMenuDialog.Start / UpdateButtonsState)
        // 严禁触碰 SettingButton（它是常驻右上角的原生齿轮图标本体！），仅读取弹窗内部的 optionsButton 与 fightMenuDialog 容器
        var fightMenuType = GameInspector.FindTypeSafe("FightMenuDialog");
        if (fightMenuType != null)
        {
            _fightOptionsBtnField = AccessTools.Field(fightMenuType, "optionsButton");
            _fightMenuDialogRootField = AccessTools.Field(fightMenuType, "fightMenuDialog");
            _fightHideDialogsMethod = AccessTools.Method(fightMenuType, "HideDialogs", Type.EmptyTypes);
            patcher.TryPatch(
                fightMenuType,
                "Start",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(FightMenuDialogStartPostfix)),
                optional: true,
                label: "NativeUi.FightMenuDialog.Start");
            patcher.TryPatch(
                fightMenuType,
                "UpdateButtonsState",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(FightMenuDialogStartPostfix)),
                optional: true,
                label: "NativeUi.FightMenuDialog.UpdateButtonsState");
        }

        // 锚点四：原生设置页 —— 主路径 Prefix 拦截 ScrollSpyController.Awake 无缝注入左侧「大盗扎」页签
        var scrollSpyType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.ScrollSpyController");
        var scrollSpyEntryType = GameInspector.FindTypeSafe("TheBazaar.UI.Components.ScrollSpyEntry");
        if (scrollSpyType != null && scrollSpyEntryType != null)
        {
            _scrollSpyEntriesField = AccessTools.Field(scrollSpyType, "_entries");
            _scrollSpyScrollRectField = AccessTools.Field(scrollSpyType, "_scrollRect");
            _scrollSpyNavGroupField = AccessTools.Field(scrollSpyType, "_navToggleGroup");
            _scrollSpyEntryNavBtnField = AccessTools.Field(scrollSpyEntryType, "NavButtonRoot");
            _scrollSpyEntrySectionField = AccessTools.Field(scrollSpyEntryType, "SectionRoot");
            patcher.TryPatch(
                scrollSpyType,
                "Awake",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(ScrollSpyControllerAwakePrefix)),
                optional: true,
                label: "NativeUi.ScrollSpyController.Awake");
        }

        // 锚点四回退路径：OptionsDialogController.Awake（仅在 ScrollSpyController 未注入成功时安全兜底）
        var optType = GameInspector.FindTypeSafe("OptionsDialogController");
        if (optType != null)
        {
            _optionsGameplayBtnField = AccessTools.Field(optType, "_gameplayButton");
            _optionsOnCloseBtnClickMethod = AccessTools.Method(optType, "OnCloseButtonClick", Type.EmptyTypes);
            patcher.TryPatch(
                optType,
                "Awake",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(NativeMenuEmbedModule), nameof(OptionsDialogAwakePostfix)),
                optional: true,
                label: "NativeUi.OptionsDialogController.Awake");
        }
    }

    // ── 锚点一实现：主大厅 7 大模式与预设原生直达选择器 ───────────────────────

    private static void PlaymodeSelectionInitializePostfix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            MainThreadDispatcher.Enqueue(() => Instance?.MountLobbyModeSelector(__instance));
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeMenuEmbed] PlaymodeSelectionInitializePostfix 异常已拦截: " + ex.Message);
        }
    }

    private static void MainMenuBaseViewOnEnablePostfix(Component __instance)
    {
        if (__instance == null || Instance == null) return;
        try
        {
            var f = _playmodeViewFieldCache.GetOrAdd(
                __instance.GetType(),
                static t => AccessTools.Field(t, "_playmodeSelectionView"));
            if (f?.GetValue(__instance) is Component comp && comp != null)
            {
                MainThreadDispatcher.Enqueue(() => Instance?.MountLobbyModeSelector(comp));
            }
            MainThreadDispatcher.Enqueue(() => Instance?.MountMainMenuHistoryButton(__instance));
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L581", diagEx); }
    }

    private static void HeroSelectPopupShowPostfix(Component __instance)
    {
        if (__instance == null || Instance == null) return;
        try
        {
            MainThreadDispatcher.Enqueue(() => Instance?.MountHeroSelectHistoryButton(__instance));
            // HeroSelectPopupController.Show 为 async void，首次打开后子节点会在 InitializeIfNeeded 完成后激活，补一帧安全校准
            MainThreadDispatcher.EnqueueNextFrame(() => Instance?.MountHeroSelectHistoryButton(__instance));
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:HeroSelectPopupShowPostfix", diagEx); }
    }

    private static void MainMenuRequestPopupPostfix(Component __instance, object __0)
    {
        if (__instance == null || Instance == null || __0 == null) return;
        try
        {
            if (!string.Equals(__0.ToString(), "HeroSelect", StringComparison.OrdinalIgnoreCase)) return;
            object popupEntry = _mainMenuGetPopupMethod?.Invoke(__instance, new[] { __0 });
            if (popupEntry == null) return;
            _menuPopupObjectProp ??= AccessTools.Property(popupEntry.GetType(), "PopupObject");
            if (_menuPopupObjectProp?.GetValue(popupEntry) is Component popupComp && popupComp != null)
            {
                MainThreadDispatcher.Enqueue(() => Instance?.MountHeroSelectHistoryButton(popupComp));
                MainThreadDispatcher.EnqueueNextFrame(() => Instance?.MountHeroSelectHistoryButton(popupComp));
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:MainMenuRequestPopupPostfix", diagEx); }
    }

    internal void RefreshHistoryEntryBadges(int enabledCount)
    {
        if (_mainMenuHistoryBtnLabel == null) return;
        _mainMenuHistoryBtnLabel.text = enabledCount > 0
            ? $"历史图鉴 ({enabledCount})"
            : "历史图鉴";
    }

    internal (bool MainMenuFound, bool MainMenuActive, bool HeroSelectFound, bool HeroSelectActive) GetHistoryEntryButtonStatus()
    {
        if (_heroSelectHistoryBtnGo == null)
        {
            TryMountActiveHeroSelectPopupIfVisible();
        }
        bool mmFound = _mainMenuHistoryBtnGo != null;
        bool mmActive = mmFound && _mainMenuHistoryBtnGo.activeInHierarchy;
        bool hsFound = _heroSelectHistoryBtnGo != null;
        bool hsActive = hsFound && _heroSelectHistoryBtnGo.activeInHierarchy;
        return (mmFound, mmActive, hsFound, hsActive);
    }

    private void TryMountActiveHeroSelectPopupIfVisible()
    {
        try
        {
            var ctrlType = GameInspector.FindTypeSafe("TheBazaar.UI.Menu.MainMenuController");
            if (ctrlType == null) return;
            var ctrl = UnityEngine.Object.FindFirstObjectByType(ctrlType, FindObjectsInactive.Exclude) as Component;
            if (ctrl == null) return;

            var popupsFi = AccessTools.Field(ctrlType, "_menuPopups");
            if (popupsFi?.GetValue(ctrl) is not Array arr || arr.Length == 0) return;

            for (int i = 0; i < arr.Length; i++)
            {
                object entry = arr.GetValue(i);
                if (entry == null) continue;
                var typeField = AccessTools.Field(entry.GetType(), "PopupType");
                object pType = typeField?.GetValue(entry);
                if (pType == null || !string.Equals(pType.ToString(), "HeroSelect", StringComparison.OrdinalIgnoreCase)) continue;

                _menuPopupObjectProp ??= AccessTools.Property(entry.GetType(), "PopupObject");
                if (_menuPopupObjectProp?.GetValue(entry) is Component popupComp && popupComp != null && popupComp.gameObject.activeInHierarchy)
                {
                    MountHeroSelectHistoryButton(popupComp);
                }
                break;
            }
        }
        catch { }
    }

    /// <summary>
    /// 1:1 克隆主大厅原版 _loadoutButton（BazaarButtonController），保留原版 BazaarSelectableGraphics 与 SoundUIEmitter，
    /// 自然融入左侧按钮簇，零角落浮窗感、零 CreateCard 拼布。
    /// </summary>
    private void MountMainMenuHistoryButton(Component mainMenuView)
    {
        if (mainMenuView == null) return;
        try
        {
            var loadoutFi = _loadoutBtnFieldCache.GetOrAdd(
                mainMenuView.GetType(),
                static t => AccessTools.Field(t, "_loadoutButton"));
            var heroFi = _heroSelectBtnFieldCache.GetOrAdd(
                mainMenuView.GetType(),
                static t => AccessTools.Field(t, "_heroSelectButton"));

            Component loadoutComp = loadoutFi?.GetValue(mainMenuView) as Component;
            Component heroComp = heroFi?.GetValue(mainMenuView) as Component;
            Component anchorComp = loadoutComp != null ? loadoutComp : heroComp;
            if (anchorComp == null || anchorComp.transform == null || anchorComp.transform.parent == null) return;
            if (loadoutComp != null) _loadoutButtonTemplateGo = loadoutComp.gameObject;

            Transform parent = anchorComp.transform.parent;
            Transform existing = parent.Find(MainMenuHistoryBtnName);
            if (existing != null)
            {
                _mainMenuHistoryBtnGo = existing.gameObject;
                _mainMenuHistoryBtnLabel = FindBestButtonLabel(existing.gameObject);
                existing.gameObject.SetActive(true);
                RefreshHistoryEntryBadges(Historical.HistoricalCompendiumModule.Instance?.EnabledCount ?? 0);
                return;
            }

            GameObject cloned = CloneVanillaBazaarButton(
                anchorComp.gameObject,
                parent,
                MainMenuHistoryBtnName,
                "历史图鉴",
                () => Historical.HistoricalCompendiumModule.Instance?.OpenFromMainMenu(),
                out TMP_Text labelTmp);
            if (cloned == null) return;

            // 若父节点无 LayoutGroup，则按 _heroSelectButton -> _loadoutButton 的真实垂直步距自然延续排布，并钳在父安全区内防遮挡
            if (parent.GetComponent<LayoutGroup>() == null
                && cloned.transform is RectTransform clonedRt
                && anchorComp.transform is RectTransform anchorRt)
            {
                clonedRt.anchorMin = anchorRt.anchorMin;
                clonedRt.anchorMax = anchorRt.anchorMax;
                clonedRt.pivot = anchorRt.pivot;
                clonedRt.sizeDelta = anchorRt.sizeDelta;
                clonedRt.localScale = anchorRt.localScale;
                clonedRt.localRotation = anchorRt.localRotation;

                float btnH = Mathf.Max(anchorRt.rect.height, Mathf.Abs(anchorRt.sizeDelta.y), 56f);
                // 稳稳排在 _loadoutButton（「装备收藏品」）正下方一个标准步距，绝不向上翻转压盖 _heroSelectButton（「更换英雄」）
                float stepDown = btnH + 14f;
                if (loadoutComp != null && heroComp != null
                    && loadoutComp.transform.parent == heroComp.transform.parent
                    && heroComp.transform is RectTransform heroRt
                    && loadoutComp.transform is RectTransform lRt)
                {
                    float deltaAbs = Mathf.Abs(lRt.anchoredPosition.y - heroRt.anchoredPosition.y);
                    if (deltaAbs >= btnH * 0.7f && deltaAbs <= btnH * 2.6f)
                    {
                        stepDown = deltaAbs;
                    }
                }

                clonedRt.anchoredPosition = anchorRt.anchoredPosition + new Vector2(0f, -stepDown);
            }
            else
            {
                int anchorIdx = anchorComp.transform.GetSiblingIndex();
                cloned.transform.SetSiblingIndex(Mathf.Clamp(anchorIdx + 1, 0, parent.childCount - 1));
                if (parent is RectTransform prt) LayoutRebuilder.ForceRebuildLayoutImmediate(prt);
            }

            cloned.SetActive(true);
            _mainMenuHistoryBtnGo = cloned;
            _mainMenuHistoryBtnLabel = labelTmp;
            TrackClonedButton(cloned);
            RefreshHistoryEntryBadges(Historical.HistoricalCompendiumModule.Instance?.EnabledCount ?? 0);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeMenuEmbed] 主大厅「历史图鉴」原生按钮注入异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 在选英雄弹窗（兼容 HeroSelectPopupController 与 MainMenuController.GetPopup(HeroSelect).PopupObject）
    /// 顶部居中空白区 1:1 克隆主大厅鎏金原版按钮放置「查看本英雄历史卡」，避开双排英雄卡、右上关闭键与底部就绪栏。
    /// </summary>
    private void MountHeroSelectHistoryButton(Component heroSelectPopup)
    {
        if (heroSelectPopup == null || !heroSelectPopup.gameObject.activeInHierarchy) return;
        try
        {
            Transform targetParent = heroSelectPopup.transform;
            Transform existing = targetParent.Find(HeroSelectHistoryBtnName);
            if (existing != null)
            {
                _heroSelectHistoryBtnGo = existing.gameObject;
                existing.gameObject.SetActive(true);
                return;
            }

            // 优先克隆主大厅原版鎏金 _loadoutButton 模板，确保 100% 鎏金本体质感；兜底取弹窗内 _exitButton
            GameObject templateGo = _loadoutButtonTemplateGo;
            if (templateGo == null && _mainMenuHistoryBtnGo != null) templateGo = _mainMenuHistoryBtnGo;
            if (templateGo == null)
            {
                Component exitComp = _heroSelectExitBtnField?.GetValue(heroSelectPopup) as Component;
                if (exitComp != null) templateGo = exitComp.gameObject;
            }
            if (templateGo == null) return;

            GameObject cloned = CloneVanillaBazaarButton(
                templateGo,
                targetParent,
                HeroSelectHistoryBtnName,
                "本英雄历史卡",
                () => Historical.HistoricalCompendiumModule.Instance?.OpenForCurrentSelectedHero(),
                out TMP_Text labelTmp);
            if (cloned == null) return;

            if (cloned.transform is RectTransform clonedRt)
            {
                // 直接继承 _loadoutButton 在高分 Canvas 下的真实原生尺寸与缩放，稳居中于第一排 5 英雄卡正上方宽裕空白区
                float srcW = 300f;
                float srcH = 90f;
                Vector3 srcScale = Vector3.one;
                if (templateGo.transform is RectTransform srcRt)
                {
                    srcW = Mathf.Max(srcRt.rect.width, Mathf.Abs(srcRt.sizeDelta.x), 300f);
                    srcH = Mathf.Max(srcRt.rect.height, Mathf.Abs(srcRt.sizeDelta.y), 90f);
                    srcScale = srcRt.localScale;
                }
                clonedRt.anchorMin = new Vector2(0.5f, 1f);
                clonedRt.anchorMax = new Vector2(0.5f, 1f);
                clonedRt.pivot = new Vector2(0.5f, 1f);
                clonedRt.localRotation = Quaternion.identity;
                clonedRt.localScale = srcScale;
                clonedRt.sizeDelta = new Vector2(srcW * 1.38f, srcH);
                clonedRt.anchoredPosition = new Vector2(0f, -srcH * 0.45f);
            }
            if (labelTmp != null)
            {
                // 完整保留原版金字字号/居中对齐/材质，仅禁折行防 6 字标题被裁剪
                labelTmp.textWrappingMode = TextWrappingModes.NoWrap;
                labelTmp.overflowMode = TextOverflowModes.Overflow;
            }

            cloned.SetActive(true);
            _heroSelectHistoryBtnGo = cloned;
            TrackClonedButton(cloned);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeMenuEmbed] 选英雄页「查看本英雄历史卡」原生按钮注入异常: " + ex.Message);
        }
    }

    internal static GameObject CloneVanillaBazaarButton(
        GameObject templateGo,
        Transform targetParent,
        string newName,
        string labelText,
        Action onClick,
        out TMP_Text primaryLabel)
    {
        primaryLabel = null;
        if (templateGo == null || targetParent == null) return null;

        var stage = new GameObject("__BazaarNativeCloneStage", typeof(RectTransform));
        stage.SetActive(false);
        stage.transform.SetParent(targetParent, worldPositionStays: false);

        GameObject cloned = null;
        try
        {
            cloned = UnityEngine.Object.Instantiate(templateGo, stage.transform, worldPositionStays: false);
            cloned.name = newName;
            cloned.layer = targetParent.gameObject.layer;

            // 在非激活暂存容器内剥离多语言覆写与旧业务钩子，100% 保留 BazaarButtonController / BazaarSelectableGraphics / SoundUIEmitter
            var mbs = cloned.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
            for (int i = 0; i < mbs.Length; i++)
            {
                var mb = mbs[i];
                if (mb == null) continue;
                string fn = mb.GetType().FullName ?? mb.GetType().Name;
                if (fn.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0
                    || fn.IndexOf("UICueActivator", StringComparison.OrdinalIgnoreCase) >= 0
                    || fn.IndexOf("ButtonCustom", StringComparison.OrdinalIgnoreCase) >= 0
                    || fn.IndexOf("RedDot", StringComparison.OrdinalIgnoreCase) >= 0
                    || fn.IndexOf("Badge", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    try { mb.enabled = false; UnityEngine.Object.DestroyImmediate(mb); }
                    catch { try { UnityEngine.Object.Destroy(mb); } catch { } }
                }
            }

            TMP_FontAsset cjkFont = CustomGameplayUI.Instance?.GetActiveUiFont() ?? TMP_Settings.defaultFontAsset;
            primaryLabel = FindBestButtonLabel(cloned);

            // 若是 BazaarButtonController，隐藏原图标（防止显示"装扮/返回"原图标）并同步设置 ButtonText
            var bbcType = GameInspector.FindTypeSafe("BazaarButtonController");
            Component bbc = bbcType != null ? cloned.GetComponent(bbcType) : null;
            if (bbc != null && bbcType != null)
            {
                var iconF = AccessTools.Field(bbcType, "ButtonIcon");
                if (iconF?.GetValue(bbc) is Image iconImg && iconImg != null)
                {
                    iconImg.enabled = false;
                }
                var textF = AccessTools.Field(bbcType, "ButtonText");
                if (textF?.GetValue(bbc) is TMP_Text bbcTmp && bbcTmp != null)
                {
                    primaryLabel = bbcTmp;
                }
                var holdF = AccessTools.Field(bbcType, "HoldToClick");
                if (holdF?.GetValue(bbc) is GameObject holdGo && holdGo != null)
                {
                    holdGo.SetActive(false);
                }
            }

            if (primaryLabel != null)
            {
                EnsureTextSupportsChinese(primaryLabel, cjkFont, labelText);
                primaryLabel.text = labelText;
                primaryLabel.textWrappingMode = TextWrappingModes.NoWrap;
                primaryLabel.overflowMode = TextOverflowModes.Ellipsis;
                primaryLabel.alignment = TextAlignmentOptions.Center;
            }

            // 清除克隆自原版的所有持久化/运行时监听，仅绑定新点击回调
            var btn = cloned.GetComponent<Button>() ?? cloned.GetComponentInChildren<Button>(includeInactive: true);
            if (btn != null)
            {
                btn.onClick = new Button.ButtonClickedEvent();
                btn.interactable = true;
                btn.onClick.AddListener(() => onClick?.Invoke());
            }

            cloned.transform.SetParent(targetParent, worldPositionStays: false);
            return cloned;
        }
        finally
        {
            try { UnityEngine.Object.DestroyImmediate(stage); }
            catch { try { UnityEngine.Object.Destroy(stage); } catch { } }
        }
    }

    private static TMP_Text FindBestButtonLabel(GameObject go)
    {
        if (go == null) return null;
        var texts = go.GetComponentsInChildren<TMP_Text>(includeInactive: true);
        TMP_Text best = null;
        for (int i = 0; i < texts.Length; i++)
        {
            var t = texts[i];
            if (t == null) continue;
            if (t.name.IndexOf("Hold", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (best == null || (t.gameObject.activeSelf && !best.gameObject.activeSelf) || t.fontSize > best.fontSize)
            {
                best = t;
            }
        }
        return best;
    }

    private static void EnsureTextSupportsChinese(TMP_Text tmp, TMP_FontAsset fallbackCjk, string sample)
    {
        if (tmp == null || fallbackCjk == null) return;
        try
        {
            if (tmp.font != null && tmp.font.HasCharacter('历', searchFallbacks: true, tryAddCharacter: true)
                && tmp.font.HasCharacter('图', searchFallbacks: true, tryAddCharacter: true))
            {
                return;
            }
        }
        catch { }
        tmp.font = fallbackCjk;
    }

    private sealed class HeaderRowSyncBehavior : MonoBehaviour
    {
        public Action OnChildrenChanged;
        private void OnTransformChildrenChanged() => OnChildrenChanged?.Invoke();
    }

    private readonly HashSet<int> _nudgedPlayClusterParentIds = new();

    private void EnsurePlayClusterClearance(Transform parent, Component playmodeAnchor, float barTopY)
    {
        if (parent == null) return;
        int parentId = parent.GetInstanceID();
        if (_nudgedPlayClusterParentIds.Contains(parentId)) return;

        try
        {
            if (parent is not RectTransform parentRt) return;

            // 查找同级或祖先 MainMenuBaseView 上的 _playButton 与 playmodeAnchor，按实际像素间隙做一次性温和上移，
            // 确保放大后的模式选择面板绝不遮挡「就绪」主按钮。
            RectTransform playBtnRt = null;
            var mainMenuViewType = GameInspector.FindTypeSafe("TheBazaar.UI.MainMenu.MainMenuBaseView", "MainMenuBaseView");
            if (mainMenuViewType != null)
            {
                Component menuView = parent.GetComponentInParent(mainMenuViewType);
                if (menuView != null)
                {
                    var playField = AccessTools.Field(mainMenuViewType, "_playButton");
                    if (playField?.GetValue(menuView) is Component playComp && playComp != null)
                    {
                        playBtnRt = playComp.transform as RectTransform;
                    }
                }
            }

            if (playBtnRt == null) return;

            var corners = new Vector3[4];
            playBtnRt.GetWorldCorners(corners);
            float minLocalY = float.MaxValue;
            for (int i = 0; i < 4; i++)
            {
                Vector3 localPt = parentRt.InverseTransformPoint(corners[i]);
                if (localPt.y < minLocalY) minLocalY = localPt.y;
            }

            float playBottomFromParentBottom = minLocalY - parentRt.rect.yMin;
            const float desiredGap = 12f;
            float neededLift = (barTopY + desiredGap) - playBottomFromParentBottom;
            if (neededLift > 2f && neededLift <= 120f)
            {
                float lift = Mathf.Min(neededLift, 86f);
                playBtnRt.anchoredPosition = new Vector2(playBtnRt.anchoredPosition.x, playBtnRt.anchoredPosition.y + lift);

                if (playmodeAnchor != null && playmodeAnchor.transform is RectTransform pmRt && pmRt != playBtnRt && !pmRt.IsChildOf(playBtnRt))
                {
                    pmRt.anchoredPosition = new Vector2(pmRt.anchoredPosition.x, pmRt.anchoredPosition.y + lift);
                }

                _nudgedPlayClusterParentIds.Add(parentId);
            }
        }
        catch (Exception diagEx)
        {
            global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:EnsurePlayClusterClearance", diagEx);
        }
    }

    private void MountLobbyModeSelector(Component playmodeAnchor)
    {
        if (playmodeAnchor == null) return;
        try
        {
            Transform parent = playmodeAnchor.transform.parent != null ? playmodeAnchor.transform.parent : playmodeAnchor.transform;
            if (parent == null) return;

            Transform existing = parent.Find("BazaarNativeLobbyModeBar");
            if (existing != null)
            {
                _embeddedLobbyModeBarGo = existing.gameObject;
                RefreshLobbyModeBarVisuals();
                return;
            }

            // D4-P1-11 + B024-UI：优先使用含 CJK 回退链的字体防止中文按钮变豆腐块，并按父容器安全区尺寸自适应放大，
            // 彻底根治大厅右下角模式面板字小、矮扁、拥挤费眼的问题，同时确保不遮挡「就绪」主按钮、不超出底边。
            TMP_Text sampleTmp = playmodeAnchor.GetComponentInChildren<TMP_Text>(true);
            TMP_FontAsset nativeFont = CustomGameplayUI.Instance?.GetActiveUiFont()
                ?? (sampleTmp != null ? sampleTmp.font : null)
                ?? TMP_Settings.defaultFontAsset;

            var barGo = new GameObject("BazaarNativeLobbyModeBar", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            barGo.transform.SetParent(parent, worldPositionStays: false);
            _embeddedLobbyModeBarGo = barGo;

            float availW = (parent is RectTransform prt && prt.rect.width > 240f) ? prt.rect.width : 1920f;
            float availH = (parent is RectTransform prtH && prtH.rect.height > 240f) ? prtH.rect.height : 1080f;
            float clampedBarW = Mathf.Clamp(availW - 48f, 680f, 880f);
            var options = GetRegisteredPlaymodeOptions();
            bool singleRow = options.Count <= 6;
            float barH = singleRow
                ? Mathf.Clamp(availH * 0.105f, 106f, 118f)
                : Mathf.Clamp(availH * 0.162f, 158f, 178f);
            const float bottomMargin = 14f;

            var rt = barGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 0f);
            rt.anchorMax = new Vector2(1f, 0f);
            rt.pivot = new Vector2(1f, 0f);
            rt.anchoredPosition = new Vector2(-24f, bottomMargin);
            rt.sizeDelta = new Vector2(clampedBarW, barH);

            EnsurePlayClusterClearance(parent, playmodeAnchor, bottomMargin + barH);

            var bgImg = barGo.GetComponent<Image>();
            bgImg.color = new Color(0.06f, 0.055f, 0.095f, 0.95f);

            var outline = barGo.AddComponent<Outline>();
            outline.effectColor = new Color(0.88f, 0.72f, 0.26f, 0.90f);
            outline.effectDistance = new Vector2(1.8f, -1.8f);

            var vlg = barGo.GetComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(14, 14, 10, 10);
            vlg.spacing = 8f;
            vlg.childAlignment = TextAnchor.MiddleCenter;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = false;

            // 顶栏标题与当前选中说明 + 一键直达功能入口
            var topRow = new GameObject("HeaderRow", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            topRow.transform.SetParent(barGo.transform, false);
            var topSync = topRow.AddComponent<HeaderRowSyncBehavior>();
            topSync.OnChildrenChanged = NormalizeExternalHeaderButtons;
            var topLe = topRow.AddComponent<LayoutElement>();
            topLe.preferredHeight = 34f;
            var topHlg = topRow.GetComponent<HorizontalLayoutGroup>();
            topHlg.spacing = 8f;
            topHlg.childAlignment = TextAnchor.MiddleLeft;
            topHlg.childControlWidth = true;
            topHlg.childControlHeight = true;
            topHlg.childForceExpandWidth = false;
            topHlg.childForceExpandHeight = true;

            var hintGo = new GameObject("ModeHint", typeof(RectTransform));
            hintGo.transform.SetParent(topRow.transform, false);
            var hintLe = hintGo.AddComponent<LayoutElement>();
            hintLe.flexibleWidth = 1f;
            hintLe.minWidth = 200f;
            _lobbyModeHintText = hintGo.AddComponent<TextMeshProUGUI>();
            if (nativeFont != null) _lobbyModeHintText.font = nativeFont;
            _lobbyModeHintText.fontSize = 16.5f;
            _lobbyModeHintText.fontStyle = FontStyles.Bold;
            _lobbyModeHintText.enableAutoSizing = true;
            _lobbyModeHintText.fontSizeMin = 13.5f;
            _lobbyModeHintText.fontSizeMax = 16.5f;
            _lobbyModeHintText.textWrappingMode = TextWrappingModes.NoWrap;
            _lobbyModeHintText.overflowMode = TextOverflowModes.Ellipsis;
            _lobbyModeHintText.color = NativeUguiFactory.ColGold;
            _lobbyModeHintText.alignment = TextAlignmentOptions.MidlineLeft;
            _lobbyModeHintText.raycastTarget = false;

            CreateCompactNativeActionBtn(topRow.transform, nativeFont, "历史图鉴", () => Historical.HistoricalCompendiumModule.Instance?.OpenFromMainMenu(), 90f);
            CreateCompactNativeActionBtn(topRow.transform, nativeFont, "全部玩法 (F8)", () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Normal), 118f);
            CreateCompactNativeActionBtn(topRow.transform, nativeFont, "Mod", () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Workshop), 68f);
            CreateCompactNativeActionBtn(topRow.transform, nativeFont, "社交", () => OpenWorkspacePanelTab(CustomGameplayUI.UiTab.Social), 68f);

            // 5 核心主模式单行舒展排布（第三方 Mod 若额外注册 >6 个则自动回退双行，告别 13 枚按钮轰炸）
            _lobbyModeChips.Clear();
            int firstRowCount = singleRow ? options.Count : Math.Max(1, (options.Count + 1) / 2);
            float chipRowH = singleRow
                ? Mathf.Clamp(barH - 20f - 34f - 8f, 44f, 54f)
                : Mathf.Clamp((barH - 20f - 34f - 16f) * 0.5f, 44f, 54f);

            HorizontalLayoutGroup CreateChipRow(string rowName)
            {
                var rowGo = new GameObject(rowName, typeof(RectTransform), typeof(HorizontalLayoutGroup));
                rowGo.transform.SetParent(barGo.transform, false);
                var rowLe = rowGo.AddComponent<LayoutElement>();
                rowLe.preferredHeight = chipRowH;
                var rowHlg = rowGo.GetComponent<HorizontalLayoutGroup>();
                rowHlg.spacing = 8f;
                rowHlg.childControlWidth = true;
                rowHlg.childControlHeight = true;
                rowHlg.childForceExpandWidth = true;
                rowHlg.childForceExpandHeight = true;
                return rowHlg;
            }

            var chipRowTop = CreateChipRow("ModeChipsRowTop");
            var chipRowBottom = options.Count > firstRowCount ? CreateChipRow("ModeChipsRowBottom") : chipRowTop;

            for (int optIdx = 0; optIdx < options.Count; optIdx++)
            {
                var captured = options[optIdx];
                Transform targetRow = optIdx < firstRowCount ? chipRowTop.transform : chipRowBottom.transform;
                var chipGo = new GameObject("ModeChip_" + captured.Id, typeof(RectTransform), typeof(Image), typeof(Button));
                chipGo.transform.SetParent(targetRow, false);

                var chipImg = chipGo.GetComponent<Image>();
                var chipOutline = chipGo.AddComponent<Outline>();
                chipOutline.effectColor = new Color(0.50f, 0.45f, 0.58f, 0.72f);
                chipOutline.effectDistance = new Vector2(1.4f, -1.4f);

                // 底部 3px 选中金条（替代旧版覆盖整张按钮的半透明纯色 Border，确保文字锐利清晰）
                var accentGo = new GameObject("Border", typeof(RectTransform), typeof(Image));
                accentGo.transform.SetParent(chipGo.transform, false);
                var bRt = accentGo.GetComponent<RectTransform>();
                bRt.anchorMin = new Vector2(0f, 0f);
                bRt.anchorMax = new Vector2(1f, 0f);
                bRt.pivot = new Vector2(0.5f, 0f);
                bRt.anchoredPosition = Vector2.zero;
                bRt.sizeDelta = new Vector2(0f, 3.5f);
                var bImg = accentGo.GetComponent<Image>();
                bImg.raycastTarget = false;

                var lblGo = new GameObject("Label", typeof(RectTransform));
                lblGo.transform.SetParent(chipGo.transform, false);
                var lRt = lblGo.GetComponent<RectTransform>();
                lRt.anchorMin = Vector2.zero;
                lRt.anchorMax = Vector2.one;
                lRt.offsetMin = new Vector2(8f, 4f);
                lRt.offsetMax = new Vector2(-8f, -4f);
                var lbl = lblGo.AddComponent<TextMeshProUGUI>();
                if (nativeFont != null) lbl.font = nativeFont;
                lbl.text = captured.Title;
                lbl.fontSize = 17f;
                lbl.fontStyle = FontStyles.Bold;
                lbl.enableAutoSizing = true;
                lbl.fontSizeMin = 14f;
                lbl.fontSizeMax = 17.5f;
                lbl.alignment = TextAlignmentOptions.Center;
                lbl.raycastTarget = false;
                lbl.textWrappingMode = TextWrappingModes.NoWrap;
                lbl.overflowMode = TextOverflowModes.Ellipsis;

                var btn = chipGo.GetComponent<Button>();
                btn.targetGraphic = chipImg;
                var cb = btn.colors;
                cb.normalColor = Color.white;
                cb.highlightedColor = new Color(1.16f, 1.12f, 1.06f, 1f);
                cb.pressedColor = new Color(0.88f, 0.84f, 0.78f, 1f);
                cb.selectedColor = Color.white;
                cb.fadeDuration = 0.08f;
                btn.colors = cb;
                btn.onClick.AddListener(() =>
                {
                    captured.OnSelected?.Invoke();
                });

                _lobbyModeChips[captured.Id] = (chipImg, bImg, lbl);
            }

            RefreshLobbyModeBarVisuals();
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeMenuEmbed] 挂载主大厅 10 模式直达栏异常: " + ex.Message);
        }
    }

    private static void CreateCompactNativeActionBtn(Transform parent, TMP_FontAsset font, string label, Action onClick, float width)
    {
        var go = new GameObject("QuickBtn_" + label, typeof(RectTransform), typeof(Image), typeof(Button));
        go.transform.SetParent(parent, false);
        var le = go.AddComponent<LayoutElement>();
        le.preferredWidth = width;
        le.preferredHeight = 32f;

        var img = go.GetComponent<Image>();
        img.color = new Color(0.24f, 0.19f, 0.10f, 0.96f);

        var outline = go.AddComponent<Outline>();
        outline.effectColor = new Color(0.86f, 0.70f, 0.28f, 0.72f);
        outline.effectDistance = new Vector2(1.1f, -1.1f);

        var txtGo = new GameObject("Txt", typeof(RectTransform));
        txtGo.transform.SetParent(go.transform, false);
        var rt = txtGo.GetComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(4f, 2f);
        rt.offsetMax = new Vector2(-4f, -2f);

        var tmp = txtGo.AddComponent<TextMeshProUGUI>();
        if (font != null) tmp.font = font;
        tmp.text = label;
        tmp.fontSize = 14.5f;
        tmp.fontStyle = FontStyles.Bold;
        tmp.color = NativeUguiFactory.ColGold;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.raycastTarget = false;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;

        var btn = go.GetComponent<Button>();
        btn.targetGraphic = img;
        var cb = btn.colors;
        cb.normalColor = Color.white;
        cb.highlightedColor = new Color(1.18f, 1.12f, 1.0f, 1f);
        cb.pressedColor = new Color(0.85f, 0.80f, 0.72f, 1f);
        cb.fadeDuration = 0.08f;
        btn.colors = cb;
        btn.onClick.AddListener(() => onClick?.Invoke());
    }

    private void NormalizeExternalHeaderButtons()
    {
        if (_embeddedLobbyModeBarGo == null) return;
        Transform headerRow = _embeddedLobbyModeBarGo.transform.Find("HeaderRow");
        if (headerRow == null) return;

        Transform arenaBtn = headerRow.Find("QuickBtn_ArenaBridge");
        if (arenaBtn == null) return;

        var le = arenaBtn.GetComponent<LayoutElement>();
        if (le != null)
        {
            if (le.preferredWidth < 96f) le.preferredWidth = 98f;
            if (le.preferredHeight < 32f) le.preferredHeight = 32f;
        }
        var tmp = arenaBtn.GetComponentInChildren<TextMeshProUGUI>(true);
        if (tmp != null && tmp.fontSize < 14.5f)
        {
            tmp.fontSize = 14.5f;
            tmp.fontStyle = FontStyles.Bold;
        }
    }

    internal void RefreshLobbyModeBarVisuals()
    {
        if (_embeddedLobbyModeBarGo == null) return;
        NormalizeExternalHeaderButtons();

        var options = GetRegisteredPlaymodeOptions();
        bool isCustomPreset = string.Equals(_selectedQuickModeId, "custom", StringComparison.OrdinalIgnoreCase);
        NativePlaymodeOptionDescriptor active = isCustomPreset
            ? null
            : (options.FirstOrDefault(x => string.Equals(x.Id, _selectedQuickModeId, StringComparison.OrdinalIgnoreCase))
               ?? options.FirstOrDefault());

        if (_lobbyModeHintText != null)
        {
            string liveCombined = CustomGameplayUI.Instance?.GetCurrentNormalCombinedModeSummaryZh();
            if (!string.IsNullOrWhiteSpace(liveCombined))
            {
                _lobbyModeHintText.text = $"<color=#F4D37A>下局玩法：</color><color=#FFFFFF>{liveCombined}</color>";
            }
            else if (isCustomPreset)
            {
                _lobbyModeHintText.text = "<color=#F4D37A>下局玩法：</color><color=#6EE7B7>自定义规则</color>  <color=#C8C2B4>· 按 F8 查看明细</color>";
            }
            else if (active != null)
            {
                _lobbyModeHintText.text = $"<color=#F4D37A>下局玩法：</color><color=#FFFFFF>{active.Title}</color>  <color=#D6CFC2>· {active.Subtitle}</color>";
            }
        }

        foreach (var kv in _lobbyModeChips)
        {
            bool selected = string.Equals(kv.Key, _selectedQuickModeId, StringComparison.OrdinalIgnoreCase);
            if (kv.Value.Bg != null)
            {
                kv.Value.Bg.color = selected
                    ? new Color(0.60f, 0.43f, 0.10f, 0.99f)
                    : new Color(0.14f, 0.14f, 0.21f, 0.96f);

                var chipOutline = kv.Value.Bg.GetComponent<Outline>();
                if (chipOutline != null)
                {
                    chipOutline.effectColor = selected
                        ? new Color(1.0f, 0.86f, 0.36f, 1.0f)
                        : new Color(0.48f, 0.43f, 0.56f, 0.72f);
                }
            }
            if (kv.Value.Border != null)
            {
                kv.Value.Border.color = selected
                    ? new Color(1.0f, 0.88f, 0.40f, 1.0f)
                    : new Color(0.45f, 0.40f, 0.54f, 0.35f);
            }
            if (kv.Value.Label != null)
            {
                kv.Value.Label.color = selected ? Color.white : new Color(0.95f, 0.93f, 0.87f, 1f);
                kv.Value.Label.fontStyle = FontStyles.Bold;
            }
        }
    }

    // ── 锚点二实现：左侧原生导航抽屉注入（哨兵 SceneID 9001..9003） ─────────

    private static Type _localizableTextType;

    private static int? TryExtractTraversableSceneId(object item, PropertyInfo sceneProp, FieldInfo sceneField)
    {
        if (item == null) return null;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        // D4-P2-2：真实数据模型 TraversableScenesSO+TraversableScene 字段名为 ID (SceneID)，移除无效回退反射探测
        Type t = item.GetType();
        object directId = t.GetField("ID", flags)?.GetValue(item);
        if (directId != null)
        {
            return Convert.ToInt32(directId);
        }

        // 兼容旧版包装对象（含 Scene/_scene 字段）
        object sceneObj = sceneProp?.GetValue(item) ?? sceneField?.GetValue(item);
        if (sceneObj != null)
        {
            object nestedId = sceneObj.GetType().GetField("ID", flags)?.GetValue(sceneObj);
            if (nestedId != null)
            {
                return Convert.ToInt32(nestedId);
            }
        }
        return null;
    }

    private static object TryCreateLocalizableText(string text)
    {
        _localizableTextType ??= GameInspector.FindTypeSafe("TheBazaar.Utilities.LocalizableText", "LocalizableText");
        if (_localizableTextType == null) return null;
        var ctor = _localizableTextType.GetConstructor(new[] { typeof(string) });
        return ctor?.Invoke(new object[] { text ?? string.Empty });
    }

    private static void NavigationMenuPopulateDataPostfix(object __instance)
    {
        if (__instance == null || Instance == null || _navDataField == null) return;
        try
        {
            if (_navDataField.GetValue(__instance) is not IList dataList || dataList.Count == 0) return;

            object templateData = dataList[0];
            if (templateData == null) return;
            Type dataItemType = templateData.GetType();
            var sceneProp = dataItemType.GetProperty("Scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var sceneField = dataItemType.GetField("Scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                ?? dataItemType.GetField("_scene", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            var entries = Instance.GetRegisteredNavEntries();
            if (entries.Count == 0 || _sceneIdEnumType == null) return;

            // 收集已有 SceneID（含哨兵 ID 9001..9003）防重复注入
            var existingIds = new HashSet<int>();
            foreach (var item in dataList)
            {
                int? sid = TryExtractTraversableSceneId(item, sceneProp, sceneField);
                if (sid.HasValue) existingIds.Add(sid.Value);
            }

            bool addedAny = false;
            foreach (var entry in entries)
            {
                if (existingIds.Contains(entry.SentinelSceneId)) continue;
                object sentinelItem = TryCreateSentinelNavData(dataItemType, templateData, entry);
                if (sentinelItem != null)
                {
                    dataList.Add(sentinelItem);
                    existingIds.Add(entry.SentinelSceneId);
                    addedAny = true;
                }
            }
            if (addedAny)
            {
                Instance.TrackNavDataList(dataList);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[NativeMenuEmbed] 左侧抽屉注入回退静默跳过: " + ex.Message);
        }
    }

    private void TrackNavDataList(IList dataList)
    {
        if (dataList == null) return;
        for (int i = _trackedNavDataLists.Count - 1; i >= 0; i--)
        {
            if (!_trackedNavDataLists[i].TryGetTarget(out var target) || target == null)
            {
                _trackedNavDataLists.RemoveAt(i);
            }
            else if (ReferenceEquals(target, dataList))
            {
                return;
            }
        }
        _trackedNavDataLists.Add(new WeakReference<IList>(dataList));
    }

    private static object TryCreateSentinelNavData(Type dataItemType, object templateData, NativeNavEntryDescriptor entry)
    {
        try
        {
            if (_traversableSceneType == null || _sceneIdEnumType == null) return null;
            object sentinelEnum = Enum.ToObject(_sceneIdEnumType, entry.SentinelSceneId);
            object localizedTitle = TryCreateLocalizableText(entry.Title);

            // 真实模型：dataList 元素本身就是 TraversableScenesSO+TraversableScene（继承 PoolableUIData）
            if (_traversableSceneType.IsAssignableFrom(dataItemType))
            {
                var cloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);
                object item = cloneMethod?.Invoke(templateData, null) ?? Activator.CreateInstance(_traversableSceneType);
                if (item == null) return null;

                bool idSet = TrySetFieldOrProp(item, "ID", sentinelEnum)
                    || TrySetFieldOrProp(item, "sceneID", sentinelEnum)
                    || TrySetFieldOrProp(item, "SceneID", sentinelEnum);
                if (!idSet) return null; // 严禁在 ID 未写成功时追加原版项克隆

                if (localizedTitle != null)
                {
                    TrySetFieldOrProp(item, "DisplayName", localizedTitle);
                }
                else
                {
                    TrySetFieldOrProp(item, "DisplayName", entry.Title);
                }
                TrySetFieldOrProp(item, "OptionalLink", null);
                TrySetFieldOrProp(item, "IsActiveScene", false);
                return item;
            }

            // 兼容旧版包装结构：构造 TraversableScene 并嵌入外层 DataItem
            object sceneObj = Activator.CreateInstance(_traversableSceneType);
            if (sceneObj == null) return null;
            bool sceneIdSet = TrySetFieldOrProp(sceneObj, "ID", sentinelEnum)
                || TrySetFieldOrProp(sceneObj, "sceneID", sentinelEnum)
                || TrySetFieldOrProp(sceneObj, "SceneID", sentinelEnum);
            if (!sceneIdSet) return null;

            if (localizedTitle != null)
            {
                TrySetFieldOrProp(sceneObj, "DisplayName", localizedTitle);
            }
            TrySetFieldOrProp(sceneObj, "OptionalLink", null);
            TrySetFieldOrProp(sceneObj, "IsActiveScene", false);

            var ctor = dataItemType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(c => c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType.IsAssignableFrom(_traversableSceneType));
            if (ctor != null)
            {
                return ctor.Invoke(new[] { sceneObj });
            }

            var fallbackClone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance);
            object copy = fallbackClone?.Invoke(templateData, null);
            if (copy != null && (TrySetFieldOrProp(copy, "Scene", sceneObj) || TrySetFieldOrProp(copy, "_scene", sceneObj)))
            {
                TrySetFieldOrProp(copy, "Title", entry.Title);
                return copy;
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L956", diagEx); }
        return null;
    }

    private static bool SceneSelectHandleSceneChangePrefix(object __0, ref Task __result)
    {
        try
        {
            if (__0 == null || Instance == null) return true;
            int id = Convert.ToInt32(__0);
            if (id < 9001) return true;

            var entries = Instance.GetRegisteredNavEntries();
            var matched = entries.FirstOrDefault(e => e.SentinelSceneId == id);
            if (matched != null)
            {
                matched.OnClick?.Invoke();
                __result = Task.CompletedTask;
                return false;
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L977", diagEx); }
        return true;
    }

    // ── 锚点三实现：局内 ESC 菜单（FightMenuDialog）鎏金框内紧凑快捷栏注入 ──────

    private sealed class FightMenuLayoutMemory : MonoBehaviour
    {
        public bool Captured;
        public float OriginalSpacing;
        public int OriginalPadTop;
        public int OriginalPadBottom;
        public float OriginalDialogHeight;
        public float OriginalContainerHeight;
        public RectTransform DialogRt;
        public int LastFittedChildCount = -1;
        public int LastFittedActiveCount = -1;
        public float LastFittedContainerHeight = -1f;
    }

    private void TrackFightMenuMemory(FightMenuLayoutMemory mem)
    {
        if (mem == null) return;
        for (int i = _trackedFightMenuMemories.Count - 1; i >= 0; i--)
        {
            if (!_trackedFightMenuMemories[i].TryGetTarget(out var target) || target == null)
            {
                _trackedFightMenuMemories.RemoveAt(i);
            }
            else if (ReferenceEquals(target, mem))
            {
                return;
            }
        }
        _trackedFightMenuMemories.Add(new WeakReference<FightMenuLayoutMemory>(mem));
    }

    private static void FightMenuDialogStartPostfix(Component __instance)
    {
        if (__instance == null || Instance == null) return;
        try
        {
            // 仅允许在暂停菜单弹窗内部（fightMenuDialog）且存在 LayoutGroup 的按钮列表中安全挂载，
            // 绝不触碰右上角常驻齿轮（SettingButton），也绝不把大按钮纵向堆叠撑破原版鎏金外框。
            GameObject dialogRoot = _fightMenuDialogRootField?.GetValue(__instance) as GameObject;
            object rawBtn = _fightOptionsBtnField?.GetValue(__instance);
            Component rawBtnComp = rawBtn as Component;
            Button templateBtn = (rawBtn as Button)
                ?? rawBtnComp?.GetComponentInChildren<Button>(true);
            Transform container = rawBtnComp?.transform?.parent ?? templateBtn?.transform?.parent;
            if (dialogRoot == null || templateBtn == null || container == null) return;
            if (!container.IsChildOf(dialogRoot.transform) && !ReferenceEquals(container, dialogRoot.transform)) return;

            var vlg = container.GetComponent<VerticalLayoutGroup>();
            if (vlg == null && container.GetComponent<LayoutGroup>() == null)
            {
                return;
            }

            // 清理历史上旧版本可能残留的独立全高克隆按钮
            for (int i = container.childCount - 1; i >= 0; i--)
            {
                Transform ch = container.GetChild(i);
                if (ch != null && ch.name.StartsWith("BazaarEscBtn_", StringComparison.Ordinal))
                {
                    UnityEngine.Object.Destroy(ch.gameObject);
                }
            }

            var allButtons = Instance.GetRegisteredEscapeMenuButtons();
            var visibleButtons = new List<NativeMenuButtonDescriptor>(allButtons.Count);
            for (int i = 0; i < allButtons.Count; i++)
            {
                var d = allButtons[i];
                if (d != null && (d.IsVisible == null || d.IsVisible()))
                {
                    visibleButtons.Add(d);
                }
            }

            const string dockName = "BazaarEscActionDock";
            Transform existingDock = container.Find(dockName);
            if (visibleButtons.Count == 0)
            {
                if (existingDock != null) UnityEngine.Object.Destroy(existingDock.gameObject);
                return;
            }

            // 记录原版布局基线（防 UpdateButtonsState 反复触发导致间距越压越扁）
            var mem = container.GetComponent<FightMenuLayoutMemory>() ?? container.gameObject.AddComponent<FightMenuLayoutMemory>();
            var containerRt = container as RectTransform;
            var dialogRt = dialogRoot.transform as RectTransform;
            if (!mem.Captured)
            {
                mem.Captured = true;
                if (vlg != null)
                {
                    mem.OriginalSpacing = vlg.spacing;
                    mem.OriginalPadTop = vlg.padding.top;
                    mem.OriginalPadBottom = vlg.padding.bottom;
                }
                if (containerRt != null) mem.OriginalContainerHeight = containerRt.rect.height;
                if (dialogRt != null)
                {
                    mem.OriginalDialogHeight = dialogRt.sizeDelta.y;
                    mem.DialogRt = dialogRt;
                }
            }
            Instance.TrackFightMenuMemory(mem);

            // 若快捷栏已存在且按钮数未变，仅校准一次排布顺序与框内拟合后返回
            if (existingDock != null && existingDock.GetComponentsInChildren<Button>(true).Length == visibleButtons.Count)
            {
                existingDock.SetAsLastSibling();
                FitFightMenuInsideGoldFrame(vlg, mem, containerRt, dialogRt);
                return;
            }
            if (existingDock != null)
            {
                UnityEngine.Object.Destroy(existingDock.gameObject);
            }

            var templateRt = templateBtn.transform as RectTransform;
            float dockWidth = (templateRt != null && templateRt.rect.width > 120f) ? templateRt.rect.width : 340f;
            TMP_Text templateTmp = templateBtn.GetComponentInChildren<TMP_Text>(true);
            TMP_FontAsset nativeFont = CustomGameplayUI.Instance?.GetActiveUiFont()
                ?? (templateTmp != null ? templateTmp.font : null)
                ?? TMP_Settings.defaultFontAsset;

            int perRow = visibleButtons.Count <= 3 ? visibleButtons.Count : 3;
            int rowCount = (visibleButtons.Count + perRow - 1) / perRow;
            const float rowHeight = 40f;
            const float rowSpacing = 6f;
            const float dividerBlockHeight = 10f;
            float totalDockHeight = dividerBlockHeight + rowCount * rowHeight + Math.Max(0, rowCount - 1) * rowSpacing;

            var dockGo = new GameObject(dockName, typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            dockGo.transform.SetParent(container, worldPositionStays: false);
            dockGo.transform.SetAsLastSibling();
            dockGo.layer = container.gameObject.layer;
            Instance.TrackClonedButton(dockGo);

            var dockRt = dockGo.GetComponent<RectTransform>();
            dockRt.sizeDelta = new Vector2(dockWidth, totalDockHeight);

            var dockLe = dockGo.GetComponent<LayoutElement>();
            dockLe.minWidth = dockWidth;
            dockLe.preferredWidth = dockWidth;
            dockLe.minHeight = totalDockHeight;
            dockLe.preferredHeight = totalDockHeight;
            dockLe.flexibleHeight = 0f;

            var dockVlg = dockGo.GetComponent<VerticalLayoutGroup>();
            dockVlg.padding = new RectOffset(0, 0, 2, 0);
            dockVlg.spacing = rowSpacing;
            dockVlg.childAlignment = TextAnchor.MiddleCenter;
            dockVlg.childControlWidth = true;
            dockVlg.childControlHeight = true;
            dockVlg.childForceExpandWidth = true;
            dockVlg.childForceExpandHeight = false;

            // 精致古铜鎏金细分隔线（与上方原版按钮视觉自然区分）
            var divWrap = new GameObject("GoldDivider", typeof(RectTransform), typeof(LayoutElement));
            divWrap.transform.SetParent(dockGo.transform, false);
            divWrap.layer = dockGo.layer;
            var divLe = divWrap.GetComponent<LayoutElement>();
            divLe.preferredHeight = 4f;
            divLe.minHeight = 4f;

            var divLine = new GameObject("Line", typeof(RectTransform), typeof(Image));
            divLine.transform.SetParent(divWrap.transform, false);
            divLine.layer = dockGo.layer;
            var dlRt = divLine.GetComponent<RectTransform>();
            dlRt.anchorMin = new Vector2(0.06f, 0.5f);
            dlRt.anchorMax = new Vector2(0.94f, 0.5f);
            dlRt.pivot = new Vector2(0.5f, 0.5f);
            dlRt.sizeDelta = new Vector2(0f, 1.5f);
            var dlImg = divLine.GetComponent<Image>();
            dlImg.color = new Color(0.84f, 0.67f, 0.30f, 0.48f);
            dlImg.raycastTarget = false;

            // 按每行最多 3 枚紧凑暗金浮雕按钮排布，严丝合缝贴合原版宽度
            for (int r = 0; r < rowCount; r++)
            {
                var rowGo = new GameObject("DockRow_" + r, typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
                rowGo.transform.SetParent(dockGo.transform, false);
                rowGo.layer = dockGo.layer;

                var rowLe = rowGo.GetComponent<LayoutElement>();
                rowLe.minHeight = rowHeight;
                rowLe.preferredHeight = rowHeight;
                rowLe.flexibleWidth = 1f;

                var hlg = rowGo.GetComponent<HorizontalLayoutGroup>();
                hlg.spacing = 8f;
                hlg.childAlignment = TextAnchor.MiddleCenter;
                hlg.childControlWidth = true;
                hlg.childControlHeight = true;
                hlg.childForceExpandWidth = true;
                hlg.childForceExpandHeight = true;

                int start = r * perRow;
                int end = Math.Min(visibleButtons.Count, start + perRow);
                for (int i = start; i < end; i++)
                {
                    var captured = visibleButtons[i];
                    var dialogInst = __instance;
                    bool isPrimary = i == 0;

                    var btnGo = new GameObject("DockBtn_" + captured.Id, typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
                    btnGo.transform.SetParent(rowGo.transform, false);
                    btnGo.layer = dockGo.layer;

                    var bLe = btnGo.GetComponent<LayoutElement>();
                    bLe.minHeight = rowHeight;
                    bLe.preferredHeight = rowHeight;
                    bLe.flexibleWidth = 1f;

                    var bImg = btnGo.GetComponent<Image>();
                    bImg.sprite = CardBadgeArtLibrary.GetPlaqueSprite(ready: false);
                    bImg.type = Image.Type.Sliced;
                    bImg.color = isPrimary
                        ? new Color(1.06f, 0.98f, 0.88f, 0.98f)
                        : new Color(0.95f, 0.94f, 0.96f, 0.96f);

                    var btn = btnGo.GetComponent<Button>();
                    btn.targetGraphic = bImg;
                    var cb = ColorBlock.defaultColorBlock;
                    cb.normalColor = bImg.color;
                    cb.highlightedColor = new Color(1.22f, 1.12f, 0.92f, 1f);
                    cb.pressedColor = new Color(0.84f, 0.74f, 0.56f, 1f);
                    cb.selectedColor = cb.highlightedColor;
                    cb.colorMultiplier = 1f;
                    cb.fadeDuration = 0.08f;
                    btn.colors = cb;

                    btn.onClick.AddListener(() =>
                    {
                        try
                        {
                            if (_fightHideDialogsMethod != null && dialogInst != null)
                            {
                                _fightHideDialogsMethod.Invoke(dialogInst, null);
                            }
                            else if (dialogRoot != null)
                            {
                                dialogRoot.SetActive(false);
                            }
                        }
                        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("NativeMenuEmbedModule:L1223", diagEx); }
                        captured.OnClick?.Invoke();
                    });

                    var txtGo = new GameObject("Label", typeof(RectTransform));
                    txtGo.transform.SetParent(btnGo.transform, false);
                    txtGo.layer = dockGo.layer;
                    var tRt = txtGo.GetComponent<RectTransform>();
                    tRt.anchorMin = Vector2.zero;
                    tRt.anchorMax = Vector2.one;
                    tRt.offsetMin = new Vector2(6f, 2f);
                    tRt.offsetMax = new Vector2(-6f, -2f);

                    var tmp = txtGo.AddComponent<TextMeshProUGUI>();
                    if (nativeFont != null) tmp.font = nativeFont;
                    tmp.text = captured.Label;
                    tmp.fontSize = visibleButtons.Count >= 3 ? 14.5f : 16f;
                    tmp.fontStyle = FontStyles.Bold;
                    tmp.color = isPrimary ? new Color(0.99f, 0.88f, 0.58f, 1f) : new Color(0.95f, 0.91f, 0.82f, 1f);
                    tmp.alignment = TextAlignmentOptions.Center;
                    tmp.textWrappingMode = TextWrappingModes.NoWrap;
                    tmp.overflowMode = TextOverflowModes.Ellipsis;
                    tmp.raycastTarget = false;

                    var shadow = txtGo.AddComponent<Shadow>();
                    shadow.effectColor = new Color(0.04f, 0.02f, 0.01f, 0.88f);
                    shadow.effectDistance = new Vector2(1f, -1f);
                }
            }

            FitFightMenuInsideGoldFrame(vlg, mem, containerRt, dialogRt);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[NativeMenuEmbed] FightMenuDialog 注入异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 严控 ESC 暂停菜单总高度严格落在原版鎏金外框与屏幕安全区内：
    /// 优先微调垂直按钮间距吸收新增 46px 紧凑快捷栏，彻底杜绝按钮冲出金框或被屏幕底边裁切。
    /// </summary>
    private static void FitFightMenuInsideGoldFrame(
        VerticalLayoutGroup vlg,
        FightMenuLayoutMemory mem,
        RectTransform containerRt,
        RectTransform dialogRt)
    {
        if (vlg == null || mem == null || containerRt == null) return;

        int childCount = containerRt.childCount;
        int activeCount = 0;
        for (int i = 0; i < childCount; i++)
        {
            if (containerRt.GetChild(i).gameObject.activeSelf) activeCount++;
        }

        float availH = mem.OriginalContainerHeight > 100f ? mem.OriginalContainerHeight : containerRt.rect.height;
        if (mem.LastFittedChildCount == childCount
            && mem.LastFittedActiveCount == activeCount
            && Mathf.Abs(mem.LastFittedContainerHeight - availH) < 1f)
        {
            return;
        }

        // 先还原至基线间距再按实际子项高度精准压缩
        vlg.spacing = mem.OriginalSpacing;
        vlg.padding.top = mem.OriginalPadTop;
        vlg.padding.bottom = mem.OriginalPadBottom;
        LayoutRebuilder.ForceRebuildLayoutImmediate(containerRt);

        availH = mem.OriginalContainerHeight > 100f ? mem.OriginalContainerHeight : containerRt.rect.height;
        float prefH = LayoutUtility.GetPreferredHeight(containerRt);
        if (availH <= 100f || prefH <= availH)
        {
            mem.LastFittedChildCount = childCount;
            mem.LastFittedActiveCount = activeCount;
            mem.LastFittedContainerHeight = availH;
            return;
        }

        int gaps = Math.Max(1, activeCount - 1);
        float excess = prefH - availH + 6f;

        // 1. 优先微调按钮垂直间距（保持最低 8px 呼吸感）
        float targetSpacing = Mathf.Max(8f, mem.OriginalSpacing - (excess / gaps));
        vlg.spacing = targetSpacing;

        // 2. 若仍有少量超出，温和收紧上下内边距
        LayoutRebuilder.ForceRebuildLayoutImmediate(containerRt);
        prefH = LayoutUtility.GetPreferredHeight(containerRt);
        if (prefH > availH)
        {
            float rem = prefH - availH + 4f;
            int trimEach = Mathf.Clamp(Mathf.CeilToInt(rem * 0.5f), 0, 14);
            vlg.padding.top = Math.Max(6, mem.OriginalPadTop - trimEach);
            vlg.padding.bottom = Math.Max(6, mem.OriginalPadBottom - trimEach);
            LayoutRebuilder.ForceRebuildLayoutImmediate(containerRt);
            prefH = LayoutUtility.GetPreferredHeight(containerRt);
        }

        // 3. 极端兜底（例如第三方 Mod 追加了多行按钮）：适度扩展外框高度并限制在画布 86% 以内
        if (prefH > availH && dialogRt != null)
        {
            float addH = Mathf.Min(prefH - availH + 8f, 110f);
            float maxDialogH = 820f;
            var rootCanvas = dialogRt.GetComponentInParent<Canvas>();
            if (rootCanvas != null && rootCanvas.transform is RectTransform cRt && cRt.rect.height > 300f)
            {
                maxDialogH = cRt.rect.height * 0.86f;
            }
            float desiredDialogH = Mathf.Min(maxDialogH, mem.OriginalDialogHeight + addH);
            if (desiredDialogH > dialogRt.sizeDelta.y + 1f)
            {
                dialogRt.sizeDelta = new Vector2(dialogRt.sizeDelta.x, desiredDialogH);
            }
        }

        LayoutRebuilder.ForceRebuildLayoutImmediate(containerRt);
        mem.LastFittedChildCount = childCount;
        mem.LastFittedActiveCount = activeCount;
        mem.LastFittedContainerHeight = availH;
    }

    // ── 锚点四实现：原生设置页（ScrollSpyController.Awake 无缝注入 + OptionsDialogController 安全回退）──

    [HarmonyPriority(Priority.High)]
    private static void ScrollSpyControllerAwakePrefix(Component __instance)
    {
        if (__instance == null || Instance == null) return;
        try
        {
            NativeOptionsDadaozhaSection.TryInjectIntoScrollSpy(
                __instance,
                _scrollSpyEntriesField,
                _scrollSpyEntryNavBtnField,
                _scrollSpyEntrySectionField,
                Instance.TrackClonedButton);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("[NativeMenuEmbed] ScrollSpyController.Awake 注入异常（将安全回退原版设置）: " + ex.Message);
        }
    }

    private static bool HasNativeDadaozhaOptionsSection(Component optionsDialog)
    {
        if (optionsDialog == null) return false;
        var allTransforms = optionsDialog.GetComponentsInChildren<Transform>(includeInactive: true);
        for (int i = 0; i < allTransforms.Length; i++)
        {
            if (allTransforms[i] != null && string.Equals(allTransforms[i].name, NativeOptionsDadaozhaSection.NavButtonGoName, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static void OptionsDialogAwakePostfix(Component __instance)
    {
        if (__instance == null || Instance == null) return;
        try
        {
            // 若 ScrollSpyController.Awake 主路径已原生注入「大盗扎」左侧页签，绝不重复追加旧跳转按钮
            if (HasNativeDadaozhaOptionsSection(__instance))
            {
                return;
            }

            List<NativeOptionsSectionDescriptor> sectionsSnapshot;
            lock (Instance._sync)
            {
                sectionsSnapshot = new List<NativeOptionsSectionDescriptor>(Instance._optionsSections);
            }
            if (sectionsSnapshot.Count == 0) return;

            Button gameplayBtn = _optionsGameplayBtnField?.GetValue(__instance) as Button;
            Transform container = gameplayBtn != null ? gameplayBtn.transform.parent : null;
            var layoutGroup = container != null ? container.GetComponent<LayoutGroup>() : null;

            // 优先路径：若 _gameplayButton 所在容器带 LayoutGroup，则原生克隆并剥离 ButtonCustom，严丝合缝融入原版按钮列
            if (gameplayBtn != null && container != null && layoutGroup != null)
            {
                var templateRt = gameplayBtn.transform as RectTransform;
                TMP_FontAsset activeFont = CustomGameplayUI.Instance?.GetActiveUiFont();
                foreach (var sec in sectionsSnapshot)
                {
                    string goName = "BazaarOptSec_" + sec.Id;
                    if (container.Find(goName) != null) continue;

                    GameObject cloned = UnityEngine.Object.Instantiate(gameplayBtn.gameObject, container, worldPositionStays: false);
                    cloned.name = goName;
                    cloned.SetActive(true);
                    Instance.TrackClonedButton(cloned);

                    // P2-41：剥离克隆自 _gameplayButton 的 ButtonCustom 组件，防止点击自定义分栏误触原生按钮样式/回调
                    StripNativeButtonCustomComponents(cloned);

                    if (templateRt != null && templateRt.rect.height > 10f)
                    {
                        var le = cloned.GetComponent<LayoutElement>() ?? cloned.AddComponent<LayoutElement>();
                        le.preferredHeight = templateRt.rect.height;
                        if (templateRt.rect.width > 40f) le.preferredWidth = templateRt.rect.width;
                    }

                    Button btn = cloned.GetComponent<Button>();
                    if (btn != null)
                    {
                        btn.onClick = new Button.ButtonClickedEvent();
                        var captured = sec;
                        var dialogComp = __instance;
                        btn.onClick.AddListener(() =>
                        {
                            try { _optionsOnCloseBtnClickMethod?.Invoke(dialogComp, null); } catch { }
                            captured.OnOpen?.Invoke();
                        });
                    }

                    var tmp = cloned.GetComponentInChildren<TMP_Text>(true);
                    if (tmp != null)
                    {
                        if (activeFont != null) tmp.font = activeFont;
                        tmp.text = sec.Title;
                        tmp.textWrappingMode = TextWrappingModes.NoWrap;
                        tmp.overflowMode = TextOverflowModes.Ellipsis;
                    }
                }

                if (container is RectTransform cRt)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(cRt);
                }
                return;
            }

            // 兜底路径：若原版 OptionsDialogController 采用固定定位（无 LayoutGroup），
            // 则在弹窗顶部安全区挂载一枚精致巴扎暗金直达按钮，点击后关闭原生设置弹窗并直达「体验与性能」卡片（绝不重叠原版按钮）。
            Transform hostRoot = __instance.transform;
            const string fallbackName = "BazaarOptDirectExperienceBtn";
            if (hostRoot == null || hostRoot.Find(fallbackName) != null) return;

            var primarySec = sectionsSnapshot[0];
            TMP_Text sampleTmp = __instance.GetComponentInChildren<TMP_Text>(true);
            TMP_FontAsset font = CustomGameplayUI.Instance?.GetActiveUiFont()
                ?? (sampleTmp != null ? sampleTmp.font : null)
                ?? TMP_Settings.defaultFontAsset;

            var btnGo = new GameObject(fallbackName, typeof(RectTransform), typeof(Image), typeof(Button));
            btnGo.transform.SetParent(hostRoot, worldPositionStays: false);
            btnGo.layer = hostRoot.gameObject.layer;
            Instance.TrackClonedButton(btnGo);

            var rt = btnGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -18f);
            rt.sizeDelta = new Vector2(248f, 38f);

            var bg = btnGo.GetComponent<Image>();
            bg.sprite = CardBadgeArtLibrary.GetPlaqueSprite(ready: false);
            bg.type = Image.Type.Sliced;
            bg.color = new Color(0.24f, 0.19f, 0.10f, 0.98f);

            var outline = btnGo.AddComponent<Outline>();
            outline.effectColor = NativeUguiFactory.ColGold;
            outline.effectDistance = new Vector2(1.2f, -1.2f);

            var txtGo = new GameObject("Label", typeof(RectTransform));
            txtGo.transform.SetParent(btnGo.transform, false);
            txtGo.layer = btnGo.layer;
            var trt = txtGo.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(8f, 2f);
            trt.offsetMax = new Vector2(-8f, -2f);

            var lbl = txtGo.AddComponent<TextMeshProUGUI>();
            if (font != null) lbl.font = font;
            lbl.text = $"{primarySec.Title}（加速 · 减负 · 军师）";
            lbl.fontSize = 14.5f;
            lbl.fontStyle = FontStyles.Bold;
            lbl.color = NativeUguiFactory.ColGold;
            lbl.alignment = TextAlignmentOptions.Center;
            lbl.textWrappingMode = TextWrappingModes.NoWrap;
            lbl.overflowMode = TextOverflowModes.Ellipsis;
            lbl.raycastTarget = false;

            var directBtn = btnGo.GetComponent<Button>();
            directBtn.targetGraphic = bg;
            var dialogInst = __instance;
            directBtn.onClick.AddListener(() =>
            {
                try { _optionsOnCloseBtnClickMethod?.Invoke(dialogInst, null); } catch { }
                primarySec.OnOpen?.Invoke();
            });
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogDebug("[NativeMenuEmbed] OptionsDialogController 注入异常: " + ex.Message);
        }
    }

    private static bool TrySetFieldOrProp(object target, string name, object value)
    {
        if (target == null) return false;
        Type t = target.GetType();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var f = t.GetField(name, flags);
        if (f != null && (value == null ? !f.FieldType.IsValueType : f.FieldType.IsInstanceOfType(value)))
        {
            f.SetValue(target, value);
            return true;
        }
        var p = t.GetProperty(name, flags);
        if (p != null && p.CanWrite && (value == null ? !p.PropertyType.IsValueType : p.PropertyType.IsInstanceOfType(value)))
        {
            p.SetValue(target, value);
            return true;
        }
        return false;
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private Action _act;
        public CallbackDisposable(Action act) => _act = act;
        public void Dispose() { _act?.Invoke(); _act = null; }
    }
}
