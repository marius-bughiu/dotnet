// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace System.Net.Security.Tests
{
    using Configuration = System.Net.Test.Common.Configuration;

    public class TransportContextTest
    {
        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Android)]
        public async Task EndpointBinding_UsesRsaPssSignatureHash()
        {
            using RSA rsa = RSA.Create(2048);
            foreach (HashAlgorithmName hash in new[] { HashAlgorithmName.SHA256, HashAlgorithmName.SHA384, HashAlgorithmName.SHA512 })
            {
                var request = new CertificateRequest("CN=localhost", rsa, hash, RSASignaturePadding.Pss);
                var names = new SubjectAlternativeNameBuilder();
                names.AddDnsName("localhost");
                request.CertificateExtensions.Add(names.Build());
                using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                Assert.Equal("1.2.840.113549.1.1.10", certificate.SignatureAlgorithm.Value);

                (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
                using (clientStream)
                using (serverStream)
                using (var client = new SslStream(clientStream, false, (_, cert, _, _) => certificate.Equals(cert)))
                using (var server = new SslStream(serverStream))
                {
                    await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                        client.AuthenticateAsClientAsync("localhost"),
                        server.AuthenticateAsServerAsync(certificate));

                    byte[] binding = ReadEndpointBinding(server);
                    Assert.Equal(binding, ReadEndpointBinding(client));
                    Assert.True(binding.AsSpan().EndsWith(certificate.GetCertHash(hash)), hash.Name);
                }
            }
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Android)]
        public async Task EndpointBinding_UnavailableForMultiplePssHashes()
        {
            // Public test certificate, signed with RSA-PSS SHA-384 and MGF1 SHA-256.
            // RFC 5929 does not define an endpoint digest for this combination.
            using var multipleHashes = new X509Certificate2(Convert.FromBase64String(
                "MIIDXjCCAhKgAwIBAgIBATBBBgkqhkiG9w0BAQowNKAPMA0GCWCGSAFlAwQCAgUAoRwwGgYJKoZIhvcNAQEIMA0GCWCGSAFl" +
                "AwQCAQUAogMCATAwFDESMBAGA1UEAwwJbG9jYWxob3N0MB4XDTI2MTIxNTA4NDgxMFoXDTM2MTIxMjA4NDgxMFowFDESMBAG" +
                "A1UEAwwJbG9jYWxob3N0MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAphLGB4drhjw+PfxkwF7CvHzp3ijIjrm0" +
                "qCQT5eiEgIayhL+JNxbOiOZG7zx4K0FwaJn25epxv5vuprGume4cOXN+ECVb7hovbP6/TJb/HQb1KL2OIdO2Fgl4DAaHPBO7" +
                "U1aL4yaRo+AitCvOThnu6K9QVFOdWKA2rvri/PtgHlxYBIZZcxFckb2MA2J4OAyDwKMhW6CKErMvS9+OIqSKsXJwo+S93FZ/" +
                "v7d10BRDewbCiVHY9aioJddtt06fgxcxJcB4il7gqOtcAEM/iowBMUn1LlpX66PF6ERab9PtIjhWBHsUEVx73l5pmDphuuEr" +
                "PxIWxbkGsc9+8hrIu804kwIDAQABo1MwUTAdBgNVHQ4EFgQUQ4B2p9kJ3quEF6z7hkVeHyZyY00wHwYDVR0jBBgwFoAUQ4B2" +
                "p9kJ3quEF6z7hkVeHyZyY00wDwYDVR0TAQH/BAUwAwEB/zBBBgkqhkiG9w0BAQowNKAPMA0GCWCGSAFlAwQCAgUAoRwwGgYJ" +
                "KoZIhvcNAQEIMA0GCWCGSAFlAwQCAQUAogMCATADggEBABnI2M98qhdUDKwBbFnm1+KOyK+zhvPqplXSt/fG2PeCIUGHoD4D" +
                "Lfu6a0F3udmDsRGg3ZvObzyUnAQCx3n0vspgUlv9Huysc2Ql3itKBXFjuKBYdCaYFkcNo6krXdNl3yaOdyVDFvuDMFjCBkhA" +
                "x+HmjMnXMzy2iG7B3RkXX1WXQEfdRrfI11GW00B69KOjVB0Cw+CbDUH2NaJwODioVL2oJ/s9fI/X4Y1L1FW88btARRBMrIEc" +
                "gprqDPXhWVwbbwpxCacqm6susSouvZAs3mfUyQhUe0wQaJEyfimE/qZGeOP2Ffjdem8Mi1Q6EyfaEwCeG8rcECCipNSJyxN2" +
                "Aok="));
            await CheckPssEndpointMetadataAsync(multipleHashes, expectedDigest: null);
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Android)]
        public async Task EndpointBinding_UpgradesDefaultPssHashToSha256()
        {
            // The public fixture has an empty RSASSA-PSS-params sequence, so both
            // hashes default to SHA-1. It is never used to authenticate a connection.
            using var defaults = new X509Certificate2(Convert.FromBase64String(
                "MIIC9jCCAd6gAwIBAgIBAjANBgkqhkiG9w0BAQowADAUMRIwEAYDVQQDDAlsb2NhbGhvc3QwHhcNMjYxMjE1MDkwNjMzWhcN" +
                "MzYxMjEyMDkwNjMzWjAUMRIwEAYDVQQDDAlsb2NhbGhvc3QwggEiMA0GCSqGSIb3DQEBAQUAA4IBDwAwggEKAoIBAQC6W/Yi" +
                "fWc7aSICbjwKanKzOHe/kxUo2SYX3CAitsQoEedzJHE/UZ3CPgaEjLSbSxBK7f+h2+NUp2dZs/ifXh7oHD/Cpmh7bSEC5Z0x" +
                "yMMoG0GUE0PE6G0J1HTH3ISOgDuwqHgu7ZpK9LI56V+O8riuUtYYzVTkADpJWuAVBrWk2zz6U9R5fZeHCpq505023Jl7jx8D" +
                "7QPiONLbPqAyE4L9QlHLiZjFg1pXxQ9WiCe9aqijOBUZjR9SBagIw+/I3kLr0uUwi51XHcHFP3PXvOPqQNfso7W5Kn/YLptw" +
                "zS3l9VHq5vwCPuToS7Im42l2wKDu6ETQan3RwfAcPsBTr0stAgMBAAGjUzBRMB0GA1UdDgQWBBTMrOoxXxSWzMTi6TOTMFT6" +
                "PR46MzAfBgNVHSMEGDAWgBTMrOoxXxSWzMTi6TOTMFT6PR46MzAPBgNVHRMBAf8EBTADAQH/MA0GCSqGSIb3DQEBCjAAA4IB" +
                "AQBRjCPfawzd56/PlrGhAffBN3s0RVJ568DoRIE1treKRIqSiHNzA7I2jl6JRakuTmhyDIBnIw0vNpj+aHClJjEkVgrWwLmW" +
                "KErMPrD2c98KU0metzYKDwXo95C3w6l6YqFH0zC5B/uxoBlZL9KZ8ojMwxz8VaBBskBk99JEvMgA8OtFMBteInPZ2z97srQM" +
                "VC/2jTK0+jH7pbp9MxiEWgRK8j43L0hbO8Gg/cWwXpC8gdvCVWSrlFysie0rnH67IOe7XtuEyzvGINtx8h9NicoTQEGJuI5i" +
                "D3Ldth0LtzOC0BG4ffXWnRLe3vrKyS/d9cdghvgT5PkrB1xt0EJtQzyC"));
            await CheckPssEndpointMetadataAsync(defaults, SHA256.HashData(defaults.RawDataMemory.Span));
        }

        private static async Task CheckPssEndpointMetadataAsync(X509Certificate2 certificate, byte[] expectedDigest)
        {
            Assert.Equal("1.2.840.113549.1.1.10", certificate.SignatureAlgorithm.Value);

            var context = SslStreamCertificateContext.Create(TestConfiguration.ServerCertificate, null, offline: true);
            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            using (var client = new SslStream(clientStream, false, (_, cert, _, _) => TestConfiguration.ServerCertificate.Equals(cert)))
            using (var server = new SslStream(serverStream))
            {
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync("localhost"),
                    server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = context }));

                byte[] expected = ReadEndpointBinding(server);
                // Only change the cached public metadata for this idle stream. The handshake
                // uses the ordinary test certificate and the platform's normal TLS policy.
                PropertyInfo data = typeof(SslStreamCertificateContext).GetProperty("TargetCertificateData", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(data);
                object original = data.GetValue(context);
                try
                {
                    data.SetValue(context, certificate.RawDataMemory);
                    Assert.True(server.IsAuthenticated);
                    if (expectedDigest is null)
                    {
                        using ChannelBinding binding = server.TransportContext.GetChannelBinding(ChannelBindingKind.Endpoint);
                        Assert.Null(binding);
                    }
                    else
                    {
                        Assert.True(ReadEndpointBinding(server).AsSpan().EndsWith(expectedDigest));
                    }
                }
                finally
                {
                    data.SetValue(context, original);
                }

                Assert.Equal(expected, ReadEndpointBinding(server));
            }
        }

        [ConditionalFact(typeof(TestConfiguration), nameof(TestConfiguration.SupportsRenegotiation))]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.Windows)]
        public Task EndpointBinding_UnavailableDuringClientCertificateNegotiation() =>
            CheckClientCertificateNegotiationAsync(throwFromClient: false);

        [ConditionalFact(typeof(TestConfiguration), nameof(TestConfiguration.SupportsRenegotiation))]
        [PlatformSpecific(TestPlatforms.Linux)]
        public Task EndpointBinding_FailedPeerValidationInvalidatesBinding() =>
            CheckClientCertificateNegotiationAsync(throwFromClient: true);

        private static async Task CheckClientCertificateNegotiationAsync(bool throwFromClient)
        {
            using var timeout = new CancellationTokenSource(TestConfiguration.PassingTestTimeout);
            using X509Certificate2 certificate = Configuration.Certificates.GetClientCertificate();
            bool requested = false;
            bool validated = false;
            bool peerValidated = false;
            var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var finishValidation = new ManualResetEventSlim();
            var validationError = new InvalidOperationException("Test validation callback stopped.");

            (SslStream client, SslStream server) = TestHelper.GetConnectedSslStreams();
            using (client)
            using (server)
            {
                TransportContext context = server.TransportContext;
                TransportContext peerContext = client.TransportContext;
                var clientOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, peer, _, _) =>
                    {
                        Assert.Equal(TestConfiguration.ServerCertificate, peer);
                        using ChannelBinding binding = peerContext.GetChannelBinding(ChannelBindingKind.Endpoint);
                        Assert.Null(binding);
                        peerValidated = requested;
                        if (requested && throwFromClient)
                        {
                            validating.SetResult();
                            finishValidation.Wait(timeout.Token);
                            throw validationError;
                        }

                        return true;
                    },
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => certificate,
                };
                var serverOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = TestConfiguration.ServerCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, peer, _, _) =>
                    {
                        if (!requested)
                        {
                            return peer is null;
                        }

                        Assert.Equal(certificate, peer);
                        using ChannelBinding binding = context.GetChannelBinding(ChannelBindingKind.Endpoint);
                        Assert.Null(binding);
                        validated = true;
                        return true;
                    },
                };

                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync(clientOptions, timeout.Token),
                    server.AuthenticateAsServerAsync(serverOptions, timeout.Token));

                byte[] original = ReadEndpointBinding(server);
                Assert.Equal(original, ReadEndpointBinding(client));
                Assert.Null(server.RemoteCertificate);

                if (OperatingSystem.IsLinux())
                {
                    // OpenSSL revalidates the peer during renegotiation. Keep the same trusted
                    // fixture on the wire and clear only the cached equality shortcut so that
                    // the client must run its validation callback again.
                    FieldInfo cached = typeof(SslStream).GetField("_remoteCertificate", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(cached);
                    using var previous = Assert.IsType<X509Certificate2>(cached.GetValue(client));
                    cached.SetValue(client, null);
                }

                var buffer = new byte[1];
                ValueTask<int> read = client.ReadAsync(buffer, timeout.Token);
                requested = true;
                if (throwFromClient)
                {
                    // Hold a real callback on the peer read while another thread queries
                    // the saved context. Neither operation should own the handshake lock
                    // while waiting on user validation.
                    Task negotiation = Task.Run(() => server.NegotiateClientCertificateAsync(timeout.Token));
                    try
                    {
                        await validating.Task.WaitAsync(timeout.Token);
                        using ChannelBinding binding = peerContext.GetChannelBinding(ChannelBindingKind.Endpoint);
                        Assert.Null(binding);
                    }
                    finally
                    {
                        finishValidation.Set();
                    }

                    IOException failure = await Assert.ThrowsAsync<IOException>(() => read.AsTask());
                    Assert.Same(validationError, failure.InnerException);
                    await negotiation.WaitAsync(timeout.Token);
                    Assert.False(client.IsAuthenticated);
                    using ChannelBinding afterFailure = peerContext.GetChannelBinding(ChannelBindingKind.Endpoint);
                    Assert.Null(afterFailure);
                    return;
                }

                await server.NegotiateClientCertificateAsync(timeout.Token);
                Assert.True(validated);
                Assert.Equal(original, ReadEndpointBinding(server));
                await server.WriteAsync(new byte[] { 1 }, timeout.Token);
                Assert.Equal(1, await read);
                Assert.Equal((byte)1, buffer[0]);
                if (OperatingSystem.IsLinux())
                {
                    Assert.True(peerValidated);
                }
                Assert.Equal(original, ReadEndpointBinding(client));
            }
        }

        [ConditionalFact(typeof(PlatformDetection), nameof(PlatformDetection.SupportsTls13))]
        [PlatformSpecific(TestPlatforms.Linux)]
        public async Task EndpointBinding_DeclinedTls13CertificateRequestKeepsSessionUsable()
        {
            using var timeout = new CancellationTokenSource(TestConfiguration.PassingTestTimeout);
            (SslStream client, SslStream server) = TestHelper.GetConnectedSslStreams();
            using (client)
            using (server)
            {
                var clientOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = (_, peer, _, _) => TestConfiguration.ServerCertificate.Equals(peer),
                };
                var serverOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = TestConfiguration.ServerCertificate,
                    EnabledSslProtocols = SslProtocols.Tls13,
                };
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync(clientOptions, timeout.Token),
                    server.AuthenticateAsServerAsync(serverOptions, timeout.Token));
                await TestHelper.PingPong(client, server, timeout.Token);
                byte[] originalBinding = ReadEndpointBinding(server);

                // Without a client certificate or selection callback the Linux client does not
                // advertise post-handshake authentication. OpenSSL rejects the local request.
                Exception error = await Record.ExceptionAsync(() => server.NegotiateClientCertificateAsync(timeout.Token));
                Assert.NotNull(error);
                Assert.True(error is CryptographicException || error.GetType().FullName == "Interop+OpenSsl+SslException", error.ToString());
                Assert.True(server.IsAuthenticated);
                Assert.Null(server.RemoteCertificate);
                Assert.Equal(originalBinding, ReadEndpointBinding(server));
                Assert.Equal(originalBinding, ReadEndpointBinding(client));
                await TestHelper.PingPong(server, client, timeout.Token);
            }
        }

        [ConditionalFact(typeof(TestConfiguration), nameof(TestConfiguration.SupportsRenegotiation))]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.Windows)]
        public async Task EndpointBinding_CancelledNegotiationInvalidatesBinding()
        {
            using var timeout = new CancellationTokenSource(TestConfiguration.PassingTestTimeout);
            (SslStream client, SslStream server) = TestHelper.GetConnectedSslStreams();
            using (client)
            using (server)
            {
                var clientOptions = new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = (_, peer, _, _) => TestConfiguration.ServerCertificate.Equals(peer),
                };
                var serverOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = TestConfiguration.ServerCertificate,
                    EnabledSslProtocols = SslProtocols.Tls12,
                };
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync(clientOptions, timeout.Token),
                    server.AuthenticateAsServerAsync(serverOptions, timeout.Token));

                TransportContext context = server.TransportContext;
                byte[] original = ReadEndpointBinding(server);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    server.NegotiateClientCertificateAsync(new CancellationToken(canceled: true)));
                Assert.Equal(original, ReadEndpointBinding(server));

                // With no pending client read, the server waits for the peer after it
                // starts negotiation. Cancel only once the initial binding is suspended.
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                Task pending = server.NegotiateClientCertificateAsync(stop.Token);
                Assert.False(pending.IsCompleted);
                using ChannelBinding during = context.GetChannelBinding(ChannelBindingKind.Endpoint);
                Assert.Null(during);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(timeout.Token));
                Assert.True(pending.IsCompleted);
                Assert.False(server.IsAuthenticated);
                using ChannelBinding afterCancellation = context.GetChannelBinding(ChannelBindingKind.Endpoint);
                Assert.Null(afterCancellation);
            }
        }

        [Fact]
        public void EndpointBinding_RecognizesAnonymousCipherSuites()
        {
            // Validate the negotiated-suite guard independently of platform TLS policy.
            MethodInfo classify = typeof(SslStream).GetMethod("IsAnonymousCipherSuite", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(classify);
            foreach (TlsCipherSuite suite in Enum.GetValues<TlsCipherSuite>())
            {
                bool anonymous = suite.ToString().Contains("_anon_", StringComparison.Ordinal);
                Assert.Equal(anonymous, (bool)classify.Invoke(null, new object[] { suite }));
            }
        }

        [Fact]
        [ActiveIssue("https://github.com/dotnet/runtime/issues/68206", TestPlatforms.Android)]
        public async Task TransportContext_ConnectToServerWithSsl_GetExpectedChannelBindings()
        {
            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            {
                using (var client = new SslStream(clientStream, false, TestHelper.AllowAnyServerCertificate, null, EncryptionPolicy.RequireEncryption))
                using (var server = new SslStream(serverStream))
                {
                    await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                        client.AuthenticateAsClientAsync("localhost", null, SslProtocols.None, false),
                        server.AuthenticateAsServerAsync(TestConfiguration.ServerCertificate));

                    TransportContext context = client.TransportContext;
                    CheckTransportContext(context);
                }
            }
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Windows | TestPlatforms.Android)]
        public async Task EndpointBinding_MatchesOnBothEndsOfServerAuthenticatedStream()
        {
            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            using (var client = new SslStream(clientStream, false, (_, cert, _, _) => TestConfiguration.ServerCertificate.Equals(cert)))
            using (var server = new SslStream(serverStream))
            {
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync("localhost"),
                    server.AuthenticateAsServerAsync(TestConfiguration.ServerCertificate));

                Assert.Equal(ReadEndpointBinding(client), ReadEndpointBinding(server));
            }
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Windows | TestPlatforms.Android)]
        public async Task EndpointBinding_RequiresAuthenticatedStream()
        {
            using X509Certificate2 clientCertificate = Configuration.Certificates.GetClientCertificate();
            bool checkedDuringValidation = false;
            bool ValidateClient(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
            {
                var stream = Assert.IsType<SslStream>(sender);
                Assert.False(stream.IsAuthenticated);
                AssertUnavailable(stream.TransportContext);
                checkedDuringValidation = true;
                return clientCertificate.Equals(certificate);
            }

            static void AssertUnavailable(TransportContext context)
            {
                using ChannelBinding binding = context.GetChannelBinding(ChannelBindingKind.Endpoint);
                Assert.Null(binding);
            }

            TransportContext clientContext, serverContext;
            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            using (var client = new SslStream(clientStream, false, (_, cert, _, _) => TestConfiguration.ServerCertificate.Equals(cert)))
            using (var server = new SslStream(serverStream, false, ValidateClient))
            {
                clientContext = client.TransportContext;
                serverContext = server.TransportContext;
                AssertUnavailable(clientContext);
                AssertUnavailable(serverContext);

                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync("localhost", new X509CertificateCollection { clientCertificate }, SslProtocols.None, false),
                    server.AuthenticateAsServerAsync(TestConfiguration.ServerCertificate, true, SslProtocols.None, false));

                Assert.True(checkedDuringValidation);
                Assert.Equal(ReadEndpointBinding(client), ReadEndpointBinding(server));
            }

            AssertUnavailable(clientContext);
            AssertUnavailable(serverContext);
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Windows | TestPlatforms.Android)]
        public async Task EndpointBinding_OmitsBindingForAnonymousSuiteMetadata()
        {
            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            using (var client = new SslStream(clientStream, false, (_, cert, _, _) => TestConfiguration.ServerCertificate.Equals(cert)))
            using (var server = new SslStream(serverStream))
            {
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync("localhost"),
                    server.AuthenticateAsServerAsync(TestConfiguration.ServerCertificate));

                // Keep the platform's TLS policy intact. Only substitute the managed suite
                // metadata during a synchronous binding query on each idle test stream.
                FieldInfo info = typeof(SslStream).GetField("_connectionInfo", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(info);
                PropertyInfo suite = info.FieldType.GetProperty(nameof(TlsCipherSuite));
                Assert.NotNull(suite);
                foreach (SslStream stream in new[] { client, server })
                {
                    byte[] expected = ReadEndpointBinding(stream);
                    object original = info.GetValue(stream);
                    object simulated = info.GetValue(stream);
                    suite.SetValue(simulated, TlsCipherSuite.TLS_DH_anon_WITH_AES_128_GCM_SHA256);
                    try
                    {
                        info.SetValue(stream, simulated);
                        Assert.Equal(TlsCipherSuite.TLS_DH_anon_WITH_AES_128_GCM_SHA256, stream.NegotiatedCipherSuite);
                        using ChannelBinding binding = stream.TransportContext.GetChannelBinding(ChannelBindingKind.Endpoint);
                        Assert.Null(binding);
                    }
                    finally
                    {
                        info.SetValue(stream, original);
                    }

                    Assert.Equal(expected, ReadEndpointBinding(stream));
                }
            }
        }

        [Fact]
        [PlatformSpecific(TestPlatforms.Linux | TestPlatforms.OSX | TestPlatforms.Windows | TestPlatforms.Android)]
        public async Task EndpointBinding_MutualTlsUsesServerCertificateAfterCallerDisposal()
        {
            using X509Certificate2 serverCertificate = Configuration.Certificates.GetServerCertificate();
            using X509Certificate2 clientCertificate = Configuration.Certificates.GetClientCertificate();
            Assert.NotEqual(serverCertificate.Thumbprint, clientCertificate.Thumbprint);
            Assert.Equal("1.2.840.113549.1.1.11", serverCertificate.SignatureAlgorithm.Value); // sha256WithRSAEncryption
            byte[] expected = serverCertificate.GetCertHash(HashAlgorithmName.SHA256);

            (Stream clientStream, Stream serverStream) = TestHelper.GetConnectedStreams();
            using (clientStream)
            using (serverStream)
            using (var client = new SslStream(clientStream, false, (_, cert, _, _) => serverCertificate.Equals(cert)))
            using (var server = new SslStream(serverStream, false, (_, cert, _, _) => clientCertificate.Equals(cert)))
            {
                await TestConfiguration.WhenAllOrAnyFailedWithTimeout(
                    client.AuthenticateAsClientAsync("localhost", new X509CertificateCollection { clientCertificate }, SslProtocols.None, false),
                    server.AuthenticateAsServerAsync(serverCertificate, true, SslProtocols.None, false));
                Assert.True(client.IsMutuallyAuthenticated);
                Assert.True(server.IsMutuallyAuthenticated);

                serverCertificate.Dispose();
                byte[] clientBinding = ReadEndpointBinding(client);
                byte[] serverBinding = ReadEndpointBinding(server);
                Assert.Equal(clientBinding, serverBinding);
                Assert.True(serverBinding.AsSpan().EndsWith(expected));
            }
        }

        private static byte[] ReadEndpointBinding(SslStream stream)
        {
            using ChannelBinding binding = stream.TransportContext.GetChannelBinding(ChannelBindingKind.Endpoint);
            Assert.NotNull(binding);
            Assert.False(binding.IsInvalid);
            Assert.True(binding.Size > 0);
            var data = new byte[binding.Size];
            Marshal.Copy(binding.DangerousGetHandle(), data, 0, data.Length);
            return data;
        }

        private static void CheckTransportContext(TransportContext context)
        {
            using ChannelBinding cbt1 = context.GetChannelBinding(ChannelBindingKind.Endpoint);
            using ChannelBinding cbt2 = context.GetChannelBinding(ChannelBindingKind.Unique);
            using ChannelBinding cbt3 = context.GetChannelBinding(ChannelBindingKind.Unknown);

            CheckChannelBinding(ChannelBindingKind.Endpoint, cbt1);
            CheckChannelBinding(ChannelBindingKind.Unique, cbt2);
            CheckChannelBinding(ChannelBindingKind.Unknown, cbt3);

            Assert.True(cbt1 != null, "ChannelBindingKind.Endpoint token data should be returned.");

            if (OperatingSystem.IsMacOS())
            {
                Assert.True(cbt2 == null, "ChannelBindingKind.Unique token data is not expected on OSX platform.");
            }
            else
            {
                Assert.True(cbt2 != null, "ChannelBindingKind.Unique token data should be returned.");
            }

            Assert.True(cbt3 == null, "ChannelBindingKind.Unknown token data should not be returned.");
        }

        private static void CheckChannelBinding(ChannelBindingKind kind, ChannelBinding channelBinding)
        {
            if (channelBinding != null)
            {
                const string PrefixEndpoint = "tls-server-end-point:";
                const string PrefixUnique = "tls-unique:";

                Assert.True(!channelBinding.IsInvalid, "Channel binding token should be marked as a valid SafeHandle.");
                Assert.True(channelBinding.Size > 0, "Number of bytes in a valid channel binding token should be greater than zero.");
                var bytes = new byte[channelBinding.Size];
                Marshal.Copy(channelBinding.DangerousGetHandle(), bytes, 0, channelBinding.Size);
                Assert.Equal(channelBinding.Size, bytes.Length);

                string cbt = Encoding.ASCII.GetString(bytes);
                string expectedPrefix = (kind == ChannelBindingKind.Endpoint) ? PrefixEndpoint : PrefixUnique;
                Assert.Contains(expectedPrefix, cbt);
            }
        }
    }
}
