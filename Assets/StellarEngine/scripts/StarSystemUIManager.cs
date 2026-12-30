
using Newtonsoft.Json;
using TMPro;
using UdonSharp;
using UnityEngine;
using UnityEngine.UI;
using VRC.SDKBase;
using VRC.Udon;

public class StarSystemUIManager : UdonSharpBehaviour
{
    [Header("データ元")]
    [SerializeField] private StarSystemManager mn;

    [Header("更新頻度")]
    [SerializeField] private float updateInterval = 0.2f;

    [Header("天体情報スクリーン")]
    [SerializeField] private GameObject starScreenRootObj;

    private string[] screenTargetNames;
    [SerializeField] private string[] screenParamNames;
    [SerializeField] private TextMeshProUGUI[] screenParameterTexts;

    [Header("天体情報の表示板")]
    [SerializeField, Tooltip("子に Display1(項目名)・Display2(値)の TMP を置く")] private GameObject bodyDisplayObj;
    [SerializeField, Tooltip("恒星・惑星の名前")] private string displaySearchBodyName;
    private TextMeshProUGUI bodyDisplay1, bodyDisplay2;
    private string lastObsBodyName;

    [Header("時間")]
    [SerializeField] private TextMeshProUGUI currentTimeDisplay;
    [SerializeField, Tooltip("On End Edit か OnValueChanged で OnTimeFactorChanged を呼ぶ")] private TMP_InputField timeFactorInputField;
    private double lastTimeFactor;

    [Header("入力欄")]
    [SerializeField, Tooltip("OnValueChanged で OnObsBodyNameChanged を呼ぶ")] private TMP_InputField obsBodyNameField;
    [SerializeField, Tooltip("OnValueChanged で OnDisplaySearchBodyNameChanged を呼ぶ")] private TMP_InputField displaySearchBodyNameField;

    [Header("天体マーカー")]
    [SerializeField] private bool isUseMarker = true;
    [SerializeField, Tooltip("任意・OnValueChanged で OnMarkerToggleChanged を呼ぶ")] private Toggle markerToggle;
    //手前に出すには TextMeshPro/Distance Field Overlay のマテリアルを使う
    [SerializeField, Tooltip("非アクティブの 3D TMP・フォントなどはここで設定する")] private GameObject markerTemplate;
    [SerializeField] private Color markerColor = Color.white;
    [SerializeField, Range(0.01f, 1000f), Tooltip("テンプレートの Scale に対する倍率")] private float markerScale = 30f;
    [SerializeField, Range(0f, 10f), Tooltip("度・天体の縁からの余白")] private float markerMarginDeg = 0.5f;
    [SerializeField, Range(0.5f, 1f), Tooltip("天球の半径 distUnity に対する比")] private float markerDistRatio = 0.99f;
    [SerializeField] private bool isUseMarkerMagnLimit = true;
    [SerializeField, Tooltip("観測等級がこれより暗い天体は出さない")] private float markerMagnLimit = 6f;
    [SerializeField] private bool isMarkerName = true;
    [SerializeField] private bool isMarkerDistance = true;
    [SerializeField] private MarkerDistanceUnit markerDistanceUnit = MarkerDistanceUnit.Auto;
    [SerializeField, Tooltip("度")] private bool isMarkerDiameter = true;
    [SerializeField] private bool isMarkerMagnitude = true;
    [SerializeField, Tooltip("両方は 実視等級(観測等級) の形式")] private MarkerMagnType markerMagnType = MarkerMagnType.Observed;
    [SerializeField] private bool isMarkerMagnUnit = false;

    private GameObject[] marker_star, marker_planet;
    private TextMeshPro[] markerText_star, markerText_planet;
    private bool[] markerVisible_star, markerVisible_planet;
    private Vector3 markerBaseScale;
    private double markerBaseDist; //Start 時の distUnity

    private const string DISPLAY1_NAME = "Display1";
    private const string DISPLAY2_NAME = "Display2";
    private const double DISTANCE_AU_THRESHOLD = 0.05; //AU
    private const double LIGHT_YEAR_KM = 9.4607305E+12; //km

    private float updateTimer;
    void Start()
    {
        InitTimeUI();
        InitBodyDisplay();
        InitScreen();
        InitMarkers();
    }

    //-----時間-----

