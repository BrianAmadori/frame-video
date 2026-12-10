using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    public class GifTimingTests
    {
        static readonly byte[] Palette = { 0, 0, 0, 255, 0, 0, 0, 0, 255, 255, 255, 255 };

        [Test]
        public void EqualDelaysOf10_BakeAt10FramesPerSecond()
        {
            int[] delays = { 10, 10, 10 };

            Assert.AreEqual("100/10", GifTiming.FrameRate(delays));
            Assert.AreEqual(10f, GifTiming.FramesPerSecond(delays));
        }

        [Test]
        public void DelaysOf4And6_BakeAt50FramesPerSecond()
        {
            // gcd(4, 6, 4, 6) = 2 hundredths, so 100 / 2 = 50 frames per second.
            int[] delays = { 4, 6, 4, 6 };

            Assert.AreEqual("100/2", GifTiming.FrameRate(delays));
            Assert.AreEqual(50f, GifTiming.FramesPerSecond(delays));
        }

        [Test]
        public void DelaysOf3_BakeAt100Over3FramesPerSecond()
        {
            int[] delays = { 3, 3 };

            Assert.AreEqual("100/3", GifTiming.FrameRate(delays));
            Assert.AreEqual(100f / 3f, GifTiming.FramesPerSecond(delays));
        }

        [Test]
        public void DelaysOf0And1_CountAs10()
        {
            Assert.AreEqual(10f, GifTiming.FramesPerSecond(new[] { 1, 1 }));
            Assert.AreEqual(10f, GifTiming.FramesPerSecond(new[] { 0, 0 }));

            // 0 counts as 10, so gcd(10, 30) = 10.
            Assert.AreEqual(10f, GifTiming.FramesPerSecond(new[] { 0, 30 }));
        }

        [Test]
        public void LoopCount_MapsToWrap()
        {
            // 0 loops forever. 1 plays twice, then stops on its last frame. No NETSCAPE2.0 block plays once.
            Assert.AreEqual(FrameVideoWrap.Loop, GifTiming.Wrap(0));
            Assert.AreEqual(FrameVideoWrap.Hold, GifTiming.Wrap(1));
            Assert.AreEqual(FrameVideoWrap.Hold, GifTiming.Wrap(null));
        }

        [Test]
        public void Read_GetsDelaysAndLoopCount()
        {
            byte[] gif = Write(null, new[] { Frame(0, 10), Frame(1, 30) }, 0);

            GifTiming timing = GifTiming.Read(new MemoryStream(gif));

            CollectionAssert.AreEqual(new[] { 10, 30 }, timing.delays);
            Assert.AreEqual(0, timing.loopCount);
            Assert.IsFalse(timing.hasTransparency);
        }

        [Test]
        public void Read_GifThatPlaysTwice_GetsLoopCount1()
        {
            byte[] gif = Write(null, new[] { Frame(0, 10), Frame(1, 10) }, 1);

            Assert.AreEqual(1, GifTiming.Read(new MemoryStream(gif)).loopCount);
        }

        [Test]
        public void Read_GifWithoutLoopBlock_HasNoLoopCount()
        {
            byte[] gif = Write(null, new[] { Frame(0, 10), Frame(1, 10) }, null);

            Assert.IsNull(GifTiming.Read(new MemoryStream(gif)).loopCount);
        }

        [Test]
        public void Read_FirstFrameWithTransparentColor_HasTransparency()
        {
            TestGifs.Frame first = Frame(0, 10);
            first.transparentIndex = 3;

            Assert.IsTrue(GifTiming.Read(new MemoryStream(Write(null, new[] { first, Frame(1, 10) }, 0))).hasTransparency);
        }

        [Test]
        public void Read_LaterFrameThatOnlyKeepsPixels_IsOpaque()
        {
            // An optimized GIF marks a transparent color in later frames so the pixels it doesn't change show the frame before.
            TestGifs.Frame second = Frame(1, 10);
            second.transparentIndex = 3;
            second.disposal = 1;

            Assert.IsFalse(GifTiming.Read(new MemoryStream(Write(null, new[] { Frame(0, 10), second }, 0))).hasTransparency);
        }

        [Test]
        public void Read_FrameClearedToBackgroundWithTransparentColor_HasTransparency()
        {
            TestGifs.Frame first = Frame(0, 10);
            first.disposal = 2;
            TestGifs.Frame second = Frame(1, 10);
            second.transparentIndex = 3;

            Assert.IsTrue(GifTiming.Read(new MemoryStream(Write(null, new[] { first, second }, 0))).hasTransparency);
        }

        [Test]
        public void Read_NotAGif_Throws()
        {
            Assert.Throws<InvalidDataException>(() => GifTiming.Read(new MemoryStream(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0, 0, 0, 0, 0, 0 })));
        }

        static TestGifs.Frame Frame(byte index, int delay)
        {
            return new TestGifs.Frame { pixels = TestGifs.Fill(16, index), delay = delay, transparentIndex = -1 };
        }

        static byte[] Write(byte[] palette, IReadOnlyList<TestGifs.Frame> frames, int? loopCount)
        {
            return TestGifs.Write(4, 4, palette ?? Palette, frames, loopCount);
        }
    }
}
