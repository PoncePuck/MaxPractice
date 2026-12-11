// PropCarry.cs - Picking up a practice prop, turning it in your hands, and putting it anywhere.
//
// The game lets players pick up its own props and carry them. The practice props - frozen
// cones, minefield cones, the passer, the mini net - get the same, with the controls of a
// game where you handle things:
//
//   * Point at one of your own practice props (the same pointing as "hold to remove") and
//     TAP Use to pick it up. Holding Use still removes it: a press let go before the hold
//     bar starts filling is a tap.
//   * It floats ahead of you along your view, the way the game carries its props, and goes
//     wherever you look.
//   * Hold Track and move the mouse to turn it: sideways spins it, up and down tips it
//     toward or away from you. The stick and the camera stay where they are meanwhile, and
//     the camera does not swing to the puck.
//   * The blade angle keys (the scroll wheel) push it away or pull it in. The blade angle
//     itself does not change while you carry.
//   * Press Use again to put it down. It stays exactly there - in the air, on its side,
//     against the boards - frozen like every practice prop. It never sinks into the ice.
//
// The carrier's client is the authority on where a held prop is, so it moves with their
// camera the moment they turn: this client draws it at the held pose straight away
// (TryGetHeldPose), and sends the pose to the server, which checks it and moves the anchor
// puck that everyone else sees (PropCarryNetwork). On a host the anchor itself is moved every
// frame, so there is nothing to draw ahead of.
//
// Only the owner can carry a prop, only in warmup, and only on a server that takes carry
// requests.

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

namespace MaxPractice
{
    internal static class PropCarry
    {
        private enum State { Idle, Holding, Settling }

        /// <summary>
        /// A press let go within this is a tap. The same 0.25 s PlayerInteraction waits before
        /// "hold to remove" shows any progress, so a tap never looks like the start of a hold.
        /// </summary>
        private const float TapSeconds = 0.25f;

        private const float MinDistance = 1f;
        private const float MaxDistance = 4f;
        private const float DistanceStep = 0.25f;

        /// <summary>
        /// How quickly the prop catches up with where it is held, per second. Quick enough to
        /// feel attached, slow enough to take the jerk out of a snapping camera - and everyone
        /// else sees these same poses.
        /// </summary>
        private const float Follow = 18f;

        private const float SendInterval = 1f / 30f;
        private const float SendMinMove = 0.002f;
        private const float SendMinAngle = 0.2f;

        /// <summary>
        /// After putting it down, keep drawing it where it was put until the server's copy has
        /// caught up, so it does not flick back along its path first.
        /// </summary>
        private const float SettleTimeout = 1.5f;
        private const float SettleMove = 0.03f;
        private const float SettleAngle = 2f;

        internal const string HeldLabel =
            "{Use} PUT DOWN   {Track} ROTATE   {Blade Angle Up} {Blade Angle Down} DISTANCE";

        private static State _state;
        private static PracticePropRemoval _held;
        private static Puck _anchor;
        private static ulong _anchorId;

        private static Quaternion _offset = Quaternion.identity;   // the prop's rotation relative to the view's heading
        private static Quaternion _heading = Quaternion.identity;  // last usable heading, for looking straight down
        private static float _distance = 2f;                       // camera to the prop's centre
        private static Bounds _box;                                // the prop in its anchor's frame, metres
        private static Vector3 _position;                          // the anchor pose being held and shown
        private static Quaternion _rotation = Quaternion.identity;
        private static int _advancedFrame = -1;

        private static float _nextSend;
        private static Vector3 _sentPosition;
        private static Quaternion _sentRotation = Quaternion.identity;
        private static bool _sentAny;

        private static float _settleStart;

        private static PracticePropRemoval _tapTarget;
        private static float _tapStart;

        private static int _iceMask = -1;
        private static bool _loggedFailure;

        /// <summary>The local player has a practice prop in their hands.</summary>
        internal static bool Holding => _state == State.Holding;

        /// <summary>Anything for the pointer patch to do: a carry going on, or a press to watch.</summary>
        internal static bool Busy => _state != State.Idle || _tapTarget != null;

        /// <summary>Turning the held prop: Track held down while carrying, with the mouse free to use.</summary>
        internal static bool IsRotating
        {
            get
            {
                if (_state != State.Holding) return false;
                InputAction track = InputManager.TrackAction;
                return track != null && track.IsInProgress() && !GlobalStateManager.UIState.IsGameMouseInputBlocked;
            }
        }

        // ------------------------------------------------------------------
        // Pointer
        // ------------------------------------------------------------------

