// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#if NET8_0_OR_GREATER
using System.IO;
using System.Runtime.InteropServices;
using NuGet.Test.Utility;
using Xunit;

namespace NuGet.Packaging.Test
{
    public class NuGetExtractionFileIOTests
    {
        private const int GetDescriptorFlags = 1;
        private const int CloseOnExec = 1;

        [PlatformFact(Platform.Darwin, Platform.Linux)]
        public void CreateFile_OnUnix_WritesContentWithCloseOnExec()
        {
            using var directory = TestDirectory.Create();
            string path = Path.Combine(directory, "package-entry");
            using (FileStream stream = NuGetExtractionFileIO.CreateFile(path))
            {
                int flags = GetFileControlFlags(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), GetDescriptorFlags);
                Assert.NotEqual(-1, flags);
                Assert.Equal(CloseOnExec, flags & CloseOnExec);
                stream.WriteByte(42);
            }

            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(path));
        }

        [DllImport("libc", EntryPoint = "fcntl")]
        private static extern int GetFileControlFlags(int fd, int command);
    }
}
#endif
