using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarServer.Mods;
using Microsoft.Data.Sqlite;
using CoreMonsterTemplate = BazaarCore.Models.MonsterTemplate;

namespace BazaarServer.Data;

/// <summary>
/// 动态 /GameData.db.zip 原子构建产物元数据。
/// </summary>
public sealed record DynamicGameDataOverlayArtifact(
    string ZipFilePath,
    string Etag,
    string BareSha256,
    string CacheKeyHash,
    int InjectedHextechCount,
    int InjectedModCardCount,
    int InjectedModMonsterCount,
    bool PatchedFarmFreshArtKey,
    DateTimeOffset EntryLastWriteTimeUtc);

/// <summary>
/// 零借壳动态 /GameData.db.zip 原子构建与缓存服务：
/// 1. 基于只读基线 GameData.db 复制至 stateDir/dynamic_gamedata/ 临时库，在单事务内一次性注入：
///    (a) 全部 93 枚原生独立海克斯 TCardSkill；
///    (b) 全部已发现合法本地 Mod（含按局/按房启用的 Mod）与全部社区 Mod 的自定义卡/技能/事件/步骤/野怪（同时写 cards 与 monsters 两表，绝不写入任何原位 Patch）；
///    (c) 原位修复 4101c951-4439-4593-89c1-a01046ebbf8e（Farm Fresh Ingredients）的 ArtKey 为 Reward_DarkwaterAnglerfish.png（保留真实 Id 与全部文案/能力）；
/// 2. 执行 PRAGMA journal_mode=DELETE 并通过 SqliteConnection.ClearPool 彻底释放 Windows 文件句柄后，
///    打包为确定性 DOS 2 秒对齐时间戳的 GameData-overlay-&lt;hash16&gt;.db.zip（原子 rename，保留最近 4 份），计算稳定 SHA-256 ETag。
/// </summary>
public sealed class DynamicGameDataOverlayBuilder
{
    public const string CacheSubdirectoryName = "dynamic_gamedata";
    public const int MaxRetainedCacheFiles = 4;
    private const string SchemaFingerprintTag = "bazaar-gamedata-overlay:v2";

    private static readonly object StaticBuildLock = new();

    private static readonly JsonSerializerOptions PatchJsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Lazy<string> HextechCatalogFingerprint = new(ComputeHextechCatalogFingerprint);

    private readonly object _instanceLock = new();
    private readonly string _baseGameDataDbPath;
    private readonly string _cacheDir;
    private readonly ServerModHost _modHost;

    private volatile string _cachedInputFingerprint = string.Empty;
    private volatile DynamicGameDataOverlayArtifact? _cachedArtifact;
    private int _backgroundWarmupRunning;

    public DynamicGameDataOverlayBuilder(
        string baseGameDataDbPath,
        string stateDir,
        ServerModHost modHost)
    {
        ArgumentNullException.ThrowIfNull(modHost);
        _baseGameDataDbPath = string.IsNullOrWhiteSpace(baseGameDataDbPath)
            ? string.Empty
            : Path.GetFullPath(baseGameDataDbPath);
        _cacheDir = Path.Combine(Path.GetFullPath(stateDir), CacheSubdirectoryName);
        _modHost = modHost;
        _modHost.KnownModContentChanged += Invalidate;
    }

    public string BaseGameDataDbPath => _baseGameDataDbPath;
    public string CacheDirectory => _cacheDir;

    /// <summary>当前生效的强引号 SHA-256 ETag（格式 "\"&lt;64位小写hex&gt;\""）；基线 GameData.db 不存在时返回空串。</summary>
    public string CurrentEtag => EnsureLatest()?.Etag ?? string.Empty;

    /// <summary>当前生效的 64 位小写 SHA-256 哈希；基线 GameData.db 不存在时返回空串。</summary>
    public string CurrentBareSha256 => EnsureLatest()?.BareSha256 ?? string.Empty;

