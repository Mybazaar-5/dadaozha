using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BazaarCore.Data;

namespace BazaarCore.Models;

/// <summary>
/// 全仓「零借壳（Zero-Shell）」统一独立身份与动态 GameData.db JSON 合成内核：
/// 1. 为所有自定义 Mod 卡牌、技能、奇遇事件、步骤、野怪与 93 枚海克斯生成确定性 RFC 4122 UUIDv5，永不借用任何原版卡牌 GUID 壳；
/// 2. 维护经 GameData.db + valid_card_ids.json 实测核验的 8 组纯净中性原版 ArtKey 表（仅作 3D 骨架/画框载体，绝不借原版 Id）；
/// 3. 将任意自定义 CardTemplate / HextechAugmentMetadata / MonsterTemplate 合成 PC Mono 与 Android IL2CPP 100% 零报错反序列化的标准 GameData.db 行字节（严格校验官方枚举白名单、4 阶 Tiers 完备性、AudioKey="Invalid"、SpawningEligibility="Never" 与干净空 Abilities/Auras）。
/// </summary>
public static class StandaloneCardIdentity
{
    /// <summary>Mod 自定义卡牌/技能/遭遇/步骤 RFC 4122 UUIDv5 命名空间。</summary>
    public static readonly Guid ModCardNamespace = new("7b4f9c2e-5a18-4d63-9e41-2c8a6f0d3b17");

    /// <summary>Mod 自定义野怪 RFC 4122 UUIDv5 命名空间。</summary>
    public static readonly Guid ModMonsterNamespace = new("c9e31a4b-82d7-4f09-b635-1e9d4a7c8204");

    /// <summary>原版缺图子卡 Farm Fresh Ingredients 的真实 ID（在动态库中原位修 ArtKey，彻底废除借壳替换）。</summary>
    public const string FarmFreshIngredientsCardId = "4101c951-4439-4593-89c1-a01046ebbf8e";

    /// <summary>原版缺图子卡 Farm Fresh Ingredients 原位修复后的安全原版 ArtKey。</summary>
    public const string FarmFreshIngredientsSafeArtKey = "Reward_DarkwaterAnglerfish.png";

    private sealed class TypeSizeKeyComparer : IEqualityComparer<(string Type, string Size)>
    {
        public static readonly TypeSizeKeyComparer Instance = new();

