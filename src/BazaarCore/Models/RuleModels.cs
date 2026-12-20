using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BazaarCore.Models;

/// <summary>
/// 全局规则节点：完整承载 GameData.db 中 182+ 个 $type 多态规则节点。
/// 采用单缓存行紧凑冷热分离存储（~72 字节主体：16 个 bool? 位域压缩 + 未装箱主数值槽 + 3 个高频内联槽 + 稀疏溢出表），
/// 并在单遍 JSON 反序列化/预编译阶段直接物化 Value/Conditions/Constraints/ComparisonValue/Enchantments，
/// 彻底消除 75,000+ 未释放 JsonDocument，同时 100% 保持全部公共属性、Raw*Element 与 JSON 克隆向后兼容。
/// </summary>
[JsonConverter(typeof(RuleNodeJsonConverter))]
public sealed class RuleNode
{
    private struct SparseEntry
    {
        public byte Key;
        public object? Value;
    }

    // ── 字段键常量（1..19 数值，20..54 字符串，55..69 字符串列表，70..99 对象/集合，100..120 编译态/回退态） ──
    private const byte KeyMinValue = 1;
    private const byte KeyMaxValue = 2;
    private const byte KeyDefaultValue = 3;
    private const byte KeyAmount = 4;
    private const byte KeyComparisonAmount = 5;
    private const byte KeyUpgradeChance = 6;
    private const byte KeyRandomWeight = 7;
    private const byte KeyCurrentDay = 8;
    private const byte KeyCurrentHour = 9;
    private const byte KeyDurationInMs = 10;
    private const byte KeyLevel = 11;
    private const byte KeyNewLevel = 12;
    private const byte KeySpawnCount = 13;
    private const byte KeyFixedNumericValue = 14;
    private const byte KeyFixedComparisonValue = 15;
    private const byte KeyFixedCurrentValue = 16;
    private const byte KeyFixedPreviousValue = 17;

    private const byte KeyId = 20;
    private const byte KeyAttributeType = 21;
    private const byte KeyCardAttributeType = 22;
    private const byte KeyAttributeChanged = 23;
    private const byte KeyAttribute = 24;
    private const byte KeyAttributeOther = 25;
    private const byte KeyPlayerAttributeType = 26;
    private const byte KeyOperation = 27;
    private const byte KeyComparisonOperator = 28;
    private const byte KeyComparison = 29;
    private const byte KeyOperator = 30;
    private const byte KeyTargetSection = 31;
    private const byte KeyTargetMode = 32;
    private const byte KeyOrigin = 33;
    private const byte KeyDurationType = 34;
    private const byte KeyChangeType = 35;
    private const byte KeyCombatOutcome = 36;
    private const byte KeyCombatType = 37;
    private const byte KeySelectionMethod = 38;
    private const byte KeyRerollType = 39;
    private const byte KeySpawnMode = 40;
    private const byte KeyCardType = 41;
    private const byte KeyEnchantment = 42;
    private const byte KeyUpgradeToTier = 43;
    private const byte KeyTargetTier = 44;
    private const byte KeyMonsterTemplateId = 45;
    private const byte KeyOwnerComparison = 46;
    private const byte KeyTriggerEffectOwner = 47;
    private const byte KeyEncounterId = 48;
    private const byte KeyGameMode = 49;
    private const byte KeyOutcome = 50;

    private const byte KeyIds = 55;
    private const byte KeyTags = 56;
    private const byte KeyFilterTags = 57;
    private const byte KeyHiddenTags = 58;
    private const byte KeyHeroes = 59;
    private const byte KeySizes = 60;
    private const byte KeyTiers = 61;
    private const byte KeyTypes = 62;
    private const byte KeyStates = 63;
    private const byte KeyPlayModes = 64;
    private const byte KeyGameModeIds = 65;
    private const byte KeyEncounterIds = 66;

    private const byte KeyReferenceValue = 70;
    private const byte KeyTarget = 71;
    private const byte KeyTargetPlayer = 72;
    private const byte KeyTargetCount = 73;
    private const byte KeySource = 74;
    private const byte KeySubject = 75;
    private const byte KeySubjectOther = 76;
    private const byte KeyDuration = 77;
    private const byte KeyCost = 78;
    private const byte KeyLimit = 79;
    private const byte KeySpawnContext = 80;
    private const byte KeySelectionContextRules = 81;
    private const byte KeyModifier = 82;

    private const byte KeyCombinedSelectionRequirements = 85;
    private const byte KeyActions = 86;
    private const byte KeyTriggers = 87;
    private const byte KeyGroups = 88;
    private const byte KeyFilters = 89;
    private const byte KeyBehaviors = 90;
    private const byte KeyPrerequisites = 91;
    private const byte KeyAbilities = 92;
    private const byte KeyAttributes = 93;
    private const byte KeyExtensionData = 94;

    private const byte KeyValueNode = 100;
    private const byte KeyComparisonValueNode = 101;
    private const byte KeyCurrentValueNode = 102;
    private const byte KeyPreviousValueNode = 103;
    private const byte KeySingleCondition = 104;
    private const byte KeyConditionList = 105;
    private const byte KeySingleConstraint = 106;
    private const byte KeyConstraintList = 107;
    private const byte KeyEnchantments = 108;
    private const byte KeyMusicNote = 109;
    private const byte KeyCachedSelectionRules = 110;

    // 仅当手动赋予非标准 JsonValueKind（如 bool/string Value）时才会用到的兜底键，常规 DB 恒不分配
    private const byte KeyRawValueFallback = 112;
    private const byte KeyRawComparisonFallback = 113;
    private const byte KeyRawCurrentFallback = 114;
    private const byte KeyRawPreviousFallback = 115;
    private const byte KeyRawConditionsFallback = 116;
    private const byte KeyRawConstraintsFallback = 117;
    private const byte KeyRawEnchantmentsFallback = 118;

    // ── 单缓存行紧凑实例布局（x64 下固定 72 字节：16 头 + 40 引用 + 8 double + 8 位域/槽键） ──
    private string _type = string.Empty;
    private object? _slot0;
    private object? _slot1;
    private object? _slot2;
    private SparseEntry[]? _overflow;
    private double _inlineDouble;
    private uint _boolFlags; // 16 个 tri-state bool?，每字段 2 bit（0=null, 1=false, 2=true）
    private byte _slot0Key;
    private byte _slot1Key;
    private byte _slot2Key;
    private byte _doubleKey;

    internal static readonly JsonSerializerOptions DefaultRuleJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    private static readonly JsonSerializerOptions SelectionRulesJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly List<RuleNode> EmptyRuleNodeList = new(0);
    private static readonly List<(string Enchantment, double Weight)> EmptyEnchantments = new(0);

    // 静态复用 7 个音符字母/数字 JsonElement，消除 301 个独立 MusicNote JsonDocument
    private static readonly JsonElement[] CachedMusicNoteLetterElements = CreateMusicNoteLetterElements();
    private static readonly JsonElement[] CachedMusicNoteDigitElements = CreateMusicNoteDigitElements();

    // 仅用于动态构造节点（未经加载器预编译）时的并发安全 SelectionRules 缓存，绝不在并发读期间改写实例槽位
    private static readonly ConditionalWeakTable<RuleNode, SelectionRulesCacheEntry> RuntimeSelectionRulesCache = new();

    private sealed record SelectionRulesCacheEntry(RuleNode Source, SelectionRulesData? Data);

    private static JsonElement[] CreateMusicNoteLetterElements()
    {
        var arr = new JsonElement[7];
        for (int i = 0; i < 7; i++)
            arr[i] = JsonSerializer.SerializeToElement(((char)('A' + i)).ToString());
        return arr;
    }

    private static JsonElement[] CreateMusicNoteDigitElements()
    {
        var arr = new JsonElement[7];
        for (int i = 0; i < 7; i++)
            arr[i] = JsonSerializer.SerializeToElement(i);
        return arr;
    }

