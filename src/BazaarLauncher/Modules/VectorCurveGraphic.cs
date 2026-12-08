using System;
using UnityEngine;
using UnityEngine.UI;

namespace BazaarLauncher.Modules;

/// <summary>
/// 曲线面板展示模式。
/// </summary>
internal enum CurveChartMode
{
    Combined = 0,
    Damage = 1,
    Defense = 2,
}

/// <summary>
/// 平台无关的曲线轴刻度与坐标映射纯算法核（零 Unity 依赖，便于单元测试与未来安卓插件复用）。
/// </summary>
internal static class VectorCurveMath
{
    internal const int MaxBuckets = 120;
    internal const int DefaultStepMs = 500;

    /// <summary>将曲线数值映射至 [0, 1] 归一化纵坐标（支持线性轴与 log10(1+v) 对数轴）。</summary>
    internal static float MapValueToNormalizedY(float value, float axisMax, bool logScale)
    {
        if (axisMax <= 1e-4f || value <= 0f) return 0f;
        float clamped = value > axisMax ? axisMax : value;
        if (!logScale)
        {
            return clamped / axisMax;
        }

        double denom = Math.Log10(1.0 + axisMax);
        if (denom <= 1e-6) return 0f;
        double num = Math.Log10(1.0 + clamped);
        float norm = (float)(num / denom);
        return norm < 0f ? 0f : (norm > 1f ? 1f : norm);
    }

    /// <summary>将原始峰值规整为易读的坐标轴上界（避免刻度抖动）。</summary>
    internal static float ComputeNiceAxisMax(float rawMax, bool logScale)
    {
        if (float.IsNaN(rawMax) || float.IsInfinity(rawMax) || rawMax <= 10f)
        {
            return 100f;
        }

        float padded = rawMax * (logScale ? 1.15f : 1.08f);
        double magnitude = Math.Pow(10.0, Math.Floor(Math.Log10(padded)));
        double residual = padded / magnitude;

        double niceMult;
        if (residual <= 1.0) niceMult = 1.0;
        else if (residual <= 1.2) niceMult = 1.2;
        else if (residual <= 1.5) niceMult = 1.5;
        else if (residual <= 2.0) niceMult = 2.0;
        else if (residual <= 2.5) niceMult = 2.5;
        else if (residual <= 3.0) niceMult = 3.0;
        else if (residual <= 4.0) niceMult = 4.0;
        else if (residual <= 5.0) niceMult = 5.0;
        else if (residual <= 6.0) niceMult = 6.0;
        else if (residual <= 8.0) niceMult = 8.0;
        else niceMult = 10.0;

        return (float)(niceMult * magnitude);
    }

    /// <summary>将窗口秒数规整为合法桶数（每桶 500ms，支持 1-60s，最多 120 桶）。</summary>
    internal static int ComputeVisibleBucketCount(int windowSeconds, int stepMs = DefaultStepMs)
    {
        int clampedSec = windowSeconds < 1 ? 1 : (windowSeconds > 60 ? 60 : windowSeconds);
        int safeStep = stepMs > 0 ? stepMs : DefaultStepMs;
        int buckets = (clampedSec * 1000 + safeStep - 1) / safeStep;
        if (buckets < 2) buckets = 2;
        if (buckets > MaxBuckets) buckets = MaxBuckets;
        return buckets;
    }

    /// <summary>反算归一化 Y 位置对应的数值（用于显示纵轴中间刻度）。</summary>
    internal static float UnmapNormalizedY(float normalizedY, float axisMax, bool logScale)
    {
        if (axisMax <= 1e-4f || normalizedY <= 0f) return 0f;
        float t = normalizedY > 1f ? 1f : normalizedY;
        if (!logScale) return axisMax * t;
        double denom = Math.Log10(1.0 + axisMax);
        return (float)(Math.Pow(10.0, denom * t) - 1.0);
    }
}

/// <summary>
/// 零分配自定义 uGUI 矢量曲线控件（继承 MaskableGraphic，直接写 VertexHelper 三角面片）：
///   - 内部固定预分配 120 桶（0-60s，每桶 500ms）数据缓冲与屏幕顶点缓冲，稳态每帧 0 GC；
///   - 支持总伤害/三构成堆叠面积（直伤/灼烧/剧毒）、总防御/五构成堆叠面积（护盾/上限/治疗/再生/吸血）；
///   - 支持木桩血量基准横虚线、斩杀交点竖虚线、以及第 4 条亮紫红悬停预览曲线（#E040FB）；
///   - 支持线性轴 / Log 轴切换与 15/30/45/60s 时间窗动态裁切；
///   - 折线带双侧 1px 抗锯齿羽化边与平滑斜接转角，无需 Texture2D.SetPixels。
/// </summary>
internal sealed class VectorCurveGraphic : MaskableGraphic
{
    internal const int MaxBuckets = VectorCurveMath.MaxBuckets;

