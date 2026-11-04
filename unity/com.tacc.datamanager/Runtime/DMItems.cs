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

    /// <summary>Full item addresses (SPEC.md 14.4): "Org/Project/Type/Name",
    /// or "VisAsset/&lt;uuid&gt;" for VisAssets, which belong to no project.</summary>
    public static class DMAddress
    {
        /// <summary>The item types of SPEC.md 6, which mark where a project's name ends.</summary>
        public static readonly HashSet<string> Types = new HashSet<string>
            { "KeyData", "Colormap", "Bounds", "Visibility", "VisAsset", "State" };

        /// <summary>Splits an address at its first known type after the project.
        /// Unknown: project "", type the first part.</summary>
        public static void Split(string address, out string project, out string type, out string name)
        {
            var parts = (address ?? "").Split('/');
            int at = -1;
            for (int i = 0; i < parts.Length - 1; i++)
                if (Types.Contains(parts[i])) { at = i; break; }
            if (at < 0) at = 0;
            project = string.Join("/", parts, 0, at);
            type = parts[at];
            name = at + 1 < parts.Length ? string.Join("/", parts, at + 1, parts.Length - at - 1) : "";
        }

        /// <summary>The project of an address, or "" for a VisAsset.</summary>
        public static string ProjectOf(string address)
        {
            Split(address, out string project, out _, out _);
            return project;
        }
    }

    /// <summary>One item of a batch: the raw meta/data plus a typed decoding
    /// for the item types this package knows.</summary>
    public class DMItem
    {
        public string Key;              // full address: "Org/Project/KeyData/Name", "VisAsset/<uuid>"
        public string Project;          // "Org/Project"; "" for a VisAsset
        public string Type;             // "KeyData", "Colormap", ...
        public string Name;             // the rest
        public Hash128 Hash;
        public string Meta;             // UTF-8 JSON
        public byte[] Data;             // null once decoded into KeyData (to save memory)

        public DMKeyData KeyData;       // Type == "KeyData"
        public DMColormap Colormap;     // Type == "Colormap"
        public Bounds? Bounds;          // Type == "Bounds"
        public bool? Visible;           // Type == "Visibility"
        public string Text;             // Type == "State": the state document (UTF-8 JSON)
        public Dictionary<string, byte[]> Files;   // Type == "VisAsset": relative path -> contents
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

    /// <summary>VisAsset file bundles (SPEC.md 6.4).</summary>
    public static class DMBundle
    {
        public static Dictionary<string, byte[]> Unpack(byte[] d)
        {
            var files = new Dictionary<string, byte[]>();
            int o = 0;
            uint n = BitConverter.ToUInt32(d, o); o += 4;
            for (uint i = 0; i < n; i++)
            {
                int len = (int)BitConverter.ToUInt32(d, o); o += 4;
                string path = Encoding.UTF8.GetString(d, o, len); o += len;
                long size = (long)BitConverter.ToUInt64(d, o); o += 8;
                var bytes = new byte[size];
                Buffer.BlockCopy(d, o, bytes, 0, (int)size);
                o += (int)size;
                files[path] = bytes;
            }
            return files;
        }

        public static byte[] Pack(IDictionary<string, byte[]> files)
        {
            var ms = new System.IO.MemoryStream();
            var w = new System.IO.BinaryWriter(ms);
            w.Write((uint)files.Count);
            foreach (var kv in files)
            {
                var p = Encoding.UTF8.GetBytes(kv.Key);
                w.Write((uint)p.Length); w.Write(p);
                w.Write((ulong)kv.Value.Length); w.Write(kv.Value);
            }
            return ms.ToArray();
        }

        /// <summary>Bundles a directory (e.g. a VisAsset folder).</summary>
        public static byte[] PackDirectory(string dir)
        {
            var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var f in System.IO.Directory.GetFiles(dir, "*", System.IO.SearchOption.AllDirectories))
                files[f.Substring(dir.Length).TrimStart('/', '\\').Replace('\\', '/')] = System.IO.File.ReadAllBytes(f);
            return Pack(files);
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
