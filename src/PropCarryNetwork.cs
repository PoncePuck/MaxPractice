// PropCarryNetwork.cs - Carrying a practice prop: the wire, and the server's half.
//
// The player holding a prop decides where it is (PropCarry). They see it move with their
// own camera the moment they turn, and the server takes their word for the pose within
// limits: their own prop, in warmup, within reach of them, and on the rink. Three requests:
//
//   * Begin: they picked it up. The server marks it posed (PropPose), so every visual of it
//     starts taking the anchor puck's whole rotation, and remembers who has it - one prop
//     per player.
//   * Pose: where it is now, up to 30 times a second while it moves.
//   * Place: where they put it down. The anchor stays frozen there like any practice prop,
//     and a passer takes its pass point along.
//
// The server answers only to stop a carry it will not go along with (End): a prop that is
// not theirs, out of reach, or gone. The client then lets the prop go back to where the
// server has it.
//
// A client only offers to pick up when the server has shown it takes these requests: the
// pose trailer on the prop announcement (PropNetwork) is that sign. A host is its own server
// and calls straight through.

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    internal static class PropCarryNetwork
    {
        private const string RequestMessage = "MaxPractice.PropCarry";
        private const string EndMessage = "MaxPractice.PropCarryEnd";
        private const byte WireVersion = 1;

        internal enum Op : byte
        {
            Begin = 0,   // no pose
            Pose = 1,    // pose follows
            Place = 2    // pose follows
        }

        private const int PoseBytes = 3 * sizeof(float) + 4 * sizeof(float);
        private const int RequestBytes = sizeof(byte) + sizeof(byte) + sizeof(ulong) + PoseBytes;
        private const int EndBytes = sizeof(byte) + sizeof(ulong);

        /// <summary>
        /// How far from the player's body a prop may be when they pick it up. The pointer
        /// reaches 3 m from the camera, which rides above and behind the body; the rest is
        /// slack for latency.
        /// </summary>
        private const float BeginReach = 6f;

        /// <summary>
        /// How far from the player's body a held prop may be. The client holds it at most
        /// 4 m from the camera; the rest covers a player skating flat out on a laggy link.
        /// </summary>
        private const float HoldReach = 10f;

        // Kept this far inside the range the game can replicate a puck's position in
        // (SheetLayout.SyncRange*), where that range applies at all - see ClampToRink.
        private const float WireMargin = 0.5f;

        /// <summary>
        /// How far under the ice an anchor may sit. The carrier's client keeps every corner
        /// of the prop above the ice, and the anchor is at the prop's base, so an honest
        /// pose is never below it; this is slack for the two disagreeing on the ice height.
        /// </summary>
        private const float BelowIceSlack = 0.1f;

        private const float PruneInterval = 2f;

        private static bool _requestHandlerRegistered;
        private static bool _endHandlerRegistered;
        private static float _nextPrune;

        /// <summary>Server: who is carrying what, by the key every command files a player's props under.</summary>
        private static readonly Dictionary<ulong, Puck> _carried = new Dictionary<ulong, Puck>();
        private static readonly List<ulong> _ended = new List<ulong>();

        /// <summary>Client: the server has announced props with the pose trailer, so it takes carry requests.</summary>
        internal static bool ServerTakesCarry { get; private set; }

        /// <summary>Whether a carry request would be heard right now.</summary>
        internal static bool CanCarry
        {
            get
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsListening) return false;
                if (nm.IsServer) return true;
                return ServerTakesCarry && PropWheelNetwork.HearingServer;
            }
        }

        /// <summary>Client: seen on a prop announcement.</summary>
        internal static void NoteServerTakesCarry() => ServerTakesCarry = true;

        /// <summary>Server: whether someone has this prop in their hands right now.</summary>
        internal static bool IsCarried(Puck puck)
        {
            if (puck == null || _carried.Count == 0) return false;
            foreach (var kvp in _carried)
            {
                if (kvp.Value == puck) return true;
            }
            return false;
        }

        /// <summary>Pumped every frame from PracticeManager, on servers and clients.</summary>
        internal static void Tick()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening)
            {
                ResetState();
                return;
            }

            RegisterHandlers(nm);

            if (Time.unscaledTime >= _nextPrune)
            {
                _nextPrune = Time.unscaledTime + PruneInterval;
                PropPose.Prune();
            }

            if (nm.IsServer) ServerTick();
        }

        internal static void Shutdown()
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm != null && nm.CustomMessagingManager != null)
                {
                    if (_requestHandlerRegistered) nm.CustomMessagingManager.UnregisterNamedMessageHandler(RequestMessage);
                    if (_endHandlerRegistered) nm.CustomMessagingManager.UnregisterNamedMessageHandler(EndMessage);
                }
            }
            catch { }

            ResetState();
        }

        private static void ResetState()
        {
            _requestHandlerRegistered = false;
            _endHandlerRegistered = false;
            _nextPrune = 0f;
            _carried.Clear();
            ServerTakesCarry = false;
            PropPose.Clear();
        }

        private static void RegisterHandlers(NetworkManager nm)
        {
            if (nm.CustomMessagingManager == null) return;
            try
            {
                if (nm.IsServer && !_requestHandlerRegistered)
                {
                    nm.CustomMessagingManager.RegisterNamedMessageHandler(RequestMessage, OnRequest);
                    _requestHandlerRegistered = true;
                }
                if (!nm.IsServer && !_endHandlerRegistered)
                {
                    nm.CustomMessagingManager.RegisterNamedMessageHandler(EndMessage, OnEnd);
                    _endHandlerRegistered = true;
                }
            }
            catch (Exception ex)
            {
                _requestHandlerRegistered = _endHandlerRegistered = true;   // do not retry every frame
                Debug.LogWarning($"[MaxPractice] Could not register the prop carry handlers: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        internal static void SendBegin(ulong propId) => Send(Op.Begin, propId, Vector3.zero, Quaternion.identity);

        internal static void SendPose(ulong propId, Vector3 position, Quaternion rotation) =>
            Send(Op.Pose, propId, position, rotation);

        internal static void SendPlace(ulong propId, Vector3 position, Quaternion rotation) =>
            Send(Op.Place, propId, position, rotation);

        private static void Send(Op op, ulong propId, Vector3 position, Quaternion rotation)
        {
            if (!CanCarry) return;
            var nm = NetworkManager.Singleton;

            // A host is the server: no message to itself.
            if (nm.IsServer)
            {
                Handle(nm.LocalClientId, op, propId, position, rotation);
                return;
            }

            if (nm.CustomMessagingManager == null) return;
            try
            {
                using (var writer = new FastBufferWriter(RequestBytes, Allocator.Temp))
                {
                    writer.WriteValueSafe(WireVersion);
                    writer.WriteValueSafe((byte)op);
                    writer.WriteValueSafe(propId);
                    if (op != Op.Begin)
                    {
                        writer.WriteValueSafe(position.x);
                        writer.WriteValueSafe(position.y);
                        writer.WriteValueSafe(position.z);
                        writer.WriteValueSafe(rotation.x);
                        writer.WriteValueSafe(rotation.y);
                        writer.WriteValueSafe(rotation.z);
                        writer.WriteValueSafe(rotation.w);
                    }
                    nm.CustomMessagingManager.SendNamedMessage(RequestMessage, NetworkManager.ServerClientId, writer,
                        NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send the prop carry request: {ex.Message}");
            }
        }

        private static void OnEnd(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                if (senderClientId != NetworkManager.ServerClientId) return;
                reader.ReadValueSafe(out byte version);
                if (version != WireVersion) return;
                reader.ReadValueSafe(out ulong propId);
                PropCarry.OnServerEnded(propId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Malformed prop carry message: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // Server
        // ------------------------------------------------------------------

        private static void OnRequest(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;

                reader.ReadValueSafe(out byte version);
                if (version != WireVersion) return;
                reader.ReadValueSafe(out byte rawOp);
                reader.ReadValueSafe(out ulong propId);

                var op = (Op)rawOp;
                Vector3 position = Vector3.zero;
                Quaternion rotation = Quaternion.identity;
                if (op == Op.Pose || op == Op.Place)
                {
                    reader.ReadValueSafe(out float px);
                    reader.ReadValueSafe(out float py);
                    reader.ReadValueSafe(out float pz);
                    reader.ReadValueSafe(out float rx);
                    reader.ReadValueSafe(out float ry);
                    reader.ReadValueSafe(out float rz);
                    reader.ReadValueSafe(out float rw);
                    position = new Vector3(px, py, pz);
                    rotation = new Quaternion(rx, ry, rz, rw);
                }
                else if (op != Op.Begin)
                {
                    return;
                }

                Handle(senderClientId, op, propId, position, rotation);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Malformed prop carry request: {ex.Message}");
            }
        }

        /// <summary>
        /// Carry out a request from the player on <paramref name="clientId"/>. A request that
        /// cannot be honoured stops their carry (End) and changes nothing.
        /// </summary>
        private static void Handle(ulong clientId, Op op, ulong propId, Vector3 position, Quaternion rotation)
        {
            if (FakePlayerDetector.IsAnyFakeClientId(clientId)) return;

            Player player = Game.Players?.GetPlayerByClientId(clientId);
            if (player == null) return;

            ulong steam = PracticeHelpers.GetSteamIdFromPlayer(player);
            if (steam == 0) steam = clientId;

            if (!PracticeHelpers.IsWarmup
                || !TryGetOwnProp(steam, propId, out Puck puck, out PropKind kind)
                || !player.IsCharacterSpawned
                || player.PlayerBody == null)
            {
                Refuse(clientId, steam, propId);
                return;
            }

            Vector3 body = player.PlayerBody.transform.position;

            if (op == Op.Begin)
            {
                if ((puck.transform.position - body).sqrMagnitude > BeginReach * BeginReach)
                {
                    Refuse(clientId, steam, propId);
                    return;
                }

                // One prop at a time: picking up another lets go of the first where it is.
                if (_carried.TryGetValue(steam, out Puck other) && other != puck) EndCarry(steam);
                _carried[steam] = puck;
                Freeze(puck);
                PropPose.Set(puck, true);
                return;
            }

            // Pose and Place only for the prop they picked up.
            if (!_carried.TryGetValue(steam, out Puck held) || held != puck)
            {
                Refuse(clientId, steam, propId);
                return;
            }

            if (!TrySanitise(ref position, ref rotation) || (position - body).sqrMagnitude > HoldReach * HoldReach)
            {
                // Out of reach or garbage: leave the prop where it last was, and say so.
                Refuse(clientId, steam, propId);
                return;
            }

            // Within reach, so on the carrier's sheet: keep it on that sheet's rink.
            position = ClampToRink(position, body);

            ApplyPose(puck, position, rotation);

            if (op == Op.Place) EndCarry(steam);
        }

        /// <summary>
        /// Server: a carry is over, however it ended. A passer takes its pass point to
        /// wherever it was last put - a carry that ends without a Place (the carrier lost
        /// their body, went out of reach, warmup ended) moved the machine all the same.
        /// </summary>
        private static void EndCarry(ulong steam)
        {
            if (!_carried.TryGetValue(steam, out Puck puck)) return;
            _carried.Remove(steam);

            if (puck != null
                && MaxPracticePlugin.PropPucks.TryGetValue(puck, out PropKind kind) && kind == PropKind.Shooter
                && MaxPracticePlugin.PlayerShooter.TryGetValue(steam, out Puck current) && current == puck)
            {
                MovePassPoint(steam, puck);
            }
        }

        /// <summary>Stop a player's carry and tell their client to let the prop go.</summary>
        private static void Refuse(ulong clientId, ulong steam, ulong propId)
        {
            if (_carried.TryGetValue(steam, out Puck held) && PropPose.TryGetId(held, out ulong heldId) && heldId == propId)
                EndCarry(steam);

            var nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (clientId == nm.LocalClientId)
            {
                PropCarry.OnServerEnded(propId);
                return;
            }

            if (nm.CustomMessagingManager == null) return;
            try
            {
                using (var writer = new FastBufferWriter(EndBytes, Allocator.Temp))
                {
                    writer.WriteValueSafe(WireVersion);
                    writer.WriteValueSafe(propId);
                    nm.CustomMessagingManager.SendNamedMessage(EndMessage, clientId, writer, NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send the prop carry end: {ex.Message}");
            }
        }

        /// <summary>
        /// Let go of carries that cannot go on: the prop was removed, the carrier left or lost
        /// their body, or warmup ended. Each prop stays where it was last put.
        /// </summary>
        private static void ServerTick()
        {
            if (_carried.Count == 0) return;

            bool warmup = PracticeHelpers.IsWarmup;
            _ended.Clear();
            foreach (var kvp in _carried)
            {
                Puck puck = kvp.Value;
                if (!warmup || puck == null || !MaxPracticePlugin.PropPucks.ContainsKey(puck))
                {
                    _ended.Add(kvp.Key);
                    continue;
                }

                Player player = PracticeHelpers.FindPlayerBySteamId(kvp.Key);
                if (player == null || !player.IsCharacterSpawned) _ended.Add(kvp.Key);
            }
            for (int i = 0; i < _ended.Count; i++) EndCarry(_ended[i]);
        }

        /// <summary>
        /// The practice prop riding the puck with network id <paramref name="propId"/>, if it is
        /// one and it is the player's. The client only offers to carry its own, so anything else
        /// is a stale or forged request.
        /// </summary>
        private static bool TryGetOwnProp(ulong steam, ulong propId, out Puck puck, out PropKind kind)
        {
            puck = null;
            kind = default;

            var nm = NetworkManager.Singleton;
            if (nm == null || nm.SpawnManager == null) return false;
            if (!nm.SpawnManager.SpawnedObjects.TryGetValue(propId, out NetworkObject netObj) || netObj == null) return false;

            puck = netObj.GetComponent<Puck>();
            if (puck == null) return false;
            if (!MaxPracticePlugin.PropPucks.TryGetValue(puck, out kind)) return false;
            return MaxPracticePlugin.PropOwner.TryGetValue(puck, out ulong owner) && owner == steam;
        }

        private static bool TrySanitise(ref Vector3 position, ref Quaternion rotation)
        {
            if (!IsFinite(position.x) || !IsFinite(position.y) || !IsFinite(position.z)) return false;
            if (!IsFinite(rotation.x) || !IsFinite(rotation.y) || !IsFinite(rotation.z) || !IsFinite(rotation.w)) return false;

            float length = Mathf.Sqrt(rotation.x * rotation.x + rotation.y * rotation.y
                                      + rotation.z * rotation.z + rotation.w * rotation.w);
            if (length < 1e-4f) return false;
            rotation = new Quaternion(rotation.x / length, rotation.y / length, rotation.z / length, rotation.w / length);

            return true;
        }

        /// <summary>
        /// Keep a carried prop's anchor on the rink of the sheet its carrier is on: inside
        /// that sheet's playable box and not under its ice. The carrier's client already
        /// holds the prop above the ice, but only where there is ice under it, and only if
        /// it is an honest client.
        ///
        /// The game's own position range (x within 25, y and z within 50) is applied on top
        /// only where it is what carries positions. A sheet laid out sideways sits outside
        /// that box and RinkChunkSync carries positions there instead, so clamping to it
        /// would drag every prop carried on such a sheet to the box's edge.
        /// </summary>
        private static Vector3 ClampToRink(Vector3 position, Vector3 body)
        {
            RinkSheets.PlayableBoundsAt(body, out float xMin, out float xMax, out float zMin, out float zMax);
            float yMin = RinkSheets.SheetFloorAt(body) - BelowIceSlack;
            float yMax = float.PositiveInfinity;   // the reach from the body is the ceiling

            if (!RinkSheets.ChunkSyncRequired)
            {
                xMin = Mathf.Max(xMin, -SheetLayout.SyncRangeX + WireMargin);
                xMax = Mathf.Min(xMax, SheetLayout.SyncRangeX - WireMargin);
                zMin = Mathf.Max(zMin, -SheetLayout.SyncRangeZ + WireMargin);
                zMax = Mathf.Min(zMax, SheetLayout.SyncRangeZ - WireMargin);
                yMin = Mathf.Max(yMin, -SheetLayout.SyncRangeY + WireMargin);
                yMax = SheetLayout.SyncRangeY - WireMargin;
            }

            // Min before Max throughout, so a box that came out inverted still gives a
            // definite answer instead of throwing.
            position.x = Mathf.Max(xMin, Mathf.Min(xMax, position.x));
            position.y = Mathf.Max(yMin, Mathf.Min(yMax, position.y));
            position.z = Mathf.Max(zMin, Mathf.Min(zMax, position.z));
            return position;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>
        /// Make sure a prop's anchor cannot move on its own. A cone is still settling for its
        /// first moments after a /cones (PracticeHelpers.SpawnHandlePuckDelayed), and one
        /// picked up in that window would otherwise drop out of the player's hands.
        /// </summary>
        private static void Freeze(Puck puck)
        {
            Rigidbody rb = puck.Rigidbody;
            if (rb == null) return;
            if (!rb.isKinematic)
            {
                rb.linearVelocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }
            rb.isKinematic = true;
            rb.constraints = RigidbodyConstraints.FreezeAll;
        }

        /// <summary>
        /// Move an anchor. Both transform and rigidbody, like PracticeHelpers.AimPropAt: the
        /// game replicates the rigidbody's pose, and the visuals follow the transform.
        /// </summary>
        private static void ApplyPose(Puck puck, Vector3 position, Quaternion rotation)
        {
            puck.transform.SetPositionAndRotation(position, rotation);
            Rigidbody rb = puck.Rigidbody;
            if (rb != null)
            {
                rb.position = position;
                rb.rotation = rotation;
            }
        }

        /// <summary>
        /// A passer that was moved takes its pass point with it - /pass and tap pass both keep
        /// a copy - so the distance check and anything that stands the machine up again
        /// agree with where it now is.
        /// </summary>
        private static void MovePassPoint(ulong steam, Puck puck)
        {
            Vector3 point = puck.transform.position;
            if (YoyoManager.PlayerPassSettings.TryGetValue(steam, out var pass) && pass != null)
                pass.PassFromPosition = point;
            if (YoyoManager.PlayerTapPassSettings.TryGetValue(steam, out var tap) && tap != null)
                tap.PassFromPosition = point;
        }
    }
}
