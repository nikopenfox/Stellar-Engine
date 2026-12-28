using UnityEditor;
using UnityEngine;

/// <summary>
/// ブルーノイズのテクスチャ(64×64、R に 0〜1 の順位)を void-and-cluster 法(Ulichney 1993)で作り、アセットとして保存する。
/// 雲(StECloud)のレイマーチングの区切りを画素ごとにずらし、等比の区切りが作る縞を、目立たない細かいノイズにならすのに使う
/// (StarSystemManager の cloudBlueNoise に設定する)。
/// ・エネルギー：点の周りのガウス(σ = SIGMA 画素、上下左右につながる)の和。密集した所ほど大きい
/// ・① 乱数で約 1 割の点を置き、最も密集した点を最も空いた所へ移すことを、動かなくなるまで繰り返す
/// ・② 初めの点を、最も密集した点から順に取り除き、順位を大きい方から付ける
/// ・③ 初めの点の数から、最も空いた所に順に点を足し、順位を小さい方から付ける(すべて埋まるまで)
/// 値は (順位 + 0.5) / 画素数。リニア・ポイントフィルタ・ミップなし・繰り返し(RHalf)
/// </summary>
public static class BlueNoiseGenerator
{
    private const int SIZE = 64;
    private const float SIGMA = 1.5f; //ガウスの幅(画素)
    private const float INITIAL_RATIO = 0.1f; //初めに置く点の割合
    private const int SEED = 12345;
    private const string ASSET_PATH = "Assets/StellarEngine/sky/Cloud/BlueNoise64.asset";

    [MenuItem("StellarEngine/Generate Blue Noise")]
    public static void Generate()
    {
        int n = SIZE * SIZE;
        float[] kernel = BuildKernel();
        bool[] isOn = new bool[n];
        float[] energy = new float[n];
        int[] rank = new int[n];

        //① 初めの点(乱数)と、密集した点を空いた所へ移す
        System.Random rng = new System.Random(SEED);
        int initCount = Mathf.Max(1, Mathf.RoundToInt(n * INITIAL_RATIO));
        int placed = 0;
        while (placed < initCount)
        {
            int i = rng.Next(n);
            if (isOn[i]) { continue; }
            isOn[i] = true;
            AddEnergy(energy, kernel, i, 1f);
            placed++;
        }
        for (int iter = 0; iter < n * 4; iter++)
        {
            int cluster = FindExtreme(energy, isOn, true, true);
            isOn[cluster] = false;
            AddEnergy(energy, kernel, cluster, -1f);
            int voidIdx = FindExtreme(energy, isOn, false, false);
            isOn[voidIdx] = true;
            AddEnergy(energy, kernel, voidIdx, 1f);
            if (voidIdx == cluster) { break; } //取り除いた所がそのまま最も空いた所なら、もう動かない
            if (iter % 256 == 0 && EditorUtility.DisplayCancelableProgressBar("Blue Noise", "初めの点をならしています", (float)iter / (n * 4)))
            {
                EditorUtility.ClearProgressBar();
                return;
            }
        }

        //② 初めの点に、密集した点から順に大きい方の順位を付ける(作業用の写しで取り除く)
        bool[] work = (bool[])isOn.Clone();
        float[] workEnergy = (float[])energy.Clone();
        for (int r = initCount - 1; r >= 0; r--)
        {
            int cluster = FindExtreme(workEnergy, work, true, true);
            work[cluster] = false;
            AddEnergy(workEnergy, kernel, cluster, -1f);
            rank[cluster] = r;
        }

        //③ 空いた所に順に点を足し、小さい方から順位を付ける
        for (int r = initCount; r < n; r++)
        {
            int voidIdx = FindExtreme(energy, isOn, false, false);
            isOn[voidIdx] = true;
            AddEnergy(energy, kernel, voidIdx, 1f);
            rank[voidIdx] = r;
            if (r % 128 == 0 && EditorUtility.DisplayCancelableProgressBar("Blue Noise", "順位を付けています", (float)r / n))
            {
                EditorUtility.ClearProgressBar();
                return;
            }
        }
        EditorUtility.ClearProgressBar();

        //テクスチャにして保存する(既にあれば中身を書き換えて参照を保つ)
        Texture2D tex = new Texture2D(SIZE, SIZE, TextureFormat.RHalf, false, true);
        tex.name = "BlueNoise64";
        tex.filterMode = FilterMode.Point;
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.anisoLevel = 0;
        Color[] pixels = new Color[n];
        for (int i = 0; i < n; i++)
        {
            float v = (rank[i] + 0.5f) / n;
            pixels[i] = new Color(v, v, v, 1f);
        }
        tex.SetPixels(pixels);
        tex.Apply(false, false);

        Texture2D existing = AssetDatabase.LoadAssetAtPath<Texture2D>(ASSET_PATH);
        if (existing != null)
        {
            EditorUtility.CopySerialized(tex, existing);
            Object.DestroyImmediate(tex);
            EditorUtility.SetDirty(existing);
            tex = existing;
        }
        else
        {
            AssetDatabase.CreateAsset(tex, ASSET_PATH);
        }
        AssetDatabase.SaveAssets();
        EditorGUIUtility.PingObject(tex);
        Debug.Log("StE_BlueNoise: " + ASSET_PATH + " を作りました。StarSystemManager の cloudBlueNoise に設定してください");
    }

    //上下左右につながるガウス(距離は折り返した最短の差)
    private static float[] BuildKernel()
    {
        float[] k = new float[SIZE * SIZE];
        float inv = 1f / (2f * SIGMA * SIGMA);
        for (int y = 0; y < SIZE; y++)
        {
            int dy = Mathf.Min(y, SIZE - y);
            for (int x = 0; x < SIZE; x++)
            {
                int dx = Mathf.Min(x, SIZE - x);
                k[y * SIZE + x] = Mathf.Exp(-(dx * dx + dy * dy) * inv);
            }
        }
        return k;
    }

    //点 i のガウスを sign 倍してエネルギーに足す
    private static void AddEnergy(float[] energy, float[] kernel, int i, float sign)
    {
        int cx = i % SIZE;
        int cy = i / SIZE;
        for (int y = 0; y < SIZE; y++)
        {
            int ky = (y - cy + SIZE) % SIZE;
            for (int x = 0; x < SIZE; x++)
            {
                int kx = (x - cx + SIZE) % SIZE;
                energy[y * SIZE + x] += sign * kernel[ky * SIZE + kx];
            }
        }
    }

    //点のある(isOnValue)画素の中で、エネルギーが最大(isMax)または最小の画素
    private static int FindExtreme(float[] energy, bool[] isOn, bool isOnValue, bool isMax)
    {
        int best = -1;
        float bestE = isMax ? float.MinValue : float.MaxValue;
        for (int i = 0; i < energy.Length; i++)
        {
            if (isOn[i] != isOnValue) { continue; }
            float e = energy[i];
            if (isMax ? e > bestE : e < bestE) { bestE = e; best = i; }
        }
        return best;
    }
}
