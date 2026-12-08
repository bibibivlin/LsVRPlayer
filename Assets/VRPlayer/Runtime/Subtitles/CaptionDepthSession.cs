using System;
using UnityEngine;
using UnityEngine.XR;

namespace VRPlayer
{
    public sealed class CaptionDepthSession : IDisposable
    {
        public readonly CaptionDepthPlacement Placement = new CaptionDepthPlacement();
        private readonly CaptionDepthSampler sampler = new CaptionDepthSampler();
        private readonly bool supported = CaptionDepthSampler.Supported;
        private bool playing, havePose, waitingForSeek;
        private int generation, mapping, cueId, previousFrame = -1;
        private long lastPosition, seekPosition;
        private float nextSample, submitted, lastTick, lastCueAt, seekRequestedAt;
        private float measuredAt = float.NegativeInfinity;
        private Quaternion lastPose, referencePose, samplePose;
        private Rect footprint;
        private string cue;
        private CaptionStereoMeasurement.Result measurement = CaptionStereoMeasurement.Result.Missing;
        public string Status { get; private set; } = Waiting;
        public const string Waiting = "等待立体字幕画面，使用固定距离。";
        public int Samples { get; private set; }
        public int Matches => measurement.matched;
        // The neighbouring region represents the caption only after its vertical move has finished.
        public float ForegroundInverse => Placement.MovingVertically ? -1 : measurement.At(Placement.Region);
        public float SubjectInverse => measurement.subject;
        public float MainMilliseconds => sampler.MainMilliseconds;
        public float WorkerMilliseconds => sampler.WorkerMilliseconds;
        public bool Active { get; private set; }

        public static string Unsupported(ViewSettings view, bool ass)
        {
            if (view.projection == Projection.Flat) return "平面字幕随视频画面显示。";
            if (ass) return "ASS 仅支持平面视频，当前投影已暂停显示。";
            if (view.monoEye || view.stereo == StereoLayout.Mono) return "单眼画面无法测距，使用固定距离。";
            if ((view.stereo != StereoLayout.SideBySide && view.stereo != StereoLayout.TopBottom) ||
                view.projection < Projection.Equirect180 || view.projection > Projection.Eac3x2 ||
                !float.IsFinite(view.panoramaZoom) || (view.projection == Projection.Fisheye &&
                (!float.IsFinite(view.fisheyeFov) || view.fisheyeFov <= 0 || view.fisheyeFov > 360)))
                return "当前投影无法测距，使用固定距离。";
            return null;
        }

        public void Reset()
        {
            sampler.Cancel();
            Active = playing = havePose = waitingForSeek = false;
            previousFrame = -1;
            nextSample = 0; cue = null; Status = Waiting; Samples = 0;
            ClearMeasurement();
        }

        private void ClearMeasurement()
        {
            measuredAt = float.NegativeInfinity;
            measurement = CaptionStereoMeasurement.Result.Missing;
        }

        private void RestartReading()
        {
            sampler.Cancel();
            Placement.BeginCue();
            ClearMeasurement();
        }

        public void Seek(long position, int frame)
        {
            Reset();
            waitingForSeek = true;
            seekPosition = position;
            previousFrame = frame;
            seekRequestedAt = Time.unscaledTime;
            nextSample = seekRequestedAt + .35f;
        }

        // Follow the acknowledged media state. A queued Android pause can still produce
        // playing snapshots; treating those as a resume would clear the frozen readout.
        private void Suspend(float now)
        {
            if (now - measuredAt > CaptionDepthPlacement.EvidenceLifetime) ClearMeasurement();
            sampler.Cancel();
            playing = false;
            Placement.Hold(now);
        }

