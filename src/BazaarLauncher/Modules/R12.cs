using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.InputSystem;
using UnityEngine.EventSystems;
using UnityEngine.Playables;
using HarmonyLib;
using BazaarLauncher.Modules;
using D = BazaarLauncher.Modules.DesktopR16.Desktop;
using Hud = BazaarLauncher.Modules.CombatAdvisorHudModule;

namespace BazaarLauncher;

/// <summary>
/// R12 / R12-RIGHT：棋盘揭示加速、军师悬停预览防闪烁/防晚到错配、右侧事件详情定位与滚轮接管。
/// </summary>
internal static class R12
{
    static object itemDriver, skillDriver;
    static Hud host;
    static Component anchor;
    static Component lastCard;
    static string lastKey;
    static ScrollRect active;
    static float hoverUntil;
    static string exitId;
    static HoverPreviewStateMachine exiting;
    static int exitFrame;
    static bool started;
    static int wheelFrame;
    static Image nativeFrame;
    static Image background;
    static Sprite priorSprite;
    static Image.Type priorType;
    static Color priorColor;
    static bool anchored;
    static Vector2 frozen;
    static bool pendingScrollReset;

    // 保留原版异步队列、绑定校验、动画器与完成回调，仅加速仍在播放的根节点。
    public static bool Board(object board)
    {
        try
        {
            if (board != null && BazaarLauncherPlugin.SkipBoardRevealEffect?.Value == true)
            {
                var f = AccessTools.Field(board.GetType(), "cardRevealAnimationDriver");
                if (f != null) itemDriver = f.GetValue(board);
                else skillDriver = AccessTools.Field(board.GetType(), "skillRevealAnimationDriver")?.GetValue(board);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[R12] reveal fallback " + e.Message);
        }
        return true;
    }

    public static void Driver(object driver, Task task)
    {
        if (driver == null || task == null || task.IsCompleted
            || (!ReferenceEquals(driver, itemDriver) && !ReferenceEquals(driver, skillDriver)))
        {
            return;
        }
        try
        {
            if (BazaarLauncherPlugin.SkipBoardRevealEffect?.Value != true) return;
            var boxed = AccessTools.Field(driver.GetType(), "_playableGraph")?.GetValue(driver);
            if (boxed is not PlayableGraph graph || !graph.IsValid() || !graph.IsPlaying()) return;
            for (int i = 0; i < graph.GetRootPlayableCount(); i++)
            {
                var root = graph.GetRootPlayable(i);
                if (root.IsValid() && root.GetSpeed() > 0 && !root.IsDone())
                {
                    root.SetSpeed(Math.Max(60.0, root.GetSpeed()));
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[R12] native playback retained " + e.Message);
        }
    }

    public static bool Exit(HoverPreviewStateMachine sm, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) id = sm.HoveredInstanceId;
        if (string.IsNullOrEmpty(id) || !sm.IsStillTargeting(id)) return false;
        if (exiting != sm || exitId != id)
        {
            exitFrame = Time.frameCount;
            exitId = id;
            exiting = sm;
        }
        return false;
    }

    public static void Enter(HoverPreviewStateMachine sm, string id)
    {
        if (sm == exiting && !string.IsNullOrWhiteSpace(id))
        {
            exiting = null;
            exitId = null;
        }
    }

    static string waiting;
    static int generation;
    static float deadline;

    public static void Switch(Hud m)
    {
        waiting = null;
        m.CancelPreviewRequestAndClear();
        var sm = m._hoverSm;
        bool expanded = m._previewBannerGo && m._previewBannerGo.activeInHierarchy;
        bool strip = m._collapsedPreviewStripGo && m._collapsedPreviewStripGo.activeInHierarchy;
        if ((!expanded && !strip) || !Hud.IsHoverPreviewFeatureEnabled()
            || !sm.HasHover || !sm.HoveredInstanceId.StartsWith("itm_", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        var list = D.Get(D.Get(m, "_latestState"), "Candidates") as System.Collections.IList;
        string title = null;
        if (list != null)
        {
            foreach (object entry in list)
            {
                if (string.Equals(D.Get(entry, "InstanceId") as string, sm.HoveredInstanceId, StringComparison.OrdinalIgnoreCase))
                {
                    title = D.Get(entry, "Name") as string;
                    break;
                }
            }
        }
        waiting = sm.HoveredInstanceId;
        generation = m._previewRequestSeq;
        deadline = Time.unscaledTime + 0.65f;
        if (expanded)
        {
            if (m._previewBannerTitleText) m._previewBannerTitleText.text = string.IsNullOrWhiteSpace(title) ? "预览" : "预览 " + title;
            if (m._previewBannerDetailText) m._previewBannerDetailText.text = "正在计算…\n\u00a0";
        }
        if (strip && m._collapsedPreviewStripText)
        {
            m._collapsedPreviewStripText.text = "<color=#EA80FC><b>" + (string.IsNullOrWhiteSpace(title) ? "预览" : title) + "</b></color>\n正在计算…";
        }
    }

    public static bool Strip(AdvisorPreviewResponseDto p, Hud m)
    {
        return Visible(p) != null || (m._collapsedPreviewStripGo != null && m._collapsedPreviewStripGo.activeSelf && Holding(m));
    }

    static bool Holding(Hud m)
    {
        // 防抖后 Dispatch 会递增一次序号；Consume 仍会严格校验返回的精确序号。
        return waiting != null
            && (generation == m._previewRequestSeq || generation + 1 == m._previewRequestSeq)
            && m._activePreview == null
            && m._hoverSm.IsStillTargeting(waiting)
            && Hud.IsHoverPreviewFeatureEnabled()
            && Time.unscaledTime < deadline;
    }

    public static void Hide(GameObject go, bool value, Hud m)
    {
        if (go != null && !Holding(m)) go.SetActive(value);
    }

    public static void Format(Hud m)
    {
        if (D.self && D.self.statsModule == m) D.self.Banner5();
    }

    public static void Tick(Hud m)
    {
        if (waiting != null && !Holding(m))
        {
            waiting = null;
            m._previewDirty = true;
        }
        if (exiting != null && m._hoverSm == exiting && Time.frameCount > exitFrame + 1)
        {
            var id = exitId;
            exiting = null;
            exitId = null;
            if (m._hoverSm.OnHoverExit(id)) m.CancelPreviewRequestAndClear();
        }
    }

    public static AdvisorPreviewResponseDto Visible(AdvisorPreviewResponseDto p)
    {
        if (p == null || !p.Ok) return null;
        if ((p.CandidateType?.IndexOf("event", StringComparison.OrdinalIgnoreCase) >= 0
                || p.ActionNote?.StartsWith("选择事件", StringComparison.Ordinal) == true)
            && p.DeltaDamage == 0 && p.DeltaDefense == 0 && p.DeltaKillTimeMs == 0)
        {
            return null;
        }
        return p;
    }

    // 异步回包在 Unity 主线程提交，提交前二次校验序号与目标卡 ID。
    static AdvisorPreviewResponseDto ready;
    static Hud readyHost;
    static string readyId;
    static int readySeq;

    public static void Publish(Hud m, AdvisorPreviewResponseDto p, int gen, string id)
    {
        lock (typeof(R12))
        {
            if (gen != Volatile.Read(ref m._previewRequestSeq)) return;
            readyHost = m;
            ready = p;
            readySeq = gen;
            readyId = id;
        }
    }

    public static void Consume(Hud m)
    {
        lock (typeof(R12))
        {
            if (ready == null || m != readyHost) return;
            if (readySeq == m._previewRequestSeq
                && m._hoverSm.IsStillTargeting(readyId)
                && (string.IsNullOrEmpty(ready.CandidateInstanceId)
                    || string.Equals(ready.CandidateInstanceId, readyId, StringComparison.OrdinalIgnoreCase)))
            {
                waiting = null;
                m._activePreview = ready;
                m._previewDirty = true;
            }
            ready = null;
            readyHost = null;
            readyId = null;
        }
    }

    public static void Install()
    {
        if (started) return;
        started = true;
        try
        {
            var method = AccessTools.Method(typeof(UnityEngine.InputSystem.UI.InputSystemUIInputModule), "ProcessPointerScroll");
            if (method != null)
            {
                new Harmony("ddz.179.r12.scroll").Patch(method, prefix: new HarmonyMethod(typeof(R12), nameof(Route)));
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[R12] native scroll only " + e.Message);
        }
    }

    static Camera Cam(Canvas c) => c && c.renderMode != RenderMode.ScreenSpaceOverlay ? c.worldCamera : null;

    static bool Over(RectTransform r, Vector2 p)
    {
        return r && r.gameObject.activeInHierarchy
            && RectTransformUtility.RectangleContainsScreenPoint(r, p, Cam(r.GetComponentInParent<Canvas>()));
    }

    static bool OwnWheel(Vector2 p)
    {
        if (host == null || !active || !active.isActiveAndEnabled || !active.content || !active.viewport
            || !D.IsEventPreviewEnabled() || !host._encounterPreviewGo || !host._encounterPreviewGo.activeInHierarchy
            || !host._wasInRun || active.content.rect.height <= active.viewport.rect.height + 1f
            || !string.Equals(host._activeEncounterPreview?.TemplateId, lastKey, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return Over(host._encounterPreviewRt, p)
            || (lastCard && lastCard.gameObject.activeInHierarchy
                && (host._encounterCardHovered || D.Get(lastCard, "IsCursorOverCard") is true));
    }

    static bool Wheel(Vector2 p)
    {
        var mouse = Mouse.current;
        if (mouse == null || Mathf.Abs(mouse.scroll.ReadValue().y) < 0.001f || !OwnWheel(p)) return false;
        if (wheelFrame == Time.frameCount) return true;
        float delta = mouse.scroll.ReadValue().y;
        float ticks = Mathf.Abs(delta) > 8f ? delta / 120f : delta;
        float excess = active.content.rect.height - active.viewport.rect.height;
        active.StopMovement();
        active.verticalNormalizedPosition = Mathf.Clamp01(active.verticalNormalizedPosition + ticks * 60f / excess);
        wheelFrame = Time.frameCount;
        return true;
    }

    public static bool Route(PointerEventData __1)
    {
        try
        {
            if (__1 is not UnityEngine.InputSystem.UI.ExtendedPointerEventData e || e.device is not Mouse) return true;
            return !Wheel(__1.position);
        }
        catch
        {
            return true;
        }
    }

    static void Restore()
    {
        if (background)
        {
            background.sprite = priorSprite;
            background.type = priorType;
            background.color = priorColor;
        }
        background = null;
        nativeFrame = null;
        priorSprite = null;
    }

    static void Reset()
    {
        if (active) active.StopMovement();
        active = null;
        host = null;
        anchor = null;
        lastKey = null;
        lastCard = null;
        anchored = false;
        pendingScrollReset = false;
        Restore();
    }

    static void Skin(Component source, RectTransform panel)
    {
        var img = source ? D.Get(source, "activeTooltipFrame") as Image : null;
        if (!img || !img.sprite || nativeFrame == img) return;
        Restore();
        var bg = panel.GetComponent<Image>();
        if (!bg) return;
        nativeFrame = img;
        background = bg;
        priorSprite = bg.sprite;
        priorType = bg.type;
        priorColor = bg.color;
        bg.sprite = img.sprite;
        bg.type = img.type;
        bg.color = img.color;
    }

    public static void Layout(D d, object mod)
    {
        try
        {
            var m = mod as Hud;
            var mouse = Mouse.current;
            if (m == null || mouse == null || !D.IsEventPreviewEnabled()
                || !m._encounterPreviewGo || !m._encounterPreviewGo.activeInHierarchy
                || m._activeEncounterPreview == null || !m._encounterPreviewRt || !m._wasInRun)
            {
                if (host != null) Reset();
                return;
            }
            var panel = m._encounterPreviewRt;
            var parent = panel.parent as RectTransform;
            var src = d.eventSource7 ? d.eventSource7 : d.candidate16;
            var key = m._activeEncounterPreview.TemplateId;
            if (!parent || string.IsNullOrEmpty(key)) return;
            var p = mouse.position.ReadValue();
            Component card = null;
            if (m._selectedEncounterRef != null && string.Equals(m._selectedEncounterTemplateId, key, StringComparison.OrdinalIgnoreCase))
            {
                m._selectedEncounterRef.TryGetTarget(out card);
            }
            if (!card && src && (src != anchor || !lastCard || key != lastKey))
            {
                var data = D.Get(D.Get(src, "CurrentTooltipData"), "CardInstance");
                if (data != null) card = d.Ctrl178(data) as Component;
            }
            if (!card && key == lastKey && (!src || src == anchor)) card = lastCard;
            bool changed = m != host || lastKey != key || (card && card != lastCard) || (src && anchor != src && !card);
            if (changed)
            {
                Reset();
                host = m;
                lastKey = key;
                lastCard = card;
                anchor = src;
                pendingScrollReset = true;
                hoverUntil = Time.unscaledTime + 0.32f;
            }
            if (src) anchor = src;
            active = m._encounterPreviewScroll?.ScrollRect;
            bool onPanel = anchored && Over(panel, p);
            bool onSource = m._encounterCardHovered || (lastCard && lastCard.gameObject.activeInHierarchy && D.Get(lastCard, "IsCursorOverCard") is true);
            if (onSource || onPanel) hoverUntil = Time.unscaledTime + 0.25f;
            m._encounterPreviewPanelHovered = onPanel;
            if (lastCard && !lastCard.gameObject.activeInHierarchy)
            {
                m.DismissCurrentEncounterPreview();
                Reset();
                return;
            }
            if (!onPanel && !onSource && Time.unscaledTime > hoverUntil && !m.IsTrackedEncounterTooltipLocked()
                && (!src || d.tooltip != src || lastCard))
            {
                m.DismissCurrentEncounterPreview();
                Reset();
                return;
            }
            // R12-RIGHT：保留 Desktop 右侧测量位置 d.position7，仅同步原生框体皮肤与锚点。
            if (!anchored || (!onPanel && onSource))
            {
                Skin(src, panel);
                anchored = true;
                frozen = d.position7;
            }
            d.position7 = frozen;
            panel.anchoredPosition = frozen;
            if (pendingScrollReset && active && active.content)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
                active.StopMovement();
                active.verticalNormalizedPosition = 1f;
                pendingScrollReset = false;
            }
            Wheel(p);
        }
        catch (Exception e)
        {
            Reset();
            Debug.LogWarning("[R12] layout fallback " + e.Message);
        }
    }
}
