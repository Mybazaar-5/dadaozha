using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;

namespace BazaarServer.Endpoints;

/// <summary>
/// 玩家自定义局内规则、3 套预设档位、5 大新玩法模式、14+Mod 词条与流派目录 HTTP 端点。
/// 100% 向后兼容原有 /custom-rules/* 接口，并扩展目录与快捷切换能力。
/// </summary>
public static class CustomRuleEndpoints
{
    /// <summary>P1-15：UTF-8 URL 编码（Uri.EscapeDataString）用户名请求头，纯 ASCII 安全传输任意中文/非 ASCII 账号名。</summary>
    public const string UsernameUtf8Header = "X-Bazaar-Username-Utf8";

    /// <summary>P1-15：UTF-8 Base64/Base64Url 编码用户名请求头，纯 ASCII 安全传输任意中文/非 ASCII 账号名。</summary>
    public const string UsernameBase64Header = "X-Username-B64";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ActiveRunTendencySnapshotCache = new(StringComparer.Ordinal);

    private static void CacheActiveRunTendencySnapshot(string sid, string jsonWithoutToast)
    {
        if (string.IsNullOrEmpty(sid)) return;
        if (ActiveRunTendencySnapshotCache.Count > 128 && !ActiveRunTendencySnapshotCache.ContainsKey(sid))
            ActiveRunTendencySnapshotCache.Clear();
        ActiveRunTendencySnapshotCache[sid] = jsonWithoutToast;
    }

    private sealed class TendencyUpdateDto
    {
        public ulong SelectedArchetypeMask { get; set; }
    }

    private sealed class LockOpeningTendencyDto
    {
        public ulong SelectedArchetypeMask { get; set; }
        public string? RunId { get; set; }
    }

    private sealed record SpecialModeCatalogEntry(
        string Id,
        ESpecialModeId ModeId,
        string Key,
        string Category,
        string NameZh,
        string DescZh,
        string BadgeZh,
        bool AllowsStandardGhostPool,
        bool AllowsLeaderboard,
        CustomRunRuleSet DefaultRules);

