using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using StellarEngine_Bodys;
using JetBrains.Annotations;
using static StarSystemAsset;

public class StarSystemImporter : MonoBehaviour
{
    [SerializeField, Tooltip("最初の星系(原点に置く)")] StarSystemAsset asset;
    [SerializeField, Tooltip("追加の星系と、最初の星系から見た位置。天体の名前は、すべての星系で重複しないようにする(重複した星系は取り込まない)")] private List<SystemPlacement> additionalSystems = new List<SystemPlacement>();
    [SerializeField] StarSystemManager manager;

    [Header("設定")]
    [SerializeField, Tooltip("天球")] private GameObject cSphereBaseObj;
    [SerializeField, Tooltip("空マテリアル")] private Material skyMaterial;
    [Tooltip("恒星モデル")][SerializeField] private GameObject starBaseObj;
    [SerializeField, Tooltip("ライトベース")] private Light lightBaseObj;
    [Tooltip("天体モデル")][SerializeField] private GameObject celestialBodyBaseObj;
    [Tooltip("光点・光芒のオブジェクト")][SerializeField] private GameObject pointObj;
    [Tooltip("回折スパイクのオブジェクト")][SerializeField] private GameObject spikeObj;
    [Tooltip("PSFを使わない天体の回折スパイクに割り当てるマテリアル(BodySpikeShader の UsePSF を OFF にしたもの)。未設定ならプレハブのまま")][SerializeField] private Material spikeMaterialNoPSF;
    [Tooltip("塵円盤のマテリアル(StEDisk.shader)。未設定なら円盤を作らない")][SerializeField] private Material diskMaterial;
    [Tooltip("塵円盤のメッシュの半分の厚さの下限(外側半径に対する比)。横から見たときに細すぎて画素に掛からず消えるのを防ぐ。マテリアルの Min Thickness (px) で厚く描ける上限にもなる(遠くて小さく見える円盤が指定の画素数まで太くならないときは上げる。大きいほど横から見たときに無駄な画素が増える)。変えたら isUpdate で作り直す"), Range(0.001f, 5.0f)][SerializeField] private float diskMeshMinHalfThick = 0.05f;
    [Tooltip("惑星のデフォルトテクスチャ")][SerializeField] private Texture2D celestialDefaultTex;
    [Tooltip("スケール")] [SerializeField]private double scale;
    [Tooltip("星をUnity上でどれくらいの距離に置くか")][SerializeField] private double distUnity;

    [Header("大気(StEAtmosphere)")]
    [Tooltip("大気(PlanetData.atmosphere)が未設定の天体と、フリーモードで使う大気。天体の大気も、これも未設定なら Manager の今の値のまま")][SerializeField] private AtmosphereAsset atmosphereOverride;

    [Header("実行用中間ファイル")]
    public Star[] stars;
    public Planet[] planets;
    public BaryCenter[] barys;


    [Header("更新")]
    [SerializeField] private bool isUpdate;
    [SerializeField, Tooltip("大気(天体ごとの大気と atmosphereOverride)だけを Manager に書き込む(天体は作り直さない)。isUpdate でも書き込む")] private bool isUpdateAtmosphere;

    //追加の星系の配置
    [System.Serializable]
    public class SystemPlacement
    {
        [Tooltip("星系")] public StarSystemAsset asset;
        [Tooltip("位置の単位")] public SystemDistanceUnit unit = SystemDistanceUnit.lightYear;
        [Tooltip("最初の星系の原点から見た位置(軌道面が xy、z がその垂直方向)")] public double x;
        public double y, z;
    }

    //追加は末尾に行う
    public enum SystemDistanceUnit
    {
        [InspectorName("光年")] lightYear,
        [InspectorName("天文単位:AU")] au
    }

    private bool isQuitting;

    //定数
    private double AU = 1.4959787E+8d;
    private double LIGHT_YEAR = 9.4607305E+12d; //km
    private double MIN_SYSTEM_DISTANCE_LY = 0.01d; //星系どうしがこれより近いと警告する(切り替えたときに惑星の出現が見えることがある)
    //private double METER = 0.001d;

    //質量の定数(kg)
    private double MASS_SOLAR = 1.9884E+30d;
    private double MASS_JUPITER = 1.8981E+27d;
    private double MASS_EARTH = 5.9722E+24d;
    private double MASS_MOON = 7.346E+22d;

    //半径の定数(km)
    private double RADIUS_SOLAR = 695700d;
    private double RADIUS_JUPITER = 69886d;
    private double RADIUS_EARTH = 6371d;
    private double RADIUS_MOON = 1737.4d;

    //公転周期の定数
    private double GRAVITY = 6.6743E-20d; //万有引力定数(km^3/kg/s^2)
    private double HOUR2SEC = 3600d;
    private double DAY2SEC = 86400d;
    private double YEAR2DAY = 365.25d;

    // Start is called before the first frame update

    void OnApplicationQuit()

    {

        isQuitting = true;

    }


#if UNITY_EDITOR

    //すべての星系の天体を、星系ごとに連続するようにつなげたもの(天体の番号はこのリストの番号)。範囲は [start, end)
    private class MergedSystems
    {
        public List<StarData> starDatas = new List<StarData>();
        public List<PlanetData> planetDatas = new List<PlanetData>();
        public List<BaryCenterData> baryCenterDatas = new List<BaryCenterData>();
        public List<DiskData> diskDatas = new List<DiskData>();

        public List<string> names = new List<string>();
        public List<double> posX = new List<double>(), posY = new List<double>(), posZ = new List<double>(); //km(スケーリング前)
        public List<int> starStart = new List<int>(), starEnd = new List<int>();
        public List<int> planetStart = new List<int>(), planetEnd = new List<int>();
        public List<int> baryStart = new List<int>(), baryEnd = new List<int>();
    }

    [System.NonSerialized] private MergedSystems src;
    [System.NonSerialized] private int searchSys = -1; //天体名を探す星系(-1 はすべて)。別の星系の天体を親や光源にしないために絞る

    /// <summary>
    /// 最初の星系(asset)と追加の星系をつなげて src を作る。天体名が他の星系と重複する星系は取り込まない(天体は名前で探すため)
    /// </summary>
    private void BuildSource()
    {
        src = new MergedSystems();
        searchSys = -1;
        var usedNames = new HashSet<string>();
        AddSystem(asset, 0, 0, 0, usedNames);

        foreach (var sys in additionalSystems)
        {
            if (sys == null || sys.asset == null)
            {
                Debug.LogWarning("StE_Importer: 追加の星系に StarSystemAsset が未設定の要素があるため、飛ばしました");
                continue;
            }
            double unit = sys.unit == SystemDistanceUnit.au ? AU : LIGHT_YEAR;
            AddSystem(sys.asset, sys.x * unit, sys.y * unit, sys.z * unit, usedNames);
        }

        //近すぎる星系
        for (int a = 0; a < src.names.Count; a++)
        {
            for (int b = a + 1; b < src.names.Count; b++)
            {
                double dx = src.posX[a] - src.posX[b], dy = src.posY[a] - src.posY[b], dz = src.posZ[a] - src.posZ[b];
                double dist = System.Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (dist < MIN_SYSTEM_DISTANCE_LY * LIGHT_YEAR)
                {
                    Debug.LogWarning("StE_Importer: 星系 " + src.names[a] + " と " + src.names[b] + " の間隔が " + (dist / LIGHT_YEAR).ToString("0.######") + " 光年しかありません。星系を切り替えるときに惑星の出現が見えることがあります(" + MIN_SYSTEM_DISTANCE_LY + " 光年以上を推奨)");
                }
            }
        }
    }

    private void AddSystem(StarSystemAsset sys, double x, double y, double z, HashSet<string> usedNames)
    {
        var names = new List<string>();
        foreach (var d in sys.starDatas) { names.Add(d.name); }
        foreach (var d in sys.planetDatas) { names.Add(d.name); }
        foreach (var d in sys.baryCenterDatas) { names.Add(d.name); }

        var duplicated = new List<string>();
        foreach (var n in names)
        {
            if (!string.IsNullOrEmpty(n) && usedNames.Contains(n) && !duplicated.Contains(n)) { duplicated.Add(n); }
        }
        if (duplicated.Count > 0)
        {
            Debug.LogError("StE_Importer: 星系 " + sys.name + " の天体名が他の星系と重複しているため、この星系を取り込みません。名前を変えてください: " + string.Join(", ", duplicated), sys);
            return;
        }
        foreach (var n in names) { usedNames.Add(n); }

        src.names.Add(sys.name);
        src.posX.Add(x);
        src.posY.Add(y);
        src.posZ.Add(z);
        src.starStart.Add(src.starDatas.Count);
        src.planetStart.Add(src.planetDatas.Count);
        src.baryStart.Add(src.baryCenterDatas.Count);
        src.starDatas.AddRange(sys.starDatas);
        src.planetDatas.AddRange(sys.planetDatas);
        src.baryCenterDatas.AddRange(sys.baryCenterDatas);
        if (sys.diskDatas != null) { src.diskDatas.AddRange(sys.diskDatas); }
        src.starEnd.Add(src.starDatas.Count);
        src.planetEnd.Add(src.planetDatas.Count);
        src.baryEnd.Add(src.baryCenterDatas.Count);
    }

    //番号 index が入っている星系
    private int FindSystem(List<int> ends, int index)
    {
        for (int s = 0; s < ends.Count; s++)
        {
            if (index < ends[s]) { return s; }
        }
        return -1;
    }

    //星系の範囲・位置を Manager に書き込む(公転の計算順 orbitStart_sys / orbitEnd_sys は BuildOrbitOrder が書き込む)
    private void ApplySystems()
    {
        int n = src.names.Count;
        manager.name_sys = src.names.ToArray();
        manager.posX_sys = new double[n];
        manager.posY_sys = new double[n];
        manager.posZ_sys = new double[n];
        for (int s = 0; s < n; s++)
        {
            manager.posX_sys[s] = src.posX[s] * scale;
            manager.posY_sys[s] = src.posY[s] * scale;
            manager.posZ_sys[s] = src.posZ[s] * scale;
        }
        manager.starStart_sys = src.starStart.ToArray();
        manager.starEnd_sys = src.starEnd.ToArray();
        manager.planetStart_sys = src.planetStart.ToArray();
        manager.planetEnd_sys = src.planetEnd.ToArray();

        manager.system_star = new int[stars.Length];
        for (int i = 0; i < stars.Length; i++) { manager.system_star[i] = FindSystem(src.starEnd, i); }
        manager.system_planet = new int[planets.Length];
        for (int i = 0; i < planets.Length; i++) { manager.system_planet[i] = FindSystem(src.planetEnd, i); }
    }

    private void OnValidate()
    {
        UnityEditor.EditorApplication.delayCall += _OnValidate;
    }

