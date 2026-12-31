// GoalieAI.cs - Per-AI-goalie MonoBehaviour that drives PlayerInput each FixedUpdate.
// Adapted from ToastersRinkSuite reference for Puck B323 + MaxPractice. What he does around the
// play still matches the reference (sad reaction, celebrations, idle/intermission fidgets,
// look-RPC replication). How he plays the puck is our own: where he stands, when he goes down,
// his dashes and his skating, see "Playing the puck". The reference's global log filter has been
// removed — exceptions are wrapped in try/catch at the source instead of being hidden.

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
        private float pokeDistance = 3.5f;
        private float minPuckSpeed = 2f;
        private float lastPokeTime = 0f;
        private float pokeCooldown = 0.3f;

        private Puck trackedPuck = null;
        private Vector3 lastPuckPos;
        private Vector3 puckVelocity;

        private float stickSweepTime = 0f;
        private float stickSweepDuration = 0.15f;
        private bool isSweeping = false;
        private float sweepDirection = 1f;

        private float lastDashTime = 0f;
        private float dashCooldown = 0.25f;
        private float postDashStandDuration = 0.1f;
        private bool isBrakingOvershoot = false;

        private float lastJumpTime = 0f;
        private float jumpCooldown = 0.8f;

        private float noPuckReturnTimer = 0f;
        private const float NO_PUCK_RETURN_DELAY = 0.3f;
        private float slowPuckTimer = 0f;
        private const float SLOW_PUCK_IGNORE_DELAY = 1.0f;
        private float stuckBehindNetTimer = 0f;
        private const float STUCK_BEHIND_NET_TP_DELAY = 1.5f;

        // Knocked or dragged out of his crease: further out than he ever comes to play a puck, well
        // wide of his posts, or beside the net, with a post between him and his spot. From then on
        // he is on his way home until he is back in it, whatever the puck does. Down in the
        // butterfly he only moves sideways, so a puck kept near him used to hold him wherever a hit
        // had left him. If something keeps him from getting home, he is put there.
        private const float OutDepth = 3.2f, OutSide = 3f;
        private const float HomeDepth = 2f, HomeSide = 1.5f;
        private const float PostClear = 0.5f;       // this far out he gets past the post
        private const float GetHomeLimit = 4f;
        private bool goingHome = false;
        private float goingHomeSince = 0f;

        private bool isRedTeam;
        private Vector3 goalPos;
        // How much wider (x) and higher (y) his net is than a regulation one: 1 unless another
        // mod has enlarged it. Everything below that is about the size of the net grows by it.
        private Vector2 netSize = Vector2.one;
        private bool isInitialized = false;
        private bool aiEnabled = false;

        /// <summary>
        /// Driving the goalie. False only during the start-up wait: a brain that cannot start,
        /// or that loses its body, destroys itself and GoalieAIManager puts in a new one.
        /// </summary>
        public bool IsRunning => aiEnabled;

        /// <summary>
        /// Knocked over, or not yet back up.
        ///
        /// The game runs the whole cycle itself: Slip drops the balance, the body topples, Fall
        /// starts a five second recovery and StandUp ends it. That only works on a body nobody
        /// else is turning. This brain used to keep easing the rotation back to upright while
        /// the balance was gone, which held a hit goalie at about 45 degrees - too far over to
        /// stand, not far enough to fall, so the recovery never began.
        /// </summary>
        public static bool IsDown(PlayerBody body)
        {
            return body.HasSlipped || body.HasFallen || !body.IsUpright;
        }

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
                rb.linearDamping = _damping;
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
                netSize = GoalGeometry.SizeFactor(isRedTeam ? PlayerTeam.Red : PlayerTeam.Blue);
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
            bool thought = Think();
            PullLegIn(thought);
            if (gliding) Brake();
        }

        /// <summary>Decides what to press. True on the ticks it did: about 30 a second.</summary>
        private bool Think()
        {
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
                // Destroyed rather than switched off: a missing brain is something
                // GoalieAIManager can see and replace, an idle one is not.
                if (controlledPlayer == null || body == null || rb == null || playerInput == null) { Destroy(this); return false; }
                if (!GoalieAIManager.IsAIGoalie(controlledPlayer)) { Destroy(this); return false; }
                if (!controlledPlayer.IsSpawned) return false;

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
                        return false;
                    }
                }
                catch { return false; }

                if (body.transform == null) return false;
            }
            catch { return false; }

            try
            {
                if (Time.time < nextUpdateTime) return false;

                // Measure what ACTUALLY elapsed rather than assuming updateInterval. The
                // throttle only fires on fixed-step boundaries, so the real gap is 0.04 s at
                // 50 Hz physics, not 0.033.
                _throttleDelta = _lastThrottleTime < 0f ? updateInterval : Time.time - _lastThrottleTime;
                _lastThrottleTime = Time.time;
                nextUpdateTime = Time.time + updateInterval;
                gliding = false;             // whoever dashes or skates below asks for it again
                SetDamping(NormalDamping);

                DropRoutinesOutsideTheirPhase();

                UpdateSadState();
                // UpdateSadState fully owns inputs during sad (slide, stick, look, move).
                // Don't ResetInputs() here or the butterfly-crouch SlideInput=true gets toggled
                // off every frame, causing visible stick/posture jitter.
                if (isSad) return true;

                // Celebration when own team scores — also owns its inputs end-to-end.
                UpdateCelebrateState();
                if (isCelebrating) return true;

                // Down: hands off until the game has it standing again. See IsDown.
                // GoalieAIManager steps in if that never happens.
                if (IsDown(body))
                {
                    ExitIdle();
                    StopLookingAtPuckBehind();
                    ResetInputs();
                    ResetStickToCenter();
                    playerInput.StopInput.ServerValue = false;
                    goingHomeSince = Time.time;   // GetHomeLimit is for skating, not for getting up
                    return true;
                }

                if (isIntermission)
                {
                    try { Game.RefillStamina(body); } catch { }
                    UpdateIntermission();
                    return true;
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
                catch { return true; }

                // Hard clamp to the front of the net. Everything below this only nudges inputs
                // and leans on timers to notice the goalie is out of position, so a shove — or
                // a rink that just changed size underneath it — can leave it standing in its
                // own net for over a second. Applied here so the sad / celebrate / intermission
                // paths, which deliberately wander and return above, are left alone.
                ClampInFrontOfGoal(ref currentPos);

                bool behindGoalLine = isRedTeam ? (currentPos.z < goalPos.z - 0.5f) : (currentPos.z > goalPos.z + 0.5f);
                float depthOut = (currentPos.z - goalPos.z) * (isRedTeam ? 1f : -1f);
                float sideOut = Mathf.Abs(currentPos.x - goalPos.x);
                if (!goingHome && (depthOut > OutDepth || sideOut > OutSide * netSize.x || (sideOut > HomeSide * netSize.x && depthOut < PostClear)))
                {
                    goingHome = true;
                    goingHomeSince = Time.time;
                }
                else if (depthOut < HomeDepth && sideOut < HomeSide * netSize.x) goingHome = false;

                if (behindGoalLine)
                {
                    stuckBehindNetTimer += _throttleDelta;
                    if (stuckBehindNetTimer >= STUCK_BEHIND_NET_TP_DELAY)
                    {
                        stuckBehindNetTimer = 0f;
                        TeleportToCrease();
                        return true;
                    }
                }
                else
                {
                    stuckBehindNetTimer = 0f;
                }

                if (Vector3.Distance(currentPos, goalPos) > 10f)
                {
                    TeleportToCrease();
                    return true;
                }

                if (goingHome && Time.time - goingHomeSince > GetHomeLimit)
                {
                    goingHome = false;
                    TeleportToCrease();
                    return true;
                }

                if (behindGoalLine || goingHome)
                {
                    ResetInputs();
                    SkateHome(currentPos);
                    return true;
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

                    // None in front of the net. One behind it needs watching right away.
                    if (noPuckReturnTimer > NO_PUCK_RETURN_DELAY || GetClosestPuckBehindNet(goalPos) != null) Wait(currentPos);
                    return true;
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
                }

                Vector3 puckPos;
                try
                {
                    if (puck == null || puck.gameObject == null || puck.transform == null)
                    {
                        ResetInputs();
                        ResetStickToCenter();
                        ReturnToCenter(currentPos, goalPos, isRedTeam);
                        return true;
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
                    return true;
                }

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

                if (puckBehindGoalLine)
                {
                    ResetInputs();
                    GuardPost(puckPos, currentPos);
                    LookAtPuckBehindNet(puckPos, currentPos);
                    return true;
                }

                if (!puckInZone || distToGoal >= effectiveAggressionRange)
                {
                    slowPuckTimer = 0f;
                    Wait(currentPos);
                    return true;
                }

                // A puck lying around is no threat, one that somebody is standing still with is.
                if (puckSpeed < minPuckSpeed && distToPuck > 3f && !IsCarried(puckPos, puckVelocity))
                {
                    slowPuckTimer += _throttleDelta;
                    if (slowPuckTimer >= SLOW_PUCK_IGNORE_DELAY)
                    {
                        Wait(currentPos);
                        return true;
                    }
                }
                else
                {
                    slowPuckTimer = 0f;
                }

                Defend(puck, puckPos, currentPos, puckSpeed, distToPuck);
            }
            catch
            {
                // Swallow per-tick exceptions; we want the AI to recover rather than spam logs.
            }
            return true;
        }

        /// <summary>
        /// Back to the crease from somewhere else on the ice. The stick comes along: moving only
        /// the body left it where it was, and it then whipped the whole distance back.
        /// </summary>
        private void TeleportToCrease()
        {
            Vector3 pos = goalPos;
            pos.z += isRedTeam ? 1.2f : -1.2f;
            pos.y = 0f;
            Game.Teleport(body, pos, Quaternion.LookRotation(isRedTeam ? Vector3.forward : Vector3.back));
            ResetInputs();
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
                }
            }
            catch { }
        }

        private void UpdateStickSweep(Vector3 puckPos, Vector3 currentPos)
        {
            if (!isSweeping || playerInput == null || body == null) return;
            try
            {
                // Real elapsed, not fixedDeltaTime: UpdateStickSweep is called from the
                // throttled block, which runs roughly every other fixed step, so accruing
                // 0.02 per 0.04 s made the 0.15 s sweep span 0.30 s of wall clock and
                // suppressed puck tracking for twice as long after every poke.
                stickSweepTime += _throttleDelta;
                float progress = stickSweepTime / stickSweepDuration;

                float sweepProgress = Mathf.Sin(progress * Mathf.PI);
                Vector3 toPuck = puckPos - currentPos;
                float middle = Vector3.SignedAngle(body.transform.forward, new Vector3(toPuck.x, 0f, toPuck.z), Vector3.up);
                float sweepAngle = Mathf.Clamp(middle + sweepDirection * (45f - sweepProgress * 90f), -90f, 90f);

                float puckHeight = puckPos.y;
                float verticalAngle;
                if (puckHeight < 0.1f) verticalAngle = 35f;
                else if (puckHeight > 1.5f) verticalAngle = -20f;
                else verticalAngle = Mathf.Lerp(35f, -20f, puckHeight / 1.5f);

                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(verticalAngle, sweepAngle);
                if (progress >= 1f) isSweeping = false;
            }
            catch { }
        }

        private void UpdateStickToTrackPuck(Vector3 puckPos, Vector3 currentPos)
        {
            if (playerInput == null || body == null) return;
            try
            {
                Vector3 toPuck = puckPos - currentPos;
                float horizontalAngle = Vector3.SignedAngle(body.transform.forward, new Vector3(toPuck.x, 0, toPuck.z), Vector3.up);
                horizontalAngle = Mathf.Clamp(horizontalAngle, -90f, 90f);

                float puckHeight = puckPos.y;
                float verticalAngle;
                if (puckHeight < 0.1f) verticalAngle = 35f;
                else if (puckHeight > 1.5f) verticalAngle = -20f;
                else verticalAngle = Mathf.Lerp(35f, -20f, puckHeight / 1.5f);

                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(verticalAngle, horizontalAngle);
            }
            catch { }
        }

        private void ResetStickToCenter()
        {
            if (playerInput == null) return;
            try { playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(30f, 0f); } catch { }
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
                playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(35f, stickYaw);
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
        /// can also move the body toward that side). Otherwise reset any active behind-net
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
        /// Keep the goalie on the centre-ice side of its own goal line, unconditionally.
        /// Written to the transform rather than to the inputs so it holds no matter what put
        /// the goalie back there, and the inward velocity component is dropped so it doesn't
        /// simply re-cross on the next tick. currentPos is corrected in place so the rest of
        /// the tick reasons about where the goalie now is.
        /// </summary>
        private const float FrontClampMargin = 0.05f;
        private void ClampInFrontOfGoal(ref Vector3 currentPos)
        {
            try
            {
                if (body == null || body.transform == null) return;
                // Never clamp against an unresolved goal line: pinning the goalie to a plane
                // near world 0 would park it at centre ice, which is far worse than the
                // out-of-position drift this is here to prevent.
                if (Mathf.Abs(goalPos.z) < GoalGeometry.MinGoalLineZ) return;

                float inward = isRedTeam ? 1f : -1f; // toward centre ice
                float minZ = goalPos.z + inward * FrontClampMargin;
                if ((currentPos.z - minZ) * inward >= 0f) return;

                currentPos.z = minZ;
                body.transform.position = currentPos;

                if (rb != null)
                {
                    Vector3 velocity = rb.linearVelocity;
                    if (velocity.z * inward < 0f)
                    {
                        velocity.z = 0f;
                        rb.linearVelocity = velocity;
                    }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // Playing the puck
        //
        // The numbers are measured, not guessed: by firing 1,298 shots that real players took on
        // net at him again, and by mapping what his body stops standing, down and in a dash.
        // ------------------------------------------------------------------

        // His spot is on the line from the middle of the net to the puck, this far out from the
        // goal line. At a sharp angle that line leads out past the post, so there he comes back
        // to it along an arc, the way people in goal do.
        private const float PlayDepth = 1.25f;
        private const float ArcRadius = 1.6f;
        private const float PostSide = 1.1f;
        private const float PostDepth = 0.55f;
        private const float LeadTime = 0.15f;       // he moves with a carried puck, not after it

        // Down, his pads close the ice for 0.9 m to either side, and above them there is little
        // more than his chest. Going down takes longer than most shots do, getting up doesn't:
        // so he waits down, and gets up for a high one.
        private const float DownWithin = 8f;
        private const float StepOutBeyond = 4.5f;
        private const float DownFor = 0.6f;         // seconds: a low shot from further out, he goes down for it now
        private const float RiseHeight = 0.45f;
        private const float PadReach = 0.75f;
        private const float BodyReach = 0.25f;
        private const float JumpAbove = 1.1f;

        // One dash is 6 m/s, and he used to end up well past anything closer than 0.8 m.
        private const float DashFrom = 0.3f;
        private const float NormalDamping = 4f;
        private const float BrakeDamping = 14f;
        private const float SkateDamping = 0.5f;
        private const float SlideDrag = 1f;         // the ice itself, while he is down
        private const float SkateSpeed = 2f;
        private const float StickReach = 2.5f;

        // With the puck behind the net.
        private const float GuardSide = 0.65f;
        private const float PostAt = 0.9f;          // from the middle of a regulation net
        private const float GuardDepth = 0.6f;
        private const float GuardDownWithin = 2.5f;

        private float _damping = NormalDamping;
        private bool gliding = false;
        private Vector3 glideTo;
        private int legIn = 0;
        private bool legInDown = false;
        private bool steppingOut = false;

        private void SetDamping(float damping)
        {
            _damping = damping;
            if (rb != null) rb.linearDamping = damping;
        }

        /// <summary>A puck in front of him that could be shot, or has been.</summary>
        private void Defend(Puck puck, Vector3 puckPos, Vector3 currentPos, float puckSpeed, float distToPuck)
        {
            ExitIdle();
            StopLookingAtPuckBehind(); // active threat in front - eyes forward

            bool isShot = ReadShot(puck, puckPos, currentPos, out Vector3 passesAt, out float passesIn);

            Vector3 spot = currentPos;
            if (distToPuck >= 0.45f)
            {
                spot = SpotFor(isShot || puckSpeed > 12f ? puckPos : puckPos + Vector3.ClampMagnitude(new Vector3(puckVelocity.x, 0f, puckVelocity.z), 8f) * LeadTime);

                // The spot is the ANGLE: between the puck and the middle of the net. That is right
                // for a puck somebody is carrying and wrong for a shot, which passes him well off
                // that line when it is aimed near a post. So as a shot gets near, he moves onto its path.
                if (isShot) spot = Vector3.Lerp(spot, new Vector3(passesAt.x, 0f, currentPos.z), Mathf.Clamp01(ShotTrustFrom - passesIn));
            }

            Vector3 right = body.transform.right;
            Vector3 toSpot = spot - currentPos;
            float beside = toSpot.x * right.x + toSpot.z * right.z;
            float ahead = toSpot.x * body.transform.forward.x + toSpot.z * body.transform.forward.z;
            float sideways = Vector3.Dot(rb.linearVelocity, right);

            // Down he can't come out or go back. He gets up for that while nothing can happen: on
            // his feet he is open along the ice, and half a metre too deep costs him far less.
            steppingOut = !isShot && distToPuck > StepOutBeyond && puckSpeed < 10f && Mathf.Abs(ahead) > (steppingOut ? 0.15f : 0.5f);

            playerInput.StopInput.ServerValue = false;
            if (isShot && passesIn < DownFor) MeetShot(beside, passesAt.y, sideways);
            else if (distToPuck < DownWithin && !steppingOut) HoldDown(beside, sideways);
            else if (Mathf.Abs(beside) > 1f) { StopSkating(); HoldDown(beside, sideways); }
            else SkateTo(toSpot);

            if (isShot) StickToPath(puck, puckPos);
            else if (isSweeping) UpdateStickSweep(puckPos, currentPos);
            else UpdateStickToTrackPuck(puckPos, currentPos);

            // The stick is on its way to a shot, so it only pokes at what somebody is carrying.
            if (!isShot && distToPuck < pokeDistance && puckSpeed < 10f && Time.time - lastPokeTime > pokeCooldown)
            {
                if (IsPuckDangerous(puckPos))
                {
                    // Opposing player is right on the puck - sweep it away from danger.
                    TryPoke(puckPos, currentPos);
                    lastPokeTime = Time.time;
                }
                else if (distToPuck < 1.5f && puckSpeed < 4f)
                {
                    // Safe AND puck is essentially under control - outlet pass to a teammate.
                    TryPassPuck(puckPos, currentPos);
                    lastPokeTime = Time.time;
                }
            }

            // Dropping in from above him, under the bar: he goes up for it.
            if (isShot && passesAt.y > JumpAbove && passesIn < 0.25f && !body.IsSliding && Time.time - lastJumpTime > jumpCooldown)
            {
                playerInput.JumpInput.ServerValue += 1;
                lastJumpTime = Time.time;
            }

            FacePuck(puckPos, currentPos);
        }

        /// <summary>Where he belongs for a puck in that place.</summary>
        private Vector3 SpotFor(Vector3 puckPos)
        {
            float inward = isRedTeam ? 1f : -1f;
            float side = puckPos.x - goalPos.x;
            float puckOut = Mathf.Max((puckPos.z - goalPos.z) * inward, 0.2f);
            float far = Mathf.Sqrt(side * side + puckOut * puckOut);

            float along = Mathf.Min(PlayDepth * far / puckOut, ArcRadius);
            along = Mathf.Min(along, Mathf.Max(far - 0.5f, 0.4f));   // never out past the puck
            float x = Mathf.Clamp(side / far * along, -PostSide * netSize.x, PostSide * netSize.x);
            float depth = Mathf.Max(puckOut / far * along, PostDepth);
            return new Vector3(goalPos.x + x, 0f, goalPos.z + inward * depth);
        }

        /// <summary>Nothing to stop just now: at the post while the puck is behind the net, otherwise back in the middle.</summary>
        private void Wait(Vector3 currentPos)
        {
            ResetInputs();
            if (TryLookAtPuckBehindNet(out Vector3 behindPos))
            {
                GuardPost(behindPos, currentPos);
                return;
            }
            UpdateIdle();
            if (!isIdling) ResetStickToCenter();
            ReturnToCenter(currentPos, goalPos, isRedTeam);
        }

        /// <summary>
        /// The puck is behind the net. He waits close in front of the line, over to the side it is
        /// on, and with his pads on the ice when it could be round the post in a moment.
        /// </summary>
        private void GuardPost(Vector3 puckPos, Vector3 currentPos)
        {
            ExitIdle();
            float inward = isRedTeam ? 1f : -1f;
            float side = puckPos.x - goalPos.x;
            float x = Mathf.Clamp(side * 0.4f, -GuardSide * netSize.x, GuardSide * netSize.x);
            Vector3 toSpot = new Vector3(goalPos.x + x, 0f, goalPos.z + inward * GuardDepth) - currentPos;

            Vector3 right = body.transform.right, forward = body.transform.forward;
            float beside = toSpot.x * right.x + toSpot.z * right.z;
            float ahead = toSpot.x * forward.x + toSpot.z * forward.z;
            float toPost = Mathf.Sqrt(Mathf.Pow(Mathf.Abs(side) - PostAt * netSize.x, 2f) + Mathf.Pow(puckPos.z - goalPos.z, 2f));

            playerInput.StopInput.ServerValue = false;
            if (toPost < GuardDownWithin && Mathf.Abs(ahead) < 0.3f) HoldDown(beside, Vector3.Dot(rb.linearVelocity, right));
            else SkateTo(toSpot);

            float angle = Mathf.Clamp(side * 20f, -35f, 35f) * inward;
            Quaternion facing = Quaternion.Euler(0f, (isRedTeam ? 0f : 180f) + angle, 0f);
            body.transform.rotation = Quaternion.Slerp(body.transform.rotation, facing, 0.1f);
        }

        /// <summary>
        /// A shot on its way: a dash if it would pass beside him, and up or down for its height.
        /// beside is how far to his right it passes.
        /// </summary>
        private void MeetShot(float beside, float height, float sideways)
        {
            StopSkating();
            bool high = height > RiseHeight;
            float missing = Missing(beside, sideways);
            bool wide = Mathf.Abs(missing) > (high ? BodyReach : PadReach);

            // A dash starts from down, also the one for a high shot. He gets up out of it.
            bool canDash = Time.time - lastDashTime > dashCooldown;
            bool down = !high || (wide && canDash);
            playerInput.SlideInput.ServerValue = down;
            if (wide && canDash) DashTo(missing);
            GlideTo(beside);
        }

        /// <summary>Down on his spot. Closer than a dash is worth he leaves it: his pads reach further than that.</summary>
        private void HoldDown(float beside, float sideways)
        {
            StopSkating();
            playerInput.SlideInput.ServerValue = true;
            float missing = Missing(beside, sideways);
            if (Mathf.Abs(missing) > DashFrom && Time.time - lastDashTime > dashCooldown) DashTo(missing);
            GlideTo(beside);
        }

        /// <summary>
        /// What is still missing to a point beside him once he has glided out, or braked, to get
        /// as near as he can. Its sign is the way a dash has to go, and that is not always the
        /// side his spot is on: sliding towards it faster than he can brake he ends up past it,
        /// and a dash towards the spot would carry him further still.
        /// </summary>
        private static float Missing(float beside, float sideways)
        {
            float shortest = sideways / (BrakeDamping + SlideDrag);
            float longest = sideways / (NormalDamping + SlideDrag);
            return beside - Mathf.Clamp(beside, Mathf.Min(shortest, longest), Mathf.Max(shortest, longest));
        }

        /// <summary>A dash to his right for a positive number, to his left for a negative one.</summary>
        private void DashTo(float missing)
        {
            if (!body.IsSliding) return;   // next time: he is on his way down
            if (missing > 0f) Game.DashRight(body); else Game.DashLeft(body);
            lastDashTime = Time.time;
            legIn = 3;
        }

        private void GlideTo(float beside)
        {
            gliding = true;
            glideTo = body.transform.position + body.transform.right * beside;
        }

        /// <summary>
        /// Digs in just hard enough to end up on his spot. On every physics tick: a dash is so fast
        /// that a short one was over before he next thought about it.
        /// </summary>
        private void Brake()
        {
            if (body == null || rb == null) return;
            Vector3 right = body.transform.right;
            float beside = Vector3.Dot(glideTo - body.transform.position, right);
            float sideways = Vector3.Dot(rb.linearVelocity, right);
            float speed = Mathf.Abs(sideways);
            float drag = speed < 0.3f ? NormalDamping
                : beside * sideways <= 0f ? BrakeDamping
                : speed / Mathf.Max(Mathf.Abs(beside), 0.05f) - SlideDrag;
            SetDamping(Mathf.Clamp(drag, NormalDamping, BrakeDamping));
        }

        /// <summary>
        /// The leg he dashes off with stays out for a quarter of a second and leaves a gap a puck
        /// fits through, right beside him. Letting go of the slide for a single tick brings it
        /// back in at once, and he glides on with his pads closed.
        /// </summary>
        private void PullLegIn(bool thought)
        {
            if (legIn == 0) return;
            legIn--;
            try
            {
                if (legIn == 1)
                {
                    legInDown = playerInput.SlideInput.ServerValue;
                    playerInput.SlideInput.ServerValue = false;
                }
                else if (legIn == 0 && legInDown && !thought) playerInput.SlideInput.ServerValue = true;
            }
            catch { legIn = 0; }
        }

        /// <summary>
        /// On his skates to his spot, with the keys a player has: forwards and backwards, turned to
        /// the side by the lateral ones. Without letting go of those he can go one way and back.
        /// </summary>
        private void SkateTo(Vector3 toSpot)
        {
            playerInput.SlideInput.ServerValue = false;

            Vector3 to = body.transform.InverseTransformDirection(toSpot); to.y = 0f;
            Vector3 speed = body.transform.InverseTransformDirection(rb.linearVelocity); speed.y = 0f;
            float far = to.magnitude;
            Vector3 push = (far < 0.1f ? Vector3.zero : to / far * Mathf.Min(SkateSpeed, far * 4f)) - speed;
            if (push.magnitude < 0.15f) { StopSkating(); return; }

            SetDamping(SkateDamping);
            float turned = body.Laterality * 90f * Mathf.Deg2Rad;   // where his skates point now
            bool forwards = push.x * Mathf.Sin(turned) + push.z * Mathf.Cos(turned) >= 0f;
            if (!forwards) push = -push;
            float wanted = Mathf.Clamp(Mathf.Atan2(push.x, push.z) * Mathf.Rad2Deg / 90f, -1f, 1f);
            playerInput.LateralRightInput.ServerValue = wanted > body.Laterality + 0.1f;
            playerInput.LateralLeftInput.ServerValue = wanted < body.Laterality - 0.1f;
            playerInput.MoveInput.ServerValue = new Vector2(0f, forwards ? 1f : -1f);
        }

        private void StopSkating()
        {
            playerInput.LateralLeftInput.ServerValue = false;
            playerInput.LateralRightInput.ServerValue = false;
            playerInput.MoveInput.ServerValue = Vector2.zero;
        }

        /// <summary>The blade goes to where the shot comes into its reach, not to where the puck is now.</summary>
        private void StickToPath(Puck puck, Vector3 puckPos)
        {
            isSweeping = false;
            StickPositioner stick = controlledPlayer.StickPositioner;
            if (stick == null || puck.Rigidbody == null) return;

            Vector3 from = stick.RaycastOriginPosition;
            Vector3 velocity = puck.Rigidbody.linearVelocity;
            Vector3 at = puckPos;
            for (float t = 0.02f; t < 1.5f; t += 0.02f)
            {
                at = puckPos + velocity * t;
                at.y = Mathf.Max(0f, at.y - 0.5f * 9.81f * t * t);
                if ((at - from).sqrMagnitude < StickReach * StickReach) break;
            }

            Vector3 aim = Quaternion.Inverse(stick.transform.rotation) * (at - from);
            Vector2 min = playerInput.MinimumStickRaycastOriginAngle, max = playerInput.MaximumStickRaycastOriginAngle;
            float down = -Mathf.Atan2(aim.y, new Vector2(aim.x, aim.z).magnitude) * Mathf.Rad2Deg;
            float side = Mathf.Atan2(aim.x, aim.z) * Mathf.Rad2Deg;
            playerInput.StickRaycastOriginAngleInput.ServerValue = new Vector2(Mathf.Clamp(down, min.x, max.x), Mathf.Clamp(side, min.y, max.y));
        }

        /// <summary>Turned to the puck: all the way when it is in his crease, up to 45 degrees otherwise.</summary>
        private void FacePuck(Vector3 puckPos, Vector3 currentPos)
        {
            Vector3 toPuck = puckPos - currentPos;
            toPuck.y = 0f;
            if (toPuck.sqrMagnitude < 0.01f) return;

            bool inCrease = Vector3.Distance(puckPos, goalPos) < 3f;
            Vector3 out_ = isRedTeam ? Vector3.forward : Vector3.back;
            float angle = Vector3.SignedAngle(out_, toPuck, Vector3.up);
            if (!inCrease) angle = Mathf.Clamp(angle, -45f, 45f);
            Quaternion facing = Quaternion.Euler(0f, (isRedTeam ? 0f : 180f) + angle, 0f);
            body.transform.rotation = Quaternion.Slerp(body.transform.rotation, facing, 0.1f);
        }

        // Seconds before a shot is level with him that he starts to leave the angle for its path.
        // A second later he is all the way onto it.
        private const float ShotTrustFrom = 1.5f;
        private const float ShotMaxSeconds = 4f;    // slower than this to the net is no shot
        private const float ShotNetHalf = 1.25f;    // this far from the middle of the net and still worth a move: post, puck and a bit
        private const float ShotNetTop = 1.5f;      // both on a regulation net: see netSize
        private const float ShotReadTime = 0.2f;

        // Carried is within a metre of a blade and not going much faster or slower than its owner.
        private const float CarryRange = 1.0f;
        private const float CarrySpeed = 6f;

        // The puck's course as he last saw it, and for how long it has been free and going that way.
        private Vector3 watchedVelocity;
        private float watchedFor;

        /// <summary>
        /// Where a shot will be when it is level with him, and in how many seconds: for one that
        /// is past him already, where it crosses the goal line, and 0. False for a
        /// puck that isn't on its way to the net, and for one that somebody is carrying: that
        /// goes where the stick goes next, so it is played on the angle.
        ///
        /// He needs a moment to see a shot for what it is, and again when it is deflected. Until
        /// then he plays the angle too, like for any other puck.
        ///
        /// Straight on from the way it is going now: the ice barely slows a puck over the second
        /// or two this looks ahead, and a lofted shot keeps its heading while it is in the air.
        /// </summary>
        private bool ReadShot(Puck puck, Vector3 puckPos, Vector3 currentPos, out Vector3 passesAt, out float passesIn)
        {
            passesAt = puckPos;
            passesIn = 0f;

            // The rigidbody's own velocity where there is one; puckVelocity is a difference of
            // two sampled positions and is a tick behind.
            Vector3 velocity = puckVelocity;
            try { if (puck.Rigidbody != null) velocity = puck.Rigidbody.linearVelocity; } catch { }

            bool turned = FlatSqr(velocity - watchedVelocity) > 9f;
            watchedVelocity = velocity;
            watchedFor = turned || IsCarried(puckPos, velocity) ? 0f : watchedFor + _throttleDelta;
            if (watchedFor < ShotReadTime) return false;

            float inward = isRedTeam ? 1f : -1f;            // toward centre ice
            float closing = -velocity.z * inward;
            float puckDepth = (puckPos.z - goalPos.z) * inward;
            if (closing < 0.3f || puckDepth <= 0f || puckDepth > closing * ShotMaxSeconds) return false;

            float xAtLine = puckPos.x + velocity.x * puckDepth / closing;
            if (Mathf.Abs(xAtLine - goalPos.x) > ShotNetHalf * netSize.x) return false;
            float toLine = puckDepth / closing;
            if (puckPos.y + velocity.y * toLine - 0.5f * 9.81f * toLine * toLine > ShotNetTop * netSize.y) return false;

            // Level with him already, or between him and the line: it no longer passes him
            // anywhere, and where it is now is no path to move onto. A puck sent in along the
            // goal line is still metres outside the post then, and he used to dash out there
            // after it. What he can still cover is where it crosses the line.
            float goalieDepth = (currentPos.z - goalPos.z) * inward;
            bool stillToCome = puckDepth > goalieDepth;
            float ahead = stillToCome ? (puckDepth - goalieDepth) / closing : toLine;
            passesIn = stillToCome ? ahead : 0f;
            passesAt = puckPos + velocity * ahead;
            passesAt.y = Mathf.Max(0f, passesAt.y - 0.5f * 9.81f * ahead * ahead);
            return true;
        }

        private static float FlatSqr(Vector3 v) => v.x * v.x + v.z * v.z;

        /// <summary>
        /// True when another player has the puck: it is at their stick and moves along with them.
        /// One that flies past the stick of somebody in front of the net doesn't count.
        /// </summary>
        private bool IsCarried(Vector3 puckPos, Vector3 velocity)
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
                        if (p.IsReplay || p.Stick == null || p.PlayerBody == null) continue;
                        if (FlatSqr(p.Stick.BladeHandlePosition - puckPos) < CarryRange * CarryRange &&
                            FlatSqr(p.PlayerBody.Rigidbody.linearVelocity - velocity) < CarrySpeed * CarrySpeed) return true;
                    }
                    catch { continue; }
                }
                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// Straight back to his spot from outside the crease: up on his skates and backing in,
        /// facing the play. ReturnToCenter lines him up with small moves and is far too slow for it.
        /// </summary>
        private void SkateHome(Vector3 currentPos)
        {
            try
            {
                playerInput.StopInput.ServerValue = false;

                Vector3 toHome = goalPos - currentPos;
                toHome.z += isRedTeam ? 1.2f : -1.2f;
                toHome.y = 0f;
                Vector3 velocity = rb.linearVelocity;
                Vector3 wanted = toHome.normalized * SkateHomeSpeed;
                wanted.y = velocity.y;
                rb.linearVelocity = Vector3.Lerp(velocity, wanted, 0.3f);

                Quaternion facingOut = Quaternion.LookRotation(isRedTeam ? Vector3.forward : Vector3.back);
                body.transform.rotation = Quaternion.Slerp(body.transform.rotation, facingOut, 0.1f);
            }
            catch { }
        }
        private const float SkateHomeSpeed = 5.5f;

        private void ReturnToCenter(Vector3 currentPos, Vector3 gPos, bool redTeam)
        {
            if (playerInput == null || rb == null || body == null) return;
            try
            {
                Vector3 targetCenter = gPos;
                targetCenter.z += redTeam ? 1.2f : -1.2f;

                Vector3 toCenter = targetCenter - currentPos;
                toCenter.y = 0;

                float lateralDist = toCenter.x;
                float forwardDist = Mathf.Abs(toCenter.z);
                float lateralVelocity = 0f;
                try { lateralVelocity = rb.linearVelocity.x; } catch { }

                bool isSliding = false;
                try { isSliding = body.IsSliding; } catch { }

                bool isOvershooting = Mathf.Abs(lateralDist) < 1.5f &&
                                      ((lateralDist > 0 && lateralVelocity > 2f) ||
                                       (lateralDist < 0 && lateralVelocity < -2f));
                if (isOvershooting) isBrakingOvershoot = true;
                if (isBrakingOvershoot && Mathf.Abs(lateralVelocity) < 0.5f) isBrakingOvershoot = false;

                bool isPostDashStand = (Time.time - lastDashTime) < postDashStandDuration;

                // The last bit he skates. The moves below stop up to half a metre short.
                bool nearly = Mathf.Abs(lateralDist) <= 0.5f && forwardDist <= 0.6f;
                if (nearly && !isBrakingOvershoot && !isPostDashStand)
                {
                    SkateTo(toCenter);
                }
                else if (isBrakingOvershoot || isPostDashStand)
                {
                    try { playerInput.SlideInput.ServerValue = false; } catch { }
                }
                else if (Mathf.Abs(lateralDist) > 0.5f)
                {
                    try { playerInput.SlideInput.ServerValue = true; } catch { }
                    if (isSliding && Time.time - lastDashTime > dashCooldown)
                    {
                        try
                        {
                            bool dashRight = redTeam ? (lateralDist > 0) : (lateralDist < 0);
                            if (dashRight) Game.DashRight(body); else Game.DashLeft(body);
                            lastDashTime = Time.time;
                        }
                        catch { }
                    }
                }
                else
                {
                    try { playerInput.SlideInput.ServerValue = false; } catch { }
                }

                if (!nearly && !isSliding && forwardDist > 0.2f)
                {
                    try
                    {
                        bool needBackward = false, needForward = false;

                        if (toCenter.z > 0.2f)
                        {
                            if (redTeam) { playerInput.MoveInput.ServerValue = new Vector2(0f, 1f); needForward = true; }
                            else { playerInput.MoveInput.ServerValue = new Vector2(0f, -1f); needBackward = true; }
                        }
                        else if (toCenter.z < -0.2f)
                        {
                            if (redTeam) { playerInput.MoveInput.ServerValue = new Vector2(0f, -1f); needBackward = true; }
                            else { playerInput.MoveInput.ServerValue = new Vector2(0f, 1f); needForward = true; }
                        }

                        if (rb != null && (needBackward || needForward))
                        {
                            float moveSpeed = 3.0f;
                            Vector3 moveDir = toCenter.normalized; moveDir.y = 0;
                            Vector3 currentVel = rb.linearVelocity;
                            Vector3 targetVel = moveDir * moveSpeed; targetVel.y = currentVel.y;
                            rb.linearVelocity = Vector3.Lerp(currentVel, targetVel, 0.1f);
                        }
                    }
                    catch { }
                }
                else if (!nearly && !isSliding)
                {
                    try { playerInput.MoveInput.ServerValue = Vector2.zero; } catch { }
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

        /// <summary>
        /// End any routine whose phase is over.
        ///
        /// The intermission routine used to end only when a faceoff was seen. A shootout, or any
        /// server that goes straight from intermission into play, never shows one, so the goalie
        /// went on skating laps and spinning for the rest of the game. The goal reactions had the
        /// same gap on a smaller scale: they ran on a timer, into live play if it came early.
        /// </summary>
        private void DropRoutinesOutsideTheirPhase()
        {
            if (!isIntermission && !isSad && !isCelebrating) return;

            var gm = Game.GameManager;
            if (gm == null) return;
            GamePhase phase = gm.Phase;

            if (isIntermission && phase != GamePhase.Intermission) ExitIntermission();

            if ((isSad || isCelebrating) &&
                (phase == GamePhase.FaceOff || phase == GamePhase.Play || phase == GamePhase.Warmup))
            {
                isSad = false;
                isCelebrating = false;
                ResetInputs();
                try
                {
                    playerInput.LookInput.ServerValue = false;
                    SendLookInput(false);
                }
                catch { }
            }
        }

        private void ExitIntermission()
        {
            if (!isIntermission) return;
            isIntermission = false;
            intermissionBehavior = -1;
            ResetInputs();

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
