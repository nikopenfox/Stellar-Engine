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

    [Header("縁の侵食(3D ノイズ)")]
    [Tooltip("縁を削る 3D ノイズ(StarSystemManager の cloudDetailNoise)の 1 タイルの大きさ(km。水平・鉛直とも)。マップ 1 枚の大きさを割り切れる数に丸める。0 で使わない")] public float detailNoiseSize = 1f; //km
    [Range(0f, 1f), Tooltip("3D ノイズで削る強さ(雲マップの値から引く量。ノイズの値 × この値 × 縁の重み)。削るだけなので、晴れた所に雲は生まれない")] public float detailStrength = 0.5f;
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
    [Tooltip("焼き込んだ雲マップ(このアセットのサブアセット、雲マップと同じ大きさ・ミップ付き)。R: 雲頂のフラクタルノイズ・G: 値の 2 乗・B: 値の最大(ミップは 2×2 の最大を周りの 3×3 に広げたもの。晴れた区間を飛ばすのに使う)・A: 値。R・G・A はミップで平均されるので、読んだ範囲の値のばらつき √(G - A²) がわかる。インスペクタの右上のメニュー「雲マップを焼き込む」で作る")]
    public Texture2D bakedMap;

    //焼き込んだときの値(焼き込みが今の雲マップと揃っているかの確認用)
    [SerializeField, HideInInspector] private Texture2D baked_map;
    [SerializeField, HideInInspector] private string baked_hash;
    [SerializeField, HideInInspector] private int baked_version;
    [SerializeField, HideInInspector] private float baked_tileSize;
    [SerializeField, HideInInspector] private float baked_noiseSize;

    //焼き込みの形式の版(形式を変えたら上げる。2 で異方性フィルタを有効にした。3 で R を雲頂のフラクタルノイズ・B を値の最大にした)
    private const int BAKE_VERSION = 3;
    private const int NOISE_OCTAVES = 4; //雲頂のフラクタルノイズのオクターブ数(StECloud.shader の CLOUD_NOISE_OCTAVES と揃える)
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
            && baked_hash == map.imageContentsHash.ToString()
            && Mathf.Approximately(baked_tileSize, tileSize)
            && Mathf.Approximately(baked_noiseSize, topNoiseSize);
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

        //ミップ 0：R 雲頂のフラクタルノイズ・G 値の 2 乗・A 値・最大(B は周りの 3×3 に広げてから書く)
        int n0 = w * h;
        float[] lr = new float[n0], lg = new float[n0], la = new float[n0], lmax = new float[n0];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float m = Mathf.Clamp01(src[i].a);
                lr[i] = CloudFbm((x + 0.5f) / w, (y + 0.5f) / h, Mathf.Max(w, h));
                lg[i] = m * m;
                la[i] = m;
                lmax[i] = m;
            }
        }

        Undo.RecordObject(this, "Bake Cloud Map");

        //ミップは自分で作る：R・G・A は 2×2 の平均(ミップで読んだ範囲の平均と 2 乗の平均になる)、B は 2×2 の最大を周りの 3×3 に広げたもの
        //(広げておくと、テクセルの中の点をバイリニアで読んでも、その点の周り半テクセルの範囲の最大以上の値になる)
        Texture2D tex = new Texture2D(w, h, TextureFormat.RGBAHalf, true, true);
        tex.name = name + "_BakedMap";
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Trilinear;
        tex.anisoLevel = BAKE_ANISO_LEVEL;
        int lw = w, lh = h;
        for (int mip = 0; mip < tex.mipmapCount; mip++)
        {
            Color[] cols = new Color[lw * lh];
            for (int y = 0; y < lh; y++)
            {
                for (int x = 0; x < lw; x++)
                {
                    float mx = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int sx = (x + dx + lw) % lw, sy = (y + dy + lh) % lh;
                            mx = Mathf.Max(mx, lmax[sy * lw + sx]);
                        }
                    }
                    int i = y * lw + x;
                    cols[i] = new Color(lr[i], lg[i], mx, la[i]);
                }
            }
            tex.SetPixels(cols, mip);
            if (lw == 1 && lh == 1) { break; }
            int nw = Mathf.Max(lw / 2, 1), nh = Mathf.Max(lh / 2, 1);
            float[] nr = new float[nw * nh], ng = new float[nw * nh], na = new float[nw * nh], nmax = new float[nw * nh];
            for (int y = 0; y < nh; y++)
            {
                for (int x = 0; x < nw; x++)
                {
                    float sr = 0f, sg = 0f, sa = 0f, smax = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        int sx = Mathf.Min(2 * x + (k & 1), lw - 1), sy = Mathf.Min(2 * y + (k >> 1), lh - 1);
                        int j = sy * lw + sx;
                        sr += lr[j]; sg += lg[j]; sa += la[j]; smax = Mathf.Max(smax, lmax[j]);
                    }
                    int i = y * nw + x;
                    nr[i] = sr * 0.25f; ng[i] = sg * 0.25f; na[i] = sa * 0.25f; nmax[i] = smax;
                }
            }
            lr = nr; lg = ng; la = na; lmax = nmax;
            lw = nw; lh = nh;
        }
        tex.Apply(false, false);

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
        baked_tileSize = tileSize;
        baked_noiseSize = topNoiseSize;

        EditorUtility.SetDirty(this);
        AssetDatabase.SaveAssets();
        AssetDatabase.ImportAsset(path);
        Debug.Log("StE_CloudAsset: 雲マップを焼き込みました (" + name + ", " + w + " × " + h + ")");
    }

    //雲頂のフラクタルノイズ(StECloud.shader の CloudFbm と同じ式。uv は雲マップの UV、texSize は雲マップの大きさ)。
    //最も粗いオクターブはマップ 1 枚を round(マップの大きさ / ノイズの大きさ) 個の格子に分け、格子がテクセルより細かいオクターブは平均の 0.5 に寄せる
    private float CloudFbm(float u, float v, int texSize)
    {
        float period = Mathf.Max(Mathf.Round(Mathf.Max(tileSize, 1e-3f) / Mathf.Max(topNoiseSize, 1e-3f)), 1f);
        float x = u * period, y = v * period;
        float sum = 0f, amp = 0.5f, ampSum = 0f;
        for (int o = 0; o < NOISE_OCTAVES; o++)
        {
            float wgt = Mathf.Clamp01(Mathf.Log(Mathf.Max(texSize / period, 1e-3f), 2f));
            sum += amp * Mathf.Lerp(0.5f, CloudValueNoise(x, y, period), wgt);
            ampSum += amp;
            x *= 2f; y *= 2f; period *= 2f; amp *= 0.5f;
        }
        return sum / ampSum;
    }

    private static float CloudValueNoise(float x, float y, float period)
    {
        float ix = Mathf.Floor(x), iy = Mathf.Floor(y);
        float fx = x - ix, fy = y - iy;
        float ux = fx * fx * (3f - 2f * fx), uy = fy * fy * (3f - 2f * fy);
        float x0 = ix - period * Mathf.Floor(ix / period), y0 = iy - period * Mathf.Floor(iy / period);
        float x1 = x0 + 1f, y1 = y0 + 1f;
        x1 -= period * Mathf.Floor(x1 / period);
        y1 -= period * Mathf.Floor(y1 / period);
        float v00 = CloudHash((uint)x0, (uint)y0), v10 = CloudHash((uint)x1, (uint)y0);
        float v01 = CloudHash((uint)x0, (uint)y1), v11 = CloudHash((uint)x1, (uint)y1);
        return Mathf.Lerp(Mathf.Lerp(v00, v10, ux), Mathf.Lerp(v01, v11, ux), uy);
    }

    //整数のハッシュ(0〜1。StECloud.shader の CloudHash と同じ)
    private static float CloudHash(uint px, uint py)
    {
        unchecked
        {
            uint hh = (px * 0x8da6b343u) ^ (py * 0xd8163841u);
            hh ^= hh >> 13;
            hh *= 0x5bd1e995u;
            hh ^= hh >> 15;
            return (hh & 0x00FFFFFFu) / 16777215f;
        }
    }
#endif
}
