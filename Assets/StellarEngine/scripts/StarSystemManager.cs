
using System.Collections.Generic;
using TMPro;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Serialization.OdinSerializer;
using StellarEngine_Bodys;
using UnityEngine.UI;
using Unity.Mathematics;
using System.Collections;
using System;

[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
public class StarSystemManager : UdonSharpBehaviour
{
    private const float MIN_F = 1e-30f;　//floatの最小値を入れたいときの値
    private const int BASEQUEUE = 2510; //最近傍天体のRenderQueue。遠い天体ほど1ずつ増やす(近い天体が先に深度を書き込み、奥の天体を隠す)
    private const float BASEDEPTH = 0.00001f; //最遠天体の深度値(深度は1が最近傍、0が最遠)
    private const float BASEDEPTH_INC = 0.0000015f; //描画順が1つ近くなるごとに足す深度値
    private const float MIN_DIAMETER_DEG = 1e-9f; //CalcExposurenessで0除算を避けるための視直径(度)の下限
    private const float PHOTOCENTER_COEF = 0.4244132f; //4/(3π)。位相角αのとき、照らされた部分の重心は中心から 角半径 × この値 × (1 - cosα) だけ光源側にある
    private const float SUN_DIAMETER_ARCMIN = 31.97f; //1AUから見た太陽の視直径(分角)。表面輝度の等級の基準
    private const float ATM_DEPTH_RATIO = 0.5f; //大気パスの表側を本体より手前、裏側を奥にずらす量(BASEDEPTH_INC に対する割合。1未満にして隣の天体との間に収める)
    public const int MAX_LIGHT_SOURCE = 4; //惑星シェーダーに渡せる光源の最大数(シェーダー側のスロット数と揃える)
    private const int KEPLER_ITERATION = 20; //ケプラー方程式の反復回数の上限
    private const double TIDAL_LOCK_OFFSET = 90.0; //潮汐固定時、経度0で主星が天頂に来るためのヨーイングのずれ(度)

    public double scale, scaledAU;
    public double distUnity;
    
    [SerializeField] private Vector3 bodys_baseRotation;
    private Quaternion bodys_baseRotationQ;
    [HideInInspector] public GameObject cSphere;
    [Header("設定")]
    [SerializeField] private bool isRealTimeMode;
    [SerializeField, Range(0f, 10f), Tooltip("視直径(分角)がこれ以下の天体はメッシュを描画しない (0で常に描画)")] private float meshCullDiameter = 1f;
    [SerializeField, Tooltip("地平線より下の天体を隠す(シェーダーで画素ごとに隠し、完全に沈んだ天体はメッシュを描かない)。地平線は空(StEAtmosphere)の地面で、観測者が高いほど下がる")] private bool isUseHorizonMask = true;
    [SerializeField] private float updateInterval, lightUpdateInterval; //何秒ごとに更新するか
    private float time, L_time;

    [Header("負荷分散")]
    [SerializeField, Tooltip("ON: ライト・大気・雲・星空の更新を、天体の更新の次の FixedUpdate に回す(同じフレームに重ねずピークを下げる。ライトは天体より1ステップ遅れる)")] private bool isStaggerLightTick = true;
    private bool isLightTickPending; //次の FixedUpdate でライトの更新を行う
    [SerializeField, Tooltip("ON: メッシュを描かない大きさ(視直径が meshCullDiameter 以下)の惑星の測光(明るさ・食・大気減光・光点)を、天体の更新がない FixedUpdate に数個ずつ順番に行う。位置は毎回求める")] private bool isUsePointRoundRobin = true;
    [SerializeField, Range(1, 16), Tooltip("ラウンドロビンで1回の FixedUpdate に測光する光点の惑星の数")] private int pointBodiesPerFrame = 2;
    [SerializeField, Tooltip("超低頻度処理(フル更新から光点の段に下げる判定)の間隔(秒)")] private float slowTickInterval = 2f;
    private float slowTickTime;
    [SerializeField, Min(0f), Tooltip("光点の段の惑星を測光する周期(秒)。周期ごとに各惑星を1回ずつ、天体の更新がない FixedUpdate に分けて測光する(0 なら天体の更新ごと)")] private float pointUpdateInterval = 0.2f;
    private float pointCycleTime;
    private int pointRemaining; //今の周期で、まだ測光していない光点の段の惑星の数
    private int pointCursor; //ラウンドロビンの次の惑星番号
    private int[] bodyTier; //惑星の更新の段(BODY_TIER_FULL: 毎回 / BODY_TIER_POINT: 測光はラウンドロビン)
    private bool[] isForceFull_planet; //常にフル更新にする惑星(RebuildForceFull)
    private Vector4[] phaseDir_planet; //光点の中心のずらし(UpdatePlanetPhoto の値。光点の段で回折スパイクの向きを求め直すのに使う)
    private const int BODY_TIER_FULL = 0;
    private const int BODY_TIER_POINT = 1;
    [SerializeField, Range(0f, 0.1f), Tooltip("ライトを持つ惑星は、地上の全光量に対する寄与度がこれ未満のときだけ光点の段にする(L_* の更新が少し遅れてよい弱いライト)。これの2倍以上でフル更新に戻す")] private float pointLightRatioMax = 0.001f;
    private const float POINT_LIGHT_PROMOTE_RATIO = 2f; //光点の段のライトの惑星は、寄与度が pointLightRatioMax のこの倍以上でフル更新に戻す
    private const float BODY_TIER_DEMOTE_RATIO = 0.8f; //視直径が meshCullDiameter のこの倍以下で光点の段に下げる(上げるのは meshCullDiameter を超えたとき)
    [SerializeField, Tooltip("ON: 天体ごとの位置・測光・描画(Transform・描画順・スパイクの遮蔽・塵円盤)の更新を、updateInterval の周期の中の FixedUpdate に分けて順番に行う(負荷を平均化する。同じフレームで天体どうしの時刻が最大1周期ずれるので、低い時間倍率向け)。ライトの更新をするフレームでは天体を処理しない。ジャンプ中・観測者の天体や星系が変わった周期は従来どおり一度に更新する")] private bool isSpreadBodyUpdate = false;
    private int spread_cursor; //今の周期で次に処理する天体(惑星 → 恒星の通し番号。0 が curPlanetStart)
    private int spread_remaining; //今の周期で、まだ処理していない天体の数(0 なら周期の外)
    private int spread_total; //周期を始めたときの天体の数(惑星 + 恒星)
    private int spread_system = -1; //周期を始めたときの星系
    private int spread_lightPhase; //段に分けたライトの更新の、次に行う段(0: 更新中でない / 1: 惑星の光源 / 2: ライト / 3: 大気・雲・星空)
    private const int SPREAD_LIGHT_PHASES = 3; //ライトの更新の段の数(1回のライトの更新に使うフレームの数)
    private bool spread_isDiskDist; //このフレームで塵円盤の深度用の天体の距離を求めたか
    private int spread_diskBodyCount; //その天体の数
    private string obs_body_name_prev; //観測者の天体の名前の前回値(変わったときだけ番号を探す)
    private float debug_prevRotAxis = -1e30f, debug_prevLat = -1e30f, debug_prevLon = -1e30f, debug_prevYaw = -1e30f; //デバッグUIの表示の前回値
    private float debug_prevAtmOpacity = -1e30f, debug_prevTestFloat = -1e30f;

    [Header("光点 (視直径の小さい天体)")]
    [SerializeField, Tooltip("視直径の小さい天体に光点を描く")] private bool isUsePoint = true;
    [SerializeField, Tooltip("限界等級: 光点はこの等級で消え、これより暗い天体は描かない")] private float pointMagnLimit = 6f;
    [SerializeField, Tooltip("光点が最大の大きさ・明るさになる等級")] private float pointMagnBright = -4f;
    [SerializeField, Tooltip("昼間の限界等級: 地上の全光量の等級にこの値を足した等級より暗い天体は描かない")] private float pointDaylightRange = 22f;
    [SerializeField, Range(0.5f, 32f), Tooltip("最も暗い光点の半径(画面ピクセル)")] private float pointSizeMin = 3f;
    [SerializeField, Range(0.5f, 64f), Tooltip("最も明るい光点の半径(画面ピクセル)")] private float pointSizeMax = 12f;
    [SerializeField, Range(0f, 10f), Tooltip("光点の明るさの倍率")] private float pointBrightness = 1f;
    [SerializeField, Range(1.1f, 10f), Tooltip("光点が消える視直径 (meshCullDiameterに対する倍率)。この間でメッシュと重ねて切り替える。光芒はここから出始める")] private float pointFadeRatio = 3f;
    [SerializeField, Tooltip("BrightPoint(光点の明るい点の装飾)が出始める等級")] private float brightPointMagn = 0f;
    [SerializeField, Range(0f, 4f), Tooltip("BrightPointの最大の強さ")] private float brightPointStrength = 1f;

    [Header("回折スパイク (表面輝度が非常に高い天体)")]
    [SerializeField, Tooltip("表面輝度が非常に高い天体に回折スパイクを描く(光点の表示とは関係なく出る)")] private bool isUseSpike = true;
    //瞳孔(開口)の形による値(分解能・光条の本数・回転角・太さ・PSF)は観測者プロファイルから ApplyObserverProfile で設定する
    private float resolvingPower = 20f; //分解能(分角)。これより小さい天体は、光がこの大きさの円盤に広がったとみなして表面輝度を求める
    [SerializeField, Tooltip("回折スパイクが出始める表面輝度の等級 (太陽と同じ視直径だったときの等級。太陽は約-26.7)")] private float spikeMagnThreshold = -20f;
    [SerializeField, Range(0.1f, 20f), Tooltip("出始めから最大の明るさになるまでの等級の幅")] private float spikeFadeMagn = 3f;
    [SerializeField, Range(0f, 10f), Tooltip("回折スパイクの明るさの倍率")] private float spikeBrightness = 1f;
    private int spikeCount = 8; //光条の本数(観測者プロファイルの瞳孔の形から。0なら光条なし)
    private float spikeAngle = 0f; //光条の回転角(度)
    [SerializeField, Range(0f, 200f), Tooltip("出始めの表面輝度から1等明るくなるごとに伸ばす長さ(画面ピクセル)")] private float spikeLengthPerMagn = 30f;
    [SerializeField, Range(1f, 2000f), Tooltip("光条の長さの上限(画面ピクセル)")] private float spikeLengthMax = 300f;
    private float spikeWidthMin = 1.1f; //光条の太さの下限(画面ピクセル)。視直径が分解能 resolvingPower 以下のときの太さ
    private float spikeWidthExponent = 1f; //光条の太さの指数: 太さ = spikeWidthMin × (視直径 / resolvingPower)^この値
    private Texture2D observerPSF; //点広がり関数(PSF)のテクスチャ。未設定ならマテリアルのものを使う
    [SerializeField, Tooltip("PSFが出始める等級 (点光源とみなしたときの相対輝度。視直径によらない)")] private float psfMagnThreshold = 0f;
    [SerializeField, Range(0.1f, 20f), Tooltip("PSFの出始めから最大の明るさになるまでの等級の幅")] private float psfFadeMagn = 3f;
    [SerializeField, Range(0f, 10f), Tooltip("PSFの明るさの倍率")] private float psfBrightness = 1f;
    [SerializeField, Range(0f, 200f), Tooltip("出始めの等級から1等明るくなるごとに広げるPSFの半径(画面ピクセル)")] private float psfSizePerMagn = 4f;
    [SerializeField, Range(1f, 2000f), Tooltip("PSFの半径の上限(画面ピクセル)")] private float psfSizeMax = 200f;
    [SerializeField, Tooltip("遮蔽判定の深度(_CameraDepthTexture の生の値。1が最近傍、0が最遠)。発光中心の深度がこれ以上なら地表のオブジェクトに隠されたとみなして描かない。目安は ニアクリップ距離 / 遮蔽物までの距離")] private float spikeOcclusionDepth = 1e-7f;

    [Header("光芒 (視直径の大きい天体)")]
    [SerializeField, Tooltip("視直径の大きい天体に光芒を描く(光点が消えた視直径から出始める)")] private bool isUseGlare = true;
    [SerializeField, Range(1.1f, 10f), Tooltip("光芒が最大になる視直径 (光点が消える視直径 meshCullDiameter × pointFadeRatio に対する倍率)。この間でフェードインする")] private float glareFadeRatio = 2f;
    [SerializeField, Range(0f, 10f), Tooltip("光芒の明るさの倍率")] private float glareBrightness = 1f;
    [SerializeField, Range(0f, 20f), Tooltip("最も明るいときの光芒の広がり (天体の半径に対する倍率。外縁 = 半径 × (1 + この値))")] private float glareSizeScale = 4f;
    [SerializeField, Tooltip("光芒が出始める表面輝度の等級 (太陽と同じ視直径だったときの等級)")] private float glareMagnDim = -10f;
    [SerializeField, Tooltip("光芒が最大になる表面輝度の等級 (太陽は約-26.7)")] private float glareMagnBright = -26.7f;
    [SerializeField, Range(0.5f, 30f), Tooltip("全体輝度による光芒の抑制幅(等級): 地上の全光量よりこの等級だけ暗い天体は光芒が0になる (pointDaylightRangeより小さいほど光点より強く効く)")] private float glareDaylightRange = 10f;

    [Header("処理時間の計測")]
    [SerializeField, Tooltip("FixedUpdate内の各処理の時間を計測してログに出す")] private bool debug_isProfile;
    [SerializeField, Tooltip("ログを出す間隔(秒)")] private float debug_profileLogInterval = 5f;
    private System.Diagnostics.Stopwatch debug_profileWatch;
    private double debug_profileLogStart; //集計を始めた時刻(ms)
    private double[] debug_profileSum; //区間ごとの合計時間(ms)
    private int[] debug_profileCount; //区間ごとの呼び出し回数
    private double[] debug_profileMax; //区間ごとの1回あたりの最大時間(ms。ピークの確認用)
    private string[] debug_profileName;
    //計測区間の番号
    private const int PROF_TIME = 0;
    private const int PROF_ORBIT = 1;
    private const int PROF_PLANET = 2;
    private const int PROF_STAR = 3;
    private const int PROF_BODY_OTHER = 4;
    private const int PROF_PLANET_LIGHT = 5;
    private const int PROF_LIGHT = 6;
    private const int PROF_ATM = 7;
    private const int PROF_CLOUD = 8;
    private const int PROF_STARMAP = 9;
    private const int PROF_TOTAL = 10;
    //内訳(上の区間に含まれる。1天体ごとに数える)
    private const int PROF_SUB_TRANS = 11; //透過率 CalcStETransmittance(惑星更新・恒星更新の内訳)
    private const int PROF_SUB_POINT = 12; //光点・スパイク UpdatePoint(惑星更新・恒星更新の内訳)
    private const int PROF_SUB_ORDER = 13; //描画順 UpdateRenderQueue(天体その他の内訳)
    private const int PROF_SUB_SPIKEOCC = 14; //スパイクの遮蔽判定 UpdateSpikeOcclusion(恒星更新の内訳)
    private const int PROF_SUB_RR = 15; //光点の惑星のラウンドロビン(天体の更新がない FixedUpdate。FixedUpdate全体の内訳)
    private const int PROF_SUB_DISK = 16; //塵円盤 UpdateDisk(天体その他の内訳)
    private const int PROF_SUB_SPREAD = 17; //天体の分散更新の1回分(isSpreadBodyUpdate。FixedUpdate全体の内訳)
    private const int PROF_NUM = 18;

    [Header("時間")]
    private const int YEAR2SEC = 31557600;
    private const int MONTH2SEC = 2629800;
    private const int DAY2SEC = 86400;
    private const int HOUR2SEC = 3600;
    private const int MIN2SEC = 60;
    private const int YEAR2MONTH = 12;
    private const double MONTH2DAY = 30.4375;
    private const int DAY2HOUR = 24;
    private const int HOUR2MIN = 60;

    //sDateは通常1ミリ秒単位
    private double MILLISEC = 0.001f;
    [SerializeField] private long sDate;
    [SerializeField] private string sDateText = "2000/1/1 12:00";
    [SerializeField, Tooltip("時間の早送り倍率 (1で実時間、負の値で逆再生)")] private double timeFactor = 1d;
    [SerializeField] private double sDateResolution = 1d; //時間解像度
    private long sd_res; //その内部値
    private double nowDate;

    [Header("観測者の位置")]
    [SerializeField] private string obs_body_name;
    private int obs_body_index = -1;
    public Vector3 obs_position;
    [SerializeField] private float altitude = 0f;

    //観測者の位置は「基準の天体 + オフセット」で持つ。天体との相対位置は (天体の位置 - obs_base) - obs_offset で求める
    //(float の座標は 1AU で約 13km 刻みなので、obs_position を直接引くと、ジャンプで地表に近づいたときに景色が震える)
    private Vector3 obs_base, obs_offset;
    private int obs_refBody = -1, obs_refSys; //基準の天体(-1 は星系の原点)と、その星系
    private Vector3 obs_refOffset; //基準の天体からのオフセット(ジャンプ中に行き先を変えたときの出発点に使う)

    [Header("多星系")]
    [SerializeField, Min(0f), Tooltip("フリーモードで最寄りの星系を調べる間隔(秒)。ジャンプ中は毎回調べる")] private float systemCheckInterval = 0.5f;
    [SerializeField, Range(0f, 0.5f), Tooltip("星系の切り替えのヒステリシス。他の星系が今の星系よりこの割合だけ近くなったら切り替える(境界で行き来しないように)")] private float systemHysteresis = 0.05f;
    [SerializeField, Range(1, 64), Tooltip("1回の更新で明るさを計算し直す背景恒星(他の星系の恒星)の数。位置は毎回求める")] private int bgStarsPerTick = 4;
    private float systemCheckTime;
    private bool isSystemReady; //範囲と背景恒星の準備ができたか
    //現在の星系の範囲 [start, end)。天体のループはこの範囲だけを回す
    private int curSystem;
    private int curStarStart, curStarEnd, curPlanetStart, curPlanetEnd;
    private int[] L_active; //現在の星系のライト番号(L_lightObj の番号)の一覧。最大の長さで1度だけ確保する
    private int L_activeCount;
    private int[] bg_idx; //背景恒星の恒星番号の一覧
    private int bg_count, bg_cursor;
    private Vector3[] bg_base; //背景恒星の、現在の星系の原点から見た位置(恒星番号。切り替えのときに求める)

    //星系(Importer が書き込む)。天体・公転の計算順は星系ごとに連続して並ぶ
    [HideInInspector] public string[] name_sys;
    [HideInInspector] public double[] posX_sys, posY_sys, posZ_sys; //系の位置(スケール済みkm。軌道面が xy)
    [HideInInspector] public int[] starStart_sys, starEnd_sys, planetStart_sys, planetEnd_sys, orbitStart_sys, orbitEnd_sys;
    [HideInInspector] public int[] system_star, system_planet; //天体 → 星系の番号

    [Header("ジャンプ")]
    [SerializeField, Tooltip("ON: 観測者の天体を変えたときに、目的の天体まで飛んでいく。OFF: 一瞬で移動する")] private bool isUseJump = true;
    [SerializeField, Tooltip("対数: 加速と減速が同じ速さ / 漸減: 加速が早く減速がゆっくり")] private JumpMode jumpMode = JumpMode.Log;
    [SerializeField, Range(1f, 60f), Tooltip("ジャンプの所要時間(秒、実時間)")] private float jumpDuration = 12f;
    [SerializeField, Range(0f, 0.3f), Tooltip("漸減モードの出だしの加速区間(全体に対する割合。0 なら出だしが最速)")] private float jumpAccelRatio = 0.05f;
    [SerializeField, Range(0f, 0.9f), Tooltip("視点が着地点の姿勢へ回り始める行程の割合。回転は大気に入る前に終わるので、必要ならこれより早く始まる")] private float jumpRotationStart = 0.6f;
    [SerializeField, Min(0.1f), Tooltip("ジャンプの始めと終わりの高度(m)。目線の高さなど")] private float jumpMinAltitude = 2f;
    [SerializeField, Tooltip("ON: 元いた天体が同じ星系にあれば、それが空に見える緯度・経度に着地する(緯度・経度を書き換える)。すでに見えるなら変えない")] private bool isJumpSelectLanding = true;
    [SerializeField, Range(5f, 85f), Tooltip("着地したときに、元いた天体を少なくともこの高度(度)に置く")] private float jumpOriginAltitude = 35f;
    [SerializeField, Tooltip("ON: 着地したときに、元いた天体がプレイヤーの正面に来るよう観測者の回転を決める")] private bool isJumpFaceOrigin = true;

    private bool isJumping;
    private int jump_from = -1, jump_to = -1; //出発した天体(-1 は何もない所)・目的の天体
    private float jump_time, jump_prevTime; //始めてからの時間(秒)・前回の Time.time
    private int jump_fromRef = -1, jump_fromSys; //出発点の基準の天体と星系
    private Vector3 jump_fromOffset;
    private float jump_fromAxis, jump_fromLat, jump_fromLon, jump_fromYaw;
    private Quaternion jump_fromRot = Quaternion.identity, jump_fromView = Quaternion.identity;
    private bool jump_isSkyTo; //空の大気・地表を目的の天体に切り替えたか
    private bool jump_isSpace; //大気の外(空を描かず、惑星はメッシュで描く)
    private bool jump_isForceLight; //空とメッシュを切り替えたので、ライト・空をすぐに更新する
    private int jump_landedBody = -1; //地表に近く、空で描いている天体(メッシュを隠す)
    private float jump_altKm; //空の観測者の高さに足す高度(km)
    private float jump_atmFade = 1f; //環境光・雲の強さ(大気の外で 0)
    private bool jump_isRemote; //同期で始まったジャンプ(着地点は受け取った値を使う)
    private bool jump_isSkipNext; //次の天体の変更は一瞬で移動する(途中から入ったとき)
    private float jump_pendingTime; //同期で始まるジャンプの、すでに過ぎた時間(秒)
    //ジャンプ・天体の変更の前の姿勢(RotationSet が、天体が決まっているときに覚える)
    private float obs_lastAxis, obs_lastLat, obs_lastLon, obs_lastYaw;
    private Quaternion obs_lastRot = Quaternion.identity, obs_lastView = Quaternion.identity;
    private const double JUMP_ATM_TOP_H = 12.0; //この高度(スケールハイトの倍数)より上は、空ではなく惑星のメッシュで描く

    [Header("重力")]
    [SerializeField, Tooltip("観測者のいる惑星の重力をプレイヤーに適用する(OFF なら変えない)")] private bool isUseGravity = true;
    [SerializeField, Tooltip("フリーモード(惑星にいないとき)の重力の倍率(1 で地球の標準重力)"), Range(0f, 10f)] private float gravityFree = 1f;
    [SerializeField, Tooltip("今の重力(m/s²。確認用)")] private double obs_gravity;
    private float obs_gravityStrength = -1f; //前回プレイヤーに設定した重力の倍率(-1 は未設定)
    private const double STANDARD_GRAVITY = 9.80665; //m/s²。VRChat の重力の倍率 1 に対応させる



    [Header("観測者の回転"),Space(10)]
    [SerializeField, Tooltip("自転軸"), Range(0, 360)] private float rotationAxis;
    [SerializeField, Tooltip("緯度"), Range(-90, 90)] private float latitude;
    [SerializeField, Tooltip("経度"), Range(-180, 180)] private float longitude;
    [SerializeField, Tooltip("ヨーイング(回転)"), Range(0, 360)] private float yawing;
    [SerializeField, Tooltip("観測者の回転。天球全体をこの逆に回す(固定天体の有無によらない)。水平方向以外に回すと、空の地平線と天体の位置がずれる")] private Quaternion obs_rotation = Quaternion.identity;
    private Quaternion rotQ, view_rotQ;
    private Quaternion lat_lonQ, view_lat_lonQ;
    private Quaternion surfaceQ, view_surfaceQUnity;
    private Vector3 surfaceVec, view_surfaceVecUnity; //地表面のベクトル



    [SerializeField, Tooltip("ライトを更新する")] private bool isLightUpdate;
    [SerializeField, Tooltip("プレイモード中に観測器を更新")] private bool isExtractOnPlaymode;

    [Header("星系図")]
    [SerializeField] private bool isUseSystemMap;
    [SerializeField] private Transform systemMap_Base;
    [SerializeField] private Transform systemMap_obsMarker;
    [SerializeField] private float systemMap_scale;
    [SerializeField] private Transform surfVecObj, sunVecObj;
    private Vector3 overrideObsPos;

    [Header("同期")]
    private const float FREE_SYNC_INTERVAL = 0.5f; //フリーモード(惑星にいない)のとき、オーナーが同期する間隔(秒)
    private const float SYNC_EPSILON = 1e-3f; //これ以下の差は値の変化とみなさない(スライダーとの往復の誤差を無視する)
    private bool isSynced; //他のプレイヤー用: オーナーの値を一度でも受け取ったか
    private float sync_freeTime; //フリーモードの同期タイマー
    //オーナーが前回送った値(変化の検出用)
    private double sync_prevTimeFactor;
    private float sync_prevRotationAxis, sync_prevLatitude, sync_prevLongitude, sync_prevAtmOpacity;
    private string sync_prevObsBodyName;
    private Quaternion sync_prevObsRotation = Quaternion.identity;
    private bool sync_isApplied; //オーナーの値を一度でも当てたか(初回は天体が違ってもジャンプしない)
    [SerializeField, UdonSynced] private int onr_obsSystem; //惑星にいないときの、座標の基準の星系
    [SerializeField, UdonSynced] private Quaternion onr_obsRotation = Quaternion.identity; //観測者の回転
    [SerializeField, UdonSynced] private bool onr_isJump; //ジャンプ中か
    [SerializeField, UdonSynced] private double onr_jumpStart; //ジャンプを始めたサーバー時刻(秒)
    [SerializeField, UdonSynced] private long onr_sDate; //送信時のsDate
    [SerializeField, UdonSynced] private double onr_serverTime; //送信時のサーバー時刻(秒)。受信側で遅延の分の経過時間を補正する
    [SerializeField, UdonSynced] private double onr_timeFactor;
    [SerializeField, UdonSynced] private string onr_obsBodyName = "";
    [SerializeField, UdonSynced] private Vector3 onr_obsPosition; //惑星にいないときの観測者の座標
    [SerializeField, UdonSynced] private float onr_rotationAxis;
    [SerializeField, UdonSynced] private float onr_latitude;
    [SerializeField, UdonSynced] private float onr_longitude;
    [SerializeField, UdonSynced] private float onr_atmOpacity; //大気密度

    //観測器

    [Space(40),Header("恒星観測器")]
    [Tooltip("恒星名を入力")]
    //ext = extractor
    [SerializeField]private string targetStarName;

    public string ext_name_star;
    public GameObject ext_body_star;
    [Header("物理特性")]
    public string ext_specClass;
    public double ext_mass_star; //kg
    public double ext_rad_star; //km
    public double ext_teff_star, ext_lum_star; //温度、光度

    [Header("光学的要素")]
    [SerializeField] private Light ext_lightObj_star;
    [SerializeField] private double ext_obsFlux_star;
    [SerializeField] private double ext_obsFlux_star_vis;
    [SerializeField] private double ext_obsFlux_star_surface;
    [SerializeField] private double ext_appMagn_star; //実視等級
    [SerializeField] private double ext_appDiameter_star; //実視等級


    [Header("座標")]
    [SerializeField] private double ext_height_star, ext_height_star_angle;




    [Space(40),Header("惑星観測器")]

    [Tooltip("惑星名を入力")]
    [SerializeField] private string targetPlanetName;

    public string ext_name_planet;
    public GameObject ext_body_planet;

    [Header("軌道特性")]
    public int ext_parentBodyIdx;
    public double ext_semiMajorAxis_planet; //km
    public double ext_eccentricity_planet; //離心率
    public double ext_inclination_planet; //軌道傾斜角
    public double ext_argOfPeri_planet; //近点引数
    public double ext_orbitalPeriod_planet; //公転周期(日)


    [Header("座標")]
    [SerializeField] public Vector3 ext_position_planet;
    [SerializeField] public Vector3 ext_position_planetUnity;
    [SerializeField] public Vector3 ext_velocity_planet;
    [SerializeField] public double ext_distance_planet;
    [SerializeField] public double ext_meanAnomaly_planet;

    [Header("物理特性")]
    public double ext_mass_planet; //kg
    public double ext_rad_planet; //km
    public double ext_teff_planet; //温度
    public double ext_albedoBond;
    [SerializeField] public double ext_flux; //放射束(地球比)

    [Header("光学的要素")]
    public bool ext_isUseLight;
    public double ext_appDiameter_planet;
    [SerializeField] public Light ext_lightObj_planet;
    public double ext_albedoGeom;
    public double ext_flux_planet_obs;
    public double ext_appMagn_planet;








    //以下疑似的な実体　nameの配列番号を実体として扱う

    //恒星ここから
    [Header("恒星")]

    public string[] name_star;
    [HideInInspector] public GameObject[] body_star;
    [HideInInspector] public MeshRenderer[] mesh_star;
    [HideInInspector] public MeshRenderer[] point_star; //光点・光芒(本体の子)。Importerが設定
    [HideInInspector] public MeshRenderer[] spike_star; //回折スパイク(本体の子)。Importerが設定
    [HideInInspector] public bool[] isUsePSF_star; //回折スパイクにPSFテクスチャを使うか。Importerが設定
    [Header("物理特性")]
    [HideInInspector] public string[] specClass;
    [HideInInspector] public double[] mass_star; //kg
    [HideInInspector] public double[] rad_star; //km
    [HideInInspector] public double[] teff_star, lum; //温度、光度

    [Header("光学的要素")]
    [HideInInspector] public Light[] lightObj_star;
    [HideInInspector] private int[] lightIndex_star;
    [HideInInspector] public double[] obsFlux_star; //観測者の放射束(地球比)
    [HideInInspector] public double[] obsFlux_star_vis;
    [HideInInspector] public double[] obsFlux_star_surface;
    [HideInInspector] public double[] appMagn_star; //実視等級 
    [HideInInspector] public double[] appDiameter_star;

    [Header("軌道 (共通重心に入っている恒星だけが公転する)")]
    [HideInInspector] public PlanetParentTypes[] parentType_star; //親(共通重心)のタイプ
    [HideInInspector] public int[] parentIndex_star; //親の番号。-1なら星系の原点に固定
    [HideInInspector] public double[] semiMajorAxis_star; //km。負なら重心をはさんで反対側(連星の天体A)
    [HideInInspector] public double[] eccentricity_star; //離心率
    [HideInInspector] public double[] argOfPeri_star; //近点引数
    [HideInInspector] public double[] orbitalPeriod_star; //公転周期(秒) 0なら公転しない

    [Header("座標")]
    [HideInInspector] public bool[] isStatic;
    [HideInInspector] public Vector3[] position_star;
    [HideInInspector] public Vector3[] positionRelative_star;
    [HideInInspector] public float[] distance_star;
    [HideInInspector] public float[] height_star, height_star_angle;
    [HideInInspector] private int nearOrder; //どれくらい近いか

    [Header("View")]
    [HideInInspector] public Vector3[] view_position_starUnity;

    //惑星ここから
    [Header("惑星")]

    public string[] name_planet;
    [HideInInspector] public GameObject[] body_planet;
    [HideInInspector] public MeshRenderer[] mesh_planet;
    [HideInInspector] public Texture2D[] tex_planet;
    [HideInInspector] public MaterialPropertyBlock[] mesh_planet_block;
    [HideInInspector] public MeshRenderer[] point_planet; //光点・光芒(本体の子)。Importerが設定
    [HideInInspector] public MeshRenderer[] spike_planet; //回折スパイク(本体の子)。Importerが設定
    [HideInInspector] public bool[] isUsePSF_planet; //回折スパイクにPSFテクスチャを使うか。Importerが設定
    private MaterialPropertyBlock[] pointBlock_planet, pointBlock_star;
    private MaterialPropertyBlock[] spikeBlock_planet, spikeBlock_star;
    private float[] spikeIntensity_planet, spikeIntensity_star; //回折スパイク・PSFの強さの大きい方(天体どうしの遮蔽判定の前)
    private Vector3[] spikeDir_planet, spikeDir_star; //回折スパイクの発光中心の向き(天球の中心から、Unity座標)

    //描画順(RenderQueueはMaterialPropertyBlockで変えられないため、実行時に天体ごとのマテリアルを複製して持つ)
    private Material[] mat_planet, mat_star;
    private int[] renderQueue_planet, renderQueue_star;
    private int[] depthRank_planet, depthRank_star; //深度の順位(自分より遠い天体の数)
    private MaterialPropertyBlock[] renderBlock_planet, renderBlock_star; //描画順の深度を渡す

    [Header("軌道特性")]
     public double[] semiMajorAxis_planet; //km。負なら重心をはさんで反対側(連星の天体A)
    [HideInInspector] public double[] eccentricity_planet; //離心率
    [HideInInspector] public double[] inclination_planet; //軌道傾斜角
    [HideInInspector] public double[] argOfPeri_planet; //近点引数
    [HideInInspector] public double[] orbitalPeriod_planet; //公転周期(秒) 0なら公転しない

    [Header("自転のパラメータ")]
    [HideInInspector] public Quaternion[] rotation_planet;
    [HideInInspector] public float[] rotationAxis_planet;
    [HideInInspector] public double[] rotationPeriod_planet; //自転周期(秒) 0なら自転しない、負なら逆行
    [HideInInspector] public bool[] isTidalLock_planet; //潮汐固定(主星に同じ面を向ける)
    [HideInInspector] public float[] yawing_planet;

    [Header("座標")]
    [HideInInspector] public PlanetParentTypes[] parentType_planet;
    [HideInInspector] public int[] parentIndex_planet;
    [HideInInspector] public int[][] lightSourceType_planet;
    [HideInInspector] public int[][] lightSourceIndex_planet;
    [HideInInspector] public int[][] occluderIndex_planet; //遮蔽判定(食)をする天体の惑星番号。i は惑星番号
    [HideInInspector] public float[] occlusion_planet; //主星をたどった先の恒星の光が届いている割合(1:食なし 0:皆既)
    [HideInInspector] public float[] occlusion_star; //観測者から見て恒星の円盤が見えている割合(1:食なし 0:皆既)
    [HideInInspector] public bool[] isLanded; 
    [HideInInspector] public Vector3[] position_planet;
    [HideInInspector] public Vector3[] positionRelative_planet;
    [HideInInspector] public Vector3[] velocity_planet;
    [HideInInspector] public double[] distance_planet;
    [HideInInspector] public double[] meanAnomaly_planet;
    [HideInInspector] public float[] height_planet, height_planet_angle;

    //共通重心(連星)ここから。天体A・Bは重心の周りを同じ離心率・周期で反対側を回る(軌道要素はImporterが天体側に設定する)
    [Header("共通重心")]
    [HideInInspector] public string[] name_bary;
    [HideInInspector] public PlanetParentTypes[] parentType_bary; //親のタイプ
    [HideInInspector] public int[] parentIndex_bary; //親の番号。-1なら星系の原点に固定
    [HideInInspector] public double[] semiMajorAxis_bary; //親の周りの軌道長半径(km)。負なら親の重心をはさんで反対側
    [HideInInspector] public double[] eccentricity_bary; //離心率
    [HideInInspector] public double[] argOfPeri_bary; //近点引数
    [HideInInspector] public double[] orbitalPeriod_bary; //公転周期(秒) 0なら公転しない
    [HideInInspector] public double[] mass_bary; //中の天体の質量の合計(kg)
    [HideInInspector] public int[] rootStar_bary; //光源とみなす恒星(中の最も重い恒星。恒星がなければ親をたどった先の恒星)
    [HideInInspector] public Vector3[] position_bary;

    //公転の計算順(親が先)。type は PlanetParentTypes(恒星・惑星・共通重心)の数値、index はその番号。Importerが設定
    [HideInInspector] public int[] orbitOrderType;
    [HideInInspector] public int[] orbitOrderIndex;


    [Header("物理特性")]
    [HideInInspector] public double[] mass_planet; //kg
    [HideInInspector] public double[] rad_planet; //km
    [HideInInspector] public double[] surfaceGravity_planet; //表面重力(m/s²、スケーリング前の質量・半径から Importer が求める)
    [HideInInspector] public double[] teff_planet; //温度
    [HideInInspector] public double[] albedoBond;
    [HideInInspector] public double[] flux_planet; //放射束(地球比)
     public double[] flux_planet_obs;
    [HideInInspector] public double[] flux_planet_obs_surface;


    [Header("光学的要素")]
    [HideInInspector] public bool[] isUseLight;
    [HideInInspector] public int[] lightIndex_planet; //Light Moduleのライト番号
    [HideInInspector] public Color[] lightBaseColor_planet;
    [HideInInspector] public double[] appDiameter_planet;
    [HideInInspector] public Light[] lightObj_planet;
    [HideInInspector] public Vector3[][] view_lightDir_planet; //[惑星][光源] 惑星から光源への方向
    [HideInInspector] public Color[][] lightSourceColor_planet; //[惑星][光源] 光源の色
    [HideInInspector] public float[][] lightSourceRatio_planet; //[惑星][光源] 明るさの比(線形)。第一光源(最も明るい光源)は1、それ以外は 第一光源 × 観測者から見た位相 に対する比
    private string[] shaderProp_lightVector, shaderProp_lightColor, shaderProp_lightIntensity;
    [HideInInspector] public double[] albedoGeom;
    [HideInInspector] public float[] hapke;
    [HideInInspector] public double[] appMagn_planet;

    [Header("View")]
    [HideInInspector] public Vector3[] view_position_planetUnity;
    [HideInInspector] public Quaternion[] view_rotation_planetUnity;

    [Header("デバッグ")]
    public float testFloat;
    [SerializeField] private Vector3 testRotationEuler;
    [SerializeField] private bool isDebug, isAutoRotationMode, isOpacityControl;
    [SerializeField, Tooltip("ON: デバッグ UI の温度・光度スライダーで恒星0番の温度・光度を書き換える(惑星の照らされ方なども変わる)。OFF にすると元の値に戻す")] private bool isTempLumControl;
    private Quaternion testRotation;
    [SerializeField] private float debug_rotationSpeed;
    [SerializeField] public TextMeshProUGUI testText;
    [SerializeField] private Scrollbar debug_rotAxisSc, debug_latSc, debug_lonSc, debug_yawSc, debug_atmOpacitySc;
    [SerializeField] private TextMeshProUGUI debug_rotAxisT, debug_latT, debug_lonT, debug_yawT, debug_atmOpacityT;
    //[SerializeField] private TextMeshProUGUI appDiameterT;

    

    VRCPlayerApi player;
    Vector3 playerPos;


    void OnValidate()
    {
        //スクリプトの再コンパイル(ドメインのリロード)では private の値は引き継がれるが、VRCShader の許可リストは消えるので、
        //プロパティIDを取り直す(取り直さないと SetGlobal* が「Cannot set a global property」で失敗する)
        obs_isPropInit = false;
        skyLM_isPropInit = false;
        cloudDirProp_phase = -1;
#if !COMPILER_UDONSHARP && UNITY_EDITOR
        //雲の方向テクスチャを一度に描く(OnValidate の中で描くと値の設定が終わる前なので、後で行う)
        if (isUpdate)
        {
            isUpdate = false;
            UnityEditor.EditorApplication.delayCall -= Editor_RenderCloudDirFull;
            UnityEditor.EditorApplication.delayCall += Editor_RenderCloudDirFull;
        }
#endif

        //光源リストの確認用ログ(ライトベイクで何度も呼ぶときは出さない)
        if (editor_isQuiet) { }
        else if (lightSourceType_planet == null || lightSourceIndex_planet == null)
        {
            Debug.Log("StE_LightSource: 光源リストが未初期化です");
        }
        else
        {
            for (int i = 0; i < lightSourceType_planet.Length; i++)
            {
                string planetName = (name_planet != null && i < name_planet.Length) ? name_planet[i] : "?";
                int[] types = lightSourceType_planet[i];
                int[] indexes = i < lightSourceIndex_planet.Length ? lightSourceIndex_planet[i] : null;

                if (types == null || indexes == null)
                {
                    Debug.Log("StE_LightSource: [" + i + "] " + planetName + " : 光源リストが未設定です");
                    continue;
                }

                string log = "StE_LightSource: [" + i + "] " + planetName + " :";
                for (int j = 0; j < types.Length && j < indexes.Length; j++)
                {
                    //type 0:恒星 1:惑星
                    string[] names = types[j] == 0 ? name_star : name_planet;
                    string bodyName = (names != null && indexes[j] >= 0 && indexes[j] < names.Length) ? names[indexes[j]] : "?";
                    log += " [" + j + "] type=" + types[j] + " index=" + indexes[j] + " (" + bodyName + ")";
                }
                //Debug.Log(log);
            }
        }


        if (isDebug)
        {
            testRotation = Quaternion.Euler(testRotationEuler);

            rotationAxis = Mathf.Lerp(0, 360, debug_rotAxisSc.value);
            latitude = Mathf.Lerp(-90, 90, debug_latSc.value);
            longitude = Mathf.Lerp(-180, 180, debug_lonSc.value);
            yawing = Mathf.Lerp(0, 360, debug_yawSc.value);

            debug_rotAxisT.text = rotationAxis.ToString() + "°";
            debug_latT.text = latitude.ToString() + "°";
            debug_lonT.text = longitude.ToString() + "°";
            debug_yawT.text = yawing.ToString() + "°";

            //大気密度もプレイモード(FixedUpdate)と同じくスライダーから読む
            //(読まないとシーンに保存された atmOpacity のままになり、シーンビューで消散・霧・環境光がプレイモードと食い違う)
            if (isOpacityControl && debug_atmOpacitySc != null)
            {
                atmOpacity = Mathf.Lerp(0, 10, debug_atmOpacitySc.value * debug_atmOpacitySc.value);
                if (debug_atmOpacityT != null) { debug_atmOpacityT.text = atmOpacity + " x"; }
            }
        }

        //現在の星系の範囲(観測者の天体がある星系)
        isJumping = false;
        jump_isSpace = false;
        jump_altKm = 0f;
        jump_atmFade = 1f;
        InitSystems();

        UpdateYawing(FindPlanetIndex(obs_body_name));
        RotationSet();

        if (isUseSystemMap)
        {
            StarSystemMapUpdate();
        }

        StarInit();

        //観測者プロファイルの見え方(再インポートで配列が変わることがあるので必ず読む)
        ApplyObserverProfile(true);

        PlanetInit();
        PlanetPositionUpdate();
        //観測者の天体と位置もプレイモード(FixedUpdateBody)と同じく、軌道の計算の直後に今の時刻の位置にする
        //(呼ばないとシーンに保存された obs_position のままになり、シーンビューの天体の見え方がプレイモードと食い違う)
        if (name_planet != null && body_planet != null && isLanded != null && position_planet != null)
        {
            //エディタでは前回値が残っていても必ず isLanded を設定し直す(Importer が isLanded を全部 false で作り直すため。
            //設定しないと観測者の天体が観測者と同じ位置の天体として描かれ、距離0で位置が NaN・大きさが Infinity になる)
            obs_body_name_prev = null;
            UpdateObserverBody();
        }
        LightInit();
        InitBackgroundStars();

        UpdatePlanet();
        UpdateStar();

        ExtractStar();
        ExtractPlanet();

        //Light Module

        //空のプレビュー用に、光源の向き・放射束・色を求める(LightInit で0に戻るため。Light の Transform や強さは変えない)
        UpdateSkyPreview();
        UpdateAtmosphere();
        UpdateCloud(); //雲のプレビュー(空のマテリアルに設定した値を写す)



        if (!isLightUpdate)
        {
            return;
        }
        else
        {
            isLightUpdate = false;
        }
        //以下エディターでの処理



        InitLighting();
        UpdatePlanetLightning();
        obs_isAdaptInstant = true; //エディタでは時間をかけずに順応する
        UpdateLight();
        obs_isAdaptInstant = false;




    }

    private void Start()
    {
        ApplyObserverProfile(true);
        InitSystems();
        InitLighting();
        LightInit();
        InitRenderQueue();
        InitDisk();
        InitBackgroundStars();

        UpdateStar();
        UpdatePlanetLightning();
        UpdateLight();

        AtmosphereInit();
        CloudInit();
        StarMapInit();

        //---------------------
        sd_res = 1000L;

        //Startより前にオーナーの値を受け取っていれば、そちらの時刻を使う
        if (!isSynced)
        {
            nowDate = GetJ2000Seconds(DateTime.Now);
            sDate = (long)nowDate * sd_res;
        }

        //時刻が決まったので、他の星系の恒星の位置(固定)を求め直す
        InitBackgroundStars();

        //Debug.Log("now: " + nowDate);

        InitSync();
    }

    

    //雲の方向テクスチャの番を毎フレーム進める(計算側・蓄積側の CustomRenderTexture が同じ番で 4 × 4 の格子の 1 点を描く)
    private void Update()
    {
        if (!cloudDir_isActive) { return; }
        cloudDir_phase = (cloudDir_phase + 1) & 15;
        VRCShader.SetGlobalFloat(cloudDirProp_phase, cloudDir_phase);
        VRCShader.SetGlobalFloat(cloudDirProp_phaseAccum, isCloudDirPhaseLag ? ((cloudDir_phase + 15) & 15) : cloudDir_phase);
    }

    private void FixedUpdate()
    {
        double profTotal = ProfileNow();
        double prof = profTotal;

        CheckSyncTrigger();
        FixedUpdateBody(prof);

        ProfileAdd(PROF_TOTAL, profTotal);
        ProfileLog();
    }

    private void FixedUpdateBody(double prof)
    {
        STimeUpdate();
        prof = ProfileAdd(PROF_TIME, prof);
        //Debug.Log("now: " + sDateText);
        VRCPlayerApi player = Networking.LocalPlayer;
        playerPos = player.GetBonePosition(HumanBodyBones.Head);

        //天球の位置を更新
        if (player != null)
        {
            cSphere.transform.position = playerPos;
            altitude = playerPos.y;

        }
        //空の観測者の高さは天球の y(頭は毎フレーム動くので、ライトの更新を待たずに渡す)
        ApplySkyObserverY();

        //リアルタイム更新しない場合処理を終了
        if (!isRealTimeMode)
        {
            //静的モードでの処理
            return;
        }

        //観測者プロファイルが切り替わったら見え方を読み直す(番号の比較だけなので毎フレーム呼んでよい)
        ApplyObserverProfile(false);

        //インターバルごとに更新
        time += Time.deltaTime;
        L_time += Time.deltaTime;
        slowTickTime += Time.deltaTime;
        pointCycleTime += Time.deltaTime;

        //前の FixedUpdate の天体の更新で予約したライトの更新(同じフレームに重ねないため1つずらす)
        if (isLightTickPending)
        {
            isLightTickPending = false;
            spread_lightPhase = 0; //ライトを一度にすべて更新したので、段に分けた更新の途中なら打ち切る
            LightModuleUpdate();
            //分散更新では、ライトの更新をしたフレームに天体を処理しない
            if (isSpreadBodyUpdate && !isJumping) { return; }
        }

        //分散更新: 天体ごとの更新を周期の中の FixedUpdate に分ける(ジャンプ中は従来どおり毎回すべて更新する)
        if (isSpreadBodyUpdate && !isJumping)
        {
            FixedUpdateSpread();
            return;
        }
        spread_remaining = 0; //従来の更新に戻ったら、途中の周期は捨てる(次に分散更新にしたときは新しい周期から始める)
        spread_lightPhase = 0; //ライトは従来どおり一度に更新する

        //ジャンプ中は景色が速く動くので、毎回更新する
        if (time < updateInterval && !isJumping)
        {
            //天体の更新がないフレームで、光点の段の惑星の測光を数個ずつ行う
            UpdatePointRoundRobinProfiled();
            return;
        }
        else
        {
            time = 0;
        }

        BodyTickBegin();
        BodyTickFull();
    }

    /// <summary>
    /// 天体の更新の前半(周期の始めに1回): デバッグ UI・ヨーイング・重力・天球の回転・星系図・温度光度コントロール・公転・観測者の位置。
    /// </summary>
    private void BodyTickBegin()
    {
        double prof = ProfileNow();

        if (isDebug)
        {
            testRotation = Quaternion.Euler(testRotationEuler);

            //オーナー以外がスライダーを動かすと、CheckSyncTrigger が値の変化を見てオーナーを取る
            //(受信時は ApplySync がスライダーを同期した値に合わせる)
            rotationAxis = Mathf.Lerp(0, 360, debug_rotAxisSc.value);
            latitude = Mathf.Lerp(-90, 90, debug_latSc.value);
            longitude = Mathf.Lerp(-180, 180, debug_lonSc.value);
            yawing = Mathf.Lerp(0, 360, debug_yawSc.value);

            //表示は値が変わったときだけ書き換える(文字列の連結と TMP の再構築を毎回しない)
            if (rotationAxis != debug_prevRotAxis) { debug_prevRotAxis = rotationAxis; debug_rotAxisT.text = rotationAxis.ToString() + "°"; }
            if (latitude != debug_prevLat) { debug_prevLat = latitude; debug_latT.text = latitude.ToString() + "°"; }
            if (longitude != debug_prevLon) { debug_prevLon = longitude; debug_lonT.text = longitude.ToString() + "°"; }
            if (yawing != debug_prevYaw) { debug_prevYaw = yawing; debug_yawT.text = yawing.ToString() + "°"; }

            //自動自転モード（テスト）
            if (isAutoRotationMode)
            {
                debug_yawSc.value += (debug_rotationSpeed / 360) * Mathf.Max(updateInterval, 0.005f);
                debug_yawSc.value %= 1;
            }

            if (isOpacityControl)
            {
                if (atmOpacity != debug_prevAtmOpacity) { debug_prevAtmOpacity = atmOpacity; debug_atmOpacityT.text = atmOpacity + " x"; }
                atmOpacity = Mathf.Lerp(0, 10, debug_atmOpacitySc.value * debug_atmOpacitySc.value);
            }

            surfVecObj.rotation = surfaceQ;
            //Debug.Log("surfaceQ" + surfaceQ);

            //appDiameterT.text = "視直径: " + appDiameter_planet[FindPlanetIndex(ext_name_planet)].ToString() + "°";

        }

        if (testText != null && testFloat != debug_prevTestFloat)
        {
            debug_prevTestFloat = testFloat;
            testText.text = "デバッグ: " + testFloat.ToString();
        }

        if (isDebug)
        {
            testRotation = Quaternion.Euler(testRotationEuler);
        }

        UpdateYawing(obs_body_index);
        UpdateGravity();

        RotationSet();

        if (isUseSystemMap)
        {
            StarSystemMapUpdate();
        }

        prof = ProfileAdd(PROF_BODY_OTHER, prof);

        //温度・光度コントロール: 恒星0番の温度・光度を、天体の更新の前に書き換える
        ApplyTempLumControl();

        PlanetPositionUpdate();
        //観測者の位置は、天体の相対位置を求める前(UpdatePlanet・UpdateStar の前)に、今の時刻の軌道の位置にする
        //(後に置くと 1 回前の更新の位置を使い、時間を加速すると観測者の移動量だけ天体がずれた軌道を通る)
        UpdateObserverBody();
        if (isJumping)
        {
            UpdatePointBodiesRoundRobin(); //ジャンプ中は天体の更新がない FixedUpdate がないので、ここで行う
            if (starMap != null) { starMap.transform.rotation = view_surfaceQUnity; } //星空はライトの更新でしか回らないので、天体に合わせる
        }
        ProfileAdd(PROF_ORBIT, prof);
    }

    /// <summary>
    /// 天体の更新の後半(従来の一度に更新する方式): すべての天体の位置・測光・描画順・塵円盤と、ライトの更新の予約。
    /// </summary>
    private void BodyTickFull()
    {
        double prof = ProfileNow();
        UpdatePlanet();
        //超低頻度ティック: 小さくなった惑星を光点の段に下げる(上げるのは UpdatePlanet ですぐに行う)
        if (slowTickTime >= slowTickInterval)
        {
            slowTickTime = 0f;
            SlowTickClassifyBodies();
        }
        //光点の段の惑星の測光の周期を始める(位置はこの更新で確定したものを読む)
        if (pointCycleTime >= pointUpdateInterval)
        {
            pointCycleTime = 0f;
            StartPointCycle();
        }
        prof = ProfileAdd(PROF_PLANET, prof);

        UpdateStar();
        prof = ProfileAdd(PROF_STAR, prof);

        double profSub = ProfileNow();
        UpdateRenderQueue();
        ProfileAdd(PROF_SUB_ORDER, profSub);

        profSub = ProfileNow();
        UpdateDisk();
        ProfileAdd(PROF_SUB_DISK, profSub);



        if (isExtractOnPlaymode)
        {
            ExtractStar();
            ExtractPlanet();
        }

        ProfileAddNoCount(PROF_BODY_OTHER, prof);

        //Light Module

        //ジャンプで空と惑星のメッシュを切り替えたときは、両方が重なって見えないよう同じフレームで空も更新する
        if (jump_isForceLight)
        {
            jump_isForceLight = false;
            isLightTickPending = false;
            L_time = 0;
            LightModuleUpdate();
            return;
        }

        if (L_time < lightUpdateInterval)
        {
            return;
        }
        else
        {
            L_time = 0;
        }

        //天体の更新と同じフレームに重ねず、次の FixedUpdate で行う(フレーム時間のピークを下げる)
        if (isStaggerLightTick)
        {
            isLightTickPending = true;
            return;
        }
        LightModuleUpdate();
    }

    //---------------- 負荷分散: 天体の分散更新(isSpreadBodyUpdate) ----------------

    /// <summary>
    /// 分散更新の FixedUpdate。1 フレームに行うのは次のどれか(重い処理どうしを重ねない):
    /// ・周期の始め(StartSpreadCycle)だけ。ライトの段の途中なら、段が終わるまで待つ
    /// ・ライトの段 2(UpdateLight)だけ
    /// ・ライトの段 1(惑星の光源)・段 3(大気・雲・星空)・段なし のフレームでは、天体を残りのフレーム数で割った数ずつ処理する
    /// </summary>
    private void FixedUpdateSpread()
    {
        //周期の途中で星系・天体の数が変わったら(同期の受信など)、周期を始め直す
        if (spread_remaining > 0 && (spread_system != curSystem || spread_total != GetSpreadTotal()))
        {
            spread_remaining = 0;
            time = updateInterval;
        }

        //周期の始めは、それだけを1フレームで行う(ライトの更新は次のフレームから)
        if (spread_remaining <= 0 && time >= updateInterval && spread_lightPhase == 0)
        {
            time = 0;
            StartSpreadCycle(); //一度に更新したとき(観測者の天体が変わったなど)も、このフレームはここまで
            return;
        }

        //ライトの更新を段に分けて始める
        if (spread_lightPhase == 0 && L_time >= lightUpdateInterval)
        {
            L_time = 0;
            spread_lightPhase = 1;
        }

        if (spread_lightPhase == 2)
        {
            //最も重い段なので、このフレームは天体を処理しない
            LightPhaseLight();
            spread_lightPhase = 3;
            return;
        }
        if (spread_lightPhase == 1)
        {
            LightPhasePlanet();
            spread_lightPhase = 2;
        }
        else if (spread_lightPhase == 3)
        {
            LightPhaseSky();
            spread_lightPhase = 0;
        }

        if (spread_remaining > 0)
        {
            double prof = ProfileNow();
            UpdateSpreadSlice();
            ProfileAdd(PROF_SUB_SPREAD, prof);
        }

        UpdatePointRoundRobinProfiled();
    }

    /// <summary>
    /// 分散更新で、今のフレーム(番号 0)から次の周期の始めの前までの frames フレームのうち、ライトの段 2(天体を処理しないフレーム)になる数の見積もり。
    /// 今のフレームの段を進めた後に呼ぶ。
    /// </summary>
    private int CountSpreadLightFrames(int frames, float dt)
    {
        if (frames <= 1) { return 0; }
        //次の段 2 のフレームの番号
        int next;
        if (spread_lightPhase == 2)
        {
            next = 1;
        }
        else
        {
            //段 3 が残っていれば、次の更新を始められるのは 2 フレーム後から
            int minStart = spread_lightPhase == 3 ? 2 : 1;
            int start = Mathf.CeilToInt((lightUpdateInterval - L_time) / dt - 1e-3f);
            next = Mathf.Max(start, minStart) + 1;
        }
        int period = Mathf.Max(Mathf.CeilToInt(lightUpdateInterval / dt - 1e-3f), SPREAD_LIGHT_PHASES);
        int n = 0;
        for (int idx = next; idx < frames; idx += period) { n++; }
        return n;
    }

    //光点の段の惑星の測光を数個ずつ行う(処理時間はラウンドロビンの区間に入れる)
    private void UpdatePointRoundRobinProfiled()
    {
        if (!isUsePointRoundRobin) { return; }
        double profRR = ProfileNow();
        UpdatePointBodiesRoundRobin();
        ProfileAdd(PROF_SUB_RR, profRR);
    }

    //分散更新の対象の天体の数(現在の星系の惑星 + 恒星)
    private int GetSpreadTotal()
    {
        return (curPlanetEnd - curPlanetStart) + (curStarEnd - curStarStart);
    }

    /// <summary>
    /// 分散更新の周期を始める。前半(公転・天球の回転など)はここで1回だけ行い、周期の中のどの天体もこの時刻・回転で求める。
    /// ジャンプを始めた・観測者の天体や星系が変わった周期は、景色が天体ごとにばらばらに飛ばないよう一度に更新して false を返す。
    /// </summary>
    private bool StartSpreadCycle()
    {
        string prevName = obs_body_name_prev;
        int prevSys = curSystem;
        BodyTickBegin();

        if (isJumping || jump_isForceLight || prevName != obs_body_name_prev || prevSys != curSystem)
        {
            spread_remaining = 0;
            BodyTickFull();
            return false;
        }

        double prof = ProfileNow();
        //UpdatePlanet・UpdateStar の前処理(周期の中では観測者の高さ・地平線はこの値を使う)
        EnsureOcclusionArrays();
        UpdateAtmParams();
        UpdateHorizonGlobal(atm_h0);
        EnsurePointBlocks();
        EnsureTierArrays();

        //段の判定と光点の段の周期は、前の周期で求めた値で行う
        if (slowTickTime >= slowTickInterval)
        {
            slowTickTime = 0f;
            SlowTickClassifyBodies();
        }
        if (pointCycleTime >= pointUpdateInterval)
        {
            pointCycleTime = 0f;
            StartPointCycle();
        }

        //背景恒星(明るさはもともと bgStarsPerTick 個ずつ)
        UpdateBackgroundStars(!IsRenderQueueReady());

        if (isExtractOnPlaymode)
        {
            ExtractStar();
            ExtractPlanet();
        }
        ProfileAdd(PROF_BODY_OTHER, prof);

        spread_system = curSystem;
        spread_total = GetSpreadTotal();
        spread_cursor = 0;
        spread_remaining = spread_total;
        return true;
    }

    /// <summary>
    /// 分散更新の1回分: 周期の残りの天体を、次の周期の始めまでに天体を処理できるフレームの数(ライトの段 2 のフレームを除いた見積もり)で割った数だけ、惑星 → 恒星の順に処理する。
    /// 均等に割るので、周期の終わりに何もしないフレームが余らない。
    /// 天体ごとに位置・測光・Transform・描画順・回折スパイクの遮蔽・その天体の塵円盤を更新する(描画順・遮蔽は、まだ番の来ていない天体の前の周期の値と比べる)。
    /// 周期の時間を過ぎても残っていれば、一度に片付けず、周期全体で均等に割ったときの数ずつ続ける。
    /// </summary>
    private void UpdateSpreadSlice()
    {
        float dt = Mathf.Max(Time.deltaTime, 1e-4f);
        int count;
        //次の周期の始めの前までのフレームの数(今のフレームを含む。time がそれぞれ updateInterval 未満のフレーム)
        int framesLeft = time < updateInterval ? Mathf.CeilToInt((updateInterval - time) / dt - 1e-3f) : 0;
        if (framesLeft >= 1)
        {
            int slots = Mathf.Max(framesLeft - CountSpreadLightFrames(framesLeft, dt), 1);
            count = (spread_remaining + slots - 1) / slots;
        }
        else
        {
            //周期を過ぎた: 周期の始め・ライトの段 2 のフレームを除いて、周期全体で均等に割ったときの数
            int framesAll = Mathf.Max(Mathf.RoundToInt(updateInterval / dt) - 2, 1);
            count = (spread_total + framesAll - 1) / framesAll;
        }

        int planetCount = curPlanetEnd - curPlanetStart;
        bool isOrderReady = IsRenderQueueReady();
        spread_isDiskDist = false;
        for (int k = 0; k < count && spread_remaining > 0; k++)
        {
            int ka = spread_cursor;
            spread_cursor++;
            spread_remaining--;

            if (ka < planetCount)
            {
                int i = curPlanetStart + ka;
                UpdatePlanetSingle(i);
                UpdateDiskForHost((int)PlanetParentTypes.Planet, i);
            }
            else
            {
                int s = curStarStart + ka - planetCount;
                UpdateStarSingle(s);
                UpdateDiskForHost((int)PlanetParentTypes.Star, s);
            }
            if (isOrderReady) { UpdateRenderQueueSingle(ka); }
            UpdateSpikeOcclusionSingle(ka);
        }
    }

    //観測者の天体と位置を設定する(PlanetPositionUpdate の直後に呼ぶ)
    //番号は名前が変わったときだけ探す(文字列の比較のループと、フリーモードで毎回出る「見つかりませんでした」のログを避ける)
    //天体が変わったら、isUseJump ならジャンプを始め、そうでなければ(最初・エディタ・フリーモードにするときも)一瞬で移動する
    private void UpdateObserverBody()
    {
        if (obs_body_name != obs_body_name_prev)
        {
            bool isFirst = obs_body_name_prev == null;
            int from = isJumping ? -1 : obs_lastBody;
            obs_body_name_prev = obs_body_name;
            int to = (obs_body_name == null || obs_body_name == "") ? -1 : FindPlanetIndex(obs_body_name);

            bool isStarted = false;
            bool isTryJump = isUseJump && !isFirst && !jump_isSkipNext && to != -1;
            if (isTryJump) { isStarted = StartJump(from, to); }
            //同期で始まるはずのジャンプが始められなかったとき(出発点が別の星系・目的の天体の中にいる など)
            if (isTryJump && !isStarted && jump_isRemote) { Debug.Log("StE_Sync: 受信したジャンプを始められないので一瞬で移動します (出発 " + from + " → 目的 " + to + "・星系 " + curSystem + ")"); }
            if (!isStarted) { LandOn(to); }
            jump_isSkipNext = false;
            jump_pendingTime = 0f;
            return;
        }

        if (isJumping)
        {
            UpdateJump();
            return;
        }

        if (obs_body_index != -1)
        {
            SetObserverRef(obs_body_index, curSystem, Vector3.zero);
            return;
        }

        //フリーモード: 座標(現在の星系の原点から)は星系図のマーカー・同期で決まる。最寄りの星系が変わったら切り替える
        //(他のプレイヤーはオーナーの星系に合わせる)
        systemCheckTime += Mathf.Max(Time.deltaTime, updateInterval);
        if (systemCheckTime >= systemCheckInterval)
        {
            systemCheckTime = 0f;
            if (IsSyncOwner()) { SwitchSystem(FindNearestSystem()); }
        }
        SetObserverRef(-1, curSystem, obs_position);
    }

    private int obs_lastBody = -1; //今いる(最後に着いた)天体。-1 はフリーモード

    /// <summary>
    /// 観測者を天体 to に固定する(-1 ならフリーモード)。天体の属する星系に切り替え、大気・地表も切り替える。
    /// </summary>
    private void LandOn(int to)
    {
        bool wasJumping = isJumping;
        isJumping = false;
        jump_isSpace = false;
        jump_altKm = 0f;
        jump_atmFade = 1f;
        jump_landedBody = -1;
        if (wasJumping) { jump_isForceLight = true; }

        obs_body_index = to;
        obs_lastBody = to;
        if (to != -1)
        {
            SwitchSystem(system_planet[to]);
            SetLandedBody(to);
        }
        else if (wasJumping)
        {
            SetLandedBody(-1);
        }
        //(ジャンプ中でなければ、フリーモード(-1)では従来どおり isLanded を変えない)

        //観測者の天体・その親・遮蔽天体は常にフル更新にする
        EnsureTierArrays();
        RebuildForceFull();

        //観測者の天体の大気に切り替える(大気密度も大気の初期値に戻す)
        ApplyObsAtmosphere(to, true);
        ApplyObsGround(to);
        KeepSyncedOpacity();
        jump_isRemote = false;

        if (to != -1) { SetObserverRef(to, curSystem, Vector3.zero); }
        else { SetObserverRef(-1, curSystem, obs_position); }

        //着いた天体の自転で、天球の向きを求め直す
        UpdateYawing(to);
        RotationSet();
        sky_isObserverYSet = false;
        ApplySkyObserverY();
    }

    //地表で描く天体(メッシュを隠す)を設定する。-1 ならなし
    private void SetLandedBody(int index)
    {
        for (int i = 0; i < isLanded.Length; i++)
        {
            isLanded[i] = i == index;
        }
    }

    //同期で始まった移動で大気密度が初期値に変わったときに、自分の操作とみなしてオーナーを取らないようにする
    private void KeepSyncedOpacity()
    {
        if (jump_isRemote && !IsSyncOwner()) { sync_prevAtmOpacity = atmOpacity; }
    }

    /// <summary>
    /// 観測者の位置を、星系 refSys の天体 refBody(-1 なら星系の原点)からのオフセット(スケール済みkm)で設定する。
    /// 現在の星系と違う星系の天体でもよい(系の位置の差は double で計算する)
    /// </summary>
    private void SetObserverRef(int refBody, int refSys, Vector3 offset)
    {
        obs_refBody = refBody;
        obs_refSys = refSys;
        obs_refOffset = offset;
        Vector3 p = refBody >= 0 ? position_planet[refBody] : Vector3.zero;
        if (refSys == curSystem)
        {
            obs_base = p;
            obs_offset = offset;
        }
        else
        {
            obs_base = Vector3.zero;
            obs_offset = new Vector3(
                (float)(posX_sys[refSys] - posX_sys[curSystem] + p.x + offset.x),
                (float)(posY_sys[refSys] - posY_sys[curSystem] + p.y + offset.y),
                (float)(posZ_sys[refSys] - posZ_sys[curSystem] + p.z + offset.z));
        }
        obs_position = obs_base + obs_offset;
    }

    //---------------- 多星系 ----------------
    //計算するのは現在の星系の天体だけ。他の星系は恒星だけを、位置を固定した光点(背景恒星)として描く

    /// <summary>
    /// 星系の配列を確かめ(再インポート前・長さが合わないときは全体を1つの星系とみなす)、観測者の天体がある星系を現在の星系にする。
    /// ライト・描画の初期化より前に呼ぶ
    /// </summary>
    private void InitSystems()
    {
        isSystemReady = false;
        int starNum = name_star != null ? name_star.Length : 0;
        int planetNum = name_planet != null ? name_planet.Length : 0;
        int orbitNum = orbitOrderType != null ? orbitOrderType.Length : 0;
        int n = name_sys != null ? name_sys.Length : 0;

        bool isValid = n > 0 && system_star != null && system_star.Length == starNum && system_planet != null && system_planet.Length == planetNum
            && posX_sys != null && posX_sys.Length == n && posY_sys != null && posY_sys.Length == n && posZ_sys != null && posZ_sys.Length == n
            && starStart_sys != null && starStart_sys.Length == n && starEnd_sys != null && starEnd_sys.Length == n
            && planetStart_sys != null && planetStart_sys.Length == n && planetEnd_sys != null && planetEnd_sys.Length == n
            && orbitStart_sys != null && orbitStart_sys.Length == n && orbitEnd_sys != null && orbitEnd_sys.Length == n;
        if (isValid) { isValid = starEnd_sys[n - 1] == starNum && planetEnd_sys[n - 1] == planetNum && orbitEnd_sys[n - 1] == orbitNum; }
        if (!isValid)
        {
            name_sys = new string[] { "" };
            posX_sys = new double[1];
            posY_sys = new double[1];
            posZ_sys = new double[1];
            starStart_sys = new int[1];
            starEnd_sys = new int[] { starNum };
            planetStart_sys = new int[1];
            planetEnd_sys = new int[] { planetNum };
            orbitStart_sys = new int[1];
            orbitEnd_sys = new int[] { orbitNum };
            system_star = new int[starNum];
            system_planet = new int[planetNum];
        }

        int sys = 0;
        for (int i = 0; i < planetNum; i++)
        {
            if (name_planet[i] == obs_body_name) { sys = system_planet[i]; break; }
        }
        SetCurrentSystem(sys);

        //最初の UpdateObserverBody までは、保存された位置を使う(未設定だと恒星との距離が0になる)
        obs_refBody = -1;
        obs_refSys = sys;
        obs_refOffset = obs_position;
        obs_base = Vector3.zero;
        obs_offset = obs_position;
    }

    //現在の星系の範囲 [start, end) を差し替える
    private void SetCurrentSystem(int sys)
    {
        curSystem = sys;
        curStarStart = starStart_sys[sys];
        curStarEnd = starEnd_sys[sys];
        curPlanetStart = planetStart_sys[sys];
        curPlanetEnd = planetEnd_sys[sys];
        pointCursor = curPlanetStart;
        pointRemaining = 0;
    }

    //現在の星系のライト番号の一覧を作る(LightInit の最後と、星系を切り替えたとき)
    private void BuildActiveLights()
    {
        if (L_active == null || L_active.Length != L_lightObj.Length) { L_active = new int[L_lightObj.Length]; }
        L_activeCount = 0;
        for (int i = curStarStart; i < curStarEnd; i++)
        {
            L_active[L_activeCount] = i; //恒星 i のライト番号は i
            L_activeCount++;
        }
        for (int i = curPlanetStart; i < curPlanetEnd; i++)
        {
            if (!isUseLight[i]) { continue; }
            L_active[L_activeCount] = lightIndex_planet[i];
            L_activeCount++;
        }
    }

    /// <summary>
    /// すべての星系の天体の位置を1度だけ求め(他の星系の恒星はこの位置で固定する)、他の星系の天体を止めて、背景恒星の一覧を作る。
    /// LightInit・InitRenderQueue の後に呼ぶ
    /// </summary>
    private void InitBackgroundStars()
    {
        if (orbitOrderType != null && orbitOrderIndex != null && orbitOrderType.Length == orbitOrderIndex.Length)
        {
            UpdateOrbitRange(0, orbitOrderType.Length, GetSimSeconds());
        }
        EnsurePointBlocks();
        for (int s = 0; s < name_sys.Length; s++)
        {
            if (s != curSystem) { DeactivateSystem(s); }
        }
        BuildBackgroundStars();
        isSystemReady = true;
    }

    /// <summary>
    /// 現在の星系を切り替える(切り替えの処理はここにまとめる)。元の星系の惑星を止め、恒星を背景恒星にし、移った先の星系を計算の範囲にする。
    /// フリーモードなら観測者の座標も新しい星系の原点からに付け替える(ジャンプ中・天体にいるときは基準の天体から求めるので不要)
    /// </summary>
    private void SwitchSystem(int next)
    {
        if (next == curSystem || next < 0 || next >= name_sys.Length) { return; }
        int prev = curSystem;

        if (obs_body_index == -1 && !isJumping)
        {
            obs_position = new Vector3(
                (float)(obs_position.x + (posX_sys[prev] - posX_sys[next])),
                (float)(obs_position.y + (posY_sys[prev] - posY_sys[next])),
                (float)(obs_position.z + (posZ_sys[prev] - posZ_sys[next])));
        }

        SetCurrentSystem(next);
        DeactivateSystem(prev);
        PlanetPositionUpdate();
        BuildActiveLights();
        UpdateStarColorCache();
        BuildBackgroundStars();
        Debug.Log("StE_System: 星系を切り替えました " + name_sys[prev] + " → " + name_sys[next]);
    }

    //観測者から最も近い星系。現在の星系より systemHysteresis の割合だけ近いものがなければ現在の星系のまま
    private int FindNearestSystem()
    {
        int best = curSystem;
        double bestDist = CalcSystemDistance(curSystem) / (1.0 + systemHysteresis);
        for (int s = 0; s < name_sys.Length; s++)
        {
            if (s == curSystem) { continue; }
            double d = CalcSystemDistance(s);
            if (d < bestDist) { best = s; bestDist = d; }
        }
        return best;
    }

    private double CalcSystemDistance(int s)
    {
        double x = posX_sys[s] - posX_sys[curSystem] - obs_position.x;
        double y = posY_sys[s] - posY_sys[curSystem] - obs_position.y;
        double z = posZ_sys[s] - posZ_sys[curSystem] - obs_position.z;
        return Math.Sqrt(x * x + y * y + z * z);
    }

    //星系 s の天体を止める。惑星は非表示、恒星はメッシュ・回折スパイク・ライトを切る(光点は UpdateBackgroundStars が描く)
    private void DeactivateSystem(int s)
    {
        bool hasLight = L_flux != null && L_lightObj != null && L_flux.Length == L_lightObj.Length;

        for (int i = planetStart_sys[s]; i < planetEnd_sys[s]; i++)
        {
            if (body_planet[i] != null && body_planet[i].activeSelf) { body_planet[i].SetActive(false); }
            isLanded[i] = false;
            distance_planet[i] = -1; //GetRenderDistance・表示では対象外
            appDiameter_planet[i] = 0;
            flux_planet_obs[i] = MIN_F;
            flux_planet_obs_surface[i] = MIN_F;
            if (bodyTier != null && i < bodyTier.Length) { bodyTier[i] = BODY_TIER_FULL; } //戻ったときは最初からフル更新にする
            if (spikeIntensity_planet != null && i < spikeIntensity_planet.Length) { spikeIntensity_planet[i] = 0f; }
            if (hasLight && isUseLight[i]) { ClearLight(lightIndex_planet[i]); }
        }

        for (int i = starStart_sys[s]; i < starEnd_sys[s]; i++)
        {
            if (mesh_star[i] != null && mesh_star[i].enabled) { mesh_star[i].enabled = false; }
            MeshRenderer spike = GetRenderer(spike_star, i);
            if (spike != null && spike.enabled) { spike.enabled = false; }
            if (spikeIntensity_star != null && i < spikeIntensity_star.Length) { spikeIntensity_star[i] = 0f; }
            if (lightObj_star[i] != null && lightObj_star[i].enabled) { lightObj_star[i].enabled = false; }
            if (hasLight) { ClearLight(i); }

            //光点は現在の星系のどの天体よりも奥の深度で描く(深度の順位 -1)
            if (IsRenderQueueReady())
            {
                renderQueue_star[i] = -1; //戻ったときに必ず設定し直す
                depthRank_star[i] = -1;
                SetOrderedDepthIfExists(GetRenderer(point_star, i), GetBlock(pointBlock_star, i), -1);
            }
        }
    }

    private void ClearLight(int li)
    {
        L_flux[li] = 0f;
        L_fluxBol[li] = 0f;
        L_flux_light[li] = 0f;
        L_flux_surface[li] = 0f;
        L_surfaceBrightness[li] = 0f;
        L_fluxRatio[li] = 0f;
        L_fluxRatio_light[li] = 0f;
        L_fluxRatio_surface[li] = 0f;
    }

    //背景恒星の一覧と、現在の星系の原点から見た位置を作る(恒星の、系の中での位置は最後に計算したもので固定)
    private void BuildBackgroundStars()
    {
        int n = name_star.Length;
        if (bg_idx == null || bg_idx.Length != n)
        {
            bg_idx = new int[n];
            bg_base = new Vector3[n];
        }
        bg_count = 0;
        bg_cursor = 0;
        for (int i = 0; i < n; i++)
        {
            int s = system_star[i];
            if (s == curSystem) { continue; }
            bg_idx[bg_count] = i;
            bg_count++;
            bg_base[i] = new Vector3(
                (float)(posX_sys[s] - posX_sys[curSystem] + position_star[i].x),
                (float)(posY_sys[s] - posY_sys[curSystem] + position_star[i].y),
                (float)(posZ_sys[s] - posZ_sys[curSystem] + position_star[i].z));
        }
        bg_isPhotoAll = true;
    }

    private bool bg_isPhotoAll; //次の更新で、すべての背景恒星の明るさを求める

    /// <summary>
    /// 背景恒星: 方向・距離は毎回、明るさ(等級・大気減光・光点)は bgStarsPerTick 個ずつ順番に求める(isAll なら全部)。
    /// </summary>
    private void UpdateBackgroundStars(bool isAll)
    {
        if (bg_count <= 0) { return; }
        if (bg_isPhotoAll) { isAll = true; }
        bg_isPhotoAll = false;

        Vector3 center = cSphere.transform.position;
        int photoStart = bg_cursor;
        for (int n = 0; n < bg_count; n++)
        {
            int i = bg_idx[n];
            Vector3 rel = (bg_base[i] - obs_base) - obs_offset;
            float dist = rel.magnitude;
            if (!(dist > 0f)) { continue; }
            Vector3 dir = rel / dist;

            positionRelative_star[i] = rel;
            distance_star[i] = (float)(dist / scaledAU); //AU
            view_position_starUnity[i] = view_surfaceQUnity * (new Vector3(dir.x, dir.z, dir.y) * (float)distUnity);
            Transform tr = body_star[i].transform;
            tr.position = center + view_position_starUnity[i];

            int order = n - photoStart;
            if (order < 0) { order += bg_count; }
            if (!isAll && order >= bgStarsPerTick) { continue; }

            float diameterDeg = 2f * Mathf.Rad2Deg * Mathf.Atan((float)rad_star[i] / dist);
            appDiameter_star[i] = diameterDeg;
            float bodyScale = (float)(rad_star[i] * distUnity / dist);
            tr.localScale = new Vector3(bodyScale, bodyScale, bodyScale);

            obsFlux_star[i] = lum[i] / ((double)distance_star[i] * distance_star[i]);
            obsFlux_star_vis[i] = obsFlux_star[i] * TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], (float)teff_star[i]);
            appMagn_star[i] = CalcVisMagnitude(obsFlux_star_vis[i]);

            height_star[i] = Vector3.Dot(surfaceVec, dir);
            height_star_angle[i] = Mathf.Rad2Deg * Mathf.Asin(Mathf.Clamp(height_star[i], -1f, 1f));

            //大気減光・地平線(現在の星系の恒星と同じ式)
            float airmass = (float)CalcAirMass(height_star[i], diameterDeg, false);
            Vector3 trans = atm_isValid ? CalcStETransmittance(height_star[i]) : Vector3.one;
            float surfaceFlux = CalcSurfaceFlux(obsFlux_star_vis[i], airmass, trans);
            float exposureness = jump_isSpace ? 1f : CalcExposureness(height_star_angle[i], diameterDeg, GetHorizonDeg());
            obsFlux_star_surface[i] = Mathf.Lerp(surfaceFlux * atmOpacity * atmOpacity, surfaceFlux, exposureness);

            Color col = ObsTempToColor((float)teff_star[i]) * GetAtmReddening(airmass, trans);
            UpdatePoint(GetRenderer(point_star, i), GetBlock(pointBlock_star, i), null, null,
                diameterDeg, CalcVisMagnitude(obsFlux_star_surface[i]), col, Vector4.zero, false);
        }
        if (!isAll) { bg_cursor = (bg_cursor + bgStarsPerTick) % bg_count; }
    }

    //---------------- ジャンプ ----------------
    //固定を外して目的の天体まで動かし、着いたら固定する。行程の割合から、出発点か目的地の表面までの距離(対数)を決める。
    //目的の天体は公転・自転を続けるので、毎回今の位置・姿勢に向かって求め直す(着いたときにぴったり合う)。
    //地表に近い間(JUMP_ATM_TOP_H)は空(StEAtmosphere)で、それより上は惑星のメッシュで描く。
    //空は真上がワールドの上なので、視点の回転は目的地の大気に入る前に終える

    //着陸・離陸の天体ごとの高度(スケール済みkm)。CalcJumpAltitudes が求める
    private double jump_far, jump_near; //上空での向きの切り替えの範囲(この間で、相手の天体の方向 ⇔ 着地点の真上)
    private double jump_top; //空で描く高度の上限

    private void CalcJumpAltitudes(int body, double gap)
    {
        double half = gap * 0.5;
        if (body < 0)
        {
            jump_far = half;
            jump_near = half * 0.5;
            jump_top = 0;
            return;
        }
        double h = atmScaleHeight; //km
        if (atmIndex_planet != null && scaleHeight_atm != null && body < atmIndex_planet.Length)
        {
            int a = atmIndex_planet[body];
            if (a >= 0 && a < scaleHeight_atm.Length) { h = scaleHeight_atm[a]; }
        }
        double top = Math.Max(JUMP_ATM_TOP_H * h * scale, 0.01 * rad_planet[body]);
        jump_far = Math.Min(20.0 * rad_planet[body], half);
        jump_near = Math.Min(1.5 * top, jump_far * 0.5);
        jump_top = jump_near / 1.5;
    }

    //x が a のとき 0、b のとき 1 になる、対数での割合(0〜1)
    private float LogRatio(double a, double b, double x)
    {
        if (!(a > 0) || !(b > 0) || !(x > 0) || a == b) { return 0f; }
        return Mathf.Clamp01((float)(Math.Log(x / a) / Math.Log(b / a)));
    }

    private float SmoothRatio(float t)
    {
        t = Mathf.Clamp01(t);
        return t * t * (3f - 2f * t);
    }

    /// <summary>
    /// 現在の星系にない惑星の位置を、親をたどって求める(position_* に入れる。現在の星系の惑星は計算済みなので何もしない)。
    /// </summary>
    private void UpdateBodyChain(int planet)
    {
        if (planet < 0 || system_planet[planet] == curSystem) { return; }
        if (jump_chainType == null)
        {
            jump_chainType = new int[16];
            jump_chainIndex = new int[16];
        }
        int count = 0;
        int type = (int)PlanetParentTypes.Planet;
        int idx = planet;
        while (idx >= 0 && count < jump_chainType.Length)
        {
            jump_chainType[count] = type;
            jump_chainIndex[count] = idx;
            count++;
            if (type == (int)PlanetParentTypes.Planet) { type = (int)parentType_planet[idx]; idx = parentIndex_planet[idx]; }
            else if (type == (int)PlanetParentTypes.Star) { type = (int)parentType_star[idx]; idx = parentIndex_star[idx]; }
            else if (type == (int)PlanetParentTypes.BaryCenter) { type = (int)parentType_bary[idx]; idx = parentIndex_bary[idx]; }
            else { idx = -1; }
        }
        double simSeconds = GetSimSeconds();
        for (int k = count - 1; k >= 0; k--)
        {
            if (jump_chainType[k] == (int)PlanetParentTypes.Planet) { UpdatePlanetOrbit(jump_chainIndex[k], simSeconds); }
            else if (jump_chainType[k] == (int)PlanetParentTypes.Star) { UpdateStarOrbit(jump_chainIndex[k], simSeconds); }
            else if (jump_chainType[k] == (int)PlanetParentTypes.BaryCenter) { UpdateBaryOrbit(jump_chainIndex[k], simSeconds); }
        }
    }
    private int[] jump_chainType, jump_chainIndex;

    //出発点から目的の天体への向き jump_dir と、中心どうしの距離 jump_dist(スケール済みkm)
    private Vector3 jump_dir;
    private double jump_dist;
    private void CalcJumpLine()
    {
        UpdateBodyChain(jump_fromRef);
        UpdateBodyChain(jump_to);
        int sysTo = system_planet[jump_to];
        Vector3 rel = position_planet[jump_to] - (jump_fromRef >= 0 ? position_planet[jump_fromRef] : Vector3.zero);
        rel = rel - jump_fromOffset;
        double x = posX_sys[sysTo] - posX_sys[jump_fromSys] + rel.x;
        double y = posY_sys[sysTo] - posY_sys[jump_fromSys] + rel.y;
        double z = posZ_sys[sysTo] - posZ_sys[jump_fromSys] + rel.z;
        jump_dist = Math.Sqrt(x * x + y * y + z * z);
        jump_dir = jump_dist > 0 ? new Vector3((float)(x / jump_dist), (float)(y / jump_dist), (float)(z / jump_dist)) : Vector3.up;
    }

    /// <summary>
    /// ジャンプを始める。from は今いる天体(-1 はフリーモード・ジャンプの途中で、今の位置から飛ぶ)。
    /// 目的の天体の中にいるなど、飛べないときは false(呼び出し側で一瞬で移動する)
    /// </summary>
    private bool StartJump(int from, int to)
    {
        if (from == to || (from >= 0 && system_planet[from] != curSystem)) { return false; }

        jump_from = from;
        jump_to = to;
        if (from >= 0)
        {
            jump_fromRef = from;
            jump_fromSys = system_planet[from];
            jump_fromOffset = Vector3.zero;
        }
        else if (isJumping)
        {
            jump_fromRef = obs_refBody;
            jump_fromSys = obs_refSys;
            jump_fromOffset = obs_refOffset;
        }
        else
        {
            jump_fromRef = -1;
            jump_fromSys = curSystem;
            jump_fromOffset = obs_position;
        }
        jump_fromAxis = obs_lastAxis;
        jump_fromLat = obs_lastLat;
        jump_fromLon = obs_lastLon;
        jump_fromYaw = obs_lastYaw;
        jump_fromRot = obs_lastRot;
        jump_fromView = obs_lastView;

        CalcJumpLine();
        if (!(jump_dist > rad_planet[to] * 1.0001)) { return false; }

        //着地点。同期で始まったときは、オーナーが決めた緯度・経度・回転を受け取っている
        if (!jump_isRemote) { ChooseLanding(); }

        isJumping = true;
        jump_time = jump_pendingTime;
        jump_prevTime = Time.time;
        jump_isSkyTo = false;
        jump_landedBody = from;
        SetLandedBody(from);
        obs_body_index = -1;
        obs_lastBody = -1;
        EnsureTierArrays();
        RebuildForceFull();
        UpdateJump();
        return true;
    }

    /// <summary>
    /// 着地点を選ぶ: 元いた天体が同じ星系にあれば、到着する時刻にそれが高度 jumpOriginAltitude 以上に見える、今の緯度・経度から最も近い所にする。
    /// isJumpFaceOrigin なら、元いた天体がプレイヤーの正面に来るよう観測者の回転も決める。別の星系からなら今の緯度・経度のまま
    /// </summary>
    private void ChooseLanding()
    {
        if (jump_from < 0 || system_planet[jump_to] != jump_fromSys) { return; }
        if (!isJumpSelectLanding && !isJumpFaceOrigin) { return; }

        //到着する時刻での位置・自転
        long save = sDate;
        long res = sd_res > 0 ? sd_res : 1000L;
        sDate = save + (long)Math.Round(res * (double)jumpDuration * timeFactor);
        PlanetPositionUpdate();
        Vector3 toOrigin = (position_planet[jump_from] - position_planet[jump_to]).normalized;
        float yaw = CalcYawing(jump_to, yawing);
        sDate = save;
        PlanetPositionUpdate();

        Vector3 up = CalcUpVector(CalcSurfaceView(rotationAxis, latitude, yaw + longitude));
        if (isJumpSelectLanding && Vector3.Dot(up, toOrigin) < Mathf.Sin(jumpOriginAltitude * Mathf.Deg2Rad))
        {
            //今の真上から、元いた天体の方向へ必要な分だけ傾ける
            Vector3 side = up - Vector3.Dot(up, toOrigin) * toOrigin;
            if (side.sqrMagnitude < 1e-8f) { side = Vector3.Cross(toOrigin, Mathf.Abs(toOrigin.z) < 0.9f ? Vector3.forward : Vector3.right); }
            float ang = (90f - jumpOriginAltitude) * Mathf.Deg2Rad;
            up = toOrigin * Mathf.Cos(ang) + side.normalized * Mathf.Sin(ang);

            //真上のベクトル(-cosφ sinψ, cosφ cosψ, sinφ)から、φ = 自転軸 + 緯度、ψ = ヨーイング + 経度 を求める
            float phi = Mathf.Asin(Mathf.Clamp(up.z, -1f, 1f)) * Mathf.Rad2Deg;
            float psi = Mathf.Atan2(-up.x, up.y) * Mathf.Rad2Deg;
            float lat = WrapDegree(phi - rotationAxis);
            float lat2 = WrapDegree(180f - phi - rotationAxis); //同じ点の別の表し方(極をまたぐ)
            if (Mathf.Abs(lat2) < Mathf.Abs(lat))
            {
                lat = lat2;
                psi += 180f;
            }
            latitude = Mathf.Clamp(lat, -90f, 90f);
            longitude = WrapDegree(psi - yaw);
            SetRotationSliders();
        }

        if (isJumpFaceOrigin)
        {
            //観測者の回転がないときの、元いた天体の方位
            Vector3 v = CalcSurfaceView(rotationAxis, latitude, yaw + longitude) * new Vector3(toOrigin.x, toOrigin.z, toOrigin.y);
            float headYaw = 0f;
            VRCPlayerApi local = Networking.LocalPlayer;
            if (Utilities.IsValid(local))
            {
                Vector3 f = local.GetTrackingData(VRCPlayerApi.TrackingDataType.Head).rotation * Vector3.forward;
                headYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            }
            obs_rotation = Quaternion.Euler(0f, Mathf.Atan2(v.x, v.z) * Mathf.Rad2Deg - headYaw, 0f);
        }
    }

    //角度(度)を -180〜180 にする
    private float WrapDegree(float deg)
    {
        return deg - Mathf.Floor((deg + 180f) / 360f) * 360f;
    }

    /// <summary>
    /// ジャンプを進めて、観測者の位置と天球の向きを求める(天体の更新ごと。PlanetPositionUpdate の後)。
    /// </summary>
    private void UpdateJump()
    {
        float now = Time.time;
        jump_time += Mathf.Max(now - jump_prevTime, 0f);
        jump_prevTime = now;
        float p = jump_time / Mathf.Max(jumpDuration, 0.1f);
        if (p >= 1f)
        {
            LandOn(jump_to);
            return;
        }

        CalcJumpLine();
        double radA = jump_from >= 0 ? rad_planet[jump_from] : 0;
        double radB = rad_planet[jump_to];
        double gap = Math.Max(jump_dist - radA - radB, 1e-3 * radB); //表面どうしの間隔
        double half = gap * 0.5;
        double hB = Math.Min(jumpMinAltitude * 0.001 * scale, gap * 0.01); //始めと終わりの高度
        double hA = jump_from >= 0 ? hB : gap * 0.001; //何もない所から飛ぶときは、高度の代わりに間隔の 1/1000 から始める

        //行程の割合 s から、出発点の側か目的地の側かと、その表面からの距離 alt を決める
        double s = p;
        bool isFromSide;
        double alt;
        if (jumpMode == JumpMode.Decay)
        {
            //目的地までの距離を対数で縮める。出だしだけ加速区間を入れる
            double a = jumpAccelRatio;
            if (a > 0) { s = p < a ? p * p / (2.0 * a) / (1.0 - 0.5 * a) : (p - 0.5 * a) / (1.0 - 0.5 * a); }
            alt = hB * Math.Pow(gap / hB, 1.0 - s);
            isFromSide = alt > half;
            if (isFromSide) { alt = Math.Max(gap - alt, hA); }
        }
        else
        {
            isFromSide = s < 0.5;
            if (isFromSide) { alt = hA * Math.Pow(half / hA, 2.0 * s); }
            else { alt = hB * Math.Pow(half / hB, 2.0 * (1.0 - s)); }
        }

        //視点の回転の区間 [rot0, rot1]。出発点の大気を出てから、目的地の大気に入る前まで
        CalcJumpAltitudes(jump_from, gap);
        double leave = 0;
        if (jump_from >= 0)
        {
            leave = jumpMode == JumpMode.Decay ? 1.0 - Math.Log((gap - jump_near) / hB) / Math.Log(gap / hB) : 0.5 * LogRatio(hA, half, jump_near);
        }
        CalcJumpAltitudes(jump_to, gap);
        double rot1 = jumpMode == JumpMode.Decay ? 1.0 - LogRatio(hB, gap, jump_near) : 1.0 - 0.5 * LogRatio(hB, half, jump_near);
        double rot0 = Math.Max(leave, Math.Min(jumpRotationStart, rot1 - 0.25));
        rot1 = Math.Max(rot1, rot0 + 0.02);
        float turn = SmoothRatio((float)((s - rot0) / (rot1 - rot0)));

        //出発点・目的地の姿勢(自転を続ける)
        Quaternion viewA = jump_fromView;
        if (jump_from >= 0)
        {
            viewA = Quaternion.Inverse(jump_fromRot) * CalcSurfaceView(jump_fromAxis, jump_fromLat, CalcYawing(jump_from, jump_fromYaw) + jump_fromLon);
        }
        Quaternion viewB = Quaternion.Inverse(obs_rotation) * CalcSurfaceView(rotationAxis, latitude, CalcYawing(jump_to, yawing) + longitude);

        //近い方の天体の表面からの高度・向き。地表の近くでは真上、遠くでは相手の天体の方向
        int body = isFromSide ? jump_from : jump_to;
        if (isFromSide) { CalcJumpAltitudes(jump_from, gap); }
        Vector3 dirOut = isFromSide ? jump_dir : -jump_dir;
        Vector3 dir = dirOut;
        Vector3 offset;
        bool isSpace = true;
        if (body >= 0)
        {
            float vertical = SmoothRatio(LogRatio(jump_far, jump_near, alt));
            if (vertical > 0f) { dir = Vector3.Slerp(dirOut, CalcUpVector(isFromSide ? viewA : viewB), vertical).normalized; }

            isSpace = alt > jump_top;
            //固定中の観測者は天体の中心にいるものとして計算しているので、地表の近くで半径の分を滑らかに0にする
            float center = isSpace ? 1f : SmoothRatio(LogRatio(hB, jump_top, alt));
            offset = dir * (float)(((isFromSide ? radA : radB) + alt) * center);
            jump_altKm = isSpace ? 0f : (float)((alt - hB) / scale);
            jump_atmFade = isSpace ? 0f : 1f - SmoothRatio((float)(alt / jump_top));
        }
        else
        {
            offset = dir * (float)alt;
            jump_altKm = 0f;
            jump_atmFade = 0f;
        }

        //空と惑星のメッシュの切り替え
        int landed = isSpace ? -1 : body;
        if (landed != jump_landedBody)
        {
            jump_landedBody = landed;
            SetLandedBody(landed);
            jump_isForceLight = true;
        }
        if (isSpace != jump_isSpace)
        {
            jump_isSpace = isSpace;
            jump_isForceLight = true;
        }
        if (!isFromSide && !jump_isSkyTo)
        {
            //目的の天体の大気・地表に切り替える(普通は大気の外にいる間なので見えない)
            jump_isSkyTo = true;
            ApplyObsAtmosphere(jump_to, true);
            ApplyObsGround(jump_to);
            KeepSyncedOpacity();
            jump_isForceLight = true;
        }

        //位置。最寄りの星系が変わったら切り替え、新しい星系の座標で求め直す
        int refBody = isFromSide ? jump_fromRef : jump_to;
        int refSys = isFromSide ? jump_fromSys : system_planet[jump_to];
        if (isFromSide) { offset += jump_fromOffset; }
        SetObserverRef(refBody, refSys, offset);
        int nearest = FindNearestSystem();
        if (nearest != curSystem)
        {
            SwitchSystem(nearest);
            SetObserverRef(refBody, refSys, offset);
        }

        //天球の向き
        SetViewRotation(Quaternion.Slerp(viewA, viewB, turn));
        obs_lastView = view_surfaceQUnity;

        ApplySkyObserverY();
    }

    //ライト・大気・雲・星空の更新(lightUpdateInterval ごと)
    private void LightModuleUpdate()
    {
        LightPhasePlanet();
        LightPhaseLight();
        LightPhaseSky();
    }

    //ライトの更新の段 1: デバッグ表示・惑星のメッシュの光源(分散更新では段ごとに別のフレームで行う)
    private void LightPhasePlanet()
    {
        if (L_isDebug)
        {
            UpdateDebug();
        }
        double prof = ProfileNow();
        UpdatePlanetLightning();
        ProfileAdd(PROF_PLANET_LIGHT, prof);
    }

    //ライトの更新の段 2: ワールドのライト・地表の全光量・順応(段 3 の大気・雲が使う)
    private void LightPhaseLight()
    {
        double prof = ProfileNow();
        UpdateLight();
        ProfileAdd(PROF_LIGHT, prof);
    }

    //ライトの更新の段 3: 大気(空・環境光・霧)・雲・星空
    private void LightPhaseSky()
    {
        double prof = ProfileNow();
        if (isUseAtmosphere)
        {
            UpdateAtmosphere();
            prof = ProfileAdd(PROF_ATM, prof);
        }

        UpdateCloud();
        prof = ProfileAdd(PROF_CLOUD, prof);
        UpdateStarMap();
        ProfileAdd(PROF_STARMAP, prof);
    }

    //---------------- 処理時間の計測 ----------------

    //計測中なら現在時刻(ms)を返す。計測していなければ0
    private double ProfileNow()
    {
        if (!debug_isProfile) { return 0; }

        if (debug_profileWatch == null)
        {
            debug_profileWatch = new System.Diagnostics.Stopwatch();
            debug_profileWatch.Start();
            debug_profileSum = new double[PROF_NUM];
            debug_profileCount = new int[PROF_NUM];
            debug_profileMax = new double[PROF_NUM];
            debug_profileName = new string[] { "時刻更新", "公転", "惑星更新", "恒星更新", "天体その他", "惑星の光源", "ライト", "大気", "雲", "星空", "FixedUpdate全体",
                "(内訳)透過率", "(内訳)光点・スパイク", "(内訳)描画順", "(内訳)スパイク遮蔽", "(内訳)ラウンドロビン", "(内訳)塵円盤", "(内訳)分散更新" };
            debug_profileLogStart = debug_profileWatch.Elapsed.TotalMilliseconds;
        }
        return debug_profileWatch.Elapsed.TotalMilliseconds;
    }

    //startからの経過時間を区間idxに加算し、現在時刻を返す(次の区間の開始時刻にする)
    private double ProfileAdd(int idx, double start)
    {
        if (!debug_isProfile || debug_profileWatch == null) { return 0; }

        double now = debug_profileWatch.Elapsed.TotalMilliseconds;
        debug_profileSum[idx] += now - start;
        debug_profileCount[idx]++;
        if (now - start > debug_profileMax[idx]) { debug_profileMax[idx] = now - start; }
        return now;
    }

    //呼び出し回数を数えずに時間だけ加算する(1回の更新で同じ区間を2度測るとき用)
    private void ProfileAddNoCount(int idx, double start)
    {
        if (!debug_isProfile || debug_profileWatch == null) { return; }

        debug_profileSum[idx] += debug_profileWatch.Elapsed.TotalMilliseconds - start;
    }

    //一定間隔で、区間ごとの「1回あたり」と「1秒あたり」の時間をログに出してリセットする
    private void ProfileLog()
    {
        if (!debug_isProfile || debug_profileWatch == null) { return; }

        double now = debug_profileWatch.Elapsed.TotalMilliseconds;
        double span = now - debug_profileLogStart;
        if (span < debug_profileLogInterval * 1000.0) { return; }

        string log = "StE_Profile (" + (span / 1000.0).ToString("F1") + "秒間)";
        for (int i = 0; i < PROF_NUM; i++)
        {
            int cnt = debug_profileCount[i];
            double perCall = cnt > 0 ? debug_profileSum[i] / cnt : 0;
            double perSec = debug_profileSum[i] / (span / 1000.0);
            log += "\n" + debug_profileName[i] + ": " + perCall.ToString("F3") + " ms/回 × " + cnt + "回, " + perSec.ToString("F2") + " ms/秒, 最大 " + debug_profileMax[i].ToString("F3") + " ms";

            debug_profileSum[i] = 0;
            debug_profileCount[i] = 0;
            debug_profileMax[i] = 0;
        }
        Debug.Log(log);

        debug_profileLogStart = now;
    }

    //----- 同期 -----
    //同期するのは 時間(sDate)・時間倍率・座標(いる天体の名前、惑星にいないときの座標)・自転軸・緯度・経度・大気密度 のみ
    //オーナーが値を変えたら RequestSerialization し、他のプレイヤーは OnDeserialization でオーナーの値をコピーする

    //ローカルプレイヤーがオーナーか(ネットワークがないときはオーナー扱い)
    private bool IsSyncOwner()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!Utilities.IsValid(local)) { return true; }
        return Networking.IsOwner(local, gameObject);
    }

    //同期処理初期化(Startから呼ぶ)。オーナーは初期状態を送る。他のプレイヤーは OnDeserialization で受け取る
    public void InitSync()
    {
        if (IsSyncOwner())
        {
            SendSyncTrigger();
        }
        else if (isSynced)
        {
            //Startより前に受け取った値を、sd_resが決まってから当て直す
            ApplySync();
        }
    }

    //明示的に同期を走らせる(オーナーのみ有効)
    public void SendSyncTrigger()
    {
        if (!IsSyncOwner()) { return; }

        RecordSyncPrev();
        sync_freeTime = 0;
        RequestSerialization();
    }

    //観測者のいる天体を変える(UIの入力欄などから呼ぶ)。空文字ならフリーモード(惑星にいない)
    //見つからない名前は無視する(入力途中の文字列で観測者が動かないように)
    //値が変わると CheckSyncTrigger が検出して同期する(オーナー以外ならオーナーを取る)
    public bool SetObsBodyName(string bodyName)
    {
        if (bodyName == null) { bodyName = ""; }
        if (bodyName == obs_body_name) { return true; }

        if (bodyName != "" && !HasPlanetName(bodyName)) { return false; }

        if (bodyName != obs_body_name) { jump_isRemote = false; } //自分の操作なので、着地点を選ぶ
        obs_body_name = bodyName; //番号・位置は次の天体の更新(UpdateObserverBody)で変える(ジャンプなら飛び始める)
        return true;
    }

    public string GetObsBodyName()
    {
        return obs_body_name;
    }

    //----- 時間倍率 (UI・ボタンから呼ぶ) -----
    //値が変わると CheckSyncTrigger が検出して同期する(オーナー以外ならオーナーを取る)

    public double GetTimeFactor()
    {
        return timeFactor;
    }

    //時間倍率を指定した値にする(NaN・無限大は無視)
    public void SetTimeFactor(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) { return; }
        timeFactor = value;
    }

    //時間倍率に指定した倍率を掛ける
    public void MultiplyTimeFactor(double multiplier)
    {
        SetTimeFactor(timeFactor * multiplier);
    }

    //現在のシミュレーション時刻の文字列(呼ばれたときに、秒が変わっていれば作り直す)
    public string GetCurrentTimeText()
    {
        UpdateDateText();
        return sDateText;
    }

    //----- 表示用 (StarSystemUIManager から呼ぶ) -----

    //恒星の観測等級(食・可視光比率・大気減光・地平線下の散乱を考慮したあとの等級。光点と同じ値)
    public double GetObsMagnitudeStar(int i)
    {
        if (obsFlux_star_surface == null || i < 0 || i >= obsFlux_star_surface.Length) { return 0; }
        return CalcVisMagnitude(obsFlux_star_surface[i]);
    }

    //惑星の観測等級(位相・食・大気減光・地平線下の散乱を考慮したあとの等級。光点と同じ値)
    public double GetObsMagnitudePlanet(int i)
    {
        if (flux_planet_obs_surface == null || i < 0 || i >= flux_planet_obs_surface.Length) { return 0; }
        return CalcVisMagnitude(flux_planet_obs_surface[i]);
    }

    //惑星が現在の星系にあるか(他の星系の惑星は計算も描画もしない)
    public bool IsPlanetInCurrentSystem(int i)
    {
        return i >= curPlanetStart && i < curPlanetEnd;
    }

    //ジャンプの行程の割合(0〜1)。ジャンプしていなければ -1
    public float GetJumpProgress()
    {
        return isJumping ? Mathf.Clamp01(jump_time / Mathf.Max(jumpDuration, 0.1f)) : -1f;
    }

    //惑星の位相角(度、恒星-惑星-観測者)。0で満月(満ちている)、180で新月。観測者のいる惑星などで求められないときは -1
    public float GetPhaseAnglePlanet(int i)
    {
        if (position_planet == null || i < 0 || i >= position_planet.Length) { return -1f; }
        if (isLanded != null && i < isLanded.Length && isLanded[i]) { return -1f; }
        if (!IsPlanetInCurrentSystem(i)) { return -1f; }

        int rootStar = GetRootStarIndex(i);
        if (rootStar < 0 || position_star == null || rootStar >= position_star.Length) { return -1f; }

        //UpdatePlanet の cosPhase と同じ向き(恒星→惑星、観測者→惑星)
        Vector3 stp = (position_planet[i] - position_star[rootStar]).normalized;
        Vector3 otp = ((position_planet[i] - obs_base) - obs_offset).normalized;
        return Mathf.Acos(Mathf.Clamp(Vector3.Dot(stp, otp), -1f, 1f)) * Mathf.Rad2Deg;
    }

    //惑星の輝面比(観測者から見た照らされた面の見え方 ObserverPhase。満ちていると 1。明るさの計算と同じ近似)。求められないときは -1
    public float GetLitRatioPlanet(int i)
    {
        if (position_planet == null || i < 0 || i >= position_planet.Length) { return -1f; }
        if (isLanded != null && i < isLanded.Length && isLanded[i]) { return -1f; }
        if (!IsPlanetInCurrentSystem(i)) { return -1f; }

        int rootStar = GetRootStarIndex(i);
        if (rootStar < 0 || position_star == null || rootStar >= position_star.Length) { return -1f; }

        //UpdatePlanetPhoto と同じ sinRho・cosα
        Vector3 stp = (position_planet[i] - position_star[rootStar]).normalized;
        Vector3 rel = (position_planet[i] - obs_base) - obs_offset;
        Vector3 otp = rel.normalized;
        float dist = rel.magnitude;
        float sinRho = dist > 0 ? Mathf.Clamp01((float)(rad_planet[i] / dist)) : 1f;
        return ObserverPhase(sinRho, Vector3.Dot(stp, otp));
    }

    //ログを出さずに惑星名があるかを調べる
    private bool HasPlanetName(string bodyName)
    {
        if (name_planet == null) { return false; }
        for (int i = 0; i < name_planet.Length; i++)
        {
            if (name_planet[i] == bodyName) { return true; }
        }
        return false;
    }

    //操作したプレイヤーをオーナーにしてから同期する(同期する値をオーナー以外が操作したとき用)
    private void TakeOwnershipAndSync()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (Utilities.IsValid(local) && !Networking.IsOwner(local, gameObject))
        {
            Networking.SetOwner(local, gameObject);
        }
        SendSyncTrigger();
    }

    //時刻を変える(J2000からの経過秒数)。オーナー以外が呼んだときは、呼んだプレイヤーがオーナーになる
    public void ChangeTime(double j2000Seconds)
    {
        long res = sd_res > 0 ? sd_res : 1000L;
        sDate = (long)Math.Round(j2000Seconds * res);
        TakeOwnershipAndSync();
    }

    //毎フレーム呼ぶ: 同期する値の変化と、フリーモードの定期同期を確認する
    //オーナー以外が値を変えた(スライダーを動かした など)ときは、そのプレイヤーがオーナーになって送る
    private void CheckSyncTrigger()
    {
        bool isOwner = IsSyncOwner();

        //オーナー以外は、オーナーの値を受け取るまでは比べない(初期値の違いでオーナーを奪わないように)
        if (!isOwner && !isSynced) { return; }

        //天体の変更は、UpdateObserverBody が処理した(着地点・ジャンプの開始時刻が決まった)後に送る
        bool isBodyChanged = (!isRealTimeMode || obs_body_name == obs_body_name_prev) && obs_body_name != sync_prevObsBodyName;

        bool isChanged = timeFactor != sync_prevTimeFactor
            || IsSyncValueChanged(rotationAxis, sync_prevRotationAxis)
            || IsSyncValueChanged(latitude, sync_prevLatitude)
            || IsSyncValueChanged(longitude, sync_prevLongitude)
            || IsSyncValueChanged(atmOpacity, sync_prevAtmOpacity)
            || IsRotationChanged(obs_rotation, sync_prevObsRotation)
            || isBodyChanged;

        if (!isOwner)
        {
            if (isChanged)
            {
                TakeOwnershipAndSync();
            }
            return;
        }

        //フリーモード(惑星にいない)のときは一定間隔で座標を送る
        if (!isChanged && obs_body_index == -1 && !isJumping)
        {
            sync_freeTime += Time.deltaTime;
            isChanged = sync_freeTime >= FREE_SYNC_INTERVAL;
        }

        if (isChanged)
        {
            SendSyncTrigger();
        }
    }

    //スライダーとの往復(InverseLerp → Lerp)で出る誤差は変化とみなさない
    private bool IsSyncValueChanged(float current, float prev)
    {
        return Mathf.Abs(current - prev) > SYNC_EPSILON;
    }

    private bool IsRotationChanged(Quaternion a, Quaternion b)
    {
        return Mathf.Abs(a.x - b.x) + Mathf.Abs(a.y - b.y) + Mathf.Abs(a.z - b.z) + Mathf.Abs(a.w - b.w) > SYNC_EPSILON;
    }

    //送る天体の名前。変更をまだ処理していなければ、変更前の名前(行き先だけ先に届いて、着地点と食い違わないように)
    private string GetSyncBodyName()
    {
        string n = (isRealTimeMode && obs_body_name_prev != null) ? obs_body_name_prev : obs_body_name;
        return n == null ? "" : n;
    }

    //変化の検出用に、今の値を覚えておく
    private void RecordSyncPrev()
    {
        sync_prevTimeFactor = timeFactor;
        sync_prevRotationAxis = rotationAxis;
        sync_prevLatitude = latitude;
        sync_prevLongitude = longitude;
        sync_prevAtmOpacity = atmOpacity;
        sync_prevObsRotation = obs_rotation;
        sync_prevObsBodyName = GetSyncBodyName();
    }

    //送信の直前に、オーナーの値を同期変数にコピーする
    public override void OnPreSerialization()
    {
        onr_sDate = sDate;
        onr_serverTime = Networking.GetServerTimeInSeconds();
        onr_timeFactor = timeFactor;
        onr_obsBodyName = GetSyncBodyName();
        onr_obsSystem = curSystem;
        onr_obsRotation = obs_rotation;
        onr_isJump = isJumping;
        onr_jumpStart = onr_serverTime - jump_time;
        onr_obsPosition = obs_position;
        onr_rotationAxis = rotationAxis;
        onr_latitude = latitude;
        onr_longitude = longitude;
        onr_atmOpacity = atmOpacity;

        //自分の状態を送ったので、次に受け取る値は初回ではない
        //(オーナーだったプレイヤーは ApplySync を一度も通らないので、オーナーが移った後の最初のジャンプが初回扱いになり、一瞬で移動していた)
        sync_isApplied = true;
    }

    public override void OnDeserialization()
    {
        if (IsSyncOwner()) { return; }

        isSynced = true;
        ApplySync();
    }

    //同期変数の値(オーナーの値)を自分の値にコピーする
    private void ApplySync()
    {
        long res = sd_res > 0 ? sd_res : 1000L;

        //送信からの経過時間 × 時間倍率 だけ進めて、遅延を補正する
        double elapsed = Networking.GetServerTimeInSeconds() - onr_serverTime;
        if (elapsed < 0) { elapsed = 0; }
        sDate = onr_sDate + (long)Math.Round(res * elapsed * onr_timeFactor);

        timeFactor = onr_timeFactor;
        bool isFirstSync = !sync_isApplied;
        sync_isApplied = true;
        obs_body_name = onr_obsBodyName;
        bool isJumpPending = false;
        if (obs_body_name != obs_body_name_prev) //次の UpdateObserverBody で天体を変える
        {
            //ジャンプの途中なら、過ぎた時間の分だけ進めて一緒に飛ぶ。途中から入ったとき・もう着いているときは一瞬で移動する
            double jumpElapsed = Networking.GetServerTimeInSeconds() - onr_jumpStart;
            if (jumpElapsed < 0) { jumpElapsed = 0; }
            isJumpPending = isUseJump && !isFirstSync && onr_isJump && jumpElapsed < jumpDuration;
            jump_isRemote = true;
            jump_isSkipNext = !isJumpPending;
            jump_pendingTime = isJumpPending ? (float)jumpElapsed : 0f;
            Debug.Log("StE_Sync: 天体の変更を受信 " + obs_body_name_prev + " → " + obs_body_name + " ジャンプ " + (isJumpPending ? "する" : "しない")
                + " (isUseJump " + isUseJump + "・初回 " + isFirstSync + "・オーナーがジャンプ中 " + onr_isJump + "・経過 " + jumpElapsed.ToString("F2") + " 秒 / " + jumpDuration + " 秒)");
        }
        int syncBodyIndex = (obs_body_name == null || obs_body_name == "") ? -1 : FindPlanetIndex(obs_body_name);
        if (syncBodyIndex == -1)
        {
            if (isSystemReady) { SwitchSystem(onr_obsSystem); }
            obs_position = onr_obsPosition;
        }
        if (!isJumpPending && !isJumping) { obs_body_index = syncBodyIndex; }
        rotationAxis = onr_rotationAxis;
        latitude = onr_latitude;
        longitude = onr_longitude;
        //大気を先に切り替えてから、オーナーの大気密度を使う(後で天体の変化を検出したときに初期値へ戻さないように)
        //(ジャンプで行く天体の大気には、途中で UpdateJump が切り替える)
        if (!isJumpPending && !isJumping)
        {
            ApplyObsAtmosphere(obs_body_index, false);
            ApplyObsGround(obs_body_index);
        }
        obs_rotation = NormalizeRotation(onr_obsRotation);
        atmOpacity = onr_atmOpacity;

        //デバッグUIのスライダーも合わせる(スライダーから値を読み直しても同じ値になるように)
        SetRotationSliders();
        SetAtmOpacitySlider();

        //受け取った値を基準にする(ここから変わったら自分の操作とみなしてオーナーを取る)
        RecordSyncPrev();
        sync_prevObsBodyName = obs_body_name;
    }

    //自転軸・緯度・経度のスライダーを今の値に合わせる
    private void SetRotationSliders()
    {
        if (debug_rotAxisSc != null) { debug_rotAxisSc.value = Mathf.InverseLerp(0, 360, rotationAxis); }
        if (debug_latSc != null) { debug_latSc.value = Mathf.InverseLerp(-90, 90, latitude); }
        if (debug_lonSc != null) { debug_lonSc.value = Mathf.InverseLerp(-180, 180, longitude); }
    }

    //大気密度のスライダーを今の値に合わせる(atmOpacity = 10 × value² の逆)
    private void SetAtmOpacitySlider()
    {
        if (debug_atmOpacitySc != null) { debug_atmOpacitySc.value = Mathf.Sqrt(Mathf.InverseLerp(0, 10, atmOpacity)); }
    }

    //後から入ったプレイヤーに、今の時刻を送り直す
    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player) || player.isLocal) { return; }
        SendSyncTrigger();
    }

    //オーナーが代わったら、新しいオーナーが今の値を送る
    public override void OnOwnershipTransferred(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player) || !player.isLocal) { return; }
        SendSyncTrigger();
    }

    private DateTime STimeToDateTime()
    {
        /*DateTime date = DateTime.MinValue;
        var sd = 0L;
        date.AddYears((int)(sDate / YEAR2SEC / sd_res));
        */

        return new DateTime();
    }

    public void STimeUpdate()
    {
        sDate += (long)Math.Round(sd_res * Time.deltaTime * timeFactor); //経過時間 × 倍率
        //時刻の文字列は毎回作るとヒープ確保になるので、GetCurrentTimeText で必要なときだけ作る
    }

    //時刻の文字列(sDateText)を、表示の単位(秒)が変わったときだけ作り直す
    private long sDateText_sec = long.MinValue;
    private void UpdateDateText()
    {
        long res = sd_res > 0 ? sd_res : 1000L;
        long sec = sDate / res;
        if (sec == sDateText_sec) { return; }
        sDateText_sec = sec;

        if (sDate < 252463597999999L) //9999年12月31日
        {
            DateTime d = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            d = d.AddSeconds(sec); //年を引いて2000を足す (long)(YEAR2SEC * 1e7 * 1999)
            sDateText = d.ToString();
        }
        else
        {
            sDateText = ((double)sDate / YEAR2SEC / res).ToString();
        }
    }

    private static long Mod(long a, long b)
    {
        while (a >= b)
        {
            a -= b;
        }
        return a;
    }

    //観測者のいる惑星の自転周期から、J2000からの経過時間に応じたヨーイング(度)を求める
    //自転周期が0の惑星や、惑星にいないときは yawing をそのまま使う(インスペクタ・デバッグUIの値)
    //負の自転周期は逆行自転として逆向きに回る
    private void UpdateYawing(int bodyIndex)
    {
        yawing = CalcYawing(bodyIndex, yawing);
    }

    //惑星のヨーイング(度)。自転周期が0・惑星でなければ fallback
    private float CalcYawing(int bodyIndex, float fallback)
    {
        if (bodyIndex < 0 || rotationPeriod_planet == null || bodyIndex >= rotationPeriod_planet.Length) { return fallback; }

        //潮汐固定：平均近点角に合わせて一様に自転する(離心率があれば秤動する)
        //緯度0・経度0の地点で主星が天頂に来るように90度ずらす(近点が+x、自転0度で地表が+y向きのため)
        if (isTidalLock_planet != null && bodyIndex < isTidalLock_planet.Length && isTidalLock_planet[bodyIndex])
        {
            double period_orbit = orbitalPeriod_planet != null && bodyIndex < orbitalPeriod_planet.Length ? orbitalPeriod_planet[bodyIndex] : 0;
            double m = CalcMeanAnomaly(GetSimSeconds(), period_orbit, argOfPeri_planet[bodyIndex]);
            double y = m + TIDAL_LOCK_OFFSET; //mは0〜360
            //連星の天体A(軌道長半径が負)は重心をはさんで反対側にいるので、向きも反転する
            if (semiMajorAxis_planet != null && bodyIndex < semiMajorAxis_planet.Length && semiMajorAxis_planet[bodyIndex] < 0) { y += 180.0; }
            y -= Math.Floor(y / 360.0) * 360.0;
            return (float)y;
        }

        double period = rotationPeriod_planet[bodyIndex];
        if (period == 0) { return fallback; }

        double phase = GetSimSeconds() / period;
        phase -= Math.Floor(phase); //周回数を除いて精度を保つ
        return (float)(phase * 360.0);
    }

    //観測者のいる惑星の重力をローカルプレイヤーに設定する
    //表面重力(Importer が求めた値)を、高度に応じて逆二乗で減らす: g = g0 × (R / (R + h))²
    //高度は空の大気(StEAtmosphere)と同じく、プレイヤーの足元の y と空のマテリアルの _SeaLevelY・_AltitudeScale から求める
    //フリーモード・再インポート前(配列がない)は gravityFree を使う
    private void UpdateGravity()
    {
        if (!isUseGravity) { return; }
        VRCPlayerApi player = Networking.LocalPlayer;
        if (!Utilities.IsValid(player)) { return; }

        //ジャンプ中は、空が目的の天体に切り替わるまで出発した天体の重力のままにする
        int b = isJumping ? (jump_isSkyTo ? jump_to : jump_from) : obs_body_index;
        float strength = gravityFree;
        if (b >= 0 && surfaceGravity_planet != null && b < surfaceGravity_planet.Length && rad_planet != null && b < rad_planet.Length)
        {
            double g0 = surfaceGravity_planet[b]; //m/s²
            double R = scale > 0 ? rad_planet[b] / scale : rad_planet[b]; //スケーリング前の半径(km)

            //高度(km)。空のマテリアルに値がなければ(_AltitudeScale が 0)海抜0とみなす
            //固体表面の天体は海抜0より下を海抜0とみなし、それ以外(基準面が気圧・光学的厚さ)は高度0より下も逆二乗で強くする
            bool isSolid = refSurface_planet == null || b >= refSurface_planet.Length || refSurface_planet[b] == REF_SURFACE_SOLID;
            double h = 0;
            Material sky = RenderSettings.skybox;
            if (sky != null)
            {
                h = (player.GetPosition().y - sky.GetFloat("_SeaLevelY")) * sky.GetFloat("_AltitudeScale") * 0.001;
                if (isSolid) { h = Math.Max(0.0, h); }
            }

            double ratio = R > 0 ? R / Math.Max(R + h, 0.5 * R) : 1.0; //中心付近で発散しないよう半径の半分で止める
            obs_gravity = g0 * ratio * ratio;
            strength = (float)(obs_gravity / STANDARD_GRAVITY);
        }
        else
        {
            obs_gravity = gravityFree * STANDARD_GRAVITY;
        }

        //変わったときだけ設定する
        if (strength == obs_gravityStrength) { return; }
        obs_gravityStrength = strength;
        player.SetGravityStrength(strength);
    }

    public void RotationSet()
    {
        //自転軸
        rotQ = Quaternion.Euler(rotationAxis, 0, 0);
        view_rotQ = Quaternion.Euler(rotationAxis, 0, 0);

        //緯度経度
        lat_lonQ = rotQ * Quaternion.Euler(latitude-90, 0, 0);
        view_lat_lonQ = view_rotQ * Quaternion.Euler(latitude-90, 0, 0);
        //ヨーイング
        surfaceQ = lat_lonQ * Quaternion.Euler(0, 0, yawing + longitude) * Quaternion.Euler(0,0,90);
        //天体の自転・緯度経度の後(一番内側)に観測者の回転を掛ける。地表面ベクトル(観測者の真上)もここで求める
        obs_rotation = NormalizeRotation(obs_rotation);
        SetViewRotation(Quaternion.Inverse(obs_rotation) * (view_lat_lonQ * Quaternion.Euler(0, yawing + longitude, 0)));

        //天体の変更・ジャンプの出発時の姿勢として覚える(変更を処理する前・ジャンプ中は変えない)
        if (!isJumping && obs_body_name == obs_body_name_prev)
        {
            obs_lastAxis = rotationAxis;
            obs_lastLat = latitude;
            obs_lastLon = longitude;
            obs_lastYaw = yawing;
            obs_lastRot = obs_rotation;
            obs_lastView = view_surfaceQUnity;
        }

        //Debug.Log("sq:" + surfaceQ);

        bodys_baseRotationQ = Quaternion.Euler(bodys_baseRotation.x, bodys_baseRotation.y, bodys_baseRotation.z);

    }

    //長さを1に直す(誤差の蓄積を防ぐ)。未設定(すべて0)なら回転なし
    private Quaternion NormalizeRotation(Quaternion q)
    {
        float len = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
        if (!(len > 1e-3f)) { return Quaternion.identity; }
        return new Quaternion(q.x / len, q.y / len, q.z / len, q.w / len);
    }

    //地表の座標系(星系の座標(y と z を入れ替えたもの) → ワールド)の回転。RotationSet と同じ式
    private Quaternion CalcSurfaceView(float axis, float lat, float lon)
    {
        return Quaternion.Euler(axis, 0, 0) * Quaternion.Euler(lat - 90, 0, 0) * Quaternion.Euler(0, lon, 0);
    }

    //天球の回転と、星系の座標での観測者の真上を設定する
    private void SetViewRotation(Quaternion view)
    {
        view_surfaceQUnity = view;
        surfaceVec = CalcUpVector(view);
        view_surfaceVecUnity = view * Vector3.forward;
    }

    //天球の回転から、ワールドの上を星系の座標に直す
    private Vector3 CalcUpVector(Quaternion view)
    {
        Vector3 up = Quaternion.Inverse(view) * Vector3.up;
        return new Vector3(up.x, up.z, up.y);
    }

    public void StarInit()
    {

        if (obs_position == Vector3.zero)
        {
            return;
        }

        for (int i = curStarStart; i < curStarEnd; i++)
        {
            //恒星の位置は PlanetPositionUpdate が決める(共通重心に入っていなければ原点)
            positionRelative_star[i] = position_star[i] - obs_position; //相対位置を求める



            var distCor = (float)distUnity / positionRelative_star[i].magnitude; //距離正規化のための補正値


            view_position_starUnity[i] = view_surfaceQUnity * new Vector3(positionRelative_star[i].x * (float)distCor,
                                                positionRelative_star[i].z * (float)distCor,
                                                positionRelative_star[i].y * (float)distCor);

            body_star[i].transform.position = cSphere.transform.position + view_position_starUnity[i];

            body_star[i].transform.localScale = new Vector3((float)rad_star[i], (float)rad_star[i], (float)rad_star[i]) * distCor;

            L_lightPhase[i] = 1; //恒星は常に１
            //Debug.Log(L_lightPhase[i] + " lp");
        }
    }

    public void PlanetInit()
    {
        //主星を検索する
        //SearchParent()
    }

    /// <summary>
    /// 主星名から主星情報を取得する。
    /// </summary>
    /// <param name="parentName">主星名</param>
    /// <param name="parentIndex">主星インデックス（戻り値）</param>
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

        parentIndex = 0;

        //恒星があるか判定、なければ惑星を主星に
        if (name_star.Length != 0)
        {
            Debug.Log($"恒星「{parentName}」は存在しないため、星系の主星にフォールバックしました");
            return PlanetParentTypes.Star;
        }
        else
        {
            Debug.Log($"惑星「{parentName}」は存在しないため、星系の主星にフォールバックしました");
            return PlanetParentTypes.Planet;
        }
    }

    /// <summary>
    /// 恒星・惑星・共通重心の位置を公転で求める。親の位置が先に決まるよう、Importer が並べた orbitOrderType / orbitOrderIndex の順に計算する。
    /// 共通重心に入っていない恒星は星系の原点に固定する。
    /// </summary>
    public void PlanetPositionUpdate()
    {
        double simSeconds = GetSimSeconds();

        //再インポート前で計算順がないときは、従来どおり惑星だけを2回に分けて計算する(主星が惑星以外 → 主星が惑星)
        if (orbitOrderType == null || orbitOrderIndex == null || orbitOrderType.Length != orbitOrderIndex.Length || orbitOrderType.Length == 0)
        {
            for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < name_planet.Length; i++)
            {
                bool isPlanetParent = parentType_planet[i] == PlanetParentTypes.Planet;
                if (isPlanetParent != (pass == 1)) { continue; }
                UpdatePlanetOrbit(i, simSeconds);
            }
            return;
        }

        //現在の星系の範囲だけを計算する
        UpdateOrbitRange(orbitStart_sys[curSystem], orbitEnd_sys[curSystem], simSeconds);
    }

    //公転の計算順 [start, end) の天体の位置を求める
    private void UpdateOrbitRange(int start, int end, double simSeconds)
    {
        for (int k = start; k < end; k++)
        {
            int type = orbitOrderType[k];
            int idx = orbitOrderIndex[k];
            if (type == (int)PlanetParentTypes.Planet) { UpdatePlanetOrbit(idx, simSeconds); }
            else if (type == (int)PlanetParentTypes.Star) { UpdateStarOrbit(idx, simSeconds); }
            else if (type == (int)PlanetParentTypes.BaryCenter) { UpdateBaryOrbit(idx, simSeconds); }
        }
    }

    //惑星の位置: 親の位置 + 公転軌道上の位置。平均近点角 = 経過時間 / 公転周期 + 近点引数
    private void UpdatePlanetOrbit(int i, double simSeconds)
    {
        //Importerで再インポートする前は公転周期がないので、公転させない
        double period = orbitalPeriod_planet != null && i < orbitalPeriod_planet.Length ? orbitalPeriod_planet[i] : 0;
        Vector3 parentPos = GetBodyPosition(parentType_planet[i], parentIndex_planet[i]);

        meanAnomaly_planet[i] = CalcMeanAnomaly(simSeconds, period, argOfPeri_planet[i]);
        position_planet[i] = parentPos + CalcOrbitPosition(semiMajorAxis_planet[i], eccentricity_planet[i], meanAnomaly_planet[i]);

        rotation_planet[i] = Quaternion.Euler(rotationAxis_planet[i], 0, 0);
    }

    //恒星の位置: 共通重心に入っていなければ星系の原点
    private void UpdateStarOrbit(int i, double simSeconds)
    {
        if (parentIndex_star == null || i >= parentIndex_star.Length || parentIndex_star[i] < 0)
        {
            position_star[i] = Vector3.zero;
            return;
        }

        Vector3 parentPos = GetBodyPosition(parentType_star[i], parentIndex_star[i]);
        double m = CalcMeanAnomaly(simSeconds, orbitalPeriod_star[i], argOfPeri_star[i]);
        position_star[i] = parentPos + CalcOrbitPosition(semiMajorAxis_star[i], eccentricity_star[i], m);
    }

    //共通重心の位置: 親がなければ星系の原点
    private void UpdateBaryOrbit(int i, double simSeconds)
    {
        if (parentIndex_bary[i] < 0)
        {
            position_bary[i] = Vector3.zero;
            return;
        }

        Vector3 parentPos = GetBodyPosition(parentType_bary[i], parentIndex_bary[i]);
        double m = CalcMeanAnomaly(simSeconds, orbitalPeriod_bary[i], argOfPeri_bary[i]);
        position_bary[i] = parentPos + CalcOrbitPosition(semiMajorAxis_bary[i], eccentricity_bary[i], m);
    }

    //天体(恒星・惑星・共通重心)の位置。番号が範囲外なら原点
    private Vector3 GetBodyPosition(PlanetParentTypes type, int index)
    {
        if (index < 0) { return Vector3.zero; }
        switch (type)
        {
            case PlanetParentTypes.Star:
                return index < position_star.Length ? position_star[index] : Vector3.zero;
            case PlanetParentTypes.Planet:
                return index < position_planet.Length ? position_planet[index] : Vector3.zero;
            case PlanetParentTypes.BaryCenter:
                return position_bary != null && index < position_bary.Length ? position_bary[index] : Vector3.zero;
        }
        return Vector3.zero;
    }

    //J2000からの経過秒数(sd_resはStartで決まるので、それまではsDateをミリ秒として扱う)
    private double GetSimSeconds()
    {
        if (sd_res > 0) { return (double)sDate / sd_res; }
        return (double)sDate * MILLISEC;
    }

    //平均近点角(度、0〜360)を求める。公転周期が0以下なら近点引数の位置で止まる
    private double CalcMeanAnomaly(double seconds, double period, double argOfPeri)
    {
        double phase = 0;
        if (period > 0)
        {
            phase = seconds / period;
            phase -= Math.Floor(phase); //周回数を除いて精度を保つ
        }

        double m = phase * 360.0 + argOfPeri;
        return m - Math.Floor(m / 360.0) * 360.0;
    }

    //平均近点角(度)からケプラー方程式を解き、主星から見た位置を返す(近点は+x方向)
    private Vector3 CalcOrbitPosition(double semiMajorAxis, double eccentricity, double meanAnomalyDeg)
    {
        double e = eccentricity;
        if (e < 0) { e = 0; }
        if (e > 0.99) { e = 0.99; } //放物線・双曲線軌道は扱わない

        double m = meanAnomalyDeg * Math.PI / 180.0;

        //真円軌道では E = M なので、ケプラー方程式を解かずに円周上に置く
        if (e == 0)
        {
            return new Vector3((float)(semiMajorAxis * Math.Cos(m)), (float)(semiMajorAxis * Math.Sin(m)), 0);
        }

        //ニュートン法で離心近点角Eを求める(M = E - e sinE)
        double ea = e < 0.8 ? m : Math.PI;
        for (int k = 0; k < KEPLER_ITERATION; k++)
        {
            double delta = (ea - e * Math.Sin(ea) - m) / (1 - e * Math.Cos(ea));
            ea -= delta;
            if (Math.Abs(delta) < 1e-10) { break; }
        }

        double x = semiMajorAxis * (Math.Cos(ea) - e);
        double y = semiMajorAxis * Math.Sqrt(1 - e * e) * Math.Sin(ea);
        return new Vector3((float)x, (float)y, 0);
    }

    //視直径(度)がmeshCullDiameter(分角)以下ならメッシュの描画を止める。状態が変わったときだけ切り替える
    private void SetMeshVisible(MeshRenderer mesh, float appDiameterDeg, float heightDeg)
    {
        if (mesh == null) { return; }

        bool isVisible = !(appDiameterDeg * 60f <= meshCullDiameter); //NaN(天体の内側など)は描画する側に倒す
        //地平線より下に沈み切った天体は描かない(上端 = 高度 + 角半径。大気のハローの分の余裕を見て角半径を 1.2 倍にする。
        //かかっている途中はシェーダーの StE_HorizonMask が画素ごとに隠す)
        if (isUseHorizonMask && horizon_isValid && heightDeg + 0.6f * appDiameterDeg < GetHorizonDeg()) { isVisible = false; }
        if (mesh.enabled != isVisible)
        {
            mesh.enabled = isVisible;
        }
    }

    public void UpdatePlanet()
    {
        EnsureOcclusionArrays();
        UpdateAtmParams(); //地上の光の透過率を空(StEAtmosphere)と同じ大気で求めるため
        UpdateHorizonGlobal(atm_h0);
        EnsurePointBlocks();
        EnsureTierArrays();

        for (int i = curPlanetStart; i < curPlanetEnd; i++)
        {
            UpdatePlanetSingle(i);
        }
    }

    /// <summary>
    /// 惑星 i の1回分の更新(着陸時の処理・位置・段の昇格・測光)。前処理(UpdateAtmParams・Ensure*)は呼ぶ側で済ませておく。
    /// </summary>
    private void UpdatePlanetSingle(int i)
    {
        //着陸時の処理
        if (isLanded[i])
        {
            body_planet[i].SetActive(false);

            //壊れた Transform(以前の距離0の計算で NaN・Infinity になったもの)を戻す。NaN・無限大は x - x が 0 にならない
            Transform bt = body_planet[i].transform;
            Vector3 bp = bt.position;
            Vector3 bs = bt.localScale;
            if (!(bp.x - bp.x == 0f && bp.y - bp.y == 0f && bp.z - bp.z == 0f && bs.x - bs.x == 0f && bs.y - bs.y == 0f && bs.z - bs.z == 0f))
            {
                bt.position = cSphere != null ? cSphere.transform.position : Vector3.zero;
                bt.localScale = Vector3.one;
            }

            occlusion_planet[i] = 1f;

            flux_planet_obs[i] = MIN_F;
            flux_planet_obs_surface[i] = MIN_F;

            appDiameter_planet[i] = 180f;
            height_planet[i] = -1f;
            height_planet_angle[i] = -90f;
            distance_planet[i] = MIN_F;

            //ライトを持たない惑星の lightIndex_planet は 0(恒星0)のままなので、L_* には書かない
            if (isUseLight[i])
            {
                int li = lightIndex_planet[i];
                L_isLanded[li] = true;

                L_flux[li] = MIN_F;
                L_flux_light[li] = MIN_F;
                L_flux_surface[li] = MIN_F;
                L_surfaceBrightness[li] = MIN_F;
                L_airmass[li] = 1f;
                L_transmittance[li] = Vector3.one;

                L_exposureness[li] = 0f;
            }

            if (spikeIntensity_planet != null && i < spikeIntensity_planet.Length) { spikeIntensity_planet[i] = 0f; }

            //Debug.Log("landed:" + body_planet[obs_body_index].name);

            return;
        }

        //位置(天球上の位置・Transform・高度)は、すべての天体で毎回求める(自転で天球が回るため)
        UpdatePlanetGeom(i);

        //光点の段の天体の視直径がメッシュを描く大きさになったら(ライトの惑星は寄与度が大きくなったら)、すぐにフル更新に上げる
        bool isPromoted = false;
        if (bodyTier[i] != BODY_TIER_FULL && (!isUsePointRoundRobin || !IsPointSize(i, 1f) || !IsLightSmall(i, POINT_LIGHT_PROMOTE_RATIO)))
        {
            bodyTier[i] = BODY_TIER_FULL;
            isPromoted = true;
        }

        if (bodyTier[i] == BODY_TIER_FULL)
        {
            UpdatePlanetPhoto(i);
            //上げた天体は、メッシュを出すフレームで光源も合わせる(光点の段では UpdatePlanetLightning を飛ばしているため)
            if (isPromoted) { UpdatePlanetLightningSingle(i); }
        }
        else if (spikeIntensity_planet != null && i < spikeIntensity_planet.Length)
        {
            //測光はラウンドロビンで行う。回折スパイクの遮蔽判定に使う向きだけ、今の天球の位置で求め直す
            spikeDir_planet[i] = CalcPhotocenterDir(view_position_planetUnity[i], phaseDir_planet[i], (float)appDiameter_planet[i]);
        }
    }

    /// <summary>
    /// 惑星 i の位置: 観測者からの相対位置・距離・視直径・天球上の位置・Transform・高度。すべての天体で毎回行う。
    /// </summary>
    private void UpdatePlanetGeom(int i)
    {
        if (!body_planet[i].activeSelf) { body_planet[i].SetActive(true); }

        positionRelative_planet[i] = (position_planet[i] - obs_base) - obs_offset; //相対位置を求める(基準の天体を先に引いて桁落ちを防ぐ)

        distance_planet[i] = positionRelative_planet[i].magnitude;

        //視直径を求める
        //Asinは半径より近いと引数が1を超えてNaNになるので、Atanで求める(距離0なら180度)
        appDiameter_planet[i] = distance_planet[i] > 0 ? 2f * Mathf.Rad2Deg * Mathf.Atan((float)(rad_planet[i] / distance_planet[i])) : 180f;

        //高度の計算(観測者→惑星)。メッシュを地平線で隠すかに使うので先に求める
        Vector3 otp = positionRelative_planet[i].normalized;
        height_planet[i] = Vector3.Dot(surfaceVec, otp);
        height_planet_angle[i] = (180 / Mathf.PI) * Mathf.Asin(Mathf.Clamp(height_planet[i], -1f, 1f)); //内積は誤差で1を超えることがある

        //視直径が小さい惑星・地平線の下に沈み切った惑星はメッシュを描画しない
        SetMeshVisible(mesh_planet[i], (float)appDiameter_planet[i], (float)height_planet_angle[i]);

        var distCor = (float)distUnity / distance_planet[i]; //距離正規化のための補正値

        view_position_planetUnity[i] = view_surfaceQUnity * new Vector3(positionRelative_planet[i].x * (float)distCor,
                                                        positionRelative_planet[i].z * (float)distCor,
                                                        positionRelative_planet[i].y * (float)distCor);

        Transform tr = body_planet[i].transform;
        tr.position = cSphere.transform.position + view_position_planetUnity[i];

        tr.localScale = new Vector3((float)rad_planet[i], (float)rad_planet[i], (float)rad_planet[i]) * (float)distCor;

        view_rotation_planetUnity[i] =  rotation_planet[i] * view_surfaceQUnity * bodys_baseRotationQ;

        tr.rotation = view_rotation_planetUnity[i];
        SetBodyFrame(i);
    }

    /// <summary>
    /// 惑星 i の測光: 恒星からの放射束・食・位相・大気減光・Light Module・光点。UpdatePlanetGeom の結果(確定済みの位置)を読む。
    /// フル更新の段は毎回、光点の段はラウンドロビン(UpdatePointBodiesRoundRobin)で行う。
    /// </summary>
    private void UpdatePlanetPhoto(int i)
    {
        //恒星からの放射束を求める

        int rootStar = GetRootStarIndex(i); //衛星の場合も、主星をたどった先の恒星を光源にする

        double distFromStar = (position_star[rootStar] - position_planet[i]).magnitude / scaledAU;

        flux_planet[i] = lum[rootStar] / (distFromStar * distFromStar) * (1 - albedoGeom[i]);

        //食: 遮蔽天体に隠されて恒星の光が届かない分を減らす
        occlusion_planet[i] = CalcOcclusion(position_planet[i], position_star[rootStar], (float)rad_star[rootStar], i);
        flux_planet[i] *= occlusion_planet[i];

        //太陽→惑星
        var stp = (position_planet[i] - position_star[rootStar]).normalized;
        //観測者→惑星
        var otp = positionRelative_planet[i].normalized;

        //位相: 満ちている面積の割合ではなく、ランベルト球を有限の距離から見たときの近似(ObserverFactor / sinRho^2)
        float sinRho = distance_planet[i] > 0 ? Mathf.Clamp01((float)(rad_planet[i] / distance_planet[i])) : 1f;
        float phase = ObserverGeomFactor(sinRho) * ObserverPhase(sinRho, Vector3.Dot(stp, otp));

        if (isUseLight[i]) { L_lightPhase[lightIndex_planet[i]] = phase; } //ライトを持たない惑星は恒星0に書かない
        var flux = CalcPlanetObsFlux(rad_planet[i], flux_planet[i], distance_planet[i], 1);
        flux_planet_obs[i] = flux * phase;

        //高度は UpdatePlanetGeom で求めたもの
        var airmass = CalcAirMass(height_planet[i], appDiameter_planet[i], false);
        double profSub = ProfileNow();
        Vector3 trans = atm_isValid ? CalcStETransmittance((float)height_planet[i]) : Vector3.one; //空と同じ大気での透過率
        ProfileAdd(PROF_SUB_TRANS, profSub);
        //大気密度による地平線下での散乱強さ
        float scatterDensity = atmOpacity * atmOpacity;
        float exposureness = jump_isSpace ? 1f : CalcExposureness(height_planet_angle[i], appDiameter_planet[i], GetHorizonDeg()); //大気の外では地平線に隠れない
        //位相を掛ける前の地表の放射束(満ちているときの値。メッシュの表面輝度 L_flux_light に使う)
        //位相で割り戻すと、輝面比 0(三日月の先)で 0 になり、夜面の惑星照までメッシュごと消えるので、先に求めてから位相を掛ける(大気の減光は放射束に比例)
        float surfaceFluxFull = CalcSurfaceFlux(flux, airmass, trans);
        float surfaceFull = Mathf.Lerp(surfaceFluxFull * scatterDensity, surfaceFluxFull, exposureness);

        flux_planet_obs_surface[i] = surfaceFull * phase;

        //Light Module更新
        if (isUseLight[i])
        {
            int li = lightIndex_planet[i];
            L_flux[li] = (float)flux * phase;
            L_flux_light[li] = surfaceFull;
            L_flux_surface[li] = (float)flux_planet_obs_surface[i];
            L_surfaceBrightness[li] = CalcSurfaceBrightness(L_flux_light[li], rad_planet[i], distance_planet[i]);
            L_airmass[li] = (float)airmass;
            L_transmittance[li] = trans;
            L_lightColorBase[li] = lightBaseColor_planet[i];

            L_exposureness[li] = exposureness;

            L_isLanded[li] = false;
        }

        appMagn_planet[i] = CalcVisMagnitude(flux_planet_obs[i]);

        //光点・回折スパイク・光芒(大気減光後の明るさで描く)
        Color pointCol = lightBaseColor_planet[i] * GetAtmReddening((float)airmass, trans);
        //位相角による中心のずらし: 光源の向き(Unity座標)と、光度中心のずれ(角半径に対する割合)
        Vector3 toLight = position_star[rootStar] - position_planet[i];
        Vector3 toLightUnity = (view_surfaceQUnity * new Vector3(toLight.x, toLight.z, toLight.y)).normalized;
        float cosPhase = Vector3.Dot(stp, otp); //位相角(恒星-惑星-観測者)のcos。1で満ちている
        Vector4 phaseDir = new Vector4(toLightUnity.x, toLightUnity.y, toLightUnity.z, PHOTOCENTER_COEF * (1f - cosPhase));
        phaseDir_planet[i] = phaseDir;

        profSub = ProfileNow();
        float spikeIntensity = UpdatePoint(GetRenderer(point_planet, i), GetBlock(pointBlock_planet, i),
            GetRenderer(spike_planet, i), GetBlock(spikeBlock_planet, i),
            (float)appDiameter_planet[i], CalcVisMagnitude(flux_planet_obs_surface[i]), pointCol, phaseDir, GetFlag(isUsePSF_planet, i));
        ProfileAdd(PROF_SUB_POINT, profSub);
        if (spikeIntensity_planet != null && i < spikeIntensity_planet.Length)
        {
            spikeIntensity_planet[i] = spikeIntensity;
            spikeDir_planet[i] = CalcPhotocenterDir(view_position_planetUnity[i], phaseDir, (float)appDiameter_planet[i]);
        }
    }

    //---------------- 負荷分散: 天体の段とラウンドロビン ----------------

    /// <summary>
    /// 惑星 i の視直径が、メッシュを描かない大きさ(meshCullDiameter × ratio 以下)か。NaN はメッシュを描く側に倒す。
    /// </summary>
    private bool IsPointSize(int i, float ratio)
    {
        return appDiameter_planet[i] * 60.0 <= meshCullDiameter * ratio;
    }

    /// <summary>
    /// 惑星 i のライトの寄与度が、光点の段にしてよいほど小さいか(ライトを持たない惑星は常に true)。
    /// 寄与度 L_fluxRatio_surface はライトの更新(UpdateLight)で求めたもの。NaN は小さくない(フル更新)側に倒す。
    /// </summary>
    private bool IsLightSmall(int i, float ratio)
    {
        if (isUseLight == null || i >= isUseLight.Length || !isUseLight[i]) { return true; }
        if (L_fluxRatio_surface == null || lightIndex_planet == null || i >= lightIndex_planet.Length) { return false; }
        int li = lightIndex_planet[i];
        if (li < 0 || li >= L_fluxRatio_surface.Length) { return false; }
        return L_fluxRatio_surface[li] < pointLightRatioMax * ratio;
    }

    /// <summary>
    /// 段の配列を惑星数に合わせて確保する(すべてフル更新から始める)。エディタ上(OnValidate)では段を下げないので、常にフル更新になる。
    /// </summary>
    private void EnsureTierArrays()
    {
        int n = name_planet.Length;
        if (bodyTier != null && bodyTier.Length == n && phaseDir_planet != null && phaseDir_planet.Length == n) { return; }

        bodyTier = new int[n]; //すべて BODY_TIER_FULL(0)
        phaseDir_planet = new Vector4[n];
        isForceFull_planet = new bool[n];
        pointCursor = 0;
        RebuildForceFull();
    }

    /// <summary>
    /// 常にフル更新にする惑星の印を作り直す(観測者の天体が変わったときに呼ぶ)。印の付いた天体はすぐにフル更新に戻す。
    /// ・他の惑星の光源になっている惑星(UpdatePlanetLightning が occlusion_planet を読むため)
    /// ・観測者の天体とその親(親をたどった先すべて) ・観測者の天体の遮蔽天体(食)
    /// </summary>
    private void RebuildForceFull()
    {
        int n = name_planet.Length;
        if (isForceFull_planet == null || isForceFull_planet.Length != n) { isForceFull_planet = new bool[n]; }

        for (int i = 0; i < n; i++)
        {
            isForceFull_planet[i] = false; //ライトを持つ惑星は、寄与度が小さければ光点の段にしてよい(IsLightSmall)
        }

        //他の惑星の光源になっている惑星
        if (lightSourceType_planet != null && lightSourceIndex_planet != null)
        {
            for (int p = 0; p < lightSourceType_planet.Length && p < lightSourceIndex_planet.Length; p++)
            {
                int[] types = lightSourceType_planet[p];
                int[] indexes = lightSourceIndex_planet[p];
                if (types == null || indexes == null) { continue; }
                for (int j = 0; j < types.Length && j < indexes.Length; j++)
                {
                    int src = indexes[j];
                    if (types[j] == (int)PlanetParentTypes.Planet && src >= 0 && src < n) { isForceFull_planet[src] = true; }
                }
            }
        }

        MarkForceFull(obs_body_index, n);
        if (isJumping)
        {
            MarkForceFull(jump_from, n);
            MarkForceFull(jump_to, n);
        }

        if (bodyTier == null || bodyTier.Length != n) { return; }
        for (int i = 0; i < n; i++)
        {
            if (isForceFull_planet[i]) { bodyTier[i] = BODY_TIER_FULL; }
        }
    }

    //観測者の天体(ジャンプ中は出発・目的の天体)とその親・遮蔽天体に、常にフル更新にする印を付ける
    private void MarkForceFull(int obs, int n)
    {
        if (obs >= 0 && obs < n)
        {
            //観測者の天体とその親(循環参照で無限ループしないよう、惑星数で打ち切る)
            int idx = obs;
            for (int k = 0; k <= n && idx >= 0 && idx < n; k++)
            {
                isForceFull_planet[idx] = true;
                if (parentType_planet[idx] != PlanetParentTypes.Planet) { break; }
                idx = parentIndex_planet[idx];
            }

            //観測者の天体の遮蔽天体
            if (occluderIndex_planet != null && obs < occluderIndex_planet.Length && occluderIndex_planet[obs] != null)
            {
                int[] occ = occluderIndex_planet[obs];
                for (int k = 0; k < occ.Length; k++)
                {
                    if (occ[k] >= 0 && occ[k] < n) { isForceFull_planet[occ[k]] = true; }
                }
            }
        }
    }

    /// <summary>
    /// 超低頻度ティック: フル更新の天体のうち、視直径が meshCullDiameter × BODY_TIER_DEMOTE_RATIO 以下になったもの(ライトの惑星は寄与度が pointLightRatioMax 未満のときだけ)を光点の段に下げる。
    /// 上げるのは UpdatePlanet ですぐに行う(ヒステリシスで、しきい値付近で行き来しない)。
    /// </summary>
    private void SlowTickClassifyBodies()
    {
        EnsureTierArrays();
        for (int i = curPlanetStart; i < curPlanetEnd; i++)
        {
            if (bodyTier[i] != BODY_TIER_FULL) { continue; }
            if (!isUsePointRoundRobin || isLanded[i] || isForceFull_planet[i]) { continue; }
            if (IsPointSize(i, BODY_TIER_DEMOTE_RATIO) && IsLightSmall(i, 1f))
            {
                bodyTier[i] = BODY_TIER_POINT;
            }
        }
    }

    /// <summary>
    /// 光点の段の惑星の測光を、1回あたり最大 pointBodiesPerFrame 個ずつ順番に行う(天体の更新がない FixedUpdate で呼ぶ)。
    /// 位置は直前の天体の更新で確定したものを読む。
    /// </summary>
    private void UpdatePointBodiesRoundRobin()
    {
        if (bodyTier == null) { return; }
        int n = curPlanetEnd - curPlanetStart;
        if (n <= 0 || bodyTier.Length != name_planet.Length) { return; }
        if (pointCursor < curPlanetStart || pointCursor >= curPlanetEnd) { pointCursor = curPlanetStart; }

        if (pointRemaining <= 0) { return; } //この周期の分は済んでいる

        int processed = 0;
        for (int step = 0; step < n && processed < pointBodiesPerFrame && pointRemaining > 0; step++)
        {
            int i = pointCursor;
            pointCursor++;
            if (pointCursor >= curPlanetEnd) { pointCursor = curPlanetStart; }

            if (bodyTier[i] == BODY_TIER_FULL || isLanded[i]) { continue; }

            UpdatePlanetPhoto(i);
            processed++;
            pointRemaining--;
        }
        if (processed == 0) { pointRemaining = 0; } //途中でフル更新に上がって、光点の段の惑星がなくなった
    }

    /// <summary>
    /// 光点の段の惑星の測光の周期を始める。周期の間に各惑星を1回ずつ測光する(カーソルは続きから回す)。
    /// </summary>
    private void StartPointCycle()
    {
        pointRemaining = 0;
        if (bodyTier == null) { return; }
        for (int i = curPlanetStart; i < curPlanetEnd; i++)
        {
            if (bodyTier[i] != BODY_TIER_FULL && !isLanded[i]) { pointRemaining++; }
        }
    }

    public void InitLighting()
    {
        mesh_planet_block = new MaterialPropertyBlock[name_planet.Length];
        for (int i = 0; i < name_planet.Length; i++)
        {
            mesh_planet_block[i] = new MaterialPropertyBlock();

            //ブロック取得
            mesh_planet[i].GetPropertyBlock(mesh_planet_block[i]);

            mesh_planet_block[i].SetFloat("_hapke", hapke[i]);
            mesh_planet_block[i].SetTexture("_MainTex", tex_planet[i]); //tex、なければ groundTex(Importer が決める)

            mesh_planet[i].SetPropertyBlock(mesh_planet_block[i]);
        }

        InitLightSource();
        InitPlanetAtmosphere();
    }

    /// <summary>
    /// 宇宙から見た惑星の大気(CelestialRenderer_New の大気パスと地表の減衰。StEAtmosphere と共通の計算)の値を、惑星ごとに MaterialPropertyBlock で渡す。
    /// 大気は atmIndexBody_planet(PlanetData.atmosphere を設定した天体だけ)。変わらない値なので初期化のときだけ設定する
    /// (メッシュのブロックはいつも GetPropertyBlock で読んでから書き換えるので、ここで設定した値は残る)
    /// </summary>
    private void InitPlanetAtmosphere()
    {
        for (int i = 0; i < name_planet.Length; i++)
        {
            if (mesh_planet[i] == null) { continue; }
            int a = (atmIndexBody_planet != null && i < atmIndexBody_planet.Length) ? atmIndexBody_planet[i] : -1;
            bool isValid = a >= 0 && scaleHeight_atm != null && a < scaleHeight_atm.Length && lut_atm[a] != null;

            mesh_planet[i].GetPropertyBlock(mesh_planet_block[i]);
            MaterialPropertyBlock b = mesh_planet_block[i];
            b.SetFloat("_AtmEnable", isValid ? 1f : 0f);
            if (isValid)
            {
                float H = Mathf.Max(scaleHeight_atm[a], 1e-3f);
                float X = Mathf.Max(planetRadius_atm[a], 1f) / H;
                int start = layerIndex_atm[a];
                int n = Mathf.Min(layerCount_atm[a], MAX_ABSORB_LAYER);

                //大気の上端(H単位)：スケールハイトの PLANET_ATM_TOP_H 倍か、吸収層の上端の高い方
                float topH = PLANET_ATM_TOP_H;
                for (int k = 0; k < n; k++)
                {
                    topH = Mathf.Max(topH, absorbTop_atmLayer[start + k] / H);
                }

                b.SetFloat("_AtmTop", 1f + topH / X);
                b.SetFloat("_AtmBrightness", planetAtmBrightness);
                b.SetTexture("_AtmLUT", lut_atm[a]);
                Vector3 tz = zenithOpticalDepth_atm[a];
                b.SetVector("_ZenithOpticalDepth", new Vector4(tz.x, tz.y, tz.z, 0f));
                b.SetFloat("_ScaleHeight", scaleHeight_atm[a]);
                b.SetFloat("_PlanetRadius", planetRadius_atm[a]);
                b.SetFloat("_MieRatio", mieRatio_atm[a]);
                b.SetFloat("_MieG", mieG_atm[a]);
                b.SetFloat("_Density", density_atm[a]);
                b.SetFloat("_LayerScatterOn", isUseLayerScatter_atm[a] ? 1f : 0f);
                b.SetFloat("_ScatterBrightness", lutBrightness_atm[a] * layerScatterBrightness_atm[a]);

                //吸収層(StEAtmosphere の ApplyAbsorbLayers と同じ形。使わない層は 0)
                b.SetFloat("_AbsorbLayerCount", n);
                for (int k = 0; k < MAX_ABSORB_LAYER; k++)
                {
                    if (k < n)
                    {
                        int l = start + k;
                        b.SetVector("_AbsorbShell" + k, new Vector4(absorbBottom_atmLayer[l], absorbTop_atmLayer[l], absorbSoftBottom_atmLayer[l], absorbSoftTop_atmLayer[l]));
                        Vector3 t = absorbTau_atmLayer[l];
                        b.SetVector("_AbsorbTau" + k, new Vector4(t.x, t.y, t.z, 0f));
                        Vector3 w = absorbAlbedo_atmLayer[l];
                        b.SetVector("_AbsorbScatter" + k, new Vector4(w.x, w.y, w.z, absorbG_atmLayer[l]));
                    }
                    else
                    {
                        b.SetVector("_AbsorbShell" + k, Vector4.zero);
                        b.SetVector("_AbsorbTau" + k, Vector4.zero);
                        b.SetVector("_AbsorbScatter" + k, Vector4.zero);
                    }
                }
            }
            mesh_planet[i].SetPropertyBlock(b);
        }
    }

    /// <summary>
    /// 惑星ごとの光源(方向・色・明るさ比)の配列を、lightSource****_planet の長さに合わせて確保する。
    /// 光源リストが未設定の惑星は、主星をたどった先の恒星1つを光源にする。
    /// </summary>
    private void InitLightSource()
    {
        //シェーダーのプロパティ名(毎回の文字列連結を避けるため先に作る)
        shaderProp_lightVector = new string[MAX_LIGHT_SOURCE];
        shaderProp_lightColor = new string[MAX_LIGHT_SOURCE];
        shaderProp_lightIntensity = new string[MAX_LIGHT_SOURCE];
        for (int j = 0; j < MAX_LIGHT_SOURCE; j++)
        {
            shaderProp_lightVector[j] = "_lightVector" + j;
            shaderProp_lightColor[j] = "_lightColor" + j;
            shaderProp_lightIntensity[j] = "_lightIntensity" + j;
        }

        int planetNum = name_planet.Length;

        if (lightSourceType_planet == null || lightSourceIndex_planet == null
            || lightSourceType_planet.Length != planetNum || lightSourceIndex_planet.Length != planetNum)
        {
            Debug.LogWarning("StE_LightSource: 光源リストが惑星数と一致しないため、主星のみを光源にします");
            lightSourceType_planet = new int[planetNum][];
            lightSourceIndex_planet = new int[planetNum][];
        }

        view_lightDir_planet = new Vector3[planetNum][];
        lightSourceColor_planet = new Color[planetNum][];
        lightSourceRatio_planet = new float[planetNum][];

        for (int i = 0; i < planetNum; i++)
        {
            int[] types = lightSourceType_planet[i];
            int[] indexes = lightSourceIndex_planet[i];

            //未設定なら主星をたどった先の恒星を光源にする
            if (types == null || indexes == null || types.Length == 0 || types.Length != indexes.Length)
            {
                lightSourceType_planet[i] = new int[] { (int)PlanetParentTypes.Star };
                lightSourceIndex_planet[i] = new int[] { GetRootStarIndex(i) };
            }

            int count = lightSourceType_planet[i].Length;
            if (count > MAX_LIGHT_SOURCE)
            {
                Debug.LogWarning("StE_LightSource: " + name_planet[i] + " の光源が" + MAX_LIGHT_SOURCE + "個を超えているため、先頭の" + MAX_LIGHT_SOURCE + "個だけを使います");
                count = MAX_LIGHT_SOURCE;
            }

            view_lightDir_planet[i] = new Vector3[count];
            lightSourceColor_planet[i] = new Color[count];
            lightSourceRatio_planet[i] = new float[count];
        }
    }

    /// <summary>
    /// 恒星の色(最大成分を1に正規化)を返す。
    /// </summary>
    /// <param name="starIndex">恒星インデックス</param>
    private Color GetStarColor(int starIndex)
    {
        return ColorScaling(ObsTempToColor((float)teff_star[starIndex]));
    }

    

    public void UpdateStar()
    {
        EnsureOcclusionArrays();
        UpdateAtmParams(); //地上の光の透過率を空(StEAtmosphere)と同じ大気で求めるため
        UpdateHorizonGlobal(atm_h0);
        EnsurePointBlocks();

        for (int i = curStarStart; i < curStarEnd; i++)
        {
            UpdateStarSingle(i);
        }

        //他の星系の恒星(背景恒星)。エディタのプレビュー・ジャンプ中は明るさもすべて求め直す
        UpdateBackgroundStars(!IsRenderQueueReady() || isJumping);

        //回折スパイクの天体どうしの遮蔽判定(惑星・恒星の位置がすべて決まった後に行う)
        double profOcc = ProfileNow();
        UpdateSpikeOcclusion();
        ProfileAdd(PROF_SUB_SPIKEOCC, profOcc);
    }

    /// <summary>
    /// 恒星 i の1回分の更新(位置・Transform・放射束・食・大気減光・Light Module・光点)。前処理(UpdateAtmParams・Ensure*)は呼ぶ側で済ませておく。
    /// </summary>
    private void UpdateStarSingle(int i)
    {
        //恒星の位置は PlanetPositionUpdate が決める(共通重心に入っていなければ原点)
        positionRelative_star[i] = (position_star[i] - obs_base) - obs_offset; //相対位置を求める



        var distCor = (float)distUnity / positionRelative_star[i].magnitude; //距離正規化のための補正値


        view_position_starUnity[i] = view_surfaceQUnity * new Vector3(positionRelative_star[i].x * (float)distCor,
                                            positionRelative_star[i].z * (float)distCor,
                                            positionRelative_star[i].y * (float)distCor);

        body_star[i].transform.position = cSphere.transform.position + view_position_starUnity[i];

        body_star[i].transform.localScale = new Vector3((float)rad_star[i], (float)rad_star[i], (float)rad_star[i]) * distCor;

        //視直径。半径と同じ単位(スケール済みkm)の相対位置から求める
        //(distance_starはAUで、しかもこの後で更新されるので使わない。Asinは半径より近いとNaNになるのでAtanを使う)
        float starDist = positionRelative_star[i].magnitude;
        float starDiameterDeg = starDist > 0 ? 2f * Mathf.Rad2Deg * Mathf.Atan((float)rad_star[i] / starDist) : 180f;
        appDiameter_star[i] = starDiameterDeg;



        var scaledAuPos = positionRelative_star[i] / (float)scaledAU;
        distance_star[i] = scaledAuPos.magnitude;
        obsFlux_star[i] =  lum[i] / (distance_star[i] * distance_star[i]);

        //食: 観測者のいる天体の遮蔽天体に隠されている分を減らす
        occlusion_star[i] = CalcOcclusion(obs_position, position_star[i], (float)rad_star[i], obs_body_index);
        obsFlux_star[i] *= occlusion_star[i];
        obsFlux_star_vis[i] = obsFlux_star[i] * TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], (float)teff_star[i]);
        appMagn_star[i] = CalcVisMagnitude(obsFlux_star_vis[i]);


        //高度の計算
        var ots = positionRelative_star[i].normalized;
        //ots = new Vector3 (ots.x, ots.z, ots.y);
        sunVecObj.rotation = Quaternion.LookRotation(ots);
        height_star[i] = Vector3.Dot(surfaceVec, ots);
        height_star_angle[i] = (180 / Mathf.PI) * Mathf.Asin(Mathf.Clamp(height_star[i], -1f, 1f)); //内積は誤差で1を超えることがある
        //Debug.Log("ots: " + ots + " surface: " + surfaceVec);

        //視直径が小さい恒星・地平線の下に沈み切った恒星はメッシュを描画しない
        SetMeshVisible(mesh_star[i], starDiameterDeg, (float)height_star_angle[i]);

        var airmass = CalcAirMass(height_star[i], appDiameter_star[i], false);
        double profSub = ProfileNow();
        Vector3 trans = atm_isValid ? CalcStETransmittance((float)height_star[i]) : Vector3.one; //空と同じ大気での透過率
        ProfileAdd(PROF_SUB_TRANS, profSub);

        //大気密度による地平線下での散乱強さ
        float scatterDensity = atmOpacity * atmOpacity;
        float exposureness = jump_isSpace ? 1f : CalcExposureness(height_star_angle[i], appDiameter_star[i], GetHorizonDeg()); //大気の外では地平線に隠れない
        float surfaceFlux = CalcSurfaceFlux(obsFlux_star_vis[i], airmass, trans);

        obsFlux_star_surface[i] = Mathf.Lerp(surfaceFlux * scatterDensity, surfaceFlux, exposureness);

        //lightObj_star[i].transform.LookAt(cSphere.transform.position);
        //lightObj_star[i].intensity = LogScaling((float)obsFlux_star[i]);



        //Light Module更新

        //L_lightVector[i] = StarSystemManager.Vec3Mul( ots, view_surfaceVecUnity);
        L_teff[i] = (float)teff_star[i];
        L_lightPhase[i] = 1f; //恒星は常に1
        L_fluxBol[i] = (float)obsFlux_star[i];
        L_flux_light[i] = (float)obsFlux_star_surface[i];
        L_flux_surface[i] = (float)obsFlux_star_surface[i];
        //見えている部分の表面輝度は食で変わらないので、隠された分を戻して求める
        double unoccludedFlux = occlusion_star[i] > 0f ? obsFlux_star_surface[i] / occlusion_star[i] : 0;
        L_surfaceBrightness[i] = CalcSurfaceBrightness(unoccludedFlux, rad_star[i] / scaledAU, distance_star[i]);
        L_airmass[i] = (float)airmass;
        L_transmittance[i] = trans;
        L_absLum[i] = (float)lum[i];
        L_dist[i] = distance_star[i];

        L_exposureness[i] = exposureness;

        //光点・回折スパイク・光芒(大気減光後の明るさで描く。恒星は自ら光るので中心はずらさない)
        {
            Color pointCol = ObsTempToColor((float)teff_star[i])
                * GetAtmReddening((float)airmass, trans);
            profSub = ProfileNow();
            float spikeIntensity = UpdatePoint(GetRenderer(point_star, i), GetBlock(pointBlock_star, i),
                GetRenderer(spike_star, i), GetBlock(spikeBlock_star, i),
                starDiameterDeg, CalcVisMagnitude(obsFlux_star_surface[i]), pointCol, Vector4.zero, GetFlag(isUsePSF_star, i));
            ProfileAdd(PROF_SUB_POINT, profSub);
            if (spikeIntensity_star != null && i < spikeIntensity_star.Length)
            {
                spikeIntensity_star[i] = spikeIntensity;
                spikeDir_star[i] = view_position_starUnity[i].normalized;
            }
        }


        //Debug.Log("obsFlux: " + obsFlux_star[i]);
    }

    /// <summary>
    /// 描画順を変えるため、天体ごとのマテリアルを複製して保持する。
    /// renderer.material はエディタ上で呼ぶとシーンにマテリアルが漏れるので、実行時(Start)だけで呼ぶ。
    /// </summary>
    private void InitRenderQueue()
    {
        mat_planet = new Material[name_planet.Length];
        renderQueue_planet = new int[name_planet.Length];
        renderBlock_planet = new MaterialPropertyBlock[name_planet.Length];
        for (int i = 0; i < name_planet.Length; i++)
        {
            renderBlock_planet[i] = new MaterialPropertyBlock();
            if (mesh_planet[i] == null) { continue; }
            mat_planet[i] = mesh_planet[i].material;
            renderQueue_planet[i] = -1; //初回は必ず設定する
        }
        depthRank_planet = new int[name_planet.Length];

        mat_star = new Material[name_star.Length];
        renderQueue_star = new int[name_star.Length];
        renderBlock_star = new MaterialPropertyBlock[name_star.Length];
        for (int i = 0; i < name_star.Length; i++)
        {
            renderBlock_star[i] = new MaterialPropertyBlock();
            if (mesh_star[i] == null) { continue; }
            mat_star[i] = mesh_star[i].material;
            renderQueue_star[i] = -1;
        }
        depthRank_star = new int[name_star.Length];
    }

    /// <summary>
    /// 描画順の配列(InitRenderQueue。Start でだけ作る)が今の天体の数で作られているか。
    /// エディタでは前のプレイ・取り込みで作った配列が残り、取り込み直して天体の数が変わると範囲外を読むので、長さも比べる
    /// </summary>
    private bool IsRenderQueueReady()
    {
        if (mat_planet == null || mat_star == null || name_planet == null || name_star == null) { return false; }
        if (renderQueue_planet == null || renderQueue_star == null || depthRank_planet == null || depthRank_star == null) { return false; }
        return mat_planet.Length == name_planet.Length && renderQueue_planet.Length == name_planet.Length && depthRank_planet.Length == name_planet.Length
            && mat_star.Length == name_star.Length && renderQueue_star.Length == name_star.Length && depthRank_star.Length == name_star.Length;
    }

    /// <summary>
    /// 描画順(rank: 自分より遠い天体の数)に合わせた深度をシェーダーに渡す。
    /// 天体全体の深度値を BASEDEPTH + rank × BASEDEPTH_INC の一定値にする(深度は1が最近傍、0が最遠なので、近い天体ほど大きい)。
    /// 大気パスは同じ深度だと本体と競合するので、ATM_DEPTH_RATIO × BASEDEPTH_INC だけずらす。
    /// 表側の面は本体より手前、裏側の面は本体より奥(惑星表面に隠れる)にし、どちらも隣の天体の深度との間に収める。
    /// </summary>
    private void SetOrderedDepth(MeshRenderer mesh, MaterialPropertyBlock block, int rank)
    {
        float depth = BASEDEPTH + rank * BASEDEPTH_INC;
        mesh.GetPropertyBlock(block);
        block.SetFloat("_orderedDepth", depth);
        block.SetFloat("_orderedDepthAtmOffset", BASEDEPTH_INC * ATM_DEPTH_RATIO);
        mesh.SetPropertyBlock(block);
    }

    /// <summary>
    /// 天体の描画順と深度を、観測者からの距離に合わせて設定する。
    /// 本体のパスは加算合成なので、後から描いても手前の天体は奥の天体を覆えない。
    /// そのため近い天体から先に描いて深度を書き込み、奥の天体を深度テストで隠す。
    /// RenderQueue は最近傍天体を BASEQUEUE とし、遠い順に 1 ずつ増やす。深度値は近い天体ほど大きくする(SetOrderedDepth)。
    /// 天体番号は惑星 0〜(惑星数-1)、恒星はその後ろに続けて数える。
    /// </summary>
    private void UpdateRenderQueue()
    {
        if (!IsRenderQueueReady()) { return; }

        int total = GetSpreadTotal();
        for (int ka = 0; ka < total; ka++)
        {
            UpdateRenderQueueSingle(ka);
        }
    }

    /// <summary>
    /// 天体 ka(現在の星系の惑星 → 恒星の通し番号。0 が curPlanetStart)の描画順と深度の順位を、ほかの天体の今の距離と比べて決める。
    /// IsRenderQueueReady を呼ぶ側で確かめておく。
    /// </summary>
    private void UpdateRenderQueueSingle(int ka)
    {
        //現在の星系の天体だけを並べる。a・b は GetRenderDistance の通し番号(背景恒星は最も遠い深度で固定)
        int planetNum = name_planet.Length;
        int planetCount = curPlanetEnd - curPlanetStart;
        int starBase = planetNum + curStarStart - planetCount;
        int total = planetCount + curStarEnd - curStarStart;

        int a = ka < planetCount ? curPlanetStart + ka : starBase + ka;
        double distA = GetRenderDistance(a);
        if (distA < 0) { return; }

        //自分より近い天体の数(描画順)と遠い天体の数(深度の順位)。同じ距離なら番号の小さい方を遠いとみなす
        int nearer = 0;
        int farther = 0;
        for (int kb = 0; kb < total; kb++)
        {
            if (kb == ka) { continue; }
            int b = kb < planetCount ? curPlanetStart + kb : starBase + kb;
            double distB = GetRenderDistance(b);
            if (distB < 0) { continue; }
            if (distB > distA || (distB == distA && b < a)) { farther++; }
            else { nearer++; }
        }

        int queue = BASEQUEUE + nearer;

        //変わったときだけ設定する
        if (a < planetNum)
        {
            if (mat_planet[a] != null && (renderQueue_planet[a] != queue || depthRank_planet[a] != farther))
            {
                mat_planet[a].renderQueue = queue;
                renderQueue_planet[a] = queue;
                depthRank_planet[a] = farther;
                SetOrderedDepth(mesh_planet[a], renderBlock_planet[a], farther);
                //光点・光芒も本体と同じ深度にして、手前の天体に隠れるようにする(回折スパイクは UpdateSpikeOcclusion で判定する)
                SetOrderedDepthIfExists(GetRenderer(point_planet, a), GetBlock(pointBlock_planet, a), farther);
            }
        }
        else
        {
            int s = a - planetNum;
            if (mat_star[s] != null && (renderQueue_star[s] != queue || depthRank_star[s] != farther))
            {
                mat_star[s].renderQueue = queue;
                renderQueue_star[s] = queue;
                depthRank_star[s] = farther;
                SetOrderedDepth(mesh_star[s], renderBlock_star[s], farther);
                SetOrderedDepthIfExists(GetRenderer(point_star, s), GetBlock(pointBlock_star, s), farther);
            }
        }
    }

    //-------------------------------
    //塵円盤(StEDisk.shader)
    //円盤のオブジェクトは中心天体の body の子(Importer が作る)。位置・大きさは body に従い(ローカルの大きさ (2 外側半径, 2 半分の厚さ, 2 外側半径) は R を 1 とした値で Importer が設定)、
    //向きだけ UpdateDisk が 中心天体の向き × 傾き(tilt_disk) にする。値はすべて MaterialPropertyBlock で渡す

    public const int MAX_DISK_BODY = 64; //StEDisk.shader の MAX_DISK_BODY と揃える(深度の判定に使う天体の数の上限)

    [Header("塵円盤")]
    [SerializeField, Tooltip("塵円盤を描くか")] private bool isUseDisk = true;
    [SerializeField, Min(0f), Tooltip("塵円盤の明るさの倍率")] private float diskBrightness = 1f;
    [SerializeField, Range(0f, 180f), Tooltip("外側の視直径(度)がこれより大きい円盤(近いとき)は、全体を体積描画にする。それ以外は視線が円盤の面に近い所だけ体積描画にする(マテリアルの Volumetric Switch)")] private float diskVolumeDiameter = 20f;

    [HideInInspector] public string[] name_disk;
    [HideInInspector] public MeshRenderer[] mesh_disk;
    [HideInInspector] public int[] hostType_disk; //中心天体の種類(PlanetParentTypes の値。0 恒星・1 惑星)
    [HideInInspector] public int[] hostIndex_disk; //中心天体の番号(name_star / name_planet)
    [HideInInspector] public Quaternion[] tilt_disk; //中心天体の赤道面(恒星は星系の軌道面)に対する傾き
    [HideInInspector] public Vector4[] shape_disk; //x 内側半径/R・y 外側半径/R・z 半分の厚さ/R・w 光学的厚さの倍率(R は中心天体の半径)
    [HideInInspector] public Color[] tint_disk;
    [HideInInspector] public Vector2[] tempRange_disk; //x 最低温度・y 最高温度(K)
    [HideInInspector] public Texture2D[] lutProfile_disk; //LUT1(鉛直方向の分布)
    [HideInInspector] public Texture2D[] lutBaked_disk; //焼き込んだ LUT(柱の値・LUT2)
    //材質 A・B。0: rgb アルベド・a g / 1: x 衝効果の強さ・y 衝効果の幅(rad)・z 放射率・w 昇華温度(K) / 2: rgb 輝線・a 昇華のフェード幅(K)
    [HideInInspector] public Vector4[] matA0_disk, matA1_disk, matA2_disk, matB0_disk, matB1_disk, matB2_disk;

    private MaterialPropertyBlock[] block_disk;
    private float[] diskBodyDist; //観測者から天体までの距離(スケール済みkm。観測者のいる天体を除く)
    private float[] diskExposure_star, diskExposure_planet; //UpdateLight が求める中心天体の露出(ダイナミックレンジ × 下限の補正)
    private string[] diskProp_lightDir, diskProp_lightRad;

    private Transform[] disk_parent; //元の親(中心天体の body)
    private Vector3[] disk_localPos, disk_localScale;
    private Quaternion[] disk_localRot;
    private bool[] disk_isGround; //地上から描くために天球の側へ付け替えているか
    private const float DISK_GROUND_DIST = 0.5f; //地上から描くとき、中心天体の中心を置く距離(distUnity に対する割合。カメラの Far の内側に収める)

    /// <summary>
    /// 地上から見る円盤を天球(頭)の子に付け替え、観測者が中心天体の地表(ジャンプ中はその高度)にいるように置く。
    /// 戻り値は Unity の 1 単位あたりの中心天体の半径の数の逆数(中心天体の半径 R が Unity の何単位か)。isGround でなければ元の親に戻して 0
    /// </summary>
    private float PlaceDiskGround(int d, bool isGround, double rad)
    {
        if (disk_isGround == null || d >= disk_isGround.Length) { return 0f; }
        Transform tr = mesh_disk[d].transform;
        if (!isGround)
        {
            if (disk_isGround[d])
            {
                disk_isGround[d] = false;
                tr.SetParent(disk_parent[d], false);
                tr.localPosition = disk_localPos[d];
                tr.localRotation = disk_localRot[d];
                tr.localScale = disk_localScale[d];
            }
            return 0f;
        }

        Transform head = cSphere.transform;
        if (!disk_isGround[d])
        {
            disk_isGround[d] = true;
            tr.SetParent(head, true);
        }
        float hR = rad > 0 ? Mathf.Max(jump_altKm, 0f) * (float)(scale / rad) : 0f; //高度(R 単位)
        float unit = (float)(DISK_GROUND_DIST * distUnity) / (1f + hR);
        tr.position = head.position - Vector3.up * (unit * (1f + hR));
        float ls = head.lossyScale.x;
        if (!(ls > 0f)) { ls = 1f; }
        tr.localScale = disk_localScale[d] * (unit / ls); //元の大きさは R を 1 とした倍率
        return unit;
    }

    /// <summary>
    /// 塵円盤の MaterialPropertyBlock を作り、変わらない値(形・材質・LUT・深度の定数)を設定する(Start)。
    /// </summary>
    private void InitDisk()
    {
        diskBodyDist = new float[MAX_DISK_BODY];
        diskExposure_star = new float[name_star.Length];
        for (int i = 0; i < diskExposure_star.Length; i++) { diskExposure_star[i] = 1f; }
        diskExposure_planet = new float[name_planet.Length];
        for (int i = 0; i < diskExposure_planet.Length; i++) { diskExposure_planet[i] = 1f; }

        diskProp_lightDir = new string[MAX_LIGHT_SOURCE];
        diskProp_lightRad = new string[MAX_LIGHT_SOURCE];
        for (int j = 0; j < MAX_LIGHT_SOURCE; j++)
        {
            diskProp_lightDir[j] = "_DiskLightDir" + j;
            diskProp_lightRad[j] = "_DiskLightRad" + j;
        }

        int n = mesh_disk != null ? mesh_disk.Length : 0;
        block_disk = new MaterialPropertyBlock[n];
        disk_parent = new Transform[n];
        disk_localPos = new Vector3[n];
        disk_localScale = new Vector3[n];
        disk_localRot = new Quaternion[n];
        disk_isGround = new bool[n];
        for (int d = 0; d < n; d++)
        {
            if (mesh_disk[d] == null) { continue; }
            Transform tr = mesh_disk[d].transform;
            disk_parent[d] = tr.parent;
            disk_localPos[d] = tr.localPosition;
            disk_localRot[d] = tr.localRotation;
            disk_localScale[d] = tr.localScale;
        }
        for (int d = 0; d < n; d++)
        {
            block_disk[d] = new MaterialPropertyBlock();
            MeshRenderer mr = mesh_disk[d];
            if (mr == null) { continue; }
            if (lutBaked_disk[d] == null || lutProfile_disk[d] == null)
            {
                Debug.LogWarning("StE_Disk: " + name_disk[d] + " の LUT がないため描画しません");
                mr.enabled = false;
                continue;
            }
            MaterialPropertyBlock b = block_disk[d];
            b.SetTexture("_LUTProfile", lutProfile_disk[d]);
            b.SetTexture("_LUTBaked", lutBaked_disk[d]);
            b.SetVector("_DiskShape", shape_disk[d]);
            b.SetColor("_DiskTint", tint_disk[d]);
            b.SetVector("_DiskTemp", new Vector4(tempRange_disk[d].x, tempRange_disk[d].y, 0f, 0f));
            b.SetVector("_MatA0", matA0_disk[d]);
            b.SetVector("_MatA1", matA1_disk[d]);
            b.SetVector("_MatA2", matA2_disk[d]);
            b.SetVector("_MatB0", matB0_disk[d]);
            b.SetVector("_MatB1", matB1_disk[d]);
            b.SetVector("_MatB2", matB2_disk[d]);
            b.SetFloat("_IsStarHost", hostType_disk[d] == (int)PlanetParentTypes.Star ? 1f : 0f);
            b.SetFloat("_DepthBase", BASEDEPTH);
            b.SetFloat("_DepthInc", BASEDEPTH_INC);
            b.SetFloatArray("_BodyDist", diskBodyDist); //配列の長さは最初に設定したときに決まるので、上限の長さで設定する
            b.SetFloat("_BodyCount", 0f);
            mr.SetPropertyBlock(b);
        }
    }

    //UpdateLight から、中心天体の露出を記録する
    private void SetDiskExposure(float[] arr, int i, float value)
    {
        if (arr == null || i < 0 || i >= arr.Length) { return; }
        arr[i] = value;
    }

    /// <summary>
    /// 塵円盤: 向き・表示・光源・大気・露出・深度用の天体の距離を MaterialPropertyBlock に渡す(天体の更新ごと、描画順の後)。
    /// 光源の輝度は「白い拡散面を垂直に照らしたときの輝度(太陽の表面輝度を 1)」= 照度(恒星の光度 / AU^2) × RAD_SUN_AU^2 で、惑星の表面輝度 L_surfaceBrightness と同じ単位。
    /// 観測者のいる天体の円盤は描かない(地表から見た環は未対応)
    /// </summary>
    private void UpdateDisk()
    {
        if (mesh_disk == null || block_disk == null || mesh_disk.Length == 0) { return; }

        int bodyCount = CollectDiskBodyDist();
        for (int d = 0; d < mesh_disk.Length && d < block_disk.Length; d++)
        {
            UpdateDiskSingle(d, bodyCount);
        }
    }

    /// <summary>
    /// 分散更新: 中心天体(hostType は PlanetParentTypes の値)を更新した直後に、その天体の塵円盤を更新する。
    /// 深度の判定に使う天体の距離は、そのフレームで最初に必要になったときに1回だけ求める。
    /// </summary>
    private void UpdateDiskForHost(int hostType, int h)
    {
        if (mesh_disk == null || block_disk == null || mesh_disk.Length == 0) { return; }
        if (hostType_disk == null || hostIndex_disk == null) { return; }

        for (int d = 0; d < mesh_disk.Length && d < block_disk.Length && d < hostType_disk.Length && d < hostIndex_disk.Length; d++)
        {
            if (hostType_disk[d] != hostType || hostIndex_disk[d] != h) { continue; }
            if (!spread_isDiskDist)
            {
                spread_diskBodyCount = CollectDiskBodyDist();
                spread_isDiskDist = true;
            }
            UpdateDiskSingle(d, spread_diskBodyCount);
        }
    }

    /// <summary>
    /// 深度の判定に使う天体の距離(UpdateRenderQueue と同じ GetRenderDistance。観測者のいる天体は除く)を diskBodyDist に入れ、その数を返す。
    /// </summary>
    private int CollectDiskBodyDist()
    {
        int bodyCount = 0;
        int planetCount = curPlanetEnd - curPlanetStart;
        int total = planetCount + curStarEnd - curStarStart;
        for (int kn = 0; kn < total && bodyCount < MAX_DISK_BODY; kn++)
        {
            int k = kn < planetCount ? curPlanetStart + kn : name_planet.Length + curStarStart + kn - planetCount;
            double dk = GetRenderDistance(k);
            if (dk < 0) { continue; }
            diskBodyDist[bodyCount] = (float)dk;
            bodyCount++;
        }
        return bodyCount;
    }

    /// <summary>
    /// 塵円盤 d の向き・表示・光源・大気・露出・深度用の天体の距離を設定する。bodyCount は CollectDiskBodyDist の戻り値。
    /// </summary>
    private void UpdateDiskSingle(int d, int bodyCount)
    {
        double radSun2 = RAD_SUN_AU * RAD_SUN_AU;

        MeshRenderer mr = mesh_disk[d];
        if (mr == null || lutBaked_disk[d] == null || lutProfile_disk[d] == null) { return; }

        int h = hostIndex_disk[d];
        bool isStarHost = hostType_disk[d] == (int)PlanetParentTypes.Star;
        //他の星系の円盤は描かない
        if (isStarHost ? (h < curStarStart || h >= curStarEnd) : !IsPlanetInCurrentSystem(h))
        {
            if (mr.enabled) { mr.enabled = false; }
            return;
        }
        double dist, rad, height, appDiameterHost, atten;
        Quaternion hostRot;
        bool isGround = false; //観測者のいる天体(ジャンプで空を描いている天体を含む)の円盤を、地上から描く
        if (isStarHost)
        {
            dist = positionRelative_star[h].magnitude;
            rad = rad_star[h];
            height = height_star[h];
            appDiameterHost = appDiameter_star[h];
            hostRot = view_surfaceQUnity * bodys_baseRotationQ;
            atten = obsFlux_star_vis[h] > 0 ? obsFlux_star_surface[h] / obsFlux_star_vis[h] : 0;
        }
        else
        {
            isGround = isLanded[h];
            dist = isGround ? -1 : distance_planet[h];
            rad = rad_planet[h];
            height = height_planet[h];
            appDiameterHost = appDiameter_planet[h];
            //地上から見るときもメッシュと同じ式(ジャンプで空とメッシュを切り替えても向きが変わらない)。降りた天体は UpdatePlanetGeom を通らないのでここで求める
            hostRot = isGround ? rotation_planet[h] * view_surfaceQUnity * bodys_baseRotationQ : view_rotation_planetUnity[h];
            atten = flux_planet_obs[h] > 0 ? flux_planet_obs_surface[h] / flux_planet_obs[h] : 0;
        }

        //外側の視直径が小さい円盤・観測者のいる天体の円盤は描かない
        float outer = shape_disk[d].y;
        float appDiameterDeg = dist > 0 ? 2f * Mathf.Rad2Deg * Mathf.Atan((float)(outer * rad / dist)) : 180f;
        bool isVisible = isUseDisk && (isGround || (dist > 0 && !(appDiameterDeg * 60f <= meshCullDiameter)));
        //地上から見るときは天球(頭)の側に付け替えて置く(中心天体の body は降りている間は非表示のため)。それ以外は元の親に戻す
        float groundUnit = PlaceDiskGround(d, isGround && isVisible, rad);
        if (mr.enabled != isVisible) { mr.enabled = isVisible; }
        if (!isVisible) { return; }

        Quaternion diskRot = hostRot * tilt_disk[d];
        mr.transform.rotation = diskRot;
        Quaternion invRot = Quaternion.Inverse(diskRot);

        MaterialPropertyBlock b = block_disk[d];

        //光源
        int lightCount = 0;
        double groundPower = 0; //地上から見るときの露出の見積もりに使う、中心天体が受ける光の合計
        if (isStarHost)
        {
            //中心の恒星: r = 1(恒星の半径)での値。シェーダーが 1/r^2 で減らす
            double radAU = rad / scaledAU;
            double power = radAU > 0 ? lum[h] / (radAU * radAU) : 0;
            Color c = GetCachedStarColor(h) * (float)(power * radSun2);
            b.SetVector(diskProp_lightRad[0], new Vector4(c.r, c.g, c.b, 0f));
            lightCount = 1;
        }
        else
        {
            int count = Mathf.Min(lightSourceType_planet[h].Length, MAX_LIGHT_SOURCE);
            for (int j = 0; j < count; j++)
            {
                int srcIdx = lightSourceIndex_planet[h][j];
                Vector3 dirSys;
                double power = 0;
                Color col;
                if (lightSourceType_planet[h][j] == (int)PlanetParentTypes.Star)
                {
                    dirSys = position_star[srcIdx] - position_planet[h];
                    double distAU = dirSys.magnitude / scaledAU;
                    power = distAU > 0 ? lum[srcIdx] / (distAU * distAU) : 0;
                    power *= CalcOcclusion(position_planet[h], position_star[srcIdx], (float)rad_star[srcIdx], h);
                    col = GetCachedStarColor(srcIdx);
                }
                else
                {
                    //惑星照(UpdatePlanetLightningSingle と同じ式)
                    int starIdx = GetRootStarIndex(srcIdx);
                    Vector3 srcPos = position_planet[srcIdx];
                    dirSys = srcPos - position_planet[h];
                    double distSrc = dirSys.magnitude;
                    double starDistAU = (position_star[starIdx] - srcPos).magnitude / scaledAU;
                    if (distSrc > 0 && starDistAU > 0)
                    {
                        float cosAlpha = Vector3.Dot((position_star[starIdx] - srcPos).normalized, (position_planet[h] - srcPos).normalized);
                        float obsFactor = ObserverFactor((float)(rad_planet[srcIdx] / distSrc), cosAlpha);
                        power = lum[starIdx] / (starDistAU * starDistAU) * albedoGeom[srcIdx] * obsFactor * occlusion_planet[srcIdx];
                    }
                    Color baseCol = lightBaseColor_planet[srcIdx];
                    if (Mathf.Max(baseCol.r, Mathf.Max(baseCol.g, baseCol.b)) <= 0f) { baseCol = Color.white; }
                    col = ColorScaling(baseCol * GetCachedStarColor(starIdx));
                }

                Vector3 lw = view_surfaceQUnity * new Vector3(dirSys.x, dirSys.z, dirSys.y);
                Vector3 ld = invRot * lw.normalized; //円盤の座標(R を 1 とした等方なスケールなので向きは回転だけ)
                groundPower += power;
                Color rc = col * (float)(power * radSun2);
                b.SetVector(diskProp_lightDir[j], new Vector4(ld.x, ld.y, ld.z, 0f));
                b.SetVector(diskProp_lightRad[j], new Vector4(rc.r, rc.g, rc.b, 0f));
            }
            lightCount = count;
        }
        b.SetFloat("_LightCount", lightCount);

        //観測者の大気(中心天体の高度での赤化 × 減光)
        double airmass = CalcAirMass(height, appDiameterHost, false);
        Vector3 trans = atm_isValid ? CalcStETransmittance((float)height) : Vector3.one;
        Color red = GetAtmReddening((float)airmass, trans) * (float)atten * diskBrightness;
        if (isGround)
        {
            //地上から見るときは、視線ごとにシェーダーが大気の透過率を掛ける(観測者より上の鉛直の光学的厚さ × Chapman 関数の近似)
            red = new Color(diskBrightness, diskBrightness, diskBrightness);
            Vector4 g = Vector4.zero;
            if (atm_isValid && !jump_isSpace)
            {
                Vector3 tauUp = atm_tauZ * (Mathf.Max(atmOpacity, 0f) * Mathf.Exp(-atm_h0));
                g = new Vector4(tauUp.x, tauUp.y, tauUp.z, Mathf.Max(Mathf.Sqrt(Mathf.PI * (atm_X + atm_h0) * 0.5f), 1.001f));
            }
            b.SetVector("_DiskGround", g);
        }
        else
        {
            b.SetVector("_DiskGround", Vector4.zero);
        }
        b.SetVector("_DiskAtm", new Vector4(red.r, red.g, red.b, 0f));

        //露出(中心天体と同じ。円盤は反射体なので planetBrightness を掛ける)
        float[] expArr = isStarHost ? diskExposure_star : diskExposure_planet;
        float exposure = (expArr != null && h < expArr.Length) ? expArr[h] : 1f;
        if (isGround)
        {
            //地上から見るとき: 中心天体が受ける光と地上の全光量の比で、ほかの天体と同じダイナミックレンジの露出にする(夜は明るく、昼は空と同程度)
            float ratio = fluxAllSurface > 0f ? (float)(groundPower / fluxAllSurface) : 100f;
            exposure = LogScaling(CalcDynamicRangeRatio(ratio)) * obs_exposureCor;
        }
        b.SetFloat("_DiskExposure", exposure * planetBrightness);

        b.SetFloat("_DiskVolumeAll", appDiameterDeg > diskVolumeDiameter ? 1f : 0f);
        b.SetFloat("_HostDistScale", isGround ? (float)(rad / groundUnit) : (float)(dist / distUnity));
        b.SetFloatArray("_BodyDist", diskBodyDist);
        b.SetFloat("_BodyCount", bodyCount);

        mr.SetPropertyBlock(b);
    }

    /// <summary>
    /// UpdateRenderQueue 用の、観測者から天体までの距離(スケール済みkm)。観測者のいる天体は -1(順位の対象外)。
    /// </summary>
    /// <param name="k">惑星 0〜(惑星数-1)、恒星はその後ろに続く通し番号</param>
    private double GetRenderDistance(int k)
    {
        int planetNum = name_planet.Length;
        if (k < planetNum) { return isLanded[k] ? -1 : distance_planet[k]; }
        return positionRelative_star[k - planetNum].magnitude;
    }

    /// <summary>
    /// 食の結果を入れる配列を、天体数に合わせて確保する(値は1:食なし)。
    /// </summary>
    private void EnsureOcclusionArrays()
    {
        if (occlusion_planet == null || occlusion_planet.Length != name_planet.Length)
        {
            occlusion_planet = new float[name_planet.Length];
            for (int i = 0; i < occlusion_planet.Length; i++) { occlusion_planet[i] = 1f; }
        }
        if (occlusion_star == null || occlusion_star.Length != name_star.Length)
        {
            occlusion_star = new float[name_star.Length];
            for (int i = 0; i < occlusion_star.Length; i++) { occlusion_star[i] = 1f; }
        }
    }

    /// <summary>
    /// 光点・光芒と回折スパイクの MaterialPropertyBlock と、遮蔽判定用の配列を確保する(エディタ上の OnValidate からも呼ばれるため、必要なときに作る)。
    /// </summary>
    private void EnsurePointBlocks()
    {
        pointBlock_planet = EnsureBlocks(pointBlock_planet, point_planet);
        pointBlock_star = EnsureBlocks(pointBlock_star, point_star);
        spikeBlock_planet = EnsureBlocks(spikeBlock_planet, spike_planet);
        spikeBlock_star = EnsureBlocks(spikeBlock_star, spike_star);

        if (spikeIntensity_planet == null || spikeIntensity_planet.Length != name_planet.Length)
        {
            spikeIntensity_planet = new float[name_planet.Length];
            spikeDir_planet = new Vector3[name_planet.Length];
        }
        if (spikeIntensity_star == null || spikeIntensity_star.Length != name_star.Length)
        {
            spikeIntensity_star = new float[name_star.Length];
            spikeDir_star = new Vector3[name_star.Length];
        }
    }

    /// <summary>
    /// 回折スパイクの発光中心(光度中心)の向き。天体の向きを、光源の方向へ角半径 × phaseDir.w だけ傾ける(シェーダーの中心のずらしと同じ)。
    /// </summary>
    /// <param name="viewPos">天球の中心から天体への位置(Unity座標)</param>
    /// <param name="phaseDir">xyz:天体から光源への向き w:光度中心のずれ(角半径に対する割合)</param>
    /// <param name="appDiameterDeg">視直径(度)</param>
    private Vector3 CalcPhotocenterDir(Vector3 viewPos, Vector4 phaseDir, float appDiameterDeg)
    {
        Vector3 dir = viewPos.normalized;
        Vector3 toLight = new Vector3(phaseDir.x, phaseDir.y, phaseDir.z);
        Vector3 side = toLight - Vector3.Dot(toLight, dir) * dir; //視線に垂直な成分(画面に投影した光源の向き)
        if (side.sqrMagnitude < 1e-10f) { return dir; }
        float tanHalf = Mathf.Tan(Mathf.Min(appDiameterDeg * 0.5f * Mathf.Deg2Rad, 1.4f));
        return (dir + side.normalized * tanHalf * phaseDir.w).normalized;
    }

    /// <summary>
    /// 回折スパイクの表示を決める。発光中心が手前の天体の円盤に重なっていれば描かない。
    /// 天体本体は _CameraDepthTexture に入らない(加算合成の透明物)ため、天体どうしの遮蔽はここで判定する。地表のオブジェクトによる遮蔽はシェーダーで判定する。
    /// すべての天体の位置が決まった後(UpdateStar の最後)に呼ぶ。
    /// </summary>
    private void UpdateSpikeOcclusion()
    {
        int total = GetSpreadTotal();
        for (int ka = 0; ka < total; ka++)
        {
            UpdateSpikeOcclusionSingle(ka);
        }
    }

    /// <summary>
    /// 天体 ka(現在の星系の惑星 → 恒星の通し番号)の回折スパイクが、手前の天体の円盤に隠れているかを判定して表示を切り替える。
    /// </summary>
    private void UpdateSpikeOcclusionSingle(int ka)
    {
        int planetNum = name_planet.Length;
        int planetCount = curPlanetEnd - curPlanetStart;
        int starBase = planetNum + curStarStart - planetCount;
        int total = planetCount + curStarEnd - curStarStart;
        int a = ka < planetCount ? curPlanetStart + ka : starBase + ka;
        bool isPlanet = a < planetNum;
        int idx = isPlanet ? a : a - planetNum;
        MeshRenderer spike = isPlanet ? GetRenderer(spike_planet, idx) : GetRenderer(spike_star, idx);
        if (spike == null) { return; }

        float intensity = isPlanet ? spikeIntensity_planet[idx] : spikeIntensity_star[idx];
        bool isVisible = intensity > 0f; //NaNは描かない側に倒す
        if (isVisible)
        {
            Vector3 dir = isPlanet ? spikeDir_planet[idx] : spikeDir_star[idx];
            double distA = GetRenderDistance(a);
            for (int kb = 0; kb < total; kb++)
            {
                if (kb == ka) { continue; }
                int b = kb < planetCount ? curPlanetStart + kb : starBase + kb;
                double distB = GetRenderDistance(b);
                if (distB < 0 || distB >= distA) { continue; } //手前の天体だけ
                bool isPlanetB = b < planetNum;
                int idxB = isPlanetB ? b : b - planetNum;
                Vector3 posB = isPlanetB ? view_position_planetUnity[idxB] : view_position_starUnity[idxB];
                float radB = (float)(isPlanetB ? appDiameter_planet[idxB] : appDiameter_star[idxB]) * 0.5f; //角半径(度)
                if (Vector3.Angle(dir, posB) < radB)
                {
                    isVisible = false;
                    break;
                }
            }
        }

        if (spike.enabled != isVisible)
        {
            spike.enabled = isVisible;
        }
    }

    //renderers と同じ長さの MaterialPropertyBlock 配列を返す(長さが合っていればそのまま)
    private MaterialPropertyBlock[] EnsureBlocks(MaterialPropertyBlock[] blocks, MeshRenderer[] renderers)
    {
        if (renderers == null) { return blocks; }
        if (blocks != null && blocks.Length == renderers.Length) { return blocks; }

        blocks = new MaterialPropertyBlock[renderers.Length];
        for (int i = 0; i < blocks.Length; i++) { blocks[i] = new MaterialPropertyBlock(); }
        return blocks;
    }

    //光点・光芒など、Importer で未設定のことがある Renderer に描画順の深度を渡す
    private void SetOrderedDepthIfExists(MeshRenderer mesh, MaterialPropertyBlock block, int rank)
    {
        if (mesh == null || block == null) { return; }
        SetOrderedDepth(mesh, block, rank);
    }

    //配列が未設定・範囲外なら null を返す(光点・光芒は Importer で未設定のことがある)
    private MeshRenderer GetRenderer(MeshRenderer[] renderers, int i)
    {
        return (renderers != null && i < renderers.Length) ? renderers[i] : null;
    }

    private MaterialPropertyBlock GetBlock(MaterialPropertyBlock[] blocks, int i)
    {
        return (blocks != null && i < blocks.Length) ? blocks[i] : null;
    }

    //配列が未設定・範囲外なら false を返す(再インポート前の古いデータでも動くようにする)
    private bool GetFlag(bool[] flags, int i)
    {
        return flags != null && i < flags.Length && flags[i];
    }

    /// <summary>
    /// 光点・光芒(point)と回折スパイク(spike)の色・明るさ・大きさを設定し、回折スパイクの強さを返す。
    /// 光点：大きさと明るさは等級に合わせて、限界等級(昼間は地上の全光量から下げる)で0、pointMagnBright で最大にする。
    ///       視直径が meshCullDiameter 以下では最大、meshCullDiameter × pointFadeRatio で0になり、その間はメッシュと重ねて切り替える。
    /// 光芒：光点が消えた視直径(meshCullDiameter × pointFadeRatio)から出始め、その glareFadeRatio 倍で最大になる。外縁は角半径 × (1 + glareSizeScale × 輝度係数)、強さも輝度係数に比例。
    ///       輝度係数は表面輝度の等級(glareMagnDim で0、glareMagnBright で1)に、全体輝度による抑制(光点より強い)を掛けたもの。
    /// 回折スパイク：表面輝度の等級(分解能 resolvingPower でクリップ)が spikeMagnThreshold より明るいとき、光点とは関係なく描く。
    ///       明るさと長さは表面輝度で決める(長さに上限のピクセル数)。太さは spikeWidthMin × (視直径 / 分解能)^spikeWidthExponent(視直径は分解能でクリップ)。
    ///       点広がり関数(PSF、observerPSF)も同じオブジェクトに描く。強さと大きさは点光源とみなしたときの相対輝度(等級)から決め、視直径は使わない。
    ///       表示/非表示は天体どうしの遮蔽と合わせて UpdateSpikeOcclusion で決める。
    /// </summary>
    /// <param name="appDiameterDeg">視直径(度)</param>
    /// <param name="appMagn">大気減光後の等級</param>
    /// <param name="phaseDir">xyz:天体から光源への向き(Unity座標) w:光度中心のずれ(角半径に対する割合)。恒星は0</param>
    /// <param name="isUsePSF">PSFを使うか(falseならPSFの計算もテクスチャの設定もしない。マテリアルもテクスチャを使わないバリアント)</param>
    private float UpdatePoint(MeshRenderer point, MaterialPropertyBlock pointBlock, MeshRenderer spike, MaterialPropertyBlock spikeBlock,
        float appDiameterDeg, double appMagn, Color col, Vector4 phaseDir, bool isUsePSF)
    {
        float diameterArcmin = appDiameterDeg * 60f;
        float angRad = appDiameterDeg * 0.5f * Mathf.Deg2Rad;
        float m = (float)appMagn;
        col *= obs_exposureCor; //観測者の順応の遅れ・測光・明順応限界による露出の補正(UpdateObserverAdapt)

        //視直径による光点のフェード(分角で比べる。1:最大 0:消える)
        float cull = Mathf.Max(meshCullDiameter, 0.01f);
        float fade = 1f - Mathf.InverseLerp(cull, cull * pointFadeRatio, diameterArcmin);

        //地上の全光量の等級(全体輝度。天空光を含む)。空が明るいほど小さい
        float illumFlux = GetIlluminanceFlux();
        bool isAllMagnValid = illumFlux > 0f;
        float allMagn = isAllMagnValid ? (float)CalcVisMagnitude(illumFlux) : 0f;

        if (point != null && pointBlock != null)
        {
            //光点。限界等級は、昼間は空が明るいので全体輝度の等級 + pointDaylightRange まで下げる
            float limit = pointMagnLimit;
            if (isAllMagnValid) { limit = Mathf.Min(limit, allMagn + pointDaylightRange); }
            float t = Mathf.InverseLerp(limit, pointMagnBright, m); //0:限界等級 1:最大
            float pointIntensity = (isUsePoint && fade > 0f && m < limit) ? pointBrightness * t * fade : 0f; //NaNは0に倒す

            //光芒の輝度係数。表面輝度の等級 = 等級 + 5 log10(視直径 / 太陽の視直径)
            float glareT = 0f;
            if (diameterArcmin > 0f)
            {
                float sbMagn = m + 5f * Mathf.Log10(diameterArcmin / SUN_DIAMETER_ARCMIN);
                glareT = Mathf.InverseLerp(glareMagnDim, glareMagnBright, sbMagn);
            }
            //全体輝度による抑制(光点より強い)。天体が全体輝度と同じ明るさで1、glareDaylightRange 等暗いと0
            if (isAllMagnValid)
            {
                glareT *= Mathf.Clamp01((allMagn + glareDaylightRange - m) / glareDaylightRange);
            }
            //光点が消えた視直径(meshCullDiameter × pointFadeRatio)から出始め、その glareFadeRatio 倍で最大になる
            float glareStart = cull * pointFadeRatio;
            float glareFade = Mathf.InverseLerp(glareStart, glareStart * glareFadeRatio, diameterArcmin);
            float glareIntensity = isUseGlare ? glareBrightness * glareT * glareFade : 0f;

            bool isPointVisible = pointIntensity > 0f || glareIntensity > 0f; //NaNは描かない側に倒す
            if (point.enabled != isPointVisible)
            {
                point.enabled = isPointVisible;
            }
            if (isPointVisible)
            {
                //BrightPoint は brightPointMagn から2等かけて強める
                float brightPoint = brightPointStrength * Mathf.Clamp01((brightPointMagn - m) * 0.5f);

                point.GetPropertyBlock(pointBlock);
                pointBlock.SetColor("_Color", col);
                pointBlock.SetFloat("_pointIntensity", pointIntensity);
                pointBlock.SetFloat("_pointSize", Mathf.Lerp(pointSizeMin, pointSizeMax, t));
                pointBlock.SetFloat("_brightPointStrength", brightPoint);
                pointBlock.SetFloat("_glareIntensity", glareIntensity);
                pointBlock.SetFloat("_glareAngularRadius", angRad * (1f + glareSizeScale * glareT));
                pointBlock.SetFloat("_bodyAngularRadius", angRad);
                pointBlock.SetVector("_phaseDir", phaseDir);
                point.SetPropertyBlock(pointBlock);
            }
        }

        float spikeIntensity = 0f;
        float psfIntensity = 0f;
        if (spike != null && spikeBlock != null && isUseSpike)
        {
            //回折スパイク。表面輝度の等級 = 等級 + 5 log10(視直径 / 太陽の視直径)。分解能より小さい天体は分解能の円盤に光が広がるとみなす
            float sourceArcmin = Mathf.Max(diameterArcmin, resolvingPower);
            float sbMagn = m + 5f * Mathf.Log10(sourceArcmin / SUN_DIAMETER_ARCMIN);
            float over = spikeMagnThreshold - sbMagn; //出始めより何等明るいか
            float spikeLength = 0f;
            if (over > 0f && spikeCount > 0) //光条0本(円形の瞳孔)は描かない
            {
                spikeIntensity = spikeBrightness * Mathf.Clamp01(over / spikeFadeMagn);
                spikeLength = Mathf.Min(spikeLengthMax, spikeLengthPerMagn * over);
            }

            //PSF。点光源とみなしたときの相対輝度(等級)から決め、視直径は使わない
            float psfOver = psfMagnThreshold - m; //出始めより何等明るいか
            float psfSize = 0f;
            if (isUsePSF && psfOver > 0f)
            {
                psfIntensity = psfBrightness * Mathf.Clamp01(psfOver / psfFadeMagn);
                psfSize = Mathf.Min(psfSizeMax, psfSizePerMagn * psfOver);
            }

            if (spikeIntensity > 0f || psfIntensity > 0f) //NaNは描かない側に倒す
            {
                spike.GetPropertyBlock(spikeBlock);
                spikeBlock.SetColor("_Color", col);
                spikeBlock.SetFloat("_spikeIntensity", spikeIntensity);
                spikeBlock.SetFloat("_spikeCount", spikeCount);
                spikeBlock.SetFloat("_spikeAngle", spikeAngle);
                spikeBlock.SetFloat("_spikeLength", spikeLength);
                //太さは分解能の大きさで spikeWidthMin、そこから視直径に応じて太くする(画面の解像度・視野角によらない)
                spikeBlock.SetFloat("_spikeWidth", spikeWidthMin * Mathf.Pow(sourceArcmin / Mathf.Max(resolvingPower, 0.01f), spikeWidthExponent));
                if (isUsePSF && observerPSF != null) { spikeBlock.SetTexture("_observerPSF", observerPSF); }
                spikeBlock.SetFloat("_psfIntensity", psfIntensity);
                spikeBlock.SetFloat("_psfSize", psfSize);
                spikeBlock.SetFloat("_bodyAngularRadius", angRad);
                spikeBlock.SetVector("_phaseDir", phaseDir);
                spikeBlock.SetFloat("_occlusionDepth", spikeOcclusionDepth);
                spike.SetPropertyBlock(spikeBlock);
            }
        }
        //スパイクの Renderer は回折スパイクかPSFのどちらかがあれば表示する(UpdateSpikeOcclusion で判定)
        return Mathf.Max(spikeIntensity, psfIntensity);
    }

    /// <summary>
    /// 視点から見た光源の円盤のうち、bodyIndex の遮蔽天体(occluderIndex_planet)に隠されずに見えている割合(0〜1)を返す。
    /// </summary>
    /// <param name="viewPos">視点(スケール済みkm)</param>
    /// <param name="lightPos">光源の位置</param>
    /// <param name="lightRad">光源の半径(スケール済みkm)</param>
    /// <param name="bodyIndex">遮蔽天体のリストを使う惑星番号(-1なら食なし)</param>
    private float CalcOcclusion(Vector3 viewPos, Vector3 lightPos, float lightRad, int bodyIndex)
    {
        if (bodyIndex < 0 || occluderIndex_planet == null || bodyIndex >= occluderIndex_planet.Length) { return 1f; }

        int[] occluders = occluderIndex_planet[bodyIndex];
        if (occluders == null) { return 1f; }

        float visible = 1f;
        for (int k = 0; k < occluders.Length; k++)
        {
            int o = occluders[k];
            if (o < 0 || o >= position_planet.Length) { continue; }

            //複数の遮蔽天体が同時に重なる場合は掛け合わせる(近似)
            visible *= CalcDiskVisibility(viewPos, lightPos, lightRad, position_planet[o], (float)rad_planet[o]);
        }
        return visible;
    }

    /// <summary>
    /// 視点から見た光源の円盤が、手前の天体の円盤に隠されずに見えている面積の割合(0〜1)を返す。
    /// 2つの円盤の角半径と離角から、重なった面積を求める(本影・半影・金環食を含む)。
    /// </summary>
    private float CalcDiskVisibility(Vector3 viewPos, Vector3 lightPos, float lightRad, Vector3 occPos, float occRad)
    {
        Vector3 toLight = lightPos - viewPos;
        Vector3 toOcc = occPos - viewPos;
        float distLight = toLight.magnitude;
        float distOcc = toOcc.magnitude;

        //遮蔽天体が光源より遠い、または視点が天体の中にある(判定できない)場合は隠れない
        if (distOcc >= distLight || distOcc <= occRad || distLight <= lightRad) { return 1f; }

        //角半径(rad)
        float rL = Mathf.Asin(lightRad / distLight);
        float rO = Mathf.Asin(occRad / distOcc);

        //離角(rad)。小さい角度でも精度が落ちないよう、外積と内積から求める
        Vector3 nL = toLight / distLight;
        Vector3 nO = toOcc / distOcc;
        float sep = Mathf.Atan2(Vector3.Cross(nL, nO).magnitude, Vector3.Dot(nL, nO));

        if (sep >= rL + rO) { return 1f; }

        float overlap;
        if (sep <= Mathf.Abs(rL - rO))
        {
            //片方の円盤がもう片方に収まっている(皆既・金環)
            float rMin = Mathf.Min(rL, rO);
            overlap = Mathf.PI * rMin * rMin;
        }
        else
        {
            //2つの円の重なり(レンズ形)の面積
            float rL2 = rL * rL;
            float rO2 = rO * rO;
            float sep2 = sep * sep;
            float angL = Mathf.Acos(Mathf.Clamp((sep2 + rL2 - rO2) / (2f * sep * rL), -1f, 1f));
            float angO = Mathf.Acos(Mathf.Clamp((sep2 + rO2 - rL2) / (2f * sep * rO), -1f, 1f));
            float tri = (-sep + rL + rO) * (sep + rL - rO) * (sep - rL + rO) * (sep + rL + rO);
            overlap = rL2 * angL + rO2 * angO - 0.5f * Mathf.Sqrt(Mathf.Max(tri, 0f));
        }

        return Mathf.Clamp01(1f - overlap / (Mathf.PI * rL * rL));
    }

    private Color[] starColorCache; //恒星の色(GetStarColor)。惑星×光源ごとに表を引かないよう、UpdatePlanetLightning の最初に恒星ごとに1回求める

    private void UpdatePlanetLightning()
    {
        EnsureOcclusionArrays();
        UpdateStarColorCache();

        EnsureTierArrays();
        for (int i = curPlanetStart; i < curPlanetEnd; i++)
        {
            //光点の段の天体はメッシュを描かない(視直径が meshCullDiameter 以下)ので、メッシュの光源を設定しない(フル更新に上げたときに設定する)
            if (bodyTier[i] != BODY_TIER_FULL) { continue; }
            UpdatePlanetLightningSingle(i);
        }

        

        //view_lightDir_planet[0] = position_star[parentBodyIdx[0]] - position_planet[0];
        //body_planet[0].

    }

    /// <summary>
    /// 惑星のテクスチャの座標(天体に固定した座標)を、メッシュのシェーダーに渡す(_BodyFrameX/Y/Z: ワールド → 天体に固定した座標の行。X の w = 1 で有効)。
    /// 空の地表(StEAtmosphere の GroundUV)と同じく、天体に固定した座標 = Ry(その天体のヨーイング) × Inverse(天球の回転) × ワールド なので、
    /// 宇宙から見た模様と、その天体に降りたときの地表の模様が一致する
    /// </summary>
    private void SetBodyFrame(int i)
    {
        if (mesh_planet_block == null || i >= mesh_planet_block.Length || mesh_planet_block[i] == null) { return; }
        MeshRenderer mr = mesh_planet[i];
        if (mr == null || !mr.enabled) { return; }

        float yaw = CalcYawing(i, GetBodyYawFallback(i));
        Quaternion toWorld = view_surfaceQUnity * Quaternion.Euler(0f, -yaw, 0f); //天体に固定した座標 → ワールド(行列の行はこれで各軸を写したもの)
        Vector3 rx = toWorld * Vector3.right;
        Vector3 ry = toWorld * Vector3.up;
        Vector3 rz = toWorld * Vector3.forward;

        MaterialPropertyBlock b = mesh_planet_block[i];
        mr.GetPropertyBlock(b);
        b.SetVector("_BodyFrameX", new Vector4(rx.x, rx.y, rx.z, 1f));
        b.SetVector("_BodyFrameY", new Vector4(ry.x, ry.y, ry.z, 0f));
        b.SetVector("_BodyFrameZ", new Vector4(rz.x, rz.y, rz.z, 0f));
        mr.SetPropertyBlock(b);
    }

    //自転周期 0 の天体のヨーイング。観測者の天体(ジャンプの目的地を含む)はスライダーの値、ジャンプの出発点は出発時の値(空の向きと揃える)、ほかは 0
    private float GetBodyYawFallback(int i)
    {
        if (isJumping && i == jump_from) { return jump_fromYaw; }
        if (i == obs_body_index || (isJumping && i == jump_to)) { return yawing; }
        return 0f;
    }

    //現在の星系の恒星の色を求めておく(星系を切り替えたときも呼ぶ)
    private void UpdateStarColorCache()
    {
        if (starColorCache == null || starColorCache.Length != name_star.Length)
        {
            starColorCache = new Color[name_star.Length];
        }
        for (int s = curStarStart; s < curStarEnd; s++)
        {
            starColorCache[s] = GetStarColor(s);
        }
    }

    //恒星の色(UpdatePlanetLightning の最初に求めたもの。まだなければその場で求める)
    private Color GetCachedStarColor(int s)
    {
        return (starColorCache != null && s < starColorCache.Length) ? starColorCache[s] : GetStarColor(s);
    }

    /// <summary>
    /// 惑星 i のメッシュの光源(方向・色・明るさ比)を求めて MaterialPropertyBlock に設定する。
    /// </summary>
    private void UpdatePlanetLightningSingle(int i)
    {
        int count = view_lightDir_planet[i].Length;
        double maxPower = 0;
        int brightest = 0;

        //光源ごとの方向・色・明るさ(恒星の光度/AU^2 を単位とする放射束)を求める
        for (int j = 0; j < count; j++)
        {
            int srcIdx = lightSourceIndex_planet[i][j];
            double power = 0;

            if (lightSourceType_planet[i][j] == (int)PlanetParentTypes.Star)
            {
                //恒星: 光度 / 距離^2
                view_lightDir_planet[i][j] = position_star[srcIdx] - position_planet[i];
                double distAU = view_lightDir_planet[i][j].magnitude / scaledAU;
                power = distAU > 0 ? lum[srcIdx] / (distAU * distAU) : 0;
                //食
                power *= CalcOcclusion(position_planet[i], position_star[srcIdx], (float)rad_star[srcIdx], i);
                lightSourceColor_planet[i][j] = GetCachedStarColor(srcIdx);
            }
            else
            {
                //惑星照: 光源惑星が受ける光 × アルベド(可視光) × (半径/距離)^2 × 位相
                int starIdx = GetRootStarIndex(srcIdx);
                Vector3 srcPos = position_planet[srcIdx];
                view_lightDir_planet[i][j] = srcPos - position_planet[i];

                double dist = view_lightDir_planet[i][j].magnitude; //rad_planetと同じスケール済みkm
                double starDistAU = (position_star[starIdx] - srcPos).magnitude / scaledAU;

                if (dist > 0 && starDistAU > 0)
                {
                    //光源惑星の中心での (→恒星)・(→この惑星)。(半径/距離)^2 × 位相は ObserverFactor に含まれる
                    float cosAlpha = Vector3.Dot((position_star[starIdx] - srcPos).normalized, (position_planet[i] - srcPos).normalized);
                    float obsFactor = ObserverFactor((float)(rad_planet[srcIdx] / dist), cosAlpha);
                    power = lum[starIdx] / (starDistAU * starDistAU) * albedoGeom[srcIdx] * obsFactor;
                    //光源惑星が食で暗くなっている分
                    power *= occlusion_planet[srcIdx];
                }

                //テクスチャ平均色(未設定なら白) × 照らしている恒星の色
                Color baseCol = lightBaseColor_planet[srcIdx];
                if (Mathf.Max(baseCol.r, Mathf.Max(baseCol.g, baseCol.b)) <= 0f) { baseCol = Color.white; }
                lightSourceColor_planet[i][j] = ColorScaling(baseCol * GetCachedStarColor(starIdx));
            }

            lightSourceRatio_planet[i][j] = (float)power;
            if (power > maxPower)
            {
                maxPower = power;
                brightest = j;
            }
        }

        //光源ごとの強さ: 明度 L* = 116 (Y / Yn)^(1/3) − 16 を 100 で割った値(第一光源(最も明るい光源)は 1)
        //Y:その光源の放射束、Yn:第一光源の放射束(どちらも観測者から見た位相は掛けない)
        //Y / Yn が小さい所は CIE の定義どおり直線(903.3 × Y / Yn)にして、0 へ連続につなぐ
        for (int j = 0; j < count; j++)
        {
            if (maxPower <= 0) { lightSourceRatio_planet[i][j] = 0f; continue; }
            if (j == brightest) { lightSourceRatio_planet[i][j] = 1f; continue; }
            float t = (float)(lightSourceRatio_planet[i][j] / maxPower);
            lightSourceRatio_planet[i][j] = Mathf.Min(CalcLightness(t) * 0.01f, 1f);
        }

        //Debug.Log("meshBlock: " + mesh_planet_block[i]);

        //ブロック取得
        mesh_planet[i].GetPropertyBlock(mesh_planet_block[i]);

        mesh_planet_block[i].SetFloat("_lightCount", count);
        for (int j = 0; j < MAX_LIGHT_SOURCE; j++)
        {
            if (j < count)
            {
                Vector3 d = view_lightDir_planet[i][j];
                Vector4 lv = view_surfaceQUnity * new Vector3(d.x, d.z, d.y);
                mesh_planet_block[i].SetVector(shaderProp_lightVector[j], lv);
                mesh_planet_block[i].SetColor(shaderProp_lightColor[j], lightSourceColor_planet[i][j]);
                //明度 L* / 100(第一光源の 1 が上限。UpdatePlanetLightningSingle で求めたもの)をそのまま渡す
                mesh_planet_block[i].SetFloat(shaderProp_lightIntensity[j], lightSourceRatio_planet[i][j]);
            }
            else
            {
                mesh_planet_block[i].SetFloat(shaderProp_lightIntensity[j], 0f);
            }
        }

        //単一光源のシェーダー(リング等)向けに、最も明るい光源の方向も従来の名前で渡す
        if (count > 0)
        {
            Vector3 bd = view_lightDir_planet[i][brightest];
            Vector4 blv = view_surfaceQUnity * new Vector3(bd.x, bd.z, bd.y);
            mesh_planet_block[i].SetVector("_lightVector", blv);
        }

        mesh_planet[i].SetPropertyBlock(mesh_planet_block[i]);

    }

    private void StarSystemMapUpdate()
    {

        Vector3 obsMarkerPos = (systemMap_Base.position - systemMap_obsMarker.position) * systemMap_scale;


        //フリーモードの座標はオーナーのマーカーで決め、他のプレイヤーは同期した値を使う
        if (isDebug && obs_body_index == -1 && !isJumping && IsSyncOwner())
        {
            obs_position = new Vector3(-obsMarkerPos.x, -obsMarkerPos.z, -obsMarkerPos.y);

        }
    }

    private int FindStarIndex(string name)
    {
        for (int i = 0; i < name_star.Length; i++)
        {
            if (name_star[i] == name)
            {
                return i;
            }
        }

        Debug.Log(name + "は見つかりませんでした");
        return -1;
    } 

    private void ExtractStar()
    {
        var star = FindStarIndex(targetStarName);

        if (star == -1)
        {
            ext_name_star = "---Nothing---";
            return;
        }

        ext_name_star = name_star[star];
        ext_body_star = body_star[star];
        ext_specClass = specClass[star];
        ext_mass_star = mass_star[star];
        ext_rad_star = rad_star[star];
        ext_teff_star = teff_star[star];
        ext_lum_star = lum[star];
        ext_lightObj_star = lightObj_star[star];
        ext_obsFlux_star = obsFlux_star[star];
        ext_obsFlux_star_vis = obsFlux_star_vis[star];
        ext_obsFlux_star_surface = obsFlux_star_surface[star];
        ext_height_star = height_star[star];
        ext_height_star_angle = height_star_angle[star];
        ext_appMagn_star = appMagn_star[star];
        ext_appDiameter_star = appDiameter_star[star];
    }

    /// <summary>
    /// 主星をたどり、惑星（衛星）が属する恒星のインデックスを返す。たどれない場合は0。
    /// </summary>
    /// <param name="planetIndex">惑星インデックス</param>
    private int GetRootStarIndex(int planetIndex)
    {
        int idx = planetIndex;

        //循環参照で無限ループしないよう、惑星数で打ち切る
        for (int n = 0; n <= name_planet.Length; n++)
        {
            if (parentType_planet[idx] == PlanetParentTypes.Star)
            {
                return parentIndex_planet[idx];
            }

            //共通重心: Importer が決めた光源の恒星(中の最も重い恒星か、親をたどった先の恒星)
            if (parentType_planet[idx] == PlanetParentTypes.BaryCenter)
            {
                int bary = parentIndex_planet[idx];
                if (rootStar_bary != null && bary >= 0 && bary < rootStar_bary.Length && rootStar_bary[bary] >= 0) { return rootStar_bary[bary]; }
                break;
            }

            if (parentType_planet[idx] != PlanetParentTypes.Planet)
            {
                break;
            }

            idx = parentIndex_planet[idx];
        }

        //たどれないときは、その惑星の星系の最初の恒星
        if (system_planet != null && starStart_sys != null && planetIndex < system_planet.Length) { return starStart_sys[system_planet[planetIndex]]; }
        return 0;
    }

    private int FindPlanetIndex(string name)
    {
        for (int i = 0; i < name_planet.Length; i++)
        {
            if (name_planet[i] == name)
            {
                return i;
            }
        }

        Debug.Log(name + "は見つかりませんでした");
        return -1;
    }

    private void ExtractPlanet()
    {
        var planet = FindPlanetIndex(targetPlanetName);

        if (planet == -1)
        {
            ext_name_planet = "---Nothing---";
            return;
        }

        ext_name_planet = name_planet[planet];
        ext_body_planet = body_planet[planet];

        ext_parentBodyIdx = parentIndex_planet[planet];
        ext_semiMajorAxis_planet = semiMajorAxis_planet[planet];
        ext_eccentricity_planet = eccentricity_planet[planet];
        ext_inclination_planet = inclination_planet[planet];
        ext_argOfPeri_planet = argOfPeri_planet[planet];
        ext_orbitalPeriod_planet = orbitalPeriod_planet != null && planet < orbitalPeriod_planet.Length ? orbitalPeriod_planet[planet] / DAY2SEC : 0;

        ext_position_planet = position_planet[planet];
        ext_position_planetUnity = view_position_planetUnity[planet];
        ext_velocity_planet = velocity_planet[planet];
        ext_distance_planet = distance_planet[planet];
        ext_meanAnomaly_planet = meanAnomaly_planet[planet];

        ext_mass_planet = mass_planet[planet];
        ext_rad_planet = rad_planet[planet];
        ext_teff_planet = teff_planet[planet];
        ext_albedoBond = albedoBond[planet];
        ext_flux = flux_planet[planet];

        ext_isUseLight = isUseLight[planet];
        ext_appDiameter_planet = appDiameter_planet[planet];
        ext_lightObj_planet = lightObj_planet[planet];
        ext_albedoGeom = albedoGeom[planet];
        ext_flux_planet_obs = flux_planet_obs[planet];
        ext_appMagn_planet = appMagn_planet[planet];
    }

    //CIE の明度 L*(0〜100)。t = Y / Yn。t ≤ (6/29)^3 は直線(903.3 t)で、それより上は 116 t^(1/3) − 16
    private float CalcLightness(float t)
    {
        if (!(t > 0f)) { return 0f; } //負・NaN は 0
        if (t <= 0.008856452f) { return 903.2963f * t; }
        return 116f * Mathf.Pow(t, 1f / 3f) - 16f;
    }

    //ランベルト球の位相関数(位相角 a ラジアン。0 で 1、π で 0)
    private float PhaseLambert(float a)
    {
        return (Mathf.Sin(a) + (Mathf.PI - a) * Mathf.Cos(a)) / Mathf.PI;
    }

    /// <summary>
    /// 有限の距離から見た、照らされた面の見え方(視直径が大きいときも破綻しない近似)。遠方の極限で PhaseLambert(位相角)、満ちていると 1。
    /// </summary>
    /// <param name="sinRho">天体の半径 / 観測者から天体の中心までの距離</param>
    /// <param name="cosAlpha">天体の中心での (→恒星)・(→観測者)</param>
    private float ObserverPhase(float sinRho, float cosAlpha)
    {
        float s = Mathf.Clamp01(sinRho);
        float w = Mathf.Max(1f - s, 1e-4f);
        if (cosAlpha >= w) { return cosAlpha; }
        if (cosAlpha >= 0f) { return w * PhaseLambert(Mathf.Acos(cosAlpha / w)); }

        //位相角 90° より先: acos(cosα / w) のままだと acos(−w) で 0 になり、見える面に光が当たる限界 π − ρ より早く消える
        //(視直径 68.5° で 116°、実際は 146°)。角度 β を、90° で π/2(上の式と値・傾き 1/w が連続)から π − ρ で π になるよう 3 次の Hermite で張り替える
        float alpha = Mathf.Acos(Mathf.Max(cosAlpha, -1f));
        float span = Mathf.PI * 0.5f - Mathf.Asin(s); //π − ρ − π/2
        if (span <= 1e-4f || alpha >= Mathf.PI * 0.5f + span) { return 0f; }
        float t = (alpha - Mathf.PI * 0.5f) / span;
        float m0 = Mathf.Min(span / w, Mathf.PI * 1.25f); //始点の傾き。大きすぎると β が π を超えて戻るので抑える(単調になる範囲)
        float m1 = span; //終点の傾き
        float t2 = t * t;
        float t3 = t2 * t;
        float beta = Mathf.PI * 0.5f * (2f * t3 - 3f * t2 + 1f) + Mathf.PI * (-2f * t3 + 3f * t2)
            + m0 * (t3 - 2f * t2 + t) + m1 * (t3 - t2);
        return w * PhaseLambert(Mathf.Min(beta, Mathf.PI));
    }

    //sinRho の補正係数 g(遠方の極限で 2/3 = ランベルト球の幾何アルベド / アルベド)
    private float ObserverGeomFactor(float sinRho)
    {
        float s = sinRho;
        return 2f / 3f + s * (0.5f + s * (-2f / 15f - s / 30f));
    }

    /// <summary>
    /// 観測者正面の照度の係数。× アルベド × 天体が受ける照度 で観測者正面の照度になる。= sinRho^2 × g × ObserverPhase
    /// </summary>
    private float ObserverFactor(float sinRho, float cosAlpha)
    {
        float s = Mathf.Clamp01(sinRho);
        return s * s * ObserverGeomFactor(s) * ObserverPhase(s, cosAlpha);
    }

    //惑星の見かけの明るさを計算する
    private double CalcPlanetObsFlux(double rad, double pFlux, double dist, double phaseAngle)
    {
        return phaseAngle * pFlux * ( (rad / dist) * (rad / dist) );
    }

    //明るさを等級スケールに変換する
    private double CalcVisMagnitude(double fluxObs)
    {
        var sunMagnitude = -26.74;
        return sunMagnitude + -Math.Log(fluxObs, 2.5);
    }

    private double CalcAirMass(double hSin, double appDiameter, bool isSimpleMethod)
    {
        double am = 0;
        float r = (float)700;
        float c = (float)hSin;
        if (jump_isSpace) { return 0; } //ジャンプ中で大気の外
        if (!isSimpleMethod)
        {
            am = Mathf.Sqrt(r * r * c * c + 2.0f * r + 1.0f) - r * c;
            //am = 1 / (hSin + 0.025 * Mathf.Exp(-11.0f * (float)hSin));
        }
        else
        {
            //am = 1.0 / hSin + Mathf.Sqrt();
        }

        //Debug.Log("am" + am);

        return am * atmOpacity;
    }

    //---- StEAtmosphere と同じ大気での光路長(太陽側の透過率) ----
    //大気のシェーダー(sky/StEAtmosphereCommon.cginc)の ChapmanColumn / SpherePathRange / ShellPathRange / LayerTau と同じ式。変えるときは両方揃える
    private const int ABSORB_SUBSHELL = 4; //シェーダーの #define ABSORB_SUBSHELL と揃える
    private const float ATM_MAX_EXPONENT = 80f; //シェーダーの MAX_EXPONENT と揃える
    private const float ATM_MIN_SHELL_THICKNESS = 1e-3f; //km。シェーダーの MIN_SHELL_THICKNESS と揃える
    private bool atm_isValid; //StEAtmosphere の値を読めたか(false なら従来の CalcAirMass を使う)
    private float atm_X, atm_H, atm_h0; //惑星半径 / H、スケールハイト(km)、観測者の高さ / H
    private float atm_colZenith, atm_colHorizon; //観測者から天頂・水平方向の空気の量(ChapmanColumn。UpdateAtmParams で求める)
    //固体表面のない天体：atm_X・atm_tauZ・atm_h0 は見えない底を基準にした値(底の深さ atm_floorH だけずらす)
    private float atm_Xref; //基準面(高度0)の半径 / H。吸収層の高さの基準
    private float atm_floorH; //基準面から底までの深さ / H(固体表面なら0)

    //基準面(StarSystemAsset.ReferenceSurface と値を揃える)
    public const int REF_SURFACE_SOLID = 0; //固体表面(地表を描く)
    public const int REF_SURFACE_PRESSURE = 1; //気圧 1 bar(地表を描かず、高度0より下にも大気が続く)
    public const int REF_SURFACE_OPTICAL_DEPTH = 2; //光学的厚さ τ = 2/3(同上。天頂の光学的厚さ × 密度を輝度の重みの平均で 2/3 にする)
    private const float REF_OPTICAL_DEPTH = 2f / 3f;
    private const float ATM_FLOOR_TAU = 20f; //底の深さ：最も薄い色でも鉛直の光学的厚さがこの値になる所(シェーダーの STE_FLOOR_TAU と揃える)
    private const float ATM_FLOOR_MAX_H = 30f; //底の深さの上限(/H。シェーダーの STE_FLOOR_MAX_H と揃える)
    private int obs_refSurface = REF_SURFACE_SOLID; //観測者のいる天体の基準面(ApplyObsGround が設定。フリーモードでは直前の値)
    private Vector3 atm_tauZ; //海抜0から天頂方向の光学的厚さ(RGB)

    /// <summary>
    /// 空のマテリアル(StEAtmosphere)から大気のパラメータを読み、観測者の高さを求める。
    /// 観測者の高さはシェーダーと同じく、天球(プレイヤーの頭)の y と _SeaLevelY・_AltitudeScale から求める
    /// </summary>
    private void UpdateAtmParams()
    {
        atm_isValid = false;
        if (!isUseStEAtmosphere) { return; }
        Material sky = RenderSettings.skybox;
        if (sky == null) { return; }

        //Importer で取り込んだ値があればそれを使う(空のマテリアルにも UpdateStEAtmosphere で同じ値を渡す)
        atm_H = Mathf.Max(isAtmImported ? atmScaleHeight : sky.GetFloat("_ScaleHeight"), 1e-3f);
        atm_X = Mathf.Max(isAtmImported ? atmPlanetRadius : sky.GetFloat("_PlanetRadius"), 1f) / atm_H;
        Vector4 tz = isAtmImported
            ? new Vector4(atmZenithOpticalDepth.x, atmZenithOpticalDepth.y, atmZenithOpticalDepth.z, 0f)
            : sky.GetVector("_ZenithOpticalDepth");
        atm_tauZ = new Vector3(Mathf.Max(tz.x, 1e-6f), Mathf.Max(tz.y, 1e-6f), Mathf.Max(tz.z, 1e-6f));
        atm_Xref = atm_X;

        //固体表面のない天体(基準面が気圧・光学的厚さ)：基準面の下にも大気を続け、見えない底まで大気の座標をずらす
        //(シェーダーの StE_AtmReference・StE_AtmBasics と同じ式。固体表面なら底の深さは0で従来どおり)
        atm_floorH = 0f;
        if (obs_refSurface != REF_SURFACE_SOLID)
        {
            float density = Mathf.Max(atmOpacity, 0f);
            //光学的厚さの基準面：輝度の重みの平均 × 密度が τ = 2/3 になるよう拡大縮小する(色の比は保つ)
            if (obs_refSurface == REF_SURFACE_OPTICAL_DEPTH)
            {
                float y = (0.2126f * atm_tauZ.x + 0.7152f * atm_tauZ.y + 0.0722f * atm_tauZ.z) * density;
                atm_tauZ *= REF_OPTICAL_DEPTH / Mathf.Max(y, 1e-6f);
            }
            //底：最も薄い色でも鉛直の光学的厚さが ATM_FLOOR_TAU になる深さ(/H)
            float minTau = Mathf.Min(atm_tauZ.x, Mathf.Min(atm_tauZ.y, atm_tauZ.z)) * density;
            atm_floorH = Mathf.Clamp(Mathf.Log(ATM_FLOOR_TAU / Mathf.Max(minTau, 1e-6f)), 0f, Mathf.Min(ATM_FLOOR_MAX_H, 0.5f * atm_Xref));
            atm_X = atm_Xref - atm_floorH;
            atm_tauZ *= Mathf.Exp(atm_floorH);
        }

        //観測者の高さ(/H、底から)。固体表面なら海抜0より下は海抜0、それ以外は底まで下がれる
        atm_h0 = CalcSkyObserverH0(sky, GetSkyObserverY(sky));

        //観測者から天頂・水平方向の空気の量(光源によらないので、ここで1回だけ求める。EstimateSkyLuminance・EstimateLayerScatter が使う)
        atm_colZenith = ChapmanColumn(atm_X, atm_h0, 1f);
        atm_colHorizon = ChapmanColumn(atm_X, atm_h0, 0f);
        atm_isValid = true;
    }

    //erfcx(y) = e^(y²) erfc(y) の有理近似(y ≥ 0。相対誤差 0.06% 以下)。StEAtmosphereCommon.cginc の StE_Erfcx と係数を揃える
    private float Erfcx(float y)
    {
        return (1f + y * (1.2206704f + y * 0.5619321f)) / (1f + y * (2.3612200f + y * (2.1489556f + y * 0.9959987f)));
    }

    //半径 x(/H)の点から cosChi ≥ 0 の向きの空気の量(その点の密度 × H を1とした値)。Chapman 関数 √(πx/2)・erfcx(√(x/2)・cosχ)
    private float ChapmanUp(float x, float cosChi)
    {
        float s = Mathf.Sqrt(x);
        return 1.2533141f * s * Erfcx(0.70710678f * s * cosChi);
    }

    //高さ h から天頂角 χ の向きに大気の外までの空気の柱の量(海抜0の密度 × H を1とした値。Chapman 関数の erfcx による近似)。X・h は H 単位
    //シェーダーの ChapmanColumn と同じ式
    private float ChapmanColumn(float X, float h, float cosChi)
    {
        if (cosChi >= 0f) { return ChapmanUp(X + h, cosChi) * Mathf.Exp(-h); }

        //経路の最も低い点の半径。シェーダーと違い X で止めない:
        //CalcStETransmittance は観測者から地平線の下の太陽への「惑星を通り抜ける経路」の大きな値(x0 < X)で光を遮るため
        //(シェーダーは地平線の下の光をすべて影の境目の高さから求めるので、x0 は理論上 X 以上で、丸め誤差対策に X で止めている)
        float x0 = Mathf.Sqrt(Mathf.Clamp01(1f - cosChi * cosChi)) * (X + h);
        return 2.5066283f * Mathf.Sqrt(x0) * Mathf.Exp(Mathf.Min(X - x0, ATM_MAX_EXPONENT)) - ChapmanUp(X + h, -cosChi) * Mathf.Exp(-h); //2√(π x0 / 2)
    }

    //半径 R の球の内側を、レイ(中心からの距離 r0、鉛直方向との内積 mu)が t∈[0, ∞) に通る長さ(H単位)。r0² - R² は (r0 - R)(r0 + R) で計算する
    private float SpherePath(float r0, float mu, float R)
    {
        float b = r0 * mu;
        float D = b * b - (r0 - R) * (r0 + R);
        if (D <= 0f) { return 0f; }
        float s = Mathf.Sqrt(D);
        return Mathf.Max(0f, (-b + s) - Mathf.Max(-b - s, 0f));
    }

    //吸収層1つを通る長さ / 殻の厚さ(入れ子の殻の合計。シェーダーの LayerTau の τ を除いた部分)
    private float LayerPathRatio(float r1, float r2, float soft1, float soft2, float r0, float mu)
    {
        float path = 0f;
        for (int k = 0; k < ABSORB_SUBSHELL; k++)
        {
            float f = (k + 0.5f) / ABSORB_SUBSHELL;
            path += Mathf.Max(SpherePath(r0, mu, r2 - soft2 * f) - SpherePath(r0, mu, r1 + soft1 * f), 0f); //桁落ちで負にならないように(シェーダーの ShellPathRange と揃える)
        }
        float sumThick = ABSORB_SUBSHELL * ((r2 - r1) - 0.5f * (soft1 + soft2));
        return path / Mathf.Max(sumThick, 1e-6f);
    }

    /// <summary>
    /// 霧(指数フォグ)の密度(Unity の長さ 1 あたり)。透過率 e^(−密度 × 距離) が大気と同じになるよう、平均自由行程 ℓ = 1 / β から求める。
    /// β(km⁻¹)は観測者の高さでの消散係数 = 大気(天頂の光学的厚さ × 密度 × e^(−h0) / H) + 観測者のいる吸収層の局所の密度
    /// (LayerPathRatio と同じ入れ子の殻。τ は透過率と同じ layer_tau)。RGB は輝度の重みで平均する。
    /// StEAtmosphere を使わない・値を読めないときは従来の atmHaze
    /// </summary>
    private float CalcFogDensity()
    {
        if (jump_isSpace) { return 0f; } //ジャンプ中で大気の外
        if (!isUseFogMeanFreePath || !atm_isValid) { return 0.01f * atmHaze; }
        float density = Mathf.Max(atmOpacity, 0f);

        //大気(指数分布)。atm_tauZ・atm_h0 は見えない底を基準にした値なので、そのまま観測者の高さの密度になる
        Vector3 beta = atm_tauZ * (density * Mathf.Exp(-Mathf.Min(atm_h0, ATM_MAX_EXPONENT)) / atm_H);

        //吸収層：観測者の半径を含む殻の数 / 殻の厚さの合計 × τ(H 単位 → km)
        float rObs = atm_X + atm_h0;
        int n = GetAbsorbLayerCount();
        for (int j = 0; j < n; j++)
        {
            GetLayerGeom(j);
            int inside = 0;
            for (int k = 0; k < ABSORB_SUBSHELL; k++)
            {
                float f = (k + 0.5f) / ABSORB_SUBSHELL;
                if (rObs > layer_r1 + layer_soft1 * f && rObs < layer_r2 - layer_soft2 * f) { inside++; }
            }
            if (inside == 0) { continue; }
            float sumThick = ABSORB_SUBSHELL * ((layer_r2 - layer_r1) - 0.5f * (layer_soft1 + layer_soft2));
            beta += layer_tau * (density * inside / (Mathf.Max(sumThick, 1e-6f) * atm_H));
        }

        float betaY = 0.2126f * beta.x + 0.7152f * beta.y + 0.0722f * beta.z; //km⁻¹
        fogMeanFreePath = betaY > 0f ? 1f / betaY : 0f;

        //Unity の長さ 1 を km に換算する(0 なら高度と同じ _AltitudeScale)
        float metersPerUnit = fogDistanceScale;
        if (!(metersPerUnit > 0f))
        {
            Material sky = RenderSettings.skybox;
            metersPerUnit = sky != null ? sky.GetFloat("_AltitudeScale") : 1f;
        }
        float fog = betaY * Mathf.Max(metersPerUnit, 0f) * 0.001f;
        return fog > 0f ? fog : 0f; //NaN は 0
    }

    //使う吸収層の数(ApplyAbsorbLayers と同じ)
    private int GetAbsorbLayerCount()
    {
        if (absorbBottom_layer == null || absorbTop_layer == null || absorbTau_layer == null) { return 0; }
        return Mathf.Min(Mathf.Min(absorbBottom_layer.Length, absorbTop_layer.Length), Mathf.Min(absorbTau_layer.Length, MAX_ABSORB_LAYER));
    }

    /// <summary>
    /// 大気上端から観測者までの光の透過率(RGB)。空のシェーダーの太陽側の計算を、代表点を観測者として行ったもの
    /// 光学的厚さ = _ZenithOpticalDepth × atmOpacity × Chapman(観測者の高さ, 光源の天頂角) + Σ吸収層の τ × atmOpacity × 通る長さ / 厚さ
    /// (吸収層は、影の境目の高さ(影に入らなければ観測者)から光源方向に通る長さ。シェーダーと同じ)
    /// </summary>
    private Vector3 CalcStETransmittance(float cosSun)
    {
        if (jump_isSpace) { return Vector3.one; } //ジャンプ中で大気の外
        float density = Mathf.Max(atmOpacity, 0f);
        Vector3 tau = atm_tauZ * (density * ChapmanColumn(atm_X, atm_h0, cosSun));

        //吸収層は影の境目の高さ(影に入らなければ観測者)から光源方向に通る長さ(シェーダーと同じ。光源の高度に対して連続)
        float hs = atm_h0;
        if (cosSun < 0f)
        {
            float sinChi = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
            hs = Mathf.Max(atm_h0, atm_X / Mathf.Max(sinChi, 1e-4f) - atm_X);
        }
        float rLit = atm_X + hs;

        tau += CalcLayersSunTau(rLit, cosSun, density);

        return new Vector3(
            Mathf.Exp(-Mathf.Min(tau.x, ATM_MAX_EXPONENT)),
            Mathf.Exp(-Mathf.Min(tau.y, ATM_MAX_EXPONENT)),
            Mathf.Exp(-Mathf.Min(tau.z, ATM_MAX_EXPONENT)));
    }

    //吸収層 j の形(シェーダーの GetAbsorbLayer と同じクランプ。H 単位)。layer_r1 / layer_r2 / layer_soft1 / layer_soft2 / layer_tau に入れる
    //layer_tau は透過率に使う τ。消散層の散乱(isUseLayerScatter)が ON なら τ' = (1 - ω g) τ(シェーダーと同じ)
    private float layer_r1, layer_r2, layer_soft1, layer_soft2;
    private Vector3 layer_tau;
    private void GetLayerGeom(int j)
    {
        //高さは基準面(atm_Xref)から。固体表面の天体では地表(= 基準面)、それ以外は見えない底(atm_X)より下に出ない
        //(シェーダーの GetAbsorbLayer と同じ)
        float floorKm = atm_floorH * atm_H;
        float bottom = Mathf.Max(absorbBottom_layer[j], -floorKm);
        float top = Mathf.Max(absorbTop_layer[j], bottom + ATM_MIN_SHELL_THICKNESS);
        float halfThick = 0.5f * (top - bottom);
        float softBottom = (absorbSoftBottom_layer != null && j < absorbSoftBottom_layer.Length) ? absorbSoftBottom_layer[j] : 0f;
        float softTop = (absorbSoftTop_layer != null && j < absorbSoftTop_layer.Length) ? absorbSoftTop_layer[j] : 0f;
        layer_r1 = atm_Xref + bottom / atm_H;
        layer_r2 = atm_Xref + top / atm_H;
        layer_soft1 = Mathf.Clamp(softBottom, 0f, halfThick) / atm_H;
        layer_soft2 = Mathf.Clamp(softTop, 0f, halfThick) / atm_H;
        Vector3 lt = absorbTau_layer[j];
        layer_tau = new Vector3(Mathf.Max(lt.x, 0f), Mathf.Max(lt.y, 0f), Mathf.Max(lt.z, 0f));

        if (isUseLayerScatter)
        {
            Vector3 albedo = GetLayerAlbedo(j);
            float g = GetLayerG(j);
            layer_tau = new Vector3(
                layer_tau.x * Mathf.Clamp01(1f - albedo.x * g),
                layer_tau.y * Mathf.Clamp01(1f - albedo.y * g),
                layer_tau.z * Mathf.Clamp01(1f - albedo.z * g));
        }
    }

    //吸収層 j の単一散乱アルベド ω(0〜1。足りない番号は0)と非対称係数 g(足りない番号は0)。シェーダーの GetAbsorbScatter と同じクランプ
    private Vector3 GetLayerAlbedo(int j)
    {
        if (absorbAlbedo_layer == null || j >= absorbAlbedo_layer.Length) { return Vector3.zero; }
        Vector3 a = absorbAlbedo_layer[j];
        return new Vector3(Mathf.Clamp01(a.x), Mathf.Clamp01(a.y), Mathf.Clamp01(a.z));
    }

    private float GetLayerG(int j)
    {
        if (absorbG_layer == null || j >= absorbG_layer.Length) { return 0f; }
        return Mathf.Clamp(absorbG_layer[j], -0.99f, 0.99f);
    }

    //全層を、半径 r0(H 単位)の点から鉛直方向との内積 mu の向きに大気の外まで通る τ の合計(× density)
    private Vector3 CalcLayersSunTau(float r0, float mu, float density)
    {
        Vector3 tau = Vector3.zero;
        int n = GetAbsorbLayerCount();
        for (int j = 0; j < n; j++)
        {
            GetLayerGeom(j);
            tau += layer_tau * (LayerPathRatio(layer_r1, layer_r2, layer_soft1, layer_soft2, r0, mu) * density);
        }
        return tau;
    }

    /// <summary>
    /// 消散層自身の散乱光の見積もり(天頂方向だけ。光源1つ、大気上端の放射束を1とする。輝度の重みの平均)。順応量の見積もり(EstimateSkyLuminance)に足す。
    /// シェーダーの LayerScatterRadiance を簡略化したもの:層ごとに ω × (1 - e^(-天頂方向に層を通る τ')) × 手前の大気の透過率 × HG(g) × 太陽側の透過率 × 影 × atmLayerScatterBrightness
    /// 代表点は層の中央の高さ(観測者が層より上なら天頂方向に層を通らないので0)。手前のほかの層は省く
    /// </summary>
    private float EstimateLayerScatter(float cosSun, float density)
    {
        if (!isUseLayerScatter) { return 0f; }
        int n = GetAbsorbLayerCount();
        float rObs = atm_X + atm_h0;
        float sum = 0f;
        for (int j = 0; j < n; j++)
        {
            Vector3 albedo = GetLayerAlbedo(j);
            if (albedo.x + albedo.y + albedo.z <= 0f) { continue; }
            GetLayerGeom(j);

            float ratioV = LayerPathRatio(layer_r1, layer_r2, layer_soft1, layer_soft2, rObs, 1f);
            if (ratioV <= 0f) { continue; }
            Vector3 tauV = layer_tau * (ratioV * density); //layer_tau は下の CalcLayersSunTau で書き換わるので、先に求める

            float hMid = Mathf.Max(atm_h0, 0.5f * (layer_r1 + layer_r2) - atm_X);
            float frontCol = Mathf.Max(atm_colZenith - ChapmanColumn(atm_X, hMid, 1f), 0f);

            float hs = hMid;
            if (cosSun < 0f)
            {
                float sinChi = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
                hs = Mathf.Max(hMid, atm_X / Mathf.Max(sinChi, 1e-4f) - atm_X);
            }
            float lit = Mathf.Exp(-Mathf.Min(hs - hMid, ATM_MAX_EXPONENT));
            Vector3 sunTau = atm_tauZ * (density * ChapmanColumn(atm_X, hs, cosSun)) + CalcLayersSunTau(atm_X + hs, cosSun, density);
            Vector3 frontTau = atm_tauZ * (density * frontCol);

            float g = GetLayerG(j);
            float phase = (1f - g * g) / Mathf.Pow(Mathf.Max(1f + g * g - 2f * g * cosSun, 1e-4f), 1.5f);

            Vector3 c = new Vector3(
                albedo.x * (1f - Mathf.Exp(-Mathf.Min(tauV.x, ATM_MAX_EXPONENT))) * Mathf.Exp(-Mathf.Min(frontTau.x + sunTau.x, ATM_MAX_EXPONENT)),
                albedo.y * (1f - Mathf.Exp(-Mathf.Min(tauV.y, ATM_MAX_EXPONENT))) * Mathf.Exp(-Mathf.Min(frontTau.y + sunTau.y, ATM_MAX_EXPONENT)),
                albedo.z * (1f - Mathf.Exp(-Mathf.Min(tauV.z, ATM_MAX_EXPONENT))) * Mathf.Exp(-Mathf.Min(frontTau.z + sunTau.z, ATM_MAX_EXPONENT)));
            sum += TransmittanceLuminance(c) * phase * lit;
        }
        return sum * atmLayerScatterBrightness;
    }

    //透過率(RGB)の可視光での平均(輝度の重み)
    private float TransmittanceLuminance(Vector3 t)
    {
        return 0.2126f * t.x + 0.7152f * t.y + 0.0722f * t.z;
    }

    /// <summary>
    /// 大気による光の色の変化(赤化)。StEAtmosphere の値を読めたら透過率から、読めなければ従来の GetReyleighColor から求める。
    /// 明るさの変化はフラックス側で扱うので、色は最大の成分で割ってから従来と同じく NormalizeRGB で正規化する
    /// </summary>
    private Color GetAtmReddening(float airmass, Vector3 trans)
    {
        if (!atm_isValid) { return GetReyleighColor(airmass, 0.35f); }
        return NormalizeRGB(ColorScaling(new Color(trans.x, trans.y, trans.z, 1f)));
    }

    //大気の外からのフラックスを地上のフラックスに変換する(StEAtmosphere の値を読めたら透過率、読めなければ従来の光学的厚さ 0.15)
    private float CalcSurfaceFlux(double flux, double airmass, Vector3 trans)
    {
        if (!atm_isValid) { return (float)CalcFluxWithAirMass(flux, airmass, 0.15); }
        return Mathf.Clamp((float)flux * TransmittanceLuminance(trans), 0f, (float)flux);
    }

    //天体高度を地表照度に変換
    private double CalcFluxWithAirMass(double flux, double airmass, double optThick)
    {
        var am = airmass;

        return Mathf.Clamp((float)flux * Mathf.Exp((float)-optThick * (float)am), 0, (float)flux);
    }

    private float CalcExposureness(double height, double diameter, double horizonHeight)
    {
        //視直径0(半径0)で0除算にならないよう下限を付ける
        //地平線(horizonHeight 度。観測者が高いほど下がる)より上に出ている割合
        return Mathf.Clamp01((float)(height - horizonHeight) / Mathf.Max((float)diameter, MIN_DIAMETER_DEG) + 0.5f);
    }

    //寄与度 r を dynamicRange で強調した値(0〜100)。r=0 で dynamicRange>0 のとき 0×∞ でNaNになるのを避ける
    private float CalcDynamicRangeRatio(float r)
    {
        if (!(r > 0f)) { return 0f; }
        return Mathf.Clamp(r * Mathf.Pow(r, r - dynamicRange), 0, 100);
    }

    //NaN・無限大なら0にする(1つの光源の異常値が合計を通して全光源に広がるのを防ぐ安全弁)
    //NaN・無限大は v - v が0にならないことで判定する(float.IsNaN の Udon 対応を避ける)
    private float SanitizeFlux(float v, int lightIdx, string label)
    {
        if (v - v == 0f) { return v; }

        if (!debug_isWarnedInvalidFlux)
        {
            debug_isWarnedInvalidFlux = true; //毎回出すとログが溢れるので最初の1回だけ
            Debug.LogWarning("StE_Light: " + label + " が異常値(" + v + ")のため0にしました。ライト: " + L_lightObj[lightIdx].name);
        }
        return 0f;
    }

    //フラックスを表面輝度に換算する(視直径の2乗で割る)。radとdistは同じ単位
    //1AUから見た太陽と同じ視直径のときに元のフラックスと一致する
    private float CalcSurfaceBrightness(double flux, double rad, double dist)
    {
        if (rad <= 0) { return MIN_F; }
        double r = RAD_SUN_AU * dist / rad;
        return (float)(flux * r * r);
    }

    private float LogScaling(float value)
    {
        var scaledLog = Mathf.Log10((float)value);

        if (scaledLog > 0)
        {
            return 1 * Mathf.Abs(scaledLog + 1);
        }
        else
        {
            return 1 / Mathf.Abs(scaledLog - 1);
        }
    }







    //-------------------------------
    //Light Module
    [Space(100)]

    private const float LX = 218340.61f; //可視光フラックス1が何ルクスに相当するか
    private const float LXBOL = 100000.0f;
    private const double RAD_SUN_AU = 0.00465047; //太陽半径(AU) 表面輝度の基準(1AUから見た太陽の視半径)
    //レイリー散乱の色別強度
    private const float TAU_R = 0.35f;
    private const float TAU_G = 0.18f;
    private const float TAU_B = 0.10f;

    //見える照度の下限(暗所視境界、lx)。観測者プロファイルから ApplyObserverProfile で設定する
    private float thresholdLx = 3f;
    [Space(100), Header("ライトモジュール"), SerializeField] private float starLightLx = 0.00013f, lightPollutionLx; //星明かりと光害の強さ
    private float starLight, lightPollution;

    [SerializeField] float intensityBase = 2f, intensityAll;
    [SerializeField] float skyLightBase = 1f;
    [SerializeField] float sunBrightness = 100f, planetBrightness = 30f;
    private float dynamicRange = -1f; //一度に見分けられる明暗の幅。観測者プロファイルから ApplyObserverProfile で設定する
    private bool debug_isWarnedInvalidFlux; //SanitizeFluxの警告を出したか(最初の1回だけ出す)
    [SerializeField, Range(0f, 0.1f), Tooltip("地上の全光量に対する寄与度がこれ未満のライト(恒星・惑星)は、ワールドライトを無効にする")] float lightCullRatio = 0.005f;
    private const float LIGHT_CULL_HYSTERESIS = 0.5f; //点いているライトを消す寄与度は lightCullRatio のこの倍(点滅を防ぐ)
    private const float LIGHT_CULL_LX = 0.0001f; //地表の照度(見えている割合込み)がこれ未満のライトは無効にする(暗所視境界で減衰しているので、切っても跳ねにくい)
    [SerializeField] float fluxAll, fluxAllLight, fluxAllSurface, fluxAllSurface_lx;
    [SerializeField]private Color L_meanLightColor;
    [Header("光源テスト")]
    //[SerializeField] CelestialBodyLight[] lights = new CelestialBodyLight[0];
    [SerializeField] Light[] L_lightObj = new Light[0];
    [SerializeField] int planetLightStartIdx; //惑星ライトと恒星ライトの境目の番号
    [SerializeField] int[] planetLightRelationIdx; //そのライトがどの惑星に対応するか(-1で恒星)
    [SerializeField] MeshRenderer[] L_lightMesh_star = new MeshRenderer[0];
    [SerializeField] MeshRenderer[] L_lightMesh_planet = new MeshRenderer[0];
    [SerializeField] MaterialPropertyBlock[] L_matBlock_star = new MaterialPropertyBlock[0];
    [SerializeField] MaterialPropertyBlock[] L_matBlock_planet = new MaterialPropertyBlock[0];

    [SerializeField] Vector3[] L_lightVector;
    [SerializeField] Color[] L_lightColorBase;
    [SerializeField] Color[] L_lightColor;
    [SerializeField] Color[] L_lightColor_top; //大気による赤化の前の色(StEAtmosphere はシェーダーで赤化を計算する)
    [SerializeField] bool[] L_isLanded;
    [SerializeField] float[] L_fluxBol, L_absLum, L_absLum_v;
    [SerializeField] float[] L_flux;
    [SerializeField] float[] L_flux_light; //位相なしのフラックス
    [SerializeField] float[] L_flux_surface; //位相込みのフラックス(地上)
    [SerializeField] float[] L_surfaceBrightness; //表面輝度(地上) 観測者からの距離によらない。1AUから見た太陽と同じ視直径のときのフラックスに換算
    [SerializeField] float[] L_lightPhase; //天体の位相(恒星は常に1)
    [SerializeField] float[] L_airmass;
    [SerializeField] Vector3[] L_transmittance; //大気上端から観測者までの透過率(RGB)。StEAtmosphere 使用時に、空のシェーダーと同じ大気(Chapman 関数 + 吸収層)で求める
    [SerializeField] float[] L_exposureness; //露出面積　天体が見えている
    [SerializeField] float[] L_dist;
    [SerializeField] float[] L_lx, L_lx_light, L_lx_surface;
    [SerializeField, Range(0, 30000)] float[] L_teff;
    [SerializeField] float[] L_fluxRatio, L_fluxRatio_light, L_fluxRatio_surface;

    [SerializeField] private double distance;
    [SerializeField, Tooltip("エディタ：ON にすると雲の方向テクスチャを今の条件で全テクセル一度に描く(押すと OFF に戻る。Importer の isUpdate でも描く)")] private bool isUpdate;
    [SerializeField] private bool L_isDebug;

    [SerializeField] private bool isInit;

    [Header("光源テスト: 色温度")]
    public int currentPresetIndex = 0;
    public string[] profile_profileName;
    public int[] profile_count; //プロファイルのデータ数
    public int[] profile_index; //プロファイルの開始インデックス

    public string[] profile_name;
    public float[] profile_teff;
    public float[] profile_visibleLightRatio;
    public Color[] profile_color;

    //プロファイルごとの見え方(1プロファイル1要素の並列配列。番号は currentPresetIndex。Importer の ApplyObserverProfiles が書き込む)
    [HideInInspector] public float[] profile_whiteTeff; //白の基準の色温度(K)
    [HideInInspector] public float[] profile_sensitivity; //感度(intensityBase と描画への倍率)
    [HideInInspector] public float[] profile_scotopicLx; //暗所視境界(lx)
    [HideInInspector] public float[] profile_photopicLx; //明順応限界(lx)。0で無効
    [HideInInspector] public float[] profile_dynamicRange; //ダイナミックレンジ
    [HideInInspector] public int[] profile_spikeCount; //光条の本数(瞳孔の形から。0で光条なし)
    [HideInInspector] public float[] profile_spikeAngle; //光条の回転角(度)
    [HideInInspector] public float[] profile_spikeWidthMin; //光条の太さの下限(px)
    [HideInInspector] public float[] profile_spikeWidthExponent; //光条の太さの指数
    [HideInInspector] public float[] profile_resolvingPower; //分解能(分角)
    [HideInInspector] public Texture2D[] profile_psf; //PSF のテクスチャ(null ならマテリアルのもの)
    [HideInInspector] public float[] profile_adaptBrightTime; //明順応の時定数(秒)
    [HideInInspector] public float[] profile_adaptDarkTime; //暗順応の時定数(秒)
    [HideInInspector] public int[] profile_meteringMode; //測光の方式 0:全体 1:中央重点 2:スポット
    [HideInInspector] public float[] profile_meteringAngle; //測光の角度(度)
    [HideInInspector] public float[] profile_meteringSourceGain; //視野に入った光源の直接光の重み
    [HideInInspector] public float[] profile_purkinjeStrength; //プルキンエ現象の強さ(0〜1)
    [HideInInspector] public Color[] profile_purkinjeTint; //暗所視の色(最大成分1)
    [HideInInspector] public float[] profile_purkinjeRange; //暗所視境界から最大の強さまでの桁数
    [HideInInspector] public float[] profile_afterimageDepth; //残像: 感度の最大の低下(0〜1)
    [HideInInspector] public float[] profile_afterimageBuildTime; //残像: 低下が最大になるまでの飽和の時間(秒)
    [HideInInspector] public float[] profile_afterimageRecoveryTime; //残像: 回復の時定数(秒)

    [Header("観測者の見え方 (全体設定。プロファイルごとの値は ObserverProfile)")]
    [SerializeField, Tooltip("白の基準を使う: 分光感度の色を、プロファイルの白の基準の色温度の色で割って正規化する")] private bool isUseWhiteReference = false;
    [SerializeField, Tooltip("観測者の見え方(感度・プルキンエ現象・白への飽和・明るさの上限・にじみの上限)をシェーダーに渡す。OFF ならシェーダーは従来どおりの出力")] private bool isUseObserverShader = true;
    [SerializeField, Tooltip("旧相対ライティングを使う: 順応はその場の全光量に即座に合わせ(測光・順応の速さを使わない)、明順応限界の線形化・白への飽和・残像をしない(露出の補正は1)。感度・プルキンエ現象・シェーダーの上限は isUseObserverShader に従う")] private bool isUseLegacyRelativeLighting = false;
    [SerializeField, Range(0.05f, 4f), Tooltip("上限へ圧縮し始める明るさ(シェーダーの出力の最大成分)。これを超えると最終的な上限へなめらかに近づく(色は保ち、明順応限界を超えた分だけ白に寄せる)。空(StEAtmosphere)には使わない")] private float whiteKnee = 0.7f;
    [SerializeField, Range(0.1f, 6f), Tooltip("白に潰れる幅(桁): 順応量が明順応限界からこの桁数だけ明るくなると、上限付近が完全に白になる")] private float whiteOutRange = 1f;
    [SerializeField, Range(0.1f, 4f), Tooltip("最終的な明るさの上限(シェーダーの出力)。VR での快適さのため、最大輝度ではなく明るい灰白で止める")] private float outputMax = 0.9f;
    [SerializeField, Range(0.01f, 4f), Tooltip("にじみ(光芒・PSF・回折スパイク)の明るさの上限。超えた分は平らにクリップする(情報が失われる表現)")] private float bloomMax = 0.5f;
    [SerializeField, Min(0f), Tooltip("ワールドライトの強さの上限(地表のオブジェクトの白飛びを抑える)。0で無効")] private float lightIntensityMax = 0f;
    [SerializeField, Tooltip("確認用: 順応量(地上、lx)")] private float obs_adaptLx;
    [SerializeField, Tooltip("確認用: 感度 × 残像による低下")] private float obs_gain = 1f;
    [SerializeField, Tooltip("確認用: 順応・測光・明順応限界による露出の補正(天体メッシュ・光点・塵円盤・雲に掛ける)")] private float obs_exposureCor = 1f;
    [SerializeField, Tooltip("確認用: プルキンエ現象の強さ")] private float obs_scotopic;
    [SerializeField, Tooltip("確認用: 残像の蓄積(飽和していた秒数)")] private float obs_saturationLoad;

    //今のプロファイルの値(ApplyObserverProfile が配列から読む。配列がない(再インポート前)ときは従来と同じ動作になる値)
    private float obs_sensitivity = 1f, obs_photopicLx = 0f, obs_adaptBrightTime = 0f, obs_adaptDarkTime = 0f;
    private int obs_meteringMode = 0;
    private float obs_meteringAngle = 30f, obs_meteringSourceGain = 1f;
    private float obs_purkinjeStrength = 0f, obs_purkinjeRange = 2f;
    private Color obs_purkinjeTint = Color.white;
    private float obs_afterimageDepth = 0f, obs_afterimageBuildTime = 10f, obs_afterimageRecoveryTime = 30f;
    private Color obs_whiteColor = Color.white; //白の基準の色温度の色(最大成分1)
    private bool obs_isWhiteValid; //白の基準の色が求まったか
    private int obs_profileIdxPrev = -1; //前回反映したプロファイルの番号(変わったら即座に順応し直す)
    private bool obs_isWarnedProfile; //プロファイルの配列がない警告を出したか

    //順応の状態(実時間で目標に近づく)
    private float obs_adaptSkyFlux, obs_adaptGroundFlux; //空・地上の順応量(放射束)
    private bool obs_isAdaptInit; //false なら次の更新で目標にそのまま合わせる
    private bool obs_isAdaptInstant; //true なら時間をかけずに順応する(エディタのプレビュー)
    private float obs_adaptTime; //前回の順応の更新の時刻(Time.time、秒)
    private Color obs_scotopicTint = Color.white;

    //シェーダーのグローバル変数(Udon から設定できるのは _Udon で始まる名前だけ)
    private bool obs_isPropInit;
    private float horizon_sin; //地平線の仰角の sin(観測者が高いほど負。UpdateHorizonGlobal)
    private bool horizon_isValid; //地平線がある(StEAtmosphere の大気の中)
    private bool horizon_isPropInit, horizon_isGlobalSet;
    private int horizonProp;
    private Vector4 horizon_prevGlobal;
    private int obsProp_enable, obsProp_gain, obsProp_scotopic, obsProp_scotopicTint, obsProp_whiteKnee, obsProp_outputMax, obsProp_bloomMax, obsProp_whiteOut;
    private float obs_whiteOut; //明順応限界を超えた度合い(0〜1。シェーダーで白に寄せる量)
    private const float LN10 = 2.30258509f;

    [Header("大気")]
    //[SerializeField, Tooltip("")]
    [HideInInspector] public Material skyMaterial;
    [HideInInspector] public MaterialPropertyBlock skyMaterialBlock;
    private Vector3 currentLightVec;
    private int[] skyLightIdx; //空に渡しているライト番号(L_lightObjの番号)
    private float[] skyLightEff; //ライトごとの空への寄与の見積もり(大気上端の放射束 × EstimateSkyLuminance。L_lightObjの番号)
    private float skyLightEffMax; //skyLightEff の最大
    private float skyLightFluxAll; //空の光源の候補すべての大気上端の放射束の合計(順応なしの明るさに使う)
    private bool isSkyLightFluxOrder; //true: 見積もりが使えないので大気上端の放射束の順で選んでいる(順応しない)
    private int sky_lightCount; //空に渡したライトの数(UpdateStEAtmosphere)
    private float sky_lightTotalFlux; //空に渡したライトの大気上端の放射束の合計(UpdateStEAtmosphere)
    private string[] skyProp_lightVector, skyProp_lightColor, skyProp_lightWeight;
    private string[] skyProp_lightIntensity; //StEAtmosphere の _LightIntensity0〜3
    private string[] skyProp_skyLightColor; //StEAtmosphere の _SkyLightColor0〜3(_LightColor0 は Unity 組み込みの名前で、描画時に Light の色に上書きされるため使わない)
    [SerializeField, Tooltip("ON: 空に StEAtmosphere(単一散乱の近似)を使う。RenderSettings.skybox を StEAtmosphere のマテリアルにしておくこと")] private bool isUseStEAtmosphere;

    //StEAtmosphere の相対ライティング(目の順応)。光源どうしの比は変えず、空全体に1つのゲインだけを掛ける
    [Header("空の相対ライティング(StEAtmosphere)")]
    [SerializeField, Range(0f, 1f), Tooltip("0: 順応なし(大気上端の放射束の合計で明るさを決める)、1: 地上と同じく、順応量(地表の全光量 + 空の明るさの見積もり)で明るさを決める。間は対数で混ぜる")] private float skyAdaptStrength = 1f;
    [SerializeField, Tooltip("空の明るさの見積もりを順応量にどれだけ入れるか。小さいと薄明や月夜の空が明るく(飛びやすく)なる")] private float skyAdaptWeight = 1f;
    [SerializeField, Range(0f, 0.1f), Tooltip("空への寄与が最も大きいライトのこの倍率未満のライトは、空に渡さない(ほぼ見えない弱いライトの情報落ちによるちらつきを防ぐ)")] private float skyLightCullRatio = 1e-4f;
    [SerializeField, Tooltip("ON: 地上のライトと環境光も、空と同じ順応量(地表の全光量 + 空の明るさ)で明るさを決める。薄明で空が明るい間は地上も暗くなりすぎない")] private bool isUseSkyAdaptGround = true;
    [SerializeField] private float skyDiffuseFlux; //空の明るさの見積もり(地表を照らす天空光とみなす。確認用)
    [SerializeField] private float skyAdaptFlux; //順応量(確認用)。地表の全光量 + skyDiffuseFlux
    [SerializeField] private float skyAdaptLx; //順応量の照度(lx、確認用)
    private float groundAdaptFlux, groundAdaptLx; //地上のライト・環境光の順応量(isUseSkyAdaptGround なら skyAdaptFlux / skyAdaptLx、OFF なら地表の全光量)

    //StEAtmosphere の吸収層(高さが一定の範囲にある一様な球殻)。同じ番号が同じ層。最大 MAX_ABSORB_LAYER 層(3つの配列の短い方の数だけ使う)
    private const int MAX_ABSORB_LAYER = 4; //シェーダーの #define MAX_ABSORB_LAYER と揃える
    //Importer の atmosphereOverride(AtmosphereAsset)を設定すると、Importer が書き込む(未設定ならインスペクタで編集した値を使う)
    [Header("大気の吸収層(StEAtmosphere)")]
    [Tooltip("吸収層の下端の高さ(km、海抜0基準)")] public float[] absorbBottom_layer = new float[0];
    [Tooltip("吸収層の上端の高さ(km、海抜0基準)")] public float[] absorbTop_layer = new float[0];
    [Tooltip("吸収層の鉛直方向の光学的厚さ(RGB)。色と強さの両方を表す(天頂方向の透過率は e^(-τ))")] public Vector3[] absorbTau_layer = new Vector3[0];
    [Tooltip("吸収層の下側の縁の幅(km)。縁を柔らかくする。地表から始まる層は0。層の厚さの半分まで。足りない番号は0")] public float[] absorbSoftBottom_layer = new float[0];
    [Tooltip("吸収層の上側の縁の幅(km)。縁を柔らかくする。層の厚さの半分まで。足りない番号は0")] public float[] absorbSoftTop_layer = new float[0];
    [Tooltip("消散層の単一散乱アルベド ω(RGB、0〜1)。isUseLayerScatter が ON のときだけ使う。足りない番号は0(吸収だけ)")] public Vector3[] absorbAlbedo_layer = new Vector3[0];
    [Tooltip("消散層の位相関数の非対称係数 g。isUseLayerScatter が ON のときだけ使う。足りない番号は0")] public float[] absorbG_layer = new float[0];
    [Tooltip("ON: 吸収層を消散層(吸収 + 散乱)として扱う。空のマテリアルの Layer Scatter(キーワード _LAYER_SCATTER)と揃えること(Importer で AtmosphereAsset を取り込むと両方設定される)")] public bool isUseLayerScatter;
    private string[] skyProp_absorbShell, skyProp_absorbTau, skyProp_absorbScatter; //StEAtmosphere の _AbsorbShell0〜3 / _AbsorbTau0〜3 / _AbsorbScatter0〜3

    //StEAtmosphere の大気の値。isAtmImported が ON なら、この値を空のマテリアルに渡し、地上の光の計算にも使う
    //OFF(Importer で AtmosphereAsset を取り込んでいない)なら、従来どおり空のマテリアルの値を読む
    [Header("大気の値(StEAtmosphere。Importer が AtmosphereAsset から書き込む)")]
    [Tooltip("ON: 下の値を使う(Importer が設定する)。OFF: 空のマテリアルの値を使う")] public bool isAtmImported;
    [Tooltip("スケールハイト(km)")] public float atmScaleHeight = 8f; //km
    [Tooltip("天体の半径(km)")] public float atmPlanetRadius = 6371f; //km
    [Tooltip("海抜0から天頂方向の光学的厚さ(RGB)")] public Vector3 atmZenithOpticalDepth = new Vector3(0.06f, 0.12f, 0.25f);
    [Tooltip("位相関数に占める Mie 散乱の割合")] public float atmMieRatio = 0.1f;
    [Tooltip("Mie 散乱の非対称係数 g")] public float atmMieG = 0.76f;
    [Tooltip("大気の LUT(AtmosphereAsset で焼き込んだもの)。null ならマテリアルの LUT のまま")] public Texture2D atmLUT;
    [Tooltip("LUT の明るさ(AtmosphereAsset の lutBrightness)。消散層の散乱光の明るさの基準")] public float atmLutBrightness = 1f;
    [Tooltip("消散層の散乱光の明るさ(LUT の明るさに対する倍率)")] public float atmLayerScatterBrightness = 1f;

    //天体ごとの大気(Importer が書き込む)。観測者の天体が変わったら ApplyObsAtmosphere が上の atm* と absorb*_layer に写す
    //同じ AtmosphereAsset を使う天体は 1 つの大気の番号を共有する。吸収層は平坦化して layerIndex_atm(開始位置)・layerCount_atm(件数)で区切る
    [HideInInspector] public Texture2D[] groundTex_planet; //惑星番号 → 地上から見た地表のテクスチャ(正距円筒図法。null なら地表を描かない)
    [HideInInspector] public int[] refSurface_planet; //惑星番号 → 基準面(REF_SURFACE_*。固体表面以外は地表を描かず、高度0より下にも大気が続く)
    [HideInInspector] public int[] atmIndex_planet; //惑星番号 → 大気の番号(-1 は大気なし。今の大気のまま)
    [HideInInspector] public int[] atmIndexBody_planet; //惑星番号 → 宇宙から見た惑星に描く大気の番号(PlanetData.atmosphere を設定した天体だけ。-1 は描かない)
    [Tooltip("宇宙から見た惑星の大気の散乱光の明るさの倍率(1 で地表の拡散反射と同じ物理的な尺度)"), Range(0f, 10f)] public float planetAtmBrightness = 1f;
    private const float PLANET_ATM_TOP_H = 10f; //宇宙から見た大気のメッシュの上端(スケールハイトの何倍か。吸収層の上端がもっと高ければそちら)
    [HideInInspector] public string[] name_atm; //AtmosphereAsset の名前(ログ用)
    [HideInInspector] public float[] scaleHeight_atm; //km
    [HideInInspector] public float[] planetRadius_atm; //km
    [HideInInspector] public Vector3[] zenithOpticalDepth_atm;
    [HideInInspector] public float[] mieRatio_atm;
    [HideInInspector] public float[] mieG_atm;
    [HideInInspector] public Texture2D[] lut_atm;
    [HideInInspector] public float[] density_atm; //atmOpacity の初期値
    [HideInInspector] public float[] lutBrightness_atm;
    [HideInInspector] public float[] layerScatterBrightness_atm;
    [HideInInspector] public bool[] isUseLayerScatter_atm;
    [HideInInspector] public int[] layerIndex_atm;
    [HideInInspector] public int[] layerCount_atm;
    [HideInInspector] public float[] absorbBottom_atmLayer; //km
    [HideInInspector] public float[] absorbTop_atmLayer; //km
    [HideInInspector] public Vector3[] absorbTau_atmLayer;
    [HideInInspector] public float[] absorbSoftBottom_atmLayer; //km
    [HideInInspector] public float[] absorbSoftTop_atmLayer; //km
    [HideInInspector] public Vector3[] absorbAlbedo_atmLayer;
    [HideInInspector] public float[] absorbG_atmLayer;
    private int atm_currentIndex = -1; //今使っている大気の番号(-1 は未適用。Importer が書き込んだ値のまま)

    [Header("大気")]
    [SerializeField, Tooltip("大気機能を使う？")] private bool isUseAtmosphere;
    [SerializeField] private float ambLightBrightness;
    [Range(0,10), Tooltip("大気密度の倍率(同期する。Importer の AtmosphereAsset の密度が初期値になる)")] public float atmOpacity = 1f;
    [SerializeField, Range(0,10)] private float atmHaze = 0.1f;
    [SerializeField, Tooltip("ON: 霧(RenderSettings の指数フォグ)の密度を、観測者の高さでの大気の平均自由行程から求める(StEAtmosphere を使うときだけ。使えないときは atmHaze)。フォグのモードは Exponential にしておくこと")] private bool isUseFogMeanFreePath = true;
    [SerializeField, Tooltip("霧の距離の換算(m / Unity の 1)。0 なら空のマテリアルの _AltitudeScale(高度と同じ換算)")] private float fogDistanceScale = 0f;
    [SerializeField, Tooltip("表示用: 観測者の高さでの平均自由行程(km。大気 + 観測者のいる吸収層、輝度の重みの平均)。isUseFogMeanFreePath が ON のとき更新")] private float fogMeanFreePath;
    public Color L_ambColorBase_sky;
    public Color L_ambColorBase_equator, L_ambColorBase_ground;
    private Color atmColorTint;

    //雲(sky/StECloud.shader)。惑星を囲む球殻の雲を、天球(cSphere)の子の内向きの球に描く(フラグメントは視線の向きだけを使う)
    //形・光学特性は天体ごとの CloudAsset(Importer が *_cloud に展開し、観測者の天体が変わると ApplyObsCloud が今の雲に写す)
    //描き方とサンプル数は負荷の設定なので、ここで全体に 1 つ持つ
    public const int CLOUD_MODE_OFF = 0;
    public const int CLOUD_MODE_2D = 1;
    public const int CLOUD_MODE_VOLUME = 2;
    private const float CLOUD_DIFFUSE_K = 0.75f; //雲の中を散乱しながら抜ける光の割合の係数(StECloud.shader の CLOUD_DIFFUSE_K と揃える)
    private const int CLOUD_STEPS_MIN = 2; //シェーダーのレイマーチのサンプル数の範囲(シェーダーの CLOUD_MAX_STEPS と揃える)
    private const int CLOUD_STEPS_MAX = 10;
    [Header("雲")]
    [Tooltip("雲を描くメッシュ(天球 cSphere の子の内向きの球。マテリアルは StECloud)")] public MeshRenderer cloudMesh;
    [HideInInspector]public MaterialPropertyBlock cloudMaterialBlock;
    [SerializeField, Tooltip("雲の描き方(0 描かない / 1 2D(殻の中央の高さの 1 枚) / 2 ボリューメトリック(レイマーチ))")] private int cloudMode = CLOUD_MODE_VOLUME;
    [SerializeField, Range(CLOUD_STEPS_MIN, CLOUD_STEPS_MAX), Tooltip("ボリューメトリック雲のレイマーチのサンプル数(視線が雲の層を通る区間を何点に分けるか)")] private int cloudSteps = 4;
    [SerializeField, Range(0f,2f), Tooltip("被覆率の倍率(CloudAsset の被覆率に掛ける。1 で Asset のまま)")] private float coverage = 1f;
    [SerializeField, Range(0f, 4f), Tooltip("雲の明るさの倍率(空の明るさ _Brightness に対する倍率)")] private float cloudBrightness = 1f;
    [SerializeField, Range(0f, 4f), Tooltip("雲の明るさの見積もりを順応量にどれだけ入れるか(0 で入れない)。晴れた日の雲は空より数倍〜数十倍明るいので、入れないと雲が上限に張り付いて白く飛ぶ")] private float cloudAdaptWeight = 1f;
    [SerializeField, Tooltip("雲の太陽方向の自己遮蔽を使うか(最も明るい光源の方向へ雲マップを読み、光路上の雲で光を弱める。日の当たらない側面・逆光の雲が暗くなる)。OFF なら真上の雲の量だけで弱める")] private bool isUseCloudSelfShadow = true;
    [SerializeField, Range(0.1f, 10f), Tooltip("雲の自己遮蔽で光源の方向へ雲マップを読む間隔(km、水平の距離)。広いほど遠くの雲の影まで入るが粗くなる")] private float cloudShadowSpacing = 1f;
    [SerializeField, Tooltip("雲(ボリューメトリック)のレイマーチングの区切りを画素ごとにずらすブルーノイズ(メニュー StellarEngine/Generate Blue Noise で作る BlueNoise64)。区切りが作る縞を細かいノイズにならす。未設定ならずらさない")] private Texture2D cloudBlueNoise;
    [SerializeField, Range(0f, 1f), Tooltip("レイマーチングの区切りをずらす量(区切り 1 つ分の幅に対する割合)。小さいほど粒は弱いが縞が戻る")] private float cloudJitterStrength = 1f;
    [SerializeField, Tooltip("区切りのずらしをフレームごとに変えるか(ブルーノイズの値に黄金比ずつ足す)。粒が止まった模様ではなく細かく揺らぐノイズになり、目で平均されて目立たなくなる")] private bool isCloudJitterAnimate = true;
    [SerializeField, Range(0f, 4f), Tooltip("雲の中を散乱して届く光源の光の明るさ(等方散乱の単一散乱に対する倍率 × cos(光源の天頂角))。陰の部分の光源の色の強さ。下げると陰は空からの環境光(CloudAsset の ambientScale)の色に寄る")] private float cloudDiffuseGain = 2f;
    [SerializeField, Tooltip("雲の縁を削るタイル状の 3D ノイズ(メニュー StellarEngine/Generate Worley Noise 3D で作る WorleyNoise64)。側面の壁に高さ方向の変化を付ける。未設定なら削らない")] private Texture cloudDetailNoise;

    //天体ごとの雲(Importer が書き込む)。同じ CloudAsset を使う天体は 1 つの雲の番号を共有する
    [HideInInspector] public int[] cloudIndex_planet; //惑星番号 → 雲の番号(-1 は雲なし)
    [HideInInspector] public string[] name_cloud; //CloudAsset の名前(ログ用)
    [HideInInspector] public Texture2D[] map_cloud; //雲マップ(A が雲の濃さ)
    [HideInInspector] public Vector4[] shape_cloud; //x 下端・y 上端・z 下側の縁・w 上側の縁(km、海抜0基準)
    [HideInInspector] public Vector4[] cover_cloud; //x 被覆率・y 境界の幅・z 鉛直の光学的厚さ・w 雲マップ 1 枚の大きさ(km)
    [HideInInspector] public Vector4[] scatter_cloud; //rgb 単一散乱アルベド ω・a HG の g
    [HideInInspector] public Vector4[] light_cloud; //x 等方散乱の割合・y 環境光の倍率・z 最大の距離(km)・w 雲頂の高さを決める模様の大きさ(km。0 でぼかさない)
    [HideInInspector] public Vector2[] wind_cloud; //風の速度(km/s。ワールドの x, z)
    [HideInInspector] public Vector4[] detail_cloud; //縁の侵食(3D ノイズ)。x ノイズの大きさ(km。0 で使わない)・y 未使用・z 削る強さ・w 縁に寄せる度合い
    [HideInInspector] public Vector4[] form_cloud; //雲頂の形。x roundness(0〜1)・y フラクタルノイズの強さ(0〜1)・z ノイズの大きさ(km)
    private int cloud_current = -1; //今の雲の番号(-1 は雲なし)
    private int cloud_modePrev = -1; //マテリアルのキーワードに最後に設定した描き方(描き方 × 2 + 方向テクスチャを使うなら 1)

    [Header("雲の方向テクスチャ(ボリューメトリックの負荷対策)")]
    [SerializeField, Tooltip("ボリューメトリックの雲を画面の画素ごとではなく、方向テクスチャ(CustomRenderTexture)に 4 × 4 の格子の 1 点ずつ間引いて描き(16 フレームで全体を更新)、空の雲はそれを向きから読むだけにする。画面の解像度・VR・向きによらず軽いが、4K の画面よりは柔らかく、時間を速く進めると雲の動きが格子状にずれることがある。計算側・蓄積側の CustomRenderTexture がなければ使わない")] private bool isUseCloudDirTex = false;
    [SerializeField, Tooltip("計算側の CustomRenderTexture(シェーダー StellarEngine/StECloudDirCompute。蓄積側の 1/4 の大きさ)")] private CustomRenderTexture cloudDirComputeTex;
    [SerializeField, Tooltip("蓄積側の CustomRenderTexture(シェーダー StellarEngine/StECloudDirAccum、Double Buffered。例 4096 × 1024)")] private CustomRenderTexture cloudDirAccumTex;
    [SerializeField, Tooltip("蓄積側に 1 つ前の番を渡す(Unity が蓄積側を計算側より先に更新するとき用。雲が 4 × 4 の格子状に崩れるなら ON にする)")] private bool isCloudDirPhaseLag = false;
    private bool cloudDir_isActive; //方向テクスチャで描いているか(Update が番を進める)
    private bool cloudDir_isRealtime; //CustomRenderTexture を Realtime にしているか
    private bool cloud_isDirGlobal; //雲の値をグローバル変数にも設定するか(UpdateCloud の中だけ)
    private int cloudDir_phase;
    private int cloudDirProp_phase = -1;
    private int cloudDirProp_phaseAccum = -1;

    private MaterialPropertyBlock starMapMat;
    [Header("星空")]
    [SerializeField] private MeshRenderer starMap;
    [SerializeField] private float starLimitBright = 5.0f;
    [SerializeField] private float starAttenuationBright = 0.25f;
    [SerializeField] private float starLimitMid = 0.2f;
    [SerializeField] private float starAttenuationMid = 0.001f;
    [SerializeField] private float starLimitDim = 0.005f;
    [SerializeField] private float starAttenuationDim = 0.0001f;

    private float starBrt = 0.001f; //星のベース輝度(計算用)

    [Header("デバッグ")]
    [SerializeField] public bool debug_toggleStar2;
    [SerializeField] Scrollbar debug_tempSc, debug_lumSc;
    [SerializeField] TextMeshProUGUI debug_tempTx, debug_lumBolTx, debug_lxTx, debug_VL_Tx;
    public float debug_temp = 1f, debug_lum = 1f;
    private double debug_baseTemp, debug_baseLum; //温度・光度コントロールを始める前の恒星0番の温度(K)・光度(元の値に戻すため)
    private bool debug_isTempLumApplied; //温度・光度コントロールで恒星0番の値を書き換えているか

    private float debug_tempMin = 0f, debug_tempMax = 99999f;
    private float debug_lumMin = 0f, debug_lumMax = 1f;


    public void Debug_ToggleStar2()
    {
        debug_toggleStar2 = !debug_toggleStar2;
    }

    /// <summary>
    /// 温度・光度コントロール(isTempLumControl): デバッグ UI のスライダーで恒星0番の温度 teff_star[0] と光度 lum[0] を書き換える。
    /// 天体の更新の前に呼ぶので、恒星の色・明るさ・光点、惑星の照らされ方・光源の色、ライト・空のすべてに反映される。
    /// 光度は始める前の光度に対する倍率。OFF にすると元の値に戻す。
    /// </summary>
    private void ApplyTempLumControl()
    {
        if (name_star == null || name_star.Length == 0 || teff_star == null || lum == null || teff_star.Length == 0 || lum.Length == 0) { return; }

        if (isTempLumControl && debug_tempSc != null && debug_lumSc != null)
        {
            if (!debug_isTempLumApplied)
            {
                debug_baseTemp = teff_star[0];
                debug_baseLum = lum[0];
                debug_isTempLumApplied = true;
            }
            teff_star[0] = Mathf.Lerp(debug_tempMin, debug_tempMax, debug_tempSc.value * debug_tempSc.value * debug_tempSc.value);
            lum[0] = debug_baseLum * Mathf.Lerp(debug_lumMin, debug_lumMax, debug_lumSc.value * debug_lumSc.value);
        }
        else if (debug_isTempLumApplied)
        {
            teff_star[0] = debug_baseTemp;
            lum[0] = debug_baseLum;
            debug_isTempLumApplied = false;
        }
    }

    void UpdateDebug()
    {
        //温度・光度の書き換えは ApplyTempLumControl(天体の更新の前)で行う。ここでは表示だけ
        debug_tempTx.text = L_teff[0].ToString() + "K";
        debug_lumBolTx.text = L_fluxBol[0].ToString() + "";
        debug_lxTx.text = GetIlluminanceLx() + " lx"; //天空光を含む
        debug_VL_Tx.text = TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], L_teff[0]) * 100 + " %";

        if (debug_toggleStar2)
        {
            L_fluxBol[1] = 0f;
        }
        else
        {
            //fluxBol[1] = 0.00003f;
        }

    }


    private void LightInit()
    {

        //Light Moduleの初期化

        int lightNum = 0; //ライトの数
        int currentLightIdx = 0; //現在追加しているライトの番号

        starLight = starLightLx / LX;
        lightPollution = lightPollutionLx / LX;

        lightIndex_star = new int[name_star.Length];
        lightIndex_planet = new int[name_planet.Length];

        lightNum += name_star.Length;
        planetLightStartIdx = lightNum;
        planetLightRelationIdx = new int[0];

        for (int i = 0; i < name_planet.Length; i++)
        {
            if (isUseLight[i])
            {
                lightNum++;
            }
        }

        L_lightObj = new Light[lightNum];
        L_lightMesh_star = new MeshRenderer[name_star.Length];
        L_lightMesh_planet = new MeshRenderer[name_planet.Length];



        L_matBlock_star = new MaterialPropertyBlock[name_star.Length];
        L_matBlock_planet = new MaterialPropertyBlock[name_planet.Length];
        L_isLanded = new bool[lightNum];
        L_lightColorBase = new Color[lightNum];
        L_lightVector = new Vector3[lightNum];
        L_lightColor = new Color[lightNum];
        L_lightColor_top = new Color[lightNum];
        L_flux = new float[lightNum];
        L_flux_light = new float[lightNum];
        L_flux_surface = new float[lightNum];
        L_surfaceBrightness = new float[lightNum];
        L_lightPhase = new float[lightNum];
        L_airmass = new float[lightNum];
        L_transmittance = new Vector3[lightNum];
        for (int j = 0; j < lightNum; j++) { L_transmittance[j] = Vector3.one; }
        L_exposureness = new float[lightNum];
        L_fluxBol = new float[lightNum];
        L_dist = new float[lightNum];
        L_absLum = new float[lightNum];
        L_absLum_v = new float[lightNum];
        L_fluxRatio = new float[lightNum];
        L_fluxRatio_light = new float[lightNum];
        L_fluxRatio_surface = new float[lightNum];
        L_lx = new float[lightNum];
        L_lx_light = new float[lightNum];
        L_lx_surface = new float[lightNum];
        L_teff = new float[lightNum];

        //ライトを取得して代入
        //恒星
        for (int i = 0; i < name_star.Length; i++)
        {
            //Debug.Log(i);
            L_lightObj[currentLightIdx] = lightObj_star[i];
            L_lightMesh_star[currentLightIdx] = mesh_star[i];
            L_matBlock_star[currentLightIdx] = new MaterialPropertyBlock();

            LightRelationAdd(-1); //恒星

            currentLightIdx++;
        }
        //惑星
        for (int i = 0; i < name_planet.Length; i++)
        {
            if (isUseLight[i])
            {
                //Debug.Log("planet:"+ i +" idx:"+currentLightIdx);
                //Debug.Log("Plight" + lightObj_planet[i].name);
                L_lightObj[currentLightIdx] = lightObj_planet[i];
                L_lightMesh_planet[i] = mesh_planet[i];
                L_matBlock_planet[i] = new MaterialPropertyBlock();
                lightIndex_planet[i] = currentLightIdx;

                LightRelationAdd(i);

                currentLightIdx++;
            }
        }

        BuildActiveLights();
    }

    //ライト-惑星関係表に追加するメソッド
    private void LightRelationAdd(int addValue)
    {
        if (planetLightRelationIdx == null)
        {
            planetLightRelationIdx = new int[1];
        }

        var tmp = planetLightRelationIdx;
        var tmpLength = tmp.Length;

        

        planetLightRelationIdx = new int[tmp.Length + 1]; //追加

        for (int i = 0; i < tmpLength; i++)
        {
            planetLightRelationIdx[i] = tmp[i];
        }

        planetLightRelationIdx[tmp.Length] = addValue;

        //Debug.Log("plrel idx:" + planetLightRelationIdx.Length);
    }

    private void AtmosphereInit()
    {
        //skyMaterialBlock = new MaterialPropertyBlock();
    }

    private void CloudInit()
    {
        cloudMaterialBlock = new MaterialPropertyBlock();
    }

    public void StarMapInit()
    {
        starMapMat = new MaterialPropertyBlock();
        float starBrtR = starLimitBright / LX;
        starBrt = LogScaling(starBrtR);//星マップのベース
        //Debug.Log("starbrt:" + starBrt);

        //各明るさパラメータがstarBrtの何倍か求める
        float sl_b, sl_m, sl_d, sa_b, sa_m, sa_d;
        sl_b = LogScaling(starBrtR);
        sl_m = LogScaling(starLimitMid * starBrtR);
        sl_d = LogScaling(starLimitDim * starBrtR);

        sa_b = LogScaling(starAttenuationBright * starBrtR);
        sa_m = LogScaling(starAttenuationMid * starBrtR);
        sa_d = LogScaling(starAttenuationDim * starBrtR);

        //Debug.Log("sl_b" + sl_b + " sl_m" + sl_m + " sl_d" + sl_d + " sa_b" + sa_b + " sa_m" + sa_m + " sa_d" + sa_d);

        starMapMat.SetFloat("sl_b", sl_b);
        starMapMat.SetFloat("sl_m", sl_m);
        starMapMat.SetFloat("sl_d", sl_d);
        starMapMat.SetFloat("sa_b", sa_b);
        starMapMat.SetFloat("sa_m", sa_m);
        starMapMat.SetFloat("sa_d", sa_d);

        starMap.SetPropertyBlock(starMapMat);
    }

    //レイリー散乱の減衰結果を取得する
    private Color GetReyleighColor(float airmass, float strength)
    {
        var r = Mathf.Exp(TAU_R * airmass * strength);
        var g = Mathf.Exp(TAU_G * airmass * strength);
        var b = Mathf.Exp(TAU_B * airmass * strength);

        var rey = new Color(r, g, b, 1);
        return NormalizeRGB(rey);
    }

    //閾値以下を線形に暗くするメソッド
    private float GetBelow(float lx)
    {
        return lx / thresholdLx;
    }

    private float GetBelowT(float lx, float threshold)
    {
        return lx / threshold;
    }

    

    /// <summary>
    /// エディタ(OnValidate)での空のプレビュー用。UpdateLight のうち、空(UpdateAtmosphere / UpdateStEAtmosphere)に必要な値だけを求める:
    /// 光源の向き L_lightVector、恒星の可視光の放射束 L_flux、赤化前の色 L_lightColor_top、地表の全光量 fluxAllSurface(_lx)、順応量(CalcSkyLightEff)。
    /// UpdateStar / UpdatePlanet の後に呼ぶ(L_teff・L_fluxBol・L_flux_surface・惑星の L_flux はそちらで求める)。
    /// Light の Transform(LookAt)・色・強さ、天体メッシュのマテリアルは変えない(シーンを書き換えないため)。計算は UpdateLight と揃える
    /// </summary>
    private void UpdateSkyPreview()
    {
        if (L_lightObj == null || L_flux == null || L_lightVector == null || cSphere == null) { return; }
        if (profile_count == null || currentPresetIndex < 0 || currentPresetIndex >= profile_count.Length) { return; }

        float fxSurf = 0f;
        Vector3 center = cSphere.transform.position;
        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];
            if (L_lightObj[i] == null) { continue; }
            L_lightVector[i] = Vector3.Normalize(L_lightObj[i].transform.position - center);

            if (i < planetLightStartIdx)
            {
                L_lightColor_top[i] = ObsTempToColor(L_teff[i]);
                L_flux[i] = L_fluxBol[i] * TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], L_teff[i]);
            }
            else
            {
                L_lightColor_top[i] = ColorScaling(L_lightColorBase[i]);
            }

            L_flux[i] = SanitizeFlux(L_flux[i], i, "L_flux");
            L_flux_surface[i] = SanitizeFlux(L_flux_surface[i], i, "L_flux_surface");
            fxSurf += L_flux_surface[i];
        }

        var ambient = starLight + lightPollution;
        fluxAllSurface = fxSurf + ambient;
        fluxAllSurface_lx = fxSurf * LX + ambient;

        CalcSkyLightEff();
        //プレビューは時間をかけずに順応する
        obs_isAdaptInstant = true;
        UpdateObserverAdapt();
        obs_isAdaptInstant = false;
        UpdateObserverShaderGlobals();
    }

    private void UpdateLight()
    {
        float fx = 0f, fxLight = 0f, fxSurf = 0f; //総フラックス



        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai]; //現在の星系のライトだけ
            //光源の向きは位置から求める(Light の向き(LookAt)と色は、点いているライトだけ後のループで設定する)
            L_lightVector[i] = Vector3.Normalize(L_lightObj[i].transform.position - cSphere.transform.position);

            //恒星のとき
            //マテリアルの色更新
            if (i < planetLightStartIdx)
            {
                L_lightMesh_star[i].GetPropertyBlock(L_matBlock_star[i]);

                var col = ObsTempToColor(L_teff[i]) * 1f;
                var rey = GetAtmReddening(L_airmass[i], L_transmittance[i]);
                L_lightColor[i] = col * rey;
                L_lightColor_top[i] = col;
                L_matBlock_star[i].SetColor("_emissive", col * rey);

                //可視光フラックス計算
                L_flux[i] = L_fluxBol[i] * TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], L_teff[i]);
                //L_absLum_v[i] = L_absLum[i] * TempToFlux(profile_teff, profile_visibleLightRatio, profile_count[currentPresetIndex], profile_index[currentPresetIndex], L_teff[i]); ;
                appMagn_star[i] = CalcVisMagnitude(L_flux[i]);


            }
            else
            {              
                var pi = planetLightRelationIdx[i]; //惑星ライトのインデックス
                
                var rey = GetAtmReddening(L_airmass[i], L_transmittance[i]);
                Color baseCol = ColorScaling(L_lightColorBase[i] * rey);
                L_lightColor[i] = baseCol * rey;
                L_lightColor_top[i] = ColorScaling(L_lightColorBase[i]);
                //光点の段の惑星はメッシュを描かないので、メッシュのブロックは設定しない
                if (!IsPlanetMeshSkipped(pi))
                {
                    L_lightMesh_planet[pi].GetPropertyBlock(L_matBlock_planet[pi]);
                    Color col = ColorScaling(Color.white * rey);
                    L_matBlock_planet[pi].SetColor("_Color", col * rey);
                }
                //L_lightMesh_planet[pi].GetPropertyBlock(L_matBlock_planet[pi]);

                //L_matBlock_planet
            }
            //安全弁: 異常値の光源は0にして、合計(fluxAll*)と全光源の比が壊れないようにする
            L_flux[i] = SanitizeFlux(L_flux[i], i, "L_flux");
            L_flux_light[i] = SanitizeFlux(L_flux_light[i], i, "L_flux_light");
            L_flux_surface[i] = SanitizeFlux(L_flux_surface[i], i, "L_flux_surface");
            L_surfaceBrightness[i] = SanitizeFlux(L_surfaceBrightness[i], i, "L_surfaceBrightness");
            L_exposureness[i] = SanitizeFlux(L_exposureness[i], i, "L_exposureness");

            fx += L_flux[i];
            fxLight += L_flux_light[i];
            fxSurf += L_flux_surface[i];
            L_lx[i] = L_flux[i] * LX;
            L_lx_light[i] = L_flux_light[i] * LX;
            L_lx_surface[i] = L_flux_surface[i] * LX;


        }

        var ambient = starLight + lightPollution; //環境光（天体以外の光）

        fluxAll = fx + ambient;
        fluxAllLight = fxLight + ambient;
        fluxAllSurface = fxSurf + ambient;
        fluxAllSurface_lx = fxSurf * LX + ambient;

        //順応量。空(StEAtmosphere)と共通で、地表の全光量に空の明るさ(天空光)を足したもの
        //isUseSkyAdaptGround が OFF・StEAtmosphere を使わないときは従来どおり地表の全光量(skyDiffuseFlux = 0)
        CalcSkyLightEff();
        //観測者の順応(測光・順応の速さ・残像)。groundAdaptFlux / groundAdaptLx と空の順応量を決める
        UpdateObserverAdapt();
        //感度 × 残像による低下を掛け、明順応限界を超えたら対数圧縮をやめて線形に明るくする
        intensityAll = intensityBase * obs_gain * ObsToneScaling(groundAdaptFlux);

        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];
            float belowCor = 1; //下限をどれくらい下回ったか
            if (fluxAll != 0)
            {



                if (thresholdLx > L_lx[i])
                {
                    belowCor = GetBelow(L_lx[i]);
                    //Debug.Log("belowCor: " + belowCor);
                }
                L_fluxRatio[i] = L_flux[i] / fluxAll;

                if (thresholdLx > L_lx_surface[i])
                {
                    belowCor = GetBelow(L_lx_surface[i]);
                    //Debug.Log("belowCor: " + belowCor);
                }
                L_fluxRatio_surface[i] = L_flux_surface[i] / fluxAllSurface;

                if (thresholdLx > L_lx_light[i])
                {
                    belowCor = GetBelow(L_lx_light[i]);
                    //Debug.Log("belowCor: " + belowCor);
                }
                L_fluxRatio_light[i] = L_flux_light[i] / fluxAllLight;
            }
            else
            {
                L_fluxRatio[i] = 0;
            }

            //寄与度の低い光源はワールドライトを切る(リアルタイムライトの描画負荷を減らす)
            //天体メッシュ・惑星シェーダー・空の光源計算はこのライトのenabledに依存しない
            //しきい値付近で点滅しないよう、点いているライトは lightCullRatio × LIGHT_CULL_HYSTERESIS を下回るまで消さない
            float cullRatio = L_lightObj[i].enabled ? lightCullRatio * LIGHT_CULL_HYSTERESIS : lightCullRatio;
            //惑星ライトも寄与度で間引く(NaN は従来どおり、恒星は消す側・惑星は点ける側に倒す)
            bool isLightActive = i >= planetLightStartIdx ? !(L_fluxRatio_surface[i] < cullRatio) : L_fluxRatio_surface[i] >= cullRatio;
            //地表の照度が LIGHT_CULL_LX 未満のライトも切る(暗所視境界の下で減衰しているので、切っても明るさが跳ねにくい。同じヒステリシス)
            float cullLx = L_lightObj[i].enabled ? LIGHT_CULL_LX * LIGHT_CULL_HYSTERESIS : LIGHT_CULL_LX;
            if (L_lx_surface[i] * L_exposureness[i] < cullLx) { isLightActive = false; }
            if (L_lightObj[i].enabled != isLightActive)
            {
                L_lightObj[i].enabled = isLightActive;
            }
            if (isLightActive)
            {
                //向きと色は点いているライトだけ設定する(点け直すフレームでも、ここで設定してから描画される)
                L_lightObj[i].transform.LookAt(cSphere.transform);
                L_lightObj[i].color = ObsPurkinje(L_lightColor[i]); //暗所視境界の下では色が抜けて青みがかる
                //順応量に対する割合(地上の全光量に対する寄与度 L_fluxRatio_surface は、ライトの間引きや天体メッシュのためにそのまま残す)
                float adaptRatio = groundAdaptFlux > 0f ? L_flux_surface[i] / groundAdaptFlux : 0f;
                float lightIntensity = intensityAll * adaptRatio * belowCor * L_exposureness[i];
                if (lightIntensityMax > 0f && lightIntensity > lightIntensityMax) { lightIntensity = lightIntensityMax; } //最終的な明るさの上限
                L_lightObj[i].intensity = lightIntensity;
            }


            //ブロック取得
            //恒星のとき
            if (i < planetLightStartIdx)
            {
                

                //観測者の露出の補正(順応の遅れ・測光・明順応限界)も掛ける
                SetDiskExposure(diskExposure_star, i, LogScaling(CalcDynamicRangeRatio(L_fluxRatio_surface[i])) * belowCor * obs_exposureCor);

                L_matBlock_star[i].SetFloat("_intensity", sunBrightness * LogScaling(L_surfaceBrightness[i]) *
                    LogScaling(CalcDynamicRangeRatio(L_fluxRatio_surface[i]))
                    * belowCor * obs_exposureCor);
                /*
                  Debug.Log("lightIntensity: " + sunBrightness * LogScaling(L_flux_surface[i]) *
                    LogScaling(Mathf.Clamp(L_fluxRatio_surface[i] * Mathf.Pow(L_fluxRatio_surface[i], L_fluxRatio_surface[i] - dynamicRange), 0, 100))
                    * belowCor);
                    */
                //Debug.Log(debug_lumSc.value);
                L_lightMesh_star[i].SetPropertyBlock(L_matBlock_star[i]);
            }
            else
            {
                var pi = planetLightRelationIdx[i]; //惑星ライトのインデックス

                //光点の段の惑星はメッシュを描かないので、メッシュのブロックは設定しない(段が上がると次のライトの更新で設定される)
                //塵円盤の露出(惑星の _brightness2 と同じダイナミックレンジ・下限の補正。メッシュを飛ばす段でも求める)
                SetDiskExposure(diskExposure_planet, pi, LogScaling(CalcDynamicRangeRatio(L_fluxRatio_light[i])) * belowCor * obs_exposureCor);

                if (IsPlanetMeshSkipped(pi)) { continue; }

                L_matBlock_planet[pi].SetFloat("_brightness2", 1 * LogScaling(L_surfaceBrightness[i]) *
                    LogScaling(CalcDynamicRangeRatio(L_fluxRatio_light[i]))
                    * belowCor * planetBrightness * obs_exposureCor);
                L_lightMesh_planet[pi].SetPropertyBlock(L_matBlock_planet[pi]);

                /*L_matBlock_planet[pi].SetFloat("_brightness", 1 * LogScaling(L_flux[i] * (L_dist[i] * L_dist[i])) *
                    LogScaling(Mathf.Clamp(L_fluxRatio[i] * Mathf.Pow(L_fluxRatio[i], L_fluxRatio[i] - dynamicRange), 0, 100))
                    * belowCor);*/
            }

        }

        //平均ライト色を取得
        L_meanLightColor = Color.white;
        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];
            float lightThreshold = 1e-30f;
            //明るさゼロならスキップ
            if (L_fluxRatio_surface[i] < lightThreshold) { continue; }
            L_meanLightColor = Color.Lerp(L_meanLightColor, L_lightColor[i], L_fluxRatio_surface[i]);


        }

        //観測者の見え方をシェーダーに渡す(感度・プルキンエ現象・白への飽和・明るさの上限・にじみの上限)
        UpdateObserverShaderGlobals();
    }

    //惑星 pi が光点の段で、メッシュのブロックの設定を飛ばすか
    private bool IsPlanetMeshSkipped(int pi)
    {
        return bodyTier != null && pi >= 0 && pi < bodyTier.Length && bodyTier[pi] != BODY_TIER_FULL;
    }

    private void UpdateAtmosphere()
    {
        //Tintを初期化
        atmColorTint = Color.white;
        var belowCor = 1f;
        float brightestFlux = 0;
        int brightestLight = 0;
        //各ライトの色を取り出し、合成する
        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];

            if (thresholdLx > L_lx_surface[i])
            {
                belowCor = L_lx_surface[i] / thresholdLx;

            }

            atmColorTint += L_lightColor[i] * L_fluxRatio_surface[i] * belowCor;

            //最も明るいライトを検索
            if (brightestFlux < L_flux_surface[i])
            {
                brightestLight = i;
                if (L_lightVector[i] != Vector3.zero) { currentLightVec = new Vector3(L_lightVector[i].x, L_lightVector[i].y, L_lightVector[i].z); }
                brightestFlux = L_flux_surface[i];
            }
        }

        //環境光は空と同じ順応量(groundAdaptLx / groundAdaptFlux)で決める(薄明で空が明るい間は環境光も残る)
        //エディタの OnValidate では UpdateLight より先に呼ばれるので、未計算なら地表の全光量を使う
        float adaptFlux = groundAdaptFlux > 0f ? groundAdaptFlux : fluxAllSurface;
        float adaptLx = groundAdaptFlux > 0f ? groundAdaptLx : fluxAllSurface_lx;
        atmColorTint = Color.Lerp(L_meanLightColor, L_ambColorBase_sky, ambLightBrightness / 2) * Mathf.Clamp01(GetBelow(adaptLx)); ;


        var scaledFlux = LogScaling(adaptFlux);
        //環境光は、今の光量 × 順応したゲイン(明順応限界より上は線形) × 感度。順応が追いついていれば ObsToneScaling(adaptFlux) と同じ
        float ambFlux = isUseSkyAdaptGround ? skyAdaptFlux : fluxAllSurface; //今の光量(測光の重みを含まない)
        float ambScaled = (groundAdaptFlux > 0f && ambFlux > 0f) ? ObsToneScaling(adaptFlux) * (ambFlux / adaptFlux) : scaledFlux;
        var brightnessCor = ambScaled * obs_gain * LogScaling(ambLightBrightness) * LogScaling(Mathf.Clamp01(atmOpacity * atmOpacity)) * jump_atmFade; //明るさ補正(ジャンプで大気の外に出ると 0)

        //環境光の色を変える(暗所視境界の下では色が抜けて青みがかる)

        skyLM_ambient = ObsPurkinje(L_ambColorBase_sky * atmColorTint * brightnessCor);
        RenderSettings.ambientSkyColor = skyLM_ambient;
        //空光ライトマップ(Static オブジェクトの空からの間接光)も同じ環境光で決める
        UpdateSkyLightmapGlobals();
        RenderSettings.ambientEquatorColor = ObsPurkinje(L_ambColorBase_equator * atmColorTint * brightnessCor);
        RenderSettings.ambientGroundColor = ObsPurkinje(L_ambColorBase_ground * atmColorTint * brightnessCor);
        RenderSettings.fogColor = ObsPurkinje(Color.Lerp(L_meanLightColor, L_ambColorBase_equator, 0.8f) * atmColorTint * brightnessCor);
        RenderSettings.fogDensity = CalcFogDensity();

        //新しい大気(StEAtmosphere)は散乱と減衰をシェーダーで計算するので、光源と密度だけを渡す
        if (isUseStEAtmosphere)
        {
            UpdateStEAtmosphere();
            return;
        }

        if (atmOpacity <= 0 || jump_isSpace) {
            RenderSettings.skybox.SetFloat("_exposure", 0f);
            return; 
        }

        //大気
        belowCor = GetBelowT(fluxAllSurface_lx, thresholdLx * 15);
        float skyBrightness = skyLightBase * scaledFlux * Mathf.Clamp01(belowCor);
        RenderSettings.skybox.SetVector("_LightVector", currentLightVec);
        SetSkyLightSources();
        RenderSettings.skybox.SetFloat("_Brightness", skyBrightness);
        RenderSettings.skybox.SetColor("_LightColor", L_meanLightColor);

        RenderSettings.skybox.SetFloat("_opacity", (atmOpacity - 1) * 0.1f);

        float scatterBase = 0.3f, scatterFrac = 0.3f;
        RenderSettings.skybox.SetFloat("_fwdScatterMultiplier", scatterBase + (atmOpacity - 1) * scatterFrac);
        RenderSettings.skybox.SetFloat("_haze", atmHaze);
        RenderSettings.skybox.SetFloat("_exposure", Mathf.Clamp01(LogScaling(atmOpacity * atmOpacity)));

        

    }

    /// <summary>
    /// 空(StESkybox)に複数光源を渡す。地表での放射束が大きい順に最大 MAX_LIGHT_SOURCE 個のライトを選び、
    /// 選んだライトの中での構成比を影響度(_LightWeight)にする。
    /// </summary>
    private void SetSkyLightSources()
    {
        //プロパティ名(毎回の文字列連結を避けるため初回だけ作る)
        if (skyProp_lightVector == null)
        {
            skyProp_lightVector = new string[MAX_LIGHT_SOURCE];
            skyProp_lightColor = new string[MAX_LIGHT_SOURCE];
            skyProp_lightWeight = new string[MAX_LIGHT_SOURCE];
            for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
            {
                skyProp_lightVector[k] = "_LightVector" + k;
                skyProp_lightColor[k] = "_LightColor" + k;
                skyProp_lightWeight[k] = "_LightWeight" + k;
            }
        }
        if (skyLightIdx == null) { skyLightIdx = new int[MAX_LIGHT_SOURCE]; }

        //放射束の大きい順にライトを選ぶ
        int count = 0;
        float totalFlux = 0f;
        for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
        {
            int best = -1;
            float bestFlux = 0f;
            for (int ai = 0; ai < L_activeCount; ai++)
            {
                int i = L_active[ai];
                if (L_flux_surface[i] <= bestFlux || L_lightVector[i] == Vector3.zero) { continue; }

                bool isSelected = false;
                for (int m = 0; m < count; m++)
                {
                    if (skyLightIdx[m] == i) { isSelected = true; break; }
                }
                if (isSelected) { continue; }

                best = i;
                bestFlux = L_flux_surface[i];
            }

            if (best == -1) { break; }

            skyLightIdx[count] = best;
            totalFlux += bestFlux;
            count++;
        }

        Material sky = RenderSettings.skybox;

        //どのライトも届いていない(地平線下など)ときは、従来どおり直前の最も明るいライトの方向だけを使う
        if (count == 0)
        {
            sky.SetFloat("_LightCount", 1);
            sky.SetVector(skyProp_lightVector[0], currentLightVec);
            sky.SetColor(skyProp_lightColor[0], L_meanLightColor);
            sky.SetFloat(skyProp_lightWeight[0], 1f);
            for (int k = 1; k < MAX_LIGHT_SOURCE; k++)
            {
                sky.SetFloat(skyProp_lightWeight[k], 0f);
            }
            return;
        }

        sky.SetFloat("_LightCount", count);
        for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
        {
            if (k < count)
            {
                int i = skyLightIdx[k];
                sky.SetVector(skyProp_lightVector[k], L_lightVector[i]);
                sky.SetColor(skyProp_lightColor[k], L_lightColor[i]);
                sky.SetFloat(skyProp_lightWeight[k], L_flux_surface[i] / totalFlux); //構成比
            }
            else
            {
                sky.SetFloat(skyProp_lightWeight[k], 0f);
            }
        }
    }

    /// <summary>
    /// 空(StEAtmosphere)に光源と大気密度を渡す。空への寄与の見積もり(L_flux × EstimateSkyLuminance)の大きい順に最大 MAX_LIGHT_SOURCE 個のライトを選び、
    /// 最も大きいものの skyLightCullRatio 倍未満は使わない(地平線の下の光源も上空の空気を照らすので候補にする)。強さ(_LightIntensity)は選んだライトの大気上端の放射束の構成比、
    /// 色は大気による赤化の前の色 L_lightColor_top(赤化と減衰はシェーダーが計算する)。
    /// 全体の明るさ(_Brightness)は skyLightBase × CalcSkyExposure(地上と同じ相対ライティング。光源どうしの比は変えない)
    /// </summary>
    private void UpdateStEAtmosphere()
    {
        Material sky = RenderSettings.skybox;
        if (sky == null) { return; }

        //プロパティ名(毎回の文字列連結を避けるため初回だけ作る)
        if (skyProp_lightIntensity == null)
        {
            skyProp_lightVector = new string[MAX_LIGHT_SOURCE];
            skyProp_lightColor = new string[MAX_LIGHT_SOURCE];
            skyProp_lightWeight = new string[MAX_LIGHT_SOURCE];
            skyProp_lightIntensity = new string[MAX_LIGHT_SOURCE];
            skyProp_skyLightColor = new string[MAX_LIGHT_SOURCE];
            for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
            {
                skyProp_lightVector[k] = "_LightVector" + k;
                skyProp_lightColor[k] = "_LightColor" + k;
                skyProp_lightWeight[k] = "_LightWeight" + k;
                skyProp_lightIntensity[k] = "_LightIntensity" + k;
                skyProp_skyLightColor[k] = "_SkyLightColor" + k;
            }
        }
        if (skyLightIdx == null) { skyLightIdx = new int[MAX_LIGHT_SOURCE]; }
        //空への寄与の見積もりは UpdateLight で求めている(エディタの OnValidate では UpdateLight より先に呼ばれるので、未計算ならここで求める)
        if (skyLightEff == null || skyLightEff.Length != L_lightObj.Length) { CalcSkyLightEff(); }

        //空への寄与の大きい順に選ぶ。最も大きいライトの skyLightCullRatio 倍未満は使わない
        //(ほぼ見えない弱いライトが、シェーダーで情報落ちを起こしてちらつくのを防ぐ。強いライトは変えない)
        float effLimit = skyLightEffMax * skyLightCullRatio;
        int count = 0;
        float totalFlux = 0f; //選んだライトの大気上端の放射束の合計
        for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
        {
            int best = -1;
            float bestEff = 0f;
            for (int ai = 0; ai < L_activeCount; ai++)
            {
                int i = L_active[ai];
                if (skyLightEff[i] <= bestEff || skyLightEff[i] < effLimit) { continue; }

                bool isSelected = false;
                for (int m = 0; m < count; m++)
                {
                    if (skyLightIdx[m] == i) { isSelected = true; break; }
                }
                if (isSelected) { continue; }

                best = i;
                bestEff = skyLightEff[i];
            }

            if (best == -1) { break; }

            skyLightIdx[count] = best;
            totalFlux += L_flux[best];
            count++;
        }

        ApplyAtmParams(sky);
        sky_isObserverYSet = false; //エディタのプレビューでも必ず渡す
        ApplySkyObserverY();
        sky.SetFloat("_Density", Mathf.Max(atmOpacity, 0f));
        sky.SetFloat("_LightCount", count);
        for (int k = 0; k < MAX_LIGHT_SOURCE; k++)
        {
            if (k < count)
            {
                int i = skyLightIdx[k];
                sky.SetVector(skyProp_lightVector[k], L_lightVector[i]);
                sky.SetColor(skyProp_skyLightColor[k], L_lightColor_top[i]);
                sky.SetFloat(skyProp_lightIntensity[k], L_flux[i] / totalFlux); //構成比
            }
            else
            {
                sky.SetFloat(skyProp_lightIntensity[k], 0f);
            }
        }
        //ジャンプで大気の外にいる間は、惑星はメッシュで描くので空(地表を含む)を描かない
        sky.SetFloat("_Brightness", count > 0 && !jump_isSpace ? skyLightBase * CalcSkyExposure(totalFlux) : 0f);
        sky_lightCount = count; //雲(UpdateCloud)の環境光の見積もりに使う
        sky_lightTotalFlux = totalFlux;

        ApplyAbsorbLayers(sky);

        //地表の投影の基準(真下の緯度・経度、度)。空の回転(RotationSet)と同じく自転軸の角度を緯度に足す
        //z は観測者の回転の水平方向(度)。ジャンプで出発した天体の空を描いている間は、出発時の値を使う
        if (isJumping && !jump_isSkyTo)
        {
            sky.SetVector("_GroundLatLon", new Vector4(jump_fromLat + jump_fromAxis, jump_fromLon, jump_fromRot.eulerAngles.y, 0f));
        }
        else
        {
            sky.SetVector("_GroundLatLon", new Vector4(latitude + rotationAxis, longitude, obs_rotation.eulerAngles.y, 0f));
        }
    }

    /// <summary>
    /// 観測者のいる天体の地表のテクスチャ(Importer が書き込んだ groundTex_planet)を空のマテリアルに設定する。
    /// テクスチャのない天体・フリーモードでは地表を描かない(_GroundEnable = 0)。再インポート前(配列がない)はマテリアルの値のまま
    /// </summary>
    private void ApplyObsGround(int bodyIndex)
    {
        ApplyObsCloud(bodyIndex); //雲も地表と同じ時に切り替える

        Material sky = RenderSettings.skybox;
        if (sky == null) { return; }

        //基準面(フリーモード・再インポート前は直前の値のまま)。固体表面以外は地表を描かず、高度0より下にも大気が続く
        if (refSurface_planet != null && bodyIndex >= 0 && bodyIndex < refSurface_planet.Length)
        {
            obs_refSurface = refSurface_planet[bodyIndex];
        }
        sky.SetFloat("_SurfaceType", obs_refSurface);

        if (groundTex_planet == null) { return; }
        Texture2D tex = null;
        if (bodyIndex >= 0 && bodyIndex < groundTex_planet.Length && obs_refSurface == REF_SURFACE_SOLID) { tex = groundTex_planet[bodyIndex]; }

        if (tex != null) { sky.SetTexture("_GroundTex", tex); }
        sky.SetFloat("_GroundEnable", tex != null ? 1f : 0f);
    }

    /// <summary>
    /// 観測者のいる天体の大気(Importer が書き込んだ天体ごとの大気)を、今の大気の値(atm*・absorb*_layer)に写す。
    /// 大気の番号が変わったときだけ写す。フリーモード・大気のない天体・再インポート前(配列がない)は今の大気のまま。
    /// isResetDensity なら大気密度 atmOpacity を大気の初期値にする(最初に写すときは、インスペクタ・同期の値を保つため変えない)。
    /// 空のマテリアルのキーワード _LAYER_SCATTER も isUseLayerScatter に合わせる
    /// </summary>
    private void ApplyObsAtmosphere(int bodyIndex, bool isResetDensity)
    {
        if (atmIndex_planet == null || bodyIndex < 0 || bodyIndex >= atmIndex_planet.Length) { return; }
        int a = atmIndex_planet[bodyIndex];
        if (a < 0 || scaleHeight_atm == null || a >= scaleHeight_atm.Length) { return; }
        if (a == atm_currentIndex) { return; }

        bool isFirst = atm_currentIndex == -1;
        atm_currentIndex = a;

        isAtmImported = true;
        atmScaleHeight = scaleHeight_atm[a];
        atmPlanetRadius = planetRadius_atm[a];
        atmZenithOpticalDepth = zenithOpticalDepth_atm[a];
        atmMieRatio = mieRatio_atm[a];
        atmMieG = mieG_atm[a];
        atmLUT = lut_atm[a];
        atmLutBrightness = lutBrightness_atm[a];
        atmLayerScatterBrightness = layerScatterBrightness_atm[a];
        isUseLayerScatter = isUseLayerScatter_atm[a];
        if (isResetDensity && !isFirst)
        {
            atmOpacity = density_atm[a];
            SetAtmOpacitySlider();
        }

        //吸収層(平坦化した配列から、この大気の分を切り出す)
        int start = layerIndex_atm[a];
        int n = layerCount_atm[a];
        absorbBottom_layer = new float[n];
        absorbTop_layer = new float[n];
        absorbTau_layer = new Vector3[n];
        absorbSoftBottom_layer = new float[n];
        absorbSoftTop_layer = new float[n];
        absorbAlbedo_layer = new Vector3[n];
        absorbG_layer = new float[n];
        for (int k = 0; k < n; k++)
        {
            absorbBottom_layer[k] = absorbBottom_atmLayer[start + k];
            absorbTop_layer[k] = absorbTop_atmLayer[start + k];
            absorbTau_layer[k] = absorbTau_atmLayer[start + k];
            absorbSoftBottom_layer[k] = absorbSoftBottom_atmLayer[start + k];
            absorbSoftTop_layer[k] = absorbSoftTop_atmLayer[start + k];
            absorbAlbedo_layer[k] = absorbAlbedo_atmLayer[start + k];
            absorbG_layer[k] = absorbG_atmLayer[start + k];
        }

        //消散層の散乱のキーワード(Importer の ApplyAtmosphere と同じ)
        Material sky = RenderSettings.skybox;
        if (sky != null)
        {
            sky.SetFloat("_LayerScatter", isUseLayerScatter ? 1f : 0f);
            if (isUseLayerScatter) { sky.EnableKeyword("_LAYER_SCATTER"); }
            else { sky.DisableKeyword("_LAYER_SCATTER"); }
        }
    }

    private float sky_prevObserverY; //空に最後に渡した観測者の y(変わったときだけ渡す)
    private bool sky_isObserverYSet; //空に観測者の y を渡したか(false なら必ず渡す)

    /// <summary>
    /// 空(StEAtmosphere)の観測者の高さ _ObserverY に天球(cSphere)の y を渡す。
    /// マテリアルの UseObserverY(_UseObserverY)が ON なら、空はカメラではなくこの高さを使う(Manager の UpdateAtmParams(地上の光の透過率・霧)と同じ点で、
    /// シーンビュー・ライトベイクでもプレイモードと同じ空になる)。OFF なら空はカメラの y を使う。トグルは Manager からは変えない
    /// </summary>
    private void ApplySkyObserverY()
    {
        if (!isUseStEAtmosphere || cSphere == null) { return; }
        Material sky = RenderSettings.skybox;
        if (sky == null) { return; }
        float y = GetSkyObserverY(sky);
        if (sky_isObserverYSet && y == sky_prevObserverY) { return; }
        sky_isObserverYSet = true;
        sky_prevObserverY = y;
        sky.SetFloat("_ObserverY", y); //_UseObserverY はマテリアルの設定のまま(以前は毎回 1 にしていたので OFF にできなかった)
        //地平線も観測者の高さに合わせる(天体の更新を待たない)
        if (atm_isValid) { UpdateHorizonGlobal(CalcSkyObserverH0(sky, y)); }
    }

    //空の観測者の高さ(/H、見えない底から)。固体表面なら海抜0より下は海抜0、それ以外は底まで下がれる(atm_H・atm_floorH は UpdateAtmParams の値)
    private float CalcSkyObserverH0(Material sky, float y)
    {
        float alt = (y - sky.GetFloat("_SeaLevelY")) * sky.GetFloat("_AltitudeScale") * 0.001f / atm_H;
        return Mathf.Max(0f, alt + atm_floorH);
    }

    /// <summary>
    /// 地平線(空の地面・見えない底の球に接する向き)の仰角を求め、シェーダーのグローバル変数 _UdonStE_Horizon(Shaders/StEObserver.cginc)に渡す。
    /// x：仰角の sin = −√(h0 (2X + h0)) / (X + h0)(桁落ちしない形)、y：1 で天体を地平線で隠す(isUseHorizonMask・StEAtmosphere の大気の中・大気の外にいない)
    /// </summary>
    private void UpdateHorizonGlobal(float h0)
    {
        horizon_isValid = atm_isValid && !jump_isSpace;
        horizon_sin = horizon_isValid && h0 > 0f ? -Mathf.Sqrt(h0 * (2f * atm_X + h0)) / (atm_X + h0) : 0f;
        if (!horizon_isPropInit)
        {
            horizonProp = VRCShader.PropertyToID("_UdonStE_Horizon");
            horizon_isPropInit = true;
        }
        Vector4 v = new Vector4(horizon_sin, horizon_isValid && isUseHorizonMask ? 1f : 0f, 0f, 0f);
        if (horizon_isGlobalSet && v == horizon_prevGlobal) { return; }
        horizon_isGlobalSet = true;
        horizon_prevGlobal = v;
        VRCShader.SetGlobalVector(horizonProp, v);
    }

    //地平線の仰角(度)。地平線がなければ 0(従来どおり)
    private float GetHorizonDeg()
    {
        return horizon_isValid ? Mathf.Rad2Deg * Mathf.Asin(Mathf.Clamp(horizon_sin, -1f, 1f)) : 0f;
    }

    //空の観測者の高さ(ワールドの y)。ジャンプ中は高度 jump_altKm を _AltitudeScale で y に直して足す
    private float GetSkyObserverY(Material sky)
    {
        float y = cSphere != null ? cSphere.transform.position.y : 0f;
        if (!isJumping || !(jump_altKm > 0f)) { return y; }
        float kmPerUnit = sky.GetFloat("_AltitudeScale") * 0.001f;
        return kmPerUnit > 0f ? y + jump_altKm / kmPerUnit : y;
    }

    //Importer が今の大気(atm*)を書き込んだときに、その大気の番号を記録する(-1 は天体ごとの大気にない値)
    public void SetAtmCurrentIndex(int index)
    {
        atm_currentIndex = index;
    }

    /// <summary>
    /// StEAtmosphere に大気の値(Importer が AtmosphereAsset から書き込んだもの)を渡す。isAtmImported が OFF ならマテリアルの値のまま。
    /// 天体ごとの大気は ApplyObsAtmosphere が atm* に写してから、ここで渡す
    /// </summary>
    private void ApplyAtmParams(Material sky)
    {
        if (!isAtmImported) { return; }
        sky.SetFloat("_ScaleHeight", atmScaleHeight);
        sky.SetFloat("_PlanetRadius", atmPlanetRadius);
        sky.SetVector("_ZenithOpticalDepth", new Vector4(atmZenithOpticalDepth.x, atmZenithOpticalDepth.y, atmZenithOpticalDepth.z, 0f));
        sky.SetFloat("_MieRatio", atmMieRatio);
        sky.SetFloat("_MieG", atmMieG);
        if (atmLUT != null) { sky.SetTexture("_AtmLUT", atmLUT); }
        //消散層の散乱光の明るさ(物理モードの LUT の明るさ × 倍率。大気の散乱と同じ尺度にする)
        sky.SetFloat("_ScatterBrightness", atmLutBrightness * atmLayerScatterBrightness);
    }

    /// <summary>
    /// StEAtmosphere に吸収層を渡す。層ごとに個別のプロパティ(_AbsorbShell0〜3 / _AbsorbTau0〜3)に入れ、使わない層は 0 にする。
    /// 層の数は absorbBottom_layer / absorbTop_layer / absorbTau_layer の短い方(最大 MAX_ABSORB_LAYER)
    /// _AbsorbShell の zw には縁の幅(absorbSoftBottom_layer / absorbSoftTop_layer。足りない番号は0)を、層の厚さの半分までにクランプして入れる
    /// </summary>
    private void ApplyAbsorbLayers(Material sky)
    {
        //プロパティ名(毎回の文字列連結を避けるため初回だけ作る)
        if (skyProp_absorbShell == null)
        {
            skyProp_absorbShell = new string[MAX_ABSORB_LAYER];
            skyProp_absorbTau = new string[MAX_ABSORB_LAYER];
            skyProp_absorbScatter = new string[MAX_ABSORB_LAYER];
            for (int j = 0; j < MAX_ABSORB_LAYER; j++)
            {
                skyProp_absorbShell[j] = "_AbsorbShell" + j;
                skyProp_absorbTau[j] = "_AbsorbTau" + j;
                skyProp_absorbScatter[j] = "_AbsorbScatter" + j;
            }
        }

        int n = 0;
        if (absorbBottom_layer != null && absorbTop_layer != null && absorbTau_layer != null)
        {
            n = Mathf.Min(Mathf.Min(absorbBottom_layer.Length, absorbTop_layer.Length), Mathf.Min(absorbTau_layer.Length, MAX_ABSORB_LAYER));
        }

        for (int j = 0; j < MAX_ABSORB_LAYER; j++)
        {
            if (j < n)
            {
                Vector3 tau = absorbTau_layer[j];
                float bottom = absorbBottom_layer[j];
                float top = absorbTop_layer[j];
                float halfThick = Mathf.Max(top - bottom, 0f) * 0.5f;
                float softBottom = (absorbSoftBottom_layer != null && j < absorbSoftBottom_layer.Length) ? absorbSoftBottom_layer[j] : 0f;
                float softTop = (absorbSoftTop_layer != null && j < absorbSoftTop_layer.Length) ? absorbSoftTop_layer[j] : 0f;
                softBottom = Mathf.Clamp(softBottom, 0f, halfThick);
                softTop = Mathf.Clamp(softTop, 0f, halfThick);
                sky.SetVector(skyProp_absorbShell[j], new Vector4(bottom, top, softBottom, softTop));
                sky.SetVector(skyProp_absorbTau[j], new Vector4(tau.x, tau.y, tau.z, 0f));
                //消散層の散乱(rgb: 単一散乱アルベド ω、a: 非対称係数 g)。シェーダーのキーワード _LAYER_SCATTER が ON のときだけ使われる
                Vector3 albedo = GetLayerAlbedo(j);
                sky.SetVector(skyProp_absorbScatter[j], new Vector4(albedo.x, albedo.y, albedo.z, GetLayerG(j)));
            }
            else
            {
                sky.SetVector(skyProp_absorbShell[j], Vector4.zero);
                sky.SetVector(skyProp_absorbTau[j], Vector4.zero);
                sky.SetVector(skyProp_absorbScatter[j], Vector4.zero);
            }
        }
        sky.SetFloat("_AbsorbLayerCount", n);
    }

    /// <summary>
    /// 空(StEAtmosphere)の露出(_Brightness の skyLightBase を除いた部分)。地上のライトと同じ相対ライティング。
    /// 地上は各ライトに G = LogScaling(F) / F(F は地表の全光量)を掛けているのと同じなので、空も選んだライトの放射束の合計に
    /// 1つのゲインを掛ける(光源どうしの比 _LightIntensity は変えない。明るい光源だけを弱めると、薄明が消える・月が太陽並みになるなどで破綻する)。
    /// 順応量 F_adapt = skyAdaptFlux(fluxAllSurface + 空の明るさの見積もり skyDiffuseFlux。CalcSkyLightEff で求め、地上のライト・環境光と共通)。
    /// 空自身の明るさを含めるので、日没直後に地表の全光量が落ちても、太陽に照らされた空のゲインは上がりすぎない。
    /// skyAdaptStrength で、順応なし(LogScaling(合計))と順応ありを対数で混ぜる
    /// </summary>
    private float CalcSkyExposure(float totalFlux)
    {
        //順応なし：候補すべての合計で決めた明るさ(弱いライトを切っても、残ったライトの明るさが変わらないよう、選んだ分の割合を掛ける)
        float bNoAdapt = skyLightFluxAll > 0f ? LogScaling(skyLightFluxAll) * (totalFlux / skyLightFluxAll) : 0f;
        if (!atm_isValid || isSkyLightFluxOrder || skyAdaptStrength <= 0f || !(totalFlux > 0f)) { return bNoAdapt; }

        //観測者の順応量(測光・順応の速さを含む。UpdateObserverAdapt)
        float fAdapt = obs_adaptSkyFlux;
        if (!(fAdapt > MIN_F)) { return bNoAdapt; }

        //明順応限界より上は対数圧縮をやめて線形に明るくする(ObsToneScaling)
        float bAdapt = totalFlux * ObsToneScaling(fAdapt) / fAdapt;

        //見える照度の下限(暗所視境界 thresholdLx)を下回ったら、地上のライト(GetBelow)と同じく照度に比例して暗くする
        //(ゲインは空自身の明るさで正規化されるので、これがないとどんなに暗い薄明でも順応後の明るさまで持ち上がる)
        float adaptLx = fAdapt * GetLxPerFlux(skyAdaptFlux, skyAdaptLx);
        if (thresholdLx > 0f && adaptLx < thresholdLx) { bAdapt *= Mathf.Max(adaptLx, 0f) / thresholdLx; }

        if (!(bAdapt > 0f) || !(bNoAdapt > 0f)) { return bAdapt > 0f ? bAdapt : 0f; }

        //対数で混ぜる(露出は比で効くので)
        return Mathf.Pow(bNoAdapt, 1f - skyAdaptStrength) * Mathf.Pow(bAdapt, skyAdaptStrength);
    }

    /// <summary>
    /// ライトごとの空への寄与の見積もり skyLightEff(大気上端の放射束 × EstimateSkyLuminance)と、順応量を求める(UpdateLight から呼ぶ。fluxAllSurface を求めた後)。
    /// skyDiffuseFlux = skyAdaptWeight × Σ skyLightEff(空の明るさ。地表を照らす天空光とみなす)、
    /// skyAdaptFlux = fluxAllSurface + skyDiffuseFlux、skyAdaptLx はその照度。空の露出と、地上のライト・環境光(isUseSkyAdaptGround)で共通に使う。
    /// StEAtmosphere を使わないとき・見積もりがすべて0(宇宙から見下ろすときなど)は、skyLightEff を大気上端の放射束にし、skyDiffuseFlux = 0
    /// </summary>
    private void CalcSkyLightEff()
    {
        int n = L_lightObj.Length;
        if (skyLightEff == null || skyLightEff.Length != n) { skyLightEff = new float[n]; }

        Material sky = RenderSettings.skybox;
        bool isEstimate = isUseStEAtmosphere && atm_isValid && sky != null && !jump_isSpace;
        float mieRatio = isEstimate ? (isAtmImported ? atmMieRatio : sky.GetFloat("_MieRatio")) : 0f;
        float mieG = isEstimate ? (isAtmImported ? atmMieG : sky.GetFloat("_MieG")) : 0f;

        skyLightFluxAll = 0f;
        skyLightEffMax = 0f;
        float sumEff = 0f;
        //雲：空のうち雲に覆われた割合を、空の明るさの代わりに雲の明るさの見積もりにする(順応量だけ。skyLightEff は空のまま)
        float cloudFrac = isEstimate ? GetCloudAdaptFraction() : 0f;
        float cloudDelta = 0f; //雲による空の明るさの見積もりの増減(Σ 放射束 × 割合 × (雲 - 空))
        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];
            skyLightEff[i] = 0f;
            if (!(L_flux[i] > 0f) || L_lightVector[i] == Vector3.zero) { continue; }
            skyLightFluxAll += L_flux[i];
            float skyLum = isEstimate ? EstimateSkyLuminance(L_lightVector[i], mieRatio, mieG) : 1f;
            skyLightEff[i] = L_flux[i] * skyLum;
            if (!(skyLightEff[i] - skyLightEff[i] == 0f)) { skyLightEff[i] = 0f; skyLum = 0f; } //NaN・無限大は0(SanitizeFlux と同じ判定)
            sumEff += skyLightEff[i];
            if (skyLightEff[i] > skyLightEffMax) { skyLightEffMax = skyLightEff[i]; }
            if (cloudFrac > 0f)
            {
                float d = L_flux[i] * cloudFrac * (EstimateCloudLuminance(L_lightVector[i]) - skyLum);
                if (d - d == 0f) { cloudDelta += d; }
            }
        }

        //見積もりがすべて0なら、大気上端の放射束の順で選ぶ(順応はしない)
        isSkyLightFluxOrder = !isEstimate || !(skyLightEffMax > MIN_F);
        if (isSkyLightFluxOrder && isEstimate)
        {
            skyLightEffMax = 0f;
            for (int ai = 0; ai < L_activeCount; ai++)
            {
                int i = L_active[ai];
                skyLightEff[i] = (L_flux[i] > 0f && L_lightVector[i] != Vector3.zero) ? L_flux[i] : 0f;
                if (skyLightEff[i] > skyLightEffMax) { skyLightEffMax = skyLightEff[i]; }
            }
        }

        skyDiffuseFlux = isSkyLightFluxOrder ? 0f : skyAdaptWeight * Mathf.Max(sumEff + cloudAdaptWeight * cloudDelta, 0f);
        skyAdaptFlux = fluxAllSurface + skyDiffuseFlux;
        skyAdaptLx = fluxAllSurface_lx + skyDiffuseFlux * LX;
    }

    //地表の照度に当たる放射束(直接光 fluxAllSurface + 天空光 skyDiffuseFlux)。
    //地平線の下の光源は直接光の透過率がほぼ0になるので、薄明の明るさは天空光だけが持つ。
    //照度の表示・星空・光点と光芒の昼間の抑制に使う(StEAtmosphere を使わないときは skyDiffuseFlux = 0 で fluxAllSurface と同じ)
    private float GetIlluminanceFlux()
    {
        float f = fluxAllSurface + skyDiffuseFlux;
        return f > 0f ? f : fluxAllSurface;
    }

    //GetIlluminanceFlux の照度(lx)
    private float GetIlluminanceLx()
    {
        return fluxAllSurface_lx + skyDiffuseFlux * LX;
    }

    //-------------------------------
    //観測者の見え方(ObserverProfile)

    /// <summary>
    /// 今のプロファイル(currentPresetIndex)の見え方を profile_* の配列から読む。番号が変わったときだけ読み(force なら必ず)、
    /// 変わったときは順応と残像をやり直す(新しい目は即座にその場の明るさに慣れているとみなす)。
    /// 配列がない(再インポート前)ときは、暗所視境界などは今の値のまま、感度1・明順応限界なし・即座に順応・全体測光・プルキンエ現象と残像なし(従来と同じ動作)
    /// </summary>
    private void ApplyObserverProfile(bool force)
    {
        int p = currentPresetIndex;
        if (!force && p == obs_profileIdxPrev) { return; }
        if (p != obs_profileIdxPrev)
        {
            obs_isAdaptInit = false;
            obs_saturationLoad = 0f;
        }
        obs_profileIdxPrev = p;

        if (profile_sensitivity == null || profile_afterimageRecoveryTime == null || p < 0
            || p >= profile_sensitivity.Length || p >= profile_afterimageRecoveryTime.Length)
        {
            if (!obs_isWarnedProfile)
            {
                obs_isWarnedProfile = true; //毎回出すとログが溢れるので最初の1回だけ
                Debug.LogWarning("StE_Observer: 観測者プロファイルの見え方の配列がありません。StarSystemImporter で再インポートしてください(従来の動作になります)");
            }
            obs_isWhiteValid = false;
            return;
        }

        obs_sensitivity = Mathf.Max(profile_sensitivity[p], 0f);
        thresholdLx = Mathf.Max(profile_scotopicLx[p], 0f);
        obs_photopicLx = Mathf.Max(profile_photopicLx[p], 0f);
        dynamicRange = profile_dynamicRange[p];

        spikeCount = Mathf.Max(profile_spikeCount[p], 0);
        spikeAngle = profile_spikeAngle[p];
        spikeWidthMin = profile_spikeWidthMin[p];
        spikeWidthExponent = profile_spikeWidthExponent[p];
        resolvingPower = Mathf.Max(profile_resolvingPower[p], 0.01f);
        observerPSF = profile_psf[p];

        obs_adaptBrightTime = Mathf.Max(profile_adaptBrightTime[p], 0f);
        obs_adaptDarkTime = Mathf.Max(profile_adaptDarkTime[p], 0f);
        obs_meteringMode = profile_meteringMode[p];
        obs_meteringAngle = profile_meteringAngle[p];
        obs_meteringSourceGain = Mathf.Max(profile_meteringSourceGain[p], 0f);

        //暗所視の色は輝度を1に正規化する(輝度を保ったまま色だけを変える)
        Color tint = profile_purkinjeTint[p];
        float tintLum = 0.2126f * tint.r + 0.7152f * tint.g + 0.0722f * tint.b;
        obs_purkinjeTint = tintLum > 0f ? new Color(tint.r / tintLum, tint.g / tintLum, tint.b / tintLum, 1f) : Color.white;
        obs_purkinjeStrength = Mathf.Clamp01(profile_purkinjeStrength[p]);
        obs_purkinjeRange = Mathf.Max(profile_purkinjeRange[p], 0.01f);

        obs_afterimageDepth = Mathf.Clamp01(profile_afterimageDepth[p]);
        obs_afterimageBuildTime = Mathf.Max(profile_afterimageBuildTime[p], 0.01f);
        obs_afterimageRecoveryTime = Mathf.Max(profile_afterimageRecoveryTime[p], 0.01f);

        //白の基準: その色温度の分光感度の色(最大成分1)。どれかの成分が0なら使わない
        obs_isWhiteValid = false;
        if (profile_whiteTeff != null && p < profile_whiteTeff.Length && profile_whiteTeff[p] > 0f
            && profile_count != null && p < profile_count.Length && profile_count[p] > 0)
        {
            Color w = ColorScaling(TempToColor(profile_teff, profile_color, profile_count[p], profile_index[p], profile_whiteTeff[p], 1.0f));
            if (w.r > 0f && w.g > 0f && w.b > 0f)
            {
                obs_whiteColor = w;
                obs_isWhiteValid = true;
            }
        }
    }

    /// <summary>
    /// 色温度を、今のプロファイルの分光感度の色に変換する。isUseWhiteReference が ON なら、白の基準の色温度の色で成分ごとに割り、
    /// 元の色と同じ最大成分に揃える(白の基準の温度の光が白になる)
    /// </summary>
    private Color ObsTempToColor(float teff)
    {
        Color c = TempToColor(profile_teff, profile_color, profile_count[currentPresetIndex], profile_index[currentPresetIndex], teff, 1.0f);
        if (!isUseWhiteReference || !obs_isWhiteValid) { return c; }

        float m0 = Mathf.Max(c.r, Mathf.Max(c.g, c.b));
        Color s = ColorScaling(new Color(c.r / obs_whiteColor.r, c.g / obs_whiteColor.g, c.b / obs_whiteColor.b, 1f));
        return new Color(s.r * m0, s.g * m0, s.b * m0, 1f);
    }

    /// <summary>
    /// 順応量の対数圧縮。明順応限界(obs_photopicLx)までは LogScaling、超えた分は対数圧縮が効かず線形に増える(限界で値と傾きを連続にする)
    /// </summary>
    private float ObsToneScaling(float f)
    {
        if (isUseLegacyRelativeLighting || !(obs_photopicLx > 0f)) { return LogScaling(f); } //旧相対ライティングは常に対数圧縮
        float limit = obs_photopicLx / LX;
        if (!(f > limit)) { return LogScaling(f); }
        return LogScaling(limit) + LogScalingSlope(limit) * (f - limit);
    }

    //LogScaling の傾き(x > 0)。x ≥ 1 では log10(x) + 1、x < 1 では 1 / (1 - log10(x)) の微分
    private float LogScalingSlope(float x)
    {
        float lg = Mathf.Log10(x);
        if (lg > 0f) { return 1f / (x * LN10); }
        float d = 1f - lg;
        return 1f / (d * d * x * LN10);
    }

    //放射束から照度(lx)への換算の比(環境光は lx で足しているので、合計の比で換算する)
    private float GetLxPerFlux(float flux, float lx)
    {
        return flux > MIN_F ? lx / flux : LX;
    }

    /// <summary>
    /// 測光(中央重点・スポット)で順応量に足す、視野に入った光源の直接光(放射束)。頭の正面からの角度で重みを付ける。
    /// 中央重点は exp(-(角度 / meteringAngle)²)、スポットは meteringAngle の円錐(縁の 20% でなめらかに0)。全体測光・プレイヤーがいないときは0
    /// </summary>
    private float CalcMeteringFlux()
    {
        if (obs_meteringMode <= 0 || !(obs_meteringSourceGain > 0f)) { return 0f; }
        if (obs_isAdaptInstant) { return 0f; } //エディタのプレビュー(OnValidate)ではプレイヤーがいないので全体測光にする
        VRCPlayerApi player = Networking.LocalPlayer;
        if (!Utilities.IsValid(player)) { return 0f; }

        Vector3 forward = player.GetTrackingData(VRCPlayerApi.TrackingDataType.Head).rotation * Vector3.forward;
        float ang = Mathf.Max(obs_meteringAngle, 0.5f) * Mathf.Deg2Rad;
        float sum = 0f;
        for (int ai = 0; ai < L_activeCount; ai++)
        {
            int i = L_active[ai];
            float f = L_flux_surface[i] * L_exposureness[i]; //地平線の下に隠れた分は数えない
            if (!(f > 0f) || L_lightVector[i] == Vector3.zero) { continue; }

            float theta = Mathf.Acos(Mathf.Clamp(Vector3.Dot(forward, L_lightVector[i]), -1f, 1f));
            float w;
            if (obs_meteringMode == 1)
            {
                float x = theta / ang;
                w = Mathf.Exp(-x * x);
            }
            else
            {
                float t = Mathf.Clamp01((ang - theta) / (ang * 0.2f));
                w = t * t * (3f - 2f * t);
            }
            sum += w * f;
        }
        return sum * obs_meteringSourceGain;
    }

    //順応量を目標へ対数で近づける。明るくなるときは明順応、暗くなるときは暗順応の時定数(0なら即座)
    private float AdaptStep(float current, float target, float dt)
    {
        if (!(target > MIN_F)) { target = MIN_F; }
        if (!(current > MIN_F)) { return target; }
        float tau = target > current ? obs_adaptBrightTime : obs_adaptDarkTime;
        if (!(tau > 0f)) { return target; }
        float k = 1f - Mathf.Exp(-dt / tau);
        return Mathf.Exp(Mathf.Lerp(Mathf.Log(current), Mathf.Log(target), k));
    }

    /// <summary>
    /// 観測者の順応(UpdateLight / UpdateSkyPreview で CalcSkyLightEff の後に呼ぶ)。
    /// ① 測光：目標 = 全体の順応量(空 skyAdaptFlux、地上 groundAdaptFlux の元)+ CalcMeteringFlux
    /// ② 順応の速さ：実時間(Time.time)で目標に近づける。初回・プロファイルを変えたとき・プレビュー(obs_isAdaptInstant)は即座
    /// ③ 残像：目標が明順応限界を超えている間は飽和の時間を貯め(afterimageBuildTime まで)、超えていなければ afterimageRecoveryTime で減らす。
    ///    感度は 1 − afterimageDepth × 貯めた割合 まで落ちる。obs_gain = 感度 × これ
    /// ④ プルキンエ現象：順応量が暗所視境界を下回った桁数で強さを決める
    /// ⑤ 露出の補正 obs_exposureCor：今の地上の光量に即座に順応したとき(LogScaling)に対する、実際の順応量でのゲイン(ObsToneScaling)の比。
    ///    順応した値を直接使わない天体メッシュ・光点・塵円盤・雲に掛ける
    /// isUseLegacyRelativeLighting が ON なら旧相対ライティング: 測光なし・即座に順応・残像なし・白への飽和なし(ObsToneScaling も LogScaling)で、
    /// 順応量はその場の全光量と同じになり、露出の補正は1になる
    /// </summary>
    private void UpdateObserverAdapt()
    {
        bool isLegacy = isUseLegacyRelativeLighting;
        float skyTarget = skyAdaptFlux;
        float groundTarget = isUseSkyAdaptGround ? skyAdaptFlux : fluxAllSurface;
        float groundTargetLx = isUseSkyAdaptGround ? skyAdaptLx : fluxAllSurface_lx;
        float meter = isLegacy ? 0f : CalcMeteringFlux();

        float now = Time.time;
        float dt = now - obs_adaptTime;
        obs_adaptTime = now;
        bool isInstant = isLegacy || obs_isAdaptInstant || !obs_isAdaptInit || !(dt >= 0f);
        if (isLegacy) { obs_saturationLoad = 0f; } //残像は使わない(戻したときに古い飽和が残らないよう消す)
        obs_isAdaptInit = true;

        if (isInstant)
        {
            obs_adaptSkyFlux = Mathf.Max(skyTarget + meter, 0f);
            obs_adaptGroundFlux = Mathf.Max(groundTarget + meter, 0f);
        }
        else
        {
            obs_adaptSkyFlux = AdaptStep(obs_adaptSkyFlux, skyTarget + meter, dt);
            obs_adaptGroundFlux = AdaptStep(obs_adaptGroundFlux, groundTarget + meter, dt);
        }

        float lxPerFlux = GetLxPerFlux(groundTarget, groundTargetLx);
        groundAdaptFlux = obs_adaptGroundFlux;
        groundAdaptLx = groundAdaptFlux * lxPerFlux;
        obs_adaptLx = groundAdaptLx;

        //残像(飽和は目に入っている光で判定する。プレビューでは貯めない)
        if (!isInstant)
        {
            float targetLx = (groundTarget + meter) * lxPerFlux;
            bool isSaturated = obs_photopicLx > 0f && targetLx > obs_photopicLx;
            if (isSaturated) { obs_saturationLoad = Mathf.Min(obs_saturationLoad + dt, obs_afterimageBuildTime); }
            else { obs_saturationLoad *= Mathf.Exp(-dt / obs_afterimageRecoveryTime); }
        }
        float afterimage = 1f - obs_afterimageDepth * Mathf.Clamp01(obs_saturationLoad / obs_afterimageBuildTime);
        obs_gain = obs_sensitivity * afterimage;

        //白への飽和: 順応量が明順応限界を超えた桁数(whiteOutRange 桁で最大)。限界の内側では白に寄せない
        obs_whiteOut = 0f;
        if (!isLegacy && obs_photopicLx > 0f && groundAdaptLx > obs_photopicLx)
        {
            obs_whiteOut = Mathf.Clamp01(Mathf.Log10(groundAdaptLx / obs_photopicLx) / Mathf.Max(whiteOutRange, 0.1f));
        }

        //プルキンエ現象
        obs_scotopic = 0f;
        if (obs_purkinjeStrength > 0f && thresholdLx > 0f && groundAdaptLx < thresholdLx)
        {
            float decades = Mathf.Log10(thresholdLx / Mathf.Max(groundAdaptLx, 1e-12f));
            obs_scotopic = obs_purkinjeStrength * Mathf.Clamp01(decades / obs_purkinjeRange);
        }

        //露出の補正
        obs_exposureCor = 1f;
        if (groundTarget > MIN_F && groundAdaptFlux > MIN_F)
        {
            float cor = (ObsToneScaling(groundAdaptFlux) / groundAdaptFlux) / (LogScaling(groundTarget) / groundTarget);
            if (cor - cor == 0f) { obs_exposureCor = Mathf.Clamp(cor, 1e-4f, 1e4f); } //NaN・無限大は1のまま
        }
    }

    //暗所視境界の下で、輝度を保ったまま色を抜いて暗所視の色に寄せる(シェーダーの StE_Purkinje と同じ式)
    private Color ObsPurkinje(Color c)
    {
        if (!(obs_scotopic > 0f)) { return c; }
        float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
        Color s = new Color(lum * obs_purkinjeTint.r, lum * obs_purkinjeTint.g, lum * obs_purkinjeTint.b, c.a);
        return Color.Lerp(c, s, obs_scotopic);
    }

    /// <summary>
    /// 観測者の見え方をシェーダーのグローバル変数に渡す(Shaders/StEObserver.cginc。Udon からは _Udon で始まる名前だけ設定できる)。
    /// 感度 × 残像(_UdonStE_ObsGain)・プルキンエ現象・白に潰し始める明るさ・最終的な明るさの上限・にじみの上限
    /// </summary>
    private void UpdateObserverShaderGlobals()
    {
        if (!obs_isPropInit)
        {
            obsProp_enable = VRCShader.PropertyToID("_UdonStE_ObsEnable");
            obsProp_gain = VRCShader.PropertyToID("_UdonStE_ObsGain");
            obsProp_scotopic = VRCShader.PropertyToID("_UdonStE_Scotopic");
            obsProp_scotopicTint = VRCShader.PropertyToID("_UdonStE_ScotopicTint");
            obsProp_whiteKnee = VRCShader.PropertyToID("_UdonStE_WhiteKnee");
            obsProp_outputMax = VRCShader.PropertyToID("_UdonStE_OutputMax");
            obsProp_bloomMax = VRCShader.PropertyToID("_UdonStE_BloomMax");
            obsProp_whiteOut = VRCShader.PropertyToID("_UdonStE_WhiteOut");
            obs_isPropInit = true;
        }

        VRCShader.SetGlobalFloat(obsProp_enable, isUseObserverShader ? 1f : 0f);
        VRCShader.SetGlobalFloat(obsProp_gain, obs_gain);
        VRCShader.SetGlobalFloat(obsProp_scotopic, obs_scotopic);
        VRCShader.SetGlobalVector(obsProp_scotopicTint, new Vector4(obs_purkinjeTint.r, obs_purkinjeTint.g, obs_purkinjeTint.b, 1f));
        VRCShader.SetGlobalFloat(obsProp_whiteKnee, whiteKnee);
        VRCShader.SetGlobalFloat(obsProp_outputMax, outputMax);
        VRCShader.SetGlobalFloat(obsProp_bloomMax, bloomMax);
        VRCShader.SetGlobalFloat(obsProp_whiteOut, obs_whiteOut);
    }

    //---------------- 空光ライトマップ(StE ライトベイク) ----------------
    //Static オブジェクトの空からの間接光 = (ベイクした SkyLM / 開けた場所の空光) × 今の環境光。
    //ベイクは scripts/Editor/StESkyLightmapBaker.cs、描画は Shaders/StESkyLightmapStandard.shader
    public const int SKYLM_OFF = 0;
    public const int SKYLM_MEDIUM = 1; //昼の空だけ
    public const int SKYLM_HIGH = 2; //朝・昼・夕の空を主星の向きで混ぜる
    [HideInInspector] public int skyLM_mode; //SKYLM_*。StESkyLightmapBaker が書き込む
    [HideInInspector] public Vector3[] skyLM_sunDir; //ベイクしたときの主星の向き(ワールド。0: 朝 1: 昼 2: 夕)。StESkyLightmapBaker が書き込む
    private Color skyLM_ambient; //今の空の環境光(RenderSettings.ambientSkyColor と同じ値。UpdateAtmosphere で求める)
    private bool skyLM_isPropInit;
    private int skyLMProp_ambient, skyLMProp_weight;
    private bool editor_isQuiet; //エディタのライトベイクから OnValidate を何度も呼ぶ間、確認用のログを出さない

    /// <summary>
    /// 主星(恒星のライトのうち大気上端の放射束 L_flux が最大のもの)のライト番号。恒星 i のライト番号は i。なければ -1
    /// </summary>
    private int GetMainStarLightIndex()
    {
        if (L_flux == null || L_lightVector == null) { return -1; }
        int n = Mathf.Min(planetLightStartIdx, Mathf.Min(L_flux.Length, L_lightVector.Length));
        int best = -1;
        float bestFlux = 0f;
        for (int i = curStarStart; i < curStarEnd && i < n; i++)
        {
            if (L_flux[i] > bestFlux && L_lightVector[i] != Vector3.zero) { best = i; bestFlux = L_flux[i]; }
        }
        return best;
    }

    /// <summary>
    /// 空光ライトマップの値をシェーダーのグローバル変数に渡す(UpdateAtmosphere の環境光の後)。
    /// _UdonStE_SkyAmbient：今の環境光(rgb。a = 1 で設定済み)、_UdonStE_SkyLMWeight：朝・昼・夕の SkyLM の重み(xyz)
    /// </summary>
    private void UpdateSkyLightmapGlobals()
    {
        if (skyLM_mode <= SKYLM_OFF) { return; }
        if (!skyLM_isPropInit)
        {
            skyLMProp_ambient = VRCShader.PropertyToID("_UdonStE_SkyAmbient");
            skyLMProp_weight = VRCShader.PropertyToID("_UdonStE_SkyLMWeight");
            skyLM_isPropInit = true;
        }
        VRCShader.SetGlobalVector(skyLMProp_ambient, new Vector4(skyLM_ambient.r, skyLM_ambient.g, skyLM_ambient.b, 1f));
        VRCShader.SetGlobalVector(skyLMProp_weight, CalcSkyLMWeight());
    }

    /// <summary>
    /// 朝・昼・夕の SkyLM の重み。主星の向きの水平成分を、ベイクした朝と夕の向きを結ぶ東西の軸に射影した量 s で、
    /// 夕 - 昼 - 朝 の間を直線で補間する(ベイクした時刻ではその SkyLM だけになる)。Medium・データがないときは昼だけ
    /// </summary>
    private Vector4 CalcSkyLMWeight()
    {
        Vector4 noon = new Vector4(0f, 1f, 0f, 0f);
        if (skyLM_mode != SKYLM_HIGH || skyLM_sunDir == null || skyLM_sunDir.Length < 3) { return noon; }

        int li = GetMainStarLightIndex();
        Vector3 d = li >= 0 ? L_lightVector[li] : currentLightVec;
        if (d == Vector3.zero) { return noon; }

        Vector3 hM = new Vector3(skyLM_sunDir[0].x, 0f, skyLM_sunDir[0].z);
        Vector3 hN = new Vector3(skyLM_sunDir[1].x, 0f, skyLM_sunDir[1].z);
        Vector3 hE = new Vector3(skyLM_sunDir[2].x, 0f, skyLM_sunDir[2].z);
        Vector3 east = hM - hE;
        if (east.sqrMagnitude < 1e-8f) { return noon; }
        east = east.normalized;

        float s = Vector3.Dot(new Vector3(d.x, 0f, d.z), east);
        float sM = Vector3.Dot(hM, east);
        float sN = Vector3.Dot(hN, east);
        float sE = Vector3.Dot(hE, east);

        if (s >= sN)
        {
            if (sM - sN < 1e-6f) { return noon; }
            float t = Mathf.Clamp01((s - sN) / (sM - sN));
            return new Vector4(t, 1f - t, 0f, 0f);
        }
        else
        {
            if (sN - sE < 1e-6f) { return noon; }
            float t = Mathf.Clamp01((sN - s) / (sN - sE));
            return new Vector4(0f, 1f - t, t, 0f);
        }
    }

#if !COMPILER_UDONSHARP && UNITY_EDITOR
    //---------------- エディタ専用(StESkyLightmapBaker から呼ぶ。Udon にはコンパイルされない) ----------------
    public long Editor_GetSDate() { return sDate; }

    //シミュレーション時刻を変えて、エディタのプレビュー(OnValidate と同じ更新)をやり直す
    public void Editor_SetSDateAndRefresh(long value)
    {
        sDate = value;
        Editor_Refresh();
    }

    public void Editor_Refresh()
    {
        editor_isQuiet = true;
        OnValidate();
        editor_isQuiet = false;
    }

    //J2000 からの経過秒数(エディタでは sDate をミリ秒として扱う)
    public double Editor_GetSimSeconds() { return GetSimSeconds(); }
    public long Editor_SecondsToSDate(double sec) { return (long)Math.Round(sec * (sd_res > 0 ? sd_res : 1000L)); }

    public string Editor_GetObsBodyName() { return obs_body_name; }

    //主星の向き(ワールド)。なければ zero
    public Vector3 Editor_GetMainStarDir()
    {
        int i = GetMainStarLightIndex();
        return i >= 0 ? L_lightVector[i] : Vector3.zero;
    }

    public Color Editor_GetSkyAmbient() { return skyLM_ambient; }
    public Light[] Editor_GetLightObjs() { return L_lightObj; }
#endif

    /// <summary>
    /// 光源1つ(大気上端の放射束を1とする)が照らす空の明るさの見積もり(輝度の重みの平均)。
    /// シェーダーの計算を代表点 = 観測者として簡略化したもの(LUT の形・密度の補正・吸収層は省く)。
    /// 天頂と、光源の方位の地平線の2方向で求め、明るい方を使う(薄明は光源側の地平線が最も明るいため)
    /// </summary>
    private float EstimateSkyLuminance(Vector3 lightVec, float mieRatio, float mieG)
    {
        if (lightVec == Vector3.zero) { return 0f; }
        Vector3 l = lightVec.normalized;
        float cosSun = l.y;
        float density = Mathf.Max(atmOpacity, 0f);

        //影の境目の高さと、それより上にある空気の割合(シェーダーの ShadowHeight と同じ)
        float hs = atm_h0;
        if (cosSun < 0f)
        {
            float sinChi = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
            hs = Mathf.Max(atm_h0, atm_X / Mathf.Max(sinChi, 1e-4f) - atm_X);
        }
        float litRatio = Mathf.Exp(-Mathf.Min(hs - atm_h0, ATM_MAX_EXPONENT));
        Vector3 sunOptical = atm_tauZ * (density * ChapmanColumn(atm_X, hs, cosSun));

        //天頂(光源との角の cos は cosSun)と、光源の方位の地平線(cos は sin(天頂角))
        float zenith = SkyDirLuminance(atm_colZenith, cosSun, density, sunOptical, litRatio, mieRatio, mieG);
        float cosH = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
        float horizon = SkyDirLuminance(atm_colHorizon, cosH, density, sunOptical, litRatio, mieRatio, mieG);

        //消散層自身の散乱光(天頂方向)を足す(厚い層が光ったときに空が白く飛ばないように)
        zenith += EstimateLayerScatter(cosSun, density);

        return Mathf.Max(zenith, horizon);
    }

    /// <summary>
    /// 順応量に入れる、空のうち雲に覆われた割合(今の雲の被覆率 × 被覆率の倍率 × ジャンプで弱める分)。雲を描かないときは 0
    /// </summary>
    private float GetCloudAdaptFraction()
    {
        int c = cloud_current;
        if (cloudAdaptWeight <= 0f || cloudMode == CLOUD_MODE_OFF || jump_isSpace || !(jump_atmFade > 0f)) { return 0f; }
        if (c < 0 || cover_cloud == null || c >= cover_cloud.Length || map_cloud == null || c >= map_cloud.Length || map_cloud[c] == null) { return 0f; }
        return Mathf.Clamp01(cover_cloud[c].x * coverage) * Mathf.Clamp01(jump_atmFade);
    }

    /// <summary>
    /// 光源1つ(大気上端の放射束を1とする)が照らす今の雲の明るさの見積もり(EstimateSkyLuminance と同じ単位。輝度の重みの平均)。
    /// = 雲の明るさの倍率 × アルベド × 観測者の高さでの光源側の透過率(影の境目より上の割合を含む) × (日の当たる側と雲の底の平均)。
    /// 日の当たる側は位相関数を全方向で平均した 1、雲の底はシェーダーの散乱して届く光 2 cos × T_d(T_d = 1 / (1 + 0.75 (1 - ωg) τ)。CLOUD_DIFFUSE_K・GAIN と揃える)
    /// </summary>
    private float EstimateCloudLuminance(Vector3 lightVec)
    {
        int c = cloud_current;
        if (lightVec == Vector3.zero || c < 0 || scatter_cloud == null || c >= scatter_cloud.Length) { return 0f; }
        Vector3 l = lightVec.normalized;
        float cosSun = l.y;
        float density = Mathf.Max(atmOpacity, 0f);

        //影の境目の高さと透過率(EstimateSkyLuminance と同じ)
        float hs = atm_h0;
        if (cosSun < 0f)
        {
            float sinChi = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
            hs = Mathf.Max(atm_h0, atm_X / Mathf.Max(sinChi, 1e-4f) - atm_X);
        }
        float litRatio = Mathf.Exp(-Mathf.Min(hs - atm_h0, ATM_MAX_EXPONENT));
        Vector3 sunOptical = atm_tauZ * (density * ChapmanColumn(atm_X, hs, cosSun));
        Vector3 sunTrans = new Vector3(
            Mathf.Exp(-Mathf.Min(Mathf.Max(sunOptical.x, 0f), ATM_MAX_EXPONENT)),
            Mathf.Exp(-Mathf.Min(Mathf.Max(sunOptical.y, 0f), ATM_MAX_EXPONENT)),
            Mathf.Exp(-Mathf.Min(Mathf.Max(sunOptical.z, 0f), ATM_MAX_EXPONENT)));

        Vector4 sc = scatter_cloud[c];
        Vector3 albedo = new Vector3(Mathf.Clamp01(sc.x), Mathf.Clamp01(sc.y), Mathf.Clamp01(sc.z));
        float albedoLum = TransmittanceLuminance(albedo);
        float omegaG = (albedo.x + albedo.y + albedo.z) / 3f * Mathf.Clamp(sc.w, -0.99f, 0.99f);
        float tau = Mathf.Max(cover_cloud[c].z, 0f);
        float diffT = 1f / (1f + CLOUD_DIFFUSE_K * Mathf.Clamp01(1f - omegaG) * tau);
        float shade = 0.5f * (1f + cloudDiffuseGain * Mathf.Clamp01(cosSun) * diffT);
        return cloudBrightness * albedoLum * TransmittanceLuminance(sunTrans) * litRatio * shade;
    }

    /// <summary>
    /// 光源1つ(大気上端の放射束を1とする)が照らす空から、雲が受ける環境光の色(RGB、EstimateSkyLuminance と同じ単位)。
    /// 上の半球の空の平均(天頂と、光源から方位が 90° 離れた地平線の平均)× 半球から受ける分の 0.5
    /// (等方に散乱する雲が上の半球の一様な空から受ける光は、空の輝度の半分。太陽側の地平線は空の中で最も明るいので使わない)
    /// </summary>
    private Vector3 EstimateSkyAmbientColor(Vector3 lightVec, float mieRatio, float mieG)
    {
        if (lightVec == Vector3.zero) { return Vector3.zero; }
        Vector3 l = lightVec.normalized;
        float cosSun = l.y;
        float density = Mathf.Max(atmOpacity, 0f);

        //影の境目の高さと、それより上にある空気の割合(EstimateSkyLuminance と同じ)
        float hs = atm_h0;
        if (cosSun < 0f)
        {
            float sinChi = Mathf.Sqrt(Mathf.Clamp01(1f - cosSun * cosSun));
            hs = Mathf.Max(atm_h0, atm_X / Mathf.Max(sinChi, 1e-4f) - atm_X);
        }
        float litRatio = Mathf.Exp(-Mathf.Min(hs - atm_h0, ATM_MAX_EXPONENT));
        Vector3 sunOptical = atm_tauZ * (density * ChapmanColumn(atm_X, hs, cosSun));

        Vector3 zenith = SkyDirColor(atm_colZenith, cosSun, density, sunOptical, litRatio, mieRatio, mieG);
        Vector3 side = SkyDirColor(atm_colHorizon, 0f, density, sunOptical, litRatio, mieRatio, mieG);
        return (zenith + side) * 0.25f;
    }

    /// <summary>
    /// 1方向(上向き・地平線の視線。代表点は観測者)の空の明るさ。輝度の重みの平均
    /// = (1 - e^(-視線の光学的厚さ)) × ((1 - Mie比) × Rayleigh の位相 × Rayleigh の透過率 + Mie比 × Mie の位相 × Mie の透過率)
    /// Rayleigh の透過率はシェーダーの RayleighTransmittance の上向きの場合(後半だけ)と同じく視線上で積分したもの
    /// (上空ほど空気が薄く赤化が弱いので、観測者の位置の透過率より明るい)。Mie は観測者(影の境目)の高さでの透過率 × litRatio
    /// </summary>
    private float SkyDirLuminance(float viewColumn, float cosTheta, float density, Vector3 sunOptical, float litRatio, float mieRatio, float mieG)
    {
        return TransmittanceLuminance(SkyDirColor(viewColumn, cosTheta, density, sunOptical, litRatio, mieRatio, mieG));
    }

    //SkyDirLuminance の色(RGB)
    private Vector3 SkyDirColor(float viewColumn, float cosTheta, float density, Vector3 sunOptical, float litRatio, float mieRatio, float mieG)
    {
        //位相関数(シェーダーの PhaseRayleigh / PhaseMie と同じ。等方散乱を1とした値)
        float phaseR = (1f - mieRatio) * 0.75f * (1f + cosTheta * cosTheta);
        float phaseM = mieRatio * (1f - mieG * mieG) / Mathf.Pow(Mathf.Max(1f + mieG * mieG - 2f * mieG * cosTheta, 1e-4f), 1.5f);

        Vector3 opt = atm_tauZ * (density * viewColumn);
        Vector3 scat = new Vector3(
            SkyChannel(opt.x, sunOptical.x, litRatio, phaseR, phaseM),
            SkyChannel(opt.y, sunOptical.y, litRatio, phaseR, phaseM),
            SkyChannel(opt.z, sunOptical.z, litRatio, phaseR, phaseM));
        return scat;
    }

    //SkyDirLuminance の1色分。a：視線の光学的厚さ、b：光源方向の光学的厚さ(影の境目の高さ)、us：影の境目より上にある空気の割合
    private float SkyChannel(float a, float b, float us, float phaseR, float phaseM)
    {
        float amount = 1f - Mathf.Exp(-Mathf.Min(a, ATM_MAX_EXPONENT)); //散乱の量

        //Rayleigh：シェーダーの RayleighTransmittance(c = 0, xp = 0)。後半 x ∈ [a(1 - us), a] で太陽側が b → 0 と変わる
        float usSafe = Mathf.Max(us, 1e-6f);
        float x0 = Mathf.Clamp(a - us * a, 0f, a);
        float transR = SegmentScatterF(x0, a, b * ((a - x0) / Mathf.Max(a, 1e-6f)) / usSafe, 0f) / Mathf.Max(amount, 1e-6f);

        //Mie：観測者(影の境目)の高さでの透過率
        float transM = Mathf.Exp(-Mathf.Min(b, ATM_MAX_EXPONENT)) * us;

        return amount * (phaseR * transR + phaseM * transM);
    }

    //シェーダーの SegmentScatter の1色分。∫ e^(-x - s(x)) dx(x ∈ [x0, x1]、s は s0 → s1 と線形)
    private float SegmentScatterF(float x0, float x1, float s0, float s1)
    {
        float L = Mathf.Max(x1 - x0, 0f);
        float E0 = x0 + s0;
        float E1 = x1 + s1;
        float dE = E1 - E0;
        float e0 = Mathf.Exp(-Mathf.Min(E0, ATM_MAX_EXPONENT));
        float e1 = Mathf.Exp(-Mathf.Min(E1, ATM_MAX_EXPONENT));
        if (Mathf.Abs(dE) < 1e-4f) { return L * e0; }
        return L * (e0 - e1) / dE;
    }

    public void UpdateStarMap()
    {
        //starMapMat.SetFloat("_brightness");
        starMap.transform.rotation = view_surfaceQUnity;

        float atmCor;

        if (atmOpacity != 0)
        {
            atmCor = LogScaling(LogScaling(GetIlluminanceLx()) * atmOpacity * atmOpacity);
        }
        else
        {
            atmCor = 0;
        }

        //星空は地表の照度(天空光を含む。薄明の空で星が明るく出ないように)で決める(intensityAll は順応量を使うので、ここでは使わない)
        starMapMat.SetFloat("_brightness", 1 * LogScaling(GetIlluminanceFlux()) * atmCor);
        starMapMat.SetVector("_LightVector", currentLightVec);

        //大気の透過率(シェーダーが視線ごとに空と同じ Chapman で求め、地面・見えない底に当たる視線は0にする)
        //x 地面(固体表面のない天体は見えない底)の半径 / H、y 観測者の高さ / H(その面から)、z 密度、w 大気があれば1
        //tauZ はその面から天頂方向の光学的厚さ(UpdateAtmParams で基準面・底を反映済み)。吸収層は含めない
        if (atm_isValid)
        {
            starMapMat.SetVector("_StarAtm", jump_isSpace ? Vector4.zero : new Vector4(atm_X, atm_h0, Mathf.Max(atmOpacity, 0f), 1f));
            starMapMat.SetVector("_StarTauZ", new Vector4(atm_tauZ.x, atm_tauZ.y, atm_tauZ.z, 0f));
        }
        else
        {
            starMapMat.SetVector("_StarAtm", Vector4.zero); //StEAtmosphere を使わないときは減光しない
        }
        //Debug.Log("starBrt" + 1 * (intensityAll * atmCor / intensityBase));
        starMap.SetPropertyBlock(starMapMat);
    }

    //雲に空のマテリアルから写すプロパティ(大気・吸収層・光源・観測者の高さ・明るさ。UpdateStEAtmosphere が空に設定した後の値)
    private string[] cloudProp_skyFloat, cloudProp_skyVector;

    /// <summary>
    /// 観測者のいる天体の雲(Importer が書き込んだ天体ごとの雲)を今の雲にする。
    /// 雲のない天体・フリーモード(bodyIndex = -1)・再インポート前(配列がない)は雲なし
    /// </summary>
    private void ApplyObsCloud(int bodyIndex)
    {
        cloud_current = -1;
        if (cloudIndex_planet == null || shape_cloud == null || bodyIndex < 0 || bodyIndex >= cloudIndex_planet.Length) { return; }
        int c = cloudIndex_planet[bodyIndex];
        if (c < 0 || c >= shape_cloud.Length) { return; }
        cloud_current = c;
    }

    //Importer が雲の配列を書き込んだときに、今の雲を観測者の天体から選び直す
    public void ResetCloudCurrent()
    {
        cloud_modePrev = -1;
        ApplyObsCloud(obs_body_index);
#if !COMPILER_UDONSHARP && UNITY_EDITOR
        //エディタ：Importer の処理(isUpdate・isUpdateAtmosphere)が終わってから、方向テクスチャを今の条件で一度に描く
        UnityEditor.EditorApplication.delayCall -= Editor_RenderCloudDirFull;
        UnityEditor.EditorApplication.delayCall += Editor_RenderCloudDirFull;
#endif
    }

#if !COMPILER_UDONSHARP && UNITY_EDITOR
    /// <summary>
    /// エディタ：雲の方向テクスチャを、4 × 4 の格子の間引きを待たずに全テクセル一度に描く(Importer の雲の書き込みの後に呼ぶ)。
    /// プレビューを更新(Editor_Refresh)して雲の値をグローバル変数に設定してから、計算側のマテリアルの 2 番目のパス(Full)で蓄積側の 2 つのバッファに描く。
    /// エディタでは Update が動かず番が進まないので、これがないと 16 分の 1 のテクセルしか新しくならない
    /// </summary>
    public void Editor_RenderCloudDirFull()
    {
        if (this == null) { return; }
        Editor_Refresh();
        //OnValidate は isLightUpdate が OFF だと雲を更新しないので、ここで更新する(空のマテリアルの今の値を写し、雲の値をグローバル変数に設定する)
        UpdateCloud();
        if (!isUseCloudDirTex || cloudDirComputeTex == null || cloudDirAccumTex == null)
        {
            Debug.Log("StE_Cloud: 方向テクスチャを使わない設定(isUseCloudDirTex が OFF か、計算側・蓄積側の CustomRenderTexture が未設定)なので描きませんでした");
            return;
        }
        if (!cloudDir_isActive)
        {
            Debug.Log("StE_Cloud: 雲を描いていない(描き方が Off・ボリューメトリックでない・StEAtmosphere を使わない・今の雲や雲マップがない・被覆率 0 など)ので、方向テクスチャは描きませんでした");
            return;
        }
        Material mat = cloudDirComputeTex.material;
        if (mat == null || mat.passCount < 2) { Debug.LogWarning("StE_Cloud: 方向テクスチャの計算側のマテリアルがないか、シェーダーが古いため一度に描けません"); return; }
        if (!cloudDirAccumTex.IsCreated()) { cloudDirAccumTex.Create(); }
        Shader.SetGlobalVector("_UdonStE_CloudDirFullSize", new Vector4(cloudDirAccumTex.width, cloudDirAccumTex.height, 0f, 0f));
        Graphics.Blit(null, cloudDirAccumTex, mat, 1);
        RenderTexture other = cloudDirAccumTex.GetDoubleBufferRenderTexture();
        if (other != null) { Graphics.Blit(cloudDirAccumTex, other); }
        UnityEditor.SceneView.RepaintAll();
        Debug.Log("StE_Cloud: 雲の方向テクスチャを今の条件で描きました(" + cloudDirAccumTex.width + " × " + cloudDirAccumTex.height + ")");
    }
#endif

    /// <summary>
    /// 雲(StECloud)を更新する(lightUpdateInterval ごと。UpdateAtmosphere の後)。
    /// 大気・吸収層・光源・観測者の高さ・明るさ(_Brightness)は空のマテリアルの値をそのまま写し、空と同じ大気・露出で描く。
    /// 描かないとき(描き方が Off・StEAtmosphere を使わない・今の雲がない・雲マップがない・ジャンプで大気の外)は Renderer を無効にする
    /// </summary>
    public void UpdateCloud()
    {
        if (cloudMesh == null) { return; }
        if (cloudMaterialBlock == null) { cloudMaterialBlock = new MaterialPropertyBlock(); }

        Material sky = RenderSettings.skybox;
        int c = cloud_current;
        bool isDraw = cloudMode != CLOUD_MODE_OFF && isUseStEAtmosphere && sky != null && !jump_isSpace && jump_atmFade > 0f
            && c >= 0 && map_cloud != null && c < map_cloud.Length && map_cloud[c] != null && coverage > 0f;
        if (cloudMesh.enabled != isDraw) { cloudMesh.enabled = isDraw; }
        //方向テクスチャ：ボリューメトリックで、計算側・蓄積側の CustomRenderTexture があるときだけ。描かないときは更新を止める(OnDemand)
        bool isDir = isUseCloudDirTex && cloudMode == CLOUD_MODE_VOLUME && cloudDirComputeTex != null && cloudDirAccumTex != null;
        SetCloudDirActive(isDraw && isDir);
        if (!isDraw) { return; }

        cloud_isDirGlobal = isDir;
        ApplyCloudMode(isDir);
        CopySkyToCloud(sky);
        if (isDir) { cloudMaterialBlock.SetTexture("_CloudDirTex", cloudDirAccumTex); }

        //雲の形・光学特性(Importer が CloudAsset から書き込んだ値)
        Vector4 cover = cover_cloud[c];
        cover.x = Mathf.Clamp01(cover.x * coverage);
        CloudSetTexture("_CloudMap", map_cloud[c]);
        CloudSetVector("_CloudShape", shape_cloud[c]);
        CloudSetVector("_CloudCover", cover);
        CloudSetVector("_CloudScatter", scatter_cloud[c]);
        Vector4 light = light_cloud[c];
        CloudSetVector("_CloudLight", light);
        //雲頂の形(再インポート前で配列がなければ、roundness 0・ノイズなしの鉛直な柱 = 以前と同じ形)
        Vector4 form = (form_cloud != null && c < form_cloud.Length) ? form_cloud[c] : new Vector4(0f, 0f, 1f, 0f);
        CloudSetVector("_CloudForm", form);
        //縁の侵食(3D ノイズ。再インポート前で配列がない・ノイズが未設定なら使わない。MaterialPropertyBlock には null のテクスチャを渡せない)
        Vector4 detail = (detail_cloud != null && c < detail_cloud.Length) ? detail_cloud[c] : Vector4.zero;
        CloudSetTexture("_CloudDetailTex", cloudDetailNoise); //null なら何もしない
        if (cloudDetailNoise == null) { detail.x = 0f; }
        CloudSetVector("_CloudDetail", detail);
        CloudSetFloat("_CloudSteps", Mathf.Clamp(cloudSteps, CLOUD_STEPS_MIN, CLOUD_STEPS_MAX));
        CloudSetVector("_CloudShadow", new Vector4(isUseCloudSelfShadow ? 1f : 0f, Mathf.Max(cloudShadowSpacing, 0.01f), Mathf.Max(cloudDiffuseGain, 0f), 0f));
        //レイマーチングの区切りのずらし(MaterialPropertyBlock には null のテクスチャを渡せないので、ないときは 0 で使わない)
        CloudSetTexture("_CloudNoise", cloudBlueNoise);
        CloudSetFloat("_CloudJitter", cloudBlueNoise != null ? Mathf.Clamp01(cloudJitterStrength) : 0f);
        CloudSetFloat("_CloudJitterAnim", isCloudJitterAnimate ? 1f : 0f);
        CloudSetFloat("_CloudFade", jump_atmFade);
        //明るさは空の散乱光と同じ尺度(物理モードの LUT の明るさ。消散層の散乱光の _ScatterBrightness と同じ考え方)
        CloudSetFloat("_CloudBrightness", cloudBrightness * (isAtmImported ? atmLutBrightness : 1f));
        //深度：どの天体よりも手前(描画順の枠の外)。遠くの地上のオブジェクトより奥になるので、それには隠される
        int bodyCount = (name_planet != null ? name_planet.Length : 0) + (name_star != null ? name_star.Length : 0);
        cloudMaterialBlock.SetFloat("_CloudDepth", BASEDEPTH + (bodyCount + 1) * BASEDEPTH_INC);

        //風：シミュレーション時刻での雲マップのずれ(km、マップ 1 枚の大きさで剰余を取り float の桁落ちを避ける)と、
        //実時間 1 秒あたりの速度(時間倍率を掛けたもの)。シェーダーは更新の間を _Time.y で補間する(更新ごとに雲が跳ばないように)
        double tile = cover.w > 0f ? cover.w : 1f;
        double sec = GetSimSeconds();
        Vector2 wind = wind_cloud[c];
        float offX = (float)Repeat(wind.x * sec, tile);
        float offZ = (float)Repeat(wind.y * sec, tile);
        float tf = (float)timeFactor;
        CloudSetVector("_CloudWind", new Vector4(offX, offZ, wind.x * tf, wind.y * tf));
        CloudSetFloat("_CloudWindTime", Time.timeSinceLevelLoad);

        //空からの環境光(空の単位 / LUT の明るさ。シェーダーで _CloudBrightness を掛ける)
        //= Σ 選んだライトの放射束の割合 × 赤化前の色 × 空の色(EstimateSkyAmbientColor。大気を通った色なので夕方は赤く、夜は暗い)
        //(以前は空の明るさの見積もり(天頂と太陽側の地平線の明るい方)× 赤化前の色 × 空の色味を白と半々に混ぜた色で、
        // 夕方も青白いまま量も 2〜4 倍多く、光源の色によらず白い光が当たり、太陽から遠い雲も明るく見えていた)
        Vector3 amb = Vector3.zero;
        if (!isSkyLightFluxOrder && sky_lightTotalFlux > 0f && skyLightIdx != null && atm_isValid)
        {
            float mieRatio = isAtmImported ? atmMieRatio : sky.GetFloat("_MieRatio");
            float mieG = isAtmImported ? atmMieG : sky.GetFloat("_MieG");
            for (int k = 0; k < sky_lightCount && k < skyLightIdx.Length; k++)
            {
                int i = skyLightIdx[k];
                if (i < 0 || i >= L_flux.Length || !(L_flux[i] > 0f)) { continue; }
                float w = L_flux[i] / sky_lightTotalFlux;
                Color col = L_lightColor_top[i];
                Vector3 skyCol = EstimateSkyAmbientColor(L_lightVector[i], mieRatio, mieG);
                amb += Vector3.Scale(new Vector3(col.r, col.g, col.b), skyCol) * w;
            }
            if (!(amb.x - amb.x == 0f) || !(amb.y - amb.y == 0f) || !(amb.z - amb.z == 0f)) { amb = Vector3.zero; } //NaN・無限大
        }
        CloudSetVector("_CloudAmbient", new Vector4(amb.x, amb.y, amb.z, 0f));

        cloudMesh.SetPropertyBlock(cloudMaterialBlock);
    }

    //x を [0, length) に収める(double 版の Mathf.Repeat)
    private double Repeat(double x, double length)
    {
        return x - Math.Floor(x / length) * length;
    }

    /// <summary>
    /// 雲のマテリアルのキーワード _CLOUD_VOLUME(ボリューメトリック雲)を描き方に合わせる。変わったときだけ設定する
    /// (キーワードは MaterialPropertyBlock で変えられないので、マテリアル自体に設定する)
    /// </summary>
    private void ApplyCloudMode(bool isDir)
    {
        int key = cloudMode * 2 + (isDir ? 1 : 0);
        if (key == cloud_modePrev) { return; }
        Material mat = cloudMesh.sharedMaterial;
        if (mat == null) { return; }
        cloud_modePrev = key;
        if (cloudMode == CLOUD_MODE_VOLUME) { mat.EnableKeyword("_CLOUD_VOLUME"); }
        else { mat.DisableKeyword("_CLOUD_VOLUME"); }
        //方向テクスチャを読むだけにする(雲の計算は CustomRenderTexture の StECloudDirCompute が行う)
        if (isDir) { mat.EnableKeyword("_CLOUD_DIRTEX"); }
        else { mat.DisableKeyword("_CLOUD_DIRTEX"); }
    }

    //雲の方向テクスチャの CustomRenderTexture の更新を切り替える(使わないときは OnDemand にして、何も描かせない)
    private void SetCloudDirActive(bool isActive)
    {
        if (isActive && cloudDirProp_phase < 0)
        {
            cloudDirProp_phase = VRCShader.PropertyToID("_UdonStE_CloudPhase");
            cloudDirProp_phaseAccum = VRCShader.PropertyToID("_UdonStE_CloudPhaseAccum");
        }
        cloudDir_isActive = isActive;
        if (isActive == cloudDir_isRealtime) { return; }
        cloudDir_isRealtime = isActive;
        CustomRenderTextureUpdateMode mode = isActive ? CustomRenderTextureUpdateMode.Realtime : CustomRenderTextureUpdateMode.OnDemand;
        if (cloudDirComputeTex != null) { cloudDirComputeTex.updateMode = mode; }
        if (cloudDirAccumTex != null) { cloudDirAccumTex.updateMode = mode; }
    }

    //雲の値を MaterialPropertyBlock に設定し、方向テクスチャで描くときはグローバル変数 _UdonStE<名前> にも設定する
    //(StECloudDirCompute は CustomRenderTexture のシェーダーで MaterialPropertyBlock を使えないので、#define でこの名前を読む)
    private void CloudSetFloat(string name, float v)
    {
        cloudMaterialBlock.SetFloat(name, v);
        if (cloud_isDirGlobal) { VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonStE" + name), v); }
    }

    private void CloudSetVector(string name, Vector4 v)
    {
        cloudMaterialBlock.SetVector(name, v);
        if (cloud_isDirGlobal) { VRCShader.SetGlobalVector(VRCShader.PropertyToID("_UdonStE" + name), v); }
    }

    //テクスチャは大きさ(_TexelSize)もグローバル変数で渡す(グローバルのテクスチャには Unity が _TexelSize を設定しないため)
    private void CloudSetTexture(string name, Texture t)
    {
        if (t == null) { return; }
        cloudMaterialBlock.SetTexture(name, t);
        if (!cloud_isDirGlobal) { return; }
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonStE" + name), t);
        float w = Mathf.Max(t.width, 1);
        float h = Mathf.Max(t.height, 1);
        VRCShader.SetGlobalVector(VRCShader.PropertyToID("_UdonStE" + name + "_TexelSize"), new Vector4(1f / w, 1f / h, w, h));
    }

    //空のマテリアルの大気・吸収層・光源・観測者の高さ・明るさを雲の MaterialPropertyBlock に写す(同じ大気・露出で描く)
    private void CopySkyToCloud(Material sky)
    {
        if (cloudProp_skyFloat == null)
        {
            cloudProp_skyFloat = new string[] {
                "_ScaleHeight", "_PlanetRadius", "_MieRatio", "_MieG", "_Density", "_SurfaceType",
                "_SeaLevelY", "_AltitudeScale", "_UseObserverY", "_ObserverY", "_Brightness",
                "_LightCount", "_LightIntensity0", "_LightIntensity1", "_LightIntensity2", "_LightIntensity3",
                "_AbsorbLayerCount", "_Exposure", "_ScatterBrightness" };
            cloudProp_skyVector = new string[] {
                "_ZenithOpticalDepth",
                "_LightVector0", "_LightVector1", "_LightVector2", "_LightVector3",
                "_SkyLightColor0", "_SkyLightColor1", "_SkyLightColor2", "_SkyLightColor3",
                "_AbsorbShell0", "_AbsorbShell1", "_AbsorbShell2", "_AbsorbShell3",
                "_AbsorbTau0", "_AbsorbTau1", "_AbsorbTau2", "_AbsorbTau3",
                "_AbsorbScatter0", "_AbsorbScatter1", "_AbsorbScatter2", "_AbsorbScatter3" };
        }
        for (int k = 0; k < cloudProp_skyFloat.Length; k++)
        {
            CloudSetFloat(cloudProp_skyFloat[k], sky.GetFloat(cloudProp_skyFloat[k]));
        }
        for (int k = 0; k < cloudProp_skyVector.Length; k++)
        {
            CloudSetVector(cloudProp_skyVector[k], sky.GetVector(cloudProp_skyVector[k]));
        }
        //空の LUT(雲より手前の空の散乱光を雲のシェーダーで求め、雲が隠した分を足し戻すのに使う)
        Texture skyLUT = sky.GetTexture("_AtmLUT");
        CloudSetTexture("_AtmLUT", skyLUT);
        //消散層の透過率の縮め方(τ' = (1 - ω g) τ)を空と揃える(雲のシェーダーは STE_ATM_DYNAMIC_SCATTER で値として受け取る)
        CloudSetFloat("_LayerScatterOn", isUseLayerScatter ? 1f : 0f);
    }


    public Color TempToColor(float[] profTeff, Color[] profColor, int profCount, int profIndex, float teff, float intensity) //温度を色に変換
    {
        Color returnColor = new Color(0, 0, 0, 1);
        float lerpFactor; //補間係数
        //Debug.Log(presets[0].teff);
        for (int i = 1 + profIndex; i < profCount + profIndex; i++)
        {

            //Debug.Log(presets[i].teff);

            if (teff < profTeff[i]) //どの区間にあるか一つずつ走査する
            {
                lerpFactor = Mathf.InverseLerp(profTeff[i - 1], profTeff[i], teff); //現在の区間の温度とその先の温度から補間係数を計算
                returnColor = Color.Lerp(profColor[i - 1], profColor[i], lerpFactor); //色を線形補間
                                                                                      //Debug.Log("temp : " + teff + " color : " + returnColor);
                                                                                      //Debug.Log("indextemp" + presets[i].teff + "lerpF : " + lerpFactor);

                return returnColor * intensity;
            }
        }
        returnColor = profColor[profColor.Length - 1]; //どこにも入らなかったら最後の温度より上 = 最後の色を代入
        return returnColor * intensity;
    }

    public float TempToFlux(float[] profTeff, float[] profVL, int profCount, int profIndex, float teff) //温度を色に変換
    {
        float returnCor; //倍率
        float lerpFactor; //補間係数
        //Debug.Log(presets[0].teff);
        for (int i = 1 + profIndex; i < profCount + profIndex; i++)
        {

            //Debug.Log(presets[i].teff);

            if (teff < profTeff[i]) //どの区間にあるか一つずつ走査する
            {
                lerpFactor = Mathf.InverseLerp(profTeff[i - 1], profTeff[i], teff); //現在の区間の温度とその先の温度から補間係数を計算
                returnCor = Mathf.Lerp(profVL[i - 1], profVL[i], lerpFactor);
                return returnCor;
            }
        }
        returnCor = profVL[profVL.Length - 1]; //どこにも入らなかったら最後の温度より上 = 最後の色を代入
        return returnCor;
    }

    public long GetJ2000Seconds(DateTime dateTime)
    {
        // J2000.0の基準時刻: 2000年1月1日 正午
        DateTime j2000Epoch = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        // 対象時刻と基準時刻の差分(TimeSpan)を計算
        TimeSpan difference = dateTime - j2000Epoch;

        DateTime result = j2000Epoch.AddSeconds(830417395);
        Debug.Log("res:"+result);

        // TotalSecondsプロパティで秒単位の数値を取得
        return (long)difference.TotalSeconds;
    }

    public long GetJ2000Seconds(double unixSeconds)
    {
        // UnixエポックとJ2000の差（秒）
        // Unix: 1970/01/01 00:00 UTC
        // J2000: 2000/01/01 12:00 UTC
        long j2000Seconds = (long)unixSeconds - 946728000L;
        return j2000Seconds;
    }

    public long GetJ2000Seconds(DateTime dateTime, double tResolution)
    {
        // J2000.0の基準時刻: 2000年1月1日 正午
        DateTime j2000Epoch = new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        // 対象時刻と基準時刻の差分(TimeSpan)を計算
        TimeSpan difference = dateTime - j2000Epoch;

        // TotalSecondsプロパティで秒単位の数値を取得
        return (long)(difference.TotalSeconds * tResolution);
    }

    

    public static Color NormalizeRGB(Color color)
    {
        float magnitude = Mathf.Sqrt(color.r * color.r + color.g * color.g + color.b * color.b);

        if (magnitude == 0f)
            return new Color(0f, 0f, 0f, color.a);

        return new Color(color.r / magnitude, color.g / magnitude, color.b / magnitude, color.a);
    }

    public Color ColorScaling(Color color)
    {
        // RGBの中で最も大きい値を検索
        float maxComponent = Mathf.Max(color.r, Mathf.Max(color.g, color.b));

        // 最大値が0（完全に真っ黒）でなければ、その最大値で各成分を割る
        if (maxComponent > 0f)
        {
            // 各成分を maxComponent で割ることで、最大の成分がちょうど 1.0 になる
            return new Color(color.r / maxComponent, color.g / maxComponent, color.b / maxComponent, color.a);
        }

        // 真っ黒（0, 0, 0）の場合はそのまま黒を返す
        return Color.black;
    }

    public static Vector3 Vec3Mul(Vector3 a, Vector3 b)
    {
        return new Vector3(a.x * b.x, a.y * b.y, a.z * b.z);
    }

}

//数値でシリアライズされるので、追加は末尾に行う
public enum PlanetParentTypes
{
    Star,
    Planet,
    Moon,
    BaryCenter //共通重心(連星)
}

//ジャンプのモード。追加は末尾に行う
public enum JumpMode
{
    [InspectorName("対数(加速と減速が同じ)")] Log,
    [InspectorName("漸減(加速が早く、減速がゆっくり)")] Decay
}

namespace StellarEngine_Bodys
{
    [System.Serializable]
    public class Star
    {
        public string name;
        public int index;
        public GameObject body;
        [Header("物理特性")]
        public string specClass;
        public double mass; //kg
        public double rad; //km
        public double teff, lum; //温度、光度
        public bool isUseSpike; //回折スパイクを使うか
        public bool isUsePSF; //回折スパイクにPSFテクスチャを使うか

        [Header("軌道 (共通重心に入っているときだけ使う)")]
        public PlanetParentTypes parentType;
        public int parentIndex = -1; //-1なら星系の原点に固定
        public double semiMajorAxis; //km。負なら重心をはさんで反対側
        public double eccentricity;
        public double argOfPeri;
        public double orbitalPeriod; //秒

        [Header("光学的要素")]
        [SerializeField] public Light lightObj;
        [SerializeField] private double appMagn; //実視等級
    }

    [System.Serializable]
    public class Planet
    {

        public string name;
        public int index;
        public GameObject body;
        public bool isUseLight;
        public bool isUseSpike; //回折スパイクを使うか
        public bool isUsePSF; //回折スパイクにPSFテクスチャを使うか
        public Texture2D texture;
        public Texture2D groundTexture; //地上から見た地表のテクスチャ(正距円筒図法。null なら地表を描かない)
        public int referenceSurface; //基準面(StarSystemManager.REF_SURFACE_*)

        [Header("軌道特性")]
        public PlanetParentTypes parentType;
        public int parentIndex;
        public int[] lightSourceType;
        public int[] lightSourceIndex;
        public string[] lightSourceBodyName;
        public bool isLightRefSet;
        public double semiMajorAxis; //km
        public double eccentricity; //離心率
        public double inclination; //軌道傾斜角
        public double argOfPeri; //近点引数
        public double orbitalPeriod; //公転周期(秒)
        public double rotationPeriod; //自転周期(秒)
        public bool isTidalLock; //潮汐固定
        public bool isUseOcclusion; //遮蔽判定(食)を行うか
        public string[] occluderBodyName;
        public int[] occluderIndex; //遮蔽する天体(惑星番号)


        [Header("座標")]
        [SerializeField] private Vector3 position;
        [SerializeField] private Vector3 velocity;
        [SerializeField] private double meanAnomaly;

        [Header("物理特性")]
        public double mass; //kg
        public double rad; //km
        public double surfaceGravity; //表面重力(m/s²、スケーリング前の質量・半径から求める)
        public double teff; //温度
        public double albedoBond;
        [SerializeField] private double flux; //放射束(地球比)

        [Header("光学的要素")]
        public bool useLight;
        [SerializeField] public Light lightObj;
        public Color texMeanColor;
        public double albedoGeom;
        public double hapke;
    }

    //共通重心(連星)
    [System.Serializable]
    public class BaryCenter
    {
        public string name;
        public int index;
        public PlanetParentTypes[] memberType = new PlanetParentTypes[2]; //天体A・Bのタイプ
        public int[] memberIndex = new int[] { -1, -1 }; //天体A・Bの番号(-1は見つからない)
        public double mass; //天体A・Bの質量の合計(kg、スケーリング後)
        public int rootStar = -1; //光源とみなす恒星

        [Header("連星の軌道 (天体Aと天体Bの相対軌道)")]
        public double binarySemiMajorAxis; //相対軌道長半径(km、スケーリング後)
        public double binaryEccentricity;
        public double binaryArgOfPeri;
        public double binaryPeriod; //秒

        [Header("親天体の周りの軌道")]
        public PlanetParentTypes parentType;
        public int parentIndex = -1; //-1なら星系の原点に固定
        public double semiMajorAxis; //km。負なら親の重心をはさんで反対側
        public double eccentricity;
        public double argOfPeri;
        public double orbitalPeriod; //秒
    }
}