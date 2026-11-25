//StEAtmosphere(地上から見た空)と CelestialRenderer_New(宇宙から見た惑星の大気・地表の減衰)で共通の大気の計算
//式の説明は StEAtmosphere.shader の先頭を参照
//
//座標は惑星の中心を原点とした H(スケールハイト)単位。観測者は up × (X + h0) にいる(X = 惑星半径 / H、h0 = 観測者の高さ / H)
//・地上の空：up = (0, 1, 0)
//・宇宙から見た惑星：up = 惑星の中心から観測者への向き。観測者が遠いときは、精度のため視線上で大気に近い点へ観測者をずらしてから渡す
//
//使う側は、この cginc を include する前に光源を返す関数を定義する
//  bool StE_GetAtmLight(int k, out float3 lightDir, out float3 lightCol, out float intensity)
//  (k 番目の光源への向き(ワールド、正規化済み)・色・強さ。使わない光源なら false)
//
//消散層の散乱：キーワード _LAYER_SCATTER(空のマテリアル)なら常に ON。
//  STE_ATM_DYNAMIC_SCATTER を define すると、uniform の _LayerScatterOn(0/1)で実行時に切り替える
//  (惑星ごとに違う値を MaterialPropertyBlock で渡すため。キーワードは MaterialPropertyBlock で変えられない)

#ifndef STE_ATMOSPHERE_COMMON_INCLUDED
#define STE_ATMOSPHERE_COMMON_INCLUDED

#ifndef MAX_LIGHT_SOURCE
#define MAX_LIGHT_SOURCE 4 //StarSystemManager.MAX_LIGHT_SOURCE と揃える
#endif
#define MAX_ABSORB_LAYER 4
#define MAX_EXPONENT 80.0 //expがあふれないよう指数を抑える
#define MIN_SHELL_THICKNESS 1e-3 //吸収層の最小の厚さ(km)。厚さ0での割り算を避ける
#define ABSORB_SUBSHELL 4 //1つの吸収層を分ける入れ子の殻の数(縁を柔らかくする)。重ければ2に下げる
#define FAR_DISTANCE 1e9 //視線の長さの上限なし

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

float _AbsorbLayerCount;
float4 _AbsorbShell0, _AbsorbShell1, _AbsorbShell2, _AbsorbShell3;
float4 _AbsorbTau0, _AbsorbTau1, _AbsorbTau2, _AbsorbTau3;
float _ScatterBrightness;
float4 _AbsorbScatter0, _AbsorbScatter1, _AbsorbScatter2, _AbsorbScatter3;

//無限大・NaN の成分を 0 にする(光源ごとの寄与などに掛け、1 つの光源の計算が壊れても画素全体が NaN にならないようにする)
//isnan / isinf は最適化で消えることがあるので、指数部のビット(すべて 1 なら無限大か NaN)で判定する
float3 StE_Finite(float3 v)
{
    uint3 e = asuint(v) & 0x7F800000u;
    return (e == 0x7F800000u) ? 0.0 : v;
}

//大気の基本の値(H：スケールハイト km、X：惑星半径 / H、tauZ：天頂方向の光学的厚さ、density：密度の倍率)
void StE_AtmBasics(out float H, out float X, out float3 tauZ, out float density)
{
    H = max(_ScaleHeight, 1e-3);
    X = max(_PlanetRadius, 1.0) / H;
    tauZ = max(_ZenithOpticalDepth.rgb, 1e-6);
    density = max(_Density, 0.0);
}

//j番目の層の単一散乱アルベド ω(rgb、0〜1)と非対称係数 g
void GetAbsorbScatter(int j, out float3 albedo, out float g)
{
    float4 s = _AbsorbScatter0;
    if (j == 1) { s = _AbsorbScatter1; }
    else if (j == 2) { s = _AbsorbScatter2; }
    else if (j == 3) { s = _AbsorbScatter3; }
    albedo = saturate(s.rgb);
    g = clamp(s.a, -0.99, 0.99);
}

