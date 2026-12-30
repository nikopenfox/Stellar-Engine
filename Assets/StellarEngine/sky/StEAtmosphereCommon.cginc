//地上の空と宇宙から見た惑星で共通の大気の計算(詳細: docs/atmosphere.md シェーダーの式)
//使う側は include の前に StE_GetAtmLight(k, out lightDir, out lightCol, out intensity) を定義する
//STE_ATM_DYNAMIC_SCATTER を define すると、消散層の散乱を _LayerScatterOn で実行時に切り替える

#ifndef STE_ATMOSPHERE_COMMON_INCLUDED
#define STE_ATMOSPHERE_COMMON_INCLUDED

#ifndef MAX_LIGHT_SOURCE
#define MAX_LIGHT_SOURCE 4 //StarSystemManager.MAX_LIGHT_SOURCE と揃える
#endif
#define MAX_ABSORB_LAYER 4
#define MAX_EXPONENT 80.0 //exp があふれないよう指数を抑える
#define MIN_SHELL_THICKNESS 1e-3 //km・厚さ 0 での割り算を避ける
#define ABSORB_SUBSHELL 4 //重ければ 2 に下げる
#define FAR_DISTANCE 1e9
#define STE_FLOOR_TAU 20.0 //Manager の ATM_FLOOR_TAU と揃える
#define STE_FLOOR_MAX_H 30.0 ///H・Manager の ATM_FLOOR_MAX_H と揃える
#define STE_REF_OPTICAL_DEPTH (2.0 / 3.0) //光学的厚さの基準面

#if defined(_LAYER_SCATTER)
    #define STE_USE_LAYER_SCATTER
    #define STE_LAYER_SCATTER_ON 1.0
#elif defined(STE_ATM_DYNAMIC_SCATTER)
    #define STE_USE_LAYER_SCATTER
    float _LayerScatterOn;
    #define STE_LAYER_SCATTER_ON (_LayerScatterOn)
#endif

sampler2D _AtmLUT;
float4 _ZenithOpticalDepth;
float _ScaleHeight;
float _PlanetRadius;
float _MieRatio;
float _MieG;
float _Density;
float _SurfaceType; //StarSystemManager.REF_SURFACE_*・宇宙から見た惑星は常に 0

float _AbsorbLayerCount;
float4 _AbsorbShell0, _AbsorbShell1, _AbsorbShell2, _AbsorbShell3;
float4 _AbsorbTau0, _AbsorbTau1, _AbsorbTau2, _AbsorbTau3;
float _ScatterBrightness;
float4 _AbsorbScatter0, _AbsorbScatter1, _AbsorbScatter2, _AbsorbScatter3;

//無限大・NaN の成分を 0 にする(isnan / isinf は最適化で消えることがあるので指数部のビットで判定する)
float3 StE_Finite(float3 v)
{
    uint3 e = asuint(v) & 0x7F800000u;
    return (e == 0x7F800000u) ? 0.0 : v;
}

//---- デバッグ表示(キーワード _STE_DEBUG。空のマテリアルの Debug View)----
//無限大・NaN(ビット k)または負(ビット k + 8)を記録する。StEAtmosphere.shader の frag が色で表示する
//k：0 Rayleigh の前半・1 後半・2 太陽側の光学的厚さ・3 空の色・4 前半の c・5 視線の光学的厚さ
#ifdef _STE_DEBUG
static uint g_StEDebugFlags = 0;
void StE_DebugMark(int k, float3 v)
{
    uint3 e = asuint(v) & 0x7F800000u;
    if (any(e == 0x7F800000u)) { g_StEDebugFlags |= (1u << k); }
    else if (any(v < 0.0)) { g_StEDebugFlags |= (1u << (k + 8)); }
}
#define STE_DEBUG_MARK(k, v) StE_DebugMark(k, v)
#else
#define STE_DEBUG_MARK(k, v)
#endif

