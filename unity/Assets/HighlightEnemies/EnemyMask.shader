// Companion to EnemyOutline.shader. Draws nothing visible; its only job is to stamp the character's
// own pixels into the stencil buffer so the outline pass can skip them.
//
// Why this exists: appending an inverted hull to every renderer outlines every renderer -- so a rig,
// a backpack, each pouch, each arm and the weapon all get their own silhouette, and the character ends
// up traced all over rather than bounded by a single edge. Marking the character's pixels first and
// then rejecting the hull wherever that mark exists leaves only the OUTER boundary. That is the
// Valorant look.
//
// Ordering is what makes it work: this shader sits at Transparent+50 and the outline at
// Transparent+100. Unity groups draw calls by render queue before sorting within a queue, so every
// mask across every renderer on every enemy is written before any hull is drawn. Two materials on the
// same renderer would otherwise have no guaranteed order.
Shader "HighlightEnemies/EnemyMask"
{
    Properties
    {
        // Must track the outline's own ZTest. In see-through mode the outline draws through walls, so
        // the mask has to as well -- otherwise nothing gets marked behind a wall, the hull passes the
        // stencil test everywhere, and the enemy renders as a solid filled shape instead of an edge.
        [HideInInspector] _ZTestMode ("Z Test Mode", Float) = 4

        // A single dedicated bit. Unity's built-in deferred renderer uses the stencil buffer for light
        // culling, so we read and write through a mask and never disturb the other bits.
        [HideInInspector] _StencilRef ("Stencil Ref", Float) = 32
        [HideInInspector] _StencilWriteMask ("Stencil Write Mask", Float) = 32

        // Diagnostic only. 0 = invisible (normal). 15 = paint _DebugColor over every pixel this pass
        // stamps, which makes the stencil coverage directly visible in game. If a piece of gear is not
        // tinted while the rest of the body is, that gear is not being masked -- which is the single
        // most useful thing to know when interior edges appear where they should not.
        [HideInInspector] _ColorWrite ("Colour Write Mask", Float) = 0
        [HideInInspector] _DebugColor ("Debug Colour", Color) = (0, 1, 0, 1)

        // Grows the mask outward by a fraction of a pixel before it stamps.
        //
        // Where two pieces of gear meet, the seam pixel is often covered by neither piece cleanly --
        // rasterisation and MSAA coverage leave a sliver that no mask claims. The hull happily draws
        // through those slivers, which is what a thin outline traced along every seam actually is.
        // Dilating by about a pixel swallows them. Costs the outer edge the same amount, so keep it small.
        _MaskDilate ("Mask Dilation (pixels)", Range(0.0, 4.0)) = 1.0
    }

    SubShader
    {
        Tags { "Queue" = "Transparent+50" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        Pass
        {
            Name "STENCIL_MASK"

            Cull Back
            ZWrite Off
            ZTest [_ZTestMode]
            ColorMask [_ColorWrite]   // 0 normally: depth and colour untouched, stencil only

            Stencil
            {
                Ref [_StencilRef]
                WriteMask [_StencilWriteMask]
                Comp Always
                Pass Replace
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

            float _MaskDilate;

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_OUTPUT(v2f, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float4 clipPos = UnityObjectToClipPos(v.vertex);

                // Same screen-space expansion the outline uses, but on front faces, so the stamped
                // area grows rather than forming a shell.
                if (_MaskDilate > 0.0)
                {
                    float3 viewNormal = mul((float3x3)UNITY_MATRIX_IT_MV, v.normal);
                    float2 clipNormal = mul((float2x2)UNITY_MATRIX_P, viewNormal.xy);
                    float  len = length(clipNormal);
                    float2 dir = len > 1e-5 ? clipNormal / len : float2(0, 0);
                    clipPos.xy += dir * (_MaskDilate * 2.0 / _ScreenParams.xy) * clipPos.w;
                }

                o.pos = clipPos;
                return o;
            }

            fixed4 _DebugColor;

            fixed4 frag (v2f i) : SV_Target
            {
                return _DebugColor;   // discarded unless _ColorWrite has been turned on
            }
            ENDCG
        }
    }

    Fallback Off
}
