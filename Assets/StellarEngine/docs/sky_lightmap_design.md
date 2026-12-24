# 設計書: 時間変化に追従する空光ライトマップ（VRChat / Built-in RP）

## 目的
時間を連続的に変化させるワールドで、Static オブジェクトの環境光（空の光）を時間に合わせて滑らかに変える。
同時に、室内では空が遮られるぶん環境光が弱くなる効果（遮蔽とバウンス）は、ベイクで得る。

## 前提
- Unity 2022.3、Built-in Render Pipeline、VRChat SDK3 Worlds（Udon / UdonSharp）
- 空の平均色と明るさは、Udon 側で既に取得できている
- 月・太陽は、リアルタイムの Directional Light で回転させる（ベイク対象外）
- 室内照明は動かないものとし、ベイクする

## 基本方針
光の伝わり方は線形なので、次の式で計算する。
「白い空でベイクした結果 × 現在の空の色と明るさ」＝「その色の空でベイクした結果」

最終的な間接光（diffuse）は次のとおり。

    indirect = IndoorLM + SkyLM * _UdonAmbientColor.rgb

- IndoorLM: 室内照明だけをベイクしたライトマップ（Unity 標準のライトマップ）
- SkyLM: 白一色の空だけをベイクしたライトマップ（別テクスチャとして保持する）
- _UdonAmbientColor: 線形色空間の平均色 × 明るさ。Udon から渡す
- 直接光は、リアルタイムの Directional Light による直接光と影（従来どおり）

## 1. ベイク手順（エディタ拡張で自動化）
共通設定:
- Lighting Mode: Baked Indirect（またはSubtractiveなし）
- Directional Mode: Non-Directional
- 2回のベイクの間で、オブジェクト・Lightmap UV・ベイク設定を変更しない（UVのパッキングを一致させるため）

手順:
1. Sky ベイク
   - Environment Lighting: Color、白 (1,1,1)、Intensity 1
   - 室内ライトをすべて無効化する。天体ライトは Realtime のままにする（ベイクに含まれない）
   - ベイクして、生成された lightmap EXR を `Assets/SkyLightmaps/<Scene>/` にコピーする（index 順のまま）
2. Indoor ベイク
   - Environment Lighting: 黒
   - 室内ライトを有効化する（Baked）
   - ベイクする。これが Unity 標準のライトマップになる
3. 検証
   - 両方のベイクで、ライトマップの枚数と各 Renderer の lightmapIndex・lightmapScaleOffset が一致することを確認する。一致しなければエラーにする

SkyLM テクスチャのインポート設定:
- sRGB オフ、圧縮は BC6H（HDR）、Mipmap あり、Wrap は Clamp
- Unity のライトマップデコード（RGBM 等）は使わず、線形値としてそのまま読む

## 2. ライトマップの割り当て
- 1つのシェーダーが受け取れる SkyLM は1枚なので、lightmapIndex ごとにマテリアルを複製し、`_SkyLightmap` に対応する index の SkyLM を設定する
- エディタ拡張で、Static Renderer に対応するマテリアルを自動で割り当てる
- 注意: MaterialPropertyBlock はビルドに保存されないので使わない

## 3. シェーダー
- Standard ベースの Surface Shader。PBR はそのまま使う
- カスタムの GI 関数で、標準の GI 計算のあとに空光を加算する:

      inline void LightingSkyStandard_GI(SurfaceOutputStandard s, UnityGIInput data, inout UnityGI gi)
      {
          LightingStandard_GI(s, data, gi);
      #ifdef LIGHTMAP_ON
          float3 sky = tex2D(_SkyLightmap, data.lightmapUV.xy).rgb;
          gi.indirect.diffuse += sky * _UdonAmbientColor.rgb;
      #endif
      }

- `_UdonAmbientColor` はグローバルプロパティにする（マテリアルのプロパティには出さない）
- 実行時の RenderSettings の環境光は、Static オブジェクトには影響しない。設定は動的オブジェクト用の扱いにとどめる

## 4. Udon
- 空の平均色と明るさから、線形色 × 明るさを計算する
- `VRCShader.SetGlobalColor(VRCShader.PropertyToID("_UdonAmbientColor"), color)` で毎フレーム（または数フレームごとに）設定する
  - VRChat ではグローバルプロパティ名に `_Udon` 接頭辞が必要
- Skybox マテリアルも同じグローバル値を参照させ、空と環境光の色を揃える

## 既知の制限（今回は対応しない）
- Light Probe は1組しかベイクできない。動的オブジェクト（アバター・Pickup）は時間変化に追従しない。当面は「室内照明＋中間程度の環境光」でベイクして妥協する
- Reflection Probe はベイクした値で固定される。必要なら、シェーダー側で反射強度に明るさを掛ける
- 空の方向による違い（地平線と天頂の色差）は表現できない

## 将来の拡張: 3方向の空光
Sky / Equator / Ground をそれぞれ白にした3回のベイクで、マスクを3枚作る:

    sky = LM_top * _UdonSkyColor + LM_horizon * _UdonEquatorColor + LM_ground * _UdonGroundColor

容量が問題になる場合は、輝度だけを1枚の RGB に詰める（ただし、バウンスによる色付きは失われる）。

## テスト計画
1. 地面＋壁＋屋根のある小部屋で、2回ベイクとパッキングの一致を確認する
2. `_UdonAmbientColor` を白にしたとき、白い空で通常ベイクした結果と見た目が一致することを確認する
3. 色と明るさを連続的に変えたとき、室内が屋外より暗く追従することを確認する
4. 天体の回転時に、直接光と影がリアルタイムで正しく出ることを確認する
