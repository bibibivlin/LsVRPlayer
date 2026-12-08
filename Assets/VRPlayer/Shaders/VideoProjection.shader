Shader "VRPlayer/VideoProjection"
{
    Properties {
        _MainTex("Video",2D)="black"{}
        _Projection("Projection",Int)=0
        _Stereo("Stereo",Int)=0
        _SwapEyes("Swap",Float)=0
        _MonoEye("Single eye",Float)=0
        _GammaInput("Gamma input",Float)=1
        _Brightness("Brightness",Float)=1
        _ComfortHighlights("Highlight shoulder",Vector)=(.35,1,0,1)
        _SubtitleBrightness("Subtitle brightness",Float)=1
        _FisheyeFov("Fisheye FOV",Float)=180
        _PanoramaZoom("Panorama zoom",Float)=1
        _PanoramaForward("Panorama forward",Vector)=(0,0,1,0)
        _SubtitleTex("Subtitle overlay",2D)="black"{}
        _SubtitleMode("Subtitle mode",Int)=0
        _SubtitleUV("Subtitle UV transform",Vector)=(1,1,0,0)
    }
    SubShader {
        // Draw after the skybox and before world-space menus, without occluding those menus.
        Tags {"RenderType"="Opaque" "Queue"="Transparent-100"}
        Cull Off ZWrite Off ZTest LEqual
        Pass {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing
            #include "UnityCG.cginc"
            #include "CinemaComfort.cginc"
            #include "VideoCoordinates.cginc"
            struct appdata {float4 vertex:POSITION;float2 uv:TEXCOORD0;UNITY_VERTEX_INPUT_INSTANCE_ID};
            struct v2f {float4 vertex:SV_POSITION;float2 uv:TEXCOORD0;float3 direction:TEXCOORD1;UNITY_VERTEX_OUTPUT_STEREO};
            sampler2D _MainTex,_SubtitleTex;int _SubtitleMode;
            float _GammaInput,_Brightness,_VRPlayerEye;
            float4 _ComfortHighlights,_SubtitleUV;float _SubtitleBrightness;
            v2f vert(appdata v){v2f o;UNITY_SETUP_INSTANCE_ID(v);UNITY_INITIALIZE_OUTPUT(v2f,o);UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);o.vertex=UnityObjectToClipPos(v.vertex);o.uv=v.uv;o.direction=v.vertex.xyz;return o;}
            fixed4 frag(v2f i):SV_Target{
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                float eye=_VRPlayerEye;
                #if defined(USING_STEREO_MATRICES)
                eye=unity_StereoEyeIndex;
                #endif
                float2 uv=i.uv;
                if(!VideoProjectionUV(i.direction,uv))return fixed4(0,0,0,1);
                float3 rgb=tex2D(_MainTex,VideoEyeUV(uv,eye)).rgb;
                #ifndef UNITY_COLORSPACE_GAMMA
                if(_GammaInput>.5)rgb=GammaToLinearSpace(rgb);
                #endif
                rgb*=_Brightness;
                if(_Projection==0&&_ComfortHighlights.y<1){
                    #ifdef UNITY_COLORSPACE_GAMMA
                    rgb=LinearToGammaSpace(CinemaCompressHighlights(GammaToLinearSpace(rgb),_ComfortHighlights));
                    #else
                    rgb=CinemaCompressHighlights(rgb,_ComfortHighlights);
                    #endif
                }
                // Both eyes share the displayed rectangle, independent of video stereo packing.
                if(_Projection==0&&_SubtitleMode!=0){
                    float2 subtitleUV=i.uv*_SubtitleUV.xy+_SubtitleUV.zw;
                    if(all(subtitleUV>=0)&&all(subtitleUV<=1)){
                        float4 subtitle=tex2D(_SubtitleTex,subtitleUV);
                        float3 subtitleRgb=subtitle.a>0?subtitle.rgb/subtitle.a:0;
                        #ifndef UNITY_COLORSPACE_GAMMA
                        // libass supplies premultiplied sRGB. The text canvas uses project color space.
                        if(_SubtitleMode==2)subtitleRgb=GammaToLinearSpace(subtitleRgb);
                        #endif
                        subtitleRgb=CinemaSubtitleColor(subtitleRgb,_SubtitleBrightness);
                        rgb=rgb*(1-subtitle.a)+subtitleRgb*subtitle.a;
                    }
                }
                return float4(rgb,1);
            }
            ENDCG
        }
    }
}
