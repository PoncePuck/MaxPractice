// ScoreboardFilter.cs - Keep MaxPractice's AI players off the Tab scoreboard.
//
// AI goalies, traffic dummies and passer AIs are real Player objects in PlayerManager -
// that is what lets them skate, hold position slots and show up in replays - so the
// scoreboard lists them alongside the humans. Six traffic dummies read as six players who
// just joined.
//
// GoalieAIManager already strips them from PlayerManager.GetPlayers/GetSpawnedPlayers,
// and that is where the fix looks like it should live. It isn't, for two reasons:
//
//   1. Those postfixes filter against MaxPracticePlugin.FakePlayers, a HashSet populated
//      by the SERVER-side spawn paths. On a connected client it is empty, so the filter
//      no-ops and every bot shows anyway. Only the host has ever had a clean scoreboard.
//
//   2. Widening those postfixes to match on client id instead is not safe. PlayerManager
//      .GetPlayerByClientId is implemented ON TOP of GetPlayers, so filtering by id there
//      would make the AI players unresolvable by id everywhere, on both sides. The
//      existing comment about brand-new fakes needing to survive one lookup is the same
//      hazard seen from the server end.
//
// So the scoreboard gets its own filter, scoped to the one method that draws it.
//
// On the current build UIScoreboard no longer has AddPlayer/StyleServer entry points to
// intercept. It is a retained view: any player event marks it dirty, and Render() then
// does
//
//     IReadOnlyList<Player> players = PlayerRegistry.GetPlayers();
//     playerRows.Reconcile(players);
//     playerRows.Sort(comparePlayers);
//     StyleServer(GlobalStateManager.Server, players.Count);
//
// so the rows and the "3/12" header both come from that single GetPlayers() call. We
// raise a flag for the duration of Render() and, while it is up, a GetPlayers postfix
// drops every fake player using the client-safe detector. Outside Render() the postfix
// does nothing, which keeps the by-id hazard from point 2 out of the picture.

using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace MaxPractice
{
    internal static class ScoreboardFilter
    {
        private static bool _warned;

        /// <summary>
        /// Every flavour of MaxPractice fake player. Resolved from the replicated
        /// OwnerClientId and username rather than the server-only FakePlayers set, so it
        /// gives the same answer on a client as it does on the host.
        /// </summary>
        internal static bool ShouldHide(Player player)
        {
            if (player == null) return false;
            if (!ConfigManager.Config.HideAIFromScoreboard) return false;

            try { return FakePlayerDetector.IsAnyFakePlayer(player); }
            catch { return false; }
        }

        /// <summary>True only while UIScoreboard.Render() is on the stack.</summary>
        internal static bool Rendering;

        internal static void Warn(Exception ex)
        {
            if (_warned) return;
            _warned = true;
            Debug.LogWarning($"[MaxPractice] Could not filter the scoreboard: {ex.Message}");
        }
    }

    /// <summary>Mark the span of a scoreboard redraw.</summary>
    [HarmonyPatch(typeof(UIScoreboard), "Render")]
    internal static class ScoreboardRenderPatch
    {
        internal static bool Prepare()
        {
            if (AccessTools.DeclaredMethod(typeof(UIScoreboard), "Render") != null) return true;

            Debug.LogWarning("[MaxPractice] UIScoreboard.Render not found — AI goalies and traffic " +
                             "dummies will be listed on the scoreboard as players.");
            return false;
        }

        private static void Prefix() => ScoreboardFilter.Rendering = true;

        // Finalizer rather than postfix: a throw inside Render must not leave the flag up,
        // or every later GetPlayers() call in the process would be filtered.
        private static void Finalizer() => ScoreboardFilter.Rendering = false;
    }

    /// <summary>
    /// While the scoreboard is drawing, hand it a roster without the bots. Both the rows
    /// and the header count are derived from this one list.
    /// </summary>
    [HarmonyPatch(typeof(PlayerRegistry), nameof(PlayerRegistry.GetPlayers))]
    internal static class ScoreboardRosterPatch
    {
        // Run after GoalieAIManager's server-side filter so we only pay for what is left.
        [HarmonyPriority(Priority.Low)]
        private static void Postfix(ref IReadOnlyList<Player> __result)
        {
            if (!ScoreboardFilter.Rendering || __result == null) return;

            try
            {
                int hidden = 0;
                for (int i = 0; i < __result.Count; i++)
                    if (ScoreboardFilter.ShouldHide(__result[i])) hidden++;

                if (hidden == 0) return;

                var visible = new List<Player>(__result.Count - hidden);
                for (int i = 0; i < __result.Count; i++)
                {
                    Player player = __result[i];
                    if (!ScoreboardFilter.ShouldHide(player)) visible.Add(player);
                }
                __result = visible;
            }
            catch (Exception ex)
            {
                ScoreboardFilter.Warn(ex);
            }
        }
    }
}