    private void InitTimeUI()
    {
        if (mn == null) { return; }
        lastTimeFactor = mn.GetTimeFactor();
        if (timeFactorInputField != null) { timeFactorInputField.text = lastTimeFactor.ToString(); }
        UpdateTimeUI();
    }

    //倍率が変わったときだけ書き換えるのは、入力途中の文字を消さないため
    private void UpdateTimeUI()
    {
        if (mn == null) { return; }

        if (currentTimeDisplay != null) { currentTimeDisplay.text = mn.GetCurrentTimeText(); }

        if (timeFactorInputField == null) { return; }
        double current = mn.GetTimeFactor();
        if (current == lastTimeFactor) { return; }

        lastTimeFactor = current;
        double fieldValue;
        if (!double.TryParse(timeFactorInputField.text, out fieldValue) || fieldValue != current)
        {
            timeFactorInputField.text = current.ToString();
        }
    }

    //入力途中の "-" などを無視するため、読めない入力では何もしない
    public void OnTimeFactorChanged()
    {
        if (timeFactorInputField == null || mn == null) { return; }

        double value;
        if (!double.TryParse(timeFactorInputField.text, out value)) { return; }
        mn.SetTimeFactor(value);
    }

    //-----天体情報の表示板-----

    private void InitBodyDisplay()
    {
        if (bodyDisplayObj == null) { Debug.Log("StE_UI: 表示板(bodyDisplayObj)が未設定です"); return; }

        var texts = bodyDisplayObj.GetComponentsInChildren<TextMeshProUGUI>(true);
        foreach (var text in texts)
        {
            if (bodyDisplay1 == null && text.name == DISPLAY1_NAME) { bodyDisplay1 = text; }
            else if (bodyDisplay2 == null && text.name == DISPLAY2_NAME) { bodyDisplay2 = text; }
        }

        if (bodyDisplay1 == null) { Debug.Log("StE_UI: " + DISPLAY1_NAME + " が見つかりません"); }
        if (bodyDisplay2 == null) { Debug.Log("StE_UI: " + DISPLAY2_NAME + " が見つかりません"); }

        if (displaySearchBodyNameField != null) { displaySearchBodyNameField.text = displaySearchBodyName; }
        if (obsBodyNameField != null && mn != null)
        {
            lastObsBodyName = mn.GetObsBodyName();
            obsBodyNameField.text = lastObsBodyName;
        }

        UpdateBodyDisplay();
    }

    public void OnObsBodyNameChanged()
    {
        if (obsBodyNameField == null || mn == null) { return; }
        mn.SetObsBodyName(obsBodyNameField.text);
    }

    //変わったときだけ書き換えるのは、入力途中の文字を消さないため
    //書き換えで OnValueChanged が呼ばれても同じ名前なので何も起きない
    private void UpdateObsBodyNameField()
    {
        if (obsBodyNameField == null || mn == null) { return; }

        string current = mn.GetObsBodyName();
        if (current == null) { current = ""; }
        if (current == lastObsBodyName) { return; }

        lastObsBodyName = current;
        if (obsBodyNameField.text != current) { obsBodyNameField.text = current; }
    }

    public void OnDisplaySearchBodyNameChanged()
    {
        if (displaySearchBodyNameField == null) { return; }
        displaySearchBodyName = displaySearchBodyNameField.text;
        UpdateBodyDisplay();
    }

