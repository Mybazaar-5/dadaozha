using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarDatasetGen;

/// <summary>
/// PvP 镜像池零双计永久成长（PermanentAdd）校准汇总报告。
/// </summary>
public sealed record GhostCalibrationSummary(
    string InputPath,
    string OutputPath,
    int TotalBoards,
    int BoardsWithObservedAttrs,
    int CalibratedBoards,
    int CalibratedItems,
    int StrippedObservedAttrItems,
    int LeakedObservedAttrLines,
    int FilteredOutliers,
    IReadOnlyDictionary<string, long> CalibratedCountsByKey,
    double ElapsedSeconds);

/// <summary>
/// 基于 <see cref="AuraEngine"/> 的 PvP 镜像池正式零双计 <c>PermanentAdd</c> 校准器：
/// - 消费 <c>tools/build_real_ghost_pool.py --emit-observed-attrs</c> 产出的带 <c>_observedAttrs</c> JSONL；
/// - 还原每张盘面的 Hero、Day、金币/收入、Hand 物品（品阶/附魔/任务进度与完成态）、Skills 与 SocketEffects（Jules 冰火位 / Hero8 音符位）；
/// - 按与 <c>CombatSimulator</c> 开战 0 帧无敌方光环一致的基线（<see cref="RuleScope.InCombat"/> + 满血满弹二轮收敛）计算期望值；
/// - 采用两阶段校准：先校准驱动型基础属性（<c>SellPrice</c>、<c>AmmoMax</c>、<c>Custom_0/7/8</c>）并重跑光环，再校准输出型战斗属性，
///   同时按光环乘区反解真实永久加法增量，彻底杜绝光环缩放双计；
/// - 100% 剥离全部 <c>_observedAttrs</c>，流式分批多核并发执行并严格保持输入行顺序一致。
/// </summary>
public static class GhostPoolCalibrator
{
    private const int ChunkSize = 2048;

    /// <summary>第一阶段：驱动其他盘面光环缩放的基础/计数属性（须先落入 PermanentAdd 并重跑光环）。</summary>
    private static readonly string[] Pass1DriverKeys =
    [
        "SellPrice",
        "AmmoMax",
        "Custom_0",
        "Custom_7",
        "Custom_8",
    ];

    /// <summary>第二阶段：在第一阶段光环收敛后比对的输出型/战斗数值属性。</summary>
    private static readonly string[] Pass2OutputKeys =
    [
        "CritChance",
        "DamageAmount",
        "ShieldApplyAmount",
        "BurnApplyAmount",
        "HealAmount",
        "PoisonApplyAmount",
        "RegenApplyAmount",
        "HasteAmount",
        "SlowAmount",
        "FreezeAmount",
    ];

