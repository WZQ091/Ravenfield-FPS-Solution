using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ravenfield.BotDiagnostics
{
    internal sealed class LobbyTransport : IDisposable
    {
        private const int MaxBytes = 1024 * 1024;
        private readonly IPAddress peer;
        private readonly int port;
        private readonly ConcurrentQueue<Incoming> incoming = new ConcurrentQueue<Incoming>();
        private readonly TcpListener listener;
        private int readers;
        private volatile bool disposed;

        public LobbyTransport(IPAddress peer, int port, bool server)
        {
            this.peer = peer;
            this.port = port;
            if (!server)
                return;
            listener = new TcpListener(IPAddress.Any, port);
            listener.Start(8);
        }

        public void Update(Func<string, string> handle)
        {
            if (listener != null)
            {
                for (int budget = 8; budget > 0 && listener.Pending(); --budget)
                {
                    TcpClient connection = listener.AcceptTcpClient();
                    if (!((IPEndPoint)connection.Client.RemoteEndPoint).Address.Equals(peer) ||
                        Volatile.Read(ref readers) >= 8)
                    {
                        connection.Dispose();
                        continue;
                    }
                    Interlocked.Increment(ref readers);
                    Task.Run(() => ReadRequest(connection));
                }
            }
            while (incoming.TryDequeue(out Incoming request))
            {
                if (!request.Reply.Task.IsCompleted)
                    request.Reply.TrySetResult(handle(request.Body));
            }
        }

        private void ReadRequest(TcpClient connection)
        {
            try
            {
                using (connection)
                {
                    connection.ReceiveTimeout = connection.SendTimeout = 2500;
                    NetworkStream stream = connection.GetStream();
                    var request = new Incoming { Body = Read(stream) };
                    if (disposed)
                        return;
                    incoming.Enqueue(request);
                    if (request.Reply.Task.Wait(5000))
                        Write(stream, request.Reply.Task.Result);
                    else
                        request.Reply.TrySetCanceled();
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            finally { Interlocked.Decrement(ref readers); }
        }

        public Task<string> Request(string body, bool probe = false) => Task.Run(() =>
        {
            using (var connection = new TcpClient(AddressFamily.InterNetwork))
            {
                if (!connection.ConnectAsync(peer, port).Wait(probe ? 750 : 2000))
                    throw new IOException("Server connection timed out.");
                connection.ReceiveTimeout = probe ? 1500 : 7000;
                connection.SendTimeout = 2500;
                NetworkStream stream = connection.GetStream();
                Write(stream, body);
                return Read(stream);
            }
        });

        private static string Read(Stream stream)
        {
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                int length = reader.ReadInt32();
                if (length <= 0 || length > MaxBytes)
                    throw new IOException("Invalid lobby message size.");
                byte[] bytes = reader.ReadBytes(length);
                if (bytes.Length != length)
                    throw new EndOfStreamException();
                return Encoding.UTF8.GetString(bytes);
            }
        }

        private static void Write(Stream stream, string body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            if (bytes.Length <= 0 || bytes.Length > MaxBytes)
                throw new IOException("Lobby message exceeds the transfer limit.");
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(bytes.Length);
                writer.Write(bytes);
            }
        }

        public void Dispose()
        {
            disposed = true;
            listener?.Stop();
            while (incoming.TryDequeue(out Incoming request))
                request.Reply.TrySetResult("{\"status\":\"error\",\"detail\":\"Server closed.\"}");
        }

        private sealed class Incoming
        {
            public string Body;
            public readonly TaskCompletionSource<string> Reply = new TaskCompletionSource<string>();
        }
    }
}
