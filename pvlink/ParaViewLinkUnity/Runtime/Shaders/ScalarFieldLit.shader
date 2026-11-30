// ParaViewLink — ScalarFieldLit URP shader
// Like ScalarField but lit (URP Blinn-Phong: diffuse, specular, ambient).
// Colormap drives albedo; normals affect shading normally.
// Cull Off renders both front and back faces; back faces are lit with the
// normal flipped.

Shader "ParaViewLink/ScalarFieldLit"
{
    Properties
    {
        _ColorScale ("Colour scale (set per renderer)", Float) = 1
        _ColorOffset ("Colour offset (set per renderer)", Float) = 0
        _Highlight ("Highlight amount (set per renderer)", Range(0,1)) = 0
        _HighlightColor ("Highlight colour (set per renderer)", Color) = (1,0,0,1)
        _Colormap  ("Colormap",  2D)    = "white" {}
        _Smoothness("Smoothness", Range(0,1)) = 0.3
        _Specular  ("Specular",   Range(0,1)) = 0.12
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
        // Forward lit pass
        // ---------------------------------------------------------------
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            Cull Off
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex   vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS
            #pragma multi_compile _ _SHADOWS_SOFT

            // Blinn-Phong (diffuse, a specular highlight, ambient), as ParaView
            // lights surfaces. URP's PBR lighting adds a Fresnel reflection of
            // the environment that washes silhouettes out to the sky's color.
            #define _SPECULAR_COLOR

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            TEXTURE2D(_Colormap);
            SAMPLER(sampler_Colormap);

            CBUFFER_START(UnityPerMaterial)
            float4 _Colormap_ST;
            float  _ColorScale;
            float  _ColorOffset;
            float4 _HighlightColor;
            float  _Highlight;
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
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float  value      : TEXCOORD0;   // colour-by value, normalised at build
                uint   vertexID   : SV_VertexID;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionHCS : SV_POSITION;
                float3 positionWS  : TEXCOORD0;
                float3 normalWS    : TEXCOORD1;
                float  scalar      : TEXCOORD2;
                float  highlight   : TEXCOORD3;   // 1 in a highlighted range
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                VertexPositionInputs vpi = GetVertexPositionInputs(IN.positionOS.xyz);
                OUT.positionHCS = vpi.positionCS;
                OUT.positionWS  = vpi.positionWS;
                OUT.normalWS    = TransformObjectToWorldNormal(IN.normalOS);
                OUT.scalar      = IN.value * _ColorScale + _ColorOffset;
                OUT.highlight   = InHighlight(IN.vertexID);
                return OUT;
            }

            half4 frag(Varyings IN, FRONT_FACE_TYPE facing : FRONT_FACE_SEMANTIC) : SV_Target
            {
                half3 albedo = SAMPLE_TEXTURE2D(_Colormap, sampler_Colormap,
                                                float2(saturate(IN.scalar), 0.5)).rgb;
                // Picked: blended toward the highlight colour.
                albedo = lerp(albedo, _HighlightColor.rgb, max(_Highlight, IN.highlight * _HighlightElement));

                // Two-sided: a back face is lit with its normal flipped, so the
                // inside of a surface shades like the outside.
                float3 normalWS = normalize(IN.normalWS) * IS_FRONT_VFACE(facing, 1.0, -1.0);

                InputData id = (InputData)0;
                id.positionWS       = IN.positionWS;
                id.normalWS         = normalWS;
                id.viewDirectionWS  = GetWorldSpaceNormalizeViewDir(IN.positionWS);
                id.shadowCoord      = TransformWorldToShadowCoord(IN.positionWS);
                id.bakedGI          = SampleSH(normalWS);

                SurfaceData sd = (SurfaceData)0;
                sd.albedo      = albedo;
                sd.specular    = _Specular.xxx;   // highlight strength; smoothness sets its size
                sd.smoothness  = _Smoothness;
                sd.occlusion   = 1.0;
                sd.alpha       = 1.0;

                return UniversalFragmentBlinnPhong(id, sd);
            }
            ENDHLSL
        }

        // ---------------------------------------------------------------
        // Shadow caster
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

            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            // URP's shadow bias (depth and normal), so a surface doesn't shadow
            // itself in streaks.
            Varyings ShadowVert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(OUT);
                float3 positionWS = TransformObjectToWorld(IN.positionOS.xyz);
                float3 normalWS   = TransformObjectToWorldNormal(IN.normalOS);
            #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                float3 lightDirectionWS = normalize(_LightPosition - positionWS);
            #else
                float3 lightDirectionWS = _LightDirection;
            #endif
                OUT.positionCS = ApplyShadowClamping(
                    TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDirectionWS)));
                return OUT;
            }

            half4 ShadowFrag(Varyings IN) : SV_Target { return 0; }
            ENDHLSL
        }

        // ---------------------------------------------------------------
        // Depth-normals (SSAO, depth of field)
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
