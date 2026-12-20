Shader "StellarEngine/StEStarMap"
{
    Properties
    {
        _LightVector ("Light Vector", Vector) = (0,0,0)
        _BrightStars ("BrightStars", 2D) = "black" {}
        _MidStars ("MidStars", 2D) = "black" {}
        _DimStars ("DimStars", 2D) = "black" {}
        _colorVary ("ColorVary", Color) = (1,1,1,1)
        _brightness ("Brightness", float) = 1.0
        _atmOpacity ("Atmosphere Opacity", float) = 1.0
        //大気の透過率(StarSystemManager が MaterialPropertyBlock で設定。w = 0 なら減光しない)
        _StarAtm ("Star Atmosphere (X, h0, density, enable)", Vector) = (0,0,0,0)
        _StarTauZ ("Star Zenith Optical Depth", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue" = "Transparent-200" }
        LOD 100

        Blend SrcAlpha One
        ZWrite Off
        ZTest LEqual

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            // make fog work
            #pragma multi_compile_fog

            #include "UnityCG.cginc"
            #include "../Shaders/StEObserver.cginc" // observer: gain, Purkinje, white clip, output limit

            fixed _brightness;

            fixed brightMin;
            fixed midMin;
            fixed dimMin;

            fixed brightness_inter;

            fixed sl_b;
            fixed sl_m;
            fixed sl_d;

            fixed sa_b;
            fixed sa_m;
            fixed sa_d;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float2 uv1 : TEXCOORD0;
                float2 uv2 : TEXCOORD0;
                fixed3 worldViewDir : TEXCOORD2;
                UNITY_FOG_COORDS(1)
                float4 vertex : SV_POSITION;
            };

            fixed4 _LightVector;
            float4 _StarAtm; //x 地面(固体表面のない天体は見えない底)の半径 / H、y 観測者の高さ / H、z 密度、w 大気があれば1
            float4 _StarTauZ; //その面から天頂方向の光学的厚さ(RGB)

            //---- 大気の透過率(StEAtmosphereCommon.cginc の StE_Erfcx・ChapmanUp・ChapmanColumn・StE_GroundHitDistance と同じ式) ----
            float StarErfcx(float y)
            {
                return (1.0 + y * (1.2206704 + y * 0.5619321)) / (1.0 + y * (2.3612200 + y * (2.1489556 + y * 0.9959987)));
            }

            float StarChapmanUp(float x, float cosChi)
            {
                float s = sqrt(x);
                return 1.2533141 * s * StarErfcx(0.70710678 * s * cosChi);
            }

            //高さ h から天頂角の cos が mu の向きに大気の外までの空気の量(面の密度 × H を1とした値)
            float StarChapman(float X, float h, float mu)
            {
                if (mu >= 0) { return StarChapmanUp(X + h, mu) * exp(-h); }
                float x0 = max(sqrt(saturate(1.0 - mu * mu)) * (X + h), X);
                return 2.5066283 * sqrt(x0) * exp(min(X - x0, 80.0)) - StarChapmanUp(X + h, -mu) * exp(-h);
            }

            //視線の向き(鉛直方向との内積 mu)での星の光の透過率。地面・見えない底に当たる視線は0
            float3 StarTransmittance(float mu)
            {
                if (_StarAtm.w < 0.5) { return 1.0; }
                float X = max(_StarAtm.x, 1.0);
                float h0 = max(_StarAtm.y, 0.0);
                float rObs = X + h0;
                //地面に当たるか(StE_GroundHitDistance と同じ判定。rObs² - X² は h0 (2X + h0))
                if (mu < 0 && rObs * rObs * mu * mu >= h0 * (2.0 * X + h0)) { return 0.0; }
                float3 tau = max(_StarTauZ.rgb, 0.0) * max(_StarAtm.z, 0.0) * StarChapman(X, h0, mu);
                return exp(-min(tau, 80.0));
            }
            fixed4 _colorVary;
            sampler2D _BrightStars;
            float4 _BrightStars_ST;
            sampler2D _MidStars;
            float4 _MidStars_ST;
            sampler2D _DimStars;

            v2f vert (appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv1 = TRANSFORM_TEX(v.uv, _BrightStars);
                o.uv2 = TRANSFORM_TEX(v.uv, _MidStars);
                o.worldViewDir = UnityWorldSpaceViewDir(mul(unity_ObjectToWorld, v.vertex).xyz);
                UNITY_TRANSFER_FOG(o,o.vertex);
                return o;
            }

            fixed ilerp(fixed a, fixed b, fixed value)
            {
                return saturate((value - a) / (b - a));
            }

            fixed4 frag (v2f i, out float outDepth : SV_Depth) : SV_Target
            {
                // sample the texture
                fixed4 starB = tex2D(_BrightStars, i.uv1);
                fixed4 starM = tex2D(_MidStars, i.uv2);
                fixed4 starD = tex2D(_DimStars, i.uv2);

                //大気の透過率(地平線付近の減光・赤化と、地面・見えない底による遮蔽)
                //(以前の地平線付近を赤くする処理 saturate(abs(dot + 0.4)) は地平線の下で星を消さず、
                // 固体表面のない天体で明るいガスの上に赤い星が見えていたので、透過率に置き換えた)
                float3 skyDir = normalize(-(float3)i.worldViewDir);
                float3 starTrans = StarTransmittance(skyDir.y);

                //fixed attenuationLight = (normalize(i.worldViewDir), _LightVector);

                //attenuationLight = saturate(attenuationLight * attenuationLight);

                //fixed4 tex1 = fixed4(starB.rgb * _colorVary.rgb, starB.a * clamp(_brightness + 0.5, 0, 1));
                //fixed4 tex2 = fixed4(starM.rgb * _colorVary.rgb, starM.a * clamp(_brightness - 0.175, 0, 1));
                //fixed4 tex3 = fixed4(starD.rgb * _colorVary.rgb, starD.a * clamp(_brightness - 0.55, 0, 1));

                fixed t1b = (1 - ilerp(sa_b, sl_b, _brightness));
                fixed t2b = (1 - ilerp(sa_m, sl_m, _brightness));
                fixed t3b = (1 - ilerp(sa_d, sl_d, _brightness));

                fixed4 tex1 = saturate(fixed4(starB.rgb * _colorVary.rgb, starB.a * t1b * t1b));
                fixed4 tex2 = saturate(fixed4(starM.rgb * _colorVary.rgb, starM.a * t2b * t2b));
                fixed4 tex3 = saturate(fixed4(starD.rgb * _colorVary.rgb, starD.a * t3b * t3b));

                outDepth = 0;
                float4 res = (tex1 + tex2 + tex3) * float4(starTrans, 1.0);
                return float4(StE_ObserverOutput(res.rgb), res.a);
            }

            

            ENDCG
        }
    }
}
