// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Diagnostics.DebugServices.Implementation;
using Microsoft.FileFormats.PE;
using Microsoft.SymbolStore;
using Microsoft.SymbolStore.KeyGenerators;
using Xunit;

namespace Microsoft.Diagnostics.DebugServices.UnitTests
{
    public class LocalAssetTests
    {
        [Theory]
        [InlineData(DriveType.Fixed, true)]
        [InlineData(DriveType.Removable, true)]
        [InlineData(DriveType.Network, false)]
        [InlineData(DriveType.Unknown, false)]
        [InlineData(DriveType.NoRootDirectory, false)]
        public void UsesDriveClassificationBeforeLookingForLocalAssets(DriveType type, bool accepted)
        {
            Assert.Equal(accepted, PathUtilities.IsLocalWindowsDrivePath(@"Z:\fixture", root =>
            {
                Assert.Equal(@"Z:\", root);
                return type;
            }));
        }

        [Theory]
        [InlineData(FileAttributes.Directory, FileAttributes.Normal, true, 2)]
        [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint, FileAttributes.Normal, false, 1)]
        [InlineData(FileAttributes.Directory, FileAttributes.ReparsePoint, false, 2)]
        public void InspectsOrdinaryComponentsInOrder(FileAttributes directory, FileAttributes file, bool expected, int expectedCount)
        {
            const string parent = @"C:\fixture";
            const string path = parent + @"\library.dll";
            var calls = new List<string>();
            Assert.Equal(expected, PathUtilities.HasSafeWindowsComponents(path, component =>
            {
                calls.Add(component);
                return component == parent ? directory : file;
            }));
            Assert.Equal(expectedCount, calls.Count);
            Assert.Equal(parent, calls[0]);
            if (expectedCount > 1)
            {
                Assert.Equal(path, calls[1]);
            }
        }

        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("name.")]
        [InlineData("name ")]
        [InlineData("name:part")]
        public void RequiresLiteralWindowsComponentNamesBeforeReadingAttributes(string component)
        {
            string path = @"C:\fixture\" + component;
            var calls = new List<string>();
            Assert.False(PathUtilities.HasSafeWindowsComponents(path, candidate =>
            {
                calls.Add(candidate);
                return FileAttributes.Directory;
            }));
            Assert.Equal(new[] { @"C:\fixture" }, calls);
        }

        [Fact]
        public void MissingWindowsCandidatesAreAllowed()
        {
            const string path = @"C:\fixture";
            Assert.True(PathUtilities.HasSafeWindowsComponents(path, _ => throw new FileNotFoundException()));
            Assert.True(PathUtilities.HasSafeWindowsComponents(path, _ => throw new DirectoryNotFoundException()));
        }

        [Fact]
        public void UninspectableWindowsCandidatesAreRejected()
        {
            const string path = @"C:\fixture";
            Assert.False(PathUtilities.HasSafeWindowsComponents(path, _ => throw new UnauthorizedAccessException()));
            Assert.False(PathUtilities.HasSafeWindowsComponents(path, _ => throw new IOException()));
            Assert.False(PathUtilities.HasSafeWindowsComponents(path, _ => throw new ArgumentException()));
            Assert.False(PathUtilities.HasSafeWindowsComponents(path, _ => throw new NotSupportedException()));
        }

