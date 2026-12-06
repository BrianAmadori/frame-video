using System;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Retries a file operation that fails because another process briefly holds the file, as an antivirus scan of a file that was
    /// just written does on Windows.
    /// </summary>
    static class FrameVideoFileRetry
    {
        /// <summary>The waits between tries, in milliseconds: about 1.5 seconds in all.</summary>
        static readonly int[] Waits = { 50, 100, 200, 400, 800 };

        /// <summary>
        /// Runs <paramref name="fileOperation"/>, and runs it again after a short wait each time it throws
        /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>. Throws the last failure once the tries run out.
        /// </summary>
        public static void WhileLocked(Action fileOperation)
        {
            for (int i = 0; i < Waits.Length; i++)
            {
                try
                {
                    fileOperation();
                    return;
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    Thread.Sleep(Waits[i]);
                }
            }

            fileOperation();
        }

        /// <summary>
        /// Deletes the file or folder at <paramref name="path"/> when it exists, retrying while it's locked.
        /// Logs a warning instead of throwing when it still can't, since a leftover temp file breaks nothing.
        /// </summary>
        public static void DeleteLeftover(string path)
        {
            try
            {
                WhileLocked(() =>
                {
                    if (Directory.Exists(path))
                        Directory.Delete(path, true);
                    else if (File.Exists(path))
                        File.Delete(path);
                });
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                UnityEngine.Debug.LogWarning($"Frame Video couldn't remove its temp file {path}: {exception.Message}");
            }
        }
    }
}
