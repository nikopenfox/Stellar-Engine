# StEAtmosphere 吸収層 追補1：縁の硬さと、層の下から見た色の薄さの修正

前提：「StEAtmosphere_吸収層実装仕様.md」の内容が実装済みであること。
この追補で直すのは次の2点。

1. **縁が硬い**：地平線と、層の上端に接する角度（リム）に硬い線が出る
2. **層の下から見ると色が薄い**：地上から地平線を見ても、ピンクが淡すぎる

---

## 0. 原因のまとめ

| 症状 | 原因 |
|---|---|
| 地平線の段差 | 視線側の重み `w = (dir.y >= 0) ? exp(...) : 1.0` が、地平線で不連続に跳ぶ（元の仕様の誤り） |
| リムや層の上端の硬い線 | 箱型の殻は境界で密度が不連続。視線が殻に接する角度で、通る長さが √ の形で急に立ち上がる（傾きが無限大） |
| 下から見て色が薄い | `w` が「層の中心より上の空気の割合（鉛直方向で見た値）」なので、水平に近い視線で小さく出すぎる。実際は散乱光の大部分が**層の中で生まれ**、吸収を受けながら届いている。加えて、初期値の τ が小さすぎる |

---

## 1. 修正1：入れ子の殻で縁を柔らかくする

### 1.1 パラメータの追加
`_AbsorbShell` の空いていた zw を使う。

```hlsl
float4 _AbsorbShell[MAX_ABSORB_LAYER];  // x: 下端(km), y: 上端(km), z: 下側の縁の幅(km), w: 上側の縁の幅(km)
```

- 下端が地表（x = 0）の層は、地表で最も濃くあるべきなので、z = 0（下側はぼかさない）を基本とする。
- 縁の幅は、層の厚さの半分を超えないようにクランプする。

### 1.2 入れ子の殻への分割
1枚の層を、上下の境界を少しずつ内側にずらした **K 枚の殻**に分ける。

```hlsl
#define ABSORB_SUBSHELL 4

// j 番目の層の、k 番目の入れ子の殻（H 単位の半径）と、その殻に割り当てる鉛直 τ の割合
void GetSubShell(int j, int k, float X, float H, out float r1, out float r2, out float frac)
```

- k 番目の殻の範囲：
  - 下端 = 層の下端 + 下側の縁の幅 × (k + 0.5) / K
  - 上端 = 層の上端 − 上側の縁の幅 × (k + 0.5) / K
- **各殻の密度を同じにする**ため、τ は厚さに比例して配分する：
  - frac_k = 厚さ_k / Σ 厚さ
  - τ_k = τ_RGB × frac_k
- こうすると、重ねたときの密度の分布が、縁が K 段の階段状に立ち上がる**台形**になる。合計の鉛直 τ は元の τ_RGB と一致する。
- frac は層のパラメータだけで決まる。シェーダーで毎回計算してもよいが、C# 側で事前に計算して渡す方が軽い（配列 `_AbsorbSubFrac[MAX_ABSORB_LAYER]` の xyzw に K = 4 の値を入れる、など）。

### 1.3 区間を指定できる殻の通過長
2章で、視線の一部の区間だけで τ を求める必要があるので、区間の始点も指定できるようにする。

```hlsl
// 半径 R の球の内側を、レイが t∈[tMin, tMax] の間に通る長さ
float SpherePathRange(float r0, float mu, float R, float tMin, float tMax)
{
    float b = r0 * mu;
    float D = b * b - (r0 - R) * (r0 + R);
    if (D <= 0) return 0;
    float s = sqrt(D);
    return max(0, min(-b + s, tMax) - max(-b - s, tMin));
}

float ShellPathRange(float r0, float mu, float r1, float r2, float tMin, float tMax)
{
    return SpherePathRange(r0, mu, r2, tMin, tMax) - SpherePathRange(r0, mu, r1, tMin, tMax);
}

// j 番目の層の、区間 [tMin, tMax] での光学的厚み（入れ子の殻の合計）
float3 LayerTau(int j, float r0, float mu, float tMin, float tMax, float X, float H)
{
    float3 tau = 0;
    [unroll]
    for (int k = 0; k < ABSORB_SUBSHELL; k++)
    {
        float r1, r2, frac;
        GetSubShell(j, k, X, H, r1, r2, frac);
        tau += _AbsorbTau[j].rgb * frac * ShellPathRange(r0, mu, r1, r2, tMin, tMax) / max(r2 - r1, 1e-6);
    }
    return tau;
}
```

