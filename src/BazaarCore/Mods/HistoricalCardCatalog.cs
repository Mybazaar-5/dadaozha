using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarCore.Models;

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
