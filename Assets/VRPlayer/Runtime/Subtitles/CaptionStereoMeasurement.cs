using System;
using System.Threading;
using UnityEngine;

namespace VRPlayer
{
    // Each probe is a little rectified stereo pair in the viewer's tangent plane.
    // z converts inverse head-axis depth into caption-plane depth or head-forward vergence.
    public static class CaptionStereoMeasurement
    {
        public const int Columns = 7, Rows = 4, RegionSize = Columns * Rows;
        public const int ProbeCount = 3 * RegionSize + 9;
        private const int DetailRange = 24, ContextRange = 26, VerticalRange = 2;
        private const int ContextRadiusX = 8, ContextRadiusY = 6;
        // Both angular scales are packed side by side in one readback. They share the
        // middle row so a flipped GPU readback still provides a rectified stereo pair.
        public const int DetailWidth = 2 * (DetailRange + 3) + 1, DetailHeight = 11;
        public const int ContextWidth = 2 * (ContextRange + ContextRadiusX) + 1, Width = DetailWidth + ContextWidth;
        public const int PatchHeight = 2 * (VerticalRange + ContextRadiusY + 1) + 1, Height = ProbeCount * PatchHeight;
        public const float DetailPitch = .004f, ContextPitch = .008f, Avoidance = .0524f;

        private readonly struct Window
        {
            public readonly int radiusX, radiusY, step, samples;
            public readonly int minEnergy, range, center, middleRow, width, height;
            public readonly float pitch;
            public Window(int radiusX, int radiusY, int step, float minDeviation, int range, float pitch)
            {
                this.radiusX = radiusX; this.radiusY = radiusY; this.step = step;
                this.range = range; this.pitch = pitch;
                center = range + radiusX; middleRow = VerticalRange + radiusY + 1;
                width = 2 * center + 1; height = 2 * middleRow + 1;
                samples = (2 * radiusX / step + 1) * (2 * radiusY / step + 1);
                minEnergy = (int)Math.Ceiling(minDeviation * minDeviation * samples * samples);
            }
        }

        // Small windows preserve foreground edges. Spaced samples in the wider window
        // include enough context to distinguish softly textured surfaces at bounded cost.
        private static readonly Window Detail = new Window(3, 2, 1, 5, DetailRange, DetailPitch);
        private static readonly Window Context = new Window(ContextRadiusX, ContextRadiusY, 2, 2.5f, ContextRange, ContextPitch);

        public static void FillProbes(Vector4[] probes, Rect footprint, Quaternion captionToHead, float distance = 3, float eyeSeparation = 0)
        {
            for (int region = 0; region < 3; region++)
            {
                float offset = RegionOffset(region);
                Vector3 center = captionToHead * new Vector3(footprint.center.x, footprint.center.y + offset, 1);
                // For eyes separated horizontally by B and target D*p, the vergence
                // angle to first order is B/D * length(p.yz)/dot(p,p). Match this at
                // the text centre when the subject and text lie along different rays.
                float planeScale = center.z > .35f
                    ? center.sqrMagnitude / Mathf.Sqrt(center.y * center.y + center.z * center.z) : 1;
                for (int row = 0; row < Rows; row++)
                for (int col = 0; col < Columns; col++)
                {
                    float x = Mathf.Lerp(footprint.xMin, footprint.xMax, col / (Columns - 1f));
                    float y = Mathf.Lerp(footprint.yMin, footprint.yMax, row / (Rows - 1f)) + offset;
                    Vector3 p = captionToHead * new Vector3(x, y, 1);
                    Vector4 probe = new Vector4(0, 0, 0, planeScale);
                    if (p.z > .35f)
                    {
                        float sphereInverseZ = p.magnitude / (p.z * VideoPresenter.PanoramaRadius);
                        // Match from the left-eye footprint at the actual caption plane. The sphere
                        // sampler is centered between the eyes, so remove its own baseline offset.
                        float leftShift = .5f * eyeSeparation * (1 / (distance * p.z) - sphereInverseZ);
                        probe = new Vector4(p.x / p.z + leftShift, p.y / p.z, p.z, planeScale);
                    }
                    probes[region * RegionSize + row * Columns + col] = probe;
                }
            }
            for (int i = 0; i < 9; i++)
            {
                float x = (i % 3 - 1) * .045f, y = (i / 3 - 1) * .045f;
                float forwardVergence = Mathf.Sqrt(1 + y * y) / (1 + x * x + y * y);
                probes[3 * RegionSize + i] = new Vector4(x, y, forwardVergence, 0);
            }
        }

