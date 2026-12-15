// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Net.WebSockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Server.IIS.FunctionalTests;
using Microsoft.AspNetCore.Server.IIS.FunctionalTests.Utilities;
using Microsoft.AspNetCore.Server.IntegrationTesting;
using Microsoft.AspNetCore.Testing;
using Xunit;

namespace Microsoft.AspNetCore.Server.IIS.IISExpress.FunctionalTests;

[Collection(PublishedSitesCollection.Name)]
[SkipOnHelix("Unsupported queue", Queues = "Windows.Amd64.VS2022;Windows.Amd64.VS2022.Open;")]
public class WebSocketLifetimeTests : IISFunctionalTestBase
{
    public WebSocketLifetimeTests(PublishedSitesFixture fixture) : base(fixture)
    {
    }

    [ConditionalFact]
    [RequiresIIS(IISCapability.Websockets)]
    public async Task OutOfProcessWebSocketCompletesNormalClose()
    {
        var parameters = Fixture.GetBaseDeploymentParameters(Fixture.OutOfProcessTestSite, HostingModel.OutOfProcess);
        parameters.HandlerSettings["debugLevel"] = "file,trace";
        parameters.HandlerSettings["debugFile"] = "websocket-lifetime.log";
        var deployment = await DeployAsync(parameters);
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var address = new UriBuilder(new Uri(new Uri(deployment.ApplicationBaseUri), "WebSocketEcho")) { Scheme = "ws" };

        await socket.ConnectAsync(address.Uri, timeout.Token);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Finished", timeout.Token);

        Assert.Equal(WebSocketState.Closed, socket.State);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
        (await deployment.HttpClient.GetAsync("/HelloWorld")).EnsureSuccessStatusCode();

        var log = Path.Combine(deployment.ContentRoot, "websocket-lifetime.log");
        using var releaseTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!releaseTimeout.IsCancellationRequested)
        {
            using var stream = File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var contents = await reader.ReadToEndAsync();
            Assert.Single(Regex.Matches(contents, @"\bWEBSOCKET_HANDLER::WEBSOCKET_HANDLER\b"));
            if (Regex.IsMatch(contents, @"\bWEBSOCKET_HANDLER::~WEBSOCKET_HANDLER\b"))
            {
                Assert.Single(Regex.Matches(contents, @"\bWEBSOCKET_HANDLER::~WEBSOCKET_HANDLER\b"));
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        Assert.Fail("The WebSocket handler was constructed but its destructor was never observed.");
    }
}
