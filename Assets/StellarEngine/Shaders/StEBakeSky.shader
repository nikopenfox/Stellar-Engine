// 空光ライトマップのベイク専用の空。StESkyLightmapBaker が、ベイクする時刻の StE の空を写したキューブマップをそのまま出す
// (ライトマッパーが、スクリプトで値を変えた空のマテリアルを拾わず、前の時刻の空で焼くことがあるため)
Shader "Hidden/StellarEngine/BakeSky"
{
    Properties
    {
        [NoScaleOffset] _Tex ("Cubemap (線形 HDR)", Cube) = "black" {}
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off
        ZWrite Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            samplerCUBE _Tex;

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 dir : TEXCOORD0;
            };

            v2f vert (float4 vertex : POSITION)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(vertex);
                o.dir = vertex.xyz;
                return o;
            }

            float4 frag (v2f i) : SV_Target
            {
                return float4(texCUBElod(_Tex, float4(i.dir, 0)).rgb, 1.0);
            }
            ENDCG
        }
    }
}
