// PropRemovalNetwork.cs - A player asking the server to take their practice props away.
//
// Three requests, all answered by PlayerProps on the server:
//
//   * One prop, by its anchor puck's network id: a finished "hold Use to remove" on it
//     (PracticePropRemoval).
//   * One kind: right-click on a practice slice of the prop wheel, on any of its pages (an AI
//     goalie, the player's traffic, recording or drill count as kinds too).
//   * Everything: right-click on the middle of the prop wheel.
//
// The server only ever touches the sender's own props, and only in warmup. The one shared
// thing is a team's AI goalie, which /dummyred and /dummyblue already let anyone toggle. Anything else is
// dropped without a word, the way the game drops a prop request it will not honour.
//
// A host is its own server and skips the message. A client only sends while the server is
// telling it what the wheel offers (PropWheelNetwork). A server that sends that is new enough
// to take these requests, and is in warmup.

using System;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace MaxPractice
{
    internal static class PropRemovalNetwork
    {
        private const string MessageName = "MaxPractice.PropRemove";

        // 2 put a request kind in front of the argument. 1 carried a prop id and nothing else.
        private const byte WireVersion = 2;

        private enum Op : byte
        {
            One = 0,    // argument: the prop's anchor puck, as a NetworkObjectId
            Kind = 1,   // argument: a WheelSlice
            All = 2     // argument: unused
        }

        private const int MessageBytes = sizeof(byte) + sizeof(byte) + sizeof(ulong);

        private static bool _handlerRegistered;

        /// <summary>
        /// Whether a request would be heard. A host is its own server. A client only while the
        /// server is sending it prop wheel state: only a MaxPractice server new enough to take
        /// these requests sends that, and only during warmup.
        /// </summary>
        internal static bool CanRequest
        {
            get
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsListening) return false;
                return nm.IsServer || PropWheelNetwork.HearingServer;
            }
        }

        /// <summary>Pumped every frame from PracticeManager. Only a server listens.</summary>
        internal static void Tick()
        {
            var nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening)
            {
                _handlerRegistered = false;
                return;
            }

            if (_handlerRegistered || !nm.IsServer || nm.CustomMessagingManager == null) return;

            try
            {
                nm.CustomMessagingManager.RegisterNamedMessageHandler(MessageName, OnMessage);
                _handlerRegistered = true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not register the prop removal handler: {ex.Message}");
            }
        }

        internal static void Shutdown()
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (_handlerRegistered && nm != null && nm.CustomMessagingManager != null)
                    nm.CustomMessagingManager.UnregisterNamedMessageHandler(MessageName);
            }
            catch { }

            _handlerRegistered = false;
        }

        // ------------------------------------------------------------------
        // Client
        // ------------------------------------------------------------------

        /// <summary>Remove the prop riding <paramref name="anchor"/>.</summary>
        internal static void RequestRemove(Puck anchor)
        {
            if (anchor == null) return;
            NetworkObject netObj = anchor.NetworkObject;
            if (netObj == null || !netObj.IsSpawned) return;
            Send(Op.One, netObj.NetworkObjectId);
        }

        /// <summary>Remove every prop of one practice kind.</summary>
        internal static void RequestRemoveKind(WheelSlice slice) => Send(Op.Kind, (ulong)slice);

        /// <summary>Remove every practice prop the local player has out.</summary>
        internal static void RequestRemoveAll() => Send(Op.All, 0UL);

        private static void Send(Op op, ulong argument)
        {
            if (!CanRequest) return;
            var nm = NetworkManager.Singleton;

            // A host is the server: no message to itself.
            if (nm.IsServer)
            {
                Handle(nm.LocalClientId, op, argument);
                return;
            }

            if (nm.CustomMessagingManager == null) return;
            try
            {
                using (var writer = new FastBufferWriter(MessageBytes, Allocator.Temp))
                {
                    writer.WriteValueSafe(WireVersion);
                    writer.WriteValueSafe((byte)op);
                    writer.WriteValueSafe(argument);
                    nm.CustomMessagingManager.SendNamedMessage(MessageName, NetworkManager.ServerClientId, writer,
                        NetworkDelivery.ReliableSequenced);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not send the prop removal request: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // Server
        // ------------------------------------------------------------------

        private static void OnMessage(ulong senderClientId, FastBufferReader reader)
        {
            try
            {
                var nm = NetworkManager.Singleton;
                if (nm == null || !nm.IsServer) return;

                reader.ReadValueSafe(out byte version);
                if (version != WireVersion) return;
                reader.ReadValueSafe(out byte op);
                reader.ReadValueSafe(out ulong argument);

                Handle(senderClientId, (Op)op, argument);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Malformed prop removal request: {ex.Message}");
            }
        }

        /// <summary>
        /// Carry out a request from the player on <paramref name="clientId"/>. Nothing happens,
        /// and nothing is said, outside warmup or for a prop that is not theirs.
        /// </summary>
        private static void Handle(ulong clientId, Op op, ulong argument)
        {
            if (!PracticeHelpers.IsWarmup) return;
            if (FakePlayerDetector.IsAnyFakeClientId(clientId)) return;

            Player player = Game.Players?.GetPlayerByClientId(clientId);
            if (player == null) return;

            // The key every command handler files a player's props under.
            ulong steam = PracticeHelpers.GetSteamIdFromPlayer(player);
            if (steam == 0) steam = clientId;

            switch (op)
            {
                case Op.One:
                    if (TryGetOwnProp(steam, argument, out Puck puck, out PropKind kind))
                        PlayerProps.RemoveOne(steam, puck, kind);
                    break;

                case Op.Kind:
                    if (argument < (ulong)PropWheelNetwork.SliceCount)
                        PlayerProps.RemoveKind(steam, (WheelSlice)argument);
                    break;

                case Op.All:
                    PlayerProps.RemoveAll(steam);
                    break;
            }
        }

        /// <summary>
        /// The practice prop riding the puck with network id <paramref name="propId"/>, if it is
        /// one and it is the player's. The client only offers the prompt on its own props, so
        /// anything else is a stale or forged request.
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
    }
}