    void _OnValidate()
    {
        //if (!isQuitting) { return; }
        //if (!this.gameObject.scene.isLoaded) return;




        //スケーリング
        manager.scaledAU = AU * scale;

        //大気だけを書き込む
        if (isUpdateAtmosphere)
        {
            isUpdateAtmosphere = false;
            BuildSource();
            ApplyAtmosphere();
        }

        if (!isUpdate)
        {
            return;
        }

        //天球初期化/作成
        manager.cSphere = cSphereBaseObj;

        manager.testFloat = asset.testFloat;

        //すべての星系をつなげる
        BuildSource();

        //初期化

        foreach (var star in stars)
        {
            EditorApplication.delayCall += () => DestroyImmediate(star.body);
        }

        foreach (var planet in planets)
        {
            EditorApplication.delayCall += () => DestroyImmediate(planet.body);
        }

        stars = new Star[src.starDatas.Count];
        planets = new Planet[src.planetDatas.Count];

        Debug.Log("mofu");

        var starsTmp = new List<Star>();
        var planetsTmp = new List<Planet>();

        //初期化ここまで

        var cnt = 0;

        //恒星データを読む
        foreach (StarSystemAsset.StarData starData in src.starDatas)
        {

            var st = new Star();

            st.name = starData.name;
            st.index = cnt;

            st.body = Instantiate(starBaseObj);
            st.body.name = starData.name;

            st.lightObj = Instantiate(lightBaseObj);
            st.lightObj.name = starData.name + "_light";
            st.lightObj.transform.SetParent(st.body.transform);

            double mass = 0, rad = 0;

            //スケーリング
            if (starData.isUseSolarUnit)
            {
                mass = starData.mass * MASS_SOLAR;
                rad = starData.rad * RADIUS_SOLAR;
            }
            else
            {
                mass = starData.mass;
                rad = starData.rad;
            }

            st.mass = mass * (scale * scale * scale); ;
            st.rad = rad * scale;

            st.teff = starData.teff;
            st.lum = starData.lum;
            st.isUseSpike = starData.isUseSpike;
            st.isUsePSF = starData.isUsePSF;

            cnt++; //配列番号を加算

            //一時保存
            starsTmp.Add(st);

        }

        cnt = 0;

        //惑星データを読む
        foreach (StarSystemAsset.PlanetData planetData in src.planetDatas)
        {
            searchSys = FindSystem(src.planetEnd, cnt); //親は同じ星系の中から探す
            var pl = new Planet();

            pl.name = planetData.name;
            pl.index = cnt;
            pl.isUseLight = planetData.isUseLight;
            pl.hapke = planetData.hapke;


            if (celestialDefaultTex != null)
            {
                //メッシュは tex、なければ地表の groundTex(どちらもあればそのまま。空の地表は下で逆に tex で補う)
                if (planetData.tex != null)
                {
                    pl.texture = planetData.tex;
                }
                else if (planetData.groundTex != null)
                {
                    pl.texture = planetData.groundTex;
                }
                else
                {
                    pl.texture = celestialDefaultTex;
                    Debug.LogWarning(pl.name + " のテクスチャがないため、デフォルトにセットしました");
                }
            }
            else
            {
                Debug.LogError("デフォルトテクスチャをセットしてください");
                return;
            }


            pl.body = Instantiate(celestialBodyBaseObj);
            pl.body.name = planetData.name;

            //ライトを使用する場合
            if (pl.isUseLight)
            {
                pl.lightObj = Instantiate(lightBaseObj);
                pl.lightObj.name = planetData.name + "_light";
                pl.lightObj.transform.SetParent(pl.body.transform);

            }
            pl.referenceSurface = (int)planetData.referenceSurface; //基準面(Manager の REF_SURFACE_*)
            //空(StEAtmosphere)に描く地表。groundTex、なければメッシュの tex(どちらもなければ描かない。固体表面以外の天体は Manager が描かない)
            pl.groundTexture = planetData.groundTex != null ? planetData.groundTex : planetData.tex;
            pl.texMeanColor = planetData.texMeanColor; //光点の色にも使うので、ライトを使わない惑星でも設定する


            //共通重心に入っている天体は parentBody を無視し、共通重心を親にする(軌道要素はすべての天体を読んだ後に設定する)
            int memberBary = FindBaryOfMember(planetData.name);
            if (memberBary != -1)
            {
                pl.parentType = PlanetParentTypes.BaryCenter;
                pl.parentIndex = memberBary;
            }
            else
            {
                pl.parentType = SearchParent(planetData.parentBody, out pl.parentIndex);
            }

            //ライトソースの定義。未設定なら、すべての天体を読んだ後に親をたどって決める(ResolveDefaultLightSources)
            if (planetData.lightReferenceBodys == null || planetData.lightReferenceBodys.Length == 0)
            {
                pl.lightSourceBodyName = new string[0];
                pl.isLightRefSet = false;
            }
            else
            {
                pl.lightSourceBodyName = (string[])planetData.lightReferenceBodys.Clone();
                pl.isLightRefSet = true;
            }



            /*
             * 旧バージョン
            switch(pl.parentType)
            {
                case PlanetParentTypes.Star:

                    break;
            }

            //名前から主星を見つけるvlau

            pl.parentType = starsTmp.Find(st => st.name == planetData.parentBody);
            if (pl.parentType == null) 
            {
                Debug.Log(pl.name + ": 主星名「" + planetData.parentBody + "」は見つからなかったため、最初の主星をセットしました");
                pl.parentType = starsTmp[0]; 
            }

            */
            pl.argOfPeri = planetData.argOfPeri;
            pl.eccentricity = planetData.eccentricity;
            pl.inclination = planetData.inclination;

            //公転周期(秒) 0以下ならすべての天体を読んだ後に軌道長半径と質量から求める
            pl.orbitalPeriod = PeriodToSeconds(planetData.orbitalPeriod, planetData.periodInputType);

            //自転周期(秒) 0なら自転しない、負なら逆行
            pl.rotationPeriod = PeriodToSeconds(planetData.rotationPeriod, planetData.rotationPeriodInputType);
            pl.isTidalLock = planetData.isTidalLock;
            pl.isUseSpike = planetData.isUseSpike;
            pl.isUsePSF = planetData.isUsePSF;

            //遮蔽判定(食)。天体名の解決と既定値の設定は、すべての天体を読んだ後に行う(衛星の半径が要るため)
            pl.isUseOcclusion = planetData.isUseOcclusion;
            pl.occluderBodyName = planetData.occluderBodys;


            //スケーリング

            double semiMajorAxis = 0;

            switch (planetData.smaInputType)
            {
                case SMAType.au:
                    semiMajorAxis = planetData.semiMajorAxis * AU;
                    break;
                case SMAType.km:
                    semiMajorAxis = planetData.semiMajorAxis;
                    break;
                default:
                    semiMajorAxis = planetData.semiMajorAxis;
                    break;
            }

            pl.semiMajorAxis = semiMajorAxis * scale;


            double mass, rad = 0;

            switch (planetData.mrInputType)
            {
                case MassRadiusType.dontUse:

                    mass = planetData.mass;
                    rad = planetData.rad;
                    break;

                case MassRadiusType.sun:
                    mass = planetData.mass * MASS_SOLAR;
                    rad = planetData.rad * RADIUS_SOLAR;
                    break;

                case MassRadiusType.jupiter:
                    mass = planetData.mass * MASS_JUPITER;
                    rad = planetData.rad * RADIUS_JUPITER;
                    break;

                case MassRadiusType.earth:
                    mass = planetData.mass * MASS_EARTH;
                    rad = planetData.rad * RADIUS_EARTH;
                    break;

                case MassRadiusType.moon:
                    mass = planetData.mass * MASS_MOON;
                    rad = planetData.rad * RADIUS_MOON;
                    break;

                default:
                    mass = planetData.mass;
                    rad = planetData.rad;
                    break;
            }

            pl.mass = mass * (scale * scale * scale);
            pl.rad = rad * scale;
            pl.surfaceGravity = CalcSurfaceGravity(mass, rad); //スケーリング前の値で求める(スケール後だと scale 倍になる)

            pl.albedoBond = planetData.albedoBond;
            pl.albedoGeom = planetData.albedoGeom;

            cnt++;

            planetsTmp.Add(pl);
        }

        cnt = 0;

        //中間ファイルに保存
        stars = starsTmp.ToArray();
        planets = planetsTmp.ToArray();

        //共通重心(連星)を読み、中の天体に重心の周りの軌道を設定する(公転周期を求める前に行う)
        ReadBaryCenters();

        //公転周期が設定されていない天体は、主星の質量から求める(共通重心に入っている天体は ReadBaryCenters で設定済み)
        foreach (var planet in planets)
        {
            if (planet.orbitalPeriod <= 0 && FindBaryOfMember(planet.name) == -1)
            {
                planet.orbitalPeriod = CalcOrbitalPeriod(planet);
            }

            //潮汐固定なら自転周期 = 公転周期
            if (planet.isTidalLock)
            {
                planet.rotationPeriod = planet.orbitalPeriod;
            }
        }

        //遮蔽する天体を求める
        foreach (var planet in planets)
        {
            searchSys = FindSystem(src.planetEnd, planet.index);
            ResolveOccluders(planet);
        }

        //光源。未設定なら親をたどって決め、名前からタイプ(0:恒星 1:惑星)とインデックスを求める
        foreach (var planet in planets)
        {
            searchSys = FindSystem(src.planetEnd, planet.index);
            if (!planet.isLightRefSet)
            {
                planet.lightSourceBodyName = ResolveDefaultLightSources(planet);
            }
            ResolveLightSources(planet);
        }
        searchSys = -1;


        //Managerに移す

        //恒星

        //初期化
        manager.name_star = new string[stars.Length];
        manager.body_star = new GameObject[stars.Length];
        manager.mesh_star = new MeshRenderer[stars.Length];
        manager.point_star = new MeshRenderer[stars.Length];
        manager.spike_star = new MeshRenderer[stars.Length];
        manager.isUsePSF_star = new bool[stars.Length];


        manager.specClass = new string[stars.Length];
        manager.mass_star = new double[stars.Length];
        manager.rad_star = new double[stars.Length];
        manager.teff_star = new double[stars.Length];
        manager.lum = new double[stars.Length];

        manager.lightObj_star = new Light[stars.Length];
        manager.obsFlux_star = new double[stars.Length];
        manager.obsFlux_star_vis = new double[stars.Length];
        manager.obsFlux_star_surface = new double[stars.Length];
        manager.appMagn_star = new double[stars.Length];
        manager.appDiameter_star = new double[stars.Length];

        manager.position_star = new Vector3[stars.Length];
        manager.positionRelative_star = new Vector3[stars.Length];
        manager.distance_star = new float[stars.Length];
        manager.height_star = new float[stars.Length];
        manager.height_star_angle = new float[stars.Length];
        manager.view_position_starUnity = new Vector3[stars.Length];

        manager.parentType_star = new PlanetParentTypes[stars.Length];
        manager.parentIndex_star = new int[stars.Length];
        manager.semiMajorAxis_star = new double[stars.Length];
        manager.eccentricity_star = new double[stars.Length];
        manager.argOfPeri_star = new double[stars.Length];
        manager.orbitalPeriod_star = new double[stars.Length];

        foreach (var star in stars)
        {
            var i = star.index;
            manager.name_star[i] = star.name;
            manager.body_star[i] = star.body;
            manager.body_star[i].transform.SetParent(manager.cSphere.transform);
            manager.mesh_star[i] = manager.body_star[i].GetComponent<MeshRenderer>();
            manager.point_star[i] = CreateBillboard(pointObj, manager.body_star[i], "_point");
            manager.spike_star[i] = star.isUseSpike ? CreateBillboard(spikeObj, manager.body_star[i], "_spike") : null; //使わない天体はオブジェクトを作らない
            manager.isUsePSF_star[i] = star.isUsePSF;
            ApplySpikeMaterial(manager.spike_star[i], star.isUsePSF);

            manager.specClass[i] = star.specClass;
            manager.mass_star[i] = star.mass;
            manager.rad_star[i] = star.rad;
            manager.teff_star[i] = star.teff;
            manager.lum[i] = star.lum;

            manager.lightObj_star[i] = star.lightObj;

            //軌道(共通重心に入っていなければ親は -1 で、星系の原点に固定)
            manager.parentType_star[i] = star.parentType;
            manager.parentIndex_star[i] = star.parentIndex;
            manager.semiMajorAxis_star[i] = star.semiMajorAxis;
            manager.eccentricity_star[i] = star.eccentricity;
            manager.argOfPeri_star[i] = star.argOfPeri;
            manager.orbitalPeriod_star[i] = star.orbitalPeriod;

        }



        //惑星

        //初期化
        manager.name_planet = new string[planets.Length];
        manager.body_planet = new GameObject[planets.Length];
        manager.tex_planet = new Texture2D[planets.Length];

        manager.mesh_planet = new MeshRenderer[planets.Length];
        manager.mesh_planet_block = new MaterialPropertyBlock[planets.Length];
        manager.point_planet = new MeshRenderer[planets.Length];
        manager.spike_planet = new MeshRenderer[planets.Length];
        manager.isUsePSF_planet = new bool[planets.Length];

        manager.lightObj_planet = new Light[planets.Length];
        manager.lightBaseColor_planet = new Color[planets.Length];
        manager.groundTex_planet = new Texture2D[planets.Length];
        manager.refSurface_planet = new int[planets.Length];
        manager.lightIndex_planet = new int[planets.Length];

        manager.parentType_planet = new PlanetParentTypes[planets.Length];
        manager.parentIndex_planet = new int[planets.Length];
        manager.lightSourceType_planet = new int[planets.Length][];
        manager.lightSourceIndex_planet = new int[planets.Length][];
        manager.occluderIndex_planet = new int[planets.Length][];
        manager.semiMajorAxis_planet = new double[planets.Length];
        manager.eccentricity_planet = new double[planets.Length];
        manager.inclination_planet = new double[planets.Length];
        manager.argOfPeri_planet = new double[planets.Length];
        manager.orbitalPeriod_planet = new double[planets.Length];

        manager.isLanded = new bool[planets.Length];
        manager.position_planet = new Vector3[planets.Length];
        manager.positionRelative_planet = new Vector3[planets.Length];
        manager.view_position_planetUnity = new Vector3[planets.Length];
        manager.distance_planet = new double[planets.Length];
        manager.velocity_planet = new Vector3[planets.Length];
        manager.meanAnomaly_planet = new double[planets.Length];
        manager.height_planet = new float[planets.Length];
        manager.height_planet_angle = new float[planets.Length];

        manager.rotation_planet = new Quaternion[planets.Length];
        manager.rotationAxis_planet = new float[planets.Length];
        manager.rotationPeriod_planet = new double[planets.Length];
        manager.isTidalLock_planet = new bool[planets.Length];
        manager.yawing_planet = new float[planets.Length];
        manager.view_rotation_planetUnity = new Quaternion[planets.Length];

        manager.mass_planet = new double[planets.Length];
        manager.rad_planet = new double[planets.Length];
        manager.surfaceGravity_planet = new double[planets.Length];
        manager.teff_planet = new double[planets.Length];
        manager.albedoBond = new double[planets.Length];
        manager.flux_planet = new double[planets.Length];
        manager.flux_planet_obs = new double[planets.Length];
        manager.flux_planet_obs_surface = new double[planets.Length];

        manager.isUseLight = new bool[planets.Length];
        manager.appDiameter_planet = new double[planets.Length];
        manager.lightObj_planet = new Light[planets.Length];
        manager.view_lightDir_planet = new Vector3[planets.Length][];
        manager.lightSourceColor_planet = new Color[planets.Length][];
        manager.lightSourceRatio_planet = new float[planets.Length][];
        manager.albedoGeom = new double[planets.Length];
        manager.hapke = new float[planets.Length];
        manager.appMagn_planet = new double[planets.Length];

        manager.scale = scale;
        manager.distUnity = distUnity;


        foreach (var planet in planets)
        {
            var i = planet.index;

            manager.name_planet[i] = planet.name;
            manager.body_planet[i] = planet.body;
            manager.body_planet[i].transform.SetParent(manager.cSphere.transform);

            manager.isUseLight[i] = planet.isUseLight;

            manager.lightObj_planet[i] = planet.lightObj;
            manager.lightBaseColor_planet[i] = planet.texMeanColor;
            manager.groundTex_planet[i] = planet.groundTexture;
            manager.refSurface_planet[i] = planet.referenceSurface;


            manager.mesh_planet[i] = manager.body_planet[i].GetComponent<MeshRenderer>();
            manager.mesh_planet_block[i] = new MaterialPropertyBlock();
            manager.point_planet[i] = CreateBillboard(pointObj, manager.body_planet[i], "_point");
            manager.spike_planet[i] = planet.isUseSpike ? CreateBillboard(spikeObj, manager.body_planet[i], "_spike") : null; //使わない天体はオブジェクトを作らない
            manager.isUsePSF_planet[i] = planet.isUsePSF;
            ApplySpikeMaterial(manager.spike_planet[i], planet.isUsePSF);

            manager.tex_planet[i] = planet.texture;

            manager.parentType_planet[i] = planet.parentType;
            manager.parentIndex_planet[i] = planet.parentIndex;

            //光源リスト
            manager.lightSourceType_planet[i] = (int[])planet.lightSourceType.Clone();
            manager.lightSourceIndex_planet[i] = (int[])planet.lightSourceIndex.Clone();

            //遮蔽する天体
            manager.occluderIndex_planet[i] = (int[])planet.occluderIndex.Clone();

            //光源ごとの方向・色・明るさ比(値はManagerがランタイムで計算する)
            //シェーダーに渡せる数を超える光源は使わない
            int lightSourceCount = Mathf.Min(planet.lightSourceType.Length, StarSystemManager.MAX_LIGHT_SOURCE);
            if (planet.lightSourceType.Length > StarSystemManager.MAX_LIGHT_SOURCE)
            {
                Debug.LogWarning(planet.name + " の光源が" + StarSystemManager.MAX_LIGHT_SOURCE + "個を超えているため、先頭の" + StarSystemManager.MAX_LIGHT_SOURCE + "個だけを使います");
            }
            manager.view_lightDir_planet[i] = new Vector3[lightSourceCount];
            manager.lightSourceColor_planet[i] = new Color[lightSourceCount];
            manager.lightSourceRatio_planet[i] = new float[lightSourceCount];

            manager.semiMajorAxis_planet[i] = planet.semiMajorAxis;
            manager.eccentricity_planet[i] = planet.eccentricity;
            manager.argOfPeri_planet[i] = planet.argOfPeri;
            manager.orbitalPeriod_planet[i] = planet.orbitalPeriod;
            manager.rotationPeriod_planet[i] = planet.rotationPeriod;
            manager.isTidalLock_planet[i] = planet.isTidalLock;
            Debug.Log("argofperi" + planet.argOfPeri);

            manager.mass_planet[i] = planet.mass;
            manager.hapke[i] = (float)planet.hapke;
            manager.rad_planet[i] = planet.rad;
            manager.surfaceGravity_planet[i] = planet.surfaceGravity;
            manager.albedoGeom[i] = planet.albedoGeom;
            manager.albedoBond[i] = planet.albedoBond;

        }

        //共通重心(連星)
        manager.name_bary = new string[barys.Length];
        manager.parentType_bary = new PlanetParentTypes[barys.Length];
        manager.parentIndex_bary = new int[barys.Length];
        manager.semiMajorAxis_bary = new double[barys.Length];
        manager.eccentricity_bary = new double[barys.Length];
        manager.argOfPeri_bary = new double[barys.Length];
        manager.orbitalPeriod_bary = new double[barys.Length];
        manager.mass_bary = new double[barys.Length];
        manager.rootStar_bary = new int[barys.Length];
        manager.position_bary = new Vector3[barys.Length];

        foreach (var bary in barys)
        {
            var i = bary.index;
            manager.name_bary[i] = bary.name;
            manager.parentType_bary[i] = bary.parentType;
            manager.parentIndex_bary[i] = bary.parentIndex;
            manager.semiMajorAxis_bary[i] = bary.semiMajorAxis;
            manager.eccentricity_bary[i] = bary.eccentricity;
            manager.argOfPeri_bary[i] = bary.argOfPeri;
            manager.orbitalPeriod_bary[i] = bary.orbitalPeriod;
            manager.mass_bary[i] = bary.mass;
            manager.rootStar_bary[i] = bary.rootStar;
        }

        //星系の範囲・位置
        ApplySystems();

        //公転の計算順(親が先)
        BuildOrbitOrder();

        //塵円盤(天体の body の子として作るので、天体を作った後に行う)
        ApplyDisks();

        isUpdate = false;




        //-------------------------------
        //Light Module

        //プロファイル初期化

        manager.profile_profileName = new string[profiles.Length];
        manager.profile_count = new int[profiles.Length];
        manager.profile_index = new int[profiles.Length];

        int dataCount = 0;

        foreach (var profile in profiles)
        {
            dataCount += profile.tempPresets.Length;
        }

        manager.profile_name = new string[dataCount];
        manager.profile_teff = new float[dataCount];
        manager.profile_visibleLightRatio = new float[dataCount];
        manager.profile_color = new Color[dataCount];

        //代入

        int curIdx = 0; //プロファイルの開始インデックス

        for (int i = 0; i < profiles.Length; i++)
        {

            dataCount = 0; //インデックスを記録するため初期化

            manager.profile_profileName[i] = profiles[i].name;

            //温度プリセットを読む
            for (int j = 0; j < profiles[i].tempPresets.Length; j++)
            {

                dataCount++;
                manager.profile_name[j + curIdx] = profiles[i].tempPresets[j].name;
                manager.profile_teff[j + curIdx] = profiles[i].tempPresets[j].teff;
                manager.profile_visibleLightRatio[j + curIdx] = profiles[i].tempPresets[j].visibleLightRatio;
                manager.profile_color[j + curIdx] = profiles[i].tempPresets[j].color;
            }

            manager.profile_index[i] = curIdx;
            curIdx += dataCount;
            //データ数とインデックスを記録
            manager.profile_count[i] = dataCount;


        }

        //プロファイルごとの見え方(1プロファイル1要素の並列配列)
        ApplyObserverProfiles();

        manager.skyMaterial = skyMaterial;

        //大気
        ApplyAtmosphere();
    }

