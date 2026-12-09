using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shares stream files between the readers that read them: one copy in memory per file, loaded off the main thread.
    /// Call <see cref="Acquire"/> and <see cref="Release"/> from the main thread.
    /// </summary>
    public static class FrameVideoStreamCache
    {
        /// <summary>The default largest file the cache shares: 32 MB.</summary>
        public const long DefaultMaxStreamSize = 32L * 1024 * 1024;

        /// <summary>The default most bytes the cache holds across all files: 64 MB.</summary>
        public const long DefaultMaxHeldBytes = 64L * 1024 * 1024;

        /// <summary>The default number of readers a file needs before it loads.</summary>
        public const int DefaultMinReadersToLoad = 2;

        static readonly object Gate = new object();
        static readonly Dictionary<string, FrameVideoSharedStream> Entries = new Dictionary<string, FrameVideoSharedStream>();
        static long maxStreamSizeValue = DefaultMaxStreamSize;
        static long maxHeldBytesValue = DefaultMaxHeldBytes;
        static int minReadersToLoadValue = DefaultMinReadersToLoad;
        static int loadCountValue;
        static long heldBytesValue;

        /// <summary>The largest stream file, in bytes, that the cache shares. 0 turns the cache off.</summary>
        public static long maxStreamSize
        {
            get { lock (Gate) return maxStreamSizeValue; }
            set { lock (Gate) maxStreamSizeValue = Math.Max(0, value); }
        }

        /// <summary>The most bytes the cache loads across all files. A load that would pass it waits for a later Acquire.</summary>
        public static long maxHeldBytes
        {
            get { lock (Gate) return maxHeldBytesValue; }
            set { lock (Gate) maxHeldBytesValue = Math.Max(0, value); }
        }

        /// <summary>How many readers must acquire a file before it loads. 1 loads on the first reader.</summary>
        public static int minReadersToLoad
        {
            get { lock (Gate) return minReadersToLoadValue; }
            set { lock (Gate) minReadersToLoadValue = Math.Max(1, value); }
        }

        /// <summary>How many loads the cache has started, for tests and the bench.</summary>
        public static int loadCount { get { lock (Gate) return loadCountValue; } }

        /// <summary>
        /// The bytes of the loading and loaded files in the table. A handle that left the table, because its file was written
        /// again, no longer counts, though its readers may still hold its bytes until they close.
        /// </summary>
        public static long heldBytes { get { lock (Gate) return heldBytesValue; } }

        /// <summary>
        /// Returns the shared handle for the stream file at <paramref name="path"/>, or null when the file is larger than
        /// <see cref="maxStreamSize"/>. Starts the file's load once it has <see cref="minReadersToLoad"/> readers and fits
        /// <see cref="maxHeldBytes"/>. Never reads the file's contents on the calling thread.
        /// Throws the IO exceptions a file open throws. Call <see cref="Release"/> once per non-null result.
        /// </summary>
        public static FrameVideoSharedStream Acquire(string path)
        {
            FileInfo info = new FileInfo(path);
            long length = info.Length;                  // throws FileNotFoundException for a missing file
            DateTime writeTime = info.LastWriteTimeUtc;
            FrameVideoSharedStream toLoad = null;
            FrameVideoSharedStream shared;

            lock (Gate)
            {
                if (length > maxStreamSizeValue)
                    return null;

                bool isKnown = Entries.TryGetValue(path, out shared) && shared.length == length && shared.writeTime == writeTime;
                if (!isKnown)
                {
                    // A handle for an older write of the file leaves the table. Its readers keep what they hold.
                    if (shared != null)
                        Drop(shared);

                    shared = new FrameVideoSharedStream(path, length, writeTime) { isInTable = true };
                    Entries[path] = shared;
                }

                shared.readerCount++;

                bool startsLoad = !shared.isLoadStarted
                    && shared.readerCount >= minReadersToLoadValue
                    && heldBytesValue + length <= maxHeldBytesValue;

                if (startsLoad)
                {
                    shared.isLoadStarted = true;
                    shared.isCounted = true;
                    heldBytesValue += length;
                    loadCountValue++;
                    toLoad = shared;
                }
            }

            if (toLoad != null)
                ThreadPool.QueueUserWorkItem(_ => toLoad.Load());

            return shared;
        }

        /// <summary>Gives back a handle <see cref="Acquire"/> returned. The last reader's release drops the file from the table.</summary>
        public static void Release(FrameVideoSharedStream shared)
        {
            lock (Gate)
            {
                shared.readerCount--;
                if (shared.readerCount == 0)
                    Drop(shared);
            }
        }

        // Call while holding Gate.
        static void Drop(FrameVideoSharedStream shared)
        {
            if (shared.isInTable)
            {
                Entries.Remove(shared.path);
                shared.isInTable = false;
            }

            if (shared.isCounted)
            {
                heldBytesValue -= shared.length;
                shared.isCounted = false;
            }
        }
    }
}
