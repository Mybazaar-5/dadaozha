using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using BazaarServer.Tournament;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace BazaarCore.Tests;

/// <summary>
/// Bug 8（自定义奇遇借壳污染与步骤卡文案/贴图断链）五层根因闭环回归测试
/// + 全量 GameData.db 原版事件遭遇（EventEncounter）与二级步骤发牌不变量测试。
/// </summary>
[Xunit.Collection("GlobalStaticState")]
public sealed class EventEncounterInvariantsTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private const string TheDocksId = "11287697-dd45-4edc-9539-780a26001043";
    private const string DocksWorkSecurityId = "38056994-a881-4f78-a91a-aeb1bc7d7f61";
    private const string DocksWorkDockhandId = "0398b2d1-010d-43e6-9cf5-b2b6eabe8cf3";
    private const string DocksWorkMaintenanceId = "554453a8-9299-4b3d-83f5-ba66a4e69ff2";
    private const string DocksWorkNavAstrolabeId = "7b0f456b-51a2-4ba4-940e-40258f8608e8";
    private const string DocksWorkNavStarChartId = "5233ce07-0c87-48de-893c-e4d58f0d33e9";
    private const string AstrolabeId = "844f0836-fa5f-485d-83ba-e0795dd3c937";
    private const string StarChartId = "5abf3441-11cb-4dbd-8d69-d4829f8df687";
    private const string StrangeMushroomId = "c5326dd7-3e82-45c5-9a6c-81965a78bf89";
    private const string BushelItemId = "843ddc82-9d87-4995-b81c-bf31ae45fd30";
    private const string BasketItemId = "30da8c8f-4252-4ab7-848a-eaede3922266";
    private const string CoreInitializationId = "1596d1df-e943-48b4-bfc6-df2edb9dfe55";
    private const string RetiredFocusedCoreId = "bfa28eec-";
    private const string FaraiEncounterId = "412fb3ec-88de-40b4-a475-10e583189d8a";
    private const string FaraiIGotThisStepId = "c9f2c3e1-2fb1-4d7a-ae95-3a4c51b8a902";

    private const string SmugglerVesselId = "bazaar-chronicles-sample:event_smuggler_vessel";
    private const string SmugglerVaultId = "bazaar-chronicles-sample:event_smuggler_vault";
    private const string StepInspectCargoId = "bazaar-chronicles-sample:step_inspect_cargo";
    private const string StepBarterSalvageId = "bazaar-chronicles-sample:step_barter_salvage";
    private const string StepTipOffGuardsId = "bazaar-chronicles-sample:step_tip_off_guards";
    private const string StepClaimCurioId = "bazaar-chronicles-sample:step_claim_curio";
    private const string StepOverclockWeaponId = "bazaar-chronicles-sample:step_overclock_weapon";
    private const string StepTakeManifestGoldId = "bazaar-chronicles-sample:step_take_manifest_gold";

    private readonly Wave2CLauncherAssemblyFixture _launcherFx;

    public EventEncounterInvariantsTests(Wave2CLauncherAssemblyFixture launcherFx) => _launcherFx = launcherFx;

    private static (RunState Run, RunEngine Engine) CreateVanillaStartedRun(
        EHero hero = EHero.Vanessa,
        uint day = 4,
        uint hour = 2,
        int gold = 50,
        int seed = 20261208)
    {
        var shared = SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "ev_inv_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b00_1111_1100,
            CustomRules = new CustomRunRuleSet().CloneNormalized(),
            RngSeed = seed,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.PlayerAttributes[EPlayerAttributeType.Gold] = gold;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 500;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 500;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 4;

        var engine = new RunEngine(
            run,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            new PvpGhostPool());

        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        return (run, engine);
    }

    private static PlayerState BuildPlayerStateForQuery(RunState run)
    {
        var ps = new PlayerState("player", "TestPlayer", run.Hero.ToString());
        foreach (var ce in run.Cards.Values)
        {
            if (ce.Owner != ECombatantId.Player || ce.CoreCard == null) continue;
            if (ce.Type == ECardType.Item)
            {
                if (ce.Section == EInventorySection.Stash)
                    ps.Stash.Cards.Add(ce.CoreCard);
                else
                    ps.Hand.Cards.Add(ce.CoreCard);
            }
            else if (ce.Type == ECardType.Skill)
            {
                ps.Skills.Add(ce.CoreCard);
            }
        }
        return ps;
    }

    private static void AddOwnedItem(RunState run, string templateId, EContainerSocketId socket)
    {
        var shared = SharedGameDataFixture.Shared;
        var coreTpl = shared.Repo.GetCard(templateId)!;
        var poolTpl = shared.Pool.Get(templateId);
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(ETier.Silver), null, "itm_" + Guid.NewGuid().ToString("N")[..8])
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = ETier.Silver,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = socket,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, shared.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        Assert.True(run.HandGrid.TryPlaceOrShift(core, (int)socket));
        entry.Socket = (EContainerSocketId)core.StartSlot;
        run.Cards[entry.InstanceId] = entry;
    }

    private static void CollectDeclaredSpawnSignatures(
        RuleNode? sc,
        HashSet<string> declaredIdListIds,
        HashSet<string> declaredQueryCardTypes,
        out bool hasIdList,
        out bool hasQuery,
        out bool hasUpgradeFilter,
        out bool hasEnchantConstraintWithoutType)
    {
        hasIdList = false;
        hasQuery = false;
        hasUpgradeFilter = false;
        hasEnchantConstraintWithoutType = false;

        if (sc?.Groups == null) return;
        foreach (var grp in sc.Groups)
        {
            if (grp?.Filters == null) continue;
            foreach (var f in grp.Filters)
            {
                if (f == null) continue;
                if (string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.Ordinal))
                {
                    hasIdList = true;
                    if (f.Ids != null)
                    {
                        foreach (var id in f.Ids)
                        {
                            if (!string.IsNullOrWhiteSpace(id))
                                declaredIdListIds.Add(id);
                        }
                    }
                }
                else if (string.Equals(f.Type, "TSpawnFilterQuery", StringComparison.Ordinal))
                {
                    hasQuery = true;
                    var localTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool sawEnchant = false;
                    CollectConstraintTypes(f.GetSingleConstraint(GameDatabaseLoader.JsonOptions), localTypes, ref sawEnchant);
                    if (localTypes.Count > 0)
                    {
                        foreach (var t in localTypes) declaredQueryCardTypes.Add(t);
                    }
                    else if (sawEnchant)
                    {
                        hasEnchantConstraintWithoutType = true;
                    }
                }
                else if (string.Equals(f.Type, "TSpawnFilterUpgrade", StringComparison.Ordinal))
                {
                    hasUpgradeFilter = true;
                }
            }
        }
    }

    private static void CollectConstraintTypes(RuleNode? node, HashSet<string> positiveTypes, ref bool sawEnchant)
    {
        if (node == null) return;
        if (string.Equals(node.Type, "ConstraintCardType", StringComparison.Ordinal) && node.IsNot != true && node.Types != null)
        {
            foreach (var t in node.Types)
            {
                if (!string.IsNullOrWhiteSpace(t))
                    positiveTypes.Add(t);
            }
        }
        else if (string.Equals(node.Type, "ConstraintEnchantmentEligible", StringComparison.Ordinal))
        {
            sawEnchant = true;
        }
        else if (node.Type is "ConstraintAnd" or "ConstraintOr")
        {
            foreach (var child in node.GetConstraintList(GameDatabaseLoader.JsonOptions))
                CollectConstraintTypes(child, positiveTypes, ref sawEnchant);
        }
    }

    // ── 1. 全量活跃原版事件遭遇不变量审计测试 ──────────────────────────────────

    [Fact]
    public void AllActiveVanillaEventEncounters_DealValidTypedOptionsWithoutCrossEventLeakage()
    {
        var shared = SharedGameDataFixture.Shared;
        var activeEvents = shared.Repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)
                        && !c.IsCustomModCard
                        && shared.Pool.IsAssetValid(c.Id)
                        && c.SelectionContext?.SpawnContext != null)
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .ToList();

        Assert.True(activeEvents.Count >= 400, $"预期至少 400 个活跃原版事件遭遇，实际 {activeEvents.Count}");

        var violations = new List<string>();
        int auditedEvents = 0;
        int totalDealtCards = 0;

        foreach (var ev in activeEvents)
        {
            var sc = ev.SelectionContext!.SpawnContext!;
            if (string.Equals(sc.Type, "TSpawnContextMirror", StringComparison.OrdinalIgnoreCase))
                continue;

            var declaredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var declaredQueryTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectDeclaredSpawnSignatures(
                sc,
                declaredIds,
                declaredQueryTypes,
                out bool hasIdList,
                out bool hasQuery,
                out bool hasUpgradeFilter,
                out bool hasEnchantWithoutType);

            var (run, _) = CreateVanillaStartedRun(EHero.Vanessa, day: 5, hour: 2, gold: 80, seed: 20261208);
            var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);

            var playerState = BuildPlayerStateForQuery(run);
            var events = shop.DealEncounterShelf(
                ev.Id,
                isReroll: false,
                playerState: playerState,
                ownedMaxTiers: null);
            _ = events;

            auditedEvents++;
            var dealt = run.SelectionSet
                .Select(id => run.Cards.TryGetValue(id, out var ce) ? ce : null)
                .Where(ce => ce != null)
                .Cast<RunState.CardEntry>()
                .ToList();

            totalDealtCards += dealt.Count;

            foreach (var entry in dealt)
            {
                if (entry.TemplateId == Guid.Empty)
                {
                    violations.Add($"{ev.Id}({ev.InternalName}): dealt empty TemplateId");
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(entry.CustomCardId))
                {
                    violations.Add($"{ev.Id}({ev.InternalName}): vanilla run leaked CustomCardId={entry.CustomCardId}");
                }

                string tplId = entry.TemplateId.ToString("D");

                // 纯静态 IdList 事件：每张发出的选项必须 100% 属于该事件自己声明的 Ids，严禁跨事件串台！
                if (hasIdList && !hasQuery && !hasUpgradeFilter && declaredIds.Count > 0)
                {
                    if (!declaredIds.Contains(tplId))
                    {
                        violations.Add(
                            $"{ev.Id}({ev.InternalName}): 静态 IdList 事件跨事件串台，发出非法卡 {tplId} ({entry.Type})");
                    }
                }

                // 纯动态 Query 事件：每张发出的选项类型必须符合声明的 ConstraintCardType（绝不允许要 Skill 抽出 EncounterStep）
                if (hasQuery && !hasIdList && !hasUpgradeFilter)
                {
                    var allowedTypes = new HashSet<string>(declaredQueryTypes, StringComparer.OrdinalIgnoreCase);
                    if (hasEnchantWithoutType)
                        allowedTypes.Add("Item");

                    if (allowedTypes.Count > 0 && !allowedTypes.Contains(entry.Type.ToString()))
                    {
                        violations.Add(
                            $"{ev.Id}({ev.InternalName}): 动态 Query 卡类错配，预期 [{string.Join(",", allowedTypes)}]，实际 {entry.Type} ({tplId})");
                    }
                }
            }
        }

        Assert.True(auditedEvents >= 400, $"应完成至少 400 个活跃事件体检，实际 {auditedEvents}");
        Assert.True(totalDealtCards > 500, $"体检事件总发牌数异常偏低：{totalDealtCards}");
        Assert.True(violations.Count == 0, "全量事件遭遇不变量校验发现违规：\n" + string.Join("\n", violations.Take(25)));
    }

    // ── 2. 原版码头（The Docks）基础打工与星盘/星图隐藏领航员校验 ──────────────────

    [Fact]
    public void TheDocks_VanillaOptionsAndHiddenNavigatorRewards_WorkAsDesigned()
    {
        var shared = SharedGameDataFixture.Shared;

        // 2a. 无星盘/星图：精确发出 3 张打工卡
        {
            var (run, _) = CreateVanillaStartedRun(EHero.Vanessa, day: 4, hour: 2);
            var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
            shop.DealEncounterShelf(TheDocksId, isReroll: false, playerState: BuildPlayerStateForQuery(run), ownedMaxTiers: null);

            var ids = run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString("D")).ToList();
            Assert.Equal(3, ids.Count);
            Assert.Equal(new[] { DocksWorkSecurityId, DocksWorkDockhandId, DocksWorkMaintenanceId }, ids);
            Assert.All(run.SelectionSet, id => Assert.Null(run.Cards[id].CustomCardId));
        }

        // 2b. 持有星盘（Astrolabe）：精确多出领航员隐藏选项
        {
            var (run, _) = CreateVanillaStartedRun(EHero.Vanessa, day: 4, hour: 2);
            AddOwnedItem(run, AstrolabeId, EContainerSocketId.Socket_2);
            var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
            shop.DealEncounterShelf(TheDocksId, isReroll: false, playerState: BuildPlayerStateForQuery(run), ownedMaxTiers: null);

            var ids = run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString("D")).ToList();
            Assert.Equal(4, ids.Count);
            Assert.Contains(DocksWorkNavAstrolabeId, ids);
            Assert.Contains(DocksWorkSecurityId, ids);
            Assert.Contains(DocksWorkDockhandId, ids);
            Assert.Contains(DocksWorkMaintenanceId, ids);
        }

        // 2c. 持有星图（Star Chart）：精确多出星图领航员隐藏选项
        {
            var (run, _) = CreateVanillaStartedRun(EHero.Vanessa, day: 4, hour: 2);
            AddOwnedItem(run, StarChartId, EContainerSocketId.Socket_2);
            var shop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
            shop.DealEncounterShelf(TheDocksId, isReroll: false, playerState: BuildPlayerStateForQuery(run), ownedMaxTiers: null);

            var ids = run.SelectionSet.Select(id => run.Cards[id].TemplateId.ToString("D")).ToList();
            Assert.Equal(4, ids.Count);
            Assert.Contains(DocksWorkNavStarChartId, ids);
        }
    }

    [Fact]
    public void StrangeMushroom_HiddenItemOptions_NotCrowdedOut_AndCoreInitExcludesRetiredFocusedCore()
    {
        var shared = SharedGameDataFixture.Shared;

        // 1. A Strange Mushroom：Vanessa 仅命中 3 个基础组（其余 2 个为 Mak / Hero8 专属），
        // 携带 Bushel + Basket 时 2 个隐藏选项均正常出现且总数正好满 Limit=5，不被无条件组挤出
        var (mRun, _) = CreateVanillaStartedRun(EHero.Vanessa, day: 2, hour: 2);
        AddOwnedItem(mRun, BushelItemId, EContainerSocketId.Socket_2);
        AddOwnedItem(mRun, BasketItemId, EContainerSocketId.Socket_4);
        var mShop = new ShopEngine(mRun, shared.Pool, shared.Repo, mRun.CustomRules);
        mShop.DealEncounterShelf(StrangeMushroomId, isReroll: false, playerState: BuildPlayerStateForQuery(mRun), ownedMaxTiers: null);

        var mIds = mRun.SelectionSet.Select(id => mRun.Cards[id].TemplateId.ToString("D")).ToList();
        Assert.Equal(5, mIds.Count);
        Assert.Contains(mIds, id => id.StartsWith("cde1b158-", StringComparison.OrdinalIgnoreCase)); // Get 2 Silver-tier Truffles (Bushel)
        Assert.Contains(mIds, id => id.StartsWith("784037fe-", StringComparison.OrdinalIgnoreCase)); // Add It to Your Basket (Basket)

        // 2. Core Initialization：官方已下架的 Focused Core（SpawningEligibility=Never）必须保持拦截不放出
        var (cRun, _) = CreateVanillaStartedRun(EHero.Dooley, day: 2, hour: 2);
        var cShop = new ShopEngine(cRun, shared.Pool, shared.Repo, cRun.CustomRules);
        cShop.DealEncounterShelf(CoreInitializationId, isReroll: false, playerState: BuildPlayerStateForQuery(cRun), ownedMaxTiers: null);
        var cIds = cRun.SelectionSet.Select(id => cRun.Cards[id].TemplateId.ToString("D")).ToList();
        Assert.NotEmpty(cIds);
        Assert.DoesNotContain(cIds, id => id.StartsWith(RetiredFocusedCoreId, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Farai_IGotThisStep_DealsValidExplicitPackagesWithoutEmptyShelf()
    {
        var shared = SharedGameDataFixture.Shared;
        var (run, engine) = CreateVanillaStartedRun(EHero.Vanessa, day: 6, hour: 2, gold: 50, seed: 20261209);

        // 先放 1 张已持有包裹（HiddenTag=Package）到手牌，触发 Farai 刷出「我能搞定 (I Got This)」步骤卡
        var existingPkg = shared.Repo.AllItems.First(c =>
            c.HiddenTags != null &&
            c.HiddenTags.Contains("Package", StringComparer.OrdinalIgnoreCase) &&
            shared.Pool.IsAssetValid(c.Id));
        AddOwnedItem(run, existingPkg.Id, EContainerSocketId.Socket_2);

        // 模拟玩家从 Choice 界面点击进入 Farai (412fb3ec)
        var faraiTpl = shared.Pool.Get(FaraiEncounterId);
        Assert.NotNull(faraiTpl);
        var entryShop = new ShopEngine(run, shared.Pool, shared.Repo, run.CustomRules);
        var faraiEntry = entryShop.CreateEncounterCandidate(faraiTpl!, ECardType.EventEncounter, "enc");
        run.Cards[faraiEntry.InstanceId] = faraiEntry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(faraiEntry.InstanceId);
        run.State = ERunState.Choice;

        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(faraiEntry.InstanceId) }).Error);
        Assert.Equal(FaraiEncounterId, run.CurrentEncounterId);

        var iGotThisEntry = run.SelectionSet
            .Select(id => run.Cards[id])
            .FirstOrDefault(e => string.Equals(e.TemplateId.ToString("D"), FaraiIGotThisStepId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(iGotThisEntry);

        // 点击「我能搞定 (I Got This)」：必须通过 EncounterStepEngine 放行显式 Package 包裹，绝不空架！
        Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(iGotThisEntry!.InstanceId) }).Error);
        Assert.True(run.SelectionSet.Count >= 1, $"点击 Farai 的 I Got This 后不应空架，实际 SelectionSet.Count={run.SelectionSet.Count}");

        var dealtPackages = run.SelectionSet.Select(id => run.Cards[id]).ToList();
        Assert.All(dealtPackages, pkg =>
        {
            Assert.Equal(ECardType.Item, pkg.Type);
            var tpl = shared.Repo.GetCard(pkg.TemplateId.ToString("D"));
            Assert.NotNull(tpl);
            Assert.Contains("Package", tpl!.InternalName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.True(shared.Pool.IsAssetValid(tpl.Id));
        });
    }

    // ── 3. Bug 8 根因 1：示例 Mod 与 AI 娘 Mod 默认禁用，绝不污染标准局 ──────────

    [Fact]
    public void SampleAndAiChanMods_DisabledByDefault_NeverPolluteStandardRuns()
    {
        var shared = SharedGameDataFixture.Shared;
        Assert.False(new ModManifest().EnabledByDefault, "ModManifest.EnabledByDefault 必须默认为 false，防未自选 Mod 污染标准局");

        string sampleJsonPath = Path.Combine(shared.ModsRoot, "bazaar-chronicles-sample", "mod.json");
        Assert.True(File.Exists(sampleJsonPath), $"缺少示例 Mod manifest: {sampleJsonPath}");
        var sampleManifest = JsonSerializer.Deserialize<ModManifest>(File.ReadAllText(sampleJsonPath))!;
        Assert.False(sampleManifest.EnabledByDefault, "bazaar-chronicles-sample 必须默认关闭");

        string aiChanJsonPath = Path.Combine(shared.RepoRoot, "mods", "ai-chan-war", "mod.json");
        Assert.True(File.Exists(aiChanJsonPath), $"缺少 ai-chan-war manifest: {aiChanJsonPath}");
        var aiChanManifest = JsonSerializer.Deserialize<ModManifest>(File.ReadAllText(aiChanJsonPath))!;
        Assert.False(aiChanManifest.EnabledByDefault, "ai-chan-war 必须默认关闭，防止借壳 The Docks 污染标准局");

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_ev_default_off_" + Guid.NewGuid().ToString("N")[..10]);
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(stateDir);
        try
        {
            var modHost = new ServerModHost(
                shared.Repo,
                shared.DataDir,
                stateDir,
                shared.CreateValidCardIdsCopy(),
                modsRootOverride: shared.ModsRoot);

            Assert.Equal(0, modHost.EnabledModCount);
            Assert.Null(modHost.ActiveRepository.GetCard(SmugglerVesselId));

            var basePool = CardPool.FromRepository(modHost.ActiveRepository, shared.DataDir, shared.CreateValidCardIdsCopy());
            var monsters = MonsterPool.FromRepository(modHost.ActiveRepository);
            var archetypes = CardArchetypeIndex.Build(basePool, modHost.ActiveRepository);
            var stdCtx = modHost.ResolveRunModContext(selectedModIds: null, basePool, monsters, archetypes);
            Assert.Null(stdCtx.Repository.GetCard(SmugglerVesselId));
            Assert.Null(stdCtx.Pool.Get(SmugglerVesselId));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ── 4. Bug 8 根因 2 + 服务端二段奇遇链绑定采集 & X-Account-Id 非回环兜底 ────

    [Fact]
    public async Task CustomEventChain_SmugglerVesselToVault_CollectsAllStepBindingsAndResolvesViaHeaderAccountId()
    {
        var shared = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_ev_chain_" + Guid.NewGuid().ToString("N")[..10]);
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(stateDir);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = tempDir });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
        var accounts = new AccountStore(db);
        var sessions = new SessionStore();
        var lobbies = new LobbyStore(db);
        var modHost = new ServerModHost(
            shared.Repo,
            shared.DataDir,
            stateDir,
            shared.CreateValidCardIdsCopy(),
            modsRootOverride: shared.ModsRoot);

        var basePool = CardPool.FromRepository(modHost.ActiveRepository, shared.DataDir, shared.CreateValidCardIdsCopy());
        var baseMonsters = MonsterPool.FromRepository(modHost.ActiveRepository);
        var levelUps = LevelUpTable.FromRepository(modHost.ActiveRepository);
        var gameMode = GameModeConfig.FromRepository(modHost.ActiveRepository);
        var archetypes = CardArchetypeIndex.Build(basePool, modHost.ActiveRepository);
        modHost.BindPools(basePool, baseMonsters);

        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton(lobbies);
        builder.Services.AddSingleton(modHost);
        builder.Services.AddSingleton<OverlayLocalizationStore>(_ => modHost.ActiveLocalization);

        var app = builder.Build();
        ModEndpoints.Map(app);
        await app.StartAsync();

        string? sidOther = null;
        string? sidTarget = null;
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };

        try
        {
            // 先挂一个干扰账号活跃局，防止误靠本机 loopback 单局兜底巧合通过
            var otherAcc = accounts.GetOrCreateByName("decoy_player", "game");
            var otherRun = new RunState
            {
                RunId = "decoy_run_" + Guid.NewGuid().ToString("N")[..8],
                AccountId = otherAcc.AccountId.ToString("N"),
                Username = otherAcc.Username,
                GameModeId = basePool.DefaultGameModeId,
                Hero = EHero.Pygmalien,
                PlayMode = EPlayMode.Unranked,
                CustomRules = new CustomRunRuleSet().CloneNormalized(),
            };
            var otherEngine = new RunEngine(otherRun, basePool, baseMonsters, levelUps, gameMode, modHost.ActiveRepository, new PvpGhostPool());
            otherEngine.StartRun();
            var otherSess = sessions.Create(otherAcc.AccountId.ToString("N"), otherAcc.Username, new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Pygmalien });
            SessionRegistry.Attach(otherSess.Sid, otherRun, otherEngine);
            sidOther = otherSess.Sid;

            // 构造目标账号单局显式选择 bazaar-chronicles-sample（即便全局默认关闭仍应按局隔离加载）
            var targetAcc = accounts.GetOrCreateByName("港务验货员", "game");
            var rules = new CustomRunRuleSet { SelectedModIds = new List<string> { "bazaar-chronicles-sample" } }.CloneNormalized();
            var runCtx = modHost.ResolveRunModContext(rules.SelectedModIds, basePool, baseMonsters, archetypes);

            Assert.NotNull(runCtx.Repository.GetCard(SmugglerVesselId));
            Assert.NotNull(runCtx.Repository.GetCard(SmugglerVaultId));

            var run = new RunState
            {
                RunId = "smug_run_" + Guid.NewGuid().ToString("N")[..8],
                AccountId = targetAcc.AccountId.ToString("N"),
                Username = targetAcc.Username,
                GameModeId = runCtx.Pool.DefaultGameModeId,
                Hero = EHero.Vanessa,
                PlayMode = EPlayMode.Unranked,
                Day = 4,
                Hour = 2,
                CustomRules = rules,
                RngSeed = 20261208,
            };
            var engine = new RunEngine(run, runCtx.Pool, runCtx.Monsters, levelUps, gameMode, runCtx.Repository, new PvpGhostPool(), archetypeIndex: runCtx.ArchetypeIndex);
            engine.StartRun();
            engine.Handle(new CheatCommand { Args = ["skipstart"] });
            run.PlayerAttributes[EPlayerAttributeType.Gold] = 50;

            var targetSess = sessions.Create(targetAcc.AccountId.ToString("N"), targetAcc.Username, new InitializeRunCommand { PlayMode = EPlayMode.Unranked, SelectedHero = EHero.Vanessa });
            SessionRegistry.Attach(targetSess.Sid, run, engine);
            sidTarget = targetSess.Sid;

            // 1. 模拟玩家在 Choice 界面点选第一层自定义奇遇 event_smuggler_vessel（借壳 The Docks）
            int revBefore = run.VisualBindingsRevision;
            var vesselTpl = runCtx.Pool.Get(SmugglerVesselId);
            Assert.NotNull(vesselTpl);
            var vesselShop = new ShopEngine(run, runCtx.Pool, runCtx.Repository, run.CustomRules);
            var vesselEntry = vesselShop.CreateEncounterCandidate(vesselTpl!, ECardType.EventEncounter, "enc");
            run.Cards[vesselEntry.InstanceId] = vesselEntry;
            run.SelectionSet.Clear();
            run.SelectionSet.Add(vesselEntry.InstanceId);
            run.State = ERunState.Choice;

            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(vesselEntry.InstanceId) }).Error);

            Assert.Equal(SmugglerVesselId, run.CurrentEncounterId);
            Assert.True(run.VisualBindingsRevision > revBefore, "进入自定义奇遇并展开步骤卡必须递增 VisualBindingsRevision");
            Assert.Equal(3, run.SelectionSet.Count);

            var stage1Entries = run.SelectionSet.Select(id => run.Cards[id]).ToList();
            Assert.Equal(
                new[] { StepInspectCargoId, StepBarterSalvageId, StepTipOffGuardsId },
                stage1Entries.Select(e => e.CustomCardId).ToArray());

            var stage1Bindings = modHost.CollectActiveVisualBindings(run);
            foreach (var st in stage1Entries)
            {
                Assert.True(stage1Bindings.TryGetValue(st.InstanceId, out var b), $"CollectActiveVisualBindings 缺少第一层步骤绑定 {st.InstanceId}");
                Assert.False(string.IsNullOrWhiteSpace(b!.TitleZh));
                Assert.False(string.IsNullOrWhiteSpace(b.DescZh));
            }
            Assert.Equal("支付入场费登船验货", stage1Bindings[stage1Entries[0].InstanceId].TitleZh);
            Assert.Equal("码头快速倒卖", stage1Bindings[stage1Entries[1].InstanceId].TitleZh);
            Assert.Equal("向港务局密报", stage1Bindings[stage1Entries[2].InstanceId].TitleZh);

            // 验证 /api/mods/active-bindings 在无 Bearer Token、仅携带 X-Account-Id 时精准定位目标局并返回全部步骤绑定
            using (var reqByAid = new HttpRequestMessage(HttpMethod.Get, "/api/mods/active-bindings"))
            {
                reqByAid.Headers.Add("X-Account-Id", targetAcc.AccountId.ToString("N"));
                using var resp = await http.SendAsync(reqByAid);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.Equal(run.RunId, doc.RootElement.GetProperty("runId").GetString());
                var bindingsEl = doc.RootElement.GetProperty("bindings");
                Assert.True(bindingsEl.TryGetProperty(stage1Entries[0].InstanceId, out var step0El));
                Assert.Equal("支付入场费登船验货", step0El.GetProperty("titleZh").GetString());
            }

            // 验证仅携带 URL 编码中文用户名头 X-Bazaar-Username-Utf8（无 Token、无 X-Account-Id）同样精准命中
            using (var reqByName = new HttpRequestMessage(HttpMethod.Get, "/api/mods/active-bindings"))
            {
                reqByName.Headers.Add(CustomRuleEndpoints.UsernameUtf8Header, Uri.EscapeDataString(targetAcc.Username));
                using var resp = await http.SendAsync(reqByName);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.Equal(run.RunId, doc.RootElement.GetProperty("runId").GetString());
                Assert.True(doc.RootElement.GetProperty("bindings").TryGetProperty(stage1Entries[1].InstanceId, out _));
            }

            // 2. 点击第一层左选项 step_inspect_cargo（付费 6 金）跳转第二层密室 event_smuggler_vault（借壳 Apothecary）
            int revStage1 = run.VisualBindingsRevision;
            Assert.Null(engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stage1Entries[0].InstanceId) }).Error);

            Assert.Equal(SmugglerVaultId, run.CurrentEncounterId);
            Assert.True(run.VisualBindingsRevision > revStage1, "进入二段子奇遇必须再次递增 VisualBindingsRevision");
            Assert.Equal(3, run.SelectionSet.Count);

            var stage2Entries = run.SelectionSet.Select(id => run.Cards[id]).ToList();
            Assert.Equal(
                new[] { StepClaimCurioId, StepOverclockWeaponId, StepTakeManifestGoldId },
                stage2Entries.Select(e => e.CustomCardId).ToArray());

            // 模拟失效过期 Bearer Token + 有效 X-Account-Id：同样精准命中第二层全部 3 张密室步骤绑定
            using (var reqStaleToken = new HttpRequestMessage(HttpMethod.Get, "/api/mods/active-bindings"))
            {
                reqStaleToken.Headers.Add("Authorization", "Bearer expired_stale_token_xxx");
                reqStaleToken.Headers.Add("X-Account-Id", targetAcc.AccountId.ToString("N"));
                using var resp = await http.SendAsync(reqStaleToken);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                Assert.Equal(run.RunId, doc.RootElement.GetProperty("runId").GetString());
                var bindingsEl = doc.RootElement.GetProperty("bindings");
                Assert.Equal("提走星港奇物箱", bindingsEl.GetProperty(stage2Entries[0].InstanceId).GetProperty("titleZh").GetString());
                Assert.Equal("黑市走私超频改装", bindingsEl.GetProperty(stage2Entries[1].InstanceId).GetProperty("titleZh").GetString());
                Assert.Equal("截留走私账本与金砖", bindingsEl.GetProperty(stage2Entries[2].InstanceId).GetProperty("titleZh").GetString());
            }
        }
        finally
        {
            if (sidOther != null) SessionRegistry.Detach(sidOther);
            if (sidTarget != null) SessionRegistry.Detach(sidTarget);
            try { await app.StopAsync(); } catch { }
            try { await app.DisposeAsync(); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ── 5. Bug 8 根因 3：客户端 1500ms 节流窗内高频 rev 变更必达尾随补拉 ───────

    [Fact]
    public async Task ClientSync_HighFrequencyVisualBindingsRev_NeverDropsTrailingRev()
    {
        int serverRev = 1;
        int fetchedRev1Count = 0;
        int fetchedRev3Count = 0;

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.MapGet("/api/mods/active-bindings", (HttpContext ctx) =>
        {
            int curRev = Volatile.Read(ref serverRev);
            string etag = ModEndpoints.ComputeActiveBindingsEtag("run_bug8_rev", curRev, "modset-bug8");
            ctx.Response.Headers["X-Visual-Bindings-Rev"] = curRev.ToString();
            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

            if (ModEndpoints.MatchesIfNoneMatchHeader(ctx.Request.Headers[HeaderNames.IfNoneMatch].ToString(), etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            if (curRev == 1)
                Interlocked.Increment(ref fetchedRev1Count);
            if (curRev == 3)
                Interlocked.Increment(ref fetchedRev3Count);

            return Results.Json(new
            {
                ok = true,
                runId = "run_bug8_rev",
                revision = curRev,
                modSetHash = "modset-bug8",
                bindingCount = 1,
                bindings = new Dictionary<string, object>
                {
                    [$"stp_rev_{curRev}"] = new
                    {
                        instanceId = $"stp_rev_{curRev}",
                        modId = "bazaar-chronicles-sample",
                        customId = StepClaimCurioId,
                        baseVisualTemplateId = "0c71aef1-c049-483a-b9a0-19c5005b4fc7",
                        cardType = "EncounterStep",
                        titleZh = $"步骤-v{curRev}",
                        descZh = $"描述-v{curRev}",
                        isCustomBorrowShell = true,
                    }
                },
                templateCatalog = Array.Empty<object>(),
            });
        });

        await app.StartAsync();
        string baseUrl = app.Urls.First();

        // 临时重定向 BazaarLauncherPlugin.ServerBase 到本地测试服
        Type pluginType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.BazaarLauncherPlugin", throwOnError: true)!;
        FieldInfo serverBaseField = pluginType.GetField("ServerBase", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!;
        object? oldServerBase = serverBaseField.GetValue(null);
        string tempDir = Path.Combine(Path.GetTempPath(), "bug8_rev_cfg_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(tempDir);

        Type syncType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Core.ModContentSyncClient", throwOnError: true)!;
        object syncInst = syncType.GetProperty("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        PropertyInfo throttleProp = syncType.GetProperty("RevSyncThrottleWindowMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
        int oldThrottle = (int)throttleProp.GetValue(syncInst)!;

        try
        {
            Assembly bepAsm = serverBaseField.FieldType.Assembly;
            Type configFileType = bepAsm.GetType("BepInEx.Configuration.ConfigFile", throwOnError: true)!;
            object cfgFile = Activator.CreateInstance(configFileType, new object[] { Path.Combine(tempDir, "launcher.cfg"), false })!;
            MethodInfo bindStringM = configFileType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Single(m => m.Name == "Bind"
                    && m.IsGenericMethodDefinition
                    && m.GetParameters().Length == 4
                    && m.GetParameters()[0].ParameterType == typeof(string)
                    && m.GetParameters()[3].ParameterType == typeof(string))
                .MakeGenericMethod(typeof(string));
            serverBaseField.SetValue(null, bindStringM.Invoke(cfgFile, new object[] { "General", "ServerBase", baseUrl, "bug8-test" }));

            MethodInfo returnMenuM = syncType.GetMethod("OnReturnedToMainMenu", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            MethodInfo notifyRevM = syncType.GetMethod("NotifyVisualBindingsRevObserved", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)!;
            FieldInfo lastRevF = syncType.GetField("_lastVisualBindingsRev", BindingFlags.NonPublic | BindingFlags.Instance)!;
            FieldInfo revTickF = syncType.GetField("_lastRevSyncTickMs", BindingFlags.NonPublic | BindingFlags.Instance)!;

            returnMenuM.Invoke(syncInst, null);
            revTickF.SetValue(syncInst, 0L);
            throttleProp.SetValue(syncInst, 220);

            // T=0: 观测到 rev=1（立即同步），等待首拉完成以稳定进入 220ms 节流窗
            notifyRevM.Invoke(syncInst, new object[] { "1" });
            var rev1Deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < rev1Deadline && Volatile.Read(ref fetchedRev1Count) == 0)
            {
                await Task.Delay(10);
            }
            Assert.True(Volatile.Read(ref fetchedRev1Count) >= 1, "首次 rev=1 同步未触发");

            // 仍在 220ms 节流窗内：服务端快速切到 rev=2（进走私船）与 rev=3（进密室）
            Volatile.Write(ref serverRev, 2);
            notifyRevM.Invoke(syncInst, new object[] { "2" });

            await Task.Delay(15);
            Volatile.Write(ref serverRev, 3);
            notifyRevM.Invoke(syncInst, new object[] { "3" });

            // 等待尾随补拉自动拉到 rev=3 且客户端状态同步完成
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline
                && (Volatile.Read(ref fetchedRev3Count) == 0
                    || !string.Equals(lastRevF.GetValue(syncInst)?.ToString(), "3", StringComparison.Ordinal)))
            {
                await Task.Delay(25);
            }

            Assert.True(Volatile.Read(ref fetchedRev3Count) >= 1, "节流窗内的高频 rev=3 绝不能被静默丢弃，必须触发尾随补拉");
            Assert.Equal("3", lastRevF.GetValue(syncInst)?.ToString());
        }
        finally
        {
            throttleProp.SetValue(syncInst, oldThrottle);
            serverBaseField.SetValue(null, oldServerBase);
            try { await app.StopAsync(); } catch { }
            try { await app.DisposeAsync(); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ── 6. Bug 8 根因 4 & 5：RewardController 钩子签名零失配 + 悬停补拉探测 ───

    [Fact]
    public void ClientVisualHooks_RewardControllerAndLocalizationTooltip_ZeroSignatureMismatch()
    {
        const BindingFlags staticAny = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;

        Type visualType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Modules.CustomContentVisualModule", throwOnError: true)!;
        Type patcherType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Core.SafeHarmonyPatcher", throwOnError: true)!;
        MethodInfo validateM = patcherType.GetMethod("ValidateHookMethod", staticAny)!;

        MethodInfo rewardSetupPostfix = visualType.GetMethod("RewardControllerSetupPostfix", staticAny)!;
        MethodInfo rewardCleanupPrefix = visualType.GetMethod("RewardControllerCleanupPrefix", staticAny)!;
        Assert.NotNull(rewardSetupPostfix);
        Assert.NotNull(rewardCleanupPrefix);

        // 动态派生自 Launcher 所引用的真实 UnityEngine.Component，严格校验 Harmony __instance / __1 / __result 签名兼容性
        Type unityComponentType = rewardSetupPostfix.GetParameters()[0].ParameterType;
        var dynAsm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Bug8RewardHookVerifyDyn"), AssemblyBuilderAccess.Run);
        var dynMod = dynAsm.DefineDynamicModule("Main");
        var tb = dynMod.DefineType("MockRewardControllerTarget", TypeAttributes.Public | TypeAttributes.Class, unityComponentType);

        var setupMb = tb.DefineMethod("Setup", MethodAttributes.Public, typeof(Task), new[] { typeof(string), typeof(object) });
        var setupIl = setupMb.GetILGenerator();
        setupIl.Emit(OpCodes.Call, typeof(Task).GetProperty(nameof(Task.CompletedTask))!.GetGetMethod()!);
        setupIl.Emit(OpCodes.Ret);

        var cleanupMb = tb.DefineMethod("Cleanup", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
        cleanupMb.GetILGenerator().Emit(OpCodes.Ret);

        Type mockRewardType = tb.CreateType()!;
        MethodInfo rewardSetupTarget = mockRewardType.GetMethod("Setup")!;
        MethodInfo rewardCleanupTarget = mockRewardType.GetMethod("Cleanup")!;

        object?[] setupArgs = { rewardSetupTarget, rewardSetupPostfix, "Postfix", null };
        Assert.True((bool)validateM.Invoke(null, setupArgs)!, $"RewardControllerSetupPostfix 签名校验失败: {setupArgs[3]}");

        object?[] cleanupArgs = { rewardCleanupTarget, rewardCleanupPrefix, "Prefix", null };
        Assert.True((bool)validateM.Invoke(null, cleanupArgs)!, $"RewardControllerCleanupPrefix 签名校验失败: {cleanupArgs[3]}");

        // 验证 ModContentSyncClient.HasAnyDonorTemplates 属性与 LocalizationOverlayModule.TryExtractCardMetadata 入口齐备
        Type syncType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Core.ModContentSyncClient", throwOnError: true)!;
        Assert.NotNull(syncType.GetProperty("HasAnyDonorTemplates", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance));

        Type l10nType = _launcherFx.LauncherAssembly.GetType("BazaarLauncher.Modules.LocalizationOverlayModule", throwOnError: true)!;
        Assert.NotNull(l10nType.GetMethod("TryExtractCardMetadata", staticAny));
    }
}
