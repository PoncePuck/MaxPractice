// BatchedMeshCopy.cs - Copy one object's geometry out of a static batch into a mesh of its own.
//
// The rink's goal frame is statically batched: its MeshFilter holds the whole scene batch and
// its renderer draws one submesh range of it. The mini net re-draws that range by hand
// (BatchedPartDrawer), which is fine on the ice but invisible to anything that copies
// MeshFilters - and that is exactly how the prop wheel's preview builds its model. So the
// preview gets a real copy of the range instead.
//
// A batch is rarely CPU-readable in a player build. When it is not, the range's vertices and
// indices are read back from the mesh's own GPU buffers - once, for a model that is built once -
// and then checked against the bounds Unity keeps for every submesh, so a readback that came
// back empty or garbled is caught rather than drawn.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace MaxPractice
{
    internal static class BatchedMeshCopy
    {
        private sealed class VertexData
        {
            public Vector3[] Positions;
            public Vector3[] Normals;
            public Vector4[] Tangents;
            public Vector2[] Uv;
            public Color[] Colors;
        }

        /// <summary>
        /// Copy submeshes <paramref name="firstSubMesh"/> .. +<paramref name="sliceCount"/> of
        /// <paramref name="source"/> into a new mesh, one submesh per slice, every vertex moved by
        /// <paramref name="toLocal"/> (batch space to wherever the copy will sit).
        /// </summary>
        /// <returns>The copy, which the caller owns, or null with <paramref name="failure"/> saying why.</returns>
        internal static Mesh Extract(Mesh source, int firstSubMesh, int sliceCount, Matrix4x4 toLocal, string name,
                                     out string failure)
        {
            failure = null;
            try
            {
                if (source == null) { failure = "no mesh"; return null; }
                if (firstSubMesh < 0 || sliceCount <= 0 || firstSubMesh + sliceCount > source.subMeshCount)
                {
                    failure = "submesh range is outside the mesh";
                    return null;
                }

                var slices = new SubMeshDescriptor[sliceCount];
                int first = int.MaxValue, end = 0;
                for (int i = 0; i < sliceCount; i++)
                {
                    SubMeshDescriptor slice = source.GetSubMesh(firstSubMesh + i);
                    if (slice.topology != MeshTopology.Triangles)
                    {
                        failure = "submesh is " + slice.topology + ", not triangles";
                        return null;
                    }
                    slices[i] = slice;
                    first = Math.Min(first, slice.firstVertex);
                    end = Math.Max(end, slice.firstVertex + slice.vertexCount);
                }
                if (end <= first) { failure = "submesh range has no vertices"; return null; }

                bool readable = source.isReadable;
                VertexData vertices = readable ? ReadCpu(source, first, end) : ReadGpu(source, first, end, out failure);
                if (vertices == null) { failure = failure ?? "could not read the vertices"; return null; }

                var triangles = new int[sliceCount][];
                for (int i = 0; i < sliceCount; i++)
                {
                    int[] indices = readable
                        ? source.GetIndices(firstSubMesh + i, true)
                        : ReadGpuIndices(source, slices[i], out failure);
                    if (indices == null) { failure = failure ?? "could not read the indices"; return null; }

                    // Into the copy's own numbering, which starts at the range's first vertex.
                    for (int k = 0; k < indices.Length; k++)
                    {
                        int v = indices[k] - first;
                        if (v < 0 || v >= end - first)
                        {
                            failure = "an index points outside the submesh's vertices";
                            return null;
                        }
                        indices[k] = v;
                    }
                    triangles[i] = indices;
                }

                if (!Plausible(vertices.Positions, triangles, slices, out failure)) return null;

                return Build(vertices, triangles, toLocal, name);
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name + ": " + ex.Message;
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Reading
        // ------------------------------------------------------------------

        private static VertexData ReadCpu(Mesh mesh, int first, int end)
        {
            int count = end - first;
            var data = new VertexData
            {
                Positions = Slice(mesh.vertices, first, count),
                Normals = Slice(mesh.normals, first, count),
                Tangents = Slice(mesh.tangents, first, count),
                Uv = Slice(mesh.uv, first, count),
                Colors = Slice(mesh.colors, first, count)
            };
            return data.Positions != null ? data : null;
        }

        /// <summary>Part of a per-vertex array, or null when the mesh does not have that channel.</summary>
        private static T[] Slice<T>(T[] all, int first, int count)
        {
            if (all == null || all.Length < first + count) return null;
            var part = new T[count];
            Array.Copy(all, first, part, 0, count);
            return part;
        }

        /// <summary>
        /// The range's vertices straight from the GPU, decoded per the mesh's vertex layout.
        /// Position, normal, tangent, first UV set and colour - all a lit material needs. Anything
        /// else (lightmap UVs, say) is left off; the copy is not lightmapped anyway.
        /// </summary>
        private static VertexData ReadGpu(Mesh mesh, int first, int end, out string failure)
        {
            failure = null;
            int count = end - first;
            var data = new VertexData();
            var streams = new Dictionary<int, byte[]>();

            foreach (VertexAttributeDescriptor attribute in mesh.GetVertexAttributes())
            {
                if (!IsWanted(attribute.attribute)) continue;

                int stride = mesh.GetVertexBufferStride(attribute.stream);
                if (!streams.TryGetValue(attribute.stream, out byte[] bytes))
                {
                    bytes = new byte[count * stride];
                    using (GraphicsBuffer buffer = mesh.GetVertexBuffer(attribute.stream))
                    {
                        if (buffer == null)
                        {
                            failure = "no GPU vertex buffer for stream " + attribute.stream;
                            return null;
                        }
                        // Counted in the array's own element - bytes here - so this is the
                        // range's byte offset and length within the stream.
                        buffer.GetData(bytes, 0, first * stride, bytes.Length);
                    }
                    streams[attribute.stream] = bytes;
                }

                int size = FormatSize(attribute.format);
                int offset = mesh.GetVertexAttributeOffset(attribute.attribute);
                if (size == 0 || offset < 0 || offset + size * attribute.dimension > stride)
                {
                    if (attribute.attribute == VertexAttribute.Position)
                    {
                        failure = "positions are stored as " + attribute.format + " x" + attribute.dimension;
                        return null;
                    }
                    continue;   // a channel we cannot decode is left off; the copy still draws
                }

                Decode(data, attribute, bytes, stride, offset, size, count);
            }

            if (data.Positions == null) { failure = "no usable positions in the vertex layout"; return null; }
            return data;
        }

        private static bool IsWanted(VertexAttribute attribute) =>
            attribute == VertexAttribute.Position || attribute == VertexAttribute.Normal ||
            attribute == VertexAttribute.Tangent || attribute == VertexAttribute.TexCoord0 ||
            attribute == VertexAttribute.Color;

        private static void Decode(VertexData data, VertexAttributeDescriptor attribute, byte[] bytes,
                                   int stride, int offset, int size, int count)
        {
            VertexAttributeFormat format = attribute.format;
            int dimension = attribute.dimension;

            switch (attribute.attribute)
            {
                case VertexAttribute.Position:
                    if (dimension < 3) return;
                    data.Positions = new Vector3[count];
                    for (int v = 0; v < count; v++)
                    {
                        int at = v * stride + offset;
                        data.Positions[v] = new Vector3(Read(bytes, at, format), Read(bytes, at + size, format), Read(bytes, at + 2 * size, format));
                    }
                    break;

                case VertexAttribute.Normal:
                    if (dimension < 3) return;
                    data.Normals = new Vector3[count];
                    for (int v = 0; v < count; v++)
                    {
                        int at = v * stride + offset;
                        data.Normals[v] = new Vector3(Read(bytes, at, format), Read(bytes, at + size, format), Read(bytes, at + 2 * size, format));
                    }
                    break;

                case VertexAttribute.Tangent:
                    if (dimension < 4) return;
                    data.Tangents = new Vector4[count];
                    for (int v = 0; v < count; v++)
                    {
                        int at = v * stride + offset;
                        data.Tangents[v] = new Vector4(Read(bytes, at, format), Read(bytes, at + size, format),
                                                       Read(bytes, at + 2 * size, format), Read(bytes, at + 3 * size, format));
                    }
                    break;

                case VertexAttribute.TexCoord0:
                    if (dimension < 2) return;
                    data.Uv = new Vector2[count];
                    for (int v = 0; v < count; v++)
                    {
                        int at = v * stride + offset;
                        data.Uv[v] = new Vector2(Read(bytes, at, format), Read(bytes, at + size, format));
                    }
                    break;

                case VertexAttribute.Color:
                    if (dimension < 4) return;
                    data.Colors = new Color[count];
                    for (int v = 0; v < count; v++)
                    {
                        int at = v * stride + offset;
                        data.Colors[v] = new Color(Read(bytes, at, format), Read(bytes, at + size, format),
                                                   Read(bytes, at + 2 * size, format), Read(bytes, at + 3 * size, format));
                    }
                    break;
            }
        }

        private static float Read(byte[] bytes, int at, VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32: return BitConverter.ToSingle(bytes, at);
                case VertexAttributeFormat.Float16: return Mathf.HalfToFloat(BitConverter.ToUInt16(bytes, at));
                case VertexAttributeFormat.UNorm8: return bytes[at] / 255f;
                case VertexAttributeFormat.SNorm8: return Mathf.Max((sbyte)bytes[at] / 127f, -1f);
                case VertexAttributeFormat.UNorm16: return BitConverter.ToUInt16(bytes, at) / 65535f;
                case VertexAttributeFormat.SNorm16: return Mathf.Max(BitConverter.ToInt16(bytes, at) / 32767f, -1f);
                case VertexAttributeFormat.UInt8: return bytes[at];
                case VertexAttributeFormat.SInt8: return (sbyte)bytes[at];
                case VertexAttributeFormat.UInt16: return BitConverter.ToUInt16(bytes, at);
                case VertexAttributeFormat.SInt16: return BitConverter.ToInt16(bytes, at);
                case VertexAttributeFormat.UInt32: return BitConverter.ToUInt32(bytes, at);
                case VertexAttributeFormat.SInt32: return BitConverter.ToInt32(bytes, at);
                default: return 0f;
            }
        }

        private static int FormatSize(VertexAttributeFormat format)
        {
            switch (format)
            {
                case VertexAttributeFormat.Float32:
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    return 4;
                case VertexAttributeFormat.Float16:
                case VertexAttributeFormat.UNorm16:
                case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    return 2;
                case VertexAttributeFormat.UNorm8:
                case VertexAttributeFormat.SNorm8:
                case VertexAttributeFormat.UInt8:
                case VertexAttributeFormat.SInt8:
                    return 1;
                default:
                    return 0;
            }
        }

        /// <summary>The slice's indices, with its base vertex added, straight from the GPU.</summary>
        private static int[] ReadGpuIndices(Mesh mesh, SubMeshDescriptor slice, out string failure)
        {
            failure = null;
            var indices = new int[slice.indexCount];
            using (GraphicsBuffer buffer = mesh.GetIndexBuffer())
            {
                if (buffer == null) { failure = "no GPU index buffer"; return null; }

                if (mesh.indexFormat == IndexFormat.UInt16)
                {
                    var raw = new ushort[slice.indexCount];
                    buffer.GetData(raw, 0, slice.indexStart, slice.indexCount);
                    for (int i = 0; i < raw.Length; i++) indices[i] = raw[i] + slice.baseVertex;
                }
                else
                {
                    var raw = new uint[slice.indexCount];
                    buffer.GetData(raw, 0, slice.indexStart, slice.indexCount);
                    for (int i = 0; i < raw.Length; i++) indices[i] = (int)raw[i] + slice.baseVertex;
                }
            }
            return indices;
        }

        // ------------------------------------------------------------------
        // Checking and building
        // ------------------------------------------------------------------

        /// <summary>
        /// Each slice's triangles against the bounds Unity keeps for that submesh. A readback that
        /// silently came back as zeros, or from the wrong place, cannot pass this.
        /// </summary>
        private static bool Plausible(Vector3[] positions, int[][] triangles, SubMeshDescriptor[] slices, out string failure)
        {
            failure = null;
            for (int i = 0; i < slices.Length; i++)
            {
                int[] tris = triangles[i];
                if (tris.Length < 3) { failure = "submesh has no triangles"; return false; }

                var actual = new Bounds(positions[tris[0]], Vector3.zero);
                for (int k = 1; k < tris.Length; k++) actual.Encapsulate(positions[tris[k]]);

                // Written as "not within", so a NaN fails it too.
                float actualSize = actual.size.sqrMagnitude;
                if (!(actualSize > 1e-8f && actualSize < 1e8f))
                {
                    failure = "read-back geometry has no sensible size (" + actual.size + ")";
                    return false;
                }

                Bounds expected = slices[i].bounds;
                if (expected.size.sqrMagnitude < 1e-10f) continue;   // nothing kept to check against

                float tolerance = 0.01f + 0.02f * expected.size.magnitude;
                if (!((actual.center - expected.center).magnitude <= tolerance) ||
                    !((actual.size - expected.size).magnitude <= tolerance))
                {
                    failure = $"read-back geometry {actual.size:F2} @ {actual.center:F2} does not match " +
                              $"the submesh's {expected.size:F2} @ {expected.center:F2}";
                    return false;
                }
            }
            return true;
        }

        private static Mesh Build(VertexData data, int[][] triangles, Matrix4x4 toLocal, string name)
        {
            int count = data.Positions.Length;
            bool mirrored = toLocal.determinant < 0f;

            var positions = new Vector3[count];
            for (int i = 0; i < count; i++) positions[i] = toLocal.MultiplyPoint3x4(data.Positions[i]);

            var mesh = new Mesh { name = name, hideFlags = HideFlags.HideAndDontSave };
            if (count > 65535) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = positions;

            if (data.Normals != null)
            {
                Matrix4x4 normalMatrix = toLocal.inverse.transpose;
                var normals = new Vector3[count];
                for (int i = 0; i < count; i++) normals[i] = normalMatrix.MultiplyVector(data.Normals[i]).normalized;
                mesh.normals = normals;
            }

            if (data.Tangents != null)
            {
                var tangents = new Vector4[count];
                for (int i = 0; i < count; i++)
                {
                    Vector4 t = data.Tangents[i];
                    Vector3 axis = toLocal.MultiplyVector(new Vector3(t.x, t.y, t.z)).normalized;
                    tangents[i] = new Vector4(axis.x, axis.y, axis.z, mirrored ? -t.w : t.w);
                }
                mesh.tangents = tangents;
            }

            if (data.Uv != null) mesh.uv = data.Uv;
            if (data.Colors != null) mesh.colors = data.Colors;

            mesh.subMeshCount = triangles.Length;
            for (int s = 0; s < triangles.Length; s++)
            {
                int[] tris = triangles[s];
                // A mirroring matrix turns every triangle inside out; swap two corners back.
                if (mirrored)
                {
                    for (int k = 0; k + 2 < tris.Length; k += 3)
                    {
                        int swap = tris[k + 1];
                        tris[k + 1] = tris[k + 2];
                        tris[k + 2] = swap;
                    }
                }
                mesh.SetTriangles(tris, s, false);
            }

            mesh.RecalculateBounds();
            if (data.Normals == null) mesh.RecalculateNormals();
            return mesh;
        }
    }
}
