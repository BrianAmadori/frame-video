namespace Brian.FrameVideo
{
    /// <summary>
    /// Names where a frame video's stream file goes in a build: StreamingAssets/FrameVideos/&lt;streamId&gt;.fvstream.
    /// </summary>
    public static class FrameVideoBuildPath
    {
        /// <summary>The folder under StreamingAssets that holds the stream files in a build.</summary>
        public const string Folder = "FrameVideos";

        /// <summary>
        /// Returns the file name of the stream file named <paramref name="streamId"/>, such as abc123.fvstream,
        /// or null when the stream ID is empty.
        /// </summary>
        public static string FileName(string streamId)
        {
            if (string.IsNullOrEmpty(streamId))
                return null;

            return streamId + FrameVideoStreamFormat.FileExtension;
        }

        /// <summary>
        /// Returns the path, relative to StreamingAssets, of the stream file named <paramref name="streamId"/>,
        /// such as FrameVideos/abc123.fvstream, or null when the stream ID is empty.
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
