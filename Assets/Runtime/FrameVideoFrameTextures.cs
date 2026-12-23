using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Holds the textures that one <see cref="FrameVideoSurface"/> shows, and uploads the frames to them.
    /// </summary>
    /// <remarks>
    /// A video with motion also has a texture for the next stored frame, and one for the motion field between the two frames.
    /// Playing it forward swaps the two frame textures at each step, so each stored frame uploads once. A seek uploads both.
    /// The GPU path uploads only a frame's stored blocks, and <see cref="FrameVideoGpuScatter"/> places them. The CPU path uploads the full frame.
    /// The motion field uploads the same way on both paths, because it isn't made of compressed blocks.
    /// </remarks>
    sealed class FrameVideoFrameTextures
    {
        /// <summary>The shader property of the next stored frame.</summary>
        public static readonly int NextId = Shader.PropertyToID("_FrameVideoNext");

        /// <summary>The shader property of the motion field, with one texel per motion block.</summary>
        /// <remarks>Red and green hold the block's vector in pixels, plus 128. Blue is 1 when the block warps, and 0 when it crossfades.</remarks>
        public static readonly int MotionId = Shader.PropertyToID("_FrameVideoMotion");

        /// <summary>The shader property of (t, 0, 0, 0). t is how far playback is toward the next frame, from 0 to below 1.</summary>
        public static readonly int ParamsId = Shader.PropertyToID("_FrameVideoMotionParams");

        /// <summary>The shader property of the motion field's scales.</summary>
        /// <remarks>
        /// x and y turn a frame uv into a field uv, because the field covers whole motion blocks, which can reach past the frame.
        /// z and w turn pixels into frame uv, because the field's vectors are in pixels.
        /// </remarks>
        public static readonly int ScaleId = Shader.PropertyToID("_FrameVideoMotionScale");

        Texture2D currentTexture;
        Texture2D nextTexture;
        Texture2D motionTexture;
        Color32[] motionPixels;

        /// <summary>Places the frames on the GPU. Null until the first upload on the GPU path.</summary>
        FrameVideoGpuScatter scatter;

        /// <summary>True on the GPU path, which uploads only the stored blocks. False on the CPU path.</summary>
        bool placesOnGpu;

        FrameVideoStreamHeader header;
        string streamPath;
        int currentFrame = -1;
        int nextFrame = -1;
        int motionFrame = -1;
        bool isNextReady;

        /// <summary>The current frame's texture, or null before the first frame.</summary>
        public Texture2D current => currentTexture;

        /// <summary>True when the stream file has motion fields.</summary>
        public bool hasMotionStream => header != null && header.hasMotion;

        /// <summary>The next stored frame's texture, or the current frame's until the next one is uploaded.</summary>
        public Texture next => isNextReady ? nextTexture : currentTexture;

        /// <summary>The motion field's texture, or a black one for a video without motion.</summary>
        public Texture motion => motionTexture != null ? (Texture)motionTexture : Texture2D.blackTexture;

        /// <summary>
        /// Returns true while the blend at <paramref name="fraction"/> waits for the next frame or the motion field to upload.
        /// </summary>
        /// <remarks>Happens just after a jump, for instance. Call <see cref="UpdateNext"/> each frame until this returns false.</remarks>
        public bool IsWaitingForNext(double fraction)
        {
            if (!hasMotionStream || currentFrame < 0 || fraction <= 0 || canBlend)
                return false;

            return currentFrame + 1 < header.frameCount;
        }

        /// <summary>True when the next frame and the motion field are both uploaded, so a shader can blend.</summary>
        public bool canBlend => isNextReady && motionFrame == currentFrame && currentFrame >= 0;

        /// <summary>The value of <see cref="ScaleId"/> for the stream file.</summary>
        public Vector4 scale
        {
            get
            {
                if (!hasMotionStream)
                    return new Vector4(1, 1, 0, 0);

                float fieldWidth = header.motionGridWidth * header.motionBlockSize;
                float fieldHeight = header.motionGridHeight * header.motionBlockSize;
                return new Vector4(header.width / fieldWidth, header.height / fieldHeight, 1f / header.width, 1f / header.height);
            }
        }

        /// <summary>
        /// Returns the value of <see cref="ParamsId"/>. t stays 0 until <see cref="canBlend"/> is true, which shows the current frame alone.
        /// </summary>
        public Vector4 Params(double fraction)
        {
            return new Vector4(canBlend ? (float)fraction : 0, 0, 0, 0);
        }

        /// <summary>
        /// Makes the textures fit a stream file. The frames upload again when the file or the path (GPU or CPU) has changed.
        /// </summary>
        /// <param name="onGpu">
        /// True to show frames with <see cref="ShowStoredFrame"/>, false with <see cref="ShowFrame"/>.
        /// A change creates new textures, because only the CPU path's textures keep a CPU copy.
        /// </param>
        public void Prepare(FrameVideoStreamHeader streamHeader, string path, string name, bool onGpu)
        {
            if (path != streamPath || streamHeader != header || onGpu != placesOnGpu)
            {
                currentFrame = -1;
                nextFrame = -1;
                motionFrame = -1;
                isNextReady = false;
            }

            header = streamHeader;
            streamPath = path;
            placesOnGpu = onGpu;

            TextureFormat format = (TextureFormat)header.textureFormat;
            FitFrame(ref currentTexture, format, name);

            if (!header.hasMotion)
            {
                Destroy(ref nextTexture);
                Destroy(ref motionTexture);
                return;
            }

            FitFrame(ref nextTexture, format, name);
            Fit(ref motionTexture, header.motionGridWidth, header.motionGridHeight, TextureFormat.RGBA32, true, name + " (motion)");
            if (motionPixels == null || motionPixels.Length != header.motionGridWidth * header.motionGridHeight)
                motionPixels = new Color32[header.motionGridWidth * header.motionGridHeight];
        }

        /// <summary>
        /// Shows a full frame on the CPU path. Uploads <paramref name="pixels"/> only when needed.
        /// </summary>
        /// <remarks>
        /// If the frame is already uploaded as the next one, the two frame textures swap.
        /// A held frame keeps the current texture, because it has the same bytes.
        /// </remarks>
        public void ShowFrame(int frame, byte[] pixels)
        {
            Show(frame, pixels, default);
        }

        /// <summary>Shows a frame's stored blocks on the GPU path. Uploads only when needed, like <see cref="ShowFrame"/>.</summary>
        public void ShowStoredFrame(int frame, FrameVideoStoredFrame stored)
        {
            Show(frame, null, stored);
        }

        void Show(int frame, byte[] pixels, FrameVideoStoredFrame stored)
        {
            if (frame == currentFrame)
                return;

            bool isStepForward = isNextReady && frame == nextFrame;
            bool isHeld = currentFrame >= 0 && IsSameStoredFrame(header, frame, currentFrame);

            if (isStepForward)
            {
                Texture2D swapped = currentTexture;
                currentTexture = nextTexture;
                nextTexture = swapped;
            }
            else if (!isHeld)
            {
                UploadFrame(currentTexture, pixels, stored);
            }

            currentFrame = frame;
            nextFrame = -1;
            isNextReady = false;
        }

        /// <summary>
        /// Uploads the next stored frame and the motion field, once <paramref name="reader"/> has read them. Does nothing without motion.
        /// </summary>
        /// <remarks>
        /// Each uploads at most once per current frame. <see cref="canBlend"/> stays false until both are uploaded.
        /// </remarks>
        public void UpdateNext(FrameVideoReader reader)
        {
            if (!hasMotionStream || currentFrame < 0)
                return;

            int following = currentFrame + 1;
            if (following >= header.frameCount)
                return;

            if (motionFrame != currentFrame)
            {
                byte[] field = reader.TakeMotionField(currentFrame);
                if (field == null)
                    return;

                UploadField(field);
                motionFrame = currentFrame;
            }

            if (!isNextReady)
            {
                byte[] pixels = null;
                FrameVideoStoredFrame stored = default;
                bool isRead = placesOnGpu ? reader.PeekOrRequestStored(following, out stored) : (pixels = reader.PeekOrRequestFrame(following)) != null;
                if (!isRead)
                    return;

                UploadFrame(nextTexture, pixels, stored);
                nextFrame = following;
                isNextReady = true;
            }
        }

        /// <summary>Sets the filter mode of the frame textures. The motion field always samples bilinearly.</summary>
        public void SetFilterMode(FilterMode filterMode)
        {
            if (currentTexture != null)
                currentTexture.filterMode = filterMode;

            if (nextTexture != null)
                nextTexture.filterMode = filterMode;
        }

        /// <summary>Destroys every texture and GPU buffer. Call <see cref="Prepare"/> before showing another frame.</summary>
        public void Release()
        {
            Destroy(ref currentTexture);
            Destroy(ref nextTexture);
            Destroy(ref motionTexture);

            if (scatter != null)
            {
                scatter.Dispose();
                scatter = null;
            }

            header = null;
            streamPath = null;
            currentFrame = -1;
            nextFrame = -1;
            motionFrame = -1;
            isNextReady = false;
        }

        /// <summary>
        /// Uploads one frame, from <paramref name="stored"/> on the GPU path and from <paramref name="pixels"/> on the CPU path.
        /// </summary>
        void UploadFrame(Texture2D texture, byte[] pixels, FrameVideoStoredFrame stored)
        {
            if (!placesOnGpu)
            {
                texture.LoadRawTextureData(pixels);
                texture.Apply(false);
                return;
            }

            if (scatter == null)
                scatter = new FrameVideoGpuScatter();

            scatter.Upload(stored, header, texture);
        }

        /// <summary>
        /// Returns true when two frames share the same bytes in the stream file, as held frames do.
        /// </summary>
        internal static bool IsSameStoredFrame(FrameVideoStreamHeader header, int frame, int shown)
        {
            bool isInStream = frame >= 0 && frame < header.frameCount && shown >= 0 && shown < header.frameCount;

            return isInStream
                && header.frameOffsets[frame] == header.frameOffsets[shown]
                && header.packedFrameSizes[frame] == header.packedFrameSizes[shown]
                && header.frameSizes[frame] == header.frameSizes[shown];
        }

        /// <summary>
        /// Makes a frame texture fit the stream file. It keeps no CPU copy on the GPU path.
        /// </summary>
        void FitFrame(ref Texture2D texture, TextureFormat format, string name)
        {
            bool hasRightCopy = texture != null && texture.isReadable != placesOnGpu;
            if (!hasRightCopy)
                Destroy(ref texture);

            Texture2D before = texture;
            Fit(ref texture, header.width, header.height, format, false, name);

            // Free the CPU copy with makeNoLongerReadable, because CopyTexture fills the texture on the GPU.
            bool isNew = texture != before;
            if (isNew && placesOnGpu)
                texture.Apply(false, true);
        }

        void UploadField(byte[] field)
        {
            int blockCount = motionPixels.Length;
            int bits = blockCount * 2;

            for (int i = 0; i < blockCount; i++)
            {
                bool warps = ((field[bits + (i >> 3)] >> (i & 7)) & 1) != 0;
                motionPixels[i] = new Color32((byte)((sbyte)field[i] + 128), (byte)((sbyte)field[blockCount + i] + 128), warps ? (byte)255 : (byte)0, 255);
            }

            motionTexture.SetPixels32(motionPixels);
            motionTexture.Apply(false);
        }

        static void Fit(ref Texture2D texture, int width, int height, TextureFormat format, bool isLinear, string name)
        {
            bool fits = texture != null && texture.width == width && texture.height == height && texture.format == format;
            if (fits)
                return;

            Destroy(ref texture);
            texture = new Texture2D(width, height, format, false, isLinear);
            texture.name = name;
            texture.hideFlags = HideFlags.HideAndDontSave;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Bilinear;
        }

        static void Destroy(ref Texture2D texture)
        {
            if (texture == null)
                return;

            if (Application.isPlaying)
                Object.Destroy(texture);
            else
                Object.DestroyImmediate(texture);

            texture = null;
        }
    }
}
