using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>Shares stream files between readers, with one copy in memory per file.</summary>
    /// <remarks>Open a stream with <see cref="Open"/>, and dispose it when done. Files load off the main thread.</remarks>
    public static class FrameVideoStreamCache
    {
        /// <summary>The default of <see cref="maxStreamSize"/>, 32 MB.</summary>
        public const long DefaultMaxStreamSize = 32L * 1024 * 1024;

        /// <summary>The default of <see cref="maxHeldBytes"/>, 64 MB.</summary>
        public const long DefaultMaxHeldBytes = 64L * 1024 * 1024;

        /// <summary>The default of <see cref="minReadersToLoad"/>.</summary>
        public const int DefaultMinReadersToLoad = 2;

        static readonly object Gate = new object();
        static readonly Dictionary<string, FrameVideoSharedStream> Entries = new Dictionary<string, FrameVideoSharedStream>();

        /// <summary>Every handle with readers, even one that left the table because its file was written again.</summary>
        static readonly HashSet<FrameVideoSharedStream> Live = new HashSet<FrameVideoSharedStream>();
        static long maxStreamSizeValue = DefaultMaxStreamSize;
        static long maxHeldBytesValue = DefaultMaxHeldBytes;
        static int minReadersToLoadValue = DefaultMinReadersToLoad;
        static int loadCountValue;
        static int loadedCountValue;
        static long heldBytesValue;

        /// <summary>True after a budget warning, until a file stops counting and the rest fits the budget.</summary>
        static bool isOverBudgetWarned;

        static FrameVideoStreamCache()
        {
            AppDomain.CurrentDomain.DomainUnload += FreeAll;
        }

        /// <summary>
        /// Raised with a message when a <see cref="FrameVideoLoadType.CompressedInMemory"/> video takes the cache past <see cref="maxHeldBytes"/>.
        /// </summary>
        /// <remarks>Runs on the thread that opened the stream.</remarks>
        public static event Action<string> warning;

        /// <summary>The largest stream file, in bytes, that an <see cref="FrameVideoLoadType.Auto"/> video loads. 0 loads none.</summary>
        /// <remarks>
        /// A larger file plays from disk, unless another reader already started to load it. Project Settings > Frame Video sets the limit.
        /// </remarks>
        public static long maxStreamSize
        {
            get { lock (Gate) return maxStreamSizeValue; }
            set { lock (Gate) maxStreamSizeValue = Math.Max(0, value); }
        }

        /// <summary>The most bytes that the cache loads, across all files.</summary>
        /// <remarks>
        /// An <see cref="FrameVideoLoadType.Auto"/> file that doesn't fit has to wait for a later <see cref="Acquire"/>.
        /// A <see cref="FrameVideoLoadType.CompressedInMemory"/> file loads anyway, with a <see cref="warning"/>.
        /// Project Settings > Frame Video sets the limit.
        /// </remarks>
        public static long maxHeldBytes
        {
            get { lock (Gate) return maxHeldBytesValue; }
            set { lock (Gate) maxHeldBytesValue = Math.Max(0, value); }
        }

        /// <summary>How many readers must have an Auto file open before it loads.</summary>
        public static int minReadersToLoad
        {
            get { lock (Gate) return minReadersToLoadValue; }
            set { lock (Gate) minReadersToLoadValue = Math.Max(1, value); }
        }

        /// <summary>How many loads the cache has started, for tests and the bench.</summary>
        public static int loadCount { get { lock (Gate) return loadCountValue; } }

        /// <summary>How many loads have succeeded, for tests and the bench.</summary>
        public static int loadedCount => Volatile.Read(ref loadedCountValue);

        /// <summary>Counts a load that succeeded. Called from the loading thread.</summary>
        internal static void CountLoaded()
        {
            Interlocked.Increment(ref loadedCountValue);
        }

        /// <summary>Gives back the bytes of a failed load, so a later <see cref="Acquire"/> can retry it.</summary>
        /// <remarks>Called from the loading thread. A handle that <see cref="Drop"/> already uncounted isn't subtracted twice.</remarks>
        internal static void CountFailed(FrameVideoSharedStream shared)
        {
            lock (Gate)
            {
                shared.isLoadStarted = false;
                Uncount(shared);
                shared.EndFailedLoad();
            }
        }

        /// <summary>The bytes of the files that are in memory or still loading.</summary>
        /// <remarks>When a file is written again, its old bytes stop counting, but can stay in memory until their readers close.</remarks>
        public static long heldBytes { get { lock (Gate) return heldBytesValue; } }

        /// <summary>Opens the stream file at <paramref name="path"/> for reading, from disk or from memory.</summary>
        /// <remarks>
        /// Dispose the stream when done, and use it from one thread at a time. Throws the same IO exceptions as opening a file.
        /// Once a load has started, every reader that opens the file gets the shared bytes when they are ready.
        /// A reader that was left on its own file (Streaming, or Auto over <see cref="maxStreamSize"/>) keeps reading from disk,
        /// even if a later reader loads the file.
        /// </remarks>
        /// <param name="path">The stream file.</param>
        /// <param name="loadType">Whether this reader plays from disk or from memory. Auto follows the limits of the cache.</param>
        /// <param name="name">The video's name, for the warnings. Null uses the file name.</param>
        public static Stream Open(string path, FrameVideoLoadType loadType = FrameVideoLoadType.Auto, string name = null)
        {
            FrameVideoSharedStream shared = Acquire(path, loadType, name);
            if (shared == null)
                return OpenFile(path);

            try
            {
                // Skip the file when its bytes are already in memory.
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

        /// <summary>Returns the shared handle of the stream file at <paramref name="path"/>, or null when this reader must open its own file.</summary>
        /// <remarks>
        /// Call <see cref="Release"/> once per handle. Never reads the file's contents on the calling thread.
        /// Throws an IO exception when it can't find the file.
        /// <list type="bullet">
        /// <item>Any load type gets the handle of a file whose load has started. A reader that got null before that stays on its own file.</item>
        /// <item><see cref="FrameVideoLoadType.Auto"/> returns null for a file over <see cref="maxStreamSize"/>. It starts the load once the file has
        /// <see cref="minReadersToLoad"/> readers and fits <see cref="maxHeldBytes"/>.</item>
        /// <item><see cref="FrameVideoLoadType.Streaming"/> returns null unless the load has started.</item>
        /// <item><see cref="FrameVideoLoadType.CompressedInMemory"/> starts the load at once, past both limits.
        /// It warns when the cache goes past its budget.</item>
        /// </list>
        /// </remarks>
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

                // Any reader joins a started load, because it costs no more memory.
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
                    // Take the older file's handle out of the table. Its readers keep it.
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

            return $"Frame videos in memory use {FormatSize(heldBytesValue)}, over the {FormatSize(maxHeldBytesValue)} Memory Budget "
                + $"in Project Settings > Frame Video. Loaded: {string.Join(", ", parts)}.";
        }

        /// <summary>Returns a size as text, in bytes, KB or MB.</summary>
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

        /// <summary>Gives back a handle from <see cref="Acquire"/>. The last release frees its bytes.</summary>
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

        /// <summary>Frees the bytes of every handle when the domain unloads, or they would outlive it.</summary>
        /// <remarks>
        /// A script reload in the editor unloads the domain too. After that, reading the shared bytes throws <see cref="ObjectDisposedException"/>.
        /// </remarks>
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

        /// <summary>Reads from its own file until the shared bytes are loaded, then from those.</summary>
        /// <remarks>Use it from one thread at a time, because the swap has no lock of its own.</remarks>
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

            /// <summary>The handle that this stream releases on Dispose, for tests.</summary>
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

            /// <summary>Releases the handle of a stream that nobody disposed, or its bytes would stay in memory.</summary>
            /// <remarks>The finalizer of the bytes can't free them, because the cache keeps every handle that has readers.</remarks>
            ~SharedStream()
            {
                Dispose(false);
            }

            protected override void Dispose(bool disposing)
            {
                if (!isDisposed)
                {
                    isDisposed = true;

                    // A finalizer can't touch the inner stream, because it may already be finalized.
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