//H：スケールハイト km・X：底の半径 / H・tauZ：底から天頂方向の光学的厚さ(密度は掛けない)
//詳細: docs/atmosphere.md 見えない底
void StE_AtmBasics(out float H, out float X, out float3 tauZ, out float density)
{
    H = max(_ScaleHeight, 1e-3);
    float Xref = max(_PlanetRadius, 1.0) / H; ///H
    tauZ = max(_ZenithOpticalDepth.rgb, 1e-6);
    density = max(_Density, 0.0);
    X = Xref;
    if (_SurfaceType < 0.5) { return; }

    //光学的厚さの基準面：輝度の重みの平均 × 密度が τ = 2/3 になるよう拡大縮小する(Manager の UpdateAtmParams と揃える)
    if (_SurfaceType > 1.5)
    {
        tauZ *= STE_REF_OPTICAL_DEPTH / max(dot(tauZ, float3(0.2126, 0.7152, 0.0722)) * density, 1e-6);
    }
    ///H
    float minTau = min(tauZ.r, min(tauZ.g, tauZ.b)) * density;
    float floorH = clamp(log(STE_FLOOR_TAU / max(minTau, 1e-6)), 0.0, min(STE_FLOOR_MAX_H, 0.5 * Xref));
    X = Xref - floorH;
    tauZ *= exp(floorH);
}

//rgb ω 0〜1・g
void GetAbsorbScatter(int j, out float3 albedo, out float g)
{
    float4 s = _AbsorbScatter0;
    if (j == 1) { s = _AbsorbScatter1; }
    else if (j == 2) { s = _AbsorbScatter2; }
    else if (j == 3) { s = _AbsorbScatter3; }
    albedo = saturate(s.rgb);
    g = clamp(s.a, -0.99, 0.99);
}

//H 単位・使わない層なら false。縁の幅は層の厚さの半分までにクランプする
bool GetAbsorbLayer(int j, float X, float H, out float r1, out float r2, out float soft1, out float soft2, out float3 tau)
{
    float4 shell = _AbsorbShell0;
    tau = _AbsorbTau0.rgb;
    if (j == 1) { shell = _AbsorbShell1; tau = _AbsorbTau1.rgb; }
    else if (j == 2) { shell = _AbsorbShell2; tau = _AbsorbTau2.rgb; }
    else if (j == 3) { shell = _AbsorbShell3; tau = _AbsorbTau3.rgb; }

    //高さは基準面の半径 Xref から測り、底より下には出さない
    float Xref = max(_PlanetRadius, 1.0) / H;
    float bottom = max(shell.x, (X - Xref) * H);
    float top = max(shell.y, bottom + MIN_SHELL_THICKNESS); //厚さ 0 を避ける
    float halfThick = 0.5 * (top - bottom);
    r1 = Xref + bottom / H;
    r2 = Xref + top / H;
    soft1 = clamp(shell.z, 0.0, halfThick) / H;
    soft2 = clamp(shell.w, 0.0, halfThick) / H;
    tau = max(tau, 0.0);
#ifdef STE_USE_LAYER_SCATTER
    //多重散乱の近似
    float3 albedo;
    float g;
    GetAbsorbScatter(j, albedo, g);
    tau *= lerp(1.0, saturate(1.0 - albedo * g), STE_LAYER_SCATTER_ON);
#endif
    return j < _AbsorbLayerCount;
}

//H 単位。r0² - R² は桁落ちしないよう (r0 - R)(r0 + R) で計算する
float SpherePathRange(float r0, float mu, float R, float tMin, float tMax)
{
    float b = r0 * mu;
    float D = b * b - (r0 - R) * (r0 + R);
    if (D <= 0) { return 0.0; }
    float s = sqrt(D);
    return max(0.0, min(-b + s, tMax) - max(-b - s, tMin));
}

