using UnityEngine;

/// <summary>
/// 塵円盤の材質 1 つ分(氷・ケイ酸塩など)。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// DiskAsset の材質 A・B に設定し、LUT2 の G・B(割合として正規化)で混ぜる。Importer が StarSystemManager の matA*_disk / matB*_disk に展開する。
/// 1 つの材質を複数の円盤で使い回せる
/// </summary>
[CreateAssetMenu(fileName = "DiskMaterial", menuName = "StellarEngine/DiskMaterial")]
public class DiskMaterialAsset : ScriptableObject
{
    [Header("散乱")]
    [Tooltip("単一散乱アルベド(色、0〜1)。LUT1 の色に掛ける")] public Color albedo = Color.white;
    [Range(-0.99f, 0.99f), Tooltip("位相関数(Henyey-Greenstein)の非対称係数 g。正で前方散乱(光源の向こう側から見ると明るい)、負で後方散乱")] public float phaseG = 0f;
    [Range(0f, 5f), Tooltip("衝効果の強さ。位相角 0 で明るさが (1 + この値) 倍になる")] public float oppositionStrength = 0f;
    [Range(0.1f, 30f), Tooltip("衝効果の幅(度)。位相角がこの角度で、増える分が 1/e になる")] public float oppositionWidth = 3f;

    [Header("熱放射")]
    [Range(0f, 1f), Tooltip("放射率。熱放射(黒体 × 放射率)の強さ")] public float emissivity = 0.9f;
    [Tooltip("昇華温度(K)。近づくとこの材質がフェードアウトし、超えると透明になる。0 以下なら昇華しない")] public float sublimationTemperature = 0f;
    [Tooltip("フェードアウトを始める、昇華温度の手前の幅(K)")] public float sublimationFade = 20f;
    [ColorUsage(false, true), Tooltip("固有の発光色(輝線)。熱放射の明るさ(輝度)に対する倍率(RGB)。黒なら発光しない")] public Color emissionColor = Color.black;
}
