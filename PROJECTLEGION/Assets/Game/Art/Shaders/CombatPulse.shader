Shader "ProjectLegion/CombatPulse"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            ZWrite Off ZTest Always Cull Off Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            struct Vertex { float4 position : SV_POSITION; half4 tint : COLOR; };
            Vertex Vert(float3 position : POSITION, half4 tint : COLOR)
            {
                Vertex o;
                o.position = TransformWorldToHClip(position);
                o.tint = tint;
                return o;
            }
            half4 Frag(Vertex i) : SV_Target { return i.tint; }
            ENDHLSL
        }
    }
}
