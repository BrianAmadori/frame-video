using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Compresses a bake's chunks to BC1 or BC7, in the order they come. Submit each chunk, then take back each one's compressed blocks.
    /// A compressor may work on several chunks at once, so check <see cref="inFlight"/> before submitting more.
    /// </summary>
    abstract class FrameVideoChunkCompressor : IDisposable
    {
        /// <summary>The compressor's name, for the bake log.</summary>
        public abstract string name { get; }

        /// <summary>The number of chunks submitted and not taken back yet.</summary>
        public abstract int inFlight { get; }

        /// <summary>
        /// Starts compressing <paramref name="chunk"/>. Its pixel buffer goes back to <paramref name="recycle"/> once the compressor no longer reads it.
        /// Call it from the main thread.
        /// </summary>
        public abstract void Submit(FrameVideoChunk chunk, Action<byte[]> recycle);

        /// <summary>
        /// Waits for the oldest submitted chunk and returns its compressed blocks, in slot order, one block per packed block.
        /// Returns null when <paramref name="isCanceled"/> returns true while it waits. Call it from the main thread.
        /// </summary>
        public abstract byte[] TakeNext(Func<bool> isCanceled);

        /// <summary>Stops any work still running and removes its temp files.</summary>
        public virtual void Dispose()
        {
        }

        /// <summary>
        /// Returns the bc7enc_rdo compressor when <paramref name="bc7encPath"/> names its executable, otherwise Unity's compressor.
        /// </summary>
        public static FrameVideoChunkCompressor Create(string bc7encPath, TextureFormat textureFormat, int blockSize)
        {
            if (string.IsNullOrEmpty(bc7encPath))
                return new UnityChunkCompressor(textureFormat, blockSize);

            return new Bc7encChunkCompressor(bc7encPath, textureFormat == TextureFormat.BC7, blockSize);
        }

        /// <summary>
        /// Compresses each chunk at once on the main thread with <see cref="EditorUtility.CompressTexture"/>,
        /// which takes a Texture2D and so can't run on another thread.
        /// </summary>
        sealed class UnityChunkCompressor : FrameVideoChunkCompressor
        {
            readonly TextureFormat textureFormat;
            readonly int blockSize;
            readonly Queue<byte[]> compressed = new Queue<byte[]>();

            public UnityChunkCompressor(TextureFormat textureFormat, int blockSize)
            {
                this.textureFormat = textureFormat;
                this.blockSize = blockSize;
            }

            public override string name => "Unity's compressor";

            public override int inFlight => compressed.Count;

            public override void Submit(FrameVideoChunk chunk, Action<byte[]> recycle)
            {
                int pixelBytes = chunk.width * chunk.height * 4;
                byte[] pixels = chunk.pixels;

                // LoadRawTextureData takes exactly the texture's size, and a buffer may be longer than a last, shorter chunk.
                if (pixels.Length != pixelBytes)
                {
                    pixels = new byte[pixelBytes];
                    Buffer.BlockCopy(chunk.pixels, 0, pixels, 0, pixelBytes);
                }

                byte[] blocks = Compress(pixels, chunk.width, chunk.height);
                recycle(chunk.pixels);

                Array.Resize(ref blocks, chunk.blockCount * blockSize);
                compressed.Enqueue(blocks);
            }

            public override byte[] TakeNext(Func<bool> isCanceled)
            {
                return compressed.Dequeue();
            }

            byte[] Compress(byte[] rgba32, int width, int height)
            {
                Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, false, false) { hideFlags = HideFlags.HideAndDontSave };

                try
                {
                    texture.LoadRawTextureData(rgba32);
                    EditorUtility.CompressTexture(texture, textureFormat, TextureCompressionQuality.Normal);

                    byte[] blocks = texture.GetRawTextureData();
                    int expectedSize = FrameVideoBlockMap.BlockCount(width, height) * blockSize;
                    bool isExpectedFormat = texture.format == textureFormat && blocks.Length == expectedSize;
                    if (!isExpectedFormat)
                        throw new InvalidDataException($"Unity compressed a {width}x{height} chunk to {texture.format}, {blocks.Length} bytes, instead of {textureFormat}, {expectedSize} bytes.");

                    return blocks;
                }
                finally
                {
                    Object.DestroyImmediate(texture);
                }
            }
        }

        /// <summary>
        /// Writes each chunk as a PNG and runs bc7enc_rdo on it in the background, which compresses on every CPU core.
        /// </summary>
        sealed class Bc7encChunkCompressor : FrameVideoChunkCompressor
        {
            readonly string executablePath;
            readonly bool isBc7;
            readonly int blockSize;
            readonly string tempFolder;
            readonly Queue<Task<byte[]>> running = new Queue<Task<byte[]>>();
            readonly List<Process> processes = new List<Process>();
            bool isDisposed;

            public Bc7encChunkCompressor(string executablePath, bool isBc7, int blockSize)
            {
                this.executablePath = executablePath;
                this.isBc7 = isBc7;
                this.blockSize = blockSize;
                tempFolder = Path.GetFullPath(Path.Combine("Library", "FrameVideoBake", Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(tempFolder);
            }

            public override string name => "bc7enc_rdo";

            public override int inFlight => running.Count;

            public override void Submit(FrameVideoChunk chunk, Action<byte[]> recycle)
            {
                running.Enqueue(Task.Run(() => Compress(chunk, recycle)));
            }

            public override byte[] TakeNext(Func<bool> isCanceled)
            {
                Task<byte[]> oldest = running.Peek();

                // Task.Wait would throw a failed chunk's exception wrapped in an AggregateException. The handle only waits,
                // and GetResult below throws the exception itself.
                while (!((IAsyncResult)oldest).AsyncWaitHandle.WaitOne(100))
                {
                    if (isCanceled())
                        return null;
                }

                running.Dequeue();
                return oldest.GetAwaiter().GetResult();
            }

            public override void Dispose()
            {
                lock (processes)
                {
                    isDisposed = true;

                    for (int i = 0; i < processes.Count; i++)
                    {
                        KillQuietly(processes[i]);
                    }
                }

                // A task in the middle of writing its PNG finishes quickly, and a killed process ends its task.
                foreach (Task<byte[]> task in running)
                {
                    try
                    {
                        task.Wait(TimeSpan.FromSeconds(5));
                    }
                    catch (AggregateException)
                    {
                        // The bake is ending anyway, and the main thread already reported the failure it cares about.
                    }
                }

                try
                {
                    if (Directory.Exists(tempFolder))
                        Directory.Delete(tempFolder, true);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    UnityEngine.Debug.LogWarning($"Frame Video couldn't remove its temp folder {tempFolder}: {exception.Message}");
                }
            }

            byte[] Compress(FrameVideoChunk chunk, Action<byte[]> recycle)
            {
                string pngPath = Path.Combine(tempFolder, $"chunk_{chunk.index}.png");
                string ddsPath = Path.Combine(tempFolder, $"chunk_{chunk.index}.dds");

                using (FileStream png = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    FrameVideoChunkFiles.WritePng(png, chunk.pixels, chunk.width, chunk.height);
                }

                recycle(chunk.pixels);

                ProcessStartInfo startInfo = new ProcessStartInfo(executablePath, Bc7encArguments.Compress(pngPath, ddsPath, isBc7, FfmpegArguments.HostRules))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = tempFolder,
                };

                using (Process process = new Process { StartInfo = startInfo })
                {
                    lock (processes)
                    {
                        if (isDisposed)
                            throw new OperationCanceledException("The bake ended before this chunk's compression started.");

                        try
                        {
                            process.Start();
                        }
                        catch (Win32Exception exception)
                        {
                            throw new Bc7encFailedException($"{executablePath} didn't start: {exception.Message}");
                        }

                        processes.Add(process);
                    }

                    Task<string> errors = process.StandardError.ReadToEndAsync();
                    Task<string> output = process.StandardOutput.ReadToEndAsync();
                    process.WaitForExit();

                    lock (processes)
                    {
                        processes.Remove(process);
                    }

                    if (process.ExitCode != 0)
                        throw new Bc7encFailedException($"{executablePath} failed on chunk {chunk.index} with exit code {process.ExitCode}: {errors.Result} {output.Result}");
                }

                byte[] file;
                int start;

                try
                {
                    file = File.ReadAllBytes(ddsPath);
                    start = FrameVideoChunkFiles.DdsBlockDataStart(file, chunk.width, chunk.height, blockSize);
                }
                catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
                {
                    throw new Bc7encFailedException($"{executablePath} wrote no readable DDS file for chunk {chunk.index}: {exception.Message}");
                }

                byte[] blocks = new byte[chunk.blockCount * blockSize];
                Buffer.BlockCopy(file, start, blocks, 0, blocks.Length);

                File.Delete(pngPath);
                File.Delete(ddsPath);
                return blocks;
            }

            static void KillQuietly(Process process)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch (InvalidOperationException)
                {
                    // The process exited between the check and the kill.
                }
                catch (Win32Exception)
                {
                    // The process is exiting and can't be killed any more.
                }
            }
        }
    }

    /// <summary>
    /// The bc7enc_rdo executable didn't start, failed, or wrote output that can't be read, as a build for another system
    /// or a different tool of the same name does. A bake that gets it starts again with Unity's compressor.
    /// </summary>
    sealed class Bc7encFailedException : Exception
    {
        public Bc7encFailedException(string message) : base(message)
        {
        }
    }
}
