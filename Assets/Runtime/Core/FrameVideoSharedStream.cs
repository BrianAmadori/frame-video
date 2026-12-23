using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Brian.FrameVideo
{
    /// <summary>One stream file in memory, which several readers share.</summary>
    /// <remarks>
    /// A thread-pool thread loads the whole file once enough readers acquire it.
    /// A stream from <see cref="FrameVideoStreamCache.Open"/> that shares the file holds one count, and gives it back on Dispose.
    /// The cache frees the bytes when the last reader releases the handle. If that never happens, the finalizer of the memory frees them.
    /// The bytes are in unmanaged memory, so loading files never grows the managed heap.
    /// </remarks>
    internal sealed class FrameVideoSharedStream
    {
        /// <summary>The size of the copy buffer in bytes, below the 85,000 of the large object heap.</summary>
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

        /// <summary>The path that the stream file was opened with.</summary>
        public string path { get; }

        /// <summary>The name for the cache's warnings: the first video that shared the file, or the file name.</summary>
        public string name { get; }

        /// <summary>The file's size in bytes when the handle was created.</summary>
        public long length { get; }

        internal DateTime writeTime { get; }

        // Guarded by the cache's lock.
        internal int readerCount;
        internal bool isInTable;
        internal bool isLoadStarted;
        internal bool isCounted;

        /// <summary>The number of this load since the domain loaded, or 0 before it starts.</summary>
        /// <remarks>Counts from 1, and the warnings list the loads in this order. Guarded by the cache's lock.</remarks>
        internal int loadOrder;

        /// <summary>True while the whole file is in memory.</summary>
        public bool isLoaded => Volatile.Read(ref bytesValue) != null;

        /// <summary>Returns a new read-only stream over the loaded bytes, or null while the file isn't loaded.</summary>
        /// <remarks>
        /// Call it from any thread, but only while you hold a count from <see cref="FrameVideoStreamCache.Acquire"/>.
        /// Without a count, the bytes could be freed under the stream. Each stream has its own position.
        /// Returns null before the load ends, after it failed, and after <see cref="Free"/>.
        /// </remarks>
        public Stream OpenStream()
        {
            NativeBytes bytes = Volatile.Read(ref bytesValue);
            if (bytes == null)
                return null;

            return new UnmanagedMemoryStream(bytes, 0, (long)bytes.ByteLength, FileAccess.Read);
        }

        /// <summary>Frees the loaded bytes. Safe to call twice.</summary>
        /// <remarks>
        /// Call it when the last reader releases the handle, or when the domain unloads.
        /// A load that is still running frees its own bytes when it ends.
        /// A read that is still running on another thread keeps the memory until it returns.
        /// </remarks>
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

        /// <summary>Resets the handle for a new load. Call it under the cache's lock.</summary>
        internal void BeginLoad()
        {
            loadEnded.Reset();
        }

        /// <summary>Ends the wait for a failed load.</summary>
        /// <remarks>Call it under the cache's lock, after giving back the load's bytes.</remarks>
        internal void EndFailedLoad()
        {
            loadEnded.Set();
        }

        /// <summary>Waits until a started load ends, for tests and the bench. Returns false on a timeout.</summary>
        public bool WaitForLoad(int millisecondsTimeout)
        {
            return loadEnded.Wait(millisecondsTimeout);
        }

        /// <summary>Loads the whole file into memory, on a thread-pool thread.</summary>
        /// <remarks>
        /// When the load fails, or the file was written again, its bytes go back to the cache's budget.
        /// Then other files can load, and a later Acquire can try again.
        /// </remarks>
        internal void Load()
        {
            bool isFailed = true;
            try
            {
                lock (bytesGate)
                {
                    if (isFreed)
                    {
                        // Not a failed load, because the last release already gave its bytes back.
                        isFailed = false;
                        return;
                    }
                }

                using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    // Don't load a newer file, because the handle is for the older one.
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

                    // Not a failed load even without readers, because the last release gave its bytes back.
                    isFailed = false;
                    if (!isPublished)
                    {
                        // Free the bytes here, because every reader left while the load ran.
                        bytes.Dispose();
                        return;
                    }

                    FrameVideoStreamCache.CountLoaded();
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is OutOfMemoryException)
            {
                // Leave the handle unloaded, because its readers keep reading their own file.
            }
            finally
            {
                // End a failed load under the cache's lock, or it could end a retry's wait.
                if (isFailed)
                    FrameVideoStreamCache.CountFailed(this);
                else
                    loadEnded.Set();
            }
        }

        /// <summary>Copies the whole file into new unmanaged memory, and frees it if the read fails.</summary>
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

        /// <summary>A buffer of unmanaged memory, freed exactly once, on Dispose or by its finalizer.</summary>
        /// <remarks>
        /// A read through an <see cref="UnmanagedMemoryStream"/> keeps the memory until it returns.
        /// A read after the free throws <see cref="ObjectDisposedException"/>.
        /// </remarks>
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
