// GoalieAIManager.cs - AI goalie lifecycle, Harmony patches, and vote-driven enable/disable.
// Adapted from ToastersRinkSuite reference for Puck B323 + MaxPractice integration.

using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    /// <summary>
    /// Manages AI goalie lifecycle: spawning, despawning, and integration with the rest of MaxPractice.
    /// Per-team /dummy* commands use SpawnAIGoalie/DespawnAIGoalie directly. When auto-management is
    /// enabled (e.g. via /votegoalies), Tick() fills empty goalie slots automatically each second.
    /// </summary>
    public static class GoalieAIManager
    {
        // Toggles automatic AI goalie management. /dummy* commands always work; this flag controls
        // whether Tick() actively spawns/despawns based on goalie slot vacancy.
        public static bool AutoEnabled = false;

        // Fake client IDs match FakePlayerDetector constants so existing CompTweaks-compat patches in
        // PracticePatches.cs (which detect bots by clientId) keep working.
        private const ulong RedClientId = FakePlayerDetector.FAKE_RED_CLIENT_ID;   // 1111112
        private const ulong BlueClientId = FakePlayerDetector.FAKE_BLUE_CLIENT_ID; // 1111111

        // Usernames also match existing FakePlayerDetector "Dummy" substring check.
        private const string RedBotName = "DummyRed";
        private const string BlueBotName = "DummyBlue";

        // Tracked AI goalie GoalieAI components (player objects are tracked via MaxPracticePlugin.RedTeamDummy/BlueTeamDummy).
        private static GoalieAI redAIComponent;
        private static GoalieAI blueAIComponent;

        // Throttle automatic evaluation.
        private static float nextEvalTime;
        private const float EvalInterval = 1.0f;

        // Prevent re-entry during spawn/despawn.
        private static bool isProcessing;

        // When true, the PlayerRegistry postfixes don't filter fake players out — needed so
        // the replay recorder captures their movement, and so this mod can find its own
        // bots through the same registry it hides them from.
        internal static bool bypassFilter;

        /// <summary>See <see cref="bypassFilter"/>. Save and restore around the read.</summary>
        internal static bool BypassFakePlayerFilter
        {
            get => bypassFilter;
            set => bypassFilter = value;
        }

        /// <summary>
        /// While true, the game mode's "has joined / has left the server" and "joined team"
        /// broadcasts are dropped. Set around the synchronous spawn or despawn of a fake
        /// player - see Game.SpawnFakePlayer - so the suppression is exact rather than a
        /// guess from the wording of the message.
        /// </summary>
        internal static bool SuppressPlayerAnnouncements;

        public static Player RedAIGoalie => MaxPracticePlugin.RedTeamDummy;
        public static Player BlueAIGoalie => MaxPracticePlugin.BlueTeamDummy;

        public static bool IsAIGoalie(Player player)
        {
            if (player == null) return false;
            return player == RedAIGoalie || player == BlueAIGoalie;
        }

        public static bool IsAIGoalieClientId(ulong clientId)
        {
            return clientId == RedClientId || clientId == BlueClientId;
        }

        /// <summary>
        /// Compute crease spawn position + rotation for a team. Replaces reference's
        /// RandomGoalSpots. Measured off the live net (see GoalGeometry) so the goalie spawns
        /// in its crease rather than at the vanilla goal line on a CompAdjust-resized rink.
        /// </summary>
        private static (Vector3 pos, Quaternion rot) GetCreasePosition(PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;
            Vector3 pos = GoalGeometry.Get(team);
            pos.z += isRed ? 1.2f : -1.2f;
            pos.y = 0f;
            Quaternion rot = Quaternion.LookRotation(isRed ? Vector3.forward : Vector3.back);
            return (pos, rot);
        }

        /// <summary>
        /// Toggle auto-evaluation. When disabled, removes both AI goalies if they were auto-spawned.
        /// </summary>
        public static void SetAutoEnabled(bool value)
        {
            AutoEnabled = value;
            if (!AutoEnabled)
            {
                DespawnAll();
            }
            else
            {
                nextEvalTime = 0f; // force immediate evaluation
            }
        }

        // When > 0, GameOver fired and we're holding off DespawnAll until the win/loss
        // animation finishes. Tick checks this every frame regardless of AutoEnabled.
        private static float endOfGameDespawnTime = 0f;

        public static void Tick()
        {
            // End-of-game deferred despawn — runs even when AutoEnabled is false, since GameOver
            // can fire while a /dummy AI is alive.
            if (endOfGameDespawnTime > 0f && Time.time >= endOfGameDespawnTime)
            {
                endOfGameDespawnTime = 0f;

                // Only if the game is still over. This timer is set on GameOver and fires 11 s
                // later to let the win/loss animation finish, but nothing said the phase had to
                // still be GameOver when it lands. A server that resets quickly can be back in
                // Warmup by then, and the timer would wipe the goalies that warmup had already
                // spawned - including one someone had just asked for with /dummy. They come back
                // on the next evaluation, so the symptom was goalies blinking out a few seconds
                // into warmup for no visible reason.
                var gmNow = Game.GameManager;
                GamePhase phaseNow = gmNow != null ? gmNow.Phase : GamePhase.None;
                if (phaseNow == GamePhase.GameOver || phaseNow == GamePhase.PostGame || phaseNow == GamePhase.None)
                    DespawnAll();
            }

            if (isProcessing) return;

            // Whether or not AutoEnabled is on: a /dummy goalie needs looking after just as much.
            CheckGoalies();

            if (!AutoEnabled) return;
            if (Time.time < nextEvalTime) return;
            nextEvalTime = Time.time + EvalInterval;

            try
            {
                EvaluateGoalieNeeds();
            }
            catch (Exception e)
            {
                Debug.LogError($"[MaxPractice] GoalieAIManager.Tick error: {e.Message}");
            }
        }

        private static void EvaluateGoalieNeeds()
        {
            var gm = Game.GameManager;
            if (gm == null) return;

            GamePhase phase = gm.Phase;

            // Skip during GameOver/PostGame/None/Replay. Replay despawns humans, which would
            // trick us into spawning AI.
            //
            // PostGame belongs here for the same reason but was missing. GameOver defers its
            // despawn by 11 s so the win/loss animation can play, and PostGame typically starts
            // a second or two into that window - so this ran with isWarmup false, decided both
            // empty goalie slots needed filling, and spawned a pair of AI goalies moments before
            // the timer despawned them. Worse, once the timer had fired and cleared itself, the
            // next evaluation spawned them straight back, giving a spawn/despawn cycle every
            // EvalInterval for the whole of PostGame.
            if (phase == GamePhase.GameOver || phase == GamePhase.PostGame ||
                phase == GamePhase.None || phase == GamePhase.Replay)
                return;

            bool hasHumanRedGoalie = false;
            bool hasHumanBlueGoalie = false;

            var pm = Game.Players;
            if (pm == null) return;

            foreach (Player player in pm.GetSpawnedPlayers(false))
            {
                if (player == null) continue;
                if (player.IsReplay) continue;
                if (IsAIGoalie(player)) continue;
                if (player.Role == PlayerRole.Goalie)
                {
                    if (player.Team == PlayerTeam.Red) hasHumanRedGoalie = true;
                    else if (player.Team == PlayerTeam.Blue) hasHumanBlueGoalie = true;
                }
            }

            // The loop above only sees a goalie who is on the ice AS a goalie. One who has
            // been pulled for an extra skater is spawned as an Attacker - and is not spawned
            // at all for the moment in between - but still holds the G position, and the net
            // is still theirs to come back to. Without this the AI stepped into it the second
            // they left. HasRealGoalieOnTeam asks the slot itself.
            if (!hasHumanRedGoalie) hasHumanRedGoalie = PracticeHelpers.HasRealGoalieOnTeam(PlayerTeam.Red);
            if (!hasHumanBlueGoalie) hasHumanBlueGoalie = PracticeHelpers.HasRealGoalieOnTeam(PlayerTeam.Blue);

            bool isWarmup = phase == GamePhase.Warmup;

            // Fill empty goalie slot(s). During warmup, only fill red (matches reference behavior).
            if (!hasHumanRedGoalie && RedAIGoalie == null) SpawnAIGoalie(PlayerTeam.Red);
            else if (hasHumanRedGoalie && RedAIGoalie != null) DespawnAIGoalie(PlayerTeam.Red);

            // A blue goalie left over from a game goes when warmup starts, but only one this
            // method added. It used to remove any blue goalie, so /dummyblue lasted a second, and
            // with GoalieAIPersistDuringGame on as well the two kept spawning and removing it.
            if (!hasHumanBlueGoalie && !isWarmup && BlueAIGoalie == null) blueWasAutoFilled = SpawnAIGoalie(PlayerTeam.Blue);
            else if (BlueAIGoalie != null && (hasHumanBlueGoalie || (isWarmup && blueWasAutoFilled && !ConfigManager.Config.GoalieAIPersistDuringGame)))
                DespawnAIGoalie(PlayerTeam.Blue);
        }

        /// <summary>The blue goalie on the ice was put there by EvaluateGoalieNeeds. Cleared by every new spawn.</summary>
        private static bool blueWasAutoFilled;

        // ----------- Looking after the goalies -----------
        //
        // The game respawns players; it never respawns these. Its game mode works through the
        // roster, and this mod hides its goalies from the roster. So whatever took one out of
        // action - a fall it could not finish, another mod removing or "killing" the body, physics
        // throwing it out of the building - was permanent, because the only thing ever checked was
        // that the Player object still existed.
        //
        // This looks at the goalie itself, in every phase one belongs on the ice, and starts it
        // over with a fresh character when it has been out of action for longer than it should.

        private const float CheckInterval = 0.5f;
        private const float DownLimit = 9f;        // the game's own fall and recovery takes about 7 s
        private const float MissingLimit = 1f;
        private const float BrokenLimit = 0.75f;   // two checks in a row
        private const float StartLimit = 8f;       // the brain's start-up wait is 1.5 s, 5.5 s at worst
        private const float RespawnSpacing = 5f;

        private static float nextCheckTime;
        private static float redFineAt, blueFineAt;          // last time each was seen in working order
        private static float redRespawnedAt = -99f, blueRespawnedAt = -99f;

        private static bool BelongsOnIce(GamePhase phase)
        {
            return phase == GamePhase.Warmup || phase == GamePhase.PreGame || phase == GamePhase.FaceOff ||
                   phase == GamePhase.Play || phase == GamePhase.BlueScore || phase == GamePhase.RedScore ||
                   phase == GamePhase.Intermission;
        }

        private static void CheckGoalies()
        {
            if (Time.time < nextCheckTime) return;
            nextCheckTime = Time.time + CheckInterval;

            var gm = Game.GameManager;
            bool onDuty = gm != null && BelongsOnIce(gm.Phase);

            CheckGoalie(PlayerTeam.Red, RedAIGoalie, redAIComponent, onDuty, ref redFineAt, ref redRespawnedAt);
            CheckGoalie(PlayerTeam.Blue, BlueAIGoalie, blueAIComponent, onDuty, ref blueFineAt, ref blueRespawnedAt);
        }

        private static void CheckGoalie(PlayerTeam team, Player goalie, GoalieAI brain, bool onDuty, ref float fineAt, ref float respawnedAt)
        {
            float limit = 0f;
            string problem = onDuty && goalie != null ? FindProblem(goalie, brain, out limit) : null;
            if (problem == null) { fineAt = Time.time; return; }

            if (Time.time - fineAt < limit) return;
            if (Time.time - respawnedAt < RespawnSpacing) return;

            respawnedAt = Time.time;
            Debug.Log($"[MaxPractice] {team} AI goalie {problem}. Putting a fresh one in the crease.");
            StartOver(team);
        }

        /// <summary>What is wrong with a goalie right now and how long that is allowed to last, or null.</summary>
        private static string FindProblem(Player goalie, GoalieAI brain, out float limit)
        {
            PlayerBody body = goalie.PlayerBody;

            limit = MissingLimit;
            if (body == null || !goalie.IsCharacterSpawned) return "lost its body";

            // Written so that NaN fails it: every ordinary comparison with NaN is false.
            limit = BrokenLimit;
            Vector3 pos = body.transform.position;
            bool intact = pos.sqrMagnitude < 1000f * 1000f;
            if (intact && goalie.Stick != null)
                intact = (goalie.Stick.transform.position - pos).sqrMagnitude < 15f * 15f;
            if (!intact) return "was thrown out of the rink";

            limit = MissingLimit;
            if (brain == null) return "stopped responding";

            limit = DownLimit;
            if (GoalieAI.IsDown(body)) return "could not get back up";
            if (body.KeepUpright != null && body.KeepUpright.Balance < 0.99f) return "could not get its balance back";

            limit = StartLimit;
            if (!brain.IsRunning) return "never got going";

            return null;
        }

        /// <summary>A new body, stick and brain in the crease for a goalie that is already on the server.</summary>
        private static void StartOver(PlayerTeam team)
        {
            Player goalie = team == PlayerTeam.Red ? RedAIGoalie : BlueAIGoalie;
            isProcessing = true;
            try
            {
                RestoreState(goalie, team);
                var (pos, rot) = GetCreasePosition(team);
                // The game only drops the old character when all of it is there: a body without its
                // stick would be left standing next to the new one.
                if (!goalie.IsCharacterSpawned) goalie.Server_DespawnCharacter();
                goalie.Server_SpawnCharacter(pos, rot, PlayerRole.Goalie);   // drops the old character first
                AttachAIComponent(goalie, team);
            }
            catch (Exception e)
            {
                Debug.LogError($"[MaxPractice] GoalieAIManager: Error respawning {team} AI goalie: {e.Message}");
            }
            finally
            {
                isProcessing = false;
            }
        }

        /// <summary>
        /// Back to the state an AI goalie joins in, for one that was benched, moved or sent to
        /// spectate rather than losing its body.
        ///
        /// On a public server that is TeamSelect, whatever the spawn asked for, and it stays
        /// there: it never picks a position. Not Play. The game answers that by spawning the
        /// player at the position they claimed, finds none, and logs a NullReferenceException.
        /// </summary>
        private static void RestoreState(Player goalie, PlayerTeam team)
        {
            if (goalie.Phase == PlayerPhase.TeamSelect && goalie.Team == team && goalie.Role == PlayerRole.Goalie) return;
            goalie.Server_SetGameState(PlayerPhase.TeamSelect, team, PlayerRole.Goalie);
        }

        /// <summary>
        /// Have the goalie standing in its crease, ready: moved there if it is in working order,
        /// started over if it is missing, down or broken.
        /// </summary>
        private static void PutInCrease(PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;
            Player goalie = isRed ? RedAIGoalie : BlueAIGoalie;
            if (goalie == null) return;

            if (goalie.NetworkObject == null || !goalie.NetworkObject.IsSpawned)
            {
                UntrackAIGoalie(team);
                if (isRed) redAIComponent = null; else blueAIComponent = null;
                return;
            }

            // A brain still inside its start-up wait is not a reason to start over.
            GoalieAI brain = isRed ? redAIComponent : blueAIComponent;
            if (FindProblem(goalie, brain, out float limit) != null && limit != StartLimit)
            {
                StartOver(team);
                return;
            }

            var (pos, rot) = GetCreasePosition(team);
            Game.Teleport(goalie.PlayerBody, pos, rot);
        }

        /// <summary>
        /// Spawn an AI goalie for a team. Returns true on success. Idempotent — does nothing if one
        /// already exists for that team.
        /// </summary>
        public static bool SpawnAIGoalie(PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;
            if ((isRed ? RedAIGoalie : BlueAIGoalie) != null) return true;
            if (!isRed) blueWasAutoFilled = false;

            isProcessing = true;
            try
            {
                var playerManager = Game.Players;
                if (playerManager == null)
                {
                    Debug.LogError("[MaxPractice] GoalieAIManager: PlayerManager not available");
                    return false;
                }

                ulong clientId = isRed ? RedClientId : BlueClientId;
                string botName = isRed ? RedBotName : BlueBotName;

                // If a leftover Player object exists at this clientId, reuse it. Unfiltered:
                // PlayerRegistry hides this mod's fake players from every ordinary lookup.
                Player existing = playerManager.GetPlayerByClientIdUnfiltered(clientId);
                if (existing != null)
                {
                    if (!existing.IsCharacterSpawned)
                    {
                        var (creasePos, creaseRot) = GetCreasePosition(team);
                        existing.Server_SpawnCharacter(creasePos, creaseRot, PlayerRole.Goalie);
                    }
                    TrackAIGoalie(existing, team);
                    AttachAIComponent(existing, team);
                    ConfigManager.Log($"GoalieAIManager: Reattached AI to existing {botName}");
                    return true;
                }

                PlayerGameState gameState = new PlayerGameState
                {
                    Phase = PlayerPhase.Play,
                    Team = team,
                    Role = PlayerRole.Goalie
                };

                PlayerCustomizationState customization = Game.StockCustomization();

                Player aiPlayer = Game.SpawnFakePlayer(
                    clientId,
                    gameState,
                    customization,
                    PlayerHandedness.Right,
                    "0",          // steamId
                    botName,      // username
                    62);          // number
                if (aiPlayer == null)
                {
                    Debug.LogError($"[MaxPractice] GoalieAIManager: Failed to spawn {botName}");
                    return false;
                }

                var (pos, rot) = GetCreasePosition(team);
                aiPlayer.Server_SpawnCharacter(pos, rot, PlayerRole.Goalie);

                TrackAIGoalie(aiPlayer, team);
                AttachAIComponent(aiPlayer, team);
                ConfigManager.Log($"GoalieAIManager: Spawned {botName}");
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"[MaxPractice] GoalieAIManager: Error spawning AI goalie for {team}: {e.Message}\n{e.StackTrace}");
                return false;
            }
            finally
            {
                isProcessing = false;
            }
        }

        private static void TrackAIGoalie(Player player, PlayerTeam team)
        {
            MaxPracticePlugin.FakePlayers.Add(player);
            if (team == PlayerTeam.Red) MaxPracticePlugin.RedTeamDummy = player;
            else MaxPracticePlugin.BlueTeamDummy = player;
        }

        private static void UntrackAIGoalie(PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;
            Player p = isRed ? MaxPracticePlugin.RedTeamDummy : MaxPracticePlugin.BlueTeamDummy;
            if (p != null) MaxPracticePlugin.FakePlayers.Remove(p);
            if (isRed) MaxPracticePlugin.RedTeamDummy = null;
            else MaxPracticePlugin.BlueTeamDummy = null;
        }

        private static void AttachAIComponent(Player player, PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;

            // A new one starts with a clean record. It used to inherit how long the one before it
            // had been in trouble, and was replaced again before it could start.
            if (isRed) redFineAt = Time.time; else blueFineAt = Time.time;

            GoalieAI existing = isRed ? redAIComponent : blueAIComponent;
            if (existing != null)
            {
                try { UnityEngine.Object.Destroy(existing); } catch { }
            }

            if (player.PlayerBody == null) return;

            GoalieAI ai = player.PlayerBody.gameObject.AddComponent<GoalieAI>();
            ai.controlledPlayer = player;
            ai.team = team;

            if (isRed) redAIComponent = ai;
            else blueAIComponent = ai;
        }

        private static void ResetLookState(Player player)
        {
            try
            {
                if (player == null || player.PlayerInput == null) return;
                player.PlayerInput.LookInput.ServerValue = false;
                player.PlayerInput.Server_LookInputRpc(false, player.PlayerInput.RpcTarget.Everyone);
            }
            catch { }
        }

        public static bool DespawnAIGoalie(PlayerTeam team)
        {
            bool isRed = team == PlayerTeam.Red;
            Player aiPlayer = isRed ? MaxPracticePlugin.RedTeamDummy : MaxPracticePlugin.BlueTeamDummy;
            if (aiPlayer == null) return false;

            isProcessing = true;
            try
            {
                GoalieAI aiComponent = isRed ? redAIComponent : blueAIComponent;
                ResetLookState(aiPlayer);

                if (aiComponent != null)
                {
                    try { UnityEngine.Object.Destroy(aiComponent); } catch { }
                }

                try
                {
                    if (aiPlayer.IsCharacterSpawned)
                        aiPlayer.Server_DespawnCharacter();

                    Game.DespawnFakePlayer(aiPlayer.NetworkObject);
                }
                catch (Exception e)
                {
                    Debug.LogError($"[MaxPractice] GoalieAIManager: Error despawning AI goalie: {e.Message}");
                }

                if (isRed) redAIComponent = null;
                else blueAIComponent = null;

                UntrackAIGoalie(team);
                ConfigManager.Log($"GoalieAIManager: Despawned AI goalie for {team}");
                return true;
            }
            finally
            {
                isProcessing = false;
            }
        }

        public static void DespawnAll()
        {
            if (RedAIGoalie != null) DespawnAIGoalie(PlayerTeam.Red);
            if (BlueAIGoalie != null) DespawnAIGoalie(PlayerTeam.Blue);
        }

        /// <summary>
        /// Called when a goal is scored — triggers the sad reaction on the AI goalie that got scored on.
        /// </summary>
        public static void OnGoalScored(PlayerTeam scoringTeam)
        {
            // No emotes during warmup — the goalie is a practice dummy and should stay ready,
            // not fall over or jump around when the user is trying to work on their shot.
            try
            {
                var gm = Game.GameManager;
                if (gm != null && gm.Phase == GamePhase.Warmup) return;
            }
            catch { }

            // Scored-on team's goalie: sad reaction. Scoring team's goalie: excited celebration.
            if (scoringTeam == PlayerTeam.Blue)
            {
                if (redAIComponent != null) redAIComponent.TriggerSad();
                if (blueAIComponent != null) blueAIComponent.TriggerCelebrate();
            }
            else if (scoringTeam == PlayerTeam.Red)
            {
                if (blueAIComponent != null) blueAIComponent.TriggerSad();
                if (redAIComponent != null) redAIComponent.TriggerCelebrate();
            }
        }

        /// <summary>
        /// React to game phase changes. Despawns/respawns AI goalies as needed for each phase.
        /// Also handles goal-scored detection: BlueScore/RedScore phases mean that team just scored,
        /// so the OPPOSITE team's AI goalie should trigger sad.
        /// </summary>
        public static void OnGameStateChanged(GamePhase oldPhase, GamePhase newPhase)
        {
            // The nets can be respawned with the level across a phase change, and CompAdjust
            // re-applies the arena resize on pregame. Drop the cached goal lines so the next
            // read measures the nets that exist now instead of waiting out the poll interval.
            GoalGeometry.Invalidate();

            // Goal-scored detection — trigger sad reaction on the team that got scored on.
            if (newPhase == GamePhase.BlueScore) OnGoalScored(PlayerTeam.Blue);
            else if (newPhase == GamePhase.RedScore) OnGoalScored(PlayerTeam.Red);

            // End-of-game: fire long win/loss animations before despawning. Winner does the
            // celebrate dance, loser does the sad reaction. Despawn is deferred to Tick so the
            // animation gets to play out (otherwise DespawnAll destroys the GoalieAI components
            // and the animation never starts).
            if (newPhase == GamePhase.GameOver)
            {
                const float EndOfGameAnimDuration = 10f;
                var gmRef = Game.GameManager;
                if (gmRef != null)
                {
                    int red = gmRef.RedScore;
                    int blue = gmRef.BlueScore;
                    if (red > blue)
                    {
                        if (redAIComponent != null) redAIComponent.TriggerCelebrate(EndOfGameAnimDuration);
                        if (blueAIComponent != null) blueAIComponent.TriggerSad(EndOfGameAnimDuration);
                    }
                    else if (blue > red)
                    {
                        if (blueAIComponent != null) blueAIComponent.TriggerCelebrate(EndOfGameAnimDuration);
                        if (redAIComponent != null) redAIComponent.TriggerSad(EndOfGameAnimDuration);
                    }
                    // Ties: no special end-of-game animation, just despawn after the buffer.
                }
                endOfGameDespawnTime = Time.time + EndOfGameAnimDuration + 1f; // +1s buffer
                return;
            }

            if (newPhase == GamePhase.PostGame)
            {
                // PostGame can fire only a second or two after GameOver. Don't despawn here —
                // the deferred timer set on GameOver handles cleanup once the animation finishes.
                // If GameOver was somehow missed and no timer is pending, fall through to despawn.
                if (endOfGameDespawnTime <= 0f) DespawnAll();
                return;
            }

            // Replay: despawn AI goalie characters (but keep Player objects so the recorder can reference them).
            if (newPhase == GamePhase.Replay)
            {
                DespawnAICharactersOnly();
                return;
            }

            // Goalies ready in their creases for every start. A faceoff used to be the only one
            // that counted, but a shootout goes from intermission straight into play, and a server
            // that skips the faceoff after a replay left the net empty: the replay had taken the
            // goalies' bodies, and only a faceoff gave them back.
            bool freshStart = newPhase == GamePhase.FaceOff
                           || (newPhase == GamePhase.Play && oldPhase != GamePhase.FaceOff)
                           || oldPhase == GamePhase.Replay
                           || oldPhase == GamePhase.Intermission;
            if (freshStart && BelongsOnIce(newPhase))
            {
                PutInCrease(PlayerTeam.Red);
                PutInCrease(PlayerTeam.Blue);
            }

            // They drop the routine by themselves once the phase is over.
            if (newPhase == GamePhase.Intermission)
            {
                if (redAIComponent != null) redAIComponent.TriggerIntermission();
                if (blueAIComponent != null) blueAIComponent.TriggerIntermission();
            }

            nextEvalTime = 0f; // force immediate re-evaluation
        }

        // ----------- Game phase change detection -----------
        // Goal-score is detected via the GamePhase.BlueScore/RedScore phase transitions in
        // OnGameStateChanged below — that path is server-driven (NotifyPhase polled from
        // PracticeManager.Update). Patching Server_NotifyGoalScoredRpc would fire on RPC
        // recipients (clients), where redAIComponent/blueAIComponent are null.

        // Tracks last seen phase so the GameManager state-changed hook can compute oldPhase.
        private static GamePhase lastPhase = GamePhase.None;

        internal static void NotifyPhase(GamePhase current)
        {
            if (current == lastPhase) return;
            GamePhase old = lastPhase;
            lastPhase = current;
            try { OnGameStateChanged(old, current); } catch (Exception e) { Debug.LogError($"[MaxPractice] OnGameStateChanged error: {e}"); }
        }

        // ----------- Phase-change helpers -----------

        private static void DespawnAICharactersOnly()
        {
            try
            {
                ResetLookState(MaxPracticePlugin.RedTeamDummy);
                ResetLookState(MaxPracticePlugin.BlueTeamDummy);

                if (redAIComponent != null) { UnityEngine.Object.Destroy(redAIComponent); redAIComponent = null; }
                if (blueAIComponent != null) { UnityEngine.Object.Destroy(blueAIComponent); blueAIComponent = null; }

                var red = MaxPracticePlugin.RedTeamDummy;
                var blue = MaxPracticePlugin.BlueTeamDummy;
                if (red != null && red.IsCharacterSpawned) red.Server_DespawnCharacter();
                if (blue != null && blue.IsCharacterSpawned) blue.Server_DespawnCharacter();
            }
            catch (Exception e)
            {
                Debug.LogError($"[MaxPractice] GoalieAIManager: DespawnAICharactersOnly error: {e.Message}");
            }
        }

        // ============================================================
        // HARMONY PATCHES
        // ============================================================

        /// <summary>
        /// Suppress the game mode's "has joined / has left the server" and "joined team"
        /// chat lines for fake players.
        ///
        /// Two tests, because neither covers everything alone. The flag is exact - it is up
        /// only for the duration of a spawn or despawn this mod itself started (see
        /// Game.SpawnFakePlayer) - but a fake player can also leave by a route the mod does
        /// not drive, such as the server shutting down or an admin's kick. Those are caught
        /// by name. The announcement wraps the username in a &lt;player=...&gt; tag, so the
        /// name is matched as a substring rather than at the start of the line.
        /// </summary>
        [HarmonyPatch(typeof(ChatManager), nameof(ChatManager.Server_BroadcastChatMessage), new[] { typeof(string), typeof(string) })]
        public static class SuppressBotChatMessagesPatch
        {
            [HarmonyPrefix]
            public static bool Prefix(string content, string color)
            {
                if (content == null) return true;

                bool isAnnouncement = content.Contains("has joined the server")
                                   || content.Contains("has left the server")
                                   || content.Contains(" joined team ");
                if (!isAnnouncement) return true;

                if (SuppressPlayerAnnouncements) return false;

                if (content.Contains(">" + RedBotName + "<") || content.Contains(">" + BlueBotName + "<") ||
                    content.StartsWith(RedBotName + " ") || content.StartsWith(BlueBotName + " "))
                    return false;

                return true;
            }
        }

        /// <summary>
        /// Return <paramref name="source"/> with every MaxPractice fake player removed, or the
        /// same list untouched when it holds none.
        ///
        /// PlayerRegistry.GetPlayers is called from the game's own per-frame and per-tick
        /// paths (scoreboard, bot targeting, statistics), so the shape matters:
        ///
        ///  - It counts first and returns the original list when nothing needs dropping.
        ///  - The copy, when one is needed, is sized exactly and built with an index loop.
        ///    `.Where(...).ToList()` allocated a closure, an iterator and a list that then grew
        ///    by doubling.
        ///
        /// What it must NOT do is filter in place. PlayerRegistry.GetPlayers returns its BACKING
        /// LIST, not a copy, so removing from it deletes the fake player from the game's roster
        /// permanently and the bot vanishes from replays and from every lookup.
        /// Allocating a new list is the price of filtering a collection we do not own.
        ///
        /// Membership is tested against the FakePlayers HashSet by reference rather than through
        /// the broader clientId/username detector: it is one hash probe per player, and the
        /// set is exactly the players this mod spawned.
        /// </summary>
        private static IReadOnlyList<Player> WithoutFakePlayers(IReadOnlyList<Player> source)
        {
            if (source == null) return null;

            var fakes = MaxPracticePlugin.FakePlayers;

            int drop = 0;
            for (int i = 0; i < source.Count; i++)
                if (fakes.Contains(source[i])) drop++;

            if (drop == 0) return source;

            var filtered = new List<Player>(source.Count - drop);
            for (int i = 0; i < source.Count; i++)
            {
                Player p = source[i];
                if (!fakes.Contains(p)) filtered.Add(p);
            }
            return filtered;
        }

        /// <summary>
        /// Strip every kind of MaxPractice fake player (AI goalies, traffic dummies,
        /// passer AIs) from PlayerRegistry.GetPlayers(). The tab scoreboard, vote
        /// thresholds, the game mode's phase preparation, etc. all read this; if a traffic
        /// dummy slips through it shows up on the scoreboard as a real connected player and
        /// the game mode tries to walk it through team and position select.
        /// bypassFilter is set by the replay recorder patches so AI goalies are
        /// captured in replays.
        ///
        /// This used to be a postfix on PlayerManager.GetPlayers / GetSpawnedPlayers. The
        /// roster moved to the static PlayerRegistry, GetSpawnedPlayers is gone, and the
        /// single-player lookups below no longer route through GetPlayers - they walk the
        /// private list directly - so each one needs its own postfix to stay consistent.
        /// </summary>
        [HarmonyPatch(typeof(PlayerRegistry), nameof(PlayerRegistry.GetPlayers))]
        public static class ExcludeFromPlayerListPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ref IReadOnlyList<Player> __result)
            {
                if (bypassFilter) return;
                if (MaxPracticePlugin.FakePlayers.Count == 0) return;
                __result = WithoutFakePlayers(__result);
            }
        }

        /// <summary>
        /// The single-player lookups: a fake player is "not found" unless the filter is
        /// bypassed. Before the registry split these all went through GetPlayers() and so
        /// inherited its filter; now they have to be told.
        ///
        /// GetPlayerBySteamId matters beyond tidiness: GoalCreditTracker only credits a
        /// toucher whose steam id still resolves to a player, so hiding fakes here is what
        /// keeps an AI goalie or a traffic dummy off the goal and assist lines - the job
        /// the old Puck.GetPlayerCollisions postfix did.
        /// </summary>
        [HarmonyPatch]
        public static class ExcludeFromPlayerLookupPatch
        {
            static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                // Client id and steam id are unique, so a fake hit simply means "not found".
                foreach (string name in new[] { "GetPlayerByClientId", "GetPlayerBySteamId" })
                {
                    var method = AccessTools.Method(typeof(PlayerRegistry), name);
                    if (method != null && method.ReturnType == typeof(Player))
                        yield return method;
                    else
                        Debug.LogWarning($"[MaxPractice] PlayerRegistry.{name} not found - fake players stay visible to it.");
                }
            }

            [HarmonyPostfix]
            public static void Postfix(ref Player __result)
            {
                if (bypassFilter) return;
                if (ReferenceEquals(__result, null)) return;
                if (MaxPracticePlugin.FakePlayers.Count == 0) return;
                if (MaxPracticePlugin.FakePlayers.Contains(__result)) __result = null;
            }
        }

        /// <summary>
        /// Username and jersey number are NOT unique, and the registry returns the first
        /// match. If that first match is a fake, a real player further down the list with
        /// the same name or number must still be found - "/kick 62" has to reach the human
        /// wearing 62, not report nobody because an AI goalie wears it too. So on a fake
        /// hit these two look again through the filtered roster instead of giving up.
        /// </summary>
        [HarmonyPatch(typeof(PlayerRegistry), nameof(PlayerRegistry.GetPlayerByUsername))]
        public static class ExcludeFromPlayerUsernameLookupPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ref Player __result, string username, bool caseSensitive)
            {
                if (bypassFilter) return;
                if (ReferenceEquals(__result, null)) return;
                if (!MaxPracticePlugin.FakePlayers.Contains(__result)) return;

                var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                IReadOnlyList<Player> real = PlayerRegistry.GetPlayers();
                __result = null;
                for (int i = 0; i < real.Count; i++)
                {
                    if (string.Equals(real[i].Username, username, comparison))
                    {
                        __result = real[i];
                        return;
                    }
                }
            }
        }

        [HarmonyPatch(typeof(PlayerRegistry), "GetPlayerByNumber")]
        public static class ExcludeFromPlayerNumberLookupPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ref Player __result, int number)
            {
                if (bypassFilter) return;
                if (ReferenceEquals(__result, null)) return;
                if (!MaxPracticePlugin.FakePlayers.Contains(__result)) return;

                IReadOnlyList<Player> real = PlayerRegistry.GetPlayers();
                __result = null;
                for (int i = 0; i < real.Count; i++)
                {
                    if (real[i].Number == number)
                    {
                        __result = real[i];
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// PublicGameMode holds warmup until both teams have a player, and the team-select
        /// screen shows these counts. A lone AI goalie must not count as "red has a player".
        /// </summary>
        [HarmonyPatch(typeof(PlayerRegistry), nameof(PlayerRegistry.CountPlayersByTeam))]
        public static class ExcludeFromTeamCountPatch
        {
            [HarmonyPostfix]
            public static void Postfix(PlayerTeam team, ref int __result)
            {
                if (bypassFilter) return;
                if (__result <= 0) return;
                var fakes = MaxPracticePlugin.FakePlayers;
                if (fakes.Count == 0) return;

                int fakeOnTeam = 0;
                foreach (Player fake in fakes)
                {
                    try
                    {
                        if (fake != null && !fake.IsReplay && fake.Team == team) fakeOnTeam++;
                    }
                    catch { }
                }
                if (fakeOnTeam > 0) __result = Math.Max(0, __result - fakeOnTeam);
            }
        }

        /// <summary>
        /// Fix the TCP server-browser preview response: the game serializes
        /// `NetworkManager.Singleton.ConnectedClientsList.Count` for `players`, but
        /// that list still contains our fake-client-id entries for any AI goalie /
        /// traffic dummy / passer AI in the scene — including ones whose objects
        /// have been despawned (NetworkObject.Despawn doesn't drop the entry
        /// because there's no transport connection to close).
        ///
        /// We subtract the count of fake-client-id entries directly from the live
        /// ConnectedClientsList, so the published count matches what real players
        /// see on the scoreboard (which uses PlayerRegistry.GetPlayers() — already
        /// filtered by our patches). Uses Newtonsoft.Json (a project reference).
        /// </summary>
        [HarmonyPatch(typeof(TCPServer), nameof(TCPServer.SendMessageAsync))]
        public static class FixTcpPlayerCountPatch
        {
            [HarmonyPrefix]
            public static void Prefix(ref string message)
            {
                if (message == null) return;
                // Match BOTH preview-response fields, not just "players" — the
                // string "players" alone could appear in other messages and
                // get corrupted by the deserialize/serialize round-trip.
                if (!message.Contains("\"players\"") || !message.Contains("\"maxPlayers\"")) return;

                try
                {
                    int fakeCount = CountFakeClientEntries();
                    if (fakeCount == 0) return;

                    var response = Newtonsoft.Json.JsonConvert.DeserializeObject<TCPServerPreviewResponse>(message);
                    if (response == null) return;
                    response.players = Math.Max(0, response.players - fakeCount);
                    message = Newtonsoft.Json.JsonConvert.SerializeObject(response);
                }
                catch { }
            }
        }

        /// <summary>
        /// How many ConnectedClientsList entries are MaxPractice fake clients (AI goalies,
        /// traffic dummies, passer AIs) rather than real connections. Every place the game
        /// shows ConnectedClientsList.Count as a player count needs this taken off.
        /// </summary>
        internal static int CountFakeClientEntries()
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || nm.ConnectedClientsList == null) return 0;

                int fakeCount = 0;
                foreach (var client in nm.ConnectedClientsList)
                {
                    if (FakePlayerDetector.IsAnyFakeClientId(client.ClientId))
                        fakeCount++;
                }
                return fakeCount;
            }
            catch { return 0; }
        }

        /// <summary>
        /// Fix the player count in the server log. ServerManager writes
        /// "Client connected ({id}) {ConnectedClientsList.Count}/{maxPlayers}" (and the
        /// same line for disconnects), so every AI goalie, traffic dummy and passer AI on
        /// the ice was counted as a player: "3/12" with two humans and one AI goalie.
        ///
        /// The transpiler adds one call right after that get_Count, which takes the fake
        /// entries off. The game's own logger and line format stay as they are. These two
        /// handlers and the TCP preview above are the only places the game reads
        /// ConnectedClientsList.Count. (Both handlers are private, hence the string names.)
        /// </summary>
        [HarmonyPatch]
        public static class FixServerLogPlayerCountPatch
        {
            static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                foreach (string name in new[] { "OnClientConnectedToServer", "OnClientDisconnectedFromServer" })
                {
                    var method = AccessTools.Method(typeof(ServerManager), name);
                    if (method != null)
                        yield return method;
                    else
                        Debug.LogWarning($"[MaxPractice] ServerManager.{name} not found - its log line will count AI goalies as players.");
                }
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, System.Reflection.MethodBase original)
            {
                var getList = AccessTools.PropertyGetter(typeof(NetworkManager), nameof(NetworkManager.ConnectedClientsList));
                var subtract = AccessTools.Method(typeof(FixServerLogPlayerCountPatch), nameof(WithoutFakeClients));

                bool previousWasGetList = false;
                int patched = 0;
                foreach (CodeInstruction instruction in instructions)
                {
                    yield return instruction;

                    var called = instruction.operand as System.Reflection.MethodInfo;
                    if (previousWasGetList && subtract != null && called != null && called.Name == "get_Count")
                    {
                        // Stack holds the int count; WithoutFakeClients(int) leaves the corrected one.
                        yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, subtract);
                        patched++;
                    }
                    previousWasGetList = getList != null && called == getList;
                }

                if (patched == 0)
                    Debug.LogWarning($"[MaxPractice] Could not fix the player count in ServerManager.{original?.Name} - its log line will count AI goalies as players.");
            }

            public static int WithoutFakeClients(int count)
            {
                return Math.Max(0, count - CountFakeClientEntries());
            }
        }

        /// <summary>
        /// Bypass the PlayerRegistry filtering while the replay recorder seeds itself, so AI
        /// goalies get captured in replay events. Server_StartRecording walks
        /// PlayerRegistry.GetPlayers() to record everyone already on the ice.
        /// </summary>
        [HarmonyPatch(typeof(ReplayRecorder), nameof(ReplayRecorder.Server_StartRecording))]
        public static class ReplayStartRecordingPatch
        {
            [HarmonyPrefix] public static void Prefix() => bypassFilter = true;
            [HarmonyFinalizer] public static void Finalizer() => bypassFilter = false;
        }

        [HarmonyPatch(typeof(ReplayRecorder), "Server_Tick")]
        public static class ReplayTickPatch
        {
            [HarmonyPrefix] public static void Prefix() => bypassFilter = true;
            [HarmonyFinalizer] public static void Finalizer() => bypassFilter = false;
        }

        /// <summary>
        /// During phase transitions the game can clear Role to None before the recorder
        /// captures the body spawn event. Force-correct AI goalies back to Goalie role.
        /// (Both recorder methods are private now, hence the string names.)
        /// </summary>
        [HarmonyPatch(typeof(ReplayRecorder), "Server_AddPlayerBodySpawnedEvent")]
        public static class FixReplayBodySpawnedRolePatch
        {
            [HarmonyPrefix]
            public static void Prefix(PlayerBody playerBody)
            {
                if (playerBody == null || playerBody.Player == null) return;
                if (!IsAIGoalieClientId(playerBody.OwnerClientId)) return;
                if (playerBody.Player.Role != PlayerRole.Goalie)
                    playerBody.Player.Server_SetGameState(role: PlayerRole.Goalie);
            }
        }

        [HarmonyPatch(typeof(ReplayRecorder), "Server_AddPlayerSpawnedEvent")]
        public static class FixReplayPlayerSpawnedRolePatch
        {
            [HarmonyPrefix]
            public static void Prefix(Player player)
            {
                if (player == null) return;
                if (!IsAIGoalieClientId(player.OwnerClientId)) return;
                if (player.Role != PlayerRole.Goalie)
                    player.Server_SetGameState(role: PlayerRole.Goalie);
            }
        }

        /// <summary>
        /// When a human player spawns as goalie, despawn ALL AI goalies on the same team.
        /// </summary>
        [HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnCharacter))]
        public static class PlayerSpawnCharacterPatch
        {
            [HarmonyPostfix]
            public static void Postfix(Player __instance, Vector3 position, Quaternion rotation, PlayerRole role)
            {
                if (isProcessing) return;
                if (role != PlayerRole.Goalie) return;
                if (__instance == null || IsAIGoalie(__instance)) return;
                // A replay ghost of a goalie is not a human taking the net.
                if (__instance.IsReplay) return;

                PlayerTeam team = __instance.Team;
                if (team == PlayerTeam.Red && RedAIGoalie != null) DespawnAIGoalie(PlayerTeam.Red);
                else if (team == PlayerTeam.Blue && BlueAIGoalie != null) DespawnAIGoalie(PlayerTeam.Blue);

                nextEvalTime = 0f;
            }
        }

        /// <summary>
        /// Postfix-correct the ServerFull rejection so fake-clientId AI goalies don't permanently
        /// consume real player slots. NetworkObject.Despawn doesn't remove the entry from
        /// ConnectedClientsList (there's no transport connection to close), so slots stay consumed
        /// after we despawn — until the server restarts.
        /// (GetConnectionRejectionCode is private now, hence the string name.)
        /// </summary>
        [HarmonyPatch(typeof(ConnectionApprovalManager), "GetConnectionRejectionCode")]
        public static class FixServerFullCountPatch
        {
            [HarmonyPostfix]
            public static void Postfix(ConnectionApprovalManager __instance, ConnectionApproval connectionApproval, ref ConnectionRejectionCode? __result)
            {
                if (__result != ConnectionRejectionCode.ServerFull) return;
                try
                {
                    var cfg = __instance.ServerManager.ServerConfig;
                    int realCount = NetworkManager.Singleton.ConnectedClientsList.Count(c =>
                        c.ClientId != connectionApproval.ClientID && !FakePlayerDetector.IsAnyFakeClientId(c.ClientId));
                    if (realCount < cfg.maxPlayers) __result = null; // approve
                }
                catch { }
            }
        }

        // Goal and assist attribution: the old Puck.GetPlayerCollisions /
        // GetPlayerCollisionsByTeam postfixes that stripped fake players from the puck's
        // last-touched list have no target any more - the list is gone. The game credits
        // goals from GoalCreditTracker, which drops any toucher whose steam id does not
        // resolve through PlayerRegistry.GetPlayerBySteamId; ExcludeFromPlayerLookupPatch
        // above makes that lookup miss for fakes, which has the same effect. This mod's
        // own touch history (Game.GetPlayerCollisions) never records a fake to begin with.
    }

    /// <summary>
    /// Lightweight vote tracker for /votegoalies. Toggles GoalieAIManager.AutoEnabled on success.
    /// Independent of the game's VoteManager (which has a fixed enum of vote types).
    /// </summary>
    public static class GoalieVote
    {
        private const float VoteDuration = 45f;

        public static bool IsActive { get; private set; }
        private static float endTime;
        private static bool targetState;  // what we're voting to set AutoEnabled to
        private static readonly HashSet<ulong> yesVotes = new HashSet<ulong>();
        private static int eligibleCount;
        private static int votesNeeded;

        /// <summary>
        /// Start a vote if one isn't active. Returns true on success.
        /// </summary>
        public static bool Start(Player initiator, out string reason)
        {
            reason = null;
            if (IsActive) { reason = "A goalie-AI vote is already in progress."; return false; }

            int real = Mathf.Max(1, CountRealPlayers());

            IsActive = true;
            endTime = Time.realtimeSinceStartup + VoteDuration;
            targetState = !GoalieAIManager.AutoEnabled;
            yesVotes.Clear();
            eligibleCount = real;
            votesNeeded = (real / 2) + 1; // simple majority — solo player passes instantly (1/1)

            // The initiator's call counts as a yes.
            if (initiator != null)
            {
                ulong initId = initiator.OwnerClientId;
                yesVotes.Add(initId);
            }

            // If the initiator alone already meets the threshold (e.g. solo player on the
            // server), pass the vote immediately rather than leaving it open for 45s.
            if (yesVotes.Count >= votesNeeded)
            {
                Finish(true);
            }
            return true;
        }

        /// <summary>
        /// Submit a yes vote. Returns (counted, finished, passed).
        /// </summary>
        public static (bool counted, bool finished, bool passed) Vote(ulong clientId)
        {
            if (!IsActive) return (false, false, false);
            if (!yesVotes.Add(clientId)) return (false, false, false);
            if (yesVotes.Count >= votesNeeded)
            {
                Finish(true);
                return (true, true, true);
            }
            return (true, false, false);
        }

        public static void Tick()
        {
            if (!IsActive) return;
            if (Time.realtimeSinceStartup >= endTime) Finish(false);
        }

        private static void Finish(bool passed)
        {
            IsActive = false;
            if (passed)
            {
                GoalieAIManager.SetAutoEnabled(targetState);
            }
            // Notify all clients (caller-side messaging via PracticeHelpers happens in the command handler too).
            string verb = targetState ? "ENABLE" : "DISABLE";
            string outcome = passed ? "<color=#00FF00>PASSED</color>" : "<color=#FF6666>FAILED</color>";
            PracticeHelpers.SendChatMessage(null, $"<size=70%>Vote to {verb} AI goalies: {outcome} ({yesVotes.Count}/{votesNeeded})</size>");
            yesVotes.Clear();
        }

        public static int CurrentYes => yesVotes.Count;
        public static int Needed => votesNeeded;
        public static bool TargetState => targetState;
        public static float SecondsRemaining => Mathf.Max(0f, endTime - Time.realtimeSinceStartup);

        private static int CountRealPlayers()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null) return 0;
            int n = 0;
            foreach (var c in nm.ConnectedClientsList)
            {
                // ID-based first — catches stale entries whose PlayerObject is
                // already despawned. Player-based check is the fallback for any
                // fake player whose ID falls outside our reserved ranges.
                if (FakePlayerDetector.IsAnyFakeClientId(c.ClientId)) continue;
                if (FakePlayerDetector.IsAnyFakePlayer(c.PlayerObject?.GetComponent<Player>())) continue;
                n++;
            }
            return n;
        }
    }
}
