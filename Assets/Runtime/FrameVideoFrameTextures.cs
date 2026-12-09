using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The textures one <see cref="FrameVideoSurface"/> shows a video with, and the only place that uploads frames to them:
    /// the current frame, and for a video baked with motion, the next stored frame and the motion field between them.
    /// Playing forward, a step to the next frame swaps the two frame textures, so each stored frame uploads once. A seek uploads both.
    /// </summary>
    /// <remarks>
    /// Every frame upload goes through <see cref="UploadFrame"/>. On the GPU path it uploads only the frame's stored blocks, which
    /// <see cref="FrameVideoGpuScatter"/> places on the GPU. On the CPU path it uploads the full frame the reader rebuilt.
    /// The motion field isn't made of compressed blocks, so it uploads the same way on both paths.
    /// </remarks>
    sealed class FrameVideoFrameTextures
    {
        /// <summary>The shader property of the next stored frame.</summary>
        public static readonly int NextId = Shader.PropertyToID("_FrameVideoNext");

        /// <summary>The shader property of the motion field: per block, red and green hold the vector + 128 in pixels, blue holds 1 to warp or 0 to crossfade.</summary>
        public static readonly int MotionId = Shader.PropertyToID("_FrameVideoMotion");

        /// <summary>The shader property of (t, 0, 0, 0): how far playback is from the current frame toward the next, 0 to below 1.</summary>
        public static readonly int ParamsId = Shader.PropertyToID("_FrameVideoMotionParams");

        /// <summary>
        /// The shader property of (frame uv to field uv x, y, pixels to frame uv x, y): the field covers whole blocks, which can reach past the frame,
        /// and its vectors are in pixels.
        /// </summary>
        public static readonly int ScaleId = Shader.PropertyToID("_FrameVideoMotionScale");

        Texture2D currentTexture;
        Texture2D nextTexture;
        Texture2D motionTexture;
        Color32[] motionPixels;

        /// <summary>Places frames on the GPU while the textures take the GPU path. Null until the first GPU upload.</summary>
        FrameVideoGpuScatter scatter;

        /// <summary>True when frames upload as stored blocks placed on the GPU, false when they upload as full frames.</summary>
        bool placesOnGpu;

        FrameVideoStreamHeader header;
        string streamPath;
        int currentFrame = -1;
        int nextFrame = -1;
        int motionFrame = -1;
        bool isNextReady;

        /// <summary>The texture of the current frame, or null before the first frame.</summary>
        public Texture2D current => currentTexture;

        /// <summary>True when the open stream has motion fields.</summary>
        public bool hasMotionStream => header != null && header.hasMotion;

        /// <summary>The next stored frame's texture once it is uploaded, otherwise the current frame's, so a shader always samples a real frame.</summary>
        public Texture next => isNextReady ? nextTexture : currentTexture;

        /// <summary>The motion field's texture, or a black one before the first field.</summary>
        public Texture motion => motionTexture != null ? (Texture)motionTexture : Texture2D.blackTexture;

        /// <summary>
        /// True while a frame between this one and the next should show, at <paramref name="fraction"/> above 0, but the next frame or the field
        /// isn't uploaded yet, as just after a jump: the surface then calls <see cref="UpdateNext"/> each frame until it is.
        /// </summary>
        public bool IsWaitingForNext(double fraction)
        {
            if (!hasMotionStream || currentFrame < 0 || fraction <= 0 || canBlend)
                return false;

            return currentFrame + 1 < header.frameCount;
        }

        /// <summary>True when the next frame and the field are both uploaded, so a shader may blend toward the next frame.</summary>
        public bool canBlend => isNextReady && motionFrame == currentFrame && currentFrame >= 0;

        /// <summary>(frame uv to field uv x, y, pixels to frame uv x, y), for <see cref="ScaleId"/>.</summary>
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

        /// <summary>(t, 0, 0, 0) for <see cref="ParamsId"/>: <paramref name="fraction"/> while the surface can blend, otherwise 0, which shows the current frame alone.</summary>
        public Vector4 Params(double fraction)
        {
            return new Vector4(canBlend ? (float)fraction : 0, 0, 0, 0);
        }

        /// <summary>
        /// Makes the textures fit <paramref name="streamHeader"/>, and forgets what they held when the stream or the path changed.
        /// </summary>
        /// <param name="onGpu">
        /// True when frames will come through <see cref="ShowStoredFrame"/> to be placed on the GPU. Those textures keep no CPU copy,
        /// which the CPU path's textures do, so a change of path makes new textures.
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
        /// Shows <paramref name="frame"/> as the current frame, from the full frame <see cref="FrameVideoReader.Take"/> rebuilt, on the CPU path.
        /// When it is the next frame already uploaded, as when playing forward, the two frame textures swap and nothing uploads.
        /// When it holds the same stored bytes as the current frame, as a held frame does, nothing uploads either.
        /// </summary>
        public void ShowFrame(int frame, byte[] pixels)
        {
            Show(frame, pixels, default);
        }

        /// <summary>Shows <paramref name="frame"/> as <see cref="ShowFrame"/> does, from its stored blocks, on the GPU path.</summary>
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
        /// For a motion stream, uploads the stored frame after the current one and the field between them, once the reader has read them.
        /// Until then <see cref="canBlend"/> stays false. Uploads each at most once per current frame.
        /// </summary>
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

        /// <summary>Sets the filter mode of the frame textures. The field always samples bilinearly.</summary>
        public void SetFilterMode(FilterMode filterMode)
        {
            if (currentTexture != null)
                currentTexture.filterMode = filterMode;

            if (nextTexture != null)
                nextTexture.filterMode = filterMode;
        }

        /// <summary>Destroys every texture and the GPU path's buffers, and forgets the stream.</summary>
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
        /// Uploads one frame to <paramref name="texture"/>: its stored blocks, placed on the GPU, on the GPU path,
        /// or the whole compressed frame <paramref name="pixels"/>, as <see cref="FrameVideoReader.Take"/> rebuilt it, on the CPU path.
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
        /// True when frames <paramref name="frame"/> and <paramref name="shown"/> of the stream share the same stored bytes, as a held frame
        /// and the frame before it do, so the texture that shows one already shows the other.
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
        /// Makes a frame texture fit the stream. A texture for the GPU path drops its CPU copy at once, since CopyTexture fills it on the GPU.
        /// </summary>
        void FitFrame(ref Texture2D texture, TextureFormat format, string name)
        {
            bool hasRightCopy = texture != null && texture.isReadable != placesOnGpu;
            if (!hasRightCopy)
                Destroy(ref texture);

            Texture2D before = texture;
            Fit(ref texture, header.width, header.height, format, false, name);

            // Applying with makeNoLongerReadable frees the CPU copy.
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
