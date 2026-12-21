using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Mods;

/// <summary>
/// 单局内容选择统一值对象（Mod 列表 + 历史版本卡牌覆写映射 + 历史大版本预设 ID）：
/// 由 <see cref="CustomRunRuleSet"/> 单点派生，用于服务端 Overlay 缓存键与幽灵池隔离分区计算。
/// </summary>
public sealed record RunContentSelection(
    IReadOnlyList<string>? SelectedModIds,
    IReadOnlyDictionary<string, string>? HistoricalCardOverrides = null,
    string? HistoricalPresetId = null)
{
    public static RunContentSelection Empty { get; } = new(null, null, null);

    public static RunContentSelection FromRules(CustomRunRuleSet? rules)
    {
        if (rules == null)
            return Empty;

        IReadOnlyList<string>? mods = rules.SelectedModIds is { Count: > 0 }
            ? rules.SelectedModIds
            : null;
        var overrides = NormalizeOverrides(rules.HistoricalCardOverrides);
        string? presetId = overrides != null && !string.IsNullOrWhiteSpace(rules.HistoricalPresetId)
            ? rules.HistoricalPresetId.Trim()
            : null;

        if (mods == null && overrides == null && presetId == null)
            return Empty;

        return new RunContentSelection(mods, overrides, presetId);
    }

    public static RunContentSelection FromModIds(IReadOnlyList<string>? selectedModIds)
    {
        if (selectedModIds == null || selectedModIds.Count == 0)
            return Empty;
        return new RunContentSelection(selectedModIds, null, null);
    }

    public bool HasHistoricalOverrides => HistoricalCardOverrides is { Count: > 0 };

    /// <summary>无历史覆写返回空串；否则按 templateId 升序对 "tid=stateKey" 求 12 位小写 hex SHA-256。</summary>
    public string HistoricalFingerprint => ComputeHistoricalFingerprint(HistoricalCardOverrides);

    public static Dictionary<string, string>? NormalizeOverrides(IReadOnlyDictionary<string, string>? raw)
    {
        if (raw == null || raw.Count == 0)
            return null;

        Dictionary<string, string>? normalized = null;
        foreach (var kv in raw)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;

            string tid = kv.Key.Trim();
            string sk = kv.Value.Trim();
            if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase))
                continue;

            normalized ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            normalized[tid] = sk;
        }

        return normalized;
    }

    public static string ComputeHistoricalFingerprint(IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides == null || overrides.Count == 0)
            return string.Empty;

        var pairs = new List<(string Tid, string Sk)>(overrides.Count);
        foreach (var kv in overrides)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;

            string tid = kv.Key.Trim().ToLowerInvariant();
            string sk = kv.Value.Trim();
            if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase))
                continue;

            pairs.Add((tid, sk));
        }

        if (pairs.Count == 0)
            return string.Empty;

        pairs.Sort((a, b) => string.Compare(a.Tid, b.Tid, StringComparison.Ordinal));
        var sb = new StringBuilder(pairs.Count * 48);
        for (int i = 0; i < pairs.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(pairs[i].Tid).Append('=').Append(pairs[i].Sk);
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant()[..12];
    }
}

/// <summary>历史版本图鉴索引条目（严格对齐 BZHP0001 索引区 JSON）。</summary>
public sealed class HistoricalIndexEntryDto
{
    public string TemplateId { get; set; } = string.Empty;
    public string ArtKey { get; set; } = string.Empty;
    public string TitleZh { get; set; } = string.Empty;
    public string TitleEn { get; set; } = string.Empty;
    public string SearchFolded { get; set; } = string.Empty;
    public uint HeroMask { get; set; }
    public ulong TagMaskLo { get; set; }
    public ulong TagMaskHi { get; set; }
    public byte CardType { get; set; }
    public byte Size { get; set; }
    public byte LatestTier { get; set; }
    public byte VersionCount { get; set; }
    public bool HasHistory { get; set; }
    public string PrimaryHero { get; set; } = "Common";
}