//殻を 2 回通る場合も合計される。桁落ちで負になり得るので 0 で止める(負の τ は透過率を無限大にする)
float ShellPathRange(float r0, float mu, float r1, float r2, float tMin, float tMax)
{
    return max(SpherePathRange(r0, mu, r2, tMin, tMax) - SpherePathRange(r0, mu, r1, tMin, tMax), 0.0);
}

//_Density は掛けない
//詳細: docs/atmosphere.md 吸収層の入れ子の殻
float3 LayerTau(float r1, float r2, float soft1, float soft2, float3 tau, float r0, float mu, float tMin, float tMax)
{
    float path = 0.0;
    [unroll]
    for (int k = 0; k < ABSORB_SUBSHELL; k++)
    {
        float f = (k + 0.5) / ABSORB_SUBSHELL;
        path += ShellPathRange(r0, mu, r1 + soft1 * f, r2 - soft2 * f, tMin, tMax);
    }
    float sumThick = ABSORB_SUBSHELL * ((r2 - r1) - 0.5 * (soft1 + soft2));
    return tau * path / max(sumThick, 1e-6);
}

//相対誤差 0.06% 以下・y ≥ 0。C# 版(Manager・AtmosphereAsset・AtmosphereLUTBaker)と係数を揃える
float StE_Erfcx(float y)
{
    return (1.0 + y * (1.2206704 + y * 0.5619321)) / (1.0 + y * (2.3612200 + y * (2.1489556 + y * 0.9959987)));
}

//x は H 単位・cosChi ≥ 0。Chapman 関数 √(πx/2)・erfcx(√(x/2)・cosχ)(数値積分との差は 0.4% 以内)
float ChapmanUp(float x, float cosChi)
{
    float s = sqrt(x);
    return 1.2533141 * s * StE_Erfcx(0.70710678 * s * cosChi); //√(π/2)・√x・erfcx(√(1/2)・√x・cosχ)
}

//海抜 0 の密度 × H を 1 とした値・X と h は H 単位。地平線より下は惑星を通り抜ける経路(影は別に扱う)
float ChapmanColumn(float X, float h, float cosChi)
{
    if (cosChi >= 0) { return ChapmanUp(X + h, cosChi) * exp(-h); }

    //丸め誤差で x0 が X を下回ると exp(X - x0) が跳ね上がり無限大・NaN になるので X で止める
    //詳細: docs/atmosphere.md Chapman 関数
    float x0 = max(sqrt(saturate(1.0 - cosChi * cosChi)) * (X + h), X);
    return 2.5066283 * sqrt(x0) * exp(min(X - x0, MAX_EXPONENT)) - ChapmanUp(X + h, -cosChi) * exp(-h); //2√(π x0 / 2)
}

//H 単位・当たらなければ -1。地面のすぐ上での桁落ちを避ける形で求める
//詳細: docs/atmosphere.md 地面に当たる距離
float StE_GroundHitDistance(float X, float h0, float mu)
{
    float rObs = X + h0;
    float k = h0 * (2.0 * X + h0);
    float D = rObs * rObs * mu * mu - k;
    if (mu >= 0 || D < 0) { return -1.0; }
    return k / max(-rObs * mu + sqrt(D), 1e-20);
}

///H・接線が地表に接する高さ X / sinχ - X。地平線より上なら 0
float ShadowHeight(float X, float cosChi)
{
    if (cosChi >= 0) { return 0.0; }
    float sinChi = sqrt(saturate(1.0 - cosChi * cosChi));
    return X / max(sinChi, 1e-4) - X;
}

//等方散乱を 1 とした値
float PhaseRayleigh(float cosTheta)
{
    return 0.75 * (1.0 + cosTheta * cosTheta);
}

float PhaseMie(float cosTheta) //Henyey-Greenstein
{
    float g = _MieG;
    return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
}

