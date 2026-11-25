# StEAtmosphere：LUT の役割変更と吸収層の実装 仕様

対象：`Shader "StellarEngine/StEAtmosphere"`、`AtmosphereLUTBaker`、`StarSystemManager`（シェーダーへ値を渡している側）

---

## 1. 背景と目的

### 現状の構造
- `_AtmLUT`（N×1）は、空のグラデーションから焼き込んだ**海抜0での視線経路の色**。位相関数と太陽側の透過率は焼き込み時に取り除いてある。
- 実行時は「視線の空気の量 m → 海抜0で同じ m になる天頂角」に変換して LUT を引き、密度の補正・位相関数・太陽側の透過率（Chapman 近似）・惑星の影（代表点方式）を解析的に掛けている。

### 問題点
惑星固有の色（例：ピンクの地平線＋薄青の天頂）を LUT のグラデーションに直接焼き込んでいるため、
- 大気全体が単一スケールハイト H で相似だと仮定され、**低い吸収層より上に出たときの変化**（水平方向からピンクが抜ける）が出ない
- 薄明の色の変化が `_ZenithOpticalDepth` 1組の赤化だけで決まり、**吸収層を太陽光が斜めに通ることによる色の変化**が出ない
- 宇宙から見たリムが地平線の色で固定され、**層構造（ピンク→ラベンダー→淡青など）**が出ない

### 目的
- LUT には **Rayleigh＋Mie（単一 H）だけの色**を入れ、惑星固有の色付けは**吸収層**で行う。
- 吸収層は**複数枚**持てる。各層は **RGB ごとに独立した吸収係数**と、**層ごとに異なる強さ**を持つ（ある層は緑を吸い、別の層は赤を吸う、など）。
- 既存の Chapman 近似、代表点方式による自己遮蔽、複数光源の仕組みはそのまま残す。

---

## 2. 吸収層のモデル

### 定義
各層は「高さが一定の範囲にある一様な球殻」として近似する。

| パラメータ | 型 | 内容 |
|---|---|---|
| 下端の高さ | km（海抜0基準） | 殻の内側の半径 = 惑星半径 + 下端 |
| 上端の高さ | km（海抜0基準） | 殻の外側の半径 = 惑星半径 + 上端 |
| τ_RGB | float3 | その層の**鉛直方向の光学的厚み**（RGB ごと）。色と強さの両方を表す |

- τ を鉛直方向の値で指定するので、層の幅や高さを変えても**天頂方向の透過率は τ だけで決まる**（T = e^(−τ)）。幅と高さは「天頂と地平線の効き方の差」を調整するつまみになる。
- 層は重なってもよい。順番の並べ替えは不要。

### 視線が殻を通る長さ
レイ p + t·d（t ≥ 0）が、半径 R の球の内側を t ∈ [0, tMax] の範囲で通る長さを解析的に求める。

```
b = r0 · μ          （μ = 視線と鉛直方向の内積）
D = b² − (r0 − R)(r0 + R)    ← r0² − R² を桁落ちしにくい形で
D ≤ 0 なら 0
長さ = max(0, min(−b + √D, tMax) − max(−b − √D, 0))
```

殻 [r1, r2] を通る長さ = 球 r2 の長さ − 球 r1 の長さ。
宇宙からリムを見たときのように殻を2回通る場合も、この差で自動的に合計される。

光学的厚み：τ_path = τ_RGB × 殻を通る長さ / (r2 − r1)
（長さと厚さはどちらもシェーダー内の H 単位でよい。比なので単位は打ち消し合う）

---

## 3. シェーダーの変更

### 3.1 追加する定義・変数

```hlsl
#define MAX_ABSORB_LAYER 4

float  _AbsorbLayerCount;                 // 使う層の数（0〜MAX_ABSORB_LAYER）
float4 _AbsorbShell[MAX_ABSORB_LAYER];    // x: 下端(km), y: 上端(km), zw: 未使用
float4 _AbsorbTau[MAX_ABSORB_LAYER];      // rgb: 鉛直方向の光学的厚み, a: 未使用
```

- 配列は Properties ブロックで宣言できないので、**Properties には追加しない**。C# 側から `Material.SetVectorArray` / `SetFloat` で渡す（4章）。
- `_AbsorbLayerCount = 0`（既定）のとき、**出力が現行と完全に一致**すること。

### 3.2 追加する関数

