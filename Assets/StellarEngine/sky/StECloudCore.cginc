//雲の計算の本体。StECloud.shader と StECloudDirCompute.shader が使う(詳細: docs/cloud.md シェーダーの式)
//STE_CLOUD_DIRECTIONAL を define すると、観測者の高さは常に _ObserverY
#ifndef STE_CLOUD_CORE_INCLUDED
#define STE_CLOUD_CORE_INCLUDED
#include "UnityCG.cginc"
#include "../Shaders/StEObserver.cginc"

#define CLOUD_MAX_STEPS 10 //StarSystemManager.CLOUD_STEPS_MAX と揃える
#define CLOUD_SHADOW_SOFT 0.05 //H 単位
#define CLOUD_MIN_COS_SUN 0.1 //光源側の雲の光学的厚さの見積もりで、cos(光源の天頂角)の下限
#define CLOUD_MIN_TRANS 0.005 //雲の透過率がこれを下回ったら積分を打ち切る
#define CLOUD_SHADOW_TAPS 3 //1 区間目はその点の値・2 区間目以降で雲マップを読む
#define CLOUD_DIFFUSE_K 0.75 //二流近似・StarSystemManager と揃える
#define CLOUD_DIFFUSE_GAIN (_CloudShadow.z) //StarSystemManager の cloudDiffuseGain
#define CLOUD_SAMPLES_PER_STEP 8 //_CloudSteps 1 あたりの小区間の数
#define CLOUD_MAX_SAMPLES 80 //小区間の数の上限(CLOUD_MAX_STEPS × CLOUD_SAMPLES_PER_STEP)
#define CLOUD_NEAR_KM 0.05 //観測者が雲の中にいるときの最初の小区間の長さ(km。ここから等比に広げる)
#define CLOUD_SIGMA_SPREAD 1.732 //一様分布なら ±√3 σ が値の範囲
#define CLOUD_NOISE_OCTAVES 4 //雲頂のフラクタルノイズのオクターブ数
#define CLOUD_LOD_SPREAD 0.15 //粗いミップで読むときに被覆率の smoothstep の幅を両側に広げる最大の量
#define CLOUD_LOD_SPREAD_LEVELS 6.0 //相対 2^-11 の誤差 3 つ分
#define CLOUD_SKIP_CHUNKS 8 //晴れた区間を飛ばす判定で、視線の区間を分ける数
#define CLOUD_SKIP_MARGIN 0.05 //晴れとみなす雲マップの最大の値の余裕(閾値 1 - 被覆率 からこれだけ下)
#define CLOUD_HALF_VAR_EPS 0.0015 //半精度の雲マップで G - R² が丸め誤差で揺れる分(相対 2^-11 の誤差 3 つ分)。これより小さい σ² は 0 とみなす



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

//使わない光源なら false(StEAtmosphere.shader と同じ)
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

//空のキーワード _LAYER_SCATTER と揃える
#define STE_ATM_DYNAMIC_SCATTER
#include "StEAtmosphereCommon.cginc"

//等方散乱を 1 とした値
float CloudHG(float g, float cosTheta)
{
    return (1.0 - g * g) / pow(max(1.0 + g * g - 2.0 * g * cosTheta, 1e-4), 1.5);
}

//二流近似。tauScaled は上にある雲の鉛直の光学的厚さ × (1 - ωg)
float CloudDiffuseTrans(float tauScaled)
{
    return 1.0 / (1.0 + CLOUD_DIFFUSE_K * max(tauScaled, 0.0));
}

//当たらなければ false。dr = r0 - R は呼ぶ側が高さの差から桁落ちなく求めて渡す
//詳細: docs/cloud.md 高さと球との交点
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

//km・海抜 0 基準。length(p) - 半径 は桁落ちするので使わない
//詳細: docs/cloud.md 高さと球との交点
float CloudHeightAt(float t, float rObs, float mu, float hObs)
{
    float q = t * (2.0 * rObs * mu + t);
    float r = sqrt(max(rObs * rObs + q, 0.0));
    return hObs + q / max(r + rObs, 1e-3);
}

//x 下端・y 雲頂・z 下側の縁・w 上側の縁(km、海抜 0 基準)

