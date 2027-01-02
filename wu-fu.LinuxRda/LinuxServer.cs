using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using WuFu.Native;

namespace WuFu.Linux;

internal sealed class LinuxServer(LinuxKeys keys, LinuxWorker worker)
{
    private readonly SemaphoreSlim slots = new(8);
    internal async Task Listen(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var connection = await listener.AcceptTcpClientAsync(ct);
            if (!keys.Allows(connection.Client.RemoteEndPoint) || !slots.Wait(0)) { connection.Dispose(); continue; }
            _ = Serve(connection, ct);
        }
    }

    private async Task Serve(TcpClient client, CancellationToken stopping)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var connection = client;
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(15));
            var ct = lifetime.Token;
            var (snapshot, server) = keys.Snapshot();
            using var certificate = server;
            using var tls = new SslStream(client.GetStream(), false,
                (_, cert, _, _) => Protocol.Matches(cert, snapshot.Owner, Protocol.Client) ||
                    snapshot.PendingOwner is { } pending && Protocol.Matches(cert, pending, Protocol.Client));
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate, ClientCertificateRequired = true,
                EnabledSslProtocols = Protocol.Tls, AllowRenegotiation = false, AllowTlsResume = false
            }, ct);
            if (!tls.IsMutuallyAuthenticated) return;
            var request = await Protocol.Read(tls, LinuxWire.Default.LinuxRequest, 128 * 1024, ct);
            // A proposed key can prove possession, but cannot query or run work.
            var clientPin = Protocol.Pin(tls.RemoteCertificate!);
            if (clientPin != snapshot.Owner && request.Action != "activate-rotation") return;
            lifetime.CancelAfter(TimeSpan.FromMinutes(request.Action is "apt-configure" or "apt-repair-initrd" ? 105 : 12));
            LinuxResponse response;
            try { response = await worker.Handle(request, ct, keys, snapshot, clientPin, tls); }
            catch (Exception ex)
            {
                response = new(Build.FileVersion, Guid.Empty, Error: LinuxWorker.Error(ex), Operation: request.Operation);
            }
            lifetime.CancelAfter(TimeSpan.FromSeconds(30));
            try { await Protocol.Send(tls, response, LinuxWire.Default.LinuxResponse, ct); }
            finally
            {
                if (request.Action == "upgrade-rda" && response.Upgrading)
                    _ = Task.Run(worker.ApplyUpgrade);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or
            System.Security.Authentication.AuthenticationException or System.Text.Json.JsonException or
            InvalidDataException or SocketException) { }
        finally { slots.Release(); }
    }
}
