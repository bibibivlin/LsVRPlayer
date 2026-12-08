using System;
using System.Collections;
using System.Threading;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using static VRPlayer.CaptionStereoMeasurement;

namespace VRPlayer.Tests
{
    public sealed class CaptionDepthTests
    {
        [TestCase(1)][TestCase(2)][TestCase(3)]
        public void OldSettingsStillUseTheSavedFixedDistance(int version)
        {
            var settings=PlayerStore.ParseSettings("{\"version\":"+version+",\"subtitleDistance\":4.25}");
            Assert.That(settings.automaticCaptionDepth,Is.False);
            Assert.That(settings.showCaptionDepthReadout,Is.False);
            Assert.That(settings.subtitleDistance,Is.EqualTo(4.25f));
            Assert.That(settings.version,Is.EqualTo(3));
        }

        [Test] public void AdjacentIdenticalTextStillStartsANewReadingInterval()
        {
            var srt=SrtDocument.Parse("1\n00:00:00,000 --> 00:00:01,000\nYes\n\n2\n00:00:01,000 --> 00:00:02,000\nYes");
            Assert.That(srt.TextAt(.5,0,out int first),Is.EqualTo(srt.TextAt(1.5,0,out int next)));
            Assert.That(first,Is.Not.EqualTo(next));
        }

        [Test] public void FlatSbsSingleEyeAssAndUnknownProjectionsCannotStartMeasurement()
        {
            var view=new ViewSettings{projection=Projection.Flat,stereo=StereoLayout.SideBySide};
            Assert.That(CaptionDepthSession.Unsupported(view,false),Is.Not.Null);
            view.projection=Projection.Equirect180;
            Assert.That(CaptionDepthSession.Unsupported(view,true),Is.Not.Null);
            view.monoEye=true;Assert.That(CaptionDepthSession.Unsupported(view,false),Is.Not.Null);
            view.monoEye=false;view.projection=(Projection)99;Assert.That(CaptionDepthSession.Unsupported(view,false),Is.Not.Null);
        }
        private static Result Measure(Func<int,float> disparity, bool repetitive = false, int vertical = 0,
            Rect? footprint = null, Quaternion? captionToHead = null)
        {
            var rgba = new byte[Width * Height * 4];
            var probes = new Vector4[ProbeCount];
            FillProbes(probes, footprint ?? new Rect(-.24f,-.28f,.48f,.06f), captionToHead ?? Quaternion.identity);
            var rng = new System.Random(17);
            int stride=Width+64;
            var tile=new byte[stride*(PatchHeight+4)];
            for (int i = 0; i < ProbeCount; i++)
            {
                rng.NextBytes(tile);
                for (int y = 0; y < PatchHeight; y++)
                for (int x = 0; x < Width; x++)
                {
                    float shift = disparity(i) * (x < DetailWidth ? ContextPitch / DetailPitch : 1);
                    int whole = Mathf.FloorToInt(shift);
                    float fraction = shift - whole;
                    int p = ((i * PatchHeight + y) * Width + x) * 4;
                    int left=(y+2)*stride+(repetitive?x%4:x+32);
                    int right=(y+2+vertical)*stride+(repetitive?(x+whole)%4:x+32+whole);
                    rgba[p]=tile[left];
                    rgba[p+1]=(byte)(tile[right]*(1-fraction)+tile[right+1]*fraction);
                    rgba[p + 2] = (byte)(i + 1); rgba[p + 3] = 255;
                }
            }
            return Analyze(rgba, probes, .064f, CancellationToken.None);
        }

        [Test] public void TwoNearEdgePatchesOutweighTheDistantMajority()
        {
            var sample = Measure(i => i == Columns-1 || i == 2*Columns-1 ? 8 : i >= 3*RegionSize ? 3 : 1.5f);
            Assert.That(sample.center, Is.InRange(.99f,1.08f));
            Assert.That(sample.above, Is.InRange(.20f,.25f));
            Assert.That(sample.subject, Is.InRange(.38f,.43f));
        }

