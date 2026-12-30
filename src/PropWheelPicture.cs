// PropWheelPicture.cs - Where a prop wheel slice's picture is taken from.
//
// A slot's picture is the game's ModelPreview, which points at the middle of the model's bounds
// from far enough off to fit the whole sphere round them. That suits a cone. A player holding a
// stick has bounds far bigger than the figure in them, off to one side, so the figure comes out
// small and off centre, and each picture a different size.
//
// A WheelPicture says instead what the camera looks at and from how far. Frame gets the preview
// there without touching it: an invisible box makes the bounds sit round the chosen point, and
// ModelPreview.Fill is set to the value that brings the camera to the chosen distance.

using UnityEngine;
using UnityEngine.Rendering;

namespace MaxPractice
{
    internal struct WheelPicture
    {
        // ModelPreview.StudioFieldOfView and ModelPreviewManager.FramePadding.
        private const float FieldOfView = 20f;
        private const float FramePadding = 1.05f;

        private static readonly float Slope = Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad);

        /// <summary>The camera's angles, as ModelPreview takes them: yaw 180 looks at the model's +Z side.</summary>
        internal float Yaw;
        internal float Pitch;

        /// <summary>What it looks at, in the model's space, and from how far.</summary>
        internal Vector3 Centre;
        internal float Distance;

        /// <summary>What ModelPreview.Fill has to be for that. 0 until Frame has run.</summary>
        internal float Fill;

        internal WheelPicture(float yaw, float pitch, Vector3 centre, float distance)
        {
            Yaw = yaw;
            Pitch = pitch;
            Centre = centre;
            Distance = distance;
            Fill = 0f;
        }

        /// <summary>Settle the framing of the model under <paramref name="model"/>, once it is complete.</summary>
        internal void Frame(Transform model)
        {
            if (Distance <= 0f || !TryGetBounds(model, out Bounds bounds, out Material material)) return;

            Vector3 a = bounds.max - Centre, b = bounds.min - Centre;
            var reach = new Vector3(
                Mathf.Max(Mathf.Abs(a.x), Mathf.Abs(b.x)),
                Mathf.Max(Mathf.Abs(a.y), Mathf.Abs(b.y)),
                Mathf.Max(Mathf.Abs(a.z), Mathf.Abs(b.z)));
            AddBox(model, Centre, reach, material);

            // ModelPreviewManager.GetFittingDistance, turned round to give Fill.
            float sine = Mathf.Min(0.999f, FramePadding * reach.magnitude / Distance);
            Fill = Mathf.Tan(Mathf.Asin(sine)) / Slope;
        }

        /// <summary>
        /// Where a point of the model lands in a picture <paramref name="aspect"/> times as wide as
        /// it is tall: 0 to 1 across and down.
        /// </summary>
        internal Vector2 Locate(Vector3 point, float aspect)
        {
            Quaternion look = Quaternion.Euler(Pitch, Yaw, 0f);
            Vector3 seen = Quaternion.Inverse(look) * (point - (Centre - look * Vector3.forward * Distance));
            float reach = seen.z * Slope;
            if (reach <= 0f) return new Vector2(0.5f, 0.5f);
            return new Vector2(0.5f + 0.5f * seen.x / (reach * aspect), 0.5f - 0.5f * seen.y / reach);
        }

        /// <summary>The bounds of every mesh under <paramref name="model"/>, in its space, as the preview will measure them.</summary>
        internal static bool TryGetBounds(Transform model, out Bounds bounds, out Material material)
        {
            bounds = default;
            material = null;
            bool any = false;
            Matrix4x4 toModel = model.worldToLocalMatrix;
            foreach (MeshFilter filter in model.GetComponentsInChildren<MeshFilter>())
            {
                var renderer = filter.GetComponent<MeshRenderer>();
                if (filter.sharedMesh == null || renderer == null) continue;
                if (material == null) material = renderer.sharedMaterial;

                Matrix4x4 place = toModel * filter.transform.localToWorldMatrix;
                Vector3 min = filter.sharedMesh.bounds.min, max = filter.sharedMesh.bounds.max;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = place.MultiplyPoint3x4(Corner(i, min, max));
                    if (!any) { bounds = new Bounds(corner, Vector3.zero); any = true; }
                    else bounds.Encapsulate(corner);
                }
            }
            return any && material != null && bounds.size.sqrMagnitude > 1e-8f;
        }

        /// <summary>
        /// A box the preview measures and nobody sees: a mesh with corners at the box's corners and
        /// one triangle that starts and ends on the same point.
        /// </summary>
        internal static void AddBox(Transform model, Vector3 centre, Vector3 reach, Material material)
        {
            var corners = new Vector3[8];
            for (int i = 0; i < corners.Length; i++) corners[i] = Corner(i, centre - reach, centre + reach);

            var mesh = new Mesh { name = "MaxPractice_PreviewFrame", hideFlags = HideFlags.HideAndDontSave };
            mesh.vertices = corners;
            mesh.triangles = new[] { 0, 0, 0 };
            mesh.RecalculateBounds();

            var frame = new GameObject("PreviewFrame");
            frame.transform.SetParent(model, false);
            frame.AddComponent<MeshFilter>().sharedMesh = mesh;
            frame.AddComponent<OwnedMesh>().Mesh = mesh;
            var renderer = frame.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
        }

        private static Vector3 Corner(int i, Vector3 min, Vector3 max) => new Vector3(
            (i & 1) == 0 ? min.x : max.x,
            (i & 2) == 0 ? min.y : max.y,
            (i & 4) == 0 ? min.z : max.z);
    }
}