    /// <summary>
    /// 塵円盤(すべての星系の diskDatas)のオブジェクトを中心天体の body の子として作り、Manager の *_disk 配列に書き込む。
    /// 半径・厚さは中心天体の半径に対する倍率(R を 1)にする(スケーリングで変わらない)。メッシュは Unity の単位立方体(±0.5)で、
    /// ローカルの大きさを (2 外側半径, 2 メッシュの半分の厚さ, 2 外側半径) にする(body の大きさが R なので、円盤の座標は R を 1 とした値になる)。
    /// メッシュの半分の厚さは、円盤の半分の厚さと外側半径 × diskMeshMinHalfThick の大きい方
    /// </summary>
    private void ApplyDisks()
    {
        var datas = new List<DiskData>();
        var hostTypes = new List<int>();
        var hostIndexes = new List<int>();

        if (diskMaterial == null)
        {
            if (src.diskDatas.Count > 0) { Debug.LogWarning("StarSystemImporter の「塵円盤のマテリアル」(diskMaterial)に、シェーダー StellarEngine/StEDisk の Material を設定してください(DiskAsset の材質 A / B に設定する DiskMaterialAsset とは別のものです)。円盤は作りません", this); }
        }
        else
        {
            foreach (var dd in src.diskDatas)
            {
                if (dd == null || dd.disk == null)
                {
                    Debug.LogWarning("塵円盤 " + (dd != null ? dd.name : "") + " の DiskAsset がないため、作りません");
                    continue;
                }
                int si = System.Array.IndexOf(manager.name_star, dd.hostBody);
                int pi = si >= 0 ? -1 : System.Array.IndexOf(manager.name_planet, dd.hostBody);
                if (si < 0 && pi < 0)
                {
                    Debug.LogWarning("塵円盤 " + dd.name + " の中心天体 " + dd.hostBody + " が見つからないため、作りません");
                    continue;
                }
                if (dd.disk.outerRadius <= dd.disk.innerRadius || dd.disk.outerRadius <= 0)
                {
                    Debug.LogWarning("塵円盤 " + dd.name + " の外側半径が内側半径以下のため、作りません");
                    continue;
                }
                if (dd.disk.lut1 == null || dd.disk.bakedLUT == null)
                {
                    Debug.LogWarning("塵円盤 " + dd.name + " の LUT1 または焼き込んだ LUT がないため、作りません(DiskAsset のメニュー「LUT を焼き込む」)");
                    continue;
                }
                if (!dd.disk.IsLUTUpToDate())
                {
                    Debug.LogWarning("塵円盤 " + dd.name + " の焼き込んだ LUT が LUT1・LUT2 と揃っていません。DiskAsset のメニュー「LUT を焼き込む」で焼き直してください");
                }
                datas.Add(dd);
                hostTypes.Add(si >= 0 ? (int)PlanetParentTypes.Star : (int)PlanetParentTypes.Planet);
                hostIndexes.Add(si >= 0 ? si : pi);
            }
        }

        int n = datas.Count;
        manager.name_disk = new string[n];
        manager.mesh_disk = new MeshRenderer[n];
        manager.hostType_disk = new int[n];
        manager.hostIndex_disk = new int[n];
        manager.tilt_disk = new Quaternion[n];
        manager.shape_disk = new Vector4[n];
        manager.tint_disk = new Color[n];
        manager.tempRange_disk = new Vector2[n];
        manager.lutProfile_disk = new Texture2D[n];
        manager.lutBaked_disk = new Texture2D[n];
        manager.matA0_disk = new Vector4[n];
        manager.matA1_disk = new Vector4[n];
        manager.matA2_disk = new Vector4[n];
        manager.matB0_disk = new Vector4[n];
        manager.matB1_disk = new Vector4[n];
        manager.matB2_disk = new Vector4[n];

        Mesh cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");

        for (int d = 0; d < n; d++)
        {
            DiskData dd = datas[d];
            DiskAsset disk = dd.disk;
            bool isStar = hostTypes[d] == (int)PlanetParentTypes.Star;
            int h = hostIndexes[d];
            GameObject hostBody = isStar ? manager.body_star[h] : manager.body_planet[h];
            double hostRad = isStar ? manager.rad_star[h] : manager.rad_planet[h]; //スケール済み km

            //R(中心天体の半径)に対する倍率。厚さに下限は付けない(真横から見たときに消えるように)
            float inner = (float)(disk.innerRadius * scale / hostRad);
            float outer = (float)(disk.outerRadius * scale / hostRad);
            float halfThick = Mathf.Max((float)(disk.thickness * 0.5 * scale / hostRad), 0f);

            var obj = new GameObject(string.IsNullOrEmpty(dd.name) ? hostBody.name + "_disk" : dd.name);
            obj.transform.SetParent(hostBody.transform, false);
            obj.transform.localPosition = Vector3.zero;
            obj.transform.localRotation = Quaternion.identity;
            //メッシュは円盤より厚くする(横から見たときに細すぎて画素に掛からず消えるのを防ぐ。シェーダーは箱の縦横比を行列から読み、円盤の厚さは shape_disk で渡す)
            float meshHalf = Mathf.Max(halfThick, outer * diskMeshMinHalfThick);
            obj.transform.localScale = new Vector3(2f * outer, 2f * meshHalf, 2f * outer);
            var mf = obj.AddComponent<MeshFilter>();
            mf.sharedMesh = cube;
            var mr = obj.AddComponent<MeshRenderer>();
            mr.sharedMaterial = diskMaterial;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

            manager.name_disk[d] = obj.name;
            manager.mesh_disk[d] = mr;
            manager.hostType_disk[d] = hostTypes[d];
            manager.hostIndex_disk[d] = h;
            manager.tilt_disk[d] = Quaternion.Euler(0f, dd.ascendingNode, 0f) * Quaternion.Euler(dd.inclination, 0f, 0f);
            manager.shape_disk[d] = new Vector4(inner, outer, halfThick, disk.opticalDepthScale);
            manager.tint_disk[d] = disk.tint;
            manager.tempRange_disk[d] = new Vector2(disk.temperatureMin, disk.temperatureMax);
            manager.lutProfile_disk[d] = disk.lut1;
            manager.lutBaked_disk[d] = disk.bakedLUT;

            Vector4 v0, v1, v2;
            DiskMaterialVectors(disk.materialA, out v0, out v1, out v2);
            manager.matA0_disk[d] = v0; manager.matA1_disk[d] = v1; manager.matA2_disk[d] = v2;
            DiskMaterialVectors(disk.materialB, out v0, out v1, out v2);
            manager.matB0_disk[d] = v0; manager.matB1_disk[d] = v1; manager.matB2_disk[d] = v2;
        }
    }

