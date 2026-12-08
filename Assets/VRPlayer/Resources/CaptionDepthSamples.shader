Shader "Hidden/VRPlayer/Caption Depth Samples"
{
    Properties { _MainTex("Video",2D)="black"{} }
    SubShader {
        Cull Off ZWrite Off ZTest Always
        Pass {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            #include "../Shaders/VideoCoordinates.cginc"
            sampler2D _MainTex;
            float4 _Probes[93]; // 3 placements x 7 x 4, plus a 3 x 3 head-direction patch.
            float4 _Patch;      // combined width, probe height, context pitch, probe count
            float4 _Detail;     // fine strip width, active height and pitch
            float4x4 _HeadToVideo;
            float4 frag(v2f_img i):SV_Target
            {
                float2 pixel=floor(i.uv*_Patch.xy*float2(1,_Patch.w));
                int id=min((int)(pixel.y/_Patch.y),(int)_Patch.w-1);
                bool detail=pixel.x<_Detail.x;
                float2 offset;
                offset.x=detail ? pixel.x-(_Detail.x-1)*.5 : pixel.x-_Detail.x-(_Patch.x-_Detail.x-1)*.5;
                offset.y=pixel.y-id*_Patch.y-(_Patch.y-1)*.5;
                float4 probe=_Probes[id];
                // The row ID also makes the CPU layout independent of readback Y orientation.
                float tag=(id+1)/255.0;
                if(detail && abs(offset.y)>(_Detail.y-1)*.5)return float4(0,0,tag,0);
                float3 dir=mul((float3x3)_HeadToVideo,float3(probe.xy+offset*(detail?_Detail.z:_Patch.z),1));
                float2 uv=0;
                if(probe.z<=0 || !VideoProjectionUV(dir,uv))return float4(0,0,tag,0);
                float3 weights=float3(.299,.587,.114);
                float l=dot(tex2D(_MainTex,VideoEyeUV(uv,0)).rgb,weights);
                float r=dot(tex2D(_MainTex,VideoEyeUV(uv,1)).rgb,weights);
                return float4(l,r,tag,1);
            }
            ENDCG
        }
    }
}
