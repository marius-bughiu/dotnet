// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.SymbolStore;
using Store = Microsoft.SymbolStore.SymbolStores.SymbolStore;

namespace Microsoft.Diagnostics.DebugServices.Implementation
{
    internal sealed class StagedSymbolFiles
    {
        // Stores define value equality by their own path or URL. Staging belongs to the exact
        // provider chain that supplied the file, including its backing stores.
        private readonly ConditionalWeakTable<Store, Dictionary<(string Index, string Checksums), string>> _entries = new();
        private readonly List<string> _ownedPaths = new();
        private bool _shutdown;

        internal StagedSymbolFiles(IServiceEvent shutdown)
        {
            shutdown.RegisterOneShot(Cleanup);
        }

        internal string GetExisting(Store store, SymbolStoreKey key)
        {
            lock (_ownedPaths)
            {
                return GetExistingUnderLock(store, GetCacheKey(key));
            }
        }

        private static (string Index, string Checksums) GetCacheKey(SymbolStoreKey key)
        {
            // The provider validates a PDB against the requested checksums. Reuse its result only
            // for the same constraints. Encoding each field preserves unambiguous boundaries.
            IEnumerable<string> checksums = key.PdbChecksums.Select(checksum =>
                Convert.ToBase64String(Encoding.UTF8.GetBytes(checksum.AlgorithmName)) + ":" +
                Convert.ToBase64String(checksum.Checksum));
            return (key.Index, string.Join(";", checksums.OrderBy(value => value, StringComparer.Ordinal)));
        }

        private string GetExistingUnderLock(Store store, (string Index, string Checksums) cacheKey) =>
            !_shutdown && _entries.TryGetValue(store, out Dictionary<(string Index, string Checksums), string> entries) &&
            entries.TryGetValue(cacheKey, out string path) && PathUtilities.IsSafeAbsoluteLocalPath(path) && File.Exists(path) ? path : null;

        internal static string ResolveStagingDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || PathUtilities.IsRemoteOrDevicePath(directory))
            {
                return null;
            }
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Unix permits TMPDIR to name a directory relative to the process working directory.
                directory = Path.GetFullPath(directory);
            }
            return PathUtilities.IsSafeAbsoluteLocalPath(directory) ? directory : null;
        }

        internal string GetOrCreate(Store store, SymbolStoreKey key, Stream source)
        {
            lock (_ownedPaths)
            {
                if (_shutdown)
                {
                    return null;
                }
                (string Index, string Checksums) cacheKey = GetCacheKey(key);
                string existing = GetExistingUnderLock(store, cacheKey);
                if (existing != null)
                {
                    return existing;
                }

                string directory = ResolveStagingDirectory(Path.GetTempPath());
                if (directory is null)
                {
                    Trace.TraceError("Invalid local symbol staging directory.");
                    return null;
                }

                string path = Path.Combine(directory, Path.GetRandomFileName() + "-" + PathUtilities.GetFileName(key.FullPathName));
                Stream output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (output)
                    {
                        source.CopyTo(output);
                    }
                    _ownedPaths.Add(path);
                    _entries.GetOrCreateValue(store)[cacheKey] = path;
                    return path;
                }
                catch
                {
                    Delete(path);
                    throw;
                }
            }
        }

        private void Cleanup()
        {
            lock (_ownedPaths)
            {
                _shutdown = true;
                foreach (string path in _ownedPaths)
                {
                    Delete(path);
                }
                _ownedPaths.Clear();
            }
        }

        private static void Delete(string path)
        {
            try
            {
                if (PathUtilities.IsSafeAbsoluteLocalPath(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Trace.TraceError("Could not remove staged symbol file {0}: {1}", path, ex.Message);
            }
        }
    }
}