float CloudHeightProfile(float h, float4 col)
{
    return smoothstep(col.x, col.x + col.z, h) * (1.0 - smoothstep(col.y - col.w, col.y, h));
}

//∫_{-∞}^{h} smoothstep(a, a + w, x) dx
float SmoothstepIntegral(float h, float a, float w)
{
    float u = saturate((h - a) / w);
    float u3 = u * u * u;
    return w * (u3 - 0.5 * u3 * u) + max(h - (a + w), 0.0);
}

//詳細: docs/cloud.md 高さ方向の分布
float CloudProfileIntegral(float h, float4 col)
{
    return SmoothstepIntegral(h, col.x, col.z) - SmoothstepIntegral(h, col.y - col.w, col.w);
}

float CloudProfileAvgLinear(float ha, float hb, float4 col)
{
    float dh = hb - ha;
    if (abs(dh) < 1e-3) { return CloudHeightProfile(0.5 * (ha + hb), col); } //積分の差の桁落ちを避ける
    return saturate((CloudProfileIntegral(hb, col) - CloudProfileIntegral(ha, col)) / dh);
}

//点で読まないので縞が出ない。最も低い点をまたぐなら 2 つに分ける
float CloudProfileAvg(float ta, float tb, float ha, float hb, float rObs, float mu, float hObs, float4 col)
{
    float tMin = -rObs * mu;
    if (tMin > ta && tMin < tb)
    {
        //桁落ちしない形
        float hMin = hObs - rObs * mu * mu / (1.0 + sqrt(saturate(1.0 - mu * mu)));
        float w0 = tMin - ta;
        float w1 = tb - tMin;
        return (w0 * CloudProfileAvgLinear(ha, hMin, col) + w1 * CloudProfileAvgLinear(hMin, hb, col)) / max(w0 + w1, 1e-6);
    }
    return CloudProfileAvgLinear(ha, hb, col);
}

//---- 雲頂のフラクタルノイズ ----
//frac(sin(…)) は GPU によって精度が落ちるので使わない
float CloudHash(uint2 p)
{
    uint h = p.x * 0x8da6b343u ^ p.y * 0xd8163841u;
    h ^= h >> 13;
    h *= 0x5bd1e995u;
    h ^= h >> 15;
    return (h & 0x00FFFFFFu) / 16777215.0;
}

//雲マップのタイルと同じ周期にする(詳細: docs/cloud.md 値ノイズの周期)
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

//uv は雲マップの UV。格子が読む範囲より細かいオクターブは平均の 0.5 に寄せる
//(遠くでちらつかないように)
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

//詳細: docs/cloud.md 雲頂の高さ
float CloudTopRatio(float m)
{
    float lo = 1.0 - _CloudCover.x;
    float r = saturate((m - lo) / max(1.0 - lo, 1e-3));
    float rnd = saturate(_CloudForm.x);
    return rnd > 1e-3 ? sqrt(saturate(r / rnd)) : 1.0;
}

//下端は平ら・縁の幅は厚さの半分まで
float4 CloudEnvelope(float top)
{
    float tk = max(top - _CloudShape.x, 1e-3);
    return float4(_CloudShape.x, _CloudShape.x + tk, clamp(_CloudShape.z, 1e-3, 0.5 * tk), clamp(_CloudShape.w, 1e-3, 0.5 * tk));
}

//η は雲底 0〜ノイズで上下した上端 envTop が 1
float CloudHeightShift(float h, float envTop)
{
    float eta = saturate((h - _CloudShape.x) / max(envTop - _CloudShape.x, 1e-3));
    return _CloudCover.x * saturate(_CloudForm.x) * eta * eta;
}

//_CloudLight.w km までぼかす。0 以下ならぼかさない(-1 を返す)
float CloudShapeLod()
{
    if (_CloudLight.w <= 0) { return -1.0; }
    float texSize = max(max(_CloudMap_TexelSize.z, _CloudMap_TexelSize.w), 1.0);
    float texelKm = max(_CloudCover.w, 1e-3) / texSize;
    return clamp(log2(max(_CloudLight.w / texelKm, 1.0)), 0.0, 12.0);
}

