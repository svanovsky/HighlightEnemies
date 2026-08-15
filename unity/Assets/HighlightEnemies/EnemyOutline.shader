// Inverted-hull outline for EFT characters (Unity built-in render pipeline, 2022.3.x).
//
// How it works: the mesh is drawn a second time, expanded slightly along its normals, with FRONT faces
// culled so only the inside of that expanded shell is drawn. Everywhere the real character covers the
// shell it fails the depth test and disappears; the only surviving pixels form a band around the
// silhouette. That band is the outline.
//
// This is why a shader is unavoidable for a Valorant-style edge: "Cull Front" cannot be expressed
// through material properties alone, and EFT's character shader (p0/Reflective/Bumped Specular SMap)
// exposes no outline keyword or emission channel to hijack.
//
// Skinned meshes work because Unity applies skinning before this vertex stage, so the positions and
// normals we receive are already posed.
//
// Note on occlusion: with _ZTestMode at LEqual (4) the depth buffer hides the outline behind walls
// automatically, per pixel. That is strictly more accurate than a raycast visibility check, and it is
// what makes this not a wallhack. Setting _ZTestMode to Always (8) is the deliberate see-through mode.
Shader "HighlightEnemies/EnemyOutline"
{
    Properties
    {
        _OutlineColor ("Outline Colour", Color) = (1, 0, 0, 1)

        // Measured in SCREEN PIXELS, not world units. The vertex stage converts to clip space using
        // _ScreenParams, so the outline keeps the same visual thickness at 5 m and at 200 m, and is
        // equally thick horizontally and vertically regardless of aspect ratio.
        _OutlineWidth ("Outline Width (pixels)", Range(0.5, 12.0)) = 2.5

        // Set from script. UnityEngine.Rendering.CompareFunction: LessEqual = 4, Always = 8.
        // Declared (rather than left as a bare ShaderLab name) because an undeclared property in a
        // [bracketed] ShaderLab command silently does nothing.
        [HideInInspector] _ZTestMode ("Z Test Mode", Float) = 4

        // Outer-boundary mode. EnemyMask.shader stamps the character's own pixels into one stencil
        // bit; setting this to NotEqual (6) rejects the hull wherever that bit is set, which removes
        // every interior edge and leaves a single silhouette. Always (8) disables the test, so every
        // renderer keeps its own outline -- gear pieces, arms and weapon each traced separately.
        [HideInInspector] _StencilComp ("Stencil Comparison", Float) = 8
        [HideInInspector] _StencilRef ("Stencil Ref", Float) = 32
        [HideInInspector] _StencilReadMask ("Stencil Read Mask", Float) = 32
    }

    SubShader
    {
        // After opaque geometry, so the character has already written depth for us to test against.
        Tags { "Queue" = "Transparent+100" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        Pass
        {
            Name "OUTLINE"

            Cull Front          // draw the shell's inside; its outside would just cover the character
            ZWrite Off          // never occlude anything else
            ZTest [_ZTestMode]  // LEqual = respect walls, Always = see through
            Blend SrcAlpha OneMinusSrcAlpha

            // Read-only, and through a mask, so the deferred renderer's own use of the stencil buffer
            // for light culling is left completely alone.
            Stencil
            {
                Ref [_StencilRef]
                ReadMask [_StencilReadMask]
                WriteMask 0
                Comp [_StencilComp]
            }

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float  _OutlineWidth;
            fixed4 _OutlineColor;

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float4 clipPos = UnityObjectToClipPos(v.vertex);

                // Push the vertex outward along its normal, in screen space rather than object space,
                // so thickness is a constant number of pixels instead of shrinking with distance.
                float3 viewNormal = mul((float3x3)UNITY_MATRIX_IT_MV, v.normal);
                float2 clipNormal = mul((float2x2)UNITY_MATRIX_P, viewNormal.xy);

                // A vertex whose normal points almost straight at or away from the camera projects to a
                // near-zero 2D direction; normalizing that amplifies float noise into visible spikes.
                float  len = length(clipNormal);
                float2 dir = len > 1e-5 ? clipNormal / len : float2(0, 0);

                // Pixels -> NDC is 2 / screenSize, which also cancels the aspect ratio for free.
                // Multiplying by w undoes the perspective divide that happens after this stage.
                clipPos.xy += dir * (_OutlineWidth * 2.0 / _ScreenParams.xy) * clipPos.w;

                o.pos = clipPos;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                return _OutlineColor;
            }
            ENDCG
        }
    }

    Fallback Off
}
