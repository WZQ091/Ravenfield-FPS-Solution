using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

internal static class Program
{
    private const int BotsPerPacket = 64;
    private const int IntervalMs = 50;
    private const uint PacketMagic = 0x31534652; // RFS1
    private const string Usage = "BotSender.exe --host <receiver IPv4> [--port 27021] [--bots 1]";
    private static volatile bool running = true;

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        IPAddress host = null;
        int port = 27021;
        int bots = 1;
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 == args.Length)
                return InvalidArguments();

            string value = args[i + 1];
            switch (args[i])
            {
                case "--host":
                    if (!IPAddress.TryParse(value, out host) || host.AddressFamily != AddressFamily.InterNetwork)
                        return InvalidArguments();
                    break;
                case "--port":
                    if (!int.TryParse(value, out port) || port < 1 || port > 65535)
                        return InvalidArguments();
                    break;
                case "--bots":
                    if (!int.TryParse(value, out bots) || bots < 1 || bots > 1000)
                        return InvalidArguments();
                    break;
                default:
                    return InvalidArguments();
            }
        }

        if (host == null)
            return InvalidArguments();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            running = false;
        };

        try
        {
            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            using (var packet = new MemoryStream(16 + BotsPerPacket * 20))
            using (var writer = new BinaryWriter(packet))
            {
                udp.Connect(host, port);
                Console.WriteLine($"Sending {bots} simulated Bot(s) to {host}:{port} at 20 Hz. Press Ctrl+C to stop.");
                var clock = Stopwatch.StartNew();
                uint sequence = 0;
                long nextTick = 0;
                while (running)
                {
                    double seconds = clock.Elapsed.TotalSeconds;
                    for (int start = 0; start < bots; start += BotsPerPacket)
                    {
                        int count = Math.Min(BotsPerPacket, bots - start);
                        packet.SetLength(0);
                        writer.Write(PacketMagic);
                        writer.Write(sequence);
                        writer.Write((ushort)bots);
                        writer.Write((ushort)start);
                        writer.Write((ushort)count);
                        for (int id = start; id < start + count; id++)
                        {
                            double angle = seconds * 0.45 + id * 0.4;
                            double radius = 3 + id % 8;
                            writer.Write(id);
                            writer.Write((float)(Math.Sin(angle) * radius));
                            writer.Write(0f);
                            writer.Write((float)(Math.Cos(angle) * radius));
                            writer.Write((float)((angle * 180 / Math.PI + 90) % 360));
                        }
                        udp.Send(packet.GetBuffer(), (int)packet.Length);
                    }

                    sequence++;
                    long now = clock.ElapsedMilliseconds;
                    nextTick += IntervalMs;
                    if (nextTick <= now)
                        nextTick = now + IntervalMs;
                    Thread.Sleep((int)(nextTick - now));
                }
            }
            return 0;
        }
        catch (SocketException ex)
        {
            Console.Error.WriteLine($"Could not send UDP Bot state: {ex.Message}");
            return 1;
        }
    }

    private static int InvalidArguments()
    {
        Console.Error.WriteLine(Usage);
        Console.Error.WriteLine("--bots must be between 1 and 1000.");
        return 2;
    }
}