    //塵円盤の材質を StEDisk.shader の _MatA0～2 / _MatB0～2 の形にする(未設定なら白・等方散乱・発光なし・昇華しない)
    private void DiskMaterialVectors(DiskMaterialAsset m, out Vector4 v0, out Vector4 v1, out Vector4 v2)
    {
        if (m == null)
        {
            v0 = new Vector4(1f, 1f, 1f, 0f);
            v1 = new Vector4(0f, 1f, 0f, 0f);
            v2 = Vector4.zero;
            return;
        }
        v0 = new Vector4(m.albedo.r, m.albedo.g, m.albedo.b, m.phaseG);
        v1 = new Vector4(m.oppositionStrength, m.oppositionWidth * Mathf.Deg2Rad, m.emissivity, m.sublimationTemperature);
        v2 = new Vector4(m.emissionColor.r, m.emissionColor.g, m.emissionColor.b, m.sublimationFade);
    }

    /// <summary>
    /// 大気(AtmosphereAsset)の値を StarSystemManager に書き込む。
    /// 天体ごとの大気：惑星の PlanetData.atmosphere、未設定なら atmosphereOverride。同じ Asset を使う天体は 1 つの大気の番号を共有し、
    /// Manager の *_atm 配列(吸収層は *_atmLayer に平坦化し、layerIndex_atm・layerCount_atm で区切る)と atmIndex_planet に展開する。
    /// 実行中は、観測者の天体が変わると Manager の ApplyObsAtmosphere が今の大気を切り替える。
    /// 今の大気(atm*・absorb*_layer)には、観測者の天体の大気(なければ atmosphereOverride)を書き込む。どれもなければ Manager の今の値のまま。
    /// 吸収層は空の要素を除いて最大 MAX_ABSORB_LAYER(4)層
    /// </summary>
    private void ApplyAtmosphere()
    {
        if (manager == null) { return; }

        Undo.RecordObject(manager, "Apply Atmosphere");

        //惑星ごとの大気を決め、使う Asset を重複なしで並べる
        int planetCount = manager.name_planet != null ? manager.name_planet.Length : 0;
        List<AtmosphereAsset> atms = new List<AtmosphereAsset>();
        manager.atmIndex_planet = new int[planetCount];
        for (int i = 0; i < planetCount; i++)
        {
            AtmosphereAsset atm = GetPlanetAtmosphere(manager.name_planet[i]);
            if (atm == null) { manager.atmIndex_planet[i] = -1; continue; }
            int a = atms.IndexOf(atm);
            if (a < 0) { a = atms.Count; atms.Add(atm); }
            manager.atmIndex_planet[i] = a;
        }

        //宇宙から見た惑星に描く大気(PlanetData.atmosphere を設定した天体だけ。atmosphereOverride は使わない)
        manager.atmIndexBody_planet = new int[planetCount];
        for (int i = 0; i < planetCount; i++)
        {
            AtmosphereAsset own = GetPlanetOwnAtmosphere(manager.name_planet[i]);
            manager.atmIndexBody_planet[i] = own != null ? atms.IndexOf(own) : -1;
        }

        int atmCount = atms.Count;
        manager.name_atm = new string[atmCount];
        manager.scaleHeight_atm = new float[atmCount];
        manager.planetRadius_atm = new float[atmCount];
        manager.zenithOpticalDepth_atm = new Vector3[atmCount];
        manager.mieRatio_atm = new float[atmCount];
        manager.mieG_atm = new float[atmCount];
        manager.lut_atm = new Texture2D[atmCount];
        manager.density_atm = new float[atmCount];
        manager.lutBrightness_atm = new float[atmCount];
        manager.layerScatterBrightness_atm = new float[atmCount];
        manager.isUseLayerScatter_atm = new bool[atmCount];
        manager.layerIndex_atm = new int[atmCount];
        manager.layerCount_atm = new int[atmCount];

        List<AbsorbLayerAsset> allLayers = new List<AbsorbLayerAsset>();
        for (int a = 0; a < atmCount; a++)
        {
            AtmosphereAsset atm = atms[a];
            WarnAtmosphereLUT(atm);

            manager.name_atm[a] = atm.name;
            manager.scaleHeight_atm[a] = atm.scaleHeight;
            manager.planetRadius_atm[a] = atm.planetRadius;
            manager.zenithOpticalDepth_atm[a] = atm.zenithOpticalDepth;
            manager.mieRatio_atm[a] = atm.mieRatio;
            manager.mieG_atm[a] = atm.mieG;
            manager.lut_atm[a] = atm.lut;
            manager.density_atm[a] = atm.density;
            manager.lutBrightness_atm[a] = atm.lutBrightness;
            manager.layerScatterBrightness_atm[a] = atm.layerScatterBrightness;
            manager.isUseLayerScatter_atm[a] = atm.isUseLayerScatter;

            List<AbsorbLayerAsset> layers = GetAbsorbLayers(atm);
            manager.layerIndex_atm[a] = allLayers.Count;
            manager.layerCount_atm[a] = layers.Count;
            allLayers.AddRange(layers);
        }

        int layerTotal = allLayers.Count;
        manager.absorbBottom_atmLayer = new float[layerTotal];
        manager.absorbTop_atmLayer = new float[layerTotal];
        manager.absorbTau_atmLayer = new Vector3[layerTotal];
        manager.absorbSoftBottom_atmLayer = new float[layerTotal];
        manager.absorbSoftTop_atmLayer = new float[layerTotal];
        manager.absorbAlbedo_atmLayer = new Vector3[layerTotal];
        manager.absorbG_atmLayer = new float[layerTotal];
        for (int k = 0; k < layerTotal; k++)
        {
            manager.absorbBottom_atmLayer[k] = allLayers[k].bottom;
            manager.absorbTop_atmLayer[k] = allLayers[k].top;
            manager.absorbTau_atmLayer[k] = allLayers[k].tau;
            manager.absorbSoftBottom_atmLayer[k] = allLayers[k].softBottom;
            manager.absorbSoftTop_atmLayer[k] = allLayers[k].softTop;
            manager.absorbAlbedo_atmLayer[k] = allLayers[k].albedo;
            manager.absorbG_atmLayer[k] = allLayers[k].phaseG;
        }

        //今の大気(観測者の天体の大気。フリーモードなどでは atmosphereOverride)
        AtmosphereAsset current = GetPlanetAtmosphere(manager.GetObsBodyName());
        if (current != null)
        {
            if (!atms.Contains(current)) { WarnAtmosphereLUT(current); }
            WriteCurrentAtmosphere(current);
        }
        manager.SetAtmCurrentIndex(current != null ? atms.IndexOf(current) : -1);

        EditorUtility.SetDirty(manager);
        Debug.Log("StE_Importer: 天体ごとの大気を書き込みました(大気 " + atmCount + " 種類、吸収層 計 " + layerTotal + " 層)"
            + (current != null ? "。今の大気: " + current.name : "。今の大気は Manager の値のまま"));

        ApplyClouds();
    }

