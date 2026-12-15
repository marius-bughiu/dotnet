// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2.FlowControl;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http3;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Infrastructure;
using Microsoft.AspNetCore.Testing;
using Microsoft.Extensions.Logging.Testing;
using Moq;
using Xunit;
using Xunit.Sdk;
using RequestProtocol = Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.HttpProtocol;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Tests;

public class MessageBodyTests : LoggedTest
{
    [Fact]
    public async Task ShutdownAndLateReadCompletionStopTimingOnlyOnce()
    {
        var control = new Mock<ITimeoutControl>();
        using var input = new TestInput(timeoutControl: control.Object);
        var body = new PendingReadBody(input.Http1Connection);
        var read = body.ReadAsync();
        Assert.False(read.IsCompleted);
        control.Verify(c => c.StartTimingRead(input.Http1Connection), Times.Once);

        await body.StopAsync();
        body.Complete(null);
        await read;
        await body.StopAsync();

        control.Verify(c => c.StopTimingRead(input.Http1Connection), Times.Once);
        control.Verify(c => c.StopRequestBody(input.Http1Connection), Times.Once);
        control.Verify(c => c.BytesRead(input.Http1Connection, It.IsAny<long>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracksPendingReadDuringContinueWithRateDisabled(bool http3)
    {
        var timeout = new Mock<ITimeoutControl>();
        MessageBody body;
        Pipe pipe;
        TestHttp3Stream http3Stream = null;
        if (http3)
        {
            var features = new FeatureCollection();
            features.Set(Mock.Of<IStreamIdFeature>());
            features.Set(Mock.Of<IProtocolErrorCodeFeature>());
            features.Set(Mock.Of<IStreamAbortFeature>());
            features.Set(Mock.Of<IStreamClosedFeature>());
            features.Set(Mock.Of<IConnectionMetricsContextFeature>());
            var context = TestContextFactory.CreateHttp3StreamContext(
                transport: DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions()).Application,
                connectionFeatures: features, timeoutControl: timeout.Object);
            http3Stream = new TestHttp3Stream();
            http3Stream.Initialize(context);
            body = http3Stream.CreateBody();
            pipe = http3Stream.RequestBodyPipe;
        }
        else
        {
            var stream = new Http2Stream<HttpContext>(new DummyApplication(),
                TestContextFactory.CreateHttp2StreamContext(streamId: 1, timeoutControl: timeout.Object));
            body = new Http2MessageBody(stream);
            pipe = stream.RequestBodyPipe;
        }

        body.Context.MinRequestBodyDataRate = null;
        body.Context.RequestHeaders.Expect = "100-continue";
        var flush = new TaskCompletionSource<FlushResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new Mock<IHttpResponseControl>();
        response.Setup(c => c.ProduceContinueAsync()).Returns(new ValueTask<FlushResult>(flush.Task));
        body.Context.HttpResponseControl = response.Object;

        Assert.False(body.HasPendingRead);
        var read = body.ReadAsync();
        response.Verify(c => c.ProduceContinueAsync(), Times.Once);
        Assert.False(read.IsCompleted);
        Assert.True(body.HasPendingRead);
        if (http3)
        {
            Assert.True(http3Stream.HasPendingRead);
        }

        await pipe.Writer.WriteAsync(new byte[] { 1 });
        Assert.False(read.IsCompleted);
        Assert.True(body.HasPendingRead);
        flush.SetResult(new FlushResult(isCanceled: false, isCompleted: false));
        var result = await read;
        Assert.False(body.HasPendingRead);
        if (http3)
        {
            Assert.False(http3Stream.HasPendingRead);
        }
        Assert.Equal(1, result.Buffer.Length);
        timeout.Verify(c => c.StartTimingRead(It.IsAny<RequestProtocol>()), Times.Never);
        pipe.Reader.AdvanceTo(result.Buffer.End);
        await pipe.Writer.CompleteAsync();
        await body.StopAsync();
    }

    [Fact]
    public async Task Http2CompletedResponseCanBeReusedOnlyAfterItsReadFinishes()
    {
        var stream = new TestHttp2Stream();
        stream.Initialize(TestContextFactory.CreateHttp2StreamContext(streamId: 1, timeoutControl: Mock.Of<ITimeoutControl>()));
        stream.MinRequestBodyDataRate = null;
        var body = stream.CreateBody();
        var flush = new TaskCompletionSource<FlushResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new Mock<IHttpResponseControl>();
        response.Setup(c => c.ProduceContinueAsync()).Returns(new ValueTask<FlushResult>(flush.Task));
        stream.HttpResponseControl = response.Object;

        var read = body.ReadAsync();
        response.Verify(c => c.ProduceContinueAsync(), Times.Once);
        stream.MarkResponseCompleted();

        Assert.True(stream.HasResponseCompleted);
        Assert.False(stream.CanReuse);
        await stream.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1 });
        Assert.False(read.IsCompleted);
        Assert.False(stream.CanReuse);
        flush.SetResult(default);
        var result = await read;
        Assert.True(stream.CanReuse);
        stream.RequestBodyPipe.Reader.AdvanceTo(result.Buffer.End);
        await stream.RequestBodyPipe.Writer.CompleteAsync();
        await body.StopAsync();
    }

    private sealed class TestHttp2Stream : Http2Stream
    {
        public MessageBody CreateBody() => CreateMessageBody();
        public void MarkResponseCompleted() => _requestProcessingStatus = RequestProcessingStatus.ResponseCompleted;
        public override void Execute() => throw new NotSupportedException();
    }

    [Fact]
    public async Task Http3CacheReplacesTheStreamAndPipeDuringAPendingRead()
    {
        var state = new System.Collections.Generic.Dictionary<object, object>();
        var context = new DefaultConnectionContext
        {
            Transport = DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions()).Application
        };
        context.Features.Set(Mock.Of<IPersistentStateFeature>(feature => feature.State == state));
        context.Features.Set(Mock.Of<IStreamIdFeature>());
        context.Features.Set(Mock.Of<IProtocolErrorCodeFeature>());
        context.Features.Set(Mock.Of<IStreamAbortFeature>());
        context.Features.Set(Mock.Of<IStreamClosedFeature>());
        context.Features.Set(Mock.Of<IConnectionMetricsContextFeature>());
        var timeout = new Mock<ITimeoutControl>();
        var connection = new Http3Connection(TestContextFactory.CreateHttp3ConnectionContext(
            connectionFeatures: context.Features, memoryPool: MemoryPool<byte>.Shared, timeoutControl: timeout.Object));
        var app = new DummyApplication();

