using BazaarCore.Models;
using BazaarCore.Mods;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Storage;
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

    private sealed class UpdateHistoricalSelectionBody
    {
        public Dictionary<string, string>? Overrides { get; set; }
        public string? PresetId { get; set; }
        public string? ApplyPresetVersion { get; set; }
        public uint HeroMask { get; set; }
        public bool ClearAll { get; set; }
        public bool ApplyImmediately { get; set; }
    }

    private static readonly JsonSerializerOptions HistoryBodyReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static string? AttachGameDataEtagHeader(HttpContext ctx)
    {
        var overlayBuilder = ctx.RequestServices.GetService<DynamicGameDataOverlayBuilder>();
        string etag = overlayBuilder?.CurrentEtag ?? string.Empty;
        if (!string.IsNullOrEmpty(etag))
            ctx.Response.Headers["X-GameData-ETag"] = etag;
        return string.IsNullOrEmpty(etag) ? null : etag;
    }

    public static void Map(WebApplication app)
    {
        // 1. 全量 Mod 清单与视觉绑定总表（支持 ETag 协商缓存，统一附 X-GameData-ETag 供双端提前热刷 GameData.db.zip）
        app.MapGet("/api/mods/manifest", (HttpContext ctx, ServerModHost modHost) =>
        {
            string? gameDataEtag = AttachGameDataEtagHeader(ctx);
            var clientManifest = modHost.Registry.BuildClientManifestDto();
            string etag = $"\"{clientManifest.ManifestHash}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

            var statuses = modHost.GetAllModStatuses();
            var customCards = new List<object>();
            var customEvents = new List<object>();
            var heroPortraits = new List<object>();
            foreach (var pkg in modHost.Registry.LoadedPackages)
            {
                foreach (var c in pkg.Cards)
                {
                    string standaloneId = StandaloneCardIdentity.ResolveWireGuidString(c.CustomId);
                    customCards.Add(new
                    {
                        modId = pkg.Manifest.Id,
                        customId = c.CustomId,
                        standaloneTemplateId = standaloneId,
                        baseVisualTemplateId = standaloneId,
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
                    string standaloneId = StandaloneCardIdentity.ResolveWireGuidString(e.EventId);
                    customEvents.Add(new
                    {
                        modId = pkg.Manifest.Id,
                        customId = e.EventId,
                        standaloneTemplateId = standaloneId,
                        baseVisualTemplateId = standaloneId,
                        titleZh = e.TitleZh,
                        descZh = e.DescZh,
                        heroes = e.Heroes,
                    });
                }
                foreach (var hp in pkg.HeroPortraits)
                {
                    if (string.IsNullOrWhiteSpace(hp.Hero)) continue;
                    string bKey = $"hero_portrait:{hp.Hero.Trim()}";
                    pkg.VisualBindingsByCustomId.TryGetValue(bKey, out var vb);
                    heroPortraits.Add(new
                    {
                        modId = pkg.Manifest.Id,
                        hero = hp.Hero.Trim(),
                        bindingKey = bKey,
                        customArtFile = hp.CustomArtFile,
                        scale = hp.Scale,
                        offsetX = hp.OffsetX,
                        offsetY = hp.OffsetY,
                        hideAnimatedSpine = hp.HideAnimatedSpine,
                        targetSkinId = hp.TargetSkinId,
                        sha256 = vb?.CustomArtSha256,
                        url = !string.IsNullOrWhiteSpace(vb?.CustomArtSha256) ? $"/api/mods/assets/{vb.CustomArtSha256}" : null,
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
                gameDataEtag,
                localizationHash = clientManifest.LocalizationHash,
                visualCatalogHash = clientManifest.VisualCatalogHash,
                forcesGhostPoolIsolation = modHost.ForcesGhostPoolIsolation,
                mods = statuses,
                visualBindings = modHost.VisualBindingsByCustomId,
                customCards,
                customEvents,
                heroPortraits,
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
        app.MapGet("/api/mods/bundle/{modId}", (HttpContext ctx, string modId, ServerModHost modHost) =>
        {
            string? gameDataEtag = AttachGameDataEtagHeader(ctx);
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
                gameDataEtag,
                isVisualOnly = pkg.IsVisualOnly,
                manifest = pkg.Manifest,
                heroPortraits = pkg.HeroPortraits,
                localization = pkg.LocalizationOverlay,
                visualBindings = pkg.VisualBindingsByCustomId,
                cards = pkg.Cards.Select(c =>
                {
                    string standaloneId = StandaloneCardIdentity.ResolveWireGuidString(c.CustomId);
                    return new
                    {
                        c.CustomId,
                        standaloneTemplateId = standaloneId,
                        baseVisualTemplateId = standaloneId,
                        c.Type,
                        c.Size,
                        c.StartingTier,
                        c.Heroes,
                        c.Tags,
                        c.TitleZh,
                        c.DescZh,
                        c.CustomArtFile,
                    };
                }).ToList(),
                events = pkg.Events.Select(e =>
                {
                    string standaloneId = StandaloneCardIdentity.ResolveWireGuidString(e.EventId);
                    return new
                    {
                        customId = e.EventId,
                        standaloneTemplateId = standaloneId,
                        baseVisualTemplateId = standaloneId,
                        e.TitleZh,
                        e.DescZh,
                        e.Heroes,
                    };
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
        app.MapGet("/api/mods/active-bindings", async (
            HttpContext ctx,
            AccountStore accounts,
            SessionStore sessions,
            ServerModHost modHost) =>
        {
            var lobbies = ctx.RequestServices.GetService<LobbyStore>();
            string? watchCodeQuery = ctx.Request.Query["watchCode"].FirstOrDefault();
            string? runIdQuery = ctx.Request.Query["runId"].FirstOrDefault();
            string? accountIdQuery = ctx.Request.Query["accountId"].FirstOrDefault();
            return await BuildActiveBindingsResponseAsync(ctx, watchCodeQuery, runIdQuery, accountIdQuery, accounts, sessions, lobbies, modHost);
        });

        app.MapGet("/api/runs/{runId}/visual-bindings", async (
            HttpContext ctx,
            string runId,
            AccountStore accounts,
            SessionStore sessions,
            ServerModHost modHost) =>
        {
            var lobbies = ctx.RequestServices.GetService<LobbyStore>();
            return await BuildActiveBindingsResponseAsync(ctx, null, runId, null, accounts, sessions, lobbies, modHost);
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
            string? gameDataEtag = AttachGameDataEtagHeader(ctx);
            return Results.Json(new
            {
                ok = report.Succeeded,
                messageZh = report.Succeeded
                    ? $"已热重载 {report.LoadedModIdsInOrder.Count} 个 Mod（自定义卡 {report.TotalCustomCards} 张，资产 {report.TotalAssets} 个）"
                    : $"热重载完成但存在校验告警（已加载 {report.LoadedModIdsInOrder.Count} 个，拒绝 {report.RejectedModIds.Count} 个）",
                modSetHash = report.ModSetHash,
                gameDataEtag,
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

            string? gameDataEtag = AttachGameDataEtagHeader(ctx);
            return Results.Json(new
            {
                ok = true,
                modId,
                enabled,
                messageZh = enabled ? $"已启用 Mod「{modId}」并完成热重载" : $"已禁用 Mod「{modId}」并完成热重载",
                modSetHash = report.ModSetHash,
                gameDataEtag,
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

        // 8. 1.0.0+ 历史版本卡库索引、单卡详情与双端统一选卡配置接口（PC 与 Android 共用，天然命中 /api/mods/ 鉴权白名单；
        //    统一通过 ctx.RequestServices.GetService<T>() 按需解析服务，避免未注册 PlayerRuleStore/AccountStore 的精简测试宿主在路由构建期触发 Minimal API DI 推断 500）
        app.MapGet("/api/mods/history/index", (HttpContext ctx) =>
        {
            var modHost = ctx.RequestServices.GetService<ServerModHost>();
            var catalog = modHost?.HistoricalCatalog ?? HistoricalCardCatalog.Empty;
            string packSha = catalog.IsLoaded && !string.IsNullOrWhiteSpace(catalog.PackSha256)
                ? catalog.PackSha256.Trim()
                : "empty";
            string etag = $"\"hist-idx-{packSha}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

            if (!catalog.IsLoaded)
            {
                return Results.Json(new
                {
                    etag,
                    packSha256 = string.Empty,
                    cardCount = 0,
                    playableStateCount = 0,
                    presets = Array.Empty<object>(),
                }, JsonOpts);
            }

            var dto = catalog.BuildIndexDto();
            var node = JsonSerializer.SerializeToNode(dto, JsonOpts) as JsonObject ?? new JsonObject();
            node["etag"] ??= etag;
            node["packSha256"] ??= catalog.PackSha256;
            node["cardCount"] ??= catalog.CardCount;
            node["playableStateCount"] ??= catalog.PlayableStateCount;
            node["presets"] ??= new JsonArray();
            return Results.Content(node.ToJsonString(JsonOpts), "application/json; charset=utf-8", Encoding.UTF8);
        });

        // 历史版本图鉴二进制数据包（historical_cards.pack）流式下载，支持 Range 断点续传与 ETag / If-None-Match -> 304
        app.MapGet("/api/mods/history/pack", (HttpContext ctx) =>
        {
            var modHost = ctx.RequestServices.GetService<ServerModHost>();
            var catalog = modHost?.HistoricalCatalog ?? HistoricalCardCatalog.Empty;
            string packPath = catalog.ResolvedPackPath ?? string.Empty;
            if (!catalog.IsLoaded || string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "历史版本数据包尚未就绪",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            string packSha = !string.IsNullOrWhiteSpace(catalog.PackSha256)
                ? catalog.PackSha256.Trim()
                : "pack";
            string etag = $"\"hist-pack-{packSha}\"";
            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            if (!string.IsNullOrWhiteSpace(catalog.PackSha256))
                ctx.Response.Headers["X-Historical-Pack-Sha256"] = catalog.PackSha256.Trim();

            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            return Results.File(
                Path.GetFullPath(packPath),
                "application/octet-stream",
                enableRangeProcessing: true);
        });

        app.MapGet("/api/mods/history/card/{templateId}", (HttpContext ctx, string templateId) =>
        {
            var modHost = ctx.RequestServices.GetService<ServerModHost>();
            var catalog = modHost?.HistoricalCatalog ?? HistoricalCardCatalog.Empty;
            if (!catalog.IsLoaded || string.IsNullOrWhiteSpace(templateId))
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "未找到该卡牌的历史版本记录",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            string cleanTid = templateId.Trim();
            string etag = $"\"hist-card-{catalog.PackSha256}-{cleanTid.ToLowerInvariant()}\"";
            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            var detail = catalog.BuildCardDetailDto(cleanTid);
            if (detail == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = $"未找到卡牌 {cleanTid} 的历史版本记录",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }

            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";
            return Results.Json(detail, JsonOpts);
        });

        app.MapGet("/api/mods/history/selection", (HttpContext ctx) =>
        {
            var accounts = ctx.RequestServices.GetService<AccountStore>();
            var ruleStore = ctx.RequestServices.GetService<PlayerRuleStore>();
            var sessions = ctx.RequestServices.GetService<SessionStore>();
            if (accounts == null || ruleStore == null || sessions == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "当前服务实例未启用历史配置同步服务",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (!TryResolveHistoryAccountId(ctx, accounts, out string accountId, out var authErr))
                return authErr!;

            var rules = ruleStore.Get(accountId);
            var overrides = rules.HistoricalCardOverrides != null
                ? new Dictionary<string, string>(rules.HistoricalCardOverrides, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var activeRun = TryFindActiveNonTerminalRun(accountId, sessions);
            Dictionary<string, string> lockedOverrides;
            bool isSandboxRun = false;
            if (activeRun != null)
            {
                lock (activeRun.SyncRoot)
                {
                    lockedOverrides = activeRun.CustomRules?.HistoricalCardOverrides != null
                        ? new Dictionary<string, string>(activeRun.CustomRules.HistoricalCardOverrides, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    isSandboxRun = activeRun.IsSandboxRun;
                }
            }
            else
            {
                lockedOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            return Results.Json(new
            {
                ok = true,
                overrides,
                presetId = rules.HistoricalPresetId,
                enabledCount = overrides.Count,
                activeRunLockedOverrides = lockedOverrides,
                isSandboxRun,
            }, JsonOpts);
        });

        app.MapPut("/api/mods/history/selection", async (HttpContext ctx) =>
        {
            var accounts = ctx.RequestServices.GetService<AccountStore>();
            var ruleStore = ctx.RequestServices.GetService<PlayerRuleStore>();
            var sessions = ctx.RequestServices.GetService<SessionStore>();
            var modHost = ctx.RequestServices.GetService<ServerModHost>();
            if (accounts == null || ruleStore == null || sessions == null || modHost == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "当前服务实例未启用历史配置同步服务",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var sandboxService = ctx.RequestServices.GetService<SandboxEngineService>();
            return await HandleUpdateHistoricalSelectionAsync(
                ctx, accounts, ruleStore, sessions, modHost, sandboxService, forceSandboxOnly: false);
        });

        // 沙盒实验室历史版本热切快捷端点（与 PUT /api/mods/history/selection applyImmediately=true 共享唯一实现）
        app.MapPost("/api/sandbox/history-overrides", async (HttpContext ctx) =>
        {
            var accounts = ctx.RequestServices.GetService<AccountStore>();
            var ruleStore = ctx.RequestServices.GetService<PlayerRuleStore>();
            var sessions = ctx.RequestServices.GetService<SessionStore>();
            var modHost = ctx.RequestServices.GetService<ServerModHost>();
            if (accounts == null || ruleStore == null || sessions == null || modHost == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "当前服务实例未启用沙盒历史热切服务",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var sandboxService = ctx.RequestServices.GetService<SandboxEngineService>();
            return await HandleUpdateHistoricalSelectionAsync(
                ctx, accounts, ruleStore, sessions, modHost, sandboxService, forceSandboxOnly: true);
        });
    }

    private static bool TryResolveHistoryAccountId(
        HttpContext ctx,
        AccountStore accounts,
        out string accountId,
        out IResult? errorResult)
    {
        if (CustomRuleEndpoints.TryResolveAuthenticatedAccountId(ctx, accounts, out accountId, out errorResult))
            return true;

        // 本机单机/伴侣模式无任何鉴权头时的回环安全兜底（带无效 Token 或严格鉴权模式下仍严格 401）
        bool hasAuthHeader = !string.IsNullOrWhiteSpace(ctx.Request.Headers["Authorization"].FirstOrDefault());
        if (!hasAuthHeader
            && !AccountAuthResolver.IsStrictAuthEnabled()
            && ctx.Connection.RemoteIpAddress != null
            && System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        {
            var latestHandle = SessionRegistry.TryGetSingleOrLatest();
            if (!string.IsNullOrWhiteSpace(latestHandle?.Run?.AccountId))
            {
                string rawAid = latestHandle!.Run.AccountId.Trim();
                var byId = accounts.FindByAccountId(rawAid);
                accountId = byId != null
                    ? byId.AccountId.ToString("D")
                    : (Guid.TryParse(rawAid, out var parsed) ? parsed.ToString("D") : rawAid);
                errorResult = null;
                return true;
            }
        }

        return false;
    }

    private static RunState? TryFindActiveNonTerminalRun(string accountId, SessionStore sessions)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return null;
        string normAid = LobbyStore.NormalizeAccountKey(accountId);
        var handle = TryFindHandleByAccountId(normAid, accountId, sessions);
        if (handle?.Run == null || Persistence.IsTerminalState(handle.Run.State))
            return null;
        return handle.Run;
    }

    private static async Task<IResult> HandleUpdateHistoricalSelectionAsync(
        HttpContext ctx,
        AccountStore accounts,
        PlayerRuleStore ruleStore,
        SessionStore sessions,
        ServerModHost modHost,
        SandboxEngineService? sandboxService,
        bool forceSandboxOnly)
    {
        if (!TryResolveHistoryAccountId(ctx, accounts, out string accountId, out var authErr))
            return authErr!;

        UpdateHistoricalSelectionBody? body;
        try
        {
            if (ctx.Request.ContentLength is > 0 || ctx.Request.Body.CanRead)
            {
                body = await JsonSerializer.DeserializeAsync<UpdateHistoricalSelectionBody>(
                    ctx.Request.Body, HistoryBodyReadOpts, ctx.RequestAborted);
            }
            else
            {
                body = new UpdateHistoricalSelectionBody();
            }
        }
        catch
        {
            return Results.Json(new
            {
                ok = false,
                error = "请求体 JSON 格式无效",
            }, JsonOpts, statusCode: StatusCodes.Status400BadRequest);
        }
        body ??= new UpdateHistoricalSelectionBody();
        if (forceSandboxOnly)
            body.ApplyImmediately = true;

        var activeRun = TryFindActiveNonTerminalRun(accountId, sessions);
        if (forceSandboxOnly && (activeRun == null || !activeRun.IsSandboxRun))
        {
            return Results.Json(new
            {
                ok = false,
                error = "仅沙盒对局支持局中立即切换历史版本",
            }, JsonOpts, statusCode: StatusCodes.Status400BadRequest);
        }

        var catalog = modHost.HistoricalCatalog;
        var currentRules = ruleStore.Get(accountId);
        Dictionary<string, string>? nextOverrides = currentRules.HistoricalCardOverrides != null
            ? new Dictionary<string, string>(currentRules.HistoricalCardOverrides, StringComparer.OrdinalIgnoreCase)
            : null;
        string? nextPresetId = currentRules.HistoricalPresetId;

        if (body.ClearAll)
        {
            nextOverrides = null;
            nextPresetId = null;
        }
        else if (!string.IsNullOrWhiteSpace(body.ApplyPresetVersion))
        {
            string reqPreset = body.ApplyPresetVersion.Trim();
            if (!catalog.IsLoaded)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = "历史卡库尚未就绪，暂无法套用历史版本预设",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            var resolved = catalog.ResolvePresetOverrides(reqPreset, body.HeroMask);
            if (resolved == null)
            {
                return Results.Json(new
                {
                    ok = false,
                    error = $"未找到历史版本预设：{reqPreset}",
                }, JsonOpts, statusCode: StatusCodes.Status404NotFound);
            }
            if (body.HeroMask == 0u)
            {
                nextOverrides = resolved.Count > 0
                    ? new Dictionary<string, string>(resolved, StringComparer.OrdinalIgnoreCase)
                    : null;
                nextPresetId = nextOverrides != null ? reqPreset : null;
            }
            else
            {
                // 按英雄筛选局部套用大版本预设：保留其他英雄已选，仅替换匹配 heroMask 的卡牌
                var merged = nextOverrides != null
                    ? new Dictionary<string, string>(nextOverrides, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var entries = catalog.GetEntries();
                var matchedMaskTids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < entries.Count; i++)
                {
                    if ((entries[i].HeroMask & body.HeroMask) != 0u && !string.IsNullOrWhiteSpace(entries[i].TemplateId))
                        matchedMaskTids.Add(entries[i].TemplateId);
                }
                foreach (string existingTid in merged.Keys.ToList())
                {
                    if (matchedMaskTids.Contains(existingTid))
                        merged.Remove(existingTid);
                }
                foreach (var kv in resolved)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        merged[kv.Key.Trim()] = kv.Value.Trim();
                }
                nextOverrides = merged.Count > 0 ? merged : null;
                nextPresetId = null;
            }
        }
        else if (body.Overrides != null)
        {
            var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in body.Overrides)
            {
                string tid = kv.Key?.Trim() ?? string.Empty;
                string stateKey = kv.Value?.Trim() ?? string.Empty;
                if (tid.Length == 0 || stateKey.Length == 0
                    || string.Equals(stateKey, "current", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (catalog.IsLoaded && !IsKnownPlayableHistoricalState(catalog, tid, stateKey))
                    continue;
                cleaned[tid] = stateKey;
            }
            nextOverrides = cleaned.Count > 0 ? cleaned : null;
            nextPresetId = nextOverrides != null && !string.IsNullOrWhiteSpace(body.PresetId)
                ? body.PresetId.Trim()
                : null;
        }

        currentRules.HistoricalCardOverrides = nextOverrides;
        currentRules.HistoricalPresetId = nextPresetId;
        var saved = ruleStore.Set(accountId, currentRules);
        var responseOverrides = saved.HistoricalCardOverrides != null
            ? new Dictionary<string, string>(saved.HistoricalCardOverrides, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int enabledCount = responseOverrides.Count;

        bool appliedToActiveRun = false;
        string message;
        if (body.ApplyImmediately && activeRun is { IsSandboxRun: true } && sandboxService != null)
        {
            string normalizedSandboxAccountId = LobbyStore.NormalizeAccountKey(accountId);
            var sbRes = await sandboxService.ApplyHistoricalOverridesAsync(
                normalizedSandboxAccountId, saved.HistoricalCardOverrides, saved.HistoricalPresetId, ctx.RequestAborted);
            appliedToActiveRun = sbRes.Ok;
            message = sbRes.Ok
                ? (enabledCount == 0 ? "已恢复当前版本并刷新沙盒对局" : $"已在沙盒对局中生效 {enabledCount} 张历史版本卡")
                : (sbRes.MessageZh ?? "沙盒即时刷新失败，配置已保存");
        }
        else if (activeRun != null && !activeRun.IsSandboxRun)
        {
            message = enabledCount == 0
                ? "已恢复当前版本，下一局生效"
                : $"已启用 {enabledCount} 张历史版本卡，下一局生效";
        }
        else
        {
            message = enabledCount == 0
                ? "已恢复当前版本"
                : $"已启用 {enabledCount} 张历史版本卡";
        }

        return Results.Json(new
        {
            ok = true,
            overrides = responseOverrides,
            presetId = saved.HistoricalPresetId,
            enabledCount,
            appliedToActiveRun,
            message,
        }, JsonOpts);
    }

    private static bool IsKnownPlayableHistoricalState(
        HistoricalCardCatalog catalog,
        string templateId,
        string stateKey)
    {
        if (catalog.TryBuildPatch(templateId, stateKey, out _))
            return true;
        if (!catalog.TryGetCardDetail(templateId, out var detail) || detail == null)
            return false;
        for (int i = 0; i < detail.Revisions.Count; i++)
        {
            var rev = detail.Revisions[i];
            if (rev == null || rev.IsCurrent || !rev.IsPlayable)
                continue;
            if (string.Equals(rev.StateKey, stateKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static Session? ResolveSessionForHandle(SessionRegistry.Handle? handle, SessionStore? sessions)
    {
        if (handle == null || sessions == null) return null;
        if (!string.IsNullOrWhiteSpace(handle.Sid))
        {
            var bySid = sessions.Get(handle.Sid);
            if (bySid != null) return bySid;
        }
        string? targetRunId = handle.Run?.RunId;
        if (!string.IsNullOrWhiteSpace(targetRunId))
        {
            foreach (var s in sessions.All)
            {
                if (string.Equals(s.RunId, targetRunId, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }
        return null;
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
        => BuildActiveBindingsResponseAsync(ctx, watchCode, runId, accountId, accounts, sessions, lobbies, modHost)
            .GetAwaiter()
            .GetResult();

    private static async Task<IResult> BuildActiveBindingsResponseAsync(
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

        // BUG-4TA5 & B294 并发根治：严格遵循全服 Session.Gate + RunState.SyncRoot 双层并发纪律；
        // 当重战斗/重命令占用 Session.Gate 时，先短等 250ms，若仍繁忙且本会话已有最新只读快照则直接无阻塞返回缓存（支持 304 ETag），
        // 彻底消除战斗期间轮询 /api/mods/active-bindings 连续 3001ms 超时与 503 风暴。
        var session = ResolveSessionForHandle(handle, sessions);
        string? snapshotCacheKey = session?.Sid ?? handle?.Run?.RunId;
        bool enteredGate = false;
        if (session != null)
        {
            bool hasCachedSnapshot = !string.IsNullOrEmpty(snapshotCacheKey) && ActiveBindingsSnapshotCache.ContainsKey(snapshotCacheKey);
            TimeSpan gateTimeout = hasCachedSnapshot ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(5);
            try
            {
                enteredGate = await session.Gate.WaitAsync(gateTimeout, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return Results.Empty;
            }
            catch (ObjectDisposedException)
            {
                enteredGate = false;
            }
            if (!enteredGate && !ctx.RequestAborted.IsCancellationRequested)
            {
                if (TryServeCachedActiveBindings(ctx, snapshotCacheKey, out var cachedRes))
                    return cachedRes!;
                ctx.Response.Headers["Retry-After"] = "1";
                return Results.Json(new
                {
                    ok = false,
                    code = "SESSION_BUSY",
                    error = "当前对局正在处理中，请稍后重试",
                }, JsonOpts, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }

        string? runIdSnapshot = null;
        int revision;
        string resolvedModHash;
        string? gameDataEtag;
        Dictionary<string, CustomCardVisualBinding> bindings;
        IReadOnlyDictionary<string, CustomCardVisualBinding> templateCatalog;
        int maxEnchantmentSlots = 1;
        Dictionary<string, MultiEnchantmentSidebandDto> extraEnchantments;
        List<string> activeStageEffects;
        string? stageBannerZh = null;
        List<string> blindBoxInstanceIds;
        var blindBoxHints = new Dictionary<string, object>(StringComparer.Ordinal);
        bool handLockedUntilPvp = false;
        string? handLockedBannerZh = null;
        int openingLagBurstMs = 0;

        string etagSnapshot = string.Empty;
        try
        {
            var run = handle?.Run;
            int baseVisualRevision = 0;
            RunContentSelection contentSelection = RunContentSelection.Empty;
            if (run != null)
            {
                lock (run.SyncRoot)
                {
                    runIdSnapshot = run.RunId;
                    baseVisualRevision = run.VisualBindingsRevision;
                    var rawSelection = RunContentSelection.FromRules(run.CustomRules);
                    contentSelection = rawSelection.SelectedModIds is { Count: > 0 }
                        ? rawSelection with { SelectedModIds = rawSelection.SelectedModIds.ToArray() }
                        : rawSelection;
                }
            }

            // 在 run.SyncRoot 锁外解析 Mod 隔离视图与视觉目录（只占用 ServerModHost._gate，零嵌套防死锁）
            var modView = run != null ? modHost.ResolveReadOnlyModView(contentSelection) : default;
            revision = baseVisualRevision + (run != null ? modView.TransientRevision : 0);
            string effectiveModSetHash = run != null
                ? modView.EffectiveModSetHash
                : modHost.ModSetHash;
            resolvedModHash = !string.IsNullOrEmpty(effectiveModSetHash) ? effectiveModSetHash : modHost.ModSetHash;

            // Wave 4A #8：为 /api/mods/active-bindings 生成基于 RunId + VisualBindingsRevision + EffectiveModSetHash 的稳定 ETag，
            // 命中 If-None-Match 时直接 304 Not Modified 早退，避免高频轮询重复构建绑定表与目录。
            gameDataEtag = AttachGameDataEtagHeader(ctx);
            string etag = ComputeActiveBindingsEtag(runIdSnapshot, revision, resolvedModHash);
            etagSnapshot = etag;
            ctx.Response.Headers["X-Visual-Bindings-Rev"] = revision.ToString();
            ctx.Response.Headers["X-Mod-Set-Hash"] = resolvedModHash;
            ctx.Response.Headers[HeaderNames.ETag] = etag;
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";

            if (IsNotModified(ctx.Request, etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);

            var effRegistry = run != null ? modHost.ResolveEffectiveRegistryForMods(contentSelection) : null;
            templateCatalog = modHost.GetVisualCatalogForSelection(contentSelection);

            if (run != null)
            {
                lock (run.SyncRoot)
                {
                    bindings = modHost.CollectActiveVisualBindingsLocked(run, effRegistry!);
                    maxEnchantmentSlots = BazaarCore.Models.HextechAugmentCatalog.ComputeMaxEnchantmentSlots(run.CustomRules, run.ActiveHextechIds);
                    extraEnchantments = BuildMultiEnchantmentSideband(run, maxEnchantmentSlots, modHost.ActiveLocalization);
                    // V4 领域舞台表现层 + 盲盒商店提示 + 手牌焊死 + 开局卡顿齐爆侧信道字段（与 PC/Android 100% 字节对齐）
                    activeStageEffects = run.ActiveStageEffects.Count > 0
                        ? new List<string>(run.ActiveStageEffects)
                        : new List<string>();
                    stageBannerZh = !string.IsNullOrWhiteSpace(run.ActiveStageBannerZh)
                        ? run.ActiveStageBannerZh
                        : (run.IsGoldenNostalgiaDay ? run.DailyVersionChaosSummaryZh : null);
                    blindBoxInstanceIds = run.BlindBoxInstanceIds.Count > 0
                        ? run.BlindBoxInstanceIds.ToList()
                        : new List<string>();
                    if (blindBoxInstanceIds.Count > 0)
                    {
                        foreach (string bbId in blindBoxInstanceIds)
                        {
                            if (!run.Cards.TryGetValue(bbId, out var bbEntry)) continue;
                            int buyPrice = bbEntry.Attributes.GetValueOrDefault(BazaarGameShared.Domain.Core.Types.ECardAttributeType.BuyPrice, 0);
                            blindBoxHints[bbId] = new
                            {
                                size = bbEntry.Size.ToString(),
                                tier = bbEntry.Tier.ToString(),
                                buyPrice,
                            };
                        }
                    }
                    handLockedUntilPvp = run.IsHandLockedNow;
                    handLockedBannerZh = handLockedUntilPvp
                        ? (string.IsNullOrWhiteSpace(run.HandLockedBannerZh) ? "手牌已焊死 · 完成今日对决后解锁" : run.HandLockedBannerZh)
                        : null;
                    openingLagBurstMs = Math.Clamp(run.OpeningLagBurstMs, 0, 10000);
                }
            }
            else
            {
                bindings = new Dictionary<string, CustomCardVisualBinding>(StringComparer.Ordinal);
                extraEnchantments = new Dictionary<string, MultiEnchantmentSidebandDto>(StringComparer.Ordinal);
                activeStageEffects = new List<string>();
                blindBoxInstanceIds = new List<string>();
            }
        }
        finally
        {
            if (enteredGate)
            {
                try { session!.Gate.Release(); } catch (ObjectDisposedException) { }
            }
        }

        var heroPortraitBindings = new Dictionary<string, CustomCardVisualBinding>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in templateCatalog)
        {
            if (kv.Key.StartsWith("hero_portrait:", StringComparison.OrdinalIgnoreCase))
            {
                string heroKey = !string.IsNullOrWhiteSpace(kv.Value.HeroPortraitHero)
                    ? kv.Value.HeroPortraitHero!
                    : kv.Key["hero_portrait:".Length..];
                heroPortraitBindings[heroKey] = kv.Value;
            }
        }

        string payloadJson = JsonSerializer.Serialize(new
        {
            ok = true,
            runId = runIdSnapshot,
            revision,
            modSetHash = resolvedModHash,
            gameDataEtag,
            bindingCount = bindings.Count,
            bindings,
            templateCatalog,
            heroPortraits = heroPortraitBindings,
            maxEnchantmentSlots,
            extraEnchantments,
            activeStageEffects,
            stageBannerZh,
            blindBoxInstanceIds,
            blindBoxHints,
            handLockedUntilPvp,
            handLockedBannerZh,
            openingLagBurstMs,
        }, JsonOpts);

        if (!string.IsNullOrEmpty(snapshotCacheKey) && !string.IsNullOrEmpty(etagSnapshot))
        {
            CacheActiveBindingsSnapshot(snapshotCacheKey, new CachedActiveBindingsEntry(etagSnapshot, payloadJson, revision, resolvedModHash));
        }

        return Results.Content(payloadJson, "application/json; charset=utf-8");
    }

    private sealed record CachedActiveBindingsEntry(string Etag, string Json, int Revision, string ModSetHash);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedActiveBindingsEntry> ActiveBindingsSnapshotCache = new(StringComparer.Ordinal);

    private static void CacheActiveBindingsSnapshot(string cacheKey, CachedActiveBindingsEntry entry)
    {
        if (string.IsNullOrEmpty(cacheKey)) return;
        if (ActiveBindingsSnapshotCache.Count > 128 && !ActiveBindingsSnapshotCache.ContainsKey(cacheKey))
            ActiveBindingsSnapshotCache.Clear();
        ActiveBindingsSnapshotCache[cacheKey] = entry;
    }

    private static bool TryServeCachedActiveBindings(HttpContext ctx, string? cacheKey, out IResult? result)
    {
        result = null;
        if (string.IsNullOrEmpty(cacheKey) || !ActiveBindingsSnapshotCache.TryGetValue(cacheKey, out var cached))
            return false;
        AttachGameDataEtagHeader(ctx);
        ctx.Response.Headers["X-Visual-Bindings-Rev"] = cached.Revision.ToString();
        ctx.Response.Headers["X-Mod-Set-Hash"] = cached.ModSetHash;
        ctx.Response.Headers[HeaderNames.ETag] = cached.Etag;
        ctx.Response.Headers[HeaderNames.CacheControl] = "no-cache";
        ctx.Response.Headers["X-Bazaar-Snapshot"] = "cached";
        if (IsNotModified(ctx.Request, cached.Etag))
        {
            result = Results.StatusCode(StatusCodes.Status304NotModified);
            return true;
        }
        result = Results.Content(cached.Json, "application/json; charset=utf-8");
        return true;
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
        List<string> ExtraLinesZh,
        string CompactBadgeText,
        bool IsCompactLayout);

    private static readonly Dictionary<string, (string Zh, string ShortChar, string Color, int SortRank)> EnchantmentDisplayMeta = new(StringComparer.OrdinalIgnoreCase)
    {
        // 固定优先级：核心机制 -> 控制/加速 -> 输出/续航 -> 经济/其他
        ["Shiny"] = ("闪耀", "闪", "#80DEEA", 10),
        ["Radiant"] = ("辉耀", "辉", "#FFF1A8", 11),
        ["Icy"] = ("冰霜", "冰", "#66D9FF", 20),
        ["Heavy"] = ("沉重", "沉", "#B39DDB", 21),
        ["Turbo"] = ("疾速", "疾", "#6CE5E8", 22),
        ["Obsidian"] = ("黑曜石", "黑", "#C792EA", 30),
        ["Fiery"] = ("炽热", "炽", "#FF7A45", 31),
        ["Toxic"] = ("剧毒", "毒", "#8CE86B", 32),
        ["Shielded"] = ("护盾", "盾", "#F5D061", 33),
        ["Restorative"] = ("恢复", "复", "#6FE8B0", 34),
        ["Mossy"] = ("长青", "青", "#7FD87F", 35),
        ["Deadly"] = ("致命", "致", "#FF5C77", 36),
        ["Golden"] = ("黄金", "金", "#FFD54F", 40),
        ["Tiny"] = ("迷你", "微", "#B0BEC5", 90),
    };

    private static (string Zh, string ShortChar, string Color, int SortRank) ResolveEnchantmentDisplay(string enchName)
    {
        if (EnchantmentDisplayMeta.TryGetValue(enchName, out var meta))
            return meta;
        string shortChar = string.IsNullOrEmpty(enchName) ? "?" : enchName[..1];
        return (enchName, shortChar, "#E0E6F0", 80);
    }

    private static string BuildEnchantmentEffectSummaryZh(
        BazaarCore.Runtime.CardInstance core,
        string enchName,
        BazaarCore.Data.ILocalizationStore? localization)
    {
        // 统一走 TooltipFormatter 单附魔作用域渲染：优先输出官方中文译文并完整展开 {ability.e1}/{aura.e2}/{ability.e1.targets} 实时数值，
        // 彻底根治 PC 与 Android 双端卡面副槽附魔出现未翻译英文与裸占位符问题。
        var renderedLines = BazaarCore.Engine.TooltipFormatter.FormatEnchantmentTooltipsForInstance(core, enchName, localization);
        if (renderedLines.Count > 0)
            return string.Join(" ", renderedLines);

        if (core.Template.Enchantments != null && core.Template.Enchantments.TryGetValue(enchName, out var enchData))
        {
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
        int maxEnchantmentSlots,
        BazaarCore.Data.ILocalizationStore? localization = null)
    {
        var result = new Dictionary<string, MultiEnchantmentSidebandDto>(StringComparer.Ordinal);
        if (run == null) return result;
        if (maxEnchantmentSlots <= 1 && !run.Cards.Values.Any(c => c.CoreCard != null && c.CoreCard.ExtraEnchantments.Count > 0))
            return result;

        foreach (var entry in run.Cards.Values)
        {
            var core = entry.CoreCard;
            if (core == null || entry.Type != BazaarGameShared.Domain.Core.Types.ECardType.Item) continue;
            var rawEnchs = core.GetAllEnchantments()
                .Where(e => !string.IsNullOrWhiteSpace(e) && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (rawEnchs.Count == 0) continue;
            // 仅在多附魔（>=2）或本局已突破附魔上限（maxEnchantmentSlots > 1 且玩家持有该卡）时下发槽位提示
            bool isPlayerOwned = entry.Owner == BazaarGameShared.Domain.Core.Types.ECombatantId.Player;
            if (rawEnchs.Count < 2 && !(maxEnchantmentSlots > 1 && isPlayerOwned))
                continue;

            // Phase 2（Section 5.2）：按固定优先级排序（Shiny/Radiant -> Icy/Heavy/Turbo -> 输出/续航 -> Golden），保留原始最旧项用于有限槽位提示
            string oldestEnch = rawEnchs[^1];
            var allEnchs = rawEnchs
                .OrderBy(e => ResolveEnchantmentDisplay(e).SortRank)
                .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var allZh = new List<string>(allEnchs.Count);
            var prefixParts = new List<string>(allEnchs.Count);
            var badgeParts = new List<string>(Math.Min(4, allEnchs.Count));
            for (int i = 0; i < allEnchs.Count; i++)
            {
                var (zh, shortChar, color, _) = ResolveEnchantmentDisplay(allEnchs[i]);
                allZh.Add(zh);
                prefixParts.Add($"<color={color}>{zh}</color>");
                if (i < 4)
                    badgeParts.Add($"<color={color}>{shortChar}</color>");
            }

            string compactBadgeText = allEnchs.Count >= 2
                ? (allEnchs.Count <= 4
                    ? string.Join("·", badgeParts)
                    : $"{string.Join("·", badgeParts)}<color=#B8C4D4>+{allEnchs.Count - 4}</color>")
                : string.Empty;

            // 1~3 个附魔单行显示；4+ 个附魔自动缩字号 <size=82%> 并每 4 个自动换行 + 附加数量提示
            string titlePrefixRich;
            if (allEnchs.Count < 2)
            {
                titlePrefixRich = string.Empty;
            }
            else if (allEnchs.Count <= 3)
            {
                titlePrefixRich = string.Join(" · ", prefixParts);
            }
            else
            {
                var titleRows = new List<string>((allEnchs.Count + 3) / 4);
                for (int start = 0; start < prefixParts.Count; start += 4)
                {
                    int take = Math.Min(4, prefixParts.Count - start);
                    titleRows.Add(string.Join(" · ", prefixParts.GetRange(start, take)));
                }
                titlePrefixRich = $"<size=82%>{string.Join("\n", titleRows)}</size>\n<color=#B8C4D4><size=78%>（共 {allEnchs.Count} 附魔）</size></color>";
            }

            // 5+ 附魔启用紧凑正文排版，防止长 Tooltip 撑爆屏幕
            bool isCompactLayout = allEnchs.Count >= 5;
            var extraLines = new List<string>(allEnchs.Count + 2);
            if (allEnchs.Count >= 2)
            {
                string header = $"<color=#9FB2C8>── 附魔效果（{allEnchs.Count}）──</color>";
                extraLines.Add(isCompactLayout ? $"<size=86%>{header}</size>" : header);
                // 原版 UI 已渲染主附魔（core.Enchantment），其余全部附魔统一在副段展示
                string primaryEnch = core.Enchantment ?? string.Empty;
                for (int i = 0; i < allEnchs.Count; i++)
                {
                    if (string.Equals(allEnchs[i], primaryEnch, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var (zh, _, color, _) = ResolveEnchantmentDisplay(allEnchs[i]);
                    string desc = BuildEnchantmentEffectSummaryZh(core, allEnchs[i], localization);
                    string line = $"<color={color}>【{zh}】</color>{desc}";
                    extraLines.Add(isCompactLayout ? $"<size=88%>{line}</size>" : line);
                }
            }

            if (isPlayerOwned && maxEnchantmentSlots > 1)
            {
                if (maxEnchantmentSlots >= BazaarCore.Runtime.CardInstance.UnlimitedEnchantmentSlots)
                {
                    string hint = $"<color=#B8C4D4>可无限叠加不同附魔（当前已叠 {allEnchs.Count} 种）</color>";
                    extraLines.Add(isCompactLayout ? $"<size=84%>{hint}</size>" : hint);
                }
                else if (allEnchs.Count < maxEnchantmentSlots)
                {
                    extraLines.Add($"<color=#B8C4D4>附魔槽 {allEnchs.Count}/{maxEnchantmentSlots}（可再追加 {maxEnchantmentSlots - allEnchs.Count} 层附魔）</color>");
                }
                else
                {
                    string oldestZh = ResolveEnchantmentDisplay(oldestEnch).Zh;
                    extraLines.Add($"<color=#F5C97B>附魔槽 {allEnchs.Count}/{maxEnchantmentSlots}（已满，再附魔将替换最旧「{oldestZh}」）</color>");
                }
            }

            if (!string.IsNullOrEmpty(titlePrefixRich) || extraLines.Count > 0)
            {
                result[entry.InstanceId] = new MultiEnchantmentSidebandDto(
                    allEnchs,
                    allZh,
                    titlePrefixRich,
                    extraLines,
                    compactBadgeText,
                    isCompactLayout);
            }
        }
        return result;
    }
}
