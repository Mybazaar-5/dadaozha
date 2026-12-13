using System.Text.Json;
using System.Text.Json.Serialization;

namespace BazaarCore.Models;

/// <summary>
/// 对应 GameData.db 中 game_modes 表的全局模式参数。
/// </summary>
public sealed class GameModeData
{
    [JsonPropertyName("$type")]
    public string? TypeDiscriminator { get; set; }

    public string Id { get; set; } = string.Empty;
    public string InternalName { get; set; } = string.Empty;
    public string? Version { get; set; }

    public Dictionary<string, double> EncounterSpawnTierPercentages { get; set; } = new();
    public Dictionary<string, Dictionary<string, double>> ItemSkillSpawnTierPercantagesByDay { get; set; } = new();
    /// <summary>官方 game_modes 表保留字段（5.0.0 DB 中四阶均为 0.0，保留反序列化兼容性）。</summary>
    public Dictionary<string, double> RewardSpawnTierPercentages { get; set; } = new();

    public int VictoriesToWin { get; set; } = 10;
    public int NumCarpetSocketsUnlockPerLevel { get; set; } = 2;
    public int CombatSimEffectDelay { get; set; } = 250;
    public int CritPercentMultiplier { get; set; } = 200;
    public int NumberOfDays { get; set; } = 10;
    public int HoursInADay { get; set; } = 6;
    public int ExperiencePerLevel { get; set; } = 8;
    public int ExperiencePerHour { get; set; } = 1;
    /// <summary>自建服兼容扩展字段（官方 DB 无该键，默认 2 经验以匹配官方 Day 1 倒数第二小时升级节奏：2+3遭遇+3野怪=8，供测试与自定义规则覆写）。</summary>
    public int StartingExperience { get; set; } = 2;
    public int MaxLevel { get; set; } = 999;
    public int BurnDecrementByAsPercentage { get; set; } = 3;
    public List<string> ExclusionSet { get; set; } = new();

    public PrestigeSettings Prestige { get; set; } = new();
    public SandstormSettings Sandstorm { get; set; } = new();
    public FatesSettings Fates { get; set; } = new();
    public StandardPricesSettings StandardPrices { get; set; } = new();
}

public sealed class PrestigeSettings
{
    public int PrestigeInitial { get; set; } = 20;
    public int PrestigeMax { get; set; } = 20;
    public int PrestigeLossFromMonsters { get; set; } = 0;
}

public sealed class SandstormSettings
{
    public int BaseTickRate { get; set; } = 250;
    public int TickRateDecrement { get; set; } = 10;
    public int TickRateFloor { get; set; } = 150;
    public int BaseDamage { get; set; } = 1;
    public int AdditiveScalar { get; set; } = 2;
    public int CountdownStartTime { get; set; } = 20000;
    public int CountdownDuration { get; set; } = 10000;
}

public sealed class FatesSettings
{
    public string? TemplateId { get; set; }
    public int SpawnAtOrBelowPrestigeValue { get; set; } = 0;
    public int AfterFatesPrestigeValue { get; set; } = 1;
}

public sealed class StandardPricesSettings
{
    public Dictionary<string, Dictionary<string, int>> ItemBuyPrices { get; set; } = new();
    public Dictionary<string, Dictionary<string, int>> ItemSellPrices { get; set; } = new();
    public Dictionary<string, Dictionary<string, int>> SkillBuyPrices { get; set; } = new();
    public Dictionary<string, Dictionary<string, int>> SkillSellPrices { get; set; } = new();

    public int GetItemBuyPrice(CardSize size, CardTier tier)
    {
        if (ItemBuyPrices.TryGetValue(size.ToString(), out var tiers) && tiers.TryGetValue(tier.ToString(), out var price))
        {
            // 防御 dist/gamemodes.json 将 Small/Medium Legendary 错写为 64 的残缺数据，统一校准为 GameData.db 权威值 24/48
            if (tier == CardTier.Legendary && price == 64)
            {
                if (size == CardSize.Small) return 24;
                if (size == CardSize.Medium) return 48;
            }
            return price;
        }
        if (tier == CardTier.Legendary)
        {
            return size switch
            {
                CardSize.Small => 24,
                CardSize.Medium => 48,
                CardSize.Large => 64,
                _ => (int)size * 24
            };
        }
        return (int)size * (1 << (int)tier) * 2;
    }

