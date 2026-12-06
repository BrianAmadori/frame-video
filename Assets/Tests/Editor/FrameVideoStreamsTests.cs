using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo.Tests
{
    public class FrameVideoStreamsTests
    {
        const string AssetFolder = "Assets/FrameVideoStreamsTests";

        string folder;
        bool wasSweepCanceled;
        string sweepFailedStreamIds;
        Func<FrameVideo, FrameVideoBakeResult> realBake;
        readonly List<FrameVideo> bakeRequests = new List<FrameVideo>();
        readonly List<string> libraryFiles = new List<string>();
        readonly List<Object> created = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            folder = Path.GetFullPath(FileUtil.GetUniqueTempPathInProject());
            Directory.CreateDirectory(folder);

            wasSweepCanceled = FrameVideoStreams.isSweepCanceled;
            FrameVideoStreams.isSweepCanceled = false;
            sweepFailedStreamIds = FrameVideoStreams.sweepFailedStreamIds;
            FrameVideoStreams.sweepFailedStreamIds = "";

            realBake = FrameVideoStreams.BakeMissing;
            bakeRequests.Clear();
            FrameVideoStreams.BakeMissing = video =>
            {
                bakeRequests.Add(video);
                return FrameVideoBakeResult.Baked;
            };
        }

        [TearDown]
        public void TearDown()
        {
            FrameVideoStreams.BakeMissing = realBake;
            FrameVideoStreams.isSweepCanceled = wasSweepCanceled;
            FrameVideoStreams.sweepFailedStreamIds = sweepFailedStreamIds;

            for (int i = 0; i < created.Count; i++)
            {
                if (created[i] != null)
                    Object.DestroyImmediate(created[i]);
            }

            created.Clear();
            AssetDatabase.DeleteAsset(AssetFolder);

            for (int i = 0; i < libraryFiles.Count; i++)
            {
                string record = Path.ChangeExtension(libraryFiles[i], ".fvbake");
                if (File.Exists(libraryFiles[i]))
                    File.Delete(libraryFiles[i]);

                if (File.Exists(record))
                    File.Delete(record);
            }

            libraryFiles.Clear();

            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }

        [Test]
        public void SyncStreamId_SavedFrameVideo_NamesItsStreamAfterItsGuidInLibrary()
        {
            FrameVideo video = CreateAsset("Ember");
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(video));
            video.streamId = "an-older-random-id";

            FrameVideoStreams.SyncStreamId(video);

            Assert.AreEqual(guid, video.streamId);
            Assert.AreEqual(Path.GetFullPath($"Library/FrameVideos/{guid}.fvstream"), video.streamPath);
        }

        [Test]
        public void SyncStreamId_CopiedFrameVideo_GetsItsOwnStreamStartingFromTheOriginalsFrames()
        {
            FrameVideo original = CreateAsset("Ember");
            FrameVideoStreams.SyncStreamId(original);
            original.frameCount = 3;
            original.framesPerSecond = 10;
            original.bakeHash = "ember-bake";
            EditorUtility.SetDirty(original);
            AssetDatabase.SaveAssetIfDirty(original);
            WriteLibraryStream(original.streamPath, new byte[] { 1, 2, 3 });
            FrameVideoStreams.WriteBakeRecord(original.streamPath, "ember-bake", "");

            string copyPath = AssetFolder + "/Ember copy.asset";
            Assert.IsTrue(AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(original), copyPath));
            FrameVideo copy = AssetDatabase.LoadAssetAtPath<FrameVideo>(copyPath);
            libraryFiles.Add(FrameVideo.LibraryStreamPathOf(AssetDatabase.AssetPathToGUID(copyPath)));

            FrameVideoStreams.SyncStreamId(copy);

            Assert.AreEqual(AssetDatabase.AssetPathToGUID(copyPath), copy.streamId);
            Assert.AreNotEqual(original.streamId, copy.streamId);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(copy.streamPath));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(original.streamPath));
            Assert.IsTrue(copy.isBaked);
            Assert.IsFalse(FrameVideoStreams.IsMissingHere(copy));
        }

        [Test]
        public void Sweep_AnImageFolderFrameVideosStreamWithNoRecord_KeepsItAsTheAssetsBake()
        {
            // An older version of the package baked this frame video from its image folder, which can't bake now, and wrote no record.
            FrameVideo baked = TestFrameVideos.BakeBlack(folder, "Older", 2);
            created.Add(baked);
            File.Delete(Path.ChangeExtension(baked.streamPath, ".fvbake"));
            string imageFolder = AssetFolder + "/Images";
            CreateAsset("Placeholder");
            AssetDatabase.CreateFolder(AssetFolder, "Images");
            baked.sourceGuid = AssetDatabase.AssetPathToGUID(imageFolder);

            FrameVideoStreams.Sweep(new[] { baked }, Path.Combine(folder, "Library"));

            Assert.IsFalse(FrameVideoStreams.IsMissingHere(baked));
        }

        [Test]
        public void Sweep_AStreamWithNoRecordWhoseBakeFails_StaysMissingButStillShips()
        {
            // An older version of the package baked this frame video. Its bake fails on this machine, as with its source or ffmpeg missing.
            // The build ships the older stream, as before the bake records, and the next bake that succeeds replaces it.
            FrameVideo baked = TestFrameVideos.BakeBlack(folder, "Older", 2);
            created.Add(baked);
            File.Delete(Path.ChangeExtension(baked.streamPath, ".fvbake"));
            FrameVideoStreams.BakeMissing = video =>
            {
                bakeRequests.Add(video);
                return FrameVideoBakeResult.Failed;
            };
            LogAssert.Expect(LogType.Warning, new Regex("ships the stream an older version of the package baked"));

            FrameVideoStreams.Sweep(new[] { baked }, Path.Combine(folder, "Library"));

            CollectionAssert.AreEqual(new[] { baked }, bakeRequests);
            Assert.IsTrue(FrameVideoStreams.IsMissingHere(baked));
            Assert.IsNull(FrameVideoBuildStep.StreamProblemOf(baked));
        }

        [Test]
        public void Sweep_AFrameVideoACallerJustBaked_IsntBakedAgainButKeepsItsStream()
        {
            // The encode canceled its own bake of ember, whose stream isn't on this machine. The sweep leaves it to the inspector's Bake button.
            FrameVideo ember = BakedVideo("ember");
            string libraryFolder = Path.Combine(folder, "Library");
            Directory.CreateDirectory(libraryFolder);
            string emberStream = Path.Combine(libraryFolder, "ember.fvstream");
            File.WriteAllBytes(emberStream, new byte[] { 1 });

            FrameVideoStreams.Sweep(new[] { ember }, libraryFolder, new[] { ember });

            CollectionAssert.IsEmpty(bakeRequests);
            Assert.IsTrue(File.Exists(emberStream));
        }

        [Test]
        public void Sweep_OneOfTwoStreamsMissing_BakesOnlyThatFrameVideo()
        {
            FrameVideo ember = BakedVideo("ember");
            FrameVideo sunrise = BakedVideo("sunrise");
            WriteStream(ember, ember.bakeHash);

            List<FrameVideo> missing = FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);

            CollectionAssert.AreEqual(new[] { sunrise }, missing);
            CollectionAssert.AreEqual(new[] { sunrise }, bakeRequests);
        }

        [Test]
        public void Sweep_AStreamOfAnotherBake_BakesAgain()
        {
            // This machine baked ember before a pull brought another machine's re-bake of it, with a new bake hash.
            FrameVideo ember = BakedVideo("ember");
            WriteStream(ember, "bake-before-the-pull");

            FrameVideoStreams.Sweep(new[] { ember }, folder);

            CollectionAssert.AreEqual(new[] { ember }, bakeRequests);
        }

        [Test]
        public void Sweep_ABakeThatThrows_StillBakesTheOthersAndDeletesOrphans()
        {
            FrameVideo ember = BakedVideo("ember");
            FrameVideo sunrise = BakedVideo("sunrise");
            string orphan = Path.Combine(folder, "gone.fvstream");
            File.WriteAllBytes(orphan, new byte[] { 2 });
            FrameVideoStreams.BakeMissing = video =>
            {
                bakeRequests.Add(video);
                if (video == ember)
                    throw new InvalidOperationException("The bake broke.");

                WriteStream(video, video.bakeHash);
                return FrameVideoBakeResult.Baked;
            };
            LogAssert.Expect(LogType.Exception, new Regex("The bake broke"));

            FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);

            CollectionAssert.AreEqual(new[] { ember, sunrise }, bakeRequests);
            Assert.IsFalse(FrameVideoStreams.IsMissingHere(sunrise));
            StringAssert.Contains("ember|", FrameVideoStreams.sweepFailedStreamIds);
            StringAssert.DoesNotContain("sunrise|", FrameVideoStreams.sweepFailedStreamIds);
            Assert.IsFalse(File.Exists(orphan));
        }

        [Test]
        public void Sweep_ACanceledBake_StopsTheRestForTheSession()
        {
            FrameVideo ember = BakedVideo("ember");
            FrameVideo sunrise = BakedVideo("sunrise");
            FrameVideoStreams.BakeMissing = video =>
            {
                bakeRequests.Add(video);
                return FrameVideoBakeResult.Canceled;
            };

            FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);
            FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);

            CollectionAssert.AreEqual(new[] { ember }, bakeRequests);
            Assert.IsTrue(FrameVideoStreams.isSweepCanceled);
        }

        [Test]
        public void Sweep_AFailedBake_IsntAskedForAgainByLaterSweeps()
        {
            FrameVideo ember = BakedVideo("ember");
            FrameVideo sunrise = BakedVideo("sunrise");
            FrameVideoStreams.BakeMissing = video =>
            {
                bakeRequests.Add(video);
                if (video == ember)
                    return FrameVideoBakeResult.Failed;

                return FrameVideoBakeResult.Canceled;
            };

            FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);
            FrameVideoStreams.isSweepCanceled = false;
            FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);

            CollectionAssert.AreEqual(new[] { ember, sunrise, sunrise }, bakeRequests);
        }

        [Test]
        public void MoveStreamFromBesideAsset_GitLfsPointer_IsDeletedAndLeavesTheStreamMissing()
        {
            FrameVideo video = CreateAsset("Ember");
            FrameVideoStreams.SyncStreamId(video);
            video.frameCount = 3;
            video.framesPerSecond = 10;
            string pointerPath = AssetFolder + "/Ember.fvstream";
            File.WriteAllText(pointerPath, "version https://git-lfs.github.com/spec/v1\noid sha256:4d7a214614ab2935c943f9e0ff69d22eadbb8f32b1258daaa5e2ca24d17e2393\nsize 5872640\n");
            AssetDatabase.ImportAsset(pointerPath);

            FrameVideoStreams.MoveStreamFromBesideAsset(video);

            Assert.IsFalse(File.Exists(pointerPath));
            Assert.IsTrue(FrameVideoStreams.IsMissingHere(video));
        }

        [Test]
        public void MoveStreamFromBesideAsset_AStreamVersionedWithTheAsset_CountsAsItsBake()
        {
            FrameVideo baked = TestFrameVideos.BakeBlack(folder, "Baked", 2);
            created.Add(baked);
            FrameVideo video = CreateAsset("Ember");
            FrameVideoStreams.SyncStreamId(video);
            video.width = baked.width;
            video.height = baked.height;
            video.contentWidth = baked.contentWidth;
            video.contentHeight = baked.contentHeight;
            video.frameCount = baked.frameCount;
            video.framesPerSecond = baked.framesPerSecond;
            video.textureFormat = baked.textureFormat;
            video.bakeHash = "versioned-bake";
            string besidePath = AssetFolder + "/Ember.fvstream";
            File.Copy(baked.streamPath, besidePath);
            AssetDatabase.ImportAsset(besidePath);

            FrameVideoStreams.MoveStreamFromBesideAsset(video);

            Assert.IsFalse(File.Exists(besidePath));
            Assert.IsFalse(FrameVideoStreams.IsMissingHere(video));
        }

        [Test]
        public void Sweep_StreamsNoFrameVideoNames_AreDeleted()
        {
            FrameVideo ember = BakedVideo("a");
            WriteStream(ember, ember.bakeHash);
            string orphan = Path.Combine(folder, "b.fvstream");
            File.WriteAllBytes(orphan, new byte[] { 2 });
            FrameVideoStreams.WriteBakeRecord(orphan, "b-bake", "");

            FrameVideoStreams.Sweep(new[] { ember }, folder);

            Assert.IsFalse(File.Exists(orphan));
            Assert.IsFalse(File.Exists(Path.Combine(folder, "b.fvbake")));
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(ember.streamPath));
            Assert.IsTrue(File.Exists(Path.Combine(folder, "a.fvbake")));
        }

        FrameVideo CreateAsset(string name)
        {
            if (!AssetDatabase.IsValidFolder(AssetFolder))
                AssetDatabase.CreateFolder("Assets", "FrameVideoStreamsTests");

            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            string path = $"{AssetFolder}/{name}.asset";
            AssetDatabase.CreateAsset(video, path);
            libraryFiles.Add(FrameVideo.LibraryStreamPathOf(AssetDatabase.AssetPathToGUID(path)));
            return video;
        }

        /// <summary>An unsaved frame video with a bake result, whose stream is &lt;streamId&gt;.fvstream in the test folder.</summary>
        FrameVideo BakedVideo(string streamId)
        {
            FrameVideo video = ScriptableObject.CreateInstance<FrameVideo>();
            video.name = streamId;
            video.streamId = streamId;
            video.frameCount = 3;
            video.framesPerSecond = 10;
            video.bakeHash = streamId + "-bake";
            video.streamPathOverride = Path.Combine(folder, streamId + ".fvstream");
            created.Add(video);
            return video;
        }

        /// <summary>Writes a one-byte stream file for <paramref name="video"/>, recorded as the bake <paramref name="bakeHash"/>.</summary>
        static void WriteStream(FrameVideo video, string bakeHash)
        {
            File.WriteAllBytes(video.streamPath, new byte[] { 1 });
            FrameVideoStreams.WriteBakeRecord(video.streamPath, bakeHash, "");
        }

        void WriteLibraryStream(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
            libraryFiles.Add(path);
        }
    }
}
