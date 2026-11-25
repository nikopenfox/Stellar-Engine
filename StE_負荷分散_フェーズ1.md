# StE 軽量化 フェーズ1：超低頻度処理の切り出し ＆ 光点天体のラウンドロビン

## 目的

`StarSystemManager` の更新処理のうち、

1. 毎インターバル実行する必要のない処理を「超低頻度ティック」に切り出す
2. 光点として表示されている天体（小さく暗い天体）の更新を、数フレームに分散するラウンドロビンにする

ことで、フレーム時間の平均とピーク（カクつき）を下げる。

**見た目・物理の結果は変えない**ことを最優先とする。計算式、定数、公開フィールド名は変更しない。

---

## 前提・制約（UdonSharp）

- UdonSharp で動作すること。ジェネリクス、LINQ、`List<T>`、独自クラスのインスタンス化は使わない。配列とプリミティブで実装する
- 毎フレームの処理でヒープ確保をしない（`new`、文字列連結、ボクシングを避ける）
- ループ内の `Debug.Log` は禁止。デバッグ出力は `isDebug` が true のときだけ、かつフレームごとではなく状態変化時のみ
- `FindPlanetIndex` / `FindStarIndex` のような文字列比較のループを毎フレーム呼ばない
- Importer（`StarSystemImporter`）が書き込む公開フィールドの名前・型は変更しない。新しいフィールドは追加のみ
- 作業前に、現在の `StarSystemManager.cs` の構造（更新ループ、`UpdatePlanet` / `UpdateStar` / `UpdatePlanetLightning` / `UpdateLight` / `UpdateAtmosphere` / `UpdateStarMap` / 光点・光芒の処理、遮蔽・食の処理）を読んで把握すること。以下の関数名は執筆時点のもので、変わっている場合は実態に合わせる

---

## タスク1：超低頻度ティックの切り出し

### 1-1. 対象

次の処理を、通常の更新インターバルから外し、数秒に1回の「超低頻度ティック」で実行する。

| 処理 | 内容 |
|---|---|
| 天体の表示分類 | 円盤／光芒／光点／非表示 の判定（視直径・相対輝度による） |
| ライトの有効化／無効化 | 照度がしきい値（現行 0.0001 lx 付近）を下回る Light の `enabled` 切り替え |
| 星空の限界等級 | `StarMapInit` 相当の、星空マップの明るさしきい値の再計算 |
| 観測者天体のインデックス解決 | `obs_body_index = FindPlanetIndex(obs_body_name)` |

※ 観測者天体のインデックス解決は、本来は「名前が変わったときだけ」でよい。`obs_body_name` の前回値を保持し、変化したときだけ解決する形にする（超低頻度ティックに入れる必要もない）。

### 1-2. 追加するフィールド

```csharp
[Header("負荷分散")]
[SerializeField, Tooltip("超低頻度処理の間隔(秒)")] private float slowTickInterval = 2.0f;
private float slowTickTime;
private int slowTickPhase;          // 処理を複数フレームに分けるためのフェーズ
private string obs_body_name_prev;  // 観測者天体名の前回値
```

### 1-3. 実装方針

- 超低頻度ティックの各処理を **同じフレームに集中させない**。`slowTickPhase` を使い、ティックが来たら次のフレームから1処理ずつ順番に実行する

```csharp
// FixedUpdate（または現行の更新関数）内
slowTickTime += Time.deltaTime;
if (slowTickTime >= slowTickInterval && slowTickPhase == 0)
{
    slowTickTime = 0f;
    slowTickPhase = 1;
}

switch (slowTickPhase)
{
    case 1: SlowTick_ClassifyBodies();  slowTickPhase = 2; break;
    case 2: SlowTick_UpdateLightEnable(); slowTickPhase = 3; break;
    case 3: SlowTick_UpdateStarMapLimit(); slowTickPhase = 0; break;
}
```

- **ヒステリシス**：分類とライト有効化には、入るしきい値と出るしきい値に差をつける（例：光点→円盤は視直径 X 以上、円盤→光点は X × 0.8 以下）。しきい値付近での行き来を防ぐ
- `SetActive` / `Light.enabled` の切り替えは **状態が変わったときだけ** 呼ぶ。前回状態を配列で保持する
- 分類結果は配列 `bodyTier[]` に保存する（タスク2で使う）

```csharp
// 0: フル更新（円盤・光芒）  1: 光点（ラウンドロビン）  2: 非表示（軌道のみ）
[HideInInspector] public int[] bodyTier;
```

### 1-4. 例外（常にフル更新扱いにする天体）

分類にかかわらず `bodyTier = 0` に固定する。