    // ── 巴扎暗金曲线调色板 ────────────────────────────────────────────────────
    private static readonly Color32 ColGrid = new(178, 143, 52, 36);
    private static readonly Color32 ColAxisBorder = new(186, 149, 58, 92);

    private static readonly Color32 ColDamageLine = new(244, 96, 86, 255);
    private static readonly Color32 ColDamageFillTop = new(244, 96, 86, 58);
    private static readonly Color32 ColDamageFillBot = new(244, 96, 86, 8);

    private static readonly Color32 ColDirectTop = new(232, 93, 74, 120);
    private static readonly Color32 ColDirectBot = new(232, 93, 74, 38);
    private static readonly Color32 ColBurnTop = new(245, 158, 11, 128);
    private static readonly Color32 ColBurnBot = new(245, 158, 11, 42);
    private static readonly Color32 ColPoisonTop = new(74, 222, 128, 124);
    private static readonly Color32 ColPoisonBot = new(74, 222, 128, 40);

    private static readonly Color32 ColDefenseLine = new(56, 189, 248, 255);
    private static readonly Color32 ColDefenseFillTop = new(56, 189, 248, 56);
    private static readonly Color32 ColDefenseFillBot = new(56, 189, 248, 8);

    private static readonly Color32 ColShieldTop = new(56, 189, 248, 124);
    private static readonly Color32 ColShieldBot = new(56, 189, 248, 38);
    private static readonly Color32 ColHpGainTop = new(251, 191, 36, 118);
    private static readonly Color32 ColHpGainBot = new(251, 191, 36, 34);
    private static readonly Color32 ColHealTop = new(52, 211, 153, 118);
    private static readonly Color32 ColHealBot = new(52, 211, 153, 34);
    private static readonly Color32 ColRegenTop = new(163, 230, 53, 112);
    private static readonly Color32 ColRegenBot = new(163, 230, 53, 32);
    private static readonly Color32 ColLifestealTop = new(251, 113, 133, 118);
    private static readonly Color32 ColLifestealBot = new(251, 113, 133, 34);

    private static readonly Color32 ColBaseline = new(237, 199, 87, 168);
    private static readonly Color32 ColKillLine = new(255, 138, 61, 224);

    // 第 4 条紫红悬停预览曲线（#E040FB 亮紫红）
    internal static readonly Color ColPreviewMagenta = new(0.878f, 0.251f, 0.984f, 1f);
    private static readonly Color32 ColPreviewMain = new(224, 64, 251, 255);
    private static readonly Color32 ColPreviewGlow = new(224, 64, 251, 76);
    private static readonly Color32 ColPreviewDefSecondary = new(234, 128, 252, 200);
    private static readonly Color32 ColPreviewKill = new(224, 64, 251, 205);

    // ── 预分配固定长度曲线数据缓冲（零每帧分配）────────────────────────────
    private readonly float[] _directDmg = new float[MaxBuckets];
    private readonly float[] _burnDmg = new float[MaxBuckets];
    private readonly float[] _poisonDmg = new float[MaxBuckets];
    private readonly float[] _totalDmg = new float[MaxBuckets];

    private readonly float[] _shield = new float[MaxBuckets];
    private readonly float[] _hpMaxGain = new float[MaxBuckets];
    private readonly float[] _effHeal = new float[MaxBuckets];
    private readonly float[] _effRegen = new float[MaxBuckets];
    private readonly float[] _effLifesteal = new float[MaxBuckets];
    private readonly float[] _totalDef = new float[MaxBuckets];

    private readonly float[] _previewDmg = new float[MaxBuckets];
    private readonly float[] _previewDef = new float[MaxBuckets];

    // ── 预分配网格构建临时缓冲（含起点 0s，共 MaxBuckets + 1 点）─────────────
    private readonly float[] _xs = new float[MaxBuckets + 1];
    private readonly float[] _ys = new float[MaxBuckets + 1];
    private readonly float[] _stackBase = new float[MaxBuckets + 1];
    private readonly float[] _stackTop = new float[MaxBuckets + 1];

