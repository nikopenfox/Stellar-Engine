Shader "StellarEngine/StECloud"
{
    //地上から見た雲。惑星を囲む、高さが一定の範囲にある球殻(下端〜上端 km、海抜0基準)に視線を当てて描く
    //メッシュは天球(cSphere)の子の内向きの球で、フラグメントは視線の向きだけを使う(スカイボックスと同じ作り)
    //大気・吸収層・光源・観測者の高さ・明るさは StarSystemManager が空のマテリアルの値を MaterialPropertyBlock で写す(空と同じ大気・露出)
    //・密度：高さ方向は smoothstep(下端, 下端 + 下側の縁, h) × (1 - smoothstep(上端 - 上側の縁, 上端, h))、
    //        水平方向は雲マップの A を smoothstep(1 - 被覆率, 1 - 被覆率 + 境界の幅, A) で雲の輪郭にする
    //        消散係数は 鉛直の光学的厚さ / 実効の厚さ(厚さ - (下側の縁 + 上側の縁) / 2。高さ方向の分布の積分)で、鉛直の合計が光学的厚さになる
    //・2D(キーワードなし)：視線が殻を通る区間の長さ × 平均の消散係数 で光学的厚さを決め、雲マップは殻の中央の高さで 1 回だけ読む
    //・ボリューメトリック(_CLOUD_VOLUME)：雲は雲マップの値を鉛直に押し出した柱なので、視線が雲マップの格子(テクセル)を
    //    横切る所で区間を区切り、格子を 1 マスずつたどって積分する(2D の DDA)。区切る位置が世界に固定した格子なので、
    //    視線の割合で区切ったときのように雲マップが決まった高さの面に貼られて層(ミルフィーユ)に見えることがなく、通ったマスは必ず読む。
    //    雲マップは格子の線の上で読み、マスの中は両端の値で直線に補間する(台形。ブロック状に見えないように)。
    //    たどるマスの数は _CloudSteps × CLOUD_CELLS_PER_STEP まで。超える視線(遠く・水平に近い)は粗いミップの格子でたどり、その分ぼかす
    //    高さ方向の分布は smoothstep の積分の閉じた式(CloudProfileIntegral)で、マスの両端の高さの間を正確に平均する
    //    (点で読むと縁の当たり外れで段ができ、縞に見えるため。視線の最も低い点をまたぐ区間は 2 つに分ける)。
    //    ぼかすと値が平均に寄るので、被覆率の smoothstep の幅をミップに応じて広げる
    //    光源側の雲の光学的厚さは、雲マップの値 × 柱の雲頂までの分布の積分 / cos(光源の天頂角) で近似する(光源側のレイマーチはしない)
    //・柱の形：雲頂の高さは、層の厚さ × lerp(1, √(閾値からの雲マップの高さ), roundness) × lerp(1, 2 × フラクタルノイズ, ノイズの強さ)(_CloudForm)。
    //    閾値からの高さ = (A - (1 - 被覆率)) / 被覆率。被覆率の smoothstep の後の値は縁のすぐ内側で 1 に張り付き、平らな柱になるので使わない。
    //    雲底は平らで、縁ほど雲頂が低い(側面が鉛直に切り立たない)。roundness = 0・ノイズ 0 で鉛直な柱(オーロラ向き。docs/aurora_memo.md)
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
        _CloudForm ("Form (roundness, noise, noise size km, -)", Vector) = (0.6, 0.5, 4, 0) //雲頂の形(StarSystemManager が CloudAsset から設定する)
        _CloudSegmentBlur ("Segment Blur", Range(0, 1)) = 1 //粗いミップの格子でたどるときに、格子の大きさまでぼかす度合い(0 で画面の画素だけ)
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
            #define CLOUD_CELLS_PER_STEP 8 //_CloudSteps 1 あたりにたどる雲マップの格子のマスの数
            #define CLOUD_MAX_CELLS 80 //たどるマスの数の上限(CLOUD_MAX_STEPS × CLOUD_CELLS_PER_STEP)
            #define CLOUD_NOISE_OCTAVES 4 //雲頂のフラクタルノイズのオクターブ数
            #define CLOUD_LOD_SPREAD 0.15 //粗いミップで読むときに被覆率の smoothstep の幅を両側に広げる最大の量
            #define CLOUD_LOD_SPREAD_LEVELS 6.0 //CLOUD_LOD_SPREAD まで広げるミップの段数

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
            float4 _CloudForm;
            float _CloudSegmentBlur;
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

            //柱ごとの高さ方向の分布。x 下端・y 雲頂・z 下側の縁・w 上側の縁(km、海抜0基準)
            //雲頂は CloudColumn が雲マップの値とフラクタルノイズから決める(roundness = 0 でノイズもなければ、層の上端のままの鉛直な柱)

            //高さ h での高さ方向の密度の分布(0〜1)
            float CloudHeightProfile(float h, float4 col)
            {
                return smoothstep(col.x, col.x + col.z, h) * (1.0 - smoothstep(col.y - col.w, col.y, h));
            }

            //∫_{-∞}^{h} smoothstep(a, a + w, x) dx。ランプの中は w (u³ - u⁴/2)(u = (h - a)/w)、ランプの上は w/2 + (h - (a + w))
            float SmoothstepIntegral(float h, float a, float w)
            {
                float u = saturate((h - a) / w);
                float u3 = u * u * u;
                return w * (u3 - 0.5 * u3 * u) + max(h - (a + w), 0.0);
            }

            //高さ方向の分布の積分 B(h) = ∫_{-∞}^{h} CloudHeightProfile(x) dx
            //下側と上側の縁は重ならない(CloudColumn が柱の厚さの半分までにクランプする)ので、分布は smoothstep(下側) - smoothstep(上側) と同じ
            //柱の全体の積分 B(雲頂) = 柱の厚さ - (下側の縁 + 上側の縁) / 2
            float CloudProfileIntegral(float h, float4 col)
            {
                return SmoothstepIntegral(h, col.x, col.z) - SmoothstepIntegral(h, col.y - col.w, col.w);
            }

            //高さ ha → hb の間を一定の割合で動くとみなした、高さ方向の分布の平均。ほとんど動かないときは中央の値
            float CloudProfileAvgLinear(float ha, float hb, float4 col)
            {
                float dh = hb - ha;
                if (abs(dh) < 1e-4) { return CloudHeightProfile(0.5 * (ha + hb), col); }
                return saturate((CloudProfileIntegral(hb, col) - CloudProfileIntegral(ha, col)) / dh);
            }

            //視線の区間 [ta, tb](高さ ha, hb)での高さ方向の分布の平均(区間の両端の高さから閉じた式で積分する。点で読まないので縞が出ない)
            //区間の中に視線の最も低い点(t* = -rObs μ)があれば、そこで 2 つに分けて長さで重み付けする(高さが行って戻るため)
            float CloudProfileAvg(float ta, float tb, float ha, float hb, float rObs, float mu, float Rref, float4 col)
            {
                float tMin = -rObs * mu;
                if (tMin > ta && tMin < tb)
                {
                    float hMin = rObs * sqrt(saturate(1.0 - mu * mu)) - Rref;
                    float w0 = tMin - ta;
                    float w1 = tb - tMin;
                    return (w0 * CloudProfileAvgLinear(ha, hMin, col) + w1 * CloudProfileAvgLinear(hMin, hb, col)) / max(w0 + w1, 1e-6);
                }
                return CloudProfileAvgLinear(ha, hb, col);
            }

            //---- 雲頂のフラクタルノイズ ----
            //整数のハッシュ(0〜1)。sin を使う frac(sin(…)) は GPU によって精度が落ちるので使わない
            float CloudHash(uint2 p)
            {
                uint h = p.x * 0x8da6b343u ^ p.y * 0xd8163841u;
                h ^= h >> 13;
                h *= 0x5bd1e995u;
                h ^= h >> 15;
                return (h & 0x00FFFFFFu) / 16777215.0;
            }

            //周期 period(格子の数)で繰り返す値ノイズ(0〜1)。格子の番号を周期で剰余を取り、雲マップのタイルと同じ周期にする
            //(風のずれは雲マップの大きさで剰余を取って渡されるので、周期が合っていないと剰余のたびにノイズが跳ぶ)
            float CloudValueNoise(float2 x, float period)
            {
                float2 i = floor(x);
                float2 f = x - i;
                float2 u = f * f * (3.0 - 2.0 * f);
                float2 i0 = i - period * floor(i / period);
                float2 i1 = i0 + 1.0;
                i1 = i1 - period * floor(i1 / period);
                float v00 = CloudHash(uint2(i0.x, i0.y));
                float v10 = CloudHash(uint2(i1.x, i0.y));
                float v01 = CloudHash(uint2(i0.x, i1.y));
                float v11 = CloudHash(uint2(i1.x, i1.y));
                return lerp(lerp(v00, v10, u.x), lerp(v01, v11, u.x), u.y);
            }

            //フラクタルノイズ(fBm、CLOUD_NOISE_OCTAVES オクターブ、0〜1)。uv は雲マップの UV(1 がマップ 1 枚)
            //最も粗いオクターブはマップ 1 枚を round(マップの大きさ / ノイズの大きさ) 個の格子に分ける
            //雲マップと同じミップ lod で読んだとみなし、格子が読む範囲(2^lod テクセル)より細かいオクターブは平均の 0.5 に寄せる
            //(遠くでちらつかないように。小区間が水平に進む距離でぼかすときも、雲マップと同じだけぼける)
            float CloudFbm(float2 uv, float lod)
            {
                float period = max(round(max(_CloudCover.w, 1e-3) / max(_CloudForm.z, 1e-3)), 1.0);
                float texSize = max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w);
                float2 x = uv * period;
                float sum = 0.0;
                float amp = 0.5;
                float ampSum = 0.0;
                [unroll]
                for (int o = 0; o < CLOUD_NOISE_OCTAVES; o++)
                {
                    float w = saturate(log2(max(texSize / period, 1e-3)) - lod); //1 格子のテクセル数と読む範囲の比(対数)
                    sum += amp * lerp(0.5, CloudValueNoise(x, period), w);
                    ampSum += amp;
                    x *= 2.0;
                    period *= 2.0;
                    amp *= 0.5;
                }
                return sum / ampSum;
            }

            //柱の形(CloudHeightProfile などに渡す値)を、雲マップの値 m と UV から決める
            //雲頂の高さの割合 = lerp(1, √r, roundness) × lerp(1, 2 × fBm, ノイズの強さ)(fBm の平均は 0.5 なので、平均の高さは変えない)
            //r は閾値からの雲マップの高さ (m - (1 - 被覆率)) / 被覆率(0〜1)。雲の中心に向かってなだらかに高くなる(√ で丸い頂にする)
            //被覆率の smoothstep の後の値は縁のすぐ内側で 1 に張り付き、平らな柱になるので使わない。雲底は平らのまま
            float4 CloudColumn(float m, float2 uv, float lod)
            {
                float thick = max(_CloudShape.y - _CloudShape.x, 1e-3);
                float lo = 1.0 - _CloudCover.x;
                float r = saturate((m - lo) / max(1.0 - lo, 1e-3));
                float f = lerp(1.0, sqrt(r), saturate(_CloudForm.x));
                if (_CloudForm.y > 0) { f *= lerp(1.0, 2.0 * CloudFbm(uv, lod), saturate(_CloudForm.y)); }
                float tk = max(thick * saturate(f), 1e-3);
                float4 col;
                col.x = _CloudShape.x;
                col.y = _CloudShape.x + tk;
                col.z = clamp(_CloudShape.z, 1e-3, 0.5 * tk);
                col.w = clamp(_CloudShape.w, 1e-3, 0.5 * tk);
                return col;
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
            //粗いミップ(lod)で読むと値が平均に寄るので、その分だけ smoothstep の幅を両側に広げる
            //(そのままだと平均の値が閾値を下回り、ぼかした遠くの雲が消える。幅を広げると、平均の被覆がおおよそ保たれる)
            float CloudCoverage(float m, float lod)
            {
                float lo = 1.0 - _CloudCover.x;
                float spread = CLOUD_LOD_SPREAD * saturate(lod / CLOUD_LOD_SPREAD_LEVELS);
                return smoothstep(lo - spread, lo + max(_CloudCover.y, 1e-3) + spread, m);
            }

            //雲マップを UV uv・ミップ lod で読み、水平方向の密度 cov(最大の距離の手前で消す分 fade を含む)と柱の形 col を返す
            void CloudSampleMap(float2 uv, float lod, float fade, out float cov, out float4 col)
            {
                float m = tex2Dlod(_CloudMap, float4(uv, 0, lod)).a;
                cov = CloudCoverage(m, lod) * fade;
                col = CloudColumn(m, uv, lod);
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
                //ボリューメトリック：視線が雲マップの格子を横切る所で区切り、格子を 1 マスずつたどる(2D の DDA)
                //雲マップの UV は視線に沿ってほぼ直線に変わる(惑星の丸みによるずれは 1e-3 程度)ので、区間の両端の UV の間を直線とみなす
                int steps = (int)clamp(_CloudSteps, 2.0, (float)CLOUD_MAX_STEPS);
                int budget = min(steps * CLOUD_CELLS_PER_STEP, CLOUD_MAX_CELLS);
                float3 o3 = float3(0, rObs, 0);
                float segLen = tE - tS;
                float2 uvA = CloudUV(o3 + dir * tS, Rref);
                float2 uvB = CloudUV(o3 + dir * tE, Rref);
                float2 duv = (uvB - uvA) / max(segLen, 1e-6); //1 km あたりの UV の変化
                //格子の大きさ：横切るマスの数(縦横の線を横切る数の合計 + 端の分)が budget に収まる最も細かいミップ
                float texN = max(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w), 1.0);
                float span = (abs(uvB.x - uvA.x) + abs(uvB.y - uvA.y)) * texN; //ミップ 0 で横切る線の数
                float lodCell = log2(max(span / max(budget - 2, 1), 1.0)); //連続な値(読むミップに使う)
                float cell = exp2(ceil(lodCell)) / texN; //格子の 1 マスの大きさ(UV)。ミップ ceil(lodCell) の 1 テクセル
                float lodTex = clamp(max(lod, lodCell * saturate(_CloudSegmentBlur)), 0.0, 12.0);

                //DDA：次に縦・横の線を横切る距離(区間の始点からの km)と、1 マス進む距離
                float2 cidx = floor(uvA / cell);
                float noHit = 2.0 * segLen + 1.0;
                float2 nextS;
                float2 deltaS;
                nextS.x = duv.x > 1e-9 ? ((cidx.x + 1.0) * cell - uvA.x) / duv.x : (duv.x < -1e-9 ? (cidx.x * cell - uvA.x) / duv.x : noHit);
                nextS.y = duv.y > 1e-9 ? ((cidx.y + 1.0) * cell - uvA.y) / duv.y : (duv.y < -1e-9 ? (cidx.y * cell - uvA.y) / duv.y : noHit);
                deltaS.x = abs(duv.x) > 1e-9 ? cell / abs(duv.x) : noHit;
                deltaS.y = abs(duv.y) > 1e-9 ? cell / abs(duv.y) : noHit;

                //始点で読む
                float sPrev = 0.0;
                float hPrev = length(o3 + dir * tS) - Rref;
                float covP;
                float4 colP;
                CloudSampleMap(uvA, lodTex, 1.0 - smoothstep(0.6 * maxDist, maxDist, tS), covP, colP);
                [loop]
                for (int ci = 0; ci < CLOUD_MAX_CELLS; ci++)
                {
                    if (ci >= budget || trans < CLOUD_MIN_TRANS) { break; }
                    //次の格子の線(なければ区間の終点)まで。マスの数が足りなければ残りを 1 区間にする
                    float sNext = min(min(nextS.x, nextS.y), segLen);
                    bool isLast = sNext >= segLen || ci == budget - 1;
                    if (isLast) { sNext = segLen; }
                    if (nextS.x < nextS.y) { nextS.x += deltaS.x; } else { nextS.y += deltaS.y; }

                    float t0 = tS + sPrev;
                    float t1 = tS + sNext;
                    float hNext = length(o3 + dir * t1) - Rref;
                    float covN;
                    float4 colN;
                    CloudSampleMap(uvA + duv * sNext, lodTex, 1.0 - smoothstep(0.6 * maxDist, maxDist, t1), covN, colN);

                    float dl = sNext - sPrev;
                    if (dl > 1e-6 && (covP > 0 || covN > 0))
                    {
                        //マスの中は両端の値で直線に補間する(台形)。高さ方向は両端それぞれの柱の形で区間の両端の高さの間を積分する
                        float dA = covP > 0 ? covP * CloudProfileAvg(t0, t1, hPrev, hNext, rObs, mu, Rref, colP) : 0.0;
                        float dB = covN > 0 ? covN * CloudProfileAvg(t0, t1, hPrev, hNext, rObs, mu, Rref, colN) : 0.0;
                        float dSum = dA + dB;
                        if (dSum > 0)
                        {
                            float tauStep = sigma * 0.5 * dSum * dl;
                            //光源側：区間の中央からその柱の雲頂までの鉛直の光学的厚さ(雲マップの値は上まで同じとみなす)。両端を密度で重み付け
                            float hMid = length(o3 + dir * (0.5 * (t0 + t1))) - Rref;
                            float aboveA = covP * max(CloudProfileIntegral(colP.y, colP) - CloudProfileIntegral(hMid, colP), 0.0);
                            float aboveB = covN * max(CloudProfileIntegral(colN.y, colN) - CloudProfileIntegral(hMid, colN), 0.0);
                            float above = sigma * (dA * aboveA + dB * aboveB) / dSum * sunTauScale;
                            float3 inScatter = 0;
                            [unroll]
                            for (int k2 = 0; k2 < MAX_LIGHT_SOURCE; k2++)
                            {
                                inScatter += lightIn[k2] * exp(-min(above / max(cosSunR[k2], CLOUD_MIN_COS_SUN), MAX_EXPONENT));
                            }
                            //環境光：雲の下側ほど弱い(上から来る空の光が雲を通る分)
                            float fracA = saturate((hMid - colP.x) / max(colP.y - colP.x, 1e-3));
                            float fracB = saturate((hMid - colN.x) / max(colN.y - colN.x, 1e-3));
                            float hFrac = (dA * fracA + dB * fracB) / dSum;
                            inScatter += ambient * (0.5 + 0.5 * hFrac);

                            float a = 1.0 - exp(-min(tauStep, MAX_EXPONENT));
                            radiance += trans * albedo * inScatter * a;
                            trans *= 1.0 - a;
                        }
                    }
                    sPrev = sNext;
                    hPrev = hNext;
                    covP = covN;
                    colP = colN;
                    if (isLast) { break; }
                }
#else
                //2D：殻の中央の高さで雲マップを 1 回読み、区間の長さ × 平均の消散係数を光学的厚さにする
                {
                    //柱の形はボリューメトリックと同じ(雲頂が低い柱ほど光学的厚さが小さい)。平均の消散係数 = σ × 柱の分布の積分 / 殻の厚さ
                    float cov;
                    float4 col;
                    CloudSampleMap(uvR, lod, 1.0 - smoothstep(0.6 * maxDist, maxDist, tR), cov, col);
                    float colInt = CloudProfileIntegral(col.y, col);
                    float tauPath = sigma * (colInt / thick) * cov * (tE - tS);
                    //光源側：柱の中央から雲頂までの平均の光学的厚さ
                    float above = 0.5 * sigma * colInt * cov * sunTauScale;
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
