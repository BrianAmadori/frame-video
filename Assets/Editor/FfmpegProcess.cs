using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs ffmpeg or ffprobe as a child process. The caller reads its standard output, and another thread drains its standard error,
    /// so the process never blocks on a full error pipe. Disposing kills a process that is still running.
    /// </summary>
    sealed class FfmpegProcess : IDisposable
    {
        const int KeptErrorLines = 20;

        readonly Process process;
        readonly string executableName;
        readonly Queue<string> errorLines = new Queue<string>();

        /// <summary>
        /// Starts <paramref name="executablePath"/> with <paramref name="arguments"/>. Throws <see cref="IOException"/> when it can't start.
        /// </summary>
        public FfmpegProcess(string executablePath, string arguments)
        {
            executableName = Path.GetFileNameWithoutExtension(executablePath);

            ProcessStartInfo startInfo = new ProcessStartInfo(executablePath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            process = new Process { StartInfo = startInfo };
            process.ErrorDataReceived += KeepErrorLine;

            try
            {
                process.Start();
            }
            catch (Win32Exception exception)
            {
                process.Dispose();
                throw new IOException($"{executablePath} didn't start: {exception.Message}", exception);
            }

            process.BeginErrorReadLine();
        }

        /// <summary>The process's standard output, as raw bytes.</summary>
        public Stream output => process.StandardOutput.BaseStream;

        /// <summary>The last lines the process wrote to standard error, or an empty string.</summary>
        public string errors
        {
            get
            {
                lock (errorLines)
                {
                    return string.Join("\n", errorLines);
                }
            }
        }

        /// <summary>
        /// Fills <paramref name="buffer"/> from standard output. Returns the number of bytes read,
        /// which is less than the buffer's length only when the output ended.
        /// </summary>
        public int ReadFully(byte[] buffer)
        {
            int read = 0;

            while (read < buffer.Length)
            {
                int count = output.Read(buffer, read, buffer.Length - read);
                if (count == 0)
                    break;

                read += count;
            }

            return read;
        }

        /// <summary>
        /// Waits for the process to exit, once its output is read to the end, and returns its exit code.
        /// Every line of standard error is in <see cref="errors"/> afterwards.
        /// </summary>
        public int WaitForExit()
        {
            process.WaitForExit();
            return process.ExitCode;
        }

        /// <summary>
        /// Throws <see cref="InvalidDataException"/> with the process's errors when it exited with a failure code.
        /// </summary>
        public void CheckExitCode()
        {
            int exitCode = WaitForExit();
            if (exitCode != 0)
                throw new InvalidDataException($"{executableName} failed with exit code {exitCode}: {errors}");
        }

        /// <summary>
        /// Runs <paramref name="executablePath"/> to the end and returns its standard output as text.
        /// Throws <see cref="InvalidDataException"/> when it fails, and <see cref="IOException"/> when it can't start.
        /// </summary>
        public static string Run(string executablePath, string arguments)
        {
            using (FfmpegProcess run = new FfmpegProcess(executablePath, arguments))
            {
                string text = run.process.StandardOutput.ReadToEnd();
                run.CheckExitCode();
                return text;
            }
        }

        /// <summary>Kills the process when it's still running, as after a canceled or failed bake, and frees it.</summary>
        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit();
                }
            }
            catch (InvalidOperationException)
            {
                // The process exited between the check and the kill.
            }
            catch (Win32Exception)
            {
                // The process is exiting and can't be killed any more.
            }

            process.Dispose();
        }

        void KeepErrorLine(object sender, DataReceivedEventArgs line)
        {
            if (line.Data == null)
                return;

            lock (errorLines)
            {
                errorLines.Enqueue(line.Data);

                if (errorLines.Count > KeptErrorLines)
                    errorLines.Dequeue();
            }
        }
    }
}