    public int GetItemSellPrice(CardSize size, CardTier tier)
    {
        if (ItemSellPrices.TryGetValue(size.ToString(), out var tiers) && tiers.TryGetValue(tier.ToString(), out var price))
        {
            // 防御 dist/gamemodes.json 将 Small/Medium Legendary 错写为 32 的残缺数据，统一校准为 GameData.db 权威值 12/24
            if (tier == CardTier.Legendary && price == 32)
            {
                if (size == CardSize.Small) return 12;
                if (size == CardSize.Medium) return 24;
            }
            return price;
        }
        if (tier == CardTier.Legendary)
        {
            return size switch
            {
                CardSize.Small => 12,
                CardSize.Medium => 24,
                CardSize.Large => 32,
                _ => (int)size * 12
            };
        }
        return (int)size * (1 << (int)tier);
    }

    public int GetSkillBuyPrice(CardTier tier)
    {
        if (SkillBuyPrices.TryGetValue("Medium", out var tiers) && tiers.TryGetValue(tier.ToString(), out var price))
            return price;
        return tier == CardTier.Legendary ? 50 : 5 * (1 << (int)tier);
    }

    public int GetSkillSellPrice(CardTier tier)
    {
        if (SkillSellPrices.TryGetValue("Medium", out var tiers) && tiers.TryGetValue(tier.ToString(), out var price))
            return price;
        return tier switch
        {
            CardTier.Bronze => 2,
            CardTier.Silver => 5,
            CardTier.Gold => 10,
            CardTier.Diamond => 20,
            CardTier.Legendary => 25,
            _ => 2
        };
    }
}

/// <summary>
/// 对应 level_ups 表中的等级奖励配置。
/// </summary>
public sealed class LevelUpTemplate
{
    [JsonPropertyName("$type")]
    public string? TypeDiscriminator { get; set; }

    public int Level { get; set; }
    public int HealthIncrease { get; set; }
    public RuleNode? Rewards { get; set; }
    public RuleNode? TutorialRewards { get; set; }
    public string? Version { get; set; }
}

/// <summary>
/// 对应 monsters 表中的 PvE 野怪模板。
/// </summary>
public sealed class MonsterTemplate
{
    private static readonly JsonSerializerOptions LegacyFlatJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public string Id { get; set; } = string.Empty;
    public string? Version { get; set; }
    public string InternalName { get; set; } = string.Empty;
    public MonsterPlayerData Player { get; set; } = new();

    /// <summary>
    /// Layer 1 向后兼容捕获槽：承接 Mod 作者/AI 在顶层误写的扁平字段
    /// （Name / Health / HealthMax / Level / Board / Skills），由 <see cref="NormalizeLegacyFlatFields"/> 无损迁移至标准 <see cref="Player"/> 结构。
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? LegacyExtensionData { get; set; }

