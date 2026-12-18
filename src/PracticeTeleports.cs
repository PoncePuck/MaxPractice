// PracticeTeleports.cs - /tp: jump to centre ice or to one of the nets.
//
// Three spots, on whichever rink the player is standing on (a practice sheet's are the arena
// rink's, moved by the sheet's origin):
//
//   * center - centre ice, facing the net the player shoots at.
//   * red / blue - that team's net. A goalie lands in the crease, facing out, ready to play.
//     A skater lands in the slot, facing the net, ready to shoot.
//
// The nets are measured where they stand (GoalGeometry), so a resized or moved arena still
// puts everyone where the ice markings are. Server only: the command handler calls this
// after its warmup check, like every other practice command.

using System;
using UnityEngine;

namespace MaxPractice
{
    internal static class PracticeTeleports
    {
        /// <summary>How far out from the goal line a goalie stands: the AI goalie's crease spot.</summary>
        private const float CreaseDistance = 1.2f;

        /// <summary>How far out from the goal line a skater lands: the high slot.</summary>
        private const float SlotDistance = 8f;

        internal const string Usage = "Usage: /tp center, /tp red or /tp blue";

        private enum Spot
        {
            None,
            Center,
            RedNet,
            BlueNet
        }

        private static Spot Parse(string text)
        {
            switch ((text ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "center":
                case "centre":
                case "middle":
                case "c":
                    return Spot.Center;
                case "red":
                case "rednet":
                case "r":
                    return Spot.RedNet;
                case "blue":
                case "bluenet":
                case "b":
                    return Spot.BlueNet;
                default:
                    return Spot.None;
            }
        }

        /// <summary>Move <paramref name="player"/> to the spot named by <paramref name="spotText"/>.</summary>
        internal static bool TryTeleport(Player player, string spotText, out string message)
        {
            Spot spot = Parse(spotText);
            if (spot == Spot.None)
            {
                message = Usage;
                return false;
            }

            PlayerBody body = player != null ? player.PlayerBody : null;
            if (body == null || !PracticeHelpers.IsCharacterSpawned(player))
            {
                message = "You need to be on the ice first.";
                return false;
            }

            Vector3 origin = RinkSheets.OriginForPlayer(player);
            Vector3 red = GoalGeometry.Get(PlayerTeam.Red);
            Vector3 blue = GoalGeometry.Get(PlayerTeam.Blue);
            float centreZ = GoalGeometry.CentreIceZ;

            Vector3 position;
            Vector3 facing;
            switch (spot)
            {
                case Spot.Center:
                    {
                        position = new Vector3((red.x + blue.x) * 0.5f, 0f, centreZ);

                        // Towards the net this player shoots at: the other team's. Anyone
                        // without a team keeps the way they were facing.
                        PlayerTeam team = PracticeHelpers.GetPlayerTeam(player);
                        if (team == PlayerTeam.Red) facing = blue - position;
                        else if (team == PlayerTeam.Blue) facing = red - position;
                        else facing = body.transform.forward;
                        message = "Teleported to centre ice.";
                        break;
                    }

                default:
                    {
                        bool isRed = spot == Spot.RedNet;
                        Vector3 goal = isRed ? red : blue;

                        // Out of the net, towards centre ice.
                        float outward = centreZ >= goal.z ? 1f : -1f;
                        bool goalie = PracticeHelpers.GetPlayerRole(player) == PlayerRole.Goalie;

                        position = goal + new Vector3(0f, 0f, outward * (goalie ? CreaseDistance : SlotDistance));
                        facing = goalie ? new Vector3(0f, 0f, outward) : new Vector3(0f, 0f, -outward);
                        message = $"Teleported to the {(isRed ? "red" : "blue")} {(goalie ? "crease" : "net")}.";
                        break;
                    }
            }

            position += origin;
            position.y = RinkCloneBuilder.SpawnHeightFor(origin);

            facing.y = 0f;
            Quaternion rotation = facing.sqrMagnitude > 1e-4f
                ? Quaternion.LookRotation(facing.normalized, Vector3.up)
                : body.transform.rotation;

            try
            {
                Game.Teleport(body, position, rotation);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] /tp failed: {ex.Message}");
                message = "Teleport failed.";
                return false;
            }
        }
    }
}