//∫ e^(-x - s(x)) dx(s は s0 → s1 と線形)
//詳細: docs/atmosphere.md 単一散乱の区間
float3 SegmentScatter(float3 x0, float3 x1, float3 s0, float3 s1)
{
    float3 L = max(x1 - x0, 0.0);
    float3 E0 = x0 + s0;
    float3 E1 = x1 + s1;
    float3 dE = E1 - E0;
    //丸めで負になっても e^(+大) が無限大にならないよう 0〜MAX_EXPONENT に収める
    float3 e0 = exp(-clamp(E0, 0.0, MAX_EXPONENT));
    float3 e1 = exp(-clamp(E1, 0.0, MAX_EXPONENT));
    float3 isLarge = step(1e-4, abs(dE));
    float3 dSafe = lerp(1.0, dE, isLarge); //0 除算を避ける(使わない側の値)
    float3 r = L * (isLarge * (e0 - e1) / dSafe + (1.0 - isLarge) * e0);
    return (L > 0.0) ? r : 0.0; //長さ 0 の区間は 0(ほかの項が壊れていても伝えない)
}

//減衰がなければ 1。a 視線の光学的厚さ・xp 代表点までの光学的厚さ・c 前半の密度の比を決める量
//詳細: docs/atmosphere.md Rayleigh の太陽側の透過率
float3 RayleighTransmittance(float3 a, float3 c, float3 xp, float3 bLit, float us)
{
    float usSafe = max(us, 1e-6);
    //xp は a 以下に止める(GPU では計算順で 1ulp 大きくなり、区間の端が a を越えて ∞ が出る)
    xp = min(xp, a);

    //区間の端は min(max(…)) で書く(下限 > 上限の clamp は GPU によって下限を返す)
    float3 d1 = max(xp + c, 1e-6);
    float3 x1End = min(max(us * d1 - c, 0.0), xp);
    float3 scatter = SegmentScatter(0.0, x1End, bLit * (c / d1) / usSafe, bLit * ((x1End + c) / d1) / usSafe);
    STE_DEBUG_MARK(0, scatter);

    //後半
    float3 d2 = max(a - xp, 1e-6);
    float3 x2Start = min(max(a - us * d2, xp), a);
    float3 scatter2 = SegmentScatter(x2Start, a, bLit * (max(a - x2Start, 0.0) / d2) / usSafe, 0.0);
    STE_DEBUG_MARK(1, scatter2);
    scatter += scatter2;

    float3 e0 = exp(-min(a, MAX_EXPONENT));
    return scatter / max(1.0 - e0, 1e-6);
}

//区間 [ta, tb] の空気の量 = A(ta) - A(tb)。地面に当たる視線は精度のため逆向きの量の符号を反転して使う
//詳細: docs/atmosphere.md 視線上の空気の量
float ViewColumnFunc(float X, float r0, float mu, float t, bool isGroundHit)
{
    float r = sqrt(max(r0 * r0 + 2.0 * r0 * mu * t + t * t, 1e-6));
    float muT = clamp((r0 * mu + t) / r, -1.0, 1.0);
    float h = max(r - X, 0.0);
    return isGroundHit ? -ChapmanColumn(X, h, -muT) : ChapmanColumn(X, h, muT);
}

//(1 - e^(-τ)) / τ。τ → 0 では 1 - τ/2
float3 AvgTrans(float3 tau)
{
    float3 t = max(tau, 1e-6);
    return lerp((1.0 - exp(-min(t, MAX_EXPONENT))) / t, 1.0 - 0.5 * tau, step(tau, 1e-4));
}

//吸収層の視線側は空気の量で重み付けして平均する(詳細: docs/atmosphere.md 吸収層の視線側の透過率)
//層 1 [a1, i1]・層 2 [i2, a2](リムを見るときだけ両方が空でない)。通らなければ false
bool LayerViewSegments(float r1, float r2, float r0, float mu, float tViewMax,
    out float a1, out float i1, out float i2, out float a2)
{
    a1 = 0.0; i1 = 0.0; i2 = 0.0; a2 = 0.0;
    float b = r0 * mu;
    float D2 = b * b - (r0 - r2) * (r0 + r2);
    if (D2 <= 0) { return false; }
    float s2 = sqrt(D2);
    a1 = max(-b - s2, 0.0);
    a2 = min(-b + s2, tViewMax);
    if (a2 <= a1) { return false; }

    i1 = a2;
    i2 = a2;
    float D1 = b * b - (r0 - r1) * (r0 + r1);
    if (D1 > 0)
    {
        float s1 = sqrt(D1);
        i1 = clamp(-b - s1, a1, a2);
        i2 = clamp(-b + s1, a1, a2);
    }
    return true;
}

