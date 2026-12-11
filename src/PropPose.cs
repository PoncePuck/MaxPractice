// PropPose.cs - Which practice props a player has carried and set down by hand.
//
// A practice prop's visual normally keeps itself tidy on its anchor puck: a cone stands
// straight up whatever its puck does, and the passer and the mini net take only their
// heading from it (the passer its lob tilt too). That is right for a prop dropped by a
// command.
//
// A prop someone has carried (PropCarry) has to stay exactly as they left it - turned,
// tipped, on its side, up in the air - so its visual takes the anchor puck's WHOLE pose
// instead. "Posed" is that switch, one prop at a time:
//
//   * The server keeps the set, by the anchor puck's NetworkObjectId. A prop becomes posed
//     when someone picks it up. The passer stops being posed when it swings round for its
//     next pass (PracticeHelpers.AimShooter), which puts it back to a plain heading.
//   * Clients read the set off the prop announcement (PropNetwork), as a trailer that older
//     clients never read.
//   * While the local player carries a prop, its visual is drawn where THEY are holding it,
//     ahead of the server (PropCarry.TryGetHeldPose).
//
// A posed visual sits rigidly on its anchor at the same offset an upright one uses
// (IPosableVisual.PosedOffset), so becoming posed does not move it.

using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    /// <summary>A prop visual that can sit rigidly on its anchor puck once posed.</summary>
    internal interface IPosableVisual
    {
        /// <summary>Where the visual sits in its anchor puck's frame, in metres, when posed.</summary>
        Vector3 PosedOffset { get; }
    }

    internal static class PropPose
    {
        private static readonly HashSet<ulong> _posed = new HashSet<ulong>();
        private static readonly List<ulong> _stale = new List<ulong>();

        internal static bool TryGetId(Puck anchor, out ulong id)
        {
            id = 0UL;
            if (anchor == null) return false;
            NetworkObject netObj = anchor.NetworkObject;
            if (netObj == null || !netObj.IsSpawned) return false;
            id = netObj.NetworkObjectId;
            return true;
        }

        internal static bool IsPosed(ulong id) => _posed.Contains(id);

        internal static bool IsPosed(Puck anchor) =>
            _posed.Count > 0 && TryGetId(anchor, out ulong id) && _posed.Contains(id);

        /// <summary>
        /// Server: mark or clear one prop. Pushes the prop announcement out early when it
        /// changed, so clients switch the visual over without waiting for the next interval.
        /// </summary>
        internal static void Set(Puck anchor, bool posed)
        {
            if (!TryGetId(anchor, out ulong id)) return;
            bool changed = posed ? _posed.Add(id) : _posed.Remove(id);
            if (changed) PropNetwork.Announce();
        }

        /// <summary>Server: a prop is going away. Called while its id still means something.</summary>
        internal static void Forget(Puck anchor)
        {
            if (TryGetId(anchor, out ulong id)) _posed.Remove(id);
        }

        /// <summary>Client: what the server announced for one prop.</summary>
        internal static void Receive(ulong id, bool posed)
        {
            if (posed) _posed.Add(id);
            else _posed.Remove(id);
        }

        /// <summary>
        /// Drop ids that no longer belong to a spawned puck. Ids are recycled, and a stale
        /// one would make some later prop's visual follow its puck's rotation.
        /// </summary>
        internal static void Prune()
        {
            if (_posed.Count == 0) return;
            var nm = NetworkManager.Singleton;
            if (nm == null || nm.SpawnManager == null) { _posed.Clear(); return; }

            _stale.Clear();
            foreach (ulong id in _posed)
            {
                if (!nm.SpawnManager.SpawnedObjects.TryGetValue(id, out NetworkObject netObj) || netObj == null)
                {
                    _stale.Add(id);
                    continue;
                }

                // On the server the registry says for certain whether it is still a prop.
                if (nm.IsServer)
                {
                    Puck puck = netObj.GetComponent<Puck>();
                    if (puck == null || !MaxPracticePlugin.PropPucks.ContainsKey(puck)) _stale.Add(id);
                }
            }
            for (int i = 0; i < _stale.Count; i++) _posed.Remove(_stale[i]);
        }

        internal static void Clear() => _posed.Clear();

        /// <summary>
        /// The anchor pose a posed visual sits on, or false when the visual should keep
        /// itself upright as usual. The local player's held pose while they carry the prop,
        /// otherwise the anchor puck's own transform.
        /// </summary>
        internal static bool TryGetPose(Puck anchor, Transform anchorTransform, out Vector3 position, out Quaternion rotation)
        {
            if (PropCarry.TryGetHeldPose(anchor, out position, out rotation)) return true;

            if (anchorTransform == null || !IsPosed(anchor))
            {
                position = default;
                rotation = Quaternion.identity;
                return false;
            }

            position = anchorTransform.position;
            rotation = anchorTransform.rotation;
            return true;
        }
    }
}
