// 空光ライトマップ(StE ライトベイク)用の Standard 相当のシェーダー。
// 間接光(diffuse) = 標準のライトマップ(室内照明だけをベイクしたもの) + 空光 × オクルージョン
// 空光 = Σ 重み_k × (SkyLM_k / 開けた場所の空光_k) × 今の環境光
//   開けた場所の空光_k：ベイクした空を、遮るもののない上向きの面が受けたときの値(SkyLM と同じ単位の線形の値)。
//   これで割るので SkyLM は空の見え方(0〜1 程度)だけになり、遮るもののない上向きの面は動的オブジェクトの環境光と同じ明るさになる
//   SkyLM_k：その時刻の StE の空(Environment Lighting = Skybox)だけでベイクしたライトマップ(線形の値。sRGB オフ)
//   今の環境光：StarSystemManager が _UdonStE_SkyAmbient に渡す(RenderSettings.ambientSkyColor と同じ値)
//   重み：Medium は昼だけ、High(_SKYLM_HIGH)は _UdonStE_SkyLMWeight(朝・昼・夕)
// マテリアルは scripts/Editor/StESkyLightmapBaker.cs が Standard のマテリアルから lightmapIndex ごとに複製して作る
Shader "StellarEngine/SkyLightmapStandard"
{
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff", Range(0, 1)) = 0.5
        _Glossiness ("Smoothness", Range(0, 1)) = 0.5
        _GlossMapScale ("Smoothness Scale", Range(0, 1)) = 1
        [Gamma] _Metallic ("Metallic", Range(0, 1)) = 0
        _MetallicGlossMap ("Metallic", 2D) = "white" {}
        _BumpScale ("Normal Scale", Float) = 1
        [Normal] _BumpMap ("Normal Map", 2D) = "bump" {}
        _OcclusionStrength ("Occlusion Strength", Range(0, 1)) = 1
        _OcclusionMap ("Occlusion", 2D) = "white" {}
        [HDR] _EmissionColor ("Emission Color", Color) = (0,0,0,1)
        _EmissionMap ("Emission", 2D) = "white" {}

        [Header(Sky Lightmap)]
        [NoScaleOffset] _SkyLM0 ("Sky Lightmap 朝", 2D) = "black" {}
        [NoScaleOffset] _SkyLM1 ("Sky Lightmap 昼", 2D) = "black" {}
        [NoScaleOffset] _SkyLM2 ("Sky Lightmap 夕", 2D) = "black" {}
        _SkyLMOpen0 ("開けた場所の空光 朝", Vector) = (1,1,1,1)
        _SkyLMOpen1 ("開けた場所の空光 昼", Vector) = (1,1,1,1)
        _SkyLMOpen2 ("開けた場所の空光 夕", Vector) = (1,1,1,1)
        _SkyLMBrightness ("Sky Lightmap Brightness", Float) = 1
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 300

        CGPROGRAM
        #pragma surface surf SkyStandard fullforwardshadows exclude_path:deferred exclude_path:prepass
        #pragma target 3.0
        #pragma shader_feature_local _METALLICGLOSSMAP
        #pragma shader_feature_local _ALPHATEST_ON
        #pragma shader_feature_local _SKYLM_HIGH

        #include "UnityPBSLighting.cginc"
        #include "UnityStandardUtils.cginc"

        sampler2D _MainTex;
        sampler2D _MetallicGlossMap;
        sampler2D _BumpMap;
        sampler2D _OcclusionMap;
        sampler2D _EmissionMap;
        fixed4 _Color;
        half _Cutoff;
        half _Glossiness;
        half _GlossMapScale;
        half _Metallic;
        half _BumpScale;
        half _OcclusionStrength;
        half4 _EmissionColor;

        sampler2D _SkyLM0, _SkyLM1, _SkyLM2;
        float4 _SkyLMOpen0, _SkyLMOpen1, _SkyLMOpen2;
        float _SkyLMBrightness;

        //StarSystemManager が設定するグローバル変数(Udon からは _Udon で始まる名前だけ設定できる)
        float4 _UdonStE_SkyAmbient; //今の環境光(rgb。a = 1 で設定済み)
        float4 _UdonStE_SkyLMWeight; //朝・昼・夕の重み(xyz)

        struct Input
        {
            float2 uv_MainTex;
        };

        //今の環境光 / 開けた場所の空光。環境光は sRGB の値なので線形にする(開けた場所の空光は線形)。未設定(エディタで Manager が動く前)なら 1
        float3 SkyGain(float4 openSky)
        {
            if (_UdonStE_SkyAmbient.a < 0.5) { return 1.0; }
            float3 amb = max(_UdonStE_SkyAmbient.rgb, 0.0);
            float3 now = float3(GammaToLinearSpaceExact(amb.r), GammaToLinearSpaceExact(amb.g), GammaToLinearSpaceExact(amb.b));
            return now / max(openSky.rgb, 1e-6);
        }

        float3 SkyLightmap(float2 lmUV)
        {
            float3 sky;
        #if defined(_SKYLM_HIGH)
            float3 w = _UdonStE_SkyLMWeight.xyz;
            if (w.x + w.y + w.z <= 0.0) { w = float3(0, 1, 0); } //未設定なら昼だけ
            sky = w.x * tex2D(_SkyLM0, lmUV).rgb * SkyGain(_SkyLMOpen0)
                + w.y * tex2D(_SkyLM1, lmUV).rgb * SkyGain(_SkyLMOpen1)
                + w.z * tex2D(_SkyLM2, lmUV).rgb * SkyGain(_SkyLMOpen2);
        #else
            sky = tex2D(_SkyLM1, lmUV).rgb * SkyGain(_SkyLMOpen1);
        #endif
            return max(sky, 0.0) * _SkyLMBrightness;
        }

        inline half4 LightingSkyStandard(SurfaceOutputStandard s, float3 viewDir, UnityGI gi)
        {
            return LightingStandard(s, viewDir, gi);
        }

        //標準の GI(室内照明のライトマップ)のあとに空光を足す
        inline void LightingSkyStandard_GI(SurfaceOutputStandard s, UnityGIInput data, inout UnityGI gi)
        {
            LightingStandard_GI(s, data, gi);
        #if defined(LIGHTMAP_ON)
            gi.indirect.diffuse += SkyLightmap(data.lightmapUV.xy) * s.Occlusion;
        #endif
        }

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
        #if defined(_ALPHATEST_ON)
            clip(c.a - _Cutoff);
        #endif
            o.Albedo = c.rgb;
            o.Alpha = c.a;

        #if defined(_METALLICGLOSSMAP)
            fixed4 mg = tex2D(_MetallicGlossMap, IN.uv_MainTex);
            o.Metallic = mg.r;
            o.Smoothness = mg.a * _GlossMapScale;
        #else
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
        #endif

            o.Normal = UnpackScaleNormal(tex2D(_BumpMap, IN.uv_MainTex), _BumpScale);
            o.Occlusion = LerpOneTo(tex2D(_OcclusionMap, IN.uv_MainTex).g, _OcclusionStrength);
            o.Emission = tex2D(_EmissionMap, IN.uv_MainTex).rgb * _EmissionColor.rgb;
        }
        ENDCG
    }
    FallBack "Standard"
}
