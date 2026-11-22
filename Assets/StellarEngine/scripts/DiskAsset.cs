using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// 塵円盤(惑星の環・星周円盤・降着円盤など)の定義。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// StarSystemAsset の diskDatas で中心天体に紐付け、Importer が円盤のオブジェクトを作って StarSystemManager の *_disk 配列に書き込む。
/// 描画は StEDisk.shader。LUT1 はそのまま実行時にも使い(鉛直方向の分布)、LUT1・LUT2 から焼き込んだ LUT(bakedLUT)を 2D 描画などに使う。
/// 焼き込みはインスペクタの右上のメニュー「LUT を焼き込む」。焼き込んだ LUT はこの Asset のサブアセットとして保存する
/// </summary>
[CreateAssetMenu(fileName = "Disk", menuName = "StellarEngine/Disk")]
public class DiskAsset : ScriptableObject
{
    [Header("LUT")]
    [Tooltip("LUT1(円盤の光学的・物理的パラメータ)。U: 左が外側・右が内側。V: 下が中心面、上端が V 軸 1 の高さ(円盤は中心面に対して面対称)。A: 光学的厚さの密度(A > 0 の画素が円盤のある所)。RGB: アルベド(色)。Wrap Mode は Clamp を推奨")]
    public Texture2D lut1;
    [Tooltip("LUT2(円盤の拡張パラメータ。1 行でよい。複数行なら中央の行を使う)。U は LUT1 と同じ。R: 温度(最低温度〜最高温度)。G: 材質 A の係数。B: 材質 B の係数(G・B は割合として正規化する)。sRGB を OFF にして取り込む")]
    public Texture2D lut2;

    [Header("形")]
    [Tooltip("内側半径(km)")] public double innerRadius = 74500; //km
    [Tooltip("外側半径(km)")] public double outerRadius = 140220; //km
    [Tooltip("V 軸 1 に当たる厚さ(km)。上下を合わせた全体の厚さで、中心面からの高さはその半分。実行時は外側半径の 1e-4 倍を下限にする(光学的厚さは変わらない)")] public double thickness = 100; //km
    [Tooltip("光学的厚さの倍率。A = 1 で V 軸の全体を埋めた柱の、鉛直方向の光学的厚さ(上下の合計)")] public float opticalDepthScale = 1f;

    [Header("色・温度")]
    [ColorUsage(false, true), Tooltip("円盤の明るさ(散乱光・熱放射・輝線の合計)に掛ける色")] public Color tint = Color.white;
    [Tooltip("円盤の最低温度(K)。LUT2 の R = 0")] public float temperatureMin = 50f; //K
    [Tooltip("円盤の最高温度(K)。LUT2 の R = 1")] public float temperatureMax = 150f; //K

    [Header("材質(LUT2 の G・B の割合で混ぜる)")]
    [Tooltip("材質 A(LUT2 の G)。未設定なら白・等方散乱・発光なし・昇華しない材質として扱う")] public DiskMaterialAsset materialA;
    [Tooltip("材質 B(LUT2 の B)。未設定なら白・等方散乱・発光なし・昇華しない材質として扱う")] public DiskMaterialAsset materialB;

    [Header("焼き込み")]
    [Range(16, 1024), Tooltip("焼き込む LUT の幅(U の分割数)")] public int bakedWidth = 256;
    [Tooltip("焼き込んだ LUT(このアセットのサブアセット、幅 × (2 + 64) 行)。1 行目: RGB 柱のアルベド(密度で重み付けした平均)・A 柱の光学的厚さ(倍率を掛ける前)。2 行目: R 温度(0〜1)・G 材質 A の割合・B 材質 B の割合・A 円盤の上端の高さ(V)。3 行目以降: R 鉛直方向の累積(A を中心面から V まで積分した値。V = 0〜1 を 64 行で等間隔。V = 1 で 1 行目の A と同じ)")]
    public Texture2D bakedLUT;

    //焼き込んだときの値(LUT が今の値と揃っているかの確認用)
    [SerializeField, HideInInspector] private Texture2D baked_lut1, baked_lut2;
    [SerializeField, HideInInspector] private string baked_hash1, baked_hash2;
    [SerializeField, HideInInspector] private int baked_width;
    [SerializeField, HideInInspector] private int baked_version;

