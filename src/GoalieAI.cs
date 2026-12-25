// GoalieAI.cs - Per-AI-goalie MonoBehaviour that drives PlayerInput each FixedUpdate.
// Adapted from ToastersRinkSuite reference for Puck B323 + MaxPractice. The behaviours come
// from the reference (butterfly/standing decision tree, sad reaction, idle/intermission
// fidgets, look-RPC replication). The positioning underneath them no longer does: the goalie
// is leashed to its crease, steers its small lateral corrections instead of dashing at them,
// reads where a shot is going, and reaches for the puck with the stick. The reference's
// global log filter has been removed — exceptions are wrapped in try/catch at the source
// instead of being hidden.

using System;
using System.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    public class GoalieAI : MonoBehaviour
    {
        public Player controlledPlayer;
        public PlayerTeam team;

        // B323 has no RandomGoalSpots, and the legacy code hardcoded the vanilla goal line at
        // z = ±40.23. That is wrong on any rink CompAdjust has resized — the nets ride the
        // scaled level root — so the goal line is measured live instead. See GoalGeometry.

        private PlayerBody body;
        private PlayerInput playerInput;
        private Rigidbody rb;

        // The throttle can only fire on a fixed-step boundary, so an interval of 0.033
        // actually elapses every ceil(0.033 / fixedDeltaTime) steps = 0.04 s at Unity's
        // default 50 Hz. Timers inside the throttled block that advanced by updateInterval
        // or by Time.fixedDeltaTime therefore ran ~21% slow (or, for the stick sweep, half
        // speed): the 10 s end-of-game animation was cut off by a despawn timed in real
        // seconds, the 6 s fallen respawn took 7.3 s, the 0.15 s poke sweep took 0.30 s.
        // Anything timed in here should use ThrottleDelta.
        private float updateInterval = 0.033f; // ~30 ticks/s
        private float nextUpdateTime = 0f;

        /// <summary>Real seconds since the previous throttled tick.</summary>
        private float _throttleDelta = 0.04f;
        private float _lastThrottleTime = -1f;
        private float aggressionRange = 20f;
        private int _physicsResetCounter = 0;
        private float butterflyDistance = 8.0f;
        private float pokeDistance = 3.5f;
        private float minPuckSpeed = 2f;
        private float jumpHeight = 1.2f;
        private float lastPokeTime = 0f;
        private float goalWidth = 1.5f;

        private Puck trackedPuck = null;
        private Vector3 lastPuckPos;
        private Vector3 puckVelocity;

        private float stickSweepTime = 0f;
        private float stickSweepDuration = 0.15f;   // set per poke from the stick speed
        private bool isSweeping = false;
        private float sweepDirection = 1f;

        private float lastDashTime = 0f;
        private float dashCooldown = 0.25f;
        private float postDashStandDuration = 0.1f;

        private float lastJumpTime = 0f;
        private float jumpCooldown = 0.8f;

        private float noPuckReturnTimer = 0f;
        private const float NO_PUCK_RETURN_DELAY = 0.3f;
        private float slowPuckTimer = 0f;
        private const float SLOW_PUCK_IGNORE_DELAY = 1.0f;
        private float stuckBehindNetTimer = 0f;
        private const float STUCK_BEHIND_NET_TP_DELAY = 1.5f;
        private float fallenTimer = 0f;
        private const float FALLEN_RESPAWN_DELAY = 6.0f;

        private bool isRedTeam;
        private Vector3 goalPos;
        private bool isInitialized = false;
        private bool aiEnabled = false;

        private bool resetScheduled = false;

        private float idleTimer = 0f;
        private const float IDLE_DELAY = 3.5f;
        private bool isIdling = false;
        private float idlePhase = 0f;
        private int idleBehavior = 0;
        private float idleBehaviorTimer = 0f;
        private float idleBehaviorDuration = 0f;

        private bool isSad = false;
        private float sadTimer = 0f;
        private const float SAD_DURATION = 4.0f;
        private bool sadLookUp = false;

        // Celebration when own team scores. Randomly picks between two modes:
        //   0 = stick raised + waving + jumping
        //   1 = spinning in place + jumping
        private bool isCelebrating = false;
        private float celebrateTimer = 0f;
        private const float CELEBRATE_DURATION = 4.0f;
        private float celebratePhase = 0f;
        private float lastCelebrateJumpTime = 0f;
        private const float CELEBRATE_JUMP_INTERVAL = 1f;
        private int celebrateMode = 0;

        // Tracks whether the head is currently turned back to watch a puck behind the net,
        // so we know to reset LookInput when the puck comes back out front.
        private bool isLookingAtPuckBehind = false;

        // ------------------------------------------------------------------
        // Look replication
        //
        // Every look pose in this file is pushed to clients with Server_LookInputRpc /
        // Server_LookAngleInputRpc, targeted at Everyone. Nearly all of those callers sit
        // inside a per-tick animation step and re-sent identical values on every tick: the
        // LookInput bool is a constant `true` for the whole of an idle, a celebration, a sad
        // routine or a look-behind-the-net, and the sad pose's ANGLE never moves either. On a
        // server that keeps AI goalies through a game - GoalieAIPersistDuringGame, or a passed
        // /votegoalies - that was two reliable RPCs per goalie per tick to every connected
        // client, for the length of the game.
        //
        // These wrappers drop a send whose value has not changed. Angles that genuinely
        // animate still go out every tick; nothing about the poses themselves changes.
        //
        // The cache is dropped whenever the client count rises, because RpcTarget.Everyone
        // only reaches whoever is connected at the time. Without that, a player joining
        // mid-game would never be told the goalie's current look state and would see its head
        // aimed straight ahead until the pose happened to change. Same reasoning, and the same
        // shape, as the join-triggered re-announce in PropNetwork.Tick.
        // ------------------------------------------------------------------
        private bool _lookInputSentValid;
        private bool _lookInputSent;
        private bool _lookAngleSentValid;
        private short _lookAngleSentX;
        private short _lookAngleSentY;
        private int _lookLastClientCount = -1;

        private void RefreshLookCacheForJoins()
        {
            var nm = NetworkManager.Singleton;
            int count = (nm != null && nm.ConnectedClientsIds != null) ? nm.ConnectedClientsIds.Count : 0;
            if (count > _lookLastClientCount)
            {
                _lookInputSentValid = false;
                _lookAngleSentValid = false;
            }
            _lookLastClientCount = count;
        }

        private void SendLookInput(bool on)
        {
            RefreshLookCacheForJoins();
            if (_lookInputSentValid && _lookInputSent == on) return;
            _lookInputSent = on;
            _lookInputSentValid = true;
            playerInput.Server_LookInputRpc(on, playerInput.RpcTarget.Everyone);
        }

        private void SendLookAngle(short x, short y)
        {
            RefreshLookCacheForJoins();
            if (_lookAngleSentValid && _lookAngleSentX == x && _lookAngleSentY == y) return;
            _lookAngleSentX = x;
            _lookAngleSentY = y;
            _lookAngleSentValid = true;
            Game.SendLookAngle(playerInput, x, y, playerInput.RpcTarget.Everyone);
        }

        private bool isIntermission = false;
        private int intermissionBehavior = -1;
        private float intermissionTimer = 0f;
        private float intermissionPhase = 0f;
        private Vector3 intermissionDirection;
        private float intermissionDashTimer = 0f;
        private bool intermissionFallen = false;

        private void Start()
        {
            try { StartCoroutine(DelayedStart()); } catch { }
        }

        private IEnumerator DelayedStart()
        {
            yield return new WaitForSeconds(1.0f);

            int attempts = 0;
            while (attempts < 20)
            {
                try { if (controlledPlayer != null && controlledPlayer.IsSpawned) break; } catch { }
                yield return new WaitForSeconds(0.1f);
                attempts++;
            }

            bool stillValid;
            try { stillValid = controlledPlayer != null && controlledPlayer.IsSpawned; }
            catch { stillValid = false; }
            if (!stillValid) { Destroy(this); yield break; }

            InitializeComponents();
            if (body == null || rb == null || playerInput == null || !isInitialized)
            {
                Destroy(this);
                yield break;
            }

            // Let NetworkVariables settle.
            yield return new WaitForSeconds(0.5f);

            bool allInputsReady = false;
            for (int i = 0; i < 10; i++)
            {
                try
                {
                    if (playerInput.SlideInput != null &&
                        playerInput.LateralLeftInput != null &&
                        playerInput.LateralRightInput != null &&
                        playerInput.DashLeftInput != null &&
                        playerInput.DashRightInput != null &&
                        playerInput.StickRaycastOriginAngleInput != null &&
                        playerInput.JumpInput != null)
                    {
                        var _ = playerInput.SlideInput.ServerValue;
                        allInputsReady = true;
                        break;
                    }
                }
                catch { }
                yield return new WaitForSeconds(0.2f);
            }

            if (!allInputsReady) { Destroy(this); yield break; }

            ResetGoaliePhysics();
            aiEnabled = true;
        }

        private void ResetGoaliePhysics(bool logReset = true)
        {
            try
            {
                if (rb == null || body == null) return;
                rb.linearDamping = 4.0f;
                rb.angularDamping = 0.5f;

                Collider[] colliders = ResolvePhysicsColliders();
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider col = colliders[i];
                    if (col == null || col.material == null) continue;

                    col.material.dynamicFriction = 0.3f;
                    col.material.staticFriction = 0.3f;
                    col.material.frictionCombine = PhysicsMaterialCombine.Average;
                }
            }
            catch { }
        }

        /// <summary>
        /// The cached collider set, re-resolved if it is missing or any entry has been
        /// destroyed - which is what a character respawn looks like from here.
        /// </summary>
        private Collider[] ResolvePhysicsColliders()
        {
            bool stale = _physicsColliders == null;
            if (!stale)
            {
                for (int i = 0; i < _physicsColliders.Length; i++)
                {
                    if (_physicsColliders[i] == null) { stale = true; break; }
                }
            }

            if (stale) _physicsColliders = body.GetComponentsInChildren<Collider>();
            return _physicsColliders;
        }

        private void InitializeComponents()
        {
            try
            {
                if (controlledPlayer == null) return;
                body = controlledPlayer.PlayerBody;
                playerInput = controlledPlayer.PlayerInput;
                if (body != null) rb = body.GetComponent<Rigidbody>();
                UpdateTeamAlignment();
                isInitialized = true;
            }
            catch { }
        }

        private void UpdateTeamAlignment()
        {
            try
            {
                bool newIsRed = team == PlayerTeam.Red;
                if (controlledPlayer != null)
                {
                    try
                    {
                        PlayerTeam pt = controlledPlayer.Team;
                        bool playerIsRed = pt == PlayerTeam.Red;
                        if (newIsRed != playerIsRed)
                        {
                            newIsRed = playerIsRed;
                            team = playerIsRed ? PlayerTeam.Red : PlayerTeam.Blue;
                        }
                    }
                    catch { }
                }
                isRedTeam = newIsRed;
                goalPos = GoalGeometry.Get(isRedTeam ? PlayerTeam.Red : PlayerTeam.Blue);
            }
            catch { }
        }

        /// <summary>Physics ticks since the last team-alignment refresh. See FixedUpdate.</summary>
        private int _alignmentCounter;

        /// <summary>
        /// The body's colliders, resolved once. ResetGoaliePhysics re-asserts friction twice a
        /// second to fight CompTweaks, and it used to re-walk the whole rigged hierarchy and
        /// allocate a fresh array every time it did. The set only changes when the character
        /// respawns, which shows up as a destroyed entry, so it is re-resolved then.
        /// </summary>
        private Collider[] _physicsColliders;

        private void FixedUpdate()
        {
            if (!aiEnabled) return;

            // Counted in PHYSICS ticks, like _physicsResetCounter below. This was
            // `Time.frameCount % 100 == 0`, which is wrong in both directions inside a
            // FixedUpdate: frameCount is the RENDER frame and does not advance between the
            // several FixedUpdates that can run within one of them, so every one of those
            // saw the same value and re-ran the alignment together; and at a high frame rate
            // it steps past multiples of 100 entirely, so on another machine the refresh
            // might not happen for a very long time. 100 physics ticks is a flat 2 seconds
            // on every client.
            if (++_alignmentCounter >= 100)
            {
                _alignmentCounter = 0;
                UpdateTeamAlignment();
            }

            try
            {
                if (controlledPlayer == null) { Destroy(this); return; }
                if (body == null) { aiEnabled = false; return; }
                if (rb == null) { aiEnabled = false; return; }
                if (playerInput == null) { aiEnabled = false; return; }
                if (!GoalieAIManager.IsAIGoalie(controlledPlayer)) { Destroy(this); return; }
                if (!controlledPlayer.IsSpawned) return;

                _physicsResetCounter++;
                if (_physicsResetCounter >= 25)
                {
                    _physicsResetCounter = 0;
                    ResetGoaliePhysics(false);
                }

                try
                {
                    if (playerInput.SlideInput == null ||
                        playerInput.LateralLeftInput == null ||
                        playerInput.LateralRightInput == null ||
                        playerInput.DashLeftInput == null ||
                        playerInput.DashRightInput == null ||
                        playerInput.StickRaycastOriginAngleInput == null)
                    {
                        return;
                    }
                }
                catch { return; }

                if (body.transform == null) return;
            }
            catch { return; }

            try
            {
                if (Time.time < nextUpdateTime) return;

                // Measure what ACTUALLY elapsed rather than assuming updateInterval. The
                // throttle only fires on fixed-step boundaries, so the real gap is 0.04 s at
                // 50 Hz physics, not 0.033.
                _throttleDelta = _lastThrottleTime < 0f ? updateInterval : Time.time - _lastThrottleTime;
                _lastThrottleTime = Time.time;
                nextUpdateTime = Time.time + updateInterval;

                UpdateSadState();
                // UpdateSadState fully owns inputs during sad (slide, stick, look, move).
                // Don't ResetInputs() here or the butterfly-crouch SlideInput=true gets toggled
                // off every frame, causing visible stick/posture jitter.
                if (isSad) return;

                // Celebration when own team scores — also owns its inputs end-to-end.
                UpdateCelebrateState();
                if (isCelebrating) return;

                // The manager ends the intermission routine on the phase change, but this
                // asks the game directly as well: a goalie that misses that call keeps
                // fidgeting through live play, and several of the fidgets leave the net.
                if (isIntermission && IntermissionIsOver()) ExitIntermission();

                if (isIntermission)
                {
                    try { Game.RefillStamina(body); } catch { }
                    UpdateIntermission();
                    return;
                }

                Vector3 currentPos;
                try
                {
                    currentPos = body.transform.position;
                    // Compare first: this runs every physics tick, and a NetworkVariable
                    // setter is not a plain field write - it runs change detection and, when
                    // it decides something changed, builds and queues a replication payload.
                    // Stamina is pinned to a constant here, so after the first tick every
                    // write is asking the netcode layer to re-establish that nothing moved.
                    Game.RefillStamina(body);
                }
                catch { return; }

                // Hard clamp to the crease: never behind the goal line, never further out or
                // wider than the leash. Everything below this only nudges inputs and leans on
                // timers to notice the goalie is out of position, so a shove — or a rink that
                // just changed size underneath it — can leave it standing in its own net, or
                // well up ice, for over a second. Applied here so the sad / celebrate /
                // intermission paths, which deliberately wander and return above, are left alone.
                ClampToCrease(ref currentPos);

                try
                {
                    if (body.HasFallen || body.HasSlipped)
                    {
                        fallenTimer += _throttleDelta;
                        if (fallenTimer >= FALLEN_RESPAWN_DELAY)
                        {
                            Vector3 resetPos = goalPos;
                            resetPos.z += isRedTeam ? 1.2f : -1.2f;
                            resetPos.y = 0f;

                            Quaternion resetRot = Quaternion.LookRotation(isRedTeam ? Vector3.forward : Vector3.back);
                            body.transform.position = resetPos;
                            body.transform.rotation = resetRot;

                            if (rb != null)
                            {
                                rb.linearVelocity = Vector3.zero;
                                rb.angularVelocity = Vector3.zero;
                            }

                            body.KeepUpright.Balance = 1f;
                            Game.ClearFallen(body);

                            ResetInputs();
                            fallenTimer = 0f;
                            return;
                        }
                    }
                    else
                    {
                        fallenTimer = 0f;
                    }
                }
                catch { }

                bool behindGoalLine = isRedTeam ? (currentPos.z < goalPos.z - 0.5f) : (currentPos.z > goalPos.z + 0.5f);
                bool tooFarFromCrease = Vector3.Distance(currentPos, goalPos) > 5f;
                bool tooFarLateral = Mathf.Abs(currentPos.x - goalPos.x) > 4f;
                bool goalieOutOfPosition = behindGoalLine || tooFarFromCrease || tooFarLateral;

                if (behindGoalLine)
                {
                    stuckBehindNetTimer += _throttleDelta;
                    if (stuckBehindNetTimer >= STUCK_BEHIND_NET_TP_DELAY)
                    {
                        try
                        {
                            Vector3 resetPos = goalPos;
                            resetPos.z += isRedTeam ? 1.2f : -1.2f;
                            resetPos.y = 0f;
                            body.transform.position = resetPos;
                            body.transform.rotation = Quaternion.LookRotation(isRedTeam ? Vector3.forward : Vector3.back);
                            if (rb != null) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                            ResetInputs();
                            stuckBehindNetTimer = 0f;
                        }
                        catch { }
                        return;
                    }
                }
                else
                {
                    stuckBehindNetTimer = 0f;
                }

                if (Vector3.Distance(currentPos, goalPos) > 10f)
                {
                    try
                    {
                        Vector3 resetPos = goalPos;
                        resetPos.z += isRedTeam ? 1.2f : -1.2f;
                        resetPos.y = 0f;
                        body.transform.position = resetPos;
                        body.transform.rotation = Quaternion.LookRotation(isRedTeam ? Vector3.forward : Vector3.back);
                        if (rb != null) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                        ResetInputs();
                    }
                    catch { }
                    return;
                }

                if (goalieOutOfPosition)
                {
                    // StopInput used to be held here. It is a drag on every direction, the
                    // way back included, so it slowed the very return it was sitting next to;
                    // ReturnToCenter brakes whatever is carrying the goalie away by itself.
                    try { playerInput.StopInput.ServerValue = false; } catch { }
                    ResetInputs();
                    ReturnToCenter(currentPos, goalPos, isRedTeam);
                    return;
                }
                else
                {
                    try { playerInput.StopInput.ServerValue = false; } catch { }
                }

                Puck puck = GetClosestPuckSafe(goalPos);

                if (puck == null)
                {
                    noPuckReturnTimer += _throttleDelta;
                    trackedPuck = null;
                    ForgetPuck();

                    if (noPuckReturnTimer > NO_PUCK_RETURN_DELAY)
                    {
                        ResetInputs();
                        float xBias = 0f;
                        if (TryLookAtPuckBehindNet(out Vector3 behindPos))
                        {
                            // Watching the puck behind the net — skip idle fidgeting and cheat that side.
                            xBias = ComputeBehindNetCheat(behindPos);
                        }
                        else
                        {
                            UpdateIdle();
                            if (!isIdling) ResetStickToCenter();
                        }
                        ReturnToCenter(currentPos, goalPos, isRedTeam, xBias);
                    }
                    return;
                }

                noPuckReturnTimer = 0f;
                // Don't ExitIdle() here — it zeros idleTimer every tick a puck exists, so the
                // 3.5s idle threshold never accumulates when the puck is just sitting around
                // (e.g. scattered pucks during warmup). The active-tracking block below calls
                // ExitIdle() itself when we actually start defending.

                if (trackedPuck != puck)
                {
                    trackedPuck = puck;
                    try { lastPuckPos = puck.transform.position; } catch { }
                    puckVelocity = Vector3.zero;
                    ForgetPuck();
                }

                Vector3 puckPos;
                try
                {
                    if (puck == null || puck.gameObject == null || puck.transform == null)
                    {
                        ResetInputs();
                        ResetStickToCenter();
                        ReturnToCenter(currentPos, goalPos, isRedTeam);
                        return;
                    }
                    puckPos = puck.transform.position;
                    // Real elapsed: lastPuckPos was sampled one THROTTLED tick ago (0.04 s
                    // at 50 Hz), so dividing by the nominal 0.033 reported speeds ~21% high.
                    puckVelocity = (puckPos - lastPuckPos) / _throttleDelta;
                    lastPuckPos = puckPos;
                }
                catch
                {
                    ResetInputs();
                    ResetStickToCenter();
                    ReturnToCenter(currentPos, goalPos, isRedTeam);
                    return;
                }

                // What the goalie has had time to take in. Where it stands, where it thinks
                // the shot is going, which way it faces, where it puts the stick and when it
                // pokes are all decided on this, not on the puck's true state; see
                // PerceivePuck. Only the coarse switches (is the puck in the zone, in the
                // crease, behind the net) still go on the truth.
                Vector3 trueVelocity = puckVelocity;
                try { if (puck.Rigidbody != null) trueVelocity = puck.Rigidbody.linearVelocity; } catch { }
                RecordPuck(puckPos, trueVelocity);
                PerceivePuck(puckPos, trueVelocity, out Vector3 seenPos, out Vector3 seenVelocity);

                float puckSpeed = puckVelocity.magnitude;
                float distToGoal = Vector3.Distance(puckPos, goalPos);
                float distToPuck = Vector3.Distance(puckPos, currentPos);

                bool puckHeadingToGoal = isRedTeam ? (puckVelocity.z < -2f) : (puckVelocity.z > 2f);
                float effectiveAggressionRange = puckHeadingToGoal ? aggressionRange * 1.5f : aggressionRange;

                bool puckBehindGoalLine = isRedTeam ? (puckPos.z < goalPos.z) : (puckPos.z > goalPos.z);
                // Centre ice is only world 0 when ArenaOffsetZ is 0, so "in my half" is
                // measured against the midpoint of the two goal lines.
                float centreIceZ = GoalGeometry.CentreIceZ;
                bool puckInZone = isRedTeam ? (puckPos.z < centreIceZ) : (puckPos.z > centreIceZ);
                bool puckInCrease = !puckBehindGoalLine && distToGoal < 3f;

                if (puckBehindGoalLine)
                {
                    ResetInputs();
                    ReturnToCenter(currentPos, goalPos, isRedTeam, ComputeBehindNetCheat(puckPos));
                    // Turn the head to watch the puck behind the net (body stays facing forward).
                    LookAtPuckBehindNet(puckPos, currentPos);
                    return;
                }

                if (!puckInZone || distToGoal >= effectiveAggressionRange)
                {
                    slowPuckTimer = 0f;
                    ResetInputs();
                    float xBias = 0f;
                    if (TryLookAtPuckBehindNet(out Vector3 behindPos))
                    {
                        xBias = ComputeBehindNetCheat(behindPos);
                    }
                    else
                    {
                        UpdateIdle();
                        if (!isIdling) ResetStickToCenter();
                    }
                    ReturnToCenter(currentPos, goalPos, isRedTeam, xBias);
                    return;
                }

                // Where the puck is actually going, as opposed to where it is.
                PuckPath path = PredictPuckPath(seenPos, seenVelocity, puckPos, currentPos);

                // A slow puck is written off after a second so loose pucks lying around the
                // zone don't hold the goalie's attention - but not one that is sliding at the
                // net. Slow is not the same as harmless, and turning away from a soft shot to
                // skate back to the middle is how it ends up in the goal.
                if (puckSpeed < minPuckSpeed && distToPuck > 3f && !path.OnNet)
                {
                    slowPuckTimer += _throttleDelta;
                    if (slowPuckTimer >= SLOW_PUCK_IGNORE_DELAY)
                    {
                        ResetInputs();
                        float xBias = 0f;
                        if (TryLookAtPuckBehindNet(out Vector3 behindPos))
                        {
                            xBias = ComputeBehindNetCheat(behindPos);
                        }
                        else
                        {
                            UpdateIdle();
                            if (!isIdling) ResetStickToCenter();
                        }
                        ReturnToCenter(currentPos, goalPos, isRedTeam, xBias);
                        return;
                    }
                }
                else
                {
                    slowPuckTimer = 0f;
                }

                if (puckInZone && distToGoal < effectiveAggressionRange)
                {
                    ExitIdle();
                    StopLookingAtPuckBehind(); // active threat in front — eyes forward
                    Vector3 interceptPos;
                    float comeOutDistance = Mathf.Clamp(2.5f - (distToGoal * 0.1f), 1.0f, 2.5f);

                    if (distToPuck < 0.45f)
                    {
                        Vector3 forward = body.transform.forward;
                        interceptPos = currentPos + forward * 0.15f;
                        interceptPos.y = currentPos.y;
                    }
                    else
                    {
                        Vector3 goalCenter = new Vector3(goalPos.x, 0f, goalPos.z);
                        Vector3 puckToGoal = goalCenter - seenPos;
                        puckToGoal.y = 0;
                        float puckToGoalDist = puckToGoal.magnitude;
                        if (puckToGoalDist < 0.1f) puckToGoalDist = 0.1f;

                        float ratio = Mathf.Clamp01(comeOutDistance / puckToGoalDist);
                        Vector3 interceptOnLine = Vector3.Lerp(goalCenter, seenPos, ratio);
                        float comeOutZ = isRedTeam ? (goalPos.z + comeOutDistance) : (goalPos.z - comeOutDistance);
                        interceptPos = new Vector3(interceptOnLine.x, 0, comeOutZ);

                        // The line above is the ANGLE: it stands the goalie between the puck
                        // and the middle of the net, which is right for a puck somebody is
                        // carrying and wrong for one already on its way. A shot aimed inside
                        // a post crosses the goalie's depth well off that line, and the angle
                        // only catches up once the puck is level with the goalie - too late
                        // even for a soft one. So as the puck gets near, move onto its path.
                        if (path.OnNet)
                        {
                            float trust = Mathf.Clamp01((PathTrustHorizon - path.TimeToGoalie) / PathTrustRamp);
                            interceptPos.x = Mathf.Lerp(interceptPos.x, path.CrossX, trust);
                        }
                    }

                    interceptPos.x = Mathf.Clamp(interceptPos.x, goalPos.x - goalWidth, goalPos.x + goalWidth);

                    float minZ, maxZ;
                    if (isRedTeam) { minZ = goalPos.z; maxZ = goalPos.z + 3f; }
                    else { minZ = goalPos.z - 3f; maxZ = goalPos.z; }
                    interceptPos.z = Mathf.Clamp(interceptPos.z, minZ, maxZ);

                    Vector3 toIntercept = interceptPos - currentPos;
                    toIntercept.y = 0;

                    float lateralX = toIntercept.x;
                    bool isPostDashStand = (Time.time - lastDashTime) < postDashStandDuration;
                    bool isSliding = false;
                    try { isSliding = body.IsSliding; } catch { }

                    // A dash is a fixed 6 m/s kick, good for getting across the crease and far
                    // too coarse for the last half metre: fired at a small error it carried
                    // the goalie clean past the puck's line, and with a slow shot there was
                    // time to watch it happen. Small corrections are now steered (SteerLateral)
                    // and the dash is kept for real distance - or for a shot that will arrive
                    // before a shuffle could get there, where being early matters more than
                    // being exact.
                    bool urgent = path.OnNet &&
                                  path.TimeToGoalie < Mathf.Abs(lateralX) / ShuffleCruiseSpeed + 0.15f;

                    try { playerInput.StopInput.ServerValue = false; } catch { }

                    if (distToPuck < butterflyDistance)
                    {
                        if (!resetScheduled && distToPuck < 2.0f)
                        {
                            resetScheduled = true;
                            StartCoroutine(ResetAfterSave());
                        }

                        bool needsCrabDash = Mathf.Abs(lateralX) > (urgent ? 0.3f : 0.6f);

                        // The stand between dashes lifts the pads off the ice for a tenth of
                        // a second. Not with a puck sliding in underneath.
                        bool lowAndClose = puckPos.y < 0.35f && distToPuck < 5f;

                        if (needsCrabDash && isPostDashStand && !lowAndClose)
                        {
                            try { playerInput.SlideInput.ServerValue = false; } catch { }
                            try { playerInput.StopInput.ServerValue = true; } catch { }
                        }
                        else
                        {
                            try { playerInput.SlideInput.ServerValue = true; } catch { return; }
                            if (needsCrabDash && isSliding && Time.time - lastDashTime > dashCooldown)
                                TryDashLateral(lateralX);
                        }

                        // Standing mode leaves its last forward/back order in MoveInput. It is
                        // ignored while sliding, but every moment the goalie is NOT sliding in
                        // here - the stand between dashes, a jump at a high puck - it was acted
                        // on, and the goalie walked a little further out each time.
                        try { playerInput.MoveInput.ServerValue = Vector2.zero; } catch { }

                        SteerLateral(lateralX);

                        // Down in the butterfly there is no skating forward or back, so the
                        // goalie holds whatever depth it has - as long as that is inside the
                        // band it is meant to play in. Outside it, or drifting, it is eased back.
                        float inward = isRedTeam ? 1f : -1f;
                        float depthNow = (currentPos.z - goalPos.z) * inward;
                        float depthWanted = Mathf.Clamp(depthNow, ButterflyMinDepth, comeOutDistance + 0.3f);
                        SteerDepth((depthWanted - depthNow) * inward, ButterflyDepthSpeed);
                    }
                    else
                    {
                        // Standing mode
                        try
                        {
                            playerInput.LateralLeftInput.ServerValue = false;
                            playerInput.LateralRightInput.ServerValue = false;
                        }
                        catch { return; }

                        bool needsCrabDash = Mathf.Abs(lateralX) > (urgent ? 0.5f : 1.0f);

                        if (needsCrabDash && !isPostDashStand)
                        {
                            try { playerInput.SlideInput.ServerValue = true; } catch { return; }
                            if (isSliding && Time.time - lastDashTime > dashCooldown)
                                TryDashLateral(lateralX);
                        }
                        else
                        {
                            try { playerInput.SlideInput.ServerValue = false; } catch { }
                            if (isPostDashStand)
                                try { playerInput.StopInput.ServerValue = true; } catch { }
                        }

                        SteerLateral(lateralX);

                        if (!isSliding && Mathf.Abs(toIntercept.z) > 0.1f)
                        {
                            try
                            {
                                if (toIntercept.z > 0.1f)
                                    playerInput.MoveInput.ServerValue = isRedTeam ? new Vector2(0f, 1f) : new Vector2(0f, -1f);
                                else if (toIntercept.z < -0.1f)
                                    playerInput.MoveInput.ServerValue = isRedTeam ? new Vector2(0f, -1f) : new Vector2(0f, 1f);
                            }
                            catch { return; }
                        }
                        else if (!isSliding)
                        {
                            try { playerInput.MoveInput.ServerValue = Vector2.zero; } catch { }
                        }
                    }

                    if (isSweeping)
                        UpdateStickSweep(seenPos);
                    else
                        UpdateStickToTrackPuck(seenPos);

                    float effectivePokeDistance = pokeDistance + (puckSpeed * 0.1f);
                    float seenDistToPuck = Vector3.Distance(seenPos, currentPos);
                    if (distToPuck < effectivePokeDistance && seenDistToPuck < effectivePokeDistance &&
                        Time.time - lastPokeTime > stickSweepDuration + PokeRest)
                    {
                        if (IsPuckDangerous(puckPos))
                        {
                            // Opposing player is right on the puck — sweep it away from danger.
                            TryPoke(puckPos, currentPos);
                            lastPokeTime = Time.time;
                        }
                        else if (distToPuck < 1.5f && puckSpeed < 4f)
                        {
                            // Safe AND puck is essentially under control — outlet pass to a teammate.
                            TryPassPuck(puckPos, currentPos);
                            lastPokeTime = Time.time;
                        }
                        // Otherwise: don't sweep. Let UpdateStickToTrackPuck keep the stick
                        // pointed at the incoming puck so the goalie intercepts on contact
                        // instead of flailing at every long shot.
                    }

                    if (puckPos.y > jumpHeight && distToPuck < 6f && puckHeadingToGoal &&
                        Time.time - lastJumpTime > jumpCooldown)
                    {
                        try
                        {
                            playerInput.SlideInput.ServerValue = false;
                            if (!isSliding)
                            {
                                playerInput.JumpInput.ServerValue += 1;
                                lastJumpTime = Time.time;
                            }
                        }
                        catch { }
                    }

                    // Face toward puck (in-crease) or angle toward puck from the goal line.
                    try
                    {
                        Vector3 toPuck = seenPos - currentPos;
                        toPuck.y = 0;

                        if (puckInCrease && toPuck.sqrMagnitude > 0.01f)
                        {
                            // Square up to a puck in the crease, but only so far. Turning all
                            // the way to a puck beside the post left the goalie side-on to the
                            // ice, and a dash - which goes along the body's own right - then
                            // ran up or down the rink instead of across the net.
                            Vector3 neutralDir = isRedTeam ? Vector3.forward : Vector3.back;
                            float yaw = Vector3.SignedAngle(neutralDir, toPuck.normalized, Vector3.up);
                            yaw = Mathf.Clamp(yaw, -MaxCreaseFacingYaw, MaxCreaseFacingYaw);
                            Quaternion targetRot = Quaternion.LookRotation(Quaternion.AngleAxis(yaw, Vector3.up) * neutralDir);
                            body.transform.rotation = Quaternion.Slerp(body.transform.rotation, targetRot, 0.08f);
                        }
                        else if (toPuck.sqrMagnitude > 0.01f)
                        {
                            Vector3 forwardDir = isRedTeam ? Vector3.forward : Vector3.back;
                            Vector3 toPuckFromGoal = seenPos - goalPos;
                            toPuckFromGoal.y = 0;
                            float angleTowardPuck = Vector3.SignedAngle(forwardDir, toPuckFromGoal.normalized, Vector3.up);
                            angleTowardPuck = Mathf.Clamp(angleTowardPuck, -45f, 45f);
                            Quaternion targetRot = Quaternion.Euler(0, isRedTeam ? angleTowardPuck : (180f + angleTowardPuck), 0);
                            body.transform.rotation = Quaternion.Slerp(body.transform.rotation, targetRot, 0.05f);
                        }
                    }
                    catch { }
                }
                else
                {
                    ResetInputs();
                    float xBias = 0f;
                    if (TryLookAtPuckBehindNet(out Vector3 behindPos))
                    {
                        xBias = ComputeBehindNetCheat(behindPos);
                    }
                    else
                    {
                        UpdateIdle();
                        if (!isIdling) ResetStickToCenter();
                    }
                    ReturnToCenter(currentPos, goalPos, isRedTeam, xBias);
                }
            }
            catch
            {
                // Swallow per-tick exceptions; we want the AI to recover rather than spam logs.
            }
        }

        private void ResetInputs()
        {
            if (playerInput == null) return;
            try
            {
                playerInput.SlideInput.ServerValue = false;
                playerInput.LateralLeftInput.ServerValue = false;
                playerInput.LateralRightInput.ServerValue = false;
                playerInput.DashLeftInput.ServerValue = 0;
                playerInput.DashRightInput.ServerValue = 0;
                playerInput.MoveInput.ServerValue = Vector2.zero;
            }
            catch { }
        }

        private void TryPoke(Vector3 puckPos, Vector3 currentPos)
        {
            if (playerInput == null || body == null) return;
            try
            {
                Vector3 toPuck = puckPos - currentPos;
                float angle = Vector3.SignedAngle(body.transform.forward, toPuck, Vector3.up);
                if (!isSweeping)
                {
                    isSweeping = true;
                    stickSweepTime = 0f;
                    sweepDirection = angle > 0 ? 1f : -1f;
                    // As long as the swing takes at the speed the stick is allowed: out, through
                    // the puck and back is 2 * pi * SweepHalfArc of travel at its quickest point.
                    stickSweepDuration = Mathf.Clamp(6.3f * SweepHalfArc / StickSpeed, 0.15f, 1.0f);
                }
            }
            catch { }
        }

        private void UpdateStickSweep(Vector3 puckPos)
        {
            if (!isSweeping || playerInput == null || body == null) return;
            try
            {
                // Real elapsed, not fixedDeltaTime: UpdateStickSweep is called from the
                // throttled block, which runs roughly every other fixed step, so accruing
                // 0.02 per 0.04 s made the sweep span twice its length in wall clock and
                // suppressed puck tracking for twice as long after every poke.
                stickSweepTime += _throttleDelta;
                float progress = stickSweepTime / stickSweepDuration;

                // The sweep swings ACROSS THE PUCK: it starts to one side of it, passes
                // through it and comes back. It used to swing 45 degrees either side of
                // straight ahead whatever the puck's bearing, at a fixed reach, so a puck
                // that was off to one side or close in was simply not where the blade went.
                float sweepProgress = Mathf.Sin(progress * Mathf.PI);
                float swing = sweepDirection * (SweepHalfArc - sweepProgress * 2f * SweepHalfArc);

                Vector2 aim = StickAnglesFor(puckPos);
                float yaw = Mathf.Clamp(aim.y + swing, -90f, 90f);

                MoveStickToward(new Vector2(StickPitchFor(puckPos.y, aim.x), yaw));
                if (progress >= 1f) isSweeping = false;
            }
            catch { }
        }

        private void UpdateStickToTrackPuck(Vector3 puckPos)
        {
            if (playerInput == null || body == null) return;
            try
            {
                Vector2 aim = StickAnglesFor(puckPos);
                MoveStickToward(new Vector2(StickPitchFor(puckPos.y, aim.x), aim.y));
            }
            catch { }
        }

        /// <summary>The config's stick speed, in degrees per second.</summary>
        private static float StickSpeed => Mathf.Clamp(ConfigManager.Config.GoalieAIStickSpeed, 30f, 2000f);

        /// <summary>The config's reaction time, in seconds.</summary>
        private static float ReactionTime => Mathf.Clamp(ConfigManager.Config.GoalieAIReactionTime, 0f, 0.6f);

        /// <summary>
        /// Swing the stick toward an aim (x pitch, y yaw) no faster than StickSpeed.
        ///
        /// The aim used to be written straight to the input, and now that the aim is exact
        /// that made the stick exact too: on the puck the tick it moved, every tick. An arm
        /// takes time to get somewhere. It starts from whatever the input holds, so it picks
        /// up cleanly from an idle fidget or a celebration, which write the input themselves.
        /// </summary>
        private void MoveStickToward(Vector2 aim)
        {
            Vector2 current = playerInput.StickRaycastOriginAngleInput.ServerValue;
            playerInput.StickRaycastOriginAngleInput.ServerValue =
                Vector2.MoveTowards(current, aim, StickSpeed * _throttleDelta);
        }

        // ------------------------------------------------------------------
        // Perception
        //
        // The goalie does not get to act on the puck's true state. It acts on the puck as it
        // was ReactionTime ago, carried forward at the speed it had THEN. A puck that keeps
        // doing what it was doing is therefore seen exactly where it is - there is no lag in
        // following a shot down the ice, or a skater in a straight line - and anything new
        // (the shot leaving the stick, the cut back on a deke, a deflection) is not seen until
        // the reaction time has passed. Which is also what makes a deke work: for that long,
        // the goalie is still playing the move the shooter has already abandoned.
        // ------------------------------------------------------------------
        private const int PerceptionSamples = 32;   // 1.28 s at 25 ticks/s, twice the longest delay
        private const float PerceptionGap = 0.2f;   // looks further apart than this are not one watch
        private readonly float[] _seenTimes = new float[PerceptionSamples];
        private readonly Vector3[] _seenPositions = new Vector3[PerceptionSamples];
        private readonly Vector3[] _seenVelocities = new Vector3[PerceptionSamples];
        private int _seenHead = -1;
        private int _seenCount;

        private void ForgetPuck()
        {
            _seenHead = -1;
            _seenCount = 0;
        }

        private void RecordPuck(Vector3 position, Vector3 velocity)
        {
            _seenHead = (_seenHead + 1) % PerceptionSamples;
            _seenTimes[_seenHead] = Time.time;
            _seenPositions[_seenHead] = position;
            _seenVelocities[_seenHead] = velocity;
            if (_seenCount < PerceptionSamples) _seenCount++;
        }

        private void PerceivePuck(Vector3 truePosition, Vector3 trueVelocity, out Vector3 position, out Vector3 velocity)
        {
            position = truePosition;
            velocity = trueVelocity;

            float delay = ReactionTime;
            if (delay <= 0.001f || _seenCount == 0) return;

            // Newest to oldest: the latest look that is at least `delay` old. A puck that has
            // not been watched that long yet is judged on the first look there was of it.
            float cutoff = Time.time - delay;
            int found = _seenHead;
            for (int i = 0; i < _seenCount; i++)
            {
                int sample = (_seenHead - i + PerceptionSamples) % PerceptionSamples;

                // Looks stop while the goalie is busy with something else (a celebration, a
                // puck behind the net). One from before such a gap says nothing about now,
                // and carried forward over seconds it would put the puck in the stands: the
                // first look after the gap is the first look.
                if (_seenTimes[sample] < cutoff - PerceptionGap) break;

                found = sample;
                if (_seenTimes[sample] <= cutoff) break;
            }

            float age = Time.time - _seenTimes[found];
            velocity = _seenVelocities[found];
            position = _seenPositions[found] + velocity * age;

            // Height is taken as it is: carrying a rising puck forward in a straight line
            // puts it through the roof, and a falling one through the ice.
            position.y = truePosition.y;
        }

        /// <summary>
        /// The stick aim - x is pitch (positive is down), y is yaw - that puts the blade on a
        /// point ON THE ICE.
        ///
        /// The game does not put the blade where the aim ray meets the ice. It takes the far
        /// end of a StickReach-long ray and drops that onto the surface (StickPositioner's
        /// ShootRaycast), so the blade lands StickReach * cos(pitch) out from the ray's origin
        /// and the PITCH is what sets how far away it is. A flat 35 degrees - what this used
        /// to send for every puck on the ice - parks it about two metres out no matter where
        /// the puck is, which is why a puck sliding in close passed inside the blade
        /// untouched. Steeper brings it in; nothing shallower than 35 is asked for, because
        /// past that the ray stops reaching the ice at all and the blade hangs in the air.
        ///
        /// Measured from the ray's real origin, which sits off to the stick-hand side of the
        /// body rather than at its centre - at close range that offset is most of the angle.
        /// </summary>
        private Vector2 StickAnglesFor(Vector3 point)
        {
            Vector3 origin = body.transform.position + Vector3.up * 1.2f;
            Quaternion frame = body.transform.rotation;
            try
            {
                StickPositioner positioner = controlledPlayer != null ? controlledPlayer.StickPositioner : null;
                if (positioner != null)
                {
                    origin = positioner.RaycastOriginPosition;
                    frame = positioner.transform.rotation;
                }
            }
            catch { }

            Vector3 toPoint = point - origin;
            Vector3 local = Quaternion.Inverse(frame) * toPoint;

            float yaw = (local.x * local.x + local.z * local.z) > 0.000001f
                ? Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg
                : 0f;
            yaw = Mathf.Clamp(yaw, -90f, 90f);

            // Distance along the ice, whichever way the body happens to be leaning.
            float flat = Mathf.Sqrt(toPoint.x * toPoint.x + toPoint.z * toPoint.z);

            float pitch = Mathf.Acos(Mathf.Clamp(flat / StickReach, StickNearestCos, StickFarthestCos)) * Mathf.Rad2Deg;
            return new Vector2(pitch, yaw);
        }

        /// <summary>
        /// Stick pitch for a puck at <paramref name="puckHeight"/>: on the ice it is
        /// <paramref name="icePitch"/> (see StickAnglesFor), and it lifts toward -20 as the
        /// puck rises, as it always did.
        /// </summary>
        private static float StickPitchFor(float puckHeight, float icePitch)
        {
            if (puckHeight < 0.1f) return icePitch;
            if (puckHeight > 1.5f) return -20f;

            // Off the ice the reach no longer matters, so the base eases back to the old
            // flat 35 over the first 30 cm and the rest is the curve it always followed.
            float basePitch = Mathf.Lerp(icePitch, 35f, Mathf.Clamp01((puckHeight - 0.1f) / 0.3f));
            return Mathf.Lerp(basePitch, -20f, puckHeight / 1.5f);
        }

        private void ResetStickToCenter()
        {
            if (playerInput == null) return;
            try { MoveStickToward(new Vector2(30f, 0f)); } catch { }
        }

        /// <summary>
        /// Turn the head to track a puck behind the net. Body keeps facing forward (handled by
        /// ReturnToCenter); only the look angle moves. Recomputes every tick so as the body
        /// slerps back to neutral, the head stays locked on the puck's world position.
        /// LookAngleInput: x = pitch (positive looks down), y = yaw (positive looks right).
        /// </summary>
        private void LookAtPuckBehindNet(Vector3 puckPos, Vector3 currentPos)
        {
            if (playerInput == null || body == null) return;
            try
            {
                Vector3 toPuck = puckPos - currentPos;
                Vector3 toPuckFlat = new Vector3(toPuck.x, 0f, toPuck.z);
                if (toPuckFlat.sqrMagnitude < 0.0001f) return;

                // Horizontal yaw: signed angle from body forward to the puck direction.
                float yaw = Vector3.SignedAngle(body.transform.forward, toPuckFlat.normalized, Vector3.up);
                yaw = Mathf.Clamp(yaw, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);

                // Vertical pitch: positive = looking down. Puck on the ice is below eye level,
                // so the geometric angle (negative in math convention) is flipped to positive.
                const float eyeHeight = 1.5f;
                float vertDelta = puckPos.y - (currentPos.y + eyeHeight);
                float horizDist = Mathf.Max(toPuckFlat.magnitude, 0.1f);
                float pitch = -Mathf.Atan2(vertDelta, horizDist) * Mathf.Rad2Deg;
                pitch = Mathf.Clamp(pitch, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);

                playerInput.LookInput.ServerValue = true;
                playerInput.LookAngleInput.ServerValue = new Vector2(pitch, yaw);
                SendLookInput(true);
                short compX = NetworkUtils.CompressFloatToShort(pitch, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                short compY = NetworkUtils.CompressFloatToShort(yaw, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                SendLookAngle(compX, compY);
                isLookingAtPuckBehind = true;

                // Stick to the puck's side — yaw is already the body-relative angle to the puck.
                // Clamp tighter than the head (the stick physically can't rotate as far around
                // the body) and aim slightly downward since the puck is on the ice behind the net.
                float stickYaw = Mathf.Clamp(yaw, -85f, 85f);
                MoveStickToward(new Vector2(35f, stickYaw));
            }
            catch { }
        }

        private void StopLookingAtPuckBehind()
        {
            if (!isLookingAtPuckBehind) return;
            isLookingAtPuckBehind = false;
            try
            {
                playerInput.LookInput.ServerValue = false;
                SendLookInput(false);
            }
            catch { }
        }

        /// <summary>
        /// Search specifically for the closest puck BEHIND the goal line (the primary puck
        /// selector skips these because they're not threats). Limited to ~8m so the goalie
        /// doesn't twist its head trying to look at a puck on the far side of the rink.
        /// </summary>
        private Puck GetClosestPuckBehindNet(Vector3 gPos)
        {
            try
            {
                var puckManager = Game.Pucks;
                if (puckManager == null) return null;
                var pucks = puckManager.GetPucks(false);
                if (pucks == null || pucks.Count == 0) return null;

                Puck closest = null;

                // Squared throughout: the 8 m cut-off and the closest-so-far comparison both
                // order the same way under a square, so the root Vector3.Distance was taking
                // for every puck on the ice, on every tick, on every goalie, bought nothing.
                const float rangeSqr = 8f * 8f;
                float closestSqr = float.MaxValue;

                foreach (var puck in pucks)
                {
                    if (puck == null) continue;
                    try
                    {
                        if (puck.gameObject == null || puck.transform == null) continue;
                        if (puck.IsReplay) continue;
                        if (MaxPracticePlugin.IsPropPuck(puck)) continue;
                        Vector3 pp = puck.transform.position;
                        bool isBehind = isRedTeam ? (pp.z < gPos.z) : (pp.z > gPos.z);
                        if (!isBehind) continue;
                        float distSqr = (gPos - pp).sqrMagnitude;
                        if (distSqr > rangeSqr) continue;
                        if (distSqr < closestSqr) { closestSqr = distSqr; closest = puck; }
                    }
                    catch { continue; }
                }
                return closest;
            }
            catch { return null; }
        }

        /// <summary>
        /// Helper for idle/no-threat paths: if a puck exists behind the net, turn the head to
        /// watch it and return true (with the puck's world position via out param so callers
        /// can also bias the body toward that side). Otherwise reset any active behind-net
        /// look and return false.
        /// </summary>
        private bool TryLookAtPuckBehindNet(out Vector3 puckPosOut)
        {
            puckPosOut = Vector3.zero;
            if (body == null || body.transform == null) return false;
            Puck behind = GetClosestPuckBehindNet(goalPos);
            if (behind == null || behind.transform == null)
            {
                StopLookingAtPuckBehind();
                return false;
            }
            puckPosOut = behind.transform.position;
            LookAtPuckBehindNet(puckPosOut, body.transform.position);
            return true;
        }

        /// <summary>
        /// Compute a lateral bias toward the puck behind the net, as an offset from the net's
        /// own centre. 40% of the puck's offset from that centre, clamped to ±1.0m so the
        /// goalie still stays inside the goal width (~1.5m half-width) without exposing the
        /// far post.
        /// </summary>
        private float ComputeBehindNetCheat(Vector3 puckPos)
        {
            return Mathf.Clamp((puckPos.x - goalPos.x) * 0.4f, -1.0f, 1.0f);
        }

        /// <summary>
        /// Keep the goalie in its crease, unconditionally: on the centre-ice side of its own
        /// goal line, no further out than LeashDepth and no wider than LeashLateral.
        ///
        /// Written to the transform rather than to the inputs so it holds no matter what put
        /// the goalie there, and the velocity carrying it out is dropped so it doesn't simply
        /// re-cross on the next tick. currentPos is corrected in place so the rest of the
        /// tick reasons about where the goalie now is.
        ///
        /// The box is wider than anything the goalie is ever sent to - the furthest target is
        /// 2.5 m out and 1.5 m off centre - so it is never the reason a save is missed. It is
        /// there for everything that is not a target: a dash taken at an angle, a shove, a
        /// routine that was left running.
        ///
        /// Behind the goal line is put right at once, as before. Past the leash, a goalie
        /// that has only just crossed is held at the edge; one that is already well outside -
        /// it can come out of an intermission routine anywhere on the ice - is reeled in over
        /// a few ticks rather than blinked back.
        /// </summary>
        private const float FrontClampMargin = 0.05f;
        private const float LeashDepth = 3.0f;
        private const float LeashLateral = 2.25f;
        private const float LeashSnapSlack = 0.5f;
        private const float LeashReelSpeed = 8f;

        private void ClampToCrease(ref Vector3 currentPos)
        {
            try
            {
                if (body == null || body.transform == null) return;
                // Never clamp against an unresolved goal line: pinning the goalie to a plane
                // near world 0 would park it at centre ice, which is far worse than the
                // out-of-position drift this is here to prevent.
                if (Mathf.Abs(goalPos.z) < GoalGeometry.MinGoalLineZ) return;

                float inward = isRedTeam ? 1f : -1f; // toward centre ice
                float depth = (currentPos.z - goalPos.z) * inward;
                float lateral = currentPos.x - goalPos.x;

                bool behindLine = depth < FrontClampMargin;
                bool tooDeep = depth > LeashDepth;
                bool tooWide = Mathf.Abs(lateral) > LeashLateral;
                if (!behindLine && !tooDeep && !tooWide) return;

                Vector3 corrected = currentPos;
                if (behindLine) corrected.z = goalPos.z + inward * FrontClampMargin;

                if (tooDeep || tooWide)
                {
                    Vector3 edge = corrected;
                    if (tooDeep) edge.z = goalPos.z + inward * LeashDepth;
                    if (tooWide) edge.x = goalPos.x + Mathf.Sign(lateral) * LeashLateral;

                    float excess = Vector3.Distance(corrected, edge);
                    corrected = excess <= LeashSnapSlack
                        ? edge
                        : Vector3.MoveTowards(corrected, edge, LeashReelSpeed * _throttleDelta);
                }

                currentPos = corrected;
                body.transform.position = corrected;

                if (rb != null)
                {
                    rb.position = corrected;

                    Vector3 velocity = rb.linearVelocity;
                    bool changed = false;
                    if (behindLine && velocity.z * inward < 0f) { velocity.z = 0f; changed = true; }
                    if (tooDeep && velocity.z * inward > 0f) { velocity.z = 0f; changed = true; }
                    if (tooWide && velocity.x * lateral > 0f) { velocity.x = 0f; changed = true; }
                    if (changed) rb.linearVelocity = velocity;
                }
            }
            catch { }
        }

        /// <summary>
        /// Dash toward a world-space lateral target (positive is +X). Returns false, without
        /// dashing, when the body is turned too far for a dash to help.
        ///
        /// A dash is an impulse along the body's OWN right. Left and right used to be picked
        /// from the team alone, which is only correct for a goalie facing straight up the
        /// ice - and the goalie turns to face the puck. Turned, the same call sent it
        /// diagonally out of the crease, or straight up ice when it was side-on, while the
        /// error it was dashing at never shrank, so it dashed again.
        /// </summary>
        private bool TryDashLateral(float worldLateral)
        {
            if (body == null || body.transform == null) return false;
            try
            {
                float along = body.transform.right.x;       // how much of a right-dash is +X
                if (Mathf.Abs(along) < 0.5f) return false;  // turned past 60 degrees

                bool dashRight = (worldLateral > 0f) == (along > 0f);
                if (dashRight) Game.DashRight(body); else Game.DashLeft(body);
                lastDashTime = Time.time;
                return true;
            }
            catch { return false; }
        }

        // Lateral steering. The gain turns an error into a speed (0.3 m off -> 1.8 m/s); the
        // shuffle will only ever supply ShuffleSpeed of that by itself, and anything faster
        // has to come from a dash. ShuffleCruiseSpeed is what a shuffle actually averages
        // against the goalie's own damping, used to judge whether one can get there in time.
        private const float ShuffleGain = 6f;
        private const float ShuffleSpeed = 2.4f;
        private const float ShuffleCruiseSpeed = 1.5f;
        private const float SteerRate = 12.8f;          // 0.4 of the way per 0.04 s tick

        // How far out the trajectory of an incoming puck is believed. Beyond the horizon the
        // goalie plays the angle; inside the last half second it stands on the puck's path.
        private const float PathTrustHorizon = 1.5f;
        private const float PathTrustRamp = 1.0f;
        private const float PathMaxSeconds = 4f;
        private const float PathNetMargin = 0.6f;

        private const float ButterflyMinDepth = 0.6f;
        private const float ButterflyDepthSpeed = 1.5f;
        private const float MaxCreaseFacingYaw = 55f;

        // StickPositioner.maximumReach, and the cosines of the steepest (80) and shallowest
        // (35) pitch the blade is asked to take. See StickAnglesFor.
        private const float StickReach = 2.5f;
        private const float StickNearestCos = 0.174f;
        private const float StickFarthestCos = 0.819f;
        private const float SweepHalfArc = 25f;
        private const float PokeRest = 0.3f;        // between the end of one poke and the next

        /// <summary>
        /// Close a lateral (world X) error by steering the body's velocity: speed up to a
        /// shuffle when it is too slow, and brake when it is going faster than the distance
        /// left can absorb - which is what stops a dash sailing past its target. It replaces
        /// the old overshoot flag, which could only hold the brake on and wait.
        /// </summary>
        private void SteerLateral(float lateralError)
        {
            if (rb == null || rb.isKinematic) return;
            try
            {
                Vector3 velocity = rb.linearVelocity;
                float desired = Mathf.Abs(lateralError) < 0.04f ? 0f : lateralError * ShuffleGain;

                float target;
                bool rightWay = velocity.x * desired > 0f;
                if (rightWay && Mathf.Abs(velocity.x) > Mathf.Abs(desired))
                {
                    target = desired;   // too fast for what is left: brake onto the curve
                }
                else
                {
                    target = Mathf.Clamp(desired, -ShuffleSpeed, ShuffleSpeed);
                    // Already quicker than a shuffle and still not too quick: that is a dash
                    // doing its job. Leave it alone.
                    if (rightWay && Mathf.Abs(velocity.x) >= Mathf.Abs(target)) return;
                }

                velocity.x = Mathf.Lerp(velocity.x, target, 1f - Mathf.Exp(-SteerRate * _throttleDelta));
                rb.linearVelocity = velocity;
            }
            catch { }
        }

        /// <summary>
        /// The same idea along the rink (world Z), with a speed cap: with no error it simply
        /// bleeds off whatever is carrying the goalie in or out.
        /// </summary>
        private void SteerDepth(float depthError, float maxSpeed)
        {
            if (rb == null || rb.isKinematic) return;
            try
            {
                Vector3 velocity = rb.linearVelocity;
                float target = Mathf.Clamp(depthError * 3f, -maxSpeed, maxSpeed);
                velocity.z = Mathf.Lerp(velocity.z, target, 1f - Mathf.Exp(-SteerRate * _throttleDelta));
                rb.linearVelocity = velocity;
            }
            catch { }
        }

        /// <summary>Where an incoming puck is headed. See PredictPuckPath.</summary>
        private struct PuckPath
        {
            /// <summary>It will cross the goal line between the posts (or near enough), soon.</summary>
            public bool OnNet;
            /// <summary>Seconds until it is level with the goalie. 0 once it is past.</summary>
            public float TimeToGoalie;
            /// <summary>World X at which it will be level with the goalie.</summary>
            public float CrossX;
        }

        /// <summary>
        /// Run the puck's velocity forward to the goal line. Straight-line and flat: the ice
        /// barely slows a puck over the second or two this looks ahead, and a lofted shot
        /// keeps its heading while it is in the air. Given the puck as the goalie SEES it
        /// (PerceivePuck), so a shot is not read until the reaction time after it is taken.
        /// </summary>
        private PuckPath PredictPuckPath(Vector3 puckPos, Vector3 velocity, Vector3 truePuckPos, Vector3 currentPos)
        {
            PuckPath path = default;
            path.TimeToGoalie = float.PositiveInfinity;
            path.CrossX = puckPos.x;

            float inward = isRedTeam ? 1f : -1f;
            float closing = -velocity.z * inward;           // speed toward the goal line
            if (closing < 0.3f) return path;

            float puckDepth = (puckPos.z - goalPos.z) * inward;
            if (puckDepth <= 0f) return path;

            float timeToLine = puckDepth / closing;
            if (timeToLine > PathMaxSeconds) return path;

            float xAtLine = puckPos.x + velocity.x * timeToLine;
            if (Mathf.Abs(xAtLine - goalPos.x) > goalWidth + PathNetMargin) return path;

            float goalieDepth = (currentPos.z - goalPos.z) * inward;
            float timeToGoalie = Mathf.Max(0f, (puckDepth - goalieDepth) / closing);

            float drift = velocity.x * timeToGoalie;

            // A puck on somebody's stick goes where the stick goes next, not where it is
            // going now, and running a deke forward in a straight line is how a goalie gets
            // sent the wrong way. Lean into it a little; keep the real anticipation for a
            // puck that has been let go.
            if (IsPuckOnAStick(truePuckPos)) drift = Mathf.Clamp(drift, -CarriedLeadMax, CarriedLeadMax);

            path.OnNet = true;
            path.TimeToGoalie = timeToGoalie;
            path.CrossX = puckPos.x + drift;
            return path;
        }

        private const float CarriedLeadMax = 0.3f;
        private const float StickCarryRange = 1.0f;

        /// <summary>True when any other player's stick blade is on, or right next to, the puck.</summary>
        private bool IsPuckOnAStick(Vector3 puckPos)
        {
            try
            {
                var pm = Game.Players;
                if (pm == null) return false;
                var players = pm.GetSpawnedPlayers(false);
                if (players == null) return false;

                for (int i = 0; i < players.Count; i++)
                {
                    Player p = players[i];
                    if (p == null || p == controlledPlayer) continue;
                    try
                    {
                        if (p.IsReplay || p.Stick == null) continue;
                        Vector3 blade = p.Stick.BladeHandlePosition;
                        float dx = blade.x - puckPos.x;
                        float dz = blade.z - puckPos.z;
                        if (dx * dx + dz * dz < StickCarryRange * StickCarryRange) return true;
                    }
                    catch { continue; }
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// True once the game is no longer in its intermission phase. A missing GameManager
        /// is not treated as "over": there is nothing to defend without one.
        /// </summary>
        private static bool IntermissionIsOver()
        {
            try
            {
                var gm = Game.GameManager;
                return gm != null && gm.Phase != GamePhase.Intermission;
            }
            catch { return false; }
        }

        private const float ReturnDepthFirst = 0.75f;
        private const float ReturnDashDistance = 0.9f;
        private const float ReturnSpeed = 3f;

        private void ReturnToCenter(Vector3 currentPos, Vector3 gPos, bool redTeam, float xBias = 0f)
        {
            if (playerInput == null || rb == null || body == null) return;
            try
            {
                Vector3 targetCenter = gPos;
                targetCenter.z += redTeam ? 1.2f : -1.2f;
                // xBias is an offset from the net's own centre, not a world X: on a rink with
                // an ArenaOffsetX the net doesn't sit on world 0.
                targetCenter.x = gPos.x + xBias; // 0 = centered, ±ish = cheat toward a side

                Vector3 toCenter = targetCenter - currentPos;
                toCenter.y = 0;

                float lateralDist = toCenter.x;
                float forwardDist = Mathf.Abs(toCenter.z);

                bool isSliding = false;
                try { isSliding = body.IsSliding; } catch { }

                bool isPostDashStand = (Time.time - lastDashTime) < postDashStandDuration;

                // Depth first. Any lateral error over half a metre used to mean "drop and
                // dash", and a sliding goalie cannot skate forward or back - so one that was
                // both out of the net AND off to one side dashed from side to side out there
                // and never came home. Well out of position it now stays on its feet and
                // skates back; the dash is for getting across the crease once it is in it.
                bool wayOut = forwardDist > ReturnDepthFirst;

                if (wayOut || isPostDashStand || Mathf.Abs(lateralDist) <= ReturnDashDistance)
                {
                    try { playerInput.SlideInput.ServerValue = false; } catch { }
                }
                else
                {
                    try { playerInput.SlideInput.ServerValue = true; } catch { }
                    if (isSliding && Time.time - lastDashTime > dashCooldown)
                        TryDashLateral(lateralDist);
                }

                // Steered both ways, standing or sliding: this is what closes the last part
                // of the distance and what stops the goalie sliding through the spot.
                SteerLateral(lateralDist);
                SteerDepth(toCenter.z, isSliding ? ButterflyDepthSpeed : ReturnSpeed);

                if (!isSliding)
                {
                    try
                    {
                        if (forwardDist > 0.2f)
                        {
                            // MoveInput is along the body's own forward, wherever it is facing.
                            bool ahead = Vector3.Dot(body.transform.forward, toCenter) >= 0f;
                            playerInput.MoveInput.ServerValue = new Vector2(0f, ahead ? 1f : -1f);
                        }
                        else
                        {
                            playerInput.MoveInput.ServerValue = Vector2.zero;
                        }
                    }
                    catch { }
                }

                try
                {
                    Quaternion neutralRot = Quaternion.LookRotation(redTeam ? Vector3.forward : Vector3.back);
                    body.transform.rotation = Quaternion.Slerp(body.transform.rotation, neutralRot, 0.05f);
                }
                catch { }
            }
            catch { }
        }

        /// <summary>
        /// True if the goalie should sweep rather than try to control/intercept the puck.
        /// During Warmup (practice mode) this is always true regardless of teams — the user is
        /// shooting at the goalie and expects sweeps. In actual games, it's true when ANY
        /// non-AI opposing player is within DangerRange of the puck.
        /// </summary>
        private const float DangerRange = 25f;
        private bool IsPuckDangerous(Vector3 puckPos)
        {
            // Practice override: in warmup, every shot is "dangerous" so the goalie always sweeps.
            try
            {
                var gm = Game.GameManager;
                if (gm != null && gm.Phase == GamePhase.Warmup) return true;
            }
            catch { }

            try
            {
                var pm = Game.Players;
                if (pm == null) return false;
                var players = pm.GetSpawnedPlayers(false);
                if (players == null) return false;

                foreach (var p in players)
                {
                    if (p == null) continue;
                    try
                    {
                        if (p.IsReplay) continue;
                        if (p == controlledPlayer) continue;
                        if (p.Team == team) continue;            // skip teammates
                        if (p.PlayerBody == null) continue;
                        // Squared threshold - see the note in SkaterAI.CheckForIncomingPuck.
                        // This one runs per opposing player per goalie per tick.
                        float dSqr = (p.PlayerBody.transform.position - puckPos).sqrMagnitude;
                        if (dSqr < DangerRange * DangerRange) return true;
                    }
                    catch { continue; }
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// Find a teammate to pass to (closest non-goalie attacker, 3-25m away). Returns null
        /// when there's nobody to pass to (e.g. single-player practice).
        /// </summary>
        private Vector3? FindPassTarget(Vector3 fromPos)
        {
            try
            {
                var pm = Game.Players;
                if (pm == null) return null;
                var players = pm.GetSpawnedPlayers(false);
                if (players == null || players.Count == 0) return null;

                Vector3? best = null;
                float bestDist = float.MaxValue;
                foreach (var p in players)
                {
                    if (p == null) continue;
                    try
                    {
                        if (p.IsReplay) continue;
                        if (p == controlledPlayer) continue;
                        if (p.Team != team) continue;                      // same team only
                        if (p.Role == PlayerRole.Goalie) continue;         // skip the other goalie
                        if (p.PlayerBody == null) continue;
                        Vector3 ppos = p.PlayerBody.transform.position;
                        float d = Vector3.Distance(fromPos, ppos);
                        if (d > 25f || d < 3f) continue;
                        if (d < bestDist) { bestDist = d; best = ppos; }
                    }
                    catch { continue; }
                }
                return best;
            }
            catch { return null; }
        }

        /// <summary>
        /// Outlet pass attempt: aim the stick toward the teammate and give the puck a velocity
        /// in that direction. Speed scales with distance. Only called when conditions are safe
        /// and the puck is essentially on/very-near the stick blade.
        /// </summary>
        private void TryPassPuck(Vector3 puckPos, Vector3 currentPos)
        {
            Vector3? targetOpt = FindPassTarget(currentPos);
            if (!targetOpt.HasValue) return;

            Vector3 target = targetOpt.Value;
            Vector3 toTargetFlat = new Vector3(target.x - currentPos.x, 0f, target.z - currentPos.z);
            if (toTargetFlat.sqrMagnitude < 0.01f) return;

            // Stick angle toward the teammate — clamped to physically reachable yaw.
            try
            {
                float yaw = Vector3.SignedAngle(body.transform.forward, toTargetFlat.normalized, Vector3.up);
                yaw = Mathf.Clamp(yaw, -85f, 85f);
                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(30f, yaw);
            }
            catch { }

            // Apply pass velocity. Faster pass for further targets, with a small lift so the
            // puck slides cleanly across the ice.
            if (trackedPuck != null && trackedPuck.Rigidbody != null)
            {
                try
                {
                    Vector3 passDir = (target - puckPos);
                    passDir.y = 0f;
                    float passDist = passDir.magnitude;
                    if (passDist > 0.1f)
                    {
                        passDir /= passDist;
                        float passSpeed = Mathf.Clamp(passDist * 1.4f, 8f, 18f);
                        trackedPuck.Rigidbody.linearVelocity = passDir * passSpeed + Vector3.up * 0.4f;
                    }
                }
                catch { }
            }
        }

        private Puck GetClosestPuckSafe(Vector3 gPos)
        {
            try
            {
                var puckManager = Game.Pucks;
                if (puckManager == null) return null;
                var pucks = puckManager.GetPucks(false);
                if (pucks == null || pucks.Count == 0) return null;

                Puck bestPuck = null;
                float bestScore = float.MinValue;

                foreach (var puck in pucks)
                {
                    if (puck == null) continue;
                    try
                    {
                        if (puck.gameObject == null) continue;
                        if (puck.transform == null) continue;
                        if (puck.IsReplay) continue;
                        // Props ride on real pucks; a cone or shooter isn't a shot.
                        if (MaxPracticePlugin.IsPropPuck(puck)) continue;

                        Vector3 puckPos = puck.transform.position;
                        bool puckBehindGoalLine = isRedTeam ? (puckPos.z < gPos.z) : (puckPos.z > gPos.z);
                        if (puckBehindGoalLine) continue;

                        // (A `float dist = Vector3.Distance(gPos, puckPos)` used to sit here.
                        // Nothing read it - the score below is built from effectiveDist - so it
                        // was a square root per puck, per tick, per goalie, for nothing.)
                        float puckSpeed = 0f;
                        float approachFactor = 0f;
                        if (puck.Rigidbody != null)
                        {
                            Vector3 vel = puck.Rigidbody.linearVelocity;
                            puckSpeed = vel.magnitude;
                            Vector3 toGoal = (gPos - puckPos).normalized;
                            approachFactor = Mathf.Max(0f, Vector3.Dot(vel.normalized, toGoal));
                        }

                        float lateralDist = Mathf.Abs(puckPos.x - gPos.x);
                        float depthDist = Mathf.Abs(puckPos.z - gPos.z);
                        float effectiveDist = Mathf.Sqrt(lateralDist * lateralDist * 4f + depthDist * depthDist);

                        float distScore = 100f / Mathf.Max(effectiveDist, 1f);
                        float speedScore = puckSpeed * approachFactor * 5f;
                        float score = distScore + speedScore;

                        if (score > bestScore) { bestScore = score; bestPuck = puck; }
                    }
                    catch { continue; }
                }

                return bestPuck;
            }
            catch { return null; }
        }

        private const float ResetAfterSaveMaxHold = 6f;

        /// <summary>
        /// A puck is still in play around the net: in front of the goal line, within a few
        /// metres of it, and moving. A puck lying still after a save does not count.
        /// </summary>
        private bool IsPuckLiveNearNet()
        {
            try
            {
                if (trackedPuck == null || trackedPuck.transform == null) return false;
                Vector3 puckPos = trackedPuck.transform.position;

                float inward = isRedTeam ? 1f : -1f;
                if ((puckPos.z - goalPos.z) * inward <= 0f) return false;
                if ((puckPos - goalPos).sqrMagnitude > 7f * 7f) return false;

                Vector3 velocity = puckVelocity;
                if (trackedPuck.Rigidbody != null) velocity = trackedPuck.Rigidbody.linearVelocity;
                return velocity.sqrMagnitude > 1f;
            }
            catch { return false; }
        }

        private IEnumerator ResetAfterSave()
        {
            yield return new WaitForSeconds(2.0f);

            // The reset below puts the goalie back on its spot two seconds after a puck first
            // comes within reach - on the assumption that by then the save is over. It is
            // not over if the puck took two seconds to arrive, or if somebody is still
            // carrying it across the crease: the goalie was lifted out of the puck's way and
            // set down in the middle of the net with the puck still coming. Wait the play
            // out, and if it will not end, leave the goalie where it is.
            float held = 0f;
            while (held < ResetAfterSaveMaxHold && IsPuckLiveNearNet())
            {
                yield return new WaitForSeconds(0.25f);
                held += 0.25f;
            }

            if (controlledPlayer == null || !GoalieAIManager.IsAIGoalie(controlledPlayer))
            {
                resetScheduled = false;
                yield break;
            }
            if (isSad || IsPuckLiveNearNet()) { resetScheduled = false; yield break; }

            try
            {
                bool isRed = team == PlayerTeam.Red;
                Vector3 gPos = GoalGeometry.Get(isRed ? PlayerTeam.Red : PlayerTeam.Blue);
                Vector3 resetPos = gPos;
                resetPos.z += isRed ? 1.2f : -1.2f;
                resetPos.y = 0f;

                if (body != null && body.transform != null)
                {
                    body.transform.position = resetPos;
                    body.transform.rotation = Quaternion.LookRotation(isRed ? Vector3.forward : Vector3.back);
                }
                if (rb != null) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
                ResetInputs();
            }
            catch { }

            resetScheduled = false;
        }

        private void ExitIdle()
        {
            if (isIdling)
            {
                isIdling = false;
                try
                {
                    playerInput.LookInput.ServerValue = false;
                    SendLookInput(false);
                }
                catch { }
            }
            idleTimer = 0f;
        }

        private void UpdateIdle()
        {
            idleTimer += _throttleDelta;
            if (idleTimer < IDLE_DELAY) { isIdling = false; return; }

            isIdling = true;
            idlePhase += _throttleDelta;
            idleBehaviorTimer += _throttleDelta;

            if (idleBehaviorTimer >= idleBehaviorDuration)
            {
                idleBehavior = UnityEngine.Random.Range(0, 6);
                idleBehaviorDuration = UnityEngine.Random.Range(2.0f, 5.0f);
                idleBehaviorTimer = 0f;
            }

            try
            {
                float stickV = 30f, stickH = 0f, lookV = 30f, lookH = 0f;
                bool doLook = true;

                switch (idleBehavior)
                {
                    case 0:
                        stickV = 30f + Mathf.Sin(idlePhase * 1.2f) * 8f;
                        stickH = Mathf.Sin(idlePhase * 0.7f) * 35f;
                        lookH = Mathf.Sin(idlePhase * 0.3f) * 15f;
                        lookV = 32f;
                        break;
                    case 1:
                        stickV = 25f + Mathf.Sin(idlePhase * 2.0f) * 15f;
                        stickH = Mathf.Cos(idlePhase * 2.0f) * 30f;
                        lookV = 35f + Mathf.Sin(idlePhase * 0.4f) * 5f;
                        lookH = Mathf.Sin(idlePhase * 0.5f) * 10f;
                        break;
                    case 2:
                        stickV = 30f + Mathf.Sin(idlePhase * 0.6f) * 3f;
                        stickH = Mathf.Sin(idlePhase * 0.8f) * 5f;
                        lookH = Mathf.Sin(idlePhase * 1.5f) * 40f + Mathf.Sin(idlePhase * 3.2f) * 10f;
                        lookV = 28f + Mathf.Sin(idlePhase * 0.9f) * 12f;
                        break;
                    case 3:
                        stickV = 28f + Mathf.Sin(idlePhase * 1.5f) * 12f;
                        stickH = Mathf.Sin(idlePhase * 0.75f) * 35f;
                        lookH = -stickH * 0.3f;
                        lookV = 30f;
                        break;
                    case 4:
                        stickV = 30f + Mathf.Abs(Mathf.Sin(idlePhase * 3.0f)) * 10f;
                        stickH = Mathf.Sin(idlePhase * 0.4f) * 8f;
                        lookV = 30f + Mathf.Abs(Mathf.Sin(idlePhase * 3.0f)) * 5f;
                        lookH = Mathf.Sin(idlePhase * 0.6f) * 8f;
                        break;
                    case 5:
                        stickV = 30f + Mathf.Abs(Mathf.Sin(idlePhase * 8.0f)) * 18f;
                        stickH = Mathf.Sin(idlePhase * 0.3f) * 4f;
                        lookV = 40f;
                        lookH = Mathf.Sin(idlePhase * 0.5f) * 5f;
                        break;
                }

                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(stickV, stickH);

                if (doLook)
                {
                    playerInput.LookInput.ServerValue = true;
                    playerInput.LookAngleInput.ServerValue = new Vector2(lookV, lookH);
                    SendLookInput(true);
                    short compX = NetworkUtils.CompressFloatToShort(lookV, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                    short compY = NetworkUtils.CompressFloatToShort(lookH, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                    SendLookAngle(compX, compY);
                }
            }
            catch { }
        }

        /// <summary>
        /// Excited celebration: stick raised in the air, waving back and forth, jumping in place.
        /// Fires when the goalie's OWN team scores.
        /// </summary>
        public void TriggerCelebrate() => TriggerCelebrate(CELEBRATE_DURATION);

        public void TriggerCelebrate(float duration)
        {
            // Don't celebrate over sad — if we somehow got both (shouldn't happen), sad wins.
            if (isSad) return;
            isCelebrating = true;
            celebrateTimer = duration;
            celebratePhase = 0f;
            lastCelebrateJumpTime = 0f;
            // 50/50 between wave and spin animations.
            celebrateMode = UnityEngine.Random.value < 0.5f ? 0 : 1;
        }

        private void UpdateCelebrateState()
        {
            if (!isCelebrating) return;

            celebrateTimer -= _throttleDelta;
            celebratePhase += _throttleDelta;

            if (celebrateTimer <= 0f)
            {
                isCelebrating = false;
                try
                {
                    playerInput.LookInput.ServerValue = false;
                    SendLookInput(false);
                }
                catch { }
                return;
            }

            try
            {
                // Keep stamina pinned at 1 — every Jump() drains stamina, so without this the
                // goalie runs out after 2-3 jumps and stops bouncing. Also restore upright state
                // in case a prior sad reaction's 40% flop left Balance=0 / HasFallen=true.
                try { Game.RefillStamina(body); } catch { }
                try { if (body.KeepUpright != null) body.KeepUpright.Balance = 1f; } catch { }
                try { Game.ClearFallen(body); } catch { }

                // Zero out movement — celebrating in place.
                playerInput.MoveInput.ServerValue = Vector2.zero;
                playerInput.LateralLeftInput.ServerValue = false;
                playerInput.LateralRightInput.ServerValue = false;
                playerInput.DashLeftInput.ServerValue = 0;
                playerInput.DashRightInput.ServerValue = 0;
                playerInput.SlideInput.ServerValue = false; // standing, not butterfly
                playerInput.StopInput.ServerValue = false;

                float lookV, lookH;

                if (celebrateMode == 1)
                {
                    // SPIN mode — rotate body in place, stick held up high.
                    if (body != null && body.transform != null)
                    {
                        body.transform.Rotate(Vector3.up, 540f * _throttleDelta); // ~1.5 rps
                    }
                    // Stick raised, slight wobble.
                    float stickVSpin = -25f + Mathf.Sin(celebratePhase * 6f) * 5f;
                    float stickHSpin = Mathf.Sin(celebratePhase * 4f) * 20f;
                    playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(stickVSpin, stickHSpin);
                    // Look up, head bobbing slightly.
                    lookV = -10f + Mathf.Sin(celebratePhase * 5f) * 6f;
                    lookH = 0f;
                }
                else
                {
                    // WAVE mode — stick raised high, waving back and forth.
                    float stickV = -25f + Mathf.Sin(celebratePhase * 8f) * 8f; // bob the raised stick
                    float stickH = Mathf.Sin(celebratePhase * 6f) * 60f;       // wave left/right
                    playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(stickV, stickH);
                    // Look at the crowd, head bobs side to side.
                    lookV = -10f + Mathf.Sin(celebratePhase * 4f) * 8f;
                    lookH = Mathf.Sin(celebratePhase * 3f) * 25f;
                }

                // Look RPC replication — same for both modes.
                playerInput.LookInput.ServerValue = true;
                playerInput.LookAngleInput.ServerValue = new Vector2(lookV, lookH);
                SendLookInput(true);
                short compX = NetworkUtils.CompressFloatToShort(lookV, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                short compY = NetworkUtils.CompressFloatToShort(lookH, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                SendLookAngle(compX, compY);

                // Bounce: invoke PlayerBody.Jump() directly every CELEBRATE_JUMP_INTERVAL.
                // Going through JumpInput.ServerValue += 1 relies on the body polling the
                // input on its tick — works for in-game high-shot blocks but was sometimes
                // skipped during celebrate. Direct Jump() always fires the impulse.
                // IsJumping guard prevents stacking impulses while mid-air.
                if (Time.time - lastCelebrateJumpTime > CELEBRATE_JUMP_INTERVAL)
                {
                    bool inAir = false;
                    try { inAir = body.IsJumping; } catch { }
                    if (!inAir)
                    {
                        try { body.Jump(); } catch { }
                        try { playerInput.JumpInput.ServerValue += 1; } catch { } // also bump input for replication
                        lastCelebrateJumpTime = Time.time;
                    }
                }
            }
            catch { }
        }

        public void TriggerSad() => TriggerSad(SAD_DURATION);

        public void TriggerSad(float duration)
        {
            isSad = true;
            sadTimer = duration;

            // 40% chance to dramatically fall over.
            if (UnityEngine.Random.value < 0.4f)
            {
                try { if (body != null && body.KeepUpright != null) body.KeepUpright.Balance = 0f; } catch { }
            }
            sadLookUp = UnityEngine.Random.value < 0.3f;
        }

        private void UpdateSadState()
        {
            if (!isSad) return;
            sadTimer -= _throttleDelta;
            if (sadTimer <= 0f)
            {
                isSad = false;
                try
                {
                    playerInput.LookInput.ServerValue = false;
                    SendLookInput(false);
                }
                catch { }
                return;
            }

            try
            {
                // Zero out movement so the goalie doesn't drift while sad.
                playerInput.MoveInput.ServerValue = Vector2.zero;
                playerInput.LateralLeftInput.ServerValue = false;
                playerInput.LateralRightInput.ServerValue = false;
                playerInput.DashLeftInput.ServerValue = 0;
                playerInput.DashRightInput.ServerValue = 0;
                playerInput.StopInput.ServerValue = true;

                // Butterfly crouch.
                playerInput.SlideInput.ServerValue = true;

                // Park the stick in a neutral "down" position — otherwise it stays pointed
                // wherever the last puck-track call left it, which looks weird mid-sad.
                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(35f, 0f);

                // Look down (sad) or up (why me?!) and replicate via RPC.
                playerInput.LookInput.ServerValue = true;
                SendLookInput(true);
                Vector2 sadAngle = sadLookUp ? new Vector2(-25f, 0f) : new Vector2(75f, 0f);
                playerInput.LookAngleInput.ServerValue = sadAngle;

                short compX = NetworkUtils.CompressFloatToShort(sadAngle.x, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                short compY = NetworkUtils.CompressFloatToShort(sadAngle.y, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                SendLookAngle(compX, compY);
            }
            catch { }
        }

        public void TriggerIntermission()
        {
            isIntermission = true;
            intermissionTimer = 0f;
            intermissionPhase = 0f;
            intermissionDashTimer = 0f;
            intermissionFallen = false;
            ExitIdle();

            intermissionBehavior = UnityEngine.Random.Range(0, 7);
            float angle = UnityEngine.Random.Range(0f, 360f) * Mathf.Deg2Rad;
            intermissionDirection = new Vector3(Mathf.Sin(angle), 0f, Mathf.Cos(angle));
        }

        public void ExitIntermission()
        {
            if (!isIntermission) return;
            isIntermission = false;
            intermissionBehavior = -1;
            ResetInputs();

            if (intermissionFallen)
            {
                intermissionFallen = false;
                try
                {
                    if (body != null && body.KeepUpright != null) body.KeepUpright.Balance = 1f;
                    if (body != null) { Game.ClearFallen(body); }
                }
                catch { }
            }

            try
            {
                playerInput.LookInput.ServerValue = false;
                SendLookInput(false);
            }
            catch { }
        }

        private void UpdateIntermission()
        {
            if (!isIntermission || playerInput == null || body == null) return;

            intermissionTimer += _throttleDelta;
            intermissionPhase += _throttleDelta;

            try
            {
                switch (intermissionBehavior)
                {
                    case 0:
                    {
                        playerInput.SlideInput.ServerValue = false;
                        Vector2 moveDir = isRedTeam ? new Vector2(0f, 1f) : new Vector2(0f, -1f);
                        playerInput.MoveInput.ServerValue = moveDir;

                        float stickH = Mathf.Sin(intermissionPhase * 4f) * 40f;
                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(25f, stickH);

                        playerInput.LookInput.ServerValue = true;
                        float lookH = Mathf.Sin(intermissionPhase * 2f) * 25f;
                        playerInput.LookAngleInput.ServerValue = new Vector2(25f, lookH);
                        SendLookInput(true);
                        short cx0 = NetworkUtils.CompressFloatToShort(25f, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                        short cy0 = NetworkUtils.CompressFloatToShort(lookH, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                        SendLookAngle(cx0, cy0);
                        break;
                    }

                    case 1:
                    {
                        playerInput.SlideInput.ServerValue = false;
                        playerInput.MoveInput.ServerValue = Vector2.zero;

                        if (rb != null) body.transform.Rotate(Vector3.up, 360f * _throttleDelta);

                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(15f, 45f);
                        playerInput.LookInput.ServerValue = true;
                        playerInput.LookAngleInput.ServerValue = new Vector2(10f, 0f);
                        SendLookInput(true);
                        short cx1 = NetworkUtils.CompressFloatToShort(10f, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                        short cy1 = NetworkUtils.CompressFloatToShort(0f, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                        SendLookAngle(cx1, cy1);
                        break;
                    }

                    case 2:
                    {
                        if (!intermissionFallen)
                        {
                            intermissionFallen = true;
                            if (body.KeepUpright != null) body.KeepUpright.Balance = 0f;
                            if (rb != null) rb.AddForce(intermissionDirection * 2f, ForceMode.Impulse);

                            playerInput.LookInput.ServerValue = true;
                            playerInput.LookAngleInput.ServerValue = new Vector2(75f, 0f);
                            SendLookInput(true);
                            short cx2 = NetworkUtils.CompressFloatToShort(75f, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                            short cy2 = NetworkUtils.CompressFloatToShort(0f, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                            SendLookAngle(cx2, cy2);
                        }
                        ResetInputs();
                        break;
                    }

                    case 3:
                    {
                        playerInput.SlideInput.ServerValue = true;

                        float moveX = intermissionDirection.x;
                        float moveZ = intermissionDirection.z;
                        playerInput.MoveInput.ServerValue = new Vector2(
                            Mathf.Clamp(moveX, -1f, 1f),
                            Mathf.Clamp(isRedTeam ? moveZ : -moveZ, -1f, 1f));

                        intermissionDashTimer += _throttleDelta;
                        if (intermissionDashTimer > 0.15f)
                        {
                            intermissionDashTimer = 0f;
                            bool isSliding = false;
                            try { isSliding = body.IsSliding; } catch { }
                            if (isSliding)
                            {
                                if (moveX > 0) Game.DashRight(body); else Game.DashLeft(body);
                            }
                        }

                        float stickH3 = Mathf.Sin(intermissionPhase * 8f) * 50f;
                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(20f, stickH3);
                        break;
                    }

                    case 4:
                    {
                        playerInput.SlideInput.ServerValue = true;

                        intermissionDashTimer += _throttleDelta;
                        if (intermissionDashTimer > 0.3f)
                        {
                            intermissionDashTimer = 0f;
                            bool isSliding = false;
                            try { isSliding = body.IsSliding; } catch { }
                            if (isSliding)
                            {
                                if (Mathf.Sin(intermissionPhase * 3f) > 0) Game.DashRight(body);
                                else Game.DashLeft(body);
                            }
                        }

                        float sv4 = 20f + Mathf.Abs(Mathf.Sin(intermissionPhase * 6f)) * 20f;
                        float sh4 = Mathf.Sin(intermissionPhase * 3f) * 40f;
                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(sv4, sh4);

                        playerInput.LookInput.ServerValue = true;
                        float lookV4 = 25f + Mathf.Sin(intermissionPhase * 4f) * 15f;
                        float lookH4 = Mathf.Sin(intermissionPhase * 3f) * 20f;
                        playerInput.LookAngleInput.ServerValue = new Vector2(lookV4, lookH4);
                        SendLookInput(true);
                        short vx4 = NetworkUtils.CompressFloatToShort(lookV4, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                        short vy4 = NetworkUtils.CompressFloatToShort(lookH4, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                        SendLookAngle(vx4, vy4);
                        break;
                    }

                    case 5:
                    {
                        playerInput.SlideInput.ServerValue = false;
                        playerInput.MoveInput.ServerValue = Vector2.zero;

                        float sv5 = 15f + Mathf.Sin(intermissionPhase * 4f) * 25f;
                        float sh5 = Mathf.Cos(intermissionPhase * 4f) * 50f;
                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(sv5, sh5);

                        playerInput.LookInput.ServerValue = true;
                        float lookH5 = Mathf.Sin(intermissionPhase * 2.5f) * 50f;
                        float lookV5 = 20f + Mathf.Sin(intermissionPhase * 1.8f) * 20f;
                        playerInput.LookAngleInput.ServerValue = new Vector2(lookV5, lookH5);
                        SendLookInput(true);
                        short wx5 = NetworkUtils.CompressFloatToShort(lookV5, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                        short wy5 = NetworkUtils.CompressFloatToShort(lookH5, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                        SendLookAngle(wx5, wy5);
                        break;
                    }

                    case 6:
                    {
                        playerInput.MoveInput.ServerValue = Vector2.zero;
                        bool slideOn = Mathf.Sin(intermissionPhase * 5f) > 0;
                        playerInput.SlideInput.ServerValue = slideOn;

                        float sv6 = slideOn ? 40f : 20f;
                        float sh6 = Mathf.Sin(intermissionPhase * 2f) * 15f;
                        playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(sv6, sh6);

                        playerInput.LookInput.ServerValue = true;
                        float lookV6 = slideOn ? 50f : 25f;
                        playerInput.LookAngleInput.ServerValue = new Vector2(lookV6, 0f);
                        SendLookInput(true);
                        short bx6 = NetworkUtils.CompressFloatToShort(lookV6, playerInput.MinimumLookAngle.x, playerInput.MaximumLookAngle.x);
                        short by6 = NetworkUtils.CompressFloatToShort(0f, playerInput.MinimumLookAngle.y, playerInput.MaximumLookAngle.y);
                        SendLookAngle(bx6, by6);
                        break;
                    }
                }
            }
            catch { }
        }

        private void OnDestroy()
        {
            try { ResetInputs(); } catch { }
        }
    }
}
