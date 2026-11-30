// ParaViewLink — ScalarPoints URP shader
// Draws each point of a Points item as a sphere: a camera-facing quad, made
// in the vertex shader, shaded as a ball and cut to a disc. Lit like
// ScalarFieldLit (Blinn-Phong); coloured by the colormap through the same
// per-renderer remap (_ColorScale, _ColorOffset).
//
// Mesh layout (KeyDataGeometry.Sprites): four vertices per point, all at the
// point's centre with its colour value, and indices 4p + {0,1,2, 2,1,3}. The
// corner comes from SV_VertexID & 3, so vertices carry no corner data.
// _PointRadius is the radius in the mesh's own units, set per renderer. A
// vertex radius (TEXCOORD1, from a "radius" array) above 0 overrides it per point.
// Opaque and depth-writing: nothing is sorted. The depth is the quad's, not
// the sphere's, so touching spheres meet at a flat disc. No shadows.

Shader "ParaViewLink/ScalarPoints"
{
    Properties
    {
        _ColorScale ("Colour scale (set per renderer)", Float) = 1
        _ColorOffset ("Colour offset (set per renderer)", Float) = 0
        _Highlight ("Highlight amount (set per renderer)", Range(0,1)) = 0
        _HighlightColor ("Highlight colour (set per renderer)", Color) = (1,0,0,1)
        _PointRadius ("Point radius, mesh units (set per renderer)", Float) = 0.01
        _Colormap  ("Colormap",  2D)    = "white" {}
        _Smoothness("Smoothness", Range(0,1)) = 0.3
        _Specular  ("Specular",   Range(0,1)) = 0.12
    }

    HLSLINCLUDE
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

    TEXTURE2D(_Colormap);
    SAMPLER(sampler_Colormap);

    CBUFFER_START(UnityPerMaterial)
    float4 _Colormap_ST;
    float  _ColorScale;
    float  _ColorOffset;
    float4 _HighlightColor;
    float  _Highlight;
    float  _PointRadius;
    float  _Smoothness;
    float  _Specular;
    CBUFFER_END

    // Highlighted vertex ranges (SPEC.md 17.6), set per renderer: x the first
    // vertex, y one past the last, _HighlightRangeCount of them (16 at most).
    // Outside the constant buffer: arrays can't be declared as properties.
    float4 _HighlightRanges[16];
    float  _HighlightRangeCount;
    float  _HighlightElement;   // how far a highlighted range is blended

    float InHighlight(uint id)
    {
        float v = (float)id, h = 0.0;
        for (int i = 0; i < 16; i++)
        {
            if (i >= (int)_HighlightRangeCount) break;
            if (v >= _HighlightRanges[i].x && v < _HighlightRanges[i].y) h = 1.0;
        }
        return h;
    }

    struct Attributes
    {
        float4 positionOS : POSITION;    // the point's centre
        float  value      : TEXCOORD0;   // colour-by value, normalised at build
        float  radius     : TEXCOORD1;   // the point's own radius, mesh units; 0: _PointRadius
        uint   vertexID   : SV_VertexID;
        UNITY_VERTEX_INPUT_INSTANCE_ID
    };

    struct Varyings
    {
        float4 positionCS : SV_POSITION;
        float2 corner     : TEXCOORD0;   // -1..1 across the quad
        float3 centerWS   : TEXCOORD1;
        float  radiusWS   : TEXCOORD2;
        float  scalar     : TEXCOORD3;
        float  highlight  : TEXCOORD4;   // 1 in a highlighted range (a point's 4 vertices)
        UNITY_VERTEX_OUTPUT_STEREO
    };

    Varyings SpriteVert(Attributes IN)
    {
        Varyings OUT;
        UNITY_SETUP_INSTANCE_ID(IN);
        UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
        uint c = IN.vertexID & 3u;
        float2 corner = float2((c & 1u) ? 1.0 : -1.0, (c & 2u) ? 1.0 : -1.0);
        float3 centerWS = TransformObjectToWorld(IN.positionOS.xyz);
        // The mesh's scale is uniform (MeshReceiver), so one axis gives it.
        float radiusOS = IN.radius > 0.0 ? IN.radius : _PointRadius;
        float radiusWS = radiusOS * length(float3(UNITY_MATRIX_M[0].x, UNITY_MATRIX_M[1].x, UNITY_MATRIX_M[2].x));
        // Facing this eye's camera: offset in view space.
        float3 positionVS = TransformWorldToView(centerWS);
        positionVS.xy += corner * radiusWS;
        OUT.positionCS = TransformWViewToHClip(positionVS);
        OUT.corner   = corner;
        OUT.centerWS = centerWS;
        OUT.radiusWS = radiusWS;
        OUT.scalar   = IN.value * _ColorScale + _ColorOffset;
        OUT.highlight = InHighlight(IN.vertexID);
        return OUT;
    }

    // The sphere's normal at this pixel, in world space; discards outside the disc.
    float3 SphereNormalWS(float2 corner)
    {
        float d2 = dot(corner, corner);
        clip(1.0 - d2);
        // View space looks down -z: the side facing the camera is +z.
        float3 nVS = float3(corner, sqrt(saturate(1.0 - d2)));
        return normalize(mul((float3x3)UNITY_MATRIX_I_V, nVS));
    }
    ENDHLSL

    SubShader
    {
        Tags
        {
            "RenderType"     = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue"          = "Geometry"
        }

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   SpriteVert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ _ADDITIONAL_LIGHTS

            #define _SPECULAR_COLOR
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            half4 frag(Varyings IN) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
                float3 normalWS = SphereNormalWS(IN.corner);
                float3 positionWS = IN.centerWS + normalWS * IN.radiusWS;
                half3 albedo = SAMPLE_TEXTURE2D(_Colormap, sampler_Colormap,
                                                float2(saturate(IN.scalar), 0.5)).rgb;
                // Picked: blended toward the highlight colour.
                albedo = lerp(albedo, _HighlightColor.rgb, max(_Highlight, IN.highlight * _HighlightElement));

                InputData id = (InputData)0;
                id.positionWS      = positionWS;
                id.normalWS        = normalWS;
                id.viewDirectionWS = GetWorldSpaceNormalizeViewDir(positionWS);
                id.bakedGI         = SampleSH(normalWS);

                SurfaceData sd = (SurfaceData)0;
                sd.albedo     = albedo;
                sd.specular   = _Specular.xxx;
                sd.smoothness = _Smoothness;
                sd.occlusion  = 1.0;
                sd.alpha      = 1.0;

                return UniversalFragmentBlinnPhong(id, sd);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            Cull Off
            ZWrite On

            HLSLPROGRAM
            #pragma vertex   SpriteVert
            #pragma fragment frag
            #pragma multi_compile_instancing

            float4 frag(Varyings IN) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
                return float4(SphereNormalWS(IN.corner) * 0.5 + 0.5, 0);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
