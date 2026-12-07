using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Hadramout.Infrastructure;
using Xunit;

namespace Hadramout.Core.Tests;

public sealed class PppoePinnedLoopbackProbeTests
{
    [Theory]
    [InlineData("6.49.23", RouterOsFamily.V6)]
    [InlineData("7.20.1", RouterOsFamily.V7)]
    [InlineData("8.0.1", RouterOsFamily.Unsupported)]
    [InlineData("reject-login", RouterOsFamily.Unsupported)]
    [InlineData("challenge-login", RouterOsFamily.Unsupported)]
    [InlineData("wrong-pin", RouterOsFamily.Unsupported)]
    [InlineData("login-eof", RouterOsFamily.Unsupported)]
    [InlineData("read-eof", RouterOsFamily.Unsupported)]
    [InlineData("partial-read-eof", RouterOsFamily.Unsupported)]
    [InlineData("cancel-read", RouterOsFamily.Unsupported)]
    [InlineData("read-timeout", RouterOsFamily.Unsupported)]
    public async Task OnlyPinnedAuthenticatedPeerReceivesOneRead(string scenario, RouterOsFamily family)
    {
        using var certificates = new ProbeCertificates();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var credential = Credential();
        string pin = Convert.ToHexString(SHA256.HashData(certificates.Leaf.RawData));
        if (scenario == "wrong-pin") pin = (pin[0] == 'A' ? "B" : "A") + pin[1..];
        var target = new RouterTarget(Guid.NewGuid(), "127.0.0.1", port, "router.test",
            pin, certificates.Root.RawData);
        using var serverTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = serverTimeout.Token;
        using var callerCancellation = new CancellationTokenSource();
        var server = Serve();
        try
        {
            Task<RouterOsFamily> Read() => PppoePinnedLoopbackProbe.ReadSupportedFamilyAsync(
                target, credential, TimeSpan.FromSeconds(scenario == "read-timeout" ? 5 : 15),
                callerCancellation.Token);
            if (scenario is "reject-login" or "challenge-login" or "wrong-pin")
                await Assert.ThrowsAsync<AuthenticationException>(Read);
            else if (scenario is "login-eof" or "read-eof" or "partial-read-eof")
                await Assert.ThrowsAnyAsync<IOException>(Read);
            else if (scenario == "cancel-read")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(Read);
            else if (scenario == "read-timeout")
            {
                var failure = await Assert.ThrowsAsync<TimeoutException>(Read);
                Assert.Contains("PPPoE laboratory", failure.Message);
            }
            else if (family == RouterOsFamily.Unsupported)
                await Assert.ThrowsAsync<NotSupportedException>(Read);
            else
                Assert.Equal(family, await Read());
        }
        finally { await server; }
        Assert.False(listener.Pending());

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            using var stream = new SslStream(client.GetStream());
            try
            {
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificates.Leaf,
                    EnabledSslProtocols = SslProtocols.Tls12
                }, token);
            }
            catch (Exception ex) when (scenario == "wrong-pin" && ex is AuthenticationException or IOException)
            {
                return;
            }
            if (scenario != "wrong-pin")
            {
                Assert.Equal(new[] { "/login", "=name=synthetic-user", "=password=synthetic-password" },
                    await ReadSentence(stream, token));
                if (scenario == "reject-login") await Reply(stream, token, "!trap");
                else if (scenario == "challenge-login") await Reply(stream, token, "!done", "=ret=synthetic");
                else if (scenario == "login-eof") await stream.ShutdownAsync();
                else
                {
                    await Reply(stream, token, "!done");
                    Assert.Equal(new[] { "/system/resource/print", "=.proplist=version" },
                        await ReadSentence(stream, token));
                    switch (scenario)
                    {
                        case "read-eof":
                            await stream.ShutdownAsync();
                            break;
                        case "partial-read-eof":
                            await Reply(stream, token, "!re", "=version=6.49.23");
                            await stream.ShutdownAsync();
                            break;
                        case "cancel-read":
                            callerCancellation.Cancel();
                            break;
                        case "read-timeout":
                            // Keep the peer open without replying; the client's deadline
                            // must close it rather than retry or report a family.
                            break;
                        default:
                            await Reply(stream, token, "!re", "=version=" + scenario);
                            await Reply(stream, token, "!done");
                            break;
                    }
                }
            }
            Assert.Equal(0, await stream.ReadAsync(new byte[1], token));
        }
    }

    [Theory]
    [InlineData("192.0.2.1")]
    [InlineData("localhost")]
    [InlineData("::1")]
    public async Task NoOtherAddressFormIsAllowed(string host)
    {
        using var credential = Credential();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PppoePinnedLoopbackProbe.ReadSupportedFamilyAsync(
            new(Guid.NewGuid(), host, 8729, "router.test", new string('A', 64), []),
            credential, TimeSpan.FromSeconds(1)));
    }

    private static RouterCredentialLease Credential() =>
        new("synthetic-user"u8.ToArray(), "synthetic-password"u8.ToArray());

    private static async Task<string[]> ReadSentence(Stream stream, CancellationToken token) =>
        (await RouterOsWireCodec.ReadSentenceAsync(stream, token)).Select(x => Encoding.UTF8.GetString(x)).ToArray();

    private static Task Reply(Stream stream, CancellationToken token, params string[] words) =>
        RouterOsWireCodec.WriteSentenceAsync(stream,
            words.Select(x => (ReadOnlyMemory<byte>)Encoding.UTF8.GetBytes(x)).ToArray(), token).AsTask();

    private sealed class ProbeCertificates : IDisposable
    {
        private readonly RSA rootKey = RSA.Create(2048);
        private readonly RSA leafKey = RSA.Create(2048);
        internal X509Certificate2 Root { get; }
        internal X509Certificate2 Leaf { get; }

        internal ProbeCertificates()
        {
            var now = DateTimeOffset.UtcNow;
            var ca = new CertificateRequest("CN=PPPoE probe " + Guid.NewGuid(), rootKey,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            ca.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(ca.PublicKey, false));
            Root = ca.CreateSelfSigned(now.AddDays(-2), now.AddDays(2));
            var request = new CertificateRequest("CN=router.test", leafKey,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            var name = new SubjectAlternativeNameBuilder();
            name.AddDnsName("router.test");
            request.CertificateExtensions.Add(name.Build());
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                Root, includeKeyIdentifier: true, includeIssuerAndSerial: true));
            using var leaf = request.Create(Root, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
            using var withKey = leaf.CopyWithPrivateKey(leafKey);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var bytes = withKey.Export(X509ContentType.Pkcs12, password);
            try
            {
                Leaf = X509CertificateLoader.LoadPkcs12(bytes, password,
                    OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        public void Dispose()
        {
            Leaf.Dispose();
            Root.Dispose();
            leafKey.Dispose();
            rootKey.Dispose();
        }
    }
}
