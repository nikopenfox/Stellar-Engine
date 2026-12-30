using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>塵円盤 1 つ分(エディタ専用。ランタイムでは参照しない)</summary>
[CreateAssetMenu(fileName = "Disk", menuName = "StellarEngine/Disk")]
public class DiskAsset : ScriptableObject
{
    [Header("LUT")]
    [Tooltip("形式は docs/disk.md・Wrap Mode は Clamp")]
    public Texture2D lut1;
    [Tooltip("形式は docs/disk.md・sRGB は OFF")]
    public Texture2D lut2;

    [Header("形")]
    [Tooltip("km")] public double innerRadius = 74500; //km
    [Tooltip("km")] public double outerRadius = 140220; //km
    [Tooltip("km・V 軸 1 に当たる上下を合わせた厚さ")] public double thickness = 100; //km
    [Tooltip("A = 1 で V の全体を埋めた柱の鉛直の τ")] public float opticalDepthScale = 1f;

    [Header("色・温度")]
    [ColorUsage(false, true), Tooltip("散乱光・熱放射・輝線に掛ける色")] public Color tint = Color.white;
    [Tooltip("K・LUT2 の R = 0")] public float temperatureMin = 50f; //K
    [Tooltip("K・LUT2 の R = 1")] public float temperatureMax = 150f; //K

    [Header("材質(LUT2 の G・B の割合で混ぜる)")]
    [Tooltip("LUT2 の G・未設定なら白い等方散乱の材質")] public DiskMaterialAsset materialA;
    [Tooltip("LUT2 の B・未設定なら白い等方散乱の材質")] public DiskMaterialAsset materialB;

    [Header("焼き込み")]
    [Range(16, 1024), Tooltip("U の分割数")] public int bakedWidth = 256;
    [Tooltip("右上のメニュー「LUT を焼き込む」で作る")]
    public Texture2D bakedLUT;

    //焼き込んだときの値(LUT が今の値と揃っているかの確認用)
    [SerializeField, HideInInspector] private Texture2D baked_lut1, baked_lut2;
    [SerializeField, HideInInspector] private string baked_hash1, baked_hash2;
    [SerializeField, HideInInspector] private int baked_width;
    [SerializeField, HideInInspector] private int baked_version;

    //焼き込みの形式を変えたら上げる(古い版の LUT は焼き直しを促される)
    private const int BAKE_VERSION = 2;
    //詳細: docs/disk.md 焼き込んだ LUT の形式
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
                cum[y + 1] = cum[y] + aPos / h1; //V の単位
                if (c.a > 0f)
                {
                    sumA += c.a;
                    r += c.r * c.a; g += c.g * c.a; b += c.b * c.a;
                    top = (y + 1f) / h1;
                }
            }
            //行の中では A が一様なので直線で補間する
            for (int k = 0; k < CUM_ROWS; k++)
            {
                float f = (float)k / (CUM_ROWS - 1) * h1;
                int j = Mathf.Min(Mathf.FloorToInt(f), h1 - 1);
                colCum[k][x] = Mathf.Lerp(cum[j], cum[j + 1], f - j);
            }
            //倍率を掛ける前(A = 1 で全体を埋めると 1)
            colTau[x] = sumA / h1;
            colAlb[x] = sumA > 0f ? new Color(r / sumA, g / sumA, b / sumA, 1f) : Color.white;
            colTop[x] = top;
        }

        //LUT2 はデータなので sRGB なら元の値に戻す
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
            EditorUtility.CopySerialized(tex, bakedLUT); //参照を保つため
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

    //読み込み不可のテクスチャも読めるよう RenderTexture を通す(sRGB の色は線形になる)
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

    //u は 0〜1・画素の中心で値が一致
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
