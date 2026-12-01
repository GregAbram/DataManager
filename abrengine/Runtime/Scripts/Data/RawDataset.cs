/* RawDataset.cs
 *
 * Copyright (c) 2021 University of Minnesota
 * Authors: Bridger Herman <herma582@umn.edu>, Seth Johnson
 * <sethalanjohnson@gmail.com>
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.IO;
using System.Collections.Generic;
using UnityEngine;
using System.Linq;
using System.Text.RegularExpressions;
using DataManager;


namespace IVLab.ABREngine
{

    [System.Serializable]
    public class SerializableFloatArray
    {
        [SerializeField]
        public float[] array;
    }

    [System.Serializable]
    public class SerializableVectorArray
    {
        [SerializeField]
        public Vector3[] array;
    }

    /// <summary>
    ///     The raw variable arrays and geometry for a Data Object. RawDatasets
    ///     can be loaded from a pair of .json and .bin files (JsonHeader and
    ///     BinaryData, respectively). This RawDataset defines the specification
    ///     for each of these files. RawDataset is not to be confused with
    ///     `Dataset`, which represents a *collection* of RawDatasets which
    ///     share a coordinate space, key data, and variables.
    /// </summary>
    /// <example>
    /// A simple 4-vertex plane with no variables can be created like this:
    /// <code>
    /// RawDataset ds = new RawDataset();
    /// ds.meshTopology = MeshTopology.Triangles;
    /// ds.bounds = new Bounds(Vector3.zero, Vector3.one * 2.0f);
    ///
    /// ds.vectorArrays = new SerializableVectorArray[0];
    /// ds.vectorArrayNames = new string[0];
    /// ds.scalarArrays = new SerializableFloatArray[0];
    /// ds.scalarArrayNames = new string[0];
    /// ds.scalarMins = new float[0];
    /// ds.scalarMaxes = new float[0];
    ///
    /// // Construct the vertices
    /// Vector3[] vertices = {
    ///     new Vector3(-1, 0, -1), // 0
    ///     new Vector3( 1, 0, -1), // 1
    ///     new Vector3(-1, 0,  1), // 2
    ///     new Vector3( 1, 0,  1), // 3
    /// };
    ///
    /// ds.vertexArray = vertices;
    /// // Construct triangle indices/faces - LEFT HAND RULE, outward-facing normals
    /// int[] indices = {
    ///     // Bottom face
    ///     0, 1, 3,
    ///     0, 3, 2
    /// };
    ///
    /// ds.indexArray = indices;
    /// // How many verts per cell are there? (each triangle is a cell)
    /// int[] cellIndexCounts = { 3, 3 };
    /// ds.cellIndexCounts = cellIndexCounts;
    ///
    /// // Where does each cell begin?
    /// int[] cellIndexOffsets = { 0, 3 };
    /// ds.cellIndexOffsets = cellIndexOffsets;
    /// </code>
    /// </example>
    [System.Serializable]
    public class RawDataset
    {
        public string dataPath;
        
        [SerializeField]
        public Vector3[] vertexArray;

        [SerializeField]
        public SerializableVectorArray[] vectorArrays;

        [SerializeField]
        public string[] vectorArrayNames;

        [SerializeField]
        public SerializableFloatArray[] scalarArrays;

        // NOTE: Matrix arrays not yet supported in data format
        // Pending rewrite of data format.
        public Matrix4x4[][] matrixArrays;
        public string[] matrixArrayNames;

        [SerializeField]
        public string[] scalarArrayNames;

        [SerializeField]
        public float[] scalarMins;

        [SerializeField]
        public float[] scalarMaxes;

        [SerializeField]
        public int[] indexArray;

        [SerializeField]
        public int[] cellIndexOffsets;

        [SerializeField]
        public int[] cellIndexCounts;

        [SerializeField]
        public Bounds bounds;

        [SerializeField]
        public Vector3Int dimensions;

        /// <summary>
        /// Header that contains metadata for a particular RawDataset
        /// </summary>
        public class JsonHeader
        {
            public DataTopology meshTopology;
            public int num_points;
            public int num_cells;
            public int num_cell_indices;
            public string[] scalarArrayNames;
            public string[] vectorArrayNames;
            public Bounds bounds;
            public int[] dimensions;           
             public float[] origin;
            public float[] spacing;

            public float[] scalarMaxes;
            public float[] scalarMins;

        }

        public JsonHeader info;

        /// <summary>
        /// Actual geometric representation of the data to load from a file / socket
        /// </summary>
        public class BinaryData
        {
            public float[] vertices { get; set; }
            public int[] index_array { get; set; }
            public float[][] scalar_arrays { get; set; }
            public float[][] vector_arrays { get; set; }

            Vector3 translation;
            float scale;

            public void Decode(JsonHeader bdh, byte[] bytes)
            {
                int offset = 0;
                int nbytes;
                int num_points;

                // No vertices stored in binary for volumes
                if (bdh.meshTopology != DataTopology.Voxels)
                {
                    vertices = new float[3 * bdh.num_points];
                    nbytes = 3 * bdh.num_points * sizeof(float);
                    Buffer.BlockCopy(bytes, offset, vertices, 0, nbytes);
                    offset = offset + nbytes;
                    num_points = bdh.num_points;
                }
                else
                    num_points = bdh.dimensions[0] * bdh.dimensions[1] * bdh.dimensions[2];

                Vector3 center = ABREngine.Instance.Config.center;
                float scale = (float)ABREngine.Instance.Config.scale;

                for (int i = 0; i < 3 * bdh.num_points;)
                {
                    vertices[i] = (vertices[i] - center.x) * scale;
                    i++;
                    vertices[i] = (vertices[i] - center.y) * scale;
                    i++;
                    vertices[i] = (vertices[i] - center.z) * scale;
                    i++;
                }

                index_array = new int[bdh.num_cell_indices];
                nbytes = bdh.num_cell_indices * sizeof(int);
                Buffer.BlockCopy(bytes, offset, index_array, 0, nbytes);
                offset = offset + nbytes;

                scalar_arrays = new float[bdh.scalarArrayNames.Length][];
                nbytes = num_points * sizeof(float);
                for (int i = 0; i < bdh.scalarArrayNames.Length; i++)
                {
                    scalar_arrays[i] = new float[num_points];
                    Buffer.BlockCopy(bytes, offset, scalar_arrays[i], 0, nbytes);
                    offset = offset + nbytes;
                }

                vector_arrays = new float[bdh.vectorArrayNames.Length][];
                nbytes = 3 * num_points * sizeof(float);
                for (int j = 0; j < bdh.vectorArrayNames.Length; j++)
                {
                    vector_arrays[j] = new float[3 * num_points];
                    Buffer.BlockCopy(bytes, offset, vector_arrays[j], 0, nbytes);
                    for (int v = 0; v < num_points; v++)
                        vector_arrays[j][v * 3 + 2] = -vector_arrays[j][v * 3 + 2];
                    offset = offset + nbytes;
                }
            }

            public static byte[] Encode(JsonHeader bdh, in Vector3[] vertices, in int[] indices, in int[] cellIndexOffsets, in int[] cellIndexCounts, in SerializableFloatArray[] scalars, in SerializableVectorArray[] vectors)
            {
                // Convert everything to base types
                float[] verticesFloat = new float[vertices.Length * 3];
                for (int vert = 0; vert < vertices.Length; vert++)
                {
                    verticesFloat[vert * 3 + 0] = vertices[vert].x;
                    verticesFloat[vert * 3 + 1] = vertices[vert].y;
                    verticesFloat[vert * 3 + 2] = vertices[vert].z;
                }

                float[][] scalarArrays = new float[scalars.Length][];
                for (int scalarArray = 0; scalarArray < scalarArrays.Length; scalarArray++)
                {
                    scalarArrays[scalarArray] = scalars[scalarArray].array;
                }

                float[][] vectorArrays = new float[vectors.Length][];
                for (int vectorArray = 0; vectorArray < vectorArrays.Length; vectorArray++)
                {
                    int numVectorValues = vectors[vectorArray].array.Length;
                    vectorArrays[vectorArray] = new float[numVectorValues * 3];
                    for (int vector = 0; vector < numVectorValues; vector++)
                    {
                        vectorArrays[vectorArray][vector * 3 + 0] = vectors[vectorArray].array[vector].x;
                        vectorArrays[vectorArray][vector * 3 + 1] = vectors[vectorArray].array[vector].y;
                        vectorArrays[vectorArray][vector * 3 + 2] = vectors[vectorArray].array[vector].z;
                    }
                }

                // Calculate the ParaView-style indices from the current indices and cells

                // Unstructured indices have {# indices in cell1, idx1, idx2, idx3, #indices in cell2....}
                int[] unstructuredIndices = new int[bdh.num_cell_indices + bdh.num_cells];

                int ui = 0;
                for (int cellIndexInDataset = 0; cellIndexInDataset < bdh.num_cells; cellIndexInDataset++)
                {
                    // Set "count" for this cell
                    unstructuredIndices[ui++] = cellIndexCounts[cellIndexInDataset];

                    // Set index values for this cell
                    int indexOffset = cellIndexOffsets[cellIndexInDataset];
                    for (int indexInCell = 0; indexInCell < cellIndexCounts[cellIndexInDataset]; indexInCell++)
                    {
                        unstructuredIndices[ui++] = indices[indexOffset + indexInCell];
                    }
                }

                int offset = 0;

                int vertsByteLength = verticesFloat.Length * sizeof(float);
                int idxByteLength = bdh.num_cell_indices * sizeof(int);
                int scalarsByteLength = 0;
                int vectorsByteLength = 0;
                for (int i = 0; i < bdh.scalarArrayNames.Length; i++)
                    scalarsByteLength += scalarArrays[i].Length * sizeof(float);
                for (int i = 0; i < bdh.vectorArrayNames.Length; i++)
                    vectorsByteLength += vectorArrays[i].Length * sizeof(float); // vec3s are already converted to floats

                int outputNumBytes = vertsByteLength + idxByteLength + scalarsByteLength + vectorsByteLength;

                byte[] outBytes = new byte[outputNumBytes];

                // No vertices stored in binary for volumes
                if (bdh.meshTopology != DataTopology.Voxels)
                {
                    Buffer.BlockCopy(verticesFloat, 0, outBytes, offset, vertsByteLength);
                    offset = offset + vertsByteLength;
                }

                // Copy indices over
                Buffer.BlockCopy(unstructuredIndices, 0, outBytes, offset, idxByteLength);
                offset = offset + idxByteLength;

                // Copy variables over
                for (int i = 0; i < bdh.scalarArrayNames.Length; i++)
                {
                    int nbytes = scalarArrays[i].Length * sizeof(float);
                    Buffer.BlockCopy(scalarArrays[i], 0, outBytes, offset, nbytes);
                    offset = offset + nbytes;
                }
                for (int i = 0; i < bdh.vectorArrayNames.Length; i++)
                {
                    int nbytes = scalarArrays[i].Length * sizeof(float);
                    Buffer.BlockCopy(vectorArrays[i], 0, outBytes, offset, nbytes);
                    offset = offset + nbytes;
                }

                return outBytes;
            }

            public BinaryData(JsonHeader bdh, string file) {
                byte[] bytes = File.ReadAllBytes(file);
                Decode(bdh, bytes);
            }

            public BinaryData(JsonHeader bdh, byte[] bytes)
            {
                Decode(bdh, bytes);
            }
        }

        public static JsonHeader LoadHeaderString(string bytes)
        {
            try {
                JsonHeader hdr = JsonUtility.FromJson<RawDataset.JsonHeader>(bytes);
            } 
            catch (Exception e)
            {
                Debug.LogFormat("failed to load JSON: {0}", e.Message);
            }
            return JsonUtility.FromJson<RawDataset.JsonHeader>(bytes);
        }
           
        public RawDataset() { }


        public RawDataset(JsonHeader jh)
        {
            info = jh;
        }

        public RawDataset(JsonHeader jh, byte[] bytes)
        {
            info = jh;

            LoadByteData(bytes);
        } 

        /// <summary>
        /// Filled straight from KeyData read in place (DMKeyDataView, a
        /// DataManager item left in native memory), each array written once.
        /// The same result as the byte[] constructor on that item with its
        /// positions' z negated (DMDataSource.ToRawDataset): positions get z
        /// negated, then ABRConfig center and scale; vectors get z negated.
        /// With `keep`, only the arrays it names are read (SPEC.md 17.7): the
        /// others keep their names and ranges but hold no values until
        /// SetScalarArray or SetVectorArray fills them (DMDataSource reads them
        /// from the DataManager when an impression needs them).
        /// </summary>
        public RawDataset(JsonHeader jh, DMKeyDataView view, ICollection<string> keep = null)
        {
            info = jh;
            bool voxels = info.meshTopology == DataTopology.Voxels;
            int n = info.num_points;
            if (voxels)
            {
                dimensions = new Vector3Int(info.dimensions[0], info.dimensions[1], info.dimensions[2]);
            }
            else
            {
                Vector3 center = ABREngine.Instance.Config.center;
                float scale = (float)ABREngine.Instance.Config.scale;
                var pos = view.Positions;
                vertexArray = new Vector3[n];
                for (int i = 0; i < n; i++)
                    vertexArray[i] = new Vector3((pos[3 * i] - center.x) * scale,
                                                 (pos[3 * i + 1] - center.y) * scale,
                                                 (-pos[3 * i + 2] - center.z) * scale);
            }

            // Cells arrive as {count, ids..., count, ids...}; ABR keeps the ids
            // in indexArray with each cell's offset and count.
            var cells = view.Cells;
            int numCells = info.num_cells;
            long numIndices = 0;
            if (info.meshTopology == DataTopology.Points || voxels)
                numIndices = numCells;
            else
                for (int c = 0, i = 0; c < numCells; c++) { numIndices += cells[i]; i += cells[i] + 1; }
            cellIndexOffsets = new int[numCells];
            cellIndexCounts = new int[numCells];
            indexArray = new int[numIndices];
            int src = 0, dst = 0;
            for (int c = 0; c < numCells; c++)
            {
                cellIndexOffsets[c] = dst;
                cellIndexCounts[c] = cells[src++];
                for (int p = 0; p < cellIndexCounts[c]; p++) indexArray[dst++] = cells[src++];
            }

            bounds = info.bounds;
            scalarArrayNames = info.scalarArrayNames;
            vectorArrayNames = info.vectorArrayNames;
            scalarMins = info.scalarMins;
            scalarMaxes = info.scalarMaxes;

            scalarArrays = new SerializableFloatArray[scalarArrayNames.Length];
            for (int i = 0; i < scalarArrays.Length; i++)
                scalarArrays[i] = new SerializableFloatArray
                {
                    array = keep == null || keep.Contains(scalarArrayNames[i]) ? view.Scalar(scalarArrayNames[i]).ToArray() : null,
                };

            vectorArrays = new SerializableVectorArray[vectorArrayNames.Length];
            for (int i = 0; i < vectorArrays.Length; i++)
            {
                vectorArrays[i] = new SerializableVectorArray();
                if (keep != null && !keep.Contains(vectorArrayNames[i])) continue;
                vectorArrays[i].array = ZNegated(view.Vector(vectorArrayNames[i]));
            }
        }

        // A vector array (x, y, z per point) in ABR's frame: z negated.
        public static Vector3[] ZNegated(ReadOnlySpan<float> v)
        {
            var a = new Vector3[v.Length / 3];
            for (int j = 0; j < a.Length; j++) a[j] = new Vector3(v[3 * j], v[3 * j + 1], -v[3 * j + 2]);
            return a;
        }

        /// <summary>Whether an array's values are here (not just its name).</summary>
        public bool HasArrayValues(string name) =>
            (scalarDictionary.TryGetValue(name, out int s) && scalarArrays?[s]?.array != null) ||
            (vectorDictionary.TryGetValue(name, out int v) && vectorArrays?[v]?.array != null);

        /// <summary>Fills in a scalar array left out when this was built.</summary>
        public void SetScalarArray(string name, float[] values)
        {
            if (scalarDictionary.TryGetValue(name, out int i)) scalarArrays[i] = new SerializableFloatArray { array = values };
        }

        /// <summary>Fills in a vector array left out when this was built (in ABR's frame).</summary>
        public void SetVectorArray(string name, Vector3[] values)
        {
            if (vectorDictionary.TryGetValue(name, out int i)) vectorArrays[i] = new SerializableVectorArray { array = values };
        }

        /// <summary>Points the arrays have (num_points).</summary>
        public int PointCount => info.num_points;

        /// <summary>
        /// A dataset with no points and the same topology, array names and
        /// ranges as `like`: what an item looks like while it is absent from
        /// the stream (impressions using it draw nothing).
        /// </summary>
        public static RawDataset Empty(RawDataset like)
        {
            var src = like.info;
            var jh = new JsonHeader
            {
                meshTopology = src.meshTopology,
                num_points = 0,
                num_cells = 0,
                num_cell_indices = 0,
                scalarArrayNames = src.scalarArrayNames ?? new string[0],
                vectorArrayNames = src.vectorArrayNames ?? new string[0],
                scalarMins = src.scalarMins ?? new float[0],
                scalarMaxes = src.scalarMaxes ?? new float[0],
                bounds = src.bounds,
                dimensions = new int[] { 0, 0, 0 },
            };
            return new RawDataset(jh, new byte[0]);
        }

        private void LoadByteData(byte[] bytes)
        {
            LoadByteData(info, bytes);
        }

        private void LoadByteData(JsonHeader info, byte[] bytes)
        {
            BinaryData bd = new BinaryData(info, bytes);

            // Convert the vertices. Volumes don't have vertices, they have dimensions instead (number of voxels in x y z)
            if (info.meshTopology == DataTopology.Voxels)
            {
                dimensions = new Vector3Int(info.dimensions[0], info.dimensions[1], info.dimensions[2]);
            }
            else
            {
                vertexArray = new Vector3[info.num_points];
                for (int i = 0; i < info.num_points; i++)
                {
                    vertexArray[i][0] = bd.vertices[i * 3 + 0];
                    vertexArray[i][1] = bd.vertices[i * 3 + 1];
                    vertexArray[i][2] = bd.vertices[i * 3 + 2];
                }
            }
            // Debug.Log("Loaded verts: " + string.Join(", ", vertexArray));

            // Determine how many indices are in the dataset.
            // If points or voxels, each point/voxel is a cell.
            // If surface or line, extract the proper number of indices from the number of cells. Incoming format is:
            // {# indices in cell 0, idx0, idx1, idx2, #indices in cell 1, idx0, idx1, idx2, ...}, for example on a cube made up of triangles:
            // 3, 0, 1, 2,     3, 3, 2, 1,     3, 4, 6, 5,     3, 7, 5, 6,     3, 8, 10, 9, ....
            long numIndices = 0;
            if (info.meshTopology == DataTopology.Points || info.meshTopology == DataTopology.Voxels)
                numIndices = info.num_cells;
            else
            {
                long indx = 0;
                for (int i = 0; i < info.num_cells; i++)
                {
                    long k = bd.index_array[indx];
                    numIndices = numIndices + bd.index_array[indx];
                    indx = indx + k + 1;
                }
            }
    
            cellIndexOffsets = new int[info.num_cells];
            cellIndexCounts = new int[info.num_cells];
            indexArray = new int[numIndices];

            int src_indx = 0;
            int dst_indx = 0;
            for (long c = 0; c < info.num_cells; c++)
            {
                cellIndexOffsets[c] = dst_indx;
                cellIndexCounts[c] = bd.index_array[src_indx];
                src_indx = src_indx + 1;

                for (long p = 0; p < cellIndexCounts[c]; p++)
                {
                    indexArray[dst_indx] = bd.index_array[src_indx];
                    src_indx++;
                    dst_indx++;
                }
            }

            bounds = info.bounds;
            scalarArrayNames = info.scalarArrayNames;
            vectorArrayNames = info.vectorArrayNames;
            scalarMins = info.scalarMins;
            scalarMaxes = info.scalarMaxes;

            scalarArrays = new SerializableFloatArray[info.scalarArrayNames.Count()];
            
            for (int i = 0; i < scalarArrayNames.Count(); i++)
            {
                scalarArrays[i] = new SerializableFloatArray();
                scalarArrays[i].array = new float[info.num_points];
                for (int j = 0; j < info.num_points; j++)
                    scalarArrays[i].array[j] = bd.scalar_arrays[i][j];
            }

            vectorArrays = new SerializableVectorArray[info.vectorArrayNames.Count()];
            for (int i = 0; i < info.vectorArrayNames.Count(); i++)
            {
                vectorArrays[i] = new SerializableVectorArray();
                vectorArrays[i].array = new Vector3[info.num_points];
                for (int j = 0; j < info.num_points; j++)
                {
                    vectorArrays[i].array[j][0] = bd.vector_arrays[i][j * 3 + 0];
                    vectorArrays[i].array[j][1] = bd.vector_arrays[i][j * 3 + 1];
                    vectorArrays[i].array[j][2] = bd.vector_arrays[i][j * 3 + 2];
                }
            }
        }

        /// <summary>
        /// Convert this raw dataset into a .json and .bin pair representation.
        /// Does not save the file, only returns a tuple.
        /// </summary>
        /// <returns>
        /// Returns a tuple (json data header, binary data file contents)
        /// </returns>
        public Tuple<string, byte[]> ToFilePair()
        {
            JsonHeader jh = new JsonHeader();
            jh.meshTopology = this.info.meshTopology;
            jh.num_points = this.vertexArray.Length;
            jh.num_cells = this.cellIndexCounts.Length;
            jh.num_cell_indices = this.cellIndexCounts.Sum() + this.cellIndexCounts.Length; // num_cell_indices actually includes the "counts" as well
            jh.bounds = this.bounds;
            jh.scalarArrayNames = this.scalarArrayNames;
            jh.vectorArrayNames = this.vectorArrayNames;
            jh.scalarMins = this.scalarMins;
            jh.scalarMaxes = this.scalarMaxes;
            jh.dimensions = new int[] { this.dimensions.x, this.dimensions.y, this.dimensions.z };

            string json = JsonUtility.ToJson(jh);
            byte[] binData = BinaryData.Encode(jh, this.vertexArray, this.indexArray, this.cellIndexOffsets, this.cellIndexCounts, this.scalarArrays, this.vectorArrays);

            return Tuple.Create(json, binData);
        }

        private Dictionary<string, int> _vectorDictionary;
        private Dictionary<string, int> vectorDictionary
        {
            get
            {
                if (_vectorDictionary == null)
                {
                    _vectorDictionary = new Dictionary<string, int>();
                    for (int i = 0; i < vectorArrayNames.Length; i++)
                    {
                        _vectorDictionary[vectorArrayNames[i]] = i;
                    }
                }
                return _vectorDictionary;
            }
        }

        public Vector3[] GetVectorArray(string name)
        {
            int index;

            if (vectorDictionary.TryGetValue(name, out index))
                return vectorArrays?[index].array;
            else return null;
        }

        private Dictionary<string, int> _scalarDictionary;
        private Dictionary<string, int> scalarDictionary
        {
            get
            {
                if (_scalarDictionary == null || _scalarDictionary.Count != scalarArrayNames.Length)
                {
                    _scalarDictionary = new Dictionary<string, int>();
                    for (int i = 0; i < scalarArrayNames.Length; i++)
                    {
                        _scalarDictionary[scalarArrayNames[i]] = i;
                    }
                }
                return _scalarDictionary;

            }
        }

        public bool HasScalarArray(string name)
        {
            return scalarDictionary.ContainsKey(name);
        }

        public bool HasVectorArray(string name)
        {
            return vectorDictionary.ContainsKey(name);
        }

        public float[] GetScalarArray(string name)
        {
            int index;

            if (scalarDictionary.TryGetValue(name, out index))
                return scalarArrays[index].array;
            else
                return null;

        }
        public float GetScalarMin(string name)
        {
            int index;
            scalarDictionary.TryGetValue(name, out index);
            return scalarMins[index];
        }

        public float GetScalarMax(string name)
        {
            int index;
            scalarDictionary.TryGetValue(name, out index);
            return scalarMaxes[index];
        }

        public Matrix4x4[] GetMatrixArray(string name)
        {
            int index = Array.IndexOf(matrixArrayNames, name);
            if (index > 0)
                return matrixArrays[index];
            else
                return null;

        }

        // TODO: Not implemented in the data schema yet
        public Vector3 GetVectorMin(string name)
        {
            // int index;
            // scalarDictionary.TryGetValue(name, out index);
            // return scalarMins[index];
            return Vector3.zero;
        }

        // TODO: Not implemented in the data schema yet
        public Vector3 GetVectorMax(string name)
        {
            // int index;
            // scalarDictionary.TryGetValue(name, out index);
            // return scalarMaxes[index];
            return Vector3.zero;
        }


        /// <summary>
        /// Splits a string from the right, similar to Python's rsplit.
        /// </summary>
        /// <param name="input">The string to split.</param>
        /// <param name="separator">The separator string.</param>
        /// <param name="count">Maximum number of splits from the right. If 0 or less, returns the whole string as one element.</param>
        /// <returns>Array of split parts.</returns>
        public static string[] RSplit(string input, string separator, int count)
        {
            if (input == null)
                throw new ArgumentNullException(nameof(input));
            if (separator == null)
                throw new ArgumentNullException(nameof(separator));
            if (count <= 0)
                return new[] { input };

            // Split from the left without limit
            string[] parts = input.Split(new string[] { separator }, StringSplitOptions.None);

            if (count >= parts.Length)
                return parts; // No need to merge

            // Merge the left part back so that only 'count' splits happen from the right
            int mergeCount = parts.Length - count;
            string[] result = new string[count + 1];
            result[0] = string.Join(separator, parts, 0, mergeCount);
            Array.Copy(parts, mergeCount, result, 1, count);

            return result;
        }
    }

}
