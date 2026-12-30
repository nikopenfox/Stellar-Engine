Shader "Custom/CelestialRenderer_New"
{
    Properties
    {
        _Color ("Main Color", Color) = (1,1,1,1)
        _localAmbientLight ("Local Ambient Light", Color) = (0,0,0,0)
        _MainTex ("Texture", 2D) = "white" {}
        _customDepthMul ("customDepthMul", Float) = 0.0001
        _orderedDepth ("OrderedDepth", Float) = 0 //1 最近傍・0 最遠・0 なら従来の深度
        _orderedDepthAtmOffset ("OrderedDepthAtmOffset", Float) = 0 //大気パスを本体より手前にする幅
        _brightness ("Brightness", Float) = 1.0
        _brightness2 ("Brightness2", Float) = 1.0
        _surfaceB ("Surface Brightness", Float) = 1.0
        _lightColor ("Light Color", Color) = (1,1,1,1)
        _lightVector ("Light Vector", Vector) = (0,0,0) //このシェーダーでは未使用

        //複数光源(StarSystemManager.MAX_LIGHT_SOURCE と数を揃える)
        //Intensity：明度 L* / 100(第一光源は 1)
        _lightCount ("Light Count", Float) = 1
        _lightVector0 ("Light Vector 0", Vector) = (1,0,0,0)
        _lightVector1 ("Light Vector 1", Vector) = (0,0,0,0)
        _lightVector2 ("Light Vector 2", Vector) = (0,0,0,0)
        _lightVector3 ("Light Vector 3", Vector) = (0,0,0,0)
        _lightColor0 ("Light Color 0", Color) = (1,1,1,1)
        _lightColor1 ("Light Color 1", Color) = (1,1,1,1)
        _lightColor2 ("Light Color 2", Color) = (1,1,1,1)
        _lightColor3 ("Light Color 3", Color) = (1,1,1,1)
        _lightIntensity0 ("Light Intensity 0", Float) = 1
        _lightIntensity1 ("Light Intensity 1", Float) = 0
        _lightIntensity2 ("Light Intensity 2", Float) = 0
        _lightIntensity3 ("Light Intensity 3", Float) = 0
        _hapke ("Hapke", Float) = 0
        _oppFrac ("Opposition Frac", Float) = 1

        //大気(StarSystemManager が PlanetData.atmosphere を設定した天体だけ MaterialPropertyBlock で渡す)
        _AtmEnable ("Atmosphere Enable", Float) = 0 //1 なら大気を描き、地表を大気で減衰させる
        _AtmTop ("Atmosphere Top", Float) = 1.01 //惑星半径に対する大気の上端の半径の比
        _AtmBrightness ("Atmosphere Brightness", Float) = 1 //StarSystemManager の planetAtmBrightness
        _AtmLUT ("AtmosphereLUT", 2D) = "black" {}
        _ZenithOpticalDepth ("ZenithOpticalDepth(RGB)", Vector) = (0.06, 0.12, 0.25, 0)
        _ScaleHeight ("ScaleHeight(km)", Float) = 8
        _PlanetRadius ("PlanetRadius(km)", Float) = 6371
        _MieRatio ("MieRatio", Range(0, 1)) = 0.1
        _MieG ("MieG", Range(0, 0.99)) = 0.76
        _Density ("Density", Float) = 1
        _AbsorbLayerCount ("Absorb Layer Count", Float) = 0
        _AbsorbShell0 ("Absorb Shell 0", Vector) = (0,1,0,0)
        _AbsorbShell1 ("Absorb Shell 1", Vector) = (0,1,0,0)
        _AbsorbShell2 ("Absorb Shell 2", Vector) = (0,1,0,0)
        _AbsorbShell3 ("Absorb Shell 3", Vector) = (0,1,0,0)
        _AbsorbTau0 ("Absorb Tau 0", Vector) = (0,0,0,0)
        _AbsorbTau1 ("Absorb Tau 1", Vector) = (0,0,0,0)
        _AbsorbTau2 ("Absorb Tau 2", Vector) = (0,0,0,0)
        _AbsorbTau3 ("Absorb Tau 3", Vector) = (0,0,0,0)
        _LayerScatterOn ("Layer Scatter On", Float) = 0 //惑星ごとに違うのでキーワードではなく値で切り替える
        _ScatterBrightness ("Scatter Brightness", Float) = 1
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)
    }
    SubShader
    {
        Tags { "Queue" = "AlphaTest+60" "RenderType"="Opaque" }

        CGINCLUDE
            #include "UnityCG.cginc"

            #define MAX_LIGHT_SOURCE 4
            #define STE_ATM_DYNAMIC_SCATTER

            float _lightCount;
            float4 _lightVector0, _lightVector1, _lightVector2, _lightVector3;
            fixed4 _lightColor0, _lightColor1, _lightColor2, _lightColor3;
            float _lightIntensity0, _lightIntensity1, _lightIntensity2, _lightIntensity3;

            //使わない光源なら false
            bool GetLightSource(int k, out float3 lightDir, out float3 lightCol)
            {
                float4 v = _lightVector0;
                float4 c = _lightColor0;
                float s = _lightIntensity0;
                if (k == 1) { v = _lightVector1; c = _lightColor1; s = _lightIntensity1; }
                else if (k == 2) { v = _lightVector2; c = _lightColor2; s = _lightIntensity2; }
                else if (k == 3) { v = _lightVector3; c = _lightColor3; s = _lightIntensity3; }

                lightDir = float3(0, 0, 1);
                lightCol = 0;
                if (k >= _lightCount || s <= 0 || dot(v.xyz, v.xyz) <= 0) { return false; }

                lightDir = normalize(v.xyz);
                lightCol = c.rgb * s;
                return true;
            }

            //StEAtmosphereCommon.cginc が使う光源
            bool StE_GetAtmLight(int k, out float3 lightDir, out float3 lightCol, out float intensity)
            {
                intensity = 1.0;
                return GetLightSource(k, lightDir, lightCol);
            }

            #include "../sky/StEAtmosphereCommon.cginc"

            float _AtmEnable;
            float _AtmTop;
            float _AtmBrightness;

            //ワールドの惑星の半径 radiusW が大気の惑星半径 X に対応する
            //遠いと桁落ちするので、視線上で大気の上端の手前まで観測者をずらす(大気の外は真空なので結果は変わらない)
            void StE_PlanetObserver(float3 dir, float3 center, float radiusW, out float3 up, out float h0)
            {
                float H, X, density;
                float3 tauZ;
                StE_AtmBasics(H, X, tauZ, density);

                float3 p = (_WorldSpaceCameraPos - center) / max(radiusW, 1e-6) * X;
                float rTop = X * max(_AtmTop, 1.0);
                float tShift = max(0.0, -dot(p, dir) - rTop);
                p += dir * tShift;

                float r = max(length(p), 1e-3);
                up = p / r;
                h0 = max(r - X, 0.0);
            }
        ENDCG

        Pass
        {
        Tags { "LightMode" = "Always" }
        Blend SrcAlpha One
        ZTest LEqual
        ZWrite On
        Stencil { Ref 64 WriteMask 64 Comp Always Pass Replace } //ビット 64 は塵円盤用の印(今は使わない)

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fwdadd
            #pragma target 3.0

            #include "StEObserver.cginc"

            float _customDepthMul;
            float _orderedDepth;
            float _brightness;
            float _brightness2;
            float _surfaceB;
            float _hapke;
            float _oppFrac;
            fixed4 _lightColor;
            fixed4 _localAmbientLight;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float2 uv : TEXCOORD0;
                float4 vertex : SV_POSITION;
                float3 worldNormal : TEXCOORD1;
                float3 worldPos : TEXCOORD2;
                float3 worldViewDir : TEXCOORD3;
            };

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            //X の w = 1 で有効(未設定ならメッシュの UV)
            float4 _BodyFrameX, _BodyFrameY, _BodyFrameZ;

            v2f vert (appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);

                float3 worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.worldPos = worldPos;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldViewDir = normalize(UnityWorldSpaceViewDir(worldPos));
                return o;
            }

            fixed4 frag (v2f i, out float outDepth : SV_Depth) : SV_Target
            {
                //地平線より下は深度も書かない(後から描く空の地面・奥の天体を隠さない)
                float hMask = StE_HorizonMask(i.worldPos - _WorldSpaceCameraPos);
                clip(hMask - 1e-3);
                float3 normal = normalize(i.worldNormal);
                float ndotv = saturate(dot(normal, i.worldViewDir));

                //大気：地表の点の向き n と、観測者から地表への視線の透過率
                float3 center = mul(unity_ObjectToWorld, float4(0, 0, 0, 1)).xyz;
                float3 toSurf = i.worldPos - center;
                float radiusW = length(toSurf);
                float3 n = toSurf / max(radiusW, 1e-6);
                bool isAtm = _AtmEnable > 0.5;
                float3 viewTrans = 1.0;
                if (isAtm)
                {
                    float3 dir = normalize(i.worldPos - _WorldSpaceCameraPos);
                    float3 up;
                    float h0;
                    StE_PlanetObserver(dir, center, radiusW, up, h0);
                    viewTrans = StE_GroundViewTransmittance(dir, up, h0, n);
                }

                //大気があれば光源側の透過率を掛ける
                float3 diffuse = 0;
                float3 opposition = 0;

                [unroll]
                for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
                {
                    float3 lightDir;
                    float3 lightCol;
                    if (!GetLightSource(k, lightDir, lightCol)) { continue; }

                    if (isAtm) { lightCol *= StE_GroundSunTransmittance(n, lightDir); }

                    float ndotl = max(0, dot(normal, lightDir));
                    float ldotv = saturate(dot(lightDir, i.worldViewDir));

                    //1 つの光源の計算が壊れても、ほかの光源の寄与ごと画素が潰れないように
                    diffuse += StE_Finite(lightCol * (_brightness + _hapke * 1.2) *
                                    lerp(saturate(ndotl), saturate((ndotl / (ndotl + ndotv + 0.2))), _hapke ));

                    opposition += StE_Finite(lightCol * _hapke * _hapke * _oppFrac * min(ndotl * 100, pow(ldotv, 10)));
                }

                diffuse *= _lightColor.rgb;

                fixed4 col;
                if (_BodyFrameX.w > 0.5)
                {
                    //空の地表(StEAtmosphere の GroundUV)と同じ正距円筒図法(中心が緯度 0・経度 0、右が東)
                    float3 b = float3(dot(_BodyFrameX.xyz, n), dot(_BodyFrameY.xyz, n), dot(_BodyFrameZ.xyz, n));
                    float2 uvB = float2(atan2(-b.x, b.z) / UNITY_TWO_PI + 0.5, asin(clamp(b.y, -1.0, 1.0)) / UNITY_PI + 0.5);
                    //経度 ±180° の継ぎ目は、ずらした u との小さい方の勾配を使う
                    float2 dx = ddx(uvB), dy = ddy(uvB);
                    float2 uvS = float2(frac(uvB.x + 0.5), uvB.y);
                    float2 dxS = ddx(uvS), dyS = ddy(uvS);
                    if (dot(dxS, dxS) + dot(dyS, dyS) < dot(dx, dx) + dot(dy, dy)) { dx = dxS; dy = dyS; }
                    col = tex2Dgrad(_MainTex, uvB, dx, dy);
                }
                else
                {
                    col = tex2D(_MainTex, i.uv);
                }
                float3 rgb = (diffuse + opposition) * col.rgb * _Color.rgb * _surfaceB * _brightness2 * viewTrans;
                float4 tex = float4(rgb, 1.0) + _localAmbientLight;
                outDepth = _orderedDepth > 0 ? _orderedDepth
                                                : i.vertex.z / i.vertex.w * _customDepthMul;
                //Blend SrcAlpha One なので、アルファを掛けた色に掛けてアルファを 1 にする(合成の結果は同じ)
                return float4(StE_ObserverOutput(tex.rgb * tex.a) * hMask, 1.0);
            }
            ENDCG
        }

        //裏側の面(Cull Front)だけを描き 1 画素に 1 回だけ足す。視線は解析的に大気・地面と交差させる
        //深度は本体より少し手前(自分の地表には隠されず、手前の天体には隠される)
        Pass
        {
        Tags { "LightMode" = "Always" "RenderType"="Transparent" }
        Blend SrcAlpha One
        ZTest LEqual
        Cull Front
        ZWrite Off
        Stencil { Ref 128 WriteMask 128 Comp Always Pass Replace } //ビット 128 は塵円盤用の印(今は使わない)

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0

            #include "StEObserver.cginc"

            //空の輝度の単位 F / (4π) を地表のパスの単位 F / π に揃えるため 1/4 倍する
            #define ATM_RADIANCE_UNIT 0.25

            float _customDepthMul;
            float _orderedDepth;
            float _orderedDepthAtmOffset;
            float _brightness;
            float _brightness2;
            float _surfaceB;
            fixed4 _lightColor;
            fixed4 _Color;

            struct appdata
            {
                float4 vertex : POSITION;
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float3 center : TEXCOORD1;
                float radiusW : TEXCOORD2; //ワールド
            };

            v2f vert (appdata v)
            {
                v2f o;
                float3 center = mul(unity_ObjectToWorld, float4(0, 0, 0, 1)).xyz;
                float3 surf = mul(unity_ObjectToWorld, v.vertex).xyz;
                float4 top = float4(v.vertex.xyz * max(_AtmTop, 1.0), 1.0);
                //頂点はカメラからの向きを変えずに惑星の中心までの距離に置き直す(裏側の面が Far の外に出て切られるため)
                //フラグメントは向きだけを使い深度も自分で出すので、描く範囲・結果は変わらない
                float3 cam = _WorldSpaceCameraPos;
                float3 wp = mul(unity_ObjectToWorld, top).xyz;
                float3 toV = wp - cam;
                float dist = max(length(center - cam), 1e-3);
                wp = cam + toV * (dist / max(length(toV), 1e-20));
                o.vertex = mul(UNITY_MATRIX_VP, float4(wp, 1.0));
                o.worldPos = wp;
                o.center = center;
                o.radiusW = length(surf - center);

                //大気のない天体は頂点を 1 点にまとめて描かない
                if (_AtmEnable < 0.5) { o.vertex = float4(0, 0, 0, 1); }
                return o;
            }

            fixed4 frag (v2f i, out float outDepth : SV_Depth) : SV_Target
            {
                float3 dir = normalize(i.worldPos - _WorldSpaceCameraPos);
                float hMask = StE_HorizonMask(dir); //地平線より下は描かない
                clip(hMask - 1e-3);
                float3 up;
                float h0;
                StE_PlanetObserver(dir, i.center, i.radiusW, up, h0);

                float3 col = StE_AtmRadiance(dir, up, h0) * ATM_RADIANCE_UNIT * _AtmBrightness;
                col *= _lightColor.rgb * _brightness * _Color.rgb * _surfaceB * _brightness2;

                //隣の天体の深度との間に収める
                outDepth = _orderedDepth > 0 ? _orderedDepth + _orderedDepthAtmOffset
                                             : i.vertex.z / i.vertex.w * _customDepthMul;
                //Blend SrcAlpha One なので、アルファを 1 にする
                return float4(StE_ObserverOutput(col) * hMask, 1.0);
            }
            ENDCG
        }
    }
}
