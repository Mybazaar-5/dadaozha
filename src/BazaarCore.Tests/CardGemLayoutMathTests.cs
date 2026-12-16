using System;
using System.Linq;
using BazaarCore.Models;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// BUG-N06 属性宝石双排紧凑布局数学不变量回归测试（PC C# 与 Android C++ 1:1 对等公式）：
/// 验证 Small(1 格) / Medium(2 格) / Large(3 格) × 1..7 枚宝石下：
///   1. 绝不隐藏任何属性宝石；
///   2. 单行可容纳时完整保留原版单行布局（Small &lt;= 2 / Medium &lt;= 4 / Large &lt;= 6）；
///   3. 超过单行容量时自动拆为上下两排居中紧凑布局，水平总包络严格落在卡框内且同行/跨行零重叠、下排不压卡面主体；
///   4. 3D 世界空间与 2D UI 像素空间坐标等比不变，对象池回退/Tiny 缩格判定正确。
/// </summary>
public sealed class CardGemLayoutMathTests
{
    private const float WorldGemWidth = 0.80f;
    private const float WorldGemHeight = 0.46f;
    private const float WorldDefaultSpacing = 0.22f; // 对齐原版 CardGemControllerBase._defaultGemSpacing

    private const float UiGemWidth = 80.0f;
    private const float UiGemHeight = 48.0f;
    private const float UiDefaultSpacing = 8.0f;

    [Fact]
    public void VanillaBaseline_SmallCardWith4Gems_OverflowsSingleSlotWidth()
    {
        float unitPitch = CardGemLayoutMath.ComputeUnitPitch(WorldGemWidth, WorldDefaultSpacing);
        float singleSlotFrameWidth = 1 * CardGemLayoutMath.GemsPerCardSlot * unitPitch;
        float vanilla4GemWidth = CardGemLayoutMath.ComputeVanillaSingleRowEnvelopeWidth(4, unitPitch);

        // 实拍截图 M26F1086F0417 复现：原版 Small×4 单行宽度为卡框的 200%，左右各溢出 1 整枚宝石
        Assert.True(vanilla4GemWidth > singleSlotFrameWidth * 1.9f);
    }