```hlsl
// 半径 R の球の内側を、レイが t∈[0, tMax] の間に通る長さ（H 単位）
float SpherePath(float r0, float mu, float R, float tMax)
{
    float b = r0 * mu;
    float D = b * b - (r0 - R) * (r0 + R);
    if (D <= 0) return 0;
    float s = sqrt(D);
    return max(0, min(-b + s, tMax) - max(-b - s, 0));
}

// 殻 [r1, r2] の内側を通る長さ
float ShellPath(float r0, float mu, float r1, float r2, float tMax)
{
    return SpherePath(r0, mu, r2, tMax) - SpherePath(r0, mu, r1, tMax);
}

// j 番目の層の殻の半径（H 単位）
void GetAbsorbShell(int j, float X, float H, out float r1, out float r2)
{
    r1 = X + max(_AbsorbShell[j].x, 0) / H;
    r2 = X + max(_AbsorbShell[j].y, _AbsorbShell[j].x + 1e-3) / H;  // 厚さ0を避ける
}
```

### 3.3 視線側の吸収（`frag` 内、密度の補正の直後）

目に届く散乱光は視線上の各所で生まれるので、**散乱がその層より奥で起きたか**で吸収を受けるかが変わる。層ごとに「散乱光のうち層の奥で生まれた割合」w を掛ける。

- 低い層：散乱光のほぼ全量が層を通るので w ≈ 1（強く効く）
- 高い層：空気の大部分は層より下にあるので w が小さい（主に太陽側の吸収として効く）

```hlsl
// 地面に当たる視線は地面まで（tRep は地面の点までの距離、H 単位）
float tViewMax = isGroundHit ? tRep : 1e9;

float3 viewAbsorb = 1;
[unroll]
for (int j = 0; j < MAX_ABSORB_LAYER; j++)
{
    if (j >= _AbsorbLayerCount) break;
    float r1, r2;
    GetAbsorbShell(j, X, H, r1, r2);
    float3 tau = _AbsorbTau[j].rgb * density * ShellPath(rObs, dir.y, r1, r2, tViewMax) / (r2 - r1);

    // 散乱光のうち層の奥で生まれた割合（単一 H の指数大気で、層の中心より上の空気の割合）
    // 下向き・リム方向の視線は、密な空気が層の奥にあるのでほぼ全量とみなす
    float hMid = 0.5 * (r1 + r2) - X;
    float w = (dir.y >= 0) ? exp(-min(max(hMid - h0, 0), MAX_EXPONENT)) : 1.0;

    viewAbsorb *= (1 - w) + w * exp(-min(tau, MAX_EXPONENT));
}
sky *= viewAbsorb;
```

- `density`（`_Density`）を τ に掛けるかどうかは要検討。吸収層も大気と一緒に濃さを変えたいなら掛ける（上のコードは掛けている）。独立させるなら外して、層ごとの τ で調整する。

### 3.4 太陽側の吸収（光源ごとのループ内）

太陽光は大気の外から層を順に通ってくるだけなので、**全層の τ の合計**で正確（透過率の積は順番によらない）。

```hlsl
// 光源が地平線より上：代表点から光源方向へ
// 光源が地平線より下：影の境目の高さ hs での光は、地表に接する接線に沿って層を通ってくる。
//   既存の Mie が hs で透過率を評価しているのと揃え、地表で水平な視線の片側の長さ × 2 で近似する
float3 sunAbsorbTau = 0;
[unroll]
for (int j = 0; j < MAX_ABSORB_LAYER; j++)
{
    if (j >= _AbsorbLayerCount) break;
    float r1, r2;
    GetAbsorbShell(j, X, H, r1, r2);
    float path = (cosSun >= 0)
        ? ShellPath(rRep, cosSun, r1, r2, 1e9)
        : 2.0 * ShellPath(X, 0.0, r1, r2, 1e9);
    sunAbsorbTau += _AbsorbTau[j].rgb * density * path / (r2 - r1);
}
float3 sunAbsorb = exp(-min(sunAbsorbTau, MAX_EXPONENT));

// 既存の scatter（Rayleigh・Mie を混ぜた値）に掛ける
scatter *= sunAbsorb;
```

- 光源が地平線より下のときの「×2」は近似。影の境目より上の点では、光は接点の手前と奥の両方で層を通るため。厳密さが必要なら、hs の点から光源方向に ShellPath を取る方式に差し替えてよい（ただしそのときは地面との交差で tMax を切ること）。
- 層のループは光源のループの外に出せないので（cosSun が光源ごとに違う）、光源の数 × 層の数だけ回る。

### 3.5 数値精度
- 半径は H 単位（X = 6371/8 ≈ 800 程度）なので、float でも ShellPath の精度は足りる。`(r0 − R)(r0 + R)` の形は必ず守ること（`r0*r0 - R*R` にしない）。
- 薄い層（厚さ 1 km 未満）では、`r2 − r1` が小さくなるので、`GetAbsorbShell` の最小厚さ 1e-3 km を下回らないようにする。

---

## 4. C# 側（StarSystemManager など）の変更

