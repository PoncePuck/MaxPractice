// GamePropVisuals.cs - Dress MaxPractice's props in the game's own cone and puck shooter.
//
// The game now ships real props (PropCatalog: a Cone and a PuckShooter, each a
// networked prefab with its own behaviour - an interactable control panel, auto-fire,
// players can pick it up and carry it). Spawning those would change what the practice
// props DO, so this file borrows only what they LOOK like:
//
//   * the prefab's mesh renderers, copied node for node onto the mod's own visual
//     (which still rides a frozen handle puck, so spawning, aiming, replication and
//     cleanup are untouched), and
//   * the prefab's MinimapMarker settings, so a practice cone or shooter shows on the
//     minimap with the same icon the game uses for its own.
//
// Cones also take the prefab's (non-trigger) colliders, so what stops a puck is the
// shape you can see. The shooter takes none - the practice shooter never had any.
//
// Nothing is instantiated from the prefab itself: Instantiate would run Prop/PuckShooter
// Awake, register an un-spawned NetworkObject and start the machine's audio. Copying
// MeshFilter/MeshRenderer pairs (and collider shapes) onto fresh GameObjects carries
// none of that.
//
// Every entry point returns null/false when the prefab is missing (an older build, or a
// scene without a PropManager), and the callers fall back to the procedural meshes.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace MaxPractice
{
    internal static class GamePropVisuals
    {
        internal const string CloneName = "MaxPractice_GameProp";

        /// <summary>
        /// Anchor pucks that now carry a game minimap marker. Their own puck dot is hidden
        /// on the minimap (see MinimapSheetView) so a cone shows as one cone icon rather
        /// than a cone icon with a puck dot under it.
        /// </summary>
        internal static readonly HashSet<Puck> MarkedAnchors = new HashSet<Puck>();

        private static readonly FieldInfo IconShapeField =
            typeof(MinimapMarker).GetField("iconShape", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo TurnedField =
            typeof(MinimapMarker).GetField("isTurnedWithObject", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly HashSet<PropType> _logged = new HashSet<PropType>();

        /// <summary>What a built clone measured, in its own (unscaled) space.</summary>
        internal struct CloneInfo
        {
            /// <summary>Bounds of the copied meshes, relative to the prefab root.</summary>
            public Bounds Bounds;

            /// <summary>The shooter's muzzle relative to the prefab root, if it has one.</summary>
            public Vector3? Muzzle;

            public int Renderers;
            public int Colliders;
        }

        internal static Prop GetPrefab(PropType type)
        {
            try { return PropCatalog.GetPrefab(type); }
            catch { return null; }
        }

        /// <summary>
        /// Copy the game prop's renderers (when <paramref name="withRenderers"/>) and its
        /// solid colliders (when <paramref name="colliderLayer"/> is 0 or more) under
        /// <paramref name="parent"/>, as a child named <see cref="CloneName"/> sitting at
        /// the parent's origin. The caller positions and scales the returned root.
        /// </summary>
        /// <returns>The clone root, or null when there is no prefab or nothing was copied.</returns>
        internal static GameObject Build(PropType type, Transform parent, bool withRenderers,
                                         int colliderLayer, List<Collider> collidersInto, out CloneInfo info)
        {
            info = default;
            Prop prefab = GetPrefab(type);
            if (prefab == null || parent == null) return null;

            GameObject root = null;
            try
            {
                Transform prefabRoot = prefab.transform;

                // Only LOD0 of any LOD group, so the clone does not draw every detail level
                // on top of each other.
                var skip = new HashSet<Renderer>();
                foreach (var group in prefab.GetComponentsInChildren<LODGroup>(true))
                {
                    LOD[] lods = group.GetLODs();
                    for (int i = 1; i < lods.Length; i++)
                    {
                        foreach (var r in lods[i].renderers)
                            if (r != null) skip.Add(r);
                    }
                }

                root = new GameObject(CloneName);
                root.layer = 0;
                root.transform.SetParent(parent, false);

                bool haveBounds = false;
                Bounds bounds = default;

                foreach (Transform child in prefabRoot)
                    CopyNode(child, root.transform, prefabRoot, withRenderers, colliderLayer,
                             collidersInto, skip, ref info, ref bounds, ref haveBounds);
                // The root's own components, too - a prop may keep its mesh on the root.
                CopyComponents(prefabRoot, root, prefabRoot, withRenderers, colliderLayer,
                               collidersInto, skip, ref info, ref bounds, ref haveBounds);

                if (!haveBounds || (info.Renderers == 0 && info.Colliders == 0))
                {
                    UnityEngine.Object.Destroy(root);
                    return null;
                }

                info.Bounds = bounds;

                var shooter = prefab.GetComponent<PuckShooter>();
                if (shooter != null && shooter.Muzzle != null)
                    info.Muzzle = prefabRoot.InverseTransformPoint(shooter.Muzzle.position);

                if (_logged.Add(type))
                {
                    Debug.Log($"[MaxPractice] Using the game's {type} asset: {info.Renderers} renderer(s), " +
                              $"{info.Colliders} collider(s), size {bounds.size.x:F2} x {bounds.size.y:F2} x " +
                              $"{bounds.size.z:F2} m" + (info.Muzzle.HasValue ? $", muzzle {info.Muzzle.Value}" : ""));
                }

                return root;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not copy the game's {type} asset, using the built-in one: {ex.Message}");
                if (root != null) UnityEngine.Object.Destroy(root);
                return null;
            }
        }

        private static void CopyNode(Transform src, Transform dstParent, Transform prefabRoot,
                                     bool withRenderers, int colliderLayer, List<Collider> collidersInto,
                                     HashSet<Renderer> skip, ref CloneInfo info, ref Bounds bounds, ref bool haveBounds)
        {
            // Inactive in the prefab means the game turns it on for some state the practice
            // prop never enters (a highlight, an indicator) - leave it out.
            if (!src.gameObject.activeSelf) return;

            var node = new GameObject(src.name);
            node.layer = 0;
            node.transform.SetParent(dstParent, false);
            node.transform.localPosition = src.localPosition;
            node.transform.localRotation = src.localRotation;
            node.transform.localScale = src.localScale;

            CopyComponents(src, node, prefabRoot, withRenderers, colliderLayer, collidersInto,
                           skip, ref info, ref bounds, ref haveBounds);

            foreach (Transform child in src)
                CopyNode(child, node.transform, prefabRoot, withRenderers, colliderLayer, collidersInto,
                         skip, ref info, ref bounds, ref haveBounds);

            // Prune empty branches: a panel's worth of empty pivots is not worth a
            // transform each on every cone.
            if (node.transform.childCount == 0 && node.GetComponents<Component>().Length == 1)
                UnityEngine.Object.DestroyImmediate(node);
        }

        private static void CopyComponents(Transform src, GameObject dst, Transform prefabRoot,
                                           bool withRenderers, int colliderLayer, List<Collider> collidersInto,
                                           HashSet<Renderer> skip, ref CloneInfo info, ref Bounds bounds, ref bool haveBounds)
        {
            var filter = src.GetComponent<MeshFilter>();
            var renderer = src.GetComponent<MeshRenderer>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;

            // Text and other runtime-generated meshes have nothing in the prefab.
            if (renderer != null && renderer.enabled && !skip.Contains(renderer) &&
                mesh != null && mesh.vertexCount > 0)
            {
                Encapsulate(mesh.bounds, src, prefabRoot, ref bounds, ref haveBounds);

                if (withRenderers)
                {
                    dst.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var mr = dst.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = renderer.sharedMaterials;
                    mr.shadowCastingMode = renderer.shadowCastingMode;
                    mr.receiveShadows = renderer.receiveShadows;
                    info.Renderers++;
                }
            }

            if (colliderLayer < 0) return;

            foreach (var col in src.GetComponents<Collider>())
            {
                // Triggers are the game's interaction and removal zones, not its shape.
                if (col == null || !col.enabled || col.isTrigger) continue;

                // Each on its own child: the colliders go on the puck's physics layer, the
                // visual stays on Default (see ConeAsset's header for why).
                var holder = new GameObject("Collider");
                holder.layer = colliderLayer;
                holder.transform.SetParent(dst.transform, false);

                if (!MiniNetAsset.CopyCollider(col, holder))
                {
                    UnityEngine.Object.DestroyImmediate(holder);
                    continue;
                }

                var copy = holder.GetComponent<Collider>();
                if (copy != null)
                {
                    collidersInto?.Add(copy);
                    info.Colliders++;
                    Encapsulate(LocalColliderBounds(col), src, prefabRoot, ref bounds, ref haveBounds);
                }
            }
        }

        private static Bounds LocalColliderBounds(Collider col)
        {
            switch (col)
            {
                case BoxCollider b: return new Bounds(b.center, b.size);
                case SphereCollider s: return new Bounds(s.center, Vector3.one * (s.radius * 2f));
                case CapsuleCollider c:
                    {
                        Vector3 size = Vector3.one * (c.radius * 2f);
                        size[c.direction] = Mathf.Max(c.height, c.radius * 2f);
                        return new Bounds(c.center, size);
                    }
                case MeshCollider m when m.sharedMesh != null: return m.sharedMesh.bounds;
                default: return new Bounds(Vector3.zero, Vector3.zero);
            }
        }

        /// <summary>Grow <paramref name="acc"/> by a local box, expressed in prefab-root space.</summary>
        private static void Encapsulate(Bounds local, Transform node, Transform prefabRoot, ref Bounds acc, ref bool any)
        {
            Matrix4x4 toRoot = prefabRoot.worldToLocalMatrix * node.localToWorldMatrix;
            Vector3 c = local.center, e = local.extents;
            for (int i = 0; i < 8; i++)
            {
                var corner = new Vector3(
                    c.x + ((i & 1) == 0 ? -e.x : e.x),
                    c.y + ((i & 2) == 0 ? -e.y : e.y),
                    c.z + ((i & 4) == 0 ? -e.z : e.z));
                Vector3 p = toRoot.MultiplyPoint3x4(corner);
                if (!any) { acc = new Bounds(p, Vector3.zero); any = true; }
                else acc.Encapsulate(p);
            }
        }

        /// <summary>
        /// Give a prop visual the game's minimap icon for <paramref name="type"/>, drawn at
        /// <paramref name="iconScale"/> times the game's icon size (PropMinimapIcons; null
        /// keeps the game's size).
        ///
        /// The visual must already carry its ITeamMember component (MinimapMarker looks it
        /// up in Awake), and must be INACTIVE: the icon settings are private serialized
        /// fields, so they are written between AddComponent and the marker's OnEnable,
        /// which is when the minimap picks it up.
        /// </summary>
        internal static MinimapMarker AddMinimapMarker(GameObject inactiveVisual, PropType type, Puck anchor,
                                                       Vector2? iconScale = null)
        {
            if (inactiveVisual == null || inactiveVisual.activeSelf || !PropStyle.HasGraphics) return null;

            try
            {
                Prop prefab = GetPrefab(type);
                MinimapMarker template = prefab != null ? prefab.GetComponentInChildren<MinimapMarker>(true) : null;

                // Fallbacks match the shapes the game ships: a cone is a square, the shooter
                // a triangle that turns to show which way it fires.
                MinimapIconShape shape = template != null ? template.IconShape
                    : (type == PropType.PuckShooter ? MinimapIconShape.Triangle : MinimapIconShape.Square);
                bool turned = template != null ? template.IsTurnedWithObject : type == PropType.PuckShooter;

                return AddMarker(inactiveVisual, shape, turned, anchor, iconScale);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not add a minimap icon for {type}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// A minimap icon for a prop the game has no prefab of its own for (the mini net):
        /// <paramref name="shape"/> at <paramref name="iconScale"/> times the game's icon size.
        ///
        /// The visual must already carry its ITeamMember component, as above, but it may
        /// be ACTIVE. The marker then announces itself inside AddComponent, before its
        /// settings are written. That is harmless, because the minimap reads the shape when
        /// it paints and the turn when it moves the icon, both later in the frame. It is
        /// announced once more anyway, so this does not depend on that.
        /// </summary>
        internal static MinimapMarker AddMinimapMarker(GameObject visual, MinimapIconShape shape, bool turned,
                                                       Puck anchor, Vector2? iconScale = null)
        {
            if (visual == null || !PropStyle.HasGraphics) return null;

            try
            {
                MinimapMarker marker = AddMarker(visual, shape, turned, anchor, iconScale);
                Repaint(marker);   // no-op while the visual is inactive
                return marker;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MaxPractice] Could not add a minimap icon to {visual.name}: {ex.Message}");
                return null;
            }
        }

        private static MinimapMarker AddMarker(GameObject visual, MinimapIconShape shape, bool turned, Puck anchor,
                                               Vector2? iconScale)
        {
            var marker = visual.AddComponent<MinimapMarker>();
            IconShapeField?.SetValue(marker, shape);
            TurnedField?.SetValue(marker, turned);
            if (iconScale.HasValue) PropMinimapIcons.SetScale(marker, iconScale.Value);

            if (anchor != null)
            {
                MarkedAnchors.Add(anchor);
                visual.AddComponent<MarkedAnchorRelease>().Bind(anchor);
            }
            return marker;
        }

        /// <summary>
        /// Make the minimap repaint a marker - it reads the team colour only when a row is
        /// painted, so a shooter whose owner resolved (or switched team) after it was built
        /// would otherwise keep its old colour.
        /// </summary>
        internal static void Repaint(MinimapMarker marker)
        {
            if (marker == null || !marker.isActiveAndEnabled) return;
            marker.enabled = false;
            marker.enabled = true;
        }

        internal static void Dispose()
        {
            MarkedAnchors.Clear();
            _logged.Clear();
        }
    }

    /// <summary>Takes an anchor puck back off <see cref="GamePropVisuals.MarkedAnchors"/> when its visual goes.</summary>
    internal sealed class MarkedAnchorRelease : MonoBehaviour
    {
        private Puck _anchor;

        internal void Bind(Puck anchor) => _anchor = anchor;

        private void OnDestroy()
        {
            if (_anchor != null) GamePropVisuals.MarkedAnchors.Remove(_anchor);
            else GamePropVisuals.MarkedAnchors.RemoveWhere(p => p == null);
        }
    }
}