    /// <summary>要求卡牌自身模板、附魔或光环具备对应属性基线的受保护输出键（防止写入孤儿战斗属性）。</summary>
    private static readonly HashSet<string> GuardedOutputKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "DamageAmount",
        "ShieldApplyAmount",
        "BurnApplyAmount",
        "PoisonApplyAmount",
        "HealAmount",
        "RegenApplyAmount",
        "HasteAmount",
        "SlowAmount",
        "FreezeAmount",
        "AmmoMax",
    };

    /// <summary>15 个校准键的合法正整数差值区间 [MinDelta, MaxDelta]（过滤浮点噪声、负值与极端异常离群值）。</summary>
    private static readonly Dictionary<string, (int MinDelta, int MaxDelta)> CalibrationBounds =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["SellPrice"] = (1, 5_000),
            ["AmmoMax"] = (1, 50),
            ["Custom_0"] = (1, 5_000),
            ["Custom_7"] = (1, 500),
            ["Custom_8"] = (1, 500),
            ["CritChance"] = (1, 300),
            ["DamageAmount"] = (1, 50_000),
            ["ShieldApplyAmount"] = (1, 50_000),
            ["HealAmount"] = (1, 50_000),
            ["BurnApplyAmount"] = (1, 5_000),
            ["PoisonApplyAmount"] = (1, 5_000),
            ["RegenApplyAmount"] = (1, 5_000),
            ["HasteAmount"] = (100, 10_000),
            ["SlowAmount"] = (100, 12_000),
            ["FreezeAmount"] = (100, 10_000),
        };

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class CalibrationCounters
    {
        public int TotalBoards;
        public int BoardsWithObservedAttrs;
        public int CalibratedBoards;
        public int CalibratedItems;
        public int StrippedObservedAttrItems;
        public int LeakedObservedAttrLines;
        public int FilteredOutliers;
        public readonly ConcurrentDictionary<string, long> ByKey = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record BoundItem(
        JsonObject ItemNode,
        CardInstance Card,
        Dictionary<string, double> ObservedAttrs);

    /// <summary>
    /// 流式读取 <paramref name="inputPath"/>，按分批多核并发完成零双计校准并原子写入 <paramref name="outputPath"/>。
    /// </summary>
    public static GhostCalibrationSummary CalibrateFile(
        string inputPath,
        string outputPath,
        GameDataRepository repo,
        int maxDegreeOfParallelism = 0,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            throw new FileNotFoundException($"待校准镜像 JSONL 文件不存在：{inputPath}", inputPath);
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("校准输出路径不能为空（请指定 --calibrate-out）", nameof(outputPath));
        ArgumentNullException.ThrowIfNull(repo);

        var sw = Stopwatch.StartNew();
        int threads = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : Math.Max(1, Environment.ProcessorCount);
        var parallelOpts = new ParallelOptions { MaxDegreeOfParallelism = threads };
        var counters = new CalibrationCounters();

        string fullOutputPath = Path.GetFullPath(outputPath);
        string? outDir = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(outDir))
            Directory.CreateDirectory(outDir);

        string tmpPath = fullOutputPath + ".tmp";
        log?.Invoke($"[镜像校准] 启动零双计 PermanentAdd 校准：input={inputPath}, output={fullOutputPath}, threads={threads}");

        try
        {
            using (var reader = new StreamReader(inputPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 256 * 1024))
            using (var writer = new StreamWriter(tmpPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 256 * 1024))
            {
                writer.NewLine = "\n";
                var batch = new List<string>(ChunkSize);

                while (true)
                {
                    string? rawLine = reader.ReadLine();
                    if (rawLine != null)
                    {
                        if (string.IsNullOrWhiteSpace(rawLine))
                            continue;
                        batch.Add(rawLine);
                        if (batch.Count < ChunkSize)
                            continue;
                    }

                    if (batch.Count == 0)
                        break;

                    var outputs = new string[batch.Count];
                    Parallel.For(0, batch.Count, parallelOpts, i =>
                    {
                        outputs[i] = CalibrateLine(batch[i], repo, counters);
                    });

                    for (int i = 0; i < outputs.Length; i++)
                    {
                        writer.WriteLine(outputs[i]);
                    }

                    int done = Volatile.Read(ref counters.TotalBoards);
                    if (done % (ChunkSize * 5) == 0)
                    {
                        log?.Invoke($"[镜像校准] 已处理 {done:N0} 条（已校准盘面={Volatile.Read(ref counters.CalibratedBoards):N0}，耗时 {sw.Elapsed.TotalSeconds:F1}s）");
                    }

                    batch.Clear();
                    if (rawLine == null)
                        break;
                }
            }

            File.Move(tmpPath, fullOutputPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
            throw;
        }

        sw.Stop();
        var summary = new GhostCalibrationSummary(
            InputPath: inputPath,
            OutputPath: fullOutputPath,
            TotalBoards: counters.TotalBoards,
            BoardsWithObservedAttrs: counters.BoardsWithObservedAttrs,
            CalibratedBoards: counters.CalibratedBoards,
            CalibratedItems: counters.CalibratedItems,
            StrippedObservedAttrItems: counters.StrippedObservedAttrItems,
            LeakedObservedAttrLines: counters.LeakedObservedAttrLines,
            FilteredOutliers: counters.FilteredOutliers,
            CalibratedCountsByKey: new Dictionary<string, long>(counters.ByKey, StringComparer.OrdinalIgnoreCase),
            ElapsedSeconds: sw.Elapsed.TotalSeconds);

        log?.Invoke(FormatSummary(summary));
        return summary;
    }

    /// <summary>格式化校准完成汇总日志。</summary>
    public static string FormatSummary(GhostCalibrationSummary summary)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[镜像校准完成] 耗时 {summary.ElapsedSeconds:F2}s -> {summary.OutputPath}");
        sb.AppendLine($"  总盘面={summary.TotalBoards:N0} | 含 _observedAttrs 盘面={summary.BoardsWithObservedAttrs:N0} | 写入真实 PermanentAdd 盘面={summary.CalibratedBoards:N0}（物品={summary.CalibratedItems:N0}）");
        sb.AppendLine($"  剥离 _observedAttrs 物品数={summary.StrippedObservedAttrItems:N0} | 残留泄漏行数={summary.LeakedObservedAttrLines} | 过滤异常离群项={summary.FilteredOutliers:N0}");
        if (summary.CalibratedCountsByKey.Count > 0)
        {
            var top = summary.CalibratedCountsByKey
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}={kv.Value:N0}");
            sb.Append("  各属性校准计数: ").Append(string.Join(", ", top));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 校准单行 JSONL 镜像记录；无 <c>_observedAttrs</c> 的盘面（如 <c>real_compass_anchor</c>）原样保真输出。
    /// </summary>
    public static string CalibrateLine(string rawLine, GameDataRepository repo)
        => CalibrateLine(rawLine, repo, new CalibrationCounters());

    private static string CalibrateLine(string rawLine, GameDataRepository repo, CalibrationCounters counters)
    {
        Interlocked.Increment(ref counters.TotalBoards);

        // 快路径：完全不含 _observedAttrs 字段的盘面（如 346 条 real_compass_anchor）原样直出，零反序列化开销与零字段扰动
        if (!rawLine.Contains("_observedAttrs", StringComparison.Ordinal))
            return rawLine;

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(rawLine) as JsonObject;
        }
        catch
        {
            return rawLine;
        }
        if (root == null)
            return rawLine;

        // 兜底清除根节点或其他非物品节点上任何残留的 _observedAttrs
        root.Remove("_observedAttrs");

        var itemsArr = root["items"] as JsonArray;
        if (itemsArr == null || itemsArr.Count == 0)
        {
            StripResidualObservedAttrs(root, counters);
            return FinalizeSerializedLine(root, counters);
        }

        // 先检查是否真的存在有效物品级 _observedAttrs，并统一剥离
        var observedByIndex = new Dictionary<int, Dictionary<string, double>>();
        for (int i = 0; i < itemsArr.Count; i++)
        {
            if (itemsArr[i] is not JsonObject itemObj)
                continue;

            if (itemObj.TryGetPropertyValue("_observedAttrs", out var obsNode))
            {
                itemObj.Remove("_observedAttrs");
                Interlocked.Increment(ref counters.StrippedObservedAttrItems);

                if (obsNode is JsonObject obsObj && obsObj.Count > 0)
                {
                    var map = new Dictionary<string, double>(obsObj.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in obsObj)
                    {
                        if (kv.Value != null && TryReadDouble(kv.Value, out double val) && double.IsFinite(val))
                            map[kv.Key] = val;
                    }
                    if (map.Count > 0)
                        observedByIndex[i] = map;
                }
            }
        }

        if (observedByIndex.Count == 0)
        {
            StripResidualObservedAttrs(root, counters);
            return FinalizeSerializedLine(root, counters);
        }

        Interlocked.Increment(ref counters.BoardsWithObservedAttrs);

        // 构造与 CombatSimulator / PvpGhostPool.ToPlayerState 对齐的 PlayerState 完整棋盘上下文
        string boardId = ReadString(root, "boardId") ?? "board";
        string hero = ReadString(root, "hero") ?? "Vanessa";
        int day = Math.Max(1, ReadInt(root, "day", 1));
        int level = Math.Max(1, ReadInt(root, "level", 1));
        int healthMax = Math.Max(100, ReadInt(root, "healthMax", GameDefaults.StartingHealth));
        int prestige = Math.Max(1, ReadInt(root, "prestige", GameDefaults.StartingPrestige));
        int gold = Math.Max(0, ReadInt(root, "gold", 0));
        int income = Math.Max(0, ReadInt(root, "income", GameDefaults.StartingIncome));
        int wins = Math.Max(0, ReadInt(root, "wins", 0));
        int losses = Math.Max(0, ReadInt(root, "losses", 0));
        int rawMask = ReadInt(root, "unlockedSlotsMask", 0);

        var player = new PlayerState(
            "cal_" + boardId,
            hero,
            hero,
            healthMax,
            prestige,
            gold,
            unlockedHandSlots: 10,
            initialIncome: income)
        {
            Day = day,
            Hour = 6,
            Level = level,
            Wins = wins,
            Losses = losses,
        };
        player.Attributes["Income"] = income;
        player.Attributes["Gold"] = gold;
        player.Attributes["Level"] = level;
        int effectiveMask = ComputeUnlockedMask(day, rawMask, itemsArr, root["socketEffects"] as JsonArray, repo);
        player.Hand.UnlockedMask = effectiveMask;

        var boundItems = new List<BoundItem>(itemsArr.Count);

        // 1. 装填全部手牌物品（严格还原品阶、附魔、任务进度与已完成任务奖励）
        for (int i = 0; i < itemsArr.Count; i++)
        {
            if (itemsArr[i] is not JsonObject itemObj)
                continue;

            string? templateId = ReadString(itemObj, "templateId");
            if (string.IsNullOrWhiteSpace(templateId))
                continue;
            var tpl = repo.GetCard(templateId);
            if (tpl == null)
                continue;

            int slot = Math.Clamp(ReadInt(itemObj, "slot", 0), 0, 9);
            CardTier itemTier = TierHelper.ParseTier(ReadString(itemObj, "tier") ?? "Bronze");
            if (itemTier < tpl.DefaultTier)
                itemTier = tpl.DefaultTier;
            string? enchantment = ReadString(itemObj, "enchantment");
            if (string.IsNullOrWhiteSpace(enchantment))
                enchantment = null;

            var card = new CardInstance(tpl, itemTier, enchantment, $"cal_itm_{i}_{slot}");

            // 先装填 QuestProgress 与 CompletedQuests，再重建品阶/附魔/任务奖励基线，杜绝任务奖励与 PermanentAdd 双计
            if (itemObj["questProgress"] is JsonObject qpObj)
            {
                foreach (var kv in qpObj)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null && TryReadDouble(kv.Value, out double qv) && double.IsFinite(qv))
                        card.QuestProgress[kv.Key] = qv;
                }
            }

            if (itemObj["completedQuests"] is JsonArray cqArr && cqArr.Count > 0)
            {
                bool anyCompleted = false;
                for (int qi = 0; qi < cqArr.Count; qi++)
                {
                    string? qid = cqArr[qi]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(qid))
                        continue;
                    card.CompletedQuests.Add(qid);
                    anyCompleted = true;
                    if (TooltipFormatter.TryFindNonRepeatableQuestTarget(tpl, qid, out double targetVal)
                        && card.QuestProgress.GetValueOrDefault(qid, 0) < targetVal)
                    {
                        card.QuestProgress[qid] = targetVal;
                    }
                }
                if (anyCompleted)
                    card.RebuildTierAndEnchantmentData();
            }

            // 兼容已有 permanentAdd（若输入已带部分永久层，装入后再按残差校准）
            if (itemObj["permanentAdd"] is JsonObject existingPaObj)
            {
                foreach (var kv in existingPaObj)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null && TryReadDouble(kv.Value, out double ev) && double.IsFinite(ev) && Math.Abs(ev) > 1e-6)
                        card.PermanentAdd[kv.Key] = ev;
                }
            }

            if (!player.Hand.TryPlaceOrShift(card, slot))
                player.Hand.TryAddAuto(card);

            if (observedByIndex.TryGetValue(i, out var obsMap))
                boundItems.Add(new BoundItem(itemObj, card, obsMap));
        }

        // 2. 装填全部技能
        if (root["skills"] is JsonArray skillsArr)
        {
            for (int si = 0; si < skillsArr.Count; si++)
            {
                if (skillsArr[si] is not JsonObject skObj)
                    continue;
                string? tplId = ReadString(skObj, "templateId");
                if (string.IsNullOrWhiteSpace(tplId))
                    continue;
                var tpl = repo.GetCard(tplId);
                if (tpl == null)
                    continue;

                CardTier skTier = TierHelper.ParseTier(ReadString(skObj, "tier") ?? "Bronze");
                if (skTier < tpl.DefaultTier)
                    skTier = tpl.DefaultTier;
                player.Skills.Add(new CardInstance(tpl, skTier, null, $"cal_skl_{si}"));
            }
        }

        // 3. 装填全部插槽效果（Jules 炉灶/冰柜、Hero8 双龙七音符插槽等）
        if (root["socketEffects"] is JsonArray seArr)
        {
            for (int sei = 0; sei < seArr.Count; sei++)
            {
                if (seArr[sei] is not JsonObject seObj)
                    continue;
                string? tplId = ReadString(seObj, "templateId");
                if (string.IsNullOrWhiteSpace(tplId))
                    continue;
                var tpl = repo.GetCard(tplId);
                if (tpl == null)
                    continue;

                int seSlot = Math.Clamp(ReadInt(seObj, "slot", 0), 0, 9);
                CardTier seTier = TierHelper.ParseTier(ReadString(seObj, "tier") ?? "Diamond");
                if (seTier < tpl.DefaultTier)
                    seTier = tpl.DefaultTier;
                string? seEnch = ReadString(seObj, "enchantment");
                if (string.IsNullOrWhiteSpace(seEnch))
                    seEnch = null;

                var seCard = new CardInstance(tpl, seTier, seEnch, $"cal_se_{sei}_{seSlot}")
                {
                    StartSlot = seSlot,
                };
                player.SocketEffects.Add(seCard);
            }
        }

        player.PrepareForCombat();

        var standardPrices = repo.GameMode.StandardPrices;
        var calibratedByItem = new Dictionary<string, int>[boundItems.Count];

        // 阶段 1：运行基线光环收敛并优先校准驱动型属性（SellPrice / AmmoMax / Custom_0 / Custom_7 / Custom_8）
        RunCombatBaselineAuras(player, day, repo);

        bool anyPass1Applied = false;
        for (int bi = 0; bi < boundItems.Count; bi++)
        {
            var binding = boundItems[bi];
            for (int ki = 0; ki < Pass1DriverKeys.Length; ki++)
            {
                string key = Pass1DriverKeys[ki];
                if (!binding.ObservedAttrs.TryGetValue(key, out double obsVal))
                    continue;

                double expected = binding.Card.GetAttribute(key, standardPrices);
                double multFactor = ComputeEffectiveAuraMultiplier(binding.Card, key);
                int? delta = ComputeSanitizedDelta(binding.Card, key, obsVal, expected, multFactor, counters);
                if (delta is int validDelta)
                {
                    binding.Card.PermanentAdd[key] = binding.Card.PermanentAdd.GetValueOrDefault(key, 0.0) + validDelta;
                    calibratedByItem[bi] ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    calibratedByItem[bi][key] = calibratedByItem[bi].GetValueOrDefault(key, 0) + validDelta;
                    anyPass1Applied = true;
                }
            }
        }

        // 阶段 2：若阶段 1 写入了任何驱动型永久成长，补满弹药并重跑光环收敛（消除如 Cove/Ambergris/Shuriken 的光环双计），再校准输出型战斗属性
        if (anyPass1Applied)
        {
            RefillHandAmmoToMax(player);
            RunCombatBaselineAuras(player, day, repo);
        }

        for (int bi = 0; bi < boundItems.Count; bi++)
        {
            var binding = boundItems[bi];
            for (int ki = 0; ki < Pass2OutputKeys.Length; ki++)
            {
                string key = Pass2OutputKeys[ki];
                if (!binding.ObservedAttrs.TryGetValue(key, out double obsVal))
                    continue;

                double expected = binding.Card.GetAttribute(key, standardPrices);
                double multFactor = ComputeEffectiveAuraMultiplier(binding.Card, key);
                int? delta = ComputeSanitizedDelta(binding.Card, key, obsVal, expected, multFactor, counters);
                if (delta is int validDelta)
                {
                    binding.Card.PermanentAdd[key] = binding.Card.PermanentAdd.GetValueOrDefault(key, 0.0) + validDelta;
                    calibratedByItem[bi] ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    calibratedByItem[bi][key] = calibratedByItem[bi].GetValueOrDefault(key, 0) + validDelta;
                }
            }
        }

        // 写回干净整数 permanentAdd（保留已有非空字段），统计校准盘面与键频次
        bool boardCalibrated = false;
        for (int bi = 0; bi < boundItems.Count; bi++)
        {
            var addedMap = calibratedByItem[bi];
            if (addedMap == null || addedMap.Count == 0)
                continue;

            var itemObj = boundItems[bi].ItemNode;
            var existingPa = itemObj["permanentAdd"] as JsonObject;
            var paObj = existingPa ?? new JsonObject();
            foreach (var (k, v) in addedMap)
            {
                if (paObj.TryGetPropertyValue(k, out var prevNode) && prevNode != null && TryReadDouble(prevNode, out double prevVal))
                {
                    int merged = (int)Math.Round(prevVal + v, MidpointRounding.AwayFromZero);
                    if (merged > 0)
                        paObj[k] = JsonValue.Create(merged);
                }
                else
                {
                    paObj[k] = JsonValue.Create(v);
                }
                counters.ByKey.AddOrUpdate(k, 1L, static (_, old) => old + 1L);
            }

            if (paObj.Count > 0)
            {
                if (existingPa == null)
                    itemObj["permanentAdd"] = paObj;
                boardCalibrated = true;
                Interlocked.Increment(ref counters.CalibratedItems);
            }
        }

        if (boardCalibrated)
            Interlocked.Increment(ref counters.CalibratedBoards);

        StripResidualObservedAttrs(root, counters);
        return FinalizeSerializedLine(root, counters);
    }

    /// <summary>
    /// 与 CombatSimulator 开战 0 帧无敌方光环基线严格对齐：
    /// 先执行一轮 InCombat 光环结算，随后同步满血并补满 Hand 弹药；若生命或任意卡牌弹药发生变化则执行二轮光环收敛。
    /// </summary>
    private static void RunCombatBaselineAuras(PlayerState player, int day, GameDataRepository repo)
    {
        int hpBefore = player.CurrentHealth;
        AuraEngine.RecalculateAuras(player, p2: null, RuleScope.InCombat, day, hour: 6, repo);
        player.CurrentHealth = player.HealthMax;
        bool ammoChanged = RefillHandAmmoToMax(player);
        if (player.CurrentHealth != hpBefore || ammoChanged)
        {
            AuraEngine.RecalculateAuras(player, p2: null, RuleScope.InCombat, day, hour: 6, repo);
            player.CurrentHealth = player.HealthMax;
            RefillHandAmmoToMax(player);
        }
    }

    private static bool RefillHandAmmoToMax(PlayerState player)
    {
        bool changed = false;
        for (int i = 0; i < player.Hand.Cards.Count; i++)
        {
            var card = player.Hand.Cards[i];
            int before = card.CurrentAmmo;
            card.RefillAmmoToMax();
            if (card.CurrentAmmo != before)
                changed = true;
        }
        return changed;
    }

    private static double ComputeEffectiveAuraMultiplier(CardInstance card, string key)
    {
        double addMult = card.AuraAdditiveMult.Count > 0 && card.AuraAdditiveMult.TryGetValue(key, out double aam)
            ? aam
            : 0.0;
        double additiveFactor = Math.Max(0.0, 1.0 + addMult);
        double pureMult = card.AuraMult.Count > 0 && card.AuraMult.TryGetValue(key, out double am)
            ? am
            : 1.0;
        return additiveFactor * pureMult;
    }

    private static int? ComputeSanitizedDelta(
        CardInstance card,
        string key,
        double observed,
        double expected,
        double multFactor,
        CalibrationCounters counters)
    {
        if (!double.IsFinite(observed) || !double.IsFinite(expected) || !double.IsFinite(multFactor))
            return null;
        if (!CalibrationBounds.TryGetValue(key, out var bounds))
            return null;
        if (multFactor <= 1e-6)
            return null;

        // 对受保护输出键要求卡牌自身模板、附魔或光环具备对应基线，杜绝写入孤儿战斗属性
        if (GuardedOutputKeys.Contains(key)
            && !card.BaseAttributes.ContainsKey(key)
            && !card.EnchantmentBaseAttributes.ContainsKey(key)
            && !card.AuraAdd.ContainsKey(key)
            && expected <= 0)
        {
            return null;
        }

        double rawDiff = observed - expected;
        if (rawDiff <= 0.5)
            return null;

        int delta = (int)Math.Round(rawDiff / multFactor, MidpointRounding.AwayFromZero);
        if (delta < bounds.MinDelta)
            return null;
        if (delta > bounds.MaxDelta)
        {
            Interlocked.Increment(ref counters.FilteredOutliers);
            return null;
        }

        return delta;
    }

    private static int ComputeUnlockedMask(
        int day,
        int rawMask,
        JsonArray itemsArr,
        JsonArray? socketEffectsArr,
        GameDataRepository repo)
    {
        int baseline = day switch
        {
            <= 1 => 0b00_0111_1000,
            2 => 0b00_1111_1100,
            3 => 0b01_1111_1110,
            _ => 1023,
        };
        int mask = day >= 4 ? 1023 : (baseline | (rawMask > 0 ? (rawMask & 1023) : baseline));

        for (int i = 0; i < itemsArr.Count; i++)
        {
            if (itemsArr[i] is not JsonObject itObj)
                continue;
            int slot = ReadInt(itObj, "slot", 0);
            int width = Math.Clamp(ReadInt(itObj, "width", 1), 1, 3);
            string? tplId = ReadString(itObj, "templateId");
            var tpl = !string.IsNullOrWhiteSpace(tplId) ? repo.GetCard(tplId) : null;
            if (tpl != null)
                width = Math.Clamp(tpl.CardSize.SlotCount(), 1, 3);
            for (int off = 0; off < width; off++)
            {
                int s = slot + off;
                if (s is >= 0 and < 10)
                    mask |= 1 << s;
            }
        }

        if (socketEffectsArr != null)
        {
            for (int i = 0; i < socketEffectsArr.Count; i++)
            {
                if (socketEffectsArr[i] is JsonObject seObj)
                {
                    int s = ReadInt(seObj, "slot", -1);
                    if (s is >= 0 and < 10)
                        mask |= 1 << s;
                }
            }
        }

        return mask & 1023;
    }

    private static void StripResidualObservedAttrs(JsonNode? node, CalibrationCounters counters)
    {
        if (node is JsonObject obj)
        {
            if (obj.Remove("_observedAttrs"))
                Interlocked.Increment(ref counters.StrippedObservedAttrItems);
            foreach (var kv in obj)
                StripResidualObservedAttrs(kv.Value, counters);
        }
        else if (node is JsonArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
                StripResidualObservedAttrs(arr[i], counters);
        }
    }

    private static string FinalizeSerializedLine(JsonObject root, CalibrationCounters counters)
    {
        string serialized = root.ToJsonString(WriteJsonOptions);
        if (serialized.Contains("_observedAttrs", StringComparison.Ordinal))
            Interlocked.Increment(ref counters.LeakedObservedAttrLines);
        return serialized;
    }

    private static string? ReadString(JsonObject obj, string key)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null)
            return null;
        return node is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
    }

    private static int ReadInt(JsonObject obj, string key, int fallback)
    {
        if (!obj.TryGetPropertyValue(key, out var node) || node == null)
            return fallback;
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out int iv)) return iv;
            if (jv.TryGetValue<long>(out long lv)) return (int)Math.Clamp(lv, int.MinValue, int.MaxValue);
            if (jv.TryGetValue<double>(out double dv) && double.IsFinite(dv)) return (int)Math.Round(dv);
            if (jv.TryGetValue<string>(out string? sv) && int.TryParse(sv, out int parsed)) return parsed;
        }
        return fallback;
    }

    private static bool TryReadDouble(JsonNode node, out double value)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<double>(out value)) return true;
            if (jv.TryGetValue<int>(out int iv)) { value = iv; return true; }
            if (jv.TryGetValue<long>(out long lv)) { value = lv; return true; }
            if (jv.TryGetValue<string>(out string? sv) && double.TryParse(sv, out value)) return true;
        }
        value = 0;
        return false;
    }
}
