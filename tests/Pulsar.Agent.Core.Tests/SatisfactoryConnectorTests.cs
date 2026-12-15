using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Pulsar.Agent.Core.Processes;
using Pulsar.Agent.Core.Servers;
using Pulsar.Manifests;

namespace Pulsar.Agent.Core.Tests;

/// <summary>
/// The connector of Satisfactory's API (Pulsar 1.2.0) against a local TLS server with a certificate it made for itself, as
/// the game's is: the password goes only to the server's own game (docs/architecture/08, T18), never through a redirect
/// or a proxy.
/// </summary>
public sealed class SatisfactoryConnectorTests
{
    private static readonly ProcessIdentity s_owner = ProcessIdentity.Account("pulsar-abcd2345");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnotherAccountListeningOnThePortGetsNothing()
    {
        await using var game = new FakeTlsApi();
        var connector = new SatisfactoryApiConnector { Peers = new FakePeers { Owner = ProcessIdentity.Account("pulsar-other") } };

        var error = await Assert.ThrowsAsync<RconException>(() => connector.ConnectAsync(game.Endpoint("secret"), s_owner, Ct));

        Assert.True(error.NotTheGame);
        await Task.Delay(200, Ct);
        Assert.Empty(game.Requests);
        Assert.Equal(0, game.Handshakes);
    }

    [Fact]
    public async Task TheServersOwnGameIsLoggedIntoOverItsOwnCertificate()
    {
        await using var game = new FakeTlsApi();
        var connector = new SatisfactoryApiConnector { Peers = new FakePeers { Owner = s_owner } };

        await using var session = await connector.ConnectAsync(game.Endpoint("secret"), s_owner, Ct);

        Assert.Contains(game.Requests, r => r.Contains("\"PasswordLogin\"", StringComparison.Ordinal) && r.Contains("\"secret\"", StringComparison.Ordinal));
        Assert.All(game.Requests, r => Assert.StartsWith("POST /api/v1 HTTP/1.1", r, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARedirectIsNotFollowed()
    {
        await using var game = new FakeTlsApi { Redirect = "https://example.com/api/v1" };
        var connector = new SatisfactoryApiConnector { Peers = new FakePeers { Owner = s_owner } };

        await Assert.ThrowsAnyAsync<Exception>(() => connector.ConnectAsync(game.Endpoint("secret"), s_owner, Ct));

        Assert.Single(game.Requests); // the login, answered with a redirect that was not taken
    }

    /// <summary>A one-connection-at-a-time HTTPS server answering the API's login.</summary>
    private sealed class FakeTlsApi : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private int _handshakes;

        public FakeTlsApi()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=FactoryServer", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public string? Redirect { get; init; }

        public List<string> Requests { get; } = [];

        public int Handshakes => Volatile.Read(ref _handshakes);

        public RconEndpoint Endpoint(string password) =>
            new(RconProtocol.Satisfactory, "127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, password);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // stopped
            }

            _certificate.Dispose();
            _stop.Dispose();
        }

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(_certificate);
                    Interlocked.Increment(ref _handshakes);
                    while (await ReadRequestAsync(tls) is { } request)
                    {
                        lock (Requests)
                        {
                            Requests.Add(request);
                        }

                        var answer = Redirect is { } location
                            ? $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\n\r\n"
                            : "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 49\r\n\r\n"
                              + "{\"data\":{\"authenticationToken\":\"admin-token-01\"}}";
                        await tls.WriteAsync(Encoding.ASCII.GetBytes(answer), _stop.Token);
                        await tls.FlushAsync(_stop.Token);
                    }
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
                {
                    // the client went away, or refused the handshake
                }
            }
        }

        private async Task<string?> ReadRequestAsync(Stream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0)
                {
                    return null;
                }

                head.Append((char)one[0]);
            }

            var length = head.ToString().Split("\r\n").Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                .Select(p => int.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, _stop.Token);
            return head + Encoding.UTF8.GetString(body);
        }
    }
}
