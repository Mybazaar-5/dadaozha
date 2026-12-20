using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Models;
using Microsoft.Data.Sqlite;

namespace BazaarCore.Data;

/// <summary>
/// 从本地热更新 GameData.db 或 GameData.db.zip 只读加载全量卡牌、怪物、升级、模式、提示词典及官方中文词库数据。
/// </summary>
public sealed class GameDatabaseLoader
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    /// <summary>
    /// 加载并返回只读全量数据仓库；若数据源为 .db 则直接只读打开，若为 .zip 则解压至系统临时缓存目录复用，绝不拷贝进项目目录。
    /// 默认采用单遍 UTF-8 ReadOnlySpan&lt;byte&gt; 流式反序列化（零 DOM、零双遍 JSON 解析），同步登记全部规则节点与模板 $type。
    /// </summary>
    public static GameDataRepository Load(string? customDataPath = null, string? customTranslationPath = null)
        => Load(customDataPath, customTranslationPath, auditJsonTypes: false);

    /// <summary>
    /// 加载并返回只读全量数据仓库；当 <paramref name="auditJsonTypes"/> 为 true 时启用严格原始 JSON 诊断模式，
    /// 通过零 DOM <see cref="Utf8JsonReader"/> 全量扫描原始 JSON 中每一个 <c>$type</c> 属性以兼容离线审计工具。
    /// </summary>
    public static GameDataRepository Load(
        string? customDataPath,
        string? customTranslationPath,
        bool auditJsonTypes)
    {
        var sourcePath = SteamPathResolver.ResolveGameDataSourcePath(customDataPath)
            ?? throw new FileNotFoundException(
                "未能在本地热更新缓存、dist 目录或 Steam 目录找到《The Bazaar》的 GameData.db / GameData.db.zip，请在设置中手动指定路径。");

        var dbPath = sourcePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? ExtractToTempCacheIfNeeded(sourcePath)
            : sourcePath;

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();

        var cards = new Dictionary<string, CardTemplate>(3600, StringComparer.OrdinalIgnoreCase);
        var monsters = new Dictionary<string, MonsterTemplate>(200, StringComparer.OrdinalIgnoreCase);
        var levelUps = new Dictionary<int, LevelUpTemplate>(32);
        var gameModes = new List<GameModeData>(4);
        var tooltips = new Dictionary<string, string>(160, StringComparer.OrdinalIgnoreCase);
        var tooltipSymbols = new Dictionary<string, TooltipSymbolTemplate>(160, StringComparer.OrdinalIgnoreCase);
        var challenges = new Dictionary<string, ChallengeTemplate>(96, StringComparer.OrdinalIgnoreCase);
        var collectibles = new Dictionary<string, CollectibleTemplate>(1700, StringComparer.OrdinalIgnoreCase);
        var seasons = new Dictionary<int, SeasonTemplate>(32);
        var dayHours = new Dictionary<string, DayHourPoolEntry>(256, StringComparer.OrdinalIgnoreCase);
        var unknownTypes = new HashSet<string>(StringComparer.Ordinal);
        var observedTypes = new HashSet<string>(256, StringComparer.Ordinal);

        var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var tblCmd = conn.CreateCommand())
        {
            tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            using var tblReader = tblCmd.ExecuteReader();
            while (tblReader.Read())
            {
                existingTables.Add(tblReader.GetString(0));
            }
        }

        // 单遍加载会话：在流式反序列化 RuleNode 期间零分配去重字符串，并在非诊断模式下零额外开销收集全部 $type
        using (RuleNodeJsonConverter.BeginLoadSession(
            auditJsonTypes ? null : observedTypes,
            auditJsonTypes ? null : unknownTypes))
        {
            // 1. cards
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Data FROM cards";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    if (auditJsonTypes)
                        AuditJsonTypesUtf8(raw, observedTypes, unknownTypes);
                    var card = JsonSerializer.Deserialize<CardTemplate>(raw.AsSpan(), JsonOptions)
                        ?? throw new InvalidDataException($"反序列化卡牌失败: {id}");
                    if (string.IsNullOrEmpty(card.Id)) card.Id = id;
                    if (!auditJsonTypes)
                        RecordTypeDiscriminator(card.TypeDiscriminator, observedTypes, unknownTypes);
                    cards[card.Id] = card;
                }
            }

            // 2. monsters
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Data FROM monsters";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    if (auditJsonTypes)
                        AuditJsonTypesUtf8(raw, observedTypes, unknownTypes);
                    var monster = JsonSerializer.Deserialize<MonsterTemplate>(raw.AsSpan(), JsonOptions)
                        ?? throw new InvalidDataException($"反序列化怪物失败: {id}");
                    if (string.IsNullOrEmpty(monster.Id)) monster.Id = id;
                    if (!auditJsonTypes)
                        RecordMonsterTypeDiscriminators(monster, observedTypes, unknownTypes);
                    monsters[monster.Id] = monster;
                }
            }

            // 3. level_ups
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Data FROM level_ups";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt32(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    if (auditJsonTypes)
                        AuditJsonTypesUtf8(raw, observedTypes, unknownTypes);
                    var lu = JsonSerializer.Deserialize<LevelUpTemplate>(raw.AsSpan(), JsonOptions)
                        ?? throw new InvalidDataException($"反序列化等级奖励失败: {id}");
                    if (lu.Level == 0) lu.Level = id;
                    if (!auditJsonTypes)
                        RecordTypeDiscriminator(lu.TypeDiscriminator, observedTypes, unknownTypes);
                    levelUps[lu.Level] = lu;
                }
            }

            // 4. game_modes
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT Id, Data FROM game_modes";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var raw = reader.GetFieldValue<byte[]>(1);
                    if (auditJsonTypes)
                        AuditJsonTypesUtf8(raw, observedTypes, unknownTypes);
                    var gm = JsonSerializer.Deserialize<GameModeData>(raw.AsSpan(), JsonOptions);
                    if (gm != null)
                    {
                        if (!auditJsonTypes)
                            RecordTypeDiscriminator(gm.TypeDiscriminator, observedTypes, unknownTypes);
                        gameModes.Add(gm);
                    }
                }
            }

            // 5. tooltips（完整解析全部 136 条 TTooltipSymbol，并同步投影 62 条非空 Keyword 到 TooltipGlossary 兼容视图）
            if (existingTables.Contains("tooltips"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Data FROM tooltips LIMIT 1";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var raw = reader.GetFieldValue<byte[]>(0);
                    using var doc = JsonDocument.Parse(raw);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        var symbol = prop.Value.Deserialize<TooltipSymbolTemplate>(JsonOptions);
                        if (symbol == null) continue;
                        if (string.IsNullOrEmpty(symbol.Id))
                            symbol.Id = prop.Name;
                        if (string.IsNullOrEmpty(symbol.Tag))
                            symbol.Tag = prop.Name;

                        tooltipSymbols[prop.Name] = symbol;
                        if (!string.IsNullOrEmpty(symbol.Keyword))
                            tooltips[prop.Name] = symbol.Keyword;
                    }
                }
            }

            // 6. challenges（整表 80 条每日/每周挑战，单遍流式反序列化即完成 Trigger 规则树编译）
            if (existingTables.Contains("challenges"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Data FROM challenges";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    if (auditJsonTypes)
                        AuditJsonTypesUtf8(raw, observedTypes, unknownTypes);
                    var challenge = JsonSerializer.Deserialize<ChallengeTemplate>(raw.AsSpan(), JsonOptions)
                        ?? throw new InvalidDataException($"反序列化挑战失败: {id}");
                    if (string.IsNullOrEmpty(challenge.Id)) challenge.Id = id;
                    challenges[challenge.Id] = challenge;
                }
            }

            // 7. collectibles（整表 8 类数组共 1,644 条藏品，保留 Rarity / IsFoundInChests / InStore / SeasonId 等全部元数据）
            if (existingTables.Contains("collectibles"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Data FROM collectibles";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var categoryKey = reader.GetString(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    var items = JsonSerializer.Deserialize<List<CollectibleTemplate>>(raw.AsSpan(), JsonOptions);
                    if (items == null) continue;
                    for (int i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        if (item == null || string.IsNullOrWhiteSpace(item.Id)) continue;
                        item.CategoryKey = categoryKey;
                        collectibles[item.Id] = item;
                    }
                }
            }

            // 8. seasons（整表 21+ 个赛季；TSeason 为元进度静态表实体而非规则节点，不计入 UnknownRuleTypes）
            if (existingTables.Contains("seasons"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, Data FROM seasons ORDER BY Id";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt32(0);
                    var raw = reader.GetFieldValue<byte[]>(1);
                    var season = JsonSerializer.Deserialize<SeasonTemplate>(raw.AsSpan(), JsonOptions)
                        ?? throw new InvalidDataException($"反序列化赛季失败: {id}");
                    if (season.Id <= 0) season.Id = id;
                    seasons[season.Id] = season;
                }
            }

            // 8b. day_hours（S21+ 官方每小时遭遇卡池表；S20 旧库无此表时自动跳过）
            if (existingTables.Contains("day_hours"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id, SetId, Day, CardIds FROM day_hours";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var setId = reader.GetString(1);
                    var day = reader.GetInt32(2);
                    var rawCardIds = reader.GetString(3);
                    List<string>? parsedIds = null;
                    if (!string.IsNullOrWhiteSpace(rawCardIds))
                    {
                        parsedIds = JsonSerializer.Deserialize<List<string>>(rawCardIds, JsonOptions);
                    }
                    dayHours[id] = new DayHourPoolEntry(
                        id,
                        setId,
                        day,
                        (IReadOnlyList<string>?)parsedIds ?? Array.Empty<string>());
                }
            }
        }

        // 9. 单一权威信源：严格以 GameData.db 为准，不再回读过期 21.5 MB cards.json（消除 60MB 临时堆与旧卡污染）
        var officialLocalization = LocalizationLoader.Load(customTranslationPath);
        ILocalizationStore localization = officialLocalization;
        if (officialLocalization.HasOfficialBaseLoaded && !string.IsNullOrWhiteSpace(officialLocalization.SourcePath))
        {
            string? locDir = Path.GetDirectoryName(officialLocalization.SourcePath);
            string? siblingOverlay = locDir != null ? Path.Combine(locDir, "custom_zh_overlay.json") : null;
            if (!string.IsNullOrWhiteSpace(siblingOverlay) && File.Exists(siblingOverlay))
            {
                localization = new OverlayLocalizationStore(officialLocalization, siblingOverlay);
            }
        }
        var primaryMode = gameModes.FirstOrDefault() ?? new GameModeData();
        return new GameDataRepository(
            sourcePath,
            primaryMode,
            cards,
            monsters,
            levelUps,
            tooltips,
            observedTypes,
            unknownTypes,
            localization,
            sourcePath,
            challenges,
            collectibles,
            seasons,
            tooltipSymbols,
            dayHours);
    }

    private static void RecordTypeDiscriminator(string? typeName, HashSet<string> observed, HashSet<string> unknown)
    {
        if (string.IsNullOrEmpty(typeName)) return;
        if (observed.Add(typeName) && !RuleTypeRegistry.KnownTypes.Contains(typeName))
            unknown.Add(typeName);
    }

    private static void RecordMonsterTypeDiscriminators(MonsterTemplate monster, HashSet<string> observed, HashSet<string> unknown)
    {
        var p = monster.Player;
        if (p == null) return;
        RecordMonsterEntries(p.Hand?.Items, observed, unknown);
        RecordMonsterEntries(p.Stash?.Items, observed, unknown);
        RecordMonsterEntries(p.Skills, observed, unknown);
        RecordMonsterEntries(p.Socket?.Effects, observed, unknown);
        RecordMonsterEntries(p.SocketEffects, observed, unknown);
    }

    private static void RecordMonsterEntries(List<MonsterCardEntry>? entries, HashSet<string> observed, HashSet<string> unknown)
    {
        if (entries == null) return;
        for (int i = 0; i < entries.Count; i++)
            RecordTypeDiscriminator(entries[i].TypeDiscriminator, observed, unknown);
    }

    /// <summary>
    /// 供 Mod 叠加 / 手动合成卡牌模板在入库前统一完成所有 RuleNode 预编译、SelectionContextRules 缓存与稀疏表压缩。
    /// </summary>
    internal static void PrecompileCardTemplateRules(CardTemplate card)
    {
        if (card == null) return;
        foreach (var ab in card.Abilities.Values) PrecompileAbility(ab);
        foreach (var au in card.Auras.Values) PrecompileAura(au);
        if (card.Enchantments != null)
        {
            foreach (var ench in card.Enchantments.Values)
            {
                foreach (var ab in ench.Abilities.Values) PrecompileAbility(ab);
                foreach (var au in ench.Auras.Values) PrecompileAura(au);
            }
        }
        if (card.Quests != null)
        {
            for (int i = 0; i < card.Quests.Count; i++)
            {
                var q = card.Quests[i];
                PrecompileRuleList(q.Prerequisites);
                PrecompileRuleList(q.Repeatable?.Prerequisites);
                for (int j = 0; j < q.Entries.Count; j++)
                {
                    var entry = q.Entries[j];
                    PrecompileRuleList(entry.Prerequisites);
                    PrecompileRuleNode(entry.Trigger);
                    PrecompileRuleNode(entry.Update?.Value);
                    PrecompileRuleNode(entry.Update?.Duration);
                    if (entry.Reward?.Abilities != null)
                        foreach (var ab in entry.Reward.Abilities.Values) PrecompileAbility(ab);
                    if (entry.Reward?.Auras != null)
                        foreach (var au in entry.Reward.Auras.Values) PrecompileAura(au);
                    if (entry.CompletionEffects != null)
                        foreach (var eff in entry.CompletionEffects.Values) PrecompileAbility(eff);
                }
            }
        }
        if (card.Transform != null)
        {
            PrecompileRuleNode(card.Transform.SpawnContext);
            if (card.Transform.Abilities != null)
                foreach (var ab in card.Transform.Abilities.Values) PrecompileAbility(ab);
            if (card.Transform.Auras != null)
                foreach (var au in card.Transform.Auras.Values) PrecompileAura(au);
        }
        if (card.Localization?.Tooltips != null)
        {
            for (int i = 0; i < card.Localization.Tooltips.Count; i++)
            {
                var tt = card.Localization.Tooltips[i];
                PrecompileRuleNode(tt.TooltipCondition);
                PrecompileRuleList(tt.Prerequisites);
            }
        }
        PrecompileRuleNode(card.SelectionContext?.SpawnContext);
        PrecompileRuleNode(card.SelectionRequirements);
        PrecompileRuleNode(card.SelectionCriteria);
        PrecompileRuleNode(card.CombatantType);
        PrecompileRuleNode(card.RewardVictory?.SpawnContext);
        PrecompileRuleNode(card.RewardDefeat?.SpawnContext);
        PrecompileRuleNode(card.Behavior);
        if (card.NextEncounterOnSelection != null)
        {
            for (int i = 0; i < card.NextEncounterOnSelection.Count; i++)
                PrecompileRuleList(card.NextEncounterOnSelection[i].Prerequisites);
        }
    }

    private static void PrecompileAbility(AbilityDefinition? ab)
    {
        if (ab == null) return;
        PrecompileRuleNode(ab.Trigger);
        PrecompileRuleNode(ab.Action);
        PrecompileRuleList(ab.Prerequisites);
    }

    private static void PrecompileAura(AuraDefinition? au)
    {
        if (au == null) return;
        PrecompileRuleNode(au.Action);
        PrecompileRuleList(au.Prerequisites);
    }

    private static void PrecompileRuleList(List<RuleNode>? list)
    {
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
            PrecompileRuleNode(list[i]);
    }

    internal static void PrecompileRuleNode(RuleNode? node, int depth = 0)
    {
        if (node == null || depth > 24) return;

        node.FinalizePrecompile();

        PrecompileRuleNode(node.GetValueNode(JsonOptions), depth + 1);
        PrecompileRuleNode(node.GetComparisonValueNode(JsonOptions), depth + 1);
        PrecompileRuleNode(node.GetCurrentValueNode(JsonOptions), depth + 1);
        PrecompileRuleNode(node.GetPreviousValueNode(JsonOptions), depth + 1);
        PrecompileRuleNode(node.GetSingleCondition(JsonOptions), depth + 1);
        var condList = node.GetConditionList(JsonOptions);
        for (int i = 0; i < condList.Count; i++)
            PrecompileRuleNode(condList[i], depth + 1);
        PrecompileRuleNode(node.GetSingleConstraint(JsonOptions), depth + 1);
        var consList = node.GetConstraintList(JsonOptions);
        for (int i = 0; i < consList.Count; i++)
            PrecompileRuleNode(consList[i], depth + 1);
        _ = node.GetWeightedEnchantments();

        PrecompileRuleNode(node.ReferenceValue, depth + 1);
        PrecompileRuleNode(node.Target, depth + 1);
        PrecompileRuleNode(node.TargetPlayer, depth + 1);
        PrecompileRuleNode(node.TargetCount, depth + 1);
        PrecompileRuleNode(node.Source, depth + 1);
        PrecompileRuleNode(node.Subject, depth + 1);
        PrecompileRuleNode(node.SubjectOther, depth + 1);
        PrecompileRuleNode(node.Duration, depth + 1);
        PrecompileRuleNode(node.Cost, depth + 1);
        PrecompileRuleNode(node.Limit, depth + 1);
        PrecompileRuleNode(node.SpawnContext, depth + 1);
        PrecompileRuleNode(node.SelectionContextRules, depth + 1);
        PrecompileRuleNode(node.Modifier?.Value, depth + 1);

        PrecompileRuleList(node.CombinedSelectionRequirements);
        PrecompileRuleList(node.Actions);
        PrecompileRuleList(node.Triggers);
        PrecompileRuleList(node.Groups);
        PrecompileRuleList(node.Filters);
        PrecompileRuleList(node.Behaviors);
        PrecompileRuleList(node.Prerequisites);

        if (node.Abilities != null)
            foreach (var ab in node.Abilities.Values) PrecompileAbility(ab);
        if (node.Attributes != null)
            foreach (var attrNode in node.Attributes.Values) PrecompileRuleNode(attrNode, depth + 1);
    }

    private static string ExtractToTempCacheIfNeeded(string zipPath)
    {
        var fi = new FileInfo(zipPath);
        var cacheKey = $"{fi.Length}_{fi.LastWriteTimeUtc.Ticks}";
        var cacheDir = Path.Combine(Path.GetTempPath(), "BazaarCloneCache", cacheKey);
        Directory.CreateDirectory(cacheDir);
        var targetDbPath = Path.Combine(cacheDir, "GameData.db");

        if (File.Exists(targetDbPath) && new FileInfo(targetDbPath).Length > 0)
            return targetDbPath;

        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("GameData.db")
            ?? throw new InvalidDataException($"压缩包 {zipPath} 中不包含 GameData.db");

        var tmpPath = targetDbPath + ".tmp." + Guid.NewGuid().ToString("N");
        entry.ExtractToFile(tmpPath, overwrite: true);
        if (!File.Exists(targetDbPath))
            File.Move(tmpPath, targetDbPath, overwrite: true);
        else
            File.Delete(tmpPath);

        return targetDbPath;
    }

    /// <summary>
    /// 诊断模式专用：基于零 DOM <see cref="Utf8JsonReader"/> 单遍扫描原始 UTF-8 JSON 中全部 <c>$type</c> 值，
    /// 避免建 <see cref="JsonDocument"/> 树造成额外内存尖刺。
    /// </summary>
    private static void AuditJsonTypesUtf8(ReadOnlySpan<byte> utf8Json, HashSet<string> observed, HashSet<string> unknown)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("$type"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    var typeName = reader.GetString();
                    RecordTypeDiscriminator(typeName, observed, unknown);
                }
            }
        }
    }
}