//j番目の吸収層の外枠の半径 r1・r2、下側・上側の縁の幅 soft1・soft2(すべてH単位)と、鉛直方向の光学的厚さを取得する。使わない層ならfalse
//縁の幅は層の厚さの半分までにクランプする
bool GetAbsorbLayer(int j, float X, float H, out float r1, out float r2, out float soft1, out float soft2, out float3 tau)
{
    float4 shell = _AbsorbShell0;
    tau = _AbsorbTau0.rgb;
    if (j == 1) { shell = _AbsorbShell1; tau = _AbsorbTau1.rgb; }
    else if (j == 2) { shell = _AbsorbShell2; tau = _AbsorbTau2.rgb; }
    else if (j == 3) { shell = _AbsorbShell3; tau = _AbsorbTau3.rgb; }

    float bottom = max(shell.x, 0.0);
    float top = max(shell.y, bottom + MIN_SHELL_THICKNESS); //厚さ0を避ける
    float halfThick = 0.5 * (top - bottom);
    r1 = X + bottom / H;
    r2 = X + top / H;
    soft1 = clamp(shell.z, 0.0, halfThick) / H;
    soft2 = clamp(shell.w, 0.0, halfThick) / H;
    tau = max(tau, 0.0);
#ifdef STE_USE_LAYER_SCATTER
    //消散層：透過率に使う τ を τ' = (1 - ω g) τ に縮める(前方に散乱した光が抜けてくる多重散乱の近似)
    float3 albedo;
    float g;
    GetAbsorbScatter(j, albedo, g);
    tau *= lerp(1.0, saturate(1.0 - albedo * g), STE_LAYER_SCATTER_ON);
#endif
    return j < _AbsorbLayerCount;
}

//半径 R の球の内側を、レイ(中心からの距離 r0、鉛直方向との内積 mu)が t∈[tMin, tMax] の間に通る長さ(H単位)
//r0² - R² は桁落ちしないよう (r0 - R)(r0 + R) で計算する
float SpherePathRange(float r0, float mu, float R, float tMin, float tMax)
{
    float b = r0 * mu;
    float D = b * b - (r0 - R) * (r0 + R);
    if (D <= 0) { return 0.0; }
    float s = sqrt(D);
    return max(0.0, min(-b + s, tMax) - max(-b - s, tMin));
}

//殻 [r1, r2] の内側を t∈[tMin, tMax] の間に通る長さ(殻を2回通る場合も合計される)
//r0 が大きい(影の境目が高い)と2乗どうしの引き算で桁落ちし、差が負になり得るので 0 で止める(負の τ は透過率を無限大にする)
float ShellPathRange(float r0, float mu, float r1, float r2, float tMin, float tMax)
{
    return max(SpherePathRange(r0, mu, r2, tMin, tMax) - SpherePathRange(r0, mu, r1, tMin, tMax), 0.0);
}

//吸収層の、区間 t∈[tMin, tMax] での光学的厚さ(入れ子の殻の合計。_Density は掛けない)
//k番目の殻：下端 = r1 + soft1 × (k + 0.5) / K、上端 = r2 - soft2 × (k + 0.5) / K
//各殻の密度を揃える(τ を殻の厚さに比例して配分する：frac_k = 厚さ_k / Σ厚さ)と、
//殻 k の寄与 τ × frac_k × 通る長さ_k / 厚さ_k は τ × 通る長さ_k / Σ厚さ になる。Σ厚さ = K × (厚さ - (soft1 + soft2) / 2)
//重ねた密度の分布は縁が K 段で立ち上がる台形になり、鉛直方向の合計は τ と一致する(縁の幅が0なら従来の一様な殻と同じ)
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

//高さ h から天頂角 χ の向きに大気の外までの空気の柱の量(海抜0の密度 × H を1とした値。Schüler 2012 の近似)
//X：惑星半径 / H、h：高さ / H。地平線より下(cosChi < 0)は惑星を通り抜ける経路(影は別に扱う)
float ChapmanColumn(float X, float h, float cosChi)
{
    float c = sqrt(X + h);
    if (cosChi >= 0) { return c / (c * cosChi + 1.0) * exp(-h); }

    //x0：経路の最も低い点の半径。呼び出し元はどれも地面に当たらない経路(影の境目の高さからの光源方向など)なので理論上 X 以上。
    //1 - cos² の丸め誤差で X を下回ると exp(X - x0) が e^80 まで跳ね上がり、影の側の割り算と重なって無限大・NaN になるので X で止める
    float x0 = max(sqrt(saturate(1.0 - cosChi * cosChi)) * (X + h), X);
    float c0 = sqrt(x0);
    return 2.0 * c0 * exp(min(X - x0, MAX_EXPONENT)) - c / (1.0 - c * cosChi) * exp(-h);
}

