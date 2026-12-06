using System.Text;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Builds the command line the bake passes to <c>bc7enc_rdo</c>, which compresses one chunk PNG into a DDS file on every CPU core.
    /// </summary>
    public static class Bc7encArguments
    {
        /// <summary>
        /// rgbcx's BC1 level, from 0 (fastest) to 18 (best). 18 is the tool's own default and its best quality.
        /// </summary>
        public const int Bc1Level = 18;

        /// <summary>
        /// bc7enc's BC7 quality level, from 0 to 4 for the bc7enc encoder the build includes. 4 is its best quality.
        /// </summary>
        public const int Bc7Level = 4;

        /// <summary>
        /// Returns the arguments that compress <paramref name="pngPath"/> into <paramref name="ddsPath"/>, with no rate-distortion optimization,
        /// quietly, and with no decoded PNG beside it.
        /// BC1 never uses its transparent texel for black, since an opaque video's black must stay opaque.
        /// </summary>
        /// <param name="pngPath">The chunk image to compress.</param>
        /// <param name="ddsPath">The DDS file to write.</param>
        /// <param name="isBc7">True for BC7, false for BC1.</param>
        /// <param name="rules">The command-line rules to quote the paths by.</param>
        public static string Compress(string pngPath, string ddsPath, bool isBc7, FfmpegArguments.CommandLineRules rules)
        {
            StringBuilder arguments = new StringBuilder();

            if (isBc7)
                arguments.Append("-u").Append(Bc7Level);
            else
                arguments.Append("-1 -L").Append(Bc1Level).Append(" -b");

            arguments.Append(" -q -g ");
            arguments.Append(FfmpegArguments.Quote(pngPath, rules)).Append(' ').Append(FfmpegArguments.Quote(ddsPath, rules));
            return arguments.ToString();
        }
    }
}
