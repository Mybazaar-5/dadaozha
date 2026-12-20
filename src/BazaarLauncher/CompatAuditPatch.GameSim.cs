using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Cards.Enchantments;
using BazaarGameShared.Domain.Cards.Encounter.Pedestal;
using BazaarGameShared.Domain.Cards.Encounter.Pedestal.Behaviors;
using BazaarGameShared.Domain.Cards.Item;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Players;
using BazaarGameShared.Domain.Prerequisites.Conditionals;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Domain.Targeting;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.TempoNet.Models;
using DG.Tweening;
using HarmonyLib;
using UnityEngine;
using BazaarLauncher.Core;

namespace BazaarLauncher;

internal static partial class CompatAuditPatch
{
    // ── 1. CombatSimHandler：CardTransformed 防缺 Key & ExtractFrameEffects 兜底 ──

    private static void PatchCombatSimHandler(SafeHarmonyPatcher patcher)
    {
        try
        {
            var t = AccessTools.TypeByName("TheBazaar.CombatSimHandler");
            if (t == null) return;

            var tryCache = AccessTools.Method(t, "TryCacheTransformedCard",
                new[] { typeof(CombatSimEventCardTransformed), typeof(CombatSimFrame) });
            if (tryCache != null)
            {
                patcher.TryPatchMethod(tryCache,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TryCacheTransformedCardPrefix)),
                    optional: true,
                    label: "Compat.GameSim.CombatSimHandler.TryCacheTransformedCard");
            }