        [Test] public void SwappedSignedDisparityCanPlaceTheContentAtInfinity()
        {
            Assert.That(Measure(i => -6).center, Is.Zero);
        }

        [Test] public void FineForegroundTextureWithFractionalAndVerticalDisparityStillMatches()
        {
            var sample=Measure(i=>7.74f,vertical:2);
            Assert.That(sample.matched,Is.GreaterThan(ProbeCount*.65f));
            Assert.That(sample.center,Is.InRange(.94f,1.08f));
        }

        [Test] public void DuplicateRepetitiveAndTexturelessViewsAbstain()
        {
            var copies = Measure(i => 0);
            Assert.That(copies.center, Is.Negative);
            Assert.That(copies.hasDisparity, Is.False);
            Assert.That(Measure(i => 4,true).center, Is.Negative);
            Assert.That(Analyze(new byte[Width * Height * 4],new Vector4[ProbeCount],.064f,default).center, Is.Negative);
        }

        // Low-amplitude, band-limited texture with independent per-eye noise and exposure.
        // Coordinates are in tangent-plane units so the disparity oracle is independent
        // of the sampling grid. A pure luminance ramp provides no unique correspondence.
        private static Result MeasureSoftSurface(float shift, bool unrelated = false, bool ramp = false, bool hideCorner = false)
        {
            var pixels = new byte[Width * Height * 4];
            var probes = new Vector4[ProbeCount];
            FillProbes(probes, new Rect(-.22f, -.28f, .44f, .07f), Quaternion.identity);
            var random = new System.Random(771);
            for (int id = 0; id < ProbeCount; id++)
            {
                var phase = new double[2, 7];
                for (int eye = 0; eye < 2; eye++)
                for (int k = 0; k < 7; k++) phase[eye, k] = 2 * Math.PI * random.NextDouble();
                for (int y = 0; y < PatchHeight; y++)
                for (int x = 0; x < Width; x++)
                {
                    int p = ((id * PatchHeight + y) * Width + x) * 4;
                    for (int eye = 0; eye < 2; eye++)
                    {
                        bool fine = x < DetailWidth;
                        float pitch = fine ? DetailPitch : ContextPitch;
                        int center = fine ? DetailWidth / 2 : DetailWidth + ContextWidth / 2;
                        double u = (x - center) * pitch + eye * shift;
                        double v = (y - PatchHeight / 2) * pitch + eye * .007;
                        double light = 0;
                        for (int k = 0; k < 7; k++)
                            light += Math.Sin(u * (18 + k * 13) + v * (k % 2 == 0 ? 35 - 9 * k : 18 * k)
                                + phase[unrelated ? eye : 0, k]);
                        light = ramp ? u * 36 + v * 10 : light * 2.3;
                        pixels[p + eye] = (byte)Math.Round(95 + 9 * eye + light + .5 * (random.NextDouble() - .5));
                    }
                    pixels[p + 2] = (byte)(id + 1);
                    bool missing = hideCorner && id % RegionSize / Columns < Rows / 2 && id % Columns < Columns / 2;
                    pixels[p + 3] = missing ? (byte)0 : (byte)255;
                }
            }
            return Analyze(pixels, probes, .064f, default);
        }

        [TestCase(.122f)][TestCase(.046f)]
        public void SoftLowContrastSurfacesWithExposureAndVerticalOffsetRecoverKnownDepth(float shift)
        {
            var sample = MeasureSoftSurface(shift);
            Assert.That(sample.center, Is.EqualTo(shift / .064f + 1 / VideoPresenter.PanoramaRadius).Within(.055f));
            Assert.That(sample.matched, Is.GreaterThan(ProbeCount * .65f));
        }

        [Test] public void ContextCannotInventDepthFromUnrelatedTextureRampsOrOneSidedCoverage()
        {
            Assert.That(MeasureSoftSurface(.122f, unrelated:true).center, Is.Negative);
            Assert.That(MeasureSoftSurface(.122f, ramp:true).center, Is.Negative);
            var partial = MeasureSoftSurface(.122f, hideCorner:true);
            Assert.That(partial.center, Is.Negative);
            Assert.That(partial.hasDisparity, Is.True);
            Assert.That(MeasureSoftSurface(.40f).center, Is.Negative);
        }

