using System.Runtime.CompilerServices;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

/// <summary>
/// 光环引擎：支持全部 6 种 TAuraAction*，每当棋盘位置或属性变化时动态重算光环效果；
/// 内置编译期不可变光环元数据缓存、线程局部缓冲复用、O(1) 卡牌归属快表、写集驱动的 Pass 2..5 依赖分区剪枝与迭代收敛早停机制，
/// 并支持 SelectionSet 货架光环与飞行跃迁事件派发。
/// </summary>
public static class AuraEngine
{
    /// <summary>成环光环（左脚踩右脚）单属性面板封顶上限（与 <see cref="SafeMath.CardAttributeCap"/> 单一真相源对齐为 999,999），不影响无尽百万血量或结构类属性。</summary>
    public const double CyclicAuraCap = SafeMath.CardAttributeCap;

    private static readonly List<AuraFlyingTransition> EmptyFlyingTransitions = new(0);
    private static readonly ConditionalWeakTable<AuraDefinition, AuraCompiledMeta> CompiledMetaCache = new();

    public readonly record struct AuraFlyingTransition(
        PlayerState Owner,
        CardInstance? SourceCard,
        CardInstance TargetCard,
        bool StartedFlying);

    /// <summary>单条光环在一次收敛重算后的最终生效目标集合快照（P1-09，供战斗/局外差量发射 EffectAuraExecuted）。</summary>
    public readonly record struct AuraEffectTargetsSnapshot(
        string SourceCardInstanceId,
        string AuraId,
        IReadOnlyList<string> TargetCardInstanceIds,
        IReadOnlyList<string> TargetPlayerIds);

    /// <summary>由基础战斗/局外种子派生独立的光环确定性随机种子，彻底隔离战斗主 RNG。</summary>
    public static int DeriveDeterministicAuraSeed(int baseSeed)
    {
        unchecked
        {
            uint x = (uint)baseSeed ^ 0x5A7B1E3Du;
            x ^= x >> 16;
            x *= 0x7FEB352Du;
            x ^= x >> 15;
            x *= 0x846CA68Bu;
            x ^= x >> 16;
            return (int)(x & 0x7FFFFFFFu);
        }
    }

    private static int DeriveFallbackAuraSeed(int day, int hour, string p1Id, string? p2Id)
    {
        unchecked
        {
            int h = HashCode.Combine(day, hour, StringComparer.Ordinal.GetHashCode(p1Id ?? string.Empty),
                p2Id != null ? StringComparer.Ordinal.GetHashCode(p2Id) : 0);
            return DeriveDeterministicAuraSeed(h);
        }
    }

    /// <summary>
    /// 真随机目标光环（带显式 TargetCount 的 TTargetCardRandom）与 TRangeValue 光环的粘性锁定表。
    /// 保证目标存活且满足条件时跨 Pass、局外静止与普通属性波动期间纹丝不动，仅在首次或目标失效时以独立种子确定性重选。
    /// </summary>
    public sealed class AuraRandomLockState
    {
        internal sealed class LockedEntry
        {
            public string[] TargetIds = Array.Empty<string>();
            public double? RangeValue;
            public int Epoch;
        }

        internal readonly Dictionary<(string SourceCardId, string AuraId, int NodeSlot), LockedEntry> Entries = new();

        public int Count => Entries.Count;

        public void Clear() => Entries.Clear();

        public AuraRandomLockState Clone()
        {
            var copy = new AuraRandomLockState();
            foreach (var (k, v) in Entries)
            {
                copy.Entries[k] = new LockedEntry
                {
                    TargetIds = v.TargetIds.Length > 0 ? (string[])v.TargetIds.Clone() : Array.Empty<string>(),
                    RangeValue = v.RangeValue,
                    Epoch = v.Epoch
                };
            }
            return copy;
        }
    }

    /// <summary>
    /// 成环光环（左脚踩右脚）粘性步进运行态：
    /// 记录成环子图依赖边拓扑签名、上一轮经 999999 封顶钳制后的净成环光环增量与活跃增长标志；
    /// 拆环/移位断边/摧毁/变形/换附魔时签名失配立即全清零重置，全员撞顶或收敛后自动停机短路。
    /// </summary>
    public sealed class CyclicAuraState
    {
        internal readonly record struct CardAttrDelta(CardInstance Target, string Attr, double NetAdd, double NetAddMult, double NetMult);
        internal readonly record struct EnchCardAttrDelta(CardInstance Target, string Attr, string? EnchOwner, double NetAdd, double NetAddMult, double NetMult);
        internal readonly record struct PlayerAttrDelta(PlayerState Target, string Attr, double NetAdd, double NetAddMult, double NetMult);

        public ulong TopologyHash { get; internal set; }
        public bool HasActiveCycle { get; internal set; }
        public bool IsActivelyGrowing { get; internal set; }
        public int LastSteppedTimeMs { get; internal set; } = int.MinValue;
        public int StepCount { get; internal set; }

        internal ulong LastNonCyclicInputHash { get; set; }
        internal int SubBeatsPerStep { get; set; } = 1;

        internal readonly List<CardAttrDelta> PrevCardDeltas = new(16);
        internal readonly List<EnchCardAttrDelta> PrevEnchCardDeltas = new(8);
        internal readonly List<PlayerAttrDelta> PrevPlayerDeltas = new(4);
        internal readonly List<(CardInstance Target, string Tag)> PrevCardTags = new(4);
        internal readonly List<(CardInstance Target, string Tag)> PrevCardRemovedTags = new(4);
        internal readonly List<(CardInstance Target, CardInstance Source)> PrevFlyingGranters = new(4);
        internal readonly List<AuraEffectTargetsSnapshot> PrevSnapshots = new(8);

        public void Reset()
        {
            TopologyHash = 0;
            HasActiveCycle = false;
            IsActivelyGrowing = false;
            LastSteppedTimeMs = int.MinValue;
            StepCount = 0;
            LastNonCyclicInputHash = 0;
            SubBeatsPerStep = 1;
            ClearPrevPayload();
        }

        internal void ClearPrevPayload()
        {
            PrevCardDeltas.Clear();
            PrevEnchCardDeltas.Clear();
            PrevPlayerDeltas.Clear();
            PrevCardTags.Clear();
            PrevCardRemovedTags.Clear();
            PrevFlyingGranters.Clear();
            PrevSnapshots.Clear();
        }
    }

    /// <summary>快速检查双方是否处于活跃增长中的成环光环状态（供战斗 50ms 主循环 O(1) 零开销门控）。</summary>
    public static bool HasActiveGrowingCycle(PlayerState p1, PlayerState? p2 = null, CyclicAuraState? cyclicState = null)
    {
        var st = cyclicState ?? p1.CyclicAuraRuntime ?? p2?.CyclicAuraRuntime;
        return st != null && st.HasActiveCycle && st.IsActivelyGrowing;
    }

    internal enum AuraActionKind : byte
    {
        Unknown = 0,
        CardModifyAttribute = 1,
        PlayerModifyAttribute = 2,
        CardAddTagsList = 3,
        CardAddTagsBySource = 4,
        CardRemoveTagsList = 5,
        CardRemoveTagsBySource = 6,
    }

    /// <summary>
    /// 不可变 <see cref="AuraDefinition"/> 的编译期元数据缓存（首次遇到时构建，随仓库自动 GC）：
    /// 预解析作用域、目标分区、动作类型、输出写集与保守输入读集，供 AuraEngine Pass 2..5 依赖分区剪枝与 CombatSimulator 精确脏追踪共享。
    /// </summary>
    internal sealed class AuraCompiledMeta
    {
        public bool WorksInCombat;
        public bool WorksInOutOfCombat;
        public bool ActiveInHand;
        public bool ActiveInStashCombat;
        public bool ActiveInStashOutOfCombat;

        public AuraActionKind ActionKind;
        public bool IsSelectionSetTarget;
        public string AttrName = string.Empty;
        public string Operation = "Add";
        public RuleNode? ValNode;
        public double FixedVal;
        public bool PerTargetEval;
        public bool RequireExistingOutputAttr;
        /// <summary>纯 Tooltip 占位光环且写向自身输出宝石属性（如 Pyg's Gym Aura "9" Tooltip Handling），仅用于文本求值，运行期严禁污染卡面属性。</summary>
        public bool SkipTooltipPlaceholderOutput;

        // 写集摘要
        public string? WritesCardAttr;
        public bool WritesSelfCardOnly;
        public string? WritesPlayerAttr;
        public bool WritesCardTags;
        public bool WritesAnyTag;
        public string[] WritesTagNames = Array.Empty<string>();
        /// <summary>纯可见标签变更光环（CardAdd/RemoveTagsList/BySource 且不含 Tiny 等属性伪标签），可先于或独立于数值光环执行确定性不动点收敛。</summary>
        public bool IsPureTagMutation;
        public bool WritesFlying;
        public bool WritesValueOrPrice;
        public bool WritesCooldown;
        public bool WritesTempoCost;
        public bool WritesAmmoMax;
        /// <summary>写 AmmoMax 的光环是否可能将一张卡的 AmmoMax 从 0 变 &gt;0 或从 &gt;0 变 &lt;=0（决定是否写入 "__HasAmmo" 存在性键）。</summary>
        public bool WritesAmmoPresence;

        public const byte StatusMaskGeneric = 1 << 0;
        public const byte StatusMaskFlying = 1 << 1;
        public const byte StatusMaskHeatedChilled = 1 << 2;

        // 保守读集摘要
        public string[] ReadSelfOnlyCardAttrs = Array.Empty<string>();
        public string[] ReadGlobalCardAttrs = Array.Empty<string>();
        public string[] ReadPlayerAttrs = Array.Empty<string>();
        public bool ReadsCardTags;
        public bool ReadsAnyTag;
        public string[] ReadTagNames = Array.Empty<string>();
        public bool ReadsCardStatus;
        public byte StatusReadMask;
        public bool ReadsCardAmmo;
        public bool ReadsSandstorm;
        public bool ReadsTimeOrRandom;
        public bool HasExplicitRandomTarget;
        public bool UseMatchedTargetForPairedExtremeValue;
        public bool IsPureSelfCardConversion;
        public bool ReadsUnknown;
    }

    /// <summary>
    /// 战斗外部输入版本号追踪器（由 CombatSimulator 维护并在各 Mark*Dirty / 强制重算处 O(1) 递增），
    /// 配合 <see cref="CombatAuraPlanCache"/> 实现精确按光环读集判定变动、零清理早退与增量选择性重算。
    /// </summary>
    internal sealed class CombatAuraInputVersions
    {
        public int ForceFullReevalVersion;
        public int OutputAttrSchemaVersion;
        public int TinyVersion;
        public int AmmoVersion;
        public bool HasExternalCardWriters;

        private readonly Dictionary<string, int> _cardAttrVersions = new(StringComparer.OrdinalIgnoreCase);

        public void BumpForceFullReeval() => ForceFullReevalVersion++;
        public void BumpOutputAttrSchema() => OutputAttrSchemaVersion++;
        public void BumpTiny() => TinyVersion++;
        public void BumpAmmo() => AmmoVersion++;

        public void BumpCardAttr(string? attr)
        {
            if (string.IsNullOrEmpty(attr)) return;
            BumpOne(attr);
            if (attr.Equals("Value", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase))
            {
                BumpOne("Value");
                BumpOne("SellPrice");
                BumpOne("BuyPrice");
            }
            else if (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
            {
                BumpOne("CooldownMax");
                BumpOne("Cooldown");
                BumpOne("FlatCooldownReduction");
                BumpOne("PercentCooldownReduction");
                BumpOne("CooldownDisabled");
                if (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                    || attr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
                {
                    BumpOne("__HasCooldown");
                }
            }
            else if (attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase))
            {
                BumpOne("__HasAmmo");
            }
            else if (attr.Equals("TempoCost", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatTempoCostReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentTempoCostReduction", StringComparison.OrdinalIgnoreCase))
            {
                BumpOne("TempoCost");
                BumpOne("FlatTempoCostReduction");
                BumpOne("PercentTempoCostReduction");
            }
        }

        private void BumpOne(string attr)
            => _cardAttrVersions[attr] = _cardAttrVersions.GetValueOrDefault(attr, 0) + 1;

        public int GetCardAttrVersion(string attr)
            => _cardAttrVersions.GetValueOrDefault(attr, 0);
    }

    /// <summary>单条动态 Tier 0 / Tier 1 光环的精确输入索引与输出记忆槽。</summary>
    internal sealed class MemoizedAuraSlot
    {
        public int[] PlayerAttrIndices = Array.Empty<int>();
        public int[] GlobalCardAttrIndices = Array.Empty<int>();
        public byte StatusReadMask;
        public bool ReadsAmmo;
        public bool ReadsSandstorm;
        public bool RequireExistingOutputAttr;
        public bool ReadsSelfOnly;
        public bool NeverMemoize;
        public int LastSourceNonAuraVersion;
        public bool HasOutput;
        public readonly AuraStagingBuffer Output = new();
        public readonly List<(CardInstance Target, CardInstance Source)> FlyingGranters = new(2);
        public readonly List<AuraEffectTargetsSnapshot> CachedSnapshots = new(2);

        public void Reset()
        {
            HasOutput = false;
            Output.Clear();
            FlyingGranters.Clear();
            CachedSnapshots.Clear();
        }
    }

    /// <summary>
    /// 战斗级光环分层计划与增量记忆缓存（由 CombatSimulator 持有，仅在棋盘拓扑/标签/附魔/品质/任务变更时失效）：
    /// 1) 避免同场战斗内 1000+ 次重算重复扫描 300+ 张技能卡与构建依赖分层；
    /// 2) 对不依赖玩家属性/他卡属性/状态/弹药/随机/沙暴的纯静态 Tier 0 光环与独立静态标签光环，在源卡 NonAuraVersion 不变期间直接零求值回放；
    /// 3) 对动态 Tier 0 / Tier 1 / Tier 2 光环建立精确输入读集记忆槽，若本轮无任何光环输出变更则直接零清理早退并跳过快照差量；
    /// 4) 记录上一次实际写入过光环修饰的目标卡/玩家，用精准靶向清理取代全盘 320 卡扫描。
    /// </summary>
    internal sealed class CombatAuraPlanCache
    {
        public bool IsPlanBuilt;
        public bool HasAnyCombatAura;
        public bool AnyAuraWritesFlying;
        public bool AnyAuraWritesAmmoMax;
        public bool HasTagAuras;
        public bool TagAurasDependOnAttrWrites;
        public bool AnyTagAuraReadsTags;
        public bool HasNonPureTagAuras;
        public bool HasRandomOrRangeAura;
        public bool AllTagAurasStatic;
        public bool HasStaticRequireExistingOutputAttr;

        public readonly List<ActiveAuraEntry> ActiveAuras = new(64);
        public readonly List<ActiveAuraEntry> TagAuras = new(16);
        public readonly List<ActiveAuraEntry> IndependentAuras = new(64);
        public readonly List<ActiveAuraEntry> StaticIndependentAuras = new(64);
        public readonly List<ActiveAuraEntry> DynamicIndependentAuras = new(32);
        public readonly List<ActiveAuraEntry> OneHopAuras = new(32);
        public readonly List<int> OneHopLayerEnds = new(4);
        public readonly List<ActiveAuraEntry> CyclicAuras = new(16);

        public bool StaticCacheValid;
        public bool StaticCacheTrackedSnapshots;
        public readonly AuraStagingBuffer CachedIndependentTags = new();
        public readonly AuraStagingBuffer StaticFixedStaging = new();
        public readonly List<AuraEffectTargetsSnapshot> StaticSnapshots = new(64);
        public readonly List<(CardInstance Card, int ExpectedNonAuraVersion)> StaticWatchedSources = new(32);

        // 增量输入版本索引表与记忆槽（仅在 !TagAurasDependOnAttrWrites && !HasNonPureTagAuras 时构建）
        public bool HasFullIncrementalBaseline;
        public bool LastCallTrackedSnapshots;
        public int LastForceFullReevalVersion;
        public int LastOutputAttrSchemaVersion;
        public int LastTinyVersion;
        public int LastAmmoVersion;
        public bool LastSandstorm;
        public ulong LastHasteSlowFreezeFp;
        public ulong LastFlyingFp;
        public ulong LastHeatedChilledFp;
        public ulong LastAmmoFp;
        public ulong LastExternalCardsNonAuraSum;

        public readonly List<string> WatchedPlayerAttrs = new(16);
        public double[] LastPostCommitP1PlayerVals = Array.Empty<double>();
        public double[] LastPostCommitP2PlayerVals = Array.Empty<double>();
        public double[] ScratchCurP1PlayerVals = Array.Empty<double>();
        public double[] ScratchCurP2PlayerVals = Array.Empty<double>();
        public bool[] ScratchChangedPlayerFlags = Array.Empty<bool>();

        public readonly List<string> WatchedGlobalCardAttrs = new(16);
        public int[] LastGlobalCardAttrVers = Array.Empty<int>();
        public int[] ScratchCurGlobalCardAttrVers = Array.Empty<int>();
        public bool[] ScratchChangedCardAttrFlags = Array.Empty<bool>();

        public bool AnyDynamicReadsGenericStatus;
        public bool AnyDynamicReadsFlying;
        public bool AnyDynamicReadsHeatedChilled;
        public bool AnyDynamicReadsAmmo;
        public bool AnyDynamicReadsSandstorm;

        public MemoizedAuraSlot[] DynamicTier0Slots = Array.Empty<MemoizedAuraSlot>();
        public MemoizedAuraSlot[] OneHopSlots = Array.Empty<MemoizedAuraSlot>();

        // Tier 2 聚合外部依赖与收敛结果缓存
        public int[] Tier2PlayerAttrIndices = Array.Empty<int>();
        public int[] Tier2GlobalCardAttrIndices = Array.Empty<int>();
        public byte Tier2StatusReadMask;
        public bool Tier2ReadsAmmo;
        public bool Tier2ReadsSandstorm;
        public bool Tier2RequireExistingOutputAttr;
        public bool Tier2NeverMemoize;
        public readonly List<(CardInstance Card, int ExpectedNonAuraVersion)> Tier2WatchedSources = new(16);
        public readonly AuraStagingBuffer LastTier2Staging = new();
        public readonly List<(CardInstance Target, CardInstance Source)> LastTier2FlyingGranters = new(4);
        public readonly List<AuraEffectTargetsSnapshot> LastTier2Snapshots = new(16);

        public bool HasRecordedAffectedTargets;
        public readonly List<CardInstance> LastAffectedCards = new(32);
        public readonly List<PlayerState> LastAffectedPlayers = new(2);
        private readonly HashSet<CardInstance> _lastAffectedCardSet = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<PlayerState> _lastAffectedPlayerSet = new(ReferenceEqualityComparer.Instance);

        public void InvalidateAll()
        {
            IsPlanBuilt = false;
            StaticCacheValid = false;
            HasFullIncrementalBaseline = false;
            HasRecordedAffectedTargets = false;
            ActiveAuras.Clear();
            TagAuras.Clear();
            IndependentAuras.Clear();
            StaticIndependentAuras.Clear();
            DynamicIndependentAuras.Clear();
            OneHopAuras.Clear();
            OneHopLayerEnds.Clear();
            CyclicAuras.Clear();
            CachedIndependentTags.Clear();
            StaticFixedStaging.Clear();
            StaticSnapshots.Clear();
            StaticWatchedSources.Clear();
            WatchedPlayerAttrs.Clear();
            WatchedGlobalCardAttrs.Clear();
            DynamicTier0Slots = Array.Empty<MemoizedAuraSlot>();
            OneHopSlots = Array.Empty<MemoizedAuraSlot>();
            Tier2WatchedSources.Clear();
            LastTier2Staging.Clear();
            LastTier2FlyingGranters.Clear();
            LastTier2Snapshots.Clear();
            LastAffectedCards.Clear();
            LastAffectedPlayers.Clear();
            _lastAffectedCardSet.Clear();
            _lastAffectedPlayerSet.Clear();
        }

        public void InvalidateStaticStaging()
        {
            StaticCacheValid = false;
            HasFullIncrementalBaseline = false;
            CachedIndependentTags.Clear();
            StaticFixedStaging.Clear();
            StaticSnapshots.Clear();
            StaticWatchedSources.Clear();
        }

        public void BuildIncrementalMetadata()
        {
            HasFullIncrementalBaseline = false;
            WatchedPlayerAttrs.Clear();
            WatchedGlobalCardAttrs.Clear();
            AnyDynamicReadsGenericStatus = false;
            AnyDynamicReadsFlying = false;
            AnyDynamicReadsHeatedChilled = false;
            AnyDynamicReadsAmmo = false;
            AnyDynamicReadsSandstorm = false;
            Tier2WatchedSources.Clear();
            LastTier2Staging.Clear();
            LastTier2FlyingGranters.Clear();
            LastTier2Snapshots.Clear();

            var pMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var gMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            int GetOrAddPlayerIdx(string raw)
            {
                string norm = PlayerState.NormalizeAttributeName(raw);
                if (!pMap.TryGetValue(norm, out int idx))
                {
                    idx = WatchedPlayerAttrs.Count;
                    WatchedPlayerAttrs.Add(norm);
                    pMap[norm] = idx;
                }
                return idx;
            }

            int GetOrAddCardAttrIdx(string attr)
            {
                if (!gMap.TryGetValue(attr, out int idx))
                {
                    idx = WatchedGlobalCardAttrs.Count;
                    WatchedGlobalCardAttrs.Add(attr);
                    gMap[attr] = idx;
                }
                return idx;
            }

            MemoizedAuraSlot BuildSlot(in ActiveAuraEntry e)
            {
                var m = e.Meta;
                var slot = new MemoizedAuraSlot
                {
                    StatusReadMask = m.StatusReadMask,
                    ReadsAmmo = m.ReadsCardAmmo,
                    ReadsSandstorm = m.ReadsSandstorm,
                    RequireExistingOutputAttr = m.RequireExistingOutputAttr,
                    ReadsSelfOnly = m.ReadSelfOnlyCardAttrs.Length > 0,
                    NeverMemoize = m.ReadsUnknown || m.ReadsTimeOrRandom || m.HasExplicitRandomTarget,
                };
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskGeneric) != 0) AnyDynamicReadsGenericStatus = true;
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskFlying) != 0) AnyDynamicReadsFlying = true;
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskHeatedChilled) != 0) AnyDynamicReadsHeatedChilled = true;
                if (m.ReadsCardAmmo) AnyDynamicReadsAmmo = true;
                if (m.ReadsSandstorm) AnyDynamicReadsSandstorm = true;

