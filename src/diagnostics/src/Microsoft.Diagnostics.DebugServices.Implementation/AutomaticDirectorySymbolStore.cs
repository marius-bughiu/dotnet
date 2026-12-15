// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SymbolStore;
using SOS;

namespace Microsoft.Diagnostics.DebugServices.Implementation
{
    internal sealed class AutomaticDirectorySymbolStore : DirectorySymbolStore
    {
        private readonly Func<string, bool> _isLocal;

        internal AutomaticDirectorySymbolStore(ITracer tracer, SymbolStore.SymbolStores.SymbolStore backingStore, string directory,
            Func<string, bool> isLocal) : base(tracer, backingStore, directory)
        {
            _isLocal = isLocal;
        }

        protected override Task<SymbolStoreFile> GetFileInner(SymbolStoreKey key, CancellationToken token)
        {
            // DirectorySymbolStore opens this exact candidate before returning it to SymbolService.
            string name = Path.GetFileName(key.FullPathName);
            if (string.IsNullOrEmpty(name) || name is "." or ".." || Path.IsPathRooted(name) ||
                !_isLocal(Path.Combine(Directory, name)))
            {
                return Task.FromResult<SymbolStoreFile>(null);
            }
            return base.GetFileInner(key, token);
        }
    }
}