        [Test] public void HeadFixedSubjectAndWorldFixedCaptionUseDifferentRays()
        {
            var probes = new Vector4[ProbeCount];
            FillProbes(probes,new Rect(-.1f,-.3f,.2f,.05f),Quaternion.Euler(18,-32,0));
            var corner = Quaternion.Euler(18,-32,0) * new Vector3(-.1f,-.3f,1);
            Assert.That(probes[0].x,Is.EqualTo(corner.x/corner.z).Within(.0001));
            Assert.That(probes[0].y,Is.EqualTo(corner.y/corner.z).Within(.0001));
            Assert.That(probes[3*RegionSize+4].x,Is.Zero);
            FillProbes(probes,new Rect(-.1f,-.3f,.2f,.05f),Quaternion.Euler(0,170,0));
            Assert.That(probes[0].z,Is.Zero);
        }

        [Test] public void NearFlashHoldsTheCueAndSustainedEdgeConflictMovesItOnlySlightly()
        {
            var placement = new CaptionDepthPlacement(); placement.Reset(3);
            var far = new Result {center=.26f,above=.25f,below=.25f,subject=.28f};
            placement.Observe(far,0); placement.Observe(far,.34f);
            var edge = far; edge.center=1.2f;
            placement.Observe(edge,.68f); placement.Observe(far,1);
            Assert.That(placement.Region, Is.Zero);
            placement.Observe(edge,1.34f); placement.Observe(edge,1.68f);
            Assert.That(placement.Region, Is.EqualTo(1));
            placement.Step(3,1.7f,.02f);
            Assert.That(placement.Offset,Is.InRange(.001f,.003f));
            for(int i=0;i<48;i++)placement.Step(3,1.71f+i*.016f,.016f);
            Assert.That(placement.Offset, Is.EqualTo(Avoidance));
            Assert.That(placement.Distance, Is.GreaterThan(2.6f));
        }

        [Test] public void SameCueMovesCloserForPersistentConflictAndFallbackRecoversTheManualValue()
        {
            var p = new CaptionDepthPlacement(); p.Reset(3.7f);
            var near = new Result {center=.9f,above=.92f,below=.88f,subject=.3f};
            p.Observe(near,0); p.Observe(near,.33f);
            for(int i=0;i<150;i++){
                if(i%20==0)p.Observe(near,.34f+i*.016f);
                p.Step(3.7f,.34f+i*.016f,.016f);
            }
            Assert.That(p.Distance,Is.InRange(1f,1.15f));
            var far = new Result {center=.1f,above=.1f,below=.1f,subject=.15f};
            float locked=p.Distance;
            p.Observe(far,3);p.Observe(far,3.34f);p.Step(3.7f,3.35f,.016f);
            Assert.That(p.Distance,Is.EqualTo(locked).Within(.01f));
            for(int i=0;i<360;i++)p.Step(3.7f,4+i*.016f,.016f);
            Assert.That(p.Tracking,Is.False);Assert.That(p.Distance,Is.EqualTo(3.7f).Within(.001f));
        }

        private static void PlayFrames(CaptionDepthPlacement placement, Result scene, int frames, ref float now)
        {
            const float dt = 1f / 72;
            for (int i = 0; i < frames; i++, now += dt)
            {
                if (i % 24 == 0) placement.Observe(scene, now);
                placement.Step(3, now, dt);
            }
        }

