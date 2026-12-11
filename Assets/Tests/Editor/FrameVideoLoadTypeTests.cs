using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>
    /// The load type's engine side: the Project Settings asset's defaults, a video set to Compressed In Memory,
    /// and a surface's Compressed In Memory, which loads its video when the surface is enabled.
    /// </summary>
    public class FrameVideoLoadTypeTests
    {
        const int LoadTimeout = 5000;
        const long Megabyte = 1024 * 1024;

        readonly List<FrameVideoReader> readers = new List<FrameVideoReader>();
        readonly List<Object> objects = new List<Object>();
        string folder;
        int loadCountAtStart;
        long heldBytesAtStart;
        long maxStreamSizeAtStart;
        long maxHeldBytesAtStart;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            loadCountAtStart = FrameVideoStreamCache.loadCount;
            heldBytesAtStart = FrameVideoStreamCache.heldBytes;
            maxStreamSizeAtStart = FrameVideoStreamCache.maxStreamSize;
            maxHeldBytesAtStart = FrameVideoStreamCache.maxHeldBytes;
        }

        [TearDown]
        public void TearDown()
        {
            foreach (FrameVideoReader reader in readers)
                reader.Dispose();

            // Destroying a surface's object disables it, which closes its reader.
            foreach (Object made in objects)
                Object.DestroyImmediate(made);

            readers.Clear();
            objects.Clear();
            FrameVideoStreamCache.maxStreamSize = maxStreamSizeAtStart;
            FrameVideoStreamCache.maxHeldBytes = maxHeldBytesAtStart;

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void Settings_WithNoAsset_GiveTheDefaultsAndApplyThem()
        {
            Assume.That(Resources.Load<FrameVideoSettings>(FrameVideoSettings.ResourceName), Is.Null, "This project has a settings asset.");

            FrameVideoSettings settings = Keep(FrameVideoSettings.Load());
            settings.Apply();

            Assert.AreEqual(32, settings.maxAutoFileMegabytes);
            Assert.AreEqual(64, settings.cacheBudgetMegabytes);
            Assert.AreEqual(32 * Megabyte, FrameVideoStreamCache.maxStreamSize);
            Assert.AreEqual(64 * Megabyte, FrameVideoStreamCache.maxHeldBytes);
            Assert.AreEqual(FrameVideoStreamCache.DefaultMaxStreamSize, FrameVideoStreamCache.maxStreamSize);
            Assert.AreEqual(FrameVideoStreamCache.DefaultMaxHeldBytes, FrameVideoStreamCache.maxHeldBytes);
        }

        [Test]
        public void Take_VideoSetToCompressedInMemory_LoadsOnTheFirstReader()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            video.loadType = FrameVideoLoadType.CompressedInMemory;
            FrameVideoReader reader = NewReader();

            Assert.IsNotNull(reader.Take(video, 0));

            Assert.AreEqual(1, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(video.streamBytes, FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        [Test]
        public void Take_VideoSetToStreaming_ReadsTheFileWithTwoReaders()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            video.loadType = FrameVideoLoadType.Streaming;

            NewReader().Take(video, 0);
            NewReader().Take(video, 0);

            Assert.AreEqual(0, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(0, FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        [Test]
        public void Enable_SurfaceWithCompressedInMemory_LoadsBeforeItsFirstPlay()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            video.loadType = FrameVideoLoadType.Streaming;
            GameObject holder = Keep(new GameObject("Surface"));
            holder.SetActive(false);
            FrameVideoSurface surface = holder.AddComponent<FrameVideoSurface>();
            surface.video = video;
            surface.playOnEnable = false;
            surface.compressedInMemory = true;

            holder.SetActive(true);

            // The surface beats the clip's Streaming, and one surface is enough.
            Assert.AreEqual(1, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(video.streamBytes, FrameVideoStreamCache.heldBytes - heldBytesAtStart);

            holder.SetActive(false);
            Assert.AreEqual(0, FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        FrameVideoReader NewReader()
        {
            FrameVideoReader reader = new FrameVideoReader();
            readers.Add(reader);
            return reader;
        }

        T Keep<T>(T made) where T : Object
        {
            objects.Add(made);
            return made;
        }
    }
}