float3 LayerViewTransmittance(float r1, float r2, float soft1, float soft2, float3 tau,
    float r0, float mu, float tViewMax, bool isGroundHit, float X, float density)
{
    float a1, i1, i2, a2;
    if (!LayerViewSegments(r1, r2, r0, mu, tViewMax, a1, i1, i2, a2)) { return 1.0; }

    //手前の隙間 [0, a1]・層 1・隙間 [i1, i2]・層 2・奥の隙間 [a2, tViewMax]
    float A0 = ViewColumnFunc(X, r0, mu, 0.0, isGroundHit);
    float Aa1 = ViewColumnFunc(X, r0, mu, a1, isGroundHit);
    float Ai1 = ViewColumnFunc(X, r0, mu, i1, isGroundHit);
    float Ai2 = ViewColumnFunc(X, r0, mu, i2, isGroundHit);
    float Aa2 = ViewColumnFunc(X, r0, mu, a2, isGroundHit);
    float Aend = isGroundHit ? ViewColumnFunc(X, r0, mu, tViewMax, true) : 0.0; //地面に当たらない視線は大気の外で 0

    float cGap0 = max(A0 - Aa1, 0.0);
    float cSeg1 = max(Aa1 - Ai1, 0.0);
    float cGap1 = max(Ai1 - Ai2, 0.0);
    float cSeg2 = max(Ai2 - Aa2, 0.0);
    float cGap2 = max(Aa2 - Aend, 0.0);

    float3 tau1 = LayerTau(r1, r2, soft1, soft2, tau, r0, mu, a1, i1) * density;
    float3 tau2 = LayerTau(r1, r2, soft1, soft2, tau, r0, mu, i2, a2) * density;
    float3 trans1 = exp(-min(tau1, MAX_EXPONENT));
    float3 trans2 = trans1 * exp(-min(tau2, MAX_EXPONENT));

    float3 num = cGap0
        + cSeg1 * AvgTrans(tau1)
        + cGap1 * trans1
        + cSeg2 * trans1 * AvgTrans(tau2)
        + cGap2 * trans2;
    float den = cGap0 + cSeg1 + cGap1 + cSeg2 + cGap2;
    return (den > 1e-8) ? num / den : 1.0;
}

#ifdef STE_USE_LAYER_SCATTER
//等方散乱を 1 とした値
float PhaseHG(float g, float cosTheta)
{
    return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
}