    /// <summary>
    /// 雲(CloudAsset)の値を StarSystemManager に書き込む。惑星の PlanetData.cloud(未設定なら雲なし)。
    /// 同じ Asset を使う天体は 1 つの雲の番号を共有し、Manager の *_cloud 配列と cloudIndex_planet(-1 は雲なし)に展開する。
    /// 実行中は、観測者の天体が変わると Manager の ApplyObsCloud が今の雲を切り替える
    /// </summary>
    private void ApplyClouds()
    {
        if (manager == null) { return; }

        Undo.RecordObject(manager, "Apply Clouds");

        int planetCount = manager.name_planet != null ? manager.name_planet.Length : 0;
        List<CloudAsset> clouds = new List<CloudAsset>();
        manager.cloudIndex_planet = new int[planetCount];
        for (int i = 0; i < planetCount; i++)
        {
            CloudAsset cloud = GetPlanetCloud(manager.name_planet[i]);
            if (cloud == null) { manager.cloudIndex_planet[i] = -1; continue; }
            int c = clouds.IndexOf(cloud);
            if (c < 0) { c = clouds.Count; clouds.Add(cloud); }
            manager.cloudIndex_planet[i] = c;
        }

        int cloudCount = clouds.Count;
        manager.name_cloud = new string[cloudCount];
        manager.map_cloud = new Texture2D[cloudCount];
        manager.shape_cloud = new Vector4[cloudCount];
        manager.cover_cloud = new Vector4[cloudCount];
        manager.scatter_cloud = new Vector4[cloudCount];
        manager.light_cloud = new Vector4[cloudCount];
        manager.wind_cloud = new Vector2[cloudCount];
        manager.form_cloud = new Vector4[cloudCount];
        manager.skew_cloud = new Vector4[cloudCount];
        for (int c = 0; c < cloudCount; c++)
        {
            CloudAsset cloud = clouds[c];
            if (cloud.map == null)
            {
                Debug.LogWarning("StE_Importer: 雲 " + cloud.name + " の雲マップがありません(雲マップのない雲は描きません)");
            }
            //焼き込んだ雲マップ(値・値の 2 乗)があればそれを使い、form_cloud.w = 1 でシェーダーに知らせる(ミップで読んだ範囲のばらつきで閾値の幅を広げる)
            bool isBaked = cloud.map != null && cloud.IsMapBakeUpToDate();
            if (cloud.map != null && !isBaked)
            {
                Debug.LogWarning("StE_Importer: 雲 " + cloud.name + " の雲マップが焼き込まれていないか古いです。CloudAsset のメニュー「雲マップを焼き込む」で焼いてください(焼くまでは遠く・水平に近い視線で雲が薄くなります)");
            }

            //高さ(下端 < 上端。縁の幅は層の厚さの半分まで)
            float bottom = cloud.bottom;
            float top = Mathf.Max(cloud.top, bottom + 0.001f);
            float halfThick = (top - bottom) * 0.5f;
            float softBottom = Mathf.Clamp(cloud.softBottom, 0f, halfThick);
            float softTop = Mathf.Clamp(cloud.softTop, 0f, halfThick);

            //風：北から東回りの向き → ワールドの xz(北はワールドの -z、東は -x。空の地表 GroundUV と同じ向き)、km/h → km/s
            float dir = cloud.windDirection * Mathf.Deg2Rad;
            float speed = cloud.windSpeed / 3600f;

            manager.name_cloud[c] = cloud.name;
            manager.map_cloud[c] = isBaked ? cloud.bakedMap : cloud.map;
            manager.shape_cloud[c] = new Vector4(bottom, top, softBottom, softTop);
            manager.cover_cloud[c] = new Vector4(Mathf.Clamp01(cloud.coverage), Mathf.Max(cloud.edgeWidth, 0.001f), Mathf.Max(cloud.opticalDepth, 0f), Mathf.Max(cloud.tileSize, 0.001f));
            manager.scatter_cloud[c] = new Vector4(Mathf.Clamp01(cloud.albedo.x), Mathf.Clamp01(cloud.albedo.y), Mathf.Clamp01(cloud.albedo.z), Mathf.Clamp(cloud.phaseG, -0.99f, 0.99f));
            manager.light_cloud[c] = new Vector4(Mathf.Clamp01(cloud.isotropicRatio), Mathf.Max(cloud.ambientScale, 0f), Mathf.Max(cloud.maxDistance, 0.001f), 0f);
            manager.wind_cloud[c] = new Vector2(-Mathf.Sin(dir) * speed, -Mathf.Cos(dir) * speed);
            manager.form_cloud[c] = new Vector4(Mathf.Clamp01(cloud.roundness), Mathf.Clamp01(cloud.topNoise), Mathf.Max(cloud.topNoiseSize, 0.001f), isBaked ? 1f : 0f);
            //高さによるずれ：向きは風と同じ換算(北はワールドの -z、東は -x)。x・y は下端から上端までのずれ km(ワールドの x, z)、z は揺れの量 km、w は揺れの波長 km
            float skewDir = cloud.skewDirection * Mathf.Deg2Rad;
            manager.skew_cloud[c] = new Vector4(-Mathf.Sin(skewDir) * cloud.skewDistance, -Mathf.Cos(skewDir) * cloud.skewDistance,
                Mathf.Max(cloud.swayAmplitude, 0f), Mathf.Max(cloud.swayWavelength, 0.01f));
        }
        manager.ResetCloudCurrent();

        EditorUtility.SetDirty(manager);
        Debug.Log("StE_Importer: 天体ごとの雲を書き込みました(雲 " + cloudCount + " 種類)");
    }

    //惑星の雲(PlanetData.cloud)。未設定・惑星が見つからなければ null
    private CloudAsset GetPlanetCloud(string planetName)
    {
        if (!string.IsNullOrEmpty(planetName) && src != null)
        {
            foreach (var pd in src.planetDatas)
            {
                if (pd != null && pd.name == planetName && pd.cloud != null) { return pd.cloud; }
            }
        }
        return null;
    }

    //惑星の大気。PlanetData.atmosphere、未設定(または惑星が見つからない)なら atmosphereOverride
    private AtmosphereAsset GetPlanetAtmosphere(string planetName)
    {
        AtmosphereAsset own = GetPlanetOwnAtmosphere(planetName);
        return own != null ? own : atmosphereOverride;
    }

    //惑星自身の大気(PlanetData.atmosphere)。未設定・惑星が見つからなければ null
    private AtmosphereAsset GetPlanetOwnAtmosphere(string planetName)
    {
        if (!string.IsNullOrEmpty(planetName) && src != null)
        {
            foreach (var pd in src.planetDatas)
            {
                if (pd != null && pd.name == planetName && pd.atmosphere != null) { return pd.atmosphere; }
            }
        }
        return null;
    }

    //LUT がない・古いときに警告する
    private void WarnAtmosphereLUT(AtmosphereAsset atm)
    {
        if (atm.lut == null)
        {
            Debug.LogWarning("StE_Importer: 大気 " + atm.name + " の LUT がありません。Asset のメニュー「LUT を焼き込む」で作ってください(空のマテリアルの LUT のまま使います)");
        }
        else if (!atm.IsLUTUpToDate())
        {
            Debug.LogWarning("StE_Importer: 大気 " + atm.name + " の LUT が今の値で焼き込まれていません。Asset のメニュー「LUT を焼き込む」で焼き直してください");
        }
    }

