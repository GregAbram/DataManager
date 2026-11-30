using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using DataManager;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ParaViewLink
{
    /// <summary>Interleaved vertex used by the ScalarField shaders. Value is the
    /// colour-by value normalised to the range the mesh was built with
    /// (BuiltMesh.ColorLo..ColorHi), unclamped; the shader remaps it to the
    /// colormap's current range (_ColorScale, _ColorOffset), so a range change
    /// needs no rebuild.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ScalarVertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public float Value;

        public static readonly VertexAttributeDescriptor[] Layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position,  VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Normal,    VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 1),
        };
    }

    /// <summary>Vertex of a point sprite (ScalarPoints shader): four per
    /// point, all at its centre; the shader makes the corners. Radius is the
    /// point's own radius in the mesh's units, from a "radius" array; 0 means
    /// the item's radius (_PointRadius).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SpriteVertex
    {
        public Vector3 Position;
        public float Value;
        public float Radius;

        public static readonly VertexAttributeDescriptor[] Layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position,  VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 1),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 1),
        };
    }

    /// <summary>
    /// Where a chunk's triangles and vertices came from in the KeyData, so a
    /// pick maps back to stored cells and points (SPEC.md 17.2). Built only
    /// while picking; small: a few ints per cell or line, plus (surfaces split
    /// into chunks) one per vertex, or (points) a position per point.
    /// </summary>
    public sealed class PickMap
    {
        /// <summary>Sprites: the chunk's points are stored points FirstPoint and on.</summary>
        public int FirstPoint;
        /// <summary>Sprites: their centres, in the chunk's local units.</summary>
        public Vector3[] Centers;
        /// <summary>Sprites: each point's own radius (local units); 0, or no array: the item's.</summary>
        public float[] Radii;
        /// <summary>Surfaces and tubes: one run per cell (line) drawn in the chunk,
        /// in triangle order: its stored cell index and its first triangle and vertex.</summary>
        public int[] RunCell, RunFirstTri, RunFirstVertex;
        /// <summary>Surfaces: the stored point of each vertex; null when vertex i is point i.</summary>
        public int[] VertexPoint;
        /// <summary>Tubes: each run's stored points start at RunPoints[r] in LinePoints
        /// (TubeSides vertices a point).</summary>
        public int[] RunPoints, LinePoints;

        public bool IsSprites => Centers != null;

        /// <summary>The run a triangle belongs to (-1 if none).</summary>
        public int RunOfTriangle(int t)
        {
            if (RunFirstTri == null || RunFirstTri.Length == 0 || t < RunFirstTri[0]) return -1;
            int lo = 0, hi = RunFirstTri.Length - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (RunFirstTri[mid] <= t) lo = mid; else hi = mid - 1;
            }
            return lo;
        }

        /// <summary>Tubes: how many points the run's line has.</summary>
        public int RunPointCount(int r) => (r + 1 < RunPoints.Length ? RunPoints[r + 1] : LinePoints.Length) - RunPoints[r];
    }

    // Collects a chunk's PickMap while a builder writes it.
    sealed class PickBuilder
    {
        public readonly List<int> RunCell = new List<int>(), RunFirstTri = new List<int>(),
                                  RunFirstVertex = new List<int>(), RunPoints = new List<int>(),
                                  LinePoints = new List<int>(), VertexPoint = new List<int>();

        public void Run(int cell, int firstTri, int firstVertex)
        {
            RunCell.Add(cell);
            RunFirstTri.Add(firstTri);
            RunFirstVertex.Add(firstVertex);
            RunPoints.Add(LinePoints.Count);
        }

        public PickMap Take(bool vertexPoints, bool linePoints)
        {
            var map = new PickMap
            {
                RunCell = RunCell.ToArray(), RunFirstTri = RunFirstTri.ToArray(), RunFirstVertex = RunFirstVertex.ToArray(),
                VertexPoint = vertexPoints ? VertexPoint.ToArray() : null,
                RunPoints = linePoints ? RunPoints.ToArray() : null,
                LinePoints = linePoints ? LinePoints.ToArray() : null,
            };
            RunCell.Clear(); RunFirstTri.Clear(); RunFirstVertex.Clear(); RunPoints.Clear();
            LinePoints.Clear(); VertexPoint.Clear();
            return map;
        }
    }

    /// <summary>Part of a mesh small enough for one GPU vertex buffer (Quest:
    /// 128 MB). Holds either Vertices (triangles) or Sprites (points). Native
    /// memory: Dispose once uploaded.</summary>
    public class MeshChunk : IDisposable
    {
        public NativeArray<ScalarVertex> Vertices;
        public NativeArray<SpriteVertex> Sprites;
        public NativeArray<int> Indices;
        public Bounds LocalBounds;   // of what is drawn (sprites: grown by their radius)
        /// <summary>Built only for picking (Build's pickMaps); managed, kept after upload.</summary>
        public PickMap Pick;

        public int VertexCount => Sprites.IsCreated ? Sprites.Length : Vertices.Length;

        public void Dispose()
        {
            if (Vertices.IsCreated) Vertices.Dispose();
            if (Sprites.IsCreated) Sprites.Dispose();
            if (Indices.IsCreated) Indices.Dispose();
        }
    }

    /// <summary>Triangle geometry for one item, built off the main thread, in
    /// one or more chunks.</summary>
    public class BuiltMesh : IDisposable
    {
        public string Name;
        public readonly List<MeshChunk> Chunks = new List<MeshChunk>();
        public Bounds Bounds;      // in the data's frame (Unity axes)
        // Vertices are stored as (p - Origin) / Unit, about ±0.5, so they keep
        // float precision however large the data's coordinates, and PhysX
        // accepts them for colliders. The GameObject's transform undoes it.
        public Vector3 Origin;
        public float Unit = 1f;
        public string ColorBy;     // variable whose colormap/material to use, or null
        public float ColorLo, ColorHi;   // the range ScalarVertex.Value is normalised to
        /// <summary>Points drawn as sprites (ScalarPoints shader), of radius
        /// PointRadius in the stored vertices' units.</summary>
        public bool Sprites;
        public float PointRadius;

        public void Dispose()
        {
            foreach (var c in Chunks) c.Dispose();
        }
    }

    /// <summary>
    /// Turns KeyData into meshes in Unity's frame (SPEC.md 4: z negated,
    /// winding reversed). Points become sphere sprites (ScalarPoints shader) and
    /// line strips thin tubes: Unity's point and line topologies draw 1-pixel
    /// primitives, which are close to invisible in a headset. Reads the KeyData in place
    /// (DMKeyDataView) and writes native arrays, so nothing the size of the
    /// data lands on the C# heap. A mesh too big for one GPU buffer is split
    /// into chunks (vertices shared across a seam are repeated). Uses no Unity
    /// object APIs: runs on worker threads.
    /// </summary>
    public static class KeyDataGeometry
    {
        public const int TubeSides = 6;
        /// <summary>A point scalar array with this name (any case) gives each point
        /// its radius, in ParaView units (the same units as the positions).</summary>
        public const string RadiusArray = "radius";
        /// <summary>Indices per chunk: 120 MB, under Quest's 128 MB buffer limit.</summary>
        public const int MaxChunkIndices = 30_000_000;
        /// <summary>Limits for a mesh that gets a collider: PhysX's fast midphase
        /// handles up to 2^21 triangles, and cooking a bigger mesh can crash.</summary>
        public const int PickingMaxIndices = 6_000_000, PickingMaxVertices = 1_000_000, PickingMaxTriangles = 2_000_000;

        /// <param name="radius">tube radius, or the typical point radius (see
        /// PointRadius), in ParaView units</param>
        /// <param name="colorRange">range for normalising the colour-by array,
        /// or null to use the array's own range</param>
        /// <param name="maxChunkVertices">vertices per chunk; 4,000,000 is 112 MB,
        /// under Quest's 128 MB buffer limit</param>
        /// <param name="maxChunkIndices">indices per chunk (MaxChunkIndices at most);
        /// smaller for meshes that get colliders (PickingMaxIndices)</param>
        /// <param name="pickMaps">give each chunk a PickMap (picking)</param>
        public static BuiltMesh Build(string name, DMKeyDataView kd, float radius, Vector2? colorRange,
                                      int maxChunkVertices = 4_000_000, int maxChunkIndices = MaxChunkIndices,
                                      bool pickMaps = false)
        {
            // The colour-by values: a scalar array in place, or a vector array's
            // magnitudes (the only case that allocates, one float per point).
            ReadOnlySpan<float> values = ReadOnlySpan<float>.Empty;
            string colorBy = kd.ColorBy;
            if (!string.IsNullOrEmpty(colorBy))
            {
                values = kd.Scalar(colorBy);
                if (values.IsEmpty)
                {
                    var v = kd.Vector(colorBy);
                    if (!v.IsEmpty)
                    {
                        var mags = new float[v.Length / 3];
                        for (int i = 0; i < mags.Length; i++)
                            mags[i] = Mathf.Sqrt(v[3 * i] * v[3 * i] + v[3 * i + 1] * v[3 * i + 1] + v[3 * i + 2] * v[3 * i + 2]);
                        values = mags;
                    }
                }
            }
            bool colored = !values.IsEmpty;
            float lo = 0, hi = 1;
            if (colored)
            {
                if (colorRange.HasValue) { lo = colorRange.Value.x; hi = colorRange.Value.y; }
                else if (!kd.ColorRange(out lo, out hi))
                {
                    lo = float.MaxValue; hi = float.MinValue;
                    foreach (var x in values) { lo = Mathf.Min(lo, x); hi = Mathf.Max(hi, x); }
                }
            }

            var topology = kd.Topology;
            if (topology != DMTopology.Triangles && topology != DMTopology.Quads && topology != DMTopology.Points
                && topology != DMTopology.LineStrip && topology != DMTopology.Lines)
                return null;   // Voxels: volume rendering is deferred

            // The item's frame, from its points (grown by the radius of the
            // spheres or tubes drawn around them).
            var pos = kd.Positions;
            var b = PointBounds(pos, kd.PointCount);
            bool surface = topology == DMTopology.Triangles || topology == DMTopology.Quads;
            // Points with a "radius" array: each point's own radius, in ParaView units.
            ReadOnlySpan<float> radii = ReadOnlySpan<float>.Empty;
            if (topology == DMTopology.Points)
                foreach (var n in kd.Meta.scalarArrayNames)   // "radius", "Radius", ...: any case
                    if (string.Equals(n, RadiusArray, StringComparison.OrdinalIgnoreCase)) { radii = kd.Scalar(n); break; }
            if (radii.Length < kd.PointCount) radii = ReadOnlySpan<float>.Empty;
            float maxRadius = 0f;
            foreach (var x in radii) if (x > maxRadius) maxRadius = x;   // NaN and negatives are skipped
            if (topology == DMTopology.Points) radius = PointRadius(b, kd.PointCount, radius);
            if (!surface) b.Expand(2 * (radii.IsEmpty ? radius : maxRadius));
            float extent = Mathf.Max(b.size.x, b.size.y, b.size.z);
            var m = new BuiltMesh
            {
                Name = name,
                ColorBy = colored ? colorBy : null,
                ColorLo = lo,
                ColorHi = hi,
                Bounds = b,
                Origin = b.center,
                Unit = extent > 1e-20f ? extent : 1f,
            };
            var src = new Source
            {
                Pos = pos,
                Values = values,
                Radii = radii,
                Lo = lo,
                Span = hi - lo,
                Origin = m.Origin,
                Inv = 1f / m.Unit,
            };
            int maxV = Math.Max(24, maxChunkVertices);
            int maxI = Math.Max(24, Math.Min(MaxChunkIndices, maxChunkIndices));
            try
            {
                var pb = pickMaps ? new PickBuilder() : null;
                if (surface) Surface(kd, ref src, m, maxV, maxI, pb);
                else if (topology == DMTopology.Points) Sprites(kd, ref src, m, radius, maxV, maxI, pickMaps);
                else Tubes(kd, ref src, m, radius, maxV, maxI, pb);
            }
            catch
            {
                m.Dispose();
                throw;
            }
            return m;
        }

        // What a builder reads, and how it writes a vertex.
        ref struct Source
        {
            public ReadOnlySpan<float> Pos, Values, Normals, Radii;
            public NativeArray<Vector3> Acc;     // accumulated normals when the data has none
            public float Lo, Span;
            public Vector3 Origin;
            public float Inv;

            public Vector3 Point(int i) => new Vector3(Pos[3 * i], Pos[3 * i + 1], -Pos[3 * i + 2]);   // DMConvert: negate z
            public float Color(int i) => Values.IsEmpty ? 0f : Span > 1e-20f ? (Values[i] - Lo) / Span : 0f;
            public Vector3 Local(Vector3 p) => (p - Origin) * Inv;

            public ScalarVertex SurfaceVertex(int i)
            {
                Vector3 n;
                if (!Normals.IsEmpty) n = new Vector3(Normals[3 * i], Normals[3 * i + 1], -Normals[3 * i + 2]);
                else n = Acc[i].sqrMagnitude > 1e-30f ? Acc[i].normalized : Vector3.up;
                return new ScalarVertex { Position = Local(Point(i)), Normal = n, Value = Color(i) };
            }
        }

        static NativeArray<T> Native<T>(int n, bool clear = false) where T : struct =>
            new NativeArray<T>(n, Allocator.Persistent, clear ? NativeArrayOptions.ClearMemory : NativeArrayOptions.UninitializedMemory);

        // Copies the first nv vertices and ni indices of the working arrays into
        // a chunk of exactly that size.
        static bool Flush(BuiltMesh m, NativeArray<ScalarVertex> cv, int nv, NativeArray<int> ci, int ni)
        {
            if (ni == 0) return false;
            var chunk = new MeshChunk { Vertices = Native<ScalarVertex>(nv), Indices = Native<int>(ni) };
            NativeArray<ScalarVertex>.Copy(cv, chunk.Vertices, nv);
            NativeArray<int>.Copy(ci, chunk.Indices, ni);
            Vector3 min = cv[0].Position, max = min;
            for (int i = 1; i < nv; i++) { min = Vector3.Min(min, cv[i].Position); max = Vector3.Max(max, cv[i].Position); }
            chunk.LocalBounds.SetMinMax(min, max);
            m.Chunks.Add(chunk);
            return true;
        }

        static void Surface(DMKeyDataView kd, ref Source src, BuiltMesh m, int maxV, int maxI, PickBuilder pb)
        {
            int n = kd.PointCount;
            var cells = kd.Cells;
            src.Normals = kd.Vector("Normals");

            // Triangles, winding reversed (DMConvert.Triangles); polygons as fans.
            long triCount = 0;
            for (int i = 0; i < cells.Length; i += cells[i] + 1)
                if (cells[i] >= 3) triCount += cells[i] - 2;

            if (src.Normals.IsEmpty)
            {
                src.Acc = Native<Vector3>(n, clear: true);
                for (int i = 0; i < cells.Length; i += cells[i] + 1)
                    for (int j = 1; j < cells[i] - 1; j++)
                    {
                        int a = cells[i + 1], bb = cells[i + 2 + j], c = cells[i + 1 + j];
                        Vector3 pa = src.Point(a);
                        var f = Vector3.Cross(src.Point(bb) - pa, src.Point(c) - pa);
                        src.Acc[a] += f; src.Acc[bb] += f; src.Acc[c] += f;
                    }
            }
            try
            {
                if (n <= maxV && 3 * triCount <= maxI)
                {
                    // One chunk: every point, in order.
                    var chunk = new MeshChunk { Vertices = Native<ScalarVertex>(n), Indices = Native<int>((int)(3 * triCount)) };
                    m.Chunks.Add(chunk);
                    for (int i = 0; i < n; i++) chunk.Vertices[i] = src.SurfaceVertex(i);
                    int t = 0, cell = 0;
                    for (int i = 0; i < cells.Length; i += cells[i] + 1, cell++)
                        for (int j = 1; j < cells[i] - 1; j++)
                        {
                            if (pb != null && j == 1) pb.Run(cell, t / 3, 0);
                            chunk.Indices[t++] = cells[i + 1];
                            chunk.Indices[t++] = cells[i + 2 + j];
                            chunk.Indices[t++] = cells[i + 1 + j];
                        }
                    chunk.LocalBounds = PointBoundsLocal(chunk.Vertices);
                    if (pb != null) chunk.Pick = pb.Take(false, false);
                    return;
                }

                // Chunks of consecutive triangles. A point gets a chunk-local index
                // the first time a chunk uses it (stamp = that chunk's id).
                var stamp = Native<int>(n, clear: true);
                var local = Native<int>(n);
                var cv = Native<ScalarVertex>(Math.Min(maxV, n));
                var ci = Native<int>((int)Math.Min(maxI, 3 * triCount));
                try
                {
                    int chunkId = 1, nv = 0, ni = 0, cell = 0;
                    for (int i = 0; i < cells.Length; i += cells[i] + 1, cell++)
                        for (int j = 1; j < cells[i] - 1; j++)
                        {
                            if (nv + 3 > cv.Length || ni + 3 > ci.Length)
                            {
                                if (Flush(m, cv, nv, ci, ni) && pb != null) m.Chunks[m.Chunks.Count - 1].Pick = pb.Take(true, false);
                                chunkId++;
                                nv = ni = 0;
                            }
                            // A run per cell in each chunk (a polygon's fan can span two).
                            if (pb != null && (pb.RunCell.Count == 0 || pb.RunCell[pb.RunCell.Count - 1] != cell))
                                pb.Run(cell, ni / 3, 0);
                            for (int k = 0; k < 3; k++)
                            {
                                int v = k == 0 ? cells[i + 1] : k == 1 ? cells[i + 2 + j] : cells[i + 1 + j];
                                if (stamp[v] != chunkId)
                                {
                                    stamp[v] = chunkId;
                                    local[v] = nv;
                                    cv[nv++] = src.SurfaceVertex(v);
                                    pb?.VertexPoint.Add(v);
                                }
                                ci[ni++] = local[v];
                            }
                        }
                    if (Flush(m, cv, nv, ci, ni) && pb != null) m.Chunks[m.Chunks.Count - 1].Pick = pb.Take(true, false);
                }
                finally
                {
                    stamp.Dispose(); local.Dispose(); cv.Dispose(); ci.Dispose();
                }
            }
            finally
            {
                if (src.Acc.IsCreated) src.Acc.Dispose();
            }
        }

        /// <summary>
        /// Radius of an item's points: half their typical spacing, taken as if
        /// the points filled their bounding box evenly, and kept within 1/4 to
        /// 4 times <paramref name="typical"/> (MeshReceiver.PointSize). So dense
        /// clouds get small points and sparse ones bigger, with no hint needed.
        /// </summary>
        public static float PointRadius(Bounds b, int count, float typical)
        {
            float diag = b.size.magnitude;
            if (count < 2 || diag <= 0f || typical <= 0f) return typical;
            // n points evenly through a cube of diagonal d are d / (sqrt 3 * cbrt n) apart.
            float spacing = diag / (1.7320508f * Mathf.Pow(count, 1f / 3f));
            return Mathf.Clamp(0.5f * spacing, 0.25f * typical, 4f * typical);
        }

        // Quad corners per sprite are 4p + 0..3; the shader takes the corner
        // from the vertex index.
        static readonly int[] QuadTris = { 0, 1, 2, 2, 1, 3 };

        static void Sprites(DMKeyDataView kd, ref Source src, BuiltMesh m, float r, int maxV, int maxI, bool pickMaps)
        {
            // Every point is drawn once (SPEC.md 6.2); cells, which older
            // recordings carry as [1, i], are ignored.
            int count = kd.PointCount;
            float lr = r * src.Inv;
            m.Sprites = true;
            m.PointRadius = lr;
            bool own = !src.Radii.IsEmpty;   // per-point radii from a "radius" array
            int perChunk = Math.Max(1, Math.Min(maxV / 4, maxI / 6));
            for (int first = 0; first < count; first += perChunk)
            {
                int n = Math.Min(perChunk, count - first);
                var chunk = new MeshChunk { Sprites = Native<SpriteVertex>(4 * n), Indices = Native<int>(6 * n) };
                m.Chunks.Add(chunk);
                if (pickMaps)
                    chunk.Pick = new PickMap { FirstPoint = first, Centers = new Vector3[n], Radii = own ? new float[n] : null };
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
                float chunkMax = own ? 0f : lr;
                for (int p = 0; p < n; p++)
                {
                    int id = first + p;
                    float pr = 0f;   // 0: the item's radius
                    if (own)
                    {
                        float x = src.Radii[id];
                        // A zero, negative or NaN radius draws nothing visible (not the default size).
                        pr = x > 0f ? x * src.Inv : 1e-12f;
                        if (pr > chunkMax) chunkMax = pr;
                    }
                    var v = new SpriteVertex { Position = src.Local(src.Point(id)), Value = src.Color(id), Radius = pr };
                    if (chunk.Pick != null)
                    {
                        chunk.Pick.Centers[p] = v.Position;
                        if (own) chunk.Pick.Radii[p] = pr;
                    }
                    min = Vector3.Min(min, v.Position); max = Vector3.Max(max, v.Position);
                    for (int k = 0; k < 4; k++) chunk.Sprites[4 * p + k] = v;
                    for (int k = 0; k < 6; k++) chunk.Indices[6 * p + k] = 4 * p + QuadTris[k];
                }
                chunk.LocalBounds.SetMinMax(min, max);
                chunk.LocalBounds.Expand(2 * chunkMax);
            }
        }

        static void Tubes(DMKeyDataView kd, ref Source src, BuiltMesh m, float r, int maxV, int maxI, PickBuilder pb)
        {
            var cells = kd.Cells;
            long vertTotal = 0, idxTotal = 0;
            int longest = 0;
            for (int i = 0; i < cells.Length; i += cells[i] + 1)
            {
                int k = cells[i];
                if (k < 2) continue;
                vertTotal += k * TubeSides;
                idxTotal += (k - 1) * TubeSides * 6;
                longest = Math.Max(longest, k);
            }
            if (longest == 0) return;
            // A chunk holds whole lines; one line longer than a chunk gets a chunk
            // of its own, as big as it needs.
            int capV = (int)Math.Min(vertTotal, Math.Max(maxV, longest * TubeSides));
            int capI = (int)Math.Min(idxTotal, Math.Max(maxI, (longest - 1) * TubeSides * 6));
            var cv = Native<ScalarVertex>(capV);
            var ci = Native<int>(capI);
            var pts = new Vector3[longest];   // one polyline at a time
            float lr = r * src.Inv;
            try
            {
                int nv = 0, ni = 0, cell = -1;
                for (int i = 0; i < cells.Length; i += cells[i] + 1)
                {
                    int k = cells[i];
                    cell++;   // stored cell index, counting lines too short to draw
                    if (k < 2) continue;
                    if (nv + k * TubeSides > capV || ni + (k - 1) * TubeSides * 6 > capI)
                    {
                        if (Flush(m, cv, nv, ci, ni) && pb != null) m.Chunks[m.Chunks.Count - 1].Pick = pb.Take(false, true);
                        nv = ni = 0;
                    }
                    if (pb != null)
                    {
                        pb.Run(cell, ni / 3, nv);
                        for (int j = 0; j < k; j++) pb.LinePoints.Add(cells[i + 1 + j]);
                    }
                    // Rotation-minimising frame along the polyline (parallel transport).
                    for (int j = 0; j < k; j++) pts[j] = src.Local(src.Point(cells[i + 1 + j]));
                    Vector3 tangent = Tangent(pts, k, 0);
                    Vector3 normal = Vector3.Cross(tangent, Mathf.Abs(tangent.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                    int baseVertex = nv;
                    for (int j = 0; j < k; j++)
                    {
                        Vector3 tj = Tangent(pts, k, j);
                        if (j > 0)
                        {
                            normal -= Vector3.Dot(normal, tj) * tj;
                            normal = normal.sqrMagnitude > 1e-12f ? normal.normalized
                                   : Vector3.Cross(tj, Mathf.Abs(tj.y) < 0.9f ? Vector3.up : Vector3.right).normalized;
                        }
                        Vector3 binormal = Vector3.Cross(tj, normal);
                        float col = src.Color(cells[i + 1 + j]);
                        for (int s = 0; s < TubeSides; s++)
                        {
                            float a = 2 * Mathf.PI * s / TubeSides;
                            Vector3 dir = Mathf.Cos(a) * normal + Mathf.Sin(a) * binormal;
                            cv[nv++] = new ScalarVertex { Position = pts[j] + lr * dir, Normal = dir, Value = col };
                        }
                    }
                    for (int j = 0; j < k - 1; j++)
                        for (int s = 0; s < TubeSides; s++)
                        {
                            int a0 = baseVertex + j * TubeSides + s, a1 = baseVertex + j * TubeSides + (s + 1) % TubeSides;
                            int b0 = a0 + TubeSides, b1 = a1 + TubeSides;
                            ci[ni++] = a0; ci[ni++] = a1; ci[ni++] = b0;
                            ci[ni++] = a1; ci[ni++] = b1; ci[ni++] = b0;
                        }
                }
                if (Flush(m, cv, nv, ci, ni) && pb != null) m.Chunks[m.Chunks.Count - 1].Pick = pb.Take(false, true);
            }
            finally
            {
                cv.Dispose(); ci.Dispose();
            }
        }

        static Vector3 Tangent(Vector3[] p, int n, int j)
        {
            Vector3 d = j == 0 ? p[1] - p[0] : j == n - 1 ? p[j] - p[j - 1] : p[j + 1] - p[j - 1];
            return d.sqrMagnitude > 1e-24f ? d.normalized : Vector3.forward;
        }

        // Bounds of the points, in Unity's frame (z negated).
        static Bounds PointBounds(ReadOnlySpan<float> pos, int n)
        {
            var b = new Bounds();
            if (n == 0 || pos.Length < 3) return b;
            Vector3 min = new Vector3(pos[0], pos[1], -pos[2]), max = min;
            for (int i = 1; i < n; i++)
            {
                var p = new Vector3(pos[3 * i], pos[3 * i + 1], -pos[3 * i + 2]);
                min = Vector3.Min(min, p); max = Vector3.Max(max, p);
            }
            b.SetMinMax(min, max);
            return b;
        }

        static Bounds PointBoundsLocal(NativeArray<ScalarVertex> v)
        {
            var b = new Bounds();
            if (v.Length == 0) return b;
            Vector3 min = v[0].Position, max = min;
            for (int i = 1; i < v.Length; i++) { min = Vector3.Min(min, v[i].Position); max = Vector3.Max(max, v[i].Position); }
            b.SetMinMax(min, max);
            return b;
        }
    }
}
