// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#pragma once

#include <windows.h>
#include <winhttp.h>

class WebSocketCloseState final
{
public:
    bool TryBeginCleanup() noexcept
    {
        return InterlockedCompareExchange(&_cleanupStarted, TRUE, FALSE) == FALSE;
    }

    static HINTERNET TakeHandle(HINTERNET& handle) noexcept
    {
        return InterlockedExchangePointer(&handle, nullptr);
    }

    template<typename TComplete>
    void Complete(HINTERNET& handle, TComplete complete)
    {
        HINTERNET claimed = TakeHandle(handle);
        if (claimed != nullptr)
        {
            // A callback that observes completion must not start another cleanup.
            InterlockedExchange(&_cleanupStarted, TRUE);
            complete(claimed);
            // The completion callback can destroy the owner.
        }
    }

private:
    volatile LONG _cleanupStarted = FALSE;
};