        /// <summary>
        /// After the game (and PracticePropRemoval) picked what the local player is pointing at:
        /// while they carry a prop, the carry prompt is the target and Use puts it down;
        /// otherwise watch for a tap on one of their own props to pick it up.
        /// </summary>
        internal static void ProcessTarget(Player player, ref InteractionTarget target)
        {
            if (player == null) return;
            InputAction use = InputManager.UseAction;
            if (use == null) return;

            if (_state == State.Holding)
            {
                _tapTarget = null;

                // The game found nothing at all because the player cannot act right now
                // (typing, a menu, no body): leave that, and the prop waits in their hands.
                if (!CanInteract(player)) return;

                // On this frame's press the target is still the carry prompt, so the press is
                // spent on it rather than starting "hold to remove" on the prop just put down.
                if (use.WasPressedThisFrame()) Place();

                PlayerInput input = player.PlayerInput;
                target = new InteractionTarget(input != null && input.LookInput.ClientValue, true, null, string.Empty,
                    PracticePropCarryPrompt.Instance, 0f, true);
                return;
            }

            WatchForTap(player, target, use);
        }

        private static void WatchForTap(Player player, InteractionTarget target, InputAction use)
        {
            var pointed = target.HoldTarget as PracticePropRemoval;

            if (use.WasPressedThisFrame())
            {
                _tapTarget = pointed != null && pointed.CanCarry(player) ? pointed : null;
                _tapStart = Time.unscaledTime;

                // Pressed and let go inside one frame.
                if (_tapTarget != null && use.WasReleasedThisFrame())
                {
                    PracticePropRemoval tapped = _tapTarget;
                    _tapTarget = null;
                    PickUp(player, tapped);
                }
                return;
            }

            if (_tapTarget == null) return;

            // Looked away, or it has become a hold - which is "remove", and the game's to run.
            if (pointed != _tapTarget || Time.unscaledTime - _tapStart > TapSeconds)
            {
                _tapTarget = null;
                return;
            }

            if (use.WasReleasedThisFrame())
            {
                PracticePropRemoval tapped = _tapTarget;
                _tapTarget = null;
                PickUp(player, tapped);
            }
        }

        /// <summary>The game's own PlayerInteraction.CanInteract.</summary>
        private static bool CanInteract(Player player)
        {
            if (!InputUtils.IsGameplayInputAllowed() || !player.IsCharacterSpawned) return false;
            PlayerCamera camera = player.PlayerCamera;
            return camera != null && camera.IsEnabled;
        }

        // ------------------------------------------------------------------
        // Carrying
        // ------------------------------------------------------------------

        private static void PickUp(Player player, PracticePropRemoval removal)
        {
            if (removal == null || !removal.CanCarry(player)) return;
            Puck anchor = removal.AnchorPuck;
            if (!PropPose.TryGetId(anchor, out ulong id)) return;
            PlayerCamera camera = player.PlayerCamera;
            if (camera == null) return;

            // Start from exactly where the prop is drawn now. Once posed it sits at its anchor's
            // pose plus its fixed offset, so work the anchor pose back out of the drawn one and
            // nothing jumps when it switches over.
            Transform visual = removal.transform;
            var posable = removal.GetComponent<IPosableVisual>();
            Vector3 offset = posable != null ? posable.PosedOffset : Vector3.zero;
            Quaternion rotation = visual.rotation;
            Vector3 position = visual.position - rotation * offset;

            _box = MeasureInAnchorFrame(removal, position, rotation);

            Transform view = camera.transform;
            Quaternion bodyHeading = player.PlayerBody != null
                ? HeadingOf(player.PlayerBody.transform.forward, Quaternion.identity)
                : Quaternion.identity;
            _heading = HeadingOf(view.forward, bodyHeading);
            _offset = Quaternion.Inverse(_heading) * rotation;

            Vector3 centre = position + rotation * _box.center;
            _distance = Mathf.Clamp(Vector3.Distance(view.position, centre), MinDistance, MaxDistance);

            _position = position;
            _rotation = rotation;
            _anchor = anchor;
            _anchorId = id;
            _held = removal;
            _state = State.Holding;
            _advancedFrame = -1;
            _sentAny = false;
            _nextSend = 0f;

            PropCarryNetwork.SendBegin(id);
            // Straight away, so the server's anchor matches the drawn prop from the start.
            SendPose(true);
        }

