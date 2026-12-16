using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Core.Types;
using BazaarLauncher.Core;
using BazaarModSdk;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 自定义 PNG/JPEG 卡图 4 大渲染通路热替换引擎 + 逻辑融合隔离 + 野怪自定义悬停预览 + 全生命周期回收（实现 ICardVisualOverrideRegistry）：
///   通路 1：3D 棋盘物品与战报回放（ItemVisualsController / CardController.ClearVisualProxy / BoardManager.HideRecapView）
///   通路 2：3D 技能圆牌与技能代理（SkillIconUpdater.UpdateSkillIconMaterial 落盘拦截 / SkillController.Cleanup Prefix）
///   通路 3：2D UI 预览/图鉴/商店/野怪悬停（CardPreviewBase 4 参 SetUp 上下文穿透 / MonsterBoardTooltip.HandlePooling Prefix）
///   通路 4：遭遇卡背景与战斗立绘（EncounterController.Setup / SetupEncounterController / Cleanup Prefix + MPB 零泄漏背景）
/// </summary>
internal sealed class CustomContentVisualModule : IBuiltInPatchModule, ICardVisualOverrideRegistry
{
    internal static CustomContentVisualModule Instance { get; private set; }

    public ModManifest Manifest { get; } = new()
    {
        Id = "bazaar.visual.custom_content",
        Name = "自定义 PNG 卡图渲染拦截引擎",
        Version = "2.2.0",
        Author = "BazaarModKit",
        Description = "通过 4 大原生渲染通路无缝热替换自定义物品/技能/遭遇 PNG/JPEG 卡图，完整闭环逻辑融合隔离、野怪悬停、2D 穿透与 4 管线快照回收。",
        IsBuiltIn = true,
        DefaultEnabled = true,
        Category = "Visual",
        SupportsHotReload = true,
    };

    public SafeHarmonyPatcher Patcher { get; private set; }

    internal sealed class PreviewCardContext
    {
        public string CustomCardId { get; }
        public string TemplateId { get; }
        public string ModId { get; }

        public PreviewCardContext(string customCardId, string templateId, string modId)
        {
            CustomCardId = customCardId ?? string.Empty;
            TemplateId = templateId ?? string.Empty;
            ModId = modId ?? string.Empty;
        }
    }

    /// <summary>无锁只读视觉绑定快照：将 TryResolveVisual / TryLookupCustomIdentity 从加锁线性扫描降为 O(1) 无锁字典直查。</summary>
    private sealed class VisualBindingSnapshot
    {
        public static readonly VisualBindingSnapshot Empty = new();

        public CardVisualBinding[] AllBindings = Array.Empty<CardVisualBinding>();
        public (int Priority, Func<CardVisualQuery, CardVisualBinding> Resolver)[] DynamicResolvers =
            Array.Empty<(int, Func<CardVisualQuery, CardVisualBinding>)>();
        public Dictionary<string, CardVisualBinding[]> ByInstanceId;
        public Dictionary<string, CardVisualBinding[]> ByCustomCardId;
        public Dictionary<string, CardVisualBinding[]> ByTemplateId;
        public Dictionary<string, CardVisualBinding[]> ActiveEncounterByTemplateId;
        public Dictionary<string, (string CustomId, bool IsPatch)> IdentityByInstanceId;
        public Dictionary<string, (string CustomId, bool IsPatch)> IdentityByTemplatePatch;
        public Dictionary<string, (string CustomId, bool IsPatch)> ActiveEncounterIdentityByTemplateId;
        public Dictionary<string, string> WireTemplateByCustomId;
        public bool HasAnyBindings;
    }

    private readonly object _sync = new();
    private readonly List<CardVisualBinding> _bindings = new();
    private readonly List<(int Priority, Func<CardVisualQuery, CardVisualBinding> Resolver)> _dynamicResolvers = new();
    private volatile VisualBindingSnapshot _visualSnapshot = VisualBindingSnapshot.Empty;
    private IDisposable _sceneEventSub;
    private IDisposable _combatEventSub;
    private bool _unitySceneFallbackSubscribed;

    internal bool HasAnyVisualBindings => _visualSnapshot.HasAnyBindings;

    // P0-26：2D 预览与野怪棋盘 CustomCardId 上下文映射（弱引用零泄漏）
    private static readonly ConditionalWeakTable<object, PreviewCardContext> PreviewContextMap = new();
    [ThreadStatic] private static PreviewCardContext _activePreviewSetupContext;
    [ThreadStatic] private static bool _inModSkillIconApply;

    // 反射缓存（零热路径反射查找）
    private static FieldInfo _itemMatInstanceField;
    private static FieldInfo _itemArtRendererField;
    private static FieldInfo _itemFrameAnchorField;
    private static FieldInfo _itemControllerField;
    private static FieldInfo _itemBackVisibleField;
    private static Type _itemVisualsControllerType;
    private static Type _cardControllerType;
    private static Type _recapItemVisualControllerType;
    private static Type _previewBaseType;
    private static Type _previewItemType;
    private static Type _previewSkillType;
    private static Type _previewEncounterType;
    private static Type _encounterControllerType;
    private static Type _rewardControllerType;
    private static FieldInfo _rewardIconRendererField;
    private static FieldInfo _rewardInstancedMaterialField;
    private static PropertyInfo _rewardCardDataProp;
    private static Func<object, object> _getRewardCardData;
    private static Type _skillControllerType;
    private static Type _skillProxyRendererType;
    private static MethodInfo _skillUpdateIconMethod;
    private static MethodInfo _skillProxyUpdateIconMethod;
    private static PropertyInfo _skillProxyCardProp;
    private static MethodInfo _skillProxyCardSetter;
    private static MethodInfo _skillProxyTierSetter;
    private static FieldInfo _skillProxyTooltipDataField;
    private static MethodInfo _skillProxyLoadCurrentFrameMethod;
    private static FieldInfo _skillProxyCurrentTierFrameField;
    private static FieldInfo _skillProxyTierParentField;
    private static FieldInfo _skillProxyDefaultTexField;
    private static PropertyInfo _skillCtrlCardDataProp;
    private static FieldInfo _skillCtrlCurrentFrameField;
    private static MethodInfo _createCardTooltipDataMethod;
    private static FieldInfo _previewItemMaterialField;
    private static FieldInfo _previewCardDataField;
    private static FieldInfo _previewClientCardField;
    private static FieldInfo _previewCardImageField;
    private static FieldInfo _previewItemAspectFitterField;
    private static MethodInfo _previewItemResizeMethod;
    private static MethodInfo _previewBaseUpdateOffsetMethod;
    private static FieldInfo _previewEncounterPortraitField;
    private static FieldInfo _encounterPortraitRendererField;
    private static FieldInfo _encounterAnimatedPortraitField;
    private static PropertyInfo _encounterIsHeroPortraitProp;
    private static PropertyInfo _encounterCurrentDataObjProp;
    private static MethodInfo _encounterHideDefaultAnimMethod;
    private static FieldInfo _encounterBackgroundRendererField;
    private static FieldInfo _encounterInstancedBgMatField;
    private static PropertyInfo _encounterCardDataProp;
    private static MethodInfo _cardFrameUpdateBgMethod;
    private static Type _skillIconUpdaterType;
    private static FieldInfo _monsterRewardViewField;
    private static FieldInfo _monsterBoardViewField;
    private static FieldInfo _monsterBoardActiveCardsField;
    private static FieldInfo _monsterBoardActiveSkillsField;
    private static PropertyInfo _dataRunProp;
    private static PropertyInfo _dataEntitiesProp;
    private static MethodInfo _dataGetStaticMethod;
    private static PropertyInfo _boardManagerIsRecapOpenProp;
    private static Type _boardManagerType;
    private static FieldInfo _boardManagerPlayerPortraitField;
    private static FieldInfo _encounterDataPortraitTexField;
    private static FieldInfo _encounterDataBgTexField;

    private static readonly int BaseMapPropId = Shader.PropertyToID("_BaseMap");
    private static readonly int MainTexPropId = Shader.PropertyToID("_MainTex");

    private sealed class CardPropBag
    {
        public PropertyInfo InstanceId;
        public PropertyInfo TemplateId;
        public PropertyInfo Tier;
        public PropertyInfo Enchantment;
        public PropertyInfo Id;
        public PropertyInfo Owner;
        public PropertyInfo Size;
        public Func<object, object> GetInstanceId;
        public Func<object, object> GetTemplateId;
        public Func<object, object> GetTier;
        public Func<object, object> GetEnchantment;
        public Func<object, object> GetId;
        public Func<object, object> GetOwner;
        public Func<object, object> GetSize;
    }

    private static readonly ConcurrentDictionary<Type, CardPropBag> _cardPropsByType = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo> _itemControllerCardDataPropByType = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _runPlayerGetterByType = new();
    private static readonly ConcurrentDictionary<Type, MethodInfo> _skillUpdaterMethodByType = new();
    private static Func<object, bool> _getItemBackVisible;
    private static Func<object, Renderer> _getItemArtRenderer;
    private static Func<object, Transform> _getItemFrameAnchor;
    private static Func<object, object> _getItemController;
    private static Func<object, object> _getEncounterCardData;
    private static Func<object, Renderer> _getEncounterPortraitRenderer;
    private static int _hookErrorCount;

    public void OnLoad(IModContext context)
    {
        Instance = this;
    }

    public void OnEnable()
    {
        Patcher = new SafeHarmonyPatcher(Manifest.Id);
        InstallFourRenderPipelinePatches(Patcher);
        InstallFusionAndMonsterPreviewPatches(Patcher);
        SubscribeLifecycleEvents();
        Patcher.LogSummary("[CustomVisual] 4 大 PNG 渲染通路 + 融合隔离 + 野怪预览拦截已就绪");
    }

    public void OnDisable()
    {
        UnsubscribeLifecycleEvents();
        Patcher?.UnpatchAll();
    }

    public void OnUnload()
    {
        OnDisable();
        CardTextureCache.Instance.DisposeAllOnMain();
        if (Instance == this) Instance = null;
    }