    // ── 核心低层槽位读写（内联 3 槽命中 L1 单缓存行，零装箱） ──

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool? GetTriBool(int shift)
    {
        uint bits = (_boolFlags >> shift) & 3u;
        return bits == 0u ? null : (bits == 2u);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetTriBool(int shift, bool? value)
    {
        uint mask = 3u << shift;
        uint encoded = value.HasValue ? (value.Value ? 2u : 1u) : 0u;
        _boolFlags = (_boolFlags & ~mask) | (encoded << shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private object? GetSlot(byte key)
    {
        if (_slot0Key == key) return _slot0;
        if (_slot1Key == key) return _slot1;
        if (_slot2Key == key) return _slot2;
        return _overflow != null ? GetOverflow(key) : null;
    }

    private object? GetOverflow(byte key)
    {
        var ov = _overflow!;
        for (int i = 0; i < ov.Length; i++)
        {
            if (ov[i].Key == key) return ov[i].Value;
        }
        return null;
    }

    private void SetSlot(byte key, object? value)
    {
        if (_slot0Key == key)
        {
            if (value == null) { _slot0Key = 0; _slot0 = null; }
            else _slot0 = value;
            return;
        }
        if (_slot1Key == key)
        {
            if (value == null) { _slot1Key = 0; _slot1 = null; }
            else _slot1 = value;
            return;
        }
        if (_slot2Key == key)
        {
            if (value == null) { _slot2Key = 0; _slot2 = null; }
            else _slot2 = value;
            return;
        }

        if (_overflow != null)
        {
            var ov = _overflow;
            int freeIdx = -1;
            for (int i = 0; i < ov.Length; i++)
            {
                byte k = ov[i].Key;
                if (k == key)
                {
                    if (value == null) { ov[i].Key = 0; ov[i].Value = null; }
                    else ov[i].Value = value;
                    return;
                }
                if (k == 0 && freeIdx < 0) freeIdx = i;
            }
            if (value == null) return;
            if (_slot0Key == 0) { _slot0Key = key; _slot0 = value; return; }
            if (_slot1Key == 0) { _slot1Key = key; _slot1 = value; return; }
            if (_slot2Key == 0) { _slot2Key = key; _slot2 = value; return; }
            if (freeIdx >= 0)
            {
                ov[freeIdx].Key = key;
                ov[freeIdx].Value = value;
                return;
            }
            int oldLen = ov.Length;
            int newLen = oldLen < 4 ? oldLen + 2 : oldLen + 4;
            Array.Resize(ref _overflow, newLen);
            _overflow[oldLen].Key = key;
            _overflow[oldLen].Value = value;
            return;
        }

        if (value == null) return;
        if (_slot0Key == 0) { _slot0Key = key; _slot0 = value; return; }
        if (_slot1Key == 0) { _slot1Key = key; _slot1 = value; return; }
        if (_slot2Key == 0) { _slot2Key = key; _slot2 = value; return; }

        _overflow = new SparseEntry[2];
        _overflow[0].Key = key;
        _overflow[0].Value = value;
    }

    internal void CompactOverflow()
    {
        var ov = _overflow;
        if (ov == null) return;
        int used = 0;
        for (int i = 0; i < ov.Length; i++)
        {
            if (ov[i].Key != 0) used++;
        }
        if (used == 0)
        {
            _overflow = null;
            return;
        }
        if (used == ov.Length) return;
        var trimmed = new SparseEntry[used];
        int w = 0;
        for (int i = 0; i < ov.Length; i++)
        {
            if (ov[i].Key != 0) trimmed[w++] = ov[i];
        }
        _overflow = trimmed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double? GetDoubleSlot(byte key)
    {
        if (_doubleKey == key) return _inlineDouble;
        return GetSlot(key) is double d ? d : null;
    }

    private void SetDoubleSlot(byte key, double? value)
    {
        if (!value.HasValue)
        {
            if (_doubleKey == key) { _doubleKey = 0; _inlineDouble = 0; }
            else SetSlot(key, null);
            return;
        }
        if (_doubleKey == key || _doubleKey == 0)
        {
            _doubleKey = key;
            _inlineDouble = value.Value;
            if (_slot0Key == key || _slot1Key == key || _slot2Key == key || _overflow != null)
                SetSlot(key, null);
            return;
        }
        SetSlot(key, value.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int? GetIntSlot(byte key)
    {
        if (_doubleKey == key) return (int)_inlineDouble;
        return GetSlot(key) is double d ? (int)d : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetIntSlot(byte key, int? value)
        => SetDoubleSlot(key, value.HasValue ? (double)value.Value : null);

    // ── 公共属性（与原版 100% 签名与语义兼容） ──

    [JsonPropertyName("$type")]
    public string Type
    {
        get => _type;
        set => _type = value ?? string.Empty;
    }

    // 通用引用/比较/操作字段
    public string? Id { get => GetSlot(KeyId) as string; set => SetSlot(KeyId, value); }
    public List<string>? Ids { get => GetSlot(KeyIds) as List<string>; set => SetSlot(KeyIds, value); }
    public double? MinValue { get => GetDoubleSlot(KeyMinValue); set => SetDoubleSlot(KeyMinValue, value); }
    public double? MaxValue { get => GetDoubleSlot(KeyMaxValue); set => SetDoubleSlot(KeyMaxValue, value); }
    public double? DefaultValue { get => GetDoubleSlot(KeyDefaultValue); set => SetDoubleSlot(KeyDefaultValue, value); }
    public double? Amount { get => GetDoubleSlot(KeyAmount); set => SetDoubleSlot(KeyAmount, value); }

    [JsonPropertyName("ComparisonValue")]
    public JsonElement? RawComparisonValueElement
    {
        get
        {
            if (GetSlot(KeyRawComparisonFallback) is JsonElement fb) return fb;
            if (GetDoubleSlot(KeyFixedComparisonValue) is double d) return JsonSerializer.SerializeToElement(d);
            if (GetSlot(KeyComparisonValueNode) is RuleNode n) return JsonSerializer.SerializeToElement(n, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNumberOrNode(value, KeyFixedComparisonValue, KeyComparisonValueNode, KeyRawComparisonFallback);
    }

    public double? ComparisonAmount { get => GetDoubleSlot(KeyComparisonAmount); set => SetDoubleSlot(KeyComparisonAmount, value); }

    /// <summary>P2-19：兼容官方 RuleNode 表达式与历史标量数值格式。</summary>
    [JsonPropertyName("CurrentValue")]
    public JsonElement? RawCurrentValueElement
    {
        get
        {
            if (GetSlot(KeyRawCurrentFallback) is JsonElement fb) return fb;
            if (GetDoubleSlot(KeyFixedCurrentValue) is double d) return JsonSerializer.SerializeToElement(d);
            if (GetSlot(KeyCurrentValueNode) is RuleNode n) return JsonSerializer.SerializeToElement(n, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNumberOrNode(value, KeyFixedCurrentValue, KeyCurrentValueNode, KeyRawCurrentFallback);
    }

    /// <summary>P2-19：兼容官方 RuleNode 表达式与历史标量数值格式。</summary>
    [JsonPropertyName("PreviousValue")]
    public JsonElement? RawPreviousValueElement
    {
        get
        {
            if (GetSlot(KeyRawPreviousFallback) is JsonElement fb) return fb;
            if (GetDoubleSlot(KeyFixedPreviousValue) is double d) return JsonSerializer.SerializeToElement(d);
            if (GetSlot(KeyPreviousValueNode) is RuleNode n) return JsonSerializer.SerializeToElement(n, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNumberOrNode(value, KeyFixedPreviousValue, KeyPreviousValueNode, KeyRawPreviousFallback);
    }

    [JsonIgnore]
    public double? CurrentValue
    {
        get => GetFixedCurrentValue();
        set
        {
            SetSlot(KeyCurrentValueNode, null);
            SetSlot(KeyRawCurrentFallback, null);
            SetDoubleSlot(KeyFixedCurrentValue, value);
        }
    }

    [JsonIgnore]
    public double? PreviousValue
    {
        get => GetFixedPreviousValue();
        set
        {
            SetSlot(KeyPreviousValueNode, null);
            SetSlot(KeyRawPreviousFallback, null);
            SetDoubleSlot(KeyFixedPreviousValue, value);
        }
    }

    /// <summary>P2-06：当 SelectionRequirements 以 JSON 数组提供多条选择前置条件时，保留原始条目列表。</summary>
    [JsonIgnore]
    public List<RuleNode>? CombinedSelectionRequirements
    {
        get => GetSlot(KeyCombinedSelectionRequirements) as List<RuleNode>;
        set => SetSlot(KeyCombinedSelectionRequirements, value);
    }

    public double? UpgradeChance { get => GetDoubleSlot(KeyUpgradeChance); set => SetDoubleSlot(KeyUpgradeChance, value); }
    public int? RandomWeight { get => GetIntSlot(KeyRandomWeight); set => SetIntSlot(KeyRandomWeight, value); }
    public int? CurrentDay { get => GetIntSlot(KeyCurrentDay); set => SetIntSlot(KeyCurrentDay, value); }
    public int? CurrentHour { get => GetIntSlot(KeyCurrentHour); set => SetIntSlot(KeyCurrentHour, value); }
    public int? DurationInMs { get => GetIntSlot(KeyDurationInMs); set => SetIntSlot(KeyDurationInMs, value); }

    public string? AttributeType { get => GetSlot(KeyAttributeType) as string; set => SetSlot(KeyAttributeType, value); }
    public string? CardAttributeType { get => GetSlot(KeyCardAttributeType) as string; set => SetSlot(KeyCardAttributeType, value); }
    public string? AttributeChanged { get => GetSlot(KeyAttributeChanged) as string; set => SetSlot(KeyAttributeChanged, value); }
    public string? Attribute { get => GetSlot(KeyAttribute) as string; set => SetSlot(KeyAttribute, value); }
    public string? AttributeOther { get => GetSlot(KeyAttributeOther) as string; set => SetSlot(KeyAttributeOther, value); }
    public string? PlayerAttributeType { get => GetSlot(KeyPlayerAttributeType) as string; set => SetSlot(KeyPlayerAttributeType, value); }
    public string? Operation { get => GetSlot(KeyOperation) as string; set => SetSlot(KeyOperation, value); }
    public string? ComparisonOperator { get => GetSlot(KeyComparisonOperator) as string; set => SetSlot(KeyComparisonOperator, value); }
    public string? Comparison { get => GetSlot(KeyComparison) as string; set => SetSlot(KeyComparison, value); }
    public string? Operator { get => GetSlot(KeyOperator) as string; set => SetSlot(KeyOperator, value); }
    public string? TargetSection { get => GetSlot(KeyTargetSection) as string; set => SetSlot(KeyTargetSection, value); }
    public string? TargetMode { get => GetSlot(KeyTargetMode) as string; set => SetSlot(KeyTargetMode, value); }
    public string? Origin { get => GetSlot(KeyOrigin) as string; set => SetSlot(KeyOrigin, value); }
    public string? DurationType { get => GetSlot(KeyDurationType) as string; set => SetSlot(KeyDurationType, value); }
    public string? ChangeType { get => GetSlot(KeyChangeType) as string; set => SetSlot(KeyChangeType, value); }
    public string? CombatOutcome { get => GetSlot(KeyCombatOutcome) as string; set => SetSlot(KeyCombatOutcome, value); }
    public string? CombatType { get => GetSlot(KeyCombatType) as string; set => SetSlot(KeyCombatType, value); }
    public string? SelectionMethod { get => GetSlot(KeySelectionMethod) as string; set => SetSlot(KeySelectionMethod, value); }
    public string? RerollType { get => GetSlot(KeyRerollType) as string; set => SetSlot(KeyRerollType, value); }
    public string? SpawnMode { get => GetSlot(KeySpawnMode) as string; set => SetSlot(KeySpawnMode, value); }
    public string? CardType { get => GetSlot(KeyCardType) as string; set => SetSlot(KeyCardType, value); }
    public string? Enchantment { get => GetSlot(KeyEnchantment) as string; set => SetSlot(KeyEnchantment, value); }
    public string? UpgradeToTier { get => GetSlot(KeyUpgradeToTier) as string; set => SetSlot(KeyUpgradeToTier, value); }
    public string? TargetTier { get => GetSlot(KeyTargetTier) as string; set => SetSlot(KeyTargetTier, value); }
    public string? MonsterTemplateId { get => GetSlot(KeyMonsterTemplateId) as string; set => SetSlot(KeyMonsterTemplateId, value); }
    public int? Level { get => GetIntSlot(KeyLevel); set => SetIntSlot(KeyLevel, value); }
    public int? NewLevel { get => GetIntSlot(KeyNewLevel); set => SetIntSlot(KeyNewLevel, value); }
    public string? OwnerComparison { get => GetSlot(KeyOwnerComparison) as string; set => SetSlot(KeyOwnerComparison, value); }
    public string? TriggerEffectOwner { get => GetSlot(KeyTriggerEffectOwner) as string; set => SetSlot(KeyTriggerEffectOwner, value); }
    public string? EncounterId { get => GetSlot(KeyEncounterId) as string; set => SetSlot(KeyEncounterId, value); }
    public string? GameMode { get => GetSlot(KeyGameMode) as string; set => SetSlot(KeyGameMode, value); }
    public string? Outcome { get => GetSlot(KeyOutcome) as string; set => SetSlot(KeyOutcome, value); }

    // Wave 4A #2：统一收口 RuleNode 属性名与比较运算符别名解析（官方主字段优先 + 兼容 Mod 常见别名 + 过滤空串）
    private static string? FirstNonEmpty(string? a, string? b, string? c = null, string? d = null)
    {
        if (!string.IsNullOrWhiteSpace(a)) return a;
        if (!string.IsNullOrWhiteSpace(b)) return b;
        if (!string.IsNullOrWhiteSpace(c)) return c;
        if (!string.IsNullOrWhiteSpace(d)) return d;
        return null;
    }

    public string ResolveCardAttributeName(string fallback, bool preferAttributeField = false)
        => (preferAttributeField
            ? FirstNonEmpty(Attribute, AttributeType, CardAttributeType, AttributeChanged)
            : FirstNonEmpty(AttributeType, CardAttributeType, Attribute, AttributeChanged)) ?? fallback;

    public string ResolvePlayerAttributeName(string fallback, bool preferAttributeField = false)
        => (preferAttributeField
            ? FirstNonEmpty(Attribute, AttributeType, PlayerAttributeType, AttributeChanged)
            : FirstNonEmpty(AttributeType, PlayerAttributeType, Attribute, AttributeChanged)) ?? fallback;

    public string ResolveCostCardAttributeName(string fallback = "Ammo")
        => FirstNonEmpty(CardAttributeType, AttributeType, Attribute, AttributeChanged) ?? fallback;

    public string ResolveCostPlayerAttributeName(string fallback = "Gold")
        => FirstNonEmpty(PlayerAttributeType, AttributeType, Attribute, AttributeChanged) ?? fallback;

    public string? ResolveAttributeChangedFilter(bool isPlayer = false)
        => isPlayer
            ? FirstNonEmpty(AttributeType, PlayerAttributeType, AttributeChanged, Attribute)
            : FirstNonEmpty(AttributeChanged, AttributeType, CardAttributeType, Attribute);

    public string? ResolveComparisonOperator(string? fallback = null, bool preferComparisonField = false)
        => (preferComparisonField
            ? FirstNonEmpty(Comparison, ComparisonOperator)
            : FirstNonEmpty(ComparisonOperator, Comparison)) ?? fallback;

    // 16 个 tri-state bool? 压缩于单个 uint _boolFlags（0 字节额外堆分配）
    public bool? IsNot { get => GetTriBool(0); set => SetTriBool(0, value); }
    public bool? ExcludeSelf { get => GetTriBool(2); set => SetTriBool(2, value); }
    public bool? IncludeOrigin { get => GetTriBool(4); set => SetTriBool(4, value); }
    public bool? IncludeCommon { get => GetTriBool(6); set => SetTriBool(6, value); }
    public bool? IsActive { get => GetTriBool(8); set => SetTriBool(8, value); }
    public bool? Distinct { get => GetTriBool(10); set => SetTriBool(10, value); }
    public bool? IsSameAsPlayerHero { get => GetTriBool(12); set => SetTriBool(12, value); }
    public bool? ExcludeFusion { get => GetTriBool(14); set => SetTriBool(14, value); }
    public bool? PreventOverride { get => GetTriBool(16); set => SetTriBool(16, value); }
    public bool? InheritEnchantment { get => GetTriBool(18); set => SetTriBool(18, value); }
    public bool? AllowDuplicates { get => GetTriBool(20); set => SetTriBool(20, value); }
    public bool? AllowPlayerDuplicates { get => GetTriBool(22); set => SetTriBool(22, value); }
    public bool? ForceNative { get => GetTriBool(24); set => SetTriBool(24, value); }
    public bool? IgnoreHero { get => GetTriBool(26); set => SetTriBool(26, value); }
    public bool? IgnoreTierTable { get => GetTriBool(28); set => SetTriBool(28, value); }
    public bool? Inherits { get => GetTriBool(30); set => SetTriBool(30, value); }

    public List<string>? Tags { get => GetSlot(KeyTags) as List<string>; set => SetSlot(KeyTags, value); }
    public List<string>? FilterTags { get => GetSlot(KeyFilterTags) as List<string>; set => SetSlot(KeyFilterTags, value); }
    public List<string>? HiddenTags { get => GetSlot(KeyHiddenTags) as List<string>; set => SetSlot(KeyHiddenTags, value); }
    public List<string>? Heroes { get => GetSlot(KeyHeroes) as List<string>; set => SetSlot(KeyHeroes, value); }
    public List<string>? Sizes { get => GetSlot(KeySizes) as List<string>; set => SetSlot(KeySizes, value); }
    public List<string>? Tiers { get => GetSlot(KeyTiers) as List<string>; set => SetSlot(KeyTiers, value); }
    public List<string>? Types { get => GetSlot(KeyTypes) as List<string>; set => SetSlot(KeyTypes, value); }
    public List<string>? States { get => GetSlot(KeyStates) as List<string>; set => SetSlot(KeyStates, value); }

    [JsonPropertyName("Enchantments")]
    public JsonElement? RawEnchantmentsElement
    {
        get
        {
            if (GetSlot(KeyRawEnchantmentsFallback) is JsonElement fb) return fb;
            if (GetSlot(KeyEnchantments) is List<(string Enchantment, double Weight)> list)
                return SerializeWeightedEnchantmentsToElement(list);
            return null;
        }
        set
        {
            SetSlot(KeyEnchantments, null);
            SetSlot(KeyRawEnchantmentsFallback, null);
            if (!value.HasValue || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                return;
            if (value.Value.ValueKind == JsonValueKind.Array)
            {
                var parsed = ParseWeightedEnchantmentsElement(value.Value);
                SetSlot(KeyEnchantments, parsed);
            }
            else
            {
                SetSlot(KeyRawEnchantmentsFallback, value.Value.Clone());
            }
        }
    }

    public List<string>? PlayModes { get => GetSlot(KeyPlayModes) as List<string>; set => SetSlot(KeyPlayModes, value); }
    public List<string>? GameModeIds { get => GetSlot(KeyGameModeIds) as List<string>; set => SetSlot(KeyGameModeIds, value); }
    public List<string>? EncounterIds { get => GetSlot(KeyEncounterIds) as List<string>; set => SetSlot(KeyEncounterIds, value); }

    public JsonElement? MusicNote
    {
        get
        {
            var raw = GetSlot(KeyMusicNote);
            if (raw == null) return null;
            if (raw is string s)
            {
                if (s.Length == 1)
                {
                    char ch = char.ToUpperInvariant(s[0]);
                    if (ch >= 'A' && ch <= 'G' && s[0] == ch)
                        return CachedMusicNoteLetterElements[ch - 'A'];
                }
                return JsonSerializer.SerializeToElement(s);
            }
            if (raw is int idx)
            {
                if (idx >= 0 && idx < 7)
                    return CachedMusicNoteDigitElements[idx];
                return JsonSerializer.SerializeToElement(idx);
            }
            if (raw is JsonElement je) return je;
            return null;
        }
        set
        {
            if (!value.HasValue || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                SetSlot(KeyMusicNote, null);
                return;
            }
            var el = value.Value;
            if (el.ValueKind == JsonValueKind.String)
                SetSlot(KeyMusicNote, el.GetString());
            else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
                SetSlot(KeyMusicNote, num);
            else
                SetSlot(KeyMusicNote, el.Clone());
        }
    }

    // 嵌套子节点
    [JsonPropertyName("Value")]
    public JsonElement? RawValueNode
    {
        get
        {
            if (GetSlot(KeyRawValueFallback) is JsonElement fb) return fb;
            if (GetDoubleSlot(KeyFixedNumericValue) is double d) return JsonSerializer.SerializeToElement(d);
            if (GetSlot(KeyValueNode) is RuleNode n) return JsonSerializer.SerializeToElement(n, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNumberOrNode(value, KeyFixedNumericValue, KeyValueNode, KeyRawValueFallback);
    }

    public RuleNode? ReferenceValue { get => GetSlot(KeyReferenceValue) as RuleNode; set => SetSlot(KeyReferenceValue, value); }
    public RuleNode? Target { get => GetSlot(KeyTarget) as RuleNode; set => SetSlot(KeyTarget, value); }
    public RuleNode? TargetPlayer { get => GetSlot(KeyTargetPlayer) as RuleNode; set => SetSlot(KeyTargetPlayer, value); }
    public RuleNode? TargetCount { get => GetSlot(KeyTargetCount) as RuleNode; set => SetSlot(KeyTargetCount, value); }
    public RuleNode? Source { get => GetSlot(KeySource) as RuleNode; set => SetSlot(KeySource, value); }
    public RuleNode? Subject { get => GetSlot(KeySubject) as RuleNode; set => SetSlot(KeySubject, value); }
    public RuleNode? SubjectOther { get => GetSlot(KeySubjectOther) as RuleNode; set => SetSlot(KeySubjectOther, value); }
    public RuleNode? Duration { get => GetSlot(KeyDuration) as RuleNode; set => SetSlot(KeyDuration, value); }
    public RuleNode? Cost { get => GetSlot(KeyCost) as RuleNode; set => SetSlot(KeyCost, value); }
    public RuleNode? Limit { get => GetSlot(KeyLimit) as RuleNode; set => SetSlot(KeyLimit, value); }
    public RuleNode? SpawnContext { get => GetSlot(KeySpawnContext) as RuleNode; set => SetSlot(KeySpawnContext, value); }

    [JsonPropertyName("Constraints")]
    public JsonElement? RawConstraintsElement
    {
        get
        {
            if (GetSlot(KeyRawConstraintsFallback) is JsonElement fb) return fb;
            if (GetSlot(KeySingleConstraint) is RuleNode single) return JsonSerializer.SerializeToElement(single, DefaultRuleJsonOptions);
            if (GetSlot(KeyConstraintList) is List<RuleNode> list) return JsonSerializer.SerializeToElement(list, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNodeOrList(value, KeySingleConstraint, KeyConstraintList, KeyRawConstraintsFallback);
    }

    public RuleNode? SelectionContextRules
    {
        get => GetSlot(KeySelectionContextRules) as RuleNode;
        set
        {
            SetSlot(KeySelectionContextRules, value);
            if (GetSlot(KeyCachedSelectionRules) != null)
                SetSlot(KeyCachedSelectionRules, null);
        }
    }

    public ValueModifierNode? Modifier { get => GetSlot(KeyModifier) as ValueModifierNode; set => SetSlot(KeyModifier, value); }

    // 集合子节点（保持名称与 JSON 一致）
    [JsonPropertyName("Conditions")]
    public JsonElement? RawConditionsElement
    {
        get
        {
            if (GetSlot(KeyRawConditionsFallback) is JsonElement fb) return fb;
            if (GetSlot(KeySingleCondition) is RuleNode single) return JsonSerializer.SerializeToElement(single, DefaultRuleJsonOptions);
            if (GetSlot(KeyConditionList) is List<RuleNode> list) return JsonSerializer.SerializeToElement(list, DefaultRuleJsonOptions);
            return null;
        }
        set => AssignPolymorphicNodeOrList(value, KeySingleCondition, KeyConditionList, KeyRawConditionsFallback);
    }

    public List<RuleNode>? Actions { get => GetSlot(KeyActions) as List<RuleNode>; set => SetSlot(KeyActions, value); }
    public List<RuleNode>? Triggers { get => GetSlot(KeyTriggers) as List<RuleNode>; set => SetSlot(KeyTriggers, value); }
    public List<RuleNode>? Groups { get => GetSlot(KeyGroups) as List<RuleNode>; set => SetSlot(KeyGroups, value); }
    public List<RuleNode>? Filters { get => GetSlot(KeyFilters) as List<RuleNode>; set => SetSlot(KeyFilters, value); }
    public List<RuleNode>? Behaviors { get => GetSlot(KeyBehaviors) as List<RuleNode>; set => SetSlot(KeyBehaviors, value); }
    public List<RuleNode>? Prerequisites { get => GetSlot(KeyPrerequisites) as List<RuleNode>; set => SetSlot(KeyPrerequisites, value); }
    public int? SpawnCount { get => GetIntSlot(KeySpawnCount); set => SetIntSlot(KeySpawnCount, value); }
    public Dictionary<string, AbilityDefinition>? Abilities { get => GetSlot(KeyAbilities) as Dictionary<string, AbilityDefinition>; set => SetSlot(KeyAbilities, value); }

    /// <summary>生成或动作附带的初始属性值映射（如 TActionGameSpawnCards 的 {"Tiny": TFixedValue(1.0)}）。</summary>
    public Dictionary<string, RuleNode?>? Attributes { get => GetSlot(KeyAttributes) as Dictionary<string, RuleNode?>; set => SetSlot(KeyAttributes, value); }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData
    {
        get => GetSlot(KeyExtensionData) as Dictionary<string, JsonElement>;
        set => SetSlot(KeyExtensionData, value);
    }

    // ── 供单遍 Converter 与预编译使用的内部直写辅助 ──

    internal void SetFixedNumericValue(double value)
    {
        SetSlot(KeyValueNode, null);
        SetSlot(KeyRawValueFallback, null);
        SetDoubleSlot(KeyFixedNumericValue, value);
    }

    internal void SetCompiledValueNode(RuleNode? value)
    {
        SetDoubleSlot(KeyFixedNumericValue, null);
        SetSlot(KeyRawValueFallback, null);
        SetSlot(KeyValueNode, value);
    }

    internal void SetRawValueFallback(JsonElement element)
    {
        SetDoubleSlot(KeyFixedNumericValue, null);
        SetSlot(KeyValueNode, null);
        SetSlot(KeyRawValueFallback, element);
    }

    internal void SetFixedComparisonValue(double value)
    {
        SetSlot(KeyComparisonValueNode, null);
        SetSlot(KeyRawComparisonFallback, null);
        SetDoubleSlot(KeyFixedComparisonValue, value);
    }

    internal void SetCompiledComparisonValueNode(RuleNode? value)
    {
        SetDoubleSlot(KeyFixedComparisonValue, null);
        SetSlot(KeyRawComparisonFallback, null);
        SetSlot(KeyComparisonValueNode, value);
    }

    internal void SetRawComparisonFallback(JsonElement element)
    {
        SetDoubleSlot(KeyFixedComparisonValue, null);
        SetSlot(KeyComparisonValueNode, null);
        SetSlot(KeyRawComparisonFallback, element);
    }

    internal void SetFixedCurrentValue(double value)
    {
        SetSlot(KeyCurrentValueNode, null);
        SetSlot(KeyRawCurrentFallback, null);
        SetDoubleSlot(KeyFixedCurrentValue, value);
    }

    internal void SetCompiledCurrentValueNode(RuleNode? value)
    {
        SetDoubleSlot(KeyFixedCurrentValue, null);
        SetSlot(KeyRawCurrentFallback, null);
        SetSlot(KeyCurrentValueNode, value);
    }

    internal void SetRawCurrentFallback(JsonElement element)
    {
        SetDoubleSlot(KeyFixedCurrentValue, null);
        SetSlot(KeyCurrentValueNode, null);
        SetSlot(KeyRawCurrentFallback, element);
    }

    internal void SetFixedPreviousValue(double value)
    {
        SetSlot(KeyPreviousValueNode, null);
        SetSlot(KeyRawPreviousFallback, null);
        SetDoubleSlot(KeyFixedPreviousValue, value);
    }

    internal void SetCompiledPreviousValueNode(RuleNode? value)
    {
        SetDoubleSlot(KeyFixedPreviousValue, null);
        SetSlot(KeyRawPreviousFallback, null);
        SetSlot(KeyPreviousValueNode, value);
    }

    internal void SetRawPreviousFallback(JsonElement element)
    {
        SetDoubleSlot(KeyFixedPreviousValue, null);
        SetSlot(KeyPreviousValueNode, null);
        SetSlot(KeyRawPreviousFallback, element);
    }

    internal void SetCompiledSingleCondition(RuleNode? value)
    {
        SetSlot(KeyConditionList, null);
        SetSlot(KeyRawConditionsFallback, null);
        SetSlot(KeySingleCondition, value);
    }

    internal void SetCompiledConditionList(List<RuleNode>? value)
    {
        SetSlot(KeySingleCondition, null);
        SetSlot(KeyRawConditionsFallback, null);
        SetSlot(KeyConditionList, value);
    }

    internal void SetRawConditionsFallback(JsonElement element)
    {
        SetSlot(KeySingleCondition, null);
        SetSlot(KeyConditionList, null);
        SetSlot(KeyRawConditionsFallback, element);
    }

    internal void SetCompiledSingleConstraint(RuleNode? value)
    {
        SetSlot(KeyConstraintList, null);
        SetSlot(KeyRawConstraintsFallback, null);
        SetSlot(KeySingleConstraint, value);
    }

    internal void SetCompiledConstraintList(List<RuleNode>? value)
    {
        SetSlot(KeySingleConstraint, null);
        SetSlot(KeyRawConstraintsFallback, null);
        SetSlot(KeyConstraintList, value);
    }

    internal void SetRawConstraintsFallback(JsonElement element)
    {
        SetSlot(KeySingleConstraint, null);
        SetSlot(KeyConstraintList, null);
        SetSlot(KeyRawConstraintsFallback, element);
    }

    internal void SetCompiledEnchantments(List<(string Enchantment, double Weight)>? value)
    {
        SetSlot(KeyRawEnchantmentsFallback, null);
        SetSlot(KeyEnchantments, value);
    }

    internal void SetRawEnchantmentsFallback(JsonElement element)
    {
        SetSlot(KeyEnchantments, null);
        SetSlot(KeyRawEnchantmentsFallback, element);
    }

    internal void SetMusicNoteDirect(object? raw) => SetSlot(KeyMusicNote, raw);

    internal object? GetRawMusicNoteDirect() => GetSlot(KeyMusicNote);

    internal bool TryGetCompiledValue(out double fixedNum, out RuleNode? nodeVal, out JsonElement? fallback)
    {
        if (GetDoubleSlot(KeyFixedNumericValue) is double d) { fixedNum = d; nodeVal = null; fallback = null; return true; }
        if (GetSlot(KeyValueNode) is RuleNode n) { fixedNum = 0; nodeVal = n; fallback = null; return true; }
        if (GetSlot(KeyRawValueFallback) is JsonElement fb) { fixedNum = 0; nodeVal = null; fallback = fb; return true; }
        fixedNum = 0; nodeVal = null; fallback = null; return false;
    }

    internal bool TryGetCompiledComparisonValue(out double fixedNum, out RuleNode? nodeVal, out JsonElement? fallback)
    {
        if (GetDoubleSlot(KeyFixedComparisonValue) is double d) { fixedNum = d; nodeVal = null; fallback = null; return true; }
        if (GetSlot(KeyComparisonValueNode) is RuleNode n) { fixedNum = 0; nodeVal = n; fallback = null; return true; }
        if (GetSlot(KeyRawComparisonFallback) is JsonElement fb) { fixedNum = 0; nodeVal = null; fallback = fb; return true; }
        fixedNum = 0; nodeVal = null; fallback = null; return false;
    }

    internal bool TryGetCompiledCurrentValue(out double fixedNum, out RuleNode? nodeVal, out JsonElement? fallback)
    {
        if (GetDoubleSlot(KeyFixedCurrentValue) is double d) { fixedNum = d; nodeVal = null; fallback = null; return true; }
        if (GetSlot(KeyCurrentValueNode) is RuleNode n) { fixedNum = 0; nodeVal = n; fallback = null; return true; }
        if (GetSlot(KeyRawCurrentFallback) is JsonElement fb) { fixedNum = 0; nodeVal = null; fallback = fb; return true; }
        fixedNum = 0; nodeVal = null; fallback = null; return false;
    }

    internal bool TryGetCompiledPreviousValue(out double fixedNum, out RuleNode? nodeVal, out JsonElement? fallback)
    {
        if (GetDoubleSlot(KeyFixedPreviousValue) is double d) { fixedNum = d; nodeVal = null; fallback = null; return true; }
        if (GetSlot(KeyPreviousValueNode) is RuleNode n) { fixedNum = 0; nodeVal = n; fallback = null; return true; }
        if (GetSlot(KeyRawPreviousFallback) is JsonElement fb) { fixedNum = 0; nodeVal = null; fallback = fb; return true; }
        fixedNum = 0; nodeVal = null; fallback = null; return false;
    }

    internal bool TryGetCompiledConditions(out RuleNode? single, out List<RuleNode>? list, out JsonElement? fallback)
    {
        if (GetSlot(KeySingleCondition) is RuleNode s) { single = s; list = null; fallback = null; return true; }
        if (GetSlot(KeyConditionList) is List<RuleNode> l) { single = null; list = l; fallback = null; return true; }
        if (GetSlot(KeyRawConditionsFallback) is JsonElement fb) { single = null; list = null; fallback = fb; return true; }
        single = null; list = null; fallback = null; return false;
    }

    internal bool TryGetCompiledConstraints(out RuleNode? single, out List<RuleNode>? list, out JsonElement? fallback)
    {
        if (GetSlot(KeySingleConstraint) is RuleNode s) { single = s; list = null; fallback = null; return true; }
        if (GetSlot(KeyConstraintList) is List<RuleNode> l) { single = null; list = l; fallback = null; return true; }
        if (GetSlot(KeyRawConstraintsFallback) is JsonElement fb) { single = null; list = null; fallback = fb; return true; }
        single = null; list = null; fallback = null; return false;
    }

    internal bool TryGetCompiledEnchantments(out List<(string Enchantment, double Weight)>? list, out JsonElement? fallback)
    {
        if (GetSlot(KeyEnchantments) is List<(string Enchantment, double Weight)> l) { list = l; fallback = null; return true; }
        if (GetSlot(KeyRawEnchantmentsFallback) is JsonElement fb) { list = null; fallback = fb; return true; }
        list = null; fallback = null; return false;
    }

    internal void PrecompileSelectionRulesCache()
    {
        var currentNode = SelectionContextRules;
        if (currentNode == null) return;
        var parsed = ParseSelectionRulesNode(currentNode);
        SetSlot(KeyCachedSelectionRules, new SelectionRulesCacheEntry(currentNode, parsed));
    }

    /// <summary>P0：供外置手写节点在预编译阶段回收非必要兜底并压缩稀疏表。</summary>
    internal void FinalizePrecompile()
    {
        if (SelectionContextRules != null && GetSlot(KeyCachedSelectionRules) == null)
            PrecompileSelectionRulesCache();
        CompactOverflow();
    }

    private void AssignPolymorphicNumberOrNode(JsonElement? value, byte doubleKey, byte nodeKey, byte fallbackKey)
    {
        SetDoubleSlot(doubleKey, null);
        SetSlot(nodeKey, null);
        SetSlot(fallbackKey, null);

        if (!value.HasValue || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return;

        var el = value.Value;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d))
        {
            SetDoubleSlot(doubleKey, d);
            return;
        }
        if (el.ValueKind == JsonValueKind.Object)
        {
            var parsed = el.Deserialize<RuleNode>(DefaultRuleJsonOptions);
            SetSlot(nodeKey, parsed);
            return;
        }
        SetSlot(fallbackKey, el.Clone());
    }

    private void AssignPolymorphicNodeOrList(JsonElement? value, byte singleKey, byte listKey, byte fallbackKey)
    {
        SetSlot(singleKey, null);
        SetSlot(listKey, null);
        SetSlot(fallbackKey, null);

        if (!value.HasValue || value.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return;

        var el = value.Value;
        if (el.ValueKind == JsonValueKind.Object)
        {
            var parsed = el.Deserialize<RuleNode>(DefaultRuleJsonOptions);
            SetSlot(singleKey, parsed);
            return;
        }
        if (el.ValueKind == JsonValueKind.Array)
        {
            var parsed = el.Deserialize<List<RuleNode>>(DefaultRuleJsonOptions) ?? new List<RuleNode>(0);
            SetSlot(listKey, parsed);
            return;
        }
        SetSlot(fallbackKey, el.Clone());
    }

    private static List<(string Enchantment, double Weight)> ParseWeightedEnchantmentsElement(JsonElement el)
    {
        var list = new List<(string, double)>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var name = item.GetString();
                if (!string.IsNullOrEmpty(name)) list.Add((name, 1.0));
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                var name = item.TryGetProperty("Enchantment", out var en) ? en.GetString() : null;
                var weight = item.TryGetProperty("Weight", out var wt) && wt.TryGetDouble(out var w) ? w : 1.0;
                if (!string.IsNullOrEmpty(name)) list.Add((name, weight));
            }
        }
        list.TrimExcess();
        return list;
    }

    private static JsonElement SerializeWeightedEnchantmentsToElement(List<(string Enchantment, double Weight)> list)
    {
        using var ms = new MemoryStream(Math.Max(64, list.Count * 40));
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteWeightedEnchantments(writer, list);
        }
        using var doc = JsonDocument.Parse(ms.GetBuffer().AsMemory(0, (int)ms.Length));
        return doc.RootElement.Clone();
    }

    internal static void WriteWeightedEnchantments(Utf8JsonWriter writer, List<(string Enchantment, double Weight)> list)
    {
        writer.WriteStartArray();
        for (int i = 0; i < list.Count; i++)
        {
            writer.WriteStartObject();
            writer.WriteString("Enchantment"u8, list[i].Enchantment);
            writer.WriteNumber("Weight"u8, list[i].Weight);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    // ── 高性能无锁只读访问器（编译态直接 O(1) 返回，零 JsonElement 与零 Volatile 开销） ──

    /// <summary>P2-19：若 CurrentValue 直接为数字或 TFixedValue 节点则返回数值，否则返回 null。</summary>
    public double? GetFixedCurrentValue()
        => GetFixedNumericFromPolymorphic(KeyFixedCurrentValue, KeyCurrentValueNode);

    /// <summary>P2-19：若 PreviousValue 直接为数字或 TFixedValue 节点则返回数值，否则返回 null。</summary>
    public double? GetFixedPreviousValue()
        => GetFixedNumericFromPolymorphic(KeyFixedPreviousValue, KeyPreviousValueNode);

    private double? GetFixedNumericFromPolymorphic(byte doubleKey, byte nodeKey)
    {
        if (GetDoubleSlot(doubleKey) is double d) return d;
        if (GetSlot(nodeKey) is RuleNode cn
            && (string.IsNullOrEmpty(cn.Type) || string.Equals(cn.Type, "TFixedValue", StringComparison.OrdinalIgnoreCase)))
        {
            return cn.GetFixedNumericValue();
        }
        return null;
    }

    /// <summary>P2-19：当 CurrentValue 为嵌套 RuleNode 对象时直接返回已编译节点。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetCurrentValueNode(JsonSerializerOptions options)
        => GetSlot(KeyCurrentValueNode) as RuleNode;

    /// <summary>P2-19：当 PreviousValue 为嵌套 RuleNode 对象时直接返回已编译节点。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetPreviousValueNode(JsonSerializerOptions options)
        => GetSlot(KeyPreviousValueNode) as RuleNode;

    /// <summary>
    /// 若该节点的 Value 属性是数字（TFixedValue.Value）则直接返回数值；若为嵌套 RuleNode 则返回 null。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double? GetFixedNumericValue()
        => GetDoubleSlot(KeyFixedNumericValue);

    /// <summary>
    /// 若 ComparisonValue 直接是数字则返回数值；若为对象表达式则返回 null。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double? GetFixedComparisonValue()
        => GetDoubleSlot(KeyFixedComparisonValue);

    /// <summary>
    /// 当节点上的 ComparisonValue 字段是一个嵌套的 RuleNode（如 TFixedValue / TReferenceValue*）时直接返回已编译节点。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetComparisonValueNode(JsonSerializerOptions options)
        => GetSlot(KeyComparisonValueNode) as RuleNode;

    /// <summary>
    /// 当节点上的 Value 字段本身是一个嵌套的 Value 计算节点（例如 TFixedValue / TReferenceValue*）时直接返回已编译节点。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetValueNode(JsonSerializerOptions options)
        => GetSlot(KeyValueNode) as RuleNode;

    /// <summary>
    /// 统一提取单个条件对象（例如 Target.Conditions 是单对象）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetSingleCondition(JsonSerializerOptions options)
        => GetSlot(KeySingleCondition) as RuleNode;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public List<RuleNode> GetConditionList(JsonSerializerOptions options)
    {
        if (GetSlot(KeyConditionList) is List<RuleNode> list) return list;
        if (GetSlot(KeySingleCondition) is RuleNode single) return [single];
        return EmptyRuleNodeList;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public RuleNode? GetSingleConstraint(JsonSerializerOptions options)
        => GetSlot(KeySingleConstraint) as RuleNode;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public List<RuleNode> GetConstraintList(JsonSerializerOptions options)
    {
        if (GetSlot(KeyConstraintList) is List<RuleNode> list) return list;
        if (GetSlot(KeySingleConstraint) is RuleNode single) return [single];
        return EmptyRuleNodeList;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public List<(string Enchantment, double Weight)> GetWeightedEnchantments()
        => GetSlot(KeyEnchantments) as List<(string Enchantment, double Weight)> ?? EmptyEnchantments;

    /// <summary>
    /// P0-01：强类型延迟解析 <see cref="SelectionContextRules"/> 并返回独立深拷贝，
    /// 保留 <see cref="SelectionContextRules"/> 的原始 <see cref="RuleNode"/> 形态与 <see cref="ExtensionData"/> 兼容性，
    /// 同时确保消费方修改绝不污染全局共享模板缓存。
    /// </summary>
    [JsonIgnore]
    public SelectionRulesData? ParsedSelectionContextRules => GetSelectionContextRulesData();

    /// <summary>
    /// P0-01：从 <see cref="SelectionContextRules"/> 的 <see cref="ExtensionData"/> 线程安全解析官方全部 7 项选择规则字段，
    /// 每次调用均返回独立深拷贝（<see cref="SelectionRulesData.Clone"/>）。
    /// </summary>
    public SelectionRulesData? GetSelectionContextRulesData()
    {
        var currentNode = SelectionContextRules;
        if (currentNode == null) return null;

        if (GetSlot(KeyCachedSelectionRules) is SelectionRulesCacheEntry precompiled
            && ReferenceEquals(precompiled.Source, currentNode))
        {
            return precompiled.Data?.Clone();
        }

        if (RuntimeSelectionRulesCache.TryGetValue(this, out var cached)
            && ReferenceEquals(cached.Source, currentNode))
        {
            return cached.Data?.Clone();
        }

        var parsed = ParseSelectionRulesNode(currentNode);
        RuntimeSelectionRulesCache.AddOrUpdate(this, new SelectionRulesCacheEntry(currentNode, parsed));
        return parsed.Clone();
    }

    /// <summary>
    /// P0-01：将强类型 <see cref="SelectionRulesData"/> 构造为携带完整 <see cref="ExtensionData"/> 的 <see cref="RuleNode"/>，
    /// 与直接读取 <see cref="ExtensionData"/> 的遗留调用方 100% 互通。
    /// </summary>
    public static RuleNode FromSelectionRulesData(SelectionRulesData rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var ext = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["CanSelectMultiple"] = JsonSerializer.SerializeToElement(rules.CanSelectMultiple),
            ["SelectionIsFree"] = JsonSerializer.SerializeToElement(rules.SelectionIsFree),
            ["CanExit"] = JsonSerializer.SerializeToElement(rules.CanExit),
            ["WillAutoSellOnExit"] = JsonSerializer.SerializeToElement(rules.WillAutoSellOnExit)
        };
        if (rules.MaxSelections.HasValue)
            ext["MaxSelections"] = JsonSerializer.SerializeToElement(rules.MaxSelections.Value);
        if (rules.NextEncounterOnExit.HasValue
            && rules.NextEncounterOnExit.Value.ValueKind != JsonValueKind.Null
            && rules.NextEncounterOnExit.Value.ValueKind != JsonValueKind.Undefined)
        {
            ext["NextEncounterOnExit"] = rules.NextEncounterOnExit.Value.Clone();
        }
        if (rules.RerollRules != null)
            ext["RerollRules"] = JsonSerializer.SerializeToElement(rules.RerollRules, SelectionRulesJsonOptions);

        return new RuleNode { ExtensionData = ext };
    }

    private static SelectionRulesData ParseSelectionRulesNode(RuleNode node)
    {
        var data = new SelectionRulesData();
        if (node.ExtensionData == null || node.ExtensionData.Count == 0)
            return data;

        foreach (var (key, el) in node.ExtensionData)
        {
            if (string.Equals(key, "CanSelectMultiple", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.True) data.CanSelectMultiple = true;
                else if (el.ValueKind == JsonValueKind.False) data.CanSelectMultiple = false;
            }
            else if (string.Equals(key, "SelectionIsFree", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.True) data.SelectionIsFree = true;
                else if (el.ValueKind == JsonValueKind.False) data.SelectionIsFree = false;
            }
            else if (string.Equals(key, "CanExit", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.True) data.CanExit = true;
                else if (el.ValueKind == JsonValueKind.False) data.CanExit = false;
            }
            else if (string.Equals(key, "WillAutoSellOnExit", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.True) data.WillAutoSellOnExit = true;
                else if (el.ValueKind == JsonValueKind.False) data.WillAutoSellOnExit = false;
            }
            else if (string.Equals(key, "MaxSelections", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int maxSel))
                    data.MaxSelections = maxSel;
            }
            else if (string.Equals(key, "NextEncounterOnExit", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined)
                    data.NextEncounterOnExit = el.Clone();
            }
            else if (string.Equals(key, "RerollRules", StringComparison.OrdinalIgnoreCase))
            {
                if (el.ValueKind == JsonValueKind.Object)
                    data.RerollRules = el.Deserialize<RerollRulesData>(SelectionRulesJsonOptions);
            }
        }
        return data;
    }
}

/// <summary>
/// 高性能单遍流式 <see cref="RuleNode"/> JSON 转换器：
/// 直接从 <see cref="Utf8JsonReader"/> 物化全部强类型与多态字段（消除 75,000+ 中间 JsonDocument 与三遍解析），
/// 并在加载会话内进行 UTF-8 零分配字符串去重及单遍 $type 审计登记。
/// </summary>
public sealed class RuleNodeJsonConverter : JsonConverter<RuleNode>
{
    /// <summary>单次加载期共享的 UTF-8 零分配短字符串去重池（加载完成后随作用域释放，零常驻开销）。</summary>
    internal sealed class LoadSession
    {
        private struct Entry
        {
            public uint Hash;
            public byte[]? Bytes;
            public string? Value;
        }

        private const int TableMask = 4095; // 4096 槽位，容纳上限 2400 条（覆盖全部 830 个常见规则值与标签）
        private const int MaxEntries = 2400;
        private const int MaxInternUtf8Bytes = 64;

        private readonly Entry[] _entries = new Entry[TableMask + 1];
        private int _count;

        public readonly HashSet<string>? ObservedTypes;
        public readonly HashSet<string>? UnknownTypes;

        public LoadSession(HashSet<string>? observedTypes, HashSet<string>? unknownTypes)
        {
            ObservedTypes = observedTypes;
            UnknownTypes = unknownTypes;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void RecordType(string? typeName)
        {
            if (ObservedTypes == null || string.IsNullOrEmpty(typeName)) return;
            if (ObservedTypes.Add(typeName) && UnknownTypes != null && !RuleTypeRegistry.KnownTypes.Contains(typeName))
                UnknownTypes.Add(typeName);
        }

        public string InternUtf8(ReadOnlySpan<byte> utf8)
        {
            if (utf8.IsEmpty) return string.Empty;
            if (utf8.Length > MaxInternUtf8Bytes)
                return Encoding.UTF8.GetString(utf8);

            uint hash = 2166136261u;
            for (int i = 0; i < utf8.Length; i++)
                hash = (hash ^ utf8[i]) * 16777619u;
            if (hash == 0) hash = 1;

            int idx = (int)(hash & TableMask);
            for (int probe = 0; probe < 16; probe++)
            {
                ref var e = ref _entries[(idx + probe) & TableMask];
                if (e.Hash == 0)
                {
                    string created = Encoding.UTF8.GetString(utf8);
                    if (_count < MaxEntries)
                    {
                        e.Hash = hash;
                        e.Bytes = utf8.ToArray();
                        e.Value = created;
                        _count++;
                    }
                    return created;
                }
                if (e.Hash == hash && e.Bytes!.AsSpan().SequenceEqual(utf8))
                {
                    return e.Value!;
                }
            }
            return Encoding.UTF8.GetString(utf8);
        }

        public string InternString(string s)
        {
            if (s.Length == 0 || s.Length > MaxInternUtf8Bytes) return s;
            int maxBytes = Encoding.UTF8.GetMaxByteCount(s.Length);
            if (maxBytes > MaxInternUtf8Bytes * 3) return s;
            Span<byte> buf = stackalloc byte[maxBytes];
            int written = Encoding.UTF8.GetBytes(s, buf);
            return written <= MaxInternUtf8Bytes ? InternUtf8(buf.Slice(0, written)) : s;
        }
    }

    [ThreadStatic]
    private static LoadSession? t_loadSession;

    [ThreadStatic]
    private static List<string>? t_stringListScratch;

    internal static LoadSessionScope BeginLoadSession(HashSet<string>? observedTypes, HashSet<string>? unknownTypes)
    {
        var prev = t_loadSession;
        t_loadSession = new LoadSession(observedTypes, unknownTypes);
        return new LoadSessionScope(prev);
    }

    internal readonly struct LoadSessionScope(LoadSession? previous) : IDisposable
    {
        public void Dispose() => t_loadSession = previous;
    }

    public override RuleNode? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        return ReadNode(ref reader, options, t_loadSession);
    }

    private static RuleNode ReadNode(ref Utf8JsonReader reader, JsonSerializerOptions options, LoadSession? session)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Expected StartObject for RuleNode, got {reader.TokenType}.");

        var node = new RuleNode();
        Dictionary<string, JsonElement>? extData = null;
        Span<byte> escapedPropBuf = stackalloc byte[64];

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (extData != null) node.ExtensionData = extData;
                if (node.SelectionContextRules != null) node.PrecompileSelectionRulesCache();
                node.CompactOverflow();
                return node;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException($"Expected PropertyName in RuleNode, got {reader.TokenType}.");

            // 快速 ASCII UTF-8 属性名匹配（零 string 分配覆盖全部 100+ 已知属性）
            if (!reader.HasValueSequence && !reader.ValueIsEscaped)
            {
                ReadOnlySpan<byte> prop = reader.ValueSpan;
                if (!reader.Read())
                    throw new JsonException("Unexpected end of JSON inside RuleNode.");

                if (TryReadKnownProperty(prop, ref reader, node, options, session))
                    continue;

                // 未知字段落入 ExtensionData（此时才解码属性名）
                string extName = Encoding.UTF8.GetString(prop);
                extData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                extData[extName] = JsonElement.ParseValue(ref reader);
            }
            else
            {
                string propName = reader.GetString()!;
                if (!reader.Read())
                    throw new JsonException("Unexpected end of JSON inside RuleNode.");

                bool matched = false;
                if (propName.Length <= 64 && Encoding.UTF8.TryGetBytes(propName, escapedPropBuf, out int len))
                    matched = TryReadKnownProperty(escapedPropBuf.Slice(0, len), ref reader, node, options, session);

                if (!matched)
                {
                    extData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    extData[propName] = JsonElement.ParseValue(ref reader);
                }
            }
        }

        throw new JsonException("Unexpected end of JSON while reading RuleNode.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Eq(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        // 两者长度已由外层 switch 保证一致，执行纯 ASCII 大小写无关比较
        for (int i = 0; i < actual.Length; i++)
        {
            byte a = actual[i];
            byte b = expected[i];
            if (a == b) continue;
            if ((uint)(a - 'A') <= ('Z' - 'A')) a |= 0x20;
            if ((uint)(b - 'A') <= ('Z' - 'A')) b |= 0x20;
            if (a != b) return false;
        }
        return true;
    }

    private static bool TryReadKnownProperty(
        scoped ReadOnlySpan<byte> prop,
        ref Utf8JsonReader reader,
        RuleNode node,
        JsonSerializerOptions options,
        LoadSession? session)
    {
        switch (prop.Length)
        {
            case 2:
                if (Eq(prop, "Id"u8)) { node.Id = ReadNullableString(ref reader, session); return true; }
                return false;

            case 3:
                if (Eq(prop, "Ids"u8)) { node.Ids = ReadStringList(ref reader, session); return true; }
                return false;

            case 4:
                if (Eq(prop, "Tags"u8)) { node.Tags = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Cost"u8)) { node.Cost = ReadNullableNode(ref reader, options, session); return true; }
                return false;

            case 5:
                if (Eq(prop, "$type"u8))
                {
                    string t = ReadNullableString(ref reader, session) ?? string.Empty;
                    node.Type = t;
                    session?.RecordType(t);
                    return true;
                }
                if (Eq(prop, "Value"u8)) { ReadValueField(ref reader, node, options, session); return true; }
                if (Eq(prop, "IsNot"u8)) { node.IsNot = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "Limit"u8)) { node.Limit = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "Sizes"u8)) { node.Sizes = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Tiers"u8)) { node.Tiers = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Types"u8)) { node.Types = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Level"u8)) { node.Level = ReadNullableInt(ref reader); return true; }
                return false;

            case 6:
                if (Eq(prop, "Target"u8)) { node.Target = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "Amount"u8)) { node.Amount = ReadNullableDouble(ref reader); return true; }
                if (Eq(prop, "Groups"u8)) { node.Groups = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "Origin"u8)) { node.Origin = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Heroes"u8)) { node.Heroes = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Source"u8)) { node.Source = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "States"u8)) { node.States = ReadStringList(ref reader, session); return true; }
                return false;

            case 7:
                if (Eq(prop, "Subject"u8)) { node.Subject = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "Filters"u8)) { node.Filters = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "Actions"u8)) { node.Actions = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "Outcome"u8)) { node.Outcome = ReadNullableString(ref reader, session); return true; }
                return false;

            case 8:
                if (Eq(prop, "Operator"u8)) { node.Operator = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Modifier"u8)) { node.Modifier = ReadNullableModifier(ref reader, options, session); return true; }
                if (Eq(prop, "Duration"u8)) { node.Duration = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "Inherits"u8)) { node.Inherits = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "CardType"u8)) { node.CardType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Triggers"u8)) { node.Triggers = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "MinValue"u8)) { node.MinValue = ReadNullableDouble(ref reader); return true; }
                if (Eq(prop, "MaxValue"u8)) { node.MaxValue = ReadNullableDouble(ref reader); return true; }
                if (Eq(prop, "Distinct"u8)) { node.Distinct = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "NewLevel"u8)) { node.NewLevel = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "GameMode"u8)) { node.GameMode = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "IsActive"u8)) { node.IsActive = ReadNullableBool(ref reader); return true; }
                return false;

            case 9:
                if (Eq(prop, "Operation"u8)) { node.Operation = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Attribute"u8)) { node.Attribute = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Behaviors"u8)) { node.Behaviors = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "MusicNote"u8)) { ReadMusicNoteField(ref reader, node, session); return true; }
                if (Eq(prop, "SpawnMode"u8)) { node.SpawnMode = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "PlayModes"u8)) { node.PlayModes = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "Abilities"u8)) { node.Abilities = reader.TokenType == JsonTokenType.Null ? null : JsonSerializer.Deserialize<Dictionary<string, AbilityDefinition>>(ref reader, options); return true; }
                return false;

            case 10:
                if (Eq(prop, "Conditions"u8)) { ReadConditionsField(ref reader, node, options, session); return true; }
                if (Eq(prop, "TargetMode"u8)) { node.TargetMode = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Comparison"u8)) { node.Comparison = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "HiddenTags"u8)) { node.HiddenTags = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "IgnoreHero"u8)) { node.IgnoreHero = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "CurrentDay"u8)) { node.CurrentDay = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "ChangeType"u8)) { node.ChangeType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "Attributes"u8)) { node.Attributes = ReadRuleNodeDictionary(ref reader, options, session); return true; }
                if (Eq(prop, "CombatType"u8)) { node.CombatType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "RerollType"u8)) { node.RerollType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "SpawnCount"u8)) { node.SpawnCount = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "TargetTier"u8)) { node.TargetTier = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "FilterTags"u8)) { node.FilterTags = ReadStringList(ref reader, session); return true; }
                return false;

