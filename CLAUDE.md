# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## プロジェクト概要

- VRChat のシステム検証用ワールド「Stellar Engine」（Unity 2022.3.22f1 プロジェクト）。観測者のいる惑星から見た恒星・惑星・空・大気・光を物理量ベースで再現する
- スクリプトは UdonSharp（U#）で記述する。VRChat SDK3 Worlds は VCC（VRChat Creator Companion）で管理
- 開発環境：Windows / Visual Studio 2022 / Git（TortoiseGit）、GitHub にプライベートリポジトリあり
- 回答・コメントは日本語で書くこと

## ビルド・テスト

- CLI のビルド・テスト・Lint はない。コンパイルは Unity エディタ上で行われ、U# のコンパイルエラーも Unity のコンソールに出る
- 動作確認は Unity の Play モード（ClientSim 導入済み）で行う。ワールドのビルド／アップロードは VRChat SDK Control Panel から
- `*.csproj` / `*.sln` は Unity が自動生成するもので Git 管理外。編集しない

## ディレクトリ

- 本体は `Assets/StellarEngine/`。スクリプトは `Assets/StellarEngine/scripts/`（ほか `misc/`）、シェーダーは `Shaders/`・`sky/`・`Flare/`
- `Assets/UdonSharp/UtilityScripts/` は U# 付属のサンプル。`Packages/` 以下（VRChat SDK など）は編集しない

## アーキテクチャ

### エディタ側 → ランタイム側のデータ変換

Udon では ScriptableObject・`List<T>`・独自クラスが使えないため、データは「エディタで編集 → インポーターで配列に展開 → Udon が配列を読む」という流れになっている。

1. **データ定義（ScriptableObject、エディタ専用）**
   - `StarSystemAsset`：星系の恒星／惑星データ（`List<StarData>` / `List<PlanetData>`）。`scripts/SystemAsset/*.asset` が実データ（TRAPPIST-1 など）
   - `ObserverProfile`：観測者（種族）の見え方。色温度 → 色・可視光比率の対応表（分光感度）に加え、白の基準（色温度）・感度・暗所視境界 lx（旧 Manager の `thresholdLx`）・明順応限界 lx・ダイナミックレンジ（旧 `dynamicRange`）・瞳孔の形（`PupilShape`。`GetSpikeShape` で回折スパイクの本数と角度に変換。光条の太さ・分解能・PSF テクスチャも持つ）・順応の速さ（明順応／暗順応の時定数、実時間）・測光の方式（`MeteringMode`：全体／中央重点／スポット）・プルキンエ現象・残像を持つ。明るさの物差し（StE lx）は人間基準で共通。`Human.asset` / `Lintwian.asset` / `AllWaveLength.asset` が観測者（種族）ごとのプリセット
   - `AtmosphereAsset`：StEAtmosphere の大気（スケールハイト・天体の半径・天頂の光学的厚さ・Mie の割合と g・密度（`atmOpacity` の初期値）・吸収層のリスト・LUT）。LUT はインスペクタの右上のメニュー「LUT を焼き込む」（`BakeLUT`。式は `AtmosphereLUTBaker` の物理モードと同じ）でこの Asset の値から焼き、サブアセットとして保存する。焼いたときの値を持ち、`IsLUTUpToDate` で今の値と揃っているかを返す（Mie は LUT に入らないので比べない）
   - `DiskAsset`：塵円盤（惑星の環・星周円盤・降着円盤）1 つ分。LUT1（U：左が外側・右が内側。V：下が中心面・上端が V 軸 1 の高さで、円盤は中心面に対して面対称。A：光学的厚さの密度（A > 0 が円盤のある所）。RGB：アルベド）・LUT2（U は同じ。R：温度（最低〜最高温度）・G / B：材質 A / B の係数（割合として正規化））・内側／外側半径（km）・V 軸 1 の厚さ（km、上下を合わせた全体）・光学的厚さの倍率（A = 1 で V の全体を埋めた柱の鉛直の τ）・Tint・温度範囲・材質 A / B。インスペクタの右上のメニュー「LUT を焼き込む」（`BakeLUT`）で、幅 × (2 + 64) 行の LUT（1 行目：柱の密度で重み付けしたアルベド・柱の τ（倍率の前）、2 行目：温度・材質 A / B の割合・上端の高さ、3 行目以降：鉛直方向の累積（A を中心面から V まで積分した値。V = 0〜1 を 64 行で等間隔））をサブアセットに焼く。LUT1 は実行時にも鉛直方向の分布として使う。`IsLUTUpToDate` は LUT1・LUT2 の参照と内容のハッシュ・幅・焼き込みの形式の版（`BAKE_VERSION`。形式を変えたら上げる）で比べる。`StarSystemAsset.diskDatas`（`DiskData`：名前・中心天体（恒星・惑星）・`DiskAsset`・傾斜角・昇交点）で天体に紐付ける
   - `DiskMaterialAsset`：塵円盤の材質（アルベド・HG の g・衝効果の強さと幅・放射率・昇華温度とフェード幅・固有の発光色（輝線。熱放射の輝度に対する倍率））
   - `AbsorbLayerAsset`：吸収層 1 つ分（下端・上端 km、鉛直の光学的厚さ RGB（消散の量）、下側・上側の縁の幅 km、単一散乱アルベド `albedo` RGB・非対称係数 `phaseG`（大気の `isUseLayerScatter` が ON のときだけ使う。既定 0 で吸収だけ））。複数の大気で使い回せる。`AtmosphereAsset` は `isUseLayerScatter`（消散層の散乱を使うか）・`layerScatterBrightness`（層の散乱光の明るさ。LUT の明るさに対する倍率）も持つ
2. **インポーター（MonoBehaviour、`#if UNITY_EDITOR`）**
   - `StarSystemImporter`：`OnValidate` → `EditorApplication.delayCall` で実行。インスペクタの `isUpdate` を ON にすると、天体の GameObject を `Instantiate` し、単位換算（AU・太陽／地球比など → km・kg）とスケーリングを行い、結果を `StarSystemManager` の public 配列に直接書き込む
   - 天体ごとの大気：`PlanetData.atmosphere`（`AtmosphereAsset`。未設定なら Importer の `atmosphereOverride`）。`ApplyAtmosphere` が惑星ごとの大気を重複なしの `*_atm` 配列（吸収層は `*_atmLayer` に平坦化し `layerIndex_atm` / `layerCount_atm` で区切る）と `atmIndex_planet`（-1 は大気なし）に展開する。実行中は観測者の天体が変わると Manager の `ApplyObsAtmosphere` が下の「今の大気」の値へ写し、`atmOpacity` を大気の初期値に戻し、空のキーワード `_LAYER_SCATTER` を切り替える（大気の番号 `atm_currentIndex` が変わったときだけ。フリーモード・大気のない天体では今の大気のまま。同期の受信時は `ApplySync` が先に大気を写してからオーナーの `atmOpacity` を使う）
   - 重力：Importer がスケーリング前の質量・半径から表面重力 `surfaceGravity_planet`（m/s²）を求め、Manager の `UpdateGravity`（天体の更新ごと）が観測者の天体の表面重力を高度（プレイヤーの足元の y と空のマテリアルの `_SeaLevelY`・`_AltitudeScale`）に応じて逆二乗で減らし、`SetGravityStrength`（9.80665 m/s² を 1）で設定する。フリーモードは `gravityFree`
   - 今の大気：`ApplyAtmosphere`（`isUpdate` の最後、または `isUpdateAtmosphere` で大気だけ）が、観測者の天体の大気（なければ `atmosphereOverride`）を Manager の `isAtmImported`・`atmScaleHeight`・`atmPlanetRadius`・`atmZenithOpticalDepth`・`atmMieRatio`・`atmMieG`・`atmLUT`・`atmOpacity`・`atmLutBrightness`・`atmLayerScatterBrightness`・`isUseLayerScatter` と吸収層の配列（`absorbAlbedo_layer`・`absorbG_layer` を含む。空の要素を除いて最大 4 層）に書き込み、空のマテリアル（`skyMaterial`、未設定なら `RenderSettings.skybox`）のキーワード `_LAYER_SCATTER` も設定する。どれもなければ Manager の今の値のまま。LUT がない・古いときは警告する
   - 塵円盤：`ApplyDisks`（`isUpdate` の天体を作った後）が、`diskDatas` ごとに中心天体の body の子として単位立方体（`Cube.fbx`）のオブジェクトを作り（マテリアルは `diskMaterial`。未設定なら作らない）、ローカルの大きさを (2 外側半径, 2 メッシュの半分の厚さ, 2 外側半径)（中心天体の半径 R を 1 とした倍率。円盤の半分の厚さは外側半径の 1e-4 倍が下限。メッシュは横から見て細すぎて画素に掛からないよう、外側半径 × Importer の `diskMeshMinHalfThick`（既定 0.05。マテリアルの `_MinPixel` で厚く描ける上限にもなる）以上の厚さにする）にして、Manager の `*_disk` 配列（`shape_disk`：内側／外側半径・半分の厚さ（R 倍）・τ の倍率、`tilt_disk`、`lutProfile_disk`（LUT1）・`lutBaked_disk`、材質 `matA0〜2_disk` / `matB0〜2_disk`）に書き込む。材質が未設定なら白・等方散乱・発光なし・昇華しない材質として扱う
   - `StellarEngine_Bodys.Star` / `Planet` はこのインポーター内だけで使う中間データ。Udon 側では使わない
   - `SESystemTestImporter` は `SESystemTest`（ライト検証用の旧テスト）に同様の処理をするもの
