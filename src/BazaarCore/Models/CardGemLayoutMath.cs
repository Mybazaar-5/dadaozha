using System;

namespace BazaarCore.Models;

/// <summary>
/// BUG-N06 双端（PC C# + Android C++）唯一权威属性宝石多排紧凑布局纯数学内核（零 Unity 依赖，net8.0 / netstandard2.1 双兼容）。
/// 解决多附魔模式下 Small/Tiny（1 格）出现 3..7 枚、Medium（2 格）出现 5..7 枚、Large（3 格）出现 7 枚属性宝石时
/// 原版单行 HorizontalLayoutGroup 横向溢出遮挡邻卡的问题，绝不隐藏任何属性宝石。
/// </summary>
public static class CardGemLayoutMath
{
    public const int MaxSupportedGems = 7;

    /// <summary>每格卡框宽度相对于 1 枚原版默认宝石跨距（unitPitch）的比例（实拍 M26F1086F0417 验证：1 格 ≈ 2.0 枚原尺寸宝石）。</summary>
    public const float GemsPerCardSlot = 2.0f;

    /// <summary>单格卡框内安全包络系数（相对 unitPitch）：左右各留 ~2% 呼吸边距，严丝合缝落于卡框内、零遮挡邻卡。</summary>
    public const float SafeSlotEnvelopeFactor = 1.92f;

    /// <summary>双排模式下最大等比缩放上限（保证两排叠放紧凑利落，同时数字保持 80% 清晰可读）。</summary>
    public const float MaxTwoRowScale = 0.80f;

    /// <summary>双排模式下最小等比缩放安全下限。</summary>
    public const float MinTwoRowScale = 0.30f;

    /// <summary>同行相邻宝石横向间距比例（相对缩放后单枚宝石宽）。</summary>
    public const float HorizontalGapRatio = 0.04f;

    /// <summary>上下两排纵向间距比例（相对缩放后单枚宝石高），确保严格零纵向重叠。</summary>
    public const float VerticalGapRatio = 0.10f;

    /// <summary>下排相对原版单行中心 Y 的下移比例（相对行距 rowStepY），保证下排底边贴近原版底沿不压卡面主体。</summary>
    public const float BottomRowDownOffsetRatio = 0.28f;

    /// <summary>宝石视觉高宽比下限/默认/上限（对齐实机 Narwhal 实测 24px/46px=0.522 并留出清晰呼吸缝）。</summary>
    public const float MinGemAspectHeightRatio = 0.52f;
    public const float DefaultGemAspectHeightRatio = 0.55f;
    public const float MaxGemAspectHeightRatio = 0.72f;

    public readonly struct GemTransform3D
    {
        public float PosX { get; }
        public float PosY { get; }
        public float PosZ { get; }
        public float ScaleX { get; }
        public float ScaleY { get; }
        public float ScaleZ { get; }

        public GemTransform3D(float posX, float posY, float posZ, float scaleX, float scaleY, float scaleZ)
        {
            PosX = posX;
            PosY = posY;
            PosZ = posZ;
            ScaleX = scaleX;
            ScaleY = scaleY;
            ScaleZ = scaleZ;
        }
    }

    public readonly struct GemSlotPlacement
    {
        public int Index { get; }
        public int Row { get; }
        public int Column { get; }
        public float OffsetX { get; }
        public float OffsetY { get; }
        public float Scale { get; }

        public GemSlotPlacement(int index, int row, int column, float offsetX, float offsetY, float scale)
        {
            Index = index;
            Row = row;
            Column = column;
            OffsetX = offsetX;
            OffsetY = offsetY;
            Scale = scale;
        }
    }

