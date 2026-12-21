using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Models;

namespace BazaarCore.Mods;

/// <summary>
/// Mod 内容目录映射（对应 mod.json 中的 contentRoots 字段）。
/// </summary>
public sealed class ModContentRoots
{
    [JsonPropertyName("cards")]
    public string Cards { get; set; } = "cards/*.json";

    [JsonPropertyName("patches")]
    public string Patches { get; set; } = "patches/*.json";

    [JsonPropertyName("events")]
    public string Events { get; set; } = "events/*.json";

    [JsonPropertyName("modes")]
    public string Modes { get; set; } = "modes/*.json";

    [JsonPropertyName("mechanics")]
    public string Mechanics { get; set; } = "mechanics/*.json";

    [JsonPropertyName("localization")]
    public string Localization { get; set; } = "localization/zh-CN.json";

    [JsonPropertyName("assets")]
    public string Assets { get; set; } = "assets/*.png";

    [JsonPropertyName("artManifest")]
    public string? ArtManifest { get; set; } = "assets/art_manifest.json";

    [JsonPropertyName("heroPortraits")]
    public string HeroPortraits { get; set; } = "hero_portraits.json";
}

/// <summary>
/// 单个 Mod 清单与安全隔离声明（完整对应 mods/&lt;mod-id&gt;/mod.json）。
/// </summary>
public sealed class ModManifest
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    /// <summary>全局唯一 Mod 标识（小写字母/数字/连字符，如 dragon-forge）。</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>兼容旧契约别名：等价于 <see cref="Id"/>。</summary>
    [JsonIgnore]
    public string ModId
    {
        get => Id;
        set => Id = value;
    }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>兼容旧契约别名：等价于 <see cref="Name"/>。</summary>
    [JsonIgnore]
    public string DisplayName
    {
        get => Name;
        set => Name = value;
    }

    /// <summary>兼容中文展示名别名 displayNameZh（当 name 为空时自动回填）。</summary>
    [JsonPropertyName("displayNameZh")]
    public string? DisplayNameZh
    {
        get => string.IsNullOrWhiteSpace(Name) ? null : Name;
        set
        {
            if (string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(value))
                Name = value.Trim();
        }
    }

    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>兼容中文简介别名 descriptionZh（当 description 为空时自动回填）。</summary>
    [JsonPropertyName("descriptionZh")]
    public string? DescriptionZh
    {
        get => string.IsNullOrWhiteSpace(Description) ? null : Description;
        set
        {
            if (string.IsNullOrWhiteSpace(Description) && !string.IsNullOrWhiteSpace(value))
                Description = value.Trim();
        }
    }

    [JsonPropertyName("coreApiVersion")]
    public string CoreApiVersion { get; set; } = "2.0.0";

    [JsonPropertyName("minServerVersion")]
    public string MinServerVersion { get; set; } = "2.0.0";

    [JsonPropertyName("minLauncherVersion")]
    public string MinLauncherVersion { get; set; } = "2.0.0";

    [JsonPropertyName("minGameDataVersion")]
    public string MinGameDataVersion { get; set; } = "5.0.0";

    /// <summary>启用范围：singleplayer-only | multiplayer-safe | cosmetic-only。</summary>
    [JsonPropertyName("scope")]
    public string Scope { get; set; } = "multiplayer-safe";

    /// <summary>
    /// 显式纯视觉皮肤包标记（与 scope == "cosmetic-only" 双向对齐）：
    /// 仅包含卡牌立绘替换（CustomArtFile / ArtRect）与英雄立绘覆写（HeroPortraits），零数值/技能/事件改动，不污染排行榜与幽灵池。
    /// </summary>
    [JsonPropertyName("isVisualOnly")]
    public bool IsVisualOnly { get; set; } = false;

    /// <summary>可选：在 mod.json 内联声明的英雄立绘/皮肤覆写列表（可与 hero_portraits.json 合并）。</summary>
    [JsonPropertyName("heroPortraits")]
    public List<HeroPortraitOverride>? HeroPortraits { get; set; }

    /// <summary>
    /// 是否允许影响标准镜像池（规范默认 false，即包含自定义卡的对局默认强制隔离至自定义幽灵池，绝不污染标准镜像池）。
    /// </summary>
    [JsonPropertyName("affectsGhostPool")]
    public bool AffectsGhostPool { get; set; } = false;

    /// <summary>强制隔离标准幽灵池的显式语义标记（仅 cosmetic-only / isVisualOnly 且无玩法改动时可免隔离）。</summary>
    [JsonIgnore]
    public bool ForcesGhostPoolIsolation =>
        (!IsVisualOnly && !string.Equals(Scope, "cosmetic-only", StringComparison.OrdinalIgnoreCase)) || AffectsGhostPool;

    [JsonPropertyName("dependencies")]
    public List<string> Dependencies { get; set; } = new();

    /// <summary>是否默认全局启用（默认 false，防止未显式选择的玩法 Mod 自动注入并污染标准对局；需由管理员显式启用或由玩家在自定义规则/房间中按需选择）。</summary>
    [JsonPropertyName("enabledByDefault")]
    public bool EnabledByDefault { get; set; } = false;

    /// <summary>同拓扑层加载顺序权重（数值越小越优先加载，默认 100）。</summary>
    [JsonPropertyName("loadOrder")]
    public int LoadOrder { get; set; } = 100;

    [JsonPropertyName("contentRoots")]
    public ModContentRoots ContentRoots { get; set; } = new();
}

/// <summary>
/// 英雄立绘 / 皮肤覆写定义（纯视觉换肤底座，支持双端静态高清立绘替换原版 Spine 动态骨架）。
/// </summary>
public sealed class HeroPortraitOverride
{
    public const string BindingKeyPrefix = "hero_portrait:";

    public static string MakeBindingKey(string hero)
        => $"{BindingKeyPrefix}{(hero ?? string.Empty).Trim()}";

    /// <summary>目标英雄名（Vanessa / Pygmalien / Dooley / Mak / Stelle / Jules / Karnok / Hero8）。</summary>
    [JsonPropertyName("hero")]
    public string Hero { get; set; } = string.Empty;

    /// <summary>相对 assets/ 的 PNG/JPG 路径（严禁 WebP）。</summary>
    [JsonPropertyName("customArtFile")]
    public string CustomArtFile { get; set; } = string.Empty;

    /// <summary>立绘局部缩放（0.3 ~ 3.0，默认 1.0）。</summary>
    [JsonPropertyName("scale")]
    public float Scale { get; set; } = 1.0f;

    /// <summary>立绘局部 X 偏移（-500 ~ 500，默认 0）。</summary>
    [JsonPropertyName("offsetX")]
    public float OffsetX { get; set; } = 0.0f;

    /// <summary>立绘局部 Y 偏移（-500 ~ 500，默认 0）。</summary>
    [JsonPropertyName("offsetY")]
    public float OffsetY { get; set; } = 0.0f;

    /// <summary>是否停用原版 Spine 动态骨架，防止与自定义静态立绘重叠穿模（默认 true）。</summary>
    [JsonPropertyName("hideAnimatedSpine")]
    public bool HideAnimatedSpine { get; set; } = true;

    /// <summary>
    /// 可选目标皮肤限定：留空或 "*" 表示覆盖该英雄全部皮肤；"default" 表示仅替换该英雄默认原皮（不覆盖衣柜内装备的其他原版皮肤）；
    /// 也可填写具体原版皮肤内部名（如 "Skin_VAN_01b"）或 Collectible GUID。
    /// </summary>
    [JsonPropertyName("targetSkinId")]
    public string? TargetSkinId { get; set; }
}

/// <summary>
/// 自定义卡图裁剪与尺寸声明。
/// </summary>
public sealed class CustomCardArtRect
{
    [JsonPropertyName("width")]
    public int Width { get; set; } = 512;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 512;

    [JsonPropertyName("cropMode")]
    public string CropMode { get; set; } = "cover";
}

/// <summary>
/// 兼容嵌套形态的自定义卡图声明（customArt: { logicalPath, sha256, width, height, cropMode }）。
/// </summary>
public sealed class CustomCardArtSpec
{
    [JsonPropertyName("logicalPath")]
    public string? LogicalPath { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; } = 512;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 512;

    [JsonPropertyName("cropMode")]
    public string CropMode { get; set; } = "cover";
}

/// <summary>
/// 兼容嵌套形态的自定义事件调度声明（schedule: { minDay, maxDay, weight, hours, oncePerRun, chainOnly }）。
/// </summary>
public sealed class CustomEventSchedule
{
    [JsonPropertyName("minDay")]
    public int? MinDay { get; set; }

    [JsonPropertyName("maxDay")]
    public int? MaxDay { get; set; }

    [JsonPropertyName("weight")]
    public double? Weight { get; set; }

    [JsonPropertyName("hours")]
    public List<int>? Hours { get; set; }

    [JsonPropertyName("oncePerRun")]
    public bool OncePerRun { get; set; }

    [JsonPropertyName("chainOnly")]
    public bool ChainOnly { get; set; }

    [JsonPropertyName("difficultySlot")]
    public string? DifficultySlot { get; set; }
}

