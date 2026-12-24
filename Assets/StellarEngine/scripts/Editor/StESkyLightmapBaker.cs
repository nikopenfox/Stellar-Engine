using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 空光ライトマップ(StE ライトベイク)。Unity 標準のライトベイクでは時間帯による空の光の色・明るさの変化を表せないため、
/// 空だけのライトマップ(SkyLM)と室内照明だけのライトマップを分けて焼き、実行時に (SkyLM / 開けた場所の空光) × 今の環境光 を足す
/// (docs/sky_lightmap_design.md)。
/// ・Off：ライトマップを使わない(マテリアルを元に戻し、ベイクしたライトマップをシーンから外して、リアルタイムの環境光を受ける状態に戻す)
/// ・Medium：昼(主星が南中)の StE の空で SkyLM を1組焼く
/// ・High：朝・昼・夕(主星が東・西で高度 twilightAltitude)の3組を焼き、実行時は主星の向きで混ぜる
/// Off・Medium・High の切り替えではベイクしない(Off でもベイク結果を残し、戻すときは付け直す)。ベイクはボタンを押したときだけ行う
/// 解像度・サンプル数などは、ベイクの間だけ Lighting Settings の複製に設定して使う(元のアセットは変えない)
/// 手順：ライトマップ UV を確かめる → 時刻を探す → 室内のライトを消し、時刻ごとに StE の空をキューブマップに写して Environment = Skybox(StEBakeSky)でベイクして EXR を出力フォルダに写す
/// → 室内のライトを戻し Environment = 黒でベイク(これが標準のライトマップ) → パッキングの一致を確認
/// → Standard のマテリアルを lightmapIndex ごとに StellarEngine/SkyLightmapStandard へ複製して割り当てる
/// </summary>
public class StESkyLightmapBaker : EditorWindow
{
    private enum BakeLevel { Off = 0, Medium = 1, High = 2 } //値は StarSystemManager.SKYLM_* と揃える

    private const string SHADER_NAME = "StellarEngine/SkyLightmapStandard";
    private const string BAKE_SKY_SHADER_NAME = "Hidden/StellarEngine/BakeSky";
    private const string DATA_NAME = "SkyLightmapBakeData.asset";
    private const int SCAN_STEPS = 144; //1日を何分割して主星の高度を調べるか
    private const int REFINE_ITER = 24; //二分法・三分探索の回数

    [SerializeField] private StarSystemManager manager;
    [SerializeField] private BakeLevel level = BakeLevel.Medium;
    [SerializeField] private float twilightAltitude = 10f; //朝・夕の主星の高度(度)
    [SerializeField] private string outputRoot = "Assets/SkyLightmaps";
    [SerializeField] private float bakeResolution = 40f; //ライトマップの解像度(texel / Unity の長さ1)
    [SerializeField] private int bakeMaxSize = 2048; //ライトマップ1枚の最大の大きさ
    [SerializeField] private int bakeEnvSamples = 1024; //空のサンプル数
    [SerializeField] private int bakeBounces = 4; //反射の回数

    private const int UV_CHECK_SIZE = 256; //UV の重なりを調べる格子の大きさ
    private const float UV_BAD_RATIO = 0.01f; //重なり・潰れの割合がこれを超えたら UV に問題があるとみなす
    private const int OPEN_SKY_SIZE = 128; //空を写すキューブマップの大きさ

    private struct Sample
    {
        public string label;
        public int slot; //0: 朝 1: 昼 2: 夕
        public long sDate;
    }

    private struct LayoutEntry
    {
        public Renderer renderer;
        public int index;
        public Vector4 scaleOffset;
    }

    [MenuItem("StellarEngine/Sky Lightmap Baker")]
    private static void Open()
    {
        GetWindow<StESkyLightmapBaker>("Sky Lightmap Baker");
    }

    private void OnGUI()
    {
        EditorGUILayout.HelpBox("空(StEAtmosphere)だけのライトマップと室内照明だけのライトマップを分けて焼き、実行時に空の光を時間に合わせて変えます。\n" +
            "Off：使わない(リアルタイムの環境光に戻す)　Medium：昼だけ　High：朝・昼・夕", MessageType.Info);

        if (manager == null) { manager = FindObjectOfType<StarSystemManager>(); }
        manager = (StarSystemManager)EditorGUILayout.ObjectField("StarSystemManager", manager, typeof(StarSystemManager), true);
        StESkyLightmapBakeData data = FindData();
        BakeLevel current = data != null ? (BakeLevel)data.mode : BakeLevel.Off;

        //切り替えだけではベイクしない。ベイク結果があれば付け直し、なければ下のボタンでベイクする
        EditorGUI.BeginChangeCheck();
        level = (BakeLevel)EditorGUILayout.EnumPopup("ライトベイク", level);
        if (EditorGUI.EndChangeCheck() && level != current && CanApply(data, level, out _)) { EditorApplication.delayCall += Apply; }
        using (new EditorGUI.DisabledScope(level != BakeLevel.High))
        {
            twilightAltitude = EditorGUILayout.Slider("朝・夕の主星の高度(°)", twilightAltitude, 0.5f, 45f);
        }
        outputRoot = EditorGUILayout.TextField("出力フォルダ", outputRoot);
        using (new EditorGUI.DisabledScope(level == BakeLevel.Off))
        {
            EditorGUILayout.LabelField("品質(ベイクの間だけ Lighting Settings より優先)", EditorStyles.boldLabel);
            bakeResolution = EditorGUILayout.Slider("解像度(texel/unit)", bakeResolution, 1f, 200f);
            bakeMaxSize = EditorGUILayout.IntPopup("最大サイズ", bakeMaxSize, new[] { "1024", "2048", "4096" }, new[] { 1024, 2048, 4096 });
            bakeEnvSamples = EditorGUILayout.IntSlider("空のサンプル数", bakeEnvSamples, 64, 8192);
            bakeBounces = EditorGUILayout.IntSlider("反射の回数", bakeBounces, 1, 10);
        }

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("今の状態", current.ToString());
        if (level != current)
        {
            if (!CanApply(data, level, out string reason)) { EditorGUILayout.HelpBox(reason, MessageType.Warning); }
            else if (GUILayout.Button(level + " に切り替え(ベイクしない)")) { EditorApplication.delayCall += Apply; }
        }

        if (level == BakeLevel.Off)
        {
            if (current == BakeLevel.Off && LightmapSettings.lightmaps.Length > 0)
            {
                EditorGUILayout.HelpBox("シーンにライトマップが残っています。ライトマップのあるオブジェクトはリアルタイムの環境光を受けません(Lighting ウィンドウで自分でベイクしたものなら残してください)", MessageType.Warning);
                if (GUILayout.Button("ライトマップをシーンから外す")) { EditorApplication.delayCall += ApplyOff; }
            }
            return;
        }

        if (data != null && CanApply(data, level, out _) && !(data.settings ?? "").EndsWith(SettingsText(), StringComparison.Ordinal)) //High の設定は「朝・夕の高度」の後に Medium と同じ項目が続く
        {
            EditorGUILayout.HelpBox("今のベイク結果は別の設定で焼いたものです。今の設定を反映するにはベイクし直してください\nベイクしたときの設定：" + data.settings, MessageType.Info);
        }
        if (GUILayout.Button("ベイク(" + level + "、時間がかかります)")) { EditorApplication.delayCall += Bake; }
    }