    //Importer で質量は scale³ 倍・半径は scale 倍しているので戻して出す
    private void UpdateBodyDisplay()
    {
        if (bodyDisplay1 == null || bodyDisplay2 == null || mn == null) { return; }

        if (displaySearchBodyName == null || displaySearchBodyName == "")
        {
            bodyDisplay1.text = "";
            bodyDisplay2.text = "";
            return;
        }

        double scale = mn.scale > 0 ? mn.scale : 1.0;
        double auKm = mn.scaledAU / scale; //1AU(km)

        int si = FindIndex(mn.name_star, displaySearchBodyName);
        if (si != -1)
        {
            //distance_star はAU
            double distKm = (mn.distance_star != null && si < mn.distance_star.Length) ? mn.distance_star[si] * auKm : -1;

            bodyDisplay1.text = "名前\n質量\n半径\n有効温度\n光度\n実視等級\n観測等級\n視直径\n距離";
            bodyDisplay2.text = mn.name_star[si]
                + "\n" + FormatValue(mn.mass_star, si, 1.0 / (scale * scale * scale), "0.000E+00", " kg")
                + "\n" + FormatValue(mn.rad_star, si, 1.0 / scale, "#,0", " km")
                + "\n" + FormatValue(mn.teff_star, si, 1.0, "0", " K")
                + "\n" + FormatValue(mn.lum, si, 1.0, "0.0000", " L☉")
                + "\n" + FormatMagnitude(GetValue(mn.appMagn_star, si))
                + "\n" + FormatMagnitude(mn.GetObsMagnitudeStar(si))
                + "\n" + FormatAngle(mn.appDiameter_star, si)
                + "\n" + FormatDistance(distKm, auKm);
            return;
        }

        int pi = FindIndex(mn.name_planet, displaySearchBodyName);
        if (pi != -1)
        {
            bool isLanded = mn.isLanded != null && pi < mn.isLanded.Length && mn.isLanded[pi];

            //他の星系の惑星は計算していないので、質量と半径だけを出す
            if (!mn.IsPlanetInCurrentSystem(pi))
            {
                bodyDisplay1.text = "名前\n質量\n半径\n距離";
                bodyDisplay2.text = mn.name_planet[pi]
                    + "\n" + FormatValue(mn.mass_planet, pi, 1.0 / (scale * scale * scale), "0.000E+00", " kg")
                    + "\n" + FormatValue(mn.rad_planet, pi, 1.0 / scale, "#,0", " km")
                    + "\n別の星系の天体";
                return;
            }

            //distance_planet はスケール済みkm
            double distKm = (mn.distance_planet != null && pi < mn.distance_planet.Length) ? mn.distance_planet[pi] / scale : -1;

            bodyDisplay1.text = "名前\n質量\n半径\n実視等級\n観測等級\n視直径\n距離\n位相";
            bodyDisplay2.text = mn.name_planet[pi]
                + "\n" + FormatValue(mn.mass_planet, pi, 1.0 / (scale * scale * scale), "0.000E+00", " kg")
                + "\n" + FormatValue(mn.rad_planet, pi, 1.0 / scale, "#,0", " km")
                + "\n" + (isLanded ? "-" : FormatMagnitude(GetValue(mn.appMagn_planet, pi)))
                + "\n" + (isLanded ? "-" : FormatMagnitude(mn.GetObsMagnitudePlanet(pi)))
                + "\n" + (isLanded ? "-" : FormatAngle(mn.appDiameter_planet, pi))
                + "\n" + (isLanded ? "観測者のいる天体" : FormatDistance(distKm, auKm))
                + "\n" + FormatPhase(mn.GetPhaseAnglePlanet(pi), mn.GetLitRatioPlanet(pi));
            return;
        }

        bodyDisplay1.text = "名前";
        bodyDisplay2.text = displaySearchBodyName + " は見つかりません";
    }

    //Manager の Find* と違いログを出さない
    private int FindIndex(string[] names, string target)
    {
        if (names == null) { return -1; }
        for (int i = 0; i < names.Length; i++)
        {
            if (names[i] == target) { return i; }
        }
        return -1;
    }

    private string FormatValue(double[] values, int index, double mul, string format, string unit)
    {
        if (values == null || index >= values.Length) { return "-"; }
        return (values[index] * mul).ToString(format) + unit;
    }

    private string FormatAngle(double[] values, int index)
    {
        if (values == null || index >= values.Length) { return "-"; }
        double deg = values[index];
        if (deg >= 1.0) { return deg.ToString("0.00") + "°"; }
        if (deg * 60.0 >= 1.0) { return (deg * 60.0).ToString("0.00") + "′"; }
        return (deg * 3600.0).ToString("0.00") + "″";
    }

    private double GetValue(double[] values, int index)
    {
        if (values == null || index < 0 || index >= values.Length) { return double.NaN; }
        return values[index];
    }

    //+∞ は光が届かない
    private string FormatMagnitude(double magn)
    {
        if (double.IsNaN(magn)) { return "-"; }
        if (double.IsPositiveInfinity(magn)) { return "∞ 等"; }
        if (double.IsNegativeInfinity(magn)) { return "-∞ 等"; }
        return magn.ToString("0.00") + " 等";
    }

    private string FormatDistance(double km, double auKm)
    {
        if (km < 0) { return "-"; }
        if (km >= LIGHT_YEAR_KM * 0.1) { return (km / LIGHT_YEAR_KM).ToString("0.000") + " 光年"; }
        if (auKm > 0 && km >= auKm * DISTANCE_AU_THRESHOLD) { return (km / auKm).ToString("0.0000") + " AU"; }
        if (km >= 1.0) { return km.ToString("#,0") + " km"; }
        return (km * 1000.0).ToString("#,0") + " m";
    }

