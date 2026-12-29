Shader "StellarEngine/StECloud"
{
    //地上から見た雲。惑星を囲む、高さが一定の範囲にある球殻(下端〜上端 km、海抜0基準)に視線を当てて描く
    //メッシュは天球(cSphere)の子の内向きの球で、フラグメントは視線の向きだけを使う(スカイボックスと同じ作り)
    //大気・吸収層・光源・観測者の高さ・明るさは StarSystemManager が空のマテリアルの値を MaterialPropertyBlock で写す(空と同じ大気・露出)
    //・密度：高さ方向は smoothstep(下端, 下端 + 下側の縁, h) × (1 - smoothstep(上端 - 上側の縁, 上端, h))、
    //        水平方向は雲マップの A を smoothstep(1 - 被覆率, 1 - 被覆率 + 境界の幅, A) で雲の輪郭にする
    //        消散係数は 鉛直の光学的厚さ / 実効の厚さ(厚さ - (下側の縁 + 上側の縁) / 2。高さ方向の分布の積分)で、鉛直の合計が光学的厚さになる
    //・2D(キーワードなし)：視線が殻を通る区間の長さ × 平均の消散係数 で光学的厚さを決め、雲マップは殻の中央の高さで 1 回だけ読む
    //・ボリューメトリック(_CLOUD_VOLUME)：視線が殻を通る区間を、観測者からの距離に比例して広がる間隔で
    //    _CloudSteps × CLOUD_SAMPLES_PER_STEP 個に分けて積分する(区間の始点から終点まで等比に区切る。近くは細かく、遠くだけ粗い)。
    //    雲マップは小区間の端点で読み(隣と共有)、間は値が直線で変わるとみなして被覆率の smoothstep を閉じた式で積分する
    //    (中央の 1 点で読むと、等比の区切りが平らな層では高さが一定の面に並ぶので、輪郭がその面ごとの段になり横方向の模様になっていた)。
    //    読む範囲は横(画素の大きさ)と縦(視線を上下に振ったときに端点が動く量・端点の間隔)の 2 つの軸で、tex2Dgrad の異方性フィルタで読む。
    //    被覆率の閾値(smoothstep)は、ミップで読んだ範囲の値のばらつき σ(焼き込んだ雲マップの G = 値の 2 乗の平均から √(G - R²))の分だけ幅を広げ、
    //    範囲の中で雲になっている割合の近似にする(半精度の丸め誤差の分 CLOUD_HALF_VAR_EPS を引く)。
    //    不透明度は「範囲の中の雲のある割合 f × (1 - e^(-τ × 密度の平均 / f))」(CloudFraction)。τ × 密度の平均 だと長い視線で縁がくっきりし直す。ぼかしても輪郭が柔らかいまま残るので、小区間ごとにずれた模様がつながって層(ミルフィーユ)にならず、
    //    平均の被覆も保たれるので遠く・水平に近い視線で雲が消えない(ぼかしてから閾値を掛けると輪郭がくっきりし直し、平均が閾値を下回ると消えていた)。
    //    焼き込んでいない雲マップ(_CloudForm.w = 0)は σ がわからないので、ミップの段数で幅を広げる(CLOUD_LOD_SPREAD)
    //    高さ方向の分布は smoothstep の積分の閉じた式(CloudProfileIntegral)で、小区間の両端の高さの間を正確に平均する
    //    (点で読むと縁の当たり外れで段ができ、縞に見えるため。視線の最も低い点をまたぐ小区間は 2 つに分ける)。
    //    光源側の雲の光学的厚さは、雲マップの値 × 柱の雲頂までの分布の積分 / cos(光源の天頂角) で近似する(光源側のレイマーチはしない)。
    //    小区間の両端で求めてその間は直線とみなし、小区間の中の散乱光を解析的に積分する(StEDisk の体積描画と同じ。光学的に厚い雲では
    //    散乱光が光源側の表面の薄い層から来るので、中央の 1 点で読むと小区間の区切りに沿った水平な線になる)
    //・高さで変わる閾値：雲とみなす閾値を、層の中の高さの割合 η(雲底 0〜ノイズで上下した上端 1)の 2 乗に比例して上げる
    //    (雲マップの値から 被覆率 × roundness × η² を引いてから被覆率の smoothstep・雲のある割合を求める)。上ほど細く、縁ほど低い丸い雲になる。
    //    以前は柱ごとに雲頂の高さを決めるだけで、水平方向の広がりはどの高さでも同じだったので、ぼかして読む遠くでは側面が鉛直な幕(オーロラ状)に見えた。
    //    柱の形(光源側の雲の量に使う)は同じ閾値で決まる雲頂の高さ = 層の厚さ × √(r / roundness) × lerp(1, 2 × フラクタルノイズ, ノイズの強さ)(_CloudForm)。
    //    r は閾値からの雲マップの高さ (A - (1 - 被覆率)) / 被覆率。雲底は平ら。roundness = 0・ノイズ 0 で鉛直な柱(オーロラ向き。docs/aurora_memo.md)
    //・レイマーチングの区切りのずらし：等比の区切りの内側の端点を、画素ごとのブルーノイズ(_CloudNoise、Manager の cloudBlueNoise)で
    //    区切り 1 つ分の幅の中でずらす(どの画素も同じ所で区切ると、区切りに沿った縞になる)
    //・光：Σ光源 色 × 強さ × 太陽側の大気の透過率(Chapman + 吸収層。影の境目より下は影) × 位相関数 × 雲の中の透過率
    //    雲の中の透過率は真上の雲の量 / cos。最も明るい光源は、自己遮蔽(_CloudShadow)が ON なら光源の方向へ間隔 shS ごとに雲マップを読んで光路上の雲の量にする
    //    大気の部分はボリューメトリックは区間の手前と奥の 2 点で求めて距離で補間し、2D は代表点の 1 点
    //    位相関数は Henyey-Greenstein(g)と等方散乱を混ぜたもの(多重散乱の近似)。光源側の雲の τ は (1 - ω g) 倍に縮める
    //    散乱して届く光：直接光から消えた分のうち、雲の中を散乱しながら抜ける割合 T_d = 1 / (1 + 0.75 (1 - ωg) τ上)(二流近似)を等方に足す
    //    環境光(_CloudAmbient。StarSystemManager が空の明るさの見積もりから求める)も T_d を掛けて足す(雲の底・厚い雲ほど暗い)
    //・視線側：観測者から、見えている雲の不透明度で重み付けした平均の距離(2D は代表点)までの大気の透過率を雲の色に掛ける。
    //    不透明度は雲そのものの値で背後(空・天体・星)を隠し、消える空のうち雲より手前の散乱光を足し戻す(遠い雲ほど空のかすみに溶ける)
    //・合成は乗算済みアルファ(Blend One OneMinusSrcAlpha)。深度は _CloudDepth(天体より手前、遠くの地上のオブジェクトより奥)
    Properties
    {
        [Toggle(_CLOUD_VOLUME)] _CloudVolume ("Volumetric", Float) = 1 //StarSystemManager の cloudMode が設定する
        _CloudSteps ("Steps", Range(2, 10)) = 4 //ボリューメトリック雲のサンプル数(StarSystemManager の cloudSteps)
        _CloudMap ("Cloud Map (A)", 2D) = "white" {} //タイル状。A が雲の濃さ。Wrap Mode は Repeat
        _CloudShape ("Shape (bottom, top, softBottom, softTop km)", Vector) = (1.5, 4, 0.3, 1)
        _CloudCover ("Cover (coverage, edge, tau, tile km)", Vector) = (0.5, 0.2, 20, 40)
        _CloudScatter ("Scatter (albedo rgb, g)", Vector) = (0.99, 0.99, 0.99, 0.8)
        _CloudLight ("Light (isotropic, ambient, maxDist km, shape size km)", Vector) = (0.3, 1, 200, 0)
        _CloudForm ("Form (roundness, noise, noise size km, -)", Vector) = (0.6, 0.5, 4, 0) //雲頂の形(StarSystemManager が CloudAsset から設定する)
        _CloudShadow ("Self Shadow (on, spacing km, diffuse gain, -)", Vector) = (1, 1, 2, 0) //太陽方向の自己遮蔽・散乱して届く光の明るさ(StarSystemManager の isUseCloudSelfShadow・cloudShadowSpacing・cloudDiffuseGain)
        _CloudDetail ("Detail (noise size km, -, erosion, edge)", Vector) = (0, 0, 0, 2) //縁の侵食(StarSystemManager が CloudAsset から設定する)
        _CloudDetailTex ("Detail Noise 3D", 3D) = "" {} //縁の侵食の 3D ノイズ(StarSystemManager の cloudDetailNoise)
        _CloudNoise ("Blue Noise", 2D) = "black" {} //レイマーチングの区切りのずらし(StarSystemManager の cloudBlueNoise。ポイントフィルタ・リニア)
        _CloudJitter ("Jitter", Float) = 0 //区切りをずらす量(0 で _CloudNoise を使わない)
        _CloudJitterAnim ("Jitter Animate", Float) = 0 //1 でフレームごとにずらし方を変える
        _CloudWind ("Wind (offset x, z km, velocity x, z km/s)", Vector) = (0, 0, 0, 0)
        _CloudWindTime ("Wind Time", Float) = 0 //_CloudWind のずれを求めたときの _Time.y
        _CloudAmbient ("Ambient", Vector) = (0, 0, 0, 0)
        _CloudFade ("Fade", Float) = 1 //ジャンプで大気の外に出るときに弱める
        _CloudBrightness ("Cloud Brightness", Float) = 1 //空の明るさに対する倍率
        _CloudDepth ("Depth", Float) = 0 //出力する深度(1 が最近傍、0 が最遠)。0 ならメッシュの深度
        _AtmLUT ("Atm LUT", 2D) = "white" {} //空の LUT(StarSystemManager が空のマテリアルから写す。雲より手前の空の散乱光に使う)
        _Exposure ("Exposure", Float) = 1 //空の露出(空のマテリアルから写す)
        _ScatterBrightness ("Scatter Brightness", Float) = 1 //消散層の散乱光の明るさ(空のマテリアルから写す)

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
        //天体(2510〜)・塵円盤(Transparent-350)・光点(Transparent-300)・星空(Transparent-200)の後に描き、雲で隠す
        //(以前は Transparent-250 で、星空が雲の後に加算で描かれて雲を透けていた)
        Tags { "Queue"="Transparent-150" "RenderType"="Transparent" "IgnoreProjector"="True" }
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
            #define CLOUD_SHADOW_TAPS 3 //自己遮蔽で光源の方向へ光路を分ける区間の数(1 区間目はその点の値、2 区間目以降で雲マップを読む)
            #define CLOUD_DIFFUSE_K 0.75 //雲の中を散乱しながら抜ける光の割合 T_d = 1 / (1 + K (1 - ωg) τ) の K(二流近似。StarSystemManager と揃える)
            #define CLOUD_DIFFUSE_GAIN (_CloudShadow.z) //散乱して届く光源の光の明るさ(等方散乱の単一散乱に対する倍率 × cos(光源の天頂角)。StarSystemManager の cloudDiffuseGain)
            #define CLOUD_SAMPLES_PER_STEP 8 //_CloudSteps 1 あたりの小区間の数
            #define CLOUD_MAX_SAMPLES 80 //小区間の数の上限(CLOUD_MAX_STEPS × CLOUD_SAMPLES_PER_STEP)
            #define CLOUD_NEAR_KM 0.05 //観測者が雲の中にいるときの最初の小区間の長さ(km。ここから等比に広げる)
            #define CLOUD_SIGMA_SPREAD 1.732 //ばらつき σ に対して閾値の幅を広げる倍率(一様分布なら ±√3 σ が値の範囲)
            #define CLOUD_NOISE_OCTAVES 4 //雲頂のフラクタルノイズのオクターブ数
            #define CLOUD_LOD_SPREAD 0.15 //粗いミップで読むときに被覆率の smoothstep の幅を両側に広げる最大の量
            #define CLOUD_LOD_SPREAD_LEVELS 6.0 //CLOUD_LOD_SPREAD まで広げるミップの段数
            #define CLOUD_SKIP_CHUNKS 8 //晴れた区間を飛ばす判定で、視線の区間を分ける数
            #define CLOUD_SKIP_MARGIN 0.05 //晴れとみなす雲マップの最大の値の余裕(閾値 1 - 被覆率 からこれだけ下)
            #define CLOUD_HALF_VAR_EPS 0.0015 //半精度の雲マップで G - R² が丸め誤差で揺れる分(相対 2^-11 の誤差 3 つ分)。これより小さい σ² は 0 とみなす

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
            float4 _CloudShadow;
            float4 _CloudDetail;
            sampler3D _CloudDetailTex;
            float4 _CloudDetailTex_TexelSize;
            sampler2D _CloudNoise;
            float4 _CloudNoise_TexelSize;
            float _CloudJitter;
            float _CloudJitterAnim;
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
            float _Exposure;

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

            //雲の中を散乱しながら下へ抜ける光の割合(二流近似)。tauScaled は上にある雲の鉛直の光学的厚さ × (1 - ωg)
            //太陽の直接光(e^(-τ/cos))だけでは τ = 20 でも雲の底でほぼ 0 になり、雲の明るさが τ によらない環境光だけで決まっていた
            float CloudDiffuseTrans(float tauScaled)
            {
                return 1.0 / (1.0 + CLOUD_DIFFUSE_K * max(tauScaled, 0.0));
            }

            //レイ(中心からの距離 r0、鉛直方向との内積 mu)と半径 R の球の交点の距離(km)。当たらなければ false
            //dr = r0 - R は呼ぶ側が高さの差から桁落ちなく求めて渡す(r0 も R も 6000 km 台なので、float で引くと 0.4 m ほどずれる)
            //解の公式は桁落ちしない形(大きい方の解を -b ∓ √D で求め、もう一方は解の積 c = dr (r0 + R) から)
            bool CloudSphereHit(float r0, float mu, float dr, float R, out float tNear, out float tFar)
            {
                float b = r0 * mu;
                float c = dr * (r0 + R);
                float D = b * b - c;
                tNear = 0.0;
                tFar = 0.0;
                if (D < 0) { return false; }
                float sq = sqrt(D);
                if (b >= 0)
                {
                    tNear = -b - sq;
                    tFar = abs(tNear) > 1e-12 ? c / tNear : 0.0;
                }
                else
                {
                    tFar = -b + sq;
                    tNear = abs(tFar) > 1e-12 ? c / tFar : 0.0;
                }
                return true;
            }

            //視線上の距離 t(km)の点の高さ(km、海抜0基準)。hObs は観測者の高さ(km)
            //length(p) - 惑星の半径 は、6000 km 台の数の差で 0.4 m ほどに丸まり、高さが一定の面に沿った細い縞になるので使わない。
            //|p|² = rObs² + q(q = t (2 rObs μ + t))から、高さ = hObs + q / (|p| + rObs) で求める
            float CloudHeightAt(float t, float rObs, float mu, float hObs)
            {
                float q = t * (2.0 * rObs * mu + t);
                float r = sqrt(max(rObs * rObs + q, 0.0));
                return hObs + q / max(r + rObs, 1e-3);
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
                if (abs(dh) < 1e-3) { return CloudHeightProfile(0.5 * (ha + hb), col); } //1 m 未満は中央の値(積分の差の桁落ちを避ける)
                return saturate((CloudProfileIntegral(hb, col) - CloudProfileIntegral(ha, col)) / dh);
            }

            //視線の区間 [ta, tb](高さ ha, hb)での高さ方向の分布の平均(区間の両端の高さから閉じた式で積分する。点で読まないので縞が出ない)
            //区間の中に視線の最も低い点(t* = -rObs μ)があれば、そこで 2 つに分けて長さで重み付けする(高さが行って戻るため)
            float CloudProfileAvg(float ta, float tb, float ha, float hb, float rObs, float mu, float hObs, float4 col)
            {
                float tMin = -rObs * mu;
                if (tMin > ta && tMin < tb)
                {
                    //最も低い点の高さ = hObs - rObs (1 - √(1 - μ²)) = hObs - rObs μ² / (1 + √(1 - μ²))(桁落ちしない形)
                    float hMin = hObs - rObs * mu * mu / (1.0 + sqrt(saturate(1.0 - mu * mu)));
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

            //高さで変わる閾値で決まる雲頂の高さの割合(層の厚さに対して)。閾値は 被覆率 × roundness × η² だけ上がるので、
            //雲マップの値の閾値からの高さ r = (m - (1 - 被覆率)) / 被覆率 が roundness × η² と等しくなる η = √(r / roundness)。
            //roundness = 0 なら閾値は上がらず、下端から上端まで鉛直な柱
            float CloudTopRatio(float m)
            {
                float lo = 1.0 - _CloudCover.x;
                float r = saturate((m - lo) / max(1.0 - lo, 1e-3));
                float rnd = saturate(_CloudForm.x);
                return rnd > 1e-3 ? sqrt(saturate(r / rnd)) : 1.0;
            }

            //上端 top(km)までの層の分布(下端は平ら。縁の幅は厚さの半分まで)
            float4 CloudEnvelope(float top)
            {
                float tk = max(top - _CloudShape.x, 1e-3);
                return float4(_CloudShape.x, _CloudShape.x + tk, clamp(_CloudShape.z, 1e-3, 0.5 * tk), clamp(_CloudShape.w, 1e-3, 0.5 * tk));
            }

            //雲マップの値から引く、高さで上がる閾値の分(被覆率 × roundness × η²)。η は雲底 0〜ノイズで上下した上端 envTop が 1
            float CloudHeightShift(float h, float envTop)
            {
                float eta = saturate((h - _CloudShape.x) / max(envTop - _CloudShape.x, 1e-3));
                return _CloudCover.x * saturate(_CloudForm.x) * eta * eta;
            }

            //雲頂の高さを決める形の値を読むミップ(雲マップを _CloudLight.w km までぼかす)。0 以下ならぼかさない(-1 を返す)
            float CloudShapeLod()
            {
                if (_CloudLight.w <= 0) { return -1.0; }
                float texSize = max(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w), 1.0);
                float texelKm = max(_CloudCover.w, 1e-3) / texSize;
                return clamp(log2(max(_CloudLight.w / texelKm, 1.0)), 0.0, 12.0);
            }

            //高さで変わる閾値を掛けた雲マップの値。細かい模様を含む値 m から、層の下から CLOUD_FINE_HEIGHT の割合までに形の値 mShape(ぼかした値と m の小さい方)へ移す。
            //雲底の輪郭は細かい模様のまま、雲頂の高さは形の値で決まる(細かい模様の山がそのまま雲頂の針になっていた)。
            //小さい雲(形の値が閾値より下)は低い雲になる。高さに比例して移すだけだと、細い雲でも細かい模様の値が高ければ層の 6 割ほどまで届き、細い塔(スパイク)になった。
            //読んだ範囲のばらつきの幅 spread も同じ割合で形の値のばらつき spreadShape へ移し、spreadEff に返す
            //(遠くで広い範囲を読むと細かい模様のばらつきが大きく、範囲の中の山の部分が上まで届くとみなされて、高い所まで薄い膜が一様に残り、浅い角度でカーテンになった)
            #define CLOUD_FINE_HEIGHT 0.3
            float CloudHeightValue(float m, float mShape, float spread, float spreadShape, float h, float envTop, out float spreadEff)
            {
                float eta = saturate((h - _CloudShape.x) / max(envTop - _CloudShape.x, 1e-3));
                float w = saturate(eta / CLOUD_FINE_HEIGHT);
                spreadEff = lerp(spread, spreadShape, w);
                return lerp(m, mShape, w) - CloudHeightShift(h, envTop);
            }

            //CloudColumn から雲頂のノイズを除いたもの(自己遮蔽の光路で読む点用)
            float4 CloudColumnNoNoise(float m)
            {
                float thick = max(_CloudShape.y - _CloudShape.x, 1e-3);
                return CloudEnvelope(_CloudShape.x + thick * CloudTopRatio(m));
            }

            //柱の形(光源側の雲の量・2D の光学的厚さに使う)を、雲マップの値 m と雲頂のフラクタルノイズの値 fbm(0〜1)から決める。
            //雲頂の高さ = 層の厚さ × CloudTopRatio(m) × lerp(1, 2 × fBm, ノイズの強さ)(fBm の平均は 0.5 なので、平均の高さは変えない)。
            //envTop はノイズだけで上下した上端(ボリューメトリックの密度の分布と、高さで変わる閾値の η の基準)
            float4 CloudColumn(float m, float fbm, out float envTop)
            {
                float thick = max(_CloudShape.y - _CloudShape.x, 1e-3);
                float nz = 1.0;
                if (_CloudForm.y > 0) { nz = lerp(1.0, 2.0 * fbm, saturate(_CloudForm.y)); }
                envTop = _CloudShape.x + max(thick * saturate(nz), 1e-3);
                return CloudEnvelope(_CloudShape.x + thick * saturate(nz * CloudTopRatio(m)));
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

            //雲マップの値の平均 m・2 乗の平均 m2(ミップで読んだ範囲)から、被覆率の smoothstep の幅を両側に広げる量
            //読んだ範囲の値のばらつき σ の分だけ広げ、範囲の中で雲になっている割合の近似にする
            //(ぼかした平均にそのまま閾値を掛けると、輪郭がくっきりし直し、平均が閾値を下回った所では雲が消える)
            //焼き込んでいない雲マップ(_CloudForm.w = 0)は σ がわからないので、ミップの段数で広げる
            float CloudSpread(float m, float m2, float lod)
            {
                if (_CloudForm.w > 0.5)
                {
                    //焼き込んだ雲マップは半精度(RGBAHalf)で、m2 と m² はそれぞれ相対 2^-11 ほど丸まる。
                    //σ² が小さいと差がその誤差に埋もれ、σ がテクセル・ミップごとに 0〜0.03 ほどばらつき、
                    //閾値の幅が揺れて光学的厚さの低い輪郭がちらついていた。誤差の分を引いてから σ にする
                    float var = m2 - m * m - CLOUD_HALF_VAR_EPS * max(m2, m * m);
                    return CLOUD_SIGMA_SPREAD * sqrt(max(var, 0.0));
                }
                return CLOUD_LOD_SPREAD * saturate(lod / CLOUD_LOD_SPREAD_LEVELS);
            }

            //雲マップの値 m での水平方向の密度(0〜1)。spread は CloudSpread
            float CloudCoverage(float m, float spread)
            {
                float lo = 1.0 - _CloudCover.x;
                return smoothstep(lo - spread, lo + max(_CloudCover.y, 1e-3) + spread, m);
            }

            //雲マップの値が mA → mB を一定の割合で動くとみなした、水平方向の密度の平均(smoothstep の積分の閉じた式)
            //小区間の中央の 1 点で読むと、輪郭が小区間ごとの段になり(等比の区切りは平らな層では高さが一定の面に並ぶ)、
            //高さが一定の面に沿った横方向の模様になっていた。両端で読んで間を積分すれば、輪郭が小区間のどこで切れてもその割合だけ雲になる
            float CloudCoverageAvg(float mA, float mB, float spread)
            {
                float a = 1.0 - _CloudCover.x - spread;
                float w = max(_CloudCover.y, 1e-3) + 2.0 * spread;
                float dm = mB - mA;
                if (abs(dm) < 1e-4) { return smoothstep(a, a + w, 0.5 * (mA + mB)); }
                return saturate((SmoothstepIntegral(mB, a, w) - SmoothstepIntegral(mA, a, w)) / dm);
            }

            //---- 読んだ範囲の中で雲のある割合 ----
            //被覆率(CloudCoverage)は読んだ範囲の密度の平均。光学的厚さは τ × 被覆率 ではなく、
            //「割合 f の所に密度 被覆率 / f の雲があり、残りは晴れ」として不透明度 = f (1 - e^(-τ × 被覆率 / f)) にする。
            //τ × 被覆率 のままだと、浅い角度で視線が雲を通る距離が長いと被覆率 0.01 でも不透明になり、
            //ぼかした輪郭が e^(-τ) でくっきりし直して画素より細い縁になり、視点を振るとちらついていた(2D は区間全体を 1 回で通すので最も強い)。
            //値は m ± spread に一様に分布するとみなし、f は閾値(1 - 被覆率)を超える割合。spread = 0(近く)なら f = 1 で従来どおりの薄い縁
            //∫_{-∞}^{x} saturate((y - a) / w) dy
            float RampIntegral(float x, float a, float w)
            {
                float u = saturate((x - a) / w);
                return 0.5 * w * u * u + max(x - (a + w), 0.0);
            }

            float CloudFraction(float m, float spread)
            {
                float a = 1.0 - _CloudCover.x - spread;
                return saturate((m - a) / max(2.0 * spread, 1e-4));
            }

            //読んだ範囲(値は m ± spread に一様に分布するとみなす)の、雲の中心からの度合い r = (x - (1 - 被覆率)) / 被覆率 の平均(閾値より下は 0)。
            //雲の中の密度にこれ / 雲のある割合 を掛け、薄い所は中身も薄くする(被覆率の smoothstep は境界の幅を越えるとすぐ 1 に張り付くので、
            //それだけでは雲マップの値が閾値をわずかに超えた薄い所も中身が濃く、雲頂が高い所まで膜のように残った)。
            //値 m の 1 点ではなく範囲の平均にするのは、遠くで読んだ範囲の平均が閾値を下回っても、範囲の中の雲の濃さを残すため
            float CloudMargin(float m, float spread)
            {
                float lo = 1.0 - _CloudCover.x;
                float s = max(spread, 1e-4);
                float a = max(m + s - lo, 0.0);
                float b = max(m - s - lo, 0.0);
                return 0.5 * (a * a - b * b) / (2.0 * s) / max(_CloudCover.x, 1e-3);
            }

            //値が mA → mB を一定の割合で動くとみなした、雲のある割合の平均
            float CloudFractionAvg(float mA, float mB, float spread)
            {
                float a = 1.0 - _CloudCover.x - spread;
                float w = max(2.0 * spread, 1e-4);
                float dm = mB - mA;
                if (abs(dm) < 1e-4) { return saturate((0.5 * (mA + mB) - a) / w); }
                return saturate((RampIntegral(mB, a, w) - RampIntegral(mA, a, w)) / dm);
            }

            //---- 縁の侵食(3D ノイズ) ----
            //タイル状の 3D ノイズ(反転した Worley ノイズ、0〜1)を、雲マップの水平の座標(風で一緒に流れる)と雲底からの高さで読む。
            //1 タイルは _CloudDetail.x km をマップ 1 枚の大きさを割り切れる数に丸めた大きさ(風のずれの剰余で跳ばないように)。
            //ミップは雲マップの読む範囲(lod)をノイズのテクセルに換算したもので、遠くでは平均に寄る。spreadD は読んだ範囲の中のばらつきの幅の見積もり。
            //雲は 2D の雲マップを持ち上げた形なので、側面は輪郭を鉛直に押し出した壁になり、斜めから見ると縦筋になった。
            //高さで変わる 3D ノイズで縁を削り、側面にも高さ方向の変化を付ける(以前は高さのスライスごとに 2D の雲マップを読んでいた)
            #define CLOUD_DETAIL_SIGMA 0.2 //ノイズの値の標準偏差の目安
            float CloudDetail(float2 uv, float lod, float h, out float spreadD)
            {
                float tile = max(_CloudCover.w, 1e-3);
                float period = max(round(tile / max(_CloudDetail.x, 1e-3)), 1.0);
                float sizeKm = tile / period;
                float3 q = float3(uv.x * period, (h - _CloudShape.x) / sizeKm, uv.y * period);
                float mapTexelKm = tile / max(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w), 1.0);
                float noiseTexelKm = sizeKm / max(_CloudDetailTex_TexelSize.z, 1.0);
                float lodN = max(lod + log2(mapTexelKm / noiseTexelKm), 0.0);
                float d = tex3Dlod(_CloudDetailTex, float4(q, lodN)).r;
                spreadD = CLOUD_DETAIL_SIGMA * sqrt(saturate(1.0 - exp2(-2.0 * lodN)));
                return d;
            }

            //雲マップを UV uv で読み、値 m・smoothstep の幅を広げる量 spread・柱の形 col を返す
            //gx, gy は読む範囲の 2 つの軸(UV)。tex2Dgrad で読み、細長い範囲は異方性フィルタに任せる(焼き込みの anisoLevel)
            //lod は長い方の軸のミップで、雲頂のフラクタルノイズ(フィルタされないので長い方に合わせる)と、焼き込んでいない雲マップの幅に使う
            //焼き込んだ雲マップは R 値・G 値の 2 乗・A 値。焼き込んでいなければ A だけを使い、2 乗の平均は値の 2 乗とみなす
            //高さ h(km)は縁の侵食の 3D ノイズ(_CloudDetail)に使う
            //mShape は雲頂の高さを決める形の値(雲マップをぼかした値と m の小さい方。ぼかさないなら m)、spreadShape はその読んだ範囲の中のばらつきの幅
            //(読む範囲のばらつきから、ぼかす大きさの中のばらつきを分散で引いたもの。読む範囲がぼかす大きさより狭ければ 0)
            void CloudSampleMap(float2 uv, float2 gx, float2 gy, float lod, float h, out float m, out float spread, out float4 col, out float envTop, out float mShape, out float spreadShape)
            {
                float4 c = tex2Dgrad(_CloudMap, uv, gx, gy);
                m = c.a;
                float m2 = _CloudForm.w > 0.5 ? c.g : m * m;
                spread = CloudSpread(m, m2, lod);
                [branch] if (_CloudDetail.x > 0 && _CloudDetail.z > 0)
                {
                    //削る(引くだけ)。縁ほど強く、雲の中心(閾値からの高さ r が 1 / _CloudDetail.w より上)は削らない。
                    //以前は平均からの差を足していたので、晴れた所にも破片の雲が生まれ、被覆率が低くても雲が残りすぎた
                    float lo = 1.0 - _CloudCover.x;
                    float r = saturate((m - lo) / max(_CloudCover.x, 1e-3));
                    float edge = 1.0 - saturate(r * _CloudDetail.w);
                    float sp;
                    float w = _CloudDetail.z * edge;
                    m -= w * CloudDetail(uv, lod, h, sp);
                    //細部は元の雲マップと独立なので、読んだ範囲のばらつきは 2 乗で足す(削る量の分だけ)
                    spread = sqrt(spread * spread + w * w * sp * sp);
                }
                //雲頂の形：ぼかした雲マップ(焼き込んだ雲マップのミップ)。雲頂のフラクタルノイズも同じミップより細かいオクターブは平均に寄せる
                float sl = CloudShapeLod();
                float lodShape = lod;
                mShape = m;
                spreadShape = spread;
                //雲頂のフラクタルノイズ：焼き込んだ雲マップは R に焼いてある(ミップで平均されるので、読んだミップより細かいオクターブは平均に寄る)
                float fbmMap = c.r;
                [branch] if (sl >= 0)
                {
                    lodShape = max(lod, sl);
                    float4 cs = tex2Dlod(_CloudMap, float4(uv, 0, sl));
                    mShape = min(m, cs.a);
                    float spIn = CloudSpread(cs.a, _CloudForm.w > 0.5 ? cs.g : cs.a * cs.a, sl); //ぼかす大きさの中のばらつき
                    spreadShape = sqrt(max(spread * spread - spIn * spIn, 0.0));
                    if (sl > lod) { fbmMap = cs.r; }
                }
                float fbm = 0.5;
                [branch] if (_CloudForm.y > 0)
                {
                    [branch] if (_CloudForm.w > 0.5) { fbm = fbmMap; }
                    else { fbm = CloudFbm(uv, lodShape); }
                }
                col = CloudColumn(mShape, fbm, envTop);
            }

            //視線上の距離 t の点で雲マップを読む(ボリューメトリック。小区間の端点)
            //読む範囲は水平面の上の 2 つの軸：
            //・横(視線に垂直)：距離 t × 画素の角度(視線の向きの微分から求めるので、画素ごとに区間の端が変わっても跳ばない)
            //・縦(視線の進む向き)：次の大きい方
            //    画素の角度だけ視線を上下に振ったときに端点が視線に沿って動く量 t × dlnT × 画素の角度 の水平成分
            //    (端点は区間の端 tS・tE の等比の内分なので、浅い角度では区間の端と一緒に大きく動く。
            //     これを入れないと、雲マップ・ノイズが画面の縦の画素より細かいまま読まれ、視点を上下に振るとちらついていた)
            //    端点の間隔が水平に進む距離(端点の間を直線で補間するので、その間隔より細かい模様は読まない)
            //dlnT は端点の距離の対数の、視線の天頂角に対する変化率。lenSeg は端点の間隔 km
            void CloudSampleAt(float t, float lenSeg, float dlnT, float3 o3, float3 dir, float Rref, float rObs, float mu, float hObs,
                float pixAng, float lodPerKm, float maxDist, out float h, out float m, out float spread, out float4 col, out float fade, out float2 uv, out float envTop, out float mShape, out float spreadShape)
            {
                h = CloudHeightAt(t, rObs, mu, hObs);
                float3 p = o3 + dir * t;
                float rP = max(length(p), 1e-3);
                float3 n = p / rP;
                float cosV = dot(dir, n);
                float sinV = sqrt(saturate(1.0 - cosV * cosV));
                //水平面の上の、視線の進む向き eR とそれに垂直な向き eL(真上・真下を見るときは向きによらないので適当な向き)
                float3 eR = sinV > 1e-4 ? (dir - n * cosV) / sinV : normalize(cross(n, float3(1, 0, 0)));
                float3 eL = cross(n, eR);
                float tPix = max(t, 1e-6) * pixAng;
                float latKm = tPix;
                float radKm = max(max(tPix, tPix * dlnT * sinV), lenSeg * sinV);
                float uvPerKm = (Rref / rP) / max(_CloudCover.w, 1e-3); //CloudUV の水平の座標の縮尺
                float2 gx = eL.xz * (latKm * uvPerKm);
                float2 gy = eR.xz * (radKm * uvPerKm);
                float lod = clamp(log2(max(radKm * lodPerKm, 1.0)), 0.0, 12.0);
                uv = CloudUV(p, Rref);
                CloudSampleMap(uv, gx, gy, lod, h, m, spread, col, envTop, mShape, spreadShape);
                fade = 1.0 - smoothstep(0.6 * maxDist, maxDist, t);
            }

            //太陽方向の自己遮蔽：点(雲マップの UV uv・高さ h km)から光源の水平の向き(sunUVPerKm：1 km 進むときの UV)へ進む光路を、
            //水平の距離 s ごとの区間に分け、2 区間目以降の雲の量(区間の中央で読んだ雲マップの密度 × 光路がその区間で通る高さの範囲の分布の積分)を返す。
            //1 区間目 [0, s] は呼ぶ側がその点の値で求める。最後の区間は雲頂まで。光路の高さは水平の距離 × tanE だけ上がる
            //(真上の雲の量 / cos だけだと、太陽と反対を向いた側面も逆光の厚い雲も同じだけ照らされ、太陽から遠い雲まで一様に明るかった)
            float CloudShadowExtra(float2 uv, float h, float2 sunUVPerKm, float tanE, float s, float lod)
            {
                float sum = 0.0;
                [unroll]
                for (int j = 1; j < CLOUD_SHADOW_TAPS; j++)
                {
                    float hLo = h + j * s * tanE;
                    if (hLo >= _CloudShape.y) { break; }
                    float hHi = (j == CLOUD_SHADOW_TAPS - 1) ? _CloudShape.y + 1.0 : h + (j + 1) * s * tanE;
                    float2 uvT = uv + sunUVPerKm * ((j + 0.5) * s); //縁の侵食は光路の点では省く(粗いミップで読むので細部はほぼ平均になる)
                    float4 c = tex2Dlod(_CloudMap, float4(uvT, 0, lod));
                    float m = c.a;
                    float m2 = _CloudForm.w > 0.5 ? c.g : m * m;
                    float spr = CloudSpread(m, m2, lod);
                    float cov = CloudCoverage(m, spr);
                    if (cov <= 0) { continue; }
                    cov *= saturate(CloudMargin(m, spr) / max(CloudFraction(m, spr), 1e-4)); //薄い所は中身も薄い
                    //柱の形は雲頂のノイズを省く(光路の区間の間隔までぼかして読むので、ノイズの細かいオクターブはほぼ平均になる。負荷を抑える)
                    float sl = CloudShapeLod();
                    float mS = m;
                    [branch] if (sl > lod) { mS = min(m, tex2Dlod(_CloudMap, float4(uvT, 0, sl)).a); }
                    float4 col = CloudColumnNoNoise(mS);
                    sum += cov * max(CloudProfileIntegral(hHi, col) - CloudProfileIntegral(hLo, col), 0.0);
                }
                return sum;
            }

            //点(高さ hKm、海抜0基準)に光源 k から届く光(色 × 強さ × 太陽側の大気の透過率 × 影)・位相関数・cos(光源の天頂角)
            //位相関数は掛けずに別に返す(散乱して届く光は等方なので位相関数を掛けない)
            //nP は点の向き(惑星の中心から)、floorH は見えない底から基準面までの高さ / H
            float3 CloudLightIn(int k, float3 nP, float hKm, float3 dir, float X, float H, float floorH, float3 tauZ, float density, float g, out float cosSun, out float phase)
            {
                cosSun = 1;
                phase = 1;
                float3 lightDir;
                float3 lightCol;
                float intensity;
                if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { return 0; }

                float hH = max(hKm / H + floorH, 0.0); //見えない底からの高さ / H(|p| - 半径 は桁落ちするので高さから)
                float rH = X + hH;
                cosSun = dot(nP, lightDir);
                //惑星の影：影の境目の高さより下は影(境目をぼかす)
                float lit = smoothstep(-CLOUD_SHADOW_SOFT, CLOUD_SHADOW_SOFT, hH - ShadowHeight(X, cosSun));
                if (lit <= 0) { return 0; }

                float3 tau = tauZ * density * ChapmanColumn(X, hH, cosSun);
                [unroll]
                for (int j = 0; j < MAX_ABSORB_LAYER; j++)
                {
                    float r1, r2, soft1, soft2;
                    float3 layerTau;
                    if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
                    tau += LayerTau(r1, r2, soft1, soft2, layerTau, rH, cosSun, 0.0, FAR_DISTANCE) * density;
                }
                float3 sunTrans = exp(-min(max(tau, 0.0), MAX_EXPONENT));
                phase = lerp(CloudHG(g, dot(dir, lightDir)), 1.0, saturate(_CloudLight.x));
                return StE_Finite(lightCol * intensity * sunTrans * lit);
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
                float hObs = max(alt, -floorH) * H; //観測者の高さ km(海抜0基準。rObs - Rref は桁落ちするので alt から求める)

                //地面(見えない底)に当たる距離 km
                float tGroundH = StE_GroundHitDistance(X, h0, mu);
                bool isGroundHit = tGroundH >= 0;
                float tGround = isGroundHit ? tGroundH * H : FAR_DISTANCE;

                //視線が雲の殻 [Rb, Rt] を通る最初の区間 [tS, tE]
                float Rb = Rref + _CloudShape.x;
                float topH = max(_CloudShape.y, _CloudShape.x + 1e-3); //上端の高さ km(Rt - Rref は桁落ちするので直接持つ)
                float Rt = Rref + topH;
                float bN, bF, tN, tF;
                bool hasB = CloudSphereHit(rObs, mu, hObs - _CloudShape.x, Rb, bN, bF);
                bool hasT = CloudSphereHit(rObs, mu, hObs - topH, Rt, tN, tF);
                float tS = 0.0;
                float tE = 0.0;
                //区間の端の距離の対数の、視線の天頂角に対する変化率 |d ln t / dθ|(雲マップを読む範囲の縦の軸に使う)
                //球との交点は |dt/dμ| = rObs t / √D(√D は 2 つの解の差の半分)、|dμ/dθ| = √(1 - μ²) から rObs √(1 - μ²) / √D
                float sinMu = sqrt(saturate(1.0 - mu * mu));
                float dlnB = rObs * sinMu / max(0.5 * (bF - bN), 1e-3);
                float dlnTop = rObs * sinMu / max(0.5 * (tF - tN), 1e-3);
                float dlnS = 0.0;
                float dlnE = 0.0;
                if (hObs < _CloudShape.x) //雲の下：内側の球を出てから外側の球を出るまで
                {
                    tS = bF;
                    tE = tF;
                    dlnS = dlnB;
                    dlnE = dlnTop;
                }
                else if (hObs <= topH) //雲の中：内側の球に当たるか外側の球を出るまで
                {
                    bool isBase = hasB && bN > 0;
                    tE = isBase ? bN : tF;
                    dlnE = isBase ? dlnB : dlnTop;
                }
                else if (hasT && tN > 0) //雲の上：外側の球に入ってから、内側の球に当たるか外側の球を出るまで
                {
                    bool isBase = hasB && bN > 0;
                    tS = tN;
                    tE = isBase ? bN : tF;
                    dlnS = dlnTop;
                    dlnE = isBase ? dlnB : dlnTop;
                }
                float maxDist = max(_CloudLight.z, 1e-3);
                if (maxDist < min(tE, tGround)) { dlnE = 0.0; } //最大の距離で切る：視線の向きによらない
                else if (tGround < tE)
                {
                    //地面(見えない底)で切る：底の球との交点(rObs² - 底の半径² = h0 (2X + h0) H²)
                    float bG = rObs * mu;
                    float sqG = sqrt(max(bG * bG - h0 * (2.0 * X + h0) * H * H, 0.0));
                    dlnE = rObs * sinMu / max(sqG, 1e-3);
                }
                tE = min(tE, min(tGround, maxDist));
                bool isHit = tE > tS;

                //代表点：2D は殻の中央の高さの球との交点(区間の中になければ区間の中点)、ボリューメトリックは区間の中点
                //雲マップのミップの勾配は分岐の外で求める(当たらない画素も区間の端から連続な点にする)
                float tR = 0.5 * (tS + max(tE, tS));
#ifndef _CLOUD_VOLUME
                {
                    float Rm = 0.5 * (Rb + Rt);
                    float mN, mF;
                    if (CloudSphereHit(rObs, mu, hObs - (0.5 * (_CloudShape.x + topH)), Rm, mN, mF))
                    {
                        float tm = (hObs < 0.5 * (_CloudShape.x + topH)) ? mF : mN;
                        if (tm >= tS && tm <= tE) { tR = tm; }
                    }
                }
#endif
                float3 o3 = float3(0, rObs, 0);
                float3 pR = o3 + dir * tR;
                float texN = max(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w), 1.0);
                float lodPerKm = texN / max(_CloudCover.w, 1e-3); //1 km あたりのミップ 0 のテクセル数
#ifdef _CLOUD_VOLUME
                //画素の角度は視線の向きの微分から求める(代表点の UV の微分は、地平線の近くで区間の端が画素ごとに変わると跳び、
                //2×2 画素の組ごとにミップが変わってちらついていた)
                float3 dirDx = ddx(dir);
                float3 dirDy = ddy(dir);
                float pixAng = sqrt(max(max(dot(dirDx, dirDx), dot(dirDy, dirDy)), 1e-14));
#else
                float2 uvR = CloudUV(pR, Rref);
                float2 uvDx = ddx(uvR);
                float2 uvDy = ddy(uvR);
                float lod = 0.5 * log2(max(max(dot(uvDx, uvDx), dot(uvDy, uvDy)), 1e-12)) + log2(texN);
                lod = clamp(lod, 0.0, 12.0);
#endif

                if (!isHit || _CloudCover.x <= 0) { return 0; }

#ifdef _CLOUD_VOLUME
                //ボリューメトリック：区間 [tS, tE] を、観測者からの距離に比例して広がる間隔(等比)で n 個の小区間に分ける
                //観測者が雲の中にいる(tS = 0)ときは CLOUD_NEAR_KM から等比に広げ、最初の [0, CLOUD_NEAR_KM] も 1 つの小区間にする
                int steps = (int)clamp(_CloudSteps, 2.0, (float)CLOUD_MAX_STEPS);
                int n = min(steps * CLOUD_SAMPLES_PER_STEP, CLOUD_MAX_SAMPLES);
                float tA = max(tS, min(CLOUD_NEAR_KM, 0.5 * tE));
                bool hasNear = tA > tS; //最初の [tS, tA] を別の小区間にする
                int nGeo = hasNear ? n - 1 : n;
                float logRatio = log(max(tE, tA * 1.0001) / tA) / nGeo; //小区間ごとの距離の比の対数
                float gap = exp(logRatio) - 1.0; //端点の間隔 / 距離
                float nearLen = hasNear ? tA - tS : 0.0;

                //晴れた区間を飛ばす：区間を等比の番号で CLOUD_SKIP_CHUNKS 個に分け、焼き込んだ雲マップの B(値の最大のミップ。周りの 3×3 に広げてある)を
                //その区間が水平に動く範囲と読む範囲(画素・端点の間隔)を覆う段で 1 回ずつ読み、閾値より十分低ければ晴れとみなす(skipMask のビット)。
                //高さで上がる閾値・縁の侵食・形の値は雲マップの値を下げるだけなので、最大が閾値より下なら雲はない。
                //晴れた所の画素も雲マップの読み取り・自己遮蔽・光源の計算を最後まで回していたので、青空ほど重かった
                uint skipMask = 0u;
                float invChunk = (float)CLOUD_SKIP_CHUNKS / max(logRatio * nGeo, 1e-6);
                [branch] if (_CloudForm.w > 0.5)
                {
                    float thr = 1.0 - _CloudCover.x - CLOUD_SKIP_MARGIN;
                    float dlnMax = max(1.0, max(dlnS, dlnE));
                    [unroll]
                    for (int ck = 0; ck < CLOUD_SKIP_CHUNKS; ck++)
                    {
                        float t0 = (ck == 0) ? tS : tA * exp(logRatio * nGeo * ck / (float)CLOUD_SKIP_CHUNKS);
                        float t1 = (ck == CLOUD_SKIP_CHUNKS - 1) ? tE : tA * exp(logRatio * nGeo * (ck + 1) / (float)CLOUD_SKIP_CHUNKS);
                        float2 uv0 = CloudUV(o3 + dir * t0, Rref);
                        float2 uv1 = CloudUV(o3 + dir * t1, Rref);
                        float footKm = max(max(t1 * pixAng * dlnMax, t1 * gap), nearLen);
                        float extTex = length(uv1 - uv0) * texN + 2.0 * footKm * lodPerKm;
                        float lodC = min(ceil(log2(max(extTex, 1.0))), 14.0); //整数の段で読む(隣の段と混ぜない)
                        float bMax = tex2Dlod(_CloudMap, float4(0.5 * (uv0 + uv1), 0, lodC)).b;
                        if (bMax < thr) { skipMask |= (1u << ck); }
                    }
                    if (skipMask == (1u << CLOUD_SKIP_CHUNKS) - 1u) { return 0; } //視線の区間全体が晴れ
                }
#endif

                //消散係数(km⁻¹)。高さ方向の分布の積分(実効の厚さ)で割り、鉛直の合計を光学的厚さにする
                float thick = topH - _CloudShape.x;
                float thickEff = max(thick - 0.5 * (min(_CloudShape.z, 0.5 * thick) + min(_CloudShape.w, 0.5 * thick)), 1e-3);
                float sigma = max(_CloudCover.z, 0.0) / thickEff;
                float3 albedo = saturate(_CloudScatter.rgb);
                float g = clamp(_CloudScatter.a, -0.99, 0.99);
                float sunTauScale = saturate(1.0 - dot(albedo, 1.0 / 3.0) * g); //多重散乱の近似(光源側の τ を縮める)

                //光源ごとの、雲に届く光(色 × 強さ × 大気の透過率 × 影 × 位相関数)と cos(光源の天頂角)
                //ボリューメトリックは区間の手前(tS)と奥(tE)の 2 点で求め、その間は距離で補間する。2D は代表点の 1 点
                //(代表点 1 点だけだと、地平線の近くで手前の雲と代表点が 100 km 以上離れ、代表点が画素ごとに跳ぶと影・赤化も跳んでいた)
#ifdef _CLOUD_VOLUME
                float tL0 = tS;
                float tL1 = tE;
#else
                float tL0 = tR;
                float tL1 = tR;
#endif
                float3 pL0 = o3 + dir * tL0;
                float3 pL1 = o3 + dir * tL1;
                float hL0 = CloudHeightAt(tL0, rObs, mu, hObs);
                float hL1 = CloudHeightAt(tL1, rObs, mu, hObs);
                float3 lightN[MAX_LIGHT_SOURCE];
                float3 lightF[MAX_LIGHT_SOURCE];
                float cosN[MAX_LIGHT_SOURCE];
                float cosF[MAX_LIGHT_SOURCE];
                float phaseK[MAX_LIGHT_SOURCE]; //位相関数(視線と光源の向きだけで決まるので区間の手前と奥で同じ)
                [unroll]
                for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
                {
                    lightN[k] = CloudLightIn(k, normalize(pL0), hL0, dir, X, H, floorH, tauZ, density, g, cosN[k], phaseK[k]);
#ifdef _CLOUD_VOLUME
                    float phaseF;
                    lightF[k] = CloudLightIn(k, normalize(pL1), hL1, dir, X, H, floorH, tauZ, density, g, cosF[k], phaseF);
#else
                    lightF[k] = lightN[k];
                    cosF[k] = cosN[k];
#endif
                }
                float3 ambient = max(_CloudAmbient.rgb, 0.0) * max(_CloudLight.y, 0.0);

                //太陽方向の自己遮蔽は最も明るい光源(0 番)だけ(ほかの光源は真上の雲の量 / cos のまま)。光源が真上なら真上の量で正しいので使わない
                float shS = max(_CloudShadow.y, 0.01); //光路を分ける水平の間隔 km
                float2 sunUVPerKm = 0;
                bool isShadow = false;
                {
                    float3 shDir;
                    float3 shCol;
                    float shInt;
                    if (_CloudShadow.x > 0.5 && StE_GetAtmLight(0, shDir, shCol, shInt))
                    {
                        float lh = length(shDir.xz);
                        isShadow = lh > 1e-3;
                        sunUVPerKm = shDir.xz / max(lh, 1e-3) / max(_CloudCover.w, 1e-3);
                    }
                }
                //光路の点のミップの段：区間の間隔と、その端点で読む範囲(画素の大きさ・端点の間隔)の大きい方までぼかす
                //(間隔だけで決めると、遠くの端点では隣の画素が離れたテクセルを細かい段で読み、視点を振るとテクスチャのキャッシュが外れて負荷が跳んだ)
                float shLod = clamp(log2(max(shS * lodPerKm, 1.0)), 0.0, 12.0);

                float3 radiance = 0;
                float trans = 1.0; //雲の透過率(灰色)
                float tView = tR; //視線側の大気の透過率を求める距離

#ifdef _CLOUD_VOLUME
                //雲マップは小区間の端点で読み(隣の小区間と共有するので n + 1 回)、その間は値が直線で変わるとみなして被覆率を積分する。
                //柱の形も端点の値の平均なので、小区間の境目で密度が跳ばない。光源側の光学的厚さは密度と同じ小区間の被覆率・柱の形で求める
                //(小区間の分け方 n・tA・logRatio などは、晴れた区間を飛ばす判定の前に求めてある)
                float invSpan = 1.0 / max(tE - tS, 1e-3);

                //端点の値(a：小区間の始点、b：終点)。始点は晴れた区間を飛ばした後に読み直すので、aValid が false のときに読む
                float ta = tS;
                float ha = 0, ma = 0, sa = 0, fa = 0, ra = 0;
                float4 ca = 0;
                //端点の距離の対数は区間の端の等比の内分 ln t_k = (1 - f) ln tA + f ln tE なので、変化率も同じ割合で混ぜる
                //(観測者が雲の中にいるときの tA = CLOUD_NEAR_KM は向きによらない)
                float dlnA = hasNear ? 0.0 : dlnS;
                float2 uva = 0;
                float ea = 0; //ノイズで上下した上端
                float msa = 0, ssa = 0; //雲頂の高さを決める形の値とそのばらつきの幅
                bool aValid = false;
                float fka = 0.0; //始点の等比の内分の割合
                //区切りのずらし：画素ごとのブルーノイズで、内側の端点を区切り 1 つ分の幅(-0.5〜0.5)の中でずらす(全端点で同じ量なので順序は保つ)
                float jit = 0.0;
                if (_CloudJitter > 0)
                {
                    float2 px = floor(i.vertex.xy) + 0.5;
                    float bn = tex2Dlod(_CloudNoise, float4(px * _CloudNoise_TexelSize.xy, 0, 0)).r;
                    //フレームごとに黄金比ずつ足す(どの画素も 1 周で区切りの幅を一様に巡る)。番号は 90 fps 相当の時刻を 4096 で剰余を取り、掛け算の桁落ちを避ける
                    if (_CloudJitterAnim > 0.5) { bn = frac(bn + 0.618034 * fmod(floor(_Time.y * 90.0), 4096.0)); }
                    jit = (bn - 0.5) * _CloudJitter;
                }
                //自己遮蔽：端点での光源の高度の tan(区間の手前と奥の cos を距離で補間)と、2 区間目以降の雲の量(始点は読み直すときに求める)
                float tanA = 0.0;
                float exA = 0.0;
                float wSum = 0.0; //視線側の大気の透過率を求める距離の重み(各小区間の見えている不透明度)
                float twSum = 0.0;
                [loop]
                for (int si = 0; si < CLOUD_MAX_SAMPLES; si++)
                {
                    if (si >= n || trans < CLOUD_MIN_TRANS) { break; }
                    int ki = si + 1; //終点の番号
                    int gi = hasNear ? ki - 1 : ki; //等比の番号(0 が tA、nGeo が tE)
                    float gj = (ki == n || gi == 0) ? (float)gi : gi + jit; //内側の端点だけずらす
                    float tb = (ki == n) ? tE : tA * exp(logRatio * gj);
                    float fk = gj / nGeo; //等比の内分の割合
                    //晴れた区間：小区間が掛かる区間がすべて晴れなら、雲マップを読まずに進む(始点は次に読み直す)
                    if (skipMask != 0u)
                    {
                        int c0 = ta <= tA ? 0 : min((int)(log(ta / tA) * invChunk), CLOUD_SKIP_CHUNKS - 1);
                        int c1 = tb <= tA ? 0 : min((int)(log(tb / tA) * invChunk), CLOUD_SKIP_CHUNKS - 1);
                        uint need = ((2u << (uint)(c1 - c0)) - 1u) << (uint)c0;
                        if ((skipMask & need) == need)
                        {
                            ta = tb;
                            fka = fk;
                            aValid = false;
                            continue;
                        }
                    }
                    //始点を読む(最初の小区間と、晴れた区間の後)
                    [branch] if (!aValid)
                    {
                        float dlnAk = (ta <= tA) ? dlnA : lerp(dlnA, dlnE, fka);
                        CloudSampleAt(ta, max(ta * gap, nearLen), dlnAk, o3, dir, Rref, rObs, mu, hObs, pixAng, lodPerKm, maxDist, ha, ma, sa, ca, fa, uva, ea, msa, ssa);
                        ra = CloudMargin(ma, sa); //雲の中心からの度合い(高さで上がる閾値を引く前の値で求める)
                        ma = CloudHeightValue(ma, msa, sa, ssa, ha, ea, sa); //高さで上がる閾値の分を引いた値で被覆率を求める
                        float cosA0 = lerp(cosN[0], cosF[0], saturate((ta - tS) * invSpan));
                        tanA = cosA0 / max(sqrt(saturate(1.0 - cosA0 * cosA0)), 1e-3);
                        exA = 0.0;
                        //条件演算子 ?: は両辺を計算するので、OFF のときに雲マップを読まないよう if で分ける
                        [branch] if (isShadow)
                        {
                            float lodA = max(shLod, log2(max(max(ta * pixAng, max(ta * gap, nearLen)) * lodPerKm, 1.0)));
                            exA = CloudShadowExtra(uva, ha, sunUVPerKm, max(tanA, 0.0), shS, min(lodA, 12.0)) * fa;
                        }
                        aValid = true;
                    }
                    float hb, mb, sb, fb;
                    float4 cb;
                    float2 uvb;
                    float eb;
                    float msb, ssb;
                    CloudSampleAt(tb, max(tb * gap, nearLen), lerp(dlnA, dlnE, fk), o3, dir, Rref, rObs, mu, hObs, pixAng, lodPerKm, maxDist, hb, mb, sb, cb, fb, uvb, eb, msb, ssb);
                    float rb = CloudMargin(mb, sb);
                    mb = CloudHeightValue(mb, msb, sb, ssb, hb, eb, sb);
                    float cosB0 = lerp(cosN[0], cosF[0], saturate((tb - tS) * invSpan));
                    float tanB = cosB0 / max(sqrt(saturate(1.0 - cosB0 * cosB0)), 1e-3);
                    float exB = 0.0;
                    [branch] if (isShadow)
                    {
                        float lodB = max(shLod, log2(max(max(tb * pixAng, max(tb * gap, nearLen)) * lodPerKm, 1.0)));
                        exB = CloudShadowExtra(uvb, hb, sunUVPerKm, max(tanB, 0.0), shS, min(lodB, 12.0)) * fb;
                    }

                    float dt = tb - ta;
                    float t = 0.5 * (ta + tb);
                    float4 colS = 0.5 * (ca + cb); //小区間の柱の形(両端の平均)
                    float spreadS = 0.5 * (sa + sb);
                    float covD = CloudCoverageAvg(ma, mb, spreadS); //読んだ範囲の密度の平均
                    float frac = max(CloudFractionAvg(ma, mb, spreadS), covD); //雲のある割合
                    float cov = frac > 0 ? covD / frac : 0.0; //雲のある所の密度
                    cov *= frac > 0 ? saturate(0.5 * (ra + rb) / frac) : 0.0; //薄い所は中身も薄くする(雲の中の中心からの度合い。光源側の雲の量にも効く)
                    float cover = frac * (0.5 * (fa + fb)); //不透明度に掛ける割合(最大の距離の手前で消す分を含む)
                    //密度の高さ方向の分布はノイズで上下した層全体(上ほど細くするのは高さで上がる閾値が受け持つ)
                    float4 envS = CloudEnvelope(0.5 * (ea + eb));
                    float dens = (cov > 0 && cover > 0) ? cov * CloudProfileAvg(ta, tb, ha, hb, rObs, mu, hObs, envS) : 0.0;
                    //光源側：小区間の両端からその柱の雲頂までの鉛直の光学的厚さ(雲マップの値は上まで同じとみなす。高さ方向は分布の積分の差)
                    //被覆率・柱の形は密度と同じ小区間の値を使う。端点の被覆率を使うと、雲の縁の外にある端点は「上に雲がない」として
                    //日向の明るさになり、浅い角度で視点を振って端点が縁をまたぐたびに明るさが跳んで、ちらついていた
                    float colTop = CloudProfileIntegral(colS.y, colS);
                    float aboveS = sigma * cov * max(colTop - CloudProfileIntegral(ha, colS), 0.0) * sunTauScale;
                    float aboveE = sigma * cov * max(colTop - CloudProfileIntegral(hb, colS), 0.0) * sunTauScale;
                    //自己遮蔽(光源 0 番)：1 区間目(水平に shS 進むまで)はこの小区間の雲、2 区間目以降は光源の方向で読んだ雲
                    float aboveS0 = sigma * sunTauScale * (cov * max(CloudProfileIntegral(ha + shS * max(tanA, 0.0), colS) - CloudProfileIntegral(ha, colS), 0.0) + exA);
                    float aboveE0 = sigma * sunTauScale * (cov * max(CloudProfileIntegral(hb + shS * max(tanB, 0.0), colS) - CloudProfileIntegral(hb, colS), 0.0) + exB);
                    tanA = tanB;
                    exA = exB;
                    ta = tb;
                    fka = fk;
                    ha = hb;
                    ma = mb;
                    ra = rb;
                    sa = sb;
                    fa = fb;
                    ca = cb;
                    ea = eb;
                    if (dens <= 0) { continue; }

                    float tauStep = sigma * dens * dt; //雲のある所の光学的厚さ
                    float aIn = 1.0 - exp(-min(tauStep, MAX_EXPONENT));
                    float a = cover * aIn;
                    //光源側の光学的厚さは小区間の両端の間を直線とみなし、小区間の中の散乱光を解析的に積分する(StEDisk の体積描画と同じ)。
                    //光学的に厚い雲では散乱光のほとんどが光源側の表面の薄い層から来るので、中央の 1 点で光源側の減衰を読むと、
                    //どの小区間の中央が雲頂の近くに来るかで明るさが跳び、小区間の区切りに沿った水平な線になっていた
                    float sL = saturate((t - tS) * invSpan);
                    //雲の中を散乱しながら抜けて小区間に届く光の割合(上にある雲の τ は小区間の中央の値。e^(-τ) ほど急に変わらないので 1 点でよい)
                    float upMid = 0.5 * (aboveS + aboveE);
                    float diffT = CloudDiffuseTrans(upMid);
                    float3 inScatter = 0;
                    [unroll]
                    for (int k2 = 0; k2 < MAX_LIGHT_SOURCE; k2++)
                    {
                        float cosL = lerp(cosN[k2], cosF[k2], sL);
                        float invCos = 1.0 / max(cosL, CLOUD_MIN_COS_SUN);
                        bool isSh = isShadow && k2 == 0;
                        float tauA = (isSh ? aboveS0 : aboveS) * invCos;
                        float tauB = (isSh ? aboveE0 : aboveE) * invCos;
                        float3 lightK = lerp(lightN[k2], lightF[k2], sL);
                        //直接光の単一散乱：∫0^ℓ ρ e^(-ρs) e^(-(τA + (τB - τA) s / ℓ)) ds = e^(-τA) τK (1 - e^(-x)) / x、x = τK + τB - τA(τK = ρℓ)
                        float x = tauStep + tauB - tauA;
                        float gK = abs(x) < 1e-4 ? tauStep * (1.0 - 0.5 * x) : tauStep * (1.0 - exp(-clamp(x, -MAX_EXPONENT, MAX_EXPONENT))) / x;
                        inScatter += lightK * (phaseK[k2] * exp(-min(tauA, MAX_EXPONENT)) * gK);
                        //散乱して届く光：直接光から消えた分のうち、雲の中を散乱しながら抜けた割合 T_d(等方。上面からの入射は cos に比例)
                        float lost = 1.0 - exp(-min(upMid * invCos, MAX_EXPONENT));
                        inScatter += lightK * (CLOUD_DIFFUSE_GAIN * saturate(cosL) * lost * diffT * aIn);
                    }
                    //環境光：上から来る空の光が、上にある雲を散乱しながら抜けた分(雲の底ほど、厚い雲ほど暗い)
                    inScatter += ambient * (diffT * aIn);

                    float w = trans * a;
                    wSum += w;
                    twSum += w * t;
                    radiance += trans * albedo * cover * StE_Finite(inScatter);
                    trans *= 1.0 - a;
                }
                //視線側の大気は、見えている雲の不透明度で重み付けした平均の距離で求める(手前の雲が奥の代表点のかすみで消えないように)
                if (wSum > 1e-6) { tView = twSum / wSum; }
#else
                //2D：殻の中央の高さで雲マップを 1 回読み、区間の長さ × 平均の消散係数を光学的厚さにする
                {
                    //柱の形はボリューメトリックと同じ(雲頂が低い柱ほど光学的厚さが小さい)。平均の消散係数 = σ × 柱の分布の積分 / 殻の厚さ
                    float m, spread;
                    float4 col;
                    float envTop2, mShape2, spreadShape2;
                    CloudSampleMap(uvR, uvDx, uvDy, lod, CloudHeightAt(tR, rObs, mu, hObs), m, spread, col, envTop2, mShape2, spreadShape2);
                    float covD = CloudCoverage(m, spread); //読んだ範囲の密度の平均
                    float frac = max(CloudFraction(m, spread), covD); //雲のある割合
                    float cov = frac > 0 ? covD / frac : 0.0; //雲のある所の密度
                    cov *= frac > 0 ? saturate(CloudMargin(m, spread) / frac) : 0.0; //薄い所は中身も薄くする
                    float cover = frac * (1.0 - smoothstep(0.6 * maxDist, maxDist, tR));
                    float colInt = CloudProfileIntegral(col.y, col);
                    float tauPath = sigma * (colInt / thick) * cov * (tE - tS);
                    //光源側：柱の中央から雲頂までの平均の光学的厚さ
                    float above = 0.5 * sigma * colInt * cov * sunTauScale;
                    float diffT = CloudDiffuseTrans(above);
                    //自己遮蔽(光源 0 番)：代表点(殻の中央の高さ)から光源の方向へ
                    float tan0 = cosN[0] / max(sqrt(saturate(1.0 - cosN[0] * cosN[0])), 1e-3);
                    tan0 = max(tan0, 0.0);
                    float above0 = above;
                    [branch] if (isShadow)
                    {
                        above0 = sigma * sunTauScale * (cov * max(CloudProfileIntegral(hL0 + shS * tan0, col) - CloudProfileIntegral(hL0, col), 0.0)
                            + CloudShadowExtra(uvR, hL0, sunUVPerKm, tan0, shS, max(shLod, lod)));
                    }
                    float3 inScatter = 0;
                    [unroll]
                    for (int k2 = 0; k2 < MAX_LIGHT_SOURCE; k2++)
                    {
                        float direct = exp(-min((k2 == 0 ? above0 : above) / max(cosN[k2], CLOUD_MIN_COS_SUN), MAX_EXPONENT));
                        inScatter += lightN[k2] * (phaseK[k2] * direct + CLOUD_DIFFUSE_GAIN * saturate(cosN[k2]) * (1.0 - direct) * diffT);
                    }
                    inScatter += ambient * diffT;
                    float a = cover * (1.0 - exp(-min(tauPath, MAX_EXPONENT)));
                    radiance = albedo * inScatter * a;
                    trans = 1.0 - a;
                }
#endif
                float alpha = 1.0 - trans;
                if (alpha <= 1e-4) { return 0; }

                //視線側：観測者から tView までの大気(+ 吸収層)の透過率。遠い雲ほど空のかすみに溶ける
                float tRH = tView / H;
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

                //雲より手前の空の散乱光：雲は背後のもの(描画済みの空・天体・星)を不透明度の分だけ隠すが、手前の大気の散乱光は隠さない。
                //合成で背後を不透明度の分だけ消すので、消える空のうち手前の分を足し戻す。
                //空の散乱光は視線上で透過率の減り方に比例して生まれるとみなし、手前の分 = 空の散乱光 × (1 - 雲までの透過率) / (1 - 視線全体の透過率)
                //(以前は不透明度に雲までの透過率を掛けて手前の空を残していたので、背後の太陽・月まで 1 - 透過率 の分だけ透けていた)
                float tEndH = isGroundHit ? tGroundH : 1e6;
                float totalColumn = max(ViewColumnFunc(X, rObsH, mu, 0.0, isGroundHit) - ViewColumnFunc(X, rObsH, mu, tEndH, isGroundHit), 0.0);
                float3 totalTau = tauZ * density * totalColumn;
                [unroll]
                for (int j3 = 0; j3 < MAX_ABSORB_LAYER; j3++)
                {
                    float r1, r2, soft1, soft2;
                    float3 layerTau;
                    if (!GetAbsorbLayer(j3, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
                    totalTau += LayerTau(r1, r2, soft1, soft2, layerTau, rObsH, mu, 0.0, tEndH) * density;
                }
                float3 totalTrans = exp(-min(max(totalTau, 0.0), MAX_EXPONENT));
                float3 frontFrac = saturate((1.0 - viewTrans) / max(1.0 - totalTrans, 1e-6));
                float3 skyFront = StE_Finite(StE_AtmRadiance(dir, float3(0, 1, 0), h0) * frontFrac) * (_Exposure * _Brightness);

                float fade = saturate(_CloudFade);
                alpha = saturate(alpha * fade);
                float3 colOwn = StE_Finite(radiance * viewTrans) * (_Brightness * _CloudBrightness * fade); //雲自身の光(かすみの透過率を掛けた分)
                float3 colHaze = skyFront * alpha; //雲より手前の空の散乱光
                float3 col = colOwn + colHaze;
                //トーン：天体・地上と同じ圧縮(whiteKnee から outputMax へなめらかに近づける)。ただし白へは寄せない(StE_ObserverCompress)
                //乗算済みの色を一度アルファで割って戻してから圧縮し、アルファを掛け直す(縁の薄い所だけ圧縮が弱くならないように)
                //(空と同じ StE_ObserverSky では上限を超えた所を切るだけで、空より明るい雲が平らな白になって浮いていた。
                // StE_ObserverOutput は明順応限界を超えると白へ寄せるので、昼の雲が光源の色によらず白くなっていた)
                //手前の空の散乱光の割合が多いほど、空と同じ StE_ObserverSky(WhiteKnee の圧縮をしない)へ寄せる
                //(圧縮したままだと、かすみで空と同じ色になった遠い雲が、空が WhiteKnee より明るい所で空より暗く出て、地平線の近くで雲の層の境目が残った)
                float3 colUn = col / max(alpha, 1e-4);
                const float3 lumW = float3(0.2126, 0.7152, 0.0722);
                float lOwn = dot(max(colOwn, 0.0), lumW);
                float lHaze = dot(max(colHaze, 0.0), lumW);
                float wOwn = lOwn / max(lOwn + lHaze, 1e-8);
                float3 toned = lerp(StE_ObserverSky(colUn), StE_ObserverCompress(colUn), wOwn);
                return float4(toned * alpha, alpha);
            }
            ENDCG
        }
    }
}
