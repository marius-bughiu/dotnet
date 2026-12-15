// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Microsoft.Diagnostics.DebugServices;
using Microsoft.Diagnostics.DebugServices.Implementation;
using SOS.Hosting;
using Xunit;

namespace DbgShim.UnitTests
{
    public class LibraryProviderShutdownTests
    {
        [Fact]
        public void DestroyNotifiesTheSymbolHost()
        {
            var provider = new LibraryProviderWrapper(OSPlatform.Windows, ImmutableArray<byte>.Empty, null, null);
            IHost host = provider;
            bool fired = false;
            try
            {
                _ = new SymbolService(host);
                host.OnShutdownEvent.RegisterOneShot(() => fired = true);
            }
            finally
            {
                Marshal.Release(provider.ILibraryProvider);
            }
            Assert.True(fired);
        }
    }
}
