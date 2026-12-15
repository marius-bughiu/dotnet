// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http2;
using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http3;

namespace Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;

/// <summary>
/// Default HttpRequest PipeReader implementation to be used by Kestrel.
/// </summary>
internal sealed class HttpRequestPipeReader : PipeReader
{
    private readonly object _readLifetimeLock = new();
    private MessageBody? _body;
    private MessageBody? _resultOwner;
    private HttpStreamState _state;
    private ExceptionDispatchInfo? _error;

    public HttpRequestPipeReader()
    {
        _state = HttpStreamState.Closed;
    }

    public override void AdvanceTo(SequencePosition consumed) => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        var resultOwner = Interlocked.Exchange(ref _resultOwner, null);
        try
        {
            using var operation = AcquireRead();
            try
            {
                (resultOwner ?? operation.Body).AdvanceTo(consumed, examined);
            }
            catch (Exception ex) when (ex is not Microsoft.AspNetCore.Http.BadHttpRequestException)
            {
                // Invalid positions leave the result outstanding for a valid retry. A size-limit
                // rejection happens after the pipe advanced, so it must release the result instead.
                if (resultOwner is not null && Interlocked.CompareExchange(ref _resultOwner, resultOwner, null) is null)
                {
                    resultOwner = null;
                }
                throw;
            }
        }
        finally
        {
            resultOwner?.EndRead();
        }
    }

    public override void CancelPendingRead()
    {
        using var operation = AcquireRead();
        operation.Body.CancelPendingRead();
    }

    public override void Complete(Exception? exception = null)
    {
        var resultOwner = Interlocked.Exchange(ref _resultOwner, null);
        try
        {
            using var operation = AcquireRead();
            (resultOwner ?? operation.Body).Complete(exception);
        }
        finally
        {
            resultOwner?.EndRead();
        }
    }

    public override async ValueTask CompleteAsync(Exception? exception = null)
    {
        var resultOwner = Interlocked.Exchange(ref _resultOwner, null);
        try
        {
            using var operation = AcquireRead();
            await (resultOwner ?? operation.Body).CompleteAsync(exception);
        }
        finally
        {
            resultOwner?.EndRead();
        }
    }

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        var operation = AcquireRead(cancellationToken);
        if (operation.Owner is null)
        {
            return operation.Body.ReadAsync(cancellationToken);
        }

        return ReadAndRetainResultAsync(operation.Owner, cancellationToken);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadResult> ReadAndRetainResultAsync(MessageBody owner, CancellationToken cancellationToken)
    {
        try
        {
            var result = await owner.ReadAsync(cancellationToken);
            RetainResult(owner);
            return result;
        }
        catch
        {
            owner.EndRead();
            throw;
        }
    }

    public override bool TryRead(out ReadResult result)
    {
        var operation = AcquireRead();
        try
        {
            if (operation.Body.TryRead(out result))
            {
                RetainResult(operation.Owner);
                return true;
            }
        }
        catch
        {
            operation.Dispose();
            throw;
        }

        operation.Dispose();
        return false;
    }

    private void RetainResult(MessageBody? owner)
    {
        if (owner is not null)
        {
            // Transfer this operation's ownership to the returned buffer until AdvanceTo or Complete.
            // A subsequent successful read may supersede a canceled or completed result.
            Interlocked.Exchange(ref _resultOwner, owner)?.EndRead();
        }
    }

    protected override async ValueTask<ReadResult> ReadAtLeastAsyncCore(int minimumSize, CancellationToken cancellationToken)
    {
        using var operation = AcquireRead(cancellationToken);
        return await base.ReadAtLeastAsyncCore(minimumSize, cancellationToken);
    }

    public override Task CopyToAsync(Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken)
            : CopyToStreamAsync(destination, cancellationToken);
    }

    private async Task CopyToStreamAsync(Stream destination, CancellationToken cancellationToken)
    {
        using var operation = AcquireRead(cancellationToken);
        await base.CopyToAsync(destination, cancellationToken);
    }

    public override Task CopyToAsync(PipeWriter destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return cancellationToken.IsCancellationRequested
            ? Task.FromCanceled(cancellationToken)
            : CopyToPipeAsync(destination, cancellationToken);
    }

    private async Task CopyToPipeAsync(PipeWriter destination, CancellationToken cancellationToken)
    {
        using var operation = AcquireRead(cancellationToken);
        await base.CopyToAsync(destination, cancellationToken);
    }

    internal ReadOperation AcquireRead(CancellationToken cancellationToken = default)
    {
        lock (_readLifetimeLock)
        {
            ValidateState(cancellationToken);
            // Capture and pin the same body before shutdown can detach it. Invoke the body outside
            // this lock because its protocol or pipe callbacks can synchronously reenter shutdown.
            var body = _body!;
            var owner = body is Http2MessageBody or Http3MessageBody ? body : null;
            owner?.BeginRead();
            return new ReadOperation(body, owner);
        }
    }

    internal readonly struct ReadOperation(MessageBody body, MessageBody? owner) : IDisposable
    {
        public MessageBody Body { get; } = body;
        public MessageBody? Owner { get; } = owner;
        public void Dispose() => Owner?.EndRead();
    }

    public void StartAcceptingReads(MessageBody body)
    {
        lock (_readLifetimeLock)
        {
            // Only start if not aborted
            if (_state == HttpStreamState.Closed)
            {
                _body = body;
                _state = HttpStreamState.Open;
            }
        }
    }

    public void StopAcceptingReads()
    {
        // Can't use dispose (or close) as can be disposed too early by user code
        // As exampled in EngineTests.ZeroContentLengthNotSetAutomaticallyForCertainStatusCodes
        lock (_readLifetimeLock)
        {
            _state = HttpStreamState.Closed;
            _body = null;
        }
    }

    public void Abort(Exception? error = null)
    {
        // If the request is aborted, we throw a TaskCanceledException instead,
        // unless error is not null, in which case we throw it.

        if (error is not null)
        {
            _error ??= ExceptionDispatchInfo.Capture(error);
        }
        else
        {
            // Do not change state if there is an error because we don't want to throw a TaskCanceledException
            // and we do not want to introduce any memory barriers at this layer. This is just for reporting errors
            // early when we know the transport will fail.
            _state = HttpStreamState.Aborted;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ValidateState(CancellationToken cancellationToken = default)
    {
        switch (_state)
        {
            case HttpStreamState.Open:
                cancellationToken.ThrowIfCancellationRequested();
                break;
            case HttpStreamState.Closed:
                ThrowObjectDisposedException();
                break;
            case HttpStreamState.Aborted:
                ThrowTaskCanceledException();
                break;
        }

        // Abort errors are always terminal. We don't use _state to see if there is an error
        // because we don't want to be forced to synchronize. This is best effort. The transport should
        // report the same error we aborted it with if the read gets that far.
        _error?.Throw();

        static void ThrowObjectDisposedException() => throw new ObjectDisposedException(nameof(HttpRequestStream));
        static void ThrowTaskCanceledException() => throw new TaskCanceledException();
    }
}
