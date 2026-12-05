using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class SnapshotTimeline
    {
        internal const uint TimedDatagram = 0x31544652; // RFT1
        internal const int HeaderBytes = 8;
        private float? clockOffset;
        private float latest = float.NegativeInfinity;
        private float interval = 1f / 30f;
        private float renderTime = float.NegativeInfinity;

        public void Observe(float now)
        {
            float gap = now - latest;
            if (gap > 0.002f && gap < 2f)
                interval = Mathf.Lerp(interval, gap, gap > interval ? 0.65f : 0.04f);
            latest = now;
        }

        public float MapHostTime(float hostTime, float arrival)
        {
            if (!(hostTime >= 0f && hostTime < 10000000f))
                return arrival;
            if (!clockOffset.HasValue)
                clockOffset = arrival - hostTime;
            return hostTime + clockOffset.Value;
        }

        public float RenderTime(float now)
        {
            float delay = Mathf.Clamp(interval * 2.2f + 0.025f, 0.09f, 1.25f);
            if (float.IsNegativeInfinity(latest))
                return now - delay;
            float target = Mathf.Min(now - delay, latest + 0.015f);
            if (float.IsNegativeInfinity(renderTime))
                renderTime = target;
            else
                renderTime += Mathf.Clamp(target - renderTime, 0f, Time.unscaledDeltaTime * 1.2f);
            return renderTime;
        }

        public void Clear()
        {
            latest = renderTime = float.NegativeInfinity;
            interval = 1f / 30f;
            clockOffset = null;
        }
    }

    internal sealed class BufferedPose
    {
        private const int Capacity = 32;
        private readonly Sample[] samples = new Sample[Capacity];
        private int start;
        private int count;

        public void Set(float time, Vector3 position, Quaternion rotation, float teleportDistance)
        {
            if (count != 0)
            {
                int last = (start + count - 1) % Capacity;
                Sample previous = samples[last];
                float limit = teleportDistance * Mathf.Max(1f, (time - previous.Time) * 4f);
                if ((position - previous.Position).sqrMagnitude > limit * limit && time - previous.Time < 0.4f)
                    start = count = 0;
                else if (time <= previous.Time)
                {
                    samples[last] = new Sample(previous.Time, position, rotation);
                    return;
                }
            }
            if (count == Capacity)
            {
                start = (start + 1) % Capacity;
                count--;
            }
            samples[(start + count) % Capacity] = new Sample(time, position, rotation);
            count++;
        }

        public void Apply(Transform transform, float time)
        {
            if (count == 0)
                return;
            while (count > 2 && samples[(start + 1) % Capacity].Time <= time)
            {
                start = (start + 1) % Capacity;
                count--;
            }

            Sample previous = samples[start];
            if (count == 1 || time <= previous.Time)
            {
                transform.SetPositionAndRotation(previous.Position, previous.Rotation);
                return;
            }

            Sample next = samples[(start + 1) % Capacity];
            float interval = next.Time - previous.Time;
            float fraction = Mathf.Clamp01((time - previous.Time) / interval);
            Vector3 position = Vector3.Lerp(previous.Position, next.Position, fraction);
            if (time > next.Time && interval >= 0.005f)
            {
                Vector3 velocity = (next.Position - previous.Position) / interval;
                position += velocity * Mathf.Min(time - next.Time, interval * 0.3f, 0.045f);
            }
            transform.SetPositionAndRotation(position, Quaternion.Slerp(previous.Rotation, next.Rotation, fraction));
        }

        private readonly struct Sample
        {
            public readonly float Time;
            public readonly Vector3 Position;
            public readonly Quaternion Rotation;

            public Sample(float time, Vector3 position, Quaternion rotation)
            {
                Time = time;
                Position = position;
                Rotation = rotation;
            }
        }
    }
}
