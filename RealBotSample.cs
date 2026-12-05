using System.Globalization;
using System.Text;

internal struct RealBotSample
{
    public uint Sequence;
    public int ActorId;
    public float X;
    public float Y;
    public float Z;
    public float Yaw;

    public static bool TryParse(byte[] packet, out RealBotSample sample)
    {
        sample = default;
        if (packet.Length > 192)
            return false;

        string[] fields = Encoding.ASCII.GetString(packet).Split(' ');
        return fields.Length == 7 && fields[0] == "RFR1" &&
            uint.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out sample.Sequence) &&
            int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out sample.ActorId) &&
            ReadFloat(fields[3], out sample.X) && ReadFloat(fields[4], out sample.Y) &&
            ReadFloat(fields[5], out sample.Z) && ReadFloat(fields[6], out sample.Yaw);
    }

    private static bool ReadFloat(string text, out float value)
    {
        return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