        public static float RegionOffset(int region) => region == 1 ? Avoidance : region == 2 ? -Avoidance : 0;

        public struct Result
        {
            // Inverse virtual display distance. Negative values denote missing evidence.
            public float center, above, below, subject;
            internal Vector3 subjectPlaneScale;
            public int matched;
            public bool readError, hasDisparity;
            public float At(int region) => region == 0 ? center : region == 1 ? above : below;
            internal float SubjectAt(int region) => float.IsFinite(subject) && subject >= 0
                ? subject * Mathf.Max(1, subjectPlaneScale[region]) : -1;
            public static Result Missing => new Result {center = -1, above = -1, below = -1, subject = -1};
        }

        public static Result Analyze(byte[] rgba, Vector4[] probes, float eyeSeparation, CancellationToken token)
        {
            var result = Result.Missing;
            result.subjectPlaneScale = new Vector3(probes[0].w, probes[RegionSize].w, probes[2 * RegionSize].w);
            var depth = new float[ProbeCount];
            Array.Fill(depth, float.NaN);
            var pattern = new int[Context.samples];
            var scores = new float[2 * ContextRange + 1];
            int stereoSupport = 0;
            for (int tile = 0; tile < ProbeCount; tile++)
            {
                token.ThrowIfCancellationRequested();
                int start = tile * Width * PatchHeight * 4, contextStart = start + DetailWidth * 4;
                int id = rgba[contextStart + 2] - 1;
                if ((uint)id >= ProbeCount || probes[id].z <= 0) continue;
                int detailStart = start + (PatchHeight - DetailHeight) / 2 * Width * 4;
                Window window = Detail;
                if (!Correspondence(rgba, detailStart, window, pattern, scores, out float shift))
                {
                    window = Context;
                    if (!Correspondence(rgba, contextStart, window, pattern, scores, out shift)) continue;
                }
                if (Math.Abs(shift) > .55f) stereoSupport++;
                Vector4 probe = probes[id];
                // Equal texture rays land on the finite video sphere. Add its small vergence
                // to the signed texture disparity. This calibrates the display, not the camera rig.
                float sphereInverseZ = (float)Math.Sqrt(1 + probe.x * probe.x + probe.y * probe.y) / VideoPresenter.PanoramaRadius;
                // Retain the sign for neighbourhood agreement, including beyond optical infinity.
                depth[id] = (shift * window.pitch / eyeSeparation + sphereInverseZ) * probe.z;
                result.matched++;
            }
            if (stereoSupport < 4) return result; // Two copies of a mono view cannot establish depth.
            result.hasDisparity = true;
            result.center = Foreground(depth, 0);
            result.above = Foreground(depth, RegionSize);
            result.below = Foreground(depth, 2 * RegionSize);
            int gaze = 3 * RegionSize;
            Array.Sort(depth, gaze, 9);
            int first = gaze;
            while (first < ProbeCount && float.IsNaN(depth[first])) first++;
            if (ProbeCount - first >= 4) result.subject = Math.Max(0, depth[(first + ProbeCount) / 2]);
            return result;
        }

        private static float Foreground(float[] depths, int start)
        {
            int count = 0, quadrants = 0;
            float nearest = float.NegativeInfinity;
            int supported = 0;
            for (int i = 0; i < RegionSize; i++)
            {
                float d = depths[start + i];
                if (float.IsNaN(d)) continue;
                count++;
                int col = i % Columns, row = i / Columns;
                quadrants |= 1 << ((col < Columns / 2 ? 0 : 1) + (row < Rows / 2 ? 0 : 2));
                // Two adjacent, agreeing patches can identify a small foreground object
                // even when most of a multi-line caption lies over distant background.
                if (col > 0 && Agree(d, depths[start + i - 1]))
                {
                    nearest = Math.Max(nearest, Math.Min(d, depths[start + i - 1]));
                    supported |= (1 << i) | (1 << (i - 1));
                }
                if (row > 0 && Agree(d, depths[start + i - Columns]))
                {
                    nearest = Math.Max(nearest, Math.Min(d, depths[start + i - Columns]));
                    supported |= (1 << i) | (1 << (i - Columns));
                }
            }
            int neighbours = 0;
            for (; supported != 0; supported &= supported - 1) neighbours++;
            return count >= RegionSize / 2 && quadrants == 15 && neighbours * 2 >= count ? Math.Max(0, nearest) : -1;
        }

