using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarServer.Accounts;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Tournament;
using Microsoft.Net.Http.Headers;

namespace BazaarServer.Mods;

/// <summary>
/// 服务端 Mod 增量分发、热重载管理与四层中文词典同步 API：
/// - GET  /api/mods/manifest           ：返回 Mod 列表、启停状态、modSetHash、视觉绑定表、自定义目录与 PNG 资产 SHA-256 列表（支持 ETag/304）
/// - GET  /api/mods/bundle/{modId}     ：返回单个 Mod 元数据、本地化覆盖与自定义视觉映射
/// - GET  /api/mods/assets/{sha256}    ：高效流式返回自定义 PNG/WebP 纹理（带强不可变缓存与 ETag）
/// - GET  /api/mods/active-bindings    ：返回当前活跃对局内各 InstanceId 对应的自定义卡视觉/文本绑定
/// - GET  /api/runs/{runId}/visual-bindings ：按 runId 查询实例级视觉绑定（客户端侧信道别名）
/// - POST /api/mods/reload             ：热重载 mods/ 目录与 custom_zh_overlay.json
/// - POST /api/mods/{modId}/toggle     ：运行时开关指定 Mod
/// - GET  /api/localization/overlay    ：下发合并后的四层 custom_zh_overlay.json（带 SHA-256 ETag/304；兼容 /api/localization/zh-overlay）
/// </summary>
public static class ModEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class ToggleModBody
    {
        public bool? Enabled { get; set; }
    }

    public static void Map(WebApplication app)
    {
        // 1. 全量 Mod 清单与视觉绑定总表（支持 ETag 协商缓存）
        app.MapGet("/api/mods/manifest", (HttpContext ctx, ServerModHost modHost) =>
        {
            var clientManifest = modHost.Registry.BuildClientManifestDto();
            string etag = $"\"{clientManifest.ManifestHash}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

            var statuses = modHost.GetAllModStatuses();
            var customCards = new List<object>();
            var customEvents = new List<object>();
            foreach (var pkg in modHost.Registry.LoadedPackages)
            {
                foreach (var c in pkg.Cards)
                {
                    customCards.Add(new
                    {
                        modId = pkg.Manifest.Id,
                        customId = c.CustomId,
                        baseVisualTemplateId = c.BaseVisualTemplateId,
                        type = c.Type,
                        size = c.Size,
                        startingTier = c.StartingTier,
                        heroes = c.Heroes,
                        tags = c.Tags,
                        titleZh = c.TitleZh,
                        descZh = c.DescZh,
                        customArtFile = c.CustomArtFile,
                    });
                }
                foreach (var e in pkg.Events)
                {
                    customEvents.Add(new
                    {
                        modId = pkg.Manifest.Id,
                        customId = e.EventId,
                        baseVisualTemplateId = e.BaseVisualTemplateId,
                        titleZh = e.TitleZh,
                        descZh = e.DescZh,
                        heroes = e.Heroes,
                    });
                }
            }

            return Results.Json(new
            {
                schemaVersion = clientManifest.SchemaVersion,
                serverVersion = WorkshopEndpoints.ResolveServerVersion(),
                generatedAtUtc = clientManifest.GeneratedAtUtc,
                modSetHash = modHost.ModSetHash,
                manifestHash = clientManifest.ManifestHash,
                localizationHash = clientManifest.LocalizationHash,
                visualCatalogHash = clientManifest.VisualCatalogHash,
                forcesGhostPoolIsolation = modHost.ForcesGhostPoolIsolation,
                mods = statuses,
                visualBindings = modHost.VisualBindingsByCustomId,
                customCards,
                customEvents,
                customMutators = modHost.ModCustomMutators,
                assets = clientManifest.Assets.Select(a => new
                {
                    a.ModId,
                    a.LogicalPath,
                    a.Sha256,
                    a.Bytes,
                    a.Width,
                    a.Height,
                    a.ContentType,
                    url = $"/api/mods/assets/{a.Sha256}",
                }).ToList(),
            }, JsonOpts);
        });

        // 2. 单个 Mod 详情包（元数据 + 本地化 + 自定义内容与视觉映射）
        app.MapGet("/api/mods/bundle/{modId}", (string modId, ServerModHost modHost) =>
        {
            var pkg = modHost.FindDiscoveredPackage(modId);
            if (pkg == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = $"未找到指定的 Mod：{modId}",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            bool enabled = modHost.IsModEnabled(pkg.Manifest.Id);
            bool loaded = modHost.Registry.LoadedPackages.Any(p =>
                string.Equals(p.Manifest.Id, pkg.Manifest.Id, StringComparison.OrdinalIgnoreCase));

            return Results.Json(new
            {
                ok = true,
                enabled,
                loaded,
                packageHash = pkg.PackageHash,
                manifest = pkg.Manifest,
                localization = pkg.LocalizationOverlay,
                visualBindings = pkg.VisualBindingsByCustomId,
                cards = pkg.Cards.Select(c => new
                {
                    c.CustomId,
                    c.BaseVisualTemplateId,
                    c.Type,
                    c.Size,
                    c.StartingTier,
                    c.Heroes,
                    c.Tags,
                    c.TitleZh,
                    c.DescZh,
                    c.CustomArtFile,
                }).ToList(),
                events = pkg.Events.Select(e => new
                {
                    customId = e.EventId,
                    e.BaseVisualTemplateId,
                    e.TitleZh,
                    e.DescZh,
                    e.Heroes,
                }).ToList(),
                modes = pkg.Modes,
                customMechanicCount = pkg.Mechanics.Count,
                mechanics = pkg.Mechanics,
                assets = pkg.AssetsByLogicalPath.Values.Select(a => new
                {
                    a.LogicalPath,
                    a.Sha256,
                    a.Bytes,
                    a.Width,
                    a.Height,
                    a.ContentType,
                    url = $"/api/mods/assets/{a.Sha256}",
                }).ToList(),
            }, JsonOpts);
        });

        // 3. Mod 纹理资产内容寻址下载（SHA-256 不可变强缓存）
        app.MapGet("/api/mods/assets/{sha256}", (HttpContext ctx, string sha256, ServerModHost modHost) =>
        {
            if (!modHost.TryResolveAssetBySha256(sha256, out var asset) || asset == null || !File.Exists(asset.FullFilePath))
            {
                return Results.Json(new
                {
                    ok = false,
                    error = $"未找到 SHA-256 为 {sha256} 的 Mod 资产文件",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            string etag = $"\"{asset.Sha256}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "public, max-age=31536000, immutable";
            return Results.File(asset.FullFilePath, asset.ContentType, enableRangeProcessing: true);
        });

        // 4. 当前活跃对局实例级视觉绑定查询（P0-26：支持 ?watchCode= / ?runId= / ?accountId= 或按账号自动定位，附 X-Visual-Bindings-Rev / X-Mod-Set-Hash 响应头）
        app.MapGet("/api/mods/active-bindings", (
            HttpContext ctx,
            AccountStore accounts,
            SessionStore sessions,
            ServerModHost modHost) =>
        {
            var lobbies = ctx.RequestServices.GetService<LobbyStore>();
            string? watchCodeQuery = ctx.Request.Query["watchCode"].FirstOrDefault();
            string? runIdQuery = ctx.Request.Query["runId"].FirstOrDefault();
            string? accountIdQuery = ctx.Request.Query["accountId"].FirstOrDefault();
            return BuildActiveBindingsResponse(ctx, watchCodeQuery, runIdQuery, accountIdQuery, accounts, sessions, lobbies, modHost);
        });

        app.MapGet("/api/runs/{runId}/visual-bindings", (
            HttpContext ctx,
            string runId,
            AccountStore accounts,
            SessionStore sessions,
            ServerModHost modHost) =>
        {
            var lobbies = ctx.RequestServices.GetService<LobbyStore>();
            return BuildActiveBindingsResponse(ctx, null, runId, null, accounts, sessions, lobbies, modHost);
        });

        // 5. 热重载全部 Mod 与外挂中文词典（P0-36：全服统一 AdminAccessGuard 鉴权）
        app.MapPost("/api/mods/reload", (HttpContext ctx, ServerModHost modHost) =>
        {
            var guard = AdminAccessGuard.ResolveFrom(ctx.RequestServices);
            if (guard.TryReject(ctx, JsonOpts, out var denied,
                errorCode: "ADMIN_ACCESS_DENIED",
                customMessageZh: "仅限服务器本机管理员或携带有效 X-Workshop-Token 的运维请求热重载全服 Mod。"))
            {
                return denied!;
            }

            var report = modHost.Reload();
            return Results.Json(new
            {
                ok = report.Succeeded,
                messageZh = report.Succeeded
                    ? $"已热重载 {report.LoadedModIdsInOrder.Count} 个 Mod（自定义卡 {report.TotalCustomCards} 张，资产 {report.TotalAssets} 个）"
                    : $"热重载完成但存在校验告警（已加载 {report.LoadedModIdsInOrder.Count} 个，拒绝 {report.RejectedModIds.Count} 个）",
                modSetHash = report.ModSetHash,
                report,
                mods = modHost.GetAllModStatuses(),
            }, JsonOpts);
        });

        // 6. 运行时启停指定 Mod（P0-36：全服统一 AdminAccessGuard 鉴权）
        app.MapPost("/api/mods/{modId}/toggle", async (HttpContext ctx, string modId, ServerModHost modHost) =>
        {
            var guard = AdminAccessGuard.ResolveFrom(ctx.RequestServices);
            if (guard.TryReject(ctx, JsonOpts, out var denied,
                errorCode: "ADMIN_ACCESS_DENIED",
                customMessageZh: "仅限服务器本机管理员或携带有效 X-Workshop-Token 的运维请求启停全服 Mod。"))
            {
                return denied!;
            }

            bool? desiredEnabled = null;
            if (ctx.Request.ContentLength is > 0)
            {
                try
                {
                    var body = await JsonSerializer.DeserializeAsync<ToggleModBody>(ctx.Request.Body, JsonOpts);
                    desiredEnabled = body?.Enabled;
                }
                catch
                {
                    return Results.Json(new
                    {
                        ok = false,
                        error = "请求体 JSON 格式无效，期望 {\"enabled\": true|false} 或留空自动翻转",
                    }, JsonOpts, statusCode: StatusCodes.Status400BadRequest);
                }
            }

            var (found, enabled, report) = modHost.ToggleMod(modId, desiredEnabled);
            if (!found)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = $"未找到指定的 Mod：{modId}",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            return Results.Json(new
            {
                ok = true,
                modId,
                enabled,
                messageZh = enabled ? $"已启用 Mod「{modId}」并完成热重载" : $"已禁用 Mod「{modId}」并完成热重载",
                modSetHash = report.ModSetHash,
                report,
            }, JsonOpts);
        });

        // 7. 合并后的四层中文外挂词典下发（支持 ETag/304 与双路由别名）
        IResult HandleLocalizationOverlay(HttpContext ctx, ServerModHost modHost)
        {
            var exported = modHost.ExportMergedLocalization();
            string etag = $"\"{exported.Sha256}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            ctx.Response.Headers["X-Localization-Sha256"] = exported.Sha256;
            ctx.Response.Headers["X-Localization-Entries"] = exported.TotalOverlayEntryCount.ToString();
            return Results.Content(exported.Json, "application/json; charset=utf-8", Encoding.UTF8);
        }

        app.MapGet("/api/localization/overlay", HandleLocalizationOverlay);
        app.MapGet("/api/localization/zh-overlay", HandleLocalizationOverlay);
    }

    private static IResult BuildActiveBindingsResponse(
        HttpContext ctx,
        string? watchCode,
        string? runId,
        string? accountId,
        AccountStore accounts,
        SessionStore sessions,
        LobbyStore? lobbies,
        ServerModHost modHost)
    {
        SessionRegistry.Handle? handle = null;

        // 优先级：watchCode > runId > accountId > Authorization 令牌 > 本机回环默认
        if (!string.IsNullOrWhiteSpace(watchCode))
        {
            string trimmedCode = watchCode.Trim();
            var lobby = lobbies != null ? (lobbies.GetByCode(trimmedCode) ?? lobbies.Get(trimmedCode)) : null;
            if (lobby == null || lobby.IsCancelled)
            {
                return Results.Json(new
                {
                    ok = false,
                    code = "SPECTATE_NOT_FOUND",
                    error = $"未找到对应的观战房间：{trimmedCode}",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            if (!string.IsNullOrWhiteSpace(accountId))
            {
                string normAid = LobbyStore.NormalizeAccountKey(accountId);
                if (lobbies!.FindMember(lobby, normAid) == null)
                {
                    return Results.Json(new
                    {
                        ok = false,
                        code = "TARGET_NOT_IN_LOBBY",
                        error = $"目标玩家不在观战房间 {lobby.Code} 中",
                    }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
                }

                handle = TryFindHandleByAccountId(normAid, accountId, sessions);
            }
            else
            {
                List<string> candidateAccountIds;
                lock (lobby.Members)
                {
                    candidateAccountIds = lobby.Members
                        .OrderBy(m => m.IsAi ? 1 : 0)
                        .ThenBy(m => m.HasFinishedRun ? 1 : 0)
                        .Select(m => m.AccountId)
                        .ToList();
                }

                foreach (string aid in candidateAccountIds)
                {
                    handle = TryFindHandleByAccountId(aid, aid, sessions);
                    if (handle != null) break;
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(runId))
        {
            handle = SessionRegistry.TryFindByRunId(runId.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(accountId))
        {
            string normAid = LobbyStore.NormalizeAccountKey(accountId);
            handle = TryFindHandleByAccountId(normAid, accountId, sessions);
        }
        else
        {
            string? auth = ctx.Request.Headers.Authorization.FirstOrDefault();
            var acc = !string.IsNullOrWhiteSpace(auth) ? accounts.FindByAccessToken(auth) : null;
            if (acc != null)
            {
                handle = TryFindHandleByAccountId(
                    acc.AccountId.ToString("N"),
                    acc.AccountId.ToString("D"),
                    sessions);
            }

            // 兼容非回环联机客户端：当 Bearer Token 尚未就绪或与游戏通道短时失步时，
            // 回退按 NameAuth 附带的 X-Account-Id / aid / UTF-8 用户名请求头定位本人活跃对局（只读视觉绑定，与 ?accountId= 同等只读口径）。
            if (handle == null)
            {
                string rawHeaderAccountId = ctx.Request.Headers["X-Account-Id"].FirstOrDefault()?.Trim()
                    ?? ctx.Request.Headers["aid"].FirstOrDefault()?.Trim()
                    ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(rawHeaderAccountId))
                {
                    string normAid = LobbyStore.NormalizeAccountKey(rawHeaderAccountId);
                    handle = TryFindHandleByAccountId(normAid, rawHeaderAccountId, sessions);
                    if (handle == null)
                    {
                        var byId = accounts.FindByAccountId(rawHeaderAccountId);
                        if (byId != null)
                        {
                            handle = TryFindHandleByAccountId(
                                byId.AccountId.ToString("N"),
                                byId.AccountId.ToString("D"),
                                sessions);
                        }
                    }
                }
            }

            if (handle == null)
            {
                string? rawHeaderUsername = CustomRuleEndpoints.ResolveUsernameFromHeaders(ctx);
                if (!string.IsNullOrWhiteSpace(rawHeaderUsername))
                {
                    var byName = accounts.FindByUsername(rawHeaderUsername);
                    if (byName != null)
                    {
                        handle = TryFindHandleByAccountId(
                            byName.AccountId.ToString("N"),
                            byName.AccountId.ToString("D"),
                            sessions);
                    }
                }
            }

            // 本机回环兜底（《巴扎伴侣》离线直连 127.0.0.1:28080 且未走代理截获 Token 时，自动命中本机活跃对局）
            if (handle == null && string.IsNullOrWhiteSpace(auth)
                && ctx.Connection.RemoteIpAddress != null
                && System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
            {
                handle = SessionRegistry.TryGetSingleOrLatest();
            }
        }

        var run = handle?.Run;
        var modView = run != null ? modHost.ResolveReadOnlyModView(run.CustomRules?.SelectedModIds) : default;
        int revision = (run?.VisualBindingsRevision ?? 0) + (run != null ? modView.TransientRevision : 0);
        string effectiveModSetHash = run != null
            ? modView.EffectiveModSetHash
            : modHost.ModSetHash;
        string resolvedModHash = !string.IsNullOrEmpty(effectiveModSetHash) ? effectiveModSetHash : modHost.ModSetHash;

        // Wave 4A #8：为 /api/mods/active-bindings 生成基于 RunId + VisualBindingsRevision + EffectiveModSetHash 的稳定 ETag，
        // 命中 If-None-Match 时直接 304 Not Modified 早退，避免高频轮询重复构建绑定表与目录。
        string etag = ComputeActiveBindingsEtag(run?.RunId, revision, resolvedModHash);
        ctx.Response.Headers["X-Visual-Bindings-Rev"] = revision.ToString();
        ctx.Response.Headers["X-Mod-Set-Hash"] = resolvedModHash;
        ctx.Response.Headers[HeaderNames.ETag] = etag;
        ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

        if (IsNotModified(ctx.Request, etag))
            return Results.StatusCode(StatusCodes.Status304NotModified);

        var bindings = modHost.CollectActiveVisualBindings(run);
        int maxEnchantmentSlots = run != null
            ? BazaarCore.Models.HextechAugmentCatalog.ComputeMaxEnchantmentSlots(run.CustomRules, run.ActiveHextechIds)
            : 1;
        var extraEnchantments = BuildMultiEnchantmentSideband(run, maxEnchantmentSlots);
        return Results.Json(new
        {
            ok = true,
            runId = run?.RunId,
            revision,
            modSetHash = resolvedModHash,
            bindingCount = bindings.Count,
            bindings,
            templateCatalog = modHost.GetVisualCatalogForRun(run),
            maxEnchantmentSlots,
            extraEnchantments,
        }, JsonOpts);
    }

    public static string ComputeActiveBindingsEtag(string? runId, int revision, string? modSetHash)
    {
        string safeRun = string.IsNullOrWhiteSpace(runId) ? "global" : runId.Trim();
        string safeHash = string.IsNullOrWhiteSpace(modSetHash) ? "none" : modSetHash.Trim();
        string raw = $"{safeRun}:{revision}:{safeHash}";
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw)))[..24].ToLowerInvariant();
        return $"\"ab-{revision}-{digest}\"";
    }

    public static bool MatchesIfNoneMatchHeader(string? ifNoneMatchHeader, string etag)
    {
        if (string.IsNullOrWhiteSpace(ifNoneMatchHeader)) return false;
        foreach (string part in ifNoneMatchHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*") return true;
            if (string.Equals(part, etag, StringComparison.Ordinal)) return true;
            string unweak = part.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? part[2..].Trim() : part;
            string targetUnweak = etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? etag[2..].Trim() : etag;
            if (string.Equals(unweak, targetUnweak, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static SessionRegistry.Handle? TryFindHandleByAccountId(
        string normalizedAccountId,
        string rawAccountId,
        SessionStore sessions)
    {
        var mem = sessions.GetByAccount(normalizedAccountId);
        if (mem == null && !string.Equals(normalizedAccountId, rawAccountId, StringComparison.OrdinalIgnoreCase))
            mem = sessions.GetByAccount(rawAccountId.Trim());
        if (mem == null && Guid.TryParse(rawAccountId, out var parsedGuid))
            mem = sessions.GetByAccount(parsedGuid.ToString("N")) ?? sessions.GetByAccount(parsedGuid.ToString("D"));
        return mem != null ? SessionRegistry.Get(mem.Sid) : null;
    }

    private static bool IsNotModified(HttpRequest request, string etag)
    {
        if (!request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var values))
            return false;
        foreach (string? raw in values)
        {
            if (MatchesIfNoneMatchHeader(raw, etag))
                return true;
        }
        return false;
    }

    private sealed record MultiEnchantmentSidebandDto(
        List<string> All,
        List<string> AllZh,
        string TitlePrefixRich,
        List<string> ExtraLinesZh);

    private static readonly Dictionary<string, (string Zh, string Color)> EnchantmentDisplayMeta = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Fiery"] = ("炽热", "#FF7A45"),
        ["Toxic"] = ("剧毒", "#8CE86B"),
        ["Shielded"] = ("护盾", "#F5D061"),
        ["Restorative"] = ("恢复", "#6FE8B0"),
        ["Heavy"] = ("沉重", "#B39DDB"),
        ["Icy"] = ("冰霜", "#66D9FF"),
        ["Turbo"] = ("疾速", "#6CE5E8"),
        ["Deadly"] = ("致命", "#FF5C77"),
        ["Radiant"] = ("圣光", "#FFF1A8"),
        ["Obsidian"] = ("黑曜石", "#C792EA"),
        ["Golden"] = ("黄金", "#FFD54F"),
        ["Shiny"] = ("闪耀", "#80DEEA"),
        ["Tiny"] = ("迷你", "#B0BEC5"),
    };

    private static (string Zh, string Color) ResolveEnchantmentDisplay(string enchName)
        => EnchantmentDisplayMeta.TryGetValue(enchName, out var meta) ? meta : (enchName, "#E0E6F0");

    private static string BuildEnchantmentEffectSummaryZh(BazaarCore.Runtime.CardInstance core, string enchName)
    {
        if (core.Template.Enchantments != null && core.Template.Enchantments.TryGetValue(enchName, out var enchData))
        {
            var locTips = enchData.Localization?.Tooltips;
            if (locTips is { Count: > 0 })
            {
                var parts = new List<string>(locTips.Count);
                for (int i = 0; i < locTips.Count; i++)
                {
                    string? raw = locTips[i]?.Content?.Text;
                    if (!string.IsNullOrWhiteSpace(raw))
                        parts.Add(raw.Trim());
                }
                if (parts.Count > 0)
                    return string.Join(" ", parts);
            }
            if (enchData.Attributes.Count > 0)
            {
                var attrParts = new List<string>(enchData.Attributes.Count);
                foreach (var (k, v) in enchData.Attributes)
                {
                    if (Math.Abs(v) < 1e-9) continue;
                    attrParts.Add($"{k} {(v > 0 ? "+" : "")}{v:0.##}");
                }
                if (attrParts.Count > 0)
                    return string.Join("，", attrParts);
            }
        }
        return "额外附魔效果已生效";
    }

    private static Dictionary<string, MultiEnchantmentSidebandDto> BuildMultiEnchantmentSideband(
        RunState? run,
        int maxEnchantmentSlots)
    {
        var result = new Dictionary<string, MultiEnchantmentSidebandDto>(StringComparer.Ordinal);
        if (run == null) return result;
        if (maxEnchantmentSlots <= 1 && !run.Cards.Values.Any(c => c.CoreCard != null && c.CoreCard.ExtraEnchantments.Count > 0))
            return result;

        foreach (var entry in run.Cards.Values)
        {
            var core = entry.CoreCard;
            if (core == null || entry.Type != BazaarGameShared.Domain.Core.Types.ECardType.Item) continue;
            var allEnchs = core.GetAllEnchantments()
                .Where(e => !string.IsNullOrWhiteSpace(e) && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (allEnchs.Count == 0) continue;
            // 仅在多附魔（>=2）或本局已突破附魔上限（maxEnchantmentSlots > 1 且玩家持有该卡）时下发槽位提示
            bool isPlayerOwned = entry.Owner == BazaarGameShared.Domain.Core.Types.ECombatantId.Player;
            if (allEnchs.Count < 2 && !(maxEnchantmentSlots > 1 && isPlayerOwned))
                continue;

            var allZh = new List<string>(allEnchs.Count);
            var prefixParts = new List<string>(allEnchs.Count);
            for (int i = 0; i < allEnchs.Count; i++)
            {
                var (zh, color) = ResolveEnchantmentDisplay(allEnchs[i]);
                allZh.Add(zh);
                prefixParts.Add($"<color={color}>{zh}</color>");
            }

            string titlePrefixRich = allEnchs.Count >= 2
                ? string.Join(" · ", prefixParts)
                : string.Empty;

            var extraLines = new List<string>(allEnchs.Count);
            for (int i = 1; i < allEnchs.Count; i++)
            {
                var (zh, color) = ResolveEnchantmentDisplay(allEnchs[i]);
                string desc = BuildEnchantmentEffectSummaryZh(core, allEnchs[i]);
                extraLines.Add($"<color={color}>【额外附魔·{zh}】</color>{desc}");
            }

            if (isPlayerOwned && maxEnchantmentSlots > 1)
            {
                if (allEnchs.Count < maxEnchantmentSlots)
                {
                    extraLines.Add($"<color=#B8C4D4>附魔槽 {allEnchs.Count}/{maxEnchantmentSlots}（可再追加 {maxEnchantmentSlots - allEnchs.Count} 层附魔）</color>");
                }
                else
                {
                    string oldestZh = allZh[^1];
                    extraLines.Add($"<color=#F5C97B>附魔槽 {allEnchs.Count}/{maxEnchantmentSlots}（已满，再附魔将替换最旧「{oldestZh}」）</color>");
                }
            }

            if (!string.IsNullOrEmpty(titlePrefixRich) || extraLines.Count > 0)
            {
                result[entry.InstanceId] = new MultiEnchantmentSidebandDto(allEnchs, allZh, titlePrefixRich, extraLines);
            }
        }
        return result;
    }
}
