using System;
using System.Collections.Generic;
using System.Linq;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// Records what the reservations of one <see cref="CircularBuffer"/>, by name, tell the library's test hook: each look that
    /// finds nothing, each wait, each batch taken, each item dropped, and each event a batch sets. Disposing takes the hooks
    /// away again.
    /// </summary>
    sealed class RingStepRecorder : IDisposable
    {
        readonly string name;
        readonly List<CircularBuffer.RingStep> steps = new List<CircularBuffer.RingStep>();

        [ThreadStatic]
        static bool insideAction;

        /// <summary>
        /// Called on the calling thread at each step, after it is recorded. What the action itself does to the ring is not
        /// recorded, and does not call the action again.
        /// </summary>
        public Action<CircularBuffer.RingStep> Action;

        /// <param name="name">The buffer's name.</param>
        /// <param name="processors">How many processors a call that may spin takes the machine to have, or 0 for the
        /// machine's own.</param>
        public RingStepRecorder(string name, int processors = 0)
        {
            this.name = name;
            if (processors > 0)
                CircularBuffer.RingProcessorCount = () => processors;
            CircularBuffer.RingStepped = (ring, step) =>
            {
                if (ring != this.name || insideAction)
                    return;
                lock (steps)
                    steps.Add(step);
                Action<CircularBuffer.RingStep> action = Action;
                if (action == null)
                    return;
                insideAction = true;
                try
                {
                    action(step);
                }
                finally
                {
                    insideAction = false;
                }
            };
        }

        /// <summary>
        /// The steps so far, in order.
        /// </summary>
        public CircularBuffer.RingStep[] Steps
        {
            get
            {
                lock (steps)
                    return steps.ToArray();
            }
        }

        public int Count(CircularBuffer.RingStep step)
        {
            lock (steps)
                return steps.Count(s => s == step);
        }

        /// <summary>
        /// How many looks found nothing before the first wait, or in all if there was no wait.
        /// </summary>
        public int LooksBeforeTheFirstWait
        {
            get
            {
                return Steps.TakeWhile(s => s != CircularBuffer.RingStep.Waiting).Count(s => s == CircularBuffer.RingStep.FoundNothing);
            }
        }

        public void Clear()
        {
            lock (steps)
                steps.Clear();
        }

        public void Dispose()
        {
            CircularBuffer.RingStepped = null;
            CircularBuffer.RingProcessorCount = null;
        }
    }
}
