Shader "StellarEngine/StECloud"
{
    //地上から見た雲。惑星を囲む、高さが一定の範囲にある球殻(下端〜上端 km、海抜0基準)に視線を当てて描く
    //メッシュは天球(cSphere)の子の内向きの球で、フラグメントは視線の向きだけを使う(スカイボックスと同じ作り)
    //大気・吸収層・光源・観測者の高さ・明るさは StarSystemManager が空のマテリアルの値を MaterialPropertyBlock で写す(空と同じ大気・露出)
    //・密度：高さ方向は smoothstep(下端, 下端 + 下側の縁, h) × (1 - smoothstep(上端 - 上側の縁, 上端, h))、
    //        水平方向は雲マップの A を smoothstep(1 - 被覆率, 1 - 被覆率 + 境界の幅, A) で雲の輪郭にする
    //        消散係数は 鉛直の光学的厚さ / 実効の厚さ(厚さ - (下側の縁 + 上側の縁) / 2。高さ方向の分布の積分)で、鉛直の合計が光学的厚さになる
    //・2D(キーワードなし)：視線が殻を通る区間の長さ × 平均の消散係数 で光学的厚さを決め、雲マップは殻の中央の高さで 1 回だけ読む
    //・ボリューメトリック(_CLOUD_VOLUME)：視線が殻を通る区間を _CloudSteps(2〜CLOUD_MAX_STEPS)個に等分して積分する。
    //    高さ方向の分布は smoothstep の積分の閉じた式(CloudProfileIntegral)で、小区間の両端の高さの間を正確に平均する
    //    (点で読むと縁の当たり外れで段ができ、縞に見えるため。視線の最も低い点をまたぐ小区間は 2 つに分ける)。雲マップは小区間の中央で読む
    //    光源側の雲の光学的厚さは、雲マップの値 × 上端までの分布の積分 / cos(光源の天頂角) で近似する(光源側のレイマーチはしない)
    //・光：Σ光源 色 × 強さ × 太陽側の大気の透過率(代表点の高さでの Chapman + 吸収層。影の境目より下は影) × 位相関数 × 雲の中の透過率
    //    位相関数は Henyey-Greenstein(g)と等方散乱を混ぜたもの(多重散乱の近似)。光源側の雲の τ は (1 - ω g) 倍に縮める
    //    環境光(_CloudAmbient。StarSystemManager が空の明るさの見積もりから求める)を足す。雲の下側ほど弱くする
    //・視線側：観測者から代表点までの大気の透過率を色と不透明度に掛け、遠い雲を空のかすみに溶かす
    //・合成は乗算済みアルファ(Blend One OneMinusSrcAlpha)。深度は _CloudDepth(天体より手前、遠くの地上のオブジェクトより奥)
    Properties
    {
        [Toggle(_CLOUD_VOLUME)] _CloudVolume ("Volumetric", Float) = 1 //StarSystemManager の cloudMode が設定する
        _CloudSteps ("Steps", Range(2, 10)) = 4 //ボリューメトリック雲のサンプル数(StarSystemManager の cloudSteps)
        _CloudMap ("Cloud Map (A)", 2D) = "white" {} //タイル状。A が雲の濃さ。Wrap Mode は Repeat
        _CloudShape ("Shape (bottom, top, softBottom, softTop km)", Vector) = (1.5, 4, 0.3, 1)
        _CloudCover ("Cover (coverage, edge, tau, tile km)", Vector) = (0.5, 0.2, 20, 40)
        _CloudScatter ("Scatter (albedo rgb, g)", Vector) = (0.99, 0.99, 0.99, 0.8)
        _CloudLight ("Light (isotropic, ambient, maxDist km, -)", Vector) = (0.3, 1, 200, 0)
        _CloudWind ("Wind (offset x, z km, velocity x, z km/s)", Vector) = (0, 0, 0, 0)
        _CloudWindTime ("Wind Time", Float) = 0 //_CloudWind のずれを求めたときの _Time.y
        _CloudAmbient ("Ambient", Vector) = (0, 0, 0, 0)
        _CloudFade ("Fade", Float) = 1 //ジャンプで大気の外に出るときに弱める
        _CloudBrightness ("Cloud Brightness", Float) = 1 //空の明るさに対する倍率
        _CloudDepth ("Depth", Float) = 0 //出力する深度(1 が最近傍、0 が最遠)。0 ならメッシュの深度

        //以下は StarSystemManager が空のマテリアルから写す(StEAtmosphere と同じ意味)
        _ZenithOpticalDepth ("ZenithOpticalDepth(RGB)", Vector) = (0.06, 0.12, 0.25, 0)
        _ScaleHeight ("ScaleHeight(km)", Float) = 8
        _PlanetRadius ("PlanetRadius(km)", Float) = 6371
        _MieRatio ("MieRatio", Range(0, 1)) = 0.1
        _MieG ("MieG", Range(0, 0.99)) = 0.76
        _Density ("Density", Float) = 1
        _SurfaceType ("Surface Type", Float) = 0
        _SeaLevelY ("SeaLevelY(Unity)", Float) = 0
        _AltitudeScale ("AltitudeScale(m/Unity)", Float) = 1
        [Toggle] _UseObserverY ("UseObserverY", Float) = 0
        _ObserverY ("ObserverY(Unity)", Float) = 0
        _Brightness ("Brightness", Float) = 1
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
        _AbsorbLayerCount ("Absorb Layer Count", Float) = 0
        _AbsorbShell0 ("Absorb Shell 0", Vector) = (0,1,0,0)
        _AbsorbShell1 ("Absorb Shell 1", Vector) = (0,1,0,0)
        _AbsorbShell2 ("Absorb Shell 2", Vector) = (0,1,0,0)
        _AbsorbShell3 ("Absorb Shell 3", Vector) = (0,1,0,0)
        _AbsorbTau0 ("Absorb Tau 0", Vector) = (0,0,0,0)
        _AbsorbTau1 ("Absorb Tau 1", Vector) = (0,0,0,0)
        _AbsorbTau2 ("Absorb Tau 2", Vector) = (0,0,0,0)
        _AbsorbTau3 ("Absorb Tau 3", Vector) = (0,0,0,0)
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)
        _LayerScatterOn ("Layer Scatter On", Float) = 0 //消散層の透過率の縮め方を空と揃える
    }
    SubShader
    {
        //天体(2510〜)・塵円盤(Transparent-350)・光点(Transparent-300)の後に描き、雲で隠す
        Tags { "Queue"="Transparent-250" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Front //内向きの球(内側から見る)
        ZWrite Off
        ZTest LEqual
        Blend One OneMinusSrcAlpha //乗算済みアルファ

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            //実行中に StarSystemManager がキーワードを切り替えるので、使っていないバリアントもビルドに残す(shader_feature だと削られる)
            #pragma multi_compile_local __ _CLOUD_VOLUME

            #include "UnityCG.cginc"
            #include "../Shaders/StEObserver.cginc" //観測者の見え方

            #define CLOUD_MAX_STEPS 10 //サンプル数の上限(StarSystemManager.CLOUD_STEPS_MAX と揃える)
            #define CLOUD_SHADOW_SOFT 0.05 //惑星の影の境目をぼかす幅(H 単位)
            #define CLOUD_MIN_COS_SUN 0.1 //光源側の雲の光学的厚さの見積もりで、cos(光源の天頂角)の下限
            #define CLOUD_MIN_TRANS 0.005 //雲の透過率がこれを下回ったら積分を打ち切る

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _CloudMap;
            float4 _CloudMap_TexelSize;
            float _CloudSteps;
            float4 _CloudShape;
            float4 _CloudCover;
            float4 _CloudScatter;
            float4 _CloudLight;
            float4 _CloudWind;
            float _CloudWindTime;
            float4 _CloudAmbient;
            float _CloudFade;
            float _CloudBrightness;
            float _CloudDepth;

            float _SeaLevelY;
            float _AltitudeScale;
            float _UseObserverY;
            float _ObserverY;
            float _Brightness;

            float _LightCount;
            float4 _LightVector0, _LightVector1, _LightVector2, _LightVector3;
            float4 _SkyLightColor0, _SkyLightColor1, _SkyLightColor2, _SkyLightColor3;
            float _LightIntensity0, _LightIntensity1, _LightIntensity2, _LightIntensity3;

            //k番目の光源の向き・色・強さを取得する。使わない光源ならfalse(StEAtmosphere.shader と同じ)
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

            //消散層の透過率の縮め方(τ' = (1 - ω g) τ)を値 _LayerScatterOn で切り替える(空のキーワード _LAYER_SCATTER と揃える)
            #define STE_ATM_DYNAMIC_SCATTER
            #include "StEAtmosphereCommon.cginc"

            //Henyey-Greenstein の位相関数(等方散乱を1とした値)
            float CloudHG(float g, float cosTheta)
            {
                return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
            }

            //レイ(中心からの距離 r0、鉛直方向との内積 mu)と半径 R の球の交点の距離(km)。当たらなければ false
            //r0² - R² は桁落ちしないよう (r0 - R)(r0 + R) で計算する
            bool CloudSphereHit(float r0, float mu, float R, out float tNear, out float tFar)
            {
                float b = r0 * mu;
                float D = b * b - (r0 - R) * (r0 + R);
                tNear = 0.0;
                tFar = 0.0;
                if (D < 0) { return false; }
                float s = sqrt(D);
                tNear = -b - s;
                tFar = -b + s;
                return true;
            }

            //高さ h(km、海抜0基準)での高さ方向の密度の分布(0〜1)
            float CloudHeightProfile(float h)
            {
                float b = _CloudShape.x;
                float t = _CloudShape.y;
                return smoothstep(b, b + max(_CloudShape.z, 1e-3), h) * (1.0 - smoothstep(t - max(_CloudShape.w, 1e-3), t, h));
            }

            //∫_{-∞}^{h} smoothstep(a, a + w, x) dx。ランプの中は w (u³ - u⁴/2)(u = (h - a)/w)、ランプの上は w/2 + (h - (a + w))
            float SmoothstepIntegral(float h, float a, float w)
            {
                float u = saturate((h - a) / w);
                float u3 = u * u * u;
                return w * (u3 - 0.5 * u3 * u) + max(h - (a + w), 0.0);
            }

            //高さ方向の分布の積分 B(h) = ∫_{-∞}^{h} CloudHeightProfile(x) dx
            //下側と上側の縁は重ならない(Importer が層の厚さの半分までにクランプする)ので、分布は smoothstep(下側) - smoothstep(上側) と同じ
            float CloudProfileIntegral(float h)
            {
                float sb = max(_CloudShape.z, 1e-3);
                float st = max(_CloudShape.w, 1e-3);
                return SmoothstepIntegral(h, _CloudShape.x, sb) - SmoothstepIntegral(h, _CloudShape.y - st, st);
            }

            //高さ ha → hb の間を一定の割合で動くとみなした、高さ方向の分布の平均。ほとんど動かないときは中央の値
            float CloudProfileAvgLinear(float ha, float hb)
            {
                float dh = hb - ha;
                if (abs(dh) < 1e-4) { return CloudHeightProfile(0.5 * (ha + hb)); }
                return saturate((CloudProfileIntegral(hb) - CloudProfileIntegral(ha)) / dh);
            }

            //視線の区間 [ta, tb](高さ ha, hb)での高さ方向の分布の平均(区間の両端の高さから閉じた式で積分する。点で読まないので縞が出ない)
            //区間の中に視線の最も低い点(t* = -rObs μ)があれば、そこで 2 つに分けて長さで重み付けする(高さが行って戻るため)
            float CloudProfileAvg(float ta, float tb, float ha, float hb, float rObs, float mu, float Rref)
            {
                float tMin = -rObs * mu;
                if (tMin > ta && tMin < tb)
                {
                    float hMin = rObs * sqrt(saturate(1.0 - mu * mu)) - Rref;
                    float w0 = tMin - ta;
                    float w1 = tb - tMin;
                    return (w0 * CloudProfileAvgLinear(ha, hMin) + w1 * CloudProfileAvgLinear(hMin, hb)) / max(w0 + w1, 1e-6);
                }
                return CloudProfileAvgLinear(ha, hb);
            }

            //点 p(惑星の中心からの位置 km。観測者は (0, rObs, 0))の雲マップの UV
            //水平の座標は p の向きの水平成分 × 基準面の半径(観測者の近くでは地表に沿った距離とほぼ同じ)から風のずれを引いたもの
            float2 CloudUV(float3 p, float Rref)
            {
                //更新の間の補間は 10 秒まで(エディタでは _Time.y と Manager の時刻が揃わないので、大きくずれないように)
                float2 wind = _CloudWind.xy + _CloudWind.zw * clamp(_Time.y - _CloudWindTime, 0.0, 10.0);
                float2 q = p.xz * (Rref / max(length(p), 1e-3)) - wind;
                return q / max(_CloudCover.w, 1e-3);
            }

            //雲マップの値から水平方向の密度(0〜1)。被覆率と境界の幅で輪郭を滑らかにする
            float CloudCoverage(float m)
            {
                float lo = 1.0 - _CloudCover.x;
                return smoothstep(lo, lo + max(_CloudCover.y, 1e-3), m);
            }

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            float4 frag (v2f i, out float depth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                depth = _CloudDepth > 0 ? _CloudDepth : i.vertex.z;

                float3 dir = normalize(i.worldPos - _WorldSpaceCameraPos);
                float mu = dir.y;

                //大気の座標(StEAtmosphere と同じ。X は見えない底の半径 / H、h0 は底からの観測者の高さ / H)
                float H, X, density;
                float3 tauZ;
                StE_AtmBasics(H, X, tauZ, density);
                float Rref = max(_PlanetRadius, 1.0); //基準面(海抜0)の半径 km
                float floorH = Rref / H - X;
                float obsY = _UseObserverY > 0.5 ? _ObserverY : _WorldSpaceCameraPos.y;
                float alt = (obsY - _SeaLevelY) * _AltitudeScale * 0.001 / H;
                float h0 = max(0.0, alt + floorH);
                float rObsH = X + h0;
                float rObs = rObsH * H; //観測者の中心からの距離 km

                //地面(見えない底)に当たる距離 km
                float tGroundH = StE_GroundHitDistance(X, h0, mu);
                bool isGroundHit = tGroundH >= 0;
                float tGround = isGroundHit ? tGroundH * H : FAR_DISTANCE;

                //視線が雲の殻 [Rb, Rt] を通る最初の区間 [tS, tE]
                float Rb = Rref + _CloudShape.x;
                float Rt = Rref + max(_CloudShape.y, _CloudShape.x + 1e-3);
                float bN, bF, tN, tF;
                bool hasB = CloudSphereHit(rObs, mu, Rb, bN, bF);
                bool hasT = CloudSphereHit(rObs, mu, Rt, tN, tF);
                float tS = 0.0;
                float tE = 0.0;
                if (rObs < Rb) //雲の下：内側の球を出てから外側の球を出るまで
                {
                    tS = bF;
                    tE = tF;
                }
                else if (rObs <= Rt) //雲の中：内側の球に当たるか外側の球を出るまで
                {
                    tE = (hasB && bN > 0) ? bN : tF;
                }
                else if (hasT && tN > 0) //雲の上：外側の球に入ってから、内側の球に当たるか外側の球を出るまで
                {
                    tS = tN;
                    tE = (hasB && bN > 0) ? bN : tF;
                }
                float maxDist = max(_CloudLight.z, 1e-3);
                tE = min(tE, min(tGround, maxDist));
                bool isHit = tE > tS;

                //代表点：2D は殻の中央の高さの球との交点(区間の中になければ区間の中点)、ボリューメトリックは区間の中点
                //雲マップのミップの勾配は分岐の外で求める(当たらない画素も区間の端から連続な点にする)
                float tR = 0.5 * (tS + max(tE, tS));
#ifndef _CLOUD_VOLUME
                {
                    float Rm = 0.5 * (Rb + Rt);
                    float mN, mF;
                    if (CloudSphereHit(rObs, mu, Rm, mN, mF))
                    {
                        float tm = (rObs < Rm) ? mF : mN;
                        if (tm >= tS && tm <= tE) { tR = tm; }
                    }
                }
#endif
                float3 pR = float3(0, rObs, 0) + dir * tR;
                float2 uvR = CloudUV(pR, Rref);
                float2 uvDx = ddx(uvR);
                float2 uvDy = ddy(uvR);
                float lod = 0.5 * log2(max(max(dot(uvDx, uvDx), dot(uvDy, uvDy)), 1e-12)) + log2(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w));
                lod = clamp(lod, 0.0, 12.0);

                if (!isHit || _CloudCover.x <= 0) { return 0; }

                //消散係数(km⁻¹)。高さ方向の分布の積分(実効の厚さ)で割り、鉛直の合計を光学的厚さにする
                float thick = Rt - Rb;
                float thickEff = max(thick - 0.5 * (min(_CloudShape.z, 0.5 * thick) + min(_CloudShape.w, 0.5 * thick)), 1e-3);
                float sigma = max(_CloudCover.z, 0.0) / thickEff;

                float3 albedo = saturate(_CloudScatter.rgb);
                float g = clamp(_CloudScatter.a, -0.99, 0.99);
                float sunTauScale = saturate(1.0 - dot(albedo, 1.0 / 3.0) * g); //多重散乱の近似(光源側の τ を縮める)

                //光源ごとの、代表点に届く光(色 × 強さ × 大気の透過率 × 影 × 位相関数)と cos(光源の天頂角)
                float rRH = length(pR) / H; //代表点の中心からの距離 / H
                float hRH = max(rRH - X, 0.0);
                float3 nR = normalize(pR);
                float3 lightIn[MAX_LIGHT_SOURCE];
                float cosSunR[MAX_LIGHT_SOURCE];
                [unroll]
                for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
                {
                    lightIn[k] = 0;
                    cosSunR[k] = 1;
                    float3 lightDir;
                    float3 lightCol;
                    float intensity;
                    if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { continue; }

                    float cosSun = dot(nR, lightDir);
                    cosSunR[k] = cosSun;
                    //惑星の影：影の境目の高さより下は影(境目をぼかす)
                    float lit = smoothstep(-CLOUD_SHADOW_SOFT, CLOUD_SHADOW_SOFT, hRH - ShadowHeight(X, cosSun));
                    if (lit <= 0) { continue; }

                    float3 tau = tauZ * density * ChapmanColumn(X, hRH, cosSun);
                    [unroll]
                    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
                    {
                        float r1, r2, soft1, soft2;
                        float3 layerTau;
                        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
                        tau += LayerTau(r1, r2, soft1, soft2, layerTau, rRH, cosSun, 0.0, FAR_DISTANCE) * density;
                    }
                    float3 sunTrans = exp(-min(max(tau, 0.0), MAX_EXPONENT));
                    float phase = lerp(CloudHG(g, dot(dir, lightDir)), 1.0, saturate(_CloudLight.x));
                    lightIn[k] = StE_Finite(lightCol * intensity * sunTrans * (lit * phase));
                }
                float3 ambient = max(_CloudAmbient.rgb, 0.0) * max(_CloudLight.y, 0.0);

                float3 radiance = 0;
                float trans = 1.0; //雲の透過率(灰色)

#ifdef _CLOUD_VOLUME
                //ボリューメトリック：区間を steps 個に等分し、区間ごとに散乱光を積分する
                //高さ方向の分布は区間の両端の高さから閉じた式で平均する(CloudProfileAvg。点で読むと縁の当たり外れで段ができ、
                //それを画素ごとのノイズでずらしていたため縞に見えていた)。雲マップ・光源側・環境光は区間の中央で求める
                int steps = (int)clamp(_CloudSteps, 2.0, (float)CLOUD_MAX_STEPS);
                float dt = (tE - tS) / steps;
                float profileTop = CloudProfileIntegral(_CloudShape.y); //高さ方向の分布の全体の積分(上端より上は一定)
                float ta = tS;
                float ha = length(float3(0, rObs, 0) + dir * ta) - Rref;
                [loop]
                for (int s = 0; s < CLOUD_MAX_STEPS; s++)
                {
                    if (s >= steps || trans < CLOUD_MIN_TRANS) { break; }
                    float tb = ta + dt;
                    float hb = length(float3(0, rObs, 0) + dir * tb) - Rref;
                    float t = 0.5 * (ta + tb);
                    float3 p = float3(0, rObs, 0) + dir * t;
                    float h = length(p) - Rref;
                    float profile = CloudProfileAvg(ta, tb, ha, hb, rObs, mu, Rref);
                    ta = tb;
                    ha = hb;

                    float m = tex2Dlod(_CloudMap, float4(CloudUV(p, Rref), 0, lod)).a;
                    float cov = CloudCoverage(m) * (1.0 - smoothstep(0.6 * maxDist, maxDist, t));
                    float dens = cov * profile;
                    if (dens <= 0) { continue; }

                    float tauStep = sigma * dens * dt;
                    //光源側：区間の中央から上端までの鉛直の柱の光学的厚さ(雲マップの値は上まで同じとみなす。高さ方向は分布の積分の差)
                    float above = sigma * cov * max(profileTop - CloudProfileIntegral(h), 0.0) * sunTauScale;
                    float3 inScatter = 0;
                    [unroll]
                    for (int k2 = 0; k2 < MAX_LIGHT_SOURCE; k2++)
                    {
                        inScatter += lightIn[k2] * exp(-min(above / max(cosSunR[k2], CLOUD_MIN_COS_SUN), MAX_EXPONENT));
                    }
                    //環境光：雲の下側ほど弱い(上から来る空の光が雲を通る分)
                    float hFrac = saturate((h - _CloudShape.x) / max(thick, 1e-3));
                    inScatter += ambient * (0.5 + 0.5 * hFrac);

                    float a = 1.0 - exp(-min(tauStep, MAX_EXPONENT));
                    radiance += trans * albedo * inScatter * a;
                    trans *= 1.0 - a;
                }
#else
                //2D：殻の中央の高さで雲マップを 1 回読み、区間の長さ × 平均の消散係数を光学的厚さにする
                {
                    float m = tex2Dlod(_CloudMap, float4(uvR, 0, lod)).a;
                    float cov = CloudCoverage(m) * (1.0 - smoothstep(0.6 * maxDist, maxDist, tR));
                    float tauPath = sigma * (thickEff / thick) * cov * (tE - tS);
                    //光源側：殻の中央から上端までの平均の光学的厚さ
                    float above = 0.5 * max(_CloudCover.z, 0.0) * cov * sunTauScale;
                    float3 inScatter = 0;
                    [unroll]
                    for (int k2 = 0; k2 < MAX_LIGHT_SOURCE; k2++)
                    {
                        inScatter += lightIn[k2] * exp(-min(above / max(cosSunR[k2], CLOUD_MIN_COS_SUN), MAX_EXPONENT));
                    }
                    inScatter += ambient * 0.75;
                    float a = 1.0 - exp(-min(tauPath, MAX_EXPONENT));
                    radiance = albedo * inScatter * a;
                    trans = 1.0 - a;
                }
#endif
                float alpha = 1.0 - trans;
                if (alpha <= 1e-4) { return 0; }

                //視線側：観測者から代表点までの大気(+ 吸収層)の透過率。遠い雲ほど空のかすみに溶ける
                float tRH = tR / H;
                float viewColumn = max(ViewColumnFunc(X, rObsH, mu, 0.0, isGroundHit) - ViewColumnFunc(X, rObsH, mu, tRH, isGroundHit), 0.0);
                float3 viewTau = tauZ * density * viewColumn;
                [unroll]
                for (int j2 = 0; j2 < MAX_ABSORB_LAYER; j2++)
                {
                    float r1, r2, soft1, soft2;
                    float3 layerTau;
                    if (!GetAbsorbLayer(j2, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
                    viewTau += LayerTau(r1, r2, soft1, soft2, layerTau, rObsH, mu, 0.0, tRH) * density;
                }
                float3 viewTrans = StE_Finite(exp(-min(max(viewTau, 0.0), MAX_EXPONENT)));

                float fade = saturate(_CloudFade);
                float3 col = StE_Finite(radiance * viewTrans) * (_Brightness * _CloudBrightness * fade);
                alpha *= dot(viewTrans, float3(0.2126, 0.7152, 0.0722)) * fade;
                return float4(StE_ObserverSky(col), saturate(alpha)); //空と同じトーン(WhiteKnee の圧縮をしない)
            }
            ENDCG
        }
    }
}