        private static bool Agree(float a, float b) =>
            Math.Abs(a - b) <= .10f + .15f * Math.Min(Math.Abs(a), Math.Abs(b));

        // A 3-tap tent suppresses sampling-phase differences between the two eyes on fine
        // textures. Filter only within the same patch and never across the 180/fisheye mask.
        private static void FilterTile(byte[] pixels, int start, Window window)
        {
            for (int y = 0; y < window.height; y++) FilterLine(pixels, start + y * Width * 4, 4, window.width);
            for (int x = 0; x < window.width; x++) FilterLine(pixels, start + x * 4, Width * 4, window.height);
        }

        private static void FilterLine(byte[] pixels, int first, int stride, int length)
        {
            int left = pixels[first], right = pixels[first + 1];
            for (int i = 1, p = first + stride; i < length - 1; i++, p += stride)
            {
                int l = pixels[p], r = pixels[p + 1];
                if (pixels[p - stride + 3] != 0 && pixels[p + 3] != 0 && pixels[p + stride + 3] != 0)
                {
                    pixels[p] = (byte)((left + 2 * l + pixels[p + stride] + 2) >> 2);
                    pixels[p + 1] = (byte)((right + 2 * r + pixels[p + stride + 1] + 2) >> 2);
                }
                left = l; right = r;
            }
        }

        // Zero-mean normalized cross correlation tolerates different brightness in each eye.
        // Reject flat patches, range limits and repeated peaks before subpixel refinement.
        private static bool Correspondence(byte[] rgba, int start, Window window, int[] pattern,
            float[] scores, out float shift)
        {
            FilterTile(rgba, start, window);
            shift = 0;
            if (!Find(rgba, start, window.center, window.middleRow, 0, window, pattern, scores, out float right, out int y)
                || !Find(rgba, start, (int)Math.Round(right), y, 1, window, pattern, scores, out float back, out int backY)
                || Math.Abs(back - window.center) > .95f || Math.Abs(backY - window.middleRow) > 1) return false;
            shift = window.center - right;
            return true;
        }

        private static bool Find(byte[] rgba, int start, int x, int y, int channel, Window window, int[] pattern,
            float[] scores, out float match, out int matchY)
        {
            match = 0; matchY = window.middleRow;
            int sum = 0, square = 0, n = 0;
            for (int dy = -window.radiusY; dy <= window.radiusY; dy += window.step)
            {
                int p = start + ((y + dy) * Width + x - window.radiusX) * 4;
                for (int dx = -window.radiusX; dx <= window.radiusX; dx += window.step, p += 4 * window.step)
                {
                    if (rgba[p + 3] == 0) return false;
                    int value = rgba[p + channel];
                    pattern[n++] = value; sum += value; square += value * value;
                }
            }
            int energy = window.samples * square - sum * sum;
            if (energy < window.minEnergy) return false;
            for (int i = 0; i < window.samples; i++) pattern[i] = window.samples * pattern[i] - sum;
            float best = -1;
            int peak = 0;
            int scoreCount = 2 * window.range + 1;
            for (int i = 0; i < scoreCount; i++)
            {
                float atX = -1;
                for (int yy = window.middleRow - VerticalRange; yy <= window.middleRow + VerticalRange; yy++)
                {
                    float score = Correlation(rgba, start, window.radiusX + i, yy, 1 - channel, window, pattern, energy);
                    if (score > atX) atX = score;
                    if (score > best) { best = score; peak = i; matchY = yy; }
                }
                scores[i] = atX;
            }
            if (best < .70f || peak == 0 || peak == scoreCount - 1) return false;
            if (!DistinctPeak(scores, scoreCount, peak, window.step == 1)) return false;
            int bestX = window.radiusX + peak;
            int otherEye = 1 - channel;
            float fractionX = Subpixel(Correlation(rgba, start, bestX - 1, matchY, otherEye, window, pattern, energy), best,
                Correlation(rgba, start, bestX + 1, matchY, otherEye, window, pattern, energy));
            // Validate the fractional correspondence itself. An edge halfway between two
            // texels can give two mediocre integer peaks but a strong interpolated match.
            if (best < .97f)
            {
                float fractionY = Subpixel(Correlation(rgba, start, bestX, matchY - 1, otherEye, window, pattern, energy), best,
                    Correlation(rgba, start, bestX, matchY + 1, otherEye, window, pattern, energy));
                best = Math.Max(best, FractionalCorrelation(rgba, start, bestX, matchY, fractionX, fractionY,
                    otherEye, window, pattern, energy));
            }
            if (best < .84f) return false;
            match = bestX + fractionX;
            return true;
        }