    //焼き込みの形式の版(形式を変えたら上げる。古い版の LUT は焼き直しを促す)
    //2: 鉛直方向の累積の行を追加
    private const int BAKE_VERSION = 2;
    //鉛直方向の累積(A を中心面から V まで積分した値)の行数(V = 0〜1 を等間隔)
    private const int CUM_ROWS = 64;

#if UNITY_EDITOR
    /// <summary>LUT が今の LUT1・LUT2・幅・焼き込みの形式で焼き込まれているか</summary>
    public bool IsLUTUpToDate()
    {
        return bakedLUT != null
            && baked_version == BAKE_VERSION
            && baked_lut1 == lut1 && baked_lut2 == lut2
            && baked_width == bakedWidth
            && baked_hash1 == HashOf(lut1) && baked_hash2 == HashOf(lut2);
    }

    private static string HashOf(Texture2D tex)
    {
        return tex != null ? tex.imageContentsHash.ToString() : "";
    }

    [ContextMenu("LUT を焼き込む")]
    public void BakeLUT()
    {
        if (lut1 == null)
        {
            Debug.LogError("StE_DiskAsset: LUT1 を設定してください (" + name + ")");
            return;
        }
        string path = AssetDatabase.GetAssetPath(this);
        if (string.IsNullOrEmpty(path))
        {
            Debug.LogError("StE_DiskAsset: アセットとして保存してから焼き込んでください (" + name + ")");
            return;
        }

        //LUT1: 列(U)ごとに鉛直方向の分布をまとめる
        int w1 = lut1.width, h1 = lut1.height;
        Color[] p1 = ReadLinear(lut1, w1, h1);
        float[] colTau = new float[w1];
        float[] colTop = new float[w1];
        Color[] colAlb = new Color[w1];
        float[][] colCum = new float[CUM_ROWS][];
        for (int k = 0; k < CUM_ROWS; k++) { colCum[k] = new float[w1]; }
        float[] cum = new float[h1 + 1];
        for (int x = 0; x < w1; x++)
        {
            float sumA = 0f, top = 0f;
            float r = 0f, g = 0f, b = 0f;
            cum[0] = 0f;
            for (int y = 0; y < h1; y++)
            {
                Color c = p1[y * w1 + x];
                float aPos = Mathf.Max(c.a, 0f);
                cum[y + 1] = cum[y] + aPos / h1; //行の下端から上端まで A を積分した値(V の単位)
                if (c.a > 0f)
                {
                    sumA += c.a;
                    r += c.r * c.a; g += c.g * c.a; b += c.b * c.a;
                    top = (y + 1f) / h1;
                }
            }
            //累積を V = k / (CUM_ROWS - 1) で読む(行の中では A が一様なので直線で補間する)
            for (int k = 0; k < CUM_ROWS; k++)
            {
                float f = (float)k / (CUM_ROWS - 1) * h1;
                int j = Mathf.Min(Mathf.FloorToInt(f), h1 - 1);
                colCum[k][x] = Mathf.Lerp(cum[j], cum[j + 1], f - j);
            }
            //柱の光学的厚さ(倍率を掛ける前) = V 方向の A の平均(A = 1 で全体を埋めると 1)
            colTau[x] = sumA / h1;
            colAlb[x] = sumA > 0f ? new Color(r / sumA, g / sumA, b / sumA, 1f) : Color.white;
            colTop[x] = top;
        }

        //LUT2: 中央の行を使う(データなので sRGB なら元の値に戻す)
        int w2 = 1;
        Color[] row2 = null;
        if (lut2 != null)
        {
            w2 = lut2.width;
            int h2 = lut2.height;
            Color[] p2 = ReadLinear(lut2, w2, h2);
            row2 = new Color[w2];
            int midY = h2 / 2;
            bool isSRGB = IsSRGB(lut2);
            if (isSRGB) { Debug.LogWarning("StE_DiskAsset: LUT2 が sRGB で取り込まれています。値を戻して使いますが、テクスチャの設定で sRGB を OFF にしてください (" + name + ")"); }
            for (int x = 0; x < w2; x++)
            {
                Color c = p2[midY * w2 + x];
                if (isSRGB) { c = new Color(Mathf.LinearToGammaSpace(c.r), Mathf.LinearToGammaSpace(c.g), Mathf.LinearToGammaSpace(c.b), c.a); }
                row2[x] = c;
            }
        }

        int width = Mathf.Clamp(bakedWidth, 16, 1024);
        int height = 2 + CUM_ROWS;
        Color[] pixels = new Color[width * height];
        for (int x = 0; x < width; x++)
        {
            float u = (x + 0.5f) / width;
            float tau = SampleRow(colTau, u);
            float top = SampleRow(colTop, u);
            Color alb = SampleRow(colAlb, u);
            pixels[x] = new Color(alb.r, alb.g, alb.b, tau);

            Color ext = row2 != null ? SampleRow(row2, u) : Color.clear;
            float wa = Mathf.Max(ext.g, 0f), wb = Mathf.Max(ext.b, 0f);
            float s = wa + wb;
            pixels[width + x] = new Color(Mathf.Clamp01(ext.r), s > 0f ? wa / s : 0f, s > 0f ? wb / s : 0f, top);

            for (int k = 0; k < CUM_ROWS; k++)
            {
                pixels[(2 + k) * width + x] = new Color(SampleRow(colCum[k], u), 0f, 0f, 0f);
            }
        }

        Undo.RecordObject(this, "Bake Disk LUT");

        Texture2D tex = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
        tex.name = name + "_BakedLUT";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;
        tex.SetPixels(pixels);
        tex.Apply(false, false);

        if (bakedLUT != null && AssetDatabase.GetAssetPath(bakedLUT) == path)
        {
            EditorUtility.CopySerialized(tex, bakedLUT); //参照を保つため上書きする
            DestroyImmediate(tex);
            EditorUtility.SetDirty(bakedLUT);
        }
        else
        {
            AssetDatabase.AddObjectToAsset(tex, this);
            bakedLUT = tex;
        }

        baked_lut1 = lut1;
        baked_lut2 = lut2;
        baked_hash1 = HashOf(lut1);
        baked_hash2 = HashOf(lut2);
        baked_width = bakedWidth;
        baked_version = BAKE_VERSION;

        EditorUtility.SetDirty(this);
        AssetDatabase.SaveAssets();
        AssetDatabase.ImportAsset(path);
        Debug.Log("StE_DiskAsset: LUT を焼き込みました (" + name + ", 幅 " + width + ")");
    }