//惑星の影の境目の高さ(/H)。光源への向きの接線が地表に接する高さ X / sinχ - X。地平線より上なら0
float ShadowHeight(float X, float cosChi)
{
    if (cosChi >= 0) { return 0.0; }
    float sinChi = sqrt(saturate(1.0 - cosChi * cosChi));
    return X / max(sinChi, 1e-4) - X;
}

//位相関数(等方散乱を1とした値)
float PhaseRayleigh(float cosTheta)
{
    return 0.75 * (1.0 + cosTheta * cosTheta);
}

float PhaseMie(float cosTheta) //Henyey-Greenstein
{
    float g = _MieG;
    return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
}

//視線の光学的厚さ x ∈ [x0, x1] の区間で、太陽側の光学的厚さが s0 → s1 と線形に変わるときの単一散乱 ∫ e^(-x - s(x)) dx
//E = x + s とおくと L・(e^(-E0) - e^(-E1)) / (E1 - E0)。E0 ≒ E1 では L・e^(-E0)
float3 SegmentScatter(float3 x0, float3 x1, float3 s0, float3 s1)
{
    float3 L = max(x1 - x0, 0.0);
    float3 E0 = x0 + s0;
    float3 E1 = x1 + s1;
    float3 dE = E1 - E0;
    float3 e0 = exp(-min(E0, MAX_EXPONENT));
    float3 e1 = exp(-min(E1, MAX_EXPONENT));
    float3 isLarge = step(1e-4, abs(dE));
    float3 dSafe = lerp(1.0, dE, isLarge); //0除算を避ける(使わない側の値)
    return L * (isLarge * (e0 - e1) / dSafe + (1.0 - isLarge) * e0);
}

//Rayleigh の太陽側の透過率。散乱は視線上の各点で起き、太陽側の光学的厚さはその点の密度に比例するとみなして視線上で積分し、
//太陽光の減衰がないときの値(1 - e^(-a))で割って、減衰がなければ1になるようにしたもの
//視線は代表点(最も密度の高い点。視線の光学的厚さ xp の位置)で前半と後半に分かれる
//  前半 x ∈ [0, xp]：代表点に近づくほど濃い。密度の比 f = (x + c) / (xp + c)(c は観測者より手前側の空気)
//  後半 x ∈ [xp, a]：代表点から離れるほど薄い。f = (a - x) / (a - xp)
//  上向きの視線は xp = 0(後半だけ)、地面に当たる視線は xp = a(前半だけ)、地平線より下で地面に当たらない視線は近地点で分かれる
//各点の太陽側の光学的厚さ = bLit × f / us。光が届くのは f ≦ us(影の境目より上)の部分
//a：視線の光学的厚さ、c：観測者から視線と逆向きの光学的厚さ(下向きの視線のみ)、xp：観測者から代表点までの光学的厚さ
//bLit：影の境目の高さ(光源が地平線より上なら代表点)での光源方向の光学的厚さ、us：代表点の密度に対する影の境目の密度の比
float3 RayleighTransmittance(float3 a, float3 c, float3 xp, float3 bLit, float us)
{
    float usSafe = max(us, 1e-6);

    //前半
    float3 d1 = max(xp + c, 1e-6);
    float3 x1End = clamp(us * d1 - c, 0.0, xp);
    float3 scatter = SegmentScatter(0.0, x1End, bLit * (c / d1) / usSafe, bLit * ((x1End + c) / d1) / usSafe);

    //後半
    float3 d2 = max(a - xp, 1e-6);
    float3 x2Start = clamp(a - us * d2, xp, a);
    scatter += SegmentScatter(x2Start, a, bLit * ((a - x2Start) / d2) / usSafe, 0.0);

    float3 e0 = exp(-min(a, MAX_EXPONENT));
    return scatter / max(1.0 - e0, 1e-6);
}

