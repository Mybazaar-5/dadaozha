using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Data;

namespace BazaarCore.Tests;

/// <summary>
/// BUG-N03（Wave 17.6）红→绿行为单测：
/// 1. PvpGhostPool.Load 自动探测并原子流式解压同级/上级 ghost_pool_balanced.jsonl.gz（含旧 .jsonl 过期刷新与防重复解压）；
/// 2. 所有组合无尽分区（hextech+endless / multi_enchant+endless / mod:xxx+endless_tower / hist:xxx+endless_tower 等）在 Day 11+ 走 BuildScaledEndlessGhost 强化，且不误伤普通分区；
/// 3. 空池 Day 13 动态兜底不再生成 3 装 0 技能 4500 血脆皮，填满 8~10 格合规装备、配基础战斗技能，且无尽缩放 SourceDay 不锁死 1.0x；
/// 4. PC Hub（OssOnlineUpdateService.ApplyDeltaUpdateAsync 与 StandaloneServerHost 启动前自检）下载/检测 ghost_pool_balanced.jsonl.gz 后自动原子解压至 data\ghost_pool_balanced.jsonl。
/// </summary>
public sealed class Wave176_GhostPoolEndlessAndGzipTests
    : IClassFixture<SharedGameDataFixture>, IClassFixture<BazaarHubExecutableFixture>
{
    private readonly SharedGameDataFixture _fx;
    private readonly BazaarHubExecutableFixture _hubFx;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public Wave176_GhostPoolEndlessAndGzipTests(
        SharedGameDataFixture fx,
        BazaarHubExecutableFixture hubFx)
    {
        _fx = fx;
        _hubFx = hubFx;
    }

    private string BuildSampleGhostJsonLine(string boardId, int day = 10, int healthMax = 4500, string powerBucket = "Strong")
    {
        var items = _fx.Repo
            .GetSpawnableItemsForHero(HeroNames.Vanessa)
            .Where(c => c.CardSize != CardSize.Large
                && !PvpGhostPool.IsBlockedOrPlaceholderGhostItemTemplate(c, isExemptCustomOrSandbox: false, validCardIds: _fx.ValidCardIds))
            .ToList();
        Assert.True(items.Count >= 10, "应能从 GameData.db 选出至少 10 件合法 Vanessa 物品");

        var ghostItems = new List<PvpGhostPool.GhostItem>();
        int slot = 0;
        foreach (var tpl in items)
        {
            int w = tpl.CardSize == CardSize.Medium ? 2 : 1;
            if (slot + w > 10) continue;
            ghostItems.Add(new PvpGhostPool.GhostItem
            {
                Slot = slot,
                Width = w,
                TemplateId = tpl.Id,
                InternalName = tpl.InternalName,
                Tier = "Bronze",
                Enchantment = null,
            });
            slot += w;
            if (slot >= 9) break;
        }
        Assert.True(slot >= 8, $"测试种子应占满至少 8 格以满足 IsCleanStaticGhostForLoad，实际={slot}");

        var board = new PvpGhostPool.GhostBoard
        {
            BoardId = boardId,
            Day = day,
            Hero = HeroNames.Vanessa,
            Level = Math.Max(day, 10),
            HealthMax = healthMax,
            Prestige = 20,
            Wins = Math.Max(0, day - 1),
            Losses = 0,
            UnlockedSlotsMask = 1023,
            PowerBucket = powerBucket,
            EstimatedWinRate = 0.72,
            Source = "test_seed",
            PoolPartition = PvpGhostPool.StandardPartition,
            Items = ghostItems,
            Skills = new List<PvpGhostPool.GhostSkill>(),
        };
        return JsonSerializer.Serialize(board);
    }

    private static byte[] GzipUtf8(string content)
    {
        byte[] raw = Utf8NoBom.GetBytes(content);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static void AssertSlotsValidAndNonOverlapping(PvpGhostPool.GhostBoard ghost, int minAllowedSlot, int maxAllowedSlot)
    {
        var occupied = new bool[10];
        foreach (var item in ghost.Items)
        {
            Assert.True(item.Width >= 1 && item.Width <= 3, $"非法物品宽度: {item.Width}");
            Assert.InRange(item.Slot, minAllowedSlot, maxAllowedSlot);
            Assert.InRange(item.Slot + item.Width - 1, minAllowedSlot, maxAllowedSlot);
            for (int s = item.Slot; s < item.Slot + item.Width; s++)
            {
                Assert.False(occupied[s], $"槽位 {s} 出现重叠（BoardId={ghost.BoardId}）");
                occupied[s] = true;
            }
        }
    }

    [Fact]
    public void PvpGhostPool_Load_AutoDecompressesParentDirectoryJsonlGz_AndRefreshesStaleJsonl()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"w176_ghost_gz_{Guid.NewGuid():N}");
        string dataDir = Path.Combine(sandbox, "data");
        Directory.CreateDirectory(dataDir);
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);

            // 放入精选无尽战斗技能文件，确保 EndlessTiers 同步加载
            string srcSkills = Path.Combine(_fx.DataDir, "endless_combat_skills.json");
            if (File.Exists(srcSkills))
                File.Copy(srcSkills, Path.Combine(dataDir, "endless_combat_skills.json"), overwrite: true);

            // 1) 仅在上级包根目录放置 ghost_pool_balanced.jsonl.gz，data/ghost_pool_balanced.jsonl 缺失
            string line1 = BuildSampleGhostJsonLine("w176_gz_parent_probe_d10", day: 10);
            string parentGzPath = Path.Combine(sandbox, "ghost_pool_balanced.jsonl.gz");
            File.WriteAllBytes(parentGzPath, GzipUtf8(line1 + "\n"));
            DateTime t1 = DateTime.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(parentGzPath, t1);

            string targetJsonlPath = Path.Combine(dataDir, "ghost_pool_balanced.jsonl");
            Assert.False(File.Exists(targetJsonlPath));

            using (var pool = PvpGhostPool.Load(dataDir))
            {
                Assert.True(File.Exists(targetJsonlPath), "PvpGhostPool.Load 应自动将上级 ghost_pool_balanced.jsonl.gz 原子解压到 data/ghost_pool_balanced.jsonl");
                Assert.True(File.Exists(parentGzPath), "解压后必须保留原 .jsonl.gz，防止在线更新反复重下");
                Assert.Equal(1, pool.Count);
                if (File.Exists(srcSkills))
                    Assert.True(pool.EndlessTiers.CombatSkillCount > 0, "EndlessTiers 应正常加载无尽精选战斗技能库");

                var picked = pool.PickOpponent(10, 6, 1, new Random(11), _fx.Repo, includeCustomRuleGhosts: false, poolPartition: "standard");
                Assert.Equal("w176_gz_parent_probe_d10", picked.BoardId);
            }

            // 2) 当同级 data/ghost_pool_balanced.jsonl.gz 比现有 .jsonl 更新时，自动原子覆盖刷新
            string line2A = BuildSampleGhostJsonLine("w176_gz_updated_a_d10", day: 10);
            string line2B = BuildSampleGhostJsonLine("w176_gz_updated_b_d10", day: 10);
            string dataGzPath = Path.Combine(dataDir, "ghost_pool_balanced.jsonl.gz");
            File.WriteAllBytes(dataGzPath, GzipUtf8(line2A + "\n" + line2B + "\n"));
            DateTime t2 = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(dataGzPath, t2);

            using (var refreshed = PvpGhostPool.Load(dataDir))
            {
                Assert.Equal(2, refreshed.Count);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PvpGhostPool_PickOpponent_CompositeEndlessPartitions_Day11Plus_ScaleViaEndlessBuilder()
    {
        string sandbox = Path.Combine(Path.GetTempPath(), $"w176_composite_endless_{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandbox);
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_GHOSTS");
        try
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", null);

            string srcSkills = Path.Combine(_fx.DataDir, "endless_combat_skills.json");
            Assert.True(File.Exists(srcSkills), $"缺少测试所需 endless_combat_skills.json: {srcSkills}");
            File.Copy(srcSkills, Path.Combine(sandbox, "endless_combat_skills.json"), overwrite: true);

            var seedLines = Enumerable.Range(1, 10)
                .Select(i => BuildSampleGhostJsonLine($"w176_std_strong_d10_{i}", day: 10, healthMax: 4500, powerBucket: "Strong"))
                .ToList();
            File.WriteAllLines(Path.Combine(sandbox, "ghost_pool_balanced.jsonl"), seedLines, Utf8NoBom);

            using var pool = PvpGhostPool.Load(sandbox);
            Assert.Equal(10, pool.Count);

            string[] compositeEndlessPartitions =
            [
                "endless_tower",
                "hextech+endless",
                "multi_enchant+endless",
                "tiny_world+endless",
                "mod:deadbeef1234+endless_tower",
                "hist:v13_0+endless_tower",
                "mod:deadbeef1234+hist:v13_0+hextech+endless",
            ];

            foreach (string part in compositeEndlessPartitions)
            {
                var opp = pool.PickOpponent(
                    day: 13,
                    playerWins: 10,
                    playerLosses: 0,
                    rng: new Random(101),
                    repo: _fx.Repo,
                    includeCustomRuleGhosts: true,
                    poolPartition: part);

                Assert.True(
                    opp.BoardId.StartsWith("endless_d13_", StringComparison.OrdinalIgnoreCase),
                    $"组合无尽分区 '{part}' 在 Day 13 必须走 BuildScaledEndlessGhost，实际 BoardId={opp.BoardId}");
                Assert.Equal(13, opp.TargetDay);
                Assert.Equal(10, opp.EffectiveSourceDay);
                Assert.Equal("MetaBoss", opp.PowerBucket);
                Assert.True(opp.Skills.Count >= 3, $"组合无尽分区 '{part}' 应补发无尽精选战斗技能，实际={opp.Skills.Count}");
                Assert.Contains(opp.Items, it => !string.IsNullOrWhiteSpace(it.Enchantment));
                foreach (var it in opp.Items)
                {
                    var tpl = _fx.Repo.GetCard(it.TemplateId);
                    var expectedMin = tpl != null
                        ? SpawnQueryEngine.ClampToSupportedTier(tpl, CardTier.Diamond)
                        : CardTier.Diamond;
                    Assert.True(
                        TierHelper.ParseTier(it.Tier) >= expectedMin,
                        $"组合无尽分区 '{part}' 物品 {it.InternalName} 应升阶至至少 {expectedMin}，实际 {it.Tier}");
                }
            }

            // 非无尽分区绝不能被误判为无尽强化
            string[] nonEndlessPartitions =
            [
                "standard",
                "hextech",
                "multi_enchant",
                "mod:deadbeef1234",
                "hist:endless_patch",
            ];
            foreach (string part in nonEndlessPartitions)
            {
                var opp = pool.PickOpponent(
                    day: 13,
                    playerWins: 8,
                    playerLosses: 1,
                    rng: new Random(202),
                    repo: _fx.Repo,
                    includeCustomRuleGhosts: !string.Equals(part, "standard", StringComparison.OrdinalIgnoreCase),
                    poolPartition: part);

                Assert.False(
                    opp.BoardId.StartsWith("endless_d13_", StringComparison.OrdinalIgnoreCase),
                    $"非无尽分区 '{part}' 不得误走无尽强化（BoardId={opp.BoardId}）");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_GHOSTS", prevEnv);
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PvpGhostPool_EmptyPool_Day13Fallback_FullBoardWithSkillsAndNonLockedRelativeScaling()
    {
        using var emptyPool = new PvpGhostPool();
        int[] seeds = [7, 42, 99];

        // 1) 无尽 Day 13 空池兜底（纯无尽 + 组合无尽）
        foreach (string part in new[] { "endless_tower", "hextech+endless" })
        {
            foreach (int seed in seeds)
            {
                var opp = emptyPool.PickOpponent(
                    day: 13,
                    playerWins: 9,
                    playerLosses: 2,
                    rng: new Random(seed),
                    repo: _fx.Repo,
                    includeCustomRuleGhosts: true,
                    poolPartition: part);

                Assert.True(
                    opp.BoardId.StartsWith("endless_d13_", StringComparison.OrdinalIgnoreCase),
                    $"空池无尽分区 '{part}' 仍应经无尽强化构造，实际 BoardId={opp.BoardId}");

                int totalWidth = opp.Items.Sum(i => i.Width);
                Assert.InRange(totalWidth, 8, 10);
                AssertSlotsValidAndNonOverlapping(opp, 0, 9);
                Assert.True(opp.Skills.Count >= 3, $"空池 Day 13 无尽兜底不应 0 技能，实际={opp.Skills.Count}");

                Assert.True(
                    opp.EffectiveSourceDay <= 10,
                    $"无尽兜底盘面 SourceDay 必须为基准天(<=10)以解除 ComputeRelativeScaling 1.0x 锁死，实际 SourceDay={opp.EffectiveSourceDay}");

                var rel = EndlessTowerScaler.ComputeRelativeScaling(opp.EffectiveSourceDay, 13);
                Assert.True(rel.HealthMultiplier > 1.5, $"Day 13 相对血量倍率不应锁死 1.0x，实际={rel.HealthMultiplier}");
                int effectiveHp = (int)Math.Round(opp.HealthMax * rel.HealthMultiplier);
                Assert.True(effectiveHp >= 6500, $"Day 13 无尽兜底战时有效血量不应停留在 4500 脆皮，实际={effectiveHp}（base={opp.HealthMax}, mult={rel.HealthMultiplier}）");
                Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(opp, _fx.Repo), "空池兜底镜像必须 100% 通过合规校验");
            }
        }

        // 2) 标准分区 Day 13 空池兜底同样填满 8~10 格、配基础技能与合理中位数血量
        var stdDay13 = emptyPool.PickOpponent(
            day: 13,
            playerWins: 8,
            playerLosses: 2,
            rng: new Random(42),
            repo: _fx.Repo,
            includeCustomRuleGhosts: false,
            poolPartition: "standard");
        Assert.InRange(stdDay13.Items.Sum(i => i.Width), 8, 10);
        AssertSlotsValidAndNonOverlapping(stdDay13, 0, 9);
        Assert.True(stdDay13.Skills.Count >= 3, $"标准 Day 13 兜底应具基础技能，实际={stdDay13.Skills.Count}");
        Assert.True(stdDay13.HealthMax >= 6000, $"标准 Day 13 兜底血量不应停留在 4500，实际={stdDay13.HealthMax}");
        Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(stdDay13, _fx.Repo));

        // 3) Day 1 兜底保持官方前期约束（300 血、严格落于中间 3..6 槽）
        var stdDay1 = emptyPool.PickOpponent(
            day: 1,
            playerWins: 0,
            playerLosses: 0,
            rng: new Random(7),
            repo: _fx.Repo,
            includeCustomRuleGhosts: false,
            poolPartition: "standard");
        Assert.Equal(GameDefaults.StartingHealth, stdDay1.HealthMax);
        Assert.NotEmpty(stdDay1.Items);
        AssertSlotsValidAndNonOverlapping(stdDay1, 3, 6);
        Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(stdDay1, _fx.Repo));
    }

    [Fact]
    public async Task BazaarHub_OssOnlineUpdateAndStandaloneHost_AutoDecompressGhostPoolJsonlGz()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string hubDll = Path.ChangeExtension(_hubFx.HubExePath, ".dll");
        Assert.True(File.Exists(hubDll), $"未找到 BazaarHub.dll：{hubDll}");
        var alc = new AssemblyLoadContext($"Wave176_Hub_{Guid.NewGuid():N}", isCollectible: true);

        string sandbox = Path.Combine(Path.GetTempPath(), $"w176_hub_gz_{Guid.NewGuid():N}");
        string hubDir = Path.Combine(sandbox, "BazaarHub");
        string serverDir = Path.Combine(sandbox, "server");
        string dataDir = Path.Combine(sandbox, "data");
        Directory.CreateDirectory(hubDir);
        Directory.CreateDirectory(serverDir);
        Directory.CreateDirectory(dataDir);

        try
        {
            using var dllStream = new MemoryStream(File.ReadAllBytes(hubDll));
            Assembly hubAsm = alc.LoadFromStream(dllStream);
            string rawJsonl = BuildSampleGhostJsonLine("w176_hub_ota_d10", day: 10) + "\n";
            byte[] gzBytes = GzipUtf8(rawJsonl);
            string gzSha = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();

            // 1) OssOnlineUpdateService.ApplyDeltaUpdateAsync 下载 ghost_pool_balanced.jsonl.gz 后必须自动原子解压到 data\ghost_pool_balanced.jsonl
            Type ossServiceType = hubAsm.GetType("BazaarHub.Services.OssOnlineUpdateService", throwOnError: true)!;
            Type checkResultType = hubAsm.GetType("BazaarHub.Services.OssUpdateCheckResult", throwOnError: true)!;
            Type entryType = hubAsm.GetType("BazaarHub.Services.OssDeltaFileEntry", throwOnError: true)!;

            using var fakeHandler = new StaticBytesHttpHandler(gzBytes);
            using var httpClient = new HttpClient(fakeHandler);
            using var ossService = (IDisposable)Activator.CreateInstance(ossServiceType, httpClient)!;

            object entry = Activator.CreateInstance(entryType)!;
            entryType.GetProperty("RelativePath")!.SetValue(entry, "ghost_pool_balanced.jsonl.gz");
            entryType.GetProperty("TargetScope")!.SetValue(entry, "hub");
            entryType.GetProperty("Url")!.SetValue(entry, "https://example.invalid/ghost_pool_balanced.jsonl.gz");
            entryType.GetProperty("Sha256")!.SetValue(entry, gzSha);
            entryType.GetProperty("SizeBytes")!.SetValue(entry, (long)gzBytes.Length);
            entryType.GetProperty("NeedsUpdate")!.SetValue(entry, true);

            object changedList = Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType))!;
            changedList.GetType().GetMethod("Add")!.Invoke(changedList, new[] { entry });

            object checkResult = Activator.CreateInstance(checkResultType)!;
            checkResultType.GetProperty("Success")!.SetValue(checkResult, true);
            checkResultType.GetProperty("HasUpdate")!.SetValue(checkResult, true);
            checkResultType.GetProperty("ChangedFiles")!.SetValue(checkResult, changedList);

            MethodInfo applyMethod = ossServiceType.GetMethod("ApplyDeltaUpdateAsync", BindingFlags.Public | BindingFlags.Instance)!;
            var applyTask = (Task)applyMethod.Invoke(ossService, new object?[]
            {
                checkResult,
                null,
                hubDir,
                null,
                null,
                CancellationToken.None,
                new Func<bool>(() => false),
                null,
            })!;
            await applyTask;
            object applyResult = applyTask.GetType().GetProperty("Result")!.GetValue(applyTask)!;
            bool applySuccess = (bool)applyResult.GetType().GetProperty("Success")!.GetValue(applyResult)!;
            string applyMessage = (string)applyResult.GetType().GetProperty("Message")!.GetValue(applyResult)!;
            Assert.True(applySuccess, $"ApplyDeltaUpdateAsync 应成功，实际：{applyMessage}");

            string landedGzPath = Path.Combine(sandbox, "ghost_pool_balanced.jsonl.gz");
            string expectedJsonlPath = Path.Combine(dataDir, "ghost_pool_balanced.jsonl");
            Assert.True(File.Exists(landedGzPath), "在线更新应将 ghost_pool_balanced.jsonl.gz 落盘到包根目录并保留");
            Assert.True(File.Exists(expectedJsonlPath), "在线更新落盘 .jsonl.gz 后必须自动原子解压到 data\\ghost_pool_balanced.jsonl");
            Assert.Equal(rawJsonl, File.ReadAllText(expectedJsonlPath, Utf8NoBom));

            // 2) StandaloneServerHost 启动前自检：当 data\ghost_pool_balanced.jsonl 缺失或旧于包根目录 .jsonl.gz 时自动原子解压
            Type hostType = hubAsm.GetType("BazaarHub.Services.StandaloneServerHost", throwOnError: true)!;
            MethodInfo? ensureReadyMethod = hostType.GetMethod(
                "EnsureGhostPoolJsonlReady",
                BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(ensureReadyMethod);

            File.Delete(expectedJsonlPath);
            Assert.False(File.Exists(expectedJsonlPath));

            string? resolved = (string?)ensureReadyMethod!.Invoke(null, new object?[] { dataDir, serverDir, null });
            Assert.Equal(expectedJsonlPath, resolved);
            Assert.True(File.Exists(expectedJsonlPath));
            Assert.Equal(rawJsonl, File.ReadAllText(expectedJsonlPath, Utf8NoBom));

            // 写入更新版 .jsonl.gz，应触发自动原子刷新
            string updatedJsonl = rawJsonl + BuildSampleGhostJsonLine("w176_hub_ota_d10_v2", day: 10) + "\n";
            File.WriteAllBytes(landedGzPath, GzipUtf8(updatedJsonl));
            File.SetLastWriteTimeUtc(landedGzPath, DateTime.UtcNow.AddSeconds(10));

            string? refreshed = (string?)ensureReadyMethod.Invoke(null, new object?[] { dataDir, serverDir, null });
            Assert.Equal(expectedJsonlPath, refreshed);
            Assert.Equal(updatedJsonl, File.ReadAllText(expectedJsonlPath, Utf8NoBom));
        }
        finally
        {
            alc.Unload();
            try { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PvpGhostPool_IsEndlessPartition_MatchesAllCompositeFormatsWithoutFalsePositives()
    {
        Assert.False(PvpGhostPool.IsEndlessPartition(null));
        Assert.False(PvpGhostPool.IsEndlessPartition(""));
        Assert.False(PvpGhostPool.IsEndlessPartition("   "));
        Assert.False(PvpGhostPool.IsEndlessPartition("standard"));
        Assert.False(PvpGhostPool.IsEndlessPartition("none"));
        Assert.False(PvpGhostPool.IsEndlessPartition("custom"));
        Assert.False(PvpGhostPool.IsEndlessPartition("hextech"));
        Assert.False(PvpGhostPool.IsEndlessPartition("multi_enchant"));
        Assert.False(PvpGhostPool.IsEndlessPartition("mod:a1b2c3d4e5f6"));
        Assert.False(PvpGhostPool.IsEndlessPartition("hist:v13_0"));
        Assert.False(PvpGhostPool.IsEndlessPartition("hist:endless_patch"));
        Assert.False(PvpGhostPool.IsEndlessPartition("hist:endless"));

        Assert.True(PvpGhostPool.IsEndlessPartition("endless_tower"));
        Assert.True(PvpGhostPool.IsEndlessPartition("ENDLESS_TOWER"));
        Assert.True(PvpGhostPool.IsEndlessPartition("endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("hextech+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("multi_enchant+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("tiny_world+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("boss_rush+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("custom+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("mod:a1b2c3d4e5f6+endless_tower"));
        Assert.True(PvpGhostPool.IsEndlessPartition("mod:a1b2c3d4e5f6+hextech+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("hist:v13_0+endless_tower"));
        Assert.True(PvpGhostPool.IsEndlessPartition("hist:custom+multi_enchant+endless"));
        Assert.True(PvpGhostPool.IsEndlessPartition("mod:a1b2c3d4e5f6+hist:v13_0+hextech+endless"));
    }

    [Fact]
    public void PvpGhostPool_BuildDynamicFallbackGhost_SupportsEmergencyReuseAndAssetWhitelist()
    {
        var tiers = EndlessTierIndex.LoadFromDataDirectory(_fx.DataDir, ghostPoolPath: null, verifyFingerprintSync: false);
        var opp = PvpGhostPool.BuildDynamicFallbackGhost(
            day: 13,
            rng: new Random(77),
            repo: _fx.Repo,
            poolPartition: "hextech+endless",
            isCustomRule: true,
            validCardIds: _fx.ValidCardIds,
            endlessTiers: tiers,
            boardIdPrefix: "emergency_fallback");

        Assert.StartsWith("endless_d13_emergency_fallback_d10", opp.BoardId, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("hextech+endless", opp.PoolPartition);
        Assert.Equal(10, opp.EffectiveSourceDay);
        Assert.Equal(13, opp.TargetDay);
        Assert.InRange(opp.Items.Sum(i => i.Width), 8, 10);
        AssertSlotsValidAndNonOverlapping(opp, 0, 9);
        Assert.True(opp.Skills.Count >= 5, $"接入 EndlessTiers 后紧急无尽兜底应具丰富技能，实际={opp.Skills.Count}");
        Assert.True(PvpGhostPool.IsGhostBoardCompliantStatic(opp, _fx.Repo, _fx.ValidCardIds));
    }

    private sealed class StaticBytesHttpHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;

        public StaticBytesHttpHandler(byte[] payload) => _payload = payload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload)
            };
            resp.Content.Headers.ContentLength = _payload.Length;
            return Task.FromResult(resp);
        }
    }
}