### 1.4 太陽側
元の仕様の太陽側の計算を、`LayerTau` に置き換える。

- 光源が地平線より上：`LayerTau(j, rRep, cosSun, 0, 1e9, X, H)`
- 光源が地平線より下：`2.0 * LayerTau(j, X, 0.0, 0, 1e9, X, H)`（元の仕様の近似をそのまま維持）

---

## 2. 修正2：視線側の重み付けを「視線上の空気の量」に置き換える

元の仕様 3.3 の `w` を使う処理は**削除**し、以下に置き換える。

### 2.1 考え方
目に届く散乱光は、視線上の各点で、その点の空気の量に比例して生まれる。視線を区間に分け、各区間の空気の量（Rayleigh と同じ単一 H の指数大気）で重み付けして、吸収層の透過率を平均する。

| 区間 | その区間で生まれた散乱光が受ける吸収 |
|---|---|
| 層の手前 | なし |
| 層の中 | 層の中で一様に生まれるとみなした平均の透過率 (1 − e^(−τ)) / τ |
| 層の奥 | e^(−τ)（層の全量） |

```
T = Σ（区間の空気の量 × その区間の透過率） / Σ（区間の空気の量）
```

- 地上から天頂を見る：層の中の空気が少なく、奥もほぼないので、吸収は弱い
- 地上から地平線を見る：空気の大部分が層の中にあるので、吸収が強く効く
- 値が幾何から連続的に決まるので、**地平線をまたいでも段差が出ない**（修正1の地平線の段差もここで解消する）

### 2.2 区間の求め方
1つの層（元の層の境界 [下端, 上端]。入れ子の殻ではなく外枠）について：

1. 外側の球（上端）とのレイの交差区間 [a1, a2]、内側の球（下端）との交差区間 [i1, i2] を求める（交差しなければ空）。
2. 層の区間 = [a1, a2] から [i1, i2] を除いたもの。これを [0, tViewMax] にクリップする。
   - 区間は**最大2つ**（宇宙や高高度からリムを見て、層を2回通る場合）。
   - 内側の球と交差しない、または下端が地表（下端 = 0 かつ地面で視線が止まる）なら1つ。
3. 視線の [0, tViewMax] を、手前の隙間・区間1・隙間・区間2・奥の隙間に分ける（空のものは飛ばす）。

### 2.3 区間の空気の量
点 t での高さと角度：

```
r(t)  = sqrt(r0² + 2·r0·μ·t + t²)
μ(t)  = (r0·μ + t) / r(t)
h(t)  = r(t) − X
```

区間 [ta, tb] の空気の量は、`ChapmanColumn` の差で求める。

- **地面に当たらない視線**：前向きの量 Cf(t) = `ChapmanColumn(X, h(t), μ(t))` を使い、区間の量 = Cf(ta) − Cf(tb)
- **地面に当たる視線**：前向きの量は、惑星を通り抜ける枝（大きな指数）に入り、大きな数どうしの差になって精度が落ちる。そのため、既存の `viewColumn` と同じく**逆向きの量**を使う。
  - Cr(t) = `ChapmanColumn(X, h(t), −μ(t))`（点 t から視線と逆向きに測った量。地面に当たる視線では −μ(t) > 0 なので安定した枝に入る）
  - 区間の量 = Cr(tb) − Cr(ta)

各区間の量は負にならないよう `max(…, 0)` でクランプする。分母は各区間の量の**合計**を使う（既存の `viewColumn` ではなく、合計で自己完結させる。比が1を超えないようにするため）。

### 2.4 計算の流れ

