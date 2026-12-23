using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BazaarGameShared;
using BazaarGameShared.Core;
using BazaarGameShared.Domain.Cards;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Serialization;
using HarmonyLib;
using MessagePack;
using Networking;
using Newtonsoft.Json;
using SQLite;
using TheBazaar;
using TheBazaar.AppFramework;
using TheBazaar.DataManagement;
using TheBazaar.DataManagement.Json;
using TheBazaar.Localization;
using TheBazaar.Utilities;
using UnityEngine;

namespace BazaarLauncher.Modules;

public static partial class VanillaRuntimeHotpathPatches
{
    // ── 1. LocalizationService 全量内存预载（Priority.Low，严格礼让 LocalizationOverlayModule） ──
    private sealed class L10nPreloadSnapshot
    {
        public readonly SQLiteConnection Connection;
        public readonly Dictionary<string, string> HashToText;

        public L10nPreloadSnapshot(SQLiteConnection connection, Dictionary<string, string> hashToText)
        {
            Connection = connection;
            HashToText = hashToText;
        }
    }

    private sealed class TranslationRow
    {
        public string hash { get; set; }
        public string text { get; set; }
    }

    private static AccessTools.FieldRef<LocalizationService, SQLiteConnection> s_l10nConnectionField;
    private static Func<string, string> s_l10nGetHashDelegate;
    private static readonly object s_l10nLoadLock = new();
    private static volatile L10nPreloadSnapshot s_l10nSnapshot;

    // MD5(rawText) 与语言无关，永久缓存避免每次 TryGetText(string) 反复 MD5.Create()
    private static readonly ConcurrentDictionary<string, string> s_rawTextToMd5Cache = new(StringComparer.Ordinal);
    private const int MaxRawTextHashCacheEntries = 16384;

    // ── 2. JsonGameDataManager 无锁驻留安全读取 + 负缓存 + 后台预热 + 解压互斥 ────────
    private sealed class CardBlobRow
    {
        public byte[] Data { get; set; }
    }

    private sealed class CardDbState
    {
        public readonly object SyncRoot = new();
        public readonly WeakReference<JsonGameDataManager> ManagerRef;
        public readonly string DbPath;
        public readonly HashSet<Guid> MissingIds = new();
        public int WarmupStarted;
        public volatile Dictionary<Guid, ITCard> WarmedFullMap;

        public CardDbState(JsonGameDataManager manager, string dbPath)
        {
            ManagerRef = manager != null ? new WeakReference<JsonGameDataManager>(manager) : null;
            DbPath = dbPath;
        }
    }

    private const string GameDataExtractedMetaFileName = ".gamedata_extracted.meta";

    private static AccessTools.FieldRef<JsonGameDataManager, string> s_jsonDbPathField;
    private static AccessTools.FieldRef<JsonGameDataManager, int> s_jsonTotalCardCountField;
    private static AccessTools.FieldRef<JsonGameDataManager, Dictionary<Guid, ITCard>> s_jsonCardsDictField;
    private static MethodInfo s_jsonCloseCardConnectionMi;
    private static bool s_jsonCloseCardConnectionResolved;
    private static readonly ConditionalWeakTable<JsonGameDataManager, CardDbState> s_cardDbStates = new();
    private static readonly List<WeakReference<CardDbState>> s_trackedCardDbStates = new();
    private static readonly object s_trackedCardDbLock = new();
    // 读写锁严格协调 GameData.db 的短生命周期只读连接与 DataDownloader.UnzipFile 覆写，彻底杜绝 Windows Sharing violation
    private static readonly ReaderWriterLockSlim s_gameDataDbRwLock = new(LockRecursionPolicy.NoRecursion);
    private static long s_gameDataDbGeneration;
    private static CancellationTokenSource s_dataWarmupCts;

    // 静态数据热刷新防重入与反射缓存（零 Update 轮询，主线程安全调原版 Data.EnsureGetStatic）
    private static int s_staticDataRefreshInFlight;
    private static int s_staticDataRefreshPending;
    private static long s_staticDataRefreshLastTickMs;
    private static volatile string s_staticDataRefreshPendingReason = string.Empty;
    private static bool s_dataStaticReflectionResolved;
    private static MethodInfo s_dataEnsureGetStaticMethod;
    private static MethodInfo s_dataIsManagerCreatedMethod;
    private static bool s_zipEntryCrcReflectionResolved;
    private static PropertyInfo s_zipEntryCrc32Prop;
    private static FieldInfo s_zipEntryCrc32Field;

    private static readonly Lazy<BazaarJsonSerializerSettings> s_cardJsonSettings = new(() => new BazaarJsonSerializerSettings());
    [ThreadStatic]
    private static JsonSerializer s_threadCardSerializer;

    private static JsonSerializer ThreadCardSerializer =>
        s_threadCardSerializer ??= JsonSerializer.Create(s_cardJsonSettings.Value);

    // ── 3. UICursorManager 防闪烁状态 ──────────────────────────────────────────────
    private static AccessTools.FieldRef<Texture2D> s_cursorDefaultStaticField;
    private static AccessTools.FieldRef<Texture2D[]> s_cursorLockingArrayStaticField;
    private static AccessTools.FieldRef<Vector2> s_cursorPointVectorStaticField;
    private static int s_waitingCursorLoopActive;
    private const float WaitingCursorGraceSeconds = 0.15f;

    // ── 4. HttpGameClient 后台线程化一次性绑定字段与委托 ───────────────────────────
    private static AccessTools.FieldRef<HttpGameClient, HttpClient> s_httpClientField;
    private static AccessTools.FieldRef<HttpGameClient, string> s_httpBaseUrlField;
    private static AccessTools.FieldRef<HttpGameClient, string> s_httpSessionIdField;
    private static AccessTools.FieldRef<HttpGameClient, long> s_httpRequestIdField;
    private static AccessTools.FieldRef<HttpGameClient, InitializeRunCommand> s_httpLastInitCmdField;
    private static AccessTools.FieldRef<HttpGameClient, EventHandler<string>> s_httpLoggerEventField;
    private static AccessTools.FieldRef<HttpGameClient, EventHandler<string>> s_httpConnFailedEventField;
    private static Func<string, HttpStatusCode, string> s_httpCreateUserFacingErrorDelegate;
    private static Func<string, HttpStatusCode, bool> s_httpShouldReturnToMainMenuDelegate;
    private static Func<bool> s_httpIsInternetAvailableDelegate;
    private static readonly TimeSpan s_httpDefaultTimeoutFallback = TimeSpan.FromSeconds(60.0);