    [Theory]
    [InlineData(1, 1, false, 0, 1)]
    [InlineData(1, 2, false, 0, 2)]
    [InlineData(1, 3, true, 1, 2)]
    [InlineData(1, 4, true, 2, 2)]
    [InlineData(1, 5, true, 2, 3)]
    [InlineData(1, 6, true, 3, 3)]
    [InlineData(1, 7, true, 3, 4)]
    [InlineData(2, 1, false, 0, 1)]
    [InlineData(2, 2, false, 0, 2)]
    [InlineData(2, 3, false, 0, 3)]
    [InlineData(2, 4, false, 0, 4)]
    [InlineData(2, 5, true, 2, 3)]
    [InlineData(2, 6, true, 3, 3)]
    [InlineData(2, 7, true, 3, 4)]
    [InlineData(3, 1, false, 0, 1)]
    [InlineData(3, 2, false, 0, 2)]
    [InlineData(3, 3, false, 0, 3)]
    [InlineData(3, 4, false, 0, 4)]
    [InlineData(3, 5, false, 0, 5)]
    [InlineData(3, 6, false, 0, 6)]
    [InlineData(3, 7, true, 3, 4)]
    public void ComputeLayout_AllSizesAndGemCounts_SatisfiesEnvelopeAndNonOverlapInvariants(
        int cardSlotWidth,
        int gemCount,
        bool expectedMultiRow,
        int expectedTopRowCount,
        int expectedBottomRowCount)
    {
        var plan = CardGemLayoutMath.ComputeLayout(
            cardSlotWidth,
            gemCount,
            WorldGemWidth,
            WorldGemHeight,
            WorldDefaultSpacing);

        Assert.Equal(expectedMultiRow, plan.IsMultiRow);
        Assert.Equal(expectedMultiRow, CardGemLayoutMath.ShouldUseTwoRowLayout(cardSlotWidth, gemCount));
        Assert.Equal(gemCount, plan.VisibleGemCount);
        Assert.Equal(gemCount, plan.Placements.Length); // 硬约束：绝不隐藏任何属性宝石
        Assert.Equal(expectedTopRowCount, plan.TopRowCount);
        Assert.Equal(expectedBottomRowCount, plan.BottomRowCount);

        float unitPitch = CardGemLayoutMath.ComputeUnitPitch(WorldGemWidth, WorldDefaultSpacing);
        float physicalCardWidth = cardSlotWidth * CardGemLayoutMath.GemsPerCardSlot * unitPitch;

        if (!expectedMultiRow)
        {
            Assert.Equal(1.0f, plan.UniformScale, 4);
            Assert.True(plan.ActualEnvelopeWidth <= physicalCardWidth + 1e-4f);
            return;
        }

        // 双排模式硬断言
        Assert.InRange(plan.UniformScale, CardGemLayoutMath.MinTwoRowScale, CardGemLayoutMath.MaxTwoRowScale);
        Assert.True(
            plan.ActualEnvelopeWidth <= plan.MaxAllowedEnvelopeWidth + 1e-4f,
            $"slot={cardSlotWidth}, gems={gemCount}: actualWidth={plan.ActualEnvelopeWidth} > maxAllowed={plan.MaxAllowedEnvelopeWidth}");
        Assert.True(
            plan.ActualEnvelopeWidth < physicalCardWidth,
            $"slot={cardSlotWidth}, gems={gemCount}: actualWidth={plan.ActualEnvelopeWidth} >= physicalCardWidth={physicalCardWidth}");

        float scaledW = plan.UniformScale * plan.EffectiveGemWidth;
        float scaledH = plan.UniformScale * plan.EffectiveGemHeight;
        float halfFrame = physicalCardWidth * 0.5f;

        // 1. 每枚宝石完整落在物理卡框左右边界内
        foreach (var p in plan.Placements)
        {
            Assert.Equal(plan.UniformScale, p.Scale, 5);
            Assert.True(p.OffsetX - scaledW * 0.5f >= -halfFrame + 1e-4f, $"左越界: slot={cardSlotWidth}, gems={gemCount}, idx={p.Index}");
            Assert.True(p.OffsetX + scaledW * 0.5f <= halfFrame - 1e-4f, $"右越界: slot={cardSlotWidth}, gems={gemCount}, idx={p.Index}");
        }

        // 2. 上下排均严格水平居中且同行相邻宝石零重叠
        var topRow = plan.Placements.Where(p => p.Row == 0).OrderBy(p => p.Column).ToArray();
        var bottomRow = plan.Placements.Where(p => p.Row == 1).OrderBy(p => p.Column).ToArray();
        Assert.Equal(expectedTopRowCount, topRow.Length);
        Assert.Equal(expectedBottomRowCount, bottomRow.Length);

        Assert.Equal(0.0f, topRow.Sum(p => p.OffsetX), 4);
        Assert.Equal(0.0f, bottomRow.Sum(p => p.OffsetX), 4);

        for (int i = 1; i < topRow.Length; i++)
        {
            float dx = topRow[i].OffsetX - topRow[i - 1].OffsetX;
            Assert.True(dx > scaledW + 1e-5f, $"上排宝石重叠: dx={dx}, scaledW={scaledW}");
        }
        for (int i = 1; i < bottomRow.Length; i++)
        {
            float dx = bottomRow[i].OffsetX - bottomRow[i - 1].OffsetX;
            Assert.True(dx > scaledW + 1e-5f, $"下排宝石重叠: dx={dx}, scaledW={scaledW}");
        }

        // 3. 跨行严格纵向分离（上排在上方，零纵向重叠）且下排不深入遮挡卡面主体
        float topBottomEdge = plan.TopRowOffsetY - scaledH * 0.5f;
        float bottomTopEdge = plan.BottomRowOffsetY + scaledH * 0.5f;
        Assert.True(topBottomEdge > bottomTopEdge + 1e-5f, $"上下排纵向互压: topBottom={topBottomEdge}, bottomTop={bottomTopEdge}");

        float bottomLowerEdge = plan.BottomRowOffsetY - scaledH * 0.5f;
        Assert.True(
            bottomLowerEdge >= -0.70f * plan.EffectiveGemHeight,
            $"下排过度下探遮挡卡面主体: bottomLowerEdge={bottomLowerEdge}, effGemH={plan.EffectiveGemHeight}");
    }

