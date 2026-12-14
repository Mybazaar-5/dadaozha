using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using BazaarServer.Tournament;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 方案 B 沙盒热修专项回归测试：
/// - [S-P1-1] 沙盒发卡同包解锁新槽位（GameSimEventSocketsUnlocked + GameSimEventCardSpawned）强制置 PendingExternalForceStateSync=true；
/// - [S-P1-3] 沙盒 GrantCardAsync / ModifyCardAsync 对 Tiny 附魔对齐 RunEngine.TryCreatePresetCoreCard 口径
///   （写入 PermanentAdd["Tiny"]=1、不占普通 Enchantment 槽、按 coreCard.EffectiveSize 同步刷新 entry.Size 与占格宽度）。
/// </summary>
public sealed class SandboxTinyAndSyncRegressionTests : IClassFixture<SharedGameDataFixture>
{
    private readonly SharedGameDataFixture _fx;

    public SandboxTinyAndSyncRegressionTests(SharedGameDataFixture fx)
    {
        _fx = fx;
    }

    private sealed class SandboxTestHarness : IDisposable
    {
        public required string TempRoot { get; init; }
        public required string AccountId { get; init; }
        public required string AttachedSid { get; init; }
        public required Persistence Db { get; init; }
        public required RunState Run { get; init; }
        public required RunEngine Engine { get; init; }
        public required SandboxEngineService Sandbox { get; init; }
        public required GameDataRepository Repo { get; init; }

