using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

internal static class SnapshotTrack
{
    public const string Signature = "RAVENFIELD-BOT-TRACK-1";

    public static int Record(string[] args)
    {
        int port = 27021;
        int seconds = 20;
        int bots = RealBotSnapshot.MaxBots;
        if (args.Length < 2 || args.Length > 8 || args.Length % 2 != 0)
            return RecordUsage();
        for (int i = 2; i < args.Length; i += 2)
        {
            if (args[i] == "--port" && int.TryParse(args[i + 1], out port) && port >= 1 && port <= 65535)
                continue;
            if (args[i] == "--seconds" && int.TryParse(args[i + 1], out seconds) && seconds >= 1 && seconds <= 300)
                continue;
            if (args[i] == "--bots" && int.TryParse(args[i + 1], out bots) && bots >= 2 && bots <= RealBotSnapshot.MaxBots)
                continue;
            return RecordUsage();
        }

        try
        {
            string path = Path.GetFullPath(args[1]);
            if (File.Exists(path))
                throw new IOException($"Recording already exists: {path}");

            var packets = new List<string>();
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port)))
            {
                udp.Client.ReceiveTimeout = 250;
                var clock = Stopwatch.StartNew();
                var remote = new IPEndPoint(IPAddress.Any, 0);
                IPEndPoint sender = null;
                uint lastSequence = 0;
                long start = 0;
                long deadline = 120000;
                var datagrams = new BotSnapshotDatagrams();
                Console.WriteLine($"Listening on UDP {port}. Waiting for a full {bots}-Bot snapshot (up to 2 minutes).");
                while (clock.ElapsedMilliseconds < deadline)
                {
                    byte[] packet;
                    try
                    {
                        packet = udp.Receive(ref remote);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        continue;
                    }

                    long now = clock.ElapsedMilliseconds;
                    if (now >= deadline || (sender != null && !sender.Equals(remote)))
                        continue;
                    packet = datagrams.Accept(packet, remote);
                    if (packet == null || !RealBotSnapshot.TryRead(packet, out uint sequence, out int count))
                        continue;
                    if (sender == null)
                    {
                        if (count != bots)
                            continue;
                        sender = new IPEndPoint(remote.Address, remote.Port);
                        start = now;
                        deadline = start + seconds * 1000L;
                        Console.WriteLine($"Recording {seconds} seconds from {sender}. Leave this window open.");
                    }
                    else if (unchecked((int)(sequence - lastSequence)) <= 0)
                    {
                        continue;
                    }

                    lastSequence = sequence;
                    packets.Add(FormattableString.Invariant($"{now - start} {Convert.ToBase64String(packet)}"));
                }
            }

            if (packets.Count < 2)
                throw new IOException("No usable snapshot stream was received.");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(file))
            {
                writer.WriteLine(Signature);
                foreach (string packet in packets)
                    writer.WriteLine(packet);
            }
            Console.WriteLine($"Saved {packets.Count} snapshots to {path}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SocketException)
        {
            Console.Error.WriteLine($"Recording failed: {ex.Message}");
            return 1;
        }
    }

    public static int Replay(StreamReader source, IPAddress host, int port)
    {
        var frames = new List<(long Time, byte[] Packet)>();
        long previousTime = -1;
        uint previousSequence = 0;
        string line;
        while ((line = source.ReadLine()) != null)
        {
            string[] fields = line.Split(' ');
            if (fields.Length != 2 || !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out long time) ||
                time < previousTime || time > 300000)
                throw new FormatException($"Invalid snapshot timestamp at row {frames.Count + 1}.");
            byte[] packet = Convert.FromBase64String(fields[1]);
            if (!RealBotSnapshot.TryRead(packet, out uint sequence, out _) ||
                (frames.Count > 0 && unchecked((int)(sequence - previousSequence)) <= 0))
                throw new FormatException($"Invalid snapshot at row {frames.Count + 1}.");
            frames.Add((time, packet));
            previousTime = time;
            previousSequence = sequence;
        }

        if (frames.Count < 2)
            throw new FormatException("The recording needs at least two snapshots.");

        using (var udp = new UdpClient(AddressFamily.InterNetwork))
        {
            var destination = new IPEndPoint(host, port);
            Console.WriteLine($"Replaying {frames.Count} snapshots to {host}:{port}.");
            var clock = Stopwatch.StartNew();
            foreach (var frame in frames)
            {
                long wait = frame.Time - clock.ElapsedMilliseconds;
                if (wait > 0)
                    Thread.Sleep((int)wait);
                BotSnapshotDatagrams.Send(udp, destination, frame.Packet, frame.Packet.Length);
            }
            Console.WriteLine($"Replay finished after {clock.Elapsed.TotalSeconds:F1} seconds.");
        }
        return 0;
    }

    private static int RecordUsage()
    {
        Console.Error.WriteLine("Usage: BotTrack.exe --record <track.txt> [--bots 100] [--seconds 20] [--port 27021]");
        return 2;
    }
}
