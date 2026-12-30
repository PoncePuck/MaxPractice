// PlayerProps.cs - One player's practice props coming off the ice, on the server.
//
// The game's own props come and go by kind. Put one down past its limit and your oldest one
// makes room. Right-click its slice on the prop wheel and every one of that kind goes. Hold
// Use on one and just that one goes. Nothing is said in chat for any of it. The practice
// props work the same way, and this is the server's half:
//
//   * /cones and /minefield past their use limit take the player's oldest set away and put
//     the new one down, the way a second /mininet or /pass here already replaced the old one.
//   * Right-click on a practice slice clears that kind, and right-click on the middle of the
//     wheel clears everything the player has out (PropRemovalNetwork carries both here).
//   * Holding Use on one prop takes only that one (PracticePropRemoval).
//
// A cone belongs to a set: the cones one /cones or /minefield use put down share one
// MaxPracticePlugin.ConeSet. A use counts against the limit while any cone of its set is
// still standing.
//
// Everything here is server-only, and only ever touches the one player's props.

using System.Collections.Generic;

namespace MaxPractice
{
    internal static class PlayerProps
    {
        private static readonly HashSet<MaxPracticePlugin.ConeSet> _scratchSets = new HashSet<MaxPracticePlugin.ConeSet>();

        // ------------------------------------------------------------------
        // Cone sets
        // ------------------------------------------------------------------

        /// <summary>
        /// Call before a /cones or /minefield use goes down. Counts the player's sets of that
        /// kind still on the ice. If that is already the limit, takes the oldest away so the
        /// new one fits, which is the game's own rule for its props. The use count is set to
        /// the number left, so a set lost some other way stops counting against the player.
        /// </summary>
        /// <returns>How many sets of the kind are still standing.</returns>
        internal static int MakeRoomForConeSet(ulong steam, bool minefield, int limit)
        {
            int standing = CountConeSets(steam, minefield);
            if (standing >= limit)
                standing -= RemoveOldestConeSets(steam, minefield, standing - limit + 1);

            UsesFor(minefield)[steam] = standing;
            return standing;
        }

        /// <summary>
        /// The sets <see cref="MakeRoomForConeSet"/> would take away right now, without
        /// touching them. A new use plans its spots with these counted as gone, and only
        /// makes room once it knows at least one cone will go down. Otherwise a use with
        /// nowhere to go would cost the player their oldest set for nothing.
        /// </summary>
        internal static HashSet<MaxPracticePlugin.ConeSet> ConeSetsMakingRoom(ulong steam, bool minefield, int limit)
        {
            var outgoing = new HashSet<MaxPracticePlugin.ConeSet>();
            int count = CountConeSets(steam, minefield) - limit + 1;
            List<Puck> pucks = PucksOf(steam);
            if (count <= 0 || pucks == null) return outgoing;

            // Oldest first, the same order RemoveOldestConeSets takes them in.
            for (int i = 0; i < pucks.Count && outgoing.Count < count; i++)
            {
                if (TryGetSet(pucks[i], minefield, out MaxPracticePlugin.ConeSet set)) outgoing.Add(set);
            }
            return outgoing;
        }

        /// <summary>How many of the player's /cones (or /minefield) uses still have a cone on the ice.</summary>
        internal static int CountConeSets(ulong steam, bool minefield)
        {
            _scratchSets.Clear();
            List<Puck> pucks = PucksOf(steam);
            if (pucks != null)
            {
                for (int i = 0; i < pucks.Count; i++)
                {
                    if (TryGetSet(pucks[i], minefield, out MaxPracticePlugin.ConeSet set)) _scratchSets.Add(set);
                }
            }

            int count = _scratchSets.Count;
            _scratchSets.Clear();
            return count;
        }

