using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace VRPlayer
{
    public sealed class CaptionPresenter : MonoBehaviour
    {
        private TextMeshProUGUI label;
        private Image background;
        private Material backgroundMaterial;
        private Shader textShader;
        private bool overlayText;
        private readonly Dictionary<int,Material> materials=new Dictionary<int,Material>();
        private int styleHash;
        private float width,height,requestedSize;
        private bool initialized,fitToCanvas;
        private Rect inkBounds;
        private bool boundsDirty;
        private const float ScaleAtThreeMeters = .0015f;
        private CaptionPresenter depthReadout;
        private float nextReadoutUpdate;
        private string readoutStatus;
        private int readoutLanguage;
        private bool readoutHasMeasurement, readoutHasSubject;
        private static readonly SubtitleStyle ReadoutStyle = new SubtitleStyle {
            background = SubtitleBackground.TextBox, backgroundOpacity = .82f, outlineWidth = .12f
        };
        public string Text=>label==null?"":label.text;
        public bool BackgroundVisible=>background!=null&&background.gameObject.activeSelf;
        public float DisplayDistance { get; private set; }
        public string DepthReadoutText => depthReadout != null && depthReadout.gameObject.activeSelf ? depthReadout.Text : "";
        internal float ContentHeight { get; private set; }
        public static float DistanceScale(float distance)=>Mathf.Clamp(distance,.1f,6)/3;
        public void Initialize(float w=1300,float h=300,bool overlay=false,bool opticalCenter=false,bool fitToCanvas=false)
        {
            width=w;height=h;
            this.fitToCanvas=fitToCanvas;
            overlayText=overlay;textShader=Shader.Find("VRPlayer/Subtitle SDF");
            background=UiFactory.Box(transform,"Subtitle background",0,0,w,h,Color.clear).GetComponent<Image>();
            if(overlay){backgroundMaterial=new Material(Shader.Find("VRPlayer/Subtitle Background"));background.material=backgroundMaterial;}
            label=UiFactory.Label(transform,"",0,0,w,h,42,TextAlignmentOptions.Center,opticalCenter);
            label.textWrappingMode=TextWrappingModes.Normal;label.overflowMode=TextOverflowModes.Overflow;
            if(fitToCanvas){label.enableAutoSizing=true;label.fontSizeMin=1;label.overflowMode=TextOverflowModes.Truncate;}
            label.extraPadding=true;
            var material=new Material(UiFactory.Font.material){name="Subtitle independent SDF"};
            if(textShader!=null){material.shader=textShader;material.SetFloat("_ZTest",overlayText?8:4);material.renderQueue=3000;}
            label.fontSharedMaterial=material;materials[material.mainTexture.GetInstanceID()]=material;
        }
        internal void Resize(float w,float h)
        {
            width=w;height=h;label.rectTransform.sizeDelta=new Vector2(w,h);initialized=false;boundsDirty=true;
        }
        public bool SetText(string text,float size,SubtitleStyle style,float brightness=1)
        {
            if(label==null)return false;text??="";style??=new SubtitleStyle();
            if (text.Length == 0) HideDepthReadout();
            brightness=CinemaComfortSettings.NormalizeSubtitleBrightness(brightness);
            int hash=System.HashCode.Combine(style.textColor,style.outlineColor,style.outline,style.outlineWidth,style.shadow,style.shadowStrength,style.background,style.backgroundOpacity)^style.backgroundColor.GetHashCode()^brightness.GetHashCode();
            if(initialized&&label.text==text&&Mathf.Approximately(requestedSize,size)&&hash==styleHash)return false;
            initialized=true;boundsDirty=true;styleHash=hash;requestedSize=size;label.text=text;label.fontSize=size;label.color=style.textColor;
            if(fitToCanvas)label.fontSizeMax=size;
            label.ForceMeshUpdate();
            // Own one material per atlas. Never mutate the menu font or TMP's shared fallback presets.
            var shared=label.fontSharedMaterials;
            for(int i=0;i<shared.Length;i++){
                if(shared[i]==null||shared[i].mainTexture==null)continue;
                int texture=shared[i].mainTexture.GetInstanceID();
                if(!materials.TryGetValue(texture,out var material)){material=new Material(shared[i]){name="Subtitle atlas SDF"};materials[texture]=material;}
                if(textShader!=null){material.shader=textShader;material.SetFloat("_ZTest",overlayText?8:4);material.renderQueue=3000;}
                material.SetFloat(ShaderUtilities.ID_OutlineWidth,style.outline?style.outlineWidth:0);
                material.SetFloat("_SubtitleBrightness",brightness);
                if(style.outline)material.EnableKeyword("OUTLINE_ON");else material.DisableKeyword("OUTLINE_ON");
                material.SetColor(ShaderUtilities.ID_OutlineColor,style.outlineColor);
                if(style.shadow){material.EnableKeyword("UNDERLAY_ON");material.SetColor(ShaderUtilities.ID_UnderlayColor,new Color(0,0,0,style.shadowStrength));material.SetFloat(ShaderUtilities.ID_UnderlayOffsetX,.3f);material.SetFloat(ShaderUtilities.ID_UnderlayOffsetY,-.3f);material.SetFloat(ShaderUtilities.ID_UnderlaySoftness,.25f);}
                else material.DisableKeyword("UNDERLAY_ON");
                shared[i]=material;
            }
            label.fontSharedMaterials=shared;label.UpdateMeshPadding();label.ForceMeshUpdate();
            var contentSize=fitToCanvas?label.textBounds.size:Vector3.zero;
            ContentHeight=Mathf.Min(height,contentSize.y+20);
            bool visible=style.background!=SubtitleBackground.None&&!string.IsNullOrWhiteSpace(text);background.gameObject.SetActive(visible);
            if(visible){
                Vector2 preferred=fitToCanvas?(Vector2)contentSize:label.GetPreferredValues(text,width-32,0);
                float w=style.background==SubtitleBackground.FullLine?width:Mathf.Min(width,preferred.x+32),h=Mathf.Min(height,preferred.y+20);
                background.rectTransform.sizeDelta=new Vector2(w,h);background.rectTransform.anchoredPosition=new Vector2((width-w)/2,-(height-h)/2);
                Color color=style.backgroundColor;
                if(brightness<1){Color linear=color.linear;linear.r*=brightness;linear.g*=brightness;linear.b*=brightness;color=linear.gamma;}
                color.a=style.backgroundOpacity;background.color=color;
            }
            return true;
        }
        public void Position(Camera head, Transform presenter, UserSettings settings, float? adaptiveDistance = null, float avoidance = 0)
        {
            float distance = adaptiveDistance ?? settings.subtitleDistance;
            DisplayDistance = distance;
            float ratio=DistanceScale(distance);
            Quaternion rotation=settings.subtitleFollow?head.transform.rotation:presenter.rotation;
            // Anchor to the current head position; positional lag is particularly harmful at 10 cm.
            transform.SetPositionAndRotation(head.transform.position+rotation*new Vector3(0,settings.subtitleOffset*ratio+avoidance*distance,distance),rotation);
            transform.localScale=Vector3.one*(ScaleAtThreeMeters*ratio);
        }
        public Rect TangentFootprint(float visualHeight)
        {
            UpdateInkBounds();
            const float scale=ScaleAtThreeMeters/3;
            return new Rect(inkBounds.position*scale+Vector2.up*(visualHeight/3),inkBounds.size*scale);
        }
        private void UpdateInkBounds()
        {
            if (!boundsDirty) return;
            boundsDirty = false;
            Vector2 min = new Vector2(float.MaxValue, float.MaxValue), max = -min;
            var info = label.textInfo;
            Vector2 origin = label.rectTransform.localPosition;
            // Use the padded quads for visible glyphs, including glyphs from fallback atlases.
            for (int i = 0; i < info.characterCount; i++)
            {
                var glyph = info.characterInfo[i];
                if (!glyph.isVisible) continue;
                var vertices = info.meshInfo[glyph.materialReferenceIndex].vertices;
                for (int j = 0; j < 4; j++)
                {
                    Vector2 point = origin + (Vector2)vertices[glyph.vertexIndex + j];
                    min = Vector2.Min(min, point);
                    max = Vector2.Max(max, point);
                }
            }
            if (BackgroundVisible)
            {
                var rect = background.rectTransform;
                min = Vector2.Min(min, (Vector2)rect.localPosition + rect.rect.min);
                max = Vector2.Max(max, (Vector2)rect.localPosition + rect.rect.max);
            }
            inkBounds = max.x >= min.x ? Rect.MinMaxRect(min.x, min.y, max.x, max.y) : default;
        }
        public void ShowDepthReadout(float foregroundInverse, string status, Camera head, float subjectInverse = -1)
        {
            if (string.IsNullOrEmpty(Text)) { HideDepthReadout(); return; }
            const float readoutHeight = 100;
            if (depthReadout == null)
            {
                var rect = UiFactory.Rect(transform, "Caption depth readout", 0, 0, 1500, readoutHeight);
                rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(.5f, .5f);
                depthReadout = rect.gameObject.AddComponent<CaptionPresenter>();
                depthReadout.Initialize(rect.rect.width, readoutHeight, overlay: true);
            }
            if (!depthReadout.gameObject.activeSelf) depthReadout.gameObject.SetActive(true);
            // Use the subtitle's ink/background bounds only. The readout shares its plane
            // and follows its scale, but never changes the area sampled by stereo matching.
            UpdateInkBounds();
            float gap = 10 + readoutHeight * .5f;
            // Below the text keeps the normal playback notification above both. At the lower
            // edge use the upper side, including when a world-anchored caption moves in view.
            float y = inkBounds.yMin - gap;
            var bottom = transform.TransformPoint(new Vector3(inkBounds.center.x, y - readoutHeight * .5f, 0));
            if (head.WorldToViewportPoint(bottom).y < .12f) y = inkBounds.yMax + gap;
            depthReadout.transform.localPosition = new Vector3(inkBounds.center.x, y, 0);
            bool hasMeasurement = float.IsFinite(foregroundInverse) && foregroundInverse >= 0;
            bool hasSubject = float.IsFinite(subjectInverse) && subjectInverse >= 0;
            if (Time.unscaledTime < nextReadoutUpdate && readoutStatus == status &&
                readoutHasMeasurement == hasMeasurement && readoutHasSubject == hasSubject && readoutLanguage == Localization.Revision) return;
            nextReadoutUpdate = Time.unscaledTime + .2f;
            readoutStatus = status; readoutLanguage = Localization.Revision; readoutHasMeasurement = hasMeasurement;
            readoutHasSubject = hasSubject;
            string firstLine = Localization.F("前景估距 {0}  ·  字幕距离 {1:0.00} m", FormatEstimate(foregroundInverse), DisplayDistance);
            string secondLine = Localization.T(status);
            if (hasSubject) secondLine = Localization.F("头部前方 {0}  ·  {1}", FormatEstimate(subjectInverse), secondLine);
            depthReadout.SetText(firstLine + "\n" + secondLine, 30, ReadoutStyle);
        }
        private static string FormatEstimate(float inverse)
        {
            if (!float.IsFinite(inverse) || inverse < 0) return "—";
            return inverse < .01f ? Localization.T("远景") : Localization.F("约 {0:0.00} m", 1 / inverse);
        }
        public void HideDepthReadout()
        {
            if (depthReadout == null || !depthReadout.gameObject.activeSelf) return;
            depthReadout.gameObject.SetActive(false);
            nextReadoutUpdate = 0;
        }
        private void OnDestroy()
        {
            foreach(var material in materials.Values)ReleaseMaterial(material);
            ReleaseMaterial(backgroundMaterial);
        }
        private static void ReleaseMaterial(Material material)
        {
            if(material==null)return;
            if(Application.isPlaying)Destroy(material);else DestroyImmediate(material);
        }
    }
}
