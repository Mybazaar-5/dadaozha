using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;

namespace BazaarCore.Tests;

/// <summary>
/// 视觉换肤工坊（Visual Skin Studio）与 10 门禁全能升级定向验收测试：
/// 1. 内置示例包 mods/vanessa-anime-skin 10/10 门禁满分通过，纯视觉旁路免幽灵池隔离且 Gate #9 免压测自动 PASS；
/// 2. IsVisualOnly=true 夹带数值/玩法补丁被 Gate #1 精准拦截；
/// 3. HeroPortraitOverride 英雄白名单/缩放偏移越界（Gate #1）与同英雄防重（Gate #2）精准拦截；
/// 4. 官方 6 档 Priority 严格枚举校验（Gate #4）与 Immediate 缺冷却/上限防死循环拦截（Gate #5）；
/// 5. ModRegistry 加载 vanessa-anime-skin 零污染原版 CardTemplate，且导出 hero_portrait:Vanessa 视觉绑定。
/// </summary>
[Xunit.Collection("GlobalStaticState")]
public sealed class VisualSkinStudioTests
{
    private const string CutlassTemplateId = "1b955b8d-0ea6-4437-935c-d588be5898c1";
    private const string CrowsNestTemplateId = "4a30e8b0-f1d1-44c0-b2a7-0a8d12c1e297";

    private static readonly Lazy<SharedContext> Shared = new(LoadShared);

    private sealed record SharedContext(
        string RepoRoot,
        string DataRoot,
        string ModsRoot,
        GameDataRepository RawRepo,
        HashSet<string> ValidWhitelist);

