using System;
using System.Collections.Generic;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class TacticalFlagLink
    {
        internal const uint Magic = 0x31474652; // RFG1
        internal const int HeaderBytes = 9;
        internal const int RecordBytes = 17;
        internal const int BatchSize = 48;
        internal const int PacketBytes = HeaderBytes + RecordBytes * BatchSize;

        private readonly Dictionary<SpawnPoint, uint> sequences = new Dictionary<SpawnPoint, uint>();
        private ActorManager manager;
        private float lastReceived = float.NegativeInfinity;

        public bool Active => manager != null && manager == ActorManager.instance &&
            Time.realtimeSinceStartup - lastReceived < 3f;

        public bool Receive(byte[] packet, float now)
        {
            int count = packet[8];
            if (count < 1 || count > BatchSize || packet.Length != HeaderBytes + count * RecordBytes)
                return false;
            ActorManager current = ActorManager.instance;
            if (current == null || current.spawnPoints == null || current.spawnPoints.Length == 0)
                return false;
            if (current != manager)
            {
                Clear();
                manager = current;
            }

            uint sequence = BitConverter.ToUInt32(packet, 4);
            bool changed = false;
            bool matched = false;
            for (int i = 0; i < count; ++i)
            {
                int offset = HeaderBytes + i * RecordBytes;
                var position = new Vector3(BitConverter.ToSingle(packet, offset),
                    BitConverter.ToSingle(packet, offset + 4), BitConverter.ToSingle(packet, offset + 8));
                int owner = packet[offset + 12] - 1;
                int pending = packet[offset + 13] - 1;
                int dominant = packet[offset + 14] - 1;
                byte contested = packet[offset + 15];
                if (!(position.sqrMagnitude <= 1e10f) || owner > 1 || pending > 1 || dominant > 1 || contested > 1)
                    continue;

                SpawnPoint point = FindPoint(position);
                if (point == null || (sequences.TryGetValue(point, out uint last) &&
                    unchecked((int)(sequence - last)) <= 0))
                    continue;
                sequences[point] = sequence;
                matched = true;
                if (point.owner != owner)
                {
                    point.SetOwner(owner, true); // The setup path updates the flag without a local scoring event.
                    changed = true;
                }
                if (point is CapturePoint capture)
                {
                    capture.pendingOwner = pending;
                    capture.dominantTeam = dominant;
                    capture.isContested = contested != 0;
                    capture.control = packet[offset + 16] / 255f;
                }
            }
            if (matched)
                lastReceived = now;
            if (changed && MinimapUi.instance != null)
                MinimapUi.UpdateSpawnPointButtons();
            return matched;
        }

        private SpawnPoint FindPoint(Vector3 position)
        {
            SpawnPoint closest = null;
            float best = 0.25f;
            foreach (SpawnPoint point in manager.spawnPoints)
            {
                if (point == null)
                    continue;
                float distance = (point.transform.position - position).sqrMagnitude;
                if (distance < best)
                {
                    best = distance;
                    closest = point;
                }
            }
            return closest;
        }

        public void Clear()
        {
            manager = null;
            lastReceived = float.NegativeInfinity;
            sequences.Clear();
        }
    }
}
