Shader "SeamlessMMO/Gameplay Particles/Soft Disc"
{
    Properties
    {
        _BaseColor("Base Color", Color) = (1, 1, 1, 1)
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "Queue" = "Transparent" "RenderType" = "Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off
        Cull Off

        Pass
        {
            Name "GameplayParticleSoftDisc"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionHCS : SV_POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            CBUFFER_START(UnityPerMaterial)
                half4 _BaseColor;
            CBUFFER_END

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionHCS = TransformObjectToHClip(input.positionOS.xyz);
                output.color = input.color * _BaseColor;
                output.uv = input.uv;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                // テクスチャを読まず解析的な円形フェードを作るため、全種類で同じ軽いマテリアルを共有する。
                float2 centeredUv = input.uv * 2.0 - 1.0;
                float radiusSquared = dot(centeredUv, centeredUv);
                // 中心だけを強く残さず、煙や霧でも輪郭が出にくいガウス状の減衰にする。
                half radialFade = exp(-3.4h * radiusSquared) * (1.0h - smoothstep(.70h, 1.02h, radiusSquared));
                return half4(input.color.rgb, input.color.a * radialFade);
            }
            ENDHLSL
        }
    }
}
