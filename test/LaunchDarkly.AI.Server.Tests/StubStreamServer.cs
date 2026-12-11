// Used only by the real-client tests, which do not run on .NET Framework (see EnvironmentIdTests).
#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LaunchDarkly.AI.Server.Tests
{
    /// <summary>
    /// A minimal local LaunchDarkly service for a real client: the streaming endpoint answers with
    /// one <c>put</c> event holding <paramref name="flagsJson"/> (and an <c>x-ld-envid</c> header
    /// when an environment ID is given) and stays open; every other request gets 202. Built on a
    /// raw socket so it needs no URL reservation on any platform.
    /// </summary>
    internal sealed class StubStreamServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _flagsJson;
        private readonly string? _environmentId;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly List<TcpClient> _connections = new List<TcpClient>();

        internal StubStreamServer(string flagsJson, string? environmentId)
        {
            _flagsJson = flagsJson;
            _environmentId = environmentId;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Uri = new Uri("http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port);
            _ = AcceptLoopAsync();
        }

        internal Uri Uri { get; }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_connections)
            {
                foreach (var connection in _connections)
                {
                    connection.Dispose();
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                lock (_connections)
                {
                    _connections.Add(connection);
                }

                _ = ServeAsync(connection);
            }
        }

        private async Task ServeAsync(TcpClient connection)
        {
            try
            {
                var stream = connection.GetStream();
                var (path, contentLength) = await ReadRequestHeadAsync(stream).ConfigureAwait(false);
                if (contentLength > 0)
                {
                    var body = new byte[contentLength];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = await stream.ReadAsync(body, read, contentLength - read).ConfigureAwait(false);
                        if (n == 0)
                        {
                            break;
                        }

                        read += n;
                    }
                }

                if (path.StartsWith("/all", StringComparison.Ordinal))
                {
                    var head = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\n");
                    if (_environmentId != null)
                    {
                        head.Append("x-ld-envid: ").Append(_environmentId).Append("\r\n");
                    }

                    head.Append("\r\n");
                    head.Append("event: put\ndata: {\"path\":\"/\",\"data\":{\"flags\":").Append(_flagsJson).Append(",\"segments\":{}}}\n\n");
                    var bytes = Encoding.UTF8.GetBytes(head.ToString());
                    await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                    return; // the stream stays open until the server is disposed
                }

                var accepted = Encoding.ASCII.GetBytes("HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(accepted, 0, accepted.Length).ConfigureAwait(false);
                connection.Dispose();
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException)
            {
                connection.Dispose();
            }
        }

        private static async Task<(string Path, int ContentLength)> ReadRequestHeadAsync(Stream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0)
                {
                    break;
                }

                head.Append((char)one[0]);
            }

            var lines = head.ToString().Split(new[] { "\r\n" }, StringSplitOptions.None);
            var requestLine = lines[0].Split(' ');
            var path = requestLine.Length > 1 ? requestLine[1] : "";
            var contentLength = 0;
            foreach (var line in lines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line.Substring("Content-Length:".Length).Trim(), out contentLength);
                }
            }

            return (path, contentLength);
        }
    }
}
#endif
