using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Timeline;
using UnityEditor.Timeline.Actions;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Adds a clip from a video file to the selected Frame Video tracks, at the playhead.
    /// The clip plays the file's own frame video. A file that doesn't import as a frame video yet is set to import as one, which bakes it.
    /// The track's menu offers this because Timeline takes a dropped frame video by itself, but not a dropped video file or folder.
    /// </summary>
    [MenuEntry("Add Frame Video From Video File...")]
    class AddFrameVideoFromVideoFile : TrackAction
    {
        public override ActionValidity Validate(IEnumerable<TrackAsset> tracks)
        {
            return FrameVideoTrackClips.Validate(tracks);
        }

        public override bool Execute(IEnumerable<TrackAsset> tracks)
        {
            string fullPath = EditorUtility.OpenFilePanel("Video file for the Frame Video clip", "Assets", "");
            if (string.IsNullOrEmpty(fullPath))
                return false;

            string sourcePath = FrameVideoTrackClips.ProjectPathOf(fullPath);
            if (!FrameVideoSources.IsVideoFile(sourcePath))
            {
                EditorUtility.DisplayDialog("Frame Video", $"{fullPath} isn't a video file inside this project's Assets folder.", "OK");
                return false;
            }

            return FrameVideoTrackClips.AddFromSource(tracks, sourcePath);
        }
    }

    /// <summary>
    /// Adds a clip from an image folder to the selected Frame Video tracks, at the playhead.
    /// It reuses the frame video encoded from that folder, or opens the encode wizard, which encodes the images into a video file and bakes it.
    /// </summary>
    [MenuEntry("Add Frame Video From Image Folder...")]
    class AddFrameVideoFromImageFolder : TrackAction
    {
        public override ActionValidity Validate(IEnumerable<TrackAsset> tracks)
        {
            return FrameVideoTrackClips.Validate(tracks);
        }

        public override bool Execute(IEnumerable<TrackAsset> tracks)
        {
            string fullPath = EditorUtility.OpenFolderPanel("Image folder for the Frame Video clip", "Assets", "");
            if (string.IsNullOrEmpty(fullPath))
                return false;

            string sourcePath = FrameVideoTrackClips.ProjectPathOf(fullPath);
            if (!FrameVideoSources.IsImageFolder(sourcePath))
            {
                EditorUtility.DisplayDialog("Frame Video", $"{fullPath} isn't a folder of PNG, JPG, TGA, TIFF or EXR images inside this project's Assets folder.", "OK");
                return false;
            }

            return FrameVideoTrackClips.AddFromSource(tracks, sourcePath);
        }
    }

    /// <summary>
    /// Makes <see cref="FrameVideoClip"/>s on Frame Video tracks.
    /// </summary>
    public static class FrameVideoTrackClips
    {
        /// <summary>
        /// Adds a clip that shows <paramref name="video"/> to <paramref name="track"/>, starting at <paramref name="start"/> seconds.
        /// The clip takes the video's name and length, but a clip whose video isn't baked keeps Timeline's default length.
        /// The creation is one undo step.
        /// </summary>
        public static TimelineClip AddClip(FrameVideoTrack track, FrameVideo video, double start)
        {
            TimelineClip clip = track.CreateClip<FrameVideoClip>();
            FrameVideoClip asset = (FrameVideoClip)clip.asset;

            asset.video = video;
            clip.displayName = video.name;
            clip.start = start;

            if (video.isBaked)
                clip.duration = video.length;

            return clip;
        }

        internal static ActionValidity Validate(IEnumerable<TrackAsset> tracks)
        {
            bool isAllFrameVideoTracks = tracks.Any() && tracks.All(track => track is FrameVideoTrack);
            if (!isAllFrameVideoTracks)
                return ActionValidity.NotApplicable;

            if (tracks.Any(track => track.lockedInHierarchy))
                return ActionValidity.Invalid;

            return ActionValidity.Valid;
        }

        /// <summary>
        /// Returns the project path of a full file system path, such as Assets/Videos/Embers.mp4, or an empty string outside the project.
        /// </summary>
        internal static string ProjectPathOf(string fullPath)
        {
            return FileUtil.GetProjectRelativePath(fullPath.Replace('\\', '/'));
        }

        /// <summary>
        /// Adds a clip of the frame video that comes from <paramref name="sourcePath"/> to each Frame Video track, at the playhead.
        /// Finds or makes the frame video through <see cref="FrameVideoSources.FindOrCreate"/>.
        /// </summary>
        internal static bool AddFromSource(IEnumerable<TrackAsset> tracks, string sourcePath)
        {
            // Read the start now, because an image folder's encode wizard finishes later and the playhead may move.
            List<TrackAsset> trackList = tracks.ToList();
            double start = PlayheadTime(trackList);

            FrameVideoSources.FindOrCreate(sourcePath, video =>
            {
                foreach (TrackAsset track in trackList)
                {
                    if (track is FrameVideoTrack frameVideoTrack)
                        AddClip(frameVideoTrack, video, start);
                }

                TimelineEditor.Refresh(RefreshReason.ContentsAddedOrRemoved);
            });

            return true;
        }

        /// <summary>Returns the time of the Timeline window's playhead, or the end of the tracks' last clip when the window has no director.</summary>
        static double PlayheadTime(IEnumerable<TrackAsset> tracks)
        {
            if (TimelineEditor.inspectedDirector != null)
                return TimelineEditor.inspectedDirector.time;

            return tracks.Max(track => track.end);
        }
    }
}