```csharp
const int MAX_ABSORB_LAYER = 4;  // シェーダーと揃える

[System.Serializable]
public struct AbsorbLayer
{
    public float bottomKm;   // 下端の高さ(km)
    public float topKm;      // 上端の高さ(km)
    public Vector3 tau;      // 鉛直方向の光学的厚み(RGB)
}

public AbsorbLayer[] absorbLayers;

void ApplyAbsorbLayers(Material mat)
{
    var shell = new Vector4[MAX_ABSORB_LAYER];
    var tau   = new Vector4[MAX_ABSORB_LAYER];
    int n = Mathf.Min(absorbLayers?.Length ?? 0, MAX_ABSORB_LAYER);
    for (int i = 0; i < n; i++)
    {
        shell[i] = new Vector4(absorbLayers[i].bottomKm, absorbLayers[i].topKm, 0, 0);
        tau[i]   = new Vector4(absorbLayers[i].tau.x, absorbLayers[i].tau.y, absorbLayers[i].tau.z, 0);
    }
    // 配列の長さは最初に設定した長さで固定されるので、常に MAX_ABSORB_LAYER 個で渡す
    mat.SetVectorArray("_AbsorbShell", shell);
    mat.SetVectorArray("_AbsorbTau", tau);
    mat.SetFloat("_AbsorbLayerCount", n);
}
```

- 値を変えたときだけ呼べばよい（毎フレーム不要）。
- VRChat（Udon）で動かす場合は、UdonSharp で同等の処理を書けるか確認すること。使えない API があれば、層ごとに個別の Vector プロパティ（`_AbsorbShell0`〜`3` など）へ切り替える。既存の `_LightVector0`〜`3` と同じ方式。

---

## 5. AtmosphereLUTBaker の変更

**要確認**：Baker の現在の実装を読み、以下を満たすよう修正する。

- 焼き込む LUT には**吸収層の色を含めない**。中身は Rayleigh＋Mie（単一 H、`_ZenithOpticalDepth`・`_ScaleHeight`・`_PlanetRadius`・`_MieRatio`・`_MieG` と揃えた値）だけの、海抜0での視線経路の色。
- 位相関数と太陽側の透過率を取り除く処理は、現行どおり維持する。
- 現行のグラデーションから焼くモードは、**後方互換のために残す**。その場合、グラデーションは吸収層による色付けを含まないもの（薄青〜白っぽい地平線）を使う前提とする。
- 可能なら、物理パラメータ（Rayleigh・Mie）から直接焼くモードを追加する。追加が大きくなるようなら、今回は見送ってよい。

---

## 6. 初期値の例（ピンクの地平線＋薄青の天頂の惑星）

検証用の出発点。値は未調整。

| 層 | 下端 | 上端 | τ_RGB | 役割 |
|---|---|---|---|---|
| 0 | 0 km | 6 km | (0.002, 0.012, 0.003) | 緑を吸う低い層。昼の地平線をピンクに、薄明をより赤いピンクにする |

調整の目安：
- 昼の地平線のピンクが薄い → G を上げる
- 天頂まで紫っぽい → 層を低く・薄くする（τ はそのまま）
- 薄明の赤みが足りない → `_ZenithOpticalDepth` の B を上げる、または赤以外を吸う層を足す

---

## 7. 確認項目

1. **後方互換**：`_AbsorbLayerCount = 0` で、現行と同じ出力になる。
2. **地上・昼**（太陽高度 45°）：天頂が薄青、地平線がピンク、中間にラベンダーの帯が出る。
3. **地上・薄明**（太陽高度 −4°）：地平線が昼より赤寄りのピンクになる。
4. **高度**：層の上端より上に出ると、水平方向の空からピンクが抜け、下を向いた方向にだけ残る。
5. **宇宙から**：昼側のリムに、内側ほどピンク・外側ほど淡青の帯が出る。夜側は従来どおり影に入って暗い。
6. **複数層**：緑を吸う低い層と赤を吸う高い層を同時に置き、高い層が主に太陽光の色（薄明・夕日）に効き、昼の空の色にはあまり効かないこと。
7. **負荷**：4層・4光源で、VR（両目）でのフレームレートの低下が許容範囲。
8. **VR**：左右の目で結果が一致する（`UNITY_VERTEX_OUTPUT_STEREO` まわりを崩していない）。

---

## 8. 今回やらないこと

- 吸収層の境界を滑らかにする処理（殻を少しずつずらして数枚重ねる方式）。リムの端が硬く見えたら次の段階で検討。
- 散乱もする層（吸収のみとする）。
- 場所によって層を変える（水平方向の変化）。
- 2D LUT 化、多重散乱 LUT、視線のレイマーチへの移行。
