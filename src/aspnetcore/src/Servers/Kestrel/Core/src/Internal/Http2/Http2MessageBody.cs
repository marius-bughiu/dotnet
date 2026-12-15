// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Internal;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2;

internal sealed class Http2MessageBody : MessageBody
{
    private readonly Http2Stream _context;
    private ReadResult _readResult;

    public Http2MessageBody(Http2Stream context)
        : base(context)
    {
        _context = context;
        ExtendedConnect = _context.IsExtendedConnectRequest;
    }

    protected override void OnReadStarting()
    {
        // Note ContentLength or MaxRequestBodySize may be null
        var maxRequestBodySize = _context.MaxRequestBodySize;

        if (_context.RequestHeaders.ContentLength > maxRequestBodySize)
        {
            KestrelBadHttpRequestException.Throw(RequestRejectionReason.RequestBodyTooLarge, maxRequestBodySize.GetValueOrDefault().ToString(CultureInfo.InvariantCulture));
        }
    }

    protected override Task OnReadStartedAsync()
    {
        // Produce 100-continue if no request body data for the stream has arrived yet.
        if (!_context.RequestBodyStarted)
        {
            ValueTask<FlushResult> continueTask = TryProduceContinueAsync();
            if (!continueTask.IsCompletedSuccessfully)
            {
                return continueTask.GetAsTask();
            }
        }

        return Task.CompletedTask;
    }

    public override void Reset()
    {
        base.Reset();
        _readResult = default;
        ExtendedConnect = _context.IsExtendedConnectRequest;
    }

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        // Consume the request data before sending WINDOW_UPDATE frames.
        var newlyExaminedBytes = TrackConsumedAndExaminedBytes(_readResult, consumed, examined, _context.RequestBodyPipe.Reader);

        // The HTTP/2 flow control window cannot be larger than 2^31-1 which limits bytesRead.
        _context.OnDataRead((int)newlyExaminedBytes);

        // Don't limit extended CONNECT requests to the MaxRequestBodySize.
        if (!ExtendedConnect)
        {
            AddAndCheckObservedBytes(newlyExaminedBytes);
        }
    }

    public override bool TryRead(out ReadResult readResult)
    {
        ThrowIfRequestReaderClosed();
        TryStartAsync();
        ThrowIfRequestReaderClosed();

        var hasResult = _context.RequestBodyPipe.Reader.TryRead(out readResult);

        if (hasResult)
        {
            _readResult = readResult;

            CountBytesRead(readResult.Buffer.Length);

            if (readResult.IsCompleted)
            {
                TryStop();
            }
        }

        return hasResult;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        BeginRead();
        try
        {
            ThrowIfRequestReaderClosed();
            await TryStartAsync();
            ThrowIfRequestReaderClosed();

            long bytesRead = 0;
            try
            {
                var readAwaitable = _context.RequestBodyPipe.Reader.ReadAsync(cancellationToken);

                _readResult = await StartTimingReadAsync(readAwaitable, cancellationToken);
                ThrowIfRequestReaderClosed();
                bytesRead = _readResult.Buffer.Length;
            }
            catch (ConnectionAbortedException ex)
            {
                throw new TaskCanceledException("The request was aborted", ex);
            }
            finally
            {
                // A canceled pending read must stop its timer before the application retries.
                StopTimingRead(bytesRead);
            }

            if (_readResult.IsCompleted)
            {
                TryStop();
            }

            return _readResult;
        }
        finally
        {
            EndRead();
        }
    }

    public override void Complete(Exception? exception)
    {
        _context.ReportApplicationError(exception);
        CompleteReader(_context.RequestBodyPipe.Reader);
    }

    public override void CancelPendingRead()
    {
        _context.RequestBodyPipe.Reader.CancelPendingRead();
    }

    protected override ValueTask OnStopAsync()
    {
        if (!_context.HasStartedConsumingRequestBody)
        {
            return default;
        }

        CompleteReader(_context.RequestBodyPipe.Reader);

        return default;
    }
}
