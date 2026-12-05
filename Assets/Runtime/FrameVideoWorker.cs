using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Brian.FrameVideo
{
    /// <summary>
    /// The one background thread that reads frames ahead for every <see cref="FrameVideoReader"/>.
    /// It starts with the first read request and stops when the last reader is disposed.
    /// It touches no Unity object: it only reads files into byte buffers.
    /// </summary>
    static class FrameVideoWorker
    {
        struct ReadRequest
        {
            public FrameVideoReader reader;
            public int slot;
            public int generation;
        }

        static readonly object gate = new object();
        static readonly Queue<ReadRequest> requests = new Queue<ReadRequest>();
        static Thread thread;
        static int readerCount;

        /// <summary>Counts a new reader, so the worker keeps running while it lives.</summary>
        public static void AddReader()
        {
            lock (gate)
            {
                readerCount++;
            }
        }

        /// <summary>Stops counting a disposed reader, and stops the worker when it was the last one.</summary>
        public static void RemoveReader()
        {
            bool isLastReader;

            lock (gate)
            {
                readerCount = Math.Max(0, readerCount - 1);
                isLastReader = readerCount == 0;
            }

            if (isLastReader)
                Stop();
        }

        /// <summary>
        /// Queues a read of one buffer slot of <paramref name="reader"/>. The reader skips the read when the slot's
        /// generation has changed by the time the worker gets to it.
        /// </summary>
        public static void Enqueue(FrameVideoReader reader, int slot, int generation)
        {
            lock (gate)
            {
                requests.Enqueue(new ReadRequest { reader = reader, slot = slot, generation = generation });

                if (thread == null)
                {
                    thread = new Thread(Run) { IsBackground = true, Name = "Frame Video Reader" };
                    thread.Start();
                }

                Monitor.Pulse(gate);
            }
        }

        /// <summary>
        /// Stops the worker thread and drops every queued read. Readers read a dropped frame themselves when they need it.
        /// The next <see cref="Enqueue"/> starts a new thread.
        /// </summary>
        public static void Stop()
        {
            Thread stopping;

            lock (gate)
            {
                stopping = thread;
                thread = null;
                requests.Clear();
                Monitor.PulseAll(gate);
            }

            stopping?.Join(TimeSpan.FromSeconds(1));
        }

        static void Run()
        {
            while (true)
            {
                ReadRequest request;

                lock (gate)
                {
                    while (requests.Count == 0 && thread == Thread.CurrentThread)
                    {
                        Monitor.Wait(gate);
                    }

                    if (thread != Thread.CurrentThread)
                        return;

                    request = requests.Dequeue();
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
            // A project can enter play mode without a domain reload, so statics outlive play-mode changes.
            // The reader count stays: it counts surfaces that still exist.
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
