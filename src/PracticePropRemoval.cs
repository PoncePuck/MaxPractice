// PracticePropRemoval.cs - "HOLD F TO REMOVE" on MaxPractice's props, like the game's own.
//
// The game's props carry a PropRemoval (a HoldInteractable): look at one you put down, hold
// Use, and it goes. PlayerInteraction finds it by casting a ray from the camera and walking up
// from whatever collider the ray stops at.
//
// The practice props - frozen cones, minefield cones, the passer, the mini net - get the same
// prompt from PracticePropRemoval, a HoldInteractable of their own on each prop's visual:
//
//   * Pointing. A practice prop is a visual riding a frozen anchor puck, and a pure client
//     builds it with no colliders at all (physics belongs to the server, and colliders on a
//     client would fight the replicated puck), so the game's ray goes straight through it.
//     A postfix on PlayerInteraction.FindTarget adds the missing test: the same camera ray
//     against each prop's box, stopped by anything solid in front, the way the game's ray
//     would be. On a host the cone and net colliders exist, and the game's own ray finds the
//     component without help.
//
//   * Who. Only the player who put the prop down - the owner the server announces with each
//     prop (PropNetwork) - and only in warmup, like everything else in the mod.
//
//   * Removing. A finished hold sends the anchor puck's id to the server (PropRemovalNetwork),
//     which checks that the sender owns it and takes that one prop away (PlayerProps). A cone
//     that was the last one left from a /cones or /minefield use gives that use back, so the
//     wheel's count goes down the way it does for the game's props. The passer goes the way
//     /unpass takes it, pass point and all.
//
// A server too old for this sends no prop wheel state, and the prompt is only offered while it
// does (see PropRemovalNetwork.CanRequest), so nobody holds F at a cone that will never go away.
//
// The same prompt is where a TAP picks the prop up instead (PropCarry): a press let go before
// the hold bar starts filling.

