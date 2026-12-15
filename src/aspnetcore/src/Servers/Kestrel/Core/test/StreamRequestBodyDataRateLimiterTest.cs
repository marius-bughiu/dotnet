// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipelines;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using RequestProtocol = Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.HttpProtocol;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http3;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Infrastructure;
using Microsoft.AspNetCore.Testing;
using Moq;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Tests;

public class StreamRequestBodyDataRateLimiterTest
{
    [Theory]
    [InlineData(false, 1, 3, 5)]
    [InlineData(true, 0, 4, 8)]
    public void TracksOnlyAwaitingReadsAcrossHeartbeatBoundaries(bool http3, int firstId, int secondId, int nextId)
    {
        var clock = new MockTimeProvider();
        var limiter = new StreamRequestBodyDataRateLimiter();
        var control = new TimeoutControl(Mock.Of<ITimeoutHandler>(), clock, limiter);
        var rate = new MinDataRate(100, TimeSpan.FromSeconds(2));
        var first = CreateStream(firstId);
        var second = CreateStream(secondId);
        var next = CreateStream(nextId);
        control.Initialize();

        control.StartRequestBody(first, rate);
        control.StartTimingRead(first);
        Tick();
        control.StopTimingRead(first);
        control.StartTimingRead(first);
        Tick();
        Assert.Empty(limiter.CollectTimedOutStreamIds()); // Exactly at the grace boundary.

        control.StartRequestBody(second, rate);
        control.StartTimingRead(second);
        Tick();
        Assert.Equal(firstId, Assert.Single(limiter.CollectTimedOutStreamIds()));
        Assert.Empty(limiter.CollectTimedOutStreamIds());
        control.StopTimingRead(first);
        control.StopRequestBody(first);

        control.StopTimingRead(second);
        Tick();
        Tick();
        control.StartTimingRead(second);
        control.BytesRead(second, 1000);
        Tick();
        Assert.Empty(limiter.CollectTimedOutStreamIds());
        control.StopTimingRead(second);
        control.StopRequestBody(second);

        control.BytesRead(first, 1); // The retired stream no longer owns timing state.
        control.StartRequestBody(next, rate);
        control.StartTimingRead(next);
        control.BytesRead(next, 1000);
        Tick();
        Assert.Empty(limiter.CollectTimedOutStreamIds());
        control.StopTimingRead(next);
        control.StopRequestBody(next);

        void Tick()
        {
            clock.Advance(Heartbeat.Interval);
            control.Tick(clock.GetTimestamp());
        }

        RequestProtocol CreateStream(int id)
        {
            if (!http3)
            {
                return new Http2Stream<HttpContext>(new DummyApplication(), TestContextFactory.CreateHttp2StreamContext(streamId: id));
            }

            var features = new FeatureCollection();
            features.Set(Mock.Of<IStreamIdFeature>(f => f.StreamId == id));
            features.Set(Mock.Of<IProtocolErrorCodeFeature>());
            features.Set(Mock.Of<IStreamAbortFeature>());
            features.Set(Mock.Of<IStreamClosedFeature>());
            features.Set(Mock.Of<IConnectionMetricsContextFeature>());
            var context = TestContextFactory.CreateHttp3StreamContext(
                transport: DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions()).Application,
                connectionFeatures: features);
            return new Http3Stream<HttpContext>(new DummyApplication(), context);
        }
    }
}
