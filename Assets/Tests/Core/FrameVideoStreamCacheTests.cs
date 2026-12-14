using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamCacheTests
    {
        // The cache never parses the files it shares, so these tests use plain byte files of a chosen size.
        const int FirstFileSize = 155;
        const int SecondFileSize = 102;
        const int LoadTimeout = 5000;

        readonly List<FrameVideoSharedStream> held = new List<FrameVideoSharedStream>();
        readonly List<Stream> opened = new List<Stream>();
        readonly List<string> warnings = new List<string>();
        string folder;
        int loadCountAtStart;
        int loadedCountAtStart;
        long heldBytesAtStart;

        [SetUp]
        public void SetUp()
        {
            folder = Path.Combine(Path.GetTempPath(), "FrameVideoStreamCacheTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            loadCountAtStart = FrameVideoStreamCache.loadCount;
            loadedCountAtStart = FrameVideoStreamCache.loadedCount;
            heldBytesAtStart = FrameVideoStreamCache.heldBytes;
            FrameVideoStreamCache.warning += warnings.Add;
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoStreamCache.warning -= warnings.Add;
            warnings.Clear();
            foreach (Stream stream in opened)
                stream.Dispose();

            opened.Clear();
            foreach (FrameVideoSharedStream shared in held)
                FrameVideoStreamCache.Release(shared);

            held.Clear();
            FrameVideoStreamCache.maxStreamSize = FrameVideoStreamCache.DefaultMaxStreamSize;
            FrameVideoStreamCache.maxHeldBytes = FrameVideoStreamCache.DefaultMaxHeldBytes;
            FrameVideoStreamCache.minReadersToLoad = FrameVideoStreamCache.DefaultMinReadersToLoad;
            Directory.Delete(folder, true);
        }

        [Test]
        public void Acquire_OneReader_LoadsNothing()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);

            FrameVideoSharedStream shared = Acquire(path);

            Assert.IsNotNull(shared);
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, FrameVideoStreamCache.loadedCount - loadedCountAtStart);
            Assert.AreEqual(0, HeldBytesSinceStart());
            Assert.IsNull(shared.OpenStream());
        }

        [Test]
        public void Acquire_SecondReader_LoadsTheFileOnce()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);

            FrameVideoSharedStream first = Acquire(path);
            FrameVideoSharedStream second = Acquire(path);

            Assert.AreSame(first, second);
            Assert.IsTrue(second.WaitForLoad(LoadTimeout));
            Assert.AreEqual(1, LoadsSinceStart());
            Assert.AreEqual(1, FrameVideoStreamCache.loadedCount - loadedCountAtStart);
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
            CollectionAssert.AreEqual(File.ReadAllBytes(path), ReadAll(second));
        }

        [Test]
        public void Acquire_ThirdReader_DoesntLoadAgain()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            FrameVideoSharedStream third = Acquire(path);

            Assert.AreSame(first, third);
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Acquire_WithMinReadersOne_LoadsOnTheFirstReader()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.minReadersToLoad = 1;

            FrameVideoSharedStream shared = Acquire(path);

            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));
            Assert.AreEqual(1, LoadsSinceStart());
            Assert.IsTrue(shared.isLoaded);
        }

        [Test]
        public void Release_ByOneOfTwoReaders_KeepsTheBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            Release(first);
            FrameVideoSharedStream again = Acquire(path);

            Assert.AreSame(first, again);
            Assert.AreEqual(1, LoadsSinceStart());
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
        }

        [Test]
        public void Release_ByTheLastReader_DropsTheBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            Release(first);
            Release(first);

            Assert.AreEqual(0, HeldBytesSinceStart());

            FrameVideoSharedStream next = Acquire(path);
            Acquire(path);
            Assert.IsTrue(next.WaitForLoad(LoadTimeout));

            Assert.AreNotSame(first, next);
            Assert.AreEqual(2, LoadsSinceStart());
        }

        [Test]
        public void Acquire_FileAtTheLimit_Qualifies()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.maxStreamSize = FirstFileSize;

            FrameVideoSharedStream shared = Acquire(path);
            Acquire(path);

            Assert.IsNotNull(shared);
            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));
            Assert.IsTrue(shared.isLoaded);
        }

        [Test]
        public void Acquire_FileOneByteOverTheLimit_ReturnsNull()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.maxStreamSize = FirstFileSize - 1;

            FrameVideoSharedStream shared = Acquire(path);

            Assert.IsNull(shared);
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [Test]
        public void Acquire_WithTheCacheOff_ReturnsNull()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.maxStreamSize = 0;

            Assert.IsNull(Acquire(path));
        }

        [Test]
        public void Acquire_PastTheBudget_WaitsForRoom()
        {
            string firstPath = WriteFile("first.fvstream", FirstFileSize, 1);
            string secondPath = WriteFile("second.fvstream", SecondFileSize, 2);
            FrameVideoStreamCache.maxHeldBytes = 200;
            FrameVideoSharedStream first = Acquire(firstPath);
            Acquire(firstPath);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            FrameVideoSharedStream second = Acquire(secondPath);
            Acquire(secondPath);

            Assert.IsNotNull(second);
            Assert.IsFalse(second.isLoaded);
            Assert.IsNull(second.OpenStream());
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Acquire_AfterRoomFrees_LoadsTheWaitingFile()
        {
            string firstPath = WriteFile("first.fvstream", FirstFileSize, 1);
            string secondPath = WriteFile("second.fvstream", SecondFileSize, 2);
            FrameVideoStreamCache.maxHeldBytes = 200;
            FrameVideoSharedStream first = Acquire(firstPath);
            Acquire(firstPath);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));
            FrameVideoSharedStream second = Acquire(secondPath);
            Acquire(secondPath);

            Release(first);
            Release(first);
            Acquire(secondPath);

            Assert.IsTrue(second.WaitForLoad(LoadTimeout));
            Assert.AreEqual(SecondFileSize, HeldBytesSinceStart());
            Assert.AreEqual(2, LoadsSinceStart());
            Assert.IsTrue(second.isLoaded);
        }

        [Test]
        public void Load_ThatFails_GivesItsBytesBackSoASecondVideoFitsAndALaterAcquireLoadsIt()
        {
            // Windows refuses to open a file another handle holds with FileShare.None, as when a tool has it locked for a moment.
            Assume.That(Environment.OSVersion.Platform, Is.EqualTo(PlatformID.Win32NT), "Only Windows enforces FileShare.None.");
            string firstPath = WriteFile("first.fvstream", FirstFileSize, 1);
            string secondPath = WriteFile("second.fvstream", SecondFileSize, 2);
            FrameVideoStreamCache.maxHeldBytes = 200;
            FrameVideoSharedStream first;

            using (new FileStream(firstPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                first = Acquire(firstPath);
                Acquire(firstPath);
                Assert.IsTrue(first.WaitForLoad(LoadTimeout));
            }

            Assert.IsFalse(first.isLoaded);
            Assert.AreEqual(0, HeldBytesSinceStart());
            Assert.AreEqual(loadedCountAtStart, FrameVideoStreamCache.loadedCount);

            // The failed load's share of the budget is free again, so the second video fits.
            FrameVideoSharedStream second = Acquire(secondPath);
            Acquire(secondPath);
            Assert.IsTrue(second.WaitForLoad(LoadTimeout));
            Assert.IsTrue(second.isLoaded);
            Assert.AreEqual(SecondFileSize, HeldBytesSinceStart());

            // With the file free and room in the budget, the next reader of the first video starts its load again.
            Release(second);
            Release(second);
            Assert.AreSame(first, Acquire(firstPath));
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));
            Assert.IsTrue(first.isLoaded);
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
            Assert.AreEqual(3, LoadsSinceStart());
        }

        [Test]
        public void Acquire_AfterTheFileIsWrittenAgain_MakesANewHandle()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            byte[] oldBytes = File.ReadAllBytes(path);
            FrameVideoSharedStream older = Acquire(path);
            Acquire(path);
            Assert.IsTrue(older.WaitForLoad(LoadTimeout));

            byte[] newBytes = WriteAgain(path, 3);
            FrameVideoSharedStream newer = Acquire(path);
            Acquire(path);
            Assert.IsTrue(newer.WaitForLoad(LoadTimeout));

            Assert.AreNotSame(older, newer);
            CollectionAssert.AreEqual(newBytes, ReadAll(newer));
            CollectionAssert.AreEqual(oldBytes, ReadAll(older));
            Assert.AreEqual(2, LoadsSinceStart());
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
        }

        [Test]
        public void Release_OfAnOlderWrite_LeavesTheNewHandle()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream older = Acquire(path);
            Acquire(path);
            Assert.IsTrue(older.WaitForLoad(LoadTimeout));
            WriteAgain(path, 3);
            FrameVideoSharedStream newer = Acquire(path);
            Acquire(path);
            Assert.IsTrue(newer.WaitForLoad(LoadTimeout));

            Release(older);
            Release(older);
            FrameVideoSharedStream again = Acquire(path);

            Assert.AreSame(newer, again);
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
        }

        [Test]
        public void Acquire_MissingFile_Throws()
        {
            string path = Path.Combine(folder, "missing.fvstream");

            Assert.Throws<FileNotFoundException>(() => FrameVideoStreamCache.Acquire(path));
            Assert.AreEqual(0, LoadsSinceStart());
        }

        [Test]
        public void Read_AfterTheLoadEnds_MovesToTheSharedBytesAtTheSamePosition()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            byte[] bytes = File.ReadAllBytes(path);
            FrameVideoStreamCache.minReadersToLoad = 3;
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            OpenShared(path);
            byte[] start = ReadBytes(first, 10);
            Assert.IsFalse(first.isReadingSharedBytes);

            OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));
            byte[] next = ReadBytes(first, 10);

            Assert.IsTrue(first.isReadingSharedBytes);
            Assert.AreEqual(20, first.Position);
            CollectionAssert.AreEqual(Slice(bytes, 0, 10), start);
            CollectionAssert.AreEqual(Slice(bytes, 10, 10), next);
        }

        [Test]
        public void Seek_AfterTheLoadEnds_MovesToTheSharedBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            byte[] bytes = File.ReadAllBytes(path);
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));

            first.Position = 100;

            Assert.IsTrue(first.isReadingSharedBytes);
            CollectionAssert.AreEqual(Slice(bytes, 100, 5), ReadBytes(first, 5));
        }

        [Test]
        public void Open_AfterTheLoad_ReadsTheSharedBytesAtOnce()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));

            FrameVideoStreamCache.SharedStream third = OpenShared(path);

            Assert.IsTrue(third.isReadingSharedBytes);
            Assert.AreSame(first.sharedStream, third.sharedStream);
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Dispose_ByEveryReader_ReleasesTheBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            FrameVideoStreamCache.SharedStream second = OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());

            first.Dispose();
            first.Dispose();
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());

            second.Dispose();
            Assert.AreEqual(0, HeldBytesSinceStart());
            Assert.Throws<ObjectDisposedException>(() => first.ReadByte());
        }

        [Test]
        public void Release_ByTheLastReader_FreesTheBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            Release(first);
            Assert.IsTrue(first.isLoaded);

            Release(first);
            Assert.IsFalse(first.isLoaded);
            Assert.IsNull(first.OpenStream());
        }

        [Test]
        public void Read_OfABytesStreamAfterTheFree_ThrowsInsteadOfReadingFreedMemory()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            using (Stream bytes = first.OpenStream())
            {
                Assert.AreEqual(BytesOf(FirstFileSize, 1)[0], bytes.ReadByte());

                Release(first);
                Release(first);

                Assert.Throws<ObjectDisposedException>(() => bytes.ReadByte());
            }
        }

        [Test]
        public void Free_Twice_DoesNothingTheSecondTime()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream first = Acquire(path);
            Acquire(path);
            Assert.IsTrue(first.WaitForLoad(LoadTimeout));

            Release(first);
            Release(first);

            Assert.DoesNotThrow(() => first.Free());
            Assert.IsFalse(first.isLoaded);
        }

        [Test]
        public void Finalize_OfStreamsNobodyDisposed_GivesTheirCountsBackAndFreesTheBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream shared = null;

            // Opened on another thread, so no stale pointer on this thread's stack keeps the streams alive.
            Thread opener = new Thread(() => shared = OpenAndForget(path));
            opener.Start();
            opener.Join();
            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));
            Assert.IsTrue(shared.isLoaded);

            for (int i = 0; i < 3 && shared.isLoaded; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.IsFalse(shared.isLoaded);
            Assert.AreEqual(0, shared.readerCount);
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static FrameVideoSharedStream OpenAndForget(string path)
        {
            FrameVideoStreamCache.SharedStream first = (FrameVideoStreamCache.SharedStream)FrameVideoStreamCache.Open(path);
            FrameVideoStreamCache.Open(path);
            return first.sharedStream;
        }

        // Load types. The sizes stand for megabytes at 1 KB each: the cache works in bytes, and a 20 KB file loads quickly.
        const int Kilobyte = 1024;

        [Test]
        public void Acquire_FourClipsPastTheBudget_AutoStopsAndCompressedInMemoryLoadsWithOneWarning()
        {
            // The owner's worked example: four 20 MB clips, each played by two surfaces, a 32 MB file limit and a 64 MB budget.
            Assume.That(heldBytesAtStart, Is.EqualTo(0));
            FrameVideoStreamCache.maxStreamSize = 32 * Kilobyte;
            FrameVideoStreamCache.maxHeldBytes = 64 * Kilobyte;
            string[] names = { "A", "B", "C", "D" };
            FrameVideoSharedStream[] clips = new FrameVideoSharedStream[names.Length];

            for (int i = 0; i < names.Length; i++)
            {
                string path = WriteFile(names[i] + ".fvstream", 20 * Kilobyte, i + 1);
                clips[i] = Acquire(path, FrameVideoLoadType.Auto, names[i]);
                Acquire(path, FrameVideoLoadType.Auto, names[i]);
            }

            for (int i = 0; i < 3; i++)
                Assert.IsTrue(clips[i].WaitForLoad(LoadTimeout), names[i]);

            // 60 KB held. D would reach 80, past 64, so as Auto it keeps streaming.
            Assert.AreEqual(60 * Kilobyte, HeldBytesSinceStart());
            Assert.AreEqual(3, LoadsSinceStart());
            Assert.IsFalse(clips[3].isLoaded);
            Assert.IsEmpty(warnings);

            // A surface marks D Compressed In Memory.
            Assert.AreSame(clips[3], Acquire(clips[3].path, FrameVideoLoadType.CompressedInMemory, "D"));
            Assert.IsTrue(clips[3].WaitForLoad(LoadTimeout));

            Assert.IsTrue(clips[3].isLoaded);
            Assert.AreEqual(80 * Kilobyte, HeldBytesSinceStart());
            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains("Frame videos in memory use 80 KB, over the 64 KB Memory Budget in Project Settings > Frame Video.", warnings[0]);
            StringAssert.Contains("Loaded: A (20 KB), B (20 KB), C (20 KB), D (20 KB).", warnings[0]);
        }

        [Test]
        public void Open_StreamingBeforeAnyLoad_ReadsTheFileAndHoldsNothing()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);

            Stream first = Open(path, FrameVideoLoadType.Streaming);
            Stream second = Open(path, FrameVideoLoadType.Streaming);

            Assert.IsInstanceOf<FileStream>(first);
            Assert.IsInstanceOf<FileStream>(second);
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [Test]
        public void Open_StreamingAfterAnotherReaderLoaded_ReadsTheSharedBytes()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoSharedStream shared = Acquire(path);
            Acquire(path);
            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));

            FrameVideoStreamCache.SharedStream streaming = Open(path, FrameVideoLoadType.Streaming) as FrameVideoStreamCache.SharedStream;

            Assert.IsNotNull(streaming);
            Assert.AreSame(shared, streaming.sharedStream);
            Assert.IsTrue(streaming.isReadingSharedBytes);
            CollectionAssert.AreEqual(BytesOf(FirstFileSize, 1), ReadBytes(streaming, FirstFileSize));
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Acquire_CompressedInMemoryOnOneReader_Loads()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);

            FrameVideoSharedStream shared = Acquire(path, FrameVideoLoadType.CompressedInMemory);

            Assert.AreEqual(2, FrameVideoStreamCache.minReadersToLoad);
            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));
            Assert.IsTrue(shared.isLoaded);
            Assert.AreEqual(1, LoadsSinceStart());
            Assert.AreEqual(FirstFileSize, HeldBytesSinceStart());
        }

        [Test]
        public void Acquire_CompressedInMemoryOverTheFileLimit_LoadsAndAutoReadersJoinIt()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.maxStreamSize = FirstFileSize - 1;
            Assert.IsNull(Acquire(path));

            FrameVideoSharedStream shared = Acquire(path, FrameVideoLoadType.CompressedInMemory);
            Assert.IsTrue(shared.WaitForLoad(LoadTimeout));

            Assert.IsTrue(shared.isLoaded);
            Assert.AreSame(shared, Acquire(path));
            Assert.AreEqual(1, LoadsSinceStart());
        }

        [Test]
        public void Acquire_CompressedInMemoryPastTheBudget_WarnsOnceUntilTheCacheIsBackWithinIt()
        {
            Assume.That(heldBytesAtStart, Is.EqualTo(0));
            FrameVideoStreamCache.maxHeldBytes = 200;
            string firstPath = WriteFile("first.fvstream", FirstFileSize, 1);
            string secondPath = WriteFile("second.fvstream", SecondFileSize, 2);
            string thirdPath = WriteFile("third.fvstream", SecondFileSize, 3);

            // 155 fits 200. 257 passes it and warns. 359 is still past it and doesn't warn again.
            FrameVideoSharedStream first = Acquire(firstPath, FrameVideoLoadType.CompressedInMemory);
            Assert.IsEmpty(warnings);
            FrameVideoSharedStream second = Acquire(secondPath, FrameVideoLoadType.CompressedInMemory);
            Assert.AreEqual(1, warnings.Count);
            FrameVideoSharedStream third = Acquire(thirdPath, FrameVideoLoadType.CompressedInMemory);
            Assert.AreEqual(1, warnings.Count);
            Assert.AreEqual(FirstFileSize + 2 * SecondFileSize, HeldBytesSinceStart());

            foreach (FrameVideoSharedStream shared in new[] { first, second, third })
            {
                Assert.IsTrue(shared.WaitForLoad(LoadTimeout));
                Release(shared);
            }

            Assert.AreEqual(0, HeldBytesSinceStart());

            // Back within the budget, so passing it again warns again.
            FrameVideoSharedStream firstAgain = Acquire(firstPath, FrameVideoLoadType.CompressedInMemory);
            FrameVideoSharedStream secondAgain = Acquire(secondPath, FrameVideoLoadType.CompressedInMemory);
            Assert.AreEqual(2, warnings.Count);
            Assert.IsTrue(firstAgain.WaitForLoad(LoadTimeout));
            Assert.IsTrue(secondAgain.WaitForLoad(LoadTimeout));
        }

        [TestCase(102, "102 bytes")]
        [TestCase(20 * 1024, "20 KB")]
        [TestCase(1536, "1.5 KB")]
        [TestCase(80L * 1024 * 1024, "80 MB")]
        [TestCase(21348370, "20.4 MB")]
        public void FormatSize_GivesBytesKilobytesOrMegabytes(long bytes, string expected)
        {
            Assert.AreEqual(expected, FrameVideoStreamCache.FormatSize(bytes));
        }

        Stream Open(string path, FrameVideoLoadType loadType)
        {
            Stream stream = FrameVideoStreamCache.Open(path, loadType);
            opened.Add(stream);
            return stream;
        }

        [Test]
        public void Dispose_AfterAFailedHeaderRead_ReleasesTheBytes()
        {
            // The reader disposes a stream whose header fails to read, which must give its count back.
            string path = WriteFile("damaged.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            FrameVideoStreamCache.SharedStream second = OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));

            foreach (Stream stream in new Stream[] { first, second })
            {
                Assert.Throws<InvalidDataException>(() => FrameVideoStreamFormat.ReadHeader(stream));
                stream.Dispose();
            }

            Assert.AreEqual(0, HeldBytesSinceStart());

            FrameVideoStreamCache.SharedStream again = OpenShared(path);
            Assert.AreNotSame(first.sharedStream, again.sharedStream);
        }

        [Test]
        public void Open_MissingFile_ThrowsAndHoldsNothing()
        {
            string path = Path.Combine(folder, "missing.fvstream");

            Assert.Throws<FileNotFoundException>(() => FrameVideoStreamCache.Open(path));
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        [TestCase(false)]
        [TestCase(true)]
        public void Read_StreamFile_ReadsLikeTheFile(bool isPacked)
        {
            // One stream reads from its file, then moves to the shared bytes. One opens after the load. Both read like a FileStream.
            string path = Path.Combine(folder, "three.fvstream");
            File.WriteAllBytes(path, FrameVideoStreamFormatTests.WriteThreeFramesToBytes(isPacked ? FrameVideoStreamFormatTests.TablePacker : (FrameVideoFramePacker)null));
            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            FrameVideoStreamHeader firstHeader = FrameVideoStreamFormat.ReadHeader(first);
            OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));
            FrameVideoStreamCache.SharedStream third = OpenShared(path);

            FrameVideoStreamFormatTests.AssertFramesExpand(first, firstHeader);
            FrameVideoStreamFormatTests.AssertFramesExpand(third, FrameVideoStreamFormat.ReadHeader(third));

            Assert.IsTrue(first.isReadingSharedBytes);
            Assert.IsTrue(third.isReadingSharedBytes);

            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                FrameVideoStreamHeader fileHeader = FrameVideoStreamFormat.ReadHeader(file);
                Assert.AreEqual(fileHeader.compression, firstHeader.compression);
                CollectionAssert.AreEqual(fileHeader.frameOffsets, firstHeader.frameOffsets);
                CollectionAssert.AreEqual(fileHeader.frameSizes, firstHeader.frameSizes);
                Assert.AreEqual(fileHeader.frameDataStart, firstHeader.frameDataStart);
            }
        }

        [Test]
        public void Read_Version3BoludinStream_ReadsLikeTheFile()
        {
            // A version 3 header carries Boludin word tables. A stream that read its header from the file, then moved
            // to the shared bytes, and one opened after the load, both read every frame as the file does.
            List<bool[]> flags = FrameVideoBoludinStreamTests.StoredFlags(out List<byte[]> blocks);
            byte[] boludin = FrameVideoBoludinStreamTests.BoludinStream(FrameVideoBoludinStreamTests.UnpackedStream(flags, blocks), out _);
            string path = Path.Combine(folder, "boludin.fvstream");
            File.WriteAllBytes(path, boludin);

            FrameVideoStreamHeader fileHeader;
            List<byte[]> expected;
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                fileHeader = FrameVideoStreamFormat.ReadHeader(file);
                expected = FrameVideoBoludinStreamTests.ReadAllFrames(file, fileHeader);
            }

            FrameVideoStreamCache.SharedStream first = OpenShared(path);
            FrameVideoStreamHeader firstHeader = FrameVideoStreamFormat.ReadHeader(first);
            Assert.IsFalse(first.isReadingSharedBytes);
            OpenShared(path);
            Assert.IsTrue(first.sharedStream.WaitForLoad(LoadTimeout));
            FrameVideoStreamCache.SharedStream third = OpenShared(path);
            FrameVideoStreamHeader thirdHeader = FrameVideoStreamFormat.ReadHeader(third);

            List<byte[]> firstFrames = FrameVideoBoludinStreamTests.ReadAllFrames(first, firstHeader);
            List<byte[]> thirdFrames = FrameVideoBoludinStreamTests.ReadAllFrames(third, thirdHeader);

            Assert.AreEqual(3, firstHeader.version);
            Assert.AreEqual(FrameVideoStreamFormat.CompressionBoludin, firstHeader.compression);
            Assert.IsTrue(first.isReadingSharedBytes);
            Assert.IsTrue(third.isReadingSharedBytes);

            foreach (FrameVideoStreamHeader read in new[] { firstHeader, thirdHeader })
            {
                Assert.AreEqual(fileHeader.frameDataStart, read.frameDataStart);
                Assert.AreEqual(fileHeader.boludinTables.kindCount, read.boludinTables.kindCount);
                for (int kind = 0; kind < fileHeader.boludinTables.kindCount; kind++)
                    CollectionAssert.AreEqual(fileHeader.boludinTables.words[kind], read.boludinTables.words[kind], $"word table {kind}");
            }

            for (int i = 0; i < expected.Count; i++)
            {
                CollectionAssert.AreEqual(expected[i], firstFrames[i], $"frame {i} through the stream that moved");
                CollectionAssert.AreEqual(expected[i], thirdFrames[i], $"frame {i} through the stream opened after the load");
            }
        }

        [Test]
        public void Read_Version5MotionStream_TwoStreamsAtDifferentFramesReadLikeTheFile()
        {
            // Two surfaces play the same motion video at different times. Each reads its frame, the frame after it and the
            // motion field between them, in turns, from the shared bytes. Neither moves the other's position.
            byte[][] fields = { new byte[] { 5, 0xFE, 1 }, new byte[] { 0x80, 3, 0 } };
            string path = Path.Combine(folder, "motion.fvstream");
            using (FileStream file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                FrameVideoStreamWriter writer = new FrameVideoStreamWriter(file, FrameVideoMotionTests.MotionHeader(3));
                FrameVideoMotionTests.WriteEmptyFrames(writer, 3);
                writer.SetMotionFields(fields);
                writer.Finish();
            }

            FrameVideoStreamHeader fileHeader;
            byte[][] expectedFrames = new byte[3][];
            byte[][] expectedFields = new byte[2][];
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                fileHeader = FrameVideoStreamFormat.ReadHeader(file);
                for (int frame = 0; frame < 3; frame++)
                    expectedFrames[frame] = ReadFrame(file, fileHeader, frame);
                for (int pair = 0; pair < 2; pair++)
                    expectedFields[pair] = ReadField(file, fileHeader, pair);
            }

            CollectionAssert.AreEqual(fields[0], expectedFields[0]);
            CollectionAssert.AreEqual(fields[1], expectedFields[1]);

            FrameVideoStreamCache.SharedStream early = OpenShared(path);
            FrameVideoStreamHeader earlyHeader = FrameVideoStreamFormat.ReadHeader(early);
            FrameVideoStreamCache.SharedStream late = OpenShared(path);
            Assert.IsTrue(early.sharedStream.WaitForLoad(LoadTimeout));
            FrameVideoStreamHeader lateHeader = FrameVideoStreamFormat.ReadHeader(late);

            foreach (FrameVideoStreamHeader read in new[] { earlyHeader, lateHeader })
            {
                Assert.AreEqual(5, read.version);
                Assert.IsTrue(read.hasMotion);
                Assert.AreEqual(fileHeader.motionDataStart, read.motionDataStart);
            }

            // The early surface shows frame 1 and blends toward frame 2. The late one shows frame 0 and blends toward frame 1.
            CollectionAssert.AreEqual(expectedFrames[1], ReadFrame(early, earlyHeader, 1), "early surface, its frame");
            CollectionAssert.AreEqual(expectedFrames[0], ReadFrame(late, lateHeader, 0), "late surface, its frame");
            CollectionAssert.AreEqual(expectedFrames[2], ReadFrame(early, earlyHeader, 2), "early surface, the next frame");
            CollectionAssert.AreEqual(expectedFields[0], ReadField(late, lateHeader, 0), "late surface, its field");
            CollectionAssert.AreEqual(expectedFields[1], ReadField(early, earlyHeader, 1), "early surface, its field");
            CollectionAssert.AreEqual(expectedFrames[1], ReadFrame(late, lateHeader, 1), "late surface, the next frame");

            Assert.IsTrue(early.isReadingSharedBytes);
            Assert.IsTrue(late.isReadingSharedBytes);
        }

        static byte[] ReadFrame(Stream stream, FrameVideoStreamHeader header, int frame)
        {
            byte[] packed = new byte[header.packedBufferSize];
            int size = FrameVideoStreamFormat.ReadFrame(stream, header, frame, packed);
            return Slice(packed, 0, size);
        }

        static byte[] ReadField(Stream stream, FrameVideoStreamHeader header, int pair)
        {
            byte[] packed = new byte[header.motionFieldSize];
            byte[] field = new byte[header.motionFieldSize + FrameVideoLz4Decoder.Slack];
            FrameVideoStreamFormat.ReadMotionField(stream, header, pair, packed, field);
            return Slice(field, 0, header.motionFieldSize);
        }

        [Test]
        public void Open_StreamOverTheLimit_ReadsTheFileAndHoldsNothing()
        {
            string path = WriteFile("first.fvstream", FirstFileSize, 1);
            FrameVideoStreamCache.maxStreamSize = FirstFileSize - 1;
            FrameVideoStreamCache.minReadersToLoad = 1;

            Stream stream = FrameVideoStreamCache.Open(path);
            opened.Add(stream);

            Assert.IsNotInstanceOf<FrameVideoStreamCache.SharedStream>(stream);
            CollectionAssert.AreEqual(File.ReadAllBytes(path), ReadBytes(stream, FirstFileSize));
            stream.Dispose();
            Assert.AreEqual(0, LoadsSinceStart());
            Assert.AreEqual(0, HeldBytesSinceStart());
        }

        FrameVideoStreamCache.SharedStream OpenShared(string path)
        {
            Stream stream = FrameVideoStreamCache.Open(path);
            opened.Add(stream);
            Assert.IsInstanceOf<FrameVideoStreamCache.SharedStream>(stream);
            return (FrameVideoStreamCache.SharedStream)stream;
        }

        static byte[] ReadBytes(Stream stream, int count)
        {
            byte[] bytes = new byte[count];
            int read = 0;
            while (read < count)
            {
                int got = stream.Read(bytes, read, count - read);
                Assert.Greater(got, 0, "The stream ended early.");
                read += got;
            }

            return bytes;
        }

        static byte[] Slice(byte[] bytes, int start, int count)
        {
            byte[] slice = new byte[count];
            Buffer.BlockCopy(bytes, start, slice, 0, count);
            return slice;
        }

        FrameVideoSharedStream Acquire(string path, FrameVideoLoadType loadType = FrameVideoLoadType.Auto, string name = null)
        {
            FrameVideoSharedStream shared = FrameVideoStreamCache.Acquire(path, loadType, name);
            if (shared != null)
                held.Add(shared);

            return shared;
        }

        void Release(FrameVideoSharedStream shared)
        {
            held.Remove(shared);
            FrameVideoStreamCache.Release(shared);
        }

        int LoadsSinceStart()
        {
            return FrameVideoStreamCache.loadCount - loadCountAtStart;
        }

        long HeldBytesSinceStart()
        {
            return FrameVideoStreamCache.heldBytes - heldBytesAtStart;
        }

        string WriteFile(string name, int size, int seed)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, BytesOf(size, seed));
            return path;
        }

        // Writes other bytes of the same size, and moves the write time 1 s later.
        // Two writes within the file system's time resolution can share a write time.
        static byte[] WriteAgain(string path, int seed)
        {
            DateTime writeTime = File.GetLastWriteTimeUtc(path);
            byte[] bytes = BytesOf((int)new FileInfo(path).Length, seed);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, writeTime.AddSeconds(1));
            return bytes;
        }

        static byte[] BytesOf(int size, int seed)
        {
            byte[] bytes = new byte[size];
            for (int i = 0; i < size; i++)
                bytes[i] = (byte)(i * seed + seed);

            return bytes;
        }

        static byte[] ReadAll(FrameVideoSharedStream shared)
        {
            using (Stream stream = shared.OpenStream())
            using (MemoryStream copy = new MemoryStream())
            {
                Assert.IsNotNull(stream);
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }
    }
}