3. **ランタイム（UdonSharpBehaviour）**
   - `StarSystemManager`（約 1900 行）が中核。軌道計算・観測者の向き・天体の天球への投影・ライト・大気・雲・星空・シミュレーション時刻（J2000 起点の `sDate`）をすべて持つ
   - `StarSystemUIManager`（情報スクリーン。天体情報の表示板 `bodyDisplayObj` は、子の `Display1`（項目名）・`Display2`（値）の TMP に `displaySearchBodyName` の天体を出す。恒星→惑星の順に探し、質量・半径・距離はスケーリング前の値に戻す（`distance_star` は AU、`distance_planet` はスケール済み km）。観測等級（光点と同じ大気減光などを考慮した等級）と惑星の位相角は Manager の `GetObsMagnitudeStar` / `GetObsMagnitudePlanet` / `GetPhaseAnglePlanet` で求める。`TMP_InputField` の OnValueChanged から `OnObsBodyNameChanged`（Manager の `SetObsBodyName`。存在しない名前は無視、空ならフリーモード）・`OnDisplaySearchBodyNameChanged` を呼ぶ。時刻の TMP `currentTimeDisplay` と時間倍率の入力欄 `timeFactorInputField`（`OnTimeFactorChanged`。読めない入力は無視し、倍率が変わったときだけ入力欄を書き換える）も持つ）、`TimeFactorButton`（ボタンの OnClick から `OnClick` を呼び、Manager の `MultiplyTimeFactor` / `SetTimeFactor` に自分の `value` を渡す）、`SEPresetChanger`（`currentPresetIndex` を切り替えて ObserverProfile を変更）、`ObjectPosSetter` が周辺機能

### StarSystemManager の構造

