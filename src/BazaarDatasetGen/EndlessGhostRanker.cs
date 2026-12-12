using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarDatasetGen;

public static class EndlessGhostRanker
{
    /// <summary>收编自 _audit/ghost_ranker 的无尽镜像离线瑞士轮循环赛定档工具（默认 --threads 12 --rounds 16）。</summary>
    public static int Run(string[] args)
    {
        
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        
        string dbPath = @"./dist\data\GameData.db";
        string ghostPath = @"./dist\data\ghost_pool_balanced.jsonl";
        string outPath = @"./dist\data\endless_ghost_tiers.json";
        
        int minDay = 10;
        int rounds = 16;
        int threads = Math.Max(4, (Environment.ProcessorCount * 3) / 4); // 12 on 16-core
        int normHp = 10_000;
        
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--threads" && i + 1 < args.Length) threads = int.Parse(args[++i]);
            else if (args[i] == "--rounds" && i + 1 < args.Length) rounds = int.Parse(args[++i]);
            else if (args[i] == "--min-day" && i + 1 < args.Length) minDay = int.Parse(args[++i]);
        }
        
        var totalSw = Stopwatch.StartNew();
        Console.WriteLine($"[RankGhosts] CPU={Environment.ProcessorCount}, Threads={threads}, Rounds={rounds}, MinDay={minDay}, NormHP={normHp}");
        
        var sw = Stopwatch.StartNew();
        var repo = GameDatabaseLoader.Load(dbPath);
        Console.WriteLine($"[RankGhosts] Loaded GameData.db in {sw.ElapsedMilliseconds}ms");
        
        sw.Restart();
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var candidates = new List<GhostEntry>(14000);
        
