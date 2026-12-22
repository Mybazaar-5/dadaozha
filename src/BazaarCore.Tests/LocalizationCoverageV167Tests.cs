using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// B034 全库汉化覆盖率、跨版本措辞/占位符漂移自愈、OverlayRevision 防覆写与服务端双端增量合库契约测试（v16.7）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class LocalizationCoverageV167Tests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private static readonly Regex PlaceholderRegex = new(@"\{[^{}]+\}", RegexOptions.Compiled);

    private readonly Wave2CLauncherAssemblyFixture _fx;

    public LocalizationCoverageV167Tests(Wave2CLauncherAssemblyFixture fx)
    {
        _fx = fx;
    }

    private static string Md5Hex(string text)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static Dictionary<string, string> LoadZhSqliteMap(string sqlitePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = sqlitePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hash, text FROM translation";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
            string h = reader.GetString(0);
            string t = reader.GetString(1);
            if (!string.IsNullOrWhiteSpace(h) && !string.IsNullOrEmpty(t))
                map[h.Trim()] = t;
        }
        return map;
    }

    [Fact(DisplayName = "B034_FullGameDataDb_All3442CardsAndChallenges_100PctCoveredWithPlaceholderFidelity")]
    public void B034_FullGameDataDb_All3442CardsAndChallenges_100PctCoveredWithPlaceholderFidelity()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string distOverlayPath = Path.Combine(repoRoot, "dist", "data", "translations", "custom_zh_overlay.json");
        string trackedOverlayPath = Path.Combine(repoRoot, "tools", "data", "custom_zh_overlay.json");
        string zhBytesPath = Path.Combine(repoRoot, "dist", "data", "translations", "zh-CN.bytes");
        string gameDataDbPath = Path.Combine(repoRoot, "dist", "data", "GameData.db");

        Assert.True(File.Exists(distOverlayPath), $"缺少 {distOverlayPath}");
        Assert.True(File.Exists(trackedOverlayPath), $"缺少 {trackedOverlayPath}");
        Assert.True(File.Exists(zhBytesPath), $"缺少 {zhBytesPath}");
        Assert.True(File.Exists(gameDataDbPath), $"缺少 {gameDataDbPath}");

        // 1. 核验 tools/data 与 dist/data 两份外挂词典严格同源一致
        using var distDoc = JsonDocument.Parse(File.ReadAllText(distOverlayPath, Encoding.UTF8));
        using var trackedDoc = JsonDocument.Parse(File.ReadAllText(trackedOverlayPath, Encoding.UTF8));
        Assert.Equal(trackedDoc.RootElement.GetProperty("sha256").GetString(), distDoc.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(trackedDoc.RootElement.GetProperty("revision").GetString(), distDoc.RootElement.GetProperty("revision").GetString());

        // 2. 合并官方 zh-CN.bytes 与 custom_zh_overlay.json 全量哈希表
        var combined = LoadZhSqliteMap(zhBytesPath);
        foreach (var prop in distDoc.RootElement.GetProperty("hashOverrides").EnumerateObject())
        {
            string? val = prop.Value.GetString();
            Assert.False(string.IsNullOrWhiteSpace(val), $"hashOverrides 含空译文: {prop.Name}");
            combined[prop.Name] = val!;
        }

        // 3. 全库扫描 GameData.db 全部 3,442 张卡（标题/描述/Tooltip/附魔/任务）与 80 条挑战
        var missing = new List<string>();
        var brokenPlaceholders = new List<string>();
        int totalCheckedTexts = 0;

        void CheckText(string? raw, string label)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            totalCheckedTexts++;
            string h = Md5Hex(raw);
            if (!combined.TryGetValue(h, out string? zh) || string.IsNullOrWhiteSpace(zh))
            {
                missing.Add($"{label}: {raw}");
                return;
            }
            var enPh = PlaceholderRegex.Matches(raw).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var zhPh = PlaceholderRegex.Matches(zh).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!enPh.SequenceEqual(zhPh, StringComparer.Ordinal))
            {
                brokenPlaceholders.Add($"{label}: EN=[{string.Join(",", enPh)}] ZH=[{string.Join(",", zhPh)}] | {raw} => {zh}");
            }
        }

        void WalkTextObjects(JsonElement el, string cardLabel)
        {
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("Text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                {
                    CheckText(textProp.GetString(), cardLabel);
                }
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Name == "Text") continue;
                    WalkTextObjects(prop.Value, cardLabel);
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    WalkTextObjects(item, cardLabel);
                }
            }
        }

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = gameDataDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        int cardCount = 0;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Data FROM cards";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                cardCount++;
                string cid = reader.GetString(0);
                byte[] blob = (byte[])reader["Data"];
                using var doc = JsonDocument.Parse(blob);
                WalkTextObjects(doc.RootElement, $"card:{cid}");
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Data FROM challenges";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string chid = reader.GetString(0);
                byte[] blob = (byte[])reader["Data"];
                using var doc = JsonDocument.Parse(blob);
                WalkTextObjects(doc.RootElement, $"challenge:{chid}");
            }
        }

        Assert.True(cardCount >= 3200, $"预期至少 3,200 张卡，实际 {cardCount}");
        Assert.True(totalCheckedTexts >= 25000, $"预期至少扫描 25,000 条文本，实际 {totalCheckedTexts}");
        Assert.Empty(missing);
        Assert.Empty(brokenPlaceholders);
    }

    [Fact(DisplayName = "B034_OverlayHashOverrides_CoverAllScreenshotsLevelUpPackagesAndReworkedCards")]
    public void B034_OverlayHashOverrides_CoverAllScreenshotsLevelUpPackagesAndReworkedCards()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string[] overlayPaths =
        [
            Path.Combine(repoRoot, "tools", "data", "custom_zh_overlay.json"),
            Path.Combine(repoRoot, "dist", "data", "translations", "custom_zh_overlay.json"),
        ];

        (string En, string ExpectedSubstr)[] requiredEntries =
        [
            // 截图 1：火灵「燃烧炸弹」被动行重做
            ("When this is destroyed, Burn {ability.0}", "此物品被摧毁时，造成{ability.0}灼烧"),
            ("When this is destroyed, Burn {ability.2}", "此物品被摧毁时，造成{ability.2}灼烧"),
            ("When this is Destroyed, Burn {ability.0}", "此物品被摧毁时，造成{ability.0}灼烧"),
            // 截图 2：等级提升流派组合包（Poison Package 及全流派同类）
            ("Poison Package", "剧毒组合包"),
            ("Get a Poison item and a related skill", "获得一件剧毒物品和一项相关技能"),
            ("Burn Package", "灼烧组合包"),
            ("Get a Burn item and a related skill", "获得一件灼烧物品和一项相关技能"),
            ("Weapon Package", "武器组合包"),
            ("Get a Weapon and a related skill", "获得一件武器和一项相关技能"),
            ("Shield Package", "护盾组合包"),
            ("Aquatic Package", "水系组合包"),
            ("Friend Package", "伙伴组合包"),
            ("Flying Package", "飞行组合包"),
            ("Rage Package", "怒火组合包"),
            // 截图 3：等级提升「给我惊喜」随机奖励描述
            ("Get a random reward", "获得一项随机奖励"),
            ("Get a random item and a related skill", "获得一件随机物品和一项相关技能"),
            // 历史 B034：麻醉镖 / 灼烧狂怒 / 巨鹰重做词条
            ("This has +1 Multicast if an enemy has a Friend", "若敌方拥有伙伴，此物品+1多重释放"),
            ("When you become Enraged, your items gain {ability.0}", "当你进入暴怒状态时，己方物品+{ability.0}"),
            ("When you use a Flying item, Heal {ability.2}. If you are Enraged, deal {ability.2} Damage instead", "暴怒状态"),
        ];

        foreach (string path in overlayPaths)
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var hashes = doc.RootElement.GetProperty("hashOverrides");
            foreach (var (en, expected) in requiredEntries)
            {
                string key = Md5Hex(en);
                Assert.True(
                    hashes.TryGetProperty(key, out var zhProp),
                    $"{path} 缺少 B034 词条: {en} (md5={key})");
                string zh = zhProp.GetString() ?? string.Empty;
                Assert.Contains(expected, zh, StringComparison.Ordinal);
            }
        }
    }

    [Fact(DisplayName = "B034_PcLoader_DriftProbeAndCompositionalFallback_SelfHealsAgainstRawOfficialZhOnly")]
    public void B034_PcLoader_DriftProbeAndCompositionalFallback_SelfHealsAgainstRawOfficialZhOnly()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string zhBytesPath = Path.Combine(repoRoot, "dist", "data", "translations", "zh-CN.bytes");
        var rawOfficial = LoadZhSqliteMap(zhBytesPath);

        Func<string, string?> rawOracle = probe =>
            rawOfficial.TryGetValue(Md5Hex(probe), out string? hit) ? hit : null;

        Type l10nType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.LocalizationOverlayModule", throwOnError: true)!;
        MethodInfo? fallbackMethod = l10nType.GetMethod(
            "TryResolveDriftedOrCompositionalFallback",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(fallbackMethod);

        bool InvokeFallback(string raw, out string? result)
        {
            object?[] args = [raw, rawOracle, null];
            bool ok = (bool)fallbackMethod!.Invoke(null, args)!;
            result = args[2] as string;
            return ok;
        }

        // 1. 仅凭裸官方 zh-CN.bytes（不含任何外挂手补），自动自愈占位符编号漂移与敌方冠词漂移
        Assert.True(InvokeFallback("When this is destroyed, Burn {ability.0}", out string? fireBombZh));
        Assert.Equal("此物品被摧毁时，造成{ability.0}灼烧", fireBombZh);

        // S21 官方 zh-CN.bytes 已原生收录 "an enemy" 并移除 "the enemy"，传入漂移入参 "the enemy" 校验自动自愈
        Assert.True(InvokeFallback("This has +1 Multicast if the enemy has a Friend", out string? dartZh));
        Assert.Equal("如果敌人拥有伙伴，此物品+1多重释放", dartZh);

        Assert.True(InvokeFallback("When this is destroyed, Freeze {ability.0.targets} items {ability.0} second(s)", out string? freezeZh));
        Assert.Equal("此物品被摧毁时，冻结{ability.0.targets}件物品{ability.0}秒", freezeZh);

        // 2. 组合式升级组合包兜底
        Assert.True(InvokeFallback("Poison Package", out string? pkgTitleZh));
        Assert.Equal("剧毒组合包", pkgTitleZh);

        Assert.True(InvokeFallback("Get a Poison item and a related skill", out string? pkgDescZh));
        Assert.Equal("获得一件剧毒物品和一项相关技能", pkgDescZh);

        Assert.True(InvokeFallback("Get a Silver-tier Burn item and a related skill", out string? tieredPkgDescZh));
        Assert.Equal("获得一件白银级灼烧物品和一项相关技能", tieredPkgDescZh);

        // 3. 安全边界：绝不误伤送货包裹（含撇号）、绝不产出半英半中残句、纯中文直接早退
        Assert.False(InvokeFallback("Aila's Package", out _));
        Assert.False(InvokeFallback("UnregisteredFooBar Package", out _));
        Assert.False(InvokeFallback("Get a UnregisteredFooBar item and a related skill", out _));
        Assert.False(InvokeFallback("燃烧炸弹", out _));
    }

    [Fact(DisplayName = "B034_PcLoader_OverlayRevision_NotClobberedByTransientReloadReasons")]
    public void B034_PcLoader_OverlayRevision_NotClobberedByTransientReloadReasons()
    {
        Type l10nType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.LocalizationOverlayModule", throwOnError: true)!;
        MethodInfo? shouldUpdate = l10nType.GetMethod(
            "ShouldUpdateOverlayRevision",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(shouldUpdate);

        bool Check(string cur, string incoming)
            => (bool)shouldUpdate!.Invoke(null, new object?[] { cur, incoming })!;

        // 诊断包实锤原因：return-main-menu 等瞬时刷新原因绝不得覆写正式词典版本号
        Assert.False(Check("2026.12.13-01", "return-main-menu"));
        Assert.False(Check("2026.12.13-01", "clear-replay-bindings"));
        Assert.False(Check("2026.12.13-01", "external-reload"));
        Assert.False(Check("2026.12.13-01", "module-toggle"));
        Assert.False(Check("2026.12.13-01", "server-overlay-cleared"));
        Assert.False(Check("2026.12.13-01", "active-bindings-sync"));
        Assert.False(Check("builtin", "return-main-menu"));

        // 合法语义版本号必须正常更新
        Assert.True(Check("builtin", "2026.12.13-01"));
        Assert.True(Check("2026.12.11-01", "2026.12.13-01"));
        Assert.True(Check("2026.12.13-01", "1.2.3"));
    }

    [Fact(DisplayName = "B034_ServerDynamicZhMerge_AbsorbsLocalOfficialSupplementAndBackfillsActiveDbDrift")]
    public void B034_ServerDynamicZhMerge_AbsorbsLocalOfficialSupplementAndBackfillsActiveDbDrift()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"bazaar_b034_srv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string baseZhPath = Path.Combine(tempDir, "zh-CN.bytes");
            string supplementZhPath = Path.Combine(tempDir, BazaarStaticDataPipeline.LocalOfficialZhSupplementFileName);
            string cacheDir = Path.Combine(tempDir, "cache");

            string officialFireBaseEn = "When this is destroyed, Burn {ability.1}";
            string officialExistingEn = "Fire Bomb";
            string newOfficialPtrEn = "Brand New Official PTR Card Title";
            string modOverrideTargetEn = "Overridden By Overlay Target";

            CreateZhSqlite(baseZhPath, new Dictionary<string, string>
            {
                [Md5Hex(officialFireBaseEn)] = "此物品被摧毁时，造成{ability.1}灼烧",
                [Md5Hex(officialExistingEn)] = "燃烧炸弹",
            });

            // 模拟玩家新版 Steam 官方词库：含新官译 + 故意放入对既有底库键的冲突值验证绝不反向覆写底库
            CreateZhSqlite(supplementZhPath, new Dictionary<string, string>
            {
                [Md5Hex(officialExistingEn)] = "旧污染不应覆盖底库",
                [Md5Hex(newOfficialPtrEn)] = "新版官服热更卡名",
                [Md5Hex(modOverrideTargetEn)] = "官方低优译文",
            });

            // 构造模拟活跃 GameDataRepository，包含重做后的 Fire Bomb（{ability.0}）与 Poison Package（故意不写入 doc.HashOverrides）
            var reworkedFireBomb = new CardTemplate
            {
                Id = "78e3ec16-b331-4aa7-a54c-13b2f5345e59",
                Type = "Item",
                InternalName = "Fire Bomb",
                Localization = new LocalizationBlock
                {
                    Title = new LocalizedText { Key = Md5Hex("Fire Bomb"), Text = "Fire Bomb" },
                    Tooltips =
                    [
                        new TooltipEntry
                        {
                            TooltipType = "Passive",
                            Content = new LocalizedText { Key = Md5Hex("When this is destroyed, Burn {ability.0}"), Text = "When this is destroyed, Burn {ability.0}" }
                        }
                    ]
                }
            };
            var poisonPkgCard = new CardTemplate
            {
                Id = "11111111-2222-3333-4444-555555555555",
                Type = "EncounterStep",
                InternalName = "Poison Package",
                Localization = new LocalizationBlock
                {
                    Title = new LocalizedText { Key = Md5Hex("Poison Package"), Text = "Poison Package" },
                    Description = new LocalizedText { Key = Md5Hex("Get a Poison item and a related skill"), Text = "Get a Poison item and a related skill" },
                }
            };

            var syntheticRepo = new GameDataRepository(
                sourceZipPath: "synthetic-b034.db",
                gameMode: new GameModeData(),
                cards: new Dictionary<string, CardTemplate>(StringComparer.OrdinalIgnoreCase)
                {
                    [reworkedFireBomb.Id] = reworkedFireBomb,
                    [poisonPkgCard.Id] = poisonPkgCard,
                },
                monsters: new Dictionary<string, MonsterTemplate>(StringComparer.OrdinalIgnoreCase),
                levelUps: new Dictionary<int, LevelUpTemplate>(),
                tooltips: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                observedRuleTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                unknownRuleTypes: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                localization: LocalizationLoader.Empty);

            var overlayDoc = new LocalizationOverlayDocument
            {
                HashOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [Md5Hex(modOverrideTargetEn)] = "外挂高优覆盖译文",
                }
            };

            var effective = BazaarStaticDataPipeline.CollectEffectiveZhCnHashOverrides(
                overlayDoc,
                syntheticRepo,
                baseZhPath,
                supplementZhPath);

            // 1. 新版官方词库缺失键被非破坏性吸收，但绝不覆写既有底库键
            Assert.Equal("新版官服热更卡名", effective[Md5Hex(newOfficialPtrEn)]);
            Assert.False(effective.ContainsKey(Md5Hex(officialExistingEn)), "旁路增补词库绝不可覆盖底库既有官译");

            // 2. 外挂高优覆盖压过旁路增补词库
            Assert.Equal("外挂高优覆盖译文", effective[Md5Hex(modOverrideTargetEn)]);

            // 3. 活跃 DB 中未入库的漂移词条（{ability.0}）与升级组合包自动回填进 /translations/zh-CN.bytes（双端受益）
            Assert.Equal("此物品被摧毁时，造成{ability.0}灼烧", effective[Md5Hex("When this is destroyed, Burn {ability.0}")]);
            Assert.Equal("剧毒组合包", effective[Md5Hex("Poison Package")]);
            Assert.Equal("获得一件剧毒物品和一项相关技能", effective[Md5Hex("Get a Poison item and a related skill")]);

            // 4. 真实落盘合并 SQLite 校验最终可读内容
            string mergedPath = BazaarStaticDataPipeline.EnsureMergedZhCnBytesFile(baseZhPath, cacheDir, effective, "v167-test-seed");
            var finalMap = LoadZhSqliteMap(mergedPath);
            Assert.Equal("燃烧炸弹", finalMap[Md5Hex(officialExistingEn)]);
            Assert.Equal("新版官服热更卡名", finalMap[Md5Hex(newOfficialPtrEn)]);
            Assert.Equal("外挂高优覆盖译文", finalMap[Md5Hex(modOverrideTargetEn)]);
            Assert.Equal("此物品被摧毁时，造成{ability.0}灼烧", finalMap[Md5Hex("When this is destroyed, Burn {ability.0}")]);
            Assert.Equal("剧毒组合包", finalMap[Md5Hex("Poison Package")]);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CreateZhSqlite(string dbPath, IReadOnlyDictionary<string, string> entries)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE translation (hash TEXT PRIMARY KEY, text TEXT)";
            create.ExecuteNonQuery();
        }
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO translation (hash, text) VALUES ($h, $t)";
        var ph = ins.CreateParameter(); ph.ParameterName = "$h";
        var pt = ins.CreateParameter(); pt.ParameterName = "$t";
        ins.Parameters.Add(ph);
        ins.Parameters.Add(pt);
        foreach (var (k, v) in entries)
        {
            ph.Value = k;
            pt.Value = v;
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
