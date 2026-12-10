using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// B008 回归与全库触类旁通测试：
/// 1. 现场精确复现：满盘 10 格下 Hologram Projector 复制 1 格 Tiny+Shiny Launcher Core（飞核），
///    复制产物必须保持 IsTiny=true / EffectiveSize=Small / SlotWidth=1 且线协议同时下发 Size=Small 与 Tiny=1；
/// 2. 全库 7 张 TSpawnFilterTarget 卡牌触类旁通：Hologram Projector / Quicksilver / 3D Printer /
///    Mirror / Green Screen / Grabinator / Magician's Top Hat 复制带 Tiny 目标时均无损保留 Tiny，
///    且负向对照普通小卡不误加 Tiny；
/// 3. CardInstance：Tiny 与普通附魔正交叠加不互相擦除、BaseAttributes["Tiny"] 经变形无损保留且防双层叠加；
/// 4. CombatSimulator + CombatSimConverter：纯标签 Tiny 导出、战前 Tiny 末帧防误删、战中 TActionCardTiny
///    与限时 Tiny 到期均实时同步动态 Size 更新。
/// </summary>
public sealed class BugWave_ShrinkEnchantCombatTests
{
    private const string LauncherCoreId = "9fafc0a5-6675-4e17-9457-590f13354a39";
    private const string CryosphereId = "e5c4c116-32ca-4856-83d2-721e0e751b2e";
    private const string CoolantId = "d576f5e8-abfb-44cb-a777-be7cf714e02d";
    private const string HologramProjectorId = "1d354dcf-8736-4bab-9dc1-7d9054d6c4d4";
    private const string Printer3DId = "723880db-8a97-4833-a9a1-80c75cde4c17";
    private const string QuicksilverId = "4fb9fa4a-6250-4132-a7cb-9a4b874b0bdc";
    private const string MirrorId = "3172cda6-0ebd-4663-a6d6-f72a3d7c4b2c";
    private const string GreenScreenId = "62c10400-c215-4edb-a410-5f253b8b863a";
    private const string GrabinatorId = "bd46ceff-a181-49f2-ac60-a769a062cb6d";
    private const string MagiciansTopHatId = "ba42edfe-a782-4b66-bb71-adfe9a1b87df";
    private const string CombatCoreId = "cfc3db0f-c8f2-4acf-bf9b-80e170ca3120";

    private static readonly Lazy<GameDataRepository> Repo = new(() => SharedGameDataFixture.Shared.Repo);