        /// <summary>Put the held prop down where it is now.</summary>
        private static void Place()
        {
            if (_state != State.Holding) return;
            Advance();
            PropCarryNetwork.SendPlace(_anchorId, _position, _rotation);

            // A host moved the anchor on the spot.
            var nm = NetworkManager.Singleton;
            if (_state != State.Holding || nm == null || nm.IsServer)
            {
                Release();
                return;
            }

            _state = State.Settling;
            _settleStart = Time.unscaledTime;
        }

        private static void Release()
        {
            _state = State.Idle;
            _held = null;
            _anchor = null;
            _anchorId = 0UL;
            _advancedFrame = -1;
        }

        /// <summary>The server will not go along with this carry: let the prop go back to its copy.</summary>
        internal static void OnServerEnded(ulong propId)
        {
            if (_state != State.Idle && propId == _anchorId) Release();
        }

        /// <summary>Scroll while carrying: one step nearer or farther.</summary>
        internal static void Nudge(int direction)
        {
            if (_state != State.Holding || direction == 0) return;
            _distance = Mathf.Clamp(_distance + Math.Sign(direction) * DistanceStep, MinDistance, MaxDistance);
        }

        /// <summary>Pumped every frame from PracticeManager.</summary>
        internal static void Tick()
        {
            if (_state == State.Idle) return;

            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening || !PracticeHelpers.IsWarmup || _held == null
                || !PropPose.TryGetId(_anchor, out ulong id) || id != _anchorId)
            {
                Release();
                return;
            }

            if (_state == State.Settling)
            {
                Transform t = _anchor.transform;
                bool arrived = (t.position - _position).sqrMagnitude <= SettleMove * SettleMove
                               && Quaternion.Angle(t.rotation, _rotation) <= SettleAngle;
                if (arrived || Time.unscaledTime - _settleStart > SettleTimeout) Release();
                return;
            }

            Player player = PlayerRegistry.LocalPlayer;
            if (player == null || !player.IsCharacterSpawned || player.PlayerCamera == null)
            {
                // Lost the body (a position change, a respawn): put it down where it is.
                Place();
                return;
            }

            Turn();
            Advance();
            SendPose(false);
        }

        /// <summary>Track held: the mouse turns the prop, the side nearest you following it.</summary>
        private static void Turn()
        {
            if (!IsRotating) return;
            InputAction stick = InputManager.StickAction;
            if (stick == null) return;

            Vector2 delta = stick.ReadValue<Vector2>();
            if (float.IsNaN(delta.x) || float.IsNaN(delta.y) || delta == Vector2.zero) return;

            // Degrees per pixel, from the player's own look speed so it feels like their mouse.
            float speed = Mathf.Clamp(SettingsManager.LookSensitivity, 0.05f, 2f);

            // About the view's own axes: up for a spin, right for a tip. Applied on the left,
            // so they turn the prop as it is shown, not about whatever its own axes became.
            _offset = Quaternion.AngleAxis(-delta.x * speed, Vector3.up)
                      * Quaternion.AngleAxis(delta.y * speed, Vector3.right)
                      * _offset;
            _offset = Quaternion.Normalize(_offset);
        }

        /// <summary>Work out this frame's held pose, once.</summary>
        private static void Advance()
        {
            if (_state != State.Holding) return;
            int frame = Time.frameCount;
            if (_advancedFrame == frame) return;
            _advancedFrame = frame;

            Player player = PlayerRegistry.LocalPlayer;
            PlayerCamera camera = player != null ? player.PlayerCamera : null;
            if (camera == null) return;
            Transform view = camera.transform;

            // Ahead along the view, centred on it, turned with the heading - like the game's
            // carry (PropUtils.GetPoseInView), plus the player's own turn on top.
            _heading = HeadingOf(view.forward, _heading);
            Quaternion rotation = _heading * _offset;
            Vector3 position = view.position + view.forward * _distance - rotation * _box.center;
            position = KeepAboveIce(position, rotation, view.position);

            float blend = 1f - Mathf.Exp(-Follow * Time.unscaledDeltaTime);
            _position = Vector3.Lerp(_position, position, blend);
            _rotation = Quaternion.Slerp(_rotation, rotation, blend);
        }

        private static void SendPose(bool force)
        {
            if (_state != State.Holding) return;

            // A host moves the anchor itself, so it may as well every frame it changes.
            var nm = NetworkManager.Singleton;
            bool host = nm != null && nm.IsServer;

            if (!force && _sentAny)
            {
                if (!host && Time.unscaledTime < _nextSend) return;
                float minMove = host ? 0f : SendMinMove;
                float minAngle = host ? 0f : SendMinAngle;
                if ((_position - _sentPosition).sqrMagnitude <= minMove * minMove
                    && Quaternion.Angle(_rotation, _sentRotation) <= minAngle)
                {
                    return;
                }
            }

            _nextSend = Time.unscaledTime + SendInterval;
            _sentPosition = _position;
            _sentRotation = _rotation;
            _sentAny = true;
            PropCarryNetwork.SendPose(_anchorId, _position, _rotation);
        }

