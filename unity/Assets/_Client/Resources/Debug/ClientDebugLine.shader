Shader "Seamless/ClientDebugLine"
{
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            struct Input { float4 vertex : POSITION; float4 color : COLOR; };
            struct Output { float4 position : SV_POSITION; float4 color : COLOR; };
            Output vert(Input input) { Output o; o.position = UnityObjectToClipPos(input.vertex); o.color = input.color; return o; }
            half4 frag(Output input) : SV_Target { return input.color; }
            ENDHLSL
        }
    }
}
