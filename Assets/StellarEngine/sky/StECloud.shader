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
        _CloudDirTex ("Direction Texture", 2D) = "black" {} //方向テクスチャ(_CLOUD_DIRTEX のとき)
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
            //雲を方向テクスチャから読む(StarSystemManager の isUseCloudDirTex。ボリューメトリックのとき)
            #pragma multi_compile_local __ _CLOUD_DIRTEX

            #include "StECloudCore.cginc" //雲の計算の本体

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

            sampler2D _CloudDirTex; //方向テクスチャ(_CLOUD_DIRTEX のとき。StarSystemManager が設定する)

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
#ifdef _CLOUD_DIRTEX
                //方向テクスチャ(StECloudDirCompute → StECloudDirAccum で間引いて描いたもの)を読むだけ。ミップは持たないので 0 段で読む
                return tex2Dlod(_CloudDirTex, float4(CloudDirToUV(dir), 0, 0));
#else
                return StE_CloudRender(dir, floor(i.vertex.xy) + 0.5, 0.0);
#endif
            }
            ENDCG
        }
    }
}
