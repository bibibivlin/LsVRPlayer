using UnityEngine;

namespace VRPlayer
{
    public sealed class CaptionDepthPlacement
    {
        internal const float NearLimit = .35f, FarLimit = 5.5f;
        // Inverse metres are proportional to binocular disparity at a given eye separation.
        private const float Margin = .025f, Conflict = .09f, FocusChange = .20f;
        internal const float EvidenceLifetime = 1.2f;
        public float Distance { get; private set; }
        public float Offset { get; private set; }
        public int Region { get; private set; }
        public bool Tracking { get; private set; }
        public bool MovingVertically => Mathf.Abs(Offset - CaptionStereoMeasurement.RegionOffset(Region)) > .0001f;
        internal bool AtTargetDistance => Mathf.Abs(Distance - 1 / targetInverse) < .01f;
        private float targetInverse, lastValid, acceptedForeground;
        private float candidateInverse, candidateSince, lastCandidate;
        private bool reading;
        private int candidateRegion = -1;

        public void Reset(float fixedDistance)
        {
            Distance = fixedDistance; targetInverse = 1 / Distance;
            Region = 0; Offset = 0; Tracking = false; lastValid = float.NegativeInfinity;
            BeginCue();
        }

        public void BeginCue()
        {
            candidateRegion = -1;
            reading = false;
        }

        public void Hold(float now)
        {
            candidateRegion = -1;
            targetInverse = 1 / Distance;
            if (Tracking) lastValid = now;
        }

        public void Observe(CaptionStereoMeasurement.Result sample, float now)
        {
            float visible = sample.At(Region);
            if (!float.IsFinite(visible) || visible < 0) { candidateRegion = -1; return; }
            lastValid = now;
            int selected = reading || sample.center < 0 ? Region : 0;
            float foreground = sample.At(selected);
            float desired = Mathf.Max(foreground + Margin, sample.SubjectAt(selected));
            if (foreground > .70f)
            {
                for (int i = 0; i < 3; i++)
                {
                    float other = sample.At(i);
                    float otherTarget = Mathf.Max(other + Margin, sample.SubjectAt(i));
                    // Moving the text only helps if it reduces the vergence demand or
                    // clears an occluder that even the nearest available plane cannot clear.
                    if (other >= 0 && other + .16f < foreground &&
                        (otherTarget + .16f < desired || foreground > 1 / NearLimit))
                    {
                        selected = i; foreground = other; desired = otherTarget;
                    }
                }
            }
            desired = Mathf.Clamp(desired, 1 / FarLimit, 1 / NearLimit);
            bool conflict = visible + Margin > targetInverse + Conflict;
            float confirmation = 0;
            if (reading && !conflict)
            {
                // Losing the head-direction match alone must not send the text backwards.
                bool hasSubject = sample.SubjectAt(selected) >= 0;
                bool focusEvidence = hasSubject || foreground < acceptedForeground - FocusChange;
                if (!focusEvidence || Mathf.Abs(desired - targetInverse) < FocusChange)
                {
                    candidateRegion = -1;
                    return;
                }
                confirmation = hasSubject ? .60f : .95f;
            }
            if (candidateRegion != selected || now - lastCandidate > .7f ||
                Mathf.Abs(desired - candidateInverse) > .08f + .10f * desired)
            {
                candidateRegion = selected; candidateInverse = desired; candidateSince = lastCandidate = now;
                return;
            }
            if (now <= lastCandidate) return;
            lastCandidate = now;
            candidateInverse = (candidateInverse + desired) * .5f;
            if (now - candidateSince < confirmation) return;
            targetInverse = candidateInverse;
            acceptedForeground = foreground;
            Region = selected; Tracking = reading = true; candidateRegion = -1;
        }

        public void Step(float fixedDistance, float now, float seconds)
        {
            if (now - lastValid > EvidenceLifetime)
            {
                Tracking = reading = false;
                candidateRegion = -1; Region = 0; targetInverse = 1 / fixedDistance;
            }
            seconds = Mathf.Clamp(seconds, 0, .05f);
            Offset = Mathf.MoveTowards(Offset, CaptionStereoMeasurement.RegionOffset(Region), .11f * seconds);
            float inverse = 1 / Distance;
            // Finish sidestepping a foreground object before receding behind its old position.
            if (MovingVertically && targetInverse < inverse) return;
            bool approaching = targetInverse > inverse;
            float rate = approaching ? 1.8f : 1.25f;
            // Only accelerate further outside the automatic range, towards/from a very
            // short manual fallback. In the tracking range vergence speed stays bounded.
            rate *= Mathf.Max(1, inverse * inverse * NearLimit * NearLimit);
            float next = 1 / Mathf.MoveTowards(inverse, targetInverse, rate * seconds);
            float travelSpeed = Mathf.Max(.30f, Distance) * (approaching ? 2.4f : 2f);
            Distance = Mathf.MoveTowards(Distance, next, travelSpeed * seconds);
        }
    }
}
