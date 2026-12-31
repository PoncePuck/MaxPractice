// PracticePatches.cs - Harmony patches for practice features

using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using MaxPractice;

/// <summary>
/// Detects if a CompTweaks-style mod is loaded.
/// This includes the original CompetitivePuckTweaks mod and the newer CompetitiveAdjustments package.
/// </summary>
public static class CompTweaksDetector
{
    private static bool? _isCompTweaksLoaded = null;
    
    /// <summary>
    /// Check if a CompTweaks-style mod is loaded. Result is cached after first check.
    /// </summary>
    public static bool IsCompTweaksLoaded
    {
        get
        {
            if (_isCompTweaksLoaded.HasValue)
                return _isCompTweaksLoaded.Value;
            
            _isCompTweaksLoaded = DetectCompTweaks();
            return _isCompTweaksLoaded.Value;
        }
    }
    
    private static bool DetectCompTweaks()
    {
        try
        {
            // Check for known assemblies from the old and new comp tweak packs.
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name;
                if (name.Contains("CompetitivePuckTweaks") ||
                    name.Contains("CompetitiveAdjustments") ||
                    name.Contains("CPT") ||
                    name.Contains("COMPADJUST"))
                    return true;
            }
            
            // Also check for types from the old standalone mod and the new combined mod.
            var knownTypeNames = new[]
            {
                "CompetitivePuckTweaks.src.PluginCore, CompetitivePuckTweaks",
                "CompetitivePuckTweaks.src.PluginCore, CompetitiveAdjustments",
                "CompetitiveAdjustmentsGameMod, CompetitiveAdjustments",
                "CompetitiveCompanion.PluginCore, CompetitiveAdjustments"
            };

            foreach (var typeName in knownTypeNames)
            {
                if (Type.GetType(typeName) != null)
                    return true;
            }
        }
        catch { }
        
        return false;
    }
    
    /// <summary>
    /// Force re-check for CompTweaks (useful if mods load after our check)
    /// </summary>
    public static void Reset()
    {
        _isCompTweaksLoaded = null;
    }
}

/// <summary>
/// PUBLIC API: Helper to detect if a player is a fake AI player from MaxPractice.
/// Other mods (like CurvedStick) can use this to skip their patches for our fake players.
/// </summary>
public static class FakePlayerDetector
{
    // Fake player client IDs used by MaxPractice for AI GOALIES only
    public const ulong FAKE_RED_CLIENT_ID = 1111112;
    public const ulong FAKE_BLUE_CLIENT_ID = 1111111;
    
    // Client ID range for traffic dummies. SkaterAI builds IDs as
    //   3333333 + uniqueTrafficNum + (isRedTeam ? 0 : 1000)
    // — so the blue-team offset alone pushes IDs to 3334333+. End needs to
    // sit well above 3334333 + max-spawns-per-session. Original 3333500 cap
    // dropped every blue traffic entry on the floor; widened to a 100k slot
    // so we can't outgrow it in any realistic session.
    public const ulong TRAFFIC_CLIENT_ID_START = 3333333;
    public const ulong TRAFFIC_CLIENT_ID_END   = 3433333;

    // Client ID range for passer AIs. Same +1000 blue-team offset pattern
    // as traffic; same fix.
    public const ulong PASSER_CLIENT_ID_START  = 4444444;
    public const ulong PASSER_CLIENT_ID_END    = 4544444;
    
    /// <summary>
    /// PUBLIC API: Check if a player is ANY type of MaxPractice fake player.
    /// Use this to skip patches/modifications for AI players.
    /// Returns true for: AI goalies (DummyRed/DummyBlue), Traffic dummies, Passer AIs
    /// </summary>
    public static bool IsMaxPracticeFakePlayer(Player player)
    {
        return IsAnyFakePlayer(player);
    }
    
    /// <summary>
    /// PUBLIC API: Check if a player body belongs to a MaxPractice fake player.
    /// Kept on `object` because other mods bind against this signature; our own
    /// patches use the typed overloads below.
    /// </summary>
    public static bool IsMaxPracticeFakePlayerBody(object body)
    {
        if (body == null) return false;
        if (body is PlayerBody typed) return IsAnyFakePlayerBody(typed);

        // Unknown body type from a caller we don't control. Resolve by name, and
        // check the FIELD table as well as properties: on PlayerBody, `Player` is
        // a public field, and GetProperty never inspects fields.
        try
        {
            var t = body.GetType();
            var member = (MemberInfo)t.GetProperty("Player") ?? t.GetField("Player");
            Player player = member is PropertyInfo pi ? pi.GetValue(body) as Player
                          : member is FieldInfo fi ? fi.GetValue(body) as Player
                          : null;
            return IsAnyFakePlayer(player);
        }
        catch { return false; }
    }
    
    /// <summary>
    /// PUBLIC API: Check if a stick belongs to a MaxPractice fake player.
    /// </summary>
    public static bool IsMaxPracticeFakePlayerStick(Stick stick)
    {
        if (stick == null) return false;
        try { return IsAnyFakePlayer(stick.Player); }
        catch { return false; }
    }
    
    /// <summary>
    /// True if `clientId` falls in any range MaxPractice uses for fake players
    /// (AI goalies, traffic dummies, passer AIs). Works on stale ConnectedClientsList
    /// entries whose Player/PlayerObject have already been despawned, since it
    /// only inspects the ID.
    /// </summary>
    public static bool IsAnyFakeClientId(ulong clientId)
    {
        return clientId == FAKE_RED_CLIENT_ID
            || clientId == FAKE_BLUE_CLIENT_ID
            || (clientId >= TRAFFIC_CLIENT_ID_START && clientId < TRAFFIC_CLIENT_ID_END)
            || (clientId >= PASSER_CLIENT_ID_START && clientId < PASSER_CLIENT_ID_END);
    }

    // PlayerManager.SpawnPlayer gives a replay copy ownership of 1337 + the
    // recorded client ID, so a replayed fake player sits outside our ranges.
    private const ulong REPLAY_CLIENT_ID_OFFSET = 1337;