    private static RuleNode ParseNode(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static PlayerState CreatePlayer(string id, string hero, int maxHp = 50000)
        => new(id, id, hero, maxHp, 10, 0, 10);

    private static CardInstance MakeDummyItem(string id, string size = "Medium", string? instanceId = null, Dictionary<string, AbilityDefinition>? abilities = null)
    {
        var abIds = abilities?.Keys.ToList() ?? new List<string>();
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            StartingTier = "Bronze",
            Size = size,
            Heroes = new List<string> { "Common" },
            Tags = new List<string>(),
            HiddenTags = new List<string>(),
            Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
            Abilities = abilities ?? new Dictionary<string, AbilityDefinition>(),
            Auras = new Dictionary<string, AuraDefinition>(),
            Tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase),
                    AbilityIds = abIds,
                    AuraIds = new List<string>(),
                },
            },
        };
        return new CardInstance(tpl, CardTier.Bronze, enchantment: null, instanceId: instanceId);
    }

    private static (List<RunState.CardEntry> Entries, Dictionary<string, CardInstance> ById) BuildBoardEntries(
        PlayerState side,
        ECombatantId owner,
        bool omitTinyFromEntryAttrs = false)
    {
        var entries = new List<RunState.CardEntry>();
        var map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        int fallbackIdx = 0;

        foreach (var c in side.Hand.Cards)
        {
            Guid tplGuid = Guid.TryParse(c.Template.Id, out var g) ? g : Guid.NewGuid();
            int slot = c.StartSlot >= 0 ? Math.Clamp(c.StartSlot, 0, 9) : Math.Clamp(fallbackIdx++, 0, 9);
            var entry = new RunState.CardEntry
            {
                InstanceId = c.InstanceId,
                TemplateId = tplGuid,
                Type = ECardType.Item,
                Size = c.EffectiveSize switch
                {
                    CardSize.Large => ECardSize.Large,
                    CardSize.Medium => ECardSize.Medium,
                    _ => ECardSize.Small,
                },
                Tier = (ETier)(int)c.Tier,
                Enchantment = !string.IsNullOrEmpty(c.Enchantment) && Enum.TryParse<EEnchantmentType>(c.Enchantment, true, out var pe) ? pe : null,
                Owner = owner,
                Section = EInventorySection.Hand,
                Socket = (EContainerSocketId)slot,
                CoreCard = c,
            };
            foreach (var kv in c.BaseAttributes)
            {
                if (Enum.TryParse<ECardAttributeType>(kv.Key, ignoreCase: true, out var at))
                    entry.Attributes[at] = (int)Math.Round(kv.Value);
            }
            if (!omitTinyFromEntryAttrs && c.IsTiny)
            {
                entry.Attributes[ECardAttributeType.Tiny] = 1;
            }
            entries.Add(entry);
            map[c.InstanceId] = c;
        }
        return (entries, map);
    }

    private static CombatSim AssertCombatTransformWireAndTimeline(
        GameDataRepository repo,
        PlayerState p1,
        PlayerState p2,
        CombatResult result,
        string originalInstanceId,
        string expectedTemplateId,
        int expectedCount,
        ECardSize expectedWireSize,
        EContainerSocketId[] expectedSockets,
        bool expectTiny,
        bool omitPreCombatTinyFromEntryAttrs = false)
    {
        Assert.NotNull(result.SimPlayer1);
        Assert.True(result.SimPlayer1!.Hand.ValidateInvariants(out string postErr), postErr);
        // 战后临时变形还原会记录至 RestoredTemporaryOriginals（或仍在 Hand），且手牌网格始终合法
        Assert.True(
            result.SimPlayer1.Hand.Cards.Any(c => c.InstanceId == originalInstanceId)
            || (result.SimPlayer1.RestoredTemporaryOriginals?.Any(r => r.Card.InstanceId == originalInstanceId) ?? false),
            $"战后应保留或还原临时变形原卡 {originalInstanceId}");

        var transformEvents = result.Events
            .Where(e => e.Type == CombatEventType.CardTransformed
                        && (e.SourceCardInstanceId == originalInstanceId
                            || (e.Detail?.StartsWith(originalInstanceId + "->", StringComparison.Ordinal) ?? false)))
            .ToList();
        Assert.Equal(expectedCount, transformEvents.Count);
        Assert.All(transformEvents, ev =>
            Assert.Contains(expectedTemplateId, ev.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase));

        // 1. 校验战中时间线快照中每个临时变形产物的 Tiny 导出状态
        foreach (var ev in transformEvents)
        {
            string? targetId = ev.TargetCardInstanceId;
            Assert.False(string.IsNullOrWhiteSpace(targetId));
            var liveSnap = result.Timeline.FirstOrDefault(s => s.TimeMs >= ev.TimeMs && s.Cards.Any(c => c.InstanceId == targetId));
            Assert.NotNull(liveSnap);
            var cf = liveSnap!.Cards.First(c => c.InstanceId == targetId);
            bool hasExtraTiny = CombatSnapshotExtras.TryGet(cf, out var extras)
                && extras != null
                && extras.TryGetValue("Tiny", out int tinyVal)
                && tinyVal >= 1;
            if (expectTiny)
            {
                Assert.True(hasExtraTiny, $"变形产物 {targetId} 在战中时间线快照中必须导出 Tiny>=1");
            }
            else
            {
                Assert.False(hasExtraTiny, $"普通小卡变形产物 {targetId} 不得误带 Tiny");
            }
        }

        // 2. 校验 CombatSimConverter 线协议：变形帧的 Size / Socket / Tiny 属性必须 100% 一致
        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player, omitPreCombatTinyFromEntryAttrs);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var sim = CombatSimConverter.ToCombatSim(result, repo, p1Map, p2Map, p1Entries, p2Entries);

        CombatSimFrame? transformFrame = null;
        CombatSimEventCardTransformed? wireEvent = null;
        foreach (var fr in sim.Frames)
        {
            if (fr.Events == null) continue;
            foreach (var ev in fr.Events)
            {
                if (ev is CombatSimEventCardTransformed ct && ct.OriginalInstanceId == originalInstanceId)
                {
                    transformFrame = fr;
                    wireEvent = ct;
                    break;
                }
            }
            if (wireEvent != null) break;
        }

        Assert.NotNull(transformFrame);
        Assert.NotNull(wireEvent);
        Assert.Equal(expectedCount, wireEvent!.TransformedCards.Count);

        var actualSockets = wireEvent.TransformedCards
            .Select(tc => tc.Socket ?? EContainerSocketId.Socket_0)
            .OrderBy(s => (int)s)
            .ToArray();
        Assert.Equal(expectedSockets, actualSockets);

        foreach (var tc in wireEvent.TransformedCards)
        {
            Assert.Equal(expectedTemplateId, tc.TemplateId, StringComparer.OrdinalIgnoreCase);
            var newInstKey = new InstanceId(tc.InstanceId);
            Assert.True(transformFrame!.CardUpdates.TryGetValue(newInstKey, out var newCu));
            Assert.Equal(expectedWireSize, newCu!.Size);
            bool wireHasTiny = newCu.Attributes.TryGetValue(ECardAttributeType.Tiny, out var tinyUpd) && tinyUpd.CurrentValue >= 1;
            if (expectTiny)
            {
                Assert.True(wireHasTiny, $"变形产物 {tc.InstanceId} 首帧 CardUpdate 必须携带 Tiny>=1，确保客户端开启 _ISTINY_ON 着色器");
            }
            else
            {
                Assert.False(wireHasTiny, $"普通小卡变形产物 {tc.InstanceId} 首帧 CardUpdate 不得误携带 Tiny>=1");
            }
        }

        return sim;
    }

    [Fact]
    public void B008_HologramProjector_CopyingTinyLauncherCore_FullBoard_PreservesTinyOneSlotAndWireTinyAttr()
    {
        var repo = Repo.Value;
        var launcherTpl = repo.GetCard(LauncherCoreId)!;
        var cryoTpl = repo.GetCard(CryosphereId)!;
        var holoTpl = repo.GetCard(HologramProjectorId)!;

        var p1 = CreatePlayer("player", HeroNames.Dooley, 50000);
        var p2 = CreatePlayer("opponent", HeroNames.Pygmalien, 50000);

        // 槽 0：Diamond Shiny + Tiny 飞核（原 Medium -> 有效 Small 1 格）
        var tinyLauncher = new CardInstance(launcherTpl, CardTier.Diamond, enchantment: "Shiny", instanceId: "p1_tiny_launcher");
        tinyLauncher.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        Assert.True(tinyLauncher.IsTiny);
        Assert.Equal(CardSize.Small, tinyLauncher.EffectiveSize);
        Assert.Equal(1, tinyLauncher.SlotWidth);

        // 槽 1..2：Cryosphere（Medium 2 格）
        var cryo = new CardInstance(cryoTpl, CardTier.Diamond, instanceId: "p1_cryo");
        // 槽 3：Hologram Projector（Gold Small 1 格）
        var holo = new CardInstance(holoTpl, CardTier.Gold, instanceId: "p1_holo");
        // 槽 4..9：3 张 Medium 占位卡铺满 10 格（验证满盘下不会因暴涨成 2 格而失败，且场上唯一另一张 Small 为缩小飞核）
        var pad1 = MakeDummyItem("pad_med_1", "Medium", "p1_pad1");
        var pad2 = MakeDummyItem("pad_med_2", "Medium", "p1_pad2");
        var pad3 = MakeDummyItem("pad_med_3", "Medium", "p1_pad3");

        Assert.True(p1.Hand.TryPlaceOrShift(tinyLauncher, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(cryo, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(holo, 3));
        Assert.True(p1.Hand.TryPlaceOrShift(pad1, 4));
        Assert.True(p1.Hand.TryPlaceOrShift(pad2, 6));
        Assert.True(p1.Hand.TryPlaceOrShift(pad3, 8));
        Assert.True(p1.Hand.ValidateInvariants(out string preErr), preErr);

        var oppDummy = MakeDummyItem("opp_dummy", "Medium", "p2_dummy");
        Assert.True(p2.Hand.TryPlaceOrShift(oppDummy, 0));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 8008);

        var firstTrans = result.Events.FirstOrDefault(e => e.Type == CombatEventType.CardTransformed && e.SourceCardInstanceId == holo.InstanceId);
        Assert.NotNull(firstTrans);
        Assert.Equal(0, firstTrans!.TimeMs);

        // 全链路校验战中快照 + 线协议（故意省略战前 CardEntry.Attributes["Tiny"] 同时验证 RegisterBoardCards 兜底）
        var sim = AssertCombatTransformWireAndTimeline(
            repo, p1, p2, result,
            originalInstanceId: holo.InstanceId,
            expectedTemplateId: LauncherCoreId,
            expectedCount: 1,
            expectedWireSize: ECardSize.Small,
            expectedSockets: new[] { EContainerSocketId.Socket_3 },
            expectTiny: true,
            omitPreCombatTinyFromEntryAttrs: true);

        // 战前槽 0 缩小飞核在末帧绝不得被误发 CardAttributeDeleted(Tiny)
        var lastFrame = sim.Frames[^1];
        bool deletedPreCombatTiny = lastFrame.Events?.Any(e =>
            e is CombatSimEventCardAttributeDeleted del
            && del.InstanceId.Value == tinyLauncher.InstanceId
            && del.AttributeType == ECardAttributeType.Tiny) == true;
        Assert.False(deletedPreCombatTiny, "战前已带 Tiny 的飞核在战斗末帧严禁被误发 CardAttributeDeleted(Tiny)");
    }

    [Fact]
    public void B008_HologramProjector_CopyingRegularSmallItem_DoesNotSpuriouslyApplyTiny()
    {
        var repo = Repo.Value;
        var holoTpl = repo.GetCard(HologramProjectorId)!;
        var coolantTpl = repo.GetCard(CoolantId)!;
        var p1 = CreatePlayer("player", HeroNames.Dooley, 50000);
        var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);

        var normalSmall = new CardInstance(coolantTpl, CardTier.Silver, instanceId: "p1_small");
        var holo = new CardInstance(holoTpl, CardTier.Gold, instanceId: "p1_holo");
        Assert.True(p1.Hand.TryPlaceOrShift(normalSmall, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(holo, 1));
        Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyItem("opp_dummy", "Medium", "p2_d"), 0));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 8009);
        AssertCombatTransformWireAndTimeline(
            repo, p1, p2, result,
            originalInstanceId: holo.InstanceId,
            expectedTemplateId: CoolantId,
            expectedCount: 1,
            expectedWireSize: ECardSize.Small,
            expectedSockets: new[] { EContainerSocketId.Socket_1 },
            expectTiny: false);
    }

    [Fact]
    public void B008_AllTargetCopyTransformCards_3DPrinter_Quicksilver_Mirror_GreenScreen_Grabinator_PreserveSourceTiny()
    {
        var repo = Repo.Value;
        var launcherTpl = repo.GetCard(LauncherCoreId)!;
        var combatCoreTpl = repo.GetCard(CombatCoreId)!;

        // 1) 3D Printer（3 格满盘）复制左侧 1 格 Tiny 飞核 -> 精确产出 3 张 1 格 Tiny 飞核占据槽 1..3
        {
            var p1 = CreatePlayer("player", HeroNames.Dooley, 50000);
            var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);
            var tinyLauncher = new CardInstance(launcherTpl, CardTier.Silver, instanceId: "p1_tiny_lc");
            tinyLauncher.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
            var printer = new CardInstance(repo.GetCard(Printer3DId)!, CardTier.Diamond, instanceId: "p1_printer");

            Assert.True(p1.Hand.TryPlaceOrShift(tinyLauncher, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(printer, 1));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad1", "Medium", "p1_p1"), 4));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad2", "Medium", "p1_p2"), 6));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad3", "Medium", "p1_p3"), 8));
            Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyItem("opp1", "Medium", "p2_o1"), 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 8010);
            AssertCombatTransformWireAndTimeline(
                repo, p1, p2, res,
                originalInstanceId: printer.InstanceId,
                expectedTemplateId: LauncherCoreId,
                expectedCount: 3,
                expectedWireSize: ECardSize.Small,
                expectedSockets: new[] { EContainerSocketId.Socket_1, EContainerSocketId.Socket_2, EContainerSocketId.Socket_3 },
                expectTiny: true);
        }

        // 2) Quicksilver（1 格满盘）复制 1 格 Tiny 飞核 -> 原地 1 格 Tiny 飞核
        {
            var p1 = CreatePlayer("player", HeroNames.Mak, 50000);
            var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);
            var tinyLauncher = new CardInstance(launcherTpl, CardTier.Silver, instanceId: "p1_tiny_lc");
            tinyLauncher.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
            var qs = new CardInstance(repo.GetCard(QuicksilverId)!, CardTier.Silver, instanceId: "p1_qs");

            Assert.True(p1.Hand.TryPlaceOrShift(tinyLauncher, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(qs, 1));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad1", "Medium", "p1_p1"), 2));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad2", "Medium", "p1_p2"), 4));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad3", "Medium", "p1_p3"), 6));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad4", "Medium", "p1_p4"), 8));
            Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyItem("opp1", "Medium", "p2_o1"), 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 8011);
            AssertCombatTransformWireAndTimeline(
                repo, p1, p2, res,
                originalInstanceId: qs.InstanceId,
                expectedTemplateId: LauncherCoreId,
                expectedCount: 1,
                expectedWireSize: ECardSize.Small,
                expectedSockets: new[] { EContainerSocketId.Socket_1 },
                expectTiny: true);
        }

        // 3) Mirror（2 格无 Tiny，满盘）复制左侧 2 格 Tiny Large (Combat Core) -> 原地 2 格 Tiny Combat Core
        {
            var p1 = CreatePlayer("player", HeroNames.Mak, 50000);
            var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);
            var tinyLarge = new CardInstance(combatCoreTpl, CardTier.Gold, instanceId: "p1_tiny_cc");
            tinyLarge.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
            var mirror = new CardInstance(repo.GetCard(MirrorId)!, CardTier.Gold, instanceId: "p1_mirror");

            Assert.True(p1.Hand.TryPlaceOrShift(tinyLarge, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(mirror, 2));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad1", "Medium", "p1_p1"), 4));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad2", "Medium", "p1_p2"), 6));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad3", "Medium", "p1_p3"), 8));
            Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyItem("opp1", "Medium", "p2_o1"), 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 8012);
            AssertCombatTransformWireAndTimeline(
                repo, p1, p2, res,
                originalInstanceId: mirror.InstanceId,
                expectedTemplateId: CombatCoreId,
                expectedCount: 1,
                expectedWireSize: ECardSize.Medium,
                expectedSockets: new[] { EContainerSocketId.Socket_2 },
                expectTiny: true);
        }

        // 4) Green Screen（2 格无 Tiny，满盘）复制左侧 2 格 Tiny Large -> 原地 2 格 Tiny Combat Core
        {
            var p1 = CreatePlayer("player", HeroNames.Hero8, 50000);
            var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);
            var tinyLarge = new CardInstance(combatCoreTpl, CardTier.Gold, instanceId: "p1_tiny_cc");
            tinyLarge.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
            var gs = new CardInstance(repo.GetCard(GreenScreenId)!, CardTier.Gold, instanceId: "p1_gs");

            Assert.True(p1.Hand.TryPlaceOrShift(tinyLarge, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(gs, 2));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad1", "Medium", "p1_p1"), 4));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad2", "Medium", "p1_p2"), 6));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad3", "Medium", "p1_p3"), 8));
            Assert.True(p2.Hand.TryPlaceOrShift(MakeDummyItem("opp1", "Medium", "p2_o1"), 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 8013);
            AssertCombatTransformWireAndTimeline(
                repo, p1, p2, res,
                originalInstanceId: gs.InstanceId,
                expectedTemplateId: CombatCoreId,
                expectedCount: 1,
                expectedWireSize: ECardSize.Medium,
                expectedSockets: new[] { EContainerSocketId.Socket_2 },
                expectTiny: true);
        }

        // 5) Grabinator（2 格无 Tiny，满盘）摧毁敌方 2 格 Tiny Large 并变形 -> 原地 2 格 Tiny Combat Core
        {
            var p1 = CreatePlayer("player", HeroNames.Stelle, 50000);
            var p2 = CreatePlayer("opponent", HeroNames.Dooley, 50000);
            var grab = new CardInstance(repo.GetCard(GrabinatorId)!, CardTier.Diamond, instanceId: "p1_grab");
            var oppTinyLarge = new CardInstance(combatCoreTpl, CardTier.Gold, instanceId: "p2_tiny_cc");
            oppTinyLarge.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);

            Assert.True(p1.Hand.TryPlaceOrShift(grab, 0));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad1", "Medium", "p1_p1"), 2));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad2", "Medium", "p1_p2"), 4));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad3", "Medium", "p1_p3"), 6));
            Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("pad4", "Medium", "p1_p4"), 8));
            Assert.True(p2.Hand.TryPlaceOrShift(oppTinyLarge, 0));

            var res = CombatSimulator.Simulate(repo, p1, p2, seed: 8014);
            AssertCombatTransformWireAndTimeline(
                repo, p1, p2, res,
                originalInstanceId: grab.InstanceId,
                expectedTemplateId: CombatCoreId,
                expectedCount: 1,
                expectedWireSize: ECardSize.Medium,
                expectedSockets: new[] { EContainerSocketId.Socket_0 },
                expectTiny: true);
        }
    }

    [Fact]
    public void B008_MagiciansTopHat_CopyingTinyLargeWithOnlyTwoFreeSlots_PreservesPermanentTiny()
    {
        var repo = Repo.Value;
        var combatCoreTpl = repo.GetCard(CombatCoreId)!;
        var topHatTpl = repo.GetCard(MagiciansTopHatId)!;

        var p1 = CreatePlayer("player", HeroNames.Dooley, 5000);
        var tinyLarge = new CardInstance(combatCoreTpl, CardTier.Gold, instanceId: "p1_left_tiny_large");
        tinyLarge.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);

        // Hand 占 8 格仅剩 2 格空位，Stash 铺满 10 格 -> 只有能缩成 2 格的 Tiny Large 副本才能放下
        Assert.True(p1.Hand.TryPlaceOrShift(tinyLarge, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("h_pad1", "Medium", "hp1"), 2));
        Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("h_pad2", "Medium", "hp2"), 4));
        Assert.True(p1.Hand.TryPlaceOrShift(MakeDummyItem("h_pad3", "Medium", "hp3"), 6));
        for (int s = 0; s < 10; s += 2)
            Assert.True(p1.Stash.TryPlaceOrShift(MakeDummyItem($"s_pad_{s}", "Medium", $"sp_{s}"), s));

        var topHat = new CardInstance(topHatTpl, CardTier.Diamond, instanceId: "p1_tophat");
        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p1, null, new Random(8015))
        {
            SelfCard = topHat,
        };

        var spawnAction = topHat.ActiveAbilities.First(a => a.Action?.Type == "TActionGameSpawnCards").Action!;
        bool ok = AbilityExecutor.ExecuteAction(spawnAction, topHat, ctx);
        Assert.True(ok, "仅剩 2 格空位时，Magician's Top Hat 必须按 Tiny 后的有效 2 格宽成功生成 Tiny Large 复制品");

        var spawnedCopy = p1.Hand.Cards.FirstOrDefault(c => c.InstanceId != tinyLarge.InstanceId && c.Template.Id == CombatCoreId);
        Assert.NotNull(spawnedCopy);
        Assert.Equal(CardTier.Diamond, spawnedCopy!.Tier);
        Assert.True(spawnedCopy.IsTiny);
        Assert.Equal(CardSize.Medium, spawnedCopy.EffectiveSize);
        Assert.Equal(2, spawnedCopy.SlotWidth);
        Assert.True(spawnedCopy.PermanentAdd.GetValueOrDefault("Tiny", 0) >= 1);
    }

    [Fact]
    public void CardInstance_TinyOrthogonalWithEnchantments_AndBaseTinyRetention()
    {
        var repo = Repo.Value;
        var launcherTpl = repo.GetCard(LauncherCoreId)!;
        var cryoTpl = repo.GetCard(CryosphereId)!;

        // 1. 以 Enchantment="Tiny" 构造后叠加 Shiny：Shiny 生效且 Tiny 缩格绝不反弹
        var card1 = new CardInstance(launcherTpl, CardTier.Diamond, enchantment: "Tiny", instanceId: "c1");
        Assert.True(card1.IsTiny);
        Assert.Equal(CardSize.Small, card1.EffectiveSize);
        card1.ApplyEnchantment("Shiny", DurationTarget.Permanent, preventOverride: false);
        Assert.Equal("Shiny", card1.Enchantment);
        Assert.True(card1.IsTiny);
        Assert.Equal(CardSize.Small, card1.EffectiveSize);
        Assert.Equal(1, card1.SlotWidth);

        // 2. 已有 Shiny 再施加 Tiny：保留 Shiny 不被擦除且生效缩格
        var card2 = new CardInstance(launcherTpl, CardTier.Diamond, enchantment: "Shiny", instanceId: "c2");
        card2.ApplyEnchantment("Tiny", DurationTarget.Permanent, preventOverride: false);
        Assert.Equal("Shiny", card2.Enchantment);
        Assert.True(card2.IsTiny);
        Assert.Equal(CardSize.Small, card2.EffectiveSize);

        // 3. BaseAttributes["Tiny"] 原卡经 CopyTransformRetentionFrom 迁移后不丢 Tiny
        var baseTinyOrig = new CardInstance(launcherTpl, CardTier.Gold, enchantment: "Tiny", instanceId: "c3_orig");
        var replacement = new CardInstance(cryoTpl, CardTier.Gold, enchantment: null, instanceId: "c3_rep");
        replacement.CopyTransformRetentionFrom(baseTinyOrig, DurationTarget.Combat, inheritEnchantment: true);
        Assert.True(replacement.IsTiny);
        Assert.Equal(CardSize.Small, replacement.EffectiveSize);
        Assert.Equal(1, replacement.SlotWidth);

        // 4. 源卡与复制产物均带 Tiny 时，双层合并后 Tiny 标量不叠成 2
        var permTinyOrig = new CardInstance(launcherTpl, CardTier.Gold, instanceId: "c4_orig");
        permTinyOrig.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        var combatTinyRep = new CardInstance(cryoTpl, CardTier.Gold, instanceId: "c4_rep");
        combatTinyRep.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Combat);
        combatTinyRep.CopyTransformRetentionFrom(permTinyOrig, DurationTarget.Combat, inheritEnchantment: true);
        Assert.True(combatTinyRep.IsTiny);
        Assert.Equal(1.0, combatTinyRep.GetAttribute("Tiny"));
    }

    [Fact]
    public void CombatSimConverter_MidCombatTinyAndExpiry_EmitsDynamicSizeUpdates_AndSnapshotExportsTagOnlyTiny()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("player", HeroNames.Dooley, 50000);
        var p2 = CreatePlayer("opponent", HeroNames.Vanessa, 50000);

        // 1. 仅由 ExtraTags 携带 Tiny（无属性字典键）的卡：校验 CombatSimulator 扩展快照必导出 Tiny>=1
        var tagTinyCard = MakeDummyItem("tag_only_tiny_med", "Medium", "p1_tag_tiny");
        tagTinyCard.ExtraTags.Add("Tiny");
        Assert.True(tagTinyCard.IsTiny);
        Assert.Equal(CardSize.Small, tagTinyCard.EffectiveSize);

        // 2. 战中由触发卡限时缩小 1500ms 的普通 Medium 卡：验证缩小时下发 Size=Small，到期复原下发 Size=Medium
        var targetMed = MakeDummyItem("timed_tiny_target_med", "Medium", "p1_timed_med");
        var shrinkerAbilities = new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "High",
                Trigger = ParseNode("""{"$type":"TTriggerOnFightStarted"}"""),
                Action = ParseNode("""
                {
                    "$type": "TActionCardModifyAttribute",
                    "AttributeType": "Tiny",
                    "Operation": "Add",
                    "Value": {"$type":"TFixedValue","Value":1.0},
                    "Duration": {"$type":"TCombatDuration","DurationInMs":1500},
                    "Target": {
                        "$type": "TTargetCardSection",
                        "TargetSection": "SelfHand",
                        "ExcludeSelf": true,
                        "Conditions": {"$type":"TCardConditionalId","Id":"timed_tiny_target_med","IsNot":false}
                    }
                }
                """),
            },
        };
        var shrinker = MakeDummyItem("combat_shrinker", "Small", "p1_shrinker", shrinkerAbilities);

        // 对手放一张 3000ms 伤害卡让战斗推进超过 1500ms 后结束或自然推进
        var oppDmgAbilities = new Dictionary<string, AbilityDefinition>
        {
            ["0"] = new AbilityDefinition
            {
                Id = "0",
                ActiveIn = "HandOnly",
                Priority = "Medium",
                Trigger = ParseNode("""{"$type":"TTriggerOnCardFired"}"""),
                Action = ParseNode("""
                {
                    "$type": "TActionPlayerDamage",
                    "ReferenceValue": {"$type":"TFixedValue","Value":60000.0},
                    "Target": {"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}
                }
                """),
            },
        };
        var oppFinisher = MakeDummyItem("opp_finisher", "Small", "p2_finisher", oppDmgAbilities);
        oppFinisher.Template.Tiers!["Bronze"].Attributes["CooldownMax"] = 3000;
        oppFinisher.RebuildTierAndEnchantmentData();

        Assert.True(p1.Hand.TryPlaceOrShift(tagTinyCard, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(shrinker, 1));
        Assert.True(p1.Hand.TryPlaceOrShift(targetMed, 2));
        Assert.True(p2.Hand.TryPlaceOrShift(oppFinisher, 0));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 8016);

        // 校验纯标签 Tiny 卡在 t=0 快照扩展属性中成功导出 Tiny>=1
        var snap0 = result.Timeline.First();
        var tagCf = snap0.Cards.FirstOrDefault(c => c.InstanceId == tagTinyCard.InstanceId);
        Assert.NotNull(tagCf);
        Assert.True(
            CombatSnapshotExtras.TryGet(tagCf, out var tagExtras)
            && tagExtras != null
            && tagExtras.TryGetValue("Tiny", out int exportedTiny)
            && exportedTiny >= 1,
            "仅凭 ExtraTags 携带 Tiny 的卡牌在战斗快照中也必须导出 Tiny>=1");

        // 校验 CombatSimConverter 对 timed_tiny_target_med 依次发出 Size=Small（缩小）与 Size=Medium（到期恢复）
        var (p1Entries, p1Map) = BuildBoardEntries(p1, ECombatantId.Player);
        var (p2Entries, p2Map) = BuildBoardEntries(p2, ECombatantId.Opponent);
        var sim = CombatSimConverter.ToCombatSim(result, repo, p1Map, p2Map, p1Entries, p2Entries);

        var targetKey = new InstanceId(targetMed.InstanceId);
        var emittedSizes = new List<ECardSize>();
        foreach (var fr in sim.Frames)
        {
            if (fr.CardUpdates != null
                && fr.CardUpdates.TryGetValue(targetKey, out var cu)
                && cu.Size.HasValue)
            {
                emittedSizes.Add(cu.Size.Value);
            }
        }

        Assert.Contains(ECardSize.Small, emittedSizes);
        Assert.Equal(ECardSize.Medium, emittedSizes[^1]);
    }
}
