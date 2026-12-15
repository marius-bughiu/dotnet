// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NuGet.Configuration;
using Test.Utility;
using Xunit;

namespace NuGet.Protocol.Tests
{
    public class PackageSourceCredentialScopeTests
    {
        public static TheoryData<string, string, bool> InternationalDnsOrigins => new TheoryData<string, string, bool>
        {
            { "https://bücher.example", "https://XN--BCHER-KVA.example:443", true },
            { "https://xn--bcher-kva.example", "https://bücher.example", true },
            { "https://bücher.example", "https://bucher.example", false },
            { "https://bücher.example", "https://xn--bcher-kva.example:444", false },
            { "https://bücher.example", "http://xn--bcher-kva.example:443", false },
            { "https://catalog.xn--a.example", "https://catalog.xn--a.example", false },
        };

        [Theory]
        [InlineData("https://192.0.2.1", "https://192.0.2.1:443", true)]
        [InlineData("https://192.0.2.1:443", "https://192.0.2.1", true)]
        [InlineData("https://192.0.2.1:8443", "https://192.0.2.1:8443", true)]
        [InlineData("https://192.0.2.1", "https://192.0.2.2", false)]
        [InlineData("https://192.0.2.1", "http://192.0.2.1:443", false)]
        [InlineData("https://192.0.2.1", "https://192.0.2.1:8443", false)]
        [InlineData("https://192.0.2.1:8443", "https://192.0.2.1", false)]
        [InlineData("https://[2001:db8::1]", "https://[2001:db8::1]:443", true)]
        [InlineData("https://[2001:db8::1]:443", "https://[2001:db8::1]", true)]
        [InlineData("https://[2001:db8::1]:8443", "https://[2001:db8::1]:8443", true)]
        [InlineData("https://[2001:db8::1]", "https://[2001:db8::2]", false)]
        [InlineData("https://[2001:db8::1]", "http://[2001:db8::1]:443", false)]
        [InlineData("https://[2001:db8::1]", "https://[2001:db8::1]:8443", false)]
        [InlineData("https://[2001:db8::1]:8443", "https://[2001:db8::1]", false)]
        public void IpLookupRequiresSameAddressSchemeAndEffectivePort(string configuredOrigin, string targetOrigin, bool inScope)
        {
            var store = new Mock<ICredentials>();
            var cache = new HttpSourceCredentials(new Uri(configuredOrigin + "/index.json"), store.Object);
            var target = new Uri(targetOrigin + "/packages");

            Assert.Null(((ICredentials)cache).GetCredential(target, "Basic"));
            store.Verify(s => s.GetCredential(target, "Basic"), inScope ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData("http://[fe80::a%3]/", true, false)]
        [InlineData("https://[2001:db8::1]/", true, false)]
        [InlineData("http://catalog.example/", true, true)]
        [InlineData("https://192.0.2.1/", true, true)]
        [InlineData("https://catalog.example/", false, false)]
        public void TransportPreauthenticationRespectsSourceHostType(string source, bool configured, bool expected)
        {
            var proxy = new Mock<IWebProxy>(MockBehavior.Strict);
            var service = new Mock<ICredentialService>(MockBehavior.Strict);
            service.SetupGet(s => s.HandlesDefaultCredentials).Returns(true);
            using var transport = new HttpClientHandler { Proxy = proxy.Object, UseProxy = true, PreAuthenticate = configured };
            using var handler = new HttpSourceAuthenticationHandler(new PackageSource(source), transport, service.Object);

            Assert.Equal(expected, transport.PreAuthenticate);
            Assert.Null(Assert.IsType<HttpSourceCredentials>(transport.Credentials).Credentials);
            proxy.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task ProviderUsesSourcePathCapturedByConstructor()
        {
            var source = new PackageSource("https://catalog.example/first/index.json");
            var original = source.SourceUri;
            var provider = new Mock<ICredentialService>(MockBehavior.Strict);
            provider.SetupGet(service => service.HandlesDefaultCredentials).Returns(true);
            provider.Setup(service => service.GetCredentialsAsync(original, It.IsAny<IWebProxy>(),
                CredentialRequestType.Unauthorized, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ICredentials)null);
            using var transport = new HttpClientHandler();
            using var handler = new HttpSourceAuthenticationHandler(source, transport, provider.Object)
            {
                InnerHandler = new LambdaMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized))
            };
            using var client = new HttpClient(handler);
            source.Source = "https://catalog.example/second/index.json";

            using var response = await client.GetAsync(original);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            provider.Verify(service => service.GetCredentialsAsync(original, It.IsAny<IWebProxy>(),
                CredentialRequestType.Unauthorized, It.Is<string>(message => message.Contains(original.OriginalString)),
                It.IsAny<CancellationToken>()), Times.Once());
        }

