// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;

internal abstract class MessageBody
{
    private static readonly MessageBody _zeroContentLengthClose = new ZeroContentLengthMessageBody(keepAlive: false);
    private static readonly MessageBody _zeroContentLengthKeepAlive = new ZeroContentLengthMessageBody(keepAlive: true);

    private readonly HttpProtocol _context;

    private bool _send100Continue = true;
    private long _observedBytes;
    // A read can finish after the application has returned and StopAsync has run.
    private readonly object _timingLock = new();
    private bool _stopped;
    private int _pendingReads;

    // Stream pooling must account for the entire asynchronous read, from a pending 100-continue through copying and advancing its buffer.
    internal bool HasPendingRead => Volatile.Read(ref _pendingReads) != 0;

    private volatile bool _readerClosed;
    private PipeReader? _readerToComplete;

    internal void BeginRead()
    {
        lock (_timingLock)
        {
            _pendingReads++;
        }
    }

    internal void EndRead()
    {
        PipeReader reader;
        lock (_timingLock)
        {
            Debug.Assert(_pendingReads > 0);
            if (_pendingReads != 1 || _readerToComplete is null)
            {
                _pendingReads--;
                return;
            }

            // Keep the final reference visible to the stream pool until the pipe has
            // returned its segments. Pipe callbacks must run outside this lock.
            reader = _readerToComplete;
            _readerToComplete = null;
        }

        try
        {
            reader.Complete();
        }
        finally
        {
            lock (_timingLock)
            {
                _pendingReads--;
            }
        }
    }

    internal void CompleteReader(PipeReader reader)
    {
        // Stream shutdown can precede the first read starting its timer.
        TryStop();

        bool wakeReader;
        lock (_timingLock)
        {
            if (_readerClosed)
            {
                return;
            }

            _readerClosed = true;
            _readerToComplete = reader;
            // Keep cancellation itself inside the reader lifetime. The callback can
            // release a pending read synchronously, including the last buffer owner.
            wakeReader = _pendingReads++ != 0;
        }

        try
        {
            if (wakeReader)
            {
                reader.CancelPendingRead();
            }
        }
        finally
        {
            EndRead();
        }
    }

    protected void ThrowIfRequestReaderClosed()
    {
        if (_readerClosed)
        {
            throw new InvalidOperationException("Reading is not allowed after the reader was completed.");
        }
    }

    private bool _timingEnabled;
    private bool _backpressure;
    protected long _alreadyTimedBytes;
    protected long _examinedUnconsumedBytes;

    protected MessageBody(HttpProtocol context)
    {
        _context = context;
    }

    public static MessageBody ZeroContentLengthClose => _zeroContentLengthClose;

    public static MessageBody ZeroContentLengthKeepAlive => _zeroContentLengthKeepAlive;

    public bool RequestKeepAlive { get; protected set; }

    public bool RequestUpgrade { get; protected set; }

    public bool ExtendedConnect { get; protected set; }

    public HttpProtocol Context => _context;

    public virtual bool IsEmpty => false;

    protected KestrelTrace Log => _context.ServiceContext.Log;

