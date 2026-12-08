#ifndef VRPLAYER_VIDEO_COORDINATES
#define VRPLAYER_VIDEO_COORDINATES
int _Projection, _Stereo;
float _SwapEyes, _MonoEye, _FisheyeFov, _PanoramaZoom;
float3 _PanoramaForward;

float2 VideoCubeUV(float3 d, bool equiangular)
{
    float3 a=abs(d);float2 p;float2 cell;
    // Declared layout, read from the top: +X -X +Y / -Y +Z -Z.
    if(a.x>=a.y&&a.x>=a.z){if(d.x>0){p=float2(-d.z,d.y)/a.x;cell=float2(0,1);}else{p=float2(d.z,d.y)/a.x;cell=float2(1,1);}}
    else if(a.y>=a.z){if(d.y>0){p=float2(d.x,-d.z)/a.y;cell=float2(2,1);}else{p=float2(d.x,d.z)/a.y;cell=float2(0,0);}}
    else{if(d.z>0){p=float2(d.x,d.y)/a.z;cell=float2(1,0);}else{p=float2(-d.x,d.y)/a.z;cell=float2(2,0);}}
    if(equiangular)p=atan(p)*1.2732395447;
    return (cell+p*.5+.5)/float2(3,2);
}

bool VideoProjectionUV(float3 d, inout float2 uv)
{
    if(_Projection==0)return true;
    d=normalize(d);
    // Stereographic angular scaling about the fixed video-forward direction.
    if(abs(_PanoramaZoom-1)>.00001){
        float3 axis=normalize(_PanoramaForward);float c=clamp(dot(d,axis),-1,1);
        float z=clamp(_PanoramaZoom,.5,2),z2=z*z;
        float denom=(z2+1)+(z2-1)*c;
        d=normalize((d-c*axis)*(2*z/denom)+axis*((z2-1+(z2+1)*c)/denom));
    }
    if(_Projection==1||_Projection==2){
        float longitude=atan2(d.x,d.z);
        if(_Projection==1&&abs(longitude)>UNITY_PI*.5)return false;
        uv=float2(longitude/(_Projection==1?UNITY_PI:2*UNITY_PI),asin(clamp(d.y,-1,1))/UNITY_PI)+.5;
    }else if(_Projection==3){
        float theta=acos(clamp(d.z,-1,1)),halfFov=radians(_FisheyeFov*.5);
        if(theta>halfFov)return false;
        uv=.5+(d.xy/max(length(d.xy),.00001))*(theta/halfFov)*.5;
    }else if(_Projection==4||_Projection==5)uv=VideoCubeUV(d,_Projection==5);
    return true;
}

float2 VideoEyeUV(float2 uv, float eye)
{
    if(_MonoEye>.5)eye=0;
    if(_SwapEyes>.5)eye=1-eye;
    if(_Stereo==1)uv.x=uv.x*.5+eye*.5;
    else if(_Stereo==2)uv.y=uv.y*.5+(1-eye)*.5;
    return uv;
}
#endif
