using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Brian.FrameVideo.Tests
{
    /// <summary>Loads native LZ4 and native Snappy on Windows, to compare the package's unpack times with them.</summary>
    /// <remarks>
    /// The package never ships them. Each one loads from its absolute path at run time.
    /// LZ4 is liblz4 from Git for Windows (msys-lz4-1.dll). Snappy is a snappy.dll with Google's C API, found through
    /// the FRAME_VIDEO_SNAPPY_DLL environment variable or at %LOCALAPPDATA%\FrameVideoBench\snappy\snappy.dll.
    /// Every call takes the caller's buffers, because the msys DLLs crash when they allocate outside the msys runtime.
    /// </remarks>
    static unsafe class FrameVideoNativeCodecs
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int Lz4DecompressSafe(byte* source, byte* destination, int compressedSize, int destinationCapacity);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SnappyCompress(byte* input, UIntPtr inputLength, byte* compressed, UIntPtr* compressedLength);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SnappyUncompress(byte* compressed, UIntPtr compressedLength, byte* uncompressed, UIntPtr* uncompressedLength);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate UIntPtr SnappyMaxCompressedLength(UIntPtr sourceLength);

        /// <summary>Makes Windows search the DLL's own folder for its dependencies, such as msys-2.0.dll.</summary>
        const uint LoadLibrarySearchDllLoadDir = 0x100;
        const uint LoadLibrarySearchDefaultDirs = 0x1000;

        static bool hasTriedLz4;
        static Lz4DecompressSafe lz4;
        static string lz4Path;

        static bool hasTriedSnappy;
        static SnappyCompress snappyCompress;
        static SnappyUncompress snappyUncompress;
        static SnappyMaxCompressedLength snappyMaxCompressedLength;
        static string snappyPath;

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Ansi)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        /// <summary>Returns LZ4_decompress_safe, or null when Git for Windows' msys-lz4-1.dll isn't found. The DLL stays loaded.</summary>
        public static Lz4DecompressSafe Lz4
        {
            get
            {
                if (!hasTriedLz4)
                {
                    hasTriedLz4 = true;
                    lz4Path = FindGitUsrBinFile("msys-lz4-1.dll");
                    IntPtr module = Load(lz4Path);
                    lz4 = Function<Lz4DecompressSafe>(module, "LZ4_decompress_safe");
                }

                return lz4;
            }
        }

        /// <summary>Where the LZ4 DLL was loaded from, or null.</summary>
        public static string Lz4Path => Lz4 != null ? lz4Path : null;

        /// <summary>True when a snappy.dll with the C API is loaded.</summary>
        public static bool HasSnappy
        {
            get
            {
                if (!hasTriedSnappy)
                {
                    hasTriedSnappy = true;
                    snappyPath = FindSnappy();
                    IntPtr module = Load(snappyPath);
                    snappyCompress = Function<SnappyCompress>(module, "snappy_compress");
                    snappyUncompress = Function<SnappyUncompress>(module, "snappy_uncompress");
                    snappyMaxCompressedLength = Function<SnappyMaxCompressedLength>(module, "snappy_max_compressed_length");
                }

                return snappyCompress != null && snappyUncompress != null && snappyMaxCompressedLength != null;
            }
        }

        /// <summary>Where snappy.dll was loaded from, or null.</summary>
        public static string SnappyPath => HasSnappy ? snappyPath : null;

        /// <summary>Packs <paramref name="frame"/> with Snappy. Returns the packed bytes. Needs <see cref="HasSnappy"/>.</summary>
        public static byte[] SnappyPack(byte[] frame)
        {
            int bound = (int)snappyMaxCompressedLength((UIntPtr)frame.Length).ToUInt64();
            byte[] buffer = new byte[bound];
            UIntPtr length = (UIntPtr)bound;
            int status;

            fixed (byte* from = frame)
            {
                fixed (byte* to = buffer)
                {
                    status = snappyCompress(from, (UIntPtr)frame.Length, to, &length);
                }
            }

            if (status != 0)
                throw new InvalidDataException($"snappy_compress returned status {status}.");

            byte[] packed = new byte[(int)length.ToUInt64()];
            Buffer.BlockCopy(buffer, 0, packed, 0, packed.Length);
            return packed;
        }

        /// <summary>Unpacks a Snappy frame into <paramref name="output"/>. Returns the bytes written. Needs <see cref="HasSnappy"/>.</summary>
        public static int SnappyUnpack(byte* packed, int packedLength, byte* output, int outputCapacity)
        {
            UIntPtr length = (UIntPtr)outputCapacity;
            int status = snappyUncompress(packed, (UIntPtr)packedLength, output, &length);
            if (status != 0)
                throw new InvalidDataException($"snappy_uncompress returned status {status}.");

            return (int)length.ToUInt64();
        }

        static string FindSnappy()
        {
            string fromEnvironment = Environment.GetEnvironmentVariable("FRAME_VIDEO_SNAPPY_DLL");
            if (!string.IsNullOrEmpty(fromEnvironment) && File.Exists(fromEnvironment))
                return fromEnvironment;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string standard = Path.Combine(localAppData, "FrameVideoBench", "snappy", "snappy.dll");
            return File.Exists(standard) ? standard : null;
        }

        /// <summary>Finds a file in Git for Windows' usr\bin folder. Tries the usual install folders before the ones on PATH.</summary>
        static string FindGitUsrBinFile(string fileName)
        {
            List<string> roots = new List<string>();

            foreach (string variable in new[] { "ProgramW6432", "ProgramFiles", "ProgramFiles(x86)" })
            {
                string folder = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrEmpty(folder))
                    roots.Add(Path.Combine(folder, "Git"));
            }

            roots.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git"));

            string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string entry in pathVariable.Split(Path.PathSeparator))
            {
                // A Git entry on PATH is usually <root>\cmd, <root>\bin or <root>\usr\bin.
                string trimmed = entry.Trim().TrimEnd('\\', '/');
                int index = trimmed.IndexOf(@"\Git\", StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                    roots.Add(trimmed.Substring(0, index + 4));
            }

            foreach (string root in roots)
            {
                string candidate = Path.Combine(root, "usr", "bin", fileName);
                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        static IntPtr Load(string path)
        {
            bool isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
            if (path == null || !isWindows)
                return IntPtr.Zero;

            return LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);
        }

        static T Function<T>(IntPtr module, string name) where T : class
        {
            if (module == IntPtr.Zero)
                return null;

            IntPtr address = GetProcAddress(module, name);
            if (address == IntPtr.Zero)
                return null;

            return Marshal.GetDelegateForFunctionPointer(address, typeof(T)) as T;
        }
    }
}