    /// <summary>
    /// The client ID the player was spawned for: OwnerClientId for live players
    /// (SpawnAsPlayerObject), with the replay offset removed for replay copies.
    /// </summary>
    private static ulong GetSpawnClientId(Player player)
    {
        ulong clientId = player.OwnerClientId;
        try
        {
            if (player.IsReplay && clientId >= REPLAY_CLIENT_ID_OFFSET)
                clientId -= REPLAY_CLIENT_ID_OFFSET;
        }
        catch { }
        return clientId;
    }

    /// <summary>
    /// True for MaxPractice AI goalies only (not traffic or passers).
    /// Matched on client ID alone: this used to also match any username containing
    /// "Dummy", so a real player named e.g. "Dummyblue" got AI-goalie treatment,
    /// including FakePlayerStickCollisionPatch handing his stick another player's
    /// live blade collider mesh.
    /// </summary>
    public static bool IsFakePlayer(Player player)
    {
        if (player == null) return false;
        try
        {
            ulong clientId = GetSpawnClientId(player);
            return clientId == FAKE_RED_CLIENT_ID || clientId == FAKE_BLUE_CLIENT_ID;
        }
        catch { return false; }
    }
    
    /// <summary>
    /// PlayerBody.Player is a public FIELD in Puck (verified against the shipped
    /// metadata for both b1153 and the current build — PlayerBody has no `Player`
    /// property and no get_Player). This used to read it via
    /// GetType().GetProperty("Player"), which never inspects fields, so it
    /// returned false for every body — real and fake alike — and silently
    /// disabled every CompTweaks finalizer and the AI-goalie tuning below.
    /// </summary>
    public static bool IsFakePlayerBody(PlayerBody body)
    {
        if (body == null) return false;
        try { return IsFakePlayer(body.Player); }
        catch { return false; }
    }
    
    public static bool IsFakePlayerMovement(Movement movement)
    {
        if (movement == null) return false;
        try
        {
            // Movement no longer carries a PlayerBody reference; both components sit on the
            // same GameObject (PlayerBody.Movement = GetComponent<Movement>()).
            return IsFakePlayerBody(movement.GetComponent<PlayerBody>());
        }
        catch { return false; }
    }
    
    public static bool IsFakePlayerStickPositioner(StickPositioner positioner)
    {
        if (positioner == null) return false;
        try
        {
            return IsFakePlayer(positioner.Player);
        }
        catch { return false; }
    }
    
    /// <summary>
    /// Check if a player is a traffic dummy or passer (not AI goalie)
    /// </summary>
    public static bool IsTrafficDummy(Player player)
    {
        if (player == null) return false;
        try
        {
            // Traffic dummies use client IDs starting at 3333333
            // Passers use client IDs starting at 4444444
            // Client ID only: a username match would catch real players too.
            ulong clientId = GetSpawnClientId(player);
            if (clientId >= TRAFFIC_CLIENT_ID_START && clientId < TRAFFIC_CLIENT_ID_END)
                return true;
            if (clientId >= PASSER_CLIENT_ID_START && clientId < PASSER_CLIENT_ID_END)
                return true;
        }
        catch { }
        return false;
    }
    
    public static bool IsTrafficDummyBody(PlayerBody body)
    {
        if (body == null) return false;
        try { return IsTrafficDummy(body.Player); }
        catch { return false; }
    }
    
    /// <summary>
    /// Check if a player is ANY fake player (goalie or traffic)
    /// </summary>
    public static bool IsAnyFakePlayer(Player player)
    {
        return IsFakePlayer(player) || IsTrafficDummy(player);
    }
    
    public static bool IsAnyFakePlayerBody(PlayerBody body)
    {
        if (body == null) return false;
        try { return IsAnyFakePlayer(body.Player); }
        catch { return false; }
    }
}

// ============================================================================
// SKIP COMPTWEAKS PATCHES FOR FAKE PLAYERS (AI Goalies AND Traffic Dummies)
// Most of these use FINALIZERS to catch exceptions from CompTweaks postfixes.
// A PREFIX that throws keeps the game's own method from running, and no finalizer
// brings that back: see SkipCompTweaks_Skating.
//
// The physics adjustments (drag) only apply to AI GOALIES, not traffic.
// ============================================================================

/// <summary>
/// Catch exceptions from CompetitivePuckTweaks' PlayerBodyPatch (postfix on
/// PlayerBody.OnNetworkPostSpawn). CompTweaks 0.6b-b3 added an unguarded
/// `__instance.Player.PlayerPosition.Name == "C"` access for the CenterSpawnOffset
/// fix. Our AI goalies / traffic dummies are spawned without claiming a
/// PlayerPosition slot, so PlayerPosition is null and CompTweaks throws NRE —
/// which breaks the network spawn flow for the fake player. Finalizer swallows
/// the exception only for fake players, leaving real players untouched. Also
/// applies AI-goalie drag (CompTweaks zeros it out elsewhere).
/// </summary>
[HarmonyPatch(typeof(PlayerBody), "OnNetworkPostSpawn")]
public static class SkipCompTweaks_PlayerBodyOnNetworkPostSpawnPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(PlayerBody __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (FakePlayerDetector.IsAnyFakePlayerBody(__instance))
            {
                if (FakePlayerDetector.IsFakePlayerBody(__instance))
                    ApplyAIGoaliePhysics(__instance);
                return null;
            }
        }
        catch { }
        return __exception;
    }

    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(PlayerBody __instance)
    {
        try
        {
            if (FakePlayerDetector.IsFakePlayerBody(__instance))
                ApplyAIGoaliePhysics(__instance);
        }
        catch { }
    }

    private static void ApplyAIGoaliePhysics(PlayerBody body)
    {
        if (!CompTweaksDetector.IsCompTweaksLoaded) return;
        try
        {
            var rb = body.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.linearDamping = 4.0f;
                rb.angularDamping = 1.0f;
            }
        }
        catch { }
    }
}

