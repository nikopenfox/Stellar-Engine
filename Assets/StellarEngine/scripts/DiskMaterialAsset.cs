using UnityEngine;

/// <summary>塵円盤の材質 1 つ分(エディタ専用。ランタイムでは参照しない)</summary>
[CreateAssetMenu(fileName = "DiskMaterial", menuName = "StellarEngine/DiskMaterial")]
public class DiskMaterialAsset : ScriptableObject
{
    [Header("散乱")]
    [Tooltip("0〜1・LUT1 の色に掛ける")] public Color albedo = Color.white;
    [Range(-0.99f, 0.99f), Tooltip("HG の g・正で前方散乱、負で後方散乱")] public float phaseG = 0f;
    [Range(0f, 5f), Tooltip("位相角 0 で明るさが (1 + 値) 倍")] public float oppositionStrength = 0f;
    [Range(0.1f, 30f), Tooltip("度・増える分が 1/e になる位相角")] public float oppositionWidth = 3f;

    [Header("熱放射")]
    [Range(0f, 1f)] public float emissivity = 0.9f;
    [Tooltip("K・0 以下で昇華しない")] public float sublimationTemperature = 0f;
    [Tooltip("K・昇華温度の手前で消え始める幅")] public float sublimationFade = 20f;
    [ColorUsage(false, true), Tooltip("熱放射の輝度に対する倍率 RGB・黒で発光しない")] public Color emissionColor = Color.black;
}