        private static bool DistinctPeak(float[] scores, int count, int peak, bool detail)
        {
            float best = scores[peak];
            for (int i = 0; i < count; i++)
            {
                int separation = Math.Abs(i - peak);
                if (separation <= 2) continue;
                if (detail)
                {
                    if (scores[i] > best - .075f) return false;
                    continue;
                }
                // A smooth surface can have a single broad correlation peak. Reject a
                // competing local maximum or a flat plateau, not the peak's own shoulder.
                bool maximum = (i == 0 || scores[i] >= scores[i - 1]) &&
                    (i == count - 1 || scores[i] >= scores[i + 1]);
                if ((maximum && scores[i] > best - .05f) || (separation >= 5 && scores[i] > best - .02f)) return false;
            }
            return true;
        }

        private static float Subpixel(float before, float center, float after)
        {
            float curvature = before + after - 2 * center;
            return curvature < -.001f ? Math.Clamp(.5f * (before - after) / curvature, -.5f, .5f) : 0;
        }

        private static float FractionalCorrelation(byte[] rgba, int start, int x, int y, float dx, float dy,
            int channel, Window window, int[] pattern, int energy)
        {
            int sx = Math.Sign(dx) * 4, sy = Math.Sign(dy) * Width * 4, index = 0;
            float fx = Math.Abs(dx), fy = Math.Abs(dy);
            double sum = 0, square = 0, product = 0;
            for (int row = -window.radiusY; row <= window.radiusY; row += window.step)
            {
                int p = start + ((y + row) * Width + x - window.radiusX) * 4;
                for (int col = -window.radiusX; col <= window.radiusX; col += window.step, p += 4 * window.step)
                {
                    if (rgba[p + 3] == 0 || rgba[p + sx + 3] == 0 || rgba[p + sy + 3] == 0 || rgba[p + sx + sy + 3] == 0) return -1;
                    int a = p + channel, b = a + sy;
                    float v = (rgba[a] + fx * (rgba[a + sx] - rgba[a])) * (1 - fy) + (rgba[b] + fx * (rgba[b + sx] - rgba[b])) * fy;
                    sum += v; square += v * v; product += pattern[index++] * v;
                }
            }
            double other = window.samples * square - sum * sum;
            return other < window.minEnergy ? -1 : (float)(product / Math.Sqrt(energy * other));
        }

        private static float Correlation(byte[] rgba, int start, int x, int y, int channel, Window window, int[] pattern, int energy)
        {
            int sum = 0, square = 0, product = 0, i = 0;
            for (int dy = -window.radiusY; dy <= window.radiusY; dy += window.step)
            {
                int p = start + ((y + dy) * Width + x - window.radiusX) * 4;
                for (int dx = -window.radiusX; dx <= window.radiusX; dx += window.step, p += 4 * window.step)
                {
                    if (rgba[p + 3] == 0) return -1;
                    int v = rgba[p + channel]; sum += v; square += v * v; product += pattern[i++] * v;
                }
            }
            int other = window.samples * square - sum * sum;
            return other < window.minEnergy ? -1 : (float)(product / Math.Sqrt((double)energy * other));
        }
    }
}
