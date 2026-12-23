using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Shows a frame by uploading only its stored blocks and their runs, and placing them on the GPU.
    /// Each surface on this path owns one, and disposes it when it releases its frame.
    /// </summary>
    /// <remarks>
    /// A compute shader writes every block of a block target, one texel per 4x4 block, with as many bytes per texel as a compressed block has:
    /// R32G32_UInt for an 8-byte block, R32G32B32A32_UInt for a 16-byte one.
    /// <see cref="Graphics.CopyTexture(Texture, int, int, Texture, int, int)"/> then copies the target's bits into the compressed texture as they are.
    /// Graphics APIs allow a copy between an uncompressed format and a block format of the same bit width, but Unity doesn't promise it
    /// on every API, and <see cref="SystemInfo.copyTextureSupport"/> doesn't report it.
    /// So the path runs only on the APIs in <see cref="ProvenDevices"/>, and only after a one-time self-test per format
    /// places two known blocks and checks the colors that the GPU decodes from them.
    /// Everywhere else, surfaces keep the CPU path: <see cref="FrameVideoBlockMap.Expand"/> and <see cref="Texture2D.LoadRawTextureData(byte[])"/>.
    /// </remarks>
    sealed class FrameVideoGpuScatter : IDisposable
    {
        /// <summary>The compute shader's name under a Resources folder.</summary>
        const string ShaderName = "FrameVideoScatter";

        const int ThreadGroupSize = 8;
        static readonly int Bc1BlockSize = FrameVideoBlockFormat.Bc1.blockBytes;

        /// <summary>The graphics APIs where a copy from an uncompressed texture into a BC texture of the same block size is known to work.</summary>
        static readonly GraphicsDeviceType[] ProvenDevices =
        {
            GraphicsDeviceType.Direct3D11,
            GraphicsDeviceType.Direct3D12,
            GraphicsDeviceType.Vulkan,
        };

        static readonly int RunsId = Shader.PropertyToID("_Runs");
        static readonly int BlocksId = Shader.PropertyToID("_Blocks");
        static readonly int RunCountId = Shader.PropertyToID("_RunCount");
        static readonly int BlocksWideId = Shader.PropertyToID("_BlocksWide");
        static readonly int BlocksHighId = Shader.PropertyToID("_BlocksHigh");
        static readonly int EmptyBlockId = Shader.PropertyToID("_EmptyBlock");
        static readonly int TargetBc1Id = Shader.PropertyToID("_TargetBc1");
        static readonly int TargetBc7Id = Shader.PropertyToID("_TargetBc7");
        static readonly int SourceBc1Id = Shader.PropertyToID("_SourceBc1");
        static readonly int SourceBc7Id = Shader.PropertyToID("_SourceBc7");
        static readonly int ReadBackId = Shader.PropertyToID("_ReadBack");

        /// <summary>
        /// The self-test's result per texture format, once it has run. It is kept per format, not per block size,
        /// because two formats of one block size (BC1 and ETC2 RGB) can differ in whether the GPU samples them and in how a copy into them behaves.
        /// </summary>
        static readonly Dictionary<int, bool> SelfTestPassed = new Dictionary<int, bool>();

        static ComputeShader ScatterShader;
        static bool HasLoadedShader;
        static int Bc1Kernel = -1;
        static int Bc7Kernel = -1;
        static int ReadBc1Kernel = -1;
        static int ReadBc7Kernel = -1;

        /// <summary>False keeps every surface on the CPU path, for tests and for comparing the two paths.</summary>
        internal static bool isEnabled = true;

        readonly int[] emptyBlockWords = new int[4];
        ComputeBuffer runBuffer;
        ComputeBuffer blockBuffer;

        /// <summary>
        /// Returns true when frames of <paramref name="textureFormat"/> can take the GPU path on this device.
        /// That needs a 4x4 block with a known self-test block, compute shaders, a proven graphics API, a writable target format,
        /// a texture format that the GPU samples, the compute shader, and a passed self-test.
        /// Runs the self-test the first time it is asked about a format, so call it from the main thread.
        /// </summary>
        public static bool IsSupported(TextureFormat textureFormat)
        {
            if (!isEnabled || !FrameVideoBlockFormat.TryOf((int)textureFormat, out FrameVideoBlockFormat format))
                return false;

            int blockSize = format.blockBytes;

            if (SelfTestPassed.TryGetValue(format.textureFormat, out bool passed))
                return passed;

            // Take only 4x4 formats with a known block, because the target has one texel per 4x4 block.
            bool isFourByFour = format.blockWidth == FrameVideoBlockMap.BlockPixels && format.blockHeight == FrameVideoBlockMap.BlockPixels;

            bool canTry = isFourByFour
                && TryKnownBlock(format, out byte[] _, out Color32 _)
                && SystemInfo.supportsComputeShaders
                && Array.IndexOf(ProvenDevices, SystemInfo.graphicsDeviceType) >= 0
                && SystemInfo.IsFormatSupported(TargetFormat(blockSize), FormatUsage.LoadStore)
                && SystemInfo.IsFormatSupported(GraphicsFormatUtility.GetGraphicsFormat(textureFormat, true), FormatUsage.Sample)
                && LoadShader()
                && ScatterShader.IsSupported(KernelFor(blockSize));

            passed = canTry && RunSelfTest(textureFormat, format);
            SelfTestPassed[format.textureFormat] = passed;
            return passed;
        }

        /// <summary>Forgets the self-tests' results, so the next <see cref="IsSupported"/> runs them again. For tests.</summary>
        internal static void ForgetSelfTests()
        {
            SelfTestPassed.Clear();
        }

        /// <summary>
        /// Shows <paramref name="frame"/> in <paramref name="texture"/>.
        /// Uploads its runs and stored blocks, places them, and copies the result into the texture.
        /// The texture must have the stream's size and format, and must not be readable,
        /// because a readable texture keeps a CPU copy that this doesn't update.
        /// </summary>
        public void Upload(FrameVideoStoredFrame frame, FrameVideoStreamHeader header, Texture2D texture)
        {
            int blockSize = header.blockSize;
            int blocksWide = header.width / FrameVideoBlockMap.BlockPixels;
            int blocksHigh = header.height / FrameVideoBlockMap.BlockPixels;

            // Both buffers need at least one element, even for a frame with no stored block.
            EnsureCapacity(ref runBuffer, Math.Max(1, frame.runCount * FrameVideoBlockMap.IntsPerRun), sizeof(int), ComputeBufferType.Structured);
            EnsureCapacity(ref blockBuffer, Math.Max(1, frame.storedLength / sizeof(int)), sizeof(int), ComputeBufferType.Raw);

            // Skip an empty frame, because its run array may be missing, and SetData rejects that even for 0 elements.
            if (frame.runCount > 0)
                runBuffer.SetData(frame.runs, 0, 0, frame.runCount * FrameVideoBlockMap.IntsPerRun);

            // The indices count bytes, because the stored blocks may start at any byte after the block map.
            if (frame.storedLength > 0)
                blockBuffer.SetData(frame.data, frame.storedStart, 0, frame.storedLength);

            for (int i = 0; i < emptyBlockWords.Length; i++)
            {
                bool isInBlock = i * sizeof(int) < blockSize;
                emptyBlockWords[i] = isInBlock ? BitConverter.ToInt32(header.emptyBlock, i * sizeof(int)) : 0;
            }

            int kernel = KernelFor(blockSize);
            RenderTextureDescriptor descriptor = new RenderTextureDescriptor(blocksWide, blocksHigh, TargetFormat(blockSize), 0)
            {
                enableRandomWrite = true,
                msaaSamples = 1,
            };

            RenderTexture target = RenderTexture.GetTemporary(descriptor);

            try
            {
                if (!target.IsCreated())
                    target.Create();

                Scatter(frame, kernel, blockSize, blocksWide, blocksHigh, target, texture);
            }
            finally
            {
                // The commands run in order, so the pool can hand the target to the next surface at once.
                RenderTexture.ReleaseTemporary(target);
            }
        }

        void Scatter(FrameVideoStoredFrame frame, int kernel, int blockSize, int blocksWide, int blocksHigh, RenderTexture target, Texture2D texture)
        {
            ScatterShader.SetBuffer(kernel, RunsId, runBuffer);
            ScatterShader.SetBuffer(kernel, BlocksId, blockBuffer);
            ScatterShader.SetInt(RunCountId, frame.runCount);
            ScatterShader.SetInt(BlocksWideId, blocksWide);
            ScatterShader.SetInt(BlocksHighId, blocksHigh);
            ScatterShader.SetInts(EmptyBlockId, emptyBlockWords);
            ScatterShader.SetTexture(kernel, blockSize == Bc1BlockSize ? TargetBc1Id : TargetBc7Id, target);
            ScatterShader.Dispatch(kernel, (blocksWide + ThreadGroupSize - 1) / ThreadGroupSize, (blocksHigh + ThreadGroupSize - 1) / ThreadGroupSize, 1);

            // Use the element overload, because the plain one rejects a target 4 times smaller than the texture.
            Graphics.CopyTexture(target, 0, 0, texture, 0, 0);
        }

        /// <summary>Releases the buffers.</summary>
        public void Dispose()
        {
            runBuffer?.Release();
            runBuffer = null;
            blockBuffer?.Release();
            blockBuffer = null;
        }

        static GraphicsFormat TargetFormat(int blockSize)
        {
            return blockSize == Bc1BlockSize ? GraphicsFormat.R32G32_UInt : GraphicsFormat.R32G32B32A32_UInt;
        }

        static int KernelFor(int blockSize)
        {
            return blockSize == Bc1BlockSize ? Bc1Kernel : Bc7Kernel;
        }

        static bool LoadShader()
        {
            if (!HasLoadedShader)
            {
                HasLoadedShader = true;
                ScatterShader = Resources.Load<ComputeShader>(ShaderName);

                if (ScatterShader != null)
                {
                    Bc1Kernel = ScatterShader.FindKernel("ScatterBc1");
                    Bc7Kernel = ScatterShader.FindKernel("ScatterBc7");
                    ReadBc1Kernel = ScatterShader.FindKernel("ReadBc1");
                    ReadBc7Kernel = ScatterShader.FindKernel("ReadBc7");
                }
            }

            return ScatterShader != null;
        }

        static void EnsureCapacity(ref ComputeBuffer buffer, int count, int stride, ComputeBufferType type)
        {
            if (buffer != null && buffer.count >= count)
                return;

            int grown = buffer == null ? count : Math.Max(count, buffer.count * 2);
            buffer?.Release();
            buffer = new ComputeBuffer(grown, stride, type);
        }

        /// <summary>
        /// Reads a compressed texture's blocks back from the GPU, in the block order that <see cref="Texture2D.LoadRawTextureData(byte[])"/> takes.
        /// Waits for the GPU, so use it for tests and checks only, and only where <see cref="IsSupported"/> is true for the texture's format.
        /// </summary>
        /// <remarks>
        /// It copies the texture into a block target and reads that with a compute kernel,
        /// because AsyncGPUReadback can't read integer formats on every API.
        /// </remarks>
        internal static byte[] ReadBlocks(Texture2D texture)
        {
            FrameVideoBlockFormat.TryOf((int)texture.format, out FrameVideoBlockFormat format);
            int blockSize = format.blockBytes;
            int blocksWide = texture.width / FrameVideoBlockMap.BlockPixels;
            int blocksHigh = texture.height / FrameVideoBlockMap.BlockPixels;
            int byteCount = blocksWide * blocksHigh * blockSize;

            RenderTexture blocks = new RenderTexture(new RenderTextureDescriptor(blocksWide, blocksHigh, TargetFormat(blockSize), 0) { enableRandomWrite = true });
            ComputeBuffer readBack = new ComputeBuffer(byteCount / sizeof(int), sizeof(int), ComputeBufferType.Raw);

            try
            {
                blocks.hideFlags = HideFlags.HideAndDontSave;
                blocks.Create();
                Graphics.CopyTexture(texture, 0, 0, blocks, 0, 0);

                int kernel = blockSize == Bc1BlockSize ? ReadBc1Kernel : ReadBc7Kernel;
                ScatterShader.SetInt(BlocksWideId, blocksWide);
                ScatterShader.SetInt(BlocksHighId, blocksHigh);
                ScatterShader.SetTexture(kernel, blockSize == Bc1BlockSize ? SourceBc1Id : SourceBc7Id, blocks);
                ScatterShader.SetBuffer(kernel, ReadBackId, readBack);
                ScatterShader.Dispatch(kernel, (blocksWide + ThreadGroupSize - 1) / ThreadGroupSize, (blocksHigh + ThreadGroupSize - 1) / ThreadGroupSize, 1);

                int[] words = new int[byteCount / sizeof(int)];
                readBack.GetData(words);

                byte[] bytes = new byte[byteCount];
                Buffer.BlockCopy(words, 0, bytes, 0, byteCount);
                return bytes;
            }
            finally
            {
                readBack.Release();
                DestroyObject(blocks);
            }
        }

        /// <summary>
        /// Returns true when the GPU decodes the right colors from a 2x2-block frame that this places and copies into a compressed texture.
        /// The left two blocks are stored and the right two are empty. Catches an API that drops or garbles the copy.
        /// </summary>
        /// <remarks>
        /// It checks decoded colors, which is what a surface shows, rather than bytes, which would need a copy back out of the texture too.
        /// The stored blocks decode to the format's known color from <see cref="TryKnownBlock"/>, and the empty blocks to black,
        /// opaque or transparent as the format's empty block is.
        /// The stored column is the same at the top and the bottom, so a blit that flips the rows can't fail it. The tests check the exact block order.
        /// </remarks>
        static bool RunSelfTest(TextureFormat textureFormat, FrameVideoBlockFormat format)
        {
            const int BlocksWide = 2;
            int pixels = BlocksWide * FrameVideoBlockMap.BlockPixels;
            int blockSize = format.blockBytes;
            TryKnownBlock(format, out byte[] solidBlock, out Color32 stored);

            FrameVideoStreamHeader header = new FrameVideoStreamHeader
            {
                width = pixels,
                height = pixels,
                textureFormat = (int)textureFormat,
                blockSize = blockSize,
                emptyBlock = format.EmptyBlock(),
            };

            // A 3-byte block map in front puts the stored blocks at an odd offset, as a real frame's map does.
            const int StoredStart = 3;
            byte[] data = new byte[StoredStart + 2 * blockSize];
            Buffer.BlockCopy(solidBlock, 0, data, StoredStart, blockSize);
            Buffer.BlockCopy(solidBlock, 0, data, StoredStart + blockSize, blockSize);

            // Blocks 0 and 2: the left column of the 2x2 grid.
            FrameVideoStoredFrame frame = new FrameVideoStoredFrame
            {
                data = data,
                storedStart = StoredStart,
                storedLength = 2 * blockSize,
                runs = new[] { 0, 1, 0, 2, 1, 1 },
                runCount = 2,
            };

            Color32 empty = format.hasAlpha ? new Color32(0, 0, 0, 0) : new Color32(0, 0, 0, 255);

            Texture2D texture = null;
            Texture2D decoded = null;
            RenderTexture target = null;
            RenderTexture previous = RenderTexture.active;
            FrameVideoGpuScatter scatter = new FrameVideoGpuScatter();

            try
            {
                // Use sRGB like a surface's frame texture, as the tolerance covers the small shift of near red.
                texture = new Texture2D(pixels, pixels, textureFormat, false, false);
                texture.hideFlags = HideFlags.HideAndDontSave;
                texture.Apply(false, true);

                scatter.Upload(frame, header, texture);

                target = RenderTexture.GetTemporary(pixels, pixels, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;

                decoded = new Texture2D(pixels, pixels, TextureFormat.RGBA32, false, true);
                decoded.hideFlags = HideFlags.HideAndDontSave;
                decoded.ReadPixels(new Rect(0, 0, pixels, pixels), 0, 0);

                bool matches = true;
                for (int y = 0; y < pixels; y++)
                {
                    for (int x = 0; x < pixels; x++)
                    {
                        Color32 expected = x < FrameVideoBlockMap.BlockPixels ? stored : empty;
                        matches &= IsClose(decoded.GetPixel(x, y), expected);
                    }
                }

                if (!matches)
                    Debug.LogWarning($"Frame videos show {textureFormat} frames through the CPU, because placing blocks on the GPU failed its self-test on {SystemInfo.graphicsDeviceType}.");

                return matches;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Frame videos show {textureFormat} frames through the CPU, because placing blocks on the GPU failed its self-test on {SystemInfo.graphicsDeviceType}: {exception.Message}");
                return false;
            }
            finally
            {
                RenderTexture.active = previous;

                if (target != null)
                    RenderTexture.ReleaseTemporary(target);

                scatter.Dispose();
                DestroyObject(texture);
                DestroyObject(decoded);
            }
        }

        /// <summary>
        /// Finds the self-test's block for <paramref name="format"/>, one that decodes to <paramref name="decoded"/> in every pixel.
        /// Returns false for a format without a known block, which then never takes the GPU path.
        /// </summary>
        internal static bool TryKnownBlock(FrameVideoBlockFormat format, out byte[] block, out Color32 decoded)
        {
            if (format.Equals(FrameVideoBlockFormat.Bc1))
            {
                // Both endpoints 0xF800, red in RGB565, and every index 0.
                block = new byte[] { 0x00, 0xF8, 0x00, 0xF8, 0, 0, 0, 0 };
                decoded = new Color32(255, 0, 0, 255);
                return true;
            }

            if (format.Equals(FrameVideoBlockFormat.Bc7))
            {
                // Mode 6, with every endpoint channel and both p-bits at 1 and every index 0, is opaque white.
                block = new byte[FrameVideoBlockFormat.Bc7.blockBytes];
                block[0] = 0xC0;
                for (int i = 1; i < 8; i++)
                {
                    block[i] = 0xFF;
                }

                block[8] = 0x01;
                decoded = new Color32(255, 255, 255, 255);
                return true;
            }

            if (format.Equals(FrameVideoBlockFormat.Etc2Rgb))
            {
                block = Etc2NearRed();
                decoded = new Color32(253, 0, 0, 255);
                return true;
            }

            if (format.Equals(FrameVideoBlockFormat.Etc2Rgba))
            {
                // EAC base 255, multiplier 1 and table 0 give 255 - 3 = 252 at index 0.
                block = new byte[16];
                block[0] = 0xFF;
                block[1] = 0x10;
                Buffer.BlockCopy(Etc2NearRed(), 0, block, 8, 8);
                decoded = new Color32(253, 0, 0, 252);
                return true;
            }

            if (format.textureFormat == FrameVideoStreamFormat.Astc4x4TextureFormat)
            {
                // An opaque red void-extent block, the same for ASTC with or without alpha.
                block = FrameVideoBlockFormat.AstcVoidExtent(ushort.MaxValue, 0, 0, ushort.MaxValue);
                decoded = new Color32(255, 0, 0, 255);
                return true;
            }

            block = null;
            decoded = default;
            return false;
        }

        /// <summary>Returns an ETC2 RGB block of (253, 0, 0).</summary>
        /// <remarks>
        /// Individual mode, with both base reds at 15 (which expands to 255), green and blue at 0, and table 0.
        /// The index msb plane all 1s and the lsb plane all 0s pick index 10, which is -2.
        /// An ETC2 block in this mode can't be pure red, because one modifier moves every channel, and +2 would make green and blue 2.
        /// </remarks>
        static byte[] Etc2NearRed()
        {
            return new byte[] { 0xFF, 0, 0, 0, 0xFF, 0xFF, 0, 0 };
        }

        static bool IsClose(Color32 actual, Color32 expected)
        {
            const int Tolerance = 8;

            return Math.Abs(actual.r - expected.r) <= Tolerance
                && Math.Abs(actual.g - expected.g) <= Tolerance
                && Math.Abs(actual.b - expected.b) <= Tolerance
                && Math.Abs(actual.a - expected.a) <= Tolerance;
        }

        static void DestroyObject(UnityEngine.Object target)
        {
            if (target == null)
                return;

            if (Application.isPlaying)
                UnityEngine.Object.Destroy(target);
            else
                UnityEngine.Object.DestroyImmediate(target);
        }
    }
}
