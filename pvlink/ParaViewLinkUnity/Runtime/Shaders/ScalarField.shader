// ParaViewLink — ScalarField URP shader
// Samples a 1D colormap texture at the vertex colour-by value (TEXCOORD0),
// remapped by _ColorScale/_ColorOffset to the colormap's range and clamped.
// Fully unlit so the field colours are not affected by scene lighting.
// Cull Off renders both front and back faces (equivalent to TwoSided in UE5).

Shader "ParaViewLink/ScalarField"
{
    Properties
    {
        _ColorScale ("Colour scale (set per renderer)", Float) = 1
        _ColorOffset ("Colour offset (set per renderer)", Float) = 0
        _Highlight ("Highlight amount (set per renderer)", Range(0,1)) = 0
        _HighlightColor ("Highlight colour (set per renderer)", Color) = (1,0,0,1)
        _Colormap ("Colormap", 2D) = "white" {}
    }

    SubShader
    {
        Tags
        {
            "RenderType"     = "Opaque"
            "RenderPipeline" = "UniversalPipeline"
            "Queue"          = "Geometry"
        }

        // ---------------------------------------------------------------
        // Forward pass
        // ---------------------------------------------------------------
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off        // two-sided
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   vert
            #pragma fragment frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_Colormap);
            SAMPLER(sampler_Colormap);

            CBUFFER_START(UnityPerMaterial)
            float4 _Colormap_ST;
            float  _ColorScale;
            float  _ColorOffset;
            float4 _HighlightColor;
            float  _Highlight;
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
                float4 positionOS : POSITION;
                float  value      : TEXCOORD0;   // colour-by value, normalised at build
                uint   vertexID   : SV_VertexID;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionHCS : SV_POSITION;
                float  scalar      : TEXCOORD0;
                float  highlight   : TEXCOORD1;   // 1 in a highlighted range
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.positionHCS = TransformObjectToHClip(IN.positionOS.xyz);
                // Colour-by value, remapped to the colormap's current range
                OUT.scalar = IN.value * _ColorScale + _ColorOffset;
                OUT.highlight = InHighlight(IN.vertexID);
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                // 1D colormap lookup: sample at (scalar, 0.5)
                half4 c = SAMPLE_TEXTURE2D(_Colormap, sampler_Colormap,
                                           float2(saturate(IN.scalar), 0.5));
                // Picked: blended toward the highlight colour.
                c.rgb = lerp(c.rgb, _HighlightColor.rgb, max(_Highlight, IN.highlight * _HighlightElement));
                return c;
            }
            ENDHLSL
        }

        // ---------------------------------------------------------------
        // Shadow caster (so the mesh casts shadows in URP)
        // ApplyShadowBias / _LightDirection changed in URP 12+; for a
        // data-viz shader a bias-free caster is perfectly adequate.
        // ---------------------------------------------------------------
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            Cull Off
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex   ShadowVert
            #pragma fragment ShadowFrag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings ShadowVert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                return OUT;
            }

            half4 ShadowFrag(Varyings IN) : SV_Target { return 0; }
            ENDHLSL
        }

        // ---------------------------------------------------------------
        // Depth-normals pass (needed for SSAO, depth of field in URP)
        // ---------------------------------------------------------------
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            Cull Off
            ZWrite On

            HLSLPROGRAM
            #pragma vertex   DepthNormalsVertex
            #pragma fragment DepthNormalsFragment
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS   : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings DepthNormalsVertex(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.normalWS   = TransformObjectToWorldNormal(IN.normalOS);
                return OUT;
            }

            float4 DepthNormalsFragment(Varyings IN) : SV_Target
            {
                return float4(normalize(IN.normalWS) * 0.5 + 0.5, 0);
            }
            ENDHLSL
        }
    }

    FallBack "Hidden/Universal Render Pipeline/FallbackError"
}