/// <summary>
/// Catch exceptions from CompetitivePuckTweaks' PlayerSpawnPatch (postfix on
/// Player.Server_SpawnCharacter). Same root cause as the PlayerBody finalizer
/// above — CompTweaks' CenterSpawnOffset path dereferences PlayerPosition.Name
/// without a null check, and our fake players don't claim a position.
/// </summary>
[HarmonyPatch(typeof(Player), nameof(Player.Server_SpawnCharacter))]
public static class SkipCompTweaks_PlayerServerSpawnCharacterPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(Player __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (__instance != null && FakePlayerDetector.IsAnyFakePlayer(__instance))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// When any fake-client Player despawns, also drop its NetworkClient record
/// from NetworkManager. NetworkObject.Despawn doesn't trigger the normal
/// OnClientDisconnectFromServer flow for our manufactured clients (they have
/// no transport socket to close), so without this the entries linger in
/// ConnectedClientsList until the server restarts — which inflates
/// ConnectedClientsList.Count for the TCP server-browser preview and
/// ConnectionApprovalManager.GetConnectionRejectionCode.
/// Covers every despawn path (CleanupDummies, DespawnAIGoalie, /removedummy,
/// SkaterAI traffic cleanup, etc.) from one central postfix.
/// </summary>
[HarmonyPatch(typeof(Player), nameof(Player.OnNetworkDespawn))]
public static class FakeClientNetworkManagerCleanupPatch
{
    [HarmonyPostfix]
    public static void Postfix(Player __instance)
    {
        try
        {
            if (__instance == null) return;
            MaxPracticePlugin.RemoveFakeClientFromNetworkManager(__instance.OwnerClientId);
        }
        catch { }
    }
}

/// <summary>
/// The AI goalies' own movement settings, with or without CompTweaks.
/// </summary>
[HarmonyPatch(typeof(Movement), "Start")]
[HarmonyPriority(Priority.First)]
public static class SkipCompTweaks_MovementStartPatch
{
    public static bool Prefix(Movement __instance)
    {
        try
        {
            if (FakePlayerDetector.IsFakePlayerMovement(__instance))
            {
                // Apply our own movement settings for the AI goalie
                ApplyAIGoalieMovement(__instance);
                return false; // Skip original
            }
        }
        catch { }
        return true;
    }

    /// <summary>
    /// CompTweaks' postfix runs all the same. It sets its own turn drag and then throws, because
    /// it reads the position a player has claimed and our goalies never claim one.
    /// </summary>
    [HarmonyFinalizer]
    public static Exception Finalizer(Movement __instance, Exception __exception)
    {
        if (__exception == null || !FakePlayerDetector.IsFakePlayerMovement(__instance)) return __exception;
        ApplyAIGoalieMovement(__instance);
        return null;
    }
    
    private static void ApplyAIGoalieMovement(Movement movement)
    {
        try
        {
            // Set reasonable goalie movement values (similar to what CompTweaks would set)
            // These are accessed via reflection since they're private
            var type = typeof(Movement);
            
            // Use reasonable defaults for goalie movement
            SetPrivateField(type, movement, "maxBackwardsSpeed", 4.5f);
            SetPrivateField(type, movement, "maxBackwardsSprintSpeed", 5.5f);
            SetPrivateField(type, movement, "maxForwardsSpeed", 4.5f);
            SetPrivateField(type, movement, "maxForwardsSprintSpeed", 5.5f);

            // turnMaxSpeed, turnAcceleration and turnBrakeAcceleration stay as the game has them
            // (about 1.3, 1.5 and 4.5 on a goalie). They are radians, and this used to set them to
            // 180 and 720 as if they were degrees. The brain mostly turns the body directly, so it
            // only showed when something held a turn key: one intermission routine does, and the
            // goalie spun up past 100 degrees a tick, threw its stick to infinity and took the
            // physics of anything it touched with it.
            SetPrivateField(type, movement, "turnDrag", 10f);

            // The prefix returns false, so Movement.Start never runs for this
            // goalie. Its entire body — disassembled from the shipped IL — is:
            //     currentMaxSpeed     = maxForwardsSpeed;
            //     currentAcceleration = forwardsAcceleration;
            // Those two are what FixedUpdate actually drives from, so skipping
            // Start without replicating it leaves the goalie at currentMaxSpeed 0:
            // spawned, upright, and completely unable to move. Copy rather than
            // hardcode so the values stay tied to the fields set above.
            CopyPrivateField(type, movement, "maxForwardsSpeed", "currentMaxSpeed");
            CopyPrivateField(type, movement, "forwardsAcceleration", "currentAcceleration");
        }
        catch { }
    }

    private static void CopyPrivateField(Type type, object obj, string fromField, string toField)
    {
        try
        {
            var src = type.GetField(fromField, BindingFlags.NonPublic | BindingFlags.Instance);
            var dst = type.GetField(toField, BindingFlags.NonPublic | BindingFlags.Instance);
            if (src != null && dst != null)
                dst.SetValue(obj, src.GetValue(obj));
        }
        catch { }
    }

    private static void SetPrivateField(Type type, object obj, string fieldName, float value)
    {
        try
        {
            var field = type.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null)
            {
                field.SetValue(obj, value);
            }
        }
        catch { }
    }
}