        [Theory]
        [MemberData(nameof(InternationalDnsOrigins))]
        public void DnsLookupUsesCanonicalHost(string configuredOrigin, string targetOrigin, bool inScope)
        {
            var store = new Mock<ICredentials>();
            var cache = new HttpSourceCredentials(new Uri(configuredOrigin), store.Object);
            var target = new Uri(targetOrigin + "/packages");

            Assert.Null(((ICredentials)cache).GetCredential(target, "Basic"));
            store.Verify(s => s.GetCredential(target, "Basic"), inScope ? Times.Once() : Times.Never());
        }

        [Theory]
        [MemberData(nameof(InternationalDnsOrigins))]
        public async Task DnsChallengeUsesCanonicalHost(string configuredOrigin, string targetOrigin, bool inScope)
        {
            var source = new PackageSource(configuredOrigin + "/index.json");
            var provider = new Mock<ICredentialService>(MockBehavior.Strict);
            provider.SetupGet(service => service.HandlesDefaultCredentials).Returns(true);
            provider.Setup(service => service.GetCredentialsAsync(source.SourceUri, It.IsAny<IWebProxy>(),
                CredentialRequestType.Unauthorized, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ICredentials)null);
            using var transport = new HttpClientHandler();
            using var resource = new HttpRequestMessage(HttpMethod.Get, targetOrigin + "/packages");
            using var handler = new HttpSourceAuthenticationHandler(source, transport, provider.Object)
            {
                InnerHandler = new LambdaMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    RequestMessage = resource
                })
            };
            using var client = new HttpClient(handler);

