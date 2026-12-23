using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Checks the Load Type of each video, the default project settings, and a surface's Compressed In Memory.</summary>
    /// <remarks>Each test sets load types on its own settings instance, so the project's asset stays as it is.</remarks>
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
        FrameVideoSettings settingsAtStart;
        FrameVideoSettings settings;

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);
            loadCountAtStart = FrameVideoStreamCache.loadCount;
            heldBytesAtStart = FrameVideoStreamCache.heldBytes;
            maxStreamSizeAtStart = FrameVideoStreamCache.maxStreamSize;
            maxHeldBytesAtStart = FrameVideoStreamCache.maxHeldBytes;
            settingsAtStart = FrameVideoSettings.Current;
            settings = Keep(ScriptableObject.CreateInstance<FrameVideoSettings>());
            settings.hideFlags = HideFlags.DontSave;
            FrameVideoSettings.SetCurrent(settings);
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
            FrameVideoSettings.SetCurrent(settingsAtStart);
            FrameVideoGpuScatter.isEnabled = true;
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
        public void SetLoadType_KeepsAnEntryOnlyForAVideoThatIsNotAuto()
        {
            Assert.AreEqual(FrameVideoLoadType.Auto, settings.LoadTypeOf("a-id"));

            Assert.IsTrue(settings.SetLoadType("a-id", FrameVideoLoadType.Streaming));
            Assert.IsTrue(settings.SetLoadType("b-id", FrameVideoLoadType.CompressedInMemory));
            Assert.IsFalse(settings.SetLoadType("b-id", FrameVideoLoadType.CompressedInMemory));
            Assert.IsFalse(settings.SetLoadType("c-id", FrameVideoLoadType.Auto));

            Assert.AreEqual(FrameVideoLoadType.Streaming, settings.LoadTypeOf("a-id"));
            Assert.AreEqual(FrameVideoLoadType.CompressedInMemory, settings.LoadTypeOf("b-id"));
            Assert.AreEqual(FrameVideoLoadType.Auto, settings.LoadTypeOf("c-id"));
            Assert.AreEqual(2, new SerializedObject(settings).FindProperty("loadTypes").arraySize);

            // Back to Auto removes the entry.
            Assert.IsTrue(settings.SetLoadType("a-id", FrameVideoLoadType.Auto));
            Assert.AreEqual(FrameVideoLoadType.Auto, settings.LoadTypeOf("a-id"));
            Assert.AreEqual(1, new SerializedObject(settings).FindProperty("loadTypes").arraySize);
        }

        [Test]
        public void Take_VideoSetToCompressedInMemory_LoadsOnTheFirstReader()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            settings.SetLoadType(video.streamId, FrameVideoLoadType.CompressedInMemory);
            FrameVideoReader reader = NewReader();

            Assert.IsNotNull(reader.Take(video, 0));

            Assert.AreEqual(1, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(StreamFileLength(video), FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        [Test]
        public void Take_VideoSetToStreaming_ReadsTheFileWithTwoReaders()
        {
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            settings.SetLoadType(video.streamId, FrameVideoLoadType.Streaming);

            NewReader().Take(video, 0);
            NewReader().Take(video, 0);

            Assert.AreEqual(0, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(0, FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        /// <remarks>
        /// Runs with the GPU scatter allowed and with it off, because the two read frames in different layouts.
        /// The reader that the surface opens on enable must also read its first frame, or the file would load twice.
        /// On a device that doesn't support the GPU scatter, both runs take the CPU path.
        /// </remarks>
        [Test]
        public void Enable_SurfaceWithCompressedInMemory_LoadsBeforeItsFirstPlay([Values] bool allowsGpuPath)
        {
            FrameVideoGpuScatter.isEnabled = allowsGpuPath;
            FrameVideo video = Keep(TestFrameVideos.BakeBlack(folder, "Twenty", 20));
            settings.SetLoadType(video.streamId, FrameVideoLoadType.Streaming);
            GameObject holder = Keep(new GameObject("Surface"));
            holder.SetActive(false);
            FrameVideoSurface surface = holder.AddComponent<FrameVideoSurface>();
            surface.video = video;
            surface.playOnEnable = false;
            surface.compressedInMemory = true;

            holder.SetActive(true);

            // The surface's setting wins over the video's Streaming, even for one surface.
            Assert.AreEqual(1, FrameVideoStreamCache.loadCount - loadCountAtStart);
            Assert.AreEqual(StreamFileLength(video), FrameVideoStreamCache.heldBytes - heldBytesAtStart);

            holder.SetActive(false);
            Assert.AreEqual(0, FrameVideoStreamCache.heldBytes - heldBytesAtStart);
        }

        /// <summary>Returns the size of the stream file. Only the importer sets <see cref="FrameVideo.streamBytes"/>.</summary>
        static long StreamFileLength(FrameVideo video)
        {
            return new FileInfo(video.streamPath).Length;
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
