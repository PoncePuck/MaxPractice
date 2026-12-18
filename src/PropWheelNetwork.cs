// PropWheelNetwork.cs - Tells each player what the prop wheel's practice slices should show.
//
// The prop wheel's MaxPractice slices (see PropWheel) only make sense on a server that runs
// MaxPractice: picking one sends a practice command, and a vanilla server answers that with
// "Unknown command". Nothing told a client the mod was on the server, so this does - during
// warmup the server tells every connected player which practice props it offers and how many
// of each that player has out, immediately when that changes and again every few seconds.
//
// The periodic resend is what covers a client whose handler was not registered yet when the
// first message landed (it registers on its first frame connected, which can be after the
// server has already spoken), and it doubles as a heartbeat: a client that stops hearing it
// drops the slices, so a server that unloads the mod mid-session does not leave dead slices
// behind.
//
// Older clients have no handler for this message, and Netcode drops a named message nobody
// registered for without a word, so it needs no version gate.
//
// The message has grown since version 1 without a new version number. It still opens with
// the four prop slices, in the same layout, and a client reads as many slices as the message
// says and keeps only the ones it knows. So a client built before the wheel had pages takes
// the props and skips the rest, and a newer client talking to an older server gets only
// the props. Every page past the first has nothing on it, so the pager stays hidden. Bit 1 of
// a slice's flags is new too, and an older client reads only bit 0.

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    /// <summary>
    /// The practice slices, page by page and in wheel order. The order is also the wire order,
    /// so new slices only ever go on the end.
    /// </summary>
    internal enum WheelSlice
    {
        // Props. The only four slices before the wheel had pages: keep them first.
        Passer,
        Cones,
        Minefield,
        MiniNet,

        // Goalies and traffic.
        RedGoalie,
        BlueGoalie,
        Traffic,
        RecordTraffic,
        SavePractice,
        TipPractice,

        // Rinks and teleports. Rink1 is the arena's own rink.
        Rink1,
        Rink2,
        Rink3,
        Rink4,
        Rink5,
        NewRink,
        TeleportCenter,
        TeleportRedNet,
        TeleportBlueNet
    }

    /// <summary>One slice as the server sees it for one player.</summary>
    internal struct WheelSliceState : IEquatable<WheelSliceState>
    {
        /// <summary>The server has the feature on. A disabled feature gets no slice at all.</summary>
        public bool Enabled;

        /// <summary>
        /// The slice's thing is on for this player: their goalie is in net, their drill is
        /// running, they are recording, they are standing on this rink.
        /// </summary>
        public bool Active;

        /// <summary>What the slice's "count/limit" label shows: props out, uses spent, players on a rink.</summary>
        public int Count;
        public int Limit;

        public bool Equals(WheelSliceState other) =>
            Enabled == other.Enabled && Active == other.Active && Count == other.Count && Limit == other.Limit;

        public override bool Equals(object obj) => obj is WheelSliceState other && Equals(other);

        public override int GetHashCode() =>
            (Enabled ? 1 : 0) ^ (Active ? 2 : 0) ^ (Count * 397) ^ (Limit * 7919);
    }

    internal static class PropWheelNetwork
    {
        private const string MessageName = "MaxPractice.PropWheel";
        private const byte WireVersion = 1;

        internal const int SliceCount = 19;

        /// <summary>The prop slices: the ones the wheel's "Remove All" counts and clears.</summary>
        internal const int PropSliceCount = 4;

        /// <summary>The rinks the wheel can offer, the arena's own included.</summary>
        internal const int WheelRinkCount = 5;

        private const byte FlagEnabled = 1;
        private const byte FlagActive = 2;

        /// <summary>How often the server looks for a change worth sending.</summary>
        private const float CheckInterval = 0.25f;

        /// <summary>Resend unchanged state this often - the late-handler cover and the heartbeat.</summary>
        private const float RefreshInterval = 3f;

        /// <summary>A client that has heard nothing for this long assumes the server stopped offering.</summary>
        private const float StaleAfter = 10f;

        private const int MessageBytes = sizeof(byte) + sizeof(byte) + SliceCount * (sizeof(byte) + sizeof(int) + sizeof(int));

        private static bool _handlerRegistered;
        private static float _nextCheck;

        // Server: what each client was last told, and when.
        private static readonly Dictionary<ulong, WheelSliceState[]> _lastSent = new Dictionary<ulong, WheelSliceState[]>();
        private static readonly Dictionary<ulong, float> _lastSentAt = new Dictionary<ulong, float>();
        private static readonly HashSet<ulong> _connected = new HashSet<ulong>();
        private static readonly List<ulong> _gone = new List<ulong>();
        private static readonly WheelSliceState[] _scratch = new WheelSliceState[SliceCount];

        // Client: the last state the server sent us.
        private static readonly WheelSliceState[] _received = new WheelSliceState[SliceCount];
        private static bool _haveReceived;
        private static float _receivedAt;

        /// <summary>Pumped every frame from PracticeManager, on both sides.</summary>
        internal static void Tick()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening)
            {
                _handlerRegistered = false;
                ResetState();
                return;
            }

            if (!_handlerRegistered && nm.CustomMessagingManager != null)
            {
                try
                {
                    nm.CustomMessagingManager.RegisterNamedMessageHandler(MessageName, OnMessage);
                    _handlerRegistered = true;
                }
                catch (Exception ex)
                {
                    Debug.LogWarning($"[MaxPractice] Could not register the prop wheel handler: {ex.Message}");
                }
            }

            if (nm.IsServer) TickServer(nm);
        }

        /// <summary>
        /// What the local player's wheel should offer, written into <paramref name="into"/>.
        /// False when it should offer nothing: not connected, not warmup, or no MaxPractice on
        /// the server (nothing heard from it).
        /// </summary>
        internal static bool TryGetLocalState(WheelSliceState[] into)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening || !nm.IsClient) return false;
            if (!PracticeHelpers.IsWarmup) return false;

            if (nm.IsServer)
            {
                // A host is its own server: read the state straight off it, no message.
                Player local = Game.Players?.GetPlayerByClientId(nm.LocalClientId);
                if (local == null) return false;
                Compute(local, nm.LocalClientId, into);
                return true;
            }

            if (!_haveReceived || Time.unscaledTime - _receivedAt > StaleAfter) return false;
            Array.Copy(_received, into, SliceCount);
            return true;
        }

        /// <summary>
        /// Client side: the server's wheel state is arriving. Only a MaxPractice server new
        /// enough to offer the wheel sends it, and that is also new enough to take prop removal
        /// requests - so this is what PracticePropRemoval checks before offering its prompt.
        /// </summary>
        internal static bool HearingServer => _haveReceived && Time.unscaledTime - _receivedAt <= StaleAfter;

        internal static void Shutdown()
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (_handlerRegistered && nm != null && nm.CustomMessagingManager != null)
                    nm.CustomMessagingManager.UnregisterNamedMessageHandler(MessageName);
            }
            catch { }

            _handlerRegistered = false;
            ResetState();
        }

        private static void ResetState()
        {
            _nextCheck = 0f;
            _lastSent.Clear();
            _lastSentAt.Clear();
            _haveReceived = false;
        }

        // ------------------------------------------------------------------
        // Server
        // ------------------------------------------------------------------

        /// <summary>
        /// The slice state for one player. Counts and limits are the command handlers' own:
        ///   - passer and mini net: one each, out or not
        ///   - cones and minefield: uses out against the per-player use limit. A use past it
        ///     takes the oldest set away (PlayerProps.MakeRoomForConeSet).
        /// </summary>
        private static void Compute(Player player, ulong clientId, WheelSliceState[] into)
        {
            var cfg = ConfigManager.Config;

            // The key every command handler files a player's props under.
            ulong steam = PracticeHelpers.GetSteamIdFromPlayer(player);
            if (steam == 0) steam = clientId;

            into[(int)WheelSlice.Passer] = new WheelSliceState
            {
                Enabled = cfg.EnablePass,
                Count = HasLiveProp(MaxPracticePlugin.PlayerShooter, steam) ? 1 : 0,
                Limit = 1
            };

            into[(int)WheelSlice.Cones] = new WheelSliceState
            {
                Enabled = cfg.EnableCones && cfg.ConesPerPlayer > 0,
                Count = MaxPracticePlugin.HandleUseCount.TryGetValue(steam, out int cones) ? cones : 0,
                Limit = cfg.ConesPerPlayer
            };

            into[(int)WheelSlice.Minefield] = new WheelSliceState
            {
                Enabled = cfg.EnableMinefield && cfg.MinefieldPerPlayer > 0,
                Count = MaxPracticePlugin.MinefieldUseCount.TryGetValue(steam, out int mines) ? mines : 0,
                Limit = cfg.MinefieldPerPlayer
            };

            into[(int)WheelSlice.MiniNet] = new WheelSliceState
            {
                Enabled = cfg.EnableMiniNet && cfg.MiniNetsPerPlayer > 0,
                Count = HasLiveProp(MaxPracticePlugin.PlayerMiniNet, steam) ? 1 : 0,
                Limit = 1
            };

            ComputeGoaliesAndTraffic(player, steam, into);
            ComputeRinks(player, into);
        }

        /// <summary>
        /// Goalies and traffic. Each goalie is on or off for everyone, since there is one per
        /// team. The rest belongs to this player: their traffic, their recording, their drills.
        /// </summary>
        private static void ComputeGoaliesAndTraffic(Player player, ulong steam, WheelSliceState[] into)
        {
            var cfg = ConfigManager.Config;

            bool red = MaxPracticePlugin.RedTeamDummy != null;
            bool blue = MaxPracticePlugin.BlueTeamDummy != null;
            into[(int)WheelSlice.RedGoalie] = new WheelSliceState { Enabled = cfg.EnableDummy, Active = red, Count = red ? 1 : 0, Limit = 1 };
            into[(int)WheelSlice.BlueGoalie] = new WheelSliceState { Enabled = cfg.EnableDummy, Active = blue, Count = blue ? 1 : 0, Limit = 1 };

            int traffic = 0;
            if (MaxPracticePlugin.PlayerOwnedTraffic.TryGetValue(steam, out List<Player> owned))
            {
                foreach (Player dummy in owned)
                    if (dummy != null) traffic++;
            }
            into[(int)WheelSlice.Traffic] = new WheelSliceState
            {
                Enabled = cfg.EnableTraffic && cfg.TrafficPerPlayer > 0,
                Count = traffic,
                Limit = cfg.TrafficPerPlayer
            };

            // Count: a finished recording is saved, so /traffic will play it back.
            bool recording = SkaterAI.ActiveRecordings.ContainsKey(steam);
            bool saved = SkaterAI.CompletedRecordings.TryGetValue(steam, out SkaterRecording clip) &&
                         clip != null && clip.Frames.Count > 0;
            into[(int)WheelSlice.RecordTraffic] = new WheelSliceState
            {
                Enabled = cfg.EnableTraffic,
                Active = recording,
                Count = saved ? 1 : 0,
                Limit = 1
            };

            // Save practice only runs for a goalie, so only a goalie is offered it.
            bool shooting = MaxPracticePlugin.ActiveShooterSessions.ContainsKey(steam);
            into[(int)WheelSlice.SavePractice] = new WheelSliceState
            {
                Enabled = cfg.EnableSavePrac && PracticeHelpers.GetPlayerRole(player) == PlayerRole.Goalie,
                Active = shooting,
                Count = shooting ? 1 : 0,
                Limit = 1
            };

            bool tipping = MaxPracticePlugin.ActiveTipPracSessions.ContainsKey(steam);
            into[(int)WheelSlice.TipPractice] = new WheelSliceState
            {
                Enabled = cfg.EnableTipPrac,
                Active = tipping,
                Count = tipping ? 1 : 0,
                Limit = 1
            };
        }

        /// <summary>
        /// Rinks and teleports. A rink slice counts the players standing on that rink and is
        /// Active for the one this player is on.
        /// </summary>
        private static void ComputeRinks(Player player, WheelSliceState[] into)
        {
            var cfg = ConfigManager.Config;

            bool sheets = RinkSheets.Enabled;
            int rinks = sheets ? Mathf.Min(RinkSheets.Slots.Count, WheelRinkCount) : 0;
            int mine = -1;
            if (sheets)
            {
                CountRinkPlayers();
                PlayerBody body = player.PlayerBody;
                if (body != null) mine = RinkSheets.SheetIndexAt(body.transform.position);
            }

            for (int i = 0; i < WheelRinkCount; i++)
            {
                into[(int)WheelSlice.Rink1 + i] = new WheelSliceState
                {
                    Enabled = i < rinks,
                    Active = i == mine,
                    Count = i < rinks ? _rinkPlayers[i] : 0,
                    Limit = 0
                };
            }

            into[(int)WheelSlice.NewRink] = new WheelSliceState { Enabled = sheets };
            into[(int)WheelSlice.TeleportCenter] = new WheelSliceState { Enabled = cfg.EnableTeleport };
            into[(int)WheelSlice.TeleportRedNet] = new WheelSliceState { Enabled = cfg.EnableTeleport };
            into[(int)WheelSlice.TeleportBlueNet] = new WheelSliceState { Enabled = cfg.EnableTeleport };
        }

        // Players on each rink, counted once for every client the server tells.
        private static readonly int[] _rinkPlayers = new int[WheelRinkCount];
        private static float _rinkPlayersAt = float.NegativeInfinity;

        private static void CountRinkPlayers()
        {
            if (Time.unscaledTime - _rinkPlayersAt < CheckInterval) return;
            _rinkPlayersAt = Time.unscaledTime;
            Array.Clear(_rinkPlayers, 0, _rinkPlayers.Length);

            var nm = NetworkManager.Singleton;
            var ids = nm != null ? nm.ConnectedClientsIds : null;
            if (ids == null) return;

            for (int i = 0; i < ids.Count; i++)
            {
                // The AI skates on rinks too, but nobody chooses a rink to be with a dummy.
                if (FakePlayerDetector.IsAnyFakeClientId(ids[i])) continue;
                Player player = Game.Players?.GetPlayerByClientId(ids[i]);
                if (player == null || MaxPracticePlugin.FakePlayers.Contains(player)) continue;

                PlayerBody body = player.PlayerBody;
                if (body == null) continue;

                int sheet = RinkSheets.SheetIndexAt(body.transform.position);
                if (sheet >= 0 && sheet < WheelRinkCount) _rinkPlayers[sheet]++;
            }
        }

        private static bool HasLiveProp(Dictionary<ulong, Puck> map, ulong steam) =>
            map.TryGetValue(steam, out Puck puck) && puck != null;

        private static void TickServer(NetworkManager nm)
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + CheckInterval;

            // Inert outside warmup, like the rest of the mod. Forgetting what was sent means
            // the next warmup starts with a fresh message to everyone.
            if (!PracticeHelpers.IsWarmup)
            {
                _lastSent.Clear();
                _lastSentAt.Clear();
                return;
            }

            if (nm.CustomMessagingManager == null) return;

            var ids = nm.ConnectedClientsIds;
            if (ids == null) return;

            _connected.Clear();
            for (int i = 0; i < ids.Count; i++)
            {
                ulong clientId = ids[i];

                // The host's own wheel reads the server directly (TryGetLocalState). AI goalies,
                // traffic and passers sit in this list too, with no connection behind them.
                if (nm.IsHost && clientId == nm.LocalClientId) continue;
                if (FakePlayerDetector.IsAnyFakeClientId(clientId)) continue;

                _connected.Add(clientId);

                Player player = Game.Players?.GetPlayerByClientId(clientId);
                if (player == null) continue;

                Compute(player, clientId, _scratch);

                bool changed = !_lastSent.TryGetValue(clientId, out WheelSliceState[] last) || !SameState(last, _scratch);
                bool due = !_lastSentAt.TryGetValue(clientId, out float at) || Time.unscaledTime - at >= RefreshInterval;
                if (!changed && !due) continue;

                if (!Send(nm, clientId, _scratch)) continue;

                if (last == null) _lastSent[clientId] = last = new WheelSliceState[SliceCount];
                Array.Copy(_scratch, last, SliceCount);
                _lastSentAt[clientId] = Time.unscaledTime;
            }

            // Forget clients that have left, so a reused client id starts from scratch.
            _gone.Clear();
            foreach (ulong clientId in _lastSent.Keys)
                if (!_connected.Contains(clientId)) _gone.Add(clientId);
            foreach (ulong clientId in _gone)
            {
                _lastSent.Remove(clientId);
                _lastSentAt.Remove(clientId);
            }
        }

        private static bool SameState(WheelSliceState[] a, WheelSliceState[] b)
        {
            for (int i = 0; i < SliceCount; i++)
                if (!a[i].Equals(b[i])) return false;
            return true;
        }

        private static bool Send(NetworkManager nm, ulong clientId, WheelSliceState[] state)
        {
            try
            {
                using (var writer = new FastBufferWriter(MessageBytes, Allocator.Temp))
                {
                    writer.WriteValueSafe(WireVersion);
                    writer.WriteValueSafe((byte)SliceCount);
                    for (int i = 0; i < SliceCount; i++)
                    {
                        byte flags = 0;
                        if (state[i].Enabled) flags |= FlagEnabled;
                        if (state[i].Active) flags |= FlagActive;
                        writer.WriteValueSafe(flags);
                        writer.WriteValueSafe(state[i].Count);
                        writer.WriteValueSafe(state[i].Limit);
                    }

                    nm.CustomMessagingManager.SendNamedMessage(MessageName, clientId, writer, NetworkDelivery.ReliableSequenced);
                }
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send prop wheel state to client {clientId}: {ex.Message}");
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        private static void OnMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || nm.IsServer) return;                      // a server never takes orders
                if (senderClientId != NetworkManager.ServerClientId) return;

                reader.ReadValueSafe(out byte version);
                if (version != WireVersion) return;                         // a newer server's layout: offer nothing

                reader.ReadValueSafe(out byte count);
                for (int i = 0; i < count; i++)
                {
                    reader.ReadValueSafe(out byte flags);
                    reader.ReadValueSafe(out int sliceCount);
                    reader.ReadValueSafe(out int limit);
                    if (i >= SliceCount) continue;                         // slices this build does not know

                    _received[i] = new WheelSliceState
                    {
                        Enabled = (flags & FlagEnabled) != 0,
                        Active = (flags & FlagActive) != 0,
                        Count = sliceCount,
                        Limit = limit
                    };
                }
                // Slices the server did not mention are off.
                for (int i = count; i < SliceCount; i++) _received[i] = default;

                _haveReceived = true;
                _receivedAt = Time.unscaledTime;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Malformed prop wheel message: {ex.Message}");
            }
        }
    }
}
