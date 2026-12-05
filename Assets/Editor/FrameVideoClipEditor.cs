using UnityEditor.Timeline;
using UnityEngine.Timeline;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Draws a <see cref="FrameVideoClip"/> in the Timeline window with a warning when it has no video or its video isn't baked.
    /// </summary>
    [CustomTimelineEditor(typeof(FrameVideoClip))]
    class FrameVideoClipEditor : ClipEditor
    {
        public override ClipDrawOptions GetClipOptions(TimelineClip clip)
        {
            ClipDrawOptions options = base.GetClipOptions(clip);

            FrameVideoClip asset = clip.asset as FrameVideoClip;
            if (asset == null)
                return options;

            if (asset.video == null)
                options.errorText = "This clip has no frame video, so it shows nothing.";
            else if (!asset.video.isBaked)
                options.errorText = $"Frame video '{asset.video.name}' isn't baked yet.";

            return options;
        }
    }
}