using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace MaxPractice
{
    public sealed class PracticePropRemoval : HoldInteractable
    {
        /// <summary>Every prompt on the ice, for the pointer test. Only ever more than a handful in a full minefield.</summary>
        internal static readonly List<PracticePropRemoval> Live = new List<PracticePropRemoval>();

        /// <summary>How far the game's own interaction ray reaches (InteractionUtils).</summary>
        private const float Reach = 3f;

        /// <summary>
        /// After a request goes out the prompt stays down this long, so it does not come straight
        /// back while the server is still removing the prop.
        /// </summary>
        private const float RequestGrace = 2f;

        private Puck _anchor;
        private Player _owner;
        private Bounds _bounds;          // the prop's model, in this transform's space
        private bool _hasBounds;
        private float _requestedAt = float.NegativeInfinity;

        private static int _blockingLayers;
        private static bool _haveLayers;
        private static bool _loggedFailure;

        /// <summary>
        /// A tap picks the prop up (PropCarry), so say so - but only where the server takes
        /// carry requests; elsewhere a hold is all there is.
        /// </summary>
        public override string Label => PropCarryNetwork.CanCarry
            ? "{Use} PICK UP / HOLD TO REMOVE"
            : "HOLD {Use} TO REMOVE";

        /// <summary>The anchor puck this prop rides.</summary>
        internal Puck AnchorPuck => _anchor;

        /// <summary>The prop's measured box, in this transform's space.</summary>
        internal bool TryGetBounds(out Bounds bounds)
        {
            bounds = _bounds;
            return _hasBounds;
        }

        /// <summary>Whether <paramref name="player"/> may pick this prop up: everything a hold needs, and a server that takes it.</summary>
        internal bool CanCarry(Player player) => CanHold(player) && PropCarryNetwork.CanCarry;

        /// <summary>Where the prompt sits: the top of the prop, like the game's Prop.Top.</summary>
        public override Vector3 Anchor => _hasBounds
            ? transform.TransformPoint(new Vector3(_bounds.center.x, _bounds.max.y, _bounds.center.z))
            : transform.position;

        /// <summary>
        /// Put the prompt on a prop's visual root, or refresh the one already there. Safe to call
        /// on every re-apply: PropNetwork re-announces props every few seconds, and that is how a
        /// prop built before its owner's Player replicated eventually learns who owns it.
        /// </summary>
        internal static void Attach(GameObject visualRoot, Puck anchor, Player owner)
        {
            // A dedicated server has nobody looking at anything.
            if (visualRoot == null || anchor == null || !PropStyle.HasGraphics) return;

            var removal = visualRoot.GetComponent<PracticePropRemoval>();
            if (removal == null) removal = visualRoot.AddComponent<PracticePropRemoval>();

            removal._anchor = anchor;
            if (owner != null) removal._owner = owner;
            if (!removal._hasBounds) removal.Measure();
        }

        private void Awake()
        {
            Completed += OnCompleted;
        }

        private void OnEnable()
        {
            if (!Live.Contains(this)) Live.Add(this);
        }

        private void OnDisable()
        {
            Live.Remove(this);
        }

        public override bool CanHold(Player player)
        {
            if (!base.CanHold(player)) return false;
            if (player == null || _owner == null || player != _owner) return false;
            if (_anchor == null) return false;
            if (Time.unscaledTime - _requestedAt < RequestGrace) return false;
            if (!PracticeHelpers.IsWarmup) return false;
            return PropRemovalNetwork.CanRequest;
        }

        private void OnCompleted()
        {
            if (_anchor == null) return;
            _requestedAt = Time.unscaledTime;
            PropRemovalNetwork.RequestRemove(_anchor);
        }

        /// <summary>True when a collider belongs to this prop - its anchor puck or anything riding it.</summary>
        private bool IsPartOf(Collider collider) =>
            collider != null && _anchor != null && collider.transform.IsChildOf(_anchor.transform);

        // ------------------------------------------------------------------
        // Shape
        // ------------------------------------------------------------------

        /// <summary>
        /// The box the pointer test hits: every mesh in the model, in this transform's own space,
        /// so it turns and tilts with the prop. Includes a mini net frame drawn straight from the
        /// rink's batch (BatchedPartDrawer), which has no MeshFilter to measure.
        /// </summary>
        private void Measure()
        {
            Bounds bounds = default;
            bool any = false;
            Matrix4x4 toLocal = transform.worldToLocalMatrix;

            foreach (MeshFilter filter in GetComponentsInChildren<MeshFilter>(true))
            {
                if (filter == null || filter.sharedMesh == null || filter.GetComponent<MeshRenderer>() == null) continue;
                Encapsulate(ref bounds, ref any, toLocal * filter.transform.localToWorldMatrix, filter.sharedMesh.bounds);
            }

            foreach (BatchedPartDrawer drawer in GetComponentsInChildren<BatchedPartDrawer>(true))
            {
                if (drawer == null || drawer.Mesh == null) continue;
                Matrix4x4 toProp = toLocal * drawer.transform.localToWorldMatrix * drawer.Offset;
                for (int i = 0; i < drawer.SliceCount; i++)
                {
                    int subMesh = drawer.FirstSubMesh + i;
                    if (subMesh < 0 || subMesh >= drawer.Mesh.subMeshCount) continue;
                    Encapsulate(ref bounds, ref any, toProp, drawer.Mesh.GetSubMesh(subMesh).bounds);
                }
            }

            if (!any || bounds.size.sqrMagnitude < 1e-6f) return;
            _bounds = bounds;
            _hasBounds = true;
        }

        private static void Encapsulate(ref Bounds into, ref bool any, Matrix4x4 matrix, Bounds local)
        {
            Vector3 min = local.min, max = local.max;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = matrix.MultiplyPoint3x4(new Vector3(
                    (i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z));
                if (!any) { into = new Bounds(corner, Vector3.zero); any = true; }
                else into.Encapsulate(corner);
            }
        }

        /// <summary>Where a world ray first enters the prop's box, as a distance along the ray.</summary>
        private bool TryHit(Vector3 origin, Vector3 direction, out float distance)
        {
            distance = float.PositiveInfinity;
            if (!_hasBounds) return false;

            Transform t = transform;
            Vector3 localDirection = t.InverseTransformVector(direction);
            if (localDirection.sqrMagnitude < 1e-12f) return false;

            var ray = new Ray(t.InverseTransformPoint(origin), localDirection);
            if (!_bounds.IntersectRay(ray, out float along)) return false;

            // Measured back in world space: the prop root carries the anchor's scale correction.
            distance = Vector3.Distance(origin, t.TransformPoint(ray.GetPoint(Mathf.Max(0f, along))));
            return true;
        }

        // ------------------------------------------------------------------
        // Pointing
        // ------------------------------------------------------------------

        /// <summary>
        /// The layers that stop the game's interaction ray, read from the game so the two agree.
        /// The fallback is the same list as of this build.
        /// </summary>
        private static int BlockingLayers
        {
            get
            {
                if (_haveLayers) return _blockingLayers;
                _haveLayers = true;
                try
                {
                    FieldInfo layersField = typeof(InteractionUtils).GetField("BlockingLayers",
                        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                    if (layersField != null && layersField.GetValue(null) is int mask) _blockingLayers = mask;
                }
                catch { }

                if (_blockingLayers == 0)
                {
                    _blockingLayers = ~LayerMask.GetMask("Interactable", "Ignore Raycast", "Player", "Player Mesh",
                        "Stick", "Puck Trigger", "Zone", "Goal Trigger", "Goal Player Collider", "Goal Net Cloth");
                }
                return _blockingLayers;
            }
        }

        /// <summary>
        /// After the game has picked what the local player is pointing at: if it is one of the
        /// player's own practice props, nearer than whatever the game found, make that the hold
        /// target. Runs every frame for the local player only, and only does anything while
        /// there are practice props out.
        /// </summary>
        internal static void Retarget(Player player, ref InteractionTarget target)
        {
            if (Live.Count == 0 || player == null) return;

            // Things the game ranks above a hold: carrying a prop, pointing at a control panel.
            if (!target.IsPointing || target.IsCarrying || target.HasInteractable) return;

            // The game's own ray found one of ours (a host builds cone and net colliders).
            if (target.HoldTarget is PracticePropRemoval) return;

            if (!PracticeHelpers.IsWarmup) return;

            var camera = player.PlayerCamera;
            if (camera == null) return;
            Transform view = camera.transform;
            Vector3 origin = view.position;
            Vector3 direction = view.forward;

            // The nearest practice prop of ANYONE's: someone else's cone in front of yours hides
            // yours, as its collider would.
            PracticePropRemoval nearest = null;
            float nearestDistance = Reach;
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                PracticePropRemoval removal = Live[i];
                if (removal == null) { Live.RemoveAt(i); continue; }
                if (removal.TryHit(origin, direction, out float distance) && distance <= nearestDistance)
                {
                    nearest = removal;
                    nearestDistance = distance;
                }
            }

            if (nearest == null || !nearest.CanHold(player)) return;

            // Anything solid before it - the boards, a game prop, another cone's anchor puck -
            // stops the ray first, exactly as it would stop the game's. That includes a game
            // prop the game itself picked: if that one is nearer, it keeps the prompt.
            if (Physics.Raycast(origin, direction, out RaycastHit hit, nearestDistance, BlockingLayers, QueryTriggerInteraction.Ignore)
                && !nearest.IsPartOf(hit.collider))
            {
                return;
            }

            target = new InteractionTarget(true, true, null, string.Empty, nearest, 0f, false);
        }

        internal static void ReportFailure(Exception ex)
        {
            if (_loggedFailure) return;
            _loggedFailure = true;
            Debug.LogWarning("[MaxPractice] Prop removal pointer check failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Practice props have no colliders on a pure client, so the game's interaction ray cannot
    /// see them - this adds them to what the local player can point at. See PracticePropRemoval.
    /// </summary>
    [HarmonyPatch(typeof(PlayerInteraction), "FindTarget")]
    internal static class PracticePropPointPatch
    {
        private static void Postfix(Player ___player, ref InteractionTarget __result)
        {
            if (PracticePropRemoval.Live.Count == 0 && !PropCarry.Busy) return;

            try { PracticePropRemoval.Retarget(___player, ref __result); }
            catch (Exception ex) { PracticePropRemoval.ReportFailure(ex); }

            // Then a tap on one to pick it up, or the carry prompt while one is held.
            try { PropCarry.ProcessTarget(___player, ref __result); }
            catch (Exception ex) { PropCarry.ReportFailure(ex); }
        }
    }
}