    private int _seriesLength;
    private int _stepMs = VectorCurveMath.DefaultStepMs;
    private bool _hasSeriesData;
    private bool _hasPreviewDmg;
    private bool _hasPreviewDef;

    private CurveChartMode _mode = CurveChartMode.Combined;
    private bool _stackedAreaMode;
    private bool _logScale;
    private int _windowSeconds = 30;
    private bool _showBaseline = true;
    private bool _showKillLine = true;
    private float _targetDummyHealth;
    private int _killTimeMs = -1;
    private int _previewKillTimeMs = -1;
    private float _axisMax = 100f;

    internal CurveChartMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            RecalculateAxisMax();
            SetVerticesDirty();
        }
    }

    internal bool StackedAreaMode
    {
        get => _stackedAreaMode;
        set
        {
            if (_stackedAreaMode == value) return;
            _stackedAreaMode = value;
            SetVerticesDirty();
        }
    }

    internal bool LogScale
    {
        get => _logScale;
        set
        {
            if (_logScale == value) return;
            _logScale = value;
            RecalculateAxisMax();
            SetVerticesDirty();
        }
    }

    internal int WindowSeconds
    {
        get => _windowSeconds;
        set
        {
            int clamped = value < 1 ? 1 : (value > 60 ? 60 : value);
            if (_windowSeconds == clamped) return;
            _windowSeconds = clamped;
            RecalculateAxisMax();
            SetVerticesDirty();
        }
    }

    internal bool ShowBaseline
    {
        get => _showBaseline;
        set
        {
            if (_showBaseline == value) return;
            _showBaseline = value;
            RecalculateAxisMax();
            SetVerticesDirty();
        }
    }

    internal bool ShowKillLine
    {
        get => _showKillLine;
        set
        {
            if (_showKillLine == value) return;
            _showKillLine = value;
            SetVerticesDirty();
        }
    }

    internal float AxisMax => _axisMax;
    internal int SeriesLength => _seriesLength;
    internal bool HasPreview => _hasPreviewDmg || _hasPreviewDef;

    protected override void Awake()
    {
        base.Awake();
        raycastTarget = false;
    }

    /// <summary>写入基线伤害/防御与分解曲线数据（内部拷贝至固定数组，不保留外部引用）。</summary>
    internal void SetBoardCurves(
        int stepMs,
        float[] directDmg,
        float[] burnDmg,
        float[] poisonDmg,
        float[] totalDmg,
        float[] shield,
        float[] hpMaxGain,
        float[] effHeal,
        float[] effRegen,
        float[] effLifesteal,
        float[] totalDef,
        float targetDummyHealth,
        int killTimeMs)
    {
        _stepMs = stepMs > 0 ? stepMs : VectorCurveMath.DefaultStepMs;
        int len = 0;
        len = Math.Max(len, CopyIntoBuffer(directDmg, _directDmg));
        len = Math.Max(len, CopyIntoBuffer(burnDmg, _burnDmg));
        len = Math.Max(len, CopyIntoBuffer(poisonDmg, _poisonDmg));
        len = Math.Max(len, CopyIntoBuffer(totalDmg, _totalDmg));
        len = Math.Max(len, CopyIntoBuffer(shield, _shield));
        len = Math.Max(len, CopyIntoBuffer(hpMaxGain, _hpMaxGain));
        len = Math.Max(len, CopyIntoBuffer(effHeal, _effHeal));
        len = Math.Max(len, CopyIntoBuffer(effRegen, _effRegen));
        len = Math.Max(len, CopyIntoBuffer(effLifesteal, _effLifesteal));
        len = Math.Max(len, CopyIntoBuffer(totalDef, _totalDef));

        // 若总曲线缺失但分解曲线存在，自动补算总曲线（零额外分配）
        if ((totalDmg == null || totalDmg.Length == 0) && len > 0)
        {
            for (int i = 0; i < len; i++)
            {
                _totalDmg[i] = _directDmg[i] + _burnDmg[i] + _poisonDmg[i];
            }
        }
        if ((totalDef == null || totalDef.Length == 0) && len > 0)
        {
            for (int i = 0; i < len; i++)
            {
                _totalDef[i] = _shield[i] + _hpMaxGain[i] + _effHeal[i] + _effRegen[i] + _effLifesteal[i];
            }
        }

        _seriesLength = len;
        _hasSeriesData = len > 0;
        _targetDummyHealth = targetDummyHealth > 0f ? targetDummyHealth : 0f;
        _killTimeMs = killTimeMs;

        RecalculateAxisMax();
        SetVerticesDirty();
    }

    /// <summary>设置第 4 条亮紫红悬停预览曲线（#E040FB）。</summary>
    internal void SetPreviewCurves(float[] previewDmg, float[] previewDef, int previewKillTimeMs)
    {
        int dLen = CopyIntoBuffer(previewDmg, _previewDmg);
        int defLen = CopyIntoBuffer(previewDef, _previewDef);
        _hasPreviewDmg = dLen > 0;
        _hasPreviewDef = defLen > 0;
        _previewKillTimeMs = previewKillTimeMs;
        RecalculateAxisMax();
        SetVerticesDirty();
    }

    /// <summary>清除第 4 条悬停预览曲线。</summary>
    internal void ClearPreview()
    {
        if (!_hasPreviewDmg && !_hasPreviewDef && _previewKillTimeMs < 0) return;
        Array.Clear(_previewDmg, 0, MaxBuckets);
        Array.Clear(_previewDef, 0, MaxBuckets);
        _hasPreviewDmg = false;
        _hasPreviewDef = false;
        _previewKillTimeMs = -1;
        RecalculateAxisMax();
        SetVerticesDirty();
    }

    /// <summary>清空全部曲线缓冲。</summary>
    internal void ClearAll()
    {
        Array.Clear(_directDmg, 0, MaxBuckets);
        Array.Clear(_burnDmg, 0, MaxBuckets);
        Array.Clear(_poisonDmg, 0, MaxBuckets);
        Array.Clear(_totalDmg, 0, MaxBuckets);
        Array.Clear(_shield, 0, MaxBuckets);
        Array.Clear(_hpMaxGain, 0, MaxBuckets);
        Array.Clear(_effHeal, 0, MaxBuckets);
        Array.Clear(_effRegen, 0, MaxBuckets);
        Array.Clear(_effLifesteal, 0, MaxBuckets);
        Array.Clear(_totalDef, 0, MaxBuckets);
        Array.Clear(_previewDmg, 0, MaxBuckets);
        Array.Clear(_previewDef, 0, MaxBuckets);
        _seriesLength = 0;
        _hasSeriesData = false;
        _hasPreviewDmg = false;
        _hasPreviewDef = false;
        _targetDummyHealth = 0f;
        _killTimeMs = -1;
        _previewKillTimeMs = -1;
        _axisMax = 100f;
        SetVerticesDirty();
    }

    private static int CopyIntoBuffer(float[] src, float[] dst)
    {
        Array.Clear(dst, 0, dst.Length);
        if (src == null || src.Length == 0) return 0;
        int n = src.Length < dst.Length ? src.Length : dst.Length;
        for (int i = 0; i < n; i++)
        {
            float v = src[i];
            dst[i] = (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) ? 0f : v;
        }
        // 若源数组比 MaxBuckets 短，尾部保留末值避免截断陡降（累积曲线语义）
        if (n > 0 && n < dst.Length)
        {
            float tail = dst[n - 1];
            for (int i = n; i < dst.Length; i++) dst[i] = tail;
        }
        return n;
    }

    private void RecalculateAxisMax()
    {
        int visibleBuckets = VectorCurveMath.ComputeVisibleBucketCount(_windowSeconds, _stepMs);
        float maxVal = 0f;

        if (_hasSeriesData)
        {
            for (int i = 0; i < visibleBuckets; i++)
            {
                if (_mode != CurveChartMode.Defense)
                {
                    if (_totalDmg[i] > maxVal) maxVal = _totalDmg[i];
                    float sumD = _directDmg[i] + _burnDmg[i] + _poisonDmg[i];
                    if (sumD > maxVal) maxVal = sumD;
                }
                if (_mode != CurveChartMode.Damage)
                {
                    if (_totalDef[i] > maxVal) maxVal = _totalDef[i];
                    float sumF = _shield[i] + _hpMaxGain[i] + _effHeal[i] + _effRegen[i] + _effLifesteal[i];
                    if (sumF > maxVal) maxVal = sumF;
                }
            }
        }

        if (_hasPreviewDmg && _mode != CurveChartMode.Defense)
        {
            for (int i = 0; i < visibleBuckets; i++)
            {
                if (_previewDmg[i] > maxVal) maxVal = _previewDmg[i];
            }
        }

        if (_hasPreviewDef && _mode != CurveChartMode.Damage)
        {
            for (int i = 0; i < visibleBuckets; i++)
            {
                if (_previewDef[i] > maxVal) maxVal = _previewDef[i];
            }
        }

        if (_showBaseline && _targetDummyHealth > maxVal && _mode != CurveChartMode.Defense)
        {
            maxVal = _targetDummyHealth;
        }

        _axisMax = VectorCurveMath.ComputeNiceAxisMax(maxVal, _logScale);
    }

    protected override void OnPopulateMesh(VertexHelper vh)
    {
        vh.Clear();

        Rect rect = rectTransform.rect;
        if (rect.width < 8f || rect.height < 8f) return;

        const float padL = 4f;
        const float padR = 4f;
        const float padT = 6f;
        const float padB = 4f;

        float xMin = rect.xMin + padL;
        float xMax = rect.xMax - padR;
        float yMin = rect.yMin + padB;
        float yMax = rect.yMax - padT;
        float plotW = xMax - xMin;
        float plotH = yMax - yMin;
        if (plotW < 4f || plotH < 4f) return;

        // 1. 网格与坐标轴边框
        DrawGridAndAxes(vh, xMin, yMin, xMax, yMax, plotW, plotH);

        int visibleBuckets = VectorCurveMath.ComputeVisibleBucketCount(_windowSeconds, _stepMs);
        int pointCount = visibleBuckets + 1; // 索引 0 表示 t=0s (值 0)，索引 1..visibleBuckets 对应桶 0..visibleBuckets-1
        float invBuckets = 1f / visibleBuckets;
        for (int i = 0; i < pointCount; i++)
        {
            _xs[i] = xMin + (plotW * (i * invBuckets));
        }

        // 2. 木桩血量基准横虚线（在曲线下方绘制，避免遮挡曲线）
        if (_showBaseline && _targetDummyHealth > 0f && _mode != CurveChartMode.Defense)
        {
            float baseNormY = VectorCurveMath.MapValueToNormalizedY(_targetDummyHealth, _axisMax, _logScale);
            float baseY = yMin + baseNormY * plotH;
            AddDashedSegment(vh, xMin, baseY, xMax, baseY, 1.2f, 6f, 4f, ColBaseline);
        }

        // 3. 主曲线与堆叠填充面积
        if (_hasSeriesData)
        {
            if (_mode == CurveChartMode.Damage)
            {
                if (_stackedAreaMode)
                {
                    DrawDamageStackedAreas(vh, pointCount, yMin, plotH);
                }
                else
                {
                    FillSeriesY(_totalDmg, pointCount, yMin, plotH);
                    AddSingleSeriesArea(vh, pointCount, yMin, ColDamageFillTop, ColDamageFillBot);
                }
                FillSeriesY(_totalDmg, pointCount, yMin, plotH);
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 2.0f, ColDamageLine);
            }
            else if (_mode == CurveChartMode.Defense)
            {
                if (_stackedAreaMode)
                {
                    DrawDefenseStackedAreas(vh, pointCount, yMin, plotH);
                }
                else
                {
                    FillSeriesY(_totalDef, pointCount, yMin, plotH);
                    AddSingleSeriesArea(vh, pointCount, yMin, ColDefenseFillTop, ColDefenseFillBot);
                }
                FillSeriesY(_totalDef, pointCount, yMin, plotH);
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 2.0f, ColDefenseLine);
            }
            else // Combined
            {
                FillSeriesY(_totalDef, pointCount, yMin, plotH);
                if (_stackedAreaMode)
                {
                    AddSingleSeriesArea(vh, pointCount, yMin, ColDefenseFillTop, ColDefenseFillBot);
                }
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 1.9f, ColDefenseLine);

                FillSeriesY(_totalDmg, pointCount, yMin, plotH);
                if (_stackedAreaMode)
                {
                    AddSingleSeriesArea(vh, pointCount, yMin, ColDamageFillTop, ColDamageFillBot);
                }
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 2.1f, ColDamageLine);
            }
        }

        // 4. 斩杀交点竖虚线（基线）
        float windowMs = _windowSeconds * 1000f;
        if (_showKillLine && _killTimeMs > 0 && _killTimeMs <= windowMs && _mode != CurveChartMode.Defense)
        {
            float kx = xMin + plotW * (_killTimeMs / windowMs);
            AddDashedSegment(vh, kx, yMin, kx, yMax, 1.4f, 5f, 3.5f, ColKillLine);
            if (_showBaseline && _targetDummyHealth > 0f)
            {
                float ky = yMin + VectorCurveMath.MapValueToNormalizedY(_targetDummyHealth, _axisMax, _logScale) * plotH;
                AddDiamondMarker(vh, kx, ky, 4.0f, ColKillLine);
            }
        }

        // 5. 第 4 条紫红悬停预览曲线（#E040FB 亮紫红，带柔和发光底边 + 预览斩杀竖线）
        if (_hasPreviewDmg || _hasPreviewDef)
        {
            if (_mode == CurveChartMode.Defense && _hasPreviewDef)
            {
                FillSeriesY(_previewDef, pointCount, yMin, plotH);
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 4.2f, ColPreviewGlow);
                AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 2.3f, ColPreviewMain);
            }
            else
            {
                if (_mode == CurveChartMode.Combined && _hasPreviewDef)
                {
                    FillSeriesY(_previewDef, pointCount, yMin, plotH);
                    AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 1.4f, ColPreviewDefSecondary);
                }
                if (_hasPreviewDmg)
                {
                    FillSeriesY(_previewDmg, pointCount, yMin, plotH);
                    AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 4.2f, ColPreviewGlow);
                    AddAntiAliasedPolyline(vh, _xs, _ys, pointCount, 2.3f, ColPreviewMain);
                }
            }

            if (_showKillLine && _previewKillTimeMs > 0 && _previewKillTimeMs <= windowMs && _mode != CurveChartMode.Defense)
            {
                float pkx = xMin + plotW * (_previewKillTimeMs / windowMs);
                AddDashedSegment(vh, pkx, yMin, pkx, yMax, 1.4f, 4f, 3f, ColPreviewKill);
                if (_showBaseline && _targetDummyHealth > 0f)
                {
                    float pky = yMin + VectorCurveMath.MapValueToNormalizedY(_targetDummyHealth, _axisMax, _logScale) * plotH;
                    AddDiamondMarker(vh, pkx, pky, 4.2f, ColPreviewMain);
                }
            }
        }
    }

    private void DrawGridAndAxes(VertexHelper vh, float xMin, float yMin, float xMax, float yMax, float plotW, float plotH)
    {
        // 4 条横向网格线（25% / 50% / 75% / 100%）
        for (int r = 1; r <= 4; r++)
        {
            float gy = yMin + plotH * (r * 0.25f);
            AddAxisAlignedRect(vh, xMin, gy - 0.5f, xMax, gy + 0.5f, ColGrid);
        }

        // 纵向时间网格（按 3 等分：例如 30s -> 10s/20s/30s，或 4 等分）
        int cols = _windowSeconds == 45 ? 3 : 4;
        for (int c = 1; c <= cols; c++)
        {
            float gx = xMin + plotW * (c / (float)cols);
            AddAxisAlignedRect(vh, gx - 0.5f, yMin, gx + 0.5f, yMax, ColGrid);
        }

        // 左轴与底轴
        AddAxisAlignedRect(vh, xMin - 0.7f, yMin, xMin + 0.7f, yMax, ColAxisBorder);
        AddAxisAlignedRect(vh, xMin, yMin - 0.7f, xMax, yMin + 0.7f, ColAxisBorder);
    }

    private void FillSeriesY(float[] series, int pointCount, float yMin, float plotH)
    {
        _ys[0] = yMin;
        for (int i = 1; i < pointCount; i++)
        {
            float val = series[i - 1];
            float ny = VectorCurveMath.MapValueToNormalizedY(val, _axisMax, _logScale);
            _ys[i] = yMin + ny * plotH;
        }
    }

    private void DrawDamageStackedAreas(VertexHelper vh, int pointCount, float yMin, float plotH)
    {
        // 层 1：直伤
        _stackBase[0] = 0f;
        _stackTop[0] = 0f;
        for (int i = 1; i < pointCount; i++)
        {
            _stackBase[i] = 0f;
            _stackTop[i] = _directDmg[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColDirectTop, ColDirectBot);

        // 层 2：灼烧
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _burnDmg[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColBurnTop, ColBurnBot);

        // 层 3：剧毒
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _poisonDmg[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColPoisonTop, ColPoisonBot);
    }

    private void DrawDefenseStackedAreas(VertexHelper vh, int pointCount, float yMin, float plotH)
    {
        _stackBase[0] = 0f;
        _stackTop[0] = 0f;

        // 层 1：护盾
        for (int i = 1; i < pointCount; i++)
        {
            _stackBase[i] = 0f;
            _stackTop[i] = _shield[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColShieldTop, ColShieldBot);

        // 层 2：最大生命上限增益
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _hpMaxGain[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColHpGainTop, ColHpGainBot);

        // 层 3：有效治疗
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _effHeal[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColHealTop, ColHealBot);

        // 层 4：有效再生
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _effRegen[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColRegenTop, ColRegenBot);

        // 层 5：有效吸血
        for (int i = 1; i < pointCount; i++)
        {
            float b = _stackTop[i];
            _stackBase[i] = b;
            _stackTop[i] = b + _effLifesteal[i - 1];
        }
        AddStackedBand(vh, pointCount, yMin, plotH, ColLifestealTop, ColLifestealBot);
    }

    private void AddStackedBand(VertexHelper vh, int pointCount, float yMin, float plotH, Color32 topCol, Color32 botCol)
    {
        for (int i = 0; i < pointCount - 1; i++)
        {
            float b0 = _stackBase[i];
            float t0 = _stackTop[i];
            float b1 = _stackBase[i + 1];
            float t1 = _stackTop[i + 1];
            if (t0 <= b0 + 1e-4f && t1 <= b1 + 1e-4f) continue;

            float yb0 = yMin + VectorCurveMath.MapValueToNormalizedY(b0, _axisMax, _logScale) * plotH;
            float yt0 = yMin + VectorCurveMath.MapValueToNormalizedY(t0, _axisMax, _logScale) * plotH;
            float yb1 = yMin + VectorCurveMath.MapValueToNormalizedY(b1, _axisMax, _logScale) * plotH;
            float yt1 = yMin + VectorCurveMath.MapValueToNormalizedY(t1, _axisMax, _logScale) * plotH;

            AddQuad(vh,
                new Vector2(_xs[i], yb0),
                new Vector2(_xs[i], yt0),
                new Vector2(_xs[i + 1], yt1),
                new Vector2(_xs[i + 1], yb1),
                botCol, topCol, topCol, botCol);
        }
    }

    private void AddSingleSeriesArea(VertexHelper vh, int pointCount, float yMin, Color32 topCol, Color32 botCol)
    {
        for (int i = 0; i < pointCount - 1; i++)
        {
            float y0 = _ys[i];
            float y1 = _ys[i + 1];
            if (y0 <= yMin + 0.1f && y1 <= yMin + 0.1f) continue;

            AddQuad(vh,
                new Vector2(_xs[i], yMin),
                new Vector2(_xs[i], y0),
                new Vector2(_xs[i + 1], y1),
                new Vector2(_xs[i + 1], yMin),
                botCol, topCol, topCol, botCol);
        }
    }

    /// <summary>
    /// 写入带双侧 1px 抗锯齿羽化与平滑斜接转角的折线三角带（零 GC 分配）。
    /// </summary>
    private static void AddAntiAliasedPolyline(VertexHelper vh, float[] xs, float[] ys, int count, float thickness, Color32 col)
    {
        if (count < 2 || col.a == 0) return;

        float halfW = thickness * 0.5f;
        const float aaFeather = 0.85f;
        Color32 edgeZero = new Color32(col.r, col.g, col.b, 0);

        bool hasPrev = false;
        Vector2 prevEndLeft = default;
        Vector2 prevEndRight = default;

        for (int i = 0; i < count - 1; i++)
        {
            float ax = xs[i];
            float ay = ys[i];
            float bx = xs[i + 1];
            float by = ys[i + 1];

            float dx = bx - ax;
            float dy = by - ay;
            float lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-4f) continue;

            float invLen = 1f / Mathf.Sqrt(lenSq);
            float nx = -dy * invLen;
            float ny = dx * invLen;

            Vector2 offCore = new Vector2(nx * halfW, ny * halfW);
            Vector2 offOuter = new Vector2(nx * (halfW + aaFeather), ny * (halfW + aaFeather));

            Vector2 a = new Vector2(ax, ay);
            Vector2 b = new Vector2(bx, by);

            Vector2 aL = a + offCore;
            Vector2 aR = a - offCore;
            Vector2 bL = b + offCore;
            Vector2 bR = b - offCore;

            // 与前一段折点平滑衔接填充（消除尖角缺口）
            if (hasPrev)
            {
                AddTriangle(vh, a, prevEndLeft, aL, col);
                AddTriangle(vh, a, aR, prevEndRight, col);
            }

            // 实心主线带
            AddQuad(vh, aR, aL, bL, bR, col, col, col, col);

            // 上下双侧 1px 抗锯齿渐变羽化带
            Vector2 aLO = a + offOuter;
            Vector2 bLO = b + offOuter;
            AddQuad(vh, aL, aLO, bLO, bL, col, edgeZero, edgeZero, col);

            Vector2 aRO = a - offOuter;
            Vector2 bRO = b - offOuter;
            AddQuad(vh, aRO, aR, bR, bRO, edgeZero, col, col, edgeZero);

            prevEndLeft = bL;
            prevEndRight = bR;
            hasPrev = true;
        }
    }

    private static void AddDashedSegment(
        VertexHelper vh,
        float x0, float y0,
        float x1, float y1,
        float thickness,
        float dashLen,
        float gapLen,
        Color32 col)
    {
        float dx = x1 - x0;
        float dy = y1 - y0;
        float totalLen = Mathf.Sqrt(dx * dx + dy * dy);
        if (totalLen < 1f) return;

        float ux = dx / totalLen;
        float uy = dy / totalLen;
        float nx = -uy * (thickness * 0.5f);
        float ny = ux * (thickness * 0.5f);

        float pos = 0f;
        float stride = dashLen + gapLen;
        while (pos < totalLen)
        {
            float segEnd = pos + dashLen;
            if (segEnd > totalLen) segEnd = totalLen;

            float sx = x0 + ux * pos;
            float sy = y0 + uy * pos;
            float ex = x0 + ux * segEnd;
            float ey = y0 + uy * segEnd;

            AddQuad(vh,
                new Vector2(sx - nx, sy - ny),
                new Vector2(sx + nx, sy + ny),
                new Vector2(ex + nx, ey + ny),
                new Vector2(ex - nx, ey - ny),
                col, col, col, col);

            pos += stride;
        }
    }

    private static void AddDiamondMarker(VertexHelper vh, float cx, float cy, float r, Color32 col)
    {
        AddQuad(vh,
            new Vector2(cx, cy - r),
            new Vector2(cx - r, cy),
            new Vector2(cx, cy + r),
            new Vector2(cx + r, cy),
            col, col, col, col);
    }

    private static void AddAxisAlignedRect(VertexHelper vh, float x0, float y0, float x1, float y1, Color32 col)
    {
        AddQuad(vh,
            new Vector2(x0, y0),
            new Vector2(x0, y1),
            new Vector2(x1, y1),
            new Vector2(x1, y0),
            col, col, col, col);
    }

    private static void AddQuad(
        VertexHelper vh,
        Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3,
        Color32 c0, Color32 c1, Color32 c2, Color32 c3)
    {
        int idx = vh.currentVertCount;
        UIVertex v = UIVertex.simpleVert;

        v.position = new Vector3(p0.x, p0.y, 0f);
        v.color = c0;
        vh.AddVert(v);

        v.position = new Vector3(p1.x, p1.y, 0f);
        v.color = c1;
        vh.AddVert(v);

        v.position = new Vector3(p2.x, p2.y, 0f);
        v.color = c2;
        vh.AddVert(v);

        v.position = new Vector3(p3.x, p3.y, 0f);
        v.color = c3;
        vh.AddVert(v);

        vh.AddTriangle(idx, idx + 1, idx + 2);
        vh.AddTriangle(idx, idx + 2, idx + 3);
    }

    private static void AddTriangle(VertexHelper vh, Vector2 p0, Vector2 p1, Vector2 p2, Color32 col)
    {
        int idx = vh.currentVertCount;
        UIVertex v = UIVertex.simpleVert;
        v.color = col;

        v.position = new Vector3(p0.x, p0.y, 0f);
        vh.AddVert(v);

        v.position = new Vector3(p1.x, p1.y, 0f);
        vh.AddVert(v);

        v.position = new Vector3(p2.x, p2.y, 0f);
        vh.AddVert(v);

        vh.AddTriangle(idx, idx + 1, idx + 2);
    }
}
