Shader "SeamlessMMO/DayNight/Skybox"
{
    Properties
    {
        _ZenithNight ("Night Zenith", Color) = (0.005, 0.012, 0.045, 1)
        _HorizonNight ("Night Horizon", Color) = (0.045, 0.065, 0.16, 1)
        _ZenithDay ("Day Zenith", Color) = (0.12, 0.39, 0.78, 1)
        _HorizonDay ("Day Horizon", Color) = (0.55, 0.78, 0.98, 1)
        _DawnColor ("Dawn", Color) = (1, 0.27, 0.11, 1)
        _CloudTex ("Cloud Texture", 2D) = "white" {}
        _SunDirection ("Sun Direction", Vector) = (0, 1, 0, 0)
        _MoonDirection ("Moon Direction", Vector) = (0, -1, 0, 0)
        _Daylight ("Daylight", Range(0, 1)) = 1
        _Moonlight ("Moonlight", Range(0, 1)) = 0
        _SunElevation ("Sun Elevation", Range(-1, 1)) = 1
    }

    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off ZWrite Off

        Pass
        {
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"

            sampler2D _CloudTex;
            float4 _ZenithNight;
            float4 _HorizonNight;
            float4 _ZenithDay;
            float4 _HorizonDay;
            float4 _DawnColor;
            float3 _SunDirection;
            float3 _MoonDirection;
            float _Daylight;
            float _Moonlight;
            float _SunElevation;

            struct Attributes
            {
                float4 vertex : POSITION;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 direction : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = UnityObjectToClipPos(input.vertex);
                output.direction = mul((float3x3)unity_ObjectToWorld, input.vertex.xyz);
                return output;
            }

            float Hash(float3 value)
            {
                return frac(sin(dot(value, float3(127.1, 311.7, 74.7))) * 43758.5453);
            }

            float Stars(float3 direction)
            {
                float3 cells = floor(direction * 520.0);
                float star = step(0.9975, Hash(cells));
                return star * Hash(cells + 19.0) * saturate(direction.y * 3.0);
            }

            float MoonSurface(float3 direction, float3 moonDirection)
            {
                float3 up = abs(moonDirection.y) > 0.92 ? float3(1, 0, 0) : float3(0, 1, 0);
                float3 right = normalize(cross(up, moonDirection));
                float3 moonUp = cross(moonDirection, right);
                float2 uv = float2(dot(direction, right), dot(direction, moonUp));
                float craters = sin(uv.x * 120.0) * sin(uv.y * 91.0) * 0.06;
                float lit = saturate(0.68 + dot(normalize(float3(uv, 0.82)), normalize(-_SunDirection)) * 0.42);
                return saturate(lit + craters);
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 direction = normalize(input.direction);
                float horizon = saturate(direction.y);
                float3 night = lerp(_HorizonNight.rgb, _ZenithNight.rgb, pow(horizon, 0.65));
                float3 day = lerp(_HorizonDay.rgb, _ZenithDay.rgb, pow(horizon, 0.62));
                float3 sky = lerp(night, day, _Daylight);
                float twilight = 1.0 - saturate(abs(_SunElevation) / 0.38);
                float belowHorizonFade = smoothstep(-0.20, 0.0, _SunElevation);
                float2 horizonDirection = normalize(direction.xz + float2(0.0001, 0.0001));
                float2 sunHorizonDirection = normalize(_SunDirection.xz + float2(0.0001, 0.0001));
                float sunFacing = pow(saturate(dot(horizonDirection, sunHorizonDirection) * 0.5 + 0.5), 2.0);
                float twilightHorizon = pow(1.0 - horizon, 1.8) * twilight * belowHorizonFade * (0.15 + 0.85 * sunFacing);
                sky = lerp(sky, _DawnColor.rgb * 0.68 + sky * 0.32, twilightHorizon * 0.72);

                float sunDot = dot(direction, normalize(_SunDirection));
                float sunHalo = pow(saturate(sunDot), 72.0) * (1.0 - _Daylight) * 0.3 + pow(saturate(sunDot), 180.0) * _Daylight;
                float sunDisc = smoothstep(0.99955, 0.99982, sunDot);
                float dawn = 1.0 - saturate(abs(_SunElevation) / 0.35);
                sky += _DawnColor.rgb * sunHalo * lerp(0.45, 1.0, dawn);
                sky += float3(1.0, 0.82, 0.54) * sunDisc * 5.0;

                float moonDot = dot(direction, normalize(_MoonDirection));
                float moonDisc = smoothstep(0.99935, 0.99972, moonDot);
                sky += float3(0.56, 0.68, 1.0) * moonDisc * MoonSurface(direction, normalize(_MoonDirection)) * 1.8 * _Moonlight;
                sky += float3(0.62, 0.72, 1.0) * Stars(direction) * (1.0 - _Daylight) * (1.0 - moonDisc) * 2.0;

                float2 cloudUv = direction.xz / max(direction.y + 0.12, 0.08);
                float cloudNoise = tex2D(_CloudTex, cloudUv * 0.15 + _Time.y * float2(0.0015, 0.0008)).r * 0.70;
                cloudNoise += tex2D(_CloudTex, cloudUv * 0.28 - _Time.y * float2(0.0010, 0.0005)).r * 0.22;
                cloudNoise += tex2D(_CloudTex, cloudUv * 0.45 + _Time.y * float2(0.0004, 0.0012)).r * 0.08;
                float clouds = smoothstep(0.72, 0.92, cloudNoise) * saturate(direction.y * 1.8);
                sky = lerp(sky, sky * 0.72 + 0.17, clouds * lerp(0.20, 0.52, _Daylight));
                return half4(sky, 1.0);
            }
            ENDHLSL
        }
    }
}