    public readonly struct CardGemLayoutPlan
    {
        public bool IsMultiRow { get; }
        public int CardSlotWidth { get; }
        public int VisibleGemCount { get; }
        public int TopRowCount { get; }
        public int BottomRowCount { get; }
        public float UniformScale { get; }
        public float EffectiveGemWidth { get; }
        public float EffectiveGemHeight { get; }
        public float MaxAllowedEnvelopeWidth { get; }
        public float ActualEnvelopeWidth { get; }
        public float RowStepY { get; }
        public float TopRowOffsetY { get; }
        public float BottomRowOffsetY { get; }
        public GemSlotPlacement[] Placements { get; }

        public CardGemLayoutPlan(
            bool isMultiRow,
            int cardSlotWidth,
            int visibleGemCount,
            int topRowCount,
            int bottomRowCount,
            float uniformScale,
            float effectiveGemWidth,
            float effectiveGemHeight,
            float maxAllowedEnvelopeWidth,
            float actualEnvelopeWidth,
            float rowStepY,
            float topRowOffsetY,
            float bottomRowOffsetY,
            GemSlotPlacement[] placements)
        {
            IsMultiRow = isMultiRow;
            CardSlotWidth = cardSlotWidth;
            VisibleGemCount = visibleGemCount;
            TopRowCount = topRowCount;
            BottomRowCount = bottomRowCount;
            UniformScale = uniformScale;
            EffectiveGemWidth = effectiveGemWidth;
            EffectiveGemHeight = effectiveGemHeight;
            MaxAllowedEnvelopeWidth = maxAllowedEnvelopeWidth;
            ActualEnvelopeWidth = actualEnvelopeWidth;
            RowStepY = rowStepY;
            TopRowOffsetY = topRowOffsetY;
            BottomRowOffsetY = bottomRowOffsetY;
            Placements = placements ?? Array.Empty<GemSlotPlacement>();
        }
    }

    public static int ClampSlotWidth(int slotWidth)
    {
        if (slotWidth < 1) return 1;
        if (slotWidth > 3) return 3;
        return slotWidth;
    }

    /// <summary>
    /// 结合逻辑尺寸、物理卡框视觉尺寸与 Tiny 缩格标记推导有效槽宽（1/2/3 格）。
    /// </summary>
    public static int ResolveEffectiveSlotWidth(
        int cardSizeEnum,
        int visualCardSizeEnum = 0,
        bool isTiny = false,
        int templateSizeEnum = 0)
    {
        int effective = ClampSlotWidth(cardSizeEnum);
        if (visualCardSizeEnum >= 1 && visualCardSizeEnum <= 3 && visualCardSizeEnum < effective)
        {
            effective = visualCardSizeEnum;
        }
        if (isTiny && templateSizeEnum >= 2 && templateSizeEnum <= 3 && effective == templateSizeEnum)
        {
            effective = templateSizeEnum == 3 ? 2 : 1;
        }
        return effective;
    }

    /// <summary>单行最大可容纳原尺寸宝石数（1 格=2、2 格=4、3 格=6）。</summary>
    public static int GetSingleRowCapacity(int cardSlotWidth)
        => ClampSlotWidth(cardSlotWidth) * 2;

    /// <summary>是否超过单行容量并需要切换双排紧凑布局。</summary>
    public static bool ShouldUseTwoRowLayout(int cardSlotWidth, int visibleGemCount)
        => visibleGemCount > GetSingleRowCapacity(cardSlotWidth);

    /// <summary>计算 1 枚原版默认尺寸宝石在单行布局中的水平占宽（unitPitch）。</summary>
    public static float ComputeUnitPitch(float rawGemWidth, float defaultSpacing)
    {
        bool validW = !float.IsNaN(rawGemWidth) && !float.IsInfinity(rawGemWidth) && rawGemWidth > 0.001f;
        float sp = (float.IsNaN(defaultSpacing) || float.IsInfinity(defaultSpacing)) ? 0.0f : defaultSpacing;
        if (!validW)
        {
            return sp > 0.001f ? sp : 1.0f;
        }
        float pitch = rawGemWidth + sp;
        float minPitch = rawGemWidth * 0.60f;
        if (pitch < minPitch) pitch = minPitch;
        return pitch > 0.001f ? pitch : 1.0f;
    }

    /// <summary>计算单枚宝石有效视觉高度（防御 3D 预制体方形占位 RectTransform 导致上下排空隙失真）。</summary>
    public static float ComputeEffectiveGemHeight(float rawGemHeight, float unitPitch)
    {
        float pitch = (float.IsNaN(unitPitch) || float.IsInfinity(unitPitch) || unitPitch <= 0.001f)
            ? 1.0f
            : unitPitch;
        if (float.IsNaN(rawGemHeight) || float.IsInfinity(rawGemHeight) || rawGemHeight <= 0.001f)
        {
            return pitch * DefaultGemAspectHeightRatio;
        }
        float minH = pitch * MinGemAspectHeightRatio;
        float maxH = pitch * MaxGemAspectHeightRatio;
        if (rawGemHeight < minH) return minH;
        if (rawGemHeight > maxH) return maxH;
        return rawGemHeight;
    }

