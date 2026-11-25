// 塵円盤(惑星の環・星周円盤・降着円盤)。StarSystemManager の UpdateDisk が MaterialPropertyBlock で値を渡す。
// メッシュは単位立方体(±0.5)。円盤の座標(中心天体の半径 R を 1 とする。面は y = 0、法線は +y)は、オブジェクト座標 × (2 外側半径, 2 半分の厚さ, 2 外側半径)。
// 描き方: 遠いときは円盤面との交点 1 点で計算する 2D 描画、近いとき(_DiskVolumeAll)や視線が面に近いときは、厚みの中を 2 点で積分する体積描画(境目は混ぜる)。
// 明るさは太陽の表面輝度を 1 とした線形の値で求め、中心天体の照度の基準 S で LogScaling(S) / S 倍に圧縮する(惑星の _brightness2 と同じ考え方)。
// 深度: フラグメントの実際の距離(km)と天体の距離の配列(_BodyDist)を比べ、自分より遠い天体の数から描画順の枠の間の深度を出す(SetOrderedDepth と揃える)。
// パス 1: 天体の上(天体のシェーダーがステンシルの DISK_STENCIL_BIT を立てる)だけ、透過率で背後を暗くする。
// パス 1b: 惑星の大気の上(CelestialRenderer_New の大気パスが DISK_ATM_STENCIL_BIT を立てる。天体の上はパス 1 が扱う)だけ、
//          円盤が視線の中心天体への近地点(縁の大気のある所)より手前のときに、透過率で背後を暗くする(奥側の円盤は手前の大気を暗くしない)
// パス 2: 散乱光・熱放射・輝線を加算する(空・星空は暗くしない)
Shader "StellarEngine/StEDisk"
{
    Properties
    {
        _LUTProfile ("LUT1 (Profile)", 2D) = "black" {}
        _LUTBaked ("Baked LUT", 2D) = "black" {}
        _VolumeMu ("Volumetric Switch |cos|", Range(0.01, 1)) = 0.15
        _ShadowSoft ("Host Shadow Softness (R)", Range(0.001, 0.3)) = 0.02
        _MinPixel ("Min Thickness (px)", Range(0.5, 16)) = 2
    }

    CGINCLUDE
    #include "UnityCG.cginc"
    #include "StEObserver.cginc" //観測者の見え方(感度・プルキンエ現象・白への飽和・明るさの上限。光のパスだけ)

    #define MAX_DISK_LIGHT 4 // StarSystemManager.MAX_LIGHT_SOURCE と揃える
    #define MAX_DISK_BODY 64 // StarSystemManager.MAX_DISK_BODY と揃える
    #define DISK_MAX_EXP 80.0
    #define MAX_DISK_SEG 24 // 体積描画で視線を分ける区間の数の上限(半径方向に跨ぐ LUT の画素数から決める。最小 2)

    sampler2D _LUTProfile; float4 _LUTProfile_TexelSize;
    sampler2D _LUTBaked; float4 _LUTBaked_TexelSize;

    float4 _DiskShape; // x 内側半径/R・y 外側半径/R・z 半分の厚さ/R(V = 1 の高さ)・w 光学的厚さの倍率
    float4 _DiskTint;
    float4 _DiskTemp;  // x 最低温度・y 最高温度(K)
    float4 _MatA0, _MatA1, _MatA2; // 0: rgb アルベド・a g / 1: x 衝効果の強さ・y 衝効果の幅(rad)・z 放射率・w 昇華温度 / 2: rgb 輝線・a 昇華のフェード幅
    float4 _MatB0, _MatB1, _MatB2;
    float _IsStarHost;   // 1: 恒星の円盤(光源は中心の恒星。明るさは 1/r^2)
    float _LightCount;
    float4 _DiskLightDir0, _DiskLightDir1, _DiskLightDir2, _DiskLightDir3; // 円盤の座標での光源の向き(恒星の円盤では使わない)
    float4 _DiskLightRad0, _DiskLightRad1, _DiskLightRad2, _DiskLightRad3; // rgb: 白い拡散面を垂直に照らしたときの輝度(太陽の表面輝度を 1。恒星の円盤では r = 1 での値)
    float4 _DiskAtm;      // rgb: 観測者の大気の透過(色 × 減光)× 明るさの倍率
    float _DiskExposure;  // 中心天体の露出(ダイナミックレンジ・下限の補正・planetBrightness)
    float _DiskVolumeAll; // 1: 全体を体積描画
    float _VolumeMu;
    float _ShadowSoft;
    float _MinPixel; // 体積描画の厚さの下限(画素。横から見たときに細すぎてちらつくのを防ぐ)
    float _HostDistScale; // Unity の 1 単位が実際の何 km か(中心天体の距離 / distUnity)
    float _BodyDist[MAX_DISK_BODY];
    float _BodyCount;
    float _DepthBase, _DepthInc;

    struct appdata
    {
        float4 vertex : POSITION;
        UNITY_VERTEX_INPUT_INSTANCE_ID
    };

    struct v2f
    {
        float4 pos : SV_POSITION;
        float3 worldPos : TEXCOORD0;
        UNITY_VERTEX_OUTPUT_STEREO
    };

    // 頂点はカメラからの向きを変えずに、中心天体までの距離に置き直す(箱が大きいとカメラの描画範囲(Far)の外に出て切られるため)。
    // フラグメントはカメラからの向きだけを使い(深度も自分で出す)、各画素の視線は置き直す前と同じ三角形を通るので、描く範囲・結果は変わらない
    v2f vert(appdata v)
    {
        v2f o;
        UNITY_SETUP_INSTANCE_ID(v);
        UNITY_INITIALIZE_OUTPUT(v2f, o);
        UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
        float3 wp = mul(unity_ObjectToWorld, v.vertex).xyz;
        float3 cam = _WorldSpaceCameraPos;
        float3 center = unity_ObjectToWorld._m03_m13_m23;
        float dist = max(length(center - cam), 1e-3);
        float3 dir = wp - cam;
        wp = cam + dir * (dist / max(length(dir), 1e-20));
        o.pos = mul(UNITY_MATRIX_VP, float4(wp, 1));
        o.worldPos = wp;
        return o;
    }

    //---------- 共通 ----------

    float Lum(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

    // StarSystemManager.LogScaling と同じ
    float LogScaling(float v)
    {
        float l = log10(max(v, 1e-30));
        return l > 0 ? l + 1 : 1 / (1 - l);
    }

    // 太陽(5772 K)に対する黒体の分光放射輝度の比(R/G/B を 610/550/465 nm で代表させる)
    float3 PlanckRel(float T)
    {
        if (T <= 1) { return 0; }
        const float3 lam = float3(0.61, 0.55, 0.465); // μm
        const float c2 = 14388.0; // μm K
        float3 xs = c2 / (lam * 5772.0);
        float3 x = min(c2 / (lam * T), DISK_MAX_EXP);
        return (exp(xs) - 1) / (exp(x) - 1);
    }

    // 昇華: 昇華温度の手前 fade K から減り始め、昇華温度以上で 0(昇華温度 0 以下なら 1)
    float Sublimation(float T, float Ts, float fade)
    {
        if (Ts <= 0) { return 1; }
        return 1 - smoothstep(Ts - max(fade, 1e-3), Ts, T);
    }

    // Henyey-Greenstein(等方散乱を 1)。cosTheta は散乱角の余弦
    float HG(float g, float cosTheta)
    {
        float g2 = g * g;
        return (1 - g2) / pow(max(1 + g2 - 2 * g * cosTheta, 1e-4), 1.5);
    }

    // 円盤の半径 r での材質(焼き込んだ LUT の 2 行と材質 A・B を混ぜたもの)
    struct DiskMat
    {
        float valid;     // 円盤の範囲内なら 1
        float u;
        float3 albedoCol; // 柱のアルベド(LUT1 の密度で重み付けした平均)
        float c1;        // 中心面から上端まで A を積分した値(柱の光学的厚さの半分 / (倍率 × 昇華で残った割合 / 2))
        float tauN;      // 鉛直方向の光学的厚さ(上下の合計。昇華を含む)
        float survive;   // 昇華で残った割合(密度に掛ける)
        float top;       // 円盤の上端の高さ(V)
        float3 matAlb;   // 材質のアルベド
        float g, oppS, oppW, emis;
        float3 lineCol;
        float3 thermal;  // 放射率 × 黒体(太陽の表面輝度を 1)
    };

    DiskMat GetDiskMat(float r)
    {
        DiskMat m = (DiskMat)0;
        float inner = _DiskShape.x, outer = _DiskShape.y;
        float u = (outer - r) / max(outer - inner, 1e-6); // 左が外側・右が内側
        m.valid = (u >= 0 && u <= 1) ? 1 : 0;
        float hu = 0.5 * _LUTBaked_TexelSize.x;
        u = clamp(u, hu, 1 - hu);
        m.u = u;
        // 焼き込んだ LUT の行: 0 柱の値・1 温度と材質・2〜 鉛直方向の累積(古い形式は 2 行だけ)
        float ht = max(_LUTBaked_TexelSize.w, 2);
        float4 col = tex2Dlod(_LUTBaked, float4(u, 0.5 / ht, 0, 0));
        float4 ext = tex2Dlod(_LUTBaked, float4(u, 1.5 / ht, 0, 0));

        float T = lerp(_DiskTemp.x, _DiskTemp.y, ext.r);
        float a0 = ext.g, b0 = ext.b;
        float a = a0 * Sublimation(T, _MatA1.w, _MatA2.w);
        float b = b0 * Sublimation(T, _MatB1.w, _MatB2.w);
        float w0 = a0 + b0;
        float w = a + b;
        m.survive = w0 > 0 ? w / w0 : 1;
        float ia = w > 0 ? a / w : 0, ib = w > 0 ? b / w : 0;
        bool hasMat = w > 0;

        m.albedoCol = col.rgb;
        m.c1 = col.a;
        m.tauN = col.a * _DiskShape.w * m.survive;
        m.top = max(ext.a, 1e-3);
        m.matAlb = hasMat ? ia * _MatA0.rgb + ib * _MatB0.rgb : float3(1, 1, 1);
        m.g = ia * _MatA0.a + ib * _MatB0.a;
        m.oppS = ia * _MatA1.x + ib * _MatB1.x;
        m.oppW = max(ia * _MatA1.y + ib * _MatB1.y, 1e-3);
        m.emis = ia * _MatA1.z + ib * _MatB1.z;
        m.lineCol = ia * _MatA2.rgb + ib * _MatB2.rgb;
        m.thermal = m.emis * PlanckRel(T);
        return m;
    }

    float4 GetLightDir(int j)
    {
        return j == 0 ? _DiskLightDir0 : j == 1 ? _DiskLightDir1 : j == 2 ? _DiskLightDir2 : _DiskLightDir3;
    }
    float3 GetLightRad(int j)
    {
        return (j == 0 ? _DiskLightRad0 : j == 1 ? _DiskLightRad1 : j == 2 ? _DiskLightRad2 : _DiskLightRad3).rgb;
    }

    // 点 p から光源の向き L に、中心天体(半径 1、原点)の影に入るか(1: 照らされる)
    float HostShadow(float3 p, float3 L)
    {
        float s = -dot(p, L);
        if (s <= 0) { return 1; }
        float d = sqrt(max(dot(p, p) - s * s, 0));
        return smoothstep(1 - _ShadowSoft, 1 + _ShadowSoft, d);
    }

    // 点 p での光源 j の向き・輝度(恒星の円盤は中心から 1/r^2)・影
    void GetLight(int j, float3 p, out float3 L, out float3 rad)
    {
        if (_IsStarHost > 0.5)
        {
            float r2 = max(dot(p, p), 1);
            L = -p * rsqrt(r2);
            rad = _DiskLightRad0.rgb / r2;
        }
        else
        {
            L = GetLightDir(j).xyz;
            rad = GetLightRad(j) * HostShadow(p, L);
        }
    }

    // 光源の向きの |cos|。恒星の円盤は中心面に沿って照らされるので、円盤の厚さ / 半径(フレア)を下限にする
    float LightMu(float3 L, float r, DiskMat m)
    {
        float mu0 = abs(L.y);
        if (_IsStarHost > 0.5) { mu0 = max(mu0, m.top * _DiskShape.z / max(r, 1e-3)); }
        return max(mu0, 1e-4);
    }

    // 位相関数 × 衝効果(L: 光源の向き、V: 観測者の向き)
    float PhaseOpp(float3 L, float3 V, DiskMat m)
    {
        float cosAlpha = dot(L, V); // 位相角の余弦
        float alpha = acos(clamp(cosAlpha, -1, 1));
        return HG(m.g, -cosAlpha) * (1 + m.oppS * exp(-alpha / m.oppW));
    }

    // 中心天体の照度の基準(圧縮の基準 S)
    float RefLevel(float r)
    {
        if (_IsStarHost > 0.5) { return Lum(_DiskLightRad0.rgb) / max(r * r, 1); }
        float s = 0;
        for (int j = 0; j < MAX_DISK_LIGHT; j++)
        {
            if (j >= (int)_LightCount) { break; }
            s += Lum(GetLightRad(j));
        }
        return s;
    }

    // 実際の距離(km)から深度(描画順の枠の間。SetOrderedDepth と揃える)
    float OrderedDepth(float distKm)
    {
        float farther = 0;
        for (int k = 0; k < MAX_DISK_BODY; k++)
        {
            if (k >= (int)_BodyCount) { break; }
            farther += _BodyDist[k] > distKm ? 1 : 0;
        }
        return _DepthBase + (farther - 0.5) * _DepthInc;
    }

    struct DiskResult
    {
        float3 radiance; // 線形(太陽の表面輝度を 1)
        float trans;     // 背後の透過率
        float refLevel;       // 圧縮の基準 S
        float tHit;      // 代表点までの距離(円盤の座標)
        float hit;
    };

    //---------- 2D 描画(円盤面との交点 1 点) ----------
    DiskResult Disk2D(float3 ro, float3 rd, bool isTransOnly)
    {
        DiskResult res = (DiskResult)0;
        res.trans = 1;
        if (abs(rd.y) < 1e-6) { return res; }
        float t = -ro.y / rd.y;
        if (t <= 0) { return res; }
        float3 p = ro + rd * t;
        float r = length(p.xz);
        DiskMat m = GetDiskMat(r);
        if (m.valid < 0.5 || m.tauN <= 0) { return res; }

        float mu = max(abs(rd.y), 1e-4);
        float tau = m.tauN;
        res.trans = exp(-min(tau / mu, DISK_MAX_EXP));
        res.tHit = t;
        res.hit = 1;
        if (isTransOnly) { return res; }

        float3 V = -rd;
        float3 omega = saturate(m.albedoCol * m.matAlb);
        float3 sum = 0;
        for (int j = 0; j < MAX_DISK_LIGHT; j++)
        {
            if (j >= (int)_LightCount) { break; }
            float3 L, rad;
            GetLight(j, p, L, rad);
            float mu0 = LightMu(L, r, m);
            float refl;
            if (sign(L.y) == sign(V.y) || _IsStarHost > 0.5)
            {
                // 照らされた側から見る: 単一散乱の平板の反射
                refl = mu0 / (mu0 + mu) * (1 - exp(-min(tau * (1 / mu0 + 1 / mu), DISK_MAX_EXP)));
            }
            else
            {
                // 裏側から見る: 透過した散乱光
                float d = mu0 - mu;
                refl = abs(d) < 1e-3
                    ? tau / mu * exp(-min(tau / mu, DISK_MAX_EXP))
                    : mu0 / d * (exp(-min(tau / mu0, DISK_MAX_EXP)) - exp(-min(tau / mu, DISK_MAX_EXP)));
            }
            sum += rad * PhaseOpp(L, V, m) * 0.25 * max(refl, 0);
        }
        float opacity = 1 - res.trans;
        float3 thermal = m.thermal * opacity;
        res.radiance = omega * sum + thermal + m.lineCol * Lum(thermal);
        res.refLevel = RefLevel(r) + Lum(m.thermal) * (1 + Lum(m.lineCol));
        return res;
    }

    // 鉛直方向の累積に符号を付けたもの: sign(y) × (A を中心面から |y| / H まで積分した値)。y について単調に増える(面対称)。
    // 焼き込んだ LUT の 3 行目以降を読む(古い形式なら上端まで一様な柱とみなす)
    float CumSigned(float y, float H, DiskMat m)
    {
        float v = saturate(abs(y) / H);
        float ht = _LUTBaked_TexelSize.w;
        float c;
        if (ht < 4)
        {
            c = m.c1 * saturate(v / m.top);
        }
        else
        {
            float nv = ht - 2;
            c = tex2Dlod(_LUTBaked, float4(m.u, (2.5 + v * (nv - 1)) / ht, 0, 0)).r;
        }
        return y >= 0 ? c : -c;
    }

    // 視線が中心天体(半径 1、原点)に入る距離(当たらなければ 1e30)。天体の向こう側の円盤を天体の上に描かないため
    float HostEntry(float3 ro, float3 rd)
    {
        float b = dot(ro, rd);
        float c = dot(ro, ro) - 1;
        float disc = b * b - c;
        if (c <= 0 || disc <= 0) { return 1e30; }
        float t = -b - sqrt(disc);
        return t > 0 ? t : 1e30;
    }

    //---------- 体積描画(視線を区間に分けて積分) ----------
    // H: 描画に使う半分の厚さ(実際の厚さか、1 画素の幅の下限。柱の光学的厚さは変わらない)
    DiskResult DiskVolume(float3 ro, float3 rd, bool isTransOnly, float H)
    {
        DiskResult res = (DiskResult)0;
        res.trans = 1;
        float outer = _DiskShape.y;
        float inner = _DiskShape.x;

        // 厚み(|y| <= H)の板との交差
        float t0, t1;
        if (abs(rd.y) < 1e-6)
        {
            if (abs(ro.y) > H) { return res; }
            t0 = 0; t1 = 1e30;
        }
        else
        {
            float ta = (-H - ro.y) / rd.y, tb = (H - ro.y) / rd.y;
            t0 = min(ta, tb); t1 = max(ta, tb);
        }
        // 外側の円柱(xz)との交差
        float a = dot(rd.xz, rd.xz);
        float b = dot(ro.xz, rd.xz);
        float c = dot(ro.xz, ro.xz) - outer * outer;
        if (a > 1e-12)
        {
            float disc = b * b - a * c;
            if (disc <= 0) { return res; }
            float sq = sqrt(disc);
            t0 = max(t0, (-b - sq) / a);
            t1 = min(t1, (-b + sq) / a);
        }
        else if (c > 0) { return res; }
        t0 = max(t0, 0);
        t1 = min(t1, HostEntry(ro, rd));
        if (t1 <= t0) { return res; }

        float segLen = t1 - t0;

        // 区間の数: 視線が半径方向に跨ぐ LUT の画素数(横から見ると視線が帯・隙間・内側の穴を横切るため。正面に近い視線は 2)
        float rA = length((ro + rd * t0).xz);
        float rB = length((ro + rd * t1).xz);
        float tc = a > 1e-12 ? clamp(-b / a, t0, t1) : t0;
        float rC = length((ro + rd * tc).xz);
        float span = abs(rA - rC) + abs(rB - rC);
        float texelR = (outer - inner) * max(_LUTBaked_TexelSize.x, 1.0 / 1024);
        int segN = (int)clamp(ceil(span / max(texelR, 1e-9)), 2, MAX_DISK_SEG);
        float3 V = -rd;
        float3 radiance = 0;
        float trans = 1;
        float refLevel = 0;
        float tHit = t0 + segLen * 0.5;
        bool isHit = false;

        // 区間ごとに、半径方向の値は区間の中央で読み、鉛直方向は累積の差で区間の両端の間を正しく積分する(区間の数が変わっても読む高さが跳ばない)。
        // 区間の中では密度を一様、光源側の光学的厚さを直線とみなして散乱光を解析的に積分する
        // (光学的に厚い円盤では散乱光のほとんどが表面の薄い層から来るので、点で光源側の減衰を読むと暗くなりすぎるため。
        //  一様な柱では 2D 描画の平板の式と一致する)
        float segK = segLen / segN;
        float dvMin = 0.5 / max(_LUTBaked_TexelSize.w - 3, 1); // 累積の 1 行の半分(これより鉛直に動かない区間は点で密度を読む)
        [loop]
        for (int k = 0; k < MAX_DISK_SEG; k++)
        {
            if (k >= segN || trans < 1e-4) { break; }
            float tS = t0 + segK * k;
            float t = tS + segK * 0.5;
            float3 p = ro + rd * t;
            float r = length(p.xz);
            DiskMat m = GetDiskMat(r);
            if (m.valid < 0.5) { continue; }

            // 鉛直方向の分布(LUT1。V = |y| / H、面対称)
            float v = abs(p.y) / H;
            if (v > 1) { continue; }
            float hv = 0.5 * _LUTProfile_TexelSize.y;
            float hu = 0.5 * _LUTProfile_TexelSize.x;
            float4 prof = tex2Dlod(_LUTProfile, float4(clamp(m.u, hu, 1 - hu), clamp(v, hv, 1 - hv), 0, 0));

            // 区間の平均の A: 鉛直に動く区間は累積の差 / 動いた V、ほとんど動かない区間(横から見た視線)は中央の点の値
            float3 pS = ro + rd * tS;
            float3 pE = pS + rd * segK;
            float cS = CumSigned(pS.y, H, m);
            float cE = CumSigned(pE.y, H, m);
            float dv = abs(pE.y - pS.y) / H;
            float aAvg = dv > dvMin ? abs(cE - cS) / dv : prof.a;
            // 密度: A = 1 で V の全体を埋めた柱の鉛直の光学的厚さ(上下の合計)が倍率になる
            float densK = _DiskShape.w * m.survive;
            float tauK = aAvg * densK / (2 * H) * segK;
            if (tauK <= 0) { continue; }
            if (!isHit) { tHit = t; isHit = true; }

            float opacity = 1 - exp(-min(tauK, DISK_MAX_EXP));
            if (!isTransOnly)
            {
                // 色: 中央の点に塵があればその色、なければ柱の平均の色(LUT1 の塵のない画素の色は使わない)
                float3 omega = saturate((prof.a > 0 ? prof.rgb : m.albedoCol) * m.matAlb);
                float3 sum = 0;
                for (int j = 0; j < MAX_DISK_LIGHT; j++)
                {
                    if (j >= (int)_LightCount) { break; }
                    float3 L, rad;
                    GetLight(j, p, L, rad);
                    float mu0 = LightMu(L, r, m);
                    // 光源側の面までの光学的厚さ(鉛直方向の累積から)を区間の両端で求め、その間は直線とみなす
                    float sL = L.y >= 0 ? 1 : -1;
                    float tauA = 0.5 * densK * max(m.c1 - sL * cS, 0) / mu0;
                    float tauB = 0.5 * densK * max(m.c1 - sL * cE, 0) / mu0;
                    // ∫0^ℓ ρ e^(-ρs) e^(-(τA + (τB - τA) s / ℓ)) ds = e^(-τA) (1 - e^(-x)) ρ / (ρ + β)、x = τK + τB - τA
                    float x = tauK + tauB - tauA;
                    float g = abs(x) < 1e-4 ? tauK * (1 - 0.5 * x) : tauK * (1 - exp(-clamp(x, -DISK_MAX_EXP, DISK_MAX_EXP))) / x;
                    sum += rad * PhaseOpp(L, V, m) * 0.25 * exp(-min(tauA, DISK_MAX_EXP)) * g;
                }
                float3 thermal = m.thermal;
                radiance += trans * (omega * sum + opacity * (thermal + m.lineCol * Lum(thermal)));
                refLevel = max(refLevel, RefLevel(r) + Lum(m.thermal) * (1 + Lum(m.lineCol)));
            }
            trans *= 1 - opacity;
        }

        res.radiance = radiance;
        res.trans = trans;
        res.refLevel = refLevel;
        res.tHit = tHit;
        res.hit = isHit ? 1 : 0;
        return res;
    }

    struct fout
    {
        float4 col : SV_Target;
        float depth : SV_Depth;
    };

    // isAtmOnly: パス 1b(惑星の大気の上だけ暗くする)。円盤が視線の中心天体への近地点より奥なら描かない
    fout DiskFrag(v2f i, bool isTransOnly, bool isAtmOnly)
    {
        UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

        // メッシュの厚さは円盤より厚くしてある(細すぎて画素に掛からないのを防ぐ)ので、箱の縦横比はオブジェクトの行列から読む
        float sx = length(unity_ObjectToWorld._m00_m10_m20);
        float sy = length(unity_ObjectToWorld._m01_m11_m21);
        float meshHalf = _DiskShape.y * sy / max(sx, 1e-20);
        float3 boxScale = float3(2 * _DiskShape.y, 2 * meshHalf, 2 * _DiskShape.y);
        float3 camW = _WorldSpaceCameraPos;
        float3 dirW = normalize(i.worldPos - camW);
        float3 ro = mul(unity_WorldToObject, float4(camW, 1)).xyz * boxScale;
        float3 rdO = mul((float3x3)unity_WorldToObject, dirW) * boxScale;
        float rdLen = length(rdO); // 円盤の座標での、ワールドの 1 単位の長さ
        float3 rd = rdO / rdLen;

        // 体積描画の半分の厚さ: 実際の厚さが _MinPixel 画素より細いときは、その幅(中心天体までの距離で見積もる)に広げる(メッシュの厚さまで)
        float pixAngle = 2 / (abs(UNITY_MATRIX_P._m11) * _ScreenParams.y);
        float Hdraw = max(_DiskShape.z, min(0.5 * _MinPixel * length(ro) * pixAngle, meshHalf));

        // 2D と体積の混ぜ具合(近いときは全体、それ以外は視線が面に近いほど体積)
        float muV = abs(rd.y);
        float wVol = _DiskVolumeAll > 0.5 ? 1 : 1 - smoothstep(_VolumeMu * 0.5, _VolumeMu, muV);

        DiskResult res = (DiskResult)0;
        res.trans = 1;
        if (wVol >= 1)
        {
            res = DiskVolume(ro, rd, isTransOnly, Hdraw);
        }
        else if (wVol <= 0)
        {
            res = Disk2D(ro, rd, isTransOnly);
        }
        else
        {
            DiskResult r2 = Disk2D(ro, rd, isTransOnly);
            DiskResult rv = DiskVolume(ro, rd, isTransOnly, Hdraw);
            res.radiance = lerp(r2.radiance, rv.radiance, wVol);
            res.trans = lerp(r2.trans, rv.trans, wVol);
            res.refLevel = max(r2.refLevel, rv.refLevel);
            res.hit = max(r2.hit, rv.hit);
            res.tHit = rv.hit > 0.5 ? rv.tHit : r2.tHit;
        }
        if (res.hit < 0.5) { discard; }
        // 円盤の座標は中心天体が原点。視線の近地点 -ro・rd より奥の円盤は、縁の大気の後ろにある
        if (isAtmOnly && res.tHit >= -dot(ro, rd)) { discard; }

        fout o;
        float distKm = res.tHit / rdLen * _HostDistScale;
        o.depth = OrderedDepth(distKm);

        if (isTransOnly)
        {
            o.col = float4(0, 0, 0, res.trans);
            return o;
        }

        float3 L = res.radiance * _DiskAtm.rgb;
        float S = res.refLevel * Lum(_DiskAtm.rgb);
        float3 c = S > 1e-30 ? L * (LogScaling(S) / S) : 0;
        o.col = float4(StE_ObserverOutput(c * _DiskExposure * _DiskTint.rgb), 0);
        return o;
    }

    fout fragTrans(v2f i) { return DiskFrag(i, true, false); }
    fout fragTransAtm(v2f i) { return DiskFrag(i, true, true); }
    fout fragLight(v2f i) { return DiskFrag(i, false, false); }
    ENDCG

    SubShader
    {
        // 天体(BASEQUEUE 2510 から天体数だけ)の後、光点(Transparent-300)の前
        Tags { "Queue" = "Transparent-350" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        // パス 1: 天体の上だけ、背後を透過率で暗くする
        Pass
        {
            Tags { "LightMode" = "Always" }
            Stencil
            {
                Ref 64 // DISK_STENCIL_BIT(CelestialRenderer_New・StarRenderer と揃える)
                ReadMask 64
                Comp Equal
            }
            Blend Zero SrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Front

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragTrans
            #pragma target 3.5
            #pragma multi_compile_instancing
            ENDCG
        }

        // パス 1b: 惑星の大気の上(天体の上は除く)だけ、円盤が縁の大気より手前のときに背後を暗くする
        Pass
        {
            Tags { "LightMode" = "Always" }
            Stencil
            {
                Ref 128 // DISK_ATM_STENCIL_BIT(CelestialRenderer_New の大気パスと揃える)。DISK_STENCIL_BIT(64)の立った所はパス 1 が扱う
                ReadMask 192
                Comp Equal
            }
            Blend Zero SrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Front

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragTransAtm
            #pragma target 3.5
            #pragma multi_compile_instancing
            ENDCG
        }

        // パス 2: 円盤の光を加算する
        Pass
        {
            Tags { "LightMode" = "Always" }
            Blend One One
            ZWrite Off
            ZTest LEqual
            Cull Front

            CGPROGRAM
            #pragma vertex vert
            #pragma fragment fragLight
            #pragma target 3.5
            #pragma multi_compile_instancing
            ENDCG
        }
    }
}