    private string FormatPhase(float phaseAngle, float litRatio)
    {
        if (phaseAngle < 0) { return "-"; }
        if (litRatio < 0) { return phaseAngle.ToString("0.0") + "°"; }
        return phaseAngle.ToString("0.0") + "° (輝面比 " + (litRatio * 100f).ToString("0.0") + "%)";
    }

    //-----天体マーカー-----

    private void InitMarkers()
    {
        SyncMarkerToggle();
        if (markerTemplate == null || mn == null) { Debug.Log("StE_UI: マーカーのテンプレート(markerTemplate)か Manager が未設定です"); return; }
        if (markerTemplate.GetComponent<TextMeshPro>() == null) { Debug.Log("StE_UI: マーカーのテンプレートに TextMeshPro(3D)がありません。UI の TextMeshProUGUI では使えません"); return; }

        markerBaseScale = markerTemplate.transform.lossyScale; //マーカーはルートに置くため
        markerBaseDist = mn.distUnity;

        int starCount = mn.name_star != null ? mn.name_star.Length : 0;
        int planetCount = mn.name_planet != null ? mn.name_planet.Length : 0;

        marker_star = new GameObject[starCount];
        markerText_star = new TextMeshPro[starCount];
        markerVisible_star = new bool[starCount];
        for (int i = 0; i < starCount; i++)
        {
            marker_star[i] = CreateMarker("Marker_" + mn.name_star[i]);
            markerText_star[i] = marker_star[i].GetComponent<TextMeshPro>();
        }

        marker_planet = new GameObject[planetCount];
        markerText_planet = new TextMeshPro[planetCount];
        markerVisible_planet = new bool[planetCount];
        for (int i = 0; i < planetCount; i++)
        {
            marker_planet[i] = CreateMarker("Marker_" + mn.name_planet[i]);
            markerText_planet[i] = marker_planet[i].GetComponent<TextMeshPro>();
        }

        Debug.Log("StE_UI: 天体マーカーを作成 恒星 " + starCount + " / 惑星 " + planetCount + "、テンプレートの大きさ " + markerBaseScale + "、distUnity " + markerBaseDist);
        UpdateMarkers();
    }

    private GameObject CreateMarker(string objName)
    {
        GameObject obj = Instantiate(markerTemplate);
        obj.name = objName;
        obj.SetActive(false);

        TextMeshPro tmp = obj.GetComponent<TextMeshPro>();
        tmp.color = markerColor;
        RectTransform rt = obj.GetComponent<RectTransform>();
        if (rt != null) { rt.pivot = new Vector2(0f, 0.5f); } //左端を基点に、天体の右へ伸ばす
        tmp.text = "";
        return obj;
    }

    //ローカルだけで同期しない
    public void ToggleMarker() { SetUseMarker(!isUseMarker); }
    public void ShowMarker() { SetUseMarker(true); }
    public void HideMarker() { SetUseMarker(false); }

    public void OnMarkerToggleChanged()
    {
        if (markerToggle == null) { return; }
        SetUseMarker(markerToggle.isOn);
    }

    private void SetUseMarker(bool isUse)
    {
        if (isUseMarker == isUse) { return; }
        isUseMarker = isUse;
        SyncMarkerToggle();
        UpdateMarkers();
    }

    //isOn の書き換えで OnMarkerToggleChanged が呼ばれても同じ値なので何も起きない
    private void SyncMarkerToggle()
    {
        if (markerToggle != null && markerToggle.isOn != isUseMarker) { markerToggle.isOn = isUseMarker; }
    }