    private void OnEnable()
    {
        StESkyLightmapBakeData data = FindData();
        if (data != null) { level = (BakeLevel)data.mode; }
    }

    private string SettingsText()
    {
        return (level == BakeLevel.High ? "朝・夕の高度 " + twilightAltitude.ToString("F1") + "°、" : "") +
            "解像度 " + bakeResolution.ToString("F1") + "、最大サイズ " + bakeMaxSize + "、空のサンプル数 " + bakeEnvSamples + "、反射 " + bakeBounces + " 回";
    }

    //---------------- 切り替え(ベイクしない) ----------------

    private void Apply()
    {
        if (level == BakeLevel.Off) { ApplyOff(); }
        else { ApplyBaked(); }
        Repaint();
    }

    private void ApplyOff()
    {
        if (!CheckScene(out string folder)) { return; }
        SetOff(LoadOrCreateData(folder));
        AssetDatabase.SaveAssets();
        EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        Debug.Log("StE_SkyLightmap: Off にしました(ベイク結果は残してあるので、ベイクし直さずに戻せます)");
    }

    /// <summary>
    /// マテリアルを元に戻し、ライトマップをシーンから外す(ベイク結果のファイルと記録は残す)。
    /// 標準のライトマップは室内照明だけ(Environment = 黒)で、ライトマップのある Renderer はリアルタイムの環境光を受けないので、
    /// 外さないと環境光がどこからも入らない
    /// </summary>
    private void SetOff(StESkyLightmapBakeData data)
    {
        if (data.mode != (int)BakeLevel.Off) { RestoreMaterials(data); }
        data.mode = (int)BakeLevel.Off;
        EditorUtility.SetDirty(data);
        Lightmapping.lightingDataAsset = null;
        if (manager != null)
        {
            WriteManager((int)BakeLevel.Off, new Vector3[3]);
            manager.Editor_Refresh(); //環境光を設定し直す
        }
        DynamicGI.UpdateEnvironment();
    }

    /// <summary>
    /// 残してあるベイク結果(ライトマップ・SkyLM)をシーンに付け直す
    /// </summary>
    private void ApplyBaked()
    {
        if (manager == null) { Debug.LogError("StE_SkyLightmap: StarSystemManager を指定してください"); return; }
        if (!CheckScene(out string folder)) { return; }
        StESkyLightmapBakeData data = LoadOrCreateData(folder);
        if (!CanApply(data, level, out string reason)) { Debug.LogError("StE_SkyLightmap: " + reason); return; }
        Shader skyShader = Shader.Find(SHADER_NAME);
        if (skyShader == null) { Debug.LogError("StE_SkyLightmap: シェーダー " + SHADER_NAME + " が見つかりません"); return; }

        if (data.mode != (int)BakeLevel.Off) { RestoreMaterials(data); }
        Lightmapping.lightingDataAsset = data.lightingData;

        Dictionary<Renderer, int> targets = new Dictionary<Renderer, int>();
        int missing = 0;
        foreach (StESkyLightmapBakeData.RendererRecord rec in data.renderers)
        {
            Renderer r = FindRenderer(rec);
            if (r != null) { targets[r] = rec.lightmapIndex; }
            else { missing++; }
        }
        if (missing > 0) { Debug.LogWarning("StE_SkyLightmap: ベイクしたときの Renderer が " + missing + " 個見つかりません。シーンを変えた場合はベイクし直してください"); }

        Activate(data, folder, skyShader, targets);
        Debug.Log("StE_SkyLightmap: ベイクし直さずに " + level + " に切り替えました");
    }

    //ベイク結果を使う状態にする(マテリアルの割り当て・Manager への書き込み)。targets は Renderer → lightmapIndex
    private void Activate(StESkyLightmapBakeData data, string folder, Shader skyShader, Dictionary<Renderer, int> targets)
    {
        data.mode = (int)level;
        AssignMaterials(data, folder, skyShader, targets);
        EditorUtility.SetDirty(data);

        Vector3[] sunDirs = new Vector3[3];
        foreach (StESkyLightmapBakeData.SampleInfo info in data.samples) { sunDirs[SlotOf(info)] = info.sunDir; }
        WriteManager((int)level, sunDirs);

        AssetDatabase.SaveAssets();
        EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
        manager.Editor_Refresh();
    }

    /// <summary>
    /// ベイクせずに target へ切り替えられるか。High のベイク結果は昼の SkyLM を含むので Medium にも使える
    /// </summary>
    private static bool CanApply(StESkyLightmapBakeData data, BakeLevel target, out string reason)
    {
        reason = null;
        if (target == BakeLevel.Off) { return true; }
        if (data == null || data.lightingData == null || data.samples.Count == 0 || data.indoorLightmaps.Count == 0)
        {
            reason = target + " はまだベイクしていません。下のボタンでベイクしてください";
            return false;
        }

        bool[] hasSlot = new bool[3];
        foreach (StESkyLightmapBakeData.SampleInfo info in data.samples)
        {
            hasSlot[SlotOf(info)] = info.lightmaps.Count > 0 && !info.lightmaps.Contains(null);
        }
        if (!hasSlot[1] || (target == BakeLevel.High && (!hasSlot[0] || !hasSlot[2])))
        {
            reason = target + " に必要な時刻の空がベイクされていません。下のボタンでベイクしてください";
            return false;
        }

        for (int i = 0; i < data.indoorLightmaps.Count; i++)
        {
            if (data.indoorLightmaps[i] == null || i >= data.indoorHashes.Count || FileHash(data.indoorLightmaps[i]) != data.indoorHashes[i])
            {
                reason = "ベイク結果のライトマップが、別のベイクで上書きされたか消えています。下のボタンでベイクし直してください";
                return false;
            }
        }
        return true;
    }

    private static readonly Dictionary<string, KeyValuePair<DateTime, string>> hashCache = new Dictionary<string, KeyValuePair<DateTime, string>>();