        /// <summary>
        /// Take away up to <paramref name="count"/> of the player's oldest sets of one kind.
        /// HandlePucks keeps the order things were put down in, so the first cone of the kind
        /// in it belongs to the oldest set.
        /// </summary>
        /// <returns>How many sets went.</returns>
        private static int RemoveOldestConeSets(ulong steam, bool minefield, int count)
        {
            List<Puck> pucks = PucksOf(steam);
            if (pucks == null) return 0;

            int removed = 0;
            while (removed < count)
            {
                MaxPracticePlugin.ConeSet oldest = null;
                for (int i = 0; i < pucks.Count && oldest == null; i++)
                    TryGetSet(pucks[i], minefield, out oldest);
                if (oldest == null) break;

                for (int i = pucks.Count - 1; i >= 0; i--)
                {
                    Puck puck = pucks[i];
                    if (puck == null) { pucks.RemoveAt(i); continue; }
                    if (!MaxPracticePlugin.ConeSets.TryGetValue(puck, out MaxPracticePlugin.ConeSet set)
                        || !ReferenceEquals(set, oldest))
                    {
                        continue;
                    }

                    pucks.RemoveAt(i);
                    MaxPracticePlugin.DestroyProp(puck);
                }
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// Every cone of one kind, and that kind's uses back. This is the prop wheel's
        /// right-click on Frozen Cones or Minefield, so the other kind stays. The typed
        /// /clearcones and /clearminefield still take both.
        /// </summary>
        private static void RemoveConeKind(ulong steam, bool minefield)
        {
            List<Puck> pucks = PucksOf(steam);
            if (pucks != null)
            {
                for (int i = pucks.Count - 1; i >= 0; i--)
                {
                    Puck puck = pucks[i];
                    if (puck == null) { pucks.RemoveAt(i); continue; }
                    if (!TryGetSet(puck, minefield, out _)) continue;

                    pucks.RemoveAt(i);
                    MaxPracticePlugin.DestroyProp(puck);
                }
            }

            UsesFor(minefield).Remove(steam);
        }

        /// <summary>
        /// One cone. If it was the last of its set still standing, that use stops counting
        /// against the limit, which is the same count the prop wheel shows.
        /// </summary>
        private static void RemoveCone(ulong steam, Puck puck)
        {
            MaxPracticePlugin.ConeSets.TryGetValue(puck, out MaxPracticePlugin.ConeSet set);
            Discard(steam, puck);

            if (set == null || MaxPracticePlugin.AnyConeLeftIn(set)) return;

            Dictionary<ulong, int> uses = UsesFor(set.Minefield);
            if (uses.TryGetValue(steam, out int spent) && spent > 0) uses[steam] = spent - 1;
        }

        // ------------------------------------------------------------------
        // The passer and the mini net
        // ------------------------------------------------------------------

        /// <summary>
        /// The passer. It is the pass position made visible, so it goes the way /unpass takes
        /// it: the machine, the saved pass point and tap pass from that point, all together.
        /// Otherwise passes would keep coming from a spot with nothing on it.
        /// </summary>
        internal static void RemovePasser(ulong steam)
        {
            PracticeHelpers.ClearShooter(steam);
            YoyoManager.PlayerTapPassSettings.Remove(steam);
            YoyoManager.PlayerPassSettings.Remove(steam);
        }

        /// <summary>The player's mini net, if they have one out.</summary>
        internal static void RemoveMiniNet(ulong steam)
        {
            if (!MaxPracticePlugin.PlayerMiniNet.TryGetValue(steam, out Puck net)) return;
            MaxPracticePlugin.PlayerMiniNet.Remove(steam);
            Discard(steam, net);
        }

        // ------------------------------------------------------------------
        // What the requests ask for
        // ------------------------------------------------------------------

        /// <summary>
        /// One prop, by its anchor puck: the hold-to-remove prompt. The caller has already
        /// checked that the prop is this player's.
        /// </summary>
        internal static void RemoveOne(ulong steam, Puck puck, PropKind kind)
        {
            switch (kind)
            {
                case PropKind.Cone:
                    RemoveCone(steam, puck);
                    break;

                case PropKind.Shooter:
                    if (IsCurrent(MaxPracticePlugin.PlayerShooter, steam, puck)) RemovePasser(steam);
                    else Discard(steam, puck);  // an old machine that is somehow still standing
                    break;

                case PropKind.MiniNet:
                    if (IsCurrent(MaxPracticePlugin.PlayerMiniNet, steam, puck)) RemoveMiniNet(steam);
                    else Discard(steam, puck);
                    break;
            }
        }

        /// <summary>
        /// Every prop of one kind: right-click on that practice slice of the prop wheel. The
        /// wheel's other pages right-click the same way: off goes the team's AI goalie, the
        /// player's traffic, their saved recording, or their running drill. The rink and
        /// teleport slices have nothing to take away.
        /// </summary>
        internal static void RemoveKind(ulong steam, WheelSlice slice)
        {
            switch (slice)
            {
                case WheelSlice.Passer: RemovePasser(steam); break;
                case WheelSlice.Cones: RemoveConeKind(steam, false); break;
                case WheelSlice.Minefield: RemoveConeKind(steam, true); break;
                case WheelSlice.MiniNet: RemoveMiniNet(steam); break;

                case WheelSlice.RedGoalie: RemoveGoalie(PlayerTeam.Red); break;
                case WheelSlice.BlueGoalie: RemoveGoalie(PlayerTeam.Blue); break;
                case WheelSlice.Traffic: SkaterAI.ClearOwnedTraffic(steam); break;
                // Stops a recording in progress too: its loop ends once the entry is gone.
                case WheelSlice.RecordTraffic: SkaterAI.ForgetRecordings(steam, steam); break;
                case WheelSlice.SavePractice: StopDrill(MaxPracticePlugin.ActiveShooterSessions, steam); break;
                case WheelSlice.TipPractice: StopDrill(MaxPracticePlugin.ActiveTipPracSessions, steam); break;
            }
        }

        /// <summary>
        /// The team's AI goalie, as /dummyred or /dummyblue takes it out of net. There is one
        /// per team, shared by everyone, and either command toggles it for anyone, so this is
        /// no more than a player could already type.
        /// </summary>
        private static void RemoveGoalie(PlayerTeam team)
        {
            if (!ConfigManager.Config.EnableDummy) return;
            Player goalie = team == PlayerTeam.Red ? MaxPracticePlugin.RedTeamDummy : MaxPracticePlugin.BlueTeamDummy;
            if (goalie != null) GoalieAIManager.DespawnAIGoalie(team);
        }

        /// <summary>
        /// End a save or tip practice: stop the shots and take away the pucks it already
        /// fired. Every way of stopping one comes through here: its command a second time,
        /// /stopsaveprac or /stoptipprac, and right-click on the wheel.
        /// </summary>
        /// <returns>False if the player had none running.</returns>
        internal static bool StopDrill(Dictionary<ulong, UnityEngine.Coroutine> sessions, ulong steam)
        {
            if (!sessions.TryGetValue(steam, out UnityEngine.Coroutine routine)) return false;

            var gm = Game.GameManager;
            if (gm != null && routine != null) gm.StopCoroutine(routine);
            sessions.Remove(steam);

            if (MaxPracticePlugin.SpawnedPucks.TryGetValue(steam, out List<Puck> fired))
            {
                foreach (Puck puck in fired)
                {
                    if (puck == null) continue;
                    try { UnityEngine.Object.Destroy(puck.gameObject); } catch { }
                }
                MaxPracticePlugin.SpawnedPucks.Remove(steam);
            }
            return true;
        }

        /// <summary>Everything the player has out: right-click on the middle of the prop wheel.</summary>
        internal static void RemoveAll(ulong steam)
        {
            RemovePasser(steam);
            RemoveMiniNet(steam);

            // Both kinds of cone, and anything else still filed under the player. Only practice
            // props ever go into HandlePucks.
            List<Puck> pucks = PucksOf(steam);
            if (pucks != null)
            {
                Puck[] all = pucks.ToArray();
                pucks.Clear();
                foreach (Puck puck in all) MaxPracticePlugin.DestroyProp(puck);
            }

            MaxPracticePlugin.HandleUseCount.Remove(steam);
            MaxPracticePlugin.MinefieldUseCount.Remove(steam);
        }

        /// <summary>
        /// Every practice prop on one rink, whoever put it there: the rink is coming down
        /// (RinkSheets.Close). Each goes as if its owner had taken it away, so the use it cost
        /// them comes back, and a passer's pass point goes with it.
        /// </summary>
        internal static void RemoveAllOnSheet(int sheet)
        {
            foreach (KeyValuePair<ulong, List<Puck>> owned in MaxPracticePlugin.HandlePucks)
            {
                foreach (Puck puck in owned.Value.ToArray())
                {
                    if (puck == null || RinkSheets.SheetIndexAt(puck.transform.position) != sheet) continue;

                    // With ConeVisuals off a cone is a plain puck, and has no kind.
                    if (!MaxPracticePlugin.PropPucks.TryGetValue(puck, out PropKind kind)) kind = PropKind.Cone;
                    RemoveOne(owned.Key, puck, kind);
                }
            }
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------

        private static List<Puck> PucksOf(ulong steam) =>
            MaxPracticePlugin.HandlePucks.TryGetValue(steam, out List<Puck> pucks) ? pucks : null;

        private static Dictionary<ulong, int> UsesFor(bool minefield) =>
            minefield ? MaxPracticePlugin.MinefieldUseCount : MaxPracticePlugin.HandleUseCount;

        private static bool TryGetSet(Puck puck, bool minefield, out MaxPracticePlugin.ConeSet set)
        {
            if (puck != null
                && MaxPracticePlugin.ConeSets.TryGetValue(puck, out set)
                && set != null && set.Minefield == minefield)
            {
                return true;
            }

            set = null;
            return false;
        }

        private static bool IsCurrent(Dictionary<ulong, Puck> map, ulong steam, Puck puck) =>
            map.TryGetValue(steam, out Puck current) && current == puck;

        /// <summary>Take one prop puck off the ice and out of the player's list.</summary>
        private static void Discard(ulong steam, Puck puck)
        {
            if (puck == null) return;
            PucksOf(steam)?.Remove(puck);
            MaxPracticePlugin.DestroyProp(puck);
        }
    }
}
