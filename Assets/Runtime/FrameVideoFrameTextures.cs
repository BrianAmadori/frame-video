using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The textures one <see cref="FrameVideoSurface"/> shows a video with, and the only place that uploads frames to them:
    /// the current frame, and for a video baked with motion, the next stored frame and the motion field between them.
    /// Playing forward, a step to the next frame swaps the two frame textures, so each stored frame uploads once. A seek uploads both.
    /// </summary>
    /// <remarks>
    /// Every frame upload goes through <see cref="UploadFrame"/>, so a change to how frames reach the GPU, such as uploading only stored blocks,
    /// replaces that one method.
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
        /// Makes the textures fit <paramref name="streamHeader"/>, and forgets what they held when the stream changed.
        /// </summary>
        public void Prepare(FrameVideoStreamHeader streamHeader, string path, string name)
        {
            if (path != streamPath || streamHeader != header)
            {
                currentFrame = -1;
                nextFrame = -1;
                motionFrame = -1;
                isNextReady = false;
            }

            header = streamHeader;
            streamPath = path;

            TextureFormat format = (TextureFormat)header.textureFormat;
            Fit(ref currentTexture, header.width, header.height, format, false, name);

            if (!header.hasMotion)
            {
                Destroy(ref nextTexture);
                Destroy(ref motionTexture);
                return;
            }

            Fit(ref nextTexture, header.width, header.height, format, false, name);
            Fit(ref motionTexture, header.motionGridWidth, header.motionGridHeight, TextureFormat.RGBA32, true, name + " (motion)");
            if (motionPixels == null || motionPixels.Length != header.motionGridWidth * header.motionGridHeight)
                motionPixels = new Color32[header.motionGridWidth * header.motionGridHeight];
        }

        /// <summary>
        /// Shows <paramref name="frame"/> as the current frame. When it is the next frame already uploaded, as when playing forward, the two
        /// frame textures swap and nothing uploads; otherwise <paramref name="pixels"/> upload.
        /// </summary>
        public void ShowFrame(int frame, byte[] pixels)
        {
            if (frame == currentFrame)
                return;

            bool isStepForward = isNextReady && frame == nextFrame;
            if (isStepForward)
            {
                Texture2D swapped = currentTexture;
                currentTexture = nextTexture;
                nextTexture = swapped;
            }
            else
            {
                UploadFrame(currentTexture, pixels);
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
                byte[] pixels = reader.PeekOrRequestFrame(following);
                if (pixels == null)
                    return;

                UploadFrame(nextTexture, pixels);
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

        /// <summary>Destroys every texture and forgets the stream.</summary>
        public void Release()
        {
            Destroy(ref currentTexture);
            Destroy(ref nextTexture);
            Destroy(ref motionTexture);
            header = null;
            streamPath = null;
            currentFrame = -1;
            nextFrame = -1;
            motionFrame = -1;
            isNextReady = false;
        }

        /// <summary>Uploads one whole compressed frame, as <see cref="FrameVideoReader.Take"/> rebuilt it, to <paramref name="texture"/>.</summary>
        static void UploadFrame(Texture2D texture, byte[] pixels)
        {
            texture.LoadRawTextureData(pixels);
            texture.Apply(false);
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