    /// <summary>根据容器 RectTransform 局部矩形与 HorizontalLayoutGroup.childAlignment（TextAnchor 0..8）求原版单行基线中心 Y。</summary>
    public static float ComputeBaselineCenterY(float rectY, float rectHeight, int textAnchorAlignment, float effectiveGemHeight)
    {
        if (float.IsNaN(rectY) || float.IsInfinity(rectY)) rectY = 0.0f;
        if (float.IsNaN(rectHeight) || float.IsInfinity(rectHeight) || rectHeight <= 0.001f)
        {
            return rectY;
        }
        float gemH = (float.IsNaN(effectiveGemHeight) || float.IsInfinity(effectiveGemHeight) || effectiveGemHeight <= 0.0f)
            ? 0.0f
            : effectiveGemHeight;
        if (textAnchorAlignment >= 0 && textAnchorAlignment <= 2)
        {
            return rectY + rectHeight - gemH * 0.5f;
        }
        if (textAnchorAlignment >= 6 && textAnchorAlignment <= 8)
        {
            return rectY + gemH * 0.5f;
        }
        return rectY + rectHeight * 0.5f;
    }

    /// <summary>原版单行水平总包络宽（用于对比验证越界幅度）。</summary>
    public static float ComputeVanillaSingleRowEnvelopeWidth(int visibleGemCount, float unitPitch)
    {
        if (visibleGemCount <= 0) return 0.0f;
        return visibleGemCount * unitPitch;
    }

    /// <summary>
    /// 计算双端统一属性宝石布局方案（3D 世界空间与 2D UI 像素空间等比通用）。
    /// </summary>
    public static CardGemLayoutPlan ComputeLayout(
        int cardSlotWidth,
        int visibleGemCount,
        float rawGemWidth,
        float rawGemHeight,
        float defaultSpacing)
    {
        int slotWidth = ClampSlotWidth(cardSlotWidth);
        float unitPitch = ComputeUnitPitch(rawGemWidth, defaultSpacing);
        float effGemH = ComputeEffectiveGemHeight(rawGemHeight, unitPitch);
        float maxAllowedWidth = slotWidth * SafeSlotEnvelopeFactor * unitPitch;

        if (visibleGemCount <= 0)
        {
            return new CardGemLayoutPlan(
                isMultiRow: false,
                cardSlotWidth: slotWidth,
                visibleGemCount: 0,
                topRowCount: 0,
                bottomRowCount: 0,
                uniformScale: 1.0f,
                effectiveGemWidth: unitPitch,
                effectiveGemHeight: effGemH,
                maxAllowedEnvelopeWidth: maxAllowedWidth,
                actualEnvelopeWidth: 0.0f,
                rowStepY: 0.0f,
                topRowOffsetY: 0.0f,
                bottomRowOffsetY: 0.0f,
                placements: Array.Empty<GemSlotPlacement>());
        }

        if (!ShouldUseTwoRowLayout(slotWidth, visibleGemCount))
        {
            var singlePlacements = new GemSlotPlacement[visibleGemCount];
            for (int i = 0; i < visibleGemCount; i++)
            {
                float ox = (i - (visibleGemCount - 1) * 0.5f) * unitPitch;
                singlePlacements[i] = new GemSlotPlacement(i, row: 0, column: i, offsetX: ox, offsetY: 0.0f, scale: 1.0f);
            }
            return new CardGemLayoutPlan(
                isMultiRow: false,
                cardSlotWidth: slotWidth,
                visibleGemCount: visibleGemCount,
                topRowCount: 0,
                bottomRowCount: visibleGemCount,
                uniformScale: 1.0f,
                effectiveGemWidth: unitPitch,
                effectiveGemHeight: effGemH,
                maxAllowedEnvelopeWidth: maxAllowedWidth,
                actualEnvelopeWidth: ComputeVanillaSingleRowEnvelopeWidth(visibleGemCount, unitPitch),
                rowStepY: 0.0f,
                topRowOffsetY: 0.0f,
                bottomRowOffsetY: 0.0f,
                placements: singlePlacements);
        }

        // 双排金字塔拆分：上排 floor(n/2)，下排 ceil(n/2)（3->1+2, 4->2+2, 5->2+3, 6->3+3, 7->3+4）
        int topCount = visibleGemCount / 2;
        int bottomCount = visibleGemCount - topCount;
        int maxPerRow = bottomCount;

        float rowWidthUnits = maxPerRow + (maxPerRow - 1) * HorizontalGapRatio;
        float fitScale = (slotWidth * SafeSlotEnvelopeFactor) / rowWidthUnits;
        float scale = fitScale;
        if (scale > MaxTwoRowScale) scale = MaxTwoRowScale;
        if (scale < MinTwoRowScale) scale = MinTwoRowScale;

        float stepX = scale * unitPitch * (1.0f + HorizontalGapRatio);
        float scaledGemH = scale * effGemH;
        float rowStepY = scaledGemH * (1.0f + VerticalGapRatio);
        float bottomY = -BottomRowDownOffsetRatio * rowStepY;
        float topY = bottomY + rowStepY;

        var placements = new GemSlotPlacement[visibleGemCount];
        for (int i = 0; i < topCount; i++)
        {
            float ox = (i - (topCount - 1) * 0.5f) * stepX;
            placements[i] = new GemSlotPlacement(i, row: 0, column: i, offsetX: ox, offsetY: topY, scale: scale);
        }
        for (int i = 0; i < bottomCount; i++)
        {
            int idx = topCount + i;
            float ox = (i - (bottomCount - 1) * 0.5f) * stepX;
            placements[idx] = new GemSlotPlacement(idx, row: 1, column: i, offsetX: ox, offsetY: bottomY, scale: scale);
        }

        float actualEnvelopeWidth = scale * unitPitch * rowWidthUnits;

        return new CardGemLayoutPlan(
            isMultiRow: true,
            cardSlotWidth: slotWidth,
            visibleGemCount: visibleGemCount,
            topRowCount: topCount,
            bottomRowCount: bottomCount,
            uniformScale: scale,
            effectiveGemWidth: unitPitch,
            effectiveGemHeight: effGemH,
            maxAllowedEnvelopeWidth: maxAllowedWidth,
            actualEnvelopeWidth: actualEnvelopeWidth,
            rowStepY: rowStepY,
            topRowOffsetY: topY,
            bottomRowOffsetY: bottomY,
            placements: placements);
    }