    //テクスチャを線形の値で読む(読み込み不可のテクスチャも読めるよう、RenderTexture に描いてから読む。sRGB の色は線形に変換される)
    private static Color[] ReadLinear(Texture2D src, int w, int h)
    {
        RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        RenderTexture prev = RenderTexture.active;
        Graphics.Blit(src, rt);
        RenderTexture.active = rt;
        Texture2D tmp = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
        tmp.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tmp.Apply(false, false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        Color[] px = tmp.GetPixels();
        DestroyImmediate(tmp);
        return px;
    }

    private static bool IsSRGB(Texture2D tex)
    {
        TextureImporter imp = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(tex)) as TextureImporter;
        return imp != null && imp.sRGBTexture;
    }

    //1 行の値を u(0〜1、画素の中心で値が一致)で線形補間する
    private static float SampleRow(float[] row, float u)
    {
        float fx = Mathf.Clamp(u * row.Length - 0.5f, 0f, row.Length - 1);
        int x0 = Mathf.FloorToInt(fx);
        int x1 = Mathf.Min(x0 + 1, row.Length - 1);
        return Mathf.Lerp(row[x0], row[x1], fx - x0);
    }

    private static Color SampleRow(Color[] row, float u)
    {
        float fx = Mathf.Clamp(u * row.Length - 0.5f, 0f, row.Length - 1);
        int x0 = Mathf.FloorToInt(fx);
        int x1 = Mathf.Min(x0 + 1, row.Length - 1);
        return Color.Lerp(row[x0], row[x1], fx - x0);
    }
#endif
}
