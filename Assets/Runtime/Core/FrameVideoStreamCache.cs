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

        static FrameVideoStreamCache()
        {
            AppDomain.CurrentDomain.DomainUnload += FreeAll;
        }
        static int loadedCountValue;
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

        /// <summary>How many loads have put a whole file in memory, for tests and the bench. A failed load doesn't count.</summary>
        public static int loadedCount => Volatile.Read(ref loadedCountValue);

        /// <summary>Counts a load that put its whole file in memory. Called from the loading thread.</summary>
        internal static void CountLoaded()
        {
            Interlocked.Increment(ref loadedCountValue);
        }

        /// <summary>
        /// The bytes of the loading and loaded files in the table. A handle that left the table, because its file was written
        /// again, no longer counts, though its readers may still hold its bytes until they close.
        /// </summary>
        public static long heldBytes { get { lock (Gate) return heldBytesValue; } }

        /// <summary>
        /// Opens the stream at <paramref name="path"/> for reading. Once a second reader opens the same small stream, both read it from memory.
        /// A stream larger than <see cref="maxStreamSize"/> opens as a plain file. Throws the IO exceptions a file open throws.
        /// Dispose the result when done, from one thread at a time, like any <see cref="Stream"/>.
        /// </summary>
        public static Stream Open(string path)
        {
            FrameVideoSharedStream shared = Acquire(path);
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
        /// Returns the shared handle for the stream file at <paramref name="path"/>, or null when the file is larger than
        /// <see cref="maxStreamSize"/>. Starts the file's load once it has <see cref="minReadersToLoad"/> readers and fits
        /// <see cref="maxHeldBytes"/>. Never reads the file's contents on the calling thread.
        /// Throws the IO exceptions a file open throws. Call <see cref="Release"/> once per non-null result.
        /// </summary>
        internal static FrameVideoSharedStream Acquire(string path)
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
                    Live.Add(shared);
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

            if (shared.isCounted)
            {
                heldBytesValue -= shared.length;
                shared.isCounted = false;
            }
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