/// <summary>
/// 自定义卡牌 / 技能 / 奇遇事件 / 奇遇步骤 / 野怪战斗定义（对应 mods/&lt;mod-id&gt;/cards/*.json）。
/// 零借壳（Zero-Shell）架构下，每张自定义卡由 <see cref="StandaloneCardIdentity"/> 确定性生成独立 RFC 4122 UUIDv5 并自动绑定纯净中性 ArtKey，彻底告别借用原版载体壳。
/// </summary>
public sealed class CustomCardDefinition
{
    /// <summary>支持的所有自定义卡牌 Type 白名单。</summary>
    public static readonly IReadOnlySet<string> SupportedCardTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "Item", "Skill", "EventEncounter", "EncounterStep", "PedestalEncounter", "CombatEncounter"
    };

    /// <summary>自定义唯一模板 ID（建议 &lt;mod-id&gt;:&lt;card-slug&gt; 或独立 GUID）。</summary>
    [JsonPropertyName("customId")]
    public string CustomId { get; set; } = string.Empty;

    /// <summary>已废弃：仅保留向后兼容反序列化老 Mod JSON，引擎 100% 忽略不再借壳。</summary>
    [Obsolete("零借壳架构已废弃原版载体壳，引擎 100% 忽略此字段并自动为自定义卡生成独立 UUIDv5。")]
    [JsonPropertyName("baseVisualTemplateId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseVisualTemplateId { get; set; }

    /// <summary>卡牌类型：Item | Skill | EventEncounter | EncounterStep | PedestalEncounter | CombatEncounter。</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "Item";

    /// <summary>尺寸：Small | Medium | Large（Item 必检与载体一致）。</summary>
    [JsonPropertyName("size")]
    public string Size { get; set; } = "Medium";

    [JsonPropertyName("startingTier")]
    public string StartingTier { get; set; } = "Bronze";

    [JsonPropertyName("spawningEligibility")]
    public string SpawningEligibility { get; set; } = "Always";

    [JsonPropertyName("heroes")]
    public List<string> Heroes { get; set; } = new();

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    [JsonPropertyName("hiddenTags")]
    public List<string> HiddenTags { get; set; } = new();

    [JsonPropertyName("titleZh")]
    public string TitleZh { get; set; } = string.Empty;

    /// <summary>兼容别名 nameZh（例如示例 Mod 的 cards/custom_cards.json）。</summary>
    [JsonPropertyName("nameZh")]
    public string? NameZhAlias
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(TitleZh) && !string.IsNullOrWhiteSpace(value))
                TitleZh = value.Trim();
        }
    }

    [JsonPropertyName("titleEn")]
    public string? TitleEn { get; set; }

    /// <summary>兼容别名 internalName。</summary>
    [JsonPropertyName("internalName")]
    public string? InternalNameAlias
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(TitleEn) && !string.IsNullOrWhiteSpace(value))
                TitleEn = value.Trim();
        }
    }

    [JsonPropertyName("descZh")]
    public string DescZh { get; set; } = string.Empty;

    [JsonPropertyName("descEn")]
    public string? DescEn { get; set; }

    [JsonPropertyName("activeTooltipsZh")]
    public List<string> ActiveTooltipsZh { get; set; } = new();

    [JsonPropertyName("passiveTooltipsZh")]
    public List<string> PassiveTooltipsZh { get; set; } = new();

    [JsonPropertyName("enchantTooltipsZh")]
    public Dictionary<string, List<string>> EnchantTooltipsZh { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("activeTooltipsEn")]
    public List<string>? ActiveTooltipsEn { get; set; }

    [JsonPropertyName("passiveTooltipsEn")]
    public List<string>? PassiveTooltipsEn { get; set; }

    [JsonPropertyName("enchantTooltipsEn")]
    public Dictionary<string, List<string>>? EnchantTooltipsEn { get; set; }

    /// <summary>Mod 目录内相对贴图路径（如 assets/ember_anvil.png）。</summary>
    [JsonPropertyName("customArtFile")]
    public string? CustomArtFile { get; set; }

    /// <summary>D3-P1-12：可选奇遇/遭遇独立背景图路径（如 assets/event_bg.png）。</summary>
    [JsonPropertyName("customBgArtFile")]
    public string? CustomBgArtFile { get; set; }

    /// <summary>兼容嵌套对象 customArt（自动回填 CustomArtFile 与 ArtRect）。</summary>
    [JsonPropertyName("customArt")]
    public CustomCardArtSpec? CustomArt
    {
        get => null;
        set
        {
            if (value == null) return;
            if (string.IsNullOrWhiteSpace(CustomArtFile) && !string.IsNullOrWhiteSpace(value.LogicalPath))
                CustomArtFile = value.LogicalPath.Trim();
            if (ArtRect == null && (value.Width > 0 || value.Height > 0))
            {
                ArtRect = new CustomCardArtRect
                {
                    Width = value.Width > 0 ? value.Width : 512,
                    Height = value.Height > 0 ? value.Height : 512,
                    CropMode = string.IsNullOrWhiteSpace(value.CropMode) ? "cover" : value.CropMode
                };
            }
        }
    }

    [JsonPropertyName("artRect")]
    public CustomCardArtRect? ArtRect { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }

    [JsonPropertyName("attributes")]
    public Dictionary<string, double>? Attributes { get; set; }

    [JsonPropertyName("tiers")]
    public Dictionary<string, TierData>? Tiers { get; set; }

    [JsonPropertyName("enchantments")]
    public Dictionary<string, EnchantmentData>? Enchantments { get; set; }

    /// <summary>P1-16：是否显式禁用默认标准附魔兼容集自动合成（true 时仅保留作者在 enchantments 中手写的附魔）。</summary>
    [JsonPropertyName("disableAutoEnchantments")]
    public bool DisableAutoEnchantments { get; set; }

    /// <summary>P1-16：显式排除的标准附魔名称列表（如 ["Icy", "Toxic"]，大小写不敏感；无论是否自动合成均从有效附魔集中剔除）。</summary>
    [JsonPropertyName("disabledEnchantments")]
    public List<string>? DisabledEnchantments { get; set; }

    [JsonPropertyName("abilities")]
    public Dictionary<string, AbilityDefinition> Abilities { get; set; } = new();

    [JsonPropertyName("auras")]
    public Dictionary<string, AuraDefinition> Auras { get; set; } = new();

    [JsonPropertyName("quests")]
    public List<QuestDefinition>? Quests { get; set; }

    /// <summary>V14 挂载到本卡牌的开放自定义沙盒机制列表。</summary>
    [JsonPropertyName("customMechanics")]
    public List<CardMechanicAttachment>? CustomMechanics { get; set; }

    /// <summary>可选：卡牌级直配实时数值徽章列表（不依赖机制钩子即可展示任意 Custom_0..Custom_9 或原生属性）。</summary>
    [JsonPropertyName("counterDisplays")]
    public List<MechanicCounterDisplay>? CounterDisplays { get; set; }

    [JsonPropertyName("selectionContext")]
    public SelectionContextData? SelectionContext { get; set; }

    [JsonPropertyName("selectionRequirements")]
    public RuleNode? SelectionRequirements { get; set; }

    [JsonPropertyName("selectionCriteria")]
    public RuleNode? SelectionCriteria { get; set; }

    [JsonPropertyName("nextEncounterOnSelection")]
    public List<NextEncounterOption>? NextEncounterOnSelection { get; set; }

    /// <summary>兼容奇遇步骤单目标跳转别名 nextEventId（自动并入 NextEncounterOnSelection 参与环检测）。</summary>
    [JsonPropertyName("nextEventId")]
    public string? NextEventId
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            NextEncounterOnSelection ??= new List<NextEncounterOption>();
            string target = value.Trim();
            if (!NextEncounterOnSelection.Any(x => string.Equals(x.Id, target, StringComparison.OrdinalIgnoreCase)))
                NextEncounterOnSelection.Add(new NextEncounterOption { Id = target, Weight = 1.0 });
        }
    }

    [JsonPropertyName("combatantType")]
    public RuleNode? CombatantType { get; set; }

    [JsonPropertyName("sandstormEnabled")]
    public bool? SandstormEnabled { get; set; }

    [JsonPropertyName("rewardCombatGold")]
    public int? RewardCombatGold { get; set; }

    [JsonPropertyName("rewardCombatXp")]
    public int? RewardCombatXp { get; set; }

    [JsonPropertyName("newSetIdOnExit")]
    public string? NewSetIdOnExit { get; set; }

    /// <summary>动态 Boss 类型（例如 DayStartPlayerMirror）。</summary>
    [JsonPropertyName("bossType")]
    public string? BossType { get; set; }

    /// <summary>动态 Boss 生命倍率（如 1.25 表示 +25% 生命）。</summary>
    [JsonPropertyName("bossHpMultiplier")]
    public double? BossHpMultiplier { get; set; }

    /// <summary>动态 Boss 固定附加专属技能 ID 列表。</summary>
    [JsonPropertyName("bossBonusSkillIds")]
    public List<string>? BossBonusSkillIds { get; set; }

    [JsonPropertyName("rewardVictory")]
    public CombatRewardData? RewardVictory { get; set; }

    [JsonPropertyName("rewardDefeat")]
    public CombatRewardData? RewardDefeat { get; set; }

    /// <summary>P1-04：Mod 自定义遭遇场景切板键（原样透传至 CardTemplate.BoardOverride）。</summary>
    [JsonPropertyName("boardOverride")]
    public string? BoardOverride { get; set; }

    /// <summary>Mod 特殊卖出原语：ExactCloneLeftmostItem | ReverseHandDirections。</summary>
    [JsonPropertyName("customSellEffect")]
    public string? CustomSellEffect { get; set; }

    /// <summary>P1-04：Mod 自定义遭遇视觉演出键（原样透传至 CardTemplate.Presentation）。</summary>
    [JsonPropertyName("presentation")]
    public string? Presentation { get; set; }

    /// <summary>Mod 自定义遭遇相对抽签权重（仅事件/遭遇使用；&lt;=0 转为 GuidOnly）。</summary>
    [JsonPropertyName("weight")]
    public double? ModSpawnWeight { get; set; }

    /// <summary>Mod 自定义遭遇最早允许出现天数。</summary>
    [JsonPropertyName("minDay")]
    public int? ModMinDay { get; set; }

    /// <summary>Mod 自定义遭遇最晚允许出现天数。</summary>
    [JsonPropertyName("maxDay")]
    public int? ModMaxDay { get; set; }

    /// <summary>P0-24：透传自定义奇遇允许出现的小时列表。</summary>
    [JsonPropertyName("allowedHours")]
    public List<int>? AllowedHours { get; set; }

    /// <summary>P0-24：透传自定义奇遇每局仅出现一次标记。</summary>
    [JsonPropertyName("isSingleSpawn")]
    public bool? IsSingleSpawn { get; set; }

    /// <summary>P0-21：透传自定义野怪遭遇难度槽位（Bronze / Silver / Gold / Any）。</summary>
    [JsonPropertyName("difficultySlot")]
    public string? ModDifficultySlot { get; set; }

    /// <summary>V4 领域舞台视觉效果白名单键列表。</summary>
    [JsonPropertyName("stageEffects")]
    public List<string>? StageEffects { get; set; }

    /// <summary>V4 遭遇专属战斗规则覆写。</summary>
    [JsonPropertyName("combatRules")]
    public EncounterCombatRules? CombatRules { get; set; }

    /// <summary>V4 遭遇专属商店规则覆写。</summary>
    [JsonPropertyName("shopRules")]
    public EncounterShopRules? ShopRules { get; set; }

    /// <summary>V4 奇境事件/步骤专属特殊动作原语。</summary>
    [JsonPropertyName("specialAction")]
    public string? SpecialAction { get; set; }

    /// <summary>用于 Gate #1 静态检测非引擎废字段（如奇遇步骤中虚构的 effects / costGold）。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// 标准化四阶能力与光环绑定：若已声明 <see cref="Tiers"/> 且所有阶均未显式列出 abilityIds/auraIds，
    /// 则自动为各阶补齐卡模板声明的全部 Abilities/Auras Key，彻底根治自定义卡战斗 0 触发。
    /// </summary>
    public bool NormalizeTierBindings()
    {
        if (Tiers == null || Tiers.Count == 0)
            return false;

        bool changed = false;
        if (Abilities.Count > 0 && !Tiers.Values.Any(t => t.AbilityIds.Count > 0))
        {
            var allAbilityKeys = Abilities.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            foreach (var td in Tiers.Values)
            {
                td.AbilityIds.AddRange(allAbilityKeys);
            }
            changed = true;
        }
        if (Auras.Count > 0 && !Tiers.Values.Any(t => t.AuraIds.Count > 0))
        {
            var allAuraKeys = Auras.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            foreach (var td in Tiers.Values)
            {
                td.AuraIds.AddRange(allAuraKeys);
            }
            changed = true;
        }
        return changed;
    }

    private static readonly Regex LegacyTooltipPlaceholderRegex = new(
        @"\{(ability|aura|item)\.([A-Za-z0-9_]+)(?:\.(targets|mod))?\}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 将克隆原版卡或旧已存 Mod 文案中的 <c>{ability.X}</c> / <c>{aura.X}</c> / <c>{item.X}</c> 占位符
    /// 统一归一化为客户端双端支持的 <c>{attr.&lt;实际属性名&gt;}</c>（或固定数值），彻底杜绝局内裸露 <c>ability.0</c>。
    /// </summary>
    public bool NormalizeTooltipPlaceholders()
    {
        bool changed = false;

        bool NormalizeList(List<string>? list, string? scopedEnchantment = null)
        {
            if (list == null || list.Count == 0) return false;
            bool localChanged = false;
            for (int i = 0; i < list.Count; i++)
            {
                string orig = list[i] ?? string.Empty;
                if (!ContainsLegacyTooltipPlaceholder(orig)) continue;
                string norm = NormalizeTooltipPlaceholdersForCard(
                    orig, Abilities, Auras, Attributes, Tiers, Quests, Enchantments, scopedEnchantment);
                if (!string.Equals(orig, norm, StringComparison.Ordinal))
                {
                    list[i] = norm;
                    localChanged = true;
                }
            }
            return localChanged;
        }

        if (ContainsLegacyTooltipPlaceholder(DescZh))
        {
            string norm = NormalizeTooltipPlaceholdersForCard(DescZh, Abilities, Auras, Attributes, Tiers, Quests, Enchantments);
            if (!string.Equals(DescZh, norm, StringComparison.Ordinal))
            {
                DescZh = norm;
                changed = true;
            }
        }
        if (ContainsLegacyTooltipPlaceholder(DescEn))
        {
            string norm = NormalizeTooltipPlaceholdersForCard(DescEn!, Abilities, Auras, Attributes, Tiers, Quests, Enchantments);
            if (!string.Equals(DescEn, norm, StringComparison.Ordinal))
            {
                DescEn = norm;
                changed = true;
            }
        }

        if (NormalizeList(ActiveTooltipsZh)) changed = true;
        if (NormalizeList(PassiveTooltipsZh)) changed = true;
        if (NormalizeList(ActiveTooltipsEn)) changed = true;
        if (NormalizeList(PassiveTooltipsEn)) changed = true;

        if (EnchantTooltipsZh is { Count: > 0 })
        {
            foreach (var kv in EnchantTooltipsZh)
            {
                if (NormalizeList(kv.Value, kv.Key))
                    changed = true;
            }
        }
        if (EnchantTooltipsEn is { Count: > 0 })
        {
            foreach (var kv in EnchantTooltipsEn)
            {
                if (NormalizeList(kv.Value, kv.Key))
                    changed = true;
            }
        }

        return changed;
    }

    public static bool ContainsLegacyTooltipPlaceholder(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0)
            return false;
        return text.IndexOf("{ability.", StringComparison.OrdinalIgnoreCase) >= 0
            || text.IndexOf("{aura.", StringComparison.OrdinalIgnoreCase) >= 0
            || text.IndexOf("{item.", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// 单一权威占位符归一化入口：把 <c>{ability.X[.targets|.mod]}</c> / <c>{aura.X[.targets|.mod]}</c> / <c>{item.Attr}</c>
    /// 转换为双端客户端均可实时渲染且支持升阶预览的 <c>{attr.&lt;Attr&gt;}</c> 或确定性固定数值。
    /// </summary>
    public static string NormalizeTooltipPlaceholdersForCard(
        string text,
        IReadOnlyDictionary<string, AbilityDefinition>? abilities,
        IReadOnlyDictionary<string, AuraDefinition>? auras,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers,
        IReadOnlyList<QuestDefinition>? quests = null,
        IReadOnlyDictionary<string, EnchantmentData>? enchantments = null,
        string? scopedEnchantmentName = null)
    {
        if (string.IsNullOrEmpty(text) || !ContainsLegacyTooltipPlaceholder(text))
            return text ?? string.Empty;

        return LegacyTooltipPlaceholderRegex.Replace(text, m =>
        {
            string kind = m.Groups[1].Value;
            string id = m.Groups[2].Value;
            string sub = m.Groups[3].Success ? m.Groups[3].Value : string.Empty;

            if (kind.Equals("item", StringComparison.OrdinalIgnoreCase))
                return $"{{attr.{id}}}";

            RuleNode? action = kind.Equals("ability", StringComparison.OrdinalIgnoreCase)
                ? FindAbilityActionForTooltip(id, abilities, quests, enchantments, scopedEnchantmentName)
                : FindAuraActionForTooltip(id, auras, quests, enchantments, scopedEnchantmentName);

            if (action == null)
                return m.Value;

            if (sub.Equals("targets", StringComparison.OrdinalIgnoreCase))
            {
                string? targetReplacement = ResolveTargetCountToken(action, topAttributes, tiers);
                return targetReplacement ?? m.Value;
            }

            if (sub.Equals("mod", StringComparison.OrdinalIgnoreCase))
            {
                string? modReplacement = ResolveModifierToken(action, topAttributes, tiers);
                return modReplacement ?? m.Value;
            }

            string? mainReplacement = ResolveActionPrimaryToken(action, topAttributes, tiers);
            return mainReplacement ?? m.Value;
        });
    }

    private static RuleNode? FindAbilityActionForTooltip(
        string id,
        IReadOnlyDictionary<string, AbilityDefinition>? abilities,
        IReadOnlyList<QuestDefinition>? quests,
        IReadOnlyDictionary<string, EnchantmentData>? enchantments,
        string? scopedEnchantmentName)
    {
        static RuleNode? LookupInDict(IReadOnlyDictionary<string, AbilityDefinition>? dict, string key)
        {
            if (dict == null || dict.Count == 0) return null;
            if (dict.TryGetValue(key, out var direct) && direct?.Action != null)
                return direct.Action;
            foreach (var kv in dict)
            {
                if ((string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Value?.Id, key, StringComparison.OrdinalIgnoreCase))
                    && kv.Value?.Action != null)
                {
                    return kv.Value.Action;
                }
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(scopedEnchantmentName) && enchantments != null)
        {
            foreach (var kv in enchantments)
            {
                if (string.Equals(kv.Key, scopedEnchantmentName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var scopedAct = LookupInDict(kv.Value?.Abilities, id);
                    if (scopedAct != null) return scopedAct;
                    break;
                }
            }
        }

        var topAct = LookupInDict(abilities, id);
        if (topAct != null) return topAct;

        if (quests != null)
        {
            for (int qi = 0; qi < quests.Count; qi++)
            {
                var entries = quests[qi]?.Entries;
                if (entries == null) continue;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var qAct = LookupInDict(entries[ei]?.Reward?.Abilities, id)
                        ?? LookupInDict(entries[ei]?.CompletionEffects, id);
                    if (qAct != null) return qAct;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(scopedEnchantmentName) && enchantments != null)
        {
            foreach (var ench in enchantments.Values)
            {
                var eAct = LookupInDict(ench?.Abilities, id);
                if (eAct != null) return eAct;
            }
        }

        return null;
    }

    private static RuleNode? FindAuraActionForTooltip(
        string id,
        IReadOnlyDictionary<string, AuraDefinition>? auras,
        IReadOnlyList<QuestDefinition>? quests,
        IReadOnlyDictionary<string, EnchantmentData>? enchantments,
        string? scopedEnchantmentName)
    {
        static RuleNode? LookupInDict(IReadOnlyDictionary<string, AuraDefinition>? dict, string key)
        {
            if (dict == null || dict.Count == 0) return null;
            if (dict.TryGetValue(key, out var direct) && direct?.Action != null)
                return direct.Action;
            foreach (var kv in dict)
            {
                if ((string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Value?.Id, key, StringComparison.OrdinalIgnoreCase))
                    && kv.Value?.Action != null)
                {
                    return kv.Value.Action;
                }
            }
            return null;
        }

        if (!string.IsNullOrWhiteSpace(scopedEnchantmentName) && enchantments != null)
        {
            foreach (var kv in enchantments)
            {
                if (string.Equals(kv.Key, scopedEnchantmentName.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var scopedAct = LookupInDict(kv.Value?.Auras, id);
                    if (scopedAct != null) return scopedAct;
                    break;
                }
            }
        }

        var topAct = LookupInDict(auras, id);
        if (topAct != null) return topAct;

        if (quests != null)
        {
            for (int qi = 0; qi < quests.Count; qi++)
            {
                var entries = quests[qi]?.Entries;
                if (entries == null) continue;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var qAct = LookupInDict(entries[ei]?.Reward?.Auras, id);
                    if (qAct != null) return qAct;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(scopedEnchantmentName) && enchantments != null)
        {
            foreach (var ench in enchantments.Values)
            {
                var eAct = LookupInDict(ench?.Auras, id);
                if (eAct != null) return eAct;
            }
        }

        return null;
    }

    private static string? ResolveTargetCountToken(
        RuleNode action,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers)
    {
        if (action.TargetCount != null)
        {
            string? fromNode = ResolveValueNodeToTooltipToken(
                action.TargetCount, isDurationContext: false, topAttributes, tiers);
            if (!string.IsNullOrEmpty(fromNode))
                return fromNode;
        }

        string? fallbackAttr = ResolveFallbackTargetsAttributeForTooltip(action.Type);
        if (!string.IsNullOrEmpty(fallbackAttr) && HasDeclaredCardAttribute(fallbackAttr, topAttributes, tiers))
            return $"{{attr.{fallbackAttr}}}";

        return "1";
    }

    private static string? ResolveModifierToken(
        RuleNode action,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers)
    {
        var baseNode = action.ReferenceValue ?? action.GetValueNode(GameDatabaseLoader.JsonOptions);
        var modValNode = baseNode?.Modifier?.Value ?? action.Modifier?.Value;
        if (modValNode == null)
            return null;

        return ResolveValueNodeToTooltipToken(modValNode, isDurationContext: false, topAttributes, tiers);
    }

    private static string? ResolveActionPrimaryToken(
        RuleNode action,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers)
    {
        bool isDurationAction = IsDurationActionOrAttribute(action.Type, action.AttributeType);

        var valNode = action.ReferenceValue ?? action.GetValueNode(GameDatabaseLoader.JsonOptions);
        if (valNode != null)
        {
            string? fromVal = ResolveValueNodeToTooltipToken(valNode, isDurationAction, topAttributes, tiers);
            if (!string.IsNullOrEmpty(fromVal))
                return fromVal;
        }

        double? fixedNum = action.GetFixedNumericValue();
        if (fixedNum.HasValue)
            return FormatFixedTooltipNumber(fixedNum.Value, isDurationAction);

        var limitNode = action.SpawnContext?.Limit ?? action.Limit;
        if (limitNode != null)
        {
            string? fromLimit = ResolveValueNodeToTooltipToken(limitNode, isDurationContext: false, topAttributes, tiers);
            if (!string.IsNullOrEmpty(fromLimit))
                return fromLimit;
        }

        string? fallbackAmt = ResolveFallbackAmountAttributeForTooltip(action.Type);
        if (!string.IsNullOrEmpty(fallbackAmt))
            return $"{{attr.{fallbackAmt}}}";

        if (!string.IsNullOrWhiteSpace(action.AttributeType) && HasDeclaredCardAttribute(action.AttributeType, topAttributes, tiers))
            return $"{{attr.{action.AttributeType}}}";

        return null;
    }

    private static string? ResolveValueNodeToTooltipToken(
        RuleNode valNode,
        bool isDurationContext,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers)
    {
        string type = valNode.Type ?? string.Empty;

        if (type.Equals("TFixedValue", StringComparison.OrdinalIgnoreCase))
        {
            double? v = valNode.GetFixedNumericValue();
            if (v.HasValue)
            {
                double adjusted = ApplyFixedModifierIfPossible(v.Value, valNode.Modifier);
                return FormatFixedTooltipNumber(adjusted, isDurationContext);
            }
        }

        if (type.Equals("TReferenceValueCardAttribute", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(valNode.AttributeType)
            && IsSelfCardTarget(valNode.Target))
        {
            string attr = valNode.AttributeType!.Trim();
            if (valNode.Modifier == null
                || IsIdentityValueModifier(valNode.Modifier)
                || IsMsToSecondsValueModifier(valNode.Modifier, attr))
            {
                return $"{{attr.{attr}}}";
            }

            // 存在非恒等固定倍率修饰器（如 Multiply 2）：若卡面仅有单阶或首阶固定值且无法直连单属性，尽量仍映射至静态换算或回退单属性
            if (TryGetModifierFixedValue(valNode.Modifier, out double modVal)
                && TryReadSingleCardAttributeValue(attr, topAttributes, tiers, out double baseAttrVal))
            {
                double computed = ApplyModifierMath(baseAttrVal, valNode.Modifier.ModifyMode, modVal);
                return FormatFixedTooltipNumber(computed, isDurationContext || IsDurationAttributeName(attr));
            }
            return $"{{attr.{attr}}}";
        }

        // 动态计数/玩家属性引用（如 TReferenceValueCardCount / TReferenceValuePlayerAttribute）：优先提取修饰器中的每步进自卡属性或固定倍率
        if (valNode.Modifier?.Value != null)
        {
            string? fromMod = ResolveValueNodeToTooltipToken(
                valNode.Modifier.Value, isDurationContext: false, topAttributes, tiers);
            if (!string.IsNullOrEmpty(fromMod))
                return fromMod;
        }

        if (valNode.DefaultValue.HasValue && Math.Abs(valNode.DefaultValue.Value) > 1e-6)
            return FormatFixedTooltipNumber(valNode.DefaultValue.Value, isDurationContext);

        return null;
    }

    private static bool IsSelfCardTarget(RuleNode? target)
        => target == null
           || string.IsNullOrWhiteSpace(target.Type)
           || target.Type.Equals("TTargetCardSelf", StringComparison.OrdinalIgnoreCase);

    private static bool IsIdentityValueModifier(ValueModifierNode? mod)
    {
        if (mod == null) return true;
        if (!TryGetModifierFixedValue(mod, out double v)) return false;
        string mode = mod.ModifyMode ?? string.Empty;
        if (mode.Equals("Multiply", StringComparison.OrdinalIgnoreCase))
            return Math.Abs(v - 1.0) <= 1e-6;
        if (mode.Equals("Add", StringComparison.OrdinalIgnoreCase)
            || mode.Equals("Subtract", StringComparison.OrdinalIgnoreCase))
            return Math.Abs(v) <= 1e-6;
        return false;
    }

    private static bool IsMsToSecondsValueModifier(ValueModifierNode? mod, string? attrName)
    {
        if (mod == null || !IsDurationAttributeName(attrName)) return false;
        if (!TryGetModifierFixedValue(mod, out double v)) return false;
        return string.Equals(mod.ModifyMode, "Multiply", StringComparison.OrdinalIgnoreCase)
            && Math.Abs(v - 0.001) <= 1e-6;
    }

    private static bool TryGetModifierFixedValue(ValueModifierNode? mod, out double val)
    {
        val = 0;
        if (mod?.Value == null) return false;
        if (!string.Equals(mod.Value.Type, "TFixedValue", StringComparison.OrdinalIgnoreCase))
            return false;
        var fixedNum = mod.Value.GetFixedNumericValue();
        if (!fixedNum.HasValue) return false;
        val = fixedNum.Value;
        return true;
    }

    private static double ApplyFixedModifierIfPossible(double raw, ValueModifierNode? mod)
    {
        if (mod == null || !TryGetModifierFixedValue(mod, out double modVal))
            return raw;
        return ApplyModifierMath(raw, mod.ModifyMode, modVal);
    }

    private static double ApplyModifierMath(double raw, string? mode, double modVal)
    {
        if (string.Equals(mode, "Multiply", StringComparison.OrdinalIgnoreCase))
            return raw * modVal;
        if (string.Equals(mode, "Subtract", StringComparison.OrdinalIgnoreCase))
            return raw - modVal;
        if (string.Equals(mode, "Divide", StringComparison.OrdinalIgnoreCase) && Math.Abs(modVal) > 1e-9)
            return raw / modVal;
        return raw + modVal;
    }

    private static bool HasDeclaredCardAttribute(
        string attrName,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers)
    {
        if (topAttributes != null && topAttributes.ContainsKey(attrName))
            return true;
        if (tiers != null)
        {
            foreach (var td in tiers.Values)
            {
                if (td?.Attributes != null && td.Attributes.ContainsKey(attrName))
                    return true;
            }
        }
        return false;
    }

    private static bool TryReadSingleCardAttributeValue(
        string attrName,
        IReadOnlyDictionary<string, double>? topAttributes,
        IReadOnlyDictionary<string, TierData>? tiers,
        out double value)
    {
        value = 0;
        bool hasAny = false;
        double first = 0;
        if (topAttributes != null && topAttributes.TryGetValue(attrName, out double topV))
        {
            hasAny = true;
            first = topV;
        }
        if (tiers != null)
        {
            foreach (var td in tiers.Values)
            {
                if (td?.Attributes != null && td.Attributes.TryGetValue(attrName, out double tv))
                {
                    if (!hasAny)
                    {
                        hasAny = true;
                        first = tv;
                    }
                    else if (Math.Abs(tv - first) > 1e-6)
                    {
                        // 多品阶存在数值成长时不可塌缩为单静态常数
                        return false;
                    }
                }
            }
        }
        value = first;
        return hasAny;
    }

    private static bool IsDurationActionOrAttribute(string? actionType, string? attrName)
        => actionType is "TActionCardHaste" or "TActionCardSlow" or "TActionCardFreeze" or "TActionCardCharge"
           || IsDurationAttributeName(attrName);

    private static bool IsDurationAttributeName(string? attrName)
    {
        if (string.IsNullOrWhiteSpace(attrName)) return false;
        return attrName.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("TempoGainCooldownMax", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FlatTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("HasteAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("SlowAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FreezeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("ChargeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.EndsWith("Duration", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatFixedTooltipNumber(double val, bool isDurationContext)
    {
        double disp = isDurationContext && Math.Abs(val) >= 100.0 ? val / 1000.0 : val;
        double rounded = Math.Round(disp, isDurationContext ? 2 : 1);
        return rounded.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string? ResolveFallbackAmountAttributeForTooltip(string? actionType) => actionType switch
    {
        "TActionPlayerDamage" => "DamageAmount",
        "TActionPlayerShieldApply" => "ShieldApplyAmount",
        "TActionPlayerBurnApply" => "BurnApplyAmount",
        "TActionPlayerPoisonApply" => "PoisonApplyAmount",
        "TActionPlayerHeal" or "TActionPlayerReviveHeal" => "HealAmount",
        "TActionPlayerRegenApply" => "RegenApplyAmount",
        "TActionPlayerRageApply" => "RageApplyAmount",
        "TActionPlayerRageRemove" => "RageRemoveAmount",
        "TActionPlayerJoyApply" => "JoyApplyAmount",
        "TActionPlayerJoyRemove" => "JoyRemoveAmount",
        "TActionPlayerTempoApply" => "TempoApplyAmount",
        "TActionPlayerTempoRemove" => "TempoRemoveAmount",
        "TActionPlayerBurnRemove" => "BurnRemoveAmount",
        "TActionPlayerPoisonRemove" => "PoisonRemoveAmount",
        "TActionPlayerShieldRemove" => "ShieldRemoveAmount",
        "TActionPlayerRegenRemove" => "RegenRemoveAmount",
        "TActionCardHaste" => "HasteAmount",
        "TActionCardSlow" => "SlowAmount",
        "TActionCardFreeze" => "FreezeAmount",
        "TActionCardCharge" => "ChargeAmount",
        "TActionCardReload" => "ReloadAmount",
        _ => null,
    };

    private static string? ResolveFallbackTargetsAttributeForTooltip(string? actionType) => actionType switch
    {
        "TActionCardHaste" => "HasteTargets",
        "TActionCardSlow" => "SlowTargets",
        "TActionCardFreeze" => "FreezeTargets",
        "TActionCardCharge" => "ChargeTargets",
        "TActionCardReload" => "ReloadTargets",
        "TActionCardFlyingStart" or "TActionCardFlyingStop" or "TActionCardFlyingToggle" => "FlyingTargets",
        "TActionCardForceUse" => "ForceUseTargets",
        "TActionCardUpgrade" => "UpgradeTargets",
        "TActionCardDestroy" => "DestroyTargets",
        "TActionCardDisable" => "DisableTargets",
        "TActionCardEnchant" or "TActionCardEnchantRandom" => "EnchantTargets",
        "TActionCardTransform" => "TransformTargets",
        _ => null,
    };

    /// <summary>
    /// 零借壳独立转换为运行时可由 CombatSimulator / SpawnQueryEngine 直接执行的标准 <see cref="CardTemplate"/>（内部 100% 忽略可选的 <paramref name="baseVisualTemplate"/>）。
    /// </summary>
    public CardTemplate ToCardTemplate(string modId, CardTemplate? baseVisualTemplate = null)
    {
        _ = baseVisualTemplate; // 零借壳架构：彻底忽略任何原版载体壳，绝不继承原版 ArtKey/AudioKey
        var titleText = !string.IsNullOrWhiteSpace(TitleZh) ? TitleZh : (TitleEn ?? CustomId);
        var rawDescText = !string.IsNullOrWhiteSpace(DescZh) ? DescZh : (DescEn ?? string.Empty);
        var descText = NormalizeTooltipPlaceholdersForCard(rawDescText, Abilities, Auras, Attributes, Tiers, Quests, Enchantments);

        var tooltips = new List<TooltipEntry>();
        foreach (var rawTip in ActiveTooltipsZh)
        {
            string tip = NormalizeTooltipPlaceholdersForCard(rawTip, Abilities, Auras, Attributes, Tiers, Quests, Enchantments);
            tooltips.Add(new TooltipEntry
            {
                TooltipType = "Active",
                Content = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(tip), Text = tip }
            });
        }
        foreach (var rawTip in PassiveTooltipsZh)
        {
            string tip = NormalizeTooltipPlaceholdersForCard(rawTip, Abilities, Auras, Attributes, Tiers, Quests, Enchantments);
            tooltips.Add(new TooltipEntry
            {
                TooltipType = "Passive",
                Content = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(tip), Text = tip }
            });
        }
        bool isItemOrSkill = string.Equals(Type, "Item", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Type, "Skill", StringComparison.OrdinalIgnoreCase);
        if (tooltips.Count == 0 && isItemOrSkill && !string.IsNullOrWhiteSpace(descText))
        {
            // 原版 GameData.db 的 Item/Skill 正文 100% 依赖 Localization.Tooltips + Tiers[*].TooltipIds，
            // 当 Mod 仅填写 descZh/descEn 未写 activeTooltipsZh/passiveTooltipsZh 时自动回填 1 条 Passive 词条防空白。
            string trimmedDesc = descText.Trim();
            tooltips.Add(new TooltipEntry
            {
                TooltipType = "Passive",
                Content = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(trimmedDesc), Text = trimmedDesc }
            });
        }

        Dictionary<string, TierData>? clonedTiers = null;
        if (Tiers != null && Tiers.Count > 0)
        {
            bool autoFillAbilities = Abilities.Count > 0 && !Tiers.Values.Any(t => t.AbilityIds.Count > 0);
            bool autoFillAuras = Auras.Count > 0 && !Tiers.Values.Any(t => t.AuraIds.Count > 0);
            bool autoFillTooltips = tooltips.Count > 0 && !Tiers.Values.Any(t => t.TooltipIds.Count > 0);
            var allAbilityKeys = autoFillAbilities ? Abilities.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() : null;
            var allAuraKeys = autoFillAuras ? Auras.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList() : null;
            var allTooltipIds = autoFillTooltips ? Enumerable.Range(0, tooltips.Count).ToList() : null;

            // D3-P1-01：合并顶层 Attributes 与各阶 Tiers[tier].Attributes 作为完整底表，并从 StartingTier 起补齐至 Legendary
            clonedTiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase);
            var runningAttrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (Attributes != null)
            {
                foreach (var (k, v) in Attributes)
                    runningAttrs[k] = v;
            }
            var lastAbilityIds = allAbilityKeys != null ? new List<string>(allAbilityKeys) : new List<string>();
            var lastAuraIds = allAuraKeys != null ? new List<string>(allAuraKeys) : new List<string>();
            var lastTooltipIds = allTooltipIds != null ? new List<int>(allTooltipIds) : new List<int>();
            bool started = false;
            string startTierNorm = string.IsNullOrWhiteSpace(StartingTier) ? "Bronze" : StartingTier.Trim();
            CardTier parsedStartTier = TierHelper.ParseTier(startTierNorm, CardTier.Bronze);

            foreach (var tierName in new[] { "Bronze", "Silver", "Gold", "Diamond", "Legendary" })
            {
                CardTier curTier = TierHelper.ParseTier(tierName, CardTier.Bronze);
                bool hasExplicit = Tiers.TryGetValue(tierName, out var tv) && tv != null;
                if (hasExplicit && curTier < parsedStartTier)
                {
                    // 低于 StartingTier 且仅包含 BuyPrice/SellPrice 的空定价阶（如旧版工坊自动定价误写入的 Bronze）不得激活空阶，
                    // 否则该阶缺失 CooldownMax/ChargeAmount/Custom_0 会导致 Gate 7 占位符渲染 "?" 阻断全部非青铜起步克隆卡。
                    bool hasNonPriceAttr = tv!.Attributes != null && tv.Attributes.Keys.Any(k =>
                        !string.Equals(k, "BuyPrice", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(k, "SellPrice", StringComparison.OrdinalIgnoreCase));
                    if (!hasNonPriceAttr)
                        hasExplicit = false;
                }
                if (hasExplicit || string.Equals(tierName, startTierNorm, StringComparison.OrdinalIgnoreCase))
                    started = true;

                if (hasExplicit)
                {
                    if (tv!.Attributes != null)
                    {
                        foreach (var (k, v) in tv.Attributes)
                            runningAttrs[k] = v;
                    }
                    lastAbilityIds = autoFillAbilities ? new List<string>(allAbilityKeys!) : new List<string>(tv.AbilityIds);
                    lastAuraIds = autoFillAuras ? new List<string>(allAuraKeys!) : new List<string>(tv.AuraIds);
                    lastTooltipIds = autoFillTooltips ? new List<int>(allTooltipIds!) : new List<int>(tv.TooltipIds);
                }

                if (started)
                {
                    clonedTiers[tierName] = new TierData
                    {
                        Attributes = new Dictionary<string, double>(runningAttrs, StringComparer.OrdinalIgnoreCase),
                        AbilityIds = new List<string>(lastAbilityIds),
                        AuraIds = new List<string>(lastAuraIds),
                        TooltipIds = new List<int>(lastTooltipIds)
                    };
                }
            }
        }

        // 合成附魔表并回填作者手写的 EnchantTooltipsZh（确保动态 GameData.db 的 TEnchantment 均带完整中文说明）
        var effectiveEnchantments = ModDefaultEnchantmentSynthesizer.BuildEffectiveEnchantments(this, clonedTiers);
        if (effectiveEnchantments != null && EnchantTooltipsZh is { Count: > 0 })
        {
            foreach (var (enchKey, tipLines) in EnchantTooltipsZh)
            {
                if (string.IsNullOrWhiteSpace(enchKey) || tipLines == null || tipLines.Count == 0)
                    continue;
                if (!effectiveEnchantments.TryGetValue(enchKey.Trim(), out var enchData) || enchData == null)
                    continue;
                if (enchData.Localization?.Tooltips is { Count: > 0 })
                    continue;

                var locTips = new List<TooltipEntry>(tipLines.Count);
                for (int i = 0; i < tipLines.Count; i++)
                {
                    string? line = tipLines[i];
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    locTips.Add(new TooltipEntry
                    {
                        TooltipType = "Passive",
                        Content = new LocalizedText
                        {
                            Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(line),
                            Text = line
                        }
                    });
                }
                if (locTips.Count > 0)
                    enchData.Localization = new LocalizationBlock { Tooltips = locTips };
            }
        }

        // P0-23：通用跨英雄自定义技能判定（Type=="Skill" 且未限定特定英雄或包含 Common/Any/All）
        bool isSkill = string.Equals(Type, "Skill", StringComparison.OrdinalIgnoreCase);
        bool isUniversalSkill = isSkill && (Heroes.Count == 0 || Heroes.Any(h =>
            string.Equals(h, HeroNames.Common, StringComparison.OrdinalIgnoreCase)
            || string.Equals(h, "Any", StringComparison.OrdinalIgnoreCase)
            || string.Equals(h, "All", StringComparison.OrdinalIgnoreCase)));
        var resolvedHeroes = Heroes.Count > 0 ? new List<string>(Heroes) : new List<string> { HeroNames.Common };
        if (isUniversalSkill && !resolvedHeroes.Any(h => string.Equals(h, HeroNames.Common, StringComparison.OrdinalIgnoreCase)))
            resolvedHeroes.Add(HeroNames.Common);

        return new CardTemplate
        {
            TypeDiscriminator = MapCardTypeToDiscriminator(Type),
            Id = CustomId,
            Version = $"mod:{modId}",
            Type = Type,
            InternalName = !string.IsNullOrWhiteSpace(TitleEn) ? TitleEn! : titleText,
            InternalDescription = descText,
            StartingTier = StartingTier,
            Size = Size,
            Heroes = resolvedHeroes,
            Tags = Tags.Where(t => !CardTagContract.IsAttributeBackedStatePseudoTag(t)).ToList(),
            HiddenTags = new List<string>(HiddenTags),
            ArtKey = StandaloneCardIdentity.ResolveNeutralArtKey(Type, Size),
            AudioKey = "Invalid",
            SpawningEligibility = SpawningEligibility,
            IsSingleSpawn = IsSingleSpawn,
            TranslationKey = OverlayLocalizationStore.ComputeOfficialMd5Hash(titleText),
            Localization = new LocalizationBlock
            {
                Title = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(titleText), Text = titleText },
                Description = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(descText), Text = descText },
                Tooltips = tooltips
            },
            Attributes = Attributes != null ? new Dictionary<string, double>(Attributes, StringComparer.OrdinalIgnoreCase) : null,
            Tiers = clonedTiers,
            Enchantments = effectiveEnchantments,
            Abilities = new Dictionary<string, AbilityDefinition>(Abilities),
            Auras = new Dictionary<string, AuraDefinition>(Auras),
            Quests = Quests != null ? new List<QuestDefinition>(Quests) : null,
            SelectionContext = SelectionContext,
            SelectionRequirements = SelectionRequirements,
            SelectionCriteria = SelectionCriteria,
            NextEncounterOnSelection = NextEncounterOnSelection != null ? new List<NextEncounterOption>(NextEncounterOnSelection) : null,
            CombatantType = CombatantType,
            SandstormEnabled = SandstormEnabled,
            RewardCombatGold = RewardCombatGold,
            RewardCombatXp = RewardCombatXp,
            RewardVictory = RewardVictory,
            RewardDefeat = RewardDefeat,
            BoardOverride = string.IsNullOrWhiteSpace(BoardOverride) ? null : BoardOverride.Trim(),
            NewSetIdOnExit = string.IsNullOrWhiteSpace(NewSetIdOnExit) ? null : NewSetIdOnExit.Trim(),
            CustomSellEffect = string.IsNullOrWhiteSpace(CustomSellEffect) ? null : CustomSellEffect.Trim(),
            ModBossType = string.IsNullOrWhiteSpace(BossType) ? null : BossType.Trim(),
            ModBossHpMultiplier = BossHpMultiplier,
            ModBossBonusSkillIds = BossBonusSkillIds is { Count: > 0 } ? new List<string>(BossBonusSkillIds) : null,
            Presentation = string.IsNullOrWhiteSpace(Presentation) ? null : Presentation.Trim(),
            StageEffects = StageEffects is { Count: > 0 } ? new List<string>(StageEffects) : null,
            CombatRules = CombatRules?.Clone(),
            ShopRules = ShopRules?.Clone(),
            SpecialAction = string.IsNullOrWhiteSpace(SpecialAction) ? null : SpecialAction.Trim(),
            ModSpawnWeight = ModSpawnWeight.HasValue && double.IsFinite(ModSpawnWeight.Value)
                ? Math.Max(0.0, ModSpawnWeight.Value)
                : null,
            ModMinDay = ModMinDay is >= 1 ? ModMinDay : null,
            ModMaxDay = ModMaxDay is >= 1 ? ModMaxDay : null,
            IsCustomModCard = true,
            IsUniversalCustomSkill = isUniversalSkill,
            CustomModOrigin = modId,
            AllowedHours = AllowedHours is { Count: > 0 } ? new List<int>(AllowedHours) : null,
            ModDifficultySlot = string.IsNullOrWhiteSpace(ModDifficultySlot) ? null : ModDifficultySlot.Trim(),
            CustomMechanics = CustomMechanics is { Count: > 0 }
                ? CustomMechanics.Select(m => new CardMechanicAttachment
                {
                    MechanicId = m.MechanicId,
                    Enabled = m.Enabled,
                    Params = new Dictionary<string, JsonElement>(m.Params, StringComparer.OrdinalIgnoreCase)
                }).ToList()
                : null
        };
    }

    /// <summary>向后兼容旧测试签名重载：100% 忽略 <paramref name="baseVisualTemplate"/> 并转发至零借壳 <see cref="ToCardTemplate(string, CardTemplate?)"/>。</summary>
    [Obsolete("零借壳架构不再需要原版载体模板，请改用 ToCardTemplate(string modId)。")]
    public CardTemplate ToCardTemplate(CardTemplate? baseVisualTemplate, string modId)
        => ToCardTemplate(modId, baseVisualTemplate: null);

    private static string MapCardTypeToDiscriminator(string cardType) => cardType switch
    {
        "Item" => "TCardItem",
        "Skill" => "TCardSkill",
        "EventEncounter" => "TCardEncounterEvent",
        "EncounterStep" => "TCardEncounterStep",
        "PedestalEncounter" => "TCardEncounterPedestal",
        "CombatEncounter" => "TCardEncounterCombat",
        _ => "TCardItem"
    };
}

/// <summary>
/// 自定义奇遇事件、奇遇步骤与自定义野怪定义（对应 mods/&lt;mod-id&gt;/events/*.json）。
/// </summary>
public sealed class CustomEventDefinition
{
    [JsonPropertyName("eventId")]
    public string EventId { get; set; } = string.Empty;

    /// <summary>兼容别名 customId（例如示例 Mod 的 events/custom_events.json）。</summary>
    [JsonPropertyName("customId")]
    public string? CustomIdAlias
    {
        get => null;
        set
        {
            if (string.IsNullOrWhiteSpace(EventId) && !string.IsNullOrWhiteSpace(value))
                EventId = value.Trim();
        }
    }

    [JsonPropertyName("eventType")]
    public string EventType { get; set; } = "EventEncounter"; // EventEncounter | EncounterStep | PedestalEncounter | CombatEncounter

    /// <summary>兼容别名 type。</summary>
    [JsonPropertyName("type")]
    public string? TypeAlias
    {
        get => null;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                EventType = value.Trim();
        }
    }

    /// <summary>已废弃：仅保留向后兼容反序列化老 Mod JSON，引擎 100% 忽略不再借壳。</summary>
    [Obsolete("零借壳架构已废弃原版载体壳，引擎 100% 忽略此字段并自动为自定义奇遇生成独立 UUIDv5。")]
    [JsonPropertyName("baseVisualTemplateId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseVisualTemplateId { get; set; }

    [JsonPropertyName("titleZh")]
    public string TitleZh { get; set; } = string.Empty;

    [JsonPropertyName("titleEn")]
    public string? TitleEn { get; set; }

    [JsonPropertyName("descZh")]
    public string DescZh { get; set; } = string.Empty;

    [JsonPropertyName("descEn")]
    public string? DescEn { get; set; }

    [JsonPropertyName("heroes")]
    public List<string> Heroes { get; set; } = new();

    [JsonPropertyName("startingTier")]
    public string? StartingTier { get; set; }

    [JsonPropertyName("minDay")]
    public int MinDay { get; set; } = 1;

    [JsonPropertyName("maxDay")]
    public int MaxDay { get; set; } = 99;

    [JsonPropertyName("weight")]
    public double Weight { get; set; } = 1.0;

    /// <summary>P0-24：允许出现的小时列表（透传自 schedule.hours）。</summary>
    [JsonPropertyName("hours")]
    public List<int>? AllowedHours { get; set; }

    /// <summary>P0-24：每局仅出现一次（透传自 schedule.oncePerRun）。</summary>
    [JsonPropertyName("oncePerRun")]
    public bool OncePerRun { get; set; }

    /// <summary>P0-24：仅允许由前序事件链触发（透传自 schedule.chainOnly -> SpawningEligibility="GuidOnly"）。</summary>
    [JsonPropertyName("chainOnly")]
    public bool ChainOnly { get; set; }

    /// <summary>P0-21：自定义野怪遭遇的难度槽位（Bronze / Silver / Gold / Any）。</summary>
    [JsonPropertyName("difficultySlot")]
    public string? DifficultySlot { get; set; }

    /// <summary>兼容嵌套调度配置 schedule（P0-24 完整透传 MinDay/MaxDay/Weight/Hours/OncePerRun/ChainOnly/DifficultySlot）。</summary>
    [JsonPropertyName("schedule")]
    public CustomEventSchedule? Schedule
    {
        get => null;
        set
        {
            if (value == null) return;
            if (value.MinDay.HasValue) MinDay = value.MinDay.Value;
            if (value.MaxDay.HasValue) MaxDay = value.MaxDay.Value;
            if (value.Weight.HasValue) Weight = value.Weight.Value;
            if (value.Hours is { Count: > 0 }) AllowedHours = new List<int>(value.Hours);
            if (value.OncePerRun) OncePerRun = true;
            if (value.ChainOnly) ChainOnly = true;
            if (!string.IsNullOrWhiteSpace(value.DifficultySlot)) DifficultySlot = value.DifficultySlot.Trim();
        }
    }

    [JsonPropertyName("customArtFile")]
    public string? CustomArtFile { get; set; }

    /// <summary>D3-P1-12：奇遇/遭遇独立背景图路径（如 assets/event_bg.png）。</summary>
    [JsonPropertyName("customBgArtFile")]
    public string? CustomBgArtFile { get; set; }

    [JsonPropertyName("rewardCombatGold")]
    public int? RewardCombatGold { get; set; }

    [JsonPropertyName("rewardCombatXp")]
    public int? RewardCombatXp { get; set; }

    /// <summary>选择/退出该事件后切入的遭遇替换集 ID。</summary>
    [JsonPropertyName("newSetIdOnExit")]
    public string? NewSetIdOnExit { get; set; }

    /// <summary>动态 Boss 类型（如 DayStartPlayerMirror）。</summary>
    [JsonPropertyName("bossType")]
    public string? BossType { get; set; }

    /// <summary>动态 Boss 生命倍率（如 1.25 表示 +25% 血量）。</summary>
    [JsonPropertyName("bossHpMultiplier")]
    public double? BossHpMultiplier { get; set; }

    /// <summary>动态 Boss 附加独占技能 ID 列表。</summary>
    [JsonPropertyName("bossBonusSkillIds")]
    public List<string>? BossBonusSkillIds { get; set; }

    [JsonPropertyName("rewardVictory")]
    public CombatRewardData? RewardVictory { get; set; }

    [JsonPropertyName("rewardDefeat")]
    public CombatRewardData? RewardDefeat { get; set; }

    /// <summary>该事件直接关联的子步骤卡牌列表（可自动注册为 EncounterStep 模板）。</summary>
    [JsonPropertyName("steps")]
    public List<CustomCardDefinition> Steps { get; set; } = new();

    /// <summary>可选后续遭遇跳转 ID 列表（校验器将做 DFS 环检测防止死循环）。</summary>
    [JsonPropertyName("nextEncounterIds")]
    public List<string> NextEncounterIds { get; set; } = new();

    /// <summary>当事件为 CombatEncounter 时可选内联的自定义野怪模板。</summary>
    [JsonPropertyName("combatMonster")]
    public MonsterTemplate? CombatMonster { get; set; }

    /// <summary>P1-04：可选自定义切板键（如远征/主题奇遇棋盘覆写）。</summary>
    [JsonPropertyName("boardOverride")]
    public string? BoardOverride { get; set; }

    /// <summary>P1-04：可选自定义遭遇演出键。</summary>
    [JsonPropertyName("presentation")]
    public string? Presentation { get; set; }

    /// <summary>V4 领域舞台视觉效果白名单键列表。</summary>
    [JsonPropertyName("stageEffects")]
    public List<string>? StageEffects { get; set; }

    /// <summary>V4 遭遇专属战斗规则覆写。</summary>
    [JsonPropertyName("combatRules")]
    public EncounterCombatRules? CombatRules { get; set; }

    /// <summary>V4 遭遇专属商店规则覆写。</summary>
    [JsonPropertyName("shopRules")]
    public EncounterShopRules? ShopRules { get; set; }

    /// <summary>V4 奇境事件/步骤专属特殊动作原语。</summary>
    [JsonPropertyName("specialAction")]
    public string? SpecialAction { get; set; }

    /// <summary>用于 Gate #1 静态检测事件对象上的非引擎废字段。</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>转换为标准事件/战斗遭遇卡牌定义供统一校验与注入仓库。</summary>
    public CustomCardDefinition ToCardDefinition()
    {
        var nextOptions = new List<NextEncounterOption>();
        foreach (var nid in NextEncounterIds)
        {
            if (!string.IsNullOrWhiteSpace(nid))
                nextOptions.Add(new NextEncounterOption { Id = nid.Trim(), Weight = 1.0 });
        }

        // 工坊约定：chainOnly == true 或 weight <= 0 表示“仅允许由上一奇遇跳转进入”，自动转为 GuidOnly 且不进入常规白昼随机池
        bool isGuidOnly = ChainOnly || (double.IsFinite(Weight) && Weight <= 0.0);
        double effectiveWeight = isGuidOnly
            ? 0.0
            : (double.IsFinite(Weight) ? Weight : 1.0);

        string effectiveEventType = CombatMonster != null
            ? "CombatEncounter"
            : (!string.IsNullOrWhiteSpace(EventType) ? EventType.Trim() : "EventEncounter");

        // 自动为带有子步骤（Steps）的自定义奇遇合成标准 SelectionContext，确保 ShopEngine 纳入中槽池并在进入奇遇时正确展开选项
        SelectionContextData? synthesizedSelCtx = null;
        if (CombatMonster == null && Steps is { Count: > 0 })
        {
            var stepGroups = new List<RuleNode>();
            foreach (var st in Steps)
            {
                if (st == null || string.IsNullOrWhiteSpace(st.CustomId)) continue;
                stepGroups.Add(new RuleNode
                {
                    Type = "TSpawnGroup",
                    SelectionMethod = "Sequential",
                    Filters = new List<RuleNode>
                    {
                        new RuleNode
                        {
                            Type = "TSpawnFilterIdList",
                            Ids = new List<string> { st.CustomId.Trim() }
                        }
                    }
                });
            }
            if (stepGroups.Count > 0)
            {
                synthesizedSelCtx = new SelectionContextData
                {
                    SpawnContext = new RuleNode
                    {
                        Type = "TSpawnContextQuery",
                        SelectionMethod = "Sequential",
                        Limit = new RuleNode
                        {
                            Type = "TFixedValue",
                            RawValueNode = JsonSerializer.SerializeToElement((double)stepGroups.Count)
                        },
                        Groups = stepGroups
                    },
                    Rules = new SelectionRulesData
                    {
                        CanSelectMultiple = false,
                        SelectionIsFree = false,
                        CanExit = true
                    }
                };
            }
        }

        int monsterLevel = CombatMonster?.Player?.Attributes != null
            && CombatMonster.Player.Attributes.TryGetValue("Level", out double rawMonLevel)
            && double.IsFinite(rawMonLevel)
            ? Math.Max(1, (int)Math.Round(rawMonLevel))
            : 1;

#pragma warning disable CS0618
        string? legacyBaseVisual = BaseVisualTemplateId;
#pragma warning restore CS0618

        var def = new CustomCardDefinition
        {
            CustomId = EventId,
            Type = effectiveEventType,
            Size = "Medium",
            StartingTier = !string.IsNullOrWhiteSpace(StartingTier) ? StartingTier!.Trim() : "Bronze",
            SpawningEligibility = isGuidOnly ? "GuidOnly" : "Always",
            IsSingleSpawn = OncePerRun ? true : null,
            AllowedHours = AllowedHours is { Count: > 0 } ? new List<int>(AllowedHours) : null,
            ModDifficultySlot = string.IsNullOrWhiteSpace(DifficultySlot) ? null : DifficultySlot.Trim(),
            Heroes = Heroes.Count > 0 ? new List<string>(Heroes) : [HeroNames.Common],
            TitleZh = TitleZh,
            TitleEn = TitleEn,
            DescZh = DescZh,
            DescEn = DescEn,
            CustomArtFile = CustomArtFile,
            CustomBgArtFile = CustomBgArtFile,
            RewardCombatGold = RewardCombatGold,
            RewardCombatXp = RewardCombatXp,
            BoardOverride = string.IsNullOrWhiteSpace(BoardOverride) ? null : BoardOverride.Trim(),
            NewSetIdOnExit = string.IsNullOrWhiteSpace(NewSetIdOnExit) ? null : NewSetIdOnExit.Trim(),
            BossType = string.IsNullOrWhiteSpace(BossType) ? null : BossType.Trim(),
            BossHpMultiplier = BossHpMultiplier,
            BossBonusSkillIds = BossBonusSkillIds is { Count: > 0 } ? new List<string>(BossBonusSkillIds) : null,
            RewardVictory = RewardVictory,
            RewardDefeat = RewardDefeat,
            Presentation = string.IsNullOrWhiteSpace(Presentation) ? null : Presentation.Trim(),
            StageEffects = StageEffects is { Count: > 0 } ? new List<string>(StageEffects) : null,
            CombatRules = CombatRules?.Clone(),
            ShopRules = ShopRules?.Clone(),
            SpecialAction = string.IsNullOrWhiteSpace(SpecialAction) ? null : SpecialAction.Trim(),
            ModSpawnWeight = effectiveWeight,
            ModMinDay = MinDay > 1 ? MinDay : null,
            ModMaxDay = MaxDay is >= 1 and < 99 ? MaxDay : null,
            SelectionContext = synthesizedSelCtx,
            NextEncounterOnSelection = nextOptions.Count > 0 ? nextOptions : null,
            CombatantType = CombatMonster != null
                ? new RuleNode { Type = "TCombatantMonster", MonsterTemplateId = CombatMonster.Id, Level = monsterLevel }
                : null
        };
#pragma warning disable CS0618
        def.BaseVisualTemplateId = legacyBaseVisual;
#pragma warning restore CS0618
        return def;
    }
}

/// <summary>
/// 自定义玩法模式定义（对应 mods/&lt;mod-id&gt;/modes/*.json）。
/// </summary>
/// <summary>Mod 声明的多小时替换遭遇集（ReplacementSet）单槽位条目。</summary>
public sealed class CustomReplacementSetEntry
{
    [JsonPropertyName("templateId")]
    public string TemplateId { get; set; } = string.Empty;

    [JsonPropertyName("expectedType")]
    public string ExpectedType { get; set; } = "EventEncounter";
}

/// <summary>
/// Mod 声明的数据驱动多小时替换遭遇集（如 Day 12 镜中世界 6 步神庙流）：
/// 走 ShopEngine.InstanceReplacementSets 单局隔离通道，绝不污染全局默认注册表。
/// </summary>
public sealed class CustomReplacementSetDefinition
{
    [JsonPropertyName("setId")]
    public string SetId { get; set; } = string.Empty;

    /// <summary>入口遭遇卡 ID（如 mirror-world:enc_mirror_entrance）。</summary>
    [JsonPropertyName("entranceEncounterId")]
    public string EntranceEncounterId { get; set; } = string.Empty;

    /// <summary>强制必遇触发天数（如 12；严禁碰撞官方远征日 Day 6/9/10）。</summary>
    [JsonPropertyName("forcedDay")]
    public int ForcedDay { get; set; }

    /// <summary>触发小时（默认 Hour 1）。</summary>
    [JsonPropertyName("forcedHour")]
    public int ForcedHour { get; set; } = 1;

    /// <summary>发牌槽位（默认 4，即右侧第 4 槽探险入口位）。</summary>
    [JsonPropertyName("slot")]
    public int Slot { get; set; } = 4;

    /// <summary>无尽模式复刷间隔天数（如 15 表示 Day 12 / 27 / 42 / 57... 复刷；0 表示不复刷）。</summary>
    [JsonPropertyName("endlessRepeatIntervalDays")]
    public int EndlessRepeatIntervalDays { get; set; } = 0;

    /// <summary>入口是否免费传奇选项（默认 true，无需门票）。</summary>
    [JsonPropertyName("freeEntrance")]
    public bool FreeEntrance { get; set; } = true;

    /// <summary>V4 候选触发天数轮换池（允许 forcedDay == 0 仅用 dayPool；严禁包含官方远征日 6/9/10）。</summary>
    [JsonPropertyName("dayPool")]
    public List<int>? DayPool { get; set; }

    /// <summary>V4 探险调度模式：FixedDay | RotatingExpeditionPool | RandomFromDayPool。</summary>
    [JsonPropertyName("scheduleMode")]
    public string? ScheduleMode { get; set; }

    /// <summary>V4 轮换池抽签相对权重（默认 1.0）。</summary>
    [JsonPropertyName("weight")]
    public double Weight { get; set; } = 1.0;

    /// <summary>V4 每局是否最多触发一次（默认 true）。</summary>
    [JsonPropertyName("oncePerRun")]
    public bool OncePerRun { get; set; } = true;

    /// <summary>V4 整条探险默认领域舞台特效列表（UpperYellowFog / BlindBoxCards / BoardLockedChains / OpeningLagOverlay / RetroSepiaFilter）。</summary>
    [JsonPropertyName("stageEffects")]
    public List<string>? StageEffects { get; set; }

    /// <summary>Hour 2..5（或 2..6）各小时替换遭遇条目映射。</summary>
    [JsonPropertyName("hours")]
    public Dictionary<int, List<CustomReplacementSetEntry>> Hours { get; set; } = new();
}

public sealed class CustomModeDefinition
{
    [JsonPropertyName("modeId")]
    public string ModeId { get; set; } = string.Empty;

    [JsonPropertyName("nameZh")]
    public string NameZh { get; set; } = string.Empty;

    [JsonPropertyName("descZh")]
    public string DescZh { get; set; } = string.Empty;

    [JsonPropertyName("basePreset")]
    public EGameModePreset BasePreset { get; set; } = EGameModePreset.PureOfficial;

    [JsonPropertyName("baseSpecialMode")]
    public ESpecialModeId BaseSpecialMode { get; set; } = ESpecialModeId.Standard;

    [JsonPropertyName("mutatorIds")]
    public List<string> MutatorIds { get; set; } = new();

    [JsonPropertyName("ruleOverrides")]
    public CustomRunRuleSet? RuleOverrides { get; set; }

    [JsonPropertyName("affectsGhostPool")]
    public bool AffectsGhostPool { get; set; } = false;
}

/// <summary>
/// P0-22：自定义肉鸽突变词条 JSON 定义 DTO（1:1 映射 mods/&lt;mod-id&gt;/modes/*mutator*.json 及实样 custom_mutators.json）。
/// </summary>
public sealed class CustomMutatorDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("nameZh")]
    public string NameZh { get; set; } = string.Empty;

    [JsonPropertyName("nameEn")]
    public string? NameEn { get; set; }

    [JsonPropertyName("descriptionZh")]
    public string DescriptionZh { get; set; } = string.Empty;

    [JsonPropertyName("descZh")]
    public string? DescZhAlias
    {
        get => null;
        set { if (string.IsNullOrWhiteSpace(DescriptionZh) && !string.IsNullOrWhiteSpace(value)) DescriptionZh = value.Trim(); }
    }

    [JsonPropertyName("category")]
    public string? Category { get; set; }

    [JsonPropertyName("conflictGroup")]
    public string? ConflictGroup { get; set; }

    [JsonPropertyName("difficultyDelta")]
    public double DifficultyDelta { get; set; }

    [JsonPropertyName("scoreMultiplierDelta")]
    public double? ScoreMultiplierDelta { get; set; }

    [JsonPropertyName("isPositive")]
    public bool? IsPositive { get; set; }

    [JsonPropertyName("targetHook")]
    public string? TargetHook { get; set; }

    [JsonPropertyName("enabledByDefault")]
    public bool EnabledByDefault { get; set; }

    [JsonPropertyName("rules")]
    public Dictionary<string, JsonElement>? Rules { get; set; }

    public MutatorMetadata ToMetadata(string sourceModId)
    {
        var rulesObj = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var numericParams = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        if (Rules != null)
        {
            foreach (var (k, el) in Rules)
            {
                if (string.IsNullOrWhiteSpace(k)) continue;
                switch (el.ValueKind)
                {
                    case JsonValueKind.Number when el.TryGetDouble(out double d) && double.IsFinite(d):
                        rulesObj[k] = d;
                        numericParams[k] = d;
                        break;
                    case JsonValueKind.True:
                        rulesObj[k] = true;
                        numericParams[k] = 1.0;
                        break;
                    case JsonValueKind.False:
                        rulesObj[k] = false;
                        numericParams[k] = 0.0;
                        break;
                    case JsonValueKind.String:
                        rulesObj[k] = el.GetString();
                        break;
                    default:
                        rulesObj[k] = el.Clone();
                        break;
                }
            }
        }

        double scoreDelta = ScoreMultiplierDelta ?? (Math.Abs(DifficultyDelta) > 1e-6 ? Math.Round(DifficultyDelta * 0.15, 2) : 0.0);
        bool isPos = IsPositive ?? (DifficultyDelta <= 0);
        string targetHook = !string.IsNullOrWhiteSpace(TargetHook)
            ? TargetHook!.Trim()
            : (rulesObj.Keys.Any(k => k.StartsWith("combat", StringComparison.OrdinalIgnoreCase)
                || k.Contains("sandstorm", StringComparison.OrdinalIgnoreCase)
                || k.Contains("cooldown", StringComparison.OrdinalIgnoreCase))
                ? "CombatSimulator"
                : "RunEngine");

        return new MutatorMetadata(
            Id: Id.Trim(),
            NameZh: !string.IsNullOrWhiteSpace(NameZh) ? NameZh.Trim() : Id.Trim(),
            DescZh: DescriptionZh?.Trim() ?? string.Empty,
            ConflictGroup: string.IsNullOrWhiteSpace(ConflictGroup) ? null : ConflictGroup.Trim(),
            ScoreMultiplierDelta: double.IsFinite(scoreDelta) ? Math.Clamp(scoreDelta, -0.75, 2.0) : 0.0,
            IsPositive: isPos,
            TargetHook: targetHook,
            Parameters: numericParams.Count > 0 ? numericParams : null,
            SourceModId: sourceModId,
            NameEn: string.IsNullOrWhiteSpace(NameEn) ? null : NameEn.Trim(),
            Category: string.IsNullOrWhiteSpace(Category) ? null : Category.Trim(),
            DifficultyDelta: double.IsFinite(DifficultyDelta) ? DifficultyDelta : 0.0,
            EnabledByDefault: EnabledByDefault,
            Rules: rulesObj.Count > 0 ? rulesObj : null);
    }
}

/// <summary>
/// 已按具体卡牌参数实例解析后的通用卡面实时数值徽章元数据（由服务端下发给客户端在卡牌 3D 层级渲染晶球/进度条/宝石/徽章）。
/// </summary>
public sealed class ResolvedCounterDisplay
{
    [JsonPropertyName("labelZh")]
    public string LabelZh { get; set; } = string.Empty;

    [JsonPropertyName("syncAttribute")]
    public string SyncAttribute { get; set; } = "Custom_3";

    [JsonPropertyName("maxValue")]
    public int? MaxValue { get; set; }

    /// <summary>D3-P1-06：可选动态上限属性名。</summary>
    [JsonPropertyName("maxAttr")]
    public string? MaxAttr { get; set; }

    [JsonPropertyName("colorHex")]
    public string? ColorHex { get; set; }

    [JsonPropertyName("hideWhenZero")]
    public bool HideWhenZero { get; set; }

    [JsonPropertyName("style")]
    public string? Style { get; set; }

    [JsonPropertyName("valueType")]
    public string? ValueType { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("unit")]
    public string? Unit { get; set; }

    [JsonPropertyName("position")]
    public string? Position { get; set; }
}

/// <summary>
/// 通用附魔预览属性运算（从附魔自身的 attributes 与作用于自身的 TAuraActionCardModifyAttribute 自动提取，面向任意 Mod 卡通用）。
/// </summary>
public sealed class ResolvedPreviewAttrOp
{
    [JsonPropertyName("attribute")]
    public string Attribute { get; set; } = string.Empty;

    [JsonPropertyName("operation")]
    public string Operation { get; set; } = "Set";

    [JsonPropertyName("value")]
    public double Value { get; set; }

    [JsonPropertyName("sourceAttribute")]
    public string? SourceAttribute { get; set; }

    /// <summary>D3-P1-02：基于 SourceAttribute 派生时的比例乘数（如 0.5 表示 50%）。</summary>
    [JsonPropertyName("sourceMultiplier")]
    public double? SourceMultiplier { get; set; }

    /// <summary>D3-P1-02：基于 SourceAttribute 派生时的固定加偏移。</summary>
    [JsonPropertyName("sourceAddOffset")]
    public double? SourceAddOffset { get; set; }
}

/// <summary>P0-21：自定义野怪预览结构（供客户端野怪面板 1:1 渲染血量/奖励/手牌/技能）。</summary>
public sealed class CustomMonsterPreviewBinding
{
    [JsonPropertyName("monsterId")]
    public string MonsterId { get; set; } = string.Empty;

    [JsonPropertyName("nameZh")]
    public string NameZh { get; set; } = string.Empty;

    [JsonPropertyName("nameEn")]
    public string? NameEn { get; set; }

    [JsonPropertyName("minDay")]
    public int? MinDay { get; set; }

    [JsonPropertyName("maxDay")]
    public int? MaxDay { get; set; }

    [JsonPropertyName("difficultySlot")]
    public string? DifficultySlot { get; set; }

    [JsonPropertyName("level")]
    public int Level { get; set; }

    [JsonPropertyName("healthMax")]
    public int HealthMax { get; set; }

    [JsonPropertyName("startingTier")]
    public string StartingTier { get; set; } = "Bronze";

    [JsonPropertyName("rewardGold")]
    public int RewardGold { get; set; }

    [JsonPropertyName("rewardXp")]
    public int RewardXp { get; set; }

    [JsonPropertyName("items")]
    public List<CustomMonsterLoadoutItemBinding> Items { get; set; } = new();

    [JsonPropertyName("skills")]
    public List<CustomMonsterLoadoutItemBinding> Skills { get; set; } = new();

    public CustomMonsterPreviewBinding Clone() => new()
    {
        MonsterId = MonsterId,
        NameZh = NameZh,
        NameEn = NameEn,
        MinDay = MinDay,
        MaxDay = MaxDay,
        DifficultySlot = DifficultySlot,
        Level = Level,
        HealthMax = HealthMax,
        StartingTier = StartingTier,
        RewardGold = RewardGold,
        RewardXp = RewardXp,
        Items = Items.Select(i => i.Clone()).ToList(),
        Skills = Skills.Select(s => s.Clone()).ToList()
    };
}

/// <summary>P0-21：自定义野怪单件装备/技能预览条目（含 Size 支撑客户端 SocketId 布局）。</summary>
public sealed class CustomMonsterLoadoutItemBinding
{
    [JsonPropertyName("cardId")]
    public string CardId { get; set; } = string.Empty;

    [JsonPropertyName("wireTemplateId")]
    public string? WireTemplateId { get; set; }

    [JsonPropertyName("size")]
    public string Size { get; set; } = "Small";

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "Bronze";

    [JsonPropertyName("enchantment")]
    public string? Enchantment { get; set; }

    [JsonPropertyName("titleZh")]
    public string? TitleZh { get; set; }

    [JsonPropertyName("titleEn")]
    public string? TitleEn { get; set; }

    public CustomMonsterLoadoutItemBinding Clone() => new()
    {
        CardId = CardId,
        WireTemplateId = WireTemplateId,
        Size = Size,
        Tier = Tier,
        Enchantment = Enchantment,
        TitleZh = TitleZh,
        TitleEn = TitleEn
    };
}

/// <summary>
/// 实例级自定义卡牌视觉绑定（对应服务端侧信道 visual-bindings API，锚定 InstanceId / CustomTemplateId 防客户端白块）。
/// </summary>
public sealed class CustomCardVisualBinding
{
    public static string ResolveDefaultVisualTarget(string? cardType)
    {
        if (string.Equals(cardType, "Skill", StringComparison.OrdinalIgnoreCase))
            return "SkillIcon";
        if (string.Equals(cardType, "EventEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cardType, "CombatEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cardType, "PedestalEncounter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cardType, "EncounterStep", StringComparison.OrdinalIgnoreCase))
            return "EncounterPortrait";
        return "ItemArt";
    }

    [JsonPropertyName("instanceId")]
    public string? InstanceId { get; set; }

    [JsonPropertyName("customId")]
    public string CustomTemplateId { get; set; } = string.Empty;

    [JsonPropertyName("modId")]
    public string ModId { get; set; } = string.Empty;

    /// <summary>零借壳原生独立模板 GUID（RFC 4122 UUIDv5；对原位 Patch 为目标原版卡 GUID）。</summary>
    [JsonPropertyName("standaloneTemplateId")]
    public string StandaloneTemplateId { get; set; } = string.Empty;

    [JsonPropertyName("baseVisualTemplateId")]
    public string BaseVisualTemplateId { get; set; } = string.Empty;

    [JsonPropertyName("cardType")]
    public string CardType { get; set; } = "Item";

    [JsonPropertyName("size")]
    public string Size { get; set; } = "Medium";

    [JsonPropertyName("titleZh")]
    public string TitleZh { get; set; } = string.Empty;

    [JsonPropertyName("descZh")]
    public string DescZh { get; set; } = string.Empty;

    [JsonPropertyName("activeTooltipsZh")]
    public List<string> ActiveTooltipsZh { get; set; } = new();

    [JsonPropertyName("passiveTooltipsZh")]
    public List<string> PassiveTooltipsZh { get; set; } = new();

    [JsonPropertyName("enchantTooltipsZh")]
    public Dictionary<string, List<string>> EnchantTooltipsZh { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("customArtFile")]
    public string? CustomArtFile { get; set; }

    [JsonPropertyName("customArtSha256")]
    public string? CustomArtSha256 { get; set; }

    [JsonPropertyName("artRect")]
    public CustomCardArtRect? ArtRect { get; set; }

    [JsonPropertyName("tags")]
    public List<string> Tags { get; set; } = new();

    /// <summary>五阶基础属性映射（Bronze/Silver/Gold/Diamond/Legendary → 属性表），供客户端局内升阶对比与详情预览精确渲染。</summary>
    [JsonPropertyName("tierAttributes")]
    public Dictionary<string, Dictionary<string, double>>? TierAttributes { get; set; }

    /// <summary>附魔预览属性运算映射（附魔名 → 属性修改列表），供客户端详情预览切换任意附魔时 100% 准确计算面板数值。</summary>
    [JsonPropertyName("enchantmentPreviewOps")]
    public Dictionary<string, List<ResolvedPreviewAttrOp>>? EnchantmentPreviewOps { get; set; }

    /// <summary>通用自定义机制实时计数角标列表（任意叠层/充能/倒计时机制均可声明并自动下发给客户端实时渲染）。</summary>
    [JsonPropertyName("counterDisplays")]
    public List<ResolvedCounterDisplay>? CounterDisplays { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }

    // ── Wave 2A §0.1 新增 11 个公开契约字段 ───────────────────────────────────

    [JsonPropertyName("isPatchOverride")]
    public bool IsPatchOverride { get; set; }

    [JsonPropertyName("isCustomBorrowShell")]
    public bool IsCustomBorrowShell { get; set; }

    [JsonPropertyName("titleEn")]
    public string? TitleEn { get; set; }

    [JsonPropertyName("descEn")]
    public string? DescEn { get; set; }

    [JsonPropertyName("activeTooltipsEn")]
    public List<string>? ActiveTooltipsEn { get; set; }

    [JsonPropertyName("passiveTooltipsEn")]
    public List<string>? PassiveTooltipsEn { get; set; }

    [JsonPropertyName("enchantTooltipsEn")]
    public Dictionary<string, List<string>>? EnchantTooltipsEn { get; set; }

    [JsonPropertyName("visualTarget")]
    public string VisualTarget { get; set; } = "ItemArt";

    [JsonPropertyName("customBgArtFile")]
    public string? CustomBgArtFile { get; set; }

    [JsonPropertyName("customBgArtSha256")]
    public string? CustomBgArtSha256 { get; set; }

    [JsonPropertyName("monsterPreview")]
    public CustomMonsterPreviewBinding? MonsterPreview { get; set; }

    /// <summary>镜渊倒转仪（Polarity Inverter）实例级卡面插画水平镜像标记（仅翻插画 UV，绝不翻整卡 Transform/数字/边框）。</summary>
    [JsonPropertyName("flipArtHorizontal")]
    public bool FlipArtHorizontal { get; set; }

    /// <summary>VisualTarget == "HeroPortrait" 时的目标英雄名（如 Vanessa）。</summary>
    [JsonPropertyName("heroPortraitHero")]
    public string? HeroPortraitHero { get; set; }

    /// <summary>英雄立绘自定义缩放（0.3 ~ 3.0）。</summary>
    [JsonPropertyName("heroPortraitScale")]
    public float? HeroPortraitScale { get; set; }

    /// <summary>英雄立绘局部 X 偏移。</summary>
    [JsonPropertyName("heroPortraitOffsetX")]
    public float? HeroPortraitOffsetX { get; set; }

    /// <summary>英雄立绘局部 Y 偏移。</summary>
    [JsonPropertyName("heroPortraitOffsetY")]
    public float? HeroPortraitOffsetY { get; set; }

    /// <summary>英雄立绘是否隐藏原版 Spine 动态骨架。</summary>
    [JsonPropertyName("heroPortraitHideAnimatedSpine")]
    public bool? HeroPortraitHideAnimatedSpine { get; set; }

    /// <summary>英雄立绘可选目标皮肤限定（空/"*"=全部，"default"=仅默认原皮，或具体皮肤名/GUID）。</summary>
    [JsonPropertyName("heroPortraitTargetSkinId")]
    public string? HeroPortraitTargetSkinId { get; set; }

    /// <summary>历史版本或补丁角标文本（如 "v1.0.0"；为空时双端不渲染角标）。</summary>
    [JsonPropertyName("versionBadge")]
    public string? VersionBadge { get; set; }

    /// <summary>是否全量替换原版可见标签集（true 时客户端先清空原版标签再写入 Tags，即便 Tags 为空）。</summary>
    [JsonPropertyName("replaceTags")]
    public bool ReplaceTags { get; set; }

    /// <summary>是否清除原版卡牌任务（true 时客户端隐藏原版任务进度条与任务条目）。</summary>
    [JsonPropertyName("clearQuests")]
    public bool ClearQuests { get; set; }

    /// <summary>是否严格限定仅按 InstanceId 匹配（如灵魂缝合、镜像左右反转、动态步骤卡），绝不写入 TemplateId/CustomCardId 桶以免污染同模板其他副本。</summary>
    [JsonPropertyName("instanceOnly")]
    public bool InstanceOnly { get; set; }

    /// <summary>基于模板级绑定派生绑定到特定卡牌 InstanceId 的独立深拷贝副本（含全部 11 新属性与子对象新字段）。</summary>
    public CustomCardVisualBinding BindToInstance(string instanceId) => new()
    {
        InstanceId = instanceId,
        CustomTemplateId = CustomTemplateId,
        ModId = ModId,
        StandaloneTemplateId = StandaloneTemplateId,
        BaseVisualTemplateId = BaseVisualTemplateId,
        CardType = CardType,
        Size = Size,
        TitleZh = TitleZh,
        DescZh = DescZh,
        ActiveTooltipsZh = new List<string>(ActiveTooltipsZh),
        PassiveTooltipsZh = new List<string>(PassiveTooltipsZh),
        EnchantTooltipsZh = EnchantTooltipsZh.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value), StringComparer.OrdinalIgnoreCase),
        CustomArtFile = CustomArtFile,
        CustomArtSha256 = CustomArtSha256,
        ArtRect = ArtRect != null ? new CustomCardArtRect { Width = ArtRect.Width, Height = ArtRect.Height, CropMode = ArtRect.CropMode } : null,
        Tags = new List<string>(Tags),
        AccentColor = AccentColor,
        IsPatchOverride = IsPatchOverride,
        IsCustomBorrowShell = IsCustomBorrowShell,
        TitleEn = TitleEn,
        DescEn = DescEn,
        ActiveTooltipsEn = ActiveTooltipsEn != null ? new List<string>(ActiveTooltipsEn) : null,
        PassiveTooltipsEn = PassiveTooltipsEn != null ? new List<string>(PassiveTooltipsEn) : null,
        EnchantTooltipsEn = EnchantTooltipsEn?.ToDictionary(kv => kv.Key, kv => new List<string>(kv.Value), StringComparer.OrdinalIgnoreCase),
        VisualTarget = string.IsNullOrWhiteSpace(VisualTarget) ? ResolveDefaultVisualTarget(CardType) : VisualTarget,
        CustomBgArtFile = CustomBgArtFile,
        CustomBgArtSha256 = CustomBgArtSha256,
        MonsterPreview = MonsterPreview?.Clone(),
        FlipArtHorizontal = FlipArtHorizontal,
        HeroPortraitHero = HeroPortraitHero,
        HeroPortraitScale = HeroPortraitScale,
        HeroPortraitOffsetX = HeroPortraitOffsetX,
        HeroPortraitOffsetY = HeroPortraitOffsetY,
        HeroPortraitHideAnimatedSpine = HeroPortraitHideAnimatedSpine,
        HeroPortraitTargetSkinId = HeroPortraitTargetSkinId,
        VersionBadge = VersionBadge,
        ReplaceTags = ReplaceTags,
        ClearQuests = ClearQuests,
        InstanceOnly = InstanceOnly,
        TierAttributes = TierAttributes?.ToDictionary(
            kv => kv.Key,
            kv => new Dictionary<string, double>(kv.Value, StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase),
        EnchantmentPreviewOps = EnchantmentPreviewOps?.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Select(op => new ResolvedPreviewAttrOp
            {
                Attribute = op.Attribute,
                Operation = op.Operation,
                Value = op.Value,
                SourceAttribute = op.SourceAttribute,
                SourceMultiplier = op.SourceMultiplier,
                SourceAddOffset = op.SourceAddOffset
            }).ToList(),
            StringComparer.OrdinalIgnoreCase),
        CounterDisplays = CounterDisplays?.Select(cd => new ResolvedCounterDisplay
        {
            LabelZh = cd.LabelZh,
            SyncAttribute = cd.SyncAttribute,
            MaxValue = cd.MaxValue,
            MaxAttr = cd.MaxAttr,
            ColorHex = cd.ColorHex,
            HideWhenZero = cd.HideWhenZero,
            Style = cd.Style,
            ValueType = cd.ValueType,
            Format = cd.Format,
            Unit = cd.Unit,
            Position = cd.Position
        }).ToList()
    };
}

/// <summary>
/// Mod 内部客户端视觉资产元数据（仅允许经魔数与尺寸校验的 png/webp 图片，按 SHA-256 内容寻址）。
/// </summary>
public sealed class ModAssetEntry
{
    public string ModId { get; init; } = string.Empty;
    public string LogicalPath { get; init; } = string.Empty;
    public string FullFilePath { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long Bytes { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string ContentType { get; init; } = "image/png";
}

/// <summary>
/// 原位魔改原版卡牌补丁契约（V13.1 新增，对应 mods/&lt;mod-id&gt;/patches/*.json）：
/// 仅覆写非 null 的差量字段（四阶数值、冷却、品质、标签、附魔、技能、中文名/描述与卡图），
/// 绝不破坏基础只读库，卸载或回滚 Mod 时自动 100% 复原。
/// </summary>
public sealed class CardPatchDefinition
{
    private static readonly JsonSerializerOptions CloneOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>目标原版卡牌模板 GUID（必须存在于 GameData.db）。</summary>
    [JsonPropertyName("targetTemplateId")]
    public string TargetTemplateId { get; set; } = string.Empty;

    [JsonPropertyName("note")]
    public string? Note { get; set; }

    [JsonPropertyName("startingTier")]
    public string? StartingTier { get; set; }

    /// <summary>可选覆写原版卡牌占位尺寸（Small / Medium / Large，如 Eagle Sigil 12.0 为 Small）。</summary>
    [JsonPropertyName("size")]
    public string? Size { get; set; }

    [JsonPropertyName("spawningEligibility")]
    public string? SpawningEligibility { get; set; }

    [JsonPropertyName("heroes")]
    public List<string>? Heroes { get; set; }

    /// <summary>是否全量替换原版可见标签集（true 时以 AddTags 全量替代原版 Tags，清空未包含的旧标签）。</summary>
    [JsonPropertyName("replaceTags")]
    public bool ReplaceTags { get; set; }

    [JsonPropertyName("addTags")]
    public List<string> AddTags { get; set; } = new();

    [JsonPropertyName("removeTags")]
    public List<string> RemoveTags { get; set; } = new();

    [JsonPropertyName("addHiddenTags")]
    public List<string> AddHiddenTags { get; set; } = new();

    [JsonPropertyName("removeHiddenTags")]
    public List<string> RemoveHiddenTags { get; set; } = new();

    /// <summary>可选移除目标原版卡顶层与各品阶中的指定属性键（如主动改被动时清除残留 CooldownMax / DamageAmount）。</summary>
    [JsonPropertyName("removeAttributes")]
    public List<string>? RemoveAttributes { get; set; }

    [JsonPropertyName("attributeOverrides")]
    public Dictionary<string, double>? AttributeOverrides { get; set; }

    [JsonPropertyName("tierAttributeOverrides")]
    public Dictionary<string, Dictionary<string, double>>? TierAttributeOverrides { get; set; }

    [JsonPropertyName("enchantmentOverrides")]
    public Dictionary<string, EnchantmentData>? EnchantmentOverrides { get; set; }

    /// <summary>可选移除目标原版卡不支持的附魔键列表。</summary>
    [JsonPropertyName("removeEnchantments")]
    public List<string>? RemoveEnchantments { get; set; }

    [JsonPropertyName("abilitiesOverride")]
    public Dictionary<string, AbilityDefinition>? AbilitiesOverride { get; set; }

    [JsonPropertyName("aurasOverride")]
    public Dictionary<string, AuraDefinition>? AurasOverride { get; set; }

    /// <summary>可选按品阶精细覆写 Tiers[tier].AbilityIds。</summary>
    [JsonPropertyName("tierAbilityIdsOverride")]
    public Dictionary<string, List<string>>? TierAbilityIdsOverride { get; set; }

    /// <summary>可选按品阶精细覆写 Tiers[tier].AuraIds。</summary>
    [JsonPropertyName("tierAuraIdsOverride")]
    public Dictionary<string, List<string>>? TierAuraIdsOverride { get; set; }

    /// <summary>可选全量替换原版卡牌的 Quests 任务列表（用于历史任务卡回溯）。</summary>
    [JsonPropertyName("questsOverride")]
    public List<QuestDefinition>? QuestsOverride { get; set; }

    /// <summary>是否清空原版卡牌的全部 Quests 并同步移除 HiddenTags 中的 "Quest"。</summary>
    [JsonPropertyName("clearQuests")]
    public bool ClearQuests { get; set; }

    /// <summary>可选历史任务本地化哈希覆写表（Key = QuestEntry/Reward 的 LocalizedText.Key，Value = 中文译文），自动并入四层词典 HashOverrides。</summary>
    [JsonPropertyName("questLocalizationOverrides")]
    public Dictionary<string, string>? QuestLocalizationOverrides { get; set; }

    /// <summary>可选版本角标文本（如 "v1.0.0"），供双端悬停卡面展示。</summary>
    [JsonPropertyName("versionBadge")]
    public string? VersionBadge { get; set; }

    /// <summary>V14 为被魔改的原版卡牌挂载开放自定义沙盒机制列表。</summary>
    [JsonPropertyName("customMechanicsOverride")]
    public List<CardMechanicAttachment>? CustomMechanicsOverride { get; set; }

    [JsonPropertyName("titleZh")]
    public string? TitleZh { get; set; }

    [JsonPropertyName("titleEn")]
    public string? TitleEn { get; set; }

    [JsonPropertyName("descZh")]
    public string? DescZh { get; set; }

    [JsonPropertyName("descEn")]
    public string? DescEn { get; set; }

    [JsonPropertyName("activeTooltipsZh")]
    public List<string>? ActiveTooltipsZh { get; set; }

    [JsonPropertyName("passiveTooltipsZh")]
    public List<string>? PassiveTooltipsZh { get; set; }

    [JsonPropertyName("enchantTooltipsZh")]
    public Dictionary<string, List<string>>? EnchantTooltipsZh { get; set; }

    [JsonPropertyName("activeTooltipsEn")]
    public List<string>? ActiveTooltipsEn { get; set; }

    [JsonPropertyName("passiveTooltipsEn")]
    public List<string>? PassiveTooltipsEn { get; set; }

    [JsonPropertyName("enchantTooltipsEn")]
    public Dictionary<string, List<string>>? EnchantTooltipsEn { get; set; }

    [JsonPropertyName("customArtFile")]
    public string? CustomArtFile { get; set; }

    /// <summary>D3-P1-12：可选覆写奇遇/遭遇独立背景图。</summary>
    [JsonPropertyName("customBgArtFile")]
    public string? CustomBgArtFile { get; set; }

    /// <summary>P0-25：可选覆写被魔改原版卡的实时计数徽章列表。</summary>
    [JsonPropertyName("counterDisplaysOverride")]
    public List<MechanicCounterDisplay>? CounterDisplaysOverride { get; set; }

    [JsonPropertyName("artRect")]
    public CustomCardArtRect? ArtRect { get; set; }

    [JsonPropertyName("accentColor")]
    public string? AccentColor { get; set; }

    /// <summary>P1-04：可选覆写原版遭遇切板键。</summary>
    [JsonPropertyName("boardOverride")]
    public string? BoardOverride { get; set; }

    /// <summary>P1-04：可选覆写原版遭遇演出键。</summary>
    [JsonPropertyName("presentation")]
    public string? Presentation { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>深拷贝原版模板并增量合并补丁差量，产出全新不可变覆写模板（不修改原版实例）。</summary>
    public CardTemplate ApplyToTemplate(CardTemplate sourceCard, string modId)
    {
        if (!string.IsNullOrWhiteSpace(VersionBadge)
            || string.Equals(modId, HistoricalCardCatalog.SyntheticModId, StringComparison.OrdinalIgnoreCase))
        {
            HistoricalPatchSanitizer.Sanitize(this);
        }

        // 通过 JSON 往返深拷贝确保 Tier/Ability/Aura/Enchantment 零引用共享污染
        string raw = JsonSerializer.Serialize(sourceCard, CloneOptions);
        var cloned = JsonSerializer.Deserialize<CardTemplate>(raw, CloneOptions)
            ?? throw new InvalidOperationException($"无法深拷贝目标原版卡牌模板 '{sourceCard.Id}'。");

        cloned.Version = $"patch:{modId}";
        if (!string.IsNullOrWhiteSpace(StartingTier))
            cloned.StartingTier = StartingTier.Trim();
        if (!string.IsNullOrWhiteSpace(Size))
        {
            string cleanSize = Size.Trim();
            if (Enum.TryParse<CardSize>(cleanSize, ignoreCase: true, out var parsedSize))
                cloned.Size = parsedSize.ToString();
            else
                cloned.Size = cleanSize;
        }
        if (!string.IsNullOrWhiteSpace(SpawningEligibility))
            cloned.SpawningEligibility = SpawningEligibility.Trim();
        if (!string.IsNullOrWhiteSpace(BoardOverride))
            cloned.BoardOverride = BoardOverride.Trim();
        if (!string.IsNullOrWhiteSpace(Presentation))
            cloned.Presentation = Presentation.Trim();
        if (Heroes is { Count: > 0 })
            cloned.Heroes = new List<string>(Heroes);

        // Layer 1 标签/属性双轨防火墙：可见 Tags 严格经 CardTagContract.TryAcceptVisibleTag 校验（严禁混入 "Tiny" 等状态伪标签）
        if (ReplaceTags || AddTags.Count > 0 || RemoveTags.Count > 0)
        {
            var tagSet = ReplaceTags
                ? new List<string>()
                : new List<string>(cloned.Tags.Where(CardTagContract.IsOfficialVisibleCardTag));
            foreach (var r in RemoveTags)
                tagSet.RemoveAll(t => string.Equals(t, r, StringComparison.OrdinalIgnoreCase));
            foreach (var a in AddTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(a))
                {
                    string canonical = a.Trim();
                    if (!tagSet.Any(t => string.Equals(t, canonical, StringComparison.OrdinalIgnoreCase)))
                        tagSet.Add(canonical);
                }
            }
            cloned.Tags = tagSet;
        }

        if (AddHiddenTags.Count > 0 || RemoveHiddenTags.Count > 0)
        {
            var hSet = new List<string>(cloned.HiddenTags);
            foreach (var r in RemoveHiddenTags)
                hSet.RemoveAll(t => string.Equals(t, r, StringComparison.OrdinalIgnoreCase));
            foreach (var a in AddHiddenTags)
            {
                if (!string.IsNullOrWhiteSpace(a) && !hSet.Any(t => string.Equals(t, a, StringComparison.OrdinalIgnoreCase)))
                    hSet.Add(a.Trim());
            }
            cloned.HiddenTags = hSet;
        }

        // 任务覆写与清除（同步维护 HiddenTags 中的 "Quest"）
        if (ClearQuests)
        {
            cloned.Quests = null;
            cloned.HiddenTags.RemoveAll(t => string.Equals(t, "Quest", StringComparison.OrdinalIgnoreCase));
        }
        else if (QuestsOverride != null)
        {
            if (QuestsOverride.Count == 0)
            {
                cloned.Quests = null;
                cloned.HiddenTags.RemoveAll(t => string.Equals(t, "Quest", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                string qJson = JsonSerializer.Serialize(QuestsOverride, CloneOptions);
                cloned.Quests = JsonSerializer.Deserialize<List<QuestDefinition>>(qJson, CloneOptions);
                if (!cloned.HiddenTags.Any(t => string.Equals(t, "Quest", StringComparison.OrdinalIgnoreCase)))
                    cloned.HiddenTags.Add("Quest");
            }
        }

        // 显式移除已废弃的基线属性（避免主动改被动或改效果类型后残留旧 CooldownMax / DamageAmount）
        if (RemoveAttributes is { Count: > 0 })
        {
            foreach (var rawAttr in RemoveAttributes)
            {
                if (string.IsNullOrWhiteSpace(rawAttr)) continue;
                string attrKey = rawAttr.Trim();
                if (cloned.Attributes != null)
                {
                    var matchTop = cloned.Attributes.Keys.FirstOrDefault(k => string.Equals(k, attrKey, StringComparison.OrdinalIgnoreCase));
                    if (matchTop != null) cloned.Attributes.Remove(matchTop);
                }
                if (cloned.Tiers != null)
                {
                    foreach (var td in cloned.Tiers.Values)
                    {
                        if (td?.Attributes == null) continue;
                        var matchTier = td.Attributes.Keys.FirstOrDefault(k => string.Equals(k, attrKey, StringComparison.OrdinalIgnoreCase));
                        if (matchTier != null) td.Attributes.Remove(matchTier);
                    }
                }
            }
        }

        if (AttributeOverrides is { Count: > 0 })
        {
            cloned.Attributes ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in AttributeOverrides)
            {
                cloned.Attributes[k] = v;
                // P0-25：同步覆写各阶已有同名基线键，防止原版卡 Tiers[*].Attributes 静默吞没顶层 attributeOverrides；
                // 若同时提供更精细的 TierAttributeOverrides，将在下方优先覆写指定品阶。
                if (cloned.Tiers != null)
                {
                    foreach (var td in cloned.Tiers.Values)
                    {
                        if (td?.Attributes != null && td.Attributes.ContainsKey(k))
                            td.Attributes[k] = v;
                    }
                }
            }
        }

        if (TierAttributeOverrides is { Count: > 0 })
        {
            cloned.Tiers ??= new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase);
            // 降阶新建时确定性选用当前最低已有阶作为 donor，杜绝 Dictionary 枚举无序漂移
            static TierData? PickLowestTierDonor(Dictionary<string, TierData> tiers)
            {
                TierData? best = null;
                int bestOrder = int.MaxValue;
                foreach (var (k, td) in tiers)
                {
                    if (td == null) continue;
                    int ord = (int)TierHelper.ParseTier(k);
                    if (ord < bestOrder)
                    {
                        bestOrder = ord;
                        best = td;
                    }
                }
                return best;
            }

            foreach (var (tierName, attrDelta) in TierAttributeOverrides.OrderBy(kv => (int)TierHelper.ParseTier(kv.Key)))
            {
                if (attrDelta == null) continue;
                var existingKey = cloned.Tiers.Keys.FirstOrDefault(k => string.Equals(k, tierName, StringComparison.OrdinalIgnoreCase));
                if (existingKey == null)
                {
                    var newTier = new TierData
                    {
                        Attributes = new Dictionary<string, double>(attrDelta, StringComparer.OrdinalIgnoreCase)
                    };
                    var donor = PickLowestTierDonor(cloned.Tiers);
                    if (donor != null)
                    {
                        newTier.AbilityIds.AddRange(donor.AbilityIds);
                        newTier.AuraIds.AddRange(donor.AuraIds);
                        newTier.TooltipIds.AddRange(donor.TooltipIds);
                    }
                    cloned.Tiers[tierName] = newTier;
                }
                else
                {
                    var td = cloned.Tiers[existingKey];
                    foreach (var (ak, av) in attrDelta)
                    {
                        var existingAttrKey = td.Attributes.Keys.FirstOrDefault(k => string.Equals(k, ak, StringComparison.OrdinalIgnoreCase));
                        if (existingAttrKey != null && !string.Equals(existingAttrKey, ak, StringComparison.Ordinal))
                            td.Attributes.Remove(existingAttrKey);
                        td.Attributes[ak] = av;
                    }
                }
            }
        }

        // StartingTier 升阶裁剪与 Legendary ('Diamond','Legendary') 双键不变量守卫
        if (!string.IsNullOrWhiteSpace(StartingTier) && cloned.Tiers is { Count: > 0 })
        {
            CardTier startTier = TierHelper.ParseTier(cloned.StartingTier);
            if (startTier == CardTier.Legendary)
            {
                // Legendary 豁免：强剪 Bronze/Silver/Gold，并强制保/补 ('Diamond', 'Legendary') 双键
                var toRemove = cloned.Tiers.Keys
                    .Where(k =>
                    {
                        var ct = TierHelper.ParseTier(k);
                        return ct != CardTier.Diamond && ct != CardTier.Legendary;
                    })
                    .ToList();
                foreach (var rk in toRemove)
                    cloned.Tiers.Remove(rk);

                var diamondKey = cloned.Tiers.Keys.FirstOrDefault(k => string.Equals(k, "Diamond", StringComparison.OrdinalIgnoreCase));
                var legendaryKey = cloned.Tiers.Keys.FirstOrDefault(k => string.Equals(k, "Legendary", StringComparison.OrdinalIgnoreCase));
                if (legendaryKey != null && diamondKey == null)
                {
                    cloned.Tiers["Diamond"] = CloneTierData(cloned.Tiers[legendaryKey]);
                }
                else if (diamondKey != null && legendaryKey == null)
                {
                    cloned.Tiers["Legendary"] = CloneTierData(cloned.Tiers[diamondKey]);
                }
            }
            else
            {
                var toRemove = cloned.Tiers.Keys
                    .Where(k => TierHelper.ParseTier(k) < startTier)
                    .ToList();
                foreach (var rk in toRemove)
                    cloned.Tiers.Remove(rk);

                string canonicalStart = startTier.ToString();
                if (!cloned.Tiers.Keys.Any(k => string.Equals(k, canonicalStart, StringComparison.OrdinalIgnoreCase))
                    && cloned.Tiers.Count > 0)
                {
                    var lowestRemaining = cloned.Tiers
                        .OrderBy(kv => (int)TierHelper.ParseTier(kv.Key))
                        .First().Value;
                    cloned.Tiers[canonicalStart] = CloneTierData(lowestRemaining);
                }
            }
        }

        if (RemoveEnchantments is { Count: > 0 } && cloned.Enchantments != null)
        {
            foreach (var remEnch in RemoveEnchantments)
            {
                if (string.IsNullOrWhiteSpace(remEnch)) continue;
                var match = cloned.Enchantments.Keys.FirstOrDefault(k => string.Equals(k, remEnch.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    cloned.Enchantments.Remove(match);
            }
        }

        if (EnchantmentOverrides is { Count: > 0 })
        {
            cloned.Enchantments ??= new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ek, ev) in EnchantmentOverrides)
            {
                if (ev == null || string.IsNullOrWhiteSpace(ek)) continue;
                string evJson = JsonSerializer.Serialize(ev, CloneOptions);
                var clonedEnch = JsonSerializer.Deserialize<EnchantmentData>(evJson, CloneOptions);
                if (clonedEnch == null) continue;
                if (clonedEnch.Tags is { Count: > 0 })
                {
                    clonedEnch.Tags = clonedEnch.Tags
                        .Where(CardTagContract.TryAcceptVisibleTag)
                        .Select(t => t.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                if (clonedEnch.Abilities is { Count: > 0 })
                    clonedEnch.HasAbilities = true;
                if (clonedEnch.Auras is { Count: > 0 })
                    clonedEnch.HasAuras = true;

                var existingEnchKey = cloned.Enchantments.Keys.FirstOrDefault(k => string.Equals(k, ek.Trim(), StringComparison.OrdinalIgnoreCase));
                if (existingEnchKey != null && !string.Equals(existingEnchKey, ek.Trim(), StringComparison.Ordinal))
                    cloned.Enchantments.Remove(existingEnchKey);
                cloned.Enchantments[ek.Trim()] = clonedEnch;
            }
        }

        // 历史补丁一致性收口：
        // 1) 若历史补丁在 Tiers 中引入了 AmmoMax > 0（如老版本 4s 弹药火炸弹 Fire Bomb [v5.0.0]），确保 HiddenTags 包含 "Ammo"；
        // 2) 若历史补丁以动态自光环计算输出属性（如 Cannon [8.0]/[13.0] 的 BurnApplyAmount = 10% Damage），且 TierAttributeOverrides 未显式提供该输出属性，
        //    则将继承自当前版的残留静态底值归零（保留属性键供 HasNonAuraAttribute 识别，但不与动态光环重复叠加）。
        if (!string.IsNullOrWhiteSpace(VersionBadge)
            || string.Equals(modId, HistoricalCardCatalog.SyntheticModId, StringComparison.OrdinalIgnoreCase))
        {
            bool anyTierHasAmmo = cloned.Tiers != null
                && cloned.Tiers.Values.Any(td => td?.Attributes != null
                    && td.Attributes.TryGetValue("AmmoMax", out double am) && am > 0);
            if (anyTierHasAmmo && !cloned.HiddenTags.Any(t => string.Equals(t, "Ammo", StringComparison.OrdinalIgnoreCase)))
                cloned.HiddenTags.Add("Ammo");

            if (AurasOverride is { Count: > 0 } && cloned.Tiers is { Count: > 0 })
            {
                foreach (var au in AurasOverride.Values)
                {
                    var act = au?.Action;
                    if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(act.Operation ?? "Add", "Add", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var vn = act.GetValueNode(GameDatabaseLoader.JsonOptions);
                    if (vn == null || vn.Type == null || !vn.Type.StartsWith("TReferenceValue", StringComparison.Ordinal))
                        continue;
                    string dynAttr = act.ResolveCardAttributeName(string.Empty);
                    if (!Runtime.CardInstance.IsOutputMagnitudeAttribute(dynAttr))
                        continue;
                    bool patchExplicitlySetsAttr = TierAttributeOverrides != null
                        && TierAttributeOverrides.Values.Any(t => t != null && t.ContainsKey(dynAttr));
                    if (patchExplicitlySetsAttr)
                        continue;

                    foreach (var td in cloned.Tiers.Values)
                    {
                        if (td?.Attributes != null && td.Attributes.ContainsKey(dynAttr))
                            td.Attributes[dynAttr] = 0.0;
                    }
                }
            }
        }

        // 将 EnchantTooltipsZh 回填至目标 EnchantmentData.Localization，确保服务端 TooltipFormatter 与客户端渲染一致
        if (EnchantTooltipsZh is { Count: > 0 } && cloned.Enchantments is { Count: > 0 })
        {
            foreach (var (ek, tips) in EnchantTooltipsZh)
            {
                if (string.IsNullOrWhiteSpace(ek) || tips is not { Count: > 0 }) continue;
                var matchKey = cloned.Enchantments.Keys.FirstOrDefault(k => string.Equals(k, ek.Trim(), StringComparison.OrdinalIgnoreCase));
                if (matchKey == null) continue;
                var enchData = cloned.Enchantments[matchKey];
                if (enchData == null) continue;
                enchData.Localization ??= new LocalizationBlock();
                var entries = new List<TooltipEntry>(tips.Count);
                for (int ti = 0; ti < tips.Count; ti++)
                {
                    string tipText = tips[ti];
                    if (string.IsNullOrWhiteSpace(tipText)) continue;
                    entries.Add(new TooltipEntry
                    {
                        TooltipType = "Active",
                        Content = new LocalizedText
                        {
                            Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(tipText),
                            Text = tipText
                        }
                    });
                }
                if (entries.Count > 0)
                    enchData.Localization.Tooltips = entries;
            }
        }

        if (AbilitiesOverride != null)
        {
            string abJson = JsonSerializer.Serialize(AbilitiesOverride, CloneOptions);
            cloned.Abilities = JsonSerializer.Deserialize<Dictionary<string, AbilityDefinition>>(abJson, CloneOptions)
                ?? new Dictionary<string, AbilityDefinition>();
            if (cloned.Tiers != null && cloned.Tiers.Count > 0)
            {
                var allKeys = cloned.Abilities.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                foreach (var td in cloned.Tiers.Values)
                {
                    td.AbilityIds.Clear();
                    td.AbilityIds.AddRange(allKeys);
                }
            }
        }

        if (TierAbilityIdsOverride is { Count: > 0 } && cloned.Tiers != null)
        {
            foreach (var (tierName, ids) in TierAbilityIdsOverride)
            {
                if (ids == null) continue;
                var matchTier = cloned.Tiers.Keys.FirstOrDefault(k => string.Equals(k, tierName, StringComparison.OrdinalIgnoreCase));
                if (matchTier == null) continue;
                var td = cloned.Tiers[matchTier];
                td.AbilityIds.Clear();
                foreach (var id in ids)
                {
                    if (!string.IsNullOrWhiteSpace(id) && cloned.Abilities.ContainsKey(id))
                        td.AbilityIds.Add(id);
                }
            }
        }

        if (AurasOverride != null)
        {
            string auJson = JsonSerializer.Serialize(AurasOverride, CloneOptions);
            cloned.Auras = JsonSerializer.Deserialize<Dictionary<string, AuraDefinition>>(auJson, CloneOptions)
                ?? new Dictionary<string, AuraDefinition>();
            if (cloned.Tiers != null && cloned.Tiers.Count > 0)
            {
                var allKeys = cloned.Auras.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                foreach (var td in cloned.Tiers.Values)
                {
                    td.AuraIds.Clear();
                    td.AuraIds.AddRange(allKeys);
                }
            }
        }

        if (TierAuraIdsOverride is { Count: > 0 } && cloned.Tiers != null)
        {
            foreach (var (tierName, ids) in TierAuraIdsOverride)
            {
                if (ids == null) continue;
                var matchTier = cloned.Tiers.Keys.FirstOrDefault(k => string.Equals(k, tierName, StringComparison.OrdinalIgnoreCase));
                if (matchTier == null) continue;
                var td = cloned.Tiers[matchTier];
                td.AuraIds.Clear();
                foreach (var id in ids)
                {
                    if (!string.IsNullOrWhiteSpace(id) && cloned.Auras.ContainsKey(id))
                        td.AuraIds.Add(id);
                }
            }
        }

        if (CustomMechanicsOverride != null)
        {
            cloned.CustomMechanics = CustomMechanicsOverride.Count > 0
                ? CustomMechanicsOverride.Select(m => new CardMechanicAttachment
                {
                    MechanicId = m.MechanicId,
                    Enabled = m.Enabled,
                    Params = new Dictionary<string, JsonElement>(m.Params, StringComparer.OrdinalIgnoreCase)
                }).ToList()
                : null;
        }

        if (!string.IsNullOrWhiteSpace(TitleEn))
            cloned.InternalName = TitleEn.Trim();

        if (!string.IsNullOrWhiteSpace(TitleZh) || !string.IsNullOrWhiteSpace(DescZh)
            || ActiveTooltipsZh != null || PassiveTooltipsZh != null)
        {
            cloned.Localization ??= new LocalizationBlock();
            if (!string.IsNullOrWhiteSpace(TitleZh))
            {
                cloned.Localization.Title = new LocalizedText
                {
                    Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(TitleZh),
                    Text = TitleZh
                };
            }
            if (!string.IsNullOrWhiteSpace(DescZh))
            {
                cloned.InternalDescription = DescZh;
                cloned.Localization.Description = new LocalizedText
                {
                    Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(DescZh),
                    Text = DescZh
                };
            }
            if (ActiveTooltipsZh != null || PassiveTooltipsZh != null)
            {
                var tips = new List<TooltipEntry>();
                if (ActiveTooltipsZh != null)
                {
                    foreach (var tip in ActiveTooltipsZh)
                    {
                        tips.Add(new TooltipEntry
                        {
                            TooltipType = "Active",
                            Content = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(tip), Text = tip }
                        });
                    }
                }
                if (PassiveTooltipsZh != null)
                {
                    foreach (var tip in PassiveTooltipsZh)
                    {
                        tips.Add(new TooltipEntry
                        {
                            TooltipType = "Passive",
                            Content = new LocalizedText { Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(tip), Text = tip }
                        });
                    }
                }
                cloned.Localization.Tooltips = tips;
                if (cloned.Tiers != null)
                {
                    foreach (var td in cloned.Tiers.Values)
                    {
                        td.TooltipIds.Clear();
                        for (int idx = 0; idx < tips.Count; idx++)
                            td.TooltipIds.Add(idx);
                    }
                }
            }
        }

        return cloned;
    }

    private static TierData CloneTierData(TierData source) => new()
    {
        Attributes = new Dictionary<string, double>(source.Attributes, StringComparer.OrdinalIgnoreCase),
        AbilityIds = new List<string>(source.AbilityIds),
        AuraIds = new List<string>(source.AuraIds),
        TooltipIds = new List<int>(source.TooltipIds)
    };

    public bool HasVisualOrTextOverride =>
        !string.IsNullOrWhiteSpace(TitleZh)
        || !string.IsNullOrWhiteSpace(TitleEn)
        || !string.IsNullOrWhiteSpace(DescZh)
        || !string.IsNullOrWhiteSpace(DescEn)
        || !string.IsNullOrWhiteSpace(CustomArtFile)
        || !string.IsNullOrWhiteSpace(CustomBgArtFile)
        || (ActiveTooltipsZh is { Count: > 0 })
        || (PassiveTooltipsZh is { Count: > 0 })
        || (EnchantTooltipsZh is { Count: > 0 })
        || (ActiveTooltipsEn is { Count: > 0 })
        || (PassiveTooltipsEn is { Count: > 0 })
        || (EnchantTooltipsEn is { Count: > 0 })
        || (QuestLocalizationOverrides is { Count: > 0 })
        || (CounterDisplaysOverride is { Count: > 0 })
        || !string.IsNullOrWhiteSpace(AccentColor)
        || !string.IsNullOrWhiteSpace(VersionBadge);

    /// <summary>P0-25：只要补丁对目标原版卡存在任意字段改动（数值/阶位/尺寸/标签/任务/附魔/能力/光环/机制/文本/美术/计数器/切板等）均返回 true。</summary>
    public bool HasAnyMutation =>
        HasVisualOrTextOverride
        || !string.IsNullOrWhiteSpace(StartingTier)
        || !string.IsNullOrWhiteSpace(Size)
        || !string.IsNullOrWhiteSpace(SpawningEligibility)
        || (Heroes is { Count: > 0 })
        || ReplaceTags
        || AddTags.Count > 0
        || RemoveTags.Count > 0
        || AddHiddenTags.Count > 0
        || RemoveHiddenTags.Count > 0
        || (RemoveAttributes is { Count: > 0 })
        || (AttributeOverrides is { Count: > 0 })
        || (TierAttributeOverrides is { Count: > 0 })
        || (EnchantmentOverrides is { Count: > 0 })
        || (RemoveEnchantments is { Count: > 0 })
        || AbilitiesOverride != null
        || AurasOverride != null
        || (TierAbilityIdsOverride is { Count: > 0 })
        || (TierAuraIdsOverride is { Count: > 0 })
        || QuestsOverride != null
        || ClearQuests
        || (CustomMechanicsOverride is { Count: > 0 })
        || ArtRect != null
        || !string.IsNullOrWhiteSpace(BoardOverride)
        || !string.IsNullOrWhiteSpace(Presentation);

    /// <summary>
    /// 视觉换肤底座判定：仅修改卡面贴图（CustomArtFile / CustomBgArtFile / ArtRect），
    /// 绝不含任何数值、品阶、尺寸、标签、任务、技能、光环、机制、文案或切板改动。
    /// </summary>
    [JsonIgnore]
    public bool IsVisualArtOnly =>
        (!string.IsNullOrWhiteSpace(CustomArtFile) || !string.IsNullOrWhiteSpace(CustomBgArtFile) || ArtRect != null)
        && string.IsNullOrWhiteSpace(StartingTier)
        && string.IsNullOrWhiteSpace(Size)
        && string.IsNullOrWhiteSpace(SpawningEligibility)
        && (Heroes == null || Heroes.Count == 0)
        && !ReplaceTags
        && AddTags.Count == 0
        && RemoveTags.Count == 0
        && AddHiddenTags.Count == 0
        && RemoveHiddenTags.Count == 0
        && (RemoveAttributes == null || RemoveAttributes.Count == 0)
        && (AttributeOverrides == null || AttributeOverrides.Count == 0)
        && (TierAttributeOverrides == null || TierAttributeOverrides.Count == 0)
        && (EnchantmentOverrides == null || EnchantmentOverrides.Count == 0)
        && (RemoveEnchantments == null || RemoveEnchantments.Count == 0)
        && AbilitiesOverride == null
        && AurasOverride == null
        && (TierAbilityIdsOverride == null || TierAbilityIdsOverride.Count == 0)
        && (TierAuraIdsOverride == null || TierAuraIdsOverride.Count == 0)
        && QuestsOverride == null
        && !ClearQuests
        && (QuestLocalizationOverrides == null || QuestLocalizationOverrides.Count == 0)
        && (CustomMechanicsOverride == null || CustomMechanicsOverride.Count == 0)
        && string.IsNullOrWhiteSpace(TitleZh)
        && string.IsNullOrWhiteSpace(TitleEn)
        && string.IsNullOrWhiteSpace(DescZh)
        && string.IsNullOrWhiteSpace(DescEn)
        && (ActiveTooltipsZh == null || ActiveTooltipsZh.Count == 0)
        && (PassiveTooltipsZh == null || PassiveTooltipsZh.Count == 0)
        && (EnchantTooltipsZh == null || EnchantTooltipsZh.Count == 0)
        && (ActiveTooltipsEn == null || ActiveTooltipsEn.Count == 0)
        && (PassiveTooltipsEn == null || PassiveTooltipsEn.Count == 0)
        && (EnchantTooltipsEn == null || EnchantTooltipsEn.Count == 0)
        && (CounterDisplaysOverride == null || CounterDisplaysOverride.Count == 0)
        && string.IsNullOrWhiteSpace(AccentColor)
        && string.IsNullOrWhiteSpace(VersionBadge)
        && string.IsNullOrWhiteSpace(BoardOverride)
        && string.IsNullOrWhiteSpace(Presentation);
}

/// <summary>
/// 单个已解析的 Mod 完整内容包。
/// </summary>
public sealed class ModPackage
{
    public required ModManifest Manifest { get; init; }
    public required string RootDirectory { get; init; }
    public List<CustomCardDefinition> Cards { get; } = new();
    public List<CardPatchDefinition> Patches { get; } = new();
    public List<CustomEventDefinition> Events { get; } = new();
    public List<CustomReplacementSetDefinition> ReplacementSets { get; } = new();
    public List<MonsterTemplate> Monsters { get; } = new();
    public List<CustomModeDefinition> Modes { get; } = new();
    /// <summary>P0-22：本 Mod 注册的自定义肉鸽突变词条列表（来自 modes/*mutator*.json 或 modes/*.json 中的 mutators 数组）。</summary>
    public List<MutatorMetadata> CustomMutators { get; } = new();
    /// <summary>V14 本 Mod 注册的开放声明式沙盒自定义机制定义列表（来自 mechanics/*.json）。</summary>
    public List<MechanicDefinition> Mechanics { get; } = new();
    /// <summary>视觉换肤底座：本 Mod 声明的英雄立绘/皮肤覆写列表（来自 mod.json.heroPortraits 或 hero_portraits.json）。</summary>
    public List<HeroPortraitOverride> HeroPortraits { get; } = new();
    public LocalizationOverlayDocument? LocalizationOverlay { get; set; }
    public Dictionary<string, ModAssetEntry> AssetsByLogicalPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>由 assets/art_manifest.json 读取的逻辑路径 -> 预期 SHA-256，用于 Gate #8 完整性比对。</summary>
    public Dictionary<string, string> ExpectedAssetSha256ByPath { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CustomCardVisualBinding> VisualBindingsByCustomId { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string PackageHash { get; set; } = string.Empty;

    /// <summary>
    /// 旁路纯视觉 Mod 判定（Phase 0 视觉旁路单一权威属性）：
    /// 仅包含贴图/立绘/皮肤/本地化覆盖且未声明 ForcesGhostPoolIsolation 时返回 true，0 污染正常入榜与写池。
    /// </summary>
    [JsonIgnore]
    public bool IsVisualOnly =>
        Cards.Count == 0
        && Patches.All(p => p != null && p.IsVisualArtOnly)
        && Events.Count == 0
        && ReplacementSets.Count == 0
        && Monsters.Count == 0
        && Modes.Count == 0
        && CustomMutators.Count == 0
        && Mechanics.Count == 0
        && !(Manifest?.ForcesGhostPoolIsolation ?? false);

    /// <summary>
    /// 统一兼容清洗已存旧 Mod 中的 <c>{ability.X}</c> / <c>{aura.X}</c> / <c>{item.X}</c> 文案占位符，
    /// 并同步刷新对应 <see cref="VisualBindingsByCustomId"/> 缓存条目，确保服务端下发至 PC/Android 的文案 0 占位符裸露。
    /// </summary>
    public bool NormalizeAllCardTooltipPlaceholders()
    {
        bool anyChanged = false;
        for (int i = 0; i < Cards.Count; i++)
        {
            var card = Cards[i];
            if (card == null) continue;

            bool cardChanged = card.NormalizeTooltipPlaceholders();
            if (cardChanged) anyChanged = true;

            if (!string.IsNullOrWhiteSpace(card.CustomId)
                && VisualBindingsByCustomId.TryGetValue(card.CustomId.Trim(), out var binding)
                && binding != null)
            {
                bool bindingHasLegacy = CustomCardDefinition.ContainsLegacyTooltipPlaceholder(binding.DescZh)
                    || CustomCardDefinition.ContainsLegacyTooltipPlaceholder(binding.DescEn)
                    || binding.ActiveTooltipsZh.Any(CustomCardDefinition.ContainsLegacyTooltipPlaceholder)
                    || binding.PassiveTooltipsZh.Any(CustomCardDefinition.ContainsLegacyTooltipPlaceholder)
                    || (binding.ActiveTooltipsEn?.Any(CustomCardDefinition.ContainsLegacyTooltipPlaceholder) ?? false)
                    || (binding.PassiveTooltipsEn?.Any(CustomCardDefinition.ContainsLegacyTooltipPlaceholder) ?? false)
                    || binding.EnchantTooltipsZh.Values.Any(v => v.Any(CustomCardDefinition.ContainsLegacyTooltipPlaceholder));

                if (cardChanged || bindingHasLegacy)
                {
                    binding.DescZh = card.DescZh;
                    binding.DescEn = card.DescEn;
                    binding.ActiveTooltipsZh = new List<string>(card.ActiveTooltipsZh);
                    binding.PassiveTooltipsZh = new List<string>(card.PassiveTooltipsZh);
                    binding.ActiveTooltipsEn = card.ActiveTooltipsEn != null ? new List<string>(card.ActiveTooltipsEn) : null;
                    binding.PassiveTooltipsEn = card.PassiveTooltipsEn != null ? new List<string>(card.PassiveTooltipsEn) : null;
                    if (card.EnchantTooltipsZh is { Count: > 0 })
                    {
                        var clonedEnch = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in card.EnchantTooltipsZh)
                            clonedEnch[kv.Key] = new List<string>(kv.Value);
                        binding.EnchantTooltipsZh = clonedEnch;
                    }
                    anyChanged = true;
                }
            }
        }
        return anyChanged;
    }
}

/// <summary>校验告警严重度。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModValidationSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>单条 Mod 校验问题记录（含所属闸门编号 1~10 与精准中文修复建议）。</summary>
public sealed record ModValidationIssue(
    ModValidationSeverity Severity,
    string ModId,
    string Code,
    string Message,
    string? TargetId = null,
    int GateId = 0,
    string? FixHintZh = null);

/// <summary>单道防 Bug 铁闸执行结果 DTO。</summary>
public sealed class ModGateResult
{
    [JsonPropertyName("gateId")]
    public int GateId { get; set; }

    [JsonPropertyName("key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("nameZh")]
    public string NameZh { get; set; } = string.Empty;

    /// <summary>PASS | WARN | FAIL | SKIP。</summary>
    [JsonPropertyName("status")]
    public string Status { get; set; } = "PASS";

    [JsonPropertyName("durationMs")]
    public long DurationMs { get; set; }

    [JsonPropertyName("issues")]
    public List<ModValidationIssue> Issues { get; set; } = new();
}

/// <summary>闸门 #9：50 场真实 CombatSimulator 沙盒压力体检报告 DTO。</summary>
public sealed class ModCombatStressReport
{
    [JsonPropertyName("matchesRun")]
    public int MatchesRun { get; set; }

    [JsonPropertyName("seedBase")]
    public int SeedBase { get; set; }

    [JsonPropertyName("exceptions")]
    public int Exceptions { get; set; }

    [JsonPropertyName("maxDurationHits")]
    public int MaxDurationHits { get; set; }

    [JsonPropertyName("cascadeGuardTrips")]
    public int CascadeGuardTrips { get; set; }

    [JsonPropertyName("numericCorruptions")]
    public int NumericCorruptions { get; set; }

    [JsonPropertyName("slowMatchesOver200ms")]
    public int SlowMatchesOver200ms { get; set; }

    [JsonPropertyName("avgMatchMs")]
    public double AvgMatchMs { get; set; }

    [JsonPropertyName("p95MatchMs")]
    public double P95MatchMs { get; set; }

    [JsonPropertyName("maxMatchMs")]
    public double MaxMatchMs { get; set; }

    [JsonPropertyName("modSideWins")]
    public int ModSideWins { get; set; }

    [JsonPropertyName("modSideWinRatePct")]
    public double ModSideWinRatePct { get; set; }

    [JsonPropertyName("avgFightDurationSec")]
    public double AvgFightDurationSec { get; set; }

    [JsonPropertyName("testedCardIds")]
    public List<string> TestedCardIds { get; set; } = new();

    [JsonPropertyName("balanceHintZh")]
    public string BalanceHintZh { get; set; } = string.Empty;

    [JsonPropertyName("mechanicCircuitBreakerTrips")]
    public int MechanicCircuitBreakerTrips { get; set; }

    [JsonPropertyName("mechanicBudgetViolations")]
    public int MechanicBudgetViolations { get; set; }

    [JsonPropertyName("mechanicDiagnostics")]
    public List<MechanicDiagnostic> MechanicDiagnostics { get; set; } = new();
}

/// <summary>V13.1 工业级 10 道防 Bug 铁闸完整诊断报告 DTO。</summary>
public sealed class ModTenGateValidationReport
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; } = true;

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("modId")]
    public string ModId { get; set; } = string.Empty;

    [JsonPropertyName("validatedAtUtc")]
    public DateTimeOffset ValidatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("totalDurationMs")]
    public long TotalDurationMs { get; set; }

    [JsonPropertyName("errorCount")]
    public int ErrorCount { get; set; }

    [JsonPropertyName("warningCount")]
    public int WarningCount { get; set; }

    [JsonPropertyName("summaryZh")]
    public string SummaryZh { get; set; } = string.Empty;

    [JsonPropertyName("gates")]
    public List<ModGateResult> Gates { get; set; } = new();

    [JsonPropertyName("combatStressReport")]
    public ModCombatStressReport? CombatStressReport { get; set; }
}

/// <summary>
/// 一次全量 Mod 扫描、校验与加载的详细报告。
/// </summary>
public sealed class ModLoadReport
{
    public DateTimeOffset LoadedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public string ModsRootDirectory { get; init; } = string.Empty;
    public List<string> LoadedModIdsInOrder { get; } = new();
    public List<string> RejectedModIds { get; } = new();
    public List<ModValidationIssue> Issues { get; } = new();
    public int TotalCustomCards { get; set; }
    public int TotalCardPatches { get; set; }
    public int TotalCustomEvents { get; set; }
    public int TotalCustomMonsters { get; set; }
    public int TotalCustomModes { get; set; }
    public int TotalCustomMechanics { get; set; }
    public int TotalAssets { get; set; }
    public string ModSetHash { get; set; } = string.Empty;
    public bool ForcesGhostPoolIsolation { get; set; }

    public bool HasErrors => Issues.Any(i => i.Severity == ModValidationSeverity.Error);
    public bool Succeeded => !HasErrors;
}

/// <summary>
/// 供服务端 /api/mods/manifest 序列化下发给 BazaarLauncher 与 BazaarHub 的标准 Mod 同步清单 DTO。
/// </summary>
public sealed class ModManifestDto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("manifestHash")]
    public string ManifestHash { get; set; } = string.Empty;

    [JsonPropertyName("generatedAtUtc")]
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("forcesGhostPoolIsolation")]
    public bool ForcesGhostPoolIsolation { get; set; }

    [JsonPropertyName("localizationHash")]
    public string LocalizationHash { get; set; } = string.Empty;

    [JsonPropertyName("visualCatalogHash")]
    public string VisualCatalogHash { get; set; } = string.Empty;

    [JsonPropertyName("mods")]
    public List<ModEntryDto> Mods { get; set; } = new();

    [JsonPropertyName("assets")]
    public List<ModAssetDto> Assets { get; set; } = new();
}

/// <summary>单个 Mod 的客户端同步摘要条目。</summary>
public sealed class ModEntryDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("scope")]
    public string Scope { get; set; } = string.Empty;

    [JsonPropertyName("packageHash")]
    public string PackageHash { get; set; } = string.Empty;

    [JsonPropertyName("customCardCount")]
    public int CustomCardCount { get; set; }

    [JsonPropertyName("customModeCount")]
    public int CustomModeCount { get; set; }

    [JsonPropertyName("customMechanicCount")]
    public int CustomMechanicCount { get; set; }

    [JsonPropertyName("assetCount")]
    public int AssetCount { get; set; }
}

/// <summary>单个客户端资产的 SHA-256 增量寻址条目。</summary>
public sealed class ModAssetDto
{
    [JsonPropertyName("modId")]
    public string ModId { get; set; } = string.Empty;

    [JsonPropertyName("logicalPath")]
    public string LogicalPath { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("contentType")]
    public string ContentType { get; set; } = "image/png";
}

/// <summary>
/// P1-16（RC-MOD-ENCHANT-ELIGIBILITY）：自定义 Mod 物品通用标准附魔兼容集自动合成器。
/// 当 Mod 作者未在自定义物品中手写全部标准附魔且未显式禁用自动合成时，
/// 依据物品自身基础属性与标签（武器/伤害、护盾、灼烧、剧毒、回复、再生、冷却、暴击、尺寸等）
/// 自动补全 13 种官方标准附魔兼容定义，使其开箱即兼容全部原版定向/随机附魔祭坛。
/// </summary>
public static class ModDefaultEnchantmentSynthesizer
{
    private static readonly JsonSerializerOptions CompactRuleJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>官方 13 种标准附魔名称列表（与 EEnchantmentType 与官方祭坛全量对齐）。</summary>
    public static readonly IReadOnlyList<string> StandardEnchantmentNames =
    [
        "Obsidian", "Shielded", "Fiery", "Toxic", "Restorative", "Mossy",
        "Deadly", "Heavy", "Icy", "Turbo", "Golden", "Radiant", "Shiny"
    ];

    /// <summary>
    /// 依据自定义卡牌定义与已展开的品阶表构造最终有效附魔字典：
    /// 1) 非 Item（Skill/Encounter/Step 等）不自动合成，原样透传；
    /// 2) 优先完整保留作者在 <see cref="CustomCardDefinition.Enchantments"/> 中手写的定义；
    /// 3) <see cref="CustomCardDefinition.DisabledEnchantments"/> 指定的附魔会被严格排除；
    /// 4) 若 <see cref="CustomCardDefinition.DisableAutoEnchantments"/> 为 false，则按属性与标签补全缺失的标准附魔。
    /// </summary>
    public static Dictionary<string, EnchantmentData>? BuildEffectiveEnchantments(
        CustomCardDefinition card,
        Dictionary<string, TierData>? resolvedTiers)
    {
        ArgumentNullException.ThrowIfNull(card);

        if (!string.Equals(card.Type, "Item", StringComparison.OrdinalIgnoreCase))
        {
            return card.Enchantments != null
                ? new Dictionary<string, EnchantmentData>(card.Enchantments, StringComparer.OrdinalIgnoreCase)
                : null;
        }

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (card.DisabledEnchantments is { Count: > 0 })
        {
            for (int i = 0; i < card.DisabledEnchantments.Count; i++)
            {
                string? raw = card.DisabledEnchantments[i];
                if (!string.IsNullOrWhiteSpace(raw))
                    excluded.Add(raw.Trim());
            }
        }

        var result = new Dictionary<string, EnchantmentData>(StringComparer.OrdinalIgnoreCase);
        if (card.Enchantments != null)
        {
            foreach (var (k, v) in card.Enchantments)
            {
                if (string.IsNullOrWhiteSpace(k) || v == null) continue;
                string key = k.Trim();
                if (excluded.Contains(key)) continue;
                result[key] = v;
            }
        }

        if (card.DisableAutoEnchantments)
            return result.Count > 0 ? result : null;

        // 汇总该物品跨顶层与全品阶的基础属性特征
        var maxAttrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        static void MergeMaxAttrs(Dictionary<string, double> dst, Dictionary<string, double>? src)
        {
            if (src == null) return;
            foreach (var (k, v) in src)
            {
                if (string.IsNullOrWhiteSpace(k) || !double.IsFinite(v)) continue;
                if (!dst.TryGetValue(k, out double prev) || v > prev)
                    dst[k] = v;
            }
        }

        MergeMaxAttrs(maxAttrs, card.Attributes);
        var tierSource = resolvedTiers ?? card.Tiers;
        if (tierSource != null)
        {
            foreach (var td in tierSource.Values)
                MergeMaxAttrs(maxAttrs, td?.Attributes);
        }

        bool HasAttrPos(string name) => maxAttrs.TryGetValue(name, out double v) && v > 0;
        bool HasTag(string tag) => card.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
        bool HasHiddenTag(string tag) => card.HiddenTags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));
        bool HasActionType(string actionType) => card.Abilities.Values.Any(ab =>
            ab?.Action != null && ContainsActionType(ab.Action, actionType));

        bool hasFiredTrigger = card.Abilities.Values.Any(ab =>
            ab?.Trigger != null && string.Equals(ab.Trigger.Type, "TTriggerOnCardFired", StringComparison.Ordinal));
        bool hasCooldown = HasAttrPos("CooldownMax");
        bool isActiveItem = hasCooldown || hasFiredTrigger;

        bool hasDamage = HasAttrPos("DamageAmount") || HasTag("Weapon") || HasHiddenTag("Damage") || HasActionType("TActionPlayerDamage");
        bool hasShield = HasAttrPos("ShieldApplyAmount") || HasHiddenTag("Shield") || HasActionType("TActionPlayerShieldApply");
        bool hasBurn = HasAttrPos("BurnApplyAmount") || HasHiddenTag("Burn") || HasActionType("TActionPlayerBurnApply");
        bool hasPoison = HasAttrPos("PoisonApplyAmount") || HasHiddenTag("Poison") || HasActionType("TActionPlayerPoisonApply");
        bool hasHeal = HasAttrPos("HealAmount") || HasHiddenTag("Heal") || HasActionType("TActionPlayerHeal");
        bool hasRegen = HasAttrPos("RegenApplyAmount") || HasHiddenTag("Regen") || HasActionType("TActionPlayerRegenApply");
        bool hasCrit = maxAttrs.ContainsKey("CritChance") || HasHiddenTag("Crit");
        bool canCrit = hasDamage || hasShield || hasBurn || hasPoison || hasHeal || hasRegen || hasCrit;

        // 选取主输出参照属性用于跨系转换（高量级：Damage/Shield/Heal；低量级：Burn/Poison/Regen）
        string? primaryAttr = null;
        bool primaryIsHighMagnitude = true;
        string primaryLabelZh = "主效果";
        if (HasAttrPos("DamageAmount")) { primaryAttr = "DamageAmount"; primaryIsHighMagnitude = true; primaryLabelZh = "伤害"; }
        else if (HasAttrPos("ShieldApplyAmount")) { primaryAttr = "ShieldApplyAmount"; primaryIsHighMagnitude = true; primaryLabelZh = "护盾"; }
        else if (HasAttrPos("HealAmount")) { primaryAttr = "HealAmount"; primaryIsHighMagnitude = true; primaryLabelZh = "治疗"; }
        else if (HasAttrPos("BurnApplyAmount")) { primaryAttr = "BurnApplyAmount"; primaryIsHighMagnitude = false; primaryLabelZh = "灼烧"; }
        else if (HasAttrPos("PoisonApplyAmount")) { primaryAttr = "PoisonApplyAmount"; primaryIsHighMagnitude = false; primaryLabelZh = "剧毒"; }
        else if (HasAttrPos("RegenApplyAmount")) { primaryAttr = "RegenApplyAmount"; primaryIsHighMagnitude = false; primaryLabelZh = "再生"; }

        // 按物品尺寸计算减速/加速/冻结时长（与官方 Small/Medium/Large 附魔尺度对齐）
        var sizeNorm = (card.Size ?? "Medium").Trim();
        double slowHasteMs = sizeNorm.Equals("Small", StringComparison.OrdinalIgnoreCase)
            ? 1000.0
            : (sizeNorm.Equals("Large", StringComparison.OrdinalIgnoreCase) ? 3000.0 : 2000.0);
        double freezeMs = sizeNorm.Equals("Small", StringComparison.OrdinalIgnoreCase)
            ? 500.0
            : (sizeNorm.Equals("Large", StringComparison.OrdinalIgnoreCase) ? 1500.0 : 1000.0);

        void TryAdd(string name, Func<EnchantmentData> factory)
        {
            if (excluded.Contains(name) || result.ContainsKey(name))
                return;
            result[name] = factory();
        }

        // 1. Obsidian（黑曜石）：已有伤害则伤害翻倍，否则主动开火附带伤害
        if (hasDamage)
            TryAdd("Obsidian", () => BuildMultiplySelfAuraEnchant("DamageAmount", 2.0, ["DamageReference"], "此物品的伤害翻倍"));
        else if (isActiveItem)
            TryAdd("Obsidian", () => BuildActiveConversionEnchant(
                "DamageAmount", "TActionPlayerDamage", "Opponent", null, ["Damage"],
                primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: true, fallbackFlat: 10.0,
                primaryLabelZh, "伤害"));

        // 2. Shielded（护盾）：已有护盾则护盾翻倍，否则主动开火附带护盾
        if (hasShield)
            TryAdd("Shielded", () => BuildMultiplySelfAuraEnchant("ShieldApplyAmount", 2.0, ["ShieldReference"], "此物品的护盾翻倍"));
        else if (isActiveItem)
            TryAdd("Shielded", () => BuildActiveConversionEnchant(
                "ShieldApplyAmount", "TActionPlayerShieldApply", "Self", null, ["Shield"],
                primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: true, fallbackFlat: 10.0,
                primaryLabelZh, "护盾"));

        // 3. Fiery（炽焰）：已有灼烧则灼烧翻倍，否则主动开火施加灼烧
        if (hasBurn)
            TryAdd("Fiery", () => BuildMultiplySelfAuraEnchant("BurnApplyAmount", 2.0, ["BurnReference"], "此物品的灼烧翻倍"));
        else if (isActiveItem)
            TryAdd("Fiery", () => BuildActiveConversionEnchant(
                "BurnApplyAmount", "TActionPlayerBurnApply", "Opponent", null, ["Burn"],
                primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: false, fallbackFlat: 2.0,
                primaryLabelZh, "灼烧"));

        // 4. Toxic（剧毒）：已有剧毒则剧毒翻倍，否则主动开火施加剧毒
        if (hasPoison)
            TryAdd("Toxic", () => BuildMultiplySelfAuraEnchant("PoisonApplyAmount", 2.0, ["PoisonReference"], "此物品的剧毒翻倍"));
        else if (isActiveItem)
            TryAdd("Toxic", () => BuildActiveConversionEnchant(
                "PoisonApplyAmount", "TActionPlayerPoisonApply", "Opponent", null, ["Poison"],
                primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: false, fallbackFlat: 2.0,
                primaryLabelZh, "剧毒"));

        // 5. Restorative（回复）：已有治疗则治疗翻倍，否则主动开火附带治疗
        if (hasHeal)
            TryAdd("Restorative", () => BuildMultiplySelfAuraEnchant("HealAmount", 2.0, ["HealReference"], "此物品的治疗翻倍"));
        else if (isActiveItem)
            TryAdd("Restorative", () => BuildActiveConversionEnchant(
                "HealAmount", "TActionPlayerHeal", "Self", null, ["Heal"],
                primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: true, fallbackFlat: 10.0,
                primaryLabelZh, "治疗"));

        // 6. Mossy（苔藓/再生）：已有再生则再生翻倍，否则主动开火获得再生（UntilEndOfCombat）
        if (hasRegen)
            TryAdd("Mossy", () => BuildMultiplySelfAuraEnchant("RegenApplyAmount", 2.0, ["RegenReference"], "此物品的再生翻倍"));
        else if (isActiveItem)
            TryAdd("Mossy", () => BuildActiveConversionEnchant(
                "RegenApplyAmount", "TActionPlayerRegenApply", "Self",
                new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" },
                ["Regen"], primaryAttr, primaryIsHighMagnitude, targetIsHighMagnitude: false, fallbackFlat: 2.0,
                primaryLabelZh, "再生"));

        // 7. Deadly（致命）：可暴击物品 +50% 暴击率
        if (canCrit)
            TryAdd("Deadly", () => BuildAddSelfAuraEnchant("CritChance", 50.0, ["Crit"], "此物品获得 +50% 暴击率"));

        // 8. Heavy（沉重）：主动开火减速 1 件敌方有冷却物品
        if (isActiveItem)
            TryAdd("Heavy", () => BuildStatusControlEnchant(
                "TActionCardSlow", "SlowTargets", "SlowAmount", slowHasteMs,
                "OpponentHand", excludeSelf: false, ["Slow"],
                $"使 1 件敌方物品减速 {slowHasteMs / 1000.0:0.#} 秒"));

        // 9. Icy（冰霜）：主动开火冻结 1 件敌方有冷却物品
        if (isActiveItem)
            TryAdd("Icy", () => BuildStatusControlEnchant(
                "TActionCardFreeze", "FreezeTargets", "FreezeAmount", freezeMs,
                "OpponentHand", excludeSelf: false, ["Freeze"],
                $"冻结 1 件敌方物品 {freezeMs / 1000.0:0.#} 秒"));

        // 10. Turbo（涡轮）：主动开火加速 1 件友方其他有冷却物品
        if (isActiveItem)
            TryAdd("Turbo", () => BuildStatusControlEnchant(
                "TActionCardHaste", "HasteTargets", "HasteAmount", slowHasteMs,
                "SelfHand", excludeSelf: true, ["Haste"],
                $"使 1 件其他友方物品加速 {slowHasteMs / 1000.0:0.#} 秒"));

        // 11. Golden（黄金）：全物品通用双倍出售价值
        TryAdd("Golden", () => BuildMultiplySelfAuraEnchant("SellPrice", 2.0, ["EconomyReference"], "此物品的价值翻倍"));

        // 12. Radiant（辉光）：全物品通用免疫冻结、减速与摧毁
        TryAdd("Radiant", () => new EnchantmentData
        {
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["PercentSlowReduction"] = 100.0,
                ["PercentFreezeReduction"] = 100.0,
                ["DestroyImmunity"] = 1.0
            },
            Localization = BuildSingleTooltipLoc("Passive", "免疫冻结、减速与摧毁"),
            HasAbilities = false,
            HasAuras = false
        });

        // 13. Shiny（闪亮）：主动开火物品获得 +1 多重施放
        if (isActiveItem)
            TryAdd("Shiny", () => BuildAddSelfAuraEnchant("Multicast", 1.0, [], "此物品获得 +1 多重施放"));

        return result.Count > 0 ? result : null;
    }

    private static bool ContainsActionType(RuleNode node, string actionType, int depth = 0)
    {
        if (depth > 8) return false;
        if (string.Equals(node.Type, actionType, StringComparison.OrdinalIgnoreCase))
            return true;
        if (node.Actions is { Count: > 0 })
        {
            for (int i = 0; i < node.Actions.Count; i++)
                if (ContainsActionType(node.Actions[i], actionType, depth + 1))
                    return true;
        }
        return false;
    }

    private static RuleNode FixedVal(double v) => new()
    {
        Type = "TFixedValue",
        RawValueNode = JsonSerializer.SerializeToElement(v)
    };

    private static JsonElement ToElement(RuleNode node)
        => JsonSerializer.SerializeToElement(node, CompactRuleJsonOptions);

    private static LocalizationBlock BuildSingleTooltipLoc(string tooltipType, string textZh) => new()
    {
        Tooltips =
        [
            new TooltipEntry
            {
                TooltipType = tooltipType,
                Content = new LocalizedText
                {
                    Key = OverlayLocalizationStore.ComputeOfficialMd5Hash(textZh),
                    Text = textZh
                }
            }
        ]
    };

    private static EnchantmentData BuildMultiplySelfAuraEnchant(
        string attr,
        double multiplier,
        List<string> hiddenTags,
        string tooltipZh)
    {
        return new EnchantmentData
        {
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["e1"] = new AuraDefinition
                {
                    Id = "e1",
                    ActiveIn = "HandAndStash",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = attr,
                        Operation = "Multiply",
                        RawValueNode = ToElement(FixedVal(multiplier)),
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    }
                }
            },
            HiddenTags = hiddenTags,
            Localization = BuildSingleTooltipLoc("Passive", tooltipZh),
            HasAbilities = false,
            HasAuras = true
        };
    }

    private static EnchantmentData BuildAddSelfAuraEnchant(
        string attr,
        double delta,
        List<string> hiddenTags,
        string tooltipZh)
    {
        return new EnchantmentData
        {
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["e1"] = new AuraDefinition
                {
                    Id = "e1",
                    ActiveIn = "HandAndStash",
                    WorksIn = "Anywhere",
                    Action = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = attr,
                        Operation = "Add",
                        RawValueNode = ToElement(FixedVal(delta)),
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    }
                }
            },
            HiddenTags = hiddenTags,
            Localization = BuildSingleTooltipLoc("Passive", tooltipZh),
            HasAbilities = false,
            HasAuras = true
        };
    }

    private static EnchantmentData BuildActiveConversionEnchant(
        string targetAttr,
        string actionType,
        string targetPlayerMode,
        RuleNode? duration,
        List<string> hiddenTags,
        string? primaryAttr,
        bool primaryIsHighMagnitude,
        bool targetIsHighMagnitude,
        double fallbackFlat,
        string primaryLabelZh,
        string targetLabelZh)
    {
        var ench = new EnchantmentData
        {
            // 对齐官方附魔契约与 P1-05 非光环存在性守卫：必须先声明基础附魔属性键，确保 Aura e2 合法写入且不污染原卡
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [targetAttr] = primaryAttr != null ? 0.0 : fallbackFlat
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["e1"] = new AbilityDefinition
                {
                    Id = "e1",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = actionType,
                        Duration = duration,
                        Target = new RuleNode
                        {
                            Type = "TTargetPlayerRelative",
                            TargetMode = targetPlayerMode
                        }
                    }
                }
            },
            HiddenTags = hiddenTags,
            HasAbilities = true,
            HasAuras = false
        };

        string tooltipZh;
        if (!string.IsNullOrEmpty(primaryAttr))
        {
            double scale = (primaryIsHighMagnitude, targetIsHighMagnitude) switch
            {
                (true, true) => 1.0,
                (false, false) => 1.0,
                (true, false) => 0.1,
                (false, true) => 10.0
            };

            var refNode = new RuleNode
            {
                Type = "TReferenceValueCardAttribute",
                AttributeType = primaryAttr,
                Target = new RuleNode { Type = "TTargetCardSelf" },
                Modifier = Math.Abs(scale - 1.0) > 1e-9
                    ? new ValueModifierNode
                    {
                        ModifyMode = "Multiply",
                        ShouldRound = true,
                        Value = FixedVal(scale)
                    }
                    : null
            };

            ench.Auras["e2"] = new AuraDefinition
            {
                Id = "e2",
                ActiveIn = "HandAndStash",
                WorksIn = "Anywhere",
                Action = new RuleNode
                {
                    Type = "TAuraActionCardModifyAttribute",
                    AttributeType = targetAttr,
                    Operation = "Add",
                    RawValueNode = ToElement(refNode),
                    Target = new RuleNode { Type = "TTargetCardSelf" }
                }
            };
            ench.HasAuras = true;

            tooltipZh = scale switch
            {
                < 0.5 => $"额外施加等同于此物品{primaryLabelZh} 10% 的{targetLabelZh}",
                > 1.5 => $"额外触发等同于此物品{primaryLabelZh} {scale:0} 倍的{targetLabelZh}",
                _ => $"额外触发等同于此物品{primaryLabelZh}的{targetLabelZh}"
            };
        }
        else
        {
            tooltipZh = $"开火时额外施加 {fallbackFlat:0} 点{targetLabelZh}";
        }

        ench.Localization = BuildSingleTooltipLoc("Active", tooltipZh);
        return ench;
    }

    private static EnchantmentData BuildStatusControlEnchant(
        string actionType,
        string targetsAttr,
        string amountAttr,
        double amountMs,
        string targetSection,
        bool excludeSelf,
        List<string> hiddenTags,
        string tooltipZh)
    {
        var cooldownCond = new RuleNode
        {
            Type = "TCardConditionalAttribute",
            Attribute = "CooldownMax",
            ComparisonOperator = "GreaterThan",
            RawComparisonValueElement = ToElement(FixedVal(0.0))
        };

        return new EnchantmentData
        {
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [targetsAttr] = 1.0,
                [amountAttr] = amountMs
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["e1"] = new AbilityDefinition
                {
                    Id = "e1",
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = new RuleNode
                    {
                        Type = actionType,
                        Target = new RuleNode
                        {
                            Type = "TTargetCardRandom",
                            TargetSection = targetSection,
                            ExcludeSelf = excludeSelf,
                            RawConditionsElement = ToElement(cooldownCond)
                        }
                    }
                }
            },
            HiddenTags = hiddenTags,
            Localization = BuildSingleTooltipLoc("Active", tooltipZh),
            HasAbilities = true,
            HasAuras = false
        };
    }
}