/// <summary>
/// Lets our players skate on a server with CompTweaks. Right before the game moves a player, on
/// every physics tick, that mod reads the position they have claimed. Ours never claim one,
/// because they would take it from somebody, so it threw, and the game's own method then never
/// ran: they could not skate, turn or slow down on the ice. An AI goalie who had been pushed out
/// of his net had trouble getting back to it, or never did.
///
/// So that patch is left out for them, and the game moves them as it does everywhere else. A
/// prefix of our own that returns false would not do: the game ships HarmonyX, which runs every
/// prefix there is no matter what an earlier one returned.
/// </summary>
public static class SkipCompTweaks_Skating
{
    /// <summary>
    /// Called before one of our players spawns. Not at start-up: the other mod may load after us.
    /// </summary>
    public static void Apply()
    {
        try
        {
            Harmony harmony = MaxPracticePlugin.Instance.harmony;
            var skating = Harmony.GetPatchInfo(AccessTools.Method(typeof(Movement), "FixedUpdate"));
            if (skating == null) return;

            foreach (MethodInfo theirs in skating.Prefixes.Select(p => p.PatchMethod))
            {
                if (theirs.DeclaringType?.Name != "ScalingTurnSpeedPatch") continue;
                if (Harmony.GetPatchInfo(theirs)?.Owners.Contains(harmony.Id) == true) continue;

                // Theirs returns nothing today. If it ever answers whether the game's own
                // method may run, leaving it out must not answer "no" in its place.
                string ours = theirs.ReturnType == typeof(bool) ? nameof(IsNotOursAndGameRuns) : nameof(IsNotOurs);
                harmony.Patch(theirs, prefix: new HarmonyMethod(typeof(SkipCompTweaks_Skating), ours));
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[MaxPractice] AI players may not skate next to CompetitiveAdjustments: " + e.Message);
        }
    }

    public static bool IsNotOurs(Movement __0)
    {
        return !FakePlayerDetector.IsAnyFakePlayerBody(__0.GetComponent<PlayerBody>());
    }

    public static bool IsNotOursAndGameRuns(Movement __0, ref bool __result)
    {
        if (IsNotOurs(__0)) return true;
        __result = true;
        return false;
    }
}

/// <summary>
/// What is left when SkipCompTweaks_Skating finds nothing to leave out: another pack of the
/// CompTweaks family, or a patch of theirs under another name. Our player still can't skate
/// then, because a prefix that throws keeps the game's own method from running, but it no
/// longer throws into the log on every physics tick. What it threw is logged once, so that
/// it doesn't go unnoticed the way it used to.
/// </summary>
[HarmonyPatch(typeof(Movement), "FixedUpdate")]
public static class SkipCompTweaks_MovementFixedUpdatePatch
{
    private static bool _logged;