        [TestCase(.062f)][TestCase(.072f)]
        public void Persistent45cmForegroundReachesItsStereoDisparityWithoutSnapping(float baseline)
        {
            var p = new CaptionDepthPlacement(); p.Reset(3);
            float foreground = 1 / .45f;
            var scene = new Result {center=foreground, above=foreground, below=foreground, subject=foreground};
            p.Observe(scene, 0); p.Observe(scene, 1f / 3);
            const float dt = 1f / 72;
            for (int i = 0; i < 108; i++)
            {
                float now = 1f / 3 + i * dt;
                if (i > 0 && i % 24 == 0) p.Observe(scene, now);
                float previous = p.Distance;
                p.Step(3, now, dt);
                Assert.That(1 / p.Distance - 1 / previous, Is.InRange(-.00001f, 1.801f * dt));
                Assert.That(previous - p.Distance, Is.LessThanOrEqualTo(previous * 2.401f * dt));
            }
            Assert.That(p.Region, Is.Zero);
            Assert.That(p.Distance, Is.InRange(.44f, .45f));
            // For frontal rays the rendered left/right tangent disparity is IPD / depth.
            Assert.That(baseline / p.Distance - baseline * foreground, Is.InRange(0, .0021f));
        }

        [Test] public void SustainedHeadDirectionChangesRetargetTheSameCueInBothDirections()
        {
            var p = new CaptionDepthPlacement(); p.Reset(3);
            float time = 0;
            var far = new Result {center=.18f, above=.18f, below=.18f, subject=.24f};
            var closeSubject = far; closeSubject.subject = 1 / .45f;
            PlayFrames(p, far, 144, ref time);
            float held = p.Distance;
            PlayFrames(p, closeSubject, 24, ref time);
            PlayFrames(p, far, 48, ref time);
            Assert.That(p.Distance, Is.EqualTo(held).Within(.001f));
            PlayFrames(p, closeSubject, 192, ref time);
            Assert.That(p.Distance, Is.EqualTo(.45f).Within(.006f));
            var unknownSubject = far; unknownSubject.subject = -1;
            PlayFrames(p, unknownSubject, 120, ref time);
            Assert.That(p.Distance, Is.EqualTo(.45f).Within(.006f));
            PlayFrames(p, far, 48, ref time);
            Assert.That(p.Distance, Is.EqualTo(.45f).Within(.006f));
            PlayFrames(p, far, 168, ref time);
            Assert.That(p.Distance, Is.EqualTo(held).Within(.01f));
        }

        [Test] public void FarSubjectCannotPullTextBehindACloseOccluderAndTheNearLimitStillApplies()
        {
            var p = new CaptionDepthPlacement(); p.Reset(3);
            float time = 0;
            var near = new Result {center=1/.45f, above=1/.45f, below=1/.45f, subject=.2f};
            PlayFrames(p, near, 168, ref time);
            Assert.That(p.Distance, Is.InRange(.44f, .45f));
            var extreme = new Result {center=4, above=4, below=4, subject=.2f};
            PlayFrames(p, extreme, 120, ref time);
            Assert.That(p.Distance, Is.EqualTo(.35f).Within(.001f));
            PlayFrames(p, Result.Missing, 360, ref time);
            Assert.That(p.Distance, Is.EqualTo(3).Within(.001f));
        }

        [TestCase(-.50f, 0)][TestCase(-.50f, 32)][TestCase(.30f, -28)]
        public void OffAxisCaptionMatchesTheViewingSubjectsBinocularAngle(float height, float yaw)
        {
            var box = new Rect(-.12f, height - .02f, .24f, .04f);
            var basis = Quaternion.Euler(0, yaw, 0);
            var sample = Measure(i => i < 3*RegionSize ? 2 : 17.5f, footprint:box, captionToHead:basis);
            Assert.That(sample.center, Is.InRange(.1f, .4f));
            Assert.That(sample.subject, Is.InRange(2.1f, 2.35f));
            var p = new CaptionDepthPlacement(); p.Reset(3);
            float time = 0;
            PlayFrames(p, sample, 216, ref time);
            Vector3 position = basis * new Vector3(box.center.x, box.center.y + RegionOffset(p.Region), 1) * p.Distance;
            Vector3 eye = Vector3.right * .032f;
            float textAngle = Vector3.Angle(position + eye, position - eye);
            float subjectAngle = 2 * Mathf.Atan(.032f * sample.subject) * Mathf.Rad2Deg;
            Assert.That(textAngle, Is.EqualTo(subjectAngle).Within(.06f));
        }