//全層・全光源の合計(露出・明るさは掛けない)。τ は GetAbsorbLayer が返す τ'
//詳細: docs/atmosphere.md 消散層自身の散乱光
float3 LayerScatterRadiance(float3 dir, float3 up, float rObs, float X, float H, float3 tauZ, float density, float tViewMax, bool isGroundHit)
{
    float mu = dot(dir, up);
    float3 total = 0.0;
    [unroll]
    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
    {
        float r1, r2, soft1, soft2;
        float3 layerTau;
        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
        float3 albedo;
        float g;
        GetAbsorbScatter(j, albedo, g);
        if (dot(albedo, 1.0) <= 0) { continue; } //吸収だけの層

        float a1, i1, i2, a2;
        if (!LayerViewSegments(r1, r2, rObs, mu, tViewMax, a1, i1, i2, a2)) { continue; }

        float3 tauV = (LayerTau(r1, r2, soft1, soft2, layerTau, rObs, mu, a1, i1)
                     + LayerTau(r1, r2, soft1, soft2, layerTau, rObs, mu, i2, a2)) * density;
        float3 amount = albedo * (1.0 - exp(-min(tauV, MAX_EXPONENT)));

        //代表点(長い方の区間の中点)と、その区間の入口
        bool isFirst = (i1 - a1) >= (a2 - i2);
        float tStart = isFirst ? a1 : i2;
        float tMid = isFirst ? 0.5 * (a1 + i1) : 0.5 * (i2 + a2);
        float3 p = up * rObs + dir * tMid;
        float rP = max(length(p), 1e-3);
        float3 upP = p / rP;
        float hP = max(rP - X, 0.0);

        //区間を 2 つ通るときは 1 つ目の区間の層自身も入る
        float viewColFront = max(ViewColumnFunc(X, rObs, mu, 0.0, isGroundHit) - ViewColumnFunc(X, rObs, mu, tStart, isGroundHit), 0.0);
        float3 frontTau = tauZ * density * viewColFront;
        [unroll]
        for (int k2 = 0; k2 < MAX_ABSORB_LAYER; k2++)
        {
            float q1, q2, qs1, qs2;
            float3 qTau;
            if (!GetAbsorbLayer(k2, X, H, q1, q2, qs1, qs2, qTau)) { continue; }
            frontTau += LayerTau(q1, q2, qs1, qs2, qTau, rObs, mu, 0.0, tStart) * density;
        }

        float3 lightSum = 0.0;
        [unroll]
        for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
        {
            float3 lightDir;
            float3 lightCol;
            float intensity;
            if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { continue; }

            float cosSun = dot(upP, lightDir);
            float hs = max(hP, ShadowHeight(X, cosSun));
            float lit = exp(-min(hs - hP, MAX_EXPONENT));

            float3 sunTau = tauZ * density * ChapmanColumn(X, hs, cosSun);
            [unroll]
            for (int m = 0; m < MAX_ABSORB_LAYER; m++)
            {
                float q1, q2, qs1, qs2;
                float3 qTau;
                if (!GetAbsorbLayer(m, X, H, q1, q2, qs1, qs2, qTau)) { continue; }
                sunTau += LayerTau(q1, q2, qs1, qs2, qTau, X + hs, cosSun, 0.0, FAR_DISTANCE) * density;
            }

            lightSum += StE_Finite(lightCol * intensity * PhaseHG(g, dot(dir, lightDir)) * exp(-min(sunTau, MAX_EXPONENT)) * lit);
        }

        total += StE_Finite(amount * exp(-min(frontTau, MAX_EXPONENT)) * lightSum);
    }
    return total * _ScatterBrightness;
}
#endif