- **SoA（配列の並列）で天体を表現**：「name の配列番号を実体として扱う」。`name_star[i]`, `mass_star[i]`, `position_star[i]` … のように同じインデックス `i` が同じ天体を指す。天体の追加・削除はすべての対応配列を同時に作り直す（インポーターの初期化ブロックと揃える）
- **天球への投影**：天体は実距離ではなく、プレイヤー頭部に追従する天球（`cSphere`）上の `distUnity` の距離に置き、視直径が合うようにスケールする。視直径が `meshCullDiameter`（分角、既定 1）以下の天体は `SetMeshVisible` で MeshRenderer を無効にする（大気パスも同じマテリアルなので一緒に消える。子の Light には影響しない）
- **ライトモジュール**（`L_` 接頭辞）：恒星ライト → 光源にする惑星ライト（`isUseLight`）の順で `L_lightObj` に並ぶ。`planetLightStartIdx` が境目、`planetLightRelationIdx` が「ライト番号 → 惑星番号（-1 は恒星）」の対応表。地上の全光量に対する寄与度（`L_fluxRatio_surface`）が `lightCullRatio`（既定 0.5%）未満のライト（恒星・惑星）は、`UpdateLight` で Light コンポーネントを無効にする（描画負荷対策。点いているライトは `LIGHT_CULL_HYSTERESIS`（0.5）倍を下回るまで消さない）。天体メッシュ・惑星シェーダー・空の光源計算は Light の有効／無効に依存しないので、そちらには影響しない。光源の向き `L_lightVector` は Light の位置から求め、Light の向き（`LookAt`）と色は点いているライトだけに設定する。光点の段（`bodyTier`）の惑星は、メッシュのブロック（`_Color`・`_brightness2`）も設定しない（`IsPlanetMeshSkipped`）
- **惑星ごとの光源リスト**（`lightSourceType_planet[i][j]` / `lightSourceIndex_planet[i][j]`）：`i` は惑星番号、`j` はその惑星の何番目の光源か。外側・内側とも長さは不定で、初期化と代入は Importer で行う。type は 0 なら恒星、1 なら惑星（`PlanetParentTypes` の値と一致）、index はそれに応じた `name_star` / `name_planet` の番号。ランタイムでは `InitLightSource` が同じ形の `view_lightDir_planet` / `lightSourceColor_planet` / `lightSourceRatio_planet`（線形の比。第一光源（最も明るい光源）は 1、それ以外（惑星照など）は「第一光源 × 観測者から見た位相 φ（`ObserverPhase`）」に対する比で、細く欠けているときほど夜面が相対的に明るい。シェーダーには `LogScaling` で圧縮し、1 を上限にして渡す）を確保し、`UpdatePlanetLightning` が惑星シェーダー（`CelestialRenderer_New.shader`）の `_lightCount` と `_lightVector0〜3` / `_lightColor0〜3` / `_lightIntensity0〜3` に渡す。スロット数は `MAX_LIGHT_SOURCE`（4）とシェーダーの `#define MAX_LIGHT_SOURCE` を揃える。単一光源のシェーダー向けに、最も明るい光源を従来の `_lightVector` にも渡している
- **空の複数光源**：`SetSkyLightSources`（`UpdateAtmosphere` から呼ぶ）が、観測者の地表での放射束 `L_flux_surface` の大きい順に最大 `MAX_LIGHT_SOURCE` 個のライトを選ぶ。空のシェーダー（`StESkybox.shader`）の `_LightCount` / `_LightVector0〜3` / `_LightColor0〜3` / `_LightWeight0〜3` に渡し、Weight は選んだライトの中での構成比（合計 1）。どのライトも届かないときは、直前の最も明るいライト（`currentLightVec`）1 つを使う
- **新しい大気（`sky/StEAtmosphere.shader`）**：地上から見た空のスカイボックス。Manager の `isUseStEAtmosphere` が ON なら、`UpdateAtmosphere` は環境光の設定のあと `UpdateStEAtmosphere` を呼んで戻る（StESkybox 用の処理はしない）。`UpdateStEAtmosphere` は空への寄与の見積もり `skyLightEff`（`L_flux` × `EstimateSkyLuminance`。大気上端の放射束で比べると夜は地平線の下の太陽が常に最大になるため）の大きい順に最大 `MAX_LIGHT_SOURCE` 個のライトを選び（地平線の下も含む。見積もりがすべて 0 なら `L_flux` の順）、最も大きいものの `skyLightCullRatio`（既定 1e-4）倍未満のライトは渡さない（ほぼ見えない弱いライトがシェーダーで情報落ちを起こしてちらつくため。順応なしの明るさは候補すべての合計で決め、選んだ分の割合を掛けるので、残ったライトの明るさは変わらない）。`_LightVector0〜3`・`_SkyLightColor0〜3`（赤化前の色 `L_lightColor_top`。`_LightColor0` は Unity 組み込みの「メインのディレクショナルライトの色」と同じ名前で、描画時に Light コンポーネントの色（減衰後の色 × 強さ）に上書きされるので、シェーダーのプロパティ名に使わない）・`_LightIntensity0〜3`（構成比）・`_Brightness`（`skyLightBase` × `CalcSkyExposure`。地上と同じ相対ライティングで、光源どうしの比は変えず、選んだライトの放射束の合計に 1 つのゲイン LogScaling(F_adapt) / F_adapt を掛ける。順応量 F_adapt = `skyAdaptFlux` = `fluxAllSurface` ＋ `skyDiffuseFlux`（`skyAdaptWeight` × Σ `skyLightEff`。`skyLightEff` = `L_flux` × `EstimateSkyLuminance`（代表点を観測者とした天頂と光源側の地平線の空の明るさの見積もりの大きい方。シェーダーの位相関数・Rayleigh の積分・影の境目と式を揃える））で、`UpdateLight` が `CalcSkyLightEff` で求める。地上も同じ順応量を使う（`isUseSkyAdaptGround`。ON なら `intensityAll` = `intensityBase` × LogScaling(F_adapt)、Light の強さは `L_flux_surface` / F_adapt に比例、環境光も F_adapt とその照度で決める。`L_fluxRatio_surface`（ライトの間引き・天体メッシュ用）と星空は従来どおり地表の全光量。StEAtmosphere を使わないときは `skyDiffuseFlux` = 0 で従来と同じ）。`thresholdLx` を下回ると照度に比例して暗くする（地上の `GetBelow` と同じ）。空自身の明るさを含めるので日没直後にゲインが上がりすぎない。`skyAdaptStrength` で順応なしの `LogScaling(合計)` と対数で混ぜる。明るい光源だけを弱めると破綻するのでしない）・`_Density`（`atmOpacity`）を渡す。`isAtmImported` が ON なら、`ApplyAtmParams` が Manager の大気の値（`atm*`。Importer が `AtmosphereAsset` から書き込む）を `_ScaleHeight`・`_PlanetRadius`・`_ZenithOpticalDepth`・`_MieRatio`・`_MieG`・`_AtmLUT` に渡し、`UpdateAtmParams`・`CalcSkyLightEff` もマテリアルではなくその値を使う（OFF なら従来どおりマテリアルの値を読む。天体ごとの大気は `ApplyObsAtmosphere` が `atm*` に写してからここで渡す）。LUT `_AtmLUT` は海抜 0 での空の色の鉛直方向の分布（幅 N × 高さ 1、u = 視線の天頂角 / 90°）。空の色 = Σ光源 色 × 強さ × LUT(高度で補正した天頂角) × 密度の補正 × 位相関数 × 太陽側の透過率。① 高度で補正した天頂角：観測者の高さでの視線の空気の量（その高さの鉛直方向を 1 とした比 m）と同じ比になる海抜 0 の天頂角を、Chapman 関数の近似（Schüler 2012）c/(c·μ+1) を逆に解いて μ' = 1/m − 1/c で求める。② 密度の補正：(1 − e^(−実際の視線の光学的厚さ)) / (1 − e^(−海抜 0 で同じ角度の光学的厚さ))（`_ZenithOpticalDepth` × `_Density`）。③④ 位相関数 × 太陽側の透過率：Rayleigh と Mie（Henyey-Greenstein、`_MieG`）を `_MieRatio` で混ぜる（位相関数は等方散乱を 1 とした値）。透過率は成分ごとに分け、Rayleigh は散乱が視線上の各高さで起きるので視線上で積分したもの（`RayleighTransmittance`。太陽側の光学的厚さはその点の密度に比例するとみなし、視線を代表点で前半（代表点に近づく。密度の比 (x + c)/(xp + c)、c は観測者から逆向きの量）と後半（離れる。(a − x)/(a − xp)）に分け、区間ごとの閉じた式 `SegmentScatter` で積分して (1 − e^(−a)) で割る。上向きは後半だけ、地面に当たる視線は前半だけ、地平線より下で地面に当たらない視線は近地点で分ける。下向きの視線では観測者の近くは空気が薄く赤化が弱い。光が届くのは密度の比が us 以下の部分で、光源方向の光学的厚さは影の境目の高さで求める）、Mie はエアロゾルが地表付近に多いので観測者の高さでの透過率（光源が地平線の下なら影の境目の高さでの透過率 × us）。全方位が一様に赤くならず、太陽の方向（Mie の前方散乱）だけが強く赤くなる。⑤ 自己遮蔽：光源の天頂角・影・透過率は視線上で最も密度の高い点（代表点。上向きの視線は観測者、下向きは惑星に最も近づく点、地面に当たるなら地面の点）で判定し、高高度・宇宙から見た惑星の夜側を暗くする。地面に当たる視線の空気の量は地面までの分（海抜 0 では地平線より下が黒くなる）。⑥ 吸収層：LUT は Rayleigh＋Mie（単一 H）だけの色で、惑星固有の色付けは吸収層で行う（最大 `MAX_ABSORB_LAYER`（4）層。Manager の定数とシェーダーの `#define` を揃える）。各層は高さが一定の範囲の球殻で、Manager の並列配列 `absorbBottom_layer` / `absorbTop_layer`（km、海抜 0 基準）/ `absorbTau_layer`（鉛直方向の光学的厚さ RGB）/ `absorbSoftBottom_layer` / `absorbSoftTop_layer`（下側・上側の縁の幅 km。省略可で足りない番号は 0、層の厚さの半分までにクランプ）を `ApplyAbsorbLayers`（`UpdateStEAtmosphere` の最後）が `_AbsorbLayerCount`・`_AbsorbShell0〜3`（x 下端・y 上端・z 下側の縁・w 上側の縁）・`_AbsorbTau0〜3` に渡す（U# で確実に使えるよう配列プロパティではなく個別のプロパティ）。縁を柔らかくするため、1 層を境界が縁の幅 × (k + 0.5)/K ずつ内側にずれた `ABSORB_SUBSHELL`（4）枚の入れ子の殻に分け、各殻の密度を揃える（`LayerTau`：τ × Σ殻を通る長さ / Σ殻の厚さ。密度は台形になり、鉛直の合計は τ）。殻を通る長さは `ShellPathRange`（区間 [tMin, tMax] で球の内側を通る長さの差。r0² − R² は (r0 − R)(r0 + R) で計算）で、経路の光学的厚さには `_Density` を掛ける。視線側（`LayerViewTransmittance`）は、層の外枠との交差で視線を手前の隙間・層の区間（最大 2 つ）・隙間・奥の隙間に分け、区間ごとの空気の量（`ChapmanColumn` の差。地面に当たる視線は逆向きの量を使う）で重み付けして透過率（手前は 1、層の中は (1 − e^(−τ))/τ、奥はそれまでに通った層の e^(−τ)）を平均し、層ごとに掛け合わせる（地平線で段差が出ない）。太陽側は影の境目の高さ hs（影に入らなければ代表点の高さ。Rayleigh の `sunOpticalLit` と同じ点）から光源方向に通る全層の τ の合計（光源が地平線より下でも影に入らない間は代表点からの実際の経路、影に入れば地表に接する接線の経路で、光源の高度に対して連続。Manager の `CalcStETransmittance` も同じ）。`_AbsorbLayerCount` = 0 なら吸収層なしと同じ出力。⑦ 消散層の散乱（負荷が増えるので選べる。シェーダーのキーワード `_LAYER_SCATTER`（マテリアルの Layer Scatter）と Manager の `isUseLayerScatter` を揃える。Importer で取り込むと両方設定される）：層の τ を消散（吸収 + 散乱）の光学的厚さとし、並列配列 `absorbAlbedo_layer`（単一散乱アルベド ω RGB）・`absorbG_layer`（HG の非対称係数 g）を `_AbsorbScatter0〜3`（rgb ω・a g）に渡す。透過率（視線側・太陽側・Manager の `CalcStETransmittance`）には τ' = (1 − ω g) τ を使い（多重散乱の近似。`GetAbsorbLayer` / Manager の `GetLayerGeom`）、`LayerScatterRadiance` が層自身の散乱光 ω × (1 − e^(−視線が層を通る τ')) × 手前の透過率（大気 + 全層）× Σ光源 HG(g) × 太陽側の透過率（影の境目の高さから大気の Chapman + 全層）× 影 × `_ScatterBrightness`（`atmLutBrightness` × `atmLayerScatterBrightness`）を足す（代表点は視線が層を通る区間の長い方の中点）。大気より光学的に厚い明るい層（もや・雲）を表せる。ω = 0 なら吸収だけの層と同じ。順応の見積もりにも `EstimateLayerScatter`（天頂方向だけ）を足す。OFF なら ω・g を使わず従来どおり。地上の光（Light の色・地表のフラックス・光点の色）も同じ大気で減衰させる：`isUseStEAtmosphere` が ON なら、`UpdatePlanet` / `UpdateStar` の先頭で `UpdateAtmParams` が空のマテリアルの `_PlanetRadius`・`_ScaleHeight`・`_ZenithOpticalDepth`・`_SeaLevelY`・`_AltitudeScale` と天球（頭）の y を読み、`CalcStETransmittance` がシェーダーの太陽側の計算を観測者の位置で行った透過率 RGB（Chapman × `atmOpacity` ＋ 吸収層。式はシェーダーと揃える）を `L_transmittance` に入れる。色は `GetAtmReddening`（透過率を正規化）、フラックスは `CalcSurfaceFlux`（透過率の輝度の重みの平均）。OFF なら従来の `CalcAirMass`（r = 700）・`GetReyleighColor`・光学的厚さ 0.15。観測者の高さはカメラの y（`_SeaLevelY`・`_AltitudeScale`）から求め、地平線より下の視線は地平線の値。LUT はエディタの `scripts/Editor/AtmosphereLUTBaker.cs`（メニュー StellarEngine/Atmosphere LUT Baker）が焼き込み、吸収層の色は含めない。物理パラメータから焼くモード（既定）は 明るさ × (1 − e^(−τ × 視線の空気の量))。グラデーションから焼くモード（後方互換。吸収層の色付けを含まないグラデーションを使う）は、day.png 形式の空のグラデーションの上半分（中央が地平線、上端が天頂、太陽側の鉛直面とみなす）から焼き込み、グラデーションを写したときの太陽高度での位相関数と、海抜 0 での太陽側の透過率で割って取り除く（どちらも OFF にできる）。天頂の光学的厚さ・スケールハイト・惑星半径・Mie の値はマテリアルの値で、焼き込みと揃える（焼き込みでマテリアルを指定すると設定される）
- **大気の計算の共通化・宇宙から見た惑星の大気**：大気の計算は `sky/StEAtmosphereCommon.cginc` にまとめ、`StEAtmosphere.shader`（地上の空）と `CelestialRenderer_New.shader`（惑星）が使う。座標は惑星の中心を原点とした H 単位で、観測者は up × (X + h0)（地上の空は up = (0,1,0)）。使う側は include の前に光源の関数 `StE_GetAtmLight` を定義する。主な関数は `StE_AtmRadiance`（散乱光）・`StE_GroundViewTransmittance` / `StE_GroundSunTransmittance`（地表を見る視線・地表に届く光の透過率）。数値の安全対策：`ChapmanColumn` の地平線の下の経路は最も低い点の半径 x0 を X 以上に止め（丸め誤差で exp(X − x0) が跳ね上がり、影の側の割り算と重なって無限大・NaN になるのを防ぐ）、`ShellPathRange` は 0 以上にする（Manager の C# 版も 0 以上にするが、C# の `ChapmanColumn` は x0 を止めない。`CalcStETransmittance` が観測者から地平線の下の太陽への惑星を通り抜ける経路の大きな値で光を遮るため）。光源ごとの寄与・空の色・透過率には `StE_Finite`（指数部のビットで無限大・NaN を 0 にする）を掛け、1 つの光源の夜側の計算が壊れても画素全体が NaN で黒く潰れないようにする。消散層の散乱は空ではキーワード `_LAYER_SCATTER`、惑星では `STE_ATM_DYNAMIC_SCATTER` を define して値 `_LayerScatterOn` で切り替える（キーワードは MaterialPropertyBlock で変えられないため）。惑星の大気パスは裏側の面（`Cull Front`）だけを描き、深度は本体より `_orderedDepthAtmOffset` 手前、ステンシルのビット 128 を立てる。裏側の面は中心より遠く Far で切られるので、頂点はカメラからの向きを変えずに惑星の中心までの距離に置き直す（`StEDisk` と同じ）。カメラの位置はメッシュの半径が大気の惑星半径 X に対応するよう換算し、遠いときは桁落ちを避けるため視線上で大気の上端の手前まで観測者をずらす。輝度は空の単位 F/(4π) を地表の単位 F/π に揃えるため 1/4 倍し、`planetAtmBrightness` を掛ける。地表のパスは視線側・光源側の透過率を掛ける。惑星ごとの大気は `atmIndexBody_planet`（`PlanetData.atmosphere` を設定した天体だけ。`atmosphereOverride` は使わない）で、Manager の `InitPlanetAtmosphere`（`InitLighting` から）が `_AtmEnable`・`_AtmTop`（1 + 上端 / X。上端は H × `PLANET_ATM_TOP_H` か吸収層の上端の高い方）と大気・吸収層の値を MaterialPropertyBlock で渡す（LUT がなければ描かない）
- **公転**：`PlanetPositionUpdate` が、平均近点角 = J2000 からの経過秒数（`sDate`）÷ 公転周期 × 360 + 近点引数（度）を `meanAnomaly_planet` に入れ、ケプラー方程式を解いて楕円軌道上に置く（近点は主星から +x 方向、軌道面は xy）。公転周期 `orbitalPeriod_planet`（秒）は Asset の `orbitalPeriod`（`PeriodType` で日／年）から Importer が換算し、0 のときは Importer の `CalcOrbitalPeriod` がケプラーの第 3 法則で軌道長半径と主星＋自身の質量から求める（スケーリングで a は scale 倍、質量は scale³ 倍なので周期は変わらない）
- **共通重心（連星）**：Asset の `baryCenterDatas`（`BaryCenterData`：名前・天体 A・B・親天体）で定義する。天体 A・B は恒星・惑星・別の共通重心のどれでもよく、親天体は空なら星系の原点、恒星・惑星・別の共通重心も指定できる（別の共通重心の天体 A・B に入っていれば、そちらが親になる）。Importer の `ReadBaryCenters` が、天体 A・B の `parentBody` と軌道要素を無視して重心を親（`PlanetParentTypes.BaryCenter`、enum の末尾に追加）にし、重心からの軌道長半径を質量比で分ける（天体 A は相対軌道長半径 × mB/(mA+mB) を負にして重心をはさんだ反対側、天体 B は × mA/(mA+mB)）。離心率・近点引数は重心の設定、公転周期は天体 A・B の質量の合計と相対軌道長半径からケプラーの第 3 法則で求める。重心自身の親の周りの軌道は `parent*` の項目（公転周期 0 なら親と重心の質量から計算）。ランタイムは `name_bary` などの `_bary` 配列と、恒星の軌道配列（`parentIndex_star` が -1 なら原点に固定）を持つ。`PlanetPositionUpdate` は Importer の `BuildOrbitOrder` が作った計算順（`orbitOrderType` / `orbitOrderIndex`、親が先）で、恒星・惑星・重心の位置を求める（再インポート前で計算順がなければ従来の惑星だけの 2 パス）。光源の恒星（`GetRootStarIndex`）は重心では `rootStar_bary`（中の最も重い恒星。なければ親をたどる）。`lightReferenceBodys` が未設定の惑星は、Importer の `ResolveDefaultLightSources` が親をたどり、恒星ならその恒星、重心なら中の恒星すべて（重い順）と、途中の惑星を光源にする（`lightReferenceBodys` に重心の名前を書くと中の恒星に展開する）。インスペクタでは `BaryCenterDataDrawer`（`scripts/Editor/`）が、相対軌道長半径・天体 A・B の軌道長半径のどれかを変えると、`StarSystemAsset.GetBodyMass` の質量から残りの 2 つを連動させる
- **自転**：Asset の `rotationPeriod`（`PeriodType` で時／日／年）を Importer の `PeriodToSeconds` が秒に換算し、`rotationPeriod_planet` に入れる。`UpdateYawing` が観測者のいる惑星の自転周期と経過秒数から `yawing` を決める（`RotationSet` の直前に呼ぶ）。自転周期 0 の惑星や惑星にいないときは、インスペクタ／デバッグ UI の `yawing` をそのまま使う。負の周期は逆行自転。Asset の `isTidalLock`（潮汐固定）が ON の惑星は、Importer が自転周期を公転周期に置き換え（`isTidalLock_planet`）、`UpdateYawing` は平均近点角 + `TIDAL_LOCK_OFFSET`（90 度）をヨーイングにする（連星の天体 A のように軌道長半径が負なら、さらに 180 度回す）（自転軸 0・緯度 0・経度 0 で主星が天頂。離心率があれば秤動する）
- **遮蔽判定（食）**：`occluderIndex_planet[i][]`（惑星 `i` の光を遮る天体の惑星番号、ジャグ配列）は Importer の `ResolveOccluders` が Asset の `occluderBodys` から作る。未設定なら衛星は主星、惑星は半径が最大の衛星を使い、`isUseOcclusion` が OFF なら空にする。`CalcOcclusion` は視点から見た光源の円盤と遮蔽天体の円盤の重なった面積から、見えている割合を求める（複数の遮蔽天体は掛け合わせる近似）。① 観測者の食：`UpdateStar` が観測者のいる天体のリストで `occlusion_star` を求め、恒星の放射束に掛ける（表面輝度 `L_surfaceBrightness` は変えない）。② 天体の食：`UpdatePlanet` が `occlusion_planet` を求めて `flux_planet` に掛け、`UpdatePlanetLightning` は恒星の光源に同じ判定を、惑星照には光源惑星の `occlusion_planet` を掛ける。視点は天体の中心（`obs_position` も惑星の中心）なので、地表の位置による視差は考えず、影も天体全体を一様に暗くする
- **描画順**：天体はすべて同じ天球距離に置くので、前後関係は RenderQueue と深度で決める。本体のパスは加算合成（`Blend SrcAlpha One`）で後から描いても奥の天体を覆えないため、近い天体から先に描いて深度を書き込み、奥の天体を深度テストで隠す。`UpdateRenderQueue` が観測者に最も近い天体を `BASEQUEUE`（2510）とし、遠い順に 1 ずつ増やす（観測者のいる天体は対象外）。RenderQueue は MaterialPropertyBlock で変えられないため、`InitRenderQueue`（`Start` のみ）で `renderer.material` を複製して `mat_planet` / `mat_star` に持つ。エディタ（`OnValidate`）では呼ばない。深度も描画順に合わせる：深度値は 1 が最近傍、0 が最遠。`SetOrderedDepth` が MaterialPropertyBlock で `_orderedDepth`（`BASEDEPTH + 順位 × BASEDEPTH_INC`）と `_orderedDepthAtmOffset`（大気パス用のずらし幅 `BASEDEPTH_INC × ATM_DEPTH_RATIO`。大気パスは `Cull Off` で、ハローは主に裏側の面で描くため、`VFACE` で表側の面は本体より手前、裏側の面は本体より奥にして惑星表面に隠す）を渡し、シェーダー（`CelestialRenderer_New.shader` の本体・大気パス、`StarRenderer.shader`）はその値をそのまま `SV_Depth` に出す（天体全体が一定の深度になり、球どうしの交差がなくなる）。同じ天体の複数パスに同じ深度を使うと競合するので、パスごとに描画順の枠内で深度をずらす。`_orderedDepth` が 0（エディタ上など未設定）なら従来の `z/w × _customDepthMul`
- **光点・回折スパイク・光芒**：天体本体の子のビルボード（Quad）で描く。Importer の `CreateBillboard` が `pointObj`（光点・光芒）と `spikeObj`（回折スパイク）を天体本体の子として作り、`point_star` / `point_planet` と `spike_star` / `spike_planet` に入れる（未設定なら null で、描かない）。シェーダー（`Flare/BodyPointShader.shader` / `Flare/BodySpikeShader.shader`）はオブジェクトの原点だけを使う。`UpdatePlanet` / `UpdateStar` が `UpdatePoint` を呼び、大気減光後の等級から決める。マテリアルは複製しない。px で指定する大きさ（光点・回折スパイク・PSF）は、実際の解像度ではなく高さ `REF_SCREEN_HEIGHT`（1080）の画面での px とみなし、デスクトップでは画面の高さに対する割合で描く（解像度・視野角によらず画面上の大きさが同じ）。VR（ステレオ描画。`USING_STEREO_MATRICES` で判定）では視界が画面全体になり割合だと約 2 倍に見えるため、基準の垂直視野角 60°（`REF_TAN_HALF_FOV_Y`）の画面での px とみなし、角度で描く（ヘッドセットの視野角によらない）。ビルボードの基底は共通の `Flare/StEBillboard.cginc`（`StE_BillboardBasis`）で作り、VR では Quad の面を天体への向きに向け、上をワールドの上方向に合わせる（頭を傾けても光条や Quad が回らない。天頂・天底付近ではワールドの前方向を使う）。デスクトップは画面の x/y 軸。位相角による中心のずらしも、光源の向きをこの面に投影して求める（`StE_ProjectToBillboard`）
  - 光点・光芒（`BodyPointShader`）：キューは `Transparent-300`。光点と光芒は別のパスで、Quad の大きさも計算も互いに影響させない（使わない側のパスは頂点を 1 点にまとめる）。深度は `UpdateRenderQueue` が本体と同じ `_orderedDepth` を渡し、手前の天体に隠れるようにする
  - 回折スパイク（`BodySpikeShader`）：キューは 3700（`Overlay-300`）・`ZTest Always` で、地表のオブジェクトに描画で隠されない。遮蔽は 2 段で判定する。① 地表：頂点シェーダーが発光中心の `_CameraDepthTexture` を 1 点だけ読み、深度が `spikeOcclusionDepth` 以上なら頂点を 1 点にまとめて隠す（未満または何も描かれていなければ描く。画面外も描く）。② 天体どうし：天体本体は深度テクスチャに入らないので、`UpdateStar` の最後に `UpdateSpikeOcclusion` が、発光中心の向き（`CalcPhotocenterDir`）が手前の天体の円盤に入っていれば Renderer を無効にする
  - 光点：画面ピクセルで一定の大きさ（`_pointSize`）。芯のガウスは計算、BrightPoint（明るい点の装飾。真の回折スパイクと区別するためこの名前）は `_BrightPointTex` を加算する。限界等級 `pointMagnLimit` で 0、`pointMagnBright` で最大（昼間は地上の全光量の等級 + `pointDaylightRange` まで限界等級を下げる）。視直径が `meshCullDiameter` 以下で最大、その `pointFadeRatio` 倍で 0 になり、その間はメッシュと重ねて切り替える
  - 回折スパイク：専用のシェーダーで計算して描く光条。天体ごとに Asset の `isUseSpike`（既定は恒星 ON・惑星 OFF）で使うかを決め、OFF の天体は Importer がスパイクのオブジェクトを作らない（`spike_*` が null になり、PSF も出ない）。Manager の `isUseSpike` は全体の ON/OFF。表面輝度の等級（等級 + 5 log10(視直径 / `SUN_DIAMETER_ARCMIN`)。視直径は分解能 `resolvingPower`（分角、既定 1）でクリップし、それより小さい天体は光が分解能の円盤に広がるとみなす）が `spikeMagnThreshold` より明るいとき、光点の表示とは関係なく描く。明るさ（`spikeFadeMagn` で最大）と長さ（1 等ごとに `spikeLengthPerMagn` px、上限 `spikeLengthMax` px）は表面輝度、太さは `spikeWidthMin` px × (視直径 / `resolvingPower`)^`spikeWidthExponent`（視直径は分解能でクリップ。画面の解像度・視野角によらない）。本数 `spikeCount`・回転角 `spikeAngle`
  - 点広がり関数（PSF）：観測者の光学系の細かな特性を表すテクスチャ `observerPSF`（`_observerPSF`、RGB を使う）。回折スパイクと同じオブジェクト・シェーダーの別パスで描き、遮蔽判定も共通。強さと半径は表面輝度ではなく、点光源とみなしたときの相対輝度（大気減光後の等級）から決め、視直径は使わない（`psfMagnThreshold` で出始め、`psfFadeMagn` で最大、半径は 1 等ごとに `psfSizePerMagn` px、上限 `psfSizeMax` px）。スパイクの Renderer は回折スパイクと PSF のどちらかがあれば表示する。PSF は天体ごとに Asset の `isUsePSF`（既定は恒星 ON・惑星 OFF）で使うかを決める。シェーダーはキーワード `_USE_PSF`（マテリアルの UsePSF トグル）のバリアントだけがテクスチャを使い、Importer の `ApplySpikeMaterial` が `isUsePSF` が OFF の天体にテクスチャを使わないバリアントのマテリアル `spikeMaterialNoPSF` を割り当てる（PSF を使う天体はプレハブのマテリアルのまま）。Manager は `isUsePSF_star` / `isUsePSF_planet` が OFF の天体では PSF の計算もテクスチャの設定もしない
  - 光芒：光点が消える視直径（`meshCullDiameter` × `pointFadeRatio`）から出始め、その `glareFadeRatio` 倍で最大になる（光点とは重ならない）。中心で最大、外縁で 0 になるよう放射状に減衰する形を計算で描く。外縁の角半径は天体の角半径 × (1 + `glareSizeScale` × 輝度係数)、強さも輝度係数に比例。輝度係数は表面輝度の等級（`glareMagnDim` で 0、`glareMagnBright` で 1）に、全体輝度による抑制（天体が地上の全光量と同じ明るさで 1、`glareDaylightRange` 等暗いと 0。光点より強く効く）を掛けたもの。光点と同じシェーダー・オブジェクトの別パスで描く。本体と同じ深度で後から加算するので、惑星メッシュ（夜面を含む）の上に描く。天体と重なる所（光芒の中心から天体の角半径 `_bodyAngularRadius` の内側）は天体の縁と同じ一定の明るさにする（天体の上に明るいスポットが出ないように。中心は位相角でずれているので、重なる範囲は天体の円盤から光度中心の側へずれる）
  - 位相角による中心のずらし：惑星は照らされた部分の重心（光度中心）へ、光点・回折スパイク・光芒の中心をずらす。量は角半径 × 4/(3π) × (1 − cos 位相角)（`PHOTOCENTER_COEF`）、向きは惑星から主星への方向を画面に投影した向き（`_phaseDir`）。恒星はずらさない
- **塵円盤（`Shaders/StEDisk.shader`）**：中心天体の body の子なので位置・大きさは天体に従い、`UpdateDisk`（天体の更新ごと、`UpdateRenderQueue` の後）が向き（中心天体の向き × `tilt_disk`。惑星は `view_rotation_planetUnity`、恒星は `view_surfaceQUnity` × `bodys_baseRotationQ`）・表示（外側の視直径が `meshCullDiameter` 以下、観測者のいる天体の円盤、`isUseDisk` が OFF なら描かない）・光源・大気・露出・深度用の天体の距離を MaterialPropertyBlock で渡す（変わらない値は `InitDisk`）。シェーダーは円盤の座標（R を 1、面は y = 0。箱の縦横比はオブジェクトの行列から読む）でレイを当てる。頂点はカメラからの向きを変えずに中心天体までの距離に置き直す（箱がカメラの Far の外に出て切られるのを防ぐ。フラグメントは向きだけを使い深度も自分で出すので、描く範囲・結果は変わらない）。遠いときは円盤面との交点 1 点の 2D 描画（単一散乱の平板の反射・裏側の透過散乱、熱放射 = 放射率 × 黒体（R/G/B を 610/550/465 nm で代表し、5772 K の太陽に対する比）× (1 − e^(−τ/μ))、輝線 = 発光色 × 熱放射の輝度）、外側の視直径が `diskVolumeDiameter`（度）より大きいとき、または視線が面に近い（|cos| < マテリアルの `_VolumeMu`）ときは視線を区間に分けて積分する体積描画（区間の数は視線が半径方向に跨ぐ焼き込んだ LUT の画素数で、2〜`MAX_DISK_SEG`（24）。透過率が 1e-4 を下回れば打ち切る。視線は中心天体に入る所で止める。厚さがマテリアルの `_MinPixel`（Min Thickness、画素。既定 2）より細いときは、その幅（中心天体までの距離で見積もる。メッシュの厚さまで）に広げて密度を下げる（柱の τ は変えない）。半径方向の値は区間の中央で読み、鉛直方向は焼き込んだ累積の差で区間の両端の間を積分する（区間の数が変わっても読む高さが跳ばない。鉛直にほとんど動かない区間は中央の点で LUT1 の密度を読む）。区間の中では密度を一様・光源側の面までの τ（累積から区間の両端で求める）を直線として散乱光を解析的に積分する。一様な柱では 2D 描画の平板の式と一致する）。光源は、惑星の円盤なら中心天体の光源リスト（`lightSourceType_planet` など。惑星の影を落とす）、恒星の円盤なら中心の恒星（1/r²。中心面に沿って照らされるので、光源の |cos| に厚さ / 半径（フレア）の下限を付ける。内側の円盤による半径方向の自己遮蔽はない）。輝度は「白い拡散面を垂直に照らしたときの輝度」= 照度 × `RAD_SUN_AU`²（惑星の `L_surfaceBrightness` と同じ単位）で線形に求め、照度の基準 S で LogScaling(S) / S 倍に圧縮し、中心天体の露出（`UpdateLight` が記録する `diskExposure_*`：ダイナミックレンジ × 下限の補正）× `planetBrightness` を掛ける。大気は中心天体の高度での赤化 × 減光（`flux_*_obs_surface` / 大気の外の値）。材質は LUT2 の割合で混ぜ、温度が昇華温度に近づくとその材質の割合と密度を減らし、超えると 0。前後関係：フラグメントの実際の距離（km）と天体の距離の配列 `_BodyDist`（`GetRenderDistance`、最大 `MAX_DISK_BODY`（64）。シェーダーの `#define` と揃える）を比べ、自分より遠い天体の数から描画順の枠の間の深度（`BASEDEPTH` + (数 − 0.5) × `BASEDEPTH_INC`）を `SV_Depth` に出す（手前・奥の天体と正しく交差する）。キューは `Transparent-350`（天体の後、光点の前）。パス 1 は天体の上だけ背後を透過率で暗くし（天体の本体のパス（`CelestialRenderer_New`・`StarRenderer`）がステンシルのビット 64 を立てる）、パス 1b は惑星の大気の上（`CelestialRenderer_New` の大気パスがビット 128 を立てる。ビット 64 の所は除く）だけ、円盤が視線の中心天体への近地点より手前のときに背後を暗くし（奥側の円盤は縁の大気の後ろにあるので暗くしない。その範囲の背景も一緒に暗くなる）、パス 2 で円盤の光を加算する（空・星空は暗くしない）
- **`PeriodType` の並び**：enum は数値でシリアライズされるので、途中に値を追加すると既存 Asset の入力タイプがずれる。追加は末尾に行う
- **天体メッシュの表面輝度**：恒星の `_intensity`・惑星の `_brightness2` には、フラックスではなく `L_surfaceBrightness`（`CalcSurfaceBrightness` でフラックスを視直径の 2 乗で割ったもの。1AU から見た太陽と同じ視直径のときに元のフラックスと一致）を使う。観測者からの距離では変わらず、大気減光と惑星の照らされ方（恒星からの距離）だけが効く
- **観測者の見え方**：Importer の `ApplyObserverProfiles` が ObserverProfile の値をプロファイルごとに 1 要素の並列配列 `profile_sensitivity[p]` などに書き込み、Manager の `ApplyObserverProfile` が `currentPresetIndex` が変わったときに `thresholdLx`・`dynamicRange`・スパイク／PSF の値（Manager の全体設定から移した）と `obs_*` に読む（配列がなければ従来の動作）。プロファイルを変えると即座に順応し直す。`UpdateObserverAdapt`（`CalcSkyLightEff` の後）が、① 測光の目標（全体の順応量 ＋ `CalcMeteringFlux`：頭の向きからの角度で重み付けした光源の直接光）② 実時間で対数的に近づけた順応量（`obs_adaptSkyFlux`・`groundAdaptFlux`。空の `CalcSkyExposure` と地上のライト・環境光が使う）③ 残像（明順応限界を超えた時間を貯め、感度を落とす）④ プルキンエ現象の強さ ⑤ 露出の補正 `obs_exposureCor`（順応した値を直接使わない天体メッシュ・光点・塵円盤・雲に掛ける）を求める。`ObsToneScaling` は明順応限界までは `LogScaling`、超えた分は傾きを連続にした一次式。`isUseLegacyRelativeLighting` が ON なら旧相対ライティング（測光なし・即座に順応・残像と白への飽和なし・`ObsToneScaling` も `LogScaling` で、露出の補正は 1。感度・プルキンエ現象・シェーダーの上限はそのまま）。白の基準は `ObsTempToColor`（`isUseWhiteReference`）。ライトの色・環境光には `ObsPurkinje` を掛け、地表の照度が `LIGHT_CULL_LX`（0.0001 lx）未満のライトは無効にする。シェーダーには `UpdateObserverShaderGlobals` が `VRCShader.SetGlobal*` でグローバル変数 `_UdonStE_*`（Udon から設定できるのは `_Udon` で始まる名前だけ）を渡し、共通の `Shaders/StEObserver.cginc` の `StE_ObserverOutput`（感度 × 残像・プルキンエ現象・`whiteKnee` から色を保ったまま `outputMax` へ圧縮し、順応量が明順応限界を超えた度合い `_UdonStE_WhiteOut`（`whiteOutRange` 桁で最大）の分だけ白に寄せる。限界の内側で白に寄せると低高度の太陽の周りの空が白く抜ける）／`StE_ObserverSky`（空。`whiteKnee` の圧縮も白への飽和もせず、`outputMax` を超えた所だけ色を保って止める）／`StE_ObserverBloom`（光芒・回折スパイク。`bloomMax` で平らにクリップ。PSF だけはこれを使わず、`BodySpikeShader` の `SaturatePSF` が `bloomMax` と `outputMax` の低い方（観測者の見え方が無効なら 1）へ、その半分の明るさから RGB の成分ごとに飽和させる。`_UdonStE_WhiteOut` によらず中心ほど白に近づく）を各シェーダーの最終出力に掛ける（GrabPass・ポストプロセスは使わない。旧 `StESkybox` は対象外）
- **可変長データの平坦化**：ObserverProfile 群は `profile_*` の一次元配列に連結し、`profile_index[p]`（開始位置）と `profile_count[p]`（件数）で区切る。同様の入れ子データはこの形に揃える
- **更新タイミング**：`FixedUpdate` 内で `updateInterval`（天体）と `lightUpdateInterval`（ライト・大気・雲・星空）のタイマーで間引いている。`OnValidate` でもエディタ上のプレビュー用に同じ更新関数を呼ぶ（`UpdateLight` は `isLightUpdate` のときだけ。`LightInit` で光源の配列が 0 に戻るので、空のプレビュー用に `UpdateSkyPreview` が `UpdateAtmosphere` の前に光源の向き・恒星の `L_flux`・`L_lightColor_top`・地表の全光量・順応量だけを求める。Light の Transform や強さは変えない。計算は `UpdateLight` と揃える）。負荷分散：`isStaggerLightTick`（既定 ON）なら、ライトの更新（`LightModuleUpdate`）は天体の更新と同じフレームに重ねず、`isLightTickPending` で次の FixedUpdate に回す（ライトは天体より 1 ステップ遅れる）。観測者の天体の番号 `obs_body_index` と `isLanded` は、`obs_body_name` が前回値 `obs_body_name_prev` から変わったときだけ求める。時刻の文字列 `sDateText` は `GetCurrentTimeText` が呼ばれたときに、秒が変わっていれば作る（毎フレームのヒープ確保を避ける）。デバッグ UI の文字は値が変わったときだけ書き換える。恒星のワールドライトの間引きはヒステリシス付き（点いているライトは `lightCullRatio` × `LIGHT_CULL_HYSTERESIS`（0.5）を下回るまで消さない）。惑星の更新は位置（`UpdatePlanetGeom`：相対位置・視直径・天球上の位置・Transform・高度。毎回すべて）と測光（`UpdatePlanetPhoto`：放射束・食・位相・大気減光・Light Module・光点）に分かれ、段 `bodyTier` が `BODY_TIER_FULL` の惑星は毎回、`BODY_TIER_POINT`（メッシュを描かない大きさ）の惑星は測光だけを、`pointUpdateInterval`（0.2 秒）の周期ごとに各惑星 1 回ずつ、天体の更新がない FixedUpdate で `pointBodiesPerFrame` 個ずつ順番に行う（`isUsePointRoundRobin`、`StartPointCycle` が天体の更新で周期を始め、`UpdatePointBodiesRoundRobin` が残りの数 `pointRemaining` だけ処理する）。光点の段の惑星は `UpdatePlanetLightning`（メッシュの光源）も飛ばす。段を上げるのは視直径が `meshCullDiameter` を超えたときにすぐ（その場で測光と `UpdatePlanetLightningSingle` も行う）、下げるのは `slowTickInterval`（2 秒）ごとの `SlowTickClassifyBodies` で `meshCullDiameter` × `BODY_TIER_DEMOTE_RATIO`（0.8）以下になったとき。ライトを持つ惑星は、ライトの寄与度 `L_fluxRatio_surface` が `pointLightRatioMax`（1e-3）未満のときだけ光点の段に下げ、その `POINT_LIGHT_PROMOTE_RATIO`（2）倍以上ですぐに上げる（`IsLightSmall`。弱いライトの `L_*` は最大でラウンドロビン 1 周分遅れる）。`RebuildForceFull` が常にフル更新にする惑星（他の惑星の光源の惑星・観測者の天体とその親・観測者の天体の遮蔽天体）に印を付ける（観測者の天体が変わったときに作り直す）。処理時間の計測（`debug_isProfile`）は区間ごとに 1 回あたり・1 秒あたり・最大の時間を出し、（内訳）の区間は上位の区間に含まれる
- **温度・光度コントロール**（デバッグ、`isTempLumControl`）：`ApplyTempLumControl`（天体の更新の前）が、デバッグ UI の `debug_tempSc` / `debug_lumSc` で恒星 0 番の `teff_star[0]`（K）と `lum[0]`（始めたときの光度に対する倍率）を書き換える。恒星の色・光点・惑星の照らされ方・光源の色・ライト・空のすべてに反映される。OFF にすると元の値（`debug_baseTemp` / `debug_baseLum`）に戻す。同期はしない（ローカルのみ）。`UpdateDebug` は表示だけ
- **ext_（観測器）**：`targetStarName` / `targetPlanetName` で指定した天体の値をインスペクタ表示用にコピーするデバッグ機構
- **同期**：`StarSystemManager` は Manual 同期。同期するのは時間（`sDate`）・時間倍率・座標（`obs_body_name` と、惑星にいないとき＝フリーモードの `obs_position`）・自転軸・緯度・経度・大気密度（`atmOpacity`）だけで、項目ごとに `onr_` 付きの `[UdonSynced]` 変数を持つ。オーナーは `OnPreSerialization` で値を `onr_` にコピーし、他のプレイヤーは `OnDeserialization` → `ApplySync` でオーナーの値をコピーする（時間は送信時のサーバー時刻 `onr_serverTime` からの経過秒数 × 時間倍率で遅延を補正）。送るタイミングは、`InitSync`（`Start` の最後）・後から入ったプレイヤーがいたとき・オーナーが代わったとき・`ChangeTime`・`SendSyncTrigger` の明示呼び出し・`CheckSyncTrigger`（`FixedUpdate` の先頭で毎フレーム、前回送った値 `sync_prev*` と比べて変化があったとき、フリーモードでは `FREE_SYNC_INTERVAL`（0.5 秒）ごと）。オーナー以外が同期する値を操作したとき（`CheckSyncTrigger` が `ApplySync` で受け取った値からの変化を検出したとき、または `ChangeTime` を呼んだとき）は、`TakeOwnershipAndSync` で操作したプレイヤーがオーナーになって送る（受け取る前は比べない。スライダーとの往復の誤差は `SYNC_EPSILON` 以下なら無視）。受信時は `ApplySync` がデバッグ UI のスライダーを同期した値に合わせる。フリーモードの星系図マーカーはオーナーのものだけを使う（マーカーを動かしてもオーナーは移らない）

## 作業ルール

- `.unity` / `.prefab` / `.asset` / `.meta` ファイルは直接編集しない。シーンやプレハブの設定が必要な場合は、Unity 上で行う手順を説明する
- 新しい U# スクリプトを作るときは `.cs` だけでなく UdonSharpProgramAsset が必要。`.cs` を作成したら、Unity で Program Asset を作成・割り当てる手順を伝える
- 複数のスクリプトにまたがる変更は、着手前に方針を提示して確認を取る（特に StarSystemManager の配列を増減する変更は StarSystemImporter の展開処理と必ずセットになる）
- U# で使えるか確信が持てない構文や API は、使う前にその旨を伝える

## UdonSharp の制約

すべてのランタイムスクリプトは `UdonSharpBehaviour` を継承する。通常の Unity C# と同じ感覚で書かないこと。

### 使えないもの

- `try` / `catch` / `finally` / `throw`
- ジェネリクスの自作（ジェネリッククラス・ジェネリックメソッドの定義）
- `List<T>` / `Dictionary<TKey, TValue>` などのジェネリックコレクション → 配列か `VRC.SDK3.Data` の `DataList` / `DataDictionary` を使う
- interface
- `UdonSharpBehaviour` 以外のユーザー定義クラス・struct（`[System.Serializable]` のクラスもランタイムでは不可。エディタ専用コードでのみ使う）
- static フィールド（`const` と static メソッドは既存コードで使用している）
- デリゲート、ラムダ式、`event`、LINQ
- `async` / `await`、スレッド、コルーチン（`StartCoroutine`）
- リフレクション
- Udon に公開されていない Unity / .NET の API

### 代替手段

- 遅延実行：`SendCustomEventDelayedSeconds` / `SendCustomEventDelayedFrames`
- 他の Behaviour のメソッド呼び出し：直接呼び出し、または `SendCustomEvent("メソッド名")`（対象メソッドは `public` にする）
- エラー処理：例外の代わりに、事前の null チェックや範囲チェックで防ぐ。見つからない場合は `-1` を返す（`FindStarIndex` などと同じ）
- 構造体の代わり：SoA の並列配列。可変長の入れ子は「平坦化配列 + index/count 配列」か `int[][]`（ジャグ配列）

### プレイヤー・オブジェクト

- ローカルプレイヤーは `Networking.LocalPlayer` で取得する
- `VRCPlayerApi` を使う前に `Utilities.IsValid(player)` で有効性を確認する
- `Instantiate` で生成したオブジェクトはネットワーク同期されない（ローカルのみ）

## ネットワーク同期の方針

- 同期モードは原則 `[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]` を使う
- 同期変数は `[UdonSynced]` を付け、値を変更したオーナーが `RequestSerialization()` を呼ぶ
- 同期変数を書き換えられるのはオーナーだけ。必要なら先に `Networking.SetOwner(Networking.LocalPlayer, gameObject)` を呼ぶ
- 受信側の反映は `OnDeserialization()` で行う
- `SendCustomNetworkEvent` の対象メソッドは `public` にし、名前を `_` で始めない（`_` 始まりはネットワーク経由で呼べない）
- 後から入ったプレイヤーにも状態が届くよう、状態は同期変数で持ち、ネットワークイベントは一時的な演出に限定する

## パフォーマンス

- Udon は通常の C# よりかなり遅い。`Update()` / `FixedUpdate()` での毎フレーム処理は最小限にし、既存のインターバルタイマー方式やイベント駆動を優先する
- `GetComponent` や `Find` 系の呼び出しは `Start()`（またはインポーター側）でキャッシュする
- レンダラーごとのマテリアル値は `MaterialPropertyBlock` で設定し、マテリアルを複製しない

## コーディング規約（既存コードに合わせる）

### 命名

- フィールド・ローカル変数・メソッド引数：camelCase。メソッド：PascalCase。定数：`UPPER_SNAKE_CASE`（例：`MASS_EARTH`, `YEAR2SEC`）
- bool は `is` / `use` で始める（`isUseLight`, `isRealTimeMode`）
- SoA 配列は `属性名_対象` の形で、対象サフィックスを付ける：`_star` / `_planet`（例：`rad_star`, `semiMajorAxis_planet`）
- 機能ごとの接頭辞を守る：
  - `L_`：ライトモジュール
  - `ext_`：観測器（インスペクタ表示用のコピー）
  - `view_`：Unity 空間（天球）上の値。Unity 座標系に変換済みのものは末尾に `Unity`（`view_position_starUnity`）
  - `obs_`：観測者、`onr_`：オーナー同期変数、`profile_`：平坦化した ObserverProfile、`debug_`：デバッグ UI
- `SendCustomEvent` から呼ぶ公開メソッドも PascalCase（`Debug_ToggleStar2` のように機能接頭辞を付けてもよい）

### 数値・単位

- 物理量は `double` で保持し、単位は km・kg・K・秒（日時は J2000 起点）。Unity の API に渡す直前で `float` にキャストする
- 単位や意味は行末コメントで書く（`public double rad; //km`）
- 天文・物理定数はクラス先頭に `const` でまとめる

### インスペクタ

- `[Header]` / `[Tooltip]` は日本語で書き、関連フィールドをグループにまとめる。範囲のある値は `[Range]` を付ける
- インポーターが書き込む配列は `[HideInInspector] public` にする（`public` でないとインポーターから書けない）
- enum の表示名は `[InspectorName("日本語")]`

### エディタ専用コード

- `Editor` フォルダ内や `#if UNITY_EDITOR` で囲んだコードは Udon にコンパイルされないため、通常の C# の機能（`List<T>`、ラムダ、独自クラスなど）を使ってよい
- インポーターの処理は `OnValidate` から直接ではなく `EditorApplication.delayCall` 経由で実行する（`OnValidate` 中の Instantiate／Destroy を避けるため）
- ScriptableObject はデータ定義専用にし、ランタイムで参照しない

### ファイル形式

- 新規ファイルは UTF-8（BOM 付き）・CRLF
- `ObserverProfile.cs` / `StarSystemImporter.cs` / `SESystemTestImporter.cs` と `CelestialRenderer_New.shader` / `StESkybox.shader` は Shift-JIS で保存されている。編集時に日本語コメントが壊れないよう注意し、文字コードを変換する場合はユーザーに確認してから行う
