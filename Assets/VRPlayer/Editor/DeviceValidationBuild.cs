using System;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace VRPlayer.Editor
{
    public static class DeviceValidationBuild
    {
        [MenuItem("VRPlayer/Validation/Build Thumbnail Test APK")]
        public static void QueueThumbnails()=>EditorApplication.delayCall+=BuildThumbnails;

        // Side-by-side installation keeps release signatures, accounts and settings intact.
        public static void BuildThumbnails()=>BuildIsolated("thumbnailtest","VRPlayer Thumbnail Test","Builds/ThumbnailValidation.apk");

        [MenuItem("VRPlayer/Validation/Build Caption Depth Regression APK")]
        public static void QueueCaptionDepthRegression()=>EditorApplication.delayCall+=BuildCaptionDepthRegression;

        public static void BuildCaptionDepthRegression()=>BuildIsolated("captiondepthqa","VRPlayer Caption Depth QA","Builds/CaptionDepthRegression.apk");

        private static void BuildIsolated(string suffix,string product,string output)
        {
            PlayerBuild.Configure();
            string identifier=PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android),name=PlayerSettings.productName;
            bool keystore=PlayerSettings.Android.useCustomKeystore;
            try{
                PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android,"com.linxyi.LsVRPlayer."+suffix);
                PlayerSettings.productName=product;PlayerSettings.Android.useCustomKeystore=false;
                var result=BuildPipeline.BuildPlayer(new BuildPlayerOptions{scenes=new[]{PlayerBuild.ScenePath},locationPathName=output,target=BuildTarget.Android,options=BuildOptions.Development|BuildOptions.CompressWithLz4});
                if(result.summary.result!=BuildResult.Succeeded)throw new InvalidOperationException(product+" build failed");
                UnityEngine.Debug.Log(product+" built successfully: "+output);
            }finally{PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android,identifier);PlayerSettings.productName=name;PlayerSettings.Android.useCustomKeystore=keystore;AssetDatabase.SaveAssets();}
        }
    }
}
