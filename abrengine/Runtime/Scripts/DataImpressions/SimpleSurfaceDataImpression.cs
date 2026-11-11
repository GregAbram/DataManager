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
using System.Reflection;
using UnityEngine;

namespace IVLab.ABREngine
{
    public class SimpleSurfaceRenderInfo : IDataImpressionRenderInfo
    {        
        public string dataPath {get; set;}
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


        // Whether to add a reversed copy of the mesh to draw its back faces.
        // Not needed: the ABR/SurfaceTexture shader draws both sides, lighting
        // back faces with the normal flipped. The copy doubled the vertices,
        // the work per update and the memory.
        private bool backFace = false;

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
            SimpleSurfaceRenderInfo renderInfo = null;

            if (keyData == null)
            {
                renderInfo = new SimpleSurfaceRenderInfo
                {
                    vertices = new Vector3[0],
                    normals = null,
                    indices = new int[0],
                    scalars = new Color[0],
                    topology = DataTopology.Points
                };
            }
            else
            {
                RawDataset dataset;
                if (!ABREngine.Instance.Data.TryGetRawDataset(keyData?.Path, out dataset))
                {
                    return;
                }

                DataImpressionGroup group = ABREngine.Instance.GetGroupFromImpression(this);

                int sourceVertCount = dataset.vertexArray.Length;
                int sourceIndexCount = dataset.indexArray.Length;

                int numPoints = sourceVertCount;
                int numIndices = sourceIndexCount;

                if (backFace == true)
                {
                    numPoints *= 2;
                    numIndices *= 2;
                }

                renderInfo = new SimpleSurfaceRenderInfo
                {
                    dataPath = keyData?.Path,
                    vertices = new Vector3[numPoints],
                    indices = new int[numIndices],
                    scalars = new Color[numPoints],
                    normals = null,
                    topology = dataset.info.meshTopology
                };

                int numCells = dataset.cellIndexCounts.Length;
                int cellSize = dataset.info.meshTopology == DataTopology.Quads ? 4 : 3;

                for (int i = 0; i < sourceVertCount; i++)
                {
                    renderInfo.vertices[i] = group.GroupToDataMatrix * dataset.vertexArray[i].ToHomogeneous();
                }

                // Backfaces 
                for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                {
                    renderInfo.vertices[i] = group.GroupToDataMatrix * dataset.vertexArray[j].ToHomogeneous();
                }

                Vector3[] dataNormals = dataset.GetVectorArray("Normals_");
                if (dataNormals == null)
                {   
                    dataNormals = dataset.GetVectorArray("Normals");
                }

                if (dataNormals != null)
                {
                    renderInfo.normals = new Vector3[numPoints];

                    for (int i = 0; i < sourceVertCount; i++)
                        renderInfo.normals[i] = -dataNormals[i];

                    // Backfaces 
                    for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                        renderInfo.normals[i] = dataNormals[j];

                }

                if (colorVariable != null && colorVariable.IsPartOf(keyData))
                {
                    var colorScalars = colorVariable.GetArray(keyData);
                    for (int i = 0; i < sourceVertCount; i++)
                        renderInfo.scalars[i][0] = colorScalars[i];

                    // Back faces
                    for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                        renderInfo.scalars[i][0] = colorScalars[j];
                }

                if (patternVariable != null && patternVariable.IsPartOf(keyData))
                {
                    var scalars = patternVariable.GetArray(keyData);
                    for (int i = 0; i < sourceVertCount; i++)
                        renderInfo.scalars[i][1] = scalars[i];

                    // Back faces
                    for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                        renderInfo.scalars[i][1] = scalars[j];
                }

                for (int c = 0, i = 0; c < numCells; c++)
                {
                    for (int p = 0; p < cellSize; p++, i++)
                    {
                        renderInfo.indices[i] = dataset.indexArray[i];
                    }
                }

                if (backFace)
                {
                    for (int c = 0, i = sourceIndexCount; c < numCells; c++)
                    {
                        for (int p = 0, rev_p = cellSize - 1; p < cellSize; p++, rev_p--, i++)
                        {
                            renderInfo.indices[i] = dataset.indexArray[c * cellSize + rev_p] + sourceVertCount;
                        }

                    }
                }
            }
            RenderInfo = renderInfo;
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
                collider.sharedMesh = meshFilter.mesh;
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
                Mesh mesh = meshFilter.mesh;
                if (mesh == null) mesh = new Mesh();
                mesh.Clear();
                mesh.name = "SS:289@" + System.DateTime.Now.ToString();

                mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                mesh.vertices = SSrenderData.vertices;
                mesh.colors = SSrenderData.scalars;
                mesh.SetIndices(SSrenderData.indices, (MeshTopology)SSrenderData.topology, 0);
                if (SSrenderData.normals != null)
                {
                    mesh.normals = SSrenderData.normals;
                }
                else
                {
                    mesh.RecalculateNormals();
                }
                // No tangents: the shader has no normal map.
                mesh.UploadMeshData(false);

                meshFilter.mesh = mesh;
                colorsFor = SSrenderData;
                colorsColorVariable = colorVariable;
                colorsPatternVariable = patternVariable;
            }

            // Re-enabling makes the collider pick up the new mesh; an empty
            // mesh (the data is absent at this time) gets no collider.
            if (collider != null)
            {
                collider.enabled = false;
                collider.enabled = meshFilter.mesh != null && meshFilter.mesh.vertexCount > 0;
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

            // The mesh we wish to update the styling of (which we expect to exist if we've made it this far)
            Mesh mesh = meshFilter.mesh;    

            // Following the same convention as ComputeRenderInfo() above, we determine the number of
            // vertices in the mesh (taking into account whether back faces are enabled)
            int numPoints = mesh.vertexCount;
            int sourceVertCount = numPoints;
            if (backFace == true)
            {
                sourceVertCount /= 2;
            }

            // Initialize variables to track scalar "styling" changes. Right after
            // SetupGameObject the vertex colours are already current: skip them.
            bool colorsCurrent = colorsFor != null && colorsFor == RenderInfo
                && colorsColorVariable == colorVariable && colorsPatternVariable == patternVariable;
            Color[] scalars = colorsCurrent ? null : new Color[numPoints];
            Vector4 scalarMin = Vector4.zero;
            Vector4 scalarMax = Vector4.zero;

            // Record changes to color scalars if any occured
            if (colorVariable != null && colorVariable.IsPartOf(keyData))
            {
                if (!colorsCurrent)
                {
                    var colorScalars = colorVariable.GetArray(keyData);
                    for (int i = 0; i < sourceVertCount; i++)
                        scalars[i][0] = colorScalars[i];

                    // Back faces
                    for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                        scalars[i][0] = colorScalars[j];
                }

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

            // Record changes to pattern scalars if any occured
            if (patternVariable != null && patternVariable.IsPartOf(keyData))
            {
                if (!colorsCurrent)
                {
                    var patternScalars = patternVariable.GetArray(keyData);
                    for (int i = 0; i < sourceVertCount; i++)
                        scalars[i][1] = patternScalars[i];

                    // Back faces
                    for (int i = sourceVertCount, j = 0; i < numPoints; i++, j++)
                        scalars[i][1] = patternScalars[j];
                }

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

            // Update the mesh to match recorded scalar changes
            if (!colorsCurrent)
            {
                mesh.name = "SSS:278@" + System.DateTime.Now.ToString();
                mesh.colors = scalars;
                mesh.UploadMeshData(false);
                meshFilter.mesh = mesh;
                colorsFor = RenderInfo;
                colorsColorVariable = colorVariable;
                colorsPatternVariable = patternVariable;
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
}