    [Fact]
    public void ComputeLayout_CoordinateSpaceInvariance_MatchesBetween3DWorldAnd2DUi()
    {
        var plan3D = CardGemLayoutMath.ComputeLayout(1, 4, WorldGemWidth, WorldGemHeight, WorldDefaultSpacing);
        var plan2D = CardGemLayoutMath.ComputeLayout(1, 4, UiGemWidth, UiGemHeight, UiDefaultSpacing);

        Assert.True(plan3D.IsMultiRow);
        Assert.True(plan2D.IsMultiRow);
        Assert.Equal(plan3D.UniformScale, plan2D.UniformScale, 4);
        Assert.Equal(plan3D.TopRowCount, plan2D.TopRowCount);
        Assert.Equal(plan3D.BottomRowCount, plan2D.BottomRowCount);

        float ratio = plan2D.EffectiveGemWidth / plan3D.EffectiveGemWidth;
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(plan3D.Placements[i].OffsetX * ratio, plan2D.Placements[i].OffsetX, 2);
        }
    }

    [Theory]
    [InlineData(1, 0, false, 0, 1)]   // 普通 Small
    [InlineData(2, 0, false, 0, 2)]   // 普通 Medium
    [InlineData(3, 0, false, 0, 3)]   // 普通 Large
    [InlineData(2, 1, true, 2, 1)]    // Medium 变 Tiny，视觉框已缩为 Small -> 1 格
    [InlineData(2, 0, true, 2, 1)]    // Medium 变 Tiny，尚未更新 CardData.Size 时按模板缩为 1 格
    [InlineData(3, 0, true, 3, 2)]    // Large 变 Tiny -> 缩为 2 格
    [InlineData(1, 0, true, 1, 1)]    // Small 变 Tiny -> 保持 1 格
    [InlineData(2, 1, false, 2, 1)]   // 物理渲染卡框为 1 格时取更保守物理宽度
    public void ResolveEffectiveSlotWidth_HandlesTinyAndVisualFrame(
        int cardSize,
        int visualSize,
        bool isTiny,
        int templateSize,
        int expectedSlots)
    {
        int actual = CardGemLayoutMath.ResolveEffectiveSlotWidth(cardSize, visualSize, isTiny, templateSize);
        Assert.Equal(expectedSlots, actual);
    }

    [Fact]
    public void PoolReuseTransitions_RestoreSingleRowWhenGemCountDropsOrRecycledToWiderCard()
    {
        var small4 = CardGemLayoutMath.ComputeLayout(1, 4, WorldGemWidth, WorldGemHeight, WorldDefaultSpacing);
        var small2 = CardGemLayoutMath.ComputeLayout(1, 2, WorldGemWidth, WorldGemHeight, WorldDefaultSpacing);
        var medium3 = CardGemLayoutMath.ComputeLayout(2, 3, WorldGemWidth, WorldGemHeight, WorldDefaultSpacing);
        var small0 = CardGemLayoutMath.ComputeLayout(1, 0, WorldGemWidth, WorldGemHeight, WorldDefaultSpacing);

        Assert.True(small4.IsMultiRow);
        Assert.False(small2.IsMultiRow);
        Assert.Equal(1.0f, small2.UniformScale, 4);
        Assert.False(medium3.IsMultiRow);
        Assert.Equal(1.0f, medium3.UniformScale, 4);
        Assert.False(small0.IsMultiRow);
        Assert.Empty(small0.Placements);
    }

    [Theory]
    [InlineData(4, 1.0f)]
    [InlineData(5, 1.0f)]
    [InlineData(5, -1.0f)]
    public void ProjectPlacementToLocalTransform_3DXzPlane_ScalesXZAndSeparatesAlongZPreservingY(
        int gemCount,
        float screenUpZSign)
    {
        // 3D 组传 rawGemHeight=0f（由实测高宽比稳定推导，不受 XY RectTransform 占位高干扰）
        var plan = CardGemLayoutMath.ComputeLayout(1, gemCount, WorldGemWidth, 0f, WorldDefaultSpacing);
        Assert.True(plan.IsMultiRow);

        const float baseScaleX = 1.0f, baseScaleY = 1.0f, baseScaleZ = 1.0f;
        const float baselinePosY = 0.05f, baselinePosZ = 1.32f;

        var topTransforms = plan.Placements
            .Where(p => p.Row == 0)
            .Select(p => CardGemLayoutMath.ProjectPlacementToLocalTransform(
                p,
                is3DXzPlane: true,
                baseScaleX, baseScaleY, baseScaleZ,
                baselinePosY, baselinePosZ,
                centerX: 0f, base2DY: 0f,
                rectCenterX: 0f, rectCenterY: 0f,
                screenUpZSign: screenUpZSign))
            .ToArray();

        var bottomTransforms = plan.Placements
            .Where(p => p.Row == 1)
            .Select(p => CardGemLayoutMath.ProjectPlacementToLocalTransform(
                p,
                is3DXzPlane: true,
                baseScaleX, baseScaleY, baseScaleZ,
                baselinePosY, baselinePosZ,
                centerX: 0f, base2DY: 0f,
                rectCenterX: 0f, rectCenterY: 0f,
                screenUpZSign: screenUpZSign))
            .ToArray();

        float scaledH = plan.UniformScale * plan.EffectiveGemHeight;

        foreach (var t in topTransforms.Concat(bottomTransforms))
        {
            // 3D XZ 平面硬约束：X 与 Z 严格等比缩放（确保 3D 宝石体与旋转 TMP_Text 数字不压扁），Y 厚度不变防 Z-fighting
            Assert.Equal(plan.UniformScale, t.ScaleX, 5);
            Assert.Equal(baseScaleY, t.ScaleY, 5);
            Assert.Equal(plan.UniformScale, t.ScaleZ, 5);
            // 法向 Y 严格维持基线不变（杜绝上排沿相机法向悬空遮挡下排）
            Assert.Equal(baselinePosY, t.PosY, 5);
        }

        // 上下排沿 Z 轴按 screenUpZSign 严格分离，间距大于缩放后单枚高度（零纵向重叠）
        float dzSigned = (topTransforms[0].PosZ - bottomTransforms[0].PosZ) * screenUpZSign;
        Assert.True(dzSigned > scaledH + 1e-4f, $"3D Z 轴分离不足: dzSigned={dzSigned}, scaledH={scaledH}");
    }

    [Fact]
    public void ProjectPlacementToLocalTransform_2DXyPlane_ScalesXYAndSeparatesAlongYPreservingZ()
    {
        var plan = CardGemLayoutMath.ComputeLayout(1, 4, UiGemWidth, UiGemHeight, UiDefaultSpacing);
        Assert.True(plan.IsMultiRow);

        const float baselinePosZ = -0.1f;
        var top = CardGemLayoutMath.ProjectPlacementToLocalTransform(
            plan.Placements[0],
            is3DXzPlane: false,
            1f, 1f, 1f,
            baselinePosY: 0f, baselinePosZ: baselinePosZ,
            centerX: 0f, base2DY: 10f,
            rectCenterX: 0f, rectCenterY: 0f);
        var bottom = CardGemLayoutMath.ProjectPlacementToLocalTransform(
            plan.Placements[2],
            is3DXzPlane: false,
            1f, 1f, 1f,
            baselinePosY: 0f, baselinePosZ: baselinePosZ,
            centerX: 0f, base2DY: 10f,
            rectCenterX: 0f, rectCenterY: 0f);

        Assert.Equal(plan.UniformScale, top.ScaleX, 5);
        Assert.Equal(plan.UniformScale, top.ScaleY, 5);
        Assert.Equal(1.0f, top.ScaleZ, 5);
        Assert.Equal(baselinePosZ, top.PosZ, 5);
        Assert.Equal(baselinePosZ, bottom.PosZ, 5);
        Assert.True(top.PosY - bottom.PosY > plan.UniformScale * plan.EffectiveGemHeight + 1e-4f);
    }
}