            using var response = await client.GetAsync(source.SourceUri);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            provider.Verify(service => service.GetCredentialsAsync(source.SourceUri, It.IsAny<IWebProxy>(),
                CredentialRequestType.Unauthorized, It.IsAny<string>(), It.IsAny<CancellationToken>()),
                inScope ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData("zoneA", true)]
        [InlineData("zonea", false)]
        public void IPv6LookupPreservesInterfaceNameCase(string zone, bool inScope)
        {
            var store = new Mock<ICredentials>();
            var cache = new HttpSourceCredentials(new Uri("https://[fe80::a%zoneA]/"), store.Object);
            var target = new Uri($"https://[fe80::a%{zone}]/packages");

            Assert.Null(((ICredentials)cache).GetCredential(target, "Basic"));
            store.Verify(s => s.GetCredential(target, "Basic"), inScope ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData("https://[fe80::a%3]/resource", true)]
        [InlineData("https://[fe80::a%4]/resource", false)]
        [InlineData("https://[fe80::a]/resource", false)]
        public void IPv6LookupPreservesSourceZone(string location, bool inScope)
        {
            // Use URI values only. No connection or real credentials are needed.
            var source = new PackageSource("https://[fe80::a%3]/index.json");
            using var transport = new HttpClientHandler();
            using var handler = new HttpSourceAuthenticationHandler(source, transport, credentialService: null);
            var cache = Assert.IsType<HttpSourceCredentials>(transport.Credentials);
            var store = new Mock<ICredentials>();
            cache.Credentials = store.Object;

            Assert.Null(((ICredentials)cache).GetCredential(new Uri(location), "Basic"));
            store.Verify(s => s.GetCredential(It.IsAny<Uri>(), It.IsAny<string>()),
                inScope ? Times.Once() : Times.Never());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RedirectedTransportConsultsCredentialStoreOnlyForItsConfiguredSource(bool sameOrigin)
        {
            using var server = new MockServer();
            server.Get.Add("/index", _ => new Action<HttpListenerResponse>(response =>
            {
                response.Redirect("resource");
            }));
            server.Get.Add("/resource", _ => new Action<HttpListenerResponse>(response =>
            {
                response.StatusCode = (int)HttpStatusCode.Unauthorized;
                response.Headers[HttpResponseHeader.WwwAuthenticate] = "Basic realm=\"catalog\"";
            }));
            server.Start();

            var resource = new Uri(new Uri(server.Uri), "resource");
            var source = new PackageSource(sameOrigin ? server.Uri : "https://catalog.example/");
            using var transport = new HttpClientHandler { UseProxy = false };
            using var handler = new HttpSourceAuthenticationHandler(source, transport, credentialService: null);
            var store = new Mock<ICredentials>();
            Assert.IsType<HttpSourceCredentials>(transport.Credentials).Credentials = store.Object;
            using var client = new HttpClient(handler);
            using var result = await client.GetAsync(new Uri(new Uri(server.Uri), "index"));

            Assert.Equal(resource, result.RequestMessage.RequestUri);
            Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
            store.Verify(s => s.GetCredential(resource, It.IsAny<string>()),
                sameOrigin ? Times.AtLeastOnce() : Times.Never());
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, true)]
        [InlineData(HttpStatusCode.Unauthorized, false)]
        [InlineData(HttpStatusCode.Forbidden, true)]
        [InlineData(HttpStatusCode.Forbidden, false)]
        public async Task OutOfScopeChallengeDoesNotPromptTheSourceCredentialProvider(HttpStatusCode status, bool hasResponseRequest)
        {
            var source = new PackageSource("https://catalog.example/index.json");
            var provider = new Mock<ICredentialService>(MockBehavior.Strict);
            provider.SetupGet(service => service.HandlesDefaultCredentials).Returns(true);
            using var transport = new HttpClientHandler();
            using var resource = new HttpRequestMessage(HttpMethod.Get, "https://mirror.example/catalog");
            using var handler = new HttpSourceAuthenticationHandler(source, transport, provider.Object)
            {
                InnerHandler = new LambdaMessageHandler(_ => new HttpResponseMessage(status)
                {
                    RequestMessage = hasResponseRequest ? resource : null
                })
            };
            using var client = new HttpClient(handler);
            using var response = await client.GetAsync(hasResponseRequest ? source.SourceUri : resource.RequestUri);

            Assert.Equal(status, response.StatusCode);
            provider.Verify(service => service.GetCredentialsAsync(
                It.IsAny<Uri>(),
                It.IsAny<IWebProxy>(),
                It.IsAny<CredentialRequestType>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()), Times.Never());
        }

        [Theory]
        [InlineData("https://CATALOG.example:443/packages", true)]
        [InlineData("https://mirror.example/packages", false)]
        [InlineData("https://catalog.example:444/packages", false)]
        [InlineData("http://catalog.example:443/packages", false)]
        public void HandlerScopesCredentialLookupToSourceOrigin(string location, bool inScope)
        {
            var source = new PackageSource("https://catalog.example/index.json");
            using var client = new HttpClientHandler();
            using var handler = new HttpSourceAuthenticationHandler(source, client, credentialService: null);
            var cache = Assert.IsType<HttpSourceCredentials>(client.Credentials);
            var marker = new NetworkCredential();
            cache.Credentials = marker;

            var result = ((ICredentials)cache).GetCredential(new Uri(location), "Basic");

            Assert.Same(inScope ? marker : null, result);
        }
    }
}