    [HarmonyFinalizer]
    public static Exception Finalizer(Movement __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            PlayerBody body = __instance != null ? __instance.GetComponent<PlayerBody>() : null;
            if (!FakePlayerDetector.IsAnyFakePlayerBody(body)) return __exception;

            if (!_logged)
            {
                _logged = true;
                Debug.LogWarning("[MaxPractice] AI players can't skate: another mod's patch of Movement.FixedUpdate " +
                                 "throws for them, and the game's own method doesn't run. Logged once. " + __exception);
            }
            return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' PlayerBodyFixedUpdatePatch on fake players.
/// CompTweaks dereferences IsUpright/IsSideways and Player.Role inside its Postfix —
/// both can be null/uninitialized on our AI goalies and traffic dummies.
/// </summary>
[HarmonyPatch(typeof(PlayerBody), "FixedUpdate")]
public static class SkipCompTweaks_PlayerBodyFixedUpdatePatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(PlayerBody __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (FakePlayerDetector.IsAnyFakePlayerBody(__instance))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NREs thrown by another mod's dash patch on fake players (CompetitivePuckTweaks
/// dereferenced Player.IsReplay in its prefix).
///
/// DashLeft() and DashRight() were folded into one private Dash(float direction), so
/// the two finalizers that used to sit on them are one finalizer here.
/// </summary>
[HarmonyPatch(typeof(PlayerBody), "Dash")]
public static class SkipCompTweaks_DashPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(PlayerBody __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (FakePlayerDetector.IsAnyFakePlayerBody(__instance))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' StickPatch (Postfix on Stick.OnNetworkPostSpawn).
/// Two failure modes:
///   1. Direct: __instance is a fake player's stick whose StickMesh is null
///      (CurvedStick interaction) — CompTweaks NREs reading __instance.Rigidbody.mass
///      or iterating its colliders.
///   2. Cross-iteration: CompTweaks iterates EVERY Stick in the scene to set up
///      collision ignores. If any fake-player stick anywhere has a null mesh, the
///      inner loop NREs — even though __instance is a real player. Without a
///      fallback, the real player's character spawn breaks downstream.
/// We suppress for both cases.
/// </summary>
[HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
public static class SkipCompTweaks_StickOnNetworkPostSpawnPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(Stick __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (__instance != null && FakePlayerDetector.IsAnyFakePlayer(__instance.Player))
                return null;

            // Cross-iteration fallback: any fake player in the scene means
            // CompTweaks could have NRE'd reaching one of them inside its
            // FindObjectsByType<Stick> loop. Only swallow null-deref exceptions
            // so genuine bugs still surface.
            if (MaxPracticePlugin.FakePlayers.Count > 0 &&
                (__exception is NullReferenceException || __exception is System.ArgumentNullException))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' PuckPatch (Postfix on Puck.OnNetworkPostSpawn).
/// When EnableMidStickCollider is on, CompTweaks iterates every Stick to set up
/// IgnoreCollision with each stick's BoxCollider. A fake-player stick without
/// the BoxCollider yet would pass null to Physics.IgnoreCollision and throw
/// ArgumentNullException — breaking the puck's network spawn for everyone.
/// </summary>
[HarmonyPatch(typeof(Puck), "OnNetworkPostSpawn")]
public static class SkipCompTweaks_PuckOnNetworkPostSpawnPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(Puck __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            // Same cross-iteration logic as StickOnNetworkPostSpawn — any fake
            // player in the scene means the FindObjectsByType<Stick> loop could
            // have hit one of them.
            if (MaxPracticePlugin.FakePlayers.Count > 0 &&
                (__exception is NullReferenceException || __exception is System.ArgumentNullException))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' StickDespawnPatch (Prefix on Stick.OnNetworkDespawn).
/// CompTweaks calls `componentInChildren.GetComponentsInChildren&lt;MeshCollider&gt;()` on
/// a possibly-null StickMesh; crashes if our fake player's stick mesh was already torn down.
/// </summary>
[HarmonyPatch(typeof(Stick), "OnNetworkDespawn")]
public static class SkipCompTweaks_StickOnNetworkDespawnPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(Stick __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (__instance != null && FakePlayerDetector.IsAnyFakePlayer(__instance.Player))
                return null;
        }
        catch { }
        return __exception;
    }
}

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' StickFixedUpdatePatch (Postfix on
/// StickPositioner.FixedUpdate). Fires every frame and dereferences
/// `__instance.Player.Role` and `__instance.Stick.Rigidbody` — both can be null
/// briefly during spawn/despawn for fake players, so this would spam NREs.
/// </summary>
[HarmonyPatch(typeof(StickPositioner), "FixedUpdate")]
public static class SkipCompTweaks_StickPositionerFixedUpdatePatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(StickPositioner __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            if (__instance != null && FakePlayerDetector.IsAnyFakePlayer(__instance.Player))
                return null;
        }
        catch { }
        return __exception;
    }
}

// PlayerLegPad.FixedUpdate no longer exists (the pad is driven from PlayerBody now), so
// the finalizer that guarded another mod's prefix on it has nothing left to attach to -
// and neither does that prefix.

/// <summary>
/// Catch NRE from CompetitivePuckTweaks' PlayerLegPadTweenPatch (Prefix on
/// PlayerLegPad.OnStateChanged). Dereferences `componentInParent.Player.Role`
/// without a null guard; fires on every leg-pad state transition.
/// </summary>
[HarmonyPatch(typeof(PlayerLegPad), "OnStateChanged")]
public static class SkipCompTweaks_PlayerLegPadOnStateChangedPatch
{
    [HarmonyFinalizer]
    public static Exception Finalizer(PlayerLegPad __instance, Exception __exception)
    {
        if (__exception == null) return null;
        try
        {
            var body = __instance != null ? __instance.GetComponentInParent<PlayerBody>() : null;
            if (FakePlayerDetector.IsAnyFakePlayerBody(body))
                return null;
        }
        catch { }
        return __exception;
    }
}

public static class PracticeStaminaPatch
{
    public static void Postfix(object __instance)
    {
        try
        {
            if (__instance == null) return;
            if (!NetworkManager.Singleton.IsServer) return;

            // Runs per PlayerBody per physics tick, and the set is empty on almost
            // every server. Bail before resolving an id: GetSteamIdFromPlayer falls
            // back to a FixedString->string round trip for an owner-id-0 host, which
            // would otherwise allocate 50 times a second forever.
            if (MaxPracticePlugin.InfiniteStaminaPlayers.Count == 0) return;

            var body = __instance as PlayerBody;
            if (body == null) return;
            var player = body.Player;
            if (player == null) return;

            ulong steamId = PracticeHelpers.GetSteamIdFromPlayer(player);
            if (MaxPracticePlugin.InfiniteStaminaPlayers.Contains(steamId))
            {
                // Per PlayerBody per physics tick for every opted-in player, so the
                // comparison is worth making before handing the netcode layer a write.
                Game.RefillStamina(body);
            }
        }
        catch (Exception) { }
    }
}

// Patch to detect when a puck ENTERS contact with a stick - for initial yoyo tracking
[HarmonyPatch(typeof(Puck), "OnCollisionEnter")]
public static class PuckCollisionEnterPatch
{
    public static void Postfix(Puck __instance, Collision collision)
    {
        try
        {
            if (__instance == null) return;
            if (!NetworkManager.Singleton.IsServer) return;

            // Both things this postfix feeds are warmup-only: LastTouchedPuck exists solely
            // for /pop, and the yoyo bookkeeping below for /yoyo. Outside warmup it still ran
            // a GetComponent<Stick> and a steam-id resolve on every puck-to-stick contact of a
            // live game and threw the answer away - and GetSteamIdFromPlayer falls back to a
            // FixedString->string round trip for an owner-id-0 host, so that was an allocation
            // per collision as well.
            if (!PracticeHelpers.IsWarmup) return;

            // NOTE: an `if (collision.rigidbody == null) return;` fast path looks
            // tempting here, but it is only valid if a Stick's colliders reach the
            // Stick GameObject via attachedRigidbody. That holds today as far as we
            // can tell, but it is not provable from the shipped metadata, and if it
            // is ever false this postfix goes silently dead and takes yoyo and /pop
            // with it. The game's own OnCollisionEnter does the same unguarded
            // TryGetComponent, so match it.
            // Check if collision was with a stick
            Stick stick = collision.gameObject.GetComponent<Stick>();
            if (stick == null) return;

            // Get the player who owns this stick
            var player = stick.Player;
            if (player == null) return;

            // Get the player's steam ID
            ulong steamId = PracticeHelpers.GetSteamIdFromPlayer(player);
            ulong ownerId = player.NetworkObject != null ? player.NetworkObject.OwnerClientId : 0;
            if (steamId == 0)
                steamId = ownerId;

            // Track last touched puck for /pop — but never for AI. Traffic dummies and
            // passers get a fresh client id on every spawn, so recording theirs grows
            // LastTouchedPuck without bound and pins destroyed Pucks. Only a real
            // command sender is ever read back out of it.
            if (!FakePlayerDetector.IsAnyFakeClientId(ownerId))
                YoyoManager.TrackLastTouchedPuckForPlayer(__instance, player);
            
            // Check if this player has yoyo mode enabled - if so, track their puck
            if (MaxPracticePlugin.YoyoPlayers.Contains(steamId))
            {
                // Notify the YoyoManager that this player touched this puck
                if (YoyoManager.Instance != null)
                {
                    YoyoManager.Instance.OnPuckFired(__instance, steamId);
                }
            }
            else
            {
                // Another player touched this puck - if they touch it, it becomes THEIR puck
                // and detaches from the previous owner
                if (YoyoManager.Instance != null)
                {
                    YoyoManager.Instance.OnPuckTouchedByOther(__instance, steamId);
                }
            }
        }
        catch (Exception) { }
    }
}

// Patch to detect when a puck leaves a stick (shot) for yoyo mode
[HarmonyPatch(typeof(Puck), "OnCollisionExit")]
public static class PuckCollisionExitPatch
{
    public static void Postfix(Puck __instance, Collision collision)
    {
        try
        {
            if (__instance == null) return;
            if (!NetworkManager.Singleton.IsServer) return;

            // Warmup-only, same as the enter patch above.
            if (!PracticeHelpers.IsWarmup) return;

            // Unlike the enter patch, nothing here serves /pop - the only outcome is
            // OnPuckFired for a player with yoyo on. When nobody has, the GetComponent and
            // steam-id resolve needed to work out WHICH player cost more than the answer is
            // worth, on every puck-to-stick separation.
            if (MaxPracticePlugin.YoyoPlayers.Count == 0) return;

            // Check if collision was with a stick
            Stick stick = collision.gameObject.GetComponent<Stick>();
            if (stick == null) return;

            // Get the player who owns this stick
            var player = stick.Player;
            if (player == null) return;

            // Get the player's steam ID
            ulong steamId = PracticeHelpers.GetSteamIdFromPlayer(player);
            if (steamId == 0 && player.NetworkObject != null)
                steamId = player.NetworkObject.OwnerClientId;
            
            // Check if this player has yoyo mode enabled - if so, ensure their puck is tracked
            if (MaxPracticePlugin.YoyoPlayers.Contains(steamId))
            {
                // Notify the YoyoManager that this player fired this puck
                if (YoyoManager.Instance != null)
                {
                    YoyoManager.Instance.OnPuckFired(__instance, steamId);
                }
            }
            // Note: Don't detach on exit - only on enter by another player
        }
        catch (Exception) { }
    }
}

// ============================================================================
// CURVEDSTICK MOD COMPATIBILITY - Ensure stick collision for fake players
// CurvedStick may disable colliders or modify physics during stick initialization.
// These patches run AFTER CurvedStick to restore proper collision for our AI players.
// ============================================================================

/// <summary>
/// Ensure fake player sticks have proper collision enabled after all other mods process them.
/// Runs at Priority.Last to execute after CurvedStick's modifications.
/// </summary>
[HarmonyPatch(typeof(Stick), "OnNetworkPostSpawn")]
public static class FakePlayerStickCollisionPatch
{
    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(Stick __instance)
    {
        try
        {
            if (__instance == null) return;
            if (!NetworkManager.Singleton.IsServer) return;
            
            // Check if this stick belongs to a MaxPractice fake player
            var player = __instance.Player;
            if (player == null)
            {
                ConfigManager.Dbg("[MaxPractice] FakePlayerStickCollisionPatch: player is null");
                return;
            }
            
            // Bail before resolving the username: Dbg takes an already-built string,
            // so the interpolation below is paid whether or not debug logging is on,
            // and FixedString.ToString() allocates. Real players are the common case.
            if (!FakePlayerDetector.IsAnyFakePlayer(player))
                return;

            string username = "unknown";
            try { username = player.Username; } catch { }

            ConfigManager.Dbg($"[MaxPractice] FakePlayerStickCollisionPatch: Stick spawned for {username}, clientId={player.OwnerClientId}");

            // Re-enable all colliders on this stick to fix CurvedStick disabling them
            ConfigManager.Log($"[MaxPractice] Enabling stick collision for fake player: {username}");
            EnableStickCollision(__instance);
        }
        catch (Exception e) { ConfigManager.Dbg($"[MaxPractice] FakePlayerStickCollisionPatch error: {e.Message}"); }
    }
    
    /// <summary>
    /// Re-enables all colliders on a stick and ensures proper physics setup.
    /// Specifically targets the blade and shaft colliders in StickMesh.
    /// Also handles CurvedStick mod which may replace the blade mesh.
    /// </summary>
    public static void EnableStickCollision(Stick stick)
    {
        if (stick == null) return;
        
        try
        {
            int enabledCount = 0;
            
            // Get the StickMesh which contains the blade and shaft colliders
            var stickMesh = stick.StickMesh;
            if (stickMesh != null)
            {
                // Explicitly enable blade collider
                var bladeCollider = stickMesh.BladeCollider;
                if (bladeCollider != null)
                {
                    bladeCollider.enabled = true;
                    bladeCollider.isTrigger = false; // Ensure it's not a trigger (solid collision)
                    enabledCount++;
                    
                    // If it's a MeshCollider with null mesh, restore from another player's stick
                    var meshCol = bladeCollider as MeshCollider;
                    if (meshCol != null && meshCol.sharedMesh == null)
                    {
                        ConfigManager.Dbg("[MaxPractice] Blade MeshCollider has NULL mesh - searching for valid mesh from other sticks");
                        
                        // Find a valid blade mesh from another player's stick
                        Mesh validBladeMesh = FindValidBladeMesh(stick);
                        if (validBladeMesh != null)
                        {
                            meshCol.sharedMesh = validBladeMesh;
                            meshCol.convex = true;
                            ConfigManager.Dbg($"[MaxPractice] Restored blade mesh from another stick: {validBladeMesh.name}");
                        }
                        else
                        {
                            ConfigManager.Dbg("[MaxPractice] Could not find valid blade mesh from any stick!");
                        }
                    }
                    else if (meshCol != null)
                    {
                        meshCol.convex = true;
                        ConfigManager.Dbg($"[MaxPractice] Blade MeshCollider: convex={meshCol.convex}, mesh={meshCol.sharedMesh?.name}");
                    }
                    
                    ConfigManager.Dbg($"[MaxPractice] Blade collider: {bladeCollider.name}, type={bladeCollider.GetType().Name}, enabled={bladeCollider.enabled}");
                }
                else
                {
                    ConfigManager.Dbg("[MaxPractice] BladeCollider is null - CurvedStick may have replaced it");
                }
                
                // Explicitly enable shaft collider
                var shaftCollider = stickMesh.ShaftCollider;
                if (shaftCollider != null)
                {
                    shaftCollider.enabled = true;
                    shaftCollider.isTrigger = false;
                    enabledCount++;
                    
                    var meshCol = shaftCollider as MeshCollider;
                    if (meshCol != null)
                    {
                        meshCol.convex = true;
                    }
                    ConfigManager.Dbg($"[MaxPractice] Enabled shaft collider: {shaftCollider.name}, type={shaftCollider.GetType().Name}");
                }
            }
            else
            {
                ConfigManager.Dbg("[MaxPractice] StickMesh is null!");
            }
            
            // Enable ALL colliders on the stick and its children
            var allColliders = stick.GetComponentsInChildren<Collider>(true);
            foreach (var col in allColliders)
            {
                if (col != null)
                {
                    bool wasDisabled = !col.enabled;
                    col.enabled = true;
                    col.isTrigger = false;
                    
                    var meshCol = col as MeshCollider;
                    if (meshCol != null && meshCol.sharedMesh != null)
                    {
                        meshCol.convex = true;
                    }
                    
                    if (wasDisabled)
                    {
                        enabledCount++;
                        ConfigManager.Dbg($"[MaxPractice] Enabled collider: {col.name}, type={col.GetType().Name}");
                    }
                }
            }
            
            ConfigManager.Dbg($"[MaxPractice] Total colliders on stick: {allColliders.Length}, newly enabled: {enabledCount}");
            
            // Ensure rigidbody is set up properly
            var rb = stick.Rigidbody;
            if (rb != null)
            {
                rb.isKinematic = false;
                rb.detectCollisions = true;
            }
        }
        catch (Exception e) { ConfigManager.Dbg($"[MaxPractice] EnableStickCollision error: {e.Message}"); }
    }
    
    /// <summary>
    /// MaxPractice's own copies of a blade collider mesh, one per role (an attacker
    /// blade and a goalie paddle are different shapes).
    /// </summary>
    private static Mesh _cachedAttackerBladeMesh = null;
    private static Mesh _cachedGoalieBladeMesh = null;

    private static PlayerRole GetStickRole(Stick stick)
    {
        try { return stick.Player != null ? stick.Player.Role : PlayerRole.None; }
        catch { return PlayerRole.None; }
    }

    /// <summary>
    /// The cached blade mesh copy for this stick's role, or null if none was made yet.
    /// </summary>
    public static Mesh GetCachedBladeMesh(Stick stick)
    {
        PlayerRole role = GetStickRole(stick);
        if (role == PlayerRole.Goalie) return _cachedGoalieBladeMesh;
        if (role == PlayerRole.Attacker) return _cachedAttackerBladeMesh;
        return null;
    }

    /// <summary>
    /// Find a valid blade mesh for this stick from a real player's stick of the same role.
    /// Returns a COPY owned by MaxPractice, never the other stick's mesh itself: a stick's
    /// sharedMesh is usually the prefab's asset, shared by every stick of that role, and
    /// CurvedStick destroys the blade mesh of any stick it curves. Handing out the live
    /// asset meant that once one curved stick received it, every goalie paddle on the
    /// server lost its collision until restart.
    /// </summary>
    private static Mesh FindValidBladeMesh(Stick excludeStick)
    {
        PlayerRole role = GetStickRole(excludeStick);
        if (role == PlayerRole.None)
            return null;

        Mesh cached = GetCachedBladeMesh(excludeStick);
        if (cached != null)
            return cached;

        try
        {
            // Search all sticks in the scene
            var allSticks = UnityEngine.Object.FindObjectsByType<Stick>(FindObjectsSortMode.None);
            foreach (var otherStick in allSticks)
            {
                if (otherStick == null || otherStick == excludeStick)
                    continue;

                // Skip fake player sticks - they might also have null mesh
                if (otherStick.Player != null && FakePlayerDetector.IsAnyFakePlayer(otherStick.Player))
                    continue;

                if (GetStickRole(otherStick) != role)
                    continue;

                var otherStickMesh = otherStick.StickMesh;
                if (otherStickMesh == null)
                    continue;

                var otherBladeCollider = otherStickMesh.BladeCollider as MeshCollider;
                if (otherBladeCollider != null && otherBladeCollider.sharedMesh != null)
                {
                    Mesh copy = UnityEngine.Object.Instantiate(otherBladeCollider.sharedMesh);
                    copy.name = $"MaxPractice_{role}BladeCollider";
                    if (role == PlayerRole.Goalie) _cachedGoalieBladeMesh = copy;
                    else _cachedAttackerBladeMesh = copy;
                    ConfigManager.Dbg($"[MaxPractice] Copied {role} blade mesh from {otherStick.Player?.Username}: {otherBladeCollider.sharedMesh.name}");
                    return copy;
                }
            }
        }
        catch (Exception e)
        {
            ConfigManager.Dbg($"[MaxPractice] Error finding valid blade mesh: {e.Message}");
        }

        return null;
    }
}

/// <summary>
/// Periodically re-check stick collision for fake players in case other mods disable it.
/// Only runs once every ~3 seconds (150 frames at 50fps) to minimize performance impact.
/// </summary>
[HarmonyPatch(typeof(Stick), "FixedUpdate")]
public static class FakePlayerStickFixedUpdatePatch
{
    private const float CHECK_SECONDS = 3f;

    // Gate on time, latched to a physics tick — NOT on an invocation counter.
    // Stick.FixedUpdate runs once per Stick *instance* per tick, so a shared
    // counter advances N per tick and `counter % 150 == 0` only ever lands on
    // the sticks whose per-tick ordinal is a multiple of gcd(N, 150): with 10
    // sticks that is exactly one stick, checked every 0.3s, while the other
    // nine — including the fake ones this patch exists for — are never swept.
    // Latching on fixedTime instead lets every stick alive on the opening tick
    // through, once every CHECK_SECONDS, which is what the comment always claimed.
    private static float _openTick = -1f;
    private static float _nextCheck = 0f;

    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    public static void Postfix(Stick __instance)
    {
        try
        {
            if (__instance == null) return;
            if (!NetworkManager.Singleton.IsServer) return;

            float tick = Time.fixedTime;
            if (tick != _openTick)
            {
                if (tick < _nextCheck) return;
                _openTick = tick;
                _nextCheck = tick + CHECK_SECONDS;
            }

            var player = __instance.Player;
            if (player == null || !FakePlayerDetector.IsAnyFakePlayer(player))
                return;
            
            // Re-enable collision (silent - no logging in periodic check)
            EnableStickCollisionSilent(__instance);
        }
        catch { }
    }
    
    /// <summary>
    /// Silent version of EnableStickCollision without debug logging for periodic checks
    /// </summary>
    private static void EnableStickCollisionSilent(Stick stick)
    {
        if (stick == null) return;
        
        try
        {
            var stickMesh = stick.StickMesh;
            if (stickMesh != null)
            {
                var bladeCollider = stickMesh.BladeCollider;
                if (bladeCollider != null)
                {
                    bladeCollider.enabled = true;
                    bladeCollider.isTrigger = false;
                    
                    var meshCol = bladeCollider as MeshCollider;
                    if (meshCol != null)
                    {
                        if (meshCol.sharedMesh == null)
                        {
                            Mesh cached = FakePlayerStickCollisionPatch.GetCachedBladeMesh(stick);
                            if (cached != null)
                                meshCol.sharedMesh = cached;
                        }
                        if (meshCol.sharedMesh != null)
                            meshCol.convex = true;
                    }
                }
                
                var shaftCollider = stickMesh.ShaftCollider;
                if (shaftCollider != null)
                {
                    shaftCollider.enabled = true;
                    shaftCollider.isTrigger = false;
                }
            }
            
            var rb = stick.Rigidbody;
            if (rb != null)
            {
                rb.isKinematic = false;
                rb.detectCollisions = true;
            }        }
        catch { }
    }
}

// ============================================================================
// AUTO-SHOW CHAT ON NEW SYSTEM MESSAGE — removed
// Older builds let a player collapse the chat panel, so this file used to patch
// UIChat.AddChatMessage and call Show() whenever one of our system messages
// arrived. The chat is now a retained view whose visibility is derived from state
// (UIChat.ShouldBeVisible: in a game, and the "show game UI" setting on), with no
// Show/Hide to call and no way to collapse it short of hiding the whole HUD - a
// choice we should not override. Nothing to patch.
// ============================================================================

// ============================================================================
// VOTE SYSTEM PATCH - /vs and /vw on practice-only servers
//
// This used to do two jobs on VoteManager.Server_AddVote. Only one is left:
//
//   - Blocking start / warmup votes when DisableVoting=true. Votes now begin in
//     VoteManager.Server_StartVote(Player initiator, VoteProposal proposal); the
//     proposal still carries the same names ("start", "warmup", "kick", "forfeit").
//
//   - Lowering requiredVotes so a vote was not stuck waiting on AI goalies and traffic
//     dummies. There is no requiredVotes argument to correct any more: the threshold is
//     derived from the list of eligible voters, which the game builds from
//     PlayerRegistry.GetPlayersByTeams - and GoalieAIManager already strips fake
//     players out of the registry's roster. They are never enrolled as voters, so the
//     count is right without us touching it.
// ============================================================================

[HarmonyPatch(typeof(VoteManager), nameof(VoteManager.Server_StartVote))]
public static class VoteManager_Server_StartVote_Patch
{
    [HarmonyPrefix]
    [HarmonyPriority(Priority.First)]
    public static bool Prefix(VoteProposal proposal, ref VoteCastResult __result)
    {
        try
        {
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsServer)
                return true;

            string name = proposal.Name;
            if (ConfigManager.Config.DisableVoting && (name == "start" || name == "warmup"))
            {
                Debug.Log($"[MaxPractice] Blocked {name} vote (DisableVoting=true)");

                // The caller reports anything other than Cast back to the player; this
                // one reads "You can't take part in this vote".
                __result = VoteCastResult.NotEligible;
                return false;
            }
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"[MaxPractice] VoteManager.Server_StartVote patch error: {ex.Message}\n{ex.StackTrace}");
        }
        return true;
    }
}

// ============================================================================
// WARMUP TIMER PAUSE - For practice-only servers
// When ModConfig.PauseWarmupTimer is true, the warmup countdown is suppressed
// so the server never transitions out of warmup on its own. Manual phase
// changes (admin commands, etc.) still work because we only skip the periodic
// game-state tick while Phase == Warmup.
//
// Reference (B310 decompile, GameManager.cs):
//   private void Server_Tick() {
//     int? tick = Mathf.Max(0, GameState.Value.Tick - 1);
//     Server_SetGameState(null, tick);
//   }
// Phase transitions happen in BaseGameMode.OnGameStateChanged when Tick hits 0
// (BaseGameMode.cs:205-213). Skipping Server_Tick keeps Tick > 0 so the
// transition never fires while we're in warmup.
// ============================================================================

/// <summary>
/// Patched dynamically in MaxPracticePlugin.OnEnable() against
/// GameManager.Server_Tick (B310) / Server_OnGameStateTick (B202) — we cannot
/// rely on a compile-time HarmonyPatch attribute because if the method ever
/// gets renamed in a future build, PatchAll() would fail and take every other
/// patch down with it.
/// </summary>
public static class WarmupTimerPausePatch
{
    public static bool Prefix()
    {
        try
        {
            if (!ConfigManager.Config.PauseWarmupTimer) return true;
            if (!NetworkManager.Singleton.IsServer) return true;

            var gm = Game.GameManager;
            if (gm == null) return true;

            // Only freeze the tick while we're in warmup so non-warmup phases
            // (face-off, playing, replay, etc.) continue ticking normally.
            if (gm.Phase == GamePhase.Warmup)
                return false;
        }
        catch { }
        return true;
    }
}

/// <summary>
/// Patch PlayerManager.GetPlayerSteamIds to exclude fake players from server browser player list.
/// The master server uses this list to show player count - we don't want AI players showing.
/// </summary>
/* B310: PlayerManager.GetPlayerSteamIds no longer exists
[HarmonyPatch(typeof(PlayerManager), "GetPlayerSteamIds")]
public static class PlayerManager_GetPlayerSteamIds_Patch
{
    /// <summary>
    /// Postfix to filter out fake player steam IDs from the returned array.
    /// </summary>
    [HarmonyPostfix]
    public static void Postfix(ref string[] __result)
    {
        try
        {
            // Only run on server
            if (!NetworkManager.Singleton.IsServer) return;
            
            // If no fake players, no filtering needed
            if (MaxPracticePlugin.FakePlayers.Count == 0) return;
            
            // Get the steam IDs of fake players to exclude
            var fakePlayerSteamIds = new System.Collections.Generic.HashSet<string>();
            foreach (var fakePlayer in MaxPracticePlugin.FakePlayers)
            {
                if (fakePlayer != null)
                {
                    try
                    {
                        string steamId = fakePlayer.SteamId;
                        if (!string.IsNullOrEmpty(steamId))
                        {
                            fakePlayerSteamIds.Add(steamId);
                        }
                    }
                    catch { }
                }
            }
            
            if (fakePlayerSteamIds.Count == 0) return;
            
            // Filter the result array to exclude fake player steam IDs
            __result = __result.Where(steamId => !fakePlayerSteamIds.Contains(steamId)).ToArray();
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"[MaxPractice] GetPlayerSteamIds patch error: {ex.Message}");
        }
    }
}
*/