    //吸収層(空の要素は除き、最大 MAX_ABSORB_LAYER 層)
    private List<AbsorbLayerAsset> GetAbsorbLayers(AtmosphereAsset atm)
    {
        const int MAX_ABSORB_LAYER = 4; //StarSystemManager.MAX_ABSORB_LAYER・シェーダーの #define と揃える

        List<AbsorbLayerAsset> layers = new List<AbsorbLayerAsset>();
        if (atm.absorbLayers != null)
        {
            foreach (AbsorbLayerAsset layer in atm.absorbLayers)
            {
                if (layer != null) { layers.Add(layer); }
            }
        }
        if (layers.Count > MAX_ABSORB_LAYER)
        {
            Debug.LogWarning("StE_Importer: 大気 " + atm.name + " の吸収層が " + MAX_ABSORB_LAYER + " 層を超えています。先頭の " + MAX_ABSORB_LAYER + " 層だけを使います");
            layers.RemoveRange(MAX_ABSORB_LAYER, layers.Count - MAX_ABSORB_LAYER);
        }
        return layers;
    }

    //今の大気(Manager の atm*・absorb*_layer)と、空のマテリアルの _LAYER_SCATTER を書き込む
    private void WriteCurrentAtmosphere(AtmosphereAsset atm)
    {
        manager.isAtmImported = true;
        manager.atmScaleHeight = atm.scaleHeight;
        manager.atmPlanetRadius = atm.planetRadius;
        manager.atmZenithOpticalDepth = atm.zenithOpticalDepth;
        manager.atmMieRatio = atm.mieRatio;
        manager.atmMieG = atm.mieG;
        manager.atmLUT = atm.lut;
        manager.atmOpacity = atm.density;
        manager.atmLutBrightness = atm.lutBrightness;
        manager.atmLayerScatterBrightness = atm.layerScatterBrightness;
        manager.isUseLayerScatter = atm.isUseLayerScatter;

        //消散層の散乱のキーワードを空のマテリアルに設定する(Manager の isUseLayerScatter と揃える)
        Material sky = skyMaterial != null ? skyMaterial : RenderSettings.skybox;
        if (sky != null)
        {
            Undo.RecordObject(sky, "Apply Atmosphere");
            sky.SetFloat("_LayerScatter", atm.isUseLayerScatter ? 1f : 0f);
            if (atm.isUseLayerScatter) { sky.EnableKeyword("_LAYER_SCATTER"); }
            else { sky.DisableKeyword("_LAYER_SCATTER"); }
            EditorUtility.SetDirty(sky);
        }
        else if (atm.isUseLayerScatter)
        {
            Debug.LogWarning("StE_Importer: 空のマテリアルが見つからないため、Layer Scatter のキーワードを設定できませんでした。マテリアルの Layer Scatter を ON にしてください");
        }

        List<AbsorbLayerAsset> layers = GetAbsorbLayers(atm);
        int n = layers.Count;
        manager.absorbBottom_layer = new float[n];
        manager.absorbTop_layer = new float[n];
        manager.absorbTau_layer = new Vector3[n];
        manager.absorbSoftBottom_layer = new float[n];
        manager.absorbSoftTop_layer = new float[n];
        manager.absorbAlbedo_layer = new Vector3[n];
        manager.absorbG_layer = new float[n];
        for (int i = 0; i < n; i++)
        {
            manager.absorbBottom_layer[i] = layers[i].bottom;
            manager.absorbTop_layer[i] = layers[i].top;
            manager.absorbTau_layer[i] = layers[i].tau;
            manager.absorbSoftBottom_layer[i] = layers[i].softBottom;
            manager.absorbSoftTop_layer[i] = layers[i].softTop;
            manager.absorbAlbedo_layer[i] = layers[i].albedo;
            manager.absorbG_layer[i] = layers[i].phaseG;
        }
    }

    /// <summary>
    /// 親天体の名前からタイプとインデックスを検索する。
    /// </summary>
    /// <param name="parentName"></param>
    /// <param name="parentIndex"></param>
    /// <returns></returns>
    //入力タイプに応じて周期を秒に換算する
    private double PeriodToSeconds(double value, PeriodType type)
    {
        switch (type)
        {
            case PeriodType.hour:
                return value * HOUR2SEC;
            case PeriodType.year:
                return value * YEAR2DAY * DAY2SEC;
            default:
                return value * DAY2SEC;
        }
    }

    //表面重力(m/s^2)。質量 kg・半径 km はスケーリング前の値を渡す
    private double CalcSurfaceGravity(double mass, double rad)
    {
        if (rad <= 0) { return 0; }
        return GRAVITY * mass / (rad * rad) * 1000d; //km/s^2 → m/s^2
    }

    //ケプラーの第3法則 T = 2π√(a^3 / G(M+m)) で公転周期(秒)を求める
    //軌道長半径はscale倍、質量はscale^3倍されているので、スケーリング後の値のまま計算しても周期は変わらない
    private double CalcOrbitalPeriod(Planet planet)
    {
        //主星が共通重心なら、中の天体の質量の合計
        double parentMass = GetScaledMass(planet.parentType, planet.parentIndex, 0);
        return CalcKeplerPeriod(planet.semiMajorAxis, parentMass + planet.mass, planet.name);
    }

    //ケプラーの第3法則 T = 2π√(a^3 / GM) (aはkm、Mはkg。どちらもスケーリング後の値でよい)。求められなければ0
    private double CalcKeplerPeriod(double semiMajorAxis, double totalMass, string bodyName)
    {
        double a = System.Math.Abs(semiMajorAxis);
        if (a <= 0 || totalMass <= 0)
        {
            Debug.LogWarning(bodyName + " の公転周期を求められないため、公転させません (軌道長半径と主星の質量を確認してください)");
            return 0;
        }
        return 2 * System.Math.PI * System.Math.Sqrt(a * a * a / (GRAVITY * totalMass));
    }

    public PlanetParentTypes SearchParent(string parentName, out int parentIndex)
    {
        bool isFound = false;

        parentIndex = FindStarIndex(parentName);

        if (parentIndex != -1)
        {
            isFound = true;
            return PlanetParentTypes.Star;
        }

        parentIndex = FindPlanetIndex(parentName);

        if (parentIndex != -1)
        {
            isFound = true;
            return PlanetParentTypes.Planet;
        }

        //共通重心(連星の周りを回る惑星)
        parentIndex = FindBaryIndex(parentName);

        if (parentIndex != -1)
        {
            isFound = true;
            return PlanetParentTypes.BaryCenter;
        }

        //見つからなければ、同じ星系の最初の天体にする
        int sys = Mathf.Max(searchSys, 0);

        //恒星があるか判定、なければ惑星を主星に
        if (src.starEnd[sys] > src.starStart[sys])
        {
            parentIndex = src.starStart[sys];
            Debug.Log($"恒星「{parentName}」は存在しないため、星系の主星にフォールバックしました");
            return PlanetParentTypes.Star;
        }
        else
        {
            parentIndex = src.planetStart[sys];
            Debug.Log($"惑星「{parentName}」は存在しないため、星系の主星にフォールバックしました");
            return PlanetParentTypes.Planet;
        }
    }

    private int FindStarIndex(string name)
    {
        int end = searchSys < 0 ? src.starDatas.Count : src.starEnd[searchSys];
        for (int i = searchSys < 0 ? 0 : src.starStart[searchSys]; i < end; i++)
        {
            if (src.starDatas[i].name == name)
            {
                return i;
            }
        }

        Debug.Log(name + "は見つかりませんでした");
        return -1;
    }

    private int FindPlanetIndex(string name)
    {
        int end = searchSys < 0 ? src.planetDatas.Count : src.planetEnd[searchSys];
        for (int i = searchSys < 0 ? 0 : src.planetStart[searchSys]; i < end; i++)
        {
            if (src.planetDatas[i].name == name)
            {
                return i;
            }

        }

        Debug.Log(name + "は見つかりませんでした");
        return -1;

    }

    /// <summary>
    /// lightSourceBodyName から lightSourceType(0:恒星 1:惑星) と lightSourceIndex を求める。見つからない天体は光源から除外する。
    /// </summary>
    /// <param name="pl">対象の惑星</param>
    private void ResolveLightSources(Planet pl)
    {
        var names = new List<string>();
        var types = new List<int>();
        var indexes = new List<int>();

        foreach (var bodyName in pl.lightSourceBodyName)
        {
            int idx = FindStarIndex(bodyName);
            if (idx != -1)
            {
                names.Add(bodyName);
                types.Add((int)PlanetParentTypes.Star);
                indexes.Add(idx);
                continue;
            }

            idx = FindPlanetIndex(bodyName);
            if (idx != -1)
            {
                names.Add(bodyName);
                types.Add((int)PlanetParentTypes.Planet);
                indexes.Add(idx);
                continue;
            }

            //共通重心なら、中の恒星すべて(重い順)
            idx = FindBaryIndex(bodyName);
            if (idx != -1)
            {
                foreach (int starIdx in GetStarsInBary(idx))
                {
                    if (names.Contains(stars[starIdx].name)) { continue; } //すでに光源にある恒星は重ねない
                    names.Add(stars[starIdx].name);
                    types.Add((int)PlanetParentTypes.Star);
                    indexes.Add(starIdx);
                }
                continue;
            }

            Debug.LogWarning(pl.name + " の光源「" + bodyName + "」が見つからないため、光源から除外しました");
        }

        pl.lightSourceBodyName = names.ToArray();
        pl.lightSourceType = types.ToArray();
        pl.lightSourceIndex = indexes.ToArray();
    }

    /// <summary>
    /// 光点・光芒のビルボード(prefab)を天体本体の子として作り、MeshRenderer を返す。prefab が未設定なら null。
    /// 本体と一緒に破棄・非表示になる。位置と大きさはシェーダー側で決めるので、ローカル座標は原点にする。
    /// </summary>
    /// <param name="prefab">pointObj または spikeObj</param>
    /// <param name="body">天体本体</param>
    /// <param name="suffix">オブジェクト名の末尾("_point" など)</param>
    private MeshRenderer CreateBillboard(GameObject prefab, GameObject body, string suffix)
    {
        if (prefab == null) { return null; }

        var obj = Instantiate(prefab, body.transform, false);
        obj.name = body.name + suffix;
        obj.transform.localPosition = Vector3.zero;
        obj.transform.localRotation = Quaternion.identity;

        var mesh = obj.GetComponent<MeshRenderer>();
        if (mesh == null) { Debug.LogWarning("ビルボードのオブジェクトに MeshRenderer がありません: " + prefab.name); }
        return mesh;
    }

    /// <summary>
    /// PSFを使わない天体の回折スパイクに、テクスチャを使わないバリアントのマテリアル(spikeMaterialNoPSF)を割り当てる。
    /// PSFを使う天体はプレハブのマテリアル(UsePSF を ON にしたもの)のままにする。
    /// </summary>
    private void ApplySpikeMaterial(MeshRenderer spike, bool isUsePSF)
    {
        if (spike == null || isUsePSF || spikeMaterialNoPSF == null) { return; }
        spike.sharedMaterial = spikeMaterialNoPSF;
    }

