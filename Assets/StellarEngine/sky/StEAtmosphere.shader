Shader "StellarEngine/StEAtmosphere"
{
    //地上から見た空(スカイボックス)。大気の計算は StEAtmosphereCommon.cginc(宇宙から見た惑星の大気 CelestialRenderer_New と共通)
    //・LUT(_AtmLUT)：AtmosphereLUTBaker が空のグラデーションから焼き込んだ、海抜0での空の色(鉛直方向の分布)
    //    幅 N × 高さ 1、u = 視線の天頂角 / 90°。太陽方向の位相関数と太陽側の透過率は焼き込みで取り除いてある
    //・空の色 = Σ光源 色 × 強さ × LUT(高度で補正した天頂角) × 密度の補正 × 位相関数 × 太陽側の透過率
    //  ・高度で補正した天頂角：観測者の高さでの視線の空気の量(その高さの鉛直方向を1とした比 m)と同じ比になる、海抜0での天頂角
    //    Chapman 関数を c / ((c - 1)・μ + 1)(c = √(π・惑星半径 / 2H)。真上と水平で厳密)で近似し、逆に解いて μ' = (c/m - 1) / (c - 1)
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
    //・基準面(_SurfaceType。StarSystemManager が観測者の天体の PlanetData.referenceSurface から設定)
    //  0 固体表面：高度0 = 地表。地表(_GroundTex)を描き、海抜0より下は海抜0とみなす
    //  1 気圧(1 bar)・2 光学的厚さ(τ = 2/3)：地表を描かず、高度0より下にも同じ指数分布で大気を続け、最も薄い色でも鉛直の光学的厚さが
    //    STE_FLOOR_TAU になる深さに見えない底を置く(底まで届く視線は飽和するので、黒ではなく厚いガスの散乱光が見える)。
    //    計算は底を地表とみなした大気にずらして行う(StE_AtmBasics)。2 は天頂の光学的厚さ × 密度を輝度の重みの平均で 2/3 にする
    //    LUT を引く部分だけは焼いたときの大気(基準面が海抜0)で考えるので、LUT は焼き直さなくてよい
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
        [Toggle] _UseObserverY ("UseObserverY", Float) = 0 //1: 観測者の高さを _ObserverY から求める(StarSystemManager が天球 cSphere の y を設定)。0: カメラの y
        _ObserverY ("ObserverY(Unity)", Float) = 0 //観測者(天球 cSphere)のワールドの y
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
        //デバッグ表示(調査用。通常は OFF)。Mode 1：無限大・NaN、Mode 2：負の値 になった中間値を色で表示する
        //  R：Rayleigh の前半、G：Rayleigh の後半、B：太陽側の光学的厚さ、明るい白：空の色、シアン：密度の比の c、黄：視線の光学的厚さ
        [Toggle(_STE_DEBUG)] _DebugView ("Debug View", Float) = 0
        [Enum(NonFinite,1,Negative,2)] _DebugMode ("Debug Mode", Float) = 1
        _ScatterBrightness ("Scatter Brightness", Float) = 1 //層の散乱光の明るさ(物理モードの LUT の明るさに揃える)
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)

        //地表(視線が地面に当たる所に描く。StarSystemManager が観測者の天体の PlanetData.groundTex から設定する)
        //テクスチャは正距円筒図法(中心が緯度0・経度0、右が東、上が北)。Wrap Mode は U を Repeat にする(経度±180°の継ぎ目)
        _SurfaceType ("Surface Type (0 Solid / 1 Pressure / 2 Optical Depth)", Float) = 0 //基準面(StarSystemManager が設定)。1・2 は地表を描かず、高度0より下にも大気が続く
        [MaterialToggle] _GroundEnable ("Ground Enable", Float) = 0 //0 なら地表を描かない(テクスチャのない天体)
        [NoScaleOffset] _GroundTex ("Ground Texture (Equirectangular)", 2D) = "black" {}
        _GroundLatLon ("Ground Lat/Lon (deg)", Vector) = (0,0,0,0) //x 真下の緯度、y 真下の経度、z 観測者の回転の水平方向(StarSystemManager が設定)
        _GroundBrightness ("Ground Brightness", Float) = 1 //地表の明るさの倍率(仮の陰影用)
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
            float _UseObserverY;
            float _ObserverY;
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

            float _GroundEnable;
            float _DebugMode; //デバッグ表示の種類(_STE_DEBUG のときだけ使う)
            sampler2D _GroundTex;
            float4 _GroundLatLon;
            float _GroundBrightness;

            /// 観測者(up = (0,1,0)、地面からの高さ h0、H 単位)から向き dir の視線が地面(半径 X)に当たる点の、惑星の中心からの向き
            /// 当たらない視線は地平線の接点の向きを返す(画素の間で連続にして、テクスチャの勾配を分岐の外で求めるため)
            float3 GroundHitNormal(float3 dir, float h0, float X, out bool isHit)
            {
                float mu = dir.y;
                float rObs = X + h0;
                float tHit = StE_GroundHitDistance(X, h0, mu); //桁落ちしない形(StEAtmosphereCommon.cginc)
                isHit = tHit >= 0;
                //当たらない視線は最も近づく点(上向きは観測者の真下)。画素の間で連続にして、テクスチャの勾配を分岐の外で求めるため
                float t = isHit ? tHit : max(-rObs * mu, 0.0);
                return normalize(float3(0, rObs, 0) + dir * t);
            }

            /// 惑星の中心からの向き n(ワールド)を、地表のテクスチャの UV(正距円筒図法)にする
            /// 真下(ワールドの +y)が緯度 φ・経度 λ(_GroundLatLon)の点、北はワールドの -z(空の回転 RotationSet と同じ向き)
            /// ワールド → 惑星に固定した座標：Ry(-λ) × Rx(90° - φ)(StarSystemManager の view_surfaceQUnity の逆。自転のヨーイングは含まない)
            /// 惑星に固定した座標では、緯度 φ・経度 λ の点は (-cosφ sinλ, sinφ, cosφ cosλ)
            float2 GroundUV(float3 n)
            {
                float2 latLon = radians(_GroundLatLon.xy);
                float sinP, cosP, sinL, cosL;
                sincos(latLon.x, sinP, cosP);
                sincos(latLon.y, sinL, cosL);

                //観測者の回転(水平方向)を戻す：Ry(z)。天球はこの逆に回っている(StarSystemManager の obs_rotation)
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

            /// 地表の輝度(仮：テクスチャの色をアルベドとしたランバート面。光学特性は後で差し替える)
            /// 単位は空と同じ(放射照度 F の 1/(4π))。ランバート面の輝度 アルベド × F cosθ / π はその 4 倍
            /// 視線側の透過率を掛けた値を返す(手前の大気の散乱光は別に足す)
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

                //大気の座標(固体表面のない天体は見えない底が基準。X は底の半径、Xref - X が基準面から底までの深さ)
                float H, X, density;
                float3 tauZ;
                StE_AtmBasics(H, X, tauZ, density);
                float floorH = max(_PlanetRadius, 1.0) / H - X;

                //観測者の高さ / H(底から)。固体表面なら海抜0より下は海抜0、それ以外は高度0より下でも底まで大気の中
                //高さは天球(cSphere)の y で決める(シーンビュー・ベイクでもカメラによらずプレイモードと同じ空になる。Manager の UpdateAtmParams と同じ点)
                float obsY = _UseObserverY > 0.5 ? _ObserverY : _WorldSpaceCameraPos.y;
                float alt = (obsY - _SeaLevelY) * _AltitudeScale * 0.001 / H;
                float h0 = max(0.0, alt + floorH);

                //観測者は惑星の中心の真上(鉛直上向きはワールドの y)
                float3 col = StE_AtmRadiance(dir, float3(0, 1, 0), h0); //地面に当たる視線は地面までの散乱光

                //地表：視線が地面に当たる点を緯度・経度にしてテクスチャを読む
                //経度 ±180° の継ぎ目で UV が跳ぶので、継ぎ目をずらした u と比べて小さい方の勾配を使う(ミップの線が出ないように)
                //勾配は分岐の外で求める(分岐の中の ddx・ddy は不定)
                //固体表面のない天体(_SurfaceType ≠ 0)は地表を描かない(底は光学的に厚く見えないので、黒ではなく大気の散乱光だけになる)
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
                //デバッグ表示：記録した中間値の異常を色で出す(異常のない所は通常の色を暗くして出す)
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