        public bool Equals((string Type, string Size) x, (string Type, string Size) y)
            => string.Equals(x.Type, y.Type, StringComparison.OrdinalIgnoreCase)
               && string.Equals(x.Size, y.Size, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Type, string Size) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Type ?? string.Empty),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Size ?? string.Empty));
    }

    /// <summary>
    /// 经 dist/data/GameData.db 与 valid_card_ids.json 全量实测验证的 8 组纯净中性原版 ArtKey 注册表：
    /// 全部来源自 Heroes=["Common"]、Tags=[]、零毒标签、Addressables 实图 100% 存在的合法卡，仅提取 ArtKey 作 3D 画框载体，绝不借用其 Id。
    /// </summary>
    public static IReadOnlyDictionary<(string Type, string Size), string> CleanArtKeyRegistry { get; } =
        new Dictionary<(string Type, string Size), string>(TypeSizeKeyComparer.Instance)
        {
            [("Item", "Small")] = "4ca24aaaf591fe446bcba246283df21a",
            [("Item", "Medium")] = "e575a64aeb919d0458f65eddb0c037d1",
            [("Item", "Large")] = "bc367b69b0f8ecc4abaeecab222c0dca",
            [("Skill", "*")] = "Icon_Skill_MasterSalesman.png",
            [("EncounterStep", "*")] = "Reward_Exit_D.png",
            [("EventEncounter", "*")] = "5e80041cb79c59a429ca4a5ffd1417cc",
            [("CombatEncounter", "*")] = "53c94281c294c9843aa1763fc31467ea",
            [("PedestalEncounter", "*")] = "a2fbd3bf083edcc42a93d8160c7e83c1",
        }.ToFrozenDictionary(TypeSizeKeyComparer.Instance);

    private static readonly string[] RequiredFourTiers = ["Bronze", "Silver", "Gold", "Diamond"];

    private static readonly FrozenDictionary<string, string> OfficialHeroesCanonical = new[]
    {
        "Common", "Pygmalien", "Vanessa", "Stelle", "Jules", "Dooley", "Mak", "Karnok", "Hero8"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialVisibleTagsCanonical =
        CardTagContract.OfficialVisibleCardTags.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialTiersCanonical = new[]
    {
        "Bronze", "Silver", "Gold", "Diamond", "Legendary"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialSizesCanonical = new[]
    {
        "Small", "Medium", "Large"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialEnchantmentsCanonical = new[]
    {
        "Deadly", "Ethereal", "Fiery", "Golden", "Heavy", "Icy", "Mystical", "Obsidian",
        "Radiant", "Restorative", "Shielded", "Shiny", "Tiny", "Toxic", "Turbo", "Mossy"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialSocketsCanonical = new[]
    {
        "Socket_0", "Socket_1", "Socket_2", "Socket_3", "Socket_4",
        "Socket_5", "Socket_6", "Socket_7", "Socket_8", "Socket_9"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialHiddenTagsCanonical = new[]
    {
        "Damage", "Heal", "Burn", "Poison", "Freeze", "Prestige", "Health", "Joy", "Shield",
        "Strength", "Toughness", "Speed", "Gold", "Income", "HealthRegen", "Slow", "Cooldown",
        "BuyPrice", "SellPrice", "Ammo", "Haste", "Multicast", "Lifesteal", "NonWeapon",
        "Active", "Passive", "HealBonus", "PoisonBonus", "BurnBonus", "SlowBonus", "FreezeBonus",
        "HasteBonus", "JoyBonus", "DamageScalar", "ShieldScalar", "HealScalar", "JoyScalar",
        "Level", "Experience", "BurnMerchant", "PoisonMerchant", "FreezeMerchant", "SlowMerchant",
        "HasteMerchant", "SpeedMerchant", "ToughnessMerchant", "StrengthMerchant", "HealMerchant",
        "EconomyMerchant", "ShieldMerchant", "HealthMerchant", "JoyMerchant", "FlyingMerchant",
        "Crit", "DamageReference", "HealReference", "BurnReference", "PoisonReference",
        "JoyReference", "ShieldReference", "RegenReference", "HealthReference", "FreezeReference",
        "HasteReference", "SlowReference", "Value", "EconomyReference", "CooldownReference",
        "Charge", "Regen", "AmmoReference", "CritReference", "Merchant", "Reload", "Unsellable",
        "PotionReference", "TechReference", "Quest", "QuestReference", "CanCrit", "Flying",
        "FlyingReference", "AbsorbDestroy", "AbsorbFreeze", "AbsorbSlow", "Ticket", "Rage",
        "RageReference", "Heated", "HeatedReference", "Chilled", "ChilledReference",
        "EnragedToggle", "EnragedActive", "Tempo", "TempoReference", "Package", "SpawnMusicNote"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialCardAttributesCanonical = new[]
    {
        "Ammo", "AmmoMax", "ReloadAmount", "ReloadTargets", "Cooldown", "CooldownMax",
        "ChargeAmount", "ChargeTargets", "Haste", "HasteAmount", "HasteTargets",
        "Slow", "SlowAmount", "SlowTargets", "Freeze", "FreezeAmount", "FreezeTargets",
        "BurnApplyAmount", "BurnRemoveAmount", "PoisonApplyAmount", "PoisonRemoveAmount",
        "Multicast", "Lifesteal", "CritChance", "DamageAmount", "DamageCrit",
        "HealAmount", "HealCrit", "JoyApplyAmount", "JoyRemoveAmount", "JoyCrit",
        "ShieldApplyAmount", "ShieldRemoveAmount", "ShieldCrit", "BuyPrice", "SellPrice",
        "Counter", "Custom_0", "Custom_1", "Custom_2", "Custom_3", "Custom_4",
        "Custom_5", "Custom_6", "Custom_7", "Custom_8", "ForceUseTargets", "EnchantTargets",
        "UpgradeTargets", "DisableTargets", "RepairTargets", "BurnCrit", "PoisonCrit",
        "DestroyTargets", "RegenApplyAmount", "RegenRemoveAmount", "RegenCrit",
        "TransformTargets", "FlatCooldownReduction", "PercentCooldownReduction",
        "EnchantRemoveTargets", "Flying", "FlyingTargets", "PercentChargeReduction",
        "PercentHasteReduction", "PercentSlowReduction", "PercentFreezeReduction",
        "DestroyImmunity", "QuestCompletedCount",
        "Quest_1", "Quest_2", "Quest_3", "Quest_4", "Quest_5", "Quest_6",
        "Quest_7", "Quest_8", "Quest_9", "Quest_10", "Quest_11", "Quest_12",
        "Heated", "Chilled", "RageApplyAmount", "RageRemoveAmount", "CooldownDisabled",
        "TempoCost", "FlatTempoCostReduction", "PercentTempoCostReduction",
        "TempoApplyAmount", "TempoRemoveAmount", "Tiny"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> OfficialPlayerAttributesCanonical = new[]
    {
        "Burn", "CritChance", "DamageCrit", "Experience", "Gold", "Income", "Joy", "JoyCrit",
        "Prestige", "Health", "HealthMax", "HealthRegen", "HealAmount", "HealCrit", "Level",
        "Poison", "RerollCostModifier", "Shield", "ShieldCrit", "FlatDamageReduction",
        "PercentDamageReduction",
        "Custom_0", "Custom_1", "Custom_2", "Custom_3", "Custom_4",
        "Custom_5", "Custom_6", "Custom_7", "Custom_8", "Custom_9",
        "Rage", "RageMax", "Enraged", "EnragedDuration", "EnragedDurationMax",
        "Tempo", "TempoGainCooldownMax", "FlatTempoGainCooldownReduction", "PercentTempoGainCooldownReduction",
        "Custom_10", "Custom_11", "Custom_12", "Custom_13", "Custom_14",
        "Custom_15", "Custom_16", "Custom_17", "Custom_18", "Custom_19"
    }.ToFrozenDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// 解析任意逻辑模板 ID（原版 GUID / sys_hextech:&lt;id&gt; / Mod 自定义 slug）的权威线协议 GUID：
    /// 1) sys_hextech:&lt;id&gt; 沿用 <see cref="HextechAugmentCatalog.ComputeVirtualGuid"/>（100% 兼容既有海克斯存档）；
    /// 2) 已是合法非空 Guid 原样返回；
    /// 3) 其余自定义逻辑 ID 按 <see cref="ModCardNamespace"/> + 小写去空白文本算出 RFC 4122 UUIDv5；空串返回 <see cref="Guid.Empty"/>。
    /// </summary>
    public static Guid ResolveWireGuid(string? logicalTemplateId)
    {
        if (string.IsNullOrWhiteSpace(logicalTemplateId))
            return Guid.Empty;

        string trimmed = logicalTemplateId.Trim();
        if (trimmed.StartsWith(HextechAugmentCatalog.VisualBindingPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string augId = trimmed.Substring(HextechAugmentCatalog.VisualBindingPrefix.Length).Trim();
            return string.IsNullOrEmpty(augId)
                ? Guid.Empty
                : HextechAugmentCatalog.ComputeVirtualGuid(augId);
        }

        if (Guid.TryParse(trimmed, out var parsed))
            return parsed;

        return ComputeUuidV5(ModCardNamespace, trimmed.ToLowerInvariant());
    }

    /// <summary>解析逻辑模板 ID 的小写连字符标准 GUID 字符串（"D" 格式），空串返回空字符串。</summary>
    public static string ResolveWireGuidString(string? logicalTemplateId)
    {
        Guid id = ResolveWireGuid(logicalTemplateId);
        return id == Guid.Empty ? string.Empty : id.ToString("D");
    }

    /// <summary>解析自定义野怪 ID 的权威独立 GUID（合法非空 Guid 原样返回，自定义 slug 按 <see cref="ModMonsterNamespace"/> 生成 UUIDv5）。</summary>
    public static Guid ResolveMonsterGuid(string? monsterId)
    {
        if (string.IsNullOrWhiteSpace(monsterId))
            return Guid.Empty;

        string trimmed = monsterId.Trim();
        if (Guid.TryParse(trimmed, out var parsed))
            return parsed;

        return ComputeUuidV5(ModMonsterNamespace, trimmed.ToLowerInvariant());
    }

    /// <summary>解析野怪 ID 的小写连字符标准 GUID 字符串（"D" 格式），空串返回空字符串。</summary>
    public static string ResolveMonsterGuidString(string? monsterId)
    {
        Guid id = ResolveMonsterGuid(monsterId);
        return id == Guid.Empty ? string.Empty : id.ToString("D");
    }

    /// <summary>判定给定 GUID 是否符合 RFC 4122 UUIDv5（Version=5 且 Variant=10xx）。</summary>
    public static bool IsRfc4122UuidV5(Guid id)
    {
        if (id == Guid.Empty)
            return false;
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return (bytes[6] & 0xF0) == 0x50 && (bytes[8] & 0xC0) == 0x80;
    }

    /// <summary>按卡牌 Type 与 Size 从 8 组纯净中性表解析合法原版 ArtKey（仅作 3D 骨架/画框载体）。</summary>
    public static string ResolveNeutralArtKey(string? cardType, string? cardSize)
    {
        string normType = NormalizeCardType(cardType);
        string normSize = NormalizeCardSize(cardSize, normType);

        if (CleanArtKeyRegistry.TryGetValue((normType, normSize), out var exact))
            return exact;
        if (CleanArtKeyRegistry.TryGetValue((normType, "*"), out var wildcard))
            return wildcard;
        return CleanArtKeyRegistry[("Item", "Medium")];
    }

    /// <summary>判断给定 Type 与 Size 是否能命中合法的中性纯净 ArtKey 分类。</summary>
    public static bool HasValidNeutralArtKey(string? cardType, string? cardSize)
    {
        if (string.IsNullOrWhiteSpace(cardType))
            return false;
        string trimmedType = cardType.Trim();
        if (string.Equals(trimmedType, "Item", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cardSize))
                return false;
            return CleanArtKeyRegistry.ContainsKey(("Item", cardSize.Trim()));
        }
        return CleanArtKeyRegistry.ContainsKey((trimmedType, "*"));
    }

    /// <summary>
    /// 将任意自定义 <see cref="CardTemplate"/> 合成为 PC Mono 与 Android IL2CPP 原生可反序列化的 GameData.db `cards.Data` UTF-8 JSON 字节。
    /// </summary>
    public static byte[] SynthesizeCardJsonBytes(
        CardTemplate tpl,
        ILocalizationStore? loc = null,
        Func<string, string>? resolveMonsterGuid = null)
    {
        ArgumentNullException.ThrowIfNull(tpl);

        string wireGuidStr = ResolveWireGuidString(tpl.Id);
        if (string.IsNullOrEmpty(wireGuidStr))
            throw new ArgumentException($"无法为模板 '{tpl.Id}' 生成有效 Wire GUID。", nameof(tpl));

        string canonicalType = NormalizeCardType(tpl.Type);
        string discriminator = MapTypeToDiscriminator(canonicalType);
        string canonicalSize = NormalizeCardSize(tpl.Size, canonicalType);
        string startingTier = NormalizeTier(tpl.StartingTier);
        var heroes = FilterOfficialHeroes(tpl.Heroes);
        var tags = FilterOfficialVisibleTags(tpl.Tags);
        var hiddenTags = FilterOfficialHiddenTags(tpl.HiddenTags);
        string artKey = ResolveNeutralArtKey(canonicalType, canonicalSize);

        string titleText = ResolveLocalizedTitle(tpl, loc);
        string? descText = ResolveLocalizedDescription(tpl, loc);
        var tooltips = ResolveLocalizedTooltips(tpl, loc, canonicalType, descText);
        int tooltipCount = tooltips.Count;

        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("$type", discriminator);

            switch (discriminator)
            {
                case "TCardItem":
                    WriteFourTiers(w, tpl, canonicalSize, tooltipCount);
                    WriteCleanEnchantments(w, tpl, loc);
                    w.WriteNull("Transform");
                    w.WriteNull("Quests");
                    break;

                case "TCardSkill":
                    WriteFourTiers(w, tpl, canonicalSize, tooltipCount);
                    break;

                case "TCardEncounterStep":
                    w.WriteBoolean("IsReselectable", tpl.IsReselectable ?? false);
                    w.WriteNull("NextEncounterOnSelection");
                    WriteEncounterCommonFields(w, tpl, defaultExp: 0, canonicalSize);
                    break;

                case "TCardEncounterEvent":
                    w.WriteNull("SelectionContext");
                    w.WriteNull("NextEncounterOnSelection");
                    w.WriteNull("SelectionRequirements");
                    WriteEncounterCommonFields(w, tpl, defaultExp: 1, canonicalSize);
                    break;

                case "TCardEncounterCombat":
                    WriteCombatEncounterFields(w, tpl, resolveMonsterGuid);
                    WriteEncounterCommonFields(w, tpl, defaultExp: 0, canonicalSize);
                    break;

                case "TCardEncounterPedestal":
                    w.WritePropertyName("Behavior");
                    w.WriteStartObject();
                    w.WriteString("$type", "TPedestalBehaviorUpgrade");
                    w.WriteEndObject();
                    w.WriteNull("SelectionCriteria");
                    WriteEncounterCommonFields(w, tpl, defaultExp: 0, canonicalSize);
                    break;
            }

            // TCardBase 共有字段
            w.WriteString("Type", canonicalType);
            w.WriteString("Id", wireGuidStr);
            w.WriteString("Version", "5.0.0");
            w.WriteString("InternalName", !string.IsNullOrWhiteSpace(tpl.InternalName) ? tpl.InternalName.Trim() : titleText);
            w.WriteString("InternalDescription", descText ?? string.Empty);
            w.WriteString("StartingTier", startingTier);
            w.WriteString("Size", canonicalSize);

            w.WritePropertyName("Heroes");
            w.WriteStartArray();
            for (int i = 0; i < heroes.Count; i++) w.WriteStringValue(heroes[i]);
            w.WriteEndArray();

            w.WritePropertyName("Tags");
            w.WriteStartArray();
            for (int i = 0; i < tags.Count; i++) w.WriteStringValue(tags[i]);
            w.WriteEndArray();

            w.WritePropertyName("HiddenTags");
            w.WriteStartArray();
            for (int i = 0; i < hiddenTags.Count; i++) w.WriteStringValue(hiddenTags[i]);
            w.WriteEndArray();

            w.WriteString("ArtKey", artKey);
            w.WriteString("SpawningEligibility", "Never");
            w.WriteString("TranslationKey", string.Empty);
            w.WriteString("AudioKey", "Invalid");

            WriteLocalizationBlock(w, titleText, descText, tooltips);

            w.WritePropertyName("Abilities");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WritePropertyName("Auras");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 将 93 枚海克斯强化元数据合成为原生独立 `TCardSkill` 行字节（零借壳，4 阶 Tiers 完整，纯官方枚举）。
    /// </summary>
    public static byte[] SynthesizeHextechCardJsonBytes(HextechAugmentMetadata meta)
    {
        ArgumentNullException.ThrowIfNull(meta);

        string wireGuidStr = HextechAugmentCatalog.ComputeVirtualGuidString(meta.Id);
        string startingTier = meta.Tier switch
        {
            HextechTier.Silver => "Silver",
            HextechTier.Gold => "Gold",
            _ => "Diamond"
        };
        string titleZh = $"【{meta.TierZh}海克斯】{meta.NameZh}";
        string descZh = meta.DescZh ?? string.Empty;
        string artKey = ResolveNeutralArtKey("Skill", "Small");

        var tooltips = new List<(string Text, string TooltipType)>();
        if (!string.IsNullOrWhiteSpace(descZh))
            tooltips.Add((descZh, "Passive"));

        using var ms = new MemoryStream(768);
        using (var w = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("$type", "TCardSkill");
            w.WriteString("StartingTier", startingTier);

            w.WritePropertyName("Tiers");
            w.WriteStartObject();
            for (int ti = 0; ti < RequiredFourTiers.Length; ti++)
            {
                w.WritePropertyName(RequiredFourTiers[ti]);
                w.WriteStartObject();
                w.WritePropertyName("Attributes");
                w.WriteStartObject();
                w.WriteEndObject();
                w.WritePropertyName("AbilityIds");
                w.WriteStartArray();
                w.WriteEndArray();
                w.WritePropertyName("AuraIds");
                w.WriteStartArray();
                w.WriteEndArray();
                w.WritePropertyName("TooltipIds");
                w.WriteStartArray();
                for (int idx = 0; idx < tooltips.Count; idx++)
                    w.WriteNumberValue(idx);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndObject();

            w.WriteString("Type", "Skill");
            w.WriteString("Id", wireGuidStr);
            w.WriteString("Version", "5.0.0");
            w.WriteString("InternalName", $"[Hextech:{meta.Tier}] {meta.NameEn}");
            w.WriteString("InternalDescription", descZh);
            w.WriteString("Size", "Small");

            w.WritePropertyName("Heroes");
            w.WriteStartArray();
            w.WriteStringValue("Common");
            w.WriteEndArray();

            w.WritePropertyName("Tags");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WritePropertyName("HiddenTags");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WriteString("ArtKey", artKey);
            w.WriteString("SpawningEligibility", "Never");
            w.WriteString("TranslationKey", string.Empty);
            w.WriteString("AudioKey", "Invalid");

            WriteLocalizationBlock(w, titleZh, descZh, tooltips);

            w.WritePropertyName("Abilities");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WritePropertyName("Auras");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// 将自定义 <see cref="MonsterTemplate"/> 合成为原生独立 `TMonster` 行字节，供客户端 `Data.GetStatic().GetMonsterById` 原生读取。
    /// </summary>
    public static byte[] SynthesizeMonsterJsonBytes(
        MonsterTemplate monster,
        Func<string, string>? resolveCardWireGuid = null)
    {
        ArgumentNullException.ThrowIfNull(monster);

        string monsterGuidStr = ResolveMonsterGuidString(monster.Id);
        if (string.IsNullOrEmpty(monsterGuidStr))
            throw new ArgumentException($"无法为野怪模板 '{monster.Id}' 生成有效 GUID。", nameof(monster));

        string ResolveCardId(string? rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId)) return string.Empty;
            string? customResolved = resolveCardWireGuid?.Invoke(rawId.Trim());
            if (!string.IsNullOrWhiteSpace(customResolved) && Guid.TryParse(customResolved, out var g) && g != Guid.Empty)
                return g.ToString("D");
            return ResolveWireGuidString(rawId);
        }

        var playerAttrs = FilterOfficialPlayerAttributes(monster.Player?.Attributes);
        if (!playerAttrs.ContainsKey("HealthMax") || playerAttrs["HealthMax"] <= 0)
            playerAttrs["HealthMax"] = 300;
        if (!playerAttrs.ContainsKey("Level") || playerAttrs["Level"] <= 0)
            playerAttrs["Level"] = 1;
        if (!playerAttrs.ContainsKey("Prestige"))
            playerAttrs["Prestige"] = 50;

        int unlockedSlots = monster.Player?.Hand?.UnlockedSlots is > 0 ? monster.Player.Hand.UnlockedSlots : 1023;
        int stashUnlockedSlots = monster.Player?.Stash?.UnlockedSlots is > 0 ? monster.Player.Stash.UnlockedSlots : 1023;

        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms, CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("Id", monsterGuidStr);
            w.WriteString("Version", "5.0.0");
            w.WriteString("InternalName", !string.IsNullOrWhiteSpace(monster.InternalName) ? monster.InternalName.Trim() : monster.Id);

            w.WritePropertyName("Player");
            w.WriteStartObject();

            w.WritePropertyName("Attributes");
            w.WriteStartObject();
            foreach (var (k, v) in playerAttrs)
                w.WriteNumber(k, v);
            w.WriteEndObject();

            // Hand
            w.WritePropertyName("Hand");
            w.WriteStartObject();
            w.WriteNumber("UnlockedSlots", unlockedSlots);
            w.WritePropertyName("Items");
            w.WriteStartArray();
            if (monster.Player?.Hand?.Items != null)
            {
                int fallbackSocketIdx = 0;
                foreach (var item in monster.Player.Hand.Items)
                {
                    if (item == null) continue;
                    string itemGuid = ResolveCardId(item.TemplateId);
                    if (string.IsNullOrEmpty(itemGuid)) continue;

                    string? socketId = NormalizeSocketId(item.SocketId, ref fallbackSocketIdx);
                    string? ench = NormalizeEnchantmentType(item.EnchantmentType);
                    var itemAttrs = FilterOfficialCardAttributes(item.Attributes, suppressTiny: false);

                    w.WriteStartObject();
                    w.WriteString("$type", "TCardInstanceItem");
                    if (ench != null) w.WriteString("EnchantmentType", ench);
                    else w.WriteNull("EnchantmentType");
                    if (socketId != null) w.WriteString("SocketId", socketId);
                    else w.WriteNull("SocketId");
                    w.WriteString("TemplateId", itemGuid);
                    w.WriteString("TemplateVersion", "5.0.0");
                    w.WriteNull("InstanceId");
                    w.WriteString("Tier", NormalizeTier(item.Tier));
                    w.WritePropertyName("Attributes");
                    w.WriteStartObject();
                    foreach (var (ak, av) in itemAttrs)
                        w.WriteNumber(ak, av);
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WriteEndObject();

            // Stash
            w.WritePropertyName("Stash");
            w.WriteStartObject();
            w.WriteNumber("UnlockedSlots", stashUnlockedSlots);
            w.WritePropertyName("Items");
            w.WriteStartArray();
            w.WriteEndArray();
            w.WriteEndObject();

            // Skills
            w.WritePropertyName("Skills");
            w.WriteStartArray();
            if (monster.Player?.Skills != null)
            {
                foreach (var sk in monster.Player.Skills)
                {
                    if (sk == null) continue;
                    string skGuid = ResolveCardId(sk.TemplateId);
                    if (string.IsNullOrEmpty(skGuid)) continue;

                    var skAttrs = FilterOfficialCardAttributes(sk.Attributes, suppressTiny: false);
                    w.WriteStartObject();
                    w.WriteString("$type", "TCardInstanceSkill");
                    w.WriteString("TemplateId", skGuid);
                    w.WriteString("TemplateVersion", "5.0.0");
                    w.WriteNull("InstanceId");
                    w.WriteString("Tier", NormalizeTier(sk.Tier));
                    w.WritePropertyName("Attributes");
                    w.WriteStartObject();
                    foreach (var (ak, av) in skAttrs)
                        w.WriteNumber(ak, av);
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();

            // Socket
            w.WritePropertyName("Socket");
            w.WriteStartObject();
            w.WritePropertyName("Effects");
            w.WriteStartArray();
            w.WriteEndArray();
            w.WriteEndObject();

            // OtherArtKeys & Effects
            w.WritePropertyName("OtherArtKeys");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WritePropertyName("Effects");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WriteEndObject(); // Player
            w.WriteEndObject(); // TMonster
        }
        return ms.ToArray();
    }

    // ── 内部合成与枚举白名单净化辅助 ────────────────────────────────────────

    private static void WriteFourTiers(
        Utf8JsonWriter w,
        CardTemplate tpl,
        string canonicalSize,
        int tooltipCount)
    {
        bool suppressTiny = string.Equals(canonicalSize, "Small", StringComparison.OrdinalIgnoreCase);

        // 先构造跨阶回退基线（优先顶层 Attributes，其次任意已声明的最低品阶属性），确保 4 阶均完整无空缺
        var baseAttrs = FilterOfficialCardAttributes(tpl.Attributes, suppressTiny);
        Dictionary<string, int>? earliestExplicit = null;
        if (tpl.Tiers != null)
        {
            foreach (string tier in new[] { "Bronze", "Silver", "Gold", "Diamond", "Legendary" })
            {
                if (TryGetTierIgnoreCase(tpl.Tiers, tier, out var td) && td?.Attributes is { Count: > 0 })
                {
                    earliestExplicit = FilterOfficialCardAttributes(td.Attributes, suppressTiny);
                    break;
                }
            }
        }

        var running = new Dictionary<string, int>(baseAttrs, StringComparer.Ordinal);
        if (earliestExplicit != null)
        {
            foreach (var (k, v) in earliestExplicit)
                running.TryAdd(k, v);
        }

        w.WritePropertyName("Tiers");
        w.WriteStartObject();
        foreach (string tierName in RequiredFourTiers)
        {
            if (tpl.Tiers != null && TryGetTierIgnoreCase(tpl.Tiers, tierName, out var explicitTier) && explicitTier?.Attributes != null)
            {
                foreach (var (k, v) in FilterOfficialCardAttributes(explicitTier.Attributes, suppressTiny))
                    running[k] = v;
            }
            else if (tierName == "Diamond"
                && tpl.Tiers != null
                && TryGetTierIgnoreCase(tpl.Tiers, "Legendary", out var legTier)
                && legTier?.Attributes != null)
            {
                foreach (var (k, v) in FilterOfficialCardAttributes(legTier.Attributes, suppressTiny))
                    running[k] = v;
            }

            w.WritePropertyName(tierName);
            w.WriteStartObject();

            w.WritePropertyName("Attributes");
            w.WriteStartObject();
            foreach (var (ak, av) in running)
                w.WriteNumber(ak, av);
            w.WriteEndObject();

            w.WritePropertyName("AbilityIds");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WritePropertyName("AuraIds");
            w.WriteStartArray();
            w.WriteEndArray();

            w.WritePropertyName("TooltipIds");
            w.WriteStartArray();
            for (int i = 0; i < tooltipCount; i++)
                w.WriteNumberValue(i);
            w.WriteEndArray();

            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteCleanEnchantments(Utf8JsonWriter w, CardTemplate tpl, ILocalizationStore? loc)
    {
        if (tpl.Enchantments == null || tpl.Enchantments.Count == 0)
        {
            w.WriteNull("Enchantments");
            return;
        }

        var written = new Dictionary<string, EnchantmentData>(StringComparer.Ordinal);
        foreach (var (rawKey, data) in tpl.Enchantments)
        {
            if (data == null || string.IsNullOrWhiteSpace(rawKey)) continue;
            if (!OfficialEnchantmentsCanonical.TryGetValue(rawKey.Trim(), out string? canonicalKey)) continue;
            written[canonicalKey] = data;
        }

        if (written.Count == 0)
        {
            w.WriteNull("Enchantments");
            return;
        }

        w.WritePropertyName("Enchantments");
        w.WriteStartObject();
        foreach (var (enchName, data) in written)
        {
            var attrs = FilterOfficialCardAttributes(data.Attributes, suppressTiny: false);
            var tags = FilterOfficialVisibleTags(data.Tags);
            var hiddenTags = FilterOfficialHiddenTags(data.HiddenTags);

            w.WritePropertyName(enchName);
            w.WriteStartObject();

            w.WritePropertyName("Attributes");
            w.WriteStartObject();
            foreach (var (ak, av) in attrs)
                w.WriteNumber(ak, av);
            w.WriteEndObject();

            w.WritePropertyName("Abilities");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WritePropertyName("Auras");
            w.WriteStartObject();
            w.WriteEndObject();

            w.WritePropertyName("Tags");
            w.WriteStartArray();
            for (int i = 0; i < tags.Count; i++) w.WriteStringValue(tags[i]);
            w.WriteEndArray();

            w.WritePropertyName("HiddenTags");
            w.WriteStartArray();
            for (int i = 0; i < hiddenTags.Count; i++) w.WriteStringValue(hiddenTags[i]);
            w.WriteEndArray();

            w.WritePropertyName("Localization");
            w.WriteStartObject();
            w.WritePropertyName("Tooltips");
            w.WriteStartArray();
            if (data.Localization?.Tooltips != null)
            {
                for (int i = 0; i < data.Localization.Tooltips.Count; i++)
                {
                    var tip = data.Localization.Tooltips[i];
                    string? txt = loc?.GetLocalizedText(tip?.Content);
                    if (string.IsNullOrWhiteSpace(txt))
                        txt = tip?.Content?.Text;
                    if (string.IsNullOrWhiteSpace(txt)) continue;

                    string tipType = string.Equals(tip?.TooltipType, "Active", StringComparison.OrdinalIgnoreCase)
                        ? "Active"
                        : "Passive";
                    WriteTooltipEntry(w, txt.Trim(), tipType);
                }
            }
            w.WriteEndArray();
            w.WriteEndObject();

            w.WriteBoolean("HasAbilities", false);
            w.WriteBoolean("HasAuras", false);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteCombatEncounterFields(
        Utf8JsonWriter w,
        CardTemplate tpl,
        Func<string, string>? resolveMonsterGuid)
    {
        string? rawMonsterId = tpl.CombatantType?.MonsterTemplateId;
        string monsterGuidStr = string.Empty;
        if (!string.IsNullOrWhiteSpace(rawMonsterId))
        {
            string? customResolved = resolveMonsterGuid?.Invoke(rawMonsterId.Trim());
            if (!string.IsNullOrWhiteSpace(customResolved) && Guid.TryParse(customResolved, out var parsed) && parsed != Guid.Empty)
                monsterGuidStr = parsed.ToString("D");
            else
                monsterGuidStr = ResolveMonsterGuidString(rawMonsterId);
        }
        if (string.IsNullOrEmpty(monsterGuidStr))
            monsterGuidStr = ResolveMonsterGuidString(tpl.Id);

        int level = Math.Max(1, tpl.CombatantType?.Level ?? 1);

        w.WritePropertyName("CombatantType");
        w.WriteStartObject();
        w.WriteString("$type", "TCombatantMonster");
        w.WriteString("MonsterTemplateId", monsterGuidStr);
        w.WriteNumber("Level", level);
        w.WriteEndObject();

        w.WriteBoolean("SandstormEnabled", tpl.SandstormEnabled ?? true);
        w.WriteNumber("RewardCombatGold", Math.Max(0, tpl.RewardCombatGold ?? 0));
        w.WriteNumber("RewardCombatXp", Math.Max(0, tpl.RewardCombatXp ?? 0));

        WriteCombatReward(w, "RewardVictory", tpl.RewardVictory);
        WriteCombatReward(w, "RewardDefeat", tpl.RewardDefeat);
    }

    private static void WriteCombatReward(Utf8JsonWriter w, string propName, CombatRewardData? reward)
    {
        w.WritePropertyName(propName);
        w.WriteStartObject();
        w.WriteNull("SelectionContextRules");
        w.WriteNull("SpawnContext");
        w.WriteNumber("GoldReward", Math.Max(0, reward?.GoldReward ?? 0));
        w.WriteNumber("ExperienceReward", Math.Max(0, reward?.ExperienceReward ?? 0));
        w.WriteEndObject();
    }

    private static void WriteEncounterCommonFields(
        Utf8JsonWriter w,
        CardTemplate tpl,
        int defaultExp,
        string canonicalSize)
    {
        w.WriteBoolean("IsSingleSpawn", tpl.IsSingleSpawn ?? false);
        w.WriteBoolean("IsTakeover", false);
        w.WriteBoolean("ShouldProgressHour", tpl.ShouldProgressHour ?? true);
        w.WriteNumber("SpawningChance", 0.0);
        w.WriteNumber("SpawningChanceIncrement", 0.0);
        w.WriteNumber("ExperienceAwardUponSelection", tpl.ExperienceAwardUponSelection ?? defaultExp);

        var attrs = FilterOfficialCardAttributes(tpl.Attributes, suppressTiny: string.Equals(canonicalSize, "Small", StringComparison.OrdinalIgnoreCase));
        if (attrs.Count > 0)
        {
            w.WritePropertyName("Attributes");
            w.WriteStartObject();
            foreach (var (ak, av) in attrs)
                w.WriteNumber(ak, av);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("Attributes");
        }

        // NewSetIdOnExit 在原版客户端为 Guid?，Mod 替换集由服务端权威驱动，此处恒输出 null 防反序列化失败
        w.WriteNull("NewSetIdOnExit");
        if (!string.IsNullOrWhiteSpace(tpl.BoardOverride))
            w.WriteString("BoardOverride", tpl.BoardOverride.Trim());
        else
            w.WriteNull("BoardOverride");
        if (!string.IsNullOrWhiteSpace(tpl.Presentation))
            w.WriteString("Presentation", tpl.Presentation.Trim());
        else
            w.WriteNull("Presentation");
    }

    private static void WriteLocalizationBlock(
        Utf8JsonWriter w,
        string titleText,
        string? descText,
        List<(string Text, string TooltipType)> tooltips)
    {
        w.WritePropertyName("Localization");
        w.WriteStartObject();

        w.WritePropertyName("Title");
        w.WriteStartObject();
        w.WriteString("Key", string.Empty);
        w.WriteString("Text", titleText);
        w.WriteEndObject();

        if (!string.IsNullOrWhiteSpace(descText))
        {
            w.WritePropertyName("Description");
            w.WriteStartObject();
            w.WriteString("Key", string.Empty);
            w.WriteString("Text", descText);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("Description");
        }

        w.WriteNull("FlavorText");

        w.WritePropertyName("Tooltips");
        w.WriteStartArray();
        for (int i = 0; i < tooltips.Count; i++)
            WriteTooltipEntry(w, tooltips[i].Text, tooltips[i].TooltipType);
        w.WriteEndArray();

        w.WriteEndObject();
    }

    private static void WriteTooltipEntry(Utf8JsonWriter w, string text, string tooltipType)
    {
        w.WriteStartObject();
        w.WritePropertyName("Content");
        w.WriteStartObject();
        w.WriteString("Key", string.Empty);
        w.WriteString("Text", text);
        w.WriteEndObject();
        w.WriteString("TooltipType", tooltipType);
        w.WriteNull("TooltipCondition");
        w.WriteNull("Prerequisites");
        w.WriteEndObject();
    }

    private static string ResolveLocalizedTitle(CardTemplate tpl, ILocalizationStore? loc)
    {
        string? resolved = loc?.GetLocalizedTitle(tpl);
        if (!string.IsNullOrWhiteSpace(resolved))
            return resolved.Trim();
        if (!string.IsNullOrWhiteSpace(tpl.Localization?.Title?.Text))
            return tpl.Localization.Title.Text.Trim();
        if (!string.IsNullOrWhiteSpace(tpl.InternalName))
            return tpl.InternalName.Trim();
        return tpl.Id ?? string.Empty;
    }

    private static string? ResolveLocalizedDescription(CardTemplate tpl, ILocalizationStore? loc)
    {
        string? resolved = loc?.GetLocalizedText(tpl.Localization?.Description);
        if (!string.IsNullOrWhiteSpace(resolved))
            return resolved.Trim();
        if (!string.IsNullOrWhiteSpace(tpl.Localization?.Description?.Text))
            return tpl.Localization.Description.Text.Trim();
        if (!string.IsNullOrWhiteSpace(tpl.InternalDescription))
            return tpl.InternalDescription.Trim();
        return null;
    }

    private static List<(string Text, string TooltipType)> ResolveLocalizedTooltips(
        CardTemplate tpl,
        ILocalizationStore? loc,
        string canonicalType,
        string? fallbackDescText)
    {
        var list = new List<(string Text, string TooltipType)>();
        if (tpl.Localization?.Tooltips != null)
        {
            for (int i = 0; i < tpl.Localization.Tooltips.Count; i++)
            {
                var entry = tpl.Localization.Tooltips[i];
                if (entry == null) continue;
                string? text = loc?.GetLocalizedText(entry.Content);
                if (string.IsNullOrWhiteSpace(text))
                    text = entry.Content?.Text;
                if (string.IsNullOrWhiteSpace(text)) continue;

                string tipType = string.Equals(entry.TooltipType, "Active", StringComparison.OrdinalIgnoreCase)
                    ? "Active"
                    : "Passive";
                list.Add((text.Trim(), tipType));
            }
        }

        // 与 SynthesizeHextechCardJsonBytes 对齐：原版 Item/Skill 正文 100% 依赖 Localization.Tooltips + Tiers[*].TooltipIds，
        // 当自定义 Item/Skill 无显式词条但 descText 非空时自动生成 1 条 Passive Tooltip，防止客户端悬停显示空白。
        if (list.Count == 0
            && (string.Equals(canonicalType, "Item", StringComparison.Ordinal)
                || string.Equals(canonicalType, "Skill", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(fallbackDescText))
        {
            list.Add((fallbackDescText.Trim(), "Passive"));
        }

        return list;
    }

    private static bool TryGetTierIgnoreCase(Dictionary<string, TierData> tiers, string tierName, out TierData? data)
    {
        if (tiers.TryGetValue(tierName, out data))
            return true;
        foreach (var kv in tiers)
        {
            if (string.Equals(kv.Key, tierName, StringComparison.OrdinalIgnoreCase))
            {
                data = kv.Value;
                return true;
            }
        }
        data = null;
        return false;
    }

    private static string NormalizeCardType(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType)) return "Item";
        return rawType.Trim() switch
        {
            var s when s.Equals("Item", StringComparison.OrdinalIgnoreCase) => "Item",
            var s when s.Equals("Skill", StringComparison.OrdinalIgnoreCase) => "Skill",
            var s when s.Equals("EncounterStep", StringComparison.OrdinalIgnoreCase) => "EncounterStep",
            var s when s.Equals("EventEncounter", StringComparison.OrdinalIgnoreCase) => "EventEncounter",
            var s when s.Equals("CombatEncounter", StringComparison.OrdinalIgnoreCase) => "CombatEncounter",
            var s when s.Equals("PedestalEncounter", StringComparison.OrdinalIgnoreCase) => "PedestalEncounter",
            _ => "Item"
        };
    }

    private static string MapTypeToDiscriminator(string canonicalType) => canonicalType switch
    {
        "Item" => "TCardItem",
        "Skill" => "TCardSkill",
        "EncounterStep" => "TCardEncounterStep",
        "EventEncounter" => "TCardEncounterEvent",
        "CombatEncounter" => "TCardEncounterCombat",
        "PedestalEncounter" => "TCardEncounterPedestal",
        _ => "TCardItem"
    };

    private static string NormalizeCardSize(string? rawSize, string canonicalType)
    {
        if (!string.IsNullOrWhiteSpace(rawSize) && OfficialSizesCanonical.TryGetValue(rawSize.Trim(), out var canonical))
            return canonical;
        return string.Equals(canonicalType, "Skill", StringComparison.Ordinal) ? "Small" : "Medium";
    }

    private static string NormalizeTier(string? rawTier)
    {
        if (!string.IsNullOrWhiteSpace(rawTier) && OfficialTiersCanonical.TryGetValue(rawTier.Trim(), out var canonical))
            return canonical;
        return "Bronze";
    }

    private static List<string> FilterOfficialHeroes(List<string>? rawHeroes)
    {
        var result = new List<string>();
        if (rawHeroes != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in rawHeroes)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string trimmed = raw.Trim();
                if (string.Equals(trimmed, "Any", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase))
                {
                    return ["Common"];
                }
                if (OfficialHeroesCanonical.TryGetValue(trimmed, out var canonical) && seen.Add(canonical))
                    result.Add(canonical);
            }
        }
        if (result.Count == 0)
            result.Add("Common");
        return result;
    }

    private static List<string> FilterOfficialVisibleTags(List<string>? rawTags)
    {
        var result = new List<string>();
        if (rawTags == null || rawTags.Count == 0) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawTags)
        {
            if (!CardTagContract.IsOfficialVisibleCardTag(raw))
                continue;
            if (OfficialVisibleTagsCanonical.TryGetValue(raw!.Trim(), out var canonical) && seen.Add(canonical))
                result.Add(canonical);
        }
        return result;
    }

    private static List<string> FilterOfficialHiddenTags(List<string>? rawHiddenTags)
    {
        var result = new List<string>();
        if (rawHiddenTags == null || rawHiddenTags.Count == 0) return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawHiddenTags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (OfficialHiddenTagsCanonical.TryGetValue(raw.Trim(), out var canonical) && seen.Add(canonical))
                result.Add(canonical);
        }
        return result;
    }

    private static Dictionary<string, int> FilterOfficialCardAttributes(
        Dictionary<string, double>? rawAttrs,
        bool suppressTiny)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (rawAttrs == null || rawAttrs.Count == 0) return result;

        foreach (var (rawKey, val) in rawAttrs)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || !double.IsFinite(val)) continue;
            if (!OfficialCardAttributesCanonical.TryGetValue(rawKey.Trim(), out var canonical)) continue;
            if (suppressTiny && string.Equals(canonical, "Tiny", StringComparison.Ordinal)) continue;
            double rounded = Math.Round(val);
            int intVal = rounded >= int.MaxValue ? int.MaxValue : (rounded <= int.MinValue ? int.MinValue : (int)rounded);
            result[canonical] = intVal;
        }
        return result;
    }

    private static Dictionary<string, int> FilterOfficialPlayerAttributes(Dictionary<string, double>? rawAttrs)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (rawAttrs == null || rawAttrs.Count == 0) return result;

        foreach (var (rawKey, val) in rawAttrs)
        {
            if (string.IsNullOrWhiteSpace(rawKey) || !double.IsFinite(val)) continue;
            if (!OfficialPlayerAttributesCanonical.TryGetValue(rawKey.Trim(), out var canonical)) continue;
            double rounded = Math.Round(val);
            int intVal = rounded >= int.MaxValue ? int.MaxValue : (rounded <= int.MinValue ? int.MinValue : (int)rounded);
            result[canonical] = intVal;
        }
        return result;
    }

    private static string? NormalizeEnchantmentType(string? rawEnch)
    {
        if (string.IsNullOrWhiteSpace(rawEnch)) return null;
        return OfficialEnchantmentsCanonical.TryGetValue(rawEnch.Trim(), out var canonical) ? canonical : null;
    }

    private static string? NormalizeSocketId(string? rawSocketId, ref int fallbackIdx)
    {
        if (!string.IsNullOrWhiteSpace(rawSocketId))
        {
            string trimmed = rawSocketId.Trim();
            if (OfficialSocketsCanonical.TryGetValue(trimmed, out var canonical))
                return canonical;
            if (int.TryParse(trimmed, out int num) && num >= 0 && num <= 9)
                return $"Socket_{num}";
        }
        if (fallbackIdx >= 0 && fallbackIdx <= 9)
            return $"Socket_{fallbackIdx++}";
        return "Socket_9";
    }

    private static Guid ComputeUuidV5(Guid namespaceId, string name)
    {
        Span<byte> nsBytes = stackalloc byte[16];
        namespaceId.TryWriteBytes(nsBytes, bigEndian: true, out _);

        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] combined = new byte[16 + nameBytes.Length];
        nsBytes.CopyTo(combined);
        Buffer.BlockCopy(nameBytes, 0, combined, 16, nameBytes.Length);

        byte[] hash = SHA1.HashData(combined);
        Span<byte> outBytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(outBytes);
        outBytes[6] = (byte)((outBytes[6] & 0x0F) | 0x50); // RFC 4122 Version 5
        outBytes[8] = (byte)((outBytes[8] & 0x3F) | 0x80); // RFC 4122 Variant 10xx
        return new Guid(outBytes, bigEndian: true);
    }
}
