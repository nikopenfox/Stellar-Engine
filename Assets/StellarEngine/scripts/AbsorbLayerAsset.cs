using UnityEngine;

/// <summary>
/// StEAtmosphere の吸収層1つ分(高さが一定の範囲にある球殻。オゾン層など)。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// AtmosphereAsset の吸収層リストに入れて使い、Importer が StarSystemManager の absorb*_layer 配列に展開する。
/// 1つの層を複数の大気で使い回せる
/// </summary>
[CreateAssetMenu(fileName = "AbsorbLayer", menuName = "StellarEngine/AbsorbLayer")]
public class AbsorbLayerAsset : ScriptableObject
{
    [Header("高さ(km、海抜0基準)")]
    [Tooltip("下端の高さ(km)")] public float bottom = 15f; //km
    [Tooltip("上端の高さ(km)")] public float top = 35f; //km

    [Header("吸収")]
    [Tooltip("鉛直方向の光学的厚さ(RGB)。消散(吸収 + 散乱)の量で、色と強さの両方を表す(天頂方向の透過率は e^(-τ))")] public Vector3 tau = new Vector3(0.02f, 0.05f, 0f);

    [Header("散乱(大気の「消散層の散乱」が ON のときだけ使う)")]
    [Tooltip("単一散乱アルベド ω(RGB、0〜1)。τ のうち散乱に回る割合。0 なら吸収だけ(オゾン層など)、1 に近いと白く光る雲、橙色ならもや")] public Vector3 albedo = Vector3.zero;
    [Range(-0.99f, 0.99f), Tooltip("位相関数(Henyey-Greenstein)の非対称係数 g。大きいほど前方に散乱する(雲は 0.85 程度)。透過率の τ も (1 - ω g) 倍に縮む")] public float phaseG = 0f;

    [Header("縁")]
    [Tooltip("下側の縁の幅(km)。縁を柔らかくする。地表から始まる層は0。層の厚さの半分までにクランプされる")] public float softBottom = 0f; //km
    [Tooltip("上側の縁の幅(km)。層の厚さの半分までにクランプされる")] public float softTop = 0f; //km
}
