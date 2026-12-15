// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#include "stdafx.h"
#include <thread>
#include "../OutOfProcessRequestHandler/websocketclosestate.h"

TEST(WebSocketCloseTests, ReentrantCompletionUsesTheHandleOnlyOnce)
{
    WebSocketCloseState state;
    int token = 0;
    HINTERNET handle = &token;
    int callbacks = 0;

    state.Complete(handle, [&](HINTERNET claimed)
    {
        ++callbacks;
        EXPECT_EQ(&token, claimed);
        EXPECT_FALSE(state.TryBeginCleanup());
        EXPECT_EQ(nullptr, WebSocketCloseState::TakeHandle(handle));
        state.Complete(handle, [&](HINTERNET) { ++callbacks; });
    });

    EXPECT_EQ(1, callbacks);
}

TEST(WebSocketCloseTests, ConcurrentCleanupCannotClaimTheCompletingHandle)
{
    WebSocketCloseState state;
    int token = 0;
    HINTERNET handle = &token;
    bool callbackRan = false;
    bool cleanupClaimed = true;
    HINTERNET secondHandle = &token;
    bool secondCallbackRan = false;

    state.Complete(handle, [&](HINTERNET claimed)
    {
        EXPECT_EQ(&token, claimed);
        callbackRan = true;
        // Hold the original completion open until the other thread finishes.
        std::thread other([&]()
        {
            cleanupClaimed = state.TryBeginCleanup();
            secondHandle = WebSocketCloseState::TakeHandle(handle);
            state.Complete(handle, [&](HINTERNET) { secondCallbackRan = true; });
        });
        other.join();
    });

    EXPECT_TRUE(callbackRan);
    EXPECT_FALSE(cleanupClaimed);
    EXPECT_EQ(nullptr, secondHandle);
    EXPECT_FALSE(secondCallbackRan);
}

TEST(WebSocketCloseTests, PreviouslyRequestedCleanupStillFinishesExactlyOnce)
{
    WebSocketCloseState state;
    int token = 0;
    HINTERNET handle = &token;
    ASSERT_TRUE(state.TryBeginCleanup());
    EXPECT_FALSE(state.TryBeginCleanup());
    int callbacks = 0;

    auto complete = [&](HINTERNET claimed)
    {
        EXPECT_EQ(&token, claimed);
        ++callbacks;
    };
    state.Complete(handle, complete);
    state.Complete(handle, complete);

    EXPECT_EQ(1, callbacks);
    EXPECT_EQ(nullptr, handle);
}