            var processEvents = AccessTools.Method(t, "ProcessEvents",
                new[] { typeof(ICombatSimEvent), typeof(CombatSimFrame), typeof(List<string>) });
            if (processEvents != null)
            {
                patcher.TryPatchMethod(processEvents,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CombatProcessEventsPrefix)),
                    optional: true,
                    label: "Compat.GameSim.CombatSimHandler.ProcessEvents");
            }

            var extractEffects = AccessTools.Method(t, "ExtractFrameEffects",
                new[] { typeof(List<CombatSimFrame>), typeof(List<string>) });
            if (extractEffects != null)
            {
                patcher.TryPatchMethod(extractEffects,
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(ExtractFrameEffectsFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.CombatSimHandler.ExtractFrameEffects");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CombatSimHandler: " + ex.Message);
        }
    }

    private static bool TryCacheTransformedCardPrefix(CombatSimEventCardTransformed evt, CombatSimFrame frame)
    {
        try
        {
            if (evt == null || frame == null || evt.TransformedCards == null)
                return false;

            EnsureCombatFrameCardUpdates(evt, frame);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TryCacheTransformedCardPrefix: " + ex.Message);
        }
        return true;
    }

    private static bool CombatProcessEventsPrefix(ICombatSimEvent combatSimEvent, CombatSimFrame frame)
    {
        try
        {
            if (combatSimEvent is CombatSimEventCardTransformed evt)
            {
                if (evt.TransformedCards == null || frame == null)
                    return false;

                EnsureCombatFrameCardUpdates(evt, frame);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CombatProcessEventsPrefix: " + ex.Message);
        }
        return true;
    }

    private static void EnsureCombatFrameCardUpdates(CombatSimEventCardTransformed evt, CombatSimFrame frame)
    {
        if (frame.CardUpdates == null) return;

        if (!string.IsNullOrEmpty(evt.OriginalInstanceId))
        {
            var origId = new InstanceId(evt.OriginalInstanceId);
            if (!frame.CardUpdates.ContainsKey(origId))
            {
                frame.CardUpdates[origId] = new CombatSimCardUpdate { CardInstanceId = origId };
                RecordCompatHackHit("H-4", ref _hackH4TransformShellCount, "CombatFrame.OriginalCardShell:" + evt.OriginalInstanceId);
            }
        }

        if (evt.TransformedCards == null) return;
        foreach (var tc in evt.TransformedCards)
        {
            if (tc == null || string.IsNullOrEmpty(tc.InstanceId)) continue;
            var newId = new InstanceId(tc.InstanceId);
            if (!frame.CardUpdates.ContainsKey(newId))
            {
                frame.CardUpdates[newId] = new CombatSimCardUpdate { CardInstanceId = newId };
                RecordCompatHackHit("H-4", ref _hackH4TransformShellCount, "CombatFrame.TransformedCardShell:" + tc.InstanceId);
            }
        }
    }

    private static Exception ExtractFrameEffectsFinalizer(Exception __exception, ref long __result)
    {
        if (__exception != null)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch: suppressed ExtractFrameEffects error: " + __exception.Message);
            __result = 0L;
        }
        return null;
    }

    // ── 2. VFXManager.GenerateCombatVFX：属性映射动作 TargetCard 为空防 NRE ──

    private static void PatchVfxManager(SafeHarmonyPatcher patcher)
    {
        try
        {
            var vfxMgrType = AccessTools.TypeByName("TheBazaar.VFXManager");
            var evtType = AccessTools.TypeByName("TheBazaar.EffectTriggeredEvent");
            if (vfxMgrType == null || evtType == null) return;

            var genMethod = AccessTools.Method(vfxMgrType, "GenerateCombatVFX", new[] { evtType });
            if (genMethod != null)
            {
                patcher.TryPatchMethod(genMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GenerateCombatVfxPrefix)),
                    optional: true,
                    label: "Compat.GameSim.VFXManager.GenerateCombatVFX");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.VFXManager: " + ex.Message);
        }
    }

    // P1-3 & P2-15 (O-5) 加固：全预编译无装箱委托，消除每帧战斗特效的反射 GetValue 与 new object[] 分配
    private sealed class VfxEventDataMemberBag
    {
        public Func<object, bool> GetShouldPlay;
        public bool HasShouldPlay;
        public Func<object, object> GetActionTypeObj;
        public Func<object, int> GetActionTypeInt;
        public Func<object, bool> GetIsCrit;
        public Func<object, float> GetHealthBefore;
        public Func<object, float> GetHealthAfter;
        public bool HasHealthFields;
        public Func<object, string> GetVfxOverrideKey;
        public Func<object, object> GetTargetCard;
        public Func<object, object> GetSourceCard;
        public Action<object, object> SetTargetInstanceId;
    }

    private static readonly ConcurrentDictionary<Type, Func<object, object>> _vfxEventDataGetterByType = new();
    private static readonly ConcurrentDictionary<Type, VfxEventDataMemberBag> _vfxDataBagByType = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _vfxManagerSoGetterByType = new();
    private static readonly ConcurrentDictionary<Type, Func<object, object, bool>> _vfxIsActionMappedInvokerByType = new();

    private static VfxEventDataMemberBag BuildVfxEventDataMemberBag(Type dt)
    {
        const BindingFlags anyPub = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var shouldPlayGetter = GameInspector.CompileInstanceGetter<bool>(dt, "VFXShouldPlay");
        var actionTypeObjGetter = GameInspector.CompileInstanceGetter<object>(dt, "ActionType");
        var actionTypeIntGetter = GameInspector.CompileInstanceGetter<int>(dt, "ActionType");
        var isCritGetter = GameInspector.CompileInstanceGetter<bool>(dt, "IsCrit");
        var hpBeforeField = dt.GetField("HealthBefore", anyPub);
        var hpAfterField = dt.GetField("HealthAfter", anyPub);
        var hpBeforeGetter = hpBeforeField != null ? GameInspector.CompileInstanceGetter<float>(dt, "HealthBefore") : null;
        var hpAfterGetter = hpAfterField != null ? GameInspector.CompileInstanceGetter<float>(dt, "HealthAfter") : null;
        var vfxOverrideGetter = GameInspector.CompileInstanceGetter<string>(dt, "VFXOverrideKey");
        var targetCardGetter = GameInspector.CompileInstanceGetter<object>(dt, "TargetCard");
        var sourceCardGetter = GameInspector.CompileInstanceGetter<object>(dt, "SourceCard");

        Action<object, object> setTargetId = null;
        var tidField = dt.GetField("TargetInstanceId", anyPub);
        if (tidField != null)
        {
            try
            {
                var pObj = Expression.Parameter(typeof(object), "d");
                var pVal = Expression.Parameter(typeof(object), "v");
                var assign = Expression.Assign(
                    Expression.Field(Expression.Convert(pObj, dt), tidField),
                    Expression.Convert(pVal, tidField.FieldType));
                setTargetId = Expression.Lambda<Action<object, object>>(assign, pObj, pVal).Compile();
            }
            catch { setTargetId = (d, v) => tidField.SetValue(d, v); }
        }
        else
        {
            var tidProp = dt.GetProperty("TargetInstanceId", anyPub);
            if (tidProp != null && tidProp.CanWrite)
            {
                try
                {
                    var pObj = Expression.Parameter(typeof(object), "d");
                    var pVal = Expression.Parameter(typeof(object), "v");
                    var assign = Expression.Assign(
                        Expression.Property(Expression.Convert(pObj, dt), tidProp),
                        Expression.Convert(pVal, tidProp.PropertyType));
                    setTargetId = Expression.Lambda<Action<object, object>>(assign, pObj, pVal).Compile();
                }
                catch { setTargetId = (d, v) => tidProp.SetValue(d, v); }
            }
        }

        return new VfxEventDataMemberBag
        {
            GetShouldPlay = shouldPlayGetter,
            HasShouldPlay = shouldPlayGetter != null,
            GetActionTypeObj = actionTypeObjGetter,
            GetActionTypeInt = actionTypeIntGetter,
            GetIsCrit = isCritGetter,
            GetHealthBefore = hpBeforeGetter,
            GetHealthAfter = hpAfterGetter,
            HasHealthFields = hpBeforeGetter != null && hpAfterGetter != null,
            GetVfxOverrideKey = vfxOverrideGetter,
            GetTargetCard = targetCardGetter,
            GetSourceCard = sourceCardGetter,
            SetTargetInstanceId = setTargetId,
        };
    }

    private static Func<object, object, bool> BuildVfxIsActionMappedInvoker(Type soType)
    {
        var m = soType.GetMethod("IsActionAttributeMapped", BindingFlags.Public | BindingFlags.Instance);
        if (m == null) return null;
        var ps = m.GetParameters();
        if (ps.Length != 1) return null;
        try
        {
            var pSo = Expression.Parameter(typeof(object), "so");
            var pAct = Expression.Parameter(typeof(object), "act");
            var call = Expression.Call(
                Expression.Convert(pSo, soType),
                m,
                Expression.Convert(pAct, ps[0].ParameterType));
            return Expression.Lambda<Func<object, object, bool>>(call, pSo, pAct).Compile();
        }
        catch
        {
            return (so, act) => m.Invoke(so, new[] { act }) is bool b && b;
        }
    }

    private static BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority ClassifyCombatVfxPriority(
        VfxEventDataMemberBag bag, object data)
    {
        // 1. 暴击 / 致死 / 显式自定义覆盖 VFX：Critical（永不节流）
        if (bag.GetIsCrit != null && bag.GetIsCrit(data))
            return BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Critical;

        if (bag.HasHealthFields && bag.GetHealthBefore(data) > 0f && bag.GetHealthAfter(data) <= 0f)
        {
            return BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Critical;
        }

        if (bag.GetVfxOverrideKey != null && !string.IsNullOrEmpty(bag.GetVfxOverrideKey(data)))
            return BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Critical;

        if (bag.GetActionTypeInt == null)
            return BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Minor;

        // 2. 按 TheBazaar.ActionType 官方枚举值分类（见 ActionType.cs），零装箱直接读取整型枚举码
        int code = bag.GetActionTypeInt(data);
        return code switch
        {
            // Critical：摧毁/变形/升级/禁用/任务完成/开战/头像切换（低频重大演出）
            200 or 250 or 900 or 1000 or 1010 or 1400 or 11200
                => BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Critical,

            // Core：主激活战斗效果（伤害/护盾/治疗/灼烧/剧毒/再生/快乐/节奏/冻结/强制触发/最大生命变化/偷金/飞行）
            300 or 400 or 1600 or 1800 or 1900 or 2000 or 2100 or 2300 or 2400
                or 2600 or 3000 or 5000 or 6100 or 6200 or 11300 or 11301 or 11302
                => BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Core,

            // Minor：高频小粒子（光环/属性修改、充能/加速/减速/装填、移除类特效等）优先节流
            _ => BazaarLauncher.Modules.PerfOptimizerModule.CombatVfxPriority.Minor,
        };
    }

    private static bool GenerateCombatVfxPrefix(object __instance, object eventData)
    {
        try
        {
            if (__instance == null || eventData == null) return false;

            var evDataGetter = _vfxEventDataGetterByType.GetOrAdd(
                eventData.GetType(),
                static t => GameInspector.CompileInstanceGetter<object>(t, "Data") ?? (static _ => null));
            var data = evDataGetter(eventData);
            if (data == null) return false;

            var dataBag = _vfxDataBagByType.GetOrAdd(data.GetType(), BuildVfxEventDataMemberBag);

            if (dataBag.HasShouldPlay && !dataBag.GetShouldPlay(data))
                return true;

            // 性能优化：仅当用户实际开启高并发战斗特效节流时才执行优先级分类，默认关闭下零额外字段读取！
            if (BazaarLauncherPlugin.ReduceHighConcurrencyVfx?.Value == true)
            {
                var priority = ClassifyCombatVfxPriority(dataBag, data);
                if (BazaarLauncher.Modules.PerfOptimizerModule.ShouldThrottleCombatVfx(priority))
                {
                    return false;
                }
            }

            var mgrSoGetter = _vfxManagerSoGetterByType.GetOrAdd(
                __instance.GetType(),
                static mt => GameInspector.CompileInstanceGetter<object>(mt, "vfxManagerSO") ?? (static _ => null));
            var vfxSo = mgrSoGetter(__instance);
            if (vfxSo == null) return false;

            // 性能优化：先检查 TargetCard；99.9% 正常战斗特效 TargetCard 非空，直接返回 true，彻底省掉 IsActionAttributeMapped 调用！
            var targetCard = dataBag.GetTargetCard?.Invoke(data);
            if (targetCard != null) return true;

            var isMappedInvoker = _vfxIsActionMappedInvokerByType.GetOrAdd(vfxSo.GetType(), BuildVfxIsActionMappedInvoker);
            var actionType = dataBag.GetActionTypeObj?.Invoke(data);
            if (isMappedInvoker != null && actionType != null && isMappedInvoker(vfxSo, actionType))
            {
                var srcCard = dataBag.GetSourceCard?.Invoke(data);
                if (srcCard != null && dataBag.SetTargetInstanceId != null)
                {
                    object srcIdVal = srcCard is ICard srcICard
                        ? srcICard.GetInstanceId()
                        : GameInspector.GetMember(srcCard, "InstanceId");
                    if (srcIdVal != null)
                    {
                        dataBag.SetTargetInstanceId(data, srcIdVal);
                        if (dataBag.GetTargetCard?.Invoke(data) != null)
                        {
                            RecordCompatHackHit("H-3", ref _hackH3VfxTargetFallbackCount, "FallbackTargetToSource:" + actionType);
                            return true;
                        }
                    }
                }

                RecordCompatHackHit("H-3", ref _hackH3VfxTargetFallbackCount, "DroppedMissingTarget:" + actionType);
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("GenerateCombatVfxPrefix: " + ex.Message);
        }
        return true;
    }

    // ── 3. GameSimHandler：Transform 缺 Key 防护 & SkillEquipped 实体判空 ──

    private static void PatchGameSimHandler(SafeHarmonyPatcher patcher)
    {
        try
        {
            var t = AccessTools.TypeByName("TheBazaar.GameSimHandler");
            if (t == null) return;

            var mTrans = AccessTools.Method(t, "ProcessCardTransformedEvents");
            if (mTrans != null)
            {
                patcher.TryPatchMethod(mTrans,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessCardTransformedEventsPrefix)),
                    optional: true,
                    label: "Compat.GameSim.GameSimHandler.ProcessCardTransformedEvents");
            }

            var mRev = AccessTools.Method(t, "ProcessTransformRevertedEvents");
            if (mRev != null)
            {
                patcher.TryPatchMethod(mRev,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ProcessTransformRevertedEventsPrefix)),
                    optional: true,
                    label: "Compat.GameSim.GameSimHandler.ProcessTransformRevertedEvents");
            }

            var mProc = AccessTools.Method(t, "ProcessEvents", new[] { typeof(IList<IGameSimEvent>) });
            if (mProc != null)
            {
                patcher.TryPatchMethod(mProc,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameSimProcessEventsPrefix)),
                    optional: true,
                    label: "Compat.GameSim.GameSimHandler.ProcessEvents");
            }

            // P1-43：同场景重开/重置对局数据时自主触发跨局静态字段清理，不依赖 PerfOptimizerModule
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            var resetRunData = dataType == null ? null : AccessTools.Method(dataType, "ResetRunData", Type.EmptyTypes);
            if (resetRunData != null)
            {
                patcher.TryPatchMethod(resetRunData,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(DataResetRunDataPostfix)),
                    optional: true,
                    label: "Compat.GameSim.Data.ResetRunData");
            }

            // P2-39：原生 GameStateHandler.InitializeSocketEffects 错写 Player.SocketEffects 而非 Player.Socket，
            // 挂载 Postfix 同步清理并写入 Player.Socket，杜绝局中 StateSync 同步后残留脏引用拒放
            var gshType = GameInspector.FindTypeSafe("TheBazaar.GameStateHandler");
            var initSocketEffects = gshType == null ? null : AccessTools.Method(gshType, "InitializeSocketEffects", Type.EmptyTypes);
            if (initSocketEffects != null)
            {
                _socketEffectCardRuntimeType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.SocketEffect");
                patcher.TryPatchMethod(initSocketEffects,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GameStateHandlerInitializeSocketEffectsPostfix)),
                    optional: true,
                    label: "Compat.GameSim.GameStateHandler.InitializeSocketEffects");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.GameSimHandler: " + ex.Message);
        }
    }

    private static Type _socketEffectCardRuntimeType;

    private static bool IsSocketEffectCardObject(object val)
    {
        if (val == null) return false;
        _socketEffectCardRuntimeType ??= GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.SocketEffect");
        if (_socketEffectCardRuntimeType != null && _socketEffectCardRuntimeType.IsInstanceOfType(val))
            return true;
        return val is ICard c && c.Type == ECardType.SocketEffect;
    }

    /// <summary>
    /// P2-39 / JS-01 共享辅助：以 Data.Entities 为唯一真源，安全同步玩家 SocketEffect 至
    /// <c>Player.Socket.Container</c>，并在需要时对齐 <c>Player.SocketEffects.Container</c>；
    /// 自动清理过期/脏引用并按需补齐槽位解锁掩码，避免 PlaceOnSocket 静默拒放或残留脏占格。
    /// </summary>
    private static int SyncPlayerSocketEffectContainers(IPlayer player, IDictionary entities, bool syncLegacySocketEffectsContainer)
    {
        if (player == null || entities == null) return 0;

        var desiredBySocket = new Dictionary<int, (ISocketable Socketable, EContainerSocketId SocketId)>();
        int requiredMask = 0;

        foreach (DictionaryEntry kv in entities)
        {
            var val = kv.Value;
            if (!IsSocketEffectCardObject(val)) continue;
            if (val is not ICard card || val is not ISocketable socketable) continue;
            if (!ReferenceEquals(card.Owner, player) || !card.LeftSocketId.HasValue) continue;

            int idx = (int)card.LeftSocketId.Value;
            if (idx < 0 || idx >= 10) continue;

            desiredBySocket[idx] = (socketable, card.LeftSocketId.Value);
            requiredMask |= (1 << idx);
        }

        int placed = 0;
        var primaryContainer = player.Socket?.Container;
        if (primaryContainer != null)
        {
            placed += SyncSingleSocketEffectContainer(primaryContainer, desiredBySocket, requiredMask);
        }

        if (syncLegacySocketEffectsContainer)
        {
            var legacyInv = GameInspector.GetMember(player, "SocketEffects");
            var legacyContainer = (legacyInv != null ? GameInspector.GetMember(legacyInv, "Container") : null) as SocketedContainer;
            if (legacyContainer != null && !ReferenceEquals(legacyContainer, primaryContainer))
            {
                SyncSingleSocketEffectContainer(legacyContainer, desiredBySocket, requiredMask);
            }
        }

        return placed;
    }

    private static int SyncSingleSocketEffectContainer(
        SocketedContainer container,
        Dictionary<int, (ISocketable Socketable, EContainerSocketId SocketId)> desiredBySocket,
        int requiredMask)
    {
        if (container == null) return 0;

        if (requiredMask != 0)
        {
            ushort curMask = container.UnlockedSockets;
            ushort targetMask = (ushort)(curMask | requiredMask);
            if (targetMask != curMask)
            {
                container.UnlockedSockets = targetMask;
            }
        }

        var sockets = container.Sockets;
        if (sockets != null)
        {
            for (int i = 0; i < sockets.Length; i++)
            {
                var existing = sockets[i];
                if (existing == null) continue;
                if (desiredBySocket.TryGetValue(i, out var desired) && ReferenceEquals(existing, desired.Socketable))
                    continue;
                container.Remove(existing);
            }
        }

        int placed = 0;
        foreach (var kv in desiredBySocket)
        {
            int idx = kv.Key;
            var (socketable, socketId) = kv.Value;
            if (sockets != null && idx >= 0 && idx < sockets.Length && ReferenceEquals(sockets[idx], socketable))
                continue;

            // 防止同一实例此前被错挂在其它槽位，先摘除再放入目标槽位
            container.Remove(socketable);
            if (container.PlaceOnSocket(socketable, socketId))
            {
                placed++;
            }
        }

        return placed;
    }

    private static void GameStateHandlerInitializeSocketEffectsPostfix()
    {
        try
        {
            var run = GameInspector.GetDataRun() as IRun;
            var player = run?.GetPlayer();
            var entities = GameInspector.GetDataEntities();
            if (player?.Socket?.Container == null || entities == null)
                return;

            // 原生 GameStateHandler.InitializeSocketEffects 已刷新 Player.SocketEffects.Container，此处将 Player.Socket.Container 与其精准对齐
            SyncPlayerSocketEffectContainers(player, entities, syncLegacySocketEffectsContainer: false);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.GameStateHandlerInitializeSocketEffectsPostfix: " + ex.Message);
        }
    }

    private static void DataResetRunDataPostfix()
    {
        ClearRunScopedCaches("Data.ResetRunData");
    }

    private static void ProcessCardTransformedEventsPrefix(
        IEnumerable<GameSimEventCardTransformed> events,
        ref Dictionary<string, SimUpdateCard> simUpdates)
    {
        try
        {
            simUpdates ??= new Dictionary<string, SimUpdateCard>();
            if (events == null) return;
            foreach (var ev in events)
            {
                if (ev?.TransformedCards == null) continue;
                foreach (var tc in ev.TransformedCards)
                {
                    if (tc == null || string.IsNullOrEmpty(tc.InstanceId)) continue;
                    if (!simUpdates.ContainsKey(tc.InstanceId))
                    {
                        simUpdates[tc.InstanceId] = new SimUpdateCard { InstanceId = tc.InstanceId };
                        RecordCompatHackHit("H-4", ref _hackH4TransformShellCount, "GameSim.CardTransformedShell:" + tc.InstanceId);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessCardTransformedEventsPrefix: " + ex.Message);
        }
    }

    private static void ProcessTransformRevertedEventsPrefix(
        IEnumerable<GameSimEventCardTransformReverted> events,
        ref Dictionary<string, SimUpdateCard> simUpdates)
    {
        try
        {
            simUpdates ??= new Dictionary<string, SimUpdateCard>();
            if (events == null) return;
            foreach (var ev in events)
            {
                if (ev?.OriginalCard == null || string.IsNullOrEmpty(ev.OriginalCard.InstanceId)) continue;
                if (!simUpdates.ContainsKey(ev.OriginalCard.InstanceId))
                {
                    simUpdates[ev.OriginalCard.InstanceId] = new SimUpdateCard { InstanceId = ev.OriginalCard.InstanceId };
                    RecordCompatHackHit("H-4", ref _hackH4TransformShellCount, "GameSim.TransformRevertedShell:" + ev.OriginalCard.InstanceId);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ProcessTransformRevertedEventsPrefix: " + ex.Message);
        }
    }

    private static void GameSimProcessEventsPrefix(ref IList<IGameSimEvent> events)
    {
        if (events == null || events.Count == 0) return;

        try
        {
            // 推进 GameSim 版本号，使悬停标签同步与 ShowCardHint 仅在牌局真正变动时刷新
            Interlocked.Increment(ref _gameSimVersion);
            ResetShowCardHintDedupeCache();

            var entities = GameInspector.GetDataEntities();
            if (entities == null) return;

            bool hasSkillEquipped = false;
            bool shouldArmHour6Watchdog = false;
            int preUnlockPlayerHandMask = 0;
            int preUnlockPlayerSocketMask = 0;
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev is GameSimEventSocketsUnlocked su && su.UnlockedSocketsBitmask != 0)
                {
                    // GameSimHandler.ProcessEvents 先执行 ProcessCardSpawnedEvents(:354) 再处理 SocketsUnlocked(:426)，
                    // 此处前置应用同批解锁掩码，防止 Resume 或扩容同帧发卡被 PlaceOnSocket 拒放
                    if (su.Section == EInventorySection.Hand)
                    {
                        preUnlockPlayerHandMask |= su.UnlockedSocketsBitmask;
                        preUnlockPlayerSocketMask |= su.UnlockedSocketsBitmask;
                    }
                }
                else if (ev is GameSimEventStateTransitioned stEv)
                {
                    if (stEv.ToState is ERunState.Choice or ERunState.TournamentPvpChoice)
                    {
                        shouldArmHour6Watchdog = true;
                    }
                    if (stEv.ToState is ERunState.Choice or ERunState.Combat or ERunState.PVPCombat or ERunState.EndRunVictory or ERunState.EndRunDefeat
                        || string.IsNullOrEmpty(stEv.CurrentEncounterId))
                    {
                        ClearParentEncounterCache("GameSimTransition:" + stEv.ToState);
                        if (stEv.ToState is ERunState.EndRunVictory or ERunState.EndRunDefeat)
                        {
                            ClearRunScopedCaches("GameSimTransition:" + stEv.ToState);
                        }
                    }
                    BazaarLauncherPlugin.Host?.EventBus.Publish(new BazaarModSdk.RunStateChangedModEvent(string.Empty, stEv.ToState.ToString()));
                }
                else if (ev is GameSimEventCardDealt)
                {
                    shouldArmHour6Watchdog = true;
                }
                else if (ev is GameSimEventPlayerSkillEquipped)
                {
                    hasSkillEquipped = true;
                }
            }

            if (preUnlockPlayerHandMask != 0 || preUnlockPlayerSocketMask != 0)
            {
                var run = GameInspector.GetDataRun();
                var player = run != null ? GameInspector.GetMember(run, "Player") : null;
                if (player != null)
                {
                    EnsurePlayerContainerSocketsUnlocked(player, preUnlockPlayerHandMask, unionOnly: true, socketMaskOverride: preUnlockPlayerSocketMask);
                }
            }

            if (shouldArmHour6Watchdog)
            {
                ScheduleHour6ChoiceRevealWatchdogIfNeeded();
            }

            // 性能优化：仅在确实存在 SkillEquipped 事件时才懒建 spawnedInBatch HashSet，常规移牌/买卖零分配
            if (!hasSkillEquipped) return;

            var spawnedInBatch = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < events.Count; i++)
            {
                var ev = events[i];
                if (ev is GameSimEventCardSpawned sp && !string.IsNullOrEmpty(sp.InstanceId))
                {
                    spawnedInBatch.Add(sp.InstanceId);
                }
                else if (ev is GameSimEventCardTransformed tr && tr.TransformedCards != null)
                {
                    foreach (var tc in tr.TransformedCards)
                    {
                        if (!string.IsNullOrEmpty(tc?.InstanceId)) spawnedInBatch.Add(tc.InstanceId);
                    }
                }
            }

            // P1-4 修复：若上游传入定长数组或只读集合，克隆为 List<IGameSimEvent> 并回写 ref events，杜绝 NotSupportedException
            if (events.IsReadOnly || events is Array)
            {
                events = new List<IGameSimEvent>(events);
            }

            for (int i = events.Count - 1; i >= 0; i--)
            {
                if (events[i] is GameSimEventPlayerSkillEquipped eq)
                {
                    string id = eq.InstanceId;
                    if (string.IsNullOrEmpty(id))
                    {
                        events.RemoveAt(i);
                        continue;
                    }
                    var iid = new InstanceId(id);
                    bool inEntities = entities.Contains(iid);
                    if (!inEntities && !spawnedInBatch.Contains(id))
                    {
                        RecordCompatHackHit("H-5", ref _hackH5OrphanSkillDroppedCount, "OrphanPlayerSkillEquipped:" + id);
                        BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch: dropped orphan PlayerSkillEquipped ({id}) to prevent GameSimHandler NRE");
                        events.RemoveAt(i);
                        continue;
                    }
                    // B051-A：原版 GameSimHandler.ProcessCardPurchaseEvents(:185) 仅对 Item 赋 Owner，导致从货架选定的海克斯/商店技能
                    // 在 ProcessEvents(:452) 因 value.Owner == null 被误塞进 Opponent.Skills；此处在 ProcessEvents 前强制对齐 Owner！
                    if (inEntities)
                    {
                        var skObj = entities[iid];
                        var plOwner = TheBazaar.Data.Run?.Player;
                        var oppOwner = TheBazaar.Data.Run?.Opponent;
                        if (skObj is BazaarGameClient.Domain.Models.Cards.Card skCard
                            && plOwner != null
                            && (skCard.Owner == null || !ReferenceEquals(skCard.Owner, oppOwner)))
                        {
                            skCard.Owner = plOwner;
                        }
                    }
                    if (TheBazaar.Data.Run?.Player != null)
                    {
                        ArmPostSkillEquippedVerificationWindow();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("GameSimProcessEventsPrefix: " + ex.Message);
        }
    }

    // ── 3.5 SkillPresentationManager：重复 TemplateId/InstanceId 幂等判重 + 40+ 技能动态扩容防越界死锁 + 超时解冻 + 贴图备份保护 (P1-44 / P1-11 / Endless40+) ──

    private const int SkillBoardMaxDynamicCapacity = 200;
    /// <summary>Wave173 海量技能栏 3D 清晰可视封顶（对齐 GameModeCatalog.SkillBoardVisibleCap = 40）；第 41+ 槽隐藏 3D 展示，完整保留逻辑列表供 +N 总览面板读取。</summary>
    internal const int SkillBoardVisibleCap = 40;
    private const int SkillAddTimeoutWatchdogMs = 4500;

    private struct SkillAnchorBaselineSlot
    {
        public int BoardSide;
        public Vector3 Position;
        public Vector3 Scale;
    }

    private struct SkillBoardSideBounds
    {
        public float MinX;
        public float MaxX;
        public float MinZ;
        public float MaxZ;
        public float Y;
    }

    private sealed class SkillPresentationBaseline
    {
        public int BaseMaxSkills;
        public int BaseColumns;
        public float BaseAnchorScale;
        public List<SkillAnchorBaselineSlot> BaseSlots;
        public SkillBoardSideBounds LeftBounds;
        public SkillBoardSideBounds RightBounds;
        public int CurrentCapacity;
        public WeakReference<UnityEngine.Object> OwnerRef;
    }

    private readonly struct SkillAddCallCtx
    {
        public readonly bool Skip;
        public readonly Guid TemplateId;

        public SkillAddCallCtx(bool skip, Guid templateId)
        {
            Skip = skip;
            TemplateId = templateId;
        }
    }

    private static FieldInfo _spmSkillProxyLookupField;
    private static FieldInfo _spmSkillListField;
    private static FieldInfo _spmEntriesField;
    private static FieldInfo _spmCurrentSkillEntryIndexField;
    private static FieldInfo _spmTargetIndexField;
    private static FieldInfo _spmCurrentSkillField;
    private static FieldInfo _spmAddCompleteField;
    private static FieldInfo _spmFrontToBackTimelineField;
    private static FieldInfo _spmBackToFrontTimelineField;
    private static FieldInfo _spmLeftFrontMarkersField;
    private static FieldInfo _spmLeftBackMarkersField;
    private static FieldInfo _spmRightFrontMarkersField;
    private static FieldInfo _spmRightBackMarkersField;
    private static MethodInfo _spmSetAnchorParentMethod;
    private static MethodInfo _spmUpdateCardMethod;
    private static MethodInfo _spmAddTimelineStoppedMethod;
    private static PropertyInfo _spmIsUpdatingSkillBoardProp;
    private static MethodInfo _spmIsUpdatingSkillBoardSetter;
    private static FieldInfo _spmIsUpdatingSkillBoardBackingField;
    private static FieldInfo _spmTempBoardTextureField;

    // Nested SkillPresentationEntry & AnchorTransformSettings reflection handles
    private static FieldInfo _spmEntryMaxSkillsField;
    private static FieldInfo _spmEntryNumColsField;
    private static FieldInfo _spmEntryAnchorScaleField;
    private static FieldInfo _spmEntryTransformSettingsField;
    private static FieldInfo _spmEntrySkillMarkersField;
    private static FieldInfo _spmEntryAddTimelineField;
    private static Type _spmAnchorSettingsType;
    private static FieldInfo _spmAnchorBoardSideField;
    private static FieldInfo _spmAnchorPositionField;
    private static FieldInfo _spmAnchorScaleField;
    private static Type _spmBoardSideEnumType;
    private static MethodInfo _directorStopMethod;
    private static EventInfo _directorStoppedEvent;
    private static PropertyInfo _directorStateProp;
    private static PropertyInfo _directorPlayableAssetProp;
    private static MethodInfo _directorClearBindingMethod;
    private static PropertyInfo _timelineOutputTrackCountProp;
    private static MethodInfo _timelineGetOutputTrackMethod;
    private static PropertyInfo _timelineDurationProp;
    private static PropertyInfo _trackMutedProp;
    private static MethodInfo _seqProcRemoveModelMethod;
    private static int _skillOverflowTimelineShiftedCount;

    private static readonly object _spmBaselineLock = new();
    private static readonly Dictionary<int, SkillPresentationBaseline> _spmBaselines = new();

    private static int _activeSkillAddCount;
    private static int _skillDuplicateSkippedCount;
    private static volatile bool _lastObservedGamePaused;
    [ThreadStatic] private static bool _suppressingSkillTimelineStop;
    [ThreadStatic] private static Stack<SkillAddCallCtx> _spmAddCallCtxStack;

    private static void ClearEndlessSkillAndTransitionCaches()
    {
        // 仅清理已销毁的 SkillPresentationManager 条目，避免同场景未重建实例时丢失原版 40 格基线把已扩 50 格误作基线
        lock (_spmBaselineLock)
        {
            if (_spmBaselines.Count > 0)
            {
                var deadKeys = new List<int>();
                foreach (var kv in _spmBaselines)
                {
                    var ownerRef = kv.Value?.OwnerRef;
                    if (ownerRef == null || !ownerRef.TryGetTarget(out var owner) || owner == null)
                    {
                        deadKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < deadKeys.Count; i++)
                {
                    _spmBaselines.Remove(deadKeys[i]);
                }
            }
        }
        _tiProcessingElapsedUnpaused = 0f;
        _tiProcessingLastSampleTime = -1f;
    }

    private static void PatchSkillPresentationManager(SafeHarmonyPatcher patcher)
    {
        try
        {
            var spmType = GameInspector.FindTypeSafe("TheBazaar.SkillPresentationManager", "SkillPresentationManager");
            if (spmType == null) return;

            const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            _spmSkillProxyLookupField = spmType.GetField("_skillProxyLookup", anyInst);
            _spmSkillListField = spmType.GetField("_skillList", anyInst);
            _spmEntriesField = spmType.GetField("_skillPresentationEntries", anyInst);
            _spmCurrentSkillEntryIndexField = spmType.GetField("_currentSkillEntryIndex", anyInst);
            _spmTargetIndexField = spmType.GetField("_targetIndex", anyInst);
            _spmCurrentSkillField = spmType.GetField("_currentSkill", anyInst);
            _spmAddCompleteField = spmType.GetField("_addComplete", anyInst);
            _spmFrontToBackTimelineField = spmType.GetField("_frontToBackTimeline", anyInst);
            _spmBackToFrontTimelineField = spmType.GetField("_backToFrontTimeline", anyInst);
            _spmLeftFrontMarkersField = spmType.GetField("_leftFrontMarkers", anyInst);
            _spmLeftBackMarkersField = spmType.GetField("_leftBackMarkers", anyInst);
            _spmRightFrontMarkersField = spmType.GetField("_rightFrontMarkers", anyInst);
            _spmRightBackMarkersField = spmType.GetField("_rightBackMarkers", anyInst);
            _spmIsUpdatingSkillBoardProp = spmType.GetProperty("IsUpdatingSkillBoard", anyInst);
            _spmIsUpdatingSkillBoardSetter = _spmIsUpdatingSkillBoardProp?.GetSetMethod(nonPublic: true);
            _spmIsUpdatingSkillBoardBackingField = spmType.GetField("<IsUpdatingSkillBoard>k__BackingField", anyInst);
            _spmTempBoardTextureField = spmType.GetField("_tempBoardTexture", anyInst);
            _spmSetAnchorParentMethod = AccessTools.Method(spmType, "SetAnchorParent");

            var entryType = spmType.GetNestedType("SkillPresentationEntry", BindingFlags.Public | BindingFlags.NonPublic);
            if (entryType != null)
            {
                _spmEntryMaxSkillsField = entryType.GetField("MaxSkills", anyInst);
                _spmEntryNumColsField = entryType.GetField("numberOfColumns", anyInst);
                _spmEntryAnchorScaleField = entryType.GetField("anchorScale", anyInst);
                _spmEntryTransformSettingsField = entryType.GetField("SkillMarkerTransformSettings", anyInst);
                _spmEntrySkillMarkersField = entryType.GetField("SkillMarkers", anyInst);
                _spmEntryAddTimelineField = entryType.GetField("AddSkillTimeline", anyInst);
            }

            _spmAnchorSettingsType = spmType.GetNestedType("AnchorTransformSettings", BindingFlags.Public | BindingFlags.NonPublic);
            if (_spmAnchorSettingsType != null)
            {
                _spmAnchorBoardSideField = _spmAnchorSettingsType.GetField("boardSide", anyInst);
                _spmAnchorPositionField = _spmAnchorSettingsType.GetField("position", anyInst);
                _spmAnchorScaleField = _spmAnchorSettingsType.GetField("scale", anyInst);
                _spmBoardSideEnumType = _spmAnchorBoardSideField?.FieldType;
            }

            var cardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.Card");
            _spmUpdateCardMethod = cardType != null
                ? AccessTools.Method(spmType, "UpdateCard", new[] { cardType })
                : AccessTools.Method(spmType, "UpdateCard");
            var addMethod = cardType != null
                ? AccessTools.Method(spmType, "Add", new[] { cardType, typeof(bool) })
                : AccessTools.Method(spmType, "Add");
            if (addMethod != null && typeof(Task).IsAssignableFrom(addMethod.ReturnType))
            {
                patcher.TryPatchMethod(
                    addMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationAddPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationAddFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.Add");
            }

            if (cardType != null)
            {
                var initMethod = AccessTools.Method(spmType, "Initialize", new[] { typeof(List<>).MakeGenericType(cardType) });
                if (initMethod != null)
                {
                    patcher.TryPatchMethod(
                        initMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationInitializePrefix)),
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationInitializePostfix)),
                        optional: true,
                        label: "Compat.GameSim.SkillPresentationManager.Initialize");
                }

                var getNewPosMethod = AccessTools.Method(spmType, "GetNewSkillPositionAndScale", new[] { cardType });
                if (getNewPosMethod != null)
                {
                    patcher.TryPatchMethod(
                        getNewPosMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationGetNewPosPrefix)),
                        optional: true,
                        label: "Compat.GameSim.SkillPresentationManager.GetNewSkillPositionAndScale");
                }
            }

            if (_spmUpdateCardMethod != null)
            {
                patcher.TryPatchMethod(
                    _spmUpdateCardMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationEnsureCapacityCurrentPrefix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.UpdateCard");
            }

            var slotNotAvailable = AccessTools.Method(spmType, "SlotNotAvailable", Type.EmptyTypes);
            if (slotNotAvailable != null)
            {
                patcher.TryPatchMethod(
                    slotNotAvailable,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationSlotNotAvailablePostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.SlotNotAvailable");
            }

            var addTimelineStopped = AccessTools.Method(spmType, "AddSkillTimeline_stopped");
            _spmAddTimelineStoppedMethod = addTimelineStopped;
            if (addTimelineStopped != null)
            {
                patcher.TryPatchMethod(
                    addTimelineStopped,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationAddTimelineStoppedPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationAddTimelineStoppedPostfix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationAddTimelineStoppedFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.AddSkillTimeline_stopped");
            }

            // B004 根治：原版 AddSkillFortyTimeline 仅有 Skill00..Skill38 共 39 条位移轨道；
            // 超出 40 技能后禁用残缺位移轨道并改由统一 DOTween 对全部受影响技能（含 39+）平滑补间，消除重叠与瞬间乱跳。
            var configureTimeline = AccessTools.Method(spmType, "ConfigureTimeline", new[] { typeof(int) });
            if (configureTimeline != null)
            {
                patcher.TryPatchMethod(
                    configureTimeline,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationConfigureTimelinePostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.ConfigureTimeline");
            }

            var skillTransComplete = AccessTools.Method(spmType, "SkillTransitionComplete");
            if (skillTransComplete != null)
            {
                patcher.TryPatchMethod(
                    skillTransComplete,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationTransitionCompletePrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationTransitionCompleteFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.SkillTransitionComplete");
            }

            var boardUpdateHandler = AccessTools.Method(spmType, "SkillBoardUpdateHandler", Type.EmptyTypes);
            if (boardUpdateHandler != null)
            {
                patcher.TryPatchMethod(
                    boardUpdateHandler,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationEnsureCapacityCurrentPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationBoardUpdateHandlerPostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.SkillBoardUpdateHandler");
            }

            var removeSkills = AccessTools.Method(spmType, "RemoveSkills", Type.EmptyTypes);
            if (removeSkills != null)
            {
                patcher.TryPatchMethod(
                    removeSkills,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationRemoveSkillsPostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.RemoveSkills");
            }

            var setTempTex = AccessTools.Method(spmType, "SetTempBoardTexture", new[] { typeof(Texture2D) });
            if (setTempTex != null)
            {
                patcher.TryPatchMethod(
                    setTempTex,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationSetTempTexturePrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationSetTempTexturePostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.SetTempBoardTexture");
            }

            var resetTex = AccessTools.Method(spmType, "ResetBoardTextures", Type.EmptyTypes);
            if (resetTex != null)
            {
                patcher.TryPatchMethod(
                    resetTex,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationResetBoardTexturesPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationResetBoardTexturesPostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.ResetBoardTextures");
            }

            var setEntryTex = AccessTools.Method(spmType, "SetSkillEntryTexture", new[] { typeof(Texture2D) });
            if (setEntryTex != null)
            {
                patcher.TryPatchMethod(
                    setEntryTex,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkillPresentationSetSkillEntryTexturePostfix)),
                    optional: true,
                    label: "Compat.GameSim.SkillPresentationManager.SetSkillEntryTexture");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchSkillPresentationManager: " + ex.Message);
        }
    }

    private static int GetSkillListCount(object spm)
    {
        if (spm == null || _spmSkillListField == null) return 0;
        try
        {
            return _spmSkillListField.GetValue(spm) is IList list ? list.Count : 0;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 计算超过原版 40 技能（左右各 4×5）时的对称紧凑网格维度与缩放比例（50→60→72→84→98→…），
    /// 保证全部技能徽章留在原版左右木框坐标包络内且不越界。
    /// </summary>
    internal static void ComputeExpandedSkillGrid(
        int requiredCount,
        int baseMaxSkills,
        float baseAnchorScale,
        out int rows,
        out int cols,
        out int capacity,
        out float anchorScale)
    {
        int clampedReq = Math.Min(Math.Max(requiredCount, baseMaxSkills), SkillBoardMaxDynamicCapacity);
        rows = 5;
        cols = 5;
        while (2 * rows * cols < clampedReq)
        {
            if (cols <= rows) cols++;
            else rows++;
        }
        capacity = 2 * rows * cols;
        float safeBaseScale = baseAnchorScale > 0.05f ? baseAnchorScale : 0.5f;
        float rowScale = safeBaseScale * 4f / rows;
        float colScale = safeBaseScale * 5f / cols;
        anchorScale = Mathf.Clamp(Mathf.Min(rowScale, colScale) * 0.98f, 0.16f, safeBaseScale * 0.92f);
    }

    private static SkillPresentationBaseline GetOrCaptureSkillBaseline(object spm, object lastEntry)
    {
        if (spm is not UnityEngine.Object uo || uo == null || lastEntry == null) return null;
        int key = uo.GetInstanceID();
        lock (_spmBaselineLock)
        {
            if (_spmBaselines.TryGetValue(key, out var existing))
                return existing;
        }

        int baseMax = _spmEntryMaxSkillsField?.GetValue(lastEntry) is int m && m > 0 ? m : 40;
        int baseCols = _spmEntryNumColsField?.GetValue(lastEntry) is int c && c > 0 ? c : 5;
        float baseScale = _spmEntryAnchorScaleField?.GetValue(lastEntry) is float sc && sc > 0.05f ? sc : 0.5f;

        var slots = new List<SkillAnchorBaselineSlot>(baseMax);
        bool hasLeft = false, hasRight = false;
        var lb = new SkillBoardSideBounds { MinX = -1.473f, MaxX = 1.467f, MinZ = -0.842f, MaxZ = 0.835f, Y = 0.10f };
        var rb = new SkillBoardSideBounds { MinX = -1.469f, MaxX = 1.471f, MinZ = -0.848f, MaxZ = 0.829f, Y = 0.10f };

        if (_spmEntryTransformSettingsField?.GetValue(lastEntry) is IList rawSettings && rawSettings.Count > 0)
        {
            for (int i = 0; i < rawSettings.Count; i++)
            {
                var item = rawSettings[i];
                if (item == null) continue;
                int side = _spmAnchorBoardSideField != null ? Convert.ToInt32(_spmAnchorBoardSideField.GetValue(item)) : 0;
                Vector3 pos = _spmAnchorPositionField?.GetValue(item) is Vector3 pv ? pv : Vector3.zero;
                Vector3 scl = _spmAnchorScaleField?.GetValue(item) is Vector3 sv ? sv : new Vector3(baseScale, 1f, baseScale);
                slots.Add(new SkillAnchorBaselineSlot { BoardSide = side, Position = pos, Scale = scl });

                if (side == 0)
                {
                    if (!hasLeft)
                    {
                        lb = new SkillBoardSideBounds { MinX = pos.x, MaxX = pos.x, MinZ = pos.z, MaxZ = pos.z, Y = pos.y };
                        hasLeft = true;
                    }
                    else
                    {
                        if (pos.x < lb.MinX) lb.MinX = pos.x;
                        if (pos.x > lb.MaxX) lb.MaxX = pos.x;
                        if (pos.z < lb.MinZ) lb.MinZ = pos.z;
                        if (pos.z > lb.MaxZ) lb.MaxZ = pos.z;
                    }
                }
                else
                {
                    if (!hasRight)
                    {
                        rb = new SkillBoardSideBounds { MinX = pos.x, MaxX = pos.x, MinZ = pos.z, MaxZ = pos.z, Y = pos.y };
                        hasRight = true;
                    }
                    else
                    {
                        if (pos.x < rb.MinX) rb.MinX = pos.x;
                        if (pos.x > rb.MaxX) rb.MaxX = pos.x;
                        if (pos.z < rb.MinZ) rb.MinZ = pos.z;
                        if (pos.z > rb.MaxZ) rb.MaxZ = pos.z;
                    }
                }
            }
        }

        var baseline = new SkillPresentationBaseline
        {
            BaseMaxSkills = baseMax,
            BaseColumns = baseCols,
            BaseAnchorScale = baseScale,
            BaseSlots = slots,
            LeftBounds = lb,
            RightBounds = rb,
            CurrentCapacity = baseMax,
            OwnerRef = new WeakReference<UnityEngine.Object>(uo),
        };

        lock (_spmBaselineLock)
        {
            _spmBaselines[key] = baseline;
        }
        return baseline;
    }

    private static void ParentSkillMarkerAnchor(object spm, int boardSide, Transform anchorTransform, int entryIndex)
    {
        if (anchorTransform == null) return;
        if (_spmSetAnchorParentMethod != null && _spmBoardSideEnumType != null)
        {
            try
            {
                object sideEnum = Enum.ToObject(_spmBoardSideEnumType, boardSide);
                _spmSetAnchorParentMethod.Invoke(spm, new[] { sideEnum, (object)anchorTransform, entryIndex });
                return;
            }
            catch { }
        }

        bool isBack = (entryIndex % 2) != 0;
        Transform parent = boardSide == 1
            ? (isBack ? _spmRightBackMarkersField?.GetValue(spm) as Transform : _spmRightFrontMarkersField?.GetValue(spm) as Transform)
            : (isBack ? _spmLeftBackMarkersField?.GetValue(spm) as Transform : _spmLeftFrontMarkersField?.GetValue(spm) as Transform);
        if (parent != null)
        {
            anchorTransform.SetParent(parent, worldPositionStays: false);
        }
    }

    private static object CreateAnchorTransformSettingInstance(int boardSide, Vector3 position, Vector3 scale)
    {
        if (_spmAnchorSettingsType == null || _spmBoardSideEnumType == null) return null;
        var inst = Activator.CreateInstance(_spmAnchorSettingsType, nonPublic: true);
        if (inst == null) return null;
        _spmAnchorBoardSideField?.SetValue(inst, Enum.ToObject(_spmBoardSideEnumType, boardSide));
        _spmAnchorPositionField?.SetValue(inst, position);
        _spmAnchorScaleField?.SetValue(inst, scale);
        return inst;
    }

    private static void ReleaseOrDestroySkillAnchor(GameObject go)
    {
        if (go == null) return;
        go.transform.DetachChildren();
        try
        {
            var poolable = go.GetComponent<TheBazaar.Poolable>();
            if (poolable != null)
            {
                if (!poolable.InPool)
                {
                    go.PoolObject();
                }
                return;
            }
        }
        catch { }
        UnityEngine.Object.Destroy(go);
    }

    private static void ReattachSkillListToMarkers(object spm, List<GameObject> markers, int targetEntryIdx)
    {
        if (spm == null || markers == null || markers.Count == 0) return;
        if (_spmSkillListField?.GetValue(spm) is IList skillList && skillList.Count > 0)
        {
            int curEntryIdx = _spmCurrentSkillEntryIndexField?.GetValue(spm) is int cei ? cei : -1;
            if (curEntryIdx == targetEntryIdx)
            {
                for (int k = 0; k < skillList.Count && k < markers.Count; k++)
                {
                    if (skillList[k] is Component skComp && skComp != null && markers[k] != null)
                    {
                        bool isOverflow = k >= SkillBoardVisibleCap;
                        try { skComp.transform.DOKill(); } catch { }
                        skComp.transform.SetParent(markers[k].transform, worldPositionStays: false);
                        skComp.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                        skComp.transform.localScale = isOverflow ? Vector3.zero : Vector3.one;
                        if (skComp.gameObject != null && skComp.gameObject.activeSelf == isOverflow)
                        {
                            skComp.gameObject.SetActive(!isOverflow);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 同步当前 Entry 下活锚点与 <c>_skillList</c> 的 40 格可视封顶状态：
    /// 前 40 个技能保持原版 4×5 清晰可见；第 41+ 个溢出技能隐藏 3D 展示（锚点与代理均隐藏且缩 0），但完整保留逻辑数据供 +N 总览面板读取。
    /// </summary>
    private static void ApplySkillOverflowVisibility(object spm)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return;
        try
        {
            if (_spmEntriesField?.GetValue(spm) is IList entries && entries.Count > 0)
            {
                int curEntryIdx = _spmCurrentSkillEntryIndexField?.GetValue(spm) is int cei ? cei : (entries.Count - 1);
                curEntryIdx = Math.Clamp(curEntryIdx, 0, entries.Count - 1);
                var entry = entries[curEntryIdx];
                if (entry != null && _spmEntrySkillMarkersField?.GetValue(entry) is List<GameObject> markers)
                {
                    for (int i = 0; i < markers.Count; i++)
                    {
                        var marker = markers[i];
                        if (marker == null) continue;
                        bool isOverflow = i >= SkillBoardVisibleCap;
                        if (isOverflow)
                        {
                            if (marker.transform.localScale != Vector3.zero)
                                marker.transform.localScale = Vector3.zero;
                            if (marker.activeSelf)
                                marker.SetActive(false);
                        }
                        else if (!marker.activeSelf)
                        {
                            marker.SetActive(true);
                        }
                    }
                }
            }

            if (_spmSkillListField?.GetValue(spm) is IList skillList)
            {
                for (int i = 0; i < skillList.Count; i++)
                {
                    if (skillList[i] is not Component comp || comp == null || comp.gameObject == null) continue;
                    bool isOverflow = i >= SkillBoardVisibleCap;
                    if (isOverflow)
                    {
                        if (comp.transform.localScale != Vector3.zero)
                            comp.transform.localScale = Vector3.zero;
                        if (comp.gameObject.activeSelf)
                            comp.gameObject.SetActive(false);
                    }
                    else
                    {
                        if (!comp.gameObject.activeSelf)
                            comp.gameObject.SetActive(true);
                        if (comp.transform.localScale == Vector3.zero)
                            comp.transform.localScale = Vector3.one;
                    }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// 无尽模式 40+ 技能动态扩容守卫（同时覆盖玩家与对手双侧 SkillPresentationManager）：
    ///   - 常规局 <= 40 技能 100% 保持原版 4×5 坐标与缩放；
    ///   - > 40 技能自动将最高档 Entry 扩容至对称紧凑网格（50/60/72/84/98…），同步更新 MaxSkills、
    ///     SkillMarkerTransformSettings 与在场活 SkillMarkers（含跨列 Left/Right 父节点重挂与现有技能代理重排），
    ///     彻底根治 AddSkillTimeline_stopped 越界锁死翻牌、Initialize 截断丢新技能、SlotNotAvailable 拦购买三大缺陷。
    /// </summary>
    private static bool EnsureSkillPresentationCapacity(object spm, int requiredCount, bool allowShrinkToBaseline)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return false;
        if (_spmEntriesField == null || _spmEntryMaxSkillsField == null || _spmEntryTransformSettingsField == null || _spmEntrySkillMarkersField == null)
            return false;

        try
        {
            if (_spmEntriesField.GetValue(spm) is not IList entries || entries.Count == 0)
                return false;

            int lastIdx = entries.Count - 1;
            var lastEntry = entries[lastIdx];
            if (lastEntry == null) return false;

            var baseline = GetOrCaptureSkillBaseline(spm, lastEntry);
            if (baseline == null) return false;

            int curMax = _spmEntryMaxSkillsField.GetValue(lastEntry) is int m && m > 0 ? m : baseline.BaseMaxSkills;
            var transformSettings = _spmEntryTransformSettingsField.GetValue(lastEntry) as IList;
            var markers = _spmEntrySkillMarkersField.GetValue(lastEntry) as List<GameObject>;
            if (transformSettings == null || markers == null) return false;

            // 1. 回缩至原版 40 格基线（仅在 Initialize 重建且 <= BaseMaxSkills 时执行）
            if (allowShrinkToBaseline && requiredCount <= baseline.BaseMaxSkills && baseline.CurrentCapacity > baseline.BaseMaxSkills)
            {
                _spmEntryMaxSkillsField.SetValue(lastEntry, baseline.BaseMaxSkills);
                _spmEntryNumColsField?.SetValue(lastEntry, baseline.BaseColumns);
                _spmEntryAnchorScaleField?.SetValue(lastEntry, baseline.BaseAnchorScale);

                if (baseline.BaseSlots.Count > 0)
                {
                    transformSettings.Clear();
                    for (int i = 0; i < baseline.BaseSlots.Count; i++)
                    {
                        var s = baseline.BaseSlots[i];
                        var item = CreateAnchorTransformSettingInstance(s.BoardSide, s.Position, s.Scale);
                        if (item != null) transformSettings.Add(item);
                    }
                }

                // 清理超出原版上限的动态锚点前先脱离子代理并优先归池（对齐原版 CleanUpOldAnchors）
                if (markers.Count > baseline.BaseMaxSkills)
                {
                    for (int i = markers.Count - 1; i >= baseline.BaseMaxSkills; i--)
                    {
                        var go = markers[i];
                        markers.RemoveAt(i);
                        ReleaseOrDestroySkillAnchor(go);
                    }
                }

                if (markers.Count > 0 && baseline.BaseSlots.Count >= markers.Count)
                {
                    for (int i = 0; i < markers.Count; i++)
                    {
                        if (markers[i] == null)
                        {
                            markers[i] = new GameObject("SkillMarker_" + (i + 1).ToString("D2"));
                        }
                        var go = markers[i];
                        var s = baseline.BaseSlots[i];
                        ParentSkillMarkerAnchor(spm, s.BoardSide, go.transform, lastIdx);
                        go.transform.localPosition = s.Position;
                        go.transform.localRotation = Quaternion.identity;
                        go.transform.localScale = s.Scale;
                        go.transform.SetSiblingIndex(i);
                    }
                }

                baseline.CurrentCapacity = baseline.BaseMaxSkills;
                return true;
            }

            int effectiveRequired = Math.Min(requiredCount, SkillBoardMaxDynamicCapacity);
            bool hasNullMarker = false;
            for (int i = 0; i < markers.Count; i++)
            {
                if (markers[i] == null)
                {
                    hasNullMarker = true;
                    break;
                }
            }
            // 原版 SpawnSkillAnchors 要求 SkillMarkers.Count == SkillMarkerTransformSettings.Count，不等即整批翻倍追加并越界
            bool markersNeedRepair = markers.Count > 0 && (markers.Count != transformSettings.Count || hasNullMarker);

            bool capacitySufficient = effectiveRequired <= curMax && transformSettings.Count >= effectiveRequired;
            if (capacitySufficient && !markersNeedRepair)
            {
                return true;
            }

            // 若当前容量与 transformSettings 已满足需求（含 <=40 常规局）但活锚点数量失配或存在空洞，就地精准对齐锚点不触发多余扩容
            if (capacitySufficient && markersNeedRepair)
            {
                int targetCount = transformSettings.Count;
                for (int i = 0; i < markers.Count; i++)
                {
                    if (markers[i] == null)
                    {
                        markers[i] = new GameObject("SkillMarker_" + (i + 1).ToString("D2"));
                    }
                }
                while (markers.Count < targetCount)
                {
                    int newIndex = markers.Count;
                    markers.Add(new GameObject("SkillMarker_" + (newIndex + 1).ToString("D2")));
                }
                while (markers.Count > targetCount)
                {
                    int tail = markers.Count - 1;
                    var go = markers[tail];
                    markers.RemoveAt(tail);
                    ReleaseOrDestroySkillAnchor(go);
                }

                for (int i = 0; i < targetCount; i++)
                {
                    var go = markers[i];
                    var cfg = transformSettings[i];
                    if (go == null || cfg == null) continue;
                    int side = _spmAnchorBoardSideField != null ? Convert.ToInt32(_spmAnchorBoardSideField.GetValue(cfg)) : 0;
                    Vector3 pos = _spmAnchorPositionField?.GetValue(cfg) is Vector3 pv ? pv : Vector3.zero;
                    Vector3 scl = _spmAnchorScaleField?.GetValue(cfg) is Vector3 sv ? sv : new Vector3(baseline.BaseAnchorScale, 1f, baseline.BaseAnchorScale);
                    ParentSkillMarkerAnchor(spm, side, go.transform, lastIdx);
                    go.transform.localPosition = pos;
                    go.transform.localRotation = Quaternion.identity;
                    go.transform.localScale = scl;
                    go.transform.SetSiblingIndex(i);
                }
                ReattachSkillListToMarkers(spm, markers, lastIdx);
                return true;
            }

            if (effectiveRequired <= baseline.BaseMaxSkills && !markersNeedRepair)
            {
                return true;
            }

            // Wave173 海量技能栏可视上限改造（对齐 GameModeCatalog.SkillBoardVisibleCap = 40）：
            // 前 40 槽 100% 沿用原版 4×5 清晰坐标与原寸 BaseAnchorScale（严禁再压缩至 0.16f 蚂蚁点）；
            // 第 41+ 槽作为隐藏逻辑占位锚点（Scale = Vector3.zero + SetActive(false)），防原版索引越界并完整保留 _skillList 供「+N · 全部技能」总览读取。
            int visibleCap = Math.Min(Math.Max(1, baseline.BaseMaxSkills), SkillBoardVisibleCap);
            int targetCap = Math.Min(SkillBoardMaxDynamicCapacity, Math.Max(effectiveRequired, curMax));
            if (targetCap < visibleCap) targetCap = visibleCap;

            var newSlots = new List<SkillAnchorBaselineSlot>(targetCap);
            for (int idx = 0; idx < targetCap; idx++)
            {
                if (idx < visibleCap && idx < baseline.BaseSlots.Count)
                {
                    newSlots.Add(baseline.BaseSlots[idx]);
                }
                else
                {
                    newSlots.Add(new SkillAnchorBaselineSlot
                    {
                        BoardSide = 0,
                        Position = new Vector3(0f, -50f, 0f),
                        Scale = Vector3.zero,
                    });
                }
            }

            _spmEntryMaxSkillsField.SetValue(lastEntry, targetCap);
            _spmEntryNumColsField?.SetValue(lastEntry, baseline.BaseColumns);
            _spmEntryAnchorScaleField?.SetValue(lastEntry, baseline.BaseAnchorScale);

            transformSettings.Clear();
            for (int i = 0; i < newSlots.Count; i++)
            {
                var s = newSlots[i];
                var item = CreateAnchorTransformSettingInstance(s.BoardSide, s.Position, s.Scale);
                if (item != null) transformSettings.Add(item);
            }

            // 若当前已有活锚点（局内 40→41+ 动态增量场景），原地补齐/裁剪并保持前 40 原寸可见、41+ 隐藏占位，严格保证 markers.Count == transformSettings.Count
            if (markers.Count > 0)
            {
                for (int i = 0; i < markers.Count; i++)
                {
                    if (markers[i] == null)
                    {
                        markers[i] = new GameObject("SkillMarker_" + (i + 1).ToString("D2"));
                    }
                }
                while (markers.Count < targetCap)
                {
                    int newIndex = markers.Count;
                    var markerGo = new GameObject("SkillMarker_" + (newIndex + 1).ToString("D2"));
                    markers.Add(markerGo);
                }
                while (markers.Count > targetCap)
                {
                    int tail = markers.Count - 1;
                    var go = markers[tail];
                    markers.RemoveAt(tail);
                    ReleaseOrDestroySkillAnchor(go);
                }

                for (int i = 0; i < targetCap; i++)
                {
                    var go = markers[i];
                    var s = newSlots[i];
                    bool isOverflow = i >= visibleCap;
                    ParentSkillMarkerAnchor(spm, s.BoardSide, go.transform, lastIdx);
                    go.transform.localPosition = s.Position;
                    go.transform.localRotation = Quaternion.identity;
                    go.transform.localScale = isOverflow ? Vector3.zero : s.Scale;
                    go.transform.SetSiblingIndex(i);
                    if (go.activeSelf == isOverflow)
                    {
                        go.SetActive(!isOverflow);
                    }
                }

                ReattachSkillListToMarkers(spm, markers, lastIdx);
            }

            if (targetCap != baseline.CurrentCapacity)
            {
                baseline.CurrentCapacity = targetCap;
                int expCnt = Interlocked.Increment(ref _skillBoardExpandedCount);
                BazaarLauncherPlugin.Log?.LogInfo(
                    $"CompatAuditPatch[EndlessSkillGuard]: 技能展示栏扩容逻辑槽位 {baseline.BaseMaxSkills} -> {targetCap} (visibleCap={visibleCap}, baseScale={baseline.BaseAnchorScale:F3}, req={requiredCount}, liveMarkers={markers.Count}, count={expCnt})");
            }

            return true;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.EnsureSkillPresentationCapacity: " + ex.Message);
            return false;
        }
    }

    private static void EnsureSkillProxiesVisible(object spm)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return;
        try
        {
            ApplySkillOverflowVisibility(spm);
            if (_spmCurrentSkillField?.GetValue(spm) is Component curComp && curComp != null)
            {
                int targetIdx = _spmTargetIndexField?.GetValue(spm) is int ti ? ti : 0;
                bool isOverflow = targetIdx >= SkillBoardVisibleCap;
                if (isOverflow)
                {
                    if (curComp.transform.localScale != Vector3.zero)
                        curComp.transform.localScale = Vector3.zero;
                    if (curComp.gameObject.activeSelf)
                        curComp.gameObject.SetActive(false);
                }
                else
                {
                    if (!curComp.gameObject.activeSelf)
                        curComp.gameObject.SetActive(true);
                    if (curComp.transform.localScale == Vector3.zero)
                        curComp.transform.localScale = Vector3.one;
                }
            }
        }
        catch { }
    }

    private static void TryStopPlayableDirectorSafe(object director)
    {
        if (director is UnityEngine.Object dirUo && dirUo != null)
        {
            _directorStopMethod ??= director.GetType().GetMethod("Stop", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            try { _directorStopMethod?.Invoke(director, null); } catch { }
        }
    }

    /// <summary>
    /// 在抑制 AddSkillTimeline_stopped 执行时，仍先退订 PlayableDirector.stopped 上当前 spm 的 AddSkillTimeline_stopped 委托，
    /// 对齐原版 SkillPresentationManager.cs:549，严防下一次 Add() 再次 += 导致回调叠挂、双插技能分身与二次 SetResult。
    /// </summary>
    private static void UnsubscribeAddSkillTimelineStoppedSafe(object spm, object director)
    {
        if (spm == null || director == null || _spmAddTimelineStoppedMethod == null) return;
        try
        {
            _directorStoppedEvent ??= director.GetType().GetEvent("stopped", BindingFlags.Public | BindingFlags.Instance);
            if (_directorStoppedEvent != null && _directorStoppedEvent.EventHandlerType != null)
            {
                var del = Delegate.CreateDelegate(_directorStoppedEvent.EventHandlerType, spm, _spmAddTimelineStoppedMethod, throwOnBindFailure: false);
                if (del != null)
                {
                    _directorStoppedEvent.RemoveEventHandler(director, del);
                }
            }
        }
        catch { }
    }

    private static bool IsGamePausedForWatchdogSafe()
    {
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            bool paused = Time.timeScale <= 0.001f;
            _lastObservedGamePaused = paused;
            return paused;
        }
        return _lastObservedGamePaused;
    }

    /// <summary>
    /// 当 AddSkillTimeline_stopped 异常或 Add() 动画超过 4.5s（非暂停态）未完成时，在主线程安全兜底完成入栏与解锁，
    /// 同步停掉 AddSkillTimeline 与翻板 Timeline，校验 _addComplete 仍属本次 Add() 并替换防迟到 SetResult 抛 InvalidOperationException。
    /// </summary>
    private static void ForceCompletePendingSkillAddOnMain(
        object spm,
        string reason,
        TaskCompletionSource<bool> expectedAddComplete = null)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return;
        try
        {
            var curTcs = _spmAddCompleteField?.GetValue(spm) as TaskCompletionSource<bool>;
            if (expectedAddComplete != null)
            {
                if (!ReferenceEquals(curTcs, expectedAddComplete) || expectedAddComplete.Task.IsCompleted)
                {
                    return;
                }
            }

            // 先停全部相关 Timeline（含升档翻板 _frontToBackTimeline / _backToFrontTimeline），并屏蔽 Stop() 同步回调重入
            bool prevSuppress = _suppressingSkillTimelineStop;
            _suppressingSkillTimelineStop = true;
            try
            {
                if (_spmEntriesField?.GetValue(spm) is IList entries && entries.Count > 0)
                {
                    int entryIdx = _spmCurrentSkillEntryIndexField?.GetValue(spm) is int cei ? cei : (entries.Count - 1);
                    entryIdx = Math.Clamp(entryIdx, 0, entries.Count - 1);
                    var entry = entries[entryIdx];
                    if (entry != null)
                    {
                        var addDir = _spmEntryAddTimelineField?.GetValue(entry);
                        UnsubscribeAddSkillTimelineStoppedSafe(spm, addDir);
                        TryStopPlayableDirectorSafe(addDir);
                    }
                }
                TryStopPlayableDirectorSafe(_spmFrontToBackTimelineField?.GetValue(spm));
                TryStopPlayableDirectorSafe(_spmBackToFrontTimelineField?.GetValue(spm));
            }
            finally
            {
                _suppressingSkillTimelineStop = prevSuppress;
            }

            if (_spmEntriesField?.GetValue(spm) is IList entries2 && entries2.Count > 0)
            {
                var skillList = _spmSkillListField?.GetValue(spm) as IList;
                var curSkill = _spmCurrentSkillField?.GetValue(spm);
                if (skillList != null)
                {
                    if (curSkill is Component curComp && curComp != null && !skillList.Contains(curSkill))
                    {
                        int targetIdx = _spmTargetIndexField?.GetValue(spm) is int ti ? ti : skillList.Count;
                        targetIdx = Math.Clamp(targetIdx, 0, skillList.Count);
                        skillList.Insert(targetIdx, curSkill);
                    }

                    EnsureSkillPresentationCapacity(spm, skillList.Count, allowShrinkToBaseline: false);

                    // 重新读取当前 entry 的 SkillMarkers
                    int curIdx = _spmCurrentSkillEntryIndexField?.GetValue(spm) is int cei2 ? cei2 : (entries2.Count - 1);
                    curIdx = Math.Clamp(curIdx, 0, entries2.Count - 1);
                    var curEntry = entries2[curIdx];
                    var markers = curEntry != null ? _spmEntrySkillMarkersField?.GetValue(curEntry) as List<GameObject> : null;
                    if (markers != null && markers.Count > 0)
                    {
                        for (int i = 0; i < skillList.Count; i++)
                        {
                            if (skillList[i] is Component sc && sc != null)
                            {
                                bool isOverflow = i >= SkillBoardVisibleCap;
                                var markerGo = markers[Math.Min(i, markers.Count - 1)];
                                if (markerGo != null)
                                {
                                    sc.transform.SetParent(markerGo.transform, worldPositionStays: false);
                                    sc.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                                    sc.transform.localScale = isOverflow ? Vector3.zero : Vector3.one;
                                }
                                if (sc.gameObject.activeSelf == isOverflow)
                                    sc.gameObject.SetActive(!isOverflow);
                            }
                        }
                    }
                }
            }

            EnsureSkillProxiesVisible(spm);

            if (curTcs != null && !curTcs.Task.IsCompleted)
            {
                curTcs.TrySetResult(true);
                // 替换为全新占位 TCS：既唤醒已 await curTcs.Task 的 Add()，又防止正在 await SetupSkillAnchors 的 async void SkillTransitionComplete 迟到调 _addComplete.SetResult(true) 抛 InvalidOperationException
                try { _spmAddCompleteField?.SetValue(spm, new TaskCompletionSource<bool>()); } catch { }
            }
            ResetSkillBoardUpdatingFlag(spm);
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[EndlessSkillGuard]: 已完成技能入栏兜底收口 (reason={reason})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch.ForceCompletePendingSkillAddOnMain({reason}): {ex.Message}");
            try
            {
                if (_spmAddCompleteField?.GetValue(spm) is TaskCompletionSource<bool> tcs
                    && (expectedAddComplete == null || ReferenceEquals(tcs, expectedAddComplete))
                    && !tcs.Task.IsCompleted)
                {
                    tcs.TrySetResult(true);
                    try { _spmAddCompleteField?.SetValue(spm, new TaskCompletionSource<bool>()); } catch { }
                }
                ResetSkillBoardUpdatingFlag(spm);
            }
            catch { }
        }
    }

    private static bool IsDirectorPlayingSafe(object director)
    {
        if (director is not UnityEngine.Object dirUo || dirUo == null) return false;
        try
        {
            _directorStateProp ??= director.GetType().GetProperty("state", BindingFlags.Public | BindingFlags.Instance);
            var st = _directorStateProp?.GetValue(director);
            return st != null && string.Equals(st.ToString(), "Playing", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool IsAnySkillTimelinePlaying(object spm)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            if (IsDirectorPlayingSafe(_spmFrontToBackTimelineField?.GetValue(spm))
                || IsDirectorPlayingSafe(_spmBackToFrontTimelineField?.GetValue(spm)))
            {
                return true;
            }
            if (_spmEntriesField?.GetValue(spm) is IList entries && entries.Count > 0)
            {
                int idx = _spmCurrentSkillEntryIndexField?.GetValue(spm) is int cei ? cei : (entries.Count - 1);
                idx = Math.Clamp(idx, 0, entries.Count - 1);
                var entry = entries[idx];
                if (entry != null && IsDirectorPlayingSafe(_spmEntryAddTimelineField?.GetValue(entry)))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// B004：计算 40+ 扩容态下在 targetIndex 插入新技能（或升级重排）时，当前 _skillList[existingIndex] 应平滑移动至的目标锚点序号。
    /// </summary>
    internal static int ComputeOverflowShiftDestinationIndex(int existingIndex, int targetIndex)
    {
        return existingIndex < targetIndex ? existingIndex : existingIndex + 1;
    }

    /// <summary>
    /// B004 根治：原版 AddSkillFortyTimeline 仅有 Skill00..Skill38 共 39 条 MarkerMovementTrack；
    /// 当 _skillList.Count >= 39 或最高档 MaxSkills > 40 时，静音全部 Skill00..Skill38 截断轨道（保留 CurrentSkill 揭示演出与 stopped 回调），
    /// 并以统一 DOTween 对全部受影响技能（含 39+ 槽位，兼容 Add 与 UpdateCard）执行零碰撞平滑移位，彻底消除重叠与收尾瞬间乱跳。
    /// </summary>
    private static void SkillPresentationConfigureTimelinePostfix(object __instance, int targetIndex)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            if (_spmEntriesField?.GetValue(__instance) is not IList entries || entries.Count == 0) return;

            int lastIdx = entries.Count - 1;
            int curEntryIdx = _spmCurrentSkillEntryIndexField?.GetValue(__instance) is int cei ? cei : 0;
            if (curEntryIdx != lastIdx) return;

            var lastEntry = entries[lastIdx];
            if (lastEntry == null) return;

            var skillList = _spmSkillListField?.GetValue(__instance) as IList;
            if (skillList == null || skillList.Count == 0) return;

            int curMax = _spmEntryMaxSkillsField?.GetValue(lastEntry) is int m ? m : 40;
            // 常规局（<=38 技能且未扩容）100% 保持原版 Timeline 移位，零开销早退
            if (skillList.Count < 39 && curMax <= 40) return;

            var markers = _spmEntrySkillMarkersField?.GetValue(lastEntry) as List<GameObject>;
            if (markers == null || markers.Count < skillList.Count + 1)
            {
                EnsureSkillPresentationCapacity(__instance, skillList.Count + 1, allowShrinkToBaseline: false);
                markers = _spmEntrySkillMarkersField?.GetValue(lastEntry) as List<GameObject>;
            }
            if (markers == null || markers.Count == 0) return;

            float shiftDuration = 0.28f;
            var addDirector = _spmEntryAddTimelineField?.GetValue(lastEntry);
            if (addDirector is UnityEngine.Object dirUo && dirUo != null)
            {
                var dirType = addDirector.GetType();
                _directorPlayableAssetProp ??= dirType.GetProperty("playableAsset", BindingFlags.Public | BindingFlags.Instance);
                _directorClearBindingMethod ??= dirType.GetMethod("ClearGenericBinding", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(UnityEngine.Object) }, null);

                var timelineAsset = _directorPlayableAssetProp?.GetValue(addDirector);
                if (timelineAsset != null)
                {
                    var tlType = timelineAsset.GetType();
                    _timelineOutputTrackCountProp ??= tlType.GetProperty("outputTrackCount", BindingFlags.Public | BindingFlags.Instance);
                    _timelineGetOutputTrackMethod ??= tlType.GetMethod("GetOutputTrack", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
                    _timelineDurationProp ??= tlType.GetProperty("duration", BindingFlags.Public | BindingFlags.Instance);

                    if (_timelineDurationProp?.GetValue(timelineAsset) is double dDur && double.IsFinite(dDur) && dDur > 0.05)
                    {
                        shiftDuration = Mathf.Clamp((float)dDur * 0.85f, 0.20f, 0.42f);
                    }

                    int trackCount = _timelineOutputTrackCountProp?.GetValue(timelineAsset) is int tc ? tc : 0;
                    for (int i = 0; i < trackCount; i++)
                    {
                        var trackObj = _timelineGetOutputTrackMethod?.Invoke(timelineAsset, new object[] { i });
                        if (trackObj is not UnityEngine.Object trackUo || trackUo == null) continue;
                        string trackName = trackUo.name ?? string.Empty;
                        if (trackName.Length >= 5 && trackName.StartsWith("Skill", StringComparison.Ordinal))
                        {
                            try { _directorClearBindingMethod?.Invoke(addDirector, new object[] { trackUo }); } catch { }
                            _trackMutedProp ??= trackObj.GetType().GetProperty("muted", BindingFlags.Public | BindingFlags.Instance);
                            try { _trackMutedProp?.SetValue(trackObj, true); } catch { }
                        }
                    }
                }
            }

            int movedCount = 0;
            for (int i = 0; i < skillList.Count; i++)
            {
                if (skillList[i] is not Component skComp || skComp == null) continue;
                int destIdx = ComputeOverflowShiftDestinationIndex(i, targetIndex);
                if (destIdx < 0 || destIdx >= markers.Count) continue;
                if (destIdx >= SkillBoardVisibleCap)
                {
                    try { ShortcutExtensions.DOKill(skComp.transform); } catch { }
                    skComp.transform.localScale = Vector3.zero;
                    if (skComp.gameObject.activeSelf) skComp.gameObject.SetActive(false);
                    continue;
                }
                var destMarker = markers[destIdx];
                if (destMarker == null) continue;

                try { ShortcutExtensions.DOKill(skComp.transform); } catch { }
                Vector3 destWorld = destMarker.transform.position;
                if ((skComp.transform.position - destWorld).sqrMagnitude > 1e-5f)
                {
                    ShortcutExtensions.DOMove(skComp.transform, destWorld, shiftDuration).SetEase(Ease.OutQuad);
                    movedCount++;
                }
            }

            if (movedCount > 0)
            {
                int cnt = Interlocked.Increment(ref _skillOverflowTimelineShiftedCount);
                if (cnt == 1 || cnt <= 5 || cnt % 20 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[B004]: 40+ 技能扩容态已屏蔽 39 轨截断动画，改用统一 DOTween 平滑移位 {movedCount} 个技能 (targetIdx={targetIndex}, count={skillList.Count}, total={cnt})");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SkillPresentationConfigureTimelinePostfix: " + ex.Message);
        }
    }

    private static void SkillPresentationGetNewPosPrefix(object __instance, object card)
    {
        try
        {
            // B004 防中途改锚点抖动：若当前已有技能入栏/翻板 Timeline 正在播，延后至 AddPrefix 落地再扩容，避免 MarkerMovementBehaviour 中途偏移
            if (IsAnySkillTimelinePlaying(__instance))
            {
                return;
            }

            int curCount = GetSkillListCount(__instance);
            bool alreadyInLookup = false;
            if (card != null
                && _spmSkillProxyLookupField?.GetValue(__instance) is IDictionary lookup
                && GameInspector.GetMember(card, "TemplateId") is Guid tplId
                && tplId != Guid.Empty)
            {
                alreadyInLookup = lookup.Contains(tplId);
            }
            // 融合/升级现有技能不增加技能总数，保持 <=40 原版 4×5 布局；仅新增第 41+ 个技能才提前扩容
            int required = alreadyInLookup ? curCount : (curCount + 1);
            if (required > 40)
            {
                EnsureSkillPresentationCapacity(__instance, required, allowShrinkToBaseline: false);
            }
        }
        catch { }
    }

    private static void SkillPresentationEnsureCapacityCurrentPrefix(object __instance)
    {
        try
        {
            int curCount = GetSkillListCount(__instance);
            if (curCount > 40)
            {
                EnsureSkillPresentationCapacity(__instance, curCount, allowShrinkToBaseline: false);
            }
        }
        catch { }
    }

    private static void SkillPresentationSlotNotAvailablePostfix(object __instance, ref bool __result)
    {
        if (!__result) return;
        try
        {
            int curCount = GetSkillListCount(__instance);
            if (curCount < SkillBoardMaxDynamicCapacity)
            {
                EnsureSkillPresentationCapacity(__instance, curCount + 1, allowShrinkToBaseline: false);
                __result = false;
            }
        }
        catch { }
    }

    private static bool SkillPresentationAddTimelineStoppedPrefix(object __instance, object __0)
    {
        if (_suppressingSkillTimelineStop)
        {
            UnsubscribeAddSkillTimelineStoppedSafe(__instance, __0);
            return false;
        }
        try
        {
            int curCount = GetSkillListCount(__instance);
            if (curCount >= 24)
            {
                EnsureSkillPresentationCapacity(__instance, curCount + 1, allowShrinkToBaseline: false);
            }
        }
        catch { }
        return true;
    }

    private static void SkillPresentationAddTimelineStoppedPostfix(object __instance)
    {
        try
        {
            if (__instance != null && !(__instance is UnityEngine.Object uo && uo == null)
                && _spmSkillListField?.GetValue(__instance) is IList skillList)
            {
                // B004 & Wave173 收尾对齐：终止残留补间，前 40 槽复位 localScale = Vector3.one，第 41+ 槽隐藏
                for (int i = 0; i < skillList.Count; i++)
                {
                    if (skillList[i] is Component comp && comp != null)
                    {
                        bool isOverflow = i >= SkillBoardVisibleCap;
                        try { comp.transform.DOKill(); } catch { }
                        comp.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                        comp.transform.localScale = isOverflow ? Vector3.zero : Vector3.one;
                        if (comp.gameObject != null && comp.gameObject.activeSelf == isOverflow)
                        {
                            comp.gameObject.SetActive(!isOverflow);
                        }
                    }
                }
            }
        }
        catch { }
        EnsureSkillProxiesVisible(__instance);
    }

    private static Exception SkillPresentationAddTimelineStoppedFinalizer(object __instance, Exception __exception)
    {
        if (__exception == null) return null;
        int cnt = Interlocked.Increment(ref _skillTimelineBoundsGuardedCount);
        BazaarLauncherPlugin.Log?.LogWarning(
            $"CompatAuditPatch[EndlessSkillGuard]: 拦截 AddSkillTimeline_stopped 异常防 _addComplete 永锁 (count={cnt}): {__exception.GetType().Name}: {__exception.Message}");
        ForceCompletePendingSkillAddOnMain(__instance, "AddSkillTimeline_stopped.Finalizer");
        return null;
    }

    private static bool SkillPresentationTransitionCompletePrefix(object __instance)
    {
        if (_suppressingSkillTimelineStop) return false;
        try
        {
            if (_spmAddCompleteField?.GetValue(__instance) is TaskCompletionSource<bool> tcs && tcs.Task.IsCompleted)
            {
                return false;
            }
        }
        catch { }
        return true;
    }

    private static Exception SkillPresentationTransitionCompleteFinalizer(object __instance, Exception __exception)
    {
        if (__exception == null) return null;
        int cnt = Interlocked.Increment(ref _skillTimelineBoundsGuardedCount);
        BazaarLauncherPlugin.Log?.LogWarning(
            $"CompatAuditPatch[EndlessSkillGuard]: 拦截 SkillTransitionComplete 异常防崩溃/锁板 (count={cnt}): {__exception.GetType().Name}: {__exception.Message}");
        ForceCompletePendingSkillAddOnMain(__instance, "SkillTransitionComplete.Finalizer");
        return null;
    }

    private static bool IsSkillBoardUpdating(object spm)
    {
        if (spm == null || _spmIsUpdatingSkillBoardProp == null) return false;
        try
        {
            return _spmIsUpdatingSkillBoardProp.GetValue(spm) is bool b && b;
        }
        catch { return false; }
    }

    private static void ResetSkillBoardUpdatingFlag(object spm)
    {
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return;
        try
        {
            if (!IsSkillBoardUpdating(spm)) return;
            if (_spmIsUpdatingSkillBoardSetter != null)
            {
                _spmIsUpdatingSkillBoardSetter.Invoke(spm, new object[] { false });
            }
            else if (_spmIsUpdatingSkillBoardBackingField != null)
            {
                _spmIsUpdatingSkillBoardBackingField.SetValue(spm, false);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ResetSkillBoardUpdatingFlag: " + ex.Message);
        }
    }

    private static bool SkillPresentationAddPrefix(object __instance, object card, ref Task __result)
    {
        bool skipOrAlreadyUpdating = false;
        Guid tplId = Guid.Empty;
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || card == null)
            {
                skipOrAlreadyUpdating = true;
                __result = Task.CompletedTask;
                (_spmAddCallCtxStack ??= new Stack<SkillAddCallCtx>(2)).Push(new SkillAddCallCtx(true, Guid.Empty));
                return false;
            }

            tplId = GameInspector.GetMember(card, "TemplateId") is Guid g ? g : Guid.Empty;
            string instIdStr = GameInspector.GetMember(card, "InstanceId")?.ToString() ?? "";

            // P1-11：幂等判重（同时核验 _skillProxyLookup[TemplateId] 与 _skillList 中的 InstanceId/TemplateId），
            // 同键已存在则安全跳过或原地更新，彻底杜绝先实例化挂载再抛 ArgumentException 引发技能分身爆炸
            object existingProxy = null;
            if (tplId != Guid.Empty && _spmSkillProxyLookupField?.GetValue(__instance) is IDictionary lookup && lookup.Contains(tplId))
            {
                existingProxy = lookup[tplId];
            }

            if (existingProxy == null && _spmSkillListField?.GetValue(__instance) is IList skillList)
            {
                for (int i = 0; i < skillList.Count; i++)
                {
                    var item = skillList[i];
                    if (item == null || (item is UnityEngine.Object iuo && iuo == null)) continue;
                    string itemInstId = GameInspector.GetMember(item, "InstanceId")?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(instIdStr) && string.Equals(itemInstId, instIdStr, StringComparison.Ordinal))
                    {
                        existingProxy = item;
                        break;
                    }
                    var proxyCard = GameInspector.GetMember(item, "Card");
                    if (tplId != Guid.Empty && GameInspector.GetMember(proxyCard, "TemplateId") is Guid pt && pt == tplId)
                    {
                        existingProxy = item;
                        break;
                    }
                }
            }

            if (existingProxy != null || (tplId != Guid.Empty && _spmSkillProxyLookupField?.GetValue(__instance) is IDictionary lkp2 && lkp2.Contains(tplId)))
            {
                int dupCnt = Interlocked.Increment(ref _skillDuplicateSkippedCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P1-11]: 幂等拦截重复技能进入 SkillPresentationManager.Add (tpl={tplId}, inst={instIdStr}, count={dupCnt})，防止重复键异常与技能分身克隆");

                // 若同技能品阶已变化且当前技能栏空闲，安全走 UpdateCard 刷新视觉而不触发重复 Add
                bool tierChanged = existingProxy != null
                    && !(existingProxy is UnityEngine.Object euo && euo == null)
                    && GameInspector.GetMember(card, "Tier") is ETier newTier
                    && GameInspector.GetMember(existingProxy, "Tier") is ETier oldTier
                    && newTier != oldTier;
                if (tierChanged && !IsSkillBoardUpdating(__instance) && _spmUpdateCardMethod != null)
                {
                    try
                    {
                        if (_spmUpdateCardMethod.Invoke(__instance, new[] { card }) is Task updTask)
                        {
                            __result = WrapSafeSkillUpdateTask(updTask, __instance);
                            skipOrAlreadyUpdating = true;
                            (_spmAddCallCtxStack ??= new Stack<SkillAddCallCtx>(2)).Push(new SkillAddCallCtx(true, tplId));
                            return false;
                        }
                    }
                    catch { }
                }

                skipOrAlreadyUpdating = true;
                __result = Task.CompletedTask;
                (_spmAddCallCtxStack ??= new Stack<SkillAddCallCtx>(2)).Push(new SkillAddCallCtx(true, tplId));
                return false;
            }

            // 无尽模式 40+ 技能动态扩容：进入 Add() 前确保最高档容量与活 SkillMarkers >= _skillList.Count + 1
            int curCount = GetSkillListCount(__instance);
            if (curCount >= 24)
            {
                EnsureSkillPresentationCapacity(__instance, curCount + 1, allowShrinkToBaseline: false);
            }

            skipOrAlreadyUpdating = IsSkillBoardUpdating(__instance);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SkillPresentationAddPrefix: " + ex.Message);
        }

        if (!skipOrAlreadyUpdating)
        {
            Interlocked.Increment(ref _activeSkillAddCount);
        }
        (_spmAddCallCtxStack ??= new Stack<SkillAddCallCtx>(2)).Push(new SkillAddCallCtx(skipOrAlreadyUpdating, tplId));
        return true;
    }

    private static async Task WrapSafeSkillUpdateTask(Task inner, object spm)
    {
        try
        {
            await inner;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: 重复技能转 UpdateCard 异常已拦截: {ex.Message}");
        }
        finally
        {
            PostToMainThread(() => ResetSkillBoardUpdatingFlag(spm));
        }
    }

    private static Exception SkillPresentationAddFinalizer(object __instance, Exception __exception, ref Task __result)
    {
        var callCtx = (_spmAddCallCtxStack != null && _spmAddCallCtxStack.Count > 0)
            ? _spmAddCallCtxStack.Pop()
            : new SkillAddCallCtx(false, Guid.Empty);
        bool skipOrAlreadyUpdating = callCtx.Skip;

        if (skipOrAlreadyUpdating)
            return __exception;

        TaskCompletionSource<bool> expectedAddComplete = null;
        try { expectedAddComplete = _spmAddCompleteField?.GetValue(__instance) as TaskCompletionSource<bool>; } catch { }

        if (__exception != null)
        {
            DecrementActiveSkillAddCount();
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: SkillPresentationManager.Add 同步异常已兜底归零 IsUpdatingSkillBoard: {__exception.Message}");
            ForceCompletePendingSkillAddOnMain(__instance, "AddSyncException", expectedAddComplete);
            __result = Task.CompletedTask;
            return null;
        }

        if (__result == null)
        {
            DecrementActiveSkillAddCount();
            ResetSkillBoardUpdatingFlag(__instance);
            __result = Task.CompletedTask;
            return null;
        }

        if (__result.IsCompleted)
        {
            DecrementActiveSkillAddCount();
            if (__result.IsFaulted)
            {
                var innerEx = __result.Exception?.GetBaseException();
                BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: SkillPresentationManager.Add 同步 Fault 已兜底归零 IsUpdatingSkillBoard: {innerEx?.Message}");
                __result = Task.CompletedTask;
            }
            ResetSkillBoardUpdatingFlag(__instance);
            return null;
        }

        __result = WrapSkillPresentationAddTask(__result, __instance, expectedAddComplete, callCtx.TemplateId);
        return null;
    }

    private static void DecrementActiveSkillAddCount()
    {
        if (Interlocked.Decrement(ref _activeSkillAddCount) < 0)
        {
            Interlocked.Exchange(ref _activeSkillAddCount, 0);
        }
    }

    private static bool HasSkillEnteredAnimationPhaseOnMain(
        object spm,
        TaskCompletionSource<bool> expectedAddComplete,
        Guid cardTemplateId,
        out bool stillOwnsAddComplete)
    {
        stillOwnsAddComplete = false;
        if (spm == null || (spm is UnityEngine.Object uo && uo == null)) return false;
        try
        {
            var curTcs = _spmAddCompleteField?.GetValue(spm) as TaskCompletionSource<bool>;
            if (expectedAddComplete != null)
            {
                if (!ReferenceEquals(curTcs, expectedAddComplete) || expectedAddComplete.Task.IsCompleted)
                {
                    return false;
                }
            }
            stillOwnsAddComplete = true;

            if (cardTemplateId != Guid.Empty && _spmSkillProxyLookupField?.GetValue(spm) is IDictionary lookup)
            {
                return lookup.Contains(cardTemplateId);
            }
            return _spmCurrentSkillField?.GetValue(spm) is Component c && c != null;
        }
        catch
        {
            return true;
        }
    }

    private static async Task WrapSkillPresentationAddTask(
        Task inner,
        object spm,
        TaskCompletionSource<bool> expectedAddComplete,
        Guid cardTemplateId)
    {
        try
        {
            const int pollStepMs = 250;
            int activeElapsedMs = 0;
            int hardCeilingMs = SkillAddTimeoutWatchdogMs * 3;

            while (!inner.IsCompleted)
            {
                var delayTask = Task.Delay(pollStepMs);
                var finished = await Task.WhenAny(inner, delayTask);
                if (finished == inner)
                {
                    await inner;
                    return;
                }

                // 游戏暂停态（ESC/F8，Time.timeScale <= 0.001f）顺延计时，绝不误杀在途 Timeline
                if (IsGamePausedForWatchdogSafe())
                {
                    continue;
                }

                activeElapsedMs += pollStepMs;
                if (activeElapsedMs < SkillAddTimeoutWatchdogMs)
                {
                    continue;
                }

                // 在主线程核对 _addComplete 仍为本次 Add() 创建且已过 Addressables 加载进入动画阶段（或达 13.5s 硬上限）
                bool shouldForce = false;
                bool stillOwned = true;
                var probeDone = new TaskCompletionSource<bool>();
                PostToMainThread(() =>
                {
                    try
                    {
                        bool inAnimPhase = HasSkillEnteredAnimationPhaseOnMain(spm, expectedAddComplete, cardTemplateId, out stillOwned);
                        shouldForce = stillOwned && (inAnimPhase || activeElapsedMs >= hardCeilingMs);
                    }
                    finally
                    {
                        probeDone.TrySetResult(true);
                    }
                });
                await Task.WhenAny(probeDone.Task, Task.Delay(300));

                if (!stillOwned)
                {
                    // _addComplete 已被新一次 Add() 替换或已完成，不再越权强解
                    break;
                }

                if (!shouldForce)
                {
                    continue;
                }

                int cnt = Interlocked.Increment(ref _skillAddTimeoutRecoveredCount);
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[EndlessSkillGuard]: SkillPresentationManager.Add 超过 {activeElapsedMs}ms（非暂停态）未完成，强制解冻 _addComplete 防止卡死翻牌 (count={cnt})");
                var tcsDone = new TaskCompletionSource<bool>();
                PostToMainThread(() =>
                {
                    try { ForceCompletePendingSkillAddOnMain(spm, "AddTimeoutWatchdog", expectedAddComplete); }
                    finally { tcsDone.TrySetResult(true); }
                });
                await Task.WhenAny(tcsDone.Task, Task.Delay(600));
                break;
            }

            if (inner.IsCompleted)
            {
                await inner;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-11]: SkillPresentationManager.Add 异步异常已拦截并归零 IsUpdatingSkillBoard: {ex.GetType().Name}: {ex.Message}");
            PostToMainThread(() => ForceCompletePendingSkillAddOnMain(spm, "AddAsyncException", expectedAddComplete));
        }
        finally
        {
            DecrementActiveSkillAddCount();
            PostToMainThread(() => ResetSkillBoardUpdatingFlag(spm));
        }
    }

    private static void PatchCardTooltipCooldownGuard(SafeHarmonyPatcher patcher)
    {
        try
        {
            var ccType = typeof(CardController);
            var updateCdMethod = AccessTools.Method(ccType, "UpdateTooltipCooldown", Type.EmptyTypes);
            if (updateCdMethod != null)
            {
                patcher.TryPatchMethod(
                    updateCdMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CardControllerUpdateTooltipCooldownPrefix)),
                    optional: true,
                    label: "Compat.GameSim.CardController.UpdateTooltipCooldown");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CardTooltipCooldownGuard: " + ex.Message);
        }
    }

    internal static bool ShouldAllowTooltipCooldownUpdate(IDictionary<ECardAttributeType, int> attributes)
    {
        if (attributes == null) return false;
        return attributes.ContainsKey(ECardAttributeType.Cooldown)
            && attributes.ContainsKey(ECardAttributeType.CooldownMax);
    }

    private static bool CardControllerUpdateTooltipCooldownPrefix(CardController __instance)
    {
        try
        {
            var cardData = __instance != null ? __instance.CardData : null;
            var attrs = cardData != null ? cardData.Attributes : null;
            if (!ShouldAllowTooltipCooldownUpdate(attrs))
            {
                Interlocked.Increment(ref _tooltipCooldownKeyGuardedCount);
                return false;
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _tooltipCooldownKeyGuardedCount);
            DiagLog.SwallowOnce("CompatAuditPatch.CardControllerUpdateTooltipCooldownPrefix", ex);
            return false;
        }
        return true;
    }

    private static void SkillPresentationInitializePrefix(object __instance, IList skills)
    {
        try
        {
            if (skills == null) return;
            if (skills.Count > 0)
            {
                var seen = new HashSet<Guid>();
                for (int i = 0; i < skills.Count;)
                {
                    var sk = skills[i];
                    if (sk == null)
                    {
                        skills.RemoveAt(i);
                        continue;
                    }
                    if (GameInspector.GetMember(sk, "Template") == null)
                    {
                        BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch[Wave4]: SkillPresentationManager.Initialize 剔除 Template 为空的脏技能条目，防止初始化 NRE");
                        skills.RemoveAt(i);
                        continue;
                    }
                    if (GameInspector.GetMember(sk, "TemplateId") is Guid tplId && tplId != Guid.Empty)
                    {
                        if (!seen.Add(tplId))
                        {
                            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch[P1-44]: SkillPresentationManager.Initialize 剔除重复 TemplateId ({tplId})");
                            skills.RemoveAt(i);
                            continue;
                        }
                    }
                    i++;
                }
            }

            // 无尽模式 40+ 技能重连保活：在原版 Math.Min(skills.Count, MaxSkills) 截断前自动扩容最高档，
            // 确保第 41+ 个技能（如奥秘之书跨天钻石技能、后期传奇技能）在小退重进后 100% 完整展示不消失；
            // 若回落至 <= 40 技能则自动恢复原版 4×5 布局。
            EnsureSkillPresentationCapacity(__instance, skills.Count, allowShrinkToBaseline: true);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SkillPresentationInitializePrefix: " + ex.Message);
        }
    }

    private static void SkillPresentationInitializePostfix(object __instance, ref Task __result)
    {
        if (__instance == null || __result == null) return;
        __result = ContinueSyncSkillOverflowAfterInitializeAsync(__result, __instance);
    }

    private static async Task ContinueSyncSkillOverflowAfterInitializeAsync(Task innerTask, object spm)
    {
        await innerTask;
        ApplySkillOverflowVisibility(spm);
    }

    private static void SkillPresentationBoardUpdateHandlerPostfix(object __instance)
    {
        if (__instance == null) return;
        ApplySkillOverflowVisibility(__instance);
        var captured = __instance;
        MainThreadDispatcher.Enqueue(() => ApplySkillOverflowVisibility(captured));
    }

    private static void SkillPresentationRemoveSkillsPostfix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            _spmCurrentSkillEntryIndexField?.SetValue(__instance, 0);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L909", diagEx); }
    }

    private static void SkillPresentationSetTempTexturePrefix(object __instance, out Texture2D __state)
    {
        __state = null;
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            __state = _spmTempBoardTextureField?.GetValue(__instance) as Texture2D;
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L920", diagEx); }
    }

    private static void SkillPresentationSetTempTexturePostfix(object __instance, Texture2D __state)
    {
        try
        {
            // 若调用前已存在原始贴图备份，则恢复原备份，避免连续 SetTempBoardTexture 覆写丢失原板贴图
            if (__state != null && __instance != null && !(__instance is UnityEngine.Object uo && uo == null))
            {
                _spmTempBoardTextureField?.SetValue(__instance, __state);
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L933", diagEx); }
    }

    private static bool SkillPresentationResetBoardTexturesPrefix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return false;
            var backup = _spmTempBoardTextureField?.GetValue(__instance) as Texture2D;
            return backup != null;
        }
        catch
        {
            return true;
        }
    }

    private static void SkillPresentationResetBoardTexturesPostfix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            _spmTempBoardTextureField?.SetValue(__instance, null);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L957", diagEx); }
    }

    private static void SkillPresentationSetSkillEntryTexturePostfix(object __instance)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            _spmTempBoardTextureField?.SetValue(__instance, null);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L967", diagEx); }
    }

    // ── 4. CardQuestGroupData：任务条目越界、实例空安全与跨局 _subscribedGroups 泄漏清理 (P2-42) ──

    private static FieldInfo _questSubscribedGroupsField;
    private static MethodInfo _questSubscribedGroupsClearMethod;
    private static FieldInfo[] _cardQuestsDataStaticEventFields;

    internal static void ClearCardQuestSubscribedGroups(string reason)
    {
        try
        {
            if (_questSubscribedGroupsField == null)
            {
                var qType = GameInspector.FindTypeSafe("TheBazaar.CardQuestGroupData", "CardQuestGroupData");
                _questSubscribedGroupsField = qType?.GetField("_subscribedGroups", BindingFlags.NonPublic | BindingFlags.Static);
            }

            var setObj = _questSubscribedGroupsField?.GetValue(null);
            if (setObj != null)
            {
                _questSubscribedGroupsClearMethod ??= setObj.GetType().GetMethod("Clear", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                _questSubscribedGroupsClearMethod?.Invoke(setObj, null);
            }

            // 同步清空 CardQuestsData 的 4 个静态事件（全库仅由 CardQuestGroupData 订阅），彻底释放残留 Card 与委托链
            if (_cardQuestsDataStaticEventFields == null)
            {
                var qdType = GameInspector.FindTypeSafe("TheBazaar.CardQuestsData", "CardQuestsData");
                if (qdType != null)
                {
                    const BindingFlags anyStatic = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
                    var list = new List<FieldInfo>(4);
                    foreach (var evName in new[] { "CombatQuestUpdated", "CombatQuestCompleted", "GameSimQuestUpdated", "GameSimQuestCompleted" })
                    {
                        var f = qdType.GetField(evName, anyStatic);
                        if (f != null && typeof(Delegate).IsAssignableFrom(f.FieldType))
                        {
                            list.Add(f);
                        }
                    }
                    _cardQuestsDataStaticEventFields = list.ToArray();
                }
            }

            if (_cardQuestsDataStaticEventFields != null)
            {
                for (int i = 0; i < _cardQuestsDataStaticEventFields.Length; i++)
                {
                    _cardQuestsDataStaticEventFields[i].SetValue(null, null);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch.ClearCardQuestSubscribedGroups({reason}): {ex.Message}");
        }
    }

    private static Func<object, object> _questGetCardInstanceDelegate;
    private static Func<object, IList> _questGetEntriesDelegate;

    private static void PatchCardQuestGroupData(SafeHarmonyPatcher patcher)
    {
        try
        {
            var t = GameInspector.FindTypeSafe("TheBazaar.CardQuestGroupData");
            if (t == null) return;

            _questGetCardInstanceDelegate = GameInspector.CompileInstanceGetter<object>(t, "_cardInstance");
            _questGetEntriesDelegate = GameInspector.CompileInstanceGetter<IList>(t, "Entries");

            var onComplete = AccessTools.Method(t, "OnQuestCompleted", new[] { typeof(int) });
            if (onComplete != null)
            {
                patcher.TryPatchMethod(onComplete,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(OnQuestCompletedPrefix)),
                    optional: true,
                    label: "Compat.GameSim.CardQuestGroupData.OnQuestCompleted");
            }

            foreach (var name in new[]
            {
                "OnCombatSimQuestProgressChanged",
                "OnCombatSimQuestCompleted",
                "OnGameSimQuestProgressChanged",
                "OnGameSimQuestCompleted",
            })
            {
                var m = AccessTools.Method(t, name);
                if (m != null)
                {
                    patcher.TryPatchMethod(m,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(QuestMessagePrefix)),
                        optional: true,
                        label: $"Compat.GameSim.CardQuestGroupData.{name}");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.CardQuestGroupData: " + ex.Message);
        }
    }

    private static bool OnQuestCompletedPrefix(object __instance, int entryId)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return false;
            var cardInst = _questGetCardInstanceDelegate != null
                ? _questGetCardInstanceDelegate(__instance)
                : GameInspector.GetMember(__instance, "_cardInstance");
            var entries = _questGetEntriesDelegate != null
                ? _questGetEntriesDelegate(__instance)
                : GameInspector.GetMember(__instance, "Entries") as IList;
            if (cardInst == null || entries == null || entryId < 0 || entryId >= entries.Count)
            {
                BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch: ignored out-of-range QuestCompleted entryId={entryId}");
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool QuestMessagePrefix(object __instance, object __0)
    {
        try
        {
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null) || __0 == null) return false;
            var cardInst = _questGetCardInstanceDelegate != null
                ? _questGetCardInstanceDelegate(__instance)
                : GameInspector.GetMember(__instance, "_cardInstance");
            return cardInst != null;
        }
        catch
        {
            return false;
        }
    }

    // ── 5. HealthBarRewardController：野怪掉币/经验阈值查表空安全 ──

    private static void PatchHealthBarRewardController(SafeHarmonyPatcher patcher)
    {
        try
        {
            var t = GameInspector.FindTypeSafe("TheBazaar.HealthBarRewardController");
            if (t == null) return;

            var calc = AccessTools.Method(t, "CalculateRewardReceived", new[] { typeof(float) });
            if (calc != null)
            {
                patcher.TryPatchMethod(calc,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(CalculateRewardReceivedPrefix)),
                    optional: true,
                    label: "Compat.GameSim.HealthBarRewardController.CalculateRewardReceived");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.HealthBarRewardController: " + ex.Message);
        }
    }

    private static bool CalculateRewardReceivedPrefix(ref object __result)
    {
        try
        {
            // 性能优化：经 GameInspector.GetDataRun() + IRun.GetOpponent() 与编译缓存读取 Attributes，彻底消除每次 AccessTools.TypeByName 与 3 层反射
            object runObj = GameInspector.GetDataRun();
            object opp = runObj is IRun iRun
                ? iRun.GetOpponent()
                : (runObj != null ? GameInspector.GetMember(runObj, "Opponent") : null);
            var attrs = opp != null ? GameInspector.GetMember(opp, "Attributes") as IDictionary : null;
            if (attrs == null || !attrs.Contains(EPlayerAttributeType.HealthMax))
            {
                __result = null;
                return false;
            }
        }
        catch
        {
            __result = null;
            return false;
        }
        return true;
    }

    // ── 6. ResumeVisualController / MainMenuBaseState / EndOfRunRatingController：空 TrackRewards 与 UI 重叠安全兜底 ──

    private static void PatchResumeAndEndOfRunControllers(SafeHarmonyPatcher patcher)
    {
        try
        {
            var runConfigCacheType = AccessTools.TypeByName("TheBazaar.RunConfigurationCache");
            var tryGetPersistedMethod = runConfigCacheType == null ? null : AccessTools.Method(runConfigCacheType, "TryGetPersistedInitializedRunState");
            if (tryGetPersistedMethod != null)
            {
                patcher.TryPatchMethod(tryGetPersistedMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(RunConfigCacheTryGetPersistedPrefix)),
                    optional: true,
                    label: "Compat.GameSim.RunConfigurationCache.TryGetPersistedInitializedRunState");
            }

            var resumeType = AccessTools.TypeByName("TheBazaar.UI.MainMenu.ResumeVisualController");
            var initMethod = resumeType == null ? null : AccessTools.Method(resumeType, "Init");
            if (initMethod != null)
            {
                patcher.TryPatchMethod(initMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ResumeVisualInitPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ResumeVisualInitPostfix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(ResumeVisualInitFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.ResumeVisualController.Init");
            }

            var menuBaseType = AccessTools.TypeByName("TheBazaar.UI.MainMenu.MainMenuBaseState");
            var onEnterMethod = menuBaseType == null ? null : AccessTools.Method(menuBaseType, "OnEnter");
            if (onEnterMethod != null)
            {
                patcher.TryPatchMethod(onEnterMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(MainMenuBaseStateOnEnterPostfix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(MainMenuBaseStateOnEnterFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.MainMenuBaseState.OnEnter");
            }

            var refreshMethod = menuBaseType == null ? null : AccessTools.Method(menuBaseType, "Refresh");
            if (refreshMethod != null && !refreshMethod.IsAbstract)
            {
                patcher.TryPatchMethod(refreshMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(MainMenuBaseStateOnEnterPostfix)),
                    optional: true,
                    label: "Compat.GameSim.MainMenuBaseState.Refresh");
            }

            foreach (var subStateName in new[]
            {
                "TheBazaar.UI.MainMenu.MainMenuUnrankedState",
                "TheBazaar.UI.MainMenu.MainMenuRankedState",
                "TheBazaar.UI.MainMenu.MainMenuTournamentState",
            })
            {
                var subT = AccessTools.TypeByName(subStateName);
                var hm = subT == null ? null : AccessTools.Method(subT, "HandleResumeStateVisuals");
                if (hm != null && !hm.IsAbstract)
                {
                    patcher.TryPatchMethod(hm,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(MainMenuBaseStateOnEnterPostfix)),
                        optional: true,
                        label: $"Compat.GameSim.{subStateName}.HandleResumeStateVisuals");
                }
            }

            var runCfgCacheType = AccessTools.TypeByName("TheBazaar.RunConfigurationCache");
            if (runCfgCacheType != null)
            {
                var rcUpdateM = AccessTools.Method(runCfgCacheType, "Update");
                if (rcUpdateM != null && !rcUpdateM.IsAbstract)
                {
                    patcher.TryPatchMethod(rcUpdateM,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(OnRunConfigCacheUpdatedPostfix)),
                        optional: true,
                        label: "Compat.GameSim.RunConfigurationCache.Update");
                }
                // 旧版正式服存在 RunConfigurationCache.UpdateFromHttpClient；S21 PTR 已移除该方法，走跨版本条件补丁
                Modules.BazaarSdkV2Bridge.PatchConditionalMethod(
                    patcher,
                    runCfgCacheType,
                    "UpdateFromHttpClient",
                    parameterTypes: null,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(OnRunConfigUpdateFromHttpClientPostfix)),
                    label: "Compat.GameSim.RunConfigurationCache.UpdateFromHttpClient");
            }

            var winCounterType = AccessTools.TypeByName("TheBazaar.UI.Tournaments.TournamentWinCounterController");
            var refreshScore = winCounterType == null ? null : AccessTools.Method(winCounterType, "RefreshScore");
            if (refreshScore != null)
            {
                patcher.TryPatchMethod(refreshScore,
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SwallowUiFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.TournamentWinCounterController.RefreshScore");
            }

            var eorType = AccessTools.TypeByName("TheBazaar.UI.EndOfRun.EndOfRunRatingController");
            var cfgRewards = eorType == null ? null : AccessTools.Method(eorType, "ConfigureRewards");
            if (cfgRewards != null)
            {
                patcher.TryPatchMethod(cfgRewards,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ConfigureRewardsPrefix)),
                    optional: true,
                    label: "Compat.GameSim.EndOfRunRatingController.ConfigureRewards");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ResumeAndEndOfRun: " + ex.Message);
        }
    }

    private static bool ResumeVisualInitPrefix(object __instance)
    {
        try
        {
            if (__instance == null) return false;
            EnsureTrackRewardsInitialized();

            var t = __instance.GetType();
            var prestigeBar = t.GetField("_prestigeBar", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(__instance) as Component;
            var victoryBar = t.GetField("_victoryBar", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(__instance) as Component;
            var trophyImg = t.GetField("_trophyImage", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(__instance);

            if (prestigeBar != null) prestigeBar.gameObject.SetActive(false);

            bool hasActiveRun = GameInspector.ReadHasActiveRunFlag();
            if (!hasActiveRun)
            {
                if (victoryBar != null) victoryBar.gameObject.SetActive(false);
                HideTrophyImage(trophyImg);
                if (__instance is Component selfComp) selfComp.gameObject.SetActive(false);
                return false;
            }

            var cfgType = GameInspector.FindTypeSafe("TheBazaar.ClientCache");
            var runCfg = cfgType?.GetField("RunConfig", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var runCfgVal = runCfg?.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfg);
            if (runCfgVal == null)
            {
                // B038：RunConfig 尚未就绪时先隐藏胜场条与奖杯图，绝不暴露预制体默认 0-0 占位文案
                if (victoryBar != null) victoryBar.gameObject.SetActive(false);
                HideTrophyImage(trophyImg);
                return false;
            }
            var runType = runCfgVal?.GetType().GetProperty("RunType", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfgVal)
                          ?? runCfgVal?.GetType().GetField("RunType", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfgVal);
            bool isRanked = runType != null && string.Equals(runType.ToString(), "Ranked", StringComparison.OrdinalIgnoreCase);

            var spritesField = t.GetField(isRanked ? "_trophySpritesRanked" : "_trophySpritesUnranked",
                BindingFlags.NonPublic | BindingFlags.Instance);
            var sprites = spritesField?.GetValue(__instance) as Array;
            if (sprites == null || sprites.Length == 0)
            {
                // 即使缺少奖杯精灵图，也先隐藏白色默认方块并安全初始化胜场进度条（避免 0-0 + 白块残留，Bug #9）
                HideTrophyImage(trophyImg);
                if (victoryBar != null && runCfgVal != null)
                {
                    var vicObj = runCfgVal.GetType().GetField("NumberOfVictories", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfgVal)
                                 ?? runCfgVal.GetType().GetProperty("NumberOfVictories", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfgVal);
                    uint victories = vicObj is int vi ? (uint)Math.Max(0, vi) : 0u;
                    var vInit = victoryBar.GetType().GetMethod("Init", BindingFlags.Public | BindingFlags.Instance);
                    vInit?.Invoke(victoryBar, new object[] { 10u, victories });
                    victoryBar.gameObject.SetActive(true);
                }
                SyncResumeWinLossPlaceholderTexts(__instance, runCfgVal);
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("ResumeVisualInitPrefix: " + ex.Message);
        }
        return true;
    }

    /// <summary>
    /// #2649：主菜单「继续」上方预制体自带默认 "0-0" 胜负占位文本，但原版 ResumeVisualController.Init 仅刷新了 10 格胜场条；
    /// 此处同步把 "0-0"（或任意 "{胜}-{负}" 占位文本）刷新为 RunConfig 权威 "{NumberOfVictories}-{NumberOfDefeats}"。
    /// </summary>
    private static void ResumeVisualInitPostfix(object __instance)
    {
        try
        {
            if (__instance == null || !GameInspector.ReadHasActiveRunFlag()) return;
            var cfgType = GameInspector.FindTypeSafe("TheBazaar.ClientCache");
            var runCfg = cfgType?.GetField("RunConfig", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var runCfgVal = runCfg?.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(runCfg);
            if (runCfgVal == null) return;
            SyncResumeWinLossPlaceholderTexts(__instance, runCfgVal);
        }
        catch (Exception diagEx)
        {
            global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.ResumeVisualInitPostfix", diagEx);
        }
    }

    private static void SyncResumeWinLossPlaceholderTexts(object resumeCtrl, object runCfgVal)
    {
        if (resumeCtrl is not Component comp || comp == null || runCfgVal == null) return;
        try
        {
            const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;
            var vt = runCfgVal.GetType();
            object vicObj = vt.GetField("NumberOfVictories", pubInst)?.GetValue(runCfgVal)
                         ?? vt.GetProperty("NumberOfVictories", pubInst)?.GetValue(runCfgVal);
            object defObj = vt.GetField("NumberOfDefeats", pubInst)?.GetValue(runCfgVal)
                         ?? vt.GetProperty("NumberOfDefeats", pubInst)?.GetValue(runCfgVal);
            int victories = vicObj != null ? Math.Max(0, Convert.ToInt32(vicObj)) : 0;
            int defeats = defObj != null ? Math.Max(0, Convert.ToInt32(defObj)) : 0;
            string formatted = $"{victories}-{defeats}";

            var texts = comp.GetComponentsInChildren<TMPro.TMP_Text>(includeInactive: true);
            if (texts == null || texts.Length == 0) return;
            for (int i = 0; i < texts.Length; i++)
            {
                var txt = texts[i];
                if (txt == null) continue;
                string cur = (txt.text ?? string.Empty).Trim();
                if (IsWinLossDashText(cur))
                {
                    if (!string.Equals(cur, formatted, StringComparison.Ordinal))
                    {
                        txt.text = formatted;
                    }
                }
            }
        }
        catch { }
    }

    private static bool IsWinLossDashText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        int dash = raw.IndexOf('-');
        if (dash <= 0 || dash >= raw.Length - 1) return false;
        if (raw.IndexOf('-', dash + 1) >= 0) return false;
        string left = raw.Substring(0, dash).Trim();
        string right = raw.Substring(dash + 1).Trim();
        return left.Length > 0 && left.Length <= 3 && right.Length > 0 && right.Length <= 3
            && int.TryParse(left, out _) && int.TryParse(right, out _);
    }

    /// <summary>
    /// B038：禁用本地 PlayerPrefs 残留的 initialized_run_playmode 覆盖服务端权威 activeRun.PlayMode，
    /// 彻底杜绝普通局退回主菜单后继续游戏栏误显为“锦标赛 / 第1天 / 0-0 / 威望20”。
    /// </summary>
    private static bool RunConfigCacheTryGetPersistedPrefix(out EPlayMode playMode, out Guid? tournamentSessionId, ref bool __result)
    {
        playMode = EPlayMode.Unranked;
        tournamentSessionId = null;
        __result = false;
        return false;
    }

    private static Exception ResumeVisualInitFinalizer(object __instance, Exception __exception)
    {
        if (__exception != null)
        {
            BazaarLauncherPlugin.Log?.LogWarning("ResumeVisualController.Init guarded: " + __exception.Message);
            try
            {
                if (__instance != null)
                {
                    var t = __instance.GetType();
                    var trophyImg = t.GetField("_trophyImage", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(__instance);
                    HideTrophyImage(trophyImg);
                    if (__instance is Component c) c.gameObject.SetActive(false);
                }
            }
            catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1316", diagEx); }
        }
        return null;
    }

    private static void HideTrophyImage(object trophyImg)
    {
        if (trophyImg == null) return;
        try
        {
            trophyImg.GetType().GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance)?.SetValue(trophyImg, false);
            if (trophyImg is Component c) c.gameObject.SetActive(false);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1329", diagEx); }
    }

    private static void MainMenuBaseStateOnEnterPostfix(object __instance)
    {
        try
        {
            ClearParentEncounterCache("MainMenuBaseState.OnEnter");
            if (__instance == null || (__instance is UnityEngine.Object uo && uo == null)) return;
            SyncMainMenuResumeAndPlaymodeVisibility(__instance);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1340", diagEx); }
    }

    private static Exception MainMenuBaseStateOnEnterFinalizer(object __instance, Exception __exception)
    {
        try
        {
            if (__exception != null)
                BazaarLauncherPlugin.Log?.LogWarning("MainMenuBaseState.OnEnter guarded: " + __exception.Message);
            if (__instance != null && !(__instance is UnityEngine.Object uo && uo == null))
            {
                SyncMainMenuResumeAndPlaymodeVisibility(__instance);
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1354", diagEx); }
        return null;
    }

    private static void SyncMainMenuResumeAndPlaymodeVisibility(object mainMenuState)
    {
        try
        {
            if (mainMenuState == null) return;
            var view = mainMenuState.GetType().GetProperty("View", BindingFlags.Public | BindingFlags.Instance)?.GetValue(mainMenuState);
            ApplyMainMenuViewVisibility(view);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("SyncMainMenuResumeAndPlaymodeVisibility: " + ex.Message);
        }
    }

    private static void OnRunConfigCacheUpdatedPostfix()
    {
        try
        {
            RefreshActiveMainMenuUiFromData();
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1378", diagEx); }
    }

    /// <summary>
    /// #2649：原版 RunConfigurationCache.UpdateFromHttpClient(ActiveRunSummaryDto) 仅写回 Prestige 与 Defeats，
    /// 遗漏了 activeRun.Victories → Value.NumberOfVictories（导致主菜单通过 /runs/active/summary 刷新时胜场停留 0）；
    /// 此处将 Victories 补齐写回结构体 Value 后再统一刷新主菜单恢复视图。
    /// </summary>
    private static void OnRunConfigUpdateFromHttpClientPostfix(object __instance, object activeRun)
    {
        try
        {
            if (__instance != null && activeRun != null)
            {
                const BindingFlags pubInst = BindingFlags.Public | BindingFlags.Instance;
                var dtoType = activeRun.GetType();
                object vicObj = dtoType.GetProperty("Victories", pubInst)?.GetValue(activeRun);
                object defObj = dtoType.GetProperty("Defeats", pubInst)?.GetValue(activeRun);
                var valProp = __instance.GetType().GetProperty("Value", pubInst);
                object boxed = valProp?.GetValue(__instance);
                if (boxed != null && valProp.CanWrite)
                {
                    var vt = boxed.GetType();
                    bool changed = false;
                    if (vicObj != null)
                    {
                        var vicField = vt.GetField("NumberOfVictories", pubInst);
                        int nextVic = Math.Max(0, Convert.ToInt32(vicObj));
                        if (vicField != null && (!Equals(vicField.GetValue(boxed), nextVic)))
                        {
                            vicField.SetValue(boxed, nextVic);
                            changed = true;
                        }
                    }
                    if (defObj != null)
                    {
                        var defField = vt.GetField("NumberOfDefeats", pubInst);
                        int nextDef = Math.Max(0, Convert.ToInt32(defObj));
                        if (defField != null && (!Equals(defField.GetValue(boxed), nextDef)))
                        {
                            defField.SetValue(boxed, nextDef);
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        valProp.SetValue(__instance, boxed);
                    }
                }
            }
            RefreshActiveMainMenuUiFromData();
        }
        catch (Exception diagEx)
        {
            global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.OnRunConfigUpdateFromHttpClientPostfix", diagEx);
        }
    }

    /// <summary>
    /// 当主大厅正在显示时（如放弃对局、deleteactivesave 或 RunConfig 刷新后），同步切换恢复条与三模式入口可见性。
    /// </summary>
    internal static void RefreshActiveMainMenuUiFromData()
    {
        if (BazaarLauncherPlugin.IsStrictBareClientAuditModeActive()) return;
        try
        {
            string scene = GameInspector.GetActiveSceneName();
            if (!GameInspector.IsMainMenuSceneName(scene)) return;

            var viewType = AccessTools.TypeByName("TheBazaar.UI.MainMenu.MainMenuBaseView");
            if (viewType == null) return;

            var views = UnityEngine.Object.FindObjectsByType(viewType, FindObjectsSortMode.None);
            if (views == null) return;
            foreach (var v in views)
            {
                if (v is Component comp && comp.gameObject.activeInHierarchy)
                {
                    ApplyMainMenuViewVisibility(v, refreshText: true);
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("RefreshActiveMainMenuUiFromData: " + ex.Message);
        }
    }

    private static void ApplyMainMenuViewVisibility(object view, bool refreshText = false)
    {
        if (view == null) return;
        const BindingFlags anyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        bool hasActiveRun = GameInspector.ReadHasActiveRunFlag();

        var viewType = view.GetType();
        viewType.GetMethod("ShowResumeView", anyInst)?.Invoke(view, new object[] { hasActiveRun });
        viewType.GetMethod("ShowPlaymodeOptions", anyInst)?.Invoke(view, new object[] { !hasActiveRun });
        viewType.GetMethod("ShowLoadoutButton", anyInst)?.Invoke(view, new object[] { !hasActiveRun });
        viewType.GetMethod("ShowHeroSelectButton", anyInst)?.Invoke(view, new object[] { !hasActiveRun });

        if (!hasActiveRun)
        {
            var resumeCtrl = viewType.GetField("_resumeStateController", anyInst)?.GetValue(view);
            if (resumeCtrl != null)
            {
                var trophyImg = resumeCtrl.GetType().GetField("_trophyImage", anyInst)?.GetValue(resumeCtrl);
                HideTrophyImage(trophyImg);
                if (resumeCtrl is Component rcComp) rcComp.gameObject.SetActive(false);
            }
        }

        if (refreshText)
        {
            viewType.GetMethod("UpdatePlaymodeSelection", anyInst)?.Invoke(view, null);
            viewType.GetMethod("UpdatePlayButtonText", anyInst)?.Invoke(view, null);
        }
    }

    private static Exception SwallowUiFinalizer(Exception __exception)
    {
        if (__exception != null)
            BazaarLauncherPlugin.Log?.LogWarning("UI controller exception guarded: " + __exception.Message);
        return null;
    }

    private static bool ConfigureRewardsPrefix(object __instance, out int chestRewardCount)
    {
        chestRewardCount = 0;
        try
        {
            EnsureTrackRewardsInitialized();
            var cacheType = GameInspector.FindTypeSafe("TheBazaar.ClientCache");
            var tr = cacheType?.GetField("TrackRewards", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            bool hasData = tr?.GetType().GetProperty("HasData", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tr) is bool b && b;
            if (!hasData)
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("ConfigureRewardsPrefix: " + ex.Message);
            return false;
        }
        return true;
    }

    internal static void EnsureTrackRewardsInitialized()
    {
        var cacheType = GameInspector.FindTypeSafe("TheBazaar.ClientCache");
        var tr = cacheType?.GetField("TrackRewards", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        if (tr == null) return;

        bool hasData = tr.GetType().GetProperty("HasData", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tr) is bool b && b;
        var val = tr.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(tr);

        bool needInit = !hasData || val == null;
        if (!needInit)
        {
            var casual = val.GetType().GetField("CasualTrackRewards", BindingFlags.Public | BindingFlags.Instance)?.GetValue(val) as ICollection;
            var ranked = val.GetType().GetField("RankedTrackRewards", BindingFlags.Public | BindingFlags.Instance)?.GetValue(val) as ICollection;
            if (casual == null || ranked == null || casual.Count == 0 || ranked.Count == 0) needInit = true;
        }

        if (needInit)
        {
            var respType = GameInspector.FindTypeSafe(
                "BazaarGameShared.TempoNet.Models.RunRewardLevelResponse");
            var curType = GameInspector.FindTypeSafe("BazaarGameShared.TempoNet.Models.CurrencyValue");
            var updateM = tr.GetType().GetMethod("Update", BindingFlags.Public | BindingFlags.Instance);
            if (respType != null && updateM != null)
            {
                int[] thresholds = { 4, 7, 10 };
                var arr = Array.CreateInstance(respType, thresholds.Length);
                var emptyCur = curType != null ? Array.CreateInstance(curType, 0) : null;
                for (int i = 0; i < thresholds.Length; i++)
                {
                    object item = Activator.CreateInstance(respType);
                    respType.GetProperty("WinThreshold")?.SetValue(item, thresholds[i]);
                    respType.GetProperty("UnrankedChestCount")?.SetValue(item, 1);
                    respType.GetProperty("RankedChestCount")?.SetValue(item, i + 1);
                    respType.GetProperty("SubscriptionMultiplier")?.SetValue(item, 2);
                    if (emptyCur != null)
                    {
                        respType.GetProperty("UnrankedCurrencyRewards")?.SetValue(item, emptyCur);
                        respType.GetProperty("RankedCurrencyRewards")?.SetValue(item, emptyCur);
                    }
                    arr.SetValue(item, i);
                }
                updateM.Invoke(tr, new object[] { arr });
            }
        }
    }

    // ── 7. SoundEventListener.OnCardMoved：Controller 尚未生成时防 NRE（预编译委托零反射）──

    private static FieldInfo _soundManagerField;
    private static Func<object, object> _soundManagerGetter;
    private static Func<object, object> _soundMgrSfxPlayerGetter;

    private static void PatchSoundEventListener(SafeHarmonyPatcher patcher)
    {
        try
        {
            var soundType = GameInspector.FindTypeSafe("TheBazaar.SoundEventListener");
            if (soundType == null) return;

            _soundManagerField = soundType.GetField("_soundManager", BindingFlags.NonPublic | BindingFlags.Instance);
            _soundManagerGetter = GameInspector.CompileInstanceGetter<object>(soundType, "_soundManager");
            if (_soundManagerField != null)
            {
                _soundMgrSfxPlayerGetter = GameInspector.CompileInstanceGetter<object>(_soundManagerField.FieldType, "SFXPlayer");
            }

            var itemCardType = GameInspector.FindTypeSafe("BazaarGameClient.Domain.Models.Cards.ItemCard");
            var onMoved = itemCardType != null
                ? AccessTools.Method(soundType, "OnCardMoved", new[] { itemCardType })
                : null;
            onMoved ??= AccessTools.Method(soundType, "OnCardMoved");

            if (onMoved != null)
            {
                patcher.TryPatchMethod(onMoved,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(OnCardMovedPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(OnCardMovedFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.SoundEventListener.OnCardMoved");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.SoundEventListener: " + ex.Message);
        }
    }

    private static bool OnCardMovedPrefix(object __instance, object itemCard)
    {
        try
        {
            if (__instance == null || itemCard == null)
            {
                RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:NullArg");
                return false;
            }

            var soundMgr = _soundManagerGetter != null
                ? _soundManagerGetter(__instance)
                : GameInspector.GetMember(__instance, "_soundManager");
            var sfxPlayer = soundMgr != null
                ? (_soundMgrSfxPlayerGetter != null ? _soundMgrSfxPlayerGetter(soundMgr) : GameInspector.GetMember(soundMgr, "SFXPlayer"))
                : null;
            if (soundMgr == null || sfxPlayer == null)
            {
                RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:MissingSoundMgr");
                return false;
            }

            object iid = itemCard is ICard ic ? (object)ic.GetInstanceId() : GameInspector.GetMember(itemCard, "InstanceId");
            var entities = GameInspector.GetDataEntities();
            var lookup = GameInspector.GetDataLookup();
            if (iid == null || entities == null || lookup == null || !entities.Contains(iid))
            {
                RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:EntityMissing");
                return false;
            }

            var entity = entities[iid];
            if (entity == null)
            {
                RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:NullEntity");
                return false;
            }

            var ctrl = GameInspector.GetCardControllerFast(lookup, entity);
            if (ctrl == null)
            {
                _getCardControllerMethod ??= lookup.GetType().GetMethod(
                    "GetCardController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                ctrl = _getCardControllerMethod?.Invoke(lookup, new[] { entity });
            }
            if (ctrl == null || (ctrl is UnityEngine.Object uo && uo == null) ||
                (ctrl is Component comp && comp.gameObject == null))
            {
                RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:MissingCardController");
                return false;
            }
        }
        catch (Exception ex)
        {
            RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:PrefixEx:" + ex.GetType().Name);
            return false;
        }
        return true;
    }

    private static Exception OnCardMovedFinalizer(Exception __exception)
    {
        if (__exception != null)
        {
            RecordCompatHackHit("H-2", ref _suppressedSoundMoveCount, "OnCardMoved:Finalizer:" + __exception.GetType().Name);
        }
        return null;
    }

    // ── 8. BaseCardRevealAnimationDriver.GetCardBounds / GetCardContainerBounds：P2-05 失活/零体积/单轴过薄包围盒防护 ──

    private static Type _revealColliderType;
    private static PropertyInfo _revealColliderEnabledProp;
    private static PropertyInfo _revealColliderBoundsProp;
    private static readonly Bounds SafeFallbackRevealBounds = new Bounds(Vector3.zero, new Vector3(1f, 1f, 0.2f));
    private const float MinValidBoundsAxis = 0.05f;
    private const float DegenerateAxisEpsilon = 1e-4f;

    private static void PatchCardRevealAnimationDriver(SafeHarmonyPatcher patcher)
    {
        try
        {
            _revealColliderType = AccessTools.TypeByName("UnityEngine.Collider");
            if (_revealColliderType != null)
            {
                _revealColliderEnabledProp = _revealColliderType.GetProperty("enabled", BindingFlags.Public | BindingFlags.Instance);
                _revealColliderBoundsProp = _revealColliderType.GetProperty("bounds", BindingFlags.Public | BindingFlags.Instance);
            }

            var t = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.Animation.BaseCardRevealAnimationDriver");
            if (t != null)
            {
                // P2-05：过滤失活、禁用、零体积与单轴过薄 Collider
                var getCardBounds = AccessTools.Method(t, "GetCardBounds", new[] { typeof(GameObject) });
                if (getCardBounds != null && _revealColliderType != null && _revealColliderBoundsProp != null)
                {
                    patcher.TryPatchMethod(getCardBounds,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GetCardBoundsPrefix)),
                        optional: true,
                        label: "Compat.GameSim.BaseCardRevealAnimationDriver.GetCardBounds");
                }

                var m = AccessTools.Method(t, "GetCardContainerBounds", new[] { typeof(List<Bounds>) })
                        ?? AccessTools.Method(t, "GetCardContainerBounds");
                if (m != null)
                {
                    patcher.TryPatchMethod(m,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GetCardContainerBoundsPrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(GetCardContainerBoundsFinalizer)),
                        optional: true,
                        label: "Compat.GameSim.BaseCardRevealAnimationDriver.GetCardContainerBounds");
                }
            }

            // 同步加固静态 AnimationDriver.GetCardContainerBounds（CardFusionAnimationDriver 复用路径）
            var animDriverType = GameInspector.FindTypeSafe("TheBazaar.Game.Cards.Animation.AnimationDriver");
            var animGetContainerBounds = animDriverType == null
                ? null
                : AccessTools.Method(animDriverType, "GetCardContainerBounds", new[] { typeof(List<Bounds>) });
            if (animGetContainerBounds != null)
            {
                patcher.TryPatchMethod(animGetContainerBounds,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(GetCardContainerBoundsPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(GetCardContainerBoundsFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.AnimationDriver.GetCardContainerBounds");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.BaseCardRevealAnimationDriver: " + ex.Message);
        }
    }

    private static bool IsFiniteVector3(Vector3 v)
        => !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsNaN(v.z)
           && !float.IsInfinity(v.x) && !float.IsInfinity(v.y) && !float.IsInfinity(v.z);

    private static int CountPositiveAxes(Vector3 size)
    {
        int n = 0;
        if (size.x > DegenerateAxisEpsilon) n++;
        if (size.y > DegenerateAxisEpsilon) n++;
        if (size.z > DegenerateAxisEpsilon) n++;
        return n;
    }

    /// <summary>确保容器包围盒至少两轴大于 0 且数值有限，防止 BoundsExtensions.NormalizePointWithin 抛 ArgumentException 打断 PlayableGraph.Destroy。</summary>
    private static Bounds EnsureSafeNonZeroContainerBounds(Bounds candidate)
    {
        Vector3 center = IsFiniteVector3(candidate.center) ? candidate.center : Vector3.zero;
        Vector3 size = IsFiniteVector3(candidate.size) ? candidate.size : Vector3.zero;
        if (CountPositiveAxes(size) >= 2)
        {
            return new Bounds(center, size);
        }

        Vector3 padded = new Vector3(
            size.x > DegenerateAxisEpsilon ? size.x : MinValidBoundsAxis,
            size.y > DegenerateAxisEpsilon ? size.y : MinValidBoundsAxis,
            size.z > DegenerateAxisEpsilon ? size.z : MinValidBoundsAxis);
        return new Bounds(center, padded);
    }

    private static bool GetCardBoundsPrefix(GameObject itemController, ref Bounds? __result)
    {
        try
        {
            if (itemController == null || !itemController.activeInHierarchy || _revealColliderType == null || _revealColliderBoundsProp == null)
            {
                __result = null;
                return false;
            }

            var colliders = itemController.GetComponentsInChildren(_revealColliderType, false);
            if (colliders == null || colliders.Length == 0)
            {
                __result = null;
                return false;
            }

            Bounds? thinFallback = null;
            for (int i = 0; i < colliders.Length; i++)
            {
                var col = colliders[i];
                if (col == null || !col.gameObject.activeInHierarchy) continue;
                if (_revealColliderEnabledProp != null && _revealColliderEnabledProp.GetValue(col) is bool en && !en) continue;

                if (_revealColliderBoundsProp.GetValue(col) is not Bounds b) continue;
                if (!IsFiniteVector3(b.center) || !IsFiniteVector3(b.size)) continue;
                if (b.size.sqrMagnitude <= 1e-6f) continue;

                int axes = CountPositiveAxes(b.size);
                if (axes >= 2)
                {
                    __result = b;
                    return false;
                }
                if (axes >= 1 && !thinFallback.HasValue)
                {
                    thinFallback = EnsureSafeNonZeroContainerBounds(b);
                }
            }

            if (thinFallback.HasValue)
            {
                __result = thinFallback;
                return false;
            }

            // 若活跃卡牌的所有子碰撞体均处于禁用/零体积状态，返回以卡牌位置为中心的安全非零包围盒，
            // 防止 PrepareCardTransformations 产出空列表导致 CreateGraph 无 RootPlayable 进而触发 GetRootPlayable(0) 越界
            Vector3 fallbackCenter = IsFiniteVector3(itemController.transform.position)
                ? itemController.transform.position
                : Vector3.zero;
            __result = new Bounds(fallbackCenter, SafeFallbackRevealBounds.size);
            Interlocked.Increment(ref _suppressedRevealBoundsCount);
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool GetCardContainerBoundsPrefix(List<Bounds> bounds, ref Bounds __result)
    {
        try
        {
            if (bounds == null || bounds.Count == 0)
            {
                int cnt = Interlocked.Increment(ref _suppressedRevealBoundsCount);
                if (cnt <= 3 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[P2-05]: empty GetCardContainerBounds fallback to safe non-zero Bounds (count={cnt})");
                }
                __result = SafeFallbackRevealBounds;
                return false;
            }

            bool hasValid = false;
            Vector3 minV = Vector3.zero;
            Vector3 maxV = Vector3.zero;
            Vector3 fallbackCenterSum = Vector3.zero;
            int fallbackCenterCount = 0;

            for (int i = 0; i < bounds.Count; i++)
            {
                Bounds b = bounds[i];
                if (IsFiniteVector3(b.center))
                {
                    fallbackCenterSum += b.center;
                    fallbackCenterCount++;
                }
                if (!IsFiniteVector3(b.center) || !IsFiniteVector3(b.size)) continue;
                // 过滤零体积 / 失活碰撞体产生的退化包围盒
                if (b.size.sqrMagnitude <= 1e-6f) continue;

                if (!hasValid)
                {
                    minV = b.min;
                    maxV = b.max;
                    hasValid = true;
                }
                else
                {
                    minV = Vector3.Min(minV, b.min);
                    maxV = Vector3.Max(maxV, b.max);
                }
            }

            if (!hasValid)
            {
                int cnt = Interlocked.Increment(ref _suppressedRevealBoundsCount);
                if (cnt <= 3 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[P2-05]: all degenerate zero-volume bounds filtered, returning safe non-zero Bounds (count={cnt})");
                }
                Vector3 center = fallbackCenterCount > 0 ? (fallbackCenterSum / fallbackCenterCount) : Vector3.zero;
                __result = new Bounds(center, SafeFallbackRevealBounds.size);
                return false;
            }

            Bounds aggregated = new Bounds();
            aggregated.SetMinMax(minV, maxV);
            if (CountPositiveAxes(aggregated.size) < 2)
            {
                int cnt = Interlocked.Increment(ref _suppressedRevealBoundsCount);
                if (cnt <= 3 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogInfo(
                        $"CompatAuditPatch[P2-05]: padded thin single-axis containerBounds {aggregated.size} -> safe non-zero Bounds (count={cnt})");
                }
                __result = EnsureSafeNonZeroContainerBounds(aggregated);
                return false;
            }

            __result = aggregated;
            return false;
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.GetCardContainerBoundsPrefix: " + ex.Message);
            __result = SafeFallbackRevealBounds;
            return false;
        }
    }

    private static Exception GetCardContainerBoundsFinalizer(Exception __exception, ref Bounds __result)
    {
        if (__exception != null)
        {
            int cnt = Interlocked.Increment(ref _suppressedRevealBoundsCount);
            if (cnt <= 3 || cnt % 25 == 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[P2-05]: suppressed GetCardContainerBounds {__exception.GetType().Name} -> safe non-zero Bounds (count={cnt}): {__exception.Message}");
            }
            __result = SafeFallbackRevealBounds;
        }
        else if (CountPositiveAxes(__result.size) < 2)
        {
            __result = EnsureSafeNonZeroContainerBounds(__result);
        }
        return null;
    }

    // ── 9. Data.ApplySimPvpOpponent：首次设置对手或切换英雄时补发 PvpOpponentChanged ──

    private static void PatchDataApplySimPvpOpponent(SafeHarmonyPatcher patcher)
    {
        try
        {
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType == null) return;

            _dataSimPvpOpponentProp = dataType.GetProperty("SimPvpOpponent", BindingFlags.Public | BindingFlags.Static);
            var applyM = AccessTools.Method(dataType, "ApplySimPvpOpponent");
            if (applyM != null)
            {
                patcher.TryPatchMethod(applyM,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ApplySimPvpOpponentPrefix)),
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(ApplySimPvpOpponentPostfix)),
                    optional: true,
                    label: "Compat.GameSim.Data.ApplySimPvpOpponent");
            }

            var eventsType = GameInspector.FindTypeSafe("TheBazaar.Events");
            var evtField = eventsType?.GetField("PvpOpponentChanged", BindingFlags.Public | BindingFlags.Static);
            _pvpOpponentChangedEventObj = evtField?.GetValue(null);
            if (_pvpOpponentChangedEventObj != null)
            {
                _pvpOpponentChangedTriggerMethod = _pvpOpponentChangedEventObj.GetType()
                    .GetMethod("Trigger", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.DataApplySimPvpOpponent: " + ex.Message);
        }
    }

    private static string ReadPvpAccountId(object simPvpOpponent)
    {
        if (simPvpOpponent == null) return null;
        var loadout = GameInspector.GetMember(simPvpOpponent, "PlayerLoadout");
        return loadout == null ? null : GameInspector.GetMember(loadout, "accountId") as string;
    }

    private static (int Day, int Hour, int OppMaxHealth) ReadRunDayHourAndOppHealth()
    {
        int day = 0;
        int hour = 0;
        int maxHealth = 0;
        try
        {
            var run = GameInspector.GetDataRun();
            if (run != null)
            {
                var dayObj = GameInspector.GetMember(run, "Day");
                if (dayObj != null) day = Convert.ToInt32(dayObj);
                var hourObj = GameInspector.GetMember(run, "Hour");
                if (hourObj != null) hour = Convert.ToInt32(hourObj);

                var opp = GameInspector.GetMember(run, "Opponent");
                if (opp != null && GameInspector.GetMember(opp, "Attributes") is IDictionary attrs && attrs.Contains(EPlayerAttributeType.HealthMax))
                {
                    var hm = attrs[EPlayerAttributeType.HealthMax];
                    if (hm != null) maxHealth = Convert.ToInt32(hm);
                }
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1747", diagEx); }
        return (day, hour, maxHealth);
    }

    private static PvpOpponentSnapshot BuildPvpSnapshot(object simPvpOpponent)
    {
        var (day, hour, maxHealth) = ReadRunDayHourAndOppHealth();
        if (simPvpOpponent == null)
        {
            return new PvpOpponentSnapshot
            {
                HadOpponent = false,
                Day = day,
                Hour = hour,
                MaxHealth = maxHealth,
            };
        }

        return new PvpOpponentSnapshot
        {
            HadOpponent = true,
            AccountId = ReadPvpAccountId(simPvpOpponent),
            Hero = GameInspector.GetMember(simPvpOpponent, "Hero")?.ToString(),
            Name = GameInspector.GetMember(simPvpOpponent, "Name")?.ToString(),
            Day = day,
            Hour = hour,
            MaxHealth = maxHealth,
        };
    }

    private static void ApplySimPvpOpponentPrefix(out PvpOpponentSnapshot __state)
    {
        __state = default;
        try
        {
            var cur = _dataSimPvpOpponentProp?.GetValue(null);
            __state = BuildPvpSnapshot(cur);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1785", diagEx); }
    }

    private static void ApplySimPvpOpponentPostfix(PvpOpponentSnapshot __state)
    {
        try
        {
            var cur = _dataSimPvpOpponentProp?.GetValue(null);
            if (cur == null) return;

            var nowSnap = BuildPvpSnapshot(cur);

            // 原版 Data.cs:297 仅在前后 accountId 均非空且不相等时触发；此处记录并避免重复触发
            bool nativeTriggered = !string.IsNullOrEmpty(__state.AccountId)
                && !string.IsNullOrEmpty(nowSnap.AccountId)
                && !string.Equals(__state.AccountId, nowSnap.AccountId, StringComparison.OrdinalIgnoreCase);
            if (nativeTriggered)
            {
                _lastTriggeredPvpSnapshot = nowSnap;
                return;
            }

            // 修复 Hour 6 跨天同 accountId+hero 去重误跳：
            // 引入 (Day, Hour, AccountId, Hero, MaxHealth, Name) 多维比对，确保跨天抽到同 FallbackGhost/锦标赛同对手时必刷新头像与血条！
            var last = _lastTriggeredPvpSnapshot;
            bool firstValid = !__state.HadOpponent && (!string.IsNullOrEmpty(nowSnap.AccountId) || !string.IsNullOrEmpty(nowSnap.Hero));
            bool becameNonEmptyAccount = string.IsNullOrEmpty(__state.AccountId) && !string.IsNullOrEmpty(nowSnap.AccountId);
            bool heroChanged = !string.IsNullOrEmpty(nowSnap.Hero)
                && !string.Equals(__state.Hero, nowSnap.Hero, StringComparison.OrdinalIgnoreCase);
            bool dayChanged = nowSnap.Day > 0 && last.Day != nowSnap.Day;
            bool hourEnteredPvp = nowSnap.Hour > 0 && last.Hour != nowSnap.Hour && nowSnap.Hour >= GetHoursInADaySafe();
            bool healthChanged = nowSnap.MaxHealth > 0 && last.MaxHealth != nowSnap.MaxHealth;
            bool nameChanged = !string.IsNullOrEmpty(nowSnap.Name)
                && !string.Equals(last.Name, nowSnap.Name, StringComparison.Ordinal);

            if (!firstValid && !becameNonEmptyAccount && !heroChanged && !dayChanged && !hourEnteredPvp && !healthChanged && !nameChanged)
                return;

            if (_pvpOpponentChangedEventObj == null || _pvpOpponentChangedTriggerMethod == null)
            {
                var eventsType = GameInspector.FindTypeSafe("TheBazaar.Events");
                _pvpOpponentChangedEventObj ??= eventsType?.GetField("PvpOpponentChanged", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                _pvpOpponentChangedTriggerMethod ??= _pvpOpponentChangedEventObj?.GetType()
                    .GetMethod("Trigger", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            }

            if (_pvpOpponentChangedEventObj != null && _pvpOpponentChangedTriggerMethod != null)
            {
                var ps = _pvpOpponentChangedTriggerMethod.GetParameters();
                _pvpOpponentChangedTriggerMethod.Invoke(_pvpOpponentChangedEventObj, ps.Length == 0 ? null : new object[] { null });
                _lastTriggeredPvpSnapshot = nowSnap;
                RecordCompatHackHit("H-1", ref _pvpOpponentChangedFixedCount,
                    $"day={nowSnap.Day},hour={nowSnap.Hour},hero={nowSnap.Hero},accountId={nowSnap.AccountId}");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.ApplySimPvpOpponentPostfix: " + ex.Message);
        }
    }

    // ── 9.5 TransitionInComponent Hour 6 竞态死锁根治（三道防线） ─────────────
    // 根因：进入 Hour 6 Choice 第 1 帧（或 Hour 5->6 LevelUp 隐藏选牌器时）TryUpdateClock() 立即把
    // _waitForNewDayTransition 置为 true；若异步 SpawnCards([pvpCard]) 晚于首帧 TryRevealCards()，
    // 后续每帧 ShouldWaitForNewDayTransition() 因 Hour == HoursInADay (6) 永远返回 true，永久冻结翻牌！

    private static FieldInfo _tiWaitForNewDayField;
    private static FieldInfo _tiPendingRemovalModelField;
    private static PropertyInfo _tiIsProcessingProp;
    private static MethodInfo _tiIsProcessingSetter;
    private static FieldInfo _tiIsProcessingBackingField;
    private static MethodInfo _tiTryRevealCardsMethod;
    private static PropertyInfo _dataHoursInADayProp;
    private static MethodInfo _bmHasCardsToRevealMethod;
    private static int _hour6WatchdogSeq;
    private static float _tiProcessingElapsedUnpaused;
    private static float _tiProcessingLastSampleTime = -1f;
    private const float TransitionInProcessingTimeoutSeconds = 12f;

    private static void PatchTransitionInHour6Guard(SafeHarmonyPatcher patcher)
    {
        try
        {
            var dataType = GameInspector.FindTypeSafe("TheBazaar.Data");
            if (dataType != null)
            {
                _dataHoursInADayProp = dataType.GetProperty("HoursInADay", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }

            var bmType = GameInspector.FindTypeSafe("BoardManager");
            if (bmType != null)
            {
                _bmHasCardsToRevealMethod = AccessTools.Method(bmType, "HasCardsToReveal", Type.EmptyTypes);
            }

            var tiType = GameInspector.FindTypeSafe("TheBazaar.SequenceFramework.VisualSequences.TransitionInComponent");
            if (tiType == null) return;

            _tiWaitForNewDayField = tiType.GetField("_waitForNewDayTransition", BindingFlags.NonPublic | BindingFlags.Instance);
            _tiPendingRemovalModelField = tiType.GetField("_cardsPendingRemovalDataModel", BindingFlags.NonPublic | BindingFlags.Instance);
            _tiIsProcessingProp = tiType.GetProperty("IsProcessing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _tiIsProcessingSetter = _tiIsProcessingProp?.GetSetMethod(nonPublic: true);
            _tiIsProcessingBackingField = tiType.GetField("<IsProcessing>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
            _tiTryRevealCardsMethod = AccessTools.Method(tiType, "TryRevealCards", Type.EmptyTypes);

            var shouldWaitMethod = AccessTools.Method(tiType, "ShouldWaitForNewDayTransition", Type.EmptyTypes);
            if (shouldWaitMethod != null)
            {
                patcher.TryPatchMethod(
                    shouldWaitMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInShouldWaitForNewDayPostfix)),
                    optional: true,
                    label: "Compat.GameSim.TransitionInComponent.ShouldWaitForNewDayTransition");
            }

            var tryUpdateClockMethod = AccessTools.Method(tiType, "TryUpdateClock", Type.EmptyTypes);
            if (tryUpdateClockMethod != null)
            {
                patcher.TryPatchMethod(
                    tryUpdateClockMethod,
                    postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInTryUpdateClockPostfix)),
                    optional: true,
                    label: "Compat.GameSim.TransitionInComponent.TryUpdateClock");
            }

            // 并发空引用防线：拦截 TryProcessCardsPendingRemoval 在跨天多路触发时 CardsPendingRemovalComponent 为空抛出的 NRE，
            // 避免打断 BoardManager.SpawnCards 导致新日遭遇卡丢失，并防止无 try/finally 的 Tick() 永久锁死 IsProcessing
            var tryProcRemoval = AccessTools.Method(tiType, "TryProcessCardsPendingRemoval", new[] { typeof(bool), typeof(bool) });
            if (tryProcRemoval != null)
            {
                patcher.TryPatchMethod(
                    tryProcRemoval,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInTryProcessRemovalPrefix)),
                    finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInTryProcessRemovalFinalizer)),
                    optional: true,
                    label: "Compat.GameSim.TransitionInComponent.TryProcessCardsPendingRemoval");
            }

            var tickMethod = AccessTools.Method(tiType, "Tick", Type.EmptyTypes);
            if (tickMethod != null)
            {
                patcher.TryPatchMethod(
                    tickMethod,
                    prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(TransitionInTickWatchdogPrefix)),
                    optional: true,
                    label: "Compat.GameSim.TransitionInComponent.Tick.Watchdog");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchTransitionInHour6Guard: " + ex.Message);
        }
    }

    private static bool TransitionInTryProcessRemovalPrefix(object __instance, ref Task __result)
    {
        if (__instance == null || (__instance is UnityEngine.Object uo && uo == null))
        {
            __result = Task.CompletedTask;
            return false;
        }
        try
        {
            if (_tiPendingRemovalModelField != null)
            {
                var dm = _tiPendingRemovalModelField.GetValue(__instance);
                if (dm == null || (dm is UnityEngine.Object dmuo && dmuo == null))
                {
                    __result = Task.CompletedTask;
                    return false;
                }
            }
        }
        catch { }
        return true;
    }

    private static void PurgePendingRemovalZombieNodeOnMain(object tiInstance, string reason)
    {
        if (tiInstance == null || (tiInstance is UnityEngine.Object uo && uo == null) || _tiPendingRemovalModelField == null)
            return;
        try
        {
            var rawDm = _tiPendingRemovalModelField.GetValue(tiInstance);
            if (rawDm is not TheBazaar.SequenceFramework.NodeSequenceDataModel dm || dm == null)
                return;

            var sp = TheBazaar.Data.SequenceProcessor;
            IList nodes = null;
            bool inProcessor = false;
            if (sp != null)
            {
                var nodesField = _lsuSeqProcNodeModelsField
                    ?? sp.GetType().GetField("_nodeSequenceDataModels", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                nodes = nodesField?.GetValue(sp) as IList;
                inProcessor = nodes != null ? nodes.Contains(dm) : sp.IsNodeActive(dm);
            }

            bool wasSpawned = dm.IsSpawned;
            if (!inProcessor && !wasSpawned)
            {
                // 节点既不在 SequenceProcessor 队列中也不处于已生成态，无需驱逐亦不刷误告警
                return;
            }

            // 严格对齐原版 SequenceProcessor.cs:101, 164-166：先归池存活组件，再移除队列节点与复位状态，避免 Remove 先置空 SpawnedNodeSequenceComponent 导致漏归池
            var comp = dm.SpawnedNodeSequenceComponent;
            if (!object.ReferenceEquals(comp, null) && comp != null)
            {
                try { comp.NodeSequence?.ReturnToPool(); } catch { }
            }

            if (nodes != null)
            {
                if (inProcessor)
                {
                    nodes.Remove(dm);
                }
                ResetNodeSequenceModelSafe(dm);
            }
            else if (sp != null)
            {
                _seqProcRemoveModelMethod ??= AccessTools.Method(sp.GetType(), "RemoveNodeSequenceDataModel", new[] { typeof(TheBazaar.SequenceFramework.NodeSequenceDataModel) });
                if (_seqProcRemoveModelMethod != null && inProcessor)
                {
                    try { _seqProcRemoveModelMethod.Invoke(sp, new object[] { dm }); } catch { }
                }
                ResetNodeSequenceModelSafe(dm);
            }
            else
            {
                ResetNodeSequenceModelSafe(dm);
            }

            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[EndlessSkillGuard]: 已驱逐 SequenceProcessor 残留 _cardsPendingRemovalDataModel 防死等 (reason={reason}, inProc={inProcessor}, wasSpawned={wasSpawned})");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning($"CompatAuditPatch.PurgePendingRemovalZombieNodeOnMain({reason}): {ex.Message}");
        }
    }

    private static void PurgePendingRemovalAndDrainStaleNowOrMain(object tiInstance, string reason)
    {
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            PurgePendingRemovalZombieNodeOnMain(tiInstance, reason);
            DrainStaleCardsPendingRemovalOnMain(reason);
        }
        else
        {
            PostToMainThread(() =>
            {
                PurgePendingRemovalZombieNodeOnMain(tiInstance, reason);
                DrainStaleCardsPendingRemovalOnMain(reason);
            });
        }
    }

    private static Exception TransitionInTryProcessRemovalFinalizer(object __instance, Exception __exception, ref Task __result)
    {
        if (__exception != null)
        {
            int cnt = Interlocked.Increment(ref _pendingRemovalNreGuardedCount);
            if (cnt <= 3 || cnt % 25 == 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[EndlessSkillGuard]: TryProcessCardsPendingRemoval 同步异常已拦截防中断发牌 (count={cnt}): {__exception.GetType().Name}: {__exception.Message}");
            }
            PurgePendingRemovalAndDrainStaleNowOrMain(__instance, "SyncException");
            __result = Task.CompletedTask;
            return null;
        }

        if (__result == null)
        {
            __result = Task.CompletedTask;
            return null;
        }

        if (__result.IsCompleted)
        {
            if (__result.IsFaulted)
            {
                int cnt = Interlocked.Increment(ref _pendingRemovalNreGuardedCount);
                var baseEx = __result.Exception?.GetBaseException();
                if (cnt <= 3 || cnt % 25 == 0)
                {
                    BazaarLauncherPlugin.Log?.LogWarning(
                        $"CompatAuditPatch[EndlessSkillGuard]: TryProcessCardsPendingRemoval 同步 Fault 已拦截 (count={cnt}): {baseEx?.GetType().Name}: {baseEx?.Message}");
                }
                PurgePendingRemovalAndDrainStaleNowOrMain(__instance, "SyncFault");
                __result = Task.CompletedTask;
            }
            return null;
        }

        __result = WrapSafePendingRemovalTask(__result, __instance);
        return null;
    }

    private static async Task WrapSafePendingRemovalTask(Task inner, object tiInstance)
    {
        try
        {
            await inner;
        }
        catch (OperationCanceledException)
        {
            // 切场/退局取消属正常路径，直接静默收口
        }
        catch (Exception ex) when (ex is NullReferenceException or MissingReferenceException or ObjectDisposedException or InvalidOperationException)
        {
            int cnt = Interlocked.Increment(ref _pendingRemovalNreGuardedCount);
            if (cnt <= 3 || cnt % 25 == 0)
            {
                BazaarLauncherPlugin.Log?.LogWarning(
                    $"CompatAuditPatch[EndlessSkillGuard]: TryProcessCardsPendingRemoval 异步并发空引用已拦截防中断 SpawnCards/Tick (count={cnt}): {ex.GetType().Name}: {ex.Message}");
            }
            // 在主线程时立即原地驱逐并同步排空过期待删旧控制器，严禁推迟到下一帧与后续 SpawnCards/GameStateSync 撞车导致 RemoveExistingCards 按 InstanceId 吞新卡！
            PurgePendingRemovalAndDrainStaleNowOrMain(tiInstance, "AsyncException");
        }
    }

    private static void TransitionInTickWatchdogPrefix(object __instance)
    {
        if (__instance == null || _tiIsProcessingProp == null) return;
        try
        {
            bool isPaused = Time.timeScale <= 0.001f;
            _lastObservedGamePaused = isPaused;

            bool isProc = _tiIsProcessingProp.GetValue(__instance) is bool p && p;
            if (!isProc)
            {
                _tiProcessingElapsedUnpaused = 0f;
                _tiProcessingLastSampleTime = -1f;
                return;
            }

            float now = Time.unscaledTime;
            if (_tiProcessingLastSampleTime < 0f)
            {
                _tiProcessingLastSampleTime = now;
                return;
            }

            float dt = Mathf.Clamp(now - _tiProcessingLastSampleTime, 0f, 1.0f);
            _tiProcessingLastSampleTime = now;

            // 玩家按 ESC/F8 暂停时原版 WaitUntil(runWhilePaused: false) 合法挂起，顺延看门狗绝不误触发 Tick 重入
            if (isPaused)
            {
                return;
            }

            _tiProcessingElapsedUnpaused += dt;
            if (_tiProcessingElapsedUnpaused < TransitionInProcessingTimeoutSeconds)
                return;

            // 仅在非战斗/非终局、无新日过场、且棋盘表现未加载时才判定为异常永久卡死并复位 IsProcessing
            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is ERunState runState &&
                runState is ERunState.Combat or ERunState.PVPCombat or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
            {
                _tiProcessingElapsedUnpaused = 0f;
                return;
            }

            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending())
            {
                _tiProcessingElapsedUnpaused = 0f;
                return;
            }

            var bm = GameInspector.GetBoardManagerCached();
            if (IsUnityObjectAlive(bm) && _bmIsBoardStatePresLoadingProp?.GetValue(bm) is bool loadingPres && loadingPres)
            {
                _tiProcessingElapsedUnpaused = 0f;
                return;
            }

            // 超时自愈前先驱逐 SequenceProcessor 中残留的僵尸 _cardsPendingRemovalDataModel 并排空过期待删卡，防后续每 12s 重入死循环
            PurgePendingRemovalZombieNodeOnMain(__instance, "TickWatchdogTimeout");
            DrainStaleCardsPendingRemovalOnMain("TickWatchdogTimeout");
            ClientLifecycleTruth.TrySyncStaleExperienceBarIfIdle("TransitionInTickWatchdogTimeout", forceUpdateUi: false);

            if (_tiIsProcessingSetter != null)
            {
                _tiIsProcessingSetter.Invoke(__instance, new object[] { false });
            }
            else if (_tiIsProcessingBackingField != null)
            {
                _tiIsProcessingBackingField.SetValue(__instance, false);
            }
            _tiProcessingElapsedUnpaused = 0f;
            _tiProcessingLastSampleTime = -1f;
            int cnt = Interlocked.Increment(ref _transitionInWatchdogResetCount);
            BazaarLauncherPlugin.Log?.LogWarning(
                $"CompatAuditPatch[EndlessSkillGuard]: TransitionInComponent.IsProcessing 超过 {TransitionInProcessingTimeoutSeconds:F0}s（非暂停态）未释放，已驱逐僵尸节点并自愈复位恢复翻牌 (count={cnt})");
        }
        catch { }
    }

    private static int GetHoursInADaySafe()
    {
        try
        {
            if (_dataHoursInADayProp != null && _dataHoursInADayProp.GetValue(null) is int h && h > 0)
            {
                return h;
            }
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L1920", diagEx); }
        return 6;
    }

    /// <summary>
    /// Hour 6 死锁防线 1：在 Hour 6 Choice / TournamentPvpChoice 阶段且不存在真正新一天切场（!IsActive &amp;&amp; !HasPendingDayChanged）时，
    /// 强制解除误设的 _waitForNewDayTransition 锁并返回 false，允许异步发牌后的 PvP 镜像正常翻牌！
    /// </summary>
    private static void TransitionInShouldWaitForNewDayPostfix(object __instance, ref bool __result)
    {
        try
        {
            if (!__result || __instance == null) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState) return;
            if (runState != ERunState.Choice && runState != ERunState.TournamentPvpChoice) return;

            var run = GameInspector.GetDataRun();
            if (run == null) return;
            object hourObj = GameInspector.GetMember(run, "Hour");
            if (hourObj == null) return;
            int curHour = Convert.ToInt32(hourObj);
            int hoursInDay = GetHoursInADaySafe();
            if (curHour != hoursInDay) return;

            // 若确实正在或即将跨日切场，严格尊重原版等待，绝不提前翻牌
            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;

            if (_tiWaitForNewDayField != null && _tiWaitForNewDayField.DeclaringType.IsInstanceOfType(__instance))
            {
                _tiWaitForNewDayField.SetValue(__instance, false);
            }
            __result = false;

            RecordCompatHackHit("H-5", ref _hour6TransitionUnblockedCount, $"Hour{curHour}TransitionInDeadlockUnblocked");
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TransitionInShouldWaitForNewDayPostfix: " + ex.Message);
        }
    }

    /// <summary>
    /// Hour 6 死锁防线 2：在 Hour 5-&gt;6 离场升级或 Hour 6 中途升级（LevelUp 状态）时，
    /// 禁止 TryUpdateClock() 提前将 _waitForNewDayTransition 置为 true，彻底根治升级完回 Hour 6 必现空桌！
    /// </summary>
    private static void TransitionInTryUpdateClockPostfix(object __instance)
    {
        try
        {
            if (__instance == null || _tiWaitForNewDayField == null) return;
            if (!_tiWaitForNewDayField.DeclaringType.IsInstanceOfType(__instance)) return;
            if (_tiWaitForNewDayField.GetValue(__instance) is not bool waiting || !waiting) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState) return;
            if (runState != ERunState.LevelUp && runState != ERunState.Choice && runState != ERunState.TournamentPvpChoice)
                return;

            var run = GameInspector.GetDataRun();
            if (run == null) return;
            object hourObj = GameInspector.GetMember(run, "Hour");
            if (hourObj == null) return;
            if (Convert.ToInt32(hourObj) != GetHoursInADaySafe()) return;

            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;

            _tiWaitForNewDayField.SetValue(__instance, false);
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.TransitionInTryUpdateClockPostfix: " + ex.Message);
        }
    }

    /// <summary>
    /// Hour 6 死锁防线 3（1.2s 兜底翻牌看门狗）：进入 Hour 6 Choice 后 1.2s 检查，
    /// 若 Data.Entities 中存在 PvpEncounter 且 BoardManager.HasCardsToReveal() 为真但仍未翻牌，主动触发一次 TryRevealCards()。
    /// </summary>
    private static void ScheduleHour6ChoiceRevealWatchdogIfNeeded()
    {
        try
        {
            int seq = Interlocked.Increment(ref _hour6WatchdogSeq);
            _ = Task.Delay(1200).ContinueWith(_ =>
            {
                if (Volatile.Read(ref _hour6WatchdogSeq) != seq) return;
                BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() => RunHour6ChoiceRevealWatchdogOnMain(seq));
            }, TaskScheduler.Default);
        }
        catch (Exception diagEx) { global::BazaarLauncher.Core.DiagLog.SwallowOnce("CompatAuditPatch.GameSim:L2035", diagEx); }
    }

    private static void RunHour6ChoiceRevealWatchdogOnMain(int expectedSeq)
    {
        try
        {
            if (Volatile.Read(ref _hour6WatchdogSeq) != expectedSeq) return;

            var dataState = GameInspector.GetDataCurrentState();
            if (GameInspector.GetMember(dataState, "StateName") is not ERunState runState) return;
            if (runState != ERunState.Choice && runState != ERunState.TournamentPvpChoice) return;

            var run = GameInspector.GetDataRun();
            if (run == null) return;
            object hourObj = GameInspector.GetMember(run, "Hour");
            if (hourObj == null || Convert.ToInt32(hourObj) != GetHoursInADaySafe()) return;

            if (ClientLifecycleTruth.IsNewDayTransitionActiveOrPending()) return;

            // 确认 Data.Entities 中确实存在 PvpEncounter
            bool hasPvpCard = false;
            var entities = GameInspector.GetDataEntities();
            if (entities != null)
            {
                foreach (DictionaryEntry kv in entities)
                {
                    if (kv.Value is ICard c && c.Type == ECardType.PvpEncounter)
                    {
                        hasPvpCard = true;
                        break;
                    }
                }
            }
            if (!hasPvpCard) return;

            var bm = GameInspector.GetBoardManagerCached();
            if (!IsUnityObjectAlive(bm) || _bmHasCardsToRevealMethod == null) return;
            if (_bmHasCardsToRevealMethod.Invoke(bm, null) is not bool hasToReveal || !hasToReveal) return;

            var ti = GetStaticDataMember("TransitionIn");
            if (!IsUnityObjectAlive(ti)) return;

            if (_tiIsProcessingProp != null && _tiIsProcessingProp.DeclaringType.IsInstanceOfType(ti)
                && _tiIsProcessingProp.GetValue(ti) is bool proc && proc)
            {
                return;
            }

            if (_tiWaitForNewDayField != null && _tiWaitForNewDayField.DeclaringType.IsInstanceOfType(ti))
            {
                _tiWaitForNewDayField.SetValue(ti, false);
            }

            if (_tiTryRevealCardsMethod != null && _tiTryRevealCardsMethod.DeclaringType.IsInstanceOfType(ti))
            {
                _ = _tiTryRevealCardsMethod.Invoke(ti, null);
                RecordCompatHackHit("H-5", ref _hour6WatchdogRevealCount, "Hour6WatchdogFallbackTryRevealCards");
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.RunHour6ChoiceRevealWatchdogOnMain: " + ex.Message);
        }
    }

    // ── 英雄切换全链路韧性防线（HeroSelectDisplay / SkinEditComponent / SoundMenuHandler）──
    private static FieldInfo _hsdLoadedAssetField;
    private static MethodInfo _hsdCreateNewSkinMethod;
    private static FieldInfo _secActiveGameObjectField;
    private static FieldInfo _secCachedSkinsField;
    private static readonly ConcurrentDictionary<Type, Func<object, object>> _spineSkeletonGetterCache = new();
    private static readonly ConcurrentDictionary<string, byte> _heroSwitchGuardLogged = new(StringComparer.Ordinal);

    private static void PatchHeroSwitchResilienceGuards(SafeHarmonyPatcher patcher)
    {
        try
        {
            // 1) HeroSelectDisplay.CreateNewSkin：非默认皮肤实例/加载异常时自动清空 _loadedAsset 并回退默认皮肤
            var hsdType = AccessTools.TypeByName("HeroSelectDisplay");
            if (hsdType != null)
            {
                _hsdLoadedAssetField = AccessTools.Field(hsdType, "_loadedAsset");
                _hsdCreateNewSkinMethod = AccessTools.Method(
                    hsdType,
                    "CreateNewSkin",
                    new[]
                    {
                        typeof(EHero),
                        typeof(BazaarCollectionLoadout),
                        typeof(bool),
                        typeof(bool),
                        typeof(bool),
                        typeof(CancellationToken),
                    });

                if (_hsdCreateNewSkinMethod != null)
                {
                    patcher.TryPatchMethod(
                        _hsdCreateNewSkinMethod,
                        postfix: AccessTools.Method(typeof(CompatAuditPatch), nameof(HeroSelectDisplayCreateNewSkinPostfix)),
                        optional: true,
                        label: "Compat.GameSim.HeroSelectDisplay.CreateNewSkin");
                }
            }

            // 2) SkinEdit.SkinEditComponent：切英雄快速销毁或 Spine 骨架缺失时防止 NRE / MissingReferenceException
            var secType = AccessTools.TypeByName("SkinEdit.SkinEditComponent");
            if (secType != null)
            {
                _secActiveGameObjectField = AccessTools.Field(secType, "_activeGameObject");
                _secCachedSkinsField = AccessTools.Field(secType, "_cachedSkins");

                var refreshMethod = AccessTools.Method(secType, "RefreshCachedSkins", Type.EmptyTypes);
                if (refreshMethod != null)
                {
                    patcher.TryPatchMethod(
                        refreshMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditRefreshCachedSkinsPrefix)),
                        optional: true,
                        label: "Compat.GameSim.SkinEditComponent.RefreshCachedSkins");
                }

                var fadeInMethod = AccessTools.Method(secType, "FadeIn", new[] { typeof(float), typeof(float) });
                if (fadeInMethod != null)
                {
                    patcher.TryPatchMethod(
                        fadeInMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditFadePrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditFadeFinalizer)),
                        optional: true,
                        label: "Compat.GameSim.SkinEditComponent.FadeIn");
                }

                var fadeOutMethod = AccessTools.Method(secType, "FadeOut", new[] { typeof(float), typeof(float) });
                if (fadeOutMethod != null)
                {
                    patcher.TryPatchMethod(
                        fadeOutMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditFadePrefix)),
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditFadeFinalizer)),
                        optional: true,
                        label: "Compat.GameSim.SkinEditComponent.FadeOut");
                }

                var setVfxMethod = AccessTools.Method(secType, "SetVFX", new[] { typeof(GameObject), typeof(bool), typeof(List<Transform>) });
                if (setVfxMethod != null)
                {
                    patcher.TryPatchMethod(
                        setVfxMethod,
                        prefix: AccessTools.Method(typeof(CompatAuditPatch), nameof(SkinEditSetVfxPrefix)),
                        optional: true,
                        label: "Compat.GameSim.SkinEditComponent.SetVFX");
                }
            }

            // 3) TheBazaar.SoundMenuHandler：隔离 FMOD / 菜单切英雄语音异常，防止打断 Events.HeroChanged 广播链
            var smhType = AccessTools.TypeByName("TheBazaar.SoundMenuHandler");
            if (smhType != null)
            {
                var setHeroMethod = AccessTools.Method(smhType, "SetHero", new[] { typeof(EHero) });
                if (setHeroMethod != null)
                {
                    patcher.TryPatchMethod(
                        setHeroMethod,
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SoundMenuHandlerSetHeroFinalizer)),
                        optional: true,
                        label: "Compat.GameSim.SoundMenuHandler.SetHero");
                }

                var playEquipVoMethod = AccessTools.Method(smhType, "PlayEquipCollectionsVO");
                if (playEquipVoMethod != null)
                {
                    patcher.TryPatchMethod(
                        playEquipVoMethod,
                        finalizer: AccessTools.Method(typeof(CompatAuditPatch), nameof(SoundMenuHandlerPlayEquipVoFinalizer)),
                        optional: true,
                        label: "Compat.GameSim.SoundMenuHandler.PlayEquipCollectionsVO");
                }
            }
        }
        catch (Exception ex)
        {
            BazaarLauncherPlugin.Log?.LogWarning("CompatAuditPatch.PatchHeroSwitchResilienceGuards: " + ex.Message);
        }
    }

    private static void LogHeroSwitchGuardOnce(string key, string message)
    {
        if (_heroSwitchGuardLogged.Count < 128 && _heroSwitchGuardLogged.TryAdd(key, 1))
        {
            BazaarLauncherPlugin.Log?.LogWarning(message);
        }
    }

    private static void HeroSelectDisplayCreateNewSkinPostfix(
        object __instance,
        EHero __0,
        BazaarCollectionLoadout __1,
        bool __2,
        bool __3,
        bool __4,
        CancellationToken __5,
        ref Task __result)
    {
        if (__result == null) return;
        __result = WrapHeroSelectCreateNewSkinTaskAsync(__instance, __0, __1, __2, __3, __4, __5, __result);
    }

    private static async Task WrapHeroSelectCreateNewSkinTaskAsync(
        object instance,
        EHero hero,
        BazaarCollectionLoadout loadout,
        bool forceEnable,
        bool forceDefault,
        bool leftView,
        CancellationToken cancellationToken,
        Task originalTask)
    {
        try
        {
            await originalTask;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, $"CreateNewSkin:{hero}:{forceDefault}");
            LogHeroSwitchGuardOnce(
                $"createNewSkin:{hero}:{forceDefault}:{ex.GetType().Name}",
                $"[HeroSwitchGuard] HeroSelectDisplay.CreateNewSkin 异常 (hero={hero}, forceDefault={forceDefault}): {ex.Message}");

            if (!forceDefault &&
                IsUnityObjectAlive(instance) &&
                !cancellationToken.IsCancellationRequested &&
                _hsdCreateNewSkinMethod != null)
            {
                try
                {
                    _hsdLoadedAssetField?.SetValue(instance, null);
                    var fallbackTask = _hsdCreateNewSkinMethod.Invoke(
                        instance,
                        new object[] { hero, null, forceEnable, true, leftView, cancellationToken }) as Task;
                    if (fallbackTask != null)
                    {
                        await fallbackTask;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception fbEx)
                {
                    LogHeroSwitchGuardOnce(
                        $"createNewSkinFallback:{hero}:{fbEx.GetType().Name}",
                        $"[HeroSwitchGuard] HeroSelectDisplay 默认皮肤回退异常 (hero={hero}): {fbEx.Message}");
                }
            }
        }
    }

    private static bool SkinEditRefreshCachedSkinsPrefix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;
            var activeGo = _secActiveGameObjectField?.GetValue(__instance);
            if (!IsUnityObjectAlive(activeGo))
            {
                _secCachedSkinsField?.SetValue(__instance, new List<object>());
                RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.RefreshCachedSkins.NullActiveGO");
                return false;
            }
        }
        catch (Exception ex)
        {
            LogHeroSwitchGuardOnce("skinEditRefresh", $"[HeroSwitchGuard] SkinEdit.RefreshCachedSkins 前置拦截异常: {ex.Message}");
            return false;
        }
        return true;
    }

    private static bool SkinEditFadePrefix(object __instance)
    {
        try
        {
            if (!IsUnityObjectAlive(__instance)) return false;
            var activeGo = _secActiveGameObjectField?.GetValue(__instance);
            if (!IsUnityObjectAlive(activeGo)) return false;

            if (_secCachedSkinsField?.GetValue(__instance) is not IList cachedSkins)
            {
                RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.Fade.NullCachedSkins");
                return false;
            }

            for (int i = cachedSkins.Count - 1; i >= 0; i--)
            {
                object item = cachedSkins[i];
                if (!IsUnityObjectAlive(item))
                {
                    cachedSkins.RemoveAt(i);
                    RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.Fade.DeadSkinPruned");
                    continue;
                }

                var getter = GetOrBuildSpineSkeletonGetter(item.GetType());
                if (getter != null && getter(item) == null)
                {
                    cachedSkins.RemoveAt(i);
                    RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.Fade.NullSkeletonPruned");
                }
            }
        }
        catch (Exception ex)
        {
            LogHeroSwitchGuardOnce("skinEditFadePrefix", $"[HeroSwitchGuard] SkinEdit.Fade 前置拦截异常: {ex.Message}");
            return false;
        }
        return true;
    }

    private static Exception SkinEditFadeFinalizer(Exception __exception)
    {
        if (__exception != null)
        {
            RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.Fade.Exception");
            LogHeroSwitchGuardOnce(
                $"skinEditFadeEx:{__exception.GetType().Name}",
                $"[HeroSwitchGuard] 已拦截 SkinEditComponent Fade 异常: {__exception.Message}");
        }
        return null;
    }

    private static bool SkinEditSetVfxPrefix(object __instance, GameObject __0, List<Transform> __2)
    {
        // Unity 销毁后的 GameObject 处于 fake-null 状态，原版 `skinPlacement?.transform` 不会判空而抛 MissingReferenceException
        if (!IsUnityObjectAlive(__instance) || __0 == null || __2 == null)
        {
            RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SkinEdit.SetVFX.DestroyedTarget");
            return false;
        }
        return true;
    }

    private static Func<object, object> GetOrBuildSpineSkeletonGetter(Type runtimeType)
    {
        if (runtimeType == null) return null;
        return _spineSkeletonGetterCache.GetOrAdd(runtimeType, static t =>
        {
            var prop = t.GetProperty("Skeleton", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.GetIndexParameters().Length == 0)
            {
                return obj => prop.GetValue(obj, null);
            }
            var field = t.GetField("skeleton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                return obj => field.GetValue(obj);
            }
            return null;
        });
    }

    private static Exception SoundMenuHandlerSetHeroFinalizer(Exception __exception, EHero __0)
    {
        if (__exception != null)
        {
            RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, $"SoundMenuHandler.SetHero:{__0}");
            LogHeroSwitchGuardOnce(
                $"soundSetHero:{__0}:{__exception.GetType().Name}",
                $"[HeroSwitchGuard] 已拦截 SoundMenuHandler.SetHero({__0}) 音频异常，避免打断英雄切换广播: {__exception.Message}");
        }
        return null;
    }

    private static Exception SoundMenuHandlerPlayEquipVoFinalizer(Exception __exception)
    {
        if (__exception != null)
        {
            RecordCompatHackHit("HeroSwitch", ref _heroSwitchGuardRecoveredCount, "SoundMenuHandler.PlayEquipCollectionsVO");
            LogHeroSwitchGuardOnce(
                $"soundEquipVo:{__exception.GetType().Name}",
                $"[HeroSwitchGuard] 已拦截 SoundMenuHandler.PlayEquipCollectionsVO 异常: {__exception.Message}");
        }
        return null;
    }

}