    private static SharedContext LoadShared()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var wl = shared.CreateValidCardIdsCopy();
        Assert.True(wl.Count >= 3000);
        return new SharedContext(shared.RepoRoot, shared.DataDir, shared.ModsRoot, shared.Repo, wl);
    }

    [Fact]
    public void Test01_VanessaAnimeSkin_PassesAllTenGates_AndBypassesGhostPoolIsolation()
    {
        var data = Shared.Value;
        var scanIssues = new List<ModValidationIssue>();
        var skinDir = Path.Combine(data.RepoRoot, "mods", "vanessa-anime-skin");
        Assert.True(Directory.Exists(skinDir), $"示例皮肤包目录不存在: {skinDir}");

        var pkg = ModLoader.LoadSinglePackage(skinDir, "vanessa-anime-skin", scanIssues);
        Assert.NotNull(pkg);
        Assert.Empty(scanIssues.Where(i => i.Severity == ModValidationSeverity.Error));

        // 1. 纯视觉判定与幽灵池隔离旁路
        Assert.True(pkg!.Manifest.IsVisualOnly);
        Assert.True(pkg.IsVisualOnly);
        Assert.False(pkg.Manifest.ForcesGhostPoolIsolation);
        Assert.Single(pkg.HeroPortraits);
        Assert.Equal("Vanessa", pkg.HeroPortraits[0].Hero);
        Assert.Equal(8, pkg.Patches.Count);
        Assert.All(pkg.Patches, p => Assert.True(p.IsVisualArtOnly, $"补丁 {p.TargetTemplateId} 应判定为纯换图补丁"));

        // 2. 视觉绑定（1 英雄立绘 + 8 核心卡图）
        Assert.True(pkg.VisualBindingsByCustomId.TryGetValue("hero_portrait:Vanessa", out var heroBinding));
        Assert.Equal("HeroPortrait", heroBinding!.VisualTarget);
        Assert.True(heroBinding.HeroPortraitHideAnimatedSpine == true);
        Assert.Equal("assets/hero_vanessa.png", heroBinding.CustomArtFile);
        Assert.True(pkg.VisualBindingsByCustomId.ContainsKey(CutlassTemplateId));
        Assert.True(pkg.VisualBindingsByCustomId.ContainsKey(CrowsNestTemplateId));

        // 3. 10 门禁全量验收
        var report = ModValidator.RunTenGateValidation(
            pkg,
            Array.Empty<ModPackage>(),
            data.RawRepo,
            data.ValidWhitelist,
            combatMatches: 10,
            combatSeed: 20261212,
            runDynamicGates: true);

        Assert.True(
            report.Passed,
            report.SummaryZh + " | " + string.Join("; ", report.Gates.SelectMany(g => g.Issues).Select(i => $"{i.Code}:{i.Message}")));
        Assert.Equal(0, report.ErrorCount);
        Assert.Equal(10, report.Gates.Count);
        Assert.All(report.Gates, g => Assert.Equal("PASS", g.Status));

        // 纯视觉皮肤包 Gate #9 应免 50 场战斗压测直接 PASS
        var gate9 = report.Gates.Single(g => g.GateId == 9);
        Assert.Equal("PASS", gate9.Status);
        Assert.Null(report.CombatStressReport);
    }

    [Fact]
    public void Test02_VisualOnlyMod_RejectsGameplayPatchMutation_InGate1()
    {
        var data = Shared.Value;
        var badVisualPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "bad-visual-cheat",
                Name = "伪装视觉数值改卡包",
                Version = "1.0.0",
                Scope = "cosmetic-only",
                IsVisualOnly = true
            }
        };
        badVisualPkg.Patches.Add(new CardPatchDefinition
        {
            TargetTemplateId = CutlassTemplateId,
            CustomArtFile = "assets/card_cutlass.png",
            TierAttributeOverrides = new Dictionary<string, Dictionary<string, double>>
            {
                ["Bronze"] = new() { ["DamageAmount"] = 9999 }
            }
        });

        Assert.False(badVisualPkg.Patches[0].IsVisualArtOnly);
        Assert.False(badVisualPkg.IsVisualOnly);

        var report = ModValidator.RunTenGateValidation(
            badVisualPkg,
            Array.Empty<ModPackage>(),
            data.RawRepo,
            data.ValidWhitelist,
            runDynamicGates: false);

        Assert.False(report.Passed);
        var gate1 = report.Gates.Single(g => g.GateId == 1);
        Assert.Equal("FAIL", gate1.Status);
        Assert.Contains(gate1.Issues, i => i.Severity == ModValidationSeverity.Error);
    }

    [Fact]
    public void Test03_HeroPortraitOverride_ValidatesWhitelistRangeAndDuplicates()
    {
        var data = Shared.Value;
        var badPortraitPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "bad-hero-portrait",
                Name = "非法立绘配置包",
                Version = "1.0.0",
                Scope = "cosmetic-only",
                IsVisualOnly = true
            }
        };
        badPortraitPkg.HeroPortraits.Add(new HeroPortraitOverride
        {
            Hero = "UnknownHero99",
            CustomArtFile = "assets/hero_unknown.png",
            Scale = 5.0f,
            OffsetX = 9.0f
        });
        badPortraitPkg.HeroPortraits.Add(new HeroPortraitOverride
        {
            Hero = "Vanessa",
            CustomArtFile = "assets/v1.png",
            Scale = 1.0f
        });
        badPortraitPkg.HeroPortraits.Add(new HeroPortraitOverride
        {
            Hero = "Vanessa",
            CustomArtFile = "assets/v2.png",
            Scale = 1.1f
        });

        var report = ModValidator.RunTenGateValidation(
            badPortraitPkg,
            Array.Empty<ModPackage>(),
            data.RawRepo,
            data.ValidWhitelist,
            runDynamicGates: false);

        Assert.False(report.Passed);
        var gate1 = report.Gates.Single(g => g.GateId == 1);
        var gate2 = report.Gates.Single(g => g.GateId == 2);
        Assert.Equal("FAIL", gate1.Status);
        Assert.Equal("FAIL", gate2.Status);
    }

    [Fact]
    public void Test04_MechanicPriority_ValidatesSixOfficialTiers_AndBlocksUnguardedImmediate()
    {
        var data = Shared.Value;

        // 1. 6 档官方 Priority 全部合法（Immediate 配 InternalCooldownMs 应放行）
        string[] officialTiers = ["Immediate", "Highest", "High", "Medium", "Low", "Lowest"];
        var goodPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "priority-six-tiers",
                Name = "6档优先级测试",
                Version = "1.0.0",
                Scope = "multiplayer-safe"
            }
        };
        for (int idx = 0; idx < officialTiers.Length; idx++)
        {
            goodPkg.Mechanics.Add(new MechanicDefinition
            {
                Id = $"priority-six-tiers:m_{idx}",
                NameZh = $"机制{idx}",
                Hooks = new List<MechanicHookDefinition>
                {
                    new()
                    {
                        Hook = "OnFightStart",
                        Priority = officialTiers[idx],
                        InternalCooldownMs = officialTiers[idx] == "Immediate" ? 250 : null,
                        Steps = new List<MechanicStep>
                        {
                            new() { Op = "DealDamage", Target = "Enemy", Amount = new MechanicValueExpr { Const = 5 } }
                        }
                    }
                }
            });
        }

        var goodReport = ModValidator.RunTenGateValidation(
            goodPkg,
            Array.Empty<ModPackage>(),
            data.RawRepo,
            data.ValidWhitelist,
            runDynamicGates: false);

        var goodGate4 = goodReport.Gates.Single(g => g.GateId == 4);
        var goodGate5 = goodReport.Gates.Single(g => g.GateId == 5);
        Assert.Equal("PASS", goodGate4.Status);
        Assert.Equal("PASS", goodGate5.Status);

        // 2. 非法 Priority 枚举 -> Gate #4 拦截；Immediate 无冷却/无上限 -> Gate #5 拦截
        var badPkg = new ModPackage
        {
            RootDirectory = Path.GetTempPath(),
            Manifest = new ModManifest
            {
                Id = "priority-bad-cases",
                Name = "非法优先级测试",
                Version = "1.0.0",
                Scope = "multiplayer-safe"
            }
        };
        badPkg.Mechanics.Add(new MechanicDefinition
        {
            Id = "priority-bad-cases:m_invalid_enum",
            NameZh = "非法枚举",
            Hooks = new List<MechanicHookDefinition>
            {
                new()
                {
                    Hook = "OnCardFired",
                    Priority = "UltraMegaHigh",
                    Steps = new List<MechanicStep>
                    {
                        new() { Op = "DealDamage", Target = "Enemy", Amount = new MechanicValueExpr { Const = 5 } }
                    }
                }
            }
        });
        badPkg.Mechanics.Add(new MechanicDefinition
        {
            Id = "priority-bad-cases:m_immediate_loop",
            NameZh = "无防护Immediate",
            Hooks = new List<MechanicHookDefinition>
            {
                new()
                {
                    Hook = "OnCardFired",
                    Priority = "Immediate",
                    Steps = new List<MechanicStep>
                    {
                        new() { Op = "DealDamage", Target = "Enemy", Amount = new MechanicValueExpr { Const = 5 } }
                    }
                }
            }
        });

        var badReport = ModValidator.RunTenGateValidation(
            badPkg,
            Array.Empty<ModPackage>(),
            data.RawRepo,
            data.ValidWhitelist,
            runDynamicGates: false);

        Assert.False(badReport.Passed);
        Assert.Equal("FAIL", badReport.Gates.Single(g => g.GateId == 4).Status);
        Assert.Equal("FAIL", badReport.Gates.Single(g => g.GateId == 5).Status);
    }

    [Fact]
    public void Test05_ModRegistry_LoadsVanessaAnimeSkin_WithZeroVanillaCardMutation()
    {
        var data = Shared.Value;
        var skinDir = Path.Combine(data.RepoRoot, "mods", "vanessa-anime-skin");
        var scanIssues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(skinDir, "vanessa-anime-skin", scanIssues);
        Assert.NotNull(pkg);

        // 记录加载前的原版 Cutlass 属性快照
        var vanillaBefore = data.RawRepo.GetCard(CutlassTemplateId);
        Assert.NotNull(vanillaBefore);
        double damageBefore = vanillaBefore!.Tiers!["Bronze"].Attributes!.GetValueOrDefault("DamageAmount");

        var repoCopy = data.RawRepo.CreateWithOverlay(Array.Empty<CardTemplate>());
        var registry = new ModRegistry(repoCopy, data.ValidWhitelist);
        var loadReport = registry.LoadPackages([pkg!]);
        Assert.NotNull(loadReport);

        Assert.Single(registry.LoadedPackages);
        Assert.True(registry.LoadedPackages[0].IsVisualOnly);
        Assert.False(registry.LoadedPackages[0].Manifest.ForcesGhostPoolIsolation);

        // 原版 Cutlass 数值完全零污染
        var vanillaAfter = repoCopy.GetCard(CutlassTemplateId);
        Assert.NotNull(vanillaAfter);
        Assert.Equal(damageBefore, vanillaAfter!.Tiers!["Bronze"].Attributes!.GetValueOrDefault("DamageAmount"));

        // 视觉绑定成功注册
        Assert.True(registry.VisualBindingsByCustomId.ContainsKey("hero_portrait:Vanessa"));
        Assert.True(registry.VisualBindingsByCustomId.ContainsKey(CutlassTemplateId));
    }
}