//雲底の輪郭は細かい模様のまま、雲頂の高さは形の値で決める
//詳細: docs/cloud.md 雲頂の高さ
#define CLOUD_FINE_HEIGHT 0.3
float CloudHeightValue(float m, float mShape, float spread, float spreadShape, float h, float envTop, out float spreadEff)
{
    float eta = saturate((h - _CloudShape.x) / max(envTop - _CloudShape.x, 1e-3));
    float w = saturate(eta / CLOUD_FINE_HEIGHT);
    spreadEff = lerp(spread, spreadShape, w);
    return lerp(m, mShape, w) - CloudHeightShift(h, envTop);
}

//自己遮蔽の光路で読む点用
float4 CloudColumnNoNoise(float m)
{
    float thick = max(_CloudShape.y - _CloudShape.x, 1e-3);
    return CloudEnvelope(_CloudShape.x + thick * CloudTopRatio(m));
}

//envTop はノイズだけで上下した上端
//詳細: docs/cloud.md 雲頂の高さ
float4 CloudColumn(float m, float fbm, out float envTop)
{
    float thick = max(_CloudShape.y - _CloudShape.x, 1e-3);
    float nz = 1.0;
    if (_CloudForm.y > 0) { nz = lerp(1.0, 2.0 * fbm, saturate(_CloudForm.y)); }
    envTop = _CloudShape.x + max(thick * saturate(nz), 1e-3);
    return CloudEnvelope(_CloudShape.x + thick * saturate(nz * CloudTopRatio(m)));
}

//p は惑星の中心からの位置 km(観測者は (0, rObs, 0))
//水平の座標は p の向きの水平成分 × 基準面の半径 − 風のずれ
float2 CloudUV(float3 p, float Rref)
{
    //補間は 10 秒まで(エディタでは _Time.y と Manager の時刻が揃わない)
    float2 wind = _CloudWind.xy + _CloudWind.zw * clamp(_Time.y - _CloudWindTime, 0.0, 10.0);
    float2 q = p.xz * (Rref / max(length(p), 1e-3)) - wind;
    return q / max(_CloudCover.w, 1e-3);
}

//焼き込んでいない雲マップ(_CloudForm.w = 0)は σ がわからないので、ミップの段数で広げる
//詳細: docs/cloud.md 読んだ範囲の扱い
float CloudSpread(float m, float m2, float lod)
{
    if (_CloudForm.w > 0.5)
    {
        //半精度の丸め誤差の分を引いてから σ にする(引かないと輪郭がちらつく)
        float var = m2 - m * m - CLOUD_HALF_VAR_EPS * max(m2, m * m);
        return CLOUD_SIGMA_SPREAD * sqrt(max(var, 0.0));
    }
    return CLOUD_LOD_SPREAD * saturate(lod / CLOUD_LOD_SPREAD_LEVELS);
}

//spread は CloudSpread
float CloudCoverage(float m, float spread)
{
    float lo = 1.0 - _CloudCover.x;
    return smoothstep(lo - spread, lo + max(_CloudCover.y, 1e-3) + spread, m);
}

//詳細: docs/cloud.md 読んだ範囲の扱い
float CloudCoverageAvg(float mA, float mB, float spread)
{
    float a = 1.0 - _CloudCover.x - spread;
    float w = max(_CloudCover.y, 1e-3) + 2.0 * spread;
    float dm = mB - mA;
    if (abs(dm) < 1e-4) { return smoothstep(a, a + w, 0.5 * (mA + mB)); }
    return saturate((SmoothstepIntegral(mB, a, w) - SmoothstepIntegral(mA, a, w)) / dm);
}

//---- 読んだ範囲の中で雲のある割合 ----
//不透明度 = f (1 - e^(-τ × 被覆率 / f))。値は m ± spread に一様に分布するとみなす
//不透明度 = f (1 - e^(-τ × 被覆率 / f))(詳細: docs/cloud.md 読んだ範囲の扱い)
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

//r = (x - (1 - 被覆率)) / 被覆率 の範囲の平均(閾値より下は 0)
//詳細: docs/cloud.md 読んだ範囲の扱い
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
//1 タイルはマップ 1 枚の大きさを割り切れる数に丸める(風のずれの剰余で跳ばないように)
//詳細: docs/cloud.md 縁の侵食の 3D ノイズ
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

