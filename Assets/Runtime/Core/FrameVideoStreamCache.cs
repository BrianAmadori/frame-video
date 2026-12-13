using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shares small streams between the readers that read them: one copy in memory per stream, loaded off the main thread.
    /// Open a stream with <see cref="Open"/> and dispose it when done.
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

        /// <summary>Every handle with readers, in the table or not. A file written again leaves the table, but its readers keep its handle.</summary>
        static readonly HashSet<FrameVideoSharedStream> Live = new HashSet<FrameVideoSharedStream>();
        static long maxStreamSizeValue = DefaultMaxStreamSize;
        static long maxHeldBytesValue = DefaultMaxHeldBytes;
        static int minReadersToLoadValue = DefaultMinReadersToLoad;
        static int loadCountValue;
        static int loadedCountValue;
        static long heldBytesValue;

        /// <summary>True once a warning reported the cache past its budget. It re-arms once the cache is back within the budget.</summary>
        static bool isOverBudgetWarned;

        static FrameVideoStreamCache()
        {
            AppDomain.CurrentDomain.DomainUnload += FreeAll;
        }

        /// <summary>
        /// Receives the cache's warnings, as when a video set to <see cref="FrameVideoLoadType.CompressedInMemory"/> takes it past
        /// <see cref="maxHeldBytes"/>. The runtime logs them to the console. Called on the thread that opened the stream.
        /// </summary>
        public static event Action<string> warning;

        /// <summary>
        /// The largest stream file, in bytes, that a video set to <see cref="FrameVideoLoadType.Auto"/> shares. A larger one streams.
        /// 0 keeps every Auto video streaming. Project Settings > Frame Video sets it.
        /// </summary>
        public static long maxStreamSize
        {
            get { lock (Gate) return maxStreamSizeValue; }
            set { lock (Gate) maxStreamSizeValue = Math.Max(0, value); }
        }

        /// <summary>
        /// The most bytes the cache loads across all files. An Auto load that would pass it waits for a later Acquire.
        /// A <see cref="FrameVideoLoadType.CompressedInMemory"/> load passes it, with a <see cref="warning"/>. Project Settings > Frame Video sets it.
        /// </summary>
        public static long maxHeldBytes
        {
            get { lock (Gate) return maxHeldBytesValue; }
            set { lock (Gate) maxHeldBytesValue = Math.Max(0, value); }
        }

        /// <summary>How many readers must acquire an Auto file before it loads. 1 loads on the first reader.</summary>
        public static int minReadersToLoad
        {
            get { lock (Gate) return minReadersToLoadValue; }
            set { lock (Gate) minReadersToLoadValue = Math.Max(1, value); }
        }

        /// <summary>How many loads the cache has started, for tests and the bench.</summary>
        public static int loadCount { get { lock (Gate) return loadCountValue; } }

        /// <summary>How many loads have put a whole file in memory, for tests and the bench. A failed load doesn't count.</summary>
        public static int loadedCount => Volatile.Read(ref loadedCountValue);

        /// <summary>Counts a load that put its whole file in memory. Called from the loading thread.</summary>
        internal static void CountLoaded()
        {
            Interlocked.Increment(ref loadedCountValue);
        }

        /// <summary>
        /// Gives back the budget of a load that failed or found its file written again, and lets a later Acquire start the load again.
        /// Called from the loading thread. A handle that <see cref="Drop"/> already uncounted, because its last reader released it
        /// or its file left the table, isn't subtracted twice.
        /// </summary>
        internal static void CountFailed(FrameVideoSharedStream shared)
        {
            lock (Gate)
            {
                shared.isLoadStarted = false;
                Uncount(shared);
                shared.EndFailedLoad();
            }
        }

        /// <summary>
        /// The bytes of the loading and loaded files in the table. A handle that left the table, because its file was written
        /// again, no longer counts, though its readers may still hold its bytes until they close.
        /// </summary>
        public static long heldBytes { get { lock (Gate) return heldBytesValue; } }

        /// <summary>
        /// Opens the stream at <paramref name="path"/> for reading, loaded into memory or not by <paramref name="loadType"/>.
        /// Every reader that opens a file after its load started reads the shared bytes, whatever its own load type.
        /// A reader the cache left on its own file, a Streaming one or an Auto one over <see cref="maxStreamSize"/>, keeps reading from disk
        /// even if a later reader loads the file.
        /// Throws the IO exceptions a file open throws. Dispose the result when done, from one thread at a time, like any <see cref="Stream"/>.
        /// </summary>
        /// <param name="path">The stream file.</param>
        /// <param name="loadType">Whether this reader's video streams, loads into memory, or leaves it to the cache's rule.</param>
        /// <param name="name">The video's name, which a warning shows. Null shows the file name.</param>
        public static Stream Open(string path, FrameVideoLoadType loadType = FrameVideoLoadType.Auto, string name = null)
        {
            FrameVideoSharedStream shared = Acquire(path, loadType, name);
            if (shared == null)
                return OpenFile(path);

            try
            {
                // A stream opened after the load reads the shared bytes at once and never opens the file.
                Stream bytes = shared.OpenStream();
                if (bytes != null)
                    return new SharedStream(shared, bytes, true);

                return new SharedStream(shared, OpenFile(path), false);
            }
            catch
            {
                Release(shared);
                throw;
            }
        }

        static FileStream OpenFile(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        /// <summary>
        /// Returns the shared handle for the stream file at <paramref name="path"/>, or null when this reader streams the file on its own.
        /// Never reads the file's contents on the calling thread. Throws the IO exceptions a file open throws.
        /// Call <see cref="Release"/> once per non-null result.
        /// <list type="bullet">
        /// <item>Any load type joins a file whose load has started. A reader that got null before then stays on its own file.</item>
        /// <item><see cref="FrameVideoLoadType.Auto"/> returns null for a file over <see cref="maxStreamSize"/>. It starts the load once the file has
        /// <see cref="minReadersToLoad"/> readers and fits <see cref="maxHeldBytes"/>.</item>
        /// <item><see cref="FrameVideoLoadType.Streaming"/> returns null unless the load has started.</item>
        /// <item><see cref="FrameVideoLoadType.CompressedInMemory"/> starts the load at once, past both limits, and warns when it takes the cache past the budget.</item>
        /// </list>
        /// </summary>
        internal static FrameVideoSharedStream Acquire(string path, FrameVideoLoadType loadType = FrameVideoLoadType.Auto, string name = null)
        {
            FileInfo info = new FileInfo(path);
            long length = info.Length;                  // throws FileNotFoundException for a missing file
            DateTime writeTime = info.LastWriteTimeUtc;
            FrameVideoSharedStream toLoad = null;
            FrameVideoSharedStream shared;
            string overBudgetWarning = null;

            lock (Gate)
            {
                bool isKnown = Entries.TryGetValue(path, out shared) && shared.length == length && shared.writeTime == writeTime;

                // Memory is cheaper than the disk once it's paid for, so any reader shares a load that has started.
                bool joinsLoad = isKnown && shared.isLoadStarted;
                if (!joinsLoad)
                {
                    bool isStreamed = loadType == FrameVideoLoadType.Streaming
                        || (loadType == FrameVideoLoadType.Auto && length > maxStreamSizeValue);

                    if (isStreamed)
                        return null;
                }

                if (!isKnown)
                {
                    // A handle for an older write of the file leaves the table. Its readers keep what they hold.
                    if (shared != null)
                        Drop(shared);

                    shared = new FrameVideoSharedStream(path, length, writeTime, name ?? Path.GetFileName(path)) { isInTable = true };
                    Entries[path] = shared;
                    Live.Add(shared);
                }

                shared.readerCount++;

                bool isWanted = loadType == FrameVideoLoadType.CompressedInMemory
                    || (shared.readerCount >= minReadersToLoadValue && heldBytesValue + length <= maxHeldBytesValue);

                if (!shared.isLoadStarted && isWanted)
                {
                    shared.isLoadStarted = true;
                    shared.isCounted = true;
                    shared.BeginLoad();
                    heldBytesValue += length;
                    shared.loadOrder = ++loadCountValue;
                    toLoad = shared;

                    if (heldBytesValue > maxHeldBytesValue && !isOverBudgetWarned)
                    {
                        isOverBudgetWarned = true;
                        overBudgetWarning = OverBudgetWarning();
                    }
                }
            }

            if (toLoad != null)
                ThreadPool.QueueUserWorkItem(_ => toLoad.Load());

            if (overBudgetWarning != null)
                warning?.Invoke(overBudgetWarning);

            return shared;
        }

        // Call while holding Gate.
        static string OverBudgetWarning()
        {
            List<FrameVideoSharedStream> loaded = new List<FrameVideoSharedStream>();
            foreach (FrameVideoSharedStream shared in Entries.Values)
            {
                if (shared.isCounted)
                    loaded.Add(shared);
            }

            loaded.Sort((a, b) => a.loadOrder.CompareTo(b.loadOrder));
            List<string> parts = new List<string>(loaded.Count);
            foreach (FrameVideoSharedStream shared in loaded)
                parts.Add($"{shared.name} ({FormatSize(shared.length)})");

            return $"Frame videos loaded into memory hold {FormatSize(heldBytesValue)}, past the cache budget of {FormatSize(maxHeldBytesValue)} "
                + $"in Project Settings > Frame Video, because a video or surface is set to Compressed In Memory. Loaded: {string.Join(", ", parts)}.";
        }

        /// <summary>A size for a message: whole bytes, KB or MB, with 1024 bytes to the KB.</summary>
        internal static string FormatSize(long bytes)
        {
            const long Kilobyte = 1024;
            const long Megabyte = 1024 * Kilobyte;

            if (bytes >= Megabyte)
                return (bytes % Megabyte == 0 ? (bytes / Megabyte).ToString() : (bytes / (double)Megabyte).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)) + " MB";

            if (bytes >= Kilobyte)
                return (bytes % Kilobyte == 0 ? (bytes / Kilobyte).ToString() : (bytes / (double)Kilobyte).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)) + " KB";

            return bytes + " bytes";
        }

        /// <summary>
        /// Gives back a handle <see cref="Acquire"/> returned. The last reader's release drops the file from the table
        /// and frees its bytes.
        /// </summary>
        internal static void Release(FrameVideoSharedStream shared)
        {
            bool isLast;
            lock (Gate)
            {
                shared.readerCount--;
                isLast = shared.readerCount == 0;
                if (isLast)
                {
                    Drop(shared);
                    Live.Remove(shared);
                }
            }

            if (isLast)
                shared.Free();
        }

        /// <summary>
        /// Frees every handle's bytes when the domain unloads, as on a script reload in the editor, so no unmanaged memory
        /// outlives it. A stream still open then throws <see cref="ObjectDisposedException"/> if read.
        /// </summary>
        static void FreeAll(object sender, EventArgs args)
        {
            FrameVideoSharedStream[] all;
            lock (Gate)
            {
                all = new FrameVideoSharedStream[Live.Count];
                Live.CopyTo(all);
                Live.Clear();
            }

            foreach (FrameVideoSharedStream shared in all)
                shared.Free();
        }

        // Call while holding Gate.
        static void Drop(FrameVideoSharedStream shared)
        {
            if (shared.isInTable)
            {
                Entries.Remove(shared.path);
                shared.isInTable = false;
            }

            Uncount(shared);
        }

        // Call while holding Gate.
        static void Uncount(FrameVideoSharedStream shared)
        {
            if (!shared.isCounted)
                return;

            heldBytesValue -= shared.length;
            shared.isCounted = false;

            if (heldBytesValue <= maxHeldBytesValue)
                isOverBudgetWarned = false;
        }

        /// <summary>
        /// Reads from its own file until the shared load ends, then from the shared bytes, at the same position.
        /// Like a <see cref="FileStream"/>, it serves one thread at a time. The swap needs no lock of its own.
        /// </summary>
        internal sealed class SharedStream : Stream
        {
            readonly FrameVideoSharedStream shared;
            Stream current;
            bool isOnSharedBytes;
            bool isDisposed;

            internal SharedStream(FrameVideoSharedStream shared, Stream current, bool isOnSharedBytes)
            {
                this.shared = shared;
                this.current = current;
                this.isOnSharedBytes = isOnSharedBytes;
            }

            /// <summary>The handle this stream holds a count on, for tests.</summary>
            internal FrameVideoSharedStream sharedStream => shared;

            /// <summary>True once this stream reads the shared bytes instead of its file, for tests.</summary>
            internal bool isReadingSharedBytes => isOnSharedBytes;

            public override bool CanRead => !isDisposed;
            public override bool CanSeek => !isDisposed;
            public override bool CanWrite => false;

            public override long Length
            {
                get
                {
                    ThrowIfDisposed();
                    return current.Length;
                }
            }

            public override long Position
            {
                get
                {
                    ThrowIfDisposed();
                    return current.Position;
                }
                set => Seek(value, SeekOrigin.Begin);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ThrowIfDisposed();
                MoveToSharedBytes();
                return current.Read(buffer, offset, count);
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                ThrowIfDisposed();
                MoveToSharedBytes();
                return current.Seek(offset, origin);
            }

            public override void Flush()
            {
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException("A frame video stream is read-only.");
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException("A frame video stream is read-only.");
            }

            /// <summary>
            /// The backstop for a stream nobody disposed: it still gives its count back, so the last count frees the shared bytes.
            /// The cache's table holds the handle, so the bytes' own finalizer can't run while a count is outstanding.
            /// </summary>
            ~SharedStream()
            {
                Dispose(false);
            }

            protected override void Dispose(bool disposing)
            {
                if (!isDisposed)
                {
                    isDisposed = true;

                    // A finalizer leaves the file or byte stream to its own finalizer.
                    if (disposing)
                        current.Dispose();

                    Release(shared);
                }

                base.Dispose(disposing);
            }

            void MoveToSharedBytes()
            {
                if (isOnSharedBytes)
                    return;

                Stream bytes = shared.OpenStream();
                if (bytes == null)
                    return;

                bytes.Position = current.Position;
                current.Dispose();
                current = bytes;
                isOnSharedBytes = true;
            }

            void ThrowIfDisposed()
            {
                if (isDisposed)
                    throw new ObjectDisposedException(nameof(SharedStream));
            }
        }
    }
}
