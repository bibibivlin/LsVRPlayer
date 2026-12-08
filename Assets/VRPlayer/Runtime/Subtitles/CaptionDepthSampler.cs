using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using static VRPlayer.CaptionStereoMeasurement;

namespace VRPlayer
{
    public sealed class CaptionDepthSampler : IDisposable
    {
        private readonly Vector4[] probes = new Vector4[ProbeCount];
        private byte[] pixels;
        private Material material;
        private CancellationTokenSource pending;
        private Task<(Result measurement, float elapsed)> worker;
        private Result? ready;
        public bool CanCapture => pending == null && !ready.HasValue;
        public float MainMilliseconds { get; private set; }
        public float WorkerMilliseconds { get; private set; }
        private const GraphicsFormat Format = GraphicsFormat.R8G8B8A8_UNorm;
        private static readonly double MillisecondsPerTick = 1000d / Stopwatch.Frequency;
        public static bool Supported => SystemInfo.supportsAsyncGPUReadback &&
            SystemInfo.IsFormatSupported(Format, GraphicsFormatUsage.Render) && SystemInfo.IsFormatSupported(Format, GraphicsFormatUsage.ReadPixels);

        public void Capture(Texture video, ViewSettings view, Rect footprint, Quaternion captionToHead, Quaternion headToVideo, float eyeSeparation, float distance = 3)
        {
            if (!CanCapture) return;
            long started = Stopwatch.GetTimestamp();
            pending = new CancellationTokenSource();
            var token = pending.Token;
            RenderTexture target = null;
            try
            {
                if (material == null)
                {
                    var shader = Resources.Load<Shader>("CaptionDepthSamples");
                    if (shader == null || !shader.isSupported) throw new NotSupportedException();
                    material = new Material(shader);
                }
                FillProbes(probes, footprint, captionToHead, distance, eyeSeparation);
                VideoPresenter.SetProjectionParameters(material, view);
                material.SetVectorArray("_Probes", probes);
                material.SetVector("_Patch", new Vector4(Width, PatchHeight, ContextPitch, ProbeCount));
                material.SetVector("_Detail", new Vector4(DetailWidth, DetailHeight, DetailPitch, 0));
                material.SetMatrix("_HeadToVideo", Matrix4x4.Rotate(headToVideo));
                target = RenderTexture.GetTemporary(new RenderTextureDescriptor(Width, Height, Format, 0) {msaaSamples = 1});
                var previous = RenderTexture.active;
                try { Graphics.Blit(video, target, material); }
                finally { RenderTexture.active = previous; }
                AsyncGPUReadback.Request(target, 0, request => Read(request, target, eyeSeparation, token));
                MainMilliseconds = ElapsedMilliseconds(started);
            }
            catch (Exception)
            {
                if (target != null) RenderTexture.ReleaseTemporary(target);
                Fail(); Finish();
            }
        }

        private void Read(AsyncGPUReadbackRequest request, RenderTexture target, float eyeSeparation, CancellationToken token)
        {
            try
            {
                if (token.IsCancellationRequested) return;
                if (request.hasError) { Fail(); return; }
                long started = Stopwatch.GetTimestamp();
                pixels ??= new byte[Width * Height * 4];
                request.GetData<byte>().CopyTo(pixels);
                MainMilliseconds += ElapsedMilliseconds(started);
                worker = Task.Run(() =>
                {
                    long matchingStarted = Stopwatch.GetTimestamp();
                    var measurement = Analyze(pixels, probes, eyeSeparation, token);
                    return (measurement, ElapsedMilliseconds(matchingStarted));
                }, token);
            }
            catch (Exception) { if (!token.IsCancellationRequested) Fail(); }
            finally { RenderTexture.ReleaseTemporary(target); if (worker == null) Finish(); }
        }

        private void CollectWorker()
        {
            if (worker == null || !worker.IsCompleted) return;
            try
            {
                var result = worker.GetAwaiter().GetResult();
                if (!pending.IsCancellationRequested)
                {
                    ready = result.measurement;
                    WorkerMilliseconds = result.elapsed;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!pending.IsCancellationRequested) Fail(); }
            finally { worker = null; Finish(); }
        }
        private static float ElapsedMilliseconds(long started) => (float)((Stopwatch.GetTimestamp() - started) * MillisecondsPerTick);

        private void Fail()
        {
            var failure = Result.Missing;
            failure.readError = true;
            ready = failure;
        }
        private void Finish() { pending.Dispose(); pending = null; }
        public bool TryTake(out Result result)
        {
            CollectWorker();
            result = ready.GetValueOrDefault();
            bool available = ready.HasValue;
            ready = null;
            return available;
        }
        public void Cancel()
        {
            pending?.Cancel();
            CollectWorker();
            ready = null;
        }
        public void Dispose()
        {
            Cancel();
            if (worker != null) { worker = null; Finish(); }
            if (material == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(material); else UnityEngine.Object.DestroyImmediate(material);
        }
    }
}
