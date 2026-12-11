using System;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// One stream file that several readers share. A thread-pool thread loads it whole once enough readers acquire it.
    /// <see cref="FrameVideoStreamCache.Open"/> acquires one per stream it opens, and the stream's Dispose gives it back.
    /// </summary>
    internal sealed class FrameVideoSharedStream
    {
        readonly ManualResetEventSlim loadEnded = new ManualResetEventSlim(false);
        byte[] bytesValue;

        internal FrameVideoSharedStream(string path, long length, DateTime writeTime)
        {
            this.path = path;
            this.length = length;
            this.writeTime = writeTime;
        }

        /// <summary>The stream file's full path.</summary>
        public string path { get; }

        /// <summary>The file's size in bytes when the handle was made.</summary>
        public long length { get; }

        internal DateTime writeTime { get; }

        // Guarded by the cache's lock.
        internal int readerCount;
        internal bool isInTable;
        internal bool isLoadStarted;
        internal bool isCounted;

        /// <summary>True once the whole file is in memory.</summary>
        public bool isLoaded => Volatile.Read(ref bytesValue) != null;

        /// <summary>
        /// A new read-only stream over the loaded file, with its own position, or null while the file isn't loaded:
        /// before the load starts, while it runs, or after it failed. Call it from any thread.
        /// </summary>
        public Stream OpenStream()
        {
            byte[] bytes = Volatile.Read(ref bytesValue);
            if (bytes == null)
                return null;

            return new MemoryStream(bytes, false);
        }

        /// <summary>Waits until a started load ends, loaded or failed. For tests and the bench.</summary>
        public bool WaitForLoad(int millisecondsTimeout)
        {
            return loadEnded.Wait(millisecondsTimeout);
        }

        /// <summary>Reads the whole file. Runs on a thread-pool thread.</summary>
        internal void Load()
        {
            try
            {
                using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    // A file written again since Acquire stays unshared. Its readers keep reading their own file.
                    bool isSameFile = file.Length == length && File.GetLastWriteTimeUtc(path) == writeTime;
                    if (!isSameFile)
                        return;

                    Volatile.Write(ref bytesValue, ReadAll(file));
                    FrameVideoStreamCache.CountLoaded();
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is OutOfMemoryException)
            {
                // A failed load leaves the handle unloaded. Its readers keep reading their own file.
            }
            finally
            {
                loadEnded.Set();
            }
        }

        static byte[] ReadAll(FileStream file)
        {
            byte[] bytes = new byte[file.Length];
            int read = 0;

            while (read < bytes.Length)
            {
                int count = file.Read(bytes, read, bytes.Length - read);
                if (count == 0)
                    throw new EndOfStreamException($"The stream file {file.Name} ended while it was read.");

                read += count;
            }

            return bytes;
        }
    }
}