    private void UpdateMarkers()
    {
        if (marker_star == null || mn == null) { return; }

        double scale = mn.scale > 0 ? mn.scale : 1.0;
        double auKm = mn.scaledAU / scale; //1AU(km)

        for (int i = 0; i < marker_star.Length; i++)
        {
            double obsMagn = mn.GetObsMagnitudeStar(i);
            bool isShow = isUseMarker && IsMarkerMagnVisible(obsMagn);
            SetMarkerVisible(marker_star[i], markerVisible_star, i, isShow);
            if (!isShow) { continue; }

            //distance_star はAU
            double distKm = (mn.distance_star != null && i < mn.distance_star.Length) ? mn.distance_star[i] * auKm : -1;
            SetMarkerText(markerText_star[i], BuildMarkerText(mn.name_star[i], distKm, auKm,
                GetValue(mn.appDiameter_star, i), GetValue(mn.appMagn_star, i), obsMagn));
        }

        for (int i = 0; i < marker_planet.Length; i++)
        {
            bool isLanded = mn.isLanded != null && i < mn.isLanded.Length && mn.isLanded[i];
            double obsMagn = mn.GetObsMagnitudePlanet(i);
            bool isShow = isUseMarker && !isLanded && mn.IsPlanetInCurrentSystem(i) && IsMarkerMagnVisible(obsMagn);
            SetMarkerVisible(marker_planet[i], markerVisible_planet, i, isShow);
            if (!isShow) { continue; }

            //distance_planet はスケール済みkm
            double distKm = (mn.distance_planet != null && i < mn.distance_planet.Length) ? mn.distance_planet[i] / scale : -1;
            SetMarkerText(markerText_planet[i], BuildMarkerText(mn.name_planet[i], distKm, auKm,
                GetValue(mn.appDiameter_planet, i), GetValue(mn.appMagn_planet, i), obsMagn));
        }

        UpdateMarkerTransforms();
    }

    private bool IsMarkerMagnVisible(double obsMagn)
    {
        if (!isUseMarkerMagnLimit) { return true; }
        if (double.IsNaN(obsMagn)) { return false; }
        return obsMagn <= markerMagnLimit;
    }

    private void SetMarkerVisible(GameObject obj, bool[] visible, int i, bool isShow)
    {
        if (visible[i] == isShow) { return; }
        visible[i] = isShow;
        obj.SetActive(isShow);
    }

    //変わったときだけ代入するのは、メッシュの作り直しを避けるため
    private void SetMarkerText(TextMeshPro tmp, string text)
    {
        if (tmp.text != text) { tmp.text = text; }
    }

    private string BuildMarkerText(string bodyName, double distKm, double auKm, double diameterDeg, double appMagn, double obsMagn)
    {
        string s = "";
        if (isMarkerName) { s = AppendLine(s, bodyName); }
        if (isMarkerDistance) { s = AppendLine(s, FormatMarkerDistance(distKm, auKm)); }
        if (isMarkerDiameter) { s = AppendLine(s, FormatDegree(diameterDeg)); }
        if (isMarkerMagnitude)
        {
            string magn;
            if (markerMagnType == MarkerMagnType.Apparent) { magn = FormatMarkerMagn(appMagn); }
            else if (markerMagnType == MarkerMagnType.Observed) { magn = FormatMarkerMagn(obsMagn); }
            else { magn = FormatMarkerMagn(appMagn) + "(" + FormatMarkerMagn(obsMagn) + ")"; }
            if (isMarkerMagnUnit) { magn += " mag"; }
            s = AppendLine(s, magn);
        }
        return s;
    }

    private string AppendLine(string s, string line)
    {
        return s == "" ? line : s + "\n" + line;
    }

    private string FormatMarkerDistance(double km, double auKm)
    {
        if (km < 0) { return "-"; }
        if (markerDistanceUnit == MarkerDistanceUnit.Km) { return km.ToString("#,0") + " km"; }
        if (markerDistanceUnit == MarkerDistanceUnit.AU && auKm > 0) { return (km / auKm).ToString("0.0000") + " AU"; }
        return FormatDistance(km, auKm);
    }

    private string FormatDegree(double deg)
    {
        if (double.IsNaN(deg)) { return "-"; }
        if (deg >= 1.0) { return deg.ToString("0.00") + "°"; }
        if (deg >= 0.001) { return deg.ToString("0.0000") + "°"; }
        return deg.ToString("0.00E+0") + "°";
    }

    //+∞ は光が届かない
    private string FormatMarkerMagn(double magn)
    {
        if (double.IsNaN(magn)) { return "-"; }
        if (double.IsPositiveInfinity(magn)) { return "∞"; }
        if (double.IsNegativeInfinity(magn)) { return "-∞"; }
        return magn.ToString("0.00");
    }

    //天球は Manager の FixedUpdate で頭に合わせて動くので、描画の直前に合わせる
    void LateUpdate()
    {
        UpdateMarkerTransforms();
    }

