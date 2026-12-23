using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>Runs the background thread that reads frames ahead for every <see cref="FrameVideoReader"/>.</summary>
    /// <remarks>
    /// The thread starts with the first read request, and stops when the last reader is disposed.
    /// It only fills byte buffers, because Unity objects can't be used off the main thread.
    /// </remarks>
    static class FrameVideoWorker
    {
        struct ReadRequest
        {
            public FrameVideoReader reader;
            public int slot;
            public int generation;
        }

        static readonly object Gate = new object();
        static readonly Queue<ReadRequest> Requests = new Queue<ReadRequest>();
        static Thread WorkerThread;
        static int ReaderCount;

        /// <summary>Counts a new reader. The worker runs until the last one is removed.</summary>
        public static void AddReader()
        {
            lock (Gate)
            {
                ReaderCount++;
            }
        }

        /// <summary>Stops counting a disposed reader, and stops the worker when it was the last one.</summary>
        public static void RemoveReader()
        {
            bool isLastReader;

            lock (Gate)
            {
                ReaderCount = Math.Max(0, ReaderCount - 1);
                isLastReader = ReaderCount == 0;
            }

            if (isLastReader)
                Stop();
        }

        /// <summary>Queues a read into one buffer slot. The read is skipped when the slot's generation changes before it starts.</summary>
        public static void Enqueue(FrameVideoReader reader, int slot, int generation)
        {
            lock (Gate)
            {
                Requests.Enqueue(new ReadRequest { reader = reader, slot = slot, generation = generation });

                if (WorkerThread == null)
                {
                    WorkerThread = new Thread(Run) { IsBackground = true, Name = "Frame Video Reader" };
                    WorkerThread.Start();
                }

                Monitor.Pulse(Gate);
            }
        }

        /// <summary>Stops the worker thread and drops every queued read. The next <see cref="Enqueue"/> starts a new thread.</summary>
        /// <remarks>A reader that needs a dropped frame reads it itself.</remarks>
        public static void Stop()
        {
            Thread stopping;

            lock (Gate)
            {
                stopping = WorkerThread;
                WorkerThread = null;
                Requests.Clear();
                Monitor.PulseAll(Gate);
            }

            stopping?.Join(TimeSpan.FromSeconds(1));
        }

        static void Run()
        {
            while (true)
            {
                ReadRequest request;

                lock (Gate)
                {
                    while (Requests.Count == 0 && WorkerThread == Thread.CurrentThread)
                    {
                        Monitor.Wait(Gate);
                    }

                    if (WorkerThread != Thread.CurrentThread)
                        return;

                    request = Requests.Dequeue();
                }

                try
                {
                    request.reader.ReadRequestedFrame(request.slot, request.generation);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void StopOnPlayModeStart()
        {
            // Keep the reader count, because readers also survive without a domain reload.
            Stop();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        static void StopBeforeEditorTearDown()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Stop;
            UnityEditor.EditorApplication.quitting += Stop;
        }
#endif
    }
}
