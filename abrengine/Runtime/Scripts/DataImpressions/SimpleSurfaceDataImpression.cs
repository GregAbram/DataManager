/* SimpleSurfaceDataImpression.cs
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

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
using UnityEngine.Rendering;

namespace IVLab.ABREngine
{
    public class SimpleSurfaceRenderInfo : IDataImpressionRenderInfo
    {        
        public string dataPath {get; set;}
        // What the mesh is built from (SetupGameObject writes it straight from
        // the dataset; the arrays below are no longer filled).
        public RawDataset dataset;
        public Matrix4x4 groupToData;
        public Vector3[] vertices;
        public int[] indices;
        public Vector3[] normals;
        public Color[] scalars;
        public DataTopology topology;
    }


    /// <summary>
    /// A "Surfaces" data impression that uses hand-drawn textures and color to show surface data.
    /// </summary>
    /// <example>
    /// An example of creating a single surface data impression and setting its colormap, color variable, and texture could be:
    /// <code>
    /// SimpleSurfaceDataImpression gi = new SimpleSurfaceDataImpression();
    /// gi.keyData = surfs;
    /// gi.colorVariable = yAxis;
    /// gi.colormap = ABREngine.Instance.VisAssets.GetDefault&lt;ColormapVisAsset&gt;() as ColormapVisAsset;
    /// gi.lineTexture = tex;
    /// ABREngine.Instance.RegisterDataImpression(gi);
    /// </code>
    /// </example>
    [ABRPlateType("Surfaces")]
    public class SimpleSurfaceDataImpression : DataImpression, IDataImpression
    {
        [ABRInput("Key Data", "Key Data", UpdateLevel.Data)]
        public KeyData keyData;

        /// <summary>
        /// Colormap applied to the <see cref="colorVariable"/>. This example
        /// switches between a linear white-to-green colormap and a linear
        /// black-to-white colormap.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/colormap.gif"/>
        /// </summary>
        [ABRInput("Colormap", "Color", UpdateLevel.Style)]
        public IColormapVisAsset colormap;

        /// <summary>
        /// Override the color used for NaN values in this data impression. If
        /// not supplied, will use the <see cref="ABRConfig.defaultNanColor"/>.
        /// </summary>
        public IColormapVisAsset nanColor;


        /// <summary>
        /// Scalar variable used to vary the pattern across the surface.
        /// </summary>
        [ABRInput("Pattern Variable", "Pattern", UpdateLevel.Style)]
        public ScalarDataVariable patternVariable;

        /// <summary>
        /// The pattern/texture applied to the surface - can also be a <see cref="SurfaceTextureGradient"/>.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/pattern.gif"/>
        /// </summary>
        [ABRInput("Pattern", "Pattern", UpdateLevel.Style)]
        public ISurfaceTextureVisAsset pattern;

        /// <summary>
        /// Override the pattern/texture used for NaN values in this data impression. If
        /// not supplied, will use the <see cref="ABRConfig.defaultNanTexture"/>.
        /// </summary>
        public ISurfaceTextureVisAsset nanPattern;

        /// <summary>
        /// How large, in Unity meters, to make each "tile" of the
        /// texture/pattern on the surface. This example goes from 0.5m to 1m.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/patternSize.gif"/>
        /// </summary>
        [ABRInput("Pattern Size", "Pattern", UpdateLevel.Style)]
        public LengthPrimitive patternSize;

        /// <summary>
        /// Percentage to "blend" textures together at the seams to minimize the
        /// tiling effect. This example goes from 0% seam blend to 20% seam
        /// blend.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/patternSeamBlend.gif"/>
        /// </summary>
        [ABRInput("Pattern Seam Blend", "Pattern", UpdateLevel.Style)]
        public PercentPrimitive patternSeamBlend;

        /// <summary>
        /// Edit the saturation of the pattern(s) - 100% is full color, 0% is
        /// full grayscale.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/patternSaturation.gif"/>
        /// </summary>
        [ABRInput("Pattern Saturation", "Pattern", UpdateLevel.Style)]
        public PercentPrimitive patternSaturation;

        /// <summary>
        /// Edit the intensity which the pattern is overlaid on the surface. 0%
        /// is not present at all, 10% is very faint, and 100% is full overlay.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/patternIntensity.gif"/>
        /// </summary>
        [ABRInput("Pattern Intensity", "Pattern", UpdateLevel.Style)]
        public PercentPrimitive patternIntensity;

        // TODO: Integrate this with schema.
        // TODO: Opacity is not 100% correct, especially when working in tandem
        // with Volumes (volumes always render in front of transparent surfaces)
        /// <summary>
        /// Opacity of the surface - how see-through the surface is.
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/opacity.gif"/>
        /// </summary>
        public PercentPrimitive opacity;

        // TODO: There's not yet a good way to display a transparent surface
        // w/outline (not sure if we care about this, probs not)
        /// <summary>
        /// Show/hide outline on this data impression (show the outline AND the
        /// actual surface)
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/showOutline.gif"/>
        /// </summary>
        /// <remarks>
        /// NOTE: Outlines work best on convex objects. The wavelet in this
        /// example shows some artifacts due to its concavity.
        /// </remarks>
        public BooleanPrimitive showOutline;

        /// <summary>
        /// Width (in Unity world coords) of the outline
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/outlineWidth.gif"/>
        /// </summary>
        public LengthPrimitive outlineWidth;

        /// <summary>
        /// Color of the outline
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/outlineColor.gif"/>
        /// </summary>
        public Color outlineColor;

        /// <summary>
        /// ONLY show the outline (don't show the actual surface)
        ///
        /// <img src="../resources/api/SimpleSurfaceDataImpression/onlyOutline.gif"/>
        /// </summary>
        public BooleanPrimitive onlyOutline;

        protected override string[] MaterialNames { get; } = { "ABRSurface" }; //, "ABR_SurfaceTransparent", "ABR_SurfaceOutlineOnly", "ABR_SurfaceOutline" };
        protected override string LayerName { get; } = "ABR_Surface";



        // What the mesh's vertex colours were computed from (SetupGameObject),
        // so UpdateStyling right after it doesn't compute them again.
        private object colorsFor;
        private ScalarDataVariable colorsColorVariable, colorsPatternVariable;

        public bool hilite = false;
 
        /// <summary>
        ///     Construct a data impession with a given UUID. Note that this
        ///     will be called from ABRState and must assume that there's a
        ///     single string argument with UUID.
        /// </summary>
        public SimpleSurfaceDataImpression(string uuid) : base(uuid) { }
        public SimpleSurfaceDataImpression() : base() { }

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
            // The mesh is written in SetupGameObject, straight from the dataset by
            // a parallel job (SurfaceMesh): RenderInfo records what to build it from.
            var renderInfo = new SimpleSurfaceRenderInfo { topology = DataTopology.Points };
            if (keyData != null)
            {
                if (!ABREngine.Instance.Data.TryGetRawDataset(keyData?.Path, out RawDataset dataset))
                {
                    return;
                }
                renderInfo.dataPath = keyData.Path;
                renderInfo.topology = dataset.info.meshTopology;
                renderInfo.dataset = dataset;
                renderInfo.groupToData = ABREngine.Instance.GetGroupFromImpression(this).GroupToDataMatrix;
            }
            RenderInfo = renderInfo;
        }

        // Writes a new mesh for the surface (a mesh uploaded non-readable can't be
        // rewritten) and destroys the old one. Kept readable only while picking.
        private Mesh BuildMesh(SimpleSurfaceRenderInfo info, MeshFilter meshFilter)
        {
            var mesh = new Mesh { name = "ABR Surface", indexFormat = IndexFormat.UInt32 };
            var ds = info.dataset;
            if (ds?.vertexArray != null && ds.vertexArray.Length > 0)
            {
                Vector3[] normals = ds.GetVectorArray("Normals_") ?? ds.GetVectorArray("Normals");
                float[] colors = colorVariable != null && colorVariable.IsPartOf(keyData) ? colorVariable.GetArray(keyData) : null;
                float[] patterns = patternVariable != null && patternVariable.IsPartOf(keyData) ? patternVariable.GetArray(keyData) : null;
                SurfaceMesh.Fill(mesh, ds, info.groupToData, normals, colors, patterns, ABREngine.Instance.Picking);
            }
            var old = meshFilter.sharedMesh;
            meshFilter.sharedMesh = mesh;
            if (old != null) UnityEngine.Object.Destroy(old);
            colorsFor = info;
            colorsColorVariable = colorVariable;
            colorsPatternVariable = patternVariable;
            return mesh;
        }

        public override void SetupGameObject(EncodedGameObject currentGameObject)
        {
            if (currentGameObject == null)
            {
                return;
            }

            // Setup mesh renderer and mesh filter
            MeshFilter meshFilter = null;
            MeshRenderer meshRenderer = null;
            if (!currentGameObject.TryGetComponent<MeshFilter>(out meshFilter))
            {
                meshFilter = currentGameObject.gameObject.AddComponent<MeshFilter>();
            }

            if (!currentGameObject.TryGetComponent<MeshRenderer>(out meshRenderer))
            {
                meshRenderer = currentGameObject.gameObject.AddComponent<MeshRenderer>();
            }

#if false
            MeshCollider collider = null;
            if (!currentGameObject.TryGetComponent<MeshCollider>(out collider))
            {

                GameObject colliderObj = new GameObject("ColliderObject");
                colliderObj.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
                colliderObj.transform.localScale = Vector3.one;
                colliderObj.name = "ABR Surface Collider";
                colliderObj.transform.SetParent(currentGameObject.transform, false);
                collider =  colliderObj.AddComponent<MeshCollider>();
                InstanceId instanceId = colliderObj.AddComponent<InstanceId>();
                instanceId.id = -1;
            }
#else
            // Picking needs a collider; without picking, drop any left from before.
            MeshCollider collider = null;
            if (!ABREngine.Instance.Picking)
            {
                if (currentGameObject.TryGetComponent<MeshCollider>(out MeshCollider unused))
                    UnityEngine.Object.Destroy(unused);
            }
            else if (!currentGameObject.TryGetComponent<MeshCollider>(out collider))
            {
                collider = currentGameObject.gameObject.AddComponent<MeshCollider>();
                collider.name = "ABR Surface";
                if (!currentGameObject.TryGetComponent<InstanceId>(out InstanceId instanceId))
                    instanceId = currentGameObject.gameObject.AddComponent<InstanceId>();
                instanceId.id = -1;
            }
#endif

            // Ensure we have a layer to work with
            int layerID = LayerMask.NameToLayer(LayerName);
            if (layerID >= 0)
            {
                currentGameObject.gameObject.layer = layerID;
            }
            else
            {
                Debug.LogWarningFormat("Could not find layer {0} for SimpleSurfaceDataImpression", LayerName);
            }
            currentGameObject.name = "ABR Surface";

            // Populate surface mesh from calculated geometry
            var SSrenderData = RenderInfo as SimpleSurfaceRenderInfo;
            if (SSrenderData != null)
            {
                BuildMesh(SSrenderData, meshFilter);
            }

            // The collider takes the new mesh; an empty mesh (the data is absent
            // at this time) gets no collider.
            if (collider != null)
            {
                Mesh shown = meshFilter.sharedMesh;
                collider.sharedMesh = shown != null && shown.vertexCount > 0 ? shown : null;
                collider.enabled = collider.sharedMesh != null;
            }
            
            base.SetupGameObject(currentGameObject);
        }

        public override void UpdateStyling(EncodedGameObject currentGameObject)
        {
            // Return immediately if the game object, mesh filter, or mesh renderer do not exist
            // (this should only really happen if the gameobject/renderers for this impression have not yet been initialized,
            // which equivalently indicates that KeyData has yet to be applied to this impression and therefore there 
            // is no point in styling it anyway)
            MeshFilter meshFilter = currentGameObject?.GetComponent<MeshFilter>();
            MeshRenderer meshRenderer = currentGameObject?.GetComponent<MeshRenderer>();
            if (meshFilter == null || meshRenderer == null)
            {
                return;
            }

            // Vertex colours carry the colour and pattern variables. Right after
            // SetupGameObject they are current; otherwise (a variable changed)
            // the mesh is rebuilt, by the same parallel job.
            bool colorsCurrent = colorsFor != null && colorsFor == RenderInfo
                && colorsColorVariable == colorVariable && colorsPatternVariable == patternVariable;
            if (!colorsCurrent && RenderInfo is SimpleSurfaceRenderInfo info)
            {
                BuildMesh(info, meshFilter);
                if (currentGameObject.TryGetComponent<MeshCollider>(out MeshCollider collider))
                {
                    Mesh shown = meshFilter.sharedMesh;
                    collider.sharedMesh = shown != null && shown.vertexCount > 0 ? shown : null;
                    collider.enabled = collider.sharedMesh != null;
                }
            }

            Vector4 scalarMin = Vector4.zero;
            Vector4 scalarMax = Vector4.zero;

            // Ranges of the colour and pattern variables
            if (colorVariable != null && colorVariable.IsPartOf(keyData))
            {
                // Get keydata-specific range, if there is one
                if (colorVariable?.SpecificRanges.ContainsKey(keyData.Path) == true)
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

            if (patternVariable != null && patternVariable.IsPartOf(keyData))
            {
                // Get keydata-specific range, if there is one
                if (patternVariable?.SpecificRanges.ContainsKey(keyData.Path) == true)
                {
                    scalarMin[1] = patternVariable.SpecificRanges[keyData.Path].min;
                    scalarMax[1] = patternVariable.SpecificRanges[keyData.Path].max;
                }
                else
                {
                    scalarMin[1] = patternVariable.Range.min;
                    scalarMax[1] = patternVariable.Range.max;
                }
            }

            // Opacity currently just uses the alpha channel of the shader's
            // _Color input
            Color defaultColor = ABREngine.Instance.Config.defaultColor;

            bool useOpaqueShader = true;

            // If we want to show both the actual surface AND outline, use regular outline shader
            if (showOutline != null && showOutline.Value)
            {
                // Use the "outline-only" shader if that's selected
                if (onlyOutline != null && onlyOutline.Value)
                    meshRenderer.material = ImpressionMaterials[2];
                else 
                    meshRenderer.material = ImpressionMaterials[3];
                useOpaqueShader = false;
            }

            // Set material based on opacity - if 100% opaque, use the regular
            // opaque shader. If <100% opaque, use transparent shader.
            if (opacity != null && opacity.Value < 1.0f)
            {
                meshRenderer.material = ImpressionMaterials[1];
                defaultColor.a = opacity.Value;
                useOpaqueShader = false;
            }

            // Use a regular opaque surface shader if nothing else is selected
            if (useOpaqueShader)
            {
                meshRenderer.material = ImpressionMaterials[0];
            }

            // Apply changes to the mesh's shader / material
            meshRenderer.GetPropertyBlock(MatPropBlock);
            MatPropBlock.SetColor("_Color", defaultColor);
            MatPropBlock.SetFloat("_ColorDataMin", scalarMin[0]);
            MatPropBlock.SetFloat("_ColorDataMax", scalarMax[0]);
            MatPropBlock.SetFloat("_PatternDataMin", scalarMin[1]);
            MatPropBlock.SetFloat("_PatternDataMax", scalarMax[1]);
            MatPropBlock.SetColor("_HiliteColor" , ABREngine.Instance.Config.hiliteColor);                
            MatPropBlock.SetInt("_Hilite", hilite ? 1 : 0);

            // Load defaults from configuration / schema
            ABRConfig config = ABREngine.Instance.Config;

            // Width appears double what it should be, so decrease to
            // maintain the actual real world distance
            string plateType = this.GetType().GetCustomAttribute<ABRPlateType>().plateType;

            float patternSizeOut = patternSize?.Value ??
                config.GetInputValueDefault<LengthPrimitive>(plateType, "Pattern Size").Value;

            float patternIntensityOut = patternIntensity?.Value ??
                config.GetInputValueDefault<PercentPrimitive>(plateType, "Pattern Intensity").Value;

            float patternSeamBlendOut = patternSeamBlend?.Value ??
                config.GetInputValueDefault<PercentPrimitive>(plateType, "Pattern Seam Blend").Value;

            float patternSaturationOut = patternSaturation?.Value ??
                config.GetInputValueDefault<PercentPrimitive>(plateType, "Pattern Saturation").Value;

            MatPropBlock.SetFloat("_PatternScale", patternSizeOut);
            MatPropBlock.SetFloat("_PatternIntensity", patternIntensityOut);
            MatPropBlock.SetFloat("_PatternDirectionBlend", 1.0f);
            MatPropBlock.SetFloat("_PatternBlendWidth", patternSeamBlendOut/2);
            MatPropBlock.SetFloat("_PatternSaturation", patternSaturationOut);

            MatPropBlock.SetColor("_OutlineColor", outlineColor);
            MatPropBlock.SetFloat("_OutlineWidth", outlineWidth?.Value ?? 0.0f);

            MatPropBlock.SetColor("_NaNColor", nanColor?.GetColorGradient().GetPixel(0, 0) ?? ABREngine.Instance.Config.defaultNanColor);

            if (patternVariable != null)
            {
                MatPropBlock.SetInt("_UsePatternVariable", 1);
            }
            else
            {
                MatPropBlock.SetInt("_UsePatternVariable", 0);

            }
            if (colormap?.GetColorGradient() != null)
            {
                MatPropBlock.SetInt("_UseColorMap", 1);
                MatPropBlock.SetTexture("_ColorMap", colormap?.GetColorGradient());
            }
            else
            {
                MatPropBlock.SetInt("_UseColorMap", 0);
            }
            try
            {
                if (pattern != null)
                {
                    MatPropBlock.SetInt("_UsePattern", 1);
                    MatPropBlock.SetTexture("_Pattern", pattern.BlendMaps.Textures);
                    MatPropBlock.SetTexture("_BlendMaps", pattern.BlendMaps.BlendMaps);
                    MatPropBlock.SetInt("_NumTex", pattern.VisAssetCount);

                    Texture2D nanFinal = nanPattern?.BlendMaps.Textures ?? ABREngine.Instance.Config.defaultNanTexture;
                    if (nanFinal != null)
                    {
                        MatPropBlock.SetTexture("_NaNPattern", nanFinal);
                        MatPropBlock.SetInt("_HasNaNPattern", 1);
                    }
                    else
                    {
                        MatPropBlock.SetInt("_HasNaNPattern", 0);
                    }
                    // MatPropBlock.SetTexture("_PatternNormal", pattern?.NormalMap);
                }
                else
                {
                    MatPropBlock.SetInt("_UsePattern", 0);
                    MatPropBlock.SetTexture("_Pattern", new Texture2D(10, 10));
                    // MatPropBlock.SetTexture("_PatternNormal", new Texture2D(10, 10));
                }
            }
            catch (Exception e)
            {
                Debug.LogError(e);
            }

            meshRenderer.SetPropertyBlock(MatPropBlock);
        }

        public override void UpdateVisibility(EncodedGameObject currentGameObject)
        {
            MeshRenderer mr = currentGameObject?.GetComponent<MeshRenderer>();
            if (mr != null)
            {
                mr.enabled = RenderHints.Visible;
            }
        }

        public void toggleHilite()
        {
            hilite = !hilite;
            RenderHints.StyleChanged = true;

        }        
        
        public void setHilite()
        {
            hilite = true;
            RenderHints.StyleChanged = true;

        }

        public void clearHilite()
        {
           hilite = false;
           RenderHints.StyleChanged = true;
        }
    }

    /// <summary>
    /// Writes a surface mesh straight from a RawDataset: vertices (position
    /// through the group's matrix, normal, colour and pattern values in the
    /// colour) by a parallel job into the mesh's own buffer, indices copied in.
    /// The job reads the dataset's arrays in place (pinned), so nothing the size
    /// of the data is allocated.
    /// </summary>
    internal static class SurfaceMesh
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Vertex
        {
            public Vector3 Position;
            public Vector3 Normal;
            public Color Color;     // r: colour variable, g: pattern variable
        }

        static readonly VertexAttributeDescriptor[] Layout =
        {
            new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Normal,   VertexAttributeFormat.Float32, 3),
            new VertexAttributeDescriptor(VertexAttribute.Color,    VertexAttributeFormat.Float32, 4),
        };

        struct FillVertices : IJobParallelFor
        {
            [ReadOnly] public NativeArray<Vector3> Positions, Normals;
            [ReadOnly] public NativeArray<float> Colors, Patterns;
            public Matrix4x4 GroupToData;
            [WriteOnly] public NativeArray<Vertex> Out;

            public void Execute(int i)
            {
                Out[i] = new Vertex
                {
                    Position = GroupToData.MultiplyPoint3x4(Positions[i]),
                    // Negated, as ABR always has; back faces flip it in the shader.
                    Normal = Normals.Length > 0 ? -Normals[i] : Vector3.zero,
                    Color = new Color(Colors.Length > 0 ? Colors[i] : 0f, Patterns.Length > 0 ? Patterns[i] : 0f, 0f, 0f),
                };
            }
        }

        public static void Fill(Mesh mesh, RawDataset ds, Matrix4x4 groupToData, Vector3[] normals,
                                float[] colors, float[] patterns, bool keepReadable)
        {
            int n = ds.vertexArray.Length;
            int cellSize = ds.info.meshTopology == DataTopology.Quads ? 4 : 3;
            int count = Math.Min(ds.indexArray.Length, ds.cellIndexCounts.Length * cellSize);
            var pins = new List<GCHandle>();
            var views = new List<AtomicSafetyHandleRef>();
            var array = Mesh.AllocateWritableMeshData(1);
            try
            {
                var md = array[0];
                md.SetVertexBufferParams(n, Layout);
                md.SetIndexBufferParams(count, IndexFormat.UInt32);
                var job = new FillVertices
                {
                    Positions = Pin(ds.vertexArray, pins, views),
                    Normals = Pin(normals != null && normals.Length >= n ? normals : new Vector3[0], pins, views),
                    Colors = Pin(colors != null && colors.Length >= n ? colors : new float[0], pins, views),
                    Patterns = Pin(patterns != null && patterns.Length >= n ? patterns : new float[0], pins, views),
                    GroupToData = groupToData,
                    Out = md.GetVertexData<Vertex>(),
                };
                job.Schedule(n, 16384).Complete();
                NativeArray<int>.Copy(ds.indexArray, 0, md.GetIndexData<int>(), 0, count);
                md.subMeshCount = 1;
                md.SetSubMesh(0, new SubMeshDescriptor(0, count, (MeshTopology)ds.info.meshTopology));
                Mesh.ApplyAndDisposeWritableMeshData(array, mesh);
            }
            catch
            {
                array.Dispose();
                throw;
            }
            finally
            {
                foreach (var v in views) v.Release();
                foreach (var h in pins) h.Free();
            }
            mesh.RecalculateBounds();
            if (normals == null || normals.Length < n) mesh.RecalculateNormals();
            mesh.UploadMeshData(!keepReadable);   // non-readable: Unity frees its CPU copy
        }

        // A managed array as a NativeArray a job can read, without copying it.
        static unsafe NativeArray<T> Pin<T>(T[] a, List<GCHandle> pins, List<AtomicSafetyHandleRef> views) where T : unmanaged
        {
            var h = GCHandle.Alloc(a, GCHandleType.Pinned);
            pins.Add(h);
            var na = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>((void*)h.AddrOfPinnedObject(), a.Length, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            var safety = AtomicSafetyHandle.Create();
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref na, safety);
            views.Add(new AtomicSafetyHandleRef { Handle = safety });
#endif
            return na;
        }

        // The safety handle of a pinned view (Editor and development builds only).
        struct AtomicSafetyHandleRef
        {
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            public AtomicSafetyHandle Handle;
            public void Release() => AtomicSafetyHandle.Release(Handle);
#else
            public void Release() { }
#endif
        }
    }
}