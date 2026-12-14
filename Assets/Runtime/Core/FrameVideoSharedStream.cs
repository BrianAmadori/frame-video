using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>
    /// One stream file that several readers share. A thread-pool thread loads it whole once enough readers acquire it.
    /// <see cref="FrameVideoStreamCache.Open"/> acquires one per stream it opens, and the stream's Dispose gives it back.
    /// The loaded bytes live in unmanaged memory, so loading and dropping files never grows the managed heap.
    /// The cache frees them when the last reader releases the handle. If nothing frees them, the memory's finalizer does.
    /// </summary>
    internal sealed class FrameVideoSharedStream
    {
        /// <summary>The managed buffer a load copies the file through, kept under the large object heap's 85,000 bytes.</summary>
        const int LoadChunkSize = 80 * 1024;

        readonly ManualResetEventSlim loadEnded = new ManualResetEventSlim(false);
        readonly object bytesGate = new object();
        NativeBytes bytesValue;     // written under bytesGate, read with Volatile
        bool isFreed;               // guarded by bytesGate

        internal FrameVideoSharedStream(string path, long length, DateTime writeTime, string name)
        {
            this.path = path;
            this.length = length;
            this.writeTime = writeTime;
            this.name = name;
        }

        /// <summary>The stream file's full path.</summary>
        public string path { get; }

        /// <summary>The name of the video whose reader first opened the file, which the cache's warnings show.</summary>
        public string name { get; }

        /// <summary>The file's size in bytes when the handle was made.</summary>
        public long length { get; }

        internal DateTime writeTime { get; }

        // Guarded by the cache's lock.
        internal int readerCount;
        internal bool isInTable;
        internal bool isLoadStarted;
        internal bool isCounted;

        /// <summary>Which load this was since the domain loaded, counting from 1, so a warning lists the loads in order. 0 before the load starts.</summary>
        internal int loadOrder;

        /// <summary>True once the whole file is in memory.</summary>
        public bool isLoaded => Volatile.Read(ref bytesValue) != null;

        /// <summary>
        /// A new read-only stream over the loaded file, with its own position, or null while the file isn't loaded:
        /// before the load starts, while it runs, after it failed, or after <see cref="Free"/>. Call it from any thread.
        /// Call it only while holding a count from <see cref="FrameVideoStreamCache.Acquire"/>, so the bytes can't be freed under the stream.
        /// </summary>
        public Stream OpenStream()
        {
            NativeBytes bytes = Volatile.Read(ref bytesValue);
            if (bytes == null)
                return null;

            return new UnmanagedMemoryStream(bytes, 0, (long)bytes.ByteLength, FileAccess.Read);
        }

        /// <summary>
        /// Frees the loaded bytes. The cache calls it when the last reader releases the handle, and for every live handle when
        /// the domain unloads. A second call does nothing. A load still running then frees its bytes itself when it ends.
        /// A read still in flight on another thread holds the memory until it returns.
        /// </summary>
        internal void Free()
        {
            NativeBytes bytes;
            lock (bytesGate)
            {
                isFreed = true;
                bytes = bytesValue;
                Volatile.Write(ref bytesValue, null);
            }

            bytes?.Dispose();
        }

        /// <summary>Readies the handle for a new load. The cache calls it under its lock when it starts one.</summary>
        internal void BeginLoad()
        {
            loadEnded.Reset();
        }

        /// <summary>Ends a load that failed. The cache calls it under its lock, after giving the load's bytes back.</summary>
        internal void EndFailedLoad()
        {
            loadEnded.Set();
        }

        /// <summary>Waits until a started load ends, loaded or failed. For tests and the bench.</summary>
        public bool WaitForLoad(int millisecondsTimeout)
        {
            return loadEnded.Wait(millisecondsTimeout);
        }

        /// <summary>
        /// Reads the whole file. Runs on a thread-pool thread. A load that fails, or finds the file written again, gives its bytes
        /// back to the cache's budget, so other files can load and a later Acquire of this one can try again.
        /// </summary>
        internal void Load()
        {
            bool isFailed = true;
            try
            {
                lock (bytesGate)
                {
                    if (isFreed)
                    {
                        // Every reader released the handle before the load began, which already gave its bytes back.
                        isFailed = false;
                        return;
                    }
                }

                using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    // A file written again since Acquire stays unshared. Its readers keep reading their own file.
                    bool isSameFile = file.Length == length && File.GetLastWriteTimeUtc(path) == writeTime;
                    if (!isSameFile)
                        return;

                    NativeBytes bytes = ReadAll(file);
                    bool isPublished;
                    lock (bytesGate)
                    {
                        isPublished = !isFreed;
                        if (isPublished)
                            Volatile.Write(ref bytesValue, bytes);
                    }

                    // Every reader released the handle while the load ran, which already gave its bytes back. Nothing will read these bytes.
                    isFailed = false;
                    if (!isPublished)
                    {
                        bytes.Dispose();
                        return;
                    }

                    FrameVideoStreamCache.CountLoaded();
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is OutOfMemoryException)
            {
                // A failed load leaves the handle unloaded. Its readers keep reading their own file.
            }
            finally
            {
                // A failed load ends under the cache's lock, so a retry that starts at once can't have its own wait ended by this one.
                if (isFailed)
                    FrameVideoStreamCache.CountFailed(this);
                else
                    loadEnded.Set();
            }
        }

        /// <summary>Copies the whole file into new unmanaged memory. Frees it again if the read fails.</summary>
        static NativeBytes ReadAll(FileStream file)
        {
            long length = file.Length;
            NativeBytes bytes = NativeBytes.Allocate(length);

            try
            {
                using (UnmanagedMemoryStream target = new UnmanagedMemoryStream(bytes, 0, length, FileAccess.Write))
                {
                    byte[] chunk = new byte[(int)Math.Min(LoadChunkSize, Math.Max(1, length))];
                    long read = 0;

                    while (read < length)
                    {
                        int count = file.Read(chunk, 0, (int)Math.Min(chunk.Length, length - read));
                        if (count == 0)
                            throw new EndOfStreamException($"The stream file {file.Name} ended while it was read.");

                        target.Write(chunk, 0, count);
                        read += count;
                    }
                }

                return bytes;
            }
            catch
            {
                bytes.Dispose();
                throw;
            }
        }

        /// <summary>
        /// A block of unmanaged memory. Its handle frees the block exactly once: on Dispose, or on finalization if nothing disposed it.
        /// A read through an <see cref="UnmanagedMemoryStream"/> holds the handle open until the read returns, and a read after the
        /// free throws <see cref="ObjectDisposedException"/> instead of touching freed memory.
        /// </summary>
        sealed class NativeBytes : SafeBuffer
        {
            NativeBytes()
                : base(true)
            {
            }

            /// <summary>Allocates <paramref name="length"/> bytes. Throws <see cref="OutOfMemoryException"/> when there is no room.</summary>
            internal static NativeBytes Allocate(long length)
            {
                NativeBytes bytes = new NativeBytes();
                bytes.SetHandle(Marshal.AllocHGlobal(new IntPtr(Math.Max(1, length))));
                bytes.Initialize((ulong)length);
                return bytes;
            }

            protected override bool ReleaseHandle()
            {
                Marshal.FreeHGlobal(handle);
                return true;
            }
        }
    }
}
