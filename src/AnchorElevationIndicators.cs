// AnchorElevationIndicators.cs - Keep the game's puck height marker off prop anchors.
//
// Every puck carries a PuckElevationIndicator: a dashed line straight down to the ice and
// a marker plane where it lands, drawn while the player has "show puck elevation" on. A
// practice prop rides an invisible anchor puck, so every prop inherited one. While props
// sat on the ice that line was a few centimetres long and buried inside the model, but a
// prop that has been carried (PropCarry) can be left anywhere, and a raised one trailed a
// line to the ice.
//
// Hiding the two renderers once does not hold. While the setting is on, the indicator's
// Update calls UpdateIndicator every frame, and that switches both renderers back on. So
// each prop visual registers its anchor's indicators here (from its Reassert sweep), and
// a prefix on UpdateIndicator keeps registered ones dark. A visual that goes away while
// its puck stays hands them back (Release), and the game's own Update relights them on
// its next frame if the setting asks for that.
//
// SheetBleed's PuckElevationSheetPatch skips muted indicators too, so their renderers are
// not switched on and off again every frame.

using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace MaxPractice
{
    internal static class AnchorElevationIndicators
    {
        private static readonly HashSet<PuckElevationIndicator> _muted = new HashSet<PuckElevationIndicator>();

        private static readonly AccessTools.FieldRef<PuckElevationIndicator, MeshRenderer> PlaneRef =
            TryFieldRef<MeshRenderer>("planeMeshRenderer");

        private static readonly AccessTools.FieldRef<PuckElevationIndicator, LineRenderer> LineRef =
            TryFieldRef<LineRenderer>("lineRenderer");

        private static AccessTools.FieldRef<PuckElevationIndicator, T> TryFieldRef<T>(string name) where T : class
        {
            try
            {
                return AccessTools.Field(typeof(PuckElevationIndicator), name) != null
                    ? AccessTools.FieldRefAccess<PuckElevationIndicator, T>(name)
                    : null;
            }
            catch
            {
                return null;
            }
        }

        internal static bool CanMute => PlaneRef != null && LineRef != null;

        internal static bool IsMuted(PuckElevationIndicator indicator) =>
            _muted.Count != 0 && indicator != null && _muted.Contains(indicator);

        /// <summary>
        /// Mute every elevation indicator under <paramref name="anchor"/>. Idempotent and
        /// cheap, so the visuals call it from their 2 s reassert, before the sweep that
        /// hides the anchor puck's renderers. Muting first keeps the indicator's renderers
        /// out of that sweep's restore list.
        /// </summary>
        internal static void Mute(Puck anchor)
        {
            if (anchor == null || !CanMute) return;

            foreach (var indicator in anchor.GetComponentsInChildren<PuckElevationIndicator>(true))
            {
                if (indicator == null) continue;
                _muted.Add(indicator);
                Darken(indicator);
            }
        }

        /// <summary>
        /// Give <paramref name="anchor"/>'s indicators back to the game. Called when a prop
        /// visual is destroyed. Normally its puck is going too, but if it is not, the puck
        /// gets its marker back. They are left dark for now: if the setting is on, the
        /// game's Update draws them again on its next frame.
        /// </summary>
        internal static void Release(Puck anchor)
        {
            if (_muted.Count == 0) return;
            _muted.RemoveWhere(i => i == null);
            if (anchor == null) return;

            foreach (var indicator in anchor.GetComponentsInChildren<PuckElevationIndicator>(true))
            {
                if (indicator != null && _muted.Remove(indicator)) Darken(indicator);
            }
        }

        internal static void Darken(PuckElevationIndicator indicator)
        {
            if (indicator == null || !CanMute) return;

            MeshRenderer plane = PlaneRef(indicator);
            if (plane != null && plane.enabled) plane.enabled = false;

            LineRenderer line = LineRef(indicator);
            if (line != null && line.enabled) line.enabled = false;
        }

        internal static void Clear() => _muted.Clear();
    }

    /// <summary>
    /// UpdateIndicator is the one place the game switches an elevation marker's renderers
    /// on: from Update every frame while the setting is on, and from the IsVisible setter.
    /// A muted indicator skips it and stays dark.
    /// </summary>
    [HarmonyPatch(typeof(PuckElevationIndicator), "UpdateIndicator")]
    internal static class AnchorElevationIndicatorPatch
    {
        internal static bool Prepare()
        {
            if (AccessTools.Method(typeof(PuckElevationIndicator), "UpdateIndicator") != null &&
                AnchorElevationIndicators.CanMute)
                return true;

            Debug.LogWarning("[MaxPractice] PuckElevationIndicator.UpdateIndicator or its renderers not found: " +
                             "props lifted off the ice will show the puck height line.");
            return false;
        }

        private static bool Prefix(PuckElevationIndicator __instance)
        {
            try
            {
                if (!AnchorElevationIndicators.IsMuted(__instance)) return true;
                AnchorElevationIndicators.Darken(__instance);
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
