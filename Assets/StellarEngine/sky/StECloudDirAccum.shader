Shader "StellarEngine/StECloudDirAccum"
{
    //雲の方向テクスチャ(蓄積側)の CustomRenderTexture のシェーダー。前のフレームの自分(_SelfTexture2D)を写し、
    //4 × 4 の格子のうち番 _UdonStE_CloudPhaseAccum の位置のテクセルだけを、計算側(StECloudDirCompute)の結果で書き換える(16 フレームで全体が新しくなる)。
    //空の雲(StECloud の _CLOUD_DIRTEX)はこのテクスチャを向きから読む。
    //CustomRenderTexture の設定：Material にこのシェーダーのマテリアル(Compute Texture に計算側の CustomRenderTexture)、Double Buffered を ON、
    //大きさは例 4096 × 1024、Color Format は R16G16B16A16_SFLOAT、Wrap Mode は U が Repeat・V が Clamp、Filter は Bilinear、
    //Initialization Mode は OnLoad・Initialization Color は (0, 0, 0, 0)。Update Mode は StarSystemManager が切り替える
    Properties
    {
        _CloudDirSmall ("Compute Texture", 2D) = "black" {} //計算側の CustomRenderTexture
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

            sampler2D _CloudDirSmall;
            float4 _CloudDirSmall_TexelSize;
            //番(StarSystemManager が毎フレーム進める。計算側より先に更新される場合は 1 つ前の番を渡す：isCloudDirPhaseLag)
            float _UdonStE_CloudPhaseAccum;
            static const int CLOUD_DIR_ORDER[16] = { 0, 10, 2, 8, 5, 15, 7, 13, 1, 11, 3, 9, 4, 14, 6, 12 };

            float4 frag (v2f_customrendertexture i) : SV_Target
            {
                float2 sz = float2(_CustomRenderTextureWidth, _CustomRenderTextureHeight);
                float2 texel = floor(i.globalTexcoord.xy * sz);
                int k = CLOUD_DIR_ORDER[((int)_UdonStE_CloudPhaseAccum) & 15];
                int2 t = (int2)texel;
                if ((t.x & 3) == (k & 3) && (t.y & 3) == (k >> 2))
                {
                    float2 st = floor(texel / 4.0) + 0.5; //計算側のテクセルの中心
                    return tex2Dlod(_CloudDirSmall, float4(st * _CloudDirSmall_TexelSize.xy, 0, 0));
                }
                return tex2Dlod(_SelfTexture2D, float4(i.globalTexcoord.xy, 0, 0));
            }
            ENDCG
        }
    }
}
