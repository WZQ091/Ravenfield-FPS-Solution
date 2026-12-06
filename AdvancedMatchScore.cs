using System;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace Ravenfield.BotDiagnostics
{
    internal static class AdvancedMatchScore
    {
        internal const uint Magic = 0x32534652; // RFS2
        internal const int MaxBytes = 1024;
        private static readonly AccessTools.FieldRef<DominationMode, int[]> Battalions = Field<DominationMode, int[]>("remainingBattalions");
        private static readonly AccessTools.FieldRef<DominationMode, float[]> Ratios = Field<DominationMode, float[]>("dominationRatio");
        private static readonly AccessTools.FieldRef<DominationMode, DominationMode.FlagSet> Flags = Field<DominationMode, DominationMode.FlagSet>("activeFlagSet");
        private static readonly AccessTools.FieldRef<DominationMode, bool> Running = Field<DominationMode, bool>("runDomination");
        private static readonly AccessTools.FieldRef<DominationMode, TimedAction> RoundTimer = Field<DominationMode, TimedAction>("startDominationAction");
        private static readonly Action<DominationMode, DominationMode.FlagSet> SetFlags =
            AccessTools.MethodDelegate<Action<DominationMode, DominationMode.FlagSet>>(
                AccessTools.DeclaredMethod(typeof(DominationMode), "SetActiveFlagSet"));
        private static readonly Action<DominationMode> DrawBattalions =
            AccessTools.MethodDelegate<Action<DominationMode>>(AccessTools.DeclaredMethod(typeof(DominationMode), "UpdateBattalionsUI"));

        internal static bool Supports(GameModeBase mode) => mode is DominationMode;

        internal static void Send(Action<byte[], int> send, uint sequence)
        {
            GameModeBase current = GameModeBase.activeGameMode;
            var points = ActorManager.instance?.spawnPoints;
            if (!(current is DominationMode domination) || points == null)
                return;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Magic);
                writer.Write(sequence);
                writer.Write((byte)3);
                int winner = VictoryUi.instance != null && VictoryUi.GameHasEnded() ? GameManager.gameResult.winningTeam : -1;
                writer.Write((byte)(winner == 0 || winner == 1 ? winner + 1 : 0));
                var flags = Flags(domination).flags;
                if (flags == null || flags.Length > 128)
                    return;
                writer.Write(Battalions(domination)[0]); writer.Write(Battalions(domination)[1]);
                writer.Write(Ratios(domination)[0]); writer.Write(Ratios(domination)[1]);
                writer.Write(Running(domination));
                writer.Write(Mathf.Max(0f, RoundTimer(domination).Remaining()));
                writer.Write((byte)flags.Length);
                foreach (CapturePoint flag in flags)
                    writer.Write(Array.IndexOf(points, flag));
                WriteText(writer, domination.infoText);
                if (stream.Length <= MaxBytes)
                    send(stream.GetBuffer(), (int)stream.Length);
            }
        }

        internal static bool Apply(GameModeBase current, byte[] data)
        {
            SpawnPoint[] points = ActorManager.instance?.spawnPoints;
            if (points == null || data.Length < 11 || data.Length > MaxBytes)
                return false;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(data, 10, data.Length - 10)))
                {
                    if (data[8] == 3 && current is DominationMode domination)
                        return ApplyDomination(domination, points, reader);
                    return false;
                }
            }
            catch (IOException) { return false; }
            catch (FormatException) { return false; }
        }

        private static bool ApplyDomination(DominationMode mode, SpawnPoint[] points, BinaryReader reader)
        {
            int blue = reader.ReadInt32(), red = reader.ReadInt32();
            float blueRatio = reader.ReadSingle(), redRatio = reader.ReadSingle();
            bool running = reader.ReadBoolean();
            float remaining = reader.ReadSingle();
            int count = reader.ReadByte();
            if (!ValidCount(blue) || !ValidCount(red) || !ValidRatio(blueRatio) ||
                !ValidRatio(redRatio) || !ValidTimer(remaining) || count > 128)
                return false;
            var flags = new CapturePoint[count];
            for (int i = 0; i < flags.Length; i++)
                if (!(At(points, reader.ReadInt32()) is CapturePoint flag))
                    return false;
                else
                    flags[i] = flag;
            bool visible = reader.ReadBoolean();
            string info = reader.ReadString();
            var active = Flags(mode).flags;
            bool sameFlags = active != null && active.Length == flags.Length;
            for (int i = 0; sameFlags && i < flags.Length; i++)
                sameFlags = active[i] == flags[i];
            if (!sameFlags)
                SetFlags(mode, new DominationMode.FlagSet(flags));
            if (Battalions(mode)[0] != blue || Battalions(mode)[1] != red)
            {
                Battalions(mode)[0] = blue; Battalions(mode)[1] = red;
                DrawBattalions(mode);
            }
            Ratios(mode)[0] = blueRatio; Ratios(mode)[1] = redRatio;
            Running(mode) = running;
            UpdateTimer(ref RoundTimer(mode), remaining);
            SetText(mode.infoText, visible, info);
            return true;
        }

        private static AccessTools.FieldRef<T, TValue> Field<T, TValue>(string name) where T : class =>
            AccessTools.FieldRefAccess<T, TValue>(name);
        private static SpawnPoint At(SpawnPoint[] points, int index) => index >= 0 && index < points.Length ? points[index] : null;
        private static bool ValidRatio(float value) => value >= 0f && value <= 1f;
        private static bool ValidTimer(float value) => value >= 0f && value <= 3600f;
        private static bool ValidCount(int value) => value >= 0 && value <= 1000000;
        private static void UpdateTimer(ref TimedAction timer, float remaining)
        {
            if (remaining <= 0f)
                timer.Stop();
            else if (Mathf.Abs(timer.Remaining() - remaining) > 0.15f)
                timer.StartLifetime(remaining);
        }
        private static void WriteText(BinaryWriter writer, UnityEngine.UI.Text label)
        {
            writer.Write(label.gameObject.activeSelf);
            string text = label.text ?? "";
            writer.Write(text.Length <= 100 ? text : text.Substring(0, 100));
        }
        private static void SetText(UnityEngine.UI.Text label, bool visible, string text)
        {
            label.text = text;
            label.gameObject.SetActive(visible);
        }
    }
}