        using (var sr = new StreamReader(ghostPath))
        {
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                // Fast pre-filter before full JSON parse
                if (!line.Contains("\"day\":1", StringComparison.OrdinalIgnoreCase) &&
                    !line.Contains("\"day\": 1", StringComparison.OrdinalIgnoreCase))
                    continue;
        
                GhostJson? g;
                try { g = JsonSerializer.Deserialize<GhostJson>(line, jsonOpts); }
                catch { continue; }
                if (g == null || string.IsNullOrWhiteSpace(g.BoardId) || g.Day < minDay) continue;
                if (g.Items == null || g.Items.Count < 3) continue;
        
                var ps = BuildPlayerState(repo, g, normHp, out var topTags);
                if (ps == null || ps.Hand.Cards.Count < 3) continue;
        
                candidates.Add(new GhostEntry
                {
                    BoardId = g.BoardId,
                    Hero = g.Hero ?? "Unknown",
                    Day = g.Day,
                    Archetype = g.Archetype ?? "",
                    PowerBucket = g.PowerBucket ?? "",
                    ItemCount = ps.Hand.Cards.Count,
                    SkillCount = ps.Skills.Count,
                    TopTags = topTags,
                    State = ps,
                    Elo = 1500.0
                });
            }
        }
        Console.WriteLine($"[RankGhosts] Loaded & materialized {candidates.Count} Day {minDay}+ boards in {sw.ElapsedMilliseconds}ms");
        
        // Shuffle deterministically before Round 1
        var rng = new Random(20261212);
        for (int i = candidates.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
        }
        
        long totalCombats = 0;
        long totalErrors = 0;
        var po = new ParallelOptions { MaxDegreeOfParallelism = threads };
        
        for (int r = 1; r <= rounds; r++)
        {
            var rSw = Stopwatch.StartNew();
            if (r > 1)
            {
                // Swiss sort by Elo + tiny jitter to avoid rematching identical pairs every round
                candidates.Sort((a, b) =>
                {
                    double ea = a.Elo + (HashJitter(a.BoardId, r) * 18.0);
                    double eb = b.Elo + (HashJitter(b.BoardId, r) * 18.0);
                    return eb.CompareTo(ea);
                });
            }
        
            int pairCount = candidates.Count / 2;
            var deltas = new double[candidates.Count];
            var winInc = new int[candidates.Count];
            var lossInc = new int[candidates.Count];
            var drawInc = new int[candidates.Count];
            var ttkSum = new long[candidates.Count];
            long rErrors = 0;
        
            // K-factor decays gently from 36 -> 20
            double kFactor = r <= 4 ? 36.0 : (r <= 10 ? 28.0 : 20.0);
        
            Parallel.For(0, pairCount, po, p =>
            {
                int iA = p * 2;
                int iB = p * 2 + 1;
                // Alternate P1/P2 side by round parity to eliminate side bias
                bool swap = ((r + p) & 1) == 1;
                int idx1 = swap ? iB : iA;
                int idx2 = swap ? iA : iB;
                var e1 = candidates[idx1];
                var e2 = candidates[idx2];
        
                double score1;
                int durMs = 0;
                try
                {
                    int seed = HashCode.Combine(r, p, e1.BoardId, e2.BoardId);
                    var res = CombatSimulator.Simulate(
                        repo,
                        e1.State,
                        e2.State,
                        seed: seed,
                        combatType: "PVP",
                        recordTimeline: false,
                        recordEvents: false,
                        syncPermanentChanges: false,
                        modifiers: null,
                        sandstormEnabled: true,
                        computePostCombatSyncSummary: false);
        
                    durMs = res.DurationMs;
                    if (res.IsDraw || res.IsSimultaneousDeath || res.IsTimeout)
                    {
                        score1 = 0.5;
                        drawInc[idx1] = 1;
                        drawInc[idx2] = 1;
                    }
                    else if (res.WinnerPlayerId == e1.State.PlayerId)
                    {
                        score1 = 1.0;
                        winInc[idx1] = 1;
                        lossInc[idx2] = 1;
                    }
                    else
                    {
                        score1 = 0.0;
                        lossInc[idx1] = 1;
                        winInc[idx2] = 1;
                    }
                }
                catch
                {
                    Interlocked.Increment(ref rErrors);
                    score1 = 0.5;
                    drawInc[idx1] = 1;
                    drawInc[idx2] = 1;
                }
        
                double exp1 = 1.0 / (1.0 + Math.Pow(10.0, (e2.Elo - e1.Elo) / 400.0));
                double d1 = kFactor * (score1 - exp1);
                deltas[idx1] = d1;
                deltas[idx2] = -d1;
                ttkSum[idx1] = durMs;
                ttkSum[idx2] = durMs;
            });
        
            for (int i = 0; i < candidates.Count; i++)
            {
                candidates[i].Elo += deltas[i];
                candidates[i].Wins += winInc[i];
                candidates[i].Losses += lossInc[i];
                candidates[i].Draws += drawInc[i];
                candidates[i].TotalDurationMs += ttkSum[i];
            }
        
            totalCombats += pairCount;
            totalErrors += rErrors;
            double sec = Math.Max(0.001, rSw.Elapsed.TotalSeconds);
            double cps = pairCount / sec;
            Console.WriteLine($"  Round {r,2}/{rounds}: {pairCount} fights in {sec:F2}s ({cps:F0} fights/s) | errors={rErrors}");
        }
        
        // Final sort by Elo descending
        candidates.Sort((a, b) => b.Elo.CompareTo(a.Elo));
        
        int n = candidates.Count;
        int cutT0 = (int)(n * 0.10);
        int cutT1 = (int)(n * 0.35);
        int cutT2 = (int)(n * 0.70);
        
        var tiersMap = new Dictionary<string, object>(n, StringComparer.Ordinal);
        int[] tierCounts = new int[4];
        
        for (int i = 0; i < n; i++)
        {
            var c = candidates[i];
            int t = i < cutT0 ? 0 : (i < cutT1 ? 1 : (i < cutT2 ? 2 : 3));
            c.Tier = t;
            tierCounts[t]++;
            int games = Math.Max(1, c.Wins + c.Losses + c.Draws);
            tiersMap[c.BoardId] = new
            {
                t,
                elo = (int)Math.Round(c.Elo),
                wr = Math.Round((c.Wins + 0.5 * c.Draws) / games, 3),
                ttk = (int)(c.TotalDurationMs / games),
                tags = c.TopTags
            };
        }
        
        var outputObj = new
        {
            version = 1,
            generatedAtUtc = DateTime.UtcNow.ToString("O"),
            minDay,
            rounds,
            normHp,
            totalBoards = n,
            totalCombats,
            totalErrors,
            elapsedSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 2),
            cutoffs = new
            {
                t0MinElo = (int)Math.Round(candidates[Math.Max(0, cutT0 - 1)].Elo),
                t1MinElo = (int)Math.Round(candidates[Math.Max(0, cutT1 - 1)].Elo),
                t2MinElo = (int)Math.Round(candidates[Math.Max(0, cutT2 - 1)].Elo),
            },
            tiers = tiersMap
        };
        
        var outBytes = JsonSerializer.SerializeToUtf8Bytes(outputObj);
        File.WriteAllBytes(outPath, outBytes);
        
        Console.WriteLine($"\n=== DONE in {totalSw.Elapsed.TotalSeconds:F2}s ===");
        Console.WriteLine($"Total boards: {n}, Total combats: {totalCombats} ({totalCombats / Math.Max(0.01, totalSw.Elapsed.TotalSeconds):F0} fights/s avg), Errors: {totalErrors}");
        Console.WriteLine($"Output: {outPath} ({outBytes.Length / 1024.0:F1} KB)");
        Console.WriteLine($"Tier counts: T0={tierCounts[0]} (Elo>={candidates[cutT0-1].Elo:F0}), T1={tierCounts[1]} (Elo>={candidates[cutT1-1].Elo:F0}), T2={tierCounts[2]} (Elo>={candidates[cutT2-1].Elo:F0}), T3={tierCounts[3]}");
        
        Console.WriteLine("\n--- Top 12 (T0) ---");
        foreach (var c in candidates.Take(12))
        {
            int g = Math.Max(1, c.Wins + c.Losses + c.Draws);
            Console.WriteLine($"  Elo={c.Elo:F0} W/L/D={c.Wins}/{c.Losses}/{c.Draws} TTK={c.TotalDurationMs/g}ms D{c.Day} {c.Hero,-9} items={c.ItemCount} sk={c.SkillCount} {c.Archetype} [{string.Join(",", c.TopTags)}]");
        }
        
        Console.WriteLine("\n--- Bottom 10 (T3) ---");
        foreach (var c in candidates.Skip(Math.Max(0, n - 10)))
        {
            int g = Math.Max(1, c.Wins + c.Losses + c.Draws);
            Console.WriteLine($"  Elo={c.Elo:F0} W/L/D={c.Wins}/{c.Losses}/{c.Draws} TTK={c.TotalDurationMs/g}ms D{c.Day} {c.Hero,-9} items={c.ItemCount} sk={c.SkillCount} {c.Archetype} [{string.Join(",", c.TopTags)}]");
        }
        
        Console.WriteLine("\n--- Hero distribution in T0 vs T3 ---");
        foreach (var grp in candidates.GroupBy(c => c.Hero).OrderByDescending(g => g.Count()))
        {
            int t0 = grp.Count(c => c.Tier == 0);
            int t1 = grp.Count(c => c.Tier == 1);
            int t2 = grp.Count(c => c.Tier == 2);
            int t3 = grp.Count(c => c.Tier == 3);
            Console.WriteLine($"  {grp.Key,-10}: total={grp.Count(),4} | T0={t0,3} ({100.0*t0/grp.Count(),4:F1}%) | T1={t1,4} | T2={t2,4} | T3={t3,4} ({100.0*t3/grp.Count(),4:F1}%)");
        }
        
        static double HashJitter(string id, int round)
        {
            int h = HashCode.Combine(id, round);
            return ((h & 0xFFFF) / 32768.0) - 1.0;
        }
        
        static PlayerState? BuildPlayerState(GameDataRepository repo, GhostJson g, int normHp, out string[] topTags)
        {
            topTags = Array.Empty<string>();
            var ps = new PlayerState(
                playerId: g.BoardId,
                displayName: g.BoardId,
                hero: string.IsNullOrWhiteSpace(g.Hero) ? "Vanessa" : g.Hero,
                initialHealthMax: normHp,
                initialPrestige: 20,
                initialGold: 0,
                unlockedHandSlots: 10);
            ps.Day = Math.Max(1, g.Day);
            ps.Level = Math.Max(1, g.Level > 0 ? g.Level : g.Day);
        
            var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int idx = 0;
            foreach (var it in g.Items!)
            {
                if (string.IsNullOrWhiteSpace(it.TemplateId)) continue;
                var tpl = repo.GetCard(it.TemplateId);
                if (tpl == null) continue;
                var tier = TierHelper.ParseTier(it.Tier);
                var inst = new CardInstance(tpl, tier, string.IsNullOrWhiteSpace(it.Enchantment) ? null : it.Enchantment, $"g_{idx++}");
                if (it.PermanentAttributes != null)
                {
                    foreach (var (k, v) in it.PermanentAttributes)
                    {
                        if (!double.IsFinite(v)) continue;
                        double baseVal = inst.GetAttribute(k);
                        double diff = v - baseVal;
                        if (Math.Abs(diff) > 1e-6)
                            inst.PermanentAdd[k] = inst.PermanentAdd.GetValueOrDefault(k) + diff;
                    }
                }
                if (!ps.Hand.TryPlaceOrShift(inst, Math.Clamp(it.Slot, 0, 9)))
                    ps.Hand.TryAddAuto(inst);
        
                foreach (var tag in inst.GetOfficialVisibleTags())
                {
                    if (CardTagContract.IsOfficialVisibleCardTag(tag))
                        tagCounts[tag] = tagCounts.GetValueOrDefault(tag) + 1;
                }
            }
        
            if (g.Skills != null)
            {
                int sIdx = 0;
                foreach (var sk in g.Skills)
                {
                    if (string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
                    var tpl = repo.GetCard(sk.TemplateId);
                    if (tpl == null) continue;
                    var tier = TierHelper.ParseTier(sk.Tier);
                    ps.Skills.Add(new CardInstance(tpl, tier, null, $"sk_{sIdx++}"));
                }
            }
        
            topTags = tagCounts.OrderByDescending(kv => kv.Value).Take(2).Select(kv => kv.Key).ToArray();
            return ps;
        }
        
        return 0;
    }

        sealed class GhostEntry
        {
            public string BoardId = "";
            public string Hero = "";
            public int Day;
            public string Archetype = "";
            public string PowerBucket = "";
            public int ItemCount;
            public int SkillCount;
            public string[] TopTags = Array.Empty<string>();
            public PlayerState State = null!;
            public double Elo;
            public int Wins;
            public int Losses;
            public int Draws;
            public long TotalDurationMs;
            public int Tier;
        }
        
        sealed class GhostJson
        {
            public string BoardId { get; set; } = "";
            public int Day { get; set; }
            public string? Hero { get; set; }
            public int Level { get; set; }
            public int HealthMax { get; set; }
            public string? Archetype { get; set; }
            public string? PowerBucket { get; set; }
            public List<GhostItemJson>? Items { get; set; }
            public List<GhostSkillJson>? Skills { get; set; }
        }
        
        sealed class GhostItemJson
        {
            public int Slot { get; set; }
            public int Width { get; set; }
            public string? TemplateId { get; set; }
            public string? Tier { get; set; }
            public string? Enchantment { get; set; }
            public Dictionary<string, double>? PermanentAttributes { get; set; }
        }
        
        sealed class GhostSkillJson
        {
            public string? TemplateId { get; set; }
            public string? Tier { get; set; }
        }
}
