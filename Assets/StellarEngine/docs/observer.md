# 観測者の見え方

## 空の露出（CalcSkyExposure）

地上は各ライトに G = LogScaling(F) / F（F は地表の全光量）を掛けているのと同じなので、空も選んだライトの放射束の合計に 1 つのゲインを掛ける。光源どうしの比 `_LightIntensity` は変えない。明るい光源だけを弱めると、薄明が消える・月が太陽並みになるなどで破綻する。

順応量 F_adapt = `skyAdaptFlux`（`fluxAllSurface` ＋ 空の明るさの見積もり `skyDiffuseFlux`。地上のライト・環境光と共通）。空自身の明るさを含めるので、日没直後に地表の全光量が落ちても、太陽に照らされた空のゲインは上がりすぎない。

ゲインは空自身の明るさで正規化されるので、暗所視境界 `thresholdLx` を下回ったら地上（`GetBelow`）と同じく照度に比例して暗くする。これがないと、どんなに暗い薄明でも順応後の明るさまで持ち上がる。

`skyAdaptStrength` で、順応なし（候補すべての合計の `LogScaling`）と順応ありを対数で混ぜる（露出は比で効くため）。

## 順応（UpdateObserverAdapt）

1. 測光：目標 = 全体の順応量 ＋ `CalcMeteringFlux`（頭の正面からの角度で重みを付けた光源の直接光。中央重点は exp(−(角度 / meteringAngle)²)、スポットは meteringAngle の円錐で縁の 20% でなめらかに 0）
2. 順応の速さ：実時間で目標に対数で近づける。明るくなるときは明順応、暗くなるときは暗順応の時定数。初回・プロファイルを変えたとき・エディタのプレビューは即座
3. 残像：目標が明順応限界を超えている間は飽和の時間を貯め（afterimageBuildTime まで）、超えていなければ afterimageRecoveryTime で減らす。感度は 1 − afterimageDepth × 貯めた割合 まで落ちる。`obs_gain` = 感度 × これ
4. プルキンエ現象：順応量が暗所視境界を下回った桁数で強さを決める
5. 露出の補正 `obs_exposureCor`：今の地上の光量に即座に順応したとき（LogScaling）に対する、実際の順応量でのゲイン（`ObsToneScaling`）の比。順応した値を直接使わない天体メッシュ・光点・塵円盤・雲に掛ける

`isUseLegacyRelativeLighting` が ON なら、測光なし・即座に順応・残像なし・白への飽和なし（`ObsToneScaling` も LogScaling）で、順応量はその場の全光量と同じになり、露出の補正は 1。

プロファイルを変えたら、新しい目は即座にその場の明るさに慣れているとみなして順応と残像をやり直す。