            case 11:
                if (Eq(prop, "ExcludeSelf"u8)) { node.ExcludeSelf = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "Constraints"u8)) { ReadConstraintsField(ref reader, node, options, session); return true; }
                if (Eq(prop, "Enchantment"u8)) { node.Enchantment = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "TargetCount"u8)) { node.TargetCount = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "CurrentHour"u8)) { node.CurrentHour = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "ForceNative"u8)) { node.ForceNative = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "EncounterId"u8)) { node.EncounterId = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "GameModeIds"u8)) { node.GameModeIds = ReadStringList(ref reader, session); return true; }
                return false;

            case 12:
                if (Eq(prop, "RandomWeight"u8)) { node.RandomWeight = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "DefaultValue"u8)) { node.DefaultValue = ReadNullableDouble(ref reader); return true; }
                if (Eq(prop, "Enchantments"u8)) { ReadEnchantmentsField(ref reader, node, session); return true; }
                if (Eq(prop, "SpawnContext"u8)) { node.SpawnContext = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "TargetPlayer"u8)) { node.TargetPlayer = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "DurationType"u8)) { node.DurationType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "DurationInMs"u8)) { node.DurationInMs = ReadNullableInt(ref reader); return true; }
                if (Eq(prop, "CurrentValue"u8)) { ReadCurrentValueField(ref reader, node, options, session); return true; }
                if (Eq(prop, "EncounterIds"u8)) { node.EncounterIds = ReadStringList(ref reader, session); return true; }
                if (Eq(prop, "SubjectOther"u8)) { node.SubjectOther = ReadNullableNode(ref reader, options, session); return true; }
                return false;

            case 13:
                if (Eq(prop, "AttributeType"u8)) { node.AttributeType = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "TargetSection"u8)) { node.TargetSection = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "IncludeOrigin"u8)) { node.IncludeOrigin = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "Prerequisites"u8)) { node.Prerequisites = ReadNodeList(ref reader, options, session); return true; }
                if (Eq(prop, "CombatOutcome"u8)) { node.CombatOutcome = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "ExcludeFusion"u8)) { node.ExcludeFusion = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "UpgradeChance"u8)) { node.UpgradeChance = ReadNullableDouble(ref reader); return true; }
                if (Eq(prop, "UpgradeToTier"u8)) { node.UpgradeToTier = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "PreviousValue"u8)) { ReadPreviousValueField(ref reader, node, options, session); return true; }
                if (Eq(prop, "IncludeCommon"u8)) { node.IncludeCommon = ReadNullableBool(ref reader); return true; }
                return false;

            case 14:
                if (Eq(prop, "ReferenceValue"u8)) { node.ReferenceValue = ReadNullableNode(ref reader, options, session); return true; }
                if (Eq(prop, "AttributeOther"u8)) { node.AttributeOther = ReadNullableString(ref reader, session); return true; }
                return false;

            case 15:
                if (Eq(prop, "SelectionMethod"u8)) { node.SelectionMethod = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "ComparisonValue"u8)) { ReadComparisonValueField(ref reader, node, options, session); return true; }
                if (Eq(prop, "AllowDuplicates"u8)) { node.AllowDuplicates = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "IgnoreTierTable"u8)) { node.IgnoreTierTable = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "PreventOverride"u8)) { node.PreventOverride = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "OwnerComparison"u8)) { node.OwnerComparison = ReadNullableString(ref reader, session); return true; }
                return false;

            case 16:
                if (Eq(prop, "AttributeChanged"u8)) { node.AttributeChanged = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "ComparisonAmount"u8)) { node.ComparisonAmount = ReadNullableDouble(ref reader); return true; }
                return false;

            case 17:
                if (Eq(prop, "MonsterTemplateId"u8)) { node.MonsterTemplateId = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "CardAttributeType"u8)) { node.CardAttributeType = ReadNullableString(ref reader, session); return true; }
                return false;

            case 18:
                if (Eq(prop, "ComparisonOperator"u8)) { node.ComparisonOperator = ReadNullableString(ref reader, session); return true; }
                if (Eq(prop, "InheritEnchantment"u8)) { node.InheritEnchantment = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "IsSameAsPlayerHero"u8)) { node.IsSameAsPlayerHero = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "TriggerEffectOwner"u8)) { node.TriggerEffectOwner = ReadNullableString(ref reader, session); return true; }
                return false;

            case 19:
                if (Eq(prop, "PlayerAttributeType"u8)) { node.PlayerAttributeType = ReadNullableString(ref reader, session); return true; }
                return false;

            case 21:
                if (Eq(prop, "AllowPlayerDuplicates"u8)) { node.AllowPlayerDuplicates = ReadNullableBool(ref reader); return true; }
                if (Eq(prop, "SelectionContextRules"u8)) { node.SelectionContextRules = ReadNullableNode(ref reader, options, session); return true; }
                return false;

            default:
                return false;
        }
    }

    // ── 流式子字段读取器（零 JsonDocument 分配） ──

    private static string? ReadNullableString(ref Utf8JsonReader reader, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected String or Null, got {reader.TokenType}.");
        if (session != null && !reader.HasValueSequence && !reader.ValueIsEscaped)
            return session.InternUtf8(reader.ValueSpan);
        string s = reader.GetString()!;
        return session != null ? session.InternString(s) : s;
    }

    private static bool? ReadNullableBool(ref Utf8JsonReader reader)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            _ => throw new JsonException($"Expected Boolean or Null, got {reader.TokenType}.")
        };
    }

    private static double? ReadNullableDouble(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.Number) return reader.GetDouble();
        if (reader.TokenType == JsonTokenType.String && TryReadNamedFloat(ref reader, out double named))
            return named;
        throw new JsonException($"Expected Number or Null, got {reader.TokenType}.");
    }

    private static int? ReadNullableInt(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.Number) return reader.GetInt32();
        throw new JsonException($"Expected Integer or Null, got {reader.TokenType}.");
    }

    private static bool TryReadNamedFloat(ref Utf8JsonReader reader, out double val)
    {
        string? s = reader.GetString();
        if (string.Equals(s, "NaN", StringComparison.OrdinalIgnoreCase)) { val = double.NaN; return true; }
        if (string.Equals(s, "Infinity", StringComparison.OrdinalIgnoreCase)) { val = double.PositiveInfinity; return true; }
        if (string.Equals(s, "-Infinity", StringComparison.OrdinalIgnoreCase)) { val = double.NegativeInfinity; return true; }
        val = 0;
        return false;
    }

    private static RuleNode? ReadNullableNode(ref Utf8JsonReader reader, JsonSerializerOptions options, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        return ReadNode(ref reader, options, session);
    }

    private static ValueModifierNode? ReadNullableModifier(ref Utf8JsonReader reader, JsonSerializerOptions options, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Expected StartObject for ValueModifierNode, got {reader.TokenType}.");

        var mod = new ValueModifierNode();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return mod;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException($"Expected PropertyName in ValueModifierNode, got {reader.TokenType}.");

            ReadOnlySpan<byte> prop = (!reader.HasValueSequence && !reader.ValueIsEscaped) ? reader.ValueSpan : default;
            string? propFallback = prop.IsEmpty ? reader.GetString() : null;
            if (!reader.Read()) throw new JsonException("Unexpected end of JSON in ValueModifierNode.");

            if ((prop.Length == 10 && Eq(prop, "ModifyMode"u8)) || string.Equals(propFallback, "ModifyMode", StringComparison.OrdinalIgnoreCase))
            {
                mod.ModifyMode = ReadNullableString(ref reader, session) ?? "Add";
            }
            else if ((prop.Length == 5 && Eq(prop, "Value"u8)) || string.Equals(propFallback, "Value", StringComparison.OrdinalIgnoreCase))
            {
                mod.Value = ReadNullableNode(ref reader, options, session);
            }
            else if ((prop.Length == 11 && Eq(prop, "ShouldRound"u8)) || string.Equals(propFallback, "ShouldRound", StringComparison.OrdinalIgnoreCase))
            {
                mod.ShouldRound = ReadNullableBool(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }
        throw new JsonException("Unexpected end of JSON in ValueModifierNode.");
    }

    private static List<string>? ReadStringList(ref Utf8JsonReader reader, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected StartArray for List<string>, got {reader.TokenType}.");

        var scratch = t_stringListScratch ??= new List<string>(8);
        scratch.Clear();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (scratch.Count == 0) return new List<string>(0);
                var result = new List<string>(scratch.Count);
                for (int i = 0; i < scratch.Count; i++) result.Add(scratch[i]);
                scratch.Clear();
                return result;
            }
            string s = ReadNullableString(ref reader, session) ?? string.Empty;
            scratch.Add(s);
        }
        scratch.Clear();
        throw new JsonException("Unexpected end of JSON in List<string>.");
    }

    private static List<RuleNode>? ReadNodeList(ref Utf8JsonReader reader, JsonSerializerOptions options, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException($"Expected StartArray for List<RuleNode>, got {reader.TokenType}.");

        List<RuleNode>? list = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (list == null) return new List<RuleNode>(0);
                list.TrimExcess();
                return list;
            }
            var item = ReadNullableNode(ref reader, options, session);
            if (item != null)
            {
                list ??= new List<RuleNode>(2);
                list.Add(item);
            }
        }
        throw new JsonException("Unexpected end of JSON in List<RuleNode>.");
    }

    private static Dictionary<string, RuleNode?>? ReadRuleNodeDictionary(ref Utf8JsonReader reader, JsonSerializerOptions options, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Expected StartObject for Dictionary<string, RuleNode?>, got {reader.TokenType}.");

        var dict = new Dictionary<string, RuleNode?>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return dict;
            if (reader.TokenType != JsonTokenType.PropertyName)
                throw new JsonException($"Expected PropertyName in RuleNode dictionary, got {reader.TokenType}.");
            string key = (session != null && !reader.HasValueSequence && !reader.ValueIsEscaped)
                ? session.InternUtf8(reader.ValueSpan)
                : (session != null ? session.InternString(reader.GetString()!) : reader.GetString()!);
            if (!reader.Read()) throw new JsonException("Unexpected end of JSON in RuleNode dictionary.");
            dict[key] = ReadNullableNode(ref reader, options, session);
        }
        throw new JsonException("Unexpected end of JSON in RuleNode dictionary.");
    }

    private static void ReadValueField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.Number:
                node.SetFixedNumericValue(reader.GetDouble());
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledValueNode(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.String:
                if (TryReadNamedFloat(ref reader, out double named))
                    node.SetFixedNumericValue(named);
                else
                    node.SetRawValueFallback(JsonElement.ParseValue(ref reader));
                return;
            default:
                node.SetRawValueFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadComparisonValueField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.Number:
                node.SetFixedComparisonValue(reader.GetDouble());
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledComparisonValueNode(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.String:
                if (TryReadNamedFloat(ref reader, out double named))
                    node.SetFixedComparisonValue(named);
                else
                    node.SetRawComparisonFallback(JsonElement.ParseValue(ref reader));
                return;
            default:
                node.SetRawComparisonFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadCurrentValueField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.Number:
                node.SetFixedCurrentValue(reader.GetDouble());
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledCurrentValueNode(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.String:
                if (TryReadNamedFloat(ref reader, out double named))
                    node.SetFixedCurrentValue(named);
                else
                    node.SetRawCurrentFallback(JsonElement.ParseValue(ref reader));
                return;
            default:
                node.SetRawCurrentFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadPreviousValueField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.Number:
                node.SetFixedPreviousValue(reader.GetDouble());
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledPreviousValueNode(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.String:
                if (TryReadNamedFloat(ref reader, out double named))
                    node.SetFixedPreviousValue(named);
                else
                    node.SetRawPreviousFallback(JsonElement.ParseValue(ref reader));
                return;
            default:
                node.SetRawPreviousFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadConditionsField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledSingleCondition(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.StartArray:
                node.SetCompiledConditionList(ReadNodeList(ref reader, options, session));
                return;
            default:
                node.SetRawConditionsFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadConstraintsField(ref Utf8JsonReader reader, RuleNode node, JsonSerializerOptions options, LoadSession? session)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return;
            case JsonTokenType.StartObject:
                node.SetCompiledSingleConstraint(ReadNode(ref reader, options, session));
                return;
            case JsonTokenType.StartArray:
                node.SetCompiledConstraintList(ReadNodeList(ref reader, options, session));
                return;
            default:
                node.SetRawConstraintsFallback(JsonElement.ParseValue(ref reader));
                return;
        }
    }

    private static void ReadEnchantmentsField(ref Utf8JsonReader reader, RuleNode node, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            node.SetRawEnchantmentsFallback(JsonElement.ParseValue(ref reader));
            return;
        }

        List<(string Enchantment, double Weight)>? list = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                if (list != null)
                {
                    list.TrimExcess();
                    node.SetCompiledEnchantments(list);
                }
                else
                {
                    node.SetCompiledEnchantments(new List<(string, double)>(0));
                }
                return;
            }
            if (reader.TokenType == JsonTokenType.String)
            {
                string? name = ReadNullableString(ref reader, session);
                if (!string.IsNullOrEmpty(name))
                {
                    list ??= new List<(string, double)>(4);
                    list.Add((name, 1.0));
                }
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                string? name = null;
                double weight = 1.0;
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject) break;
                    if (reader.TokenType != JsonTokenType.PropertyName)
                        throw new JsonException($"Expected PropertyName in Enchantment entry, got {reader.TokenType}.");
                    ReadOnlySpan<byte> prop = (!reader.HasValueSequence && !reader.ValueIsEscaped) ? reader.ValueSpan : default;
                    string? propFallback = prop.IsEmpty ? reader.GetString() : null;
                    if (!reader.Read()) throw new JsonException("Unexpected end of JSON in Enchantment entry.");

                    if ((prop.Length == 11 && Eq(prop, "Enchantment"u8)) || string.Equals(propFallback, "Enchantment", StringComparison.OrdinalIgnoreCase))
                        name = ReadNullableString(ref reader, session);
                    else if ((prop.Length == 6 && Eq(prop, "Weight"u8)) || string.Equals(propFallback, "Weight", StringComparison.OrdinalIgnoreCase))
                        weight = ReadNullableDouble(ref reader) ?? 1.0;
                    else
                        reader.Skip();
                }
                if (!string.IsNullOrEmpty(name))
                {
                    list ??= new List<(string, double)>(4);
                    list.Add((name, weight));
                }
            }
            else
            {
                reader.Skip();
            }
        }
        throw new JsonException("Unexpected end of JSON in Enchantments array.");
    }

    private static void ReadMusicNoteField(ref Utf8JsonReader reader, RuleNode node, LoadSession? session)
    {
        if (reader.TokenType == JsonTokenType.Null) return;
        if (reader.TokenType == JsonTokenType.String)
        {
            node.SetMusicNoteDirect(ReadNullableString(ref reader, session));
            return;
        }
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            node.SetMusicNoteDirect(num);
            return;
        }
        node.SetMusicNoteDirect(JsonElement.ParseValue(ref reader));
    }

    // ── 高性能流式序列化器（支持 CardPatchDefinition 深拷贝、Raw* 按需物化与所有测试往返） ──

    public override void Write(Utf8JsonWriter writer, RuleNode value, JsonSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartObject();

        if (!string.IsNullOrEmpty(value.Type))
            writer.WriteString("$type"u8, value.Type);

        if (value.Id != null) writer.WriteString("Id"u8, value.Id);
        if (value.Ids != null) WriteStringList(writer, "Ids"u8, value.Ids);
        if (value.MinValue.HasValue) WriteDoubleProperty(writer, "MinValue"u8, value.MinValue.Value);
        if (value.MaxValue.HasValue) WriteDoubleProperty(writer, "MaxValue"u8, value.MaxValue.Value);
        if (value.DefaultValue.HasValue) WriteDoubleProperty(writer, "DefaultValue"u8, value.DefaultValue.Value);
        if (value.Amount.HasValue) WriteDoubleProperty(writer, "Amount"u8, value.Amount.Value);

        if (value.TryGetCompiledComparisonValue(out double cmpNum, out RuleNode? cmpNode, out JsonElement? cmpFb))
        {
            writer.WritePropertyName("ComparisonValue"u8);
            if (cmpNode != null) Write(writer, cmpNode, options);
            else if (cmpFb.HasValue) cmpFb.Value.WriteTo(writer);
            else WriteDoubleValue(writer, cmpNum);
        }
        if (value.ComparisonAmount.HasValue) WriteDoubleProperty(writer, "ComparisonAmount"u8, value.ComparisonAmount.Value);

        if (value.TryGetCompiledCurrentValue(out double curNum, out RuleNode? curNode, out JsonElement? curFb))
        {
            writer.WritePropertyName("CurrentValue"u8);
            if (curNode != null) Write(writer, curNode, options);
            else if (curFb.HasValue) curFb.Value.WriteTo(writer);
            else WriteDoubleValue(writer, curNum);
        }
        if (value.TryGetCompiledPreviousValue(out double prevNum, out RuleNode? prevNode, out JsonElement? prevFb))
        {
            writer.WritePropertyName("PreviousValue"u8);
            if (prevNode != null) Write(writer, prevNode, options);
            else if (prevFb.HasValue) prevFb.Value.WriteTo(writer);
            else WriteDoubleValue(writer, prevNum);
        }

        if (value.UpgradeChance.HasValue) WriteDoubleProperty(writer, "UpgradeChance"u8, value.UpgradeChance.Value);
        if (value.RandomWeight.HasValue) writer.WriteNumber("RandomWeight"u8, value.RandomWeight.Value);
        if (value.CurrentDay.HasValue) writer.WriteNumber("CurrentDay"u8, value.CurrentDay.Value);
        if (value.CurrentHour.HasValue) writer.WriteNumber("CurrentHour"u8, value.CurrentHour.Value);
        if (value.DurationInMs.HasValue) writer.WriteNumber("DurationInMs"u8, value.DurationInMs.Value);

        if (value.AttributeType != null) writer.WriteString("AttributeType"u8, value.AttributeType);
        if (value.CardAttributeType != null) writer.WriteString("CardAttributeType"u8, value.CardAttributeType);
        if (value.AttributeChanged != null) writer.WriteString("AttributeChanged"u8, value.AttributeChanged);
        if (value.Attribute != null) writer.WriteString("Attribute"u8, value.Attribute);
        if (value.AttributeOther != null) writer.WriteString("AttributeOther"u8, value.AttributeOther);
        if (value.PlayerAttributeType != null) writer.WriteString("PlayerAttributeType"u8, value.PlayerAttributeType);
        if (value.Operation != null) writer.WriteString("Operation"u8, value.Operation);
        if (value.ComparisonOperator != null) writer.WriteString("ComparisonOperator"u8, value.ComparisonOperator);
        if (value.Comparison != null) writer.WriteString("Comparison"u8, value.Comparison);
        if (value.Operator != null) writer.WriteString("Operator"u8, value.Operator);
        if (value.TargetSection != null) writer.WriteString("TargetSection"u8, value.TargetSection);
        if (value.TargetMode != null) writer.WriteString("TargetMode"u8, value.TargetMode);
        if (value.Origin != null) writer.WriteString("Origin"u8, value.Origin);
        if (value.DurationType != null) writer.WriteString("DurationType"u8, value.DurationType);
        if (value.ChangeType != null) writer.WriteString("ChangeType"u8, value.ChangeType);
        if (value.CombatOutcome != null) writer.WriteString("CombatOutcome"u8, value.CombatOutcome);
        if (value.CombatType != null) writer.WriteString("CombatType"u8, value.CombatType);
        if (value.SelectionMethod != null) writer.WriteString("SelectionMethod"u8, value.SelectionMethod);
        if (value.RerollType != null) writer.WriteString("RerollType"u8, value.RerollType);
        if (value.SpawnMode != null) writer.WriteString("SpawnMode"u8, value.SpawnMode);
        if (value.CardType != null) writer.WriteString("CardType"u8, value.CardType);
        if (value.Enchantment != null) writer.WriteString("Enchantment"u8, value.Enchantment);
        if (value.UpgradeToTier != null) writer.WriteString("UpgradeToTier"u8, value.UpgradeToTier);
        if (value.TargetTier != null) writer.WriteString("TargetTier"u8, value.TargetTier);
        if (value.MonsterTemplateId != null) writer.WriteString("MonsterTemplateId"u8, value.MonsterTemplateId);
        if (value.Level.HasValue) writer.WriteNumber("Level"u8, value.Level.Value);
        if (value.NewLevel.HasValue) writer.WriteNumber("NewLevel"u8, value.NewLevel.Value);
        if (value.OwnerComparison != null) writer.WriteString("OwnerComparison"u8, value.OwnerComparison);
        if (value.TriggerEffectOwner != null) writer.WriteString("TriggerEffectOwner"u8, value.TriggerEffectOwner);
        if (value.EncounterId != null) writer.WriteString("EncounterId"u8, value.EncounterId);
        if (value.GameMode != null) writer.WriteString("GameMode"u8, value.GameMode);
        if (value.Outcome != null) writer.WriteString("Outcome"u8, value.Outcome);

        if (value.IsNot.HasValue) writer.WriteBoolean("IsNot"u8, value.IsNot.Value);
        if (value.ExcludeSelf.HasValue) writer.WriteBoolean("ExcludeSelf"u8, value.ExcludeSelf.Value);
        if (value.IncludeOrigin.HasValue) writer.WriteBoolean("IncludeOrigin"u8, value.IncludeOrigin.Value);
        if (value.IncludeCommon.HasValue) writer.WriteBoolean("IncludeCommon"u8, value.IncludeCommon.Value);
        if (value.IsActive.HasValue) writer.WriteBoolean("IsActive"u8, value.IsActive.Value);
        if (value.Distinct.HasValue) writer.WriteBoolean("Distinct"u8, value.Distinct.Value);
        if (value.IsSameAsPlayerHero.HasValue) writer.WriteBoolean("IsSameAsPlayerHero"u8, value.IsSameAsPlayerHero.Value);
        if (value.ExcludeFusion.HasValue) writer.WriteBoolean("ExcludeFusion"u8, value.ExcludeFusion.Value);
        if (value.PreventOverride.HasValue) writer.WriteBoolean("PreventOverride"u8, value.PreventOverride.Value);
        if (value.InheritEnchantment.HasValue) writer.WriteBoolean("InheritEnchantment"u8, value.InheritEnchantment.Value);
        if (value.AllowDuplicates.HasValue) writer.WriteBoolean("AllowDuplicates"u8, value.AllowDuplicates.Value);
        if (value.AllowPlayerDuplicates.HasValue) writer.WriteBoolean("AllowPlayerDuplicates"u8, value.AllowPlayerDuplicates.Value);
        if (value.ForceNative.HasValue) writer.WriteBoolean("ForceNative"u8, value.ForceNative.Value);
        if (value.IgnoreHero.HasValue) writer.WriteBoolean("IgnoreHero"u8, value.IgnoreHero.Value);
        if (value.IgnoreTierTable.HasValue) writer.WriteBoolean("IgnoreTierTable"u8, value.IgnoreTierTable.Value);
        if (value.Inherits.HasValue) writer.WriteBoolean("Inherits"u8, value.Inherits.Value);

        if (value.Tags != null) WriteStringList(writer, "Tags"u8, value.Tags);
        if (value.FilterTags != null) WriteStringList(writer, "FilterTags"u8, value.FilterTags);
        if (value.HiddenTags != null) WriteStringList(writer, "HiddenTags"u8, value.HiddenTags);
        if (value.Heroes != null) WriteStringList(writer, "Heroes"u8, value.Heroes);
        if (value.Sizes != null) WriteStringList(writer, "Sizes"u8, value.Sizes);
        if (value.Tiers != null) WriteStringList(writer, "Tiers"u8, value.Tiers);
        if (value.Types != null) WriteStringList(writer, "Types"u8, value.Types);
        if (value.States != null) WriteStringList(writer, "States"u8, value.States);

        if (value.TryGetCompiledEnchantments(out var enchList, out var enchFb))
        {
            writer.WritePropertyName("Enchantments"u8);
            if (enchList != null) RuleNode.WriteWeightedEnchantments(writer, enchList);
            else if (enchFb.HasValue) enchFb.Value.WriteTo(writer);
        }

        if (value.PlayModes != null) WriteStringList(writer, "PlayModes"u8, value.PlayModes);
        if (value.GameModeIds != null) WriteStringList(writer, "GameModeIds"u8, value.GameModeIds);
        if (value.EncounterIds != null) WriteStringList(writer, "EncounterIds"u8, value.EncounterIds);

        var rawMusic = value.GetRawMusicNoteDirect();
        if (rawMusic != null)
        {
            writer.WritePropertyName("MusicNote"u8);
            if (rawMusic is string ms) writer.WriteStringValue(ms);
            else if (rawMusic is int mi) writer.WriteNumberValue(mi);
            else if (rawMusic is JsonElement mje) mje.WriteTo(writer);
        }

        if (value.TryGetCompiledValue(out double valNum, out RuleNode? valNode, out JsonElement? valFb))
        {
            writer.WritePropertyName("Value"u8);
            if (valNode != null) Write(writer, valNode, options);
            else if (valFb.HasValue) valFb.Value.WriteTo(writer);
            else WriteDoubleValue(writer, valNum);
        }

        if (value.ReferenceValue != null) { writer.WritePropertyName("ReferenceValue"u8); Write(writer, value.ReferenceValue, options); }
        if (value.Target != null) { writer.WritePropertyName("Target"u8); Write(writer, value.Target, options); }
        if (value.TargetPlayer != null) { writer.WritePropertyName("TargetPlayer"u8); Write(writer, value.TargetPlayer, options); }
        if (value.TargetCount != null) { writer.WritePropertyName("TargetCount"u8); Write(writer, value.TargetCount, options); }
        if (value.Source != null) { writer.WritePropertyName("Source"u8); Write(writer, value.Source, options); }
        if (value.Subject != null) { writer.WritePropertyName("Subject"u8); Write(writer, value.Subject, options); }
        if (value.SubjectOther != null) { writer.WritePropertyName("SubjectOther"u8); Write(writer, value.SubjectOther, options); }
        if (value.Duration != null) { writer.WritePropertyName("Duration"u8); Write(writer, value.Duration, options); }
        if (value.Cost != null) { writer.WritePropertyName("Cost"u8); Write(writer, value.Cost, options); }
        if (value.Limit != null) { writer.WritePropertyName("Limit"u8); Write(writer, value.Limit, options); }
        if (value.SpawnContext != null) { writer.WritePropertyName("SpawnContext"u8); Write(writer, value.SpawnContext, options); }

        if (value.TryGetCompiledConstraints(out RuleNode? consSingle, out List<RuleNode>? consList, out JsonElement? consFb))
        {
            writer.WritePropertyName("Constraints"u8);
            if (consSingle != null) Write(writer, consSingle, options);
            else if (consList != null) WriteNodeListValue(writer, consList, options);
            else if (consFb.HasValue) consFb.Value.WriteTo(writer);
        }

        if (value.SelectionContextRules != null)
        {
            writer.WritePropertyName("SelectionContextRules"u8);
            Write(writer, value.SelectionContextRules, options);
        }

        if (value.Modifier != null)
        {
            writer.WritePropertyName("Modifier"u8);
            writer.WriteStartObject();
            writer.WriteString("ModifyMode"u8, value.Modifier.ModifyMode);
            if (value.Modifier.Value != null)
            {
                writer.WritePropertyName("Value"u8);
                Write(writer, value.Modifier.Value, options);
            }
            if (value.Modifier.ShouldRound.HasValue)
                writer.WriteBoolean("ShouldRound"u8, value.Modifier.ShouldRound.Value);
            writer.WriteEndObject();
        }

        if (value.TryGetCompiledConditions(out RuleNode? condSingle, out List<RuleNode>? condList, out JsonElement? condFb))
        {
            writer.WritePropertyName("Conditions"u8);
            if (condSingle != null) Write(writer, condSingle, options);
            else if (condList != null) WriteNodeListValue(writer, condList, options);
            else if (condFb.HasValue) condFb.Value.WriteTo(writer);
        }

        if (value.Actions != null) WriteNodeList(writer, "Actions"u8, value.Actions, options);
        if (value.Triggers != null) WriteNodeList(writer, "Triggers"u8, value.Triggers, options);
        if (value.Groups != null) WriteNodeList(writer, "Groups"u8, value.Groups, options);
        if (value.Filters != null) WriteNodeList(writer, "Filters"u8, value.Filters, options);
        if (value.Behaviors != null) WriteNodeList(writer, "Behaviors"u8, value.Behaviors, options);
        if (value.Prerequisites != null) WriteNodeList(writer, "Prerequisites"u8, value.Prerequisites, options);
        if (value.SpawnCount.HasValue) writer.WriteNumber("SpawnCount"u8, value.SpawnCount.Value);

        if (value.Abilities != null)
        {
            writer.WritePropertyName("Abilities"u8);
            JsonSerializer.Serialize(writer, value.Abilities, options);
        }

        if (value.Attributes != null)
        {
            writer.WritePropertyName("Attributes"u8);
            writer.WriteStartObject();
            foreach (var kv in value.Attributes)
            {
                writer.WritePropertyName(kv.Key);
                if (kv.Value == null) writer.WriteNullValue();
                else Write(writer, kv.Value, options);
            }
            writer.WriteEndObject();
        }

        if (value.ExtensionData != null)
        {
            foreach (var kv in value.ExtensionData)
            {
                writer.WritePropertyName(kv.Key);
                kv.Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteDoubleProperty(Utf8JsonWriter writer, ReadOnlySpan<byte> propName, double val)
    {
        writer.WritePropertyName(propName);
        WriteDoubleValue(writer, val);
    }

    private static void WriteDoubleValue(Utf8JsonWriter writer, double val)
    {
        if (double.IsFinite(val)) writer.WriteNumberValue(val);
        else if (double.IsNaN(val)) writer.WriteStringValue("NaN"u8);
        else if (double.IsPositiveInfinity(val)) writer.WriteStringValue("Infinity"u8);
        else writer.WriteStringValue("-Infinity"u8);
    }

    private static void WriteStringList(Utf8JsonWriter writer, ReadOnlySpan<byte> propName, List<string> list)
    {
        writer.WritePropertyName(propName);
        writer.WriteStartArray();
        for (int i = 0; i < list.Count; i++)
            writer.WriteStringValue(list[i]);
        writer.WriteEndArray();
    }

    private void WriteNodeList(Utf8JsonWriter writer, ReadOnlySpan<byte> propName, List<RuleNode> list, JsonSerializerOptions options)
    {
        writer.WritePropertyName(propName);
        WriteNodeListValue(writer, list, options);
    }

    private void WriteNodeListValue(Utf8JsonWriter writer, List<RuleNode> list, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        for (int i = 0; i < list.Count; i++)
            Write(writer, list[i], options);
        writer.WriteEndArray();
    }
}

public sealed class ValueModifierNode
{
    public string ModifyMode { get; set; } = "Add";
    public RuleNode? Value { get; set; }
    public bool? ShouldRound { get; set; }
}

/// <summary>
/// 权威登记 GameData.db 与官方 BazaarGameShared.dll 中出现的全部非 TSeason $type 名称，用于自动化测试校验 100% 识别率。
/// </summary>
public static class RuleTypeRegistry
{
    public static readonly HashSet<string> KnownTypes = new(StringComparer.Ordinal)
    {
        // Card types (10)
        "TCardItem", "TCardSkill", "TCardEncounterEvent", "TCardEncounterStep",
        "TCardEncounterCombat", "TCardEncounterPedestal", "TCardEncounterPvp",
        "TCardPlayerEffect", "TCardMusicNoteSocketEffect", "TCardSocketEffect",
        // Instance types (4)
        "TCardInstanceItem", "TCardInstancePlayerEffect", "TCardInstanceSkill", "TCardInstanceSocketEffect",
        // GameMode & LevelUp & Combatant (4)
        "TGameMode", "TLevelUp", "TCombatantMonster", "TCombatantPVPGhost",
        // Pedestal behaviors (4)
        "TPedestalBehaviorEnchant", "TPedestalBehaviorEnchantRandom", "TPedestalBehaviorTransform", "TPedestalBehaviorUpgrade",
        // Triggers & Comparators (73)
        "TCardAttributeComparator",
        "TTriggerOnBeforeCardDestroyed", "TTriggerOnBeforeCardSold", "TTriggerOnBeforeCardTransformed",
        "TTriggerOnBeforeFightStarted", "TTriggerOnBeforeItemUsed", "TTriggerOnCardAfterTransform",
        "TTriggerOnCardAttributeChanged", "TTriggerOnCardCharged", "TTriggerOnCardConsumed",
        "TTriggerOnCardCritted", "TTriggerOnCardDestroyed", "TTriggerOnCardDisabled", "TTriggerOnCardEnchanted",
        "TTriggerOnCardFired", "TTriggerOnCardFrozen", "TTriggerOnCardHasted",
        "TTriggerOnCardPerformedBurn", "TTriggerOnCardPerformedCharge", "TTriggerOnCardPerformedDamage",
        "TTriggerOnCardPerformedDestruction", "TTriggerOnCardPerformedFreeze", "TTriggerOnCardPerformedHaste",
        "TTriggerOnCardPerformedHeal", "TTriggerOnCardPerformedOverHeal", "TTriggerOnCardPerformedPoison",
        "TTriggerOnCardPerformedRage", "TTriggerOnCardPerformedRegen", "TTriggerOnCardPerformedReload",
        "TTriggerOnCardPerformedShield", "TTriggerOnCardPerformedSlow", "TTriggerOnCardPerformedTempo",
        "TTriggerOnCardPerformedTransform", "TTriggerOnCardPurchased", "TTriggerOnCardQuestCompleted",
        "TTriggerOnCardReloaded", "TTriggerOnCardRepaired", "TTriggerOnCardSelected", "TTriggerOnCardSlowed",
        "TTriggerOnCardSold", "TTriggerOnCardStartedFlying", "TTriggerOnCardStartsFlying",
        "TTriggerOnCardStoppedFlying", "TTriggerOnCardStopsFlying", "TTriggerOnCardTransformed",
        "TTriggerOnCardUpgraded", "TTriggerOnDayStarted", "TTriggerOnEncounterCardsDealt",
        "TTriggerOnEncounterEntered", "TTriggerOnEncounterExited", "TTriggerOnEncounterSelected",
        "TTriggerOnFightEnded", "TTriggerOnFightStarted", "TTriggerOnHourStarted",
        "TTriggerOnItemUsed", "TTriggerOnPlayerAttributeChanged", "TTriggerOnPlayerAttributePercentChange",
        "TTriggerOnPlayerBurned", "TTriggerOnPlayerDamaged", "TTriggerOnPlayerDied",
        "TTriggerOnPlayerEnrageEnded", "TTriggerOnPlayerEnraged", "TTriggerOnPlayerHealed",
        "TTriggerOnPlayerLeveledUp", "TTriggerOnPlayerLifeStealed", "TTriggerOnPlayerPoisoned",
        "TTriggerOnPlayerRaged", "TTriggerOnPlayerRagedWhileEnraged", "TTriggerOnPlayerShielded",
        "TTriggerOnRunCompleted", "TTriggerOnRunStarted", "TTriggerOnSandstorm", "TTriggerOr",
        // Actions (56)
        "TActionAnd", "TActionCardAddTagsBySource", "TActionCardAddTagsList", "TActionCardAddTagsRandom",
        "TActionCardBeginSandstorm", "TActionCardCharge", "TActionCardChill", "TActionCardDestroy",
        "TActionCardDisable", "TActionCardEnchant", "TActionCardEnchantRandom", "TActionCardEnchantRemove",
        "TActionCardFlyingStart", "TActionCardFlyingStop", "TActionCardFlyingToggle",
        "TActionCardForceUse", "TActionCardFreeze", "TActionCardHaste", "TActionCardHeat",
        "TActionCardModifyAttribute", "TActionCardReload", "TActionCardRemoveTagsBySource",
        "TActionCardRemoveTagsList", "TActionCardRepair", "TActionCardSlow",
        "TActionCardTiny", "TActionCardTransform", "TActionCardTransformDestroyed", "TActionCardMirrorTransform", "TActionCardUpgrade",
        "TActionCostCardAttribute", "TActionCostPlayerAttribute", "TActionExitReplacementSet",
        "TActionGameAddToExclusionSet", "TActionGameDealCards", "TActionGameForceTrigger", "TActionGameRemoveFromExclusionSet",
        "TActionGameReroll", "TActionGameSetNextHourSpawnContext", "TActionGameSpawnCards",
        "TActionPlayerBurnApply", "TActionPlayerBurnRemove", "TActionPlayerDamage",
        "TActionPlayerHeal", "TActionPlayerModifyAttribute", "TActionPlayerPoisonApply",
        "TActionPlayerPoisonRemove", "TActionPlayerPortraitNext", "TActionPlayerPortraitReset",
        "TActionPlayerRageApply", "TActionPlayerRageRemove", "TActionPlayerRegenApply",
        "TActionPlayerRegenRemove", "TActionPlayerReviveHeal", "TActionPlayerShieldApply",
        "TActionPlayerShieldRemove", "TActionPlayerTempoApply", "TActionPlayerTempoRemove",
        // AuraActions (6)
        "TAuraActionCardAddTagsBySource", "TAuraActionCardAddTagsList",
        "TAuraActionCardModifyAttribute", "TAuraActionCardRemoveTagsBySource",
        "TAuraActionCardRemoveTagsList", "TAuraActionPlayerModifyAttribute",
        // Targets (11)
        "TTargetCardOccupying", "TTargetCardPositional", "TTargetCardRandom",
        "TTargetCardSection", "TTargetCardSelf", "TTargetCardTriggerSource",
        "TTargetCardTriggerTarget", "TTargetCardXMost",
        "TTargetPlayer", "TTargetPlayerAbsolute", "TTargetPlayerRelative",
        // Values & Durations (15)
        "TFixedValue", "TRangeValue", "TReferenceValueAttributeChange",
        "TReferenceValueCardAttribute", "TReferenceValueCardAttributeAggregate",
        "TReferenceValueCardAttributeUnscaled", "TReferenceValueCardCount", "TReferenceValueCardHeroCount",
        "TReferenceValueCardTagCount", "TReferenceValuePlayerAttribute",
        "TReferenceValuePlayerAttributeUnscaled", "TReferenceValueUniqueCardCount",
        "TCombatDuration", "TDeterminantDuration", "TVariableDuration",
        // Prerequisites (4)
        "TPrerequisiteCardAttributeComparator", "TPrerequisiteCardCount",
        "TPrerequisitePlayer", "TPrerequisiteRun",
        // Conditionals (38)
        "TCardConditionalAnd", "TCardConditionalAttribute", "TCardConditionalAttributeHighest",
        "TCardConditionalAttributeLowest", "TCardConditionalCanCrit", "TCardConditionalEnchantmentEligible",
        "TCardConditionalHasEnchantment", "TCardConditionalHero", "TCardConditionalHiddenTag", "TCardConditionalId",
        "TCardConditionalPosition",
        "TCardConditionalOr", "TCardConditionalPlayerHero", "TCardConditionalSize",
        "TCardConditionalSizeComparison", "TCardConditionalSizeLargest", "TCardConditionalSizeSmallest",
        "TCardConditionalState", "TCardConditionalTag", "TCardConditionalTier",
        "TCardConditionalTriggerEffectOwner", "TCardConditionalTriggerSource", "TCardConditionalType",
        "TPlayerConditionalAnd", "TPlayerConditionalAttribute", "TPlayerConditionalAttributeHighest",
        "TPlayerConditionalAttributeLowest", "TPlayerConditionalOr",
        "TRunConditionalAnd", "TRunConditionalCurrentDay", "TRunConditionalCurrentEncounter",
        "TRunConditionalCurrentHour", "TRunConditionalGameMode", "TRunConditionalHasVisitedEncounter",
        "TRunConditionalMusicNoteHasValidSocket", "TRunConditionalOr", "TRunConditionalPlayMode",
        "TRunConditionalPlayerHero", "TRunConditionalSandstorm",
        // Spawn & Constraints (35)
        "TSpawnContextQuery", "TSpawnContextMirror", "TSpawnGroup",
        "TSpawnFilterIdList", "TSpawnFilterQuery", "TSpawnFilterTarget", "TSpawnFilterUpgrade",
        "TSpawnBehaviorAllowDuplicates", "TSpawnBehaviorAllowPlayerDuplicates", "TSpawnBehaviorAvoidAdjacentSocketEffect",
        "TSpawnBehaviorDownShiftTier", "TSpawnBehaviorEnchantment",
        "TSpawnBehaviorExcludePlayerHero", "TSpawnBehaviorForceNative", "TSpawnBehaviorIgnoreHero",
        "TSpawnBehaviorIgnoreSpaceConstraint", "TSpawnBehaviorIgnoreTierTable", "TSpawnBehaviorIncludeCommonAndHero",
        "TSpawnBehaviorInheritEnchantment", "TSpawnBehaviorInheritSize", "TSpawnBehaviorInheritTier",
        "TSpawnBehaviorMonsterLoot", "TSpawnBehaviorTier",
        "ConstraintAnd", "ConstraintOr", "ConstraintCardType", "ConstraintEnchantmentEligible",
        "ConstraintHero", "ConstraintHiddenTag", "ConstraintId", "ConstraintIsOnlyHero",
        "ConstraintSize", "ConstraintTag", "ConstraintTier"
    };
}
