using System.Threading;
using NUnit.Framework;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// Tests that the bake's encoders run as Burst-compiled code on its worker threads when com.unity.burst is installed, and as managed code otherwise.
    /// Each class is checked, because Burst compiles each class's entries as one group, and one error drops the whole class to managed code.
    /// </summary>
    public class FrameVideoBurstEncoderTests
    {
        delegate void IsBurstCall(ref int isBurst);

#if FRAME_VIDEO_BURST
        [Test]
        public void Lz4Encoder_OnAWorkerThread_RunsAsBurstCompiledCode()
        {
            Assert.AreEqual(1, IsBurstOnWorkerThread(FrameVideoLz4HcBurst.IsBurst, 100), "The LZ4 encoder ran as managed code on a worker thread with Burst on.");
        }

        [Test]
        public void BoludinKernels_OnAWorkerThread_RunAsBurstCompiledCode()
        {
            Assert.AreEqual(1, IsBurstOnWorkerThread(FrameVideoBoludinBurst.IsBurst, 100), "Boludin's kernels ran as managed code on a worker thread with Burst on.");
        }

        [Test]
        public void Bc1Rdo_OnAWorkerThread_RunsAsBurstCompiledCode()
        {
            Assert.AreEqual(1, IsBurstOnWorkerThread(FrameVideoBc1RdoBurst.IsBurst, 100), "The BC1 RDO pass ran as managed code on a worker thread with Burst on.");
        }

        [Test]
        public void Bc7Rdo_OnAWorkerThread_RunsAsBurstCompiledCode()
        {
            Assert.AreEqual(1, IsBurstOnWorkerThread(FrameVideoBc7RdoBurst.IsBurst, 100), "The BC7 RDO pass ran as managed code on a worker thread with Burst on.");
        }
#else
        [Test]
        public void Encoders_WithoutBurst_RunAsManagedCode()
        {
            Assert.AreEqual(0, IsBurstOnWorkerThread(FrameVideoLz4HcBurst.IsBurst, 1));
            Assert.AreEqual(0, IsBurstOnWorkerThread(FrameVideoBoludinBurst.IsBurst, 1));
            Assert.AreEqual(0, IsBurstOnWorkerThread(FrameVideoBc1RdoBurst.IsBurst, 1));
            Assert.AreEqual(0, IsBurstOnWorkerThread(FrameVideoBc7RdoBurst.IsBurst, 1));
        }
#endif

        /// <summary>
        /// Calls <paramref name="isBurst"/> on a new thread until it reports Burst-compiled code or runs out of tries, 100 ms apart, while Burst may still be compiling.
        /// Returns its last report: 1 for Burst-compiled code, 0 for managed code.
        /// </summary>
        static int IsBurstOnWorkerThread(IsBurstCall isBurst, int tries)
        {
#if FRAME_VIDEO_BURST
            bool wasEnabled = Unity.Burst.BurstCompiler.Options.EnableBurstCompilation;
            Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = true;
#endif
            int result = 0;

            try
            {
                Thread thread = new Thread(() =>
                {
                    for (int i = 0; i < tries; i++)
                    {
                        isBurst(ref result);
                        if (result == 1)
                            break;

                        Thread.Sleep(100);
                    }
                })
                {
                    Name = "Burst encoder test",
                    IsBackground = true,
                };

                thread.Start();
                Assert.IsTrue(thread.Join(60000), "The worker thread didn't finish in 60 s.");
                return result;
            }
            finally
            {
#if FRAME_VIDEO_BURST
                Unity.Burst.BurstCompiler.Options.EnableBurstCompilation = wasEnabled;
#endif
            }
        }
    }
}
