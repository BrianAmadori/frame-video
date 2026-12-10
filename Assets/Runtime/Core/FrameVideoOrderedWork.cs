using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs one piece of work per item on several threads, and finishes the items in the order they were added, on the thread that adds them.
    /// The bake packs frames with it: each frame packs on any thread, and the frames go into the file in order, so the file is the same byte for byte
    /// whatever the thread count.
    /// </summary>
    /// <remarks>
    /// At most <see cref="threadCount"/> items are in flight. <see cref="Add"/> waits for the oldest one when that many are, which holds the caller
    /// to the pace of the work and bounds the memory the items hold. With one thread, <see cref="Add"/> works and finishes each item at once.
    /// The work must touch only its item and what no other work changes.
    /// </remarks>
    /// <typeparam name="T">An item: the input of its work and the output its finish reads.</typeparam>
    public sealed class FrameVideoOrderedWork<T> : IDisposable
    {
        /// <summary>The most items in flight at once, and so the most threads working.</summary>
        public readonly int threadCount;

        /// <summary>Time the adding thread spent waiting for work to end, in <see cref="Add"/> and <see cref="FinishAll"/>.</summary>
        public readonly Stopwatch waitTime = new Stopwatch();

        readonly Action<T> work;
        readonly Action<T> finish;
        readonly Queue<InFlight> inFlight = new Queue<InFlight>();
        long workTicks;

        struct InFlight
        {
            public T item;
            public Task task;
        }

        /// <param name="threadCount">The most items in flight at once. 1 or less runs every item's work on the adding thread.</param>
        /// <param name="work">The work, which may run on any thread.</param>
        /// <param name="finish">Runs on the adding thread once an item's work ended, in the order the items were added.</param>
        public FrameVideoOrderedWork(int threadCount, Action<T> work, Action<T> finish)
        {
            this.threadCount = Math.Max(1, threadCount);
            this.work = work;
            this.finish = finish;
        }

        /// <summary>The time all work took, summed over the threads.</summary>
        public TimeSpan workTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref workTicks) / Stopwatch.Frequency);

        /// <summary>
        /// Starts the item's work, and finishes the items whose work ended, oldest first. Waits for the oldest item first while
        /// <see cref="threadCount"/> are in flight. Throws what an item's work threw, once that item is the oldest.
        /// </summary>
        public void Add(T item)
        {
            if (threadCount == 1)
            {
                Work(item);
                finish(item);
                return;
            }

            while (inFlight.Count >= threadCount)
            {
                FinishOldest();
            }

            inFlight.Enqueue(new InFlight { item = item, task = Task.Run(() => Work(item)) });

            while (inFlight.Count > 0 && inFlight.Peek().task.IsCompleted)
            {
                FinishOldest();
            }
        }

        /// <summary>Waits for every item's work, and finishes the items in order. Throws what an item's work threw.</summary>
        public void FinishAll()
        {
            while (inFlight.Count > 0)
            {
                FinishOldest();
            }
        }

        /// <summary>Waits for the work still running, and drops its items unfinished. Throws nothing.</summary>
        public void Dispose()
        {
            while (inFlight.Count > 0)
            {
                Task task = inFlight.Dequeue().task;
                try
                {
                    task.Wait();
                }
                catch (AggregateException)
                {
                    // The item is dropped, so what its work threw no longer matters.
                }
            }
        }

        void Work(T item)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                work(item);
            }
            finally
            {
                Interlocked.Add(ref workTicks, Stopwatch.GetTimestamp() - start);
            }
        }

        void FinishOldest()
        {
            InFlight oldest = inFlight.Dequeue();

            if (!oldest.task.IsCompleted)
            {
                waitTime.Start();
                try
                {
                    oldest.task.Wait();
                }
                catch (AggregateException)
                {
                    // Thrown below, unwrapped.
                }
                finally
                {
                    waitTime.Stop();
                }
            }

            // The work's own exception, not an AggregateException around it, so a caller's filters for IOException and the like still catch it.
            if (oldest.task.IsFaulted)
            {
                Exception thrown = oldest.task.Exception.InnerExceptions.Count == 1 ? oldest.task.Exception.InnerException : oldest.task.Exception;
                ExceptionDispatchInfo.Capture(thrown).Throw();
            }

            finish(oldest.item);
        }
    }
}
