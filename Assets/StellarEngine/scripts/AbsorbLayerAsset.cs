using UnityEngine;

/// <summary>StEAtmosphere の吸収層 1 つ分(エディタ専用。ランタイムでは参照しない)</summary>
[CreateAssetMenu(fileName = "AbsorbLayer", menuName = "StellarEngine/AbsorbLayer")]
public class AbsorbLayerAsset : ScriptableObject
{
    [Header("高さ(km、海抜0基準)")]
    public float bottom = 15f; //km
    public float top = 35f; //km

    [Header("吸収")]
    [Tooltip("RGB・吸収と散乱を合わせた鉛直の光学的厚さ")] public Vector3 tau = new Vector3(0.02f, 0.05f, 0f);

    [Header("散乱(大気の「消散層の散乱」が ON のときだけ使う)")]
    [Tooltip("RGB 0〜1・0 で吸収だけ")] public Vector3 albedo = Vector3.zero;
    [Range(-0.99f, 0.99f), Tooltip("HG の g・正で前方散乱(雲は 0.85 程度)")] public float phaseG = 0f;

    [Header("縁")]
    [Tooltip("km・層の厚さの半分まで(地表から始まる層は 0)")] public float softBottom = 0f; //km
    [Tooltip("km・層の厚さの半分まで")] public float softTop = 0f; //km
}
