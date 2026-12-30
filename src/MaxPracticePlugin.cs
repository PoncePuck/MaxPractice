// MaxPractice Plugin - Practice mode features for Puck game
// Handles: Save practice, dummy goalies, infinite stamina, puck spawning, handling drills

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using MaxPractice;

public class MaxPracticePlugin : IPuckPlugin
{
    public static MaxPracticePlugin Instance { get; private set; }
    internal Harmony harmony;

    // Track active practice sessions (steamId -> coroutine)
    public static Dictionary<ulong, Coroutine> ActiveShooterSessions = new Dictionary<ulong, Coroutine>();
    
    // Track active tip practice sessions (steamId -> coroutine)
    public static Dictionary<ulong, Coroutine> ActiveTipPracSessions = new Dictionary<ulong, Coroutine>();
    
    // Track spawned pucks per session
    public static Dictionary<ulong, List<Puck>> SpawnedPucks = new Dictionary<ulong, List<Puck>>();

    // Track spawned dummy goalies per team
    public static Player RedTeamDummy = null;
    public static Player BlueTeamDummy = null;

    // Fake player registry
    public static HashSet<Player> FakePlayers = new HashSet<Player>();
    
    // Infinite stamina tracking (only during warmup)
    public static HashSet<ulong> InfiniteStaminaPlayers = new HashSet<ulong>();
    
    // Track last puck spawn time per player (for cooldown)
    public static Dictionary<ulong, float> LastPuckSpawnTime = new Dictionary<ulong, float>();
    
    // Track last handle command time per player (for cooldown)
    public static Dictionary<ulong, float> LastHandleSpawnTime = new Dictionary<ulong, float>();

    // Track last clear-command time per player (anti-grief). Shared across all
    // /clear* commands so alternating them can't bypass the cooldown.
    public static Dictionary<ulong, float> LastClearCommandTime = new Dictionary<ulong, float>();
    
    // Track handle pucks per player (steamId -> list of pucks)
    public static Dictionary<ulong, List<Puck>> HandlePucks = new Dictionary<ulong, List<Puck>>();

    // Handle pucks wearing a prop - a cone, a puck shooter, or a mini net - mapped
    // to which one. The puck is only ever the anchor; the prop is a child mesh on
    // it, so destroying the puck cleans everything up. Dead entries are reaped by
    // PropNetwork's broadcast pass.
    public static Dictionary<Puck, PropKind> PropPucks = new Dictionary<Puck, PropKind>();

    // Who spawned each prop, by steamId. Kept beside PropPucks rather than derived from
    // PlayerShooter/PlayerMiniNet/HandlePucks because those are keyed the other way round
    // and a reverse scan per broadcast would be O(props x players). Reaped alongside
    // PropPucks in PropNetwork.PruneDead.
    public static Dictionary<Puck, ulong> PropOwner = new Dictionary<Puck, ulong>();

    // Per-player props that aren't cones, so a second /pass or /mininet replaces the
    // first rather than littering the rink. Keyed by steamId.
    public static Dictionary<ulong, Puck> PlayerShooter = new Dictionary<ulong, Puck>();
    public static Dictionary<ulong, Puck> PlayerMiniNet = new Dictionary<ulong, Puck>();

    /// <summary>One /cones or /minefield use. The cones it put down all share the one instance.</summary>
    public sealed class ConeSet
    {
        public bool Minefield;
    }

    // Which use each cone came from, so taking away the last cone of a use one at a time
    // (holding Use on it - see PracticePropRemoval) gives that use back. Only read then. Dead
    // keys are reaped in PropNetwork.PruneDead with the other prop registries.
    public static Dictionary<Puck, ConeSet> ConeSets = new Dictionary<Puck, ConeSet>();

    /// <summary>
    /// True when <paramref name="puck"/> is the anchor of a practice prop (cone, shooter, mini
    /// net, any prop-wheel prop) or a /cones or /minefield obstacle, not a puck anyone plays.
    /// Props ride on real game pucks, so they show up in PuckManager.GetPucks: the AI has to
    /// ask this or it chases and saves furniture. Server-side registries, which is where the
    /// AI runs.
    /// </summary>
    public static bool IsPropPuck(Puck puck) =>
        puck != null && (PropPucks.ContainsKey(puck) || ConeSets.ContainsKey(puck));

    /// <summary>True while any cone put down by <paramref name="set"/>'s use is still on the ice.</summary>
    public static bool AnyConeLeftIn(ConeSet set)
    {
        foreach (var kvp in ConeSets)
        {
            if (kvp.Key != null && ReferenceEquals(kvp.Value, set)) return true;
        }
        return false;
    }

    /// <summary>
    /// Despawn a prop puck and forget it. Safe to call with null.
    ///
    /// Despawned on the spot, the way the game's PuckManager despawns a puck, rather than
    /// destroyed. A destroyed puck stays in the game's puck registry until the end of the
    /// frame, so a command that takes an old prop away and puts a new one down in the same
    /// frame would still count the old one against the puck limit. The caller still has to
    /// take the puck out of HandlePucks, because a despawned puck passes "!= null" until the
    /// end of the frame too.
    /// </summary>
    public static void DestroyProp(Puck puck)
    {
        if (puck == null) return;
        // While its network id still names it: ids are recycled after a despawn.
        MaxPractice.PropPose.Forget(puck);
        PropPucks.Remove(puck);
        PropOwner.Remove(puck);
        ConeSets.Remove(puck);

        try
        {
            NetworkObject netObj = puck.NetworkObject;
            NetworkManager nm = NetworkManager.Singleton;
            if (netObj != null && netObj.IsSpawned && nm != null && nm.IsServer)
            {
                netObj.Despawn();
                return;
            }
        }
        catch { }

        try
        {
            if (puck.gameObject != null) UnityEngine.Object.Destroy(puck.gameObject);
        }
        catch { }
    }
    
    // Track handle command uses per player (steamId -> use count)
    public static Dictionary<ulong, int> HandleUseCount = new Dictionary<ulong, int>();

    // /minefield's own counter. It used to share HandleUseCount under the key steamId + 1,
    // which is only safe if these keys are sparse - and they are not. GetSteamIdFromPlayer
    // PREFERS NetworkObject.OwnerClientId, so on a dedicated server every client has a small
    // sequential id and player N's minefield key was exactly player N+1's cones key: one
    // player's minefield locked the next player out of /cones, and clearing either handed
    // the other a free use. A separate dictionary cannot alias.
    public static Dictionary<ulong, int> MinefieldUseCount = new Dictionary<ulong, int>();
    
    // Track yoyo mode per player (steamId -> enabled)
    public static HashSet<ulong> YoyoPlayers = new HashSet<ulong>();
    
    // Track active pass mode per player (steamId -> enabled) - keeps spawning passes until /unpass
    public static HashSet<ulong> ActivePassPlayers = new HashSet<ulong>();
    