        /// <summary>
        /// The pose to draw a prop's visual at while this client carries it - ahead of the
        /// server. False for every other prop, and on a host, whose anchor is already there.
        /// </summary>
        internal static bool TryGetHeldPose(Puck anchor, out Vector3 position, out Quaternion rotation)
        {
            position = default;
            rotation = Quaternion.identity;
            if (_state == State.Idle || anchor == null || anchor != _anchor) return false;

            var nm = NetworkManager.Singleton;
            if (nm == null || nm.IsServer) return false;

            Advance();
            position = _position;
            rotation = _rotation;
            return true;
        }

        /// <summary>Where the carry prompt sits: above the prop as it is turned right now.</summary>
        internal static Vector3 PromptAnchor
        {
            get
            {
                if (_state == State.Idle) return Vector3.zero;
                float top = float.NegativeInfinity;
                ForEachCorner(_position, _rotation, corner => { if (corner.y > top) top = corner.y; });
                Vector3 centre = _position + _rotation * _box.center;
                return new Vector3(centre.x, top, centre.z);
            }
        }

        // ------------------------------------------------------------------
        // Shape
        // ------------------------------------------------------------------

        /// <summary>
        /// The prop's box (as PracticePropRemoval measured it) in its anchor's frame: what is
        /// centred on the view, and what is kept out of the ice.
        /// </summary>
        private static Bounds MeasureInAnchorFrame(PracticePropRemoval removal, Vector3 anchorPosition, Quaternion anchorRotation)
        {
            // Never measured: about the size of a cone.
            if (!removal.TryGetBounds(out Bounds local))
                return new Bounds(new Vector3(0f, 0.2f, 0f), new Vector3(0.4f, 0.4f, 0.4f));

            Transform t = removal.transform;
            Quaternion toAnchor = Quaternion.Inverse(anchorRotation);
            Vector3 min = local.min, max = local.max;
            Bounds box = default;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = new Vector3(
                    (i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z);
                Vector3 inAnchor = toAnchor * (t.TransformPoint(corner) - anchorPosition);
                if (i == 0) box = new Bounds(inAnchor, Vector3.zero);
                else box.Encapsulate(inAnchor);
            }
            return box;
        }

        private static void ForEachCorner(Vector3 position, Quaternion rotation, Action<Vector3> visit)
        {
            Vector3 min = _box.min, max = _box.max;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = new Vector3(
                    (i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z);
                visit(position + rotation * corner);
            }
        }

        /// <summary>Lift the prop so no corner of it is below the ice under it.</summary>
        private static Vector3 KeepAboveIce(Vector3 position, Quaternion rotation, Vector3 viewPosition)
        {
            if (_iceMask == -1) _iceMask = LayerMask.GetMask("Ice");
            if (_iceMask == 0) return position;

            float lowest = float.PositiveInfinity;
            Vector3 min = _box.min, max = _box.max;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = new Vector3(
                    (i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z);
                float y = (position + rotation * corner).y;
                if (y < lowest) lowest = y;
            }

            // Down from above both the prop and the player, so a prop pushed under the surface
            // still finds the ice it is under - and on a practice sheet, that sheet's ice.
            Vector3 from = new Vector3(position.x, Mathf.Max(position.y, viewPosition.y) + 1f, position.z);
            if (Physics.Raycast(from, Vector3.down, out RaycastHit hit, 60f, _iceMask, QueryTriggerInteraction.Ignore)
                && lowest < hit.point.y)
            {
                position.y += hit.point.y - lowest;
            }
            return position;
        }

        /// <summary>A view direction's heading: level, about world up. The fallback when looking straight up or down.</summary>
        private static Quaternion HeadingOf(Vector3 forward, Quaternion fallback)
        {
            Vector3 flat = new Vector3(forward.x, 0f, forward.z);
            if (flat.sqrMagnitude < 1e-4f) return fallback;
            return Quaternion.LookRotation(flat.normalized, Vector3.up);
        }

        // ------------------------------------------------------------------
        // Input
        // ------------------------------------------------------------------

        internal static bool IsLocal(PlayerInput input) =>
            input != null && input.Player != null && input.Player.IsLocalPlayer;