        [Test] public void FootprintIncludesMultipleLinesAndTheFullWidthBackgroundAtTheUsersHeight()
        {
            var root=new GameObject("VR Subtitles",typeof(RectTransform),typeof(Canvas));
            try{
                ((RectTransform)root.transform).sizeDelta=new Vector2(1300,300);
                var caption=root.AddComponent<CaptionPresenter>();caption.Initialize(1300,300,true);
                var style=new SubtitleStyle();
                caption.SetText("First",42,style);Rect single=caption.TangentFootprint(-.75f);
                style.background=SubtitleBackground.FullLine;style.shadow=true;
                caption.SetText("First\nSecond",42,style);Rect multi=caption.TangentFootprint(-.75f);
                Assert.That(multi.height,Is.GreaterThan(single.height));
                Assert.That(multi.width,Is.EqualTo(.65f).Within(.002f));
                Assert.That(multi.center.x,Is.EqualTo(0).Within(.002f));
                Assert.That(caption.TangentFootprint(.45f).y-single.y,Is.GreaterThan(.32f));
                Assert.That(caption.TangentFootprint(.45f).center.y-multi.center.y,Is.EqualTo(.4f).Within(.0001f));
            }finally{UnityEngine.Object.DestroyImmediate(root);}
        }

        [TestCase(true)][TestCase(false)]
        public void AdaptivePlanePreservesAngularSizeAndUserHeightAcrossHeadRotations(bool follow)
        {
            var head=new GameObject("Moving head",typeof(Camera));
            var screen=new GameObject("Video forward");
            var root=new GameObject("Caption plane",typeof(RectTransform));
            try{
                head.transform.SetPositionAndRotation(new Vector3(.4f,1.65f,-.1f),Quaternion.Euler(28,63,11));
                screen.transform.rotation=Quaternion.Euler(0,24,0);
                var settings=new UserSettings{subtitleOffset=-1.35f,subtitleFollow=follow,subtitleDistance=3.4f};
                var caption=root.AddComponent<CaptionPresenter>();
                var basis=follow?head.transform.rotation:screen.transform.rotation;
                foreach(float distance in new[]{.35f,.45f,1f,2.3f,5.5f}){
                    caption.Position(head.GetComponent<Camera>(),screen.transform,settings,distance,Avoidance);
                    Vector3 local=Quaternion.Inverse(basis)*(root.transform.position-head.transform.position);
                    Assert.That(local.z,Is.EqualTo(distance).Within(.0001f));
                    Assert.That(local.y/local.z,Is.EqualTo(settings.subtitleOffset/3+Avoidance).Within(.0001f));
                    Assert.That(root.transform.localScale.x/local.z,Is.EqualTo(.0005f).Within(.000001f));
                }
                Assert.That(settings.subtitleOffset,Is.EqualTo(-1.35f));Assert.That(settings.subtitleDistance,Is.EqualTo(3.4f));
            }finally{
                UnityEngine.Object.DestroyImmediate(root);UnityEngine.Object.DestroyImmediate(screen);UnityEngine.Object.DestroyImmediate(head);
            }
        }