    private void UpdateMarkerTransforms()
    {
        if (marker_star == null || mn == null || mn.cSphere == null) { return; }

        Vector3 center = mn.cSphere.transform.position;
        float dist = (float)mn.distUnity * markerDistRatio;
        Vector3 scl = markerBaseScale * markerScale;
        if (markerBaseDist > 0) { scl *= (float)(mn.distUnity / markerBaseDist); }

        Vector3[] posStar = mn.view_position_starUnity;
        for (int i = 0; i < marker_star.Length; i++)
        {
            if (!markerVisible_star[i] || posStar == null || i >= posStar.Length) { continue; }
            PlaceMarker(marker_star[i].transform, center, posStar[i], GetValue(mn.appDiameter_star, i), dist, scl);
        }

        Vector3[] posPlanet = mn.view_position_planetUnity;
        for (int i = 0; i < marker_planet.Length; i++)
        {
            if (!markerVisible_planet[i] || posPlanet == null || i >= posPlanet.Length) { continue; }
            PlaceMarker(marker_planet[i].transform, center, posPlanet[i], GetValue(mn.appDiameter_planet, i), dist, scl);
        }
    }

    //上をワールドの上にするのは、頭を傾けても文字が回らないようにするため
    private void PlaceMarker(Transform tr, Vector3 center, Vector3 viewPos, double diameterDeg, float dist, Vector3 scl)
    {
        Vector3 d = viewPos.normalized;
        Vector3 r = Vector3.Cross(Vector3.up, d);
        if (r.sqrMagnitude < 1e-6f) { r = Vector3.right; } //天頂・天底
        r.Normalize();
        Vector3 up = Vector3.Cross(d, r);

        double radiusDeg = double.IsNaN(diameterDeg) ? 0.0 : diameterDeg * 0.5;
        float offsetDeg = Mathf.Min((float)radiusDeg + markerMarginDeg, 89f);
        Vector3 dir = (d + r * Mathf.Tan(offsetDeg * Mathf.Deg2Rad)).normalized;

        tr.position = center + dir * dist;
        tr.rotation = Quaternion.LookRotation(dir, up); //TMP は -Z 側から読めるため
        tr.localScale = scl;
    }

    //-----天体スクリーン-----

    private void InitScreen()
    {
        if (starScreenRootObj == null) { Debug.Log("StE_UI: Root Object is null."); return; }

        screenTargetNames = new string[]
        {
        nameof(ScreenParameterIndexs.Temperature),
        nameof(ScreenParameterIndexs.AppDiameter)
        };

        var allTexts = starScreenRootObj.GetComponentsInChildren<TextMeshProUGUI>(true);

        var tempTexts = new TextMeshProUGUI[screenTargetNames.Length];
        var tempTypes = new string[screenTargetNames.Length];
        var textsValidCount = 0;

        for (int i = 0; i < screenTargetNames.Length; i++)
        {
            foreach (var text in allTexts)
            {
                if (text.name == screenTargetNames[i])
                {
                    tempTexts[textsValidCount] = text;
                    tempTypes[textsValidCount] = screenTargetNames[i];
                    textsValidCount++;
                    break;
                }
            }
        }

        screenParameterTexts = new TextMeshProUGUI[textsValidCount];
        screenParamNames = new string[textsValidCount];

        for (int i = 0; i < textsValidCount; i++)
        {
            screenParameterTexts[i] = tempTexts[i];
            screenParamNames[i] = tempTypes[i];
        }

    }

    void FixedUpdate()
    {
        updateTimer += Time.deltaTime;

        if (updateInterval > updateTimer) { return; }
        updateTimer = 0;

        UpdateTimeUI();
        UpdateObsBodyNameField();
        UpdateBodyDisplay();
        UpdateMarkers();

        if (screenParameterTexts == null) { return; }
        for (int i = 0; i < screenParameterTexts.Length; i++)
        {
            screenParameterTexts[i].text = nameof(screenParamNames);
            
        }
        
    }
}
public enum MarkerDistanceUnit
{
    [InspectorName("自動")] Auto,
    [InspectorName("km")] Km,
    [InspectorName("AU")] AU
}

public enum MarkerMagnType
{
    [InspectorName("実視等級")] Apparent,
    [InspectorName("観測等級")] Observed,
    [InspectorName("両方 実視等級(観測等級)")] Both
}

public enum ScreenParameterIndexs
{
    Temperature,
    AppDiameter
}

