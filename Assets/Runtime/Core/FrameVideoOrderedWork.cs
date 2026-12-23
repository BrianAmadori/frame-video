using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Brian.FrameVideo
{
    /// <summary>
    /// Runs the work of several items on several threads, and finishes the items in the order they were added.
    /// </summary>
    /// <remarks>
    /// Items finish on the thread that adds them, so the output is the same with any number of threads.
    /// At most <see cref="threadCount"/> items are in flight. When that many are, <see cref="Add"/> waits for the oldest one,
    /// which limits the memory that the items take.
    /// With one thread, <see cref="Add"/> runs the work and finishes the item right away.
    /// The work must touch only its own item, and data that no other work changes.
    /// </remarks>
    /// <typeparam name="T">An item, with the input of its work and the output that the finish step reads.</typeparam>
    public sealed class FrameVideoOrderedWork<T> : IDisposable
    {
        /// <summary>The most items in flight at once, and so the most threads that work.</summary>
        public readonly int threadCount;

        /// <summary>How long the adding thread waited for work to end, in <see cref="Add"/> and <see cref="FinishAll"/>.</summary>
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

        /// <param name="threadCount">The most items in flight at once. With 1 or less, all the work runs on the adding thread.</param>
        /// <param name="work">The work, which may run on any thread.</param>
        /// <param name="finish">Runs on the adding thread after an item's work ends, in the order that the items were added.</param>
        public FrameVideoOrderedWork(int threadCount, Action<T> work, Action<T> finish)
        {
            this.threadCount = Math.Max(1, threadCount);
            this.work = work;
            this.finish = finish;
        }

        /// <summary>How long all the work took, added up over the threads.</summary>
        public TimeSpan workTime => TimeSpan.FromSeconds((double)Interlocked.Read(ref workTicks) / Stopwatch.Frequency);

        /// <summary>Starts the item's work, and finishes the oldest items whose work has ended.</summary>
        /// <remarks>
        /// Waits for the oldest item first while <see cref="threadCount"/> are in flight.
        /// Throws the exception of an item's work when it is that item's turn to finish.
        /// </remarks>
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

        /// <summary>Waits for all the work, and finishes the items in order.</summary>
        /// <remarks>Throws the exception that an item's work threw.</remarks>
        public void FinishAll()
        {
            while (inFlight.Count > 0)
            {
                FinishOldest();
            }
        }

        /// <summary>Waits for the running work, and drops every item without finishing it. Doesn't throw.</summary>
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
                    // Ignore what the work threw, because its item is dropped.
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
                    // Thrown below, without the AggregateException.
                }
                finally
                {
                    waitTime.Stop();
                }
            }

            // Throw the inner exception, or callers that catch IOException would miss it.
            if (oldest.task.IsFaulted)
            {
                Exception thrown = oldest.task.Exception.InnerExceptions.Count == 1 ? oldest.task.Exception.InnerException : oldest.task.Exception;
                ExceptionDispatchInfo.Capture(thrown).Throw();
            }

            finish(oldest.item);
        }
    }
}
