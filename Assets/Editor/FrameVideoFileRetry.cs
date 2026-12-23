using System;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Retries a file operation that fails while another process locks the file, as an antivirus does with new files on Windows.
    /// </summary>
    static class FrameVideoFileRetry
    {
        /// <summary>The waits between tries, in milliseconds: about 1.5 seconds in all.</summary>
        static readonly int[] Waits = { 50, 100, 200, 400, 800 };

        /// <summary>
        /// Runs <paramref name="fileOperation"/>, and tries again after a short wait each time it throws
        /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>.
        /// </summary>
        /// <remarks>Throws the last exception once the tries run out.</remarks>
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

        /// <summary>Deletes the file or folder at <paramref name="path"/>, if it exists, and retries while it's locked.</summary>
        /// <remarks>When it still can't, logs a warning instead of throwing, because a leftover temp file doesn't break anything.</remarks>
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
