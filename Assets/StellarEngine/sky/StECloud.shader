Shader "StellarEngine/StECloud"
{
    //地上から見た雲。惑星を囲む球殻に視線を当てて描く(メッシュは天球の子の内向きの球)
    //詳細: docs/cloud.md
    Properties
    {
        [Toggle(_CLOUD_VOLUME)] _CloudVolume ("Volumetric", Float) = 1 //StarSystemManager の cloudMode が設定する
        _CloudSteps ("Steps", Range(2, 10)) = 4 //StarSystemManager の cloudSteps
        _CloudMap ("Cloud Map (A)", 2D) = "white" {} //タイル状・Wrap Mode は Repeat
        _CloudShape ("Shape (bottom, top, softBottom, softTop km)", Vector) = (1.5, 4, 0.3, 1)
        _CloudCover ("Cover (coverage, edge, tau, tile km)", Vector) = (0.5, 0.2, 20, 40)
        _CloudScatter ("Scatter (albedo rgb, g)", Vector) = (0.99, 0.99, 0.99, 0.8)
        _CloudLight ("Light (isotropic, ambient, maxDist km, shape size km)", Vector) = (0.3, 1, 200, 0)
        _CloudForm ("Form (roundness, noise, noise size km, -)", Vector) = (0.6, 0.5, 4, 0) //StarSystemManager が CloudAsset から設定する
        _CloudShadow ("Self Shadow (on, spacing km, diffuse gain, -)", Vector) = (1, 1, 2, 0) //StarSystemManager の isUseCloudSelfShadow など
        _CloudDetail ("Detail (noise size km, -, erosion, edge)", Vector) = (0, 0, 0, 2) //縁の侵食(StarSystemManager が CloudAsset から設定する)
        _CloudDetailTex ("Detail Noise 3D", 3D) = "" {} //縁の侵食の 3D ノイズ(StarSystemManager の cloudDetailNoise)
        _CloudNoise ("Blue Noise", 2D) = "black" {} //ポイントフィルタ・リニア
        _CloudJitter ("Jitter", Float) = 0 //0 で _CloudNoise を使わない
        _CloudJitterAnim ("Jitter Animate", Float) = 0 //1 でフレームごとに変える
        _CloudWind ("Wind (offset x, z km, velocity x, z km/s)", Vector) = (0, 0, 0, 0)
        _CloudWindTime ("Wind Time", Float) = 0 //_CloudWind のずれを求めたときの _Time.y
        _CloudAmbient ("Ambient", Vector) = (0, 0, 0, 0)
        _CloudFade ("Fade", Float) = 1 //ジャンプで大気の外に出るときに弱める
        _CloudBrightness ("Cloud Brightness", Float) = 1 //空の明るさに対する倍率
        _CloudDirTex ("Direction Texture", 2D) = "black" {} //_CLOUD_DIRTEX のとき
        _CloudDepth ("Depth", Float) = 0 //1 が最近傍・0 が最遠。0 ならメッシュの深度
        _AtmLUT ("Atm LUT", 2D) = "white" {} //雲より手前の空の散乱光に使う
        _Exposure ("Exposure", Float) = 1 //空のマテリアルから写す
        _ScatterBrightness ("Scatter Brightness", Float) = 1 //空のマテリアルから写す

        //以下は StarSystemManager が空のマテリアルから写す(StEAtmosphere と同じ意味)
        _ZenithOpticalDepth ("ZenithOpticalDepth(RGB)", Vector) = (0.06, 0.12, 0.25, 0)
        _ScaleHeight ("ScaleHeight(km)", Float) = 8
        _PlanetRadius ("PlanetRadius(km)", Float) = 6371
        _MieRatio ("MieRatio", Range(0, 1)) = 0.1
        _MieG ("MieG", Range(0, 0.99)) = 0.76
        _Density ("Density", Float) = 1
        _SurfaceType ("Surface Type", Float) = 0
        _SeaLevelY ("SeaLevelY(Unity)", Float) = 0
        _AltitudeScale ("AltitudeScale(m/Unity)", Float) = 1
        [Toggle] _UseObserverY ("UseObserverY", Float) = 0
        _ObserverY ("ObserverY(Unity)", Float) = 0
        _Brightness ("Brightness", Float) = 1
        _LightCount ("Light Count", Float) = 1
        _LightVector0 ("Light Vector 0", Vector) = (0,1,0,0)
        _LightVector1 ("Light Vector 1", Vector) = (0,1,0,0)
        _LightVector2 ("Light Vector 2", Vector) = (0,1,0,0)
        _LightVector3 ("Light Vector 3", Vector) = (0,1,0,0)
        _SkyLightColor0 ("Sky Light Color 0", Color) = (1,1,1,1)
        _SkyLightColor1 ("Sky Light Color 1", Color) = (1,1,1,1)
        _SkyLightColor2 ("Sky Light Color 2", Color) = (1,1,1,1)
        _SkyLightColor3 ("Sky Light Color 3", Color) = (1,1,1,1)
        _LightIntensity0 ("Light Intensity 0", Float) = 1
        _LightIntensity1 ("Light Intensity 1", Float) = 0
        _LightIntensity2 ("Light Intensity 2", Float) = 0
        _LightIntensity3 ("Light Intensity 3", Float) = 0
        _AbsorbLayerCount ("Absorb Layer Count", Float) = 0
        _AbsorbShell0 ("Absorb Shell 0", Vector) = (0,1,0,0)
        _AbsorbShell1 ("Absorb Shell 1", Vector) = (0,1,0,0)
        _AbsorbShell2 ("Absorb Shell 2", Vector) = (0,1,0,0)
        _AbsorbShell3 ("Absorb Shell 3", Vector) = (0,1,0,0)
        _AbsorbTau0 ("Absorb Tau 0", Vector) = (0,0,0,0)
        _AbsorbTau1 ("Absorb Tau 1", Vector) = (0,0,0,0)
        _AbsorbTau2 ("Absorb Tau 2", Vector) = (0,0,0,0)
        _AbsorbTau3 ("Absorb Tau 3", Vector) = (0,0,0,0)
        _AbsorbScatter0 ("Absorb Scatter 0", Vector) = (0,0,0,0)
        _AbsorbScatter1 ("Absorb Scatter 1", Vector) = (0,0,0,0)
        _AbsorbScatter2 ("Absorb Scatter 2", Vector) = (0,0,0,0)
        _AbsorbScatter3 ("Absorb Scatter 3", Vector) = (0,0,0,0)
        _LayerScatterOn ("Layer Scatter On", Float) = 0 //消散層の透過率の縮め方を空と揃える
    }
    SubShader
    {
        //星空(Transparent-200)の後に描く(詳細: docs/cloud.md 描画の順番)
        Tags { "Queue"="Transparent-150" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Front //内側から見る
        ZWrite Off
        ZTest LEqual
        Blend One OneMinusSrcAlpha //乗算済みアルファ

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.5
            //実行中にキーワードを切り替えるので、使っていないバリアントもビルドに残す(shader_feature だと削られる)
            #pragma multi_compile_local __ _CLOUD_VOLUME
            //StarSystemManager の isUseCloudDirTex
            #pragma multi_compile_local __ _CLOUD_DIRTEX

            #include "StECloudCore.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            sampler2D _CloudDirTex;

            v2f vert (appdata v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            float4 frag (v2f i, out float depth : SV_Depth) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                depth = _CloudDepth > 0 ? _CloudDepth : i.vertex.z;

                float3 dir = normalize(i.worldPos - _WorldSpaceCameraPos);
#ifdef _CLOUD_DIRTEX
                //方向テクスチャはミップを持たないので 0 段で読む
                return tex2Dlod(_CloudDirTex, float4(CloudDirToUV(dir), 0, 0));
#else
                return StE_CloudRender(dir, floor(i.vertex.xy) + 0.5, 0.0);
#endif
            }
            ENDCG
        }
    }
}
