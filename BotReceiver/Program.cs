using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--record")
            return SnapshotTrack.Record(args);
        if (args.Length > 0 && args[0] == "--replay")
            return Replay(args);

        int port = 27021;
        if (args.Length != 0 && (args.Length != 2 || args[0] != "--port" ||
            !int.TryParse(args[1], out port) || port < 1 || port > 65535))
        {
            Console.Error.WriteLine("Usage: BotReceiver.exe [--port 27021]");
            return 2;
        }

        try
        {
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port)))
            {
                Console.WriteLine($"Listening for real Ravenfield Bot telemetry on UDP {port}. Press Ctrl+C to stop.");
                var clock = Stopwatch.StartNew();
                var remote = new IPEndPoint(IPAddress.Any, 0);
                long nextPrint = 0;
                while (true)
                {
                    byte[] packet = udp.Receive(ref remote);
                    if (clock.ElapsedMilliseconds < nextPrint || !RealBotSample.TryParse(packet, out RealBotSample sample))
                        continue;

                    Console.WriteLine(FormattableString.Invariant(
                        $"{remote} seq={sample.Sequence} bot={sample.ActorId} pos=({sample.X:F2}, {sample.Y:F2}, {sample.Z:F2}) yaw={sample.Yaw:F1}"));
                    nextPrint = clock.ElapsedMilliseconds + 500;
                }
            }
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"UDP receiver error: {ex.Message}");
            return 1;
        }
    }

    private static int Replay(string[] args)
    {
        int port = 27021;
        if ((args.Length != 4 && args.Length != 6) || args[2] != "--host" ||
            !IPAddress.TryParse(args[3], out IPAddress host) || host.AddressFamily != AddressFamily.InterNetwork ||
            (args.Length == 6 && (args[4] != "--port" || !int.TryParse(args[5], out port) || port < 1 || port > 65535)))
        {
            Console.Error.WriteLine("Usage: BotReceiver.exe --replay <track.txt> --host <IPv4> [--port 27021]");
            return 2;
        }

        try
        {
            using (var source = File.OpenText(args[1]))
            {
                if (source.ReadLine() == SnapshotTrack.Signature)
                    return SnapshotTrack.Replay(source, host, port);
            }
            var track = new List<RealBotSample>();
            foreach (string line in File.ReadLines(args[1]))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (!RealBotSample.TryParse(Encoding.ASCII.GetBytes(line.Trim()), out RealBotSample sample) ||
                    (track.Count > 0 && (sample.ActorId != track[0].ActorId || sample.Sequence <= track[track.Count - 1].Sequence)))
                    throw new FormatException($"Invalid trajectory sample {track.Count + 1}.");
                track.Add(sample);
            }
            if (track.Count < 2)
                throw new FormatException("The trajectory needs at least two samples.");

            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                udp.Connect(host, port);
                Console.WriteLine($"Replaying Bot {track[0].ActorId} to {host}:{port}. Press Ctrl+C to stop.");
                var clock = Stopwatch.StartNew();
                uint start = track[0].Sequence;
                for (int i = 1; i < track.Count; i++)
                {
                    RealBotSample from = track[i - 1];
                    RealBotSample to = track[i];
                    for (uint sequence = from.Sequence; sequence < to.Sequence; sequence++)
                    {
                        float fraction = (float)(sequence - from.Sequence) / (to.Sequence - from.Sequence);
                        SendSample(udp, clock, start, sequence, from, to, fraction);
                    }
                }
                RealBotSample end = track[track.Count - 1];
                SendSample(udp, clock, start, end.Sequence, end, end, 0f);
                Console.WriteLine($"Replay finished after {clock.Elapsed.TotalSeconds:F1} seconds.");
            }
            return 0;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException || ex is SocketException)
        {
            Console.Error.WriteLine($"Replay failed: {ex.Message}");
            return 1;
        }
    }

    private static void SendSample(UdpClient udp, Stopwatch clock, uint start, uint sequence,
        RealBotSample from, RealBotSample to, float fraction)
    {
        long wait = (sequence - start) * 50L - clock.ElapsedMilliseconds;
        if (wait > 0)
            Thread.Sleep((int)wait);

        float x = from.X + (to.X - from.X) * fraction;
        float y = from.Y + (to.Y - from.Y) * fraction;
        float z = from.Z + (to.Z - from.Z) * fraction;
        float yawDelta = ((to.Yaw - from.Yaw + 540f) % 360f) - 180f;
        float yaw = from.Yaw + yawDelta * fraction;
        byte[] packet = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"RFR1 {sequence - start} {from.ActorId} {x:R} {y:R} {z:R} {yaw:R}"));
        udp.Send(packet, packet.Length);
    }
}
