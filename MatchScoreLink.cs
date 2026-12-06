using System;
using HarmonyLib;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class MatchScoreLink
    {
        internal const uint Magic = 0x31534652; // RFS1
        internal const int Bytes = 30;
        private static uint sendSequence;
        private uint sequence;
        private bool received;
        private GameModeBase mode;
        private static readonly AccessTools.FieldRef<BattleMode, int[]> Tickets =
            AccessTools.FieldRefAccess<BattleMode, int[]>("tickets");
        private static readonly AccessTools.FieldRef<BattleMode, int[]> Battalions =
            AccessTools.FieldRefAccess<BattleMode, int[]>("remainingBattalions");
        private static readonly AccessTools.FieldRef<BattleMode, int[]> OwnedFlags =
            AccessTools.FieldRefAccess<BattleMode, int[]>("ownedFlags");
        private static readonly AccessTools.FieldRef<PointMatch, int> BlueScore =
            AccessTools.FieldRefAccess<PointMatch, int>("blueScore");
        private static readonly AccessTools.FieldRef<PointMatch, int> RedScore =
            AccessTools.FieldRefAccess<PointMatch, int>("redScore");
        private static readonly AccessTools.FieldRef<PointMatch, int> BlueFlags =
            AccessTools.FieldRefAccess<PointMatch, int>("blueFlags");
        private static readonly AccessTools.FieldRef<PointMatch, int> RedFlags =
            AccessTools.FieldRefAccess<PointMatch, int>("redFlags");
        private static readonly AccessTools.FieldRef<PointMatch, bool> PointMatchOver =
            AccessTools.FieldRefAccess<PointMatch, bool>("gameOver");
        private static readonly Action<PointMatch> UpdatePoints =
            AccessTools.MethodDelegate<Action<PointMatch>>(AccessTools.DeclaredMethod(typeof(PointMatch), "UpdateUi"));
        private static readonly Action<BattleMode, int> UpdatePanels =
            AccessTools.MethodDelegate<Action<BattleMode, int>>(AccessTools.DeclaredMethod(typeof(BattleMode), "UpdateInfantryPanels"));
        private static readonly Action<BattleMode, int> UpdateTickets =
            AccessTools.MethodDelegate<Action<BattleMode, int>>(AccessTools.DeclaredMethod(typeof(BattleMode), "UpdateTicketLabel"));

        internal static bool ApplyingVictory { get; private set; }
        internal static bool Supported => GameModeBase.activeGameMode is BattleMode || GameModeBase.activeGameMode is PointMatch ||
            AdvancedMatchScore.Supports(GameModeBase.activeGameMode);

        internal static void Send(Action<byte[], int> send)
        {
            var data = new byte[Bytes];
            if (GameModeBase.activeGameMode is BattleMode battle)
            {
                var tickets = Tickets(battle);
                var battalions = Battalions(battle);
                var flags = OwnedFlags(battle);
                if (tickets?.Length != 2 || battalions?.Length != 2 || flags?.Length != 2)
                    return;
                data[8] = 1;
                Write(data, 10, tickets[0]); Write(data, 14, tickets[1]);
                Write(data, 18, battalions[0]); Write(data, 22, battalions[1]);
                Write(data, 26, flags[0] | (flags[1] << 16));
            }
            else if (GameModeBase.activeGameMode is PointMatch point)
            {
                data[8] = 2;
                Write(data, 10, BlueScore(point)); Write(data, 14, RedScore(point));
                Write(data, 18, BlueFlags(point)); Write(data, 22, RedFlags(point));
            }
            else
            {
                AdvancedMatchScore.Send(send, ++sendSequence);
                return;
            }
            Write(data, 0, unchecked((int)Magic));
            Write(data, 4, unchecked((int)++sendSequence));
            int winner = VictoryUi.instance != null && VictoryUi.GameHasEnded() ? GameManager.gameResult.winningTeam : -1;
            data[9] = (byte)(winner == 0 || winner == 1 ? winner + 1 : 0);
            send(data, data.Length);
        }

        internal void Receive(byte[] data)
        {
            var current = GameModeBase.activeGameMode;
            uint next = BitConverter.ToUInt32(data, 4);
            if (current == mode && received && unchecked((int)(next - sequence)) <= 0)
                return;
            if (BitConverter.ToUInt32(data, 0) == AdvancedMatchScore.Magic)
            {
                if (AdvancedMatchScore.Apply(current, data))
                    Accept(current, next, data[9]);
                return;
            }
            int a = BitConverter.ToInt32(data, 10), b = BitConverter.ToInt32(data, 14);
            int c = BitConverter.ToInt32(data, 18), d = BitConverter.ToInt32(data, 22);
            if (data[8] == 1 && current is BattleMode battle)
            {
                var tickets = Tickets(battle);
                var battalions = Battalions(battle);
                var flags = OwnedFlags(battle);
                if (tickets?.Length != 2 || battalions?.Length != 2 || flags?.Length != 2 ||
                    c < 0 || c > 3 || d < 0 || d > 3)
                    return;
                if (battalions[0] != c || battalions[1] != d || !received || mode != current)
                {
                    battalions[0] = c; battalions[1] = d;
                    UpdatePanels(battle, 0); UpdatePanels(battle, 1);
                }
                tickets[0] = a; tickets[1] = b;
                if (c > 0)
                    UpdateTickets(battle, 0);
                if (d > 0)
                    UpdateTickets(battle, 1);
                uint packedFlags = BitConverter.ToUInt32(data, 26);
                flags[0] = (int)(packedFlags & 0xffff); flags[1] = (int)(packedFlags >> 16);
                battle.blueFlagLabel.text = flags[0].ToString();
                battle.redFlagLabel.text = flags[1].ToString();
            }
            else if (data[8] == 2 && current is PointMatch point)
            {
                BlueScore(point) = a; RedScore(point) = b;
                BlueFlags(point) = c; RedFlags(point) = d;
                UpdatePoints(point);
            }
            else
                return;
            Accept(current, next, data[9]);
        }

        private void Accept(GameModeBase current, uint next, byte winner)
        {
            mode = current;
            received = true;
            sequence = next;
            if (winner >= 1 && winner <= 2 && VictoryUi.instance != null && !VictoryUi.GameHasEnded())
            {
                ApplyingVictory = true;
                try
                {
                    if (current is PointMatch match)
                        PointMatchOver(match) = true;
                    current.Win(winner - 1);
                }
                finally { ApplyingVictory = false; }
            }
        }

        internal void Clear()
        {
            mode = null;
            received = false;
        }

        private static void Write(byte[] data, int offset, int value) =>
            Buffer.BlockCopy(BitConverter.GetBytes(value), 0, data, offset, 4);
    }
}
