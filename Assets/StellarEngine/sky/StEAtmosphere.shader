Shader "StellarEngine/StEAtmosphere"
{
    //地上から見た空(スカイボックス)。大気の計算は StEAtmosphereCommon.cginc(宇宙から見た惑星の大気 CelestialRenderer_New と共通)
    //・LUT(_AtmLUT)：AtmosphereLUTBaker が空のグラデーションから焼き込んだ、海抜0での空の色(鉛直方向の分布)
    //    幅 N × 高さ 1、u = 視線の天頂角 / 90°。太陽方向の位相関数と太陽側の透過率は焼き込みで取り除いてある
    //・空の色 = Σ光源 色 × 強さ × LUT(高度で補正した天頂角) × 密度の補正 × 位相関数 × 太陽側の透過率
    //  ・高度で補正した天頂角：観測者の高さでの視線の空気の量(その高さの鉛直方向を1とした比 m)と同じ比になる、海抜0での天頂角
    //    Chapman 関数の近似(Schüler 2012) c / (c・μ + 1) を逆に解いて μ' = 1/m - 1/c(c = √(惑星半径 / H))
    //  ・密度の補正：(1 - e^(-実際の視線の光学的厚さ)) / (1 - e^(-海抜0で同じ角度の光学的厚さ))。観測者が高いほど、密度が小さいほど暗くなる
    //  ・位相関数 × 太陽側の透過率：Rayleigh と Mie(Henyey-Greenstein) を _MieRatio で混ぜる。位相関数は等方散乱を1とした値(4π倍)
    //    Rayleigh：散乱は視線上の各高さで起きるので、視線上で積分した透過率(上空ほど太陽光の通る空気が少なく、天頂付近の赤化は弱い)
    //      太陽側の光学的厚さはその点の密度に比例するとみなし、視線を代表点で前半(代表点に近づく)と後半(離れる)に分けて積分する
    //      (下向きの視線では観測者の近くは空気が薄く、赤化が強いのは地面の近くだけ)
    //    Mie：エアロゾルは地表付近に多いので、観測者の高さから光源方向の光学的厚さ(Chapman 関数)での透過率
    //    光源が地平線の下のときは、惑星の影より上にある空気だけが照らされる(Mie は影の境目の高さでの透過率 × 影より上の空気の割合)
    //・自己遮蔽：光源の天頂角・影・透過率は、視線上で最も密度の高い点(代表点)で判定する
    //  上向きの視線は観測者、下向きは惑星に最も近づく点(地面に当たるなら地面の点)。高高度・宇宙から見た惑星の夜側は、代表点が影に入り暗くなる
    //  地面に当たる視線の空気の量は地面までの分。LUT の天頂角は地平線より下を地平線の値にする
    //・吸収層：LUT は Rayleigh + Mie(単一の H)だけの色で、惑星固有の色付けは吸収層で行う(最大 MAX_ABSORB_LAYER 層)
    //  各層は高さが一定の範囲にある球殻。τ は鉛直方向の光学的厚さ(RGB)で、殻を通る長さ / 殻の厚さ を掛けて経路の光学的厚さにする
    //  縁：1つの層を、上下の境界を縁の幅だけ少しずつ内側にずらした ABSORB_SUBSHELL 枚の入れ子の殻に分ける(密度は縁が台形に立ち上がる)
    //  視線側：視線上の各点で散乱光が空気の量に比例して生まれるとみなし、層の手前(吸収なし)・層の中((1 - e^(-τ)) / τ)・
    //          層の奥(e^(-τ))の区間ごとに、空気の量で重み付けして透過率を平均する。複数の層は掛け合わせる
    //  太陽側：影の境目の高さ(影に入らなければ代表点)から光源方向に通る全層の τ の合計(光源の高度に対して連続)
    //  _AbsorbLayerCount = 0 なら吸収層なしと同じ出力
    //・消散層の散乱(キーワード _LAYER_SCATTER。負荷が増えるので選べる)：層の τ を消散(吸収 + 散乱)の光学的厚さとし、
    //  単一散乱アルベド ω・非対称係数 g(_AbsorbScatter)で層自身の散乱光を足す(大気より光学的に厚い明るい層を表せる)。
    //  透過率には τ' = (1 - ω g) τ を使う(多重散乱の近似。厚い層の下が真っ暗にならない)。OFF なら従来どおり吸収だけ
    Properties
    {
        _AtmLUT ("AtmosphereLUT", 2D) = "black" {} //AtmosphereLUTBaker で作る
        _ZenithOpticalDepth ("ZenithOpticalDepth(RGB)", Vector) = (0.06, 0.12, 0.25, 0) //海抜0から天頂方向の光学的厚さ。焼き込みと揃える
        _ScaleHeight ("ScaleHeight(km)", Float) = 8 //焼き込みと揃える
        _PlanetRadius ("PlanetRadius(km)", Float) = 6371 //焼き込みと揃える
        _MieRatio ("MieRatio", Range(0, 1)) = 0.1 //位相関数に占める Mie の割合。焼き込みと揃える
        _MieG ("MieG", Range(0, 0.99)) = 0.76 //Mie の非対称係数。焼き込みと揃える
        _Density ("Density", Float) = 1 //密度の倍率(StarSystemManager の atmOpacity)
        _SeaLevelY ("SeaLevelY(Unity)", Float) = 0 //海抜0のワールドのy
        _AltitudeScale ("AltitudeScale(m/Unity)", Float) = 1 //ワールドの1を何mとするか
        _Exposure ("Exposure", Float) = 1
        _Brightness ("Brightness", Float) = 1 //全体の明るさ(StarSystemManagerが設定)

        //複数光源(StarSystemManager.MAX_LIGHT_SOURCE と数を揃える)
        //Vector：光源への向き(ワールド)、Color：大気による赤化の前の色、Intensity：大気上端での放射照度の構成比
        //色の名前は _LightColor0 にしないこと(Unity 組み込みの「メインのディレクショナルライトの色」と同じ名前で、
        //描画時に Light コンポーネントの色(大気で減衰した色 × 強さ)に上書きされ、赤化が二重にかかる)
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

        //吸収層(StarSystemManager.MAX_ABSORB_LAYER と数を揃える。StarSystemManager が設定)
        //Shell：x 下端の高さ(km、海抜0基準)、y 上端の高さ(km)、z 下側の縁の幅(km)、w 上側の縁の幅(km)。Tau：rgb 鉛直方向の光学的厚さ
        _AbsorbLayerCount ("Absorb Layer Count", Float) = 0
        _AbsorbShell0 ("Absorb Shell 0", Vector) = (0,1,0,0)
        _AbsorbShell1 ("Absorb Shell 1", Vector) = (0,1,0,0)
        _AbsorbShell2 ("Absorb Shell 2", Vector) = (0,1,0,0)
        _AbsorbShell3 ("Absorb Shell 3", Vector) = (0,1,0,0)
        _AbsorbTau0 ("Absorb Tau 0", Vector) = (0,0,0,0)
        _AbsorbTau1 ("Absorb Tau 1", Vector) = (0,0,0,0)
        _AbsorbTau2 ("Absorb Tau 2", Vector) = (0,0,0,0)
        _AbsorbTau3 ("Absorb Tau 3", Vector) = (0,0,0,0)

        //消散層の散乱(ON のときだけ計算する。負荷が増えるので選べる。StarSystemManager.isUseLayerScatter と揃える)
        //Scatter：rgb 単一散乱アルベド ω(τ のうち散乱に回る割合)、a 位相関数の非対称係数 g
        //ON では、透過率に使う τ を τ' = (1 - ω g) τ に縮め(多重散乱の近似)、層自身の散乱光を足す。ω = 0 なら吸収だけの層と同じ
        [Toggle(_LAYER_SCATTER)] _LayerScatter ("Layer Scatter", Float) = 0
        _ScatterBrightness ("Scatter Brightness", Float) = 1 //層の散乱光の明るさ(物理モードの LUT の明るさに揃える)
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)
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

            #include "UnityCG.cginc"
            #include "../Shaders/StEObserver.cginc" //観測者の見え方(感度・プルキンエ現象・白への飽和・明るさの上限)

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 viewDir : TEXCOORD0; //カメラから見た向き(ワールド)
                UNITY_VERTEX_OUTPUT_STEREO
            };

            float _SeaLevelY;
            float _AltitudeScale;
            float _Exposure;
            float _Brightness;

            float _LightCount;
            float4 _LightVector0, _LightVector1, _LightVector2, _LightVector3;
            float4 _SkyLightColor0, _SkyLightColor1, _SkyLightColor2, _SkyLightColor3;
            float _LightIntensity0, _LightIntensity1, _LightIntensity2, _LightIntensity3;

            //k番目の光源の向き・色・強さを取得する。使わない光源ならfalse(StEAtmosphereCommon.cginc から呼ばれる)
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

            #include "StEAtmosphereCommon.cginc" //大気の計算(宇宙から見た惑星の大気 CelestialRenderer_New と共通)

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
                float H = max(_ScaleHeight, 1e-3);
                float h0 = max(0.0, (_WorldSpaceCameraPos.y - _SeaLevelY) * _AltitudeScale * 0.001) / H; //観測者の高さ / H

                //観測者は惑星の中心の真上(鉛直上向きはワールドの y)
                float3 col = StE_AtmRadiance(dir, float3(0, 1, 0), h0);
                return float4(StE_ObserverSky(col * _Exposure * _Brightness), 1.0); //空は WhiteKnee の圧縮をしない
            }
            ENDCG
        }
    }
}
