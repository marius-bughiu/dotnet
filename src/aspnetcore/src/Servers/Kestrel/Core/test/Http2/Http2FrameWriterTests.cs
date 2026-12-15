// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Linq;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Infrastructure;
using Microsoft.AspNetCore.Testing;
using Moq;
using Xunit;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Tests;

public class Http2FrameWriterTests
{
    private readonly MemoryPool<byte> _dirtyMemoryPool;

    public Http2FrameWriterTests()
    {
        var memoryBlock = new Mock<IMemoryOwner<byte>>();
        memoryBlock.Setup(block => block.Memory).Returns(() =>
        {
            var blockArray = new byte[4096];
            for (int i = 0; i < 4096; i++)
            {
                blockArray[i] = 0xff;
            }
            return new Memory<byte>(blockArray);
        });

        var dirtyMemoryPool = new Mock<MemoryPool<byte>>();
        dirtyMemoryPool.Setup(pool => pool.Rent(It.IsAny<int>())).Returns(memoryBlock.Object);
        _dirtyMemoryPool = dirtyMemoryPool.Object;
    }

    [Theory]
    [InlineData(false, 1, "HTTP/2 connection exceeded the output operations maximum queue size.")]
    [InlineData(true, 4, "HTTP/2 connection exceeded the outgoing flow control maximum queue size.")]
    public async Task QueueCapacityRequestsOneConnectionAbort(bool flowControl, int capacity, string expectedMessage)
    {
        var pair = DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions());
        var transport = new Mock<ConnectionContext>();
        var aborted = new TaskCompletionSource<ConnectionAbortedException>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.Setup(c => c.Abort(It.IsAny<ConnectionAbortedException>()))
            .Callback<ConnectionAbortedException>(reason => aborted.TrySetResult(reason));
        var features = new FeatureCollection();
        var metrics = TestContextFactory.CreateMetricsContext(transport.Object);
        var metricsFeature = new Mock<IConnectionMetricsContextFeature>();
        metricsFeature.SetupGet(f => f.MetricsContext).Returns(metrics);
        features.Set(metricsFeature.Object);
        var service = new TestServiceContext();
        service.ServerOptions.Limits.MinResponseDataRate = null;
        var context = TestContextFactory.CreateHttpConnectionContext(transport.Object, service, pair.Transport, features,
            timeoutControl: Mock.Of<ITimeoutControl>());
        var connection = new Http2Connection(context);
        var finished = connection.ProcessRequestsAsync(new DummyApplication());

        // These local queues have no consumer. The production guard can be exercised at its exact boundary
        // without scheduling work on a connection or sending data through a transport.
        var writer = new Http2FrameWriter(new Pipe().Writer, transport.Object, connection, 1, context.TimeoutControl,
            null, context.ConnectionId, context.MemoryPool, service);
        var queue = Channel.CreateBounded<Http2OutputProducer>(1);
        var stream = new Http2Stream<HttpContext>(new DummyApplication(),
            TestContextFactory.CreateHttp2StreamContext(streamId: 1, frameWriter: writer));
        var producer = Assert.IsType<Http2OutputProducer>(stream.Output);
        void Enqueue()
        {
            if (flowControl)
            {
                writer.EnqueueWaitingForMoreConnectionWindow(producer);
            }
            else
            {
                writer.Schedule(queue.Writer, producer);
            }
        }

        try
        {
            for (var i = 0; i < capacity; i++)
            {
                Enqueue();
            }
            Assert.False(connection.AbortQueued);

            Enqueue();
            Assert.True(connection.AbortQueued);
            Enqueue();
            var reason = await aborted.Task.DefaultTimeout();
            Assert.Equal(expectedMessage, reason.Message);
            transport.Verify(c => c.Abort(It.IsAny<ConnectionAbortedException>()), Times.Once);
        }
        finally
        {
            await writer.ShutdownAsync().DefaultTimeout();
            await pair.Application.Output.CompleteAsync();
            await finished.DefaultTimeout();
            await pair.Application.Input.CompleteAsync();
        }
    }

    [Fact]
    public async Task WriteWindowUpdate_UnsetsReservedBit()
    {
        // Arrange
        var pipe = new Pipe(new PipeOptions(_dirtyMemoryPool, PipeScheduler.Inline, PipeScheduler.Inline));
        var frameWriter = CreateFrameWriter(pipe);

        // Act
        await frameWriter.WriteWindowUpdateAsync(1, 1);

        // Assert
        var payload = await pipe.Reader.ReadForLengthAsync(Http2FrameReader.HeaderLength + 4);

        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, payload.Skip(Http2FrameReader.HeaderLength).Take(4).ToArray());
    }

    private Http2FrameWriter CreateFrameWriter(Pipe pipe)
    {
        var serviceContext = TestContextFactory.CreateServiceContext(new KestrelServerOptions());
        return new Http2FrameWriter(pipe.Writer, null, null, 1, null, null, null, _dirtyMemoryPool, serviceContext);
    }

    [Fact]
    public async Task WriteGoAway_UnsetsReservedBit()
    {
        // Arrange
        var pipe = new Pipe(new PipeOptions(_dirtyMemoryPool, PipeScheduler.Inline, PipeScheduler.Inline));
        var frameWriter = CreateFrameWriter(pipe);

        // Act
        await frameWriter.WriteGoAwayAsync(1, Http2ErrorCode.NO_ERROR);

        // Assert
        var payload = await pipe.Reader.ReadForLengthAsync(Http2FrameReader.HeaderLength + 4);

        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x01 }, payload.Skip(Http2FrameReader.HeaderLength).Take(4).ToArray());
    }

    [Fact]
    public async Task WriteHeader_UnsetsReservedBit()
    {
        // Arrange
        var pipe = new Pipe(new PipeOptions(_dirtyMemoryPool, PipeScheduler.Inline, PipeScheduler.Inline));
        var frame = new Http2Frame();
        frame.PreparePing(Http2PingFrameFlags.NONE);

        // Act
        Http2FrameWriter.WriteHeader(frame, pipe.Writer);
        await pipe.Writer.FlushAsync();

        // Assert
        var payload = await pipe.Reader.ReadForLengthAsync(Http2FrameReader.HeaderLength);

        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, payload.Skip(5).Take(4).ToArray());
    }
}

public static class PipeReaderExtensions
{
    public static async Task<byte[]> ReadForLengthAsync(this PipeReader pipeReader, int length)
    {
        while (true)
        {
            var result = await pipeReader.ReadAsync();
            var buffer = result.Buffer;

            if (!buffer.IsEmpty && buffer.Length >= length)
            {
                return buffer.Slice(0, length).ToArray();
            }

            pipeReader.AdvanceTo(buffer.Start, buffer.End);
        }
    }
}
