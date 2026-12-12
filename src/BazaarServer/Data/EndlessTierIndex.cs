using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;

namespace BazaarServer.Data;

/// <summary>
/// 无尽模式离线梯队索引与战斗技能精选库（加载 <c>endless_ghost_tiers.json</c> 与 <c>endless_combat_skills.json</c>）：
/// 1) 启动时校验 <c>ghostPoolSha256</c> 与当前 <c>ghost_pool_balanced.jsonl</c> 指纹是否一致，漂移时输出清晰告警而不阻断运行；
/// 2) 提供 T0~T3 分层抽选比例、5/10 关台阶、20 技能硬上限补发、Day 50+ 对手非对称战斗海克斯白名单抽取。
/// </summary>
public sealed class EndlessTierIndex
{
    public const int HardMaxOpponentSkills = 20;

    public sealed record BoardTierEntry(int Tier, int Elo, double WinRate, int Ttk, string[] Tags);

    private sealed class GhostTierFileDto
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("ghostPoolSha256")] public string? GhostPoolSha256 { get; set; }
        [JsonPropertyName("totalBoards")] public int TotalBoards { get; set; }
        [JsonPropertyName("tiers")] public Dictionary<string, TierItemDto>? Tiers { get; set; }
    }

    private sealed class TierItemDto
    {
        [JsonPropertyName("t")] public int T { get; set; }
        [JsonPropertyName("elo")] public int Elo { get; set; }
        [JsonPropertyName("wr")] public double Wr { get; set; }
        [JsonPropertyName("ttk")] public int Ttk { get; set; }
        [JsonPropertyName("tags")] public string[]? Tags { get; set; }
    }

    private sealed class CombatSkillsFileDto
    {
        [JsonPropertyName("genericSkills")] public List<string>? Generic { get; set; }
        [JsonPropertyName("archetypeBuckets")] public Dictionary<string, List<string>>? ByArchetype { get; set; }
    }

    private readonly Dictionary<string, BoardTierEntry> _tiersByBoardId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _genericSkills = new();
    private readonly Dictionary<string, List<string>> _skillsByArchetype = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLoaded => _tiersByBoardId.Count > 0;
    public int TieredBoardCount => _tiersByBoardId.Count;
    public int CombatSkillCount => _genericSkills.Count + _skillsByArchetype.Values.Sum(v => v.Count);
    public string? ExpectedGhostPoolSha256 { get; private set; }
    public string? ActualGhostPoolSha256 { get; private set; }
    public bool GhostPoolFingerprintMatched { get; private set; } = true;

    public static EndlessTierIndex LoadFromDataDirectory(string? dataDir, string? ghostPoolPath = null, bool verifyFingerprintSync = true)
    {
        var idx = new EndlessTierIndex();
        if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
            return idx;

        string tiersPath = Path.Combine(dataDir, "endless_ghost_tiers.json");
        if (File.Exists(tiersPath))
        {
            try
            {
                var dto = JsonSerializer.Deserialize<GhostTierFileDto>(File.ReadAllText(tiersPath));
                if (dto?.Tiers != null)
                {
                    idx.ExpectedGhostPoolSha256 = dto.GhostPoolSha256;
                    foreach (var (bid, entry) in dto.Tiers)
                    {
                        if (string.IsNullOrWhiteSpace(bid) || entry == null) continue;
                        idx._tiersByBoardId[bid] = new BoardTierEntry(
                            Math.Clamp(entry.T, 0, 3),
                            entry.Elo,
                            entry.Wr,
                            entry.Ttk,
                            entry.Tags ?? Array.Empty<string>());
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EndlessTierIndex] WARNING: failed to parse {tiersPath}: {ex.Message}");
            }
        }

        string skillsPath = Path.Combine(dataDir, "endless_combat_skills.json");
        if (File.Exists(skillsPath))
        {
            try
            {
                var sdto = JsonSerializer.Deserialize<CombatSkillsFileDto>(File.ReadAllText(skillsPath));
                if (sdto?.Generic != null)
                    idx._genericSkills.AddRange(sdto.Generic.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase));
                if (sdto?.ByArchetype != null)
                {
                    foreach (var (arch, list) in sdto.ByArchetype)
                    {
                        if (string.IsNullOrWhiteSpace(arch) || list == null) continue;
                        idx._skillsByArchetype[arch] = list.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[EndlessTierIndex] WARNING: failed to parse {skillsPath}: {ex.Message}");
            }
        }

        // 启动指纹校验：ghost_pool_balanced.jsonl 变动时自动打印告警提醒重跑 rank-ghosts
        string resolvedGhostPath = !string.IsNullOrWhiteSpace(ghostPoolPath) && File.Exists(ghostPoolPath)
            ? ghostPoolPath
            : Path.Combine(dataDir, "ghost_pool_balanced.jsonl");
        if (!string.IsNullOrWhiteSpace(idx.ExpectedGhostPoolSha256) && File.Exists(resolvedGhostPath))
        {
            Action verifyAction = () =>
            {
                try
                {
                    using var stream = File.OpenRead(resolvedGhostPath);
                    byte[] hash = SHA256.HashData(stream);
                    idx.ActualGhostPoolSha256 = Convert.ToHexString(hash).ToLowerInvariant();
                    idx.GhostPoolFingerprintMatched = string.Equals(
                        idx.ExpectedGhostPoolSha256, idx.ActualGhostPoolSha256, StringComparison.OrdinalIgnoreCase);
                    if (!idx.GhostPoolFingerprintMatched)
                    {
                        Console.WriteLine(
                            $"[EndlessTierIndex] WARNING: ghost_pool_balanced.jsonl SHA256 mismatch! " +
                            $"expected={idx.ExpectedGhostPoolSha256[..12]}..., actual={idx.ActualGhostPoolSha256[..12]}... " +
                            $"请运行 `dotnet run --project src/BazaarDatasetGen -- rank-ghosts` 重建无尽 T0-T3 梯队索引。");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[EndlessTierIndex] WARNING: failed to hash {resolvedGhostPath}: {ex.Message}");
                }
            };
            if (verifyFingerprintSync)
                verifyAction();
            else
                _ = Task.Run(verifyAction);
        }

        if (idx.IsLoaded)
        {
            Console.WriteLine(
                $"[EndlessTierIndex] Loaded {idx.TieredBoardCount} tiered boards, " +
                $"{idx._genericSkills.Count} generic + {idx._skillsByArchetype.Count} archetype combat skill buckets " +
                $"(fingerprint={(idx.GhostPoolFingerprintMatched ? "OK" : "DRIFT")}).");
        }
        return idx;
    }

    public bool TryGetTier(string? boardId, out BoardTierEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(boardId) && _tiersByBoardId.TryGetValue(boardId, out var found))
        {
            entry = found;
            return true;
        }
        entry = default!;
        return false;
    }

    /// <summary>按无尽天数与 5/10 关台阶规则抽选目标梯队（T0=0 最强, T1=1, T2=2, T3=3）。</summary>
    public static int PickTargetTier(int day, Random rng)
    {
        double r = rng.NextDouble();
        if (day >= 70) return 0; // T0 100%
        if (day >= 50) return r < 0.85 ? 0 : 1; // T0 85% / T1 15%
        if (day >= 40) return r < 0.60 ? 0 : 1; // T0 60% / T1 40%
        if (day >= 30) return r < 0.30 ? 0 : 1; // T0 30% / T1 70%
        if (day >= 20)
        {
            if (r < 0.05) return 0;
            if (r < 0.60) return 1;
            return 2; // T0 5% / T1 55% / T2 40%
        }
        // Day 11~19: T1 40% / T2 60%（每 5 天关口提升 T1 权重）
        double t1Chance = day % 5 == 0 ? 0.55 : 0.40;
        return r < t1Chance ? 1 : 2;
    }

    /// <summary>计算无尽高层对手本层应追加的离线精选战斗技能数量与品阶（总技能数严格封顶 20 枚）。</summary>
    public static (int BonusCount, CardTier SkillTier) GetBonusSkillSpec(int day)
    {
        if (day >= 50) return (HardMaxOpponentSkills, CardTier.Diamond);
        if (day >= 40) return (15, CardTier.Diamond);
        if (day >= 30) return (10, CardTier.Diamond);
        if (day >= 25) return (8, CardTier.Diamond);
        if (day >= 20) return (6, CardTier.Gold);
        if (day >= 15) return (4, CardTier.Gold);
        return (3, CardTier.Gold);
    }

    /// <summary>计算 Day 50+ 无尽对手应装备的非对称战斗海克斯数量（仅从 IsOpponentCombatEligible 白名单抽选）。</summary>
    public static int GetOpponentCombatHextechCount(int day)
    {
        if (day >= 90) return 3;
        if (day >= 70) return 2;
        if (day >= 50) return 1;
        return 0;
    }

    /// <summary>
    /// 按流派标签 70% 匹配 + 30% 通用战斗技能抽取不重复强化技能，总技能数严格封顶 20 枚。
    /// </summary>
    public List<(string TemplateId, CardTier Tier)> PickBonusCombatSkills(
        ISet<string> existingSkillIds,
        IReadOnlyList<string>? boardTags,
        int day,
        Random rng,
        GameDataRepository? repo)
    {
        var result = new List<(string, CardTier)>();
        if (existingSkillIds.Count >= HardMaxOpponentSkills)
            return result;

        var (bonusTarget, skillTier) = GetBonusSkillSpec(day);
        int maxAdd = Math.Min(bonusTarget, HardMaxOpponentSkills - existingSkillIds.Count);
        if (maxAdd <= 0) return result;

        var archPool = new List<string>();
        if (boardTags is { Count: > 0 })
        {
            foreach (var tag in boardTags)
            {
                if (_skillsByArchetype.TryGetValue(tag, out var list))
                    archPool.AddRange(list);
            }
        }
        if (archPool.Count == 0 && _genericSkills.Count == 0)
            return result;

        var chosen = new HashSet<string>(existingSkillIds, StringComparer.OrdinalIgnoreCase);
        int attempts = Math.Max(maxAdd * 6, 24);
        while (result.Count < maxAdd && attempts-- > 0)
        {
            bool useArch = archPool.Count > 0 && (rng.NextDouble() < 0.70 || _genericSkills.Count == 0);
            var sourceList = useArch ? archPool : _genericSkills;
            if (sourceList.Count == 0) continue;

            string candId = sourceList[rng.Next(sourceList.Count)];
            if (!chosen.Add(candId)) continue;

            var tpl = repo?.GetCard(candId);
            if (repo != null && (tpl == null || !string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (tpl != null && MonsterPool.IsBlockedDebugOrBlankArtSkill(tpl))
                continue;

            var clampedTier = tpl != null ? SpawnQueryEngine.ClampToSupportedTier(tpl, skillTier) : skillTier;
            result.Add((candId, clampedTier));
        }
        return result;
    }

    /// <summary>
    /// 按总技能硬上限（如 BossRush 第 6-10 波 8 枚 -> 11-20 波 12 枚 -> 21-30 波 16 枚 -> 31-50 波 20 枚）
    /// 复用离线精选战斗技能库补齐技能，严格不超过 <see cref="HardMaxOpponentSkills"/>。
    /// </summary>
    public List<(string TemplateId, CardTier Tier)> PickBonusCombatSkillsUpToCap(
        ISet<string> existingSkillIds,
        IReadOnlyList<string>? boardTags,
        int totalSkillCap,
        CardTier skillTier,
        Random rng,
        GameDataRepository? repo)
    {
        var result = new List<(string, CardTier)>();
        int effectiveCap = Math.Clamp(totalSkillCap, 0, HardMaxOpponentSkills);
        int maxAdd = effectiveCap - existingSkillIds.Count;
        if (maxAdd <= 0) return result;

        var archPool = new List<string>();
        if (boardTags is { Count: > 0 })
        {
            foreach (var tag in boardTags)
            {
                if (_skillsByArchetype.TryGetValue(tag, out var list))
                    archPool.AddRange(list);
            }
        }
        if (archPool.Count == 0 && _genericSkills.Count == 0)
            return result;

        var chosen = new HashSet<string>(existingSkillIds, StringComparer.OrdinalIgnoreCase);
        int attempts = Math.Max(maxAdd * 8, 32);
        while (result.Count < maxAdd && attempts-- > 0)
        {
            bool useArch = archPool.Count > 0 && (rng.NextDouble() < 0.70 || _genericSkills.Count == 0);
            var sourceList = useArch ? archPool : _genericSkills;
            if (sourceList.Count == 0) continue;

            string candId = sourceList[rng.Next(sourceList.Count)];
            if (!chosen.Add(candId)) continue;

            var tpl = repo?.GetCard(candId);
            if (repo != null && (tpl == null || !string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (tpl != null && MonsterPool.IsBlockedDebugOrBlankArtSkill(tpl))
                continue;

            var clampedTier = tpl != null ? SpawnQueryEngine.ClampToSupportedTier(tpl, skillTier) : skillTier;
            result.Add((candId, clampedTier));
        }
        return result;
    }

    /// <summary>按指定数量从白名单（IsOpponentCombatEligible == true）抽取非对称战斗海克斯（供 BossRush 每 5 波关底 Boss 复用）。</summary>
    public static List<HextechAugmentMetadata> PickOpponentCombatHextechByCount(
        int count,
        int waveOrDay,
        Random rng,
        ISet<string>? existingIds = null)
    {
        if (count <= 0) return new List<HextechAugmentMetadata>();
        var eligible = HextechAugmentCatalog.All
            .Where(a => a.IsOpponentCombatEligible && (existingIds == null || !existingIds.Contains(a.Id)))
            .ToList();
        if (eligible.Count == 0) return new List<HextechAugmentMetadata>();

        var preferred = waveOrDay >= 30
            ? eligible.Where(a => a.Tier is HextechTier.Gold or HextechTier.Prismatic).ToList()
            : eligible;
        var pool = preferred.Count >= count ? preferred : eligible;

        var picked = new List<HextechAugmentMetadata>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int safety = pool.Count * 4;
        while (picked.Count < count && safety-- > 0)
        {
            var cand = pool[rng.Next(pool.Count)];
            if (used.Add(cand.Id))
                picked.Add(cand);
        }
        return picked;
    }

    /// <summary>从 <see cref="HextechAugmentCatalog"/> 中仅抽取标记为 <c>IsOpponentCombatEligible == true</c> 的战斗海克斯。</summary>
    public static List<HextechAugmentMetadata> PickOpponentCombatHextech(int day, Random rng, ISet<string>? existingIds = null)
    {
        int count = GetOpponentCombatHextechCount(day);
        if (count <= 0) return new List<HextechAugmentMetadata>();

        var eligible = HextechAugmentCatalog.All
            .Where(a => a.IsOpponentCombatEligible && (existingIds == null || !existingIds.Contains(a.Id)))
            .ToList();
        if (eligible.Count == 0) return new List<HextechAugmentMetadata>();

        // Day 70+ 优先金/棱彩，Day 50~69 优先金/棱彩（兜底全白名单）
        var preferred = day >= 70
            ? eligible.Where(a => a.Tier is HextechTier.Gold or HextechTier.Prismatic).ToList()
            : eligible;
        var pool = preferred.Count >= count ? preferred : eligible;

        var picked = new List<HextechAugmentMetadata>(count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int safety = pool.Count * 4;
        while (picked.Count < count && safety-- > 0)
        {
            var cand = pool[rng.Next(pool.Count)];
            if (used.Add(cand.Id))
                picked.Add(cand);
        }
        return picked;
    }
}