        [Test] public void ReadoutFollowsTheCaptionPlaneWithoutExpandingItsMeasurementArea()
        {
            var root=new GameObject("Caption",typeof(RectTransform),typeof(Canvas));
            var head=new GameObject("Head",typeof(Camera));
            try{
                ((RectTransform)root.transform).sizeDelta=new Vector2(1300,300);
                var caption=root.AddComponent<CaptionPresenter>();caption.Initialize(overlay:true);
                var settings=new UserSettings{subtitleOffset=-.75f};
                caption.SetText("First line\nSecond line",42,new SubtitleStyle{background=SubtitleBackground.FullLine});
                var before=caption.TangentFootprint(settings.subtitleOffset);
                Assert.That(root.transform.Find("Caption depth readout"),Is.Null);
                var camera=head.GetComponent<Camera>();
                caption.Position(camera,head.transform,settings,2.75f,0);
                caption.ShowDepthReadout(.25f,"阅读中，保持字幕位置。",camera);
                Assert.That(caption.DepthReadoutText,Does.Contain("4.00 m").And.Contain("2.75 m"));
                Assert.That(caption.Text,Is.EqualTo("First line\nSecond line"));
                Assert.That(caption.TangentFootprint(settings.subtitleOffset),Is.EqualTo(before));
                var readout=(RectTransform)root.transform.Find("Caption depth readout");
                Assert.That(readout.localPosition.z,Is.Zero);
                float inkBottom=(before.yMin-settings.subtitleOffset/3)/.0005f;
                Assert.That(readout.localPosition.y+readout.rect.yMax,Is.LessThan(inkBottom));
                settings.subtitleOffset=-3;
                caption.Position(camera,head.transform,settings,2.75f,0);
                caption.ShowDepthReadout(-1,"字幕区域有效匹配不足，使用固定距离。",camera);
                Assert.That(caption.DepthReadoutText,Does.Contain("—").And.Not.Contain("4.00 m"));
                Assert.That(readout.localPosition.y,Is.Positive);
                caption.SetText("",42,new SubtitleStyle());
                Assert.That(caption.DepthReadoutText,Is.Empty);
                Assert.That(readout.gameObject.activeSelf,Is.False);
            }finally{UnityEngine.Object.DestroyImmediate(head);UnityEngine.Object.DestroyImmediate(root);}
        }

        [Test] public void ReadoutDistinguishesDistantAndMissingMeasurementsInEveryLanguage()
        {
            var previous=Localization.Preference;
            var root=new GameObject("Caption",typeof(RectTransform),typeof(Canvas));
            var head=new GameObject("Head",typeof(Camera));
            try{
                var caption=root.AddComponent<CaptionPresenter>();caption.Initialize(overlay:true);
                caption.SetText("Caption",42,new SubtitleStyle());
                caption.Position(head.GetComponent<Camera>(),head.transform,new UserSettings(),3.1f,0);
                foreach(var language in new[]{AppLanguage.Chinese,AppLanguage.English,AppLanguage.Japanese}){
                    Localization.SetLanguage(language);
                    caption.ShowDepthReadout(0,"已暂停，保持字幕位置。",head.GetComponent<Camera>());
                    Assert.That(caption.DepthReadoutText,Does.Contain(Localization.T("远景")).And.Contain("3.10 m"));
                    caption.ShowDepthReadout(0,"已暂停，保持字幕位置。",head.GetComponent<Camera>(),2);
                    Assert.That(caption.DepthReadoutText, Does.Contain("0.50 m"));
                    caption.ShowDepthReadout(float.NaN,"固定距离",head.GetComponent<Camera>());
                    Assert.That(caption.DepthReadoutText,Does.Contain("—").And.Contain(Localization.T("固定距离")));
                    Assert.That(caption.DepthReadoutText, Does.Not.Contain("0.50 m"));
                }
            }finally{Localization.SetLanguage(previous);UnityEngine.Object.DestroyImmediate(head);UnityEngine.Object.DestroyImmediate(root);}
        }