    private static void InstallDataAndL10nPatches()
    {
        s_dataWarmupCts?.Cancel();
        s_dataWarmupCts?.Dispose();
        s_dataWarmupCts = new CancellationTokenSource();

        // 1. LocalizationService 全表预载 + MD5 哈希缓存（严格 Priority.Low，绝不抢先于 LocalizationOverlayModule）
        s_l10nConnectionField = TryBindFieldRef<LocalizationService, SQLiteConnection>("_connection");
        s_l10nGetHashDelegate = TryBindMethodDelegate<Func<string, string>>(typeof(LocalizationService), "GetHash", new[] { typeof(string) });
        if (s_l10nConnectionField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(LocalizationService), "LoadLocale", new[] { typeof(string) }),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(LocalizationLoadLocalePostfix)),
                label: "L10n.LocalizationService.LoadLocale");

            if (s_l10nGetHashDelegate != null)
            {
                PatchMethodSafe(
                    AccessTools.Method(typeof(LocalizationService), "TryGetText", new[] { typeof(string), typeof(string).MakeByRefType() }),
                    prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(LocalizationTryGetTextRawPrefix)),
                    priority: Priority.Low,
                    label: "L10n.LocalizationService.TryGetText(raw)");
            }

            PatchMethodSafe(
                AccessTools.Method(typeof(LocalizationService), "TryGetText", new[] { typeof(string), typeof(string), typeof(string).MakeByRefType() }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(LocalizationTryGetTextHashPrefix)),
                priority: Priority.Low,
                label: "L10n.LocalizationService.TryGetText(hash,text,out)");
        }

        // 2. JsonGameDataManager 短连接安全读取 + 负缓存 + 后台预热 + DataDownloader.UnzipFile 防冲突保护
        s_jsonDbPathField = TryBindFieldRef<JsonGameDataManager, string>("_dbPath");
        s_jsonTotalCardCountField = TryBindFieldRef<JsonGameDataManager, int>("_totalCardCount");
        s_jsonCardsDictField = TryBindFieldRef<JsonGameDataManager, Dictionary<Guid, ITCard>>("_cards");
        if (s_jsonDbPathField != null && s_jsonTotalCardCountField != null && s_jsonCardsDictField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(JsonGameDataManager), "GetCardById", new[] { typeof(Guid) }),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(JsonGameDataGetCardByIdPrefix)),
                label: "Data.JsonGameDataManager.GetCardById");

            PatchMethodSafe(
                AccessTools.Method(typeof(JsonGameDataManager), "GetCardMap", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(JsonGameDataGetCardMapPrefix)),
                label: "Data.JsonGameDataManager.GetCardMap");

            PatchMethodSafe(
                AccessTools.Method(typeof(JsonGameDataManager), "Create", new[] { typeof(string) }),
                postfix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(JsonGameDataCreatePostfix)),
                label: "Data.JsonGameDataManager.Create.Warmup");
        }

        s_jsonCloseCardConnectionMi = AccessTools.Method(typeof(JsonGameDataManager), "CloseCardConnection", Type.EmptyTypes);
        s_jsonCloseCardConnectionResolved = true;

        MethodInfo unzipFileMi = AccessTools.Method(typeof(DataDownloader), "UnzipFile", new[] { typeof(string) });
        if (unzipFileMi != null)
        {
            // 21.1 将 DataDownloader.UnzipFile(string) 返回值由 void 改为 bool，按真实 ReturnType 挂双签名 Prefix
            MethodInfo unzipPrefixMi = unzipFileMi.ReturnType == typeof(bool)
                ? AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(DataDownloaderUnzipFileBoolPrefix))
                : AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(DataDownloaderUnzipFilePrefix));
            PatchMethodSafe(
                unzipFileMi,
                prefix: unzipPrefixMi,
                label: "Data.DataDownloader.UnzipFile.Safe");
        }

        // 3. TaskUtils.WaitUntil / WaitUntilSilent 帧级轮询（同时消除 UpdateBoard/PlayRevealAnimations 100ms 延迟，且不触碰状态机锁）
        PatchMethodSafe(
            AccessTools.Method(
                typeof(TaskUtils),
                "WaitUntil",
                new[] { typeof(Func<bool>), typeof(float), typeof(CancellationToken), typeof(bool), typeof(string), typeof(string), typeof(int) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TaskUtilsWaitUntilPrefix)),
            label: "Async.TaskUtils.WaitUntil");

        PatchMethodSafe(
            AccessTools.Method(
                typeof(TaskUtils),
                "WaitUntilSilent",
                new[] { typeof(Func<bool>), typeof(float), typeof(CancellationToken), typeof(bool) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(TaskUtilsWaitUntilSilentPrefix)),
            label: "Async.TaskUtils.WaitUntilSilent");

        // 4. UICursorManager.PlayWaitingCursor 150ms 防闪烁延迟 + 防重入
        s_cursorDefaultStaticField = TryBindStaticFieldRef<Texture2D>(typeof(UICursorManager), "_cursorDefault");
        s_cursorLockingArrayStaticField = TryBindStaticFieldRef<Texture2D[]>(typeof(UICursorManager), "_cursorLockingArray");
        s_cursorPointVectorStaticField = TryBindStaticFieldRef<Vector2>(typeof(UICursorManager), "_cursorPointVector");
        if (s_cursorDefaultStaticField != null && s_cursorLockingArrayStaticField != null && s_cursorPointVectorStaticField != null)
        {
            PatchMethodSafe(
                AccessTools.Method(typeof(UICursorManager), "PlayWaitingCursor", Type.EmptyTypes),
                prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(UICursorPlayWaitingPrefix)),
                label: "UI.UICursorManager.PlayWaitingCursor");
        }

        // 5. HttpGameClient 命令收发后台线程化（所有 Unity 主线程检查/回调均留在主线程）
        s_httpClientField = TryBindFieldRef<HttpGameClient, HttpClient>("_httpClient");
        s_httpBaseUrlField = TryBindFieldRef<HttpGameClient, string>("_baseUrl");
        s_httpSessionIdField = TryBindFieldRef<HttpGameClient, string>("_sessionId");
        s_httpRequestIdField = TryBindFieldRef<HttpGameClient, long>("_requestId");
        s_httpLastInitCmdField = TryBindFieldRef<HttpGameClient, InitializeRunCommand>("_lastInitCommand");
        s_httpLoggerEventField = TryBindFieldRef<HttpGameClient, EventHandler<string>>("Logger");
        s_httpConnFailedEventField = TryBindFieldRef<HttpGameClient, EventHandler<string>>("ConnectionFailed");
        s_httpCreateUserFacingErrorDelegate = TryBindMethodDelegate<Func<string, HttpStatusCode, string>>(
            typeof(HttpGameClient), "CreateUserFacingHttpErrorMessage", new[] { typeof(string), typeof(HttpStatusCode) });
        s_httpShouldReturnToMainMenuDelegate = TryBindMethodDelegate<Func<string, HttpStatusCode, bool>>(
            typeof(HttpGameClient), "ShouldReturnToMainMenu", new[] { typeof(string), typeof(HttpStatusCode) });
        s_httpIsInternetAvailableDelegate = TryBindMethodDelegate<Func<bool>>(
            typeof(HttpGameClient), "IsInternetAvailable", Type.EmptyTypes);

        if (s_httpClientField != null
            && s_httpBaseUrlField != null
            && s_httpSessionIdField != null
            && s_httpRequestIdField != null
            && s_httpLastInitCmdField != null)
        {
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendInitializeRun)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendInitializeRunPrefix)), label: "Net.HttpGameClient.SendInitializeRun");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.ReestablishSession)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpReestablishSessionPrefix)), label: "Net.HttpGameClient.ReestablishSession");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendSelectItem)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendSelectItemPrefix)), label: "Net.HttpGameClient.SendSelectItem");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendMoveItem)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendMoveItemPrefix)), label: "Net.HttpGameClient.SendMoveItem");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendSelectSkill)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendSelectSkillPrefix)), label: "Net.HttpGameClient.SendSelectSkill");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendSelectEncounter)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendSelectEncounterPrefix)), label: "Net.HttpGameClient.SendSelectEncounter");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendReRollSelection)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendReRollSelectionPrefix)), label: "Net.HttpGameClient.SendReRollSelection");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendExitCurrentState)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendExitCurrentStatePrefix)), label: "Net.HttpGameClient.SendExitCurrentState");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendSellCard)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendSellCardPrefix)), label: "Net.HttpGameClient.SendSellCard");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendCommitToPedestal)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendCommitToPedestalPrefix)), label: "Net.HttpGameClient.SendCommitToPedestal");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendAbandonRun)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendAbandonRunPrefix)), label: "Net.HttpGameClient.SendAbandonRun");
            PatchMethodSafe(AccessTools.Method(typeof(HttpGameClient), nameof(HttpGameClient.SendCheat)), prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(HttpSendCheatPrefix)), label: "Net.HttpGameClient.SendCheat");
        }
    }

    private static AccessTools.FieldRef<TField> TryBindStaticFieldRef<TField>(Type declaringType, string fieldName)
    {
        try
        {
            FieldInfo fi = AccessTools.Field(declaringType, fieldName);
            if (fi == null || !fi.IsStatic || fi.FieldType != typeof(TField))
            {
                return null;
            }
            return AccessTools.StaticFieldRefAccess<TField>(fi);
        }
        catch
        {
            return null;
        }
    }

    private static void CleanupDataAndL10nState()
    {
        try
        {
            s_dataWarmupCts?.Cancel();
            s_dataWarmupCts?.Dispose();
        }
        catch
        {
            // 忽略取消令牌释放异常
        }
        s_dataWarmupCts = null;

        s_l10nSnapshot = null;
        s_rawTextToMd5Cache.Clear();
        Interlocked.Exchange(ref s_waitingCursorLoopActive, 0);
        Interlocked.Exchange(ref s_staticDataRefreshInFlight, 0);
        Interlocked.Exchange(ref s_staticDataRefreshPending, 0);
        Interlocked.Exchange(ref s_staticDataRefreshLastTickMs, 0);
        s_staticDataRefreshPendingReason = string.Empty;

        lock (s_trackedCardDbLock)
        {
            for (int i = 0; i < s_trackedCardDbStates.Count; i++)
            {
                if (s_trackedCardDbStates[i].TryGetTarget(out CardDbState st))
                {
                    ResetCardDbStateAndCards(st);
                }
            }
            s_trackedCardDbStates.Clear();
        }
    }

    // ── 1. LocalizationService 全量内存预载实现 ─────────────────────────────────────

    private static void LocalizationLoadLocalePostfix(LocalizationService __instance)
    {
        try
        {
            InvalidateTooltipCaches();
            if (__instance == null) return;
            SQLiteConnection conn = s_l10nConnectionField(__instance);
            if (conn == null)
            {
                s_l10nSnapshot = null;
                return;
            }

            PreloadLocalizationTable(conn);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(LocalizationLoadLocalePostfix), ex);
        }
    }

    private static L10nPreloadSnapshot PreloadLocalizationTable(SQLiteConnection conn)
    {
        lock (s_l10nLoadLock)
        {
            L10nPreloadSnapshot current = s_l10nSnapshot;
            if (current != null && ReferenceEquals(current.Connection, conn))
            {
                return current;
            }

            List<TranslationRow> rows = conn.Query<TranslationRow>("SELECT hash, text FROM translation", Array.Empty<object>());
            var dict = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                TranslationRow r = rows[i];
                if (!string.IsNullOrEmpty(r.hash))
                {
                    dict[r.hash] = r.text;
                }
            }

            var snapshot = new L10nPreloadSnapshot(conn, dict);
            s_l10nSnapshot = snapshot;
            return snapshot;
        }
    }

    private static bool LocalizationTryGetTextRawPrefix(LocalizationService __instance, string text, out string translation, ref bool __result)
    {
        translation = text;
        try
        {
            if (__instance == null) return true;
            if (text == null)
            {
                return true;
            }

            if (!s_rawTextToMd5Cache.TryGetValue(text, out string hash))
            {
                hash = s_l10nGetHashDelegate(text);
                if (s_rawTextToMd5Cache.Count >= MaxRawTextHashCacheEntries)
                {
                    s_rawTextToMd5Cache.Clear();
                }
                s_rawTextToMd5Cache[text] = hash;
            }

            // 显式转发给 TryGetText(hash, text, out translation)，确保 LocalizationOverlayModule 最高优先级拦截始终优先命中
            __result = __instance.TryGetText(hash, text, out translation);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(LocalizationTryGetTextRawPrefix), ex);
            return true;
        }
    }

    private static bool LocalizationTryGetTextHashPrefix(LocalizationService __instance, string hash, string text, out string translation, ref bool __result)
    {
        translation = text;
        try
        {
            if (__instance == null) return true;
            SQLiteConnection conn = s_l10nConnectionField(__instance);
            if (conn == null || string.IsNullOrEmpty(hash))
            {
                translation = text;
                __result = true;
                return false;
            }

            L10nPreloadSnapshot snap = s_l10nSnapshot;
            if (snap == null || !ReferenceEquals(snap.Connection, conn))
            {
                snap = PreloadLocalizationTable(conn);
            }

            if (snap != null && snap.HashToText.TryGetValue(hash, out string found))
            {
                translation = found;
                __result = true;
                return false;
            }

            // 与原版 L208-211 保持完全一致：未命中时 translation = text 且返回 false
            translation = text;
            __result = false;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(LocalizationTryGetTextHashPrefix), ex);
            return true;
        }
    }

    /// <summary>
    /// 供客户端自定义面板（如 CustomGameplayUI 附魔/英雄/品阶标签）直接无锁查询游戏运行期已预载的官方 zh-CN.bytes 词库，
    /// 确保界面展示名称自动与官方版本同步，零 SQLite 开销。未预载或未命中返回 false。
    /// </summary>
    internal static bool TryLookupOfficialTranslation(string englishKey, out string translation)
    {
        translation = null;
        if (string.IsNullOrEmpty(englishKey)) return false;
        L10nPreloadSnapshot snap = s_l10nSnapshot;
        if (snap == null || snap.HashToText == null || snap.HashToText.Count == 0) return false;
        try
        {
            if (!s_rawTextToMd5Cache.TryGetValue(englishKey, out string hash))
            {
                if (s_l10nGetHashDelegate != null)
                {
                    hash = s_l10nGetHashDelegate(englishKey);
                }
                else
                {
                    using var md5 = System.Security.Cryptography.MD5.Create();
                    byte[] bytes = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(englishKey));
                    var sb = new System.Text.StringBuilder(32);
                    for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
                    hash = sb.ToString();
                }
                if (s_rawTextToMd5Cache.Count >= MaxRawTextHashCacheEntries)
                {
                    s_rawTextToMd5Cache.Clear();
                }
                s_rawTextToMd5Cache[englishKey] = hash;
            }
            if (!string.IsNullOrEmpty(hash) && snap.HashToText.TryGetValue(hash, out string found) && !string.IsNullOrWhiteSpace(found))
            {
                translation = found;
                return true;
            }
        }
        catch { }
        return false;
    }

    // ── 2. JsonGameDataManager 无持久锁安全读取 + 负缓存 + 安全后台预热 + 解压互斥实现 ──

    private static CardDbState GetOrCreateCardDbState(JsonGameDataManager mgr)
    {
        if (s_cardDbStates.TryGetValue(mgr, out CardDbState state))
        {
            return state;
        }

        string dbPath = s_jsonDbPathField(mgr);
        state = new CardDbState(mgr, dbPath);
        s_cardDbStates.Add(mgr, state);
        lock (s_trackedCardDbLock)
        {
            s_trackedCardDbStates.Add(new WeakReference<CardDbState>(state));
        }
        return state;
    }

    private static void ResetCardDbStateAndCards(CardDbState st)
    {
        if (st == null) return;
        lock (st.SyncRoot)
        {
            st.MissingIds.Clear();
            st.WarmedFullMap = null;
            Volatile.Write(ref st.WarmupStarted, 0);
        }

        // 解压覆写新版 GameData.db 后同步清空存活 JsonGameDataManager._cards（原子替换为空字典，零并发修改异常）
        if (s_jsonCardsDictField != null && st.ManagerRef != null && st.ManagerRef.TryGetTarget(out JsonGameDataManager mgr))
        {
            try
            {
                s_jsonCardsDictField(mgr) = new Dictionary<Guid, ITCard>();
            }
            catch
            {
                // 忽略回收期实例异常
            }
        }
    }

    private static void InvalidateTrackedCardDbStates()
    {
        lock (s_trackedCardDbLock)
        {
            for (int i = s_trackedCardDbStates.Count - 1; i >= 0; i--)
            {
                if (!s_trackedCardDbStates[i].TryGetTarget(out CardDbState st))
                {
                    s_trackedCardDbStates.RemoveAt(i);
                    continue;
                }

                ResetCardDbStateAndCards(st);
            }
        }
    }

    /// <summary>
    /// 供测试与内部验证复用的 GameData 压缩包安全解压入口：
    /// 1) 持写锁等待任何瞬时只读 SQLite 连接退出，避免 Windows Sharing violation；
    /// 2) 结合目标文件长度、时间戳与同目录 .gamedata_extracted.meta（记录各条目 Length:Crc32）双重判重，
    ///    彻底消灭 SQLite 4096B 页对齐同字节数导致的假跳过；304/同 CRC32 保持 0ms 跳过解压；
    /// 3) 一旦 CRC32、长度或时间戳变化即 100% 强制覆写（带短重试应对杀软瞬时扫描），写入最新 .gamedata_extracted.meta、
    ///    递增代际版本号并清空 MissingIds / WarmedFullMap 与存活 JsonGameDataManager._cards。
    /// 返回 true 表示实际执行了解压，false 表示跳过（已最新或文件不存在）。
    /// </summary>
    public static bool SafeUnzipArchiveWithLock(string zipPath)
    {
        if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
        {
            return false;
        }

        string directoryName = Path.GetDirectoryName(zipPath);
        if (string.IsNullOrEmpty(directoryName))
        {
            return false;
        }

        bool didExtract = false;
        s_gameDataDbRwLock.EnterWriteLock();
        try
        {
            if (AreZipEntriesAlreadyExtractedUpToDate(zipPath, directoryName, out string expectedMetaSignature))
            {
                return false;
            }

            // 21.1 JsonGameDataManager 持有长连接 _cardConnection，覆写前先在写锁内安全关闭防止 Windows 文件占用锁
            TryCloseVanillaJsonCardConnection();

            const int maxAttempts = 4;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    ExtractZipArchiveOverwrite(zipPath, directoryName);
                    didExtract = true;
                    break;
                }
                catch (IOException) when (attempt < maxAttempts - 1)
                {
                    Thread.Sleep(50 * (attempt + 1));
                }
            }

            if (didExtract)
            {
                WriteExtractedMetaFileSafe(directoryName, expectedMetaSignature);
                Interlocked.Increment(ref s_gameDataDbGeneration);
            }
        }
        finally
        {
            s_gameDataDbRwLock.ExitWriteLock();
        }

        if (didExtract)
        {
            InvalidateTrackedCardDbStates();
        }

        return didExtract;
    }

    private static void ExtractZipArchiveOverwrite(string zipPath, string destinationDirectory)
    {
        string fullDestRoot = Path.GetFullPath(destinationDirectory);
        if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            fullDestRoot += Path.DirectorySeparatorChar;
        }

        Directory.CreateDirectory(destinationDirectory);
        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        for (int i = 0; i < archive.Entries.Count; i++)
        {
            ZipArchiveEntry entry = archive.Entries[i];
            string destPath = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName));
            if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"Zip entry escapes destination directory: {entry.FullName}");
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            string parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destPath, overwrite: true);
        }
    }

    private static bool AreZipEntriesAlreadyExtractedUpToDate(
        string zipPath,
        string destinationDirectory,
        out string expectedMetaSignature)
    {
        expectedMetaSignature = null;
        try
        {
            string fullDestRoot = Path.GetFullPath(destinationDirectory);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullDestRoot += Path.DirectorySeparatorChar;
            }

            TryReadZipCentralDirectoryCrc32(zipPath, out Dictionary<string, uint> cdCrcMap);

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            var sigLines = new List<string>(archive.Entries.Count);
            bool allFilesMatchDisk = true;
            bool allEntriesHaveCrc = true;
            int fileEntryCount = 0;

            for (int i = 0; i < archive.Entries.Count; i++)
            {
                ZipArchiveEntry entry = archive.Entries[i];
                if (string.IsNullOrEmpty(entry.Name))
                {
                    // 目录条目跳过长度比对
                    continue;
                }

                fileEntryCount++;
                string normName = entry.FullName.Replace('\\', '/');
                if (TryResolveZipEntryCrc32(entry, cdCrcMap, out uint entryCrc32))
                {
                    sigLines.Add($"{normName}|{entry.Length}:{entryCrc32:x8}");
                }
                else
                {
                    allEntriesHaveCrc = false;
                }

                if (!allFilesMatchDisk)
                {
                    continue;
                }

                string destPath = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName));
                if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(destPath))
                {
                    allFilesMatchDisk = false;
                    continue;
                }

                var fi = new FileInfo(destPath);
                if (fi.Length <= 0 || fi.Length != entry.Length)
                {
                    allFilesMatchDisk = false;
                    continue;
                }

                // ZIP DOS 时间戳精度为 2 秒，留 2.5 秒容差防止文件系统粒度抖动
                double diffSeconds = Math.Abs((fi.LastWriteTimeUtc - entry.LastWriteTime.UtcDateTime).TotalSeconds);
                if (diffSeconds > 2.5)
                {
                    allFilesMatchDisk = false;
                }
            }

            if (fileEntryCount <= 0)
            {
                return false;
            }

            if (allEntriesHaveCrc && sigLines.Count > 0)
            {
                sigLines.Sort(StringComparer.Ordinal);
                expectedMetaSignature = string.Join("\n", sigLines);
            }

            if (!allFilesMatchDisk || string.IsNullOrEmpty(expectedMetaSignature))
            {
                return false;
            }

            // 双重判重：仅当同目录 .gamedata_extracted.meta 记录的 Length:Crc32 签名与当前压缩包 100% 一致时才跳过解压
            string metaPath = Path.Combine(destinationDirectory, GameDataExtractedMetaFileName);
            if (!File.Exists(metaPath))
            {
                return false;
            }

            string actualMeta = File.ReadAllText(metaPath, Encoding.UTF8).Trim();
            return string.Equals(actualMeta, expectedMetaSignature, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteExtractedMetaFileSafe(string destinationDirectory, string expectedMetaSignature)
    {
        if (string.IsNullOrEmpty(destinationDirectory) || string.IsNullOrEmpty(expectedMetaSignature))
        {
            return;
        }

        try
        {
            string metaPath = Path.Combine(destinationDirectory, GameDataExtractedMetaFileName);
            string tmpPath = metaPath + ".tmp";
            File.WriteAllText(tmpPath, expectedMetaSignature, new UTF8Encoding(false));
            if (File.Exists(metaPath))
            {
                File.Copy(tmpPath, metaPath, overwrite: true);
                try { File.Delete(tmpPath); } catch { }
            }
            else
            {
                File.Move(tmpPath, metaPath);
            }
        }
        catch
        {
            // 元数据写入失败不阻断已完成的解压流程，下次自动重新核验
        }
    }

    /// <summary>
    /// 零解压读取 PKZIP Central Directory 中每个条目的 32 位 CRC32（netstandard2.1 零依赖、O(1) &lt; 0.1ms）。
    /// </summary>
    private static bool TryReadZipCentralDirectoryCrc32(string zipPath, out Dictionary<string, uint> crcByEntry)
    {
        crcByEntry = null;
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long fileLen = fs.Length;
            if (fileLen < 22) return false;

            int tailSize = (int)Math.Min(fileLen, 65557L);
            byte[] tail = new byte[tailSize];
            fs.Seek(fileLen - tailSize, SeekOrigin.Begin);
            int read = ReadExactOrAvailable(fs, tail, 0, tailSize);
            if (read < 22) return false;

            // 从末尾反向定位 EOCD (0x06054b50) 并核验 comment 长度对齐文件尾
            int eocdOffsetInTail = -1;
            for (int pos = read - 22; pos >= 0; pos--)
            {
                if (tail[pos] == 0x50 && tail[pos + 1] == 0x4B && tail[pos + 2] == 0x05 && tail[pos + 3] == 0x06)
                {
                    ushort commentLen = ReadUInt16LE(tail, pos + 20);
                    if (pos + 22 + commentLen == read)
                    {
                        eocdOffsetInTail = pos;
                        break;
                    }
                }
            }
            if (eocdOffsetInTail < 0) return false;

            uint cdSize = ReadUInt32LE(tail, eocdOffsetInTail + 12);
            uint cdOffset = ReadUInt32LE(tail, eocdOffsetInTail + 16);
            // Zip64 哨兵值交由反射回退路径处理
            if (cdSize == 0xFFFFFFFFu || cdOffset == 0xFFFFFFFFu) return false;
            if ((long)cdOffset + (long)cdSize > fileLen || cdSize == 0 || cdSize > 16 * 1024 * 1024) return false;

            byte[] cdBuf = new byte[cdSize];
            fs.Seek(cdOffset, SeekOrigin.Begin);
            if (ReadExactOrAvailable(fs, cdBuf, 0, (int)cdSize) < (int)cdSize) return false;

            var map = new Dictionary<string, uint>(StringComparer.Ordinal);
            int cursor = 0;
            while (cursor + 46 <= cdBuf.Length)
            {
                if (cdBuf[cursor] != 0x50 || cdBuf[cursor + 1] != 0x4B || cdBuf[cursor + 2] != 0x01 || cdBuf[cursor + 3] != 0x02)
                {
                    break;
                }

                uint crc32 = ReadUInt32LE(cdBuf, cursor + 16);
                ushort nameLen = ReadUInt16LE(cdBuf, cursor + 28);
                ushort extraLen = ReadUInt16LE(cdBuf, cursor + 30);
                ushort commentLen = ReadUInt16LE(cdBuf, cursor + 32);
                int nameStart = cursor + 46;
                int nextCursor = nameStart + nameLen + extraLen + commentLen;
                if (nextCursor > cdBuf.Length) break;

                if (nameLen > 0)
                {
                    string name = Encoding.UTF8.GetString(cdBuf, nameStart, nameLen).Replace('\\', '/');
                    map[name] = crc32;
                }
                cursor = nextCursor;
            }

            if (map.Count == 0) return false;
            crcByEntry = map;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveZipEntryCrc32(ZipArchiveEntry entry, Dictionary<string, uint> cdCrcMap, out uint crc32)
    {
        crc32 = 0;
        if (entry == null) return false;

        string normName = entry.FullName.Replace('\\', '/');
        if (cdCrcMap != null && cdCrcMap.TryGetValue(normName, out crc32))
        {
            return true;
        }

        // Zip64 或极端非标准条目回退：一次性反射查询 ZipArchiveEntry 的 Crc32 / _crc32
        if (!s_zipEntryCrcReflectionResolved)
        {
            s_zipEntryCrcReflectionResolved = true;
            const BindingFlags bf = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type zipEntryType = typeof(ZipArchiveEntry);
            s_zipEntryCrc32Prop = Array.Find(zipEntryType.GetProperties(bf), static p => string.Equals(p.Name, "Crc32", StringComparison.Ordinal));
            s_zipEntryCrc32Field = Array.Find(zipEntryType.GetFields(bf), static f => string.Equals(f.Name, "_crc32", StringComparison.Ordinal));
        }

        try
        {
            if (s_zipEntryCrc32Prop != null && s_zipEntryCrc32Prop.GetValue(entry) is uint pVal)
            {
                crc32 = pVal;
                return true;
            }
            if (s_zipEntryCrc32Field != null && s_zipEntryCrc32Field.GetValue(entry) is uint fVal)
            {
                crc32 = fVal;
                return true;
            }
        }
        catch
        {
            // 忽略反射异常
        }

        return false;
    }

    private static int ReadExactOrAvailable(Stream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, offset + total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static ushort ReadUInt16LE(byte[] buf, int offset)
        => (ushort)(buf[offset] | (buf[offset + 1] << 8));

    private static uint ReadUInt32LE(byte[] buf, int offset)
        => (uint)(buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24));

    private static void TryCloseVanillaJsonCardConnection()
    {
        try
        {
            if (!s_jsonCloseCardConnectionResolved)
            {
                s_jsonCloseCardConnectionResolved = true;
                s_jsonCloseCardConnectionMi = AccessTools.Method(typeof(JsonGameDataManager), "CloseCardConnection", Type.EmptyTypes);
            }
            s_jsonCloseCardConnectionMi?.Invoke(null, null);
        }
        catch
        {
            // 20.x 不存在 CloseCardConnection 或调用失败时安全忽略
        }
    }

    private static bool DataDownloaderUnzipFilePrefix(string zipPath)
    {
        try
        {
            SafeUnzipArchiveWithLock(zipPath);
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(DataDownloaderUnzipFilePrefix), ex);
            return true;
        }
    }

    private static bool DataDownloaderUnzipFileBoolPrefix(string zipPath, ref bool __result)
    {
        try
        {
            if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
            {
                __result = false;
                return false;
            }
            string directoryName = Path.GetDirectoryName(zipPath);
            if (string.IsNullOrEmpty(directoryName))
            {
                __result = false;
                return false;
            }

            // SafeUnzipArchiveWithLock 未抛异常即表示目标已最新或解压覆写成功，均应返回 true 给 21.1 DownloadAsync
            SafeUnzipArchiveWithLock(zipPath);
            __result = true;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(DataDownloaderUnzipFileBoolPrefix), ex);
            return true;
        }
    }

    private static void EnsureDataStaticReflectionHandles()
    {
        if (s_dataStaticReflectionResolved) return;
        s_dataStaticReflectionResolved = true;
        try
        {
            Type dataType = typeof(Data);
            s_dataEnsureGetStaticMethod = AccessTools.Method(dataType, "EnsureGetStatic", new[] { typeof(CancellationToken) })
                ?? AccessTools.Method(dataType, "EnsureGetStatic", Type.EmptyTypes);
            s_dataIsManagerCreatedMethod = AccessTools.Method(dataType, "IsManagerCreated", Type.EmptyTypes);
        }
        catch
        {
            // 忽略反射绑定失败，运行期安全降级
        }
    }

    internal static bool IsStaticDataManagerCreated()
    {
        try
        {
            EnsureDataStaticReflectionHandles();
            if (s_dataIsManagerCreatedMethod != null)
            {
                return s_dataIsManagerCreatedMethod.Invoke(null, null) is bool created && created;
            }
            return Data.GetStatic() != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 零 Update 轮询的主动静态数据热刷新入口：
    /// 当主菜单观测到 X-GameData-ETag 变更、切服或开局缺独立 UUIDv5 卡模板时，经主线程安全反射调用原版
    /// Data.EnsureGetStatic() 在后台拉取 /GameData.db.zip 并重建 JsonGameDataManager，自带防重入与节流保护。
    /// </summary>
    public static bool TryTriggerStaticDataRefreshAsync(string reason = "manual")
    {
        string cleanReason = string.IsNullOrWhiteSpace(reason) ? "manual" : reason.Trim();
        bool highPriority = cleanReason.StartsWith("etag-changed", StringComparison.OrdinalIgnoreCase)
            || cleanReason.StartsWith("server-switch", StringComparison.OrdinalIgnoreCase);

        if (!global::BazaarLauncher.Core.MainThreadDispatcher.IsInstalled)
        {
            return false;
        }

        long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        long prevMs = Interlocked.Read(ref s_staticDataRefreshLastTickMs);
        long throttleMs = highPriority ? 400L : 3000L;

        if (Interlocked.CompareExchange(ref s_staticDataRefreshInFlight, 1, 0) != 0)
        {
            if (highPriority)
            {
                s_staticDataRefreshPendingReason = cleanReason;
                Interlocked.Exchange(ref s_staticDataRefreshPending, 1);
            }
            return false;
        }

        if (!highPriority && prevMs > 0 && nowMs - prevMs >= 0 && nowMs - prevMs < throttleMs)
        {
            Interlocked.Exchange(ref s_staticDataRefreshInFlight, 0);
            return false;
        }

        Interlocked.Exchange(ref s_staticDataRefreshLastTickMs, nowMs);

        global::BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() =>
        {
            _ = ExecuteStaticDataRefreshOnMainThreadAsync(cleanReason);
        });
        return true;
    }

    private static async Task ExecuteStaticDataRefreshOnMainThreadAsync(string reason)
    {
        try
        {
            // 冷启动尚未执行 GameInstance.CreateManager() 前不抢跑 EnsureGetStatic，避免原版打印重复创建错误日志
            if (!IsStaticDataManagerCreated())
            {
                return;
            }

            EnsureDataStaticReflectionHandles();
            MethodInfo ensureMethod = s_dataEnsureGetStaticMethod;
            if (ensureMethod == null)
            {
                return;
            }

            CancellationToken ct = s_dataWarmupCts?.Token ?? CancellationToken.None;
            ParameterInfo[] ps = ensureMethod.GetParameters();
            object invokeResult = ps.Length == 1 && ps[0].ParameterType == typeof(CancellationToken)
                ? ensureMethod.Invoke(null, new object[] { ct })
                : (ps.Length == 0 ? ensureMethod.Invoke(null, null) : null);

            if (invokeResult is Task refreshTask)
            {
                await refreshTask;
            }
        }
        catch (OperationCanceledException)
        {
            // 卸载/切服取消忽略
        }
        catch (Exception ex)
        {
            LogWarnOnce("StaticDataRefresh_" + reason, $"Background Data.EnsureGetStatic ({reason}) failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref s_staticDataRefreshInFlight, 0);
            if (Interlocked.Exchange(ref s_staticDataRefreshPending, 0) != 0
                && !(s_dataWarmupCts?.IsCancellationRequested ?? false))
            {
                string nextReason = s_staticDataRefreshPendingReason;
                s_staticDataRefreshPendingReason = string.Empty;
                TryTriggerStaticDataRefreshAsync(string.IsNullOrEmpty(nextReason) ? "etag-changed-pending" : nextReason);
            }
        }
    }

    private static void JsonGameDataCreatePostfix(JsonGameDataManager __result)
    {
        try
        {
            if (__result == null) return;
            CardDbState state = GetOrCreateCardDbState(__result);
            StartCardDbWarmupIfNeeded(state);
            ScheduleBackfillDataEntitiesTemplates(__result);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(JsonGameDataCreatePostfix), ex);
        }
    }

    private static void ScheduleBackfillDataEntitiesTemplates(JsonGameDataManager manager)
    {
        if (manager == null) return;
        if (global::BazaarLauncher.Core.MainThreadDispatcher.IsInstalled)
        {
            global::BazaarLauncher.Core.MainThreadDispatcher.Enqueue(() => BackfillDataEntitiesTemplatesOnMainThread(manager));
        }
    }

    private static void BackfillDataEntitiesTemplatesOnMainThread(JsonGameDataManager manager)
    {
        if (manager == null) return;
        try
        {
            Dictionary<InstanceId, BazaarGameClient.Domain.Models.Cards.Card> entities = Data.Entities;
            if (entities == null || entities.Count == 0) return;

            int backfilled = BackfillCardTemplatesFromManager(manager, entities.Values);
            if (backfilled > 0)
            {
                InvalidateTooltipCaches();
                try { CustomContentVisualModule.Instance?.ReapplyActiveVisualsOnMainThread(); } catch { }
                s_log?.LogInfo($"[ZeroShell] JsonGameDataManager 重建完成，已自动回填 {backfilled} 张在场卡牌模板。");
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(BackfillDataEntitiesTemplatesOnMainThread), ex);
        }
    }

    /// <summary>
    /// 扫描指定卡牌集合：凡 Template == null 或独立 RFC 4122 UUIDv5 卡仍指向空/旧模板，
    /// 立即从最新 JsonGameDataManager.GetCardById(card.TemplateId) 原位回填 card.Template。
    /// </summary>
    internal static int BackfillCardTemplatesFromManager(
        JsonGameDataManager manager,
        IEnumerable<BazaarGameClient.Domain.Models.Cards.Card> cards)
    {
        if (manager == null || cards == null) return 0;
        int count = 0;
        foreach (BazaarGameClient.Domain.Models.Cards.Card card in cards)
        {
            if (card == null || card.TemplateId == Guid.Empty) continue;
            bool isMissing = card.Template == null;
            bool isStandaloneUuidV5 = IsRfc4122UuidV5(card.TemplateId);
            if (!isMissing && !isStandaloneUuidV5) continue;

            ITCard fresh = manager.GetCardById(card.TemplateId);
            if (fresh != null && (isMissing || !ReferenceEquals(card.Template, fresh)))
            {
                card.Template = fresh;
                count++;
            }
        }
        return count;
    }

    private static void StartCardDbWarmupIfNeeded(CardDbState state)
    {
        if (state == null || string.IsNullOrEmpty(state.DbPath)) return;
        if (Interlocked.CompareExchange(ref state.WarmupStarted, 1, 0) != 0) return;

        CancellationToken ct = s_dataWarmupCts?.Token ?? CancellationToken.None;
        string dbPath = state.DbPath;

        _ = Task.Run(() =>
        {
            try
            {
                List<CardBlobRow> rows;
                long genAtRead;

                // 严格收窄 SQLite 句柄存活区间至原始行读取阶段（~20-50ms），读完立即关闭连接并退出读锁，再执行内存 JSON 反序列化
                s_gameDataDbRwLock.EnterReadLock();
                try
                {
                    genAtRead = Interlocked.Read(ref s_gameDataDbGeneration);
                    if (ct.IsCancellationRequested || !File.Exists(dbPath))
                    {
                        Volatile.Write(ref state.WarmupStarted, 0);
                        return;
                    }

                    using var conn = new SQLiteConnection(dbPath, SQLiteOpenFlags.ReadOnly);
                    rows = conn.Query<CardBlobRow>("SELECT Data FROM cards", Array.Empty<object>());
                }
                finally
                {
                    s_gameDataDbRwLock.ExitReadLock();
                }

                if (ct.IsCancellationRequested)
                {
                    Volatile.Write(ref state.WarmupStarted, 0);
                    return;
                }

                JsonSerializer serializer = JsonSerializer.Create(s_cardJsonSettings.Value);
                var fullMap = new Dictionary<Guid, ITCard>(rows.Count);
                for (int i = 0; i < rows.Count; i++)
                {
                    if ((i & 63) == 0 && (ct.IsCancellationRequested || Interlocked.Read(ref s_gameDataDbGeneration) != genAtRead))
                    {
                        Volatile.Write(ref state.WarmupStarted, 0);
                        return;
                    }
                    byte[] data = rows[i].Data;
                    if (data == null || data.Length == 0) continue;

                    ITCard card = DeserializeCardBlob(serializer, data);
                    if (card != null)
                    {
                        fullMap[card.Id] = card;
                    }
                }

                if (!ct.IsCancellationRequested && Interlocked.Read(ref s_gameDataDbGeneration) == genAtRead)
                {
                    // 原子发布不可变完成态字典；主线程读取零锁竞争
                    state.WarmedFullMap = fullMap;
                }
                else
                {
                    Volatile.Write(ref state.WarmupStarted, 0);
                }
            }
            catch (Exception ex)
            {
                LogWarnOnce("CardDbWarmupFail", $"Background GameData.db warmup stopped: {ex.Message}");
            }
        }, ct);
    }

    private static ITCard DeserializeCardBlob(JsonSerializer serializer, byte[] data)
    {
        using var sr = new StringReader(Encoding.UTF8.GetString(data));
        using var jr = new JsonTextReader(sr);
        return serializer.Deserialize<ITCard>(jr);
    }

    private static bool JsonGameDataGetCardByIdPrefix(JsonGameDataManager __instance, Guid id, ref ITCard __result)
    {
        try
        {
            if (__instance == null) return true;
            Dictionary<Guid, ITCard> cards = s_jsonCardsDictField(__instance);
            if (cards != null && cards.TryGetValue(id, out ITCard cached))
            {
                __result = cached;
                return false;
            }

            CardDbState state = GetOrCreateCardDbState(__instance);
            StartCardDbWarmupIfNeeded(state);

            // 若后台全表预热已完成，直接 O(1) 无锁查表，0 SQLite 开销
            Dictionary<Guid, ITCard> warmed = state.WarmedFullMap;
            if (warmed != null)
            {
                if (warmed.TryGetValue(id, out ITCard hit))
                {
                    if (cards != null) cards[id] = hit;
                    __result = hit;
                    return false;
                }

                // 93 枚海克斯与全部 Mod 独立卡均已原生落库动态 GameData.db；
                // 若因开局竞态尚未完成热刷导致独立 UUIDv5 暂未命中，节流触发异步热刷并待 JsonGameDataCreatePostfix 自动回填。
                if (IsRfc4122UuidV5(id))
                {
                    TryTriggerStaticDataRefreshAsync("missing-uuidv5-warmed");
                }

                __result = null;
                return false;
            }

            // 预热尚未完成前：先查负缓存（防止原版无效 ID 重复开库空查），绝不与 s_gameDataDbRwLock 嵌套持锁
            lock (state.SyncRoot)
            {
                if (state.MissingIds.Contains(id))
                {
                    __result = null;
                    return false;
                }
            }

            if (string.IsNullOrEmpty(state.DbPath) || !File.Exists(state.DbPath))
            {
                return true;
            }

            List<CardBlobRow> rows;
            long genAtRead;
            // 使用短生命周期只读连接并在读锁保护下即开即关，绝不在 Windows 上长期锁死 GameData.db
            s_gameDataDbRwLock.EnterReadLock();
            try
            {
                genAtRead = Interlocked.Read(ref s_gameDataDbGeneration);
                if (!File.Exists(state.DbPath))
                {
                    return true;
                }

                using var conn = new SQLiteConnection(state.DbPath, SQLiteOpenFlags.ReadOnly);
                rows = conn.Query<CardBlobRow>("SELECT Data FROM cards WHERE Id = ?", id);
            }
            finally
            {
                s_gameDataDbRwLock.ExitReadLock();
            }

            if (rows == null || rows.Count == 0 || rows[0].Data == null)
            {
                if (IsRfc4122UuidV5(id))
                {
                    TryTriggerStaticDataRefreshAsync("missing-uuidv5-sql");
                }
                else if (Interlocked.Read(ref s_gameDataDbGeneration) == genAtRead)
                {
                    lock (state.SyncRoot)
                    {
                        state.MissingIds.Add(id);
                    }
                }
                __result = null;
                return false;
            }

            ITCard card = DeserializeCardBlob(ThreadCardSerializer, rows[0].Data);
            if (cards != null && card != null)
            {
                cards[id] = card;
            }
            __result = card;
            return false;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(JsonGameDataGetCardByIdPrefix), ex);
            return true;
        }
    }

    internal static bool IsRfc4122UuidV5(Guid id)
    {
        byte[] b = id.ToByteArray();
        // .NET Guid layout: byte[7] high nibble is version (5); byte[8] top 2 bits are RFC4122 variant (0b10xxxxxx)
        return ((b[7] >> 4) & 0x0F) == 5 && (b[8] & 0xC0) == 0x80;
    }

    private static bool JsonGameDataGetCardMapPrefix(JsonGameDataManager __instance, ref Dictionary<Guid, ITCard> __result)
    {
        try
        {
            if (__instance == null) return true;
            Dictionary<Guid, ITCard> cards = s_jsonCardsDictField(__instance);
            int totalCount = s_jsonTotalCardCountField(__instance);
            if (cards != null && cards.Count >= totalCount)
            {
                __result = cards;
                return false;
            }

            CardDbState state = GetOrCreateCardDbState(__instance);
            Dictionary<Guid, ITCard> warmed = state.WarmedFullMap;
            if (warmed != null)
            {
                // 保留任何由 Mod 提前写入 _cards 的自定义模板，避免被原版全量表覆盖
                var merged = new Dictionary<Guid, ITCard>(warmed.Count + (cards?.Count ?? 0));
                foreach (KeyValuePair<Guid, ITCard> kv in warmed)
                {
                    merged[kv.Key] = kv.Value;
                }
                if (cards != null)
                {
                    foreach (KeyValuePair<Guid, ITCard> kv in cards)
                    {
                        merged[kv.Key] = kv.Value;
                    }
                }
                s_jsonCardsDictField(__instance) = merged;
                __result = merged;
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(JsonGameDataGetCardMapPrefix), ex);
            return true;
        }
    }

    // ── 3. TaskUtils.WaitUntil / WaitUntilSilent 帧级轮询实现 ───────────────────────

    private static bool TaskUtilsWaitUntilPrefix(
        Func<bool> condition,
        float timeout,
        CancellationToken cancellationToken,
        bool runWhilePaused,
        string callerMemberName,
        string callerFilePath,
        int callerLineNumber,
        ref Task<bool> __result)
    {
        if (condition == null) return true;
        __result = WaitUntilFramePolledAsync(condition, timeout, cancellationToken, runWhilePaused, callerMemberName, callerFilePath, callerLineNumber);
        return false;
    }

    private static async Task<bool> WaitUntilFramePolledAsync(
        Func<bool> condition,
        float timeout,
        CancellationToken cancellationToken,
        bool runWhilePaused,
        string callerMemberName,
        string callerFilePath,
        int callerLineNumber)
    {
        if (condition())
        {
            return true;
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        string conditionType = null;
        string conditionMethod = null;

        while (!condition())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                conditionType ??= condition.Target?.GetType().FullName ?? "Static";
                conditionMethod ??= condition.Method.Name;
                AppLogger.Log("WaitUntil cancelled for " + conditionType + "." + conditionMethod, preciseTime: true, callerFilePath);
                return false;
            }

            if (!runWhilePaused && Time.timeScale == 0f)
            {
                if (stopwatch.IsRunning) stopwatch.Stop();
                await Task.Yield();
                continue;
            }

            if (!stopwatch.IsRunning)
            {
                stopwatch.Start();
            }

            if (stopwatch.Elapsed.TotalSeconds >= timeout)
            {
                conditionType ??= condition.Target?.GetType().FullName ?? "Static";
                conditionMethod ??= condition.Method.Name;
                AppLogger.LogError(
                    $"Timeout after {timeout}s waiting for condition: Condition: {conditionType}.{conditionMethod} | Called from: {Path.GetFileName(callerFilePath)}:{callerLineNumber} in {callerMemberName}",
                    preciseTime: true,
                    callerFilePath);
                return false;
            }

            await Task.Yield();
        }

        return true;
    }

    private static bool TaskUtilsWaitUntilSilentPrefix(
        Func<bool> condition,
        float timeout,
        CancellationToken cancellationToken,
        bool runWhilePaused,
        ref Task<bool> __result)
    {
        if (condition == null) return true;
        __result = WaitUntilSilentFramePolledAsync(condition, timeout, cancellationToken, runWhilePaused);
        return false;
    }

    private static async Task<bool> WaitUntilSilentFramePolledAsync(
        Func<bool> condition,
        float timeout,
        CancellationToken cancellationToken,
        bool runWhilePaused)
    {
        if (condition())
        {
            return true;
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (!runWhilePaused && Time.timeScale == 0f)
            {
                if (stopwatch.IsRunning) stopwatch.Stop();
                await Task.Yield();
                continue;
            }

            if (!stopwatch.IsRunning)
            {
                stopwatch.Start();
            }

            if (stopwatch.Elapsed.TotalSeconds >= timeout)
            {
                return false;
            }

            await Task.Yield();
        }

        return true;
    }

    // ── 4. UICursorManager.PlayWaitingCursor 150ms 防闪烁与防重入实现 ────────────────

    private static bool UICursorPlayWaitingPrefix()
    {
        try
        {
            if (Interlocked.CompareExchange(ref s_waitingCursorLoopActive, 1, 0) != 0)
            {
                return false;
            }

            _ = RunWaitingCursorWithGraceAsync();
            return false;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref s_waitingCursorLoopActive, 0);
            LogHookErrorThrottled(nameof(UICursorPlayWaitingPrefix), ex);
            return true;
        }
    }

    private static bool IsWaitingCursorConditionActive()
    {
        if (AppState.IsWaitingForServerResponse) return true;
        BoardManager board = Singleton<BoardManager>.Instance;
        return board != null && board.SocketConnectionLost;
    }

    private static async Task RunWaitingCursorWithGraceAsync()
    {
        bool switchedCursor = false;
        try
        {
            float startUnscaled = Time.unscaledTime;
            while (IsWaitingCursorConditionActive())
            {
                Texture2D[] frames = s_cursorLockingArrayStaticField();
                if (frames == null || frames.Length == 0)
                {
                    return;
                }

                if (Time.unscaledTime - startUnscaled >= WaitingCursorGraceSeconds)
                {
                    break;
                }

                await Task.Yield();
            }

            if (!IsWaitingCursorConditionActive())
            {
                return;
            }

            int idx = 0;
            while (IsWaitingCursorConditionActive())
            {
                Texture2D[] frames = s_cursorLockingArrayStaticField();
                if (frames == null || frames.Length == 0)
                {
                    break;
                }

                if (idx >= frames.Length) idx = 0;
                Vector2 hotspot = s_cursorPointVectorStaticField();
                Cursor.SetCursor(frames[idx], hotspot, CursorMode.Auto);
                switchedCursor = true;
                idx++;
                await Task.Delay(33);
            }
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(RunWaitingCursorWithGraceAsync), ex);
        }
        finally
        {
            if (switchedCursor)
            {
                try
                {
                    Cursor.SetCursor(s_cursorDefaultStaticField(), s_cursorPointVectorStaticField(), CursorMode.Auto);
                }
                catch
                {
                    // 忽略退出期光标恢复异常
                }
            }
            Interlocked.Exchange(ref s_waitingCursorLoopActive, 0);
        }
    }

    // ── 5. HttpGameClient 命令收发后台线程化实现 ─────────────────────────────────────

    private readonly struct HttpOffloadResult
    {
        public readonly bool TransportFailed;
        public readonly Exception TransportException;
        public readonly HttpStatusCode StatusCode;
        public readonly bool IsSuccessStatusCode;
        public readonly string CapturedSessionId;
        public readonly long? CapturedRequestId;
        public readonly int BodyLength;
        public readonly INetMessage NetMessage;

        public HttpOffloadResult(
            bool transportFailed,
            Exception transportException,
            HttpStatusCode statusCode,
            bool isSuccessStatusCode,
            string capturedSessionId,
            long? capturedRequestId,
            int bodyLength,
            INetMessage netMessage)
        {
            TransportFailed = transportFailed;
            TransportException = transportException;
            StatusCode = statusCode;
            IsSuccessStatusCode = isSuccessStatusCode;
            CapturedSessionId = capturedSessionId;
            CapturedRequestId = capturedRequestId;
            BodyLength = bodyLength;
            NetMessage = netMessage;
        }
    }

    private static bool HttpSendInitializeRunPrefix(
        HttpGameClient __instance,
        EPlayMode playmode,
        EHero selectedHero,
        Guid? tournamentSessionId,
        Guid? gameModeId,
        ref Task<Result<INetMessage>> __result)
    {
        s_httpSessionIdField(__instance) = null;
        s_httpRequestIdField(__instance) = 0L;
        var cmd = new InitializeRunCommand
        {
            PlayMode = playmode,
            SelectedHero = selectedHero,
            TournamentSessionId = tournamentSessionId,
            GameModeId = gameModeId
        };
        s_httpLastInitCmdField(__instance) = cmd;
        __result = SendCommandOffloadAsync(__instance, "/sessions", cmd, nameof(InitializeRunCommand), requiresSessionId: false, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpReestablishSessionPrefix(HttpGameClient __instance, ref Task<Result<INetMessage>> __result)
    {
        InitializeRunCommand lastInit = s_httpLastInitCmdField(__instance);
        if (lastInit == null)
        {
            __result = Task.FromResult<Result<INetMessage>>(new Exception("Cannot re-establish session because the initialize-run command is unavailable."));
            return false;
        }
        InvokeHttpLogger(__instance, "[HttpGameClient] Re-establishing session via /sessions");
        __result = SendCommandOffloadAsync(__instance, "/sessions", lastInit, nameof(InitializeRunCommand), requiresSessionId: false, enableSessionRecovery: false, recoverableTransportFailure: true);
        return false;
    }

    private static bool HttpSendSelectItemPrefix(HttpGameClient __instance, InstanceId instanceId, List<EContainerSocketId> desiredSockets, EInventorySection targetSection, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new SelectItemCommand { InstanceId = instanceId, Section = targetSection, TargetSockets = desiredSockets ?? new List<EContainerSocketId>() };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(SelectItemCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendMoveItemPrefix(HttpGameClient __instance, InstanceId instanceId, List<EContainerSocketId> desiredSockets, EInventorySection targetSection, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new MoveItemCommand { InstanceId = instanceId, Section = targetSection, TargetSockets = desiredSockets ?? new List<EContainerSocketId>() };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(MoveItemCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendSelectSkillPrefix(HttpGameClient __instance, InstanceId id, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new SelectSkillCommand { InstanceId = id };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(SelectSkillCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendSelectEncounterPrefix(HttpGameClient __instance, InstanceId id, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new SelectEncounterCommand { InstanceId = id };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(SelectEncounterCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendReRollSelectionPrefix(HttpGameClient __instance, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new RerollCommand();
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(RerollCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendExitCurrentStatePrefix(HttpGameClient __instance, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new ExitCurrentStateCommand();
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(ExitCurrentStateCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendSellCardPrefix(HttpGameClient __instance, InstanceId cardId, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new SellCardCommand { InstanceId = cardId };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(SellCardCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendCommitToPedestalPrefix(HttpGameClient __instance, InstanceId cardId, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new CommitToPedestalCommand { InstanceId = cardId };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(CommitToPedestalCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendAbandonRunPrefix(HttpGameClient __instance, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new AbandonRunCommand();
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(AbandonRunCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static bool HttpSendCheatPrefix(HttpGameClient __instance, List<string> args, ref Task<Result<INetMessage>> __result)
    {
        var cmd = new CheatCommand { Args = args };
        __result = SendCommandOffloadAsync(__instance, "/commands", cmd, nameof(CheatCommand), requiresSessionId: true, enableSessionRecovery: true, recoverableTransportFailure: false);
        return false;
    }

    private static TimeSpan ResolveHttpTimeoutMainThread(string endpoint, bool requiresSessionId)
    {
        try
        {
            if (Services.TryGet<ServersHealthService>(out ServersHealthService health) && health?.CurrentSnapshot?.ClientTimeouts != null)
            {
                TimeSpan? configured = (requiresSessionId && endpoint == "/commands")
                    ? health.CurrentSnapshot.ClientTimeouts.InRunCommandTimeout
                    : health.CurrentSnapshot.ClientTimeouts.DefaultRequestTimeout;
                if (configured.HasValue && configured.Value > TimeSpan.Zero)
                {
                    return configured.Value;
                }
            }
        }
        catch
        {
            // 回退默认 60s
        }
        return s_httpDefaultTimeoutFallback;
    }

    private static async Task<Result<INetMessage>> SendCommandOffloadAsync(
        HttpGameClient client,
        string endpoint,
        INetCommand command,
        string commandTypeName,
        bool requiresSessionId,
        bool enableSessionRecovery,
        bool recoverableTransportFailure)
    {
        // 所有 Unity 主线程检查均在进入后台线程池之前完成
        bool treatTransportFailuresAsRecoverable = recoverableTransportFailure | requiresSessionId;
        DateTime startTime = DateTime.UtcNow;

        if (!client.IsInitialized)
        {
            Exception ex = new Exception("HttpGameClient is not initialized");
            LogHttpCommandCompletion(client, commandTypeName, endpoint, "not-sent", DateTime.UtcNow - startTime, "failed", ex.Message);
            return ex;
        }

        string sessionId = s_httpSessionIdField(client);
        if (requiresSessionId && string.IsNullOrWhiteSpace(sessionId))
        {
            Exception ex = new Exception("Session id is missing. Initialize run before sending commands.");
            LogHttpCommandCompletion(client, commandTypeName, endpoint, "not-sent", DateTime.UtcNow - startTime, "failed", ex.Message);
            return ex;
        }

        if (treatTransportFailuresAsRecoverable && s_httpIsInternetAvailableDelegate != null && !s_httpIsInternetAvailableDelegate())
        {
            var ex = new RecoverableConnectionException(endpoint, RecoverableConnectionFailureKind.Offline, endpoint + " failed: Request skipped because internet is not reachable.", null);
            LogHttpCommandCompletion(client, commandTypeName, endpoint, "offline", DateTime.UtcNow - startTime, "failed", ex.Message);
            return ex;
        }

        HttpClient httpClient = s_httpClientField(client);
        string fullUrl = s_httpBaseUrlField(client) + endpoint;
        long requestIdSnapshot = s_httpRequestIdField(client);
        TimeSpan timeout = ResolveHttpTimeoutMainThread(endpoint, requiresSessionId);

        // 将 MessagePack 序列化 + HTTP 收发 + ReadAsByteArray + MessagePack 反序列化全部卸载到后台线程池
        // 外层 await 不加 ConfigureAwait(false)，确保回到 Unity 主线程再触发状态写入与回调事件
        HttpOffloadResult offload = await Task.Run(async () =>
        {
            try
            {
                byte[] payload = MessagePackSerializer.Serialize(command, MessagePackConfig.Options, CancellationToken.None);
                using var content = new ByteArrayContent(payload);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/msgpack");

                using var request = new HttpRequestMessage(HttpMethod.Post, fullUrl)
                {
                    Content = content
                };
                if (requiresSessionId)
                {
                    request.Headers.Add("sid", sessionId);
                    request.Headers.Add("rid", requestIdSnapshot.ToString());
                }

                using var timeoutCts = new CancellationTokenSource(timeout);
                using HttpResponseMessage response = await httpClient.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);

                string capSid = null;
                if (endpoint == "/sessions" && response.Headers.TryGetValues("sid", out var sidValues))
                {
                    foreach (string s in sidValues)
                    {
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            capSid = s;
                            break;
                        }
                    }
                }

                long? capRid = null;
                if (response.Headers.TryGetValues("rid", out var ridValues))
                {
                    foreach (string r in ridValues)
                    {
                        if (long.TryParse(r, out long parsed))
                        {
                            capRid = parsed;
                            break;
                        }
                    }
                }

                if (response.Headers.TryGetValues("X-GameData-ETag", out var gdEtagValues))
                {
                    foreach (string gd in gdEtagValues)
                    {
                        if (!string.IsNullOrWhiteSpace(gd))
                        {
                            global::BazaarLauncher.Core.ModContentSyncClient.Instance?.ObserveGameDataEtag(gd, endpoint);
                            break;
                        }
                    }
                }

                if (!response.IsSuccessStatusCode)
                {
                    return new HttpOffloadResult(false, null, response.StatusCode, false, capSid, capRid, 0, null);
                }

                byte[] bodyBytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                INetMessage decoded = (bodyBytes != null && bodyBytes.Length > 0)
                    ? MessagePackSerializer.Deserialize<INetMessage>(bodyBytes, MessagePackConfig.Options)
                    : null;

                return new HttpOffloadResult(false, null, response.StatusCode, true, capSid, capRid, bodyBytes?.Length ?? 0, decoded);
            }
            catch (Exception ex)
            {
                return new HttpOffloadResult(true, ex, default, false, null, null, 0, null);
            }
        });

        TimeSpan elapsed = DateTime.UtcNow - startTime;

        if (offload.TransportFailed)
        {
            Exception ex = offload.TransportException;
            if (ex is TaskCanceledException)
            {
                if (treatTransportFailuresAsRecoverable)
                {
                    var recEx = new RecoverableConnectionException(endpoint, RecoverableConnectionFailureKind.Timeout, endpoint + " failed: Request timed out while waiting for the server.", null);
                    LogHttpCommandCompletion(client, commandTypeName, endpoint, "timeout", elapsed, "failed", recEx.Message);
                    return recEx;
                }
                string msg = endpoint + " failed: " + ex.Message;
                LogHttpCommandCompletion(client, commandTypeName, endpoint, "timeout", elapsed, "failed", msg);
                return new Exception(msg);
            }

            if (ex is HttpRequestException)
            {
                if (treatTransportFailuresAsRecoverable)
                {
                    var recEx = new RecoverableConnectionException(endpoint, RecoverableConnectionFailureKind.Transport, endpoint + " failed: " + ex.Message, null);
                    LogHttpCommandCompletion(client, commandTypeName, endpoint, "transport-error", elapsed, "failed", recEx.Message);
                    return recEx;
                }
                string msg = endpoint + " failed: " + ex.Message;
                LogHttpCommandCompletion(client, commandTypeName, endpoint, "transport-error", elapsed, "failed", msg);
                InvokeHttpConnectionFailed(client, msg);
                return new Exception(msg);
            }

            string errMsg = endpoint + " failed: " + (ex?.Message ?? "Unknown error");
            LogHttpCommandCompletion(client, commandTypeName, endpoint, "no-response", elapsed, "failed", errMsg);
            return new Exception(errMsg);
        }

        string responseStatus = $"{(int)offload.StatusCode} {offload.StatusCode}";
        bool canReestablish = requiresSessionId && s_httpLastInitCmdField(client) != null;

        if ((offload.StatusCode == HttpStatusCode.Gone || offload.StatusCode == HttpStatusCode.Conflict)
            && canReestablish && enableSessionRecovery)
        {
            var ex = new SessionReestablishRequiredException(endpoint, offload.StatusCode);
            LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "failed", ex.Message);
            return ex;
        }

        if (offload.StatusCode == HttpStatusCode.InternalServerError && endpoint == "/sessions")
        {
            const string msg = "Server failed to create session (HTTP 500)";
            LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "failed", msg);
            return new SessionCreationException(msg);
        }

        if (!offload.IsSuccessStatusCode)
        {
            string httpText = $"HTTP {(int)offload.StatusCode} {offload.StatusCode}";
            LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "failed", httpText);
            string userMsg = s_httpCreateUserFacingErrorDelegate != null
                ? s_httpCreateUserFacingErrorDelegate(endpoint, offload.StatusCode)
                : httpText;
            bool returnToMenu = s_httpShouldReturnToMainMenuDelegate != null
                ? s_httpShouldReturnToMainMenuDelegate(endpoint, offload.StatusCode)
                : ((endpoint == "/sessions" && offload.StatusCode == HttpStatusCode.NotFound)
                    || offload.StatusCode == HttpStatusCode.Unauthorized
                    || offload.StatusCode == HttpStatusCode.Forbidden);
            return new UserFacingHttpException(endpoint, offload.StatusCode, httpText, userMsg, returnToMenu);
        }

        if (endpoint == "/sessions")
        {
            if (string.IsNullOrWhiteSpace(offload.CapturedSessionId))
            {
                const string missingSid = "Session initialization failed: /sessions response missing sid header";
                LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "failed", missingSid);
                return new Exception(missingSid);
            }
            s_httpSessionIdField(client) = offload.CapturedSessionId;
        }

        if (offload.CapturedRequestId.HasValue)
        {
            s_httpRequestIdField(client) = offload.CapturedRequestId.Value;
        }

        if (offload.NetMessage == null)
        {
            string emptyMsg = $"Empty or unrecognized response body ({offload.BodyLength} bytes)";
            LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "failed", emptyMsg);
            return new Exception(emptyMsg);
        }

        LogHttpCommandCompletion(client, commandTypeName, endpoint, responseStatus, elapsed, "success");
        return Result<INetMessage>.Ok(offload.NetMessage);
    }

    private static void InvokeHttpLogger(HttpGameClient client, string message)
    {
        s_httpLoggerEventField?.Invoke(client)?.Invoke(client, message);
    }

    private static void InvokeHttpConnectionFailed(HttpGameClient client, string message)
    {
        s_httpConnFailedEventField?.Invoke(client)?.Invoke(client, message);
    }

    private static void LogHttpCommandCompletion(
        HttpGameClient client,
        string cmdTypeName,
        string endpoint,
        string status,
        TimeSpan elapsed,
        string result,
        string detail = null)
    {
        EventHandler<string> logger = s_httpLoggerEventField?.Invoke(client);
        if (logger == null) return;

        string detailSuffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : (", detail=" + detail);
        long reqId = s_httpRequestIdField(client);
        logger.Invoke(client, $"[HttpGameClient] Command completed: type={cmdTypeName}, requestId={reqId}, status={status}, durationMs={(int)elapsed.TotalMilliseconds}, result={result}, endpoint={endpoint}{detailSuffix}");
    }
}
