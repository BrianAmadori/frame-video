using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>Runs ffmpeg or ffprobe as a child process, and kills it on dispose when it's still running.</summary>
    /// <remarks>
    /// The caller reads its standard output. Another thread reads its standard error, because a full error pipe would stop the process.
    /// </remarks>
    sealed class FfmpegProcess : IDisposable
    {
        const int KeptErrorLines = 20;
        const int CancelCheckInterval = 100;

        /// <summary>How long the process may stay silent, or keep running after its output ends, before it counts as stuck.</summary>
        static readonly TimeSpan QuietTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How many frames <see cref="ReadFrame"/> reads ahead of its caller.</summary>
        const int FramesReadAhead = 3;

        /// <summary>The buffer size in bytes of the frame pipe on Windows. A larger buffer reads no faster.</summary>
        const int FramePipeBufferSize = 4 << 20;

        readonly Process process;
        readonly string executableName;
        readonly Queue<string> errorLines = new Queue<string>();
        readonly BlockingCollection<OutputFrame> readyFrames = new BlockingCollection<OutputFrame>();
        readonly BlockingCollection<byte[]> freeFrames = new BlockingCollection<byte[]>();
        readonly CancellationTokenSource stopReadingFrames = new CancellationTokenSource();
        NamedPipeServerStream framePipe;
        Task framePipeConnecting;
        Thread frameThread;
        int frameBytes;
        bool hasOutputEnded;

        /// <summary>One frame of the frame output, or the exception that reading it threw.</summary>
        sealed class OutputFrame
        {
            public byte[] pixels;
            public int length;
            public Exception exception;
        }

        /// <summary>Starts <paramref name="executablePath"/> with <paramref name="arguments"/>. Throws <see cref="IOException"/> when it can't start.</summary>
        /// <remarks>
        /// It runs in <paramref name="workingDirectory"/> when given, so ffmpeg finds a file that the arguments name without a folder, such as the sRGB table.
        /// </remarks>
        public FfmpegProcess(string executablePath, string arguments, string workingDirectory = null)
        {
            executableName = Path.GetFileNameWithoutExtension(executablePath);

            ProcessStartInfo startInfo = new ProcessStartInfo(executablePath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            if (!string.IsNullOrEmpty(workingDirectory))
                startInfo.WorkingDirectory = workingDirectory;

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

        /// <summary>
        /// Starts <paramref name="executablePath"/> decoding frames, which <see cref="ReadFrame"/> then reads. Throws <see cref="IOException"/> when it can't start.
        /// </summary>
        /// <remarks>
        /// <paramref name="decodeArguments"/> returns the arguments for an output path, or for standard output when the path is null,
        /// like <see cref="FfmpegArguments.Decode"/>. The process runs in <paramref name="workingDirectory"/> when given.
        /// On Windows the frames go through a named pipe with a large buffer, because it delivered a video's frames
        /// in about two thirds of the time of standard output. Elsewhere they go through standard output.
        /// </remarks>
        public static FfmpegProcess StartDecoding(string executablePath, Func<string, string> decodeArguments, string workingDirectory = null)
        {
            bool isWindows = Path.DirectorySeparatorChar == '\\';
            if (!isWindows)
                return new FfmpegProcess(executablePath, decodeArguments(null), workingDirectory);

            string pipeName = "FrameVideo-" + Guid.NewGuid().ToString("N");
            NamedPipeServerStream pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, FramePipeBufferSize, FramePipeBufferSize);

            // Pass no token, because a token disposed mid-wait throws on an I/O thread and ends the editor.
            Task connecting = pipe.WaitForConnectionAsync();
            connecting.ContinueWith(ended => ended.Exception, TaskContinuationOptions.OnlyOnFaulted);

            try
            {
                // Start the process after the wait, as it may open and close the pipe at once.
                FfmpegProcess decoding = new FfmpegProcess(executablePath, decodeArguments(@"\\.\pipe\" + pipeName), workingDirectory);
                decoding.framePipe = pipe;
                decoding.framePipeConnecting = connecting;
                return decoding;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        /// <summary>The process's standard output, as raw bytes.</summary>
        public Stream output => process.StandardOutput.BaseStream;

        /// <summary>The last lines that the process wrote to standard error, or an empty string.</summary>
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
        /// Fills <paramref name="buffer"/> with the next frame. Returns the bytes read, or -1 when <paramref name="isCanceled"/> returned true.
        /// </summary>
        /// <remarks>
        /// It reads fewer bytes than the buffer holds only when the output ended.
        /// The first call starts a thread that reads frames of the buffer's length ahead, so every call must pass a buffer of that length.
        /// Calls <paramref name="isCanceled"/> about every 100 ms while it waits for a frame.
        /// Throws <see cref="IOException"/> when no frame arrives for <see cref="QuietTimeout"/>, or when reading the output failed.
        /// </remarks>
        public int ReadFrame(byte[] buffer, Func<bool> isCanceled)
        {
            if (frameThread == null)
                StartReadingFrames(buffer.Length);

            if (buffer.Length != frameBytes)
                throw new ArgumentException($"Every frame of {executableName}'s output is {frameBytes} bytes, but the buffer holds {buffer.Length}.", nameof(buffer));

            if (hasOutputEnded)
                return 0;

            OutputFrame frame;
            Stopwatch quiet = Stopwatch.StartNew();

            while (!readyFrames.TryTake(out frame, CancelCheckInterval))
            {
                if (isCanceled())
                    return -1;

                if (quiet.Elapsed > QuietTimeout)
                    throw new IOException($"{executableName} wrote nothing for {QuietTimeout.TotalSeconds:0} seconds, so it was stopped. {errors}");
            }

            if (frame.exception != null)
                throw new IOException($"Reading {executableName}'s output failed: {frame.exception.Message}", frame.exception);

            Buffer.BlockCopy(frame.pixels, 0, buffer, 0, frame.length);
            freeFrames.Add(frame.pixels);

            if (frame.length < frameBytes)
                hasOutputEnded = true;

            return frame.length;
        }

        void StartReadingFrames(int bytes)
        {
            frameBytes = bytes;

            for (int i = 0; i < FramesReadAhead; i++)
            {
                freeFrames.Add(new byte[bytes]);
            }

            frameThread = new Thread(ReadFrames)
            {
                IsBackground = true,
                Name = executableName + " output",
            };

            frameThread.Start();
        }

        /// <summary>Reads the frame output into free frame buffers until it ends.</summary>
        /// <remarks>
        /// Runs on its own thread, because a frame is far larger than the pipe.
        /// The pipe would fill and stop the process while the caller works on earlier frames.
        /// </remarks>
        void ReadFrames()
        {
            Stream stream = output;

            try
            {
                if (framePipe != null)
                {
                    // Without a pipe, end the frames and let the exit code say why.
                    if (!WaitForFramePipe())
                    {
                        readyFrames.Add(new OutputFrame { pixels = freeFrames.Take(stopReadingFrames.Token), length = 0 });
                        return;
                    }

                    stream = framePipe;
                }

                while (true)
                {
                    byte[] pixels = freeFrames.Take(stopReadingFrames.Token);
                    int length = 0;

                    while (length < frameBytes)
                    {
                        int count = stream.Read(pixels, length, frameBytes - length);
                        if (count == 0)
                            break;

                        length += count;
                    }

                    readyFrames.Add(new OutputFrame { pixels = pixels, length = length });

                    if (length < frameBytes)
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                // Dispose stopped the reading.
            }
            // The pipe throws UnauthorizedAccessException for an access denied error on Windows.
            catch (Exception exception) when (exception is IOException || exception is ObjectDisposedException || exception is UnauthorizedAccessException)
            {
                // Hand the error over, as an uncaught exception here ends the editor.
                readyFrames.Add(new OutputFrame { exception = exception });
            }
        }

        /// <summary>Waits until the process opens the frame pipe. Returns false when it exited without opening it.</summary>
        /// <remarks>Throws <see cref="OperationCanceledException"/> once Dispose stops the reading.</remarks>
        bool WaitForFramePipe()
        {
            Task[] connecting = { framePipeConnecting };

            while (Task.WaitAny(connecting, CancelCheckInterval) < 0)
            {
                stopReadingFrames.Token.ThrowIfCancellationRequested();

                if (!process.HasExited)
                    continue;

                // Wait once more, in case the pipe opened just before the exit.
                if (Task.WaitAny(connecting, CancelCheckInterval) < 0)
                    return false;
            }

            framePipeConnecting.GetAwaiter().GetResult();
            return true;
        }

        /// <summary>
        /// Reads the lines that ffmpeg writes with -progress pipe:1 until the run ends. Returns false when <paramref name="isCanceled"/> returned true.
        /// </summary>
        /// <remarks>
        /// Calls <paramref name="isCanceled"/> with the frames that ffmpeg reported done, after each frame line and about every 100 ms while it waits.
        /// Throws <see cref="InvalidDataException"/> when the run failed, and <see cref="IOException"/> when no line arrives for <see cref="QuietTimeout"/>.
        /// </remarks>
        public bool ReadProgressToEnd(Func<int, bool> isCanceled)
        {
            StreamReader reader = process.StandardOutput;
            int framesDone = 0;

            while (true)
            {
                Task<string> pending = reader.ReadLineAsync();
                Stopwatch quiet = Stopwatch.StartNew();

                while (Task.WaitAny(new Task[] { pending }, CancelCheckInterval) < 0)
                {
                    if (isCanceled(framesDone))
                        return false;

                    if (quiet.Elapsed > QuietTimeout)
                        throw new IOException($"{executableName} reported nothing for {QuietTimeout.TotalSeconds:0} seconds, so it was stopped. {errors}");
                }

                string line = pending.GetAwaiter().GetResult();
                if (line == null)
                    break;

                const string FramePrefix = "frame=";
                bool isFrameLine = line.StartsWith(FramePrefix, StringComparison.Ordinal)
                                   && int.TryParse(line.Substring(FramePrefix.Length), out framesDone);
                if (isFrameLine && isCanceled(framesDone))
                    return false;
            }

            CheckExitCode();
            return true;
        }

        /// <summary>Waits for the process to exit and returns its exit code.</summary>
        /// <remarks>
        /// Call it once the output is read to the end. Afterwards <see cref="errors"/> holds the last lines of standard error.
        /// Throws <see cref="IOException"/> when the process doesn't exit within <see cref="QuietTimeout"/>.
        /// </remarks>
        public int WaitForExit()
        {
            if (!process.WaitForExit((int)QuietTimeout.TotalMilliseconds))
                throw new IOException($"{executableName} didn't exit within {QuietTimeout.TotalSeconds:0} seconds, so it was stopped. {errors}");

            // Only a wait without a timeout also waits for the last error lines.
            process.WaitForExit();
            return process.ExitCode;
        }

        /// <summary>Waits for the exit, and throws <see cref="InvalidDataException"/> with the errors when the exit code isn't 0.</summary>
        /// <remarks>Throws <see cref="IOException"/> like <see cref="WaitForExit"/>.</remarks>
        public void CheckExitCode()
        {
            int exitCode = WaitForExit();
            if (exitCode != 0)
                throw new InvalidDataException($"{executableName} failed with exit code {exitCode}: {errors}");
        }

        /// <summary>Runs <paramref name="executablePath"/> to the end and returns its standard output as text.</summary>
        /// <remarks>
        /// Throws <see cref="InvalidDataException"/> when it fails, and <see cref="IOException"/> when it can't start
        /// or doesn't finish within <see cref="QuietTimeout"/>.
        /// </remarks>
        public static string Run(string executablePath, string arguments)
        {
            using (FfmpegProcess run = new FfmpegProcess(executablePath, arguments))
            {
                Task<string> text = run.process.StandardOutput.ReadToEndAsync();
                if (Task.WaitAny(new Task[] { text }, QuietTimeout) < 0)
                    throw new IOException($"{run.executableName} didn't finish within {QuietTimeout.TotalSeconds:0} seconds, so it was stopped. {run.errors}");

                string output = text.GetAwaiter().GetResult();
                run.CheckExitCode();
                return output;
            }
        }

        /// <summary>Kills the process when it's still running, stops the frame thread, and frees them.</summary>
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

            // The kill ends the blocked read, and this cancel ends the waits.
            stopReadingFrames.Cancel();
            frameThread?.Join();

            framePipe?.Dispose();
            stopReadingFrames.Dispose();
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