        [UnityTest] public IEnumerator ThinTexturedForegroundKeepsItsLocalDisparityAgainstTheWideBackground()
        {
            if (!CaptionDepthSampler.Supported) Assert.Ignore("Graphics device has no asynchronous RGBA8 readback.");
            const int size = 1024;
            var texture = new Texture2D(2 * size, size, TextureFormat.RGBA32, false, true);
            using var sampler = new CaptionDepthSampler();
            try
            {
                var rng = new System.Random(28);
                var background = new byte[size * size];
                var foreground = new byte[size * size];
                rng.NextBytes(background); rng.NextBytes(foreground);
                var pixels = new Color32[2 * size * size];
                int band = Mathf.RoundToInt(size * (.5f + Mathf.Atan(-.25f) / Mathf.PI));
                for (int y = 0; y < size; y++)
                for (int x = 0; x < pixels.Length / size; x++)
                {
                    int u = x % size;
                    bool right = x >= size;
                    bool near = Math.Abs(y - band) <= 6 && u + (right ? 20 : 0) > size / 2;
                    int shift = right ? (near ? 20 : 2) : 0;
                    byte value = (near ? foreground : background)[y * size + (u + shift) % size];
                    pixels[y * 2 * size + x] = new Color32(value, value, value, 255);
                }
                texture.SetPixels32(pixels); texture.Apply();
                sampler.Capture(texture, new ViewSettings { projection=Projection.Equirect180, stereo=StereoLayout.SideBySide },
                    new Rect(-.22f, -.27f, .44f, .04f), Quaternion.identity, Quaternion.identity, .064f);
                UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
                double deadline = Time.realtimeSinceStartupAsDouble + 8;
                Result result;
                bool completed;
                while (!(completed = sampler.TryTake(out result)) && Time.realtimeSinceStartupAsDouble < deadline)
                    yield return null;
                Assert.That(completed, Is.True);
                Assert.That(result.center, Is.InRange(.87f, 1.18f));
                Assert.That(result.above, Is.InRange(.08f, .24f));
                Assert.That(result.below, Is.InRange(.08f, .24f));
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        [UnityTest] public IEnumerator GpuMappingAndReadbackPreserveStereoOrderZoomAnd180Boundary()
        {
            if (!CaptionDepthSampler.Supported) Assert.Ignore("Graphics device has no asynchronous RGBA8 readback.");
            using var sampler = new CaptionDepthSampler();
            foreach(var layout in new[]{StereoLayout.SideBySide,StereoLayout.TopBottom})
            {
                const int size=512;
                bool sbs=layout==StereoLayout.SideBySide;
                var texture=new Texture2D(sbs?size*2:size,sbs?size:size*2,TextureFormat.RGBA32,false,true);
                try{
                    var pixels=new Color32[texture.width*texture.height];
                    var rng=new System.Random(375);var noise=new byte[size*size];rng.NextBytes(noise);
                    for(int y=0;y<texture.height;y++)for(int x=0;x<texture.width;x++){
                        bool right=sbs?x>=size:y<size;
                        byte v=noise[(y%size)*size+(x%size+(right?4:0))%size];
                        pixels[y*texture.width+x]=new Color32(v,v,v,255);
                    }
                    texture.SetPixels32(pixels);texture.Apply();
                    var view=new ViewSettings{projection=Projection.Equirect180,stereo=layout};
                    for(int i=0;i<5;i++){
                        view.swapEyes=i==1;view.panoramaZoom=i==2?2:1;
                        view.projection=i==4?Projection.Equirect360:Projection.Equirect180;
                        Quaternion pose=i==3?Quaternion.Euler(0,120,0):Quaternion.identity;
                        sampler.Capture(texture,view,new Rect(-.15f,-.19f,.30f,.10f),Quaternion.identity,pose,.064f);
                        // An unfocused EditMode runner can skip render frames. Flush only this test's GPU submission.
                        UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
                        double deadline=Time.realtimeSinceStartupAsDouble+8;
                        Result sample;
                        bool completed;
                        while(!(completed=sampler.TryTake(out sample))&&Time.realtimeSinceStartupAsDouble<deadline){
                            UnityEditor.EditorApplication.QueuePlayerLoopUpdate();yield return null;
                        }
                        Assert.That(completed,Is.True,$"No result for {layout} case {i}");
                        Assert.That(sample.readError,Is.False);
                        if(i==0)Assert.That(sample.center,Is.InRange(.35f,.55f));
                        if(i==1)Assert.That(sample.center,Is.Zero);
                        if(i==2||i==4)Assert.That(sample.center,Is.InRange(.68f,.99f));
                        if(i==3)Assert.That(sample.center,Is.Negative);
                    }
                    sampler.Capture(texture,view,new Rect(-.1f,-.2f,.2f,.08f),Quaternion.identity,Quaternion.identity,.064f);
                    sampler.Cancel();
                    UnityEngine.Rendering.AsyncGPUReadback.WaitAllRequests();
                    Assert.That(sampler.TryTake(out _),Is.False);
                    Assert.That(sampler.CanCapture,Is.True);
                }finally{UnityEngine.Object.DestroyImmediate(texture);}
            }
        }
    }
}
