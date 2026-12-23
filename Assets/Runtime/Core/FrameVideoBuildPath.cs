namespace Brian.FrameVideo
{
    /// <summary>Gives the path of a stream file in a build: StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream.</summary>
    public static class FrameVideoBuildPath
    {
        /// <summary>The folder under StreamingAssets that holds the stream files in a build.</summary>
        public const string Folder = "FrameVideos";

        /// <summary>Returns the stream file's name, such as abc123.fvstream, or null when the ID is empty.</summary>
        public static string FileName(string streamId)
        {
            if (string.IsNullOrEmpty(streamId))
                return null;

            return streamId + FrameVideoStreamFormat.FileExtension;
        }

        /// <summary>
        /// Returns the stream file's path under StreamingAssets, such as FrameVideos/abc123.fvstream, or null when the ID is empty.
        /// </summary>
        public static string Of(string streamId)
        {
            string fileName = FileName(streamId);
            if (fileName == null)
                return null;

            return Folder + "/" + fileName;
        }
    }
}
