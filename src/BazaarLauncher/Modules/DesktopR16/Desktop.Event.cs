using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    Component eventSource7;
    string hover7;
    Component candidate16;
    string key16;
    object dto7;
    float leave7;
    GameObject masked7;

    static bool IsEventPreviewEnabled()
        => BazaarLauncherPlugin.AdvisorShowEventPreview == null
           || BazaarLauncherPlugin.AdvisorShowEventPreview.Value;

    void ClearEventPreview7(object m)
    {
        hover7 = null;
        dto7 = null;
        eventSource7 = null;
        key16 = null;
        candidate16 = null;
        if (masked7)
        {
            MaskObject6(masked7, false);
            masked7 = null;
        }
        if (m != null)
        {
            InvokeOn(m, "ClearEncounterPreviewState");
            if (Get(m, "_encounterPreviewGo") is GameObject panel && panel && panel.activeSelf)
                panel.SetActive(false);
        }
    }

    static bool DetailedStep16(JToken row) => row is JArray a && a.Count > 6 && a[6].ToString() == "True" && Str(a[0]) != "" && Str(a[1]).Contains("\n");

    void BindEvent7(Component src, object obj)
    {
        if (!IsEventPreviewEnabled())
        {
            hover7 = null;
            eventSource7 = null;
            key16 = null;
            candidate16 = null;
            dto7 = null;
            return;
        }
        string id = Get(obj, "TemplateId")?.ToString()?.ToLowerInvariant();
        key16 = (obj?.GetType().Name is "EventEncounterCard" or "PedestalEncounterCard") ? id : null;
        candidate16 = key16 == null ? null : src;
        if (id == null || events?[id] is not JArray && !(obj?.GetType().Name == "EncounterStepCard" && DetailedStep16(events?["flow56"]?[id])) || obj?.GetType().Name == "CombatEncounterCard")
        {
            hover7 = null;
            eventSource7 = null;
            return;
        }
        if (hover7 == id && eventSource7 == src) return;
        hover7 = id;
        eventSource7 = src;
        dto7 = null;
        leave7 = 0;
        Debug.Log("[PC-R16] hover " + obj.GetType().Name + " " + id);
    }

    void SyncEvent7(object m)
    {
        if (!IsEventPreviewEnabled())
        {
            ClearEventPreview7(m);
            return;
        }
        var panel = Get(m, "_encounterPreviewGo") as GameObject;
        GameObject mask = eventSource7 && eventSource7 == tooltip && panel && panel.activeInHierarchy && dto7 != null && Get(m, "_activeEncounterPreview") == dto7 ? eventSource7.gameObject : null;
        if (!mask && candidate16 && tooltip == candidate16 && candidate16.gameObject.activeInHierarchy && panel && panel.activeInHierarchy)
        {
            var native = Get(m, "_activeEncounterPreview");
            if (native != null && string.Equals(Get(native, "TemplateId")?.ToString(), key16, StringComparison.OrdinalIgnoreCase))
            {
                bool extra = Get(native, "Choices") is IList rows && rows.Count > 0;
                mask = extra ? candidate16.gameObject : panel;
            }
        }
        if (hover7 != null && Get(m, "_previewBannerGo") is GameObject banner && banner && banner.activeSelf) banner.SetActive(false);
        if (masked7 == mask) return;
        if (masked7) MaskObject6(masked7, false);
        masked7 = mask;
        if (mask) MaskObject6(mask, true);
    }

    internal static void OnHostDismissEncounterPreview()
    {
        if (!self) return;
        self.hover7 = null;
        self.dto7 = null;
        self.eventSource7 = null;
        self.key16 = null;
        self.candidate16 = null;
        if (self.masked7)
        {
            self.MaskObject6(self.masked7, false);
            self.masked7 = null;
        }
    }

    internal static bool OnHostTickEncounterPreview(object mod, bool storageOpen, bool inCombat, bool inPostCombat)
    {
        try
        {
            if (!IsEventPreviewEnabled())
            {
                if (self)
                {
                    self.ClearEventPreview7(mod);
                }
                else if (mod != null)
                {
                    InvokeOn(mod, "ClearEncounterPreviewState");
                    if (Get(mod, "_encounterPreviewGo") is GameObject panel && panel && panel.activeSelf)
                        panel.SetActive(false);
                }
                return false;
            }
            return !self || self.Native7(mod, storageOpen || inCombat || inPostCombat);
        }
        catch (Exception ex)
        {
            Error(ex);
            if (self) self.hover7 = null;
            return true;
        }
    }

    bool Native7(object m, bool blocked)
    {
        if (!IsEventPreviewEnabled())
        {
            ClearEventPreview7(m);
            return false;
        }
        if (hover7 == null) return true;
        var panel = Get(m, "_encounterPreviewGo") as GameObject;
        bool live = eventSource7 && tooltip == eventSource7 && eventSource7.gameObject.activeInHierarchy;
        if (live) leave7 = 0;
        else if (leave7 == 0) leave7 = Time.unscaledTime + .3f;
        if (blocked || !panel || actions5 || Get(m, "_wasInRun") is not true ||
            (!live && (dto7 == null || Time.unscaledTime > leave7 && Get(m, "_encounterPreviewPanelHovered") is not true)) ||
            Equals(Get(m, "_encounterDismissedTemplateId"), hover7) ||
            Call(advisor, "ReadIsModalOverlayBlockingWorldOverlays") is true || Call(advisor, "IsAnyCardDragging") is true)
        {
            hover7 = null;
            dto7 = null;
            eventSource7 = null;
            return true;
        }
        if (dto7 == null || Get(m, "_activeEncounterPreview") != dto7)
        {
            var prior = Get(m, "_activeEncounterPreview");
            dto7 = new AdvisorEncounterPreviewDto { TemplateId = hover7 };
            Set(m, "_activeEncounterPreview", dto7);
            try
            {
                Prepare(m);
                if (dto7 != lastEvent || summary == null) { hover7 = null; dto7 = null; return true; }
                InvokeOn(m, "ApplyEncounterPreviewToUi");
            }
            finally
            {
                if (dto7 == null || dto7 != lastEvent) Set(m, "_activeEncounterPreview", prior);
            }
        }
        if (!panel.activeSelf) panel.SetActive(true);
        Decorate(m);
        return false;
    }
}
