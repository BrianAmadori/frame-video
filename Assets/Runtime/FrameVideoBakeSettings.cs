using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Carries every bake setting of a frame video from its importer to the <see cref="FrameVideo"/>.
    /// </summary>
    /// <remarks>
    /// It isn't serialized. The importer and the frame video keep fields with the same names, which the .meta file and the asset store.
    /// A new setting needs one field here and one on each side, and the tests fail until all three agree.
    /// </remarks>
    internal struct FrameVideoBakeSettings
    {
        public int maxSize;
        public float frameRate;
        public FrameVideoFormat format;
        public FilterMode filterMode;
        public int blackThreshold;
        public FrameVideoWrap wrap;
        public FrameVideoLosslessPass losslessPass;
        public int compressionStrength;
        public bool interpolateMotion;
        public int motionBias;
        public FrameVideoMotionSearchRange motionSearchRange;
        public FrameVideoMotionBlockSize motionBlockSize;
        public int storedFrameInterval;
        public string encodedFromGuid;
        public int encodeQuality;
        public float encodeFrameRate;
        public float encodeExposure;
    }
}
