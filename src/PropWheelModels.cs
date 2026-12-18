// PropWheelModels.cs - The game's own models for the prop wheel's Goalies & Traffic and
// Rinks & Teleports slices.
//
// A slot's preview (the game's ModelPreview) renders a copy of every active MeshFilter under the
// slice's stand-in, drawn with that renderer's shared materials. These builders put the game's
// own meshes under a stand-in, arranged as a small scene:
//
//   * Players: the bodies the game spawns for a skater and a goalie (Player's
//     playerBodyAttackerPrefab / playerBodyGoaliePrefab) in the stock look - helmet or mask, the
//     stock jersey in the team's colours, pads on a goalie - holding the role's stock stick,
//     posed the way StickPositioner poses one. The game puts jersey textures on through a
//     MaterialPropertyBlock, which a preview copy would lose, so the jersey is put on a copy of
//     its material instead, one per team.
//   * Pucks: PuckManager's puck prefab.
//   * Nets: the rink's own goal, at full size (MiniNetAsset.AddPreviewNet).
//   * Rinks: the arena's rink and goals, the same three objects a practice sheet is copied from
//     (the Level's "Rink", "Goal Blue" and "Goal Red"). Their meshes are statically batched, so
//     each batched part is copied out of the batch once (BatchedMeshCopy), and every rink slice
//     shares the copies. The markings are MeshDecals, whose textures come in a property block;
//     those go into material copies, like the jerseys.
//   * Teleports: close-ups of where /tp puts you - an end zone with its net, or centre ice. The
//     preview frames whatever bounds its model has, so a close-up's rink parts are copies whose
//     bounds are cut down to the spot (AddRinkZone).
//
// No prefab is instantiated. Parts are copied out of the prefabs' hierarchies, never spawned, so
// no game script runs on them. A builder that cannot find what it needs returns false, and the
// slice shows its flat icon instead (PropWheelIcons).
//
// Stand-in space: y = 0 is the ice, +Z faces the camera. The preview looks at a model from its
// +Z side (yaw 210, pitch 20 by default), so a player facing +Z faces the viewer.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace MaxPractice
{
    internal static class PropWheelModels
    {
        // The stock look (Game.StockCustomization).
        private const int StockJerseyID = 2048;
        private const int StockSkaterHeadgearID = 513;
        private const int StockGoalieHeadgearID = 526;
        private const int StockStickSkinID = 2621;

        /// <summary>Where a body's origin sits above the ice when it stands.</summary>
        private const float BodyHeight = RinkCloneBuilder.PlayerHeightAboveIce;

        // Sticks, in a standing player's space: where the blade sits on the ice, and the point up
        // the shaft it is aimed from (StickPositioner's focus point).
        private static readonly Vector3 SkaterBlade = new Vector3(0.35f, 0.02f, 1.2f);
        private static readonly Vector3 SkaterFocus = new Vector3(0.2f, 1.1f, 0.25f);
        private static readonly Vector3 GoalieBlade = new Vector3(0.15f, 0.02f, 0.85f);
        private static readonly Vector3 GoalieFocus = new Vector3(0.3f, 0.9f, 0.45f);

        /// <summary>A puck is small beside a net or a stick. Shown this many times bigger, so it reads.</summary>
        private const float ShotPuckScale = 3f;
        private const float TipPuckScale = 2.5f;

        /// <summary>Half a puck's thickness, for standing one on the ice.</summary>
        private const float PuckHalfHeight = 0.0127f;

        /// <summary>A rink part wider than this many goal-to-goal lengths is not the rink (a floor, say).</summary>
        private const float RinkPartLimit = 2f;

        private static readonly FieldInfo PlayerPrefabField = AccessTools.Field(typeof(PlayerManager), "playerPrefab");
        private static readonly FieldInfo SkaterBodyField = AccessTools.Field(typeof(Player), "playerBodyAttackerPrefab");
        private static readonly FieldInfo GoalieBodyField = AccessTools.Field(typeof(Player), "playerBodyGoaliePrefab");
        private static readonly FieldInfo SkaterStickField = AccessTools.Field(typeof(Player), "stickAttackerPrefab");
        private static readonly FieldInfo GoalieStickField = AccessTools.Field(typeof(Player), "stickGoaliePrefab");
        private static readonly FieldInfo PuckPrefabField = AccessTools.Field(typeof(PuckManager), "puckPrefab");
        private static readonly FieldInfo JerseysField = AccessTools.Field(typeof(JerseyTexturer), "jerseys");
        private static readonly FieldInfo TexturerRendererField = AccessTools.Field(typeof(MeshRendererTexturer), "meshRenderer");
        private static readonly FieldInfo TexturePropertyField = AccessTools.Field(typeof(MeshRendererTexturer), "texturePropertyName");
        private static readonly FieldInfo MaterialIndexField = AccessTools.Field(typeof(MeshRendererTexturer), "materialIndex");
        private static readonly FieldInfo HeadgearField = AccessTools.Field(typeof(PlayerHead), "headgear");
        private static readonly FieldInfo MustachesField = AccessTools.Field(typeof(PlayerHead), "mustaches");
        private static readonly FieldInfo BeardsField = AccessTools.Field(typeof(PlayerHead), "beards");
        private static readonly FieldInfo StickMeshField = AccessTools.Field(typeof(Stick), "stickMesh");
        private static readonly FieldInfo BladeHandleField = AccessTools.Field(typeof(Stick), "bladeHandle");
        private static readonly FieldInfo SkinsField = AccessTools.Field(typeof(StickMesh), "skins");
        private static readonly FieldInfo StickRendererField = AccessTools.Field(typeof(StickMesh), "stickMeshRenderer");
        private static readonly FieldInfo ShaftTapeField = AccessTools.Field(typeof(StickMesh), "shaftTapeGameObject");
        private static readonly FieldInfo BladeTapeField = AccessTools.Field(typeof(StickMesh), "bladeTapeGameObject");
        // B1692+: the tape GameObjects became TapeRenderer components, each on its own object.
        private static readonly FieldInfo ShaftTapeRendererField = AccessTools.Field(typeof(StickMesh), "shaftTapeRenderer");
        private static readonly FieldInfo BladeTapeRendererField = AccessTools.Field(typeof(StickMesh), "bladeTapeRenderer");

        private static Player _prefabSource;
        private static Puck _puckPrefab;

        /// <summary>Jersey materials made here, by source material, property and texture.</summary>
        private static readonly Dictionary<MaterialKey, Material> _materials = new Dictionary<MaterialKey, Material>();

        private struct MaterialKey : IEquatable<MaterialKey>
        {
            private readonly Material _source;
            private readonly string _property;
            private readonly Texture _texture;

            public MaterialKey(Material source, string property, Texture texture)
            {
                _source = source;
                _property = property;
                _texture = texture;
            }

            public bool Equals(MaterialKey other) =>
                ReferenceEquals(_source, other._source) && ReferenceEquals(_texture, other._texture) && _property == other._property;

            public override bool Equals(object obj) => obj is MaterialKey other && Equals(other);

            public override int GetHashCode() =>
                (System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_source) * 397) ^
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_texture) ^
                (_property != null ? _property.GetHashCode() : 0);
        }

        // ------------------------------------------------------------------
        // Scenes
        // ------------------------------------------------------------------

        /// <summary>
        /// The model for a Goalies &amp; Traffic or Rinks &amp; Teleports slice, under
        /// <paramref name="parent"/>. False when the game's models could not be found; the
        /// caller then clears whatever was added and the slice shows its icon.
        /// </summary>
        internal static bool Build(WheelSlice slice, Transform parent)
        {
            switch (slice)
            {
                case WheelSlice.RedGoalie: return GoalieInNet(parent, PlayerTeam.Red);
                case WheelSlice.BlueGoalie: return GoalieInNet(parent, PlayerTeam.Blue);
                case WheelSlice.Traffic: return Traffic(parent);
                case WheelSlice.RecordTraffic: return Recording(parent);
                case WheelSlice.SavePractice: return ShotsOnNet(parent);
                case WheelSlice.TipPractice: return Tip(parent);

                case WheelSlice.Rink1:
                case WheelSlice.Rink2:
                case WheelSlice.Rink3:
                case WheelSlice.Rink4:
                case WheelSlice.Rink5:
                case WheelSlice.NewRink:
                    return AddRink(parent);

                case WheelSlice.TeleportCenter: return CentreZone(parent);
                case WheelSlice.TeleportRedNet: return NetZone(parent, PlayerTeam.Red);
                case WheelSlice.TeleportBlueNet: return NetZone(parent, PlayerTeam.Blue);
            }
            return false;
        }

        /// <summary>
        /// How far a skater is turned from facing the preview. The preview looks from front-left
        /// of +Z, so a skater turned this way shows their stick side-on, reaching across the slot,
        /// rather than pointed at the viewer.
        /// </summary>
        private const float SkaterTurn = -30f;

        /// <summary>A goalie in the team's colours, set in the crease of a full-size net.</summary>
        private static bool GoalieInNet(Transform parent, PlayerTeam team)
        {
            if (!AddPlayer(parent, PlayerRole.Goalie, team, new Vector3(0f, 0f, 0.55f), 0f, 1f)) return false;
            MiniNetAsset.AddPreviewNet(parent, 1f);
            return true;
        }

        /// <summary>Two skaters, one from each team, skating the same way, one a little behind.</summary>
        private static bool Traffic(Transform parent)
        {
            bool red = AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Red, new Vector3(-0.8f, 0f, 0.25f), SkaterTurn, 1f);
            bool blue = AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, new Vector3(0.8f, 0f, -0.5f), SkaterTurn - 10f, 1f);
            return red || blue;
        }

        /// <summary>A skater with the path they skated laid out behind them in pucks: what a recording keeps.</summary>
        private static bool Recording(Transform parent)
        {
            if (!AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, Vector3.zero, SkaterTurn, 1f)) return false;

            Quaternion turn = Quaternion.Euler(0f, SkaterTurn, 0f);
            Vector3 back = turn * Vector3.back;
            Vector3 side = turn * Vector3.right;
            float lift = PuckHalfHeight * TrailPuckScale;
            for (int i = 0; i < 3; i++)
            {
                float along = 1.1f + 0.75f * i;
                float across = 0.15f + 0.12f * i * (i + 1);   // curving away, the way a skater turns
                Vector3 at = back * along + side * across;
                AddPuck(parent, new Vector3(at.x, lift, at.z), Quaternion.identity, TrailPuckScale);
            }
            return true;
        }

        private const float TrailPuckScale = 2.2f;

        /// <summary>A full-size net with pucks flying at it.</summary>
        private static bool ShotsOnNet(Transform parent)
        {
            bool any = AddPuck(parent, new Vector3(-0.55f, 0.35f, 1.3f), Quaternion.Euler(14f, 0f, 6f), ShotPuckScale);
            any |= AddPuck(parent, new Vector3(0.2f, 0.85f, 2.0f), Quaternion.Euler(-10f, 30f, 8f), ShotPuckScale);
            any |= AddPuck(parent, new Vector3(0.7f, 0.15f, 2.7f), Quaternion.Euler(4f, 60f, -6f), ShotPuckScale);
            if (!any) return false;
            MiniNetAsset.AddPreviewNet(parent, 1f);
            return true;
        }

        /// <summary>
        /// A skater screening the net: on the top of the crease with their back to it, blade down,
        /// and a shot from the point on its way in to be tipped.
        /// </summary>
        private static bool Tip(Transform parent)
        {
            Vector3 feet = new Vector3(-0.45f, 0f, 0.25f);
            if (!AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, feet, SkaterTurn, 1f)) return false;

            var net = new GameObject("Net");
            net.transform.SetParent(parent, false);
            net.transform.localPosition = new Vector3(0.2f, 0f, -1.4f);
            MiniNetAsset.AddPreviewNet(net.transform, 1f);

            Quaternion turn = Quaternion.Euler(0f, SkaterTurn, 0f);
            Vector3 blade = feet + turn * SkaterBlade;
            Vector3 incoming = blade + turn * new Vector3(0.35f, 0f, 1.1f) + new Vector3(0f, 0.3f, 0f);
            AddPuck(parent, incoming, turn * Quaternion.Euler(20f, 0f, 10f), TipPuckScale);
            return true;
        }

        // ------------------------------------------------------------------
        // Players
        // ------------------------------------------------------------------

        private struct JerseyTexture
        {
            public int Index;
            public string Property;
            public Texture Texture;
        }

        /// <summary>
        /// A player in the stock look: <paramref name="role"/>'s body and stick in
        /// <paramref name="team"/>'s colours, standing on the ice at <paramref name="feet"/>,
        /// turned <paramref name="yaw"/> degrees from facing +Z, at <paramref name="scale"/>.
        /// </summary>
        internal static bool AddPlayer(Transform parent, PlayerRole role, PlayerTeam team, Vector3 feet, float yaw, float scale)
        {
            PlayerBody body = BodyPrefab(role);
            PlayerMesh mesh = body != null ? body.GetComponentInChildren<PlayerMesh>(true) : null;
            if (mesh == null) return false;

            var holder = new GameObject(role + " " + team);
            holder.transform.SetParent(parent, false);
            holder.transform.localPosition = feet;
            holder.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
            holder.transform.localScale = Vector3.one * scale;

            // The holder's space: the ice under the body, facing +Z.
            Transform root = body.transform;
            Matrix4x4 place = Matrix4x4.Translate(new Vector3(0f, BodyHeight, 0f)) * root.worldToLocalMatrix;

            var shown = new HashSet<GameObject>();
            var hidden = new HashSet<GameObject>();
            Dress(mesh, role, shown, hidden);
            Dictionary<Renderer, JerseyTexture> jerseys = JerseyTextures(mesh, team);

            int parts = 0;
            foreach (MeshRenderer renderer in mesh.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (renderer == null || !renderer.enabled || !Shows(renderer.transform, root, shown, hidden)) continue;
                if (renderer.GetComponent<TMP_Text>() != null) continue;   // the name and number on the back
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;

                Material[] materials = (Material[])renderer.sharedMaterials.Clone();
                if (jerseys.TryGetValue(renderer, out JerseyTexture jersey) && jersey.Index >= 0 && jersey.Index < materials.Length)
                    materials[jersey.Index] = Textured(materials[jersey.Index], jersey.Property, jersey.Texture);

                AddPart(holder.transform, renderer.name, filter.sharedMesh, materials, place * renderer.transform.localToWorldMatrix);
                parts++;
            }

            if (parts == 0)
            {
                UnityEngine.Object.DestroyImmediate(holder);
                return false;
            }

            Stick stick = StickPrefab(role);
            if (stick != null)
            {
                bool goalie = role == PlayerRole.Goalie;
                AddStick(holder.transform, stick, team, goalie ? GoalieBlade : SkaterBlade, goalie ? GoalieFocus : SkaterFocus);
            }
            return true;
        }

        /// <summary>
        /// What the stock look switches on and off: the role's stock helmet or mask and no other,
        /// no flag, no moustache or beard, and pads on a goalie only.
        /// </summary>
        private static void Dress(PlayerMesh mesh, PlayerRole role, HashSet<GameObject> shown, HashSet<GameObject> hidden)
        {
            bool goalie = role == PlayerRole.Goalie;
            foreach (PlayerLegPad pad in new[] { mesh.PlayerLegPadLeft, mesh.PlayerLegPadRight })
            {
                if (pad == null) continue;
                (goalie ? shown : hidden).Add(pad.gameObject);
            }

            PlayerHead head = mesh.PlayerHead;
            if (head == null) return;

            if (HeadgearField?.GetValue(head) is IList headgear)
            {
                int stock = goalie ? StockGoalieHeadgearID : StockSkaterHeadgearID;
                Headgear pick = null;
                foreach (object item in headgear)
                    if (item is Headgear h && h.GameObject != null && h.ID == stock && h.IsForRole(role)) { pick = h; break; }
                if (pick == null)
                {
                    foreach (object item in headgear)
                        if (item is Headgear h && h.GameObject != null && h.IsForRole(role)) { pick = h; break; }
                }

                foreach (object item in headgear)
                {
                    if (!(item is Headgear h)) continue;
                    if (h.FlagGameObject != null) hidden.Add(h.FlagGameObject);
                    if (h.GameObject == null) continue;
                    if (ReferenceEquals(h, pick)) shown.Add(h.GameObject);
                    else hidden.Add(h.GameObject);
                }
            }

            if (MustachesField?.GetValue(head) is IList mustaches)
                foreach (object item in mustaches)
                    if (item is Mustache m && m.GameObject != null) hidden.Add(m.GameObject);

            if (BeardsField?.GetValue(head) is IList beards)
                foreach (object item in beards)
                    if (item is Beard b && b.GameObject != null) hidden.Add(b.GameObject);
        }

        /// <summary>The stock jersey's texture for each jersey-textured renderer (torso and shorts).</summary>
        private static Dictionary<Renderer, JerseyTexture> JerseyTextures(PlayerMesh mesh, PlayerTeam team)
        {
            var result = new Dictionary<Renderer, JerseyTexture>();
            foreach (JerseyTexturer texturer in mesh.GetComponentsInChildren<JerseyTexturer>(true))
            {
                Texture texture = JerseyFor(texturer, team);
                MeshRendererTexturer target = texturer.GetComponent<MeshRendererTexturer>();
                if (texture == null || target == null) continue;

                MeshRenderer renderer = TexturerRendererField?.GetValue(target) as MeshRenderer;
                if (renderer == null) renderer = target.GetComponent<MeshRenderer>();
                if (renderer == null) continue;

                string property = TexturePropertyField?.GetValue(target) as string;
                object index = MaterialIndexField?.GetValue(target);
                result[renderer] = new JerseyTexture
                {
                    Index = index is int i ? i : 0,
                    Property = string.IsNullOrEmpty(property) ? "_BaseMap" : property,
                    Texture = texture
                };
            }
            return result;
        }

        private static Texture JerseyFor(JerseyTexturer texturer, PlayerTeam team)
        {
            if (!(JerseysField?.GetValue(texturer) is IList jerseys)) return null;

            Texture fallback = null;
            foreach (object item in jerseys)
            {
                if (!(item is Jersey jersey) || jersey.Texture == null || !jersey.IsForTeam(team)) continue;
                if (jersey.ID == StockJerseyID) return jersey.Texture;
                if (fallback == null) fallback = jersey.Texture;
            }
            return fallback;
        }

        /// <summary>A copy of <paramref name="source"/> wearing <paramref name="texture"/>, made once.</summary>
        private static Material Textured(Material source, string property, Texture texture)
        {
            if (source == null || texture == null || !source.HasProperty(property)) return source;

            var key = new MaterialKey(source, property, texture);
            if (_materials.TryGetValue(key, out Material made) && made != null) return made;

            made = new Material(source) { name = source.name + " (" + texture.name + ")" };
            made.SetTexture(property, texture);
            _materials[key] = made;
            return made;
        }

        // ------------------------------------------------------------------
        // Sticks and pucks
        // ------------------------------------------------------------------

        /// <summary>
        /// The stock stick in the team's colours, posed as StickPositioner poses one: looking from
        /// <paramref name="focus"/> down to the blade, with the blade on <paramref name="blade"/>.
        /// </summary>
        internal static bool AddStick(Transform parent, Stick stick, PlayerTeam team, Vector3 blade, Vector3 focus)
        {
            Transform root = stick.transform;
            Quaternion rotation = Quaternion.LookRotation(blade - focus, Vector3.up);
            Vector3 handle = BladeHandleIn(stick);
            Vector3 position = blade - rotation * Vector3.Scale(root.localScale, handle);
            Matrix4x4 place = Matrix4x4.TRS(position, rotation, root.localScale) * root.worldToLocalMatrix;

            StickMesh stickMesh = StickMeshField?.GetValue(stick) as StickMesh;
            if (stickMesh == null) stickMesh = stick.GetComponentInChildren<StickMesh>(true);

            MeshRenderer skinned = null;
            Material skin = null;
            var hidden = new HashSet<GameObject>();
            if (stickMesh != null)
            {
                skinned = StickRendererField?.GetValue(stickMesh) as MeshRenderer;
                skin = StickSkinFor(stickMesh, team);

                // The stock stick has no tape.
                if (ShaftTapeField?.GetValue(stickMesh) is GameObject shaftTape && shaftTape != null) hidden.Add(shaftTape);
                if (BladeTapeField?.GetValue(stickMesh) is GameObject bladeTape && bladeTape != null) hidden.Add(bladeTape);
                if (ShaftTapeRendererField?.GetValue(stickMesh) is Component shaftTapeRenderer && shaftTapeRenderer != null) hidden.Add(shaftTapeRenderer.gameObject);
                if (BladeTapeRendererField?.GetValue(stickMesh) is Component bladeTapeRenderer && bladeTapeRenderer != null) hidden.Add(bladeTapeRenderer.gameObject);
            }

            int parts = 0;
            foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (renderer == null || !renderer.enabled || !Shows(renderer.transform, root, null, hidden)) continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;

                Material[] materials = (Material[])renderer.sharedMaterials.Clone();
                if (skin != null && skinned != null && renderer == skinned && materials.Length > 0) materials[0] = skin;

                AddPart(parent, "Stick " + renderer.name, filter.sharedMesh, materials, place * renderer.transform.localToWorldMatrix);
                parts++;
            }
            return parts > 0;
        }

        /// <summary>Where the blade handle sits in the stick's own space.</summary>
        private static Vector3 BladeHandleIn(Stick stick)
        {
            if (BladeHandleField?.GetValue(stick) is GameObject handle && handle != null)
                return stick.transform.InverseTransformPoint(handle.transform.position);
            return stick.BladeHandleLocalPosition;
        }

        private static Material StickSkinFor(StickMesh stickMesh, PlayerTeam team)
        {
            if (!(SkinsField?.GetValue(stickMesh) is IList skins)) return null;

            Material fallback = null;
            foreach (object item in skins)
            {
                if (!(item is StickSkin skin) || skin.Material == null || !skin.IsForTeam(team)) continue;
                if (skin.ID == StockStickSkinID) return skin.Material;
                if (fallback == null) fallback = skin.Material;
            }
            return fallback;
        }

        /// <summary>The game's puck, its centre at <paramref name="centre"/>, at <paramref name="scale"/>.</summary>
        internal static bool AddPuck(Transform parent, Vector3 centre, Quaternion rotation, float scale)
        {
            Puck puck = PuckPrefab();
            if (puck == null) return false;

            Transform root = puck.transform;
            Matrix4x4 place = Matrix4x4.TRS(centre, rotation, Vector3.one * scale) * root.worldToLocalMatrix;

            int parts = 0;
            foreach (MeshRenderer renderer in root.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (renderer == null || !renderer.enabled || !Shows(renderer.transform, root, null, null)) continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;

                // The puck itself only: anything much bigger is a marker or an effect.
                Vector3 size = Vector3.Scale(filter.sharedMesh.bounds.size, renderer.transform.lossyScale);
                if (size.x > 0.5f || size.y > 0.5f || size.z > 0.5f) continue;

                AddPart(parent, "Puck " + renderer.name, filter.sharedMesh, renderer.sharedMaterials,
                        place * renderer.transform.localToWorldMatrix);
                parts++;
            }
            return parts > 0;
        }

        // ------------------------------------------------------------------
        // The rink
        // ------------------------------------------------------------------

        private struct RinkPart
        {
            public Mesh Mesh;
            public Material[] Materials;
            public Matrix4x4 Place;

            /// <summary>Where it sits in rink space.</summary>
            public Bounds Bounds;

            /// <summary>Part of a goal's frame. A close-up puts a whole net there instead, netting and all.</summary>
            public bool Goal;
        }

        /// <summary>The rink's parts in rink space: its centre on the ice at the origin, red's net down +X.</summary>
        private static readonly List<RinkPart> _rinkParts = new List<RinkPart>();

        /// <summary>Meshes copied for the rink slices, owned here.</summary>
        private static readonly List<Mesh> _ownedMeshes = new List<Mesh>();

        /// <summary>Materials made for the rink's markings, owned here.</summary>
        private static readonly List<Material> _rinkMaterials = new List<Material>();

        /// <summary>Copies of the markings' textures that their MeshDecals made and would free on a rebuild.</summary>
        private static readonly Dictionary<Texture, Texture> _textureCopies = new Dictionary<Texture, Texture>();

        private static bool _rinkTried;
        private static Vector3 _redGoal = new Vector3(26f, 0f, 0f);
        private static Vector3 _blueGoal = new Vector3(-26f, 0f, 0f);
        private static Vector3? _redMouth;
        private static Vector3? _blueMouth;

        /// <summary>Goal to goal, in rink metres.</summary>
        private static float RinkLength => Mathf.Max(1f, Vector3.Distance(_redGoal, _blueGoal));

        /// <summary>The middle of a team's goal mouth, on the goal line, in rink space.</summary>
        private static Vector3 RinkMouth(PlayerTeam team) =>
            (team == PlayerTeam.Red ? _redMouth : _blueMouth) ?? (team == PlayerTeam.Red ? _redGoal : _blueGoal);

        /// <summary>The arena's rink and goals, under <paramref name="parent"/>, in rink space.</summary>
        internal static bool AddRink(Transform parent)
        {
            if (!EnsureRink()) return false;

            var holder = new GameObject("Rink");
            holder.transform.SetParent(parent, false);
            foreach (RinkPart part in _rinkParts)
                AddPart(holder.transform, part.Mesh.name, part.Mesh, part.Materials, part.Place);
            return true;
        }

        // ------------------------------------------------------------------
        // Close-ups of one part of the rink
        // ------------------------------------------------------------------

        /// <summary>Parts further than this from a close-up's box, along the ice, cannot be in its view.</summary>
        private const float ZoneReach = 20f;

        /// <summary>
        /// The part of the rink inside <paramref name="zone"/> (rink space), as a model the preview
        /// frames on that box rather than on the whole rink.
        ///
        /// The preview frames the bounds of what it copies, and a part's bounds are its mesh's. So
        /// each part goes in as a copy of its mesh whose bounds are cut down to the box. A part
        /// still draws whole wherever it shows: the ice and the boards run on past the box to the
        /// slot's edges. Goal frames are left out; the close-ups stand whole nets in their place.
        /// </summary>
        private static bool AddRinkZone(Transform parent, Bounds zone)
        {
            if (!EnsureRink()) return false;

            Bounds reach = zone;
            reach.Expand(new Vector3(ZoneReach * 2f, 100f, ZoneReach * 2f));

            var holder = new GameObject("Rink close-up");
            holder.transform.SetParent(parent, false);

            int parts = 0;
            foreach (RinkPart part in _rinkParts)
            {
                if (part.Goal || !reach.Intersects(part.Bounds)) continue;

                Mesh copy = ZoneCopy(part.Mesh);
                if (copy == null) continue;
                copy.bounds = ToLocal(Clamp(part.Bounds, zone), part.Place);

                AddPart(holder.transform, part.Mesh.name, copy, part.Materials, part.Place);
                parts++;
            }

            if (parts == 0)
            {
                UnityEngine.Object.DestroyImmediate(holder);
                return false;
            }
            return true;
        }

        /// <summary>A copy of <paramref name="mesh"/> of our own, so its bounds can change; null if it cannot be read.</summary>
        private static Mesh ZoneCopy(Mesh mesh)
        {
            Mesh copy;
            if (mesh.isReadable)
            {
                copy = UnityEngine.Object.Instantiate(mesh);
            }
            else
            {
                copy = BatchedMeshCopy.Extract(mesh, 0, mesh.subMeshCount, Matrix4x4.identity,
                                               "MaxPractice_WheelZone_" + mesh.name, out _);
                if (copy == null) return null;
            }
            copy.name = "MaxPractice_WheelZone_" + mesh.name;
            _ownedMeshes.Add(copy);
            return copy;
        }

        /// <summary><paramref name="bounds"/> pulled inside <paramref name="box"/>: a part wholly outside it ends up flat on its face.</summary>
        private static Bounds Clamp(Bounds bounds, Bounds box)
        {
            Vector3 min = Vector3.Max(box.min, Vector3.Min(bounds.min, box.max));
            Vector3 max = Vector3.Max(box.min, Vector3.Min(bounds.max, box.max));
            var result = new Bounds();
            result.SetMinMax(min, max);
            return result;
        }

        /// <summary>A box in rink space, in the space of a part placed by <paramref name="place"/>.</summary>
        private static Bounds ToLocal(Bounds box, Matrix4x4 place) => Transformed(box, place.inverse);

        /// <summary>The box round <paramref name="box"/>'s corners moved by <paramref name="matrix"/>.</summary>
        private static Bounds Transformed(Bounds box, Matrix4x4 matrix)
        {
            Vector3 min = box.min, max = box.max;
            var result = new Bounds(matrix.MultiplyPoint3x4(min), Vector3.zero);
            for (int i = 1; i < 8; i++)
            {
                result.Encapsulate(matrix.MultiplyPoint3x4(new Vector3(
                    (i & 1) == 0 ? min.x : max.x,
                    (i & 2) == 0 ? min.y : max.y,
                    (i & 4) == 0 ? min.z : max.z)));
            }
            return result;
        }

        /// <summary>
        /// Close on centre ice: a faceoff on the centre dot, one skater from each team with their
        /// blades down either side of the puck.
        /// </summary>
        private static bool CentreZone(Transform parent)
        {
            var zone = new Bounds(new Vector3(0f, 0.9f, 0f), new Vector3(7f, 1.8f, 7f));
            if (!AddRinkZone(parent, zone)) return false;

            // Each faces the net they shoot at: red's is down +X.
            AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, new Vector3(-1.5f, 0f, 0f), 90f, 1f);
            AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Red, new Vector3(1.5f, 0f, 0f), -90f, 1f);
            AddPuck(parent, new Vector3(0f, PuckHalfHeight * FaceoffPuckScale, 0f), Quaternion.identity, FaceoffPuckScale);
            return true;
        }

        private const float FaceoffPuckScale = 3f;

        /// <summary>How far out of the net a close-up stands its skater. /tp's own spot is further out, past the box.</summary>
        private const float ZoneSkaterOut = 4.5f;

        /// <summary>
        /// Close on <paramref name="team"/>'s net: the whole net on its goal line, and a skater in
        /// the team's colours out in the slot facing it, where /tp puts a skater.
        /// </summary>
        private static bool NetZone(Transform parent, PlayerTeam team)
        {
            if (!EnsureRink()) return false;

            Vector3 mouth = RinkMouth(team);
            var toCentre = new Vector3(mouth.x >= 0f ? -1f : 1f, 0f, 0f);

            // From just behind the net to the skater, and a little either side.
            Vector3 middle = mouth + toCentre * 2.4f;
            var zone = new Bounds(new Vector3(middle.x, 1f, middle.z), new Vector3(7.2f, 2f, 7f));
            if (!AddRinkZone(parent, zone)) return false;

            var spot = new GameObject("Net");
            spot.transform.SetParent(parent, false);
            spot.transform.localPosition = new Vector3(mouth.x, 0f, mouth.z);
            spot.transform.localRotation = Quaternion.LookRotation(toCentre);   // mouth out towards centre ice
            MiniNetAsset.AddPreviewNet(spot.transform, 1f);

            float facingNet = Mathf.Atan2(-toCentre.x, -toCentre.z) * Mathf.Rad2Deg;
            Vector3 feet = mouth + toCentre * ZoneSkaterOut;
            AddPlayer(parent, PlayerRole.Attacker, team, new Vector3(feet.x, 0f, feet.z), facingNet, 1f);
            return true;
        }

        /// <summary>Copy the rink's parts out of the level, once.</summary>
        private static bool EnsureRink()
        {
            if (_rinkParts.Count > 0) return true;
            if (_rinkTried) return false;

            Transform level = RinkCloneBuilder.FindLevelRoot();
            if (level == null) return false;   // not in a game yet: try again next time
            _rinkTried = true;

            Transform rink = level.Find("Rink");
            if (rink == null)
            {
                Debug.Log("[MaxPractice] Prop wheel: no Rink in the level, so the rink slices show icons.");
                return false;
            }
            Transform red = level.Find("Goal Red");
            Transform blue = level.Find("Goal Blue");

            Vector3 redAt = red != null ? red.position : GoalGeometry.Get(PlayerTeam.Red);
            Vector3 blueAt = blue != null ? blue.position : GoalGeometry.Get(PlayerTeam.Blue);
            Vector3 along = redAt - blueAt;
            along.y = 0f;
            if (along.sqrMagnitude < 1f) along = rink.forward;

            // Rink space: centre ice on the ice at the origin, red's net down +X.
            Vector3 centre = (redAt + blueAt) * 0.5f;
            centre.y = RinkCloneBuilder.IceSurfaceY;
            float yaw = Mathf.Atan2(-along.z, along.x) * Mathf.Rad2Deg;
            Matrix4x4 toRink = Matrix4x4.TRS(centre, Quaternion.Euler(0f, yaw, 0f), Vector3.one).inverse;

            _redGoal = Flat(toRink.MultiplyPoint3x4(redAt));
            _blueGoal = Flat(toRink.MultiplyPoint3x4(blueAt));
            float limit = RinkLength * RinkPartLimit;

            int copied = 0, batched = 0, skipped = 0, markings = 0;
            string firstFailure = null;
            Bounds? redFrame = null, blueFrame = null;
            foreach (Transform template in new[] { rink, blue, red })
            {
                if (template == null) continue;
                Matrix4x4 bakeDelta = RinkCloneVisuals.ResolveBakeDelta(template);

                foreach (MeshRenderer renderer in template.GetComponentsInChildren<MeshRenderer>(false))
                {
                    if (renderer == null || !renderer.enabled) continue;
                    MeshFilter filter = renderer.GetComponent<MeshFilter>();
                    Mesh mesh = filter != null ? filter.sharedMesh : null;
                    if (mesh == null) continue;

                    Vector3 size = renderer.bounds.size;
                    if (size.x > limit || size.z > limit)
                    {
                        skipped++;
                        continue;
                    }

                    // The lines, circles, creases and logos are MeshDecals, which hand their
                    // textures over in a property block: the preview's copy would draw them blank.
                    bool marking = renderer.GetComponent<MeshDecal>() != null;
                    if (marking) markings++;
                    bool frame = template != rink && !marking;
                    Material[] materials = WithBlockProperties(renderer, renderer.sharedMaterials);

                    if (frame)
                    {
                        Bounds inRink = Transformed(renderer.bounds, toRink);
                        if (template == red) redFrame = Grown(redFrame, inRink);
                        else blueFrame = Grown(blueFrame, inRink);
                    }

                    if (!renderer.isPartOfStaticBatch)
                    {
                        // A marking's mesh is its MeshDecal's, freed whenever it rebuilds.
                        if (marking && mesh.isReadable)
                        {
                            mesh = UnityEngine.Object.Instantiate(mesh);
                            mesh.name = "MaxPractice_WheelRink_" + renderer.name;
                            _ownedMeshes.Add(mesh);
                        }

                        Matrix4x4 place = toRink * renderer.transform.localToWorldMatrix;
                        _rinkParts.Add(new RinkPart
                        {
                            Mesh = mesh,
                            Materials = materials,
                            Place = place,
                            Bounds = Transformed(mesh.bounds, place),
                            Goal = frame
                        });
                        copied++;
                        continue;
                    }

                    // Batched: its geometry is a range of the level's combined mesh, baked in world
                    // space (or its batch root's). Copy the range out, straight into rink space.
                    int first = renderer.subMeshStartIndex;
                    int slices = first >= 0 ? MiniNetAsset.ResolveSliceCount(mesh, first, materials != null ? materials.Length : 1) : 0;
                    Matrix4x4 bakeToWorld = bakeDelta;
                    if (bakeToWorld == Matrix4x4.identity)
                    {
                        Transform batchRoot = MiniNetAsset.GetBatchRoot(renderer);
                        if (batchRoot != null) bakeToWorld = batchRoot.localToWorldMatrix;
                    }

                    string failure = "no submesh range";
                    Mesh copy = slices > 0
                        ? BatchedMeshCopy.Extract(mesh, first, slices, toRink * bakeToWorld, "MaxPractice_WheelRink_" + renderer.name, out failure)
                        : null;
                    if (copy == null)
                    {
                        skipped++;
                        if (firstFailure == null) firstFailure = "'" + renderer.name + "': " + failure;
                        continue;
                    }

                    _ownedMeshes.Add(copy);
                    _rinkParts.Add(new RinkPart
                    {
                        Mesh = copy,
                        Materials = SliceMaterials(materials, slices),
                        Place = Matrix4x4.identity,
                        Bounds = copy.bounds,
                        Goal = frame
                    });
                    batched++;
                }
            }

            _redMouth = Mouth(redFrame);
            _blueMouth = Mouth(blueFrame);

            Debug.Log($"[MaxPractice] Prop wheel: rink model has {copied + batched} part(s) ({batched} copied out of batches, " +
                      $"{markings} marking(s)), {skipped} left out{(firstFailure != null ? " - first: " + firstFailure : "")}.");
            return _rinkParts.Count > 0;
        }

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        private static Bounds Grown(Bounds? bounds, Bounds by)
        {
            if (!bounds.HasValue) return by;
            Bounds result = bounds.Value;
            result.Encapsulate(by);
            return result;
        }

        /// <summary>The middle of a goal frame's front, on the ice: the face nearer centre ice.</summary>
        private static Vector3? Mouth(Bounds? frame)
        {
            if (!frame.HasValue) return null;
            Bounds b = frame.Value;
            float x = Mathf.Abs(b.min.x) < Mathf.Abs(b.max.x) ? b.min.x : b.max.x;
            return new Vector3(x, 0f, b.center.z);
        }

        // The values a MeshDecal hands its renderer in a property block (DecalConstants), and the
        // usual ones a reskin might.
        private static readonly int[] BlockTextures =
            { Shader.PropertyToID("_DecalMap"), Shader.PropertyToID("_BaseMap"), Shader.PropertyToID("_MainTex") };
        private static readonly int[] BlockVectors =
            { Shader.PropertyToID("_DecalScaleOffset"), Shader.PropertyToID("_BaseColor"), Shader.PropertyToID("_Color") };
        private static readonly int[] BlockFloats = { Shader.PropertyToID("_DecalRepeat") };

        private static readonly MaterialPropertyBlock _block = new MaterialPropertyBlock();

        /// <summary>
        /// <paramref name="materials"/>, each with what <paramref name="renderer"/>'s property block
        /// sets on it written into a copy of its own, because the preview's copy of a renderer
        /// draws without the block.
        /// </summary>
        private static Material[] WithBlockProperties(Renderer renderer, Material[] materials)
        {
            if (materials == null || !renderer.HasPropertyBlock()) return materials;
            renderer.GetPropertyBlock(_block);
            if (_block.isEmpty) return materials;

            var result = (Material[])materials.Clone();
            for (int i = 0; i < result.Length; i++)
            {
                Material source = result[i];
                if (source == null) continue;

                Material made = null;
                foreach (int id in BlockTextures)
                {
                    if (!_block.HasTexture(id)) continue;
                    made = made ?? RinkMaterial(source);
                    made.SetTexture(id, KeptTexture(_block.GetTexture(id)));
                }
                foreach (int id in BlockVectors)
                {
                    if (!_block.HasVector(id) && !_block.HasColor(id)) continue;
                    made = made ?? RinkMaterial(source);
                    made.SetVector(id, _block.GetVector(id));
                }
                foreach (int id in BlockFloats)
                {
                    if (!_block.HasFloat(id)) continue;
                    made = made ?? RinkMaterial(source);
                    made.SetFloat(id, _block.GetFloat(id));
                }
                if (made != null) result[i] = made;
            }
            return result;
        }

        private static Material RinkMaterial(Material source)
        {
            var made = new Material(source) { name = source.name + " (MaxPractice wheel)" };
            _rinkMaterials.Add(made);
            return made;
        }

        /// <summary>
        /// <paramref name="texture"/>, or for a render texture a copy of it: a MeshDecal builds a
        /// strip of its textures into one, and frees it when it rebuilds or the level goes.
        /// </summary>
        private static Texture KeptTexture(Texture texture)
        {
            if (!(texture is RenderTexture source) || source == null) return texture;
            if (_textureCopies.TryGetValue(source, out Texture kept) && kept != null) return kept;

            var copy = new RenderTexture(source.descriptor) { name = "MaxPractice_Wheel_" + source.name };
            copy.Create();
            Graphics.Blit(source, copy);
            _textureCopies[source] = copy;
            return copy;
        }

        /// <summary>One material per copied submesh, the way the batch drew them.</summary>
        private static Material[] SliceMaterials(Material[] source, int count)
        {
            var materials = new Material[Math.Max(1, count)];
            for (int i = 0; i < materials.Length; i++)
                materials[i] = source != null && source.Length > 0 ? source[Math.Min(i, source.Length - 1)] : null;
            return materials;
        }

        // ------------------------------------------------------------------
        // Prefabs and parts
        // ------------------------------------------------------------------

        /// <summary>
        /// Something carrying Player's prefab references: PlayerManager's player prefab, or failing
        /// that any player in the scene (every one was made from it).
        /// </summary>
        private static Player PrefabSource()
        {
            if (_prefabSource != null) return _prefabSource;

            PlayerManager manager = Game.PlayerManager;
            if (manager != null && PlayerPrefabField != null) _prefabSource = PlayerPrefabField.GetValue(manager) as Player;
            if (_prefabSource == null) _prefabSource = UnityEngine.Object.FindAnyObjectByType<Player>();
            return _prefabSource;
        }

        private static PlayerBody BodyPrefab(PlayerRole role)
        {
            Player source = PrefabSource();
            FieldInfo field = role == PlayerRole.Goalie ? GoalieBodyField : SkaterBodyField;
            return source != null && field != null ? field.GetValue(source) as PlayerBody : null;
        }

        private static Stick StickPrefab(PlayerRole role)
        {
            Player source = PrefabSource();
            FieldInfo field = role == PlayerRole.Goalie ? GoalieStickField : SkaterStickField;
            return source != null && field != null ? field.GetValue(source) as Stick : null;
        }

        private static Puck PuckPrefab()
        {
            if (_puckPrefab != null) return _puckPrefab;
            PuckManager manager = UnityEngine.Object.FindAnyObjectByType<PuckManager>();
            if (manager != null && PuckPrefabField != null) _puckPrefab = PuckPrefabField.GetValue(manager) as Puck;
            return _puckPrefab;
        }

        /// <summary>
        /// Whether <paramref name="node"/> shows, read off a prefab: every object from it up to
        /// <paramref name="root"/> active, with <paramref name="shown"/> and <paramref name="hidden"/>
        /// standing in for what the game would switch on and off.
        /// </summary>
        private static bool Shows(Transform node, Transform root, HashSet<GameObject> shown, HashSet<GameObject> hidden)
        {
            for (Transform t = node; t != null; t = t.parent)
            {
                GameObject go = t.gameObject;
                if (hidden != null && hidden.Contains(go)) return false;
                if (!go.activeSelf && (shown == null || !shown.Contains(go))) return false;
                if (t == root) break;
            }
            return true;
        }

        /// <summary>One mesh under <paramref name="parent"/>, placed by <paramref name="place"/> (part to parent).</summary>
        private static void AddPart(Transform parent, string name, Mesh mesh, Material[] materials, Matrix4x4 place)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = place.GetColumn(3);
            go.transform.localRotation = place.rotation;
            go.transform.localScale = place.lossyScale;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;

            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = materials;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
        }

        /// <summary>Drop everything made here. Called when the wheel's stand-ins go.</summary>
        internal static void Dispose()
        {
            foreach (Mesh mesh in _ownedMeshes)
                if (mesh != null) UnityEngine.Object.Destroy(mesh);
            _ownedMeshes.Clear();
            _rinkParts.Clear();
            _rinkTried = false;
            _redMouth = null;
            _blueMouth = null;

            foreach (Material material in _rinkMaterials)
                if (material != null) UnityEngine.Object.Destroy(material);
            _rinkMaterials.Clear();

            foreach (Texture texture in _textureCopies.Values)
            {
                if (texture is RenderTexture copy && copy != null) copy.Release();
                if (texture != null) UnityEngine.Object.Destroy(texture);
            }
            _textureCopies.Clear();

            foreach (Material material in _materials.Values)
                if (material != null) UnityEngine.Object.Destroy(material);
            _materials.Clear();

            _prefabSource = null;
            _puckPrefab = null;
        }
    }
}