    // Track traffic dummies (legacy - use SkaterAI.AISkaters instead)
    public static List<Player> TrafficDummies = new List<Player>();
    
    // Track traffic objects (simple capsules for traffic)
    public static List<GameObject> TrafficObjects = new List<GameObject>();
    
    // Track which player owns which traffic/passers (steamId -> list of AI players)
    public static Dictionary<ulong, List<Player>> PlayerOwnedTraffic = new Dictionary<ulong, List<Player>>();
    
    // NullRef suppression for fake players using ILogHandler
    private static bool _nullRefHandlerRegistered = false;
    private static NullRefSuppressingLogHandler _logHandler;
    private static ILogHandler _previousLogHandler;
    
    /// <summary>
    /// Suppress NullReferenceException spam from game components on fake players.
    /// Call with frames > 0 to suppress for that many frames.
    /// </summary>
    public static void SuppressNullRefsFor(int frames)
    {
        if (_logHandler != null)
            _logHandler.SuppressFrameCount = frames;
    }
    
    private static void RegisterNullRefSuppression()
    {
        if (_nullRefHandlerRegistered) return;
        
        try
        {
            _previousLogHandler = Debug.unityLogger.logHandler;
            _logHandler = new NullRefSuppressingLogHandler(_previousLogHandler);
            Debug.unityLogger.logHandler = _logHandler;
            _nullRefHandlerRegistered = true;
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Put the game's own log handler back.
    ///
    /// The filter is broad - it drops any NullReferenceException whose stack mentions
    /// PlayerBody, Movement, Stick., PlayerInput, NetworkVariable and more - so leaving it
    /// installed after a disable swallows the GAME's exceptions too, which is exactly the
    /// evidence someone is looking for when they disable the mod to test whether it is at
    /// fault. BasePlugin.UnloadAssembly() does not really unload us, so nothing else undoes
    /// this. Only unhook if we are still the installed handler: another mod may have chained
    /// itself on top since, and stomping its handler would be the same bug in reverse.
    /// </summary>
    private static void UnregisterNullRefSuppression()
    {
        if (!_nullRefHandlerRegistered) return;

        try
        {
            if (ReferenceEquals(Debug.unityLogger.logHandler, _logHandler) && _previousLogHandler != null)
                Debug.unityLogger.logHandler = _previousLogHandler;
        }
        catch (Exception) { }

        _logHandler = null;
        _previousLogHandler = null;
        _nullRefHandlerRegistered = false;
    }
    
    /// <summary>
    /// Custom ILogHandler that filters out NullReferenceExceptions from fake player components
    /// </summary>
    private class NullRefSuppressingLogHandler : ILogHandler
    {
        private readonly ILogHandler _defaultHandler;
        public int SuppressFrameCount = 0;
        
        public NullRefSuppressingLogHandler(ILogHandler defaultHandler)
        {
            _defaultHandler = defaultHandler;
        }
        
        public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
        {
            _defaultHandler.LogFormat(logType, context, format, args);
        }
        
        public void LogException(Exception exception, UnityEngine.Object context)
        {
            // Always suppress NullReferenceExceptions from known sources
            if (exception is NullReferenceException)
            {
                // Decrement frame counter
                if (SuppressFrameCount > 0)
                    SuppressFrameCount--;
                
                // During suppression window, suppress all NullRefs
                if (SuppressFrameCount > 0)
                    return;

                // Nothing of ours on the ice means nothing of ours can be throwing, so let it
                // through without looking. Two reasons this matters, and the second is the
                // bigger one:
                //
                //  - exception.StackTrace FORMATS the whole trace into a fresh string every
                //    time it is read, and the filter below then runs thirteen substring
                //    searches over it. That was happening for every NullReferenceException
                //    anywhere in the process, ours or not, for the entire session.
                //  - The filter is deliberately broad (PlayerBody, Movement, Stick.,
                //    NetworkVariable...), so while it is armed it swallows the GAME's
                //    NullReferenceExceptions too. Someone debugging a crash with no AI
                //    players on the ice was losing evidence to a mod that had nothing to
                //    suppress - the same failure UnregisterNullRefSuppression exists to
                //    avoid after a disable.
                //
                // Deliberately AFTER the countdown above: SuppressNullRefsFor is called just
                // before a fake player spawns, when FakePlayers is still empty, and that
                // window has to keep working.
                if (FakePlayers.Count == 0)
                {
                    _defaultHandler.LogException(exception, context);
                    return;
                }

                string stackTrace = exception.StackTrace ?? "";

                // Always suppress NullRefs from known problematic sources on fake players
                if (stackTrace.Contains("StickPositioner") || stackTrace.Contains("PlayerInput") ||
                    stackTrace.Contains("PlayerBodyV2") || stackTrace.Contains("PlayerBody") || stackTrace.Contains("Movement") ||
                    stackTrace.Contains("Stick.") || stackTrace.Contains("CompetitivePuckTweaks") ||
                    stackTrace.Contains("CompetitiveAdjustments") || stackTrace.Contains("COMPADJUST") ||
                    stackTrace.Contains("SkaterAI") || stackTrace.Contains("MaxPractice") ||
                    stackTrace.Contains("GoalieAI") || stackTrace.Contains("NetworkVariable") ||
                    stackTrace.Contains("ServerValue"))
                    return;
            }
            
            // Pass through all other exceptions
            _defaultHandler.LogException(exception, context);
        }
    }

    public MaxPracticePlugin()
    {
        Instance = this;
        harmony = new Harmony("GAFURIX.MaxPracticePlugin");
        ConfigManager.Log("MaxPracticePlugin constructed");
    }

    /// <summary>
    /// What harmony.PatchAll() does, one patch class at a time.
    ///
    /// PatchAll stops at the first class whose target cannot be resolved, which leaves
    /// every class after it unpatched: one renamed game method and most of the mod
    /// silently stops working. The game is a moving target - the port to the event-bus
    /// build renamed or privatised dozens of them - so a class that fails is logged by
    /// name and the rest still go on.
    /// </summary>
    private void ApplyAttributePatches()
    {
        int failed = 0;
        foreach (Type type in AccessTools.GetTypesFromAssembly(typeof(MaxPracticePlugin).Assembly))
        {
            try
            {
                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception e)
            {
                failed++;
                Exception cause = e.InnerException ?? e;
                Debug.LogError($"[MaxPractice] Patch class {type.FullName} was not applied: {cause.Message}");
            }
        }

        if (failed > 0)
            Debug.LogError($"[MaxPractice] {failed} patch class(es) failed - the features they back are " +
                           "inactive. This usually means the game updated; check for a newer MaxPractice build.");
    }

    public bool OnEnable()
    {
        try
        {
            // Initialize config system first
            ConfigManager.Initialize();
            
            ApplyAttributePatches();

            // Puck touch history (who last touched which puck) is rebuilt from the game's
            // PuckTouched event now that Puck.GetPlayerCollisions() is gone.
            try { Game.BindEvents(); }
            catch (Exception e) { Debug.LogError("[MaxPractice] Could not bind game events: " + e.Message); }
            
            // Register NullRef suppression handler EARLY - before any fake players spawn
            RegisterNullRefSuppression();

            var go = new GameObject("MaxPracticeManager");
            go.AddComponent<PracticeManager>();
            go.AddComponent<WarmupGoalDetector>();
            go.AddComponent<YoyoManager>();
            
            // Add UI only on client (not dedicated server)
            if (!Application.isBatchMode &&
                UnityEngine.SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                // The menu is our own F3 panel now, not a ModMenuHub entry. Purge any
                // registration an older build left in the shared hub file - the
                // callback it points at no longer exists, so it would sit in every
                // other Ponce mod's hub as a button that does nothing.
                try { PonceMods.Shared.ModMenuHub.UnregisterMod("MaxPractice"); }
                catch { }

                go.AddComponent<MaxPracticeUI>();

                // Only meaningful where that panel exists: a UIView registered with the
                // game's UIManager that reports the panel as an open, input-capturing
                // view - which is what frees the cursor, stops skating input, keeps chat
                // closed and claims Esc for as long as the panel is up.
                try { go.AddComponent<MaxPractice.MenuInputBlock>(); }
                catch (Exception e) { Debug.LogError("[MaxPractice] Menu view registration failed: " + e); }
            }
            
            UnityEngine.Object.DontDestroyOnLoad(go);
            ConfigManager.Log("Added PracticeManager, WarmupGoalDetector, and YoyoManager components");

            // Patch stamina depletion. PlayerBody resolves on b323+; the legacy
            // PlayerBodyV2 fallback was kept around for B202 and is dead code now.
            var playerBodyType = AccessTools.TypeByName("PlayerBody");
            var staminaMethod = playerBodyType != null ? AccessTools.DeclaredMethod(playerBodyType, "FixedUpdate") : null;
            if (staminaMethod != null)
            {
                harmony.Patch(staminaMethod, postfix: new HarmonyMethod(typeof(PracticeStaminaPatch), "Postfix"));
                ConfigManager.Log("Patched PlayerBody.FixedUpdate (infinite stamina)");
            }

            // Patch the warmup countdown tick so PauseWarmupTimer can freeze it.
            // B310 names this method Server_Tick (B202 called it Server_OnGameStateTick);
            // try the current name first and fall back so the patch survives a future rename.
            try
            {
                var gmType = AccessTools.TypeByName("GameManager");
                var tickMethod = gmType != null
                    ? (AccessTools.DeclaredMethod(gmType, "Server_Tick")
                       ?? AccessTools.DeclaredMethod(gmType, "Server_OnGameStateTick"))
                    : null;
                if (tickMethod != null)
                {
                    harmony.Patch(tickMethod, prefix: new HarmonyMethod(typeof(WarmupTimerPausePatch), "Prefix"));
                    ConfigManager.Log($"Patched GameManager.{tickMethod.Name} (warmup pause)");
                }
                else
                {
                    Debug.LogWarning("[MaxPractice] Could not find GameManager tick method - PauseWarmupTimer will not work");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[MaxPractice] Failed to patch GameManager tick method: " + ex.Message);
            }

            ConfigManager.Log("Enabled and patched");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError("[MaxPractice] Failed to enable: " + e);
            return false;
        }
    }

    public bool OnDisable()
    {
        // finally, not a trailing statement: the log filter is broad enough to swallow the
        // game's own NullReferenceExceptions, and everything below can throw - CleanupDummies
        // reaches NetworkObject.Despawn, which throws NotServerException once the
        // NetworkManager has gone. A throw used to leave the filter installed for the rest of
        // the process with no second chance, because a later re-enable sees
        // _nullRefHandlerRegistered still true and early-returns.
        try
        {
            return DisableInternal();
        }
        finally
        {
            UnregisterNullRefSuppression();
        }
    }

    private bool DisableInternal()
    {
        try
        {
            try { Game.UnbindEvents(); }
            catch { }

            var manager = GameObject.Find("MaxPracticeManager");
            if (manager != null) UnityEngine.Object.Destroy(manager);

            // Drop the named-message handler and put every coned puck back to
            // looking like a puck before we unpatch.
            // Tear down the practice sheets before unpatching: they own Harmony patches
            // of their own and DontDestroyOnLoad geometry that would otherwise outlive
            // the mod and follow the player onto the next server.
            try { MaxPractice.RinkSheets.Shutdown(); }
            catch { }

            try { MaxPractice.ClientVersionCheck.Shutdown(); }
            catch { }

            // Put back any minimap dots we were holding hidden. The prefix that would
            // normally restore them is about to be unpatched, and the dots themselves
            // outlive the mod - so skipping this leaves players invisible on the minimap
            // until their body next respawns.
            try { MaxPractice.MinimapSheetView.Reset(); }
            catch { }

            // Off the prop wheel before the patches that route its picks are removed - a
            // practice slice left behind would send a game prop request for a type the
            // server has no prefab for.
            try
            {
                MaxPractice.PropWheel.Dispose();
                MaxPractice.PropWheelNetwork.Shutdown();
                MaxPractice.PropRemovalNetwork.Shutdown();
                // Before the input patches go: a carry left running would keep Track and
                // the blade angle keys turned over to a prop nobody can put down.
                MaxPractice.PropCarry.Dispose();
                MaxPractice.PropCarryNetwork.Shutdown();
            }
            catch { }

            try
            {
                MaxPractice.PropNetwork.Shutdown();
                // Labels are unparented, so destroying the props does not take them with it.
                MaxPractice.PropLabel.DestroyAll();
                MaxPractice.YoyoStringNetwork.Shutdown();
                MaxPractice.YoyoStringAsset.Dispose();
                MaxPractice.ConeAsset.Dispose();
                MaxPractice.ShooterAsset.Dispose();
                MaxPractice.MiniNetAsset.Dispose();
                MaxPractice.GamePropVisuals.Dispose();
                MaxPractice.AnchorElevationIndicators.Clear();
                MaxPractice.PropStyle.Dispose();
                PropPucks.Clear();
                PropOwner.Clear();
                ConeSets.Clear();
                PlayerShooter.Clear();
                PlayerMiniNet.Clear();
            }
            catch { }

            // Cleanup goalie AI through the manager so it clears its component refs and AutoEnabled state.
            try
            {
                MaxPractice.GoalieAIManager.SetAutoEnabled(false);
                MaxPractice.GoalieAIManager.DespawnAll();
            }
            catch { }

            // Cleanup dummy goalies.
            //
            // Guarded like every one of its neighbours, and for the reason OnDisable's own
            // comment already spells out: CleanupDummies reaches NetworkObject.Despawn,
            // which throws NotServerException once the NetworkManager has gone. Unguarded,
            // that throw unwound past harmony.UnpatchSelf() below and left every patch
            // installed - so the next enable ran PatchAll() on top of them and every hooked
            // game method got its prefix/postfix run twice.
            try { CleanupDummies(); }
            catch (Exception e) { Debug.LogWarning("[MaxPractice] CleanupDummies failed during disable: " + e.Message); }

            // These coroutines are NOT ours to outlive: PracticeCommands starts them on
            // GameManager, not on MaxPracticeManager, so destroying our own GameObject
            // above leaves them running and they keep spawning and firing pucks with the
            // mod off for the rest of their duration. The static dictionaries survive too
            // (UnloadAssembly does not really unload us), so a stale entry would make the
            // player's next /saveprac or /tipprac read as "stop" on a re-enable inside
            // that window.
            try
            {
                var gm = Game.GameManager;
                if (gm != null)
                {
                    foreach (var kv in ActiveShooterSessions) gm.StopCoroutine(kv.Value);
                    foreach (var kv in ActiveTipPracSessions) gm.StopCoroutine(kv.Value);
                }
                ActiveShooterSessions.Clear();
                ActiveTipPracSessions.Clear();

                // Stopping a routine mid-flight skips its own tail, and CleanupSessionPucks
                // in that tail is the only thing that clears the pucks it put on the ice.
                // Same destroy-and-clear PracticeManager.CleanupWarmupFeatures does, for the
                // same reason: SpawnedPucks is static and survives the "unload", so a stale
                // list would be walked by the next session's puck sweep and counted as goals
                // against before a single new shot was taken.
                // Unity's != , never ?. : a puck the goal detector already despawned is a
                // normal transient state of this list (CheckAndCleanupPucks reaps them on a
                // 0.5 s tick and counts them as goals), and ?. is a plain reference test that
                // bypasses UnityEngine.Object's overloaded == - so it would read .gameObject
                // on the destroyed puck, throw MissingReferenceException past the block catch,
                // and skip the Clear() this exists for.
                foreach (var kv in SpawnedPucks)
                {
                    foreach (var p in kv.Value)
                    {
                        if (p != null && p.gameObject != null)
                            try { UnityEngine.Object.Destroy(p.gameObject); } catch { }
                    }
                }
                SpawnedPucks.Clear();
            }
            catch { }

            harmony.UnpatchSelf();
            ConfigManager.Log("Disabled");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError("[MaxPractice] Failed to disable: " + e);
            return false;
        }
    }

    public static void CleanupDummies()
    {
        if (RedTeamDummy != null)
        {
            FakePlayers.Remove(RedTeamDummy);
            if (RedTeamDummy.NetworkObject != null && RedTeamDummy.NetworkObject.IsSpawned)
                RedTeamDummy.NetworkObject.Despawn(true);
            RedTeamDummy = null;
        }
        if (BlueTeamDummy != null)
        {
            FakePlayers.Remove(BlueTeamDummy);
            if (BlueTeamDummy.NetworkObject != null && BlueTeamDummy.NetworkObject.IsSpawned)
                BlueTeamDummy.NetworkObject.Despawn(true);
            BlueTeamDummy = null;
        }
        // Clean up traffic dummies (legacy player-based)
        foreach (var trafficPlayer in TrafficDummies)
        {
            if (trafficPlayer != null)
            {
                FakePlayers.Remove(trafficPlayer);
                if (trafficPlayer.NetworkObject != null && trafficPlayer.NetworkObject.IsSpawned)
                    trafficPlayer.NetworkObject.Despawn(true);
            }
        }
        TrafficDummies.Clear();
        
        // Clean up traffic objects (simple capsules)
        foreach (var trafficObj in TrafficObjects)
        {
            if (trafficObj != null)
                UnityEngine.Object.Destroy(trafficObj);
        }
        TrafficObjects.Clear();
        
        // Clear ownership tracking
        PlayerOwnedTraffic.Clear();
    }
    
    /// <summary>
    /// Clean up traffic/passers owned by a specific player (call on disconnect or position leave)
    /// Also respawns a puck for the player if they're still connected
    /// </summary>
    /// <summary>
    /// Remove every prop a player put on the ice - cones, minefield, their puck
    /// shooter and their mini net - and reset the per-command use counters so they
    /// get a clean slate next time they step on.
    ///
    /// Called from the same places traffic cleanup is: leaving a position, and
    /// disconnecting. Props used to outlive the player who spawned them, which on a
    /// busy practice server means the rink slowly fills with other people's cones.
    /// </summary>
    public static void CleanupPlayerProps(ulong steamId)
    {
        int removed = 0;

        try
        {
            // The shooter and the mini net are handle pucks too, tracked under the
            // same key, so this covers all four kinds in one pass.
            if (HandlePucks.TryGetValue(steamId, out var pucks) && pucks != null)
            {
                foreach (var puck in pucks)
                {
                    if (puck == null) continue;
                    PropPucks.Remove(puck);
                    try
                    {
                        if (puck.gameObject != null) UnityEngine.Object.Destroy(puck.gameObject);
                        removed++;
                    }
                    catch { }
                }
                pucks.Clear();
                HandlePucks.Remove(steamId);
            }

            PlayerShooter.Remove(steamId);
            PlayerMiniNet.Remove(steamId);

            // Use counters, so /cones and /minefield are available again.
            HandleUseCount.Remove(steamId);
            MinefieldUseCount.Remove(steamId);

            // The shooter is the pass position made visible; drop both together.
            try { MaxPractice.YoyoManager.PlayerPassSettings.Remove(steamId); }
            catch { }

            if (removed > 0)
                ConfigManager.Log($"Cleared {removed} prop(s) for player {steamId} leaving the ice");
        }
        catch (Exception e)
        {
            Debug.LogWarning("[MaxPractice] CleanupPlayerProps failed: " + e.Message);
        }
    }

    public static void CleanupPlayerTraffic(ulong steamId)
    {
        if (!PlayerOwnedTraffic.TryGetValue(steamId, out var ownedTraffic))
            return;
        
        int count = 0;
        foreach (var trafficPlayer in ownedTraffic.ToArray())
        {
            if (trafficPlayer == null) continue;
            
            try
            {
                // Remove from all tracking lists
                FakePlayers.Remove(trafficPlayer);
                TrafficDummies.Remove(trafficPlayer);
                MaxPractice.SkaterAI.AISkaters.Remove(trafficPlayer);
                MaxPractice.SkaterAI.RedAISkaters.Remove(trafficPlayer);
                MaxPractice.SkaterAI.BlueAISkaters.Remove(trafficPlayer);
                
                // Despawn
                if (trafficPlayer.NetworkObject != null && trafficPlayer.NetworkObject.IsSpawned)
                {
                    trafficPlayer.NetworkObject.Despawn(true);
                    count++;
                }
            }
            catch (Exception) { }
        }
        
        ownedTraffic.Clear();
        PlayerOwnedTraffic.Remove(steamId);
        
        if (count > 0)
        {
            ConfigManager.Dbg($"[MaxPractice] Cleaned up {count} traffic/passers for player {steamId}");
            
            // Respawn a puck for the player if they're still connected
            try
            {
                var playerManager = Game.Players;
                var puckManager = Game.Pucks;
                if (playerManager != null && puckManager != null)
                {
                    // Find the player by steamId
                    Player foundPlayer = playerManager.GetPlayerBySteamId(steamId.ToString());
                    
                    if (foundPlayer?.PlayerBody != null)
                    {
                        // Get spawn position in front of player
                        var prb = foundPlayer.PlayerBody.GetComponent<Rigidbody>();
                        Vector3 vel = prb != null ? prb.linearVelocity : Vector3.zero;
                        Vector3 pos = foundPlayer.PlayerBody.transform.position + foundPlayer.PlayerBody.transform.forward * 2f + Vector3.up * 0.1f;
                        Quaternion rot = Quaternion.identity;
                        
                        var respawnedPuck = PracticeHelpers.SpawnPuckWithCleanup(pos, rot, vel, false);
                        if (respawnedPuck != null)
                            YoyoManager.RegisterPuckForPlayer(respawnedPuck, foundPlayer);
                        ConfigManager.Dbg($"[MaxPractice] Respawned puck for player {steamId}");
                    }
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// Remove a fake-client entry from NetworkManager's internal connection state.
    /// NetworkObject.Despawn doesn't touch the NetworkClient record because there
    /// is no transport socket to close for our manufactured clients, so without
    /// this the entries linger until server restart and inflate
    /// ConnectedClientsList.Count — which the TCP server-browser preview,
    /// ConnectionApprovalManager.GetConnectionRejectionCode, and a few other game
    /// systems read directly. (Reported by oomtm450 on Puck Discord: a server
    /// would show "14/14" in the browser when only 13 humans were present, then
    /// let clients in without mod sync because the browser said the server was
    /// full.)
    ///
    /// We touch the internal collections through reflection rather than calling
    /// NetworkManager.DisconnectClient because the latter sends a
    /// ClientDisconnectedMessage to every real client (which they would try to
    /// process for a player they never knew about) and triggers
    /// OnClientDisconnectCallback (which would re-enter our traffic cleanup for
    /// the "disconnected" client).
    /// </summary>
    public static void RemoveFakeClientFromNetworkManager(ulong clientId)
    {
        if (!FakePlayerDetector.IsAnyFakeClientId(clientId)) return;

        var nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsServer) return;

        try
        {
            var connMgrField = typeof(NetworkManager).GetField("ConnectionManager",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (connMgrField == null) return;

            object connMgr = connMgrField.GetValue(nm);
            if (connMgr == null) return;

            Type connMgrType = connMgr.GetType();

            bool removedAny = false;

            // Snapshot the NetworkClient first so we can also remove it from the
            // parallel ConnectedClientsList (which holds the same instance).
            object entry = null;
            var ccField = connMgrType.GetField("ConnectedClients",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (ccField?.GetValue(connMgr) is System.Collections.IDictionary cc && cc.Contains(clientId))
            {
                entry = cc[clientId];
                cc.Remove(clientId);
                removedAny = true;
            }

            var ccListField = connMgrType.GetField("ConnectedClientsList",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (ccListField?.GetValue(connMgr) is System.Collections.IList ccList && entry != null)
            {
                ccList.Remove(entry);
            }

            // ConnectedClientIds is List<ulong> (not HashSet<ulong> — confirmed
            // against the b897 Unity.Netcode.Runtime decompile). Use the IList
            // surface for the remove so the boxed ulong matches via Equals.
            var ccIdsField = connMgrType.GetField("ConnectedClientIds",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (ccIdsField?.GetValue(connMgr) is System.Collections.IList ccIds)
            {
                int idx = -1;
                for (int i = 0; i < ccIds.Count; i++)
                {
                    if (ccIds[i] is ulong id && id == clientId) { idx = i; break; }
                }
                if (idx >= 0)
                {
                    ccIds.RemoveAt(idx);
                    removedAny = true;
                }
            }

            if (removedAny)
                ConfigManager.Dbg($"[MaxPractice] Removed fake client {clientId} from NetworkManager state");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[MaxPractice] Failed to remove fake client {clientId} from NetworkManager: {ex.Message}");
        }
    }

    /// <summary>
    /// Wipe all per-player state owned by this class. Called on disconnect.
    /// Tries both keys (steamId and clientId) because GetSteamIdFromPlayer
    /// resolves to OwnerClientId in most cases but to SteamId on the listen-server
    /// host — entries could have been written under either key over a session.
    /// </summary>
    public static void CleanupPlayerState(ulong steamId, ulong clientId)
    {
        YoyoPlayers.Remove(steamId);
        InfiniteStaminaPlayers.Remove(steamId);
        LastPuckSpawnTime.Remove(steamId);
        LastClearCommandTime.Remove(steamId);
        if (clientId != steamId)
        {
            YoyoPlayers.Remove(clientId);
            InfiniteStaminaPlayers.Remove(clientId);
            LastPuckSpawnTime.Remove(clientId);
            LastClearCommandTime.Remove(clientId);
        }
    }

    // Coroutine for shooting pucks at the goal
    /// <param name="mainRinkNet">
    /// The net to shoot at, on the arena rink. Every shot goes at the same net on whichever
    /// rink the player is on by then, so a drill follows a goalie who changes rinks instead of
    /// firing at one that may be gone.
    /// </param>
    public IEnumerator ShooterRoutine(ulong steamId, Vector3 mainRinkNet)
    {
        var cfg = ConfigManager.Config;
        ConfigManager.Dbg($"ShooterRoutine started for {steamId}, net={mainRinkNet}");
        
        int shotCount = 0;
        int goalsScored = 0;
        float endTime = Time.time + cfg.SavePracDurationSeconds;
        bool isShootingAtRedGoal = mainRinkNet.z < 0;
        
        if (!SpawnedPucks.ContainsKey(steamId))
            SpawnedPucks[steamId] = new List<Puck>();

        while (Time.time < endTime)
        {
            // Check if player is still connected and in position
            Player player = PracticeHelpers.FindPlayerBySteamId(steamId);
            if (player == null || player.PlayerBody == null)
            {
                ConfigManager.Dbg($"ShooterRoutine ended - player {steamId} disconnected");
                break;
            }
            
            // Check if player is still a goalie
            if (PracticeHelpers.GetPlayerRole(player) != PlayerRole.Goalie)
            {
                ConfigManager.Dbg($"ShooterRoutine ended - player {steamId} is no longer goalie");
                PracticeHelpers.SendMessageToPlayer(steamId, "<size=70%><color=#FF6666>Save practice stopped. You're no longer a goalie.</color></size>");
                break;
            }
            
            shotCount++;
            Vector3 targetGoalPos = mainRinkNet + RinkSheets.OriginForPlayer(player);
            
            bool isFastShot = UnityEngine.Random.value < PracticeConstants.FastShotChance;
            float distance = UnityEngine.Random.Range(8f, 28f);       // wide depth range
            float lateralOffset = UnityEngine.Random.Range(-15f, 15f); // all angles
            
            // Spawn puck on the ice first (not in air)
            Vector3 spawnPos = targetGoalPos + new Vector3(
                lateralOffset, 0.05f,
                isShootingAtRedGoal ? distance : -distance);

            // 10% grounded (zones 15-17), 90% bar-down/corners/post-in/5-hole/mid (zones 0-14)
            int targetZone = UnityEngine.Random.value < 0.10f
                ? UnityEngine.Random.Range(15, 18)
                : UnityEngine.Random.Range(0, 15);
            Vector3 targetOffset = GetTargetOffset(targetZone);
            Vector3 aimPoint = targetGoalPos + targetOffset;

            // Spawn puck stationary first - let it rest so goalie can see it
            var spawnedPuck = SetDownDrillPuck(steamId, spawnPos);
            
            // Wait for rest time before shooting
            yield return new WaitForSeconds(PracticeConstants.PuckRestTimeBeforeShot);
            
            // Now shoot the puck
            if (spawnedPuck != null && spawnedPuck.Rigidbody != null)
            {
                spawnedPuck.Rigidbody.isKinematic = false;
                Vector3 velocity = CalculateShotVelocity(spawnPos, aimPoint, isFastShot);
                spawnedPuck.Rigidbody.linearVelocity = velocity;
            }
            
            if (spawnedPuck != null)
            {
                // Register puck with player so it behaves like their last touched puck immediately
                YoyoManager.RegisterPuckForPlayer(spawnedPuck, player);
            }
            else
            {
                // Puck was destroyed during rest, skip this shot
                ForgetDrillPuck(steamId, spawnedPuck);
                continue;
            }

            float waitTime = UnityEngine.Random.Range(PracticeConstants.MinTimeBetweenShots, PracticeConstants.MaxTimeBetweenShots);
            
            // Check and cleanup pucks more frequently while waiting
            float waitedTime = 0f;
            while (waitedTime < waitTime && Time.time < endTime)
            {
                yield return new WaitForSeconds(0.5f);
                waitedTime += 0.5f;
                goalsScored += CheckAndCleanupPucks(steamId, isShootingAtRedGoal, targetGoalPos);
            }
        }
        
        int saves = shotCount - goalsScored;
        float savePercentage = shotCount > 0 ? (saves * 100f / shotCount) : 0f;
        
        CleanupSessionPucks(steamId);
        ActiveShooterSessions.Remove(steamId);
        
        SendSessionResults(steamId, shotCount, goalsScored, saves, savePercentage);
    }
    
    /// <summary>
    /// Put a drill's next puck on the ice and hold it still until it is shot. It is the
    /// drill's from this moment. Listed only once it was shot, a drill stopped in between
    /// left it behind, still held, and nobody could move it.
    /// </summary>
    private static Puck SetDownDrillPuck(ulong steamId, Vector3 position)
    {
        Puck puck = PracticeHelpers.SpawnPuckWithCleanup(position, Quaternion.identity, Vector3.zero, false);
        if (puck == null) return null;

        if (puck.Rigidbody != null)
        {
            puck.Rigidbody.linearVelocity = Vector3.zero;
            puck.Rigidbody.isKinematic = true;
        }

        // Missing if they had both drills going and stopped the other one.
        if (!SpawnedPucks.TryGetValue(steamId, out List<Puck> pucks)) SpawnedPucks[steamId] = pucks = new List<Puck>();
        pucks.Add(puck);
        return puck;
    }

    /// <summary>A puck that was gone before it was shot. Left in the list it would count as a goal.</summary>
    private static void ForgetDrillPuck(ulong steamId, Puck puck)
    {
        if (!ReferenceEquals(puck, null) && SpawnedPucks.TryGetValue(steamId, out List<Puck> pucks)) pucks.Remove(puck);
    }

    private static Player FindPlayerBySteamId(ulong steamId)
    {
        return PracticeHelpers.FindPlayerBySteamId(steamId);
    }
    
    private void SendMessageToPlayer(ulong steamId, string message)
    {
        PracticeHelpers.SendMessageToPlayer(steamId, message);
    }

    private Vector3 GetTargetOffset(int targetZone)
    {
        switch (targetZone)
        {
            // ── BAR DOWN (crossbar / just below) ──────────────────────────
            case 0:  return new Vector3(UnityEngine.Random.Range(-0.88f, -0.65f), UnityEngine.Random.Range(1.10f, 1.22f), 0f); // bar down glove
            case 1:  return new Vector3(UnityEngine.Random.Range( 0.65f,  0.88f), UnityEngine.Random.Range(1.10f, 1.22f), 0f); // bar down blocker
            case 2:  return new Vector3(UnityEngine.Random.Range(-0.20f,  0.20f), UnityEngine.Random.Range(1.05f, 1.20f), 0f); // bar down center
            case 3:  return new Vector3(UnityEngine.Random.Range(-0.95f, -0.72f), UnityEngine.Random.Range(1.08f, 1.22f), 0f); // bar down glove post
            case 4:  return new Vector3(UnityEngine.Random.Range( 0.72f,  0.95f), UnityEngine.Random.Range(1.08f, 1.22f), 0f); // bar down blocker post
            // ── TOP CORNERS ───────────────────────────────────────────────
            case 5:  return new Vector3(UnityEngine.Random.Range(-1.05f, -0.80f), UnityEngine.Random.Range(0.88f, 1.10f), 0f); // top glove corner
            case 6:  return new Vector3(UnityEngine.Random.Range( 0.80f,  1.05f), UnityEngine.Random.Range(0.88f, 1.10f), 0f); // top blocker corner
            case 7:  return new Vector3(UnityEngine.Random.Range(-0.88f, -0.65f), UnityEngine.Random.Range(0.80f, 1.05f), 0f); // high glove
            // ── POST-IN MID HEIGHT ────────────────────────────────────────
            case 8:  return new Vector3(UnityEngine.Random.Range(-1.08f, -0.75f), UnityEngine.Random.Range(0.48f, 0.85f), 0f); // post-in glove
            case 9:  return new Vector3(UnityEngine.Random.Range( 0.75f,  1.08f), UnityEngine.Random.Range(0.48f, 0.85f), 0f); // post-in blocker
            // ── 5-HOLE ────────────────────────────────────────────────────
            case 10: return new Vector3(UnityEngine.Random.Range(-0.28f,  0.28f), UnityEngine.Random.Range(0.10f, 0.42f), 0f); // 5-hole
            case 11: return new Vector3(UnityEngine.Random.Range(-0.16f,  0.16f), UnityEngine.Random.Range(0.12f, 0.35f), 0f); // 5-hole tight
            // ── MID NET ───────────────────────────────────────────────────
            case 12: return new Vector3(UnityEngine.Random.Range(-0.72f, -0.40f), UnityEngine.Random.Range(0.52f, 0.90f), 0f); // mid glove
            case 13: return new Vector3(UnityEngine.Random.Range( 0.40f,  0.72f), UnityEngine.Random.Range(0.52f, 0.90f), 0f); // mid blocker
            case 14: return new Vector3(UnityEngine.Random.Range(-0.25f,  0.25f), UnityEngine.Random.Range(0.50f, 0.82f), 0f); // mid center
            // ── LOW / GROUNDED (rare — zones 15-17 only ~10% of shots) ──
            case 15: return new Vector3(UnityEngine.Random.Range(-1.00f, -0.65f), UnityEngine.Random.Range(0.05f, 0.20f), 0f); // low glove
            case 16: return new Vector3(UnityEngine.Random.Range( 0.65f,  1.00f), UnityEngine.Random.Range(0.05f, 0.20f), 0f); // low blocker
            case 17: return new Vector3(UnityEngine.Random.Range(-0.28f,  0.28f), UnityEngine.Random.Range(0.05f, 0.15f), 0f); // low center
            default: return new Vector3(UnityEngine.Random.Range(-0.20f,  0.20f), UnityEngine.Random.Range(1.05f, 1.20f), 0f); // fallback bar down
        }
    }

    private static Vector3 CalculateShotVelocity(Vector3 spawnPos, Vector3 aimPoint, bool isFastShot)
    {
        float speedMph = isFastShot
            ? UnityEngine.Random.Range(PracticeConstants.FastShotMinSpeedMph, PracticeConstants.FastShotMaxSpeedMph)
            : UnityEngine.Random.Range(PracticeConstants.SlowShotMinSpeedMph, PracticeConstants.SlowShotMaxSpeedMph);
        float horizontalSpeed = PracticeHelpers.MphToMps(speedMph);

        Vector3 horizontal = aimPoint - spawnPos;
        horizontal.y = 0f;
        float horizontalDist = horizontal.magnitude;
        if (horizontalDist < 0.01f) horizontalDist = 0.01f;

        // Physics-based vertical: solve for vy so puck reaches aimPoint.y at time T
        // T = horizontalDist / horizontalSpeed
        // vy = (dy + 0.5 * g * T^2) / T
        float T = horizontalDist / horizontalSpeed;
        float dy = aimPoint.y - spawnPos.y;
        float g = Mathf.Abs(Physics.gravity.y);  // ~9.81
        float vy = (dy + 0.5f * g * T * T) / T;

        // Clamp vy — very low targets (5-hole) should stay flat
        // Low over the ice the puck is on: a practice rink's is not at zero.
        if (dy < 0.25f)
            vy = Mathf.Clamp(vy, 0f, 4f);

        return horizontal.normalized * horizontalSpeed + Vector3.up * vy;
    }

    private int CheckAndCleanupPucks(ulong steamId, bool isShootingAtRedGoal, Vector3 targetGoalPos)
    {
        int goals = 0;
        if (!SpawnedPucks.ContainsKey(steamId)) return goals;

        var puckList = SpawnedPucks[steamId];
        for (int i = puckList.Count - 1; i >= 0; i--)
        {
            var p = puckList[i];
            if (p == null || p.gameObject == null)
            {
                goals++;
                puckList.RemoveAt(i);
                continue;
            }
            
            try
            {
                Vector3 puckPos = p.transform.position;
                bool puckPastGoalLine = isShootingAtRedGoal 
                    ? (puckPos.z < targetGoalPos.z - 2f)
                    : (puckPos.z > targetGoalPos.z + 2f);
                
                if (puckPastGoalLine)
                {
                    goals++;
                    UnityEngine.Object.Destroy(p.gameObject);
                    puckList.RemoveAt(i);
                    continue;
                }
                
                // Delete settled pucks (very low velocity)
                if (p.Rigidbody != null && p.Rigidbody.linearVelocity.magnitude < PracticeConstants.SettledPuckVelocity)
                {
                    UnityEngine.Object.Destroy(p.gameObject);
                    puckList.RemoveAt(i);
                    continue;
                }
            }
            catch { puckList.RemoveAt(i); }
        }
        
        while (puckList.Count > 6)
        {
            if (puckList[0] != null)
                UnityEngine.Object.Destroy(puckList[0].gameObject);
            puckList.RemoveAt(0);
        }
        
        return goals;
    }

    // Tip practice - pucks fly through the crease area for the player to redirect.
    // mainRinkNet: see ShooterRoutine.
    public IEnumerator TipPracRoutine(ulong steamId, Vector3 mainRinkNet)
    {
        ConfigManager.Dbg($"TipPracRoutine started for {steamId}, net={mainRinkNet}");
        
        int shotCount = 0;
        int tipsScored = 0;
        float endTime = Time.time + ConfigManager.Config.SavePracDurationSeconds;
        bool isRedGoal = mainRinkNet.z < 0;
        // Measured off the live arena so a resized rink (CompetitiveAdjustments) and the
        // practice sheets both land inside their own boards.
        float rinkXMin, rinkXMax, rinkZMin, rinkZMax;
        MaxPractice.RinkSheets.IceBoundsAt(mainRinkNet, out rinkXMin, out rinkXMax, out rinkZMin, out rinkZMax);
        
        if (!SpawnedPucks.ContainsKey(steamId))
            SpawnedPucks[steamId] = new List<Puck>();

        while (Time.time < endTime)
        {
            Player player = PracticeHelpers.FindPlayerBySteamId(steamId);
            if (player == null || player.PlayerBody == null)
                break;

            shotCount++;

            // Every number below is worked out as if on the arena rink, where the ice is at
            // zero, and moved to the player's own rink when the puck goes down.
            Vector3 rink = RinkSheets.OriginForPlayer(player);

            // Use the tipper's current position as the pass-through focus.
            // All spawns are from positions visible to the tipper (in front of the net, never behind it).
            Vector3 tipperPos = player.PlayerBody.transform.position - rink;

            // 10% grounded, 90% mid-to-high for tip practice
            float tipH = UnityEngine.Random.value < 0.10f
                ? UnityEngine.Random.Range(0.05f, 0.22f)    // rare low ball
                : UnityEngine.Random.Range(0.40f, 1.55f);   // mostly shoulder/waist/high

            // tip target = a point near the tipper at the chosen height
            Vector3 passTarget = new Vector3(
                tipperPos.x + UnityEngine.Random.Range(-0.8f, 0.8f),
                tipH,
                tipperPos.z + (isRedGoal ? UnityEngine.Random.Range(-0.8f, 0.8f) : UnityEngine.Random.Range(-0.8f, 0.8f)));

            // --- Shooter position: always in front of the tipper (tipper can see the puck) ---
            // isRedGoal: goal is at negative Z, so "in front" = positive Z of the tipper (farther from goal)
            int shotType = UnityEngine.Random.Range(0, 6);
            Vector3 spawnPos;
            float inFront = isRedGoal ? 1f : -1f; // direction away from goal

            switch (shotType)
            {
                case 0: // Slot / point shot — directly behind tipper, center
                {
                    float back = UnityEngine.Random.Range(12f, 22f);
                    spawnPos = new Vector3(
                        UnityEngine.Random.Range(-4f, 4f), 0.05f,
                        tipperPos.z + inFront * back);
                    break;
                }
                case 1: // Left half-boards — comes from left side across the slot
                {
                    float side = UnityEngine.Random.Range(8f, 16f);
                    float back = UnityEngine.Random.Range(4f, 14f);
                    spawnPos = new Vector3(-side, 0.05f, tipperPos.z + inFront * back);
                    // aim slightly past the tipper toward the near post
                    passTarget.x = UnityEngine.Random.Range(-0.9f, 0.2f);
                    break;
                }
                case 2: // Right half-boards
                {
                    float side = UnityEngine.Random.Range(8f, 16f);
                    float back = UnityEngine.Random.Range(4f, 14f);
                    spawnPos = new Vector3(side, 0.05f, tipperPos.z + inFront * back);
                    passTarget.x = UnityEngine.Random.Range(-0.2f, 0.9f);
                    break;
                }
                case 3: // Left point — from the blue line area, far left
                {
                    float back = UnityEngine.Random.Range(16f, 26f);
                    spawnPos = new Vector3(
                        -UnityEngine.Random.Range(4f, 10f), 0.05f,
                        tipperPos.z + inFront * back);
                    tipH = Mathf.Max(tipH, UnityEngine.Random.Range(0.6f, 1.5f)); // point shots usually high
                    passTarget.y = tipH;
                    break;
                }
                case 4: // Right point
                {
                    float back = UnityEngine.Random.Range(16f, 26f);
                    spawnPos = new Vector3(
                        UnityEngine.Random.Range(4f, 10f), 0.05f,
                        tipperPos.z + inFront * back);
                    tipH = Mathf.Max(tipH, UnityEngine.Random.Range(0.6f, 1.5f));
                    passTarget.y = tipH;
                    break;
                }
                default: // Tight angle — just off the side boards, close in
                {
                    float side = UnityEngine.Random.value > 0.5f ? 1f : -1f;
                    spawnPos = new Vector3(
                        side * UnityEngine.Random.Range(12f, 20f), 0.05f,
                        tipperPos.z + inFront * UnityEngine.Random.Range(2f, 8f));
                    passTarget.x = UnityEngine.Random.Range(-side * 1.0f, side * 0.2f);
                    break;
                }
            }

            // Keep tip-practice spawns inside rink bounds.
            spawnPos.x = Mathf.Clamp(spawnPos.x, rinkXMin, rinkXMax);
            spawnPos.z = Mathf.Clamp(spawnPos.z, rinkZMin, rinkZMax);

            // Spawn puck stationary first so tipper can see it coming
            var spawnedPuck = SetDownDrillPuck(steamId, spawnPos + rink);
            
            yield return new WaitForSeconds(PracticeConstants.TipPuckRestTime);
            
            // Shoot the puck through the tipper's position using physics-accurate arc
            if (spawnedPuck != null && spawnedPuck.Rigidbody != null)
            {
                spawnedPuck.Rigidbody.isKinematic = false;

                float speedMph = UnityEngine.Random.Range(PracticeConstants.TipShotMinSpeedMph, PracticeConstants.TipShotMaxSpeedMph);
                float horizontalSpeed = PracticeHelpers.MphToMps(speedMph);

                Vector3 horizontal = passTarget - spawnPos;
                horizontal.y = 0f;
                float hDist = Mathf.Max(horizontal.magnitude, 0.01f);
                float T = hDist / horizontalSpeed;
                float dyTarget = passTarget.y - spawnPos.y;
                float g = Mathf.Abs(Physics.gravity.y);
                float vy = (dyTarget + 0.5f * g * T * T) / T;
                if (passTarget.y < 0.25f) vy = Mathf.Clamp(vy, 0f, 3.5f); // keep grounders flat

                Vector3 velocity = horizontal.normalized * horizontalSpeed + Vector3.up * vy;
                spawnedPuck.Rigidbody.linearVelocity = velocity;
            }
            
            if (spawnedPuck != null)
            {
                YoyoManager.RegisterPuckForPlayer(spawnedPuck, player);
            }
            else
            {
                ForgetDrillPuck(steamId, spawnedPuck);
                continue;
            }

            float waitTime = UnityEngine.Random.Range(PracticeConstants.TipMinTimeBetweenShots, PracticeConstants.TipMaxTimeBetweenShots);
            
            float waitedTime = 0f;
            while (waitedTime < waitTime && Time.time < endTime)
            {
                yield return new WaitForSeconds(0.5f);
                waitedTime += 0.5f;
                tipsScored += CheckAndCleanupPucks(steamId, isRedGoal, mainRinkNet + rink);
            }
        }
        
        int misses = shotCount - tipsScored;
        float tipPercentage = shotCount > 0 ? (tipsScored * 100f / shotCount) : 0f;
        
        CleanupSessionPucks(steamId);
        ActiveTipPracSessions.Remove(steamId);
        
        PracticeHelpers.SendMessageToPlayer(steamId,
            $"<size=70%><color=#FFFFFF>Tip practice ended! Shots: {shotCount}, Tips: {tipsScored}, Misses: {misses}, Tip%: {tipPercentage:F1}%</color></size>");
    }

    private void CleanupSessionPucks(ulong steamId)
    {
        if (SpawnedPucks.ContainsKey(steamId))
        {
            foreach (var p in SpawnedPucks[steamId])
            {
                if (p != null && p.gameObject != null)
                    try { UnityEngine.Object.Destroy(p.gameObject); } catch { }
            }
            SpawnedPucks.Remove(steamId);
        }
    }

    private void SendSessionResults(ulong steamId, int shotCount, int goalsScored, int saves, float savePercentage)
    {
        PracticeHelpers.SendMessageToPlayer(steamId,
            $"<size=70%><color=#FFFFFF>Save practice ended! Shots: {shotCount}, Goals: {goalsScored}, Saves: {saves}, Save%: {savePercentage:F1}%</color></size>");
    }
}