    public static void Map(
        WebApplication app,
        PlayerRuleStore store,
        AccountStore accounts,
        Func<object> catalogProvider,
        SessionStore? sessions = null,
        Persistence? persistence = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(accounts);

        var modHost = app.Services.GetService<ServerModHost>();

        // ── 目录查询：保留原有 archetypes/encounterCategories/items/skills，非破坏性扩展 presets/specialModes/mutators/dailyChallengeInfo ──
        app.MapGet("/custom-rules/catalog", () =>
        {
            object rawBase = catalogProvider?.Invoke() ?? new { };
            var presets = PresetCatalog.All.Select(p => new
            {
                id = p.PresetId.ToString(),
                presetId = p.PresetId.ToString(),
                key = p.Key,
                nameZh = p.NameZh,
                descZh = p.DescZh,
                scoreMultiplier = p.ScoreMultiplier,
                allowsStandardGhostPool = p.AllowsStandardGhostPool,
                defaultRules = PresetCatalog.Create(p.PresetId, ESpecialModeId.Standard),
            }).ToList();

            var specialModes = BuildSpecialModesCatalog();

            var mutators = new List<object>(MutatorCatalog.All.Count + (modHost?.ModCustomMutators.Count ?? 0));
            foreach (var m in MutatorCatalog.All)
            {
                mutators.Add(new
                {
                    id = m.Id,
                    nameZh = m.NameZh,
                    descZh = m.DescZh,
                    conflictGroup = m.ConflictGroup,
                    scoreMultiplierDelta = m.ScoreMultiplierDelta,
                    isPositive = m.IsPositive,
                    targetHook = m.TargetHook,
                    parameters = m.Parameters,
                    source = "official",
                });
            }
            if (modHost?.ModCustomMutators != null)
            {
                foreach (var m in modHost.ModCustomMutators)
                {
                    mutators.Add(new
                    {
                        id = m.Id,
                        nameZh = m.NameZh,
                        descZh = m.DescZh,
                        conflictGroup = m.ConflictGroup,
                        scoreMultiplierDelta = m.ScoreMultiplierDelta,
                        isPositive = m.IsPositive,
                        targetHook = m.TargetHook,
                        parameters = m.Parameters,
                        source = "mod",
                    });
                }
            }

            var dailySpec = DailyChallengeSeedGenerator.GenerateSpec();
            var dailyMutatorDetails = dailySpec.MutatorIds
                .Select(id => MutatorCatalog.ById.TryGetValue(id, out var meta)
                    ? new
                    {
                        id = meta.Id,
                        nameZh = meta.NameZh,
                        descZh = meta.DescZh,
                        scoreMultiplierDelta = meta.ScoreMultiplierDelta,
                        isPositive = meta.IsPositive,
                        conflictGroup = meta.ConflictGroup,
                    }
                    : new
                    {
                        id,
                        nameZh = id,
                        descZh = "",
                        scoreMultiplierDelta = 0.0,
                        isPositive = true,
                        conflictGroup = (string?)null,
                    })
                .ToList();
            long secondsUntilReset = Math.Max(0, (long)Math.Ceiling((dailySpec.NextResetUtc - DateTimeOffset.UtcNow).TotalSeconds));

            var dailyChallengeInfo = new
            {
                dateKey = dailySpec.DateKey,
                masterSeed = dailySpec.MasterSeed,
                featuredHero = dailySpec.FeaturedHero,
                mutatorIds = dailySpec.MutatorIds,
                mutatorDetails = dailyMutatorDetails,
                nextResetUtc = dailySpec.NextResetUtc,
                secondsUntilReset,
                scoreMultiplier = MutatorCatalog.CalculateTotalScoreMultiplier(dailySpec.RuleSet.PresetId, dailySpec.MutatorIds),
                ruleSet = dailySpec.RuleSet,
            };

            var officialStartingEvents = OfficialStartingEventCatalog.All.Select(e => new
            {
                id = e.Id,
                cardId = e.CardId,
                nameZh = e.NameZh,
                nameEn = e.NameEn,
                descZh = e.DescZh,
                category = e.Category,
                categoryZh = e.CategoryZh,
                iconHint = e.IconHint,
                supportsHybrid = e.SupportsHybrid,
                grantType = e.GrantType,
                triggerDay = e.TriggerDay,
            }).ToList();

            var hextechAugments = HextechAugmentCatalog.All.Select(h => new
            {
                id = h.Id,
                tier = h.TierKey,
                tierZh = h.TierZh,
                nameZh = h.NameZh,
                nameEn = h.NameEn,
                descZh = h.DescZh,
                conflictGroup = h.ConflictGroup,
                scoreMultiplierDelta = h.ScoreMultiplierDelta,
                visualBindingId = h.VisualBindingId,
            }).ToList();

            int maxMutators = MutatorCatalog.MaxSelectedMutators;

            if (rawBase is CardTaxonomyCatalogDto tax)
            {
                return Results.Json(new
                {
                    archetypes = tax.Archetypes,
                    encounterCategories = tax.EncounterCategories,
                    items = tax.Items,
                    skills = tax.Skills,
                    presets,
                    specialModes,
                    mutators,
                    maxMutators,
                    officialStartingEvents,
                    hextechAugments,
                    dailyChallengeInfo,
                    modeCatalog = GameModeCatalog.Layer1PrimaryModes,
                }, JsonOpts);
            }

            // 向后兼容任意自定义 catalogProvider 返回对象：平铺其顶层字段并附加扩展字段
            var mergedObj = new System.Text.Json.Nodes.JsonObject();
            if (JsonSerializer.SerializeToNode(rawBase, JsonOpts) is System.Text.Json.Nodes.JsonObject baseObj)
            {
                foreach (var kv in baseObj)
                    mergedObj[kv.Key] = kv.Value?.DeepClone();
            }
            else
            {
                mergedObj["baseCatalog"] = JsonSerializer.SerializeToNode(rawBase, JsonOpts);
            }
            mergedObj["presets"] = JsonSerializer.SerializeToNode(presets, JsonOpts);
            mergedObj["specialModes"] = JsonSerializer.SerializeToNode(specialModes, JsonOpts);
            mergedObj["mutators"] = JsonSerializer.SerializeToNode(mutators, JsonOpts);
            mergedObj["maxMutators"] = maxMutators;
            mergedObj["officialStartingEvents"] = JsonSerializer.SerializeToNode(officialStartingEvents, JsonOpts);
            mergedObj["hextechAugments"] = JsonSerializer.SerializeToNode(hextechAugments, JsonOpts);
            mergedObj["dailyChallengeInfo"] = JsonSerializer.SerializeToNode(dailyChallengeInfo, JsonOpts);
            mergedObj["modeCatalog"] = JsonSerializer.SerializeToNode(GameModeCatalog.Layer1PrimaryModes, JsonOpts);

            return Results.Json(mergedObj, JsonOpts);
        });

        app.MapGet("/custom-rules/me", (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;
            return Results.Json(store.Get(accountId), JsonOpts);
        });

        app.MapPut("/custom-rules/me", async (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return Results.BadRequest(new { error = "请求体不能为空。" });

                var incoming = doc.RootElement.Deserialize<CustomRunRuleSet>(JsonOpts);
                if (incoming == null)
                    return Results.BadRequest(new { error = "请求体不能为空。" });

                var current = store.Get(accountId);
                bool Has(string name)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                    return false;
                }

                if (!Has("customSeedText"))        incoming.CustomSeedText = current.CustomSeedText;
                else if (!string.IsNullOrWhiteSpace(incoming.CustomSeedText))
                {
                    // 种子只认固定格式的码（S + 7 位）
                    string? code = DailyChallengeSeedGenerator.NormalizeSeedCode(incoming.CustomSeedText);
                    if (code == null)
                        return Results.BadRequest(new { error = "种子码格式不对：应该是 S 开头的 8 位码，比如 S3KZ9QW1" });
                    incoming.CustomSeedText = code;
                }
                if (!Has("ghostOpponentMode"))     incoming.GhostOpponentMode = current.GhostOpponentMode;
                if (!Has("selectedGhostLineupId")) incoming.SelectedGhostLineupId = current.SelectedGhostLineupId;
                if (!Has("excludedRandomHeroes"))
                {
                    incoming.ExcludedRandomHeroes = current.ExcludedRandomHeroes is { Count: > 0 }
                        ? new List<string>(current.ExcludedRandomHeroes)
                        : new List<string>();
                }
                // 部分更新或旧版客户端省略开局预设项时保活，防止意外清零玩家已配好的开局物品、技能与初始经验
                if (!Has("startingItems"))
                {
                    incoming.StartingItems = CloneStartingCardSpecs(current.StartingItems);
                }
                if (!Has("startingSkills"))
                {
                    incoming.StartingSkills = CloneStartingCardSpecs(current.StartingSkills);
                }
                if (!Has("startingExperience"))
                {
                    incoming.StartingExperience = current.StartingExperience;
                }
                if (!Has("startingOfficialEventIds"))
                {
                    incoming.StartingOfficialEventIds = current.StartingOfficialEventIds is { Count: > 0 }
                        ? new List<string>(current.StartingOfficialEventIds)
                        : new List<string>();
                }
                if (!Has("allowMultiplePartnerPortals"))
                {
                    incoming.AllowMultiplePartnerPortals = current.AllowMultiplePartnerPortals;
                }
                if (!Has("historicalCardOverrides") && current.HistoricalCardOverrides is { Count: > 0 })
                {
                    incoming.HistoricalCardOverrides = new Dictionary<string, string>(
                        current.HistoricalCardOverrides,
                        StringComparer.OrdinalIgnoreCase);
                }
                if (!Has("historicalPresetId") && !string.IsNullOrWhiteSpace(current.HistoricalPresetId))
                {
                    incoming.HistoricalPresetId = current.HistoricalPresetId;
                }

                // 老客户端在旧的整数种子框里填了新值 → 清空文本种子，让旧整数种子按旧行为生效
                if (!Has("customSeedText") && incoming.FixedRunSeed is int legacy && legacy != 0 && legacy != current.FixedRunSeed)
                    incoming.CustomSeedText = null;

                // 若用户修改规则使其偏离原声明预设（如微调基础数值、开局卡牌、遭遇倍率、模式专参或在标准模式附带词条），自动标记为 Custom
                var extraMutators = ResolveAvailableModMutators(modHost, BazaarCore.Mods.RunContentSelection.FromRules(incoming));
                incoming.PresetId = incoming.ResolveEffectivePresetId(extraMutators, preserveUnregisteredMutators: modHost == null);

                var updated = store.Set(accountId, incoming);
                return Results.Json(updated, JsonOpts);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "自定义规则 JSON 格式无效，请检查字段类型与括号匹配。" });
            }
        });

        // ── 快捷切换预设档位（PureOfficial / EnhancedFun / ExtremeRoguelike / Custom）──
        app.MapPost("/custom-rules/me/preset/{presetId}", async (HttpContext ctx, string presetId) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            if (!TryParsePresetId(presetId, out var parsedPreset))
            {
                return Results.BadRequest(new
                {
                    error = $"未知的预设档位：{presetId}，可选值：PureOfficial、EnhancedFun、ExtremeRoguelike、Custom",
                });
            }

            ESpecialModeId? requestedMode = null;
            try
            {
                using var reader = new StreamReader(ctx.Request.Body, System.Text.Encoding.UTF8, leaveOpen: true);
                string rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("modeId", out var mEl) &&
                        mEl.ValueKind == JsonValueKind.String &&
                        TryParseSpecialModeId(mEl.GetString(), out var parsedMode))
                    {
                        requestedMode = parsedMode;
                    }
                }
            }
            catch { }

            var current = store.Get(accountId);
            bool resetMode = string.Equals(ctx.Request.Query["resetMode"].FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase);
            var targetMode = requestedMode ?? (resetMode ? ESpecialModeId.Standard : current.SpecialModeId);

            var noticesZh = new List<string>();
            var warningsZh = new List<string>();
            var filteredMutators = new List<FilteredMutatorReason>();
            var extraMutators = ResolveAvailableModMutators(modHost, BazaarCore.Mods.RunContentSelection.FromRules(current));

            // 若当前处于每日同种子挑战且未显式要求留在每日挑战，切换非经典官方预设时自动切回标准经典，避免破坏每日公平配方
            if (targetMode == ESpecialModeId.DailyChallenge && requestedMode == null && parsedPreset != EGameModePreset.PureOfficial)
            {
                targetMode = ESpecialModeId.Standard;
                string note = "「每日同种子挑战」固定使用「经典官方」配方，切换其他档位时已自动回到「标准经典」模式";
                noticesZh.Add(note);
                warningsZh.Add(note);
            }

            CustomRunRuleSet next;
            if (targetMode == ESpecialModeId.DailyChallenge)
            {
                var spec = DailyChallengeSeedGenerator.GenerateSpec();
                next = spec.RuleSet.CloneNormalized();
                next.SelectedArchetypeMask = current.SelectedArchetypeMask;
                if (parsedPreset != EGameModePreset.PureOfficial)
                {
                    string note = "「每日同种子挑战」固定锁定为「经典官方」与今日配方";
                    noticesZh.Add(note);
                    warningsZh.Add(note);
                }
                ApplyMutatorsForModeSwitch(current, next, targetMode, preserveCustomMutators: false, modHost, extraMutators, filteredMutators);
                AppendDailyChallengeClearedNotices(current, noticesZh, warningsZh);
            }
            else if (parsedPreset == EGameModePreset.Custom)
            {
                next = current.CloneNormalized(extraMutators, preserveUnregisteredMutators: modHost == null);
                next.PresetId = EGameModePreset.Custom;
                next.SpecialModeId = targetMode;
                // Custom 档位保留玩家既有词条，仅做合法性与互斥消解并反馈过滤原因
                ApplyMutatorsForModeSwitch(current, next, targetMode, preserveCustomMutators: true, modHost, extraMutators, filteredMutators);
            }
            else
            {
                next = PresetCatalog.Create(parsedPreset, targetMode);
                next.SelectedArchetypeMask = current.SelectedArchetypeMask;
                ApplyMutatorsForModeSwitch(current, next, targetMode, preserveCustomMutators: false, modHost, extraMutators, filteredMutators);
            }

            PreserveUserPreferencesAcrossSwitch(current, next, targetMode);
            next = next.CloneNormalized(extraMutators, preserveUnregisteredMutators: modHost == null);

            var preSaveMutators = new List<string>(next.MutatorIds);
            var updated = store.Set(accountId, next);
            AppendPostStoreStrippedMutators(preSaveMutators, updated.MutatorIds, extraMutators, filteredMutators);
            FinalizeMutatorFeedback(updated, extraMutators, noticesZh, warningsZh, filteredMutators);

            string baseMsg = $"已切换至「{ResolvePresetNameZh(updated.PresetId)}」档位（{ResolveModeNameZh(updated.SpecialModeId)}）";
            return BuildSwitchResponse(updated, baseMsg, noticesZh, warningsZh, filteredMutators);
        });

        // ── 快捷切换玩法模式（Standard + 5 大新模式 + DailyChallenge）──
        app.MapPost("/custom-rules/me/mode/{modeId}", async (HttpContext ctx, string modeId) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            if (!TryParseSpecialModeId(modeId, out var parsedMode))
            {
                return Results.BadRequest(new
                {
                    error = $"未知的玩法模式：{modeId}，可选值：Standard、EndlessTower、CrossHeroMayhem、MutatorChallenge、DailyChallenge、BossRush、SandboxLab、HextechAugments",
                });
            }

            // 读取可选请求体中的 presetId（兼容 Content-Length 与 chunked 传输，例如主大厅点无尽爬塔显式传 PureOfficial）
            EGameModePreset? requestedPreset = null;
            try
            {
                using var reader = new StreamReader(ctx.Request.Body, System.Text.Encoding.UTF8, leaveOpen: true);
                string rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!string.IsNullOrWhiteSpace(rawBody))
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                        doc.RootElement.TryGetProperty("presetId", out var pEl) &&
                        pEl.ValueKind == JsonValueKind.String &&
                        TryParsePresetId(pEl.GetString(), out var parsedPreset) &&
                        parsedPreset != EGameModePreset.Custom)
                    {
                        requestedPreset = parsedPreset;
                    }
                }
            }
            catch
            {
                // 空体或非 JSON 时安全忽略，按下方模式策略确定基础预设
            }

            var current = store.Get(accountId);
            var noticesZh = new List<string>();
            var warningsZh = new List<string>();
            var filteredMutators = new List<FilteredMutatorReason>();
            var extraMutators = ResolveAvailableModMutators(modHost, BazaarCore.Mods.RunContentSelection.FromRules(current));

            CustomRunRuleSet next;
            if (parsedMode == ESpecialModeId.DailyChallenge)
            {
                var spec = DailyChallengeSeedGenerator.GenerateSpec();
                next = spec.RuleSet.CloneNormalized();
                next.SelectedArchetypeMask = current.SelectedArchetypeMask;
                ApplyMutatorsForModeSwitch(current, next, parsedMode, preserveCustomMutators: false, modHost, extraMutators, filteredMutators);
                AppendDailyChallengeClearedNotices(current, noticesZh, warningsZh);
            }
            else
            {
                EGameModePreset basePreset;
                if (requestedPreset.HasValue)
                {
                    basePreset = requestedPreset.Value;
                }
                else if (parsedMode == ESpecialModeId.Standard)
                {
                    // 根治 EnhancedFun 粘滞 +1 野怪选卡 Bug：切回标准经典模式且未显式指定预设时，强制回退「经典官方」
                    basePreset = EGameModePreset.PureOfficial;
                    if (current.PresetId != EGameModePreset.PureOfficial)
                    {
                        string note = $"切回「标准经典」时预设已由「{ResolvePresetNameZh(current.PresetId)}」自动重置为「经典官方」（野怪单选等数值对齐官方）";
                        noticesZh.Add(note);
                        warningsZh.Add(note);
                    }
                }
                else if (current.PresetId == EGameModePreset.Custom)
                {
                    basePreset = EGameModePreset.PureOfficial;
                    string note = "原「自定义」数值微调已重置为「经典官方」预设（已选词条按新模式规则保留）";
                    noticesZh.Add(note);
                    warningsZh.Add(note);
                }
                else
                {
                    basePreset = current.PresetId;
                }

                next = PresetCatalog.Create(basePreset, parsedMode);
                next.SelectedArchetypeMask = current.SelectedArchetypeMask;
                ApplyMutatorsForModeSwitch(current, next, parsedMode, preserveCustomMutators: false, modHost, extraMutators, filteredMutators);
            }

            PreserveUserPreferencesAcrossSwitch(current, next, parsedMode);
            next = next.CloneNormalized(extraMutators, preserveUnregisteredMutators: modHost == null);

            var preSaveMutators = new List<string>(next.MutatorIds);
            var updated = store.Set(accountId, next);
            AppendPostStoreStrippedMutators(preSaveMutators, updated.MutatorIds, extraMutators, filteredMutators);
            FinalizeMutatorFeedback(updated, extraMutators, noticesZh, warningsZh, filteredMutators);

            string baseMsg = $"已切换至「{ResolveModeNameZh(updated.SpecialModeId)}」模式（{ResolvePresetNameZh(updated.PresetId)}）";
            return BuildSwitchResponse(updated, baseMsg, noticesZh, warningsZh, filteredMutators);
        });

        app.MapPut("/custom-rules/me/tendency", async (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            TendencyUpdateDto? req;
            try
            {
                req = await JsonSerializer.DeserializeAsync<TendencyUpdateDto>(
                    ctx.Request.Body,
                    JsonOpts,
                    ctx.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "流派倾向 JSON 格式无效。" });
            }

            if (req == null)
                return Results.BadRequest(new { error = "请求体不能为空。" });

            var current = store.Get(accountId);
            current.SelectedArchetypeMask = req.SelectedArchetypeMask;
            var updated = store.Set(accountId, current);
            return Results.Json(updated, JsonOpts);
        });

        app.MapPost("/custom-rules/me/reset", (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            var reset = store.Reset(accountId);
            return Results.Json(reset, JsonOpts);
        });

        app.MapGet("/custom-rules/me/active-run-tendency", async (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            var session = FindSessionForAccount(sessions, accountId);
            if (session == null)
            {
                return Results.Json(new
                {
                    hasActiveRun = false,
                    allowTendencySelection = false,
                    tendencyLocked = true,
                    canLockNow = false,
                    selectedArchetypeMask = 0UL,
                    isCustomRuleRun = false,
                    customRules = (CustomRunRuleSet?)null,
                    seedText = (string?)null,
                    isCustomSeededRun = false,
                    pinnedLineupName = (string?)null,
                    startToastZh = (string?)null,
                }, JsonOpts);
            }

            bool hasCachedTendency = ActiveRunTendencySnapshotCache.ContainsKey(session.Sid);
            bool acquiredGate = false;
            try
            {
                acquiredGate = await session.Gate.WaitAsync(
                    hasCachedTendency ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2),
                    ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Results.Empty;
            }
            catch (ObjectDisposedException)
            {
                ActiveRunTendencySnapshotCache.TryRemove(session.Sid, out _);
                return Results.Json(new
                {
                    hasActiveRun = false,
                    allowTendencySelection = false,
                    tendencyLocked = true,
                    canLockNow = false,
                    selectedArchetypeMask = 0UL,
                    isCustomRuleRun = false,
                    customRules = (CustomRunRuleSet?)null,
                    seedText = (string?)null,
                    isCustomSeededRun = false,
                    pinnedLineupName = (string?)null,
                    startToastZh = (string?)null,
                }, JsonOpts);
            }

            if (!acquiredGate)
            {
                if (ActiveRunTendencySnapshotCache.TryGetValue(session.Sid, out var cachedJson))
                {
                    ctx.Response.Headers["X-Bazaar-Snapshot"] = "cached";
                    return Results.Content(cachedJson, "application/json; charset=utf-8");
                }
                ctx.Response.Headers["Retry-After"] = "1";
                return Results.Json(new
                {
                    ok = false,
                    code = "SESSION_BUSY",
                    error = "当前对局正在处理中，请稍后重试",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            try
            {
                var handle = SessionRegistry.Get(session.Sid);
                if (handle == null || Persistence.IsTerminalState(handle.Run.State))
                {
                    ActiveRunTendencySnapshotCache.TryRemove(session.Sid, out _);
                    return Results.Json(new
                    {
                        hasActiveRun = false,
                        allowTendencySelection = false,
                        tendencyLocked = true,
                        canLockNow = false,
                        selectedArchetypeMask = 0UL,
                        isCustomRuleRun = false,
                        customRules = (CustomRunRuleSet?)null,
                        seedText = (string?)null,
                        isCustomSeededRun = false,
                        pinnedLineupName = (string?)null,
                        startToastZh = (string?)null,
                    }, JsonOpts);
                }

                bool canLock = handle.Engine.CanLockOpeningTendency;
                // P1-15：向后兼容增补当前活跃对局（含 SQLite 冷重启恢复态）的 customRules 作为局内 HUD 唯一权威事实源
                var activeRules = handle.Run.CustomRules ?? new CustomRunRuleSet();
                // 契约第 8 节：开局一次性提示读出后立即清空，确保只提示一次
                string? toast = handle.Run.PendingStartToastZh;
                if (toast != null)
                    handle.Run.PendingStartToastZh = null;
                var activeHextechIds = handle.Run.ActiveHextechIds.ToArray();
                var activeHextechDetails = activeHextechIds
                    .Select(id => HextechAugmentCatalog.TryGet(id))
                    .Where(m => m != null)
                    .Select(m => new
                    {
                        id = m!.Id,
                        tier = m.TierKey,
                        tierZh = m.TierZh,
                        nameZh = m.NameZh,
                        descZh = m.DescZh,
                    })
                    .ToArray();
                var activePartnerHeroes = OfficialStartingEventCatalog.CollectPartnerHeroes(
                    handle.Run.Cards.Values
                        .Where(c => c.Owner == BazaarGameShared.Domain.Core.Types.ECombatantId.Player && c.Type == BazaarGameShared.Domain.Core.Types.ECardType.Skill)
                        .Select(RunState.ResolveCoreTemplateId),
                    handle.Run.Hero.ToString());
                var activeOpeningEventIds = activeRules.StartingOfficialEventIds.ToArray();
                var activePartnerHeroesArr = activePartnerHeroes.ToArray();
                string cachedPayloadJson = JsonSerializer.Serialize(new
                {
                    hasActiveRun = true,
                    runId = handle.Run.RunId,
                    playMode = handle.Run.PlayMode.ToString(),
                    presetId = activeRules.PresetId.ToString(),
                    presetNameZh = ResolvePresetNameZh(activeRules.PresetId),
                    specialModeId = activeRules.SpecialModeId.ToString(),
                    specialModeNameZh = ResolveModeNameZh(activeRules.SpecialModeId),
                    hero = handle.Run.Hero.ToString(),
                    day = handle.Run.Day,
                    hour = handle.Run.Hour,
                    state = handle.Run.State.ToString(),
                    allowTendencySelection = activeRules.AllowTendencySelection,
                    tendencyLocked = !canLock,
                    canLockNow = canLock,
                    selectedArchetypeMask = activeRules.SelectedArchetypeMask,
                    isCustomRuleRun = handle.Run.IsCustomRuleRun,
                    customRules = activeRules,
                    seedText = handle.Run.SeedText,
                    isCustomSeededRun = handle.Run.IsCustomSeededRun,
                    pinnedLineupName = handle.Run.PinnedLineupName,
                    startToastZh = (string?)null,
                    activeHextechIds,
                    activeHextechDetails,
                    activeOpeningEventIds,
                    activePartnerHeroes = activePartnerHeroesArr,
                    hextechStageIndex = handle.Run.HextechStageIndex,
                }, JsonOpts);
                CacheActiveRunTendencySnapshot(session.Sid, cachedPayloadJson);
                if (toast == null)
                    return Results.Content(cachedPayloadJson, "application/json; charset=utf-8");

                return Results.Json(new
                {
                    hasActiveRun = true,
                    runId = handle.Run.RunId,
                    playMode = handle.Run.PlayMode.ToString(),
                    presetId = activeRules.PresetId.ToString(),
                    presetNameZh = ResolvePresetNameZh(activeRules.PresetId),
                    specialModeId = activeRules.SpecialModeId.ToString(),
                    specialModeNameZh = ResolveModeNameZh(activeRules.SpecialModeId),
                    hero = handle.Run.Hero.ToString(),
                    day = handle.Run.Day,
                    hour = handle.Run.Hour,
                    state = handle.Run.State.ToString(),
                    allowTendencySelection = activeRules.AllowTendencySelection,
                    tendencyLocked = !canLock,
                    canLockNow = canLock,
                    selectedArchetypeMask = activeRules.SelectedArchetypeMask,
                    isCustomRuleRun = handle.Run.IsCustomRuleRun,
                    customRules = activeRules,
                    seedText = handle.Run.SeedText,
                    isCustomSeededRun = handle.Run.IsCustomSeededRun,
                    pinnedLineupName = handle.Run.PinnedLineupName,
                    startToastZh = toast,
                    activeHextechIds,
                    activeHextechDetails,
                    activeOpeningEventIds,
                    activePartnerHeroes = activePartnerHeroesArr,
                    hextechStageIndex = handle.Run.HextechStageIndex,
                }, JsonOpts);
            }
            finally
            {
                try { session.Gate.Release(); } catch (ObjectDisposedException) { }
            }
        });

        // V13.1 消除 405：为 /custom-rules/me/lock-opening-tendency 增补只读 GET（复用 active-run-tendency 查询逻辑），
        // 避免反代探测/旧客户端或重定向降级产生 405 Method Not Allowed 噪音。
        app.MapGet("/custom-rules/me/lock-opening-tendency", async (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;
            var session = FindSessionForAccount(sessions, accountId);
            if (session == null)
            {
                return Results.Json(new
                {
                    hasActiveRun = false,
                    allowTendencySelection = false,
                    tendencyLocked = true,
                    canLockNow = false,
                    selectedArchetypeMask = 0UL,
                    isCustomRuleRun = false,
                    customRules = (CustomRunRuleSet?)null,
                    hint = "Use POST to lock opening tendency",
                }, JsonOpts);
            }

            try
            {
                await session.Gate.WaitAsync(ctx.RequestAborted);
            }
            catch (ObjectDisposedException)
            {
                return Results.Json(new
                {
                    hasActiveRun = false,
                    allowTendencySelection = false,
                    tendencyLocked = true,
                    canLockNow = false,
                    selectedArchetypeMask = 0UL,
                    isCustomRuleRun = false,
                    customRules = (CustomRunRuleSet?)null,
                    hint = "Use POST to lock opening tendency",
                }, JsonOpts);
            }

            try
            {
                var handle = SessionRegistry.Get(session.Sid);
                if (handle == null || Persistence.IsTerminalState(handle.Run.State))
                {
                    return Results.Json(new
                    {
                        hasActiveRun = false,
                        allowTendencySelection = false,
                        tendencyLocked = true,
                        canLockNow = false,
                        selectedArchetypeMask = 0UL,
                        isCustomRuleRun = false,
                        customRules = (CustomRunRuleSet?)null,
                        hint = "Use POST to lock opening tendency",
                    }, JsonOpts);
                }

                bool canLock = handle.Engine.CanLockOpeningTendency;
                var activeRules = handle.Run.CustomRules ?? new CustomRunRuleSet();
                return Results.Json(new
                {
                    hasActiveRun = true,
                    runId = handle.Run.RunId,
                    playMode = handle.Run.PlayMode.ToString(),
                    presetId = activeRules.PresetId.ToString(),
                    presetNameZh = ResolvePresetNameZh(activeRules.PresetId),
                    specialModeId = activeRules.SpecialModeId.ToString(),
                    specialModeNameZh = ResolveModeNameZh(activeRules.SpecialModeId),
                    hero = handle.Run.Hero.ToString(),
                    day = handle.Run.Day,
                    hour = handle.Run.Hour,
                    state = handle.Run.State.ToString(),
                    allowTendencySelection = activeRules.AllowTendencySelection,
                    tendencyLocked = !canLock,
                    canLockNow = canLock,
                    selectedArchetypeMask = activeRules.SelectedArchetypeMask,
                    isCustomRuleRun = handle.Run.IsCustomRuleRun,
                    customRules = activeRules,
                    hint = "Use POST to lock opening tendency",
                }, JsonOpts);
            }
            finally
            {
                try { session.Gate.Release(); } catch (ObjectDisposedException) { }
            }
        });

        app.MapPost("/custom-rules/me/lock-opening-tendency", async (HttpContext ctx) =>
        {
            if (!TryResolveAuthenticatedAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            LockOpeningTendencyDto? req;
            try
            {
                req = await JsonSerializer.DeserializeAsync<LockOpeningTendencyDto>(
                    ctx.Request.Body,
                    JsonOpts,
                    ctx.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "开场流派锁定请求 JSON 格式无效。" });
            }

            if (req == null)
                return Results.BadRequest(new { error = "请求体不能为空。" });

            var session = FindSessionForAccount(sessions, accountId);
            if (session == null)
            {
                return Results.Json(new
                {
                    locked = true,
                    canLockNow = false,
                    error = "当前没有进行中的对局，请进入对局开场后再锁定倾向。",
                }, JsonOpts, statusCode: 404);
            }

            try
            {
                await session.Gate.WaitAsync(ctx.RequestAborted);
            }
            catch (ObjectDisposedException)
            {
                return Results.Json(new
                {
                    locked = true,
                    canLockNow = false,
                    error = "会话已关闭。",
                }, JsonOpts, statusCode: 409);
            }

            string? notifyAdvisorAccountId = null;
            try
            {
                var handle = SessionRegistry.Get(session.Sid);
                if (handle == null)
                {
                    return Results.Json(new
                    {
                        locked = true,
                        canLockNow = false,
                        error = "当前会话未挂载运行态。",
                    }, JsonOpts, statusCode: 404);
                }

                if (!string.IsNullOrWhiteSpace(req.RunId) &&
                    !string.Equals(req.RunId.Trim(), handle.Run.RunId, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(new
                    {
                        locked = true,
                        canLockNow = false,
                        runId = handle.Run.RunId,
                        selectedArchetypeMask = handle.Run.CustomRules?.SelectedArchetypeMask ?? 0UL,
                        error = "当前活跃对局编号不匹配。",
                    }, JsonOpts, statusCode: 409);
                }

                bool ok = handle.Engine.TryLockOpeningTendency(
                    req.SelectedArchetypeMask,
                    out ulong lockedMask,
                    out string? error);

                if (!ok)
                {
                    return Results.Json(new
                    {
                        locked = true,
                        canLockNow = false,
                        runId = handle.Run.RunId,
                        selectedArchetypeMask = lockedMask,
                        error = error ?? "本局流派倾向已锁定，严禁对局途中修改。",
                    }, JsonOpts, statusCode: 409);
                }

                if (persistence != null)
                {
                    try
                    {
                        string snapJson = RunSnapshotSerializer.Serialize(
                            handle.Run,
                            startSelectionDone: handle.Engine.StartSelectionDone,
                            pendingLevelUp: handle.Run.PendingLevelUp);
                        persistence.SaveRunSnapshot(
                            handle.Run,
                            session.AccountId,
                            snapJson,
                            isCustomRule: handle.Run.IsCustomRuleRun);
                    }
                    catch { }
                }

                var currentPreset = store.Get(accountId);
                currentPreset.SelectedArchetypeMask = lockedMask;
                store.Set(accountId, currentPreset);
                notifyAdvisorAccountId = session.AccountId;

                return Results.Json(new
                {
                    locked = true,
                    canLockNow = false,
                    runId = handle.Run.RunId,
                    selectedArchetypeMask = lockedMask,
                }, JsonOpts);
            }
            finally
            {
                try { session.Gate.Release(); } catch (ObjectDisposedException) { }
                if (!string.IsNullOrEmpty(notifyAdvisorAccountId))
                {
                    try { ctx.RequestServices.GetService<BazaarServer.Advisor.AdvisorService>()?.NotifyAccountUpdated(notifyAdvisorAccountId); } catch { }
                }
            }
        });
    }

    private static List<SpecialModeCatalogEntry> BuildSpecialModesCatalog() =>
    [
        new(
            ESpecialModeId.Standard.ToString(),
            ESpecialModeId.Standard,
            "standard",
            GamePlayMode.Standard.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.Standard),
            "原汁原味的 10 胜制大巴扎对局，支持搭配三套预设档位",
            "经典",
            AllowsStandardGhostPool: true,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.Standard)),
        new(
            ESpecialModeId.EndlessTower.ToString(),
            ESpecialModeId.EndlessTower,
            "endless_tower",
            GamePlayMode.EndlessTower.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.EndlessTower),
            "10 胜后不停局，持续攀登至最高 99 层！Day 11+ 动态缩放野怪与强敌，每 5 层里程碑回复声望并奖励高额金币",
            "无尽",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.EndlessTower)),
        new(
            ESpecialModeId.CrossHeroMayhem.ToString(),
            ESpecialModeId.CrossHeroMayhem,
            "cross_hero",
            GamePlayMode.CrossHeroMayhem.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.CrossHeroMayhem),
            "打破英雄卡池壁垒！保留 40% 本英雄核心保底，其余 60% 全英雄物品与技能跨界混出，创造终极神仙联动",
            "混池",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.CrossHeroMayhem)),
        new(
            ESpecialModeId.MutatorChallenge.ToString(),
            ESpecialModeId.MutatorChallenge,
            "mutator",
            GamePlayMode.MutatorAndDailyChallenge.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.MutatorChallenge),
            "自由搭配 14 条官方肉鸽突变词条与 Mod 词条，自定义刺激对局并按词条危险度叠加积分倍率",
            "词条",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.MutatorChallenge)),
        new(
            ESpecialModeId.DailyChallenge.ToString(),
            ESpecialModeId.DailyChallenge,
            "daily",
            GamePlayMode.MutatorAndDailyChallenge.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.DailyChallenge),
            "每日零点（UTC+8）全服同步锁定同一随机种子与词条组合，绝对公平角逐每日排行榜榜首",
            "每日",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            DailyChallengeSeedGenerator.GenerateSpec().RuleSet),
        new(
            ESpecialModeId.BossRush.ToString(),
            ESpecialModeId.BossRush,
            "boss_rush",
            GamePlayMode.BossRush.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.BossRush),
            "连续迎战 10 波强化传奇首领！高额战利品多选、每波强化祭坛加持，第 5/10 波迎接巅峰镜像决战",
            "首领",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.BossRush)),
        new(
            ESpecialModeId.SandboxLab.ToString(),
            ESpecialModeId.SandboxLab,
            "sandbox",
            GamePlayMode.SandboxLab.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.SandboxLab),
            "全 10 格解锁、无限免费刷新，支持直发任意原版/Mod 卡牌、编辑附魔属性与零副作用自镜像/野怪实战测试（严格三禁隔离）",
            "沙盒",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: false,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.SandboxLab)),
        new(
            ESpecialModeId.HextechAugments.ToString(),
            ESpecialModeId.HextechAugments,
            "hextech",
            GamePlayMode.HextechAugments.ToString(),
            PresetCatalog.GetSpecialModeNameZh(ESpecialModeId.HextechAugments),
            "Day 1 / Day 4 / Day 7 三阶段原生三选一海克斯强化（白银/黄金/棱彩，每阶段免费刷新 1 次），选中后常驻技能栏随时查看效果！",
            "海克斯",
            AllowsStandardGhostPool: false,
            AllowsLeaderboard: true,
            PresetCatalog.Create(EGameModePreset.PureOfficial, ESpecialModeId.HextechAugments)),
    ];

    private static bool TryParsePresetId(string? raw, out EGameModePreset preset)
    {
        preset = EGameModePreset.PureOfficial;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string key = raw.Trim().ToLowerInvariant().Replace("-", "_");
        switch (key)
        {
            case "pureofficial":
            case "pure_official":
            case "official":
            case "standard":
                preset = EGameModePreset.PureOfficial;
                return true;
            case "enhancedfun":
            case "enhanced_fun":
            case "enhanced":
            case "fun":
                preset = EGameModePreset.EnhancedFun;
                return true;
            case "extremeroguelike":
            case "extreme_roguelike":
            case "extreme":
            case "roguelike":
                preset = EGameModePreset.ExtremeRoguelike;
                return true;
            case "custom":
                preset = EGameModePreset.Custom;
                return true;
            default:
                return Enum.TryParse(raw.Trim(), ignoreCase: true, out preset);
        }
    }

    private static bool TryParseSpecialModeId(string? raw, out ESpecialModeId mode)
    {
        mode = ESpecialModeId.Standard;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string key = raw.Trim().ToLowerInvariant().Replace("-", "_");
        switch (key)
        {
            case "standard":
            case "normal":
            case "classic":
                mode = ESpecialModeId.Standard;
                return true;
            case "endless":
            case "endlesstower":
            case "endless_tower":
                mode = ESpecialModeId.EndlessTower;
                return true;
            case "crosshero":
            case "cross_hero":
            case "crossheromayhem":
            case "cross_hero_mayhem":
                mode = ESpecialModeId.CrossHeroMayhem;
                return true;
            case "mutator":
            case "mutatorchallenge":
            case "mutator_challenge":
                mode = ESpecialModeId.MutatorChallenge;
                return true;
            case "daily":
            case "dailychallenge":
            case "daily_challenge":
                mode = ESpecialModeId.DailyChallenge;
                return true;
            case "bossrush":
            case "boss_rush":
            case "boss":
                mode = ESpecialModeId.BossRush;
                return true;
            case "sandbox":
            case "sandboxlab":
            case "sandbox_lab":
                mode = ESpecialModeId.SandboxLab;
                return true;
            case "hextech":
            case "hextechaugments":
            case "hextech_augments":
                mode = ESpecialModeId.HextechAugments;
                return true;
            default:
                return Enum.TryParse(raw.Trim(), ignoreCase: true, out mode);
        }
    }

    private static string ResolvePresetNameZh(EGameModePreset preset)
        => PresetCatalog.GetPresetNameZh(preset);

    private static string ResolveModeNameZh(ESpecialModeId mode)
        => PresetCatalog.GetSpecialModeNameZh(mode);

    /// <summary>判断是否属于支持在切换时一致保留已选肉鸽词条的玩法模式。</summary>
    private static bool ModePreservesSelectedMutators(ESpecialModeId mode) =>
        mode is ESpecialModeId.MutatorChallenge
            or ESpecialModeId.EndlessTower
            or ESpecialModeId.CrossHeroMayhem
            or ESpecialModeId.BossRush
            or ESpecialModeId.HextechAugments;

    private static List<PresetCardSpec> CloneStartingCardSpecs(List<PresetCardSpec>? source)
    {
        if (source == null || source.Count == 0)
            return new List<PresetCardSpec>();

        var copy = new List<PresetCardSpec>(source.Count);
        foreach (var spec in source)
        {
            if (spec == null) continue;
            copy.Add(new PresetCardSpec
            {
                TemplateId = spec.TemplateId,
                Tier = spec.Tier,
                Enchantment = spec.Enchantment,
            });
        }
        return copy;
    }

    private static IReadOnlyDictionary<string, MutatorMetadata>? ResolveAvailableModMutators(
        ServerModHost? modHost,
        BazaarCore.Mods.RunContentSelection selection)
    {
        if (modHost == null)
            return null;

        var list = modHost.GetAllAvailableMutators(selection);
        if (list == null || list.Count == 0)
            return null;

        var dict = new Dictionary<string, MutatorMetadata>(list.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var m in list)
        {
            if (m != null && !string.IsNullOrWhiteSpace(m.Id))
                dict[m.Id.Trim()] = m;
        }
        return dict;
    }

    private static string ResolveMutatorNameZh(string id, IReadOnlyDictionary<string, MutatorMetadata>? extraMutators)
    {
        var meta = MutatorCatalog.TryGet(id, extraMutators);
        return meta != null && !string.IsNullOrWhiteSpace(meta.NameZh) ? meta.NameZh : id;
    }

    /// <summary>
    /// 统一处理模式/预设切换时的词条保留与过滤，记录每条被移除或冲突词条的明确中文原因，杜绝静默清空。
    /// </summary>
    private static void ApplyMutatorsForModeSwitch(
        CustomRunRuleSet current,
        CustomRunRuleSet next,
        ESpecialModeId targetMode,
        bool preserveCustomMutators,
        ServerModHost? modHost,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators,
        List<FilteredMutatorReason> filteredMutators)
    {
        if (targetMode == ESpecialModeId.DailyChallenge)
        {
            if (current.MutatorIds is { Count: > 0 } && current.SpecialModeId != ESpecialModeId.DailyChallenge)
            {
                foreach (var rawId in current.MutatorIds)
                {
                    if (string.IsNullOrWhiteSpace(rawId)) continue;
                    string id = rawId.Trim();
                    string nameZh = ResolveMutatorNameZh(id, extraMutators);
                    filteredMutators.Add(new FilteredMutatorReason(
                        id,
                        nameZh,
                        "DAILY_FIXED_MUTATORS",
                        $"「每日同种子挑战」固定使用当日词条，原已选词条「{nameZh}」未带入"));
                }
            }
            return;
        }

        if (preserveCustomMutators || ModePreservesSelectedMutators(targetMode))
        {
            if (current.MutatorIds is { Count: > 0 })
            {
                var report = MutatorCatalog.NormalizeAndResolveConflictsWithReport(
                    current.MutatorIds,
                    maxCount: MutatorCatalog.MaxSelectedMutators,
                    extraMutators: extraMutators,
                    preserveUnregistered: modHost == null);
                next.MutatorIds = report.KeptIds;
                filteredMutators.AddRange(report.Filtered);
            }
            else
            {
                next.MutatorIds = new List<string>();
            }
            return;
        }

        // Standard / SandboxLab 非 Custom 档位不自动继承词条，显式列出清空原因
        next.MutatorIds = new List<string>();
        if (current.MutatorIds is { Count: > 0 })
        {
            string modeNameZh = ResolveModeNameZh(targetMode);
            foreach (var rawId in current.MutatorIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string id = rawId.Trim();
                string nameZh = ResolveMutatorNameZh(id, extraMutators);
                filteredMutators.Add(new FilteredMutatorReason(
                    id,
                    nameZh,
                    "MODE_UNSUPPORTED",
                    $"「{modeNameZh}」模式不自动继承词条，已清空「{nameZh}」"));
            }
        }
    }

    private static void AppendDailyChallengeClearedNotices(
        CustomRunRuleSet current,
        List<string> noticesZh,
        List<string> warningsZh)
    {
        var clearedParts = new List<string>(4);
        if ((current.StartingItems is { Count: > 0 }) || (current.StartingSkills is { Count: > 0 }))
            clearedParts.Add("开局固定物品/技能");
        if (current.StartingOfficialEventIds is { Count: > 0 })
            clearedParts.Add("开局官方活动");
        if (current.AllowMultiplePartnerPortals)
            clearedParts.Add("多搭档传送门");
        if (current.GhostOpponentMode == EGhostOpponentMode.FixedLineup || !string.IsNullOrWhiteSpace(current.SelectedGhostLineupId))
            clearedParts.Add("固定对手剧本");

        if (clearedParts.Count > 0)
        {
            string note = $"「每日同种子挑战」为保证公平同种子榜单，不带入{string.Join("、", clearedParts)}，已自动清空/重置";
            noticesZh.Add(note);
            warningsZh.Add(note);
        }
    }

    private static void PreserveUserPreferencesAcrossSwitch(
        CustomRunRuleSet current,
        CustomRunRuleSet next,
        ESpecialModeId targetMode)
    {
        if (current.SelectedModIds is { Count: > 0 })
        {
            next.SelectedModIds = new List<string>(current.SelectedModIds);
        }
        // 非每日挑战切换模式/预设时保留玩家已配置的开局固定物品、技能、官方开局活动、多搭档设置与固定对手剧本（与 F8 本地切模式逻辑对齐）
        if (targetMode != ESpecialModeId.DailyChallenge)
        {
            if (current.StartingItems is { Count: > 0 })
                next.StartingItems = CloneStartingCardSpecs(current.StartingItems);
            if (current.StartingSkills is { Count: > 0 })
                next.StartingSkills = CloneStartingCardSpecs(current.StartingSkills);
            if (current.StartingOfficialEventIds is { Count: > 0 })
                next.StartingOfficialEventIds = new List<string>(current.StartingOfficialEventIds);
            next.AllowMultiplePartnerPortals = current.AllowMultiplePartnerPortals;
            next.GhostOpponentMode = current.GhostOpponentMode;
            next.SelectedGhostLineupId = current.SelectedGhostLineupId;
            next.AllMiniSizePolicy = current.AllMiniSizePolicy;
            next.RandomTagWeights = current.RandomTagWeights?.NormalizedCopy();
            next.MirrorLootEnabled = current.MirrorLootEnabled;
            next.AllEnchantedMaxSlots = current.AllEnchantedMaxSlots;
            if (current.HistoricalCardOverrides is { Count: > 0 })
            {
                next.HistoricalCardOverrides = new Dictionary<string, string>(
                    current.HistoricalCardOverrides,
                    StringComparer.OrdinalIgnoreCase);
                next.HistoricalPresetId = current.HistoricalPresetId;
            }
        }
        else
        {
            next.GhostOpponentMode = EGhostOpponentMode.Random;
            next.SelectedGhostLineupId = null;
            next.HistoricalCardOverrides = null;
            next.HistoricalPresetId = null;
        }
        // 保留种子与随机英雄排除名单
        next.CustomSeedText = current.CustomSeedText;
        next.ExcludedRandomHeroes = current.ExcludedRandomHeroes is { Count: > 0 }
            ? new List<string>(current.ExcludedRandomHeroes)
            : new List<string>();
    }

    private static void AppendPostStoreStrippedMutators(
        List<string> preSaveMutators,
        List<string> postSaveMutators,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators,
        List<FilteredMutatorReason> filteredMutators)
    {
        if (preSaveMutators.Count == 0)
            return;

        var keptSet = new HashSet<string>(postSaveMutators ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        var alreadyReported = new HashSet<string>(filteredMutators.Select(f => f.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var id in preSaveMutators)
        {
            if (!keptSet.Contains(id) && alreadyReported.Add(id))
            {
                string nameZh = ResolveMutatorNameZh(id, extraMutators);
                filteredMutators.Add(new FilteredMutatorReason(
                    id,
                    nameZh,
                    "UNKNOWN_OR_UNAVAILABLE",
                    $"词条「{nameZh}」不存在或所属 Mod 未启用，已自动忽略"));
            }
        }
    }

    private static void FinalizeMutatorFeedback(
        CustomRunRuleSet updated,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators,
        List<string> noticesZh,
        List<string> warningsZh,
        List<FilteredMutatorReason> filteredMutators)
    {
        if (updated.MutatorIds is { Count: > 0 })
        {
            string names = string.Join("、", updated.MutatorIds.Select(id => ResolveMutatorNameZh(id, extraMutators)));
            if (updated.SpecialModeId == ESpecialModeId.DailyChallenge)
                noticesZh.Add($"今日固定词条：{names}");
            else
                noticesZh.Add($"已保留 {updated.MutatorIds.Count} 条词条（{names}）");
        }

        if (filteredMutators.Count > 0)
        {
            string filterSummary = string.Join("；", filteredMutators.Select(f => f.ReasonZh));
            noticesZh.Add(filterSummary);
            warningsZh.Add(filterSummary);
        }
    }

    private static IResult BuildSwitchResponse(
        CustomRunRuleSet updated,
        string baseMessageZh,
        List<string> noticesZh,
        List<string> warningsZh,
        List<FilteredMutatorReason> filteredMutators)
    {
        string presetNameZh = ResolvePresetNameZh(updated.PresetId);
        string modeNameZh = ResolveModeNameZh(updated.SpecialModeId);
        string messageZh = noticesZh.Count > 0
            ? $"{baseMessageZh}；{string.Join("；", noticesZh)}"
            : baseMessageZh;
        string? warningZh = warningsZh.Count > 0
            ? string.Join("；", warningsZh)
            : null;

        return Results.Json(new
        {
            ok = true,
            presetId = updated.PresetId.ToString(),
            presetNameZh,
            specialModeId = updated.SpecialModeId.ToString(),
            specialModeNameZh = modeNameZh,
            messageZh,
            warningZh,
            preservedMutatorIds = updated.MutatorIds ?? new List<string>(),
            filteredMutators = filteredMutators.Select(f => new
            {
                id = f.Id,
                nameZh = f.NameZh,
                reasonCode = f.ReasonCode,
                reasonZh = f.ReasonZh,
            }).ToList(),
            noticesZh,
            rules = updated,
        }, JsonOpts);
    }

    private static IResult BuildAuthErrorResult(string code, string messageZh) =>
        Results.Json(new
        {
            ok = false,
            error = messageZh,
            messageZh,
            code,
        }, JsonOpts, statusCode: StatusCodes.Status401Unauthorized);

    private static Session? FindSessionForAccount(SessionStore? sessions, string accountId)
    {
        if (sessions == null || string.IsNullOrWhiteSpace(accountId))
            return null;

        if (Guid.TryParse(accountId, out var parsed))
        {
            return sessions.GetByAccount(parsed.ToString("N"))
                ?? sessions.GetByAccount(parsed.ToString("D"));
        }
        return sessions.GetByAccount(accountId);
    }

    /// <summary>
    /// P1-15：从 HTTP 请求头解析并解码用户名（支持 UTF-8 URL 编码与 Base64 编码，彻底兼容非 ASCII 中文账号名）。
    /// 优先级：X-Bazaar-Username-Utf8 -> X-Username-B64 -> X-Username-Utf8 -> X-Username -> uid。
    /// </summary>
    public static string? ResolveUsernameFromHeaders(HttpContext ctx)
    {
        if (ctx == null) return null;
        var headers = ctx.Request.Headers;

        string? decoded = TryDecodePercentUtf8(headers[UsernameUtf8Header].ToString());
        if (!string.IsNullOrEmpty(decoded))
            return decoded;

        decoded = TryDecodeBase64Utf8(headers[UsernameBase64Header].ToString());
        if (!string.IsNullOrEmpty(decoded))
            return decoded;

        decoded = TryDecodePercentUtf8(headers["X-Username-Utf8"].ToString());
        if (!string.IsNullOrEmpty(decoded))
            return decoded;

        decoded = TryDecodePercentUtf8(headers["X-Username"].ToString());
        if (!string.IsNullOrEmpty(decoded))
            return decoded;

        decoded = TryDecodePercentUtf8(headers["uid"].ToString());
        if (!string.IsNullOrEmpty(decoded))
            return decoded;

        return null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string? TryDecodePercentUtf8(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        if (!trimmed.Contains('%'))
            return trimmed;

        try
        {
            // 严格 RFC3986 %XX 字节流解析：任意非法百分号转义或无效 UTF-8 字节序列立即返回 null，
            // 确保降级回落到后续合法候选用户名头，绝不原样透传 "%FF%FE" 误建脏账号
            var bytes = new List<byte>(trimmed.Length);
            int i = 0;
            while (i < trimmed.Length)
            {
                char ch = trimmed[i];
                if (ch == '%')
                {
                    if (i + 2 >= trimmed.Length
                        || !TryParseHexNibble(trimmed[i + 1], out int hi)
                        || !TryParseHexNibble(trimmed[i + 2], out int lo))
                    {
                        return null;
                    }

                    bytes.Add((byte)((hi << 4) | lo));
                    i += 3;
                }
                else if (ch <= 0x7F)
                {
                    bytes.Add((byte)ch);
                    i++;
                }
                else
                {
                    int start = i;
                    while (i < trimmed.Length && trimmed[i] != '%' && trimmed[i] > 0x7F)
                        i++;
                    bytes.AddRange(StrictUtf8.GetBytes(trimmed.Substring(start, i - start)));
                }
            }

            string decoded = StrictUtf8.GetString(bytes.ToArray()).Trim();
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool TryParseHexNibble(char c, out int value)
    {
        if (c >= '0' && c <= '9') { value = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { value = c - 'a' + 10; return true; }
        if (c >= 'A' && c <= 'F') { value = c - 'A' + 10; return true; }
        value = 0;
        return false;
    }

    private static string? TryDecodeBase64Utf8(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string trimmed = raw.Trim();
        // 同时兼容标准 Base64 与 Base64Url（- / _ 及省略尾部 = 填充）
        string normalized = trimmed.Replace('-', '+').Replace('_', '/');
        int mod = normalized.Length % 4;
        if (mod == 2) normalized += "==";
        else if (mod == 3) normalized += "=";
        else if (mod == 1) return null;

        try
        {
            byte[] bytes = Convert.FromBase64String(normalized);
            string decoded = StrictUtf8.GetString(bytes).Trim();
            return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// `/custom-rules/me*` 端点专用严格身份解析：
    /// 1. 携带 Authorization 头时必须命中有效 AccessToken，令牌无效/过期立即返回 HTTP 401，绝不静默降级至 guest 或其他头；
    /// 2. 开启公网严格鉴权（BAZAAR_STRICT_AUTH=1）时仅接受有效 Bearer Token；
    /// 3. 默认本地兼容模式下允许已存在的 X-Account-Id / UTF-8 用户名头（账号未开启口令保护且无身份冲突时），
    ///    完全无凭据或无效凭据一律严格返回 HTTP 401，彻底根除未登录态静默写入 guest 返 200 的问题。
    /// </summary>
    public static bool TryResolveAuthenticatedAccountId(
        HttpContext ctx,
        AccountStore accounts,
        out string accountId,
        out IResult? errorResult)
    {
        accountId = string.Empty;
        errorResult = null;

        if (ctx == null || accounts == null)
        {
            errorResult = BuildAuthErrorResult("AUTH_REQUIRED", "尚未登录游戏账号，请先在游戏内登录进入大厅后再试。");
            return false;
        }

        string auth = ctx.Request.Headers["Authorization"].ToString().Trim();
        if (!string.IsNullOrEmpty(auth))
        {
            var byToken = accounts.FindByAccessToken(auth);
            if (byToken != null)
            {
                accountId = byToken.AccountId.ToString("D");
                return true;
            }

            errorResult = BuildAuthErrorResult("INVALID_TOKEN", "登录令牌无效或已过期，请重新登录游戏后再试。");
            return false;
        }

        if (AccountAuthResolver.IsStrictAuthEnabled())
        {
            errorResult = BuildAuthErrorResult("AUTH_REQUIRED", "当前服务器已开启严格鉴权，请先登录获取有效令牌后再试。");
            return false;
        }

        string rawAccountId = ctx.Request.Headers["X-Account-Id"].ToString().Trim();
        if (string.IsNullOrEmpty(rawAccountId))
            rawAccountId = ctx.Request.Headers["aid"].ToString().Trim();

        var byId = !string.IsNullOrEmpty(rawAccountId) ? accounts.FindByAccountId(rawAccountId) : null;
        string? rawUsername = ResolveUsernameFromHeaders(ctx);

        if (!string.IsNullOrEmpty(rawAccountId) && byId == null && string.IsNullOrEmpty(rawUsername))
        {
            errorResult = BuildAuthErrorResult("INVALID_ACCOUNT_ID", "账号标识无效或尚未注册，请先在游戏内登录进入大厅后再试。");
            return false;
        }

        if (!string.IsNullOrEmpty(rawUsername))
        {
            var byName = accounts.FindByUsername(rawUsername);
            if ((byName != null && byName.HasSecretProtection) || (byId != null && byId.HasSecretProtection))
            {
                errorResult = BuildAuthErrorResult("PASSWORD_AUTH_REQUIRED", "该账号已开启口令保护，请使用登录令牌访问。");
                return false;
            }
            if (byId != null && byName != null && byId.AccountId != byName.AccountId)
            {
                errorResult = BuildAuthErrorResult("IDENTITY_MISMATCH", "账号标识与用户名不匹配，请使用有效登录令牌重新登录。");
                return false;
            }

            var resolved = byName ?? byId ?? accounts.GetOrCreateByName(rawUsername);
            accountId = resolved.AccountId.ToString("D");
            return true;
        }

        if (byId != null)
        {
            if (byId.HasSecretProtection)
            {
                errorResult = BuildAuthErrorResult("PASSWORD_AUTH_REQUIRED", "该账号已开启口令保护，请使用登录令牌访问。");
                return false;
            }
            accountId = byId.AccountId.ToString("D");
            return true;
        }

        errorResult = BuildAuthErrorResult("AUTH_REQUIRED", "尚未登录游戏账号，请先在游戏内登录进入大厅后再修改或读取个人规则。");
        return false;
    }

    /// <summary>
    /// 按 Bearer Token -> X-Account-Id (aid) -> UTF-8/URL/Base64 用户名头（X-Bazaar-Username-Utf8 / X-Username-B64 / X-Username-Utf8 / X-Username / uid）-> guest 顺序解析账号标识（保留用于旧调用方与单测向后兼容）。
    /// </summary>
    public static string ResolveAccountId(HttpContext ctx, AccountStore accounts)
    {
        string auth = ctx.Request.Headers["Authorization"].ToString();
        var byToken = accounts.FindByAccessToken(auth);
        if (byToken != null)
            return byToken.AccountId.ToString("D");

        string rawAccountId = ctx.Request.Headers["X-Account-Id"].ToString().Trim();
        if (string.IsNullOrEmpty(rawAccountId))
            rawAccountId = ctx.Request.Headers["aid"].ToString().Trim();

        if (!string.IsNullOrEmpty(rawAccountId))
        {
            var byId = accounts.FindByAccountId(rawAccountId);
            if (byId != null)
                return byId.AccountId.ToString("D");
        }

        string? rawUsername = ResolveUsernameFromHeaders(ctx);
        if (!string.IsNullOrEmpty(rawUsername))
        {
            var byName = accounts.FindByUsername(rawUsername) ?? accounts.GetOrCreateByName(rawUsername);
            return byName.AccountId.ToString("D");
        }

        if (!string.IsNullOrEmpty(rawAccountId))
            return Guid.TryParse(rawAccountId, out var g) ? g.ToString("D") : rawAccountId;

        return accounts.GetOrCreateByName("guest").AccountId.ToString("D");
    }
}
