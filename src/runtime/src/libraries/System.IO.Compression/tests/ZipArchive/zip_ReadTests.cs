// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace System.IO.Compression.Tests
{
    public class zip_ReadTests : ZipFileTestBase
    {
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties |
            DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.NonPublicMethods |
            DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)]
        private static Type Zip64FieldType => Type.GetType("System.IO.Compression.Zip64ExtraField, System.IO.Compression", throwOnError: true)!;

        private sealed class OutOfRangeFieldReader : BinaryReader
        {
            public OutOfRangeFieldReader() : base(new MemoryStream()) { }

            public override long ReadInt64()
            {
                BaseStream.Position += sizeof(long);
                return -1;
            }
        }

        [Theory]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(false, false, true)]
        public static void Zip64SingleField_RejectsAnUnrepresentableNumericValue(bool size, bool compressed, bool offset)
        {
            // Supply a typed result directly to each field reader. No archive bytes are needed.
            using var reader = new OutOfRangeFieldReader();
            object block = Activator.CreateInstance(Zip64FieldType)!;
            MethodInfo read = Zip64FieldType.GetMethod("ReadFields", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var failure = Assert.Throws<TargetInvocationException>(() =>
                read.Invoke(block, new object[] { reader, (ushort)sizeof(long), size, compressed, offset, false }));
            Assert.IsType<InvalidDataException>(failure.InnerException);
        }

        [Theory]
        [InlineData(true, false, false, "UncompressedSize")]
        [InlineData(false, true, false, "CompressedSize")]
        [InlineData(false, false, true, "LocalHeaderOffset")]
        public static void Zip64SingleField_ReadsOrdinaryValue(bool size, bool compressed, bool offset, string property)
        {
            using var storage = new MemoryStream();
            using (var writer = new BinaryWriter(storage, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((ushort)1); // ZIP64 extended information.
                writer.Write((ushort)sizeof(long));
                writer.Write(42L);
            }

            storage.Position = 0;
            Type type = Zip64FieldType;
            object block = type.GetMethod("GetJustZip64Block")!.Invoke(null, new object[] { storage, size, compressed, offset, false })!;
            Assert.Equal(42L, (long)type.GetProperty(property)!.GetValue(block)!);
        }

        [Theory]
        [InlineData(true, true, true, true)]
        [InlineData(false, true, false, true)]
        [InlineData(true, false, true, false)]
        [InlineData(false, false, false, true)]
        public static void Zip64ExtendedFields_ReadOnlyTheRequestedValues(bool size, bool compressed, bool offset, bool disk)
        {
            using var storage = new MemoryStream();
            using (var writer = new BinaryWriter(storage, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write((ushort)1); // ZIP64 extended information.
                writer.Write((ushort)(3 * sizeof(long) + sizeof(uint)));
                writer.Write(42L);
                writer.Write(23L);
                writer.Write(17L);
                writer.Write(70_000u);
            }

            storage.Position = 0;
            Type type = Zip64FieldType;
            object block = type.GetMethod("GetJustZip64Block")!.Invoke(null, new object[] { storage, size, compressed, offset, disk })!;
            Assert.Equal(size ? (long?)42 : null, (long?)type.GetProperty("UncompressedSize")!.GetValue(block));
            Assert.Equal(compressed ? (long?)23 : null, (long?)type.GetProperty("CompressedSize")!.GetValue(block));
            Assert.Equal(offset ? (long?)17 : null, (long?)type.GetProperty("LocalHeaderOffset")!.GetValue(block));
            Assert.Equal(disk ? (uint?)70_000 : null, (uint?)type.GetProperty("StartDiskNumber")!.GetValue(block));
        }

        [Theory]
        [InlineData(0, 5L, 7L, 5L)]
        [InlineData(0, 7L, 5L, 5L)]
        [InlineData(0, 7L, 0L, 0L)]
        [InlineData(8, 7L, 5L, 7L)]
        public static void CompressedDataLength_RespectsCompressionMethod(int method, long compressed, long uncompressed, long expected)
        {
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic;
            Type methodType = typeof(ZipArchiveEntry).GetNestedType("CompressionMethodValues", Hidden)!;
            var open = typeof(ZipArchiveEntry).GetMethod("OpenCompressedDataStream", Hidden | System.Reflection.BindingFlags.Static)!;
            using var storage = new MemoryStream(new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 });
            using var stream = (Stream)open.Invoke(null, new object[] { storage, 1L, Enum.ToObject(methodType, method), compressed, uncompressed })!;
            using var result = new MemoryStream();
            stream.CopyTo(result);
            Assert.Equal(expected, result.Length);
            Assert.Equal(storage.ToArray().AsSpan(1, (int)expected).ToArray(), result.ToArray());
            Assert.Equal(-1, stream.ReadByte());
        }

        [Theory]
        [InlineData(0, ZipArchiveMode.Read)]
        [InlineData(5, ZipArchiveMode.Read)]
        [InlineData(0, ZipArchiveMode.Update)]
        [InlineData(5, ZipArchiveMode.Update)]
        public static void StoredEntry_StopsAtDeclaredLength(int size, ZipArchiveMode mode)
        {
            using var storage = new MemoryStream();
            byte[] data = new byte[size];
            using (var writer = new ZipArchive(storage, ZipArchiveMode.Create, leaveOpen: true))
            using (Stream contents = writer.CreateEntry("entry", CompressionLevel.NoCompression).Open())
            {
                contents.Write(data, 0, data.Length);
            }

            storage.Position = 0;
            using var reader = new ZipArchive(storage, mode);
            ZipArchiveEntry entry = reader.GetEntry("entry")!;
            long declaredLength = entry.Length;
            using Stream source = entry.Open();
            using var result = new MemoryStream();
            source.CopyTo(result);
            Assert.Equal(declaredLength, result.Length);
            Assert.Equal(data, result.ToArray());
            Assert.Equal(-1, source.ReadByte());
        }

        [Theory]
        [InlineData("normal.zip", "normal")]
        [InlineData("fake64.zip", "small")]
        [InlineData("empty.zip", "empty")]
        [InlineData("appended.zip", "small")]
        [InlineData("prepended.zip", "small")]
        [InlineData("emptydir.zip", "emptydir")]
        [InlineData("small.zip", "small")]
        [InlineData("unicode.zip", "unicode")]
        public static async Task ReadNormal(string zipFile, string zipFolder)
        {
            await IsZipSameAsDirAsync(zfile(zipFile), zfolder(zipFolder), ZipArchiveMode.Read);
        }

        [Theory]
        [InlineData("normal.zip", "normal")]
        [InlineData("fake64.zip", "small")]
        [InlineData("empty.zip", "empty")]
        [InlineData("appended.zip", "small")]
        [InlineData("prepended.zip", "small")]
        [InlineData("emptydir.zip", "emptydir")]
        [InlineData("small.zip", "small")]
        [InlineData("unicode.zip", "unicode")]
        public static async Task TestStreamingRead(string zipFile, string zipFolder)
        {
            using (var stream = await StreamHelpers.CreateTempCopyStream(zfile(zipFile)))
            {
                Stream wrapped = new WrappedStream(stream, true, false, false, null);
                IsZipSameAsDir(wrapped, zfolder(zipFolder), ZipArchiveMode.Read, requireExplicit: true, checkTimes: true);
                Assert.False(wrapped.CanRead, "Wrapped stream should be closed at this point"); //check that it was closed
            }
        }

        [Fact]
        public static async Task ReadStreamOps()
        {
            using (ZipArchive archive = new ZipArchive(await StreamHelpers.CreateTempCopyStream(zfile("normal.zip")), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry e in archive.Entries)
                {
                    using (Stream s = e.Open())
                    {
                        Assert.True(s.CanRead, "Can read to read archive");
                        Assert.False(s.CanWrite, "Can't write to read archive");
                        Assert.False(s.CanSeek, "Can't seek on archive");
                        Assert.Equal(LengthOfUnseekableStream(s), e.Length); //"Length is not correct on unseekable stream"
                    }
                }
            }
        }

        [Fact]
        public static async Task ReadInterleaved()
        {
            using (ZipArchive archive = new ZipArchive(await StreamHelpers.CreateTempCopyStream(zfile("normal.zip"))))
            {
                ZipArchiveEntry e1 = archive.GetEntry("first.txt");
                ZipArchiveEntry e2 = archive.GetEntry("notempty/second.txt");

                //read all of e1 and e2's contents
                byte[] e1readnormal = new byte[e1.Length];
                byte[] e2readnormal = new byte[e2.Length];
                byte[] e1interleaved = new byte[e1.Length];
                byte[] e2interleaved = new byte[e2.Length];

                using (Stream e1s = e1.Open())
                {
                    ReadBytes(e1s, e1readnormal, e1.Length);
                }
                using (Stream e2s = e2.Open())
                {
                    ReadBytes(e2s, e2readnormal, e2.Length);
                }

                //now read interleaved, assume we are working with < 4gb files
                const int bytesAtATime = 15;

                using (Stream e1s = e1.Open(), e2s = e2.Open())
                {
                    int e1pos = 0;
                    int e2pos = 0;

                    while (e1pos < e1.Length || e2pos < e2.Length)
                    {
                        if (e1pos < e1.Length)
                        {
                            int e1bytesRead = e1s.Read(e1interleaved, e1pos,
                                bytesAtATime + e1pos > e1.Length ? (int)e1.Length - e1pos : bytesAtATime);
                            e1pos += e1bytesRead;
                        }

                        if (e2pos < e2.Length)
                        {
                            int e2bytesRead = e2s.Read(e2interleaved, e2pos,
                                bytesAtATime + e2pos > e2.Length ? (int)e2.Length - e2pos : bytesAtATime);
                            e2pos += e2bytesRead;
                        }
                    }
                }

                //now compare to original read
                ArraysEqual<byte>(e1readnormal, e1interleaved, e1readnormal.Length);
                ArraysEqual<byte>(e2readnormal, e2interleaved, e2readnormal.Length);

                //now read one entry interleaved
                byte[] e1selfInterleaved1 = new byte[e1.Length];
                byte[] e1selfInterleaved2 = new byte[e2.Length];


                using (Stream s1 = e1.Open(), s2 = e1.Open())
                {
                    int s1pos = 0;
                    int s2pos = 0;

                    while (s1pos < e1.Length || s2pos < e1.Length)
                    {
                        if (s1pos < e1.Length)
                        {
                            int s1bytesRead = s1.Read(e1interleaved, s1pos,
                                bytesAtATime + s1pos > e1.Length ? (int)e1.Length - s1pos : bytesAtATime);
                            s1pos += s1bytesRead;
                        }

                        if (s2pos < e1.Length)
                        {
                            int s2bytesRead = s2.Read(e2interleaved, s2pos,
                                bytesAtATime + s2pos > e1.Length ? (int)e1.Length - s2pos : bytesAtATime);
                            s2pos += s2bytesRead;
                        }
                    }
                }

                //now compare to original read
                ArraysEqual<byte>(e1readnormal, e1selfInterleaved1, e1readnormal.Length);
                ArraysEqual<byte>(e1readnormal, e1selfInterleaved2, e1readnormal.Length);
            }
        }
        [Fact]
        public static async Task ReadModeInvalidOpsTest()
        {
            ZipArchive archive = new ZipArchive(await StreamHelpers.CreateTempCopyStream(zfile("normal.zip")), ZipArchiveMode.Read);
            ZipArchiveEntry e = archive.GetEntry("first.txt");

            //should also do it on deflated stream

            //on archive
            Assert.Throws<NotSupportedException>(() => archive.CreateEntry("hi there")); //"Should not be able to create entry"

            //on entry
            Assert.Throws<NotSupportedException>(() => e.Delete()); //"Should not be able to delete entry"
            //Throws<NotSupportedException>(() => e.MoveTo("dirka"));
            Assert.Throws<NotSupportedException>(() => e.LastWriteTime = new DateTimeOffset()); //"Should not be able to update time"

            //on stream
            Stream s = e.Open();
            Assert.Throws<NotSupportedException>(() => s.Flush()); //"Should not be able to flush on read stream"
            Assert.Throws<NotSupportedException>(() => s.WriteByte(25)); //"should not be able to write to read stream"
            Assert.Throws<NotSupportedException>(() => s.Position = 4); //"should not be able to seek on read stream"
            Assert.Throws<NotSupportedException>(() => s.Seek(0, SeekOrigin.Begin)); //"should not be able to seek on read stream"
            Assert.Throws<NotSupportedException>(() => s.SetLength(0)); //"should not be able to resize read stream"

            archive.Dispose();

            //after disposed
            Assert.Throws<ObjectDisposedException>(() => { var x = archive.Entries; }); //"Should not be able to get entries on disposed archive"
            Assert.Throws<NotSupportedException>(() => archive.CreateEntry("dirka")); //"should not be able to create on disposed archive"

            Assert.Throws<ObjectDisposedException>(() => e.Open()); //"should not be able to open on disposed archive"
            Assert.Throws<NotSupportedException>(() => e.Delete()); //"should not be able to delete on disposed archive"
            Assert.Throws<ObjectDisposedException>(() => { e.LastWriteTime = new DateTimeOffset(); }); //"Should not be able to update on disposed archive"

            Assert.Throws<NotSupportedException>(() => s.ReadByte()); //"should not be able to read on disposed archive"

            s.Dispose();
        }

        [Fact]
        public static void TestEmptyLastModifiedEntryValueNotThrowingInternalException()
        {
            var emptyDateIndicator = new DateTimeOffset(new DateTime(1980, 1, 1, 0, 0, 0));
            var buffer = new byte[100];//empty archive we will make will have exact this size
            using var memoryStream = new MemoryStream(buffer);

            using (var singleEntryArchive = new ZipArchive(memoryStream, ZipArchiveMode.Create, true))
            {
                singleEntryArchive.CreateEntry("1");
            }

            //set LastWriteTime bits to 0 in this trivial archive
            const int lastWritePosition = 43;
            buffer[lastWritePosition] = 0;
            buffer[lastWritePosition + 1] = 0;
            buffer[lastWritePosition + 2] = 0;
            buffer[lastWritePosition + 3] = 0;
            memoryStream.Seek(0, SeekOrigin.Begin);

            using var archive = new ZipArchive(memoryStream, ZipArchiveMode.Read, true);
            Assert.Equal(archive.Entries[0].LastWriteTime, emptyDateIndicator);
        }

        [Theory]
        [InlineData("normal.zip")]
        [InlineData("small.zip")]
        public static async Task EntriesNotEncryptedByDefault(string zipFile)
        {
            using (ZipArchive archive = new ZipArchive(await StreamHelpers.CreateTempCopyStream(zfile(zipFile)), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    Assert.False(entry.IsEncrypted);
                }
            }
        }

        [Theory]
        [InlineData("encrypted_entries_weak.zip")]
        [InlineData("encrypted_entries_aes256.zip")]
        [InlineData("encrypted_entries_mixed.zip")]
        public static async Task IdentifyEncryptedEntries(string zipFile)
        {
            var entriesEncrypted = new Dictionary<string, bool>();

            using (ZipArchive archive = new ZipArchive(await StreamHelpers.CreateTempCopyStream(zfile(zipFile)), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    entriesEncrypted.Add(entry.Name, entry.IsEncrypted);
                }
            }

            var expectedEntries = new Dictionary<string, bool>()
            {
                { "file1-encrypted.txt", true },
                { "file2-unencrypted.txt", false },
                { "file3-encrypted.txt", true },
                { "file4-unencrypted.txt", false },
            };

            Assert.Equal(expectedEntries, entriesEncrypted);
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 1)]
        public static async Task EnsureDisposeIsCalledAsExpectedOnTheUnderlyingStream(bool leaveOpen, int expectedDisposeCalls)
        {
            var disposeCallCountingStream = new DisposeCallCountingStream();
            using (var tempStream = await StreamHelpers.CreateTempCopyStream(zfile("small.zip")))
            {
                tempStream.CopyTo(disposeCallCountingStream);
            }

            using (ZipArchive archive = new ZipArchive(disposeCallCountingStream, ZipArchiveMode.Read, leaveOpen))
            {
                // Iterate through entries to ensure read of zip file
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    Assert.False(entry.IsEncrypted);
                }
            }

            Assert.Equal(expectedDisposeCalls, disposeCallCountingStream.NumberOfDisposeCalls);
        }

        private class DisposeCallCountingStream : MemoryStream
        {
            public int NumberOfDisposeCalls { get; private set; }

            protected override void Dispose(bool disposing)
            {
                NumberOfDisposeCalls++;
                base.Dispose(disposing);
            }
        }
    }
}
