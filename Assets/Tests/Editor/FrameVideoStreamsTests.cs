using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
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
                if (File.Exists(libraryFiles[i]))
                    File.Delete(libraryFiles[i]);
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
            WriteLibraryStream(original.streamPath, new byte[] { 1, 2, 3 });

            string copyPath = AssetFolder + "/Ember copy.asset";
            Assert.IsTrue(AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(original), copyPath));
            FrameVideo copy = AssetDatabase.LoadAssetAtPath<FrameVideo>(copyPath);
            libraryFiles.Add(FrameVideo.LibraryStreamPathOf(AssetDatabase.AssetPathToGUID(copyPath)));

            FrameVideoStreams.SyncStreamId(copy);

            Assert.AreEqual(AssetDatabase.AssetPathToGUID(copyPath), copy.streamId);
            Assert.AreNotEqual(original.streamId, copy.streamId);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(copy.streamPath));
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(original.streamPath));
        }

        [Test]
        public void Sweep_OneOfTwoStreamsMissing_BakesOnlyThatFrameVideo()
        {
            FrameVideo ember = BakedVideo("ember");
            FrameVideo sunrise = BakedVideo("sunrise");
            File.WriteAllBytes(ember.streamPath, new byte[] { 1 });

            List<FrameVideo> missing = FrameVideoStreams.Sweep(new[] { ember, sunrise }, folder);

            CollectionAssert.AreEqual(new[] { sunrise }, missing);
            CollectionAssert.AreEqual(new[] { sunrise }, bakeRequests);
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
        public void Sweep_StreamsNoFrameVideoNames_AreDeleted()
        {
            FrameVideo ember = BakedVideo("a");
            File.WriteAllBytes(ember.streamPath, new byte[] { 1 });
            string orphan = Path.Combine(folder, "b.fvstream");
            File.WriteAllBytes(orphan, new byte[] { 2 });

            FrameVideoStreams.Sweep(new[] { ember }, folder);

            Assert.IsFalse(File.Exists(orphan));
            CollectionAssert.AreEqual(new byte[] { 1 }, File.ReadAllBytes(ember.streamPath));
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
            video.streamPathOverride = Path.Combine(folder, streamId + ".fvstream");
            created.Add(video);
            return video;
        }

        void WriteLibraryStream(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
            libraryFiles.Add(path);
        }
    }
}
