// Item types (SPEC.md section 6), decoded off the main thread.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace DataManager
{
    /// <summary>ABR DataTopology values used by KeyData (SPEC.md 6.1).</summary>
    public enum DMTopology { Triangles = 0, Quads = 2, Lines = 3, LineStrip = 4, Points = 5, Voxels = 100 }

    /// <summary>One item of a batch: the raw meta/data plus a typed decoding
    /// for the item types this package knows.</summary>
    public class DMItem
    {
        public string Key;              // "<Type>/<Name>"
        public string Type;             // part before the first '/'
        public string Name;             // the rest
        public Hash128 Hash;
        public string Meta;             // UTF-8 JSON
        public byte[] Data;             // null once decoded into KeyData (to save memory)

        public DMKeyData KeyData;       // Type == "KeyData"
        public DMColormap Colormap;     // Type == "Colormap"
        public Bounds? Bounds;          // Type == "Bounds"
        public bool? Visible;           // Type == "Visibility"
        public string DecodeError;      // set if decoding failed
    }

    // JSON shape of the KeyData header (SPEC.md 6.1), for JsonUtility.
    [Serializable] public class DMVec3Json { public float x, y, z; }
    [Serializable] public class DMBoundsJson { public DMVec3Json m_Center = new DMVec3Json(); public DMVec3Json m_Extent = new DMVec3Json(); }
    [Serializable] public class DMColorByJson { public string array; public string colormap; }

    [Serializable]
    public class DMKeyDataMeta
    {
        public int meshTopology;
        public int num_points;
        public int num_cells;
        public int num_cell_indices;
        public int[] dimensions = new int[0];
        public DMBoundsJson bounds = new DMBoundsJson();
        public string[] scalarArrayNames = new string[0];
        public float[] scalarMins = new float[0];
        public float[] scalarMaxes = new float[0];
        public string[] vectorArrayNames = new string[0];
        public DMColorByJson colorBy;
    }

    /// <summary>
    /// A decoded KeyData item, in ParaView's coordinate frame (SPEC.md 4):
    /// convert with <see cref="DMConvert"/> before use in Unity.
    /// </summary>
    public class DMKeyData
    {
        public DMKeyDataMeta Meta;
        public DMTopology Topology => (DMTopology)Meta.meshTopology;
        public int PointCount => Meta.num_points;
        public float[] Positions;                 // xyz per point; null for Voxels
        public int[] Cells;                       // VTK legacy: count, ids..., count, ids...
        public readonly Dictionary<string, float[]> Scalars = new Dictionary<string, float[]>();
        public readonly Dictionary<string, float[]> Vectors = new Dictionary<string, float[]>();   // xyz per point

        public string ColorBy => Meta.colorBy != null ? Meta.colorBy.array : null;
        public string ColormapKey => Meta.colorBy != null ? Meta.colorBy.colormap : null;

        public Bounds Bounds
        {
            get
            {
                var c = Meta.bounds.m_Center; var e = Meta.bounds.m_Extent;
                return new Bounds(new Vector3(c.x, c.y, c.z), 2f * new Vector3(e.x, e.y, e.z));
            }
        }

        /// <summary>Values of the color-by array (vector arrays as magnitude), or null.</summary>
        public float[] ColorValues()
        {
            string a = ColorBy;
            if (string.IsNullOrEmpty(a)) return null;
            if (Scalars.TryGetValue(a, out var s)) return s;
            if (Vectors.TryGetValue(a, out var v))
            {
                var m = new float[v.Length / 3];
                for (int i = 0; i < m.Length; i++)
                    m[i] = Mathf.Sqrt(v[3 * i] * v[3 * i] + v[3 * i + 1] * v[3 * i + 1] + v[3 * i + 2] * v[3 * i + 2]);
                return m;
            }
            return null;
        }

        public static DMKeyData Decode(string meta, byte[] data)
        {
            var kd = new DMKeyData { Meta = JsonUtility.FromJson<DMKeyDataMeta>(meta) };
            var m = kd.Meta;
            int n = m.num_points, off = 0;
            long need = 4L * ((m.meshTopology == (int)DMTopology.Voxels ? 0 : 3L * n) + m.num_cell_indices
                              + (long)m.scalarArrayNames.Length * n + 3L * m.vectorArrayNames.Length * n);
            if (need != data.LongLength)
                throw new FormatException($"KeyData size {data.LongLength} != {need} expected from its header");
            if (m.meshTopology != (int)DMTopology.Voxels)
            {
                kd.Positions = new float[3 * n];
                Buffer.BlockCopy(data, off, kd.Positions, 0, 12 * n);
                off += 12 * n;
            }
            kd.Cells = new int[m.num_cell_indices];
            Buffer.BlockCopy(data, off, kd.Cells, 0, 4 * m.num_cell_indices);
            off += 4 * m.num_cell_indices;
            foreach (var name in m.scalarArrayNames)
            {
                var a = new float[n];
                Buffer.BlockCopy(data, off, a, 0, 4 * n);
                off += 4 * n;
                kd.Scalars[name] = a;
            }
            foreach (var name in m.vectorArrayNames)
            {
                var a = new float[3 * n];
                Buffer.BlockCopy(data, off, a, 0, 12 * n);
                off += 12 * n;
                kd.Vectors[name] = a;
            }
            return kd;
        }
    }

    /// <summary>A Colormap item (SPEC.md 6.3).</summary>
    public class DMColormap
    {
        public string Variable;
        public float Min, Max;
        public Color[] Samples;

        public static DMColormap Decode(byte[] d)
        {
            int o = 0;
            int nameLen = BitConverter.ToInt32(d, o); o += 4;
            var cm = new DMColormap { Variable = Encoding.UTF8.GetString(d, o, nameLen) };
            o += nameLen;
            cm.Min = BitConverter.ToSingle(d, o); o += 4;
            cm.Max = BitConverter.ToSingle(d, o); o += 4;
            int n = BitConverter.ToInt32(d, o); o += 4;
            cm.Samples = new Color[n];
            for (int i = 0; i < n; i++, o += 12)
                cm.Samples[i] = new Color(BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4),
                                          BitConverter.ToSingle(d, o + 8), 1f);
            return cm;
        }
    }

    /// <summary>ParaView frame → Unity frame (SPEC.md 4): negate z, reverse winding.</summary>
    public static class DMConvert
    {
        public static Vector3 Point(float[] xyz, int i) => new Vector3(xyz[3 * i], xyz[3 * i + 1], -xyz[3 * i + 2]);
        public static Vector3 Vector(float[] xyz, int i) => new Vector3(xyz[3 * i], xyz[3 * i + 1], -xyz[3 * i + 2]);
        public static Bounds Bounds(Bounds b) => new Bounds(new Vector3(b.center.x, b.center.y, -b.center.z), b.size);

        /// <summary>Triangle index list from KeyData triangle cells, winding reversed.</summary>
        public static int[] Triangles(int[] cells, int cellCount)
        {
            var tris = new List<int>(cellCount * 3);
            for (int i = 0; i < cells.Length;)
            {
                int k = cells[i];
                if (k == 3)
                {
                    tris.Add(cells[i + 1]); tris.Add(cells[i + 3]); tris.Add(cells[i + 2]);
                }
                else if (k > 3)   // fan, in case a sender did not triangulate
                {
                    for (int j = 1; j < k - 1; j++)
                    {
                        tris.Add(cells[i + 1]); tris.Add(cells[i + 2 + j]); tris.Add(cells[i + 1 + j]);
                    }
                }
                i += k + 1;
            }
            return tris.ToArray();
        }
    }
}
