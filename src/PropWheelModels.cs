// PropWheelModels.cs - The pictures for the prop wheel's Goalies & Traffic and Rinks & Teleports
// slices, built from the game's own models.
//
// A slot's preview (the game's ModelPreview) renders a copy of every active MeshFilter under the
// slice's stand-in, drawn with that renderer's shared materials. These builders put the game's
// own meshes under a stand-in, one simple subject to a slice:
//
//   * Players: the bodies the game spawns for a skater and a goalie (Player's
//     playerBodyAttackerPrefab / playerBodyGoaliePrefab) in the stock look - helmet or mask, the
//     stock jersey in the team's colours, pads on a goalie - holding the role's stock stick. A
//     goalie is down in the game's own butterfly, a skater leans into their stride. The game puts
//     jersey textures on through a MaterialPropertyBlock, which a preview copy would lose, so the
//     jersey is put on a copy of its material instead, one per team.
//   * Pucks: PuckManager's puck prefab.
//   * Nets: the arena's own goals, each team's its own (MiniNetAsset.AddPreviewNet).
//   * Ice: a rink, centre ice, a crease and stands for the players, drawn for this size (PropWheelIce).
//
// No prefab is instantiated. Parts are copied out of the prefabs' hierarchies, never spawned, so
// no game script runs on them. A builder that cannot find what it needs returns false, and the
// slice shows its flat icon instead (PropWheelIcons).
//
// Model space: y = 0 is the ice, +Z faces the camera at yaw 180.
//
// Every picture says where its camera stands (WheelPicture), so that the subject fills the slot
// whatever the bounds of its parts: a circle on the Goalies & Traffic page, a box RinksAspect
// times as wide as it is tall on the other. Move something in a scene and its camera wants
// moving with it.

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

        /// <summary>How much wider than tall the pictures on the Rinks &amp; Teleports page are.</summary>
        internal const float RinksAspect = 134f / 86f;

        /// <summary>Half the thickness of the game's puck, for standing one on the ice.</summary>
        private const float PuckHalfHeight = 0.05f;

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
        private static readonly FieldInfo GroinBoneField = AccessTools.Field(typeof(PlayerMesh), "groinBone");
        private static readonly FieldInfo TorsoBoneField = AccessTools.Field(typeof(PlayerMesh), "torsoBone");
        private static readonly FieldInfo HeadBoneField = AccessTools.Field(typeof(PlayerMesh), "headBone");
        private static readonly FieldInfo PadPositionsField = AccessTools.Field(typeof(PlayerLegPad), "positions");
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
        /// <paramref name="parent"/>, and where its picture is taken from. False when the game's
        /// models could not be found; the caller then clears whatever was added and the slice
        /// shows its icon.
        /// </summary>
        internal static bool Build(WheelSlice slice, Transform parent, out WheelPicture picture)
        {
            picture = default;
            if (!Compose(slice, parent, ref picture)) return false;
            picture.Frame(parent);
            return true;
        }

        private static bool Compose(WheelSlice slice, Transform parent, ref WheelPicture picture)
        {
            switch (slice)
            {
                case WheelSlice.RedGoalie: return Goalie(parent, PlayerTeam.Red, ref picture);
                case WheelSlice.BlueGoalie: return Goalie(parent, PlayerTeam.Blue, ref picture);
                case WheelSlice.Traffic: return Traffic(parent, ref picture);
                case WheelSlice.RecordTraffic: return Recording(parent, ref picture);
                case WheelSlice.SavePractice: return PadSave(parent, ref picture);
                case WheelSlice.TipPractice: return Tip(parent, ref picture);

                case WheelSlice.Rink1:
                case WheelSlice.Rink2:
                case WheelSlice.Rink3:
                case WheelSlice.Rink4:
                case WheelSlice.Rink5:
                case WheelSlice.NewRink:
                    picture = new WheelPicture(180f, 58f, new Vector3(0f, 0.485f, -0.728f), 18.091f);
                    return PropWheelIce.AddRink(parent);

                case WheelSlice.TeleportCenter: return CentreIce(parent, ref picture);
                case WheelSlice.TeleportRedNet: return Net(parent, PlayerTeam.Red, ref picture);
                case WheelSlice.TeleportBlueNet: return Net(parent, PlayerTeam.Blue, ref picture);
            }
            return false;
        }

        /// <summary>A goalie in the team's colours, down in the butterfly with their stick across.</summary>
        private static bool Goalie(Transform parent, PlayerTeam team, ref WheelPicture picture)
        {
            picture = new WheelPicture(205f, 14f, new Vector3(0.161f, 0.555f, 0.597f), 7.544f);
            var pose = new Pose { Pads = PlayerLegPadState.Butterfly, Drop = 0.3f, Lean = 14f };
            return PropWheelIce.AddStand(parent, 0f, 0.25f, 1.2f, true)
                && AddPlayer(parent, PlayerRole.Goalie, team, Vector3.zero, 0f, pose,
                             new Vector3(0.1f, 0.02f, 0.8f), new Vector3(0.5f, 1f, 0.45f));
        }

        // How a skater holds their stick: the blade out in front on the ice, and the point up the
        // shaft it is held at.
        private static readonly Vector3 SkaterBlade = new Vector3(0.25f, 0.02f, 1f);
        private static readonly Vector3 SkaterGrip = new Vector3(0.2f, 1.1f, 0.25f);

        /// <summary>
        /// How long a stick is in a player's hands here, next to the game's. A player has no arms and
        /// no legs to set beside it, and at full size it is all there is to see.
        /// </summary>
        private const float HeldStick = 0.62f;

        /// <summary>Skaters skate across the picture, left to right.</summary>
        private const float SkaterYaw = -65f;
        private static readonly Pose Stride = new Pose { Lean = 18f, Drop = 0.18f };

        /// <summary>Two skaters, one from each team, skating the same way, one a stride behind.</summary>
        private static bool Traffic(Transform parent, ref WheelPicture picture)
        {
            picture = new WheelPicture(192f, 14f, new Vector3(-0.427f, 0.528f, 0.364f), 9.495f);
            return PropWheelIce.AddStand(parent, -0.45f, 0.25f, 1.5f, false)
                && AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Red, new Vector3(-0.38f, 0f, 0.4f), SkaterYaw, Stride, SkaterBlade, SkaterGrip)
                && AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, new Vector3(0.38f, 0f, -0.4f), SkaterYaw, Stride, SkaterBlade, SkaterGrip);
        }

        /// <summary>One skater. The record light goes on top (WheelIcon.RecordBadge).</summary>
        private static bool Recording(Transform parent, ref WheelPicture picture)
        {
            picture = new WheelPicture(192f, 14f, new Vector3(-0.407f, 0.652f, 0.329f), 7.688f);
            return PropWheelIce.AddStand(parent, -0.42f, 0.27f, 1.05f, false)
                && AddPlayer(parent, PlayerRole.Attacker, PlayerTeam.Blue, Vector3.zero, SkaterYaw, Stride, SkaterBlade, SkaterGrip);
        }

        /// <summary>A goalie with both pads kicked out, and the puck coming off one of them.</summary>
        private static bool PadSave(Transform parent, ref WheelPicture picture)
        {
            picture = new WheelPicture(197f, 13f, new Vector3(0.137f, 0.416f, 0.701f), 8.464f);
            var pose = new Pose { Pads = PlayerLegPadState.ButterflyExtended, Drop = 0.28f, Lean = 14f, Look = 45f };
            return PropWheelIce.AddStand(parent, 0f, 0.25f, 1.45f, true)
                && AddPlayer(parent, PlayerRole.Goalie, PlayerTeam.Red, Vector3.zero, 0f, pose,
                             new Vector3(-0.05f, 0.02f, 0.8f), new Vector3(0.45f, 1f, 0.42f))
                && AddPuck(parent, new Vector3(1.15f, 0.85f, 0.75f), Quaternion.Euler(35f, 10f, 25f), 1.8f);
        }

        /// <summary>A stick on the ice, with a puck coming off its blade.</summary>
        private static bool Tip(Transform parent, ref WheelPicture picture)
        {
            picture = new WheelPicture(200f, 12f, new Vector3(0.337f, 0.661f, 0.033f), 7.941f);
            Stick stick = StickPrefab(PlayerRole.Attacker);
            return stick != null
                && PropWheelIce.AddStand(parent, 0.45f, 0.25f, 0.95f, false)
                && AddStick(parent, stick, PlayerTeam.Red, new Vector3(0.75f, 0.1f, 0.4f), new Vector3(-0.4f, 1.15f, -0.3f))
                && AddPuck(parent, new Vector3(1.1f, 0.51f, 0.48f), Quaternion.Euler(50f, -20f, -25f), 1.6f);
        }

        /// <summary>A puck on the centre dot.</summary>
        private static bool CentreIce(Transform parent, ref WheelPicture picture)
        {
            const float PuckSize = 2.6f;
            picture = new WheelPicture(197f, 36f, new Vector3(0.058f, -0.223f, 0.19f), 9.852f);
            return PropWheelIce.AddCentre(parent)
                && AddPuck(parent, new Vector3(0f, PuckHalfHeight * PuckSize, 0f), Quaternion.identity, PuckSize);
        }

        /// <summary>A team's own net on its crease, red's and blue's facing each other across the wheel.</summary>
        private static bool Net(Transform parent, PlayerTeam team, ref WheelPicture picture)
        {
            float side = team == PlayerTeam.Red ? 1f : -1f;
            picture = new WheelPicture(180f + 23f * side, 24f, new Vector3(0.076f * side, 0.365f, 0.526f), 10.922f);
            if (!PropWheelIce.AddCrease(parent)) return false;
            MiniNetAsset.AddPreviewNet(parent, team);
            return true;
        }

        // ------------------------------------------------------------------
        // Players
        // ------------------------------------------------------------------

        /// <summary>How a player is posed, on top of how their prefab stands.</summary>
        private struct Pose
        {
            /// <summary>Where a goalie's pads are, of the places the game moves them between.</summary>
            public PlayerLegPadState Pads;

            /// <summary>How far down the body is let, onto its pads.</summary>
            public float Drop;

            /// <summary>Degrees the body leans forward, and the head is turned.</summary>
            public float Lean, Look;
        }

        private struct JerseyTexture
        {
            public int Index;
            public string Property;
            public Texture Texture;
        }

        /// <summary>
        /// A player in the stock look: <paramref name="role"/>'s body and stick in
        /// <paramref name="team"/>'s colours, at <paramref name="feet"/>, turned
        /// <paramref name="yaw"/> degrees from facing +Z. The stick's blade is at
        /// <paramref name="blade"/>, its shaft through <paramref name="grip"/>, both as the player
        /// sees them.
        ///
        /// A player has no legs, so even with their feet on the ice a skater is a little off it. In
        /// play they hover most of a metre up, which in a picture is a figure that has come loose.
        /// </summary>
        private static bool AddPlayer(Transform parent, PlayerRole role, PlayerTeam team, Vector3 feet, float yaw, Pose pose,
                                      Vector3 blade, Vector3 grip)
        {
            PlayerBody body = BodyPrefab(role);
            PlayerMesh mesh = body != null ? body.GetComponentInChildren<PlayerMesh>(true) : null;
            if (mesh == null) return false;

            var holder = new GameObject(role + " " + team);
            holder.transform.SetParent(parent, false);
            holder.transform.localPosition = feet;
            holder.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);

            Transform root = body.transform;
            var shown = new HashSet<GameObject>();
            var hidden = new HashSet<GameObject>();
            Dress(mesh, role, shown, hidden);
            Dictionary<Renderer, JerseyTexture> jerseys = JerseyTextures(mesh, team);
            Dictionary<Transform, Matrix4x4> posed = Posed(mesh, role, pose);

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

                AddPart(holder.transform, renderer.name, filter.sharedMesh, materials, PlaceIn(root, renderer.transform, posed));
                parts++;
            }

            if (parts == 0)
            {
                UnityEngine.Object.DestroyImmediate(holder);
                return false;
            }

            Stick stick = StickPrefab(role);
            if (stick != null) AddStick(holder.transform, stick, team, blade, grip, HeldStick);
            return true;
        }

        /// <summary>The joints a pose moves, each with its new place on the joint above it.</summary>
        private static Dictionary<Transform, Matrix4x4> Posed(PlayerMesh mesh, PlayerRole role, Pose pose)
        {
            var posed = new Dictionary<Transform, Matrix4x4>();
            Move(posed, GroinBoneField?.GetValue(mesh) as Transform, new Vector3(0f, -pose.Drop, 0f), Quaternion.identity);
            Move(posed, TorsoBoneField?.GetValue(mesh) as Transform, Vector3.zero, Quaternion.Euler(pose.Lean, 0f, 0f));
            if (pose.Look != 0f)   // turned, and most of the way back up from the lean
                Move(posed, HeadBoneField?.GetValue(mesh) as Transform, Vector3.zero, Quaternion.Euler(-pose.Lean * 0.7f, pose.Look, 0f));

            if (role != PlayerRole.Goalie) return posed;
            foreach (PlayerLegPad pad in new[] { mesh.PlayerLegPadLeft, mesh.PlayerLegPadRight })
            {
                if (pad == null || !(PadPositionsField?.GetValue(pad) is IDictionary positions)) continue;
                if (positions[pose.Pads] is Transform at && at != null)
                    posed[pad.transform] = Matrix4x4.TRS(at.localPosition, at.localRotation, pad.transform.localScale);
            }
            return posed;
        }

        private static void Move(Dictionary<Transform, Matrix4x4> posed, Transform joint, Vector3 by, Quaternion turn)
        {
            if (joint != null) posed[joint] = Matrix4x4.TRS(joint.localPosition + by, joint.localRotation * turn, joint.localScale);
        }

        /// <summary>Where a part of a prefab sits in its root's space, with some of the joints on the way moved.</summary>
        private static Matrix4x4 PlaceIn(Transform root, Transform part, Dictionary<Transform, Matrix4x4> posed)
        {
            Matrix4x4 place = Matrix4x4.identity;
            for (Transform t = part; t != null && t != root; t = t.parent)
            {
                if (!posed.TryGetValue(t, out Matrix4x4 step)) step = Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale);
                place = step * place;
            }
            return place;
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
        internal static bool AddStick(Transform parent, Stick stick, PlayerTeam team, Vector3 blade, Vector3 focus, float size = 1f)
        {
            Transform root = stick.transform;
            Quaternion rotation = Quaternion.LookRotation(blade - focus, Vector3.up);
            Vector3 handle = BladeHandleIn(stick);
            Vector3 scale = root.localScale * size;
            Vector3 position = blade - rotation * Vector3.Scale(scale, handle);
            Matrix4x4 place = Matrix4x4.TRS(position, rotation, scale) * root.worldToLocalMatrix;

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
            PropWheelIce.Dispose();

            foreach (Material material in _materials.Values)
                if (material != null) UnityEngine.Object.Destroy(material);
            _materials.Clear();

            _prefabSource = null;
            _puckPrefab = null;
        }
    }
}
