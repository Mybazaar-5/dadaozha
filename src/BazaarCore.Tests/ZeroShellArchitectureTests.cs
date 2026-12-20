using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Microsoft.Data.Sqlite;
using Xunit;
using CoreCardTemplate = BazaarCore.Models.CardTemplate;
using CoreMonsterTemplate = BazaarCore.Models.MonsterTemplate;

namespace BazaarCore.Tests;

/// <summary>
/// 全仓「零借壳（Zero-Shell Standalone TCard）」架构 6 大核心契约回归测试套件：
///   1. 全量 93 枚海克斯 + 3 套内置 Mod + 1 套示例 Mod 独立 UUIDv5 100% 唯一、0 撞原版库、0 baseVisualTemplateId，且 8 组纯净 ArtKey 100% 实机命中；
///   2. 真实运行 DynamicGameDataOverlayBuilder 合成动态 GameData.db.zip，解压 SQLite cards &amp; monsters 表逐行严格枚举/结构核验；
///   3. 4101c951（Farm Fresh Ingredients）在动态库中保留原 Id 与真实文案/条件，原位修复 ArtKey == Reward_DarkwaterAnglerfish.png；
///   4. 带废弃 baseVisualTemplateId（含故意填 Depleted Device 毒壳）的老 Mod 兼容加载，引擎 100% 忽略、ModValidator 仅报 Info（DEPRECATED_BASE_VISUAL_ID）、生成卡 100% 可售零毒标签；
///   5. 带旧借壳 TemplateId 的老局存档经 RunSnapshotSerializer 反序列化与 Resume 恢复后自动迁移为独立 UUIDv5；
///   6. DynamicGameDataOverlayBuilder 确定性 ZIP 逐字节一致 + 内容变动 ETag 与确定性 DOS 2s 时间戳必变。
/// </summary>
public sealed class ZeroShellArchitectureTests
{
    private const string DepletedDeviceId = "021639c0-4a9c-49d8-8254-6376994823e2";
    private const string KukriTemplateId = "03b1fd16-6b0d-4847-a76f-6c586f7c5958";
    private const string LegacyPrismaticDonorId = "11a262fe-e1e7-4656-a07c-f6a3a1249352";
    private const string LegacySmallGainsId = "8c9cdd4e-d494-42d9-918a-bf994fdecf3e";

    private static readonly string[] BuiltInModNames =
    [
        "ai-chan-war",
        "clockwork-forge",
        "mirror-world",
        "wonderland-expeditions"
    ];

    private static readonly string[] RequiredFourTiers = ["Bronze", "Silver", "Gold", "Diamond"];

