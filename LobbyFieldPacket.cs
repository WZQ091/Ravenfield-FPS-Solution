using System;
using System.Collections.Generic;
using System.IO;

namespace Ravenfield.BotDiagnostics
{
    internal static class LobbyFieldPacket
    {
        private const int MaxFields = 4096;

        public static string Encode(IReadOnlyList<string[]> fields)
        {
            if (fields.Count > MaxFields)
                throw new InvalidDataException($"Too many game mode fields ({fields.Count}).");
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(fields.Count);
                foreach (string[] field in fields)
                {
                    writer.Write(field[0]);
                    writer.Write(field[1]);
                    writer.Write(field[2] ?? "");
                }
                return Convert.ToBase64String(buffer.ToArray());
            }
        }

        public static string[][] Decode(string encoded)
        {
            if (string.IsNullOrEmpty(encoded))
                throw new InvalidDataException("Game mode settings packet is missing. Both PCs need the same plugin version.");
            using (var buffer = new MemoryStream(Convert.FromBase64String(encoded)))
            using (var reader = new BinaryReader(buffer))
            {
                int count = reader.ReadInt32();
                if (count < 0 || count > MaxFields)
                    throw new InvalidDataException($"Invalid game mode field count ({count}).");
                var fields = new string[count][];
                for (int i = 0; i < count; ++i)
                    fields[i] = new[] { reader.ReadString(), reader.ReadString(), reader.ReadString() };
                if (buffer.Position != buffer.Length)
                    throw new InvalidDataException("Unexpected data after game mode settings.");
                return fields;
            }
        }
    }
}