    //アセットのファイルの MD5(更新日時が同じなら前回の値)
    private static string FileHash(UnityEngine.Object asset)
    {
        string path = AssetDatabase.GetAssetPath(asset);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) { return ""; }
        DateTime time = File.GetLastWriteTimeUtc(path);
        if (hashCache.TryGetValue(path, out KeyValuePair<DateTime, string> c) && c.Key == time) { return c.Value; }
        using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
        {
            string hash = BitConverter.ToString(md5.ComputeHash(File.ReadAllBytes(path)));
            hashCache[path] = new KeyValuePair<DateTime, string>(time, hash);
            return hash;
        }
    }

    //---------------- ベイク ----------------

    private void Bake()
    {
        if (manager == null) { Debug.LogError("StE_SkyLightmap: StarSystemManager を指定してください"); return; }
        if (!CheckScene(out string folder)) { return; }

        Shader skyShader = Shader.Find(SHADER_NAME);
        if (skyShader == null) { Debug.LogError("StE_SkyLightmap: シェーダー " + SHADER_NAME + " が見つかりません"); return; }

        Shader bakeSkyShader = Shader.Find(BAKE_SKY_SHADER_NAME);
        if (bakeSkyShader == null) { Debug.LogError("StE_SkyLightmap: シェーダー " + BAKE_SKY_SHADER_NAME + " が見つかりません"); return; }

        if (!Lightmapping.TryGetLightingSettings(out LightingSettings ls) || ls == null)
        {
            Debug.LogError("StE_SkyLightmap: Lighting Settings アセットがありません(Lighting ウィンドウで作成してください)");
            return;
        }
        if (!ls.bakedGI) { Debug.LogError("StE_SkyLightmap: Lighting Settings の Baked Global Illumination を ON にしてください"); return; }
        if (ls.directionalityMode != LightmapsMode.NonDirectional)
        {
            Debug.LogWarning("StE_SkyLightmap: Directional Mode は Non-Directional を推奨します(SkyLM は方向を持たないため)");
        }

        //天体のライトは Realtime のまま(ベイクに含めない)
        Light[] celestial = manager.Editor_GetLightObjs();
        HashSet<Light> celestialSet = new HashSet<Light>();
        if (celestial != null)
        {
            foreach (Light l in celestial)
            {
                if (l == null) { continue; }
                celestialSet.Add(l);
                if (l.lightmapBakeType != LightmapBakeType.Realtime)
                {
                    Debug.LogError("StE_SkyLightmap: 天体のライト " + l.name + " の Mode を Realtime にしてください", l);
                    return;
                }
            }
        }

        if (!CheckLightmapUVs()) { return; }

        StESkyLightmapBakeData data = LoadOrCreateData(folder);

        //ベイク前に元のマテリアルに戻す(前回のベイクの割り当てを外す)
        if (data.mode != (int)BakeLevel.Off) { RestoreMaterials(data); }
        data.mode = (int)BakeLevel.Off;

        //室内照明(Baked / Mixed で天体のライトでないもの)
        List<Light> indoor = new List<Light>();
        foreach (Light l in FindObjectsOfType<Light>())
        {
            if (l.enabled && !celestialSet.Contains(l) && l.lightmapBakeType != LightmapBakeType.Realtime) { indoor.Add(l); }
        }
        foreach (Light l in indoor)
        {
            if (l.shadows == LightShadows.None)
            {
                Debug.LogWarning("StE_SkyLightmap: 室内照明 " + l.name + " の Shadow Type が No Shadows なので、壁や家具で遮られずに焼かれます(Soft Shadows を推奨)", l);
            }
        }

        //空のベイクに発光を含めない(室内のベイクと二重になるため)
        List<Material> emissive = new List<Material>();
        List<MaterialGlobalIlluminationFlags> emissiveFlags = new List<MaterialGlobalIlluminationFlags>();
        foreach (Renderer r in FindObjectsOfType<Renderer>())
        {
            foreach (Material m in r.sharedMaterials)
            {
                if (m == null || emissive.Contains(m)) { continue; }
                if ((m.globalIlluminationFlags & MaterialGlobalIlluminationFlags.BakedEmissive) == 0) { continue; }
                emissive.Add(m);
                emissiveFlags.Add(m.globalIlluminationFlags);
            }
        }

        //元の設定
        long sDate0 = manager.Editor_GetSDate();
        UnityEngine.Rendering.AmbientMode ambientMode0 = RenderSettings.ambientMode;
        Color ambientLight0 = RenderSettings.ambientLight;
        float ambientIntensity0 = RenderSettings.ambientIntensity;
        Material skybox0 = RenderSettings.skybox;
        List<UnityEngine.Object> temps = new List<UnityEngine.Object>(); //ベイク用の空(終わったら破棄する)

        List<StESkyLightmapBakeData.SampleInfo> infos = new List<StESkyLightmapBakeData.SampleInfo>();
        List<LayoutEntry> layoutRef = null;
        int lightmapCount = -1;
        bool isOK = false;

        //品質の設定は複製に入れて、元の Lighting Settings は変えない
        LightingSettings bakeLs = Instantiate(ls);
        bakeLs.name = ls.name + " (StE Bake)";
        bakeLs.autoGenerate = false;
        bakeLs.lightmapResolution = bakeResolution;
        bakeLs.lightmapMaxSize = bakeMaxSize;
        bakeLs.lightmapPadding = Mathf.Max(ls.lightmapPadding, 4);
        bakeLs.environmentSampleCount = bakeEnvSamples;
        bakeLs.maxBounces = bakeBounces;
        bakeLs.minBounces = Mathf.Min(ls.minBounces, bakeBounces);

        try
        {
            Lightmapping.lightingSettings = bakeLs;
            List<Sample> samples = FindSamples();
            if (samples == null) { return; }

            //---- 空のベイク(時刻ごと) ----
            foreach (Light l in indoor) { l.enabled = false; }
            for (int i = 0; i < emissive.Count; i++) { emissive[i].globalIlluminationFlags = MaterialGlobalIlluminationFlags.EmissiveIsBlack; }
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
            RenderSettings.ambientIntensity = 1f;

            foreach (Sample s in samples)
            {
                RenderSettings.skybox = skybox0; //Manager は RenderSettings.skybox に空の値を書き込むので、StE の空に戻してから更新する
                manager.Editor_SetSDateAndRefresh(s.sDate);
                Vector3 sunDir = manager.Editor_GetMainStarDir();
                StESkyLightmapBakeData.SampleInfo info = new StESkyLightmapBakeData.SampleInfo
                {
                    label = s.label,
                    slot = s.slot,
                    sDate = s.sDate,
                    sunDir = sunDir,
                    sunAltitude = Altitude(sunDir),
                    ambient = manager.Editor_GetSkyAmbient(),
                };

                //この時刻の空を写したキューブマップを、新しいマテリアルでベイク用の空にする。
                //StE の空のマテリアルのままだと、ライトマッパーがスクリプトで変えた値を拾わず、元の時刻の空で焼いてしまう
                Cubemap skyCube = new Cubemap(OPEN_SKY_SIZE, TextureFormat.RGBAHalf, false) { name = "StE_BakeSky_" + s.slot, hideFlags = HideFlags.DontSave };
                temps.Add(skyCube);
                if (!CaptureSky(skyCube, out info.openSky)) { return; }
                Material bakeSky = new Material(bakeSkyShader) { name = skyCube.name, hideFlags = HideFlags.DontSave };
                temps.Add(bakeSky);
                bakeSky.SetTexture("_Tex", skyCube);
                RenderSettings.skybox = bakeSky;
                DynamicGI.UpdateEnvironment();

                Debug.Log("StE_SkyLightmap: " + s.label + " をベイクします(主星の高度 " + info.sunAltitude.ToString("F1") + "°、環境光 " + info.ambient + "、開けた場所の空光 " + info.openSky.ToString("F4") + ")");
                if (!Lightmapping.Bake()) { Debug.LogError("StE_SkyLightmap: " + s.label + " のベイクに失敗しました"); return; }

                if (!CheckLayout(ref layoutRef, ref lightmapCount, s.label)) { return; }
                info.lightmaps = CopyLightmaps(folder, s.label);
                if (info.lightmaps == null) { return; }
                CheckBakedSky(info);
                infos.Add(info);
            }

            //---- 室内のベイク(Environment = 黒。これが標準のライトマップになる) ----
            foreach (Light l in indoor) { l.enabled = true; }
            for (int i = 0; i < emissive.Count; i++) { emissive[i].globalIlluminationFlags = emissiveFlags[i]; }
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
            RenderSettings.ambientLight = Color.black;
            DynamicGI.UpdateEnvironment();

            Debug.Log("StE_SkyLightmap: 室内照明をベイクします(ライト " + indoor.Count + " 個)");
            if (!Lightmapping.Bake()) { Debug.LogError("StE_SkyLightmap: 室内照明のベイクに失敗しました"); return; }
            if (!CheckLayout(ref layoutRef, ref lightmapCount, "室内")) { return; }

            isOK = true;
        }
        finally
        {
            Lightmapping.lightingSettings = ls;
            DestroyImmediate(bakeLs);
            RenderSettings.skybox = skybox0;
            foreach (UnityEngine.Object o in temps) { DestroyImmediate(o); }
            foreach (Light l in indoor) { if (l != null) { l.enabled = true; } }
            for (int i = 0; i < emissive.Count; i++) { if (emissive[i] != null) { emissive[i].globalIlluminationFlags = emissiveFlags[i]; } }
            RenderSettings.ambientMode = ambientMode0;
            RenderSettings.ambientLight = ambientLight0;
            RenderSettings.ambientIntensity = ambientIntensity0;
            manager.Editor_SetSDateAndRefresh(sDate0);
            EditorUtility.ClearProgressBar();
        }
        if (!isOK)
        {
            //途中のライトマップを残さない(前のベイク結果が上書きされていなければ、切り替えで戻せる)
            SetOff(data);
            AssetDatabase.SaveAssets();
            Debug.LogWarning("StE_SkyLightmap: ベイクを中止したので Off にしました");
            return;
        }

        //---- 記録・マテリアルの割り当て ----
        data.sceneName = SceneManager.GetActiveScene().name;
        data.samples = infos;
        data.settings = SettingsText();
        data.lightingData = Lightmapping.lightingDataAsset;
        data.indoorLightmaps.Clear();
        data.indoorHashes.Clear();
        foreach (LightmapData lm in LightmapSettings.lightmaps)
        {
            data.indoorLightmaps.Add(lm.lightmapColor);
            data.indoorHashes.Add(FileHash(lm.lightmapColor));
        }

        Dictionary<Renderer, int> targets = new Dictionary<Renderer, int>();
        foreach (Renderer r in FindObjectsOfType<Renderer>())
        {
            if (r.lightmapIndex >= 0 && r.lightmapIndex < lightmapCount) { targets[r] = r.lightmapIndex; }
        }
        Activate(data, folder, skyShader, targets);
        Debug.Log("StE_SkyLightmap: ベイクが終わりました(" + level + "、ライトマップ " + lightmapCount + " 枚、出力 " + folder + ")");
    }

    //---------------- 開けた場所の空光 ----------------

    /// <summary>
    /// 今の空(RenderSettings.skybox)をキューブマップに写し(ベイク用の空に使う)、開けた場所の空光を求める。
    /// 開けた場所の空光：遮るもののない上向きの面が受ける光(線形。一様な輝度1の空なら1 = SkyLM と同じ単位)。
    /// 上半球を cos の重みで平均する。SkyLM をこれで割ると空の見え方だけになる
    /// </summary>
    private static bool CaptureSky(Cubemap cube, out Vector3 openSky)
    {
        openSky = Vector3.zero;
        GameObject go = new GameObject("StE_OpenSkyCamera") { hideFlags = HideFlags.HideAndDontSave };
        try
        {
            Camera cam = go.AddComponent<Camera>();
            cam.enabled = false;
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.cullingMask = 0; //空だけ
            cam.allowHDR = true;
            if (!cam.RenderToCubemap(cube))
            {
                Debug.LogError("StE_SkyLightmap: 空をキューブマップに描けませんでした");
                return false;
            }
            cube.filterMode = FilterMode.Bilinear;

            double r = 0, g = 0, b = 0, weight = 0;
            for (int f = 0; f < 6; f++)
            {
                CubemapFace face = (CubemapFace)f;
                if (face == CubemapFace.NegativeY) { continue; }
                Color[] px = cube.GetPixels(face);
                for (int y = 0; y < OPEN_SKY_SIZE; y++)
                {
                    for (int x = 0; x < OPEN_SKY_SIZE; x++)
                    {
                        float u = 2f * (x + 0.5f) / OPEN_SKY_SIZE - 1f;
                        float v = 1f - 2f * (y + 0.5f) / OPEN_SKY_SIZE; //1行目が面の上端(側面では空の側)
                        float up = face == CubemapFace.PositiveY ? 1f : v;
                        if (up <= 0f) { continue; }
                        float d2 = 1f + u * u + v * v;
                        double w = up / (d2 * d2); //cosθ(= up / √d2) × 立体角(∝ d2^(-3/2))
                        Color c = px[y * OPEN_SKY_SIZE + x];
                        r += c.r * w; g += c.g * w; b += c.b * w; weight += w;
                    }
                }
            }
            openSky = new Vector3((float)(r / weight), (float)(g / weight), (float)(b / weight));
        }
        finally
        {
            DestroyImmediate(go);
        }

        float max = Mathf.Max(openSky.x, Mathf.Max(openSky.y, openSky.z));
        if (!(max > 1e-6f) || float.IsInfinity(max))
        {
            Debug.LogError("StE_SkyLightmap: 空が真っ暗か、値が壊れているためベイクできません(開けた場所の空光 " + openSky.ToString("F6") + ")。大気密度などを確かめてください");
            return false;
        }
        //ほとんど光のない色の成分で割って、ノイズが増幅されないようにする
        openSky = Vector3.Max(openSky, Vector3.one * (max * 0.01f));
        return true;
    }

    /// <summary>
    /// 焼いた SkyLM の明るい所(上位 1%)と開けた場所の空光を比べ、別の空で焼かれていないか確かめる。
    /// 開けた場所の空光より大幅に明るい、または色の比が大きく違えば警告する(暗いだけなら、開けた面がないシーンとして扱う)
    /// </summary>
    private static void CheckBakedSky(StESkyLightmapBakeData.SampleInfo info)
    {
        const int SIZE = 256;
        List<Color> colors = new List<Color>();
        foreach (Texture2D tex in info.lightmaps)
        {
            if (tex == null) { continue; }
            RenderTexture rt = RenderTexture.GetTemporary(SIZE, SIZE, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            RenderTexture active0 = RenderTexture.active;
            Texture2D read = new Texture2D(SIZE, SIZE, TextureFormat.RGBAFloat, false, true);
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;
            read.ReadPixels(new Rect(0, 0, SIZE, SIZE), 0, 0);
            colors.AddRange(read.GetPixels());
            RenderTexture.active = active0;
            RenderTexture.ReleaseTemporary(rt);
            DestroyImmediate(read);
        }
        if (colors.Count == 0) { return; }
        colors.Sort((p, q) => (q.r + q.g + q.b).CompareTo(p.r + p.g + p.b));
        int n = Mathf.Max(colors.Count / 100, 1);
        Vector3 top = Vector3.zero;
        for (int i = 0; i < n; i++) { top += new Vector3(colors[i].r, colors[i].g, colors[i].b) / n; }

        Vector3 ratio = new Vector3(top.x / info.openSky.x, top.y / info.openSky.y, top.z / info.openSky.z);
        float max = Mathf.Max(ratio.x, Mathf.Max(ratio.y, ratio.z));
        float min = Mathf.Min(ratio.x, Mathf.Min(ratio.y, ratio.z));
        string log = "StE_SkyLightmap: " + info.label + " の SkyLM の明るい所 " + top.ToString("F4") + "、開けた場所の空光 " + info.openSky.ToString("F4") + "、比 " + ratio.ToString("F2");
        if (max > 1.5f || max > 2f * min) { Debug.LogWarning(log + "：大きく違うので、別の空で焼かれた可能性があります"); }
        else { Debug.Log(log); }
    }

    //---------------- ライトマップ UV ----------------

    /// <summary>
    /// ライトマップを使うメッシュの UV を調べ、問題があれば Generate Lightmap UVs を ON にするか尋ねる。中止なら false
    /// </summary>
    private static bool CheckLightmapUVs()
    {
        List<ModelImporter> importers = new List<ModelImporter>();
        HashSet<Mesh> checkedMeshes = new HashSet<Mesh>();
        string list = "";
        foreach (MeshRenderer r in FindObjectsOfType<MeshRenderer>())
        {
            if ((GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ContributeGI) == 0 || r.receiveGI != ReceiveGI.Lightmaps) { continue; }
            MeshFilter mf = r.GetComponent<MeshFilter>();
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null || !checkedMeshes.Add(mesh)) { continue; }

            string problem = FindUVProblem(mesh);
            if (problem == null) { continue; }

            ModelImporter mi = AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(mesh)) as ModelImporter;
            if (mi == null || mi.generateSecondaryUV)
            {
                Debug.LogWarning("StE_SkyLightmap: " + r.name + "(" + mesh.name + ")のライトマップ UV に問題があります：" + problem, r);
                continue;
            }
            if (!importers.Contains(mi)) { importers.Add(mi); }
            list += "・" + r.name + "：" + problem + "\n";
        }
        if (importers.Count == 0) { return true; }

        string files = "";
        foreach (ModelImporter mi in importers) { files += mi.assetPath + "\n"; }
        int answer = EditorUtility.DisplayDialogComplex("ライトマップ UV",
            "次のオブジェクトはライトマップ UV に問題があり、光が正しい場所に焼かれません。\n" + list +
            "\n次のモデルの Generate Lightmap UVs を ON にして再インポートしますか？(モデルの UV2 は作り直されます)\n" + files,
            "ON にしてベイク", "中止", "そのままベイク");
        if (answer == 1) { return false; }
        if (answer == 2)
        {
            Debug.LogWarning("StE_SkyLightmap: ライトマップ UV に問題があるままベイクします\n" + list);
            return true;
        }
        foreach (ModelImporter mi in importers)
        {
            mi.generateSecondaryUV = true;
            mi.SaveAndReimport();
            Debug.Log("StE_SkyLightmap: " + mi.assetPath + " の Generate Lightmap UVs を ON にしました");
        }
        return true;
    }

    //ライトマップに使う UV(UV2、なければ UV)の問題。0〜1 の外・潰れた三角形・重なり。なければ null
    private static string FindUVProblem(Mesh mesh)
    {
        Vector3[] verts = mesh.vertices;
        int[] tris = mesh.triangles;
        Vector2[] uv = mesh.uv2;
        if (uv == null || uv.Length != verts.Length) { uv = mesh.uv; }
        if (verts.Length == 0 || tris.Length == 0) { return null; }
        if (uv == null || uv.Length != verts.Length) { return "UV がない"; }

        byte[] cover = new byte[UV_CHECK_SIZE * UV_CHECK_SIZE];
        int covered = 0, overlapped = 0;
        double area = 0, collapsed = 0;
        for (int t = 0; t + 2 < tris.Length; t += 3)
        {
            int i0 = tris[t], i1 = tris[t + 1], i2 = tris[t + 2];
            double a3 = Vector3.Cross(verts[i1] - verts[i0], verts[i2] - verts[i0]).magnitude;
            Vector2 a = uv[i0], b = uv[i1], c = uv[i2];
            if (Mathf.Min(a.x, a.y, b.x, b.y, c.x, c.y) < -0.001f || Mathf.Max(a.x, a.y, b.x, b.y, c.x, c.y) > 1.001f) { return "UV が 0〜1 の外にある"; }
            area += a3;
            float det = (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
            if (Mathf.Abs(det) < 1e-10f) { collapsed += a3; continue; }

            //格子の中心が三角形の内側(辺の上は除く)にあるかで重なりを数える
            int x0 = Mathf.Max(Mathf.FloorToInt(Mathf.Min(a.x, b.x, c.x) * UV_CHECK_SIZE), 0);
            int x1 = Mathf.Min(Mathf.CeilToInt(Mathf.Max(a.x, b.x, c.x) * UV_CHECK_SIZE), UV_CHECK_SIZE - 1);
            int y0 = Mathf.Max(Mathf.FloorToInt(Mathf.Min(a.y, b.y, c.y) * UV_CHECK_SIZE), 0);
            int y1 = Mathf.Min(Mathf.CeilToInt(Mathf.Max(a.y, b.y, c.y) * UV_CHECK_SIZE), UV_CHECK_SIZE - 1);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float px = (x + 0.5f) / UV_CHECK_SIZE - a.x, py = (y + 0.5f) / UV_CHECK_SIZE - a.y;
                    float s = (px * (c.y - a.y) - py * (c.x - a.x)) / det;
                    float q = (py * (b.x - a.x) - px * (b.y - a.y)) / det;
                    if (s <= 1e-4f || q <= 1e-4f || s + q >= 0.9999f) { continue; }
                    int k = y * UV_CHECK_SIZE + x;
                    if (cover[k] == 0) { cover[k] = 1; covered++; }
                    else if (cover[k] == 1) { cover[k] = 2; overlapped++; }
                }
            }
        }
        if (area > 0 && collapsed / area > UV_BAD_RATIO) { return "UV が潰れている(面積の " + (100.0 * collapsed / area).ToString("F0") + "%)"; }
        if (covered > 0 && (float)overlapped / covered > UV_BAD_RATIO) { return "UV が重なっている(" + (100f * overlapped / covered).ToString("F0") + "%)"; }
        return null;
    }

    //---------------- 時刻を探す ----------------

    /// <summary>
    /// 主星の高度から、昼(南中)と朝・夕(東・西で高度 twilightAltitude)の時刻を探す。見つからなければ null
    /// </summary>
    private List<Sample> FindSamples()
    {
        List<Sample> list = new List<Sample>();
        double t0 = manager.Editor_GetSimSeconds();
        double day = GetSolarDay();

        if (day <= 0)
        {
            if (level == BakeLevel.High)
            {
                Debug.LogError("StE_SkyLightmap: 観測者の天体が自転していない(またはフリーモード・潮汐固定で主星が動かない)ため、朝・夕を決められません。Medium を使ってください");
                return null;
            }
            Debug.LogWarning("StE_SkyLightmap: 主星が日周運動しないので、今の時刻を昼としてベイクします");
            list.Add(new Sample { label = "昼", slot = 1, sDate = manager.Editor_SecondsToSDate(t0) });
            return list;
        }

        //1日を調べて南中(高度が最大)を探す
        double dt = day / SCAN_STEPS;
        int best = 0;
        float bestAlt = float.MinValue;
        for (int k = 0; k < SCAN_STEPS; k++)
        {
            if (Progress("南中を探しています", (float)k / SCAN_STEPS)) { return null; }
            float a = AltitudeAt(t0 + k * dt);
            if (a > bestAlt) { bestAlt = a; best = k; }
        }
        //三分探索で詰める
        double lo = t0 + (best - 1) * dt, hi = t0 + (best + 1) * dt;
        for (int i = 0; i < REFINE_ITER; i++)
        {
            double m1 = lo + (hi - lo) / 3, m2 = hi - (hi - lo) / 3;
            if (AltitudeAt(m1) < AltitudeAt(m2)) { lo = m1; } else { hi = m2; }
        }
        double tNoon = 0.5 * (lo + hi);
        float noonAlt = AltitudeAt(tNoon);
        if (noonAlt <= 0f)
        {
            Debug.LogError("StE_SkyLightmap: 主星が地平線の上に昇らない(極夜)ため、ベイクできません");
            return null;
        }

        Sample noon = new Sample { label = "昼", slot = 1, sDate = manager.Editor_SecondsToSDate(tNoon) };
        if (level != BakeLevel.High) { list.Add(noon); return list; }

        //南中の前後半日を調べ、朝(昇る途中)・夕(沈む途中)に高度 target を通る時刻を探す
        int half = SCAN_STEPS / 2;
        float[] alt = new float[2 * half + 1];
        float minAlt = float.MaxValue;
        for (int j = -half; j <= half; j++)
        {
            if (Progress("朝・夕を探しています", (float)(j + half) / (2 * half))) { return null; }
            alt[j + half] = j == 0 ? noonAlt : AltitudeAt(tNoon + j * dt);
            minAlt = Mathf.Min(minAlt, alt[j + half]);
        }
        float target = twilightAltitude;
        if (target >= noonAlt || target <= minAlt)
        {
            float t = 0.5f * (Mathf.Max(minAlt, 0f) + noonAlt);
            Debug.LogWarning("StE_SkyLightmap: 主星が高度 " + target + "° を通らないので、朝・夕は高度 " + t.ToString("F1") + "° にします(南中 " + noonAlt.ToString("F1") + "°、最低 " + minAlt.ToString("F1") + "°)");
            target = t;
        }

        double tMorning = double.NaN, tEvening = double.NaN;
        for (int j = 0; j > -half; j--) //南中から遡って、最初に target を下回る所
        {
            if (alt[j - 1 + half] < target && alt[j + half] >= target)
            {
                tMorning = Bisect(tNoon + (j - 1) * dt, tNoon + j * dt, target);
                break;
            }
        }
        for (int j = 0; j < half; j++) //南中から進んで、最初に target を下回る所
        {
            if (alt[j + half] >= target && alt[j + 1 + half] < target)
            {
                tEvening = Bisect(tNoon + (j + 1) * dt, tNoon + j * dt, target);
                break;
            }
        }
        if (double.IsNaN(tMorning) || double.IsNaN(tEvening))
        {
            Debug.LogError("StE_SkyLightmap: 朝・夕の時刻が見つかりませんでした");
            return null;
        }

        list.Add(new Sample { label = "朝", slot = 0, sDate = manager.Editor_SecondsToSDate(tMorning) });
        list.Add(noon);
        list.Add(new Sample { label = "夕", slot = 2, sDate = manager.Editor_SecondsToSDate(tEvening) });
        return list;
    }

    /// <summary>
    /// 太陽日(秒)= 1 / |1/自転周期 − 1/公転周期|。公転は恒星を回る祖先(衛星なら親の惑星)の周期。
    /// 自転しない・主星がほぼ動かない(潮汐固定)・フリーモードなら 0
    /// </summary>
    private double GetSolarDay()
    {
        string bodyName = manager.Editor_GetObsBodyName();
        if (string.IsNullOrEmpty(bodyName) || manager.name_planet == null || manager.rotationPeriod_planet == null) { return 0; }
        int idx = Array.IndexOf(manager.name_planet, bodyName);
        if (idx < 0 || idx >= manager.rotationPeriod_planet.Length) { return 0; }

        double p = manager.rotationPeriod_planet[idx];
        if (p == 0) { return 0; }

        //恒星を回る祖先
        int root = idx;
        if (manager.parentType_planet != null && manager.parentIndex_planet != null)
        {
            for (int k = 0; k < manager.name_planet.Length; k++)
            {
                if (root >= manager.parentType_planet.Length || manager.parentType_planet[root] != PlanetParentTypes.Planet) { break; }
                int parent = manager.parentIndex_planet[root];
                if (parent < 0 || parent >= manager.name_planet.Length) { break; }
                root = parent;
            }
        }
        double porb = manager.orbitalPeriod_planet != null && root < manager.orbitalPeriod_planet.Length ? manager.orbitalPeriod_planet[root] : 0;

        double rate = 1.0 / p - (porb > 0 ? 1.0 / porb : 0.0);
        if (Math.Abs(rate) * Math.Abs(p) < 1e-3) { return 0; } //1日が自転周期の1000倍より長い(ほぼ動かない)
        return 1.0 / Math.Abs(rate);
    }

    private float AltitudeAt(double sec)
    {
        manager.Editor_SetSDateAndRefresh(manager.Editor_SecondsToSDate(sec));
        return Altitude(manager.Editor_GetMainStarDir());
    }

    //高度が target を通る時刻を二分法で求める(tBelow で下、tAbove で上)
    private double Bisect(double tBelow, double tAbove, float target)
    {
        for (int i = 0; i < REFINE_ITER; i++)
        {
            double m = 0.5 * (tBelow + tAbove);
            if (AltitudeAt(m) < target) { tBelow = m; } else { tAbove = m; }
        }
        return 0.5 * (tBelow + tAbove);
    }

    private static float Altitude(Vector3 dir)
    {
        if (dir == Vector3.zero) { return -90f; }
        return Mathf.Asin(Mathf.Clamp(dir.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
    }

    private static bool Progress(string info, float p)
    {
        return EditorUtility.DisplayCancelableProgressBar("Sky Lightmap Baker", info, p);
    }

    //---------------- ライトマップ ----------------

    /// <summary>
    /// ライトマップの枚数と各 Renderer の lightmapIndex・lightmapScaleOffset が、最初のベイクと一致するか
    /// </summary>
    private static bool CheckLayout(ref List<LayoutEntry> layoutRef, ref int countRef, string label)
    {
        int count = LightmapSettings.lightmaps.Length;
        List<LayoutEntry> layout = new List<LayoutEntry>();
        foreach (Renderer r in FindObjectsOfType<Renderer>())
        {
            if (r.lightmapIndex < 0 || r.lightmapIndex >= 0xFFFE) { continue; }
            layout.Add(new LayoutEntry { renderer = r, index = r.lightmapIndex, scaleOffset = r.lightmapScaleOffset });
        }

        //ライトマップができていなければ止める(以前は空のまま進み、SkyLM もマテリアルも作られずにエラーも出なかった)
        if (count == 0 || layout.Count == 0)
        {
            int giStatic = 0, giLightmaps = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if ((GameObjectUtility.GetStaticEditorFlags(r.gameObject) & StaticEditorFlags.ContributeGI) == 0) { continue; }
                giStatic++;
                MeshRenderer mr = r as MeshRenderer; //receiveGI は MeshRenderer にだけある
                if (mr != null && mr.receiveGI == ReceiveGI.Lightmaps) { giLightmaps++; }
            }
            Debug.LogError("StE_SkyLightmap: " + label + " のベイクでライトマップができませんでした(ライトマップ " + count + " 枚、ライトマップを使う Renderer " + layout.Count + " 個)。\n" +
                "Static の Contribute GI が ON の Renderer：" + giStatic + " 個、そのうち Receive Global Illumination が Lightmaps のもの：" + giLightmaps + " 個。\n" +
                (giLightmaps == 0
                    ? "室内・地面などのオブジェクトの Static(Contribute GI)を ON にし、MeshRenderer の Receive Global Illumination を Lightmaps にしてください"
                    : "対象はあるのにライトマップがないので、ベイクの結果がまだ反映されていない可能性があります。Lighting ウィンドウの Generate Lighting で1回ベイクできるか確かめてください"));
            return false;
        }

        if (layoutRef == null) { layoutRef = layout; countRef = count; return true; }

        if (count != countRef || layout.Count != layoutRef.Count)
        {
            Debug.LogError("StE_SkyLightmap: " + label + " のベイクでライトマップの枚数・対象が変わりました(" + countRef + " → " + count + " 枚、" + layoutRef.Count + " → " + layout.Count + " 個)");
            return false;
        }
        Dictionary<Renderer, LayoutEntry> map = new Dictionary<Renderer, LayoutEntry>();
        foreach (LayoutEntry e in layoutRef) { map[e.renderer] = e; }
        foreach (LayoutEntry e in layout)
        {
            if (!map.TryGetValue(e.renderer, out LayoutEntry r0) || r0.index != e.index || (r0.scaleOffset - e.scaleOffset).sqrMagnitude > 1e-12f)
            {
                Debug.LogError("StE_SkyLightmap: " + label + " のベイクで " + e.renderer.name + " のライトマップの配置が変わりました", e.renderer);
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 今のライトマップ(lightmapColor の EXR)を出力フォルダに SkyLM_ラベル_番号.exr として写し、線形の HDR として読み込む
    /// </summary>
    private static List<Texture2D> CopyLightmaps(string folder, string label)
    {
        List<Texture2D> result = new List<Texture2D>();
        LightmapData[] lms = LightmapSettings.lightmaps;
        string projectRoot = Path.GetDirectoryName(Application.dataPath);
        for (int i = 0; i < lms.Length; i++)
        {
            Texture2D src = lms[i].lightmapColor;
            string srcPath = src != null ? AssetDatabase.GetAssetPath(src) : "";
            if (string.IsNullOrEmpty(srcPath))
            {
                Debug.LogError("StE_SkyLightmap: ライトマップ " + i + " のファイルが見つかりません");
                return null;
            }
            string dstPath = folder + "/SkyLM_" + LabelToAscii(label) + "_" + i + Path.GetExtension(srcPath);
            File.Copy(Path.Combine(projectRoot, srcPath), Path.Combine(projectRoot, dstPath), true);
            AssetDatabase.ImportAsset(dstPath, ImportAssetOptions.ForceUpdate);
            SetupSkyLMImporter(dstPath);
            result.Add(AssetDatabase.LoadAssetAtPath<Texture2D>(dstPath));
        }
        return result;
    }

    //SkyLM のインポート設定：線形(sRGB オフ)・HDR 圧縮(BC6H)・Mipmap あり・Clamp
    private static void SetupSkyLMImporter(string path)
    {
        TextureImporter ti = AssetImporter.GetAtPath(path) as TextureImporter;
        if (ti == null) { return; }
        ti.textureType = TextureImporterType.Default;
        ti.sRGBTexture = false;
        ti.mipmapEnabled = true;
        ti.wrapMode = TextureWrapMode.Clamp;
        ti.alphaSource = TextureImporterAlphaSource.None;
        ti.textureCompression = TextureImporterCompression.CompressedHQ;
        ti.maxTextureSize = 4096; //ベイクした大きさのまま読み込む
        TextureImporterPlatformSettings ps = ti.GetPlatformTextureSettings("Standalone");
        ps.overridden = true;
        ps.maxTextureSize = 4096;
        ps.format = TextureImporterFormat.BC6H;
        ti.SetPlatformTextureSettings(ps);
        ti.SaveAndReimport();
    }

    private static string LabelToAscii(string label)
    {
        switch (label)
        {
            case "朝": return "Morning";
            case "昼": return "Noon";
            case "夕": return "Evening";
            default: return label;
        }
    }

    private static int SlotOf(StESkyLightmapBakeData.SampleInfo info)
    {
        return Mathf.Clamp(info.slot, 0, 2);
    }

    //---------------- マテリアル ----------------

    /// <summary>
    /// ライトマップを使う Renderer の Standard のマテリアルを、lightmapIndex ごとに SkyLightmapStandard へ複製して割り当てる
    /// (MaterialPropertyBlock はビルドに保存されないので使わない)
    /// </summary>
    private void AssignMaterials(StESkyLightmapBakeData data, string folder, Shader skyShader, Dictionary<Renderer, int> targets)
    {
        string matFolder = folder + "/Materials";
        EnsureFolder(matFolder);
        Dictionary<string, Material> cache = new Dictionary<string, Material>();
        HashSet<Material> warned = new HashSet<Material>();
        data.renderers.Clear();

        foreach (KeyValuePair<Renderer, int> target in targets)
        {
            Renderer r = target.Key;
            int idx = target.Value;

            Material[] mats = r.sharedMaterials;
            Material[] newMats = new Material[mats.Length];
            bool isChanged = false;
            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                newMats[i] = m;
                if (m == null) { continue; }
                if (m.shader == null || m.shader.name != "Standard" || (m.HasProperty("_Mode") && m.GetFloat("_Mode") >= 2f))
                {
                    if (warned.Add(m)) { Debug.LogWarning("StE_SkyLightmap: " + m.name + " は Standard の Opaque / Cutout ではないので、空光を足しません", m); }
                    continue;
                }

                string key = MaterialKey(m) + "_LM" + idx;
                if (!cache.TryGetValue(key, out Material c))
                {
                    c = CreateSkyMaterial(m, matFolder + "/" + key + ".mat", idx, data, skyShader);
                    cache[key] = c;
                }
                newMats[i] = c;
                isChanged = true;
            }
            if (!isChanged) { continue; }

            data.renderers.Add(new StESkyLightmapBakeData.RendererRecord
            {
                objectId = GlobalObjectId.GetGlobalObjectIdSlow(r).ToString(),
                lightmapIndex = idx,
                originalMaterials = new List<Material>(mats),
            });
            Undo.RecordObject(r, "Assign Sky Lightmap Material");
            r.sharedMaterials = newMats;
        }

        if (data.renderers.Count == 0)
        {
            Debug.LogError("StE_SkyLightmap: 空光のマテリアルを割り当てた Renderer がありません。ライトマップを使う Renderer のマテリアルが Standard の Opaque / Cutout か確かめてください");
        }
        else
        {
            Debug.Log("StE_SkyLightmap: " + data.renderers.Count + " 個の Renderer に空光のマテリアル " + cache.Count + " 個を割り当てました");
        }
    }

    private static string MaterialKey(Material m)
    {
        string path = AssetDatabase.GetAssetPath(m);
        string guid = string.IsNullOrEmpty(path) ? m.GetInstanceID().ToString() : AssetDatabase.AssetPathToGUID(path).Substring(0, 8);
        string name = m.name;
        foreach (char ch in Path.GetInvalidFileNameChars()) { name = name.Replace(ch, '_'); }
        return name + "_" + guid;
    }

    private Material CreateSkyMaterial(Material src, string path, int lmIndex, StESkyLightmapBakeData data, Shader skyShader)
    {
        Material c = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (c == null)
        {
            c = new Material(src);
            AssetDatabase.CreateAsset(c, path);
        }
        else
        {
            c.shader = src.shader;
            c.CopyPropertiesFromMaterial(src);
        }
        c.shader = skyShader;
        c.shaderKeywords = new string[0];
        if (src.IsKeywordEnabled("_METALLICGLOSSMAP")) { c.EnableKeyword("_METALLICGLOSSMAP"); }
        if (src.IsKeywordEnabled("_ALPHATEST_ON")) { c.EnableKeyword("_ALPHATEST_ON"); }
        if (!src.IsKeywordEnabled("_EMISSION")) { c.SetColor("_EmissionColor", Color.black); }
        c.globalIlluminationFlags = src.globalIlluminationFlags;
        c.renderQueue = src.renderQueue;

        for (int k = 0; k < 3; k++)
        {
            c.SetTexture("_SkyLM" + k, null);
            c.SetVector("_SkyLMOpen" + k, Vector4.one);
        }
        foreach (StESkyLightmapBakeData.SampleInfo info in data.samples)
        {
            int slot = SlotOf(info);
            if (data.mode != (int)BakeLevel.High && slot != 1) { continue; } //Medium は昼だけ(使わないテクスチャをビルドに含めない)
            Texture2D tex = lmIndex < info.lightmaps.Count ? info.lightmaps[lmIndex] : null;
            c.SetTexture("_SkyLM" + slot, tex);
            c.SetVector("_SkyLMOpen" + slot, new Vector4(info.openSky.x, info.openSky.y, info.openSky.z, 1f));
        }
        if (data.mode == (int)BakeLevel.High) { c.EnableKeyword("_SKYLM_HIGH"); }

        EditorUtility.SetDirty(c);
        return c;
    }

    private static void RestoreMaterials(StESkyLightmapBakeData data)
    {
        foreach (StESkyLightmapBakeData.RendererRecord rec in data.renderers)
        {
            Renderer r = FindRenderer(rec);
            if (r == null) { continue; }
            Undo.RecordObject(r, "Restore Material");
            r.sharedMaterials = rec.originalMaterials.ToArray();
        }
    }

    private static Renderer FindRenderer(StESkyLightmapBakeData.RendererRecord rec)
    {
        if (!GlobalObjectId.TryParse(rec.objectId, out GlobalObjectId id)) { return null; }
        return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as Renderer;
    }

    //---------------- 共通 ----------------

    private void WriteManager(int mode, Vector3[] sunDirs)
    {
        Undo.RecordObject(manager, "Sky Lightmap");
        manager.skyLM_mode = mode;
        manager.skyLM_sunDir = sunDirs;
        EditorUtility.SetDirty(manager);
    }

    private bool CheckScene(out string folder)
    {
        folder = null;
        Scene scene = SceneManager.GetActiveScene();
        if (string.IsNullOrEmpty(scene.path))
        {
            Debug.LogError("StE_SkyLightmap: シーンを保存してから実行してください");
            return false;
        }
        folder = outputRoot.TrimEnd('/') + "/" + scene.name;
        EnsureFolder(folder);
        return true;
    }

    //今のシーンのベイクの記録。なければ null(作らない)
    private StESkyLightmapBakeData FindData()
    {
        Scene scene = SceneManager.GetActiveScene();
        if (string.IsNullOrEmpty(scene.path)) { return null; }
        return AssetDatabase.LoadAssetAtPath<StESkyLightmapBakeData>(outputRoot.TrimEnd('/') + "/" + scene.name + "/" + DATA_NAME);
    }

    private static StESkyLightmapBakeData LoadOrCreateData(string folder)
    {
        string path = folder + "/" + DATA_NAME;
        StESkyLightmapBakeData data = AssetDatabase.LoadAssetAtPath<StESkyLightmapBakeData>(path);
        if (data == null)
        {
            data = CreateInstance<StESkyLightmapBakeData>();
            AssetDatabase.CreateAsset(data, path);
        }
        return data;
    }

    private static void EnsureFolder(string path)
    {
        string[] parts = path.Split('/');
        string cur = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string next = cur + "/" + parts[i];
            if (!AssetDatabase.IsValidFolder(next)) { AssetDatabase.CreateFolder(cur, parts[i]); }
            cur = next;
        }
    }
}
