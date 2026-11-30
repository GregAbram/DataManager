/* SimpleLineDataImpression.cs
 *
 * Copyright (c) 2021 University of Minnesota
 * Authors: Bridger Herman <herma582@umn.edu>, Seth Johnson <sethalanjohnson@gmail.com>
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

using System.Reflection;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVLab.ABREngine
{
    public class SimpleLineRenderInfo : IDataImpressionRenderInfo
    {        
        public string dataPath {get; set;}
        public int lineCount;
        // Per line: whether its ribbon has any area. PhysX rejects a collider
        // without (e.g. a two-point line's ribbon).
        public bool[] hasArea;
        // The ribbons, written by ComputeGeometry straight into mesh data and
        // handed to new meshes (and disposed) by SetupGameObject. No copy of
        // the geometry is kept once the meshes have it.
        public Mesh.MeshDataArray meshData;
        public bool meshDataPending;

        public Int32[] hiliteFlags;
    }

    // One ribbon vertex. Color holds the impression's variables at the point
    // (x: color, y: texture), which the ribbon shader maps through
    // _ScalarMin/_ScalarMax, so a colormap or range change needs no new mesh.
    [StructLayout(LayoutKind.Sequential)]
    struct RibbonVertex
    {
        public Vector3 position;
        public Vector3 normal;
        public Vector4 color;
        public Vector2 uv;

        public static readonly VertexAttributeDescriptor[] Layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
            new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
        };
    }

    /// <summary>
    /// A "Lines" data impression that uses hand-drawn line textures to depict line/flow data.
    /// </summary>
    /// <example>
    /// An example of creating a single line data impression and setting its colormap, color variable, and line texture could be:
    /// <code>
    /// SimpleLineDataImpression gi = new SimpleLineDataImpression();
    /// gi.keyData = lines;
    /// gi.colorVariable = yAxis;
    /// gi.colormap = ABREngine.Instance.VisAssets.GetDefault&lt;ColormapVisAsset&gt;() as ColormapVisAsset;
    /// gi.lineTexture = line;
    /// ABREngine.Instance.RegisterDataImpression(gi);
    /// </code>
    /// </example>
    [ABRPlateType("Ribbons")]
    public class SimpleLineDataImpression : DataImpression, IDataImpression, IHasDataset
    {
        [ABRInput("Key Data", "Key Data", UpdateLevel.Data)]
        public KeyData keyData;

        /// <summary>
        /// Colormap applied to the <see cref="colorVariable"/>. This example
        /// switches between a linear white-to-green colormap and a linear
        /// black-to-white colormap.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/colormap.gif"/>
        /// </summary>
        [ABRInput("Colormap", "Color", UpdateLevel.Style)]
        public IColormapVisAsset colormap;

        /// <summary>
        /// Override the color used for NaN values in this data impression. If
        /// not supplied, will use the <see cref="ABRConfig.defaultNanColor"/>.
        /// </summary>
        public IColormapVisAsset nanColor;


        /// <summary>
        /// Scalar variable used to vary the line texture across its length.
        /// </summary>
        [ABRInput("Texture Variable", "Texture", UpdateLevel.Style)]
        public ScalarDataVariable lineTextureVariable;

        /// <summary>
        /// Texture applied to the line. Light areas on the texture are
        /// discarded, dark areas are kept. Can also be a <see cref="LineTextureGradient"/>
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/lineTexture.gif"/>
        /// </summary>
        [ABRInput("Texture", "Texture", UpdateLevel.Style)]
        public ILineTextureVisAsset lineTexture;

        /// <summary>
        /// Override the line texture used for NaN values in this data impression. If
        /// not supplied, will use the <see cref="ABRConfig.defaultNanLine"/>.
        /// </summary>
        public ILineTextureVisAsset nanLineTexture;

        /// <summary>
        /// "Cutoff" point for discarding portions of the line. The cutoff is
        /// between 0% (fully light) and 100% (fully dark). In practice, this is
        /// performing a <a
        /// href="https://en.wikipedia.org/wiki/Thresholding_(image_processing)">threshold</a>
        /// filter.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/textureCutoff.gif"/>
        /// </summary>
        /// <remarks>
        /// NOTE: This input will have no effect if there's no <see
        /// cref="lineTexture"/> applied. It has the most effect on textures
        /// that are not fully black/white.
        /// </remarks>
        [ABRInput("Texture Cutoff", "Texture", UpdateLevel.Style)]
        public PercentPrimitive textureCutoff;


        /// <summary>
        /// Number of "averaging" samples taken across the line for a smoothing effect. This example ranges from 0 to 50.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/averageCount.gif"/>
        /// </summary>
        [ABRInput("Ribbon Smooth", "Ribbon", UpdateLevel.Data)]
        public IntegerPrimitive averageCount;

        /// <summary>
        /// Width of the line, in Unity world units.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/lineWidth.gif"/>
        /// </summary>
        [ABRInput("Ribbon Width", "Ribbon", UpdateLevel.Data)]
        public LengthPrimitive lineWidth;

        /// <summary>
        /// Rotate the ribbon along its central axis. This example goes from 0 degrees to 90 degrees.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/ribbonRotationAngle.gif"/>
        /// </summary>
        [ABRInput("Ribbon Rotation", "Ribbon", UpdateLevel.Data)]
        public AnglePrimitive ribbonRotationAngle;

        /// <summary>
        /// Manually adjust the brightness of the ribbon regardless of lighting in the scene.
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/ribbonBrightness.gif"/>
        /// </summary>
        [ABRInput("Ribbon Brightness", "Ribbon", UpdateLevel.Style)]
        public PercentPrimitive ribbonBrightness;

        /// <summary>
        /// Subtly adjust the lighting by varying the lighting normal of the ribbon
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/ribbonCurveAngle.gif"/>
        /// </summary>
        [ABRInput("Ribbon Curve", "Ribbon", UpdateLevel.Data)]
        public AnglePrimitive ribbonCurveAngle;

        /// <summary>
        /// Change the default curvature axis (if there are no existing tangents
        /// on the curve, this axis will be used)
        ///
        /// <img src="../resources/api/SimpleLineDataImpression/defaultCurveDirection.gif"/>
        /// </summary>
        /// <remarks>
        /// NOTE: This input mostly changes behaviour at the ends of ribbons,
        /// unless your ribbon is perfectly straight. (This setting exists
        /// because of perfectly straight ribbons which the existing ribbon has
        /// trouble with).
        /// </remarks>
        public Vector3 defaultCurveDirection = Vector3.up;

        public int[] hiliteBuffer;
        ComputeBuffer hiliteComputeBuffer = null;

        // The variables the ribbons' vertices were built with (17.7): a style
        // change to others rebuilds them.
        private ScalarDataVariable builtColorVariable, builtTextureVariable;

        protected override string[] MaterialNames { get; } = { "ABRRibbon" };
        protected override string LayerName { get; } = "ABRLine";

        /// <summary>
        ///     Construct a data impession with a given UUID. Note that this
        ///     will be called from ABRState and must assume that there's a
        ///     single string argument with UUID.
        /// </summary>
        public SimpleLineDataImpression(string uuid) : base(uuid) { }
        public SimpleLineDataImpression() : base() { }

        public override Dataset GetDataset()
        {
            return keyData?.GetDataset();
        }

        public override KeyData GetKeyData()
        {
            return keyData;
        }

        public override void ComputeGeometry()
        {
            // A rebuild before the last one reached SetupGameObject: drop it.
            if (RenderInfo is SimpleLineRenderInfo previous && previous.meshDataPending)
            {
                previous.meshData.Dispose();
                previous.meshDataPending = false;
            }

            SimpleLineRenderInfo renderInfo = null;

            if (keyData == null)
            {
                renderInfo = new SimpleLineRenderInfo
                {   
                    dataPath = "none",
                    lineCount = 0,
                    hasArea = new bool[0],
                    hiliteFlags = new Int32[0]
                };
                builtColorVariable = builtTextureVariable = null;
            }
            else
            {
                RawDataset dataset;
                if (!ABREngine.Instance.Data.TryGetRawDataset(keyData?.Path, out dataset))
                {
                    return;
                }

                DataImpressionGroup group = ABREngine.Instance.GetGroupFromImpression(this);

                // Load defaults from configuration / schema
                ABRConfig config = ABREngine.Instance.Config;

                // Width appears double what it should be, so decrease to
                // maintain the actual real world distance
                string plateType = this.GetType().GetCustomAttribute<ABRPlateType>().plateType;

                float ribbonWidth = lineWidth?.Value ??
                    config.GetInputValueDefault<LengthPrimitive>(plateType, "Ribbon Width").Value;
                ribbonWidth /= 2.0f;

                int averageCountN = averageCount?.Value ??
                    config.GetInputValueDefault<IntegerPrimitive>(plateType, "Ribbon Smooth").Value;

                float curveAngle = ribbonCurveAngle?.Value ??
                    config.GetInputValueDefault<AnglePrimitive>(plateType, "Ribbon Curve").Value;

                float ribbonRotation = ribbonRotationAngle?.Value ??
                    config.GetInputValueDefault<AnglePrimitive>(plateType, "Ribbon Rotation").Value;
                    

                int numLines = dataset.cellIndexCounts.Length;
                renderInfo = new SimpleLineRenderInfo
                {                    
                    dataPath = keyData?.Path,
                    lineCount = numLines,
                    hasArea = new bool[numLines],
                    hiliteFlags = new Int32[(numLines / 32) + 1]
                };

                int pointIndex = 0;

                float[] colorVariableArray = null;
                if (colorVariable != null && colorVariable.IsPartOf(keyData))
                {
                    colorVariableArray = colorVariable.GetArray(keyData);
                }
                float[] textureVariableArray = null;
                if (lineTextureVariable != null && lineTextureVariable.IsPartOf(keyData))
                {
                    textureVariableArray = lineTextureVariable.GetArray(keyData);
                }
                builtColorVariable = colorVariableArray != null ? colorVariable : null;
                builtTextureVariable = textureVariableArray != null ? lineTextureVariable : null;

                if (hiliteComputeBuffer != null)
                {
                    hiliteComputeBuffer.Release();
                    hiliteComputeBuffer = null;
                }
                hiliteComputeBuffer = new ComputeBuffer((numLines / 32) + 1, sizeof(Int32));

                renderInfo.meshData = Mesh.AllocateWritableMeshData(numLines);
                renderInfo.meshDataPending = true;

                for (int i = 0; i < numLines; i++)
                {
                    Queue<Vector3> smoothingNormals = new Queue<Vector3>(averageCountN);
                    Queue<Vector3> smoothingTangents = new Queue<Vector3>(averageCountN);

                    int numPoints = dataset.cellIndexCounts[i];
                    int numVerts = numPoints * 4; // 4 vertices per line segment (2 triangles)
                    int numIndices = Math.Max(0, (numPoints - 1) * 12); // 12 indices per line segment (4 triangles, front/back)
                    bool u16 = numVerts <= 65535;

                    var md = renderInfo.meshData[i];
                    md.SetVertexBufferParams(numVerts, RibbonVertex.Layout);
                    md.SetIndexBufferParams(numIndices, u16 ? IndexFormat.UInt16 : IndexFormat.UInt32);
                    NativeArray<RibbonVertex> verts = md.GetVertexData<RibbonVertex>();
                    // Indices are written as ints, then stored in the buffer's format.
                    var indices = new NativeArray<int>(numIndices, Allocator.Temp, NativeArrayOptions.ClearMemory);

                    int indexOffset = dataset.cellIndexOffsets[i];

                    int indexEnd = indexOffset + numPoints;

                    float arclength = 0;

                    Vector3 lastV = defaultCurveDirection;
                    for (int index = indexOffset, j = 0; index < indexEnd; index++, j++)
                    {
                        pointIndex = dataset.indexArray[index];
                        // Gather previous/next point indices, default to current index if outside bounds
                        var lastPointIndex = (j > 0) ? dataset.indexArray[index - 1] : pointIndex;
                        var nextPointIndex = (j < numPoints - 1) ? dataset.indexArray[index + 1] : pointIndex;

                        // Point is the current data point from the line dataset, previous and next point
                        Vector3 point = group.GroupToDataMatrix * dataset.vertexArray[pointIndex].ToHomogeneous();
                        Vector3 lastPoint = group.GroupToDataMatrix * dataset.vertexArray[lastPointIndex].ToHomogeneous();
                        Vector3 nextPoint = group.GroupToDataMatrix * dataset.vertexArray[nextPointIndex].ToHomogeneous();

                        // Vectors pointing `last --> current --> next`
                        Vector3 fromLast = point - lastPoint;
                        Vector3 toNext = nextPoint - point;

                        Vector3 tangent;
                        Vector3 normal;
                        Vector3 bitangent;
                        Vector4 scalar = Vector4.zero;

                        // Arclength is the length we've travelled so far in this ribbon
                        arclength = arclength + fromLast.magnitude;

                        // Calculate tangent at current point (tangent of curve)
                        tangent = (fromLast + toNext).normalized;

                        // Calculate axis of curvature
                        Vector3 V = Vector3.Cross(fromLast.normalized, toNext.normalized).normalized;

                        // SPECIAL CASE: switching curvature directions
                        if (Vector3.Dot(V, lastV) < 0) V = -V;

                        // SPECIAL CASE: no curvature (default to previously found V)
                        if (V.magnitude < float.Epsilon)
                        {
                            V = lastV;
                        }

                        lastV = V;

                        // Calculate initial normal of ribbon
                        Vector3 N = Vector3.Cross(V, tangent).normalized;
                        Vector3 normalSum = N;
                        Vector3 tangentDirSum = tangent.normalized;

                        // Smooth out the normals, if desired
                        if (smoothingNormals.Count > 0)
                        {
                            if (Vector3.Dot(smoothingNormals.Last(), N) < 0)
                                N = -N;
                            normalSum = N;

                            foreach (var n in smoothingNormals)
                            {
                                normalSum += n;
                            }
                            foreach (var t in smoothingTangents)
                            {
                                tangentDirSum += t.normalized;
                            }
                        }
                        Vector3 normalAvg = normalSum / (smoothingNormals.Count + 1);
                        Vector3 tangentAvg = tangentDirSum / (smoothingNormals.Count + 1);

                        normal = normalAvg;
                        tangent = tangentAvg;

                        // Only smooth over averageCountN normals
                        smoothingNormals.Enqueue(normal);
                        while (smoothingNormals.Count > averageCountN) smoothingNormals.Dequeue();
                        while (smoothingTangents.Count > averageCountN) smoothingTangents.Dequeue();

                        // Assign scalar variables
                        // Per-point arrays are indexed by point, not by position in the cell list
                        // INDEX 0: Color variable
                        if (colorVariableArray != null)
                        {
                            scalar[0] = colorVariableArray[pointIndex];
                        }
                        // INDEX 1: Texture variable
                        if (textureVariableArray != null)
                        {
                            scalar[1] = textureVariableArray[pointIndex];
                        }

                        // Calculate a 3D basis for the point.
                        // Normal, Tangent, and Bitangent should be mutually perpendicular.
                        normal = normal.normalized;
                        tangent = tangent.normalized;
                        bitangent = -Vector3.Cross(normal, tangent).normalized;

                        // Rotate the ribbon based on user parameter
                        normal = Quaternion.AngleAxis(ribbonRotation, tangent) * normal;
                        bitangent = Quaternion.AngleAxis(ribbonRotation, tangent) * bitangent;


                        int indexTopFront = j * 4 + 0;
                        int indexTopBack = j * 4 + 1;
                        int indexBottomFront = j * 4 + 2;
                        int indexBottomBack = j * 4 + 3;

                        int nextIndexTopFront = (j + 1) * 4 + 0;
                        int nextIndexTopBack = (j + 1) * 4 + 1;
                        int nextIndexBottomFront = (j + 1) * 4 + 2;
                        int nextIndexBottomBack = (j + 1) * 4 + 3;

                        float u = arclength / (ribbonWidth * 2);
                        verts[indexTopFront] = new RibbonVertex
                        {
                            position = point + bitangent * ribbonWidth,
                            normal = Quaternion.AngleAxis(curveAngle, tangent) * normal,
                            color = scalar,
                            uv = new Vector2(u, 0),
                        };
                        verts[indexTopBack] = new RibbonVertex
                        {
                            position = point + bitangent * ribbonWidth,
                            normal = Quaternion.AngleAxis(-curveAngle, tangent) * -normal,
                            color = scalar,
                            uv = new Vector2(u, 0),
                        };
                        verts[indexBottomFront] = new RibbonVertex
                        {
                            position = point - bitangent * ribbonWidth,
                            normal = Quaternion.AngleAxis(-curveAngle, tangent) * normal,
                            color = scalar,
                            uv = new Vector2(u, 1),
                        };
                        verts[indexBottomBack] = new RibbonVertex
                        {
                            position = point - bitangent * ribbonWidth,
                            normal = Quaternion.AngleAxis(curveAngle, tangent) * -normal,
                            color = scalar,
                            uv = new Vector2(u, 1),
                        };

                        // Skip the first point since there is not a valid curvature direction (need 3 points)
                        if (j < (numPoints - 1) && j > 0)
                        {
                            indices[j * 12 + 0] = indexTopFront;
                            indices[j * 12 + 1] = nextIndexTopFront;
                            indices[j * 12 + 2] = indexBottomFront;

                            indices[j * 12 + 3] = nextIndexTopFront;
                            indices[j * 12 + 4] = nextIndexBottomFront;
                            indices[j * 12 + 5] = indexBottomFront;

                            indices[j * 12 + 6] = indexBottomBack;
                            indices[j * 12 + 7] = nextIndexTopBack;
                            indices[j * 12 + 8] = indexTopBack;

                            indices[j * 12 + 9] = indexBottomBack;
                            indices[j * 12 + 10] = nextIndexBottomBack;
                            indices[j * 12 + 11] = nextIndexTopBack;
                        }

                    }

                    // Whether a collider can be cooked from it.
                    for (int t = 0; t + 2 < numIndices && !renderInfo.hasArea[i]; t += 3)
                    {
                        Vector3 pa = verts[indices[t]].position;
                        renderInfo.hasArea[i] = Vector3.Cross(verts[indices[t + 1]].position - pa,
                                                              verts[indices[t + 2]].position - pa).sqrMagnitude > 1e-20f;
                    }

                    if (u16)
                    {
                        var ix = md.GetIndexData<ushort>();
                        for (int k = 0; k < numIndices; k++) ix[k] = (ushort)indices[k];
                    }
                    else
                    {
                        md.GetIndexData<int>().CopyFrom(indices);
                    }
                    indices.Dispose();
                    md.subMeshCount = 1;
                    md.SetSubMesh(0, new SubMeshDescriptor(0, numIndices, MeshTopology.Triangles));
                }
            }

            RenderInfo = renderInfo;
        }

        public override void SetupGameObject(EncodedGameObject currentGameObject)
        {
            var lineResources = RenderInfo as SimpleLineRenderInfo;
            if (currentGameObject == null || lineResources == null)
            {
                return;
            }

            base.SetupGameObject(currentGameObject);

            GameObject renderers = currentGameObject.transform.Find("ABR Line Renderers")?.gameObject;
            if (renderers != null)
            {
                // Meshes aren't destroyed with their GameObjects.
                foreach (var filter in renderers.GetComponentsInChildren<MeshFilter>(true))
                    if (filter.sharedMesh != null) UnityEngine.Object.Destroy(filter.sharedMesh);
                renderers.name = "renderers being deleted";
                UnityEngine.Object.Destroy(renderers);
            }

            renderers = new GameObject("ABR Line Renderers");
            renderers.transform.SetParent(currentGameObject.transform, false);

            GameObject colliders = currentGameObject.transform.Find("ABR Line Colliders")?.gameObject;
            if (colliders != null)
            {
                colliders.name = "colliders being deleted";
                UnityEngine.Object.Destroy(colliders);
            }

            colliders = new GameObject("ABR Line Colliders");
            colliders.transform.SetParent(currentGameObject.transform, false);

            // Find ABR Layer
            int layerID = LayerMask.NameToLayer(LayerName);
            if (layerID < 0)
            {
                Debug.LogWarningFormat("Could not find layer {0} for SimpleLineDataImpression", LayerName);
            }

            for (int i = renderers.transform.childCount - 1; i >= 0; i--)
            {
                GameObject.Destroy(renderers.transform.GetChild(i).gameObject);
            }

            for (int i = colliders.transform.childCount - 1; i >= 0; i--)
            {
                GameObject.Destroy(colliders.transform.GetChild(i).gameObject);
            }

            // The ribbons ComputeGeometry built, into new meshes.
            int numLines = lineResources.lineCount;
            var meshes = new Mesh[numLines];
            for (int i = 0; i < numLines; i++)
                meshes[i] = new Mesh { name = "ABR Ribbon " + i };
            if (lineResources.meshDataPending)
            {
                Mesh.ApplyAndDisposeWritableMeshData(lineResources.meshData, meshes);
                lineResources.meshDataPending = false;
            }
            // Picking needs readable meshes for its colliders; otherwise Unity
            // keeps only the GPU copy.
            bool picking = ABREngine.Instance.Picking;

            for (int i = 0; i < numLines; i++)
            {
                GameObject renderObject = new GameObject();
                renderObject.name =  "ABR Line Render Object "  + i;
                renderObject.transform.SetParent(renderers.transform, false);
                renderObject.transform.localPosition = Vector3.zero;
                renderObject.transform.localScale = Vector3.one;
                renderObject.transform.localRotation = Quaternion.identity;

                MeshFilter meshFilter = renderObject.AddComponent<MeshFilter>();
                MeshRenderer meshRenderer = renderObject.AddComponent<MeshRenderer>();

                if (layerID >= 0)
                {
                    renderObject.layer = layerID;
                }

                Mesh mesh = meshes[i];
                mesh.RecalculateBounds();
                mesh.UploadMeshData(!picking);

                meshFilter.sharedMesh = mesh;
                meshRenderer.sharedMaterial = ImpressionMaterials[0];            
                
                // Colliders only while picking (ABREngine.Picking). PhysX rejects
                // a collider without area (e.g. a two-point line's ribbon).
                if (!picking || !lineResources.hasArea[i])
                    continue;

                GameObject colliderObject = new GameObject();
                colliderObject.name =  "ABR Line Collider Object "  + i;

                colliderObject.transform.SetParent(colliders.transform, false);
                colliderObject.transform.localPosition = Vector3.zero;
                colliderObject.transform.localScale = Vector3.one;
                colliderObject.transform.localRotation = Quaternion.identity;
                
                MeshCollider meshCollider = colliderObject.AddComponent<MeshCollider>();
                meshCollider.sharedMesh = mesh;
            
                InstanceId instanceId = colliderObject.AddComponent<InstanceId>();
                instanceId.id = i;
            }
        }

        // Updates line styling based on scalars, color, texture and ribbon brightness,
        // but none of the other ribbon attributes (width, rotation, curve, smooth)
        // since those involve actually rebuilding geometry
        public override void UpdateStyling(EncodedGameObject currentGameObject)
        {
            var lineResources = RenderInfo as SimpleLineRenderInfo;
            if (currentGameObject == null || lineResources == null)
            {
                return;
            }

            // Exit immediately if the game object or key data does not exist
            if (currentGameObject == null || keyData == null)
            {
                return;
            }

            // The vertices hold the variables they were built with; other
            // variables mean new vertices. A colormap or range change doesn't.
            ScalarDataVariable wantColor = colorVariable != null && colorVariable.IsPartOf(keyData) ? colorVariable : null;
            ScalarDataVariable wantTexture = lineTextureVariable != null && lineTextureVariable.IsPartOf(keyData) ? lineTextureVariable : null;
            if (wantColor != builtColorVariable || wantTexture != builtTextureVariable)
            {
                Int32[] flags = lineResources.hiliteFlags;
                ComputeGeometry();
                lineResources = RenderInfo as SimpleLineRenderInfo;
                if (lineResources == null)
                    return;
                if (flags != null && flags.Length == lineResources.hiliteFlags.Length)
                    lineResources.hiliteFlags = flags;   // same lines: keep their highlights
                SetupGameObject(currentGameObject);
            }

            GameObject renderers = currentGameObject.transform.Find("ABR Line Renderers")?.gameObject;
            if (renderers == null)
                return;

            int numLines = Math.Min(lineResources.lineCount, renderers.transform.childCount);

            // Scalar min/max for the shader
            Vector4 scalarMax = Vector4.zero;
            Vector4 scalarMin = Vector4.zero;
            if (wantColor != null)
            {
                // Get keydata-specific range, if there is one
                if (colorVariable.SpecificRanges.ContainsKey(keyData.Path))
                {
                    scalarMin[0] = colorVariable.SpecificRanges[keyData.Path].min;
                    scalarMax[0] = colorVariable.SpecificRanges[keyData.Path].max;
                }
                else
                {
                    scalarMin[0] = colorVariable.Range.min;
                    scalarMax[0] = colorVariable.Range.max;
                }
            }
            if (wantTexture != null)
            {
                // Get keydata-specific range, if there is one
                if (lineTextureVariable.SpecificRanges.ContainsKey(keyData.Path))
                {
                    scalarMin[1] = lineTextureVariable.SpecificRanges[keyData.Path].min;
                    scalarMax[1] = lineTextureVariable.SpecificRanges[keyData.Path].max;
                }
                else
                {
                    scalarMin[1] = lineTextureVariable.Range.min;
                    scalarMax[1] = lineTextureVariable.Range.max;
                }
            }

            // The same for every line: load defaults from configuration / schema once.
            ABRConfig config = ABREngine.Instance.Config;
            string plateType = this.GetType().GetCustomAttribute<ABRPlateType>().plateType;

            float ribbonBrightnessOut = ribbonBrightness?.Value ??
                config.GetInputValueDefault<PercentPrimitive>(plateType, "Ribbon Brightness").Value;

            float textureCutoffOut = textureCutoff?.Value ??
                config.GetInputValueDefault<PercentPrimitive>(plateType, "Texture Cutoff").Value;

            // Iterate through all line renderers and update their stylings
            for (int i = 0; i < numLines; i++)
            {
                // Get the current line renderer gameobject
                GameObject renderObject = renderers.transform.GetChild(i).gameObject;
                // Obtain its mesh renderer and filter components
                MeshFilter meshFilter = renderObject?.GetComponent<MeshFilter>();
                MeshRenderer meshRenderer = renderObject?.GetComponent<MeshRenderer>();
                // If either of them do not exist, exit as this impression has likely not been
                // fully initialized with KeyData yet
                if (meshFilter == null || meshRenderer == null)
                {
                    return;
                }

                // Show/hide line based on per-index visibility
                if (RenderHints.HasPerIndexVisibility() && i < RenderHints.PerIndexVisibility.Count)
                    meshRenderer.enabled = RenderHints.PerIndexVisibility[i];

                // Apply changes to the mesh's shader / material
                meshRenderer.GetPropertyBlock(MatPropBlock);
                MatPropBlock.SetColor("_Color", ABREngine.Instance.Config.defaultColor);
                MatPropBlock.SetFloat("_TextureCutoff", textureCutoffOut);
                MatPropBlock.SetFloat("_RibbonBrightness", ribbonBrightnessOut);

                MatPropBlock.SetColor("_HiliteColor" , ABREngine.Instance.Config.hiliteColor); 
                
                int offset = (i / 32);
                int bit = 1 << (i % 32);
                int hilite = (lineResources.hiliteFlags[offset] & bit) != 0 ? 1 : 0;
                MatPropBlock.SetInt("_Hilite" , hilite);

                if (lineTexture != null)
                {
                    MatPropBlock.SetTexture("_Texture", lineTexture.BlendMaps.Textures);
                    MatPropBlock.SetTexture("_BlendMaps", lineTexture.BlendMaps.BlendMaps);
                    MatPropBlock.SetInt("_NumTex", lineTexture.VisAssetCount);
                    MatPropBlock.SetFloatArray("_TextureAspect", lineTexture.BlendMaps.AspectRatios);
                    MatPropBlock.SetFloatArray("_TextureHeightWidthAspect", lineTexture.BlendMaps.HeightWidthAspectRatios);
                    MatPropBlock.SetInt("_UseLineTexture", 1);                           



                    Texture2D defaultNanLine = ABREngine.Instance.Config.defaultNanLine;
                    Texture2D nanLine = nanLineTexture?.BlendMaps.Textures ?? defaultNanLine;
                    if (nanLine != null)
                    {
                        MatPropBlock.SetTexture("_NaNTexture", nanLineTexture?.BlendMaps.Textures ?? defaultNanLine);
                        MatPropBlock.SetFloat("_NaNTextureAspect", nanLineTexture?.BlendMaps.AspectRatios[0] ?? nanLine.width / (float)nanLine.height);
                    }
                }
                else
                {
                    MatPropBlock.SetInt("_UseLineTexture", 0);
                }
                MatPropBlock.SetVector("_ScalarMin", scalarMin);
                MatPropBlock.SetVector("_ScalarMax", scalarMax);
                if (colormap?.GetColorGradient() != null)
                {
                    MatPropBlock.SetInt("_UseColorMap", 1);
                    MatPropBlock.SetTexture("_ColorMap", colormap?.GetColorGradient());
                    MatPropBlock.SetColor("_NaNColor", nanColor?.GetColorGradient().GetPixel(0, 0) ?? ABREngine.Instance.Config.defaultNanColor);
                }
                else
                {
                    MatPropBlock.SetInt("_UseColorMap", 0);
                }
                meshRenderer.SetPropertyBlock(MatPropBlock);
            }
        }
        public override void UpdateVisibility(EncodedGameObject currentGameObject)
        {
            currentGameObject.gameObject.SetActive(RenderHints.Visible);
            return;
        }
        public void toggleHilite(int which)
        {            
            var lineResources = RenderInfo as SimpleLineRenderInfo;
            if (lineResources == null)
            {
                return;
            }

            int arrayOffset = which / 32;
            int bitOffset = which % 32;

            lineResources.hiliteFlags[arrayOffset] = lineResources.hiliteFlags[arrayOffset] ^ (1 << bitOffset);

            RenderHints.StyleChanged = true;     
        }        
        
        public void setHilite(EncodedGameObject currentGameObject, int which)
        {
            var lineResources = RenderInfo as SimpleLineRenderInfo;
            if (lineResources == null)
            {
                return;
            }

            int arrayOffset = which / 32;
            int bitOffset = which % 32;

            lineResources.hiliteFlags[arrayOffset] = lineResources.hiliteFlags[arrayOffset] | (1 << bitOffset);

            RenderHints.StyleChanged = true;     
        }

        public void clearHilite(EncodedGameObject currentGameObject, int which)
        {
            var lineResources = RenderInfo as SimpleLineRenderInfo;
            if (lineResources == null)
            {
                return;
            }

            int arrayOffset = which / 32;
            int bitOffset = which % 32;
            if (arrayOffset < 0 || arrayOffset >= lineResources.hiliteFlags.Length) return;

            lineResources.hiliteFlags[arrayOffset] &= ~(1 << bitOffset);   // cleared, not toggled

            RenderHints.StyleChanged = true;     
        }

        /// <summary>Whether line `which` is highlighted.</summary>
        public bool isHilited(int which)
        {
            var flags = (RenderInfo as SimpleLineRenderInfo)?.hiliteFlags;
            int arrayOffset = which / 32;
            return flags != null && which >= 0 && arrayOffset < flags.Length && (flags[arrayOffset] & (1 << (which % 32))) != 0;
        }

        /// <summary>Turns every line's highlight off.</summary>
        public void clearAllHilites()
        {
            var flags = (RenderInfo as SimpleLineRenderInfo)?.hiliteFlags;
            if (flags == null) return;
            System.Array.Clear(flags, 0, flags.Length);
            RenderHints.StyleChanged = true;
        }

        void onDestroy()
        {
            if (hiliteComputeBuffer != null)
            {
                hiliteComputeBuffer.Release();
                hiliteComputeBuffer = null;
            }
        }
    }
}