        // Attach the real message body just as request processing does, without starting an application or transport.
        var createBody = typeof(Http3Stream).GetMethod("CreateMessageBody", BindingFlags.Instance | BindingFlags.NonPublic)
            .CreateDelegate<Func<Http3Stream, MessageBody>>();
        var previous = connection.GetOrCreateRequestStream(context, app);
        Assert.Same(previous, state[Http3Connection.StreamPersistentStateKey]);
        var oldBody = createBody(previous);
        previous.HttpResponseControl = Mock.Of<IHttpResponseControl>();
        var oldRead = oldBody.ReadAsync();
        Assert.False(oldRead.IsCompleted);

        context.Transport = DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions()).Application;
        var next = connection.GetOrCreateRequestStream(context, app);
        Assert.NotSame(previous, next);
        Assert.NotSame(previous.RequestBodyPipe, next.RequestBodyPipe);
        Assert.Same(next, state[Http3Connection.StreamPersistentStateKey]);
        var newBody = createBody(next);
        Assert.NotSame(oldBody, newBody);
        next.HttpResponseControl = Mock.Of<IHttpResponseControl>();
        var newRead = newBody.ReadAsync();
        Assert.False(newRead.IsCompleted);

        await previous.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1 });
        var first = await oldRead;
        previous.RequestBodyPipe.Reader.AdvanceTo(first.Buffer.End);
        Assert.False(newRead.IsCompleted);
        timeout.Verify(c => c.StopTimingRead(next), Times.Never);

        await next.RequestBodyPipe.Writer.WriteAsync(new byte[] { 2 });
        var second = await newRead;
        Assert.Equal(new byte[] { 2 }, second.Buffer.ToArray());
        next.RequestBodyPipe.Reader.AdvanceTo(second.Buffer.End);
        timeout.Verify(c => c.StopTimingRead(next), Times.Once);
        await previous.RequestBodyPipe.Writer.CompleteAsync();
        await oldBody.StopAsync();
        await next.RequestBodyPipe.Writer.CompleteAsync();
        await newBody.StopAsync();

        ((Http3OutputProducer)previous.Output).Complete();
        ((Http3OutputProducer)next.Output).Complete();
    }

    [Fact]
    public async Task HttpRequestStreamHoldsBodyUntilCopiedBytesAreAdvanced()
    {
        var (protocol, body, request, _) = CreateHttp3RequestStream();
        await protocol.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1, 2 });
        using var destination = new DelayedReadDestination();
        var read = Task.Run(async () => await request.ReadAsync(destination.Destination));
        try
        {
            await destination.CopyStarted.Task.DefaultTimeout();
            Assert.True(protocol.HasPendingRead);
            Assert.False(read.IsCompleted);
        }
        finally
        {
            destination.Resume();
            await read.DefaultTimeout();
        }

        Assert.Equal(1, await read);
        Assert.Equal(1, destination.CopiedByte);
        Assert.False(protocol.HasPendingRead);
        var remaining = new byte[1];
        Assert.Equal(1, await request.ReadAsync(remaining.AsMemory()));
        Assert.Equal(2, remaining[0]);
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        await body.StopAsync();
    }

    [Fact]
    public async Task HttpRequestStreamCopyToHoldsBodyUntilDestinationWriteCompletes()
    {
        var (protocol, body, request, _) = CreateHttp3RequestStream();
        await protocol.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1 });
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        using var destination = new DelayedWriteStream();
        var copy = request.CopyToAsync(destination);
        try
        {
            await destination.WriteStarted.Task.DefaultTimeout();
            Assert.True(protocol.HasPendingRead);
            Assert.False(copy.IsCompleted);
        }
        finally
        {
            destination.Resume.TrySetResult();
            await copy.DefaultTimeout();
        }

        Assert.Equal(new byte[] { 1 }, destination.ToArray());
        Assert.False(protocol.HasPendingRead);
        await body.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyReaderCopyHoldsBodyThroughDestinationWrite(bool toPipe)
    {
        var (protocol, body, _, reader) = CreateHttp3RequestStream();
        await protocol.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1, 2 });
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        using var destination = new DelayedWriteStream();
        var writer = PipeWriter.Create(destination, new StreamPipeWriterOptions(leaveOpen: true));
        var copy = toPipe ? reader.CopyToAsync(writer) : reader.CopyToAsync(destination);
        try
        {
            await destination.WriteStarted.Task.DefaultTimeout();
            Assert.True(protocol.HasPendingRead);
            Assert.False(copy.IsCompleted);
        }
        finally
        {
            destination.Resume.TrySetResult();
            await copy.DefaultTimeout();
            await writer.CompleteAsync();
        }

        Assert.Equal(new byte[] { 1, 2 }, destination.ToArray());
        Assert.False(protocol.HasPendingRead);
        await body.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyReaderCopyKeepsPipeMemoryUntilDestinationFinishes(bool toPipe)
    {
        using var pool = new ObservedRequestBodyPool();
        var (protocol, body, _, reader) = CreateHttp3RequestStream(pool);
        var (sibling, siblingBody, _, siblingReader) = CreateHttp3RequestStream(pool);
        var payload = new byte[] { 1, 2 };
        var rental = pool.WriteBody(protocol.RequestBodyPipe.Writer, payload);
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        var siblingRental = pool.WriteBody(sibling.RequestBodyPipe.Writer, new byte[] { 3 });
        await sibling.RequestBodyPipe.Writer.CompleteAsync();
        var siblingResult = await siblingReader.ReadAsync();

        using var destination = new DelayedWriteStream();
        var writer = PipeWriter.Create(destination, new StreamPipeWriterOptions(leaveOpen: true));
        var copy = toPipe ? reader.CopyToAsync(writer) : reader.CopyToAsync(destination);
        try
        {
            await destination.WriteStarted.Task.DefaultTimeout();
            reader.StopAcceptingReads();
            await body.StopAsync().AsTask().DefaultTimeout();
            Assert.True(body.HasPendingRead);
            Assert.False(copy.IsCompleted);
            Assert.False(rental.IsCompleted);
        }
        finally
        {
            destination.Resume.TrySetResult();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => copy.DefaultTimeout());
            await writer.CompleteAsync();
        }

        Assert.Equal(payload, destination.ToArray());
        await rental.DefaultTimeout();
        Assert.False(body.HasPendingRead);
        Assert.Throws<InvalidOperationException>(() => protocol.RequestBodyPipe.Reader.TryRead(out _));

        Assert.False(siblingRental.IsCompleted);
        Assert.True(siblingBody.HasPendingRead);
        Assert.Equal(new byte[] { 3 }, siblingResult.Buffer.ToArray());
        siblingReader.AdvanceTo(siblingResult.Buffer.End);
        await siblingBody.StopAsync();
        await siblingRental.DefaultTimeout();
        Assert.False(siblingBody.HasPendingRead);
    }

    [Fact]
    public async Task BodyReaderShutdownWakesPendingReadBeforeWriterCompletes()
    {
        var (protocol, body, _, reader) = CreateHttp3RequestStream();
        var pending = reader.ReadAsync().AsTask();
        Assert.False(pending.IsCompleted);

        reader.StopAcceptingReads();
        await body.StopAsync().AsTask().DefaultTimeout();
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending.DefaultTimeout());
        Assert.False(body.HasPendingRead);
        Assert.Throws<InvalidOperationException>(() => protocol.RequestBodyPipe.Reader.TryRead(out _));
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
    }

    [Fact]
    public async Task BodyReaderRejectedAdvancePreservesOwnershipAndByteCount()
    {
        using var pool = new ObservedRequestBodyPool();
        var (protocol, body, _, reader) = CreateHttp3RequestStream(pool);
        protocol.MaxRequestBodySize = 2;
        var rental = pool.WriteBody(protocol.RequestBodyPipe.Writer, new byte[] { 1, 2, 3 });
        await protocol.RequestBodyPipe.Writer.CompleteAsync();

        var initial = await reader.ReadAsync();
        reader.AdvanceTo(initial.Buffer.Start, initial.Buffer.GetPosition(1));
        var result = await reader.ReadAsync();
        // Examined cannot move backwards. A retry should count the first byte only once.
        Assert.Throws<InvalidOperationException>(() => reader.AdvanceTo(result.Buffer.Start));
        Assert.True(body.HasPendingRead);
        Assert.False(rental.IsCompleted);
        reader.AdvanceTo(result.Buffer.GetPosition(2));
        Assert.False(body.HasPendingRead);

        var last = await reader.ReadAsync();
        var error = Assert.ThrowsAny<Microsoft.AspNetCore.Http.BadHttpRequestException>(() => reader.AdvanceTo(last.Buffer.End));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);
        Assert.False(body.HasPendingRead);
        reader.StopAcceptingReads();
        await body.StopAsync().AsTask().DefaultTimeout();
        await rental.DefaultTimeout();
    }

    [Fact]
    public async Task Http3BodyReaderReleasesBufferAfterSizeLimit()
    {
        using var pool = new ObservedRequestBodyPool();
        var (protocol, body, _, reader) = CreateHttp3RequestStream(pool);
        protocol.MaxRequestBodySize = 1;
        var rental = pool.WriteBody(protocol.RequestBodyPipe.Writer, new byte[] { 1, 2, 3 });
        await protocol.RequestBodyPipe.Writer.CompleteAsync();

        AssertSizeLimitAfterAdvance(reader, await reader.ReadAsync(), body);
        reader.StopAcceptingReads();
        await body.StopAsync().AsTask().DefaultTimeout();
        await rental.DefaultTimeout();
        Assert.Throws<InvalidOperationException>(() => protocol.RequestBodyPipe.Reader.TryRead(out _));
    }

    private static void AssertSizeLimitAfterAdvance(HttpRequestPipeReader reader, ReadResult result, MessageBody body)
    {
        Assert.Null(body.Context.RequestHeaders.ContentLength);
        Assert.True(body.HasPendingRead);
        // Keep one byte in the pipe so only closing the reader can return the rental.
        var position = result.Buffer.GetPosition(2);
        var error = Assert.ThrowsAny<Microsoft.AspNetCore.Http.BadHttpRequestException>(() => reader.AdvanceTo(position));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, error.StatusCode);
        Assert.False(body.HasPendingRead);
    }

    [Fact]
    public Task BodyReaderReturnsPipeMemoryAfterShutdownAdvance() => CheckHttp2BodyReaderShutdownAsync(sizeLimit: false);

    [Fact]
    public Task Http2BodyReaderReleasesBufferAfterSizeLimit() => CheckHttp2BodyReaderShutdownAsync(sizeLimit: true);

    private static async Task CheckHttp2BodyReaderShutdownAsync(bool sizeLimit)
    {
        using var pool = new ObservedRequestBodyPool();
        var service = TestContextFactory.CreateServiceContext(new KestrelServerOptions());
        var output = new Pipe();
        var writer = new Http2FrameWriter(output.Writer, new DefaultConnectionContext(), null, 1,
            Mock.Of<ITimeoutControl>(), null, "test", MemoryPool<byte>.Shared, service);
        var protocol = new TestHttp2Stream();
        protocol.Initialize(TestContextFactory.CreateHttp2StreamContext(streamId: 1, frameWriter: writer,
            serviceContext: service, memoryPool: pool, timeoutControl: Mock.Of<ITimeoutControl>(),
            connectionInputFlowControl: new InputFlowControl(Http2PeerSettings.DefaultInitialWindowSize,
                Http2PeerSettings.DefaultInitialWindowSize / 2)));
        protocol.MinRequestBodyDataRate = null;
        protocol.HttpResponseControl = Mock.Of<IHttpResponseControl>();
        var body = protocol.CreateBody();
        var reader = new HttpRequestPipeReader();
        reader.StartAcceptingReads(body);
        if (sizeLimit)
        {
            protocol.MaxRequestBodySize = 1;
        }
        var payload = new byte[] { 4, 5, 6 };
        var data = new Http2Frame();
        data.PrepareData(streamId: 1);
        data.PayloadLength = payload.Length;
        data.DataFlags = Http2DataFrameFlags.END_STREAM;
        try
        {
            await protocol.OnDataAsync(data, new ReadOnlySequence<byte>(payload));
            var result = await reader.ReadAsync();
            var rental = pool.WhenReturned(result.Buffer.First);
            var end = result.Buffer.End;
            if (sizeLimit)
            {
                AssertSizeLimitAfterAdvance(reader, result, body);
            }
            Assert.False(rental.IsCompleted);
            reader.StopAcceptingReads();
            protocol.CompleteStream(errored: sizeLimit);

            if (!sizeLimit)
            {
                Assert.True(body.HasPendingRead);
                Assert.False(rental.IsCompleted);
                Assert.Equal(payload, result.Buffer.ToArray());
                Assert.Throws<ObjectDisposedException>(() => reader.AdvanceTo(end));
            }
            await rental.DefaultTimeout();
            Assert.False(body.HasPendingRead);
            Assert.Throws<InvalidOperationException>(() => protocol.RequestBodyPipe.Reader.TryRead(out _));
        }
        finally
        {
            await writer.ShutdownAsync().DefaultTimeout();
            await output.Writer.CompleteAsync();
            await output.Reader.CompleteAsync();
        }
    }

    private sealed class ObservedRequestBodyPool : MemoryPool<byte>
    {
        private Rental _lastRental;

        public override int MaxBufferSize => 4096;

        // Each rental has its own array and return signal. Tests observe disposal of the exact source
        // segment without recycling bytes or depending on when the scheduler runs a completion callback.
        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            _lastRental = new Rental(new byte[MaxBufferSize]);
            return _lastRental;
        }

        public Task WriteBody(PipeWriter writer, byte[] bytes)
        {
            var memory = writer.GetMemory(bytes.Length).Slice(0, bytes.Length);
            var returned = WhenReturned(memory);
            bytes.AsMemory().CopyTo(memory);
            writer.Advance(bytes.Length);
            return returned;
        }

        public Task WhenReturned(ReadOnlyMemory<byte> memory)
        {
            var rental = _lastRental;
            Assert.True(memory.Equals((ReadOnlyMemory<byte>)rental.Memory.Slice(0, memory.Length)));
            return rental.Returned.Task;
        }

        protected override void Dispose(bool disposing) { }

        private sealed class Rental(byte[] bytes) : IMemoryOwner<byte>
        {
            public Memory<byte> Memory => bytes;
            public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void Dispose() => Returned.SetResult();
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task BodyReaderRetainsReturnedBufferUntilAdvanceOrComplete(bool tryRead, bool complete)
    {
        var (protocol, body, _, reader) = CreateHttp3RequestStream();
        Assert.False(reader.TryRead(out _));
        Assert.False(protocol.HasPendingRead);
        await protocol.RequestBodyPipe.Writer.WriteAsync(new byte[] { 1 });

        ReadResult result;
        if (tryRead)
        {
            Assert.True(reader.TryRead(out result));
        }
        else
        {
            result = await reader.ReadAsync();
        }

        Assert.Equal(new byte[] { 1 }, result.Buffer.ToArray());
        Assert.True(protocol.HasPendingRead);
        if (complete)
        {
            if (tryRead)
            {
                reader.Complete();
            }
            else
            {
                await reader.CompleteAsync();
            }
        }
        else if (tryRead)
        {
            reader.AdvanceTo(result.Buffer.End);
        }
        else
        {
            reader.AdvanceTo(result.Buffer.End, result.Buffer.End);
        }

        Assert.False(protocol.HasPendingRead);
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        await body.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BodyReaderPinsBodyBeforeProtocolCallbackCanDetachReader(bool tryRead)
    {
        var protocol = new TestHttp2Stream();
        protocol.Initialize(TestContextFactory.CreateHttp2StreamContext(streamId: 1, timeoutControl: Mock.Of<ITimeoutControl>()));
        protocol.MinRequestBodyDataRate = null;
        var body = protocol.CreateBody();
        var reader = new HttpRequestPipeReader();
        reader.StartAcceptingReads(body);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var response = new Mock<IHttpResponseControl>();
        response.Setup(c => c.ProduceContinueAsync()).Returns(() =>
        {
            entered.TrySetResult();
            if (!release.Wait(TestConstants.DefaultTimeout))
            {
                throw new TimeoutException();
            }
            return default(ValueTask<FlushResult>);
        });
        protocol.HttpResponseControl = response.Object;

        var read = Task.Run(async () =>
        {
            if (tryRead)
            {
                Assert.False(reader.TryRead(out _));
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cancellation.Token).AsTask());
            }
        });
        try
        {
            await entered.Task.DefaultTimeout();
            // The body callback is still on the stack. Shutdown must acquire the reader lock independently.
            await Task.Run(reader.StopAcceptingReads).DefaultTimeout();
            Assert.True(body.HasPendingRead);
            Assert.Throws<ObjectDisposedException>(() => reader.TryRead(out _));
        }
        finally
        {
            cancellation.Cancel();
            release.Set();
            await read.DefaultTimeout();
        }

        Assert.False(body.HasPendingRead);
        await protocol.RequestBodyPipe.Writer.CompleteAsync();
        await body.StopAsync();
    }

    private static (TestHttp3Stream, MessageBody, HttpRequestStream, HttpRequestPipeReader) CreateHttp3RequestStream(MemoryPool<byte> memoryPool = null)
    {
        var features = new FeatureCollection();
        features.Set(Mock.Of<IStreamIdFeature>());
        features.Set(Mock.Of<IProtocolErrorCodeFeature>());
        features.Set(Mock.Of<IStreamAbortFeature>());
        features.Set(Mock.Of<IStreamClosedFeature>());
        features.Set(Mock.Of<IConnectionMetricsContextFeature>());
        var context = TestContextFactory.CreateHttp3StreamContext(
            transport: DuplexPipe.CreateConnectionPair(new PipeOptions(), new PipeOptions()).Application,
            connectionFeatures: features, memoryPool: memoryPool, timeoutControl: Mock.Of<ITimeoutControl>());
        var protocol = new TestHttp3Stream();
        protocol.Initialize(context);
        protocol.MinRequestBodyDataRate = null;
        protocol.HttpResponseControl = Mock.Of<IHttpResponseControl>();
        var body = protocol.CreateBody();
        var reader = new HttpRequestPipeReader();
        reader.StartAcceptingReads(body);
        return (protocol, body, new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader), reader);
    }

    private sealed class DelayedReadDestination : MemoryManager<byte>
    {
        private readonly byte[] _bytes = new byte[1];
        private readonly ManualResetEventSlim _resume = new();
        public TaskCompletionSource CopyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Memory<byte> Destination => CreateMemory(_bytes.Length);
        public byte CopiedByte => _bytes[0];

        public void Resume() => _resume.Set();

        public override Span<byte> GetSpan()
        {
            CopyStarted.TrySetResult();
            if (!_resume.Wait(TestConstants.DefaultTimeout))
            {
                throw new TimeoutException();
            }

            return _bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) => _resume.Dispose();
    }

    private sealed class DelayedWriteStream : MemoryStream
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteStarted.TrySetResult();
            await Resume.Task;
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class TestHttp3Stream : Http3Stream
    {
        public MessageBody CreateBody() => CreateMessageBody();

        public override void Execute() => throw new NotSupportedException();
    }

    private sealed class PendingReadBody(RequestProtocol context) : MessageBody(context)
    {
        private readonly TaskCompletionSource<ReadResult> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            await TryStartAsync();
            var result = await StartTimingReadAsync(new ValueTask<ReadResult>(_pending.Task), cancellationToken);
            StopTimingRead(result.Buffer.Length);
            return result;
        }

        public override void Complete(Exception exception)
            => _pending.SetResult(new ReadResult(new ReadOnlySequence<byte>(new byte[1]), false, true));

        public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => throw new NotSupportedException();
        public override bool TryRead(out ReadResult readResult) => throw new NotSupportedException();
        public override void CancelPendingRead() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanReadFromContentLength(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];

            var count = stream.Read(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            count = stream.Read(buffer, 0, buffer.Length);
            Assert.Equal(0, count);

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanReadFromContentLengthPipeApis(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var readResult = await reader.ReadAsync();

            Assert.Equal(5, readResult.Buffer.Length);
            AssertASCII("Hello", readResult.Buffer);
            reader.AdvanceTo(readResult.Buffer.End);

            readResult = await reader.ReadAsync();
            Assert.True(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanTryReadFromContentLengthPipeApis(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");
            Assert.True(reader.TryRead(out var readResult));

            Assert.Equal(5, readResult.Buffer.Length);
            AssertASCII("Hello", readResult.Buffer);
            reader.AdvanceTo(readResult.Buffer.End);

            reader.TryRead(out readResult);
            Assert.True(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task ReadAsyncWithoutAdvanceFromContentLengthThrows(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");
            var readResult = await reader.ReadAsync();

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.ReadAsync());

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task TryReadWithoutAdvanceFromContentLengthThrows(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");
            Assert.True(reader.TryRead(out var readResult));

            Assert.Throws<InvalidOperationException>(() => reader.TryRead(out readResult));

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanReadAsyncFromContentLength(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];

            var count = await stream.ReadAsync(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            count = await stream.ReadAsync(buffer, 0, buffer.Length);
            Assert.Equal(0, count);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CanReadFromChunkedEncoding()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);

            input.Add("5\r\nHello\r\n");

            var buffer = new byte[1024];

            var count = stream.Read(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            input.Add("0\r\n\r\n");

            count = stream.Read(buffer, 0, buffer.Length);
            Assert.Equal(0, count);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task BadChunkPrefixThrowsBadRequestException()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);
            var buffer = new byte[1024];
            var task = stream.ReadAsync(buffer, 0, buffer.Length);

            input.Add("g");
            input.Add("g");

#pragma warning disable CS0618 // Type or member is obsolete
            await Assert.ThrowsAsync<BadHttpRequestException>(() => task);
#pragma warning restore CS0618 // Type or member is obsolete

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task WritingChunkOverMaxChunkSizeThrowsBadRequest()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);
            var buffer = new byte[1024];
            var task = stream.ReadAsync(buffer, 0, buffer.Length);

            // Max is 10 bytes
            for (int i = 0; i < 11; i++)
            {
                input.Add(i.ToString(CultureInfo.InvariantCulture));
            }

#pragma warning disable CS0618 // Type or member is obsolete
            await Assert.ThrowsAsync<BadHttpRequestException>(() => task);
#pragma warning restore CS0618 // Type or member is obsolete

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task InvalidChunkSuffixThrowsBadRequest()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);
            var buffer = new byte[1024];

            async Task ReadAsync()
            {
                while (true)
                {
                    await stream.ReadAsync(buffer, 0, buffer.Length);
                }
            }

            var task = ReadAsync();

            input.Add("1");
            input.Add("\r");
            input.Add("\n");
            input.Add("h");
            input.Add("0");
            input.Add("\r");
            input.Add("\n");
            input.Add("\r");
            input.Add("n");

#pragma warning disable CS0618 // Type or member is obsolete
            await Assert.ThrowsAsync<BadHttpRequestException>(() => task);
#pragma warning restore CS0618 // Type or member is obsolete

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CanReadAsyncFromChunkedEncoding()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("5\r\nHello\r\n");

            var buffer = new byte[1024];

            var count = await stream.ReadAsync(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            input.Add("0\r\n\r\n");

            count = await stream.ReadAsync(buffer, 0, buffer.Length);
            Assert.Equal(0, count);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ReadExitsGivenIncompleteChunkedExtension()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("5;\r");

            var buffer = new byte[1024];
            var readTask = stream.ReadAsync(buffer, 0, buffer.Length);

            Assert.False(readTask.IsCompleted);

            input.Add("\nHello\r\n0\r\n\r\n");

            Assert.Equal(5, await readTask.DefaultTimeout());
            try
            {
                var res = await stream.ReadAsync(buffer, 0, buffer.Length);
                Assert.Equal(0, res);
            }
            catch (Exception)
            {
                throw;
            }

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ReadThrowsGivenChunkPrefixGreaterThanMaxInt()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("80000000\r\n");

            var buffer = new byte[1024];
            var ex = await Assert.ThrowsAsync<IOException>(async () =>
                await stream.ReadAsync(buffer, 0, buffer.Length));
            Assert.IsType<OverflowException>(ex.InnerException);
            Assert.Equal(CoreStrings.BadRequest_BadChunkSizeData, ex.Message);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ReadThrowsGivenChunkPrefixGreaterThan8Bytes()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("012345678\r");

            var buffer = new byte[1024];
#pragma warning disable CS0618 // Type or member is obsolete
            var ex = await Assert.ThrowsAsync<BadHttpRequestException>(async () =>
#pragma warning restore CS0618 // Type or member is obsolete
                    await stream.ReadAsync(buffer, 0, buffer.Length));

            Assert.Equal(CoreStrings.BadRequest_BadChunkSizeData, ex.Message);

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanReadFromRemainingData(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];

            var count = stream.Read(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            input.Fin();

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task CanReadAsyncFromRemainingData(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];

            var count = await stream.ReadAsync(buffer, 0, buffer.Length);
            Assert.Equal(5, count);
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, count));

            input.Fin();

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task ReadFromNoContentLengthReturnsZero(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders(), input.Http1Connection);
            var mockBodyControl = new Mock<IHttpBodyControlFeature>();
            mockBodyControl.Setup(m => m.AllowSynchronousIO).Returns(true);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(mockBodyControl.Object, reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];
            Assert.Equal(0, stream.Read(buffer, 0, buffer.Length));

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData((int)HttpVersion.Http10)]
    [InlineData((int)HttpVersion.Http11)]
    public async Task ReadAsyncFromNoContentLengthReturnsZero(int intHttpVersion)
    {
        var httpVersion = (HttpVersion)intHttpVersion;
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(httpVersion, new HttpRequestHeaders(), input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];
            Assert.Equal(0, await stream.ReadAsync(buffer, 0, buffer.Length));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CanHandleLargeBlocks()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http10, new HttpRequestHeaders { HeaderContentLength = "8197" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            // Input needs to be greater than 4032 bytes to allocate a block not backed by a slab.
            var largeInput = new string('a', 8192);

            input.Add(largeInput);
            // Add a smaller block to the end so that SocketInput attempts to return the large
            // block to the memory pool.
            input.Add("Hello");

            var ms = new MemoryStream();

            await stream.CopyToAsync(ms);
            var requestArray = ms.ToArray();
            Assert.Equal(8197, requestArray.Length);
            AssertASCII(largeInput + "Hello", new ArraySegment<byte>(requestArray, 0, requestArray.Length));

            await body.StopAsync();
        }
    }

    [Fact]
    public void ForThrowsWhenFinalTransferCodingIsNotChunked()
    {
        using (var input = new TestInput())
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var ex = Assert.Throws<BadHttpRequestException>(() =>
#pragma warning restore CS0618 // Type or member is obsolete
                    Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked, not-chunked" }, input.Http1Connection));

            Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
            Assert.Equal(CoreStrings.FormatBadRequest_FinalTransferCodingNotChunked("chunked, not-chunked"), ex.Message);
        }
    }

    [Theory]
    [InlineData((int)HttpMethod.Post)]
    [InlineData((int)HttpMethod.Put)]
    public void ForReturnsZeroLengthWhenNoContentLengthOrTransferEncodingIsSetHttp11(int intMethod)
    {
        var method = (HttpMethod)intMethod;
        using (var input = new TestInput())
        {
            input.Http1Connection.Method = method;
            var result = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders(), input.Http1Connection);

            Assert.Same(MessageBody.ZeroContentLengthKeepAlive, result);
        }
    }

    [Theory]
    [InlineData((int)HttpMethod.Post)]
    [InlineData((int)HttpMethod.Put)]
    public void ForThrowsWhenMethodRequiresLengthButNoContentLengthSetHttp10(int intMethod)
    {
        var method = (HttpMethod)intMethod;
        using (var input = new TestInput())
        {
            input.Http1Connection.Method = method;
#pragma warning disable CS0618 // Type or member is obsolete
            var ex = Assert.Throws<BadHttpRequestException>(() =>
#pragma warning restore CS0618 // Type or member is obsolete
                    Http1MessageBody.For(HttpVersion.Http10, new HttpRequestHeaders(), input.Http1Connection));

            Assert.Equal(StatusCodes.Status400BadRequest, ex.StatusCode);
            Assert.Equal(CoreStrings.FormatBadRequest_LengthRequiredHttp10(((IHttpRequestFeature)input.Http1Connection).Method), ex.Message);
        }
    }

    [Fact]
    public async Task CopyToAsyncDoesNotCompletePipeReader()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http10, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            using (var ms = new MemoryStream())
            {
                await stream.CopyToAsync(ms);
            }

            Assert.Equal(0, await stream.ReadAsync(new ArraySegment<byte>(new byte[1])));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ConsumeAsyncConsumesAllRemainingInput()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http10, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            input.Add("Hello");

            await body.ConsumeAsync();

            Assert.True((await body.ReadAsync()).IsCompleted);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ConsumeAsyncAbortsConnectionInputAfterStartingTryReadWithoutAdvance()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http10, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            input.Add("Hello");

            body.TryRead(out var readResult);

            await body.ConsumeAsync();

            await body.StopAsync();
        }
    }

    [Theory]
    [InlineData("keep-alive, upgrade")]
    [InlineData("Keep-Alive, Upgrade")]
    [InlineData("upgrade, keep-alive")]
    [InlineData("Upgrade, Keep-Alive")]
    public async Task ConnectionUpgradeKeepAlive(string headerConnection)
    {
        using (var input = new TestInput())
        {
            // note the http1connection request body pipe reader should be the same.
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = headerConnection }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];
            Assert.Equal(5, await stream.ReadAsync(buffer, 0, buffer.Length));
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, 5));

            input.Fin();

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task UpgradeConnectionAcceptsContentLengthZero()
    {
        // https://tools.ietf.org/html/rfc7230#section-3.3.2
        // "A user agent SHOULD NOT send a Content-Length header field when the request message does not contain
        // a payload body and the method semantics do not anticipate such a body."
        //  ==> it can actually send that header
        var headerConnection = "Upgrade, Keep-Alive";
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = headerConnection, ContentLength = 0 }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            var buffer = new byte[1024];
            Assert.Equal(5, await stream.ReadAsync(buffer, 0, buffer.Length));
            AssertASCII("Hello", new ArraySegment<byte>(buffer, 0, 5));

            input.Fin();

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task PumpAsyncDoesNotReturnAfterCancelingInput()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "2" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            // Add some input and consume it to ensure PumpAsync is running
            input.Add("a");
            Assert.Equal(1, await stream.ReadAsync(new byte[1], 0, 1));

            input.Transport.Input.CancelPendingRead();

            // Add more input and verify is read
            input.Add("b");
            Assert.Equal(1, await stream.ReadAsync(new byte[1], 0, 1));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ReadAsyncThrowsOnTimeout()
    {
        using (var input = new TestInput())
        {
            var mockTimeoutControl = new Mock<ITimeoutControl>();

            input.Http1ConnectionContext.TimeoutControl = mockTimeoutControl.Object;

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            // Add some input and read it to start PumpAsync
            input.Add("a");
            var readResult = await body.ReadAsync();
            Assert.Equal(1, readResult.Buffer.Length);
            body.AdvanceTo(readResult.Buffer.End);

            // Time out on the next read
            input.Http1Connection.SendTimeoutResponse();

#pragma warning disable CS0618 // Type or member is obsolete
            var exception = await Assert.ThrowsAsync<BadHttpRequestException>(async () => await body.ReadAsync());
#pragma warning restore CS0618 // Type or member is obsolete
            Assert.Equal(StatusCodes.Status408RequestTimeout, exception.StatusCode);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task ConsumeAsyncCompletesAndDoesNotThrowOnTimeout()
    {
        var mockTimeoutControl = new Mock<ITimeoutControl>();

        using (var input = new TestInput(log: new KestrelTrace(LoggerFactory), timeoutControl: mockTimeoutControl.Object))
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            // Add some input and read it to start PumpAsync
            input.Add("a");
            var readResult = await body.ReadAsync();
            Assert.Equal(1, readResult.Buffer.Length);

            // need to advance to make PipeReader in ReadCompleted state
            body.AdvanceTo(readResult.Buffer.End);

            // Time out on the next read
            input.Http1Connection.SendTimeoutResponse();

            await body.ConsumeAsync();

#pragma warning disable CS0618 // Type or member is obsolete
            Assert.Contains(TestSink.Writes,
                m => m.EventId.Name == "ConnectionBadRequest" &&
                    m.Exception is BadHttpRequestException ex &&
                    ex.Reason == RequestRejectionReason.RequestBodyTimeout);
#pragma warning restore CS0618 // Type or member is obsolete

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CopyToAsyncThrowsOnTimeout()
    {
        using (var input = new TestInput())
        {
            var mockTimeoutControl = new Mock<ITimeoutControl>();

            input.Http1ConnectionContext.TimeoutControl = mockTimeoutControl.Object;

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            // Add some input and read it to start PumpAsync
            input.Add("a");

            // Time out on the next read
            input.Http1Connection.SendTimeoutResponse();

            using (var ms = new MemoryStream())
            {
#pragma warning disable CS0618 // Type or member is obsolete
                var exception = await Assert.ThrowsAsync<BadHttpRequestException>(() => stream.CopyToAsync(ms));
#pragma warning restore CS0618 // Type or member is obsolete
                Assert.Equal(StatusCodes.Status408RequestTimeout, exception.StatusCode);
            }

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task LogsWhenStartsReadingRequestBody()
    {
        using (var input = new TestInput(log: new KestrelTrace(LoggerFactory)))
        {
            input.Http1Connection.ConnectionIdFeature = "ConnectionId";
            input.Http1Connection.TraceIdentifier = "RequestId";

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "2" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            // Add some input and consume it to ensure PumpAsync is running
            input.Add("a");
            Assert.Equal(1, await stream.ReadAsync(new byte[1], 0, 1));

            Assert.Contains(TestSink.Writes,
                m => m.EventId.Name == "RequestBodyStart" &&
                    m.Message.Contains(@"Connection id ""ConnectionId"", Request id ""RequestId"": started reading request body."));

            input.Fin();

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task LogsWhenStopsReadingRequestBody()
    {
        var logEvent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        TestSink.MessageLogged += context =>
        {
            if (context.EventId.Name == "RequestBodyDone")
            {
                logEvent.SetResult();
            }
        };

        using (var input = new TestInput(log: new KestrelTrace(LoggerFactory)))
        {
            input.Http1Connection.ConnectionIdFeature = "ConnectionId";
            input.Http1Connection.TraceIdentifier = "RequestId";

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "2" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            var stream = new HttpRequestStream(Mock.Of<IHttpBodyControlFeature>(), reader);
            reader.StartAcceptingReads(body);

            // Add some input and consume it to ensure PumpAsync is running
            input.Add("a");
            Assert.Equal(1, await stream.ReadAsync(new byte[1], 0, 1));

            input.Fin();

            await body.StopAsync();

            await logEvent.Task.DefaultTimeout();
        }
    }

    [Fact]
    public async Task PausesAndResumesRequestBodyTimeoutOnBackpressure()
    {
        using (var input = new TestInput())
        {
            var mockTimeoutControl = new Mock<ITimeoutControl>();
            input.Http1ConnectionContext.TimeoutControl = mockTimeoutControl.Object;

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "12" }, input.Http1Connection);

            // Add some input and read it to start PumpAsync
            var readTask1 = body.ReadAsync();
            input.Add("hello,");
            var readResult = await readTask1;
            Assert.Equal(6, readResult.Buffer.Length);
            body.AdvanceTo(readResult.Buffer.End);

            var readTask2 = body.ReadAsync();
            input.Add(" world");
            readResult = await readTask2;
            Assert.Equal(6, readResult.Buffer.Length);
            body.AdvanceTo(readResult.Buffer.End);

            // Due to the limits set on HttpProtocol.RequestBodyPipe, backpressure should be triggered on every write to that pipe.
            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StopTimingRead(It.IsAny<RequestProtocol>()), Times.Exactly(2));
            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StartTimingRead(It.IsAny<RequestProtocol>()), Times.Exactly(2));
        }
    }

    [Fact]
    public async Task OnlyEnforcesRequestBodyTimeoutAfterFirstRead()
    {
        using (var input = new TestInput())
        {
            var startRequestBodyCalled = false;

            var minReadRate = input.Http1Connection.MinRequestBodyDataRate;
            var mockTimeoutControl = new Mock<ITimeoutControl>();
            mockTimeoutControl
                .Setup(timeoutControl => timeoutControl.StartRequestBody(It.IsAny<RequestProtocol>(), minReadRate))
                .Callback(() => startRequestBodyCalled = true);

            input.Http1ConnectionContext.TimeoutControl = mockTimeoutControl.Object;

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);

            Assert.False(startRequestBodyCalled);

            // Add some input and read it to start PumpAsync
            var readTask = body.ReadAsync();

            Assert.True(startRequestBodyCalled);

            input.Add("a");
            await readTask;

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task DoesNotEnforceRequestBodyTimeoutOnUpgradeRequests()
    {
        using (var input = new TestInput())
        {
            var minReadRate = input.Http1Connection.MinRequestBodyDataRate;
            var mockTimeoutControl = new Mock<ITimeoutControl>();
            input.Http1ConnectionContext.TimeoutControl = mockTimeoutControl.Object;

            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);

            // Add some input and read it to start PumpAsync
            input.Add("a");
            var readResult = await body.ReadAsync();
            Assert.Equal(1, readResult.Buffer.Length);

            // need to advance to make PipeReader in ReadCompleted state
            body.AdvanceTo(readResult.Buffer.End);

            input.Fin();

            Assert.True((await body.ReadAsync()).IsCompleted);

            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StartRequestBody(It.IsAny<RequestProtocol>(), minReadRate), Times.Never);
            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StopRequestBody(It.IsAny<RequestProtocol>()), Times.Never);

            // Due to the limits set on HttpProtocol.RequestBodyPipe, backpressure should be triggered on every
            // write to that pipe. Verify that read timing pause and resume are not called on upgrade
            // requests.
            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StopTimingRead(It.IsAny<RequestProtocol>()), Times.Never);
            mockTimeoutControl.Verify(timeoutControl => timeoutControl.StartTimingRead(It.IsAny<RequestProtocol>()), Times.Never);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CancelPendingReadContentLengthWorks()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            var readResultTask = reader.ReadAsync();

            reader.CancelPendingRead();

            var readResult = await readResultTask;

            Assert.True(readResult.IsCanceled);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CancelPendingReadChunkedWorks()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            var readResultTask = reader.ReadAsync();

            reader.CancelPendingRead();

            var readResult = await readResultTask;

            Assert.True(readResult.IsCanceled);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CancelPendingReadUpgradeWorks()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            var readResultTask = reader.ReadAsync();

            reader.CancelPendingRead();

            var readResult = await readResultTask;

            Assert.True(readResult.IsCanceled);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CancelPendingReadForZeroContentLengthCannotBeCanceled()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders(), input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            var readResultTask = reader.ReadAsync();

            Assert.True(readResultTask.IsCompleted);

            reader.CancelPendingRead();

            var readResult = await readResultTask;

            Assert.False(readResult.IsCanceled);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task TryReadReturnsCompletedResultAfterReadingEntireContentLength()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            Assert.True(reader.TryRead(out var readResult));

            Assert.True(readResult.IsCompleted);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task TryReadReturnsCompletedResultAfterReadingEntireChunk()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("5\r\nHello\r\n");

            Assert.True(reader.TryRead(out var readResult));
            Assert.False(readResult.IsCompleted);
            AssertASCII("Hello", readResult.Buffer);

            reader.AdvanceTo(readResult.Buffer.End);

            input.Add("0\r\n\r\n");
            Assert.True(reader.TryRead(out readResult));

            Assert.True(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task TryReadDoesNotReturnCompletedReadResultFromUpgradeStreamUntilCompleted()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            Assert.True(reader.TryRead(out var readResult));
            Assert.False(readResult.IsCompleted);
            AssertASCII("Hello", readResult.Buffer);

            reader.AdvanceTo(readResult.Buffer.End);

            input.Fin();

            reader.TryRead(out readResult);
            Assert.True(readResult.IsCompleted);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task TryReadDoesReturnsCompletedReadResultForZeroContentLength()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders(), input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("Hello");

            Assert.True(reader.TryRead(out var readResult));
            Assert.True(readResult.IsCompleted);

            reader.AdvanceTo(readResult.Buffer.End);

            reader.TryRead(out readResult);
            Assert.True(readResult.IsCompleted);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CompleteForContentLengthAllowsConsumeToWork()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("a");

            Assert.True(reader.TryRead(out var readResult));

            Assert.False(readResult.IsCompleted);

            input.Add("asdf");

            reader.AdvanceTo(readResult.Buffer.End);
            reader.Complete();

            await body.ConsumeAsync();
        }
    }

    [Fact]
    public async Task CompleteForContentLengthDoesNotCompleteConnectionPipeMakesReadReturnThrow()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("a");

            Assert.True(reader.TryRead(out var readResult));

            Assert.False(readResult.IsCompleted);

            input.Add("asdf");

            reader.Complete();
            reader.AdvanceTo(readResult.Buffer.End);

            Assert.Throws<InvalidOperationException>(() => reader.TryRead(out readResult));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task UnexpectedEndOfRequestContentIsRepeatedlyThrownForContentLengthBody()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Application.Output.Complete();

#pragma warning disable CS0618 // Type or member is obsolete
            var ex0 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex1 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex2 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
            var ex3 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
#pragma warning restore CS0618 // Type or member is obsolete

            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex0.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex1.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex2.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex3.Reason);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task UnexpectedEndOfRequestContentIsRepeatedlyThrownForContentLengthBodyAfterExaminingButNotConsumingBytes()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderContentLength = "5" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            await input.Application.Output.WriteAsync(new byte[] { 0 });

            var readResult = await reader.ReadAsync();

            reader.AdvanceTo(readResult.Buffer.Start, readResult.Buffer.End);

            input.Application.Output.Complete();