    private void SubscribeLifecycleEvents()
    {
        UnsubscribeLifecycleEvents();
        try
        {
            var bus = BazaarLauncherPlugin.Host?.EventBus;
            if (bus != null)
            {
                _sceneEventSub = bus.Subscribe<SceneChangedModEvent>(OnSceneChangedModEvent);
                _combatEventSub = bus.Subscribe<CombatLifecycleModEvent>(OnCombatLifecycleModEvent);
            }
            else
            {
                // 仅当 EventBus 不可用时才回退订阅 Unity SceneManager.activeSceneChanged，避免主大厅切换触发双重回调
                SceneManager.activeSceneChanged += OnUnityActiveSceneChanged;
                _unitySceneFallbackSubscribed = true;
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L169", diagEx); }
    }

    private void UnsubscribeLifecycleEvents()
    {
        try { _sceneEventSub?.Dispose(); } catch { }
        _sceneEventSub = null;
        try { _combatEventSub?.Dispose(); } catch { }
        _combatEventSub = null;
        if (_unitySceneFallbackSubscribed)
        {
            try { SceneManager.activeSceneChanged -= OnUnityActiveSceneChanged; } catch { }
            _unitySceneFallbackSubscribed = false;
        }
    }

    private static void OnSceneChangedModEvent(SceneChangedModEvent ev)
    {
        if (ev.IsMainMenu || IsMainMenuSceneName(ev.SceneName))
        {
            ModContentSyncClient.Instance?.OnReturnedToMainMenu();
        }
    }

    private static void OnUnityActiveSceneChanged(Scene _, Scene next)
    {
        if (IsMainMenuSceneName(next.name))
        {
            ModContentSyncClient.Instance?.OnReturnedToMainMenu();
        }
    }

    private static void OnCombatLifecycleModEvent(CombatLifecycleModEvent ev)
    {
        if (ev.Started)
        {
            _ = ModContentSyncClient.Instance?.SyncActiveBindingsAsync();
        }
    }

    private static bool IsMainMenuSceneName(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return false;
        return sceneName.IndexOf("MainMenu", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("Title", StringComparison.OrdinalIgnoreCase) >= 0
            || sceneName.IndexOf("Home", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    // ── 对外协作查询接口（供 CardIdentityResolver / LocalizationOverlay / CompatAuditPatch 调用）──

    internal static string TryGetPreviewCustomCardId(object cardOrComp)
    {
        if (cardOrComp != null && PreviewContextMap.TryGetValue(cardOrComp, out var ctx)
            && !string.IsNullOrEmpty(ctx.CustomCardId))
        {
            return ctx.CustomCardId;
        }
        var active = _activePreviewSetupContext;
        if (active != null && !string.IsNullOrEmpty(active.CustomCardId))
        {
            return active.CustomCardId;
        }
        return null;
    }

    internal bool TryLookupCustomIdentity(string instanceId, string templateId, out string customId, out bool isPatch)
    {
        customId = null;
        isPatch = false;
        var snap = _visualSnapshot;
        if (!snap.HasAnyBindings) return false;

        if (!string.IsNullOrEmpty(instanceId)
            && snap.IdentityByInstanceId != null
            && snap.IdentityByInstanceId.TryGetValue(instanceId, out var instHit))
        {
            customId = instHit.CustomId;
            isPatch = instHit.IsPatch;
            return true;
        }

        if (!string.IsNullOrEmpty(templateId)
            && snap.IdentityByTemplatePatch != null
            && snap.IdentityByTemplatePatch.TryGetValue(templateId, out var tplHit))
        {
            customId = tplHit.CustomId;
            isPatch = tplHit.IsPatch;
            return true;
        }

        // 兜底匹配当前活跃对局中经 GameSimHandler.DTOUtils.CreateCard 合成（随机 InstanceId）的自定义遭遇/Boss 卡
        if (!string.IsNullOrEmpty(templateId)
            && snap.ActiveEncounterIdentityByTemplateId != null
            && snap.ActiveEncounterIdentityByTemplateId.TryGetValue(templateId, out var encHit))
        {
            customId = encHit.CustomId;
            isPatch = encHit.IsPatch;
            return true;
        }

        return false;
    }

    /// <summary>P0-24：供 CompatAuditPatch.WrapEncounterSetupTask 查询当前遭遇卡是否已有自定义视觉绑定。</summary>
    internal static bool HasActiveEncounterVisualOverride(object card)
    {
        var inst = Instance;
        if (inst == null || card == null || !inst.HasAnyVisualBindings) return false;
        var pq = BuildQueryFromCard(card, CardVisualTarget.EncounterPortrait);
        if (inst.TryResolveVisual(in pq, out _)) return true;
        var bq = BuildQueryFromCard(card, CardVisualTarget.EncounterBackground);
        return inst.TryResolveVisual(in bq, out _);
    }

    internal bool TryResolveWireTemplateIdForCustomCard(string customCardId, out string templateId)
    {
        templateId = null;
        if (string.IsNullOrWhiteSpace(customCardId)) return false;
        var snap = _visualSnapshot;
        if (snap.WireTemplateByCustomId != null
            && snap.WireTemplateByCustomId.TryGetValue(customCardId, out string found))
        {
            templateId = found;
            return true;
        }
        return false;
    }

    // ── ICardVisualOverrideRegistry 实现 ─────────────────────────────────────

    public IDisposable RegisterVisualBinding(CardVisualBinding binding)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        lock (_sync)
        {
            _bindings.Add(binding);
            RebuildVisualSnapshotLocked();
        }
        return new CallbackDisposable(() =>
        {
            lock (_sync)
            {
                _bindings.Remove(binding);
                RebuildVisualSnapshotLocked();
            }
        });
    }

    public IDisposable RegisterDynamicResolver(Func<CardVisualQuery, CardVisualBinding> resolver, int priority = 0)
    {
        if (resolver == null) throw new ArgumentNullException(nameof(resolver));
        var item = (priority, resolver);
        lock (_sync)
        {
            _dynamicResolvers.Add(item);
            _dynamicResolvers.Sort((a, b) => b.Priority.CompareTo(a.Priority));
            RebuildVisualSnapshotLocked();
        }
        return new CallbackDisposable(() =>
        {
            lock (_sync)
            {
                _dynamicResolvers.Remove(item);
                RebuildVisualSnapshotLocked();
            }
        });
    }

    private void RebuildVisualSnapshotLocked()
    {
        if (_bindings.Count == 0 && _dynamicResolvers.Count == 0)
        {
            _visualSnapshot = VisualBindingSnapshot.Empty;
            return;
        }

        var allBindings = _bindings.ToArray();
        var dynResolvers = _dynamicResolvers.ToArray();
        Dictionary<string, List<CardVisualBinding>> byInst = null;
        Dictionary<string, List<CardVisualBinding>> byCustom = null;
        Dictionary<string, List<CardVisualBinding>> byTpl = null;
        Dictionary<string, List<CardVisualBinding>> activeEncByTpl = null;
        Dictionary<string, (string CustomId, bool IsPatch)> idByInst = null;
        Dictionary<string, (string CustomId, bool IsPatch)> idByTplPatch = null;
        Dictionary<string, (string CustomId, bool IsPatch)> activeEncIdByTpl = null;
        Dictionary<string, string> wireByCustom = null;

        for (int i = 0; i < allBindings.Length; i++)
        {
            var b = allBindings[i];
            if (b == null) continue;

            if (!string.IsNullOrEmpty(b.InstanceId) && !string.IsNullOrEmpty(b.CustomCardId))
            {
                idByInst ??= new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
                bool isPatch = b.IsPatchOverride
                    || (!string.IsNullOrEmpty(b.TemplateId) && string.Equals(b.CustomCardId, b.TemplateId, StringComparison.OrdinalIgnoreCase));
                if (!idByInst.ContainsKey(b.InstanceId))
                {
                    idByInst[b.InstanceId] = (b.CustomCardId, isPatch);
                }
                if (!string.IsNullOrEmpty(b.TemplateId)
                    && (b.Target == CardVisualTarget.EncounterPortrait || b.Target == CardVisualTarget.EncounterBackground))
                {
                    activeEncIdByTpl ??= new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
                    if (!activeEncIdByTpl.ContainsKey(b.TemplateId))
                    {
                        activeEncIdByTpl[b.TemplateId] = (b.CustomCardId, isPatch);
                    }
                }
            }

            if (!string.IsNullOrEmpty(b.TemplateId) && !string.IsNullOrEmpty(b.CustomCardId))
            {
                bool isPatch = b.IsPatchOverride || string.Equals(b.CustomCardId, b.TemplateId, StringComparison.OrdinalIgnoreCase);
                bool canIndexIdentityByTemplate = isPatch
                    || ModContentSyncClient.IsRfc4122UuidV5(b.TemplateId);
                if (canIndexIdentityByTemplate)
                {
                    idByTplPatch ??= new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
                    if (!idByTplPatch.ContainsKey(b.TemplateId))
                    {
                        idByTplPatch[b.TemplateId] = (b.CustomCardId, isPatch);
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(b.CustomCardId) && !string.IsNullOrWhiteSpace(b.TemplateId))
            {
                wireByCustom ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!wireByCustom.ContainsKey(b.CustomCardId))
                {
                    wireByCustom[b.CustomCardId] = b.TemplateId;
                }
            }

            if (string.IsNullOrWhiteSpace(b.LocalImagePath)) continue;

            if (!string.IsNullOrEmpty(b.InstanceId))
            {
                byInst ??= new Dictionary<string, List<CardVisualBinding>>(StringComparer.OrdinalIgnoreCase);
                AddVisualBucket(byInst, b.InstanceId, b);

                // 仅收集当前活跃对局实存遭遇实例（来自 /api/mods/active-bindings）的 TemplateId 索引，
                // 供客户端合成的随机 InstanceId 遭遇卡（如奇遇链式进 Boss 战）精确命中而不污染原版怪物。
                if (!string.IsNullOrEmpty(b.TemplateId)
                    && (b.Target == CardVisualTarget.EncounterPortrait || b.Target == CardVisualTarget.EncounterBackground))
                {
                    activeEncByTpl ??= new Dictionary<string, List<CardVisualBinding>>(StringComparer.OrdinalIgnoreCase);
                    AddVisualBucket(activeEncByTpl, b.TemplateId, b);
                }
            }
            if (!string.IsNullOrEmpty(b.CustomCardId))
            {
                byCustom ??= new Dictionary<string, List<CardVisualBinding>>(StringComparer.OrdinalIgnoreCase);
                AddVisualBucket(byCustom, b.CustomCardId, b);
            }
            if (!string.IsNullOrEmpty(b.TemplateId))
            {
                // 零借壳直连模板桶：所有 RFC 4122 UUIDv5 独立自定义卡与原位 Patch 直接进入 ByTemplateId[standaloneGuid]，
                // O(1) 命中 4 大贴图通路；ByInstanceId 仍保留最高优先级；历史非 UUIDv5 共享底壳绑定严禁污染原版卡桶。
                bool skipTpl = !b.IsPatchOverride
                    && !ModContentSyncClient.IsRfc4122UuidV5(b.TemplateId)
                    && (b.IsCustomBorrowShell
                        || (!string.IsNullOrEmpty(b.CustomCardId)
                            && !string.Equals(b.CustomCardId, b.TemplateId, StringComparison.OrdinalIgnoreCase)));
                if (!skipTpl)
                {
                    byTpl ??= new Dictionary<string, List<CardVisualBinding>>(StringComparer.OrdinalIgnoreCase);
                    AddVisualBucket(byTpl, b.TemplateId, b);
                }
            }
        }

        _visualSnapshot = new VisualBindingSnapshot
        {
            AllBindings = allBindings,
            DynamicResolvers = dynResolvers,
            ByInstanceId = FreezeVisualBuckets(byInst),
            ByCustomCardId = FreezeVisualBuckets(byCustom),
            ByTemplateId = FreezeVisualBuckets(byTpl),
            ActiveEncounterByTemplateId = FreezeVisualBuckets(activeEncByTpl),
            IdentityByInstanceId = idByInst,
            IdentityByTemplatePatch = idByTplPatch,
            ActiveEncounterIdentityByTemplateId = activeEncIdByTpl,
            WireTemplateByCustomId = wireByCustom,
            HasAnyBindings = true,
        };
    }

    private static void AddVisualBucket(Dictionary<string, List<CardVisualBinding>> map, string key, CardVisualBinding b)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<CardVisualBinding>(2);
            map[key] = list;
        }
        list.Add(b);
    }

    private static Dictionary<string, CardVisualBinding[]> FreezeVisualBuckets(Dictionary<string, List<CardVisualBinding>> src)
    {
        if (src == null || src.Count == 0) return null;
        var frozen = new Dictionary<string, CardVisualBinding[]>(src.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src)
        {
            frozen[kv.Key] = kv.Value.ToArray();
        }
        return frozen;
    }

    public bool TryResolveVisual(in CardVisualQuery query, out CardVisualBinding binding)
    {
        binding = null;
        var snap = _visualSnapshot;
        if (!snap.HasAnyBindings) return false;

        var resolvers = snap.DynamicResolvers;
        for (int i = 0; i < resolvers.Length; i++)
        {
            try
            {
                var dyn = resolvers[i].Resolver(query);
                if (dyn != null && !string.IsNullOrWhiteSpace(dyn.LocalImagePath))
                {
                    binding = dyn;
                    return true;
                }
            }
            catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L353", diagEx); }
        }

        int bestScore = -1;
        if (!string.IsNullOrEmpty(query.InstanceId)
            && snap.ByInstanceId != null
            && snap.ByInstanceId.TryGetValue(query.InstanceId, out var instList))
        {
            PickBestBinding(instList, query.Target, 30000, ref bestScore, ref binding);
        }

        if (bestScore < 30000
            && !string.IsNullOrEmpty(query.CustomCardId)
            && snap.ByCustomCardId != null
            && snap.ByCustomCardId.TryGetValue(query.CustomCardId, out var customList))
        {
            PickBestBinding(customList, query.Target, 20000, ref bestScore, ref binding);
        }

        if (bestScore < 20000
            && !string.IsNullOrEmpty(query.TemplateId)
            && snap.ByTemplateId != null
            && snap.ByTemplateId.TryGetValue(query.TemplateId, out var tplList))
        {
            PickBestBinding(tplList, query.Target, 10000, ref bestScore, ref binding);
        }

        if (bestScore < 10000
            && (query.Target == CardVisualTarget.EncounterPortrait || query.Target == CardVisualTarget.EncounterBackground)
            && !string.IsNullOrEmpty(query.TemplateId)
            && snap.ActiveEncounterByTemplateId != null
            && snap.ActiveEncounterByTemplateId.TryGetValue(query.TemplateId, out var activeEncList))
        {
            PickBestBinding(activeEncList, query.Target, 5000, ref bestScore, ref binding);
        }

        return binding != null;
    }

    private static void PickBestBinding(
        CardVisualBinding[] candidates,
        CardVisualTarget target,
        int baseScore,
        ref int bestScore,
        ref CardVisualBinding best)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            var b = candidates[i];
            if (b == null || b.Target != target) continue;
            int score = baseScore + b.Priority;
            if (score > bestScore)
            {
                bestScore = score;
                best = b;
            }
        }
    }

    public void InvalidateVisualCache(string customIdOrTemplateId = null)
    {
        CardTextureCache.Instance.ClearUnreferencedOnMain();
    }

    public int GetRegisteredBindingCount()
    {
        return _visualSnapshot.AllBindings.Length;
    }

    /// <summary>D3-P1-13：在主线程重绘所有在场与隐藏仓库卡（FindObjectsInactive.Include）的视觉贴图与徽章。</summary>
    internal void ReapplyActiveVisualsOnMainThread()
    {
        try
        {
            var visited = new HashSet<int>();
            var agents = UnityEngine.Object.FindObjectsByType<CardVisualOverrideAgent>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            if (agents != null)
            {
                for (int i = 0; i < agents.Length; i++)
                {
                    var ag = agents[i];
                    if (ag == null || ag.HostController == null) continue;
                    visited.Add(ag.HostController.GetInstanceID());

                    if (!ag.HasContext)
                    {
                        if (_itemVisualsControllerType != null && _itemVisualsControllerType.IsInstanceOfType(ag.HostController))
                        {
                            object liveCard = ResolveLiveCardFromVisuals(ag.HostController);
                            if (liveCard != null)
                            {
                                ag.BoundCardObj = liveCard;
                                ag.SetContext(BuildQueryFromCard(liveCard, CardVisualTarget.ItemArt));
                            }
                        }
                        else if ((_skillProxyRendererType != null && _skillProxyRendererType.IsInstanceOfType(ag.HostController))
                            || (_skillControllerType != null && _skillControllerType.IsInstanceOfType(ag.HostController)))
                        {
                            object liveCard = ResolveLiveCardFromSkillHost(ag.HostController);
                            if (liveCard != null)
                            {
                                ag.BoundCardObj = liveCard;
                                ag.SetContext(BuildQueryFromCard(liveCard, CardVisualTarget.SkillIcon));
                            }
                        }
                    }

                    if (!ag.HasContext) continue;
                    ag.MarkBadgeDirty();
                    var host = ag.HostController;
                    if (_previewItemType != null && _previewItemType.IsInstanceOfType(host))
                    {
                        TryApplyPreviewItemVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (_previewSkillType != null && _previewSkillType.IsInstanceOfType(host))
                    {
                        TryApplyPreviewSkillVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (_previewEncounterType != null && _previewEncounterType.IsInstanceOfType(host))
                    {
                        TryApplyPreviewEncounterVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (ag.LastQuery.Target == CardVisualTarget.ItemArt)
                    {
                        TryApplyItemVisual(host, ag, ag.Epoch);
                    }
                    else if (ag.LastQuery.Target == CardVisualTarget.SkillIcon)
                    {
                        object liveCard = ResolveLiveCardFromSkillHost(host);
                        if (liveCard != null)
                        {
                            var liveQuery = BuildQueryFromCard(liveCard, CardVisualTarget.SkillIcon);
                            if (!ag.MatchesQuery(in liveQuery))
                            {
                                ag.BoundCardObj = liveCard;
                                ag.SetContext(liveQuery);
                            }
                        }
                        TryApplySkillVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (_rewardControllerType != null && _rewardControllerType.IsInstanceOfType(host))
                    {
                        object liveCard = _getRewardCardData != null
                            ? _getRewardCardData(host)
                            : _rewardCardDataProp?.GetValue(host);
                        if (liveCard != null)
                        {
                            var liveQuery = BuildQueryFromCard(liveCard, CardVisualTarget.EncounterPortrait);
                            if (!ag.MatchesQuery(in liveQuery))
                            {
                                ag.BoundCardObj = liveCard;
                                ag.SetContext(liveQuery);
                            }
                        }
                        TryApplyRewardVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (ag.LastQuery.Target == CardVisualTarget.EncounterPortrait)
                    {
                        TryApplyEncounterVisual(host, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (ag.LastQuery.Target == CardVisualTarget.HeroPortrait)
                    {
                        ScheduleHeroPortraitVisual(host, null);
                    }
                }
            }

            if (_itemVisualsControllerType != null)
            {
                var visualsArr = UnityEngine.Object.FindObjectsByType(
                    _itemVisualsControllerType,
                    FindObjectsInactive.Include,
                    FindObjectsSortMode.None);
                if (visualsArr != null)
                {
                    for (int i = 0; i < visualsArr.Length; i++)
                    {
                        if (visualsArr[i] is not Component visComp || visComp == null) continue;
                        if (!visited.Add(visComp.GetInstanceID())) continue;

                        object liveCard = ResolveLiveCardFromVisuals(visComp);
                        if (liveCard == null) continue;
                        var q = BuildQueryFromCard(liveCard, CardVisualTarget.ItemArt);
                        bool hasVisual = TryResolveVisual(in q, out _);
                        var l10n = LocalizationOverlayModule.Instance;
                        bool hasBadge = l10n != null
                            && l10n.TryResolveCardMetadata(q.InstanceId, q.CustomCardId, q.TemplateId, out var ov)
                            && ov?.CounterDisplays != null && ov.CounterDisplays.Length > 0;
                        if (!hasVisual && !hasBadge) continue;

                        var ag = GetOrAddAgent(visComp);
                        ag.HostController = visComp;
                        ag.BoundCardObj = liveCard;
                        if (!ag.HasContext || !ag.MatchesQuery(in q))
                        {
                            ag.SetContext(q);
                        }
                        if (hasVisual)
                        {
                            TryApplyItemVisual(visComp, ag, ag.Epoch);
                        }
                    }
                }
            }

            // P1-01：同步扫描全场景 SkillProxyRenderer 与 SkillController（含非激活对象），彻底消除开局预设与重连后技能贴图遗漏
            ReapplyMissingSkillAgentsOnMainThread(_skillProxyRendererType, visited);
            ReapplyMissingSkillAgentsOnMainThread(_skillControllerType, visited);
            // Bug 8：同步扫描全场景 RewardController（ECardType.EncounterStep 奇遇选项球），确保 active-bindings 异步回包后补刷步骤自定义贴图
            ReapplyMissingRewardAgentsOnMainThread(visited);
            // #354 断链 3：同步扫描 BoardManager.playerPortrait 与全场景英雄/PvP EncounterController，确保延迟同步或局内切换时立绘即时补刷
            ReapplyMissingHeroPortraitAgentsOnMainThread(visited);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ReapplyActiveVisualsOnMainThread), ex);
        }
    }

    /// <summary>P1-01：兜底扫描尚未挂载视觉代理或处于非激活态的技能代理/技能控制器并补刷自定义图标与徽章。</summary>
    private void ReapplyMissingSkillAgentsOnMainThread(Type skillHostType, HashSet<int> visited)
    {
        if (skillHostType == null) return;
        var skillObjs = UnityEngine.Object.FindObjectsByType(
            skillHostType,
            FindObjectsInactive.Include,
            FindObjectsSortMode.None);
        if (skillObjs == null) return;

        var l10n = LocalizationOverlayModule.Instance;
        for (int i = 0; i < skillObjs.Length; i++)
        {
            if (skillObjs[i] is not Component skillComp || skillComp == null) continue;
            if (!visited.Add(skillComp.GetInstanceID())) continue;

            object liveCard = ResolveLiveCardFromSkillHost(skillComp);
            if (liveCard == null) continue;
            var q = BuildQueryFromCard(liveCard, CardVisualTarget.SkillIcon);
            bool hasVisual = TryResolveVisual(in q, out _);
            bool hasBadge = l10n != null
                && l10n.TryResolveCardMetadata(q.InstanceId, q.CustomCardId, q.TemplateId, out var ov)
                && ov?.CounterDisplays != null && ov.CounterDisplays.Length > 0;
            if (!hasVisual && !hasBadge) continue;

            var ag = GetOrAddAgent(skillComp);
            ag.HostController = skillComp;
            ag.BoundCardObj = liveCard;
            if (!ag.HasContext || !ag.MatchesQuery(in q))
            {
                ag.SetContext(q);
            }
            if (hasVisual)
            {
                TryApplySkillVisual(skillComp, ag, ag.Epoch, triggerSyncIfMissing: false);
            }
        }
    }

    /// <summary>Bug 8：兜底扫描全场景 RewardController（EncounterStep 步骤球），补刷自定义图标并登记代理。</summary>
    private void ReapplyMissingRewardAgentsOnMainThread(HashSet<int> visited)
    {
        if (_rewardControllerType == null) return;
        var rewardObjs = UnityEngine.Object.FindObjectsByType(
            _rewardControllerType,
            FindObjectsInactive.Include,
            FindObjectsSortMode.None);
        if (rewardObjs == null) return;

        for (int i = 0; i < rewardObjs.Length; i++)
        {
            if (rewardObjs[i] is not Component rewardComp || rewardComp == null) continue;
            if (!visited.Add(rewardComp.GetInstanceID())) continue;

            object liveCard = _getRewardCardData != null
                ? _getRewardCardData(rewardComp)
                : _rewardCardDataProp?.GetValue(rewardComp);
            if (liveCard == null) continue;

            var q = BuildQueryFromCard(liveCard, CardVisualTarget.EncounterPortrait);
            bool hasVisual = TryResolveVisual(in q, out _);
            if (!hasVisual) continue;

            var ag = GetOrAddAgent(rewardComp);
            ag.HostController = rewardComp;
            ag.BoundCardObj = liveCard;
            if (!ag.HasContext || !ag.MatchesQuery(in q))
            {
                ag.SetContext(q);
            }
            TryApplyRewardVisual(rewardComp, ag, ag.Epoch, triggerSyncIfMissing: false);
        }
    }

    /// <summary>#354 断链 3：兜底扫描 BoardManager.playerPortrait 及场景中存活的英雄/PvP EncounterController，在延迟同步或热切换后补刷英雄皮肤立绘。</summary>
    private void ReapplyMissingHeroPortraitAgentsOnMainThread(HashSet<int> visited)
    {
        if (_encounterControllerType == null) return;

        // 1. 优先从 BoardManager.playerPortrait 直取玩家头像控制器（兼容 SetupHero 尚未置位 IsHeroPortrait 或对象暂处非激活态）
        Component playerPortraitEnc = TryGetBoardManagerPlayerPortraitEncounter();
        if (playerPortraitEnc != null && visited.Add(playerPortraitEnc.GetInstanceID()))
        {
            ScheduleHeroPortraitVisual(playerPortraitEnc, null);
        }

        // 2. 扫描全场景 EncounterController（含非激活对象），覆盖玩家英雄头像与 PvP 对手英雄头像
        var encObjs = UnityEngine.Object.FindObjectsByType(
            _encounterControllerType,
            FindObjectsInactive.Include,
            FindObjectsSortMode.None);
        if (encObjs == null) return;

        for (int i = 0; i < encObjs.Length; i++)
        {
            if (encObjs[i] is not Component encComp || encComp == null) continue;
            if (!visited.Add(encComp.GetInstanceID())) continue;

            bool isHero = _encounterIsHeroPortraitProp?.GetValue(encComp) is true;
            if (isHero)
            {
                ScheduleHeroPortraitVisual(encComp, null);
                continue;
            }

            object cardObj = _encounterCardDataProp?.GetValue(encComp);
            if (cardObj == null)
            {
                // 无 CardData 的 EncounterController 可能是刚实例化完 SetupEncounterController 尚未 SetupHero 的英雄头像
                ScheduleHeroPortraitVisual(encComp, null);
                continue;
            }

            string cardTypeStr = cardObj.GetType().GetProperty("Type")?.GetValue(cardObj)?.ToString();
            if (string.Equals(cardTypeStr, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleHeroPortraitVisual(encComp, null);
            }
        }
    }

    private static Component TryGetBoardManagerPlayerPortraitEncounter()
    {
        try
        {
            if (_encounterControllerType == null) return null;
            if (_boardManagerType == null)
            {
                _boardManagerType = GameInspector.FindTypeSafe("BoardManager", "TheBazaar.BoardManager");
            }
            if (_boardManagerType == null) return null;
            if (_boardManagerPlayerPortraitField == null)
            {
                _boardManagerPlayerPortraitField = AccessTools.Field(_boardManagerType, "playerPortrait");
            }
            if (_boardManagerPlayerPortraitField == null) return null;

            object bm = AccessTools.Property(_boardManagerType, "Instance")?.GetValue(null);
            if (bm == null)
            {
                var bmObjs = UnityEngine.Object.FindObjectsByType(
                    _boardManagerType,
                    FindObjectsInactive.Exclude,
                    FindObjectsSortMode.None);
                if (bmObjs != null && bmObjs.Length > 0) bm = bmObjs[0];
            }
            if (bm == null) return null;

            if (_boardManagerPlayerPortraitField.GetValue(bm) is GameObject ppGo && ppGo != null)
            {
                return ppGo.GetComponent(_encounterControllerType);
            }
        }
        catch { }
        return null;
    }

    private static bool IsEncounterPlayerHeroPortrait(Component encComp)
    {
        if (encComp == null) return false;
        try
        {
            if (_encounterIsHeroPortraitProp?.GetValue(encComp) is true) return true;
            Component playerPort = TryGetBoardManagerPlayerPortraitEncounter();
            if (playerPort != null && ReferenceEquals(playerPort, encComp)) return true;
        }
        catch { }
        return false;
    }

    // ── 安装 4 大渲染通路 + 回收钩子 ─────────────────────────────────────────

    private static void InstallFourRenderPipelinePatches(SafeHarmonyPatcher patcher)
    {
        // 通路 1：3D 物品与战报回放 (ItemVisualsController / CardController / BoardManager)
        var itemVisType = GameInspector.FindTypeSafe("TheBazaar.Game.CardFrames.ItemVisualsController");
        _recapItemVisualControllerType = GameInspector.FindTypeSafe("TheBazaar.RecapItemVisualController", "RecapItemVisualController");
        _cardControllerType = GameInspector.FindTypeSafe("CardController", "TheBazaar.CardController");

        if (itemVisType != null)
        {
            _itemVisualsControllerType = itemVisType;
            _itemMatInstanceField = AccessTools.Field(itemVisType, "materialInstance");
            _itemArtRendererField = AccessTools.Field(itemVisType, "cardIllustrationRenderer");
            _itemFrameAnchorField = AccessTools.Field(itemVisType, "cardFrameAnchor");
            _itemControllerField = AccessTools.Field(itemVisType, "_itemController");
            _itemBackVisibleField = AccessTools.Field(itemVisType, "_backVisible");
            _getItemArtRenderer = CompileFieldGetter<Renderer>(_itemArtRendererField);
            _getItemFrameAnchor = CompileFieldGetter<Transform>(_itemFrameAnchorField);
            _getItemController = CompileFieldGetter<object>(_itemControllerField);
            _getItemBackVisible = CompileFieldGetter<bool>(_itemBackVisibleField);

            var cardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            var loadoutType = GameInspector.FindTypeSafe(
                "BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout",
                "TheBazaar.BazaarCollectionLoadout");
            if (cardType != null && loadoutType != null)
            {
                patcher.TryPatch(
                    itemVisType,
                    "Setup",
                    new[] { cardType, loadoutType },
                    prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetupCardPrefix)),
                    postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetupCardPostfix)),
                    optional: true,
                    label: "Visual.P1.ItemVisualsController.Setup(Card)");
            }

            var itCardType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Cards.ITCard");
            if (itCardType != null)
            {
                patcher.TryPatch(
                    itemVisType,
                    "Setup",
                    new[] { itCardType },
                    prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetupTemplatePrefix)),
                    postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetupTemplatePostfix)),
                    optional: true,
                    label: "Visual.P1.ItemVisualsController.Setup(ITCard)");
            }

            var tierType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Core.Types.ETier");
            var cardBackType = GameInspector.FindTypeSafe("TheBazaar.Assets.Scripts.ScriptableObjectsScripts.CardBackAssetDataSO");
            var enchType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Core.Types.EEnchantmentType");
            if (tierType != null && cardBackType != null && enchType != null)
            {
                var nullableEnch = typeof(Nullable<>).MakeGenericType(enchType);
                patcher.TryPatch(
                    itemVisType,
                    "Setup",
                    new[] { typeof(Material), tierType, cardBackType, typeof(bool), nullableEnch },
                    prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetupMaterialPrefix)),
                    optional: true,
                    label: "Visual.P1.ItemVisualsController.Setup(Material)");
            }

            patcher.TryPatch(
                itemVisType,
                "Cleanup",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsCleanupPrefix)),
                optional: true,
                label: "Visual.P1.ItemVisualsController.Cleanup");

            patcher.TryPatch(
                itemVisType,
                "SetCardFrameMaterial",
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(ItemVisualsSetMaterialPostfix)),
                optional: true,
                label: "Visual.P1.ItemVisualsController.SetCardFrameMaterial");
        }

        // P0-29：管线 1 补齐 CardController.ClearVisualProxy Prefix + BoardManager.HideRecapView Postfix（严禁挂 HideRecapDeck）
        if (_cardControllerType != null)
        {
            patcher.TryPatch(
                _cardControllerType,
                "ClearVisualProxy",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardControllerClearVisualProxyPrefix)),
                optional: true,
                label: "Visual.P1.CardController.ClearVisualProxy");
        }

        var boardMgrType = GameInspector.FindTypeSafe("BoardManager", "TheBazaar.BoardManager");
        if (boardMgrType != null)
        {
            _boardManagerType = boardMgrType;
            // P2-01：BoardManager.IsRecapViewOpen 为官方自动属性，移除无效的 _isRecapViewOpen 私有字段查找以消除 HarmonyX 启动告警
            _boardManagerIsRecapOpenProp = AccessTools.Property(boardMgrType, "IsRecapViewOpen");
            _boardManagerPlayerPortraitField = AccessTools.Field(boardMgrType, "playerPortrait");
            patcher.TryPatch(
                boardMgrType,
                "HideRecapView",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(BoardManagerHideRecapViewPrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(BoardManagerHideRecapViewPostfix)),
                optional: true,
                label: "Visual.P1.BoardManager.HideRecapView");
        }

        // 通路 2：3D 技能圆牌与技能代理 (SkillController / SkillProxyRenderer / SkillIconUpdater)
        var skillCtrlType = GameInspector.FindTypeSafe("SkillController", "TheBazaar.SkillController");
        _skillControllerType = skillCtrlType;
        if (skillCtrlType != null)
        {
            _skillUpdateIconMethod = AccessTools.Method(skillCtrlType, "UpdateSkillIcon", new[] { typeof(Texture) });
            _skillCtrlCardDataProp = AccessTools.Property(skillCtrlType, "CardData");
            _skillCtrlCurrentFrameField = AccessTools.Field(skillCtrlType, "_currentFrame");
            patcher.TryPatch(
                skillCtrlType,
                "Setup",
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillControllerSetupPostfix)),
                optional: true,
                label: "Visual.P2.SkillController.Setup");
            patcher.TryPatch(
                skillCtrlType,
                "UpdateCard",
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillControllerUpdateCardPostfix)),
                optional: true,
                label: "Visual.P2.SkillController.UpdateCard");
            patcher.TryPatch(
                skillCtrlType,
                "UpdateSkillIcon",
                new[] { typeof(Texture) },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillUpdateIconPostfix)),
                optional: true,
                label: "Visual.P2.SkillController.UpdateSkillIcon");
            // P0-29：SkillController.Cleanup Prefix 先还原快照与释放租约，再由原版 PoolObject
            patcher.TryPatch(
                skillCtrlType,
                "Cleanup",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillControllerCleanupPrefix)),
                optional: true,
                label: "Visual.P2.SkillController.Cleanup");
        }

        _skillIconUpdaterType = GameInspector.FindTypeSafe("SkillIconUpdater", "TheBazaar.SkillIconUpdater");
        if (_skillIconUpdaterType != null)
        {
            // P0-23 + P1-01：挂钩 SkillIconUpdater.UpdateSkillIconMaterial(Texture) 落盘瞬间替换并追加 Postfix 延迟贴图补刷
            patcher.TryPatch(
                _skillIconUpdaterType,
                "UpdateSkillIconMaterial",
                new[] { typeof(Texture) },
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillIconUpdaterMaterialPrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillIconUpdaterMaterialPostfix)),
                optional: true,
                label: "Visual.P2.SkillIconUpdater.UpdateSkillIconMaterial");
        }

        var skillProxyType = GameInspector.FindTypeSafe("SkillProxyRenderer", "TheBazaar.SkillProxyRenderer");
        _skillProxyRendererType = skillProxyType;
        if (skillProxyType != null)
        {
            var skillCardArgType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            var skillTierArgType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Core.Types.ETier");
            var tooltipDataTypeForSkill = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardTooltipData");

            _skillProxyUpdateIconMethod = AccessTools.Method(skillProxyType, "UpdateSkillIcon", new[] { typeof(Texture) });
            _skillProxyCardProp = AccessTools.Property(skillProxyType, "Card");
            _skillProxyCardSetter = _skillProxyCardProp?.GetSetMethod(nonPublic: true);
            _skillProxyTierSetter = AccessTools.Property(skillProxyType, "Tier")?.GetSetMethod(nonPublic: true);
            _skillProxyTooltipDataField = AccessTools.Field(skillProxyType, "_tooltipData");
            _skillProxyLoadCurrentFrameMethod = skillTierArgType != null
                ? AccessTools.Method(skillProxyType, "LoadCurrentFrame", new[] { skillTierArgType })
                : AccessTools.Method(skillProxyType, "LoadCurrentFrame");
            _skillProxyCurrentTierFrameField = AccessTools.Field(skillProxyType, "_currentTierFrame");
            _skillProxyTierParentField = AccessTools.Field(skillProxyType, "_tierParentTransform");
            _skillProxyDefaultTexField = AccessTools.Field(skillProxyType, "_skillIconDefaultTexture");
            _createCardTooltipDataMethod = (tooltipDataTypeForSkill != null && skillCardArgType != null)
                ? AccessTools.Method(tooltipDataTypeForSkill, "CreateCardTooltipData", new[] { skillCardArgType })
                : null;

            // P3-08 + P1-01：Prefix 对空/空白 ArtKey 做静默安全回退防刷屏，Postfix 绑定视觉代理上下文
            patcher.TryPatch(
                skillProxyType,
                "Initialize",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillProxyInitializePrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillProxyInitializePostfix)),
                optional: true,
                label: "Visual.P2.SkillProxyRenderer.Initialize");
            patcher.TryPatch(
                skillProxyType,
                "UpdateSkillIcon",
                new[] { typeof(Texture) },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillUpdateIconPostfix)),
                optional: true,
                label: "Visual.P2.SkillProxyRenderer.UpdateSkillIcon");
            // P1-01：升阶重建 _currentTierFrame 后于 UpdateCard Task 落地补刷自定义技能图标
            patcher.TryPatch(
                skillProxyType,
                "UpdateCard",
                skillCardArgType != null ? new[] { skillCardArgType, typeof(bool) } : null,
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(SkillProxyUpdateCardPostfix)),
                optional: true,
                label: "Visual.P2.SkillProxyRenderer.UpdateCard");
        }

        // 通路 3：2D UI 预览 (CardPreviewBase 4 参 SetUp / CardPreviewItem / CardPreviewSkill / CardPreviewEncounter)
        var previewBase = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewBase");
        _previewBaseType = previewBase;
        if (previewBase != null)
        {
            _previewCardDataField = AccessTools.Field(previewBase, "_cardData");
            _previewClientCardField = AccessTools.Field(previewBase, "_clientCard");
            _previewCardImageField = AccessTools.Field(previewBase, "_cardImage");
            _previewBaseUpdateOffsetMethod = AccessTools.Method(previewBase, "UpdateOffset", Type.EmptyTypes);

            // P0-26：必须显式指定 4 参类型数组防止 CardPreviewBase.SetUp 双重载引发 AmbiguousMatchException
            var tCardBaseType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Cards.TCardBase");
            var tCardInstType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Cards.TCardInstance");
            if (tCardBaseType != null && tCardInstType != null)
            {
                patcher.TryPatch(
                    previewBase,
                    "SetUp",
                    new[] { tCardBaseType, typeof(bool), tCardInstType, typeof(CancellationToken) },
                    prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewBaseSetUpPrefix)),
                    postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewBaseSetUpPostfix)),
                    optional: true,
                    label: "Visual.P3.CardPreviewBase.SetUp(4)");
            }

            patcher.TryPatch(
                previewBase,
                "CreateTooltipData",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewBaseCreateTooltipDataPostfix)),
                optional: true,
                label: "Visual.P3.CardPreviewBase.CreateTooltipData");
        }

        var previewItem = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewItem");
        if (previewItem != null)
        {
            _previewItemType = previewItem;
            _previewItemMaterialField = AccessTools.Field(previewItem, "_cardMaterial");
            _previewItemAspectFitterField = AccessTools.Field(previewItem, "_aspectRatioFitter");
            _previewItemResizeMethod = AccessTools.Method(previewItem, "Resize", Type.EmptyTypes);
            patcher.TryPatch(
                previewItem,
                "UpdateCardImageMaterial",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewItemPrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewItemPostfix)),
                optional: true,
                label: "Visual.P3.CardPreviewItem.UpdateCardImageMaterial");
            patcher.TryPatch(
                previewItem,
                "Resize",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewItemResizePrefix)),
                optional: true,
                label: "Visual.P3.CardPreviewItem.Resize");
        }

        var previewSkill = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewSkill");
        if (previewSkill != null)
        {
            _previewSkillType = previewSkill;
            patcher.TryPatch(
                previewSkill,
                "LoadArt",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewSkillPrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewSkillPostfix)),
                optional: true,
                label: "Visual.P3.CardPreviewSkill.LoadArt");
        }

        var previewEncounter = GameInspector.FindTypeSafe("TheBazaar.UI.CardPreviewEncounter");
        if (previewEncounter != null)
        {
            _previewEncounterType = previewEncounter;
            _previewEncounterPortraitField = AccessTools.Field(previewEncounter, "_portraitImage");
            patcher.TryPatch(
                previewEncounter,
                "LoadArt",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewEncounterPrefix)),
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardPreviewEncounterPostfix)),
                optional: true,
                label: "Visual.P3.CardPreviewEncounter.LoadArt");
        }

        // 通路 4：遭遇卡与战斗立绘 (EncounterController)
        var encCtrl = GameInspector.FindTypeSafe("EncounterController", "TheBazaar.EncounterController");
        if (encCtrl != null)
        {
            _encounterControllerType = encCtrl;
            _encounterPortraitRendererField = AccessTools.Field(encCtrl, "portrait");
            _encounterAnimatedPortraitField = AccessTools.Field(encCtrl, "_currentAnimatedPortraitInstance");
            _encounterIsHeroPortraitProp = AccessTools.Property(encCtrl, "IsHeroPortrait");
            _encounterCurrentDataObjProp = AccessTools.Property(encCtrl, "CurrentEncounterDataObject");
            _encounterHideDefaultAnimMethod = AccessTools.Method(encCtrl, "HideDefaultAnimatedPortrait");
            _encounterBackgroundRendererField = AccessTools.Field(encCtrl, "backgroundRenderer");
            _encounterInstancedBgMatField = AccessTools.Field(encCtrl, "instancedBackgroundMaterial");
            _encounterCardDataProp = AccessTools.Property(encCtrl, "CardData");
            _getEncounterPortraitRenderer = CompileFieldGetter<Renderer>(_encounterPortraitRendererField);
            _getEncounterCardData = CompilePropertyGetter(_encounterCardDataProp);

            var frameType = GameInspector.FindTypeSafe(
                "TheBazaar.Game.CardFrames.CardFrameController",
                "CardFrameController",
                "TheBazaar.CardFrameController");
            if (frameType != null)
            {
                _cardFrameUpdateBgMethod = AccessTools.Method(frameType, "UpdateBackgroundMaterial", new[] { typeof(Texture) });
            }

            patcher.TryPatch(
                encCtrl,
                "Setup",
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(EncounterControllerSetupPostfix)),
                optional: true,
                label: "Visual.P4.EncounterController.Setup");

            // P0-24：在 SetupEncounterController 异步装配完成后立即补刷自定义奇遇立绘/背景
            var encSoType = GameInspector.FindTypeSafe(
                "EncounterAssetDataSO",
                "TheBazaar.Assets.Scripts.ScriptableObjectsScripts.EncounterAssetDataSO");
            if (encSoType != null)
            {
                _encounterDataPortraitTexField = AccessTools.Field(encSoType, "portraitTextureReference");
                _encounterDataBgTexField = AccessTools.Field(encSoType, "backgroundTextureReference");
            }
            var setupEncCtrlMethod = encSoType != null
                ? AccessTools.Method(encCtrl, "SetupEncounterController", new[] { encSoType })
                : AccessTools.Method(encCtrl, "SetupEncounterController");
            if (setupEncCtrlMethod != null)
            {
                patcher.TryPatchMethod(
                    setupEncCtrlMethod,
                    postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(EncounterControllerSetupEncounterPostfix)),
                    optional: true,
                    label: "Visual.P4.EncounterController.SetupEncounterController");
            }

            // Visual Skin Studio：英雄主立绘（EncounterController.SetupHero）热替换分支
            patcher.TryPatch(
                encCtrl,
                "SetupHero",
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(EncounterControllerSetupHeroPostfix)),
                optional: true,
                label: "Visual.P4.EncounterController.SetupHero");

            // P0-29：EncounterController.Cleanup Prefix 先还原原版立绘/背景 MPB 与租约
            patcher.TryPatch(
                encCtrl,
                "Cleanup",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(EncounterControllerCleanupPrefix)),
                optional: true,
                label: "Visual.P4.EncounterController.Cleanup");
        }

        // 通路 4b（Bug 8 根治）：奇遇选项步骤球 (RewardController / ECardType.EncounterStep)
        var rewardCtrl = GameInspector.FindTypeSafe("RewardController", "TheBazaar.RewardController");
        if (rewardCtrl != null)
        {
            _rewardControllerType = rewardCtrl;
            _rewardIconRendererField = AccessTools.Field(rewardCtrl, "iconRenderer");
            _rewardInstancedMaterialField = AccessTools.Field(rewardCtrl, "instancedMaterial");
            _rewardCardDataProp = AccessTools.Property(rewardCtrl, "CardData");
            _getRewardCardData = CompilePropertyGetter(_rewardCardDataProp);

            var cardTypeForReward = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            MethodInfo rewardSetupMethod = cardTypeForReward != null
                ? AccessTools.Method(rewardCtrl, "Setup", new[] { typeof(string), cardTypeForReward })
                : AccessTools.Method(rewardCtrl, "Setup");
            if (rewardSetupMethod != null)
            {
                patcher.TryPatchMethod(
                    rewardSetupMethod,
                    postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(RewardControllerSetupPostfix)),
                    optional: true,
                    label: "Visual.P4b.RewardController.Setup");
            }

            patcher.TryPatch(
                rewardCtrl,
                "Cleanup",
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(RewardControllerCleanupPrefix)),
                optional: true,
                label: "Visual.P4b.RewardController.Cleanup");
        }
    }

    // ── 安装 P0-20 融合隔离 + P0-21 野怪悬停 + P0-29 MonsterBoardTooltip 回收 ──

    private static void InstallFusionAndMonsterPreviewPatches(SafeHarmonyPatcher patcher)
    {
        var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
        if (dataType != null)
        {
            _dataRunProp = dataType.GetProperty("Run", BindingFlags.Public | BindingFlags.Static);
            _dataEntitiesProp = dataType.GetProperty("Entities", BindingFlags.Public | BindingFlags.Static);
            _dataGetStaticMethod = dataType.GetMethod("GetStatic", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        }

        // P0-20：融合逻辑身份隔离 3 钩子
        var itemCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.ItemCard");
        if (itemCardType != null)
        {
            patcher.TryPatch(
                itemCardType,
                "CanFuseWith",
                new[] { itemCardType },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardCanFuseWithPostfix)),
                optional: true,
                label: "Fusion.ItemCard.CanFuseWith");
        }

        var skillCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.SkillCard");
        if (skillCardType != null)
        {
            patcher.TryPatch(
                skillCardType,
                "CanFuseWith",
                new[] { skillCardType },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardCanFuseWithPostfix)),
                optional: true,
                label: "Fusion.SkillCard.CanFuseWith");
        }

        var cardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
        var cardExtType = GameInspector.FindTypeSafe("TheBazaar.CardExtensions");
        if (cardExtType != null && cardType != null)
        {
            patcher.TryPatch(
                cardExtType,
                "CanFuse",
                new[] { cardType },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(CardExtensionsCanFusePostfix)),
                optional: true,
                label: "Fusion.CardExtensions.CanFuse");
        }

        // P0-21：野怪悬停自定义预览
        var tooltipDataType = GameInspector.FindTypeSafe("TheBazaar.Tooltips.CardTooltipData");
        if (tooltipDataType != null)
        {
            patcher.TryPatch(
                tooltipDataType,
                "GetPVEEncounterLevel",
                Type.EmptyTypes,
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(GetPveEncounterLevelPostfix)),
                optional: true,
                label: "MonsterPreview.CardTooltipData.GetPVEEncounterLevel");
        }

        var rewardRendererType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.MonsterRewardRenderer");
        if (rewardRendererType != null && tooltipDataType != null)
        {
            _monsterRewardViewField = AccessTools.Field(rewardRendererType, "_view");
            patcher.TryPatch(
                rewardRendererType,
                "Render",
                new[] { tooltipDataType },
                postfix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(MonsterRewardRendererRenderPostfix)),
                optional: true,
                label: "MonsterPreview.MonsterRewardRenderer.Render");
        }

        var boardRendererType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.MonsterBoardRenderer");
        // P2-01：对齐官方 BazaarGameShared.Domain.Players.TMonster，实现 BuildDisplay(TMonster, CardTooltipData) 精确签名匹配
        var tMonsterType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Players.TMonster");
        if (boardRendererType != null && tooltipDataType != null)
        {
            _monsterBoardViewField = AccessTools.Field(boardRendererType, "_view");
            MethodInfo buildDisplayM = tMonsterType != null
                ? AccessTools.Method(boardRendererType, "BuildDisplay", new[] { tMonsterType, tooltipDataType })
                : AccessTools.Method(boardRendererType, "BuildDisplay");
            if (buildDisplayM != null)
            {
                patcher.TryPatchMethod(
                    buildDisplayM,
                    prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(MonsterBoardRendererBuildDisplayPrefix)),
                    optional: true,
                    label: "MonsterPreview.MonsterBoardRenderer.BuildDisplay");
            }
        }

        // P0-29：MonsterBoardTooltip.HandlePooling Prefix 先还原与释放子项预览租约再交由原版回收
        var boardTooltipType = GameInspector.FindTypeSafe("TheBazaar.UI.Tooltips.MonsterBoardTooltip");
        if (boardTooltipType != null)
        {
            _monsterBoardActiveCardsField = AccessTools.Field(boardTooltipType, "_activeCards");
            _monsterBoardActiveSkillsField = AccessTools.Field(boardTooltipType, "_activeSkills");
            patcher.TryPatch(
                boardTooltipType,
                "HandlePooling",
                Type.EmptyTypes,
                prefix: AccessTools.Method(typeof(CustomContentVisualModule), nameof(MonsterBoardTooltipHandlePoolingPrefix)),
                optional: true,
                label: "Visual.P4.MonsterBoardTooltip.HandlePooling");
        }
    }

    // ── P0-20 融合隔离回调 ───────────────────────────────────────────────────

    private static bool HasAnyCustomCardIdentityBindings()
    {
        var inst = Instance;
        if (inst != null && inst.HasAnyVisualBindings) return true;
        var l10n = LocalizationOverlayModule.Instance;
        return l10n != null && l10n.HasAnyCustomCardIdentityOverrides;
    }

    private static void CardCanFuseWithPostfix(object __instance, object __0, ref bool __result)
    {
        try
        {
            if (!__result || __instance == null || __0 == null || !HasAnyCustomCardIdentityBindings()) return;
            string idA = CardIdentityResolver.ResolveLogicalCardIdentity(__instance);
            string idB = CardIdentityResolver.ResolveLogicalCardIdentity(__0);
            if (!string.Equals(idA, idB, StringComparison.OrdinalIgnoreCase))
            {
                __result = false;
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardCanFuseWithPostfix), ex);
        }
    }

    private static void CardExtensionsCanFusePostfix(object __0, ref bool __result)
    {
        try
        {
            if (!__result || __0 == null || !HasAnyCustomCardIdentityBindings()) return;

            object run = _dataRunProp?.GetValue(null);
            if (run == null) return;
            var playerGetter = _runPlayerGetterByType.GetOrAdd(
                run.GetType(),
                static t => CompilePropertyGetter(t.GetProperty("Player", BindingFlags.Public | BindingFlags.Instance)));
            object player = playerGetter?.Invoke(run);
            if (player == null) return;

            var cardBag = GetCardPropBag(__0.GetType());
            object cardOwner = cardBag.GetOwner != null ? cardBag.GetOwner(__0) : SafeGetPropertyValue(cardBag.Owner, __0);

            // 仅在 cardToFuse.Owner == player 分支执行全量实体逻辑身份复验；
            // Owner != player 分支已由补丁后的 ItemCard/SkillCard.CanFuseWith 精确拦截，绝不误伤原版商店卡！
            if (!ReferenceEquals(cardOwner, player)) return;

            string myId = CardIdentityResolver.ResolveLogicalCardIdentity(__0);
            object myTier = cardBag.GetTier != null ? cardBag.GetTier(__0) : SafeGetPropertyValue(cardBag.Tier, __0);
            if (_dataEntitiesProp?.GetValue(null) is not IDictionary entities) return;

            bool foundLogicalMatch = false;
            foreach (object val in entities.Values)
            {
                if (val == null || ReferenceEquals(val, __0)) continue;
                var otherBag = GetCardPropBag(val.GetType());
                object otherOwner = otherBag.GetOwner != null ? otherBag.GetOwner(val) : SafeGetPropertyValue(otherBag.Owner, val);
                if (ReferenceEquals(otherOwner, cardOwner)) continue;
                object otherTier = otherBag.GetTier != null ? otherBag.GetTier(val) : SafeGetPropertyValue(otherBag.Tier, val);
                if (!Equals(myTier, otherTier)) continue;
                string otherId = CardIdentityResolver.ResolveLogicalCardIdentity(val);
                if (string.Equals(myId, otherId, StringComparison.OrdinalIgnoreCase))
                {
                    foundLogicalMatch = true;
                    break;
                }
            }

            if (!foundLogicalMatch)
            {
                __result = false;
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardExtensionsCanFusePostfix), ex);
        }
    }

    // ── P0-21 野怪悬停自定义预览回调 ─────────────────────────────────────────

    // P2-01：官方 CardTooltipData.GetPVEEncounterLevel() 返回类型为 uint，修正 ref uint __result 使补丁 100% 生效
    private static void GetPveEncounterLevelPostfix(object __instance, ref uint __result)
    {
        try
        {
            if (__instance == null) return;
            if (LocalizationOverlayModule.TryExtractCardMetadata(__instance, out var ov, out _)
                && ov?.MonsterPreview != null && ov.MonsterPreview.Level > 0)
            {
                __result = (uint)ov.MonsterPreview.Level;
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(GetPveEncounterLevelPostfix), ex);
        }
    }

    private static void MonsterRewardRendererRenderPostfix(object __instance, object __0)
    {
        try
        {
            if (__instance == null || __0 == null) return;
            if (!LocalizationOverlayModule.TryExtractCardMetadata(__0, out var ov, out _)
                || ov?.MonsterPreview == null)
            {
                return;
            }

            var mp = ov.MonsterPreview;
            object view = _monsterRewardViewField?.GetValue(__instance);
            if (view == null) return;

            int effLevel = mp.Level > 0 ? mp.Level : Math.Max(1, mp.Day);
            int effDay = mp.Day > 0 ? mp.Day : 1;

            // 反编译对齐：MonsterRewardView.Init(string gold, string xp, string level, string day) + ShowAll(true)
            var initM = AccessTools.Method(view.GetType(), "Init", new[] { typeof(string), typeof(string), typeof(string), typeof(string) });
            if (initM != null)
            {
                initM.Invoke(view, new object[]
                {
                    mp.RewardGold.ToString(),
                    mp.RewardXp.ToString(),
                    effLevel.ToString(),
                    effDay.ToString(),
                });
                var showAllM = AccessTools.Method(view.GetType(), "ShowAll", new[] { typeof(bool) });
                showAllM?.Invoke(view, new object[] { true });
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(MonsterRewardRendererRenderPostfix), ex);
        }
    }

    private static bool MonsterBoardRendererBuildDisplayPrefix(object __instance, object __1)
    {
        try
        {
            if (__instance == null || __1 == null) return true;
            if (!LocalizationOverlayModule.TryExtractCardMetadata(__1, out var ov, out _)
                || ov?.MonsterPreview == null)
            {
                return true;
            }

            object view = _monsterBoardViewField?.GetValue(__instance);
            if (view == null) return true;

            var mp = ov.MonsterPreview;
            var tItemType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Cards.Item.TCardInstanceItem");
            var tSkillType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Cards.Skill.TCardInstanceSkill");
            if (tItemType == null || tSkillType == null) return true;

            // 先回收上次预览卡片，杜绝野怪悬停残留叠加
            var handlePoolingM = AccessTools.Method(view.GetType(), "HandlePooling", Type.EmptyTypes);
            handlePoolingM?.Invoke(view, null);

            var itemListType = typeof(List<>).MakeGenericType(tItemType);
            var skillListType = typeof(List<>).MakeGenericType(tSkillType);
            if (Activator.CreateInstance(itemListType) is not IList itemsList
                || Activator.CreateInstance(skillListType) is not IList skillsList)
            {
                return true;
            }

            // 1. 计算居中槽位宽度并构建 List<TCardInstanceItem>（SocketId 严格使用 EContainerSocketId 0..9）
            var srcItems = mp.Items ?? Array.Empty<CardMonsterLoadoutItemInfo>();
            var resolvedEntries = new List<(CardMonsterLoadoutItemInfo Entry, Guid WireGuid, int Width)>(srcItems.Length);
            int totalSlots = 0;
            for (int i = 0; i < srcItems.Length; i++)
            {
                var entry = srcItems[i];
                if (entry == null) continue;
                if (!TryResolveLoadoutWireGuid(entry, out Guid wireGuid)) continue;
                int width = ResolveLoadoutItemWidth(entry, wireGuid);
                resolvedEntries.Add((entry, wireGuid, width));
                totalSlots += width;
            }

            int clampedTotal = Math.Min(10, totalSlots);
            int cursor = Math.Max(0, (10 - clampedTotal) / 2);
            var itemTplIdProp = tItemType.GetProperty("TemplateId", BindingFlags.Public | BindingFlags.Instance);
            var itemTierProp = tItemType.GetProperty("Tier", BindingFlags.Public | BindingFlags.Instance);
            var itemEnchProp = tItemType.GetProperty("EnchantmentType", BindingFlags.Public | BindingFlags.Instance)
                ?? tItemType.GetProperty("Enchantment", BindingFlags.Public | BindingFlags.Instance);
            var itemSocketProp = tItemType.GetProperty("SocketId", BindingFlags.Public | BindingFlags.Instance);

            for (int i = 0; i < resolvedEntries.Count; i++)
            {
                var (entry, wireGuid, width) = resolvedEntries[i];
                object itemInst = Activator.CreateInstance(tItemType);
                if (itemInst == null) continue;

                SafeSetProp(itemTplIdProp, itemInst, wireGuid);
                if (!string.IsNullOrWhiteSpace(entry.Tier) && Enum.TryParse<ETier>(entry.Tier.Trim(), true, out var tierVal))
                {
                    SafeSetProp(itemTierProp, itemInst, tierVal);
                }
                if (!string.IsNullOrWhiteSpace(entry.Enchantment) && Enum.TryParse<EEnchantmentType>(entry.Enchantment.Trim(), true, out var enchVal))
                {
                    SafeSetProp(itemEnchProp, itemInst, enchVal);
                }

                int slotIdx = Math.Min(9, Math.Max(0, cursor));
                AssignSocketIdProperty(itemSocketProp, itemInst, slotIdx);
                cursor = Math.Min(10, cursor + width);

                if (!string.IsNullOrWhiteSpace(entry.CardId))
                {
                    PreviewContextMap.AddOrUpdate(itemInst, new PreviewCardContext(entry.CardId, wireGuid.ToString(), ov.ModId));
                }
                itemsList.Add(itemInst);
            }

            // 2. 构建 List<TCardInstanceSkill>
            var srcSkills = mp.Skills ?? Array.Empty<CardMonsterLoadoutItemInfo>();
            var skillTplIdProp = tSkillType.GetProperty("TemplateId", BindingFlags.Public | BindingFlags.Instance);
            var skillTierProp = tSkillType.GetProperty("Tier", BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < srcSkills.Length; i++)
            {
                var entry = srcSkills[i];
                if (entry == null) continue;
                if (!TryResolveLoadoutWireGuid(entry, out Guid wireGuid)) continue;

                object skillInst = Activator.CreateInstance(tSkillType);
                if (skillInst == null) continue;

                SafeSetProp(skillTplIdProp, skillInst, wireGuid);
                if (!string.IsNullOrWhiteSpace(entry.Tier) && Enum.TryParse<ETier>(entry.Tier.Trim(), true, out var tierVal))
                {
                    SafeSetProp(skillTierProp, skillInst, tierVal);
                }
                if (!string.IsNullOrWhiteSpace(entry.CardId))
                {
                    PreviewContextMap.AddOrUpdate(skillInst, new PreviewCardContext(entry.CardId, wireGuid.ToString(), ov.ModId));
                }
                skillsList.Add(skillInst);
            }

            var handleBoardStateM = AccessTools.Method(view.GetType(), "HandleBoardState");
            if (handleBoardStateM == null) return true;

            handleBoardStateM.Invoke(view, new object[] { itemsList, skillsList, mp.HealthMax });
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(MonsterBoardRendererBuildDisplayPrefix), ex);
            return true;
        }
    }

    private static bool TryResolveLoadoutWireGuid(CardMonsterLoadoutItemInfo entry, out Guid wireGuid)
    {
        wireGuid = Guid.Empty;
        if (entry == null) return false;
        if (!string.IsNullOrWhiteSpace(entry.WireTemplateId) && Guid.TryParse(entry.WireTemplateId.Trim(), out wireGuid) && wireGuid != Guid.Empty)
            return true;
        if (!string.IsNullOrWhiteSpace(entry.CardId) && Guid.TryParse(entry.CardId.Trim(), out wireGuid) && wireGuid != Guid.Empty)
            return true;
        if (!string.IsNullOrWhiteSpace(entry.CardId) && Instance != null
            && Instance.TryResolveWireTemplateIdForCustomCard(entry.CardId.Trim(), out string mapped)
            && Guid.TryParse(mapped, out wireGuid) && wireGuid != Guid.Empty)
            return true;
        return false;
    }

    private static int ResolveLoadoutItemWidth(CardMonsterLoadoutItemInfo entry, Guid wireGuid)
    {
        // 双审备忘 #1：优先读取 monsterPreview.items[].size，缺失时回落静态模板 Size
        if (!string.IsNullOrWhiteSpace(entry?.Size))
        {
            int fromEntry = MapCardSizeNameToSlotWidth(entry.Size);
            if (fromEntry > 0) return fromEntry;
        }
        try
        {
            var staticMgr = _dataGetStaticMethod?.Invoke(null, null);
            var getCardM = staticMgr?.GetType().GetMethod("GetCardById", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Guid) }, null);
            object tpl = getCardM?.Invoke(staticMgr, new object[] { wireGuid });
            if (tpl != null)
            {
                var sizeProp = tpl.GetType().GetProperty("Size", BindingFlags.Public | BindingFlags.Instance);
                string sizeName = sizeProp?.GetValue(tpl)?.ToString();
                int fromTpl = MapCardSizeNameToSlotWidth(sizeName);
                if (fromTpl > 0) return fromTpl;
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L1185", diagEx); }
        return 1;
    }

    private static int MapCardSizeNameToSlotWidth(string sizeName)
    {
        if (string.IsNullOrWhiteSpace(sizeName)) return 0;
        string s = sizeName.Trim();
        if (string.Equals(s, "Large", StringComparison.OrdinalIgnoreCase)) return 3;
        if (string.Equals(s, "Medium", StringComparison.OrdinalIgnoreCase)) return 2;
        if (string.Equals(s, "Small", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private static void AssignSocketIdProperty(PropertyInfo prop, object target, int slotIdx)
    {
        if (prop == null || !prop.CanWrite || target == null) return;
        try
        {
            Type pType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
            if (pType == typeof(EContainerSocketId))
            {
                prop.SetValue(target, (EContainerSocketId)slotIdx);
            }
            else if (pType.IsEnum)
            {
                prop.SetValue(target, Enum.ToObject(pType, slotIdx));
            }
            else if (pType == typeof(int))
            {
                prop.SetValue(target, slotIdx);
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L1218", diagEx); }
    }

    private static void SafeSetProp(PropertyInfo prop, object target, object value)
    {
        if (prop == null || !prop.CanWrite || target == null) return;
        try { prop.SetValue(target, value); } catch { }
    }

    private static void MonsterBoardTooltipHandlePoolingPrefix(object __instance)
    {
        try
        {
            if (__instance == null) return;
            CleanupPreviewCollection(_monsterBoardActiveCardsField?.GetValue(__instance) as IEnumerable);
            CleanupPreviewCollection(_monsterBoardActiveSkillsField?.GetValue(__instance) as IEnumerable);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(MonsterBoardTooltipHandlePoolingPrefix), ex);
        }
    }

    private static void CleanupPreviewCollection(IEnumerable items)
    {
        if (items == null) return;
        foreach (object obj in items)
        {
            if (obj is not Component comp || comp == null) continue;
            var agent = comp.GetComponent<CardVisualOverrideAgent>();
            if (agent != null)
            {
                agent.RestorePreviewVisualIfApplied(comp);
                agent.ClearContext();
            }
            PreviewContextMap.Remove(comp);
            object clientCard = _previewClientCardField?.GetValue(comp);
            if (clientCard != null) PreviewContextMap.Remove(clientCard);
        }
    }

    // ── 通路 1 回调：3D 物品与回放 ───────────────────────────────────────────

    private struct ItemSetupState
    {
        public CardVisualOverrideAgent Agent;
        public CardVisualQuery Query;
        public bool Active;
    }

    private static bool HasAnyActiveCustomVisualOrBadgePipeline()
    {
        var inst = Instance;
        if (inst != null && inst.HasAnyVisualBindings) return true;
        var l10n = LocalizationOverlayModule.Instance;
        return l10n != null && (l10n.HasAnyCounterDisplays || l10n.HasAnyCustomCardIdentityOverrides);
    }

    private static void ItemVisualsSetupCardPrefix(Component __instance, object __0, out ItemSetupState __state)
    {
        __state = default;
        try
        {
            if (__instance == null || Instance == null) return;
            if (!HasAnyActiveCustomVisualOrBadgePipeline())
            {
                var existing = __instance.GetComponent<CardVisualOverrideAgent>();
                if (existing != null) existing.ClearContext();
                return;
            }

            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            if (__0 == null)
            {
                agent.ClearContext();
                return;
            }
            agent.BoundCardObj = __0;
            var query = BuildQueryFromCard(__0, CardVisualTarget.ItemArt);
            agent.BeginTypedSetup(query);
            __state = new ItemSetupState { Agent = agent, Query = query, Active = true };
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupCardPrefix), ex);
        }
    }

    private static void ItemVisualsSetupCardPostfix(Component __instance, object __0, Task __result, ItemSetupState __state)
    {
        try
        {
            if (__instance == null || __0 == null || Instance == null) return;
            if (!__state.Active && !HasAnyActiveCustomVisualOrBadgePipeline()) return;

            var agent = __state.Agent != null ? __state.Agent : GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.BoundCardObj = __0;
            var query = __state.Active ? __state.Query : BuildQueryFromCard(__0, CardVisualTarget.ItemArt);
            if (!agent.HasContext || !agent.MatchesQuery(in query))
            {
                agent.SetContext(query);
            }
            agent.FinishTypedSetupEntry(__result);

            if (!Instance.TryResolveVisual(in query, out _) && !string.IsNullOrEmpty(query.InstanceId))
            {
                ModContentSyncClient.Instance.NotifyUnboundInstanceSeen(query.InstanceId, query.TemplateId);
            }

            if (__result != null && !__result.IsCompleted)
            {
                uint epoch = agent.Epoch;
                _ = __result.ContinueWith(_ => MainThreadDispatcher.Enqueue(() => TryApplyItemVisual(__instance, agent, epoch)), TaskScheduler.Default);
            }
            else
            {
                TryApplyItemVisual(__instance, agent, agent.Epoch);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupCardPostfix), ex);
        }
    }

    private static void ItemVisualsSetupTemplatePrefix(Component __instance, object __0)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.BoundCardObj = null;
            string tplId = ReadTemplateId(__0);
            if (string.IsNullOrEmpty(tplId))
            {
                agent.ClearContext();
                return;
            }
            agent.BeginTypedSetup(new CardVisualQuery(null, null, tplId, 0, null, CardVisualTarget.ItemArt));
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupTemplatePrefix), ex);
        }
    }

    private static void ItemVisualsSetupTemplatePostfix(Component __instance, object __0, Task __result)
    {
        try
        {
            if (__instance == null || __0 == null || Instance == null) return;
            string tplId = ReadTemplateId(__0);
            if (string.IsNullOrEmpty(tplId)) return;

            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.BoundCardObj = null;
            var query = new CardVisualQuery(null, null, tplId, 0, null, CardVisualTarget.ItemArt);
            if (!agent.HasContext || !agent.MatchesQuery(in query))
            {
                agent.SetContext(query);
            }
            agent.FinishTypedSetupEntry(__result);

            if (__result != null && !__result.IsCompleted)
            {
                uint epoch = agent.Epoch;
                _ = __result.ContinueWith(_ => MainThreadDispatcher.Enqueue(() => TryApplyItemVisual(__instance, agent, epoch)), TaskScheduler.Default);
            }
            else
            {
                TryApplyItemVisual(__instance, agent, agent.Epoch);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupTemplatePostfix), ex);
        }
    }

    private static void ItemVisualsSetupMaterialPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent == null) return;
            if (agent.IsTypedSetupInFlight) return;

            object liveCard = ResolveLiveCardFromVisuals(__instance);
            if (liveCard != null && agent.HasContext && LiveCardMatchesAgent(__instance, agent))
            {
                return;
            }
            agent.ClearContext();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetupMaterialPrefix), ex);
        }
    }

    private static void ItemVisualsCleanupPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent != null)
            {
                Material mat = _itemMatInstanceField?.GetValue(__instance) as Material;
                if (mat != null) agent.RestoreOriginalMaterialIfApplied(mat);
                agent.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsCleanupPrefix), ex);
        }
    }

    private static void CardControllerClearVisualProxyPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agents = __instance.GetComponentsInChildren<CardVisualOverrideAgent>(includeInactive: true);
            if (agents == null) return;
            for (int i = 0; i < agents.Length; i++)
            {
                var ag = agents[i];
                if (ag == null) continue;
                if (ag.HostController != null && _itemVisualsControllerType != null && _itemVisualsControllerType.IsInstanceOfType(ag.HostController))
                {
                    Material mat = _itemMatInstanceField?.GetValue(ag.HostController) as Material;
                    if (mat != null) ag.RestoreOriginalMaterialIfApplied(mat);
                }
                ag.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardControllerClearVisualProxyPrefix), ex);
        }
    }

    private static void BoardManagerHideRecapViewPrefix(object __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (__instance == null) return;
            if (_boardManagerIsRecapOpenProp?.GetValue(__instance) is bool bp) __state = bp;
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L1450", diagEx); }
    }

    private static void BoardManagerHideRecapViewPostfix(object __instance, bool __state)
    {
        try
        {
            if (!__state || __instance == null) return;
            bool nowOpen = false;
            if (_boardManagerIsRecapOpenProp?.GetValue(__instance) is bool bp) nowOpen = bp;
            if (nowOpen) return;

            var agents = UnityEngine.Object.FindObjectsByType<CardVisualOverrideAgent>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (agents == null) return;
            for (int i = 0; i < agents.Length; i++)
            {
                var ag = agents[i];
                if (ag == null || !ag.IsRecapPooledHost) continue;
                ag.RestoreAllKnownSnapshots();
                ag.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BoardManagerHideRecapViewPostfix), ex);
        }
    }

    private static void ItemVisualsSetMaterialPostfix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent == null || !agent.HasContext) return;
            TryApplyItemVisual(__instance, agent, agent.Epoch);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(ItemVisualsSetMaterialPostfix), ex);
        }
    }

    private static bool LiveCardMatchesAgent(Component visualsComp, CardVisualOverrideAgent agent)
    {
        if (visualsComp == null || agent == null || !agent.HasContext) return false;
        object liveCard = ResolveLiveCardFromVisuals(visualsComp) ?? agent.BoundCardObj;
        if (liveCard == null) return true;

        var liveQuery = BuildQueryFromCard(liveCard, CardVisualTarget.ItemArt);
        if (!string.IsNullOrEmpty(liveQuery.InstanceId) && !string.IsNullOrEmpty(agent.LastQuery.InstanceId)
            && !string.Equals(liveQuery.InstanceId, agent.LastQuery.InstanceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(liveQuery.TemplateId) && !string.IsNullOrEmpty(agent.LastQuery.TemplateId)
            && !string.Equals(liveQuery.TemplateId, agent.LastQuery.TemplateId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static object ResolveLiveCardFromVisuals(Component visualsComp)
    {
        if (visualsComp == null) return null;
        try
        {
            object itemCtrl = _itemControllerField?.GetValue(visualsComp);
            if (itemCtrl == null) return null;
            var prop = _itemControllerCardDataPropByType.GetOrAdd(
                itemCtrl.GetType(),
                static t => t.GetProperty("CardData", BindingFlags.Public | BindingFlags.Instance));
            return prop?.GetValue(itemCtrl);
        }
        catch
        {
            return null;
        }
    }

    private static void TryApplyItemVisual(Component visualsComp, CardVisualOverrideAgent agent, uint capturedEpoch)
    {
        try
        {
            if (visualsComp == null || agent == null || !agent.HasContext || agent.Epoch != capturedEpoch || Instance == null) return;
            if (!LiveCardMatchesAgent(visualsComp, agent)) return;

            Material mat = _itemMatInstanceField?.GetValue(visualsComp) as Material;
            if (!Instance.TryResolveVisual(agent.LastQuery, out var binding) || binding == null)
            {
                if (mat != null)
                {
                    agent.RestoreOriginalMaterialIfApplied(mat);
                }
                return;
            }

            if (mat == null) return;

            int matId = mat.GetInstanceID();
            bool flipArt = binding.FlipArtHorizontal;
            if (string.IsNullOrWhiteSpace(binding.LocalImagePath))
            {
                if (!flipArt) return;
                if (agent.IsAlreadyAppliedTo(matId, string.Empty, flipHorizontal: true)) return;
                agent.EnsureOriginalMaterialSnapshot(mat);
                if (CardTextureCache.Instance.ApplyHorizontalFlipToUrpMaterial(mat, flipHorizontal: true))
                {
                    agent.MarkApplied(matId, string.Empty, flipHorizontal: true);
                }
                return;
            }

            if (agent.IsAlreadyAppliedTo(matId, binding.LocalImagePath, flipArt)) return;

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.Item3D", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (visualsComp == null || agent == null || !agent.HasContext || agent.Epoch != capturedEpoch
                        || !LiveCardMatchesAgent(visualsComp, agent))
                    {
                        return;
                    }

                    Material currentMat = _itemMatInstanceField?.GetValue(visualsComp) as Material;
                    if (currentMat == null) return;

                    int curMatId = currentMat.GetInstanceID();
                    if (agent.IsAlreadyAppliedTo(curMatId, binding.LocalImagePath, flipArt)) return;

                    agent.EnsureOriginalMaterialSnapshot(currentMat);

                    if (CardTextureCache.Instance.ApplyTextureToUrpMaterial(currentMat, lease.Asset.Texture, binding.DisableParallaxPremium, flipArt))
                    {
                        agent.TakePrimaryLease(ref lease);
                        agent.MarkApplied(curMatId, binding.LocalImagePath, flipArt);
                    }
                    else
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.Item3D", binding.LocalImagePath, "apply_urp_material_failed", binding.CustomCardId ?? binding.TemplateId);
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("TryApplyItemVisual.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyItemVisual), ex);
        }
    }

    // ── 通路 2 回调：3D 技能圆牌（P0-23 落盘瞬间拦截 + P1-01 4 连修 + P3-08 空 ArtKey 兜底 + P0-29 Prefix 还原）─────

    private static void SkillIconUpdaterMaterialPrefix(Component __instance, ref Texture __0)
    {
        try
        {
            if (__instance == null || Instance == null) return;

            Component host = FindSkillHostForUpdater(__instance);
            if (host == null) return;

            var agent = EnsureSkillAgentForHost(host);
            if (agent == null) return;

            if (!_inModSkillIconApply)
            {
                agent.SaveOriginalSkillTexture(__instance, __0);
                // 原版重新写入贴图前失效旧已应用标记，确保后续补刷判定准确
                agent.InvalidateSkillAppliedMarker();
            }

            if (_inModSkillIconApply || !agent.HasContext || agent.LastQuery.Target != CardVisualTarget.SkillIcon)
                return;

            if (!Instance.TryResolveVisual(agent.LastQuery, out var binding) || binding == null)
                return;

            uint capturedEpoch = agent.Epoch;
            int updaterId = __instance.GetInstanceID();
            Texture syncTex = null;
            bool finishedSync = false;

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.SkillIconPrefix", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (__instance == null || agent == null || !agent.HasContext || agent.Epoch != capturedEpoch) return;

                    if (!finishedSync)
                    {
                        // 缓存已热命中：同步在落盘瞬间零延迟替换 ref Texture __0
                        syncTex = lease.Asset.Texture;
                        agent.TakePrimaryLease(ref lease);
                        agent.MarkSkillApplied(updaterId, binding.LocalImagePath);
                        agent.PendingSkillApply = false;
                    }
                    else
                    {
                        // 异步加载完成回主线程：先提取纹理再转移租约所有权（TakePrimaryLease 会置空 lease），在防重入标记下补调 UpdateSkillIconMaterial
                        Texture asyncTex = lease.Asset.Texture;
                        ApplySkillIconToUpdaterSafe(__instance, asyncTex);
                        agent.TakePrimaryLease(ref lease);
                        agent.MarkSkillApplied(updaterId, binding.LocalImagePath);
                        agent.PendingSkillApply = false;
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("SkillIconUpdaterMaterialPrefix.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });

            finishedSync = true;
            if (syncTex != null)
            {
                __0 = syncTex;
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillIconUpdaterMaterialPrefix), ex);
        }
    }

    /// <summary>
    /// P1-01：SkillIconUpdater.UpdateSkillIconMaterial 落盘 Postfix。
    /// 兜底捕获 SkillProxyRenderer.Initialize 异步装帧完成后的首次落盘时机，补刷未落盘或挂起的自定义技能贴图。
    /// </summary>
    private static void SkillIconUpdaterMaterialPostfix(Component __instance, bool __result)
    {
        try
        {
            if (!__result || __instance == null || _inModSkillIconApply || Instance == null) return;

            Component host = FindSkillHostForUpdater(__instance);
            if (host == null) return;

            var agent = EnsureSkillAgentForHost(host);
            if (agent == null || !agent.HasContext || agent.LastQuery.Target != CardVisualTarget.SkillIcon)
                return;

            if (Instance.TryResolveVisual(agent.LastQuery, out var binding) && binding != null)
            {
                if (!agent.PendingSkillApply && agent.IsSkillAppliedTo(__instance.GetInstanceID(), binding.LocalImagePath))
                {
                    return;
                }
                TryApplySkillVisual(host, agent, agent.Epoch, triggerSyncIfMissing: false);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillIconUpdaterMaterialPostfix), ex);
        }
    }

    private static Component FindSkillHostForUpdater(Component updater)
    {
        if (updater == null) return null;
        // P1-01：全部补齐 includeInactive: true，覆盖 SkillPresentationManager.Initialize/Add 的 SetActive(false) 窗口
        if (_skillControllerType != null)
        {
            var sc = updater.GetComponentInParent(_skillControllerType, includeInactive: true);
            if (sc != null) return sc;
        }
        if (_skillProxyRendererType != null)
        {
            var sp = updater.GetComponentInParent(_skillProxyRendererType, includeInactive: true);
            if (sp != null) return sp;
        }
        var ag = updater.GetComponentInParent<CardVisualOverrideAgent>(includeInactive: true);
        if (ag != null && ag.HostController != null)
        {
            return ag.HostController;
        }

        // 兜底：沿 Transform.parent 手动向上遍历，防止极端失活层级漏检
        Transform cur = updater.transform;
        while (cur != null)
        {
            if (_skillControllerType != null)
            {
                var sc = cur.GetComponent(_skillControllerType);
                if (sc != null) return sc;
            }
            if (_skillProxyRendererType != null)
            {
                var sp = cur.GetComponent(_skillProxyRendererType);
                if (sp != null) return sp;
            }
            var curAg = cur.GetComponent<CardVisualOverrideAgent>();
            if (curAg != null && curAg.HostController != null)
            {
                return curAg.HostController;
            }
            cur = cur.parent;
        }
        return null;
    }

    private static object ResolveLiveCardFromSkillHost(Component skillComp)
    {
        if (skillComp == null) return null;
        try
        {
            if (_skillProxyRendererType != null && _skillProxyRendererType.IsInstanceOfType(skillComp))
            {
                return SafeGetPropertyValue(_skillProxyCardProp, skillComp);
            }
            if (_skillControllerType != null && _skillControllerType.IsInstanceOfType(skillComp))
            {
                return SafeGetPropertyValue(_skillCtrlCardDataProp, skillComp);
            }
        }
        catch
        {
            return null;
        }
        return null;
    }

    private static CardVisualOverrideAgent EnsureSkillAgentForHost(Component host)
    {
        if (host == null) return null;
        var agent = host.GetComponent<CardVisualOverrideAgent>();
        if (agent == null || !agent.HasContext)
        {
            object liveCard = ResolveLiveCardFromSkillHost(host);
            if (liveCard != null)
            {
                agent = GetOrAddAgent(host);
                agent.HostController = host;
                agent.BoundCardObj = liveCard;
                agent.SetContext(BuildQueryFromCard(liveCard, CardVisualTarget.SkillIcon));
            }
        }
        return agent;
    }

    private static void ApplySkillIconToUpdaterSafe(Component updater, Texture tex)
    {
        if (updater == null || tex == null) return;
        var m = _skillUpdaterMethodByType.GetOrAdd(
            updater.GetType(),
            static ut => ut.GetMethod("UpdateSkillIconMaterial", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(Texture) }, null));
        if (m == null) return;

        bool prev = _inModSkillIconApply;
        _inModSkillIconApply = true;
        try
        {
            m.Invoke(updater, new object[] { tex });
        }
        finally
        {
            _inModSkillIconApply = prev;
        }
    }

    private static void SkillUpdateIconPostfix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            VanillaRuntimeHotpathPatches.OptimizeSkillProxyPresentation(__instance);
            var ag = EnsureSkillAgentForHost(__instance);
            ag?.MarkBadgeDirty();

            // P1-01：装帧落地触发 UpdateSkillIcon 后除刷新徽章外，同步执行自定义贴图补刷
            if (!_inModSkillIconApply && Instance != null && ag != null && ag.HasContext && ag.LastQuery.Target == CardVisualTarget.SkillIcon)
            {
                if (Instance.TryResolveVisual(ag.LastQuery, out var binding) && binding != null)
                {
                    var updater = _skillIconUpdaterType != null
                        ? __instance.GetComponentInChildren(_skillIconUpdaterType, true)
                        : null;
                    int updaterId = updater != null ? updater.GetInstanceID() : 0;
                    if (ag.PendingSkillApply || updaterId == 0 || !ag.IsSkillAppliedTo(updaterId, binding.LocalImagePath))
                    {
                        TryApplySkillVisual(__instance, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                }
                else
                {
                    if (ag.HasAppliedCustomSkill)
                    {
                        TryApplySkillVisual(__instance, ag, ag.Epoch, triggerSyncIfMissing: false);
                    }
                    else if (!string.IsNullOrEmpty(ag.LastQuery.InstanceId))
                    {
                        ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(ag.LastQuery.InstanceId, ag.LastQuery.TemplateId);
                    }
                }
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L1711", diagEx); }
    }

    private static void SkillControllerCleanupPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent != null)
            {
                agent.RestoreOriginalSkillTextureIfApplied();
                agent.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillControllerCleanupPrefix), ex);
        }
    }

    private static void SkillControllerSetupPostfix(Component __instance, object __1, Task __result)
    {
        try
        {
            ScheduleSkillVisual(__instance, __1, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillControllerSetupPostfix), ex);
        }
    }

    private static void SkillControllerUpdateCardPostfix(Component __instance, object __0, Task __result)
    {
        try
        {
            ScheduleSkillVisual(__instance, __0, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillControllerUpdateCardPostfix), ex);
        }
    }

    /// <summary>
    /// P3-08（客户端兜底）：拦截 SkillProxyRenderer.Initialize 中空/空白或 "Invalid" ArtKey，
    /// 跳过 Addressables 空键寻址与刷屏错误日志，改用默认占位图标（有 Mod 视觉绑定时由钩子无缝替换）。
    /// </summary>
    private static bool SkillProxyInitializePrefix(Component __instance, object __0, object __1, string __2, bool __3)
    {
        try
        {
            if (__instance == null) return true;
            bool isBlankArtKey = string.IsNullOrWhiteSpace(__2)
                || string.Equals(__2.Trim(), "Invalid", StringComparison.OrdinalIgnoreCase);
            if (!isBlankArtKey) return true;

            if (_skillProxyCardSetter == null
                || _skillProxyTierSetter == null
                || _skillProxyTooltipDataField == null
                || _skillProxyLoadCurrentFrameMethod == null
                || _skillProxyCurrentTierFrameField == null
                || _skillProxyTierParentField == null
                || _skillProxyDefaultTexField == null
                || _skillProxyUpdateIconMethod == null)
            {
                return true;
            }

            _skillProxyCardSetter.Invoke(__instance, new[] { __0 });
            _skillProxyTierSetter.Invoke(__instance, new[] { __1 });
            if (_createCardTooltipDataMethod != null && __0 != null)
            {
                object tooltipData = _createCardTooltipDataMethod.Invoke(null, new[] { __0 });
                _skillProxyTooltipDataField.SetValue(__instance, tooltipData);
            }

            _ = CompleteBlankArtKeySkillProxyInitAsync(__instance, __1, __3);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillProxyInitializePrefix), ex);
            return true;
        }
    }

    private static async Task CompleteBlankArtKeySkillProxyInitAsync(Component proxyComp, object tierObj, bool aboveBoard)
    {
        try
        {
            if (proxyComp == null) return;
            var frameTask = _skillProxyLoadCurrentFrameMethod?.Invoke(proxyComp, new[] { tierObj }) as Task<GameObject>;
            if (frameTask == null) return;

            GameObject frame = await frameTask;
            if (proxyComp == null || frame == null) return;

            _skillProxyCurrentTierFrameField?.SetValue(proxyComp, frame);
            Transform parentTf = _skillProxyTierParentField?.GetValue(proxyComp) as Transform;
            if (parentTf != null)
            {
                frame.transform.SetParent(parentTf);
            }
            frame.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            frame.transform.localScale = Vector3.one;

            Texture defaultTex = _skillProxyDefaultTexField?.GetValue(proxyComp) as Texture;
            _skillProxyUpdateIconMethod?.Invoke(proxyComp, new object[] { defaultTex });

            int newLayer = LayerMask.NameToLayer(aboveBoard ? "AboveBoard" : "Default");
            if (newLayer >= 0)
            {
                SetLayerRecursive(proxyComp.gameObject, newLayer);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CompleteBlankArtKeySkillProxyInitAsync), ex);
        }
    }

    private static void SetLayerRecursive(GameObject root, int newLayer)
    {
        if (root == null) return;
        root.layer = newLayer;
        Transform tf = root.transform;
        for (int i = 0; i < tf.childCount; i++)
        {
            Transform child = tf.GetChild(i);
            if (child != null)
            {
                SetLayerRecursive(child.gameObject, newLayer);
            }
        }
    }

    private static void SkillProxyInitializePostfix(Component __instance, object __0)
    {
        try
        {
            ScheduleSkillVisual(__instance, __0, null);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillProxyInitializePostfix), ex);
        }
    }

    private static void SkillProxyUpdateCardPostfix(Component __instance, object __0, Task __result)
    {
        try
        {
            ScheduleSkillVisual(__instance, __0, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(SkillProxyUpdateCardPostfix), ex);
        }
    }

    private static void ScheduleSkillVisual(Component skillComp, object cardObj, Task pendingTask)
    {
        if (skillComp == null || cardObj == null || Instance == null) return;
        var agent = GetOrAddAgent(skillComp);
        agent.HostController = skillComp;
        agent.BoundCardObj = cardObj;
        var query = BuildQueryFromCard(cardObj, CardVisualTarget.SkillIcon);
        agent.SetContext(query);
        uint epoch = agent.Epoch;

        void ApplyAction() => TryApplySkillVisual(skillComp, agent, epoch, triggerSyncIfMissing: true);

        if (pendingTask != null && !pendingTask.IsCompleted)
        {
            _ = pendingTask.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyAction), TaskScheduler.Default);
        }
        else
        {
            ApplyAction();
        }
    }

    private static void TryApplySkillVisual(Component skillComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (skillComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;
            var query = agent.LastQuery;
            if (!Instance.TryResolveVisual(query, out var binding) || binding == null)
            {
                agent.PendingSkillApply = false;
                agent.RestoreOriginalSkillTextureIfApplied();
                if (triggerSyncIfMissing && !string.IsNullOrEmpty(query.InstanceId))
                {
                    ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(query.InstanceId, query.TemplateId);
                }
                return;
            }

            if (_skillIconUpdaterType != null)
            {
                var curUpdater = skillComp.GetComponentInChildren(_skillIconUpdaterType, true);
                if (curUpdater != null && !agent.PendingSkillApply && agent.IsSkillAppliedTo(curUpdater.GetInstanceID(), binding.LocalImagePath))
                {
                    return;
                }
            }

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.Skill3D", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (skillComp == null || agent == null || agent.Epoch != epoch) return;

                    if (_skillIconUpdaterType != null)
                    {
                        var updater = skillComp.GetComponentInChildren(_skillIconUpdaterType, true);
                        if (updater != null)
                        {
                            ApplySkillIconToUpdaterSafe(updater, lease.Asset.Texture);
                            agent.TakePrimaryLease(ref lease);
                            agent.MarkSkillApplied(updater.GetInstanceID(), binding.LocalImagePath);
                            agent.PendingSkillApply = false;
                            return;
                        }
                    }

                    // 区分 SkillProxyRenderer 与 SkillController，确认当前帧对象已就绪再调 UpdateSkillIcon，避免异步装帧前 NRE
                    if (_skillProxyRendererType != null && _skillProxyRendererType.IsInstanceOfType(skillComp))
                    {
                        var tierFrame = _skillProxyCurrentTierFrameField?.GetValue(skillComp) as GameObject;
                        if (tierFrame != null && _skillProxyUpdateIconMethod != null)
                        {
                            bool prev = _inModSkillIconApply;
                            _inModSkillIconApply = true;
                            try
                            {
                                _skillProxyUpdateIconMethod.Invoke(skillComp, new object[] { lease.Asset.Texture });
                            }
                            finally
                            {
                                _inModSkillIconApply = prev;
                            }
                            var frameUpdater = _skillIconUpdaterType != null
                                ? tierFrame.GetComponent(_skillIconUpdaterType)
                                : null;
                            agent.TakePrimaryLease(ref lease);
                            agent.MarkSkillApplied(frameUpdater != null ? frameUpdater.GetInstanceID() : skillComp.GetInstanceID(), binding.LocalImagePath);
                            agent.PendingSkillApply = false;
                            return;
                        }

                        // P1-01：_currentTierFrame 仍在异步加载中，标记待装帧补刷，由 UpdateSkillIconMaterial/UpdateSkillIcon Postfix 或 OnEnable 接力消费
                        agent.PendingSkillApply = true;
                        return;
                    }

                    if (_skillUpdateIconMethod != null && _skillUpdateIconMethod.DeclaringType.IsInstanceOfType(skillComp))
                    {
                        var ctrlFrame = _skillCtrlCurrentFrameField?.GetValue(skillComp) as GameObject;
                        if (ctrlFrame == null)
                        {
                            agent.PendingSkillApply = true;
                            return;
                        }

                        bool prev = _inModSkillIconApply;
                        _inModSkillIconApply = true;
                        try
                        {
                            _skillUpdateIconMethod.Invoke(skillComp, new object[] { lease.Asset.Texture });
                        }
                        finally
                        {
                            _inModSkillIconApply = prev;
                        }
                        var frameUpdater = _skillIconUpdaterType != null
                            ? ctrlFrame.GetComponent(_skillIconUpdaterType)
                            : null;
                        agent.TakePrimaryLease(ref lease);
                        agent.MarkSkillApplied(frameUpdater != null ? frameUpdater.GetInstanceID() : skillComp.GetInstanceID(), binding.LocalImagePath);
                        agent.PendingSkillApply = false;
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("TryApplySkillVisual.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplySkillVisual), ex);
        }
    }

    // ── 通路 3 回调：2D UI 预览（P0-26 4 参 SetUp 上下文穿透） ───────────────

    private static void CardPreviewBaseSetUpPrefix(Component __instance, object __0, object __2, out PreviewCardContext __state)
    {
        __state = null;
        try
        {
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)
                || Historical.HistoricalPreviewRegistry.IsMarked(__2))
            {
                return;
            }
            PreviewCardContext ctx = null;
            if (__2 != null && PreviewContextMap.TryGetValue(__2, out var fromInst))
            {
                ctx = fromInst;
            }
            else if (__2 != null)
            {
                var bag = GetCardPropBag(__2.GetType());
                string iid = SafeGetPropertyValue(bag.InstanceId, __2)?.ToString();
                string tplId = SafeGetPropertyValue(bag.TemplateId, __2)?.ToString() ?? ReadTemplateId(__0);
                if (!string.IsNullOrEmpty(iid))
                {
                    if (LocalizationOverlayModule.Instance != null
                        && LocalizationOverlayModule.Instance.TryResolveCardMetadata(iid, null, tplId, out var ov)
                        && !string.IsNullOrWhiteSpace(ov?.CustomCardId))
                    {
                        ctx = new PreviewCardContext(ov.CustomCardId, tplId, ov.ModId);
                    }
                    else if (Instance != null && Instance.TryLookupCustomIdentity(iid, tplId, out string cid, out _))
                    {
                        ctx = new PreviewCardContext(cid, tplId, string.Empty);
                    }
                }
            }

            if (ctx != null)
            {
                __state = ctx;
                _activePreviewSetupContext = ctx;
                if (__instance != null) PreviewContextMap.AddOrUpdate(__instance, ctx);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewBaseSetUpPrefix), ex);
        }
    }

    private static void CardPreviewBaseSetUpPostfix(Component __instance, object __2, PreviewCardContext __state, ref Task __result)
    {
        _activePreviewSetupContext = null;
        try
        {
            if (__instance == null || __state == null) return;
            PreviewContextMap.AddOrUpdate(__instance, __state);
            object clientCard = _previewClientCardField?.GetValue(__instance);
            if (clientCard != null)
            {
                PreviewContextMap.AddOrUpdate(clientCard, __state);
            }

            if (__result != null)
            {
                __result = ContinueApplyPreviewAfterSetUpAsync(__result, __instance, __state);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewBaseSetUpPostfix), ex);
        }
    }

    private static async Task ContinueApplyPreviewAfterSetUpAsync(Task innerTask, Component previewComp, PreviewCardContext ctx)
    {
        if (innerTask != null)
        {
            await innerTask;
        }
        if (previewComp == null || ctx == null) return;
        MainThreadDispatcher.Enqueue(() =>
        {
            if (previewComp == null || Instance == null) return;
            PreviewContextMap.AddOrUpdate(previewComp, ctx);
            object clientCard = _previewClientCardField?.GetValue(previewComp);
            if (clientCard != null) PreviewContextMap.AddOrUpdate(clientCard, ctx);

            var ag = GetOrAddAgent(previewComp);
            ag.HostController = previewComp;
            if (_previewItemType != null && _previewItemType.IsInstanceOfType(previewComp))
            {
                ApplyPreviewSizeOverrideOnItem(previewComp, triggerResize: true);
                ag.SetContext(BuildQueryFromPreview(previewComp, CardVisualTarget.ItemArt));
                TryApplyPreviewItemVisual(previewComp, ag, ag.Epoch, triggerSyncIfMissing: false);
            }
            else if (_previewSkillType != null && _previewSkillType.IsInstanceOfType(previewComp))
            {
                ag.SetContext(BuildQueryFromPreview(previewComp, CardVisualTarget.SkillIcon));
                TryApplyPreviewSkillVisual(previewComp, ag, ag.Epoch, triggerSyncIfMissing: false);
            }
            else if (_previewEncounterType != null && _previewEncounterType.IsInstanceOfType(previewComp))
            {
                ag.SetContext(BuildQueryFromPreview(previewComp, CardVisualTarget.EncounterPortrait));
                TryApplyPreviewEncounterVisual(previewComp, ag, ag.Epoch, triggerSyncIfMissing: false);
            }
        });
    }

    /// <summary>
    /// 历史版本/补丁改尺寸（如 Eagle Sigil 12.0 Medium->Small）的 2D 预览 Tooltip 尺寸与比例对齐：
    /// 仅覆写实例 _clientCard.Size（绝不污染共享模板 _cardData），并校准 CardPreviewItem 宽高比。
    /// </summary>
    private static void CardPreviewBaseCreateTooltipDataPostfix(Component __instance)
    {
        try
        {
            if (__instance == null || Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            if (!TryResolvePreviewSizeOverride(__instance, out BazaarGameShared.Domain.Core.Types.ECardSize overrideSize))
            {
                return;
            }

            if (_previewClientCardField?.GetValue(__instance) is BazaarGameClient.Domain.Models.Cards.Card clientCard
                && clientCard != null
                && clientCard.Size != overrideSize)
            {
                clientCard.Size = overrideSize;
            }

            if (_previewItemType != null && _previewItemType.IsInstanceOfType(__instance))
            {
                ApplyPreviewItemAspectRatio(__instance, overrideSize);
                _previewBaseUpdateOffsetMethod?.Invoke(__instance, null);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewBaseCreateTooltipDataPostfix), ex);
        }
    }

    /// <summary>
    /// 在 CardPreviewItem.Resize() 依 _aspectRatioFitter.aspectRatio 定位前注入覆盖尺寸比例，
    /// 无覆盖时按 _cardData.Size 还原默认比例防止对象池复用串比例。
    /// </summary>
    private static void CardPreviewItemResizePrefix(Component __instance)
    {
        try
        {
            if (__instance == null || Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            ApplyPreviewSizeOverrideOnItem(__instance, triggerResize: false);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewItemResizePrefix), ex);
        }
    }

    private static void ApplyPreviewSizeOverrideOnItem(Component previewComp, bool triggerResize)
    {
        if (previewComp == null) return;
        if (TryResolvePreviewSizeOverride(previewComp, out var overrideSize))
        {
            if (_previewClientCardField?.GetValue(previewComp) is BazaarGameClient.Domain.Models.Cards.Card cc && cc != null)
            {
                cc.Size = overrideSize;
            }
            ApplyPreviewItemAspectRatio(previewComp, overrideSize);
            if (triggerResize)
            {
                _previewItemResizeMethod?.Invoke(previewComp, null);
            }
            return;
        }

        // 无覆盖时若组件来自对象池复用，确保按原版 _cardData.Size 还原默认宽高比
        object cardData = _previewCardDataField?.GetValue(previewComp);
        if (cardData is BazaarGameShared.Domain.Cards.TCardBase tpl)
        {
            ApplyPreviewItemAspectRatio(previewComp, tpl.Size);
        }
    }

    private static bool TryResolvePreviewSizeOverride(
        Component previewComp,
        out BazaarGameShared.Domain.Core.Types.ECardSize parsedSize)
    {
        parsedSize = BazaarGameShared.Domain.Core.Types.ECardSize.Medium;
        if (previewComp == null) return false;

        var query = BuildQueryFromPreview(previewComp, CardVisualTarget.ItemArt);
        string rawSize = null;

        if (LocalizationOverlayModule.Instance != null
            && LocalizationOverlayModule.Instance.TryResolveCardMetadata(query.InstanceId, query.CustomCardId, query.TemplateId, out var ov)
            && !string.IsNullOrWhiteSpace(ov?.SizeOverride))
        {
            rawSize = ov.SizeOverride;
        }
        else if (Instance != null
            && Instance.TryResolveVisual(in query, out var binding)
            && !string.IsNullOrWhiteSpace(binding?.SizeOverride))
        {
            rawSize = binding.SizeOverride;
        }

        if (string.IsNullOrWhiteSpace(rawSize)) return false;
        return Enum.TryParse(rawSize.Trim(), ignoreCase: true, out parsedSize);
    }

    private static void ApplyPreviewItemAspectRatio(Component previewItem, BazaarGameShared.Domain.Core.Types.ECardSize size)
    {
        if (previewItem == null) return;
        AspectRatioFitter fitter = _previewItemAspectFitterField?.GetValue(previewItem) as AspectRatioFitter;
        if (fitter == null && !previewItem.TryGetComponent(out fitter)) return;
        if (fitter == null) return;

        // 巴扎 1/2/3 格标准 2D 卡面宽高比：Small=1:2(0.5), Medium=2:2(1.0), Large=3:2(1.5)
        float targetRatio = size switch
        {
            BazaarGameShared.Domain.Core.Types.ECardSize.Small => 0.5f,
            BazaarGameShared.Domain.Core.Types.ECardSize.Large => 1.5f,
            _ => 1.0f,
        };
        if (Mathf.Abs(fitter.aspectRatio - targetRatio) > 0.005f)
        {
            fitter.aspectRatio = targetRatio;
        }
    }

    private static void CardPreviewItemPrefix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.SetContext(BuildQueryFromPreview(__instance, CardVisualTarget.ItemArt));
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewItemPrefix), ex);
        }
    }

    private static void CardPreviewItemPostfix(Component __instance, Task __result)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            var query = BuildQueryFromPreview(__instance, CardVisualTarget.ItemArt);
            if (!agent.HasContext || !agent.MatchesQuery(in query))
            {
                agent.SetContext(query);
            }
            uint epoch = agent.Epoch;

            void ApplyAction() => TryApplyPreviewItemVisual(__instance, agent, epoch, triggerSyncIfMissing: true);

            if (__result != null && !__result.IsCompleted)
                _ = __result.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyAction), TaskScheduler.Default);
            else
                ApplyAction();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewItemPostfix), ex);
        }
    }

    private static void TryApplyPreviewItemVisual(Component previewComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (previewComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;
            var query = agent.LastQuery;
            if (!Instance.TryResolveVisual(query, out var binding) || binding == null)
            {
                agent.RestorePreviewVisualIfApplied(previewComp);
                if (triggerSyncIfMissing && !string.IsNullOrEmpty(query.InstanceId))
                {
                    ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(query.InstanceId, query.TemplateId);
                }
                return;
            }

            bool flipArt = binding.FlipArtHorizontal;
            if (string.IsNullOrWhiteSpace(binding.LocalImagePath))
            {
                if (!flipArt) return;
                Material mat = _previewItemMaterialField?.GetValue(previewComp) as Material;
                if (mat != null)
                {
                    agent.EnsureOriginalMaterialSnapshot(mat);
                    CardTextureCache.Instance.ApplyHorizontalFlipToUrpMaterial(mat, flipHorizontal: true);
                }
                RawImage rawImg = _previewCardImageField?.GetValue(previewComp) as RawImage;
                if (rawImg != null)
                {
                    agent.EnsureOriginalPreviewRawImage(rawImg);
                    rawImg.uvRect = new Rect(1f, 0f, -1f, 1f);
                }
                return;
            }

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.PreviewItem2D", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (previewComp == null || agent == null || agent.Epoch != epoch) return;

                    Material mat = _previewItemMaterialField?.GetValue(previewComp) as Material;
                    if (mat != null)
                    {
                        agent.EnsureOriginalMaterialSnapshot(mat);
                        if (CardTextureCache.Instance.ApplyTextureToUrpMaterial(mat, lease.Asset.Texture, binding.DisableParallaxPremium, flipArt))
                        {
                            agent.TakePrimaryLease(ref lease);
                            return;
                        }
                    }

                    RawImage rawImg = _previewCardImageField?.GetValue(previewComp) as RawImage;
                    if (rawImg != null)
                    {
                        agent.EnsureOriginalPreviewRawImage(rawImg);
                        rawImg.texture = lease.Asset.Texture;
                        rawImg.uvRect = flipArt ? new Rect(1f, 0f, -1f, 1f) : new Rect(0f, 0f, 1f, 1f);
                        agent.TakePrimaryLease(ref lease);
                    }
                    else
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.PreviewItem2D", binding.LocalImagePath, "no_valid_material_or_rawimage", binding.CustomCardId ?? binding.TemplateId);
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("TryApplyPreviewItemVisual.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyPreviewItemVisual), ex);
        }
    }

    private static void CardPreviewSkillPrefix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.SetContext(BuildQueryFromPreview(__instance, CardVisualTarget.SkillIcon));
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewSkillPrefix), ex);
        }
    }

    private static void CardPreviewSkillPostfix(Component __instance, Task __result)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            if (Historical.HistoricalPreviewRegistry.IsMarked(__instance)) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            var query = BuildQueryFromPreview(__instance, CardVisualTarget.SkillIcon);
            if (!agent.HasContext || !agent.MatchesQuery(in query))
            {
                agent.SetContext(query);
            }
            uint epoch = agent.Epoch;

            void ApplyAction() => TryApplyPreviewSkillVisual(__instance, agent, epoch, triggerSyncIfMissing: true);

            if (__result != null && !__result.IsCompleted)
                _ = __result.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyAction), TaskScheduler.Default);
            else
                ApplyAction();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewSkillPostfix), ex);
        }
    }

    private static void TryApplyPreviewSkillVisual(Component previewComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (previewComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;
            var query = agent.LastQuery;
            if (!Instance.TryResolveVisual(query, out var binding) || binding == null)
            {
                agent.RestorePreviewVisualIfApplied(previewComp);
                if (triggerSyncIfMissing && !string.IsNullOrEmpty(query.InstanceId))
                {
                    ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(query.InstanceId, query.TemplateId);
                }
                return;
            }

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.PreviewSkill2D", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (previewComp == null || agent == null || agent.Epoch != epoch) return;

                    RawImage rawImg = _previewCardImageField?.GetValue(previewComp) as RawImage;
                    if (rawImg != null)
                    {
                        agent.EnsureOriginalPreviewRawImage(rawImg);
                        rawImg.texture = lease.Asset.Texture;
                        agent.TakePrimaryLease(ref lease);
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("TryApplyPreviewSkillVisual.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyPreviewSkillVisual), ex);
        }
    }

    private static void CardPreviewEncounterPrefix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            agent.SetContext(BuildQueryFromPreview(__instance, CardVisualTarget.EncounterPortrait));
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewEncounterPrefix), ex);
        }
    }

    private static void CardPreviewEncounterPostfix(Component __instance, Task __result)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            var agent = GetOrAddAgent(__instance);
            agent.HostController = __instance;
            var query = BuildQueryFromPreview(__instance, CardVisualTarget.EncounterPortrait);
            if (!agent.HasContext || !agent.MatchesQuery(in query))
            {
                agent.SetContext(query);
            }
            uint epoch = agent.Epoch;

            void ApplyAction() => TryApplyPreviewEncounterVisual(__instance, agent, epoch, triggerSyncIfMissing: true);

            if (__result != null && !__result.IsCompleted)
                _ = __result.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyAction), TaskScheduler.Default);
            else
                ApplyAction();
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(CardPreviewEncounterPostfix), ex);
        }
    }

    private static void TryApplyPreviewEncounterVisual(Component previewComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (previewComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;
            var query = agent.LastQuery;
            if (!Instance.TryResolveVisual(query, out var binding) || binding == null)
            {
                agent.RestorePreviewVisualIfApplied(previewComp);
                if (triggerSyncIfMissing && !string.IsNullOrEmpty(query.InstanceId))
                {
                    ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(query.InstanceId, query.TemplateId);
                }
                return;
            }

            CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
            {
                TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                try
                {
                    if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.PreviewEncounter2D", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                        return;
                    }
                    if (previewComp == null || agent == null || agent.Epoch != epoch) return;

                    Image portraitImg = _previewEncounterPortraitField?.GetValue(previewComp) as Image;
                    Sprite sp = CardTextureCache.Instance.GetOrCreateSpriteOnMain(lease);
                    if (portraitImg != null && sp != null)
                    {
                        agent.EnsureOriginalPreviewImage(portraitImg);
                        portraitImg.sprite = sp;
                        portraitImg.enabled = true;
                        agent.TakePrimaryLease(ref lease);
                    }
                    else if (sp == null)
                    {
                        BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.PreviewEncounter2D", binding.LocalImagePath, "sprite_create_failed", binding.CustomCardId ?? binding.TemplateId);
                    }
                }
                catch (Exception ex)
                {
                    LogHookErrorThrottled("TryApplyPreviewEncounterVisual.Callback", ex);
                }
                finally
                {
                    lease?.Dispose();
                }
            });
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyPreviewEncounterVisual), ex);
        }
    }

    // ── 通路 4 回调：遭遇卡与战斗立绘（P0-24 + D4-P1-8 MPB + P0-29 Prefix）──

    private static void EncounterControllerSetupPostfix(Component __instance, object __0, Task __result)
    {
        try
        {
            if (__instance == null || __0 == null || Instance == null) return;
            ScheduleEncounterVisual(__instance, __0, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EncounterControllerSetupPostfix), ex);
        }
    }

    private static readonly string[] KnownHeroNamesForPortrait =
    {
        "Vanessa", "Pygmalien", "Dooley", "Mak", "Stelle", "Jules", "Karnok", "Hero8"
    };

    private static void EncounterControllerSetupHeroPostfix(Component __instance)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            ScheduleHeroPortraitVisual(__instance, null);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EncounterControllerSetupHeroPostfix), ex);
        }
    }

    private static void EncounterControllerSetupEncounterPostfix(Component __instance, Task __result)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            bool isHero = _encounterIsHeroPortraitProp?.GetValue(__instance) is true;
            if (isHero)
            {
                ScheduleHeroPortraitVisual(__instance, __result);
                return;
            }
            object cardObj = _encounterCardDataProp?.GetValue(__instance)
                ?? __instance.GetComponent<CardVisualOverrideAgent>()?.BoundCardObj;
            if (cardObj == null)
            {
                ScheduleHeroPortraitVisual(__instance, __result);
                return;
            }
            string cardTypeStr = cardObj.GetType().GetProperty("Type")?.GetValue(cardObj)?.ToString();
            if (string.Equals(cardTypeStr, "PvpEncounter", StringComparison.OrdinalIgnoreCase))
            {
                ScheduleHeroPortraitVisual(__instance, __result);
            }
            ScheduleEncounterVisual(__instance, cardObj, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EncounterControllerSetupEncounterPostfix), ex);
        }
    }

    /// <summary>
    /// #354 断链 2 根治：原版 SkinAssetDataSO.GenerateEncounterData() 动态创建 EncounterAssetDataSO 时未赋 .name（恒为空串），
    /// 此处按优先级回退读取 portraitTextureReference.name / backgroundTextureReference.name / _currentAnimatedPortraitInstance.name，
    /// 还原真实皮肤资产名（如 Skin_VAN_01a_Portrait / Skin_VAN_08a_Portrait）。
    /// </summary>
    private static string ResolveLoadedHeroSkinAssetName(Component encComp, object dataObj)
    {
        try
        {
            string directName = (dataObj as UnityEngine.Object)?.name;
            if (!string.IsNullOrWhiteSpace(directName))
            {
                return directName.Trim();
            }

            if (dataObj != null)
            {
                FieldInfo portraitField = _encounterDataPortraitTexField;
                if (portraitField == null || !portraitField.DeclaringType.IsInstanceOfType(dataObj))
                {
                    portraitField = AccessTools.Field(dataObj.GetType(), "portraitTextureReference");
                }
                if (portraitField != null)
                {
                    string portraitName = (portraitField.GetValue(dataObj) as UnityEngine.Object)?.name;
                    if (!string.IsNullOrWhiteSpace(portraitName))
                    {
                        return portraitName.Trim();
                    }
                }

                FieldInfo bgField = _encounterDataBgTexField;
                if (bgField == null || !bgField.DeclaringType.IsInstanceOfType(dataObj))
                {
                    bgField = AccessTools.Field(dataObj.GetType(), "backgroundTextureReference");
                }
                if (bgField != null)
                {
                    string bgName = (bgField.GetValue(dataObj) as UnityEngine.Object)?.name;
                    if (!string.IsNullOrWhiteSpace(bgName))
                    {
                        return bgName.Trim();
                    }
                }
            }

            if (encComp != null && _encounterAnimatedPortraitField != null)
            {
                string animName = (_encounterAnimatedPortraitField.GetValue(encComp) as UnityEngine.Object)?.name;
                if (!string.IsNullOrWhiteSpace(animName))
                {
                    return animName.Trim();
                }
            }
        }
        catch { }
        return string.Empty;
    }

    private static string ResolveHeroNameForEncounterController(Component encComp)
    {
        if (encComp == null) return null;
        try
        {
            object dataObj = _encounterCurrentDataObjProp?.GetValue(encComp);
            string resolvedSkinAssetName = ResolveLoadedHeroSkinAssetName(encComp, dataObj);
            if (!string.IsNullOrEmpty(resolvedSkinAssetName))
            {
                string matchedBySkinAsset = ClientLifecycleDecisionMath.MatchKnownHeroNameInText(resolvedSkinAssetName);
                if (!string.IsNullOrEmpty(matchedBySkinAsset))
                    return matchedBySkinAsset;
            }

            string assetName = (dataObj as UnityEngine.Object)?.name ?? dataObj?.ToString() ?? string.Empty;
            string matchedByAsset = ClientLifecycleDecisionMath.MatchKnownHeroNameInText(assetName);
            if (!string.IsNullOrEmpty(matchedByAsset))
                return matchedByAsset;

            string goName = encComp.gameObject != null ? encComp.gameObject.name : string.Empty;
            string matchedByGo = ClientLifecycleDecisionMath.MatchKnownHeroNameInText(goName);
            if (!string.IsNullOrEmpty(matchedByGo))
                return matchedByGo;

            bool isHero = IsEncounterPlayerHeroPortrait(encComp);
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data", "Data");
            if (dataType != null)
            {
                if (isHero)
                {
                    object runObj = AccessTools.Property(dataType, "Run")?.GetValue(null)
                        ?? AccessTools.Field(dataType, "Run")?.GetValue(null);
                    object playerObj = runObj != null
                        ? (AccessTools.Property(runObj.GetType(), "Player")?.GetValue(runObj)
                           ?? AccessTools.Field(runObj.GetType(), "Player")?.GetValue(runObj))
                        : null;
                    string heroStr = playerObj != null
                        ? (AccessTools.Property(playerObj.GetType(), "Hero")?.GetValue(playerObj)?.ToString()
                           ?? AccessTools.Field(playerObj.GetType(), "Hero")?.GetValue(playerObj)?.ToString())
                        : null;
                    if (!string.IsNullOrEmpty(heroStr))
                    {
                        foreach (string h in KnownHeroNamesForPortrait)
                            if (heroStr.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) return h;
                    }
                }
                else
                {
                    object oppObj = AccessTools.Property(dataType, "SimPvpOpponent")?.GetValue(null)
                        ?? AccessTools.Field(dataType, "SimPvpOpponent")?.GetValue(null);
                    string heroStr = oppObj != null
                        ? (AccessTools.Property(oppObj.GetType(), "Hero")?.GetValue(oppObj)?.ToString()
                           ?? AccessTools.Field(oppObj.GetType(), "Hero")?.GetValue(oppObj)?.ToString())
                        : null;
                    if (!string.IsNullOrEmpty(heroStr))
                    {
                        foreach (string h in KnownHeroNamesForPortrait)
                            if (heroStr.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) return h;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    internal static bool IsDefaultHeroSkinAssetName(string assetName)
        => ClientLifecycleDecisionMath.IsDefaultHeroSkinAssetName(assetName);

    internal static bool MatchesHeroPortraitTargetSkin(string targetSkinId, string loadedAssetName, string loadedSkinId = null, bool? explicitIsDefault = null)
    {
        if (string.IsNullOrWhiteSpace(targetSkinId)) return true;
        string target = targetSkinId.Trim();
        if (target == "*") return true;
        if (string.Equals(target, "default", StringComparison.OrdinalIgnoreCase))
        {
            return explicitIsDefault ?? IsDefaultHeroSkinAssetName(loadedAssetName);
        }
        string normTarget = target.Replace("-", string.Empty);
        if (!string.IsNullOrWhiteSpace(loadedSkinId))
        {
            string normLoadedId = loadedSkinId.Trim().Replace("-", string.Empty);
            if (string.Equals(normLoadedId, normTarget, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (!string.IsNullOrWhiteSpace(loadedAssetName))
        {
            if (string.Equals(loadedAssetName.Trim(), target, StringComparison.OrdinalIgnoreCase)
                || loadedAssetName.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
    }

    private static bool? TryCheckIfLoadedSkinIsDefault(
        object dataObj,
        string heroName,
        Component encComp = null,
        bool isPlayerHeroPortrait = false,
        string resolvedSkinAssetName = null)
    {
        if (string.IsNullOrWhiteSpace(heroName)) return null;
        try
        {
            string curAssetName = !string.IsNullOrWhiteSpace(resolvedSkinAssetName)
                ? resolvedSkinAssetName.Trim()
                : ResolveLoadedHeroSkinAssetName(encComp, dataObj);

            var servicesType = GameInspector.FindTypeSafe("TheBazaar.AppFramework.Services", "Services");
            var cmType = GameInspector.FindTypeSafe("TheBazaar.CollectionManager", "CollectionManager");
            var eHeroType = GameInspector.FindTypeSafe("BazaarGameShared.Domain.Core.Types.EHero", "EHero");
            object cm = null;
            object heroEnum = null;
            if (servicesType != null && cmType != null && eHeroType != null)
            {
                var getMethod = servicesType.GetMethod("Get", Type.EmptyTypes)?.MakeGenericMethod(cmType);
                cm = getMethod?.Invoke(null, null);
                if (cm != null)
                {
                    heroEnum = Enum.Parse(eHeroType, heroName, ignoreCase: true);
                    object defaultSkin = AccessTools.Method(cmType, "GetDefaultHeroSkin", new[] { eHeroType })?.Invoke(cm, new[] { heroEnum });
                    if (defaultSkin != null && dataObj != null)
                    {
                        if (ReferenceEquals(defaultSkin, dataObj)) return true;
                        string defName = (defaultSkin as UnityEngine.Object)?.name;
                        string directCurName = (dataObj as UnityEngine.Object)?.name;
                        if (!string.IsNullOrEmpty(defName) && !string.IsNullOrEmpty(directCurName))
                            return string.Equals(defName, directCurName, StringComparison.OrdinalIgnoreCase);
                        if (!string.IsNullOrEmpty(defName) && !string.IsNullOrEmpty(curAssetName))
                        {
                            if (string.Equals(curAssetName, defName, StringComparison.OrdinalIgnoreCase)
                                || (curAssetName.StartsWith(defName, StringComparison.OrdinalIgnoreCase)
                                    && curAssetName.Length > defName.Length
                                    && (curAssetName[defName.Length] == '_' || curAssetName[defName.Length] == '-' || curAssetName[defName.Length] == '(' || curAssetName[defName.Length] == ' ')))
                            {
                                return true;
                            }
                        }
                    }
                }
            }

            // 当 EncounterAssetDataSO.name 为空时，通过真实回退资产名（portraitTextureReference/backgroundTextureReference/animatedPortrait）精准判别默认皮 vs 非默认皮
            if (!string.IsNullOrEmpty(curAssetName)
                && (curAssetName.IndexOf("Skin_", StringComparison.OrdinalIgnoreCase) >= 0
                    || curAssetName.IndexOf("Default", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return ClientLifecycleDecisionMath.IsDefaultHeroSkinAssetName(curAssetName);
            }

            // 仅针对本地玩家头像兜底查询 CollectionManager.GetEquippedHeroSkinSaleItem(hero).IsDefault（绝不用于 PvP 对手头像）
            if (isPlayerHeroPortrait && cm != null && heroEnum != null)
            {
                object saleItem = AccessTools.Method(cmType, "GetEquippedHeroSkinSaleItem", new[] { eHeroType })?.Invoke(cm, new[] { heroEnum });
                if (saleItem != null)
                {
                    object isDefVal = AccessTools.Field(saleItem.GetType(), "IsDefault")?.GetValue(saleItem)
                        ?? AccessTools.Property(saleItem.GetType(), "IsDefault")?.GetValue(saleItem);
                    if (isDefVal is bool isDef)
                    {
                        return isDef;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static void ScheduleHeroPortraitVisual(Component encComp, Task pendingTask)
    {
        if (encComp == null || Instance == null) return;
        if (!Instance.HasAnyVisualBindings)
        {
            var existingAgent = encComp.GetComponent<CardVisualOverrideAgent>();
            if (existingAgent != null && existingAgent.HasContext && existingAgent.LastQuery.Target == CardVisualTarget.HeroPortrait)
            {
                existingAgent.RestoreOriginalEncounterVisuals(encComp);
            }
            return;
        }
        var agent = GetOrAddAgent(encComp);
        agent.HostController = encComp;

        void ApplyHeroAction()
        {
            try
            {
                if (encComp == null || Instance == null) return;
                string heroName = ResolveHeroNameForEncounterController(encComp);
                if (string.IsNullOrEmpty(heroName)) return;

                string customKey = "hero_portrait:" + heroName;
                var query = new CardVisualQuery(null, customKey, null, 0, null, CardVisualTarget.HeroPortrait);
                if (!Instance.TryResolveVisual(query, out var binding) || binding == null || string.IsNullOrEmpty(binding.LocalImagePath))
                {
                    if (agent.HasContext && agent.LastQuery.Target == CardVisualTarget.HeroPortrait)
                    {
                        agent.RestoreOriginalEncounterVisuals(encComp);
                    }
                    return;
                }

                if (!string.IsNullOrWhiteSpace(binding.HeroPortraitTargetSkinId))
                {
                    object dataObj = _encounterCurrentDataObjProp?.GetValue(encComp);
                    string assetName = ResolveLoadedHeroSkinAssetName(encComp, dataObj);
                    string loadedSkinId = null;
                    if (dataObj != null)
                    {
                        try
                        {
                            loadedSkinId = AccessTools.Property(dataObj.GetType(), "Id")?.GetValue(dataObj)?.ToString()
                                ?? AccessTools.Field(dataObj.GetType(), "id")?.GetValue(dataObj)?.ToString();
                        }
                        catch { }
                    }
                    bool isPlayerHero = IsEncounterPlayerHeroPortrait(encComp);
                    bool? explicitDefault = TryCheckIfLoadedSkinIsDefault(dataObj, heroName, encComp, isPlayerHero, assetName);
                    if (!MatchesHeroPortraitTargetSkin(binding.HeroPortraitTargetSkinId, assetName, loadedSkinId, explicitDefault))
                    {
                        agent.RestoreOriginalEncounterVisuals(encComp);
                        return;
                    }
                }

                if (!agent.HasContext || !agent.MatchesQuery(in query))
                    agent.SetContext(query);
                uint epoch = agent.Epoch;

                CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
                {
                    TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                    try
                    {
                        if (lease == null || lease.Asset == null || lease.Asset.Texture == null) return;
                        if (encComp == null || agent == null || agent.Epoch != epoch) return;

                        SpriteRenderer sr = _encounterPortraitRendererField?.GetValue(encComp) as SpriteRenderer;
                        Sprite sp = CardTextureCache.Instance.GetOrCreateSpriteOnMain(lease);
                        if (sr == null || sp == null) return;

                        GameObject animGo = _encounterAnimatedPortraitField?.GetValue(encComp) as GameObject;
                        agent.EnsureOriginalEncounterPortraitSnapshot(sr, animGo);

                        sr.sprite = sp;
                        agent.FitEncounterPortraitScale(encComp, sr, sp);

                        float userScale = Mathf.Clamp(binding.HeroPortraitScale <= 0f ? 1f : binding.HeroPortraitScale, 0.3f, 3.0f);
                        if (Mathf.Abs(userScale - 1.0f) > 0.001f)
                        {
                            Vector3 sc = sr.transform.localScale;
                            sr.transform.localScale = new Vector3(sc.x * userScale, sc.y * userScale, sc.z);
                        }
                        Vector3 basePos = agent.GetHeroPortraitBaseLocalPos(sr);
                        if (Mathf.Abs(binding.HeroPortraitOffsetX) > 0.001f || Mathf.Abs(binding.HeroPortraitOffsetY) > 0.001f)
                        {
                            sr.transform.localPosition = new Vector3(
                                basePos.x + binding.HeroPortraitOffsetX * 0.01f,
                                basePos.y + binding.HeroPortraitOffsetY * 0.01f,
                                basePos.z);
                        }
                        else
                        {
                            sr.transform.localPosition = basePos;
                        }

                        if (!sr.gameObject.activeSelf) sr.gameObject.SetActive(true);
                        sr.enabled = true;

                        if (binding.HeroPortraitHideAnimatedSpine)
                        {
                            if (animGo != null) animGo.SetActive(false);
                            try { _encounterHideDefaultAnimMethod?.Invoke(encComp, null); } catch { }
                        }

                        agent.TakePrimaryLease(ref lease);
                    }
                    catch (Exception ex)
                    {
                        LogHookErrorThrottled("ScheduleHeroPortraitVisual.Callback", ex);
                    }
                    finally
                    {
                        lease?.Dispose();
                    }
                });
            }
            catch (Exception ex)
            {
                LogHookErrorThrottled("ScheduleHeroPortraitVisual.Apply", ex);
            }
        }

        if (pendingTask != null && !pendingTask.IsCompleted)
            _ = pendingTask.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyHeroAction), TaskScheduler.Default);
        else
            ApplyHeroAction();
    }

    private static void ScheduleEncounterVisual(Component encComp, object cardObj, Task pendingTask)
    {
        var agent = GetOrAddAgent(encComp);
        agent.HostController = encComp;
        agent.BoundCardObj = cardObj;
        var portraitQuery = BuildQueryFromCard(cardObj, CardVisualTarget.EncounterPortrait);
        if (!agent.HasContext || !agent.MatchesQuery(in portraitQuery))
        {
            agent.SetContext(portraitQuery);
        }
        uint epoch = agent.Epoch;

        void ApplyAction() => TryApplyEncounterVisual(encComp, agent, epoch, triggerSyncIfMissing: true);

        if (pendingTask != null && !pendingTask.IsCompleted)
            _ = pendingTask.ContinueWith(_ => MainThreadDispatcher.Enqueue(ApplyAction), TaskScheduler.Default);
        else
            ApplyAction();
    }

    private static void EncounterControllerCleanupPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent != null)
            {
                agent.RestoreOriginalEncounterVisuals(__instance);
                agent.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(EncounterControllerCleanupPrefix), ex);
        }
    }

    private static void TryApplyEncounterVisual(Component encComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (encComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;

            var portraitQuery = agent.LastQuery;
            var bgQuery = new CardVisualQuery(
                portraitQuery.InstanceId,
                portraitQuery.CustomCardId,
                portraitQuery.TemplateId,
                portraitQuery.Tier,
                portraitQuery.Enchantment,
                CardVisualTarget.EncounterBackground);

            bool matchedAny = false;

            if (Instance.TryResolveVisual(portraitQuery, out var pBinding) && pBinding != null)
            {
                matchedAny = true;
                CardTextureCache.Instance.AcquireTextureAsync(pBinding.LocalImagePath, pBinding.ContentSha256, incomingLease =>
                {
                    TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                    try
                    {
                        if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                        {
                            BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.EncounterPortrait", pBinding.LocalImagePath, "texture_lease_null", pBinding.CustomCardId ?? pBinding.TemplateId);
                            return;
                        }
                        if (encComp == null || agent == null || agent.Epoch != epoch) return;

                        SpriteRenderer sr = _encounterPortraitRendererField?.GetValue(encComp) as SpriteRenderer;
                        Sprite sp = CardTextureCache.Instance.GetOrCreateSpriteOnMain(lease);
                        if (sr != null && sp != null)
                        {
                            GameObject animGo = _encounterAnimatedPortraitField?.GetValue(encComp) as GameObject;
                            agent.EnsureOriginalEncounterPortraitSnapshot(sr, animGo);

                            sr.sprite = sp;
                            // 按原版立绘或遭遇框背景边界等比缩放自定义 Sprite，防止 512/768 高清 PNG 按 100 PPU 溢出立绘框
                            agent.FitEncounterPortraitScale(encComp, sr, sp);
                            // P0-24：确保静态立绘节点处于激活态，避免原版 Spine 激活分支曾将 portrait 隐藏导致不可见
                            if (!sr.gameObject.activeSelf) sr.gameObject.SetActive(true);
                            sr.enabled = true;
                            if (animGo != null)
                            {
                                animGo.SetActive(false);
                            }
                            agent.TakePrimaryLease(ref lease);
                            return;
                        }
                        if (sp == null)
                        {
                            BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.EncounterPortrait", pBinding.LocalImagePath, "sprite_create_failed", pBinding.CustomCardId ?? pBinding.TemplateId);
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHookErrorThrottled("TryApplyEncounterVisual.PortraitCallback", ex);
                    }
                    finally
                    {
                        lease?.Dispose();
                    }
                });
            }

            if (Instance.TryResolveVisual(bgQuery, out var bgBinding) && bgBinding != null)
            {
                matchedAny = true;
                CardTextureCache.Instance.AcquireTextureAsync(bgBinding.LocalImagePath, bgBinding.ContentSha256, incomingLease =>
                {
                    TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                    try
                    {
                        if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                        {
                            BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.EncounterBackground", bgBinding.LocalImagePath, "texture_lease_null", bgBinding.CustomCardId ?? bgBinding.TemplateId);
                            return;
                        }
                        if (encComp == null || agent == null || agent.Epoch != epoch) return;

                        // D4-P1-8：优先通过 MaterialPropertyBlock 写 backgroundRenderer，严禁访问 bgMr.material 触发隐式材质克隆显存泄漏！
                        if (_encounterBackgroundRendererField?.GetValue(encComp) is Renderer bgRenderer && bgRenderer != null)
                        {
                            var mpb = agent.GetOrCreateEncounterBgMpb();
                            bgRenderer.GetPropertyBlock(mpb);
                            mpb.SetTexture(BaseMapPropId, lease.Asset.Texture);
                            mpb.SetTexture(MainTexPropId, lease.Asset.Texture);
                            bgRenderer.SetPropertyBlock(mpb);
                            agent.TrackEncounterBgRenderer(bgRenderer);
                            agent.TakeSecondaryLease(ref lease);
                            return;
                        }

                        Material bgMat = _encounterInstancedBgMatField?.GetValue(encComp) as Material;
                        if (bgMat != null)
                        {
                            agent.EnsureOriginalMaterialSnapshot(bgMat);
                            if (bgMat.HasProperty(BaseMapPropId)) bgMat.SetTexture(BaseMapPropId, lease.Asset.Texture);
                            else bgMat.mainTexture = lease.Asset.Texture;
                            agent.TakeSecondaryLease(ref lease);
                            return;
                        }

                        if (_cardFrameUpdateBgMethod != null)
                        {
                            var frameComp = encComp.GetComponentInChildren(_cardFrameUpdateBgMethod.DeclaringType, true);
                            if (frameComp != null)
                            {
                                _cardFrameUpdateBgMethod.Invoke(frameComp, new object[] { lease.Asset.Texture });
                                agent.TakeSecondaryLease(ref lease);
                                return;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogHookErrorThrottled("TryApplyEncounterVisual.BgCallback", ex);
                    }
                    finally
                    {
                        lease?.Dispose();
                    }
                });
            }

            if (!matchedAny)
            {
                agent.RestoreOriginalEncounterVisuals(encComp);
                if (triggerSyncIfMissing && !string.IsNullOrEmpty(portraitQuery.InstanceId))
                {
                    ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(portraitQuery.InstanceId, portraitQuery.TemplateId);
                }
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyEncounterVisual), ex);
        }
    }

    // ── 通路 4b 回调：奇遇步骤球（RewardController / ECardType.EncounterStep，Bug 8 根治）──

    private static void RewardControllerSetupPostfix(Component __instance, object __1, Task __result)
    {
        try
        {
            if (__instance == null || Instance == null) return;
            object cardObj = __1
                ?? (_getRewardCardData != null ? _getRewardCardData(__instance) : _rewardCardDataProp?.GetValue(__instance));
            if (cardObj == null) return;
            ScheduleRewardVisual(__instance, cardObj, __result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RewardControllerSetupPostfix), ex);
        }
    }

    private static void RewardControllerCleanupPrefix(Component __instance)
    {
        try
        {
            if (__instance == null) return;
            var agent = __instance.GetComponent<CardVisualOverrideAgent>();
            if (agent != null)
            {
                RestoreOriginalRewardVisual(__instance, agent);
                agent.ClearContext();
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RewardControllerCleanupPrefix), ex);
        }
    }

    private static void ScheduleRewardVisual(Component rewardComp, object cardObj, Task pendingTask)
    {
        var agent = GetOrAddAgent(rewardComp);
        agent.HostController = rewardComp;
        agent.BoundCardObj = cardObj;
        var rewardQuery = BuildQueryFromCard(cardObj, CardVisualTarget.EncounterPortrait);
        if (!agent.HasContext || !agent.MatchesQuery(in rewardQuery))
        {
            agent.SetContext(rewardQuery);
        }
        uint epoch = agent.Epoch;

        // 同步立即探测一次：即使原生 Addressables 纹理尚未加载完毕，也能立刻触发 NotifyUnboundInstanceSeen 补拉步骤卡文案与贴图绑定
        TryApplyRewardVisual(rewardComp, agent, epoch, triggerSyncIfMissing: true);

        // 原生 RewardController.Setup 为 async Task，会在加载完原版 artKey 后覆写 _MainTex；
        // 任务完成后回到主线程再补刷一次，确保自定义步骤卡图不被原版纹理覆盖
        if (pendingTask != null && !pendingTask.IsCompleted)
        {
            _ = pendingTask.ContinueWith(
                _ => MainThreadDispatcher.Enqueue(() => TryApplyRewardVisual(rewardComp, agent, epoch, triggerSyncIfMissing: true)),
                TaskScheduler.Default);
        }
    }

    private static void RestoreOriginalRewardVisual(Component rewardComp, CardVisualOverrideAgent agent)
    {
        Material mat = rewardComp != null ? _rewardInstancedMaterialField?.GetValue(rewardComp) as Material : null;
        agent?.RestoreOriginalMaterialIfApplied(mat);
    }

    private static void TryApplyRewardVisual(Component rewardComp, CardVisualOverrideAgent agent, uint epoch, bool triggerSyncIfMissing)
    {
        try
        {
            if (rewardComp == null || agent == null || agent.Epoch != epoch || Instance == null) return;

            var rewardQuery = agent.LastQuery;
            if (Instance.TryResolveVisual(in rewardQuery, out var binding)
                && binding != null
                && !string.IsNullOrEmpty(binding.LocalImagePath))
            {
                CardTextureCache.Instance.AcquireTextureAsync(binding.LocalImagePath, binding.ContentSha256, incomingLease =>
                {
                    TextureLease<CardTextureCache.CacheEntry> lease = incomingLease;
                    try
                    {
                        if (lease == null || lease.Asset == null || lease.Asset.Texture == null)
                        {
                            BareClientAuditRuntime.NotifyCardArtLoadFailure("CustomContentVisualModule.RewardStep", binding.LocalImagePath, "texture_lease_null", binding.CustomCardId ?? binding.TemplateId);
                            return;
                        }
                        if (rewardComp == null || agent == null || agent.Epoch != epoch) return;

                        Material mat = _rewardInstancedMaterialField?.GetValue(rewardComp) as Material;
                        if (mat == null && _rewardIconRendererField?.GetValue(rewardComp) is Renderer iconRenderer && iconRenderer != null)
                        {
                            mat = iconRenderer.material;
                            if (mat != null)
                            {
                                _rewardInstancedMaterialField?.SetValue(rewardComp, mat);
                            }
                        }
                        if (mat == null) return;

                        agent.EnsureOriginalMaterialSnapshot(mat);
                        if (mat.HasProperty(MainTexPropId)) mat.SetTexture(MainTexPropId, lease.Asset.Texture);
                        if (mat.HasProperty(BaseMapPropId)) mat.SetTexture(BaseMapPropId, lease.Asset.Texture);
                        else mat.mainTexture = lease.Asset.Texture;

                        agent.MarkApplied(mat.GetInstanceID(), binding.LocalImagePath);
                        agent.TakePrimaryLease(ref lease);
                    }
                    catch (Exception ex)
                    {
                        LogHookErrorThrottled("TryApplyRewardVisual.Callback", ex);
                    }
                    finally
                    {
                        lease?.Dispose();
                    }
                });
                return;
            }

            RestoreOriginalRewardVisual(rewardComp, agent);
            if (triggerSyncIfMissing && !string.IsNullOrEmpty(rewardQuery.InstanceId))
            {
                ModContentSyncClient.Instance?.NotifyUnboundInstanceSeen(rewardQuery.InstanceId, rewardQuery.TemplateId);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(TryApplyRewardVisual), ex);
        }
    }

    // ── 辅助工具与防异步竞态代理组件 ─────────────────────────────────────────

    private static void LogHookErrorThrottled(string hookName, Exception ex)
    {
        int cnt = Interlocked.Increment(ref _hookErrorCount);
        if (cnt <= 5 || cnt % 50 == 0)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"[CustomVisual] {hookName} 已安全拦截异常 (count={cnt}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Func<object, object> CompilePropertyGetter(PropertyInfo prop)
    {
        if (prop == null || !prop.CanRead || prop.DeclaringType == null) return null;
        try
        {
            var objParam = Expression.Parameter(typeof(object), "o");
            var propExpr = Expression.Property(Expression.Convert(objParam, prop.DeclaringType), prop);
            var boxed = Expression.Convert(propExpr, typeof(object));
            return Expression.Lambda<Func<object, object>>(boxed, objParam).Compile();
        }
        catch
        {
            return o => SafeGetPropertyValue(prop, o);
        }
    }

    private static Func<object, T> CompileFieldGetter<T>(FieldInfo field)
    {
        if (field == null || field.DeclaringType == null) return null;
        try
        {
            var objParam = Expression.Parameter(typeof(object), "o");
            var fieldExpr = Expression.Field(Expression.Convert(objParam, field.DeclaringType), field);
            Expression body = typeof(T).IsAssignableFrom(field.FieldType)
                ? (field.FieldType == typeof(T) ? (Expression)fieldExpr : Expression.Convert(fieldExpr, typeof(T)))
                : Expression.TypeAs(Expression.Convert(fieldExpr, typeof(object)), typeof(T));
            return Expression.Lambda<Func<object, T>>(body, objParam).Compile();
        }
        catch
        {
            return o => field.GetValue(o) is T v ? v : default;
        }
    }

    private static CardPropBag GetCardPropBag(Type runtimeType)
    {
        return _cardPropsByType.GetOrAdd(runtimeType, static t =>
        {
            var instP = t.GetProperty("InstanceId", BindingFlags.Public | BindingFlags.Instance);
            var tplP = t.GetProperty("TemplateId", BindingFlags.Public | BindingFlags.Instance);
            var tierP = t.GetProperty("Tier", BindingFlags.Public | BindingFlags.Instance);
            var enchP = t.GetProperty("Enchantment", BindingFlags.Public | BindingFlags.Instance);
            var idP = t.GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
            var ownerP = t.GetProperty("Owner", BindingFlags.Public | BindingFlags.Instance);
            var sizeP = t.GetProperty("Size", BindingFlags.Public | BindingFlags.Instance);
            return new CardPropBag
            {
                InstanceId = instP,
                TemplateId = tplP,
                Tier = tierP,
                Enchantment = enchP,
                Id = idP,
                Owner = ownerP,
                Size = sizeP,
                GetInstanceId = CompilePropertyGetter(instP),
                GetTemplateId = CompilePropertyGetter(tplP),
                GetTier = CompilePropertyGetter(tierP),
                GetEnchantment = CompilePropertyGetter(enchP),
                GetId = CompilePropertyGetter(idP),
                GetOwner = CompilePropertyGetter(ownerP),
                GetSize = CompilePropertyGetter(sizeP),
            };
        });
    }

    private static object SafeGetPropertyValue(PropertyInfo prop, object instance)
    {
        if (prop == null || instance == null) return null;
        if (prop.DeclaringType != null && !prop.DeclaringType.IsInstanceOfType(instance)) return null;
        try
        {
            return prop.GetValue(instance);
        }
        catch
        {
            return null;
        }
    }

    private static CardVisualOverrideAgent GetOrAddAgent(Component host)
    {
        var existing = host.GetComponent<CardVisualOverrideAgent>();
        if (existing != null)
        {
            existing.ClassifyHostType(host);
            return existing;
        }
        var agent = host.gameObject.AddComponent<CardVisualOverrideAgent>();
        agent.ClassifyHostType(host);
        return agent;
    }

    private static CardVisualQuery BuildQueryFromCard(object cardObj, CardVisualTarget target)
    {
        if (cardObj == null) return new CardVisualQuery(null, null, string.Empty, 0, null, target);

        CardPropBag bag = GetCardPropBag(cardObj.GetType());
        string iid = (bag.GetInstanceId != null ? bag.GetInstanceId(cardObj) : SafeGetPropertyValue(bag.InstanceId, cardObj))?.ToString();
        string customId = TryGetPreviewCustomCardId(cardObj);
        string tplId = (bag.GetTemplateId != null ? bag.GetTemplateId(cardObj) : SafeGetPropertyValue(bag.TemplateId, cardObj))?.ToString()
            ?? ReadTemplateId(cardObj);
        int tier = 0;
        try
        {
            object tv = bag.GetTier != null ? bag.GetTier(cardObj) : SafeGetPropertyValue(bag.Tier, cardObj);
            if (tv != null) tier = Convert.ToInt32(tv);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L2501", diagEx); }
        string ench = (bag.GetEnchantment != null ? bag.GetEnchantment(cardObj) : SafeGetPropertyValue(bag.Enchantment, cardObj))?.ToString();

        return new CardVisualQuery(iid, customId, tplId, tier, ench, target);
    }

    private static CardVisualQuery BuildQueryFromPreview(Component previewComp, CardVisualTarget target)
    {
        string customId = TryGetPreviewCustomCardId(previewComp);
        object clientCard = _previewClientCardField?.GetValue(previewComp);
        if (clientCard != null)
        {
            var q = BuildQueryFromCard(clientCard, target);
            if (string.IsNullOrEmpty(q.CustomCardId) && !string.IsNullOrEmpty(customId))
            {
                return new CardVisualQuery(q.InstanceId, customId, q.TemplateId, q.Tier, q.Enchantment, q.Target);
            }
            return q;
        }

        object cardData = _previewCardDataField?.GetValue(previewComp);
        return new CardVisualQuery(null, customId, ReadTemplateId(cardData), 0, null, target);
    }

    private static string ReadTemplateId(object obj)
    {
        if (obj == null) return string.Empty;
        try
        {
            CardPropBag bag = GetCardPropBag(obj.GetType());
            return SafeGetPropertyValue(bag.Id, obj)?.ToString()
                ?? SafeGetPropertyValue(bag.TemplateId, obj)?.ToString()
                ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    internal sealed class CardVisualOverrideAgent : MonoBehaviour
    {
        private uint _epoch;
        private readonly TextureLeaseSlot<CardTextureCache.CacheEntry> _primarySlot = new();
        private readonly TextureLeaseSlot<CardTextureCache.CacheEntry> _secondarySlot = new();
        private int _lastAppliedMaterialId;
        private string _lastAppliedImagePath;
        private bool _lastAppliedFlipHorizontal;
        private CardTextureCache.MaterialTextureSnapshot _originalMatSnapshot;
        private bool _inTypedSetupSyncEntry;
        private Task _pendingTypedSetupTask;
        private readonly CardMechanismBadgeView _badgeView = new();
        private bool _hostClassified;
        private CardCounterDisplayInfo[] _cachedCounterDisplays;
        private CardBadgeLateUpdateDriver _badgeDriver;

        // 管线 2（技能）快照与落盘追踪
        private Component _skillUpdaterRef;
        private Texture _originalSkillTex;
        private bool _hasOriginalSkillTex;
        private int _lastAppliedSkillUpdaterId;
        private string _lastAppliedSkillImagePath;
        private bool _hasAppliedCustomSkillTex;

        // 管线 3（2D 预览）快照
        private RawImage _previewRawImageRef;
        private Texture _originalPreviewRawTex;
        private Rect _originalPreviewRawUvRect = new Rect(0f, 0f, 1f, 1f);
        private bool _hasOriginalPreviewRawTex;
        private Image _previewImageRef;
        private Sprite _originalPreviewSprite;
        private bool _hasOriginalPreviewSprite;

        // 管线 4（遭遇前景 + 背景 MPB）快照
        private SpriteRenderer _encPortraitSr;
        private Sprite _origEncSprite;
        private Vector3 _origEncLocalScale = Vector3.one;
        private Vector3 _origEncLocalPos = Vector3.zero;
        private bool _origEncGoActive;
        private bool _origEncSrEnabled;
        private GameObject _origEncAnimGo;
        private bool _origEncAnimActive;
        private bool _hasOrigEncPortrait;
        private Renderer _encBgRenderer;
        private MaterialPropertyBlock _encBgMpb;

        public uint Epoch => _epoch;
        public bool HasContext { get; private set; }
        public CardVisualQuery LastQuery { get; private set; }
        public Component HostController { get; set; }
        public object BoundCardObj { get; set; }
        public bool IsRecapPooledHost { get; private set; }
        public bool IsPreviewPooledHost { get; private set; }
        public bool PendingSkillApply { get; set; }
        public bool HasAppliedCustomSkill => _hasAppliedCustomSkillTex;

        public bool IsTypedSetupInFlight =>
            _inTypedSetupSyncEntry || (_pendingTypedSetupTask != null && !_pendingTypedSetupTask.IsCompleted);

        public void ClassifyHostType(Component host)
        {
            if (_hostClassified || host == null) return;
            _hostClassified = true;
            if (_previewBaseType != null && _previewBaseType.IsInstanceOfType(host))
            {
                IsPreviewPooledHost = true;
            }
            if (_recapItemVisualControllerType != null
                && (_recapItemVisualControllerType.IsInstanceOfType(host)
                    || host.GetComponentInParent(_recapItemVisualControllerType, includeInactive: true) != null))
            {
                IsRecapPooledHost = true;
            }
        }

        public void MarkBadgeDirty()
        {
            _badgeView.MarkDirty();
            RefreshBadgeDriver();
        }

        internal bool HasCachedBadges => _cachedCounterDisplays != null && _cachedCounterDisplays.Length > 0;

        internal bool NeedsBadgeTick(float now) => _badgeView.NeedsLateUpdateTick(now);

        internal void RefreshBadgeDriver()
        {
            CardCounterDisplayInfo[] displays = null;
            if (HasContext && !IsPreviewPooledHost)
            {
                var l10n = LocalizationOverlayModule.Instance;
                if (l10n != null
                    && l10n.HasAnyCounterDisplays
                    && l10n.TryResolveCardMetadata(LastQuery.InstanceId, LastQuery.CustomCardId, LastQuery.TemplateId, out var ov)
                    && ov?.CounterDisplays != null
                    && ov.CounterDisplays.Length > 0)
                {
                    displays = ov.CounterDisplays;
                }
            }

            _cachedCounterDisplays = displays;
            if (displays != null)
            {
                if (_badgeDriver == null)
                {
                    _badgeDriver = gameObject.GetComponent<CardBadgeLateUpdateDriver>()
                        ?? gameObject.AddComponent<CardBadgeLateUpdateDriver>();
                }
                _badgeDriver.Agent = this;
                if (!_badgeDriver.enabled) _badgeDriver.enabled = true;
            }
            else
            {
                _badgeView.HideAndClear();
                if (_badgeDriver != null && _badgeDriver.enabled)
                {
                    _badgeDriver.enabled = false;
                }
            }
        }

        internal void TickBadgesFromDriver()
        {
            if (!HasContext || HostController == null || IsPreviewPooledHost || _cachedCounterDisplays == null || _cachedCounterDisplays.Length == 0)
            {
                _badgeView.HideAndClear();
                if (_badgeDriver != null) _badgeDriver.enabled = false;
                return;
            }

            if (LastQuery.Target == CardVisualTarget.ItemArt
                && _itemVisualsControllerType != null && _itemVisualsControllerType.IsInstanceOfType(HostController))
            {
                object liveCard = ResolveLiveCardFromVisuals(HostController) ?? BoundCardObj;
                if (liveCard == null || (!ReferenceEquals(liveCard, BoundCardObj) && !LiveCardMatchesAgent(HostController, this)))
                {
                    _badgeView.HideAndClear();
                    return;
                }

                bool backVisible = _getItemBackVisible != null
                    ? _getItemBackVisible(HostController)
                    : (_itemBackVisibleField?.GetValue(HostController) is bool bv && bv);
                Renderer artR = _getItemArtRenderer != null
                    ? _getItemArtRenderer(HostController)
                    : (_itemArtRendererField?.GetValue(HostController) as Renderer);
                Transform frameAnchor = _getItemFrameAnchor != null
                    ? _getItemFrameAnchor(HostController)
                    : (_itemFrameAnchorField?.GetValue(HostController) as Transform);
                object itemCtrlObj = _getItemController != null
                    ? _getItemController(HostController)
                    : _itemControllerField?.GetValue(HostController);

                _badgeView.Sync(HostController, itemCtrlObj, artR, frameAnchor, backVisible, liveCard, _cachedCounterDisplays);
            }
            else if (LastQuery.Target == CardVisualTarget.SkillIcon || LastQuery.Target == CardVisualTarget.EncounterPortrait)
            {
                object liveCard = BoundCardObj;
                if (liveCard == null && _encounterControllerType != null && _encounterControllerType.IsInstanceOfType(HostController))
                {
                    liveCard = _getEncounterCardData != null
                        ? _getEncounterCardData(HostController)
                        : _encounterCardDataProp?.GetValue(HostController);
                }
                if (liveCard == null)
                {
                    _badgeView.HideAndClear();
                    return;
                }

                Renderer boundsR = LastQuery.Target == CardVisualTarget.EncounterPortrait
                    ? (_getEncounterPortraitRenderer != null
                        ? _getEncounterPortraitRenderer(HostController)
                        : _encounterPortraitRendererField?.GetValue(HostController) as Renderer)
                    : null;
                _badgeView.SyncForAnyHost(HostController, boundsR, null, liveCard, _cachedCounterDisplays);
            }
            else
            {
                _badgeView.HideAndClear();
                if (_badgeDriver != null) _badgeDriver.enabled = false;
            }
        }

        public void BeginTypedSetup(in CardVisualQuery query)
        {
            _inTypedSetupSyncEntry = true;
            _pendingTypedSetupTask = null;
            SetContext(query);
        }

        public void FinishTypedSetupEntry(Task pendingTask)
        {
            _inTypedSetupSyncEntry = false;
            _pendingTypedSetupTask = (pendingTask != null && !pendingTask.IsCompleted) ? pendingTask : null;
        }

        public bool MatchesQuery(in CardVisualQuery q)
        {
            return HasContext
                && LastQuery.Target == q.Target
                && string.Equals(LastQuery.InstanceId, q.InstanceId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(LastQuery.CustomCardId, q.CustomCardId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(LastQuery.TemplateId, q.TemplateId, StringComparison.OrdinalIgnoreCase);
        }

        public bool IsAlreadyAppliedTo(int materialInstanceId, string imagePath, bool flipHorizontal = false)
        {
            return materialInstanceId != 0
                && _lastAppliedMaterialId == materialInstanceId
                && _lastAppliedFlipHorizontal == flipHorizontal
                && string.Equals(_lastAppliedImagePath, imagePath, StringComparison.OrdinalIgnoreCase);
        }

        public void MarkApplied(int materialInstanceId, string imagePath, bool flipHorizontal = false)
        {
            _lastAppliedMaterialId = materialInstanceId;
            _lastAppliedImagePath = imagePath;
            _lastAppliedFlipHorizontal = flipHorizontal;
        }

        public void EnsureOriginalMaterialSnapshot(Material currentMat)
        {
            if (currentMat == null) return;
            int id = currentMat.GetInstanceID();
            if (_originalMatSnapshot != null && _originalMatSnapshot.MaterialInstanceId == id) return;
            _originalMatSnapshot = CardTextureCache.Instance.CaptureOriginalMaterialState(currentMat);
        }

        public void RestoreOriginalMaterialIfApplied(Material currentMat)
        {
            if (currentMat != null && _originalMatSnapshot != null
                && _originalMatSnapshot.MaterialInstanceId == currentMat.GetInstanceID())
            {
                CardTextureCache.Instance.RestoreOriginalMaterialState(currentMat, _originalMatSnapshot);
            }
            _lastAppliedMaterialId = 0;
            _lastAppliedImagePath = null;
            _lastAppliedFlipHorizontal = false;
            ReleaseBoundEntries();
        }

        public void SaveOriginalSkillTexture(Component updater, Texture origTex)
        {
            if (updater == null) return;
            _skillUpdaterRef = updater;
            _originalSkillTex = origTex;
            _hasOriginalSkillTex = true;
        }

        public bool IsSkillAppliedTo(int updaterInstanceId, string imagePath)
        {
            return _hasAppliedCustomSkillTex
                && updaterInstanceId != 0
                && _lastAppliedSkillUpdaterId == updaterInstanceId
                && string.Equals(_lastAppliedSkillImagePath, imagePath, StringComparison.OrdinalIgnoreCase);
        }

        public void MarkSkillApplied(int updaterInstanceId, string imagePath)
        {
            _lastAppliedSkillUpdaterId = updaterInstanceId;
            _lastAppliedSkillImagePath = imagePath;
            _hasAppliedCustomSkillTex = true;
        }

        public void InvalidateSkillAppliedMarker()
        {
            _lastAppliedSkillUpdaterId = 0;
            _lastAppliedSkillImagePath = null;
        }

        public void RestoreOriginalSkillTextureIfApplied()
        {
            if (_hasAppliedCustomSkillTex && _hasOriginalSkillTex && _skillUpdaterRef != null && _originalSkillTex != null)
            {
                try { ApplySkillIconToUpdaterSafe(_skillUpdaterRef, _originalSkillTex); } catch { }
            }
            _hasOriginalSkillTex = false;
            _originalSkillTex = null;
            _skillUpdaterRef = null;
            _lastAppliedSkillUpdaterId = 0;
            _lastAppliedSkillImagePath = null;
            _hasAppliedCustomSkillTex = false;
            PendingSkillApply = false;
            ReleaseBoundEntries();
        }

        public void EnsureOriginalPreviewRawImage(RawImage rawImg)
        {
            if (rawImg == null) return;
            if (_hasOriginalPreviewRawTex && ReferenceEquals(_previewRawImageRef, rawImg)) return;
            _previewRawImageRef = rawImg;
            _originalPreviewRawTex = rawImg.texture;
            _originalPreviewRawUvRect = rawImg.uvRect;
            _hasOriginalPreviewRawTex = true;
        }

        public void EnsureOriginalPreviewImage(Image img)
        {
            if (img == null) return;
            if (_hasOriginalPreviewSprite && ReferenceEquals(_previewImageRef, img)) return;
            _previewImageRef = img;
            _originalPreviewSprite = img.sprite;
            _hasOriginalPreviewSprite = true;
        }

        public void RestorePreviewVisualIfApplied(Component previewComp)
        {
            try
            {
                if (previewComp != null && _previewItemMaterialField != null
                    && _previewItemMaterialField.GetValue(previewComp) is Material mat && mat != null)
                {
                    RestoreOriginalMaterialIfApplied(mat);
                }
                if (_hasOriginalPreviewRawTex && _previewRawImageRef != null)
                {
                    _previewRawImageRef.texture = _originalPreviewRawTex;
                    _previewRawImageRef.uvRect = _originalPreviewRawUvRect;
                }
                if (_hasOriginalPreviewSprite && _previewImageRef != null)
                {
                    _previewImageRef.sprite = _originalPreviewSprite;
                }
            }
            catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L2716", diagEx); }
            _hasOriginalPreviewRawTex = false;
            _originalPreviewRawTex = null;
            _previewRawImageRef = null;
            _hasOriginalPreviewSprite = false;
            _originalPreviewSprite = null;
            _previewImageRef = null;
            ReleaseBoundEntries();
        }

        public Vector3 GetHeroPortraitBaseLocalPos(SpriteRenderer sr)
        {
            if (_hasOrigEncPortrait)
            {
                return _origEncSprite == null
                    ? new Vector3(0f, 0f, _origEncLocalPos.z)
                    : _origEncLocalPos;
            }
            return sr != null ? sr.transform.localPosition : Vector3.zero;
        }

        public void EnsureOriginalEncounterPortraitSnapshot(SpriteRenderer sr, GameObject animGo)
        {
            if (sr == null || _hasOrigEncPortrait) return;
            _encPortraitSr = sr;
            _origEncSprite = sr.sprite;
            _origEncLocalScale = sr.transform.localScale;
            _origEncLocalPos = sr.transform.localPosition;
            _origEncGoActive = sr.gameObject.activeSelf;
            _origEncSrEnabled = sr.enabled;
            _origEncAnimGo = animGo;
            _origEncAnimActive = animGo != null && animGo.activeSelf;
            _hasOrigEncPortrait = true;
        }

        private static int _encPortraitScaleLogCount;

        public void FitEncounterPortraitScale(Component encComp, SpriteRenderer sr, Sprite sp)
        {
            if (sr == null || sp == null) return;
            Vector2 spSize = sp.bounds.size;
            if (spSize.x <= 0.001f || spSize.y <= 0.001f) return;

            float targetW = 0f;
            float targetH = 0f;
            string sourceTag = "fallback";

            // 1. 优先复用遭遇背景框渲染器在立绘父节点局部坐标系下的边界（即便原版用 Spine 导致 _origEncSprite 为空仍精确可用）
            if (encComp != null && _encounterBackgroundRendererField?.GetValue(encComp) is Renderer bgR && bgR != null)
            {
                Vector3 bgWorld = bgR.bounds.size;
                if (bgWorld.x > 0.05f && bgWorld.y > 0.05f)
                {
                    Vector3 parentScale = sr.transform.parent != null ? sr.transform.parent.lossyScale : Vector3.one;
                    float bgLocalW = bgWorld.x / Mathf.Max(0.001f, Mathf.Abs(parentScale.x));
                    float bgLocalH = bgWorld.y / Mathf.Max(0.001f, Mathf.Abs(parentScale.y));
                    // 拱门内框留少量边距，保证方图完整居中且不溢出金框
                    targetW = bgLocalW * 0.90f;
                    targetH = bgLocalH * 0.86f;
                    sourceTag = $"bg({bgLocalW:F2}x{bgLocalH:F2})";
                }
            }

            // 2. 若未拿到背景框尺寸但原版存在静态立绘，按原版静态立绘渲染尺寸等比适配
            if ((targetW <= 0.05f || targetH <= 0.05f)
                && _origEncSprite != null
                && _origEncSprite.bounds.size.x > 0.05f
                && _origEncSprite.bounds.size.y > 0.05f)
            {
                targetW = _origEncSprite.bounds.size.x * Mathf.Max(0.01f, Mathf.Abs(_origEncLocalScale.x));
                targetH = _origEncSprite.bounds.size.y * Mathf.Max(0.01f, Mathf.Abs(_origEncLocalScale.y));
                sourceTag = $"origSprite({targetW:F2}x{targetH:F2})";
            }

            // 3. 安全兜底尺寸（世界单位约 2.15）
            if (targetW <= 0.05f || targetH <= 0.05f)
            {
                targetW = 2.15f;
                targetH = 2.15f;
            }

            float uniform = Mathf.Clamp(Mathf.Min(targetW / spSize.x, targetH / spSize.y), 0.05f, 4.0f);
            float sx = _origEncLocalScale.x < 0f ? -uniform : uniform;
            float sy = _origEncLocalScale.y < 0f ? -uniform : uniform;
            sr.transform.localScale = new Vector3(sx, sy, Mathf.Abs(_origEncLocalScale.z) > 0.001f ? _origEncLocalScale.z : 1f);
            // 若原版立绘偏移过大（例如 Spine/异形角色偏移），归中避免裁剪出框
            if (_origEncSprite == null)
            {
                sr.transform.localPosition = new Vector3(0f, 0f, _origEncLocalPos.z);
            }

            int logIdx = Interlocked.Increment(ref _encPortraitScaleLogCount);
            if (logIdx <= 12)
            {
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"[CustomVisual] EncounterPortrait 缩放适配: sp={spSize.x:F2}x{spSize.y:F2} src={sourceTag} target={targetW:F2}x{targetH:F2} -> scale={uniform:F3} (origScale={_origEncLocalScale.x:F2},{_origEncLocalScale.y:F2})");
            }
        }

        public MaterialPropertyBlock GetOrCreateEncounterBgMpb()
        {
            return _encBgMpb ??= new MaterialPropertyBlock();
        }

        public void TrackEncounterBgRenderer(Renderer r)
        {
            _encBgRenderer = r;
        }

        public void RestoreOriginalEncounterVisuals(Component encComp)
        {
            try
            {
                if (_hasOrigEncPortrait && _encPortraitSr != null)
                {
                    _encPortraitSr.sprite = _origEncSprite;
                    _encPortraitSr.transform.localScale = _origEncLocalScale;
                    _encPortraitSr.transform.localPosition = _origEncLocalPos;
                    _encPortraitSr.enabled = _origEncSrEnabled;
                    _encPortraitSr.gameObject.SetActive(_origEncGoActive);
                    if (_origEncAnimGo != null)
                    {
                        _origEncAnimGo.SetActive(_origEncAnimActive);
                    }
                }
                if (_encBgRenderer != null)
                {
                    _encBgRenderer.SetPropertyBlock(null);
                }
                if (encComp != null && _encounterInstancedBgMatField?.GetValue(encComp) is Material bgMat && bgMat != null)
                {
                    RestoreOriginalMaterialIfApplied(bgMat);
                }
            }
            catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L2771", diagEx); }
            _hasOrigEncPortrait = false;
            _encPortraitSr = null;
            _origEncSprite = null;
            _origEncAnimGo = null;
            _encBgRenderer = null;
            ReleaseBoundEntries();
        }

        public void RestoreAllKnownSnapshots()
        {
            if (HostController != null)
            {
                if (_itemVisualsControllerType != null && _itemVisualsControllerType.IsInstanceOfType(HostController))
                {
                    Material mat = _itemMatInstanceField?.GetValue(HostController) as Material;
                    if (mat != null) RestoreOriginalMaterialIfApplied(mat);
                }
                if (IsPreviewPooledHost) RestorePreviewVisualIfApplied(HostController);
                if (_encounterControllerType != null && _encounterControllerType.IsInstanceOfType(HostController))
                {
                    RestoreOriginalEncounterVisuals(HostController);
                }
                if (_rewardControllerType != null && _rewardControllerType.IsInstanceOfType(HostController))
                {
                    RestoreOriginalRewardVisual(HostController, this);
                }
            }
            RestoreOriginalSkillTextureIfApplied();
        }

        public void SetContext(in CardVisualQuery query)
        {
            _epoch++;
            HasContext = true;
            LastQuery = query;
            _lastAppliedMaterialId = 0;
            _lastAppliedImagePath = null;
            _originalMatSnapshot = null;
            _hasOriginalSkillTex = false;
            _lastAppliedSkillUpdaterId = 0;
            _lastAppliedSkillImagePath = null;
            _hasAppliedCustomSkillTex = false;
            PendingSkillApply = false;
            _hasOriginalPreviewRawTex = false;
            _hasOriginalPreviewSprite = false;
            _hasOrigEncPortrait = false;
            _badgeView.HideAndClear();
            ReleaseBoundEntries();
            RefreshBadgeDriver();
        }

        public void ClearContext()
        {
            _epoch++;
            HasContext = false;
            LastQuery = default;
            BoundCardObj = null;
            _cachedCounterDisplays = null;
            _inTypedSetupSyncEntry = false;
            _pendingTypedSetupTask = null;
            _lastAppliedMaterialId = 0;
            _lastAppliedImagePath = null;
            _originalMatSnapshot = null;
            _hasOriginalSkillTex = false;
            _originalSkillTex = null;
            _skillUpdaterRef = null;
            _lastAppliedSkillUpdaterId = 0;
            _lastAppliedSkillImagePath = null;
            _hasAppliedCustomSkillTex = false;
            PendingSkillApply = false;
            _hasOriginalPreviewRawTex = false;
            _originalPreviewRawTex = null;
            _previewRawImageRef = null;
            _hasOriginalPreviewSprite = false;
            _originalPreviewSprite = null;
            _previewImageRef = null;
            _hasOrigEncPortrait = false;
            _encPortraitSr = null;
            _origEncSprite = null;
            _origEncAnimGo = null;
            _encBgRenderer = null;
            _badgeView.HideAndClear();
            if (_badgeDriver != null && _badgeDriver.enabled) _badgeDriver.enabled = false;
            ReleaseBoundEntries();
        }

        public void TakePrimaryLease(ref TextureLease<CardTextureCache.CacheEntry> lease)
        {
            _primarySlot.Take(ref lease);
        }

        public void TakeSecondaryLease(ref TextureLease<CardTextureCache.CacheEntry> lease)
        {
            _secondarySlot.Take(ref lease);
        }

        // 注：LateUpdate 已剥离至仅对含自定义机制徽章卡牌按需挂载的 CardBadgeLateUpdateDriver，
        // 彻底消除所有普通卡牌每帧的 C++->托管 LateUpdate 调度，同时 100% 保留 OnEnable/OnDisable 契约。

        private void OnEnable()
        {
            // P1-01：当技能代理结束 SkillPresentationManager.Add 的 SetActive(false) 窗口恢复激活时，若存在挂起贴图立即补刷
            if (HasContext && LastQuery.Target == CardVisualTarget.SkillIcon && PendingSkillApply && HostController != null)
            {
                TryApplySkillVisual(HostController, this, _epoch, triggerSyncIfMissing: false);
            }
        }

        private void OnDisable()
        {
            // P0-29：仅针对池化 UI 宿主（RecapItemVisualController 与 CardPreviewBase）在 OnDisable 归还租约与隐藏徽章；
            // 绝不在普通棋盘/仓库 CardController 上触发（切 Stash 会临时 SetActive(false)，过早清理会引起白块）！
            if (IsPreviewPooledHost || IsRecapPooledHost)
            {
                RestoreAllKnownSnapshots();
                ClearContext();
            }
        }

        private void OnDestroy()
        {
            if (_badgeDriver != null)
            {
                _badgeDriver.enabled = false;
                _badgeDriver.Agent = null;
            }
            _badgeView.DestroyAll();
            RestoreAllKnownSnapshots();
            ClearContext();
        }

        private void ReleaseBoundEntries()
        {
            _primarySlot.Clear();
            _secondarySlot.Clear();
        }
    }

    /// <summary>
    /// 仅在卡牌实际存在自定义机制徽章（CounterDisplays）时按需挂载并启用的轻量 LateUpdate 驱动器；
    /// 非徽章卡牌（含全部原版卡）不挂载此组件，实现 0 C++->托管每帧调度。
    /// </summary>
    private sealed class CardBadgeLateUpdateDriver : MonoBehaviour
    {
        internal CardVisualOverrideAgent Agent;

        private void LateUpdate()
        {
            try
            {
                var ag = Agent;
                if (ag == null || !ag.HasContext || ag.HostController == null || ag.IsPreviewPooledHost || !ag.HasCachedBadges)
                {
                    enabled = false;
                    return;
                }

                if (!ag.NeedsBadgeTick(Time.unscaledTime))
                {
                    return;
                }

                ag.TickBadgesFromDriver();
            }
            catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CustomContentVisualModule:L2912", diagEx); }
        }
    }

    private sealed class CallbackDisposable : IDisposable
    {
        private Action _onDispose;
        public CallbackDisposable(Action onDispose) => _onDispose = onDispose;
        public void Dispose()
        {
            _onDispose?.Invoke();
            _onDispose = null;
        }
    }
}