    /// <summary>
    /// occluderBodyName から遮蔽する天体(惑星番号)を求める。
    /// 未設定なら、衛星は主星、惑星は半径が最大の衛星を使う。isUseOcclusion が false なら空にする。
    /// </summary>
    /// <param name="pl">対象の惑星</param>
    private void ResolveOccluders(Planet pl)
    {
        var indexes = new List<int>();

        if (!pl.isUseOcclusion)
        {
            pl.occluderIndex = indexes.ToArray();
            return;
        }

        if (pl.occluderBodyName != null && pl.occluderBodyName.Length > 0)
        {
            foreach (var bodyName in pl.occluderBodyName)
            {
                int idx = FindPlanetIndex(bodyName);
                if (idx == -1 || idx == pl.index)
                {
                    Debug.LogWarning(pl.name + " の遮蔽天体「" + bodyName + "」が惑星・衛星に見つからないため、除外しました");
                    continue;
                }
                indexes.Add(idx);
            }
        }
        else if (pl.parentType == PlanetParentTypes.Planet)
        {
            //衛星: 主星
            if (pl.parentIndex != pl.index) { indexes.Add(pl.parentIndex); }
        }
        else
        {
            //惑星: 半径が最大の衛星
            int largest = -1;
            double largestRad = 0;
            foreach (var moon in planets)
            {
                if (moon.parentType != PlanetParentTypes.Planet || moon.parentIndex != pl.index || moon.index == pl.index) { continue; }
                if (largest == -1 || moon.rad > largestRad)
                {
                    largest = moon.index;
                    largestRad = moon.rad;
                }
            }
            if (largest != -1) { indexes.Add(largest); }
        }

        pl.occluderIndex = indexes.ToArray();
    }

    //---------------- 共通重心(連星) ----------------

    /// <summary>
    /// 共通重心(連星)を読み、中の天体A・Bに重心の周りの軌道を設定する。
    /// 天体A・Bは元の parentBody と軌道要素を無視して重心を親にする。重心からの軌道長半径は質量比で分け(天体Aは負にして、重心をはさんで天体Bの反対側に置く)、
    /// 離心率・近点引数は重心の設定を使い、公転周期は天体A・Bの質量の合計と相対軌道長半径からケプラーの第3法則で求める。
    /// </summary>
    private void ReadBaryCenters()
    {
        int count = src.baryCenterDatas.Count;
        barys = new BaryCenter[count];

        //名前・天体A・B・親を解決し、軌道要素を換算する
        for (int i = 0; i < count; i++)
        {
            searchSys = FindSystem(src.baryEnd, i); //天体A・B・親は同じ星系の中から探す
            var data = src.baryCenterDatas[i];
            var bary = new BaryCenter();
            bary.name = data.name;
            bary.index = i;

            string[] memberNames = { data.bodyA, data.bodyB };
            for (int k = 0; k < 2; k++)
            {
                PlanetParentTypes type;
                int index;
                if (FindBody(memberNames[k], out type, out index) && !(type == PlanetParentTypes.BaryCenter && index == i))
                {
                    bary.memberType[k] = type;
                    bary.memberIndex[k] = index;
                }
                else
                {
                    Debug.LogWarning("共通重心「" + data.name + "」の天体「" + memberNames[k] + "」が見つからないため、無視しました");
                }
            }

            //親: 別の共通重心に入っていればその重心、そうでなければ parentBody(空なら星系の原点)
            int memberBary = FindBaryOfMember(data.name);
            if (memberBary != -1 && memberBary != i)
            {
                bary.parentType = PlanetParentTypes.BaryCenter;
                bary.parentIndex = memberBary;
            }
            else if (!string.IsNullOrEmpty(data.parentBody))
            {
                PlanetParentTypes type;
                int index;
                if (FindBody(data.parentBody, out type, out index) && !(type == PlanetParentTypes.BaryCenter && index == i))
                {
                    bary.parentType = type;
                    bary.parentIndex = index;
                }
                else
                {
                    Debug.LogWarning("共通重心「" + data.name + "」の親天体「" + data.parentBody + "」が見つからないため、星系の原点に置きます");
                }
            }

            //親の周りの軌道(別の共通重心に入っているときは、後で上書きする)
            bary.semiMajorAxis = ToKm(data.parentSemiMajorAxis, data.parentSmaInputType) * scale;
            bary.eccentricity = data.parentEccentricity;
            bary.argOfPeri = data.parentArgOfPeri;
            bary.orbitalPeriod = PeriodToSeconds(data.parentOrbitalPeriod, data.parentPeriodInputType);

            //連星の軌道(天体Aと天体Bの相対軌道)
            bary.binarySemiMajorAxis = ToKm(data.relativeSemiMajorAxis, data.smaInputType) * scale;
            bary.binaryEccentricity = data.eccentricity;
            bary.binaryArgOfPeri = data.argOfPeri;

            barys[i] = bary;
        }
        searchSys = -1;

        //質量(天体A・Bの合計。共通重心の入れ子は再帰で合計する)
        foreach (var bary in barys)
        {
            bary.mass = GetScaledMass(PlanetParentTypes.BaryCenter, bary.index, 0);
        }

        //天体A・Bに重心の周りの軌道を設定する
        foreach (var bary in barys)
        {
            double massA = GetScaledMass(bary.memberType[0], bary.memberIndex[0], 0);
            double massB = GetScaledMass(bary.memberType[1], bary.memberIndex[1], 0);
            double total = massA + massB;
            double a = bary.binarySemiMajorAxis;

            bary.binaryPeriod = CalcKeplerPeriod(a, total, bary.name);

            //重心からの軌道長半径。天体Aは負にして、重心をはさんで天体Bの反対側に置く
            double smaA = total > 0 ? -a * massB / total : 0;
            double smaB = total > 0 ? a * massA / total : 0;
            SetMemberOrbit(bary, 0, smaA);
            SetMemberOrbit(bary, 1, smaB);
        }

        //親の周りの公転周期が0なら、親と重心の質量から求める(別の共通重心に入っている重心は設定済み)
        foreach (var bary in barys)
        {
            if (bary.parentIndex < 0 || bary.orbitalPeriod > 0 || FindBaryOfMember(bary.name) != -1) { continue; }
            double parentMass = GetScaledMass(bary.parentType, bary.parentIndex, 0);
            bary.orbitalPeriod = CalcKeplerPeriod(bary.semiMajorAxis, parentMass + bary.mass, bary.name);
        }

        //光源とみなす恒星(中の最も重い恒星。恒星がなければ親をたどった先の恒星)
        foreach (var bary in barys)
        {
            bary.rootStar = FindRootStar(PlanetParentTypes.BaryCenter, bary.index, 0);
        }
    }

    //共通重心の天体A(k=0)・天体B(k=1)に、重心の周りの軌道を設定する
    private void SetMemberOrbit(BaryCenter bary, int k, double semiMajorAxis)
    {
        int idx = bary.memberIndex[k];
        if (idx < 0) { return; }

        switch (bary.memberType[k])
        {
            case PlanetParentTypes.Star:
                var star = stars[idx];
                star.parentType = PlanetParentTypes.BaryCenter;
                star.parentIndex = bary.index;
                star.semiMajorAxis = semiMajorAxis;
                star.eccentricity = bary.binaryEccentricity;
                star.argOfPeri = bary.binaryArgOfPeri;
                star.orbitalPeriod = bary.binaryPeriod;
                break;

            case PlanetParentTypes.Planet:
                var planet = planets[idx];
                planet.parentType = PlanetParentTypes.BaryCenter;
                planet.parentIndex = bary.index;
                planet.semiMajorAxis = semiMajorAxis;
                planet.eccentricity = bary.binaryEccentricity;
                planet.argOfPeri = bary.binaryArgOfPeri;
                planet.orbitalPeriod = bary.binaryPeriod;
                break;

            case PlanetParentTypes.BaryCenter:
                var inner = barys[idx];
                inner.parentType = PlanetParentTypes.BaryCenter;
                inner.parentIndex = bary.index;
                inner.semiMajorAxis = semiMajorAxis;
                inner.eccentricity = bary.binaryEccentricity;
                inner.argOfPeri = bary.binaryArgOfPeri;
                inner.orbitalPeriod = bary.binaryPeriod;
                break;
        }
    }

    //軌道長半径を入力タイプに応じてkmに換算する(スケーリング前)
    private double ToKm(double value, SMAType type)
    {
        return type == SMAType.au ? value * AU : value;
    }

    //天体のスケーリング後の質量(kg)。共通重心は中の天体の合計。見つからなければ0
    private double GetScaledMass(PlanetParentTypes type, int index, int depth)
    {
        if (index < 0) { return 0; }
        switch (type)
        {
            case PlanetParentTypes.Star:
                return index < stars.Length ? stars[index].mass : 0;
            case PlanetParentTypes.Planet:
                return index < planets.Length ? planets[index].mass : 0;
            case PlanetParentTypes.BaryCenter:
                //循環参照で無限に再帰しないよう、重心の数で打ち切る
                if (barys == null || index >= barys.Length || depth > barys.Length) { return 0; }
                var bary = barys[index];
                return GetScaledMass(bary.memberType[0], bary.memberIndex[0], depth + 1)
                     + GetScaledMass(bary.memberType[1], bary.memberIndex[1], depth + 1);
        }
        return 0;
    }

    //天体名が天体A・Bとして入っている共通重心の番号。入っていなければ -1
    private int FindBaryOfMember(string bodyName)
    {
        if (string.IsNullOrEmpty(bodyName)) { return -1; }
        for (int i = 0; i < src.baryCenterDatas.Count; i++)
        {
            var data = src.baryCenterDatas[i];
            if (data.bodyA == bodyName || data.bodyB == bodyName) { return i; }
        }
        return -1;
    }

    //共通重心の名前から番号を返す。見つからなければ -1
    private int FindBaryIndex(string name)
    {
        if (string.IsNullOrEmpty(name)) { return -1; }
        int end = searchSys < 0 ? src.baryCenterDatas.Count : src.baryEnd[searchSys];
        for (int i = searchSys < 0 ? 0 : src.baryStart[searchSys]; i < end; i++)
        {
            if (src.baryCenterDatas[i].name == name) { return i; }
        }
        return -1;
    }

    //天体名から、タイプ(恒星・惑星・共通重心)と番号を求める。見つからなければ false
    private bool FindBody(string name, out PlanetParentTypes type, out int index)
    {
        type = PlanetParentTypes.Star;
        index = -1;
        if (string.IsNullOrEmpty(name)) { return false; }

        int starTo = searchSys < 0 ? src.starDatas.Count : src.starEnd[searchSys];
        for (int i = searchSys < 0 ? 0 : src.starStart[searchSys]; i < starTo; i++)
        {
            if (src.starDatas[i].name == name) { type = PlanetParentTypes.Star; index = i; return true; }
        }
        int planetTo = searchSys < 0 ? src.planetDatas.Count : src.planetEnd[searchSys];
        for (int i = searchSys < 0 ? 0 : src.planetStart[searchSys]; i < planetTo; i++)
        {
            if (src.planetDatas[i].name == name) { type = PlanetParentTypes.Planet; index = i; return true; }
        }
        index = FindBaryIndex(name);
        if (index != -1) { type = PlanetParentTypes.BaryCenter; return true; }
        return false;
    }

