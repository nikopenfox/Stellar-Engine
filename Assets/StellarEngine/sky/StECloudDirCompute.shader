Shader "StellarEngine/StECloudDirCompute"
{
    //雲を方向テクスチャに描く CustomRenderTexture(計算側)。4 × 4 の格子の 1 点ずつ描く
    //設定を誤ると崩れる。詳細: docs/cloud.md 方向テクスチャの CustomRenderTexture
    Properties
    {
    }
    SubShader
    {
        Lighting Off
        Blend One Zero
        Pass
        {
            Name "Update"
            CGPROGRAM
            #include "UnityCustomRenderTexture.cginc"
            #pragma vertex CustomRenderTextureVertexShader
            #pragma fragment frag
            #pragma target 3.5

            #define _CLOUD_VOLUME //2D は画面の画素ごとに描く
            #define STE_CLOUD_DIRECTIONAL //観測者の高さは常に _ObserverY
            //StarSystemManager の CloudSetFloat などが _UdonStE<名前> にも設定する
            #define _AbsorbLayerCount _UdonStE_AbsorbLayerCount
            #define _AbsorbScatter0 _UdonStE_AbsorbScatter0
            #define _AbsorbScatter1 _UdonStE_AbsorbScatter1
            #define _AbsorbScatter2 _UdonStE_AbsorbScatter2
            #define _AbsorbScatter3 _UdonStE_AbsorbScatter3
            #define _AbsorbShell0 _UdonStE_AbsorbShell0
            #define _AbsorbShell1 _UdonStE_AbsorbShell1
            #define _AbsorbShell2 _UdonStE_AbsorbShell2
            #define _AbsorbShell3 _UdonStE_AbsorbShell3
            #define _AbsorbTau0 _UdonStE_AbsorbTau0
            #define _AbsorbTau1 _UdonStE_AbsorbTau1
            #define _AbsorbTau2 _UdonStE_AbsorbTau2
            #define _AbsorbTau3 _UdonStE_AbsorbTau3
            #define _AltitudeScale _UdonStE_AltitudeScale
            #define _AtmLUT _UdonStE_AtmLUT
            #define _Brightness _UdonStE_Brightness
            #define _CloudAmbient _UdonStE_CloudAmbient
            #define _CloudBrightness _UdonStE_CloudBrightness
            #define _CloudCover _UdonStE_CloudCover
            #define _CloudDetail _UdonStE_CloudDetail
            #define _CloudDetailTex _UdonStE_CloudDetailTex
            #define _CloudDetailTex_TexelSize _UdonStE_CloudDetailTex_TexelSize
            #define _CloudFade _UdonStE_CloudFade
            #define _CloudForm _UdonStE_CloudForm
            #define _CloudJitter _UdonStE_CloudJitter
            #define _CloudJitterAnim _UdonStE_CloudJitterAnim
            #define _CloudLight _UdonStE_CloudLight
            #define _CloudMap _UdonStE_CloudMap
            #define _CloudMap_TexelSize _UdonStE_CloudMap_TexelSize
            #define _CloudNoise _UdonStE_CloudNoise
            #define _CloudNoise_TexelSize _UdonStE_CloudNoise_TexelSize
            #define _CloudScatter _UdonStE_CloudScatter
            #define _CloudShadow _UdonStE_CloudShadow
            #define _CloudShape _UdonStE_CloudShape
            #define _CloudSteps _UdonStE_CloudSteps
            #define _CloudWind _UdonStE_CloudWind
            #define _CloudWindTime _UdonStE_CloudWindTime
            #define _Density _UdonStE_Density
            #define _Exposure _UdonStE_Exposure
            #define _LayerScatterOn _UdonStE_LayerScatterOn
            #define _LightCount _UdonStE_LightCount
            #define _LightIntensity0 _UdonStE_LightIntensity0
            #define _LightIntensity1 _UdonStE_LightIntensity1
            #define _LightIntensity2 _UdonStE_LightIntensity2
            #define _LightIntensity3 _UdonStE_LightIntensity3
            #define _LightVector0 _UdonStE_LightVector0
            #define _LightVector1 _UdonStE_LightVector1
            #define _LightVector2 _UdonStE_LightVector2
            #define _LightVector3 _UdonStE_LightVector3
            #define _MieG _UdonStE_MieG
            #define _MieRatio _UdonStE_MieRatio
            #define _ObserverY _UdonStE_ObserverY
            #define _PlanetRadius _UdonStE_PlanetRadius
            #define _ScaleHeight _UdonStE_ScaleHeight
            #define _ScatterBrightness _UdonStE_ScatterBrightness
            #define _SeaLevelY _UdonStE_SeaLevelY
            #define _SkyLightColor0 _UdonStE_SkyLightColor0
            #define _SkyLightColor1 _UdonStE_SkyLightColor1
            #define _SkyLightColor2 _UdonStE_SkyLightColor2
            #define _SkyLightColor3 _UdonStE_SkyLightColor3
            #define _SurfaceType _UdonStE_SurfaceType
            #define _UseObserverY _UdonStE_UseObserverY
            #define _ZenithOpticalDepth _UdonStE_ZenithOpticalDepth
            #include "StECloudCore.cginc"

            float _UdonStE_CloudPhase; //0〜15
            //続く番が離れた所になるよう Bayer 行列の順にする
            static const int CLOUD_DIR_ORDER[16] = { 0, 10, 2, 8, 5, 15, 7, 13, 1, 11, 3, 9, 4, 14, 6, 12 };

            float4 frag (v2f_customrendertexture i) : SV_Target
            {
                float2 sz = float2(_CustomRenderTextureWidth, _CustomRenderTextureHeight);
                float2 texel = floor(i.globalTexcoord.xy * sz);
                int k = CLOUD_DIR_ORDER[((int)_UdonStE_CloudPhase) & 15];
                float2 bigSize = sz * 4.0;
                float2 bigTexel = texel * 4.0 + float2(k & 3, k >> 2);
                float pixAng;
                float3 dir = CloudUVToDir((bigTexel + 0.5) / bigSize, bigSize, pixAng);
                return StE_CloudRender(dir, bigTexel + 0.5, pixAng);
            }
            ENDCG
        }

        //エディタ用：全テクセルを一度に描く(Editor_RenderCloudDirFull が Graphics.Blit で使う)
        Pass
        {
            Name "Full"
            ZTest Always ZWrite Off Cull Off
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment fragFull
            #pragma target 3.5

            #define _CLOUD_VOLUME
            #define STE_CLOUD_DIRECTIONAL
            #define _AbsorbLayerCount _UdonStE_AbsorbLayerCount
            #define _AbsorbScatter0 _UdonStE_AbsorbScatter0
            #define _AbsorbScatter1 _UdonStE_AbsorbScatter1
            #define _AbsorbScatter2 _UdonStE_AbsorbScatter2
            #define _AbsorbScatter3 _UdonStE_AbsorbScatter3
            #define _AbsorbShell0 _UdonStE_AbsorbShell0
            #define _AbsorbShell1 _UdonStE_AbsorbShell1
            #define _AbsorbShell2 _UdonStE_AbsorbShell2
            #define _AbsorbShell3 _UdonStE_AbsorbShell3
            #define _AbsorbTau0 _UdonStE_AbsorbTau0
            #define _AbsorbTau1 _UdonStE_AbsorbTau1
            #define _AbsorbTau2 _UdonStE_AbsorbTau2
            #define _AbsorbTau3 _UdonStE_AbsorbTau3
            #define _AltitudeScale _UdonStE_AltitudeScale
            #define _AtmLUT _UdonStE_AtmLUT
            #define _Brightness _UdonStE_Brightness
            #define _CloudAmbient _UdonStE_CloudAmbient
            #define _CloudBrightness _UdonStE_CloudBrightness
            #define _CloudCover _UdonStE_CloudCover
            #define _CloudDetail _UdonStE_CloudDetail
            #define _CloudDetailTex _UdonStE_CloudDetailTex
            #define _CloudDetailTex_TexelSize _UdonStE_CloudDetailTex_TexelSize
            #define _CloudFade _UdonStE_CloudFade
            #define _CloudForm _UdonStE_CloudForm
            #define _CloudJitter _UdonStE_CloudJitter
            #define _CloudJitterAnim _UdonStE_CloudJitterAnim
            #define _CloudLight _UdonStE_CloudLight
            #define _CloudMap _UdonStE_CloudMap
            #define _CloudMap_TexelSize _UdonStE_CloudMap_TexelSize
            #define _CloudNoise _UdonStE_CloudNoise
            #define _CloudNoise_TexelSize _UdonStE_CloudNoise_TexelSize
            #define _CloudScatter _UdonStE_CloudScatter
            #define _CloudShadow _UdonStE_CloudShadow
            #define _CloudShape _UdonStE_CloudShape
            #define _CloudSteps _UdonStE_CloudSteps
            #define _CloudWind _UdonStE_CloudWind
            #define _CloudWindTime _UdonStE_CloudWindTime
            #define _Density _UdonStE_Density
            #define _Exposure _UdonStE_Exposure
            #define _LayerScatterOn _UdonStE_LayerScatterOn
            #define _LightCount _UdonStE_LightCount
            #define _LightIntensity0 _UdonStE_LightIntensity0
            #define _LightIntensity1 _UdonStE_LightIntensity1
            #define _LightIntensity2 _UdonStE_LightIntensity2
            #define _LightIntensity3 _UdonStE_LightIntensity3
            #define _LightVector0 _UdonStE_LightVector0
            #define _LightVector1 _UdonStE_LightVector1
            #define _LightVector2 _UdonStE_LightVector2
            #define _LightVector3 _UdonStE_LightVector3
            #define _MieG _UdonStE_MieG
            #define _MieRatio _UdonStE_MieRatio
            #define _ObserverY _UdonStE_ObserverY
            #define _PlanetRadius _UdonStE_PlanetRadius
            #define _ScaleHeight _UdonStE_ScaleHeight
            #define _ScatterBrightness _UdonStE_ScatterBrightness
            #define _SeaLevelY _UdonStE_SeaLevelY
            #define _SkyLightColor0 _UdonStE_SkyLightColor0
            #define _SkyLightColor1 _UdonStE_SkyLightColor1
            #define _SkyLightColor2 _UdonStE_SkyLightColor2
            #define _SkyLightColor3 _UdonStE_SkyLightColor3
            #define _SurfaceType _UdonStE_SurfaceType
            #define _UseObserverY _UdonStE_UseObserverY
            #define _ZenithOpticalDepth _UdonStE_ZenithOpticalDepth
            #include "UnityCG.cginc"
            #include "StECloudCore.cginc"

            float4 _UdonStE_CloudDirFullSize; //テクセル

            float4 fragFull (v2f_img i) : SV_Target
            {
                float2 bigSize = max(_UdonStE_CloudDirFullSize.xy, 1.0);
                float2 texel = min(floor(i.uv * bigSize), bigSize - 1.0);
                float pixAng;
                float3 dir = CloudUVToDir((texel + 0.5) / bigSize, bigSize, pixAng);
                return StE_CloudRender(dir, texel + 0.5, pixAng);
            }
            ENDCG
        }
    }
}