```hlsl
// 1つの層の、視線側の平均透過率
float3 LayerViewTransmittance(int j, float rObs, float mu, float tViewMax, bool isGroundHit, float X, float H)
{
    // 2.2 の手順で、区間の境界 t を手前から順に並べる（最大で 0, s1a, s1b, s2a, s2b, tViewMax）
    // 各区間について：
    //   gap（層の外） ：num += column * trans
    //   seg（層の中） ：tau = LayerTau(j, rObs, mu, ta, tb, X, H) * density
    //                  num += column * trans * AvgTrans(tau)
    //                  trans *= exp(-tau)
    //   den += column
    // return den > 0 ? num / den : 1;
}

// (1 − e^(−τ)) / τ。τ → 0 で 1 − τ/2 に切り替える
float3 AvgTrans(float3 tau)
{
    float3 t = max(tau, 1e-6);
    return lerp((1 - exp(-min(t, MAX_EXPONENT))) / t, 1 - 0.5 * tau, step(tau, 1e-4));
}
```

- `trans` は float3 で1から始め、層の区間を通るたびに e^(−τ) を掛けていく。2つ目の区間の奥には e^(−τ₁ − τ₂) が掛かる。
- 複数の層は、元の仕様どおり層ごとの透過率を**掛け合わせる**（層どうしの重なりによる前後関係は無視する近似）。
- `sky *= Π_j LayerViewTransmittance(j, …)`。掛ける位置は元の仕様と同じ（密度の補正の直後）。

### 2.5 負荷
1層あたり：球との交差2回、境界点での `ChapmanColumn` が最大6回、区間ごとに `LayerTau`（入れ子の殻 K 枚分）。
4層でも `ChapmanColumn` は24回程度で、PC 版の VRChat なら問題ない範囲。重い場合は `ABSORB_SUBSHELL` を2に下げる。

---

## 3. C# 側の変更

```csharp
[System.Serializable]
public struct AbsorbLayer
{
    public float bottomKm;     // 下端の高さ(km)
    public float topKm;        // 上端の高さ(km)
    public float softBottomKm; // 下側の縁の幅(km)。地表から始まる層は0
    public float softTopKm;    // 上側の縁の幅(km)
    public Vector3 tau;        // 鉛直方向の光学的厚み(RGB)
}
```

- `_AbsorbShell[i] = (bottomKm, topKm, softBottomKm, softTopKm)`
- 縁の幅は `Mathf.Min(soft, (topKm - bottomKm) * 0.5f)` でクランプしてから渡す。
- 入れ子の殻の frac を C# 側で計算する場合は、`_AbsorbSubFrac` を追加で渡す（1.2）。

---

## 4. 初期値の見直し

元の仕様の初期値は弱すぎた。0〜6 km の層を地上から水平に見ると、通る長さは鉛直方向の約46倍で、G = 0.012 では緑が2割程度しか減らない。

| 層 | 下端 | 上端 | 下側の縁 | 上側の縁 | τ_RGB |
|---|---|---|---|---|---|
| 0 | 0 km | 6 km | 0 km | 2 km | (0.004, 0.04, 0.008) |

G は 0.03〜0.05 の範囲で調整する。

---

## 5. 確認項目

1. **後方互換**：`_AbsorbLayerCount = 0` で、追補前・元の仕様前と同じ出力になる。
2. **地平線の連続性**：地上から地平線をゆっくり見下ろしたとき、dir.y = 0 で色が跳ばない。
3. **リムの柔らかさ**：宇宙から見たリムで、層の上端の位置に硬い線が出ない。縁の幅を0にすると従来どおり硬くなる（パラメータが効いていることの確認）。
4. **地上からの色**：天頂はほぼ変わらず、地平線のピンクが追補前より濃くなる。
5. **層の中にいるとき**：観測者を層の中（例：高さ 3 km）に置いても、破綻なく地平線がピンクになる。
6. **層の上端をまたぐとき**：観測者が層の上端を上下にまたいでも、色が連続的に変わる。
7. **地面に当たる視線**：高高度から真下や斜め下を見たとき、NaN・黒つぶれ・ちらつきが出ない（2.3 の逆向きの量の扱い）。
8. **負荷**：4層・4光源・K = 4 で、VR（両目）でのフレームレートの低下が許容範囲。
