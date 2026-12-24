using UnityEngine;

/// <summary>
/// StECloud の雲の層 1 つ分(惑星を囲む、高さが一定の範囲にある球殻)。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// StarSystemAsset の PlanetData.cloud に設定し、Importer が StarSystemManager の *_cloud 配列に展開する。
/// 描き方(2D / ボリューメトリック)とレイマーチのサンプル数は StarSystemManager の全体設定(負荷の設定)
/// </summary>
[CreateAssetMenu(fileName = "Cloud", menuName = "StellarEngine/Cloud")]
public class CloudAsset : ScriptableObject
{
    [Header("形")]
    [Tooltip("雲マップ(タイル状。A チャンネルを雲の濃さとして使う)。Wrap Mode は Repeat にする")] public Texture2D map;
    [Tooltip("雲マップ 1 枚が覆う大きさ(km)")] public float tileSize = 40f; //km

    [Header("高さ(km、海抜0基準)")]
    [Tooltip("雲の下端の高さ(km)")] public float bottom = 1.5f; //km
    [Tooltip("雲の上端の高さ(km)")] public float top = 4f; //km
    [Tooltip("下側の縁の幅(km)。smoothstep で密度を立ち上げる。層の厚さの半分までにクランプされる")] public float softBottom = 0.3f; //km
    [Tooltip("上側の縁の幅(km)。層の厚さの半分までにクランプされる")] public float softTop = 1f; //km

    [Header("被覆")]
    [Range(0f, 1f), Tooltip("被覆率(雲マップの値がどれだけ雲になるか。0 で雲なし、1 で全天)")] public float coverage = 0.5f;
    [Range(0.001f, 1f), Tooltip("雲の境界の幅(雲マップの値の幅。smoothstep で輪郭を滑らかにする。小さいほど輪郭がくっきりする)")] public float edgeWidth = 0.2f;
    [Tooltip("雲のある所の鉛直方向の光学的厚さ(雲の濃さ。積雲は 10〜50 程度)")] public float opticalDepth = 20f;

    [Header("雲頂の形")]
    [Range(0f, 1f), Tooltip("雲頂の丸み。雲マップの値が大きい所ほど雲頂を高くする度合い(0 で下端から上端まで鉛直な柱(オーロラ向き)、1 で縁ほど低い丸い形)")] public float roundness = 0.6f;
    [Range(0f, 1f), Tooltip("雲頂の高さに掛けるフラクタルノイズの強さ(0 でノイズなし、1 で雲頂の高さが 0〜2 倍に揺らぐ。平均の高さは変わらない)")] public float topNoise = 0.5f;
    [Tooltip("フラクタルノイズの最も粗い模様の大きさ(km)。マップ 1 枚の大きさを割り切れる数に丸める(タイルの継ぎ目が出ないように)")] public float topNoiseSize = 4f; //km

    [Header("散乱")]
    [Tooltip("単一散乱アルベド ω(RGB、0〜1)。水の雲はほぼ 1")] public Vector3 albedo = new Vector3(0.99f, 0.99f, 0.99f);
    [Range(-0.99f, 0.99f), Tooltip("位相関数(Henyey-Greenstein)の非対称係数 g。水の雲は 0.85 程度。光源側の透過率の τ も (1 - ω g) 倍に縮む(多重散乱の近似)")] public float phaseG = 0.8f;
    [Range(0f, 1f), Tooltip("位相関数のうち等方散乱にする割合(多重散乱で前方の偏りが弱まる分)")] public float isotropicRatio = 0.3f;
    [Tooltip("空からの環境光の強さの倍率")] public float ambientScale = 1f;

    [Header("風")]
    [Tooltip("風が吹いていく向き(度。北から東回り)")] public float windDirection = 90f; //deg
    [Tooltip("風速(km/h)。シミュレーション時刻で流れる(時間倍率で速くなる)")] public float windSpeed = 30f; //km/h

    [Header("描画")]
    [Tooltip("雲を描く最大の距離(km、観測者から)。遠くは smoothstep で消す")] public float maxDistance = 200f; //km
}
