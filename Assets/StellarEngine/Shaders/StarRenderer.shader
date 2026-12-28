Shader "Custom/SunRenderer"
{

    Properties 
    {

        _Color ("Main Color", Color) = (1,1,1,1)
        _MainTex("Texture", 2D) = "white" {}
        _customDepthMul("CustomDepth", float) = 0.001
        _orderedDepth("OrderedDepth", float) = 0 //Render-order depth value (1: nearest, 0: farthest). 0 = legacy depth. Set by StarSystemManager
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
        Stencil { Ref 64 WriteMask 64 Comp Always Pass Replace } //塵円盤(StEDisk.shader)が円盤の背後の天体を透過率で暗くするための印(DISK_STENCIL_BIT)
        //Cull Off

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            // make fog work

            #include "UnityCG.cginc"
            #include "AutoLight.cginc"
            #include "StEObserver.cginc" //観測者の見え方(感度・プルキンエ現象・白への飽和・明るさの上限)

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
                // apply fog
                fixed3 rgb = col.rgb * _Color.rgb * (_emissive.rgb * _intensity);
                float4 tex = float4(StE_ObserverOutput(rgb) * hMask, 1.0);
                //If render order is set, use the render-order depth value for the whole body
                outDepth = _orderedDepth > 0 ? _orderedDepth
                                                : i.vertex.z / i.vertex.w * _customDepthMul;
                return tex;
            }
            ENDCG
        }
    }
}