        /// <summary>A blade angle key while carrying: nearer or farther instead. True runs the game's own.</summary>
        internal static bool OnBladeAngle(PlayerInput input, int direction)
        {
            if (_state != State.Holding) return true;
            try
            {
                if (!IsLocal(input) || GlobalStateManager.UIState.IsGameMouseInputBlocked) return true;
                Nudge(direction);
                return false;
            }
            catch (Exception ex)
            {
                ReportFailure(ex);
                return true;
            }
        }

        internal static void Dispose()
        {
            Release();
            _tapTarget = null;
            PracticePropCarryPrompt.DestroyInstance();
        }

        internal static void ReportFailure(Exception ex)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            Debug.LogWarning("[MaxPractice] Prop carry failed: " + ex.Message);
        }
    }

    /// <summary>
    /// What the pointer shows while a practice prop is in the player's hands: the controls,
    /// over the prop. A hold target the game never finds itself (it has no collider); the
    /// pointer patch hands it over (PropCarry.ProcessTarget). It also keeps the prop wheel shut,
    /// which only opens on a press with nothing targeted. Holding Use on it does nothing - the
    /// press that starts a hold has already put the prop down.
    /// </summary>
    internal sealed class PracticePropCarryPrompt : HoldInteractable
    {
        private static PracticePropCarryPrompt _instance;

        internal static PracticePropCarryPrompt Instance
        {
            get
            {
                if (_instance != null) return _instance;
                try
                {
                    // Not part of any scene, so a scene load does not take it.
                    var go = new GameObject("MaxPractice_CarryPrompt") { hideFlags = HideFlags.HideAndDontSave };
                    _instance = go.AddComponent<PracticePropCarryPrompt>();
                }
                catch (Exception ex)
                {
                    PropCarry.ReportFailure(ex);
                    _instance = null;
                }
                return _instance;
            }
        }

        internal static void DestroyInstance()
        {
            if (_instance != null) Destroy(_instance.gameObject);
            _instance = null;
        }

        public override string Label => PropCarry.HeldLabel;

        public override Vector3 Anchor => PropCarry.PromptAnchor;

        public override bool CanHold(Player player) => false;
    }

    /// <summary>
    /// While carrying, Track turns the prop instead of following the puck - so the camera does
    /// not swing to the puck - and the stick holds still while the mouse is turning the prop.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInput), "UpdateInputs")]
    internal static class PropCarryStickPatch
    {
        private static void Prefix(PlayerInput __instance, out Vector2 __state)
        {
            __state = default;
            if (!PropCarry.Holding) return;
            try { __state = __instance.StickRaycastOriginAngleInput.ClientValue; }
            catch (Exception ex) { PropCarry.ReportFailure(ex); }
        }

        private static void Postfix(PlayerInput __instance, Vector2 __state)
        {
            if (!PropCarry.Holding) return;
            try
            {
                if (!PropCarry.IsLocal(__instance)) return;
                if (PropCarry.IsRotating) __instance.StickRaycastOriginAngleInput.ClientValue = __state;
                __instance.TrackInput.ClientValue = false;
            }
            catch (Exception ex) { PropCarry.ReportFailure(ex); }
        }
    }

    /// <summary>While the mouse is turning a held prop, the camera holds still too.</summary>
    [HarmonyPatch(typeof(PlayerInput), nameof(PlayerInput.UpdateLookAngle))]
    internal static class PropCarryLookPatch
    {
        private static bool Prefix(PlayerInput __instance)
        {
            if (!PropCarry.IsRotating) return true;
            try { return !PropCarry.IsLocal(__instance); }
            catch (Exception ex)
            {
                PropCarry.ReportFailure(ex);
                return true;
            }
        }
    }

    /// <summary>Scroll up while carrying: push the prop away. See PropCarry.OnBladeAngle.</summary>
    [HarmonyPatch(typeof(PlayerInput), "OnBladeAngleUpActionPerformed")]
    internal static class PropCarryFartherPatch
    {
        private static bool Prefix(PlayerInput __instance) => PropCarry.OnBladeAngle(__instance, 1);
    }

    /// <summary>Scroll down while carrying: pull the prop in. See PropCarry.OnBladeAngle.</summary>
    [HarmonyPatch(typeof(PlayerInput), "OnBladeAngleDownActionPerformed")]
    internal static class PropCarryNearerPatch
    {
        private static bool Prefix(PlayerInput __instance) => PropCarry.OnBladeAngle(__instance, -1);
    }
}