    private static readonly HashSet<string> ToxicItemHiddenTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "Unsellable",
        "WillAutoSellOnExit",
        "NonInteractable"
    };

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private static List<ModPackage> LoadAllBuiltInAndSampleModPackages()
    {
        var result = new List<ModPackage>();
        string mainModsDir = Path.Combine(Fx.MainRepoRoot, "mods");

        foreach (string modName in BuiltInModNames)
        {
            string dir = Path.Combine(mainModsDir, modName);
            Assert.True(Directory.Exists(dir), $"找不到内置 Mod 目录：{dir}");
            var issues = new List<ModValidationIssue>();
            var pkg = ModLoader.LoadSinglePackage(dir, modName, issues);
            Assert.NotNull(pkg);
            Assert.DoesNotContain(issues, i => i.Severity == ModValidationSeverity.Error);
            result.Add(pkg!);
        }

        string sampleDir = Path.Combine(Fx.ModsRoot, "bazaar-chronicles-sample");
        Assert.True(Directory.Exists(sampleDir), $"找不到示例 Mod 目录：{sampleDir}");
        var sampleIssues = new List<ModValidationIssue>();
        var samplePkg = ModLoader.LoadSinglePackage(sampleDir, "bazaar-chronicles-sample", sampleIssues);
        Assert.NotNull(samplePkg);
        Assert.DoesNotContain(sampleIssues, i => i.Severity == ModValidationSeverity.Error);
        result.Add(samplePkg!);

        return result;
    }

    private static string CreateTempDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try { SqliteConnection.ClearAllPools(); } catch { }
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    private static string ExtractGameDataDbFromZip(string zipPath, string destDir)
    {
        string dbOut = Path.Combine(destDir, "extracted_GameData.db");
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.GetEntry("GameData.db");
        Assert.NotNull(entry);
        entry!.ExtractToFile(dbOut, overwrite: true);
        return dbOut;
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 1：93 海克斯 + 4 内置 Mod + 1 示例 Mod 全量独立 UUIDv5 唯一、0 撞原版、0 baseVisualTemplateId
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract1_All93HextechAndBuiltInAndSampleMods_HaveUniqueUuidV5_ZeroVanillaCollision_ZeroBaseVisualTemplateId()
    {
        var baseRepo = Fx.Repo;
        var validCardIds = Fx.ValidCardIds;

        // 1. 验证 CleanArtKeyRegistry 8 组纯净 ArtKey 与 4101c951 原位 ArtKey 100% 命中合法原版卡（0 死资产）
        (string Type, string Size)[] requiredSlots =
        [
            ("Item", "Small"),
            ("Item", "Medium"),
            ("Item", "Large"),
            ("Skill", "*"),
            ("EncounterStep", "*"),
            ("EventEncounter", "*"),
            ("CombatEncounter", "*"),
            ("PedestalEncounter", "*")
        ];
        Assert.Equal(8, StandaloneCardIdentity.CleanArtKeyRegistry.Count);
        foreach (var (slotType, slotSize) in requiredSlots)
        {
            Assert.True(StandaloneCardIdentity.CleanArtKeyRegistry.TryGetValue((slotType, slotSize), out string? artKey));
            Assert.False(string.IsNullOrWhiteSpace(artKey));
            bool hitsValidCard = baseRepo.CardsById.Values.Any(c =>
                validCardIds.Contains(c.Id)
                && string.Equals(c.Type, slotType, StringComparison.OrdinalIgnoreCase)
                && (slotSize == "*" || string.Equals(c.Size, slotSize, StringComparison.OrdinalIgnoreCase))
                && string.Equals(c.ArtKey, artKey, StringComparison.Ordinal));
            Assert.True(hitsValidCard, $"CleanArtKeyRegistry[({slotType}, {slotSize})]='{artKey}' 未命中 GameData.db + valid_card_ids.json 合法原版卡");
        }
        Assert.True(baseRepo.CardsById.Values.Any(c =>
            validCardIds.Contains(c.Id)
            && string.Equals(c.ArtKey, StandaloneCardIdentity.FarmFreshIngredientsSafeArtKey, StringComparison.Ordinal)),
            "FarmFreshIngredientsSafeArtKey 未命中合法原版卡");

        // 2. 收集全部 93 枚海克斯 + 内置 Mod + 1 示例 Mod 的独立 UUIDv5
        var seenCardGuids = new Dictionary<Guid, string>();
        var seenMonsterGuids = new Dictionary<Guid, string>();

        Assert.Equal(93, HextechAugmentCatalog.All.Count);
        foreach (var aug in HextechAugmentCatalog.All)
        {
            Guid hexGuid = StandaloneCardIdentity.ResolveWireGuid(aug.VisualBindingId);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(hexGuid), $"海克斯 {aug.Id} 非合法 RFC 4122 UUIDv5");
            Assert.Equal(HextechAugmentCatalog.ComputeVirtualGuid(aug.Id), hexGuid);
            Assert.Null(baseRepo.GetCard(hexGuid.ToString("D")));
            Assert.True(seenCardGuids.TryAdd(hexGuid, aug.VisualBindingId), $"海克斯 UUIDv5 碰撞：{aug.VisualBindingId}");
        }

        var packages = LoadAllBuiltInAndSampleModPackages();
        Assert.Equal(BuiltInModNames.Length + 1, packages.Count);

        int customCardEntries = 0;
        int customMonsterEntries = 0;

        void AssertZeroShellCard(CustomCardDefinition card, string modId)
        {
#pragma warning disable CS0618
            Assert.True(string.IsNullOrWhiteSpace(card.BaseVisualTemplateId),
                $"内置/示例 Mod '{modId}' 的 '{card.CustomId}' 仍残留已废弃的 baseVisualTemplateId='{card.BaseVisualTemplateId}'");
#pragma warning restore CS0618
            Assert.True(StandaloneCardIdentity.HasValidNeutralArtKey(card.Type, card.Size),
                $"'{card.CustomId}' (Type={card.Type}, Size={card.Size}) 未命中 CleanArtKeyRegistry");

            Guid wireGuid = StandaloneCardIdentity.ResolveWireGuid(card.CustomId);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(wireGuid), $"'{card.CustomId}' 派生 GUID 非 RFC 4122 UUIDv5");
            Assert.Null(baseRepo.GetCard(wireGuid.ToString("D")));
            Assert.True(seenCardGuids.TryAdd(wireGuid, card.CustomId),
                $"独立 UUIDv5 发生碰撞：'{card.CustomId}' 与 '{seenCardGuids.GetValueOrDefault(wireGuid)}'");
            customCardEntries++;
        }

        void AssertZeroShellMonster(CoreMonsterTemplate mon, string modId)
        {
            Guid monGuid = StandaloneCardIdentity.ResolveMonsterGuid(mon.Id);
            Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(monGuid), $"野怪 '{mon.Id}' ({modId}) 非 RFC 4122 UUIDv5");
            Assert.False(baseRepo.MonstersById.ContainsKey(monGuid.ToString("D")), $"野怪 '{mon.Id}' UUIDv5 与原版库碰撞");
            Assert.True(seenMonsterGuids.TryAdd(monGuid, mon.Id), $"野怪 UUIDv5 碰撞：'{mon.Id}'");
            customMonsterEntries++;
        }

        foreach (var pkg in packages)
        {
            string modId = pkg.Manifest.Id;
            foreach (var c in pkg.Cards)
                AssertZeroShellCard(c, modId);
            foreach (var ev in pkg.Events)
            {
#pragma warning disable CS0618
                Assert.True(string.IsNullOrWhiteSpace(ev.BaseVisualTemplateId),
                    $"内置/示例 Mod '{modId}' 事件 '{ev.EventId}' 仍残留 baseVisualTemplateId='{ev.BaseVisualTemplateId}'");
#pragma warning restore CS0618
                AssertZeroShellCard(ev.ToCardDefinition(), modId);
                foreach (var st in ev.Steps)
                    AssertZeroShellCard(st, modId);
                if (ev.CombatMonster != null)
                    AssertZeroShellMonster(ev.CombatMonster, modId);
            }
            foreach (var mon in pkg.Monsters)
                AssertZeroShellMonster(mon, modId);
        }

        Assert.True(customCardEntries >= 50, $"内置与示例 Mod 自定义卡/事件/步骤总数异常：{customCardEntries}");
        Assert.True(customMonsterEntries >= 6, $"内置 Mod 自定义野怪总数异常：{customMonsterEntries}");
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 2：真实构建动态 GameData.db.zip 并逐行严格校验 SQLite cards & monsters 表反序列化契约
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract2_DynamicGameDataOverlayBuilder_SynthesizesStrictVanillaCompatibleCardsAndMonstersInSqlite()
    {
        string tempDir = CreateTempDir("zs_contract2");
        try
        {
            var packages = LoadAllBuiltInAndSampleModPackages();
            string cacheDir = Path.Combine(tempDir, "cache");

            var artifact = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath,
                cacheDir,
                packages,
                baseRepo: Fx.Repo,
                localization: Fx.Repo.Localization);

            Assert.True(File.Exists(artifact.ZipFilePath));
            Assert.Equal(93, artifact.InjectedHextechCount);
            Assert.True(artifact.InjectedModCardCount >= 50, $"注入自定义卡数偏少：{artifact.InjectedModCardCount}");
            Assert.True(artifact.InjectedModMonsterCount >= 6, $"注入自定义野怪数偏少：{artifact.InjectedModMonsterCount}");
            Assert.True(artifact.PatchedFarmFreshArtKey);

            string extractedDb = ExtractGameDataDbFromZip(artifact.ZipFilePath, tempDir);

            // 构造期望注入的 GUID 集合，逐行从解压 SQLite 中严格检验
            var expectedCardGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var aug in HextechAugmentCatalog.All)
                expectedCardGuids.Add(HextechAugmentCatalog.ComputeVirtualGuidString(aug.Id));
            foreach (var pkg in packages)
            {
                foreach (var c in pkg.Cards)
                    expectedCardGuids.Add(StandaloneCardIdentity.ResolveWireGuidString(c.CustomId));
                foreach (var ev in pkg.Events)
                {
                    expectedCardGuids.Add(StandaloneCardIdentity.ResolveWireGuidString(ev.EventId));
                    foreach (var st in ev.Steps)
                        expectedCardGuids.Add(StandaloneCardIdentity.ResolveWireGuidString(st.CustomId));
                }
            }

            var allDbCardIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var injectedCardBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var allDbMonsterBlobs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            var csb = new SqliteConnectionStringBuilder { DataSource = extractedDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using (var conn = new SqliteConnection(csb.ToString()))
            {
                conn.Open();
                try
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT Id, Data FROM cards";
                        using var rdr = cmd.ExecuteReader();
                        while (rdr.Read())
                        {
                            string id = rdr.GetString(0);
                            allDbCardIds.Add(id);
                            if (expectedCardGuids.Contains(id))
                                injectedCardBlobs[id] = rdr.GetFieldValue<byte[]>(1);
                        }
                    }

                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT Id, Data FROM monsters";
                        using var rdr = cmd.ExecuteReader();
                        while (rdr.Read())
                        {
                            string id = rdr.GetString(0);
                            allDbMonsterBlobs[id] = rdr.GetFieldValue<byte[]>(1);
                        }
                    }
                }
                finally
                {
                    conn.Close();
                    SqliteConnection.ClearPool(conn);
                }
            }

            Assert.Equal(expectedCardGuids.Count, injectedCardBlobs.Count);

            var validDiscriminators = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Item"] = "TCardItem",
                ["Skill"] = "TCardSkill",
                ["EncounterStep"] = "TCardEncounterStep",
                ["EventEncounter"] = "TCardEncounterEvent",
                ["CombatEncounter"] = "TCardEncounterCombat",
                ["PedestalEncounter"] = "TCardEncounterPedestal",
            };

            var referencedMonsterGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (rowId, blob) in injectedCardBlobs)
            {
                using var doc = JsonDocument.Parse(blob);
                var root = doc.RootElement;

                string id = root.GetProperty("Id").GetString()!;
                string type = root.GetProperty("Type").GetString()!;
                string discriminator = root.GetProperty("$type").GetString()!;
                string size = root.GetProperty("Size").GetString()!;
                string startingTier = root.GetProperty("StartingTier").GetString()!;

                Assert.Equal(rowId, id, ignoreCase: true);
                Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(Guid.Parse(id)));
                Assert.True(validDiscriminators.TryGetValue(type, out string? expectedDisc) && expectedDisc == discriminator,
                    $"卡牌 {id} 的 Type='{type}' 与 $type='{discriminator}' 不匹配");
                Assert.True(Enum.TryParse<ECardSize>(size, ignoreCase: false, out _), $"非法 Size='{size}'");
                Assert.True(Enum.TryParse<ETier>(startingTier, ignoreCase: false, out _), $"非法 StartingTier='{startingTier}'");

                // 官方 9 英雄枚举白名单
                var heroes = root.GetProperty("Heroes").EnumerateArray().Select(e => e.GetString()!).ToList();
                Assert.NotEmpty(heroes);
                foreach (string hero in heroes)
                    Assert.True(Enum.TryParse<EHero>(hero, ignoreCase: false, out _), $"卡牌 {id} 包含非官方英雄枚举 '{hero}'");

                // Layer 1 CardTagContract 官方标签白名单 + 零 Tiny 伪标签
                foreach (var tagEl in root.GetProperty("Tags").EnumerateArray())
                {
                    string tag = tagEl.GetString()!;
                    Assert.True(CardTagContract.IsOfficialVisibleCardTag(tag), $"卡牌 {id} Tags 包含非法可见标签 '{tag}'");
                    Assert.True(Enum.TryParse<ECardTag>(tag, ignoreCase: false, out _));
                    Assert.False(CardTagContract.IsAttributeBackedStatePseudoTag(tag), $"卡牌 {id} Tags 严禁包含伪标签 '{tag}'");
                }

                // 官方 EHiddenTag 白名单 + 零毒标签
                foreach (var htEl in root.GetProperty("HiddenTags").EnumerateArray())
                {
                    string ht = htEl.GetString()!;
                    Assert.True(Enum.TryParse<EHiddenTag>(ht, ignoreCase: false, out _), $"卡牌 {id} HiddenTags 包含非法枚举 '{ht}'");
                    Assert.False(CardTagContract.IsAttributeBackedStatePseudoTag(ht));
                    if (type == "Item")
                        Assert.DoesNotContain(ht, ToxicItemHiddenTags);
                }

                // 防串语音 / 防图鉴污染 / 客户端空逻辑容器
                Assert.Equal("Invalid", root.GetProperty("AudioKey").GetString());
                Assert.Equal("Never", root.GetProperty("SpawningEligibility").GetString());
                Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("ArtKey").GetString()));
                Assert.Empty(root.GetProperty("Abilities").EnumerateObject());
                Assert.Empty(root.GetProperty("Auras").EnumerateObject());

                // Localization 完备性
                var locEl = root.GetProperty("Localization");
                Assert.False(string.IsNullOrWhiteSpace(locEl.GetProperty("Title").GetProperty("Text").GetString()));

                if (discriminator is "TCardItem" or "TCardSkill")
                {
                    // #3097 防空白词条硬门禁：原版 Item/Skill 面板正文 100% 依赖 Localization.Tooltips + Tiers[*].TooltipIds
                    var tooltipsEl = locEl.GetProperty("Tooltips");
                    Assert.Equal(JsonValueKind.Array, tooltipsEl.ValueKind);
                    int tooltipCount = tooltipsEl.GetArrayLength();
                    Assert.True(tooltipCount >= 1,
                        $"卡牌 {id} ({discriminator}, title={locEl.GetProperty("Title").GetProperty("Text").GetString()}) 的 Localization.Tooltips 为空，客户端悬停面板将显示空白词条");
                    foreach (var tipEl in tooltipsEl.EnumerateArray())
                    {
                        string tipText = tipEl.GetProperty("Content").GetProperty("Text").GetString() ?? string.Empty;
                        Assert.False(string.IsNullOrWhiteSpace(tipText), $"卡牌 {id} 存在空白 Tooltip Content.Text");
                        string tipType = tipEl.GetProperty("TooltipType").GetString() ?? string.Empty;
                        Assert.True(tipType is "Active" or "Passive", $"卡牌 {id} TooltipType 非法：'{tipType}'");
                    }

                    // 完整 4 阶 Tiers 防 CardController.cs:678 KeyNotFoundException，且 4 阶 TooltipIds 必须非空并指向有效索引
                    var tiersEl = root.GetProperty("Tiers");
                    foreach (string reqTier in RequiredFourTiers)
                    {
                        Assert.True(tiersEl.TryGetProperty(reqTier, out var tierObj),
                            $"卡牌 {id} ({discriminator}) 缺少必需品阶 '{reqTier}'");
                        var tipIdsEl = tierObj.GetProperty("TooltipIds");
                        Assert.Equal(JsonValueKind.Array, tipIdsEl.ValueKind);
                        Assert.True(tipIdsEl.GetArrayLength() >= 1,
                            $"卡牌 {id} ({discriminator}) Tiers.{reqTier}.TooltipIds 为空，该品阶悬停词条将空白");
                        Assert.Equal(tooltipCount, tipIdsEl.GetArrayLength());
                        foreach (var tipIdxEl in tipIdsEl.EnumerateArray())
                        {
                            int tipIdx = tipIdxEl.GetInt32();
                            Assert.InRange(tipIdx, 0, tooltipCount - 1);
                        }
                        foreach (var attrProp in tierObj.GetProperty("Attributes").EnumerateObject())
                        {
                            Assert.True(Enum.TryParse<ECardAttributeType>(attrProp.Name, ignoreCase: false, out _),
                                $"卡牌 {id} Tiers.{reqTier}.Attributes 包含非官方属性键 '{attrProp.Name}'");
                            Assert.Equal(JsonValueKind.Number, attrProp.Value.ValueKind);
                            Assert.True(attrProp.Value.TryGetInt32(out _), $"卡牌 {id} 属性 {attrProp.Name} 必须为整数");
                        }
                    }

                    if (discriminator == "TCardItem")
                    {
                        Assert.Equal(JsonValueKind.Null, root.GetProperty("Quests").ValueKind);
                        Assert.Equal(JsonValueKind.Null, root.GetProperty("Transform").ValueKind);
                        if (root.TryGetProperty("Enchantments", out var enchEl) && enchEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var enchProp in enchEl.EnumerateObject())
                            {
                                Assert.True(Enum.TryParse<EEnchantmentType>(enchProp.Name, ignoreCase: false, out _),
                                    $"卡牌 {id} 包含非官方附魔键 '{enchProp.Name}'");
                                Assert.Empty(enchProp.Value.GetProperty("Abilities").EnumerateObject());
                                Assert.Empty(enchProp.Value.GetProperty("Auras").EnumerateObject());
                            }
                        }
                    }
                }
                else if (discriminator == "TCardEncounterEvent")
                {
                    Assert.False(root.GetProperty("IsTakeover").GetBoolean());
                }
                else if (discriminator == "TCardEncounterCombat")
                {
                    var combatant = root.GetProperty("CombatantType");
                    Assert.Equal("TCombatantMonster", combatant.GetProperty("$type").GetString());
                    string monId = combatant.GetProperty("MonsterTemplateId").GetString()!;
                    Assert.True(Guid.TryParse(monId, out var monGuid) && monGuid != Guid.Empty);
                    Assert.True(allDbMonsterBlobs.ContainsKey(monId),
                        $"CombatEncounter {id} 引用的独立 TMonster '{monId}' 不存在于动态 GameData.db monsters 表");
                    referencedMonsterGuids.Add(monId);
                }
            }

            // 校验所有被自定义 CombatEncounter 引用的独立 TMonster 行
            Assert.True(referencedMonsterGuids.Count >= 6);
            foreach (string monGuid in referencedMonsterGuids)
            {
                using var monDoc = JsonDocument.Parse(allDbMonsterBlobs[monGuid]);
                var mRoot = monDoc.RootElement;
                Assert.Equal(monGuid, mRoot.GetProperty("Id").GetString(), ignoreCase: true);

                var player = mRoot.GetProperty("Player");
                var pAttrs = player.GetProperty("Attributes");
                Assert.True(pAttrs.GetProperty("HealthMax").GetInt32() > 0);
                Assert.True(pAttrs.GetProperty("Level").GetInt32() >= 1);
                foreach (var pa in pAttrs.EnumerateObject())
                {
                    Assert.True(Enum.TryParse<EPlayerAttributeType>(pa.Name, ignoreCase: false, out _),
                        $"TMonster {monGuid} 包含非官方玩家属性键 '{pa.Name}'");
                }

                foreach (var itemEl in player.GetProperty("Hand").GetProperty("Items").EnumerateArray())
                {
                    Assert.Equal("TCardInstanceItem", itemEl.GetProperty("$type").GetString());
                    string itemTplId = itemEl.GetProperty("TemplateId").GetString()!;
                    Assert.True(Guid.TryParse(itemTplId, out _));
                    Assert.True(allDbCardIds.Contains(itemTplId),
                        $"TMonster {monGuid} 手牌装备 '{itemTplId}' 未在动态 GameData.db cards 表中存在");
                    Assert.True(Enum.TryParse<ETier>(itemEl.GetProperty("Tier").GetString(), ignoreCase: false, out _));
                }

                foreach (var skEl in player.GetProperty("Skills").EnumerateArray())
                {
                    Assert.Equal("TCardInstanceSkill", skEl.GetProperty("$type").GetString());
                    string skTplId = skEl.GetProperty("TemplateId").GetString()!;
                    Assert.True(Guid.TryParse(skTplId, out _));
                    Assert.True(allDbCardIds.Contains(skTplId),
                        $"TMonster {monGuid} 技能 '{skTplId}' 未在动态 GameData.db cards 表中存在");
                }
            }

            // 额外端到端验证：GameDatabaseLoader 可直接加载解压出的动态 SQLite 库（0 异常，93 海克斯与自定义卡完整可读）
            var loadedOverlayRepo = GameDatabaseLoader.Load(extractedDb);
            Assert.True(loadedOverlayRepo.CardsById.Count >= Fx.Repo.CardsById.Count + 93 + 50);
            Assert.NotNull(loadedOverlayRepo.GetCard(StandaloneCardIdentity.ResolveWireGuidString("mirror-world:item_mirror_replicator")));
            Assert.NotNull(loadedOverlayRepo.GetCard(HextechAugmentCatalog.ComputeVirtualGuidString("hex_p_infinite_wealth")));
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 3：4101c951（Farm Fresh Ingredients）保留原 Id 与真实文案/条件，原位修复 ArtKey
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract3_FarmFreshIngredients_PreservesOriginalIdAndText_WithInPlaceArtKeyFix()
    {
        string tempDir = CreateTempDir("zs_contract3");
        try
        {
            string cardId = StandaloneCardIdentity.FarmFreshIngredientsCardId;
            var baselineCard = Fx.Repo.GetCard(cardId);
            Assert.NotNull(baselineCard);

            var artifact = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath,
                Path.Combine(tempDir, "cache"),
                Array.Empty<ModPackage>(),
                baseRepo: Fx.Repo,
                localization: Fx.Repo.Localization);

            Assert.True(artifact.PatchedFarmFreshArtKey);
            string extractedDb = ExtractGameDataDbFromZip(artifact.ZipFilePath, tempDir);

            byte[]? patchedBytes = null;
            var csb = new SqliteConnectionStringBuilder { DataSource = extractedDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using (var conn = new SqliteConnection(csb.ToString()))
            {
                conn.Open();
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Data FROM cards WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", cardId);
                    using var rdr = cmd.ExecuteReader();
                    if (rdr.Read() && !rdr.IsDBNull(0))
                        patchedBytes = rdr.GetFieldValue<byte[]>(0);
                }
                finally
                {
                    conn.Close();
                    SqliteConnection.ClearPool(conn);
                }
            }

            Assert.NotNull(patchedBytes);
            using var doc = JsonDocument.Parse(patchedBytes!);
            var root = doc.RootElement;
            Assert.Equal(cardId, root.GetProperty("Id").GetString(), ignoreCase: true);
            Assert.Equal(StandaloneCardIdentity.FarmFreshIngredientsSafeArtKey, root.GetProperty("ArtKey").GetString());
            Assert.Equal(baselineCard!.InternalName, root.GetProperty("InternalName").GetString());
            if (!string.IsNullOrWhiteSpace(baselineCard.Localization?.Title?.Text))
            {
                Assert.Equal(
                    baselineCard.Localization!.Title!.Text,
                    root.GetProperty("Localization").GetProperty("Title").GetProperty("Text").GetString());
            }

            // 服务端 CardPool 彻底告别 68d8323d 借壳，直接放行真实 4101c951
            Assert.True(Fx.Pool.IsAssetValid(cardId));
            Assert.Equal(cardId, Fx.Pool.ResolveSafeWireTemplateId(cardId), ignoreCase: true);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 4：带废弃 baseVisualTemplateId（故意填 Depleted Device 毒壳）的老 Mod 兼容加载，
    //         仅报 Info（DEPRECATED_BASE_VISUAL_ID），生成卡 100% 可售零毒标签
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract4_LegacyModWithDeprecatedDepletedDeviceShell_LoadsCleanlyWithInfoOnly_SellableZeroToxicTags()
    {
        string tempDir = CreateTempDir("zs_contract4");
        try
        {
            string modDir = Path.Combine(tempDir, "legacy-toxic-mod");
            Directory.CreateDirectory(Path.Combine(modDir, "cards"));
            File.WriteAllText(Path.Combine(modDir, "mod.json"), """
            {
              "schemaVersion": 1,
              "id": "legacy-toxic-mod",
              "name": "老包毒壳兼容测试",
              "version": "1.0.0",
              "scope": "multiplayer-safe"
            }
            """, Encoding.UTF8);

            // 故意在老 Mod JSON 里填入 Depleted Device (HiddenTags=["Unsellable"]) 作为 baseVisualTemplateId
            File.WriteAllText(Path.Combine(modDir, "cards", "custom_cards.json"), $$"""
            {
              "schemaVersion": 1,
              "modId": "legacy-toxic-mod",
              "cards": [
                {
                  "customId": "legacy-toxic-mod:merchant_relic",
                  "baseVisualTemplateId": "{{DepletedDeviceId}}",
                  "type": "Item",
                  "size": "Medium",
                  "startingTier": "Gold",
                  "spawningEligibility": "Always",
                  "heroes": ["Vanessa"],
                  "tags": ["Relic"],
                  "hiddenTags": ["Passive"],
                  "titleZh": "旧包商贸圣器",
                  "descZh": "老 Mod 残留 Depleted Device 借壳字段，但应 100% 忽略并保持可售。",
                  "attributes": { "BuyPrice": 24, "SellPrice": 12 }
                }
              ]
            }
            """, Encoding.UTF8);

            var scanIssues = new List<ModValidationIssue>();
            var pkg = ModLoader.LoadSinglePackage(modDir, "legacy-toxic-mod", scanIssues);
            Assert.NotNull(pkg);
            Assert.DoesNotContain(scanIssues, i => i.Severity == ModValidationSeverity.Error);

            // 1. ModValidator 0 Error，Gate #3 仅报 Info 级 DEPRECATED_BASE_VISUAL_ID
            var report = ModValidator.RunTenGateValidation(
                pkg!, Array.Empty<ModPackage>(), Fx.Repo, Fx.ValidCardIds, runDynamicGates: false);
            Assert.True(report.Passed, report.SummaryZh);
            Assert.Equal(0, report.ErrorCount);
            Assert.Contains(report.Gates[2].Issues, i =>
                i.Severity == ModValidationSeverity.Info
                && i.Code == "DEPRECATED_BASE_VISUAL_ID");
            Assert.DoesNotContain(report.Gates[2].Issues, i => i.Severity == ModValidationSeverity.Error);

            // 2. ModRegistry 装载后 100% 忽略 Depleted Device，绑定自身独立 UUIDv5 且 IsCustomBorrowShell == false
            var reg = ModRegistry.CreateIsolated(Fx.Repo, Fx.CreateValidCardIdsCopy());
            var loadRep = reg.LoadPackages([pkg!], tempDir, Fx.Repo, Fx.CreateValidCardIdsCopy(), keepPreviousOnError: false);
            Assert.True(loadRep.Succeeded);
            string expectedGuid = StandaloneCardIdentity.ResolveWireGuidString("legacy-toxic-mod:merchant_relic");
            Assert.NotEqual(DepletedDeviceId, expectedGuid, StringComparer.OrdinalIgnoreCase);

            Assert.True(reg.VisualBindingsByCustomId.TryGetValue("legacy-toxic-mod:merchant_relic", out var vb));
            Assert.NotNull(vb);
            Assert.Equal(expectedGuid, vb!.StandaloneTemplateId, ignoreCase: true);
            Assert.Equal(expectedGuid, vb.BaseVisualTemplateId, ignoreCase: true);
            Assert.False(vb.IsCustomBorrowShell);

            // 3. 动态合成进 GameData.db 后验证 0 毒标签且 SellPrice == 12 可售
            var artifact = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath,
                Path.Combine(tempDir, "cache"),
                [pkg!],
                baseRepo: Fx.Repo,
                localization: Fx.Repo.Localization);
            string extractedDb = ExtractGameDataDbFromZip(artifact.ZipFilePath, tempDir);

            byte[]? rowBytes = null;
            var csb = new SqliteConnectionStringBuilder { DataSource = extractedDb, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using (var conn = new SqliteConnection(csb.ToString()))
            {
                conn.Open();
                try
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Data FROM cards WHERE Id = $id";
                    cmd.Parameters.AddWithValue("$id", expectedGuid);
                    using var rdr = cmd.ExecuteReader();
                    if (rdr.Read() && !rdr.IsDBNull(0))
                        rowBytes = rdr.GetFieldValue<byte[]>(0);
                }
                finally
                {
                    conn.Close();
                    SqliteConnection.ClearPool(conn);
                }
            }

            Assert.NotNull(rowBytes);
            using var doc = JsonDocument.Parse(rowBytes!);
            var root = doc.RootElement;
            Assert.Equal(expectedGuid, root.GetProperty("Id").GetString(), ignoreCase: true);
            Assert.Equal(StandaloneCardIdentity.CleanArtKeyRegistry[("Item", "Medium")], root.GetProperty("ArtKey").GetString());
            var hiddenTags = root.GetProperty("HiddenTags").EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.DoesNotContain("Unsellable", hiddenTags, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(12, root.GetProperty("Tiers").GetProperty("Gold").GetProperty("Attributes").GetProperty("SellPrice").GetInt32());

            // 4. #3097 双保险回归：仅填 descZh 未填 activeTooltipsZh/passiveTooltipsZh 的自定义 Skill/Item 也必须自动回填 Passive Tooltip 与 4 阶 TooltipIds:[0]
            var descOnlySkillDef = new CustomCardDefinition
            {
                CustomId = "legacy-toxic-mod:desc_only_skill",
                Type = "Skill",
                Size = "Medium",
                StartingTier = "Gold",
                Heroes = ["Common"],
                TitleZh = "纯描述兜底技能",
                DescZh = "开战时使最左侧武器获得 2 秒加速。"
            };
            var descOnlyTpl = descOnlySkillDef.ToCardTemplate("legacy-toxic-mod");
            Assert.NotNull(descOnlyTpl.Localization?.Tooltips);
            Assert.NotEmpty(descOnlyTpl.Localization!.Tooltips!);

            // 即使直接绕过 ToCardTemplate 传入仅含 Description 的裸 CardTemplate，SynthesizeCardJsonBytes 也必须兜底生成非空 Tooltips 与 TooltipIds
            var bareSkillTpl = new CardTemplate
            {
                Id = "legacy-toxic-mod:bare_desc_skill",
                InternalName = "Bare Desc Skill",
                Type = "Skill",
                Size = "Medium",
                StartingTier = "Gold",
                Heroes = ["Common"],
                IsCustomModCard = true,
                Localization = new LocalizationBlock
                {
                    Title = new LocalizedText { Text = "裸描述技能" },
                    Description = new LocalizedText { Text = "仅写 Description 时也必须合成 1 条 Passive Tooltip。" },
                    Tooltips = new List<TooltipEntry>()
                }
            };
            byte[] bareBytes = StandaloneCardIdentity.SynthesizeCardJsonBytes(bareSkillTpl, loc: null);
            using var bareDoc = JsonDocument.Parse(bareBytes);
            var bareTooltips = bareDoc.RootElement.GetProperty("Localization").GetProperty("Tooltips");
            Assert.Equal(1, bareTooltips.GetArrayLength());
            Assert.Equal("Passive", bareTooltips[0].GetProperty("TooltipType").GetString());
            Assert.Equal("仅写 Description 时也必须合成 1 条 Passive Tooltip。", bareTooltips[0].GetProperty("Content").GetProperty("Text").GetString());
            foreach (string reqTier in RequiredFourTiers)
            {
                var ids = bareDoc.RootElement.GetProperty("Tiers").GetProperty(reqTier).GetProperty("TooltipIds");
                Assert.Equal(1, ids.GetArrayLength());
                Assert.Equal(0, ids[0].GetInt32());
            }
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 5：带旧借壳 TemplateId 的老局存档经 RunSnapshotSerializer 自动迁移为独立 UUIDv5
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract5_LegacySaveWithBorrowedShellTemplateIds_AutoMigratesToStandaloneUuidV5()
    {
        var mirrorPkg = LoadAllBuiltInAndSampleModPackages()
            .Single(p => string.Equals(p.Manifest.Id, "mirror-world", StringComparison.OrdinalIgnoreCase));
        var customTpls = mirrorPkg.Cards.Select(c => c.ToCardTemplate("mirror-world")).ToList();
        var overlayRepo = Fx.Repo.CreateWithOverlay(customTpls);

        var replicatorTpl = overlayRepo.GetCard("mirror-world:item_mirror_replicator")!;
        var mirrorSkillTpl = overlayRepo.GetCard("mirror-world:skill_mirror_resonance")!;
        var hexMeta = HextechAugmentCatalog.TryGet("hex_p_infinite_wealth")!;
        var hexTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(hexMeta.Id)!;
        var vanillaKukriTpl = overlayRepo.GetCard(KukriTemplateId)!;

        var run = new RunState
        {
            RunId = "zs_legacy_save_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Fx.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            Day = 12,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 1023,
            StartSelectionDone = true,
            RngSeed = 20261213,
        };
        run.HandGrid.UnlockedMask = 1023;

        // 1. 老存档中的自定义物品（旧借壳 Depleted Device）
        var repCore = new CardInstance(replicatorTpl, CardTier.Legendary, "player", "itm_legacy_rep");
        run.HandGrid.TryPlaceOrShift(repCore, 0);
        run.Cards[repCore.InstanceId] = new RunState.CardEntry
        {
            InstanceId = repCore.InstanceId,
            TemplateId = Guid.Parse(DepletedDeviceId),
            CustomCardId = "mirror-world:item_mirror_replicator",
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Legendary,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = repCore,
        };

        // 2. 老存档中的自定义技能（旧借壳原版技能 GUID）
        var skillCore = new CardInstance(mirrorSkillTpl, CardTier.Legendary, "player", "skl_legacy_mirror");
        run.Cards[skillCore.InstanceId] = new RunState.CardEntry
        {
            InstanceId = skillCore.InstanceId,
            TemplateId = Guid.Parse(LegacySmallGainsId),
            CustomCardId = "mirror-world:skill_mirror_resonance",
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = ETier.Legendary,
            Owner = ECombatantId.Player,
            CoreCard = skillCore,
        };

        // 3. 老存档中的海克斯（旧共享棱彩 Donor 壳）
        run.ActiveHextechIds.Add(hexMeta.Id);
        var hexCore = new CardInstance(hexTpl, CardTier.Diamond, "player", "skl_legacy_hex");
        run.Cards[hexCore.InstanceId] = new RunState.CardEntry
        {
            InstanceId = hexCore.InstanceId,
            TemplateId = Guid.Parse(LegacyPrismaticDonorId),
            CustomCardId = hexMeta.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            CoreCard = hexCore,
        };

        // 4. 对照组：普通原版物品（迁移后保持原版 GUID 不变）
        var kukriCore = new CardInstance(vanillaKukriTpl, CardTier.Gold, "player", "itm_vanilla_kukri");
        run.HandGrid.TryPlaceOrShift(kukriCore, 2);
        run.Cards[kukriCore.InstanceId] = new RunState.CardEntry
        {
            InstanceId = kukriCore.InstanceId,
            TemplateId = Guid.Parse(KukriTemplateId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Gold,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_2,
            CoreCard = kukriCore,
        };

        // 序列化为含旧借壳 TemplateId 的快照 JSON
        string legacyJson = RunSnapshotSerializer.Serialize(run);
        Assert.Contains(DepletedDeviceId, legacyJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(LegacySmallGainsId, legacyJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(LegacyPrismaticDonorId, legacyJson, StringComparison.OrdinalIgnoreCase);

        // 反序列化并生成 Resume 快照与事件：全部自定义卡与海克斯必须自动迁移为独立 UUIDv5
        var restored = RunSnapshotSerializer.Deserialize(legacyJson, overlayRepo);
        var stateSync = RunSnapshotSerializer.BuildResumeStateSyncSnapshot(restored);
        var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(restored);

        Guid expectedRepGuid = StandaloneCardIdentity.ResolveWireGuid("mirror-world:item_mirror_replicator");
        Guid expectedMirrorSkillGuid = StandaloneCardIdentity.ResolveWireGuid("mirror-world:skill_mirror_resonance");
        Guid expectedHexGuid = StandaloneCardIdentity.ResolveWireGuid(hexMeta.VisualBindingId);

        Assert.Equal(expectedRepGuid, restored.Cards["itm_legacy_rep"].TemplateId);
        Assert.Equal(expectedMirrorSkillGuid, restored.Cards["skl_legacy_mirror"].TemplateId);
        Assert.Equal(expectedHexGuid, restored.Cards["skl_legacy_hex"].TemplateId);
        Assert.Equal(Guid.Parse(KukriTemplateId), restored.Cards["itm_vanilla_kukri"].TemplateId);

        Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(restored.Cards["itm_legacy_rep"].TemplateId));
        Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(restored.Cards["skl_legacy_mirror"].TemplateId));
        Assert.True(StandaloneCardIdentity.IsRfc4122UuidV5(restored.Cards["skl_legacy_hex"].TemplateId));

        Assert.Equal(expectedRepGuid, stateSync.Cards.Single(c => c.InstanceId == "itm_legacy_rep").TemplateId);
        Assert.Equal(expectedMirrorSkillGuid, stateSync.Cards.Single(c => c.InstanceId == "skl_legacy_mirror").TemplateId);
        Assert.Equal(expectedHexGuid, stateSync.Cards.Single(c => c.InstanceId == "skl_legacy_hex").TemplateId);

        var spawnedByInst = resumeEvents
            .OfType<GameSimEventCardSpawned>()
            .ToDictionary(e => e.InstanceId, e => e.TemplateId, StringComparer.Ordinal);
        Assert.Equal(expectedRepGuid.ToString("D"), spawnedByInst["itm_legacy_rep"], ignoreCase: true);
        Assert.Equal(expectedMirrorSkillGuid.ToString("D"), spawnedByInst["skl_legacy_mirror"], ignoreCase: true);
        Assert.Equal(expectedHexGuid.ToString("D"), spawnedByInst["skl_legacy_hex"], ignoreCase: true);
        Assert.Equal(KukriTemplateId, spawnedByInst["itm_vanilla_kukri"], ignoreCase: true);
    }

    // ════════════════════════════════════════════════════════════════════════
    // 契约 6：DynamicGameDataOverlayBuilder 确定性 ZIP 字节一致 + 内容变动 ETag 与 DOS 时间戳必变
    // ════════════════════════════════════════════════════════════════════════

    [Fact]
    public void Contract6_DynamicGameDataOverlayBuilder_DeterministicZipBytes_AndContentChangeMutatesEtagAndTimestamp()
    {
        string tempDir = CreateTempDir("zs_contract6");
        try
        {
            ModPackage BuildDemoPkg(string titleZh, int damage) => new()
            {
                RootDirectory = tempDir,
                Manifest = new ModManifest
                {
                    Id = "zs-determ-mod",
                    Name = "确定性打包测试",
                    Version = "1.0.0",
                    Scope = "multiplayer-safe"
                },
                Cards =
                {
                    new CustomCardDefinition
                    {
                        CustomId = "zs-determ-mod:quantum_dagger",
                        Type = "Item",
                        Size = "Small",
                        StartingTier = "Bronze",
                        SpawningEligibility = "Always",
                        Heroes = [HeroNames.Vanessa],
                        Tags = ["Weapon"],
                        HiddenTags = ["Damage"],
                        TitleZh = titleZh,
                        DescZh = "用于校验确定性 ZIP 字节与 ETag 敏感度的测试短刃。",
                        ActiveTooltipsZh = ["造成 {attr.DamageAmount} 点伤害"],
                        Attributes = new Dictionary<string, double>
                        {
                            ["CooldownMax"] = 4000,
                            ["DamageAmount"] = damage,
                            ["BuyPrice"] = 2,
                            ["SellPrice"] = 1
                        }
                    }
                }
            };

            // 1. 相同内容在两个全新目录独立构建：ZIP 必须 100% 逐字节一致，ETag 与确定性 DOS 2s 时间戳一致
            var pkgA1 = BuildDemoPkg("量子短刃 v1", 15);
            var pkgA2 = BuildDemoPkg("量子短刃 v1", 15);

            var artA1 = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath, Path.Combine(tempDir, "cache_a1"), [pkgA1], Fx.Repo, Fx.Repo.Localization);
            var artA2 = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath, Path.Combine(tempDir, "cache_a2"), [pkgA2], Fx.Repo, Fx.Repo.Localization);

            Assert.Equal(artA1.Etag, artA2.Etag);
            Assert.Equal(artA1.BareSha256, artA2.BareSha256);
            Assert.Equal(artA1.CacheKeyHash, artA2.CacheKeyHash);
            Assert.Equal(artA1.EntryLastWriteTimeUtc, artA2.EntryLastWriteTimeUtc);
            Assert.Equal(0, artA1.EntryLastWriteTimeUtc.Second % 2); // DOS 2 秒严格对齐

            byte[] zipBytes1 = File.ReadAllBytes(artA1.ZipFilePath);
            byte[] zipBytes2 = File.ReadAllBytes(artA2.ZipFilePath);
            Assert.Equal(zipBytes1.Length, zipBytes2.Length);
            Assert.True(zipBytes1.AsSpan().SequenceEqual(zipBytes2), "同内容重复构建动态 GameData.db.zip 必须 100% 逐字节一致");

            // 2. 任意内容变更（改标题或数值）：ETag、SHA-256、CacheKeyHash 与确定性时间戳全部必须变化
            var pkgB = BuildDemoPkg("量子短刃 v2", 25);
            var artB = DynamicGameDataOverlayBuilder.EnsureBuiltOverlayZip(
                Fx.DbPath, Path.Combine(tempDir, "cache_b"), [pkgB], Fx.Repo, Fx.Repo.Localization);

            Assert.NotEqual(artA1.Etag, artB.Etag);
            Assert.NotEqual(artA1.BareSha256, artB.BareSha256);
            Assert.NotEqual(artA1.CacheKeyHash, artB.CacheKeyHash);
            Assert.NotEqual(artA1.EntryLastWriteTimeUtc, artB.EntryLastWriteTimeUtc);
            Assert.Equal(0, artB.EntryLastWriteTimeUtc.Second % 2);

            // 核实 ZIP 条目头实际落盘时间戳与元数据一致（避免 SQLite 4096B 页对齐导致同字节假跳过解压）
            using var zipA = ZipFile.OpenRead(artA1.ZipFilePath);
            using var zipB = ZipFile.OpenRead(artB.ZipFilePath);
            var entryA = zipA.GetEntry("GameData.db")!;
            var entryB = zipB.GetEntry("GameData.db")!;
            Assert.NotEqual(entryA.LastWriteTime, entryB.LastWriteTime);
        }
        finally
        {
            SafeDeleteDir(tempDir);
        }
    }
}
