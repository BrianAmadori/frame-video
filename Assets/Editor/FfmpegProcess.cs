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
    /// <summary>
    /// Runs ffmpeg or ffprobe as a child process. The caller reads its standard output, and another thread drains its standard error,
    /// so the process never blocks on a full error pipe. Disposing kills a process that is still running.
    /// </summary>
    sealed class FfmpegProcess : IDisposable
    {
        const int KeptErrorLines = 20;
        const int CancelCheckInterval = 100;

        /// <summary>How long the process may go without writing output, or without exiting once its output ended, before it counts as stuck.</summary>
        static readonly TimeSpan QuietTimeout = TimeSpan.FromSeconds(30);

        /// <summary>The frames <see cref="ReadFrame"/> reads ahead of its caller.</summary>
        const int FramesReadAhead = 3;

        /// <summary>The buffer of the named pipe frames go through on Windows. Larger buffers read no faster.</summary>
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

        /// <summary>One frame of standard output, or why reading it failed.</summary>
        sealed class OutputFrame
        {
            public byte[] pixels;
            public int length;
            public Exception exception;
        }

        /// <summary>
        /// Starts <paramref name="executablePath"/> with <paramref name="arguments"/>, in <paramref name="workingDirectory"/> when given,
        /// so a file the arguments name without a folder, such as lut1d's table, is found there. Throws <see cref="IOException"/> when it can't start.
        /// </summary>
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
        /// Starts <paramref name="executablePath"/> decoding frames, with the arguments <paramref name="decodeArguments"/> gives for an output path,
        /// as <see cref="FfmpegArguments.Decode"/> does: null for standard output. Read the frames with <see cref="ReadFrame"/>.
        /// On Windows the frames go through a named pipe with a large buffer, which delivered a video's frames in about two thirds
        /// of the time standard output took. Elsewhere they go through standard output.
        /// It runs in <paramref name="workingDirectory"/> when given. Throws <see cref="IOException"/> when the process can't start.
        /// </summary>
        public static FfmpegProcess StartDecoding(string executablePath, Func<string, string> decodeArguments, string workingDirectory = null)
        {
            bool isWindows = Path.DirectorySeparatorChar == '\\';
            if (!isWindows)
                return new FfmpegProcess(executablePath, decodeArguments(null), workingDirectory);

            string pipeName = "FrameVideo-" + Guid.NewGuid().ToString("N");
            NamedPipeServerStream pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, FramePipeBufferSize, FramePipeBufferSize);

            // The wait starts before the process does, so a process that opens the pipe, writes and closes it at once still counts.
            // It takes no cancellation token: a token disposed while the wait is pending makes its completion throw on an I/O thread,
            // which ends the editor. Disposing the pipe ends the wait instead.
            Task connecting = pipe.WaitForConnectionAsync();
            connecting.ContinueWith(ended => ended.Exception, TaskContinuationOptions.OnlyOnFaulted);

            try
            {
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
        /// Fills <paramref name="buffer"/> with the next frame of standard output. Returns the number of bytes read,
        /// which is less than the buffer's length only when the output ended, or -1 when <paramref name="isCanceled"/> returned true.
        /// The first call starts a thread that reads frames of the buffer's length ahead, so every call must pass a buffer of that length.
        /// While it waits for a frame, it calls <paramref name="isCanceled"/> about every 100 ms.
        /// Throws <see cref="IOException"/> when no frame arrives for <see cref="QuietTimeout"/>, or when reading the output failed.
        /// </summary>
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

        /// <summary>
        /// Reads the frame output into free frame buffers until it ends. It runs on a thread of its own, so the process keeps
        /// writing while the caller works on earlier frames: a frame is far larger than the pipe, which would otherwise fill and stop the process.
        /// </summary>
        void ReadFrames()
        {
            Stream stream = output;

            try
            {
                if (framePipe != null)
                {
                    // A process that exits without opening the pipe, as when it can't read the source, ends the frames at once.
                    // The caller then learns why from its exit code.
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
            catch (Exception exception) when (exception is IOException || exception is ObjectDisposedException || exception is UnauthorizedAccessException)
            {
                // The pipe throws UnauthorizedAccessException for a Windows access-denied error. Any exception left uncaught on this thread ends the editor.
                readyFrames.Add(new OutputFrame { exception = exception });
            }
        }

        /// <summary>
        /// Waits until the process opens the frame pipe. Returns false when the process exited without opening it.
        /// Throws <see cref="OperationCanceledException"/> once Dispose stops the reading.
        /// </summary>
        bool WaitForFramePipe()
        {
            Task[] connecting = { framePipeConnecting };

            while (Task.WaitAny(connecting, CancelCheckInterval) < 0)
            {
                stopReadingFrames.Token.ThrowIfCancellationRequested();

                if (!process.HasExited)
                    continue;

                // A process that opened the pipe just before exiting may not have completed the wait yet, so it gets a moment.
                if (Task.WaitAny(connecting, CancelCheckInterval) < 0)
                    return false;
            }

            framePipeConnecting.GetAwaiter().GetResult();
            return true;
        }

        /// <summary>
        /// Reads the progress lines an ffmpeg run started with -progress pipe:1 writes, until the run ends,
        /// then throws <see cref="InvalidDataException"/> when it failed. Returns false when <paramref name="isCanceled"/> returned true.
        /// It calls <paramref name="isCanceled"/> with the number of frames ffmpeg reported done, after each line and about every 100 ms.
        /// Throws <see cref="IOException"/> when no line arrives for <see cref="QuietTimeout"/>.
        /// </summary>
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

        /// <summary>
        /// Waits for the process to exit, once its output is read to the end, and returns its exit code.
        /// Every line of standard error is in <see cref="errors"/> afterwards.
        /// Throws <see cref="IOException"/> when it doesn't exit within <see cref="QuietTimeout"/>.
        /// </summary>
        public int WaitForExit()
        {
            if (!process.WaitForExit((int)QuietTimeout.TotalMilliseconds))
                throw new IOException($"{executableName} didn't exit within {QuietTimeout.TotalSeconds:0} seconds, so it was stopped. {errors}");

            // The wait without a timeout also waits for the last lines of standard error.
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
        /// Throws <see cref="InvalidDataException"/> when it fails, and <see cref="IOException"/> when it can't start
        /// or doesn't finish within <see cref="QuietTimeout"/>.
        /// </summary>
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

            // A read blocked on the output ends with the process, and a wait for the pipe or a free buffer ends with the cancel.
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