        public void Tick(Camera head, Transform video, CaptionPresenter caption, ViewSettings view, UserSettings settings,
            IMediaBackend backend, MediaSnapshot state, int currentCue, bool focus)
        {
            float now = Time.unscaledTime;
            // Panorama UVs use the same layout for full- and half-resolution stereo.
            int key = HashCode.Combine(view.projection, view.stereo, view.swapEyes, view.fisheyeFov, view.panoramaZoom,
                settings.subtitleFollow, state.width, state.height);
            if (Active && (state.generation != generation || key != mapping || (!waitingForSeek && state.position + 250 < lastPosition)))
                Reset();
            if (!Active)
            {
                Active = true; generation = state.generation; mapping = key;
                Placement.Reset(settings.subtitleDistance);
                lastTick = now;
            }
            lastPosition = state.position;
            float dt = now - lastTick; lastTick = now;
            if (!supported) { Status = "设备无法异步读取画面，使用固定距离。"; return; }
            if (string.IsNullOrEmpty(caption.Text))
            {
                if (cue != null) { RestartReading(); cue = null; }
                if (now - lastCueAt > CaptionDepthPlacement.EvidenceLifetime) Placement.Reset(settings.subtitleDistance);
                Status = Waiting; return;
            }
            lastCueAt = now;
            Rect actual = caption.TangentFootprint(settings.subtitleOffset);
            Quaternion pose = Quaternion.Inverse(video.rotation) * head.transform.rotation;
            bool running = focus && state.playing && state.state == 3 && !state.HasError;
            if (cue != caption.Text || cueId != currentCue || footprint != actual)
            {
                if (!running) Placement.Reset(settings.subtitleDistance);
                cue = caption.Text; cueId = currentCue; footprint = actual;
                RestartReading();
            }
            bool turning = havePose && Quaternion.Angle(pose, lastPose) > Mathf.Max(1f, 75f * dt);
            if (turning || (havePose && Quaternion.Angle(referencePose, pose) > 10))
            {
                RestartReading();
                referencePose = pose; nextSample = now + .22f;
                // A paused viewer can turn away from the depth that was previously measured.
                if (!running) Placement.Reset(settings.subtitleDistance);
            }
            if (!havePose) referencePose = pose;
            havePose = true; lastPose = pose;
            if (!running)
            {
                if (playing) Suspend(now);
                bool pausedFrame = focus && state.state == 3 && !state.HasError;
                if (!pausedFrame) { Placement.Step(settings.subtitleDistance,now,dt); ClearMeasurement(); }
                Status = pausedFrame ? "已暂停，保持字幕位置。" : Waiting;
                return;
            }
            if (!playing)
            {
                Placement.Hold(now);
                RestartReading();
                playing = true;
            }
            if (float.IsFinite(measuredAt) && !measurement.readError && now - measuredAt > CaptionDepthPlacement.EvidenceLifetime)
                ClearMeasurement();
            if (sampler.TryTake(out var result) && now - submitted < .75f && Quaternion.Angle(pose, samplePose) <= 3.5f)
            {
                Samples++;
                measurement = result;
                measuredAt = now;
                Placement.Observe(result, now);
                if (result.readError) nextSample = now + 2;
            }
            Placement.Step(settings.subtitleDistance, now, dt);
            Status = ReadingStatus();
            if (!sampler.CanCapture || Placement.MovingVertically || now < nextSample) return;
            nextSample = now + 1f / 3;
            var texture = backend.Texture;
            if (texture == null || state.width < 64 || state.height < 64 || actual.width <= 0 || actual.height <= 0)
            {
                ClearMeasurement(); Status = Waiting; return;
            }
            int frame = backend.RenderedFrames;
            if (frame == previousFrame) return;
            if (waitingForSeek)
            {
                if (Math.Abs(state.position - seekPosition) > 500 + (now - seekRequestedAt) * 1000 * settings.speed) return;
                waitingForSeek = false;
            }
            previousFrame = frame; samplePose = pose; submitted = now;
            var captionToHead = settings.subtitleFollow ? Quaternion.identity : Quaternion.Inverse(pose);
            sampler.Capture(texture, view, actual, captionToHead, pose, EyeSeparation(head), Placement.Distance);
        }

        private string ReadingStatus()
        {
            if (Placement.MovingVertically) return "正在移动字幕以避让前景。";
            if (!float.IsFinite(measuredAt)) return Placement.Tracking ? "等待新测量，保持字幕位置。" : Waiting;
            if (measurement.readError) return Placement.Tracking ? "读取失败，暂时保持字幕位置。" : "画面读取失败，使用固定距离。";
            if (ForegroundInverse < 0)
            {
                if (Placement.Tracking) return "匹配不足，暂时保持字幕位置。";
                if (measurement.hasDisparity) return "字幕区域有效匹配不足，使用固定距离。";
                return "未检出可靠的双眼视差，使用固定距离。";
            }
            if (!Placement.Tracking) return "正在确认字幕区域的深度。";
            if (Placement.AtTargetDistance && Placement.Distance <= CaptionDepthPlacement.NearLimit + .001f)
                return "已到自动字幕最近距离。";
            return Placement.AtTargetDistance ? "阅读中，保持字幕位置。" : "正在调整字幕距离。";
        }

        private static float EyeSeparation(Camera head)
        {
            if (head.stereoEnabled)
            {
                // Use the same eye origins as the world-space caption renderer.
                Vector3 leftOrigin = head.GetStereoViewMatrix(Camera.StereoscopicEye.Left).inverse.GetColumn(3);
                Vector3 rightOrigin = head.GetStereoViewMatrix(Camera.StereoscopicEye.Right).inverse.GetColumn(3);
                float rendered = Vector3.Distance(leftOrigin, rightOrigin);
                if (rendered >= .045f && rendered <= .085f) return rendered;
            }
            var device = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if (device.TryGetFeatureValue(CommonUsages.leftEyePosition, out Vector3 left) &&
                device.TryGetFeatureValue(CommonUsages.rightEyePosition, out Vector3 right))
            {
                float baseline = Vector3.Distance(left, right);
                if (baseline >= .045f && baseline <= .085f) return baseline;
            }
            float ipd = head.stereoSeparation;
            return head.stereoEnabled && ipd >= .045f && ipd <= .085f ? ipd : .064f;
        }

        public void Dispose() => sampler.Dispose();
    }
}