/// 観測者(up × (X + h0))から向き dir に見た大気の散乱光(露出・明るさは掛けない)
//詳細: docs/atmosphere.md 空の色
float3 StE_AtmRadiance(float3 dir, float3 up, float h0)
{
    float H, X, density;
    float3 tauZ;
    StE_AtmBasics(H, X, tauZ, density);
    //LUT を引く部分だけは LUT を焼いたときの大気で考える(詳細: docs/atmosphere.md 見えない底)
    float Xlut = max(_PlanetRadius, 1.0) / H;
    float3 tauLut = max(_ZenithOpticalDepth.rgb, 1e-6);
    float c0 = 1.2533141 * sqrt(Xlut); //√(πX/2)
    float mu = dot(dir, up);

    //太陽の向き・影・透過率は代表点で判定する(惑星の夜側の空気が照らされないように)
    float rObs = X + h0;
    float tRep = 0.0;
    float dhRep = 0.0; ///H
    bool isGroundHit = false;
    if (mu < 0)
    {
        float tHit = StE_GroundHitDistance(X, h0, mu);
        isGroundHit = tHit >= 0;
        tRep = isGroundHit ? tHit : -rObs * mu;
        //下がる高さは桁落ちしない形 rObs μ² / (1 + √(1 - μ²)) で求める
        dhRep = isGroundHit ? h0 : rObs * mu * mu / (1.0 + sqrt(saturate(1.0 - mu * mu)));
    }
    float3 repPos = up * rObs + dir * tRep;
    float3 repUp = normalize(repPos);
    float hRep = max(h0 - dhRep, 0.0);

    //海抜 0 の鉛直方向を 1 とした値。地面に当たる視線は地面までの分
    float viewColumn = isGroundHit
        ? max(ChapmanColumn(X, 0.0, dot(-dir, repUp)) - ChapmanColumn(X, h0, -mu), 0.0)
        : ChapmanColumn(X, h0, mu);

    //観測者の高さの鉛直方向を 1 とした比 m から、海抜 0 で同じ比になる天頂角を求める
    float m = viewColumn * exp(min(h0, MAX_EXPONENT));
    //Chapman 関数を c0 / ((c0 - 1)μ + 1) で近似して逆に解く(詳細: docs/atmosphere.md 空の色)
    float cosZ0 = saturate((c0 / max(m, 1e-4) - 1.0) / max(c0 - 1.0, 1e-4));
    float zenith01 = acos(cosZ0) / UNITY_HALF_PI;
    float3 sky = tex2Dlod(_AtmLUT, float4(zenith01, 0.5, 0, 0)).rgb;

    //光学的に厚いと飽和する
    float seaColumn = ChapmanColumn(Xlut, 0.0, cosZ0);
    float3 opticalNow = tauZ * density * viewColumn;
    float3 opticalSea = tauLut * seaColumn;
    sky *= (1.0 - exp(-opticalNow)) / max(1.0 - exp(-opticalSea), 1e-6);

    //下向きの視線で観測者より手前側(視線と逆向き)の光学的厚さ
    float opticalToRepCol = 0.0;
    float opticalBehindCol = 0.0;
    if (mu < 0)
    {
        opticalBehindCol = ChapmanColumn(X, h0, -mu);
        opticalToRepCol = isGroundHit ? viewColumn : max(ChapmanColumn(X, hRep, 0.0) - opticalBehindCol, 0.0);
    }
    float3 opticalToRep = min(tauZ * density * opticalToRepCol, opticalNow);

    //観測者での比 f0 = e^(-下がる高さ) から c = xp f0 / (1 - f0)
    float f0 = exp(-min(dhRep, MAX_EXPONENT));
    float oneMinusF0 = dhRep < 1e-3 ? dhRep * (1.0 - 0.5 * dhRep) : 1.0 - f0; //1 - e^(-x) の桁落ちを避ける
    float3 opticalBehind = opticalToRep * (f0 / max(oneMinusF0, 1e-12));

    //層どうしの前後関係は無視する近似
    float tViewMax = isGroundHit ? tRep : FAR_DISTANCE;
    float3 viewAbsorb = 1.0;
    [unroll]
    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
    {
        float r1, r2, soft1, soft2;
        float3 layerTau;
        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }

        viewAbsorb *= LayerViewTransmittance(r1, r2, soft1, soft2, layerTau, rObs, mu, tViewMax, isGroundHit, X, density);
    }
    STE_DEBUG_MARK(3, sky);
    STE_DEBUG_MARK(4, opticalBehind);
    STE_DEBUG_MARK(5, opticalNow);
    sky = StE_Finite(sky * viewAbsorb);

    float3 radiance = 0;
    [unroll]
    for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
    {
        float3 lightDir;
        float3 lightCol;
        float intensity;
        if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { continue; }

        //光源が地平線より上なら影の境目は代表点の高さ・割合は 1
        float cosSun = dot(repUp, lightDir);
        float hs = max(hRep, ShadowHeight(X, cosSun));
        float litRatio = exp(-min(hs - hRep, MAX_EXPONENT));

        //地平線より下で惑星を通り抜ける値を使わない
        float3 sunOpticalLit = tauZ * density * ChapmanColumn(X, hs, cosSun);
        STE_DEBUG_MARK(2, sunOpticalLit);

        //密度の低い点で生まれた散乱光ほど赤化が弱い
        float3 transR = RayleighTransmittance(opticalNow, opticalBehind, opticalToRep, sunOpticalLit, litRatio);

        //エアロゾルは地表付近に多い
        float3 transM = exp(-min(sunOpticalLit, MAX_EXPONENT)) * litRatio;

        float cosTheta = dot(dir, lightDir);
        float3 scatter = (1.0 - _MieRatio) * PhaseRayleigh(cosTheta) * transR + _MieRatio * PhaseMie(cosTheta) * transM;

        //全層の τ の合計(透過率の積は順番によらない)。光源の高度に対して連続
        //詳細: docs/atmosphere.md 空の色
        float3 sunAbsorbTau = 0.0;
        [unroll]
        for (int j2 = 0; j2 < MAX_ABSORB_LAYER; j2++)
        {
            float r1, r2, soft1, soft2;
            float3 layerTau;
            if (!GetAbsorbLayer(j2, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }

            sunAbsorbTau += LayerTau(r1, r2, soft1, soft2, layerTau, X + hs, cosSun, 0.0, FAR_DISTANCE) * density;
        }
        scatter *= exp(-min(sunAbsorbTau, MAX_EXPONENT));

        //1 つの光源の夜側の計算が壊れても、ほかの光源の寄与ごと画素が潰れないように
        radiance += StE_Finite(lightCol * intensity * scatter);
    }

    float3 col = sky * radiance;
#ifdef STE_USE_LAYER_SCATTER
    if (STE_LAYER_SCATTER_ON > 0.5)
    {
        col += LayerScatterRadiance(dir, up, rObs, X, H, tauZ, density, tViewMax, isGroundHit);
    }
#endif
    return StE_Finite(col);
}

