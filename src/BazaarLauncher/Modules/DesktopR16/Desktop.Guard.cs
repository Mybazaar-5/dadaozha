using System;
using System.Collections;
using System.Linq;
using UnityEngine;

namespace BazaarLauncher.Modules.DesktopR16;

internal sealed partial class Desktop
{
    Component primary, oldItem;
    object lastView, oldCard, seenMonster;
    float changedAt, monsterStart, nextCheck;
    bool triedMonster;
    Type dataType;

    static object InvokeOn(object target, string name, params object[] args)
    {
        return target?.GetType().GetMethods(flags).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == args.Length)?.Invoke(target, args);
    }

    void Follow(Component ctrl, object card)
    {
        primary = ctrl;
        var view = Get(ctrl, "CurrentTooltipData");
        if (ReferenceEquals(view, lastView)) return;
        lastView = view;
        seenMonster = null;
        triedMonster = false;
        monsterStart = 0;
        if (card == null) return;
        if (card.GetType().Name == "ItemCard")
        {
            oldItem = null;
            oldCard = null;
            changedAt = 0;
            dataType ??= ctrl.GetType().Assembly.GetType("TheBazaar.Data");
            var target = InvokeOn(Get(dataType, "CardAndSkillLookup"), "GetCardController", card) as Component;
            if (target && target.GetType().Name == "ItemController" && Get(target, "IsPlayerBoard") is true)
            {
                oldCard = card;
                oldItem = target;
            }
        }
        else if (oldItem && card.GetType().Name.EndsWith("EncounterCard", StringComparison.Ordinal))
        {
            changedAt = Time.unscaledTime + .55f;
        }
        if (card.GetType().Name == "CombatEncounterCard") seenMonster = view;
    }

    static bool AnyShown(ICollection list)
    {
        foreach (var row in list)
            if (row is Component c && c && c.gameObject.activeInHierarchy) return true;
        return false;
    }

    void Guard()
    {
        if (!primary || !primary.gameObject.activeInHierarchy || Time.unscaledTime < nextCheck || (changedAt <= 0 && seenMonster == null)) return;
        nextCheck = Time.unscaledTime + .075f;
        if (!ReferenceEquals(lastView, Get(primary, "CurrentTooltipData"))) { changedAt = 0; seenMonster = null; return; }
        if (changedAt > 0 && Time.unscaledTime >= changedAt)
        {
            changedAt = 0;
            var v = oldItem;
            oldItem = null;
            if (v && v.gameObject.activeInHierarchy && Get(v, "CardData") == oldCard && Get(v, "IsPlayerBoard") is true &&
                Get(v, "IsDragging") is false && Get(v.GetType().BaseType, "IsAnyCardDragging") is false && Get(v, "IsPurchasedFromClick") is false &&
                Get(v, "IsCursorOverCard") is false && Get(v, "SocketScale") is Vector3 home && home.x > 0 &&
                v.transform.localScale.x > home.x * 1.04f && Get(primary, "IsLocked") is false)
            {
                InvokeOn(v, "Move");
            }
            oldCard = null;
        }
        if (seenMonster == null || triedMonster) return;
        var board = Get(primary, "_monsterBoardTooltip") as Component;
        if (!board || !board.gameObject.activeInHierarchy || Get(board, "_showing") is not true) { monsterStart = 0; return; }
        if (monsterStart == 0) { monsterStart = Time.unscaledTime; return; }
        if (Time.unscaledTime - monsterStart < .23f) return;
        triedMonster = true;
        var renderer = Get(primary, "_monsterBoardRenderer");
        if (Get(renderer, "_view") != (object)board || InvokeOn(renderer, "ShouldShow") is not true) return;
        if (!(Get(board, "_activeCards") is ICollection a) || !(Get(board, "_activeSkills") is ICollection b) || AnyShown(a) || AnyShown(b)) return;
        var monster = Get(lastView, "Monster");
        var player = Get(monster, "Player");
        int cardsCount = (Get(Get(player, "Hand"), "Items") as ICollection)?.Count ?? 0;
        int skillCount = (int?)Get(Get(player, "Skills"), "Count") ?? 0;
        if (cardsCount + skillCount == 0) return;
        if (a.Count >= cardsCount && b.Count >= skillCount) InvokeOn(board, "Show", .1f);
        else InvokeOn(renderer, "BuildDisplay", monster, lastView);
    }
}
