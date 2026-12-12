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
        public readonly string DbPath;
        public readonly HashSet<Guid> MissingIds = new();
        public int WarmupStarted;
        public volatile Dictionary<Guid, ITCard> WarmedFullMap;

        public CardDbState(string dbPath)
        {
            DbPath = dbPath;
        }
    }

    private static AccessTools.FieldRef<JsonGameDataManager, string> s_jsonDbPathField;
    private static AccessTools.FieldRef<JsonGameDataManager, int> s_jsonTotalCardCountField;
    private static AccessTools.FieldRef<JsonGameDataManager, Dictionary<Guid, ITCard>> s_jsonCardsDictField;
    private static readonly ConditionalWeakTable<JsonGameDataManager, CardDbState> s_cardDbStates = new();
    private static readonly List<WeakReference<CardDbState>> s_trackedCardDbStates = new();
    private static readonly object s_trackedCardDbLock = new();
    // 读写锁严格协调 GameData.db 的短生命周期只读连接与 DataDownloader.UnzipFile 覆写，彻底杜绝 Windows Sharing violation
    private static readonly ReaderWriterLockSlim s_gameDataDbRwLock = new(LockRecursionPolicy.NoRecursion);
    private static long s_gameDataDbGeneration;
    private static CancellationTokenSource s_dataWarmupCts;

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

        PatchMethodSafe(
            AccessTools.Method(typeof(DataDownloader), "UnzipFile", new[] { typeof(string) }),
            prefix: AccessTools.Method(typeof(VanillaRuntimeHotpathPatches), nameof(DataDownloaderUnzipFilePrefix)),
            label: "Data.DataDownloader.UnzipFile.Safe");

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

        lock (s_trackedCardDbLock)
        {
            for (int i = 0; i < s_trackedCardDbStates.Count; i++)
            {
                if (s_trackedCardDbStates[i].TryGetTarget(out CardDbState st))
                {
                    lock (st.SyncRoot)
                    {
                        st.MissingIds.Clear();
                        st.WarmedFullMap = null;
                        Volatile.Write(ref st.WarmupStarted, 0);
                    }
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
        state = new CardDbState(dbPath);
        s_cardDbStates.Add(mgr, state);
        lock (s_trackedCardDbLock)
        {
            s_trackedCardDbStates.Add(new WeakReference<CardDbState>(state));
        }
        return state;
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

                lock (st.SyncRoot)
                {
                    st.MissingIds.Clear();
                    st.WarmedFullMap = null;
                    Volatile.Write(ref st.WarmupStarted, 0);
                }
            }
        }
    }

    /// <summary>
    /// 供测试与内部验证复用的 GameData 压缩包安全解压入口：
    /// 1) 持写锁等待任何瞬时只读 SQLite 连接退出，避免 Windows Sharing violation；
    /// 2) 若目标文件均已存在且字节数与时间戳与压缩包条目一致（典型 304 场景），跳过 45MB 无效覆写；
    /// 3) 真正覆写时带短重试（应对杀软瞬时扫描）并递增代际版本号，淘汰旧预热缓存。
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
            if (AreZipEntriesAlreadyExtractedUpToDate(zipPath, directoryName))
            {
                return false;
            }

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

    private static bool AreZipEntriesAlreadyExtractedUpToDate(string zipPath, string destinationDirectory)
    {
        try
        {
            string fullDestRoot = Path.GetFullPath(destinationDirectory);
            if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullDestRoot += Path.DirectorySeparatorChar;
            }

            using ZipArchive archive = ZipFile.OpenRead(zipPath);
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
                string destPath = Path.GetFullPath(Path.Combine(destinationDirectory, entry.FullName));
                if (!destPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!File.Exists(destPath))
                {
                    return false;
                }

                var fi = new FileInfo(destPath);
                if (fi.Length <= 0 || fi.Length != entry.Length)
                {
                    return false;
                }

                // ZIP DOS 时间戳精度为 2 秒，留 2.5 秒容差防止文件系统粒度抖动
                double diffSeconds = Math.Abs((fi.LastWriteTimeUtc - entry.LastWriteTime.UtcDateTime).TotalSeconds);
                if (diffSeconds > 2.5)
                {
                    return false;
                }
            }

            return fileEntryCount > 0;
        }
        catch
        {
            return false;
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

    private static void JsonGameDataCreatePostfix(JsonGameDataManager __result)
    {
        try
        {
            if (__result == null) return;
            CardDbState state = GetOrCreateCardDbState(__result);
            StartCardDbWarmupIfNeeded(state);
        }
        catch (Exception ex)
        {
            LogHookErrorThrottled(nameof(JsonGameDataCreatePostfix), ex);
        }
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

                if (TrySynthesizeVirtualHextechCard(__instance, state, id, cards, warmed, out ITCard virtualHit))
                {
                    __result = virtualHit;
                    return false;
                }

                __result = null;
                return false;
            }

            // 预热尚未完成前：先查负缓存（防止 Mod 卡重复开库空查），绝不与 s_gameDataDbRwLock 嵌套持锁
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
                if (TrySynthesizeVirtualHextechCard(__instance, state, id, cards, null, out ITCard virtualSqlHit))
                {
                    __result = virtualSqlHit;
                    return false;
                }
                if (!IsRfc4122UuidV5(id) && Interlocked.Read(ref s_gameDataDbGeneration) == genAtRead)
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

    private static readonly byte[] s_virtualHextechProtoBlobLock = Array.Empty<byte>();
    private static volatile byte[] s_virtualHextechProtoSkillBlob;


    private static bool IsRfc4122UuidV5(Guid id)
    {
        byte[] b = id.ToByteArray();
        // .NET Guid layout: byte[7] high nibble is version (5); byte[8] top 2 bits are RFC4122 variant (0b10xxxxxx)
        return ((b[7] >> 4) & 0x0F) == 5 && (b[8] & 0xC0) == 0x80;
    }

    private static bool TrySynthesizeVirtualHextechCard(
        JsonGameDataManager instance,
        CardDbState state,
        Guid id,
        Dictionary<Guid, ITCard> cards,
        Dictionary<Guid, ITCard> warmed,
        out ITCard virtualCard)
    {
        virtualCard = null;
        if (!BazaarLauncher.Core.ModContentSyncClient.TryGetVirtualHextechItem(id, out _) && !IsRfc4122UuidV5(id))
        {
            return false;
        }

        try
        {
            byte[] protoBlob = s_virtualHextechProtoSkillBlob;
            if (protoBlob == null && state != null && !string.IsNullOrEmpty(state.DbPath) && File.Exists(state.DbPath))
            {
                s_gameDataDbRwLock.EnterReadLock();
                try
                {
                    if (File.Exists(state.DbPath))
                    {
                        using var conn = new SQLiteConnection(state.DbPath, SQLiteOpenFlags.ReadOnly);
                        var skillRows = conn.Query<CardBlobRow>("SELECT Data FROM cards WHERE Data LIKE '%\"Type\":\"Skill\"%' LIMIT 1", Array.Empty<object>());
                        if (skillRows != null && skillRows.Count > 0 && skillRows[0].Data != null && skillRows[0].Data.Length > 0)
                        {
                            protoBlob = skillRows[0].Data;
                            s_virtualHextechProtoSkillBlob = protoBlob;
                        }
                    }
                }
                finally
                {
                    s_gameDataDbRwLock.ExitReadLock();
                }
            }

            ITCard cloned = null;
            if (protoBlob != null)
            {
                cloned = DeserializeCardBlob(ThreadCardSerializer, protoBlob);
            }
            else if (warmed != null)
            {
                foreach (var kv in warmed)
                {
                    if (kv.Value != null && kv.Value.Type == ECardType.Skill)
                    {
                        using var sw = new StringWriter();
                        ThreadCardSerializer.Serialize(sw, kv.Value);
                        cloned = DeserializeCardBlob(ThreadCardSerializer, Encoding.UTF8.GetBytes(sw.ToString()));
                        break;
                    }
                }
            }

            if (cloned == null)
            {
                return false;
            }

            for (Type t = cloned.GetType(); t != null; t = t.BaseType)
            {
                var prop = t.GetProperty("Id", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(cloned, id);
                    break;
                }
                var backing = t.GetField("<Id>k__BackingField", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
                if (backing != null)
                {
                    backing.SetValue(cloned, id);
                    break;
                }
            }

            if (cards != null)
            {
                cards[id] = cloned;
            }
            virtualCard = cloned;
            return true;
        }
        catch (Exception ex)
        {
            LogWarnOnce("VirtualHextechSynth_" + id.ToString("N"), $"Synthesize virtual hextech card {id} failed: {ex.Message}");
            return false;
        }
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