        [Fact]
        public void ResolvesTemporaryDirectoryUsingHostRules()
        {
            const string directory = "symbol-staging";
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                Assert.Null(StagedSymbolFiles.ResolveStagingDirectory(directory));
            }
            else
            {
                Assert.Equal(Path.GetFullPath(directory), StagedSymbolFiles.ResolveStagingDirectory(directory));
            }
        }

        [Fact]
        public void StagedSymbolsAreReusedAndRemovedOnShutdown()
        {
            var shutdown = new ServiceEvent();
            var staging = new StagedSymbolFiles(shutdown);
            using var store = new SOS.DirectorySymbolStore(Tracer.Instance, null, NewLocalFixturePath());
            using var source = new MemoryStream(new byte[] { 1, 2, 3 });
            var key = new SymbolStoreKey("v1", "library.pdb");
            var other = new SymbolStoreKey("v2", "library.pdb");
            string first = staging.GetOrCreate(store, key, source);
            string second;
            try
            {
                Assert.Equal(first, staging.GetExisting(store, key));
                Assert.Null(staging.GetExisting(store, other));
                Assert.Equal(first, staging.GetOrCreate(store, key, source));
                Assert.Equal(source.ToArray(), File.ReadAllBytes(first));
                source.Position = 0;
                second = staging.GetOrCreate(store, other, source);
                Assert.NotEqual(first, second);
                Assert.Equal(source.ToArray(), File.ReadAllBytes(second));
            }
            finally
            {
                shutdown.Fire();
            }
            Assert.Null(staging.GetExisting(store, key));
            Assert.False(File.Exists(first));
            Assert.False(File.Exists(second));
            Assert.Null(staging.GetOrCreate(store, key, source));
        }

        [Fact]
        public void StagedPathsKeepDifferentPdbChecksumRequestsSeparate()
        {
            var host = new SymbolServiceTests();
            var service = new SymbolService(host);
            string directory = NewLocalFixturePath();
            service.AddAutomaticDirectoryPath(directory);
            SymbolStoreKey identity = PEFileKeyGenerator.GetKey("library.pdb", 1, 16);
            var first = new PdbChecksum("SHA256", new byte[] { 1 });
            var second = new PdbChecksum("SHA256", new byte[] { 2 });
            var sameBytesOtherAlgorithm = new PdbChecksum("SHA512", new byte[] { 1 });
            SymbolStoreKey With(params PdbChecksum[] checksums) =>
                new SymbolStoreKey(identity.Index, identity.FullPathName, pdbChecksums: checksums);
            try
            {
                using var firstSource = new MemoryStream(new byte[] { 1 });
                using var secondSource = new MemoryStream(new byte[] { 2 });
                string firstPath = service.StagedFiles.GetOrCreate(service.CurrentStore, With(first), firstSource);
                Assert.NotNull(firstPath);
                Assert.Equal(firstPath, service.DownloadFile(With(first)));
                Assert.Null(service.DownloadFile(With(second)));
                Assert.Null(service.DownloadFile(With(sameBytesOtherAlgorithm)));
                Assert.Null(service.DownloadFile(identity));

                string secondPath = service.StagedFiles.GetOrCreate(service.CurrentStore, With(second), secondSource);
                Assert.NotNull(secondPath);
                Assert.NotEqual(firstPath, secondPath);
                Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(secondPath));
                Assert.Equal(firstPath, service.DownloadFile(With(first)));
                Assert.Equal(secondPath, service.DownloadFile(With(second)));
            }
            finally
            {
                ((ServiceEvent)host.OnShutdownEvent).Fire();
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AutomaticDirectoryChecksTheCandidateBeforeItsProviderOpensIt(bool accepted)
        {
            string module = typeof(LocalAssetTests).Assembly.Location;
            string directory = Path.GetDirectoryName(module);
            using FileStream stream = File.OpenRead(module);
            using var reader = new PEReader(stream);
            SymbolStoreKey key = PEFileKeyGenerator.GetKey(Path.GetFileName(module),
                unchecked((uint)reader.PEHeaders.CoffHeader.TimeDateStamp), (uint)reader.PEHeaders.PEHeader.SizeOfImage);
            var checks = new List<string>();
            using var store = new AutomaticDirectorySymbolStore(Tracer.Instance, null, directory, path =>
            {
                checks.Add(path);
                return accepted;
            });
            using SymbolStoreFile file = await store.GetFile(key, CancellationToken.None);
            Assert.Equal(new[] { module }, checks);
            if (accepted)
            {
                Assert.NotNull(file);
                Assert.Equal(module, file.FileName);
            }
            else
            {
                Assert.Null(file);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ChangingDirectoriesUsesTheNewStoreAndPreservesOutstandingFiles(bool disableFirst)
        {
            var host = new SymbolServiceTests();
            var service = new SymbolService(host);
            string module = typeof(LocalAssetTests).Assembly.Location;
            string name = Path.GetFileName(module);
            using FileStream stream = File.OpenRead(module);
            using var reader = new PEReader(stream);
            SymbolStoreKey key = PEFileKeyGenerator.GetKey(name,
                unchecked((uint)reader.PEHeaders.CoffHeader.TimeDateStamp), (uint)reader.PEHeaders.PEHeader.SizeOfImage);
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            string first = Directory.CreateDirectory(Path.Combine(directory, "first")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(directory, "second")).FullName;
            string staged = null;
            try
            {
                service.AddDirectoryPath(first);
                using var original = new MemoryStream(new byte[] { 1, 2, 3 });
                staged = service.StagedFiles.GetOrCreate(service.CurrentStore, key, original);
                Assert.NotNull(staged);
                Assert.Equal(staged, service.DownloadFile(key));
                service.AddDirectoryPath(first);
                Assert.Equal(staged, service.DownloadFile(key));

                if (disableFirst)
                {
                    service.DisableSymbolStore();
                    Assert.Null(service.DownloadFile(key));
                }
                // Reopening the same directory creates a different provider instance whose
                // path compares equal. Prepending a different directory changes search priority.
                string selected = disableFirst ? first : second;
                string replacement = Path.Combine(selected, name);
                File.Copy(module, replacement);
                service.AddDirectoryPath(selected);
                Assert.Equal(replacement, service.DownloadFile(key));
                Assert.Equal(original.ToArray(), File.ReadAllBytes(staged));
            }
            finally
            {
                ((ServiceEvent)host.OnShutdownEvent).Fire();
                Directory.Delete(directory, recursive: true);
            }
            Assert.False(File.Exists(staged));
        }

        [Fact]
        public void DownloadFileUsesTheStagedCopyWhenTheLocalProviderHasNoEntry()
        {
            var host = new SymbolServiceTests();
            var service = new SymbolService(host);
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                service.AddDirectoryPath(directory);
                SymbolStoreKey key = PEFileKeyGenerator.GetKey("library.dll", 1, 16);
                Assert.Null(service.DownloadFile(key));
                using var source = new MemoryStream(new byte[] { 1, 2, 3 });
                string staged = service.StagedFiles.GetOrCreate(service.CurrentStore, key, source);
                Assert.NotNull(staged);
                Assert.Equal(staged, service.DownloadFile(key));
            }
            finally
            {
                ((ServiceEvent)host.OnShutdownEvent).Fire();
                Directory.Delete(directory);
            }
        }

        private static string NewLocalFixturePath()
        {
            string root = Path.DirectorySeparatorChar == '\\' ? Path.GetPathRoot(Environment.SystemDirectory) : "/";
            return Path.Combine(root, Guid.NewGuid().ToString("N"));
        }

        [Fact]
        public void ExplicitRuntimeDirectorySelectsLocalAssetByFileName()
        {
            string directory = NewLocalFixturePath();
            Assert.Equal(Path.Combine(directory, "dac.dll"),
                Implementation.Runtime.GetLocalCandidatePath("symbols/dac.dll", directory, null));
        }

        [Fact]
        public void LocalRuntimeModuleSuppliesDefaultDirectory()
        {
            string directory = NewLocalFixturePath();
            Assert.Equal(Path.Combine(directory, "dac.dll"),
                Implementation.Runtime.GetLocalCandidatePath("dac.dll", null, Path.Combine(directory, "coreclr.dll")));
        }

        [Fact]
        public void LocalAssemblySuppliesDirectoryForPdbFileName()
        {
            string directory = NewLocalFixturePath();
            Assert.Equal(Path.Combine(directory, "library.pdb"),
                SymbolService.GetLocalPdbPath(Path.Combine(directory, "library.dll"), "obj/library.pdb"));
            Assert.Null(SymbolService.GetLocalPdbPath("library.dll", "library.pdb"));
        }

        [Theory]
        [InlineData(@"\\")]
        [InlineData(@"//")]
        [InlineData(@"/\")]
        [InlineData(@"\/")]
        [InlineData(@"\\?\")]
        [InlineData(@"C:folder")]
        public void NonLocalRootsAreRejectedBeforeAssetSelection(string root)
        {
            string local = NewLocalFixturePath();
            Assert.False(PathUtilities.IsSafeAbsoluteLocalPath(root));
            Assert.Null(Implementation.Runtime.GetLocalCandidatePath("dac.dll", root, Path.Combine(local, "coreclr.dll")));
            Assert.Null(Implementation.Runtime.GetLocalCandidatePath("dac.dll", null, root));
            Assert.Null(SymbolService.GetLocalPdbPath(root, "library.pdb"));
        }

        [Fact]
        public void RelativeModuleNamesDoNotSelectAWorkingDirectory()
        {
            Assert.Null(Implementation.Runtime.GetLocalCandidatePath("dac.dll", null, "coreclr.dll"));
        }
    }
}
