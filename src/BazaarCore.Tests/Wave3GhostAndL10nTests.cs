using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 三期群反馈（#2719-#2724, B122）专项回归测试：
/// 1. 敌方 Temporary Art 占位卡面与幽灵镜像合规治理（ArtKey 占位/空值/.mat 拦截、资产白名单加载期与运行期过滤、
///    LoadFromDb 过滤、ToPlayerState 实化审计与 RunEngine 锁定预览幽灵复验）；
/// 2. PTR 新机制（管风琴 Pipe Organ 重做、音符 A–G SocketEffect 占位符与字面百分比、节奏 Tempo）100% 汉化覆盖与正则保真。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave3GhostAndL10nTests : IClassFixture<SharedGameDataFixture>
{
    private static readonly Regex PlaceholderRegex = new(@"\{[^{}]+\}", RegexOptions.Compiled);

    private readonly SharedGameDataFixture _fx;

    public Wave3GhostAndL10nTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    private static string Md5Hex(string text)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string CreateTempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bazaar_wave3_ghost_l10n_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    // ── 一、B122 幽灵镜像合规治理与防 Temporary Art 测试 ──────────────────────

    [Fact(DisplayName = "B122_ArtKeyAndTemplateCompliance_BlocksPlaceholderDebugAndNonWhitelist_AllowsValidPipeOrganAndNotes")]
    public void B122_ArtKeyAndTemplateCompliance_BlocksPlaceholderDebugAndNonWhitelist_AllowsValidPipeOrganAndNotes()
    {
        var repo = _fx.Repo;
        var validIds = _fx.ValidCardIds;

        // 1. ArtKey 占位/空值/过期 .mat 判定对齐原版 ItemVisualsController.GetCardMaterial 回退 Temporary Art 边界
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey(null));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey(""));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("Invalid"));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("Placeholder"));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("Icon_Skill_Placeholder.png"));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("TempArt2"));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("TempArt3.mat"));
        Assert.True(PvpGhostPool.IsInvalidOrPlaceholderArtKey("CF_L_DRA_ThePipes.mat"));
        Assert.False(PvpGhostPool.IsInvalidOrPlaceholderArtKey("03a0afb53e4751e4d9b440c93bbd3a06"));

        // 2. 真实 GameData.db 中的未发布空图/占位卡必须被严格拦截
        const string flamingBatonId = "ecdfef20-2c77-45b1-8afb-35cf2fdd3a40"; // Hero8 Never + 空 ArtKey
        const string smallTemplateId = "273b7c90-a4be-4226-b374-94a7c01f07d9"; // [SMALL ITEM TEMPLATE] + Placeholder
        const string debugKatanaId = "3dad7f2f-1a54-4d3a-8615-1ce8ed4dd543"; // [DEBUG] Katana 1
        var flamingBaton = repo.GetCard(flamingBatonId);
        var smallTemplate = repo.GetCard(smallTemplateId);
        var debugKatana = repo.GetCard(debugKatanaId);
        Assert.NotNull(flamingBaton);
        Assert.NotNull(smallTemplate);
        Assert.NotNull(debugKatana);

        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(flamingBaton, isExemptCustomOrSandbox: false, validIds));
        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(smallTemplate, isExemptCustomOrSandbox: false, validIds));
        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(debugKatana, isExemptCustomOrSandbox: false, validIds));
        // 即使未传白名单，空图/占位/DEBUG 也必须被拦截
        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(flamingBaton, isExemptCustomOrSandbox: false, validCardIds: null));
        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(smallTemplate, isExemptCustomOrSandbox: false, validCardIds: null));
        Assert.True(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(debugKatana, isExemptCustomOrSandbox: false, validCardIds: null));

        // 3. 合法物品（管风琴 Pipe Organ、Dooley 核心 GuidOnly）与官方音符 SocketEffect 正常放行
        const string pipeOrganId = "410dbcde-16e1-4b92-9e12-cc7b9fa90600";
        const string companionCoreId = "44366f1e-a46b-4b41-9bf7-a1dec75bb6d6";
        const string bNoteSocketId = "9d043620-fcd5-40d7-94c0-208d31480562";
        var pipeOrgan = repo.GetCard(pipeOrganId);
        var companionCore = repo.GetCard(companionCoreId);
        Assert.NotNull(pipeOrgan);
        Assert.NotNull(companionCore);
        Assert.False(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(pipeOrgan, isExemptCustomOrSandbox: false, validIds));
        Assert.False(PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(companionCore, isExemptCustomOrSandbox: false, validIds));

        var compliantHero8Board = new PvpGhostPool.GhostBoard
        {
            BoardId = "wave3_compliant_hero8",
            Day = 8,
            Hero = HeroNames.Hero8,
            Level = 8,
            HealthMax = 2800,
            Source = "real_firebazaar",
            Items =
            [
                new PvpGhostPool.GhostItem { Slot = 0, Width = 3, TemplateId = pipeOrganId, Tier = "Gold" },
            ],
            SocketEffects =
            [
                new PvpGhostPool.GhostSocketEffect { Slot = 0, TemplateId = bNoteSocketId, Tier = "Bronze" },
            ],
        };
        Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(compliantHero8Board, repo, validIds));

        // 4. 模拟老资源包客户端（白名单不含管风琴）：开启资产白名单后自动判为不合规并拒绝
        var oldClientWhitelist = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { companionCoreId };
        Assert.False(PvpGhostPool.IsGhostBoardCompliantStatic(compliantHero8Board, repo, oldClientWhitelist));

        // 5. 未知英雄与编排台 custom/sandbox 豁免语义
        var unknownHeroBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "wave3_future_hero",
            Day = 5,
            Hero = "UnreleasedHero99",
            Level = 5,
            HealthMax = 1500,
            Source = "real_firebazaar",
            Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 3, TemplateId = pipeOrganId, Tier = "Gold" }],
        };
        Assert.False(PvpGhostPool.IsGhostBoardCompliantStatic(unknownHeroBoard, repo, validIds));

        var customExemptBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "wave3_custom_exempt",
            Day = 5,
            Hero = HeroNames.Hero8,
            Level = 5,
            HealthMax = 1500,
            Source = "custom",
            Items = [new PvpGhostPool.GhostItem { Slot = 0, Width = 2, TemplateId = flamingBatonId, Tier = "Silver" }],
        };
        Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(customExemptBoard, repo, validIds));
    }

    [Fact(DisplayName = "B122_LoadFromDisk_WithValidCardIdsWhitelist_DropsPlaceholderAndNonWhitelistGhosts")]
    public void B122_LoadFromDisk_WithValidCardIdsWhitelist_DropsPlaceholderAndNonWhitelistGhosts()
    {
        string tempDir = CreateTempDir("disk_wl");
        try
        {
            const string pipeOrganId = "410dbcde-16e1-4b92-9e12-cc7b9fa90600";
            const string trumpetId = "794c2d7e-f6b0-45d5-ae2c-7e31899d962e";
            const string flamingBatonId = "ecdfef20-2c77-45b1-8afb-35cf2fdd3a40";
            const string missingTemplateId = "99999999-9999-9999-9999-999999999999";

            // 构造同目录资产白名单：仅收录 Trumpet 与 Pipe Organ，不含 Flaming Baton 与不存在模板
            File.WriteAllText(
                Path.Combine(tempDir, "valid_card_ids.json"),
                JsonSerializer.Serialize(new { valid_ids = new[] { trumpetId, pipeOrganId } }),
                Encoding.UTF8);

            object MakeBoard(string boardId, params (int slot, int w, string tid)[] items) => new
            {
                boardId,
                source = "real_firebazaar",
                day = 5,
                hero = "Hero8",
                level = 5,
                healthMax = 1500,
                wins = 3,
                losses = 1,
                unlockedSlotsMask = 1023,
                powerBucket = "Normal",
                estimatedWinRate = 0.55,
                items = items.Select(x => new { slot = x.slot, width = x.w, templateId = x.tid, tier = "Silver" }).ToArray(),
                skills = Array.Empty<object>(),
            };

            string[] lines =
            [
                // 合规镜像：10 格满盘，全在白名单中
                JsonSerializer.Serialize(MakeBoard("clean_hero8_1",
                    (0, 3, pipeOrganId), (3, 3, pipeOrganId), (6, 1, trumpetId), (7, 1, trumpetId))),
                // 脏镜像 1：混入空 ArtKey 的 Flaming Baton（不在白名单）
                JsonSerializer.Serialize(MakeBoard("dirty_placeholder_art",
                    (0, 3, pipeOrganId), (3, 2, flamingBatonId), (5, 3, pipeOrganId))),
                // 脏镜像 2：混入跨版本不存在模板
                JsonSerializer.Serialize(MakeBoard("dirty_unknown_tpl",
                    (0, 3, pipeOrganId), (3, 2, missingTemplateId), (5, 3, pipeOrganId))),
            ];
            File.WriteAllLines(Path.Combine(tempDir, "ghost_pool_balanced.jsonl"), lines, Encoding.UTF8);

            using var pool = PvpGhostPool.Load(tempDir);
            Assert.True(pool.WhitelistEnabled);
            Assert.Equal(2, pool.ValidCardIdsCount);
            Assert.Equal(1, pool.Count);

            var picked = pool.PickOpponent(5, 3, 1, new Random(42), _fx.Repo);
            Assert.Equal("clean_hero8_1", picked.BoardId);

            var audit = pool.RunAssetComplianceAudit(_fx.Repo);
            Assert.Equal(1, audit.ScannedBoards);
            Assert.Equal(1, audit.CompliantBoards);
            Assert.Equal(0, audit.RejectedBoards);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(DisplayName = "B122_PickOpponentAndToPlayerState_FiltersPlaceholderItemsAndRecordsAudit")]
    public void B122_PickOpponentAndToPlayerState_FiltersPlaceholderItemsAndRecordsAudit()
    {
        var repo = _fx.Repo;
        const string pipeOrganId = "410dbcde-16e1-4b92-9e12-cc7b9fa90600";
        const string trumpetId = "794c2d7e-f6b0-45d5-ae2c-7e31899d962e";
        const string flamingBatonId = "ecdfef20-2c77-45b1-8afb-35cf2fdd3a40";

        // 1. ToPlayerState 面对直接传入的含空图占位物品非豁免镜像时，必须剔除占位物品并记入审计
        var dirtyBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "wave3_to_ps_dirty",
            Day = 6,
            Hero = HeroNames.Hero8,
            Level = 6,
            HealthMax = 1800,
            Source = "real_firebazaar",
            Items =
            [
                new PvpGhostPool.GhostItem { Slot = 0, Width = 3, TemplateId = pipeOrganId, Tier = "Gold" },
                new PvpGhostPool.GhostItem { Slot = 3, Width = 2, TemplateId = flamingBatonId, Tier = "Silver" },
            ],
        };
        var collector = new PvpGhostPool.GhostSanitizationAuditCollector();
        var ps = PvpGhostPool.ToPlayerState(dirtyBoard, repo, currentGameDataHash: "", auditCollector: collector);
        var remaining = Assert.Single(ps.Hand.Cards);
        Assert.Equal(pipeOrganId, remaining.Template.Id);
        var summary = collector.BuildSummary();
        Assert.True(summary.CountsByReason.GetValueOrDefault("blocked_placeholder_or_invalid_art_item") >= 1);

        // 2. PickOpponent 在存在坏镜像（无白名单依赖的空 ArtKey 占位卡）与干净镜像混合池中，100% 拒绝坏镜像仅返回干净镜像
        string tempDir = CreateTempDir("pick_reject");
        try
        {
            // 故意不放 valid_card_ids.json，验证仅凭 GameDataRepository 自身的 ArtKey/占位校验也能精准拦下 Flaming Baton
            object MakeBoard(string boardId, params (int slot, int w, string tid)[] items) => new
            {
                boardId,
                source = "real_firebazaar",
                day = 6,
                hero = "Hero8",
                level = 6,
                healthMax = 1800,
                wins = 4,
                losses = 1,
                unlockedSlotsMask = 1023,
                powerBucket = "Normal",
                estimatedWinRate = 0.6,
                items = items.Select(x => new { slot = x.slot, width = x.w, templateId = x.tid, tier = "Gold" }).ToArray(),
                skills = Array.Empty<object>(),
            };
            File.WriteAllLines(
                Path.Combine(tempDir, "ghost_pool_balanced.jsonl"),
                [
                    JsonSerializer.Serialize(MakeBoard("dirty_flaming_baton_a", (0, 3, pipeOrganId), (3, 2, flamingBatonId), (5, 3, pipeOrganId))),
                    JsonSerializer.Serialize(MakeBoard("dirty_flaming_baton_b", (0, 2, flamingBatonId), (2, 3, pipeOrganId), (5, 3, pipeOrganId))),
                    JsonSerializer.Serialize(MakeBoard("clean_pipe_trumpet", (0, 3, pipeOrganId), (3, 3, pipeOrganId), (6, 1, trumpetId), (7, 1, trumpetId))),
                ],
                Encoding.UTF8);

            using var pool = PvpGhostPool.Load(tempDir);
            Assert.Equal(3, pool.Count);

            var rng = new Random(20261213);
            for (int i = 0; i < 20; i++)
            {
                var picked = pool.PickOpponent(6, 4, 1, rng, repo);
                Assert.Equal("clean_pipe_trumpet", picked.BoardId);
            }
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(DisplayName = "B122_RunEngine_PendingPvpGhost_RevalidatesAndReplacesNonCompliantPlaceholderGhost")]
    public void B122_RunEngine_PendingPvpGhost_RevalidatesAndReplacesNonCompliantPlaceholderGhost()
    {
        const string pipeOrganId = "410dbcde-16e1-4b92-9e12-cc7b9fa90600";
        const string trumpetId = "794c2d7e-f6b0-45d5-ae2c-7e31899d962e";
        const string flamingBatonId = "ecdfef20-2c77-45b1-8afb-35cf2fdd3a40";

        string tempDir = CreateTempDir("runengine_revalidate");
        try
        {
            File.WriteAllLines(
                Path.Combine(tempDir, "ghost_pool_balanced.jsonl"),
                [
                    JsonSerializer.Serialize(new
                    {
                        boardId = "clean_replacement_d5",
                        source = "real_firebazaar",
                        day = 5,
                        hero = "Hero8",
                        level = 5,
                        healthMax = 1500,
                        wins = 3,
                        losses = 1,
                        unlockedSlotsMask = 1023,
                        powerBucket = "Normal",
                        estimatedWinRate = 0.5,
                        items = new object[]
                        {
                            new { slot = 0, width = 3, templateId = pipeOrganId, tier = "Gold" },
                            new { slot = 3, width = 3, templateId = pipeOrganId, tier = "Gold" },
                            new { slot = 6, width = 1, templateId = trumpetId, tier = "Gold" },
                            new { slot = 7, width = 1, templateId = trumpetId, tier = "Gold" },
                        },
                        skills = Array.Empty<object>(),
                    }),
                ],
                Encoding.UTF8);

            using var ghosts = PvpGhostPool.Load(tempDir);
            var run = new RunState
            {
                RunId = "wave3_pending_revalidate",
                GameModeId = _fx.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                RngSeed = 20261213,
            };

            var engine = new RunEngine(run, _fx.Pool, _fx.CreateMonstersCopy(), _fx.LevelUps, _fx.Mode, _fx.Repo, ghosts);
            engine.StartRun();
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 5000);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
            Assert.Null(engine.Handle(new CheatCommand { Args = ["day", "5"] }).Error);
            Assert.Null(engine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);

            PvpGhostPool.GhostBoard MakeDirtyGhost(string boardId) => new()
            {
                BoardId = boardId,
                Day = 5,
                Hero = HeroNames.Hero8,
                Level = 5,
                HealthMax = 1500,
                Wins = 3,
                PoolPartition = PvpGhostPool.StandardPartition,
                Source = "real_firebazaar",
                Items =
                [
                    new PvpGhostPool.GhostItem { Slot = 0, Width = 2, TemplateId = flamingBatonId, Tier = "Silver" },
                    new PvpGhostPool.GhostItem { Slot = 2, Width = 3, TemplateId = pipeOrganId, Tier = "Gold" },
                ],
            };

            // 1. 模拟 Hour 6 预览锁板前残留含空 ArtKey 占位卡（Flaming Baton）的脏 PendingPvpGhost：deal 时必须自动废弃并重抽合规镜像
            run.PendingPvpGhost = MakeDirtyGhost("stale_dirty_preview_ghost");
            Assert.Null(engine.Handle(new CheatCommand { Args = ["deal"] }).Error);
            Assert.NotNull(run.PendingPvpGhost);
            Assert.Equal("clean_replacement_d5", run.PendingPvpGhost!.BoardId);

            // 2. 模拟开战前再次存在历史存档残留脏锁板：点击 PvP 遭遇进战时 RunEngine 必须再次复验拦截并替换为合规镜像
            run.PendingPvpGhost = MakeDirtyGhost("stale_dirty_combat_ghost");
            string pvpEncId = run.SelectionSet.Single(id => run.Cards[id].Type == ECardType.PvpEncounter);
            var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpEncId) });
            Assert.Null(pvpOut.Error);
            Assert.NotNull(pvpOut.CombatSpawnSim);

            var oppTemplateIds = pvpOut.CombatSpawnSim!.Events
                .OfType<GameSimEventCardSpawned>()
                .Where(e => e.CombatantId == ECombatantId.Opponent)
                .Select(e => e.TemplateId ?? string.Empty)
                .ToList();
            Assert.DoesNotContain(flamingBatonId, oppTemplateIds, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(pipeOrganId, oppTemplateIds, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(trumpetId, oppTemplateIds, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            CleanupDir(tempDir);
        }
    }

    [Fact(DisplayName = "B122_RealDistGhostPool_PassesAssetWhitelistAndComplianceAudit_ZeroRejected")]
    public void B122_RealDistGhostPool_PassesAssetWhitelistAndComplianceAudit_ZeroRejected()
    {
        var ghosts = _fx.Ghosts;
        Assert.True(ghosts.Count >= 25000, $"真实底库样本数过低: {ghosts.Count}");
        Assert.True(ghosts.WhitelistEnabled, "从 dist/data 加载真实幽灵池时应自动启用同目录 valid_card_ids.json 白名单");
        Assert.True(ghosts.ValidCardIdsCount >= 3000, $"白名单规模异常: {ghosts.ValidCardIdsCount}");

        var audit = ghosts.RunAssetComplianceAudit(_fx.Repo, _fx.ValidCardIds);
        Assert.Equal(ghosts.Count, audit.ScannedBoards);
        Assert.Equal(ghosts.Count, audit.CompliantBoards);
        Assert.Equal(0, audit.RejectedBoards);
    }

    // ── 二、PTR 新机制（管风琴 / 节奏 / 音符 A–G）100% 汉化覆盖与正则保真测试 ──

    [Fact(DisplayName = "Wave3L10n_OverlayHashOverrides_CoverPipeOrganPtrRework_AllNotesAtoG_AndTempo")]
    public void Wave3L10n_OverlayHashOverrides_CoverPipeOrganPtrRework_AllNotesAtoG_AndTempo()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string trackedPath = Path.Combine(repoRoot, "tools", "data", "custom_zh_overlay.json");
        string distPath = Path.Combine(repoRoot, "dist", "data", "translations", "custom_zh_overlay.json");

        Assert.True(File.Exists(trackedPath));
        Assert.True(File.Exists(distPath));

        using var trackedDoc = JsonDocument.Parse(File.ReadAllText(trackedPath, Encoding.UTF8));
        using var distDoc = JsonDocument.Parse(File.ReadAllText(distPath, Encoding.UTF8));
        Assert.Equal(
            trackedDoc.RootElement.GetProperty("sha256").GetString(),
            distDoc.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(
            trackedDoc.RootElement.GetProperty("revision").GetString(),
            distDoc.RootElement.GetProperty("revision").GetString());

        (string En, string ExpectedSubstr)[] requiredEntries =
        [
            // 截图 M37F8F4A7CFF0.jpg：管风琴（Pipe Organ）原版 + PTR 重做全占位符变体
            ("Pipe Organ", "管风琴"),
            ("When you use another Instrument or Tempo item, Charge this {ability.2} second(s)", "使用其他乐器或节奏物品时，充能此物品{ability.2}秒"),
            ("When you spend Tempo, Charge this {ability.0} second(s) and this gains +{ability.1}", "消耗节奏时，充能此物品{ability.0}秒且此物品获得+{ability.1}"),
            ("When you spend Tempo, Charge this {ability.1} second(s) and this gains +{ability.2}", "消耗节奏时，充能此物品{ability.1}秒且此物品获得+{ability.2}"),
            ("When you spend Tempo, Charge this {ability.2} second(s) and this gains +{ability.3}", "消耗节奏时，充能此物品{ability.2}秒且此物品获得+{ability.3}"),
            ("When you spend Tempo, Charge this {ability.1} second(s) and this gains +{ability.2} Burn", "消耗节奏时，充能此物品{ability.1}秒且此物品获得+{ability.2}灼烧"),
            // 截图 M37F8F4A7CFF0.jpg：左侧关键词栏 音符 B (灼烧) 英文原文 + 全部音符 A–G（占位符版 + 字面百分比版）
            ("A Note (Weapon)", "音符 A（武器）"),
            ("B Note (Burn)", "音符 B（灼烧）"),
            ("C Note (Slow)", "音符 C（减速）"),
            ("D Note (Shield)", "音符 D（护盾）"),
            ("E Note (Heal or Regen)", "音符 E（治疗或生命再生）"),
            ("F Note (Haste)", "音符 F（加速）"),
            ("G Note (Tempo)", "音符 G（节奏）"),
            ("The Weapon here has its cooldown reduced by {aura.0}%", "此处的武器冷却时间缩短{aura.0}%"),
            ("The Burn item here has its cooldown reduced by {aura.0}%", "此处的灼烧物品冷却时间缩短{aura.0}%"),
            ("The Burn item here has its cooldown reduced by 10%", "此处的灼烧物品冷却时间缩短10%"),
            ("The Slow item here has its cooldown reduced by 10%", "此处的减速物品冷却时间缩短10%"),
            ("The Shield item here has its cooldown reduced by 10%", "此处的护盾物品冷却时间缩短10%"),
            ("The Heal or Regen item here has its cooldown reduced by 10%", "此处的治疗或生命再生物品冷却时间缩短10%"),
            ("The Haste item here has its cooldown reduced by 10%", "此处的加速物品冷却时间缩短10%"),
            ("The Tempo item here has its cooldown reduced by 10%", "此处的节奏物品冷却时间缩短10%"),
            // Tempo 节奏关键词与 Hero8 核心消耗节奏词条
            ("Tempo", "节奏"),
            ("You gain 1 Tempo per second. Tempo can be spent by items and skills for bonus effects.", "你每秒获得1点节奏"),
            ("When you spend Tempo, Haste an item {ability.0} second(s)", "消耗节奏时，加速一件物品{ability.0}秒"),
            ("When you spend Tempo, reduce the cooldowns of adjacent items by {ability.0}%", "消耗节奏时，相邻物品冷却时间缩短{ability.0}%"),
            ("When you spend Tempo, this and adjacent items gain {ability.3}% Crit Chance", "消耗节奏时，此物品及相邻物品获得+{ability.3}%暴击率"),
        ];

        foreach (var doc in new[] { trackedDoc, distDoc })
        {
            var hashes = doc.RootElement.GetProperty("hashOverrides");
            foreach (var (en, expected) in requiredEntries)
            {
                string key = Md5Hex(en);
                Assert.True(hashes.TryGetProperty(key, out var zhProp), $"外挂词典缺少条目: {en} (md5={key})");
                string zh = zhProp.GetString() ?? string.Empty;
                Assert.Contains(expected, zh, StringComparison.Ordinal);

                // 校验占位符 100% 严格保真
                var enPh = PlaceholderRegex.Matches(en).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var zhPh = PlaceholderRegex.Matches(zh).Select(m => m.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                Assert.Equal(enPh, zhPh);
            }
        }
    }

    [Fact(DisplayName = "Wave3L10n_UiRegexOverrides_SafelyTranslatePtrPipeOrganAndAllNotesAtoG")]
    public void Wave3L10n_UiRegexOverrides_SafelyTranslatePtrPipeOrganAndAllNotesAtoG()
    {
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        string distPath = Path.Combine(repoRoot, "dist", "data", "translations", "custom_zh_overlay.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(distPath, Encoding.UTF8));

        var globalRules = new List<(string Id, Regex Pattern, string Replacement)>();
        foreach (var rule in doc.RootElement.GetProperty("uiRegexOverrides").EnumerateArray())
        {
            if (rule.TryGetProperty("scope", out var scopeEl) && scopeEl.ValueKind == JsonValueKind.Array && scopeEl.GetArrayLength() > 0)
                continue;
            string id = rule.GetProperty("id").GetString()!;
            string pat = rule.GetProperty("pattern").GetString()!;
            string rep = rule.GetProperty("replacement").GetString()!;
            globalRules.Add((id, new Regex(pat, RegexOptions.Compiled), rep));
        }

        string? ApplyGlobalRegex(string input)
        {
            foreach (var (_, rx, rep) in globalRules)
            {
                if (rx.IsMatch(input))
                    return rx.Replace(input, rep);
            }
            return null;
        }

        // 覆盖截图 M37F8F4A7CFF0.jpg 渲染态与未渲染占位符态
        Assert.Equal(
            "消耗节奏时，充能此物品1秒且此物品获得+12",
            ApplyGlobalRegex("When you spend Tempo, Charge this 1 second(s) and this gains +12"));
        Assert.Equal(
            "消耗节奏时，充能此物品{ability.4}秒且此物品获得+{ability.5}",
            ApplyGlobalRegex("When you spend Tempo, Charge this {ability.4} second(s) and this gains +{ability.5}"));
        Assert.Equal(
            "消耗节奏时，充能此物品2秒且此物品获得+15灼烧",
            ApplyGlobalRegex("When you spend Tempo, Charge this 2 seconds and this gains +15 Burn"));

        Assert.Equal(
            "此处的武器冷却时间缩短10%",
            ApplyGlobalRegex("The Weapon here has its cooldown reduced by 10%"));
        Assert.Equal(
            "此处的灼烧物品冷却时间缩短10%",
            ApplyGlobalRegex("The Burn item here has its cooldown reduced by 10%"));
        Assert.Equal(
            "此处的减速物品冷却时间缩短15%",
            ApplyGlobalRegex("The Slow item here has its Cooldown reduced by 15%"));
        Assert.Equal(
            "此处的护盾物品冷却时间缩短{aura.2}%",
            ApplyGlobalRegex("The Shield item here has its cooldown reduced by {aura.2}%"));
        Assert.Equal(
            "此处的治疗或生命再生物品冷却时间缩短20%",
            ApplyGlobalRegex("The Heal or Regen item here has its cooldown reduced by 20%"));
        Assert.Equal(
            "此处的加速物品冷却时间缩短25%",
            ApplyGlobalRegex("The Haste item here has its cooldown reduced by 25%"));
        Assert.Equal(
            "此处的节奏物品冷却时间缩短{aura.0}%",
            ApplyGlobalRegex("The Tempo item here has its cooldown reduced by {aura.0}%"));
    }
}