/// <summary>历史版本大版本预设条目（如 v1.0.0 经典环境一键套用）。</summary>
public sealed class HistoricalPresetDto
{
    public string VersionTag { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public int ChangedCardCount { get; set; }
    public Dictionary<string, string> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class HistoricalTierSnapshotDto
{
    public Dictionary<string, double> Attributes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> ActiveTooltipsZh { get; set; } = new();
    public List<string> PassiveTooltipsZh { get; set; } = new();
    public List<string> ActiveTooltipsEn { get; set; } = new();
    public List<string> PassiveTooltipsEn { get; set; } = new();
}

public sealed class HistoricalEnchantSnapshotDto
{
    public string Name { get; set; } = string.Empty;
    public string NameZh { get; set; } = string.Empty;
    public string TooltipZh { get; set; } = string.Empty;
    public string TooltipEn { get; set; } = string.Empty;
    public Dictionary<string, double> AttributeDelta { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class HistoricalDiffItemDto
{
    public string Label { get; set; } = string.Empty;
    public string Before { get; set; } = string.Empty;
    public string After { get; set; } = string.Empty;
    public string Kind { get; set; } = "neutral";
}

public sealed class HistoricalDiffLineDto
{
    public string Text { get; set; } = string.Empty;
    public string Kind { get; set; } = "same";
}

public sealed class HistoricalRevisionRecordDto
{
    public string StateKey { get; set; } = string.Empty;
    public string VersionTag { get; set; } = string.Empty;
    public string VersionRange { get; set; } = string.Empty;
    public int FirstSeq { get; set; }
    public int LastSeq { get; set; }
    public bool IsCurrent { get; set; }
    public bool IsRework { get; set; }
    public bool IsPlayable { get; set; } = true;
    public string? CompileTier { get; set; }
    public string StartingTier { get; set; } = "Bronze";
    public string Size { get; set; } = "Small";
    public List<string> Tags { get; set; } = new();
    public string TitleZh { get; set; } = string.Empty;
    public string TitleEn { get; set; } = string.Empty;
    public string CooldownText { get; set; } = string.Empty;
    public string AmmoText { get; set; } = string.Empty;
    public string MulticastText { get; set; } = string.Empty;
    public string CritText { get; set; } = string.Empty;
    public Dictionary<string, HistoricalTierSnapshotDto> Tiers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HistoricalEnchantSnapshotDto> Enchantments { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<HistoricalDiffItemDto> DiffSummary { get; set; } = new();
    public List<HistoricalDiffLineDto> DiffCurrentLines { get; set; } = new();
    public List<HistoricalDiffLineDto> DiffHistoryLines { get; set; } = new();

    /// <summary>离线编译生成的可执行 CardPatchDefinition（直接反序列化供 Overlay 应用，不输出到精简 HTTP 详情 DTO）。</summary>
    public CardPatchDefinition? Patch { get; set; }
}

public sealed class HistoricalCardDetailRecordDto
{
    public string TemplateId { get; set; } = string.Empty;
    public string ArtKey { get; set; } = string.Empty;
    public byte CardType { get; set; }
    public string TitleZh { get; set; } = string.Empty;
    public string TitleEn { get; set; } = string.Empty;
    public List<string> Heroes { get; set; } = new();
    public List<HistoricalRevisionRecordDto> Revisions { get; set; } = new();
}

/// <summary>
/// 历史版本卡库只读目录与虚拟 ModPackage 工厂（零外部 SQLite 原生依赖，直读 BZHP0001 分段 Deflate 包）：
/// - 内置按需随机定位读取 + 256 卡详情 LRU + 512 补丁 LRU；
/// - 将任意 `templateId -> stateKey` 集合确定性封装为 `sys_historical_overlay` 虚拟 ModPackage 接入标准 Overlay 管线；
/// - 文件缺失时返回空安全实例不抛异常。
/// </summary>
public sealed class HistoricalCardCatalog
{
    public const string SyntheticModId = "sys_historical_overlay";
    private const string PackFileName = "historical_cards.pack";
    private const int DetailLruCapacity = 256;
    private const int PatchLruCapacity = 512;
    private static readonly byte[] ExpectedMagic = Encoding.ASCII.GetBytes("BZHP0001");

    private static readonly JsonSerializerOptions PackJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly record struct TocLocation(long Offset, int Length);
    private sealed record DetailLruEntry(string TemplateId, HistoricalCardDetailRecordDto Detail);
    private sealed record PatchLruEntry(string CompositeKey, CardPatchDefinition? Patch);

    private readonly object _lruLock = new();
    private readonly string _packPath;
    private readonly HistoricalIndexEntryDto[] _entries;
    private readonly Dictionary<string, HistoricalIndexEntryDto> _entryById;
    private readonly IReadOnlyList<HistoricalPresetDto> _presets;
    private readonly Dictionary<string, TocLocation> _detailToc;

    private readonly Dictionary<string, LinkedListNode<DetailLruEntry>> _detailLruMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<DetailLruEntry> _detailLruOrder = new();

    private readonly Dictionary<string, LinkedListNode<PatchLruEntry>> _patchLruMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<PatchLruEntry> _patchLruOrder = new();

    public bool IsLoaded { get; }
    public string PackSha256 { get; }
    public int CardCount => _entries.Length;
    public int PlayableStateCount { get; }
    public string ResolvedPackPath => _packPath;

    private HistoricalCardCatalog(
        bool isLoaded,
        string packPath,
        string packSha256,
        HistoricalIndexEntryDto[] entries,
        IReadOnlyList<HistoricalPresetDto> presets,
        Dictionary<string, TocLocation> detailToc,
        int playableStateCount)
    {
        IsLoaded = isLoaded;
        _packPath = packPath;
        PackSha256 = packSha256;
        _entries = entries;
        _presets = presets;
        _detailToc = detailToc;
        PlayableStateCount = playableStateCount;

        _entryById = new Dictionary<string, HistoricalIndexEntryDto>(entries.Length, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            if (!string.IsNullOrWhiteSpace(e.TemplateId))
                _entryById[e.TemplateId] = e;
        }
    }

    public static HistoricalCardCatalog Empty { get; } = new(
        isLoaded: false,
        packPath: string.Empty,
        packSha256: string.Empty,
        entries: Array.Empty<HistoricalIndexEntryDto>(),
        presets: Array.Empty<HistoricalPresetDto>(),
        detailToc: new Dictionary<string, TocLocation>(StringComparer.OrdinalIgnoreCase),
        playableStateCount: 0);

    /// <summary>
    /// 按默认候选路径加载 historical_cards.pack；若文件缺失或损坏，返回空安全实例而不抛异常。
    /// </summary>
    public static HistoricalCardCatalog LoadDefault(string dataRoot)
    {
        try
        {
            string? packPath = ResolvePackPath(dataRoot);
            if (string.IsNullOrEmpty(packPath) || !File.Exists(packPath))
                return Empty;

            return LoadFromPackFile(packPath);
        }
        catch
        {
            return Empty;
        }
    }

    /// <summary>从指定 historical_cards.pack 文件路径加载。</summary>
    public static HistoricalCardCatalog LoadFromPackFile(string packPath)
    {
        if (string.IsNullOrWhiteSpace(packPath) || !File.Exists(packPath))
            return Empty;

        string fullPath = Path.GetFullPath(packPath);
        string sha256 = ComputeFileSha256(fullPath);

        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        byte[] magic = br.ReadBytes(8);
        if (magic.Length != 8)
            throw new InvalidDataException("historical_cards.pack 文件头长度不足。");
        for (int i = 0; i < 8; i++)
        {
            if (magic[i] != ExpectedMagic[i])
                throw new InvalidDataException("historical_cards.pack 魔数不匹配。");
        }

        uint idxCompLen = br.ReadUInt32();
        uint presetsCompLen = br.ReadUInt32();
        uint detailCount = br.ReadUInt32();
        ulong tocOffset = br.ReadUInt64();

        byte[] idxBytes = new byte[idxCompLen];
        ReadExactly(fs, idxBytes, 0, (int)idxCompLen);
        byte[] presetsBytes = new byte[presetsCompLen];
        ReadExactly(fs, presetsBytes, 0, (int)presetsCompLen);

        string idxJson = DecompressRawDeflateUtf8(idxBytes);
        var entries = JsonSerializer.Deserialize<HistoricalIndexEntryDto[]>(idxJson, PackJsonOptions)
            ?? Array.Empty<HistoricalIndexEntryDto>();

        string presetsJson = DecompressRawDeflateUtf8(presetsBytes);
        var presets = JsonSerializer.Deserialize<List<HistoricalPresetDto>>(presetsJson, PackJsonOptions)
            ?? new List<HistoricalPresetDto>();

        for (int i = 0; i < presets.Count; i++)
        {
            var p = presets[i];
            p.Overrides = p.Overrides != null
                ? new Dictionary<string, string>(p.Overrides, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        fs.Seek((long)tocOffset, SeekOrigin.Begin);
        uint tocCompLen = br.ReadUInt32();
        byte[] tocCompBytes = new byte[tocCompLen];
        ReadExactly(fs, tocCompBytes, 0, (int)tocCompLen);
        byte[] tocRaw = DecompressRawDeflateBytes(tocCompBytes);

        var toc = new Dictionary<string, TocLocation>((int)detailCount, StringComparer.OrdinalIgnoreCase);
        using (var ms = new MemoryStream(tocRaw, writable: false))
        using (var tbr = new BinaryReader(ms, Encoding.ASCII, leaveOpen: false))
        {
            for (uint i = 0; i < detailCount; i++)
            {
                byte idLen = tbr.ReadByte();
                byte[] idBytes = tbr.ReadBytes(idLen);
                ulong off = tbr.ReadUInt64();
                uint clen = tbr.ReadUInt32();
                string tid = Encoding.ASCII.GetString(idBytes);
                toc[tid] = new TocLocation((long)off, (int)clen);
            }
        }

        // 计算全库可玩历史态总数（非当前态的版本总数；若包内未含历史态则为 0）
        int playableStates = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].VersionCount > 1)
                playableStates += entries[i].VersionCount - 1;
        }

        return new HistoricalCardCatalog(
            isLoaded: true,
            packPath: fullPath,
            packSha256: sha256,
            entries: entries,
            presets: presets.AsReadOnly(),
            detailToc: toc,
            playableStateCount: playableStates);
    }

    public IReadOnlyList<HistoricalIndexEntryDto> GetEntries() => _entries;

    public IReadOnlyList<HistoricalPresetDto> GetPresets() => _presets;

    public bool TryGetCardDetail(string templateId, out HistoricalCardDetailRecordDto? detail)
    {
        detail = null;
        if (!IsLoaded || string.IsNullOrWhiteSpace(templateId))
            return false;

        string tid = templateId.Trim();
        lock (_lruLock)
        {
            if (_detailLruMap.TryGetValue(tid, out var cachedNode))
            {
                _detailLruOrder.Remove(cachedNode);
                _detailLruOrder.AddFirst(cachedNode);
                detail = cachedNode.Value.Detail;
                return true;
            }
        }

        if (!_detailToc.TryGetValue(tid, out var loc))
            return false;

        try
        {
            byte[] compBuf = new byte[loc.Length];
            using (var fs = new FileStream(_packPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Seek(loc.Offset, SeekOrigin.Begin);
                ReadExactly(fs, compBuf, 0, loc.Length);
            }

            string json = DecompressRawDeflateUtf8(compBuf);
            var parsed = JsonSerializer.Deserialize<HistoricalCardDetailRecordDto>(json, PackJsonOptions);
            if (parsed == null)
                return false;

            NormalizeDetail(parsed);

            lock (_lruLock)
            {
                if (_detailLruMap.TryGetValue(tid, out var existing))
                {
                    _detailLruOrder.Remove(existing);
                    _detailLruOrder.AddFirst(existing);
                    detail = existing.Value.Detail;
                    return true;
                }

                var node = new LinkedListNode<DetailLruEntry>(new DetailLruEntry(tid, parsed));
                _detailLruOrder.AddFirst(node);
                _detailLruMap[tid] = node;
                while (_detailLruOrder.Count > DetailLruCapacity)
                {
                    var last = _detailLruOrder.Last;
                    if (last == null) break;
                    _detailLruOrder.RemoveLast();
                    _detailLruMap.Remove(last.Value.TemplateId);
                }
            }

            detail = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 按 `(templateId, stateKey)` 获取对应的可执行 <see cref="CardPatchDefinition"/>（带 LRU 缓存）。
    /// 若该状态为当前态、不存在或尚未编译为可执行补丁则返回 false。
    /// </summary>
    public bool TryBuildPatch(string templateId, string stateKey, out CardPatchDefinition? patch)
    {
        patch = null;
        if (!IsLoaded || string.IsNullOrWhiteSpace(templateId) || string.IsNullOrWhiteSpace(stateKey))
            return false;

        string tid = templateId.Trim();
        string sk = stateKey.Trim();
        if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase))
            return false;

        string compositeKey = $"{tid}|{sk}";
        lock (_lruLock)
        {
            if (_patchLruMap.TryGetValue(compositeKey, out var cached))
            {
                _patchLruOrder.Remove(cached);
                _patchLruOrder.AddFirst(cached);
                patch = cached.Value.Patch;
                return patch != null;
            }
        }

        CardPatchDefinition? resolved = null;
        if (TryGetCardDetail(tid, out var detail) && detail != null)
        {
            for (int i = 0; i < detail.Revisions.Count; i++)
            {
                var rev = detail.Revisions[i];
                if (rev == null || rev.IsCurrent) continue;
                if (string.Equals(rev.StateKey, sk, StringComparison.OrdinalIgnoreCase))
                {
                    if (rev.IsPlayable && rev.Patch != null)
                    {
                        resolved = rev.Patch;
                        if (string.IsNullOrWhiteSpace(resolved.TargetTemplateId))
                            resolved.TargetTemplateId = tid;
                        else
                            resolved.TargetTemplateId = resolved.TargetTemplateId.Trim();
                        if (string.IsNullOrWhiteSpace(resolved.VersionBadge) && !string.IsNullOrWhiteSpace(rev.VersionTag))
                            resolved.VersionBadge = rev.VersionTag.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                                ? rev.VersionTag
                                : $"v{rev.VersionTag}";
                        HistoricalPatchSanitizer.Sanitize(resolved);
                    }
                    break;
                }
            }
        }

        lock (_lruLock)
        {
            if (!_patchLruMap.TryGetValue(compositeKey, out var existing))
            {
                var node = new LinkedListNode<PatchLruEntry>(new PatchLruEntry(compositeKey, resolved));
                _patchLruOrder.AddFirst(node);
                _patchLruMap[compositeKey] = node;
                while (_patchLruOrder.Count > PatchLruCapacity)
                {
                    var last = _patchLruOrder.Last;
                    if (last == null) break;
                    _patchLruOrder.RemoveLast();
                    _patchLruMap.Remove(last.Value.CompositeKey);
                }
            }
            else
            {
                _patchLruOrder.Remove(existing);
                _patchLruOrder.AddFirst(existing);
                resolved = existing.Value.Patch;
            }
        }

        patch = resolved;
        return patch != null;
    }

    /// <summary>
    /// 将一组 `templateId -> stateKey` 历史覆写组装为确定性内存虚拟 <see cref="ModPackage"/>：
    /// `Id = sys_historical_overlay`、`LoadOrder = 10`、`PackageHash = "hist:" + fingerprint`、`AffectsGhostPool = true`。
    /// 仅纳入存在且可编译的有效原版卡补丁；若无任何有效补丁返回 null。
    /// </summary>
    public ModPackage? BuildVirtualModPackage(
        IReadOnlyDictionary<string, string>? overrides,
        GameDataRepository baseRepo)
    {
        if (!IsLoaded || overrides == null || overrides.Count == 0 || baseRepo == null)
            return null;

        var sorted = new List<(string Tid, string Sk)>(overrides.Count);
        foreach (var kv in overrides)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;
            string tid = kv.Key.Trim();
            string sk = kv.Value.Trim();
            if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase))
                continue;
            sorted.Add((tid, sk));
        }

        if (sorted.Count == 0)
            return null;

        sorted.Sort((a, b) => string.Compare(a.Tid, b.Tid, StringComparison.OrdinalIgnoreCase));

        var patches = new List<CardPatchDefinition>(sorted.Count);
        var appliedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < sorted.Count; i++)
        {
            var (tid, sk) = sorted[i];
            if (!baseRepo.CardsById.ContainsKey(tid))
                continue;
            if (!TryBuildPatch(tid, sk, out var patch) || patch == null || !patch.HasAnyMutation)
                continue;

            patches.Add(patch);
            appliedMap[tid] = sk;
        }

        if (patches.Count == 0)
            return null;

        string fingerprint = RunContentSelection.ComputeHistoricalFingerprint(appliedMap);
        var pkg = new ModPackage
        {
            Manifest = new ModManifest
            {
                SchemaVersion = 1,
                Id = SyntheticModId,
                Name = "历史版本图鉴覆写",
                Version = "1.0.0",
                Author = "TheBazaar Archive",
                Description = $"历史版本卡牌回溯覆写（共 {patches.Count} 张卡牌）",
                Scope = "multiplayer-safe",
                IsVisualOnly = false,
                AffectsGhostPool = true,
                LoadOrder = 10
            },
            RootDirectory = string.Empty,
            PackageHash = $"hist:{fingerprint}"
        };

        pkg.Patches.AddRange(patches);
        ModLoader.BuildVisualBindings(pkg);
        return pkg;
    }

    /// <summary>
    /// 按历史大版本预设 ID（如 "v1.0.0" 或 "1.0.0"）解析全量覆写映射，可选按 heroMaskFilter 过滤英雄位掩码。
    /// </summary>
    public IReadOnlyDictionary<string, string>? ResolvePresetOverrides(string? presetId, uint heroMaskFilter = 0)
    {
        if (!IsLoaded || string.IsNullOrWhiteSpace(presetId))
            return null;

        string clean = presetId.Trim();
        string bare = clean.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? clean[1..] : clean;
        HistoricalPresetDto? matched = null;
        for (int i = 0; i < _presets.Count; i++)
        {
            var p = _presets[i];
            string pTag = (p.VersionTag ?? string.Empty).Trim();
            string pBare = pTag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? pTag[1..] : pTag;
            if (string.Equals(pTag, clean, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pBare, bare, StringComparison.OrdinalIgnoreCase))
            {
                matched = p;
                break;
            }
        }

        if (matched == null || matched.Overrides.Count == 0)
            return null;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tid, sk) in matched.Overrides)
        {
            if (string.IsNullOrWhiteSpace(tid) || string.IsNullOrWhiteSpace(sk))
                continue;
            if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase))
                continue;
            if (heroMaskFilter != 0)
            {
                if (!_entryById.TryGetValue(tid, out var entry) || (entry.HeroMask & heroMaskFilter) == 0)
                    continue;
            }
            result[tid] = sk;
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>构建供 `GET /api/mods/history/index` 直接序列化的轻量索引与预设摘要 DTO。</summary>
    public object BuildIndexDto()
    {
        string etag = PackSha256.Length >= 16 ? PackSha256[..16] : PackSha256;
        var presetDtos = new List<object>(_presets.Count);
        for (int i = 0; i < _presets.Count; i++)
        {
            var p = _presets[i];
            presetDtos.Add(new
            {
                versionTag = p.VersionTag,
                label = p.Label,
                date = p.Date,
                changedCardCount = p.ChangedCardCount,
                overrides = p.Overrides
            });
        }

        return new
        {
            etag,
            packSha256 = PackSha256,
            cardCount = CardCount,
            playableStateCount = PlayableStateCount,
            presets = presetDtos
        };
    }

    /// <summary>构建供 `GET /api/mods/history/card/{templateId}` 直接序列化的单卡历史详情 DTO（剥离重型 Patch AST）。</summary>
    public object? BuildCardDetailDto(string templateId)
    {
        if (!TryGetCardDetail(templateId, out var detail) || detail == null)
            return null;

        var revisions = new List<object>(detail.Revisions.Count);
        for (int i = 0; i < detail.Revisions.Count; i++)
        {
            var rev = detail.Revisions[i];
            if (rev == null) continue;
            revisions.Add(new
            {
                stateKey = rev.StateKey,
                versionTag = rev.VersionTag,
                versionRange = rev.VersionRange,
                firstSeq = rev.FirstSeq,
                lastSeq = rev.LastSeq,
                isCurrent = rev.IsCurrent,
                isRework = rev.IsRework,
                isPlayable = rev.IsPlayable,
                startingTier = rev.StartingTier,
                size = rev.Size,
                tags = rev.Tags,
                titleZh = rev.TitleZh,
                titleEn = rev.TitleEn,
                cooldownText = rev.CooldownText,
                ammoText = rev.AmmoText,
                multicastText = rev.MulticastText,
                critText = rev.CritText,
                tiers = rev.Tiers,
                enchantments = rev.Enchantments,
                diffSummary = rev.DiffSummary,
                diffCurrentLines = rev.DiffCurrentLines,
                diffHistoryLines = rev.DiffHistoryLines
            });
        }

        return new
        {
            templateId = detail.TemplateId,
            artKey = detail.ArtKey,
            cardType = detail.CardType,
            titleZh = detail.TitleZh,
            titleEn = detail.TitleEn,
            heroes = detail.Heroes,
            revisions
        };
    }

    private static string? ResolvePackPath(string dataRoot)
    {
        var candidates = new List<string>(10);
        if (!string.IsNullOrWhiteSpace(dataRoot))
        {
            string root = dataRoot.Trim();
            if (File.Exists(root) && root.EndsWith(".pack", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(root);

            candidates.Add(Path.Combine(root, PackFileName));
            candidates.Add(Path.Combine(root, "data", PackFileName));
            candidates.Add(Path.Combine(root, "dist", "data", PackFileName));

            // 显式指定了 dataRoot 时严禁静默逃逸到进程工作目录/父目录
            for (int i = 0; i < candidates.Count; i++)
            {
                string c = candidates[i];
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                    return Path.GetFullPath(c);
            }
            return null;
        }

        string? envPath = Environment.GetEnvironmentVariable("BAZAAR_HISTORICAL_PACK");
        if (!string.IsNullOrWhiteSpace(envPath))
            candidates.Add(envPath.Trim());

        string? cur = AppDomain.CurrentDomain.BaseDirectory;
        for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(cur); depth++)
        {
            candidates.Add(Path.Combine(cur, PackFileName));
            candidates.Add(Path.Combine(cur, "data", PackFileName));
            candidates.Add(Path.Combine(cur, "dist", "data", PackFileName));
            cur = Directory.GetParent(cur)?.FullName;
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            string c = candidates[i];
            if (!string.IsNullOrWhiteSpace(c) && File.Exists(c))
                return Path.GetFullPath(c);
        }

        return null;
    }

    private static void NormalizeDetail(HistoricalCardDetailRecordDto detail)
    {
        detail.Heroes ??= new List<string>();
        detail.Revisions ??= new List<HistoricalRevisionRecordDto>();
        for (int i = 0; i < detail.Revisions.Count; i++)
        {
            var rev = detail.Revisions[i];
            if (rev == null) continue;
            rev.Tags ??= new List<string>();
            rev.Tiers = rev.Tiers != null
                ? new Dictionary<string, HistoricalTierSnapshotDto>(rev.Tiers, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, HistoricalTierSnapshotDto>(StringComparer.OrdinalIgnoreCase);
            rev.Enchantments = rev.Enchantments != null
                ? new Dictionary<string, HistoricalEnchantSnapshotDto>(rev.Enchantments, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, HistoricalEnchantSnapshotDto>(StringComparer.OrdinalIgnoreCase);
            rev.DiffSummary ??= new List<HistoricalDiffItemDto>();
            rev.DiffCurrentLines ??= new List<HistoricalDiffLineDto>();
            rev.DiffHistoryLines ??= new List<HistoricalDiffLineDto>();
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = stream.Read(buffer, offset + readTotal, count - readTotal);
            if (n <= 0)
                throw new EndOfStreamException("读取 historical_cards.pack 时遇到意外文件尾。");
            readTotal += n;
        }
    }

    private static byte[] DecompressRawDeflateBytes(byte[] compressed)
    {
        using var msIn = new MemoryStream(compressed, writable: false);
        using var ds = new DeflateStream(msIn, CompressionMode.Decompress, leaveOpen: false);
        using var msOut = new MemoryStream(compressed.Length * 3);
        ds.CopyTo(msOut);
        return msOut.ToArray();
    }

    private static string DecompressRawDeflateUtf8(byte[] compressed)
    {
        byte[] raw = DecompressRawDeflateBytes(compressed);
        return Encoding.UTF8.GetString(raw);
    }
}

/// <summary>
/// 历史版本卡牌补丁运行时统一净化与修复器（幂等可重入）：
/// 集中根治 historical_cards.pack 编译产物中的四类系统性缺陷：
/// 1. (G-01) 附魔 Attributes 快照值与同附魔 TTargetCardSelf 光环双重叠加（如 Armored Core [v16.0] Shiny 4x / Golden 3x / Deadly 100%）；
/// 2. (G-04) 「除己方最左侧物品外」冷却光环缺失位置排除条件，以及 Trail Markers [v12.0] 附魔模板错配；
/// 3. (G-06a) 被动输出能力误绑静态 Custom_0（如 Microwave [v20.3] 护盾无视 Buff）及全库「等量于此物品 X% 属性」附魔缺失动态光环；
/// 4. (G-08) 历史炸弹/导弹/炮类卡自摧毁与 Fallback 错配、缺失主动动作、重复开火及 CooldownMax 毫秒未换算秒。
/// </summary>
internal static class HistoricalPatchSanitizer
{
    private const string TrailMarkersTemplateId = "a4281e9f-7889-4ac1-a140-9152ab54bc6b";
    private const string BusterTemplateId = "1192dfd6-3f2d-4077-9edf-ca37417aa8e3";
    private const string TractorBeamTemplateId = "f929af85-1186-456a-89df-3474b32b443f";
    private const string GreatEagleTemplateId = "e69fe274-6cdf-484e-887c-cc431ad999d8";

    private static readonly Regex DynamicEnchantRefRegex = new(
        @"\b(?<out>Shield|Heal|Poison|Burn|Regen(?:eration)?|(?:deal\s+)?Damage)\s+equal\s+to\s+(?:(?<pct>\d+(?:\.\d+)?)\s*%\s+of\s+|(?<mult>\d+(?:\.\d+)?)\s*(?:times|x)\s+|(?<dbl>double)\s+)?this\s+item'?s\s+(?<src>Shield|Damage|Heal|Burn|Poison|Regen(?:eration)?|value)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DestroyedCooldownMultRegex = new(
        @"(?:times\s+the\s+Destroyed\s+item'?s\s+Cooldown|被摧毁物品的冷却时间的)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void Sanitize(CardPatchDefinition? patch)
    {
        if (patch == null) return;

        // 1. G-04：除己方最左侧外位置排除条件 & Trail Markers [v12.0] 附魔修复（先于附魔自光环清洗执行）
        SanitizeLeftmostExclusionAuras(patch);
        if (string.Equals(patch.TargetTemplateId?.Trim(), TrailMarkersTemplateId, StringComparison.OrdinalIgnoreCase))
            SanitizeTrailMarkersEnchantments(patch);

        // 2. G-06a：静态 Custom_0 输出误绑修复 & 全包动态引用附魔修复（如 Microwave [v20.3] 等 89 处）
        SanitizeStaticCustomOutputReferences(patch);
        SanitizeDynamicReferenceEnchantments(patch);

        // 3. G-01：全包附魔自光环重复叠加清洗（彻底消除 Shiny 4x / Golden / Deadly / Toxic 等双重叠加）
        SanitizeEnchantmentSelfAuraOverlaps(patch);

        // 4. G-08：历史卡自摧毁 / Fallback 错配 / 漏主动动作 / 重复开火 / CooldownMax 毫秒换算修复
        SanitizeBrokenHistoricalAbilities(patch);

        // 5. Wave 17.9：清洗 non-* 矛盾 AND 条件（如 Library [v1.0.0] 既非武器又要求武器）、
        //    修正 Enraged 前置条件误用 Attribute="Rage"（13 个历史态）及 Great Eagle [v20.3] 进怒伤害分支与 FlyingTargets=2
        SanitizeContradictoryAndConditions(patch);
        SanitizeEnragedPrerequisitesAndGreatEagle(patch);
    }

    private static RuleNode CreateFixedValue(double val)
    {
        var n = new RuleNode { Type = "TFixedValue" };
        n.SetFixedNumericValue(val);
        return n;
    }

    private static RuleNode? CloneRuleNode(RuleNode? node)
    {
        if (node == null) return null;
        string json = JsonSerializer.Serialize(node, GameDatabaseLoader.JsonOptions);
        return JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions);
    }

    private static string ResolvePrimaryOutputAttrForAction(string? actionType) => actionType switch
    {
        "TActionPlayerShieldApply" => "ShieldApplyAmount",
        "TActionPlayerDamage" => "DamageAmount",
        "TActionPlayerHeal" => "HealAmount",
        "TActionPlayerBurnApply" => "BurnApplyAmount",
        "TActionPlayerPoisonApply" => "PoisonApplyAmount",
        "TActionPlayerRegenApply" => "RegenApplyAmount",
        _ => string.Empty
    };

    private static string MapTooltipNounToAttribute(string noun)
    {
        string clean = noun.Trim().ToLowerInvariant();
        if (clean.Contains("damage")) return "DamageAmount";
        if (clean.StartsWith("shield")) return "ShieldApplyAmount";
        if (clean.StartsWith("heal")) return "HealAmount";
        if (clean.StartsWith("poison")) return "PoisonApplyAmount";
        if (clean.StartsWith("burn")) return "BurnApplyAmount";
        if (clean.StartsWith("regen")) return "RegenApplyAmount";
        if (clean == "value") return "SellPrice";
        return string.Empty;
    }

    private static string MapOutputAttrToActionType(string outAttr) => outAttr switch
    {
        "DamageAmount" => "TActionPlayerDamage",
        "ShieldApplyAmount" => "TActionPlayerShieldApply",
        "HealAmount" => "TActionPlayerHeal",
        "PoisonApplyAmount" => "TActionPlayerPoisonApply",
        "BurnApplyAmount" => "TActionPlayerBurnApply",
        "RegenApplyAmount" => "TActionPlayerRegenApply",
        _ => string.Empty
    };

    private static string ResolveTargetModeForPlayerAction(string actionType) => actionType switch
    {
        "TActionPlayerShieldApply" or "TActionPlayerHeal" or "TActionPlayerRegenApply" => "Self",
        _ => "Opponent"
    };

    private static void SanitizeEnchantmentSelfAuraOverlaps(CardPatchDefinition patch)
    {
        if (patch.EnchantmentOverrides == null || patch.EnchantmentOverrides.Count == 0)
            return;

        foreach (var ench in patch.EnchantmentOverrides.Values)
        {
            if (ench == null || ench.Attributes == null || ench.Attributes.Count == 0 || ench.Auras == null || ench.Auras.Count == 0)
                continue;

            var selfAuraOps = new Dictionary<string, (bool HasDynamicAdd, bool HasMultiplyOrFixedAdd)>(StringComparer.OrdinalIgnoreCase);
            foreach (var au in ench.Auras.Values)
            {
                var act = au?.Action;
                if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(act.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
                    continue;
                string attr = act.ResolveCardAttributeName(string.Empty);
                if (string.IsNullOrWhiteSpace(attr))
                    continue;

                string op = string.IsNullOrWhiteSpace(act.Operation) ? "Add" : act.Operation!;
                var valNode = act.GetValueNode(GameDatabaseLoader.JsonOptions);
                bool isDynamicRef = valNode != null
                    && !string.IsNullOrEmpty(valNode.Type)
                    && valNode.Type.StartsWith("TReferenceValue", StringComparison.Ordinal);

                var cur = selfAuraOps.GetValueOrDefault(attr);
                if (string.Equals(op, "Add", StringComparison.OrdinalIgnoreCase) && isDynamicRef)
                    cur.HasDynamicAdd = true;
                else
                    cur.HasMultiplyOrFixedAdd = true;
                selfAuraOps[attr] = cur;
            }

            if (selfAuraOps.Count == 0)
                continue;

            List<string>? toRemove = null;
            List<string>? toZero = null;
            foreach (var (attrKey, attrVal) in ench.Attributes)
            {
                if (!selfAuraOps.TryGetValue(attrKey, out var info))
                    continue;
                if (Math.Abs(attrVal) <= 1e-9)
                    continue;

                if (CardInstance.IsOutputMagnitudeAttribute(attrKey) && info.HasDynamicAdd && !info.HasMultiplyOrFixedAdd)
                {
                    // 保留输出属性键（供 HasNonAuraAttribute 识别新增输出域），但清零快照底值避免与动态自光环双计
                    toZero ??= new List<string>(2);
                    toZero.Add(attrKey);
                }
                else
                {
                    // Multicast / SellPrice / CritChance / Custom_* / Multiply 自光环快照底值一律移除，仅由自光环生效
                    toRemove ??= new List<string>(2);
                    toRemove.Add(attrKey);
                }
            }

            if (toZero != null)
            {
                for (int i = 0; i < toZero.Count; i++)
                    ench.Attributes[toZero[i]] = 0.0;
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    ench.Attributes.Remove(toRemove[i]);
            }
        }
    }

    private static void SanitizeLeftmostExclusionAuras(CardPatchDefinition patch)
    {
        if (patch.AurasOverride == null || patch.AurasOverride.Count == 0)
            return;

        string allPassiveText = string.Concat(
            patch.PassiveTooltipsEn != null ? string.Join(" ", patch.PassiveTooltipsEn) : string.Empty,
            " ",
            patch.PassiveTooltipsZh != null ? string.Join(" ", patch.PassiveTooltipsZh) : string.Empty);

        foreach (var au in patch.AurasOverride.Values)
        {
            var act = au?.Action;
            if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                continue;
            var tgt = act.Target;
            if (tgt == null || !string.Equals(tgt.Type, "TTargetCardSection", StringComparison.Ordinal))
                continue;
            if (tgt.GetSingleCondition(GameDatabaseLoader.JsonOptions) != null
                || tgt.GetConditionList(GameDatabaseLoader.JsonOptions).Count > 0)
                continue;

            string text = string.Concat(au!.InternalDescription ?? string.Empty, " ", allPassiveText);
            bool excludesLeftmost = text.Contains("except your leftmost item", StringComparison.OrdinalIgnoreCase)
                || text.Contains("除外己方最左侧的物品", StringComparison.Ordinal)
                || text.Contains("除己方最左侧的物品外", StringComparison.Ordinal)
                || text.Contains("除最左侧的物品外", StringComparison.Ordinal);
            if (!excludesLeftmost)
                continue;

            tgt.SetCompiledSingleCondition(new RuleNode
            {
                Type = "TCardConditionalPosition",
                TargetSection = "SelfHand",
                TargetMode = "LeftMostCard",
                IsNot = true
            });
        }
    }

    private static void SanitizeTrailMarkersEnchantments(CardPatchDefinition patch)
    {
        if (patch.EnchantmentOverrides == null || patch.EnchantmentOverrides.Count == 0)
            return;

        static RuleNode MakeLeftmostSelfHandTarget(RuleNode? cond = null)
        {
            var node = new RuleNode
            {
                Type = "TTargetCardXMost",
                TargetSection = "SelfHand",
                TargetMode = "LeftMostCard",
                ExcludeSelf = true
            };
            if (cond != null)
                node.SetCompiledSingleCondition(cond);
            return node;
        }

        string GetTipText(string enchKey)
        {
            var sb = new StringBuilder();
            if (patch.EnchantTooltipsEn != null && patch.EnchantTooltipsEn.TryGetValue(enchKey, out var enList) && enList != null)
                sb.Append(string.Join(" ", enList));
            if (patch.EnchantTooltipsZh != null && patch.EnchantTooltipsZh.TryGetValue(enchKey, out var zhList) && zhList != null)
                sb.Append(' ').Append(string.Join(" ", zhList));
            return sb.ToString();
        }

        // 1. Radiant：己方最左侧物品冻结和减速持续时间减半（原错抄 Neighbor 目标）
        if (patch.EnchantmentOverrides.TryGetValue("Radiant", out var radiant) && radiant?.Auras != null)
        {
            string tip = GetTipText("Radiant");
            if (tip.Contains("leftmost", StringComparison.OrdinalIgnoreCase) || tip.Contains("最左侧", StringComparison.Ordinal))
            {
                foreach (var au in radiant.Auras.Values)
                {
                    if (au?.Action != null && string.Equals(au.Action.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                        au.Action.Target = MakeLeftmostSelfHandTarget();
                }
            }
        }

        // 2. Deadly：己方最左侧物品 +30% 暴击率（原错抄 SelfHand +20%）
        if (patch.EnchantmentOverrides.TryGetValue("Deadly", out var deadly) && deadly?.Auras != null)
        {
            string tip = GetTipText("Deadly");
            if ((tip.Contains("leftmost", StringComparison.OrdinalIgnoreCase) || tip.Contains("最左侧", StringComparison.Ordinal))
                && tip.Contains("30%", StringComparison.Ordinal))
            {
                foreach (var au in deadly.Auras.Values)
                {
                    var act = au?.Action;
                    if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                        continue;
                    if (string.Equals(act.ResolveCardAttributeName(string.Empty), "CritChance", StringComparison.OrdinalIgnoreCase))
                    {
                        act.Target = MakeLeftmostSelfHandTarget(new RuleNode { Type = "TCardConditionalCanCrit" });
                        act.SetCompiledValueNode(CreateFixedValue(30.0));
                    }
                }
            }
        }

        // 3. Shiny：冷却时间额外延长 1 秒（1000ms），清空错误快照 Custom_0=500 并将自光环改为 +1000ms（同步 Custom_1 +1）
        if (patch.EnchantmentOverrides.TryGetValue("Shiny", out var shiny) && shiny != null)
        {
            string tip = GetTipText("Shiny");
            if (tip.Contains("additional 1 second", StringComparison.OrdinalIgnoreCase) || tip.Contains("额外延长1秒", StringComparison.Ordinal))
            {
                shiny.Attributes?.Clear();
                shiny.Auras ??= new Dictionary<string, AuraDefinition>();
                bool updatedCustom0 = false;
                foreach (var au in shiny.Auras.Values)
                {
                    var act = au?.Action;
                    if (act != null
                        && string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal)
                        && string.Equals(act.ResolveCardAttributeName(string.Empty), "Custom_0", StringComparison.OrdinalIgnoreCase))
                    {
                        act.Operation = "Add";
                        act.Target = new RuleNode { Type = "TTargetCardSelf" };
                        act.SetCompiledValueNode(CreateFixedValue(1000.0));
                        updatedCustom0 = true;
                    }
                }
                if (!updatedCustom0)
                {
                    var act = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "Custom_0",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    };
                    act.SetCompiledValueNode(CreateFixedValue(1000.0));
                    shiny.Auras["e1"] = new AuraDefinition
                    {
                        Id = "e1",
                        ActiveIn = "HandOnly",
                        WorksIn = "Anywhere",
                        Action = act
                    };
                }
                if (!shiny.Auras.Values.Any(a => string.Equals(a?.Action?.ResolveCardAttributeName(string.Empty), "Custom_1", StringComparison.OrdinalIgnoreCase)))
                {
                    var secAct = new RuleNode
                    {
                        Type = "TAuraActionCardModifyAttribute",
                        AttributeType = "Custom_1",
                        Operation = "Add",
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    };
                    secAct.SetCompiledValueNode(CreateFixedValue(1.0));
                    shiny.Auras["e_custom1"] = new AuraDefinition
                    {
                        Id = "e_custom1",
                        ActiveIn = "HandOnly",
                        WorksIn = "Anywhere",
                        Action = secAct
                    };
                }
                shiny.HasAuras = true;
            }
        }

        // 4. 使用己方最左侧物品时触发类附魔（Turbo / Heavy / Icy / Shielded / Restorative / Toxic / Fiery / Obsidian / Mossy）
        (string EnchKey, string AttrKey, double ExactVal)[] leftmostUseEnchants =
        [
            ("Turbo", "HasteAmount", 1000.0),
            ("Heavy", "SlowAmount", 1000.0),
            ("Icy", "FreezeAmount", 500.0),
            ("Shielded", "ShieldApplyAmount", 10.0),
            ("Restorative", "HealAmount", 10.0),
            ("Toxic", "PoisonApplyAmount", 1.0),
            ("Fiery", "BurnApplyAmount", 1.0),
            ("Obsidian", "DamageAmount", 10.0),
            ("Mossy", "RegenApplyAmount", 1.0)
        ];

        foreach (var (eKey, attrKey, exactVal) in leftmostUseEnchants)
        {
            if (!patch.EnchantmentOverrides.TryGetValue(eKey, out var ench) || ench == null)
                continue;
            string tip = GetTipText(eKey);
            bool isLeftmostUse = tip.Contains("When you use your leftmost item", StringComparison.OrdinalIgnoreCase)
                || tip.Contains("当你使用己方最左侧的物品时", StringComparison.Ordinal);
            if (!isLeftmostUse)
                continue;

            ench.Attributes ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            ench.Attributes[attrKey] = exactVal;
            if (ench.Abilities != null)
            {
                foreach (var ab in ench.Abilities.Values)
                {
                    if (ab == null) continue;
                    ab.Trigger = new RuleNode
                    {
                        Type = "TTriggerOnItemUsed",
                        Subject = MakeLeftmostSelfHandTarget()
                    };
                }
            }
        }
    }

    private static void SanitizeStaticCustomOutputReferences(CardPatchDefinition patch)
    {
        if (patch.AbilitiesOverride == null || patch.AbilitiesOverride.Count == 0
            || patch.TierAttributeOverrides == null || patch.TierAttributeOverrides.Count == 0)
            return;

        foreach (var ab in patch.AbilitiesOverride.Values)
        {
            var act = ab?.Action;
            if (act == null) continue;
            string primaryAttr = ResolvePrimaryOutputAttrForAction(act.Type);
            if (string.IsNullOrEmpty(primaryAttr)) continue;

            var refVal = act.ReferenceValue;
            if (refVal == null
                || !string.Equals(refVal.Type, "TReferenceValueCardAttribute", StringComparison.Ordinal)
                || refVal.Modifier != null
                || !string.Equals(refVal.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
                continue;

            string refAttr = refVal.ResolveCardAttributeName(string.Empty);
            if (!refAttr.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
                continue;

            // 若所有品阶中该 Custom_* 与主输出属性（如 Microwave [v20.3] 的 ShieldApplyAmount）完全同值，
            // 说明历史编译器错误地把动作固定绑死了静态 Custom_0，清空 ReferenceValue 让动作实时读取主输出属性（含 Buff/光环/附魔）
            bool anyTierChecked = false;
            bool allMatch = true;
            foreach (var tierAttrs in patch.TierAttributeOverrides.Values)
            {
                if (tierAttrs == null) continue;
                if (!tierAttrs.TryGetValue(primaryAttr, out double pVal) || !tierAttrs.TryGetValue(refAttr, out double rVal))
                {
                    allMatch = false;
                    break;
                }
                anyTierChecked = true;
                if (Math.Abs(pVal - rVal) > 1e-6)
                {
                    allMatch = false;
                    break;
                }
            }

            if (anyTierChecked && allMatch)
                act.ReferenceValue = null;
        }
    }

    private static void SanitizeDynamicReferenceEnchantments(CardPatchDefinition patch)
    {
        if (patch.EnchantmentOverrides == null || patch.EnchantmentOverrides.Count == 0
            || patch.EnchantTooltipsEn == null || patch.EnchantTooltipsEn.Count == 0)
            return;

        // 预先寻找卡本体非 OnCardFired 的核心被动触发器（例如 Microwave [v20.3] 的 TTriggerOnItemUsed(Heated)），
        // 供附魔描述明确为 "When you ..." / "When this ..." 却误抄了 TTriggerOnCardFired 的附魔能力对齐触发器。
        RuleNode? primaryPassiveTrigger = null;
        if (patch.AbilitiesOverride != null)
        {
            foreach (var ab in patch.AbilitiesOverride.Values)
            {
                var trig = ab?.Trigger;
                if (trig == null || string.Equals(trig.Type, "TTriggerOnCardFired", StringComparison.Ordinal))
                    continue;
                if (ab!.Action != null && !string.IsNullOrEmpty(ResolvePrimaryOutputAttrForAction(ab.Action.Type)))
                {
                    primaryPassiveTrigger = trig;
                    break;
                }
                primaryPassiveTrigger ??= trig;
            }
        }

        foreach (var (enchKey, ench) in patch.EnchantmentOverrides)
        {
            if (ench == null) continue;
            if (!patch.EnchantTooltipsEn.TryGetValue(enchKey, out var tipLines) || tipLines == null || tipLines.Count == 0)
                continue;

            string tipEn = string.Join(" ", tipLines);
            var m = DynamicEnchantRefRegex.Match(tipEn);
            if (!m.Success)
                continue;

            string outAttr = MapTooltipNounToAttribute(m.Groups["out"].Value);
            string srcAttr = MapTooltipNounToAttribute(m.Groups["src"].Value);
            if (string.IsNullOrEmpty(outAttr) || string.IsNullOrEmpty(srcAttr)
                || string.Equals(outAttr, srcAttr, StringComparison.OrdinalIgnoreCase))
                continue;

            // 若该附魔已具备引用动态值的自光环修改 outAttr，则视为已正确，跳过
            bool alreadyHasDynamicAura = false;
            if (ench.Auras != null)
            {
                foreach (var au in ench.Auras.Values)
                {
                    var act = au?.Action;
                    if (act == null || !string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(act.ResolveCardAttributeName(string.Empty), outAttr, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var vn = act.GetValueNode(GameDatabaseLoader.JsonOptions);
                    if (vn != null && vn.Type != null && vn.Type.StartsWith("TReferenceValue", StringComparison.Ordinal))
                    {
                        alreadyHasDynamicAura = true;
                        break;
                    }
                }
            }
            if (alreadyHasDynamicAura)
                continue;

            double factor = 1.0;
            if (m.Groups["pct"].Success && double.TryParse(m.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct))
                factor = pct / 100.0;
            else if (m.Groups["mult"].Success && double.TryParse(m.Groups["mult"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double mult))
                factor = mult;
            else if (m.Groups["dbl"].Success)
                factor = 2.0;

            // 1. 清除错抄的静态输出值并置 0 保留输出域键
            ench.Attributes ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            ench.Attributes[outAttr] = 0.0;

            // 2. 挂载动态自光环：outAttr += srcAttr * factor (ShouldRound = true)
            var refNode = new RuleNode
            {
                Type = "TReferenceValueCardAttribute",
                AttributeType = srcAttr,
                Target = new RuleNode { Type = "TTargetCardSelf" },
                DefaultValue = 0.0
            };
            if (Math.Abs(factor - 1.0) > 1e-9)
            {
                refNode.Modifier = new ValueModifierNode
                {
                    ModifyMode = "Multiply",
                    Value = CreateFixedValue(factor),
                    ShouldRound = true
                };
            }

            var auraAction = new RuleNode
            {
                Type = "TAuraActionCardModifyAttribute",
                AttributeType = outAttr,
                Operation = "Add",
                Target = new RuleNode { Type = "TTargetCardSelf" }
            };
            auraAction.SetCompiledValueNode(refNode);

            ench.Auras ??= new Dictionary<string, AuraDefinition>();
            string auraId = ench.Auras.ContainsKey("e1") ? "e_dyn_ref" : "e1";
            ench.Auras[auraId] = new AuraDefinition
            {
                Id = auraId,
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = auraAction,
                InternalDescription = tipEn
            };
            ench.HasAuras = true;

            // 3. 校验并修复附魔动作与触发器（例如无冷却被动卡 Microwave [v20.3] 附魔不应绑定 TTriggerOnCardFired）
            string expectedActionType = MapOutputAttrToActionType(outAttr);
            bool tooltipIsPassiveTrigger = tipEn.TrimStart().StartsWith("When ", StringComparison.OrdinalIgnoreCase)
                || tipEn.TrimStart().StartsWith("The first time ", StringComparison.OrdinalIgnoreCase);

            ench.Abilities ??= new Dictionary<string, AbilityDefinition>();
            if (ench.Abilities.Count == 0 && !string.IsNullOrEmpty(expectedActionType))
            {
                var trig = (tooltipIsPassiveTrigger && primaryPassiveTrigger != null)
                    ? CloneRuleNode(primaryPassiveTrigger)
                    : new RuleNode { Type = "TTriggerOnCardFired" };
                ench.Abilities["e2"] = new AbilityDefinition
                {
                    Id = "e2",
                    Trigger = trig,
                    ActiveIn = "HandOnly",
                    WorksIn = "Anywhere",
                    Priority = "Medium",
                    Action = new RuleNode
                    {
                        Type = expectedActionType,
                        Target = new RuleNode
                        {
                            Type = "TTargetPlayerRelative",
                            TargetMode = ResolveTargetModeForPlayerAction(expectedActionType)
                        }
                    }
                };
                ench.HasAbilities = true;
            }
            else
            {
                foreach (var ab in ench.Abilities.Values)
                {
                    if (ab == null) continue;
                    if (ab.Action != null && string.Equals(ab.Action.Type, expectedActionType, StringComparison.Ordinal))
                        ab.Action.ReferenceValue = null;

                    if (tooltipIsPassiveTrigger
                        && primaryPassiveTrigger != null
                        && string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal))
                    {
                        ab.Trigger = CloneRuleNode(primaryPassiveTrigger);
                    }
                }
            }
        }
    }

    private static bool ActionContainsType(RuleNode? act, string typeName, int depth = 0)
    {
        if (act == null || depth > 8) return false;
        if (string.Equals(act.Type, typeName, StringComparison.Ordinal)) return true;
        if (act.Actions != null)
        {
            for (int i = 0; i < act.Actions.Count; i++)
            {
                if (ActionContainsType(act.Actions[i], typeName, depth + 1))
                    return true;
            }
        }
        return false;
    }

    private static bool ActionHasSelfDestroyOrDisable(RuleNode? act, int depth = 0)
    {
        if (act == null || depth > 8) return false;
        if ((string.Equals(act.Type, "TActionCardDestroy", StringComparison.Ordinal)
             || string.Equals(act.Type, "TActionCardDisable", StringComparison.Ordinal))
            && (act.Target == null || string.Equals(act.Target.Type, "TTargetCardSelf", StringComparison.Ordinal)))
            return true;
        if (act.Actions != null)
        {
            for (int i = 0; i < act.Actions.Count; i++)
            {
                if (ActionHasSelfDestroyOrDisable(act.Actions[i], depth + 1))
                    return true;
            }
        }
        return false;
    }

    private static bool HasAnyAttributeInPatch(CardPatchDefinition patch, string attrName)
    {
        if (patch.TierAttributeOverrides != null)
        {
            foreach (var t in patch.TierAttributeOverrides.Values)
            {
                if (t != null && t.ContainsKey(attrName))
                    return true;
            }
        }
        if (patch.AurasOverride != null)
        {
            foreach (var au in patch.AurasOverride.Values)
            {
                var act = au?.Action;
                if (act != null
                    && string.Equals(act.Type, "TAuraActionCardModifyAttribute", StringComparison.Ordinal)
                    && string.Equals(act.ResolveCardAttributeName(string.Empty), attrName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static void SanitizeBrokenHistoricalAbilities(CardPatchDefinition patch)
    {
        if (patch.AbilitiesOverride == null || patch.AbilitiesOverride.Count == 0)
            return;

        string activeZh = patch.ActiveTooltipsZh != null ? string.Join(" | ", patch.ActiveTooltipsZh) : string.Empty;
        string activeEn = patch.ActiveTooltipsEn != null ? string.Join(" | ", patch.ActiveTooltipsEn) : string.Empty;
        string passiveZh = patch.PassiveTooltipsZh != null ? string.Join(" | ", patch.PassiveTooltipsZh) : string.Empty;
        string passiveEn = patch.PassiveTooltipsEn != null ? string.Join(" | ", patch.PassiveTooltipsEn) : string.Empty;
        string tid = patch.TargetTemplateId?.Trim() ?? string.Empty;

        // 4.1 炸弹类 [v20.3]（Fire Bomb / Ice Bomb / Firecrackers / Flashbang）：
        // 主动文本为“摧毁此物品”，已有 OnBeforeCardDestroyed，OnCardFired 却是 Fallback_* 错配动作 -> 替换为战内自摧毁 TActionCardDisable(Self)
        bool activeIsSelfDestroyOnly = (activeZh.Contains("摧毁此物品", StringComparison.Ordinal) || activeEn.Contains("Destroy this", StringComparison.OrdinalIgnoreCase))
            && !activeZh.Contains("摧毁右侧", StringComparison.Ordinal);
        bool hasOnBeforeDestroyed = patch.AbilitiesOverride.Values.Any(ab =>
            string.Equals(ab?.Trigger?.Type, "TTriggerOnBeforeCardDestroyed", StringComparison.Ordinal));
        bool hasFiredSelfDestroy = patch.AbilitiesOverride.Values.Any(ab =>
            string.Equals(ab?.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal) && ActionHasSelfDestroyOrDisable(ab?.Action));

        if (activeIsSelfDestroyOnly && hasOnBeforeDestroyed && !hasFiredSelfDestroy)
        {
            foreach (var ab in patch.AbilitiesOverride.Values)
            {
                if (ab != null
                    && string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal)
                    && ab.InternalDescription != null
                    && ab.InternalDescription.StartsWith("Fallback_", StringComparison.Ordinal))
                {
                    ab.Action = new RuleNode
                    {
                        Type = "TActionCardDisable",
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    };
                    ab.InternalDescription = "Destroy this for the fight";
                    hasFiredSelfDestroy = true;
                    break;
                }
            }
        }

        // 4.2 Tractor Beam [11.0]/[14.0]：主动文本“摧毁右侧相邻物品”，原把 Fallback_DamageAmount 放在 OnCardFired 却漏了摧毁右侧物品
        if (string.Equals(tid, TractorBeamTemplateId, StringComparison.OrdinalIgnoreCase)
            && activeZh.Contains("摧毁右侧相邻物品", StringComparison.Ordinal))
        {
            bool hasRightDisable = patch.AbilitiesOverride.Values.Any(ab =>
                string.Equals(ab?.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal)
                && (ActionContainsType(ab?.Action, "TActionCardDisable") || ActionContainsType(ab?.Action, "TActionCardDestroy")));
            if (!hasRightDisable)
            {
                foreach (var ab in patch.AbilitiesOverride.Values)
                {
                    if (ab != null
                        && string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal)
                        && ab.InternalDescription != null
                        && ab.InternalDescription.StartsWith("Fallback_", StringComparison.Ordinal))
                    {
                        ab.Action = new RuleNode
                        {
                            Type = "TActionCardDisable",
                            Target = new RuleNode
                            {
                                Type = "TTargetCardPositional",
                                TargetSection = "SelfHand",
                                TargetMode = "Right",
                                IncludeOrigin = false
                            }
                        };
                        ab.InternalDescription = "Destroy item to the right";
                        break;
                    }
                }
            }
        }

        // 4.3 Buster（鲨鱼导弹）[5.0.0]/[14.0]/[15.0]/[20.2]：补全停止飞行时的自摧毁与敌方物品摧毁
        if (string.Equals(tid, BusterTemplateId, StringComparison.OrdinalIgnoreCase))
        {
            AbilityDefinition? stopFlyAb = patch.AbilitiesOverride.Values.FirstOrDefault(ab =>
                string.Equals(ab?.Trigger?.Type, "TTriggerOnCardStoppedFlying", StringComparison.Ordinal));
            if (stopFlyAb?.Action != null)
            {
                string allBusterText = string.Concat(passiveZh, " ", passiveEn, " ", stopFlyAb.InternalDescription ?? string.Empty);
                bool mentionsEnemyDestroy = allBusterText.Contains("敌方物品", StringComparison.Ordinal)
                    || allBusterText.Contains("enemy item", StringComparison.OrdinalIgnoreCase);
                bool isFirstTimeOnlyEnemyDestroy = allBusterText.Contains("首次触发时", StringComparison.Ordinal)
                    || allBusterText.Contains("first time", StringComparison.OrdinalIgnoreCase);

                if (string.Equals(stopFlyAb.Action.Type, "TActionPlayerDamage", StringComparison.Ordinal) && mentionsEnemyDestroy)
                {
                    var dmgAct = stopFlyAb.Action;
                    var destroyEnemy = new RuleNode
                    {
                        Type = "TActionCardDisable",
                        Target = new RuleNode
                        {
                            Type = "TTargetCardRandom",
                            TargetSection = "OpponentHand",
                            ExcludeSelf = false
                        },
                        TargetCount = CreateFixedValue(1.0)
                    };
                    var destroySelf = new RuleNode
                    {
                        Type = "TActionCardDisable",
                        Target = new RuleNode { Type = "TTargetCardSelf" }
                    };
                    stopFlyAb.Action = new RuleNode
                    {
                        Type = "TActionAnd",
                        Actions = new List<RuleNode> { dmgAct, destroyEnemy, destroySelf }
                    };
                }
                else if (string.Equals(stopFlyAb.Action.Type, "TActionAnd", StringComparison.Ordinal) && stopFlyAb.Action.Actions != null)
                {
                    // [20.2] 确保 Damage 先于 Self Destroy/Disable 执行，且首次触发时追加敌方物品摧毁（Limit = 1）
                    var acts = stopFlyAb.Action.Actions;
                    int dmgIdx = acts.FindIndex(a => string.Equals(a?.Type, "TActionPlayerDamage", StringComparison.Ordinal));
                    int selfDestIdx = acts.FindIndex(a => ActionHasSelfDestroyOrDisable(a));
                    if (selfDestIdx >= 0)
                        acts[selfDestIdx] = new RuleNode { Type = "TActionCardDisable", Target = new RuleNode { Type = "TTargetCardSelf" } };
                    if (dmgIdx > selfDestIdx && selfDestIdx >= 0)
                    {
                        var tmp = acts[selfDestIdx];
                        acts[selfDestIdx] = acts[dmgIdx];
                        acts[dmgIdx] = tmp;
                    }

                    bool hasEnemyDestroyAb = patch.AbilitiesOverride.Values.Any(ab =>
                        string.Equals(ab?.Trigger?.Type, "TTriggerOnCardStoppedFlying", StringComparison.Ordinal)
                        && ab?.Action?.Target?.TargetSection == "OpponentHand");
                    if (isFirstTimeOnlyEnemyDestroy && mentionsEnemyDestroy && !hasEnemyDestroyAb)
                    {
                        patch.AbilitiesOverride["hist_buster_enemy_destroy"] = new AbilityDefinition
                        {
                            Id = "hist_buster_enemy_destroy",
                            Trigger = new RuleNode { Type = "TTriggerOnCardStoppedFlying" },
                            ActiveIn = "HandOnly",
                            WorksIn = "Anywhere",
                            Priority = "High",
                            Limit = 1,
                            Action = new RuleNode
                            {
                                Type = "TActionCardDisable",
                                Target = new RuleNode
                                {
                                    Type = "TTargetCardRandom",
                                    TargetSection = "OpponentHand",
                                    ExcludeSelf = false
                                },
                                TargetCount = CreateFixedValue(1.0)
                            },
                            InternalName = "HistFix_BusterFirstDestroyEnemy",
                            InternalDescription = "The first time this stops Flying, Destroy an enemy item"
                        };
                    }
                }
            }
        }

        // 4.4 缺失主主动动作修复（Fire Bomb [5.0/11.0/12.0]、Ice Bomb [5.0/11.0/12.0]、Flashbang [11.0]、
        // Rocket Launcher [20.3]、Dragon Whelp [1.0.0]、Ramming Balloon [5.0/7.0/9.0] 等）
        bool HasFiredAction(string actionType) => patch.AbilitiesOverride.Values.Any(ab =>
            string.Equals(ab?.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal)
            && ActionContainsType(ab?.Action, actionType));

        var missingFiredActions = new List<AbilityDefinition>();

        if ((activeZh.Contains("造成{attr.BurnApplyAmount}灼烧", StringComparison.Ordinal) || activeZh.Contains("造成灼烧", StringComparison.Ordinal))
            && HasAnyAttributeInPatch(patch, "BurnApplyAmount")
            && !HasFiredAction("TActionPlayerBurnApply"))
        {
            missingFiredActions.Add(new AbilityDefinition
            {
                Id = "hist_fix_burn",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = new RuleNode
                {
                    Type = "TActionPlayerBurnApply",
                    Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                },
                InternalName = "HistFix_BurnApply"
            });
        }

        if (activeZh.Contains("冻结", StringComparison.Ordinal)
            && HasAnyAttributeInPatch(patch, "FreezeAmount")
            && !HasFiredAction("TActionCardFreeze"))
        {
            RuleNode freezeCount = HasAnyAttributeInPatch(patch, "Custom_0")
                ? new RuleNode
                {
                    Type = "TReferenceValueCardAttribute",
                    AttributeType = "Custom_0",
                    Target = new RuleNode { Type = "TTargetCardSelf" },
                    DefaultValue = 1.0
                }
                : CreateFixedValue(1.0);
            missingFiredActions.Add(new AbilityDefinition
            {
                Id = "hist_fix_freeze",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = new RuleNode
                {
                    Type = "TActionCardFreeze",
                    Target = new RuleNode { Type = "TTargetCardRandom", TargetSection = "OpponentHand", ExcludeSelf = false },
                    TargetCount = freezeCount
                },
                InternalName = "HistFix_Freeze"
            });
        }

        if (activeZh.Contains("减速所有敌方物品", StringComparison.Ordinal)
            && HasAnyAttributeInPatch(patch, "SlowAmount")
            && !HasFiredAction("TActionCardSlow"))
        {
            missingFiredActions.Add(new AbilityDefinition
            {
                Id = "hist_fix_slow_all",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = new RuleNode
                {
                    Type = "TActionCardSlow",
                    Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "OpponentHand", ExcludeSelf = false }
                },
                InternalName = "HistFix_SlowAll"
            });
        }

        if ((activeZh.Contains("造成{attr.DamageAmount}伤害", StringComparison.Ordinal) || activeZh.Contains("造成伤害", StringComparison.Ordinal))
            && HasAnyAttributeInPatch(patch, "DamageAmount")
            && !HasFiredAction("TActionPlayerDamage")
            && !activeZh.Contains("摧毁右侧相邻物品", StringComparison.Ordinal))
        {
            missingFiredActions.Add(new AbilityDefinition
            {
                Id = "hist_fix_damage",
                Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Priority = "High",
                Action = new RuleNode
                {
                    Type = "TActionPlayerDamage",
                    Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                },
                InternalName = "HistFix_Damage"
            });
        }

        if (missingFiredActions.Count > 0)
        {
            // 若原本 OnCardFired 存在战内自摧毁（如 Fire Bomb [11.0]/[12.0]、Ice Bomb [11.0]/[12.0]、Flashbang [11.0]），
            // 将缺失的主输出动作合并到自摧毁之前执行（并将 TActionCardDestroy(Self) 规范为战内 TActionCardDisable(Self)），
            // 避免先置 IsDestroyed=true 导致同卡兄弟能力被跳过或永久销毁。
            AbilityDefinition? selfDestroyFiredAb = patch.AbilitiesOverride.Values.FirstOrDefault(ab =>
                string.Equals(ab?.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal)
                && ActionHasSelfDestroyOrDisable(ab?.Action));

            if (selfDestroyFiredAb != null && (activeZh.Contains("本场战斗内", StringComparison.Ordinal) || activeEn.Contains("for the fight", StringComparison.OrdinalIgnoreCase)))
            {
                var combined = new List<RuleNode>(missingFiredActions.Count + 1);
                for (int i = 0; i < missingFiredActions.Count; i++)
                    combined.Add(missingFiredActions[i].Action!);
                combined.Add(new RuleNode
                {
                    Type = "TActionCardDisable",
                    Target = new RuleNode { Type = "TTargetCardSelf" }
                });
                selfDestroyFiredAb.Action = new RuleNode
                {
                    Type = "TActionAnd",
                    Actions = combined
                };
            }
            else
            {
                for (int i = 0; i < missingFiredActions.Count; i++)
                    patch.AbilitiesOverride[missingFiredActions[i].Id] = missingFiredActions[i];
            }
        }

        // 4.5 重复 OnCardFired 主输出动作去重（如 Cannon [1.0.0] 同时存在 Cannon 2 + HistAbility_2 导致双倍灼烧）
        var baseFiredOutputTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ab in patch.AbilitiesOverride.Values)
        {
            if (ab == null || !string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal))
                continue;
            if (ab.Prerequisites is { Count: > 0 }) continue;
            if (!string.IsNullOrEmpty(ab.InternalName) && ab.InternalName.StartsWith("HistAbility_", StringComparison.Ordinal))
                continue;
            string outAttr = ResolvePrimaryOutputAttrForAction(ab.Action?.Type);
            if (!string.IsNullOrEmpty(outAttr))
                baseFiredOutputTypes.Add(ab.Action!.Type!);
        }
        if (baseFiredOutputTypes.Count > 0)
        {
            List<string>? dupKeys = null;
            foreach (var (k, ab) in patch.AbilitiesOverride)
            {
                if (ab == null || !string.Equals(ab.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal))
                    continue;
                if (ab.Prerequisites is { Count: > 0 }) continue;
                if (string.IsNullOrEmpty(ab.InternalName) || !ab.InternalName.StartsWith("HistAbility_", StringComparison.Ordinal))
                    continue;
                if (ab.Action?.Type != null && baseFiredOutputTypes.Contains(ab.Action.Type))
                {
                    dupKeys ??= new List<string>(2);
                    dupKeys.Add(k);
                }
            }
            if (dupKeys != null)
            {
                for (int i = 0; i < dupKeys.Count; i++)
                    patch.AbilitiesOverride.Remove(dupKeys[i]);
            }
        }

        // 4.6 摧毁监听目标与 CooldownMax 毫秒换算秒修复（如 Oblivion Cannon [10.0] / [10.0 Jan 9] / [12.0]）：
        // 1) 描述说“一件物品被摧毁时 / When an item is Destroyed”却误写成 SelfHand -> 修正为 AllHands；
        // 2) 引用被摧毁物品的 CooldownMax（毫秒）并按秒数倍率相乘（如 * 100 或 * Custom_0）却未除以 1000 -> 补齐 /1000 缩放。
        foreach (var ab in patch.AbilitiesOverride.Values)
        {
            if (ab == null || !string.Equals(ab.Trigger?.Type, "TTriggerOnBeforeCardDestroyed", StringComparison.Ordinal))
                continue;

            string abText = string.Concat(ab.InternalDescription ?? string.Empty, " ", passiveEn, " ", passiveZh);
            if (ab.Trigger!.Subject != null
                && string.Equals(ab.Trigger.Subject.Type, "TTargetCardSection", StringComparison.Ordinal)
                && string.Equals(ab.Trigger.Subject.TargetSection, "SelfHand", StringComparison.OrdinalIgnoreCase))
            {
                bool isAnyItem = (abText.Contains("When an item is Destroyed", StringComparison.OrdinalIgnoreCase)
                        || abText.Contains("一件物品被摧毁时", StringComparison.Ordinal))
                    && !abText.Contains("When one of your items", StringComparison.OrdinalIgnoreCase)
                    && !abText.Contains("己方物品被摧毁", StringComparison.Ordinal);
                if (isAnyItem)
                    ab.Trigger.Subject.TargetSection = "AllHands";
            }

            var act = ab.Action;
            if (act == null || !string.Equals(act.Type, "TActionCardModifyAttribute", StringComparison.Ordinal))
                continue;

            var valNode = act.GetValueNode(GameDatabaseLoader.JsonOptions);
            if (valNode == null
                || !string.Equals(valNode.Type, "TReferenceValueCardAttribute", StringComparison.Ordinal)
                || !string.Equals(valNode.ResolveCardAttributeName(string.Empty), "CooldownMax", StringComparison.OrdinalIgnoreCase)
                || valNode.Modifier == null
                || !string.Equals(valNode.Modifier.ModifyMode, "Multiply", StringComparison.OrdinalIgnoreCase)
                || valNode.Modifier.Value == null)
                continue;

            if (!DestroyedCooldownMultRegex.IsMatch(abText))
                continue;

            var multNode = valNode.Modifier.Value;
            if (string.Equals(multNode.Type, "TFixedValue", StringComparison.Ordinal))
            {
                double? fixedMult = multNode.GetFixedNumericValue();
                if (fixedMult.HasValue && fixedMult.Value >= 1.0)
                    multNode.SetFixedNumericValue(fixedMult.Value / 1000.0);
            }
            else if (string.Equals(multNode.Type, "TReferenceValueCardAttribute", StringComparison.Ordinal)
                     && multNode.Modifier == null)
            {
                // 例如 Oblivion Cannon [10.0 Jan 9]：Custom_0=50/75 表示每 1 秒 50/75 伤害，内层乘 0.001（不取整）换算毫秒
                multNode.Modifier = new ValueModifierNode
                {
                    ModifyMode = "Multiply",
                    Value = CreateFixedValue(0.001),
                    ShouldRound = false
                };
            }
        }
    }

    /// <summary>
    /// 清洗历史卡条件树中的矛盾 TCardConditionalAnd（例如 Library [v1.0.0] / Quick Fix / Shield Bash 等同时包含
    /// TCardConditionalTag(Weapon, None) 与 TCardConditionalTag(Weapon, Any) 导致空集失效）。
    /// </summary>
    private static void SanitizeContradictoryAndConditions(CardPatchDefinition patch)
    {
        static RuleNode? CleanConditionTree(RuleNode? node)
        {
            if (node == null) return null;

            if (string.Equals(node.Type, "TCardConditionalAnd", StringComparison.Ordinal))
            {
                var list = node.GetConditionList(GameDatabaseLoader.JsonOptions);
                if (list.Count > 0)
                {
                    var negTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = list[i];
                        if (string.Equals(c.Type, "TCardConditionalTag", StringComparison.Ordinal)
                            && string.Equals(c.Operator, "None", StringComparison.OrdinalIgnoreCase)
                            && c.Tags != null)
                        {
                            for (int j = 0; j < c.Tags.Count; j++)
                                negTags.Add(c.Tags[j]);
                        }
                    }

                    bool changed = false;
                    var cleaned = new List<RuleNode>(list.Count);
                    for (int i = 0; i < list.Count; i++)
                    {
                        var c = CleanConditionTree(list[i]);
                        if (c == null) { changed = true; continue; }
                        if (negTags.Count > 0
                            && string.Equals(c.Type, "TCardConditionalTag", StringComparison.Ordinal)
                            && !string.Equals(c.Operator, "None", StringComparison.OrdinalIgnoreCase)
                            && c.Tags != null)
                        {
                            var kept = c.Tags.Where(t => !negTags.Contains(t)).ToList();
                            if (kept.Count != c.Tags.Count)
                            {
                                changed = true;
                                if (kept.Count == 0)
                                    continue;
                                c.Tags = kept;
                            }
                        }
                        cleaned.Add(c);
                    }

                    if (changed)
                    {
                        if (cleaned.Count == 0) return null;
                        if (cleaned.Count == 1) return cleaned[0];
                        node.SetCompiledConditionList(cleaned);
                    }
                }
            }

            var singleCond = node.GetSingleCondition(GameDatabaseLoader.JsonOptions);
            if (singleCond != null)
            {
                var cleanedSingle = CleanConditionTree(singleCond);
                if (!ReferenceEquals(cleanedSingle, singleCond))
                    node.SetCompiledSingleCondition(cleanedSingle);
            }

            if (node.Target != null) CleanConditionTree(node.Target);
            if (node.Subject != null) CleanConditionTree(node.Subject);
            if (node.Source != null) CleanConditionTree(node.Source);
            if (node.Actions != null)
            {
                for (int i = 0; i < node.Actions.Count; i++)
                    CleanConditionTree(node.Actions[i]);
            }
            if (node.Triggers != null)
            {
                for (int i = 0; i < node.Triggers.Count; i++)
                    CleanConditionTree(node.Triggers[i]);
            }
            return node;
        }

        if (patch.AurasOverride != null)
        {
            foreach (var au in patch.AurasOverride.Values)
            {
                if (au == null) continue;
                CleanConditionTree(au.Action);
                if (au.Prerequisites != null)
                    for (int i = 0; i < au.Prerequisites.Count; i++)
                        CleanConditionTree(au.Prerequisites[i]);
            }
        }
        if (patch.AbilitiesOverride != null)
        {
            foreach (var ab in patch.AbilitiesOverride.Values)
            {
                if (ab == null) continue;
                CleanConditionTree(ab.Trigger);
                CleanConditionTree(ab.Action);
                if (ab.Prerequisites != null)
                    for (int i = 0; i < ab.Prerequisites.Count; i++)
                        CleanConditionTree(ab.Prerequisites[i]);
            }
        }
    }

    /// <summary>
    /// 修复两类历史狂怒缺陷：
    /// 1) 历史编译器曾将 "While/If you are Enraged" 误编为 TPlayerConditionalAttribute(Attribute="Rage", GreaterThan, 0)，
    ///    因进怒瞬间 Rage 会清零，导致未进怒时误生效、真进怒后反失效；统一修正为 Attribute="Enraged"；
    /// 2) Great Eagle [v20.3] 缺失「进怒时改造成 DamageAmount 伤害」分支、未狂怒前置与 FlyingTargets=2。
    /// </summary>
    private static void SanitizeEnragedPrerequisitesAndGreatEagle(CardPatchDefinition patch)
    {
        static void FixEnragedAttrInNode(RuleNode? node, bool allowFix)
        {
            if (node == null || !allowFix) return;
            if (string.Equals(node.Type, "TPlayerConditionalAttribute", StringComparison.Ordinal)
                && string.Equals(node.Attribute, "Rage", StringComparison.OrdinalIgnoreCase))
            {
                node.Attribute = "Enraged";
            }
            FixEnragedAttrInNode(node.Subject, allowFix);
            FixEnragedAttrInNode(node.GetSingleCondition(GameDatabaseLoader.JsonOptions), allowFix);
            var list = node.GetConditionList(GameDatabaseLoader.JsonOptions);
            for (int i = 0; i < list.Count; i++)
                FixEnragedAttrInNode(list[i], allowFix);
        }

        string allEn = string.Concat(
            patch.ActiveTooltipsEn != null ? string.Join(" ", patch.ActiveTooltipsEn) : string.Empty,
            " ",
            patch.PassiveTooltipsEn != null ? string.Join(" ", patch.PassiveTooltipsEn) : string.Empty);

        if (patch.AurasOverride != null)
        {
            foreach (var au in patch.AurasOverride.Values)
            {
                if (au?.Prerequisites == null) continue;
                string txt = string.Concat(au.InternalDescription ?? string.Empty, " ", allEn);
                bool mentionsEnraged = txt.Contains("enraged", StringComparison.OrdinalIgnoreCase);
                if (!mentionsEnraged) continue;
                for (int i = 0; i < au.Prerequisites.Count; i++)
                    FixEnragedAttrInNode(au.Prerequisites[i], allowFix: true);
            }
        }
        if (patch.AbilitiesOverride != null)
        {
            foreach (var ab in patch.AbilitiesOverride.Values)
            {
                if (ab?.Prerequisites == null) continue;
                string txt = string.Concat(ab.InternalDescription ?? string.Empty, " ", allEn);
                bool mentionsEnraged = txt.Contains("enraged", StringComparison.OrdinalIgnoreCase);
                if (!mentionsEnraged) continue;
                for (int i = 0; i < ab.Prerequisites.Count; i++)
                    FixEnragedAttrInNode(ab.Prerequisites[i], allowFix: true);
            }
        }

        // Great Eagle [v20.3] 专属补全兜底（兼容旧 pack 缓存与新编译包幂等运行）
        if (string.Equals(patch.TargetTemplateId?.Trim(), GreatEagleTemplateId, StringComparison.OrdinalIgnoreCase)
            && allEn.Contains("if you are Enraged", StringComparison.OrdinalIgnoreCase)
            && allEn.Contains("Damage instead", StringComparison.OrdinalIgnoreCase))
        {
            if (patch.TierAttributeOverrides != null)
            {
                foreach (var tierAttrs in patch.TierAttributeOverrides.Values)
                {
                    if (tierAttrs != null && !tierAttrs.ContainsKey("FlyingTargets"))
                        tierAttrs["FlyingTargets"] = 2.0;
                }
            }

            if (patch.AbilitiesOverride != null)
            {
                static RuleNode MakeEnragedPrereq(bool wantEnraged)
                {
                    var cond = new RuleNode
                    {
                        Type = "TPlayerConditionalAttribute",
                        Attribute = "Enraged",
                        ComparisonOperator = wantEnraged ? "GreaterThan" : "Equal"
                    };
                    cond.SetCompiledComparisonValueNode(CreateFixedValue(0.0));
                    var subj = new RuleNode
                    {
                        Type = "TTargetPlayerRelative",
                        TargetMode = "Self"
                    };
                    subj.SetCompiledSingleCondition(cond);
                    return new RuleNode
                    {
                        Type = "TPrerequisitePlayer",
                        Subject = subj
                    };
                }

                AbilityDefinition? flyingHealAb = null;
                bool hasEnragedDamageAb = false;
                foreach (var ab in patch.AbilitiesOverride.Values)
                {
                    if (ab == null || !string.Equals(ab.Trigger?.Type, "TTriggerOnItemUsed", StringComparison.Ordinal))
                        continue;
                    if (string.Equals(ab.Action?.Type, "TActionPlayerHeal", StringComparison.Ordinal))
                        flyingHealAb = ab;
                    else if (string.Equals(ab.Action?.Type, "TActionPlayerDamage", StringComparison.Ordinal))
                        hasEnragedDamageAb = true;
                }

                if (flyingHealAb != null)
                {
                    // 未狂怒时才回血，且动态读取 HealAmount（解除 Custom_0 静态绑定）
                    if (flyingHealAb.Action != null)
                        flyingHealAb.Action.ReferenceValue = null;
                    if (flyingHealAb.Prerequisites == null || flyingHealAb.Prerequisites.Count == 0)
                        flyingHealAb.Prerequisites = new List<RuleNode> { MakeEnragedPrereq(wantEnraged: false) };

                    if (!hasEnragedDamageAb)
                    {
                        string dmgId = patch.AbilitiesOverride.ContainsKey("3") ? "hist_fix_enraged_dmg" : "3";
                        patch.AbilitiesOverride[dmgId] = new AbilityDefinition
                        {
                            Id = dmgId,
                            Trigger = CloneRuleNode(flyingHealAb.Trigger),
                            ActiveIn = flyingHealAb.ActiveIn,
                            WorksIn = flyingHealAb.WorksIn,
                            Priority = flyingHealAb.Priority,
                            Prerequisites = new List<RuleNode> { MakeEnragedPrereq(wantEnraged: true) },
                            Action = new RuleNode
                            {
                                Type = "TActionPlayerDamage",
                                ReferenceValue = null,
                                Target = new RuleNode { Type = "TTargetPlayerRelative", TargetMode = "Opponent" }
                            },
                            InternalName = "HistFix_GreatEagleEnragedDamage",
                            InternalDescription = "When you use a Flying item, if you are Enraged, deal Damage instead"
                        };
                    }
                }
            }
        }
    }
}
