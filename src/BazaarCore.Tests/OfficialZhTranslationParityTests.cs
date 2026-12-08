using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BazaarCore.Models;
using BazaarCore.Tests.TestInfrastructure;
using BazaarServer.Planner;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 回归防漂移测试：直接从官方 zh-CN.bytes（SQLite MD5 词库）读取权威译名，
/// 断言 BazaarCore / BazaarServer(编排台与工坊) / BazaarLauncher(PvP 铭牌与 CustomGameplayUI 兜底表) 全部核心译名与官方严格一致。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class OfficialZhTranslationParityTests : IClassFixture<Wave2CLauncherAssemblyFixture>
{
    private readonly Wave2CLauncherAssemblyFixture _fx;

    public OfficialZhTranslationParityTests(Wave2CLauncherAssemblyFixture fx)
    {
        _fx = fx;
    }

    private static string ResolveOfficialZhBytesPath()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "dist", "data", "translations", "zh-CN.bytes");
            if (File.Exists(candidate)) return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException("未找到 dist/data/translations/zh-CN.bytes");
    }

    private static Dictionary<string, string> LoadOfficialTranslations(params string[] englishKeys)
    {
        string dbPath = ResolveOfficialZhBytesPath();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT text FROM translation WHERE hash = $h";
        var p = cmd.CreateParameter();
        p.ParameterName = "$h";
        cmd.Parameters.Add(p);

        foreach (string key in englishKeys)
        {
            byte[] hashBytes = MD5.HashData(Encoding.UTF8.GetBytes(key));
            p.Value = Convert.ToHexString(hashBytes).ToLowerInvariant();
            object? val = cmd.ExecuteScalar();
            if (val is string s && !string.IsNullOrWhiteSpace(s))
            {
                result[key] = s;
            }
        }
        return result;
    }

    [Fact]
    public void AllEnchantments_InCoreAndLauncher_MatchOfficialZhBytes()
    {
        string[] all16 =
        [
            "Fiery", "Toxic", "Shielded", "Heavy", "Icy", "Turbo", "Restorative",
            "Deadly", "Golden", "Radiant", "Obsidian", "Shiny", "Mossy",
            "Mystical", "Ethereal", "Tiny"
        ];
        var official = LoadOfficialTranslations(all16);

        Type uiType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        MethodInfo findEnchant = uiType.GetMethod("FindEnchantLabel", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.NotNull(findEnchant);

        foreach (string ench in all16)
        {
            Assert.True(official.TryGetValue(ench, out string? expectedZh), $"官方 zh-CN.bytes 缺少附魔键: {ench}");
            string coreActual = EnchantmentNames.GetChineseName(ench);
            Assert.StartsWith(expectedZh!, coreActual, StringComparison.Ordinal);

            string launcherActual = (string)findEnchant.Invoke(null, new object[] { ench })!;
            Assert.Equal(expectedZh!, launcherActual);
        }
    }

    [Fact]
    public void PlayerSelectableEnchantmentLists_ExcludeDeprecatedZeroEffectEnchantments()
    {
        string[] deprecated = ["Ethereal", "Mystical"];
        string[] active14WithTiny =
        [
            "Fiery", "Toxic", "Shielded", "Heavy", "Icy", "Turbo", "Restorative",
            "Deadly", "Golden", "Radiant", "Obsidian", "Shiny", "Mossy", "Tiny"
        ];

        // 1. BazaarLauncher CustomGameplayUI 玩家附魔下拉选项：保留 ""（无附魔）+ 13 种常规附魔 + Tiny（迷你），仅隐藏 Ethereal / Mystical
        Type uiType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        FieldInfo? enchField = uiType.GetField("Enchantments", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(enchField);
        var entries = ((Array)enchField!.GetValue(null)!).Cast<object>().ToList();
        var keys = new List<string>(entries.Count);
        foreach (object entry in entries)
        {
            var item1 = entry.GetType().GetField("Item1")!.GetValue(entry) as string ?? string.Empty;
            keys.Add(item1);
        }

        Assert.Equal(15, keys.Count);
        Assert.Equal(string.Empty, keys[0]);
        foreach (string active in active14WithTiny)
        {
            Assert.Contains(active, keys, StringComparer.OrdinalIgnoreCase);
        }
        foreach (string dep in deprecated)
        {
            Assert.DoesNotContain(dep, keys, StringComparer.OrdinalIgnoreCase);
        }

        // 2. BazaarCore ModRuleCatalog / EnchantmentNames.All 仅含 13 种官方常规附魔，不含 Ethereal / Mystical
        Assert.Equal(13, EnchantmentNames.All.Length);
        foreach (string dep in deprecated)
        {
            Assert.DoesNotContain(dep, EnchantmentNames.All, StringComparer.OrdinalIgnoreCase);
        }

        // 3. 编排器前端（src/BazaarServer 与 dist/server-linux 两份 planner.js）保留 Tiny 且排除 Ethereal / Mystical
        string repoRoot = TestDataLocator.ResolveRepoRoot();
        foreach (string relPath in new[]
        {
            Path.Combine("src", "BazaarServer", "wwwroot", "planner", "planner.js"),
            Path.Combine("dist", "server-linux", "wwwroot", "planner", "planner.js"),
        })
        {
            string fullPath = Path.Combine(repoRoot, relPath);
            if (!File.Exists(fullPath)) continue;
            string js = File.ReadAllText(fullPath, Encoding.UTF8);

            var match = System.Text.RegularExpressions.Regex.Match(
                js,
                @"const\s+SELECTABLE_ENCHANTMENTS\s*=\s*\[(?<body>[^\]]+)\]",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(match.Success, $"{relPath} 应声明 SELECTABLE_ENCHANTMENTS 列表");
            string body = match.Groups["body"].Value;
            foreach (string active in active14WithTiny)
            {
                Assert.Contains($"'{active}'", body, StringComparison.OrdinalIgnoreCase);
            }
            foreach (string dep in deprecated)
            {
                Assert.DoesNotContain($"'{dep}'", body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain($"\"{dep}\"", body, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Contains("DEPRECATED_ENCHANTMENTS", js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AllHeroesTiersTagsAndKeywords_MatchOfficialZhBytes()
    {
        string[] keys =
        [
            "Vanessa", "Pygmalien", "Dooley", "Mak", "Jules", "Stelle", "Karnok", "The Dragons",
            "Bronze", "Silver", "Gold", "Diamond", "Legendary",
            "Aquatic", "Friend", "Reagent", "Merchant", "Dragon",
            "Regen", "Tiny", "Apprentice Merchant"
        ];
        var official = LoadOfficialTranslations(keys);

        Type nameplateType = _fx.LauncherAssembly.GetType("BazaarLauncher.Modules.PvpNameplateFormatter", throwOnError: true)!;
        MethodInfo fmtOpp = nameplateType.GetMethod(
            "FormatOpponentName",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(bool), typeof(bool) },
            null)!;
        MethodInfo fmtTitle = nameplateType.GetMethod(
            "FormatTitleOrRankLabel",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(bool) },
            null)!;
        Type uiType = _fx.LauncherAssembly.GetType("BazaarLauncher.CustomGameplayUI", throwOnError: true)!;
        MethodInfo fmtHero = uiType.GetMethod("FormatHeroZh", BindingFlags.NonPublic | BindingFlags.Static)!;

        // 英雄（含 Stelle=斯黛尔）
        foreach (string hero in new[] { "Vanessa", "Pygmalien", "Dooley", "Mak", "Jules", "Stelle", "Karnok" })
        {
            string expected = official[hero];
            Assert.Equal(expected, PlannerCatalogConstants.GetHeroNameZh(hero));
            Assert.Equal(expected, (string)fmtOpp.Invoke(null, new object[] { $"{hero} (Normal)", true, false })!);
            Assert.Equal(expected, (string)fmtHero.Invoke(null, new object[] { hero })!);
            Assert.StartsWith(expected, HeroNames.GetHeroProfile(hero).DisplayName, StringComparison.Ordinal);
        }

        // 品阶（含 Legendary=传奇）
        Assert.Equal(official["Bronze"], CardTier.Bronze.ToChineseName());
        Assert.Equal(official["Silver"], CardTier.Silver.ToChineseName());
        Assert.Equal(official["Gold"], CardTier.Gold.ToChineseName());
        Assert.Equal(official["Diamond"], CardTier.Diamond.ToChineseName());
        Assert.Equal(official["Legendary"], CardTier.Legendary.ToChineseName());

        // 编排台标签 / 词条 / 开关
        Assert.Equal(official["Aquatic"], PlannerCatalogConstants.EditableExtraTagNameZhById["Aquatic"]);
        Assert.Equal(official["Dragon"], PlannerCatalogConstants.EditableExtraTagNameZhById["Dragon"]);
        Assert.Equal(official["Regen"], PlannerCatalogConstants.AttributeLabelsZh["RegenApplyAmount"]);
        Assert.Equal(official["Tiny"], PlannerCatalogConstants.EditableToggleLabelsZh["Tiny"]);

        // PvP 默认头衔（Apprentice Merchant=商人学徒）
        Assert.Equal(official["Apprentice Merchant"], (string)fmtTitle.Invoke(null, new object[] { "Apprentice Merchant", true })!);
        Assert.Equal(official["Apprentice Merchant"], (string)fmtTitle.Invoke(null, new object[] { "", true })!);

        // 客户端搜索结果多英雄折叠与尺寸官方译名
        MethodInfo fmtHeroList = uiType.GetMethod("FormatHeroListZh", BindingFlags.NonPublic | BindingFlags.Static)!;
        MethodInfo fmtSize = uiType.GetMethod("TranslateSizeZh", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.Equal("皮格马利翁", (string)fmtHeroList.Invoke(null, new object[] { "Pygmalien" })!);
        Assert.Equal("斯黛尔", (string)fmtHeroList.Invoke(null, new object[] { "Stelle" })!);
        Assert.Equal("通用", (string)fmtHeroList.Invoke(null, new object[] { "Common" })!);
        Assert.Equal("双龙、皮格马利翁", (string)fmtHeroList.Invoke(null, new object[] { "Hero8,Pygmalien" })!);
        Assert.Equal("全英雄", (string)fmtHeroList.Invoke(null, new object[] { "Pygmalien,Vanessa,Dooley,Jules,Stelle,Mak,Karnok,Hero8" })!);
        Assert.Equal("小型", (string)fmtSize.Invoke(null, new object[] { "Small" })!);
        Assert.Equal("中型", (string)fmtSize.Invoke(null, new object[] { "Medium" })!);
        Assert.Equal("大型", (string)fmtSize.Invoke(null, new object[] { "Large" })!);
    }
}