//視線上の点 t での空気の量の関数 A(t)。区間 [ta, tb] の空気の量 = A(ta) - A(tb)
//地面に当たらない視線：点 t から前向きに大気の外までの量 Cf(t)
//地面に当たる視線：前向きは惑星を通り抜ける枝(大きな指数どうしの差)で精度が落ちるので、
//                  逆向きの量 Cr(t)(-μ(t) > 0 で安定した枝)の符号を反転した -Cr(t) を使う
float ViewColumnFunc(float X, float r0, float mu, float t, bool isGroundHit)
{
    float r = sqrt(max(r0 * r0 + 2.0 * r0 * mu * t + t * t, 1e-6));
    float muT = clamp((r0 * mu + t) / r, -1.0, 1.0);
    float h = max(r - X, 0.0);
    return isGroundHit ? -ChapmanColumn(X, h, -muT) : ChapmanColumn(X, h, muT);
}

//(1 - e^(-τ)) / τ：層の中で一様に生まれた散乱光の平均の透過率。τ → 0 では 1 - τ/2
float3 AvgTrans(float3 tau)
{
    float3 t = max(tau, 1e-6);
    return lerp((1.0 - exp(-min(t, MAX_EXPONENT))) / t, 1.0 - 0.5 * tau, step(tau, 1e-4));
}

//吸収層1つの、視線側の平均の透過率
//目に届く散乱光は視線上の各点で空気の量(Rayleigh と同じ単一 H の指数大気)に比例して生まれるとみなし、
//層の手前(吸収なし)・層の中(平均の透過率)・層の奥(それまでに通った層の全量)の区間ごとに、空気の量で重み付けして平均する
//区間の境界は層の外枠(下端・上端の球)との交差で決める。層を2回通る(リムを見る)ときは層の区間が2つになる
//空気の量の分母は区間の量の合計を使う(比が1を超えないように)。幾何から連続的に決まるので、地平線をまたいでも段差が出ない
//視線が層の外枠を通る区間。層1 [a1, i1]・層2 [i2, a2](層を2回通る(リムを見る)ときだけ両方が空でない)。通らなければ false
//外側の球(上端)との交差区間 [a1, a2] を [0, tViewMax] にクリップし、内側の球(下端)との交差区間 [i1, i2] を除く
//下端が地表で地面に当たる視線は、i1 が地面(≒ tViewMax)になり2つ目の区間は空になる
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

    //区間：手前の隙間 [0, a1]・層1 [a1, i1]・隙間 [i1, i2]・層2 [i2, a2]・奥の隙間 [a2, tViewMax](空の区間は量が0)
    float A0 = ViewColumnFunc(X, r0, mu, 0.0, isGroundHit);
    float Aa1 = ViewColumnFunc(X, r0, mu, a1, isGroundHit);
    float Ai1 = ViewColumnFunc(X, r0, mu, i1, isGroundHit);
    float Ai2 = ViewColumnFunc(X, r0, mu, i2, isGroundHit);
    float Aa2 = ViewColumnFunc(X, r0, mu, a2, isGroundHit);
    float Aend = isGroundHit ? ViewColumnFunc(X, r0, mu, tViewMax, true) : 0.0; //地面に当たらない視線は大気の外で0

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
//Henyey-Greenstein の位相関数(等方散乱を1とした値)
float PhaseHG(float g, float cosTheta)
{
    return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
}

//消散層自身の散乱光(全層・全光源の合計。露出・明るさは掛けない)
//層ごと：ω × (1 - e^(-視線が層を通る τ')) × 手前の透過率 × Σ光源 色 × 強さ × HG(g) × 太陽側の透過率 × 影 × _ScatterBrightness
//  代表点：視線が層を通る区間(2つあれば長い方)の中点。太陽の向き・影・太陽側の透過率はこの点で判定する
//  手前の透過率：観測者から区間の入口までの大気(_ZenithOpticalDepth × _Density)と全層の τ'
//  太陽側：影の境目の高さ(影に入らなければ代表点)から光源方向の大気(Chapman)と全層の τ'(層自身の残りの部分も含む)
//  τ は GetAbsorbLayer が返す τ' = (1 - ω g) τ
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

        //視線が層を通る τ'(2つの区間の合計)と散乱の量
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

        //手前の透過率(大気 + 全層。区間を2つ通るときは1つ目の区間の層自身も入る)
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