- 観測者が立っている天体
- 観測者の天体の主星（親をたどった先すべて）
- 他の天体の光源になっている天体（`lightSourceIndex_planet` に含まれるもの）
- 食・遮蔽の判定に関わる天体（観測者から見て恒星と重なりうる天体。判定が難しければ、まずは「観測者の天体と同じ親を持つ天体」を含めるだけでよい）

---

## タスク2：光点天体のラウンドロビン

### 2-1. 方針

- `bodyTier == 0` の天体は、これまで通り毎インターバルで更新する
- `bodyTier == 1`（光点）の天体は、**1フレームあたり最大 K 個**ずつ、カーソルを進めながら順番に更新する
- `bodyTier == 2`（非表示）の天体は、軌道位置だけ計算し、描画・光源の更新はしない

### 2-2. 追加するフィールド

```csharp
[SerializeField, Tooltip("1フレームあたりに更新する光点天体の最大数")] private int pointBodiesPerFrame = 2;
private int pointCursor;
```

### 2-3. 1天体ぶんの更新関数を切り出す

現在の `UpdatePlanet()` と `UpdatePlanetLightning()` のループ本体を、**1天体ぶんの関数**に切り出す。

```csharp
private void UpdatePlanetSingle(int i)          { /* UpdatePlanet のループ本体 */ }
private void UpdatePlanetLightningSingle(int i) { /* UpdatePlanetLightning のループ本体 */ }
```

既存の `UpdatePlanet()` / `UpdatePlanetLightning()` は、`bodyTier == 0` の天体についてこれらを呼ぶ形に書き換える。

**1つの天体の「位置 → 光源計算 → 描画への反映」は、必ず同じフレームで一続きに行う**こと（途中で別フレームに分けない）。

### 2-4. ラウンドロビン本体

```csharp
private void UpdatePointBodiesRoundRobin()
{
    int n = name_planet.Length;
    if (n == 0) return;

    int processed = 0;
    for (int step = 0; step < n && processed < pointBodiesPerFrame; step++)
    {
        int i = pointCursor;
        pointCursor = (pointCursor + 1) % n;

        if (bodyTier[i] != 1) continue;

        UpdatePlanetSingle(i);
        UpdatePlanetLightningSingle(i);
        processed++;
    }
}
```

この関数は **毎フレーム** 呼ぶ（インターバル判定の外）。

### 2-5. 位置のスナップショット

- 軌道位置（`position_planet` など）は、これまで通りインターバルごとに全天体分を計算して確定させる
- ラウンドロビンで処理する天体は、その確定済みの位置を読む
- これにより、光点天体の描画が数フレーム遅れても、天体同士の位置関係は一貫する

### 2-6. Light Module との整合

- 光点天体が `isUseLight` を持つ場合でも、`L_*` 配列への書き込みは `lightIndex_planet[i]` が有効なときだけにする
- **既知の問題**：`isUseLight == false` の天体で `lightIndex_planet[i]` が既定値 0 のまま `L_*[0]`（恒星0）に書き込む箇所がある。切り出しの際に、`isUseLight[i]` のチェックで書き込みを守ること

---

## 確認事項（受け入れ条件）

1. **見た目が変わらないこと**：以下のサンプル星系で、変更前と変更後のスクリーンショットを比較する
   - 太陽系（冥王星から1秒1年の時間加速）
   - Kepler-47（連星の光源・二重の影）
   - TRAPPIST-1（隣の惑星が大きく見える）
   - シリウス（白色矮星の光点）
2. **時間加速時**：光点天体の位置が、ラウンドロビンの遅れで不自然に跳ねないこと（目立つ場合は `pointBodiesPerFrame` を増やすか、タスク外として報告する）
3. **ちらつき**：分類やライト有効化のしきい値付近で、表示やライトが点滅しないこと
4. **性能**：Unity Profiler で `UdonBehaviour` の更新時間を変更前後で比較し、数値を報告する。エディタでの計測時は Scene ビューを閉じ、Hierarchy で何も選択しない状態で測る
5. **GC**：Profiler の GC Alloc が毎フレーム発生していないこと

---

## 作業の進め方

1. まず現行コードを読み、上記の関数名・処理の実際の位置を一覧にして報告する（コード変更前）
2. タスク1（超低頻度ティック）を実装し、受け入れ条件1・3を確認
3. タスク2（ラウンドロビン）を実装し、受け入れ条件1〜5を確認
4. 変更点と計測結果をまとめて報告する

不明点（例：遮蔽・食の判定に関わる天体の特定方法）があれば、推測で進めず、該当箇所と選択肢を示して確認すること。