                if (m.ReadPlayerAttrs.Length > 0)
                {
                    slot.PlayerAttrIndices = new int[m.ReadPlayerAttrs.Length];
                    for (int k = 0; k < m.ReadPlayerAttrs.Length; k++)
                        slot.PlayerAttrIndices[k] = GetOrAddPlayerIdx(m.ReadPlayerAttrs[k]);
                }
                if (m.ReadGlobalCardAttrs.Length > 0)
                {
                    slot.GlobalCardAttrIndices = new int[m.ReadGlobalCardAttrs.Length];
                    for (int k = 0; k < m.ReadGlobalCardAttrs.Length; k++)
                        slot.GlobalCardAttrIndices[k] = GetOrAddCardAttrIdx(m.ReadGlobalCardAttrs[k]);
                }
                return slot;
            }

            DynamicTier0Slots = new MemoizedAuraSlot[DynamicIndependentAuras.Count];
            for (int i = 0; i < DynamicIndependentAuras.Count; i++)
                DynamicTier0Slots[i] = BuildSlot(DynamicIndependentAuras[i]);

            OneHopSlots = new MemoizedAuraSlot[OneHopAuras.Count];
            for (int i = 0; i < OneHopAuras.Count; i++)
                OneHopSlots[i] = BuildSlot(OneHopAuras[i]);

            // 汇总 Tier 2 外部读依赖
            var t2PSet = new HashSet<int>();
            var t2GSet = new HashSet<int>();
            var t2SeenSelf = new HashSet<CardInstance>(ReferenceEqualityComparer.Instance);
            Tier2StatusReadMask = 0;
            Tier2ReadsAmmo = false;
            Tier2ReadsSandstorm = false;
            Tier2RequireExistingOutputAttr = false;
            Tier2NeverMemoize = false;
            for (int i = 0; i < CyclicAuras.Count; i++)
            {
                var ce = CyclicAuras[i];
                var m = ce.Meta;
                Tier2StatusReadMask |= m.StatusReadMask;
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskGeneric) != 0) AnyDynamicReadsGenericStatus = true;
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskFlying) != 0) AnyDynamicReadsFlying = true;
                if ((m.StatusReadMask & AuraCompiledMeta.StatusMaskHeatedChilled) != 0) AnyDynamicReadsHeatedChilled = true;
                if (m.ReadsCardAmmo) { Tier2ReadsAmmo = true; AnyDynamicReadsAmmo = true; }
                if (m.ReadsSandstorm) { Tier2ReadsSandstorm = true; AnyDynamicReadsSandstorm = true; }
                if (m.RequireExistingOutputAttr) Tier2RequireExistingOutputAttr = true;
                if (m.ReadsUnknown || m.ReadsTimeOrRandom || m.HasExplicitRandomTarget) Tier2NeverMemoize = true;
                for (int k = 0; k < m.ReadPlayerAttrs.Length; k++)
                    t2PSet.Add(GetOrAddPlayerIdx(m.ReadPlayerAttrs[k]));
                for (int k = 0; k < m.ReadGlobalCardAttrs.Length; k++)
                    t2GSet.Add(GetOrAddCardAttrIdx(m.ReadGlobalCardAttrs[k]));
                if (m.ReadSelfOnlyCardAttrs.Length > 0 && t2SeenSelf.Add(ce.SourceCard))
                    Tier2WatchedSources.Add((ce.SourceCard, ce.SourceCard.NonAuraVersion));
            }
            Tier2PlayerAttrIndices = t2PSet.Count > 0 ? t2PSet.ToArray() : Array.Empty<int>();
            Tier2GlobalCardAttrIndices = t2GSet.Count > 0 ? t2GSet.ToArray() : Array.Empty<int>();

            int pCount = WatchedPlayerAttrs.Count;
            LastPostCommitP1PlayerVals = pCount > 0 ? new double[pCount] : Array.Empty<double>();
            LastPostCommitP2PlayerVals = pCount > 0 ? new double[pCount] : Array.Empty<double>();
            ScratchCurP1PlayerVals = pCount > 0 ? new double[pCount] : Array.Empty<double>();
            ScratchCurP2PlayerVals = pCount > 0 ? new double[pCount] : Array.Empty<double>();
            ScratchChangedPlayerFlags = pCount > 0 ? new bool[pCount] : Array.Empty<bool>();

            int gCount = WatchedGlobalCardAttrs.Count;
            LastGlobalCardAttrVers = gCount > 0 ? new int[gCount] : Array.Empty<int>();
            ScratchCurGlobalCardAttrVers = gCount > 0 ? new int[gCount] : Array.Empty<int>();
            ScratchChangedCardAttrFlags = gCount > 0 ? new bool[gCount] : Array.Empty<bool>();
        }

        public bool AreStaticWatchedSourcesUnchanged()
        {
            for (int i = 0; i < StaticWatchedSources.Count; i++)
            {
                var (card, expectedVer) = StaticWatchedSources[i];
                if (card.NonAuraVersion != expectedVer)
                    return false;
            }
            return true;
        }

        public bool AreTier2WatchedSourcesUnchanged()
        {
            for (int i = 0; i < Tier2WatchedSources.Count; i++)
            {
                var (card, expectedVer) = Tier2WatchedSources[i];
                if (card.NonAuraVersion != expectedVer)
                    return false;
            }
            return true;
        }

        public void RefreshTier2WatchedSources()
        {
            for (int i = 0; i < Tier2WatchedSources.Count; i++)
            {
                var card = Tier2WatchedSources[i].Card;
                Tier2WatchedSources[i] = (card, card.NonAuraVersion);
            }
        }

        public void ClearLastAffectedAuraModifiers()
        {
            for (int i = 0; i < LastAffectedCards.Count; i++)
            {
                var c = LastAffectedCards[i];
                if (CardHasAppliedAura(c))
                    c.ClearAuraModifiers();
            }
            for (int i = 0; i < LastAffectedPlayers.Count; i++)
            {
                var p = LastAffectedPlayers[i];
                if (p.AuraAdd.Count > 0 || p.AuraAdditiveMult.Count > 0 || p.AuraMult.Count > 0)
                    p.ClearAuraModifiers();
            }
        }

        public void BeginRecordAffectedTargets()
        {
            LastAffectedCards.Clear();
            LastAffectedPlayers.Clear();
            _lastAffectedCardSet.Clear();
            _lastAffectedPlayerSet.Clear();
        }

        public void RecordAffectedFromBuffer(AuraStagingBuffer? buf)
        {
            if (buf == null) return;
            for (int i = 0; i < buf.CardAttrs.Count; i++)
            {
                var t = buf.CardAttrs[i].Target;
                if (_lastAffectedCardSet.Add(t)) LastAffectedCards.Add(t);
            }
            for (int i = 0; i < buf.EnchCardAttrs.Count; i++)
            {
                var t = buf.EnchCardAttrs[i].Target;
                if (_lastAffectedCardSet.Add(t)) LastAffectedCards.Add(t);
            }
            for (int i = 0; i < buf.CardTags.Count; i++)
            {
                var t = buf.CardTags[i].Target;
                if (_lastAffectedCardSet.Add(t)) LastAffectedCards.Add(t);
            }
            for (int i = 0; i < buf.CardRemovedTags.Count; i++)
            {
                var t = buf.CardRemovedTags[i].Target;
                if (_lastAffectedCardSet.Add(t)) LastAffectedCards.Add(t);
            }
            for (int i = 0; i < buf.PlayerAttrs.Count; i++)
            {
                var p = buf.PlayerAttrs[i].Target;
                if (_lastAffectedPlayerSet.Add(p)) LastAffectedPlayers.Add(p);
            }
        }

        public void EndRecordAffectedTargets()
        {
            HasRecordedAffectedTargets = true;
        }
    }

    internal readonly struct ActiveAuraEntry
    {
        public readonly CardInstance SourceCard;
        public readonly AuraDefinition Aura;
        public readonly AuraCompiledMeta Meta;
        public readonly bool IsP1;
        public readonly bool IsEnchAura;

        public ActiveAuraEntry(CardInstance sourceCard, AuraDefinition aura, AuraCompiledMeta meta, bool isP1, bool isEnchAura)
        {
            SourceCard = sourceCard;
            Aura = aura;
            Meta = meta;
            IsP1 = isP1;
            IsEnchAura = isEnchAura;
        }
    }

    private sealed class SelfCardAttrComparer : IEqualityComparer<(CardInstance Card, string Attr)>
    {
        public static readonly SelfCardAttrComparer Instance = new();

        public bool Equals((CardInstance Card, string Attr) x, (CardInstance Card, string Attr) y)
            => ReferenceEquals(x.Card, y.Card) && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((CardInstance Card, string Attr) obj)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Card), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Attr));
    }

    private sealed class SelfCardEnchAttrComparer : IEqualityComparer<(CardInstance Card, string Attr, string? EnchOwner)>
    {
        public static readonly SelfCardEnchAttrComparer Instance = new();

        public bool Equals((CardInstance Card, string Attr, string? EnchOwner) x, (CardInstance Card, string Attr, string? EnchOwner) y)
            => ReferenceEquals(x.Card, y.Card)
               && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.EnchOwner, y.EnchOwner, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((CardInstance Card, string Attr, string? EnchOwner) obj)
            => HashCode.Combine(
                RuntimeHelpers.GetHashCode(obj.Card),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Attr),
                obj.EnchOwner != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj.EnchOwner) : 0);
    }

    private sealed class PlayerAttrComparer : IEqualityComparer<(PlayerState Player, string Attr)>
    {
        public static readonly PlayerAttrComparer Instance = new();

        public bool Equals((PlayerState Player, string Attr) x, (PlayerState Player, string Attr) y)
            => ReferenceEquals(x.Player, y.Player) && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((PlayerState Player, string Attr) obj)
            => HashCode.Combine(RuntimeHelpers.GetHashCode(obj.Player), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Attr));
    }

    private sealed class ThreadScratch
    {
        public bool InUse;
        public readonly AuraStagingBuffer FixedStaging = new();
        public readonly AuraStagingBuffer Tier1StagingA = new();
        public readonly AuraStagingBuffer Tier1StagingB = new();
        public readonly AuraStagingBuffer StagingA = new();
        public readonly AuraStagingBuffer StagingB = new();
        public readonly AuraStagingBuffer TagStagingA = new();
        public readonly AuraStagingBuffer TagStagingB = new();
        public readonly AuraStagingBuffer TagStagingScratch = new();
        public readonly Dictionary<CardInstance, bool> WasFlying = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<CardInstance, CardInstance> FixedFlyingGranters = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<CardInstance, CardInstance> Tier1FlyingGranters = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<CardInstance, CardInstance> FlyingGranters = new(ReferenceEqualityComparer.Instance);
        public readonly RuleExecutionContext AuraCtx = RuleExecutionContext.CreatePoolableForAura();
        public readonly List<CardInstance> TargetCards = new(16);
        public readonly List<CardInstance> SourceCards = new(8);
        public readonly List<PlayerState> TargetPlayers = new(2);
        public readonly HashSet<string> SeenTags = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> TagList = new(8);
        public readonly HashSet<CardInstance> ExternalDedupSet = new(ReferenceEqualityComparer.Instance);
        public readonly List<CardInstance> ExternalDedupList = new(8);
        public readonly List<ActiveAuraEntry> ActiveAuras = new(64);
        public readonly List<ActiveAuraEntry> TagAuras = new(16);
        public readonly List<ActiveAuraEntry> NonTagAuras = new(64);
        public readonly List<ActiveAuraEntry> IndependentAuras = new(64);
        public readonly List<ActiveAuraEntry> RestAuras = new(32);
        public readonly List<ActiveAuraEntry> NextRestAuras = new(32);
        public readonly List<ActiveAuraEntry> OneHopAuras = new(32);
        public readonly List<int> OneHopLayerEnds = new(4);
        public readonly List<ActiveAuraEntry> CyclicAuras = new(16);
        public readonly List<ActiveAuraEntry> CyclicCrossAuras = new(16);
        public readonly List<ActiveAuraEntry> CyclicSelfAuras = new(16);
        public readonly AuraStagingBuffer BeatCrossStaging = new();
        public readonly AuraStagingBuffer BeatSelfStaging = new();
        public readonly AuraStagingBuffer SingleAuraProbe = new();
        public readonly Dictionary<CardInstance, CardInstance> SingleAuraFlying = new(ReferenceEqualityComparer.Instance);
        public readonly List<CardInstance> SortedCandidates = new(16);
        public readonly List<string> TempIdList = new(16);
        public readonly HashSet<string> TempAttrSet = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<(CardInstance Card, string Attr), (double NonCyclicVal, double BaseAdd, double BaseAddMult, double BaseMult)> CyclicCardBaselines = new(SelfCardAttrComparer.Instance);
        public readonly Dictionary<(CardInstance Card, string Attr, string? EnchOwner), (double NonCyclicVal, double BaseAdd, double BaseAddMult, double BaseMult)> CyclicEnchBaselines = new(SelfCardEnchAttrComparer.Instance);
        public readonly Dictionary<(PlayerState Player, string Attr), (double NonCyclicVal, double BaseAdd, double BaseAddMult, double BaseMult)> CyclicPlayerBaselines = new(PlayerAttrComparer.Instance);
        public readonly HashSet<string> WrittenGlobalCardAttrs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<(CardInstance Card, string Attr)> WrittenSelfCardAttrs = new(SelfCardAttrComparer.Instance);
        public readonly HashSet<string> WrittenSelfAttrNames = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> WrittenPlayerAttrs = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> WrittenTagNames = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> TagWrittenTagNames = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> LocalCardOwnerMap = new(ReferenceEqualityComparer.Instance);
    }

    [ThreadStatic]
    private static ThreadScratch? t_scratch;

    /// <summary>可选线程局部性能剖析计数器（仅压测/诊断开启，生产环境为 null 零开销）。</summary>
    internal sealed class AuraPerfCounter
    {
        public int RecalcCalls;
        public int NonEmptyRecalcCalls;
        public int TotalPasses;
        public int AppliedAurasEvaluated;
        public long ElapsedStopwatchTicks;
    }

    [ThreadStatic]
    internal static AuraPerfCounter? ActivePerfCounter;

    private static ThreadScratch AcquireScratch(out bool pooled)
    {
        var s = t_scratch ??= new ThreadScratch();
        if (!s.InUse)
        {
            s.InUse = true;
            pooled = true;
            return s;
        }
        pooled = false;
        return new ThreadScratch();
    }

    private static void ReleaseScratch(ThreadScratch s, bool pooled)
    {
        s.FixedStaging.Clear();
        s.Tier1StagingA.Clear();
        s.Tier1StagingB.Clear();
        s.StagingA.Clear();
        s.StagingB.Clear();
        s.TagStagingA.Clear();
        s.TagStagingB.Clear();
        s.TagStagingScratch.Clear();
        s.WasFlying.Clear();
        s.FixedFlyingGranters.Clear();
        s.Tier1FlyingGranters.Clear();
        s.FlyingGranters.Clear();
        s.TargetCards.Clear();
        s.SourceCards.Clear();
        s.TargetPlayers.Clear();
        s.SeenTags.Clear();
        s.TagList.Clear();
        s.ExternalDedupSet.Clear();
        s.ExternalDedupList.Clear();
        s.ActiveAuras.Clear();
        s.TagAuras.Clear();
        s.NonTagAuras.Clear();
        s.IndependentAuras.Clear();
        s.RestAuras.Clear();
        s.NextRestAuras.Clear();
        s.OneHopAuras.Clear();
        s.OneHopLayerEnds.Clear();
        s.CyclicAuras.Clear();
        s.CyclicCrossAuras.Clear();
        s.CyclicSelfAuras.Clear();
        s.BeatCrossStaging.Clear();
        s.BeatSelfStaging.Clear();
        s.SingleAuraProbe.Clear();
        s.SingleAuraFlying.Clear();
        s.SortedCandidates.Clear();
        s.TempIdList.Clear();
        s.TempAttrSet.Clear();
        s.CyclicCardBaselines.Clear();
        s.CyclicEnchBaselines.Clear();
        s.CyclicPlayerBaselines.Clear();
        s.WrittenGlobalCardAttrs.Clear();
        s.WrittenSelfCardAttrs.Clear();
        s.WrittenSelfAttrNames.Clear();
        s.WrittenPlayerAttrs.Clear();
        s.WrittenTagNames.Clear();
        s.TagWrittenTagNames.Clear();
        s.LocalCardOwnerMap.Clear();
        s.AuraCtx.ClearReferencesForPool();
        if (pooled) s.InUse = false;
    }

    internal static AuraCompiledMeta GetCompiledMeta(AuraDefinition aura)
        => CompiledMetaCache.GetValue(aura, static a => CompileMeta(a));

    private static AuraCompiledMeta CompileMeta(AuraDefinition aura)
    {
        var meta = new AuraCompiledMeta
        {
            WorksInCombat = !string.Equals(aura.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase),
            WorksInOutOfCombat = !string.Equals(aura.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase),
            ActiveInHand = aura.ActiveIn != "StashOnly",
            ActiveInStashCombat = aura.ActiveIn == "StashOnly" || aura.ActiveIn == "HandAndStash",
            ActiveInStashOutOfCombat = aura.ActiveIn != "HandOnly",
        };

        var action = aura.Action;
        if (action == null)
        {
            meta.ActionKind = AuraActionKind.Unknown;
            return meta;
        }

        meta.ActionKind = action.Type switch
        {
            "TAuraActionCardModifyAttribute" => AuraActionKind.CardModifyAttribute,
            "TAuraActionPlayerModifyAttribute" => AuraActionKind.PlayerModifyAttribute,
            "TAuraActionCardAddTagsList" => AuraActionKind.CardAddTagsList,
            "TAuraActionCardAddTagsBySource" => AuraActionKind.CardAddTagsBySource,
            "TAuraActionCardRemoveTagsList" => AuraActionKind.CardRemoveTagsList,
            "TAuraActionCardRemoveTagsBySource" => AuraActionKind.CardRemoveTagsBySource,
            _ => AuraActionKind.Unknown,
        };

        meta.Operation = action.Operation ?? "Add";
        meta.IsSelectionSetTarget = string.Equals(action.Target?.Type, "TTargetCardSection", StringComparison.Ordinal)
            && string.Equals(action.Target?.TargetSection, "SelectionSet", StringComparison.Ordinal);

        if (meta.ActionKind == AuraActionKind.CardModifyAttribute)
        {
            var valNode = action.GetValueNode(GameDatabaseLoader.JsonOptions);
            meta.ValNode = valNode;
            meta.FixedVal = action.GetFixedNumericValue() ?? 0;
            meta.PerTargetEval = valNode != null && ValueAndConditionEvaluator.ContainsNullTargetCardRef(valNode);
            string attr = action.ResolveCardAttributeName("Custom_0");
            meta.AttrName = attr;
            meta.SkipTooltipPlaceholderOutput = CardInstance.IsOutputMagnitudeAttribute(attr)
                && string.Equals(action.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal)
                && !string.IsNullOrEmpty(aura.InternalName)
                && (aura.InternalName.Contains("Tooltip Handling", StringComparison.OrdinalIgnoreCase)
                    || aura.InternalName.EndsWith("Tooltip Aura", StringComparison.OrdinalIgnoreCase));
            meta.RequireExistingOutputAttr = meta.SkipTooltipPlaceholderOutput
                || CardInstance.RequiresExistingOutputAttribute(action.Target, attr, meta.Operation);
            if (meta.SkipTooltipPlaceholderOutput)
                return meta;
            meta.WritesCardAttr = attr;
            meta.WritesSelfCardOnly = string.Equals(action.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal);
            meta.WritesFlying = attr.Equals("Flying", StringComparison.OrdinalIgnoreCase);
            meta.WritesAmmoMax = attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase);
            // 仅当写 AmmoMax 的光环可能把卡牌的 AmmoMax 从 0 变 >0 或从 >0 变 <=0 时才写入 "__HasAmmo" 存在性键；
            // 若目标条件已要求 AmmoMax > 0 且动作是非负加法（Gunner/Ammo Stash/Master Sniper/Depth Charge/The One Potion/Stocked 等），
            // 原本 0 弹药卡不会被命中、原本 >0 弹药卡仍 >0，绝不会翻转存在性，彻底消除同类弹药光环互相锁成伪反馈环。
            meta.WritesAmmoPresence = meta.WritesAmmoMax
                && !(string.Equals(meta.Operation, "Add", StringComparison.OrdinalIgnoreCase)
                    && IsNonNegativeAmmoAddValue(meta.ValNode, meta.FixedVal)
                    && TargetRequiresPositiveAmmoMax(action.Target));
            meta.WritesValueOrPrice = attr.Equals("Value", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("SellPrice", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("BuyPrice", StringComparison.OrdinalIgnoreCase);
            meta.WritesCooldown = attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase);
            meta.WritesTempoCost = attr.Equals("TempoCost", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("FlatTempoCostReduction", StringComparison.OrdinalIgnoreCase)
                || attr.Equals("PercentTempoCostReduction", StringComparison.OrdinalIgnoreCase);
            if (attr.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
            {
                meta.WritesCardTags = true;
                meta.WritesTagNames = new[] { "Tiny" };
            }
            else if (meta.WritesFlying)
            {
                meta.WritesCardTags = true;
                meta.WritesTagNames = new[] { "Flying" };
            }
        }
        else if (meta.ActionKind == AuraActionKind.PlayerModifyAttribute)
        {
            meta.ValNode = action.GetValueNode(GameDatabaseLoader.JsonOptions);
            meta.FixedVal = action.GetFixedNumericValue() ?? 0;
            string pAttr = PlayerState.NormalizeAttributeName(action.ResolvePlayerAttributeName("HealthMax"));
            meta.AttrName = pAttr;
            meta.WritesPlayerAttr = pAttr;
        }
        else if (meta.ActionKind is AuraActionKind.CardAddTagsList or AuraActionKind.CardRemoveTagsList)
        {
            meta.WritesCardTags = true;
            meta.WritesSelfCardOnly = string.Equals(action.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal);
            bool touchesAttributePseudoTag = false;
            if (action.Tags != null && action.Tags.Count > 0)
            {
                var wt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < action.Tags.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(action.Tags[i]))
                    {
                        string cleanTag = action.Tags[i].Trim();
                        wt.Add(cleanTag);
                        if (CardTagContract.IsAttributeBackedStatePseudoTag(cleanTag))
                            touchesAttributePseudoTag = true;
                    }
                }
                if (wt.Count > 0) meta.WritesTagNames = wt.ToArray();
            }
            meta.IsPureTagMutation = !touchesAttributePseudoTag;
        }
        else if (meta.ActionKind is AuraActionKind.CardAddTagsBySource or AuraActionKind.CardRemoveTagsBySource)
        {
            meta.WritesCardTags = true;
            meta.WritesSelfCardOnly = string.Equals(action.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal);
            meta.WritesAnyTag = true;
            meta.ReadsCardTags = true;
            meta.ReadsAnyTag = true;
            meta.IsPureTagMutation = true;
        }

        // 扫描保守输入依赖集合（Prerequisites + Target/Source/Value/Conditions；排除被写入的 action.AttributeType 本身）
        var selfCardAttrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var globalCardAttrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var playerAttrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var readTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (aura.Prerequisites != null)
        {
            for (int i = 0; i < aura.Prerequisites.Count; i++)
                ScanNodeReadDeps(aura.Prerequisites[i], inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        }

        ScanNodeReadDeps(action.Target, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(action.TargetPlayer, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(action.Source, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(action.ReferenceValue, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(meta.ValNode, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(action.GetSingleCondition(GameDatabaseLoader.JsonOptions), inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        foreach (var cond in action.GetConditionList(GameDatabaseLoader.JsonOptions))
            ScanNodeReadDeps(cond, inSelfTarget: false, depth: 0, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);

        if (selfCardAttrs.Count > 0) meta.ReadSelfOnlyCardAttrs = selfCardAttrs.ToArray();
        if (globalCardAttrs.Count > 0) meta.ReadGlobalCardAttrs = globalCardAttrs.ToArray();
        if (playerAttrs.Count > 0) meta.ReadPlayerAttrs = playerAttrs.ToArray();
        if (readTagNames.Count > 0) meta.ReadTagNames = readTagNames.ToArray();

        // 判定是否属于“纯自身属性转换光环”（写自身且仅读自身属性，不读他卡/玩家/随机），用于成环子图的对称两段步进
        meta.IsPureSelfCardConversion = meta.ActionKind == AuraActionKind.CardModifyAttribute
            && meta.WritesSelfCardOnly
            && meta.ReadGlobalCardAttrs.Length == 0
            && meta.ReadPlayerAttrs.Length == 0
            && !meta.ReadsTimeOrRandom
            && !meta.HasExplicitRandomTarget
            && !meta.ReadsUnknown;

        // 通用检测 Ferocious Bite 同类结构：Action.Target 与 Action.Value.Target 均为无 TargetCount 的 TTargetCardRandom，
        // 共享同一极值条件（Highest/Lowest），但 Action.Target 额外带 CanCrit 过滤；命中单目标时直接读被命中目标自身属性
        meta.UseMatchedTargetForPairedExtremeValue = DetectPairedExtremeCanCritMismatch(action, meta);

        return meta;
    }

    private static bool DetectPairedExtremeCanCritMismatch(RuleNode action, AuraCompiledMeta meta)
    {
        if (meta.ActionKind != AuraActionKind.CardModifyAttribute) return false;
        if (action.Target == null || !string.Equals(action.Target.Type, "TTargetCardRandom", StringComparison.Ordinal)) return false;
        if (action.Target.TargetCount != null) return false;

        var valNode = meta.ValNode;
        if (valNode == null) return false;
        if (valNode.Type is not ("TReferenceValueCardAttribute" or "TReferenceValueCardAttributeUnscaled")) return false;
        if (valNode.Target == null || !string.Equals(valNode.Target.Type, "TTargetCardRandom", StringComparison.Ordinal)) return false;
        if (valNode.Target.TargetCount != null) return false;

        var targetCond = action.Target.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        var valCond = valNode.Target.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (targetCond == null || valCond == null) return false;

        if (!ConditionTreeContainsType(targetCond, "TCardConditionalCanCrit")) return false;
        if (ConditionTreeContainsType(valCond, "TCardConditionalCanCrit")) return false;

        var targetExtreme = FindExtremeConditionSignature(targetCond);
        var valExtreme = FindExtremeConditionSignature(valCond);
        return targetExtreme != null && string.Equals(targetExtreme, valExtreme, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ConditionTreeContainsType(RuleNode? cond, string typeName, int depth = 0)
    {
        if (cond == null || depth > 8) return false;
        if (string.Equals(cond.Type, typeName, StringComparison.Ordinal)) return true;
        foreach (var sub in cond.GetConditionList(GameDatabaseLoader.JsonOptions))
        {
            if (ConditionTreeContainsType(sub, typeName, depth + 1))
                return true;
        }
        return false;
    }

    private static string? FindExtremeConditionSignature(RuleNode? cond, int depth = 0)
    {
        if (cond == null || depth > 8) return null;
        if (cond.Type is "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest")
            return $"{cond.Type}:{cond.ResolveCardAttributeName("Ammo", preferAttributeField: true)}";
        foreach (var sub in cond.GetConditionList(GameDatabaseLoader.JsonOptions))
        {
            var found = FindExtremeConditionSignature(sub, depth + 1);
            if (found != null) return found;
        }
        return null;
    }

    private static void RecordCardAttrRead(string? attr, bool selfOnly, AuraCompiledMeta meta, HashSet<string> selfCardAttrs, HashSet<string> globalCardAttrs)
    {
        if (string.IsNullOrWhiteSpace(attr)) return;
        if (selfOnly) selfCardAttrs.Add(attr);
        else globalCardAttrs.Add(attr);

        if (attr.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Freeze", StringComparison.OrdinalIgnoreCase))
        {
            meta.ReadsCardStatus = true;
            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskGeneric;
        }
        else if (attr.Equals("Flying", StringComparison.OrdinalIgnoreCase))
        {
            meta.ReadsCardStatus = true;
            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskFlying;
        }
        else if (attr.Equals("Heated", StringComparison.OrdinalIgnoreCase)
            || attr.Equals("Chilled", StringComparison.OrdinalIgnoreCase))
        {
            meta.ReadsCardStatus = true;
            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskHeatedChilled;
        }
        else if (attr.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
        {
            // 仅当前剩余弹药 Ammo 随每次开火实时消耗；AmmoMax 由 ReadGlobalCardAttrs/ReadSelfOnlyCardAttrs 独立追踪，避免 Gunner 等 AmmoMax>0 光环每发误触发 Tier 2 重算
            meta.ReadsCardAmmo = true;
        }
    }

    private static bool IsNonNegativeAmmoAddValue(RuleNode? valNode, double fixedVal)
    {
        if (valNode == null) return fixedVal >= 0.0;
        if (string.Equals(valNode.Type, "TFixedValue", StringComparison.Ordinal))
            return (valNode.GetFixedNumericValue() ?? fixedVal) >= 0.0;
        if (string.Equals(valNode.Type, "TReferenceValueCardAttribute", StringComparison.Ordinal)
            && string.Equals(valNode.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
        {
            var mod = valNode.Modifier;
            if (mod == null) return true;
            if (string.Equals(mod.ModifyMode, "Multiply", StringComparison.OrdinalIgnoreCase))
            {
                double? mv = mod.Value?.GetFixedNumericValue();
                return mv.HasValue && mv.Value >= 0.0;
            }
            return false;
        }
        return false;
    }

    private static bool TargetRequiresPositiveAmmoMax(RuleNode? target)
    {
        if (target == null) return false;
        if (ConditionRequiresPositiveAmmoMax(target.GetSingleCondition(GameDatabaseLoader.JsonOptions), depth: 0))
            return true;
        foreach (var sub in target.GetConditionList(GameDatabaseLoader.JsonOptions))
        {
            if (ConditionRequiresPositiveAmmoMax(sub, depth: 0))
                return true;
        }
        return false;
    }

    private static bool ConditionRequiresPositiveAmmoMax(RuleNode? cond, int depth)
    {
        if (cond == null || depth > 8) return false;
        if (string.Equals(cond.Type, "TCardConditionalAttribute", StringComparison.Ordinal))
        {
            string attr = cond.ResolveCardAttributeName("Ammo", preferAttributeField: true);
            if (!attr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase)) return false;
            var op = cond.ResolveComparisonOperator();
            if (op == "GreaterThan")
            {
                var cmpNode = cond.GetComparisonValueNode(GameDatabaseLoader.JsonOptions);
                double? val = cmpNode != null
                    ? (string.Equals(cmpNode.Type, "TFixedValue", StringComparison.Ordinal) ? cmpNode.GetFixedNumericValue() : null)
                    : cond.GetFixedComparisonValue();
                return val.HasValue && val.Value >= 0.0;
            }
            if (op == "GreaterThanOrEqual")
            {
                var cmpNode = cond.GetComparisonValueNode(GameDatabaseLoader.JsonOptions);
                double? val = cmpNode != null
                    ? (string.Equals(cmpNode.Type, "TFixedValue", StringComparison.Ordinal) ? cmpNode.GetFixedNumericValue() : null)
                    : cond.GetFixedComparisonValue();
                return val.HasValue && val.Value > 0.0;
            }
            return false;
        }
        if (string.Equals(cond.Type, "TCardConditionalAnd", StringComparison.Ordinal))
        {
            if (ConditionRequiresPositiveAmmoMax(cond.GetSingleCondition(GameDatabaseLoader.JsonOptions), depth + 1))
                return true;
            foreach (var sub in cond.GetConditionList(GameDatabaseLoader.JsonOptions))
            {
                if (ConditionRequiresPositiveAmmoMax(sub, depth + 1))
                    return true;
            }
        }
        return false;
    }

    private static bool IsZeroThresholdCooldownPresence(RuleNode node)
    {
        var op = node.ResolveComparisonOperator();
        if (op is not ("GreaterThan" or "Equal" or "LessThanOrEqual" or "NotEqual"))
            return false;
        var cmpNode = node.GetComparisonValueNode(GameDatabaseLoader.JsonOptions);
        if (cmpNode != null)
            return string.Equals(cmpNode.Type, "TFixedValue", StringComparison.Ordinal)
                && Math.Abs(cmpNode.GetFixedNumericValue() ?? 0.0) < 1e-9;
        double? fixedCmp = node.GetFixedComparisonValue();
        return fixedCmp.HasValue && Math.Abs(fixedCmp.Value) < 1e-9;
    }

    private static void ScanNodeReadDeps(
        RuleNode? node,
        bool inSelfTarget,
        int depth,
        AuraCompiledMeta meta,
        HashSet<string> selfCardAttrs,
        HashSet<string> globalCardAttrs,
        HashSet<string> playerAttrs,
        HashSet<string> readTagNames)
    {
        if (node == null) return;
        if (depth > 12)
        {
            meta.ReadsUnknown = true;
            return;
        }

        string? type = node.Type;
        switch (type)
        {
            case "TFixedValue":
            case "TTargetPlayerAbsolute":
            case "TTargetPlayer":
            case "TTargetPlayerRelative":
                break;

            case "TRangeValue":
                meta.ReadsTimeOrRandom = true;
                break;

            case "TTargetCardSelf":
                inSelfTarget = true;
                break;

            case "TTargetCardRandom":
                inSelfTarget = false;
                if (node.TargetCount != null)
                    meta.HasExplicitRandomTarget = true;
                break;

            case "TTargetCardSection":
            case "TTargetCardPositional":
            case "TTargetCardXMost":
            case "TTargetCardTriggerSource":
            case "TTargetCardTriggerTarget":
            case "TTargetCardOccupying":
                inSelfTarget = false;
                break;

            case "TReferenceValueCardAttribute":
            case "TReferenceValueCardAttributeUnscaled":
            case "TReferenceValueCardAttributeAggregate":
            {
                bool refSelf = string.Equals(node.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal);
                RecordCardAttrRead(node.ResolveCardAttributeName("Ammo"), refSelf, meta, selfCardAttrs, globalCardAttrs);
                break;
            }

            case "TReferenceValuePlayerAttribute":
            case "TReferenceValuePlayerAttributeUnscaled":
            {
                playerAttrs.Add(PlayerState.NormalizeAttributeName(node.ResolvePlayerAttributeName("Burn")));
                break;
            }

            case "TReferenceValueCardCount":
            case "TReferenceValueUniqueCardCount":
            case "TReferenceValueCardHeroCount":
                break;

            case "TReferenceValueCardTagCount":
                meta.ReadsCardTags = true;
                meta.ReadsAnyTag = true;
                break;

            case "TCardConditionalAttribute":
            case "TCardConditionalHasAttribute":
            {
                string condAttr = node.ResolveCardAttributeName("Ammo", preferAttributeField: true);
                if (type == "TCardConditionalAttribute"
                    && condAttr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                    && IsZeroThresholdCooldownPresence(node))
                {
                    // CooldownMax > 0 / == 0 / <= 0 / != 0 存在性判断绝不受 PercentCooldownReduction/FlatCooldownReduction 翻转
                    // （CardInstance.GetAttribute 对正冷却硬钳 >= floorMs > 0），仅追踪直接修改 CooldownMax/CooldownDisabled 的 "__HasCooldown"
                    RecordCardAttrRead("__HasCooldown", inSelfTarget, meta, selfCardAttrs, globalCardAttrs);
                }
                else if (type == "TCardConditionalAttribute"
                    && condAttr.Equals("AmmoMax", StringComparison.OrdinalIgnoreCase)
                    && IsZeroThresholdCooldownPresence(node))
                {
                    // AmmoMax > 0 / == 0 / <= 0 / != 0 存在性判断不受仅对 AmmoMax > 0 目标做非负加法的弹药光环翻转，
                    // 仅追踪可能改变 AmmoMax 存在性的 "__HasAmmo"（如 Ice Cubes / Slingshot / 外部修改 AmmoMax）
                    RecordCardAttrRead("__HasAmmo", inSelfTarget, meta, selfCardAttrs, globalCardAttrs);
                }
                else
                {
                    RecordCardAttrRead(condAttr, inSelfTarget, meta, selfCardAttrs, globalCardAttrs);
                }
                break;
            }

            case "TCardConditionalAttributeHighest":
            case "TCardConditionalAttributeLowest":
            {
                RecordCardAttrRead(node.ResolveCardAttributeName("Ammo", preferAttributeField: true), selfOnly: false, meta, selfCardAttrs, globalCardAttrs);
                break;
            }

            case "TCardConditionalTag":
            {
                meta.ReadsCardTags = true;
                bool addedAny = false;
                if (node.Tags != null)
                {
                    for (int i = 0; i < node.Tags.Count; i++)
                    {
                        var t = node.Tags[i];
                        if (string.IsNullOrWhiteSpace(t)) continue;
                        readTagNames.Add(t);
                        addedAny = true;
                        if (t.Equals("Flying", StringComparison.OrdinalIgnoreCase))
                        {
                            meta.ReadsCardStatus = true;
                            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskFlying;
                        }
                    }
                }
                if (!addedAny)
                    meta.ReadsAnyTag = true;
                break;
            }

            case "TCardConditionalHiddenTag":
            {
                // HasHiddenTag 仅查模板/任务奖励/附魔/动态效果掩码，不读 AuraTags；仅 Tiny / Flying 受光环或状态动态影响
                var hList = node.Tags ?? node.HiddenTags;
                if (hList != null)
                {
                    for (int i = 0; i < hList.Count; i++)
                    {
                        var ht = hList[i];
                        if (string.IsNullOrWhiteSpace(ht)) continue;
                        if (ht.Equals("Tiny", StringComparison.OrdinalIgnoreCase))
                        {
                            meta.ReadsCardTags = true;
                            readTagNames.Add("Tiny");
                        }
                        else if (ht.Equals("Flying", StringComparison.OrdinalIgnoreCase))
                        {
                            meta.ReadsCardTags = true;
                            meta.ReadsCardStatus = true;
                            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskFlying;
                            readTagNames.Add("Flying");
                        }
                    }
                }
                break;
            }

            case "TCardConditionalSize":
            case "TCardConditionalSizeComparison":
            case "TCardConditionalSizeLargest":
            case "TCardConditionalSizeSmallest":
                // Tiny 光环会改变卡宽，仅追踪 "Tiny" 精确标签以保证 Tiny 链必收敛且不误伤其他标签
                meta.ReadsCardTags = true;
                readTagNames.Add("Tiny");
                break;

            case "TCardConditionalState":
                meta.ReadsCardStatus = true;
                if (node.States == null || node.States.Count == 0)
                {
                    meta.StatusReadMask |= AuraCompiledMeta.StatusMaskGeneric
                        | AuraCompiledMeta.StatusMaskFlying
                        | AuraCompiledMeta.StatusMaskHeatedChilled;
                }
                else
                {
                    for (int si = 0; si < node.States.Count; si++)
                    {
                        var st = node.States[si];
                        if (st.Equals("Flying", StringComparison.OrdinalIgnoreCase))
                            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskFlying;
                        else if (st.Equals("Heated", StringComparison.OrdinalIgnoreCase)
                            || st.Equals("Chilled", StringComparison.OrdinalIgnoreCase))
                            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskHeatedChilled;
                        else
                            meta.StatusReadMask |= AuraCompiledMeta.StatusMaskGeneric;
                    }
                }
                break;

            case "TCardConditionalCanCrit":
                // EvaluateCanCrit 仅读 HasHiddenTag("CanCrit") / ActiveAbilities / 模板静态基础属性，不读光环或战中动态冷却层，
                // 避免 37 条可暴击技能光环被冷却光环误拉入 Tier 2 循环与无效标脏。
                break;

            case "TCardConditionalEnchantment":
            case "TCardConditionalEnchantmentEligible":
            case "TCardConditionalTier":
            case "TCardConditionalHero":
            case "TCardConditionalPlayerHero":
            case "TCardConditionalType":
            case "TCardConditionalId":
            case "TCardConditionalHasEnchantment":
            case "TCardConditionalTriggerSource":
            case "TCardConditionalTriggerEffectOwner":
            case "TCardConditionalAnd":
            case "TCardConditionalOr":
            case "TCardConditionalNot":
                break;

            case "TPlayerConditionalAttribute":
            case "TPlayerConditionalAttributeHighest":
            case "TPlayerConditionalAttributeLowest":
            {
                playerAttrs.Add(PlayerState.NormalizeAttributeName(node.ResolvePlayerAttributeName("Health", preferAttributeField: true)));
                break;
            }

            case "TPlayerConditionalAnd":
            case "TPlayerConditionalOr":
            case "TPlayerConditionalHero":
            case "TPlayerConditionalHasCard":
                break;

            case "TRunConditionalSandstorm":
                meta.ReadsSandstorm = true;
                break;

            case "TRunConditionalDay":
            case "TRunConditionalHour":
            case "TRunConditionalCurrentDay":
            case "TRunConditionalCurrentHour":
            case "TRunConditionalPlayerHero":
            case "TRunConditionalPlayMode":
            case "TRunConditionalCurrentEncounter":
            case "TRunConditionalMusicNoteHasValidSocket":
            case "TRunConditionalGameMode":
            case "TRunConditionalCombatType":
            case "TRunConditionalHasVisitedEncounter":
            case "TRunConditionalIsMonster":
            case "TRunConditionalAnd":
            case "TRunConditionalOr":
                break;

            case "TPrerequisiteCardCount":
            case "TPrerequisitePlayer":
            case "TPrerequisiteRun":
                break;

            case "TPrerequisiteCardAttributeComparator":
            {
                bool bothSelf = string.Equals(node.Subject?.Type, "TTargetCardSelf", StringComparison.Ordinal)
                    && (node.SubjectOther == null || string.Equals(node.SubjectOther.Type, "TTargetCardSelf", StringComparison.Ordinal));
                string leftAttr = node.ResolveCardAttributeName("Ammo", preferAttributeField: true);
                string rightAttr = string.IsNullOrWhiteSpace(node.AttributeOther) ? leftAttr : node.AttributeOther;
                RecordCardAttrRead(leftAttr, bothSelf, meta, selfCardAttrs, globalCardAttrs);
                RecordCardAttrRead(rightAttr, bothSelf, meta, selfCardAttrs, globalCardAttrs);
                break;
            }

            default:
                // 未知或扩展规则节点：保守标记为依赖，确保零语义漂移
                if (!string.IsNullOrEmpty(type))
                    meta.ReadsUnknown = true;
                if (!string.IsNullOrEmpty(node.AttributeType))
                    RecordCardAttrRead(node.AttributeType, selfOnly: false, meta, selfCardAttrs, globalCardAttrs);
                if (!string.IsNullOrEmpty(node.Attribute))
                    RecordCardAttrRead(node.Attribute, selfOnly: false, meta, selfCardAttrs, globalCardAttrs);
                if (!string.IsNullOrEmpty(node.PlayerAttributeType))
                    playerAttrs.Add(PlayerState.NormalizeAttributeName(node.PlayerAttributeType));
                break;
        }

        // 递归扫描子节点
        ScanNodeReadDeps(node.Target, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.TargetPlayer, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.TargetCount, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.Source, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.Subject, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.SubjectOther, inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.ReferenceValue, inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.GetValueNode(GameDatabaseLoader.JsonOptions), inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.GetComparisonValueNode(GameDatabaseLoader.JsonOptions), inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        if (node.Modifier?.Value != null)
            ScanNodeReadDeps(node.Modifier.Value, inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        ScanNodeReadDeps(node.GetSingleCondition(GameDatabaseLoader.JsonOptions), inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        foreach (var sub in node.GetConditionList(GameDatabaseLoader.JsonOptions))
            ScanNodeReadDeps(sub, inSelfTarget, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        if (node.Actions != null)
        {
            for (int i = 0; i < node.Actions.Count; i++)
                ScanNodeReadDeps(node.Actions[i], inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        }
        if (node.Prerequisites != null)
        {
            for (int i = 0; i < node.Prerequisites.Count; i++)
                ScanNodeReadDeps(node.Prerequisites[i], inSelfTarget: false, depth + 1, meta, selfCardAttrs, globalCardAttrs, playerAttrs, readTagNames);
        }
    }

    public static void RecalculateAuras(PlayerState p1, PlayerState? p2, RuleScope scope, int day, int hour)
        => RecalculateAuras(p1, p2, scope, day, hour, repo: null, selectionCards: null, onFlyingTransition: null);

    /// <summary>
    /// 重算双方光环属性与附加标签（支持传入 <paramref name="repo"/> 以完整支持条件求值）。
    /// 当光环首次为卡牌赋予 Flying（0 → &gt;0）时，直接推进对应侧的飞行 Quest；
    /// 在非战斗（OutOfCombat）作用域下同步补满所有持有卡牌弹药并联动刷新弹药依赖光环。
    /// </summary>
    public static void RecalculateAuras(PlayerState p1, PlayerState? p2, RuleScope scope, int day, int hour, GameDataRepository? repo)
        => RecalculateAuras(p1, p2, scope, day, hour, repo, selectionCards: null, onFlyingTransition: null);

    /// <summary>
    /// 重算双方及可选货架（<paramref name="selectionCards"/>）的光环属性与附加标签；
    /// 当提供 <paramref name="onFlyingTransition"/> 回调时，将全部飞行状态跃迁（起飞与降落）派发给调用方（如 CombatSimulator）；
    /// 当提供 <paramref name="onAuraSnapshot"/> 回调时，将本次收敛后的每条生效光环目标集合派发给调用方（用于 P1-09 差量发射 EffectAuraExecuted）。
    /// </summary>
    public static void RecalculateAuras(
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        Action<AuraFlyingTransition>? onFlyingTransition = null,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot = null,
        IReadOnlyList<CardInstance>? externalAuraCards = null,
        string? currentEncounterId = null,
        int timeMs = 0,
        bool? sandstormActive = null,
        Random? rng = null,
        IReadOnlyCollection<string>? visitedEncounters = null,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null,
        bool allowCyclicStep = true)
        => RecalculateAurasCore(
            p1, p2, scope, day, hour, repo, selectionCards,
            onFlyingTransition, onAuraSnapshot, externalAuraCards,
            currentEncounterId, timeMs, sandstormActive, rng, visitedEncounters,
            prebuiltCardOwnerMap: null,
            auraRandomSeed, randomLockState, cyclicAuraState, allowCyclicStep);

    /// <summary>内部热路径入口：允许 CombatSimulator 复用已构建的 O(1) 卡牌归属快表与战斗级光环分层计划缓存。</summary>
    internal static void RecalculateAurasWithOwnerMap(
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        Action<AuraFlyingTransition>? onFlyingTransition,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap,
        int timeMs = 0,
        bool? sandstormActive = null,
        Random? rng = null,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null,
        bool allowCyclicStep = true,
        CombatAuraPlanCache? planCache = null,
        CombatAuraInputVersions? inputVersions = null)
        => RecalculateAurasCore(
            p1, p2, scope, day, hour, repo, selectionCards,
            onFlyingTransition, onAuraSnapshot, externalAuraCards: null,
            currentEncounterId: null, timeMs, sandstormActive, rng, visitedEncounters: null,
            prebuiltCardOwnerMap,
            auraRandomSeed, randomLockState, cyclicAuraState, allowCyclicStep, planCache, inputVersions);

    /// <summary>
    /// 战斗 50ms 主循环专用极轻入口：仅当存在活跃增长中的成环光环（左脚踩右脚）且本帧尚未步进时推进 1 轮，
    /// 普通无环或已撞顶 999999 停机对局首行 O(1) 短路返回 false（零分配、零耗时）。
    /// </summary>
    public static bool StepCombatCyclicAurasIfGrowing(
        PlayerState p1,
        PlayerState? p2,
        int day,
        int hour,
        GameDataRepository? repo,
        int timeMs,
        bool? sandstormActive = null,
        Action<AuraFlyingTransition>? onFlyingTransition = null,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot = null,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null)
        => StepCombatCyclicAurasIfGrowingCore(
            p1, p2, day, hour, repo, timeMs, sandstormActive,
            onFlyingTransition, onAuraSnapshot, prebuiltCardOwnerMap: null,
            auraRandomSeed, randomLockState, cyclicAuraState);

    /// <summary>内部热路径版本：供 CombatSimulator 复用 O(1) 卡牌归属快表与光环计划缓存。</summary>
    internal static bool StepCombatCyclicAurasIfGrowingWithOwnerMap(
        PlayerState p1,
        PlayerState? p2,
        int day,
        int hour,
        GameDataRepository? repo,
        int timeMs,
        bool? sandstormActive,
        Action<AuraFlyingTransition>? onFlyingTransition,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null,
        CombatAuraPlanCache? planCache = null,
        CombatAuraInputVersions? inputVersions = null)
        => StepCombatCyclicAurasIfGrowingCore(
            p1, p2, day, hour, repo, timeMs, sandstormActive,
            onFlyingTransition, onAuraSnapshot, prebuiltCardOwnerMap,
            auraRandomSeed, randomLockState, cyclicAuraState, planCache, inputVersions);

    private static bool StepCombatCyclicAurasIfGrowingCore(
        PlayerState p1,
        PlayerState? p2,
        int day,
        int hour,
        GameDataRepository? repo,
        int timeMs,
        bool? sandstormActive,
        Action<AuraFlyingTransition>? onFlyingTransition,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap,
        int? auraRandomSeed,
        AuraRandomLockState? randomLockState,
        CyclicAuraState? cyclicAuraState,
        CombatAuraPlanCache? planCache = null,
        CombatAuraInputVersions? inputVersions = null)
    {
        var st = cyclicAuraState ?? p1.CyclicAuraRuntime;
        if (st == null || !st.HasActiveCycle || !st.IsActivelyGrowing || st.LastSteppedTimeMs >= timeMs)
            return false;

        RecalculateAurasCore(
            p1, p2, RuleScope.InCombat, day, hour, repo, selectionCards: null,
            onFlyingTransition, onAuraSnapshot, externalAuraCards: null,
            currentEncounterId: null, timeMs, sandstormActive, rng: null, visitedEncounters: null,
            prebuiltCardOwnerMap, auraRandomSeed, randomLockState, st, allowCyclicStep: true, planCache, inputVersions);
        return true;
    }

    private static void RecalculateAurasCore(
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        Action<AuraFlyingTransition>? onFlyingTransition,
        Action<IReadOnlyList<AuraEffectTargetsSnapshot>>? onAuraSnapshot,
        IReadOnlyList<CardInstance>? externalAuraCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random? rng,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null,
        bool allowCyclicStep = true,
        CombatAuraPlanCache? planCache = null,
        CombatAuraInputVersions? inputVersions = null)
    {
        bool wantSnapshots = onAuraSnapshot != null;
        List<AuraEffectTargetsSnapshot>? finalSnapshots = null;
        var transitions = RecalculateAurasInternalImpl(
            p1, p2, scope, day, hour, repo, selectionCards, wantSnapshots, ref finalSnapshots,
            externalAuraCards, currentEncounterId, timeMs, sandstormActive, rng, visitedEncounters,
            prebuiltCardOwnerMap, auraRandomSeed, randomLockState, cyclicAuraState, allowCyclicStep, planCache, inputVersions,
            out bool noOpUnchanged);

        if (scope == RuleScope.OutOfCombat)
        {
            bool anyAmmoChanged = RefillSideAmmoIfOutOfCombat(p1)
                                | (p2 != null && RefillSideAmmoIfOutOfCombat(p2));
            if (anyAmmoChanged)
            {
                finalSnapshots?.Clear();
                // 补弹引发的同次操作二次刷新禁止再次推进成环光环，杜绝局外单次操作误踩 2 轮
                var secondTransitions = RecalculateAurasInternalImpl(
                    p1, p2, scope, day, hour, repo, selectionCards, wantSnapshots, ref finalSnapshots,
                    externalAuraCards, currentEncounterId, timeMs, sandstormActive, rng, visitedEncounters,
                    prebuiltCardOwnerMap, auraRandomSeed, randomLockState, cyclicAuraState, allowCyclicStep: false,
                    planCache: null, inputVersions: null, out _);
                if (secondTransitions.Count > 0)
                {
                    if (transitions.Count == 0)
                        transitions = secondTransitions;
                    else
                        transitions.AddRange(secondTransitions);
                }
            }
        }

        if (onAuraSnapshot != null && !noOpUnchanged)
        {
            onAuraSnapshot(finalSnapshots ?? (IReadOnlyList<AuraEffectTargetsSnapshot>)Array.Empty<AuraEffectTargetsSnapshot>());
        }

        if (transitions.Count == 0) return;

        if (onFlyingTransition != null)
        {
            for (int i = 0; i < transitions.Count; i++)
                onFlyingTransition(transitions[i]);
            return;
        }

        if (repo == null) return;

        for (int i = 0; i < transitions.Count; i++)
        {
            var tr = transitions[i];
            if (!tr.StartedFlying) continue;
            var opp = ReferenceEquals(tr.Owner, p1) ? p2 : p1;
            var qCtx = new RuleExecutionContext(repo, scope, tr.Owner, opp, new Random(0))
            {
                LocalPlayerId = p1.PlayerId,
                CurrentDay = day,
                CurrentHour = hour,
                SelfCard = null,
                TriggerSourceCard = tr.SourceCard,
                TriggerTargetCard = tr.TargetCard,
                SelectionCards = selectionCards,
                LastAttributeChangeDelta = 1
            };
            AbilityExecutor.TryAdvanceQuests("TTriggerOnCardStartedFlying", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner, "Flying", 0, 1, "PVP", "", qCtx);
            AbilityExecutor.TryAdvanceQuests("TTriggerOnCardStartsFlying", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner, "Flying", 0, 1, "PVP", "", qCtx);
            AbilityExecutor.TryAdvanceQuests("TTriggerOnCardAttributeChanged", tr.Owner, tr.SourceCard, tr.TargetCard, tr.Owner, "Flying", 0, 1, "PVP", "", qCtx);
        }
    }

    /// <summary>快速检查双方是否持有任意未禁用/未销毁的光环源（供战斗热路径 O(1)/O(N) 跳过空光环重算）。</summary>
    public static bool HasAnyAuraSource(PlayerState p1, PlayerState? p2 = null)
        => HasAnyActiveAura(p1) || (p2 != null && HasAnyActiveAura(p2));

    /// <summary>检查双方或货架是否存在已挂载的残留光环修饰（用于刚摧毁/卖掉最后一张光环卡时的清理判定）。</summary>
    public static bool HasAnyAppliedAuraModifiers(PlayerState p1, PlayerState? p2 = null, IReadOnlyList<CardInstance>? selectionCards = null)
    {
        if (SideHasAppliedAuraModifiers(p1)) return true;
        if (p2 != null && SideHasAppliedAuraModifiers(p2)) return true;
        if (selectionCards != null)
        {
            for (int i = 0; i < selectionCards.Count; i++)
            {
                var c = selectionCards[i];
                if (CardHasAppliedAura(c))
                    return true;
            }
        }
        return false;
    }

    private static bool CardHasAppliedAura(CardInstance c)
        => c.AuraAdd.Count > 0 || c.AuraMult.Count > 0 || c.AuraAdditiveMult.Count > 0
        || c.AuraTags.Count > 0 || c.AuraRemovedTags.Count > 0
        || c.HasAnyEnchantmentAuraModifiers
        || c.AuraMinCooldownFloorMs.HasValue
        || Math.Abs(c.AuraPostScaleCooldownMultiplier - 1.0) > 1e-9;

    private static bool SideHasAppliedAuraModifiers(PlayerState player)
    {
        if (player.AuraAdd.Count > 0 || player.AuraAdditiveMult.Count > 0 || player.AuraMult.Count > 0) return true;
        return ListHasAppliedAura(player.Hand.Cards)
            || ListHasAppliedAura(player.Stash.Cards)
            || ListHasAppliedAura(player.Skills)
            || ListHasAppliedAura(player.SocketEffects)
            || ListHasAppliedAura(player.PlayerEffects);
    }

    private static bool ListHasAppliedAura(IReadOnlyList<CardInstance> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            if (CardHasAppliedAura(cards[i]))
                return true;
        }
        return false;
    }

    private static bool RefillSideAmmoIfOutOfCombat(PlayerState side)
    {
        bool anyChanged = false;
        foreach (var c in side.EnumerateAllOwnedCards())
        {
            int prev = c.CurrentAmmo;
            c.RefillAmmoToMax();
            if (c.CurrentAmmo != prev) anyChanged = true;
        }
        return anyChanged;
    }

    private static void PopulateOwnerMap(PlayerState side, Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> map)
    {
        var hand = side.Hand.Cards;
        for (int i = 0; i < hand.Count; i++) map[hand[i]] = new(side, 0);
        var stash = side.Stash.Cards;
        for (int i = 0; i < stash.Count; i++) map[stash[i]] = new(side, 1);
        var skills = side.Skills;
        for (int i = 0; i < skills.Count; i++) map[skills[i]] = new(side, 2);
        var ses = side.SocketEffects;
        for (int i = 0; i < ses.Count; i++) map[ses[i]] = new(side, 3);
        var pes = side.PlayerEffects;
        for (int i = 0; i < pes.Count; i++) map[pes[i]] = new(side, 4);
    }

    private static bool IsStaticCacheEligible(in ActiveAuraEntry e, bool allowTagReads)
    {
        // ScanNodeReadDeps 已保守扫描全部 Prerequisites 子树，仅含纯拓扑/数量条件（如 TPrerequisiteCardCount）的前置在拓扑期内 100% 不变
        var m = e.Meta;
        if (m.ReadsUnknown || m.ReadsTimeOrRandom || m.HasExplicitRandomTarget
            || m.ReadsSandstorm || m.ReadsCardStatus || m.ReadsCardAmmo
            || m.PerTargetEval || m.WritesFlying)
            return false;
        if (m.ReadPlayerAttrs.Length > 0 || m.ReadGlobalCardAttrs.Length > 0)
            return false;
        if (m.ReadsCardTags && !allowTagReads)
            return false;
        // 若光环读取源卡自身属性且源卡具备战中可触发能力（如自增 Custom_* 计数器的技能或物品），
        // 移入单槽记忆的 DynamicIndependentAuras，防止单卡计数自增击穿全盘静态 Tier 0 缓存
        if (m.ReadSelfOnlyCardAttrs.Length > 0 && e.SourceCard.ActiveAbilities.Count > 0)
            return false;
        return true;
    }

    internal static List<AuraFlyingTransition> RecalculateAurasInternal(
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards = null,
        List<AuraEffectTargetsSnapshot>? snapshotSink = null,
        IReadOnlyList<CardInstance>? externalAuraCards = null,
        string? currentEncounterId = null,
        int timeMs = 0,
        bool? sandstormActive = null,
        Random? rng = null,
        IReadOnlyCollection<string>? visitedEncounters = null,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap = null,
        int? auraRandomSeed = null,
        AuraRandomLockState? randomLockState = null,
        CyclicAuraState? cyclicAuraState = null,
        bool allowCyclicStep = true,
        CombatAuraPlanCache? planCache = null,
        CombatAuraInputVersions? inputVersions = null)
    {
        return RecalculateAurasInternalImpl(
            p1, p2, scope, day, hour, repo, selectionCards,
            wantSnapshots: snapshotSink != null, ref snapshotSink,
            externalAuraCards, currentEncounterId, timeMs, sandstormActive, rng, visitedEncounters,
            prebuiltCardOwnerMap, auraRandomSeed, randomLockState, cyclicAuraState, allowCyclicStep,
            planCache, inputVersions, out _);
    }

    private static List<AuraFlyingTransition> RecalculateAurasInternalImpl(
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        bool wantSnapshots,
        ref List<AuraEffectTargetsSnapshot>? snapshotSink,
        IReadOnlyList<CardInstance>? externalAuraCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random? rng,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation>? prebuiltCardOwnerMap,
        int? auraRandomSeed,
        AuraRandomLockState? randomLockState,
        CyclicAuraState? cyclicAuraState,
        bool allowCyclicStep,
        CombatAuraPlanCache? planCache,
        CombatAuraInputVersions? inputVersions,
        out bool noOpUnchanged)
    {
        noOpUnchanged = false;
        var perf = ActivePerfCounter;
        long perfStart = perf != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (perf != null) perf.RecalcCalls++;

        bool hasSelectionCards = selectionCards != null && selectionCards.Count > 0;
        bool isCombat = scope == RuleScope.InCombat;
        bool usePlanCache = planCache != null && isCombat && !hasSelectionCards && externalAuraCards == null;
        bool reuseBuiltPlan = usePlanCache && planCache!.IsPlanBuilt;

        if (reuseBuiltPlan && !planCache!.HasAnyCombatAura && !planCache.HasRecordedAffectedTargets)
        {
            (cyclicAuraState ?? p1.CyclicAuraRuntime)?.Reset();
            if (perf != null) perf.ElapsedStopwatchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - perfStart;
            return EmptyFlyingTransitions;
        }

        bool hasExternalAura = false;
        bool hasP1Aura = false;
        bool hasP2Aura = false;
        bool p1HasPocketFoldOoc = false;
        bool p2HasPocketFoldOoc = false;
        bool p1HasHextechOoc = false;
        bool p2HasHextechOoc = false;
        bool hasSelectionSelfAura = false;

        if (!reuseBuiltPlan)
        {
            hasExternalAura = externalAuraCards != null && ListHasActiveAura(externalAuraCards);
            hasP1Aura = HasAnyActiveAura(p1) || hasExternalAura;
            hasP2Aura = p2 != null && HasAnyActiveAura(p2);
            p1HasPocketFoldOoc = scope == RuleScope.OutOfCombat && BazaarCore.Combat.HextechCombatEngine.SideHasPocketFoldSkill(p1);
            p2HasPocketFoldOoc = scope == RuleScope.OutOfCombat && p2 != null && BazaarCore.Combat.HextechCombatEngine.SideHasPocketFoldSkill(p2);
            p1HasHextechOoc = p1HasPocketFoldOoc || (scope == RuleScope.OutOfCombat && BazaarCore.Combat.HextechCombatEngine.SideHasOutOfCombatHextechAura(p1));
            p2HasHextechOoc = p2HasPocketFoldOoc || (scope == RuleScope.OutOfCombat && p2 != null && BazaarCore.Combat.HextechCombatEngine.SideHasOutOfCombatHextechAura(p2));
            hasSelectionSelfAura = scope == RuleScope.OutOfCombat
                && selectionCards != null
                && ListHasActiveSelfOutOfCombatAura(selectionCards);

            // 零光环且零残留修饰时直接早停，零分配
            if (!hasP1Aura && !hasP2Aura && !p1HasHextechOoc && !p2HasHextechOoc && !hasSelectionSelfAura
                && !HasAnyAppliedAuraModifiers(p1, p2, selectionCards)
                && !(externalAuraCards != null && ListHasAppliedAura(externalAuraCards)))
            {
                if (usePlanCache)
                {
                    planCache!.IsPlanBuilt = true;
                    planCache.HasAnyCombatAura = false;
                    planCache.HasRecordedAffectedTargets = false;
                }
                (cyclicAuraState ?? p1.CyclicAuraRuntime)?.Reset();
                if (perf != null) perf.ElapsedStopwatchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - perfStart;
                return EmptyFlyingTransitions;
            }
        }
        if (perf != null) perf.NonEmptyRecalcCalls++;

        // #2689 / Wave4：局外折叠空间（hex_p_pocket_fold）提前定位目标以便依赖分区识别 Tiny 写集
        CardInstance? p1PocketFoldTarget = p1HasPocketFoldOoc
            ? BazaarCore.Combat.HextechCombatEngine.FindPocketFoldTarget(p1)
            : null;
        CardInstance? p2PocketFoldTarget = p2HasPocketFoldOoc
            ? BazaarCore.Combat.HextechCombatEngine.FindPocketFoldTarget(p2)
            : null;

        var scratch = AcquireScratch(out bool pooled);
        try
        {
            List<ActiveAuraEntry> activeAuras;
            List<ActiveAuraEntry> tagAuras;
            List<ActiveAuraEntry> independentAuras;
            List<ActiveAuraEntry> oneHopAuras;
            List<int> oneHopLayerEnds;
            List<ActiveAuraEntry> cyclicAuras;
            bool anyTagAuraReadsTags;
            bool anyAuraWritesFlying;
            bool anyAuraWritesAmmoMax;
            bool hasTagAuras;
            bool tagAurasDependOnAttrWrites;
            bool hasNonPureTagAuras;
            bool hasRandomOrRangeAura;

            if (reuseBuiltPlan)
            {
                var pc = planCache!;
                activeAuras = pc.ActiveAuras;
                tagAuras = pc.TagAuras;
                independentAuras = pc.IndependentAuras;
                oneHopAuras = pc.OneHopAuras;
                oneHopLayerEnds = pc.OneHopLayerEnds;
                cyclicAuras = pc.CyclicAuras;
                anyTagAuraReadsTags = pc.AnyTagAuraReadsTags;
                anyAuraWritesFlying = pc.AnyAuraWritesFlying;
                anyAuraWritesAmmoMax = pc.AnyAuraWritesAmmoMax;
                hasTagAuras = pc.HasTagAuras;
                tagAurasDependOnAttrWrites = pc.TagAurasDependOnAttrWrites;
                hasNonPureTagAuras = pc.HasNonPureTagAuras;
                hasRandomOrRangeAura = pc.HasRandomOrRangeAura;
            }
            else
            {
                activeAuras = scratch.ActiveAuras;
                tagAuras = scratch.TagAuras;
                var nonTagAuras = scratch.NonTagAuras;
                activeAuras.Clear();
                tagAuras.Clear();
                nonTagAuras.Clear();

                var writtenGlobalCardAttrs = scratch.WrittenGlobalCardAttrs;
                var writtenSelfCardAttrs = scratch.WrittenSelfCardAttrs;
                var writtenSelfAttrNames = scratch.WrittenSelfAttrNames;
                var writtenPlayerAttrs = scratch.WrittenPlayerAttrs;
                var writtenTagNames = scratch.WrittenTagNames;
                var tagWrittenTagNames = scratch.TagWrittenTagNames;
                writtenGlobalCardAttrs.Clear();
                writtenSelfCardAttrs.Clear();
                writtenSelfAttrNames.Clear();
                writtenPlayerAttrs.Clear();
                writtenTagNames.Clear();
                tagWrittenTagNames.Clear();
                bool wroteAnyTag = false;
                bool tagWroteAnyTag = false;
                anyTagAuraReadsTags = false;
                anyAuraWritesFlying = false;
                anyAuraWritesAmmoMax = false;
                hasNonPureTagAuras = false;
                hasRandomOrRangeAura = false;

                void RecordWrites(CardInstance card, AuraCompiledMeta meta, bool isEnchAura, ref bool wAnyTag, ref bool wFlying, ref bool wAmmoMax)
                {
                    string? effectiveCardAttr = meta.ActionKind == AuraActionKind.CardModifyAttribute
                        ? ResolveEffectiveCardModifyAttribute(card, meta, isEnchAura)
                        : meta.WritesCardAttr;
                    bool redirectedCardAttr = !string.Equals(effectiveCardAttr, meta.WritesCardAttr, StringComparison.OrdinalIgnoreCase);

                    if (meta.WritesFlying) wFlying = true;
                    if (meta.WritesAmmoMax && !redirectedCardAttr) wAmmoMax = true;
                    if (meta.WritesAnyTag) wAnyTag = true;
                    var wTags = meta.WritesTagNames;
                    for (int t = 0; t < wTags.Length; t++)
                        writtenTagNames.Add(wTags[t]);

                    if (effectiveCardAttr != null)
                    {
                        if (meta.WritesSelfCardOnly)
                        {
                            writtenSelfCardAttrs.Add((card, effectiveCardAttr));
                            writtenSelfAttrNames.Add(effectiveCardAttr);
                            if (!redirectedCardAttr && meta.WritesValueOrPrice)
                            {
                                writtenSelfCardAttrs.Add((card, "Value"));
                                writtenSelfCardAttrs.Add((card, "SellPrice"));
                                writtenSelfCardAttrs.Add((card, "BuyPrice"));
                                writtenSelfAttrNames.Add("Value");
                                writtenSelfAttrNames.Add("SellPrice");
                                writtenSelfAttrNames.Add("BuyPrice");
                            }
                            if (!redirectedCardAttr && meta.WritesCooldown)
                            {
                                writtenSelfCardAttrs.Add((card, "CooldownMax"));
                                writtenSelfCardAttrs.Add((card, "Cooldown"));
                                writtenSelfCardAttrs.Add((card, "FlatCooldownReduction"));
                                writtenSelfCardAttrs.Add((card, "PercentCooldownReduction"));
                                writtenSelfCardAttrs.Add((card, "CooldownDisabled"));
                                writtenSelfAttrNames.Add("CooldownMax");
                                writtenSelfAttrNames.Add("Cooldown");
                                writtenSelfAttrNames.Add("FlatCooldownReduction");
                                writtenSelfAttrNames.Add("PercentCooldownReduction");
                                writtenSelfAttrNames.Add("CooldownDisabled");
                                if (effectiveCardAttr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                                    || effectiveCardAttr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
                                {
                                    writtenSelfCardAttrs.Add((card, "__HasCooldown"));
                                    writtenSelfAttrNames.Add("__HasCooldown");
                                }
                            }
                            if (!redirectedCardAttr && meta.WritesAmmoPresence)
                            {
                                writtenSelfCardAttrs.Add((card, "__HasAmmo"));
                                writtenSelfAttrNames.Add("__HasAmmo");
                            }
                            if (!redirectedCardAttr && meta.WritesTempoCost)
                            {
                                writtenSelfCardAttrs.Add((card, "TempoCost"));
                                writtenSelfCardAttrs.Add((card, "FlatTempoCostReduction"));
                                writtenSelfCardAttrs.Add((card, "PercentTempoCostReduction"));
                                writtenSelfAttrNames.Add("TempoCost");
                                writtenSelfAttrNames.Add("FlatTempoCostReduction");
                                writtenSelfAttrNames.Add("PercentTempoCostReduction");
                            }
                        }
                        else
                        {
                            writtenGlobalCardAttrs.Add(effectiveCardAttr);
                            if (!redirectedCardAttr && meta.WritesValueOrPrice)
                            {
                                writtenGlobalCardAttrs.Add("Value");
                                writtenGlobalCardAttrs.Add("SellPrice");
                                writtenGlobalCardAttrs.Add("BuyPrice");
                            }
                            if (!redirectedCardAttr && meta.WritesCooldown)
                            {
                                writtenGlobalCardAttrs.Add("CooldownMax");
                                writtenGlobalCardAttrs.Add("Cooldown");
                                writtenGlobalCardAttrs.Add("FlatCooldownReduction");
                                writtenGlobalCardAttrs.Add("PercentCooldownReduction");
                                writtenGlobalCardAttrs.Add("CooldownDisabled");
                                if (effectiveCardAttr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                                    || effectiveCardAttr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
                                {
                                    writtenGlobalCardAttrs.Add("__HasCooldown");
                                }
                            }
                            if (!redirectedCardAttr && meta.WritesAmmoPresence)
                            {
                                writtenGlobalCardAttrs.Add("__HasAmmo");
                            }
                            if (!redirectedCardAttr && meta.WritesTempoCost)
                            {
                                writtenGlobalCardAttrs.Add("TempoCost");
                                writtenGlobalCardAttrs.Add("FlatTempoCostReduction");
                                writtenGlobalCardAttrs.Add("PercentTempoCostReduction");
                            }
                        }
                    }
                    if (meta.WritesPlayerAttr != null)
                    {
                        string pa = meta.WritesPlayerAttr;
                        writtenPlayerAttrs.Add(pa);
                        if (pa.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenPlayerAttrs.Add("HealthMax");
                            writtenPlayerAttrs.Add("Health");
                            writtenPlayerAttrs.Add("MissingHealth");
                            writtenPlayerAttrs.Add("HealthPercent");
                        }
                        else if (pa.Equals("Health", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenPlayerAttrs.Add("Health");
                            writtenPlayerAttrs.Add("MissingHealth");
                            writtenPlayerAttrs.Add("HealthPercent");
                        }
                        else if (pa.Equals("Rage", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("RageMax", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenPlayerAttrs.Add("Rage");
                            writtenPlayerAttrs.Add("RageMax");
                            writtenPlayerAttrs.Add("Enraged");
                            writtenPlayerAttrs.Add("EnragedDuration");
                            writtenPlayerAttrs.Add("EnragedDurationMax");
                        }
                        else if (pa.Equals("Enraged", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("EnragedDuration", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("EnragedDurationMax", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenPlayerAttrs.Add("Enraged");
                            writtenPlayerAttrs.Add("EnragedDuration");
                            writtenPlayerAttrs.Add("EnragedDurationMax");
                        }
                        else if (pa.Equals("TempoGainCooldownMax", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("FlatTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase)
                            || pa.Equals("PercentTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase))
                        {
                            writtenPlayerAttrs.Add("TempoGainCooldownMax");
                            writtenPlayerAttrs.Add("FlatTempoGainCooldownReduction");
                            writtenPlayerAttrs.Add("PercentTempoGainCooldownReduction");
                        }
                    }
                }

                void AddCollectedAura(CardInstance card, AuraDefinition aura, AuraCompiledMeta meta, bool isP1, bool isEnchAura)
                {
                    var entry = new ActiveAuraEntry(card, aura, meta, isP1, isEnchAura);
                    activeAuras.Add(entry);
                    if (meta.HasExplicitRandomTarget || meta.ReadsTimeOrRandom)
                        hasRandomOrRangeAura = true;
                    if (meta.IsPureTagMutation)
                    {
                        tagAuras.Add(entry);
                        if (meta.WritesAnyTag) tagWroteAnyTag = true;
                        if (meta.ReadsCardTags) anyTagAuraReadsTags = true;
                        var wTags = meta.WritesTagNames;
                        for (int t = 0; t < wTags.Length; t++)
                            tagWrittenTagNames.Add(wTags[t]);
                    }
                    else
                    {
                        if (meta.ActionKind is AuraActionKind.CardAddTagsList or AuraActionKind.CardRemoveTagsList
                            or AuraActionKind.CardAddTagsBySource or AuraActionKind.CardRemoveTagsBySource)
                            hasNonPureTagAuras = true;
                        nonTagAuras.Add(entry);
                        RecordWrites(card, meta, isEnchAura, ref wroteAnyTag, ref anyAuraWritesFlying, ref anyAuraWritesAmmoMax);
                    }
                }

                void CollectList(IReadOnlyList<CardInstance> cards, bool inHand, bool isP1)
                {
                    for (int i = 0; i < cards.Count; i++)
                    {
                        var card = cards[i];
                        if (card.IsDestroyed || card.IsDisabled || card.ActiveAuras.Count == 0) continue;
                        var auras = card.ActiveAuras;
                        for (int j = 0; j < auras.Count; j++)
                        {
                            var aura = auras[j];
                            var meta = GetCompiledMeta(aura);
                            if (isCombat ? !meta.WorksInCombat : !meta.WorksInOutOfCombat) continue;
                            bool activeInOk = inHand
                                ? meta.ActiveInHand
                                : (isCombat ? meta.ActiveInStashCombat : meta.ActiveInStashOutOfCombat);
                            if (!activeInOk) continue;
                            if (meta.IsSelectionSetTarget && !hasSelectionCards) continue;

                            bool isEnchAura = card.IsEnchantmentAura(aura);
                            AddCollectedAura(card, aura, meta, isP1, isEnchAura);
                        }
                    }
                }

                if (hasP1Aura)
                {
                    CollectList(p1.Hand.Cards, inHand: true, isP1: true);
                    CollectList(p1.Skills, inHand: true, isP1: true);
                    CollectList(p1.SocketEffects, inHand: true, isP1: true);
                    if (p1.PlayerEffects.Count > 0)
                        CollectList(p1.PlayerEffects, inHand: true, isP1: true);
                    CollectList(p1.Stash.Cards, inHand: false, isP1: true);

                    if (hasExternalAura && externalAuraCards != null)
                    {
                        if (p1.PlayerEffects.Count > 0)
                        {
                            var peSet = scratch.ExternalDedupSet;
                            var dedup = scratch.ExternalDedupList;
                            peSet.Clear();
                            dedup.Clear();
                            for (int i = 0; i < p1.PlayerEffects.Count; i++)
                                peSet.Add(p1.PlayerEffects[i]);
                            for (int i = 0; i < externalAuraCards.Count; i++)
                            {
                                if (!peSet.Contains(externalAuraCards[i]))
                                    dedup.Add(externalAuraCards[i]);
                            }
                            if (dedup.Count > 0)
                                CollectList(dedup, inHand: true, isP1: true);
                            peSet.Clear();
                            dedup.Clear();
                        }
                        else
                        {
                            CollectList(externalAuraCards, inHand: true, isP1: true);
                        }
                    }
                }
                if (hasP2Aura && p2 != null)
                {
                    CollectList(p2.Hand.Cards, inHand: true, isP1: false);
                    CollectList(p2.Skills, inHand: true, isP1: false);
                    CollectList(p2.SocketEffects, inHand: true, isP1: false);
                    if (p2.PlayerEffects.Count > 0)
                        CollectList(p2.PlayerEffects, inHand: true, isP1: false);
                    CollectList(p2.Stash.Cards, inHand: false, isP1: false);
                }
                // B030 源头契约：货架未拥有候选卡（selectionCards）仅采集 WritesSelfCardOnly（TTargetCardSelf）的局外自身面板光环
                // （如尖刺圆盾 Damage=Shield、广告牌 Shield=SellPrice*Custom_0 等全库 314 张自算面板物品），严格零跨卡/零玩家属性泄漏。
                if (hasSelectionSelfAura && selectionCards != null)
                {
                    for (int i = 0; i < selectionCards.Count; i++)
                    {
                        var card = selectionCards[i];
                        if (card.IsDestroyed || card.IsDisabled || card.ActiveAuras.Count == 0) continue;
                        var auras = card.ActiveAuras;
                        for (int j = 0; j < auras.Count; j++)
                        {
                            var aura = auras[j];
                            var meta = GetCompiledMeta(aura);
                            if (!meta.WritesSelfCardOnly || !meta.WorksInOutOfCombat || !meta.ActiveInHand) continue;
                            bool isEnchAura = card.IsEnchantmentAura(aura);
                            AddCollectedAura(card, aura, meta, isP1: true, isEnchAura);
                        }
                    }
                }

                if (p1PocketFoldTarget != null || p2PocketFoldTarget != null)
                {
                    writtenTagNames.Add("Tiny");
                }

                // 标签光环与属性光环依赖解耦（B123 固定点收敛架构）
                hasTagAuras = tagAuras.Count > 0;
                tagAurasDependOnAttrWrites = false;
                if (hasTagAuras && nonTagAuras.Count > 0)
                {
                    for (int i = 0; i < tagAuras.Count; i++)
                    {
                        var te = tagAuras[i];
                        if (IsAuraDependentOnWrites(te.SourceCard, te.Meta, writtenGlobalCardAttrs, writtenSelfCardAttrs, writtenSelfAttrNames, writtenPlayerAttrs, writtenTagNames, wroteAnyTag, anyAuraWritesFlying, anyAuraWritesAmmoMax))
                        {
                            tagAurasDependOnAttrWrites = true;
                            break;
                        }
                    }
                }

                if (tagAurasDependOnAttrWrites)
                {
                    if (tagWroteAnyTag) wroteAnyTag = true;
                    foreach (var t in tagWrittenTagNames)
                        writtenTagNames.Add(t);
                }

                // 多层无环拓扑剥离（Kahn 迭代剥离）：深度 0 进 independentAuras，深度 1..K 无环层按序进 oneHopAuras+oneHopLayerEnds，
                // 仅真实反馈环及其下游留在 cyclicAuras（彻底杜绝 200+ 技能局将无环深度 >=2 光环误塞进单体 CyclicAuras 引发两轮雪崩）
                independentAuras = scratch.IndependentAuras;
                var restAuras = scratch.RestAuras;
                oneHopAuras = scratch.OneHopAuras;
                oneHopLayerEnds = scratch.OneHopLayerEnds;
                cyclicAuras = scratch.CyclicAuras;
                independentAuras.Clear();
                restAuras.Clear();
                oneHopAuras.Clear();
                oneHopLayerEnds.Clear();
                cyclicAuras.Clear();

                for (int i = 0; i < nonTagAuras.Count; i++)
                {
                    var entry = nonTagAuras[i];
                    if (IsAuraDependentOnWrites(entry.SourceCard, entry.Meta, writtenGlobalCardAttrs, writtenSelfCardAttrs, writtenSelfAttrNames, writtenPlayerAttrs, writtenTagNames, wroteAnyTag, anyAuraWritesFlying, anyAuraWritesAmmoMax))
                        restAuras.Add(entry);
                    else
                        independentAuras.Add(entry);
                }

                if (restAuras.Count > 0)
                {
                    var curRemaining = restAuras;
                    var nextRemaining = scratch.NextRestAuras;
                    const int MaxAcyclicLayers = 16;
                    for (int layer = 0; layer < MaxAcyclicLayers && curRemaining.Count > 0; layer++)
                    {
                        writtenGlobalCardAttrs.Clear();
                        writtenSelfCardAttrs.Clear();
                        writtenSelfAttrNames.Clear();
                        writtenPlayerAttrs.Clear();
                        writtenTagNames.Clear();
                        bool restWroteAnyTag = false;
                        bool restWroteFlying = false;
                        bool restWroteAmmoMax = false;
                        for (int i = 0; i < curRemaining.Count; i++)
                            RecordWrites(curRemaining[i].SourceCard, curRemaining[i].Meta, curRemaining[i].IsEnchAura, ref restWroteAnyTag, ref restWroteFlying, ref restWroteAmmoMax);

                        if (tagAurasDependOnAttrWrites)
                        {
                            bool tagDependsOnRest = false;
                            for (int i = 0; i < tagAuras.Count; i++)
                            {
                                var te = tagAuras[i];
                                if (IsAuraDependentOnWrites(te.SourceCard, te.Meta, writtenGlobalCardAttrs, writtenSelfCardAttrs, writtenSelfAttrNames, writtenPlayerAttrs, writtenTagNames, restWroteAnyTag, restWroteFlying, restWroteAmmoMax))
                                {
                                    tagDependsOnRest = true;
                                    break;
                                }
                            }
                            if (tagDependsOnRest)
                            {
                                if (tagWroteAnyTag) restWroteAnyTag = true;
                                foreach (var t in tagWrittenTagNames)
                                    writtenTagNames.Add(t);
                            }
                        }

                        nextRemaining.Clear();
                        int beforeLayerCount = oneHopAuras.Count;
                        for (int i = 0; i < curRemaining.Count; i++)
                        {
                            var entry = curRemaining[i];
                            if (IsAuraDependentOnWrites(entry.SourceCard, entry.Meta, writtenGlobalCardAttrs, writtenSelfCardAttrs, writtenSelfAttrNames, writtenPlayerAttrs, writtenTagNames, restWroteAnyTag, restWroteFlying, restWroteAmmoMax))
                                nextRemaining.Add(entry);
                            else
                                oneHopAuras.Add(entry);
                        }

                        if (oneHopAuras.Count == beforeLayerCount)
                            break;

                        oneHopLayerEnds.Add(oneHopAuras.Count);
                        (curRemaining, nextRemaining) = (nextRemaining, curRemaining);
                    }

                    for (int i = 0; i < curRemaining.Count; i++)
                        cyclicAuras.Add(curRemaining[i]);
                }

                if (usePlanCache)
                {
                    var pc = planCache!;
                    pc.ActiveAuras.Clear(); pc.ActiveAuras.AddRange(activeAuras);
                    pc.TagAuras.Clear(); pc.TagAuras.AddRange(tagAuras);
                    pc.IndependentAuras.Clear(); pc.IndependentAuras.AddRange(independentAuras);
                    pc.OneHopAuras.Clear(); pc.OneHopAuras.AddRange(oneHopAuras);
                    pc.OneHopLayerEnds.Clear(); pc.OneHopLayerEnds.AddRange(oneHopLayerEnds);
                    pc.CyclicAuras.Clear(); pc.CyclicAuras.AddRange(cyclicAuras);
                    pc.StaticIndependentAuras.Clear();
                    pc.DynamicIndependentAuras.Clear();

                    bool allTagStatic = !tagAurasDependOnAttrWrites;
                    if (allTagStatic && hasTagAuras)
                    {
                        for (int i = 0; i < tagAuras.Count; i++)
                        {
                            if (!IsStaticCacheEligible(tagAuras[i], allowTagReads: true))
                            {
                                allTagStatic = false;
                                break;
                            }
                        }
                    }
                    pc.AllTagAurasStatic = allTagStatic;

                    bool canSplitStatic = !tagAurasDependOnAttrWrites && !hasNonPureTagAuras;
                    bool staticReqOutput = false;
                    for (int i = 0; i < independentAuras.Count; i++)
                    {
                        var entry = independentAuras[i];
                        if (canSplitStatic && IsStaticCacheEligible(entry, allowTagReads: allTagStatic))
                        {
                            pc.StaticIndependentAuras.Add(entry);
                            if (entry.Meta.RequireExistingOutputAttr) staticReqOutput = true;
                        }
                        else
                        {
                            pc.DynamicIndependentAuras.Add(entry);
                        }
                    }

                    pc.HasAnyCombatAura = activeAuras.Count > 0;
                    pc.AnyAuraWritesFlying = anyAuraWritesFlying;
                    pc.AnyAuraWritesAmmoMax = anyAuraWritesAmmoMax;
                    pc.HasTagAuras = hasTagAuras;
                    pc.TagAurasDependOnAttrWrites = tagAurasDependOnAttrWrites;
                    pc.AnyTagAuraReadsTags = anyTagAuraReadsTags;
                    pc.HasNonPureTagAuras = hasNonPureTagAuras;
                    pc.HasRandomOrRangeAura = hasRandomOrRangeAura;
                    pc.HasStaticRequireExistingOutputAttr = staticReqOutput;
                    pc.StaticCacheValid = false;
                    pc.IsPlanBuilt = true;
                    if (canSplitStatic && inputVersions != null)
                        pc.BuildIncrementalMetadata();

                    activeAuras = pc.ActiveAuras;
                    tagAuras = pc.TagAuras;
                    independentAuras = pc.IndependentAuras;
                    oneHopAuras = pc.OneHopAuras;
                    oneHopLayerEnds = pc.OneHopLayerEnds;
                    cyclicAuras = pc.CyclicAuras;
                }
            }

            var activeCyclicState = cyclicAuraState ?? p1.CyclicAuraRuntime;
            int effectiveAuraSeed = auraRandomSeed ?? DeriveFallbackAuraSeed(day, hour, p1.PlayerId, p2?.PlayerId);
            var effectiveLockState = randomLockState;
            if (effectiveLockState == null && hasRandomOrRangeAura)
                effectiveLockState = p1.RandomAuraLocks ??= new AuraRandomLockState();

            // 增量快路径：当战斗计划与全量基线已就绪时，先按精确输入版本号探测变动光环：
            // 1) 无变动时直接零清理、零重算、零快照差量返回（覆盖 90%+ 战斗血量/数值小幅波动调用）；
            // 2) 有变动时仅重算受影响的少数槽位，其余未变动的静态/动态 Tier 0/1/2 直接零求值回放。
            if (usePlanCache && inputVersions != null && activeAuras.Count > 0
                && !tagAurasDependOnAttrWrites && !hasNonPureTagAuras
                && !(activeCyclicState != null && activeCyclicState.HasActiveCycle))
            {
                var pc = planCache!;
                if (pc.HasFullIncrementalBaseline
                    && pc.StaticCacheValid
                    && pc.LastCallTrackedSnapshots == wantSnapshots
                    && inputVersions.ForceFullReevalVersion == pc.LastForceFullReevalVersion
                    && inputVersions.TinyVersion == pc.LastTinyVersion
                    && (!pc.HasStaticRequireExistingOutputAttr || inputVersions.OutputAttrSchemaVersion == pc.LastOutputAttrSchemaVersion)
                    && pc.AreStaticWatchedSourcesUnchanged())
                {
                    Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> incOwnerMap;
                    if (prebuiltCardOwnerMap != null)
                    {
                        incOwnerMap = prebuiltCardOwnerMap;
                    }
                    else
                    {
                        incOwnerMap = scratch.LocalCardOwnerMap;
                        incOwnerMap.Clear();
                        PopulateOwnerMap(p1, incOwnerMap);
                        if (p2 != null) PopulateOwnerMap(p2, incOwnerMap);
                    }
                    bool incSkipFlyScan = pc.HasRecordedAffectedTargets && !anyAuraWritesFlying;
                    bool incTrackFlying = anyAuraWritesFlying
                        || (!incSkipFlyScan && (SideHasAppliedFlyingAura(p1) || (p2 != null && SideHasAppliedFlyingAura(p2))));

                    if (TryRunIncrementalCombatRecalc(
                        pc, inputVersions, p1, p2, scope, day, hour, repo, timeMs, sandstormActive,
                        effectiveAuraSeed, effectiveLockState, incOwnerMap,
                        incTrackFlying, wantSnapshots, ref snapshotSink, scratch, perf,
                        out var incTransitions, out noOpUnchanged))
                    {
                        return incTransitions;
                    }
                }
            }

            bool skipFlyingResidualScan = usePlanCache && planCache!.HasRecordedAffectedTargets && !anyAuraWritesFlying;
            bool trackFlying = anyAuraWritesFlying
                || (!skipFlyingResidualScan && (SideHasAppliedFlyingAura(p1) || (p2 != null && SideHasAppliedFlyingAura(p2))));
            Dictionary<CardInstance, bool>? wasFlying = null;
            Dictionary<CardInstance, CardInstance>? fixedFlyingGranters = null;
            Dictionary<CardInstance, CardInstance>? tier1FlyingGranters = null;
            Dictionary<CardInstance, CardInstance>? depFlyingGranters = null;
            if (trackFlying)
            {
                wasFlying = scratch.WasFlying;
                wasFlying.Clear();
                CaptureFlyingState(p1, wasFlying);
                if (p2 != null) CaptureFlyingState(p2, wasFlying);
                fixedFlyingGranters = scratch.FixedFlyingGranters;
                fixedFlyingGranters.Clear();
                tier1FlyingGranters = scratch.Tier1FlyingGranters;
                tier1FlyingGranters.Clear();
                depFlyingGranters = scratch.FlyingGranters;
                depFlyingGranters.Clear();
            }

            if (usePlanCache && planCache!.HasRecordedAffectedTargets && !(activeCyclicState != null && activeCyclicState.HasActiveCycle))
            {
                planCache.ClearLastAffectedAuraModifiers();
            }
            else
            {
                ClearSide(p1);
                if (p2 != null) ClearSide(p2);
                ClearSelectionCards(selectionCards);
                ClearSelectionCards(externalAuraCards);
            }

            var fixedStaging = scratch.FixedStaging;
            void SeedPocketFoldIntoFixedStaging()
            {
                if (p1PocketFoldTarget != null)
                    fixedStaging.CardAttrs.Add((p1PocketFoldTarget, "Tiny", "Add", 1.0));
                if (p2PocketFoldTarget != null)
                    fixedStaging.CardAttrs.Add((p2PocketFoldTarget, "Tiny", "Add", 1.0));
            }
            AuraStagingBuffer? finalTier1Staging = null;
            AuraStagingBuffer? finalDepStaging = null;
            AuraStagingBuffer? finalSeparateTagStaging = null;
            List<AuraEffectTargetsSnapshot>? replayCyclicSnapshots = null;
            bool usedCachedStaticTier0 = false;
            bool builtIncrementalBaselineThisCall = false;

            if (activeAuras.Count == 0)
            {
                activeCyclicState?.Reset();
                if (p1PocketFoldTarget != null)
                    p1PocketFoldTarget.ApplyAuraAttribute("Tiny", "Add", 1.0);
                if (p2PocketFoldTarget != null)
                    p2PocketFoldTarget.ApplyAuraAttribute("Tiny", "Add", 1.0);
                if (usePlanCache)
                {
                    planCache!.BeginRecordAffectedTargets();
                    planCache.EndRecordAffectedTargets();
                }
            }

            if (activeAuras.Count > 0)
            {
                // 构建或复用 O(1) 卡牌归属快表（在整次 RecalculateAurasInternal 期间拓扑不变）
                Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap;
                if (prebuiltCardOwnerMap != null)
                {
                    ownerMap = prebuiltCardOwnerMap;
                }
                else
                {
                    ownerMap = scratch.LocalCardOwnerMap;
                    ownerMap.Clear();
                    PopulateOwnerMap(p1, ownerMap);
                    if (p2 != null) PopulateOwnerMap(p2, ownerMap);
                }

                // 无 Tier 2 光环时立刻清理历史成环态，99.9% 普通对局走原零开销快路径
                if (cyclicAuras.Count == 0 && activeCyclicState != null && activeCyclicState.HasActiveCycle)
                    activeCyclicState.Reset();

                // #6416 根治：将无环收敛上限从 5 提升至 8，避免厨子合法 5 跳无环链（如 Chrono Bloom -> Giant Sub -> Fire Claw -> Mossy Fire Claw）
                // 缺少第 6 轮确认 pass 被误判为真环截断；已提前收敛盘面会立刻 break，零额外开销。
                const int MaxAuraPasses = 8;
                bool trackSnapshots = wantSnapshots;
                fixedStaging.Clear();
                fixedStaging.TrackSnapshots = trackSnapshots;
                SeedPocketFoldIntoFixedStaging();

                var prevTier1 = scratch.Tier1StagingA;
                var nextTier1 = scratch.Tier1StagingB;
                prevTier1.Clear();
                nextTier1.Clear();
                prevTier1.TrackSnapshots = trackSnapshots;

                var prevDep = scratch.StagingA;
                var nextDep = scratch.StagingB;
                prevDep.Clear();
                nextDep.Clear();
                prevDep.TrackSnapshots = trackSnapshots;

                var committedTags = scratch.TagStagingA;
                var tagWork1 = scratch.TagStagingB;
                var tagWork2 = scratch.TagStagingScratch;
                committedTags.Clear();
                tagWork1.Clear();
                tagWork2.Clear();

                var effectiveRng = new Random(effectiveAuraSeed);

                bool ReconvergeTags()
                {
                    var res = ConvergeTagAurasToFixedPoint(
                        tagAuras, anyTagAuraReadsTags, committedTags, tagWork1, tagWork2,
                        p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
                        effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap,
                        trackSnapshots, scratch, perf);
                    bool changed = !res.TagSetsEqual(committedTags);
                    var oldCommitted = committedTags;
                    committedTags = res;
                    if (ReferenceEquals(res, tagWork1))
                        tagWork1 = oldCommitted;
                    else
                        tagWork2 = oldCommitted;
                    return changed;
                }

                // 若将走 Stage B 且满足战斗静态缓存条件，则把静态独立标签延迟到静态缓存分支统一处理，避免每调用重跑标签收敛
                bool deferIndependentTagsToStaticCache = usePlanCache
                    && !tagAurasDependOnAttrWrites
                    && !hasNonPureTagAuras
                    && planCache!.AllTagAurasStatic
                    && !(cyclicAuras.Count > 0 && activeCyclicState != null && activeCyclicState.HasActiveCycle);

                // 独立纯标签光环（不依赖任何属性光环写入，覆盖 99.9% 标签对局）直接前置收敛到唯一不动点并合入 fixedStaging
                AuraStagingBuffer? fixedIndependentTags = null;
                bool tagsMergedIntoFixed = false;
                if (hasTagAuras && !tagAurasDependOnAttrWrites && !deferIndependentTagsToStaticCache)
                {
                    ReconvergeTags();
                    fixedIndependentTags = committedTags;
                    if (!fixedIndependentTags.IsEmpty)
                        fixedStaging.AppendFrom(fixedIndependentTags);
                    tagsMergedIntoFixed = true;
                }

                bool handledByStickyCycle = false;

                // 阶段 A：若存在已激活的活跃成环态，优先用 Tier 0+1 干净基线校验拓扑签名并执行粘性单步/同帧幂等/停机短路
                if (cyclicAuras.Count > 0 && activeCyclicState != null && activeCyclicState.HasActiveCycle)
                {
                    if (tagAurasDependOnAttrWrites)
                        ReconvergeTags();

                    EvaluateTier0AndTier1Fixed(
                        independentAuras, oneHopAuras, oneHopLayerEnds,
                        p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
                        effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap,
                        fixedFlyingGranters, tier1FlyingGranters, fixedStaging, prevTier1, nextTier1,
                        trackSnapshots, scratch, perf);

                    if (tagAurasDependOnAttrWrites)
                    {
                        bool stageATagsChanged = ReconvergeTags();
                        if (stageATagsChanged && oneHopAuras.Count > 0)
                        {
                            // 若 Tier 0+1 属性（如 Tiny）改变了标签收敛结果，重建 Tier 0 并在最新标签上按拓扑逐层重跑无环光环
                            ClearSide(p1);
                            if (p2 != null) ClearSide(p2);
                            ClearSelectionCards(selectionCards);
                            ClearSelectionCards(externalAuraCards);
                            fixedStaging.Clear();
                            fixedStaging.TrackSnapshots = trackSnapshots;
                            SeedPocketFoldIntoFixedStaging();
                            if (!committedTags.IsEmpty)
                            {
                                committedTags.CommitTagsOnly();
                                fixedStaging.AppendFrom(committedTags);
                            }
                            fixedFlyingGranters?.Clear();
                            tier1FlyingGranters?.Clear();
                            EvaluateTier0AndTier1Fixed(
                                independentAuras, oneHopAuras, oneHopLayerEnds,
                                p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
                                effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap,
                                fixedFlyingGranters, tier1FlyingGranters, fixedStaging, prevTier1, nextTier1,
                                trackSnapshots, scratch, perf);
                            ReconvergeTags();
                        }
                        if (!committedTags.IsEmpty)
                            fixedStaging.AppendFrom(committedTags);
                        tagsMergedIntoFixed = true;
                    }

                    // 盘面当前已应用完整的 fixedStaging（Tier 0 + Tier 1 + 已收敛标签），据此计算精准依赖边拓扑签名
                    ulong curTopoHash = ComputeCyclicTopologyHash(
                        cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
                        effectiveRng, visitedEncounters, ownerMap, scratch);

                    if (curTopoHash == activeCyclicState.TopologyHash)
                    {
                        handledByStickyCycle = true;
                        bool sameCombatTick = isCombat && activeCyclicState.LastSteppedTimeMs == timeMs;
                        ulong curNonCyclicHash = ComputeCyclicNonCyclicInputHash(cyclicAuras, p1, p2, scratch);

                        if (!allowCyclicStep || sameCombatTick
                            || (!activeCyclicState.IsActivelyGrowing && curNonCyclicHash == activeCyclicState.LastNonCyclicInputHash))
                        {
                            // 同帧幂等 / 补弹禁步进 / 撞顶或收敛已停机且非环基线未变：直接回放上轮净成环增量，零冗余计算
                            ApplyCyclicDeltaSnapshot(activeCyclicState, depFlyingGranters);
                            if (trackSnapshots) replayCyclicSnapshots = activeCyclicState.PrevSnapshots;
                        }
                        else
                        {
                            // 推进严格 1 轮对称成环步进（含 CyclicAuraCap = 999_999 精准钳制与收敛/撞顶自动停机）
                            StepCyclicAurasOneRound(
                                activeCyclicState,
                                cyclicAuras,
                                fixedStaging,
                                p1, p2, scope, day, hour, repo, selectionCards, externalAuraCards, currentEncounterId, timeMs, sandstormActive,
                                effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap,
                                depFlyingGranters, trackSnapshots, curNonCyclicHash, scratch, perf);
                            if (trackSnapshots) replayCyclicSnapshots = activeCyclicState.PrevSnapshots;
                        }
                    }
                    else
                    {
                        // 拆环 / 移走 / 换邻 / 摧毁 / 禁用 / 变形 / 换附魔：立刻清零重置，退回冷启动干净重算
                        activeCyclicState.Reset();
                        ClearSide(p1);
                        if (p2 != null) ClearSide(p2);
                        ClearSelectionCards(selectionCards);
                        ClearSelectionCards(externalAuraCards);
                        fixedStaging.Clear();
                        fixedStaging.TrackSnapshots = trackSnapshots;
                        SeedPocketFoldIntoFixedStaging();
                        prevTier1.Clear();
                        prevTier1.TrackSnapshots = trackSnapshots;
                        nextTier1.Clear();
                        fixedFlyingGranters?.Clear();
                        tier1FlyingGranters?.Clear();
                        depFlyingGranters?.Clear();
                        if (fixedIndependentTags != null)
                        {
                            fixedIndependentTags.CommitTagsOnly();
                            if (!fixedIndependentTags.IsEmpty)
                                fixedStaging.AppendFrom(fixedIndependentTags);
                            tagsMergedIntoFixed = true;
                        }
                        else
                        {
                            committedTags.Clear();
                            tagsMergedIntoFixed = false;
                        }
                    }
                }

                // 阶段 B：常规路径 / 冷启动收敛探测
                if (!handledByStickyCycle)
                {
                    bool tier2Converged = cyclicAuras.Count == 0;

                    if (!tagAurasDependOnAttrWrites && !hasNonPureTagAuras)
                    {
                        // 拓扑序无损快路径（99.9% 战斗/局外对局）：
                        // 1) Tier 0 (Independent) 零依赖直接提交（战斗内可复用静态 Tier 0 缓冲与静态独立标签，零重算）；
                        // 2) Tier 1 (OneHop) 仅依赖 Tier 0，读已提交盘面 1 遍即得终值并合并入 fixedStaging（彻底消除旧 Pass 1 脏求值与 Pass 2 返工）；
                        // 3) Tier 2 (Cyclic) 在终态 Tier 0+1 盘面上仅做真实收敛探测。
                        if (usePlanCache)
                        {
                            var pc = planCache!;
                            if (pc.StaticCacheValid && pc.StaticCacheTrackedSnapshots == trackSnapshots && pc.AreStaticWatchedSourcesUnchanged())
                            {
                                usedCachedStaticTier0 = true;
                                if (!pc.CachedIndependentTags.IsEmpty)
                                    pc.CachedIndependentTags.CommitTagsOnly();
                                if (!pc.StaticFixedStaging.IsEmpty)
                                    pc.StaticFixedStaging.CommitAttrs();
                                tagsMergedIntoFixed = true;
                            }
                            else
                            {
                                pc.CachedIndependentTags.Clear();
                                if (hasTagAuras && pc.AllTagAurasStatic)
                                {
                                    ReconvergeTags();
                                    if (!committedTags.IsEmpty)
                                    {
                                        pc.CachedIndependentTags.TrackSnapshots = trackSnapshots;
                                        pc.CachedIndependentTags.AppendFrom(committedTags);
                                    }
                                    tagsMergedIntoFixed = true;
                                }

                                pc.StaticFixedStaging.Clear();
                                pc.StaticFixedStaging.TrackSnapshots = trackSnapshots;
                                pc.StaticWatchedSources.Clear();
                                var seenWatched = scratch.ExternalDedupSet;
                                seenWatched.Clear();
                                if (hasTagAuras && pc.AllTagAurasStatic)
                                {
                                    for (int wi = 0; wi < tagAuras.Count; wi++)
                                    {
                                        var te = tagAuras[wi];
                                        if (te.Meta.ReadSelfOnlyCardAttrs.Length > 0 && seenWatched.Add(te.SourceCard))
                                            pc.StaticWatchedSources.Add((te.SourceCard, te.SourceCard.NonAuraVersion));
                                    }
                                }
                                for (int wi = 0; wi < pc.StaticIndependentAuras.Count; wi++)
                                {
                                    var se = pc.StaticIndependentAuras[wi];
                                    if (se.Meta.ReadSelfOnlyCardAttrs.Length > 0 && seenWatched.Add(se.SourceCard))
                                        pc.StaticWatchedSources.Add((se.SourceCard, se.SourceCard.NonAuraVersion));
                                }
                                seenWatched.Clear();

                                EvaluateAuraBatch(pc.StaticIndependentAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, flyingGranters: null, pc.StaticFixedStaging, scratch, perf);
                                if (!pc.StaticFixedStaging.IsEmpty)
                                    pc.StaticFixedStaging.CommitAttrs();

                                pc.StaticSnapshots.Clear();
                                if (trackSnapshots)
                                {
                                    if (!pc.CachedIndependentTags.IsEmpty)
                                        pc.CachedIndependentTags.ExportSnapshots(pc.StaticSnapshots);
                                    if (!pc.StaticFixedStaging.IsEmpty)
                                        pc.StaticFixedStaging.ExportSnapshots(pc.StaticSnapshots);
                                }
                                pc.StaticCacheTrackedSnapshots = trackSnapshots;
                                pc.StaticCacheValid = true;
                                usedCachedStaticTier0 = true;
                            }

                            if (perf != null) perf.TotalPasses++;
                            if (inputVersions != null && pc.DynamicTier0Slots.Length == pc.DynamicIndependentAuras.Count)
                            {
                                // 基线构建模式：逐条求值动态 Tier 0 与 Tier 1 填充记忆槽，供后续 1000+ 次重算实现精准增量复用与零清理早退
                                int curSide = -1;
                                for (int di = 0; di < pc.DynamicIndependentAuras.Count; di++)
                                {
                                    var de = pc.DynamicIndependentAuras[di];
                                    var slot = pc.DynamicTier0Slots[di];
                                    slot.Reset();
                                    EvaluateSingleAuraIntoSlot(de, slot, p1, p2, scope, day, hour, repo, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, ownerMap, trackFlying, trackSnapshots, ref curSide, scratch, perf);
                                    if (!slot.Output.IsEmpty)
                                    {
                                        slot.Output.CommitAttrs();
                                        fixedStaging.AppendFrom(slot.Output);
                                    }
                                    if (fixedFlyingGranters != null && slot.FlyingGranters.Count > 0)
                                    {
                                        for (int fi = 0; fi < slot.FlyingGranters.Count; fi++)
                                            fixedFlyingGranters[slot.FlyingGranters[fi].Target] = slot.FlyingGranters[fi].Source;
                                    }
                                }
                                if (pc.OneHopSlots.Length == oneHopAuras.Count)
                                {
                                    int baseLayerCount = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds.Count : (oneHopAuras.Count > 0 ? 1 : 0);
                                    int layerStart = 0;
                                    for (int li = 0; li < baseLayerCount; li++)
                                    {
                                        int layerEnd = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds[li] : oneHopAuras.Count;
                                        for (int oi = layerStart; oi < layerEnd; oi++)
                                        {
                                            var oe = oneHopAuras[oi];
                                            var slot = pc.OneHopSlots[oi];
                                            slot.Reset();
                                            EvaluateSingleAuraIntoSlot(oe, slot, p1, p2, scope, day, hour, repo, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, ownerMap, trackFlying, trackSnapshots, ref curSide, scratch, perf);
                                        }
                                        for (int oi = layerStart; oi < layerEnd; oi++)
                                        {
                                            var slot = pc.OneHopSlots[oi];
                                            if (!slot.Output.IsEmpty)
                                            {
                                                slot.Output.CommitAttrs();
                                                fixedStaging.AppendFrom(slot.Output);
                                            }
                                            if (fixedFlyingGranters != null && slot.FlyingGranters.Count > 0)
                                            {
                                                for (int fi = 0; fi < slot.FlyingGranters.Count; fi++)
                                                    fixedFlyingGranters[slot.FlyingGranters[fi].Target] = slot.FlyingGranters[fi].Source;
                                            }
                                        }
                                        layerStart = layerEnd;
                                    }
                                    builtIncrementalBaselineThisCall = true;
                                }
                                scratch.AuraCtx.SelfCard = null;
                                scratch.AuraCtx.TriggerSourceCard = null;
                                scratch.AuraCtx.TriggerTargetCard = null;
                            }
                            else
                            {
                                EvaluateAuraBatch(pc.DynamicIndependentAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, fixedFlyingGranters, fixedStaging, scratch, perf);
                                if (!fixedStaging.IsEmpty)
                                    fixedStaging.CommitAttrs();
                            }
                        }
                        else
                        {
                            if (perf != null) perf.TotalPasses++;
                            EvaluateAuraBatch(independentAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, fixedFlyingGranters, fixedStaging, scratch, perf);
                            if (!fixedStaging.IsEmpty)
                                fixedStaging.CommitAttrs();
                        }

                        // Tier 1..K (OneHop + 深度无环拓扑层)：每层在已提交的上一层终态盘面上单遍求值并提交（若已在增量基线构建中逐层提交则跳过）
                        if (!builtIncrementalBaselineThisCall && oneHopAuras.Count > 0)
                        {
                            int acyclicLayerCount = oneHopLayerEnds.Count > 0 ? oneHopLayerEnds.Count : 1;
                            int layerStart = 0;
                            for (int li = 0; li < acyclicLayerCount; li++)
                            {
                                int layerEnd = oneHopLayerEnds.Count > 0 ? oneHopLayerEnds[li] : oneHopAuras.Count;
                                prevTier1.Clear();
                                prevTier1.TrackSnapshots = trackSnapshots;
                                tier1FlyingGranters?.Clear();
                                EvaluateAuraBatchSlice(oneHopAuras, layerStart, layerEnd, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, tier1FlyingGranters, prevTier1, scratch, perf);
                                if (!prevTier1.IsEmpty)
                                {
                                    prevTier1.CommitAttrs();
                                    fixedStaging.AppendFrom(prevTier1);
                                    if (fixedFlyingGranters != null && tier1FlyingGranters != null && tier1FlyingGranters.Count > 0)
                                    {
                                        foreach (var (tgt, src) in tier1FlyingGranters)
                                            fixedFlyingGranters[tgt] = src;
                                        tier1FlyingGranters.Clear();
                                    }
                                }
                                layerStart = layerEnd;
                            }
                            finalTier1Staging = null;
                        }

                        // Tier 2 (Cyclic)：在已定格的 Tier 0+1 盘面上执行收敛探测
                        if (cyclicAuras.Count > 0)
                        {
                            EvaluateAuraBatch(cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, depFlyingGranters, prevDep, scratch, perf);
                            finalDepStaging = prevDep;
                            if (prevDep.IsEmpty)
                            {
                                tier2Converged = true;
                            }
                            else
                            {
                                prevDep.Commit();
                                for (int pass = 2; pass <= MaxAuraPasses; pass++)
                                {
                                    if (perf != null) perf.TotalPasses++;
                                    nextDep.Clear();
                                    nextDep.TrackSnapshots = trackSnapshots;
                                    depFlyingGranters?.Clear();

                                    EvaluateAuraBatch(cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, depFlyingGranters, nextDep, scratch, perf);

                                    if (nextDep.EqualsBuffer(prevDep))
                                    {
                                        tier2Converged = true;
                                        break;
                                    }

                                    if (usedCachedStaticTier0)
                                    {
                                        planCache!.CachedIndependentTags.ClearTargets();
                                        planCache.StaticFixedStaging.ClearTargets();
                                    }
                                    fixedStaging.ClearTargets();
                                    prevDep.ClearTargets();
                                    if (usedCachedStaticTier0)
                                    {
                                        if (!planCache!.CachedIndependentTags.IsEmpty)
                                            planCache.CachedIndependentTags.CommitTagsOnly();
                                        if (!planCache.StaticFixedStaging.IsEmpty)
                                            planCache.StaticFixedStaging.CommitAttrs();
                                    }
                                    AuraStagingBuffer.CommitSplit(fixedStaging, nextDep);
                                    finalDepStaging = nextDep;
                                    (prevDep, nextDep) = (nextDep, prevDep);
                                }
                            }
                        }
                    }
                    else
                    {
                        if (tagAurasDependOnAttrWrites)
                            ReconvergeTags();

                        // 含属性驱动标签或非纯标签光环的回退路径（保持完整 Pass 1..5 联合收敛）
                        if (perf != null) perf.TotalPasses++;
                        EvaluateAuraBatch(independentAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, fixedFlyingGranters, fixedStaging, scratch, perf);
                        EvaluateAuraBatch(oneHopAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, tier1FlyingGranters, prevTier1, scratch, perf);
                        EvaluateAuraBatch(cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, depFlyingGranters, prevDep, scratch, perf);
                        AuraStagingBuffer.CommitSplit3(fixedStaging, prevTier1, prevDep);
                        finalTier1Staging = prevTier1;
                        finalDepStaging = prevDep;

                        bool tagsChangedAfterPass1 = tagAurasDependOnAttrWrites && ReconvergeTags();

                        bool needPass3Plus = false;
                        if ((oneHopAuras.Count > 0 || cyclicAuras.Count > 0)
                            && (!fixedStaging.IsEmpty || !prevTier1.IsEmpty || !prevDep.IsEmpty || tagsChangedAfterPass1 || (tagAurasDependOnAttrWrites && !committedTags.IsEmpty)))
                        {
                            if (perf != null) perf.TotalPasses++;
                            nextTier1.Clear();
                            nextTier1.TrackSnapshots = trackSnapshots;
                            tier1FlyingGranters?.Clear();

                            nextDep.Clear();
                            nextDep.TrackSnapshots = trackSnapshots;
                            depFlyingGranters?.Clear();

                            EvaluateAuraBatch(oneHopAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, tier1FlyingGranters, nextTier1, scratch, perf);
                            EvaluateAuraBatch(cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, depFlyingGranters, nextDep, scratch, perf);

                            bool convergedAtPass2 = nextTier1.EqualsBuffer(prevTier1) && nextDep.EqualsBuffer(prevDep);
                            if (convergedAtPass2)
                            {
                                tier2Converged = true;
                            }
                            else
                            {
                                fixedStaging.ClearTargets();
                                prevTier1.ClearTargets();
                                prevDep.ClearTargets();
                                AuraStagingBuffer.CommitSplit3(fixedStaging, nextTier1, nextDep);
                                if (tagAurasDependOnAttrWrites)
                                    ReconvergeTags();
                                finalTier1Staging = nextTier1;
                                finalDepStaging = nextDep;

                                if (cyclicAuras.Count > 0)
                                {
                                    if (!nextTier1.IsEmpty)
                                    {
                                        fixedStaging.AppendFrom(nextTier1);
                                        if (fixedFlyingGranters != null && tier1FlyingGranters != null && tier1FlyingGranters.Count > 0)
                                        {
                                            foreach (var (tgt, src) in tier1FlyingGranters)
                                                fixedFlyingGranters[tgt] = src;
                                            tier1FlyingGranters.Clear();
                                        }
                                    }
                                    finalTier1Staging = null;
                                    (prevDep, nextDep) = (nextDep, prevDep);
                                    needPass3Plus = true;
                                }
                            }
                        }
                        else
                        {
                            tier2Converged = true;
                        }

                        if (needPass3Plus)
                        {
                            for (int pass = 3; pass <= MaxAuraPasses; pass++)
                            {
                                if (perf != null) perf.TotalPasses++;
                                nextDep.Clear();
                                nextDep.TrackSnapshots = trackSnapshots;
                                depFlyingGranters?.Clear();

                                EvaluateAuraBatch(cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap, depFlyingGranters, nextDep, scratch, perf);

                                if (nextDep.EqualsBuffer(prevDep))
                                {
                                    tier2Converged = true;
                                    break;
                                }

                                fixedStaging.ClearTargets();
                                prevDep.ClearTargets();
                                AuraStagingBuffer.CommitSplit(fixedStaging, nextDep);
                                if (tagAurasDependOnAttrWrites)
                                    ReconvergeTags();
                                finalDepStaging = nextDep;
                                (prevDep, nextDep) = (nextDep, prevDep);
                            }
                        }
                    }

                    // 跑满 5 轮仍未收敛 → 捕获到真实反馈环（左脚踩右脚），切换为自洽对称冷启动首轮并持久化 CyclicAuraState
                    if (!tier2Converged && cyclicAuras.Count > 0)
                    {
                        if (usedCachedStaticTier0)
                        {
                            if (!planCache!.CachedIndependentTags.IsEmpty)
                                fixedStaging.AppendFrom(planCache.CachedIndependentTags);
                            if (!planCache.StaticFixedStaging.IsEmpty)
                                fixedStaging.AppendFrom(planCache.StaticFixedStaging);
                            usedCachedStaticTier0 = false;
                        }
                        if (tagAurasDependOnAttrWrites)
                        {
                            // 基于干净的 Tier 0+1 fixedStaging 重收敛一次标签并并入 fixedStaging，使成环冷启动始终具备完整收敛标签
                            ClearSide(p1);
                            if (p2 != null) ClearSide(p2);
                            ClearSelectionCards(selectionCards);
                            ClearSelectionCards(externalAuraCards);
                            fixedStaging.Commit();
                            committedTags.Clear();
                            ReconvergeTags();
                            if (!committedTags.IsEmpty)
                                fixedStaging.AppendFrom(committedTags);
                            tagsMergedIntoFixed = true;
                        }
                        activeCyclicState ??= (p1.CyclicAuraRuntime ??= new CyclicAuraState());
                        InitializeActiveCyclicStateFromColdStart(
                            activeCyclicState,
                            cyclicAuras,
                            fixedStaging,
                            p1, p2, scope, day, hour, repo, selectionCards, externalAuraCards, currentEncounterId, timeMs, sandstormActive,
                            effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters, ownerMap,
                            depFlyingGranters, trackSnapshots, scratch, perf);
                        // BUG-TBPU：仅当成环冷启动未能建立受控 CyclicAuraState 时才计入全局 AuraNonConvergent 异常，
                        // 避免合法反馈环在商店预览/拓扑切换重算时反复刷爆全局异常计数（如 delta=15 而单场 auraNonConv=0）。
                        if (!activeCyclicState.HasActiveCycle)
                            BazaarCore.Combat.CoreAnomalyCounters.RecordAuraNonConvergent();
                        finalTier1Staging = null;
                        finalDepStaging = null;
                        if (trackSnapshots) replayCyclicSnapshots = activeCyclicState.PrevSnapshots;
                    }
                }

                if (hasTagAuras && !tagsMergedIntoFixed && !committedTags.IsEmpty)
                    finalSeparateTagStaging = committedTags;

                if (usePlanCache)
                {
                    if (activeCyclicState != null && activeCyclicState.HasActiveCycle)
                    {
                        planCache!.HasRecordedAffectedTargets = false;
                        planCache.HasFullIncrementalBaseline = false;
                    }
                    else
                    {
                        var pc = planCache!;
                        pc.BeginRecordAffectedTargets();
                        if (usedCachedStaticTier0)
                        {
                            pc.RecordAffectedFromBuffer(pc.CachedIndependentTags);
                            pc.RecordAffectedFromBuffer(pc.StaticFixedStaging);
                        }
                        pc.RecordAffectedFromBuffer(fixedStaging);
                        pc.RecordAffectedFromBuffer(finalTier1Staging);
                        pc.RecordAffectedFromBuffer(finalDepStaging);
                        pc.RecordAffectedFromBuffer(finalSeparateTagStaging);
                        pc.EndRecordAffectedTargets();

                        if (builtIncrementalBaselineThisCall && inputVersions != null)
                        {
                            pc.LastTier2Staging.Clear();
                            pc.LastTier2FlyingGranters.Clear();
                            pc.LastTier2Snapshots.Clear();
                            if (finalDepStaging != null && !finalDepStaging.IsEmpty)
                            {
                                pc.LastTier2Staging.TrackSnapshots = wantSnapshots;
                                pc.LastTier2Staging.CopyFrom(finalDepStaging);
                                if (wantSnapshots)
                                    pc.LastTier2Staging.ExportSnapshots(pc.LastTier2Snapshots);
                            }
                            if (depFlyingGranters != null && depFlyingGranters.Count > 0)
                            {
                                foreach (var (tgt, src) in depFlyingGranters)
                                    pc.LastTier2FlyingGranters.Add((tgt, src));
                            }
                            pc.RefreshTier2WatchedSources();
                            CapturePostCommitBaselineFingerprints(pc, inputVersions, p1, p2, sandstormActive, wantSnapshots);
                            pc.HasFullIncrementalBaseline = true;
                        }
                    }
                }
            }

            // BUG-TXZ5：局外统一投影海克斯减 CD 与最低冷却下限到瞬态 Aura 层（在全部原版光环与折叠空间收敛后运行，零战内双算）
            if (p1HasHextechOoc)
                BazaarCore.Combat.HextechCombatEngine.ApplyOutOfCombatHextechCooldownPreview(p1);
            if (p2HasHextechOoc && p2 != null)
                BazaarCore.Combat.HextechCombatEngine.ApplyOutOfCombatHextechCooldownPreview(p2);

            if (wantSnapshots)
            {
                snapshotSink ??= new List<AuraEffectTargetsSnapshot>(64);
                if (usedCachedStaticTier0 && planCache!.StaticSnapshots.Count > 0)
                    snapshotSink.AddRange(planCache.StaticSnapshots);
                AuraStagingBuffer.ExportSnapshotsMerged3(fixedStaging, finalTier1Staging, finalDepStaging, snapshotSink);
                if (finalSeparateTagStaging != null && !finalSeparateTagStaging.IsEmpty)
                    finalSeparateTagStaging.ExportSnapshots(snapshotSink);
                if (replayCyclicSnapshots != null && replayCyclicSnapshots.Count > 0)
                {
                    for (int i = 0; i < replayCyclicSnapshots.Count; i++)
                        snapshotSink.Add(replayCyclicSnapshots[i]);
                }
            }

            if (!trackFlying || wasFlying == null || fixedFlyingGranters == null || depFlyingGranters == null)
                return EmptyFlyingTransitions;

            // 合并各层飞行授予者（Tier 2 优先，其次 Tier 1，其次 Tier 0）
            if (tier1FlyingGranters != null && tier1FlyingGranters.Count > 0)
            {
                foreach (var (tgt, src) in tier1FlyingGranters)
                    depFlyingGranters.TryAdd(tgt, src);
            }
            if (fixedFlyingGranters.Count > 0)
            {
                foreach (var (tgt, src) in fixedFlyingGranters)
                    depFlyingGranters.TryAdd(tgt, src);
            }

            var transitions = new List<AuraFlyingTransition>();
            CollectFlyingTransitions(p1, wasFlying, depFlyingGranters, transitions);
            if (p2 != null) CollectFlyingTransitions(p2, wasFlying, depFlyingGranters, transitions);
            return transitions.Count == 0 ? EmptyFlyingTransitions : transitions;
        }
        finally
        {
            ReleaseScratch(scratch, pooled);
            if (perf != null) perf.ElapsedStopwatchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - perfStart;
        }
    }

    private static void RecordSingleEntryWritesIntoSets(
        in ActiveAuraEntry entry,
        HashSet<string> writtenGlobalCardAttrs,
        HashSet<(CardInstance Card, string Attr)> writtenSelfCardAttrs,
        HashSet<string> writtenSelfAttrNames,
        HashSet<string> writtenPlayerAttrs,
        ref bool wroteFlying,
        ref bool wroteAmmoMax)
    {
        var card = entry.SourceCard;
        var meta = entry.Meta;
        string? effectiveCardAttr = meta.ActionKind == AuraActionKind.CardModifyAttribute
            ? ResolveEffectiveCardModifyAttribute(card, meta, entry.IsEnchAura)
            : meta.WritesCardAttr;
        bool redirectedCardAttr = !string.Equals(effectiveCardAttr, meta.WritesCardAttr, StringComparison.OrdinalIgnoreCase);

        if (meta.WritesFlying) wroteFlying = true;
        if (meta.WritesAmmoMax && !redirectedCardAttr) wroteAmmoMax = true;

        if (effectiveCardAttr != null)
        {
            if (meta.WritesSelfCardOnly)
            {
                writtenSelfCardAttrs.Add((card, effectiveCardAttr));
                writtenSelfAttrNames.Add(effectiveCardAttr);
                if (!redirectedCardAttr && meta.WritesValueOrPrice)
                {
                    writtenSelfCardAttrs.Add((card, "Value")); writtenSelfAttrNames.Add("Value");
                    writtenSelfCardAttrs.Add((card, "SellPrice")); writtenSelfAttrNames.Add("SellPrice");
                    writtenSelfCardAttrs.Add((card, "BuyPrice")); writtenSelfAttrNames.Add("BuyPrice");
                }
                if (!redirectedCardAttr && meta.WritesCooldown)
                {
                    writtenSelfCardAttrs.Add((card, "CooldownMax")); writtenSelfAttrNames.Add("CooldownMax");
                    writtenSelfCardAttrs.Add((card, "Cooldown")); writtenSelfAttrNames.Add("Cooldown");
                    writtenSelfCardAttrs.Add((card, "FlatCooldownReduction")); writtenSelfAttrNames.Add("FlatCooldownReduction");
                    writtenSelfCardAttrs.Add((card, "PercentCooldownReduction")); writtenSelfAttrNames.Add("PercentCooldownReduction");
                    writtenSelfCardAttrs.Add((card, "CooldownDisabled")); writtenSelfAttrNames.Add("CooldownDisabled");
                    if (effectiveCardAttr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                        || effectiveCardAttr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
                    {
                        writtenSelfCardAttrs.Add((card, "__HasCooldown")); writtenSelfAttrNames.Add("__HasCooldown");
                    }
                }
                if (!redirectedCardAttr && meta.WritesAmmoPresence)
                {
                    writtenSelfCardAttrs.Add((card, "__HasAmmo")); writtenSelfAttrNames.Add("__HasAmmo");
                }
                if (!redirectedCardAttr && meta.WritesTempoCost)
                {
                    writtenSelfCardAttrs.Add((card, "TempoCost")); writtenSelfAttrNames.Add("TempoCost");
                    writtenSelfCardAttrs.Add((card, "FlatTempoCostReduction")); writtenSelfAttrNames.Add("FlatTempoCostReduction");
                    writtenSelfCardAttrs.Add((card, "PercentTempoCostReduction")); writtenSelfAttrNames.Add("PercentTempoCostReduction");
                }
            }
            else
            {
                writtenGlobalCardAttrs.Add(effectiveCardAttr);
                if (!redirectedCardAttr && meta.WritesValueOrPrice)
                {
                    writtenGlobalCardAttrs.Add("Value");
                    writtenGlobalCardAttrs.Add("SellPrice");
                    writtenGlobalCardAttrs.Add("BuyPrice");
                }
                if (!redirectedCardAttr && meta.WritesCooldown)
                {
                    writtenGlobalCardAttrs.Add("CooldownMax");
                    writtenGlobalCardAttrs.Add("Cooldown");
                    writtenGlobalCardAttrs.Add("FlatCooldownReduction");
                    writtenGlobalCardAttrs.Add("PercentCooldownReduction");
                    writtenGlobalCardAttrs.Add("CooldownDisabled");
                    if (effectiveCardAttr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                        || effectiveCardAttr.Equals("CooldownDisabled", StringComparison.OrdinalIgnoreCase))
                    {
                        writtenGlobalCardAttrs.Add("__HasCooldown");
                    }
                }
                if (!redirectedCardAttr && meta.WritesAmmoPresence)
                {
                    writtenGlobalCardAttrs.Add("__HasAmmo");
                }
                if (!redirectedCardAttr && meta.WritesTempoCost)
                {
                    writtenGlobalCardAttrs.Add("TempoCost");
                    writtenGlobalCardAttrs.Add("FlatTempoCostReduction");
                    writtenGlobalCardAttrs.Add("PercentTempoCostReduction");
                }
            }
        }
        if (meta.WritesPlayerAttr != null)
        {
            string pa = meta.WritesPlayerAttr;
            writtenPlayerAttrs.Add(pa);
            if (pa.Equals("HealthMax", StringComparison.OrdinalIgnoreCase))
            {
                writtenPlayerAttrs.Add("HealthMax"); writtenPlayerAttrs.Add("Health");
                writtenPlayerAttrs.Add("MissingHealth"); writtenPlayerAttrs.Add("HealthPercent");
            }
            else if (pa.Equals("Health", StringComparison.OrdinalIgnoreCase))
            {
                writtenPlayerAttrs.Add("Health"); writtenPlayerAttrs.Add("MissingHealth"); writtenPlayerAttrs.Add("HealthPercent");
            }
            else if (pa.Equals("Rage", StringComparison.OrdinalIgnoreCase) || pa.Equals("RageMax", StringComparison.OrdinalIgnoreCase))
            {
                writtenPlayerAttrs.Add("Rage"); writtenPlayerAttrs.Add("RageMax");
                writtenPlayerAttrs.Add("Enraged"); writtenPlayerAttrs.Add("EnragedDuration"); writtenPlayerAttrs.Add("EnragedDurationMax");
            }
            else if (pa.Equals("Enraged", StringComparison.OrdinalIgnoreCase)
                || pa.Equals("EnragedDuration", StringComparison.OrdinalIgnoreCase)
                || pa.Equals("EnragedDurationMax", StringComparison.OrdinalIgnoreCase))
            {
                writtenPlayerAttrs.Add("Enraged"); writtenPlayerAttrs.Add("EnragedDuration"); writtenPlayerAttrs.Add("EnragedDurationMax");
            }
            else if (pa.Equals("TempoGainCooldownMax", StringComparison.OrdinalIgnoreCase)
                || pa.Equals("FlatTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase)
                || pa.Equals("PercentTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase))
            {
                writtenPlayerAttrs.Add("TempoGainCooldownMax");
                writtenPlayerAttrs.Add("FlatTempoGainCooldownReduction");
                writtenPlayerAttrs.Add("PercentTempoGainCooldownReduction");
            }
        }
    }

    private static void ComputeLiveBoardDomainFingerprints(
        CombatAuraPlanCache pc,
        CombatAuraInputVersions inputVersions,
        PlayerState p1,
        PlayerState? p2,
        out ulong hsfFp,
        out ulong flyFp,
        out ulong hcFp,
        out ulong ammoFp,
        out ulong extCardVerSum)
    {
        hsfFp = 14695981039346656037UL;
        flyFp = 14695981039346656037UL;
        hcFp = 14695981039346656037UL;
        ammoFp = 14695981039346656037UL;
        extCardVerSum = 0;

        bool needHsf = pc.AnyDynamicReadsGenericStatus;
        bool needFly = pc.AnyDynamicReadsFlying;
        bool needHc = pc.AnyDynamicReadsHeatedChilled;
        bool needAmmo = pc.AnyDynamicReadsAmmo;
        bool needExt = inputVersions.HasExternalCardWriters && pc.WatchedGlobalCardAttrs.Count > 0;
        if (!needHsf && !needFly && !needHc && !needAmmo && !needExt)
            return;

        void ScanList(List<CardInstance> cards, ref ulong hsf, ref ulong fly, ref ulong hc, ref ulong ammo, ref ulong extSum)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                if (needHsf)
                {
                    hsf = MixFnv64(hsf, (ulong)(uint)c.FreezeMs);
                    hsf = MixFnv64(hsf, (ulong)(uint)c.SlowMs);
                    hsf = MixFnv64(hsf, (ulong)(uint)c.HasteMs);
                    hsf = MixFnv64(hsf, (c.IsDestroyed ? 1UL : 0UL) | (c.IsDisabled ? 2UL : 0UL));
                }
                if (needFly)
                    fly = MixFnv64(fly, c.GetAttribute("Flying") > 0 ? 1UL : 0UL);
                if (needHc)
                    hc = MixFnv64(hc, (c.Heated ? 1UL : 0UL) | (c.Chilled ? 2UL : 0UL));
                if (needAmmo)
                {
                    ammo = MixFnv64(ammo, (ulong)(uint)c.CurrentAmmo);
                    ammo = MixFnv64(ammo, (ulong)(uint)c.EffectiveAmmoMax);
                }
                if (needExt)
                    unchecked { extSum += (ulong)(uint)c.NonAuraVersion; }
            }
        }

        ScanList(p1.Hand.Cards, ref hsfFp, ref flyFp, ref hcFp, ref ammoFp, ref extCardVerSum);
        if (p1.Stash.Cards.Count > 0)
            ScanList(p1.Stash.Cards, ref hsfFp, ref flyFp, ref hcFp, ref ammoFp, ref extCardVerSum);
        if (p2 != null)
        {
            ScanList(p2.Hand.Cards, ref hsfFp, ref flyFp, ref hcFp, ref ammoFp, ref extCardVerSum);
            if (p2.Stash.Cards.Count > 0)
                ScanList(p2.Stash.Cards, ref hsfFp, ref flyFp, ref hcFp, ref ammoFp, ref extCardVerSum);
        }
    }

    private static void CapturePostCommitBaselineFingerprints(
        CombatAuraPlanCache pc,
        CombatAuraInputVersions inputVersions,
        PlayerState p1,
        PlayerState? p2,
        bool? sandstormActive,
        bool trackedSnapshots)
    {
        for (int k = 0; k < pc.WatchedPlayerAttrs.Count; k++)
        {
            string pa = pc.WatchedPlayerAttrs[k];
            pc.LastPostCommitP1PlayerVals[k] = p1.GetAttribute(pa);
            pc.LastPostCommitP2PlayerVals[k] = p2 != null ? p2.GetAttribute(pa) : 0.0;
        }
        for (int k = 0; k < pc.WatchedGlobalCardAttrs.Count; k++)
            pc.LastGlobalCardAttrVers[k] = inputVersions.GetCardAttrVersion(pc.WatchedGlobalCardAttrs[k]);

        ComputeLiveBoardDomainFingerprints(
            pc, inputVersions, p1, p2,
            out pc.LastHasteSlowFreezeFp,
            out pc.LastFlyingFp,
            out pc.LastHeatedChilledFp,
            out pc.LastAmmoFp,
            out pc.LastExternalCardsNonAuraSum);

        pc.LastCallTrackedSnapshots = trackedSnapshots;
        pc.LastForceFullReevalVersion = inputVersions.ForceFullReevalVersion;
        pc.LastOutputAttrSchemaVersion = inputVersions.OutputAttrSchemaVersion;
        pc.LastTinyVersion = inputVersions.TinyVersion;
        pc.LastAmmoVersion = inputVersions.AmmoVersion;
        pc.LastSandstorm = sandstormActive == true;
    }

    private static bool FlyingGrantersEqual(
        List<(CardInstance Target, CardInstance Source)> cached,
        Dictionary<CardInstance, CardInstance> probe)
    {
        if (cached.Count != probe.Count) return false;
        for (int i = 0; i < cached.Count; i++)
        {
            if (!probe.TryGetValue(cached[i].Target, out var src) || !ReferenceEquals(src, cached[i].Source))
                return false;
        }
        return true;
    }

    private static bool EvaluateSingleAuraIntoSlot(
        in ActiveAuraEntry entry,
        MemoizedAuraSlot slot,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        bool trackFlying,
        bool trackSnapshots,
        ref int curSide,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        var ctx = scratch.AuraCtx;
        int wantSide = entry.IsP1 ? 0 : 1;
        if (wantSide != curSide)
        {
            curSide = wantSide;
            var owner = entry.IsP1 ? p1 : p2!;
            var opp = entry.IsP1 ? p2 : p1;
            ctx.ResetForAuraPass(
                repo!, scope, owner, opp, effectiveRng, p1.PlayerId,
                day, hour, timeMs, currentEncounterId: null, visitedEncounters: null, selectionCards: null, sandstormActive);
            ctx.CardOwnerMap = ownerMap;
        }

        if (perf != null) perf.AppliedAurasEvaluated++;

        var probe = scratch.SingleAuraProbe;
        probe.Clear();
        probe.TrackSnapshots = trackSnapshots;
        var probeFly = (trackFlying && entry.Meta.WritesFlying) ? scratch.SingleAuraFlying : null;
        probeFly?.Clear();

        var card = entry.SourceCard;
        var aura = entry.Aura;
        ctx.SelfCard = card;
        ctx.TriggerSourceCard = card;
        ctx.TriggerTargetCard = null;

        bool prereqOk = aura.Prerequisites == null || aura.Prerequisites.Count == 0
            || ValueAndConditionEvaluator.EvaluatePrerequisites(aura.Prerequisites, ctx);
        if (prereqOk && aura.Action != null)
        {
            ApplyAuraAction(aura.Action, card, aura, entry.Meta, entry.IsEnchAura, ctx, auraRandomSeed, randomLockState, probeFly, probe, scratch);
        }

        slot.LastSourceNonAuraVersion = card.NonAuraVersion;

        bool sameOutput = slot.HasOutput
            && slot.Output.EqualsBuffer(probe)
            && (probeFly == null ? slot.FlyingGranters.Count == 0 : FlyingGrantersEqual(slot.FlyingGranters, probeFly));
        if (sameOutput)
            return false;

        slot.Output.TrackSnapshots = trackSnapshots;
        slot.Output.CopyFrom(probe);
        slot.FlyingGranters.Clear();
        if (probeFly != null && probeFly.Count > 0)
        {
            foreach (var (tgt, src) in probeFly)
                slot.FlyingGranters.Add((tgt, src));
        }
        slot.CachedSnapshots.Clear();
        if (trackSnapshots && !slot.Output.IsEmpty)
            slot.Output.ExportSnapshots(slot.CachedSnapshots);
        slot.HasOutput = true;
        return true;
    }

    private static bool IsSlotExternallyDirty(
        MemoizedAuraSlot slot,
        CardInstance sourceCard,
        bool[] changedPlayer,
        bool[] changedGlobalCard,
        byte changedStatusMask,
        bool ammoChanged,
        bool sandstormChanged,
        bool outputSchemaChanged)
    {
        if (slot.NeverMemoize || !slot.HasOutput) return true;
        if (slot.ReadsSelfOnly && sourceCard.NonAuraVersion != slot.LastSourceNonAuraVersion) return true;
        if ((slot.StatusReadMask & changedStatusMask) != 0) return true;
        if (slot.ReadsAmmo && ammoChanged) return true;
        if (slot.ReadsSandstorm && sandstormChanged) return true;
        if (slot.RequireExistingOutputAttr && outputSchemaChanged) return true;

        var pIdx = slot.PlayerAttrIndices;
        for (int i = 0; i < pIdx.Length; i++)
        {
            if (changedPlayer[pIdx[i]]) return true;
        }
        var gIdx = slot.GlobalCardAttrIndices;
        for (int i = 0; i < gIdx.Length; i++)
        {
            if (changedGlobalCard[gIdx[i]]) return true;
        }
        return false;
    }

    private static bool IsTier2ExternallyDirty(
        CombatAuraPlanCache pc,
        bool[] changedPlayer,
        bool[] changedGlobalCard,
        byte changedStatusMask,
        bool ammoChanged,
        bool sandstormChanged,
        bool outputSchemaChanged)
    {
        if (pc.CyclicAuras.Count == 0) return false;
        if (pc.Tier2NeverMemoize) return true;
        if ((pc.Tier2StatusReadMask & changedStatusMask) != 0) return true;
        if (pc.Tier2ReadsAmmo && ammoChanged) return true;
        if (pc.Tier2ReadsSandstorm && sandstormChanged) return true;
        if (pc.Tier2RequireExistingOutputAttr && outputSchemaChanged) return true;
        if (!pc.AreTier2WatchedSourcesUnchanged()) return true;

        var pIdx = pc.Tier2PlayerAttrIndices;
        for (int i = 0; i < pIdx.Length; i++)
        {
            if (changedPlayer[pIdx[i]]) return true;
        }
        var gIdx = pc.Tier2GlobalCardAttrIndices;
        for (int i = 0; i < gIdx.Length; i++)
        {
            if (changedGlobalCard[gIdx[i]]) return true;
        }
        return false;
    }

    private static bool TryRunIncrementalCombatRecalc(
        CombatAuraPlanCache pc,
        CombatAuraInputVersions inputVersions,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        int timeMs,
        bool? sandstormActive,
        int effectiveAuraSeed,
        AuraRandomLockState? effectiveLockState,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        bool trackFlying,
        bool wantSnapshots,
        ref List<AuraEffectTargetsSnapshot>? snapshotSink,
        ThreadScratch scratch,
        AuraPerfCounter? perf,
        out List<AuraFlyingTransition> transitions,
        out bool noOpUnchanged)
    {
        transitions = EmptyFlyingTransitions;
        noOpUnchanged = false;

        var changedPlayer = pc.ScratchChangedPlayerFlags;
        for (int k = 0; k < pc.WatchedPlayerAttrs.Count; k++)
        {
            string pa = pc.WatchedPlayerAttrs[k];
            double v1 = p1.GetAttribute(pa);
            double v2 = p2 != null ? p2.GetAttribute(pa) : 0.0;
            pc.ScratchCurP1PlayerVals[k] = v1;
            pc.ScratchCurP2PlayerVals[k] = v2;
            changedPlayer[k] = Math.Abs(v1 - pc.LastPostCommitP1PlayerVals[k]) > 1e-9
                || Math.Abs(v2 - pc.LastPostCommitP2PlayerVals[k]) > 1e-9;
        }

        ComputeLiveBoardDomainFingerprints(
            pc, inputVersions, p1, p2,
            out ulong curHsfFp, out ulong curFlyFp, out ulong curHcFp, out ulong curAmmoFp, out ulong curExtSum);

        bool externalCardsChanged = inputVersions.HasExternalCardWriters && curExtSum != pc.LastExternalCardsNonAuraSum;
        var changedGlobalCard = pc.ScratchChangedCardAttrFlags;
        for (int k = 0; k < pc.WatchedGlobalCardAttrs.Count; k++)
        {
            int curV = inputVersions.GetCardAttrVersion(pc.WatchedGlobalCardAttrs[k]);
            pc.ScratchCurGlobalCardAttrVers[k] = curV;
            changedGlobalCard[k] = externalCardsChanged || curV != pc.LastGlobalCardAttrVers[k];
        }

        byte changedStatusMask = 0;
        if (pc.AnyDynamicReadsGenericStatus && curHsfFp != pc.LastHasteSlowFreezeFp)
            changedStatusMask |= AuraCompiledMeta.StatusMaskGeneric;
        if (pc.AnyDynamicReadsFlying && curFlyFp != pc.LastFlyingFp)
            changedStatusMask |= AuraCompiledMeta.StatusMaskFlying;
        if (pc.AnyDynamicReadsHeatedChilled && curHcFp != pc.LastHeatedChilledFp)
            changedStatusMask |= AuraCompiledMeta.StatusMaskHeatedChilled;

        bool ammoChanged = pc.AnyDynamicReadsAmmo && (inputVersions.AmmoVersion != pc.LastAmmoVersion || curAmmoFp != pc.LastAmmoFp);
        bool sandstormChanged = pc.AnyDynamicReadsSandstorm && ((sandstormActive == true) != pc.LastSandstorm);
        bool outputSchemaChanged = inputVersions.OutputAttrSchemaVersion != pc.LastOutputAttrSchemaVersion;

        var changedWriteGlobalCardAttrs = scratch.WrittenGlobalCardAttrs;
        var changedWriteSelfCardAttrs = scratch.WrittenSelfCardAttrs;
        var changedWriteSelfAttrNames = scratch.WrittenSelfAttrNames;
        var changedWritePlayerAttrs = scratch.WrittenPlayerAttrs;
        var emptyTagSet = scratch.WrittenTagNames;
        changedWriteGlobalCardAttrs.Clear();
        changedWriteSelfCardAttrs.Clear();
        changedWriteSelfAttrNames.Clear();
        changedWritePlayerAttrs.Clear();
        emptyTagSet.Clear();
        bool changedWroteFlying = false;
        bool changedWroteAmmoMax = false;

        var effectiveRng = new Random(effectiveAuraSeed);
        int curSide = -1;

        // 阶段 I：清盘前探测所有输入变动的动态 Tier 0 光环（Tier 0 零光环依赖，读当前盘面与清盘后严格数学等价）
        bool anyTier0Changed = false;
        for (int i = 0; i < pc.DynamicIndependentAuras.Count; i++)
        {
            var entry = pc.DynamicIndependentAuras[i];
            var slot = pc.DynamicTier0Slots[i];
            if (!IsSlotExternallyDirty(slot, entry.SourceCard, changedPlayer, changedGlobalCard, changedStatusMask, ammoChanged, sandstormChanged, outputSchemaChanged))
                continue;
            if (EvaluateSingleAuraIntoSlot(entry, slot, p1, p2, scope, day, hour, repo, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, ownerMap, trackFlying, wantSnapshots, ref curSide, scratch, perf))
            {
                anyTier0Changed = true;
                RecordSingleEntryWritesIntoSets(entry, changedWriteGlobalCardAttrs, changedWriteSelfCardAttrs, changedWriteSelfAttrNames, changedWritePlayerAttrs, ref changedWroteFlying, ref changedWroteAmmoMax);
            }
        }

        // 阶段 II：若 Tier 0 零变化，则在清盘前按拓扑层逐层探测外部输入变动的无环依赖光环（每层均不读本层及后续层写集，读当前盘面与清盘后严格数学等价）
        bool anyTier1Changed = false;
        int firstChangedAcyclicLayer = -1;
        int acyclicLayerCount = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds.Count : (pc.OneHopAuras.Count > 0 ? 1 : 0);
        if (!anyTier0Changed && acyclicLayerCount > 0)
        {
            int layerStart = 0;
            for (int li = 0; li < acyclicLayerCount; li++)
            {
                int layerEnd = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds[li] : pc.OneHopAuras.Count;
                bool thisLayerChanged = false;
                for (int i = layerStart; i < layerEnd; i++)
                {
                    var entry = pc.OneHopAuras[i];
                    var slot = pc.OneHopSlots[i];
                    if (!IsSlotExternallyDirty(slot, entry.SourceCard, changedPlayer, changedGlobalCard, changedStatusMask, ammoChanged, sandstormChanged, outputSchemaChanged))
                        continue;
                    if (EvaluateSingleAuraIntoSlot(entry, slot, p1, p2, scope, day, hour, repo, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, ownerMap, trackFlying, wantSnapshots, ref curSide, scratch, perf))
                    {
                        thisLayerChanged = true;
                        anyTier1Changed = true;
                        RecordSingleEntryWritesIntoSets(entry, changedWriteGlobalCardAttrs, changedWriteSelfCardAttrs, changedWriteSelfAttrNames, changedWritePlayerAttrs, ref changedWroteFlying, ref changedWroteAmmoMax);
                    }
                }
                if (thisLayerChanged)
                {
                    firstChangedAcyclicLayer = li;
                    break;
                }
                layerStart = layerEnd;
            }
        }

        bool tier2ExtDirty = IsTier2ExternallyDirty(pc, changedPlayer, changedGlobalCard, changedStatusMask, ammoChanged, sandstormChanged, outputSchemaChanged);

        // 阶段 III：零变动直接早退！（不清理、不重算、不推进 AttributeVersion、不触发快照差量）
        if (!anyTier0Changed && !anyTier1Changed && !tier2ExtDirty)
        {
            scratch.AuraCtx.SelfCard = null;
            scratch.AuraCtx.TriggerSourceCard = null;
            scratch.AuraCtx.TriggerTargetCard = null;
            for (int k = 0; k < pc.WatchedPlayerAttrs.Count; k++)
            {
                pc.LastPostCommitP1PlayerVals[k] = pc.ScratchCurP1PlayerVals[k];
                pc.LastPostCommitP2PlayerVals[k] = pc.ScratchCurP2PlayerVals[k];
            }
            for (int k = 0; k < pc.WatchedGlobalCardAttrs.Count; k++)
                pc.LastGlobalCardAttrVers[k] = pc.ScratchCurGlobalCardAttrVers[k];
            pc.LastHasteSlowFreezeFp = curHsfFp;
            pc.LastFlyingFp = curFlyFp;
            pc.LastHeatedChilledFp = curHcFp;
            pc.LastAmmoFp = curAmmoFp;
            pc.LastExternalCardsNonAuraSum = curExtSum;
            pc.LastOutputAttrSchemaVersion = inputVersions.OutputAttrSchemaVersion;
            pc.LastAmmoVersion = inputVersions.AmmoVersion;
            pc.LastSandstorm = sandstormActive == true;
            noOpUnchanged = true;
            return true;
        }

        // 阶段 IV：发生实际变动 → 精准靶向清理并按层选择性重算/回放
        Dictionary<CardInstance, bool>? wasFlying = null;
        if (trackFlying)
        {
            wasFlying = scratch.WasFlying;
            wasFlying.Clear();
            CaptureFlyingState(p1, wasFlying);
            if (p2 != null) CaptureFlyingState(p2, wasFlying);
        }

        if (perf != null) perf.TotalPasses++;

        void CommitTier0AndAcyclicPrefix(int acyclicCommitEnd)
        {
            if (!pc.CachedIndependentTags.IsEmpty)
                pc.CachedIndependentTags.CommitTagsOnly();
            if (!pc.StaticFixedStaging.IsEmpty)
                pc.StaticFixedStaging.CommitAttrs();
            for (int i = 0; i < pc.DynamicTier0Slots.Length; i++)
            {
                if (!pc.DynamicTier0Slots[i].Output.IsEmpty)
                    pc.DynamicTier0Slots[i].Output.CommitAttrs();
            }
            for (int i = 0; i < acyclicCommitEnd; i++)
            {
                if (!pc.OneHopSlots[i].Output.IsEmpty)
                    pc.OneHopSlots[i].Output.CommitAttrs();
            }
        }

        int initialAcyclicCommitEnd;
        int reevalStartLayer;
        if (anyTier0Changed)
        {
            initialAcyclicCommitEnd = 0;
            reevalStartLayer = 0;
        }
        else if (firstChangedAcyclicLayer >= 0)
        {
            initialAcyclicCommitEnd = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds[firstChangedAcyclicLayer] : pc.OneHopSlots.Length;
            reevalStartLayer = firstChangedAcyclicLayer + 1;
        }
        else
        {
            initialAcyclicCommitEnd = pc.OneHopSlots.Length;
            reevalStartLayer = acyclicLayerCount;
        }

        pc.ClearLastAffectedAuraModifiers();
        CommitTier0AndAcyclicPrefix(initialAcyclicCommitEnd);

        // 对首次变化层之后的每个无环拓扑层：仅重算外部输入变动或依赖已变更写集的槽位，随后提交本层再进入下一层
        if (reevalStartLayer < acyclicLayerCount)
        {
            curSide = -1;
            int layerStart = reevalStartLayer == 0 ? 0 : pc.OneHopLayerEnds[reevalStartLayer - 1];
            for (int li = reevalStartLayer; li < acyclicLayerCount; li++)
            {
                int layerEnd = pc.OneHopLayerEnds.Count > 0 ? pc.OneHopLayerEnds[li] : pc.OneHopAuras.Count;
                for (int i = layerStart; i < layerEnd; i++)
                {
                    var entry = pc.OneHopAuras[i];
                    var slot = pc.OneHopSlots[i];
                    bool dirty = IsSlotExternallyDirty(slot, entry.SourceCard, changedPlayer, changedGlobalCard, changedStatusMask, ammoChanged, sandstormChanged, outputSchemaChanged)
                        || IsAuraDependentOnWrites(entry.SourceCard, entry.Meta, changedWriteGlobalCardAttrs, changedWriteSelfCardAttrs, changedWriteSelfAttrNames, changedWritePlayerAttrs, emptyTagSet, wroteAnyTag: false, changedWroteFlying, changedWroteAmmoMax);
                    if (dirty)
                    {
                        if (EvaluateSingleAuraIntoSlot(entry, slot, p1, p2, scope, day, hour, repo, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, ownerMap, trackFlying, wantSnapshots, ref curSide, scratch, perf))
                        {
                            anyTier1Changed = true;
                            RecordSingleEntryWritesIntoSets(entry, changedWriteGlobalCardAttrs, changedWriteSelfCardAttrs, changedWriteSelfAttrNames, changedWritePlayerAttrs, ref changedWroteFlying, ref changedWroteAmmoMax);
                        }
                    }
                }
                for (int i = layerStart; i < layerEnd; i++)
                {
                    if (!pc.OneHopSlots[i].Output.IsEmpty)
                        pc.OneHopSlots[i].Output.CommitAttrs();
                }
                layerStart = layerEnd;
            }
        }

        scratch.AuraCtx.SelfCard = null;
        scratch.AuraCtx.TriggerSourceCard = null;
        scratch.AuraCtx.TriggerTargetCard = null;

        // 判断 Tier 2 是否受本轮变动影响；若未受影响则直接零求值回放 LastTier2Staging
        bool needTier2Reeval = tier2ExtDirty;
        if (!needTier2Reeval && pc.CyclicAuras.Count > 0 && (anyTier0Changed || anyTier1Changed))
        {
            for (int i = 0; i < pc.CyclicAuras.Count; i++)
            {
                var ce = pc.CyclicAuras[i];
                if (IsAuraDependentOnWrites(ce.SourceCard, ce.Meta, changedWriteGlobalCardAttrs, changedWriteSelfCardAttrs, changedWriteSelfAttrNames, changedWritePlayerAttrs, emptyTagSet, wroteAnyTag: false, changedWroteFlying, changedWroteAmmoMax))
                {
                    needTier2Reeval = true;
                    break;
                }
            }
        }

        if (pc.CyclicAuras.Count > 0)
        {
            if (!needTier2Reeval)
            {
                if (!pc.LastTier2Staging.IsEmpty)
                    pc.LastTier2Staging.Commit();
            }
            else
            {
                // #6416 根治：与冷启动路径同步将无环收敛上限提升至 8，避免合法长链被误判成环回退。
                const int MaxAuraPasses = 8;
                var prevDep = scratch.StagingA;
                var nextDep = scratch.StagingB;
                var depFly = trackFlying ? scratch.FlyingGranters : null;
                prevDep.Clear();
                nextDep.Clear();
                prevDep.TrackSnapshots = wantSnapshots;
                depFly?.Clear();

                EvaluateAuraBatch(pc.CyclicAuras, p1, p2, scope, day, hour, repo, selectionCards: null, currentEncounterId: null, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters: null, ownerMap, depFly, prevDep, scratch, perf);
                AuraStagingBuffer finalDep = prevDep;
                bool converged = prevDep.IsEmpty;
                if (!converged)
                {
                    prevDep.Commit();
                    for (int pass = 2; pass <= MaxAuraPasses; pass++)
                    {
                        if (perf != null) perf.TotalPasses++;
                        nextDep.Clear();
                        nextDep.TrackSnapshots = wantSnapshots;
                        depFly?.Clear();
                        EvaluateAuraBatch(pc.CyclicAuras, p1, p2, scope, day, hour, repo, selectionCards: null, currentEncounterId: null, timeMs, sandstormActive, effectiveRng, effectiveAuraSeed, effectiveLockState, visitedEncounters: null, ownerMap, depFly, nextDep, scratch, perf);
                        if (nextDep.EqualsBuffer(prevDep))
                        {
                            converged = true;
                            break;
                        }
                        // #6416 根治：LastAffectedCards 仍是上一帧的旧目标集，重提 Tier 0+1 前必须连同本帧已提交的 Tier 0+1 目标一并清空，
                        // 彻底杜绝本帧新命中的 Heated/Oven/灼烧目标被双倍叠乘。
                        pc.ClearLastAffectedAuraModifiers();
                        if (!pc.CachedIndependentTags.IsEmpty)
                            pc.CachedIndependentTags.ClearTargets();
                        if (!pc.StaticFixedStaging.IsEmpty)
                            pc.StaticFixedStaging.ClearTargets();
                        for (int ci = 0; ci < pc.DynamicTier0Slots.Length; ci++)
                        {
                            if (!pc.DynamicTier0Slots[ci].Output.IsEmpty)
                                pc.DynamicTier0Slots[ci].Output.ClearTargets();
                        }
                        for (int ci = 0; ci < pc.OneHopSlots.Length; ci++)
                        {
                            if (!pc.OneHopSlots[ci].Output.IsEmpty)
                                pc.OneHopSlots[ci].Output.ClearTargets();
                        }
                        prevDep.ClearTargets();
                        CommitTier0AndAcyclicPrefix(pc.OneHopSlots.Length);
                        nextDep.Commit();
                        finalDep = nextDep;
                        (prevDep, nextDep) = (nextDep, prevDep);
                    }
                }

                if (!converged)
                {
                    // 新形成真实反馈环：回退至完整冷启动成环流程
                    pc.HasFullIncrementalBaseline = false;
                    pc.HasRecordedAffectedTargets = false;
                    return false;
                }

                pc.LastTier2Staging.Clear();
                pc.LastTier2FlyingGranters.Clear();
                pc.LastTier2Snapshots.Clear();
                if (!finalDep.IsEmpty)
                {
                    pc.LastTier2Staging.TrackSnapshots = wantSnapshots;
                    pc.LastTier2Staging.CopyFrom(finalDep);
                    if (wantSnapshots)
                        pc.LastTier2Staging.ExportSnapshots(pc.LastTier2Snapshots);
                }
                if (depFly != null && depFly.Count > 0)
                {
                    foreach (var (tgt, src) in depFly)
                        pc.LastTier2FlyingGranters.Add((tgt, src));
                }
                pc.RefreshTier2WatchedSources();
            }
        }

        // 刷新靶向清理集合与提交后基线指纹
        pc.BeginRecordAffectedTargets();
        pc.RecordAffectedFromBuffer(pc.CachedIndependentTags);
        pc.RecordAffectedFromBuffer(pc.StaticFixedStaging);
        for (int i = 0; i < pc.DynamicTier0Slots.Length; i++)
            pc.RecordAffectedFromBuffer(pc.DynamicTier0Slots[i].Output);
        for (int i = 0; i < pc.OneHopSlots.Length; i++)
            pc.RecordAffectedFromBuffer(pc.OneHopSlots[i].Output);
        pc.RecordAffectedFromBuffer(pc.LastTier2Staging);
        pc.EndRecordAffectedTargets();

        CapturePostCommitBaselineFingerprints(pc, inputVersions, p1, p2, sandstormActive, wantSnapshots);

        if (wantSnapshots)
        {
            snapshotSink ??= new List<AuraEffectTargetsSnapshot>(64);
            if (pc.StaticSnapshots.Count > 0)
                snapshotSink.AddRange(pc.StaticSnapshots);
            for (int i = 0; i < pc.DynamicTier0Slots.Length; i++)
            {
                var snaps = pc.DynamicTier0Slots[i].CachedSnapshots;
                if (snaps.Count > 0) snapshotSink.AddRange(snaps);
            }
            for (int i = 0; i < pc.OneHopSlots.Length; i++)
            {
                var snaps = pc.OneHopSlots[i].CachedSnapshots;
                if (snaps.Count > 0) snapshotSink.AddRange(snaps);
            }
            if (pc.LastTier2Snapshots.Count > 0)
                snapshotSink.AddRange(pc.LastTier2Snapshots);
        }

        if (trackFlying && wasFlying != null)
        {
            var mergedFly = scratch.FlyingGranters;
            mergedFly.Clear();
            for (int i = 0; i < pc.LastTier2FlyingGranters.Count; i++)
                mergedFly.TryAdd(pc.LastTier2FlyingGranters[i].Target, pc.LastTier2FlyingGranters[i].Source);
            for (int i = 0; i < pc.OneHopSlots.Length; i++)
            {
                var fg = pc.OneHopSlots[i].FlyingGranters;
                for (int fi = 0; fi < fg.Count; fi++)
                    mergedFly.TryAdd(fg[fi].Target, fg[fi].Source);
            }
            for (int i = 0; i < pc.DynamicTier0Slots.Length; i++)
            {
                var fg = pc.DynamicTier0Slots[i].FlyingGranters;
                for (int fi = 0; fi < fg.Count; fi++)
                    mergedFly.TryAdd(fg[fi].Target, fg[fi].Source);
            }
            var trList = new List<AuraFlyingTransition>();
            CollectFlyingTransitions(p1, wasFlying, mergedFly, trList);
            if (p2 != null) CollectFlyingTransitions(p2, wasFlying, mergedFly, trList);
            transitions = trList.Count == 0 ? EmptyFlyingTransitions : trList;
        }
        return true;
    }

    private static bool IsAuraDependentOnWrites(
        CardInstance sourceCard,
        AuraCompiledMeta meta,
        HashSet<string> writtenGlobalCardAttrs,
        HashSet<(CardInstance Card, string Attr)> writtenSelfCardAttrs,
        HashSet<string> writtenSelfAttrNames,
        HashSet<string> writtenPlayerAttrs,
        HashSet<string> writtenTagNames,
        bool wroteAnyTag,
        bool wroteFlying,
        bool wroteAmmoMax)
    {
        if (meta.ReadsUnknown || meta.ReadsTimeOrRandom)
            return true;
        if (wroteFlying && meta.ReadsCardStatus)
            return true;
        if (wroteAmmoMax && meta.ReadsCardAmmo)
            return true;

        if (meta.ReadsCardTags)
        {
            if (wroteAnyTag || (meta.ReadsAnyTag && writtenTagNames.Count > 0))
                return true;
            if (writtenTagNames.Count > 0 && meta.ReadTagNames.Length > 0)
            {
                var rTags = meta.ReadTagNames;
                for (int i = 0; i < rTags.Length; i++)
                {
                    if (writtenTagNames.Contains(rTags[i]))
                        return true;
                }
            }
        }

        var pReads = meta.ReadPlayerAttrs;
        if (pReads.Length > 0 && writtenPlayerAttrs.Count > 0)
        {
            for (int i = 0; i < pReads.Length; i++)
            {
                if (writtenPlayerAttrs.Contains(pReads[i]))
                    return true;
            }
        }

        var gReads = meta.ReadGlobalCardAttrs;
        if (gReads.Length > 0)
        {
            if (writtenGlobalCardAttrs.Count > 0)
            {
                for (int i = 0; i < gReads.Length; i++)
                {
                    if (writtenGlobalCardAttrs.Contains(gReads[i]))
                        return true;
                }
            }
            if (writtenSelfAttrNames.Count > 0)
            {
                for (int i = 0; i < gReads.Length; i++)
                {
                    if (writtenSelfAttrNames.Contains(gReads[i]))
                        return true;
                }
            }
        }

        var sReads = meta.ReadSelfOnlyCardAttrs;
        if (sReads.Length > 0)
        {
            for (int i = 0; i < sReads.Length; i++)
            {
                string attr = sReads[i];
                if (writtenGlobalCardAttrs.Contains(attr) || writtenSelfCardAttrs.Contains((sourceCard, attr)))
                    return true;
            }
        }

        return false;
    }

    private static void EvaluateAuraBatch(
        List<ActiveAuraEntry> batch,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? flyingGranters,
        AuraStagingBuffer staging,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
        => EvaluateAuraBatchSlice(batch, 0, batch.Count, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, flyingGranters, staging, scratch, perf);

    private static void EvaluateAuraBatchSlice(
        List<ActiveAuraEntry> batch,
        int startIndex,
        int endExclusive,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? flyingGranters,
        AuraStagingBuffer staging,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        if (startIndex >= endExclusive || batch.Count == 0) return;

        var ctx = scratch.AuraCtx;
        int curSide = -1;

        for (int i = startIndex; i < endExclusive; i++)
        {
            var entry = batch[i];
            int wantSide = entry.IsP1 ? 0 : 1;
            if (wantSide != curSide)
            {
                curSide = wantSide;
                var owner = entry.IsP1 ? p1 : p2!;
                var opp = entry.IsP1 ? p2 : p1;
                ctx.ResetForAuraPass(
                    repo!,
                    scope,
                    owner,
                    opp,
                    effectiveRng,
                    p1.PlayerId,
                    day,
                    hour,
                    timeMs,
                    currentEncounterId,
                    visitedEncounters,
                    selectionCards,
                    sandstormActive);
                ctx.CardOwnerMap = ownerMap;
            }

            if (perf != null) perf.AppliedAurasEvaluated++;

            var card = entry.SourceCard;
            var aura = entry.Aura;
            ctx.SelfCard = card;
            ctx.TriggerSourceCard = card;
            ctx.TriggerTargetCard = null;
            if (aura.Prerequisites != null && aura.Prerequisites.Count > 0
                && !ValueAndConditionEvaluator.EvaluatePrerequisites(aura.Prerequisites, ctx))
            {
                continue;
            }

            var action = aura.Action;
            if (action == null) continue;

            ApplyAuraAction(action, card, aura, entry.Meta, entry.IsEnchAura, ctx, auraRandomSeed, randomLockState, flyingGranters, staging, scratch);
        }

        ctx.SelfCard = null;
        ctx.TriggerSourceCard = null;
        ctx.TriggerTargetCard = null;
    }

    private const int MaxTagConvergencePasses = 16;

    /// <summary>
    /// 确定性标签光环不动点收敛中枢（B123 Fixed-Point Convergence）：
    /// 在当前已提交的属性盘面快照上，以集合等价为判据迭代求值全部纯可见标签光环
    /// （覆盖 Cargo Shorts ↔ Beast of Burden、Hunter's Sled ↔ Hunter's Pack、Equipment Van、Cauldron、
    /// Best Friend ↔ Buddy System、Seafaring → Friend of the Sea 等全库跨区互拷与多跳链），
    /// 直到连续两轮目标标签集合完全零变化或触达确定性安全上限 <see cref="MaxTagConvergencePasses"/>。
    /// 每次收敛均严格从当前盘面移除上一轮光环标签后重算，彻底守住“卖出词条源后立即移除、绝不脏残留”红线。
    /// </summary>
    private static AuraStagingBuffer ConvergeTagAurasToFixedPoint(
        List<ActiveAuraEntry> tagAuras,
        bool anyTagAuraReadsTags,
        AuraStagingBuffer? previousCommittedTags,
        AuraStagingBuffer workA,
        AuraStagingBuffer workB,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        bool trackSnapshots,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        previousCommittedTags?.ClearTagTargetsOnly();
        workA.Clear();
        workB.Clear();

        if (tagAuras.Count == 0)
            return workA;

        var prev = workA;
        var cur = workB;

        // Pass 1：从干净的当前基础/持久/附魔/限时标签出发
        prev.TrackSnapshots = trackSnapshots;
        EvaluateAuraBatch(
            tagAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
            effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap,
            flyingGranters: null, prev, scratch, perf);

        if (prev.CardTags.Count == 0 && prev.CardRemovedTags.Count == 0)
            return prev;

        prev.CommitTagsOnly();
        if (!anyTagAuraReadsTags)
            return prev;

        // Pass 2..MaxTagConvergencePasses：直到集合完全稳定（不动点）为止
        for (int pass = 2; pass <= MaxTagConvergencePasses; pass++)
        {
            cur.Clear();
            cur.TrackSnapshots = trackSnapshots;
            EvaluateAuraBatch(
                tagAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
                effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap,
                flyingGranters: null, cur, scratch, perf);

            if (cur.TagSetsEqual(prev))
                return prev;

            prev.ClearTagTargetsOnly();
            cur.CommitTagsOnly();
            (prev, cur) = (cur, prev);
        }

        return prev;
    }

    private static void EvaluateTier0AndTier1Fixed(
        List<ActiveAuraEntry> independentAuras,
        List<ActiveAuraEntry> oneHopAuras,
        List<int> oneHopLayerEnds,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? fixedFlyingGranters,
        Dictionary<CardInstance, CardInstance>? tier1FlyingGranters,
        AuraStagingBuffer fixedStaging,
        AuraStagingBuffer prevTier1,
        AuraStagingBuffer nextTier1,
        bool trackSnapshots,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        if (perf != null) perf.TotalPasses++;
        EvaluateAuraBatch(independentAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, fixedFlyingGranters, fixedStaging, scratch, perf);
        if (!fixedStaging.IsEmpty)
            fixedStaging.CommitAttrs();

        if (oneHopAuras.Count > 0)
        {
            int acyclicLayerCount = oneHopLayerEnds.Count > 0 ? oneHopLayerEnds.Count : 1;
            int layerStart = 0;
            for (int li = 0; li < acyclicLayerCount; li++)
            {
                int layerEnd = oneHopLayerEnds.Count > 0 ? oneHopLayerEnds[li] : oneHopAuras.Count;
                prevTier1.Clear();
                prevTier1.TrackSnapshots = trackSnapshots;
                tier1FlyingGranters?.Clear();
                EvaluateAuraBatchSlice(oneHopAuras, layerStart, layerEnd, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, tier1FlyingGranters, prevTier1, scratch, perf);
                if (!prevTier1.IsEmpty)
                {
                    prevTier1.CommitAttrs();
                    fixedStaging.AppendFrom(prevTier1);
                    if (fixedFlyingGranters != null && tier1FlyingGranters != null && tier1FlyingGranters.Count > 0)
                    {
                        foreach (var (tgt, src) in tier1FlyingGranters)
                            fixedFlyingGranters[tgt] = src;
                        tier1FlyingGranters.Clear();
                    }
                }
                layerStart = layerEnd;
            }
        }
    }

    private static ulong MixFnv64(ulong hash, ulong data)
    {
        unchecked
        {
            hash ^= data;
            hash *= 1099511628211UL;
            return hash;
        }
    }

    private static ulong MixFnvString(ulong hash, string? s)
    {
        if (string.IsNullOrEmpty(s))
            return MixFnv64(hash, 0x9E3779B97F4A7C15UL);
        unchecked
        {
            for (int i = 0; i < s.Length; i++)
            {
                hash ^= s[i];
                hash *= 1099511628211UL;
            }
            return MixFnv64(hash, (ulong)s.Length);
        }
    }

    /// <summary>
    /// 计算 Tier 2 成环光环子图的依赖边拓扑签名：
    /// 纳入源卡身份/附魔/品质/状态/宽度/区域、前置条件与实际邻接/环内读写边，不绑定绝对槽位，
    /// 既支持整组卡平移与环外无关操作不断环，又能对拆环/移位断邻/摧毁/变形/换附魔立刻失配清零。
    /// </summary>
    private static ulong ComputeCyclicTopologyHash(
        List<ActiveAuraEntry> cyclicAuras,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        ThreadScratch scratch)
    {
        var cyclicSourceSet = scratch.ExternalDedupSet;
        cyclicSourceSet.Clear();
        for (int i = 0; i < cyclicAuras.Count; i++)
            cyclicSourceSet.Add(cyclicAuras[i].SourceCard);

        var ctx = scratch.AuraCtx;
        int curSide = -1;
        ulong combined = 14695981039346656037UL;
        combined = MixFnv64(combined, (ulong)cyclicAuras.Count);

        // 对每条光环算顺序无关的条目哈希并用对称异或+加和混合，保证整组平移或对称卡交换不误清零
        ulong xorAcc = 0;
        ulong sumAcc = 0;

        for (int i = 0; i < cyclicAuras.Count; i++)
        {
            var entry = cyclicAuras[i];
            int wantSide = entry.IsP1 ? 0 : 1;
            if (wantSide != curSide)
            {
                curSide = wantSide;
                var owner = entry.IsP1 ? p1 : p2!;
                var opp = entry.IsP1 ? p2 : p1;
                ctx.ResetForAuraPass(
                    repo!, scope, owner, opp, effectiveRng, p1.PlayerId,
                    day, hour, timeMs, currentEncounterId, visitedEncounters, selectionCards, sandstormActive);
                ctx.CardOwnerMap = ownerMap;
            }

            var card = entry.SourceCard;
            var aura = entry.Aura;
            ctx.SelfCard = card;
            ctx.TriggerSourceCard = card;
            ctx.TriggerTargetCard = null;

            ulong eh = 14695981039346656037UL;
            eh = MixFnvString(eh, card.InstanceId);
            eh = MixFnvString(eh, card.Template.Id);
            eh = MixFnv64(eh, (ulong)(int)card.Tier);
            eh = MixFnvString(eh, card.Enchantment);
            if (card.ExtraEnchantments.Count > 0)
            {
                eh = MixFnv64(eh, 0x5E4C0000UL ^ (ulong)card.ExtraEnchantments.Count);
                for (int ei = 0; ei < card.ExtraEnchantments.Count; ei++)
                    eh = MixFnvString(eh, card.ExtraEnchantments[ei]);
            }
            eh = MixFnv64(eh, card.IsDestroyed ? 1UL : 0UL);
            eh = MixFnv64(eh, card.IsDisabled ? 1UL : 0UL);
            eh = MixFnv64(eh, (ulong)(int)card.EffectiveSize);
            eh = MixFnv64(eh, ownerMap.TryGetValue(card, out var loc) ? (ulong)loc.Section : 255UL);
            if (card.AuraTags.Count > 0)
            {
                ulong tagXor = 0;
                ulong tagSum = 0;
                foreach (var at in card.AuraTags)
                {
                    ulong th = MixFnvString(14695981039346656037UL, at.ToUpperInvariant());
                    tagXor ^= th;
                    unchecked { tagSum += th; }
                }
                eh = MixFnv64(eh, (ulong)card.AuraTags.Count);
                eh = MixFnv64(eh, tagXor);
                eh = MixFnv64(eh, tagSum);
            }
            if (card.AuraRemovedTags.Count > 0)
            {
                ulong rXor = 0;
                ulong rSum = 0;
                foreach (var rt in card.AuraRemovedTags)
                {
                    ulong th = MixFnvString(14695981039346656037UL, rt.ToUpperInvariant());
                    rXor ^= th;
                    unchecked { rSum += th; }
                }
                eh = MixFnv64(eh, 0x7A90UL ^ (ulong)card.AuraRemovedTags.Count);
                eh = MixFnv64(eh, rXor);
                eh = MixFnv64(eh, rSum);
            }
            eh = MixFnvString(eh, aura.Id);
            eh = MixFnv64(eh, entry.IsP1 ? 1UL : 2UL);

            bool prereqOk = aura.Prerequisites == null || aura.Prerequisites.Count == 0
                || ValueAndConditionEvaluator.EvaluatePrerequisites(aura.Prerequisites, ctx);
            eh = MixFnv64(eh, prereqOk ? 11UL : 22UL);

            var action = aura.Action;
            if (prereqOk && action != null)
            {
                // 混入写目标中的环内边（或邻接边）
                if (action.Target != null && !string.Equals(action.Target.Type, "TTargetCardSelf", StringComparison.Ordinal))
                {
                    if (entry.Meta.ActionKind == AuraActionKind.PlayerModifyAttribute)
                    {
                        var tp = scratch.TargetPlayers;
                        TargetResolver.ResolvePlayersInto(action.Target, ctx, tp);
                        var ids = scratch.TempIdList;
                        ids.Clear();
                        for (int k = 0; k < tp.Count; k++) ids.Add(tp[k].PlayerId);
                        tp.Clear();
                        ids.Sort(StringComparer.Ordinal);
                        eh = MixFnv64(eh, 0x1101UL);
                        for (int k = 0; k < ids.Count; k++) eh = MixFnvString(eh, ids[k]);
                        ids.Clear();
                    }
                    else
                    {
                        bool positional = string.Equals(action.Target.Type, "TTargetCardPositional", StringComparison.Ordinal);
                        var tc = scratch.TargetCards;
                        TargetResolver.ResolveCardsInto(action.Target, ctx, tc);
                        var ids = scratch.TempIdList;
                        ids.Clear();
                        for (int k = 0; k < tc.Count; k++)
                        {
                            if (positional || cyclicSourceSet.Contains(tc[k]))
                                ids.Add(tc[k].InstanceId);
                        }
                        tc.Clear();
                        ids.Sort(StringComparer.Ordinal);
                        eh = MixFnv64(eh, 0x1102UL);
                        for (int k = 0; k < ids.Count; k++) eh = MixFnvString(eh, ids[k]);
                        ids.Clear();
                    }
                }

                // 混入 Value 树中各卡牌读节点的实际邻接/环内读边
                eh = MixValueNodeReadEdges(entry.Meta.ValNode, cyclicSourceSet, ctx, scratch, eh, depth: 0);
            }

            xorAcc ^= eh;
            unchecked { sumAcc += eh; }
        }

        ctx.SelfCard = null;
        ctx.TriggerSourceCard = null;
        ctx.TriggerTargetCard = null;
        cyclicSourceSet.Clear();

        combined = MixFnv64(combined, xorAcc);
        combined = MixFnv64(combined, sumAcc);
        return combined;
    }

    private static ulong MixValueNodeReadEdges(
        RuleNode? node,
        HashSet<CardInstance> cyclicSourceSet,
        RuleExecutionContext ctx,
        ThreadScratch scratch,
        ulong hash,
        int depth)
    {
        if (node == null || depth > 8) return hash;
        if (node.Target != null && !string.Equals(node.Target.Type, "TTargetCardSelf", StringComparison.Ordinal)
            && node.Type is "TReferenceValueCardAttribute" or "TReferenceValueCardAttributeUnscaled" or "TReferenceValueCardAttributeAggregate")
        {
            bool positional = string.Equals(node.Target.Type, "TTargetCardPositional", StringComparison.Ordinal);
            var tc = scratch.TargetCards;
            TargetResolver.ResolveCardsInto(node.Target, ctx, tc);
            var ids = scratch.TempIdList;
            ids.Clear();
            for (int k = 0; k < tc.Count; k++)
            {
                if (positional || cyclicSourceSet.Contains(tc[k]))
                    ids.Add(tc[k].InstanceId);
            }
            tc.Clear();
            ids.Sort(StringComparer.Ordinal);
            hash = MixFnv64(hash, 0x2201UL);
            for (int k = 0; k < ids.Count; k++) hash = MixFnvString(hash, ids[k]);
            ids.Clear();
        }
        if (node.Modifier?.Value != null)
            hash = MixValueNodeReadEdges(node.Modifier.Value, cyclicSourceSet, ctx, scratch, hash, depth + 1);
        return hash;
    }

    /// <summary>计算环内光环源卡及玩家在 Tier 0+1 基准下的非成环属性指纹，用于停机态感知外部属性变化。</summary>
    private static ulong ComputeCyclicNonCyclicInputHash(
        List<ActiveAuraEntry> cyclicAuras,
        PlayerState p1,
        PlayerState? p2,
        ThreadScratch scratch)
    {
        var seenCards = scratch.ExternalDedupSet;
        seenCards.Clear();
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < cyclicAuras.Count; i++)
        {
            var c = cyclicAuras[i].SourceCard;
            if (!seenCards.Add(c)) continue;
            // 仅混入非环真实有效属性值（严禁混入自增 AttributeVersion，否则 ClearSide 会必然击穿停机短路）
            hash = MixFnvString(hash, c.InstanceId);
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("DamageAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("ShieldApplyAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("BurnApplyAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("PoisonApplyAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("HealAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("RegenApplyAmount"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("CritChance"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("SellPrice"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("Custom_0"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("Custom_1"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("Custom_2"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("CooldownMax"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(c.GetAttribute("Ammo"), 4)));
        }
        seenCards.Clear();

        hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p1.GetAttribute("HealthMax"), 4)));
        hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p1.GetAttribute("HealthRegen"), 4)));
        if (p2 != null)
        {
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p2.GetAttribute("HealthMax"), 4)));
            hash = MixFnv64(hash, (ulong)BitConverter.DoubleToInt64Bits(Math.Round(p2.GetAttribute("HealthRegen"), 4)));
        }
        return hash;
    }

    private static int SplitCyclicAurasAndComputeSubBeats(List<ActiveAuraEntry> cyclicAuras, ThreadScratch scratch)
    {
        var cross = scratch.CyclicCrossAuras;
        var self = scratch.CyclicSelfAuras;
        var attrSet = scratch.TempAttrSet;
        cross.Clear();
        self.Clear();
        attrSet.Clear();

        for (int i = 0; i < cyclicAuras.Count; i++)
        {
            var e = cyclicAuras[i];
            if (e.Meta.IsPureSelfCardConversion)
            {
                self.Add(e);
            }
            else
            {
                cross.Add(e);
                if (!string.IsNullOrEmpty(e.Meta.WritesCardAttr))
                    attrSet.Add(e.Meta.WritesCardAttr);
                if (!string.IsNullOrEmpty(e.Meta.WritesPlayerAttr))
                    attrSet.Add("Player:" + e.Meta.WritesPlayerAttr);
            }
        }

        int beats = (cross.Count == 0 || self.Count == 0) ? 1 : Math.Clamp(attrSet.Count, 1, 3);
        attrSet.Clear();
        return beats;
    }

    private static void ApplyCyclicDeltaSnapshot(CyclicAuraState state, Dictionary<CardInstance, CardInstance>? depFlyingGranters)
    {
        for (int i = 0; i < state.PrevCardDeltas.Count; i++)
        {
            var d = state.PrevCardDeltas[i];
            if (Math.Abs(d.NetAdd) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, d.NetAdd >= 0 ? "Add" : "Subtract", Math.Abs(d.NetAdd));
            if (Math.Abs(d.NetAddMult) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, "AdditiveMultiply", d.NetAddMult);
            if (Math.Abs(d.NetMult - 1.0) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, "Multiply", d.NetMult);
        }
        for (int i = 0; i < state.PrevEnchCardDeltas.Count; i++)
        {
            var d = state.PrevEnchCardDeltas[i];
            if (Math.Abs(d.NetAdd) > 1e-9)
                d.Target.ApplyEnchantmentAuraAttribute(d.Attr, d.NetAdd >= 0 ? "Add" : "Subtract", Math.Abs(d.NetAdd), d.EnchOwner);
            if (Math.Abs(d.NetAddMult) > 1e-9)
                d.Target.ApplyEnchantmentAuraAttribute(d.Attr, "AdditiveMultiply", d.NetAddMult, d.EnchOwner);
            if (Math.Abs(d.NetMult - 1.0) > 1e-9)
                d.Target.ApplyEnchantmentAuraAttribute(d.Attr, "Multiply", d.NetMult, d.EnchOwner);
        }
        for (int i = 0; i < state.PrevPlayerDeltas.Count; i++)
        {
            var d = state.PrevPlayerDeltas[i];
            if (Math.Abs(d.NetAdd) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, d.NetAdd >= 0 ? "Add" : "Subtract", Math.Abs(d.NetAdd));
            if (Math.Abs(d.NetAddMult) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, "AdditiveMultiply", d.NetAddMult);
            if (Math.Abs(d.NetMult - 1.0) > 1e-9)
                d.Target.ApplyAuraAttribute(d.Attr, "Multiply", d.NetMult);
        }
        for (int i = 0; i < state.PrevCardTags.Count; i++)
            state.PrevCardTags[i].Target.ApplyAuraAddTag(state.PrevCardTags[i].Tag);
        for (int i = 0; i < state.PrevCardRemovedTags.Count; i++)
            state.PrevCardRemovedTags[i].Target.ApplyAuraRemoveTag(state.PrevCardRemovedTags[i].Tag);
        if (depFlyingGranters != null)
        {
            for (int i = 0; i < state.PrevFlyingGranters.Count; i++)
                depFlyingGranters[state.PrevFlyingGranters[i].Target] = state.PrevFlyingGranters[i].Source;
        }
    }

    private static void CaptureNonCyclicBaselinesForStaging(
        AuraStagingBuffer buf1,
        AuraStagingBuffer buf2,
        ThreadScratch scratch)
    {
        var cardBase = scratch.CyclicCardBaselines;
        var enchBase = scratch.CyclicEnchBaselines;
        var playerBase = scratch.CyclicPlayerBaselines;
        cardBase.Clear();
        enchBase.Clear();
        playerBase.Clear();

        void CaptureOne(AuraStagingBuffer buf)
        {
            for (int i = 0; i < buf.CardAttrs.Count; i++)
            {
                var (t, attr, _, _) = buf.CardAttrs[i];
                var key = (t, attr);
                if (!cardBase.ContainsKey(key))
                {
                    cardBase[key] = (
                        t.GetAttribute(attr),
                        t.AuraAdd.GetValueOrDefault(attr, 0.0),
                        t.AuraAdditiveMult.GetValueOrDefault(attr, 0.0),
                        t.AuraMult.GetValueOrDefault(attr, 1.0));
                }
            }
            for (int i = 0; i < buf.EnchCardAttrs.Count; i++)
            {
                var (t, attr, _, _, enchOwner) = buf.EnchCardAttrs[i];
                var key = (t, attr, enchOwner);
                if (!enchBase.ContainsKey(key))
                {
                    var (baseAdd, baseAddMult, baseMult) = t.GetEnchantmentAuraLayerValues(attr, enchOwner);
                    enchBase[key] = (
                        t.GetEnchantmentAttribute(attr, enchOwner),
                        baseAdd,
                        baseAddMult,
                        baseMult);
                }
            }
            for (int i = 0; i < buf.PlayerAttrs.Count; i++)
            {
                var (p, attr, _, _) = buf.PlayerAttrs[i];
                var key = (p, attr);
                if (!playerBase.ContainsKey(key))
                {
                    playerBase[key] = (
                        p.GetAttribute(attr),
                        p.AuraAdd.GetValueOrDefault(attr, 0.0),
                        p.AuraAdditiveMult.GetValueOrDefault(attr, 0.0),
                        p.GetAuraPureMult(attr));
                }
            }
        }

        CaptureOne(buf1);
        CaptureOne(buf2);
    }

    private static void ClampCommittedCyclicTargets(ThreadScratch scratch)
    {
        foreach (var ((card, attr), b) in scratch.CyclicCardBaselines)
            card.ClampAuraContributionToCap(attr, b.NonCyclicVal, CyclicAuraCap, isEnchantmentIsolated: false);
        foreach (var ((card, attr, enchOwner), b) in scratch.CyclicEnchBaselines)
            card.ClampAuraContributionToCap(attr, b.NonCyclicVal, CyclicAuraCap, isEnchantmentIsolated: true, enchantmentOwner: enchOwner);
        foreach (var ((player, attr), b) in scratch.CyclicPlayerBaselines)
            player.ClampAuraContributionToCap(attr, b.NonCyclicVal, CyclicAuraCap);
    }

    private static void ExecuteCyclicSymmetricBeat(
        List<ActiveAuraEntry> crossAuras,
        List<ActiveAuraEntry> selfAuras,
        AuraStagingBuffer fixedStaging,
        AuraStagingBuffer beatCross,
        AuraStagingBuffer beatSelf,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        IReadOnlyList<CardInstance>? externalAuraCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? depFlyingGranters,
        bool trackSnapshots,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        if (perf != null) perf.TotalPasses++;

        // 半拍 1：基于当前盘面同步评估全部跨卡成环光环
        beatCross.Clear();
        beatCross.TrackSnapshots = trackSnapshots;
        depFlyingGranters?.Clear();
        if (crossAuras.Count > 0)
        {
            EvaluateAuraBatch(crossAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, depFlyingGranters, beatCross, scratch, perf);
        }

        // 将跨卡最新写入叠加到 fixedStaging + 上一拍 selfAuras 上并做 999999 钳制，再基于更新后的盘面同步评估自转光环
        if (selfAuras.Count > 0)
        {
            ClearSide(p1);
            if (p2 != null) ClearSide(p2);
            ClearSelectionCards(selectionCards);
            ClearSelectionCards(externalAuraCards);
            fixedStaging.Commit();
            CaptureNonCyclicBaselinesForStaging(beatCross, beatSelf, scratch);
            AuraStagingBuffer.CommitSplit(beatCross, beatSelf);
            ClampCommittedCyclicTargets(scratch);

            beatSelf.Clear();
            beatSelf.TrackSnapshots = trackSnapshots;
            EvaluateAuraBatch(selfAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, depFlyingGranters, beatSelf, scratch, perf);
        }

        // 完整提交本拍（fixedStaging + beatCross + beatSelf），并对成环层写入统一执行 999999 精准封顶钳制
        ClearSide(p1);
        if (p2 != null) ClearSide(p2);
        ClearSelectionCards(selectionCards);
        ClearSelectionCards(externalAuraCards);
        fixedStaging.Commit();
        CaptureNonCyclicBaselinesForStaging(beatCross, beatSelf, scratch);
        AuraStagingBuffer.CommitSplit(beatCross, beatSelf);
        ClampCommittedCyclicTargets(scratch);
    }

    /// <summary>
    /// 将当前盘面（经 999999 钳制后）相较 fixedStaging 的净成环增量写入 CyclicAuraState，并返回是否相对上一轮发生了实际数值变化。
    /// </summary>
    private static bool SaveClampedCyclicStateAndCheckChanged(
        CyclicAuraState state,
        AuraStagingBuffer beatCross,
        AuraStagingBuffer beatSelf,
        Dictionary<CardInstance, CardInstance>? depFlyingGranters,
        bool trackSnapshots,
        ThreadScratch scratch,
        bool compareWithPrevious)
    {
        bool changed = !compareWithPrevious;

        var newCardDeltas = new List<CyclicAuraState.CardAttrDelta>(scratch.CyclicCardBaselines.Count);
        foreach (var ((card, attr), b) in scratch.CyclicCardBaselines)
        {
            double netAdd = card.AuraAdd.GetValueOrDefault(attr, 0.0) - b.BaseAdd;
            double netAddMult = card.AuraAdditiveMult.GetValueOrDefault(attr, 0.0) - b.BaseAddMult;
            double curMult = card.AuraMult.GetValueOrDefault(attr, 1.0);
            double netMult = Math.Abs(b.BaseMult) > 1e-9 ? curMult / b.BaseMult : curMult;
            if (Math.Abs(netAdd) > 1e-9 || Math.Abs(netAddMult) > 1e-9 || Math.Abs(netMult - 1.0) > 1e-9)
                newCardDeltas.Add(new CyclicAuraState.CardAttrDelta(card, attr, netAdd, netAddMult, netMult));
        }

        var newEnchDeltas = new List<CyclicAuraState.EnchCardAttrDelta>(scratch.CyclicEnchBaselines.Count);
        foreach (var ((card, attr, enchOwner), b) in scratch.CyclicEnchBaselines)
        {
            var (curAdd, curAddMult, curMult) = card.GetEnchantmentAuraLayerValues(attr, enchOwner);
            double netAdd = curAdd - b.BaseAdd;
            double netAddMult = curAddMult - b.BaseAddMult;
            double netMult = Math.Abs(b.BaseMult) > 1e-9 ? curMult / b.BaseMult : curMult;
            if (Math.Abs(netAdd) > 1e-9 || Math.Abs(netAddMult) > 1e-9 || Math.Abs(netMult - 1.0) > 1e-9)
                newEnchDeltas.Add(new CyclicAuraState.EnchCardAttrDelta(card, attr, enchOwner, netAdd, netAddMult, netMult));
        }

        var newPlayerDeltas = new List<CyclicAuraState.PlayerAttrDelta>(scratch.CyclicPlayerBaselines.Count);
        foreach (var ((player, attr), b) in scratch.CyclicPlayerBaselines)
        {
            double netAdd = player.AuraAdd.GetValueOrDefault(attr, 0.0) - b.BaseAdd;
            double netAddMult = player.AuraAdditiveMult.GetValueOrDefault(attr, 0.0) - b.BaseAddMult;
            double curPure = player.GetAuraPureMult(attr);
            double netMult = Math.Abs(b.BaseMult) > 1e-9 ? curPure / b.BaseMult : curPure;
            if (Math.Abs(netAdd) > 1e-9 || Math.Abs(netAddMult) > 1e-9 || Math.Abs(netMult - 1.0) > 1e-9)
                newPlayerDeltas.Add(new CyclicAuraState.PlayerAttrDelta(player, attr, netAdd, netAddMult, netMult));
        }

        if (compareWithPrevious)
        {
            changed = !CardDeltasEqual(state.PrevCardDeltas, newCardDeltas)
                || !EnchCardDeltasEqual(state.PrevEnchCardDeltas, newEnchDeltas)
                || !PlayerDeltasEqual(state.PrevPlayerDeltas, newPlayerDeltas);
        }

        state.ClearPrevPayload();
        state.PrevCardDeltas.AddRange(newCardDeltas);
        state.PrevEnchCardDeltas.AddRange(newEnchDeltas);
        state.PrevPlayerDeltas.AddRange(newPlayerDeltas);
        state.PrevCardTags.AddRange(beatCross.CardTags);
        state.PrevCardTags.AddRange(beatSelf.CardTags);
        state.PrevCardRemovedTags.AddRange(beatCross.CardRemovedTags);
        state.PrevCardRemovedTags.AddRange(beatSelf.CardRemovedTags);
        if (depFlyingGranters != null && depFlyingGranters.Count > 0)
        {
            foreach (var (tgt, src) in depFlyingGranters)
                state.PrevFlyingGranters.Add((tgt, src));
        }
        if (trackSnapshots)
        {
            beatCross.ExportSnapshots(state.PrevSnapshots);
            beatSelf.ExportSnapshots(state.PrevSnapshots);
        }
        return changed;
    }

    private static bool CardDeltasEqual(List<CyclicAuraState.CardAttrDelta> a, List<CyclicAuraState.CardAttrDelta> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            bool found = false;
            for (int j = 0; j < b.Count; j++)
            {
                var y = b[j];
                if (ReferenceEquals(x.Target, y.Target) && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase))
                {
                    if (Math.Abs(x.NetAdd - y.NetAdd) > 1e-6
                        || Math.Abs(x.NetAddMult - y.NetAddMult) > 1e-6
                        || Math.Abs(x.NetMult - y.NetMult) > 1e-6)
                        return false;
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }

    private static bool EnchCardDeltasEqual(List<CyclicAuraState.EnchCardAttrDelta> a, List<CyclicAuraState.EnchCardAttrDelta> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            bool found = false;
            for (int j = 0; j < b.Count; j++)
            {
                var y = b[j];
                if (ReferenceEquals(x.Target, y.Target)
                    && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.EnchOwner, y.EnchOwner, StringComparison.OrdinalIgnoreCase))
                {
                    if (Math.Abs(x.NetAdd - y.NetAdd) > 1e-6
                        || Math.Abs(x.NetAddMult - y.NetAddMult) > 1e-6
                        || Math.Abs(x.NetMult - y.NetMult) > 1e-6)
                        return false;
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }

    private static bool PlayerDeltasEqual(List<CyclicAuraState.PlayerAttrDelta> a, List<CyclicAuraState.PlayerAttrDelta> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            bool found = false;
            for (int j = 0; j < b.Count; j++)
            {
                var y = b[j];
                if (ReferenceEquals(x.Target, y.Target) && string.Equals(x.Attr, y.Attr, StringComparison.OrdinalIgnoreCase))
                {
                    if (Math.Abs(x.NetAdd - y.NetAdd) > 1e-6
                        || Math.Abs(x.NetAddMult - y.NetAddMult) > 1e-6
                        || Math.Abs(x.NetMult - y.NetMult) > 1e-6)
                        return false;
                    found = true;
                    break;
                }
            }
            if (!found) return false;
        }
        return true;
    }

    private static void InitializeActiveCyclicStateFromColdStart(
        CyclicAuraState state,
        List<ActiveAuraEntry> cyclicAuras,
        AuraStagingBuffer fixedStaging,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        IReadOnlyList<CardInstance>? externalAuraCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? depFlyingGranters,
        bool trackSnapshots,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        // 从干净的 Tier 0 + Tier 1 基准出发建立自洽对称冷启动首轮
        ClearSide(p1);
        if (p2 != null) ClearSide(p2);
        ClearSelectionCards(selectionCards);
        ClearSelectionCards(externalAuraCards);
        fixedStaging.Commit();

        ulong topoHash = ComputeCyclicTopologyHash(
            cyclicAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive,
            effectiveRng, visitedEncounters, ownerMap, scratch);
        ulong nonCyclicHash = ComputeCyclicNonCyclicInputHash(cyclicAuras, p1, p2, scratch);
        int subBeats = SplitCyclicAurasAndComputeSubBeats(cyclicAuras, scratch);

        var crossAuras = scratch.CyclicCrossAuras;
        var selfAuras = scratch.CyclicSelfAuras;
        var beatCross = scratch.BeatCrossStaging;
        var beatSelf = scratch.BeatSelfStaging;
        beatCross.Clear();
        beatSelf.Clear();
        beatSelf.TrackSnapshots = trackSnapshots;

        // 预热自转光环（使有基础属性源头的卡如护盾火爪先产出初始护盾，确保首拍结束即左右对称且面板完全自洽）
        if (selfAuras.Count > 0)
        {
            EvaluateAuraBatch(selfAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, depFlyingGranters, beatSelf, scratch, perf);
            CaptureNonCyclicBaselinesForStaging(beatCross, beatSelf, scratch);
            beatSelf.Commit();
            ClampCommittedCyclicTargets(scratch);
        }

        ExecuteCyclicSymmetricBeat(
            crossAuras, selfAuras, fixedStaging, beatCross, beatSelf,
            p1, p2, scope, day, hour, repo, selectionCards, externalAuraCards, currentEncounterId, timeMs, sandstormActive,
            effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap,
            depFlyingGranters, trackSnapshots, scratch, perf);

        SaveClampedCyclicStateAndCheckChanged(state, beatCross, beatSelf, depFlyingGranters, trackSnapshots, scratch, compareWithPrevious: false);

        state.TopologyHash = topoHash;
        state.LastNonCyclicInputHash = nonCyclicHash;
        state.SubBeatsPerStep = subBeats;
        state.HasActiveCycle = true;
        state.IsActivelyGrowing = true;
        state.LastSteppedTimeMs = timeMs;
        state.StepCount = 1;
    }

    private static void StepCyclicAurasOneRound(
        CyclicAuraState state,
        List<ActiveAuraEntry> cyclicAuras,
        AuraStagingBuffer fixedStaging,
        PlayerState p1,
        PlayerState? p2,
        RuleScope scope,
        int day,
        int hour,
        GameDataRepository? repo,
        IReadOnlyList<CardInstance>? selectionCards,
        IReadOnlyList<CardInstance>? externalAuraCards,
        string? currentEncounterId,
        int timeMs,
        bool? sandstormActive,
        Random effectiveRng,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        IReadOnlyCollection<string>? visitedEncounters,
        Dictionary<CardInstance, RuleExecutionContext.CardOwnerLocation> ownerMap,
        Dictionary<CardInstance, CardInstance>? depFlyingGranters,
        bool trackSnapshots,
        ulong curNonCyclicHash,
        ThreadScratch scratch,
        AuraPerfCounter? perf)
    {
        // 恢复上一轮完整状态作为本轮输入快照
        ApplyCyclicDeltaSnapshot(state, depFlyingGranters: null);

        int subBeats = SplitCyclicAurasAndComputeSubBeats(cyclicAuras, scratch);
        var crossAuras = scratch.CyclicCrossAuras;
        var selfAuras = scratch.CyclicSelfAuras;
        var beatCross = scratch.BeatCrossStaging;
        var beatSelf = scratch.BeatSelfStaging;
        beatCross.Clear();
        beatSelf.Clear();
        beatSelf.TrackSnapshots = trackSnapshots;

        // 预采集上一轮盘面上的自转光环状态，保证第 1 拍内跨卡更新不会在自转重算前丢掉上轮自转值
        if (selfAuras.Count > 0)
        {
            EvaluateAuraBatch(selfAuras, p1, p2, scope, day, hour, repo, selectionCards, currentEncounterId, timeMs, sandstormActive, effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap, flyingGranters: null, beatSelf, scratch, perf);
        }

        int beatsToRun = Math.Max(1, subBeats);
        for (int b = 0; b < beatsToRun; b++)
        {
            ExecuteCyclicSymmetricBeat(
                crossAuras, selfAuras, fixedStaging, beatCross, beatSelf,
                p1, p2, scope, day, hour, repo, selectionCards, externalAuraCards, currentEncounterId, timeMs, sandstormActive,
                effectiveRng, auraRandomSeed, randomLockState, visitedEncounters, ownerMap,
                depFlyingGranters, trackSnapshots, scratch, perf);
        }

        bool changed = SaveClampedCyclicStateAndCheckChanged(state, beatCross, beatSelf, depFlyingGranters, trackSnapshots, scratch, compareWithPrevious: true);
        state.SubBeatsPerStep = subBeats;
        state.LastNonCyclicInputHash = curNonCyclicHash;
        state.LastSteppedTimeMs = timeMs;
        state.StepCount++;
        state.IsActivelyGrowing = changed;
    }

    private static bool SideHasAppliedFlyingAura(PlayerState owner)
        => ListHasAppliedFlyingAura(owner.Hand.Cards)
        || ListHasAppliedFlyingAura(owner.Skills)
        || ListHasAppliedFlyingAura(owner.SocketEffects)
        || ListHasAppliedFlyingAura(owner.PlayerEffects)
        || ListHasAppliedFlyingAura(owner.Stash.Cards);

    private static bool ListHasAppliedFlyingAura(IReadOnlyList<CardInstance> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (c.AuraAdd.Count > 0 && c.AuraAdd.ContainsKey("Flying"))
                return true;
        }
        return false;
    }

    private static void CaptureFlyingState(PlayerState player, Dictionary<CardInstance, bool> state)
    {
        CaptureListFlyingState(player.Hand.Cards, state);
        CaptureListFlyingState(player.Stash.Cards, state);
        CaptureListFlyingState(player.Skills, state);
        CaptureListFlyingState(player.SocketEffects, state);
    }

    private static void CaptureListFlyingState(List<CardInstance> cards, Dictionary<CardInstance, bool> state)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            state[c] = c.GetAttribute("Flying") > 0;
        }
    }

    private static void CollectFlyingTransitions(
        PlayerState owner,
        Dictionary<CardInstance, bool> beforeState,
        Dictionary<CardInstance, CardInstance> flyingGranters,
        List<AuraFlyingTransition> transitions)
    {
        CollectListFlyingTransitions(owner, owner.Hand.Cards, beforeState, flyingGranters, transitions);
        CollectListFlyingTransitions(owner, owner.Stash.Cards, beforeState, flyingGranters, transitions);
        CollectListFlyingTransitions(owner, owner.Skills, beforeState, flyingGranters, transitions);
        CollectListFlyingTransitions(owner, owner.SocketEffects, beforeState, flyingGranters, transitions);
    }

    private static void CollectListFlyingTransitions(
        PlayerState owner,
        List<CardInstance> cards,
        Dictionary<CardInstance, bool> beforeState,
        Dictionary<CardInstance, CardInstance> flyingGranters,
        List<AuraFlyingTransition> transitions)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            bool prev = beforeState.GetValueOrDefault(c, false);
            bool now = c.GetAttribute("Flying") > 0;
            if (prev == now) continue;
            flyingGranters.TryGetValue(c, out var granter);
            transitions.Add(new AuraFlyingTransition(owner, granter, c, StartedFlying: now));
        }
    }

    private static void ClearSide(PlayerState player)
    {
        if (player.AuraAdd.Count > 0 || player.AuraAdditiveMult.Count > 0 || player.AuraMult.Count > 0)
            player.ClearAuraModifiers();

        ClearCards(player.Hand.Cards);
        ClearCards(player.Stash.Cards);
        ClearCards(player.Skills);
        ClearCards(player.SocketEffects);
        ClearCards(player.PlayerEffects);
    }

    private static void ClearSelectionCards(IReadOnlyList<CardInstance>? selectionCards)
    {
        if (selectionCards == null) return;
        for (int i = 0; i < selectionCards.Count; i++)
        {
            var c = selectionCards[i];
            if (CardHasAppliedAura(c))
                c.ClearAuraModifiers();
        }
    }

    private static void ClearCards(List<CardInstance> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (CardHasAppliedAura(c))
                c.ClearAuraModifiers();
        }
    }

    private static bool HasAnyActiveAura(PlayerState owner)
    {
        return ListHasActiveAura(owner.Hand.Cards)
            || ListHasActiveAura(owner.Skills)
            || ListHasActiveAura(owner.SocketEffects)
            || ListHasActiveAura(owner.PlayerEffects)
            || ListHasActiveAura(owner.Stash.Cards);
    }

    private static bool ListHasActiveAura(IReadOnlyList<CardInstance> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (!c.IsDestroyed && !c.IsDisabled && c.ActiveAuras.Count > 0)
                return true;
        }
        return false;
    }

    private static bool ListHasActiveSelfOutOfCombatAura(IReadOnlyList<CardInstance> cards)
    {
        for (int i = 0; i < cards.Count; i++)
        {
            var c = cards[i];
            if (c.IsDestroyed || c.IsDisabled) continue;
            var auras = c.ActiveAuras;
            for (int j = 0; j < auras.Count; j++)
            {
                var meta = GetCompiledMeta(auras[j]);
                if (meta.WritesSelfCardOnly && meta.WorksInOutOfCombat && meta.ActiveInHand)
                    return true;
            }
        }
        return false;
    }

    internal sealed class AuraStagingBuffer
    {
        public readonly List<(CardInstance Target, string Attr, string Op, double Value)> CardAttrs = new(32);
        public readonly List<(CardInstance Target, string Attr, string Op, double Value, string? EnchOwner)> EnchCardAttrs = new(4);
        public readonly List<(PlayerState Target, string Attr, string Op, double Value)> PlayerAttrs = new(8);
        public readonly List<(CardInstance Target, string Tag)> CardTags = new(16);
        public readonly List<(CardInstance Target, string Tag)> CardRemovedTags = new(8);
        private readonly HashSet<(CardInstance Target, string Tag)> _cardTagSet = new(SelfCardAttrComparer.Instance);
        private readonly HashSet<(CardInstance Target, string Tag)> _cardRemovedTagSet = new(SelfCardAttrComparer.Instance);
        public bool TrackSnapshots;
        private readonly Dictionary<(string SourceCardId, string AuraId), (HashSet<string> CardIds, HashSet<string> PlayerIds)> _auraTargets = new();

        public bool IsEmpty => CardAttrs.Count == 0 && EnchCardAttrs.Count == 0 && PlayerAttrs.Count == 0 && CardTags.Count == 0 && CardRemovedTags.Count == 0;

        public void AddCardTag(CardInstance target, string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            string clean = tag.Trim();
            if (_cardTagSet.Add((target, clean)))
                CardTags.Add((target, clean));
        }

        public void AddCardRemovedTag(CardInstance target, string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            string clean = tag.Trim();
            if (_cardRemovedTagSet.Add((target, clean)))
                CardRemovedTags.Add((target, clean));
        }

        public void Clear()
        {
            CardAttrs.Clear();
            EnchCardAttrs.Clear();
            PlayerAttrs.Clear();
            CardTags.Clear();
            CardRemovedTags.Clear();
            if (_cardTagSet.Count > 0) _cardTagSet.Clear();
            if (_cardRemovedTagSet.Count > 0) _cardRemovedTagSet.Clear();
            TrackSnapshots = false;
            if (_auraTargets.Count > 0) _auraTargets.Clear();
        }

        public void RecordCardTarget(string sourceCardId, string auraId, string targetCardId)
        {
            if (!TrackSnapshots) return;
            var key = (sourceCardId, auraId);
            if (!_auraTargets.TryGetValue(key, out var bag))
            {
                bag = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                _auraTargets[key] = bag;
            }
            bag.CardIds.Add(targetCardId);
        }

        public void RecordPlayerTarget(string sourceCardId, string auraId, string targetPlayerId)
        {
            if (!TrackSnapshots) return;
            var key = (sourceCardId, auraId);
            if (!_auraTargets.TryGetValue(key, out var bag))
            {
                bag = (new HashSet<string>(StringComparer.Ordinal), new HashSet<string>(StringComparer.Ordinal));
                _auraTargets[key] = bag;
            }
            bag.PlayerIds.Add(targetPlayerId);
        }

        public void ExportSnapshots(List<AuraEffectTargetsSnapshot> sink)
        {
            foreach (var (key, bag) in _auraTargets)
            {
                if (bag.CardIds.Count == 0 && bag.PlayerIds.Count == 0) continue;
                var cardList = bag.CardIds.Count > 0 ? new List<string>(bag.CardIds) : (IReadOnlyList<string>)Array.Empty<string>();
                var playerList = bag.PlayerIds.Count > 0 ? new List<string>(bag.PlayerIds) : (IReadOnlyList<string>)Array.Empty<string>();
                sink.Add(new AuraEffectTargetsSnapshot(key.SourceCardId, key.AuraId, cardList, playerList));
            }
        }

        public void CopyFrom(AuraStagingBuffer other)
        {
            bool keepSnapshots = TrackSnapshots;
            Clear();
            TrackSnapshots = keepSnapshots;
            AppendFrom(other);
        }

        public void AppendFrom(AuraStagingBuffer other)
        {
            if (other.CardAttrs.Count > 0) CardAttrs.AddRange(other.CardAttrs);
            if (other.EnchCardAttrs.Count > 0) EnchCardAttrs.AddRange(other.EnchCardAttrs);
            if (other.PlayerAttrs.Count > 0) PlayerAttrs.AddRange(other.PlayerAttrs);
            if (other.CardTags.Count > 0)
            {
                for (int i = 0; i < other.CardTags.Count; i++)
                    AddCardTag(other.CardTags[i].Target, other.CardTags[i].Tag);
            }
            if (other.CardRemovedTags.Count > 0)
            {
                for (int i = 0; i < other.CardRemovedTags.Count; i++)
                    AddCardRemovedTag(other.CardRemovedTags[i].Target, other.CardRemovedTags[i].Tag);
            }
            if (TrackSnapshots && other._auraTargets.Count > 0)
            {
                foreach (var (key, otherBag) in other._auraTargets)
                {
                    if (!_auraTargets.TryGetValue(key, out var bag))
                    {
                        bag = (new HashSet<string>(otherBag.CardIds, StringComparer.Ordinal), new HashSet<string>(otherBag.PlayerIds, StringComparer.Ordinal));
                        _auraTargets[key] = bag;
                    }
                    else
                    {
                        foreach (var cid in otherBag.CardIds) bag.CardIds.Add(cid);
                        foreach (var pid in otherBag.PlayerIds) bag.PlayerIds.Add(pid);
                    }
                }
            }
        }

        public static void ExportSnapshotsMerged3(AuraStagingBuffer fixedBuf, AuraStagingBuffer? tier1Buf, AuraStagingBuffer? depBuf, List<AuraEffectTargetsSnapshot> sink)
        {
            fixedBuf.ExportSnapshots(sink);
            if (tier1Buf != null && tier1Buf._auraTargets.Count > 0)
                tier1Buf.ExportSnapshots(sink);
            if (depBuf != null && depBuf._auraTargets.Count > 0)
                depBuf.ExportSnapshots(sink);
        }

        /// <summary>精准清理仅被本缓冲区写入过的卡牌与玩家光环修饰，避免 Pass 2..5 扫描 150+ 未受影响技能。</summary>
        public void ClearTargets()
        {
            for (int i = 0; i < CardAttrs.Count; i++)
            {
                var t = CardAttrs[i].Target;
                if (CardHasAppliedAura(t)) t.ClearAuraModifiers();
            }
            for (int i = 0; i < EnchCardAttrs.Count; i++)
            {
                var t = EnchCardAttrs[i].Target;
                if (CardHasAppliedAura(t)) t.ClearAuraModifiers();
            }
            for (int i = 0; i < PlayerAttrs.Count; i++)
            {
                var p = PlayerAttrs[i].Target;
                if (p.AuraAdd.Count > 0 || p.AuraAdditiveMult.Count > 0 || p.AuraMult.Count > 0)
                    p.ClearAuraModifiers();
            }
            for (int i = 0; i < CardTags.Count; i++)
            {
                var t = CardTags[i].Target;
                if (CardHasAppliedAura(t)) t.ClearAuraModifiers();
            }
            for (int i = 0; i < CardRemovedTags.Count; i++)
            {
                var t = CardRemovedTags[i].Target;
                if (CardHasAppliedAura(t)) t.ClearAuraModifiers();
            }
        }

        /// <summary>仅清空本缓冲区写入过光环标签的卡牌上的 AuraTags/AuraRemovedTags，绝不破坏已提交的属性光环修饰。</summary>
        public void ClearTagTargetsOnly()
        {
            for (int i = 0; i < CardTags.Count; i++)
            {
                var t = CardTags[i].Target;
                if (t.AuraTags.Count > 0 || t.AuraRemovedTags.Count > 0)
                {
                    t.AuraTags.Clear();
                    t.AuraRemovedTags.Clear();
                    t.MarkAttributeDirty();
                }
            }
            for (int i = 0; i < CardRemovedTags.Count; i++)
            {
                var t = CardRemovedTags[i].Target;
                if (t.AuraTags.Count > 0 || t.AuraRemovedTags.Count > 0)
                {
                    t.AuraTags.Clear();
                    t.AuraRemovedTags.Clear();
                    t.MarkAttributeDirty();
                }
            }
        }

        public bool TagSetsEqual(AuraStagingBuffer other)
            => _cardTagSet.Count == other._cardTagSet.Count
            && _cardRemovedTagSet.Count == other._cardRemovedTagSet.Count
            && (_cardTagSet.Count == 0 || _cardTagSet.SetEquals(other._cardTagSet))
            && (_cardRemovedTagSet.Count == 0 || _cardRemovedTagSet.SetEquals(other._cardRemovedTagSet));

        public void CommitTagsOnly()
        {
            CommitAddedTags();
            CommitRemovedTags();
        }

        public bool EqualsBuffer(AuraStagingBuffer other)
        {
            if (CardAttrs.Count != other.CardAttrs.Count
                || EnchCardAttrs.Count != other.EnchCardAttrs.Count
                || PlayerAttrs.Count != other.PlayerAttrs.Count
                || _cardTagSet.Count != other._cardTagSet.Count
                || _cardRemovedTagSet.Count != other._cardRemovedTagSet.Count)
                return false;

            for (int i = 0; i < CardAttrs.Count; i++)
            {
                var a = CardAttrs[i];
                var b = other.CardAttrs[i];
                if (!ReferenceEquals(a.Target, b.Target)
                    || !string.Equals(a.Attr, b.Attr, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Op, b.Op, StringComparison.Ordinal)
                    || Math.Abs(a.Value - b.Value) > 1e-9)
                    return false;
            }
            for (int i = 0; i < EnchCardAttrs.Count; i++)
            {
                var a = EnchCardAttrs[i];
                var b = other.EnchCardAttrs[i];
                if (!ReferenceEquals(a.Target, b.Target)
                    || !string.Equals(a.Attr, b.Attr, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Op, b.Op, StringComparison.Ordinal)
                    || !string.Equals(a.EnchOwner, b.EnchOwner, StringComparison.OrdinalIgnoreCase)
                    || Math.Abs(a.Value - b.Value) > 1e-9)
                    return false;
            }
            for (int i = 0; i < PlayerAttrs.Count; i++)
            {
                var a = PlayerAttrs[i];
                var b = other.PlayerAttrs[i];
                if (!ReferenceEquals(a.Target, b.Target)
                    || !string.Equals(a.Attr, b.Attr, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(a.Op, b.Op, StringComparison.Ordinal)
                    || Math.Abs(a.Value - b.Value) > 1e-9)
                    return false;
            }
            if (!TagSetsEqual(other))
                return false;
            return true;
        }

        public void Commit()
        {
            CommitAttrs();
            CommitAddedTags();
            CommitRemovedTags();
        }

        /// <summary>保持与单缓冲 Commit 严格一致的提交序：全部属性 → 全部加标签 → 全部删标签。</summary>
        public static void CommitSplit(AuraStagingBuffer first, AuraStagingBuffer second)
        {
            first.CommitAttrs();
            second.CommitAttrs();
            first.CommitAddedTags();
            second.CommitAddedTags();
            first.CommitRemovedTags();
            second.CommitRemovedTags();
        }

        public static void CommitSplit3(AuraStagingBuffer first, AuraStagingBuffer second, AuraStagingBuffer third)
        {
            first.CommitAttrs();
            second.CommitAttrs();
            third.CommitAttrs();
            first.CommitAddedTags();
            second.CommitAddedTags();
            third.CommitAddedTags();
            first.CommitRemovedTags();
            second.CommitRemovedTags();
            third.CommitRemovedTags();
        }

        public void CommitAttrs()
        {
            for (int i = 0; i < CardAttrs.Count; i++)
            {
                var (t, attr, op, val) = CardAttrs[i];
                t.ApplyAuraAttribute(attr, op, val);
            }
            for (int i = 0; i < EnchCardAttrs.Count; i++)
            {
                var (t, attr, op, val, enchOwner) = EnchCardAttrs[i];
                t.ApplyEnchantmentAuraAttribute(attr, op, val, enchOwner);
            }
            for (int i = 0; i < PlayerAttrs.Count; i++)
            {
                var (t, attr, op, val) = PlayerAttrs[i];
                t.ApplyAuraAttribute(attr, op, val);
            }
        }

        private void CommitAddedTags()
        {
            for (int i = 0; i < CardTags.Count; i++)
            {
                var (t, tag) = CardTags[i];
                t.ApplyAuraAddTag(tag);
            }
        }

        private void CommitRemovedTags()
        {
            for (int i = 0; i < CardRemovedTags.Count; i++)
            {
                var (t, tag) = CardRemovedTags[i];
                t.ApplyAuraRemoveTag(tag);
            }
        }
    }

    /// <summary>
    /// 使用统一的 RuleExecutionContext.CurrentTargetCard 逐目标求值（修复 P0-06）：
    /// 保持 ctx.SelfCard 指向光环源卡（保障 Clean Storefront 等 Modifier 内 Self 引用正确），
    /// 同时自动透传 CurrentTargetCard 至外层与嵌套 Modifier.Value 内所有 Target == null 引用（如 Absorb Memories）。
    /// </summary>
    private static double EvaluateAuraCardValueForTarget(
        RuleNode valNode,
        CardInstance target,
        CardInstance sourceCard,
        RuleExecutionContext sourceCtx)
    {
        var prevSrc = sourceCtx.TriggerSourceCard;
        var prevTgt = sourceCtx.TriggerTargetCard;
        var prevCurTgt = sourceCtx.CurrentTargetCard;
        try
        {
            sourceCtx.TriggerSourceCard = sourceCard;
            sourceCtx.TriggerTargetCard = target;
            sourceCtx.CurrentTargetCard = target;
            return ValueAndConditionEvaluator.EvaluateValue(valNode, sourceCtx, valNode.DefaultValue ?? 0);
        }
        finally
        {
            sourceCtx.TriggerSourceCard = prevSrc;
            sourceCtx.TriggerTargetCard = prevTgt;
            sourceCtx.CurrentTargetCard = prevCurTgt;
        }
    }

    /// <summary>判断给定的光环动作 $type 是否已被光环引擎显式支持。</summary>
    public static bool IsKnownAuraActionType(string? actionType) => actionType is
        "TAuraActionCardModifyAttribute" or
        "TAuraActionPlayerModifyAttribute" or
        "TAuraActionCardAddTagsList" or
        "TAuraActionCardAddTagsBySource" or
        "TAuraActionCardRemoveTagsList" or
        "TAuraActionCardRemoveTagsBySource";

    private static int DeriveNodeDeterministicSeed(int auraSeed, string sourceCardId, string auraId, int nodeSlot, int epoch, ulong extraSig)
    {
        ulong h = 14695981039346656037UL;
        h = MixFnv64(h, (ulong)(uint)auraSeed);
        h = MixFnvString(h, sourceCardId);
        h = MixFnvString(h, auraId);
        h = MixFnv64(h, (ulong)(uint)nodeSlot);
        h = MixFnv64(h, (ulong)(uint)epoch);
        h = MixFnv64(h, extraSig);
        return unchecked((int)((h ^ (h >> 32)) & 0x7FFFFFFFUL));
    }

    /// <summary>
    /// 解析光环卡牌目标：对常规目标（含无 TargetCount 的 TTargetCardRandom 如 Showcase Deadly / Billboard / Ferocious Bite）零额外开销直通；
    /// 对显式声明 TargetCount 的真随机目标光环启用粘性确定性锁定，仅在首次或已锁定目标离场/失效时以独立种子重选。
    /// </summary>
    private static void ResolveAuraCardTargets(
        RuleNode? targetNode,
        CardInstance sourceCard,
        string auraId,
        int nodeSlot,
        RuleExecutionContext ctx,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        List<CardInstance> targets,
        ThreadScratch scratch)
    {
        TargetResolver.ResolveCardsInto(targetNode, ctx, targets);
        if (targetNode == null || targets.Count == 0) return;
        if (!string.Equals(targetNode.Type, "TTargetCardRandom", StringComparison.Ordinal) || targetNode.TargetCount == null)
            return;

        double rawTake = ValueAndConditionEvaluator.EvaluateValue(targetNode.TargetCount, ctx, 1);
        int take = (int)Math.Round(double.IsFinite(rawTake) ? rawTake : 1.0, MidpointRounding.AwayFromZero);
        if (take <= 0)
        {
            targets.Clear();
            return;
        }
        if (take >= targets.Count)
            return;

        var key = (sourceCard.InstanceId, auraId, nodeSlot);
        AuraRandomLockState.LockedEntry? locked = null;
        if (randomLockState != null && randomLockState.Entries.TryGetValue(key, out locked) && locked.TargetIds.Length == take)
        {
            // 检查已锁定目标是否全部仍在当前合法候选集内（存活、未禁用、仍满足条件）
            var matched = scratch.SortedCandidates;
            matched.Clear();
            bool allValid = true;
            for (int li = 0; li < locked.TargetIds.Length; li++)
            {
                string wantId = locked.TargetIds[li];
                CardInstance? found = null;
                for (int ci = 0; ci < targets.Count; ci++)
                {
                    if (string.Equals(targets[ci].InstanceId, wantId, StringComparison.Ordinal))
                    {
                        found = targets[ci];
                        break;
                    }
                }
                if (found == null)
                {
                    allValid = false;
                    break;
                }
                matched.Add(found);
            }
            if (allValid)
            {
                targets.Clear();
                for (int i = 0; i < matched.Count; i++) targets.Add(matched[i]);
                matched.Clear();
                return;
            }
            matched.Clear();
        }

        // 首次生效或原锁定目标离场/摧毁/失效：按 InstanceId 排序候选集并以独立确定性种子抽取 take 张
        var pool = scratch.SortedCandidates;
        pool.Clear();
        for (int i = 0; i < targets.Count; i++) pool.Add(targets[i]);
        pool.Sort(static (a, b) => string.CompareOrdinal(a.InstanceId, b.InstanceId));

        ulong candSig = 14695981039346656037UL;
        for (int i = 0; i < pool.Count; i++) candSig = MixFnvString(candSig, pool[i].InstanceId);

        int nextEpoch = locked != null ? locked.Epoch + 1 : 0;
        var localRng = new Random(DeriveNodeDeterministicSeed(auraRandomSeed, sourceCard.InstanceId, auraId, nodeSlot, nextEpoch, candSig));

        targets.Clear();
        var pickedIds = new string[take];
        for (int i = 0; i < take && pool.Count > 0; i++)
        {
            int idx = localRng.Next(pool.Count);
            var chosen = pool[idx];
            pool.RemoveAt(idx);
            targets.Add(chosen);
            pickedIds[i] = chosen.InstanceId;
        }
        pool.Clear();

        if (randomLockState != null)
        {
            if (locked == null)
            {
                locked = new AuraRandomLockState.LockedEntry();
                randomLockState.Entries[key] = locked;
            }
            locked.TargetIds = pickedIds;
            locked.Epoch = nextEpoch;
        }
    }

    /// <summary>
    /// 光环数值安全求值：若包含 TRangeValue 等随机值节点，使用独立确定性种子并在锁表内跨 Pass 冻结，
    /// 彻底杜绝污染战斗主 RNG 及 Pass 1..5 震荡。
    /// </summary>
    private static double EvaluateAuraValueSafe(
        RuleNode valNode,
        AuraCompiledMeta meta,
        CardInstance sourceCard,
        string auraId,
        RuleExecutionContext ctx,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState)
    {
        if (!meta.ReadsTimeOrRandom)
            return ValueAndConditionEvaluator.EvaluateValue(valNode, ctx);

        var key = (sourceCard.InstanceId, auraId, NodeSlot: 1);
        if (randomLockState != null && string.Equals(valNode.Type, "TRangeValue", StringComparison.Ordinal))
        {
            if (randomLockState.Entries.TryGetValue(key, out var existing) && existing.RangeValue.HasValue)
                return existing.RangeValue.Value;

            int seed = DeriveNodeDeterministicSeed(auraRandomSeed, sourceCard.InstanceId, auraId, 1, existing?.Epoch ?? 0, 0x52414E47UL);
            var prev = ctx.SwapRngForAura(new Random(seed));
            double rolled;
            try
            {
                rolled = ValueAndConditionEvaluator.EvaluateValue(valNode, ctx);
            }
            finally
            {
                ctx.SwapRngForAura(prev);
            }
            if (existing == null)
            {
                existing = new AuraRandomLockState.LockedEntry();
                randomLockState.Entries[key] = existing;
            }
            existing.RangeValue = rolled;
            return rolled;
        }

        int nestedSeed = DeriveNodeDeterministicSeed(auraRandomSeed, sourceCard.InstanceId, auraId, 1, 0, 0x52414E48UL);
        var prevRng = ctx.SwapRngForAura(new Random(nestedSeed));
        try
        {
            return ValueAndConditionEvaluator.EvaluateValue(valNode, ctx);
        }
        finally
        {
            ctx.SwapRngForAura(prevRng);
        }
    }

    /// <summary>
    /// 针对 Ferocious Bite 同源极值配对结构的精准读值：当 Action.Target 因 CanCrit 过滤落到次慢武器时，
    /// 直接读取实际命中目标自身的属性（如 CritChance），避免错读已被禁冷却的最慢武器。
    /// </summary>
    private static double EvaluatePairedMatchedTargetValue(RuleNode valNode, CardInstance matchedTarget, RuleExecutionContext ctx)
    {
        string attr = valNode.ResolveCardAttributeName("Ammo");
        double val;
        if (!matchedTarget.HasAttribute(attr))
        {
            val = valNode.DefaultValue ?? 0.0;
        }
        else
        {
            var prices = ctx.Repo?.GameMode.StandardPrices;
            bool unscaled = string.Equals(valNode.Type, "TReferenceValueCardAttributeUnscaled", StringComparison.Ordinal);
            double raw = unscaled ? matchedTarget.GetAttributeUnscaled(attr, prices) : matchedTarget.GetAttribute(attr, prices);
            val = Math.Round(raw, MidpointRounding.AwayFromZero);
        }

        if (valNode.Modifier?.Value == null)
            return val;

        float orig = (float)val;
        float modVal = (float)ValueAndConditionEvaluator.EvaluateValue(valNode.Modifier.Value, ctx, 0);
        bool shouldRound = valNode.Modifier.ShouldRound ?? true;
        return valNode.Modifier.ModifyMode switch
        {
            "Subtract" => orig - modVal,
            "Multiply" => shouldRound ? OfficialAuraRound(orig * modVal) : (orig * modVal),
            "Divide" => modVal == 0f ? orig : (shouldRound ? OfficialAuraRound(orig / modVal) : (orig / modVal)),
            _ => orig + modVal
        };
    }

    private static double OfficialAuraRound(float value)
    {
        if (float.IsNaN(value)) return 0;
        if (value > 0f && value < 1f) return 1;
        return SafeMath.ToSafeInt(value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// B010 通用运行时修补：针对上游数据复制粘贴错误（如闪亮阿肯的戒指 Arken's Ring 的 Shiny 光环误复制为
    /// "Shiny Vitality Potion Aura" → Multiply AmmoMax by 2，而卡本身无任何弹药属性、仅通过 Custom_0 恢复声望），
    /// 在严格确保不破坏任何正常弹药卡的前提下，自动将「无 AmmoMax/Ammo 卡牌的附魔自指向 Multiply AmmoMax」
    /// 重定向到该卡基础能力唯一引用的自身 Custom_* 属性（如 Custom_0）。
    /// </summary>
    internal static string ResolveEffectiveCardModifyAttribute(
        CardInstance sourceCard,
        AuraCompiledMeta meta,
        bool isEnchAura)
    {
        string attr = meta.AttrName;
        if (!isEnchAura
            || !meta.WritesSelfCardOnly
            || !string.Equals(meta.Operation, "Multiply", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(attr, "AmmoMax", StringComparison.OrdinalIgnoreCase))
        {
            return attr;
        }

        // 正常弹药卡（具备 AmmoMax 或 Ammo）严禁重定向，100% 保持原样
        if (sourceCard.HasNonAuraAttribute("AmmoMax") || sourceCard.HasNonAuraAttribute("Ammo"))
            return attr;

        string? uniqueSelfCustomAttr = FindUniqueReferencedSelfCustomAttribute(sourceCard);
        return uniqueSelfCustomAttr ?? attr;
    }

    private static string? FindUniqueReferencedSelfCustomAttribute(CardInstance card)
    {
        string? found = null;
        bool ambiguous = false;

        void CollectFromNode(RuleNode? node, int depth)
        {
            if (node == null || ambiguous || depth > 8) return;
            if (node.Type is "TReferenceValueCardAttribute" or "TReferenceValueCardAttributeUnscaled"
                && (node.Target == null || string.Equals(node.Target.Type, "TTargetCardSelf", StringComparison.Ordinal)))
            {
                string refAttr = node.ResolveCardAttributeName("Ammo");
                if (refAttr.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase)
                    && card.HasNonAuraAttribute(refAttr))
                {
                    if (found == null)
                        found = refAttr;
                    else if (!string.Equals(found, refAttr, StringComparison.OrdinalIgnoreCase))
                        ambiguous = true;
                }
            }

            CollectFromNode(node.GetValueNode(GameDatabaseLoader.JsonOptions), depth + 1);
            if (node.ReferenceValue != null)
                CollectFromNode(node.ReferenceValue, depth + 1);
            if (node.Modifier?.Value != null)
                CollectFromNode(node.Modifier.Value, depth + 1);
            if (node.Actions != null)
            {
                for (int i = 0; i < node.Actions.Count && !ambiguous; i++)
                    CollectFromNode(node.Actions[i], depth + 1);
            }
        }

        var abilities = card.ActiveAbilities;
        for (int i = 0; i < abilities.Count && !ambiguous; i++)
        {
            var ab = abilities[i];
            if (card.IsEnchantmentAbility(ab)) continue;
            CollectFromNode(ab.Action, 0);
        }

        return ambiguous ? null : found;
    }

    private static void ApplyAuraAction(
        RuleNode action,
        CardInstance sourceCard,
        AuraDefinition aura,
        AuraCompiledMeta meta,
        bool isEnchAura,
        RuleExecutionContext ctx,
        int auraRandomSeed,
        AuraRandomLockState? randomLockState,
        Dictionary<CardInstance, CardInstance>? flyingGranters,
        AuraStagingBuffer staging,
        ThreadScratch scratch)
    {
        string auraId = aura.Id ?? string.Empty;
        string? enchOwner = isEnchAura ? sourceCard.GetEnchantmentOwner(aura) : null;
        string scopedAuraId = !string.IsNullOrEmpty(enchOwner) ? $"{enchOwner}:{auraId}" : auraId;
        switch (meta.ActionKind)
        {
            case AuraActionKind.CardModifyAttribute:
            {
                if (meta.SkipTooltipPlaceholderOutput)
                    break;
                var valNode = meta.ValNode;
                bool perTargetEval = meta.PerTargetEval;
                var attr = ResolveEffectiveCardModifyAttribute(sourceCard, meta, isEnchAura);
                var op = meta.Operation;
                bool requireExistingOutputAttr = meta.RequireExistingOutputAttr;
                var targets = scratch.TargetCards;
                ResolveAuraCardTargets(action.Target, sourceCard, auraId, nodeSlot: 0, ctx, auraRandomSeed, randomLockState, targets, scratch);
                if (targets.Count == 0) break;

                bool useMatchedTargetVal = meta.UseMatchedTargetForPairedExtremeValue && valNode != null && targets.Count == 1;
                double sharedVal = useMatchedTargetVal
                    ? EvaluatePairedMatchedTargetValue(valNode!, targets[0], ctx)
                    : ((!perTargetEval && valNode != null)
                        ? EvaluateAuraValueSafe(valNode, meta, sourceCard, auraId, ctx, auraRandomSeed, randomLockState)
                        : (!perTargetEval ? meta.FixedVal : 0));
                if (double.IsNaN(sharedVal) || double.IsInfinity(sharedVal)) sharedVal = 0;

                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    if (requireExistingOutputAttr && !target.HasNonAuraAttribute(attr))
                        continue;
                    double val = perTargetEval
                        ? EvaluateAuraCardValueForTarget(valNode!, target, sourceCard, ctx)
                        : sharedVal;
                    if (double.IsNaN(val) || double.IsInfinity(val)) val = 0;
                    // 多附魔隔离域精准路由：已识别所属附魔 enchOwner 时，仅当该附魔自身声明了隔离属性才路由至 EnchCardAttrs，
                    // 彻底杜绝附魔 A 隔离同名属性后误把附魔 B（如 Obsidian 倍伤）对主卡的加成光环劫持进附魔隔离域。
                    bool routeToEnchIso = isEnchAura
                        && ReferenceEquals(target, sourceCard)
                        && (!string.IsNullOrEmpty(enchOwner)
                            ? target.HasIsolatedEnchantmentAttributeFor(enchOwner, attr)
                            : target.HasIsolatedEnchantmentAttribute(attr));
                    if (routeToEnchIso)
                        staging.EnchCardAttrs.Add((target, attr, op, val, enchOwner));
                    else
                        staging.CardAttrs.Add((target, attr, op, val));
                    staging.RecordCardTarget(sourceCard.InstanceId, scopedAuraId, target.InstanceId);

                    if (flyingGranters != null && meta.WritesFlying && val > 0 && !string.Equals(op, "Subtract", StringComparison.OrdinalIgnoreCase))
                        flyingGranters[target] = sourceCard;
                }
                targets.Clear();
                break;
            }
            case AuraActionKind.PlayerModifyAttribute:
            {
                var valNode = meta.ValNode;
                double val = valNode != null
                    ? EvaluateAuraValueSafe(valNode, meta, sourceCard, auraId, ctx, auraRandomSeed, randomLockState)
                    : meta.FixedVal;
                if (double.IsNaN(val) || double.IsInfinity(val)) val = 0;
                var attr = meta.AttrName;
                var op = meta.Operation;
                var targets = scratch.TargetPlayers;
                TargetResolver.ResolvePlayersInto(action.Target, ctx, targets);
                for (int i = 0; i < targets.Count; i++)
                {
                    staging.PlayerAttrs.Add((targets[i], attr, op, val));
                    staging.RecordPlayerTarget(sourceCard.InstanceId, scopedAuraId, targets[i].PlayerId);
                }
                targets.Clear();
                break;
            }
            case AuraActionKind.CardAddTagsList:
            {
                if (action.Tags == null || action.Tags.Count == 0) break;
                var targets = scratch.TargetCards;
                ResolveAuraCardTargets(action.Target, sourceCard, auraId, nodeSlot: 0, ctx, auraRandomSeed, randomLockState, targets, scratch);
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    staging.RecordCardTarget(sourceCard.InstanceId, scopedAuraId, target.InstanceId);
                    for (int t = 0; t < action.Tags.Count; t++)
                        staging.AddCardTag(target, action.Tags[t]);
                }
                targets.Clear();
                break;
            }
            case AuraActionKind.CardAddTagsBySource:
            {
                var sources = scratch.SourceCards;
                if (action.Source != null)
                    ResolveAuraCardTargets(action.Source, sourceCard, auraId, nodeSlot: 2, ctx, auraRandomSeed, randomLockState, sources, scratch);
                else
                {
                    sources.Clear();
                    sources.Add(sourceCard);
                }
                var seenTags = scratch.SeenTags;
                var tags = scratch.TagList;
                seenTags.Clear();
                tags.Clear();
                for (int s = 0; s < sources.Count; s++)
                {
                    foreach (var tag in sources[s].GetOfficialVisibleTags())
                    {
                        if (seenTags.Add(tag))
                            tags.Add(tag);
                    }
                }
                sources.Clear();
                if (tags.Count == 0)
                {
                    seenTags.Clear();
                    break;
                }
                if (tags.Count > 1)
                    tags.Sort(StringComparer.OrdinalIgnoreCase);
                var targets = scratch.TargetCards;
                ResolveAuraCardTargets(action.Target, sourceCard, auraId, nodeSlot: 0, ctx, auraRandomSeed, randomLockState, targets, scratch);
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    staging.RecordCardTarget(sourceCard.InstanceId, scopedAuraId, target.InstanceId);
                    for (int t = 0; t < tags.Count; t++)
                        staging.AddCardTag(target, tags[t]);
                }
                targets.Clear();
                seenTags.Clear();
                tags.Clear();
                break;
            }
            case AuraActionKind.CardRemoveTagsList:
            {
                if (action.Tags == null || action.Tags.Count == 0) break;
                var targets = scratch.TargetCards;
                ResolveAuraCardTargets(action.Target, sourceCard, auraId, nodeSlot: 0, ctx, auraRandomSeed, randomLockState, targets, scratch);
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    staging.RecordCardTarget(sourceCard.InstanceId, scopedAuraId, target.InstanceId);
                    for (int t = 0; t < action.Tags.Count; t++)
                        staging.AddCardRemovedTag(target, action.Tags[t]);
                }
                targets.Clear();
                break;
            }
            case AuraActionKind.CardRemoveTagsBySource:
            {
                var sources = scratch.SourceCards;
                if (action.Source != null)
                    ResolveAuraCardTargets(action.Source, sourceCard, auraId, nodeSlot: 2, ctx, auraRandomSeed, randomLockState, sources, scratch);
                else
                {
                    sources.Clear();
                    sources.Add(sourceCard);
                }
                var seenTags = scratch.SeenTags;
                var tags = scratch.TagList;
                seenTags.Clear();
                tags.Clear();
                for (int s = 0; s < sources.Count; s++)
                {
                    foreach (var tag in sources[s].GetOfficialVisibleTags())
                    {
                        if (seenTags.Add(tag))
                            tags.Add(tag);
                    }
                }
                sources.Clear();
                if (tags.Count == 0)
                {
                    seenTags.Clear();
                    break;
                }
                if (tags.Count > 1)
                    tags.Sort(StringComparer.OrdinalIgnoreCase);
                var targets = scratch.TargetCards;
                ResolveAuraCardTargets(action.Target, sourceCard, auraId, nodeSlot: 0, ctx, auraRandomSeed, randomLockState, targets, scratch);
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    staging.RecordCardTarget(sourceCard.InstanceId, scopedAuraId, target.InstanceId);
                    for (int t = 0; t < tags.Count; t++)
                        staging.AddCardRemovedTag(target, tags[t]);
                }
                targets.Clear();
                seenTags.Clear();
                tags.Clear();
                break;
            }
            default:
                RuleExecutionContext.NotifyUnknownRuleType(ctx, "TAuraAction", action.Type);
                break;
        }
    }
}