/// 観測者(up × (X + h0))から向き dir に見た大気の散乱光(全光源の合計。露出・明るさは掛けない)
/// 地上の空(StEAtmosphere)と宇宙から見た惑星の大気(CelestialRenderer_New)で共通
float3 StE_AtmRadiance(float3 dir, float3 up, float h0)
{
    float H, X, density;
    float3 tauZ;
    StE_AtmBasics(H, X, tauZ, density);
    float c0 = sqrt(X); //海抜0での c
    float mu = dot(dir, up);

    //視線上で最も密度の高い点(代表点)。太陽の向き・影・透過率はこの点で判定する(惑星の夜側の空気が照らされないように)
    //上向きの視線は観測者、下向きは惑星に最も近づく点、地面に当たるなら地面の点
    float rObs = X + h0;
    float tRep = 0.0;
    bool isGroundHit = false;
    if (mu < 0)
    {
        float tClosest = -rObs * mu;
        float rClosest = rObs * sqrt(saturate(1.0 - mu * mu));
        isGroundHit = rClosest < X;
        tRep = isGroundHit ? tClosest - sqrt(max(X * X - rClosest * rClosest, 0.0)) : tClosest;
    }
    float3 repPos = up * rObs + dir * tRep;
    float rRep = max(length(repPos), 1e-3);
    float3 repUp = repPos / rRep;
    float hRep = max(rRep - X, 0.0);

    //視線の空気の量(海抜0の鉛直方向を1とした値)。地面に当たる視線は地面までの分
    //(地面から観測者の向きの柱の量 - 観測者から同じ向きの柱の量)
    float viewColumn = isGroundHit
        ? max(ChapmanColumn(X, 0.0, dot(-dir, repUp)) - ChapmanColumn(X, h0, -mu), 0.0)
        : ChapmanColumn(X, h0, mu);

    //観測者の高さの鉛直方向を1とした比 m から、海抜0で同じ比になる天頂角を求める
    //(宇宙から見るときは m が大きく、地平線の値になる)
    float m = viewColumn * exp(min(h0, MAX_EXPONENT));
    float cosZ0 = saturate(1.0 / max(m, 1e-4) - 1.0 / c0);
    float zenith01 = acos(cosZ0) / UNITY_HALF_PI;
    float3 sky = tex2Dlod(_AtmLUT, float4(zenith01, 0.5, 0, 0)).rgb;

    //密度の補正(実際の視線の光学的厚さと、海抜0で同じ角度の光学的厚さの比。光学的に厚いと飽和する)
    float seaColumn = ChapmanColumn(X, 0.0, cosZ0);
    float3 opticalNow = tauZ * density * viewColumn;
    float3 opticalSea = tauZ * seaColumn;
    sky *= (1.0 - exp(-opticalNow)) / max(1.0 - exp(-opticalSea), 1e-6);

    //Rayleigh の積分用：観測者から代表点までの光学的厚さと、下向きの視線で観測者より手前側(視線と逆向き)の光学的厚さ
    //上向き：代表点は観測者(0)。地面に当たる：代表点は地面(視線全体)
    //地平線より下で地面に当たらない：近地点まで = 近地点の水平方向の片側の量 - 観測者から逆向きの量
    float opticalToRepCol = 0.0;
    float opticalBehindCol = 0.0;
    if (mu < 0)
    {
        opticalBehindCol = ChapmanColumn(X, h0, -mu);
        opticalToRepCol = isGroundHit ? viewColumn : max(ChapmanColumn(X, hRep, 0.0) - opticalBehindCol, 0.0);
    }
    float3 opticalToRep = min(tauZ * density * opticalToRepCol, opticalNow);
    float3 opticalBehind = tauZ * density * opticalBehindCol;

    //視線側の吸収。視線上の空気の量で重み付けした、層ごとの平均の透過率を掛け合わせる(層どうしの前後関係は無視する近似)
    float tViewMax = isGroundHit ? tRep : FAR_DISTANCE; //地面に当たる視線は地面まで
    float3 viewAbsorb = 1.0;
    [unroll]
    for (int j = 0; j < MAX_ABSORB_LAYER; j++)
    {
        float r1, r2, soft1, soft2;
        float3 layerTau;
        if (!GetAbsorbLayer(j, X, H, r1, r2, soft1, soft2, layerTau)) { continue; }

        viewAbsorb *= LayerViewTransmittance(r1, r2, soft1, soft2, layerTau, rObs, mu, tViewMax, isGroundHit, X, density);
    }
    sky = StE_Finite(sky * viewAbsorb);

    float3 radiance = 0;
    [unroll]
    for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
    {
        float3 lightDir;
        float3 lightCol;
        float intensity;
        if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { continue; }

        //代表点での光源の天頂角、影の境目の高さと、それより上にある空気の割合(光源が地平線より上なら代表点の高さ・1)
        float cosSun = dot(repUp, lightDir);
        float hs = max(hRep, ShadowHeight(X, cosSun));
        float litRatio = exp(-min(hs - hRep, MAX_EXPONENT));

        //光源方向の光学的厚さは影の境目の高さで求める(地平線より上なら代表点。地平線より下で惑星を通り抜ける値を使わない)
        float3 sunOpticalLit = tauZ * density * ChapmanColumn(X, hs, cosSun);

        //Rayleigh：視線上で積分した透過率(密度の低い点で生まれた散乱光ほど赤化が弱い)
        float3 transR = RayleighTransmittance(opticalNow, opticalBehind, opticalToRep, sunOpticalLit, litRatio);

        //Mie：エアロゾルは地表付近に多いので、代表点の高さ(地平線の下では影の境目の高さ)での透過率
        float3 transM = exp(-min(sunOpticalLit, MAX_EXPONENT)) * litRatio;

        float cosTheta = dot(dir, lightDir);
        float3 scatter = (1.0 - _MieRatio) * PhaseRayleigh(cosTheta) * transR + _MieRatio * PhaseMie(cosTheta) * transM;

        //太陽側の吸収。太陽光は大気の外から層を順に通ってくるだけなので、全層の τ の合計(透過率の積は順番によらない)
        //影の境目の高さ hs(光が地面に当たらずに届くなら代表点の高さ)の点から、光源方向へ層を通る長さで求める
        //  光源が地平線より下でも影に入らない間は、代表点からの実際の経路(層を下りて近地点を過ぎ、また上る)
        //  影に入ると、地表に接する接線(影の境目を通る光)の経路
        //  光源の高度に対して連続に変わる(地平線で 0 → 最大と切り替わらない。Rayleigh の sunOpticalLit と同じ点)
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

        //光源ごとに無限大・NaN を除く(1 つの光源の夜側の計算が壊れても、ほかの光源の寄与ごと画素が潰れないように)
        radiance += StE_Finite(lightCol * intensity * scatter);
    }

    float3 col = sky * radiance;
#ifdef STE_USE_LAYER_SCATTER
    if (STE_LAYER_SCATTER_ON > 0.5)
    {
        col += LayerScatterRadiance(dir, up, rObs, X, H, tauZ, density, tViewMax, isGroundHit); //消散層自身の散乱光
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

    //地面から観測者の向きの柱の量 - 観測者から同じ向き(視線と逆向き)の柱の量
    //縁の画素は補間の誤差で地面から見た観測者の向きがわずかに地平線の下になるので、地平線で止める(惑星を通り抜ける値を使わない)
    float viewColumn = max(ChapmanColumn(X, 0.0, max(dot(-dir, n), 0.0)) - ChapmanColumn(X, h0, -mu), 0.0);
    float3 tau = tauZ * density * viewColumn;

    float tGround = length(n * X - up * rObs);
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

/// 地表の点 n × X に光源の向き lightDir から届く光の透過率(大気 + 吸収層)。光源が地平線より下では地平線の値(拡散反射は別に 0 になる)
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
