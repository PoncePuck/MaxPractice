// GameCompat.cs - the one place that knows how the current Puck build is laid out.
//
// The beta branch reorganised the game around three ideas, and every one of them cut
// across something this mod leaned on:
//
//   * Singletons no longer expose a public `Instance`. MonoBehaviourSingleton<T> and
//     NetworkBehaviourSingleton<T> keep a private static `instance`, and the game's own
//     code reaches managers through events or static registries instead.
//
//   * PlayerManager and PuckManager stopped being directories. Lookups moved to the
//     static PlayerRegistry / PuckRegistry, and spawning became a request event
//     (PlayerSpawnRequested, PuckSpawnRequested) that the manager answers.
//
//   * Every public NetworkVariable field became a private field behind a read-only
//     property. `body.Stamina.Value = 1f` is now `body.Stamina` (a float) and there is
//     no public way to write it.
//
// Rather than rewrite seventy call sites against the new shape, the old shape lives on
// here: `Game.Players.GetPlayers()`, `Game.Pucks.Server_SpawnPuck(...)`, `Game.GameManager`.
// When the game moves again, this is the file to open first.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    internal static class Game
    {
        // ------------------------------------------------------------------
        // Singletons
        // ------------------------------------------------------------------

        /// <summary>
        /// Cached lookup of one manager.
        ///
        /// The private static `instance` on the game's singleton base is read by reflection
        /// first, because that is the exact object the game itself uses. A scene scan is
        /// the fallback, throttled so a manager that does not exist yet (main menu, a
        /// dedicated server before its first scene) is not searched for on every frame by
        /// the per-frame callers - IsWarmup alone is asked several times a frame.
        /// </summary>
        private static class Holder<T> where T : MonoBehaviour
        {
            private static T _cached;
            private static FieldInfo _field;
            private static bool _fieldResolved;
            private static float _nextScanTime;

            public static T Get()
            {
                // Unity's overloaded != : a destroyed manager reads as null and is re-resolved.
                if (_cached != null) return _cached;

                if (!_fieldResolved)
                {
                    _fieldResolved = true;
                    try
                    {
                        Type baseType = typeof(NetworkBehaviour).IsAssignableFrom(typeof(T))
                            ? typeof(NetworkBehaviourSingleton<>)
                            : typeof(MonoBehaviourSingleton<>);
                        // The singleton bases constrain T (NetworkBehaviour / MonoBehaviour),
                        // so close the generic by reflection instead of in source.
                        _field = AccessTools.Field(baseType.MakeGenericType(typeof(T)), "instance");
                    }
                    catch { _field = null; }
                }

                try
                {
                    if (_field != null) _cached = _field.GetValue(null) as T;
                }
                catch { _cached = null; }

                if (_cached != null) return _cached;

                if (Time.realtimeSinceStartup < _nextScanTime) return null;
                _nextScanTime = Time.realtimeSinceStartup + 1f;

                try { _cached = UnityEngine.Object.FindAnyObjectByType<T>(); }
                catch { _cached = null; }
                return _cached;
            }
        }

        public static GameManager GameManager => Holder<GameManager>.Get();
        public static ChatManager ChatManager => Holder<ChatManager>.Get();
        public static UIManager UIManager => Holder<UIManager>.Get();
        public static PlayerManager PlayerManager => Holder<PlayerManager>.Get();
        public static SynchronizedObjectManager SynchronizedObjectManager => Holder<SynchronizedObjectManager>.Get();

        /// <summary>The current game phase, or None when no game is running.</summary>
        public static GamePhase Phase
        {
            get
            {
                var gm = GameManager;
                return gm != null ? gm.Phase : GamePhase.None;
            }
        }

        /// <summary>Stand-in for the old PlayerManager lookups. Never null.</summary>
        public static readonly PlayerDirectory Players = new PlayerDirectory();

        /// <summary>Stand-in for the old PuckManager lookups and spawning. Never null.</summary>
        public static readonly PuckDirectory Pucks = new PuckDirectory();

        // ------------------------------------------------------------------
        // Players
        // ------------------------------------------------------------------

        internal sealed class PlayerDirectory
        {
            /// <summary>
            /// Every non-replay player, minus this mod's fake ones.
            ///
            /// The filtering is not done here: PlayerRegistry.GetPlayers is Harmony-patched
            /// (GoalieAIManager.ExcludeFromPlayerListPatch), so this sees exactly what the
            /// game's own callers see. The registry returns its backing List typed as
            /// IReadOnlyList; the cast keeps the old List-returning signature without a
            /// copy. Do not mutate the result.
            /// </summary>
            public List<Player> GetPlayers(bool includeReplay = false)
            {
                IReadOnlyList<Player> players = PlayerRegistry.GetPlayers(includeReplay);
                return players as List<Player> ?? new List<Player>(players);
            }

            /// <summary>
            /// Every player, fake ones included. For this mod's own bookkeeping - finding a
            /// leftover AI goalie, counting dummies - where the filter would hide exactly
            /// the players being looked for.
            /// </summary>
            public List<Player> GetPlayersUnfiltered(bool includeReplay = false)
            {
                bool previous = GoalieAIManager.BypassFakePlayerFilter;
                GoalieAIManager.BypassFakePlayerFilter = true;
                try { return GetPlayers(includeReplay); }
                finally { GoalieAIManager.BypassFakePlayerFilter = previous; }
            }

            public List<Player> GetSpawnedPlayers(bool includeReplay = false)
            {
                List<Player> players = GetPlayers(includeReplay);
                var spawned = new List<Player>(players.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    Player p = players[i];
                    if (p != null && p.IsCharacterSpawned) spawned.Add(p);
                }
                return spawned;
            }

            public List<Player> GetPlayersByTeams(PlayerTeam[] teams, bool includeReplay = false)
            {
                List<Player> players = GetPlayers(includeReplay);
                var matched = new List<Player>(players.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    Player p = players[i];
                    if (p != null && Array.IndexOf(teams, p.Team) >= 0) matched.Add(p);
                }
                return matched;
            }

            public Player GetPlayerByClientId(ulong clientId)
            {
                return PlayerRegistry.GetPlayerByClientId(clientId);
            }

            /// <summary>Looks through fake players as well - see GetPlayersUnfiltered.</summary>
            public Player GetPlayerByClientIdUnfiltered(ulong clientId)
            {
                List<Player> players = GetPlayersUnfiltered();
                for (int i = 0; i < players.Count; i++)
                {
                    Player p = players[i];
                    if (p != null && p.OwnerClientId == clientId) return p;
                }
                return null;
            }

            public Player GetPlayerBySteamId(string steamId)
            {
                return PlayerRegistry.GetPlayerBySteamId(steamId);
            }
        }

        /// <summary>
        /// Stock cosmetics for a fake player. A default-constructed
        /// PlayerCustomizationState has every ID = 0, which the game's head / torso /
        /// groin / stick meshes reject as invalid and render blank white. -1 is the "no
        /// value" sentinel; the positive IDs are the game's own defaults
        /// (AppearanceConstants.DEFAULT_*), not anything server-specific.
        /// </summary>
        public static PlayerCustomizationState StockCustomization()
        {
            return new PlayerCustomizationState
            {
                FlagID = -1,
                MustacheID = -1,
                BeardID = -1,
                HeadgearIDBlueAttacker = 513,
                HeadgearIDRedAttacker = 513,
                HeadgearIDBlueGoalie = 526,
                HeadgearIDRedGoalie = 526,
                JerseyIDBlueAttacker = 2048,
                JerseyIDRedAttacker = 2048,
                JerseyIDBlueGoalie = 2048,
                JerseyIDRedGoalie = 2048,
                StickSkinIDBlueAttacker = 2621,
                StickSkinIDRedAttacker = 2621,
                StickSkinIDBlueGoalie = 2621,
                StickSkinIDRedGoalie = 2621,
                StickShaftTapeIDBlueAttacker = -1,
                StickShaftTapeIDRedAttacker = -1,
                StickShaftTapeIDBlueGoalie = -1,
                StickShaftTapeIDRedGoalie = -1,
                StickBladeTapeIDBlueAttacker = -1,
                StickBladeTapeIDRedAttacker = -1,
                StickBladeTapeIDBlueGoalie = -1,
                StickBladeTapeIDRedGoalie = -1,
            };
        }

        /// <summary>
        /// Spawn a Player object that no real client owns - an AI goalie, a traffic dummy,
        /// a passer.
        ///
        /// This is the route the game's own BotManager takes: a PlayerSpawnRequested event,
        /// answered synchronously by PlayerManager, which instantiates the prefab, seeds
        /// every network variable from the request and calls SpawnAsPlayerObject. The mod
        /// used to instantiate the prefab itself and then write Username / SteamId / Number
        /// one field at a time; those fields are private now, and the request carries all
        /// of them anyway.
        ///
        /// IsBot is set because that is what these are, and the game branches on it where
        /// it matters: kicking a bot despawns it instead of trying to disconnect a client
        /// that was never connected.
        ///
        /// Returns null when nothing answered the request (no PlayerManager, not a server).
        /// </summary>
        public static Player SpawnFakePlayer(ulong clientId, PlayerGameState gameState,
            PlayerCustomizationState customization, PlayerHandedness handedness,
            string steamId, string username, int number)
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return null;

            SkipCompTweaks_Skating.Apply();
            Player spawned = null;

            // The game mode announces every PlayerSpawned in chat. Trigger is synchronous,
            // so the flag covers exactly this one spawn.
            bool previous = GoalieAIManager.SuppressPlayerAnnouncements;
            GoalieAIManager.SuppressPlayerAnnouncements = true;
            try
            {
                // Supporter level, admin level and MMR are passed by position: the first
                // of those parameters has already been renamed once between beta builds
                // (PatreonLevel -> SupporterLevel), and a positional argument survives that.
                EventManager.Trigger(new PlayerSpawnRequested(
                    clientId, gameState, customization, handedness, steamId, username, number,
                    0, 0, 0,
                    IsBot: true,
                    Spawned: p => spawned = p));
            }
            finally
            {
                GoalieAIManager.SuppressPlayerAnnouncements = previous;
            }

            return spawned;
        }

        /// <summary>
        /// Despawn a fake player's NetworkObject without the game mode announcing
        /// "has left the server" for it.
        /// </summary>
        public static void DespawnFakePlayer(NetworkObject netObj, bool destroy = true)
        {
            if (netObj == null || !netObj.IsSpawned) return;

            bool previous = GoalieAIManager.SuppressPlayerAnnouncements;
            GoalieAIManager.SuppressPlayerAnnouncements = true;
            try { netObj.Despawn(destroy); }
            finally { GoalieAIManager.SuppressPlayerAnnouncements = previous; }
        }

        // ------------------------------------------------------------------
        // Pucks
        // ------------------------------------------------------------------

        internal sealed class PuckDirectory
        {
            /// <summary>
            /// The registry's live list - same contract as the old PuckManager.GetPucks,
            /// which also handed out its backing list. Copy before despawning in a loop.
            /// </summary>
            public List<Puck> GetPucks(bool includeReplay = false)
            {
                IReadOnlyList<Puck> pucks = PuckRegistry.GetPucks(includeReplay);
                return pucks as List<Puck> ?? new List<Puck>(pucks);
            }

            /// <summary>
            /// Ask PuckManager for a puck. The request is answered synchronously, so the
            /// puck is spawned and returned before this method does; null when nothing
            /// answered (not a server, or no PuckManager in the scene).
            /// </summary>
            public Puck Server_SpawnPuck(Vector3 position, Quaternion rotation, bool isReplay = false)
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return null;

                Puck spawned = null;
                EventManager.Trigger(new PuckSpawnRequested(position, rotation, isReplay, p => spawned = p));
                return spawned;
            }

            public void Server_DespawnPuck(Puck puck)
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;
                if (puck == null || puck.NetworkObject == null || !puck.NetworkObject.IsSpawned) return;

                EventManager.Trigger(new PuckDespawnRequested(puck));
            }
        }

        // ------------------------------------------------------------------
        // Puck touch history
        // ------------------------------------------------------------------
        //
        // Puck.GetPlayerCollisions() is gone along with the NetworkObjectCollisionRecorder
        // behind it; the game now raises a PuckTouched event and keeps its own credit
        // tables inside the game mode. /pop, the yoyo and the passer AI all ask "who
        // touched this puck last, and when", so the same ten-deep, most-recent-last
        // history is rebuilt here from the event.

        private const int TouchHistorySize = 10;

        private static readonly Dictionary<Puck, List<KeyValuePair<Player, float>>> _touches =
            new Dictionary<Puck, List<KeyValuePair<Player, float>>>();

        private static readonly List<KeyValuePair<Player, float>> _noTouches =
            new List<KeyValuePair<Player, float>>(0);

        private static bool _eventsBound;

        /// <summary>Start listening for the game events this layer mirrors. Idempotent.</summary>
        public static void BindEvents()
        {
            if (_eventsBound) return;
            _eventsBound = true;
            EventManager.Subscribe<PuckTouched>(OnPuckTouched);
            EventManager.Subscribe<PuckDespawned>(OnPuckDespawned);
        }

        public static void UnbindEvents()
        {
            if (!_eventsBound) return;
            _eventsBound = false;
            EventManager.Unsubscribe<PuckTouched>(OnPuckTouched);
            EventManager.Unsubscribe<PuckDespawned>(OnPuckDespawned);
            _touches.Clear();
        }

        private static void OnPuckTouched(PuckTouched message)
        {
            RecordTouch(message.Puck, message.Player);
        }

        private static void OnPuckDespawned(PuckDespawned message)
        {
            if (!ReferenceEquals(message.Puck, null)) _touches.Remove(message.Puck);
        }

        /// <summary>
        /// Note that <paramref name="player"/> touched <paramref name="puck"/> now. Called
        /// from the PuckTouched event, and directly for pucks the mod hands to a player
        /// (a fired pass, a yoyo catch) that should count as theirs before any contact.
        /// </summary>
        public static void RecordTouch(Puck puck, Player player)
        {
            if (puck == null || player == null) return;

            // A fake player's touch never counted before either: the old postfix on
            // Puck.GetPlayerCollisions stripped them, so a traffic dummy brushing a puck
            // could not steal "last touched" from the human practising with it.
            if (MaxPracticePlugin.FakePlayers.Contains(player)) return;

            if (!_touches.TryGetValue(puck, out var list))
            {
                list = new List<KeyValuePair<Player, float>>(TouchHistorySize);
                _touches[puck] = list;
            }

            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(list[i].Key, player)) list.RemoveAt(i);
            }
            if (list.Count >= TouchHistorySize) list.RemoveAt(0);
            list.Add(new KeyValuePair<Player, float>(player, Time.time));
        }

        /// <summary>
        /// Who touched this puck, oldest first, with Time.time of each player's latest
        /// touch. Never null; do not mutate. Entries whose Player has since been destroyed
        /// are left in place - compare with Unity's == as the old callers already do.
        /// </summary>
        public static List<KeyValuePair<Player, float>> GetPlayerCollisions(Puck puck)
        {
            if (puck == null) return _noTouches;
            return _touches.TryGetValue(puck, out var list) ? list : _noTouches;
        }

        // ------------------------------------------------------------------
        // Private state the mod still needs to write
        // ------------------------------------------------------------------

        private static FieldInfo _staminaField;
        private static Action<PlayerBody, float> _setStaminaMethod;
        private static FieldInfo _hasFallenField;
        private static MethodInfo _dashMethod;
        private static MethodInfo _setLastTouchedPuck;
        private static FieldInfo _shaftPidField;
        private static FieldInfo _bladePidField;
        private static bool _membersResolved;

        private static void ResolveMembers()
        {
            if (_membersResolved) return;
            _membersResolved = true;

            _staminaField = AccessTools.Field(typeof(PlayerBody), "stamina");
            // B1692+: stamina is a plain float behind a private SetStamina(float), which also
            // raises PlayerBodyStaminaChanged and queues the owner-state send. Before that it
            // was a CompressedNetworkVariable<float, byte> written directly.
            MethodInfo setStamina = AccessTools.Method(typeof(PlayerBody), "SetStamina", new[] { typeof(float) });
            if (setStamina != null)
            {
                try { _setStaminaMethod = (Action<PlayerBody, float>)Delegate.CreateDelegate(typeof(Action<PlayerBody, float>), setStamina); }
                catch { _setStaminaMethod = null; }
            }
            _hasFallenField = AccessTools.Field(typeof(PlayerBody), "hasFallen");
            _dashMethod = AccessTools.Method(typeof(PlayerBody), "Dash", new[] { typeof(float) });
            _setLastTouchedPuck = AccessTools.Method(typeof(Stick), "Server_SetLastTouchedPuck", new[] { typeof(Puck) });
            _shaftPidField = AccessTools.Field(typeof(Stick), "shaftHandlePIDController");
            _bladePidField = AccessTools.Field(typeof(Stick), "bladeHandlePIDController");

            if (_setStaminaMethod == null && _staminaField?.FieldType != typeof(CompressedNetworkVariable<float, byte>))
                Debug.LogWarning("[MaxPractice] No writable PlayerBody stamina on this build - infinite stamina is unavailable.");
            if (_hasFallenField == null) Debug.LogWarning("[MaxPractice] PlayerBody.hasFallen not found - AI players cannot be stood back up on this build.");
            if (_dashMethod == null) Debug.LogWarning("[MaxPractice] PlayerBody.Dash(float) not found - AI goalies cannot dash on this build.");
        }

        /// <summary>Server only. Writes the body's stamina.</summary>
        public static void SetStamina(PlayerBody body, float value)
        {
            if (body == null) return;
            ResolveMembers();
            try
            {
                if (_setStaminaMethod != null)
                {
                    if (body.Stamina != value) _setStaminaMethod(body, value);
                }
                else if (_staminaField?.GetValue(body) is CompressedNetworkVariable<float, byte> stamina && stamina.Value != value)
                    stamina.Value = value;
            }
            catch { }
        }

        /// <summary>
        /// Top a body back up to full stamina. Reads the public property first so the
        /// common "already full" case costs no reflection at all.
        /// </summary>
        public static void RefillStamina(PlayerBody body)
        {
            if (body == null) return;
            if (body.Stamina == 1f) return;
            SetStamina(body, 1f);
        }

        /// <summary>
        /// Server only. Clear the fallen / slipped state, as the game's own private
        /// StandUp() does.
        /// </summary>
        public static void ClearFallen(PlayerBody body)
        {
            if (body == null) return;
            ResolveMembers();
            try
            {
                body.HasSlipped = false;
                if (_hasFallenField?.GetValue(body) is NetworkVariable<bool> hasFallen && hasFallen.Value)
                    hasFallen.Value = false;
            }
            catch { }
        }

        /// <summary>
        /// Server only. The private PlayerBody.Dash(direction): -1 is the old DashLeft(),
        /// +1 the old DashRight(). The game's own stamina and sliding checks still apply.
        /// </summary>
        public static void Dash(PlayerBody body, float direction)
        {
            if (body == null) return;
            ResolveMembers();
            try { _dashMethod?.Invoke(body, new object[] { direction }); }
            catch { }
        }

        public static void DashLeft(PlayerBody body) => Dash(body, -1f);
        public static void DashRight(PlayerBody body) => Dash(body, 1f);

        // ------------------------------------------------------------------
        // Look angle relay
        // ------------------------------------------------------------------

        private delegate void LookAngleRpc3(PlayerInput input, short x, short y, RpcParams rpcParams);
        private delegate void LookAngleRpc4(PlayerInput input, short x, short y, ushort sequence, RpcParams rpcParams);

        private static LookAngleRpc3 _lookAngleRpc3;
        private static LookAngleRpc4 _lookAngleRpc4;
        private static AccessTools.FieldRef<PlayerInput, ushort> _lookAngleSequence;
        private static ushort _fallbackLookAngleSequence;
        private static bool _lookAngleResolved;

        private static void ResolveLookAngle()
        {
            if (_lookAngleResolved) return;
            _lookAngleResolved = true;

            foreach (MethodInfo m in typeof(PlayerInput).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name != "Server_LookAngleInputRpc") continue;
                ParameterInfo[] p = m.GetParameters();
                try
                {
                    if (p.Length == 4 && p[2].ParameterType == typeof(ushort))
                        _lookAngleRpc4 = (LookAngleRpc4)Delegate.CreateDelegate(typeof(LookAngleRpc4), m);
                    else if (p.Length == 3)
                        _lookAngleRpc3 = (LookAngleRpc3)Delegate.CreateDelegate(typeof(LookAngleRpc3), m);
                }
                catch { }
            }

            if (_lookAngleRpc4 != null && AccessTools.Field(typeof(PlayerInput), "lookAngleSequence")?.FieldType == typeof(ushort))
                _lookAngleSequence = AccessTools.FieldRefAccess<PlayerInput, ushort>("lookAngleSequence");

            if (_lookAngleRpc3 == null && _lookAngleRpc4 == null)
                Debug.LogWarning("[MaxPractice] PlayerInput.Server_LookAngleInputRpc not found - AI goalie head turns won't reach clients on this build.");
        }

        /// <summary>
        /// Server only. Send an AI player's look angle the way the game's own
        /// Client_LookAngleInputRpc relay does. B1692 added a ushort sequence to
        /// Server_LookAngleInputRpc (receivers drop anything older than what they have
        /// applied). It comes from PlayerInput's private lookAngleSequence, which is also
        /// what a late joiner's reliable resync sends, so that counter is advanced here too.
        /// </summary>
        public static void SendLookAngle(PlayerInput input, short x, short y, BaseRpcTarget target)
        {
            if (input == null || target == null) return;
            ResolveLookAngle();
            RpcParams rpcParams = target;
            try
            {
                if (_lookAngleRpc4 != null)
                {
                    ushort sequence = _lookAngleSequence != null
                        ? ++_lookAngleSequence(input)
                        : ++_fallbackLookAngleSequence;
                    _lookAngleRpc4(input, x, y, sequence, rpcParams);
                }
                else
                {
                    _lookAngleRpc3?.Invoke(input, x, y, rpcParams);
                }
            }
            catch { }
        }

        /// <summary>
        /// Server only. Make <paramref name="puck"/> the stick's "last touched puck" -
        /// what the game's respawn-my-puck and PuckRegistry.GetPlayerPuck read - and note
        /// the touch in this layer's own history.
        /// </summary>
        public static void SetLastTouchedPuck(Player player, Puck puck)
        {
            if (player == null || puck == null) return;
            RecordTouch(puck, player);

            if (player.Stick == null || puck.NetworkObject == null || !puck.NetworkObject.IsSpawned) return;
            ResolveMembers();
            try { _setLastTouchedPuck?.Invoke(player.Stick, new object[] { puck }); }
            catch { }
        }

        /// <summary>
        /// Server only. PlayerBody.Server_Teleport was removed from the game; this is the
        /// same sequence it ran - move the body, kill its velocity, then bring the stick
        /// along and reset the stick's PID controllers so it does not whip back toward
        /// where it used to be.
        /// </summary>
        public static void Teleport(PlayerBody body, Vector3 position, Quaternion rotation)
        {
            if (body == null) return;
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer) return;

            body.transform.position = position;
            body.transform.rotation = rotation;

            Rigidbody rb = body.Rigidbody;
            if (rb != null)
            {
                rb.position = position;
                rb.rotation = rotation;
                Settle(rb);
            }

            Stick stick = body.Player != null ? body.Player.Stick : null;
            if (stick == null) return;

            Rigidbody stickRb = stick.Rigidbody;
            if (stickRb != null)
            {
                stickRb.position = position;
                stickRb.rotation = rotation;
                Settle(stickRb);
            }

            ResolveMembers();
            try
            {
                (_shaftPidField?.GetValue(stick) as Vector3PIDController)?.Reset();
                (_bladePidField?.GetValue(stick) as Vector3PIDController)?.Reset();
            }
            catch { }
        }

        /// <summary>
        /// Stop a rigidbody dead, including the pushes already queued for this physics tick.
        /// Those survive a velocity reset: a stick that had just been pulled at a body far away
        /// shot off after the teleport that brought the two back together.
        /// </summary>
        private static void Settle(Rigidbody rb)
        {
            if (rb.isKinematic) return;
            rb.linearVelocity = Vector3.zero;
            rb.angularVelocity = Vector3.zero;
            rb.Sleep();     // drops the queued forces
            rb.WakeUp();
        }
    }
}