    /// <summary>
    /// Layer 1 防空白怪归一化：将顶层遗留扁平字段（Name、Health/HealthMax、Level、Board、Skills）
    /// 无损迁移到标准 <see cref="InternalName"/> 与 <see cref="Player"/>（不覆写已存在的规范字段），
    /// 并为缺少 SocketId 的手牌自动补齐不冲突的递增 Socket_0..Socket_N。幂等可重复调用。
    /// </summary>
    public bool NormalizeLegacyFlatFields()
    {
        bool mutated = false;

        Player ??= new MonsterPlayerData();
        Player.Attributes ??= new Dictionary<string, double>();
        Player.Hand ??= new MonsterHandData();
        Player.Hand.Items ??= new List<MonsterCardEntry>();
        Player.Skills ??= new List<MonsterCardEntry>();
        if (Player.Hand.UnlockedSlots <= 0)
            Player.Hand.UnlockedSlots = 1023;

        if (LegacyExtensionData is { Count: > 0 })
        {
            var consumedKeys = new List<string>();

            if (TryFindExtensionValue(LegacyExtensionData, "Name", out string nameKey, out var nameEl))
            {
                consumedKeys.Add(nameKey);
                if (string.IsNullOrWhiteSpace(InternalName) && nameEl.ValueKind == JsonValueKind.String)
                {
                    string? rawName = nameEl.GetString();
                    if (!string.IsNullOrWhiteSpace(rawName))
                    {
                        InternalName = rawName.Trim();
                        mutated = true;
                    }
                }
            }

            if (TryFindExtensionDouble(LegacyExtensionData, "HealthMax", out string hpMaxKey, out double legacyHpMax)
                || TryFindExtensionDouble(LegacyExtensionData, "Health", out hpMaxKey, out legacyHpMax))
            {
                consumedKeys.Add(hpMaxKey);
                if (TryFindExtensionValue(LegacyExtensionData, "Health", out string altHpKey, out _))
                    consumedKeys.Add(altHpKey);
                if (TryFindExtensionValue(LegacyExtensionData, "HealthMax", out string altHpMaxKey, out _))
                    consumedKeys.Add(altHpMaxKey);

                if (double.IsFinite(legacyHpMax) && legacyHpMax > 0)
                {
                    if (!TryGetPositiveAttribute(Player.Attributes, "HealthMax"))
                    {
                        Player.Attributes["HealthMax"] = legacyHpMax;
                        mutated = true;
                    }
                    if (!TryGetPositiveAttribute(Player.Attributes, "Health"))
                    {
                        Player.Attributes["Health"] = legacyHpMax;
                        mutated = true;
                    }
                }
            }

            if (TryFindExtensionDouble(LegacyExtensionData, "Level", out string lvlKey, out double legacyLvl))
            {
                consumedKeys.Add(lvlKey);
                if (double.IsFinite(legacyLvl) && legacyLvl > 0 && !TryGetPositiveAttribute(Player.Attributes, "Level"))
                {
                    Player.Attributes["Level"] = Math.Round(legacyLvl);
                    mutated = true;
                }
            }

            if (TryFindExtensionValue(LegacyExtensionData, "Board", out string boardKey, out var boardEl))
            {
                consumedKeys.Add(boardKey);
                if (Player.Hand.Items.Count == 0 && boardEl.ValueKind == JsonValueKind.Array)
                {
                    var items = DeserializeLegacyCardEntries(boardEl);
                    if (items.Count > 0)
                    {
                        Player.Hand.Items.AddRange(items);
                        mutated = true;
                    }
                }
            }

            if (TryFindExtensionValue(LegacyExtensionData, "Skills", out string skillsKey, out var skillsEl))
            {
                consumedKeys.Add(skillsKey);
                if (Player.Skills.Count == 0 && skillsEl.ValueKind == JsonValueKind.Array)
                {
                    var skills = DeserializeLegacyCardEntries(skillsEl);
                    if (skills.Count > 0)
                    {
                        Player.Skills.AddRange(skills);
                        mutated = true;
                    }
                }
            }

            for (int i = 0; i < consumedKeys.Count; i++)
                LegacyExtensionData.Remove(consumedKeys[i]);
            if (LegacyExtensionData.Count == 0)
                LegacyExtensionData = null;
        }

        // 统一补齐缺省 SocketId（递增 Socket_0..Socket_N，跳过已被显式声明占用的编号）
        if (Player.Hand.Items.Count > 0)
        {
            var usedSocketIndices = new HashSet<int>();
            for (int i = 0; i < Player.Hand.Items.Count; i++)
            {
                var item = Player.Hand.Items[i];
                if (item == null || string.IsNullOrWhiteSpace(item.SocketId)) continue;
                if (TryParseSocketIndex(item.SocketId, out int idx))
                    usedSocketIndices.Add(idx);
            }

            int nextSocket = 0;
            for (int i = 0; i < Player.Hand.Items.Count; i++)
            {
                var item = Player.Hand.Items[i];
                if (item == null) continue;
                if (string.IsNullOrWhiteSpace(item.Tier))
                    item.Tier = "Bronze";
                if (string.IsNullOrWhiteSpace(item.SocketId))
                {
                    while (usedSocketIndices.Contains(nextSocket))
                        nextSocket++;
                    item.SocketId = $"Socket_{nextSocket}";
                    usedSocketIndices.Add(nextSocket);
                    nextSocket++;
                    mutated = true;
                }
            }
        }

        return mutated;
    }