/// 観測者(up × (X + h0))から地表の点 n × X(n は惑星の中心から地表の点への向き)を見る視線の透過率(大気 + 吸収層)
float3 StE_GroundViewTransmittance(float3 dir, float3 up, float h0, float3 n)
{
    float H, X, density;
    float3 tauZ;
    StE_AtmBasics(H, X, tauZ, density);
    float rObs = X + h0;
    float mu = dot(dir, up);

    //縁の画素は補間の誤差で地平線の下になるので地平線で止める
    float viewColumn = max(ChapmanColumn(X, 0.0, max(dot(-dir, n), 0.0)) - ChapmanColumn(X, h0, -mu), 0.0);
    float3 tau = tauZ * density * viewColumn;

    float tGround = max(StE_GroundHitDistance(X, h0, mu), 0.0); //近い値どうしの引き算になるので使わない
    [unroll]
    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
    {
        float r1, r2, soft1, soft2;
        float3 layerTau;
        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
        tau += LayerTau(r1, r2, soft1, soft2, layerTau, rObs, mu, 0.0, tGround) * density;
    }
    return StE_Finite(exp(-min(max(tau, 0.0), MAX_EXPONENT)));
}

/// 地表の点 n × X に光源から届く光の透過率(大気 + 吸収層)。光源が地平線より下では地平線の値
float3 StE_GroundSunTransmittance(float3 n, float3 lightDir)
{
    float H, X, density;
    float3 tauZ;
    StE_AtmBasics(H, X, tauZ, density);
    float cosSun = max(dot(n, lightDir), 0.0);

    float3 tau = tauZ * density * ChapmanColumn(X, 0.0, cosSun);
    [unroll]
    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
    {
        float r1, r2, soft1, soft2;
        float3 layerTau;
        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }
        tau += LayerTau(r1, r2, soft1, soft2, layerTau, X, cosSun, 0.0, FAR_DISTANCE) * density;
    }
    return StE_Finite(exp(-min(max(tau, 0.0), MAX_EXPONENT)));
}

#endif
