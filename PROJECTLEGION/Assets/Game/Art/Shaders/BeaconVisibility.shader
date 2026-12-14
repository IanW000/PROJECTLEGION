Shader "ProjectLegion/Beacon Visibility"
{
    Properties
    {
        _Tint("Hidden drone",Color) = (0.749,0.769,0.792,0.65)
        _Ring("Selection",Color) = (0,1,0.855,1)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        CBUFFER_START(UnityPerMaterial)
            half4 _Tint;
            half4 _Ring;
        CBUFFER_END
        struct Attributes { float3 positionOS : POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID };
        float4 Vert(Attributes input) : SV_POSITION
        {
            UNITY_SETUP_INSTANCE_ID(input);
            return TransformObjectToHClip(input.positionOS);
        }
        half4 Tint() : SV_Target { return _Tint; }
        half4 Ring() : SV_Target { return _Ring; }
        ENDHLSL

        // Only the nearest visible surface of an approved occluder may open this mask.
        Pass
        {
            Name "Scenery"
            ColorMask 0 ZWrite Off ZTest Equal
            Stencil { Ref 8 WriteMask 8 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Tint
            ENDHLSL
        }
        Pass
        {
            Name "Behind"
            ZWrite Off ZTest Greater
            Blend SrcAlpha OneMinusSrcAlpha
            Stencil { Ref 8 ReadMask 8 WriteMask 8 Comp Equal Pass Zero }
            HLSLPROGRAM
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Tint
            ENDHLSL
        }
        Pass
        {
            Name "ClearScenery"
            ColorMask 0 ZWrite Off ZTest Equal
            Stencil { Ref 0 WriteMask 8 Comp Always Pass Replace }
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Tint
            ENDHLSL
        }
        Pass
        {
            Name "Selected"
            ZWrite Off ZTest Always Cull Off
            HLSLPROGRAM
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Ring
            ENDHLSL
        }
        Pass
        {
            Name "FiringSignal"
            ZWrite Off ZTest LEqual Offset -1, -1
            HLSLPROGRAM
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Flash
            half4 Flash() : SV_Target
            {
                // #FFD15A in the project's linear color space.
                return half4(1.0h, 0.6383h, 0.1022h, 1.0h);
            }
            ENDHLSL
        }
    }
}