    private static bool TryFindExtensionValue(
        Dictionary<string, JsonElement> ext,
        string targetKey,
        out string matchedKey,
        out JsonElement value)
    {
        foreach (var kv in ext)
        {
            if (string.Equals(kv.Key, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                matchedKey = kv.Key;
                value = kv.Value;
                return true;
            }
        }
        matchedKey = string.Empty;
        value = default;
        return false;
    }

    private static bool TryFindExtensionDouble(
        Dictionary<string, JsonElement> ext,
        string targetKey,
        out string matchedKey,
        out double number)
    {
        if (TryFindExtensionValue(ext, targetKey, out matchedKey, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out number))
                return true;
            if (el.ValueKind == JsonValueKind.String
                && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number))
                return true;
        }
        number = 0;
        return false;
    }

    private static bool TryGetPositiveAttribute(Dictionary<string, double> attrs, string key)
    {
        foreach (var kv in attrs)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && double.IsFinite(kv.Value) && kv.Value > 0)
                return true;
        }
        return false;
    }

    private static List<MonsterCardEntry> DeserializeLegacyCardEntries(JsonElement arrayEl)
    {
        var result = new List<MonsterCardEntry>();
        foreach (var elem in arrayEl.EnumerateArray())
        {
            if (elem.ValueKind == JsonValueKind.String)
            {
                string? tid = elem.GetString();
                if (!string.IsNullOrWhiteSpace(tid))
                    result.Add(new MonsterCardEntry { TemplateId = tid.Trim(), Tier = "Bronze" });
                continue;
            }
            if (elem.ValueKind != JsonValueKind.Object) continue;
            try
            {
                var entry = elem.Deserialize<MonsterCardEntry>(LegacyFlatJsonOptions);
                if (entry != null && !string.IsNullOrWhiteSpace(entry.TemplateId))
                {
                    entry.TemplateId = entry.TemplateId.Trim();
                    if (string.IsNullOrWhiteSpace(entry.Tier))
                        entry.Tier = "Bronze";
                    result.Add(entry);
                }
            }
            catch
            {
                // 单条非法元素忽略，交由后续校验器报错
            }
        }
        return result;
    }

    private static bool TryParseSocketIndex(string socketId, out int idx)
    {
        var parts = socketId.Trim().Split('_');
        if (parts.Length >= 2 && int.TryParse(parts[^1], out idx) && idx >= 0)
            return true;
        if (int.TryParse(socketId.Trim(), out idx) && idx >= 0)
            return true;
        idx = -1;
        return false;
    }
}

public sealed class MonsterPlayerData
{
    public Dictionary<string, double> Attributes { get; set; } = new();
    public MonsterHandData Hand { get; set; } = new();
    public MonsterHandData? Stash { get; set; }
    public List<MonsterCardEntry> Skills { get; set; } = new();
    /// <summary>官方 GameData.db monsters 表使用的嵌套结构 Player.Socket.Effects。</summary>
    public MonsterSocketInventoryData? Socket { get; set; }
    /// <summary>兼容旧版扁平字段 SocketEffects（若同时存在则与 Socket.Effects 去重合并）。</summary>
    public List<MonsterCardEntry> SocketEffects { get; set; } = new();

    /// <summary>获取野怪生效的全部插槽效果（优先读取官方 Socket.Effects，并兼容合并遗留扁平 SocketEffects）。</summary>
    public IReadOnlyList<MonsterCardEntry> GetEffectiveSocketEffects()
    {
        var nested = Socket?.Effects;
        if (nested is { Count: > 0 })
        {
            if (SocketEffects.Count == 0)
                return nested;

            var merged = new List<MonsterCardEntry>(nested.Count + SocketEffects.Count);
            merged.AddRange(nested);
            for (int i = 0; i < SocketEffects.Count; i++)
            {
                var legacy = SocketEffects[i];
                bool duplicate = false;
                for (int j = 0; j < merged.Count; j++)
                {
                    if (string.Equals(merged[j].SocketId, legacy.SocketId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(merged[j].TemplateId, legacy.TemplateId, StringComparison.OrdinalIgnoreCase))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate) merged.Add(legacy);
            }
            return merged;
        }
        return SocketEffects;
    }
}

/// <summary>对应官方 TPlayerSocketInventory（monsters 表中 Player.Socket 节点）。</summary>
public sealed class MonsterSocketInventoryData
{
    public List<MonsterCardEntry> Effects { get; set; } = new();
}

public sealed class MonsterHandData
{
    public int UnlockedSlots { get; set; } = 1023;
    public List<MonsterCardEntry> Items { get; set; } = new();
}

public sealed class MonsterCardEntry
{
    [JsonPropertyName("$type")]
    public string? TypeDiscriminator { get; set; }

    public string TemplateId { get; set; } = string.Empty;
    public string? TemplateVersion { get; set; }
    public string? InstanceId { get; set; }
    public string? SocketId { get; set; }
    public string Tier { get; set; } = "Bronze";
    public string? EnchantmentType { get; set; }
    public Dictionary<string, double>? Attributes { get; set; }
}
