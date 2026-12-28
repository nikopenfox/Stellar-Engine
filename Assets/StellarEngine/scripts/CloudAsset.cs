using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// StECloud の雲の層 1 つ分(惑星を囲む、高さが一定の範囲にある球殻)。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// StarSystemAsset の PlanetData.cloud に設定し、Importer が StarSystemManager の *_cloud 配列に展開する。
/// 描き方(2D / ボリューメトリック)とレイマーチのサンプル数は StarSystemManager の全体設定(負荷の設定)
/// 雲マップはインスペクタの右上のメニュー「雲マップを焼き込む」で、値と値の 2 乗をミップ付きで焼き込む(サブアセット)。
/// シェーダーはミップで読んだ範囲の値のばらつきから被覆率の閾値の幅を広げ、ぼかしても雲が消えず輪郭が柔らかいままになる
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
    [Range(0f, 1f), Tooltip("雲頂の丸み。雲とみなす閾値を高さの 2 乗に比例して上げる度合い(上ほど細く、縁ほど低くなる)。0 で下端から上端まで鉛直な柱(オーロラ向き)、大きいほど丸く低い")] public float roundness = 0.6f;
    [Range(0f, 1f), Tooltip("雲頂の高さに掛けるフラクタルノイズの強さ(0 でノイズなし、1 で雲頂の高さが 0〜2 倍に揺らぐ。平均の高さは変わらない)")] public float topNoise = 0.5f;
    [Tooltip("フラクタルノイズの最も粗い模様の大きさ(km)。マップ 1 枚の大きさを割り切れる数に丸める(タイルの継ぎ目が出ないように)")] public float topNoiseSize = 4f; //km
    [Tooltip("雲頂の高さを決める模様の大きさ(km)。雲マップをこの大きさまでぼかした値で雲頂の高さを決め、それより細かい模様は雲の輪郭・縁だけに効かせる(細かい模様で雲頂に針が立たないように)。フラクタルノイズもこれより細かいオクターブは使わない。0 でぼかさない")] public float shapeSize = 2f; //km

    [Header("高さによる模様の変化(縦方向の変化)")]
    [Tooltip("模様を切り替える高さの間隔(km)。層を高さのスライスに分け、スライスごとにランダムな位置で読んだ雲マップで雲の縁を削り、隣のスライスとなめらかに混ぜる。0 で使わない")] public float sliceHeight = 0f; //km
    [Tooltip("細部に読む雲マップの細かさ(元の雲マップに対する倍率。大きいほど細かい模様)")] public float detailScale = 2f;
    [Range(0f, 1f), Tooltip("細部で削る強さ(雲マップの値から引く量。細部の値 × この値 × 縁の重み)。削るだけなので、晴れた所に雲は生まれない")] public float detailStrength = 0.5f;
    [Tooltip("削る範囲を縁に寄せる度合い。閾値からの雲マップの高さ(0〜1)がこの逆数を超える雲の中心は削らない(大きいほど縁だけを削る)")] public float erosionEdge = 2f;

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

    [Header("焼き込み")]
    [Tooltip("焼き込んだ雲マップ(このアセットのサブアセット、雲マップと同じ大きさ・ミップ付き)。R: 値・G: 値の 2 乗・A: 値。ミップで平均されるので、読んだ範囲の値のばらつき √(G - R²) がわかる。インスペクタの右上のメニュー「雲マップを焼き込む」で作る")]
    public Texture2D bakedMap;

    //焼き込んだときの値(焼き込みが今の雲マップと揃っているかの確認用)
    [SerializeField, HideInInspector] private Texture2D baked_map;
    [SerializeField, HideInInspector] private string baked_hash;
    [SerializeField, HideInInspector] private int baked_version;

    //焼き込みの形式の版(形式を変えたら上げる。2 で異方性フィルタを有効にした)
    private const int BAKE_VERSION = 2;
    //焼き込んだ雲マップの異方性フィルタの段数(StECloud は浅い角度で画面の縦方向に引き伸ばされた範囲を tex2Dgrad で読む。
    //1 だと縦の長さに合わせて横方向も同じだけぼける)。品質設定の Anisotropic Textures が Disabled だと効かない
    private const int BAKE_ANISO_LEVEL = 16;

#if UNITY_EDITOR
    /// <summary>焼き込んだ雲マップが今の雲マップ・焼き込みの形式と揃っているか</summary>
    public bool IsMapBakeUpToDate()
    {
        return bakedMap != null && map != null
            && baked_version == BAKE_VERSION
            && baked_map == map
            && baked_hash == map.imageContentsHash.ToString();
    }

    [ContextMenu("雲マップを焼き込む")]
    public void BakeMap()
    {
        if (map == null)
        {
            Debug.LogError("StE_CloudAsset: 雲マップを設定してください (" + name + ")");
            return;
        }
        string path = AssetDatabase.GetAssetPath(this);
        if (string.IsNullOrEmpty(path))
        {
            Debug.LogError("StE_CloudAsset: アセットとして保存してから焼き込んでください (" + name + ")");
            return;
        }

        //雲マップの A を読む(読み込み不可のテクスチャも読めるよう、RenderTexture に描いてから読む。A は sRGB の変換を受けない)
        int w = map.width;
        int h = map.height;
        RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        RenderTexture prev = RenderTexture.active;
        Graphics.Blit(map, rt);
        RenderTexture.active = rt;
        Texture2D tmp = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
        tmp.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tmp.Apply(false, false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        Color[] src = tmp.GetPixels();
        DestroyImmediate(tmp);

        Color[] pixels = new Color[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            float m = Mathf.Clamp01(src[i].a);
            pixels[i] = new Color(m, m * m, 0f, m);
        }

        Undo.RecordObject(this, "Bake Cloud Map");

        //ミップは Apply が 2×2 の平均で作る(値と値の 2 乗をそれぞれ平均するので、ミップで読んだ範囲の平均と 2 乗の平均になる)
        Texture2D tex = new Texture2D(w, h, TextureFormat.RGBAHalf, true, true);
        tex.name = name + "_BakedMap";
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Trilinear;
        tex.anisoLevel = BAKE_ANISO_LEVEL;
        tex.SetPixels(pixels);
        tex.Apply(true, false);

        if (bakedMap != null && AssetDatabase.GetAssetPath(bakedMap) == path)
        {
            EditorUtility.CopySerialized(tex, bakedMap); //参照を保つため上書きする
            DestroyImmediate(tex);
            EditorUtility.SetDirty(bakedMap);
        }
        else
        {
            AssetDatabase.AddObjectToAsset(tex, this);
            bakedMap = tex;
        }

        baked_map = map;
        baked_hash = map.imageContentsHash.ToString();
        baked_version = BAKE_VERSION;

        EditorUtility.SetDirty(this);
        AssetDatabase.SaveAssets();
        AssetDatabase.ImportAsset(path);
        Debug.Log("StE_CloudAsset: 雲マップを焼き込みました (" + name + ", " + w + " × " + h + ")");
    }
#endif
}