    /// <summary>
    /// 面向 /healthz 等短超时探针的零阻塞 O(1) ETag 查询入口：
    /// 命中有效内存缓存立即返回当前 ETag（&lt;0.1ms）；未命中或 Mod 指纹已过期时以 Interlocked 防重入派发单次后台构建并立即返回空串，绝不阻塞健康检查。
    /// </summary>
    public string TryGetCachedEtagOrTriggerWarmup()
    {
        if (string.IsNullOrEmpty(_baseGameDataDbPath))
            return string.Empty;

        string currentModFp = _modHost.AllKnownModContentFingerprint;
        var existing = _cachedArtifact;
        if (existing != null
            && string.Equals(_cachedInputFingerprint, currentModFp, StringComparison.Ordinal)
            && File.Exists(existing.ZipFilePath))
        {
            return existing.Etag;
        }

        if (Interlocked.CompareExchange(ref _backgroundWarmupRunning, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    EnsureLatest();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[DynamicGameData][WARN] 后台预热动态 GameData.db.zip 失败: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref _backgroundWarmupRunning, 0);
                }
            });
        }

        return string.Empty;
    }

    /// <summary>主动失效内存缓存（Mod 热重载或社区库变动后自动触发）。</summary>
    public void Invalidate()
    {
        _cachedInputFingerprint = string.Empty;
        _cachedArtifact = null;
    }

    /// <summary>
    /// 确保按当前全量已知本地 Mod + 社区 Mod + 93 枚海克斯指纹构建（或 O(1) 复用缓存）最新动态 GameData.db.zip。
    /// 若基线 GameData.db 不存在则返回 null（供上层中间件平滑回退静态托管）。
    /// </summary>
    public DynamicGameDataOverlayArtifact? EnsureLatest()
    {
        if (string.IsNullOrEmpty(_baseGameDataDbPath) || !File.Exists(_baseGameDataDbPath))
            return null;

        string currentModFp = _modHost.AllKnownModContentFingerprint;
        var existing = _cachedArtifact;
        if (existing != null
            && string.Equals(_cachedInputFingerprint, currentModFp, StringComparison.Ordinal)
            && File.Exists(existing.ZipFilePath))
        {
            return existing;
        }

        lock (_instanceLock)
        {
            currentModFp = _modHost.AllKnownModContentFingerprint;
            existing = _cachedArtifact;
            if (existing != null
                && string.Equals(_cachedInputFingerprint, currentModFp, StringComparison.Ordinal)
                && File.Exists(existing.ZipFilePath))
            {
                return existing;
            }

            var allKnownPackages = _modHost.GetAllKnownPackagesSnapshot();
            var artifact = EnsureBuiltOverlayZip(
                _baseGameDataDbPath,
                _cacheDir,
                allKnownPackages,
                baseRepo: _modHost.BaseRepository,
                localization: _modHost.BaseRepository.Localization);

            _cachedArtifact = artifact;
            _cachedInputFingerprint = currentModFp;
            return artifact;
        }
    }

    /// <summary>
    /// 静态确定性动态 GameData.db.zip 构建入口（可供服务端与单元测试直接驱动，无需启动完整 WebApplication）。
    /// </summary>
    public static DynamicGameDataOverlayArtifact EnsureBuiltOverlayZip(
        string baseGameDataDbPath,
        string cacheDir,
        IReadOnlyList<ModPackage>? candidatePackages,
        GameDataRepository? baseRepo = null,
        ILocalizationStore? localization = null,
        string? extraFingerprintSalt = null)
    {
        if (string.IsNullOrWhiteSpace(baseGameDataDbPath) || !File.Exists(baseGameDataDbPath))
            throw new FileNotFoundException($"找不到基线只读 GameData.db：'{baseGameDataDbPath}'。", baseGameDataDbPath);

        string fullBaseDb = Path.GetFullPath(baseGameDataDbPath);
        string fullCacheDir = Path.GetFullPath(cacheDir);
        Directory.CreateDirectory(fullCacheDir);

        var orderedPackages = NormalizeOrderedPackages(candidatePackages);
        string baseDbSha256 = ComputeFileSha256Hex(fullBaseDb);
        string packagesFingerprint = ComputePackagesFingerprint(orderedPackages);

        string keyRaw = $"{SchemaFingerprintTag}|{baseDbSha256}|{HextechCatalogFingerprint.Value}|{packagesFingerprint}|{extraFingerprintSalt ?? string.Empty}";
        byte[] keyHashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(keyRaw));
        string keyHash16 = Convert.ToHexString(keyHashBytes, 0, 8).ToLowerInvariant();
        DateTimeOffset entryTimestampUtc = ComputeDeterministicDosTimestampUtc(keyHashBytes);

        string outZipPath = Path.Combine(fullCacheDir, $"GameData-overlay-{keyHash16}.db.zip");

        lock (StaticBuildLock)
        {
            if (File.Exists(outZipPath) && new FileInfo(outZipPath).Length > 0)
            {
                string cachedSha = ComputeFileSha256Hex(outZipPath);
                var (modCardEst, modMonEst) = EstimateModInjectionCounts(orderedPackages, baseRepo);
                return new DynamicGameDataOverlayArtifact(
                    ZipFilePath: outZipPath,
                    Etag: $"\"{cachedSha}\"",
                    BareSha256: cachedSha,
                    CacheKeyHash: keyHash16,
                    InjectedHextechCount: HextechAugmentCatalog.All.Count,
                    InjectedModCardCount: modCardEst,
                    InjectedModMonsterCount: modMonEst,
                    PatchedFarmFreshArtKey: true,
                    EntryLastWriteTimeUtc: entryTimestampUtc);
            }

            string uniqueSuffix = Guid.NewGuid().ToString("N");
            string tmpDbPath = Path.Combine(fullCacheDir, $".tmp-gamedata-{keyHash16}-{uniqueSuffix}.db");
            string tmpZipPath = Path.Combine(fullCacheDir, $".tmp-gamedata-{keyHash16}-{uniqueSuffix}.db.zip");

            try
            {
                File.Copy(fullBaseDb, tmpDbPath, overwrite: true);

                int injectedHextechCount;
                int injectedModCardCount;
                int injectedModMonsterCount;
                bool patchedFarmFresh;

                var csb = new SqliteConnectionStringBuilder
                {
                    DataSource = tmpDbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false,
                };

                using (var conn = new SqliteConnection(csb.ToString()))
                {
                    conn.Open();
                    try
                    {
                        var (vanillaCardIds, vanillaMonsterIds) = ResolveVanillaIdSets(conn, baseRepo);
                        var (cardsToInject, monstersToInject, hexCount, modCardCount, modMonCount) =
                            BuildInjectionPayloads(orderedPackages, vanillaCardIds, vanillaMonsterIds, localization ?? baseRepo?.Localization);

                        injectedHextechCount = hexCount;
                        injectedModCardCount = modCardCount;
                        injectedModMonsterCount = modMonCount;

                        using (var pragma = conn.CreateCommand())
                        {
                            pragma.CommandText = "PRAGMA journal_mode=MEMORY; PRAGMA synchronous=OFF;";
                            pragma.ExecuteNonQuery();
                        }

                        using (var tx = conn.BeginTransaction())
                        {
                            // 1. 写入全部 93 枚海克斯 + 全部已发现本地/社区 Mod 独立自定义卡（按 GUID 升序保证 SQLite B-Tree 布局确定性）
                            using (var cardCmd = conn.CreateCommand())
                            {
                                cardCmd.Transaction = tx;
                                cardCmd.CommandText = "INSERT OR REPLACE INTO cards(Id, Data) VALUES ($id, $data)";
                                var pId = cardCmd.CreateParameter();
                                pId.ParameterName = "$id";
                                pId.SqliteType = SqliteType.Text;
                                var pData = cardCmd.CreateParameter();
                                pData.ParameterName = "$data";
                                pData.SqliteType = SqliteType.Blob;
                                cardCmd.Parameters.Add(pId);
                                cardCmd.Parameters.Add(pData);

                                foreach (var kv in cardsToInject.OrderBy(x => x.Key, StringComparer.Ordinal))
                                {
                                    pId.Value = kv.Key;
                                    pData.Value = kv.Value;
                                    cardCmd.ExecuteNonQuery();
                                }
                            }

                            // 2. 同步写入全部自定义野怪到 monsters 表（供原版 GetMonsterById 原生读取 3D XP 条与野怪悬停面板）
                            if (monstersToInject.Count > 0)
                            {
                                using var monCmd = conn.CreateCommand();
                                monCmd.Transaction = tx;
                                monCmd.CommandText = "INSERT OR REPLACE INTO monsters(Id, Data) VALUES ($id, $data)";
                                var pId = monCmd.CreateParameter();
                                pId.ParameterName = "$id";
                                pId.SqliteType = SqliteType.Text;
                                var pData = monCmd.CreateParameter();
                                pData.ParameterName = "$data";
                                pData.SqliteType = SqliteType.Blob;
                                monCmd.Parameters.Add(pId);
                                monCmd.Parameters.Add(pData);

                                foreach (var kv in monstersToInject.OrderBy(x => x.Key, StringComparer.Ordinal))
                                {
                                    pId.Value = kv.Key;
                                    pData.Value = kv.Value;
                                    monCmd.ExecuteNonQuery();
                                }
                            }

                            // 3. 原位修复 4101c951-4439-4593-89c1-a01046ebbf8e（Farm Fresh Ingredients）仅修改 ArtKey，保留真实 Id 与全部文案/能力
                            patchedFarmFresh = PatchFarmFreshIngredientsArtKey(conn, tx);

                            tx.Commit();
                        }

                        using (var seal = conn.CreateCommand())
                        {
                            seal.CommandText = "PRAGMA journal_mode=DELETE;";
                            seal.ExecuteNonQuery();
                        }
                    }
                    finally
                    {
                        conn.Close();
                        SqliteConnection.ClearPool(conn);
                    }
                }

                // 打包确定性 DOS 2s 对齐时间戳的 GameData.db.zip（Fastest 压缩在 ARM64 安卓上提速 3-4 倍且 100% 确定性字节一致）
                using (var fsOut = new FileStream(tmpZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var archive = new ZipArchive(fsOut, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
                {
                    var entry = archive.CreateEntry("GameData.db", CompressionLevel.Fastest);
                    entry.LastWriteTime = entryTimestampUtc;
                    using var entryStream = entry.Open();
                    using var fsDb = new FileStream(tmpDbPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    fsDb.CopyTo(entryStream);
                }

                File.Move(tmpZipPath, outZipPath, overwrite: true);
                PruneOldCacheFiles(fullCacheDir, outZipPath);

                string zipSha256 = ComputeFileSha256Hex(outZipPath);
                return new DynamicGameDataOverlayArtifact(
                    ZipFilePath: outZipPath,
                    Etag: $"\"{zipSha256}\"",
                    BareSha256: zipSha256,
                    CacheKeyHash: keyHash16,
                    InjectedHextechCount: injectedHextechCount,
                    InjectedModCardCount: injectedModCardCount,
                    InjectedModMonsterCount: injectedModMonsterCount,
                    PatchedFarmFreshArtKey: patchedFarmFresh,
                    EntryLastWriteTimeUtc: entryTimestampUtc);
            }
            finally
            {
                TryDeleteFileQuietly(tmpDbPath);
                TryDeleteFileQuietly(tmpDbPath + "-wal");
                TryDeleteFileQuietly(tmpDbPath + "-shm");
                TryDeleteFileQuietly(tmpDbPath + "-journal");
                TryDeleteFileQuietly(tmpZipPath);
            }
        }
    }

    /// <summary>从 keyHash 确定性派生 DOS ZIP 2 秒对齐 UTC 时间戳（同内容 100% 字节一致，异内容几乎 100% 异戳）。</summary>
    public static DateTimeOffset ComputeDeterministicDosTimestampUtc(ReadOnlySpan<byte> keyHashBytes)
    {
        ulong hashBits = keyHashBytes.Length >= 8
            ? BitConverter.ToUInt64(keyHashBytes)
            : 0UL;
        // 10 年跨度（2024-01-01 .. 2034-01-01），每步 2 秒严格对齐 DOS FAT/ZIP 时间戳分辨率
        const ulong totalTwoSecondSlots = 157_680_000UL;
        long slot = (long)(hashBits % totalTwoSecondSlots);
        return new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(slot * 2);
    }

    private static (HashSet<string> VanillaCardIds, HashSet<string> VanillaMonsterIds) ResolveVanillaIdSets(
        SqliteConnection conn,
        GameDataRepository? baseRepo)
    {
        if (baseRepo != null)
        {
            return (
                new HashSet<string>(baseRepo.CardsById.Keys, StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(baseRepo.MonstersById.Keys, StringComparer.OrdinalIgnoreCase));
        }

        var cards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM cards";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0)) cards.Add(reader.GetString(0));
            }
        }

        var monsters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM monsters";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0)) monsters.Add(reader.GetString(0));
            }
        }

        return (cards, monsters);
    }

    private static (
        Dictionary<string, byte[]> Cards,
        Dictionary<string, byte[]> Monsters,
        int HextechCount,
        int ModCardCount,
        int ModMonsterCount) BuildInjectionPayloads(
        IReadOnlyList<ModPackage> orderedPackages,
        HashSet<string> vanillaCardIds,
        HashSet<string> vanillaMonsterIds,
        ILocalizationStore? localization)
    {
        var cards = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var monsters = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var combatEncounterRefs = new List<(string MonsterGuid, string FallbackTitle, int Level)>();

        // 1. 全部 93 枚海克斯强化原生独立 TCardSkill
        int hextechCount = 0;
        for (int i = 0; i < HextechAugmentCatalog.All.Count; i++)
        {
            var meta = HextechAugmentCatalog.All[i];
            string hexGuid = HextechAugmentCatalog.ComputeVirtualGuidString(meta.Id);
            if (string.IsNullOrEmpty(hexGuid) || vanillaCardIds.Contains(hexGuid))
                continue;
            cards[hexGuid] = StandaloneCardIdentity.SynthesizeHextechCardJsonBytes(meta);
            hextechCount++;
        }

        // 2. 全部已发现本地 Mod + 社区 Mod 的自定义卡/技能/事件/步骤/野怪（严禁写入任何原位 Patch）
        int modCardCount = 0;
        int modMonsterCount = 0;

        void TryAddCardDef(CustomCardDefinition? cardDef, string modId)
        {
            if (cardDef == null || string.IsNullOrWhiteSpace(cardDef.CustomId))
                return;
            string cid = cardDef.CustomId.Trim();
            if (vanillaCardIds.Contains(cid))
                return;
            string wireGuid = StandaloneCardIdentity.ResolveWireGuidString(cid);
            if (string.IsNullOrEmpty(wireGuid) || vanillaCardIds.Contains(wireGuid))
                return;

            var tpl = cardDef.ToCardTemplate(modId);
            byte[] jsonBytes = StandaloneCardIdentity.SynthesizeCardJsonBytes(tpl, localization);
            bool isNew = !cards.ContainsKey(wireGuid);
            cards[wireGuid] = jsonBytes;
            if (isNew)
                modCardCount++;

            if (string.Equals(tpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
            {
                string rawMonId = tpl.CombatantType?.MonsterTemplateId ?? tpl.Id;
                string monGuid = StandaloneCardIdentity.ResolveMonsterGuidString(rawMonId);
                if (!string.IsNullOrEmpty(monGuid))
                {
                    combatEncounterRefs.Add((
                        monGuid,
                        !string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : cid,
                        Math.Max(1, tpl.CombatantType?.Level ?? 1)));
                }
            }
        }

        void TryAddMonster(CoreMonsterTemplate? mon)
        {
            if (mon == null || string.IsNullOrWhiteSpace(mon.Id))
                return;
            mon.NormalizeLegacyFlatFields();
            string mid = mon.Id.Trim();
            if (vanillaMonsterIds.Contains(mid))
                return;
            string monGuid = StandaloneCardIdentity.ResolveMonsterGuidString(mid);
            if (string.IsNullOrEmpty(monGuid) || vanillaMonsterIds.Contains(monGuid))
                return;

            byte[] monBytes = StandaloneCardIdentity.SynthesizeMonsterJsonBytes(mon);
            bool isNew = !monsters.ContainsKey(monGuid);
            monsters[monGuid] = monBytes;
            if (isNew)
                modMonsterCount++;
        }

        for (int pi = 0; pi < orderedPackages.Count; pi++)
        {
            var pkg = orderedPackages[pi];
            string modId = pkg.Manifest?.Id?.Trim() ?? "unknown";

            for (int i = 0; i < pkg.Cards.Count; i++)
                TryAddCardDef(pkg.Cards[i], modId);

            for (int i = 0; i < pkg.Events.Count; i++)
            {
                var ev = pkg.Events[i];
                if (ev == null) continue;
                ev.CombatMonster?.NormalizeLegacyFlatFields();
                TryAddCardDef(ev.ToCardDefinition(), modId);
                for (int j = 0; j < ev.Steps.Count; j++)
                    TryAddCardDef(ev.Steps[j], modId);
                if (ev.CombatMonster != null)
                    TryAddMonster(ev.CombatMonster);
            }

            for (int i = 0; i < pkg.Monsters.Count; i++)
                TryAddMonster(pkg.Monsters[i]);
        }

        // 3. 兜底：若存在未内联 MonsterTemplate 的自定义 CombatEncounter（如纯动态 Boss），补写合法最小 TMonster 防 GetMonsterById 报 LogException
        for (int i = 0; i < combatEncounterRefs.Count; i++)
        {
            var (monGuid, title, level) = combatEncounterRefs[i];
            if (vanillaMonsterIds.Contains(monGuid) || monsters.ContainsKey(monGuid))
                continue;
            var stub = new CoreMonsterTemplate
            {
                Id = monGuid,
                Version = "5.0.0",
                InternalName = title,
                Player = new MonsterPlayerData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["HealthMax"] = 300,
                        ["Level"] = level,
                        ["Prestige"] = 50
                    }
                }
            };
            monsters[monGuid] = StandaloneCardIdentity.SynthesizeMonsterJsonBytes(stub);
            modMonsterCount++;
        }

        return (cards, monsters, hextechCount, modCardCount, modMonsterCount);
    }

    private static bool PatchFarmFreshIngredientsArtKey(SqliteConnection conn, SqliteTransaction tx)
    {
        byte[]? rawData = null;
        using (var selectCmd = conn.CreateCommand())
        {
            selectCmd.Transaction = tx;
            selectCmd.CommandText = "SELECT Data FROM cards WHERE Id = $id";
            selectCmd.Parameters.AddWithValue("$id", StandaloneCardIdentity.FarmFreshIngredientsCardId);
            using var reader = selectCmd.ExecuteReader();
            if (reader.Read() && !reader.IsDBNull(0))
                rawData = reader.GetFieldValue<byte[]>(0);
        }

        if (rawData == null || rawData.Length == 0)
            return false;

        var node = JsonNode.Parse(rawData);
        if (node is not JsonObject obj)
            return false;

        obj["ArtKey"] = StandaloneCardIdentity.FarmFreshIngredientsSafeArtKey;
        byte[] patchedBytes = Encoding.UTF8.GetBytes(obj.ToJsonString(PatchJsonOptions));

        using var updateCmd = conn.CreateCommand();
        updateCmd.Transaction = tx;
        updateCmd.CommandText = "UPDATE cards SET Data = $data WHERE Id = $id";
        var pId = updateCmd.CreateParameter();
        pId.ParameterName = "$id";
        pId.SqliteType = SqliteType.Text;
        pId.Value = StandaloneCardIdentity.FarmFreshIngredientsCardId;
        var pData = updateCmd.CreateParameter();
        pData.ParameterName = "$data";
        pData.SqliteType = SqliteType.Blob;
        pData.Value = patchedBytes;
        updateCmd.Parameters.Add(pId);
        updateCmd.Parameters.Add(pData);
        return updateCmd.ExecuteNonQuery() > 0;
    }

    private static List<ModPackage> NormalizeOrderedPackages(IReadOnlyList<ModPackage>? candidatePackages)
    {
        if (candidatePackages == null || candidatePackages.Count == 0)
            return new List<ModPackage>();

        var dedup = new Dictionary<string, ModPackage>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < candidatePackages.Count; i++)
        {
            var pkg = candidatePackages[i];
            if (pkg?.Manifest == null || string.IsNullOrWhiteSpace(pkg.Manifest.Id))
                continue;
            dedup.TryAdd(pkg.Manifest.Id.Trim(), pkg);
        }

        return dedup.Values
            .OrderBy(p => p.Manifest.LoadOrder)
            .ThenBy(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static (int ModCards, int ModMonsters) EstimateModInjectionCounts(
        IReadOnlyList<ModPackage> orderedPackages,
        GameDataRepository? baseRepo)
    {
        var seenCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenMonsters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int pi = 0; pi < orderedPackages.Count; pi++)
        {
            var pkg = orderedPackages[pi];
            foreach (var c in pkg.Cards)
            {
                if (string.IsNullOrWhiteSpace(c?.CustomId)) continue;
                string g = StandaloneCardIdentity.ResolveWireGuidString(c.CustomId);
                if (!string.IsNullOrEmpty(g) && (baseRepo == null || !baseRepo.CardsById.ContainsKey(g)))
                    seenCards.Add(g);
            }
            foreach (var ev in pkg.Events)
            {
                if (ev == null) continue;
                if (!string.IsNullOrWhiteSpace(ev.EventId))
                {
                    string g = StandaloneCardIdentity.ResolveWireGuidString(ev.EventId);
                    if (!string.IsNullOrEmpty(g) && (baseRepo == null || !baseRepo.CardsById.ContainsKey(g)))
                        seenCards.Add(g);
                }
                foreach (var st in ev.Steps)
                {
                    if (string.IsNullOrWhiteSpace(st?.CustomId)) continue;
                    string g = StandaloneCardIdentity.ResolveWireGuidString(st.CustomId);
                    if (!string.IsNullOrEmpty(g) && (baseRepo == null || !baseRepo.CardsById.ContainsKey(g)))
                        seenCards.Add(g);
                }
                if (ev.CombatMonster != null && !string.IsNullOrWhiteSpace(ev.CombatMonster.Id))
                {
                    string mg = StandaloneCardIdentity.ResolveMonsterGuidString(ev.CombatMonster.Id);
                    if (!string.IsNullOrEmpty(mg) && (baseRepo == null || !baseRepo.MonstersById.ContainsKey(mg)))
                        seenMonsters.Add(mg);
                }
            }
            foreach (var m in pkg.Monsters)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Id)) continue;
                string mg = StandaloneCardIdentity.ResolveMonsterGuidString(m.Id);
                if (!string.IsNullOrEmpty(mg) && (baseRepo == null || !baseRepo.MonstersById.ContainsKey(mg)))
                    seenMonsters.Add(mg);
            }
        }
        return (seenCards.Count, seenMonsters.Count);
    }

    private static string ComputeHextechCatalogFingerprint()
    {
        var sb = new StringBuilder(4096);
        sb.Append("hextech:v1:").Append(HextechAugmentCatalog.All.Count).Append('|');
        for (int i = 0; i < HextechAugmentCatalog.All.Count; i++)
        {
            var m = HextechAugmentCatalog.All[i];
            sb.Append(m.Id).Append(':')
              .Append((int)m.Tier).Append(':')
              .Append(m.NameZh).Append(':')
              .Append(m.DescZh).Append(';');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string ComputePackagesFingerprint(IReadOnlyList<ModPackage> orderedPackages)
    {
        if (orderedPackages.Count == 0)
            return "mods:empty";

        var sb = new StringBuilder(512);
        for (int i = 0; i < orderedPackages.Count; i++)
        {
            var p = orderedPackages[i];
            string hash = !string.IsNullOrWhiteSpace(p.PackageHash)
                ? p.PackageHash
                : ModLoader.ComputePackageHash(p);
            sb.Append(p.Manifest.Id.Trim().ToLowerInvariant())
              .Append('@').Append(p.Manifest.Version.Trim())
              .Append('#').Append(hash)
              .Append(';');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void PruneOldCacheFiles(string cacheDir, string activePath)
    {
        try
        {
            string fullActive = Path.GetFullPath(activePath);
            var oldFiles = Directory.GetFiles(cacheDir, "GameData-overlay-*.db.zip")
                .Select(p => new FileInfo(p))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .ThenBy(fi => fi.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(MaxRetainedCacheFiles);

            foreach (var old in oldFiles)
            {
                if (string.Equals(Path.GetFullPath(old.FullName), fullActive, StringComparison.OrdinalIgnoreCase))
                    continue;
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
