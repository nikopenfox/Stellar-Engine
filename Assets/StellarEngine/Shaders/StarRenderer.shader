Shader "Custom/SunRenderer"
{

    Properties 
    {

        _Color ("Main Color", Color) = (1,1,1,1)
        _MainTex("Texture", 2D) = "white" {}
        _customDepthMul("CustomDepth", float) = 0.001
        _orderedDepth("OrderedDepth", float) = 0 //1 最近傍・0 最遠・0 なら従来の深度
        _emissive("EmissiveCol", Color) = (1,1,1,1)
        _intensity("Intensity", float) = 0.0
        }

    SubShader
    {
        Tags { "Queue"="AlphaTest+70" "RenderType"="Opaque" }

        Pass
        {
        Blend SrcAlpha One
        ZTest LEqual
        ZWrite On
        Stencil { Ref 64 WriteMask 64 Comp Always Pass Replace } //ビット 64 は塵円盤用の印(今は使わない)

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "UnityCG.cginc"
            #include "AutoLight.cginc"
            #include "StEObserver.cginc"

            fixed _customDepthMul;
            float _orderedDepth;
            fixed _intensity;
            fixed4 _color;
            fixed4 _emissive;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float2 uv : TEXCOORD0;
                UNITY_FOG_COORDS(1)
                float3 worldPos : TEXCOORD2;
                float4 vertex : SV_POSITION;
            };

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;

            v2f vert (appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                UNITY_TRANSFER_FOG(o,o.vertex);
                return o;
            }

            fixed4 frag (v2f i, out float outDepth : SV_Depth) : SV_Target
            {
                //地平線より下は描かない(深度も書かない)
                float hMask = StE_HorizonMask(i.worldPos - _WorldSpaceCameraPos);
                clip(hMask - 1e-3);
                fixed4 col = tex2D(_MainTex, i.uv);
                fixed3 rgb = col.rgb * _Color.rgb * (_emissive.rgb * _intensity);
                float4 tex = float4(StE_ObserverOutput(rgb) * hMask, 1.0);
                outDepth = _orderedDepth > 0 ? _orderedDepth
                                                : i.vertex.z / i.vertex.w * _customDepthMul;
                return tex;
            }
            ENDCG
        }
    }
}