#pragma warning disable CS0618 // Type or member is obsolete
            var ex0 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex1 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex2 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
            var ex3 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
#pragma warning restore CS0618 // Type or member is obsolete

            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex0.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex1.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex2.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex3.Reason);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task UnexpectedEndOfRequestContentIsRepeatedlyThrownForChunkedBody()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Application.Output.Complete();

#pragma warning disable CS0618 // Type or member is obsolete
            var ex0 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex1 = Assert.Throws<BadHttpRequestException>(() => reader.TryRead(out var readResult));
            var ex2 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
            var ex3 = await Assert.ThrowsAsync<BadHttpRequestException>(() => reader.ReadAsync().AsTask());
#pragma warning restore CS0618 // Type or member is obsolete

            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex0.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex1.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex2.Reason);
            Assert.Equal(RequestRejectionReason.UnexpectedEndOfRequestContent, ex3.Reason);

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CompleteForChunkedAllowsConsumeToWork()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("5\r\nHello\r\n");

            Assert.True(reader.TryRead(out var readResult));

            Assert.False(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            input.Add("1\r\nH\r\n0\r\n\r\n");

            reader.Complete();

            await body.ConsumeAsync();
        }
    }

    [Fact]
    public async Task CompleteForChunkedDoesNotCompleteConnectionPipeMakesReadThrow()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderTransferEncoding = "chunked" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("5\r\nHello\r\n");

            Assert.True(reader.TryRead(out var readResult));

            Assert.False(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            input.Add("1\r\nH\r\n");

            reader.Complete();

            Assert.Throws<InvalidOperationException>(() => reader.TryRead(out readResult));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CompleteForUpgradeDoesNotCompleteConnectionPipeMakesReadThrow()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders { HeaderConnection = "upgrade" }, input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("asdf");

            Assert.True(reader.TryRead(out var readResult));

            Assert.False(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            input.Add("asdf");

            reader.Complete();

            Assert.Throws<InvalidOperationException>(() => reader.TryRead(out readResult));

            await body.StopAsync();
        }
    }

    [Fact]
    public async Task CompleteForZeroByteBodyDoesNotCompleteConnectionPipeNoopsReads()
    {
        using (var input = new TestInput())
        {
            var body = Http1MessageBody.For(HttpVersion.Http11, new HttpRequestHeaders(), input.Http1Connection);
            var reader = new HttpRequestPipeReader();
            reader.StartAcceptingReads(body);

            input.Add("asdf");

            Assert.True(reader.TryRead(out var readResult));

            Assert.True(readResult.IsCompleted);
            reader.AdvanceTo(readResult.Buffer.End);

            input.Add("asdf");

            reader.Complete();

            // TODO should this noop or throw? I think we should keep parity with normal pipe behavior.
            // So maybe this should throw
            reader.TryRead(out readResult);

            await body.StopAsync();
        }
    }

    private void AssertASCII(string expected, ArraySegment<byte> actual)
    {
        var encoding = Encoding.ASCII;
        var bytes = encoding.GetBytes(expected);
        Assert.Equal(bytes.Length, actual.Count);
        for (var index = 0; index < bytes.Length; index++)
        {
            Assert.Equal(bytes[index], actual.Array[actual.Offset + index]);
        }
    }

    private void AssertASCII(string expected, ReadOnlySequence<byte> actual)
    {
        var arr = actual.ToArray();
        var encoding = Encoding.ASCII;
        var bytes = encoding.GetBytes(expected);
        Assert.Equal(bytes.Length, actual.Length);
        for (var index = 0; index < bytes.Length; index++)
        {
            Assert.Equal(bytes[index], arr[index]);
        }
    }

    private class ThrowOnWriteSynchronousStream : Stream
    {
        public override void Flush()
        {
            throw new NotImplementedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotImplementedException();
        }

        public override void SetLength(long value)
        {
            throw new NotImplementedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            throw new XunitException();
        }

        public override bool CanRead { get; }
        public override bool CanSeek { get; }
        public override bool CanWrite => true;
        public override long Length { get; }
        public override long Position { get; set; }
    }

    private class ThrowOnWriteAsynchronousStream : Stream
    {
        public override void Flush()
        {
            throw new NotImplementedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotImplementedException();
        }

        public override void SetLength(long value)
        {
            throw new NotImplementedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotImplementedException();
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(1);
            throw new XunitException();
        }

        public override bool CanRead { get; }
        public override bool CanSeek { get; }
        public override bool CanWrite => true;
        public override long Length { get; }
        public override long Position { get; set; }
    }
}