    public abstract ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default);

    public abstract bool TryRead(out ReadResult readResult);

    public void AdvanceTo(SequencePosition consumed)
    {
        AdvanceTo(consumed, consumed);
    }

    public abstract void AdvanceTo(SequencePosition consumed, SequencePosition examined);

    public abstract void CancelPendingRead();

    public abstract void Complete(Exception? exception);

    public virtual ValueTask CompleteAsync(Exception? exception)
    {
        Complete(exception);
        return default;
    }

    public virtual Task ConsumeAsync()
    {
        Task startTask = TryStartAsync();
        if (!startTask.IsCompletedSuccessfully)
        {
            return ConsumeAwaited(startTask);
        }

        return OnConsumeAsync();
    }

    private async Task ConsumeAwaited(Task startTask)
    {
        await startTask;
        await OnConsumeAsync();
    }

    public virtual ValueTask StopAsync()
    {
        TryStop();

        return OnStopAsync();
    }

    protected virtual Task OnConsumeAsync() => Task.CompletedTask;

    protected virtual ValueTask OnStopAsync() => default;

    public virtual void Reset()
    {
        Debug.Assert(!HasPendingRead);
        Debug.Assert(_readerToComplete is null);
        _readerClosed = false;
        _send100Continue = true;
        _observedBytes = 0;
        _stopped = false;
        _timingEnabled = false;
        _backpressure = false;
        _alreadyTimedBytes = 0;
        _examinedUnconsumedBytes = 0;
    }

    protected ValueTask<FlushResult> TryProduceContinueAsync()
    {
        if (_send100Continue)
        {
            _send100Continue = false;
            return _context.HttpResponseControl.ProduceContinueAsync();
        }

        return default;
    }

    protected Task TryStartAsync()
    {
        if (_context.HasStartedConsumingRequestBody)
        {
            return Task.CompletedTask;
        }

        OnReadStarting();
        _context.HasStartedConsumingRequestBody = true;

        if (!RequestUpgrade && !ExtendedConnect)
        {
            // Accessing TraceIdentifier will lazy-allocate a string ID.
            // Don't access TraceIdentifer unless logging is enabled.
            if (Log.IsEnabled(LogLevel.Debug))
            {
                Log.RequestBodyStart(_context.ConnectionIdFeature, _context.TraceIdentifier);
            }

            if (_context.MinRequestBodyDataRate != null)
            {
                lock (_timingLock)
                {
                    if (!_stopped)
                    {
                        _context.TimeoutControl.StartRequestBody(_context, _context.MinRequestBodyDataRate);
                        _timingEnabled = true;
                    }
                }
            }
        }

        return OnReadStartedAsync();
    }

    protected void TryStop()
    {
        lock (_timingLock)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            if (_timingEnabled)
            {
                StopPendingReadTiming();
                _context.TimeoutControl.StopRequestBody(_context);
                _timingEnabled = false;
            }
        }

        // Accessing TraceIdentifier will lazy-allocate a string ID.
        if (!RequestUpgrade && !ExtendedConnect && Log.IsEnabled(LogLevel.Debug))
        {
            Log.RequestBodyDone(_context.ConnectionIdFeature, _context.TraceIdentifier);
        }
    }

    protected virtual void OnReadStarting()
    {
    }

    protected virtual Task OnReadStartedAsync()
    {
        return Task.CompletedTask;
    }

    protected void AddAndCheckObservedBytes(long observedBytes)
    {
        _observedBytes += observedBytes;

        var maxRequestBodySize = _context.MaxRequestBodySize;
        if (_observedBytes > maxRequestBodySize)
        {
            _context.DisableHttp1KeepAlive();
            KestrelBadHttpRequestException.Throw(RequestRejectionReason.RequestBodyTooLarge, maxRequestBodySize.GetValueOrDefault().ToString(CultureInfo.InvariantCulture));
        }
    }

    protected ValueTask<ReadResult> StartTimingReadAsync(ValueTask<ReadResult> readAwaitable, CancellationToken cancellationToken)
    {
        if (!readAwaitable.IsCompleted)
        {
            ValueTask<FlushResult> continueTask = TryProduceContinueAsync();
            if (!continueTask.IsCompletedSuccessfully)
            {
                return StartTimingReadAwaited(continueTask, readAwaitable, cancellationToken);
            }
            else
            {
                continueTask.GetAwaiter().GetResult();
            }

            StartPendingReadTiming();
        }

        return readAwaitable;
    }

    protected async ValueTask<ReadResult> StartTimingReadAwaited(ValueTask<FlushResult> continueTask, ValueTask<ReadResult> readAwaitable, CancellationToken cancellationToken)
    {
        await continueTask;

        StartPendingReadTiming();
        return await readAwaitable;
    }

    private void StartPendingReadTiming()
    {
        lock (_timingLock)
        {
            if (_timingEnabled)
            {
                _context.TimeoutControl.StartTimingRead(_context);
                _backpressure = true;
            }
        }
    }

    protected void CountBytesRead(long bytesInReadResult)
    {
        var numFirstSeenBytes = bytesInReadResult - _alreadyTimedBytes;

        if (numFirstSeenBytes > 0)
        {
            _context.TimeoutControl.BytesRead(_context, numFirstSeenBytes);
        }
    }

    protected void StopTimingRead(long bytesInReadResult)
    {
        lock (_timingLock)
        {
            if (!_stopped)
            {
                CountBytesRead(bytesInReadResult);
                StopPendingReadTiming();
            }
        }
    }

    private void StopPendingReadTiming()
    {
        Debug.Assert(Monitor.IsEntered(_timingLock));
        if (_backpressure)
        {
            _backpressure = false;
            _context.TimeoutControl.StopTimingRead(_context);
        }
    }

    protected long TrackConsumedAndExaminedBytes(ReadResult readResult, SequencePosition consumed, SequencePosition examined, PipeReader? reader = null)
    {
        // This code path is fairly hard to understand so let's break it down with an example
        // ReadAsync returns a ReadResult of length 50.
        // Advance(25, 40). The examined length would be 40 and consumed length would be 25.
        // _totalExaminedInPreviousReadResult starts at 0. newlyExamined is 40.
        // OnDataRead is called with length 40.
        // _totalExaminedInPreviousReadResult is now 40 - 25 = 15.

        // The next call to ReadAsync returns 50 again
        // Advance(5, 5) is called
        // newlyExamined is 5 - 15, or -10.
        // Update _totalExaminedInPreviousReadResult to 10 as we consumed 5.

        // The next call to ReadAsync returns 50 again
        // _totalExaminedInPreviousReadResult is 10
        // Advance(50, 50) is called
        // newlyExamined = 50 - 10 = 40
        // _totalExaminedInPreviousReadResult is now 50
        // _totalExaminedInPreviousReadResult is finally 0 after subtracting consumedLength.

        long examinedLength, consumedLength, totalLength;

        if (consumed.Equals(examined))
        {
            examinedLength = readResult.Buffer.Slice(readResult.Buffer.Start, examined).Length;
            consumedLength = examinedLength;
        }
        else
        {
            consumedLength = readResult.Buffer.Slice(readResult.Buffer.Start, consumed).Length;
            examinedLength = consumedLength + readResult.Buffer.Slice(consumed, examined).Length;
        }

        if (examined.Equals(readResult.Buffer.End))
        {
            totalLength = examinedLength;
        }
        else
        {
            totalLength = readResult.Buffer.Length;
        }

        // HTTP/2 and HTTP/3 advance the request pipe here. Compute lengths while the buffer
        // is live, but only commit accounting once the pipe has accepted both positions.
        reader?.AdvanceTo(consumed, examined);

        var newlyExaminedBytes = examinedLength - _examinedUnconsumedBytes;
        _examinedUnconsumedBytes += newlyExaminedBytes - consumedLength;
        _alreadyTimedBytes = totalLength - consumedLength;

        return newlyExaminedBytes;
    }
}