//gx・gy は読む範囲の 2 つの軸(UV)。lod は長い方の軸のミップ
//詳細: docs/cloud.md 雲マップを読む範囲
void CloudSampleMap(float2 uv, float2 gx, float2 gy, float lod, float h, out float m, out float spread, out float4 col, out float envTop, out float mShape, out float spreadShape)
{
    float4 c = tex2Dgrad(_CloudMap, uv, gx, gy);
    m = c.a;
    float m2 = _CloudForm.w > 0.5 ? c.g : m * m;
    spread = CloudSpread(m, m2, lod);
    [branch] if (_CloudDetail.x > 0 && _CloudDetail.z > 0)
    {
        //縁ほど強く削る(足すと晴れた所に破片の雲が生まれる)
        float lo = 1.0 - _CloudCover.x;
        float r = saturate((m - lo) / max(_CloudCover.x, 1e-3));
        float edge = 1.0 - saturate(r * _CloudDetail.w);
        float sp;
        float w = _CloudDetail.z * edge;
        m -= w * CloudDetail(uv, lod, h, sp);
        //細部は元の雲マップと独立なので、ばらつきは 2 乗で足す
        spread = sqrt(spread * spread + w * w * sp * sp);
    }
    float sl = CloudShapeLod();
    float lodShape = lod;
    mShape = m;
    spreadShape = spread;
    //焼き込んだ雲マップは R に焼いてある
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

//lenSeg は端点の間隔 km・dlnT は端点の距離の対数の天頂角に対する変化率
//詳細: docs/cloud.md 雲マップを読む範囲
void CloudSampleAt(float t, float lenSeg, float dlnT, float3 o3, float3 dir, float Rref, float rObs, float mu, float hObs,
    float pixAng, float lodPerKm, float maxDist, out float h, out float m, out float spread, out float4 col, out float fade, out float2 uv, out float envTop, out float mShape, out float spreadShape)
{
    h = CloudHeightAt(t, rObs, mu, hObs);
    float3 p = o3 + dir * t;
    float rP = max(length(p), 1e-3);
    float3 n = p / rP;
    float cosV = dot(dir, n);
    float sinV = sqrt(saturate(1.0 - cosV * cosV));
    //真上・真下を見るときは向きによらないので適当な向き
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

//2 区間目以降の雲の量を返す(1 区間目は呼ぶ側がその点の値で求める)
//詳細: docs/cloud.md 光
float CloudShadowExtra(float2 uv, float h, float2 sunUVPerKm, float tanE, float s, float lod)
{
    float sum = 0.0;
    [unroll]
    for (int j = 1; j < CLOUD_SHADOW_TAPS; j++)
    {
        float hLo = h + j * s * tanE;
        if (hLo >= _CloudShape.y) { break; }
        float hHi = (j == CLOUD_SHADOW_TAPS - 1) ? _CloudShape.y + 1.0 : h + (j + 1) * s * tanE;
        float2 uvT = uv + sunUVPerKm * ((j + 0.5) * s); //縁の侵食は光路の点では省く(粗いミップで読むので細部はほぼ平均)
        float4 c = tex2Dlod(_CloudMap, float4(uvT, 0, lod));
        float m = c.a;
        float m2 = _CloudForm.w > 0.5 ? c.g : m * m;
        float spr = CloudSpread(m, m2, lod);
        float cov = CloudCoverage(m, spr);
        if (cov <= 0) { continue; }
        cov *= saturate(CloudMargin(m, spr) / max(CloudFraction(m, spr), 1e-4)); //薄い所は中身も薄い
        //柱の形は雲頂のノイズを省く(負荷を抑える)
        float sl = CloudShapeLod();
        float mS = m;
        [branch] if (sl > lod) { mS = min(m, tex2Dlod(_CloudMap, float4(uvT, 0, sl)).a); }
        float4 col = CloudColumnNoNoise(mS);
        sum += cov * max(CloudProfileIntegral(hHi, col) - CloudProfileIntegral(hLo, col), 0.0);
    }
    return sum;
}

//位相関数は掛けずに別に返す(散乱して届く光は等方)
//nP は点の向き・floorH は見えない底から基準面までの高さ / H
float3 CloudLightIn(int k, float3 nP, float hKm, float3 dir, float X, float H, float floorH, float3 tauZ, float density, float g, out float cosSun, out float phase)
{
    cosSun = 1;
    phase = 1;
    float3 lightDir;
    float3 lightCol;
    float intensity;
    if (!StE_GetAtmLight(k, lightDir, lightCol, intensity)) { return 0; }

    float hH = max(hKm / H + floorH, 0.0); //|p| - 半径 は桁落ちするので高さから
    float rH = X + hH;
    cosSun = dot(nP, lightDir);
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

//乗算済みの色とアルファ(見え方の圧縮の後)を返す。pixel はブルーノイズを読む画素の座標
//pixAngIn は画素の角度(rad・0 以下なら視線の向きの微分から求める)
float4 StE_CloudRender(float3 dir, float2 pixel, float pixAngIn)
{
    float mu = dir.y;

    //X は見えない底の半径 / H・h0 は底からの観測者の高さ / H
    float H, X, density;
    float3 tauZ;
    StE_AtmBasics(H, X, tauZ, density);
    float Rref = max(_PlanetRadius, 1.0); //基準面(海抜0)の半径 km
    float floorH = Rref / H - X;
    #ifdef STE_CLOUD_DIRECTIONAL
    float obsY = _ObserverY; //方向テクスチャにはカメラがない
#else
    float obsY = _UseObserverY > 0.5 ? _ObserverY : _WorldSpaceCameraPos.y;
#endif
    float alt = (obsY - _SeaLevelY) * _AltitudeScale * 0.001 / H;
    float h0 = max(0.0, alt + floorH);
    float rObsH = X + h0;
    float rObs = rObsH * H; //km
    float hObs = max(alt, -floorH) * H; //km・rObs - Rref は桁落ちするので alt から

    float tGroundH = StE_GroundHitDistance(X, h0, mu);
    bool isGroundHit = tGroundH >= 0;
    float tGround = isGroundHit ? tGroundH * H : FAR_DISTANCE;

    float Rb = Rref + _CloudShape.x;
    float topH = max(_CloudShape.y, _CloudShape.x + 1e-3); //km・Rt - Rref は桁落ちするので直接持つ
    float Rt = Rref + topH;
    float bN, bF, tN, tF;
    bool hasB = CloudSphereHit(rObs, mu, hObs - _CloudShape.x, Rb, bN, bF);
    bool hasT = CloudSphereHit(rObs, mu, hObs - topH, Rt, tN, tF);
    float tS = 0.0;
    float tE = 0.0;
    //詳細: docs/cloud.md 雲マップを読む範囲
    float sinMu = sqrt(saturate(1.0 - mu * mu));
    float dlnB = rObs * sinMu / max(0.5 * (bF - bN), 1e-3);
    float dlnTop = rObs * sinMu / max(0.5 * (tF - tN), 1e-3);
    float dlnS = 0.0;
    float dlnE = 0.0;
    if (hObs < _CloudShape.x) //雲の下
    {
        tS = bF;
        tE = tF;
        dlnS = dlnB;
        dlnE = dlnTop;
    }
    else if (hObs <= topH) //雲の中
    {
        bool isBase = hasB && bN > 0;
        tE = isBase ? bN : tF;
        dlnE = isBase ? dlnB : dlnTop;
    }
    else if (hasT && tN > 0) //雲の上
    {
        bool isBase = hasB && bN > 0;
        tS = tN;
        tE = isBase ? bN : tF;
        dlnS = dlnTop;
        dlnE = isBase ? dlnB : dlnTop;
    }
    float maxDist = max(_CloudLight.z, 1e-3);
    if (maxDist < min(tE, tGround)) { dlnE = 0.0; } //最大の距離は視線の向きによらない
    else if (tGround < tE)
    {
        //底の球との交点(rObs² - 底の半径² = h0 (2X + h0) H²)
        float bG = rObs * mu;
        float sqG = sqrt(max(bG * bG - h0 * (2.0 * X + h0) * H * H, 0.0));
        dlnE = rObs * sinMu / max(sqG, 1e-3);
    }
    tE = min(tE, min(tGround, maxDist));
    bool isHit = tE > tS;

    //2D は殻の中央の高さの球との交点・ボリューメトリックは区間の中点
    //勾配は分岐の外で求める(当たらない画素も区間の端から連続な点にする)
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
    //代表点の UV の微分は地平線で跳ぶので、視線の向きの微分から求める
    float3 dirDx = ddx(dir);
    float3 dirDy = ddy(dir);
    float pixAng = pixAngIn > 0 ? pixAngIn : sqrt(max(max(dot(dirDx, dirDx), dot(dirDy, dirDy)), 1e-14));
#else
    float2 uvR = CloudUV(pR, Rref);
    float2 uvDx = ddx(uvR);
    float2 uvDy = ddy(uvR);
    float lod = 0.5 * log2(max(max(dot(uvDx, uvDx), dot(uvDy, uvDy)), 1e-12)) + log2(texN);
    lod = clamp(lod, 0.0, 12.0);
#endif

    if (!isHit || _CloudCover.x <= 0) { return 0; }

#ifdef _CLOUD_VOLUME
    //観測者が雲の中なら CLOUD_NEAR_KM から等比に広げ、最初の [0, CLOUD_NEAR_KM] も 1 つの小区間にする
    int steps = (int)clamp(_CloudSteps, 2.0, (float)CLOUD_MAX_STEPS);
    int n = min(steps * CLOUD_SAMPLES_PER_STEP, CLOUD_MAX_SAMPLES);
    float tA = max(tS, min(CLOUD_NEAR_KM, 0.5 * tE));
    bool hasNear = tA > tS; //最初の [tS, tA] を別の小区間にする
    int nGeo = hasNear ? n - 1 : n;
    float logRatio = log(max(tE, tA * 1.0001) / tA) / nGeo; //小区間ごとの距離の比の対数
    float gap = exp(logRatio) - 1.0; //端点の間隔 / 距離
    float nearLen = hasNear ? tA - tS : 0.0;

    //晴れた区間を飛ばす(skipMask のビット)
    //詳細: docs/cloud.md 晴れた区間を飛ばす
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
            float lodC = min(ceil(log2(max(extTex, 1.0))), 14.0); //隣の段と混ぜない
            float bMax = tex2Dlod(_CloudMap, float4(0.5 * (uv0 + uv1), 0, lodC)).b;
            if (bMax < thr) { skipMask |= (1u << ck); }
        }
        if (skipMask == (1u << CLOUD_SKIP_CHUNKS) - 1u) { return 0; } //視線の区間全体が晴れ
    }
#endif

    //km⁻¹。実効の厚さで割り、鉛直の合計を光学的厚さにする
    float thick = topH - _CloudShape.x;
    float thickEff = max(thick - 0.5 * (min(_CloudShape.z, 0.5 * thick) + min(_CloudShape.w, 0.5 * thick)), 1e-3);
    float sigma = max(_CloudCover.z, 0.0) / thickEff;
    float3 albedo = saturate(_CloudScatter.rgb);
    float g = clamp(_CloudScatter.a, -0.99, 0.99);
    float sunTauScale = saturate(1.0 - dot(albedo, 1.0 / 3.0) * g); //多重散乱の近似

    //ボリューメトリックは区間の手前と奥の 2 点で求めて距離で補間する
    //詳細: docs/cloud.md 光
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
    float phaseK[MAX_LIGHT_SOURCE]; //視線と光源の向きだけで決まる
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

    //自己遮蔽は最も明るい光源(0 番)だけ。光源が真上なら真上の量で正しいので使わない
    float shS = max(_CloudShadow.y, 0.01); //km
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
    //区間の間隔と端点で読む範囲の大きい方までぼかす
    //詳細: docs/cloud.md 光
    float shLod = clamp(log2(max(shS * lodPerKm, 1.0)), 0.0, 12.0);

    float3 radiance = 0;
    float trans = 1.0; //灰色
    float tView = tR; //視線側の大気の透過率を求める距離

#ifdef _CLOUD_VOLUME
    //端点で読み(隣と共有して n + 1 回)、その間は値が直線で変わるとみなして積分する
    float invSpan = 1.0 / max(tE - tS, 1e-3);

    //a 始点・b 終点。始点は晴れた区間を飛ばした後に読み直す
    float ta = tS;
    float ha = 0, ma = 0, sa = 0, fa = 0, ra = 0;
    float4 ca = 0;
    //変化率は区間の端の等比の内分と同じ割合で混ぜる(tA = CLOUD_NEAR_KM は向きによらない)
    float dlnA = hasNear ? 0.0 : dlnS;
    float2 uva = 0;
    float ea = 0; //ノイズで上下した上端
    float msa = 0, ssa = 0; //雲頂の高さを決める形の値とそのばらつきの幅
    bool aValid = false;
    float fka = 0.0; //始点の等比の内分の割合
    //内側の端点を区切り 1 つ分の幅の中でずらす(全端点で同じ量なので順序は保つ)
    float jit = 0.0;
    if (_CloudJitter > 0)
    {
        float2 px = pixel;
        float bn = tex2Dlod(_CloudNoise, float4(px * _CloudNoise_TexelSize.xy, 0, 0)).r;
        //番号は 90 fps 相当の時刻を 4096 で剰余を取り、掛け算の桁落ちを避ける
        if (_CloudJitterAnim > 0.5) { bn = frac(bn + 0.618034 * fmod(floor(_Time.y * 90.0), 4096.0)); }
        jit = (bn - 0.5) * _CloudJitter;
    }
    //自己遮蔽：端点での光源の高度の tan と 2 区間目以降の雲の量
    float tanA = 0.0;
    float exA = 0.0;
    float wSum = 0.0; //各小区間の見えている不透明度
    float twSum = 0.0;
    [loop]
    for (int si = 0; si < CLOUD_MAX_SAMPLES; si++)
    {
        if (si >= n || trans < CLOUD_MIN_TRANS) { break; }
        int ki = si + 1;
        int gi = hasNear ? ki - 1 : ki; //0 が tA・nGeo が tE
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
            ra = CloudMargin(ma, sa); //高さで上がる閾値を引く前の値で求める
            ma = CloudHeightValue(ma, msa, sa, ssa, ha, ea, sa);
            float cosA0 = lerp(cosN[0], cosF[0], saturate((ta - tS) * invSpan));
            tanA = cosA0 / max(sqrt(saturate(1.0 - cosA0 * cosA0)), 1e-3);
            exA = 0.0;
            //?: は両辺を計算するので、OFF のときに雲マップを読まないよう if で分ける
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
        float4 colS = 0.5 * (ca + cb); //両端の平均
        float spreadS = 0.5 * (sa + sb);
        float covD = CloudCoverageAvg(ma, mb, spreadS); //読んだ範囲の密度の平均
        float frac = max(CloudFractionAvg(ma, mb, spreadS), covD); //雲のある割合
        float cov = frac > 0 ? covD / frac : 0.0; //雲のある所の密度
        cov *= frac > 0 ? saturate(0.5 * (ra + rb) / frac) : 0.0; //薄い所は中身も薄くする
        float cover = frac * (0.5 * (fa + fb)); //最大の距離の手前で消す分を含む
        //上ほど細くするのは高さで上がる閾値が受け持つ
        float4 envS = CloudEnvelope(0.5 * (ea + eb));
        float dens = (cov > 0 && cover > 0) ? cov * CloudProfileAvg(ta, tb, ha, hb, rObs, mu, hObs, envS) : 0.0;
        //光源側：雲マップの値は雲頂まで同じとみなす
        //被覆率・柱の形は密度と同じ小区間の値(端点の値だと縁でちらつく)
        float colTop = CloudProfileIntegral(colS.y, colS);
        float aboveS = sigma * cov * max(colTop - CloudProfileIntegral(ha, colS), 0.0) * sunTauScale;
        float aboveE = sigma * cov * max(colTop - CloudProfileIntegral(hb, colS), 0.0) * sunTauScale;
        //自己遮蔽：1 区間目はこの小区間の雲・2 区間目以降は光源の方向で読んだ雲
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
        //小区間の中の散乱光を解析的に積分する(StEDisk の体積描画と同じ)
        //詳細: docs/cloud.md 光
        float sL = saturate((t - tS) * invSpan);
        //上にある雲の τ は小区間の中央の値(e^(-τ) ほど急に変わらない)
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
            //e^(-τA) τK (1 - e^(-x)) / x・x = τK + τB - τA(τK = ρℓ)
            float x = tauStep + tauB - tauA;
            float gK = abs(x) < 1e-4 ? tauStep * (1.0 - 0.5 * x) : tauStep * (1.0 - exp(-clamp(x, -MAX_EXPONENT, MAX_EXPONENT))) / x;
            inScatter += lightK * (phaseK[k2] * exp(-min(tauA, MAX_EXPONENT)) * gK);
            //上面からの入射は cos に比例
            float lost = 1.0 - exp(-min(upMid * invCos, MAX_EXPONENT));
            inScatter += lightK * (CLOUD_DIFFUSE_GAIN * saturate(cosL) * lost * diffT * aIn);
        }
        //雲の底ほど・厚い雲ほど暗い
        inScatter += ambient * (diffT * aIn);

        float w = trans * a;
        wSum += w;
        twSum += w * t;
        radiance += trans * albedo * cover * StE_Finite(inScatter);
        trans *= 1.0 - a;
    }
    //手前の雲が奥の代表点のかすみで消えないように
    if (wSum > 1e-6) { tView = twSum / wSum; }
#else
    //2D：殻の中央の高さで雲マップを 1 回読み、区間の長さ × 平均の消散係数を光学的厚さにする
    {
        //平均の消散係数 = σ × 柱の分布の積分 / 殻の厚さ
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

    //遠い雲ほど空のかすみに溶ける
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

    //消える空のうち雲より手前の散乱光を足し戻す
    //詳細: docs/cloud.md 手前の空の散乱光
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
    float3 colOwn = StE_Finite(radiance * viewTrans) * (_Brightness * _CloudBrightness * fade); //かすみの透過率を掛けた分
    float3 colHaze = skyFront * alpha; //雲より手前の空の散乱光
    float3 col = colOwn + colHaze;
    //白へは寄せない(StE_ObserverCompress)。乗算済みの色を一度アルファで割ってから圧縮する
    //詳細: docs/cloud.md トーン
    float3 colUn = col / max(alpha, 1e-4);
    const float3 lumW = float3(0.2126, 0.7152, 0.0722);
    float lOwn = dot(max(colOwn, 0.0), lumW);
    float lHaze = dot(max(colHaze, 0.0), lumW);
    float wOwn = lOwn / max(lOwn + lHaze, 1e-8);
    float3 toned = lerp(StE_ObserverSky(colUn), StE_ObserverCompress(colUn), wOwn);
    return float4(toned * alpha, alpha);
}

//---- 方向テクスチャの形(方位 × 仰角。仰角は地平線の近くほど細かい) ----
//詳細: docs/cloud.md 方向テクスチャの形
#define CLOUD_DIR_A0 0.1 //rad・小さいほど地平線に集める

float CloudDirLog() { return log(1.0 + UNITY_HALF_PI / CLOUD_DIR_A0); }

float2 CloudDirToUV(float3 d)
{
    float az = atan2(d.x, d.z);
    float e = asin(clamp(d.y, -1.0, 1.0));
    float s = log(1.0 + abs(e) / CLOUD_DIR_A0) / CloudDirLog();
    return float2(az / UNITY_TWO_PI + 0.5, 0.5 + 0.5 * (e < 0 ? -s : s));
}

//texSize はテクセル。pixAng に 1 テクセルの角度の大きい方を返す
float3 CloudUVToDir(float2 uv, float2 texSize, out float pixAng)
{
    float az = (uv.x - 0.5) * UNITY_TWO_PI;
    float s = (uv.y - 0.5) * 2.0;
    float ae = CLOUD_DIR_A0 * (exp(abs(s) * CloudDirLog()) - 1.0);
    float e = s < 0 ? -ae : ae;
    float ce = cos(e);
    float dE = 2.0 * CloudDirLog() * (ae + CLOUD_DIR_A0) / max(texSize.y, 1.0);
    float dA = UNITY_TWO_PI * ce / max(texSize.x, 1.0);
    pixAng = max(dE, dA);
    return float3(ce * sin(az), sin(e), ce * cos(az));
}

#endif