        public void Dispose()
        {
            SessionRegistry.Detach(AttachedSid);
            Db.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(TempRoot))
            {
                try { Directory.Delete(TempRoot, recursive: true); } catch { }
            }
        }
    }

    private SandboxTestHarness CreateHarness(string tag)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"bazaar_sbx_reg_{tag}_{Guid.NewGuid():N}");
        string modsDir = Path.Combine(tempRoot, "mods");
        string stateDir = Path.Combine(tempRoot, "state");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);

        var whitelist = _fx.CreateValidCardIdsCopy();
        var host = new ServerModHost(_fx.Repo, _fx.DataDir, stateDir, whitelist, modsRootOverride: modsDir);
        var db = new Persistence(Path.Combine(stateDir, "state.db"));
        var sessions = new SessionStore();
        var sseHub = new SseEventHub();
        var socialSink = new SocialAndReplayService(db, sseHub);
        var ghosts = new PvpGhostPool();
        var cardPool = _fx.CreateIsolatedCardPool();
        var monsters = _fx.CreateMonstersCopy();

        string accountId = "acc_sbx_" + Guid.NewGuid().ToString("N")[..10];
        var sbRules = PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.SandboxLab);
        var run = new RunState
        {
            RunId = $"run_sbx_{tag}_{Guid.NewGuid():N}"[..24],
            GameModeId = cardPool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            AccountId = accountId,
            Username = "SandboxTester",
            CustomRules = sbRules,
        };

        var engine = new RunEngine(
            run,
            cardPool,
            monsters,
            _fx.LevelUps,
            _fx.Mode,
            _fx.Repo,
            ghosts,
            _fx.ArchetypeIndex);
        engine.StartRun();

        var session = sessions.Create(
            accountId,
            "SandboxTester",
            new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Vanessa });
        SessionRegistry.Attach(session.Sid, run, engine);

        var sandbox = new SandboxEngineService(sessions, cardPool, ghosts, db, socialSink, host);
        return new SandboxTestHarness
        {
            TempRoot = tempRoot,
            AccountId = accountId,
            AttachedSid = session.Sid,
            Db = db,
            Run = run,
            Engine = engine,
            Sandbox = sandbox,
            Repo = _fx.Repo,
        };
    }

    /// <summary>挑选常规可生成、无光环干扰且无原生 Tiny 标签的纯净测试物品模板（避免选中如 Hunter's Sled 等会继承同区 Tiny 标签的光环卡）。</summary>
    private static CardTemplate PickItemTemplate(
        GameDataRepository repo,
        CardSize size,
        string? requiredEnchantment = null)
    {
        return repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase)
            && c.CardSize == size
            && c.Auras.Count == 0
            && !c.Tags.Contains("Tiny", StringComparer.OrdinalIgnoreCase)
            && !c.HiddenTags.Contains("Tiny", StringComparer.OrdinalIgnoreCase)
            && Guid.TryParse(c.Id, out _)
            && (requiredEnchantment == null
                || (c.Enchantments != null && c.Enchantments.ContainsKey(requiredEnchantment))));
    }

    private static string ExtractHighlightInstanceId(SandboxOpResult result)
    {
        Assert.True(result.Ok, result.MessageZh);
        Assert.NotNull(result.Data);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
        string? id = doc.RootElement.GetProperty("highlightInstanceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(id));
        return id!;
    }

    private static (string Size, string? Enchantment, int? Socket) ReadHandCardDto(SandboxOpResult result, string instanceId)
    {
        Assert.NotNull(result.Data);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
        foreach (var elem in doc.RootElement.GetProperty("hand").EnumerateArray())
        {
            if (string.Equals(elem.GetProperty("instanceId").GetString(), instanceId, StringComparison.Ordinal))
            {
                string size = elem.GetProperty("size").GetString() ?? "";
                var enchProp = elem.GetProperty("enchantment");
                string? ench = enchProp.ValueKind == JsonValueKind.Null ? null : enchProp.GetString();
                var sockProp = elem.GetProperty("socket");
                int? socket = sockProp.ValueKind == JsonValueKind.Number ? sockProp.GetInt32() : null;
                return (size, ench, socket);
            }
        }
        throw new InvalidOperationException($"未在沙盒快照 hand 列表中找到卡牌实例：{instanceId}");
    }

    /// <summary>
    /// [S-P1-1] 沙盒首次发卡若扩展了 run.UnlockedSlots（同包发出 SocketsUnlocked + CardSpawned），
    /// 必须强制置 PendingExternalForceStateSync=true，根治客户端 CardSpawned 抢跑于 SocketsUnlocked 导致的静默拒放；
    /// 而在槽位已全开且无挤位时的普通发卡不应多余触发强制全同步。
    /// </summary>
    [Fact]
    public async Task S_P1_1_GrantCardAsync_ExpandingUnlockedSlots_SetsPendingExternalForceStateSync()
    {
        using var h = CreateHarness("sp11");
        var smallTpl = PickItemTemplate(h.Repo, CardSize.Small);

        // 模拟 Day 1 初始 4 格掩码（0b00_0111_1000 = 120），清空此前挂起状态
        h.Run.UnlockedSlots = 0b00_0111_1000;
        h.Run.HandGrid.UnlockedMask = h.Run.UnlockedSlots;
        h.Run.PendingExternalSyncEvents.Clear();
        h.Run.PendingExternalForceStateSync = false;

        // 1. 发卡至新解锁边界槽位 Socket_0：触发 4 格 -> 10 格扩展并发出 SocketsUnlocked + CardSpawned
        var grant1 = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(smallTpl.Id, Section: "Hand", Tier: "Bronze", Enchantment: null, PreferredSlot: 0),
            CancellationToken.None);
        string id1 = ExtractHighlightInstanceId(grant1);

        Assert.Equal((ushort)0b11_1111_1111, h.Run.UnlockedSlots);
        Assert.Contains(h.Run.PendingExternalSyncEvents.OfType<GameSimEventSocketsUnlocked>(),
            ev => ev.UnlockedSocketsBitmask == 0b11_1111_1111);
        Assert.Contains(h.Run.PendingExternalSyncEvents.OfType<GameSimEventCardSpawned>(),
            ev => string.Equals(ev.InstanceId, id1, StringComparison.Ordinal));
        Assert.True(h.Run.PendingExternalForceStateSync,
            "沙盒发卡触发 UnlockedSlots 扩展时必须置 PendingExternalForceStateSync=true");

        var drained = new List<IGameSimEvent>();
        bool forceSync = false;
        Assert.True(h.Run.ConsumePendingExternalSync(drained, ref forceSync));
        Assert.True(forceSync);
        Assert.False(h.Run.PendingExternalForceStateSync);

        // 2. 槽位已全开且落在空闲槽位 Socket_9（无挤位）：不补发多余 SocketsUnlocked，也不误置强制全同步
        var grant2 = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(smallTpl.Id, Section: "Hand", Tier: "Bronze", Enchantment: null, PreferredSlot: 9),
            CancellationToken.None);
        _ = ExtractHighlightInstanceId(grant2);

        Assert.DoesNotContain(h.Run.PendingExternalSyncEvents, ev => ev is GameSimEventSocketsUnlocked);
        Assert.False(h.Run.PendingExternalForceStateSync);
    }

    /// <summary>
    /// [S-P1-3] 沙盒 GrantCardAsync 发带 Tiny 附魔的 Medium/Large 物品时，严格对齐 RunEngine.TryCreatePresetCoreCard：
    /// 写入 PermanentAdd["Tiny"]=1、Enchantment 置空、entry.Size 与快照 DTO 同步收缩为 EffectiveSize（Medium→Small, Large→Medium），
    /// 并可贴最右端（槽位 9 / 槽位 7..8）无越界落位。
    /// </summary>
    [Fact]
    public async Task S_P1_3_GrantCardAsync_WithTinyEnchantment_ShrinksSizeWritesPermanentAddAndLeavesEnchantmentNull()
    {
        using var h = CreateHarness("sp13_grant");
        var mediumTpl = PickItemTemplate(h.Repo, CardSize.Medium);
        var largeTpl = PickItemTemplate(h.Repo, CardSize.Large);

        // 1. Medium + Tiny -> Small（1 格），落最右槽位 Socket_9 不越界
        var grantMed = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(mediumTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Tiny", PreferredSlot: 9),
            CancellationToken.None);
        string medId = ExtractHighlightInstanceId(grantMed);
        var medEntry = h.Run.Cards[medId];

        Assert.Equal(EContainerSocketId.Socket_9, medEntry.Socket);
        Assert.Null(medEntry.Enchantment);
        Assert.Equal(ECardSize.Small, medEntry.Size);
        Assert.NotNull(medEntry.CoreCard);
        var medCore = medEntry.CoreCard!;
        Assert.Null(medCore.Enchantment);
        Assert.True(medCore.IsTiny);
        Assert.Equal(CardSize.Small, medCore.EffectiveSize);
        Assert.Equal(1, medCore.SlotWidth);
        Assert.True(medCore.PermanentAdd.TryGetValue("Tiny", out double medTiny) && medTiny >= 1.0);

        var (medDtoSize, medDtoEnch, medDtoSock) = ReadHandCardDto(grantMed, medId);
        Assert.Equal("Small", medDtoSize);
        Assert.Null(medDtoEnch);
        Assert.Equal(9, medDtoSock);

        // 2. Large + Tiny -> Medium（2 格），落槽位 Socket_7（占 7..8）不与 9 号槽冲突
        var grantLarge = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(largeTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Tiny", PreferredSlot: 7),
            CancellationToken.None);
        string largeId = ExtractHighlightInstanceId(grantLarge);
        var largeEntry = h.Run.Cards[largeId];

        Assert.Equal(EContainerSocketId.Socket_7, largeEntry.Socket);
        Assert.Null(largeEntry.Enchantment);
        Assert.Equal(ECardSize.Medium, largeEntry.Size);
        Assert.NotNull(largeEntry.CoreCard);
        var largeCore = largeEntry.CoreCard!;
        Assert.Null(largeCore.Enchantment);
        Assert.True(largeCore.IsTiny);
        Assert.Equal(CardSize.Medium, largeCore.EffectiveSize);
        Assert.Equal(2, largeCore.SlotWidth);
        Assert.True(largeCore.PermanentAdd.TryGetValue("Tiny", out double largeTiny) && largeTiny >= 1.0);

        var (largeDtoSize, largeDtoEnch, largeDtoSock) = ReadHandCardDto(grantLarge, largeId);
        Assert.Equal("Medium", largeDtoSize);
        Assert.Null(largeDtoEnch);
        Assert.Equal(7, largeDtoSock);
    }

    /// <summary>
    /// [S-P1-3 + Layer 1 Tiny 正交红线] 沙盒 ModifyCardAsync 施加 Tiny 附魔：
    /// 写入 PermanentAdd["Tiny"]=1、同步刷新 entry.Size，且严格正交保留物品原有普通附魔；
    /// 同时原版 Small 物品严禁附加 Tiny（返回 Ok=false 并保持原附魔与 IsTiny=false）。
    /// </summary>
    [Fact]
    public async Task S_P1_3_ModifyCardAsync_WithTinyEnchantment_WritesPermanentAddClearsEnchantmentAndSyncsSize()
    {
        using var h = CreateHarness("sp13_modify");
        var largeTpl = PickItemTemplate(h.Repo, CardSize.Large);
        var mediumFieryTpl = PickItemTemplate(h.Repo, CardSize.Medium, requiredEnchantment: "Fiery");
        var smallFieryTpl = PickItemTemplate(h.Repo, CardSize.Small, requiredEnchantment: "Fiery");

        // 1. 无附魔 Large 卡 -> ModifyCardAsync(Enchantment="Tiny") -> Size 缩为 Medium，Enchantment=null
        var grantLarge = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(largeTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: null, PreferredSlot: 0),
            CancellationToken.None);
        string largeId = ExtractHighlightInstanceId(grantLarge);
        Assert.Equal(ECardSize.Large, h.Run.Cards[largeId].Size);

        var modLarge = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(largeId, Enchantment: "Tiny"),
            CancellationToken.None);
        Assert.True(modLarge.Ok, modLarge.MessageZh);

        var largeEntry = h.Run.Cards[largeId];
        Assert.Null(largeEntry.Enchantment);
        Assert.Equal(ECardSize.Medium, largeEntry.Size);
        Assert.NotNull(largeEntry.CoreCard);
        var largeCore = largeEntry.CoreCard!;
        Assert.Null(largeCore.Enchantment);
        Assert.True(largeCore.IsTiny);
        Assert.Equal(CardSize.Medium, largeCore.EffectiveSize);
        Assert.Equal(2, largeCore.SlotWidth);
        Assert.Equal(1.0, largeCore.PermanentAdd.GetValueOrDefault("Tiny", 0.0), 6);
        Assert.True(h.Run.PendingExternalForceStateSync);

        // 2. 已带 Fiery 的 Medium 卡 -> ModifyCardAsync(Enchantment="Tiny") -> 正交保留原有 Fiery 附魔、写 PermanentAdd["Tiny"]=1、Size=Small
        var grantMed = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(mediumFieryTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Fiery", PreferredSlot: 5),
            CancellationToken.None);
        string medId = ExtractHighlightInstanceId(grantMed);
        Assert.Equal(EEnchantmentType.Fiery, h.Run.Cards[medId].Enchantment);
        Assert.Equal(ECardSize.Medium, h.Run.Cards[medId].Size);

        var modMed = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(medId, Enchantment: "Tiny"),
            CancellationToken.None);
        Assert.True(modMed.Ok, modMed.MessageZh);

        var medEntry = h.Run.Cards[medId];
        Assert.Equal(EEnchantmentType.Fiery, medEntry.Enchantment);
        Assert.Equal(ECardSize.Small, medEntry.Size);
        Assert.NotNull(medEntry.CoreCard);
        var medCore = medEntry.CoreCard!;
        Assert.Equal("Fiery", medCore.Enchantment);
        Assert.True(medCore.IsTiny);
        Assert.Equal(1.0, medCore.PermanentAdd.GetValueOrDefault("Tiny", 0.0), 6);

        var (medDtoSize, medDtoEnch, _) = ReadHandCardDto(modMed, medId);
        Assert.Equal("Small", medDtoSize);
        Assert.Equal("Fiery", medDtoEnch);

        // 3. 重复施加 Tiny 保持幂等（不叠成 Tiny=2，原 Fiery 仍完好保留）
        var modMedRepeat = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(medId, Enchantment: "Tiny"),
            CancellationToken.None);
        Assert.True(modMedRepeat.Ok, modMedRepeat.MessageZh);
        Assert.Equal(1.0, medCore.PermanentAdd.GetValueOrDefault("Tiny", 0.0), 6);
        Assert.Equal(EEnchantmentType.Fiery, medEntry.Enchantment);
        Assert.Equal(ECardSize.Small, medEntry.Size);

        // 4. 清除普通附魔仅清 Fiery 而不清 Tiny；随后再叠普通附魔 Fiery 仍保留微型缩格尺寸（微型 · 炽焰）
        var modMedClear = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(medId, Enchantment: "Clear"),
            CancellationToken.None);
        Assert.True(modMedClear.Ok, modMedClear.MessageZh);
        Assert.Null(medEntry.Enchantment);
        Assert.True(medCore.IsTiny);
        Assert.Equal(ECardSize.Small, medEntry.Size);

        var modMedStackFiery = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(medId, Enchantment: "Fiery"),
            CancellationToken.None);
        Assert.True(modMedStackFiery.Ok, modMedStackFiery.MessageZh);
        Assert.Equal(EEnchantmentType.Fiery, medEntry.Enchantment);
        Assert.True(medCore.IsTiny);
        Assert.Equal(ECardSize.Small, medEntry.Size);
        Assert.Equal(1, medCore.SlotWidth);

        // 5. 原版 Small 物品严禁附加 Tiny（必须拦截，保持 IsTiny=false 与原有 Fiery 不变）
        var grantSmall = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(smallFieryTpl.Id, Section: "Hand", Tier: "Gold", Enchantment: "Fiery", PreferredSlot: 8),
            CancellationToken.None);
        string smallId = ExtractHighlightInstanceId(grantSmall);
        var modSmallTiny = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(smallId, Enchantment: "Tiny"),
            CancellationToken.None);
        Assert.False(modSmallTiny.Ok);
        var smallEntry = h.Run.Cards[smallId];
        Assert.False(smallEntry.CoreCard!.IsTiny);
        Assert.Equal(0.0, smallEntry.CoreCard.PermanentAdd.GetValueOrDefault("Tiny", 0.0), 6);
        Assert.Equal(EEnchantmentType.Fiery, smallEntry.Enchantment);
    }

    /// <summary>
    /// [S-P1-3] 通过 AttributeDeltas 直接注入 Tiny=1 时，ModifyCardAsync 同样经 SyncEntrySizeFromCore 刷新 entry.Size。
    /// </summary>
    [Fact]
    public async Task S_P1_3_ModifyCardAsync_WithTinyAttributeDelta_SyncsEntrySizeFromCore()
    {
        using var h = CreateHarness("sp13_delta");
        var largeTpl = PickItemTemplate(h.Repo, CardSize.Large);

        var grantLarge = await h.Sandbox.GrantCardAsync(
            h.AccountId,
            new SandboxGrantCardRequest(largeTpl.Id, Section: "Hand", Tier: "Silver", Enchantment: null, PreferredSlot: 0),
            CancellationToken.None);
        string largeId = ExtractHighlightInstanceId(grantLarge);
        Assert.Equal(ECardSize.Large, h.Run.Cards[largeId].Size);

        var modDelta = await h.Sandbox.ModifyCardAsync(
            h.AccountId,
            new SandboxModifyCardRequest(
                largeId,
                AttributeDeltas: new Dictionary<string, int> { ["Tiny"] = 1 }),
            CancellationToken.None);
        Assert.True(modDelta.Ok, modDelta.MessageZh);

        var entry = h.Run.Cards[largeId];
        Assert.Null(entry.Enchantment);
        Assert.NotNull(entry.CoreCard);
        var core = entry.CoreCard!;
        Assert.True(core.IsTiny);
        Assert.Equal(CardSize.Medium, core.EffectiveSize);
        Assert.Equal(ECardSize.Medium, entry.Size);
    }
}
