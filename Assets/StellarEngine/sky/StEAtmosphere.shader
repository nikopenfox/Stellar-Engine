Shader "StellarEngine/StEAtmosphere"
{
    //地上から見た空(スカイボックス)。大気の計算は StEAtmosphereCommon.cginc
    //詳細: docs/atmosphere.md 空の色の全体
    Properties
    {
        _AtmLUT ("AtmosphereLUT", 2D) = "black" {} //AtmosphereLUTBaker で作る
        _ZenithOpticalDepth ("ZenithOpticalDepth(RGB)", Vector) = (0.06, 0.12, 0.25, 0) //焼き込みと揃える
        _ScaleHeight ("ScaleHeight(km)", Float) = 8 //焼き込みと揃える
        _PlanetRadius ("PlanetRadius(km)", Float) = 6371 //焼き込みと揃える
        _MieRatio ("MieRatio", Range(0, 1)) = 0.1 //焼き込みと揃える
        _MieG ("MieG", Range(0, 0.99)) = 0.76 //焼き込みと揃える
        _Density ("Density", Float) = 1 //StarSystemManager の atmOpacity
        _SeaLevelY ("SeaLevelY(Unity)", Float) = 0
        _AltitudeScale ("AltitudeScale(m/Unity)", Float) = 1
        [Toggle] _UseObserverY ("UseObserverY", Float) = 0 //0 ならカメラの y
        _ObserverY ("ObserverY(Unity)", Float) = 0 //天球 cSphere のワールドの y
        _Exposure ("Exposure", Float) = 1
        _Brightness ("Brightness", Float) = 1 //StarSystemManager が設定する

        //複数光源(StarSystemManager.MAX_LIGHT_SOURCE と数を揃える)。Intensity は大気上端の放射照度の構成比
        //色の名前を _LightColor0 にしないこと(描画時に Light の色に上書きされ、赤化が二重にかかる)
        _LightCount ("Light Count", Float) = 1
        _LightVector0 ("Light Vector 0", Vector) = (0,1,0,0)
        _LightVector1 ("Light Vector 1", Vector) = (0,1,0,0)
        _LightVector2 ("Light Vector 2", Vector) = (0,1,0,0)
        _LightVector3 ("Light Vector 3", Vector) = (0,1,0,0)
        _SkyLightColor0 ("Sky Light Color 0", Color) = (1,1,1,1)
        _SkyLightColor1 ("Sky Light Color 1", Color) = (1,1,1,1)
        _SkyLightColor2 ("Sky Light Color 2", Color) = (1,1,1,1)
        _SkyLightColor3 ("Sky Light Color 3", Color) = (1,1,1,1)
        _LightIntensity0 ("Light Intensity 0", Float) = 1
        _LightIntensity1 ("Light Intensity 1", Float) = 0
        _LightIntensity2 ("Light Intensity 2", Float) = 0
        _LightIntensity3 ("Light Intensity 3", Float) = 0

        //吸収層(StarSystemManager.MAX_ABSORB_LAYER と数を揃える)
        //Shell：x 下端・y 上端・z 下側の縁・w 上側の縁(km、海抜 0 基準)。Tau：rgb 鉛直方向の光学的厚さ
        _AbsorbLayerCount ("Absorb Layer Count", Float) = 0
        _AbsorbShell0 ("Absorb Shell 0", Vector) = (0,1,0,0)
        _AbsorbShell1 ("Absorb Shell 1", Vector) = (0,1,0,0)
        _AbsorbShell2 ("Absorb Shell 2", Vector) = (0,1,0,0)
        _AbsorbShell3 ("Absorb Shell 3", Vector) = (0,1,0,0)
        _AbsorbTau0 ("Absorb Tau 0", Vector) = (0,0,0,0)
        _AbsorbTau1 ("Absorb Tau 1", Vector) = (0,0,0,0)
        _AbsorbTau2 ("Absorb Tau 2", Vector) = (0,0,0,0)
        _AbsorbTau3 ("Absorb Tau 3", Vector) = (0,0,0,0)

        //消散層の散乱(StarSystemManager.isUseLayerScatter と揃える)。Scatter：rgb ω・a g
        [Toggle(_LAYER_SCATTER)] _LayerScatter ("Layer Scatter", Float) = 0
        //調査用。Mode 1 無限大・NaN・Mode 2 負の値(色の意味は StEAtmosphereCommon.cginc の STE_DEBUG_MARK)
        [Toggle(_STE_DEBUG)] _DebugView ("Debug View", Float) = 0
        [Enum(NonFinite,1,Negative,2)] _DebugMode ("Debug Mode", Float) = 1
        _ScatterBrightness ("Scatter Brightness", Float) = 1 //物理モードの LUT の明るさに揃える
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)

        //StarSystemManager が観測者の天体の PlanetData.groundTex から設定する
        //正距円筒図法(中心が緯度 0・経度 0、右が東)。Wrap Mode は U を Repeat にする
        _SurfaceType ("Surface Type (0 Solid / 1 Pressure / 2 Optical Depth)", Float) = 0 //StarSystemManager が設定する
        [MaterialToggle] _GroundEnable ("Ground Enable", Float) = 0 //0 なら描かない
        [NoScaleOffset] _GroundTex ("Ground Texture (Equirectangular)", 2D) = "black" {}
        _GroundLatLon ("Ground Lat/Lon (deg)", Vector) = (0,0,0,0) //x 緯度・y 経度・z 観測者の回転の水平方向
        _GroundBrightness ("Ground Brightness", Float) = 1 //仮の陰影用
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
            #pragma shader_feature_local _LAYER_SCATTER
            #pragma shader_feature_local _STE_DEBUG

            #include "UnityCG.cginc"
            #include "../Shaders/StEObserver.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 viewDir : TEXCOORD0; //ワールド
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float _SeaLevelY;
            float _AltitudeScale;
            float _UseObserverY;
            float _ObserverY;
            float _Exposure;
            float _Brightness;

            float _LightCount;
            float4 _LightVector0, _LightVector1, _LightVector2, _LightVector3;
            float4 _SkyLightColor0, _SkyLightColor1, _SkyLightColor2, _SkyLightColor3;
            float _LightIntensity0, _LightIntensity1, _LightIntensity2, _LightIntensity3;

            //使わない光源なら false(StEAtmosphereCommon.cginc から呼ばれる)
            bool StE_GetAtmLight(int k, out float3 lightDir, out float3 lightCol, out float intensity)
            {
                float4 v = _LightVector0;
                lightCol = _SkyLightColor0.rgb;
                intensity = _LightIntensity0;
                if (k == 1) { v = _LightVector1; lightCol = _SkyLightColor1.rgb; intensity = _LightIntensity1; }
                else if (k == 2) { v = _LightVector2; lightCol = _SkyLightColor2.rgb; intensity = _LightIntensity2; }
                else if (k == 3) { v = _LightVector3; lightCol = _SkyLightColor3.rgb; intensity = _LightIntensity3; }

                lightDir = float3(0, 1, 0);
                if (k >= _LightCount || intensity <= 0 || dot(v.xyz, v.xyz) <= 0) { return false; }

                lightDir = normalize(v.xyz);
                return true;
            }

            #include "StEAtmosphereCommon.cginc"

            float _GroundEnable;
            float _DebugMode; //_STE_DEBUG のときだけ使う
            sampler2D _GroundTex;
            float4 _GroundLatLon;
            float _GroundBrightness;

            /// up = (0,1,0)・H 単位。当たらない視線は地平線の接点の向き(画素の間で連続にする)
            float3 GroundHitNormal(float3 dir, float h0, float X, out bool isHit)
            {
                float mu = dir.y;
                float rObs = X + h0;
                float tHit = StE_GroundHitDistance(X, h0, mu);
                isHit = tHit >= 0;
                //画素の間で連続にして、テクスチャの勾配を分岐の外で求めるため
                float t = isHit ? tHit : max(-rObs * mu, 0.0);
                return normalize(float3(0, rObs, 0) + dir * t);
            }

            /// 北はワールドの -z(詳細: docs/atmosphere.md 地表の UV)
            float2 GroundUV(float3 n)
            {
                float2 latLon = radians(_GroundLatLon.xy);
                float sinP, cosP, sinL, cosL;
                sincos(latLon.x, sinP, cosP);
                sincos(latLon.y, sinL, cosL);

                //天球はこの逆に回っている(StarSystemManager の obs_rotation)
                float sinH, cosH;
                sincos(radians(_GroundLatLon.z), sinH, cosH);
                n = float3(n.x * cosH + n.z * sinH, n.y, -n.x * sinH + n.z * cosH);

                //Rx(90° - φ)
                float y1 = n.y * sinP - n.z * cosP;
                float z1 = n.y * cosP + n.z * sinP;
                //Ry(-λ)
                float3 b = float3(n.x * cosL - z1 * sinL, y1, n.x * sinL + z1 * cosL);

                float lat = asin(clamp(b.y, -1.0, 1.0));
                float lon = atan2(-b.x, b.z);
                return float2(lon / UNITY_TWO_PI + 0.5, lat / UNITY_PI + 0.5);
            }

            /// 仮の陰影・単位は空と同じ(放射照度 F の 1/(4π))。視線側の透過率を掛けた値を返す
            float3 GroundRadiance(float3 n, float3 dir, float h0, float3 albedo)
            {
                float3 irradiance = 0;
                [unroll]
                for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
                {
                    float3 lightDir;
                    float3 lightCol;
                    float intensity;
                    if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { continue; }

                    float ndotl = dot(n, lightDir);
                    if (ndotl <= 0) { continue; }
                    irradiance += StE_Finite(lightCol * intensity * ndotl * StE_GroundSunTransmittance(n, lightDir));
                }
                float3 viewTrans = StE_GroundViewTransmittance(dir, float3(0, 1, 0), h0, n);
                return StE_Finite(albedo * irradiance * viewTrans * 4.0 * _GroundBrightness);
            }

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.viewDir = -WorldSpaceViewDir(v.vertex);
                return o;
            }

            float4 frag (v2f i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                float3 dir = normalize(i.viewDir);

                //X は底の半径・Xref - X が基準面から底までの深さ
                float H, X, density;
                float3 tauZ;
                StE_AtmBasics(H, X, tauZ, density);
                float floorH = max(_PlanetRadius, 1.0) / H - X;

                //固体表面なら海抜 0 より下は海抜 0、それ以外は底まで大気の中
                //高さは天球の y で決める(シーンビュー・ベイクでもプレイモードと同じ空になる)
                float obsY = _UseObserverY > 0.5 ? _ObserverY : _WorldSpaceCameraPos.y;
                float alt = (obsY - _SeaLevelY) * _AltitudeScale * 0.001 / H;
                float h0 = max(0.0, alt + floorH);

                float3 col = StE_AtmRadiance(dir, float3(0, 1, 0), h0);

                //経度 ±180° の継ぎ目は小さい方の勾配を使う・勾配は分岐の外で求める(分岐の中の ddx・ddy は不定)
                //固体表面のない天体は地表を描かない(黒ではなく大気の散乱光だけになる)
                bool isGroundHit;
                float3 n = GroundHitNormal(dir, h0, X, isGroundHit);
                float2 uv = GroundUV(n);
                float2 uvDx = ddx(uv);
                float2 uvDy = ddy(uv);
                float uSeam = frac(uv.x + 0.5);
                float uSeamDx = ddx(uSeam);
                float uSeamDy = ddy(uSeam);
                uvDx.x = abs(uSeamDx) < abs(uvDx.x) ? uSeamDx : uvDx.x;
                uvDy.x = abs(uSeamDy) < abs(uvDy.x) ? uSeamDy : uvDy.x;
                if (_GroundEnable > 0.5 && _SurfaceType < 0.5 && isGroundHit)
                {
                    float3 albedo = tex2Dgrad(_GroundTex, uv, uvDx, uvDy).rgb;
                    col += GroundRadiance(n, dir, h0, albedo);
                }
#ifdef _STE_DEBUG
                //異常のない所は通常の色を暗くして出す
                {
                    uint f = g_StEDebugFlags >> (_DebugMode > 1.5 ? 8 : 0);
                    float3 dbg = 0;
                    if (f & 1u) { dbg += float3(1, 0, 0); } //Rayleigh の前半
                    if (f & 2u) { dbg += float3(0, 1, 0); } //Rayleigh の後半
                    if (f & 4u) { dbg += float3(0, 0, 1); } //太陽側の光学的厚さ
                    if (f & 8u) { dbg += float3(1, 1, 1); } //空の色
                    if (f & 16u) { dbg += float3(0, 1, 1); } //密度の比の c
                    if (f & 32u) { dbg += float3(1, 1, 0); } //視線の光学的厚さ
                    if (any(dbg > 0)) { return float4(saturate(dbg), 1.0); }
                    return float4(StE_ObserverSky(col * _Exposure * _Brightness) * 0.2, 1.0);
                }
#endif
                return float4(StE_ObserverSky(col * _Exposure * _Brightness), 1.0); //空は WhiteKnee の圧縮をしない
            }
            ENDCG
        }
    }
}