    //共通重心の中の恒星(入れ子の重心も含む)を、重い順に返す
    private List<int> GetStarsInBary(int baryIndex)
    {
        var result = new List<int>();
        CollectStarsInBary(baryIndex, result, 0);
        result.Sort((x, y) => stars[y].mass.CompareTo(stars[x].mass));
        return result;
    }

    private void CollectStarsInBary(int baryIndex, List<int> result, int depth)
    {
        if (barys == null || baryIndex < 0 || baryIndex >= barys.Length || depth > barys.Length) { return; }
        var bary = barys[baryIndex];
        for (int k = 0; k < 2; k++)
        {
            int idx = bary.memberIndex[k];
            if (idx < 0) { continue; }
            if (bary.memberType[k] == PlanetParentTypes.Star && !result.Contains(idx)) { result.Add(idx); }
            else if (bary.memberType[k] == PlanetParentTypes.BaryCenter) { CollectStarsInBary(idx, result, depth + 1); }
        }
    }

    //光源とみなす恒星を親をたどって求める。共通重心は中の最も重い恒星(なければさらに親をたどる)。見つからなければ -1
    private int FindRootStar(PlanetParentTypes type, int index, int depth)
    {
        if (index < 0 || depth > stars.Length + planets.Length + barys.Length) { return -1; }
        switch (type)
        {
            case PlanetParentTypes.Star:
                return index;
            case PlanetParentTypes.Planet:
                return FindRootStar(planets[index].parentType, planets[index].parentIndex, depth + 1);
            case PlanetParentTypes.BaryCenter:
                var inner = GetStarsInBary(index);
                if (inner.Count > 0) { return inner[0]; }
                return FindRootStar(barys[index].parentType, barys[index].parentIndex, depth + 1);
        }
        return -1;
    }

    /// <summary>
    /// lightReferenceBodys が未設定の惑星の光源を、親をたどって決める。
    /// 恒星に着いたらその恒星、共通重心に着いたら中の恒星すべて(重い順)を光源にする。途中の惑星(衛星から見た主星など)も、上の階層から順に光源に加える。
    /// </summary>
    private string[] ResolveDefaultLightSources(Planet pl)
    {
        var starNames = new List<string>();
        var planetNames = new List<string>(); //上の階層が先
        PlanetParentTypes type = pl.parentType;
        int index = pl.parentIndex;

        //循環参照で無限ループしないよう、天体の数で打ち切る
        int limit = stars.Length + planets.Length + barys.Length + 1;
        for (int n = 0; n < limit && index >= 0; n++)
        {
            if (type == PlanetParentTypes.Star)
            {
                if (index < stars.Length) { starNames.Add(stars[index].name); }
                break;
            }

            if (type == PlanetParentTypes.Planet)
            {
                if (index >= planets.Length) { break; }
                planetNames.Insert(0, planets[index].name);
                type = planets[index].parentType;
                index = planets[index].parentIndex;
                continue;
            }

            if (type == PlanetParentTypes.BaryCenter)
            {
                if (index >= barys.Length) { break; }
                var inner = GetStarsInBary(index);
                if (inner.Count > 0)
                {
                    foreach (int starIdx in inner) { starNames.Add(stars[starIdx].name); }
                    break;
                }
                //恒星のない重心(二重惑星など)は、さらに親をたどる
                type = barys[index].parentType;
                index = barys[index].parentIndex;
                continue;
            }

            break;
        }

        starNames.AddRange(planetNames);
        return starNames.ToArray();
    }

    /// <summary>
    /// 公転の計算順(親が先)を作り、Manager の orbitOrderType / orbitOrderIndex に入れる。
    /// 恒星・惑星・共通重心を、星系ごとに、親をたどって深さ優先で並べる(範囲は orbitStart_sys / orbitEnd_sys)。親子関係が循環していれば警告する。
    /// </summary>
    private void BuildOrbitOrder()
    {
        var stateStar = new int[stars.Length]; //0:未訪問 1:訪問中 2:済み
        var statePlanet = new int[planets.Length];
        var stateBary = new int[barys.Length];
        var types = new List<int>();
        var indexes = new List<int>();

        int n = src.names.Count;
        manager.orbitStart_sys = new int[n];
        manager.orbitEnd_sys = new int[n];
        for (int s = 0; s < n; s++)
        {
            manager.orbitStart_sys[s] = types.Count;
            for (int i = src.baryStart[s]; i < src.baryEnd[s]; i++) { VisitOrbit(PlanetParentTypes.BaryCenter, i, stateStar, statePlanet, stateBary, types, indexes); }
            for (int i = src.starStart[s]; i < src.starEnd[s]; i++) { VisitOrbit(PlanetParentTypes.Star, i, stateStar, statePlanet, stateBary, types, indexes); }
            for (int i = src.planetStart[s]; i < src.planetEnd[s]; i++) { VisitOrbit(PlanetParentTypes.Planet, i, stateStar, statePlanet, stateBary, types, indexes); }
            manager.orbitEnd_sys[s] = types.Count;
        }

        manager.orbitOrderType = types.ToArray();
        manager.orbitOrderIndex = indexes.ToArray();
    }

    private void VisitOrbit(PlanetParentTypes type, int index, int[] stateStar, int[] statePlanet, int[] stateBary, List<int> types, List<int> indexes)
    {
        int[] state = null;
        PlanetParentTypes parentType = PlanetParentTypes.Star;
        int parentIndex = -1;
        string bodyName = "";

        switch (type)
        {
            case PlanetParentTypes.Star:
                state = stateStar;
                if (index >= 0 && index < stars.Length) { parentType = stars[index].parentType; parentIndex = stars[index].parentIndex; bodyName = stars[index].name; }
                break;
            case PlanetParentTypes.Planet:
                state = statePlanet;
                if (index >= 0 && index < planets.Length) { parentType = planets[index].parentType; parentIndex = planets[index].parentIndex; bodyName = planets[index].name; }
                break;
            case PlanetParentTypes.BaryCenter:
                state = stateBary;
                if (index >= 0 && index < barys.Length) { parentType = barys[index].parentType; parentIndex = barys[index].parentIndex; bodyName = barys[index].name; }
                break;
        }

        if (state == null || index < 0 || index >= state.Length || state[index] == 2) { return; }
        if (state[index] == 1)
        {
            Debug.LogWarning("公転の親子関係が循環しています: " + bodyName);
            return;
        }

        state[index] = 1;
        VisitOrbit(parentType, parentIndex, stateStar, statePlanet, stateBary, types, indexes); //親を先に並べる
        state[index] = 2;

        types.Add((int)type);
        indexes.Add(index);
    }

    /// <summary>
    /// 観測者プロファイルの見え方(白の基準・感度・暗所視境界・明順応限界・ダイナミックレンジ・瞳孔・順応・測光・プルキンエ現象・残像)を、
    /// Manager の profile_* の並列配列(プロファイルごとに1要素。番号は currentPresetIndex)に書き込む。
    /// 瞳孔の形は ObserverProfile.GetSpikeShape で回折スパイクの本数と回転角に変換する(本数0は光条なし)
    /// </summary>
    private void ApplyObserverProfiles()
    {
        int n = profiles.Length;

        manager.profile_whiteTeff = new float[n];
        manager.profile_sensitivity = new float[n];
        manager.profile_scotopicLx = new float[n];
        manager.profile_photopicLx = new float[n];
        manager.profile_dynamicRange = new float[n];
        manager.profile_spikeCount = new int[n];
        manager.profile_spikeAngle = new float[n];
        manager.profile_spikeWidthMin = new float[n];
        manager.profile_spikeWidthExponent = new float[n];
        manager.profile_resolvingPower = new float[n];
        manager.profile_psf = new Texture2D[n];
        manager.profile_adaptBrightTime = new float[n];
        manager.profile_adaptDarkTime = new float[n];
        manager.profile_meteringMode = new int[n];
        manager.profile_meteringAngle = new float[n];
        manager.profile_meteringSourceGain = new float[n];
        manager.profile_purkinjeStrength = new float[n];
        manager.profile_purkinjeTint = new Color[n];
        manager.profile_purkinjeRange = new float[n];
        manager.profile_afterimageDepth = new float[n];
        manager.profile_afterimageBuildTime = new float[n];
        manager.profile_afterimageRecoveryTime = new float[n];

        for (int i = 0; i < n; i++)
        {
            ObserverProfile p = profiles[i];
            if (p == null)
            {
                Debug.LogWarning("StarSystemImporter: 観測者プロファイル " + i + " 番が未設定です。既定の値を使います");
                p = ScriptableObject.CreateInstance<ObserverProfile>();
            }

            manager.profile_whiteTeff[i] = p.whiteTeff;
            manager.profile_sensitivity[i] = p.sensitivity;
            manager.profile_scotopicLx[i] = p.scotopicLx;
            manager.profile_photopicLx[i] = p.photopicLx;
            manager.profile_dynamicRange[i] = p.dynamicRange;

            int spikeCount;
            float spikeAngle;
            p.GetSpikeShape(out spikeCount, out spikeAngle);
            manager.profile_spikeCount[i] = spikeCount;
            manager.profile_spikeAngle[i] = spikeAngle;
            manager.profile_spikeWidthMin[i] = p.spikeWidthMin;
            manager.profile_spikeWidthExponent[i] = p.spikeWidthExponent;
            manager.profile_resolvingPower[i] = p.resolvingPower;
            manager.profile_psf[i] = p.psfTexture;

            manager.profile_adaptBrightTime[i] = p.adaptBrightTime;
            manager.profile_adaptDarkTime[i] = p.adaptDarkTime;
            manager.profile_meteringMode[i] = (int)p.meteringMode;
            manager.profile_meteringAngle[i] = p.meteringAngle;
            manager.profile_meteringSourceGain[i] = p.meteringSourceGain;

            //暗所視の色は最大成分を1に正規化する(輝度を掛けて使うので、明るさは変えない)
            Color tint = p.purkinjeTint;
            float tintMax = Mathf.Max(tint.r, Mathf.Max(tint.g, tint.b));
            manager.profile_purkinjeTint[i] = tintMax > 0f ? new Color(tint.r / tintMax, tint.g / tintMax, tint.b / tintMax, 1f) : Color.white;
            manager.profile_purkinjeStrength[i] = p.purkinjeStrength;
            manager.profile_purkinjeRange[i] = p.purkinjeRange;

            manager.profile_afterimageDepth[i] = p.afterimageDepth;
            manager.profile_afterimageBuildTime[i] = p.afterimageBuildTime;
            manager.profile_afterimageRecoveryTime[i] = p.afterimageRecoveryTime;

            if (profiles[i] == null) { DestroyImmediate(p); }
        }
    }

#endif


    //-------------------------------
    //Light Module

    [SerializeField] private ObserverProfile[] profiles;
    


    // Update is called once per frame
    void Update()
    {
        
    }
}