    /// <summary>
    /// 将抽象双排槽位投影为实际 Unity 局部坐标与缩放（PC C# / Android C++ 1:1 唯一真源）：
    ///   - 3D 卡面（is3DXzPlane=true，CardGemGroupController 平铺于 XZ 平面）：
    ///     宽 X 与高 Z 同步等比缩放（保留 Y 厚度防 3D 宝石体与顶面 TMP_Text Z-fighting），
    ///     法向 localPosition.y 严格维持基线不变，上下排纵向偏移写入 localPosition.z；
    ///   - 2D 预览（is3DXzPlane=false，CardGemSpriteGroupController 平铺于 XY 平面）：
    ///     宽 X 与高 Y 同步等比缩放（保留 Z），上下排纵向偏移写入 localPosition.y。
    /// </summary>
    public static GemTransform3D ProjectPlacementToLocalTransform(
        GemSlotPlacement slot,
        bool is3DXzPlane,
        float baseScaleX,
        float baseScaleY,
        float baseScaleZ,
        float baselinePosY,
        float baselinePosZ,
        float centerX,
        float base2DY,
        float rectCenterX,
        float rectCenterY,
        float screenUpZSign = 1.0f)
    {
        float signZ = screenUpZSign < 0.0f ? -1.0f : 1.0f;
        if (is3DXzPlane)
        {
            float sx = baseScaleX * slot.Scale;
            float sy = baseScaleY;
            float sz = baseScaleZ * slot.Scale;
            float px = centerX + slot.OffsetX - rectCenterX * sx;
            float py = baselinePosY;
            float pz = baselinePosZ + signZ * slot.OffsetY;
            return new GemTransform3D(px, py, pz, sx, sy, sz);
        }
        else
        {
            float sx = baseScaleX * slot.Scale;
            float sy = baseScaleY * slot.Scale;
            float sz = baseScaleZ;
            float px = centerX + slot.OffsetX - rectCenterX * sx;
            float py = base2DY + slot.OffsetY - rectCenterY * sy;
            float pz = baselinePosZ;
            return new GemTransform3D(px, py, pz, sx, sy, sz);
        }
    }
}
